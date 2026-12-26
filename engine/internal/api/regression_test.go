//go:build !windows

package api_test

// Regression tests for findings of the code review (they reproduced each defect before the fix).

import (
	"context"
	"encoding/json"
	"fmt"
	"net"
	"os"
	"strings"
	"syscall"
	"testing"
	"time"

	"t2j-stream/internal/config"
)

// A peer connection made on the host network in direct mode keeps moving data after the switch
// to tunnel mode (even when the tunnel never comes up: "fail-closed").
func TestDirectToTunnelClosesHostPeers(t *testing.T) {
	big := mkSwarmTorrent(t, "Big.mkv", nil, swarmFile{"", randBytes(8 << 20)})
	hostSeed := newSeeder(t, big)
	v := newEnv(t, func(c *config.Config) { c.DownloadLimit = 256 << 10; c.DownloadLimitLocked = true })
	v.upload(map[string]string{"save": "1"}, nil, big.File)
	a, err := v.e.Resolve(context.Background(), big.Hash, "test")
	if err != nil {
		t.Fatal(err)
	}
	a.Torrent().AddClientPeer(hostSeed)
	a.Torrent().DownloadAll()
	waitFor(t, "some data", 10*time.Second, func() bool { return a.Torrent().BytesCompleted() > 256<<10 })

	pb, _ := json.Marshal(map[string]any{"network": map[string]any{"mode": "tunnel", "tunnel": map[string]any{"wireguard_conf": "not a wireguard config\n"}}})
	code, _, body := patch(v, string(pb), nil)
	if code != 200 {
		t.Fatalf("patch: %d %s", code, body)
	}
	waitFor(t, "sockets on down network", 10*time.Second, func() bool {
		th := tunnelHealth(v)
		return th != nil && th["state"] == "down"
	})
	time.Sleep(500 * time.Millisecond)
	before := a.Torrent().BytesCompleted()
	var hostPeers []string
	for _, pc := range a.Torrent().PeerConns() {
		if ta, ok := pc.RemoteAddr.(*net.TCPAddr); ok && ta.IP.IsLoopback() {
			hostPeers = append(hostPeers, ta.String())
		}
	}
	time.Sleep(3 * time.Second)
	after := a.Torrent().BytesCompleted()
	t.Logf("mode=%s health=%v host peers after switch=%v bytes before=%d after=%d (+%d in 3s)",
		mode(v), v.health()["status_reason"], hostPeers, before, after, after-before)
	if len(hostPeers) > 0 && after > before {
		t.Errorf("LEAK: tunnel mode is down (fail-closed) yet %d bytes came from host-network peers %v", after-before, hostPeers)
	}
}

// /stream with a magnet link adds and loads a torrent without the API token.
func TestStreamDoesNotAddWithoutToken(t *testing.T) {
	v := newEnvTok(t, nil, "secret-token")
	h := strings.Repeat("ab", 20)
	code, _, body := v.do("GET", "/stream?link="+fmt.Sprintf("magnet:?xt=urn:btih:%s%%26tr=udp://tracker.invalid:6969", h)+"&save", nil, nil)
	t.Logf("stream add without token: code %d body %.200s", code, body)
	code2, _ := v.postJSON("/torrents", map[string]any{"action": "list"}, nil)
	_, b := v.postJSON("/torrents", map[string]any{"action": "get", "hash": h}, nil)
	t.Logf("list code %d, get: %.300s, loaded=%d", code2, b, v.loaded())
	if v.e.Get(h) != nil {
		t.Errorf("UNAUTHENTICATED ADD: torrent %s was added (and saved) through /stream without the token", h)
	}
}

// Any PATCH locks the cache budget: /settings CacheSize stops working.
func TestPatchDoesNotLockUntouchedBudget(t *testing.T) {
	v := newEnv(t, func(c *config.Config) { c.CacheBudgetLocked = false })
	v.postJSON("/settings", map[string]any{"action": "set", "sets": map[string]any{"CacheSize": 2 << 30}}, nil)
	b1 := v.e.Cache().Budget()
	patch(v, `{"log":{"level":"debug"}}`, nil)
	v.postJSON("/settings", map[string]any{"action": "set", "sets": map[string]any{"CacheSize": 3 << 30}}, nil)
	b2 := v.e.Cache().Budget()
	t.Logf("budget after CacheSize=2G: %d; after PATCH log.level and CacheSize=3G: %d", b1, b2)
	if b1 == 2<<30 && b2 != 3<<30 {
		t.Errorf("PATCH of an unrelated field locked the budget: /settings CacheSize ignored afterwards")
	}
}

// A refused write (free-space floor) disables data download of the torrent for good.
func TestDownloadResumesAfterDiskFloorLifted(t *testing.T) {
	tor := mkSwarmTorrent(t, "Floor.mkv", nil, swarmFile{"", randBytes(2 << 20)})
	hostSeed := newSeeder(t, tor)
	v := newEnv(t, func(c *config.Config) { c.MinFreeBytes = 1 << 60 })
	v.upload(map[string]string{"save": "1"}, nil, tor.File)
	a, err := v.e.Resolve(context.Background(), tor.Hash, "test")
	if err != nil {
		t.Fatal(err)
	}
	a.Torrent().AddClientPeer(hostSeed)
	a.Torrent().DownloadAll()
	waitFor(t, "a refused write", 10*time.Second, func() bool { return v.e.Cache().WritesRefused() > 0 })
	code, _, body := patch(v, `{"cache":{"min_free_bytes":0,"min_free_percent":0}}`, nil)
	if code != 200 {
		t.Fatalf("patch %d %s", code, body)
	}
	time.Sleep(8 * time.Second)
	t.Logf("refused=%d completed=%d of %d after the floor was lifted", v.e.Cache().WritesRefused(), a.Torrent().BytesCompleted(), a.Torrent().Length())
	if a.Torrent().BytesCompleted() < a.Torrent().Length() {
		t.Errorf("torrent stuck after the disk floor was lifted: %d of %d", a.Torrent().BytesCompleted(), a.Torrent().Length())
	}
}

// direct -> tunnel -> direct while the tunnel is still being brought up: the late reconnect moves
// the sockets to the (dead) tunnel network although the mode is direct again.
func TestLateTunnelStartDoesNotOverrideDirect(t *testing.T) {
	tor := mkSwarmTorrent(t, "Race.mkv", nil, swarmFile{"", randBytes(1 << 20)})
	hostSeed := newSeeder(t, tor)
	v := newEnv(t, nil)
	fifo := t.TempDir() + "/wg.conf"
	if err := syscall.Mkfifo(fifo, 0o600); err != nil {
		t.Skip(err)
	}
	pb, _ := json.Marshal(map[string]any{"network": map[string]any{"mode": "tunnel", "tunnel": map[string]any{"wireguard_conf_file": fifo}}})
	if code, _, body := patch(v, string(pb), nil); code != 200 {
		t.Fatalf("patch tunnel %d %s", code, body)
	}
	time.Sleep(300 * time.Millisecond) // reconnectTunnel now blocks reading the config
	if code, _, body := patch(v, `{"network":{"mode":"direct"}}`, nil); code != 200 {
		t.Fatalf("patch direct %d %s", code, body)
	}
	for i := 0; i < 2; i++ { // wireguardText is read twice (reconnectTunnel, then startTunnel)
		f, err := os.OpenFile(fifo, os.O_WRONLY, 0)
		if err != nil {
			t.Fatal(err)
		}
		f.WriteString("garbage\n")
		f.Close()
		time.Sleep(300 * time.Millisecond)
	}
	time.Sleep(time.Second)
	v.upload(map[string]string{"save": "1"}, nil, tor.File)
	a, err := v.e.Resolve(context.Background(), tor.Hash, "test")
	if err != nil {
		t.Fatal(err)
	}
	a.Torrent().AddClientPeer(hostSeed)
	a.Torrent().DownloadAll()
	time.Sleep(5 * time.Second)
	for _, l := range strings.Split(v.logs.String(), "\n") {
		if strings.Contains(l, "tunnel") || strings.Contains(l, "network mode") || strings.Contains(l, "config patched") {
			t.Log(l)
		}
	}
	t.Logf("mode=%s network=%v completed=%d/%d", mode(v), v.health()["network"], a.Torrent().BytesCompleted(), a.Torrent().Length())
	if mode(v) == "direct" && a.Torrent().BytesCompleted() == 0 {
		t.Errorf("direct mode but no torrent traffic: sockets were left on the dead network by the late reconnect")
	}
}

// Without a token the debug dump is open and carries tracker URLs (passkeys).
func TestDebugDumpNeedsToken(t *testing.T) {
	tor := mkSwarmTorrent(t, "Dbg.mkv", []string{"http://127.0.0.1:1/announce.php?passkey=SECRETPASSKEY"}, swarmFile{"", randBytes(64 << 10)})
	v := newEnv(t, nil)
	v.upload(map[string]string{"save": "1"}, nil, tor.File)
	if _, err := v.e.Resolve(context.Background(), tor.Hash, "test"); err != nil {
		t.Fatal(err)
	}
	time.Sleep(time.Second)
	code, _, body := v.do("GET", "/t2j/debug/client", nil, nil)
	t.Logf("debug dump without token: %d, contains passkey: %v", code, strings.Contains(string(body), "SECRETPASSKEY"))
	if code == 200 && strings.Contains(string(body), "SECRETPASSKEY") {
		t.Errorf("passkey readable without a token through /t2j/debug/client")
	}
}
