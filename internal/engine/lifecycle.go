package engine

import (
	"net/url"
	"sort"
	"strings"
	"sync"
	"sync/atomic"
	"time"

	"github.com/anacrolix/torrent"
	"github.com/anacrolix/torrent/bencode"
	"github.com/anacrolix/torrent/metainfo"

	"t2j-stream/internal/cache"
	"t2j-stream/internal/compat"
	"t2j-stream/internal/config"
	"t2j-stream/internal/store"
)

// Active is a torrent loaded in the client.
type Active struct {
	t        *torrent.Torrent
	hash     metainfo.Hash
	hashStr  string
	reason   string
	loadedAt time.Time

	// Guarded by Engine.mu.
	readers    int
	lastReader time.Time
	watched    bool // had a reader since it was loaded
	files      []compat.File
	seedOnly   bool
	// Trackers left out because their host name did not resolve (tried again by housekeeping).
	unresolved int
	// Serialises retrack; gen counts changes of info or network (a retrack that saw an older
	// generation chooses again).
	retrackMu sync.Mutex
	gen       atomic.Uint64
	// The last piece write failed (disk floor): data download is off until the disk has room.
	writeBlocked bool
	// Bytes the streams of this session read (to tell a viewing from a probe).
	streamed atomic.Int64
	// Keeps the seeded pieces on disk while the torrent seeds.
	seedPin     *cache.Protection
	seedPinRank int64
	// Stats already added to the record's totals.
	persistedUp, persistedDown int64

	lastUp, lastDown   int64
	downSpeed, upSpeed atomic.Int64
	lastSample         time.Time
}

func decodeInfo(b []byte, info *metainfo.Info) error { return bencode.Unmarshal(b, info) }

// load adds a known torrent to the client, or returns it if loaded.
func (e *Engine) load(h metainfo.Hash, reason string) (*Active, error) {
	hash := h.HexString()
	e.mu.Lock()
	if a := e.active[h]; a != nil {
		e.mu.Unlock()
		return a, nil
	}
	rec, info, _ := e.recordLocked(hash)
	if rec == nil {
		e.mu.Unlock()
		return nil, ErrNotFound
	}
	t, _ := e.cl.AddTorrentOpt(torrent.AddTorrentOpts{InfoHash: h, InfoBytes: info})
	// No name lookups under the engine lock: HTTP trackers and UDP IP literals now, UDP names
	// resolved in the background and given by retrack.
	trs, unresolved := e.clientTrackers(rec, len(info) > 0, false)
	if len(trs) > 0 {
		t.AddTrackers(trs)
	}
	if rec.DisplayName != "" && len(info) == 0 {
		t.SetDisplayName(rec.DisplayName)
	}
	t.SetMaxEstablishedConns(e.conns)
	a := &Active{t: t, hash: h, hashStr: hash, reason: reason, loadedAt: time.Now(), lastSample: time.Now(), unresolved: unresolved}
	if t.Info() != nil {
		a.files = compat.Files(t.Info())
	}
	e.active[h] = a
	e.mu.Unlock()
	// anacrolix turns data download off for good after a failed write; resume it once the disk
	// has room again instead.
	t.SetOnWriteChunkError(func(err error) { e.onWriteError(a, err) })
	if unresolved > 0 {
		e.goBg(func() { e.retrack(a) })
	}

	e.M.TorrentLoads.WithLabelValues(reason).Inc()
	e.log.Info("torrent loaded", "hash", hash, "title", rec.Title, "reason", reason, "has_info", t.Info() != nil,
		"private", rec.Private)
	if t.Info() == nil {
		e.goBg(func() { e.awaitInfo(a) })
	}
	return a, nil
}

// awaitInfo stores the info of a torrent added without it, once it arrives.
func (e *Engine) awaitInfo(a *Active) {
	timeout := time.NewTimer(e.conf().MetadataTimeout + time.Minute)
	defer timeout.Stop()
	select {
	case <-a.t.GotInfo():
	case <-a.t.Closed():
		return
	case <-e.stop:
		return
	case <-timeout.C:
		e.log.Warn("no metadata for torrent", "hash", a.hashStr, "waited", e.conf().MetadataTimeout+time.Minute)
		return
	}
	info := a.t.Info()
	files := compat.Files(info)
	e.mu.Lock()
	a.files = files
	rec := e.metaLocked(a.hashStr)
	persisted := e.store.Has(a.hashStr)
	e.mu.Unlock()
	if rec == nil {
		return
	}
	fillFromInfo(rec, info)
	if rec.Title == "" {
		rec.Title = titleFallback(rec)
	}
	mi := a.t.Metainfo()
	if err := e.saveRecord(rec, mi.InfoBytes, persisted); err != nil {
		e.log.Error("saving torrent info", "hash", a.hashStr, "err", err)
	}
	// The private flag is known now: the tracker list is chosen again (and any retrack still
	// working from before is told so).
	a.gen.Add(1)
	e.retrack(a)
	e.log.Info("torrent metadata received", "hash", a.hashStr, "name", rec.Name, "files", len(files), "private", rec.Private)
}

func (e *Engine) unloadHash(h metainfo.Hash, reason string) {
	e.mu.Lock()
	a := e.active[h]
	if a != nil {
		delete(e.active, h)
		e.persistStats(a)
	}
	e.mu.Unlock()
	if a != nil {
		e.dropActive(a, reason)
	}
}

// dropActive drops a torrent that was removed from e.active.
func (e *Engine) dropActive(a *Active, reason string) {
	e.mu.Lock()
	pin := a.seedPin
	a.seedPin = nil
	e.mu.Unlock()
	if pin != nil {
		pin.Release()
	}
	ts := a.t.Stats()
	e.droppedUp.Add(ts.BytesWrittenData.Int64())
	e.droppedDown.Add(ts.BytesReadUsefulData.Int64())
	e.droppedHashBad.Add(ts.PiecesDirtiedBad.Int64())
	a.t.Drop()
	e.M.TorrentUnloads.WithLabelValues(reason).Inc()
	e.log.Info("torrent unloaded", "hash", a.hashStr, "reason", reason, "loaded_for", time.Since(a.loadedAt).Round(time.Second).String(),
		"uploaded", ts.BytesWrittenData.Int64(), "downloaded", ts.BytesReadUsefulData.Int64())
}

// persistStats adds the session's new traffic to the record's totals. e.mu is held.
func (e *Engine) persistStats(a *Active) {
	if du, dd := e.statsDelta(a); du != 0 || dd != 0 {
		hash := a.hashStr
		e.goBg(func() { e.addStats(hash, du, dd) })
	}
}

// statsDelta takes the session's traffic not yet in the record. e.mu is held.
func (e *Engine) statsDelta(a *Active) (du, dd int64) {
	ts := a.t.Stats()
	up, down := ts.BytesWrittenData.Int64(), ts.BytesReadUsefulData.Int64()
	du, dd = up-a.persistedUp, down-a.persistedDown
	a.persistedUp, a.persistedDown = up, down
	return
}

func (e *Engine) addStats(hash string, du, dd int64) {
	e.updateRecord(hash, func(r *store.Record) {
		r.Uploaded += du
		r.Downloaded += dd
	})
}

// onWriteError pauses the torrent's downloading after a failed piece write (the disk floor) and
// asks the cache to make room; housekeeping resumes it.
func (e *Engine) onWriteError(a *Active, err error) {
	e.M.WriteErrors.Inc()
	// Off first, then marked: resumeWrites must never see the mark before the download is off,
	// or it could turn the download back on only to have this turn it off for good.
	a.t.DisallowDataDownload()
	e.mu.Lock()
	first := !a.writeBlocked
	a.writeBlocked = true
	e.mu.Unlock()
	e.cache.Kick()
	if first {
		e.log.Warn("piece write failed, download paused until the disk has room", "hash", a.hashStr, "err", err)
	}
}

// resumeWrites turns data download back on for torrents paused by a write error, once writes are
// accepted again.
func (e *Engine) resumeWrites() {
	if e.cache.Critical() {
		return
	}
	e.mu.Lock()
	var as []*Active
	for _, a := range e.active {
		if a.writeBlocked {
			a.writeBlocked = false
			as = append(as, a)
		}
	}
	e.mu.Unlock()
	for _, a := range as {
		a.t.AllowDataDownload()
		e.log.Info("download resumed: the disk has room again", "hash", a.hashStr)
	}
}

// readerOpened and readerClosed track the streams of a torrent.
func (e *Engine) readerOpened(a *Active) {
	e.mu.Lock()
	a.readers++
	a.watched = true
	if a.seedOnly {
		a.seedOnly = false
		a.t.SetRateLimiters(nil, nil)
	}
	e.mu.Unlock()
	e.streams.Add(1)
}

func (e *Engine) readerClosed(a *Active) {
	now := time.Now()
	e.mu.Lock()
	a.readers--
	a.lastReader = now
	last := a.readers == 0
	e.mu.Unlock()
	e.streams.Add(-1)
	if last {
		var until int64
		rec := e.meta(a.hashStr)
		if _, d := e.seedPolicy(rec); d > 0 && e.watchedEnough(a, rec) {
			until = now.Add(d).Unix()
		}
		e.updateRecord(a.hashStr, func(r *store.Record) {
			r.LastWatched = now.Unix()
			if until > r.SeedUntil {
				r.SeedUntil = until
			}
		})
	}
}

// watchedEnough: the torrent was really watched, not probed (ffprobe, a prefetch, a seek check):
// streams of this session read, and the swarm gave us overall, at least min_share of the torrent
// or min_bytes, whichever is less. Only then is seeding owed.
func (e *Engine) watchedEnough(a *Active, rec *store.Record) bool {
	if rec == nil {
		return false
	}
	c := e.conf()
	threshold := c.SeedMinBytes
	if size := rec.Size; size > 0 {
		if share := int64(float64(size) * c.SeedMinShare); share > 0 && (threshold <= 0 || share < threshold) {
			threshold = share
		}
	}
	ts := a.t.Stats()
	downloaded := rec.Downloaded + ts.BytesReadUsefulData.Int64() - a.persistedDown
	return a.streamed.Load() >= threshold && downloaded >= threshold
}

// housekeeping samples speeds and unloads torrents nobody needs any more.
func (e *Engine) housekeeping() {
	defer e.wg.Done()
	tick := time.NewTicker(5 * time.Second)
	defer tick.Stop()
	persist := time.NewTicker(time.Minute)
	defer persist.Stop()
	for {
		select {
		case <-e.stop:
			return
		case <-persist.C:
			var retry []*Active
			e.mu.Lock()
			for _, a := range e.active {
				e.persistStats(a)
				if a.unresolved > 0 {
					retry = append(retry, a)
				}
			}
			e.mu.Unlock()
			// Tracker names that did not resolve get another try.
			for _, a := range retry {
				e.retrack(a)
			}
		case <-tick.C:
			e.sample()
			e.resumeWrites()
			e.reap()
		}
	}
}

func (e *Engine) sample() {
	now := time.Now()
	var down, up int64
	e.mu.Lock()
	for _, a := range e.active {
		ts := a.t.Stats()
		u, d := ts.BytesWrittenData.Int64(), ts.BytesReadUsefulData.Int64()
		dt := now.Sub(a.lastSample).Seconds()
		if dt > 0 {
			a.downSpeed.Store(int64(float64(d-a.lastDown) / dt))
			a.upSpeed.Store(int64(float64(u-a.lastUp) / dt))
		}
		a.lastUp, a.lastDown, a.lastSample = u, d, now
		down += a.downSpeed.Load()
		up += a.upSpeed.Load()
	}
	e.mu.Unlock()
	e.downSpeed.Store(down)
	e.upSpeed.Store(up)
	if e.streams.Load() > 0 && e.conf().SeedLimitWhileStreaming > 0 {
		e.seedLimiter.SetLimit(limitOf(e.conf().SeedLimitWhileStreaming))
	} else {
		e.seedLimiter.SetLimit(limitOf(0))
	}
}

// keepReason says why a loaded torrent without readers stays loaded, or "" when it can go.
func (e *Engine) keepReason(a *Active, rec *store.Record, now time.Time) string {
	if a.readers > 0 {
		return "streaming"
	}
	if a.t.Info() == nil {
		if now.Sub(a.loadedAt) < e.conf().MetadataTimeout+time.Minute {
			return "metadata"
		}
		return ""
	}
	idleSince := a.lastReader
	if idleSince.IsZero() {
		idleSince = a.loadedAt
	}
	if now.Sub(idleSince) < e.linger {
		return "linger"
	}
	if e.seedOwed(a, rec, now) {
		return "seeding"
	}
	return ""
}

// seedOwed: the torrent was watched and its policy has not run out (ratio below target, deadline
// ahead).
func (e *Engine) seedOwed(a *Active, rec *store.Record, now time.Time) bool {
	if rec == nil || rec.SeedUntil == 0 || now.Unix() >= rec.SeedUntil {
		return false
	}
	ratio, d := e.seedPolicy(rec)
	if d <= 0 {
		return false
	}
	if e.cache.TorrentBytes(a.hash) == 0 {
		return false
	}
	ts := a.t.Stats()
	up := rec.Uploaded + ts.BytesWrittenData.Int64() - a.persistedUp
	down := rec.Downloaded + ts.BytesReadUsefulData.Int64() - a.persistedDown
	if ratio == 0 || down <= 0 {
		// Time-only rule, or nothing downloaded ever (no ratio to reach): seed until the deadline.
		return true
	}
	return float64(up)/float64(down) < ratio
}

// seedPolicy is the target ratio and the seeding time after the last reader for a torrent: the
// first rule whose tracker host matches one of its trackers, else the defaults. Ratio 0 seeds for
// the time only, everywhere; seeding.enabled=false (or a zero time) turns seeding off.
func (e *Engine) seedPolicy(rec *store.Record) (ratio float64, d time.Duration) {
	c := e.conf()
	if !c.SeedEnabled {
		return 0, 0
	}
	if rule, ok := e.seedRule(rec); ok {
		return rule.Ratio, time.Duration(rule.Hours * float64(time.Hour))
	}
	return c.SeedRatio, c.SeedTime
}

// seedRule is the first seeding rule whose tracker host matches one of the torrent's trackers (a
// rule with hours 0 turns seeding off for that host).
func (e *Engine) seedRule(rec *store.Record) (config.SeedRule, bool) {
	if rec == nil {
		return config.SeedRule{}, false
	}
	for _, rule := range e.conf().SeedRules {
		if rule.TrackerHost == "" {
			continue
		}
		for _, tier := range rec.Trackers {
			for _, tr := range tier {
				if hostMatches(tr, rule.TrackerHost) {
					return rule, true
				}
			}
		}
	}
	return config.SeedRule{}, false
}

func hostMatches(trackerURL, host string) bool {
	u, err := url.Parse(trackerURL)
	if err != nil {
		return false
	}
	h := strings.ToLower(u.Hostname())
	host = strings.ToLower(strings.TrimPrefix(host, "."))
	return h == host || strings.HasSuffix(h, "."+host)
}

func (e *Engine) reap() {
	now := time.Now()
	type seeder struct {
		a          *Active
		until      int64
		incomplete bool
		// Owed seeding by a tracker rule with hours > 0 (hit-and-run hosts): no limit stops it.
		ruled bool
	}
	var drop []*Active
	var reasons []string
	var seeders []seeder
	e.mu.Lock()
	for _, a := range e.active {
		rec := e.metaLocked(a.hashStr)
		why := e.keepReason(a, rec, now)
		switch why {
		case "":
			drop = append(drop, a)
			if a.seedOnly {
				reasons = append(reasons, "seed-done")
			} else {
				reasons = append(reasons, "idle")
			}
		case "seeding":
			if !a.seedOnly {
				a.seedOnly = true
				a.t.SetRateLimiters(nil, e.seedLimiter)
				ratio, _ := e.seedPolicy(rec)
				e.log.Info("torrent seeding after viewing", "hash", a.hashStr, "until", time.Unix(rec.SeedUntil, 0).UTC().Format(time.RFC3339),
					"target_ratio", ratio)
			}
			// What it seeds stays on disk while it seeds (unless the budget cannot hold it).
			if a.seedPin == nil || a.seedPinRank != rec.SeedUntil {
				if a.seedPin != nil {
					a.seedPin.Release()
				}
				a.seedPin = e.cache.ProtectSoft(a.hash, rec.SeedUntil)
				a.seedPin.Set([2]int{0, a.t.NumPieces()})
				a.seedPinRank = rec.SeedUntil
			}
			// A torrent owed seeding by a tracker rule (hit-and-run hosts) is exempt from the limit
			// on incomplete seeders: stopping it early is what the rule is there to prevent.
			rule, ruled := e.seedRule(rec)
			ruled = ruled && rule.Hours > 0
			seeders = append(seeders, seeder{a, rec.SeedUntil, a.t.BytesMissing() > 0, ruled})
		}
		if why != "seeding" && a.seedPin != nil {
			a.seedPin.Release()
			a.seedPin = nil
		}
	}
	// Too many seeding: the ones whose deadline is nearest stop first (see seedLimits).
	sort.Slice(seeders, func(i, j int) bool { return seeders[i].until > seeders[j].until })
	c := e.conf()
	cands := make([]seedCand, len(seeders))
	for i, sd := range seeders {
		cands[i] = seedCand{incomplete: sd.incomplete, ruled: sd.ruled}
	}
	keep, why, ruled := seedLimits(cands, c.SeedMaxActive, c.SeedMaxIncomplete)
	for i, sd := range seeders {
		if !keep[i] {
			drop = append(drop, sd.a)
			reasons = append(reasons, why[i])
		}
	}
	if c.SeedMaxActive > 0 && ruled > c.SeedMaxActive && now.Sub(e.ruledWarnAt) > 10*time.Minute {
		e.ruledWarnAt = now
		e.log.Warn("more torrents owed seeding by tracker rules than seeding.max_active; none is stopped early",
			"owed", ruled, "max_active", c.SeedMaxActive)
	}
	for _, a := range drop {
		delete(e.active, a.hash)
		e.persistStats(a)
		if a.seedPin != nil {
			a.seedPin.Release()
			a.seedPin = nil
		}
	}
	e.mu.Unlock()
	for i, a := range drop {
		e.dropActive(a, reasons[i])
	}
}

// seedCand is a seeding torrent as the limits see it.
type seedCand struct {
	// Not complete: still leeching in the trackers' eyes.
	incomplete bool
	// Owed seeding by a tracker rule with hours > 0 (hit-and-run hosts).
	ruled bool
}

// seedLimits decides which seeders stay, given in order of preference (farthest deadline first).
// Rule-owed ones stay always and take their slots first (stopping them early is what the rule is
// there to prevent); the others fill what is left: within seeding.max_incomplete for incomplete
// ones and seeding.max_active overall. The live limits (reap) and the resumption after a restart
// use the same rule.
func seedLimits(cands []seedCand, maxActive, maxIncomplete int) (keep []bool, reason []string, ruled int) {
	keep, reason = make([]bool, len(cands)), make([]string, len(cands))
	for i, c := range cands {
		if c.ruled {
			keep[i] = true
			ruled++
		}
	}
	kept, incomplete := ruled, 0
	for i, c := range cands {
		switch {
		case c.ruled:
		case c.incomplete && maxIncomplete > 0 && incomplete >= maxIncomplete:
			reason[i] = "seed-limit-incomplete"
		case maxActive > 0 && kept >= maxActive:
			reason[i] = "seed-limit"
		default:
			keep[i] = true
			kept++
			if c.incomplete {
				incomplete++
			}
		}
	}
	return keep, reason, ruled
}

// resumeSeeding loads the torrents whose seeding policy was cut short by a restart, within the
// same limits as live seeding (rule-owed torrents always, the others by the nearest deadline last).
func (e *Engine) resumeSeeding() {
	now := time.Now().Unix()
	type resume struct {
		h     metainfo.Hash
		until int64
		seedCand
	}
	var list []resume
	for _, r := range e.store.List() {
		if r.SeedUntil <= now || !r.HasInfo {
			continue
		}
		h, ok := ParseHash(r.Hash)
		if !ok {
			continue
		}
		have := e.cache.TorrentBytes(h)
		if have == 0 {
			continue
		}
		ratio, d := e.seedPolicy(&r)
		if d <= 0 || (ratio > 0 && r.Downloaded > 0 && float64(r.Uploaded)/float64(r.Downloaded) >= ratio) {
			continue
		}
		rule, ruled := e.seedRule(&r)
		list = append(list, resume{h, r.SeedUntil, seedCand{
			incomplete: r.Size > 0 && have < r.Size,
			ruled:      ruled && rule.Hours > 0,
		}})
	}
	sort.Slice(list, func(i, j int) bool { return list[i].until > list[j].until })
	cands := make([]seedCand, len(list))
	for i, x := range list {
		cands[i] = x.seedCand
	}
	c := e.conf()
	keep, _, ruled := seedLimits(cands, c.SeedMaxActive, c.SeedMaxIncomplete)
	n, skipped := 0, 0
	for i, x := range list {
		if !keep[i] {
			skipped++
			continue
		}
		a, err := e.load(x.h, "seed-resume")
		if err != nil {
			continue
		}
		e.mu.Lock()
		a.watched = true
		a.lastReader = time.Now().Add(-e.linger)
		e.mu.Unlock()
		n++
	}
	if c.SeedMaxActive > 0 && ruled > c.SeedMaxActive {
		e.log.Warn("more torrents owed seeding by tracker rules than seeding.max_active; all of them resume",
			"owed", ruled, "max_active", c.SeedMaxActive)
	}
	if n > 0 || skipped > 0 {
		e.log.Info("seeding resumed after restart", "torrents", n, "over_limits", skipped)
	}
}

func (e *Engine) counts() (loaded, seeding int) {
	e.mu.Lock()
	defer e.mu.Unlock()
	for _, a := range e.active {
		loaded++
		if a.seedOnly {
			seeding++
		}
	}
	return
}
