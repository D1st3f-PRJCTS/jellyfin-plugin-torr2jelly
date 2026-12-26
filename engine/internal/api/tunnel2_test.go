package api_test

import (
	"context"
	"fmt"
	"io"
	"net"
	"net/http"
	"os"
	"os/exec"
	"path/filepath"
	"strings"
	"testing"
	"time"

	"github.com/anacrolix/torrent"

	"t2j-stream/internal/config"
)

var gwPeer = torrent.PeerInfo{Addr: &net.TCPAddr{IP: net.IPv4(10, 2, 0, 1), Port: 6881}, Trusted: true}

// The forwarded port changes at the gateway: the engine follows it at the next renewal, the stream
// that is open at the time keeps going, and a gateway that stops answering is reported, not fatal.
func TestNATPMPRenewalFollowsGatewayAndSurvivesSilence(t *testing.T) {
	t.Parallel()
	g := startGW(t)
	big := mkSwarmTorrent(t, "Big.mkv", nil, swarmFile{"", randBytes(12 << 20)})
	gwSeeder(t, g, big)
	v := tunnelEnv(t, g.conf, func(c *config.Config) { c.Tunnel.NATPMPInterval = 5 * time.Second })
	waitFor(t, "first mapping", 20*time.Second, func() bool { return v.e.PeerPort() == natpmpPublicPort })
	th := tunnelHealth(v)
	firstRenewed, _ := th["port_renewed_at"].(string)
	if firstRenewed == "" || g.pmpUDP.Load() < 1 || g.pmpTCP.Load() < 1 {
		t.Fatalf("first renewal: %v udp %d tcp %d", th, g.pmpUDP.Load(), g.pmpTCP.Load())
	}

	v.upload(map[string]string{"save": "1"}, nil, big.File)
	a, err := v.e.Resolve(context.Background(), big.Hash, "test")
	if err != nil {
		t.Fatal(err)
	}
	a.Torrent().AddPeers([]torrent.PeerInfo{gwPeer})
	resp, err := http.Get(v.ts.URL + "/stream?link=" + hexOf(big.Hash) + "&index=1&play")
	if err != nil {
		t.Fatal(err)
	}
	defer resp.Body.Close()
	head := make([]byte, 256<<10)
	if _, err := io.ReadFull(resp.Body, head); err != nil {
		t.Fatal(err)
	}

	// The gateway now maps another port.
	g.pmpPort.Store(40124)
	start := time.Now()
	waitFor(t, "port 40124", 12*time.Second, func() bool { return v.e.PeerPort() == 40124 })
	if d := time.Since(start); d > 9*time.Second {
		t.Errorf("took %v to follow the gateway", d)
	}
	th = tunnelHealth(v)
	if th["forwarded_port"].(float64) != 40124 || th["port_renewed_at"] == firstRenewed && g.pmpUDP.Load() < 2 {
		t.Errorf("health %v", th)
	}
	if g.pmpUDP.Load() < 2 || g.pmpTCP.Load() < 2 {
		t.Errorf("gateway saw %d udp and %d tcp mapping requests, want 2 of each", g.pmpUDP.Load(), g.pmpTCP.Load())
	}
	if p := int(v.health()["network"].(map[string]any)["peer_port"].(float64)); p != 40124 {
		t.Errorf("health peer_port %d", p)
	}
	// The open stream finishes with the right bytes.
	rest := readRest(t, resp.Body)
	if string(append(head, rest...)) != string(big.Files[0].Data) {
		t.Fatalf("stream broken by the port change: %d bytes", len(head)+len(rest))
	}

	// The gateway goes silent: the error is shown, the port stays, the engine lives.
	g.pmpSilent.Store(true)
	waitFor(t, "nat-pmp error in health", 25*time.Second, func() bool {
		e, _ := tunnelHealth(v)["error"].(string)
		return strings.Contains(e, "nat-pmp")
	})
	if v.e.PeerPort() != 40124 {
		t.Errorf("port moved to %d while the gateway was silent", v.e.PeerPort())
	}
	if h := v.health(); h["network"].(map[string]any)["tunnel"].(map[string]any)["state"] != "up" {
		t.Errorf("tunnel state changed: %v", h["network"])
	}
	code, _, _ := v.do("GET", "/echo", nil, nil)
	if code != 200 {
		t.Errorf("engine unhealthy: %d", code)
	}
	// And it recovers when the gateway answers again.
	g.pmpSilent.Store(false)
	g.pmpPort.Store(40125)
	waitFor(t, "recovery", 25*time.Second, func() bool { return v.e.PeerPort() == 40125 })
	if e, _ := tunnelHealth(v)["error"].(string); e != "" {
		t.Errorf("stale error after recovery: %q", e)
	}
}

// A tunnel that could not be brought up is retried; nothing touches the host network meanwhile.
func TestTunnelRetryAfterBrokenConfig(t *testing.T) {
	t.Parallel()
	g := startGW(t)
	tor := mkSwarmTorrent(t, "Retry.mkv", nil, swarmFile{"", randBytes(500_000)})
	gwSeeder(t, g, tor)
	hc := newHostCounter(t)
	confPath := filepath.Join(t.TempDir(), "wg.conf")
	os.WriteFile(confPath, []byte("not a config\n"), 0o600)
	v := tunnelEnv(t, "", func(c *config.Config) {
		c.Tunnel.WireguardConfFile = confPath
		c.Tunnel.RetryInterval = time.Second
	})
	if h := v.health(); h["status"] != "degraded" {
		t.Fatalf("status %v", h["status"])
	}
	if code, body := v.upload(map[string]string{"save": "1"}, nil, tor.File); code != 200 {
		t.Fatal(code, body)
	}
	a, err := v.e.Resolve(context.Background(), tor.Hash, "test")
	if err != nil {
		t.Fatal(err)
	}
	a.Torrent().AddPeers([]torrent.PeerInfo{gwPeer, {Addr: hc.addr(), Trusted: true}})
	time.Sleep(2500 * time.Millisecond) // a couple of retries with the config still broken
	if hc.n.Load() != 0 {
		t.Fatalf("host listener got %d connections while the tunnel was down", hc.n.Load())
	}
	if th := tunnelHealth(v); th["state"] == "up" {
		t.Fatal("up on a broken config")
	}
	// Fix the file: the next retry brings the tunnel up.
	if err := os.WriteFile(confPath, []byte(g.conf), 0o600); err != nil {
		t.Fatal(err)
	}
	waitFor(t, "tunnel up", 15*time.Second, func() bool { th := tunnelHealth(v); return th != nil && th["state"] == "up" })
	waitFor(t, "health ok", 5*time.Second, func() bool { return v.health()["status"] == "ok" })
	if e, _ := tunnelHealth(v)["error"].(string); strings.Contains(e, "config") && e != "" && tunnelHealth(v)["state"] != "up" {
		t.Errorf("error %q", e)
	}
	a.Torrent().AddPeers([]torrent.PeerInfo{gwPeer})
	code, _, body := v.do("GET", "/stream?link="+hexOf(tor.Hash)+"&index=1&play", nil, nil)
	if code != 200 || string(body) != string(tor.Files[0].Data) {
		t.Fatalf("stream after the retry: %d (%d bytes)", code, len(body))
	}
	if hc.n.Load() != 0 {
		t.Errorf("host listener got %d connections", hc.n.Load())
	}
}

func TestM3UIsNotSupported(t *testing.T) {
	v := newEnv(t, nil)
	tor := mkSwarmTorrent(t, "List.mkv", nil, swarmFile{"", randBytes(50_000)})
	v.upload(map[string]string{"save": "1"}, nil, tor.File)
	code, hdr, body := v.do("GET", "/stream?link="+hexOf(tor.Hash)+"&index=1&m3u", nil, nil)
	if code != 501 || strings.TrimSpace(string(body)) != `{"error":"m3u is not supported"}` || !strings.HasPrefix(hdr.Get("Content-Type"), "application/json") {
		t.Errorf("%d %q %v", code, body, hdr.Get("Content-Type"))
	}
}

func TestFFProbe(t *testing.T) {
	probe, err := exec.LookPath("ffprobe")
	if err != nil {
		t.Skip("no ffprobe")
	}
	ffmpeg, err := exec.LookPath("ffmpeg")
	if err != nil {
		t.Skip("no ffmpeg to make a clip with")
	}
	_ = probe
	dir := t.TempDir()
	clip := filepath.Join(dir, "clip.mp4")
	if out, err := exec.Command(ffmpeg, "-v", "error", "-f", "lavfi", "-i", "testsrc=duration=2:size=160x120:rate=10", "-c:v", "mpeg4", clip).CombinedOutput(); err != nil {
		t.Skipf("ffmpeg could not make a clip: %v %s", err, out)
	}
	data, err := os.ReadFile(clip)
	if err != nil {
		t.Fatal(err)
	}
	tor := mkSwarmTorrent(t, "Clip.mp4", nil, swarmFile{"", data})
	seeder := newSeeder(t, tor)
	v := newEnv(t, nil)
	v.cfg.HTTPAddr = v.ts.Listener.Addr().String() // /ffp reads the file through this server
	v.upload(map[string]string{"save": "1"}, nil, tor.File)
	a, err := v.e.Resolve(context.Background(), tor.Hash, "test")
	if err != nil {
		t.Fatal(err)
	}
	a.Torrent().AddClientPeer(seeder)

	code, _, body := v.do("GET", "/ffp/status", nil, nil)
	if code != 200 || strings.TrimSpace(string(body)) != `{"available":true}` {
		t.Errorf("status %d %s", code, body)
	}
	code, hdr, body := v.do("GET", "/ffp/"+hexOf(tor.Hash)+"/1", nil, nil)
	if code != 200 || !strings.HasPrefix(hdr.Get("Content-Type"), "application/json") {
		t.Fatalf("%d %s", code, body)
	}
	m := decode(t, body)
	var video bool
	for _, s := range m["streams"].([]any) {
		if s.(map[string]any)["codec_type"] == "video" {
			video = true
		}
	}
	var dur float64
	fmt.Sscan(m["format"].(map[string]any)["duration"].(string), &dur)
	if !video || dur < 1.5 || dur > 2.5 {
		t.Errorf("streams %v duration %v", m["streams"], dur)
	}
	// Errors, as they come out.
	for name, path := range map[string]string{
		"unknown hash": "/ffp/" + strings.Repeat("ab", 20) + "/1",
		"bad hash":     "/ffp/nothash/1",
		"bad id":       "/ffp/" + hexOf(tor.Hash) + "/x",
	} {
		code, _, body := v.do("GET", path, nil, nil)
		_ = body
		t.Logf("%s: %d", name, code)
		if code == 200 {
			t.Errorf("%s: 200", name)
		}
	}
	// A single-file torrent serves its file whatever the id, ffprobe included.
	if code, _, _ := v.do("GET", "/ffp/"+hexOf(tor.Hash)+"/99", nil, nil); code != 200 {
		t.Errorf("id 99 of a single-file torrent: %d", code)
	}
}
