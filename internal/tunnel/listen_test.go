package tunnel

import (
	"context"
	"encoding/base64"
	"fmt"
	"io"
	"log/slog"
	"net"
	"net/netip"
	"testing"
	"time"
)

// Listening in the tunnel names an IPv4 address: without one the netstack cannot tell the
// protocol (UDP on port 0 panicked: "invalid protocol number = 0") or picks IPv6.
func TestTunnelListenPortZeroAndInbound(t *testing.T) {
	cpriv, cpub := keypair(t)
	gw := startGateway(t, cpub)
	conf := fmt.Sprintf("[Interface]\nPrivateKey = %s\nAddress = 10.2.0.2/32\nDNS = 10.2.0.1\n\n[Peer]\nPublicKey = %s\nEndpoint = 127.0.0.1:%d\nAllowedIPs = 0.0.0.0/0\nPersistentKeepalive = 1\n",
		base64.StdEncoding.EncodeToString(cpriv[:]), base64.StdEncoding.EncodeToString(gw.pub[:]), gw.port)
	cfg, err := ParseConfig(conf)
	if err != nil {
		t.Fatal(err)
	}
	ctx, cancel := context.WithTimeout(context.Background(), 20*time.Second)
	defer cancel()
	tun, err := Up(ctx, cfg, slog.New(slog.NewTextHandler(io.Discard, nil)))
	if err != nil {
		t.Fatal(err)
	}
	defer tun.Close()
	nw := tun.Network()

	// Port 0: an ephemeral port, on the tunnel's IPv4 address, no panic.
	u, err := nw.ListenUDP("udp4", 0)
	if err != nil {
		t.Fatal(err)
	}
	ua := u.LocalAddr().(*net.UDPAddr)
	if ua.Port == 0 || !ua.IP.Equal(net.IPv4(10, 2, 0, 2)) {
		t.Errorf("udp local addr %v", ua)
	}
	l, err := nw.ListenTCP("tcp4", 0)
	if err != nil {
		t.Fatal(err)
	}
	if la := l.Addr().(*net.TCPAddr); la.Port == 0 || la.IP.To4() == nil {
		t.Errorf("tcp local addr %v", la)
	}
	l.Close()

	// Datagrams to the tunnel address and that port arrive (what a forwarded port sends).
	got := make(chan string, 1)
	go func() {
		buf := make([]byte, 64)
		n, _, err := u.ReadFrom(buf)
		if err == nil {
			got <- string(buf[:n])
		}
	}()
	out, err := gw.tnet.DialUDPAddrPort(netip.AddrPort{}, netip.AddrPortFrom(netip.MustParseAddr("10.2.0.2"), uint16(ua.Port)))
	if err != nil {
		t.Fatal(err)
	}
	defer out.Close()
	deadline := time.After(10 * time.Second)
	for {
		out.Write([]byte("inbound"))
		select {
		case s := <-got:
			if s != "inbound" {
				t.Fatalf("got %q", s)
			}
			u.Close()
			// A fixed port the same way (the NAT-PMP port).
			u2, err := nw.ListenUDP("udp4", 40123)
			if err != nil || u2.LocalAddr().(*net.UDPAddr).Port != 40123 {
				t.Fatalf("fixed port: %v %v", u2, err)
			}
			u2.Close()
			// A network without a known address (the gateway side in tests): port 0 must not
			// panic either, and TCP still accepts.
			g, err := NewNetwork(gw.tnet).ListenUDP("udp4", 0)
			if err != nil || g.LocalAddr().(*net.UDPAddr).Port == 0 {
				t.Fatalf("udp, no address, port 0: %v %v", g, err)
			}
			g.Close()
			gl, err := NewNetwork(gw.tnet).ListenTCP("tcp4", 0)
			if err != nil {
				t.Fatal(err)
			}
			defer gl.Close()
			go func() {
				if c, err := gl.Accept(); err == nil {
					c.Write([]byte("ok"))
					c.Close()
				}
			}()
			c, err := nw.DialContext(ctx, "tcp4", fmt.Sprintf("10.2.0.1:%d", gl.Addr().(*net.TCPAddr).Port))
			if err != nil {
				t.Fatalf("dial the gateway's no-address listener: %v", err)
			}
			b, _ := io.ReadAll(c)
			if string(b) != "ok" {
				t.Fatalf("read %q", b)
			}
			// And a listener on the tunnel address takes connections from the gateway.
			cl, err := nw.ListenTCP("tcp4", 0)
			if err != nil {
				t.Fatal(err)
			}
			defer cl.Close()
			go func() {
				if c, err := cl.Accept(); err == nil {
					c.Write([]byte("in"))
					c.Close()
				}
			}()
			in, err := gw.tnet.DialContext(ctx, "tcp4", fmt.Sprintf("10.2.0.2:%d", cl.Addr().(*net.TCPAddr).Port))
			if err != nil {
				t.Fatalf("dial the tunnel listener from the gateway: %v", err)
			}
			b, _ = io.ReadAll(in)
			if string(b) != "in" {
				t.Fatalf("inbound read %q", b)
			}
			return
		case <-time.After(200 * time.Millisecond):
		case <-deadline:
			t.Fatal("no datagram through the tunnel to the listening port")
		}
	}
}
