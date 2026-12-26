package store

import (
	"reflect"
	"testing"
)

func TestPutGetUpdateDelete(t *testing.T) {
	dir := t.TempDir()
	s, err := Open(dir)
	if err != nil {
		t.Fatal(err)
	}
	if s.Get("aa") != nil || s.Has("aa") {
		t.Fatal("empty store")
	}
	if err := s.Put(&Record{}, nil); err == nil {
		t.Fatal("record without hash must be refused")
	}
	r := &Record{Hash: "aa", Title: "Show/Episode 1", Timestamp: 10, Trackers: [][]string{{"http://tracker.invalid/announce"}}}
	if err := s.Put(r, []byte("info-bytes")); err != nil {
		t.Fatal(err)
	}
	if !r.HasInfo {
		t.Error("HasInfo not set by Put with info")
	}
	if got := s.Get("aa"); got == nil || !reflect.DeepEqual(*got, *r) {
		t.Fatalf("got %+v", got)
	}
	if string(s.InfoBytes("aa")) != "info-bytes" || s.InfoBytes("zz") != nil {
		t.Error("info bytes")
	}
	// Get returns a copy
	c := s.Get("aa")
	c.Title = "changed"
	if s.Get("aa").Title != "Show/Episode 1" {
		t.Error("Get must return a copy")
	}
	// Put without info keeps the stored info
	if err := s.Put(&Record{Hash: "bb", Timestamp: 20}, nil); err != nil {
		t.Fatal(err)
	}
	if s.Get("bb").HasInfo {
		t.Error("bb has no info")
	}
	// List newest first
	l := s.List()
	if len(l) != 2 || l[0].Hash != "bb" || l[1].Hash != "aa" {
		t.Fatalf("list %+v", l)
	}
	// Update
	ok, err := s.Update("aa", func(r *Record) { r.Uploaded += 5; r.Title = "new" })
	if !ok || err != nil || s.Get("aa").Uploaded != 5 || s.Get("aa").Title != "new" {
		t.Fatal("update", ok, err)
	}
	if ok, _ := s.Update("nope", func(*Record) { t.Error("must not run") }); ok {
		t.Error("update of unknown record")
	}
	// Reopen: persisted
	if err := s.Close(); err != nil {
		t.Fatal(err)
	}
	s, err = Open(dir)
	if err != nil {
		t.Fatal(err)
	}
	defer s.Close()
	if g := s.Get("aa"); g == nil || g.Title != "new" || g.Uploaded != 5 || !g.HasInfo {
		t.Fatalf("after reopen %+v", g)
	}
	if string(s.InfoBytes("aa")) != "info-bytes" {
		t.Error("info after reopen")
	}
	// Delete
	if err := s.Delete("aa"); err != nil {
		t.Fatal(err)
	}
	if s.Has("aa") || s.InfoBytes("aa") != nil || len(s.List()) != 1 {
		t.Error("delete")
	}
	if err := s.Delete("aa"); err != nil {
		t.Error("delete of missing must not fail", err)
	}
}

func TestSettings(t *testing.T) {
	dir := t.TempDir()
	s, err := Open(dir)
	if err != nil {
		t.Fatal(err)
	}
	if s.Settings() != nil {
		t.Fatal("no settings yet")
	}
	if err := s.PutSettings([]byte(`{"CacheSize":1}`)); err != nil {
		t.Fatal(err)
	}
	s.Close()
	s, _ = Open(dir)
	defer s.Close()
	if string(s.Settings()) != `{"CacheSize":1}` {
		t.Fatalf("%s", s.Settings())
	}
}
