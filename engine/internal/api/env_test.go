package api_test

import (
	"bytes"
	"context"
	"crypto/rand"
	"crypto/sha1"
	"encoding/hex"
	"encoding/json"
	"io"
	"log/slog"
	"mime/multipart"
	"net"
	"net/http"
	"net/http/httptest"
	"net/textproto"
	"os"
	"path/filepath"
	"strings"
	"sync"
	"testing"
	"time"

	"github.com/anacrolix/torrent"
	"github.com/anacrolix/torrent/bencode"
	"github.com/anacrolix/torrent/metainfo"
	"github.com/anacrolix/torrent/storage"

	"t2j-stream/internal/api"
	"t2j-stream/internal/config"
	"t2j-stream/internal/engine"
	"t2j-stream/internal/store"
)

const pieceLen = 32 << 10

// swarmFile is one file of a synthetic torrent.
type swarmFile struct {
	Path string // relative to the torrent name; empty for a single-file torrent
	Data []byte
}

// swarmTorrent is a synthetic torrent: random data, its .torrent bytes and info-hash.
type swarmTorrent struct {
	Name  string
	Files []swarmFile
	File  []byte // .torrent
	Hash  metainfo.Hash
	Info  metainfo.Info
}

func randBytes(n int) []byte {
	b := make([]byte, n)
	if _, err := rand.Read(b); err != nil {
		panic(err)
	}
	return b
}

// mkSwarmTorrent builds a torrent of the files. Pass one file with an empty Path for a
// single-file torrent named name.
func mkSwarmTorrent(t testing.TB, name string, trackers []string, files ...swarmFile) *swarmTorrent {
	t.Helper()
	info := metainfo.Info{Name: name, PieceLength: pieceLen}
	var all []byte
	for _, f := range files {
		all = append(all, f.Data...)
		if f.Path != "" {
			info.Files = append(info.Files, metainfo.FileInfo{Path: strings.Split(f.Path, "/"), Length: int64(len(f.Data))})
		}
	}
	if info.Files == nil {
		info.Length = int64(len(all))
	}
	for off := 0; off < len(all); off += pieceLen {
		s := sha1.Sum(all[off:min(off+pieceLen, len(all))])
		info.Pieces = append(info.Pieces, s[:]...)
	}
	ib, err := bencode.Marshal(info)
	if err != nil {
		t.Fatal(err)
	}
	mi := metainfo.MetaInfo{InfoBytes: ib}
	if len(trackers) > 0 {
		mi.Announce = trackers[0]
		mi.AnnounceList = [][]string{trackers}
	}
	var buf bytes.Buffer
	if err := mi.Write(&buf); err != nil {
		t.Fatal(err)
	}
	return &swarmTorrent{Name: name, Files: files, File: buf.Bytes(), Hash: metainfo.HashBytes(ib), Info: info}
}

// writeTo lays the data out the way anacrolix's file storage expects it under dir.
func (s *swarmTorrent) writeTo(t testing.TB, dir string) {
	t.Helper()
	for _, f := range s.Files {
		p := filepath.Join(dir, s.Name)
		if f.Path != "" {
			p = filepath.Join(p, filepath.FromSlash(f.Path))
		}
		if err := os.MkdirAll(filepath.Dir(p), 0o755); err != nil {
			t.Fatal(err)
		}
		if err := os.WriteFile(p, f.Data, 0o644); err != nil {
			t.Fatal(err)
		}
	}
}

// newSeeder starts a client on 127.0.0.1 that has every torrent completely, without DHT or trackers.
func newSeeder(t testing.TB, torrents ...*swarmTorrent) *torrent.Client {
	t.Helper()
	dir := t.TempDir()
	cfg := torrent.NewDefaultClientConfig()
	cfg.DataDir = dir
	cfg.DefaultStorage = storage.NewFile(dir)
	cfg.NoDHT = true
	cfg.DisableTrackers = true
	cfg.DisableIPv6 = true
	cfg.DisableUTP = true
	cfg.NoDefaultPortForwarding = true
	cfg.Seed = true
	cfg.SetListenAddr("127.0.0.1:0")
	cfg.Slogger = slog.New(slog.DiscardHandler)
	for _, s := range torrents {
		s.writeTo(t, dir)
	}
	cl, err := torrent.NewClient(cfg)
	if err != nil {
		t.Fatal(err)
	}
	t.Cleanup(func() { cl.Close() })
	for _, s := range torrents {
		tt, err := cl.AddTorrent(&metainfo.MetaInfo{InfoBytes: mustInfoBytes(t, s)})
		if err != nil {
			t.Fatal(err)
		}
		waitFor(t, "seeder to have "+s.Name, 20*time.Second, func() bool { return tt.BytesCompleted() == tt.Length() })
	}
	return cl
}

func mustInfoBytes(t testing.TB, s *swarmTorrent) []byte {
	mi, err := metainfo.Load(bytes.NewReader(s.File))
	if err != nil {
		t.Fatal(err)
	}
	return mi.InfoBytes
}

func waitFor(t testing.TB, what string, d time.Duration, cond func() bool) {
	t.Helper()
	dl := time.Now().Add(d)
	for !cond() {
		if time.Now().After(dl) {
			t.Fatalf("timeout waiting for %s", what)
		}
		time.Sleep(10 * time.Millisecond)
	}
}

type env struct {
	t      testing.TB
	cfg    *config.Config
	e      *engine.Engine
	api    *api.Server
	ts     *httptest.Server
	st     *store.Store
	shutdn chan struct{}
	closed bool
	logs   *logBuf
}

func newEnv(t testing.TB, mod func(*config.Config)) *env { return newEnvTok(t, mod, "") }

func newEnvTok(t testing.TB, mod func(*config.Config), token string) *env {
	t.Helper()
	cfg, err := config.Load()
	if err != nil {
		t.Fatal(err)
	}
	cfg.DataDir = t.TempDir()
	cfg.CacheDir = t.TempDir()
	cfg.CacheBudget = 1 << 30
	cfg.MinFreeBytes, cfg.MinFreePercent = 0, 0
	cfg.PeerPort = 0
	cfg.EnableDHT, cfg.EnableLPD, cfg.EnableUTP, cfg.EnableIPv6 = false, false, false, false
	cfg.SeedResume = false
	cfg.NetworkMode = "direct"
	cfg.Readahead = 1 << 20
	cfg.ProtectEdges = 64 << 10
	cfg.MetadataTimeout = 5 * time.Second
	cfg.UploadLimit = 0
	if mod != nil {
		mod(cfg)
	}
	if err := cfg.Validate(); err != nil {
		t.Fatal(err)
	}
	logs := &logBuf{}
	log := slog.New(slog.NewTextHandler(logs, &slog.HandlerOptions{Level: slog.LevelInfo}))
	st, err := store.Open(cfg.DataDir)
	if err != nil {
		t.Fatal(err)
	}
	e, err := engine.New(cfg, log, st)
	if err != nil {
		t.Fatal(err)
	}
	e.Start()
	srv := api.New(e, cfg, log)
	v := &env{t: t, cfg: cfg, e: e, api: srv, st: st, shutdn: make(chan struct{}, 4), logs: logs}
	srv.RegisterManage(&api.Manage{InstanceID: "test", Token: token, StartedAt: time.Now(), Shutdown: func() { v.shutdn <- struct{}{} }})
	v.ts = httptest.NewServer(srv)
	t.Cleanup(v.close)
	return v
}

func (v *env) close() {
	if v.closed {
		return
	}
	v.closed = true
	e, st := v.e, v.st
	{
		v.ts.Close()
		e.Close()
		st.Close()
	}
}

// do sends a request and returns status, headers and the whole body.
func (v *env) do(method, path string, body io.Reader, hdr map[string]string) (int, http.Header, []byte) {
	v.t.Helper()
	req, err := http.NewRequest(method, v.ts.URL+path, body)
	if err != nil {
		v.t.Fatal(err)
	}
	for k, val := range hdr {
		req.Header.Set(k, val)
	}
	ctx, cancel := context.WithTimeout(context.Background(), 40*time.Second)
	defer cancel()
	resp, err := v.ts.Client().Do(req.WithContext(ctx))
	if err != nil {
		v.t.Fatal(err)
	}
	defer resp.Body.Close()
	b, err := io.ReadAll(resp.Body)
	if err != nil {
		v.t.Fatal(err)
	}
	return resp.StatusCode, resp.Header, b
}

func (v *env) postJSON(path string, obj any, hdr map[string]string) (int, []byte) {
	v.t.Helper()
	b, _ := json.Marshal(obj)
	h := map[string]string{"Content-Type": "application/json"}
	for k, val := range hdr {
		h[k] = val
	}
	code, _, out := v.do("POST", path, bytes.NewReader(b), h)
	return code, out
}

// upload sends .torrent files as multipart; fields are extra form values.
func (v *env) upload(fields map[string]string, hdr map[string]string, files ...[]byte) (int, []byte) {
	v.t.Helper()
	var buf bytes.Buffer
	mw := multipart.NewWriter(&buf)
	for k, val := range fields {
		mw.WriteField(k, val)
	}
	for i, f := range files {
		h := textproto.MIMEHeader{}
		h.Set("Content-Disposition", `form-data; name="file"; filename="t`+string(rune('a'+i))+`.torrent"`)
		h.Set("Content-Type", "application/x-bittorrent")
		w, _ := mw.CreatePart(h)
		w.Write(f)
	}
	mw.Close()
	h := map[string]string{"Content-Type": mw.FormDataContentType()}
	for k, val := range hdr {
		h[k] = val
	}
	code, _, out := v.do("POST", "/torrent/upload", &buf, h)
	return code, out
}

func (v *env) health() map[string]any {
	v.t.Helper()
	code, _, b := v.do("GET", "/t2j/health", nil, nil)
	if code != 200 {
		v.t.Fatalf("health %d", code)
	}
	var m map[string]any
	if err := json.Unmarshal(b, &m); err != nil {
		v.t.Fatal(err)
	}
	return m
}

func (v *env) loaded() int {
	return int(v.health()["torrents"].(map[string]any)["loaded"].(float64))
}

func hexOf(h metainfo.Hash) string { return hex.EncodeToString(h[:]) }

func decode(t testing.TB, b []byte) map[string]any {
	t.Helper()
	var m map[string]any
	if err := json.Unmarshal(b, &m); err != nil {
		t.Fatalf("not a JSON object: %q", b)
	}
	return m
}

func freePort(t testing.TB) int {
	t.Helper()
	l, err := net.Listen("tcp4", "127.0.0.1:0")
	if err != nil {
		t.Fatal(err)
	}
	defer l.Close()
	return l.Addr().(*net.TCPAddr).Port
}

func discardLogger() *slog.Logger { return slog.New(slog.DiscardHandler) }

func mustMI(t testing.TB, s *swarmTorrent) *metainfo.MetaInfo {
	mi, err := metainfo.Load(bytes.NewReader(s.File))
	if err != nil {
		t.Fatal(err)
	}
	return mi
}

// logBuf collects the engine's log so tests can see which path a change took.
type logBuf struct {
	mu sync.Mutex
	b  strings.Builder
}

func (l *logBuf) Write(p []byte) (int, error) {
	l.mu.Lock()
	defer l.mu.Unlock()
	return l.b.Write(p)
}

func (l *logBuf) String() string {
	l.mu.Lock()
	defer l.mu.Unlock()
	return l.b.String()
}

func (l *logBuf) count(sub string) int { return strings.Count(l.String(), sub) }
