// Package tunnel runs a userspace WireGuard tunnel (wireguard-go over a gVisor netstack: no TUN
// device, no CAP_NET_ADMIN, no root) and exposes it as a netswitch.Network, plus NAT-PMP port
// forwarding through it.
package tunnel

import (
	"bufio"
	"encoding/base64"
	"encoding/hex"
	"fmt"
	"net/netip"
	"strconv"
	"strings"
)

// Config is the part of a wg-quick configuration the tunnel uses.
type Config struct {
	PrivateKey [32]byte
	Addresses  []netip.Prefix
	DNS        []netip.Addr
	MTU        int
	Peers      []Peer
}

type Peer struct {
	PublicKey    [32]byte
	PresharedKey *[32]byte
	Endpoint     string // host:port
	AllowedIPs   []netip.Prefix
	Keepalive    int
}

// ParseConfig reads wg-quick syntax ([Interface] PrivateKey, Address, DNS, MTU; [Peer] PublicKey,
// PresharedKey, Endpoint, AllowedIPs, PersistentKeepalive). Errors name the line and the key, never
// key material.
func ParseConfig(text string) (*Config, error) {
	c := &Config{}
	var peer *Peer
	section := ""
	sc := bufio.NewScanner(strings.NewReader(text))
	sc.Buffer(make([]byte, 64<<10), 1<<20)
	line := 0
	for sc.Scan() {
		line++
		s := strings.TrimSpace(sc.Text())
		if i := strings.IndexAny(s, "#;"); i >= 0 {
			s = strings.TrimSpace(s[:i])
		}
		if s == "" {
			continue
		}
		if strings.HasPrefix(s, "[") && strings.HasSuffix(s, "]") {
			section = strings.ToLower(strings.TrimSpace(s[1 : len(s)-1]))
			switch section {
			case "interface":
			case "peer":
				c.Peers = append(c.Peers, Peer{})
				peer = &c.Peers[len(c.Peers)-1]
			default:
				return nil, fmt.Errorf("line %d: unknown section %s", line, safeName(section))
			}
			continue
		}
		k, v, ok := strings.Cut(s, "=")
		if !ok {
			return nil, fmt.Errorf("line %d: expected key = value", line)
		}
		key := strings.ToLower(strings.TrimSpace(k))
		val := strings.TrimSpace(v)
		bad := func(what string) error { return fmt.Errorf("line %d: invalid %s", line, what) }
		switch section {
		case "interface":
			switch key {
			case "privatekey":
				b, err := parseKey(val)
				if err != nil {
					return nil, bad("PrivateKey")
				}
				c.PrivateKey = b
			case "address":
				for _, a := range splitList(val) {
					p, err := parsePrefix(a)
					if err != nil {
						return nil, bad("Address")
					}
					c.Addresses = append(c.Addresses, p)
				}
			case "dns":
				for _, a := range splitList(val) {
					ip, err := netip.ParseAddr(a)
					if err != nil {
						// wg-quick also allows search domains here; they do not apply to us.
						continue
					}
					c.DNS = append(c.DNS, ip)
				}
			case "mtu":
				n, err := strconv.Atoi(val)
				if err != nil || n < 576 || n > 9000 {
					return nil, bad("MTU")
				}
				c.MTU = n
			case "listenport", "fwmark", "table", "preup", "postup", "predown", "postdown", "saveconfig":
				// Host-side wg-quick settings: nothing to do in userspace.
			default:
				return nil, fmt.Errorf("line %d: unknown key %s in [Interface]", line, safeName(k))
			}
		case "peer":
			switch key {
			case "publickey":
				b, err := parseKey(val)
				if err != nil {
					return nil, bad("PublicKey")
				}
				peer.PublicKey = b
			case "presharedkey":
				b, err := parseKey(val)
				if err != nil {
					return nil, bad("PresharedKey")
				}
				peer.PresharedKey = &b
			case "endpoint":
				if _, _, err := splitHostPort(val); err != nil {
					return nil, bad("Endpoint")
				}
				peer.Endpoint = val
			case "allowedips":
				for _, a := range splitList(val) {
					p, err := netip.ParsePrefix(a)
					if err != nil {
						return nil, bad("AllowedIPs")
					}
					peer.AllowedIPs = append(peer.AllowedIPs, p)
				}
			case "persistentkeepalive":
				if strings.EqualFold(val, "off") {
					peer.Keepalive = 0
					continue
				}
				n, err := strconv.Atoi(val)
				if err != nil || n < 0 || n > 65535 {
					return nil, bad("PersistentKeepalive")
				}
				peer.Keepalive = n
			default:
				return nil, fmt.Errorf("line %d: unknown key %s in [Peer]", line, safeName(k))
			}
		default:
			return nil, fmt.Errorf("line %d: key outside a section", line)
		}
	}
	if err := sc.Err(); err != nil {
		return nil, err
	}
	switch {
	case c.PrivateKey == [32]byte{}:
		return nil, fmt.Errorf("[Interface] PrivateKey is missing")
	case len(c.Addresses) == 0:
		return nil, fmt.Errorf("[Interface] Address is missing")
	case len(c.Peers) == 0:
		return nil, fmt.Errorf("no [Peer]")
	}
	for i, p := range c.Peers {
		if p.PublicKey == [32]byte{} {
			return nil, fmt.Errorf("[Peer] %d: PublicKey is missing", i+1)
		}
		if p.Endpoint == "" {
			return nil, fmt.Errorf("[Peer] %d: Endpoint is missing", i+1)
		}
		if len(p.AllowedIPs) == 0 {
			return nil, fmt.Errorf("[Peer] %d: AllowedIPs is missing", i+1)
		}
	}
	if c.MTU == 0 {
		c.MTU = 1420
	}
	return c, nil
}

// safeName quotes a key or section name for an error only if it looks like one (a short word):
// a stray line holding a base64 key must not end up in logs.
func safeName(s string) string {
	s = strings.TrimSpace(s)
	if len(s) == 0 || len(s) > 24 {
		return "(unrecognised)"
	}
	for _, r := range s {
		if !(r >= 'a' && r <= 'z' || r >= 'A' && r <= 'Z' || r == '_' || r == '-') {
			return "(unrecognised)"
		}
	}
	return strconv.Quote(s)
}

func parseKey(s string) ([32]byte, error) {
	var k [32]byte
	b, err := base64.StdEncoding.DecodeString(s)
	if err != nil || len(b) != 32 {
		return k, fmt.Errorf("bad key")
	}
	copy(k[:], b)
	return k, nil
}

func parsePrefix(s string) (netip.Prefix, error) {
	if strings.Contains(s, "/") {
		return netip.ParsePrefix(s)
	}
	a, err := netip.ParseAddr(s)
	if err != nil {
		return netip.Prefix{}, err
	}
	return netip.PrefixFrom(a, a.BitLen()), nil
}

func splitList(s string) []string {
	var out []string
	for _, p := range strings.Split(s, ",") {
		if p = strings.TrimSpace(p); p != "" {
			out = append(out, p)
		}
	}
	return out
}

func splitHostPort(s string) (string, int, error) {
	i := strings.LastIndexByte(s, ':')
	if i <= 0 {
		return "", 0, fmt.Errorf("no port")
	}
	host := strings.Trim(s[:i], "[]")
	port, err := strconv.Atoi(s[i+1:])
	if err != nil || port <= 0 || port > 65535 || host == "" {
		return "", 0, fmt.Errorf("bad endpoint")
	}
	return host, port, nil
}

// ipc renders the device configuration for wireguard-go's UAPI. endpoints are the resolved
// endpoints of the peers, in order.
func (c *Config) ipc(endpoints []netip.AddrPort) string {
	var b strings.Builder
	fmt.Fprintf(&b, "private_key=%s\nreplace_peers=true\n", hex.EncodeToString(c.PrivateKey[:]))
	for i, p := range c.Peers {
		fmt.Fprintf(&b, "public_key=%s\n", hex.EncodeToString(p.PublicKey[:]))
		if p.PresharedKey != nil {
			fmt.Fprintf(&b, "preshared_key=%s\n", hex.EncodeToString(p.PresharedKey[:]))
		}
		fmt.Fprintf(&b, "endpoint=%s\n", endpoints[i])
		fmt.Fprintf(&b, "persistent_keepalive_interval=%d\n", p.Keepalive)
		b.WriteString("replace_allowed_ips=true\n")
		for _, a := range p.AllowedIPs {
			fmt.Fprintf(&b, "allowed_ip=%s\n", a)
		}
	}
	return b.String()
}

// sameInterface: the netstack (addresses, DNS, MTU) can stay and only the device needs new keys
// or peers.
func (c *Config) sameInterface(o *Config) bool {
	if c.MTU != o.MTU || len(c.Addresses) != len(o.Addresses) || len(c.DNS) != len(o.DNS) {
		return false
	}
	for i := range c.Addresses {
		if c.Addresses[i] != o.Addresses[i] {
			return false
		}
	}
	for i := range c.DNS {
		if c.DNS[i] != o.DNS[i] {
			return false
		}
	}
	return true
}
