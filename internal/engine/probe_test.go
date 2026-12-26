package engine

import (
	"encoding/binary"
	"encoding/json"
	"errors"
	"net"
	"net/http"
	"net/http/httptest"
	"net/url"
	"strconv"
	"strings"
	"sync"
	"sync/atomic"
	"testing"
	"time"
	"unicode/utf8"

	"github.com/anacrolix/torrent/bencode"

	"t2j-stream/internal/compat"
	"t2j-stream/internal/config"
	"t2j-stream/internal/netswitch"
	"t2j-stream/internal/store"
)

// ---- fake trackers (synthetic, on loopback) ----

type trackerReq struct {
	path, host, ua string
	q              url.Values
}

// fakeHTTPTracker answers by path prefix: /ok/ accepts (5 seeders, 3 leechers), /refuse/ gives a
// failure reason, /http500/ an HTTP error, /flip/ accepts or refuses as flipRefuse says, /block/
// never answers "started", /slow/ answers it late, /echo/ and /echo500/ quote the request back.
// hook, when set, runs before the answer.
type fakeHTTPTracker struct {
	srv        *httptest.Server
	mu         sync.Mutex
	reqs       []trackerReq
	hook       func(r trackerReq)
	flipRefuse atomic.Bool
}

const refuseReason = "Torrent not registered with this tracker."

func newFakeHTTPTracker(t *testing.T) *fakeHTTPTracker {
	ft := &fakeHTTPTracker{}
	ft.srv = httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		tr := trackerReq{path: r.URL.Path, host: r.Host, ua: r.UserAgent(), q: r.URL.Query()}
		ft.mu.Lock()
		ft.reqs = append(ft.reqs, tr)
		hook := ft.hook
		ft.mu.Unlock()
		if hook != nil {
			hook(tr)
		}
		ok := func(seeders int) {
			b, _ := bencode.Marshal(map[string]any{"complete": seeders, "incomplete": 3, "interval": 1800, "peers": ""})
			w.Write(b)
		}
		refuse := func() {
			b, _ := bencode.Marshal(map[string]any{"failure reason": refuseReason})
			w.Write(b)
		}
		switch p := r.URL.Path; {
		case strings.HasPrefix(p, "/ok/"):
			ok(5)
		case strings.HasPrefix(p, "/refuse/"):
			refuse()
		case strings.HasPrefix(p, "/http500/"):
			http.Error(w, "tracker overloaded", http.StatusInternalServerError)
		case strings.HasPrefix(p, "/flip/"):
			if ft.flipRefuse.Load() {
				refuse()
			} else {
				ok(7)
			}
		case strings.HasPrefix(p, "/block/"):
			// "started" never answered; "stopped" accepted.
			if tr.q.Get("event") == "started" {
				<-r.Context().Done()
				return
			}
			ok(5)
		case strings.HasPrefix(p, "/slow/"):
			// "started" answered too late for the announce timeout; "stopped" accepted.
			if tr.q.Get("event") == "started" {
				select {
				case <-r.Context().Done():
				case <-time.After(3 * time.Second):
				}
				return
			}
			ok(5)
		case strings.HasPrefix(p, "/echo/"):
			// Quotes the request back, passkey and all, at length.
			b, _ := bencode.Marshal(map[string]any{"failure reason": "Invalid passkey " + tr.q.Get("passkey") +
				" for http://" + r.Host + r.URL.RequestURI() + " " + strings.Repeat("x", 400)})
			w.Write(b)
		case strings.HasPrefix(p, "/echo500/"):
			http.Error(w, "bad request "+r.URL.RequestURI(), http.StatusInternalServerError)
		default:
			http.NotFound(w, r)
		}
	}))
	t.Cleanup(ft.srv.Close)
	return ft
}

func (ft *fakeHTTPTracker) url(path string) string { return ft.srv.URL + path }

// localhostURL is the same tracker under the name "localhost" (another host for the engine).
func (ft *fakeHTTPTracker) localhostURL(path string) string {
	return strings.Replace(ft.srv.URL, "127.0.0.1", "localhost", 1) + path
}

func (ft *fakeHTTPTracker) requests(prefix string) []trackerReq {
	ft.mu.Lock()
	defer ft.mu.Unlock()
	var out []trackerReq
	for _, r := range ft.reqs {
		if strings.HasPrefix(r.path, prefix) {
			out = append(out, r)
		}
	}
	return out
}

func (ft *fakeHTTPTracker) count() int {
	ft.mu.Lock()
	defer ft.mu.Unlock()
	return len(ft.reqs)
}

func events(rs []trackerReq) []string {
	var out []string
	for _, r := range rs {
		out = append(out, r.q.Get("event"))
	}
	return out
}

// probeEngine is an engine on its own store, with fast host spacing for the test.
func probeEngine(t *testing.T, mod func(*config.Config)) (*Engine, *store.Store, *syncBuf) {
	t.Helper()
	old := probeHostGap
	probeHostGap = 5 * time.Millisecond
	t.Cleanup(func() { probeHostGap = old })
	dir := t.TempDir()
	st, err := store.Open(dir)
	if err != nil {
		t.Fatal(err)
	}
	cfg := testCfg(t, dir)
	cfg.NetworkMode = "direct"
	if mod != nil {
		mod(cfg)
	}
	logs := &syncBuf{}
	e := newEngineOn(t, st, cfg, logs)
	t.Cleanup(func() { e.Close(); st.Close() })
	return e, st, logs
}

// probeMetric reads t2j_tracker_probes_total{host,result} from the registry.
func probeMetric(t *testing.T, e *Engine, host, result string) float64 {
	t.Helper()
	mfs, err := e.M.Registry.Gather()
	if err != nil {
		t.Fatal(err)
	}
	for _, mf := range mfs {
		if mf.GetName() != "t2j_tracker_probes_total" {
			continue
		}
		for _, m := range mf.GetMetric() {
			l := map[string]string{}
			for _, lp := range m.GetLabel() {
				l[lp.GetName()] = lp.GetValue()
			}
			if l["host"] == host && l["result"] == result {
				return m.GetCounter().GetValue()
			}
		}
	}
	return 0
}

func putSynth(t *testing.T, st *store.Store, s synth, trackers [][]string, private bool) string {
	t.Helper()
	if err := st.Put(s.rec(trackers, private), s.info); err != nil {
		t.Fatal(err)
	}
	return s.hash.HexString()
}

// ---- HTTP trackers ----

func TestProbeAnnouncesStartedThenStopped(t *testing.T) {
	ft := newFakeHTTPTracker(t)
	e, st, logs := probeEngine(t, nil)
	s := mkSynth(t, "Probe.mkv", 4, 16384, false)
	// Two pieces on disk: left is what the cache lacks.
	loadSynth(t, e, s, nil, 0, 1)
	e.unloadHash(s.hash, "test")
	hash := s.hash.HexString()
	if _, err := st.Update(hash, func(r *store.Record) {
		r.Trackers = [][]string{
			{ft.url("/ok/announce?passkey=SECRETPASSKEY"), ft.url("/refuse/announce?passkey=SECRETPASSKEY")},
			{ft.url("/http500/announce?passkey=SECRETPASSKEY"), "wss://tracker.example/announce"},
		}
	}); err != nil {
		t.Fatal(err)
	}

	res, err := e.Probe(hash)
	if err != nil {
		t.Fatal(err)
	}
	if !res.Probed || res.Note != "" || res.RetryAfter != 0 || res.Hash != hash {
		t.Fatalf("result %+v", res)
	}
	if len(res.Trackers) != 3 {
		t.Fatalf("trackers %+v (wss is left out)", res.Trackers)
	}
	ok, refused, failed := res.Trackers[0], res.Trackers[1], res.Trackers[2]
	if !ok.OK || ok.Host != "127.0.0.1" || ok.Tier != 0 || ok.Seeders != 5 || ok.Leechers != 3 || ok.Fails != 0 ||
		ok.LastOK == 0 || ok.LastOK != ok.At || ok.Error != "" {
		t.Errorf("accepted tracker %+v", ok)
	}
	if refused.OK || refused.Error != refuseReason || refused.Fails != 1 || refused.Tier != 0 || refused.LastOK != 0 {
		t.Errorf("refusing tracker %+v (error is the failure reason, verbatim)", refused)
	}
	if failed.OK || !strings.Contains(failed.Error, "500") || failed.Fails != 1 || failed.Tier != 1 {
		t.Errorf("failing tracker %+v", failed)
	}

	// started, then stopped only where it was accepted
	if ev := events(ft.requests("/ok/")); strings.Join(ev, ",") != "started,stopped" {
		t.Errorf("accepting tracker got %v", ev)
	}
	if ev := events(ft.requests("/refuse/")); strings.Join(ev, ",") != "started" {
		t.Errorf("refusing tracker got %v (no stopped after an explicit refusal)", ev)
	}
	// No proper answer: the tracker may hold the peer, so stopped, and once more when that fails too.
	if ev := events(ft.requests("/http500/")); strings.Join(ev, ",") != "started,stopped,stopped" {
		t.Errorf("failing tracker got %v", ev)
	}
	r := ft.requests("/ok/")[0]
	pid := e.cl.PeerID()
	want := map[string]string{
		"uploaded":   "0",
		"downloaded": "0",
		"left":       strconv.FormatInt(s.size-2*16384, 10),
		"peer_id":    string(pid[:]),
		"key":        strconv.Itoa(int(int32(binary.BigEndian.Uint32(pid[16:20])))),
		"port":       strconv.Itoa(e.PeerPort()),
		"passkey":    "SECRETPASSKEY",
		"info_hash":  string(s.hash[:]),
	}
	for k, v := range want {
		if got := r.q.Get(k); got != v {
			t.Errorf("announce %s = %q, want %q", k, got, v)
		}
	}
	if r.ua != e.HTTPUserAgent() || r.ua == "" {
		t.Errorf("User-Agent %q, want %q", r.ua, e.HTTPUserAgent())
	}

	for result, n := range map[string]float64{"ok": 1, "failure": 1, "error": 1} {
		if got := probeMetric(t, e, "127.0.0.1", result); got != n {
			t.Errorf("t2j_tracker_probes_total{result=%q} = %v, want %v", result, got, n)
		}
	}

	// get and list carry the state; absent fields are the agreed names
	stt := e.Get(hash)
	if len(stt.Trackers) != 3 || stt.Trackers[0] != ok {
		t.Fatalf("get trackers %+v", stt.Trackers)
	}
	b, _ := json.Marshal(stt)
	for _, k := range []string{`"trackers":[`, `"lastOk":`, `"seeders":5`, `"fails":1`, `"tier":1`, `"error":"` + refuseReason + `"`} {
		if !strings.Contains(string(b), k) {
			t.Errorf("status JSON lacks %s: %s", k, b)
		}
	}
	var inList bool
	for _, x := range e.List() {
		if x.Hash == hash && len(x.Trackers) == 3 {
			inList = true
		}
	}
	if !inList {
		t.Error("list lacks the tracker state")
	}

	// Again at once: refused by the rate limit, nothing sent, the stored state answered.
	before := ft.count()
	res2, err := e.Probe(hash)
	if err != nil {
		t.Fatal(err)
	}
	if res2.Probed || res2.Note != ProbeTooSoon || res2.RetryAfter < 1 || res2.RetryAfter > 600 || len(res2.Trackers) != 3 {
		t.Errorf("second probe %+v", res2)
	}
	if ft.count() != before {
		t.Error("rate-limited probe reached a tracker")
	}

	if strings.Contains(logs.String(), "SECRETPASSKEY") || strings.Contains(string(b), "SECRETPASSKEY") {
		t.Error("passkey in the logs or the status")
	}
}

func TestProbeKeepsLastOKAndCountsFails(t *testing.T) {
	ft := newFakeHTTPTracker(t)
	e, st, _ := probeEngine(t, func(c *config.Config) { c.ProbeMinInterval = time.Nanosecond })
	hash := putSynth(t, st, mkSynth(t, "Flip.mkv", 1, 16384, false), [][]string{{ft.url("/flip/announce")}}, false)
	probe := func() compat.TrackerStatus {
		t.Helper()
		res, err := e.Probe(hash)
		if err != nil || !res.Probed || len(res.Trackers) != 1 {
			t.Fatalf("probe %+v %v", res, err)
		}
		return res.Trackers[0]
	}
	first := probe()
	if !first.OK || first.Seeders != 7 || first.LastOK == 0 {
		t.Fatalf("first %+v", first)
	}
	ft.flipRefuse.Store(true)
	second := probe()
	if second.OK || second.Fails != 1 || second.Error != refuseReason || second.Seeders != 7 || second.LastOK != first.LastOK {
		t.Errorf("second %+v (seeders and lastOk stay those of the last accepted announce)", second)
	}
	if third := probe(); third.Fails != 2 {
		t.Errorf("third %+v", third)
	}
	ft.flipRefuse.Store(false)
	if fourth := probe(); !fourth.OK || fourth.Fails != 0 || fourth.Error != "" {
		t.Errorf("fourth %+v", fourth)
	}
}

func TestProbePrivateOnlyAllowedHosts(t *testing.T) {
	ft := newFakeHTTPTracker(t)
	for _, c := range []struct {
		name     string
		allow    []string
		filtered bool
	}{
		{"filtered by private_tracker_hosts", []string{"127.0.0.1"}, true},
		{"no list: not probed at all", nil, false},
	} {
		t.Run(c.name, func(t *testing.T) {
			e, st, _ := probeEngine(t, func(cf *config.Config) { cf.PrivateTrackerHosts = c.allow })
			s := mkSynth(t, "Private-"+strconv.FormatBool(c.filtered)+".mkv", 1, 16384, true)
			hash := putSynth(t, st, s, [][]string{{ft.url("/ok/announce")}, {ft.localhostURL("/ok/announce")}}, true)
			before := len(ft.requests("/ok/"))
			res, err := e.Probe(hash)
			if !c.filtered {
				if err != nil || res.Probed || res.Note != ProbeNoTrackers || len(ft.requests("/ok/")) != before {
					t.Errorf("private torrent without private_tracker_hosts: %+v %v, requests %d", res, err, len(ft.requests("/ok/"))-before)
				}
				if r := st.Get(hash); r.ProbedAt != 0 || r.TrackerState != nil {
					t.Errorf("recorded %+v", r)
				}
				return
			}
			if err != nil || !res.Probed || len(res.Trackers) != 2 {
				t.Fatalf("probe %+v %v", res, err)
			}
			other := res.Trackers[1]
			var toLocalhost int
			for _, r := range ft.requests("/ok/")[before:] {
				if strings.HasPrefix(r.host, "localhost:") {
					toLocalhost++
				}
			}
			if other.Host != "localhost" || other.OK || other.Error != "not in private_tracker_hosts" || other.Fails != 0 || toLocalhost != 0 {
				t.Errorf("tracker outside the list %+v, requests to it %d", other, toLocalhost)
			}
			if !res.Trackers[0].OK {
				t.Errorf("allowed tracker %+v", res.Trackers[0])
			}
		})
	}
}

func TestProbeNotes(t *testing.T) {
	ft := newFakeHTTPTracker(t)
	e, st, _ := probeEngine(t, nil)

	if _, err := e.Probe(strings.Repeat("ab", 20)); !errors.Is(err, ErrNotFound) {
		t.Errorf("unknown hash: %v", err)
	}
	if _, err := e.Probe("not-a-hash"); !errors.Is(err, ErrNotFound) {
		t.Errorf("bad hash: %v", err)
	}

	noInfo := strings.Repeat("cd", 20)
	if err := st.Put(&store.Record{Hash: noInfo, Title: "magnet", Trackers: [][]string{{ft.url("/ok/announce")}}}, nil); err != nil {
		t.Fatal(err)
	}
	if res, err := e.Probe(noInfo); err != nil || res.Probed || res.Note != ProbeNoInfo || res.Trackers == nil {
		t.Errorf("no info: %+v %v", res, err)
	}

	bare := putSynth(t, st, mkSynth(t, "Bare.mkv", 1, 16384, false), [][]string{{"wss://tracker.example/announce"}}, false)
	if res, err := e.Probe(bare); err != nil || res.Probed || res.Note != ProbeNoTrackers {
		t.Errorf("no usable tracker: %+v %v", res, err)
	}

	loaded := mkSynth(t, "Loaded.mkv", 1, 16384, false)
	loadSynth(t, e, loaded, nil)
	if res, err := e.Probe(loaded.hash.HexString()); err != nil || res.Probed || res.Note != ProbeActive {
		t.Errorf("loaded torrent: %+v %v", res, err)
	}

	// Tunnel down: the trackers are not to blame, so nothing is recorded and no rate limit starts.
	down := putSynth(t, st, mkSynth(t, "Down.mkv", 1, 16384, false), [][]string{{ft.url("/ok/announce")}}, false)
	if err := e.socks.Rebind(netswitch.Down{}, e.socks.Port()); err != nil {
		t.Fatal(err)
	}
	before := ft.count()
	if res, err := e.Probe(down); err != nil || res.Probed || res.Note != ProbeNetworkDown {
		t.Errorf("network down: %+v %v", res, err)
	}
	if r := st.Get(down); r.ProbedAt != 0 || r.TrackerState != nil || ft.count() != before {
		t.Errorf("network down recorded %+v", r)
	}
	if st.Get(noInfo).ProbedAt != 0 || st.Get(bare).ProbedAt != 0 {
		t.Error("a probe that did not run started the rate limit")
	}
}

func TestProbeSurvivesRestart(t *testing.T) {
	ft := newFakeHTTPTracker(t)
	dir := t.TempDir()
	st, err := store.Open(dir)
	if err != nil {
		t.Fatal(err)
	}
	cfg := testCfg(t, dir)
	e := newEngineOn(t, st, cfg, &syncBuf{})
	hash := putSynth(t, st, mkSynth(t, "Kept.mkv", 1, 16384, false), [][]string{{ft.url("/refuse/announce")}}, false)
	if res, err := e.Probe(hash); err != nil || !res.Probed {
		t.Fatalf("probe %+v %v", res, err)
	}
	e.Close()
	st.Close()

	st2, err := store.Open(dir)
	if err != nil {
		t.Fatal(err)
	}
	defer st2.Close()
	r := st2.Get(hash)
	if r == nil || r.ProbedAt == 0 || len(r.TrackerState) != 1 || r.TrackerState[0].Error != refuseReason || r.TrackerState[0].Fails != 1 {
		t.Fatalf("after reopen %+v", r)
	}
	e2 := newEngineOn(t, st2, testCfg(t, dir), &syncBuf{})
	defer e2.Close()
	if g := e2.Get(hash); len(g.Trackers) != 1 || g.Trackers[0].Error != refuseReason {
		t.Errorf("get after restart %+v", g.Trackers)
	}
	if res, err := e2.Probe(hash); err != nil || res.Note != ProbeTooSoon {
		t.Errorf("rate limit after restart %+v %v", res, err)
	}
}

func TestProbeCutByShutdownRecordsNothing(t *testing.T) {
	ft := newFakeHTTPTracker(t)
	dir := t.TempDir()
	st, err := store.Open(dir)
	if err != nil {
		t.Fatal(err)
	}
	defer st.Close()
	e := newEngineOn(t, st, testCfg(t, dir), &syncBuf{})
	hash := putSynth(t, st, mkSynth(t, "Slow.mkv", 1, 16384, false), [][]string{{ft.url("/block/announce")}}, false)
	done := make(chan error, 1)
	go func() {
		_, err := e.Probe(hash)
		done <- err
	}()
	waitUntil(t, "the probe to reach the tracker", func() bool { return len(ft.requests("/block/")) > 0 })
	closed := make(chan struct{})
	go func() { e.Close(); close(closed) }()
	select {
	case err := <-done:
		if err == nil {
			t.Error("probe cut by the shutdown reported success")
		}
	case <-time.After(15 * time.Second):
		t.Fatal("probe did not end at shutdown")
	}
	<-closed
	if r := st.Get(hash); r.ProbedAt != 0 || r.TrackerState != nil {
		t.Errorf("cut probe recorded %+v", r)
	}
	// The "started" may have reached the tracker: it still gets its "stopped".
	if ev := events(ft.requests("/block/")); strings.Join(ev, ",") != "started,stopped" {
		t.Errorf("tracker got %v", ev)
	}
	if _, err := e.Probe(hash); err == nil {
		t.Error("probe after Close")
	}
}

// When the client picks the torrent up during a probe, the probe sends no "stopped": the client's
// own announces own the peer from then on.
func TestProbeNoStoppedWhenLoadedMeanwhile(t *testing.T) {
	ft := newFakeHTTPTracker(t)
	e, st, _ := probeEngine(t, nil)
	s := mkSynth(t, "Meanwhile.mkv", 1, 16384, false)
	hash := putSynth(t, st, s, [][]string{{ft.url("/ok/announce")}}, false)
	var once sync.Once
	ft.mu.Lock()
	ft.hook = func(r trackerReq) {
		if r.q.Get("event") == "started" {
			once.Do(func() {
				if _, err := e.load(s.hash, "test"); err != nil {
					t.Error(err)
				}
			})
		}
	}
	ft.mu.Unlock()
	calls := recordReannounce(t)
	res, err := e.Probe(hash)
	if err != nil || !res.Probed || !res.Trackers[0].OK {
		t.Fatalf("probe %+v %v", res, err)
	}
	for _, ev := range events(ft.requests("/ok/")) {
		if ev == "stopped" {
			t.Error("stopped sent for a torrent the client now holds")
		}
	}
	if n := len(calls()); n != 1 {
		t.Errorf("client reannounced %d times, want once", n)
	}
}

// recordReannounce replaces the reannounce hook for the test; the result lists the calls' times.
func recordReannounce(t *testing.T) func() []time.Time {
	var mu sync.Mutex
	var at []time.Time
	old := reannounce
	reannounce = func(a *Active) {
		mu.Lock()
		at = append(at, time.Now())
		mu.Unlock()
		a.t.Reannounce()
	}
	t.Cleanup(func() { reannounce = old })
	return func() []time.Time {
		mu.Lock()
		defer mu.Unlock()
		return append([]time.Time(nil), at...)
	}
}

// A stream starting right as the probe's "stopped" goes out: the client announces again once the
// probe's requests are probeHostGap behind, so the tracker hears it last.
func TestProbeClientHasTheLastWord(t *testing.T) {
	ft := newFakeHTTPTracker(t)
	e, st, _ := probeEngine(t, nil)
	probeHostGap = 150 * time.Millisecond
	s := mkSynth(t, "LastWord.mkv", 1, 16384, false)
	hash := putSynth(t, st, s, [][]string{{ft.url("/ok/announce")}}, false)
	var once sync.Once
	var stoppedAt time.Time
	ft.mu.Lock()
	ft.hook = func(r trackerReq) {
		if r.q.Get("event") == "stopped" {
			once.Do(func() {
				stoppedAt = time.Now()
				if _, err := e.load(s.hash, "test"); err != nil {
					t.Error(err)
				}
			})
		}
	}
	ft.mu.Unlock()
	calls := recordReannounce(t)
	if res, err := e.Probe(hash); err != nil || !res.Probed || !res.Trackers[0].OK {
		t.Fatalf("probe %+v %v", res, err)
	}
	c := calls()
	if len(c) != 1 {
		t.Fatalf("client reannounced %d times, want once", len(c))
	}
	if gap := c[0].Sub(stoppedAt); gap < 100*time.Millisecond {
		t.Errorf("reannounce %v after the probe's stopped, want at least the host gap", gap)
	}

	// A torrent that stays idle: no reannounce.
	idle := putSynth(t, st, mkSynth(t, "Idle.mkv", 1, 16384, false), [][]string{{ft.url("/ok/announce")}}, false)
	if _, err := e.Probe(idle); err != nil {
		t.Fatal(err)
	}
	if n := len(calls()); n != 1 {
		t.Errorf("reannounce for an idle torrent (%d calls)", n)
	}
}

// A "started" that times out may still have reached the tracker: it gets a "stopped".
func TestProbeStoppedAfterTimeout(t *testing.T) {
	ft := newFakeHTTPTracker(t)
	e, st, _ := probeEngine(t, nil)
	old := probeAnnounceTimeout
	probeAnnounceTimeout = 200 * time.Millisecond
	t.Cleanup(func() { probeAnnounceTimeout = old })
	hash := putSynth(t, st, mkSynth(t, "Timeout.mkv", 1, 16384, false), [][]string{{ft.url("/slow/announce")}}, false)
	res, err := e.Probe(hash)
	if err != nil || !res.Probed {
		t.Fatalf("probe %+v %v", res, err)
	}
	if tr := res.Trackers[0]; tr.OK || tr.Error != "timeout" || tr.Fails != 1 {
		t.Errorf("timed-out tracker %+v", tr)
	}
	if ev := events(ft.requests("/slow/")); strings.Join(ev, ",") != "started,stopped" {
		t.Errorf("tracker got %v", ev)
	}
}

// Trackers quote passkeys back in their refusals and error pages: those parts of the URL are cut
// out, and the text clipped.
func TestProbeScrubsTrackerTexts(t *testing.T) {
	ft := newFakeHTTPTracker(t)
	e, st, logs := probeEngine(t, nil)
	const pathKey = "0123456789abcdefPATHKEY"
	hash := putSynth(t, st, mkSynth(t, "Scrub.mkv", 1, 16384, false), [][]string{
		{ft.url("/echo/announce?passkey=SECRETPASSKEY")},
		{ft.url("/echo/" + pathKey + "/announce")},
		{ft.url("/echo500/announce?passkey=SECRETPASSKEY")},
	}, false)
	res, err := e.Probe(hash)
	if err != nil || !res.Probed || len(res.Trackers) != 3 {
		t.Fatalf("probe %+v %v", res, err)
	}
	for i, tr := range res.Trackers {
		if strings.Contains(tr.Error, "SECRETPASSKEY") || strings.Contains(tr.Error, pathKey) {
			t.Errorf("tracker %d error keeps the key: %q", i, tr.Error)
		}
		if n := utf8.RuneCountInString(tr.Error); n > 201 || tr.Error == "" {
			t.Errorf("tracker %d error of %d runes: %q", i, n, tr.Error)
		}
	}
	if !strings.HasPrefix(res.Trackers[0].Error, "Invalid passkey ") || res.Trackers[0].Fails != 1 {
		t.Errorf("refusal %+v", res.Trackers[0])
	}
	b, _ := json.Marshal(e.Get(hash))
	if out := logs.String() + string(b); strings.Contains(out, "SECRETPASSKEY") || strings.Contains(out, pathKey) {
		t.Error("key in the logs or the status")
	}
}

// A probe running: another is refused at once instead of waiting.
func TestProbeBusy(t *testing.T) {
	ft := newFakeHTTPTracker(t)
	e, st, _ := probeEngine(t, nil)
	old := probeAnnounceTimeout
	probeAnnounceTimeout = 500 * time.Millisecond
	t.Cleanup(func() { probeAnnounceTimeout = old })
	slow := putSynth(t, st, mkSynth(t, "Busy1.mkv", 1, 16384, false), [][]string{{ft.url("/block/announce")}}, false)
	other := putSynth(t, st, mkSynth(t, "Busy2.mkv", 1, 16384, false), [][]string{{ft.url("/ok/announce")}}, false)
	done := make(chan error, 1)
	go func() { _, err := e.Probe(slow); done <- err }()
	waitUntil(t, "the first probe to reach the tracker", func() bool { return len(ft.requests("/block/")) > 0 })
	start := time.Now()
	if _, err := e.Probe(other); !errors.Is(err, ErrProbeBusy) || time.Since(start) > 100*time.Millisecond {
		t.Errorf("second probe: %v after %v", err, time.Since(start))
	}
	if err := <-done; err != nil {
		t.Fatal(err)
	}
	if res, err := e.Probe(other); err != nil || !res.Probed {
		t.Errorf("probe after the first ended: %+v %v", res, err)
	}
}

// The probe's deadline cuts a tracker short and leaves another unasked: neither counts as a
// failure of theirs. The one cut keeps its last state; the one never asked, having none, is left
// out.
func TestProbeDeadlineKeepsState(t *testing.T) {
	ft := newFakeHTTPTracker(t)
	e, st, _ := probeEngine(t, nil)
	old := probeTotalTimeout
	probeTotalTimeout = 1500 * time.Millisecond
	t.Cleanup(func() { probeTotalTimeout = old })
	s := mkSynth(t, "Deadline.mkv", 1, 16384, false)
	r := s.rec([][]string{{ft.url("/block/announce"), ft.url("/ok/announce")}, {ft.localhostURL("/ok/announce")}}, false)
	prior := store.TrackerState{Host: "127.0.0.1", Tier: 0, OK: true, At: 111, LastOK: 111, Seeders: 9}
	r.TrackerState = []store.TrackerState{prior}
	if err := st.Put(r, s.info); err != nil {
		t.Fatal(err)
	}
	res, err := e.Probe(s.hash.HexString())
	if err != nil || !res.Probed || len(res.Trackers) != 2 {
		t.Fatalf("probe %+v %v", res, err)
	}
	if got := res.Trackers[0]; got.Host != "127.0.0.1" || !got.OK || got.At != 111 || got.Seeders != 9 || got.Fails != 0 {
		t.Errorf("cut tracker %+v, want its last state unchanged", got)
	}
	if got := res.Trackers[1]; got.Host != "localhost" || !got.OK {
		t.Errorf("tracker answering in time %+v", got)
	}
	if n := len(ft.requests("/ok/")); n != 2 {
		t.Errorf("requests to /ok/: %d, want started and stopped from localhost only", n)
	}
	if got := probeMetric(t, e, "127.0.0.1", "error"); got != 0 {
		t.Errorf("deadline counted as a tracker error: %v", got)
	}
	if ev := events(ft.requests("/block/")); strings.Join(ev, ",") != "started,stopped" {
		t.Errorf("cut tracker got %v", ev)
	}
}

// ---- UDP trackers (BEP 15) ----

type udpAnnounce struct {
	infoHash, peerID           [20]byte
	downloaded, left, uploaded int64
	event                      int32
	key                        uint32
	port                       uint16
}

// fakeUDPTracker accepts announces for the hashes in known (4 seeders, 2 leechers) and answers
// others with an error message.
type fakeUDPTracker struct {
	pc    net.PacketConn
	known map[[20]byte]bool
	mu    sync.Mutex
	got   []udpAnnounce
}

const udpRefuse = "unregistered torrent"

func newFakeUDPTracker(t *testing.T, known ...[20]byte) *fakeUDPTracker {
	pc, err := net.ListenPacket("udp4", "127.0.0.1:0")
	if err != nil {
		t.Fatal(err)
	}
	ft := &fakeUDPTracker{pc: pc, known: map[[20]byte]bool{}}
	for _, h := range known {
		ft.known[h] = true
	}
	t.Cleanup(func() { pc.Close() })
	go ft.serve()
	return ft
}

func (ft *fakeUDPTracker) port() string { return strconv.Itoa(ft.pc.LocalAddr().(*net.UDPAddr).Port) }

func (ft *fakeUDPTracker) serve() {
	be := binary.BigEndian
	buf := make([]byte, 2048)
	for {
		n, addr, err := ft.pc.ReadFrom(buf)
		if err != nil {
			return
		}
		b := buf[:n]
		if n < 16 {
			continue
		}
		action, tx := be.Uint32(b[8:12]), b[12:16]
		switch action {
		case 0: // connect
			out := make([]byte, 16)
			be.PutUint32(out[0:4], 0)
			copy(out[4:8], tx)
			be.PutUint64(out[8:16], 0x1122334455667788)
			ft.pc.WriteTo(out, addr)
		case 1: // announce
			if n < 98 {
				continue
			}
			var a udpAnnounce
			copy(a.infoHash[:], b[16:36])
			copy(a.peerID[:], b[36:56])
			a.downloaded, a.left, a.uploaded = int64(be.Uint64(b[56:64])), int64(be.Uint64(b[64:72])), int64(be.Uint64(b[72:80]))
			a.event, a.key, a.port = int32(be.Uint32(b[80:84])), be.Uint32(b[88:92]), be.Uint16(b[96:98])
			ft.mu.Lock()
			ft.got = append(ft.got, a)
			ft.mu.Unlock()
			if ft.known[a.infoHash] {
				out := make([]byte, 20)
				be.PutUint32(out[0:4], 1)
				copy(out[4:8], tx)
				be.PutUint32(out[8:12], 1800)
				be.PutUint32(out[12:16], 2) // leechers
				be.PutUint32(out[16:20], 4) // seeders
				ft.pc.WriteTo(out, addr)
			} else {
				out := append(make([]byte, 8), udpRefuse...)
				be.PutUint32(out[0:4], 3)
				copy(out[4:8], tx)
				ft.pc.WriteTo(out, addr)
			}
		}
	}
}

func (ft *fakeUDPTracker) announces(h [20]byte) []udpAnnounce {
	ft.mu.Lock()
	defer ft.mu.Unlock()
	var out []udpAnnounce
	for _, a := range ft.got {
		if a.infoHash == h {
			out = append(out, a)
		}
	}
	return out
}

func TestProbeUDP(t *testing.T) {
	known := mkSynth(t, "UDP-known.mkv", 2, 16384, false)
	unknown := mkSynth(t, "UDP-unknown.mkv", 1, 16384, false)
	ut := newFakeUDPTracker(t, known.hash)
	e, st, _ := probeEngine(t, nil)
	tiers := [][]string{{"udp://127.0.0.1:" + ut.port() + "/announce"}, {"udp://localhost:" + ut.port() + "/announce"}}
	kh := putSynth(t, st, known, tiers, false)
	uh := putSynth(t, st, unknown, tiers[:1], false)

	res, err := e.Probe(kh)
	if err != nil || !res.Probed || len(res.Trackers) != 2 {
		t.Fatalf("probe %+v %v", res, err)
	}
	for i, tr := range res.Trackers {
		if !tr.OK || tr.Seeders != 4 || tr.Leechers != 2 {
			t.Errorf("tracker %d %+v", i, tr)
		}
	}
	if res.Trackers[1].Host != "localhost" {
		t.Errorf("named UDP tracker host %q", res.Trackers[1].Host)
	}
	got := ut.announces(known.hash)
	if len(got) != 4 {
		t.Fatalf("announces %+v, want started and stopped to each tracker", got)
	}
	pid := e.cl.PeerID()
	// The two hosts are asked in parallel: count the events (2 started, 3 stopped).
	evs := map[int32]int{}
	for _, a := range got {
		evs[a.event]++
	}
	if evs[2] != 2 || evs[3] != 2 || got[0].event != 2 {
		t.Errorf("events %v", evs)
	}
	for i, a := range got {
		if a.peerID != pid || a.downloaded != 0 || a.uploaded != 0 || a.left != known.size ||
			a.port != uint16(e.PeerPort()) || a.key != binary.BigEndian.Uint32(pid[16:20]) {
			t.Errorf("announce %d %+v", i, a)
		}
	}

	res, err = e.Probe(uh)
	if err != nil || !res.Probed || len(res.Trackers) != 1 {
		t.Fatalf("probe %+v %v", res, err)
	}
	if tr := res.Trackers[0]; tr.OK || tr.Error != udpRefuse || tr.Fails != 1 {
		t.Errorf("refusing UDP tracker %+v (error is the tracker's message, verbatim)", tr)
	}
	if n := len(ut.announces(unknown.hash)); n != 1 {
		t.Errorf("refused torrent got %d announces, want started only", n)
	}
	if got := probeMetric(t, e, "127.0.0.1", "failure"); got != 1 {
		t.Errorf("failure metric %v", got)
	}
}

func TestProbeErrorTextHasNoURL(t *testing.T) {
	e, st, logs := probeEngine(t, nil)
	// A closed port: the dial fails, and the error must not quote the URL with its passkey.
	l, err := net.Listen("tcp4", "127.0.0.1:0")
	if err != nil {
		t.Fatal(err)
	}
	addr := l.Addr().String()
	l.Close()
	hash := putSynth(t, st, mkSynth(t, "Closed.mkv", 1, 16384, false), [][]string{{"http://" + addr + "/announce?passkey=SECRETPASSKEY"}}, false)
	res, err := e.Probe(hash)
	if err != nil || !res.Probed {
		t.Fatalf("probe %+v %v", res, err)
	}
	tr := res.Trackers[0]
	if tr.OK || tr.Error == "" || strings.Contains(tr.Error, "SECRETPASSKEY") || strings.Contains(tr.Error, "/announce") {
		t.Errorf("error %q", tr.Error)
	}
	if strings.Contains(logs.String(), "SECRETPASSKEY") {
		t.Error("passkey in the logs")
	}
	if got := probeMetric(t, e, "127.0.0.1", "error"); got != 1 {
		t.Errorf("error metric %v", got)
	}
}
