// Package importer reads the torrent list of a TorrServer database (config.db, bbolt, bucket
// "Torrents": one JSON TorrentDB per info-hash) into the service's store.
package importer

import (
	"encoding/json"
	"fmt"
	"strings"
	"time"

	"github.com/anacrolix/torrent/bencode"
	"github.com/anacrolix/torrent/metainfo"
	bolt "go.etcd.io/bbolt"

	"t2j-stream/internal/compat"
	"t2j-stream/internal/store"
)

// torrentDB is TorrServer's settings.TorrentDB: an embedded anacrolix TorrentSpec (InfoHash as hex,
// InfoBytes as base64) plus its own fields.
type torrentDB struct {
	Trackers    [][]string
	InfoHash    string
	InfoBytes   []byte
	DisplayName string

	Title     string `json:"title"`
	Category  string `json:"category"`
	Poster    string `json:"poster"`
	Data      string `json:"data"`
	Timestamp int64  `json:"timestamp"`
	Size      int64  `json:"size"`
}

type Result struct {
	Imported int      `json:"imported"`
	Updated  int      `json:"updated"`
	Skipped  int      `json:"skipped"`
	Errors   []string `json:"errors"`
	// Trackers dropped from private torrents (TorrServer's retrackers).
	PrivateTrackersDropped int `json:"private_trackers_dropped"`
}

// Options of an import.
type Options struct {
	// Content of TorrServer's trackers.txt, if there was one: those trackers are dropped from
	// private torrents too.
	TrackersTxt string
	// Called once per private torrent that had trackers dropped.
	OnDropped func(hash string, dropped []string)
}

// FromTorrServerDB imports every torrent of the database at path. Existing records keep their
// seeding statistics; TorrServer's fields replace theirs. "data" is copied as it is, so clients
// see the same files list and ids as before.
func FromTorrServerDB(path string, st *store.Store) (*Result, error) {
	return FromTorrServerDBOpts(path, st, Options{})
}

func FromTorrServerDBOpts(path string, st *store.Store, opts Options) (*Result, error) {
	db, err := bolt.Open(path, 0o400, &bolt.Options{ReadOnly: true, Timeout: 3 * time.Second})
	if err != nil {
		return nil, fmt.Errorf("opening TorrServer database (is TorrServer still running on it? use a copy): %w", err)
	}
	defer db.Close()
	res := &Result{Errors: []string{}}
	type item struct {
		key string
		val []byte
	}
	var items []item
	retr := NewRetrackers()
	retr.AddList(opts.TrackersTxt)
	err = db.View(func(tx *bolt.Tx) error {
		retr.addFromSettings(tx)
		b := tx.Bucket([]byte("Torrents"))
		if b == nil {
			return fmt.Errorf("no Torrents bucket")
		}
		return b.ForEach(func(k, v []byte) error {
			if v != nil {
				items = append(items, item{string(k), append([]byte(nil), v...)})
			}
			return nil
		})
	})
	if err != nil {
		return nil, err
	}
	for _, it := range items {
		if err := importOne(it.key, it.val, st, res, retr, opts.OnDropped); err != nil {
			res.Skipped++
			res.Errors = append(res.Errors, fmt.Sprintf("%s: %v", it.key, err))
		}
	}
	return res, nil
}

func importOne(key string, val []byte, st *store.Store, res *Result, retr Retrackers, onDropped func(string, []string)) error {
	var t torrentDB
	if err := json.Unmarshal(val, &t); err != nil {
		return err
	}
	var h metainfo.Hash
	hexHash := strings.ToLower(strings.TrimSpace(t.InfoHash))
	if hexHash == "" {
		hexHash = strings.ToLower(key)
	}
	if err := h.FromHexString(hexHash); err != nil {
		return fmt.Errorf("bad info-hash %q", hexHash)
	}
	hash := h.HexString()
	var info *metainfo.Info
	if len(t.InfoBytes) > 0 {
		if metainfo.HashBytes(t.InfoBytes) != h {
			return fmt.Errorf("info bytes do not match the info-hash")
		}
		var i metainfo.Info
		if err := bencode.Unmarshal(t.InfoBytes, &i); err != nil {
			return fmt.Errorf("bad info: %w", err)
		}
		info = &i
	}
	rec := st.Get(hash)
	updated := rec != nil
	if rec == nil {
		rec = &store.Record{Hash: hash, Source: "torrserver"}
	}
	rec.Title = t.Title
	rec.Category = t.Category
	rec.Poster = t.Poster
	rec.Data = t.Data
	rec.Timestamp = t.Timestamp
	if rec.Timestamp == 0 {
		rec.Timestamp = time.Now().Unix()
	}
	rec.Size = t.Size
	rec.DisplayName = t.DisplayName
	rec.Trackers = cleanTiers(t.Trackers)
	if info != nil {
		rec.Name = info.BestName()
		if rec.Size == 0 {
			rec.Size = info.TotalLength()
		}
		rec.Private = info.Private != nil && *info.Private
		if rec.Private {
			kept, dropped := retr.CleanPrivate(rec.Trackers)
			if len(dropped) > 0 {
				rec.Trackers = kept
				res.PrivateTrackersDropped += len(dropped)
				if onDropped != nil {
					onDropped(hash, dropped)
				}
			}
		}
		if rec.Data == "" {
			var d compat.FilesData
			d.TorrServer.Files = compat.Stats(compat.Files(info))
			if b, err := json.Marshal(d); err == nil {
				rec.Data = string(b)
			}
		}
	}
	if rec.Title == "" {
		rec.Title = rec.DisplayName
		if rec.Title == "" {
			rec.Title = rec.Name
		}
	}
	var ib []byte
	if info != nil {
		ib = t.InfoBytes
	}
	if err := st.Put(rec, ib); err != nil {
		return err
	}
	if updated {
		res.Updated++
	} else {
		res.Imported++
	}
	return nil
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
