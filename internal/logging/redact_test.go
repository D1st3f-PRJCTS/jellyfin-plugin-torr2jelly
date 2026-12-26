package logging

import (
	"bytes"
	"errors"
	"fmt"
	"log/slog"
	"strings"
	"testing"
)

func TestRedact(t *testing.T) {
	for _, tc := range []struct{ in, want string }{
		{"plain text", "plain text"},
		{"https://indexer.invalid/api/dl?id=1&apikey=SECRET", "https://indexer.invalid/…"},
		{"get http://tracker.invalid:2710/PASSKEY/announce failed", "get http://tracker.invalid:2710/… failed"},
		{"udp://tracker.invalid:6969/announce?k=SECRET", "udp://tracker.invalid:6969/…"},
		{"wss://tracker.invalid/ws?k=SECRET", "wss://tracker.invalid/…"},
		{"HTTPS://Host.Invalid/Path?K=SECRET", "HTTPS://Host.Invalid/…"},
		{"https://host.invalid", "https://host.invalid"},
		{"https://host.invalid/", "https://host.invalid/"},
		{"Get \"https://host.invalid/x?apikey=SECRET\": dial tcp: lookup host.invalid: no such host",
			"Get \"https://host.invalid/…\": dial tcp: lookup host.invalid: no such host"},
		{"magnet:?xt=urn:btih:ABCDEF0123&dn=Name&tr=http%3A%2F%2Ft.invalid%2Fann%3Fpasskey%3DSECRET", "magnet:?xt=urn:btih:ABCDEF0123&…"},
		{"magnet:?dn=Name&tr=http://t.invalid/a?passkey=SECRET", "magnet:?…"},
		{"link magnet:?xt=urn:btih:AB&tr=udp://t.invalid:1/x end", "link magnet:?xt=urn:btih:AB&… end"},
	} {
		got := Redact(tc.in)
		if got != tc.want {
			t.Errorf("Redact(%q)\n got %q\nwant %q", tc.in, got, tc.want)
		}
		if strings.Contains(got, "SECRET") || strings.Contains(got, "PASSKEY") {
			t.Errorf("secret left in %q", got)
		}
	}
}

type stringer struct{}

func (stringer) String() string { return "https://s.invalid/p?apikey=SECRET" }

func TestRedactingHandler(t *testing.T) {
	var buf bytes.Buffer
	log := slog.New(NewRedacting(slog.NewTextHandler(&buf, nil))).With("pre", "https://w.invalid/x?k=SECRET")
	log.Warn("loading https://m.invalid/a?passkey=SECRET",
		"url", "http://u.invalid/p?k=SECRET",
		"err", fmt.Errorf("Get %q: %w", "https://e.invalid/x?apikey=SECRET", errors.New("refused")),
		"stringer", stringer{},
		slog.Group("g", "inner", "udp://t.invalid:1/ann?k=SECRET", slog.Group("deep", "x", "magnet:?xt=urn:btih:AA&tr=http://t.invalid/?k=SECRET")),
		"n", 42)
	log.WithGroup("grp").Info("m", "k", "https://z.invalid/?k=SECRET")
	out := buf.String()
	if strings.Contains(out, "SECRET") {
		t.Errorf("secret in the log:\n%s", out)
	}
	for _, want := range []string{"https://m.invalid/…", "http://u.invalid/…", "https://e.invalid/…", "https://s.invalid/…",
		"udp://t.invalid:1/…", "magnet:?xt=urn:btih:AA&…", "https://w.invalid/…", "n=42", "grp.k=https://z.invalid/…"} {
		if !strings.Contains(out, want) {
			t.Errorf("missing %q in\n%s", want, out)
		}
	}
}

// Attributes that are neither strings nor errors (maps, structs: anacrolix logs some) are
// flattened and redacted too.
func TestRedactingHandlerAnyValues(t *testing.T) {
	type tr struct {
		URL  string
		N    int
		Tags []string
	}
	var buf bytes.Buffer
	log := slog.New(NewRedacting(slog.NewTextHandler(&buf, nil)))
	log.Info("x", "m", map[string]string{"u": "https://m.invalid/p?apikey=SECRET"}, "s", tr{"http://s.invalid/PASSKEY/announce", 3, []string{"udp://t.invalid:1/a?k=SECRET"}},
		"p", &tr{URL: "https://p.invalid/x?k=SECRET"}, "i", 5, "b", true)
	out := buf.String()
	if strings.Contains(out, "SECRET") || strings.Contains(out, "PASSKEY") {
		t.Errorf("secret in the log: %s", out)
	}
	for _, want := range []string{"https://m.invalid/…", "http://s.invalid/…", "i=5", "b=true"} {
		if !strings.Contains(out, want) {
			t.Errorf("missing %q in %s", want, out)
		}
	}
}
