package engine

import (
	"context"
	"fmt"
	"runtime/debug"
	"strings"

	"github.com/anacrolix/torrent/metainfo"

	"t2j-stream/internal/compat"
	"t2j-stream/internal/config"
	"t2j-stream/internal/store"
)

// AnacrolixVersion is the version of github.com/anacrolix/torrent in the build.
func AnacrolixVersion() string {
	if bi, ok := debug.ReadBuildInfo(); ok {
		for _, d := range bi.Deps {
			if d.Path == "github.com/anacrolix/torrent" {
				return d.Version
			}
		}
	}
	return "unknown"
}

// DefaultUserAgent is honest and short: trackers running UNIT3D refuse User-Agents longer than 64
// characters or containing words like "Mozilla" or "bot".
func DefaultUserAgent() string {
	ua := fmt.Sprintf("t2j-stream/%s anacrolix/%s", config.Version, AnacrolixVersion())
	if len(ua) > 64 {
		ua = ua[:64]
	}
	return ua
}

// HTTPUserAgent is the User-Agent of tracker requests, also used to fetch .torrent links.
func (e *Engine) HTTPUserAgent() string {
	if e.conf().UserAgent != "" {
		return e.conf().UserAgent
	}
	return DefaultUserAgent()
}

// ResetSettings is /settings "def": the defaults, applied without dropping anything.
func (e *Engine) ResetSettings() {
	s := e.defaultSettings()
	e.applyMappedSettings(s, true)
	e.mu.Lock()
	s.PeersListenPort = e.settings.PeersListenPort
	e.settings = s
	e.mu.Unlock()
	e.persistSettings()
}

// Save stores a torrent added without save_to_db, and applies non-empty metadata.
func (e *Engine) Save(h metainfo.Hash, meta Meta) {
	hash := h.HexString()
	e.mu.Lock()
	et := e.ephemeral[hash]
	e.mu.Unlock()
	if et != nil {
		rec := et.rec
		applyMeta(&rec, meta)
		if err := e.saveRecord(&rec, et.info, true); err != nil {
			e.log.Error("saving torrent", "hash", hash, "err", err)
		}
		return
	}
	e.updateRecord(hash, func(r *store.Record) { applyMeta(r, meta) })
}

func applyMeta(r *store.Record, m Meta) {
	if m.Title != "" {
		r.Title = m.Title
	}
	if m.Poster != "" {
		r.Poster = m.Poster
	}
	if m.Category != "" {
		r.Category = m.Category
	}
	if m.Data != "" {
		r.Data = m.Data
	}
}

// StoredFiles returns the numbered files of a torrent whose info is known, without loading it.
func (e *Engine) StoredFiles(hash string) []compat.File { return e.files(hash) }

// Timestamp of a torrent (Last-Modified of its files).
func (e *Engine) Timestamp(hash string) int64 {
	if r := e.meta(hash); r != nil {
		return r.Timestamp
	}
	return 0
}

// Preload asks for the start of a file ahead of playback (TorrServer's &preload).
func (e *Engine) Preload(a *Active, id int) {
	e.mu.Lock()
	files := a.files
	e.mu.Unlock()
	var f *compat.File
	for i := range files {
		if files[i].Id == id || len(files) == 1 {
			f = &files[i]
			break
		}
	}
	if f == nil || a.t.Info() == nil {
		return
	}
	tf := findTorrentFile(a.t, *f)
	if tf == nil {
		return
	}
	pl := a.t.Info().PieceLength
	n := min(e.conf().Readahead, tf.Length())
	if n <= 0 {
		return
	}
	a.t.DownloadPieces(int(tf.Offset()/pl), int((tf.Offset()+n-1)/pl)+1)
}

// trimSecret shortens a tracker URL for logs (passkeys live in the path or the query).
func trimSecret(u string) string {
	if i := strings.Index(u, "://"); i >= 0 {
		rest := u[i+3:]
		if j := strings.IndexByte(rest, '/'); j >= 0 {
			return u[:i+3+j] + "/…"
		}
	}
	return u
}

// SpecFromLink reads a magnet link, info-hash or .torrent link with the engine's User-Agent and
// link client.
func (e *Engine) SpecFromLink(ctx context.Context, link string) (*Spec, error) {
	return SpecFromLink(ctx, link, e.HTTPUserAgent(), e.linkClient())
}

// Streams is the number of open streams.
func (e *Engine) Streams() int64 { return e.streams.Load() }

// MaxStreams is the configured stream limit (0: none).
func (e *Engine) MaxStreams() int { return e.conf().MaxStreams }
