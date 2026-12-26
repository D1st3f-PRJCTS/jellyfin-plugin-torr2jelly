package engine

import (
	"crypto/sha1"
	"errors"
	"os"
	"path/filepath"
	"sort"
	"strconv"
	"sync"
	"time"

	"github.com/anacrolix/torrent/metainfo"
)

// CacheImportStatus is the progress of importing TorrServer's piece cache.
type CacheImportStatus struct {
	State         string `json:"state"` // idle, running, done, failed
	TorrentsDone  int    `json:"torrents_done"`
	TorrentsTotal int    `json:"torrents_total"`
	PiecesOK      int64  `json:"pieces_ok"`
	PiecesBad     int64  `json:"pieces_bad"`
	PiecesSkipped int64  `json:"pieces_skipped"`
	BytesImported int64  `json:"bytes_imported"`
	StoppedBy     string `json:"stopped_by,omitempty"` // budget, when the cache was full
	Error         string `json:"error,omitempty"`
	StartedAt     string `json:"started_at,omitempty"`
	FinishedAt    string `json:"finished_at,omitempty"`
}

type cacheImport struct {
	mu sync.Mutex
	st CacheImportStatus
}

var ErrImportRunning = errors.New("an import is already running")

func (e *Engine) CacheImportStatus() CacheImportStatus {
	e.ci.mu.Lock()
	defer e.ci.mu.Unlock()
	st := e.ci.st
	if st.State == "" {
		st.State = "idle"
	}
	return st
}

// ImportTorrServerCache copies pieces from a TorrServer cache directory (<dir>/<hash>/<index>, one
// file per piece) into the cache, in the background. Only torrents the engine knows with their info
// are considered (all of them, or those in hashes); a file is taken only if it has the full piece
// length and its SHA-1 matches. The freshest files go first, until the budget or the free-space
// floor is reached. The source is only read.
func (e *Engine) ImportTorrServerCache(dir string, hashes []string) error {
	if !filepath.IsAbs(dir) {
		return errors.New("path must be absolute")
	}
	if fi, err := os.Stat(dir); err != nil || !fi.IsDir() {
		return errors.New("path is not a readable directory")
	}
	e.ci.mu.Lock()
	if e.ci.st.State == "running" {
		e.ci.mu.Unlock()
		return ErrImportRunning
	}
	e.ci.st = CacheImportStatus{State: "running", StartedAt: time.Now().UTC().Format(time.RFC3339)}
	e.ci.mu.Unlock()
	want := map[string]bool{}
	for _, h := range hashes {
		if x, ok := ParseHash(h); ok {
			want[x.HexString()] = true
		}
	}
	e.goBg(func() { e.runCacheImport(dir, want) })
	return nil
}

type importFile struct {
	hash  metainfo.Hash
	info  *metainfo.Info
	idx   int
	path  string
	mtime time.Time
}

func (e *Engine) runCacheImport(dir string, want map[string]bool) {
	update := func(f func(*CacheImportStatus)) {
		e.ci.mu.Lock()
		f(&e.ci.st)
		e.ci.mu.Unlock()
	}
	finish := func(state, errText string) {
		update(func(s *CacheImportStatus) {
			s.State, s.Error = state, errText
			s.FinishedAt = time.Now().UTC().Format(time.RFC3339)
		})
		st := e.CacheImportStatus()
		e.log.Info("TorrServer cache import finished", "state", st.State, "pieces_ok", st.PiecesOK, "pieces_bad", st.PiecesBad,
			"bytes", st.BytesImported, "stopped_by", st.StoppedBy, "err", st.Error)
	}
	entries, err := os.ReadDir(dir)
	if err != nil {
		finish("failed", err.Error())
		return
	}
	var files []importFile
	torrents := map[metainfo.Hash]bool{}
	for _, ent := range entries {
		h, ok := ParseHash(ent.Name())
		if !ok || !ent.IsDir() || (len(want) > 0 && !want[h.HexString()]) {
			continue
		}
		e.mu.Lock()
		_, ib, _ := e.recordLocked(h.HexString())
		e.mu.Unlock()
		if len(ib) == 0 {
			continue
		}
		var info metainfo.Info
		if decodeInfo(ib, &info) != nil {
			continue
		}
		pieces, err := os.ReadDir(filepath.Join(dir, ent.Name()))
		if err != nil {
			continue
		}
		for _, pe := range pieces {
			idx, err := strconv.Atoi(pe.Name())
			if err != nil || idx < 0 || idx >= info.NumPieces() {
				continue
			}
			fi, err := pe.Info()
			if err != nil || !fi.Mode().IsRegular() || fi.Size() != info.Piece(idx).Length() {
				continue
			}
			files = append(files, importFile{h, &info, idx, filepath.Join(dir, ent.Name(), pe.Name()), fi.ModTime()})
			torrents[h] = true
		}
	}
	sort.Slice(files, func(i, j int) bool { return files[i].mtime.After(files[j].mtime) })
	update(func(s *CacheImportStatus) { s.TorrentsTotal = len(torrents) })
	e.log.Info("TorrServer cache import started", "dir", dir, "torrents", len(torrents), "candidate_pieces", len(files))

	done := map[metainfo.Hash]int{}
	left := map[metainfo.Hash]int{}
	for _, f := range files {
		left[f.hash]++
	}
	imported := map[metainfo.Hash][]int{}
	for _, f := range files {
		select {
		case <-e.stop:
			finish("failed", "engine stopped")
			return
		default:
		}
		n := f.info.Piece(f.idx).Length()
		if !e.cache.Room(n) {
			update(func(s *CacheImportStatus) { s.StoppedBy = "budget" })
			break
		}
		ok, bad := e.importOne(f)
		update(func(s *CacheImportStatus) {
			switch {
			case bad:
				s.PiecesBad++
			case ok:
				s.PiecesOK++
				s.BytesImported += n
			default:
				s.PiecesSkipped++
			}
		})
		if ok {
			imported[f.hash] = append(imported[f.hash], f.idx)
		}
		done[f.hash]++
		if done[f.hash] == left[f.hash] {
			update(func(s *CacheImportStatus) { s.TorrentsDone++ })
		}
	}
	// Loaded torrents learn of their new pieces.
	for h, idx := range imported {
		e.onPiecesGone(h, idx)
	}
	finish("done", "")
}

// importOne checks and copies one piece file. ok: imported; bad: the hash did not match.
func (e *Engine) importOne(f importFile) (ok, bad bool) {
	want := f.info.Piece(f.idx).V1Hash()
	if !want.Ok {
		return false, false
	}
	data, err := os.ReadFile(f.path)
	if err != nil {
		return false, false
	}
	sum := sha1.Sum(data)
	if sum != want.Value {
		return false, true
	}
	ok, err = e.cache.ImportPiece(f.hash, f.idx, data, f.mtime)
	if err != nil {
		e.log.Warn("importing piece", "hash", f.hash.HexString(), "piece", f.idx, "err", err)
	}
	return ok, false
}
