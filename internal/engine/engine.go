// Package engine runs the BitTorrent client: which torrents are loaded and why, the seeding policy,
// the peer port, the settings TorrServer clients send, and the streams.
package engine

import (
	"context"
	"errors"
	"fmt"
	"log/slog"
	"net"
	"os"
	"strconv"
	"strings"
	"sync"
	"sync/atomic"
	"time"

	"github.com/anacrolix/torrent"
	"github.com/anacrolix/torrent/metainfo"
	"golang.org/x/time/rate"

	"t2j-stream/internal/cache"
	"t2j-stream/internal/compat"
	"t2j-stream/internal/config"
	"t2j-stream/internal/metrics"
	"t2j-stream/internal/netswitch"
	"t2j-stream/internal/store"
)

var (
	ErrNotFound = errors.New("torrent not found")
	ErrNoInfo   = errors.New("torrent connection timeout")
)

const limiterBurst = 1 << 20

type Engine struct {
	// cfg is the configuration at start; conf() is the one in effect (PATCH /t2j/config replaces it).
	cfg   *config.Config
	cfgp  atomic.Pointer[config.Config]
	log   *slog.Logger
	store *store.Store
	cache *cache.Manager
	cl    *torrent.Client
	socks *netswitch.Set
	M     *metrics.Metrics

	upLimiter   *rate.Limiter
	downLimiter *rate.Limiter
	seedLimiter *rate.Limiter

	mu        sync.Mutex
	active    map[metainfo.Hash]*Active
	ephemeral map[string]*ephemeralTorrent // torrents added with save_to_db=false
	settings  compat.BTSets
	portSrc   string
	ns        netState
	dns       dnsCache
	netEpoch  atomic.Uint64
	lc        liveConfig
	// Guarded by mu: the last warning about rule-owed seeders over the limit.
	ruledWarnAt time.Time
	ci          cacheImport
	probe       probeState
	linger      time.Duration
	conns       int

	streams atomic.Int64

	// Totals over torrents that were dropped, so the counters stay monotonic.
	droppedUp, droppedDown, droppedHashBad atomic.Int64
	downSpeed, upSpeed                     atomic.Int64

	stop chan struct{}
	wg   sync.WaitGroup
	// Short background tasks (metadata waits, tunnel moves, record writes, imports): Close waits
	// for them before the store closes.
	bg sync.WaitGroup
}

// goBg runs f in the background, accounted in e.bg.
func (e *Engine) goBg(f func()) {
	e.bg.Add(1)
	go func() {
		defer e.bg.Done()
		f()
	}()
}

type ephemeralTorrent struct {
	rec  store.Record
	info []byte
}

func New(cfg *config.Config, log *slog.Logger, st *store.Store) (*Engine, error) {
	e := &Engine{
		cfg:       cfg,
		log:       log,
		store:     st,
		active:    map[metainfo.Hash]*Active{},
		ephemeral: map[string]*ephemeralTorrent{},
		linger:    cfg.Linger,
		conns:     cfg.ConnsPerTorrent,
		stop:      make(chan struct{}),
	}
	e.cfgp.Store(cfg)
	e.migrate()
	var err error
	e.cache, err = cache.New(cache.Options{
		Dir:            cfg.CacheDir,
		Budget:         cfg.CacheBudget,
		MinFreeBytes:   cfg.MinFreeBytes,
		MinFreePercent: cfg.MinFreePercent,
		Logger:         log.With("component", "cache"),
		OnPiecesGone:   e.onPiecesGone,
	})
	if err != nil {
		return nil, err
	}
	if err := e.cache.Scan(func(h metainfo.Hash) bool { return st.Has(h.HexString()) }); err != nil {
		return nil, fmt.Errorf("scanning cache: %w", err)
	}

	e.upLimiter = rate.NewLimiter(limitOf(cfg.UploadLimit), limiterBurst)
	e.downLimiter = rate.NewLimiter(limitOf(cfg.DownloadLimit), limiterBurst)
	e.seedLimiter = rate.NewLimiter(rate.Inf, limiterBurst)

	e.settings = e.defaultSettings()
	e.loadSettings()

	port := cfg.PeerPort
	if p, ok := e.readPortFile(); ok {
		port, e.portSrc = p, "port-file"
	} else if e.settings.PeersListenPort > 0 && port == 0 {
		port, e.portSrc = e.settings.PeersListenPort, "settings"
	}
	ipv6 := cfg.EnableIPv6 && !e.tunnelMode() // the tunnel's netstack is IPv4 here
	tcpNets, udpNets := []string{"tcp4"}, []string{"udp4"}
	if ipv6 {
		tcpNets, udpNets = append(tcpNets, "tcp6"), append(udpNets, "udp6")
	}
	if !cfg.EnableUTP && !cfg.EnableDHT {
		udpNets = nil
	}
	var nw netswitch.Network = netswitch.Host{}
	if e.tunnelMode() {
		ctx, cancel := context.WithTimeout(context.Background(), 30*time.Second)
		nw = e.startTunnel(ctx)
		cancel()
	}
	e.socks, err = netswitch.NewSet(nw, tcpNets, udpNets, port)
	if err != nil && port != 0 {
		log.Warn("peer port is taken, using a random one", "port", port, "err", err)
		e.socks, err = netswitch.NewSet(nw, tcpNets, udpNets, 0)
	}
	if err != nil {
		return nil, fmt.Errorf("binding peer port: %w", err)
	}
	e.settings.PeersListenPort = e.socks.Port()

	cc := torrent.NewDefaultClientConfig()
	cc.DefaultStorage = e.cache.Storage()
	cc.ListenPort = e.socks.Port()
	cc.ListenPacket = func(network, _ string) (net.PacketConn, error) { return e.socks.PacketConn(network) }
	// TCP is ours (netswitch), so the port can change without a new client.
	cc.DisableTCP = true
	cc.DisableUTP = !cfg.EnableUTP
	cc.NoDHT = !cfg.EnableDHT
	cc.DisablePEX = !cfg.EnablePEX
	cc.DisableIPv6 = !ipv6
	cc.NoDefaultPortForwarding = true
	// Every byte of torrent traffic goes through the sockets of e.socks, so it follows the network
	// (host or tunnel): peers, HTTP and UDP trackers, webseeds, metainfo sources, DHT bootstrap.
	// Proxies from the environment are not used. WebTorrent (wss trackers, WebRTC) dials on its own
	// and is off.
	cc.TrackerDialContext = e.socks.DialContext
	cc.TrackerListenPacket = e.socks.ListenPacket
	cc.HTTPDialContext = e.socks.DialContext
	cc.HTTPProxy = noProxy
	cc.DisableWebtorrent = true
	cc.DhtStartingNodes = e.dhtStartingNodes
	cc.Seed = true
	cc.EstablishedConnsPerTorrent = e.conns
	cc.UploadRateLimiter = e.upLimiter
	cc.DownloadRateLimiter = e.downLimiter
	if cfg.EnableLPD && !e.tunnelMode() {
		cc.LocalServiceDiscovery = &torrent.LocalServiceDiscoveryConfig{Ip6: cfg.EnableIPv6}
	}
	if cfg.PeerIDPrefix != "" {
		cc.Bep20 = cfg.PeerIDPrefix
	}
	cc.HTTPUserAgent = e.HTTPUserAgent()
	if cfg.ClientVersion != "" {
		cc.ExtendedHandshakeClientVersion = cfg.ClientVersion
	} else {
		cc.ExtendedHandshakeClientVersion = DefaultUserAgent()
	}
	cc.UpnpID = "t2j-stream " + config.Version
	cc.Slogger = log.With("component", "anacrolix")
	cc.Debug = cfg.Debug
	e.cl, err = torrent.NewClient(cc)
	if err != nil {
		e.socks.Close()
		return nil, fmt.Errorf("starting torrent client: %w", err)
	}
	for _, l := range e.socks.Listeners() {
		e.cl.AddListener(l)
		e.cl.AddDialer(&netswitch.Dialer{Net: l.Network(), Set: e.socks})
	}
	e.M = metrics.New(e.gauges())
	e.applyMappedSettings(e.settings, false)
	log.Info("torrent client started",
		"peer_port", e.socks.Port(), "peer_id_prefix", cc.Bep20, "user_agent", cc.HTTPUserAgent,
		"client_version", cc.ExtendedHandshakeClientVersion, "dht", cfg.EnableDHT, "pex", cfg.EnablePEX,
		"lpd", cfg.EnableLPD, "utp", cfg.EnableUTP, "upload_limit", cfg.UploadLimit,
		"cache_budget", e.cache.Budget(), "min_free", e.cache.MinFree(), "cache_used", e.cache.Used())
	e.cache.Start()
	return e, nil
}

// Start runs the background loops and resumes seeding owed from before a restart.
func (e *Engine) Start() {
	e.wg.Add(1)
	go e.housekeeping()
	e.wg.Add(2)
	go e.watchPortFile()
	go e.tunnelLoop()
	if e.conf().SeedResume {
		e.goBg(e.resumeSeeding)
	}
}

func (e *Engine) Close() {
	close(e.stop)
	e.wg.Wait()
	// A probe under way ends at once (its context follows e.stop) and records nothing; wait for
	// it, and let no new one start.
	e.probe.mu.Lock()
	e.probe.closed = true
	e.probe.mu.Unlock()
	type stat struct {
		hash   string
		du, dd int64
	}
	var stats []stat
	e.mu.Lock()
	var drop []*Active
	for h, a := range e.active {
		if du, dd := e.statsDelta(a); du != 0 || dd != 0 {
			stats = append(stats, stat{a.hashStr, du, dd})
		}
		delete(e.active, h)
		drop = append(drop, a)
	}
	e.mu.Unlock()
	// The totals go to the store now, before main closes it.
	for _, s := range stats {
		e.addStats(s.hash, s.du, s.dd)
	}
	// Drop first, so the client queues "stopped" for every tracker, and give the announces time:
	// Client.Close closes the tracker clients right away and would lose them. anacrolix has no way to
	// ask whether they went out (its status dump races with the announcer), so wait a fixed time,
	// and only when there was a tracker to tell.
	withTrackers := false
	for _, a := range drop {
		if r := e.meta(a.hashStr); r != nil && len(r.Trackers) > 0 {
			withTrackers = true
		}
		e.dropActive(a, "shutdown")
	}
	if withTrackers {
		select {
		case <-time.After(5 * time.Second):
		case <-e.cl.Closed():
		}
	}
	done := make(chan struct{})
	go func() {
		e.cl.Close()
		close(done)
	}()
	select {
	case <-done:
	case <-time.After(10 * time.Second):
		e.log.Warn("torrent client did not close in time")
	}
	bgDone := make(chan struct{})
	go func() {
		e.bg.Wait()
		close(bgDone)
	}()
	select {
	case <-bgDone:
	case <-time.After(10 * time.Second):
		e.log.Warn("background tasks did not finish in time")
	}
	e.cache.Close()
	// The client closes its uTP socket (and so our PacketConn) in a goroutine of its own; closing
	// the PacketConn first makes the uTP reader spin on read errors. Give it a moment.
	time.Sleep(200 * time.Millisecond)
	e.socks.Close()
	e.ns.mu.Lock()
	if e.ns.tun != nil {
		e.ns.tun.Close()
	}
	e.ns.mu.Unlock()
}

func (e *Engine) Cache() *cache.Manager { return e.cache }

func (e *Engine) Client() *torrent.Client { return e.cl }

// conf is the configuration in effect. Treat it as read-only: changes go through PatchConfig,
// which swaps in a new copy.
func (e *Engine) conf() *config.Config { return e.cfgp.Load() }

func limitOf(bytesPerSec int64) rate.Limit {
	if bytesPerSec <= 0 {
		return rate.Inf
	}
	return rate.Limit(bytesPerSec)
}

// onPiecesGone resyncs a loaded torrent after the cache dropped pieces.
func (e *Engine) onPiecesGone(h metainfo.Hash, pieces []int) {
	e.mu.Lock()
	a := e.active[h]
	e.mu.Unlock()
	if a == nil || a.t.Info() == nil {
		return
	}
	for _, i := range pieces {
		if i < a.t.NumPieces() {
			a.t.Piece(i).UpdateCompletion()
		}
	}
}

// SetPeerPort moves the peer sockets to the port without touching torrents or streams.
func (e *Engine) SetPeerPort(port int, source string) error {
	old := e.socks.Port()
	if port == old {
		return nil
	}
	// With port forwarding in the tunnel the gateway decides the port; anything else would be
	// undone at the next renewal (and is not reachable from outside anyway).
	if c := e.conf(); source != "natpmp" && c.NetworkMode == "tunnel" && c.Tunnel.NATPMP {
		e.log.Info("peer port change ignored: the tunnel's port forwarding sets it", "source", source, "port", port)
		return nil
	}
	if err := e.socks.Change(port); err != nil {
		e.M.PortChanges.WithLabelValues("error").Inc()
		e.log.Error("peer port change failed", "from", old, "to", port, "source", source, "err", err)
		return err
	}
	e.M.PortChanges.WithLabelValues("ok").Inc()
	e.mu.Lock()
	e.settings.PeersListenPort = port
	e.portSrc = source
	ts := make([]*torrent.Torrent, 0, len(e.active))
	for _, a := range e.active {
		ts = append(ts, a.t)
	}
	e.mu.Unlock()
	// Trackers learn the new port with the next announce; ask for it now.
	for _, t := range ts {
		t.Reannounce()
	}
	e.log.Info("peer port changed", "from", old, "to", port, "source", source, "torrents_reannounced", len(ts))
	return nil
}

func (e *Engine) PeerPort() int { return e.socks.Port() }

func (e *Engine) readPortFile() (int, bool) {
	if e.conf().PortFile == "" {
		return 0, false
	}
	b, err := os.ReadFile(e.conf().PortFile)
	if err != nil || len(b) > 64 {
		return 0, false
	}
	p, err := strconv.Atoi(strings.TrimSpace(string(b)))
	if err != nil || p <= 0 || p > 65535 {
		return 0, false
	}
	return p, true
}

// watchPortFile follows the port file (when one is configured; it can be set at runtime).
func (e *Engine) watchPortFile() {
	defer e.wg.Done()
	t := time.NewTicker(e.conf().PortFileInterval)
	defer t.Stop()
	last, _ := e.readPortFile()
	for {
		select {
		case <-e.stop:
			return
		case <-t.C:
		}
		if e.conf().PortFile == "" {
			last = 0
			continue
		}
		p, ok := e.readPortFile()
		if !ok || p == last {
			continue
		}
		last = p
		_ = e.SetPeerPort(p, "port-file")
	}
}

// waitCtx is a context ending at the engine's shutdown or after d.
func (e *Engine) waitCtx(parent context.Context, d time.Duration) (context.Context, context.CancelFunc) {
	ctx, cancel := context.WithTimeout(parent, d)
	go func() {
		select {
		case <-e.stop:
			cancel()
		case <-ctx.Done():
		}
	}()
	return ctx, cancel
}
