package api

import (
	"crypto/subtle"
	"encoding/json"
	"errors"
	"io"
	"net"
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

func debugOnly(s *Server, h http.HandlerFunc) http.HandlerFunc {
	return func(w http.ResponseWriter, r *http.Request) {
		if s.authorizedDebug(w, r) {
			h(w, r)
		}
	}
}

// RegisterManage adds the /t2j endpoints.
func (s *Server) RegisterManage(m *Manage) {
	admin := func(h http.HandlerFunc) http.HandlerFunc {
		return func(w http.ResponseWriter, r *http.Request) {
			if s.authorizedAdmin(w, r) {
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
	s.mux.HandleFunc("POST /t2j/shutdown", admin(func(w http.ResponseWriter, r *http.Request) {
		writeJSON(w, http.StatusAccepted, map[string]string{"status": "shutting down"})
		go m.Shutdown()
	}))
	s.mux.HandleFunc("POST /t2j/import/torrserver", admin(s.importTorrServer))
	s.mux.HandleFunc("POST /t2j/import/torrserver-cache", admin(func(w http.ResponseWriter, r *http.Request) {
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
	// A suggestion for network.private_tracker_hosts: registered domains of the private torrents'
	// trackers, host names only.
	s.mux.HandleFunc("GET /t2j/trackers/private-hosts", admin(func(w http.ResponseWriter, r *http.Request) {
		writeJSON(w, http.StatusOK, s.e.PrivateTrackerHosts())
	}))
	s.mux.HandleFunc("GET /t2j/config", func(w http.ResponseWriter, r *http.Request) {
		writeJSON(w, http.StatusOK, s.e.ConfigView())
	})
	s.mux.HandleFunc("PATCH /t2j/config", admin(func(w http.ResponseWriter, r *http.Request) {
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
	s.mux.HandleFunc("GET /t2j/debug/client", debugOnly(s, func(w http.ResponseWriter, r *http.Request) {
		w.Header().Set("Content-Type", "text/plain; charset=utf-8")
		s.e.Client().WriteStatus(w)
	}))
}

// importTorrServer takes a copy of TorrServer's config.db as multipart field "db", or a JSON body
// {"path": "/abs/config.db"} naming one the service can read.
func (s *Server) importTorrServer(w http.ResponseWriter, r *http.Request) {
	path, trackersTxt := "", ""
	if ct := r.Header.Get("Content-Type"); strings.HasPrefix(ct, "multipart/form-data") {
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
		if tf, _, err := r.FormFile("trackers_txt"); err == nil {
			b, _ := io.ReadAll(io.LimitReader(tf, 1<<20))
			tf.Close()
			trackersTxt = string(b)
		}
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
			Path            string `json:"path"`
			TrackersTxtPath string `json:"trackers_txt_path"`
		}
		if err := json.NewDecoder(io.LimitReader(r.Body, 1<<16)).Decode(&req); err != nil || !filepath.IsAbs(req.Path) {
			writeError(w, http.StatusBadRequest, `body {"path": "/absolute/config.db"} or multipart field "db" is required`)
			return
		}
		path = req.Path
		if req.TrackersTxtPath != "" {
			b, err := os.ReadFile(req.TrackersTxtPath)
			if err != nil {
				writeError(w, http.StatusBadRequest, "reading trackers_txt_path: "+err.Error())
				return
			}
			trackersTxt = string(b)
		}
	}
	res, err := importer.FromTorrServerDBOpts(path, s.e.Store(), importer.Options{
		TrackersTxt: trackersTxt,
		OnDropped: func(hash string, dropped []string) {
			s.log.Warn("import: TorrServer retrackers dropped from a private torrent", "hash", hash, "dropped", len(dropped))
		},
	})
	if err != nil {
		writeError(w, http.StatusBadRequest, err.Error())
		return
	}
	s.log.Info("imported TorrServer database", "imported", res.Imported, "updated", res.Updated, "skipped", res.Skipped,
		"private_trackers_dropped", res.PrivateTrackersDropped)
	writeJSON(w, http.StatusOK, res)
}

// authorized checks the token, writing 401 when it is wrong. Accepts Bearer, or Basic with any user
// name and the token as password. Without a token everything passes: the engine then listens on
// loopback only (main refuses anything else).
func (s *Server) authorized(w http.ResponseWriter, r *http.Request) bool {
	if s.Token == "" {
		return true
	}
	if s.tokenOK(r) {
		return true
	}
	w.Header().Set("WWW-Authenticate", `Basic realm="t2j-stream"`)
	writeError(w, http.StatusUnauthorized, "unauthorized")
	return false
}

func (s *Server) tokenOK(r *http.Request) bool {
	got := ""
	h := r.Header.Get("Authorization")
	if strings.HasPrefix(h, "Bearer ") {
		got = strings.TrimSpace(h[len("Bearer "):])
	} else if _, pass, ok := r.BasicAuth(); ok {
		got = pass
	}
	return s.Token != "" && subtle.ConstantTimeCompare([]byte(got), []byte(s.Token)) == 1
}

// authorizedAdmin is for configuration, imports and shutdown: the token, or without a token a
// client on this machine.
func (s *Server) authorizedAdmin(w http.ResponseWriter, r *http.Request) bool {
	if s.Token != "" {
		return s.authorized(w, r)
	}
	if fromLoopback(r) {
		return true
	}
	writeError(w, http.StatusForbidden, "set an API token to use this from another machine")
	return false
}

// authorizedDebug: the debug dump holds tracker URLs with passkeys, so it needs a token, always.
func (s *Server) authorizedDebug(w http.ResponseWriter, r *http.Request) bool {
	if s.Token == "" {
		writeError(w, http.StatusForbidden, "the debug endpoints need an API token")
		return false
	}
	return s.authorized(w, r)
}

func fromLoopback(r *http.Request) bool {
	host, _, err := net.SplitHostPort(r.RemoteAddr)
	if err != nil {
		return false
	}
	ip := net.ParseIP(host)
	return ip != nil && ip.IsLoopback()
}
