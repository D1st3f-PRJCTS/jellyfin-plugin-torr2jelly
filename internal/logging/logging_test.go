package logging

import (
	"fmt"
	"log/slog"
	"os"
	"path/filepath"
	"strings"
	"testing"
)

func TestRotating(t *testing.T) {
	dir := t.TempDir()
	p := filepath.Join(dir, "engine.log")
	r, err := NewRotating(p, 100, 3)
	if err != nil {
		t.Fatal(err)
	}
	line := func(i int) []byte { return []byte(fmt.Sprintf("%02d %s\n", i, strings.Repeat("x", 36))) } // 40 bytes
	for i := 0; i < 20; i++ {
		if n, err := r.Write(line(i)); err != nil || n != 40 {
			t.Fatal(n, err)
		}
	}
	r.Close()
	es, _ := os.ReadDir(dir)
	names := map[string]bool{}
	for _, e := range es {
		names[e.Name()] = true
		if st, _ := e.Info(); st.Size() > 100 {
			t.Errorf("%s is %d bytes, over the max", e.Name(), st.Size())
		}
	}
	// the current file plus at most keep (3) older ones
	if len(names) > 4 || !names["engine.log"] || !names["engine.log.1"] || !names["engine.log.3"] || names["engine.log.4"] {
		t.Fatalf("files %v", names)
	}
	// newest lines are in the current file, older ones in higher numbers
	cur, _ := os.ReadFile(p)
	one, _ := os.ReadFile(p + ".1")
	if !strings.Contains(string(cur), "19 ") || strings.Contains(string(one), "19 ") || !strings.Contains(string(one), "17 ") {
		t.Errorf("order: current %q one %q", cur, one)
	}
	// reopening appends and keeps size accounting
	r, _ = NewRotating(p, 100, 3)
	defer r.Close()
	if _, err := r.Write(line(99)); err != nil {
		t.Fatal(err)
	}
	if _, err := r.Write([]byte("short\n")); err != nil {
		t.Fatal(err)
	}
	if _, err := r.Write(line(98)); err != nil { // would pass 100: rotates first
		t.Fatal(err)
	}
	if st, _ := os.Stat(p); st.Size() > 100 {
		t.Errorf("size %d", st.Size())
	}
	// write after Close fails cleanly
	r.Close()
	if _, err := r.Write([]byte("x")); err == nil {
		t.Error("write on a closed file")
	}
}

func TestRotatingKeepOne(t *testing.T) {
	dir := t.TempDir()
	r, _ := NewRotating(filepath.Join(dir, "a.log"), 10, 1)
	defer r.Close()
	for i := 0; i < 10; i++ {
		r.Write([]byte("123456789\n"))
	}
	if es, _ := os.ReadDir(dir); len(es) != 2 {
		t.Errorf("keep=1 left %d files", len(es))
	}
}

func TestNewLoggerLevelAndFormat(t *testing.T) {
	p := filepath.Join(t.TempDir(), "l.log")
	log, lvl, closer, err := New("warn", "text", p)
	if err != nil {
		t.Fatal(err)
	}
	log.Info("hidden")
	log.Warn("shown", "k", "v")
	lvl.Set(slog.LevelDebug)
	log.Debug("now visible")
	closer.Close()
	b, _ := os.ReadFile(p)
	s := string(b)
	if strings.Contains(s, "hidden") || !strings.Contains(s, "shown") || !strings.Contains(s, "k=v") || !strings.Contains(s, "now visible") {
		t.Errorf("%q", s)
	}
	for in, want := range map[string]slog.Level{"debug": slog.LevelDebug, "WARN": slog.LevelWarn, "warning": slog.LevelWarn, "error": slog.LevelError, "": slog.LevelInfo, "zzz": slog.LevelInfo} {
		if ParseLevel(in) != want {
			t.Errorf("ParseLevel(%q)", in)
		}
	}
	// json by default
	p2 := filepath.Join(t.TempDir(), "j.log")
	log, _, closer, _ = New("info", "json", p2)
	log.Info("x")
	closer.Close()
	if b, _ := os.ReadFile(p2); !strings.HasPrefix(string(b), "{") {
		t.Errorf("%q", b)
	}
	if _, _, _, err := New("info", "json", filepath.Join(t.TempDir(), "no", "such", "dir", "l.log")); err == nil {
		t.Error("unwritable log accepted")
	}
}
