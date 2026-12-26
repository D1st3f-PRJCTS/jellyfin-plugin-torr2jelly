// Package netswitch provides the peer sockets of the torrent client in a form whose port can change
// while the client runs, so a new forwarded port does not need a new client (and dropped streams).
//
// The client gets a uTP PacketConn (through ClientConfig.ListenPacket) and a TCP Listener and Dialer
// (registered after NewClient, with the built-in TCP disabled). They keep their identity for the
// life of the client; Set binds new sockets on the new port and closes the old ones. The client
// announces the port of its first listener (Client.LocalPort, read on every announce), which these
// sockets report as the current one.
//
// What a change costs: uTP connections on the old socket die (the remote end now sees another
// source port) and are redialled; accepted and dialled TCP connections live on; streams only see
// the torrent with fewer peers for a moment.
package netswitch

import (
	"context"
	"errors"
	"fmt"
	"net"
	"strconv"
	"sync"
	"sync/atomic"
	"syscall"
	"time"
)

// Set is the group of sockets that share the peer port.
type Set struct {
	mu   sync.Mutex
	port int
	tcp  []*Listener
	udp  []*PacketConn
}

// NewSet prepares sockets for the networks: tcpNets like "tcp4", udpNets like "udp4". Port 0 picks
// a random port that is free for every network.
func NewSet(tcpNets, udpNets []string, port int) (*Set, error) {
	s := &Set{}
	var lastErr error
	for attempt := 0; attempt < 20; attempt++ {
		p := port
		tcp, udp, err := bindAll(tcpNets, udpNets, p)
		if err == nil {
			s.port = boundPort(tcp, udp)
			for i, l := range tcp {
				s.tcp = append(s.tcp, newListener(tcpNets[i], l))
			}
			for i, c := range udp {
				s.udp = append(s.udp, &PacketConn{net: udpNets[i], cur: c})
			}
			return s, nil
		}
		lastErr = err
		if port != 0 {
			break
		}
	}
	return nil, lastErr
}

func (s *Set) Port() int {
	s.mu.Lock()
	defer s.mu.Unlock()
	return s.port
}

func (s *Set) Listeners() []*Listener { return s.tcp }

// PacketConn returns the switchable socket for the network ("udp4"/"udp6"), for
// ClientConfig.ListenPacket.
func (s *Set) PacketConn(network string) (*PacketConn, error) {
	for _, c := range s.udp {
		if c.net == network {
			return c, nil
		}
	}
	return nil, fmt.Errorf("netswitch: no socket for %s", network)
}

// Change binds the new port for every network and swaps all sockets to it. On failure nothing
// changes.
func (s *Set) Change(port int) error {
	if port <= 0 || port > 65535 {
		return fmt.Errorf("netswitch: invalid port %d", port)
	}
	s.mu.Lock()
	defer s.mu.Unlock()
	if port == s.port {
		return nil
	}
	tcpNets := make([]string, len(s.tcp))
	for i, l := range s.tcp {
		tcpNets[i] = l.network
	}
	udpNets := make([]string, len(s.udp))
	for i, c := range s.udp {
		udpNets[i] = c.net
	}
	tcp, udp, err := bindAll(tcpNets, udpNets, port)
	if err != nil {
		return err
	}
	for i, l := range s.tcp {
		l.swap(tcp[i])
	}
	for i, c := range s.udp {
		c.swap(udp[i])
	}
	s.port = port
	return nil
}

func (s *Set) Close() {
	for _, l := range s.tcp {
		l.Close()
	}
	for _, c := range s.udp {
		c.Close()
	}
}

func bindAll(tcpNets, udpNets []string, port int) (tcp []net.Listener, udp []*net.UDPConn, err error) {
	defer func() {
		if err != nil {
			for _, l := range tcp {
				l.Close()
			}
			for _, c := range udp {
				c.Close()
			}
			tcp, udp = nil, nil
		}
	}()
	// With port 0 the first socket picks the port and the rest follow it.
	for _, n := range udpNets {
		c, e := net.ListenPacket(n, net.JoinHostPort("", strconv.Itoa(port)))
		if e != nil {
			return tcp, udp, fmt.Errorf("listen %s :%d: %w", n, port, e)
		}
		udp = append(udp, c.(*net.UDPConn))
		if port == 0 {
			port = c.LocalAddr().(*net.UDPAddr).Port
		}
	}
	lc := net.ListenConfig{KeepAlive: -1}
	for _, n := range tcpNets {
		l, e := lc.Listen(context.Background(), n, net.JoinHostPort("", strconv.Itoa(port)))
		if e != nil {
			return tcp, udp, fmt.Errorf("listen %s :%d: %w", n, port, e)
		}
		tcp = append(tcp, l)
		if port == 0 {
			port = l.Addr().(*net.TCPAddr).Port
		}
	}
	return tcp, udp, nil
}

func boundPort(tcp []net.Listener, udp []*net.UDPConn) int {
	for _, c := range udp {
		return c.LocalAddr().(*net.UDPAddr).Port
	}
	for _, l := range tcp {
		return l.Addr().(*net.TCPAddr).Port
	}
	return 0
}

// PacketConn is a net.PacketConn whose underlying UDP socket can be replaced.
type PacketConn struct {
	net    string
	mu     sync.RWMutex
	cur    *net.UDPConn
	closed atomic.Bool

	deadline, rdeadline, wdeadline time.Time
}

func (c *PacketConn) current() *net.UDPConn {
	c.mu.RLock()
	defer c.mu.RUnlock()
	return c.cur
}

func (c *PacketConn) swap(n *net.UDPConn) {
	c.mu.Lock()
	old := c.cur
	c.cur = n
	if !c.deadline.IsZero() {
		n.SetDeadline(c.deadline)
	}
	if !c.rdeadline.IsZero() {
		n.SetReadDeadline(c.rdeadline)
	}
	if !c.wdeadline.IsZero() {
		n.SetWriteDeadline(c.wdeadline)
	}
	c.mu.Unlock()
	// Wakes a reader blocked on the old socket; it retries on the new one.
	old.Close()
}

func (c *PacketConn) ReadFrom(b []byte) (int, net.Addr, error) {
	for {
		s := c.current()
		n, addr, err := s.ReadFrom(b)
		if err != nil && !c.closed.Load() && s != c.current() {
			continue
		}
		return n, addr, err
	}
}

func (c *PacketConn) WriteTo(b []byte, addr net.Addr) (int, error) {
	for {
		s := c.current()
		n, err := s.WriteTo(b, addr)
		if err != nil && !c.closed.Load() && s != c.current() {
			continue
		}
		return n, err
	}
}

func (c *PacketConn) Close() error {
	c.closed.Store(true)
	return c.current().Close()
}

func (c *PacketConn) LocalAddr() net.Addr { return c.current().LocalAddr() }

func (c *PacketConn) SetDeadline(t time.Time) error {
	c.mu.Lock()
	c.deadline = t
	s := c.cur
	c.mu.Unlock()
	return s.SetDeadline(t)
}

func (c *PacketConn) SetReadDeadline(t time.Time) error {
	c.mu.Lock()
	c.rdeadline = t
	s := c.cur
	c.mu.Unlock()
	return s.SetReadDeadline(t)
}

func (c *PacketConn) SetWriteDeadline(t time.Time) error {
	c.mu.Lock()
	c.wdeadline = t
	s := c.cur
	c.mu.Unlock()
	return s.SetWriteDeadline(t)
}

// Listener is a TCP listener whose socket can be replaced. Connections accepted on any socket it
// had come out of Accept.
type Listener struct {
	network string
	mu      sync.Mutex
	cur     net.Listener
	conns   chan net.Conn
	closed  chan struct{}
	once    sync.Once
}

func newListener(nw string, l net.Listener) *Listener {
	ln := &Listener{network: nw, cur: l, conns: make(chan net.Conn), closed: make(chan struct{})}
	go ln.acceptLoop(l)
	return ln
}

// Network is the dial network matching the listener ("tcp4", "tcp6" or "tcp").
func (l *Listener) Network() string { return l.network }

func (l *Listener) acceptLoop(s net.Listener) {
	var delay time.Duration
	for {
		c, err := s.Accept()
		if err != nil {
			if errors.Is(err, net.ErrClosed) {
				return
			}
			select {
			case <-l.closed:
				return
			default:
			}
			// Out of file descriptors and the like: back off, as net/http does.
			if delay == 0 {
				delay = 5 * time.Millisecond
			} else if delay *= 2; delay > time.Second {
				delay = time.Second
			}
			time.Sleep(delay)
			continue
		}
		delay = 0
		select {
		case l.conns <- c:
		case <-l.closed:
			c.Close()
			return
		}
	}
}

func (l *Listener) swap(n net.Listener) {
	l.mu.Lock()
	old := l.cur
	l.cur = n
	l.mu.Unlock()
	go l.acceptLoop(n)
	old.Close()
}

func (l *Listener) Accept() (net.Conn, error) {
	select {
	case c := <-l.conns:
		return c, nil
	case <-l.closed:
		return nil, net.ErrClosed
	}
}

func (l *Listener) Addr() net.Addr {
	l.mu.Lock()
	defer l.mu.Unlock()
	return l.cur.Addr()
}

func (l *Listener) Close() error {
	l.once.Do(func() { close(l.closed) })
	l.mu.Lock()
	defer l.mu.Unlock()
	return l.cur.Close()
}

// Dialer dials TCP peers the way anacrolix's own TCP sockets do (no keep-alives, no linger).
type Dialer struct {
	Net string
	d   net.Dialer
}

func NewDialer(network string) *Dialer {
	return &Dialer{Net: network, d: net.Dialer{
		FallbackDelay: -1,
		KeepAlive:     -1,
		Control: func(_, _ string, c syscall.RawConn) error {
			_ = c.Control(func(fd uintptr) {
				_ = syscall.SetsockoptLinger(int(fd), syscall.SOL_SOCKET, syscall.SO_LINGER, &syscall.Linger{Onoff: 1, Linger: 0})
			})
			return nil
		},
	}}
}

func (d *Dialer) Dial(ctx context.Context, addr string) (net.Conn, error) {
	return d.d.DialContext(ctx, d.Net, addr)
}

func (d *Dialer) DialerNetwork() string { return d.Net }
