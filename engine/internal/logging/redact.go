package logging

import (
	"context"
	"fmt"
	"log/slog"
	"regexp"
	"strings"
)

// Tracker URLs carry passkeys in their path or query, magnet links carry trackers in tr=, and
// links to .torrent files carry indexer API keys: none of that goes into a log line or an error
// answer. URLs keep scheme and host only; magnet links keep their info-hash.
var (
	urlRe    = regexp.MustCompile(`(?i)\b((?:https?|udp[46]?|wss?)://[^\s/?#"'<>]+)([/?#][^\s"'<>]*)?`)
	magnetRe = regexp.MustCompile(`(?i)magnet:\?[^\s"'<>]*`)
	btihRe   = regexp.MustCompile(`(?i)xt=urn:btih:[0-9a-z]+`)
)

// Redact removes secrets from s.
func Redact(s string) string {
	if !strings.Contains(s, "://") && !strings.Contains(strings.ToLower(s), "magnet:") {
		return s
	}
	s = magnetRe.ReplaceAllStringFunc(s, func(m string) string {
		if x := btihRe.FindString(m); x != "" {
			return "magnet:?" + x + "&…"
		}
		return "magnet:?…"
	})
	return urlRe.ReplaceAllStringFunc(s, func(m string) string {
		sub := urlRe.FindStringSubmatch(m)
		if sub[2] == "" || sub[2] == "/" {
			return m
		}
		return sub[1] + "/…"
	})
}

// redactHandler applies Redact to the message and every string or error attribute.
type redactHandler struct{ h slog.Handler }

// NewRedacting wraps h.
func NewRedacting(h slog.Handler) slog.Handler { return redactHandler{h} }

func (r redactHandler) Enabled(ctx context.Context, l slog.Level) bool { return r.h.Enabled(ctx, l) }

func (r redactHandler) Handle(ctx context.Context, rec slog.Record) error {
	out := slog.NewRecord(rec.Time, rec.Level, Redact(rec.Message), rec.PC)
	rec.Attrs(func(a slog.Attr) bool {
		out.AddAttrs(redactAttr(a))
		return true
	})
	return r.h.Handle(ctx, out)
}

func (r redactHandler) WithAttrs(as []slog.Attr) slog.Handler {
	red := make([]slog.Attr, len(as))
	for i, a := range as {
		red[i] = redactAttr(a)
	}
	return redactHandler{r.h.WithAttrs(red)}
}

func (r redactHandler) WithGroup(name string) slog.Handler { return redactHandler{r.h.WithGroup(name)} }

func redactAttr(a slog.Attr) slog.Attr {
	v := a.Value.Resolve()
	switch v.Kind() {
	case slog.KindString:
		return slog.String(a.Key, Redact(v.String()))
	case slog.KindGroup:
		g := v.Group()
		out := make([]slog.Attr, len(g))
		for i, x := range g {
			out[i] = redactAttr(x)
		}
		return slog.Attr{Key: a.Key, Value: slog.GroupValue(out...)}
	case slog.KindAny:
		switch x := v.Any().(type) {
		case error:
			return slog.String(a.Key, Redact(x.Error()))
		case interface{ String() string }:
			return slog.String(a.Key, Redact(x.String()))
		default:
			// Structs and maps (anacrolix logs some) may hold URLs too: flatten and redact.
			return slog.String(a.Key, Redact(fmt.Sprint(x)))
		}
	}
	return slog.Attr{Key: a.Key, Value: v}
}
