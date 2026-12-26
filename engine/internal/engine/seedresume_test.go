package engine

import (
	"io"
	"os"
	"path/filepath"
	"reflect"
	"strconv"
	"testing"
	"time"

	"t2j-stream/internal/config"
	"t2j-stream/internal/store"
)

func TestSeedLimits(t *testing.T) {
	r := seedCand{incomplete: true, ruled: true}
	inc := seedCand{incomplete: true}
	full := seedCand{}
	cases := []struct {
		name        string
		cands       []seedCand
		max, maxInc int
		keep        []bool
		reason      []string
		ruled       int
	}{
		{"rule-owed are never dropped, even past max_active", []seedCand{r, r, r, full}, 2, 1,
			[]bool{true, true, true, false}, []string{"", "", "", "seed-limit"}, 3},
		{"rule-owed take their slots first, whatever the order", []seedCand{full, inc, r, r}, 3, 5,
			[]bool{true, false, true, true}, []string{"", "seed-limit", "", ""}, 2},
		{"max_incomplete counts incomplete kept, not all", []seedCand{full, full, inc, inc}, 10, 1,
			[]bool{true, true, true, false}, []string{"", "", "", "seed-limit-incomplete"}, 0},
		{"rule-owed incomplete do not use the incomplete slots", []seedCand{r, inc, inc, full}, 10, 1,
			[]bool{true, true, false, true}, []string{"", "", "seed-limit-incomplete", ""}, 1},
		{"no limits", []seedCand{inc, inc, full}, 0, 0,
			[]bool{true, true, true}, []string{"", "", ""}, 0},
	}
	for _, c := range cases {
		keep, reason, ruled := seedLimits(c.cands, c.max, c.maxInc)
		if !reflect.DeepEqual(keep, c.keep) || !reflect.DeepEqual(reason, c.reason) || ruled != c.ruled {
			t.Errorf("%s: keep %v reason %q ruled %d", c.name, keep, reason, ruled)
		}
	}
}

// After a restart, resumeSeeding applies the live limits: rule-owed torrents always resume and
// take their slots first, max_incomplete counts the incomplete ones resumed, max_active the rest.
func TestResumeSeedingFollowsLiveLimits(t *testing.T) {
	type tc struct {
		name           string
		max, maxInc    int
		wantLoaded     int
		wantRuledAll   bool
		wantOverLimits int
	}
	for _, c := range []tc{
		{"rule-owed past max_active", 2, 1, 3, true, 3},
		{"incomplete limit counts incomplete", 10, 1, 5, true, 1},
	} {
		t.Run(c.name, func(t *testing.T) {
			dir := t.TempDir()
			st, err := store.Open(dir)
			if err != nil {
				t.Fatal(err)
			}
			defer st.Close()
			cfg := testCfg(t, dir)
			cfg.SeedResume = true
			cfg.SeedMaxActive, cfg.SeedMaxIncomplete = c.max, c.maxInc
			cfg.SeedRules = []config.SeedRule{{TrackerHost: "hr.example", Ratio: 0, Hours: 168}}

			until := time.Now().Add(24 * time.Hour).Unix()
			add := func(name, tracker string, piecesOnDisk int, untilOff int64) string {
				s := mkSynth(t, name, 2, 16384, false)
				r := s.rec([][]string{{tracker}}, false)
				r.SeedUntil, r.Downloaded = until+untilOff, s.size
				if err := st.Put(r, s.info); err != nil {
					t.Fatal(err)
				}
				pd := filepath.Join(cfg.CacheDir, s.hash.HexString())
				os.MkdirAll(pd, 0o755)
				for i := 0; i < piecesOnDisk; i++ {
					os.WriteFile(filepath.Join(pd, strconv.Itoa(i)), s.pieces[i], 0o644)
				}
				return s.hash.HexString()
			}
			var ruled []string
			for i := 0; i < 3; i++ {
				ruled = append(ruled, add("Ruled"+strconv.Itoa(i), "http://tracker.hr.example/announce", 1, int64(-i)))
			}
			add("Inc0", "http://other.example/announce", 1, 100)
			add("Inc1", "http://other.example/announce", 1, 50)
			add("Full", "http://other.example/announce", 2, 10)

			logs := &syncBuf{}
			e := newEngineOn(t, st, cfg, io.Writer(logs))
			defer e.Close()
			e.Start()
			waitUntil(t, "seeding resumed", func() bool {
				return containsLog(logs, "seeding resumed after restart")
			})
			loaded, _ := e.counts()
			if loaded != c.wantLoaded {
				t.Errorf("loaded %d, want %d\n%s", loaded, c.wantLoaded, logs.String())
			}
			if c.wantRuledAll {
				e.mu.Lock()
				for _, h := range ruled {
					hh, _ := ParseHash(h)
					if e.active[hh] == nil {
						t.Errorf("rule-owed torrent %s not resumed", h)
					}
				}
				e.mu.Unlock()
			}
			if want := "over_limits=" + strconv.Itoa(c.wantOverLimits); !containsLog(logs, want) {
				t.Errorf("want %q in the log:\n%s", want, logs.String())
			}
			if c.max < 3 && !containsLog(logs, "more torrents owed seeding by tracker rules") {
				t.Error("no warning about rule-owed torrents over max_active")
			}
		})
	}
}

func containsLog(b *syncBuf, s string) bool {
	return len(s) > 0 && indexOf(b.String(), s) >= 0
}

func indexOf(s, sub string) int {
	for i := 0; i+len(sub) <= len(s); i++ {
		if s[i:i+len(sub)] == sub {
			return i
		}
	}
	return -1
}
