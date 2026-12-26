package tunnel

import (
	"bufio"
	"context"
	"errors"
	"fmt"
	"log/slog"
	"net"
	"net/netip"
	"strconv"
	"strings"
	"sync"
	"time"

	"golang.zx2c4.com/wireguard/conn"
	"golang.zx2c4.com/wireguard/device"
	"golang.zx2c4.com/wireguard/tun/netstack"
)

// Tunnel is a running WireGuard device with its own network stack. The only traffic on the host
// network is WireGuard's own UDP to the peer endpoints.
type Tunnel struct {
	log *slog.Logger

	mu   sync.Mutex
	cfg  *Config
	dev  *device.Device
	tnet *netstack.Net
	tdev interface{ Close() error }
}

// Up starts the tunnel. Endpoint host names are resolved on the host network (that is the one
// lookup outside the tunnel; use IP endpoints to avoid even that).
func Up(ctx context.Context, cfg *Config, log *slog.Logger) (*Tunnel, error) {
	endpoints, err := resolveEndpoints(ctx, cfg)
	if err != nil {
		return nil, err
	}
	var addrs []netip.Addr
	for _, p := range cfg.Addresses {
		addrs = append(addrs, p.Addr())
	}
	tdev, tnet, err := netstack.CreateNetTUN(addrs, cfg.DNS, cfg.MTU)
	if err != nil {
		return nil, fmt.Errorf("creating netstack: %w", err)
	}
	wl := log.With("component", "wireguard")
	logger := &device.Logger{
		Verbosef: func(f string, a ...any) { wl.Debug(fmt.Sprintf(f, a...)) },
		Errorf:   func(f string, a ...any) { wl.Warn(fmt.Sprintf(f, a...)) },
	}
	dev := device.NewDevice(tdev, conn.NewDefaultBind(), logger)
	if err := dev.IpcSet(cfg.ipc(endpoints)); err != nil {
		dev.Close()
		return nil, fmt.Errorf("configuring device: %w", sanitize(err))
	}
	if err := dev.Up(); err != nil {
		dev.Close()
		return nil, fmt.Errorf("bringing device up: %w", err)
	}
	return &Tunnel{log: wl, cfg: cfg, dev: dev, tnet: tnet, tdev: tdev}, nil
}

func resolveEndpoints(ctx context.Context, cfg *Config) ([]netip.AddrPort, error) {
	var out []netip.AddrPort
	for i, p := range cfg.Peers {
		host, port, err := splitHostPort(p.Endpoint)
		if err != nil {
			return nil, fmt.Errorf("[Peer] %d: %w", i+1, err)
		}
		ip, err := netip.ParseAddr(host)
		if err != nil {
			ips, err := net.DefaultResolver.LookupNetIP(ctx, "ip4", host)
			if err != nil || len(ips) == 0 {
				return nil, fmt.Errorf("[Peer] %d: resolving endpoint: %v", i+1, err)
			}
			ip = ips[0]
		}
		out = append(out, netip.AddrPortFrom(ip.Unmap(), uint16(port)))
	}
	return out, nil
}

// sanitize keeps key material out of errors from the UAPI parser.
func sanitize(err error) error {
	s := err.Error()
	if i := strings.Index(s, "="); i >= 0 {
		s = s[:i]
	}
	return errors.New(s)
}

// Reconfigure applies a new configuration. When the interface (addresses, DNS, MTU) is the same,
// the device takes the new keys and peers in place and the network stays; otherwise it returns
// false and the caller brings up a new tunnel.
func (t *Tunnel) Reconfigure(ctx context.Context, cfg *Config) (bool, error) {
	t.mu.Lock()
	defer t.mu.Unlock()
	if !t.cfg.sameInterface(cfg) {
		return false, nil
	}
	endpoints, err := resolveEndpoints(ctx, cfg)
	if err != nil {
		return true, err
	}
	if err := t.dev.IpcSet(cfg.ipc(endpoints)); err != nil {
		return true, fmt.Errorf("configuring device: %w", sanitize(err))
	}
	t.cfg = cfg
	return true, nil
}

func (t *Tunnel) Close() {
	t.mu.Lock()
	defer t.mu.Unlock()
	t.dev.Close()
}

// Config is the configuration in use.
func (t *Tunnel) Config() *Config {
	t.mu.Lock()
	defer t.mu.Unlock()
	return t.cfg
}

// Status of the device.
type Status struct {
	State         string    `json:"state"` // up, connecting, down
	LastHandshake time.Time `json:"-"`
	Endpoint      string    `json:"endpoint,omitempty"`
	RxBytes       int64     `json:"rx_bytes"`
	TxBytes       int64     `json:"tx_bytes"`
}

// A handshake older than this (WireGuard rekeys every two minutes while traffic flows) means the
// peer does not answer.
const staleHandshake = 3 * time.Minute

func (t *Tunnel) Status() Status {
	t.mu.Lock()
	dev := t.dev
	t.mu.Unlock()
	st := Status{State: "connecting"}
	out, err := dev.IpcGet()
	if err != nil {
		st.State = "down"
		return st
	}
	var sec, nsec int64
	sc := bufio.NewScanner(strings.NewReader(out))
	for sc.Scan() {
		k, v, _ := strings.Cut(sc.Text(), "=")
		switch k {
		case "last_handshake_time_sec":
			sec, _ = strconv.ParseInt(v, 10, 64)
		case "last_handshake_time_nsec":
			nsec, _ = strconv.ParseInt(v, 10, 64)
		case "rx_bytes":
			n, _ := strconv.ParseInt(v, 10, 64)
			st.RxBytes += n
		case "tx_bytes":
			n, _ := strconv.ParseInt(v, 10, 64)
			st.TxBytes += n
		case "endpoint":
			st.Endpoint = v
		}
	}
	if sec > 0 {
		st.LastHandshake = time.Unix(sec, nsec)
		if time.Since(st.LastHandshake) < staleHandshake {
			st.State = "up"
		} else {
			st.State = "down"
		}
	}
	return st
}

// Network is the tunnel as a netswitch.Network.
func (t *Tunnel) Network() *Network { return &Network{tnet: t.tnet} }

// Net is the tunnel's network stack (for tests and NAT-PMP).
func (t *Tunnel) Net() *netstack.Net { return t.tnet }

// Network implements netswitch.Network over the tunnel's netstack.
type Network struct{ tnet *netstack.Net }

// NewNetwork wraps any netstack (tests use it for the gateway side of a tunnel).
func NewNetwork(tnet *netstack.Net) *Network { return &Network{tnet: tnet} }

func (n *Network) Name() string { return "tunnel" }

func (n *Network) ListenTCP(_ string, port int) (net.Listener, error) {
	return n.tnet.ListenTCP(&net.TCPAddr{Port: port})
}

func (n *Network) ListenUDP(_ string, port int) (net.PacketConn, error) {
	return n.tnet.ListenUDP(&net.UDPAddr{Port: port})
}

func (n *Network) DialContext(ctx context.Context, network, addr string) (net.Conn, error) {
	return n.tnet.DialContext(ctx, network, addr)
}

func (n *Network) LookupHost(ctx context.Context, host string) ([]string, error) {
	return n.tnet.LookupContextHost(ctx, host)
}
