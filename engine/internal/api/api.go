// Package api serves TorrServer's HTTP API (the part the Torr2Jelly plugin and its .strm files use)
// and the service's own endpoints under /t2j.
package api

import (
	"context"
	"encoding/hex"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"log/slog"
	"mime"
	"net"
	"net/http"
	"net/url"
	"os/exec"
	"path"
	"strconv"
	"strings"
	"sync"
	"time"

	"github.com/prometheus/client_golang/prometheus/promhttp"

	"t2j-stream/internal/compat"
	"t2j-stream/internal/config"
	"t2j-stream/internal/engine"
	"t2j-stream/internal/logging"
)

type Server struct {
	e   *engine.Engine
	cfg *config.Config
	log *slog.Logger
	mux *http.ServeMux
	// When set, mutating calls need "Authorization: Bearer <Token>" (or Basic with the token as
	// password). Streams and reads stay open: .strm files carry no credentials.
	Token string

	inflight sync.WaitGroup
	ffpSem   chan struct{}
}

func New(e *engine.Engine, cfg *config.Config, log *slog.Logger) *Server {
	s := &Server{e: e, cfg: cfg, log: log, mux: http.NewServeMux(), ffpSem: make(chan struct{}, 2)}
	m := s.mux
	m.HandleFunc("GET /echo", s.echo)
	m.HandleFunc("POST /torrents", s.torrents)
	m.HandleFunc("POST /torrent/upload", s.upload)
	m.HandleFunc("GET /stream", s.stream)
	m.HandleFunc("GET /stream/{fname...}", s.stream)
	m.HandleFunc("GET /play/{hash}/{id}", s.play)
	m.HandleFunc("POST /settings", s.settings)
	m.HandleFunc("GET /ffp/status", s.ffpStatus)
	m.HandleFunc("GET /ffp/{hash}/{id}", s.ffp)
	m.Handle("GET /metrics", promhttp.HandlerFor(e.M.Registry, promhttp.HandlerOpts{}))
	return s
}

func (s *Server) Mux() *http.ServeMux { return s.mux }

func (s *Server) ServeHTTP(w http.ResponseWriter, r *http.Request) {
	s.inflight.Add(1)
	defer s.inflight.Done()
	s.mux.ServeHTTP(w, r)
}

// Wait waits up to d for the requests being served to finish (after the HTTP server closed their
// connections, streams end promptly).
func (s *Server) Wait(d time.Duration) bool {
	done := make(chan struct{})
	go func() {
		s.inflight.Wait()
		close(done)
	}()
	select {
	case <-done:
		return true
	case <-time.After(d):
		return false
	}
}

func writeJSON(w http.ResponseWriter, code int, v any) {
	buf, err := json.Marshal(v)
	if err != nil {
		http.Error(w, err.Error(), http.StatusInternalServerError)
		return
	}
	w.Header().Set("Content-Type", "application/json; charset=utf-8")
	w.WriteHeader(code)
	w.Write(buf)
}

func writeError(w http.ResponseWriter, code int, msg string) {
	writeJSON(w, code, map[string]string{"error": logging.Redact(msg)})
}

func (s *Server) echo(w http.ResponseWriter, _ *http.Request) {
	w.Header().Set("Content-Type", "text/plain; charset=utf-8")
	io.WriteString(w, s.cfg.EchoVersion)
}

type torrentsReq struct {
	Action   string `json:"action"`
	Link     string `json:"link"`
	Hash     string `json:"hash"`
	Title    string `json:"title"`
	Category string `json:"category"`
	Poster   string `json:"poster"`
	Data     string `json:"data"`
	SaveToDB bool   `json:"save_to_db"`
	// probe: "announce" (the default) is the only mode.
	Mode string `json:"mode"`
}

func (s *Server) torrents(w http.ResponseWriter, r *http.Request) {
	var req torrentsReq
	if err := json.NewDecoder(io.LimitReader(r.Body, 1<<20)).Decode(&req); err != nil {
		writeError(w, http.StatusBadRequest, err.Error())
		return
	}
	switch req.Action {
	case "add", "set", "rem", "drop", "wipe", "probe":
		if !s.authorized(w, r) {
			return
		}
	}
	needHash := func() bool {
		if req.Hash == "" {
			writeError(w, http.StatusBadRequest, "hash is empty")
			return false
		}
		return true
	}
	switch req.Action {
	case "add":
		if req.Link == "" {
			writeError(w, http.StatusBadRequest, "link is empty")
			return
		}
		ctx, cancel := context.WithTimeout(r.Context(), 60*time.Second)
		defer cancel()
		spec, err := s.e.SpecFromLink(ctx, req.Link)
		if err != nil {
			writeError(w, http.StatusBadRequest, "error parse link: "+err.Error())
			return
		}
		st, err := s.e.Add(spec, engine.Meta{Title: req.Title, Poster: req.Poster, Category: req.Category, Data: req.Data, Save: req.SaveToDB})
		if err != nil {
			writeError(w, http.StatusInternalServerError, "error adding torrent: "+err.Error())
			return
		}
		writeJSON(w, http.StatusOK, st)
	case "get":
		if !needHash() {
			return
		}
		st := s.e.Get(req.Hash)
		if st == nil {
			w.WriteHeader(http.StatusNotFound)
			return
		}
		writeJSON(w, http.StatusOK, st)
	case "set":
		if !needHash() {
			return
		}
		s.e.Set(req.Hash, engine.Meta{Title: req.Title, Poster: req.Poster, Category: req.Category, Data: req.Data})
		w.WriteHeader(http.StatusOK)
	case "rem":
		if !needHash() {
			return
		}
		s.e.Remove(req.Hash)
		w.WriteHeader(http.StatusOK)
	case "list":
		list := s.e.List()
		if list == nil {
			list = []compat.TorrentStatus{}
		}
		writeJSON(w, http.StatusOK, list)
	case "drop":
		if !needHash() {
			return
		}
		s.e.Drop(req.Hash)
		w.WriteHeader(http.StatusOK)
	case "wipe":
		for _, st := range s.e.List() {
			s.e.Remove(st.Hash)
		}
		w.WriteHeader(http.StatusOK)
	case "probe":
		// Not in TorrServer: announce a stored torrent to its trackers once (engine.Probe).
		if !needHash() {
			return
		}
		if req.Mode != "" && req.Mode != "announce" {
			writeError(w, http.StatusBadRequest, fmt.Sprintf("unknown mode: %q", req.Mode))
			return
		}
		res, err := s.e.Probe(req.Hash)
		switch {
		case errors.Is(err, engine.ErrNotFound):
			w.WriteHeader(http.StatusNotFound)
		case errors.Is(err, engine.ErrProbeBusy):
			// One probe at a time; the caller comes back rather than holding a request open.
			w.Header().Set("Retry-After", strconv.Itoa(engine.ProbeBusyRetry))
			writeError(w, http.StatusTooManyRequests, err.Error())
		case err != nil:
			writeError(w, http.StatusServiceUnavailable, err.Error())
		default:
			writeJSON(w, http.StatusOK, res)
		}
	default:
		writeError(w, http.StatusBadRequest, fmt.Sprintf("unknown action: %q", req.Action))
	}
}

// upload is TorrServer's /torrent/upload: one or more .torrent files in any multipart field.
// "save" present means save (whatever its value, as in TorrServer).
func (s *Server) upload(w http.ResponseWriter, r *http.Request) {
	if !s.authorized(w, r) {
		return
	}
	if err := r.ParseMultipartForm(32 << 20); err != nil {
		w.WriteHeader(http.StatusBadRequest)
		return
	}
	defer r.MultipartForm.RemoveAll()
	form := r.MultipartForm
	first := func(k string) string {
		if v := form.Value[k]; len(v) > 0 {
			return v[0]
		}
		return ""
	}
	_, save := form.Value["save"]
	meta := engine.Meta{Title: first("title"), Category: first("category"), Poster: first("poster"), Data: first("data"), Save: save}
	var stats []*compat.TorrentStatus
	for _, fhs := range form.File {
		for _, fh := range fhs {
			f, err := fh.Open()
			if err != nil {
				s.log.Warn("upload: opening part", "err", err)
				continue
			}
			spec, err := engine.SpecFromTorrentFile(f)
			f.Close()
			if err != nil {
				s.log.Warn("upload: not a torrent file", "err", err)
				continue
			}
			spec.Source = "upload"
			st, err := s.e.Add(spec, meta)
			if err != nil {
				s.log.Warn("upload: adding torrent", "hash", spec.InfoHash.HexString(), "err", err)
				continue
			}
			stats = append(stats, st)
		}
	}
	if len(stats) == 1 {
		writeJSON(w, http.StatusOK, stats[0])
		return
	}
	writeJSON(w, http.StatusOK, stats)
}

type settingsReq struct {
	Action string                     `json:"action"`
	Sets   map[string]json.RawMessage `json:"sets"`
}

func (s *Server) settings(w http.ResponseWriter, r *http.Request) {
	var req settingsReq
	if err := json.NewDecoder(io.LimitReader(r.Body, 1<<20)).Decode(&req); err != nil {
		w.WriteHeader(http.StatusBadRequest)
		return
	}
	if req.Action == "set" || req.Action == "def" {
		if !s.authorized(w, r) {
			return
		}
	}
	switch req.Action {
	case "get":
		writeJSON(w, http.StatusOK, s.e.Settings())
	case "set":
		if req.Sets == nil {
			writeError(w, http.StatusBadRequest, "sets is empty")
			return
		}
		if err := s.e.ApplySettings(req.Sets); err != nil {
			writeError(w, http.StatusBadRequest, err.Error())
			return
		}
		w.WriteHeader(http.StatusOK)
	case "def":
		s.e.ResetSettings()
		w.WriteHeader(http.StatusOK)
	default:
		w.WriteHeader(http.StatusBadRequest)
	}
}

// unescapeQuery decodes a query value once more, as TorrServer's /stream does; a value whose "%"
// is not an escape is kept.
func unescapeQuery(v string) string {
	if u, err := url.QueryUnescape(v); err == nil {
		return u
	}
	return v
}

func (s *Server) stream(w http.ResponseWriter, r *http.Request) {
	q := r.URL.Query()
	link := q.Get("link")
	_, play := q["play"]
	_, stat := q["stat"]
	_, save := q["save"]
	_, preload := q["preload"]
	_, m3u := q["m3u"]
	if link == "" {
		writeError(w, http.StatusBadRequest, "link should not be empty")
		return
	}
	link = unescapeQuery(link)
	meta := engine.Meta{Title: unescapeQuery(q.Get("title")), Poster: unescapeQuery(q.Get("poster")), Category: unescapeQuery(q.Get("category")), Save: save}

	h, ok := engine.ParseHash(link)
	// Without credentials /stream only plays what is already there (a .strm carries a bare hash):
	// adding by magnet or link, and saving, are mutations.
	if (!ok || save) && !s.authorized(w, r) {
		return
	}
	if !ok {
		ctx, cancel := context.WithTimeout(r.Context(), 60*time.Second)
		spec, err := s.e.SpecFromLink(ctx, link)
		cancel()
		if err != nil {
			writeError(w, http.StatusBadRequest, "error parse link: "+err.Error())
			return
		}
		h = spec.InfoHash
		if s.e.Get(h.HexString()) == nil || save {
			if _, err := s.e.Add(spec, meta); err != nil {
				writeError(w, http.StatusInternalServerError, "error adding torrent: "+err.Error())
				return
			}
		}
	} else if save {
		s.e.Save(h, meta)
	}

	index := -1
	if v, err := strconv.Atoi(q.Get("index")); err == nil {
		index = v
	}

	// HEAD of a file of a stored torrent is answered from the stored info, without loading the
	// torrent into the swarm (players probe before they play).
	if r.Method == http.MethodHead && play && !stat {
		if files := s.e.StoredFiles(h.HexString()); files != nil {
			if f := pickFile(files, index); f != nil {
				s.serveHead(w, r, h.HexString(), *f)
				return
			}
		}
	}

	start := time.Now()
	a, err := s.e.Resolve(r.Context(), h, "stream")
	if err != nil {
		s.startError(w, r, err)
		return
	}
	if len(a.Files()) == 1 {
		index = 1
	}
	if index == -1 && play {
		writeError(w, http.StatusBadRequest, `"index" is empty or wrong`)
		return
	}
	if preload && index > 0 {
		s.e.Preload(a, index)
	}
	switch {
	case stat:
		writeJSON(w, http.StatusOK, s.e.StatusOf(a))
	case m3u:
		writeError(w, http.StatusNotImplemented, "m3u is not supported")
	case play:
		s.serveFile(w, r, a, index, start)
	default:
		w.WriteHeader(http.StatusOK)
	}
}

func pickFile(files []compat.File, id int) *compat.File {
	if len(files) == 1 {
		return &files[0]
	}
	for i := range files {
		if files[i].Id == id {
			return &files[i]
		}
	}
	return nil
}

func (s *Server) play(w http.ResponseWriter, r *http.Request) {
	q := url.Values{}
	q.Set("link", r.PathValue("hash"))
	q.Set("index", r.PathValue("id"))
	q.Set("play", "")
	r2 := r.Clone(r.Context())
	r2.URL.RawQuery = q.Encode()
	s.stream(w, r2)
}

func (s *Server) startError(w http.ResponseWriter, r *http.Request, err error) {
	reason := "error"
	code := http.StatusInternalServerError
	switch {
	case errors.Is(err, engine.ErrNotFound):
		reason, code = "not_found", http.StatusNotFound
	case errors.Is(err, engine.ErrNoInfo):
		reason = "no_metadata"
	case errors.Is(err, context.Canceled):
		reason = "client_gone"
	}
	s.e.M.StreamStartError.WithLabelValues(reason).Inc()
	s.log.Warn("stream not started", "url", redactQuery(r.URL), "reason", reason, "err", err)
	writeError(w, code, err.Error())
}

func etagFor(hash, path string) string {
	return `"` + hex.EncodeToString([]byte(hash+"/"+path)) + `"`
}

func setFileHeaders(w http.ResponseWriter, hash string, f compat.File) {
	h := w.Header()
	h.Set("Content-Type", mimeType(f.Path))
	h.Set("Accept-Ranges", "bytes")
	h.Set("ETag", etagFor(hash, f.Path))
	h.Set("transferMode.dlna.org", "Streaming")
}

func (s *Server) serveHead(w http.ResponseWriter, r *http.Request, hash string, f compat.File) {
	setFileHeaders(w, hash, f)
	ts := s.e.Timestamp(hash)
	http.ServeContent(w, r, path.Base(f.Path), time.Unix(ts, 0), &sizeOnly{size: f.Length})
	s.e.M.StreamsTotal.WithLabelValues(r.Method, strconv.Itoa(statusOf(w))).Inc()
}

// sizeOnly lets http.ServeContent answer HEAD (and its Range handling) without data.
type sizeOnly struct {
	size, pos int64
}

func (z *sizeOnly) Read([]byte) (int, error) { return 0, errors.New("no data for HEAD") }
func (z *sizeOnly) Seek(off int64, whence int) (int64, error) {
	switch whence {
	case io.SeekStart:
		z.pos = off
	case io.SeekCurrent:
		z.pos += off
	case io.SeekEnd:
		z.pos = z.size + off
	}
	return z.pos, nil
}

func (s *Server) serveFile(w http.ResponseWriter, r *http.Request, a *engine.Active, index int, start time.Time) {
	if max := s.e.MaxStreams(); max > 0 && s.e.Streams() >= int64(max) {
		s.e.M.StreamStartError.WithLabelValues("too_many_streams").Inc()
		w.Header().Set("Retry-After", "5")
		writeError(w, http.StatusServiceUnavailable, "too many streams")
		return
	}
	st, err := s.e.OpenStream(r.Context(), a, index)
	if err != nil {
		if errors.Is(err, engine.ErrFileNotFound) {
			s.e.M.StreamStartError.WithLabelValues("file_not_found").Inc()
			http.Error(w, fmt.Sprintf("file with id %v not found", index), http.StatusNotFound)
			return
		}
		s.startError(w, r, err)
		return
	}
	defer st.Close()
	setFileHeaders(w, st.Hash(), st.File)
	tw := &trackingWriter{ResponseWriter: w, start: start}
	s.e.M.StreamsActive.Inc()
	http.ServeContent(tw, r, path.Base(st.File.Path), time.Unix(s.e.Timestamp(st.Hash()), 0), st)
	s.e.M.StreamsActive.Dec()

	code := tw.code
	if code == 0 {
		code = http.StatusOK
	}
	s.e.M.StreamsTotal.WithLabelValues(r.Method, strconv.Itoa(code)).Inc()
	s.e.M.StreamBytes.Add(float64(tw.bytes))
	var ttfb time.Duration
	if !tw.first.IsZero() {
		ttfb = tw.first.Sub(start)
		label := "cold"
		if st.Warm {
			label = "warm"
		}
		s.e.M.StreamTTFB.WithLabelValues(label).Observe(ttfb.Seconds())
	}
	s.log.Info("stream",
		"hash", st.Hash(), "file", st.File.Id, "method", r.Method, "range", r.Header.Get("Range"), "status", code,
		"bytes", tw.bytes, "ttfb_ms", ttfb.Milliseconds(), "duration_ms", time.Since(start).Milliseconds(),
		"warm", st.Warm, "stalls", st.Stalls, "stall_ms", st.StallTime.Milliseconds(), "peers", st.ActivePeers(),
		"client_gone", r.Context().Err() != nil, "remote", r.RemoteAddr)
}

type trackingWriter struct {
	http.ResponseWriter
	start time.Time
	first time.Time
	code  int
	bytes int64
}

func (t *trackingWriter) WriteHeader(code int) {
	if t.code == 0 {
		t.code = code
	}
	t.ResponseWriter.WriteHeader(code)
}

func (t *trackingWriter) Write(p []byte) (int, error) {
	if t.code == 0 {
		t.code = http.StatusOK
	}
	if t.first.IsZero() && len(p) > 0 {
		t.first = time.Now()
	}
	n, err := t.ResponseWriter.Write(p)
	t.bytes += int64(n)
	return n, err
}

func (t *trackingWriter) Unwrap() http.ResponseWriter { return t.ResponseWriter }

func statusOf(w http.ResponseWriter) int {
	if t, ok := w.(*trackingWriter); ok && t.code != 0 {
		return t.code
	}
	return http.StatusOK
}

func redactQuery(u *url.URL) string {
	c := *u
	q := c.Query()
	if l := q.Get("link"); l != "" && !strings.HasPrefix(l, "magnet:") {
		if _, ok := engine.ParseHash(l); !ok {
			q.Set("link", "(redacted)")
		}
	}
	c.RawQuery = q.Encode()
	return c.RequestURI()
}

var videoTypes = map[string]string{
	".mkv": "video/x-matroska", ".mk3d": "video/x-matroska", ".mka": "audio/x-matroska",
	".mp4": "video/mp4", ".m4v": "video/mp4", ".m4a": "audio/mp4", ".mov": "video/quicktime",
	".avi": "video/x-msvideo", ".webm": "video/webm", ".ts": "video/mp2t", ".m2ts": "video/mp2t",
	".mts": "video/mp2t", ".mpg": "video/mpeg", ".mpeg": "video/mpeg", ".vob": "video/mpeg",
	".wmv": "video/x-ms-wmv", ".flv": "video/x-flv", ".ogv": "video/ogg", ".3gp": "video/3gpp",
	".mp3": "audio/mpeg", ".flac": "audio/flac", ".ogg": "audio/ogg", ".opus": "audio/opus",
	".wav": "audio/wav", ".aac": "audio/aac", ".ac3": "audio/ac3", ".dts": "audio/vnd.dts",
	".srt": "application/x-subrip", ".ass": "text/x-ssa", ".ssa": "text/x-ssa", ".vtt": "text/vtt",
}

// mimeType is set explicitly so http.ServeContent never sniffs (which would read data, and for a
// HEAD load the torrent).
func mimeType(p string) string {
	ext := strings.ToLower(path.Ext(p))
	if t, ok := videoTypes[ext]; ok {
		return t
	}
	if t := mime.TypeByExtension(ext); t != "" {
		return t
	}
	return "application/octet-stream"
}

func (s *Server) ffprobePath() string {
	if s.cfg.FFProbePath != "" {
		if p, err := exec.LookPath(s.cfg.FFProbePath); err == nil {
			return p
		}
		return ""
	}
	if p, err := exec.LookPath("ffprobe"); err == nil {
		return p
	}
	return ""
}

func (s *Server) ffpStatus(w http.ResponseWriter, _ *http.Request) {
	writeJSON(w, http.StatusOK, map[string]bool{"available": s.ffprobePath() != ""})
}

// ffp runs ffprobe on the file through this server, as TorrServer's /ffp/{hash}/{id}.
func (s *Server) ffp(w http.ResponseWriter, r *http.Request) {
	bin := s.ffprobePath()
	if bin == "" {
		writeError(w, http.StatusNotFound, "ffprobe binary not found")
		return
	}
	select {
	case s.ffpSem <- struct{}{}:
		defer func() { <-s.ffpSem }()
	default:
		w.Header().Set("Retry-After", "5")
		writeError(w, http.StatusTooManyRequests, "ffprobe is busy")
		return
	}
	hash, id := r.PathValue("hash"), r.PathValue("id")
	if _, ok := engine.ParseHash(hash); !ok {
		writeError(w, http.StatusNotFound, "link should not be empty")
		return
	}
	if _, err := strconv.Atoi(id); err != nil {
		writeError(w, http.StatusNotFound, "link should not be empty")
		return
	}
	ctx, cancel := context.WithTimeout(r.Context(), time.Minute)
	defer cancel()
	src := s.loopbackURL() + "/play/" + hash + "/" + id
	out, err := exec.CommandContext(ctx, bin, "-v", "quiet", "-print_format", "json", "-show_format", "-show_streams", src).Output()
	if err != nil {
		writeError(w, http.StatusBadRequest, "error getting data: "+err.Error())
		return
	}
	w.Header().Set("Content-Type", "application/json; charset=utf-8")
	w.Write(out)
}

func (s *Server) loopbackURL() string {
	addr := s.cfg.HTTPAddr
	host, port, err := net.SplitHostPort(addr)
	if err != nil {
		return "http://127.0.0.1:8090"
	}
	if host == "" || host == "0.0.0.0" || host == "::" {
		host = "127.0.0.1"
	}
	return "http://" + net.JoinHostPort(host, port)
}
