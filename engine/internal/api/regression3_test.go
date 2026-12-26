package api_test

// Regression test from the third review: a late background retrack must not undo the private
// filter applied when the info arrived.

import (
	"bytes"
	"context"
	"crypto/sha1"
	"fmt"
	"net"
	"strings"
	"testing"
	"time"

	"github.com/anacrolix/torrent"
	"github.com/anacrolix/torrent/bencode"
	"github.com/anacrolix/torrent/metainfo"

	"t2j-stream/internal/config"
	"t2j-stream/internal/engine"
)

func mkPrivateSwarm(t testing.TB, name string, data []byte) *swarmTorrent {
	priv := true
	info := metainfo.Info{Name: name, PieceLength: pieceLen, Length: int64(len(data)), Private: &priv}
	for off := 0; off < len(data); off += pieceLen {
		s := sha1.Sum(data[off:min(off+pieceLen, len(data))])
		info.Pieces = append(info.Pieces, s[:]...)
	}
	ib, _ := bencode.Marshal(info)
	var buf bytes.Buffer
	(&metainfo.MetaInfo{InfoBytes: ib}).Write(&buf)
	return &swarmTorrent{Name: name, Files: []swarmFile{{"", data}}, File: buf.Bytes(), Hash: metainfo.HashBytes(ib), Info: info}
}

func announceList(tt *torrent.Torrent) string {
	mi := tt.Metainfo()
	return fmt.Sprint(mi.UpvertedAnnounceList())
}

// A background retrack computed before the info arrived (slow UDP name lookups) lands after the
// private filter and puts the link's public trackers back on a private torrent.
func TestStaleRetrackKeepsPrivateFilter(t *testing.T) {
	g := startGW(t) // its 10.2.0.1 answers no DNS: lookups wait out their timeout
	tor := mkPrivateSwarm(t, "Priv.mkv", randBytes(256<<10))
	gwSeeder(t, g, tor)
	v := tunnelEnv(t, g.conf, func(c *config.Config) { c.PrivateTrackerHosts = []string{"private.example"} })
	waitFor(t, "tunnel up", 20*time.Second, func() bool { th := tunnelHealth(v); return th != nil && th["state"] == "up" })
	link := "magnet:?xt=urn:btih:" + tor.Hash.HexString() +
		"&tr=" + "udp://pub-name.example:6969/announce" +
		"&tr=" + "http://203.0.113.9/public-announce" +
		"&tr=" + "http://private.example/announce?passkey=SECRET"
	spec, err := engine.SpecFromLink(context.Background(), link, "", nil)
	if err != nil {
		t.Fatal(err)
	}
	if _, err := v.e.Add(spec, engine.Meta{Save: true}); err != nil {
		t.Fatal(err)
	}
	ct, ok := v.e.Client().Torrent(tor.Hash)
	if !ok {
		t.Fatal("not loaded by add")
	}
	t.Logf("trackers before info: %s", announceList(ct))
	ct.AddPeers([]torrent.PeerInfo{{Addr: &net.TCPAddr{IP: net.IPv4(10, 2, 0, 1), Port: 6881}, Trusted: true}})
	a, err := v.e.Resolve(context.Background(), tor.Hash, "test")
	if err != nil {
		t.Fatal(err)
	}
	time.Sleep(500 * time.Millisecond)
	t.Logf("info in; trackers right after: %s", announceList(a.Torrent()))
	time.Sleep(12 * time.Second)
	al := announceList(a.Torrent())
	t.Logf("trackers 12 s later: %s (private=%v)", al, v.e.Get(tor.Hash.HexString()) != nil)
	if strings.Contains(al, "203.0.113.9") {
		t.Errorf("BEP 27: the private torrent announces to a public tracker after its info arrived: %s", al)
	}
}
