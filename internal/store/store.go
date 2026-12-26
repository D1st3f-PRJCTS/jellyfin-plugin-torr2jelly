// Package store persists the torrent list and the settings in a bbolt database.
//
// Records are kept in memory without their info bytes (which can be large) and written through to
// the database on every change; the info bytes are read from the database when a torrent is
// loaded into the client.
package store

import (
	"encoding/json"
	"errors"
	"fmt"
	"os"
	"path/filepath"
	"sort"
	"sync"
	"time"

	bolt "go.etcd.io/bbolt"
)

var (
	bucketTorrents = []byte("torrents")
	bucketInfo     = []byte("info")
	bucketMeta     = []byte("meta")
	keySettings    = []byte("settings")
)

// Record is what the service keeps about a torrent: the fields TorrServer keeps in its database
// (title, category, poster, data, timestamp, size, trackers, info) plus seeding statistics.
type Record struct {
	Hash        string     `json:"hash"`
	Title       string     `json:"title,omitempty"`
	Category    string     `json:"category,omitempty"`
	Poster      string     `json:"poster,omitempty"`
	Data        string     `json:"data,omitempty"`
	Timestamp   int64      `json:"timestamp,omitempty"`
	Size        int64      `json:"size,omitempty"`
	Name        string     `json:"name,omitempty"`
	DisplayName string     `json:"display_name,omitempty"`
	Trackers    [][]string `json:"trackers,omitempty"`
	Private     bool       `json:"private,omitempty"`
	HasInfo     bool       `json:"has_info,omitempty"`
	Source      string     `json:"source,omitempty"`

	// Totals over every session of the torrent, bytes of piece data.
	Uploaded   int64 `json:"uploaded,omitempty"`
	Downloaded int64 `json:"downloaded,omitempty"`
	// Unix time of the last reader that went away.
	LastWatched int64 `json:"last_watched,omitempty"`
	// Unix time the seeding policy runs out (0: no seeding owed).
	SeedUntil int64 `json:"seed_until,omitempty"`

	// What the trackers answered to the last probe (one-off announce of a stored torrent), and
	// when it ran (unix seconds; 0: never).
	TrackerState []TrackerState `json:"tracker_state,omitempty"`
	ProbedAt     int64          `json:"probed_at,omitempty"`
}

// TrackerState is the last probe of one tracker of a torrent.
type TrackerState struct {
	// Host name of the tracker (never the URL: it may carry a passkey) and its tier.
	Host string `json:"host"`
	Tier int    `json:"tier"`
	// Nth tracker on the same host in the same tier (0 for nearly all), to tell them apart.
	Nth int `json:"nth,omitempty"`
	// OK: the tracker accepted the announce. Error: its failure reason, or what went wrong.
	OK    bool   `json:"ok"`
	Error string `json:"error,omitempty"`
	// Unix time of this probe; Fails: probes in a row that were not OK.
	At    int64 `json:"at"`
	Fails int   `json:"fails,omitempty"`
	// Swarm size from the last OK answer, and when that was (0: never).
	Seeders  int   `json:"seeders,omitempty"`
	Leechers int   `json:"leechers,omitempty"`
	LastOK   int64 `json:"last_ok,omitempty"`
}

type Store struct {
	db *bolt.DB
	mu sync.RWMutex
	m  map[string]*Record
}

func Open(dir string) (*Store, error) {
	if err := os.MkdirAll(dir, 0o755); err != nil {
		return nil, err
	}
	db, err := bolt.Open(filepath.Join(dir, "t2j-stream.db"), 0o600, &bolt.Options{Timeout: 5 * time.Second})
	if err != nil {
		return nil, fmt.Errorf("opening database: %w", err)
	}
	s := &Store{db: db, m: map[string]*Record{}}
	err = db.Update(func(tx *bolt.Tx) error {
		for _, b := range [][]byte{bucketTorrents, bucketInfo, bucketMeta} {
			if _, err := tx.CreateBucketIfNotExists(b); err != nil {
				return err
			}
		}
		return tx.Bucket(bucketTorrents).ForEach(func(k, v []byte) error {
			var r Record
			if err := json.Unmarshal(v, &r); err != nil {
				return fmt.Errorf("record %s: %w", k, err)
			}
			s.m[r.Hash] = &r
			return nil
		})
	})
	if err != nil {
		db.Close()
		return nil, err
	}
	return s, nil
}

func (s *Store) Close() error { return s.db.Close() }

// Get returns a copy of the record, or nil.
func (s *Store) Get(hash string) *Record {
	s.mu.RLock()
	defer s.mu.RUnlock()
	r := s.m[hash]
	if r == nil {
		return nil
	}
	c := *r
	return &c
}

func (s *Store) Has(hash string) bool {
	s.mu.RLock()
	defer s.mu.RUnlock()
	return s.m[hash] != nil
}

// List returns copies of all records, newest first.
func (s *Store) List() []Record {
	s.mu.RLock()
	out := make([]Record, 0, len(s.m))
	for _, r := range s.m {
		out = append(out, *r)
	}
	s.mu.RUnlock()
	sort.Slice(out, func(i, j int) bool { return out[i].Timestamp > out[j].Timestamp })
	return out
}

// Put writes the record. infoBytes is written too when not nil. Writes are serialised with the
// in-memory copy, so the database never ends up older than the map.
func (s *Store) Put(r *Record, infoBytes []byte) error {
	if r.Hash == "" {
		return errors.New("record without hash")
	}
	if infoBytes != nil {
		r.HasInfo = true
	}
	buf, err := json.Marshal(r)
	if err != nil {
		return err
	}
	s.mu.Lock()
	defer s.mu.Unlock()
	err = s.db.Update(func(tx *bolt.Tx) error {
		if infoBytes != nil {
			if err := tx.Bucket(bucketInfo).Put([]byte(r.Hash), infoBytes); err != nil {
				return err
			}
		}
		return tx.Bucket(bucketTorrents).Put([]byte(r.Hash), buf)
	})
	if err != nil {
		return err
	}
	c := *r
	s.m[r.Hash] = &c
	return nil
}

// Update changes a stored record: read, change and write happen under one lock and one
// transaction. It is a no-op returning false when the record does not exist.
func (s *Store) Update(hash string, f func(r *Record)) (bool, error) {
	s.mu.Lock()
	defer s.mu.Unlock()
	r := s.m[hash]
	if r == nil {
		return false, nil
	}
	c := *r
	f(&c)
	buf, err := json.Marshal(&c)
	if err != nil {
		return true, err
	}
	if err := s.db.Update(func(tx *bolt.Tx) error {
		return tx.Bucket(bucketTorrents).Put([]byte(hash), buf)
	}); err != nil {
		return true, err
	}
	s.m[hash] = &c
	return true, nil
}

func (s *Store) InfoBytes(hash string) []byte {
	var out []byte
	_ = s.db.View(func(tx *bolt.Tx) error {
		if v := tx.Bucket(bucketInfo).Get([]byte(hash)); v != nil {
			out = append([]byte(nil), v...)
		}
		return nil
	})
	return out
}

func (s *Store) Delete(hash string) error {
	s.mu.Lock()
	defer s.mu.Unlock()
	delete(s.m, hash)
	return s.db.Update(func(tx *bolt.Tx) error {
		if err := tx.Bucket(bucketInfo).Delete([]byte(hash)); err != nil {
			return err
		}
		return tx.Bucket(bucketTorrents).Delete([]byte(hash))
	})
}

// Meta reads a value of the meta bucket (one-time migrations and the like).
func (s *Store) Meta(key string) []byte {
	var out []byte
	_ = s.db.View(func(tx *bolt.Tx) error {
		if v := tx.Bucket(bucketMeta).Get([]byte(key)); v != nil {
			out = append([]byte(nil), v...)
		}
		return nil
	})
	return out
}

func (s *Store) PutMeta(key string, v []byte) error {
	return s.db.Update(func(tx *bolt.Tx) error { return tx.Bucket(bucketMeta).Put([]byte(key), v) })
}

// Settings returns the stored settings JSON, or nil.
func (s *Store) Settings() []byte {
	var out []byte
	_ = s.db.View(func(tx *bolt.Tx) error {
		if v := tx.Bucket(bucketMeta).Get(keySettings); v != nil {
			out = append([]byte(nil), v...)
		}
		return nil
	})
	return out
}

func (s *Store) PutSettings(buf []byte) error {
	return s.db.Update(func(tx *bolt.Tx) error {
		return tx.Bucket(bucketMeta).Put(keySettings, buf)
	})
}
