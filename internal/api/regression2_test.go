package api_test

// Regression test from the second review: tracker names must not be resolved under the engine lock.

import (
	"context"
	"testing"
	"time"
)

// load resolves UDP tracker names under the engine lock: a DNS that does not answer stalls the API.
func TestSlowTrackerDNSDoesNotStallAPI(t *testing.T) {
	g := startGW(t) // the gateway at 10.2.0.1 runs no DNS server: lookups time out
	tor := mkSwarmTorrent(t, "Dns.mkv", []string{"udp://a.example:6969/announce", "udp://b.example:6969/announce"}, swarmFile{"", randBytes(64 << 10)})
	v := tunnelEnv(t, g.conf, nil)
	waitFor(t, "tunnel up", 20*time.Second, func() bool { th := tunnelHealth(v); return th != nil && th["state"] == "up" })
	v.upload(map[string]string{"save": "1"}, nil, tor.File)
	go v.e.Resolve(context.Background(), tor.Hash, "test")
	time.Sleep(300 * time.Millisecond)
	start := time.Now()
	v.health()
	d := time.Since(start)
	t.Logf("/t2j/health took %v while the torrent was loading", d)
	if d > 3*time.Second {
		t.Errorf("API stalled %v: tracker names are resolved under the engine lock", d)
	}
}
