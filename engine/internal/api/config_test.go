package api_test

import (
	"context"
	"encoding/json"
	"fmt"
	"io"
	"net"
	"net/http"
	"os"
	"path/filepath"
	"reflect"
	"strings"
	"testing"
	"time"

	"github.com/anacrolix/torrent"

	"t2j-stream/internal/config"
)

func patch(v *env, body string, hdr map[string]string) (int, map[string]any, []byte) {
	v.t.Helper()
	code, _, b := v.do("PATCH", "/t2j/config", strings.NewReader(body), hdr)
	var m map[string]any
	json.Unmarshal(b, &m)
	return code, m, b
}

func strs(v any) []string {
	out := []string{}
	for _, x := range v.([]any) {
		out = append(out, x.(string))
	}
	return out
}

func getConfig(v *env) map[string]any {
	v.t.Helper()
	code, _, b := v.do("GET", "/t2j/config", nil, nil)
	if code != 200 {
		v.t.Fatalf("GET config %d", code)
	}
	return decode(v.t, b)
}

func TestConfigPatch(t *testing.T) {
	v := newEnv(t, nil)
	cur := getConfig(v)
	if cur["api_version"].(float64) != 1 {
		t.Errorf("api_version %v", cur["api_version"])
	}
	// The full object from GET changes nothing.
	full, _ := json.Marshal(cur)
	code, res, body := patch(v, string(full), nil)
	if code != 200 || len(strs(res["applied"])) != 0 || len(strs(res["restart_required"])) != 0 {
		t.Fatalf("full object: %d %s", code, body)
	}
	if res["config"] == nil {
		t.Error("no config in the answer")
	}

	// A live field.
	code, res, body = patch(v, `{"cache":{"budget_bytes":777000000}}`, nil)
	if code != 200 || !reflect.DeepEqual(strs(res["applied"]), []string{"cache.budget_bytes"}) || len(strs(res["restart_required"])) != 0 {
		t.Fatalf("budget: %d %s", code, body)
	}
	if v.e.Cache().Budget() != 777000000 {
		t.Errorf("budget %d", v.e.Cache().Budget())
	}
	if getConfig(v)["cache"].(map[string]any)["budget_bytes"].(float64) != 777000000 {
		t.Error("GET does not show the new budget")
	}
	// Other live fields reach their owners.
	code, res, body = patch(v, `{"network":{"upload_limit_bytes":4096,"conns_per_torrent":9},"stream":{"linger_seconds":11}}`, nil)
	if code != 200 || !reflect.DeepEqual(strs(res["applied"]), []string{"network.conns_per_torrent", "network.upload_limit_bytes", "stream.linger_seconds"}) &&
		!reflect.DeepEqual(strs(res["applied"]), []string{"network.upload_limit_bytes", "network.conns_per_torrent", "stream.linger_seconds"}) {
		t.Fatalf("%d %s", code, body)
	}

	// A restart-only field: reported, not applied, and sticky.
	if getConfig(v)["network"].(map[string]any)["utp"] != false {
		t.Fatal("fixture: utp is on")
	}
	for i := 0; i < 2; i++ {
		code, res, body = patch(v, `{"network":{"utp":true}}`, nil)
		if code != 200 || len(strs(res["applied"])) != 0 || !reflect.DeepEqual(strs(res["restart_required"]), []string{"network.utp"}) {
			t.Fatalf("utp (%d): %d %s", i, code, body)
		}
		if getConfig(v)["network"].(map[string]any)["utp"] != false {
			t.Error("GET shows the pending value, not the running one")
		}
	}
	// Back to the running value clears it.
	code, res, _ = patch(v, `{"network":{"utp":false}}`, nil)
	if code != 200 || len(strs(res["restart_required"])) != 0 {
		t.Errorf("clearing: %d %v", code, res)
	}

	// Bad bodies.
	for name, b := range map[string]string{
		"unknown field":   `{"cache":{"budget":1}}`,
		"unknown section": `{"bogus":{}}`,
		"bad value":       `{"network":{"mode":"carrier-pigeon"}}`,
		"bad percent":     `{"cache":{"min_free_percent":99}}`,
		"wrong type":      `{"cache":{"budget_bytes":"big"}}`,
		"not an object":   `[1]`,
		"not json":        `{`,
		"newer api":       `{"api_version":2}`,
	} {
		code, _, body := patch(v, b, nil)
		if code != 400 || !strings.Contains(string(body), "bad config") {
			t.Errorf("%s: %d %s", name, code, body)
		}
	}
	// Nothing of the refused patches stuck.
	if v.e.Cache().Budget() != 777000000 {
		t.Error("budget changed by a refused patch")
	}
}

func TestConfigPatchNeedsToken(t *testing.T) {
	v := newEnvTok(t, nil, "tok")
	if code, _, _ := patch(v, `{"cache":{"budget_bytes":5000000}}`, nil); code != 401 {
		t.Errorf("no token: %d", code)
	}
	if code, _, _ := patch(v, `{"cache":{"budget_bytes":5000000}}`, map[string]string{"Authorization": "Bearer nope"}); code != 401 {
		t.Errorf("wrong token: %d", code)
	}
	if v.e.Cache().Budget() == 5000000 {
		t.Error("applied without a token")
	}
	if code, _, _ := patch(v, `{"cache":{"budget_bytes":5000000}}`, map[string]string{"Authorization": "Bearer tok"}); code != 200 || v.e.Cache().Budget() != 5000000 {
		t.Errorf("with token: %d budget %d", code, v.e.Cache().Budget())
	}
	// GET stays open (the plugin reads it for its UI) and never shows the key.
	if code, _, _ := v.do("GET", "/t2j/config", nil, nil); code != 200 {
		t.Errorf("GET %d", code)
	}
}

func TestConfigFileWrittenAndSecretMasked(t *testing.T) {
	path := filepath.Join(t.TempDir(), "config.json")
	v := newEnv(t, func(c *config.Config) { c.ConfigPath = path })
	const conf = "[Interface]\nPrivateKey = not-a-real-key-just-text\n"
	code, _, body := patch(v, fmt.Sprintf(`{"network":{"tunnel":{"wireguard_conf":%q}}}`, conf), nil)
	if code != 200 {
		t.Fatalf("%d %s", code, body)
	}
	if strings.Contains(string(body), "not-a-real-key") {
		t.Error("the answer shows the secret")
	}
	if g := getConfig(v)["network"].(map[string]any)["tunnel"].(map[string]any)["wireguard_conf"]; g != "***" {
		t.Errorf("GET shows %v", g)
	}
	// "***" from a client that wrote GET back does not replace the secret.
	if code, _, body := patch(v, `{"network":{"tunnel":{"wireguard_conf":"***"},"conns_per_torrent":13}}`, nil); code != 200 {
		t.Fatalf("%d %s", code, body)
	}
	st, err := os.Stat(path)
	if err != nil {
		t.Fatal(err)
	}
	if st.Mode().Perm() != 0o600 {
		t.Errorf("mode %v", st.Mode())
	}
	b, _ := os.ReadFile(path)
	f, err := config.DecodeFile(b)
	if err != nil {
		t.Fatalf("%v\n%s", err, b)
	}
	if f.Network.Tunnel.WireguardConf == nil || *f.Network.Tunnel.WireguardConf != conf {
		t.Errorf("secret overwritten in the file: %v", f.Network.Tunnel.WireguardConf)
	}
	if *f.Network.ConnsPerTorrent != 13 || f.APIVersion != 1 {
		t.Errorf("file content %+v", f.Network)
	}
	// And a fresh process reading the file sees the same.
	c, _ := config.Load()
	if err := c.LoadFile(path); err != nil || c.Tunnel.WireguardConf != conf || c.ConnsPerTorrent != 13 {
		t.Errorf("LoadFile: %v %+v", err, c.Tunnel)
	}
	// No temp files left beside it.
	if es, _ := os.ReadDir(filepath.Dir(path)); len(es) != 1 {
		t.Errorf("leftovers: %v", es)
	}
}

// ---- live network mode ----------------------------------------------------------------------

func waitTunnel(t testing.TB, v *env, state string) map[string]any {
	t.Helper()
	var th map[string]any
	waitFor(t, "tunnel "+state, 25*time.Second, func() bool {
		th = tunnelHealth(v)
		if state == "" {
			return th == nil
		}
		return th != nil && th["state"] == state
	})
	return th
}

func mode(v *env) string { return v.health()["network"].(map[string]any)["mode"].(string) }

// readAfter reads the rest of a response, with a deadline.
func readRest(t testing.TB, r io.Reader) []byte {
	t.Helper()
	ch := make(chan []byte, 1)
	go func() { b, _ := io.ReadAll(r); ch <- b }()
	select {
	case b := <-ch:
		return b
	case <-time.After(40 * time.Second):
		t.Fatal("stream stalled")
		return nil
	}
}

func TestLiveSwitchDirectToTunnelAndBackWithOpenStream(t *testing.T) {
	g := startGW(t)
	big := mkSwarmTorrent(t, "Big.mkv", nil, swarmFile{"", randBytes(6 << 20)})
	gwSeed := gwSeeder(t, g, big)
	hostSeed := newSeeder(t, big)
	_ = gwSeed
	v := newEnv(t, nil)
	if mode(v) != "direct" || tunnelHealth(v) != nil {
		t.Fatalf("fixture: %v", v.health()["network"])
	}
	v.upload(map[string]string{"save": "1"}, nil, big.File)
	a, err := v.e.Resolve(context.Background(), big.Hash, "test")
	if err != nil {
		t.Fatal(err)
	}
	a.Torrent().AddClientPeer(hostSeed)
	gwPeer := torrent.PeerInfo{Addr: &net.TCPAddr{IP: net.IPv4(10, 2, 0, 1), Port: 6881}, Trusted: true}

	resp, err := http.Get(v.ts.URL + "/stream?link=" + hexOf(big.Hash) + "&index=1&play")
	if err != nil {
		t.Fatal(err)
	}
	defer resp.Body.Close()
	var got []byte
	head := make([]byte, 256<<10)
	if _, err := io.ReadFull(resp.Body, head); err != nil {
		t.Fatal(err)
	}
	got = append(got, head...)

	// direct -> tunnel while the stream is open
	pb, _ := json.Marshal(map[string]any{"network": map[string]any{"mode": "tunnel", "tunnel": map[string]any{"wireguard_conf": g.conf, "nat_pmp": true}}})
	code, res, body := patch(v, string(pb), nil)
	if code != 200 || len(strs(res["restart_required"])) != 0 {
		t.Fatalf("switch to tunnel: %d %s", code, body)
	}
	th := waitTunnel(t, v, "up")
	if mode(v) != "tunnel" || th["endpoint"] == "" {
		t.Errorf("health after switch: %v", v.health()["network"])
	}
	a.Torrent().AddPeers([]torrent.PeerInfo{gwPeer})
	got = append(got, readRest(t, resp.Body)...)
	if string(got) != string(big.Files[0].Data) {
		t.Fatalf("stream broken by direct->tunnel: %d of %d bytes", len(got), len(big.Files[0].Data))
	}
	// A new stream now runs through the tunnel (the host seeder is not reachable any more).
	waitFor(t, "forwarded port", 20*time.Second, func() bool { return v.e.PeerPort() == natpmpPublicPort })
	code, _, body = v.do("GET", "/stream?link="+hexOf(big.Hash)+"&index=1&play", nil, map[string]string{"Range": "bytes=1000000-1099999"})
	if code != 206 || string(body) != string(big.Files[0].Data[1000000:1100000]) {
		t.Fatalf("range in tunnel mode: %d", code)
	}

	// tunnel -> direct with a stream open: the second half of the file was never read yet.
	resp2, err := http.Get(v.ts.URL + "/stream?link=" + hexOf(big.Hash) + "&index=1&play")
	if err != nil {
		t.Fatal(err)
	}
	defer resp2.Body.Close()
	got = make([]byte, 128<<10)
	if _, err := io.ReadFull(resp2.Body, got); err != nil {
		t.Fatal(err)
	}
	code, res, body = patch(v, `{"network":{"mode":"direct"}}`, nil)
	if code != 200 || len(strs(res["restart_required"])) != 0 {
		t.Fatalf("switch to direct: %d %s", code, body)
	}
	waitFor(t, "direct mode", 10*time.Second, func() bool { return mode(v) == "direct" })
	if tunnelHealth(v) != nil {
		t.Errorf("tunnel still in health: %v", tunnelHealth(v))
	}
	a.Torrent().AddClientPeer(hostSeed)
	got = append(got, readRest(t, resp2.Body)...)
	if string(got) != string(big.Files[0].Data) {
		t.Fatalf("stream broken by tunnel->direct: %d of %d bytes", len(got), len(big.Files[0].Data))
	}
	if v.e.Cache().VerifyFailed() != 0 {
		t.Error("verify failures")
	}
	if h := v.health(); h["status"] != "ok" {
		t.Errorf("health %v", h)
	}
}

func writeConfFile(t testing.TB, dir, conf string) string {
	p := filepath.Join(dir, "wg.conf")
	if err := os.WriteFile(p, []byte(conf), 0o600); err != nil {
		t.Fatal(err)
	}
	return p
}

func TestWireguardConfFileReload(t *testing.T) {
	g1 := startGW(t)
	tor := mkSwarmTorrent(t, "Wg.mkv", nil, swarmFile{"", randBytes(600_000)})
	gwSeeder(t, g1, tor)
	dir := t.TempDir()
	confPath := writeConfFile(t, dir, g1.conf)
	v := tunnelEnv(t, "", func(c *config.Config) { c.Tunnel.WireguardConfFile = confPath })
	waitTunnel(t, v, "up")
	if code, body := v.upload(map[string]string{"save": "1"}, nil, tor.File); code != 200 {
		t.Fatal(code, body)
	}
	a, err := v.e.Resolve(context.Background(), tor.Hash, "test")
	if err != nil {
		t.Fatal(err)
	}
	peer := torrent.PeerInfo{Addr: &net.TCPAddr{IP: net.IPv4(10, 2, 0, 1), Port: 6881}, Trusted: true}
	a.Torrent().AddPeers([]torrent.PeerInfo{peer})
	reload := func() {
		t.Helper()
		v.e.Drop(hexOf(tor.Hash))
		a, err = v.e.Resolve(context.Background(), tor.Hash, "test")
		if err != nil {
			t.Fatal(err)
		}
		a.Torrent().AddPeers([]torrent.PeerInfo{peer})
	}
	stream := func(from int) {
		t.Helper()
		code, _, body := v.do("GET", "/stream?link="+hexOf(tor.Hash)+"&index=1&play", nil, map[string]string{"Range": fmt.Sprintf("bytes=%d-%d", from, from+99999)})
		if code != 206 || string(body) != string(tor.Files[0].Data[from:from+100000]) {
			t.Fatalf("stream at %d: %d", from, code)
		}
	}
	stream(0)
	before := tunnelHealth(v)
	patchFile := fmt.Sprintf(`{"network":{"tunnel":{"wireguard_conf_file":%q}}}`, confPath)

	// 1. Same path, same content: the tunnel is left alone.
	code, res, body := patch(v, patchFile, nil)
	if code != 200 || len(strs(res["restart_required"])) != 0 {
		t.Fatalf("%d %s", code, body)
	}
	time.Sleep(1500 * time.Millisecond)
	if n := v.logs.count("tunnel reconfigured") + v.logs.count("tunnel reconnected"); n != 0 {
		t.Errorf("an unchanged file reconnected the tunnel (%d log lines)", n)
	}
	after := tunnelHealth(v)
	if after["state"] != "up" || after["rx_bytes"].(float64) < before["rx_bytes"].(float64) || after["last_handshake"] != before["last_handshake"] {
		t.Errorf("tunnel was reset: before %v after %v", before, after)
	}

	// 2. New content: another gateway (other keys), same Address -> reconfigured in place.
	g2 := startGW(t)
	gwSeeder(t, g2, tor)
	g1.dev.Close() // from now on only g2 can carry traffic
	os.WriteFile(confPath, []byte(g2.conf), 0o600)
	if code, _, body := patch(v, patchFile, nil); code != 200 {
		t.Fatalf("%d %s", code, body)
	}
	waitFor(t, "in-place reconfigure", 15*time.Second, func() bool { return v.logs.count("tunnel reconfigured in place") == 1 })
	if v.logs.count("tunnel reconnected") != 0 {
		t.Error("an in-place change built a new tunnel")
	}
	waitFor(t, "endpoint of g2", 15*time.Second, func() bool {
		th := tunnelHealth(v)
		return th["endpoint"] == fmt.Sprintf("127.0.0.1:%d", g2.port) && th["state"] == "up"
	})
	reload()        // connections made through the old gateway are dead; start the torrent afresh
	stream(200_000) // not read yet: must come through g2

	// 3. Another Address: a new tunnel, sockets move, traffic flows through it.
	portBefore := v.e.PeerPort()
	g3 := startGWAddr(t, "10.2.0.9")
	gwSeeder(t, g3, tor)
	g2.dev.Close()
	os.WriteFile(confPath, []byte(g3.conf), 0o600)
	if code, _, body := patch(v, patchFile, nil); code != 200 {
		t.Fatalf("%d %s", code, body)
	}
	waitFor(t, "new tunnel", 20*time.Second, func() bool { return v.logs.count("tunnel reconnected") == 1 })
	waitFor(t, "endpoint of g3", 15*time.Second, func() bool {
		th := tunnelHealth(v)
		return th["endpoint"] == fmt.Sprintf("127.0.0.1:%d", g3.port) && th["state"] == "up"
	})
	if v.e.PeerPort() != portBefore && v.e.PeerPort() != natpmpPublicPort {
		t.Errorf("peer port %d (was %d)", v.e.PeerPort(), portBefore)
	}
	reload()
	stream(400_000)
	if h := v.health(); h["status"] != "ok" {
		t.Errorf("health %v", h)
	}
}
