package config

import (
	"encoding/json"
	"os"
	"path/filepath"
	"reflect"
	"strings"
	"testing"
	"time"
)

func load(t *testing.T) *Config {
	t.Helper()
	c, err := Load()
	if err != nil {
		t.Fatal(err)
	}
	return c
}

func TestLoadFileMissingIsNotAnError(t *testing.T) {
	c := load(t)
	p := filepath.Join(t.TempDir(), "nope.json")
	if err := c.LoadFile(p); err != nil {
		t.Fatal(err)
	}
	if c.ConfigPath != p {
		t.Errorf("ConfigPath %q", c.ConfigPath)
	}
}

func TestLoadFileErrors(t *testing.T) {
	dir := t.TempDir()
	for name, body := range map[string]string{
		"unknown field":     `{"api_version":1,"cache":{"budget":1}}`,
		"unknown top field": `{"bogus":true}`,
		"newer api":         `{"api_version":2}`,
		"not json":          `{`,
		"wrong type":        `{"cache":{"budget_bytes":"big"}}`,
	} {
		p := filepath.Join(dir, strings.ReplaceAll(name, " ", "_")+".json")
		os.WriteFile(p, []byte(body), 0o600)
		if err := load(t).LoadFile(p); err == nil {
			t.Errorf("%s: accepted", name)
		} else if !strings.Contains(err.Error(), filepath.Base(p)) && name != "newer api" {
			t.Logf("%s: %v", name, err) // path in the message is nice to have, not required
		}
	}
	if err := load(t).LoadFile(dir); err == nil { // a directory
		t.Error("directory accepted")
	}
}

func TestLoadFileApplies(t *testing.T) {
	p := filepath.Join(t.TempDir(), "c.json")
	os.WriteFile(p, []byte(`{"api_version":1,"listen":"127.0.0.1:9","cache":{"budget_bytes":12345},
	  "network":{"mode":"tunnel","utp":false,"upload_limit_bytes":777,"tunnel":{"nat_pmp_interval_seconds":20}},
	  "seeding":{"hours":1.5,"rules":[{"tracker_host":"example.invalid","ratio":2,"hours":3}]},
	  "stream":{"linger_seconds":5}}`), 0o600)
	c := load(t)
	if err := c.LoadFile(p); err != nil {
		t.Fatal(err)
	}
	if c.HTTPAddr != "127.0.0.1:9" || c.CacheBudget != 12345 || !c.CacheBudgetLocked || c.NetworkMode != "tunnel" || c.EnableUTP ||
		c.UploadLimit != 777 || !c.UploadLimitLocked || c.DownloadLimitLocked || c.Tunnel.NATPMPInterval != 20*time.Second ||
		c.SeedTime != 90*time.Minute || len(c.SeedRules) != 1 || c.SeedRules[0].TrackerHost != "example.invalid" || c.Linger != 5*time.Second {
		t.Errorf("%+v", c)
	}
	// untouched fields keep their defaults
	if c.ConnsPerTorrent != 50 || c.LogLevel != "info" {
		t.Errorf("defaults lost: %+v", c)
	}
}

func TestToFileApplyRoundTrip(t *testing.T) {
	a := load(t)
	a.HTTPAddr, a.CacheBudget, a.MinFreeBytes, a.MinFreePercent = "127.0.0.1:1234", 99<<20, 5<<20, 7.5
	a.NetworkMode, a.PeerPort, a.PortFile, a.EnableUTP, a.EnableDHT = "tunnel", 6000, "/x/port", false, true
	a.UploadLimit, a.DownloadLimit, a.ConnsPerTorrent = 1000, 2000, 12
	a.Tunnel.WireguardConf, a.Tunnel.NATPMPGateway, a.Tunnel.NATPMPInterval = "[Interface]\n", "10.2.0.1", 33*time.Second
	a.SeedRatio, a.SeedTime, a.SeedMaxActive = 1.5, 36*time.Hour, 4
	a.SeedRules = []SeedRule{{"a.invalid", 1, 2}}
	a.Readahead, a.Linger, a.LingerMax, a.MetadataTimeout = 5<<20, 7*time.Second, 70*time.Second, 9*time.Second
	a.PeerIDPrefix, a.UserAgent, a.LogLevel, a.LogFormat = "-XX0001-", "ua", "debug", "text"

	buf, err := json.Marshal(a.ToFile())
	if err != nil {
		t.Fatal(err)
	}
	f, err := DecodeFile(buf)
	if err != nil {
		t.Fatal(err)
	}
	b := load(t)
	b.Apply(f)
	ja, _ := json.Marshal(a.ToFile())
	jb, _ := json.Marshal(b.ToFile())
	if string(ja) != string(jb) {
		t.Fatalf("round trip differs:\n%s\n%s", ja, jb)
	}
	if b.SeedTime != 36*time.Hour || b.Tunnel.NATPMPInterval != 33*time.Second || !reflect.DeepEqual(a.SeedRules, b.SeedRules) {
		t.Error("durations or rules")
	}
	// empty config has empty (non-nil) rules and api_version 1
	e := load(t).ToFile()
	if e.APIVersion != 1 || e.Seeding.Rules == nil {
		t.Errorf("%+v", e)
	}
}

func TestCloneIsIndependent(t *testing.T) {
	a := load(t)
	a.SeedRules = []SeedRule{{"x", 1, 1}}
	b := a.Clone()
	b.SeedRules[0].Ratio = 9
	b.CacheBudget = 1
	if a.SeedRules[0].Ratio != 1 || a.CacheBudget == 1 {
		t.Error("Clone shares state")
	}
}

func TestMergePatch(t *testing.T) {
	target := map[string]any{"a": 1.0, "b": map[string]any{"c": 2.0, "d": 3.0}, "e": "x"}
	patch := map[string]any{"b": map[string]any{"c": nil, "f": 4.0}, "e": nil, "g": map[string]any{"h": 1.0}}
	got := MergePatch(target, patch)
	want := map[string]any{"a": 1.0, "b": map[string]any{"d": 3.0, "f": 4.0}, "g": map[string]any{"h": 1.0}}
	if !reflect.DeepEqual(got, want) {
		t.Fatalf("%v", got)
	}
	if got := MergePatch(nil, map[string]any{"x": 1.0, "y": nil}); !reflect.DeepEqual(got, map[string]any{"x": 1.0}) {
		t.Errorf("nil target: %v", got)
	}
	// a non-object replaces an object and the other way round
	got = MergePatch(map[string]any{"a": map[string]any{"b": 1.0}}, map[string]any{"a": "s"})
	if got["a"] != "s" {
		t.Error("scalar over object")
	}
	got = MergePatch(map[string]any{"a": "s"}, map[string]any{"a": map[string]any{"b": nil}})
	if !reflect.DeepEqual(got["a"], map[string]any{}) {
		t.Errorf("object over scalar: %v", got["a"])
	}
}

func TestWriteFile(t *testing.T) {
	dir := t.TempDir()
	p := filepath.Join(dir, "config.json")
	os.WriteFile(p, []byte("old"), 0o644)
	c := load(t)
	c.Tunnel.WireguardConf = "secret"
	if err := WriteFile(p, c.ToFile()); err != nil {
		t.Fatal(err)
	}
	st, err := os.Stat(p)
	if err != nil {
		t.Fatal(err)
	}
	if st.Mode().Perm() != 0o600 {
		t.Errorf("mode %v", st.Mode())
	}
	b, _ := os.ReadFile(p)
	if _, err := DecodeFile(b); err != nil {
		t.Fatal(err)
	}
	if es, _ := os.ReadDir(dir); len(es) != 1 {
		t.Errorf("temp files left: %v", es)
	}
}
