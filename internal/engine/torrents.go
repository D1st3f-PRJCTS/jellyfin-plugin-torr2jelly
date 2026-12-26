package engine

import (
	"bytes"
	"context"
	"encoding/base32"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"net/http"
	"net/url"
	"sort"
	"strings"
	"time"

	"github.com/anacrolix/torrent/metainfo"

	"t2j-stream/internal/compat"
	"t2j-stream/internal/store"
)

// Spec is a torrent to add: from a .torrent file (InfoBytes set) or a magnet link / bare hash.
type Spec struct {
	InfoHash    metainfo.Hash
	InfoBytes   []byte
	Trackers    [][]string
	DisplayName string
	Source      string
}

const maxTorrentFile = 32 << 20

// SpecFromTorrentFile reads a .torrent. Trackers keep their tiers.
func SpecFromTorrentFile(r io.Reader) (*Spec, error) {
	mi, err := metainfo.Load(io.LimitReader(r, maxTorrentFile))
	if err != nil {
		return nil, err
	}
	info, err := mi.UnmarshalInfo()
	if err != nil {
		return nil, err
	}
	trackers := mi.UpvertedAnnounceList()
	return &Spec{
		InfoHash:    mi.HashInfoBytes(),
		InfoBytes:   mi.InfoBytes,
		Trackers:    cleanTiers(trackers),
		DisplayName: info.BestName(),
		Source:      "file",
	}, nil
}

// SpecFromLink reads a magnet link, a bare info-hash (hex or base32) or an http(s) link to a
// .torrent file (a redirect to a magnet link is followed, as Prowlarr answers for magnet-only
// indexers).
func SpecFromLink(ctx context.Context, link string, ua string, client *http.Client) (*Spec, error) {
	link = strings.TrimSpace(strings.ReplaceAll(link, "&amp;", "&"))
	u, err := url.Parse(link)
	if err != nil {
		return nil, err
	}
	switch strings.ToLower(u.Scheme) {
	case "magnet":
		return specFromMagnet(link)
	case "http", "https":
		return specFromHTTP(ctx, link, ua, client)
	case "":
		h, ok := ParseHash(link)
		if !ok {
			return nil, fmt.Errorf("not a magnet link, info-hash or http(s) link")
		}
		return &Spec{InfoHash: h, Source: "hash"}, nil
	default:
		return nil, fmt.Errorf("unknown scheme %q", u.Scheme)
	}
}

func specFromMagnet(link string) (*Spec, error) {
	m, err := metainfo.ParseMagnetUri(link)
	if err != nil {
		return nil, err
	}
	var tiers [][]string
	for _, tr := range m.Trackers {
		tiers = append(tiers, []string{tr})
	}
	return &Spec{InfoHash: m.InfoHash, Trackers: cleanTiers(tiers), DisplayName: m.DisplayName, Source: "magnet"}, nil
}

func specFromHTTP(ctx context.Context, link, ua string, base *http.Client) (*Spec, error) {
	if base == nil {
		base = &http.Client{Timeout: 60 * time.Second}
	}
	cur := link
	for hop := 0; hop < 5; hop++ {
		req, err := http.NewRequestWithContext(ctx, http.MethodGet, cur, nil)
		if err != nil {
			return nil, err
		}
		if ua != "" {
			req.Header.Set("User-Agent", ua)
		}
		client := *base
		client.CheckRedirect = func(*http.Request, []*http.Request) error { return http.ErrUseLastResponse }
		resp, err := client.Do(req)
		if err != nil {
			return nil, err
		}
		if resp.StatusCode >= 300 && resp.StatusCode < 400 {
			loc := resp.Header.Get("Location")
			resp.Body.Close()
			if strings.HasPrefix(strings.ToLower(loc), "magnet:") {
				return specFromMagnet(loc)
			}
			next, err := resp.Request.URL.Parse(loc)
			if err != nil {
				return nil, err
			}
			cur = next.String()
			continue
		}
		defer resp.Body.Close()
		if resp.StatusCode != http.StatusOK {
			return nil, errors.New(resp.Status)
		}
		buf, err := io.ReadAll(io.LimitReader(resp.Body, maxTorrentFile))
		if err != nil {
			return nil, err
		}
		s, err := SpecFromTorrentFile(bytes.NewReader(buf))
		if err != nil {
			return nil, err
		}
		s.Source = "http"
		return s, nil
	}
	return nil, errors.New("too many redirects")
}

func cleanTiers(in [][]string) [][]string {
	seen := map[string]bool{}
	var out [][]string
	for _, tier := range in {
		var t []string
		for _, tr := range tier {
			tr = strings.TrimSpace(tr)
			if tr == "" || seen[tr] {
				continue
			}
			seen[tr] = true
			t = append(t, tr)
		}
		if len(t) > 0 {
			out = append(out, t)
		}
	}
	return out
}

// ParseHash reads a 40-character hex or 32-character base32 info-hash.
func ParseHash(s string) (metainfo.Hash, bool) {
	var h metainfo.Hash
	s = strings.TrimSpace(s)
	switch len(s) {
	case 40:
		return h, h.FromHexString(s) == nil
	case 32:
		n, err := base32.StdEncoding.Decode(h[:], []byte(strings.ToUpper(s)))
		return h, err == nil && n == 20
	}
	return h, false
}

// Meta is what a client may set on a torrent.
type Meta struct {
	Title, Poster, Category, Data string
	Save                          bool
}

// Add adds a torrent, or updates the metadata of one that exists, and returns its status. A torrent
// whose info is known is not loaded into the client (nothing to do until it is streamed); one
// added by magnet or hash is loaded until its info arrives.
func (e *Engine) Add(spec *Spec, meta Meta) (*compat.TorrentStatus, error) {
	if spec.InfoHash == (metainfo.Hash{}) {
		return nil, errors.New("missing info-hash")
	}
	hash := spec.InfoHash.HexString()
	var info *metainfo.Info
	if len(spec.InfoBytes) > 0 {
		var i metainfo.Info
		if err := decodeInfo(spec.InfoBytes, &i); err != nil {
			return nil, fmt.Errorf("bad info: %w", err)
		}
		info = &i
	}

	e.mu.Lock()
	rec, infoBytes, persisted := e.recordLocked(hash)
	isNew := rec == nil
	if isNew {
		rec = &store.Record{Hash: hash, Timestamp: time.Now().Unix(), Source: spec.Source}
	}
	if info == nil && len(infoBytes) > 0 {
		var i metainfo.Info
		if decodeInfo(infoBytes, &i) == nil {
			info = &i
		}
	}
	if len(spec.InfoBytes) > 0 && len(infoBytes) == 0 {
		infoBytes = spec.InfoBytes
	}
	// Trackers of a .torrent replace the stored ones (a re-download may carry a new passkey).
	// Magnet trackers are added, except to a private torrent: BEP 27 allows only the trackers of
	// its metainfo, so nothing else learns of the info-hash.
	switch {
	case len(spec.InfoBytes) > 0 && len(spec.Trackers) > 0:
		rec.Trackers = spec.Trackers
	case rec.Private || (info != nil && info.Private != nil && *info.Private && len(rec.Trackers) > 0):
		if len(spec.Trackers) > 0 {
			e.log.Info("private torrent: trackers of the link ignored", "hash", hash, "ignored", len(spec.Trackers))
		}
	default:
		rec.Trackers = cleanTiers(append(rec.Trackers, spec.Trackers...))
	}
	if spec.DisplayName != "" && rec.DisplayName == "" {
		rec.DisplayName = spec.DisplayName
	}
	if meta.Title != "" {
		rec.Title = meta.Title
	}
	if meta.Poster != "" {
		rec.Poster = meta.Poster
	}
	if meta.Category != "" {
		rec.Category = meta.Category
	}
	if meta.Data != "" {
		rec.Data = meta.Data
	}
	if info != nil {
		fillFromInfo(rec, info)
	}
	if rec.Title == "" {
		rec.Title = titleFallback(rec)
	}
	save := meta.Save || persisted
	e.mu.Unlock()

	if err := e.saveRecord(rec, infoBytes, save); err != nil {
		return nil, err
	}
	e.log.Info("torrent added", "hash", hash, "title", rec.Title, "new", isNew, "has_info", info != nil,
		"private", rec.Private, "trackers", countTrackers(rec.Trackers), "saved", save, "source", spec.Source)

	if info == nil {
		// Metadata comes from the swarm: load the torrent until it arrives.
		if _, err := e.load(spec.InfoHash, "metadata"); err != nil {
			return nil, err
		}
	}
	st := e.statusFiles(hash, true)
	if st == nil {
		return nil, ErrNotFound
	}
	if isNew {
		// What TorrServer answers right after adding.
		st.Stat = compat.StatAdded
		st.StatString = st.Stat.String()
	}
	return st, nil
}

func countTrackers(t [][]string) int {
	n := 0
	for _, tier := range t {
		n += len(tier)
	}
	return n
}

// fillFromInfo sets the fields derived from the info, and TorrServer's "data" with the files list
// when the record has no data of its own (AddTorrentDB does the same).
func fillFromInfo(rec *store.Record, info *metainfo.Info) {
	rec.Name = info.BestName()
	rec.Size = info.TotalLength()
	rec.Private = info.Private != nil && *info.Private
	if rec.Data == "" {
		var d compat.FilesData
		d.TorrServer.Files = compat.Stats(compat.Files(info))
		if buf, err := json.Marshal(d); err == nil {
			rec.Data = string(buf)
		}
	}
}

func titleFallback(rec *store.Record) string {
	if rec.DisplayName != "" {
		return rec.DisplayName
	}
	return rec.Name
}

// recordLocked finds a torrent's record and info bytes, persisted or ephemeral. e.mu is held.
func (e *Engine) recordLocked(hash string) (rec *store.Record, info []byte, persisted bool) {
	if r := e.store.Get(hash); r != nil {
		if r.HasInfo {
			info = e.store.InfoBytes(hash)
		}
		return r, info, true
	}
	if et := e.ephemeral[hash]; et != nil {
		r := et.rec
		return &r, et.info, false
	}
	return nil, nil, false
}

// metaLocked is recordLocked without the info bytes. e.mu is held.
func (e *Engine) metaLocked(hash string) *store.Record {
	if r := e.store.Get(hash); r != nil {
		return r
	}
	if et := e.ephemeral[hash]; et != nil {
		r := et.rec
		return &r
	}
	return nil
}

func (e *Engine) meta(hash string) *store.Record {
	e.mu.Lock()
	defer e.mu.Unlock()
	return e.metaLocked(hash)
}

func (e *Engine) saveRecord(rec *store.Record, info []byte, persist bool) error {
	if persist {
		e.mu.Lock()
		delete(e.ephemeral, rec.Hash)
		e.mu.Unlock()
		var ib []byte
		if len(info) > 0 {
			ib = info
		}
		return e.store.Put(rec, ib)
	}
	if len(info) > 0 {
		rec.HasInfo = true
	}
	e.mu.Lock()
	e.ephemeral[rec.Hash] = &ephemeralTorrent{rec: *rec, info: info}
	e.mu.Unlock()
	return nil
}

// updateRecord changes a record wherever it lives.
func (e *Engine) updateRecord(hash string, f func(*store.Record)) {
	if ok, err := e.store.Update(hash, f); ok {
		if err != nil {
			e.log.Error("saving torrent record", "hash", hash, "err", err)
		}
		return
	}
	e.mu.Lock()
	if et := e.ephemeral[hash]; et != nil {
		f(&et.rec)
	}
	e.mu.Unlock()
}

// Get returns the status of a torrent without loading it, or nil.
func (e *Engine) Get(hashStr string) *compat.TorrentStatus {
	h, ok := ParseHash(hashStr)
	if !ok {
		return nil
	}
	return e.statusFiles(h.HexString(), true)
}

// Set changes title, poster, category and data, as TorrServer's "set": an empty title becomes the
// torrent's name, poster and category are replaced even when empty, data only when not empty.
func (e *Engine) Set(hashStr string, meta Meta) {
	h, ok := ParseHash(hashStr)
	if !ok {
		return
	}
	e.updateRecord(h.HexString(), func(r *store.Record) {
		title := meta.Title
		if title == "" {
			title = r.Name
			if title == "" {
				title = r.Title
			}
		}
		r.Title = title
		r.Poster = meta.Poster
		r.Category = meta.Category
		if meta.Data != "" {
			r.Data = meta.Data
		}
	})
}

// Remove drops the torrent from the client (trackers get "stopped"), the database and the cache.
func (e *Engine) Remove(hashStr string) {
	h, ok := ParseHash(hashStr)
	if !ok {
		return
	}
	e.unloadHash(h, "removed")
	hash := h.HexString()
	if err := e.store.Delete(hash); err != nil {
		e.log.Error("removing torrent record", "hash", hash, "err", err)
	}
	e.mu.Lock()
	delete(e.ephemeral, hash)
	e.mu.Unlock()
	if err := e.cache.Remove(h); err != nil {
		e.log.Warn("removing torrent data", "hash", hash, "err", err)
	}
	e.log.Info("torrent removed", "hash", hash)
}

// Drop takes the torrent out of the client only.
func (e *Engine) Drop(hashStr string) {
	if h, ok := ParseHash(hashStr); ok {
		e.unloadHash(h, "dropped")
	}
}

// List returns all torrents, newest first (TorrServer's order: timestamp, then title, descending).
func (e *Engine) List() []compat.TorrentStatus {
	seen := map[string]bool{}
	var out []compat.TorrentStatus
	for _, r := range e.store.List() {
		seen[r.Hash] = true
		if st := e.status(r.Hash); st != nil {
			out = append(out, *st)
		}
	}
	e.mu.Lock()
	var extra []string
	for h := range e.ephemeral {
		if !seen[h] {
			extra = append(extra, h)
		}
	}
	e.mu.Unlock()
	for _, h := range extra {
		if st := e.status(h); st != nil {
			out = append(out, *st)
		}
	}
	sort.SliceStable(out, func(i, j int) bool {
		if out[i].Timestamp != out[j].Timestamp {
			return out[i].Timestamp > out[j].Timestamp
		}
		return out[i].Title > out[j].Title
	})
	return out
}

// status builds the TorrServer status of a torrent: live for a loaded one, from the record
// otherwise. Never loads anything. Stored torrents carry their files in "data", as in TorrServer's
// list.
func (e *Engine) status(hash string) *compat.TorrentStatus { return e.statusFiles(hash, false) }

// statusFiles is status, with file_stats also for a stored torrent whose info is known (TorrServer
// answers add, upload and get with an active torrent, which has them).
func (e *Engine) statusFiles(hash string, withFiles bool) *compat.TorrentStatus {
	h, _ := ParseHash(hash)
	e.mu.Lock()
	rec := e.metaLocked(hash)
	a := e.active[h]
	e.mu.Unlock()
	if rec == nil && a == nil {
		return nil
	}
	st := &compat.TorrentStatus{Hash: hash, Stat: compat.StatInDB}
	if rec != nil {
		st.Title = rec.Title
		st.Category = rec.Category
		st.Poster = rec.Poster
		st.Data = rec.Data
		st.Timestamp = rec.Timestamp
		st.TorrentSize = rec.Size
		st.LoadedSize = e.cache.TorrentBytes(h)
		st.Trackers = trackerStatus(rec.TrackerState)
	}
	if a != nil {
		e.fillLive(st, a)
	} else if (withFiles || st.Data == "") && rec != nil && rec.HasInfo {
		// No files in data (TorrServer would have none either): give them anyway, the plugin needs them.
		if files := e.files(hash); files != nil {
			st.FileStats = compat.Stats(files)
		}
	}
	st.StatString = st.Stat.String()
	return st
}

func (e *Engine) fillLive(st *compat.TorrentStatus, a *Active) {
	t := a.t
	st.Name = t.Name()
	if t.Info() == nil {
		st.Stat = compat.StatGettingInfo
	} else {
		st.Stat = compat.StatWorking
		st.TorrentSize = t.Length()
		st.LoadedSize = t.BytesCompleted()
		st.FileStats = compat.Stats(a.files)
	}
	ts := t.Stats()
	st.BytesWritten = ts.BytesWritten.Int64()
	st.BytesWrittenData = ts.BytesWrittenData.Int64()
	st.BytesRead = ts.BytesRead.Int64()
	st.BytesReadData = ts.BytesReadData.Int64()
	st.BytesReadUsefulData = ts.BytesReadUsefulData.Int64()
	st.ChunksWritten = ts.ChunksWritten.Int64()
	st.ChunksRead = ts.ChunksRead.Int64()
	st.ChunksReadUseful = ts.ChunksReadUseful.Int64()
	st.ChunksReadWasted = ts.ChunksReadWasted.Int64()
	st.PiecesDirtiedGood = ts.PiecesDirtiedGood.Int64()
	st.PiecesDirtiedBad = ts.PiecesDirtiedBad.Int64()
	st.TotalPeers = ts.TotalPeers
	st.PendingPeers = ts.PendingPeers
	st.ActivePeers = ts.ActivePeers
	st.ConnectedSeeders = ts.ConnectedSeeders
	st.HalfOpenPeers = ts.HalfOpenPeers
	st.DownloadSpeed = float64(a.downSpeed.Load())
	st.UploadSpeed = float64(a.upSpeed.Load())
}

// files returns the TorrServer-numbered files of a torrent with known info.
func (e *Engine) files(hash string) []compat.File {
	h, _ := ParseHash(hash)
	e.mu.Lock()
	if a := e.active[h]; a != nil && a.files != nil {
		f := a.files
		e.mu.Unlock()
		return f
	}
	_, info, _ := e.recordLocked(hash)
	e.mu.Unlock()
	if len(info) == 0 {
		return nil
	}
	var i metainfo.Info
	if decodeInfo(info, &i) != nil {
		return nil
	}
	return compat.Files(&i)
}
