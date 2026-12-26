package tunnel

import (
	"context"
	"encoding/binary"
	"errors"
	"fmt"
	"net"
	"net/netip"
	"time"
)

// NAT-PMP (RFC 6886) client, as ProtonVPN's port forwarding speaks it: the gateway (10.2.0.1 inside
// the tunnel) maps a public port, which then reaches us on the same port number, so we listen on it.

const natpmpPort = 5351

// Dialer is what NAT-PMP needs from a network: a UDP "connection" to the gateway.
type Dialer interface {
	DialContext(ctx context.Context, network, addr string) (net.Conn, error)
}

type NATPMP struct {
	Dial    Dialer
	Gateway netip.Addr
	// Per-request timeout; the RFC's 250 ms with doubling is too eager over a VPN.
	Timeout time.Duration
}

var errNATPMPVersion = errors.New("nat-pmp: unexpected response")

func (c *NATPMP) roundTrip(ctx context.Context, req []byte, op byte, size int) ([]byte, error) {
	timeout := c.Timeout
	if timeout <= 0 {
		timeout = 2 * time.Second
	}
	var lastErr error
	for attempt := 0; attempt < 3; attempt++ {
		ctx1, cancel := context.WithTimeout(ctx, timeout)
		conn, err := c.Dial.DialContext(ctx1, "udp4", netip.AddrPortFrom(c.Gateway, natpmpPort).String())
		if err != nil {
			cancel()
			return nil, err
		}
		if dl, ok := ctx1.Deadline(); ok {
			conn.SetDeadline(dl)
		}
		buf := make([]byte, 64)
		_, err = conn.Write(req)
		n := 0
		if err == nil {
			n, err = conn.Read(buf)
		}
		conn.Close()
		cancel()
		if err != nil {
			lastErr = err
			if ctx.Err() != nil {
				return nil, ctx.Err()
			}
			continue
		}
		if n < size || buf[0] != 0 || buf[1] != op|0x80 {
			return nil, errNATPMPVersion
		}
		if code := binary.BigEndian.Uint16(buf[2:4]); code != 0 {
			return nil, fmt.Errorf("nat-pmp: gateway refused (result %d)", code)
		}
		return buf[:n], nil
	}
	return nil, fmt.Errorf("nat-pmp: no answer from %s: %w", c.Gateway, lastErr)
}

// ExternalAddress asks the gateway for the public address.
func (c *NATPMP) ExternalAddress(ctx context.Context) (netip.Addr, error) {
	resp, err := c.roundTrip(ctx, []byte{0, 0}, 0, 12)
	if err != nil {
		return netip.Addr{}, err
	}
	return netip.AddrFrom4([4]byte(resp[8:12])), nil
}

// Map asks for a mapping of protocol ("udp" or "tcp"). Returns the public port and its lifetime.
func (c *NATPMP) Map(ctx context.Context, protocol string, internal, suggested int, lifetime time.Duration) (int, time.Duration, error) {
	op := byte(1)
	if protocol == "tcp" {
		op = 2
	}
	req := make([]byte, 12)
	req[1] = op
	binary.BigEndian.PutUint16(req[4:6], uint16(internal))
	binary.BigEndian.PutUint16(req[6:8], uint16(suggested))
	binary.BigEndian.PutUint32(req[8:12], uint32(lifetime/time.Second))
	resp, err := c.roundTrip(ctx, req, op, 16)
	if err != nil {
		return 0, 0, err
	}
	port := int(binary.BigEndian.Uint16(resp[10:12]))
	life := time.Duration(binary.BigEndian.Uint32(resp[12:16])) * time.Second
	if port == 0 {
		return 0, 0, errors.New("nat-pmp: gateway mapped no port")
	}
	return port, life, nil
}

// Forward maps the UDP and TCP port the way ProtonVPN wants it (internal 0, suggested 1, 60 s) and
// returns the public port. Both protocols get the same port; if they differ, UDP's wins and the
// mismatch is reported.
func (c *NATPMP) Forward(ctx context.Context) (int, error) {
	const lifetime = 60 * time.Second
	udp, _, err := c.Map(ctx, "udp", 0, 1, lifetime)
	if err != nil {
		return 0, err
	}
	tcp, _, err := c.Map(ctx, "tcp", 0, 1, lifetime)
	if err != nil {
		return udp, err
	}
	if tcp != udp {
		return udp, fmt.Errorf("nat-pmp: tcp port %d differs from udp port %d", tcp, udp)
	}
	return udp, nil
}
