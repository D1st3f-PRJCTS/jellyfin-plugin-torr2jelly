package cache

import (
	"bytes"
	"context"
	"crypto/rand"
	"crypto/sha1"
	"errors"
	"log/slog"
	"os"
	"path/filepath"
	"sync"
	"testing"
	"time"

	g "github.com/anacrolix/generics"
	"github.com/anacrolix/torrent/metainfo"
	"github.com/anacrolix/torrent/storage"
)

const testPL = 16 << 10

type fixture struct {
	data []byte
	info *metainfo.Info
	hash metainfo.Hash
}

func mkFixture(t testing.TB, size, pl int) fixture {
	t.Helper()
	data := make([]byte, size)
	if _, err := rand.Read(data); err != nil {
		t.Fatal(err)
	}
	var pieces []byte
	for off := 0; off < size; off += pl {
		end := min(off+pl, size)
		s := sha1.Sum(data[off:end])
		pieces = append(pieces, s[:]...)
	}
	info := &metainfo.Info{Name: "Show/Episode 1.mkv", PieceLength: int64(pl), Length: int64(size), Pieces: pieces}
	var h metainfo.Hash
	rand.Read(h[:])
	return fixture{data, info, h}
}

type gone struct {
	mu  sync.Mutex
	got map[metainfo.Hash][]int
}

func (g *gone) cb(h metainfo.Hash, p []int) {
	g.mu.Lock()
	defer g.mu.Unlock()
	if g.got == nil {
		g.got = map[metainfo.Hash][]int{}
	}
	g.got[h] = append(g.got[h], p...)
}
func (g *gone) pieces(h metainfo.Hash) []int {
	g.mu.Lock()
	defer g.mu.Unlock()
	return append([]int(nil), g.got[h]...)
}

func newMgr(t testing.TB, dir string, budget int64, gn *gone) *Manager {
	t.Helper()
	m, err := New(Options{Dir: dir, Budget: budget, Logger: slog.New(slog.DiscardHandler), OnPiecesGone: gn.cb})
	if err != nil {
		t.Fatal(err)
	}
	return m
}

// start runs the background loop; Close (which waits for it) is registered for cleanup.
func start(t testing.TB, m *Manager) {
	m.Start()
	t.Cleanup(m.Close)
}

func openT(t testing.TB, m *Manager, f fixture) (storage.TorrentImpl, func(i int) storage.PieceImpl) {
	t.Helper()
	ti, err := m.Storage().OpenTorrent(context.Background(), f.info, f.hash)
	if err != nil {
		t.Fatal(err)
	}
	return ti, func(i int) storage.PieceImpl { return ti.PieceWithHash(f.info.Piece(i), g.None[[]byte]()) }
}

func writePiece(t testing.TB, f fixture, p storage.PieceImpl, i int) {
	t.Helper()
	off := i * int(f.info.PieceLength)
	end := min(off+int(f.info.PieceLength), len(f.data))
	if n, err := p.WriteAt(f.data[off:end], 0); err != nil || n != end-off {
		t.Fatalf("write %d: %d %v", i, n, err)
	}
	if err := p.MarkComplete(); err != nil {
		t.Fatal(err)
	}
}

func waitFor(t testing.TB, what string, cond func() bool) {
	t.Helper()
	dl := time.Now().Add(5 * time.Second)
	for !cond() {
		if time.Now().After(dl) {
			t.Fatalf("timeout waiting for %s", what)
		}
		time.Sleep(5 * time.Millisecond)
	}
}

func TestWriteCompleteRead(t *testing.T) {
	f := mkFixture(t, 3*testPL+100, testPL) // last piece is short
	m := newMgr(t, t.TempDir(), 1<<30, &gone{})
	_, piece := openT(t, m, f)
	for i := 0; i < 4; i++ {
		if c := piece(i).Completion(); !c.Ok || c.Complete {
			t.Fatalf("before: %+v", c)
		}
	}
	for i := 0; i < 4; i++ {
		writePiece(t, f, piece(i), i)
		if c := piece(i).Completion(); !c.Ok || !c.Complete {
			t.Fatalf("after: %+v", c)
		}
	}
	if m.Used() != int64(len(f.data)) || m.TorrentBytes(f.hash) != int64(len(f.data)) {
		t.Fatalf("used %d torrent %d want %d", m.Used(), m.TorrentBytes(f.hash), len(f.data))
	}
	for i := 0; i < 4; i++ {
		off := i * testPL
		end := min(off+testPL, len(f.data))
		buf := make([]byte, end-off)
		if n, err := piece(i).ReadAt(buf, 0); err != nil || n != len(buf) || !bytes.Equal(buf, f.data[off:end]) {
			t.Fatalf("read %d: %d %v", i, n, err)
		}
	}
	// partial read at an offset
	buf := make([]byte, 100)
	if _, err := piece(1).ReadAt(buf, 50); err != nil || !bytes.Equal(buf, f.data[testPL+50:testPL+150]) {
		t.Fatal("offset read", err)
	}
	if _, err := piece(0).ReadAt(make([]byte, 10), testPL-5); err == nil {
		t.Error("read past the end must fail")
	}
	// a piece never written is missing
	f2 := mkFixture(t, testPL, testPL)
	_, p2 := openT(t, m, f2)
	if _, err := p2(0).ReadAt(make([]byte, 1), 0); err == nil {
		t.Error("read of absent piece must fail")
	}
}

func TestPartReadableBeforeComplete(t *testing.T) {
	f := mkFixture(t, testPL, testPL)
	m := newMgr(t, t.TempDir(), 1<<30, &gone{})
	_, piece := openT(t, m, f)
	p := piece(0)
	p.WriteAt(f.data[:1000], 0)
	if m.Used() != 1000 {
		t.Fatalf("used %d", m.Used())
	}
	buf := make([]byte, 1000)
	if _, err := p.ReadAt(buf, 0); err != nil || !bytes.Equal(buf, f.data[:1000]) {
		t.Fatal(err)
	}
	if c := p.Completion(); c.Complete {
		t.Error("partial piece complete")
	}
	// rewriting a chunk must not double count beyond the piece length
	p.WriteAt(f.data[:1000], 0)
	p.WriteAt(f.data[1000:], 1000)
	p.WriteAt(f.data, 0)
	if m.Used() > testPL {
		t.Fatalf("used %d exceeds piece length", m.Used())
	}
	if err := p.MarkComplete(); err != nil {
		t.Fatal(err)
	}
	if m.Used() != testPL {
		t.Fatalf("used after complete %d", m.Used())
	}
	if _, err := os.Stat(filepath.Join(m.opts.Dir, f.hash.HexString(), "0.part")); !os.IsNotExist(err) {
		t.Error(".part must be gone")
	}
}

func TestMarkNotComplete(t *testing.T) {
	f := mkFixture(t, 2*testPL, testPL)
	m := newMgr(t, t.TempDir(), 1<<30, &gone{})
	_, piece := openT(t, m, f)
	writePiece(t, f, piece(0), 0)
	writePiece(t, f, piece(1), 1)
	if err := piece(0).MarkNotComplete(); err != nil {
		t.Fatal(err)
	}
	if piece(0).Completion().Complete || !piece(1).Completion().Complete {
		t.Fatal("completion")
	}
	if m.Used() != testPL {
		t.Fatalf("used %d", m.Used())
	}
	if _, err := os.Stat(filepath.Join(m.opts.Dir, f.hash.HexString(), "0")); !os.IsNotExist(err) {
		t.Error("file must be removed")
	}
	// part data too
	piece(0).WriteAt([]byte("xx"), 0)
	piece(0).MarkNotComplete()
	if m.Used() != testPL {
		t.Fatalf("used %d after part drop", m.Used())
	}
	// not-yet-seen piece is a no-op
	f2 := mkFixture(t, testPL, testPL)
	_, p2 := openT(t, m, f2)
	if err := p2(0).MarkNotComplete(); err != nil {
		t.Fatal(err)
	}
}

func TestEvictionBudgetLRUAndProtection(t *testing.T) {
	if testing.Short() {
		t.Skip("writes ~100 MiB")
	}
	const pl = 1 << 20
	const n = 100
	f := mkFixture(t, n*pl, pl)
	gn := &gone{}
	m := newMgr(t, t.TempDir(), 80<<20, gn) // evicts used-budget+64MiB = 84 pieces
	if m.DiskFree() < 300<<20 {
		t.Skipf("needs ~100 MiB of scratch space; %d MiB free", m.DiskFree()>>20)
	}
	_, piece := openT(t, m, f)
	for i := 0; i < n; i++ {
		writePiece(t, f, piece(i), i)
	}
	// Oldest is piece 0: re-touch it so it becomes the newest, and protect 1..10.
	m.Touch(f.hash, 0)
	pr := m.Protect(f.hash)
	pr.Set([2]int{1, 11})
	m.evictIfNeeded()
	if m.EvictionPasses() != 1 {
		t.Fatalf("passes %d", m.EvictionPasses())
	}
	if m.Used() != 16<<20 || m.EvictedBytes() != 84<<20 || m.EvictedPieces() != 84 {
		t.Fatalf("used %d evicted %d/%d", m.Used(), m.EvictedBytes(), m.EvictedPieces())
	}
	alive := func(i int) bool { return piece(i).Completion().Complete }
	for i := 1; i <= 10; i++ {
		if !alive(i) {
			t.Errorf("protected piece %d evicted", i)
		}
	}
	if !alive(0) {
		t.Error("touched piece 0 evicted")
	}
	// The eviction order is by access: 11..94 (the 84 oldest unprotected) go; 95..99 survive.
	for i := 11; i < 95; i++ {
		if alive(i) {
			t.Errorf("old piece %d survived", i)
		}
	}
	for i := 95; i < n; i++ {
		if !alive(i) {
			t.Errorf("newest piece %d evicted", i)
		}
	}
	got := gn.pieces(f.hash)
	if len(got) != 84 {
		t.Fatalf("OnPiecesGone got %d pieces", len(got))
	}
	// no change when within budget
	m.evictIfNeeded()
	if m.EvictionPasses() != 1 {
		t.Error("second pass should not run")
	}
	// released protection => eligible
	pr.Release()
	m.SetBudget(1)
	m.evictIfNeeded()
	if m.Used() != 0 {
		t.Fatalf("used %d after releasing protection", m.Used())
	}
}

// The small-scale version of the above that fits any disk: with a tiny budget the pass frees
// everything that is not protected, whatever the order.
func TestEvictionKeepsProtectedPieces(t *testing.T) {
	const pl = 1 << 20
	f := mkFixture(t, 8*pl, pl)
	gn := &gone{}
	m := newMgr(t, t.TempDir(), 1, gn)
	_, piece := openT(t, m, f)
	for i := 0; i < 8; i++ {
		writePiece(t, f, piece(i), i)
	}
	pr := m.Protect(f.hash)
	pr.Set([2]int{2, 4}, [2]int{7, 8})
	m.evictIfNeeded()
	for i := 0; i < 8; i++ {
		want := i == 2 || i == 3 || i == 7
		if got := piece(i).Completion().Complete; got != want {
			t.Errorf("piece %d complete=%v want %v", i, got, want)
		}
	}
	if m.Used() != 3*pl || m.EvictedPieces() != 5 {
		t.Errorf("used %d evicted %d", m.Used(), m.EvictedPieces())
	}
	if got := gn.pieces(f.hash); len(got) != 5 {
		t.Errorf("OnPiecesGone %v", got)
	}
	// the survivors still read back
	buf := make([]byte, pl)
	if _, err := piece(3).ReadAt(buf, 0); err != nil || !bytes.Equal(buf, f.data[3*pl:4*pl]) {
		t.Error("protected piece unreadable", err)
	}
}

func TestEvictionStartKick(t *testing.T) {
	const pl = 1 << 20
	f := mkFixture(t, 4*pl, pl)
	gn := &gone{}
	m := newMgr(t, t.TempDir(), 1, gn)
	_, piece := openT(t, m, f)
	for i := 0; i < 4; i++ {
		writePiece(t, f, piece(i), i)
	}
	start(t, m)
	m.Kick()
	waitFor(t, "background eviction", func() bool { return m.Used() == 0 })
	waitFor(t, "callback", func() bool { return len(gn.pieces(f.hash)) == 4 })
}

func TestRemoveAndScanOrphans(t *testing.T) {
	dir := t.TempDir()
	f := mkFixture(t, 2*testPL, testPL)
	m := newMgr(t, dir, 1<<30, &gone{})
	_, piece := openT(t, m, f)
	writePiece(t, f, piece(0), 0)
	if err := m.Remove(f.hash); err != nil {
		t.Fatal(err)
	}
	if m.Used() != 0 {
		t.Fatalf("used %d", m.Used())
	}
	if _, err := os.Stat(filepath.Join(dir, f.hash.HexString())); !os.IsNotExist(err) {
		t.Error("dir must be gone")
	}
}

func TestScanRemovesPartsAndUnknown(t *testing.T) {
	dir := t.TempDir()
	known := mkFixture(t, 2*testPL, testPL)
	other := mkFixture(t, testPL, testPL)
	kd := filepath.Join(dir, known.hash.HexString())
	od := filepath.Join(dir, other.hash.HexString())
	os.MkdirAll(kd, 0o755)
	os.MkdirAll(od, 0o755)
	os.WriteFile(filepath.Join(kd, "0"), known.data[:testPL], 0o644)
	os.WriteFile(filepath.Join(kd, "1.part"), []byte("junk"), 0o644)
	os.WriteFile(filepath.Join(kd, "notapiece"), []byte("junk"), 0o644)
	os.WriteFile(filepath.Join(od, "0"), other.data, 0o644)
	os.MkdirAll(filepath.Join(dir, "not-a-hash"), 0o755)

	m := newMgr(t, dir, 1<<30, &gone{})
	if err := m.Scan(func(h metainfo.Hash) bool { return h == known.hash }); err != nil {
		t.Fatal(err)
	}
	if _, err := os.Stat(od); !os.IsNotExist(err) {
		t.Error("unknown torrent dir kept")
	}
	if _, err := os.Stat(filepath.Join(kd, "1.part")); !os.IsNotExist(err) {
		t.Error(".part kept")
	}
	if _, err := os.Stat(filepath.Join(dir, "not-a-hash")); err != nil {
		t.Error("foreign dir must be left alone")
	}
	if m.Used() != testPL || m.TorrentBytes(known.hash) != testPL {
		t.Fatalf("used %d", m.Used())
	}
	_, piece := openT(t, m, known)
	if !piece(0).Completion().Complete || piece(1).Completion().Complete {
		t.Error("completion after scan")
	}
}

func TestOpenDeletesWrongSizeAndOutOfRange(t *testing.T) {
	dir := t.TempDir()
	f := mkFixture(t, 2*testPL, testPL)
	kd := filepath.Join(dir, f.hash.HexString())
	os.MkdirAll(kd, 0o755)
	os.WriteFile(filepath.Join(kd, "0"), f.data[:testPL-1], 0o644) // wrong size
	os.WriteFile(filepath.Join(kd, "1"), f.data[testPL:], 0o644)   // fine
	os.WriteFile(filepath.Join(kd, "7"), f.data[:testPL], 0o644)   // no such piece
	m := newMgr(t, dir, 1<<30, &gone{})
	if err := m.Scan(func(metainfo.Hash) bool { return true }); err != nil {
		t.Fatal(err)
	}
	_, piece := openT(t, m, f)
	for _, n := range []string{"0", "7"} {
		if _, err := os.Stat(filepath.Join(kd, n)); !os.IsNotExist(err) {
			t.Errorf("file %s kept", n)
		}
	}
	if _, err := os.Stat(filepath.Join(kd, "1")); err != nil {
		t.Error("good file removed")
	}
	if piece(0).Completion().Complete || !piece(1).Completion().Complete {
		t.Error("completion")
	}
	if m.Used() != testPL {
		t.Fatalf("used %d", m.Used())
	}
}

func TestLazyVerifyAfterRestart(t *testing.T) {
	dir := t.TempDir()
	f := mkFixture(t, 3*testPL, testPL)
	m1 := newMgr(t, dir, 1<<30, &gone{})
	ti, piece := openT(t, m1, f)
	for i := 0; i < 3; i++ {
		writePiece(t, f, piece(i), i)
	}
	ti.Close()
	// Corrupt piece 1 keeping its size.
	bad := bytes.Clone(f.data[testPL : 2*testPL])
	bad[100] ^= 0xff
	if err := os.WriteFile(filepath.Join(dir, f.hash.HexString(), "1"), bad, 0o644); err != nil {
		t.Fatal(err)
	}

	gn := &gone{}
	m2, err := New(Options{Dir: dir, Budget: 1 << 30, Logger: slog.New(slog.DiscardHandler), OnPiecesGone: gn.cb})
	if err != nil {
		t.Fatal(err)
	}
	if err := m2.Scan(func(metainfo.Hash) bool { return true }); err != nil {
		t.Fatal(err)
	}
	_, piece = openT(t, m2, f)
	if !piece(1).Completion().Complete {
		t.Fatal("scan trusts the file until read")
	}
	buf := make([]byte, testPL)
	if _, err := piece(1).ReadAt(buf, 0); !errors.Is(err, ErrVerifyFailed) {
		t.Fatalf("want ErrVerifyFailed, got %v", err)
	}
	if _, err := os.Stat(filepath.Join(dir, f.hash.HexString(), "1")); !os.IsNotExist(err) {
		t.Error("corrupt file kept")
	}
	if piece(1).Completion().Complete {
		t.Error("still complete")
	}
	if m2.VerifyFailed() != 1 || m2.Used() != 2*testPL {
		t.Fatalf("failed %d used %d", m2.VerifyFailed(), m2.Used())
	}
	waitFor(t, "OnPiecesGone", func() bool { p := gn.pieces(f.hash); return len(p) == 1 && p[0] == 1 })
	// good ones read fine; verification is counted once per piece
	for _, i := range []int{0, 2, 2} {
		off := i * testPL
		if _, err := piece(i).ReadAt(buf, 0); err != nil || !bytes.Equal(buf, f.data[off:off+testPL]) {
			t.Fatalf("piece %d: %v", i, err)
		}
	}
	if m2.VerifiedOK() != 2 {
		t.Fatalf("verifiedOK %d", m2.VerifiedOK())
	}
	// Re-downloading the piece works.
	writePiece(t, f, piece(1), 1)
	if _, err := piece(1).ReadAt(buf, 0); err != nil || !bytes.Equal(buf, f.data[testPL:2*testPL]) {
		t.Fatal(err)
	}
}

func TestWritesRefusedWhenDiskCritical(t *testing.T) {
	f := mkFixture(t, testPL, testPL)
	m := newMgr(t, t.TempDir(), 1<<30, &gone{})
	_, piece := openT(t, m, f)
	// MinFree 0 never refuses writes, however little is free.
	m.diskFree.Store(1 << 20)
	if _, err := piece(0).WriteAt(f.data[:100], 0); err != nil {
		t.Fatalf("with MinFree 0 a write was refused: %v", err)
	}
	// With a floor, writes are refused below a quarter of it.
	m.SetMinFree(64<<20, 0)
	m.diskFree.Store(1 << 20)
	if _, err := piece(0).WriteAt(f.data, 0); !errors.Is(err, ErrDiskFull) {
		t.Fatalf("got %v", err)
	}
	if m.WritesRefused() != 1 {
		t.Fatal("counter")
	}
}

func TestMinFree(t *testing.T) {
	m := newMgr(t, t.TempDir(), 1, &gone{})
	m.SetMinFree(100, 0)
	if m.MinFree() != 100 {
		t.Fatal(m.MinFree())
	}
	m.SetMinFree(100, 50)
	if want := m.DiskTotal() / 2; m.MinFree() < 100 || (want > 100 && m.MinFree() < want-1) {
		t.Fatalf("minfree %d total %d", m.MinFree(), m.DiskTotal())
	}
}
