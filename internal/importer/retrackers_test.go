package importer

import (
	"encoding/json"
	"reflect"
	"testing"

	bolt "go.etcd.io/bbolt"

	"github.com/anacrolix/torrent/bencode"
	"github.com/anacrolix/torrent/metainfo"
)

func TestCleanPrivate(t *testing.T) {
	r := NewRetrackers("HTTP://Extra.Invalid/announce")
	kept, dropped := r.CleanPrivate([][]string{
		{"http://private.invalid/announce?k=1", "http://retracker.local/announce", "http://extra.invalid/announce", "udp://tracker.opentrackr.org:1337/announce"},
		{"http://other.invalid/announce"},
	})
	if want := [][]string{{"http://private.invalid/announce?k=1"}}; !reflect.DeepEqual(kept, want) {
		t.Errorf("kept %v want %v", kept, want)
	}
	if len(dropped) != 4 {
		t.Errorf("dropped %v", dropped)
	}
	// nothing to drop
	kept, dropped = r.CleanPrivate([][]string{{"http://a.invalid/x"}})
	if len(dropped) != 0 || len(kept) != 1 {
		t.Errorf("kept %v dropped %v", kept, dropped)
	}
	// AddList: comments and blanks skipped
	r2 := NewRetrackers()
	r2.AddList("# comment\n\n  http://listed.invalid/a  \n")
	if !r2[normTracker("http://listed.invalid/a")] || len(r2) != len(NewRetrackers())+1 {
		t.Errorf("AddList: %d entries", len(r2))
	}
}

func privEntry(t *testing.T, name string, private bool, tiers [][]string) (entry, string) {
	t.Helper()
	info := metainfo.Info{Name: name, PieceLength: 16384, Pieces: make([]byte, 20), Length: 100}
	if private {
		info.Private = &private
	}
	ib, _ := bencode.Marshal(info)
	h := metainfo.HashBytes(ib).HexString()
	return entry{h, map[string]any{"InfoHash": h, "InfoBytes": ib, "Trackers": tiers}}, h
}

func putSettings(t *testing.T, path, defaultTrackers string) {
	t.Helper()
	db, err := bolt.Open(path, 0o600, nil)
	if err != nil {
		t.Fatal(err)
	}
	defer db.Close()
	err = db.Update(func(tx *bolt.Tx) error {
		b, err := tx.CreateBucketIfNotExists([]byte("Settings"))
		if err != nil {
			return err
		}
		v, _ := json.Marshal(map[string]any{"DefaultTrackers": defaultTrackers})
		return b.Put([]byte("BitTorr"), v)
	})
	if err != nil {
		t.Fatal(err)
	}
}

// The three sources of known retrackers: the built-in list, DefaultTrackers of the same config.db,
// and trackers.txt. Public torrents are left alone.
func TestPrivateImportRetrackerSources(t *testing.T) {
	own := "http://private.invalid/announce"
	tiers := [][]string{
		{own, "http://retracker.local/announce", "http://fromsettings.invalid/announce", "http://fromtxt.invalid/announce"},
		{"http://tier2.invalid/announce"},
	}
	ePriv, hPriv := privEntry(t, "Private.mkv", true, tiers)
	ePub, hPub := privEntry(t, "Public.mkv", false, tiers)
	p := writeDB(t, ePriv, ePub)
	putSettings(t, p, "# my list\nhttp://fromsettings.invalid/announce\n")

	s := newStore(t)
	var calls []string
	res, err := FromTorrServerDBOpts(p, s, Options{
		TrackersTxt: "http://fromtxt.invalid/announce\n",
		OnDropped:   func(h string, d []string) { calls = append(calls, h) },
	})
	if err != nil {
		t.Fatal(err)
	}
	if res.Imported != 2 {
		t.Fatalf("result %+v", res)
	}
	if got := s.Get(hPriv).Trackers; !reflect.DeepEqual(got, [][]string{{own}}) {
		t.Errorf("private trackers %v", got)
	}
	if got := s.Get(hPub).Trackers; !reflect.DeepEqual(got, tiers) {
		t.Errorf("public trackers changed: %v", got)
	}
	if res.PrivateTrackersDropped != 4 { // 3 retrackers in the first tier + the second tier
		t.Errorf("PrivateTrackersDropped %d", res.PrivateTrackersDropped)
	}
	if len(calls) != 1 || calls[0] != hPriv {
		t.Errorf("OnDropped calls %v", calls)
	}

	// without the extra sources only the built-in list applies
	s2 := newStore(t)
	p2 := writeDB(t, ePriv)
	if _, err := FromTorrServerDB(p2, s2); err != nil {
		t.Fatal(err)
	}
	want := [][]string{{own, "http://fromsettings.invalid/announce", "http://fromtxt.invalid/announce"}}
	if got := s2.Get(hPriv).Trackers; !reflect.DeepEqual(got, want) {
		t.Errorf("builtin only: %v", got)
	}
}
