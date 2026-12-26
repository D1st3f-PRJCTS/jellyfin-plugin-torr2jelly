package netswitch

import (
	"context"
	"errors"
	"net"
	"strconv"
	"testing"
	"time"
)

// altNet is a second working network (also on loopback) with another identity.
type altNet struct{ Host }

func (altNet) Name() string { return "alt" }

// slowNet blocks dials until released, so the network can change while a dial is in flight.
type slowNet struct {
	Host
	started chan struct{}
	release chan struct{}
}

func (n slowNet) Name() string { return "slow" }
func (n slowNet) DialContext(ctx context.Context, network, addr string) (net.Conn, error) {
	close(n.started)
	<-n.release
	return n.Host.DialContext(ctx, network, addr)
}

func echoListener(t *testing.T) (addr string, accepted chan net.Conn) {
	t.Helper()
	l, err := net.Listen("tcp4", "127.0.0.1:0")
	if err != nil {
		t.Fatal(err)
	}
	t.Cleanup(func() { l.Close() })
	accepted = make(chan net.Conn, 8)
	go func() {
		for {
			c, err := l.Accept()
			if err != nil {
				return
			}
			accepted <- c
			t.Cleanup(func() { c.Close() })
		}
	}()
	return l.Addr().String(), accepted
}

func closedByPeer(c net.Conn) bool {
	c.SetReadDeadline(time.Now().Add(2 * time.Second))
	_, err := c.Read(make([]byte, 1))
	var ne net.Error
	return err != nil && !(errors.As(err, &ne) && ne.Timeout())
}

func waitConns(t *testing.T, s *Set, want int) {
	t.Helper()
	deadline := time.Now().Add(3 * time.Second)
	for s.Conns() != want {
		if time.Now().After(deadline) {
			t.Fatalf("Conns()=%d want %d", s.Conns(), want)
		}
		time.Sleep(10 * time.Millisecond)
	}
}

// Dialled and accepted TCP connections are tracked; a move to another network closes them, a port
// change in the same network does not.
func TestConnsTrackedAndClosedOnNetworkChange(t *testing.T) {
	s := newSet(t)
	addr, accepted := echoListener(t)

	out, err := s.DialContext(context.Background(), "tcp4", addr)
	if err != nil {
		t.Fatal(err)
	}
	defer out.Close()
	<-accepted

	l := s.Listeners()[0]
	in := make(chan net.Conn, 1)
	go func() { c, _ := l.Accept(); in <- c }()
	cli, err := net.Dial("tcp4", net.JoinHostPort("127.0.0.1", strconv.Itoa(s.Port())))
	if err != nil {
		t.Fatal(err)
	}
	defer cli.Close()
	inc := <-in
	defer inc.Close()
	waitConns(t, s, 2)

	// same network, new port: both stay
	if err := s.Change(freePort(t)); err != nil {
		t.Fatal(err)
	}
	if s.Conns() != 2 {
		t.Fatalf("Conns after Change = %d", s.Conns())
	}
	out.SetDeadline(time.Now().Add(time.Second))
	if _, err := out.Write([]byte("x")); err != nil {
		t.Fatalf("outgoing conn after Change: %v", err)
	}

	// another network: both are closed and forgotten
	if err := s.Rebind(altNet{}, freePort(t)); err != nil {
		t.Fatal(err)
	}
	waitConns(t, s, 0)
	if !closedByPeer(cli) {
		t.Error("accepted connection of the old network is still open (client side)")
	}
	if _, err := out.Write([]byte("x")); err == nil {
		// the first write may succeed locally; the second must fail
		time.Sleep(50 * time.Millisecond)
		if _, err := out.Write([]byte("y")); err == nil {
			t.Error("outgoing connection of the old network still writable")
		}
	}

	// a connection made on the new network lives, and survives a Rebind to the same network value
	c2, err := s.DialContext(context.Background(), "tcp4", addr)
	if err != nil {
		t.Fatal(err)
	}
	defer c2.Close()
	<-accepted
	if err := s.Rebind(altNet{}, freePort(t)); err != nil {
		t.Fatal(err)
	}
	if s.Conns() != 1 {
		t.Errorf("Conns after Rebind to the same network = %d", s.Conns())
	}
	// closing untracks
	c2.Close()
	waitConns(t, s, 0)
}

// A dial that finishes after the network changed is closed with ErrNetworkChanged.
func TestDialDuringNetworkChangeIsClosed(t *testing.T) {
	s := newSet(t)
	addr, _ := echoListener(t)
	slow := slowNet{started: make(chan struct{}), release: make(chan struct{})}
	if err := s.Rebind(slow, freePort(t)); err != nil {
		t.Fatal(err)
	}
	type res struct {
		c   net.Conn
		err error
	}
	ch := make(chan res, 1)
	go func() { c, err := s.DialContext(context.Background(), "tcp4", addr); ch <- res{c, err} }()
	<-slow.started
	if err := s.Rebind(Host{}, freePort(t)); err != nil {
		t.Fatal(err)
	}
	close(slow.release)
	r := <-ch
	if !errors.Is(r.err, ErrNetworkChanged) || r.c != nil {
		t.Fatalf("dial result %v, %v; want ErrNetworkChanged", r.c, r.err)
	}
	if s.Conns() != 0 {
		t.Errorf("Conns = %d", s.Conns())
	}
}

// UDP "connections" are not tracked, and Close closes whatever is left.
func TestSetCloseClosesConns(t *testing.T) {
	s, err := NewSet(Host{}, []string{"tcp4"}, []string{"udp4"}, 0)
	if err != nil {
		t.Fatal(err)
	}
	addr, _ := echoListener(t)
	c, err := s.DialContext(context.Background(), "tcp4", addr)
	if err != nil {
		t.Fatal(err)
	}
	defer c.Close()
	s.Close()
	if s.Conns() != 0 {
		t.Errorf("Conns after Close = %d", s.Conns())
	}
	if _, err := c.Write([]byte("x")); err == nil {
		time.Sleep(50 * time.Millisecond)
		if _, err := c.Write([]byte("y")); err == nil {
			t.Error("conn still open after Set.Close")
		}
	}
}
