// Package netswitch provides the sockets of the torrent client in a form that can move while the
// client runs: to another port (a new forwarded port) or to another network (the host network, a
// WireGuard tunnel, or nothing while the tunnel is down), so neither needs a new client and dropped
// streams.
//
// The client gets a uTP PacketConn (through ClientConfig.ListenPacket), a TCP Listener and Dialer
// (registered after NewClient, with the built-in TCP disabled), a dial function for HTTP trackers
// and webseeds, and PacketConns for UDP trackers. They keep their identity for the life of the
// client; Change and Rebind bind new sockets and close the old ones. The client announces the port
// of its first listener (Client.LocalPort, read on every announce), which these sockets report.
//
// What a move costs: uTP connections on the old socket die (the remote end now sees another source
// port, or another network) and are redialled. TCP connections live on after a port change; after a
// network change every TCP connection dialled or accepted on the old network is closed, so nothing
// keeps flowing outside a tunnel that was just entered. Streams only see the torrent with fewer
// peers for a moment.
package netswitch

import (
	"context"
	"errors"
	"fmt"
	"net"
	"strings"
	"sync"
	"sync/atomic"
	"time"
)

// Set is the group of sockets that share the peer port and the network.
type Set struct {
	mu   sync.Mutex
	nw   Network
	port int
	tcp  []*Listener
	udp  []*PacketConn
	// Port-0 sockets of UDP trackers, moved along on Rebind.
	ephemeral []*PacketConn

	cmu   sync.Mutex
	conns map[*trackedConn]struct{}
}

// ErrNetworkChanged: the network changed while a dial was in flight; the connection was closed.
var ErrNetworkChanged = errors.New("network changed during the dial")

// ErrConnReset: the connection was reset before it could be used (it has no addresses any more).
var ErrConnReset = errors.New("connection reset before use")

// hasAddrs reports whether both ends of c still have an address. An interface holding a typed nil
// counts as missing.
func hasAddrs(c net.Conn) bool {
	return addrOK(c.LocalAddr()) && addrOK(c.RemoteAddr())
}

func addrOK(a net.Addr) bool {
	if a == nil {
		return false
	}
	switch v := a.(type) {
	case *net.TCPAddr:
		return v != nil
	case *net.UDPAddr:
		return v != nil
	}
	return true
}

// trackedConn is a TCP connection of the set, remembered with the network it belongs to.
type trackedConn struct {
	net.Conn
	s    *Set
	nw   Network
	once sync.Once
	// The addresses as they were when the connection was made. A userspace (netstack) connection
	// reports a nil address once its peer has reset it, and anacrolix dereferences the address it
	// reads after Accept: the cached one keeps that from crashing the engine.
	local, remote net.Addr
}

func (c *trackedConn) LocalAddr() net.Addr {
	if c.local != nil {
		return c.local
	}
	return c.Conn.LocalAddr()
}

func (c *trackedConn) RemoteAddr() net.Addr {
	if c.remote != nil {
		return c.remote
	}
	return c.Conn.RemoteAddr()
}

func (c *trackedConn) Close() error {
	c.once.Do(func() { c.s.untrack(c) })
	return c.Conn.Close()
}

func (s *Set) track(c net.Conn, nw Network) net.Conn {
	tc := &trackedConn{Conn: c, s: s, nw: nw, local: c.LocalAddr(), remote: c.RemoteAddr()}
	s.cmu.Lock()
	if s.conns == nil {
		s.conns = map[*trackedConn]struct{}{}
	}
	s.conns[tc] = struct{}{}
	s.cmu.Unlock()
	return tc
}

func (s *Set) untrack(c *trackedConn) {
	s.cmu.Lock()
	delete(s.conns, c)
	s.cmu.Unlock()
}

// closeConnsNotOn closes every tracked connection of another network than nw. Returns how many.
func (s *Set) closeConnsNotOn(nw Network) int {
	s.cmu.Lock()
	var old []*trackedConn
	for c := range s.conns {
		if c.nw != nw {
			old = append(old, c)
		}
	}
	s.cmu.Unlock()
	for _, c := range old {
		c.Close()
	}
	return len(old)
}

// Conns is the number of tracked TCP connections (dialled and accepted).
func (s *Set) Conns() int {
	s.cmu.Lock()
	defer s.cmu.Unlock()
	return len(s.conns)
}

// NewSet binds sockets for the networks on nw: tcpNets like "tcp4", udpNets like "udp4". Port 0
// picks a random port that is free for every network.
func NewSet(nw Network, tcpNets, udpNets []string, port int) (*Set, error) {
	s := &Set{nw: nw}
	var lastErr error
	for attempt := 0; attempt < 20; attempt++ {
		tcp, udp, err := bindAll(nw, tcpNets, udpNets, port)
		if err == nil {
			s.port = boundPort(tcp, udp, port)
			for i, l := range tcp {
				s.tcp = append(s.tcp, newListener(s, nw, tcpNets[i], l))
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

func (s *Set) Network() Network {
	s.mu.Lock()
	defer s.mu.Unlock()
	return s.nw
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

// ListenPacket gives a UDP tracker socket on the current network (any port), moved along with
// the network. For ClientConfig.TrackerListenPacket.
func (s *Set) ListenPacket(network, _ string) (net.PacketConn, error) {
	s.mu.Lock()
	defer s.mu.Unlock()
	c, err := s.nw.ListenUDP(network, 0)
	if err != nil {
		return nil, err
	}
	pc := &PacketConn{net: network, cur: c, onClose: s.forget}
	s.ephemeral = append(s.ephemeral, pc)
	return pc, nil
}

func (s *Set) forget(pc *PacketConn) {
	s.mu.Lock()
	defer s.mu.Unlock()
	for i, c := range s.ephemeral {
		if c == pc {
			s.ephemeral = append(s.ephemeral[:i], s.ephemeral[i+1:]...)
			return
		}
	}
}

// DialContext dials on the current network. For trackers, webseeds and peers. TCP connections are
// tracked and closed when the network changes.
func (s *Set) DialContext(ctx context.Context, network, addr string) (net.Conn, error) {
	nw := s.Network()
	c, err := nw.DialContext(ctx, network, addr)
	if err != nil {
		return nil, err
	}
	if !strings.HasPrefix(network, "tcp") {
		return c, nil
	}
	if !hasAddrs(c) {
		// Reset before it was handed over (see trackedConn).
		c.Close()
		return nil, ErrConnReset
	}
	tc := s.track(c, nw)
	if s.Network() != nw {
		tc.Close()
		return nil, ErrNetworkChanged
	}
	return tc, nil
}

// LookupHost resolves on the current network (the tunnel's DNS in tunnel mode).
func (s *Set) LookupHost(ctx context.Context, host string) ([]string, error) {
	return s.Network().LookupHost(ctx, host)
}

// Change moves the sockets to the port. On failure nothing changes.
func (s *Set) Change(port int) error {
	if port <= 0 || port > 65535 {
		return fmt.Errorf("netswitch: invalid port %d", port)
	}
	s.mu.Lock()
	defer s.mu.Unlock()
	if port == s.port {
		return nil
	}
	return s.rebindLocked(s.nw, port)
}

// Rebind moves the sockets to another network (and port; 0 keeps the current one). On failure
// nothing changes.
func (s *Set) Rebind(nw Network, port int) error {
	s.mu.Lock()
	defer s.mu.Unlock()
	if port <= 0 {
		port = s.port
	}
	return s.rebindLocked(nw, port)
}

func (s *Set) rebindLocked(nw Network, port int) error {
	tcpNets := make([]string, len(s.tcp))
	for i, l := range s.tcp {
		tcpNets[i] = l.network
	}
	udpNets := make([]string, len(s.udp))
	for i, c := range s.udp {
		udpNets[i] = c.net
	}
	tcp, udp, err := bindAll(nw, tcpNets, udpNets, port)
	if err != nil {
		return err
	}
	var eph []net.PacketConn
	if nw != s.nw {
		for _, c := range s.ephemeral {
			n, err := nw.ListenUDP(c.net, 0)
			if err != nil {
				for _, x := range eph {
					x.Close()
				}
				for _, l := range tcp {
					l.Close()
				}
				for _, c := range udp {
					c.Close()
				}
				return err
			}
			eph = append(eph, n)
		}
	}
	changed := nw != s.nw
	s.nw = nw
	for i, l := range s.tcp {
		l.swap(tcp[i], nw)
	}
	for i, c := range s.udp {
		c.swap(udp[i])
	}
	for i, c := range eph {
		s.ephemeral[i].swap(c)
	}
	s.port = port
	if changed {
		s.closeConnsNotOn(nw)
	}
	return nil
}

func (s *Set) Close() {
	for _, l := range s.tcp {
		l.Close()
	}
	for _, c := range s.udp {
		c.Close()
	}
	s.closeConnsNotOn(nil)
}

func bindAll(nw Network, tcpNets, udpNets []string, port int) (tcp []net.Listener, udp []net.PacketConn, err error) {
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
		c, e := nw.ListenUDP(n, port)
		if e != nil {
			return tcp, udp, fmt.Errorf("listen %s :%d on %s: %w", n, port, nw.Name(), e)
		}
		udp = append(udp, c)
		if port == 0 {
			port = addrPort(c.LocalAddr())
		}
	}
	for _, n := range tcpNets {
		l, e := nw.ListenTCP(n, port)
		if e != nil {
			return tcp, udp, fmt.Errorf("listen %s :%d on %s: %w", n, port, nw.Name(), e)
		}
		tcp = append(tcp, l)
		if port == 0 {
			port = addrPort(l.Addr())
		}
	}
	return tcp, udp, nil
}

func addrPort(a net.Addr) int {
	switch a := a.(type) {
	case *net.UDPAddr:
		return a.Port
	case *net.TCPAddr:
		return a.Port
	}
	return 0
}

func boundPort(tcp []net.Listener, udp []net.PacketConn, want int) int {
	for _, c := range udp {
		if p := addrPort(c.LocalAddr()); p != 0 {
			return p
		}
	}
	for _, l := range tcp {
		if p := addrPort(l.Addr()); p != 0 {
			return p
		}
	}
	return want
}

// PacketConn is a net.PacketConn whose underlying socket can be replaced.
type PacketConn struct {
	net     string
	mu      sync.RWMutex
	cur     net.PacketConn
	closed  atomic.Bool
	onClose func(*PacketConn)

	deadline, rdeadline, wdeadline time.Time
}

func (c *PacketConn) current() net.PacketConn {
	c.mu.RLock()
	defer c.mu.RUnlock()
	return c.cur
}

func (c *PacketConn) swap(n net.PacketConn) {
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
	if c.closed.Swap(true) {
		return nil
	}
	if c.onClose != nil {
		c.onClose(c)
	}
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
	set     *Set
	mu      sync.Mutex
	cur     net.Listener
	conns   chan net.Conn
	closed  chan struct{}
	once    sync.Once
}

func newListener(s *Set, nw Network, network string, l net.Listener) *Listener {
	ln := &Listener{network: network, set: s, cur: l, conns: make(chan net.Conn), closed: make(chan struct{})}
	go ln.acceptLoop(l, nw)
	return ln
}

// Network is the dial network matching the listener ("tcp4", "tcp6" or "tcp").
func (l *Listener) Network() string { return l.network }

func (l *Listener) acceptLoop(s net.Listener, nw Network) {
	var delay time.Duration
	for {
		c, err := s.Accept()
		if err != nil {
			if errors.Is(err, net.ErrClosed) || l.current() != s {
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
		if !hasAddrs(c) {
			// The peer reset it already: a netstack connection then has no addresses, which
			// anacrolix would dereference. Nothing to accept.
			c.Close()
			continue
		}
		// Track first, then check: a network change between the two would otherwise miss it.
		c = l.set.track(c, nw)
		if l.current() != s || l.set.Network() != nw {
			// Accepted just as the socket was replaced: it belongs to the old network.
			c.Close()
			return
		}
		select {
		case l.conns <- c:
		case <-l.closed:
			c.Close()
			return
		}
	}
}

func (l *Listener) current() net.Listener {
	l.mu.Lock()
	defer l.mu.Unlock()
	return l.cur
}

func (l *Listener) swap(n net.Listener, nw Network) {
	l.mu.Lock()
	old := l.cur
	l.cur = n
	l.mu.Unlock()
	go l.acceptLoop(n, nw)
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

func (l *Listener) Addr() net.Addr { return l.current().Addr() }

func (l *Listener) Close() error {
	l.once.Do(func() { close(l.closed) })
	return l.current().Close()
}

// Dialer dials peers on the set's current network.
type Dialer struct {
	Net string
	Set *Set
}

func (d *Dialer) Dial(ctx context.Context, addr string) (net.Conn, error) {
	return d.Set.DialContext(ctx, d.Net, addr)
}

func (d *Dialer) DialerNetwork() string { return d.Net }
