package engine

import (
	"encoding/json"
	"errors"
	"fmt"
	"reflect"
	"sort"
	"sync"

	"t2j-stream/internal/config"
	"t2j-stream/internal/netswitch"
)

// Fields of config.json and whether a change takes a restart. Everything else applies while the
// engine runs, without dropping torrents or streams.
var configFields = []struct {
	path    string
	restart bool
	get     func(*config.Config) any
}{
	{"listen", true, func(c *config.Config) any { return c.HTTPAddr }},
	{"cache.budget_bytes", false, func(c *config.Config) any { return c.CacheBudget }},
	{"cache.min_free_bytes", false, func(c *config.Config) any { return c.MinFreeBytes }},
	{"cache.min_free_percent", false, func(c *config.Config) any { return c.MinFreePercent }},
	{"network.mode", false, func(c *config.Config) any { return c.NetworkMode }},
	{"network.peer_port", false, func(c *config.Config) any { return c.PeerPort }},
	{"network.port_file", false, func(c *config.Config) any { return c.PortFile }},
	// The BitTorrent client takes these when it is created.
	{"network.utp", true, func(c *config.Config) any { return c.EnableUTP }},
	{"network.dht", true, func(c *config.Config) any { return c.EnableDHT }},
	{"network.pex", true, func(c *config.Config) any { return c.EnablePEX }},
	{"network.lpd", true, func(c *config.Config) any { return c.EnableLPD }},
	{"network.ipv6", true, func(c *config.Config) any { return c.EnableIPv6 }},
	{"network.private_tracker_hosts", false, func(c *config.Config) any { return c.PrivateTrackerHosts }},
	{"network.conns_per_torrent", false, func(c *config.Config) any { return c.ConnsPerTorrent }},
	{"network.upload_limit_bytes", false, func(c *config.Config) any { return c.UploadLimit }},
	{"network.download_limit_bytes", false, func(c *config.Config) any { return c.DownloadLimit }},
	{"network.tunnel.wireguard_conf", false, func(c *config.Config) any { return c.Tunnel.WireguardConf }},
	{"network.tunnel.wireguard_conf_file", false, func(c *config.Config) any { return c.Tunnel.WireguardConfFile }},
	{"network.tunnel.nat_pmp", false, func(c *config.Config) any { return c.Tunnel.NATPMP }},
	{"network.tunnel.nat_pmp_gateway", false, func(c *config.Config) any { return c.Tunnel.NATPMPGateway }},
	{"network.tunnel.nat_pmp_interval_seconds", false, func(c *config.Config) any { return c.Tunnel.NATPMPInterval }},
	{"network.tunnel.retry_seconds", false, func(c *config.Config) any { return c.Tunnel.RetryInterval }},
	{"network.tunnel.fetch_links_via_tunnel", false, func(c *config.Config) any { return c.Tunnel.FetchLinksViaTunnel }},
	{"seeding.enabled", false, func(c *config.Config) any { return c.SeedEnabled }},
	{"seeding.max_incomplete", false, func(c *config.Config) any { return c.SeedMaxIncomplete }},
	{"seeding.min_share", false, func(c *config.Config) any { return c.SeedMinShare }},
	{"seeding.min_bytes", false, func(c *config.Config) any { return c.SeedMinBytes }},
	{"seeding.ratio", false, func(c *config.Config) any { return c.SeedRatio }},
	{"seeding.hours", false, func(c *config.Config) any { return c.SeedTime }},
	{"seeding.max_active", false, func(c *config.Config) any { return c.SeedMaxActive }},
	{"seeding.limit_while_streaming_bytes", false, func(c *config.Config) any { return c.SeedLimitWhileStreaming }},
	{"seeding.resume", false, func(c *config.Config) any { return c.SeedResume }},
	{"seeding.rules", false, func(c *config.Config) any { return c.SeedRules }},
	{"stream.max_concurrent", false, func(c *config.Config) any { return c.MaxStreams }},
	{"stream.readahead_bytes", false, func(c *config.Config) any { return c.Readahead }},
	{"stream.protect_edges_bytes", false, func(c *config.Config) any { return c.ProtectEdges }},
	{"stream.linger_seconds", false, func(c *config.Config) any { return c.Linger }},
	{"stream.linger_max_seconds", false, func(c *config.Config) any { return c.LingerMax }},
	{"stream.metadata_timeout_seconds", false, func(c *config.Config) any { return c.MetadataTimeout }},
	{"identity.peer_id_prefix", true, func(c *config.Config) any { return c.PeerIDPrefix }},
	{"identity.user_agent", true, func(c *config.Config) any { return c.UserAgent }},
	{"identity.client_version", true, func(c *config.Config) any { return c.ClientVersion }},
	{"log.level", false, func(c *config.Config) any { return c.LogLevel }},
	{"log.format", true, func(c *config.Config) any { return c.LogFormat }},
}

// liveConfig is the state of PATCH /t2j/config.
type liveConfig struct {
	mu sync.Mutex
	// The fields set explicitly (config.json, then patches), as decoded JSON: only these are written
	// back, and only these count as "set" (an untouched budget stays open to /settings CacheSize).
	layer map[string]any
	// Builds the whole configuration from a layer: defaults, environment, the layer, flags.
	rebuild func(*config.File) (*config.Config, error)
	pending map[string]bool
	// Set by main: changes the log level.
	SetLogLevel func(string)
}

// SetConfigLayer gives the engine the explicit layer read from config.json and the way to rebuild
// the configuration from a layer. Without it (tests), the layer starts empty and is applied over
// the configuration the engine was started with.
func (e *Engine) SetConfigLayer(layer map[string]any, rebuild func(*config.File) (*config.Config, error)) {
	e.lc.mu.Lock()
	defer e.lc.mu.Unlock()
	e.lc.layer, e.lc.rebuild = layer, rebuild
}

// ErrBadConfig wraps errors in a PATCH body.
var ErrBadConfig = errors.New("bad config")

type PatchResult struct {
	Applied         []string     `json:"applied"`
	RestartRequired []string     `json:"restart_required"`
	Config          *config.File `json:"config"`
}

const secretMask = "***"

// ConfigView is the configuration in effect with secrets masked, for GET /t2j/config.
func (e *Engine) ConfigView() *config.File {
	f := e.conf().ToFile()
	if t := f.Network.Tunnel; t.WireguardConf != nil && *t.WireguardConf != "" {
		m := secretMask
		t.WireguardConf = &m
	}
	return f
}

// SetLogLevelFunc lets main change the level of the logger it made.
func (e *Engine) SetLogLevelFunc(f func(string)) { e.lc.SetLogLevel = f }

// PatchConfig applies a JSON merge patch to the configuration: changed fields that can change at
// runtime take effect now, the others are written to config.json and reported as needing a
// restart. Unchanged values are no-ops. A patch that names network.tunnel.wireguard_conf_file
// rereads that file (and reconnects only if its content changed).
func (e *Engine) PatchConfig(body []byte) (*PatchResult, error) {
	e.lc.mu.Lock()
	defer e.lc.mu.Unlock()
	var patch map[string]any
	if err := json.Unmarshal(body, &patch); err != nil || patch == nil {
		return nil, fmt.Errorf("%w: the body must be a JSON object", ErrBadConfig)
	}
	reread := false
	if nw, ok := patch["network"].(map[string]any); ok {
		if tn, ok := nw["tunnel"].(map[string]any); ok {
			if v, ok := tn["wireguard_conf"].(string); ok && v == secretMask {
				delete(tn, "wireguard_conf") // the masked value from GET: keep the key we have
			}
			_, reread = tn["wireguard_conf_file"]
		}
	}
	layerJSON, _ := json.Marshal(e.lc.layer)
	var layer map[string]any
	_ = json.Unmarshal(layerJSON, &layer) // a deep copy
	layer = config.MergePatch(layer, patch)
	merged, _ := json.Marshal(layer)
	f, err := config.DecodeFile(merged)
	if err != nil {
		return nil, fmt.Errorf("%w: %v", ErrBadConfig, err)
	}
	rebuild := e.lc.rebuild
	if rebuild == nil {
		base := e.cfg.Clone()
		rebuild = func(f *config.File) (*config.Config, error) {
			c := base.Clone()
			c.Apply(f)
			return c, c.Validate()
		}
	}
	next, err := rebuild(f)
	if err != nil {
		return nil, fmt.Errorf("%w: %v", ErrBadConfig, err)
	}
	cur := e.conf()
	run := next.Clone()
	res := &PatchResult{Applied: []string{}, RestartRequired: []string{}}
	e.lc.pending = map[string]bool{}
	for _, fd := range configFields {
		changed := !reflect.DeepEqual(fd.get(cur), fd.get(next))
		if !changed {
			continue
		}
		if fd.restart {
			e.lc.pending[fd.path] = true
		} else {
			res.Applied = append(res.Applied, fd.path)
		}
	}
	// Restart-only fields keep their running values.
	run.HTTPAddr, run.EnableUTP, run.EnableDHT, run.EnablePEX = cur.HTTPAddr, cur.EnableUTP, cur.EnableDHT, cur.EnablePEX
	run.EnableLPD, run.EnableIPv6, run.LogFormat = cur.EnableLPD, cur.EnableIPv6, cur.LogFormat
	run.PeerIDPrefix, run.UserAgent, run.ClientVersion = cur.PeerIDPrefix, cur.UserAgent, cur.ClientVersion
	// Moving between direct and tunnel in place needs IPv4 only and no local peer discovery.
	if run.NetworkMode != cur.NetworkMode && (cur.EnableIPv6 || cur.EnableLPD) {
		run.NetworkMode = cur.NetworkMode
		e.lc.pending["network.mode"] = true
		res.Applied = remove(res.Applied, "network.mode")
	}
	for p := range e.lc.pending {
		res.RestartRequired = append(res.RestartRequired, p)
	}
	sort.Strings(res.RestartRequired)

	e.cfgp.Store(run)
	e.lc.layer = layer
	e.applyLive(cur, run, reread)

	if path := next.ConfigPath; path != "" {
		if err := config.WriteLayer(path, layer); err != nil {
			e.log.Error("writing config file", "path", path, "err", err)
		}
	}
	if len(res.Applied) > 0 || len(res.RestartRequired) > 0 {
		e.log.Info("config patched", "applied", res.Applied, "restart_required", res.RestartRequired)
	}
	res.Config = e.ConfigView()
	return res, nil
}

func remove(s []string, v string) []string {
	out := s[:0]
	for _, x := range s {
		if x != v {
			out = append(out, x)
		}
	}
	return out
}

// applyLive puts the changes between old and run into effect.
func (e *Engine) applyLive(old, run *config.Config, reread bool) {
	if run.CacheBudget != old.CacheBudget {
		e.cache.SetBudget(run.CacheBudget)
	}
	if run.MinFreeBytes != old.MinFreeBytes || run.MinFreePercent != old.MinFreePercent {
		e.cache.SetMinFree(run.MinFreeBytes, run.MinFreePercent)
	}
	if run.UploadLimit != old.UploadLimit {
		e.upLimiter.SetLimit(limitOf(run.UploadLimit))
	}
	if run.DownloadLimit != old.DownloadLimit {
		e.downLimiter.SetLimit(limitOf(run.DownloadLimit))
	}
	e.mu.Lock()
	if run.ConnsPerTorrent != old.ConnsPerTorrent {
		e.conns = run.ConnsPerTorrent
		for _, a := range e.active {
			a.t.SetMaxEstablishedConns(e.conns)
		}
	}
	if run.Linger != old.Linger || run.LingerMax != old.LingerMax {
		e.linger = min(run.Linger, run.LingerMax)
	}
	e.mu.Unlock()
	if run.LogLevel != old.LogLevel && e.lc.SetLogLevel != nil {
		e.lc.SetLogLevel(run.LogLevel)
	}

	switch {
	case run.NetworkMode != old.NetworkMode:
		e.switchNetwork(run)
	case run.NetworkMode == "tunnel" && (reread || !reflect.DeepEqual(run.Tunnel, old.Tunnel)):
		go e.reconnectTunnel("config")
	}
	if run.PeerPort != old.PeerPort && run.PeerPort > 0 && !(run.NetworkMode == "tunnel" && run.Tunnel.NATPMP) {
		_ = e.SetPeerPort(run.PeerPort, "config")
	}
}

// switchNetwork moves the sockets between the host network and the tunnel.
func (e *Engine) switchNetwork(run *config.Config) {
	port := e.socks.Port()
	if run.NetworkMode == "tunnel" {
		go e.reconnectTunnel("mode")
		return
	}
	if err := e.socks.Rebind(netswitch.Host{}, port); err != nil {
		e.log.Error("moving sockets to the host network", "err", err)
		if err := e.socks.Rebind(netswitch.Host{}, 0); err != nil {
			e.log.Error("moving sockets to the host network on a random port", "err", err)
		}
	}
	e.ns.mu.Lock()
	t := e.ns.tun
	e.ns.tun, e.ns.err, e.ns.confText = nil, "", ""
	e.ns.mu.Unlock()
	if t != nil {
		t.Close()
	}
	e.retrackAll()
	e.log.Info("network mode changed", "mode", "direct", "peer_port", e.socks.Port())
}
