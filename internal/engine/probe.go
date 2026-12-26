package engine

import (
	"context"
	"encoding/binary"
	"errors"
	"fmt"
	"math"
	"net"
	"net/netip"
	"net/url"
	"sort"
	"strconv"
	"strings"
	"sync"
	"time"
	"unicode/utf8"

	"github.com/anacrolix/torrent/metainfo"
	"github.com/anacrolix/torrent/tracker"
	trHttp "github.com/anacrolix/torrent/tracker/http"
	"github.com/anacrolix/torrent/tracker/udp"

	"t2j-stream/internal/compat"
	"t2j-stream/internal/logging"
	"t2j-stream/internal/netswitch"
	"t2j-stream/internal/store"
)

// A probe asks the trackers of a stored torrent, which the client does not hold, whether they
// still know it: one "started" announce per tracker, then a "stopped" so no peer is left behind
// (after every "started" the tracker may have taken, that is all but an explicit refusal).
// Nothing is downloaded (downloaded=0, uploaded=0, left honest), so a private tracker records no
// download, and the announce carries the client's own identity (peer id, key, User-Agent, peer
// port) over the engine's network (the tunnel in tunnel mode). Should the client pick the torrent
// up meanwhile (a stream starts), the probe sends no more "stopped" and has the client announce
// again at the end, so the trackers hear the client last.

// Probe notes: why a probe did not run.
const (
	ProbeActive      = "active"
	ProbeTooSoon     = "too soon"
	ProbeNoInfo      = "no info"
	ProbeNoTrackers  = "no trackers"
	ProbeNetworkDown = "network down"
)

// ProbeBusyRetry is the Retry-After, in seconds, of a probe refused because another runs.
const ProbeBusyRetry = 10

const (
	probeStoppedTimeout = 5 * time.Second
	probeParallelHosts  = 4
	probeErrMax         = 200 // runes of an error text kept
	probeTokenMin       = 8   // URL parts longer than this are cut out of tracker texts
	errNotPrivateHost   = "not in private_tracker_hosts"
)

var (
	// Least time between two requests to one tracker host.
	probeHostGap = 2 * time.Second
	// One announce, and a whole probe.
	probeAnnounceTimeout = 15 * time.Second
	probeTotalTimeout    = 90 * time.Second
	// reannounce has the client announce the torrent now (a variable for the tests).
	reannounce = func(a *Active) { a.t.Reannounce() }

	ErrProbeBusy    = errors.New("probe busy")
	errShuttingDown = errors.New("shutting down")
)

// ProbeResult is the answer to a probe request. RetryAfter is in seconds (with "too soon").
type ProbeResult struct {
	Hash       string                 `json:"hash"`
	Probed     bool                   `json:"probed"`
	Trackers   []compat.TrackerStatus `json:"trackers"`
	RetryAfter int64                  `json:"retry_after"`
	Note       string                 `json:"note"`
}

// probeState serialises probes (one at a time, engine-wide) and spaces requests to a host.
type probeState struct {
	mu     sync.Mutex // held for a whole probe
	closed bool

	hostMu   sync.Mutex
	lastHost map[string]time.Time
}

// probeTarget is one tracker of the torrent, in its place in the tiers.
type probeTarget struct {
	url  string // as stored (may carry a passkey: never logged or returned)
	host string
	tier int
	nth  int
	skip string // set: not asked, the reason
}

type probeOutcome struct {
	// asked: the tracker answered, or failed to, on its own account. Not asked (left out by the
	// deadline, cut by it or by the shutdown, or our network down) keeps its last state.
	asked bool
	// sent: a request went out to the tracker's host.
	sent              bool
	ok                bool
	err               string
	result            string // metric: ok, failure (the tracker refused), error
	seeders, leechers int
}

// Probe announces a stored torrent to its trackers once (see above) and records the answers.
// ErrNotFound for an unknown torrent, ErrProbeBusy while another probe runs.
func (e *Engine) Probe(hashStr string) (*ProbeResult, error) {
	h, ok := ParseHash(hashStr)
	if !ok {
		return nil, ErrNotFound
	}
	hash := h.HexString()
	if !e.probe.mu.TryLock() {
		return nil, ErrProbeBusy
	}
	defer e.probe.mu.Unlock()
	if e.probe.closed {
		return nil, errShuttingDown
	}
	rec := e.meta(hash)
	if rec == nil {
		return nil, ErrNotFound
	}
	res := &ProbeResult{Hash: hash, Trackers: trackerStatus(rec.TrackerState)}
	if res.Trackers == nil {
		res.Trackers = []compat.TrackerStatus{}
	}
	if e.activeOf(h) != nil {
		res.Note = ProbeActive
		return res, nil
	}
	if !rec.HasInfo || rec.Size <= 0 {
		res.Note = ProbeNoInfo
		return res, nil
	}
	now := time.Now()
	if rec.ProbedAt > 0 {
		if wait := time.Unix(rec.ProbedAt, 0).Add(e.conf().ProbeMinInterval).Sub(now); wait > 0 {
			res.Note = ProbeTooSoon
			res.RetryAfter = int64(math.Ceil(wait.Seconds()))
			return res, nil
		}
	}
	targets := e.probeTargets(rec)
	if len(targets) == 0 {
		res.Note = ProbeNoTrackers
		return res, nil
	}
	if _, down := e.socks.Network().(netswitch.Down); down {
		// Every tracker would fail for a reason of ours, not theirs: record nothing.
		res.Note = ProbeNetworkDown
		return res, nil
	}

	outcomes := make([]probeOutcome, len(targets))
	ctx, cancel := e.waitCtx(context.Background(), probeTotalTimeout)
	defer cancel()
	e.probeAll(ctx, hash, rec, targets, outcomes)
	if e.stopping() {
		// Cut short by the shutdown: the answers say nothing about the trackers.
		return nil, errShuttingDown
	}
	var hosts []string
	answered := false
	for i, o := range outcomes {
		if o.sent {
			hosts = append(hosts, targets[i].host)
		}
		if o.asked || targets[i].skip != "" {
			answered = true
		}
	}
	e.clientLast(h, hosts)
	if !answered {
		// No tracker was reached, for reasons of ours (the network went down meanwhile).
		res.Note = ProbeNetworkDown
		return res, nil
	}

	at := now.Unix()
	var newState []store.TrackerState
	found := false
	e.updateRecord(hash, func(r *store.Record) {
		found = true
		newState = mergeProbe(r.TrackerState, targets, outcomes, at)
		r.TrackerState = newState
		r.ProbedAt = at
	})
	if !found {
		// Removed while probing.
		return nil, ErrNotFound
	}
	res.Probed = true
	res.Trackers = trackerStatus(newState)
	if res.Trackers == nil {
		res.Trackers = []compat.TrackerStatus{}
	}
	return res, nil
}

func (e *Engine) activeOf(h metainfo.Hash) *Active {
	e.mu.Lock()
	defer e.mu.Unlock()
	return e.active[h]
}

func (e *Engine) stopping() bool {
	select {
	case <-e.stop:
		return true
	default:
		return false
	}
}

// clientLast: when the client holds the torrent by the end of a probe (a stream started
// meanwhile), a "stopped" of the probe may have reached a tracker after the client's own
// "started". Have the client announce again, once the probe's requests are probeHostGap behind,
// so the trackers hear it last.
func (e *Engine) clientLast(h metainfo.Hash, hosts []string) {
	if len(hosts) == 0 || e.activeOf(h) == nil {
		return
	}
	e.probe.hostMu.Lock()
	var until time.Time
	for _, host := range hosts {
		if t := e.probe.lastHost[host].Add(probeHostGap); t.After(until) {
			until = t
		}
	}
	e.probe.hostMu.Unlock()
	if d := time.Until(until); d > 0 {
		select {
		case <-time.After(d):
		case <-e.stop:
			return
		}
	}
	if a := e.activeOf(h); a != nil {
		e.log.Info("probe: torrent loaded meanwhile, client announces again", "hash", h.HexString())
		reannounce(a)
	}
}

// probeTargets lists the torrent's own trackers in tier order. Those the client would not use are
// marked: a private torrent's trackers outside private_tracker_hosts are not asked; wss trackers
// (no WebTorrent here) are left out. A private torrent without private_tracker_hosts gets none:
// with no list there is no telling which trackers the user meant.
func (e *Engine) probeTargets(rec *store.Record) []probeTarget {
	allow := e.conf().PrivateTrackerHosts
	if rec.Private && len(allow) == 0 {
		return nil
	}
	var out []probeTarget
	for ti, tier := range rec.Trackers {
		seen := map[string]int{}
		for _, tr := range tier {
			if _, ok := trackerKind(tr); !ok {
				continue
			}
			u, err := url.Parse(tr)
			if err != nil || u.Hostname() == "" {
				continue
			}
			host := strings.ToLower(u.Hostname())
			t := probeTarget{url: tr, host: host, tier: ti, nth: seen[host]}
			seen[host]++
			if rec.Private && !hostInList(tr, allow) {
				t.skip = errNotPrivateHost
			}
			out = append(out, t)
		}
	}
	return out
}

// probeAll asks the targets: hosts in parallel, the trackers of one host one after another.
// Targets left when ctx ends are not asked.
func (e *Engine) probeAll(ctx context.Context, hash string, rec *store.Record, targets []probeTarget, out []probeOutcome) {
	byHost := map[string][]int{}
	var hosts []string
	var names []string
	for i, t := range targets {
		if t.skip != "" {
			continue
		}
		if _, ok := byHost[t.host]; !ok {
			hosts = append(hosts, t.host)
		}
		byHost[t.host] = append(byHost[t.host], i)
		if kind, _ := trackerKind(t.url); kind == "udp-name" {
			names = append(names, t.url)
		}
	}
	if len(names) > 0 {
		e.resolveNames(ctx, names)
	}
	left := rec.Size - e.cache.TorrentBytes(mustHash(hash))
	if left < 0 {
		left = 0
	}
	req := e.probeRequest(hash, left)
	sem := make(chan struct{}, probeParallelHosts)
	var wg sync.WaitGroup
	for _, host := range hosts {
		wg.Add(1)
		go func() {
			defer wg.Done()
			select {
			case sem <- struct{}{}:
			case <-ctx.Done():
				return
			}
			defer func() { <-sem }()
			for _, i := range byHost[host] {
				if ctx.Err() != nil {
					return
				}
				out[i] = e.probeOne(ctx, hash, targets[i], req)
			}
		}()
	}
	wg.Wait()
}

func mustHash(s string) [20]byte {
	h, _ := ParseHash(s)
	return h
}

// probeRequest is the announce the client itself would send, but for the totals: none.
func (e *Engine) probeRequest(hash string, left int64) tracker.AnnounceRequest {
	pid := e.cl.PeerID()
	return tracker.AnnounceRequest{
		InfoHash: mustHash(hash),
		PeerId:   pid,
		Left:     left,
		// The client's own key (anacrolix derives it from the peer id), so the tracker sees the
		// same peer it sees from the client's announces.
		Key:     int32(binary.BigEndian.Uint32(pid[16:20])),
		NumWant: 0,
		Port:    uint16(e.socks.Port()),
	}
}

// probeOne sends "started" to one tracker, then "stopped" unless the tracker refused.
func (e *Engine) probeOne(ctx context.Context, hash string, t probeTarget, req tracker.AnnounceRequest) probeOutcome {
	target := t.url
	network := ""
	switch kind, _ := trackerKind(t.url); kind {
	case "udp-name":
		r, ok := e.cachedUDP(t.url)
		if !ok {
			if ctx.Err() != nil {
				return probeOutcome{}
			}
			return e.probeDone(hash, t, probeOutcome{asked: true, err: "host not resolved", result: "error"})
		}
		target, network = r, "udp4"
	case "udp":
		if ip, err := netip.ParseAddr(t.host); err == nil && ip.Is4() {
			network = "udp4"
		}
	}
	cl, err := tracker.NewClient(target, tracker.NewClientOpts{
		Http:         trHttp.NewClientOpts{Proxy: noProxy, DialContext: e.socks.DialContext},
		UdpNetwork:   network,
		ListenPacket: e.socks.ListenPacket,
		Slogger:      e.log.With("component", "probe"),
	})
	if err != nil {
		return e.probeDone(hash, t, probeOutcome{asked: true, err: probeErrText(err, t.url), result: "error"})
	}
	defer cl.Close()
	opt := tracker.AnnounceOpt{UserAgent: e.HTTPUserAgent()}

	e.waitHost(ctx, t.host)
	if ctx.Err() != nil {
		return probeOutcome{}
	}
	req.Event = tracker.Started
	actx, cancel := context.WithTimeout(ctx, probeAnnounceTimeout)
	resp, err := cl.Announce(actx, req, opt)
	cancel()
	o := probeOutcome{asked: true, sent: true}
	reason, refused := failureReason(err)
	switch {
	case err == nil:
		o.ok, o.result, o.seeders, o.leechers = true, "ok", int(resp.Seeders), int(resp.Leechers)
	case refused:
		o.err, o.result = scrubTracker(reason, t.url), "failure"
	default:
		o.err, o.result = probeErrText(err, t.url), "error"
		if ctx.Err() != nil || errors.Is(err, netswitch.ErrDown) {
			// Cut by the probe's deadline or the shutdown, or our network went down: nothing
			// learned about the tracker.
			o.asked = false
		}
	}
	if !refused {
		// Accepted, or the tracker may have taken the "started" without our hearing back.
		e.sendStopped(hash, t, cl, req, opt)
	}
	if !o.asked {
		e.log.Info("tracker probe: no answer for a reason of ours, state kept", "hash", hash,
			"tracker", trimSecret(t.url), "tier", t.tier, "err", o.err)
		return o
	}
	return e.probeDone(hash, t, o)
}

// sendStopped takes the probe's peer back off a tracker, with one retry when there was no
// answer. Not when the client picked the torrent up meanwhile: its announces own the peer now.
func (e *Engine) sendStopped(hash string, t probeTarget, cl tracker.Client, req tracker.AnnounceRequest, opt tracker.AnnounceOpt) {
	h := mustHash(hash)
	req.Event = tracker.Stopped
	for attempt := 1; attempt <= 2; attempt++ {
		if e.activeOf(h) != nil {
			return
		}
		e.waitHost(context.Background(), t.host)
		sctx, cancel := context.WithTimeout(context.Background(), probeStoppedTimeout)
		_, err := cl.Announce(sctx, req, opt)
		cancel()
		if err == nil {
			return
		}
		if _, refused := failureReason(err); refused {
			// An answer: the tracker holds no peer of ours.
			return
		}
		e.log.Debug("probe: stopped not answered", "hash", hash, "tracker", trimSecret(t.url),
			"attempt", attempt, "err", probeErrText(err, t.url))
		if e.stopping() {
			return
		}
	}
}

func (e *Engine) probeDone(hash string, t probeTarget, o probeOutcome) probeOutcome {
	e.M.TrackerProbes.WithLabelValues(t.host, o.result).Inc()
	e.log.Info("tracker probe", "hash", hash, "tracker", trimSecret(t.url), "tier", t.tier,
		"result", o.result, "seeders", o.seeders, "leechers", o.leechers, "err", o.err)
	return o
}

// waitHost keeps requests to one host probeHostGap apart.
func (e *Engine) waitHost(ctx context.Context, host string) {
	e.probe.hostMu.Lock()
	if e.probe.lastHost == nil {
		e.probe.lastHost = map[string]time.Time{}
	}
	next := e.probe.lastHost[host].Add(probeHostGap)
	now := time.Now()
	if next.Before(now) {
		next = now
	}
	e.probe.lastHost[host] = next
	e.probe.hostMu.Unlock()
	if d := time.Until(next); d > 0 {
		select {
		case <-time.After(d):
		case <-ctx.Done():
		}
	}
}

// failureReason is the tracker's own refusal: the HTTP "failure reason" or the UDP error message,
// as sent.
func failureReason(err error) (string, bool) {
	if err == nil {
		return "", false
	}
	var ue udp.ErrorResponse
	if errors.As(err, &ue) {
		return ue.Message, true
	}
	const p = "tracker gave failure reason: "
	msg := err.Error()
	if i := strings.Index(msg, p); i >= 0 {
		if s, err := strconv.Unquote(msg[i+len(p):]); err == nil {
			return s, true
		}
		return msg[i+len(p):], true
	}
	return "", false
}

// probeErrText describes a failed request without the URL (it may carry a passkey).
func probeErrText(err error, trackerURL string) string {
	var ue *url.Error
	if errors.As(err, &ue) {
		err = ue.Err
	}
	var ne net.Error
	switch {
	case errors.Is(err, context.DeadlineExceeded) || (errors.As(err, &ne) && ne.Timeout()):
		return "timeout"
	case errors.Is(err, context.Canceled):
		return "cancelled"
	case errors.Is(err, netswitch.ErrDown):
		return "network down"
	}
	return scrubTracker(err.Error(), trackerURL)
}

// scrubTracker makes a text from or about a tracker safe to keep and show: the parts of the
// tracker's URL longer than probeTokenMin (a passkey in the path or the query, which trackers
// like to quote back) are cut out, URLs are shortened to their host, and the text is clipped.
func scrubTracker(text, trackerURL string) string {
	for _, tok := range urlTokens(trackerURL) {
		text = strings.ReplaceAll(text, tok, "…")
	}
	text = logging.Redact(text)
	if utf8.RuneCountInString(text) > probeErrMax {
		text = string([]rune(text)[:probeErrMax]) + "…"
	}
	return text
}

// urlTokens are the path segments, query values, user info and fragment of a URL longer than
// probeTokenMin, raw and unescaped, longest first.
func urlTokens(raw string) []string {
	u, err := url.Parse(raw)
	if err != nil {
		return nil
	}
	set := map[string]bool{}
	add := func(s string) {
		if len(s) > probeTokenMin {
			set[s] = true
		}
		if d, err := url.QueryUnescape(s); err == nil && len(d) > probeTokenMin {
			set[d] = true
		}
	}
	for _, seg := range strings.Split(u.EscapedPath(), "/") {
		add(seg)
	}
	for _, kv := range strings.Split(u.RawQuery, "&") {
		_, v, _ := strings.Cut(kv, "=")
		add(v)
	}
	if u.User != nil {
		add(u.User.Username())
		if p, ok := u.User.Password(); ok {
			add(p)
		}
	}
	add(u.EscapedFragment())
	out := make([]string, 0, len(set))
	for s := range set {
		out = append(out, s)
	}
	sort.Slice(out, func(i, j int) bool { return len(out[i]) > len(out[j]) })
	return out
}

// mergeProbe builds the new tracker state from the probe, carrying over from the old state of the
// same tracker (tier, host, nth) the failure count and the last OK answer. A tracker not asked
// this time keeps its old entry, or has none.
func mergeProbe(old []store.TrackerState, targets []probeTarget, out []probeOutcome, at int64) []store.TrackerState {
	key := func(tier int, host string, nth int) string { return fmt.Sprintf("%d|%s|%d", tier, host, nth) }
	prev := map[string]store.TrackerState{}
	for _, s := range old {
		prev[key(s.Tier, s.Host, s.Nth)] = s
	}
	st := make([]store.TrackerState, 0, len(targets))
	for i, t := range targets {
		p, had := prev[key(t.tier, t.host, t.nth)]
		o := out[i]
		if t.skip == "" && !o.asked {
			if had {
				st = append(st, p)
			}
			continue
		}
		s := store.TrackerState{Host: t.host, Tier: t.tier, Nth: t.nth, At: at,
			Seeders: p.Seeders, Leechers: p.Leechers, LastOK: p.LastOK, Fails: p.Fails}
		switch {
		case t.skip != "":
			s.Error = t.skip
		case o.ok:
			s.OK, s.Fails, s.LastOK = true, 0, at
			s.Seeders, s.Leechers = o.seeders, o.leechers
		default:
			s.Error = o.err
			s.Fails++
		}
		st = append(st, s)
	}
	return st
}

func trackerStatus(st []store.TrackerState) []compat.TrackerStatus {
	if len(st) == 0 {
		return nil
	}
	out := make([]compat.TrackerStatus, len(st))
	for i, s := range st {
		out[i] = compat.TrackerStatus{Host: s.Host, Tier: s.Tier, OK: s.OK, Error: s.Error, At: s.At,
			Fails: s.Fails, Seeders: s.Seeders, Leechers: s.Leechers, LastOK: s.LastOK}
	}
	return out
}
