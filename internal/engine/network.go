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

	"t2j-stream/internal/netswitch"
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

// reconnectTunnel rereads the configuration and brings the tunnel (back) up. An unchanged
// configuration with a working tunnel is a no-op; new keys or peers are applied to the running
// device; a new interface means a new tunnel, and the sockets move to it.
func (e *Engine) reconnectTunnel(why string) {
	e.ns.reconn.Lock()
	defer e.ns.reconn.Unlock()
	if !e.tunnelMode() {
		return
	}
	ctx, cancel := e.waitCtx(context.Background(), 30*time.Second)
	defer cancel()
	text, err := e.wireguardText()
	e.ns.mu.Lock()
	old := e.ns.tun
	same := old != nil && text == e.ns.confText
	e.ns.mu.Unlock()
	if err == nil && same {
		return
	}
	if err == nil && old != nil {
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
	nw := e.startTunnel(ctx)
	port := e.socks.Port()
	if err := e.socks.Rebind(nw, port); err != nil {
		e.log.Error("moving sockets to the new tunnel", "err", err)
		_ = e.socks.Rebind(netswitch.Down{}, port)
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

// clientTrackers is the tracker list given to the client. In tunnel mode the host names of UDP
// trackers are resolved here, through the tunnel's DNS: anacrolix resolves them with the host
// resolver otherwise, which would leak the lookups outside the tunnel. A tracker that cannot be
// resolved is left out. HTTP trackers are dialled through the tunnel, names included.
func (e *Engine) clientTrackers(tiers [][]string) [][]string {
	if !e.tunnelMode() {
		return tiers
	}
	var out [][]string
	for _, tier := range tiers {
		var t []string
		for _, tr := range tier {
			if r, ok := e.resolveUDPTracker(tr); ok {
				t = append(t, r)
			}
		}
		if len(t) > 0 {
			out = append(out, t)
		}
	}
	return out
}

func (e *Engine) resolveUDPTracker(tr string) (string, bool) {
	u, err := url.Parse(tr)
	if err != nil {
		return "", false
	}
	switch strings.ToLower(u.Scheme) {
	case "udp", "udp4", "udp6":
	case "http", "https":
		return tr, true
	default:
		// wss and the like: not through the tunnel, so not at all.
		return "", false
	}
	host := u.Hostname()
	if _, err := netip.ParseAddr(host); err == nil {
		return tr, true
	}
	ctx, cancel := context.WithTimeout(context.Background(), 10*time.Second)
	defer cancel()
	addrs, err := e.socks.LookupHost(ctx, host)
	if err != nil {
		e.log.Warn("tracker host not resolved through the tunnel, skipped", "tracker", trimSecret(tr), "err", err)
		return "", false
	}
	for _, a := range addrs {
		if ip, err := netip.ParseAddr(a); err == nil && ip.Is4() {
			u.Host = net.JoinHostPort(ip.String(), u.Port())
			return u.String(), true
		}
	}
	return "", false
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
		rec := e.meta(a.hashStr)
		if rec == nil {
			continue
		}
		a.t.ModifyTrackers(e.clientTrackers(rec.Trackers))
	}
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
