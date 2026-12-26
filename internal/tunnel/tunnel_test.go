package tunnel

import (
	"context"
	"encoding/base64"
	"encoding/binary"
	"encoding/hex"
	"fmt"
	"io"
	"log/slog"
	"net"
	"net/netip"
	"strings"
	"sync/atomic"
	"testing"
	"time"

	"golang.zx2c4.com/wireguard/tun/netstack"
)

func b64(k [32]byte) string { return base64.StdEncoding.EncodeToString(k[:]) }

func wgConf(priv, peerPub [32]byte, endpoint string, extra string) string {
	return fmt.Sprintf("[Interface]\nPrivateKey = %s\nAddress = 10.2.0.2/32\nDNS = 10.2.0.1\n\n[Peer]\nPublicKey = %s\nEndpoint = %s\nAllowedIPs = 0.0.0.0/0\nPersistentKeepalive = 25\n%s",
		b64(priv), b64(peerPub), endpoint, extra)
}

func discard() *slog.Logger { return slog.New(slog.NewTextHandler(io.Discard, nil)) }

func serveEcho(t *testing.T, tnet *netstack.Net, port int) {
	t.Helper()
	ln, err := tnet.ListenTCP(&net.TCPAddr{Port: port})
	if err != nil {
		t.Fatal(err)
	}
	t.Cleanup(func() { ln.Close() })
	go func() {
		for {
			c, err := ln.Accept()
			if err != nil {
				return
			}
			go func() { io.Copy(c, c); c.Close() }()
		}
	}()
}

func echoOK(t *testing.T, tun *Tunnel, addr string) bool {
	t.Helper()
	ctx, cancel := context.WithTimeout(context.Background(), 10*time.Second)
	defer cancel()
	c, err := tun.Network().DialContext(ctx, "tcp4", addr)
	if err != nil {
		t.Logf("dial %s: %v", addr, err)
		return false
	}
	defer c.Close()
	c.SetDeadline(time.Now().Add(5 * time.Second))
	c.Write([]byte("ping"))
	b := make([]byte, 4)
	_, err = io.ReadFull(c, b)
	return err == nil && string(b) == "ping"
}

// ---- ParseConfig ------------------------------------------------------------------------------

func TestParseConfigFull(t *testing.T) {
	priv, _ := keypair(t)
	_, pub := keypair(t)
	psk, _ := keypair(t)
	text := fmt.Sprintf(`# a comment
[Interface]
PrivateKey = %s ; trailing comment
Address = 10.2.0.2/32, fd00::2/128
Address = 192.168.50.3
DNS = 10.2.0.1, 1.1.1.1
DNS = search.example
MTU = 1380
ListenPort = 51820
PostUp = iptables -A something
Table = off

[peer]
publickey = %s
PresharedKey = %s
Endpoint = vpn.example.invalid:51820
AllowedIPs = 0.0.0.0/0, ::/0
PersistentKeepalive = off

[Peer]
PublicKey = %s
Endpoint = [::1]:1234
AllowedIPs = 10.0.0.0/8
PersistentKeepalive = 25
`, b64(priv), b64(pub), b64(psk), b64(pub))
	c, err := ParseConfig(text)
	if err != nil {
		t.Fatal(err)
	}
	if c.PrivateKey != priv || c.MTU != 1380 {
		t.Error("interface")
	}
	if len(c.Addresses) != 3 || c.Addresses[2].String() != "192.168.50.3/32" || c.Addresses[1].String() != "fd00::2/128" {
		t.Errorf("addresses %v", c.Addresses)
	}
	if len(c.DNS) != 2 || c.DNS[0].String() != "10.2.0.1" { // the search domain is dropped
		t.Errorf("dns %v", c.DNS)
	}
	if len(c.Peers) != 2 {
		t.Fatal("peers")
	}
	p := c.Peers[0]
	if p.PublicKey != pub || p.PresharedKey == nil || *p.PresharedKey != psk || p.Endpoint != "vpn.example.invalid:51820" ||
		len(p.AllowedIPs) != 2 || p.Keepalive != 0 {
		t.Errorf("peer 0 %+v", p)
	}
	if c.Peers[1].PresharedKey != nil || c.Peers[1].Keepalive != 25 || c.Peers[1].Endpoint != "[::1]:1234" {
		t.Errorf("peer 1 %+v", c.Peers[1])
	}
	// default MTU
	c, err = ParseConfig(wgConf(priv, pub, "127.0.0.1:1", ""))
	if err != nil || c.MTU != 1420 {
		t.Fatalf("%v %+v", err, c)
	}
}

func TestParseConfigMissingFields(t *testing.T) {
	priv, _ := keypair(t)
	_, pub := keypair(t)
	iface := "[Interface]\nPrivateKey = " + b64(priv) + "\nAddress = 10.2.0.2/32\n"
	peer := "[Peer]\nPublicKey = " + b64(pub) + "\nEndpoint = 127.0.0.1:1\nAllowedIPs = 0.0.0.0/0\n"
	cases := map[string]string{
		"no private key":   strings.Replace(iface, "PrivateKey = "+b64(priv), "", 1) + peer,
		"no address":       strings.Replace(iface, "Address = 10.2.0.2/32", "", 1) + peer,
		"no peer":          iface,
		"no public key":    iface + strings.Replace(peer, "PublicKey = "+b64(pub), "", 1),
		"no endpoint":      iface + strings.Replace(peer, "Endpoint = 127.0.0.1:1", "", 1),
		"no allowed ips":   iface + strings.Replace(peer, "AllowedIPs = 0.0.0.0/0", "", 1),
		"empty":            "",
		"key outside":      "PrivateKey = " + b64(priv) + "\n",
		"unknown key":      iface + "Bogus = 1\n" + peer,
		"unknown peer key": iface + peer + "Bogus = 1\n",
		"unknown section":  "[Foo]\n" + iface + peer,
		"no equals":        iface + "garbage line\n" + peer,
		"bad mtu":          iface + "MTU = 12\n" + peer,
		"bad address":      iface + "Address = nope\n" + peer,
		"bad keepalive":    iface + strings.Replace(peer, "AllowedIPs", "PersistentKeepalive = x\nAllowedIPs", 1),
		"bad endpoint":     iface + strings.Replace(peer, "127.0.0.1:1", "no-port", 1),
		"zero key":         strings.Replace(iface, b64(priv), b64([32]byte{}), 1) + peer,
	}
	for name, text := range cases {
		if _, err := ParseConfig(text); err == nil {
			t.Errorf("%s: accepted", name)
		}
	}
}

func TestParseConfigErrorsDoNotLeakKeys(t *testing.T) {
	priv, _ := keypair(t)
	_, pub := keypair(t)
	psk, _ := keypair(t)
	// Valid-looking base64 of the wrong length next to a good key, in every key position.
	wrong := base64.StdEncoding.EncodeToString(append(priv[:], 1, 2, 3))
	goodPriv, goodPub, goodPSK := b64(priv), b64(pub), b64(psk)
	cases := []string{
		"[Interface]\nPrivateKey = " + wrong + "\nAddress = 10.2.0.2/32\n",
		"[Interface]\nPrivateKey = " + goodPriv + "\nAddress = " + goodPriv + "\n",
		"[Interface]\nPrivateKey = " + goodPriv + "\nAddress = 10.2.0.2/32\n[Peer]\nPublicKey = " + wrong + "\n",
		"[Interface]\nPrivateKey = " + goodPriv + "\nAddress = 10.2.0.2/32\n[Peer]\nPublicKey = " + goodPub + "\nPresharedKey = " + wrong + "\n",
		"[Interface]\nPrivateKey = " + goodPriv + "\nAddress = 10.2.0.2/32\n[Peer]\nPublicKey = " + goodPub + "\nPresharedKey = " + goodPSK + "\nEndpoint = " + goodPSK + "\n",
		"[Interface]\nPrivateKey = " + goodPriv + "\nAddress = 10.2.0.2/32\n[Peer]\nPublicKey = " + goodPub + "\nPresharedKey = " + goodPSK + "\nAllowedIPs = " + goodPSK + "\n",
		"[Interface]\nPrivateKey = " + goodPriv + "\nAddress = 10.2.0.2/32\nMTU = " + goodPriv + "\n",
	}
	secrets := []string{wrong, goodPriv, goodPub, goodPSK, hex.EncodeToString(priv[:]), hex.EncodeToString(psk[:])}
	for i, text := range cases {
		_, err := ParseConfig(text)
		if err == nil {
			t.Errorf("case %d accepted", i)
			continue
		}
		for _, s := range secrets {
			if strings.Contains(err.Error(), s) || strings.Contains(err.Error(), s[:16]) {
				t.Errorf("case %d: error leaks key material: %v", i, err)
			}
		}
	}
}

// ---- gateway helpers --------------------------------------------------------------------------

func (g *gateway) setClient(t *testing.T, pub [32]byte) {
	t.Helper()
	err := g.dev.IpcSet(fmt.Sprintf("replace_peers=true\npublic_key=%s\nallowed_ip=10.2.0.2/32\n", hex.EncodeToString(pub[:])))
	if err != nil {
		t.Fatal(err)
	}
}

func upClient(t *testing.T, gw *gateway, priv [32]byte, extra string) *Tunnel {
	t.Helper()
	cfg, err := ParseConfig(wgConf(priv, gw.pub, fmt.Sprintf("127.0.0.1:%d", gw.port), extra))
	if err != nil {
		t.Fatal(err)
	}
	ctx, cancel := context.WithTimeout(context.Background(), 20*time.Second)
	defer cancel()
	tun, err := Up(ctx, cfg, discard())
	if err != nil {
		t.Fatal(err)
	}
	t.Cleanup(tun.Close)
	return tun
}

// ---- Reconfigure / Status ---------------------------------------------------------------------

func TestReconfigureInPlace(t *testing.T) {
	priv1, pub1 := keypair(t)
	gw := startGateway(t, pub1)
	serveEcho(t, gw.tnet, 8080)
	tun := upClient(t, gw, priv1, "")
	addr := "10.2.0.1:8080"
	if !echoOK(t, tun, addr) {
		t.Fatal("no traffic before reconfigure")
	}
	if st := tun.Status(); st.State != "up" || st.Endpoint == "" || st.RxBytes == 0 || st.TxBytes == 0 || st.LastHandshake.IsZero() {
		t.Fatalf("status %+v", st)
	}
	netBefore := tun.Net()

	// New client key: the gateway is told first, then the tunnel takes it in place.
	priv2, pub2 := keypair(t)
	gw.setClient(t, pub2)
	cfg, _ := ParseConfig(wgConf(priv2, gw.pub, fmt.Sprintf("127.0.0.1:%d", gw.port), ""))
	inPlace, err := tun.Reconfigure(context.Background(), cfg)
	if err != nil || !inPlace {
		t.Fatalf("new keys: %v %v", inPlace, err)
	}
	if tun.Net() != netBefore || tun.Config() != cfg {
		t.Error("netstack must stay, config must be the new one")
	}
	if !echoOK(t, tun, addr) {
		t.Fatal("no traffic after new keys")
	}

	// New peer: a second gateway with another key and port serves the echo now.
	priv3, pub3 := keypair(t)
	_ = priv3
	gw2 := startGateway(t, pub3)
	serveEcho(t, gw2.tnet, 8080)
	cfg2, _ := ParseConfig(wgConf(priv3, gw2.pub, fmt.Sprintf("127.0.0.1:%d", gw2.port), ""))
	inPlace, err = tun.Reconfigure(context.Background(), cfg2)
	if err != nil || !inPlace {
		t.Fatalf("new peer: %v %v", inPlace, err)
	}
	// Prove the new gateway carries it: close the first one and traffic still flows.
	gw.dev.Close()
	if !echoOK(t, tun, addr) {
		t.Fatal("no traffic through the new peer")
	}
}

func TestReconfigureDifferentInterface(t *testing.T) {
	priv, pub := keypair(t)
	gw := startGateway(t, pub)
	tun := upClient(t, gw, priv, "")
	old := tun.Config()
	for name, mod := range map[string]func(string) string{
		"address": func(s string) string { return strings.Replace(s, "10.2.0.2/32", "10.2.0.9/32", 1) },
		"dns":     func(s string) string { return strings.Replace(s, "DNS = 10.2.0.1", "DNS = 10.2.0.1, 9.9.9.9", 1) },
		"mtu":     func(s string) string { return strings.Replace(s, "DNS", "MTU = 1300\nDNS", 1) },
	} {
		cfg, err := ParseConfig(mod(wgConf(priv, gw.pub, fmt.Sprintf("127.0.0.1:%d", gw.port), "")))
		if err != nil {
			t.Fatal(name, err)
		}
		inPlace, err := tun.Reconfigure(context.Background(), cfg)
		if inPlace || err != nil {
			t.Errorf("%s: inPlace=%v err=%v, want false,nil", name, inPlace, err)
		}
		if tun.Config() != old {
			t.Errorf("%s: config replaced despite false", name)
		}
	}
}

func TestStatusConnectingWhenNobodyAnswers(t *testing.T) {
	priv, _ := keypair(t)
	_, pub := keypair(t)
	pc, _ := net.ListenPacket("udp4", "127.0.0.1:0") // nobody reads it
	defer pc.Close()
	cfg, err := ParseConfig(wgConf(priv, pub, pc.LocalAddr().String(), ""))
	if err != nil {
		t.Fatal(err)
	}
	tun, err := Up(context.Background(), cfg, discard())
	if err != nil {
		t.Fatal(err)
	}
	defer tun.Close()
	time.Sleep(300 * time.Millisecond)
	if st := tun.Status(); st.State != "connecting" || !st.LastHandshake.IsZero() {
		t.Fatalf("%+v", st)
	}
	// and an endpoint host name that does not resolve fails Up without leaking the key
	cfg.Peers[0].Endpoint = "nonexistent.invalid:51820"
	if _, err := Up(context.Background(), cfg, discard()); err == nil || strings.Contains(err.Error(), b64(cfg.PrivateKey)) {
		t.Errorf("unresolvable endpoint: %v", err)
	}
}

// ---- NAT-PMP ----------------------------------------------------------------------------------

// serveNATPMPWith lets the test decide every answer; a nil answer is silence.
func serveNATPMPWith(t *testing.T, tnet *netstack.Net, answer func(op byte, req []byte) []byte) {
	t.Helper()
	pc, err := tnet.ListenUDP(&net.UDPAddr{Port: natpmpPort})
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
			if resp := answer(buf[1], append([]byte(nil), buf[:n]...)); resp != nil {
				pc.WriteTo(resp, addr)
			}
		}
	}()
}

func mapResp(op byte, code uint16, req []byte, port uint16, life uint32) []byte {
	r := make([]byte, 16)
	r[1] = 128 + op
	binary.BigEndian.PutUint16(r[2:4], code)
	copy(r[8:10], req[4:6])
	binary.BigEndian.PutUint16(r[10:12], port)
	binary.BigEndian.PutUint32(r[12:16], life)
	return r
}

func pmpEnv(t *testing.T, answer func(op byte, req []byte) []byte) *NATPMP {
	priv, pub := keypair(t)
	gw := startGateway(t, pub)
	serveNATPMPWith(t, gw.tnet, answer)
	tun := upClient(t, gw, priv, "")
	return &NATPMP{Dial: tun.Network(), Gateway: netip.MustParseAddr("10.2.0.1"), Timeout: 300 * time.Millisecond}
}

func TestNATPMPMapAndExternalAddress(t *testing.T) {
	var seen [][]byte
	p := pmpEnv(t, func(op byte, req []byte) []byte {
		seen = append(seen, req)
		if op == 0 {
			r := make([]byte, 12)
			r[1] = 128
			copy(r[8:], []byte{198, 51, 100, 9})
			return r
		}
		return mapResp(op, 0, req, 50001, 3600)
	})
	ctx := context.Background()
	ip, err := p.ExternalAddress(ctx)
	if err != nil || ip.String() != "198.51.100.9" {
		t.Fatalf("%v %v", ip, err)
	}
	port, life, err := p.Map(ctx, "tcp", 6881, 6881, 90*time.Second)
	if err != nil || port != 50001 || life != time.Hour {
		t.Fatalf("%d %v %v", port, life, err)
	}
	last := seen[len(seen)-1]
	if last[1] != 2 || binary.BigEndian.Uint16(last[4:6]) != 6881 || binary.BigEndian.Uint32(last[8:12]) != 90 {
		t.Errorf("request %v", last)
	}
	p.Map(ctx, "udp", 0, 1, time.Minute)
	if seen[len(seen)-1][1] != 1 {
		t.Error("udp opcode")
	}
	if port, err := p.Forward(ctx); err != nil || port != 50001 {
		t.Fatalf("forward %d %v", port, err)
	}
}

func TestNATPMPForwardMismatchedPorts(t *testing.T) {
	p := pmpEnv(t, func(op byte, req []byte) []byte {
		if op == 1 {
			return mapResp(op, 0, req, 40001, 60)
		}
		return mapResp(op, 0, req, 40002, 60)
	})
	port, err := p.Forward(context.Background())
	if err == nil || port != 40001 || !strings.Contains(err.Error(), "differs") {
		t.Fatalf("port %d err %v", port, err)
	}
}

func TestNATPMPForwardTCPRefusedKeepsUDPPort(t *testing.T) {
	p := pmpEnv(t, func(op byte, req []byte) []byte {
		if op == 1 {
			return mapResp(op, 0, req, 40001, 60)
		}
		return mapResp(op, 2, req, 0, 0)
	})
	port, err := p.Forward(context.Background())
	if err == nil || port != 40001 {
		t.Fatalf("port %d err %v", port, err)
	}
}

func TestNATPMPResultCodeAndGarbage(t *testing.T) {
	// The responder runs on the gateway's goroutine: the mode is shared with the test.
	var mode atomic.Value
	mode.Store("refuse")
	p := pmpEnv(t, func(op byte, req []byte) []byte {
		switch mode.Load().(string) {
		case "refuse":
			if op == 0 {
				r := make([]byte, 12)
				r[1] = 128
				r[3] = 3 // network failure
				return r
			}
			return mapResp(op, 2, req, 0, 0)
		case "version":
			r := mapResp(op, 0, req, 1, 1)
			r[0] = 1
			return r
		case "short":
			return []byte{0, 128 + op, 0, 0}
		case "zeroport":
			return mapResp(op, 0, req, 0, 60)
		}
		return nil
	})
	ctx := context.Background()
	_, err := p.ExternalAddress(ctx)
	if err == nil || !strings.Contains(err.Error(), "result 3") {
		t.Errorf("external address: %v", err)
	}
	if _, err := p.Forward(ctx); err == nil || !strings.Contains(err.Error(), "result 2") {
		t.Errorf("forward: %v", err)
	}
	for _, m := range []string{"version", "short"} {
		mode.Store(m)
		if _, _, err := p.Map(ctx, "udp", 0, 1, time.Minute); err == nil {
			t.Errorf("%s: accepted", m)
		}
	}
	mode.Store("zeroport")
	if _, _, err := p.Map(ctx, "udp", 0, 1, time.Minute); err == nil || !strings.Contains(err.Error(), "no port") {
		t.Errorf("zero port: %v", err)
	}
}

func TestNATPMPSilentGatewayTimesOut(t *testing.T) {
	p := pmpEnv(t, func(byte, []byte) []byte { return nil })
	start := time.Now()
	_, err := p.Forward(context.Background())
	took := time.Since(start)
	if err == nil || !strings.Contains(err.Error(), "no answer") {
		t.Fatalf("%v", err)
	}
	if took < 600*time.Millisecond || took > 4*time.Second {
		t.Errorf("took %v, want about 3 x 300 ms", took)
	}
	// the caller's context cuts the wait short
	ctx, cancel := context.WithTimeout(context.Background(), 150*time.Millisecond)
	defer cancel()
	start = time.Now()
	if _, err := p.ExternalAddress(ctx); err == nil || time.Since(start) > time.Second {
		t.Errorf("context not honoured: %v after %v", err, time.Since(start))
	}
}

// A key pasted on its own line (base64 ends in "=") is split at that "=" and the left part is
// echoed as the "unknown key" name: config.go, the `unknown key %s in [Interface]/[Peer]` errors.
func TestParseConfigBareKeyLineDoesNotLeak(t *testing.T) {
	priv, _ := keypair(t)
	_, err := ParseConfig("[Interface]\nPrivateKey = " + b64(priv) + "\n" + b64(priv) + "\n")
	if err == nil || strings.Contains(err.Error(), b64(priv)[:16]) {
		t.Fatalf("%v", err)
	}
}
