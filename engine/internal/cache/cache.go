// Package cache is the torrent data storage of the service: one file per piece under
// <dir>/<infohash>/<index>, written as <index>.part and renamed once the client has verified the
// piece.
//
// It keeps one disk budget for all torrents and a floor of free space on the file system, evicting
// the least recently used pieces of any torrent, never the pieces around an open stream.
//
// A piece found on disk at startup (or kept from an earlier session of the torrent) is trusted only
// after its SHA-1 has been checked, which happens on its first read: a file that is the right
// size but holds holes or garbage after a crash is deleted and downloaded again instead of being
// served to the player or uploaded to peers.
package cache

import (
	"crypto/sha1"
	"encoding/hex"
	"errors"
	"fmt"
	"io"
	"io/fs"
	"log/slog"
	"os"
	"path/filepath"
	"sort"
	"strconv"
	"strings"
	"sync"
	"sync/atomic"
	"time"

	"github.com/anacrolix/torrent/metainfo"
)

var (
	ErrDiskFull       = errors.New("cache: disk space floor reached and nothing can be evicted")
	ErrVerifyFailed   = errors.New("cache: piece failed hash check, deleted")
	errPieceMissing   = errors.New("cache: piece data missing")
	handleIdleTimeout = 30 * time.Second
	// The on-disk access time of a piece (its mtime) is refreshed at most this often.
	accessPersistInterval = time.Hour
)

type Options struct {
	Dir            string
	Budget         int64
	MinFreeBytes   int64
	MinFreePercent float64
	Logger         *slog.Logger
	// Called, without locks held, after pieces of a torrent lost their data (eviction or failed
	// verification), so a loaded torrent can resync its piece states.
	OnPiecesGone func(hash metainfo.Hash, pieces []int)
}

type Manager struct {
	opts Options
	log  *slog.Logger

	mu       sync.Mutex
	torrents map[metainfo.Hash]*Torrent
	protects map[*Protection]struct{}

	used     atomic.Int64
	budget   atomic.Int64
	minFreeB atomic.Int64
	minFreeP atomic.Uint64 // float64 bits

	diskFree         atomic.Int64
	diskTotal        atomic.Int64
	writtenSinceStat atomic.Int64

	evictedBytes  atomic.Int64
	evictedPieces atomic.Int64
	evictPasses   atomic.Int64
	verifiedOK    atomic.Int64
	verifyFailed  atomic.Int64
	writeRefused  atomic.Int64

	hmu     sync.Mutex
	handles map[*piece]struct{}

	kick    chan struct{}
	stop    chan struct{}
	done    chan struct{}
	started atomic.Bool
}

func New(o Options) (*Manager, error) {
	if o.Logger == nil {
		o.Logger = slog.Default()
	}
	if err := os.MkdirAll(o.Dir, 0o755); err != nil {
		return nil, err
	}
	m := &Manager{
		opts:     o,
		log:      o.Logger,
		torrents: map[metainfo.Hash]*Torrent{},
		protects: map[*Protection]struct{}{},
		handles:  map[*piece]struct{}{},
		kick:     make(chan struct{}, 1),
		stop:     make(chan struct{}),
		done:     make(chan struct{}),
	}
	m.budget.Store(o.Budget)
	m.SetMinFree(o.MinFreeBytes, o.MinFreePercent)
	m.statDisk()
	return m, nil
}

// Scan reads what is on disk. Directories of torrents for which known returns false are deleted,
// as are leftover .part files. Call it once, before Start and before any torrent is opened.
func (m *Manager) Scan(known func(metainfo.Hash) bool) error {
	entries, err := os.ReadDir(m.opts.Dir)
	if err != nil {
		return err
	}
	var orphans, pieces int
	var bytes int64
	for _, e := range entries {
		if !e.IsDir() {
			continue
		}
		h, ok := parseHash(e.Name())
		if !ok {
			continue
		}
		dir := filepath.Join(m.opts.Dir, e.Name())
		if !known(h) {
			if err := os.RemoveAll(dir); err != nil {
				m.log.Warn("cache: removing orphaned torrent data", "hash", e.Name(), "err", err)
			} else {
				orphans++
			}
			continue
		}
		t := m.torrent(h)
		files, err := os.ReadDir(dir)
		if err != nil {
			m.log.Warn("cache: reading torrent dir", "hash", e.Name(), "err", err)
			continue
		}
		for _, f := range files {
			name := f.Name()
			if strings.HasSuffix(name, ".part") || strings.HasPrefix(name, ".import-") {
				os.Remove(filepath.Join(dir, name))
				continue
			}
			idx, err := strconv.Atoi(name)
			if err != nil || idx < 0 {
				continue
			}
			fi, err := f.Info()
			if err != nil || !fi.Mode().IsRegular() {
				continue
			}
			p := &piece{idx: idx, length: fi.Size(), complete: true}
			p.access.Store(fi.ModTime().UnixNano())
			p.persisted = fi.ModTime().UnixNano()
			t.pieces[idx] = p
			t.used.Add(fi.Size())
			m.used.Add(fi.Size())
			pieces++
			bytes += fi.Size()
		}
	}
	m.log.Info("cache: scanned", "torrents", len(m.torrents), "pieces", pieces, "bytes", bytes, "orphans_removed", orphans)
	return nil
}

func (m *Manager) Start() {
	m.started.Store(true)
	go m.run()
}

func (m *Manager) Close() {
	close(m.stop)
	if m.started.Load() {
		<-m.done
	}
	m.mu.Lock()
	ts := make([]*Torrent, 0, len(m.torrents))
	for _, t := range m.torrents {
		ts = append(ts, t)
	}
	m.mu.Unlock()
	for _, t := range ts {
		t.closeHandles()
	}
}

func (m *Manager) SetBudget(n int64) {
	m.budget.Store(n)
	m.Kick()
}

func (m *Manager) SetMinFree(bytes int64, percent float64) {
	m.minFreeB.Store(bytes)
	m.minFreeP.Store(floatBits(percent))
	m.Kick()
}

func (m *Manager) Budget() int64       { return m.budget.Load() }
func (m *Manager) Used() int64         { return m.used.Load() }
func (m *Manager) DiskFree() int64     { return m.diskFree.Load() }
func (m *Manager) DiskTotal() int64    { return m.diskTotal.Load() }
func (m *Manager) EvictedBytes() int64 { return m.evictedBytes.Load() }
func (m *Manager) EvictedPieces() int64 {
	return m.evictedPieces.Load()
}
func (m *Manager) VerifiedOK() int64     { return m.verifiedOK.Load() }
func (m *Manager) VerifyFailed() int64   { return m.verifyFailed.Load() }
func (m *Manager) WritesRefused() int64  { return m.writeRefused.Load() }
func (m *Manager) EvictionPasses() int64 { return m.evictPasses.Load() }
func (m *Manager) OpenHandles() int {
	m.hmu.Lock()
	defer m.hmu.Unlock()
	return len(m.handles)
}

// MinFree is the effective floor of free space in bytes.
func (m *Manager) MinFree() int64 {
	b := m.minFreeB.Load()
	if p := floatFromBits(m.minFreeP.Load()); p > 0 {
		if pb := int64(float64(m.diskTotal.Load()) * p / 100); pb > b {
			b = pb
		}
	}
	return b
}

// TorrentBytes is how much data of the torrent is on disk.
func (m *Manager) TorrentBytes(h metainfo.Hash) int64 {
	m.mu.Lock()
	t := m.torrents[h]
	m.mu.Unlock()
	if t == nil {
		return 0
	}
	return t.used.Load()
}

// Remove deletes all data of the torrent. The torrent must not be open in the client.
func (m *Manager) Remove(h metainfo.Hash) error {
	m.mu.Lock()
	t := m.torrents[h]
	delete(m.torrents, h)
	m.mu.Unlock()
	if t != nil {
		t.closeHandles()
		m.used.Add(-t.used.Load())
	}
	return os.RemoveAll(filepath.Join(m.opts.Dir, h.HexString()))
}

// Touch records that a stream read the piece (the LRU order is by stream reads and writes, not by
// uploads to peers, so seeding does not keep old data warm at the expense of what is watched).
func (m *Manager) Touch(h metainfo.Hash, idx int) {
	m.mu.Lock()
	t := m.torrents[h]
	m.mu.Unlock()
	if t == nil {
		return
	}
	t.mu.Lock()
	p := t.pieces[idx]
	t.mu.Unlock()
	if p == nil {
		return
	}
	now := time.Now().UnixNano()
	p.access.Store(now)
	if now-atomic.LoadInt64(&p.persisted) > int64(accessPersistInterval) {
		atomic.StoreInt64(&p.persisted, now)
		go func() {
			ts := time.Unix(0, now)
			_ = os.Chtimes(t.finalPath(idx), ts, ts)
		}()
	}
}

func (m *Manager) Kick() {
	select {
	case m.kick <- struct{}{}:
	default:
	}
}

func (m *Manager) torrent(h metainfo.Hash) *Torrent {
	m.mu.Lock()
	defer m.mu.Unlock()
	t := m.torrents[h]
	if t == nil {
		t = &Torrent{m: m, hash: h, dir: filepath.Join(m.opts.Dir, h.HexString()), pieces: map[int]*piece{}}
		m.torrents[h] = t
	}
	return t
}

func (m *Manager) run() {
	defer close(m.done)
	tick := time.NewTicker(15 * time.Second)
	defer tick.Stop()
	for {
		select {
		case <-m.stop:
			return
		case <-m.kick:
		case <-tick.C:
			m.closeIdleHandles()
		}
		m.statDisk()
		m.evictIfNeeded()
	}
}

func (m *Manager) statDisk() {
	free, total, err := diskSpace(m.opts.Dir)
	if err != nil {
		return
	}
	m.diskFree.Store(free)
	m.diskTotal.Store(total)
	m.writtenSinceStat.Store(0)
}

// critical: writing now would take the file system below a quarter of the free-space floor, far
// below where eviction keeps it, so eviction cannot keep up (everything left is protected, or
// something else fills the disk). A zero floor never refuses.
func (m *Manager) critical() bool {
	floor := m.MinFree() / 4
	if floor <= 0 {
		return false
	}
	return m.diskFree.Load()-m.writtenSinceStat.Load() < floor
}

// Critical says whether piece writes are refused right now.
func (m *Manager) Critical() bool { return m.critical() }

func (m *Manager) afterWrite(n int64) {
	if m.writtenSinceStat.Add(n) > 256<<20 || m.used.Load() > m.budget.Load() {
		m.Kick()
	}
}

type candidate struct {
	t      *Torrent
	p      *piece
	access int64
	rank   int64
}

func (m *Manager) evictIfNeeded() {
	budget := m.budget.Load()
	used := m.used.Load()
	free := m.diskFree.Load()
	minFree := m.MinFree()
	var need int64
	if budget > 0 && used > budget {
		// Go a little below the budget so a stream does not trigger a pass per piece.
		need = used - budget + max(budget/200, 64<<20)
	}
	if free < minFree {
		need = max(need, minFree-free+(256<<20))
	}
	if need <= 0 {
		return
	}
	m.evictPasses.Add(1)
	m.mu.Lock()
	ts := make([]*Torrent, 0, len(m.torrents))
	for _, t := range m.torrents {
		ts = append(ts, t)
	}
	hard, soft := m.protectedSnapshot()
	m.mu.Unlock()

	var cands, softCands []candidate
	for _, t := range ts {
		hr, sr := hard[t.hash], soft[t.hash]
		t.mu.Lock()
		for idx, p := range t.pieces {
			// Completeness is checked by evict under the piece lock.
			if inRanges(hr, idx) {
				continue
			}
			if rank, ok := softRank(sr, idx); ok {
				softCands = append(softCands, candidate{t, p, p.access.Load(), rank})
				continue
			}
			cands = append(cands, candidate{t, p, p.access.Load(), 0})
		}
		t.mu.Unlock()
	}
	sort.Slice(cands, func(i, j int) bool { return cands[i].access < cands[j].access })
	sort.Slice(softCands, func(i, j int) bool {
		if softCands[i].rank != softCands[j].rank {
			return softCands[i].rank < softCands[j].rank
		}
		return softCands[i].access < softCands[j].access
	})

	var freed, softFreed int64
	var count int
	gone := map[*Torrent][]int{}
	evictFrom := func(list []candidate, soft bool) {
		for _, c := range list {
			if freed >= need {
				return
			}
			n, ok := c.t.evict(c.p)
			if !ok {
				continue
			}
			freed += n
			if soft {
				softFreed += n
			}
			count++
			gone[c.t] = append(gone[c.t], c.p.idx)
		}
	}
	evictFrom(cands, false)
	evictFrom(softCands, true)
	if softFreed > 0 {
		m.log.Warn("cache: evicted pieces of seeding torrents, the budget does not hold them all", "bytes", softFreed)
	}
	m.evictedBytes.Add(freed)
	m.evictedPieces.Add(int64(count))
	m.statDisk()
	lvl := slog.LevelInfo
	if freed < need {
		lvl = slog.LevelWarn
	}
	m.log.Log(nil, lvl, "cache: eviction", "need", need, "freed", freed, "pieces", count, "torrents", len(gone),
		"used", m.used.Load(), "budget", budget, "disk_free", m.diskFree.Load(), "min_free", minFree, "candidates", len(cands))
	if m.opts.OnPiecesGone != nil {
		for t, idx := range gone {
			m.opts.OnPiecesGone(t.hash, idx)
		}
	}
}

func (m *Manager) closeIdleHandles() {
	cutoff := time.Now().Add(-handleIdleTimeout).UnixNano()
	m.hmu.Lock()
	ps := make([]*piece, 0, len(m.handles))
	for p := range m.handles {
		if p.lastUse.Load() < cutoff {
			ps = append(ps, p)
		}
	}
	m.hmu.Unlock()
	for _, p := range ps {
		if p.mu.TryLock() {
			m.closeHandle(p)
			p.mu.Unlock()
		}
	}
}

// closeHandle closes the piece's open file. The caller holds p.mu exclusively, or p.fmu and knows
// no reader uses the handle.
func (m *Manager) closeHandle(p *piece) {
	p.fmu.Lock()
	if p.f != nil {
		p.f.Close()
		p.f = nil
		m.hmu.Lock()
		delete(m.handles, p)
		m.hmu.Unlock()
	}
	p.fmu.Unlock()
}

// Torrent is the cache of one torrent.
type Torrent struct {
	m    *Manager
	hash metainfo.Hash
	dir  string

	mu     sync.Mutex
	pieces map[int]*piece
	info   *metainfo.Info
	opened int

	used atomic.Int64
}

type piece struct {
	// Held shared for reads and writes of piece data, exclusively for state changes.
	mu       sync.RWMutex
	idx      int
	length   int64 // the piece's length when the info is known, else the size of the file found
	complete bool  // the final file exists
	verified bool  // its hash has been checked in this process
	part     atomic.Int64

	access    atomic.Int64 // unix nanoseconds of the last stream read or write
	persisted int64        // unix nanoseconds of the last mtime refresh (atomic)

	fmu     sync.Mutex
	f       *os.File
	fPart   bool
	lastUse atomic.Int64
}

func (t *Torrent) finalPath(idx int) string { return filepath.Join(t.dir, strconv.Itoa(idx)) }
func (t *Torrent) partPath(idx int) string  { return filepath.Join(t.dir, strconv.Itoa(idx)+".part") }

// open binds the torrent's info: files of pieces that do not exist in it or have the wrong size are
// deleted, and so are .part files (the client does not know which of their chunks are written).
func (t *Torrent) open(info *metainfo.Info) {
	t.mu.Lock()
	defer t.mu.Unlock()
	t.opened++
	t.info = info
	n := info.NumPieces()
	for idx, p := range t.pieces {
		want := int64(-1)
		if idx < n {
			want = info.Piece(idx).Length()
		}
		p.mu.Lock()
		if p.complete && p.length != want {
			t.m.closeHandle(p)
			os.Remove(t.finalPath(idx))
			t.used.Add(-p.length)
			t.m.used.Add(-p.length)
			p.complete, p.verified = false, false
		}
		if pb := p.part.Swap(0); pb > 0 {
			t.m.closeHandle(p)
			os.Remove(t.partPath(idx))
			t.used.Add(-pb)
			t.m.used.Add(-pb)
		}
		if want >= 0 {
			p.length = want
		}
		if !p.complete {
			delete(t.pieces, idx)
		}
		p.mu.Unlock()
	}
}

// close is called when the client closes the torrent's storage.
func (t *Torrent) close() {
	t.mu.Lock()
	t.opened--
	ps := make([]*piece, 0, len(t.pieces))
	for _, p := range t.pieces {
		ps = append(ps, p)
	}
	t.mu.Unlock()
	for _, p := range ps {
		p.mu.Lock()
		t.m.closeHandle(p)
		if pb := p.part.Swap(0); pb > 0 {
			os.Remove(t.partPath(p.idx))
			t.used.Add(-pb)
			t.m.used.Add(-pb)
		}
		p.mu.Unlock()
	}
	t.mu.Lock()
	for idx, p := range t.pieces {
		if !p.complete && p.part.Load() == 0 {
			delete(t.pieces, idx)
		}
	}
	t.mu.Unlock()
}

func (t *Torrent) closeHandles() {
	t.mu.Lock()
	ps := make([]*piece, 0, len(t.pieces))
	for _, p := range t.pieces {
		ps = append(ps, p)
	}
	t.mu.Unlock()
	for _, p := range ps {
		p.mu.Lock()
		t.m.closeHandle(p)
		p.mu.Unlock()
	}
}

func (t *Torrent) piece(idx int, length int64) *piece {
	t.mu.Lock()
	defer t.mu.Unlock()
	p := t.pieces[idx]
	if p == nil {
		p = &piece{idx: idx, length: length}
		t.pieces[idx] = p
	}
	return p
}

func (t *Torrent) lookup(idx int) *piece {
	t.mu.Lock()
	defer t.mu.Unlock()
	return t.pieces[idx]
}

// handle returns the open file of the piece, final or part. The caller holds p.mu (shared is
// enough: all holders of the shared lock want the same kind, as p.complete cannot change).
func (t *Torrent) handle(p *piece, part, create bool) (*os.File, error) {
	p.fmu.Lock()
	defer p.fmu.Unlock()
	p.lastUse.Store(time.Now().UnixNano())
	if p.f != nil && p.fPart == part {
		return p.f, nil
	}
	if p.f != nil {
		p.f.Close()
		p.f = nil
	}
	var f *os.File
	var err error
	if part {
		flags := os.O_RDWR
		if create {
			flags |= os.O_CREATE
			if err := os.MkdirAll(t.dir, 0o755); err != nil {
				return nil, err
			}
		}
		f, err = os.OpenFile(t.partPath(p.idx), flags, 0o644)
	} else {
		f, err = os.Open(t.finalPath(p.idx))
	}
	if err != nil {
		t.m.hmu.Lock()
		delete(t.m.handles, p)
		t.m.hmu.Unlock()
		return nil, err
	}
	p.f, p.fPart = f, part
	t.m.hmu.Lock()
	t.m.handles[p] = struct{}{}
	t.m.hmu.Unlock()
	return f, nil
}

// evict deletes a complete piece unless it is in use. Returns the bytes freed. Lock order is
// t.mu before p.mu everywhere, so the piece lock is never held while taking the torrent lock.
func (t *Torrent) evict(p *piece) (int64, bool) {
	if !p.mu.TryLock() {
		return 0, false
	}
	if !p.complete {
		p.mu.Unlock()
		return 0, false
	}
	t.m.closeHandle(p)
	if err := os.Remove(t.finalPath(p.idx)); err != nil && !errors.Is(err, fs.ErrNotExist) {
		p.mu.Unlock()
		t.m.log.Warn("cache: evicting piece", "hash", t.hash.HexString(), "piece", p.idx, "err", err)
		return 0, false
	}
	n := p.length
	p.complete, p.verified = false, false
	t.used.Add(-n)
	t.m.used.Add(-n)
	p.mu.Unlock()
	// Forget the piece only while the client does not have the torrent open: an open torrent may be
	// writing it again right now through the same object.
	t.mu.Lock()
	if t.opened == 0 && t.pieces[p.idx] == p && p.mu.TryLock() {
		if !p.complete && p.part.Load() == 0 {
			delete(t.pieces, p.idx)
		}
		p.mu.Unlock()
	}
	t.mu.Unlock()
	return n, true
}

// verify checks the hash of a complete piece that has not been checked in this process.
func (t *Torrent) verify(p *piece) error {
	t.mu.Lock()
	info := t.info
	t.mu.Unlock()
	p.mu.Lock()
	if !p.complete || p.verified {
		p.mu.Unlock()
		return nil
	}
	var want []byte
	if info != nil && p.idx < info.NumPieces() {
		if h := info.Piece(p.idx).V1Hash(); h.Ok {
			want = h.Value.Bytes()
		}
	}
	if want == nil {
		// v2-only piece, or no info: nothing to check against here.
		p.verified = true
		p.mu.Unlock()
		return nil
	}
	ok, err := t.hashMatches(p, want)
	if err == nil && ok {
		p.verified = true
		p.mu.Unlock()
		t.m.verifiedOK.Add(1)
		return nil
	}
	t.m.closeHandle(p)
	os.Remove(t.finalPath(p.idx))
	p.complete, p.verified = false, false
	t.used.Add(-p.length)
	t.m.used.Add(-p.length)
	p.mu.Unlock()
	t.m.verifyFailed.Add(1)
	t.m.log.Warn("cache: piece failed verification, deleted", "hash", t.hash.HexString(), "piece", p.idx, "err", err)
	if t.m.opts.OnPiecesGone != nil {
		go t.m.opts.OnPiecesGone(t.hash, []int{p.idx})
	}
	if err != nil {
		return fmt.Errorf("%w: %v", ErrVerifyFailed, err)
	}
	return ErrVerifyFailed
}

func (t *Torrent) hashMatches(p *piece, want []byte) (bool, error) {
	f, err := os.Open(t.finalPath(p.idx))
	if err != nil {
		return false, err
	}
	defer f.Close()
	h := sha1.New()
	n, err := io.Copy(h, f)
	if err != nil {
		return false, err
	}
	if n != p.length {
		return false, fmt.Errorf("size %d, want %d", n, p.length)
	}
	return string(h.Sum(nil)) == string(want), nil
}

// Protection keeps pieces of a torrent from eviction: while a stream needs them (hard: never
// evicted), or while the torrent seeds (soft: evicted only when everything else is gone, the
// lowest rank first).
type Protection struct {
	m      *Manager
	hash   metainfo.Hash
	soft   bool
	rank   int64
	mu     sync.Mutex
	ranges [][2]int // [begin, end) piece indexes
}

func (m *Manager) Protect(h metainfo.Hash) *Protection {
	p := &Protection{m: m, hash: h}
	m.mu.Lock()
	m.protects[p] = struct{}{}
	m.mu.Unlock()
	return p
}

// ProtectSoft keeps pieces unless the budget cannot be met otherwise; among soft protections the
// lowest rank goes first (the seeding window that ends first).
func (m *Manager) ProtectSoft(h metainfo.Hash, rank int64) *Protection {
	p := &Protection{m: m, hash: h, soft: true, rank: rank}
	m.mu.Lock()
	m.protects[p] = struct{}{}
	m.mu.Unlock()
	return p
}

// Set replaces the protected piece ranges, each [begin, end).
func (p *Protection) Set(ranges ...[2]int) {
	p.mu.Lock()
	p.ranges = append(p.ranges[:0], ranges...)
	p.mu.Unlock()
}

func (p *Protection) Release() {
	p.m.mu.Lock()
	delete(p.m.protects, p)
	p.m.mu.Unlock()
}

type softRange struct {
	r    [2]int
	rank int64
}

// protectedSnapshot is called with m.mu held.
func (m *Manager) protectedSnapshot() (hard map[metainfo.Hash][][2]int, soft map[metainfo.Hash][]softRange) {
	hard, soft = map[metainfo.Hash][][2]int{}, map[metainfo.Hash][]softRange{}
	for p := range m.protects {
		p.mu.Lock()
		if p.soft {
			for _, r := range p.ranges {
				soft[p.hash] = append(soft[p.hash], softRange{r, p.rank})
			}
		} else {
			hard[p.hash] = append(hard[p.hash], p.ranges...)
		}
		p.mu.Unlock()
	}
	return hard, soft
}

// softRank is the lowest rank of the soft ranges holding idx, and whether one does.
func softRank(rs []softRange, idx int) (int64, bool) {
	var rank int64
	found := false
	for _, r := range rs {
		if idx >= r.r[0] && idx < r.r[1] && (!found || r.rank < rank) {
			rank, found = r.rank, true
		}
	}
	return rank, found
}

func inRanges(rs [][2]int, idx int) bool {
	for _, r := range rs {
		if idx >= r[0] && idx < r[1] {
			return true
		}
	}
	return false
}

func parseHash(s string) (metainfo.Hash, bool) {
	var h metainfo.Hash
	if len(s) != 40 {
		return h, false
	}
	b, err := hex.DecodeString(s)
	if err != nil {
		return h, false
	}
	copy(h[:], b)
	return h, true
}

// ImportPiece stores verified piece data that came from elsewhere (another client's cache) as a
// complete piece, unless the piece is already on disk or being downloaded. accessed becomes its
// LRU time, so old imports are evicted first. The caller has checked the data's hash.
func (m *Manager) ImportPiece(h metainfo.Hash, idx int, data []byte, accessed time.Time) (bool, error) {
	t := m.torrent(h)
	p := t.piece(idx, int64(len(data)))
	p.mu.Lock()
	defer p.mu.Unlock()
	if p.complete || p.part.Load() > 0 {
		return false, nil
	}
	if err := os.MkdirAll(t.dir, 0o755); err != nil {
		return false, err
	}
	tmp, err := os.CreateTemp(t.dir, ".import-*")
	if err != nil {
		return false, err
	}
	_, err = tmp.Write(data)
	if cerr := tmp.Close(); err == nil {
		err = cerr
	}
	if err == nil {
		os.Chtimes(tmp.Name(), accessed, accessed)
		err = os.Rename(tmp.Name(), t.finalPath(idx))
	}
	if err != nil {
		os.Remove(tmp.Name())
		return false, err
	}
	n := int64(len(data))
	p.length = n
	p.complete, p.verified = true, true
	p.access.Store(accessed.UnixNano())
	atomic.StoreInt64(&p.persisted, accessed.UnixNano())
	t.used.Add(n)
	m.used.Add(n)
	m.writtenSinceStat.Add(n)
	return true, nil
}

// Room says whether n more bytes fit in the budget and above the free-space floor.
func (m *Manager) Room(n int64) bool {
	if b := m.budget.Load(); b > 0 && m.used.Load()+n > b {
		return false
	}
	return m.diskFree.Load()-m.writtenSinceStat.Load()-n >= m.MinFree()
}
