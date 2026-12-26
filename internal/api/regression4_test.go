package api_test

// Regression test for the first start under the plugin in tunnel mode (plugin 1.8.0.0): uTP on
// (the default) and peer_port 0 made the engine listen for UDP in the tunnel's netstack without a
// local address, and the netstack panicked ("invalid protocol number = 0"). The other tunnel
// tests ran with uTP off, so no UDP socket was ever made in the tunnel.

import (
	"context"
	"fmt"
	"net"
	"testing"
	"time"

	"github.com/anacrolix/torrent"

	"t2j-stream/internal/config"
)

func TestTunnelStartWithUTPAndPortZero(t *testing.T) {
	g := startGW(t)
	tor := mkSwarmTorrent(t, "Show U", nil, swarmFile{"Episode 1.mkv", randBytes(600_001)})
	gwSeeder(t, g, tor)
	// As the plugin starts it: tunnel, NAT-PMP, uTP and the defaults' UDP sockets, no fixed port.
	v := tunnelEnv(t, g.conf, func(c *config.Config) {
		c.EnableUTP = true
		c.PeerPort = 0
	})
	waitFor(t, "tunnel up and the forwarded port taken", 20*time.Second, func() bool {
		th := tunnelHealth(v)
		return th != nil && th["state"] == "up" && v.e.PeerPort() == natpmpPublicPort
	})
	h := v.health()
	if h["status"] != "ok" || h["network"].(map[string]any)["socket_network"] != "tunnel" {
		t.Errorf("health %v", h)
	}
	if code, body := v.upload(map[string]string{"save": "1"}, nil, tor.File); code != 200 {
		t.Fatal(code, body)
	}
	a, err := v.e.Resolve(context.Background(), tor.Hash, "test")
	if err != nil {
		t.Fatal(err)
	}
	a.Torrent().AddPeers([]torrent.PeerInfo{{Addr: &net.TCPAddr{IP: net.IPv4(10, 2, 0, 1), Port: 6881}, Trusted: true}})
	data, _ := fileByID(tor, 1)
	code, _, body := v.do("GET", fmt.Sprintf("/stream?link=%s&index=1&play", hexOf(tor.Hash)), nil, map[string]string{"Range": "bytes=100000-299999"})
	if code != 206 || string(body) != string(data[100000:300000]) {
		t.Fatalf("range through the tunnel with uTP on: %d (%d bytes)", code, len(body))
	}
}
