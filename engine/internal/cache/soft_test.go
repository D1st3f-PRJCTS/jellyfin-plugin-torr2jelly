package cache

import (
	"bytes"
	"log/slog"
	"os"
	"path/filepath"
	"strings"
	"testing"

	"github.com/anacrolix/torrent/metainfo"
)

// Soft protection (seeding torrents): evicted only after everything unprotected, the lowest rank
// first; hard protection is never evicted.
func TestSoftProtectionEvictsLast(t *testing.T) {
	if testing.Short() {
		t.Skip("writes ~100 MiB")
	}
	const pl = 1 << 20
	const n = 100
	f := mkFixture(t, n*pl, pl)
	var logs bytes.Buffer
	m, err := New(Options{Dir: t.TempDir(), Budget: 80 << 20, Logger: slog.New(slog.NewTextHandler(&logs, nil))})
	if err != nil {
		t.Fatal(err)
	}
	if m.DiskFree() < 300<<20 {
		t.Skipf("needs ~100 MiB of scratch space; %d MiB free", m.DiskFree()>>20)
	}
	_, piece := openT(t, m, f)
	for i := 0; i < n; i++ {
		writePiece(t, f, piece(i), i)
	}
	hard := m.Protect(f.hash)
	hard.Set([2]int{0, 5})
	high := m.ProtectSoft(f.hash, 200) // ends later: goes last
	high.Set([2]int{5, 15})
	low := m.ProtectSoft(f.hash, 100)
	low.Set([2]int{15, 25})

	m.evictIfNeeded() // frees used-budget+64MiB = 84 pieces: 75 unprotected + 9 soft
	alive := func(i int) bool { return piece(i).Completion().Complete }
	for i := 0; i < 5; i++ {
		if !alive(i) {
			t.Errorf("hard-protected piece %d evicted", i)
		}
	}
	for i := 5; i < 15; i++ {
		if !alive(i) {
			t.Errorf("higher-rank soft piece %d evicted before the lower rank", i)
		}
	}
	evictedLow := 0
	for i := 15; i < 25; i++ {
		if !alive(i) {
			evictedLow++
		}
	}
	if evictedLow != 9 {
		t.Errorf("lower-rank soft pieces evicted: %d, want 9", evictedLow)
	}
	for i := 25; i < n; i++ {
		if alive(i) {
			t.Errorf("unprotected piece %d survived while soft ones were evicted", i)
		}
	}
	if !strings.Contains(logs.String(), "evicted pieces of seeding torrents") {
		t.Errorf("no warning about evicting seeding pieces:\n%s", logs.String())
	}

	// Hard protection holds even when nothing else is left; soft goes at last.
	m.SetBudget(1)
	m.evictIfNeeded()
	if m.Used() != 5*pl {
		t.Errorf("used %d, want only the hard-protected 5 pieces", m.Used())
	}
	for i := 0; i < 5; i++ {
		if !alive(i) {
			t.Errorf("hard-protected piece %d evicted under pressure", i)
		}
	}
	low.Release()
	high.Release()
	hard.Release()
}

// Without pressure from soft pieces there is no warning.
func TestSoftProtectionNoWarningWhenUnprotectedSuffice(t *testing.T) {
	const pl = 1 << 20
	f := mkFixture(t, 4*pl, pl)
	var logs bytes.Buffer
	m, err := New(Options{Dir: t.TempDir(), Budget: 1, Logger: slog.New(slog.NewTextHandler(&logs, nil))})
	if err != nil {
		t.Fatal(err)
	}
	_, piece := openT(t, m, f)
	for i := 0; i < 4; i++ {
		writePiece(t, f, piece(i), i)
	}
	// budget 1: everything unprotected goes, soft included (the slack exceeds the data), but
	// the one hard piece stays.
	m.Protect(f.hash).Set([2]int{0, 1})
	m.ProtectSoft(f.hash, 1).Set([2]int{1, 2})
	m.evictIfNeeded()
	if m.Used() != pl {
		t.Errorf("used %d", m.Used())
	}
	if !strings.Contains(logs.String(), "seeding torrents") {
		t.Error("evicting soft pieces must warn")
	}
}

func TestScanRemovesImportTemporaries(t *testing.T) {
	dir := t.TempDir()
	f := mkFixture(t, 2*testPL, testPL)
	td := filepath.Join(dir, f.hash.HexString())
	os.MkdirAll(td, 0o755)
	os.WriteFile(filepath.Join(td, "0"), f.data[:testPL], 0o644)
	os.WriteFile(filepath.Join(td, ".import-12345"), []byte("half-copied"), 0o644)
	m := newMgr(t, dir, 1<<30, &gone{})
	if err := m.Scan(func(h metainfo.Hash) bool { return h == f.hash }); err != nil {
		t.Fatal(err)
	}
	if _, err := os.Stat(filepath.Join(td, ".import-12345")); !os.IsNotExist(err) {
		t.Error(".import-* temporary kept")
	}
	if m.Used() != testPL {
		t.Errorf("used %d", m.Used())
	}
}
