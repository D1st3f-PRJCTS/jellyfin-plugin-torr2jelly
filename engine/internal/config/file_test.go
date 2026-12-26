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

func TestReadWriteLayer(t *testing.T) {
	dir := t.TempDir()
	p := filepath.Join(dir, "config.json")
	// a missing file is an empty layer
	layer, f, err := ReadLayer(p)
	if err != nil || len(layer) != 0 || f == nil {
		t.Fatalf("missing: %v %v %v", layer, f, err)
	}
	// only the explicit fields go to the file, plus api_version
	if err := WriteLayer(p, map[string]any{"log": map[string]any{"level": "debug"}}); err != nil {
		t.Fatal(err)
	}
	buf, _ := os.ReadFile(p)
	var got map[string]any
	if err := json.Unmarshal(buf, &got); err != nil {
		t.Fatal(err)
	}
	if len(got) != 2 || got["api_version"] != float64(1) || got["log"].(map[string]any)["level"] != "debug" {
		t.Errorf("written: %s", buf)
	}
	if st, _ := os.Stat(p); st.Mode().Perm() != 0o600 {
		t.Errorf("mode %v", st.Mode().Perm())
	}
	layer, f, err = ReadLayer(p)
	if err != nil || layer["log"] == nil || f.Log == nil || *f.Log.Level != "debug" {
		t.Fatalf("read back: %v %+v %v", layer, f, err)
	}
	// the layer is not mutated and an explicit api_version is kept
	in := map[string]any{"api_version": 1}
	WriteLayer(p, in)
	if len(in) != 1 {
		t.Error("WriteLayer changed its argument")
	}
	// broken files
	for name, body := range map[string]string{"array": `[1]`, "null": `null`, "unknown": `{"nope":1}`, "newer": `{"api_version":9}`, "junk": `{`} {
		os.WriteFile(p, []byte(body), 0o600)
		if _, _, err := ReadLayer(p); err == nil {
			t.Errorf("%s: no error", name)
		} else if !strings.Contains(err.Error(), "config.json") && name != "null" && name != "array" {
			t.Logf("%s: %v", name, err)
		}
	}
}

func TestPrivateTrackerHostsAndSeedingFields(t *testing.T) {
	c := load(t)
	f, err := DecodeFile([]byte(`{"network":{"private_tracker_hosts":[" Tracker.Invalid ","","B.invalid"]},
		"seeding":{"enabled":false,"max_incomplete":3,"min_share":0.5,"min_bytes":1000,"rules":[]},"stream":{"max_concurrent":2}}`))
	if err != nil {
		t.Fatal(err)
	}
	c.Apply(f)
	if !reflect.DeepEqual(c.PrivateTrackerHosts, []string{"tracker.invalid", "b.invalid"}) {
		t.Errorf("hosts %q", c.PrivateTrackerHosts)
	}
	if c.SeedEnabled || c.SeedMaxIncomplete != 3 || c.SeedMinShare != 0.5 || c.SeedMinBytes != 1000 || c.MaxStreams != 2 {
		t.Errorf("%+v", c)
	}
	// "rules": [] removes the default utp.to rule; a file without "rules" keeps it
	if len(c.SeedRules) != 0 {
		t.Errorf("rules %v", c.SeedRules)
	}
	d := load(t)
	if len(d.SeedRules) != 1 || d.SeedRules[0].TrackerHost != "utp.to" {
		t.Fatalf("default rules %v", d.SeedRules)
	}
	g, _ := DecodeFile([]byte(`{"seeding":{"ratio":2}}`))
	d.Apply(g)
	if len(d.SeedRules) != 1 {
		t.Errorf("rules lost without being mentioned: %v", d.SeedRules)
	}
	// round trip through ToFile keeps hosts, and Clone does not share the slice
	h := c.Clone()
	h.PrivateTrackerHosts[0] = "changed"
	if c.PrivateTrackerHosts[0] != "tracker.invalid" {
		t.Error("Clone shares PrivateTrackerHosts")
	}
	if rt := c.ToFile(); !reflect.DeepEqual(rt.Network.PrivateTrackerHosts, c.PrivateTrackerHosts) {
		t.Errorf("ToFile hosts %v", rt.Network.PrivateTrackerHosts)
	}
}

func TestPrivateTrackerHostsEnv(t *testing.T) {
	t.Setenv("T2J_PRIVATE_TRACKER_HOSTS", "A.invalid, b.invalid;c.invalid")
	t.Setenv("T2J_MAX_STREAMS", "3")
	t.Setenv("T2J_SEED_ENABLED", "false")
	t.Setenv("T2J_SEED_MAX_INCOMPLETE", "4")
	c := load(t)
	if !reflect.DeepEqual(c.PrivateTrackerHosts, []string{"a.invalid", "b.invalid", "c.invalid"}) || c.MaxStreams != 3 || c.SeedEnabled || c.SeedMaxIncomplete != 4 {
		t.Errorf("%+v", c)
	}
	t.Setenv("T2J_MAX_STREAMS", "-1")
	c2, err := Load()
	if err == nil {
		err = c2.Validate()
	}
	if err == nil {
		t.Error("negative max streams accepted")
	}
}
