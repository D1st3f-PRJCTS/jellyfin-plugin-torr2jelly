package main

import (
	"bytes"
	"encoding/json"
	"errors"
	"net"
	"net/http"
	"os"
	"os/exec"
	"path/filepath"
	"runtime"
	"strings"
	"syscall"
	"testing"
	"time"
)

var binPath string

func TestMain(m *testing.M) {
	dir, err := os.MkdirTemp("", "t2j-bin-")
	if err != nil {
		panic(err)
	}
	binPath = filepath.Join(dir, "t2j-stream")
	if runtime.GOOS == "windows" {
		binPath += ".exe"
	}
	cmd := exec.Command(filepath.Join(runtime.GOROOT(), "bin", "go"), "build", "-o", binPath, ".")
	if out, err := cmd.CombinedOutput(); err != nil {
		os.Stderr.Write(out)
		os.RemoveAll(dir)
		os.Exit(1)
	}
	code := m.Run()
	os.RemoveAll(dir)
	os.Exit(code)
}

func env() []string {
	return []string{"PATH=" + os.Getenv("PATH"), "HOME=" + os.TempDir(), "T2J_MIN_FREE=0", "T2J_MIN_FREE_PERCENT=0"}
}

type proc struct {
	cmd    *exec.Cmd
	stdin  interface{ Close() error }
	stderr *bytes.Buffer
	done   chan error
}

func start(t *testing.T, extraEnv []string, args ...string) *proc {
	t.Helper()
	cmd := exec.Command(binPath, args...)
	cmd.Env = append(env(), extraEnv...)
	p := &proc{cmd: cmd, stderr: &bytes.Buffer{}, done: make(chan error, 1)}
	cmd.Stderr = p.stderr
	in, err := cmd.StdinPipe()
	if err != nil {
		t.Fatal(err)
	}
	p.stdin = in
	if err := cmd.Start(); err != nil {
		t.Fatal(err)
	}
	go func() { p.done <- cmd.Wait() }()
	t.Cleanup(func() {
		select {
		case <-p.done:
		default:
			cmd.Process.Kill()
			<-p.done
		}
	})
	return p
}

func (p *proc) wait(t *testing.T, d time.Duration) int {
	t.Helper()
	select {
	case err := <-p.done:
		p.done <- err // keep it for the cleanup
		if err == nil {
			return 0
		}
		var ee *exec.ExitError
		if errors.As(err, &ee) {
			return ee.ExitCode()
		}
		t.Fatal(err)
	case <-time.After(d):
		t.Fatalf("process did not exit in %v; stderr: %s", d, p.stderr)
	}
	return -1
}

func dirs(t *testing.T) (data, cache string) { return t.TempDir(), t.TempDir() }

// waitInfo waits for engine.json and returns the address from it.
func waitInfo(t *testing.T, p *proc, data string) string {
	t.Helper()
	path := filepath.Join(data, "engine.json")
	dl := time.Now().Add(20 * time.Second)
	for time.Now().Before(dl) {
		if b, err := os.ReadFile(path); err == nil {
			var m map[string]any
			if json.Unmarshal(b, &m) == nil && m["listen"] != nil {
				return m["listen"].(string)
			}
		}
		select {
		case err := <-p.done:
			t.Fatalf("exited early: %v; stderr: %s", err, p.stderr)
		case <-time.After(30 * time.Millisecond):
		}
	}
	t.Fatalf("no engine.json; stderr: %s", p.stderr)
	return ""
}

func TestVersion(t *testing.T) {
	out, err := exec.Command(binPath, "version").Output()
	if err != nil {
		t.Fatal(err)
	}
	var m map[string]any
	if err := json.Unmarshal(out, &m); err != nil || m["api"].(float64) != 1 || m["version"] == "" || m["go"] == "" {
		t.Fatalf("%s %v", out, err)
	}
}

func TestUnknownCommand(t *testing.T) {
	cmd := exec.Command(binPath, "frobnicate")
	cmd.Env = env()
	var se bytes.Buffer
	cmd.Stderr = &se
	err := cmd.Run()
	var ee *exec.ExitError
	if !errors.As(err, &ee) || ee.ExitCode() != 2 || !strings.Contains(se.String(), "unknown command") {
		t.Errorf("%v %q", err, se.String())
	}
}

func TestServeAndExitWithStdin(t *testing.T) {
	data, cache := dirs(t)
	p := start(t, nil, "serve", "--data-dir", data, "--cache-dir", cache, "--listen", "127.0.0.1:0", "--exit-with-stdin", "--log-level", "warn")
	addr := waitInfo(t, p, data)
	resp, err := http.Get("http://" + addr + "/t2j/health")
	if err != nil {
		t.Fatal(err)
	}
	var h map[string]any
	json.NewDecoder(resp.Body).Decode(&h)
	resp.Body.Close()
	if h["status"] != "ok" || h["instance_id"] == "" || h["pid"].(float64) != float64(p.cmd.Process.Pid) {
		t.Errorf("health %v", h)
	}
	info, _ := os.ReadFile(filepath.Join(data, "engine.json"))
	var im map[string]any
	json.Unmarshal(info, &im)
	if im["instance_id"] != h["instance_id"] || im["api"].(float64) != 1 {
		t.Errorf("engine.json %s", info)
	}
	if _, err := os.Stat(filepath.Join(data, "instance-id")); err != nil {
		t.Error("instance-id not kept")
	}
	// Closing stdin shuts down cleanly and removes engine.json.
	p.stdin.Close()
	if code := p.wait(t, 15*time.Second); code != 0 {
		t.Fatalf("exit %d; stderr: %s", code, p.stderr)
	}
	if _, err := os.Stat(filepath.Join(data, "engine.json")); !os.IsNotExist(err) {
		t.Error("engine.json left behind")
	}
	// The instance id survives a restart.
	p2 := start(t, nil, "serve", "--data-dir", data, "--cache-dir", cache, "--listen", "127.0.0.1:0", "--exit-with-stdin")
	addr2 := waitInfo(t, p2, data)
	resp, err = http.Get("http://" + addr2 + "/t2j/health")
	if err != nil {
		t.Fatal(err)
	}
	var h2 map[string]any
	json.NewDecoder(resp.Body).Decode(&h2)
	resp.Body.Close()
	if h2["instance_id"] != h["instance_id"] {
		t.Error("instance id changed across restarts")
	}
	p2.stdin.Close()
	p2.wait(t, 15*time.Second)
}

func TestSecondInstanceOnSameDataDirExits3(t *testing.T) {
	data, cache := dirs(t)
	p := start(t, nil, "serve", "--data-dir", data, "--cache-dir", cache, "--listen", "127.0.0.1:0", "--exit-with-stdin")
	waitInfo(t, p, data)
	_, cache2 := dirs(t)
	p2 := start(t, nil, "serve", "--data-dir", data, "--cache-dir", cache2, "--listen", "127.0.0.1:0")
	if code := p2.wait(t, 20*time.Second); code != 3 || !strings.Contains(p2.stderr.String(), "in use") {
		t.Errorf("exit %d stderr %q", code, p2.stderr)
	}
	// the first one is untouched
	if _, err := os.Stat(filepath.Join(data, "engine.json")); err != nil {
		t.Error("the running instance lost its engine.json")
	}
	p.stdin.Close()
	p.wait(t, 15*time.Second)
}

func TestBusyListenAddressExits4(t *testing.T) {
	ln, err := net.Listen("tcp", "127.0.0.1:0")
	if err != nil {
		t.Fatal(err)
	}
	defer ln.Close()
	data, cache := dirs(t)
	p := start(t, nil, "serve", "--data-dir", data, "--cache-dir", cache, "--listen", ln.Addr().String())
	if code := p.wait(t, 20*time.Second); code != 4 || !strings.Contains(p.stderr.String(), "listen") {
		t.Errorf("exit %d stderr %q", code, p.stderr)
	}
	if _, err := os.Stat(filepath.Join(data, "engine.json")); !os.IsNotExist(err) {
		t.Error("engine.json written for an engine that never served")
	}
}

func TestBadConfigExits2(t *testing.T) {
	data, cache := dirs(t)
	bad := filepath.Join(t.TempDir(), "config.json")
	os.WriteFile(bad, []byte(`{"cache":{"nonsense":1}}`), 0o600)
	cases := map[string]struct {
		env  []string
		args []string
		want string
	}{
		"unknown field in config file": {nil, []string{"--config", bad}, "nonsense"},
		"invalid env":                  {[]string{"T2J_NETWORK_MODE=carrier-pigeon"}, nil, "network mode"},
		"unparsable env":               {[]string{"T2J_CACHE_BUDGET=lots"}, nil, "T2J_CACHE_BUDGET"},
		"empty token file":             {nil, []string{"--api-token-file", filepath.Join(t.TempDir(), "missing")}, "token"},
		"unknown flag":                 {nil, []string{"--frobnicate"}, ""},
	}
	for name, c := range cases {
		args := append([]string{"serve", "--data-dir", data, "--cache-dir", cache, "--listen", "127.0.0.1:0"}, c.args...)
		p := start(t, c.env, args...)
		code := p.wait(t, 15*time.Second)
		if code != 2 || !strings.Contains(p.stderr.String(), c.want) || p.stderr.Len() == 0 {
			t.Errorf("%s: exit %d stderr %q", name, code, p.stderr)
		}
	}
}

func TestConfigFileIsUsedAndRewritten(t *testing.T) {
	data, cache := dirs(t)
	cfgPath := filepath.Join(t.TempDir(), "config.json")
	os.WriteFile(cfgPath, []byte(`{"api_version":1,"cache":{"budget_bytes":123456789}}`), 0o600)
	tokenPath := filepath.Join(t.TempDir(), "token")
	os.WriteFile(tokenPath, []byte("tok\n"), 0o600)
	p := start(t, nil, "serve", "--data-dir", data, "--cache-dir", cache, "--listen", "127.0.0.1:0", "--config", cfgPath, "--api-token-file", tokenPath, "--exit-with-stdin")
	addr := waitInfo(t, p, data)
	resp, err := http.Get("http://" + addr + "/t2j/config")
	if err != nil {
		t.Fatal(err)
	}
	var c map[string]any
	json.NewDecoder(resp.Body).Decode(&c)
	resp.Body.Close()
	if c["cache"].(map[string]any)["budget_bytes"].(float64) != 123456789 {
		t.Errorf("config file not read: %v", c["cache"])
	}
	req, _ := http.NewRequest("PATCH", "http://"+addr+"/t2j/config", strings.NewReader(`{"stream":{"linger_seconds":42}}`))
	if r, err := http.DefaultClient.Do(req); err != nil || r.StatusCode != 401 {
		t.Fatalf("PATCH without the token: %v %v", r, err)
	}
	req, _ = http.NewRequest("PATCH", "http://"+addr+"/t2j/config", strings.NewReader(`{"stream":{"linger_seconds":42}}`))
	req.Header.Set("Authorization", "Bearer tok")
	if r, err := http.DefaultClient.Do(req); err != nil || r.StatusCode != 200 {
		t.Fatalf("PATCH: %v %v", r, err)
	}
	b, _ := os.ReadFile(cfgPath)
	if !strings.Contains(string(b), `"linger_seconds": 42`) || !strings.Contains(string(b), "123456789") {
		t.Errorf("config.json not rewritten: %s", b)
	}
	if st, _ := os.Stat(cfgPath); runtime.GOOS != "windows" && st.Mode().Perm() != 0o600 {
		t.Errorf("mode %v", st.Mode())
	}
	p.stdin.Close()
	p.wait(t, 15*time.Second)
}

func TestSignalsShutDownCleanly(t *testing.T) {
	if runtime.GOOS == "windows" {
		t.Skip("POSIX signals")
	}
	for _, c := range []struct {
		sig  syscall.Signal
		name string
	}{{syscall.SIGTERM, "terminated"}, {syscall.SIGINT, "interrupt"}} {
		t.Run(c.name, func(t *testing.T) {
			data, cache := dirs(t)
			logPath := filepath.Join(t.TempDir(), "engine.log")
			p := start(t, nil, "serve", "--data-dir", data, "--cache-dir", cache, "--listen", "127.0.0.1:0", "--log-file", logPath)
			addr := waitInfo(t, p, data)
			if resp, err := http.Get("http://" + addr + "/t2j/health"); err != nil {
				t.Fatal(err)
			} else {
				resp.Body.Close()
			}
			if err := p.cmd.Process.Signal(c.sig); err != nil {
				t.Fatal(err)
			}
			if code := p.wait(t, 15*time.Second); code != 0 {
				t.Fatalf("exit %d; stderr %s", code, p.stderr)
			}
			if _, err := os.Stat(filepath.Join(data, "engine.json")); !os.IsNotExist(err) {
				t.Error("engine.json left behind")
			}
			b, _ := os.ReadFile(logPath)
			log := string(b)
			if !strings.Contains(log, "shutting down") || !strings.Contains(log, "signal "+c.name) || !strings.Contains(log, `"stopped"`) && !strings.Contains(log, "stopped") {
				t.Errorf("log: %s", log)
			}
			if strings.Index(log, "shutting down") > strings.LastIndex(log, "stopped") {
				t.Error("'stopped' before 'shutting down'")
			}
			// the port is free again
			if ln, err := net.Listen("tcp", addr); err != nil {
				t.Errorf("listen address still taken: %v", err)
			} else {
				ln.Close()
			}
		})
	}
}

// Off loopback the engine refuses to start without an API token.
func TestListenOffLoopbackNeedsToken(t *testing.T) {
	data, cache := dirs(t)
	for _, addr := range []string{"0.0.0.0:0", ":0", "[::]:0"} {
		p := start(t, nil, "serve", "--data-dir", data, "--cache-dir", cache, "--listen", addr, "--log-level", "warn")
		code := p.wait(t, 15*time.Second)
		if code != 2 || !strings.Contains(p.stderr.String(), "API token") {
			t.Errorf("%s: exit %d stderr %q", addr, code, p.stderr)
		}
	}
	// loopback and localhost need none
	p := start(t, nil, "serve", "--data-dir", data, "--cache-dir", cache, "--listen", "localhost:0", "--exit-with-stdin", "--log-level", "warn")
	waitInfo(t, p, data)
	p.stdin.Close()
	if code := p.wait(t, 15*time.Second); code != 0 {
		t.Errorf("localhost: exit %d stderr %q", code, p.stderr)
	}
}

func TestListenOffLoopbackWithTokenFile(t *testing.T) {
	data, cache := dirs(t)
	tf := filepath.Join(t.TempDir(), "token")
	os.WriteFile(tf, []byte("synthetic-token\n"), 0o600)
	p := start(t, []string{"T2J_API_TOKEN_FILE=" + tf}, "serve", "--data-dir", data, "--cache-dir", cache, "--listen", "0.0.0.0:0", "--exit-with-stdin", "--log-level", "warn")
	addr := waitInfo(t, p, data)
	_, port, _ := net.SplitHostPort(addr)
	url := "http://127.0.0.1:" + port + "/t2j/config"
	do := func(auth string) int {
		req, _ := http.NewRequest("PATCH", url, strings.NewReader(`{}`))
		if auth != "" {
			req.Header.Set("Authorization", auth)
		}
		resp, err := http.DefaultClient.Do(req)
		if err != nil {
			t.Fatal(err)
		}
		resp.Body.Close()
		return resp.StatusCode
	}
	if c := do(""); c != 401 {
		t.Errorf("PATCH without token: %d", c)
	}
	if c := do("Bearer synthetic-token"); c != 200 {
		t.Errorf("PATCH with token: %d", c)
	}
	// the debug dump needs the token as well, and is available with it
	req, _ := http.NewRequest("GET", "http://127.0.0.1:"+port+"/t2j/debug/client", nil)
	req.Header.Set("Authorization", "Bearer synthetic-token")
	resp, err := http.DefaultClient.Do(req)
	if err != nil {
		t.Fatal(err)
	}
	resp.Body.Close()
	if resp.StatusCode != 200 {
		t.Errorf("debug/client with token: %d", resp.StatusCode)
	}
	// the token file may also come from the environment-less flag
	p.stdin.Close()
	if code := p.wait(t, 15*time.Second); code != 0 {
		t.Errorf("exit %d stderr %q", code, p.stderr)
	}
}

// PATCH rewrites config.json with the explicit layer only: what the file had plus the patch, not
// the defaults and the environment.
func TestPatchKeepsConfigFileSparse(t *testing.T) {
	data, cache := dirs(t)
	cfgPath := filepath.Join(t.TempDir(), "config.json")
	os.WriteFile(cfgPath, []byte(`{"seeding":{"ratio":2}}`), 0o600)
	p := start(t, []string{"T2J_PEER_PORT=0"}, "serve", "--data-dir", data, "--cache-dir", cache, "--listen", "127.0.0.1:0", "--config", cfgPath, "--exit-with-stdin", "--log-level", "warn")
	addr := waitInfo(t, p, data)
	req, _ := http.NewRequest("PATCH", "http://"+addr+"/t2j/config", strings.NewReader(`{"log":{"level":"debug"}}`))
	resp, err := http.DefaultClient.Do(req)
	if err != nil {
		t.Fatal(err)
	}
	resp.Body.Close()
	if resp.StatusCode != 200 {
		t.Fatalf("PATCH %d", resp.StatusCode)
	}
	b, _ := os.ReadFile(cfgPath)
	var m map[string]any
	if err := json.Unmarshal(b, &m); err != nil {
		t.Fatalf("%v\n%s", err, b)
	}
	if len(m) != 3 || m["api_version"] != float64(1) || m["seeding"].(map[string]any)["ratio"] != float64(2) || m["log"].(map[string]any)["level"] != "debug" {
		t.Errorf("config.json: %s", b)
	}
	p.stdin.Close()
	p.wait(t, 15*time.Second)
}
