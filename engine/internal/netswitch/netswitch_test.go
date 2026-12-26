package netswitch

import (
	"context"
	"errors"
	"golang.zx2c4.com/wireguard/tun/netstack"
	"io"
	"net"
	"net/netip"
	"strconv"
	"t2j-stream/internal/tunnel"
	"testing"
	"time"
)

func freePort(t *testing.T) int {
	t.Helper()
	for i := 0; i < 50; i++ {
		l, err := net.Listen("tcp4", "127.0.0.1:0")
		if err != nil {
			t.Fatal(err)
		}
		p := l.Addr().(*net.TCPAddr).Port
		l.Close()
		u, err := net.ListenPacket("udp4", "127.0.0.1:"+strconv.Itoa(p))
		if err != nil {
			continue
		}
		u.Close()
		return p
	}
	t.Fatal("no free port")
	return 0
}

func newSet(t *testing.T) *Set {
	t.Helper()
	s, err := NewSet(Host{}, []string{"tcp4"}, []string{"udp4"}, 0)
	if err != nil {
		t.Fatal(err)
	}
	t.Cleanup(s.Close)
	return s
}

func tcpOK(port int) bool {
	c, err := net.DialTimeout("tcp4", net.JoinHostPort("127.0.0.1", strconv.Itoa(port)), time.Second)
	if err != nil {
		return false
	}
	c.Close()
	return true
}

func udpBindable(port int) bool {
	c, err := net.ListenPacket("udp4", ":"+strconv.Itoa(port))
	if err != nil {
		return false
	}
	c.Close()
	return true
}

func TestNewSetPicksSharedPort(t *testing.T) {
	s := newSet(t)
	p := s.Port()
	if p == 0 {
		t.Fatal("port 0")
	}
	pc, err := s.PacketConn("udp4")
	if err != nil {
		t.Fatal(err)
	}
	if pc.LocalAddr().(*net.UDPAddr).Port != p || s.Listeners()[0].Addr().(*net.TCPAddr).Port != p {
		t.Fatal("tcp and udp must share the port")
	}
	if _, err := s.PacketConn("udp6"); err == nil {
		t.Error("udp6 not configured must fail")
	}
	if s.Network().Name() != "direct" {
		t.Error("network name")
	}
	if s.Listeners()[0].Network() != "tcp4" {
		t.Error("listener network")
	}
}

func TestChangeMovesTCPAndUDP(t *testing.T) {
	s := newSet(t)
	old := s.Port()
	np := freePort(t)
	if err := s.Change(np); err != nil {
		t.Fatal(err)
	}
	if s.Port() != np {
		t.Fatalf("port %d want %d", s.Port(), np)
	}
	l := s.Listeners()[0]
	if l.Addr().(*net.TCPAddr).Port != np {
		t.Error("listener addr")
	}
	// the new TCP port accepts, through the same Listener object
	done := make(chan error, 1)
	go func() {
		c, err := l.Accept()
		if err == nil {
			c.Close()
		}
		done <- err
	}()
	if !tcpOK(np) {
		t.Fatal("new tcp port not reachable")
	}
	select {
	case err := <-done:
		if err != nil {
			t.Fatal(err)
		}
	case <-time.After(3 * time.Second):
		t.Fatal("accept timeout")
	}
	// old port freed for both protocols
	if tcpOK(old) {
		t.Error("old tcp port still open")
	}
	if !udpBindable(old) {
		t.Error("old udp port still bound")
	}
	if udpBindable(np) {
		t.Error("new udp port not bound")
	}
	// UDP works at the new port
	pc, _ := s.PacketConn("udp4")
	cl, err := net.DialUDP("udp4", nil, &net.UDPAddr{IP: net.IPv4(127, 0, 0, 1), Port: np})
	if err != nil {
		t.Fatal(err)
	}
	defer cl.Close()
	cl.Write([]byte("hi"))
	pc.SetReadDeadline(time.Now().Add(3 * time.Second))
	buf := make([]byte, 10)
	n, _, err := pc.ReadFrom(buf)
	if err != nil || string(buf[:n]) != "hi" {
		t.Fatalf("udp read %q %v", buf[:n], err)
	}
}

func TestChangeInvalidAndSame(t *testing.T) {
	s := newSet(t)
	for _, p := range []int{0, -1, 70000} {
		if err := s.Change(p); err == nil {
			t.Errorf("port %d accepted", p)
		}
	}
	old := s.Port()
	if err := s.Change(old); err != nil || s.Port() != old {
		t.Fatal("same port is a no-op")
	}
}

func TestAcceptedConnectionSurvivesChange(t *testing.T) {
	s := newSet(t)
	l := s.Listeners()[0]
	type res struct {
		c   net.Conn
		err error
	}
	ch := make(chan res, 1)
	go func() { c, err := l.Accept(); ch <- res{c, err} }()
	cli, err := net.Dial("tcp4", net.JoinHostPort("127.0.0.1", strconv.Itoa(s.Port())))
	if err != nil {
		t.Fatal(err)
	}
	defer cli.Close()
	r := <-ch
	if r.err != nil {
		t.Fatal(r.err)
	}
	defer r.c.Close()
	if err := s.Change(freePort(t)); err != nil {
		t.Fatal(err)
	}
	cli.SetDeadline(time.Now().Add(3 * time.Second))
	r.c.SetDeadline(time.Now().Add(3 * time.Second))
	if _, err := cli.Write([]byte("ping")); err != nil {
		t.Fatal(err)
	}
	buf := make([]byte, 4)
	if _, err := io.ReadFull(r.c, buf); err != nil || string(buf) != "ping" {
		t.Fatalf("%q %v", buf, err)
	}
	if _, err := r.c.Write([]byte("pong")); err != nil {
		t.Fatal(err)
	}
	if _, err := io.ReadFull(cli, buf); err != nil || string(buf) != "pong" {
		t.Fatalf("%q %v", buf, err)
	}
}

func TestPacketConnReadContinuesAfterSwap(t *testing.T) {
	s := newSet(t)
	pc, _ := s.PacketConn("udp4")
	type res struct {
		msg string
		err error
	}
	ch := make(chan res, 1)
	go func() { // blocked in ReadFrom on the old socket while the swap happens
		buf := make([]byte, 16)
		pc.SetReadDeadline(time.Now().Add(5 * time.Second))
		n, _, err := pc.ReadFrom(buf)
		ch <- res{string(buf[:n]), err}
	}()
	time.Sleep(100 * time.Millisecond)
	np := freePort(t)
	if err := s.Change(np); err != nil {
		t.Fatal(err)
	}
	cl, err := net.DialUDP("udp4", nil, &net.UDPAddr{IP: net.IPv4(127, 0, 0, 1), Port: np})
	if err != nil {
		t.Fatal(err)
	}
	defer cl.Close()
	// send until delivered: the reader may re-enter ReadFrom a moment after the swap
	deadline := time.Now().Add(4 * time.Second)
	for {
		cl.Write([]byte("after"))
		select {
		case r := <-ch:
			if r.err != nil || r.msg != "after" {
				t.Fatalf("%+v", r)
			}
			// writing also works
			peer, _ := net.ListenPacket("udp4", "127.0.0.1:0")
			defer peer.Close()
			if _, err := pc.WriteTo([]byte("out"), peer.LocalAddr()); err != nil {
				t.Fatal(err)
			}
			peer.SetReadDeadline(time.Now().Add(2 * time.Second))
			b := make([]byte, 8)
			n, from, err := peer.ReadFrom(b)
			if err != nil || string(b[:n]) != "out" || from.(*net.UDPAddr).Port != np {
				t.Fatalf("%q %v %v", b[:n], from, err)
			}
			return
		case <-time.After(50 * time.Millisecond):
			if time.Now().After(deadline) {
				t.Fatal("reader did not continue after swap")
			}
		}
	}
}

func TestChangeToBusyPortKeepsOld(t *testing.T) {
	s := newSet(t)
	old := s.Port()
	hog, err := net.Listen("tcp4", ":0")
	if err != nil {
		t.Fatal(err)
	}
	defer hog.Close()
	busy := hog.Addr().(*net.TCPAddr).Port
	if err := s.Change(busy); err == nil {
		t.Fatal("expected an error")
	}
	if s.Port() != old {
		t.Fatalf("port %d want %d", s.Port(), old)
	}
	if !tcpOK(old) {
		t.Fatal("old tcp port stopped working")
	}
	pc, _ := s.PacketConn("udp4")
	if pc.LocalAddr().(*net.UDPAddr).Port != old {
		t.Error("udp moved")
	}
	// and the UDP socket the failed attempt may have bound at the busy port is released
	if !udpBindable(busy) {
		t.Error("failed Change leaked a UDP socket")
	}
	// UDP busy, TCP free
	u, err := net.ListenPacket("udp4", ":0")
	if err != nil {
		t.Fatal(err)
	}
	defer u.Close()
	if err := s.Change(u.LocalAddr().(*net.UDPAddr).Port); err == nil {
		t.Fatal("udp-busy: expected an error")
	}
	if !tcpOK(old) {
		t.Fatal("old tcp port stopped working after second failure")
	}
}

func TestListenerCloseAndDialer(t *testing.T) {
	s := newSet(t)
	l := s.Listeners()[0]
	// Dialer through the set reaches the listener
	go func() {
		c, err := l.Accept()
		if err == nil {
			c.Close()
		}
	}()
	d := &Dialer{Net: "tcp4", Set: s}
	if d.DialerNetwork() != "tcp4" {
		t.Error("network")
	}
	ctx, cancel := context.WithTimeout(context.Background(), 3*time.Second)
	defer cancel()
	c, err := d.Dial(ctx, net.JoinHostPort("127.0.0.1", strconv.Itoa(s.Port())))
	if err != nil {
		t.Fatal(err)
	}
	c.Close()
	l.Close()
	if _, err := l.Accept(); err == nil {
		t.Error("Accept after Close")
	}
}

func TestEphemeralTrackerSocketFollowsRebind(t *testing.T) {
	s := newSet(t)
	pc, err := s.ListenPacket("udp4", "")
	if err != nil {
		t.Fatal(err)
	}
	if len(s.ephemeral) != 1 {
		t.Fatal("not tracked")
	}
	pc.Close()
	if len(s.ephemeral) != 0 {
		t.Fatal("not forgotten on close")
	}
}

func TestRebindHostDownHostKeepsIdentity(t *testing.T) {
	s := newSet(t)
	l := s.Listeners()[0]
	pc, _ := s.PacketConn("udp4")
	port := s.Port()

	if err := s.Rebind(Down{}, 0); err != nil {
		t.Fatal(err)
	}
	if s.Network().Name() != "down" || s.Port() != port {
		t.Fatalf("net %s port %d", s.Network().Name(), s.Port())
	}
	if l2 := s.Listeners()[0]; l2 != l {
		t.Fatal("listener identity changed")
	}
	if pc2, _ := s.PacketConn("udp4"); pc2 != pc {
		t.Fatal("packet conn identity changed")
	}
	// Nothing gets in or out while down: the real port is free, dialing fails closed.
	if tcpOK(port) {
		t.Error("tcp port still open while down")
	}
	if !udpBindable(port) {
		t.Error("udp port still bound while down")
	}
	ctx, cancel := context.WithTimeout(context.Background(), time.Second)
	defer cancel()
	if _, err := s.DialContext(ctx, "tcp4", "127.0.0.1:1"); !errors.Is(err, ErrDown) {
		t.Errorf("dial: %v", err)
	}
	if _, err := s.LookupHost(ctx, "tracker.invalid"); !errors.Is(err, ErrDown) {
		t.Errorf("lookup: %v", err)
	}
	d := &Dialer{Net: "tcp4", Set: s}
	if _, err := d.Dial(ctx, "127.0.0.1:1"); !errors.Is(err, ErrDown) {
		t.Errorf("dialer: %v", err)
	}
	peer, _ := net.ListenPacket("udp4", "127.0.0.1:0")
	defer peer.Close()
	if n, err := pc.WriteTo([]byte("x"), peer.LocalAddr()); err == nil || n != 0 {
		t.Errorf("write while down: %d %v", n, err)
	}
	peer.SetReadDeadline(time.Now().Add(200 * time.Millisecond))
	if _, _, err := peer.ReadFrom(make([]byte, 4)); err == nil {
		t.Error("a datagram left the host while down")
	}
	pc.SetReadDeadline(time.Now().Add(100 * time.Millisecond))
	if _, _, err := pc.ReadFrom(make([]byte, 4)); err == nil {
		t.Error("read while down must time out")
	} else if ne, ok := err.(net.Error); !ok || !ne.Timeout() {
		t.Errorf("want timeout, got %v", err)
	}
	pc.SetReadDeadline(time.Time{})

	// Back up on the same port.
	if err := s.Rebind(Host{}, 0); err != nil {
		t.Fatal(err)
	}
	if s.Network().Name() != "direct" || s.Port() != port {
		t.Fatal("not back")
	}
	if s.Listeners()[0] != l {
		t.Fatal("listener identity changed after return")
	}
	done := make(chan error, 1)
	go func() {
		c, err := l.Accept()
		if err == nil {
			c.Close()
		}
		done <- err
	}()
	if !tcpOK(port) {
		t.Fatal("tcp not reachable after return")
	}
	if err := <-done; err != nil {
		t.Fatal(err)
	}
	cl, _ := net.DialUDP("udp4", nil, &net.UDPAddr{IP: net.IPv4(127, 0, 0, 1), Port: port})
	defer cl.Close()
	cl.Write([]byte("back"))
	pc.SetReadDeadline(time.Now().Add(3 * time.Second))
	buf := make([]byte, 8)
	n, _, err := pc.ReadFrom(buf)
	if err != nil || string(buf[:n]) != "back" {
		t.Fatalf("%q %v", buf[:n], err)
	}
}

func TestRebindWakesBlockedReader(t *testing.T) {
	for _, tc := range []struct {
		name string
		from Network
		to   Network
	}{{"host-to-down", Host{}, Down{}}, {"down-to-host", Down{}, Host{}}} {
		t.Run(tc.name, func(t *testing.T) {
			s, err := NewSet(tc.from, []string{"tcp4"}, []string{"udp4"}, 0)
			if err != nil {
				t.Fatal(err)
			}
			defer s.Close()
			pc, _ := s.PacketConn("udp4")
			type res struct {
				msg string
				err error
			}
			ch := make(chan res, 1)
			go func() {
				pc.SetReadDeadline(time.Now().Add(1500 * time.Millisecond))
				b := make([]byte, 16)
				n, _, err := pc.ReadFrom(b)
				ch <- res{string(b[:n]), err}
			}()
			time.Sleep(100 * time.Millisecond)
			port := s.Port()
			if tc.to.Name() == "direct" {
				port = freePort(t) // the dead socket has no real port
			}
			if err := s.Rebind(tc.to, port); err != nil {
				t.Fatal(err)
			}
			select {
			case r := <-ch:
				t.Fatalf("reader returned early: %+v", r)
			case <-time.After(150 * time.Millisecond):
			}
			if tc.to.Name() == "direct" { // it reads from the new socket
				cl, _ := net.DialUDP("udp4", nil, &net.UDPAddr{IP: net.IPv4(127, 0, 0, 1), Port: s.Port()})
				defer cl.Close()
				deadline := time.Now().Add(4 * time.Second)
				for {
					cl.Write([]byte("new"))
					select {
					case r := <-ch:
						if r.err != nil || r.msg != "new" {
							t.Fatalf("%+v", r)
						}
						return
					case <-time.After(50 * time.Millisecond):
						if time.Now().After(deadline) {
							t.Fatal("blocked reader did not wake on the new socket")
						}
					}
				}
			}
			// down: the reader stays blocked on the dead socket and honours the deadline it set
			select {
			case r := <-ch:
				if ne, ok := r.err.(net.Error); !ok || !ne.Timeout() {
					t.Fatalf("%+v", r)
				}
			case <-time.After(4 * time.Second):
				t.Fatal("reader never returned")
			}
		})
	}
}

func TestRebindTunnelPortAndEphemeralSockets(t *testing.T) {
	s := newSet(t)
	eph, err := s.ListenPacket("udp4", "")
	if err != nil {
		t.Fatal(err)
	}
	if err := s.Rebind(Down{}, 0); err != nil {
		t.Fatal(err)
	}
	if _, err := eph.WriteTo([]byte("x"), &net.UDPAddr{IP: net.IPv4(127, 0, 0, 1), Port: 9}); !errors.Is(err, ErrDown) {
		t.Errorf("tracker socket must fail closed while down, got %v", err)
	}
	if err := s.Rebind(Host{}, 0); err != nil {
		t.Fatal(err)
	}
	if _, err := eph.WriteTo([]byte("x"), &net.UDPAddr{IP: net.IPv4(127, 0, 0, 1), Port: 9}); err != nil {
		t.Errorf("tracker socket after return: %v", err)
	}
	eph.Close()
	// Rebind with an explicit new port
	np := freePort(t)
	if err := s.Rebind(Host{}, np); err != nil || s.Port() != np {
		t.Fatalf("%v port %d", err, s.Port())
	}
}

func TestRebindHostToTunnelNetwork(t *testing.T) {
	_, tnet, err := netstack.CreateNetTUN([]netip.Addr{netip.MustParseAddr("10.2.0.1")}, nil, 1420)
	if err != nil {
		t.Fatal(err)
	}
	s := newSet(t)
	l := s.Listeners()[0]
	pc, _ := s.PacketConn("udp4")
	old := s.Port()
	tn := tunnel.NewNetwork(tnet)
	np := freePort(t)
	if err := s.Rebind(tn, np); err != nil {
		t.Fatal(err)
	}
	if s.Network().Name() != "tunnel" || s.Port() != np {
		t.Fatalf("%s %d", s.Network().Name(), s.Port())
	}
	if s.Listeners()[0] != l {
		t.Fatal("listener identity changed")
	}
	if p, _ := s.PacketConn("udp4"); p != pc {
		t.Fatal("packet conn identity changed")
	}
	// Old host sockets are closed.
	if tcpOK(old) || !udpBindable(old) {
		t.Error("old host sockets still open")
	}
	// The host does not see the new port either: it lives inside the netstack.
	if tcpOK(np) || !udpBindable(np) {
		t.Error("the tunnel port leaked to the host network")
	}
	// Inside the netstack the listener takes connections.
	ctx, cancel := context.WithTimeout(context.Background(), 5*time.Second)
	defer cancel()
	done := make(chan net.Conn, 1)
	go func() {
		c, err := l.Accept()
		if err != nil {
			t.Error(err)
		}
		done <- c
	}()
	c, err := tnet.DialContext(ctx, "tcp4", net.JoinHostPort("10.2.0.1", strconv.Itoa(np)))
	if err != nil {
		t.Fatal(err)
	}
	defer c.Close()
	if srv := <-done; srv != nil {
		srv.Close()
	}
	// And back to the host.
	if err := s.Rebind(Host{}, old); err != nil {
		t.Fatal(err)
	}
	if s.Listeners()[0] != l || !tcpOKWithAccept(l, old) {
		t.Error("not back on the host")
	}
}

func tcpOKWithAccept(l *Listener, port int) bool {
	go func() {
		if c, err := l.Accept(); err == nil {
			c.Close()
		}
	}()
	return tcpOK(port)
}
