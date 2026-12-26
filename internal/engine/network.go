package engine

import (
	"context"
	"errors"
	"fmt"
	"net"
	"net/http"
	"net/netip"
	"net/url"
	"os"
	"strings"
	"sync"
	"time"

	"github.com/anacrolix/dht/v2"
	"github.com/anacrolix/torrent"

	"t2j-stream/internal/netswitch"
	"t2j-stream/internal/store"
	"t2j-stream/internal/tunnel"
)

// netState is the tunnel part of the engine. Guarded by its own mutex: the NAT-PMP loop and the
// health endpoint use it while the engine lock is busy.
type netState struct {
	// Serialises reconnects (the retry loop and PATCH /t2j/config may both ask).
	reconn        sync.Mutex
	mu            sync.Mutex
	tun           *tunnel.Tunnel
	confText      string
	err           string
	forwarded     int
	renewedAt     time.Time
	publicIP      netip.Addr
	natpmpLastErr string
}

func (e *Engine) tunnelMode() bool { return e.conf().NetworkMode == "tunnel" }

// wireguardText reads the WireGuard configuration: the file when one is named, else the inline text.
func (e *Engine) wireguardText() (string, error) {
	if f := e.conf().Tunnel.WireguardConfFile; f != "" {
		b, err := os.ReadFile(f)
		if err != nil {
			return "", fmt.Errorf("reading WireGuard config: %w", err)
		}
		return string(b), nil
	}
	if e.conf().Tunnel.WireguardConf == "" {
		return "", errors.New("tunnel mode without a WireGuard config")
	}
	return e.conf().Tunnel.WireguardConf, nil
}

// startTunnel brings the tunnel up, or reports why it could not. Returns the network to bind on:
// the tunnel, or Down (fail-closed: no torrent traffic at all, never the host network).
func (e *Engine) startTunnel(ctx context.Context) netswitch.Network {
	text, err := e.wireguardText()
	if err == nil {
		var cfg *tunnel.Config
		cfg, err = tunnel.ParseConfig(text)
		if err == nil {
			var t *tunnel.Tunnel
			t, err = tunnel.Up(ctx, cfg, e.log)
			if err == nil {
				e.ns.mu.Lock()
				e.ns.tun, e.ns.confText, e.ns.err = t, text, ""
				e.ns.mu.Unlock()
				e.log.Info("tunnel up", "addresses", fmt.Sprint(cfg.Addresses), "dns", fmt.Sprint(cfg.DNS), "mtu", cfg.MTU, "peers", len(cfg.Peers))
				return t.Network()
			}
		}
	}
	e.ns.mu.Lock()
	e.ns.err, e.ns.confText = err.Error(), text
	e.ns.mu.Unlock()
	e.log.Error("tunnel not up: torrent traffic stopped until it is", "err", err)
	return netswitch.Down{}
}

// tunnelLoop retries a tunnel that did not come up, and keeps the forwarded port. It idles in
// direct mode (the mode can change at runtime).
func (e *Engine) tunnelLoop() {
	defer e.wg.Done()
	retry := time.NewTimer(e.conf().Tunnel.RetryInterval)
	defer retry.Stop()
	pmp := time.NewTimer(2 * time.Second)
	defer pmp.Stop()
	for {
		select {
		case <-e.stop:
			return
		case <-retry.C:
			retry.Reset(e.conf().Tunnel.RetryInterval)
			if !e.tunnelMode() {
				continue
			}
			e.ns.mu.Lock()
			up := e.ns.tun != nil
			e.ns.mu.Unlock()
			if !up {
				e.reconnectTunnel("retry")
			}
		case <-pmp.C:
			c := e.conf()
			if c.NetworkMode == "tunnel" && c.Tunnel.NATPMP {
				e.renewPort()
			}
			pmp.Reset(c.Tunnel.NATPMPInterval)
		}
	}
}

// reconcileNetwork puts the sockets where the mode says, under the reconnect lock: on the host
// network in direct mode, in the (re)started tunnel in tunnel mode. Every network move goes
// through here, so a late tunnel start cannot override a later switch back to direct.
func (e *Engine) reconcileNetwork(why string) {
	e.ns.reconn.Lock()
	defer e.ns.reconn.Unlock()
	if e.tunnelMode() {
		e.reconnectTunnelLocked(why)
	} else {
		e.toDirectLocked(why)
	}
}

// moveSockets moves the sockets to nw (and port; 0 keeps it). On a change of network, every peer
// connection of the loaded torrents is closed as well: netswitch closes the TCP ones it tracks,
// and this catches uTP ones (their socket changes under them) and anything else the client holds.
func (e *Engine) moveSockets(nw netswitch.Network, port int) error {
	changed := e.socks.Network() != nw
	if err := e.socks.Rebind(nw, port); err != nil {
		return err
	}
	if changed {
		e.closePeerConns()
	}
	return nil
}

func (e *Engine) closePeerConns() int {
	e.mu.Lock()
	ts := make([]*torrent.Torrent, 0, len(e.active))
	for _, a := range e.active {
		ts = append(ts, a.t)
	}
	e.mu.Unlock()
	n := 0
	for _, t := range ts {
		for _, pc := range t.PeerConns() {
			pc.Close()
			n++
		}
	}
	return n
}

// reconnectTunnel (the retry loop, a changed WireGuard config) is reconcileNetwork.
func (e *Engine) reconnectTunnel(why string) { e.reconcileNetwork(why) }

// toDirectLocked moves the sockets to the host network and closes the tunnel. e.ns.reconn is held.
func (e *Engine) toDirectLocked(why string) {
	if e.tunnelMode() {
		// The mode went back to tunnel meanwhile: never leave fail-closed for nothing.
		return
	}
	if e.socks.Network().Name() != "direct" {
		port := e.socks.Port()
		if err := e.moveSockets(netswitch.Host{}, port); err != nil {
			e.log.Error("moving sockets to the host network", "err", err)
			if err := e.moveSockets(netswitch.Host{}, 0); err != nil {
				e.log.Error("moving sockets to the host network on a random port", "err", err)
				return
			}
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
	e.log.Info("network: direct", "reason", why, "peer_port", e.socks.Port())
}

// reconnectTunnelLocked rereads the configuration and brings the tunnel (back) up. An unchanged
// configuration with a working tunnel is a no-op; new keys or peers are applied to the running
// device; a new interface means a new tunnel, and the sockets move to it. e.ns.reconn is held.
func (e *Engine) reconnectTunnelLocked(why string) {
	ctx, cancel := e.waitCtx(context.Background(), 30*time.Second)
	defer cancel()
	text, err := e.wireguardText()
	e.ns.mu.Lock()
	old := e.ns.tun
	same := old != nil && text == e.ns.confText
	e.ns.mu.Unlock()
	if err == nil && same && e.socks.Network().Name() == "tunnel" {
		return
	}
	if err == nil && old != nil && e.socks.Network().Name() == "tunnel" {
		if cfg, perr := tunnel.ParseConfig(text); perr == nil {
			if inPlace, rerr := old.Reconfigure(ctx, cfg); inPlace {
				e.ns.mu.Lock()
				if rerr != nil {
					e.ns.err = rerr.Error()
				} else {
					e.ns.confText, e.ns.err = text, ""
				}
				e.ns.mu.Unlock()
				e.log.Info("tunnel reconfigured in place", "reason", why, "err", rerr)
				return
			}
		}
	}
	// Nothing leaves outside the tunnel while it is being (re)built.
	port := e.socks.Port()
	if e.socks.Network().Name() == "direct" {
		_ = e.moveSockets(netswitch.Down{}, port)
	}
	nw := e.startTunnel(ctx)
	if !e.tunnelMode() {
		// The mode changed while the tunnel came up (reading its config can block): undo.
		e.ns.mu.Lock()
		if t := e.ns.tun; t != nil && t != old {
			e.ns.tun = old
			t.Close()
		}
		e.ns.mu.Unlock()
		e.toDirectLocked("mode changed during tunnel start")
		return
	}
	if err := e.moveSockets(nw, port); err != nil {
		e.log.Error("moving sockets to the new tunnel", "err", err)
		_ = e.moveSockets(netswitch.Down{}, port)
	}
	if old != nil {
		e.ns.mu.Lock()
		if e.ns.tun == old {
			e.ns.tun = nil
		}
		e.ns.mu.Unlock()
		old.Close()
	}
	e.retrackAll()
	e.log.Info("tunnel reconnected", "reason", why, "network", e.socks.Network().Name())
}

// renewPort asks the gateway for the forwarded port (renewing the mapping) and moves the sockets
// to it when it changed.
func (e *Engine) renewPort() {
	e.ns.mu.Lock()
	t := e.ns.tun
	e.ns.mu.Unlock()
	if t == nil {
		return
	}
	gw, err := e.natpmpGateway(t)
	if err != nil {
		e.setNATPMPError(err)
		return
	}
	c := &tunnel.NATPMP{Dial: t.Network(), Gateway: gw}
	ctx, cancel := e.waitCtx(context.Background(), 15*time.Second)
	defer cancel()
	port, err := c.Forward(ctx)
	if err != nil && port == 0 {
		e.setNATPMPError(err)
		return
	}
	ip, ipErr := c.ExternalAddress(ctx)
	e.ns.mu.Lock()
	e.ns.forwarded, e.ns.renewedAt = port, time.Now()
	if ipErr == nil {
		e.ns.publicIP = ip
	}
	if err != nil {
		e.ns.natpmpLastErr = err.Error()
	} else {
		e.ns.natpmpLastErr = ""
	}
	e.ns.mu.Unlock()
	if port != e.socks.Port() {
		_ = e.SetPeerPort(port, "natpmp")
	}
}

func (e *Engine) setNATPMPError(err error) {
	e.ns.mu.Lock()
	changed := e.ns.natpmpLastErr != err.Error()
	e.ns.natpmpLastErr = err.Error()
	e.ns.mu.Unlock()
	if changed {
		e.log.Warn("port forwarding failed", "err", err)
	}
}

func (e *Engine) natpmpGateway(t *tunnel.Tunnel) (netip.Addr, error) {
	if g := e.conf().Tunnel.NATPMPGateway; g != "" {
		return netip.ParseAddr(g)
	}
	if dns := t.Config().DNS; len(dns) > 0 {
		return dns[0], nil
	}
	return netip.Addr{}, errors.New("nat-pmp: no gateway (set nat_pmp_gateway or a DNS in the WireGuard config)")
}

// clientTrackers is the tracker list given to the client for a torrent:
//   - private torrent (known from its info), network.private_tracker_hosts set: only trackers on
//     those hosts (a hard guard against foreign trackers, BEP 27);
//   - info not known yet (a magnet or bare hash), so privacy is not known either: the link's
//     trackers except those on private_tracker_hosts (public trackers take the left=-1 anacrolix
//     announces until the info is in). A record imported from TorrServer without info is likely
//     private: only trackers on private_tracker_hosts, or none when that is not set;
//   - UDP tracker host names resolved here, on the current network: anacrolix resolves them with
//     the system resolver, which in tunnel mode would leak the lookups, and after a move from
//     direct to tunnel would leak the "stopped" to the old names too. With resolve false, names
//     are left out and counted in pending (the caller resolves them later, off the engine lock);
//   - no wss trackers (WebTorrent is off).
func (e *Engine) clientTrackers(rec *store.Record, haveInfo, resolve bool) (trs [][]string, pending int) {
	if rec == nil {
		return nil, 0
	}
	allow := e.conf().PrivateTrackerHosts
	keep := func(tr string) bool {
		switch {
		case haveInfo && rec.Private:
			if len(allow) > 0 && !hostInList(tr, allow) {
				e.log.Warn("private torrent: tracker not in private_tracker_hosts, skipped", "hash", rec.Hash, "tracker", trimSecret(tr))
				return false
			}
			return true
		case haveInfo:
			return true
		case rec.Source == "torrserver":
			return len(allow) > 0 && hostInList(tr, allow)
		default:
			return !hostInList(tr, allow)
		}
	}
	// Pick, then resolve the UDP names of the picked ones in parallel.
	type slot struct {
		tier, i int
		url     string
	}
	tiers := make([][]string, len(rec.Trackers))
	var udp []slot
	for ti, tier := range rec.Trackers {
		for _, tr := range tier {
			if !keep(tr) {
				continue
			}
			kind, ok := trackerKind(tr)
			if !ok {
				continue
			}
			if kind == "udp-name" {
				udp = append(udp, slot{ti, len(tiers[ti]), tr})
			}
			tiers[ti] = append(tiers[ti], tr)
		}
	}
	resolved := make([]string, len(udp))
	if resolve && len(udp) > 0 {
		var wg sync.WaitGroup
		for i, sl := range udp {
			wg.Add(1)
			go func() {
				defer wg.Done()
				resolved[i] = e.resolveUDPTracker(sl.url)
			}()
		}
		wg.Wait()
	}
	for i, sl := range udp {
		tiers[sl.tier][sl.i] = resolved[i] // "" when not resolved (or not tried)
		if resolved[i] == "" {
			pending++
		}
	}
	for _, tier := range tiers {
		var t []string
		for _, tr := range tier {
			if tr != "" {
				t = append(t, tr)
			}
		}
		if len(t) > 0 {
			trs = append(trs, t)
		}
	}
	return trs, pending
}

func hostInList(trackerURL string, hosts []string) bool {
	for _, h := range hosts {
		if hostMatches(trackerURL, h) {
			return true
		}
	}
	return false
}

// trackerKind sorts a tracker URL: "http" (dialled through the network, names included), "udp"
// (an IP literal), "udp-name" (a host name to resolve); ok false for anything else (wss).
func trackerKind(tr string) (string, bool) {
	u, err := url.Parse(tr)
	if err != nil {
		return "", false
	}
	switch strings.ToLower(u.Scheme) {
	case "http", "https":
		return "http", true
	case "udp", "udp4", "udp6":
		if _, err := netip.ParseAddr(u.Hostname()); err == nil {
			return "udp", true
		}
		return "udp-name", true
	}
	return "", false
}

// resolveUDPTracker returns the URL with the host name replaced by an IPv4 address resolved on the
// current network, or "".
func (e *Engine) resolveUDPTracker(tr string) string {
	u, err := url.Parse(tr)
	if err != nil {
		return ""
	}
	ctx, cancel := context.WithTimeout(context.Background(), 10*time.Second)
	defer cancel()
	addrs, err := e.socks.LookupHost(ctx, u.Hostname())
	if err != nil {
		e.log.Warn("tracker host not resolved, skipped for now", "tracker", trimSecret(tr), "network", e.socks.Network().Name(), "err", err)
		return ""
	}
	for _, a := range addrs {
		if ip, err := netip.ParseAddr(a); err == nil && ip.Is4() {
			u.Host = net.JoinHostPort(ip.String(), u.Port())
			return u.String()
		}
	}
	return ""
}

// retrackAll gives loaded torrents their tracker lists again (after the network changed, the
// resolved UDP tracker addresses may have too).
func (e *Engine) retrackAll() {
	e.mu.Lock()
	var as []*Active
	for _, a := range e.active {
		as = append(as, a)
	}
	e.mu.Unlock()
	for _, a := range as {
		e.retrack(a)
	}
}

func (e *Engine) retrack(a *Active) {
	rec := e.meta(a.hashStr)
	if rec == nil {
		return
	}
	trs, unresolved := e.clientTrackers(rec, a.t.Info() != nil, true)
	a.t.ModifyTrackers(trs)
	e.mu.Lock()
	a.unresolved = unresolved
	e.mu.Unlock()
}

// dhtStartingNodes resolves the DHT bootstrap nodes on the current network (the default resolves
// them on the host, outside the tunnel).
func (e *Engine) dhtStartingNodes(network string) dht.StartingNodesGetter {
	return func() ([]dht.Addr, error) {
		ctx, cancel := context.WithTimeout(context.Background(), 15*time.Second)
		defer cancel()
		var out []dht.Addr
		for _, hp := range dht.DefaultGlobalBootstrapHostPorts {
			host, port, err := net.SplitHostPort(hp)
			if err != nil {
				continue
			}
			addrs, err := e.socks.LookupHost(ctx, host)
			if err != nil {
				continue
			}
			for _, a := range addrs {
				ua, err := net.ResolveUDPAddr(network, net.JoinHostPort(a, port))
				if err == nil {
					out = append(out, dht.NewAddr(ua))
				}
			}
		}
		if len(out) == 0 {
			return nil, errors.New("no DHT bootstrap nodes resolved")
		}
		return out, nil
	}
}

func noProxy(*http.Request) (*url.URL, error) { return nil, nil }

// linkClient fetches .torrent links: on the host network by default (they usually point at
// Prowlarr on the local network), through the tunnel when configured so.
func (e *Engine) linkClient() *http.Client {
	c := &http.Client{Timeout: 60 * time.Second}
	if e.tunnelMode() && e.conf().Tunnel.FetchLinksViaTunnel {
		c.Transport = &http.Transport{Proxy: noProxy, DialContext: e.socks.DialContext}
	}
	return c
}

// TunnelHealth is the tunnel part of /t2j/health.
func (e *Engine) tunnelHealth() map[string]any {
	e.ns.mu.Lock()
	t := e.ns.tun
	h := map[string]any{
		"state":          "down",
		"forwarded_port": e.ns.forwarded,
	}
	if !e.ns.renewedAt.IsZero() {
		h["port_renewed_at"] = e.ns.renewedAt.UTC().Format(time.RFC3339)
	}
	if e.ns.publicIP.IsValid() {
		h["public_ip"] = e.ns.publicIP.String()
	}
	errText := e.ns.err
	if errText == "" {
		errText = e.ns.natpmpLastErr
	}
	e.ns.mu.Unlock()
	if errText != "" {
		h["error"] = errText
	}
	if t != nil {
		st := t.Status()
		h["state"] = st.State
		h["endpoint"] = st.Endpoint
		h["rx_bytes"] = st.RxBytes
		h["tx_bytes"] = st.TxBytes
		if !st.LastHandshake.IsZero() {
			h["last_handshake"] = st.LastHandshake.UTC().Format(time.RFC3339)
		}
	}
	return h
}
