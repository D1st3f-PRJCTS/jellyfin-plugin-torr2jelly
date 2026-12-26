package api

import (
	"crypto/subtle"
	"encoding/json"
	"errors"
	"io"
	"net/http"
	"os"
	"path/filepath"
	"runtime"
	"strings"
	"time"

	"t2j-stream/internal/config"
	"t2j-stream/internal/engine"
	"t2j-stream/internal/importer"
)

// APIVersion is the version of the management API (/t2j) and of the config format.
const APIVersion = 1

// Build information, set by main.
var Commit = "unknown"

type VersionInfo struct {
	Version   string `json:"version"`
	API       int    `json:"api"`
	Commit    string `json:"commit"`
	Go        string `json:"go"`
	Anacrolix string `json:"anacrolix"`
	OS        string `json:"os"`
	Arch      string `json:"arch"`
}

func Version() VersionInfo {
	return VersionInfo{
		Version:   config.Version,
		API:       APIVersion,
		Commit:    Commit,
		Go:        runtime.Version(),
		Anacrolix: engine.AnacrolixVersion(),
		OS:        runtime.GOOS,
		Arch:      runtime.GOARCH,
	}
}

// Manage holds what the management endpoints need from main.
type Manage struct {
	InstanceID string
	StartedAt  time.Time
	Token      string
	Shutdown   func()
}

// RegisterManage adds the /t2j endpoints.
func (s *Server) RegisterManage(m *Manage) {
	auth := func(h http.HandlerFunc) http.HandlerFunc {
		return func(w http.ResponseWriter, r *http.Request) {
			if s.authorized(w, r) {
				h(w, r)
			}
		}
	}
	if m.Token != "" {
		s.Token = m.Token
	}
	s.mux.HandleFunc("GET /t2j/version", func(w http.ResponseWriter, r *http.Request) {
		writeJSON(w, http.StatusOK, Version())
	})
	s.mux.HandleFunc("GET /t2j/health", func(w http.ResponseWriter, r *http.Request) {
		h := s.e.Health()
		v := Version()
		writeJSON(w, http.StatusOK, map[string]any{
			"status":        h.Status,
			"status_reason": h.StatusReason,
			"version":       v.Version,
			"api":           v.API,
			"pid":           os.Getpid(),
			"instance_id":   m.InstanceID,
			"started_at":    m.StartedAt.UTC().Format(time.RFC3339),
			"uptime_s":      int64(time.Since(m.StartedAt).Seconds()),
			"data_dir":      s.cfg.DataDir,
			"cache_dir":     s.cfg.CacheDir,
			"streams":       h.Streams,
			"torrents":      h.Torrents,
			"cache":         h.Cache,
			"network":       h.Network,
		})
	})
	s.mux.HandleFunc("POST /t2j/shutdown", auth(func(w http.ResponseWriter, r *http.Request) {
		writeJSON(w, http.StatusAccepted, map[string]string{"status": "shutting down"})
		go m.Shutdown()
	}))
	s.mux.HandleFunc("POST /t2j/import/torrserver", auth(s.importTorrServer))
	s.mux.HandleFunc("POST /t2j/import/torrserver-cache", auth(func(w http.ResponseWriter, r *http.Request) {
		var req struct {
			Path   string   `json:"path"`
			Hashes []string `json:"hashes"`
		}
		if err := json.NewDecoder(io.LimitReader(r.Body, 4<<20)).Decode(&req); err != nil {
			writeError(w, http.StatusBadRequest, err.Error())
			return
		}
		if err := s.e.ImportTorrServerCache(req.Path, req.Hashes); err != nil {
			code := http.StatusBadRequest
			if errors.Is(err, engine.ErrImportRunning) {
				code = http.StatusConflict
			}
			writeError(w, code, err.Error())
			return
		}
		writeJSON(w, http.StatusAccepted, s.e.CacheImportStatus())
	}))
	s.mux.HandleFunc("GET /t2j/import/status", func(w http.ResponseWriter, r *http.Request) {
		writeJSON(w, http.StatusOK, s.e.CacheImportStatus())
	})
	s.mux.HandleFunc("GET /t2j/config", func(w http.ResponseWriter, r *http.Request) {
		writeJSON(w, http.StatusOK, s.e.ConfigView())
	})
	s.mux.HandleFunc("PATCH /t2j/config", auth(func(w http.ResponseWriter, r *http.Request) {
		body, err := io.ReadAll(io.LimitReader(r.Body, 1<<20))
		if err != nil {
			writeError(w, http.StatusBadRequest, err.Error())
			return
		}
		res, err := s.e.PatchConfig(body)
		if err != nil {
			code := http.StatusInternalServerError
			if errors.Is(err, engine.ErrBadConfig) {
				code = http.StatusBadRequest
			}
			writeError(w, code, err.Error())
			return
		}
		writeJSON(w, http.StatusOK, res)
	}))
	// The BitTorrent client's own status dump (trackers, peers, pieces), for debugging.
	s.mux.HandleFunc("GET /t2j/debug/client", auth(func(w http.ResponseWriter, r *http.Request) {
		w.Header().Set("Content-Type", "text/plain; charset=utf-8")
		s.e.Client().WriteStatus(w)
	}))
}

// importTorrServer takes a copy of TorrServer's config.db as multipart field "db", or a JSON body
// {"path": "/abs/config.db"} naming one the service can read.
func (s *Server) importTorrServer(w http.ResponseWriter, r *http.Request) {
	path := ""
	if ct := r.Header.Get("Content-Type"); len(ct) >= 19 && ct[:19] == "multipart/form-data" {
		if err := r.ParseMultipartForm(64 << 20); err != nil {
			writeError(w, http.StatusBadRequest, err.Error())
			return
		}
		defer r.MultipartForm.RemoveAll()
		f, _, err := r.FormFile("db")
		if err != nil {
			writeError(w, http.StatusBadRequest, "multipart field \"db\" is required")
			return
		}
		defer f.Close()
		tmp, err := os.CreateTemp(s.cfg.DataDir, "torrserver-import-*.db")
		if err != nil {
			writeError(w, http.StatusInternalServerError, err.Error())
			return
		}
		defer os.Remove(tmp.Name())
		if _, err := io.Copy(tmp, f); err != nil {
			tmp.Close()
			writeError(w, http.StatusInternalServerError, err.Error())
			return
		}
		tmp.Close()
		path = tmp.Name()
	} else {
		var req struct {
			Path string `json:"path"`
		}
		if err := json.NewDecoder(io.LimitReader(r.Body, 1<<16)).Decode(&req); err != nil || !filepath.IsAbs(req.Path) {
			writeError(w, http.StatusBadRequest, `body {"path": "/absolute/config.db"} or multipart field "db" is required`)
			return
		}
		path = req.Path
	}
	res, err := importer.FromTorrServerDB(path, s.e.Store())
	if err != nil {
		writeError(w, http.StatusBadRequest, err.Error())
		return
	}
	s.log.Info("imported TorrServer database", "imported", res.Imported, "updated", res.Updated, "skipped", res.Skipped)
	writeJSON(w, http.StatusOK, res)
}

// authorized checks the token, writing 401 when it is wrong. Accepts Bearer, or Basic with any user
// name and the token as password.
func (s *Server) authorized(w http.ResponseWriter, r *http.Request) bool {
	if s.Token == "" {
		return true
	}
	got := ""
	h := r.Header.Get("Authorization")
	if strings.HasPrefix(h, "Bearer ") {
		got = strings.TrimSpace(h[len("Bearer "):])
	} else if _, pass, ok := r.BasicAuth(); ok {
		got = pass
	}
	if subtle.ConstantTimeCompare([]byte(got), []byte(s.Token)) == 1 {
		return true
	}
	w.Header().Set("WWW-Authenticate", `Basic realm="t2j-stream"`)
	writeError(w, http.StatusUnauthorized, "unauthorized")
	return false
}
