package importer

import (
	"crypto/rand"
	"encoding/json"
	"path/filepath"
	"strings"
	"testing"

	"github.com/anacrolix/torrent/bencode"
	"github.com/anacrolix/torrent/metainfo"
	bolt "go.etcd.io/bbolt"

	"t2j-stream/internal/compat"
	"t2j-stream/internal/store"
)

type entry struct {
	key string
	val map[string]any
}

func mkInfo(t *testing.T, name string, files ...string) (metainfo.Info, []byte, metainfo.Hash) {
	t.Helper()
	pieces := make([]byte, 20)
	rand.Read(pieces)
	info := metainfo.Info{Name: name, PieceLength: 16384, Pieces: pieces}
	if len(files) == 0 {
		info.Length = 100
	} else {
		for _, f := range files {
			info.Files = append(info.Files, metainfo.FileInfo{Path: strings.Split(f, "/"), Length: 100})
		}
		info.Pieces = make([]byte, 20*((100*len(files)+16383)/16384))
		rand.Read(info.Pieces)
	}
	b, err := bencode.Marshal(info)
	if err != nil {
		t.Fatal(err)
	}
	return info, b, metainfo.HashBytes(b)
}

func writeDB(t *testing.T, entries ...entry) string {
	t.Helper()
	p := filepath.Join(t.TempDir(), "config.db")
	db, err := bolt.Open(p, 0o600, nil)
	if err != nil {
		t.Fatal(err)
	}
	defer db.Close()
	err = db.Update(func(tx *bolt.Tx) error {
		b, err := tx.CreateBucketIfNotExists([]byte("Torrents"))
		if err != nil {
			return err
		}
		for _, e := range entries {
			v, _ := json.Marshal(e.val)
			if err := b.Put([]byte(e.key), v); err != nil {
				return err
			}
		}
		return nil
	})
	if err != nil {
		t.Fatal(err)
	}
	return p
}

func newStore(t *testing.T) *store.Store {
	t.Helper()
	s, err := store.Open(t.TempDir())
	if err != nil {
		t.Fatal(err)
	}
	t.Cleanup(func() { s.Close() })
	return s
}

func TestImport(t *testing.T) {
	_, ib1, h1 := mkInfo(t, "Show", "Episode 10.mkv", "Episode 2.mkv")
	_, ib2, h2 := mkInfo(t, "Movie.mkv")
	_, ibBad, _ := mkInfo(t, "Other.mkv")
	_, _, hBadKey := mkInfo(t, "Mismatch.mkv")
	dataVerbatim := `{"TorrServer":{"Files":[{"id":7,"path":"custom","length":1}]}}`

	db := writeDB(t,
		entry{h1.HexString(), map[string]any{
			"Trackers":    [][]string{{"http://tracker.invalid/announce", "http://tracker.invalid/announce"}, {"http://tracker2.invalid/announce"}},
			"InfoHash":    strings.ToUpper(h1.HexString()),
			"InfoBytes":   ib1, // base64 by encoding/json
			"DisplayName": "Show display",
			"title":       "My Show", "category": "tv", "poster": "http://img.invalid/p.jpg",
			"data": dataVerbatim, "timestamp": 1700000000, "size": 12345,
		}},
		entry{h2.HexString(), map[string]any{ // no InfoHash field: the key is used; no data, no title
			"InfoBytes": ib2, "timestamp": 0,
		}},
		entry{"cc" + strings.Repeat("0", 38), map[string]any{ // hash does not match info bytes
			"InfoHash": hBadKey.HexString(), "InfoBytes": ibBad, "title": "bad",
		}},
		entry{"zz", map[string]any{"InfoHash": "not-hex"}},
	)
	st := newStore(t)
	res, err := FromTorrServerDB(db, st)
	if err != nil {
		t.Fatal(err)
	}
	if res.Imported != 2 || res.Updated != 0 || res.Skipped != 2 || len(res.Errors) != 2 {
		t.Fatalf("%+v", res)
	}
	var sawMismatch bool
	for _, e := range res.Errors {
		if strings.Contains(e, "do not match") {
			sawMismatch = true
		}
	}
	if !sawMismatch {
		t.Errorf("errors: %v", res.Errors)
	}
	if st.Has(hBadKey.HexString()) || st.Has("cc"+strings.Repeat("0", 38)) {
		t.Error("mismatched torrent imported")
	}

	r := st.Get(h1.HexString())
	if r == nil {
		t.Fatal("missing record")
	}
	if r.Data != dataVerbatim {
		t.Errorf("data not verbatim: %q", r.Data)
	}
	if r.Title != "My Show" || r.Category != "tv" || r.Poster != "http://img.invalid/p.jpg" || r.Timestamp != 1700000000 ||
		r.Size != 12345 || r.DisplayName != "Show display" || r.Name != "Show" || r.Source != "torrserver" || !r.HasInfo {
		t.Errorf("%+v", r)
	}
	if len(r.Trackers) != 2 || len(r.Trackers[0]) != 1 { // duplicate dropped
		t.Errorf("trackers %v", r.Trackers)
	}
	if string(st.InfoBytes(h1.HexString())) != string(ib1) {
		t.Error("info bytes")
	}

	r2 := st.Get(h2.HexString())
	if r2 == nil {
		t.Fatal("record 2")
	}
	if r2.Title != "Movie.mkv" || r2.Timestamp == 0 || r2.Size != 100 {
		t.Errorf("fallbacks: %+v", r2)
	}
	var fd compat.FilesData
	if err := json.Unmarshal([]byte(r2.Data), &fd); err != nil || len(fd.TorrServer.Files) != 1 || fd.TorrServer.Files[0].Id != 1 {
		t.Errorf("generated data %q %v", r2.Data, err)
	}

	// Second import: everything valid becomes "updated"; seeding stats survive.
	st.Update(h1.HexString(), func(r *store.Record) { r.Uploaded = 42 })
	res, err = FromTorrServerDB(db, st)
	if err != nil {
		t.Fatal(err)
	}
	if res.Imported != 0 || res.Updated != 2 || res.Skipped != 2 {
		t.Fatalf("second: %+v", res)
	}
	if st.Get(h1.HexString()).Uploaded != 42 {
		t.Error("uploaded total lost on re-import")
	}
}

func TestImportErrors(t *testing.T) {
	st := newStore(t)
	if _, err := FromTorrServerDB(filepath.Join(t.TempDir(), "missing.db"), st); err == nil {
		t.Error("missing file")
	}
	// bbolt file without a Torrents bucket
	p := filepath.Join(t.TempDir(), "x.db")
	db, _ := bolt.Open(p, 0o600, nil)
	db.Update(func(tx *bolt.Tx) error { _, err := tx.CreateBucket([]byte("Settings")); return err })
	db.Close()
	if _, err := FromTorrServerDB(p, st); err == nil || !strings.Contains(err.Error(), "Torrents") {
		t.Errorf("got %v", err)
	}
}

func TestImportWithoutInfoBytes(t *testing.T) {
	_, _, h := mkInfo(t, "Magnet only")
	db := writeDB(t, entry{h.HexString(), map[string]any{"InfoHash": h.HexString(), "DisplayName": "From magnet", "timestamp": 5}})
	st := newStore(t)
	res, err := FromTorrServerDB(db, st)
	if err != nil || res.Imported != 1 {
		t.Fatal(res, err)
	}
	r := st.Get(h.HexString())
	if r.HasInfo || r.Title != "From magnet" {
		t.Errorf("%+v", r)
	}
}
