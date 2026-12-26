package importer

import (
	"testing"

	"github.com/anacrolix/torrent/bencode"
	"github.com/anacrolix/torrent/metainfo"
)

// TorrServer saves the spec after NewTorrent appended its retrackers (RetrackersMode 1, trackers.txt).
func TestPrivateImportDropsRetrackers(t *testing.T) {
	priv := true
	info := metainfo.Info{Name: "x.mkv", PieceLength: 16384, Pieces: make([]byte, 20), Length: 100, Private: &priv}
	ib, _ := bencode.Marshal(info)
	h := metainfo.HashBytes(ib)
	p := writeDB(t, entry{h.HexString(), map[string]any{
		"InfoHash":  h.HexString(),
		"InfoBytes": ib,
		"Trackers":  [][]string{{"https://private.example/announce.php?passkey=SECRET"}, {"http://retracker.local/announce", "udp://opentor.example:2710/announce"}},
	}})
	s := newStore(t)
	if _, err := FromTorrServerDB(p, s); err != nil {
		t.Fatal(err)
	}
	r := s.Get(h.HexString())
	t.Logf("private=%v trackers=%v", r.Private, r.Trackers)
	if r.Private && len(r.Trackers) > 1 {
		t.Errorf("private torrent imported with foreign trackers: %v", r.Trackers[1:])
	}
}
