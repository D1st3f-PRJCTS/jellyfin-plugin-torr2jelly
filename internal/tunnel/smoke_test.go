package tunnel

import (
	"context"
	"crypto/rand"
	"encoding/base64"
	"encoding/binary"
	"encoding/hex"
	"fmt"
	"io"
	"log/slog"
	"net"
	"net/netip"
	"testing"
	"time"

	"golang.org/x/crypto/curve25519"
	"golang.zx2c4.com/wireguard/conn"
	"golang.zx2c4.com/wireguard/device"
	"golang.zx2c4.com/wireguard/tun/netstack"
)

func keypair(t *testing.T) (priv, pub [32]byte) {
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

// gateway is the "VPN server" side: a WireGuard device on its own netstack at 10.2.0.1, listening
// for WireGuard on 127.0.0.1.
type gateway struct {
	dev  *device.Device
	tnet *netstack.Net
	port int
	pub  [32]byte
}

func startGateway(t *testing.T, clientPub [32]byte) *gateway {
	t.Helper()
	priv, pub := keypair(t)
	tdev, tnet, err := netstack.CreateNetTUN([]netip.Addr{netip.MustParseAddr("10.2.0.1")}, nil, 1420)
	if err != nil {
		t.Fatal(err)
	}
	dev := device.NewDevice(tdev, conn.NewDefaultBind(), device.NewLogger(device.LogLevelSilent, ""))
	// Find a free UDP port for WireGuard on the host.
	pc, err := net.ListenPacket("udp4", "127.0.0.1:0")
	if err != nil {
		t.Fatal(err)
	}
	port := pc.LocalAddr().(*net.UDPAddr).Port
	pc.Close()
	ipc := fmt.Sprintf("private_key=%s\nlisten_port=%d\npublic_key=%s\nallowed_ip=10.2.0.2/32\n",
		hex.EncodeToString(priv[:]), port, hex.EncodeToString(clientPub[:]))
	if err := dev.IpcSet(ipc); err != nil {
		t.Fatal(err)
	}
	if err := dev.Up(); err != nil {
		t.Fatal(err)
	}
	t.Cleanup(dev.Close)
	return &gateway{dev: dev, tnet: tnet, port: port, pub: pub}
}

// serveNATPMP answers NAT-PMP on the gateway like ProtonVPN: public address 203.0.113.7, every
// mapping gets publicPort.
func (g *gateway) serveNATPMP(t *testing.T, publicPort uint16) {
	pc, err := g.tnet.ListenUDP(&net.UDPAddr{Port: natpmpPort})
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
			switch op := buf[1]; op {
			case 0:
				resp := make([]byte, 12)
				resp[1] = 128
				copy(resp[8:], []byte{203, 0, 113, 7})
				pc.WriteTo(resp, addr)
			case 1, 2:
				resp := make([]byte, 16)
				resp[1] = 128 + op
				copy(resp[8:10], buf[4:6])
				binary.BigEndian.PutUint16(resp[10:12], publicPort)
				copy(resp[12:16], buf[8:12])
				pc.WriteTo(resp, addr)
			}
		}
	}()
}

func TestSmokeTunnelTCPAndNATPMP(t *testing.T) {
	cpriv, cpub := keypair(t)
	gw := startGateway(t, cpub)
	gw.serveNATPMP(t, 40123)

	// TCP echo on the gateway.
	ln, err := gw.tnet.ListenTCP(&net.TCPAddr{Port: 8080})
	if err != nil {
		t.Fatal(err)
	}
	defer ln.Close()
	go func() {
		for {
			c, err := ln.Accept()
			if err != nil {
				return
			}
			go func() { io.Copy(c, c); c.Close() }()
		}
	}()

	conf := fmt.Sprintf("[Interface]\nPrivateKey = %s\nAddress = 10.2.0.2/32\nDNS = 10.2.0.1\n\n[Peer]\nPublicKey = %s\nEndpoint = 127.0.0.1:%d\nAllowedIPs = 0.0.0.0/0\nPersistentKeepalive = 25\n",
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

	c, err := tun.Network().DialContext(ctx, "tcp4", "10.2.0.1:8080")
	if err != nil {
		t.Fatalf("dial through tunnel: %v", err)
	}
	msg := []byte("hello through wireguard")
	c.Write(msg)
	got := make([]byte, len(msg))
	if _, err := io.ReadFull(c, got); err != nil || string(got) != string(msg) {
		t.Fatalf("echo: %q %v", got, err)
	}
	c.Close()
	if st := tun.Status(); st.State != "up" {
		t.Fatalf("state %q after traffic", st.State)
	}

	pmp := &NATPMP{Dial: tun.Network(), Gateway: netip.MustParseAddr("10.2.0.1")}
	port, err := pmp.Forward(ctx)
	if err != nil || port != 40123 {
		t.Fatalf("forward: %d %v", port, err)
	}
	ip, err := pmp.ExternalAddress(ctx)
	if err != nil || ip.String() != "203.0.113.7" {
		t.Fatalf("external address: %v %v", ip, err)
	}

	// The forwarded port reaches us: the gateway dials 10.2.0.2:40123 on our netstack.
	cl, err := tun.Network().ListenTCP("tcp4", 40123)
	if err != nil {
		t.Fatal(err)
	}
	defer cl.Close()
	go func() {
		c, err := cl.Accept()
		if err == nil {
			c.Write([]byte("in"))
			c.Close()
		}
	}()
	in, err := gw.tnet.DialContext(ctx, "tcp4", "10.2.0.2:40123")
	if err != nil {
		t.Fatalf("incoming through tunnel: %v", err)
	}
	b, _ := io.ReadAll(in)
	if string(b) != "in" {
		t.Fatalf("incoming read %q", b)
	}
}
