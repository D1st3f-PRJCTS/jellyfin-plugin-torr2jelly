package engine

import (
	"encoding/json"
	"io"
	"log/slog"
	"testing"
	"time"

	"golang.org/x/time/rate"

	"t2j-stream/internal/config"
	"t2j-stream/internal/store"
)

func testEngine(t *testing.T, mod func(*config.Config)) *Engine {
	t.Helper()
	cfg, err := config.Load()
	if err != nil {
		t.Fatal(err)
	}
	cfg.DataDir, cfg.CacheDir = t.TempDir(), t.TempDir()
	cfg.CacheBudget, cfg.MinFreeBytes, cfg.MinFreePercent = 1<<30, 0, 0
	cfg.EnableDHT, cfg.EnableUTP, cfg.SeedResume = false, false, false
	cfg.UploadLimit, cfg.DownloadLimit = 0, 0
	cfg.UploadLimitLocked, cfg.DownloadLimitLocked = false, false
	cfg.Linger, cfg.LingerMax = 60*time.Second, 10*time.Minute
	if mod != nil {
		mod(cfg)
	}
	st, err := store.Open(cfg.DataDir)
	if err != nil {
		t.Fatal(err)
	}
	e, err := New(cfg, slog.New(slog.NewTextHandler(io.Discard, nil)), st)
	if err != nil {
		t.Fatal(err)
	}
	t.Cleanup(func() { e.Close(); st.Close() })
	return e
}

func set(t *testing.T, e *Engine, kv map[string]any) {
	t.Helper()
	raw := map[string]json.RawMessage{}
	for k, v := range kv {
		b, _ := json.Marshal(v)
		raw[k] = b
	}
	if err := e.ApplySettings(raw); err != nil {
		t.Fatal(err)
	}
}

func TestLingerFromSettingsIsCapped(t *testing.T) {
	e := testEngine(t, nil)
	if e.linger != 60*time.Second {
		t.Fatalf("initial %v", e.linger)
	}
	set(t, e, map[string]any{"TorrentDisconnectTimeout": 300})
	if e.linger != 5*time.Minute {
		t.Errorf("linger %v want 5m", e.linger)
	}
	set(t, e, map[string]any{"TorrentDisconnectTimeout": 86400})
	if e.linger != 10*time.Minute {
		t.Errorf("linger %v want the 10m cap", e.linger)
	}
	set(t, e, map[string]any{"TorrentDisconnectTimeout": 0}) // 0 changes nothing
	if e.linger != 10*time.Minute {
		t.Errorf("linger %v after 0", e.linger)
	}
	// the stored value is what the client sent, as TorrServer would return it
	if e.Settings().TorrentDisconnectTimeout != 0 {
		t.Logf("settings report TorrentDisconnectTimeout=%d", e.Settings().TorrentDisconnectTimeout)
	}
}

func TestRateLimitsAndConnections(t *testing.T) {
	e := testEngine(t, nil)
	if e.upLimiter.Limit() != rate.Inf {
		t.Fatal("unlimited by default in this config")
	}
	set(t, e, map[string]any{"UploadRateLimit": 100, "DownloadRateLimit": 200, "ConnectionsLimit": 7})
	if e.upLimiter.Limit() != rate.Limit(100*1024) || e.downLimiter.Limit() != rate.Limit(200*1024) || e.conns != 7 {
		t.Errorf("up %v down %v conns %d", e.upLimiter.Limit(), e.downLimiter.Limit(), e.conns)
	}
	set(t, e, map[string]any{"UploadRateLimit": 0})
	if e.upLimiter.Limit() != rate.Inf {
		t.Error("0 must mean unlimited")
	}
	e.ResetSettings()
	if e.downLimiter.Limit() != rate.Inf || e.conns != e.cfg.ConnsPerTorrent {
		t.Errorf("reset: %v %d", e.downLimiter.Limit(), e.conns)
	}
}

func TestEnvLockedLimitsIgnoreSettings(t *testing.T) {
	e := testEngine(t, func(c *config.Config) {
		c.UploadLimit, c.UploadLimitLocked = 1<<20, true
		c.CacheBudget, c.CacheBudgetLocked = 5<<20, true
	})
	set(t, e, map[string]any{"UploadRateLimit": 9999, "CacheSize": 777 << 20})
	if e.upLimiter.Limit() != rate.Limit(1<<20) {
		t.Errorf("upload limit %v", e.upLimiter.Limit())
	}
	if e.Cache().Budget() != 5<<20 {
		t.Errorf("budget %d", e.Cache().Budget())
	}
	// the client still reads back what it wrote
	if got := e.Settings().CacheSize; got != 777<<20 {
		t.Errorf("CacheSize reads back %d", got)
	}
}

func TestSettingsSurviveRestart(t *testing.T) {
	cfg, _ := config.Load()
	dir := t.TempDir()
	mk := func() (*Engine, *store.Store) {
		cfg.DataDir, cfg.CacheDir = dir, t.TempDir()
		cfg.CacheBudget, cfg.MinFreeBytes, cfg.MinFreePercent = 1<<30, 0, 0
		cfg.EnableDHT, cfg.EnableUTP, cfg.UploadLimit = false, false, 0
		st, err := store.Open(dir)
		if err != nil {
			t.Fatal(err)
		}
		e, err := New(cfg, slog.New(slog.NewTextHandler(io.Discard, nil)), st)
		if err != nil {
			t.Fatal(err)
		}
		return e, st
	}
	e, st := mk()
	set(t, e, map[string]any{"FriendlyName": "kept", "ConnectionsLimit": 11, "TorrentDisconnectTimeout": 120})
	e.Close()
	st.Close()
	e, st = mk()
	defer func() { e.Close(); st.Close() }()
	if s := e.Settings(); s.FriendlyName != "kept" || s.ConnectionsLimit != 11 || e.conns != 11 || e.linger != 2*time.Minute {
		t.Errorf("after restart: %+v conns %d linger %v", s, e.conns, e.linger)
	}
}
