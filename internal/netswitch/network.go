package netswitch

import (
	"context"
	"errors"
	"net"
	"strconv"
	"sync"
	"time"
)

// Network is where peer and tracker traffic goes: the host network, a tunnel, or nowhere.
type Network interface {
	Name() string
	// ListenTCP and ListenUDP bind port on every address of the network ("tcp4", "udp4", ...).
	ListenTCP(network string, port int) (net.Listener, error)
	ListenUDP(network string, port int) (net.PacketConn, error)
	DialContext(ctx context.Context, network, addr string) (net.Conn, error)
	LookupHost(ctx context.Context, host string) ([]string, error)
}

// Host is the host's own network.
type Host struct{}

func (Host) Name() string { return "direct" }

func (Host) ListenTCP(network string, port int) (net.Listener, error) {
	lc := net.ListenConfig{KeepAlive: -1}
	return lc.Listen(context.Background(), network, net.JoinHostPort("", strconv.Itoa(port)))
}

func (Host) ListenUDP(network string, port int) (net.PacketConn, error) {
	return net.ListenPacket(network, net.JoinHostPort("", strconv.Itoa(port)))
}

var hostDialer = net.Dialer{FallbackDelay: -1, KeepAlive: -1}

func (Host) DialContext(ctx context.Context, network, addr string) (net.Conn, error) {
	c, err := hostDialer.DialContext(ctx, network, addr)
	if tc, ok := c.(*net.TCPConn); ok {
		// BitTorrent connections end abruptly all the time; don't keep them in TIME_WAIT.
		tc.SetLinger(0)
	}
	return c, err
}

func (Host) LookupHost(ctx context.Context, host string) ([]string, error) {
	return net.DefaultResolver.LookupHost(ctx, host)
}

// ErrDown is what every operation of Down returns: the tunnel is not up, and traffic must not fall
// back to the host network.
var ErrDown = errors.New("tunnel is down")

// Down is the network while the tunnel is not available: binding succeeds (so the client keeps
// running and the cache keeps serving), nothing gets in or out.
type Down struct{}

func (Down) Name() string { return "down" }

func (Down) ListenTCP(string, int) (net.Listener, error) { return newDeadListener(), nil }

func (Down) ListenUDP(string, int) (net.PacketConn, error) { return newDeadPacketConn(), nil }

func (Down) DialContext(context.Context, string, string) (net.Conn, error) { return nil, ErrDown }

func (Down) LookupHost(context.Context, string) ([]string, error) { return nil, ErrDown }

type deadAddr struct{ network string }

func (a deadAddr) Network() string { return a.network }
func (a deadAddr) String() string  { return "0.0.0.0:0" }

type deadListener struct {
	once   sync.Once
	closed chan struct{}
}

func newDeadListener() *deadListener { return &deadListener{closed: make(chan struct{})} }

func (l *deadListener) Accept() (net.Conn, error) {
	<-l.closed
	return nil, net.ErrClosed
}

func (l *deadListener) Close() error {
	l.once.Do(func() { close(l.closed) })
	return nil
}

func (l *deadListener) Addr() net.Addr { return &net.TCPAddr{IP: net.IPv4zero} }

type deadPacketConn struct {
	once     sync.Once
	closed   chan struct{}
	mu       sync.Mutex
	deadline time.Time
	wake     chan struct{}
}

func newDeadPacketConn() *deadPacketConn {
	return &deadPacketConn{closed: make(chan struct{}), wake: make(chan struct{})}
}

func (c *deadPacketConn) ReadFrom([]byte) (int, net.Addr, error) {
	for {
		c.mu.Lock()
		d, wake := c.deadline, c.wake
		c.mu.Unlock()
		var timer <-chan time.Time
		if !d.IsZero() {
			wait := time.Until(d)
			if wait <= 0 {
				return 0, nil, timeoutError{}
			}
			t := time.NewTimer(wait)
			defer t.Stop()
			timer = t.C
		}
		select {
		case <-c.closed:
			return 0, nil, net.ErrClosed
		case <-timer:
			return 0, nil, timeoutError{}
		case <-wake:
		}
	}
}

func (c *deadPacketConn) WriteTo(p []byte, _ net.Addr) (int, error) { return 0, ErrDown }

func (c *deadPacketConn) Close() error {
	c.once.Do(func() { close(c.closed) })
	return nil
}

func (c *deadPacketConn) LocalAddr() net.Addr { return &net.UDPAddr{IP: net.IPv4zero} }

func (c *deadPacketConn) SetDeadline(t time.Time) error { return c.SetReadDeadline(t) }

func (c *deadPacketConn) SetReadDeadline(t time.Time) error {
	c.mu.Lock()
	c.deadline = t
	close(c.wake)
	c.wake = make(chan struct{})
	c.mu.Unlock()
	return nil
}

func (c *deadPacketConn) SetWriteDeadline(time.Time) error { return nil }

type timeoutError struct{}

func (timeoutError) Error() string   { return "i/o timeout" }
func (timeoutError) Timeout() bool   { return true }
func (timeoutError) Temporary() bool { return true }
