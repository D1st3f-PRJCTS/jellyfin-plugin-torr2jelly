package api_test

import (
	"context"
	"crypto/rand"
	"encoding/base64"
	"encoding/binary"
	"encoding/hex"
	"fmt"
	"net"
	"net/http"
	"net/netip"
	"sync/atomic"
	"testing"
	"time"

	"github.com/anacrolix/torrent"
	"github.com/anacrolix/torrent/storage"
	"golang.org/x/crypto/curve25519"
	"golang.zx2c4.com/wireguard/conn"
	"golang.zx2c4.com/wireguard/device"
	"golang.zx2c4.com/wireguard/tun/netstack"

	"t2j-stream/internal/config"
	"t2j-stream/internal/netswitch"
	"t2j-stream/internal/tunnel"
)

func wgKeypair(t testing.TB) (priv, pub [32]byte) {
	t.Helper()
	if _, err := rand.Read(priv[:]); err != nil {
		t.Fatal(err)
	}
	priv[0] &= 248
	priv[31] = priv[31]&127 | 64
	p, err := curve25519.X25519(priv[:], curve25519.Basepoint)
	if err != nil {
		t.Fatal(err)
	}
	copy(pub[:], p)
	return
}

const natpmpPublicPort = 40123

// gw is the VPN side: a WireGuard device on its own netstack at 10.2.0.1, WireGuard on 127.0.0.1,
// NAT-PMP answering on 10.2.0.1:5351.
type gw struct {
	dev  *device.Device
	tnet *netstack.Net
	port int
	pub  [32]byte
	conf string // wg-quick text for the engine

	// NAT-PMP responder controls: the public port handed out, silence, and requests seen.
	pmpPort   atomic.Int32
	pmpSilent atomic.Bool
	pmpUDP    atomic.Int64
	pmpTCP    atomic.Int64
}

func startGW(t testing.TB) *gw { return startGWAddr(t, "10.2.0.2") }

// startGWAddr is a gateway whose client has the tunnel address clientAddr.
func startGWAddr(t testing.TB, clientAddr string) *gw {
	t.Helper()
	cpriv, cpub := wgKeypair(t)
	priv, pub := wgKeypair(t)
	tdev, tnet, err := netstack.CreateNetTUN([]netip.Addr{netip.MustParseAddr("10.2.0.1")}, nil, 1420)
	if err != nil {
		t.Fatal(err)
	}
	dev := device.NewDevice(tdev, conn.NewDefaultBind(), device.NewLogger(device.LogLevelSilent, ""))
	port := freeUDPPort(t)
	err = dev.IpcSet(fmt.Sprintf("private_key=%s\nlisten_port=%d\npublic_key=%s\nallowed_ip=%s/32\n",
		hex.EncodeToString(priv[:]), port, hex.EncodeToString(cpub[:]), clientAddr))
	if err != nil {
		t.Fatal(err)
	}
	if err := dev.Up(); err != nil {
		t.Fatal(err)
	}
	t.Cleanup(dev.Close)
	g := &gw{dev: dev, tnet: tnet, port: port, pub: pub}
	g.pmpPort.Store(natpmpPublicPort)
	g.conf = fmt.Sprintf("[Interface]\nPrivateKey = %s\nAddress = %s/32\nDNS = 10.2.0.1\n\n[Peer]\nPublicKey = %s\nEndpoint = 127.0.0.1:%d\nAllowedIPs = 0.0.0.0/0\nPersistentKeepalive = 1\n",
		base64.StdEncoding.EncodeToString(cpriv[:]), clientAddr, base64.StdEncoding.EncodeToString(pub[:]), port)

	pc, err := tnet.ListenUDP(&net.UDPAddr{Port: 5351})
	if err != nil {
		t.Fatal(err)
	}
	t.Cleanup(func() { pc.Close() })
	go func() {
		buf := make([]byte, 64)
		for {
			n, addr, err := pc.ReadFrom(buf)
			if err != nil {
				return
			}
			if n < 2 {
				continue
			}
			if g.pmpSilent.Load() {
				continue
			}
			switch op := buf[1]; op {
			case 0:
				r := make([]byte, 12)
				r[1] = 128
				copy(r[8:], []byte{203, 0, 113, 7})
				pc.WriteTo(r, addr)
			case 1, 2:
				r := make([]byte, 16)
				r[1] = 128 + op
				copy(r[8:10], buf[4:6])
				if op == 1 {
					g.pmpUDP.Add(1)
				} else {
					g.pmpTCP.Add(1)
				}
				binary.BigEndian.PutUint16(r[10:12], uint16(g.pmpPort.Load()))
				binary.BigEndian.PutUint32(r[12:16], 60)
				pc.WriteTo(r, addr)
			}
		}
	}()
	return g
}

func freeUDPPort(t testing.TB) int {
	t.Helper()
	pc, err := net.ListenPacket("udp4", "127.0.0.1:0")
	if err != nil {
		t.Fatal(err)
	}
	defer pc.Close()
	return pc.LocalAddr().(*net.UDPAddr).Port
}

// gwSeeder is an anacrolix client living inside the gateway's netstack, listening on 10.2.0.1:6881
// through netswitch.
func gwSeeder(t testing.TB, g *gw, torrents ...*swarmTorrent) *torrent.Client {
	t.Helper()
	dir := t.TempDir()
	set, err := netswitch.NewSet(tunnel.NewNetwork(g.tnet), []string{"tcp4"}, nil, 6881)
	if err != nil {
		t.Fatal(err)
	}
	cfg := torrent.NewDefaultClientConfig()
	cfg.DataDir = dir
	cfg.DefaultStorage = storage.NewFile(dir)
	cfg.NoDHT, cfg.DisableTrackers, cfg.DisableIPv6, cfg.DisableUTP, cfg.DisableTCP = true, true, true, true, true
	cfg.NoDefaultPortForwarding = true
	cfg.Seed = true
	cfg.Slogger = discardLogger()
	for _, s := range torrents {
		s.writeTo(t, dir)
	}
	cl, err := torrent.NewClient(cfg)
	if err != nil {
		t.Fatal(err)
	}
	t.Cleanup(func() { cl.Close(); set.Close() })
	for _, l := range set.Listeners() {
		cl.AddListener(l)
		cl.AddDialer(&netswitch.Dialer{Net: l.Network(), Set: set})
	}
	for _, s := range torrents {
		tt, err := cl.AddTorrent(mustMI(t, s))
		if err != nil {
			t.Fatal(err)
		}
		waitFor(t, "gateway seeder data", 20*time.Second, func() bool { return tt.BytesCompleted() == tt.Length() })
	}
	return cl
}

// hostCounter is a plain TCP listener on the host network that counts connections.
type hostCounter struct {
	ln net.Listener
	n  atomic.Int64
}

func newHostCounter(t testing.TB) *hostCounter {
	ln, err := net.Listen("tcp4", "127.0.0.1:0")
	if err != nil {
		t.Fatal(err)
	}
	h := &hostCounter{ln: ln}
	t.Cleanup(func() { ln.Close() })
	go func() {
		for {
			c, err := ln.Accept()
			if err != nil {
				return
			}
			h.n.Add(1)
			c.Close()
		}
	}()
	return h
}

func (h *hostCounter) addr() *net.TCPAddr { return h.ln.Addr().(*net.TCPAddr) }

func tunnelHealth(v *env) map[string]any {
	n := v.health()["network"].(map[string]any)
	tun, _ := n["tunnel"].(map[string]any)
	return tun
}

func tunnelEnv(t testing.TB, conf string, mod func(*config.Config)) *env {
	return newEnv(t, func(c *config.Config) {
		c.NetworkMode = "tunnel"
		c.Tunnel.WireguardConf = conf
		c.Tunnel.NATPMP = true
		// As under the plugin: uTP on (a UDP socket in the tunnel) and no fixed peer port.
		c.EnableUTP = true
		c.PeerPort = 0
		if mod != nil {
			mod(c)
		}
	})
}

func TestEngineTunnelEndToEnd(t *testing.T) {
	g := startGW(t)
	tor := mkSwarmTorrent(t, "Show T", nil,
		swarmFile{"Episode 1.mkv", randBytes(900_001)},
		swarmFile{"Episode 2.mkv", randBytes(400_003)})
	gwSeeder(t, g, tor)
	v := tunnelEnv(t, g.conf, nil)

	// The tunnel comes up and the NAT-PMP port is taken as the peer port (first renewal ~2 s in).
	waitFor(t, "tunnel up and port forwarded", 20*time.Second, func() bool {
		th := tunnelHealth(v)
		return th != nil && th["state"] == "up" && int(th["forwarded_port"].(float64)) == natpmpPublicPort && v.e.PeerPort() == natpmpPublicPort
	})
	h := v.health()
	th := h["network"].(map[string]any)["tunnel"].(map[string]any)
	if h["status"] != "ok" || h["network"].(map[string]any)["mode"] != "tunnel" ||
		int(h["network"].(map[string]any)["peer_port"].(float64)) != natpmpPublicPort ||
		h["network"].(map[string]any)["port_source"] != "natpmp" || th["public_ip"] != "203.0.113.7" {
		t.Errorf("health %v", h)
	}
	if v.e.Client().ListenAddrs() == nil {
		t.Log("no listen addrs") // informational: the sockets are ours, not the client's
	}

	if code, body := v.upload(map[string]string{"save": "1"}, nil, tor.File); code != 200 {
		t.Fatal(code, body)
	}
	a, err := v.e.Resolve(context.Background(), tor.Hash, "test")
	if err != nil {
		t.Fatal(err)
	}
	a.Torrent().AddPeers([]torrent.PeerInfo{{Addr: &net.TCPAddr{IP: net.IPv4(10, 2, 0, 1), Port: 6881}, Trusted: true}})

	data1, _ := fileByID(tor, 1)
	code, hdr, body := v.do("GET", fmt.Sprintf("/stream?link=%s&index=1&play", hexOf(tor.Hash)), nil, map[string]string{"Range": "bytes=300000-399999"})
	if code != 206 || string(body) != string(data1[300000:400000]) || hdr.Get("Content-Range") != fmt.Sprintf("bytes 300000-399999/%d", len(data1)) {
		t.Fatalf("range through the tunnel: %d (%d bytes)", code, len(body))
	}
	data2, _ := fileByID(tor, 2)
	code, _, body = v.do("GET", fmt.Sprintf("/stream?link=%s&index=2&play", hexOf(tor.Hash)), nil, nil)
	if code != 200 || string(body) != string(data2) {
		t.Fatalf("full file through the tunnel: %d (%d bytes)", code, len(body))
	}
	if st := tunnelHealth(v); st["rx_bytes"].(float64) < 450_000 {
		t.Errorf("tunnel rx_bytes %v: traffic did not go through the tunnel", st["rx_bytes"])
	}
}

// 5b: the gateway disappears while the engine runs; nothing may leave on the host network.
func TestEngineTunnelGatewayGoesAway(t *testing.T) {
	g := startGW(t)
	tor := mkSwarmTorrent(t, "Show G", nil, swarmFile{"", randBytes(300_000)})
	gwSeeder(t, g, tor)
	v := tunnelEnv(t, g.conf, nil)
	waitFor(t, "tunnel up", 20*time.Second, func() bool { th := tunnelHealth(v); return th != nil && th["state"] == "up" })
	v.upload(map[string]string{"save": "1"}, nil, tor.File)
	a, _ := v.e.Resolve(context.Background(), tor.Hash, "test")
	hc := newHostCounter(t)
	// While up, an address on the host network is still not reachable: it is dialled inside the tunnel.
	a.Torrent().AddPeers([]torrent.PeerInfo{{Addr: hc.addr(), Trusted: true}})
	time.Sleep(1500 * time.Millisecond)
	if hc.n.Load() != 0 {
		t.Fatalf("host listener got %d connections while the tunnel was up", hc.n.Load())
	}
	g.dev.Close()
	a.Torrent().AddPeers([]torrent.PeerInfo{{Addr: hc.addr(), Trusted: true}, {Addr: &net.TCPAddr{IP: net.IPv4(127, 0, 0, 1), Port: hc.addr().Port}}})
	time.Sleep(1500 * time.Millisecond)
	if hc.n.Load() != 0 {
		t.Fatalf("host listener got %d connections after the gateway died", hc.n.Load())
	}
}

// 5a: a tunnel that never comes up (nobody answers WireGuard) or a broken config.
func TestEngineTunnelDownFailsClosed(t *testing.T) {
	cached := mkSwarmTorrent(t, "Cached.mkv", nil, swarmFile{"", randBytes(250_000)})
	uncached := mkSwarmTorrent(t, "Uncached.mkv", nil, swarmFile{"", randBytes(250_000)})
	host := newSeeder(t, cached, uncached)

	// First run, direct: pull "cached" completely into the cache, store both.
	dataDir, cacheDir := t.TempDir(), t.TempDir()
	pin := func(c *config.Config) { c.DataDir, c.CacheDir = dataDir, cacheDir }
	v1 := newEnv(t, pin)
	for _, tor := range []*swarmTorrent{cached, uncached} {
		if code, body := v1.upload(map[string]string{"save": "1"}, nil, tor.File); code != 200 {
			t.Fatal(code, body)
		}
	}
	a, err := v1.e.Resolve(context.Background(), cached.Hash, "test")
	if err != nil {
		t.Fatal(err)
	}
	a.Torrent().AddClientPeer(host)
	code, _, body := v1.do("GET", fmt.Sprintf("/stream?link=%s&index=1&play", hexOf(cached.Hash)), nil, nil)
	if code != 200 || string(body) != string(cached.Files[0].Data) {
		t.Fatalf("priming: %d", code)
	}
	waitFor(t, "cache to hold the file", 5*time.Second, func() bool { return v1.e.Cache().TorrentBytes(cached.Hash) >= int64(len(cached.Files[0].Data)) })
	v1.close()

	_, pub := wgKeypair(t)
	priv, _ := wgKeypair(t)
	deadEndpoint := fmt.Sprintf("127.0.0.1:%d", freeUDPPort(t)) // nobody listens
	deadConf := fmt.Sprintf("[Interface]\nPrivateKey = %s\nAddress = 10.2.0.2/32\nDNS = 10.2.0.1\n\n[Peer]\nPublicKey = %s\nEndpoint = %s\nAllowedIPs = 0.0.0.0/0\nPersistentKeepalive = 1\n",
		base64.StdEncoding.EncodeToString(priv[:]), base64.StdEncoding.EncodeToString(pub[:]), deadEndpoint)

	for name, conf := range map[string]string{"nobody answers": deadConf, "invalid config": "this is not a wireguard config\n"} {
		t.Run(name, func(t *testing.T) {
			hc := newHostCounter(t)
			v := tunnelEnv(t, conf, pin)
			h := v.health()
			if h["status"] != "degraded" {
				t.Fatalf("status %v", h["status"])
			}
			if reason, _ := h["status_reason"].(string); reason == "" {
				t.Errorf("no status_reason: %v", h)
			}
			th := tunnelHealth(v)
			if th["state"] == "up" {
				t.Fatalf("tunnel state %v", th["state"])
			}
			if name == "invalid config" && (th["state"] != "down" || th["error"] == "") {
				t.Errorf("tunnel health %v", th)
			}

			// The cached torrent is served from disk with no peers at all.
			ah, err := v.e.Resolve(context.Background(), cached.Hash, "test")
			if err != nil {
				t.Fatal(err)
			}
			code, _, body := v.do("GET", fmt.Sprintf("/stream?link=%s&index=1&play", hexOf(cached.Hash)), nil, map[string]string{"Range": "bytes=1000-99999"})
			if code != 206 || string(body) != string(cached.Files[0].Data[1000:100000]) {
				t.Errorf("cached range while down: %d (%d bytes)", code, len(body))
			}
			// The other one is not available, and nothing connects to the host-network seeder.
			bu, err := v.e.Resolve(context.Background(), uncached.Hash, "test")
			if err != nil {
				t.Fatal(err)
			}
			bu.Torrent().AddClientPeer(host)
			bu.Torrent().AddPeers([]torrent.PeerInfo{{Addr: hc.addr(), Trusted: true}})
			ah.Torrent().AddPeers([]torrent.PeerInfo{{Addr: hc.addr(), Trusted: true}})
			ctx, cancel := context.WithTimeout(context.Background(), 2*time.Second)
			defer cancel()
			req, _ := http.NewRequestWithContext(ctx, "GET", fmt.Sprintf("%s/stream?link=%s&index=1&play", v.ts.URL, hexOf(uncached.Hash)), nil)
			req.Header.Set("Range", "bytes=0-9999")
			if resp, err := v.ts.Client().Do(req); err == nil {
				b := make([]byte, 10000)
				n, rerr := readFull(resp.Body, b)
				resp.Body.Close()
				if rerr == nil && n == 10000 {
					t.Error("uncached data was served while the tunnel is down")
				}
			}
			if n := hc.n.Load(); n != 0 {
				t.Errorf("host listener got %d connections", n)
			}
			for _, tt := range host.Torrents() {
				if p := tt.Stats().TotalPeers; p != 0 {
					t.Errorf("host seeder %s sees %d peers", tt.Name(), p)
				}
			}
			if v.e.Cache().TorrentBytes(uncached.Hash) != 0 {
				t.Error("bytes of the uncached torrent appeared")
			}
		})
	}
}

func readFull(r interface{ Read([]byte) (int, error) }, b []byte) (int, error) {
	n := 0
	for n < len(b) {
		m, err := r.Read(b[n:])
		n += m
		if err != nil {
			return n, err
		}
	}
	return n, nil
}
