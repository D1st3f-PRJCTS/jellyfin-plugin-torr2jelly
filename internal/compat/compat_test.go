package compat

import (
	"encoding/json"
	"fmt"
	"math/rand"
	"reflect"
	"sort"
	"strings"
	"testing"

	"github.com/anacrolix/torrent/metainfo"
)

func TestNaturalLessVectors(t *testing.T) {
	less := [][2]string{
		{"Episode 1", "Episode 10"},
		{"Episode 2", "Episode 10"},
		{"S01E01", "S01E02"},
		{"1.mkv", "10.mkv"},
		{"Episode 1a", "Episode 1b"},
		{"a", "b"},
		{"a01", "a1"}, // equal values: byte-wise on remainder
		{"a1", "a10"}, // prefix
		{"a9", "a10"},
		{"a1", "ab"}, // number before non-number
		{"x/1.mkv", "x/2.mkv"},
		{"é1", "é2"}, // non-ASCII bytes
		{"\xff1", "\xff2"},
	}
	for _, c := range less {
		if !NaturalLess(c[0], c[1]) {
			t.Errorf("NaturalLess(%q,%q) = false, want true", c[0], c[1])
		}
		if NaturalLess(c[1], c[0]) {
			t.Errorf("NaturalLess(%q,%q) = true, want false", c[1], c[0])
		}
	}
	if NaturalLess("same", "same") {
		t.Error("equal strings must not be less")
	}
}

func TestNaturalLessLongDigits(t *testing.T) {
	// A run of digits that overflows int is not a number: falls back to byte comparison.
	big := "a" + strings.Repeat("9", 30)
	bigger := "a" + strings.Repeat("9", 29) + "A"
	_ = bigger
	if NaturalLess(big, big) {
		t.Error("equal")
	}
	a := "f" + strings.Repeat("1", 25) + "0"
	b := "f" + strings.Repeat("1", 25) + "1"
	// numbers overflow -> byte-wise on remainders
	if !NaturalLess(a, b) || NaturalLess(b, a) {
		t.Error("overflowing digit runs must compare byte-wise")
	}
	// overflowing number vs normal number: overflow one is "not a number", number sorts first
	long := "a" + strings.Repeat("1", 30)
	if !NaturalLess("a5", long) || NaturalLess(long, "a5") {
		t.Error("a valid number must sort before an overflowing one")
	}
}

func TestNaturalSortReverse(t *testing.T) {
	nums := []int{1, 2, 3, 9, 10, 11, 12, 20, 21}
	var want []string
	for _, n := range nums {
		want = append(want, fmt.Sprintf("Show/Episode %d.mp4", n))
	}
	got := make([]string, len(want))
	for i := range want {
		got[i] = want[len(want)-1-i]
	}
	sort.Slice(got, func(i, j int) bool { return NaturalLess(got[i], got[j]) })
	if !reflect.DeepEqual(got, want) {
		t.Fatalf("got %v want %v", got, want)
	}
	// shuffled too
	rng := rand.New(rand.NewSource(1))
	rng.Shuffle(len(got), func(i, j int) { got[i], got[j] = got[j], got[i] })
	sort.Slice(got, func(i, j int) bool { return NaturalLess(got[i], got[j]) })
	if !reflect.DeepEqual(got, want) {
		t.Fatalf("shuffled: got %v", got)
	}
}

func TestFilesSingle(t *testing.T) {
	fs := Files(&metainfo.Info{Name: "Movie.mkv", Length: 123})
	if len(fs) != 1 || fs[0].Id != 1 || fs[0].Path != "Movie.mkv" || fs[0].Length != 123 || fs[0].Offset != 0 {
		t.Fatalf("%+v", fs)
	}
	if Files(nil) != nil {
		t.Error("nil info")
	}
	if Stats(nil) != nil {
		t.Error("nil stats")
	}
}

func TestFilesMulti(t *testing.T) {
	info := &metainfo.Info{Name: "Show", Files: []metainfo.FileInfo{
		{Path: []string{"Episode 10.mkv"}, Length: 10},
		{Path: []string{"Episode 2.mkv"}, Length: 20},
		{Path: []string{"sub", "Episode 1.mkv"}, Length: 30},
		{Path: []string{".pad", "5"}, Length: 5, Attr: "p"},
		{Path: []string{"Episode 1.mkv"}, Length: 40},
	}}
	fs := Files(info)
	var paths []string
	for i, f := range fs {
		if f.Id != i+1 {
			t.Errorf("id %d at %d", f.Id, i)
		}
		paths = append(paths, f.Path)
	}
	want := []string{"Show/.pad/5", "Show/Episode 1.mkv", "Show/Episode 2.mkv", "Show/Episode 10.mkv", "Show/sub/Episode 1.mkv"}
	if !reflect.DeepEqual(paths, want) {
		t.Fatalf("got %v want %v", paths, want)
	}
	// offsets follow info order including padding
	off := map[string]int64{"Show/Episode 10.mkv": 0, "Show/Episode 2.mkv": 10, "Show/sub/Episode 1.mkv": 30, "Show/.pad/5": 60, "Show/Episode 1.mkv": 65}
	for _, f := range fs {
		if f.Offset != off[f.Path] {
			t.Errorf("%s offset %d want %d", f.Path, f.Offset, off[f.Path])
		}
	}
	st := Stats(fs)
	if len(st) != 5 || st[0] != fs[0].FileStat {
		t.Error("Stats")
	}
}

func TestFilesUtf8Preferred(t *testing.T) {
	info := &metainfo.Info{Name: "raw", NameUtf8: "Шоу", Files: []metainfo.FileInfo{
		{Path: []string{"a"}, PathUtf8: []string{"Серія 1.mkv"}, Length: 1},
	}}
	fs := Files(info)
	if fs[0].Path != "Шоу/Серія 1.mkv" {
		t.Fatal(fs[0].Path)
	}
	fs = Files(&metainfo.Info{Name: "raw", NameUtf8: "Фільм.mkv", Length: 3})
	if fs[0].Path != "Фільм.mkv" {
		t.Fatal(fs[0].Path)
	}
}

func TestFilesDataJSON(t *testing.T) {
	var d FilesData
	d.TorrServer.Files = []FileStat{{Id: 1, Path: "Show/Episode 1.mkv", Length: 42}}
	b, _ := json.Marshal(d)
	want := `{"TorrServer":{"Files":[{"id":1,"path":"Show/Episode 1.mkv","length":42}]}}`
	if string(b) != want {
		t.Fatalf("%s", b)
	}
	var back FilesData
	if err := json.Unmarshal(b, &back); err != nil || !reflect.DeepEqual(back, d) {
		t.Fatal(err)
	}
}

func keysOf(t *testing.T, v any) []string {
	t.Helper()
	b, err := json.Marshal(v)
	if err != nil {
		t.Fatal(err)
	}
	var m map[string]any
	if err := json.Unmarshal(b, &m); err != nil {
		t.Fatal(err)
	}
	var ks []string
	for k := range m {
		ks = append(ks, k)
	}
	sort.Strings(ks)
	return ks
}

func TestTorrentStatusKeys(t *testing.T) {
	got := keysOf(t, TorrentStatus{})
	want := []string{"category", "poster", "stat", "stat_string", "timestamp", "title"}
	if !reflect.DeepEqual(got, want) {
		t.Fatalf("empty: got %v want %v", got, want)
	}
	full := TorrentStatus{
		Data: "d", Name: "n", Hash: "h", TorrsHash: "th", LoadedSize: 1, TorrentSize: 1, PreloadedBytes: 1, PreloadSize: 1,
		DownloadSpeed: 1, UploadSpeed: 1, TotalPeers: 1, PendingPeers: 1, ActivePeers: 1, ConnectedSeeders: 1,
		HalfOpenPeers: 1, BytesWritten: 1, BytesWrittenData: 1, BytesRead: 1, BytesReadData: 1, BytesReadUsefulData: 1,
		ChunksWritten: 1, ChunksRead: 1, ChunksReadUseful: 1, ChunksReadWasted: 1, PiecesDirtiedGood: 1, PiecesDirtiedBad: 1,
		DurationSeconds: 1, BitRate: "b", FileStats: []FileStat{{Id: 1}},
	}
	got = keysOf(t, full)
	want = []string{"active_peers", "bit_rate", "bytes_read", "bytes_read_data", "bytes_read_useful_data", "bytes_written",
		"bytes_written_data", "category", "chunks_read", "chunks_read_useful", "chunks_read_wasted", "chunks_written",
		"connected_seeders", "data", "download_speed", "duration_seconds", "file_stats", "half_open_peers", "hash",
		"loaded_size", "name", "pending_peers", "pieces_dirtied_bad", "pieces_dirtied_good", "poster", "preload_size",
		"preloaded_bytes", "stat", "stat_string", "timestamp", "title", "torrent_size", "torrs_hash", "total_peers",
		"upload_speed"}
	sort.Strings(want)
	if !reflect.DeepEqual(got, want) {
		t.Fatalf("full: got %v\nwant %v", got, want)
	}
}

func TestStatString(t *testing.T) {
	for s, w := range map[Stat]string{StatAdded: "Torrent added", StatGettingInfo: "Torrent getting info", StatPreload: "Torrent preload",
		StatWorking: "Torrent working", StatClosed: "Torrent closed", StatInDB: "Torrent in db", Stat(99): "Torrent unknown status"} {
		if s.String() != w {
			t.Errorf("%d: %s", s, s.String())
		}
	}
	if StatWorking != 3 || StatInDB != 5 {
		t.Error("numbering")
	}
}

func TestBTSetsKeys(t *testing.T) {
	b, _ := json.Marshal(BTSets{})
	var m map[string]any
	_ = json.Unmarshal(b, &m)
	for _, k := range []string{"CacheSize", "ReaderReadAHead", "PreloadCache", "UseDisk", "TorrentsSavePath", "RemoveCacheOnDrop",
		"ForceEncrypt", "RetrackersMode", "TorrentDisconnectTimeout", "EnableDebug", "EnableIPv6", "DisableTCP", "DisableUTP",
		"DisableDHT", "DisablePEX", "DisableUpload", "DownloadRateLimit", "UploadRateLimit", "ConnectionsLimit", "PeersListenPort",
		"EnableDLNA", "FriendlyName", "SslPort", "TMDBSettings", "TorznabUrls", "TrackTimecode", "MergeAllM3U"} {
		if _, ok := m[k]; !ok {
			t.Errorf("missing key %s", k)
		}
	}
	// roundtrip
	in := BTSets{CacheSize: 5, PeersListenPort: 6881, TorrentDisconnectTimeout: 30}
	b, _ = json.Marshal(in)
	var out BTSets
	if err := json.Unmarshal(b, &out); err != nil || !reflect.DeepEqual(in, out) {
		t.Fatal("roundtrip")
	}
}
