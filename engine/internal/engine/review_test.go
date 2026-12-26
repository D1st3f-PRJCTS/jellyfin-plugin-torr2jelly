package engine

import (
	"bytes"
	"context"
	"crypto/rand"
	"crypto/sha1"
	"io"
	"log/slog"
	"reflect"
	"strings"
	"sync"
	"testing"
	"time"

	"github.com/anacrolix/torrent/bencode"
	"github.com/anacrolix/torrent/metainfo"

	"t2j-stream/internal/config"
	"t2j-stream/internal/netswitch"
	"t2j-stream/internal/store"
)

type syncBuf struct {
	mu sync.Mutex
	b  bytes.Buffer
}

func (s *syncBuf) Write(p []byte) (int, error) { s.mu.Lock(); defer s.mu.Unlock(); return s.b.Write(p) }
func (s *syncBuf) String() string              { s.mu.Lock(); defer s.mu.Unlock(); return s.b.String() }

func testCfg(t *testing.T, dir string) *config.Config {
	t.Helper()
	cfg, err := config.Load()
	if err != nil {
		t.Fatal(err)
	}
	cfg.DataDir, cfg.CacheDir = dir, t.TempDir()
	cfg.CacheBudget, cfg.MinFreeBytes, cfg.MinFreePercent = 1<<30, 0, 0
	cfg.EnableDHT, cfg.EnableUTP, cfg.SeedResume = false, false, false
	cfg.UploadLimit, cfg.DownloadLimit = 0, 0
	cfg.UploadLimitLocked, cfg.DownloadLimitLocked = false, false
	return cfg
}

func newEngineOn(t *testing.T, st *store.Store, cfg *config.Config, logs io.Writer) *Engine {
	t.Helper()
	e, err := New(cfg, slog.New(slog.NewTextHandler(logs, &slog.HandlerOptions{Level: slog.LevelDebug})), st)
	if err != nil {
		t.Fatal(err)
	}
	return e
}

// synth is a synthetic torrent: real data and a matching info dictionary.
type synth struct {
	hash   metainfo.Hash
	info   []byte
	pieces [][]byte
	pl     int
	size   int64
}

func mkSynth(t *testing.T, name string, pieces, pl int, private bool) synth {
	t.Helper()
	data := make([]byte, pieces*pl)
	rand.Read(data)
	var hashes []byte
	var ps [][]byte
	for i := 0; i < pieces; i++ {
		p := data[i*pl : (i+1)*pl]
		h := sha1.Sum(p)
		hashes = append(hashes, h[:]...)
		ps = append(ps, p)
	}
	info := metainfo.Info{Name: name, PieceLength: int64(pl), Pieces: hashes, Length: int64(len(data))}
	if private {
		info.Private = &private
	}
	ib, err := bencode.Marshal(info)
	if err != nil {
		t.Fatal(err)
	}
	return synth{metainfo.HashBytes(ib), ib, ps, pl, int64(len(data))}
}

func (s synth) rec(trackers [][]string, private bool) *store.Record {
	return &store.Record{Hash: s.hash.HexString(), Title: "t", Size: s.size, Trackers: trackers, Private: private}
}

func TestMigrationDropsRetrackersOnce(t *testing.T) {
	dir := t.TempDir()
	st, err := store.Open(dir)
	if err != nil {
		t.Fatal(err)
	}
	defer st.Close()
	own := "http://private.invalid/announce"
	multi := [][]string{{own, "http://retracker.local/announce"}, {"http://second-tier.invalid/announce"}}
	a, b, c := mkSynth(t, "A.mkv", 1, 16384, true), mkSynth(t, "B.mkv", 1, 16384, true), mkSynth(t, "C.mkv", 1, 16384, false)
	ra, rb, rc := a.rec(multi, true), b.rec(multi, true), c.rec(multi, false)
	ra.Source = "torrserver"
	rb.Source = "upload" // other source: untouched
	rc.Source = "torrserver"
	for _, x := range []struct {
		r *store.Record
		s synth
	}{{ra, a}, {rb, b}, {rc, c}} {
		if err := st.Put(x.r, x.s.info); err != nil {
			t.Fatal(err)
		}
	}
	if st.Meta(migrationPrivateTrackers) != nil {
		t.Fatal("migration flag set before the first start")
	}
	cfg := testCfg(t, dir)
	e := newEngineOn(t, st, cfg, io.Discard)
	e.Close()
	if got := st.Get(ra.Hash).Trackers; !reflect.DeepEqual(got, [][]string{{own}}) {
		t.Errorf("private torrserver record: %v", got)
	}
	if got := st.Get(rb.Hash).Trackers; !reflect.DeepEqual(got, multi) {
		t.Errorf("other source record changed: %v", got)
	}
	if got := st.Get(rc.Hash).Trackers; !reflect.DeepEqual(got, multi) {
		t.Errorf("public torrserver record changed: %v", got)
	}
	if string(st.Meta(migrationPrivateTrackers)) == "" {
		t.Error("migration flag not set")
	}
	// A restart does not run it again.
	if _, err := st.Update(ra.Hash, func(r *store.Record) { r.Trackers = multi }); err != nil {
		t.Fatal(err)
	}
	cfg2 := testCfg(t, dir)
	e = newEngineOn(t, st, cfg2, io.Discard)
	e.Close()
	if got := st.Get(ra.Hash).Trackers; !reflect.DeepEqual(got, multi) {
		t.Errorf("migration ran twice: %v", got)
	}
}

func TestClientTrackers(t *testing.T) {
	e := testEngine(t, func(c *config.Config) { c.PrivateTrackerHosts = []string{"private.invalid"} })
	tiers := [][]string{
		{"http://tracker.private.invalid/announce", "http://evil.invalid/announce", "wss://tracker.invalid"},
		{"udp://localhost:6969/announce", "udp://127.0.0.1:7000/announce"},
	}
	// Info unknown, a magnet or a bare hash, with a tracker on private_tracker_hosts among the
	// link's: likely private, so no tracker at all until the info is in.
	trs, _ := e.clientTrackers(&store.Record{Hash: "x", Trackers: tiers}, false, true)
	if len(trs) != 0 {
		t.Errorf("magnet with a private host, without info: %q", trs)
	}
	// ... and with none of the link's trackers on the list: all of them, wss never.
	trs, _ = e.clientTrackers(&store.Record{Hash: "x", Trackers: tiers[1:]}, false, true)
	if !reflect.DeepEqual(trs, [][]string{{"udp://127.0.0.1:6969/announce", "udp://127.0.0.1:7000/announce"}}) {
		t.Errorf("magnet without a private host, without info: %q", trs)
	}
	// Info unknown, imported from TorrServer (likely private): only the listed hosts.
	trs, _ = e.clientTrackers(&store.Record{Hash: "x", Source: "torrserver", Trackers: tiers}, false, true)
	if want := [][]string{{"http://tracker.private.invalid/announce"}}; !reflect.DeepEqual(trs, want) {
		t.Errorf("torrserver record without info: %q", trs)
	}
	// ... and none when no list is set
	e2 := testEngine(t, nil)
	if trs, _ = e2.clientTrackers(&store.Record{Hash: "x", Source: "torrserver", Trackers: tiers}, false, true); len(trs) != 0 {
		t.Errorf("torrserver record without info and without a list: %q", trs)
	}
	// ... while a magnet keeps all of them without a list
	if trs, _ = e2.clientTrackers(&store.Record{Hash: "x", Trackers: tiers}, false, true); len(trs) != 2 || len(trs[0]) != 2 {
		t.Errorf("magnet, no list: %q", trs)
	}
	// private + list, info known: only the listed hosts (suffix match)
	trs, _ = e.clientTrackers(&store.Record{Hash: "x", Private: true, Trackers: tiers}, true, true)
	if want := [][]string{{"http://tracker.private.invalid/announce"}}; !reflect.DeepEqual(trs, want) {
		t.Errorf("private: %q want %q", trs, want)
	}
	// public: everything, wss dropped, UDP names resolved to IP literals
	trs, pending := e.clientTrackers(&store.Record{Hash: "x", Trackers: tiers}, true, true)
	if len(trs) != 2 || len(trs[0]) != 2 || trs[0][1] != "http://evil.invalid/announce" {
		t.Fatalf("public: %q", trs)
	}
	if want := []string{"udp://127.0.0.1:6969/announce", "udp://127.0.0.1:7000/announce"}; !reflect.DeepEqual(trs[1], want) || pending != 0 {
		t.Errorf("udp trackers %q pending %d", trs[1], pending)
	}
	// resolve=false: names not in the resolver cache are left out and counted, no lookup;
	// literals stay (a fresh engine: the calls above put localhost in the cache of e)
	e3 := testEngine(t, nil)
	trs, pending = e3.clientTrackers(&store.Record{Hash: "x", Trackers: tiers}, true, false)
	if pending != 1 || len(trs) != 2 || !reflect.DeepEqual(trs[1], []string{"udp://127.0.0.1:7000/announce"}) {
		t.Errorf("without resolving: %q pending %d", trs, pending)
	}
	// without an allow list a private torrent keeps its trackers
	trs, _ = e2.clientTrackers(&store.Record{Hash: "x", Private: true, Trackers: tiers[:1]}, true, true)
	if len(trs) != 1 || len(trs[0]) != 2 {
		t.Errorf("no allow list: %q", trs)
	}
}

func annList(a *Active) [][]string { return [][]string(a.t.Metainfo().AnnounceList) }

// What the client really holds after load.
func TestLoadGivesTrackersToClient(t *testing.T) {
	dir := t.TempDir()
	st, _ := store.Open(dir)
	defer st.Close()
	logs := &syncBuf{}
	cfg := testCfg(t, dir)
	cfg.PrivateTrackerHosts = []string{"private.invalid"}
	e := newEngineOn(t, st, cfg, logs)
	defer e.Close()

	trs := [][]string{{"http://tracker.private.invalid/announce", "http://foreign.invalid/announce"}}
	priv, pub := mkSynth(t, "P.mkv", 1, 16384, true), mkSynth(t, "Q.mkv", 1, 16384, false)
	mag, ts := mkSynth(t, "M.mkv", 1, 16384, false), mkSynth(t, "T.mkv", 1, 16384, false)
	st.Put(priv.rec(trs, true), priv.info)
	st.Put(pub.rec(trs, false), pub.info)
	st.Put(mag.rec(trs, false), nil) // no info: a magnet
	tsRec := ts.rec(trs, false)
	tsRec.Source = "torrserver"
	st.Put(tsRec, nil) // no info, from TorrServer

	load := func(s synth) [][]string {
		a, err := e.load(s.hash, "test")
		if err != nil {
			t.Fatal(err)
		}
		return annList(a)
	}
	if got := load(priv); !reflect.DeepEqual(got, [][]string{{"http://tracker.private.invalid/announce"}}) {
		t.Errorf("private announce list %q", got)
	}
	if !strings.Contains(logs.String(), "not in private_tracker_hosts") {
		t.Error("no log about the skipped tracker")
	}
	if got := load(pub); len(got) != 1 || len(got[0]) != 2 {
		t.Errorf("public announce list %q", got)
	}
	// a magnet whose link has a tracker on the private hosts announces nowhere before its info
	if got := load(mag); len(got) != 0 {
		t.Errorf("magnet announce list %q", got)
	}
	// a TorrServer record without info: only the private hosts' trackers
	if got := load(ts); !reflect.DeepEqual(got, [][]string{{"http://tracker.private.invalid/announce"}}) {
		t.Errorf("torrserver record announce list %q", got)
	}
}

// load gives HTTP trackers and UDP literals at once, UDP names are resolved in the background.
func TestUnresolvedTrackerCounted(t *testing.T) {
	dir := t.TempDir()
	st, _ := store.Open(dir)
	defer st.Close()
	e := newEngineOn(t, st, testCfg(t, dir), io.Discard)
	defer e.Close()
	s := mkSynth(t, "U.mkv", 1, 16384, false)
	st.Put(s.rec([][]string{{"udp://no-such-host.invalid:6969/announce", "udp://localhost:7000/announce", "udp://127.0.0.1:7001/announce"}}, false), s.info)
	a, err := e.load(s.hash, "test")
	if err != nil {
		t.Fatal(err)
	}
	waitUntil(t, "resolved tracker", func() bool {
		got := annList(a)
		return len(got) == 1 && len(got[0]) == 2
	})
	got := annList(a)
	if !reflect.DeepEqual(got, [][]string{{"udp://127.0.0.1:7000/announce", "udp://127.0.0.1:7001/announce"}}) &&
		!reflect.DeepEqual(got, [][]string{{"udp://127.0.0.1:7001/announce", "udp://127.0.0.1:7000/announce"}}) {
		t.Errorf("announce list %q", got)
	}
	waitUntil(t, "unresolved counted", func() bool {
		e.mu.Lock()
		defer e.mu.Unlock()
		return a.unresolved == 1
	})
}

func waitUntil(t *testing.T, what string, cond func() bool) {
	t.Helper()
	dl := time.Now().Add(20 * time.Second)
	for !cond() {
		if time.Now().After(dl) {
			t.Fatalf("timeout waiting for %s", what)
		}
		time.Sleep(20 * time.Millisecond)
	}
}

// ---- seeding policy ----

func TestSeedPolicy(t *testing.T) {
	utp := &store.Record{Trackers: [][]string{{"https://tracker.utp.to/announce?k=1"}}}
	other := &store.Record{Trackers: [][]string{{"https://tracker.example.invalid/announce"}}}
	e := testEngine(t, func(c *config.Config) { c.SeedEnabled, c.SeedRatio, c.SeedTime = true, 2, 48*time.Hour })
	if r, d := e.seedPolicy(utp); r != 0 || d != 168*time.Hour {
		t.Errorf("utp.to rule: ratio %v time %v", r, d)
	}
	if r, d := e.seedPolicy(other); r != 2 || d != 48*time.Hour {
		t.Errorf("defaults: ratio %v time %v", r, d)
	}
	if r, d := e.seedPolicy(nil); r != 2 || d != 48*time.Hour {
		t.Errorf("nil record: %v %v", r, d)
	}
	// "notutp.to" is not a subdomain of utp.to
	if r, _ := e.seedPolicy(&store.Record{Trackers: [][]string{{"http://notutp.to/a"}}}); r != 2 {
		t.Errorf("suffix without dot matched: %v", r)
	}
	// a rule with hours 0 turns seeding off for that host
	zero := testEngine(t, func(c *config.Config) {
		c.SeedEnabled, c.SeedRules = true, []config.SeedRule{{TrackerHost: "utp.to", Hours: 0}}
	})
	if _, d := zero.seedPolicy(utp); d != 0 {
		t.Errorf("hours 0 rule: time %v", d)
	}
	off := testEngine(t, func(c *config.Config) { c.SeedEnabled = false })
	if _, d := off.seedPolicy(utp); d != 0 {
		t.Errorf("seeding disabled yet time %v", d)
	}
	none := testEngine(t, func(c *config.Config) { c.SeedEnabled, c.SeedRules = true, nil })
	if r, d := none.seedPolicy(utp); d != none.cfg.SeedTime || r != none.cfg.SeedRatio {
		t.Errorf("rules removed: %v %v", r, d)
	}
}

// loadSynth stores the torrent and loads it; written pieces go to the cache like downloaded ones.
func loadSynth(t *testing.T, e *Engine, s synth, trackers [][]string, write ...int) *Active {
	t.Helper()
	if err := e.store.Put(s.rec(trackers, false), s.info); err != nil {
		t.Fatal(err)
	}
	a, err := e.load(s.hash, "test")
	if err != nil {
		t.Fatal(err)
	}
	for _, i := range write {
		p := a.t.Piece(i).Storage()
		if _, err := p.WriteAt(s.pieces[i], 0); err != nil {
			t.Fatal(err)
		}
		if err := p.MarkComplete(); err != nil {
			t.Fatal(err)
		}
	}
	return a
}

func seedUntil(e *Engine, s synth) int64 { return e.store.Get(s.hash.HexString()).SeedUntil }

// A stream that read less than min(min_share*size, min_bytes) is a probe: no seeding is owed.
func TestSeedOnlyAfterRealViewing(t *testing.T) {
	e := testEngine(t, func(c *config.Config) {
		c.SeedEnabled, c.SeedRatio, c.SeedTime = true, 1, time.Hour
		c.SeedMinShare, c.SeedMinBytes = 0.5, 1<<30
	})
	s := mkSynth(t, "V.mkv", 4, 16384, false) // 64 KiB: threshold = half
	a := loadSynth(t, e, s, nil)
	e.updateRecord(s.hash.HexString(), func(r *store.Record) { r.Downloaded = s.size })

	view := func(read int64) {
		e.readerOpened(a)
		a.streamed.Store(read)
		e.readerClosed(a)
	}
	view(s.size/2 - 1)
	if u := seedUntil(e, s); u != 0 {
		t.Errorf("probe set SeedUntil %d", u)
	}
	view(s.size / 2)
	u := seedUntil(e, s)
	if want := time.Now().Add(time.Hour).Unix(); u < want-5 || u > want+5 {
		t.Errorf("SeedUntil %d, want about %d", u, want)
	}

	// min_bytes smaller than the share wins
	e2 := testEngine(t, func(c *config.Config) {
		c.SeedEnabled, c.SeedRatio, c.SeedTime = true, 1, time.Hour
		c.SeedMinShare, c.SeedMinBytes = 1, 1000
	})
	s2 := mkSynth(t, "W.mkv", 4, 16384, false)
	a2 := loadSynth(t, e2, s2, nil)
	e2.updateRecord(s2.hash.HexString(), func(r *store.Record) { r.Downloaded = s2.size })
	e2.readerOpened(a2)
	a2.streamed.Store(1000)
	e2.readerClosed(a2)
	if seedUntil(e2, s2) == 0 {
		t.Error("min_bytes threshold not honoured")
	}

	// seeding disabled: never
	e3 := testEngine(t, func(c *config.Config) { c.SeedEnabled = false; c.SeedMinBytes = 1 })
	s3 := mkSynth(t, "X.mkv", 4, 16384, false)
	a3 := loadSynth(t, e3, s3, nil)
	e3.updateRecord(s3.hash.HexString(), func(r *store.Record) { r.Downloaded = s3.size })
	e3.readerOpened(a3)
	a3.streamed.Store(s3.size)
	e3.readerClosed(a3)
	if seedUntil(e3, s3) != 0 {
		t.Error("seeding disabled yet SeedUntil set")
	}
}

// A global ratio of 0 seeds for the time only, however much was uploaded.
func TestSeedRatioZeroIsTimeOnly(t *testing.T) {
	for _, tc := range []struct {
		ratio float64
		up    int64
		owed  bool
	}{{0, 1 << 40, true}, {1, 1 << 40, false}, {1, 0, true}} {
		e := testEngine(t, func(c *config.Config) { c.SeedEnabled, c.SeedRatio, c.SeedTime = true, tc.ratio, time.Hour })
		s := mkSynth(t, "R.mkv", 2, 16384, false)
		a := loadSynth(t, e, s, nil, 0, 1)
		e.updateRecord(s.hash.HexString(), func(r *store.Record) {
			r.Downloaded, r.Uploaded, r.SeedUntil = s.size, tc.up, time.Now().Add(time.Hour).Unix()
		})
		if got := e.seedOwed(a, e.meta(s.hash.HexString()), time.Now()); got != tc.owed {
			t.Errorf("ratio %v uploaded %d: owed=%v want %v", tc.ratio, tc.up, got, tc.owed)
		}
	}
}

// More incomplete seeders than seeding.max_incomplete: the extras are dropped.
func TestSeedMaxIncompleteDropsExtras(t *testing.T) {
	logs := &syncBuf{}
	dir := t.TempDir()
	st, _ := store.Open(dir)
	defer st.Close()
	cfg := testCfg(t, dir)
	cfg.SeedEnabled, cfg.SeedRatio, cfg.SeedTime, cfg.SeedMaxIncomplete, cfg.SeedMaxActive = true, 0, time.Hour, 1, 0
	e := newEngineOn(t, st, cfg, logs)
	defer e.Close()
	e.linger = 0

	var all []synth
	for i := 0; i < 3; i++ {
		s := mkSynth(t, "I"+string(rune('a'+i))+".mkv", 2, 16384, false)
		a := loadSynth(t, e, s, nil, 0) // one piece of two: incomplete
		if a.t.BytesMissing() == 0 {
			t.Fatal("torrent complete")
		}
		until := time.Now().Add(time.Hour + time.Duration(i)*time.Minute).Unix()
		e.updateRecord(s.hash.HexString(), func(r *store.Record) { r.Downloaded, r.SeedUntil = 1, until })
		all = append(all, s)
	}
	e.reap()
	e.mu.Lock()
	left := len(e.active)
	_, lastKept := e.active[all[2].hash]
	e.mu.Unlock()
	if left != 1 || !lastKept {
		t.Errorf("%d torrents left loaded (last kept=%v); want only the one whose deadline is farthest", left, lastKept)
	}
	if n := strings.Count(logs.String(), "reason=seed-limit-incomplete"); n != 2 {
		t.Errorf("torrent unloaded with seed-limit-incomplete %d times\n%s", n, logs.String())
	}
}

// A torrent owed seeding by a tracker rule (utp.to: seed 168 h whatever the ratio) is not counted
// among the incomplete seeders: stopping it early is what the rule exists to prevent.
func TestRuledSeedersExemptFromIncompleteLimit(t *testing.T) {
	dir := t.TempDir()
	st, _ := store.Open(dir)
	defer st.Close()
	logs := &syncBuf{}
	cfg := testCfg(t, dir)
	cfg.SeedEnabled, cfg.SeedRatio, cfg.SeedTime, cfg.SeedMaxIncomplete, cfg.SeedMaxActive = true, 0, time.Hour, 1, 0
	e := newEngineOn(t, st, cfg, logs)
	defer e.Close()
	e.linger = 0
	ruled := [][]string{{"https://tracker.utp.to/announce"}}
	var ss []synth
	for i := 0; i < 3; i++ {
		s := mkSynth(t, "Rule"+string(rune('a'+i))+".mkv", 2, 16384, false)
		loadSynth(t, e, s, ruled, 0) // incomplete
		until := time.Now().Add(time.Hour).Unix()
		e.updateRecord(s.hash.HexString(), func(r *store.Record) { r.Downloaded, r.SeedUntil = 1, until })
		ss = append(ss, s)
	}
	e.reap()
	e.mu.Lock()
	left := len(e.active)
	e.mu.Unlock()
	if left != 3 || strings.Contains(logs.String(), "seed-limit-incomplete") {
		t.Errorf("%d loaded; ruled torrents were dropped by the incomplete limit:\n%s", left, logs.String())
	}
	_ = ss
}

// A magnet whose link names a private host announces nowhere until the info shows the torrent
// is private; then retrack gives it only the allowed hosts.
func TestRetrackWhenInfoArrivesPrivate(t *testing.T) {
	dir := t.TempDir()
	st, _ := store.Open(dir)
	defer st.Close()
	cfg := testCfg(t, dir)
	cfg.PrivateTrackerHosts = []string{"private.invalid"}
	e := newEngineOn(t, st, cfg, io.Discard)
	defer e.Close()
	s := mkSynth(t, "Late.mkv", 1, 16384, true)
	trs := [][]string{{"http://tracker.private.invalid/announce", "http://foreign.invalid/announce"}}
	if err := st.Put(s.rec(trs, false), nil); err != nil { // a magnet: private is not known yet
		t.Fatal(err)
	}
	a, err := e.load(s.hash, "test")
	if err != nil {
		t.Fatal(err)
	}
	// a private host among the link's trackers: nowhere before the info
	if got := annList(a); len(got) != 0 {
		t.Fatalf("before the info: %q", got)
	}
	if err := a.t.SetInfoBytes(s.info); err != nil {
		t.Fatal(err)
	}
	waitUntil(t, "retrack after the info", func() bool {
		return reflect.DeepEqual(annList(a), [][]string{{"http://tracker.private.invalid/announce"}})
	})
	if r := st.Get(s.hash.HexString()); r == nil || !r.Private || !r.HasInfo {
		t.Errorf("record after the info: %+v", r)
	}
}

// Torrents owed seeding by a tracker rule (hours > 0) are never stopped by the limits; they take
// slots, so the ordinary ones over seeding.max_active go, and a warning says the limit is exceeded.
func TestRuledSeedersExemptFromMaxActive(t *testing.T) {
	dir := t.TempDir()
	st, _ := store.Open(dir)
	defer st.Close()
	logs := &syncBuf{}
	cfg := testCfg(t, dir)
	cfg.SeedEnabled, cfg.SeedRatio, cfg.SeedTime, cfg.SeedMaxActive, cfg.SeedMaxIncomplete = true, 0, time.Hour, 1, 0
	cfg.SeedRules = []config.SeedRule{{TrackerHost: "hr.example", Ratio: 0, Hours: 168}}
	e := newEngineOn(t, st, cfg, logs)
	defer e.Close()
	e.linger = 0
	ruled := [][]string{{"https://tracker.hr.example/announce"}}
	plain := [][]string{{"https://tracker.plain.example/announce"}}
	seed := func(name string, trackers [][]string, until time.Time) synth {
		s := mkSynth(t, name, 2, 16384, false)
		loadSynth(t, e, s, trackers, 0, 1)
		e.updateRecord(s.hash.HexString(), func(r *store.Record) { r.Downloaded, r.SeedUntil = 1, until.Unix() })
		return s
	}
	var ruledSeeds []synth
	for i := 0; i < 3; i++ {
		ruledSeeds = append(ruledSeeds, seed("Hr"+string(rune('a'+i))+".mkv", ruled, time.Now().Add(100*time.Hour)))
	}
	ordinary := seed("Plain.mkv", plain, time.Now().Add(time.Hour)) // nearest deadline: stops first
	e.reap()
	e.mu.Lock()
	defer e.mu.Unlock()
	for _, s := range ruledSeeds {
		if e.active[s.hash] == nil {
			t.Errorf("rule-owed torrent %s was stopped", s.hash.HexString()[:8])
		}
	}
	if e.active[ordinary.hash] != nil {
		t.Error("the ordinary seeder over max_active stayed")
	}
	if !strings.Contains(logs.String(), "reason=seed-limit") {
		t.Errorf("no seed-limit unload:\n%s", logs.String())
	}
	if !strings.Contains(logs.String(), "more torrents owed seeding by tracker rules than seeding.max_active") {
		t.Errorf("no warning about rule-owed seeders over the limit:\n%s", logs.String())
	}
}

// Names resolved on one network are not used on another.
func TestDNSCacheResetByNetworkMove(t *testing.T) {
	e := testEngine(t, nil)
	const tr = "udp://localhost:6969/announce"
	if _, ok := e.cachedUDP(tr); ok {
		t.Fatal("cached before any lookup")
	}
	e.resolveNames(context.Background(), []string{tr})
	if got, ok := e.cachedUDP(tr); !ok || got != "udp://127.0.0.1:6969/announce" {
		t.Fatalf("after the lookup: %q %v", got, ok)
	}
	epoch := e.netEpoch.Load()
	if err := e.moveSockets(netswitch.Down{}, 0); err != nil {
		t.Fatal(err)
	}
	if e.netEpoch.Load() == epoch {
		t.Error("epoch did not change with the network")
	}
	if _, ok := e.cachedUDP(tr); ok {
		t.Error("name resolved on the old network is still used")
	}
	if err := e.moveSockets(netswitch.Host{}, 0); err != nil {
		t.Fatal(err)
	}
	if _, ok := e.cachedUDP(tr); ok {
		t.Error("cache came back with the old network")
	}
	e.resolveNames(context.Background(), []string{tr})
	if got, ok := e.cachedUDP(tr); !ok || got != "udp://127.0.0.1:6969/announce" {
		t.Errorf("after the second lookup: %q %v", got, ok)
	}
}
