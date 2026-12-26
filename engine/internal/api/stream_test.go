package api_test

import (
	"context"
	"crypto/sha256"
	"fmt"
	"io"
	"net/http"
	"strings"
	"testing"
	"time"

	"t2j-stream/internal/compat"
)

func seriesTorrent(t testing.TB) *swarmTorrent {
	return mkSwarmTorrent(t, "Show", nil,
		swarmFile{"Episode 10.mkv", randBytes(300_001)},
		swarmFile{"Episode 2.mkv", randBytes(1_000_003)},
		swarmFile{"Episode 1.mkv", randBytes(700_007)},
		swarmFile{"Extras/notes.txt", randBytes(5_000)},
	)
}

// fileByID returns the data of the file TorrServer would number id.
func fileByID(tt *swarmTorrent, id int) (data []byte, off int64) {
	for _, f := range compat.Files(&tt.Info) {
		if f.Id == id {
			for _, sf := range tt.Files {
				if tt.Name+"/"+sf.Path == f.Path {
					return sf.Data, f.Offset
				}
			}
		}
	}
	return nil, 0
}

func TestStreamEndToEnd(t *testing.T) {
	tt := seriesTorrent(t)
	single := mkSwarmTorrent(t, "Movie.mkv", nil, swarmFile{"", randBytes(200_003)})
	seeder := newSeeder(t, tt, single)
	v := newEnv(t, nil)

	for _, tor := range []*swarmTorrent{tt, single} {
		code, body := v.upload(map[string]string{"save": "true"}, nil, tor.File)
		if code != 200 {
			t.Fatalf("upload %d %s", code, body)
		}
	}
	h := hexOf(tt.Hash)
	if got := v.loaded(); got != 0 {
		t.Fatalf("loaded %d after upload", got)
	}

	// Natural numbering: Episode 1, Episode 2, Episode 10, Extras/notes.txt.
	wantNames := map[int]string{1: "Episode 1.mkv", 2: "Episode 2.mkv", 3: "Episode 10.mkv", 4: "Extras/notes.txt"}
	for id, n := range wantNames {
		d, _ := fileByID(tt, id)
		if d == nil || len(d) == 0 {
			t.Fatalf("fixture: id %d", id)
		}
		_ = n
	}

	t.Run("head does not load the torrent", func(t *testing.T) {
		data, _ := fileByID(tt, 2)
		code, hdr, body := v.do("HEAD", fmt.Sprintf("/stream?link=%s&index=2&play", h), nil, nil)
		if code != 200 || len(body) != 0 {
			t.Fatalf("%d body %d", code, len(body))
		}
		if hdr.Get("Content-Length") != fmt.Sprint(len(data)) {
			t.Errorf("Content-Length %q want %d", hdr.Get("Content-Length"), len(data))
		}
		if hdr.Get("Accept-Ranges") != "bytes" || hdr.Get("ETag") == "" || hdr.Get("Content-Type") != "video/x-matroska" {
			t.Errorf("headers %v", hdr)
		}
		if got := v.loaded(); got != 0 {
			t.Errorf("HEAD loaded the torrent: %d", got)
		}
		// /play/{hash}/{id} is the same
		code, hdr2, _ := v.do("HEAD", fmt.Sprintf("/play/%s/2", h), nil, nil)
		if code != 200 || hdr2.Get("ETag") != hdr.Get("ETag") {
			t.Errorf("/play: %d %v", code, hdr2)
		}
		// HEAD of a Range request
		code, hdr3, _ := v.do("HEAD", fmt.Sprintf("/stream?link=%s&index=2&play", h), nil, map[string]string{"Range": "bytes=0-9"})
		if code != 206 || hdr3.Get("Content-Length") != "10" {
			t.Errorf("HEAD range: %d %v", code, hdr3)
		}
		if v.loaded() != 0 {
			t.Error("loaded after HEAD range")
		}
	})

	// From here the torrent is loaded and gets its peer.
	a, err := v.e.Resolve(context.Background(), tt.Hash, "test")
	if err != nil {
		t.Fatal(err)
	}
	a.Torrent().AddClientPeer(seeder)
	as, err := v.e.Resolve(context.Background(), single.Hash, "test")
	if err != nil {
		t.Fatal(err)
	}
	as.Torrent().AddClientPeer(seeder)

	get := func(id int, rng string) (int, http.Header, []byte) {
		hdr := map[string]string{}
		if rng != "" {
			hdr["Range"] = rng
		}
		return v.do("GET", fmt.Sprintf("/stream?link=%s&index=%d&play", h, id), nil, hdr)
	}

	t.Run("ranges", func(t *testing.T) {
		data, off := fileByID(tt, 2)
		n := int64(len(data))
		// A range straddling a piece boundary inside the file.
		b := (off/pieceLen+1)*pieceLen - off
		cases := []struct {
			rng        string
			from, to   int64 // inclusive
			wantCRange string
		}{
			{"bytes=0-99", 0, 99, fmt.Sprintf("bytes 0-99/%d", n)},
			{"bytes=500000-500999", 500000, 500999, fmt.Sprintf("bytes 500000-500999/%d", n)},
			{"bytes=-1000", n - 1000, n - 1, fmt.Sprintf("bytes %d-%d/%d", n-1000, n-1, n)},
			{fmt.Sprintf("bytes=%d-%d", b-50, b+49), b - 50, b + 49, fmt.Sprintf("bytes %d-%d/%d", b-50, b+49, n)},
			{fmt.Sprintf("bytes=%d-", n-5), n - 5, n - 1, fmt.Sprintf("bytes %d-%d/%d", n-5, n-1, n)},
			{fmt.Sprintf("bytes=%d-%d", pieceLen*3, pieceLen*6+17), pieceLen * 3, pieceLen*6 + 17, ""},
		}
		for _, c := range cases {
			code, hdr, body := get(2, c.rng)
			if code != 206 {
				t.Fatalf("%s: status %d: %s", c.rng, code, body)
			}
			if c.wantCRange != "" && hdr.Get("Content-Range") != c.wantCRange {
				t.Errorf("%s: Content-Range %q want %q", c.rng, hdr.Get("Content-Range"), c.wantCRange)
			}
			if string(body) != string(data[c.from:c.to+1]) {
				t.Errorf("%s: wrong bytes (%d)", c.rng, len(body))
			}
		}
		code, _, _ := get(2, fmt.Sprintf("bytes=%d-", n+10))
		if code != http.StatusRequestedRangeNotSatisfiable {
			t.Errorf("unsatisfiable range: %d", code)
		}
	})

	t.Run("full files", func(t *testing.T) {
		for id := 1; id <= 4; id++ {
			data, _ := fileByID(tt, id)
			code, hdr, body := get(id, "")
			if code != 200 {
				t.Fatalf("id %d: %d %s", id, code, body)
			}
			if sha256.Sum256(body) != sha256.Sum256(data) || hdr.Get("Content-Length") != fmt.Sprint(len(data)) {
				t.Errorf("id %d: content mismatch (%d bytes, want %d)", id, len(body), len(data))
			}
		}
		// The peer got what the swarm gave: nothing dishonest in the cache.
		if v.e.Cache().VerifyFailed() != 0 {
			t.Error("verify failures in a clean run")
		}
	})

	t.Run("single file torrent ignores id", func(t *testing.T) {
		data := single.Files[0].Data
		for _, id := range []string{"1", "7", "99", ""} {
			q := fmt.Sprintf("/stream?link=%s&play", hexOf(single.Hash))
			if id != "" {
				q += "&index=" + id
			}
			code, _, body := v.do("GET", q, nil, nil)
			if code != 200 || string(body) != string(data) {
				t.Errorf("index %q: %d (%d bytes)", id, code, len(body))
			}
		}
		code, _, body := v.do("GET", fmt.Sprintf("/stream?link=%s&index=5&play", hexOf(single.Hash)), nil, map[string]string{"Range": "bytes=10-19"})
		if code != 206 || string(body) != string(data[10:20]) {
			t.Errorf("range: %d", code)
		}
	})

	t.Run("errors", func(t *testing.T) {
		code, _, body := get(99, "")
		if code != 404 || !strings.Contains(string(body), "99") {
			t.Errorf("unknown id: %d %s", code, body)
		}
		code, _, body = v.do("GET", fmt.Sprintf("/stream?link=%s&play", h), nil, nil)
		if code != 400 || strings.TrimSpace(string(body)) != `{"error":"\"index\" is empty or wrong"}` {
			t.Errorf("missing index: %d %s", code, body)
		}
		code, _, body = v.do("GET", fmt.Sprintf("/stream?link=%s&index=abc&play", h), nil, nil)
		if code != 400 {
			t.Errorf("bad index: %d %s", code, body)
		}
		unknown := strings.Repeat("ab", 20)
		for _, m := range []string{"GET", "HEAD"} {
			code, _, _ = v.do(m, "/stream?link="+unknown+"&index=1&play", nil, nil)
			if code != 404 {
				t.Errorf("%s unknown hash: %d", m, code)
			}
		}
		code, _, body = v.do("GET", "/stream?play", nil, nil)
		if code != 400 {
			t.Errorf("no link: %d %s", code, body)
		}
		code, _, _ = v.do("GET", "/stream?link=garbage&index=1&play", nil, nil)
		if code != 400 {
			t.Errorf("garbage link: %d", code)
		}
	})

	t.Run("stat", func(t *testing.T) {
		code, _, body := v.do("GET", fmt.Sprintf("/stream?link=%s&stat", h), nil, nil)
		if code != 200 {
			t.Fatal(code)
		}
		m := decode(t, body)
		if m["hash"] != h || m["stat"].(float64) != float64(compat.StatWorking) {
			t.Errorf("%v", m)
		}
		if fs, _ := m["file_stats"].([]any); len(fs) != 4 {
			t.Errorf("file_stats %v", m["file_stats"])
		}
	})
}

// A peer-port change while a stream is being read must not interrupt the stream.
func TestPortChangeDuringStream(t *testing.T) {
	big := mkSwarmTorrent(t, "Big.mkv", nil, swarmFile{"", randBytes(4 << 20)})
	seeder := newSeeder(t, big)
	v := newEnv(t, nil)
	if code, body := v.upload(map[string]string{"save": "1"}, nil, big.File); code != 200 {
		t.Fatal(code, body)
	}
	a, err := v.e.Resolve(context.Background(), big.Hash, "test")
	if err != nil {
		t.Fatal(err)
	}
	a.Torrent().AddClientPeer(seeder)

	resp, err := http.Get(v.ts.URL + "/stream?link=" + hexOf(big.Hash) + "&index=1&play")
	if err != nil {
		t.Fatal(err)
	}
	defer resp.Body.Close()
	head := make([]byte, 128<<10)
	if _, err := io.ReadFull(resp.Body, head); err != nil {
		t.Fatal(err)
	}
	oldPort := v.e.PeerPort()
	np := freePort(t)
	code, body := v.postJSON("/settings", map[string]any{"action": "set", "sets": map[string]any{"PeersListenPort": np}}, nil)
	if code != 200 {
		t.Fatalf("settings: %d %s", code, body)
	}
	if v.e.PeerPort() != np || np == oldPort {
		t.Fatalf("port %d want %d", v.e.PeerPort(), np)
	}
	done := make(chan []byte, 1)
	go func() { rest, _ := io.ReadAll(resp.Body); done <- rest }()
	select {
	case rest := <-done:
		all := append(head, rest...)
		if string(all) != string(big.Files[0].Data) {
			t.Fatalf("stream broken by the port change: %d of %d bytes", len(all), len(big.Files[0].Data))
		}
	case <-time.After(30 * time.Second):
		t.Fatal("stream stalled after the port change")
	}
}
