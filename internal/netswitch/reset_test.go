package netswitch

import (
	"net"
	"sync"
	"sync/atomic"
	"testing"
	"time"
)

// resetConn is a connection whose addresses vanish once its peer has reset it, the way a
// userspace (netstack) connection behaves.
type resetConn struct {
	net.Conn
	reset  atomic.Bool
	closed atomic.Bool
}

func (c *resetConn) LocalAddr() net.Addr {
	if c.reset.Load() {
		return nil
	}
	return &net.TCPAddr{IP: net.IPv4(10, 2, 0, 2), Port: 45007}
}

func (c *resetConn) RemoteAddr() net.Addr {
	if c.reset.Load() {
		return nil
	}
	return &net.TCPAddr{IP: net.IPv4(198, 51, 100, 7), Port: 51413}
}

func (c *resetConn) Close() error {
	c.closed.Store(true)
	return nil
}

// queueListener hands out the queued connections, then blocks until closed.
type queueListener struct {
	conns chan net.Conn
	done  chan struct{}
	once  sync.Once
}

func (l *queueListener) Accept() (net.Conn, error) {
	select {
	case c := <-l.conns:
		return c, nil
	case <-l.done:
		return nil, net.ErrClosed
	}
}

func (l *queueListener) Close() error {
	l.once.Do(func() { close(l.done) })
	return nil
}

func (l *queueListener) Addr() net.Addr { return &net.TCPAddr{IP: net.IPv4(10, 2, 0, 2), Port: 45007} }

// resetNetwork is the host network with a TCP listener that serves queued connections.
type resetNetwork struct {
	Host
	ln *queueListener
}

func (n resetNetwork) Name() string { return "reset-test" }

func (n resetNetwork) ListenTCP(network string, port int) (net.Listener, error) { return n.ln, nil }

func TestAcceptSkipsResetConnectionAndKeepsAddresses(t *testing.T) {
	ln := &queueListener{conns: make(chan net.Conn, 2), done: make(chan struct{})}
	gone := &resetConn{}
	gone.reset.Store(true) // reset before it was accepted: no addresses at all
	live := &resetConn{}
	ln.conns <- gone
	ln.conns <- live

	s, err := NewSet(resetNetwork{ln: ln}, []string{"tcp4"}, nil, 45007)
	if err != nil {
		t.Fatalf("NewSet: %v", err)
	}
	defer s.Close()

	got := make(chan net.Conn, 1)
	go func() {
		c, err := s.Listeners()[0].Accept()
		if err == nil {
			got <- c
		}
	}()
	var c net.Conn
	select {
	case c = <-got:
	case <-time.After(5 * time.Second):
		t.Fatal("no connection accepted")
	}
	if !gone.closed.Load() {
		t.Error("the connection reset before Accept was not closed")
	}
	if c.RemoteAddr() == nil || c.LocalAddr() == nil {
		t.Fatal("the accepted connection has no addresses")
	}

	// The peer resets it after Accept: the addresses read then must still be there.
	live.reset.Store(true)
	if a := c.RemoteAddr(); a == nil || a.String() != "198.51.100.7:51413" {
		t.Errorf("RemoteAddr after reset = %v, want the address it had", a)
	}
	if a := c.LocalAddr(); a == nil {
		t.Error("LocalAddr after reset is nil")
	}
}
