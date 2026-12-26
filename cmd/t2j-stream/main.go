// Command t2j-stream is the streaming engine of Torr2Jelly: a BitTorrent client that answers the
// part of TorrServer's HTTP API the plugin uses.
//
//	t2j-stream serve --data-dir DIR --cache-dir DIR [--listen 127.0.0.1:8090] [--config FILE]
//	                 [--api-token-file FILE] [--log-file FILE] [--log-level info] [--exit-with-stdin]
//	t2j-stream version
//	t2j-stream import-torrserver --data-dir DIR --db FILE
package main

import (
	"context"
	"crypto/rand"
	"encoding/hex"
	"encoding/json"
	"errors"
	"flag"
	"fmt"
	"io"
	"log/slog"
	"net"
	"net/http"
	"os"
	"os/signal"
	"path/filepath"
	"runtime/debug"
	"strings"
	"sync"
	"syscall"
	"time"

	bolt "go.etcd.io/bbolt"

	"t2j-stream/internal/api"
	"t2j-stream/internal/config"
	"t2j-stream/internal/engine"
	"t2j-stream/internal/importer"
	"t2j-stream/internal/logging"
	"t2j-stream/internal/store"
)

// Exit codes (the plugin acts on them).
const (
	exitOK         = 0
	exitError      = 1
	exitBadConfig  = 2
	exitDataLocked = 3
	exitPortInUse  = 4
)

func main() {
	args := os.Args[1:]
	cmd := "serve"
	if len(args) > 0 && !strings.HasPrefix(args[0], "-") {
		cmd, args = args[0], args[1:]
	}
	switch cmd {
	case "serve":
		os.Exit(serve(args))
	case "version":
		json.NewEncoder(os.Stdout).Encode(api.Version())
	case "import-torrserver":
		os.Exit(importCmd(args))
	default:
		fmt.Fprintf(os.Stderr, "t2j-stream: unknown command %q (serve, version, import-torrserver)\n", cmd)
		os.Exit(exitBadConfig)
	}
}

func fail(code int, format string, a ...any) int {
	fmt.Fprintf(os.Stderr, "t2j-stream: "+format+"\n", a...)
	return code
}

func serve(args []string) int {
	cfg, err := config.Load()
	if err != nil {
		return fail(exitBadConfig, "%v", err)
	}
	fs := flag.NewFlagSet("serve", flag.ContinueOnError)
	dataDir := fs.String("data-dir", "", "directory of the database and state")
	cacheDir := fs.String("cache-dir", "", "directory of the piece cache")
	listen := fs.String("listen", "", "HTTP API address (default 127.0.0.1:8090, or T2J_HTTP_ADDR)")
	configFile := fs.String("config", "", "config.json")
	tokenFile := fs.String("api-token-file", "", "file holding the API token")
	logFile := fs.String("log-file", "", "log to this file (rotated at 10 MB, 5 kept) instead of stdout")
	logLevel := fs.String("log-level", "", "debug, info, warn, error")
	logFormat := fs.String("log-format", "", "json or text")
	exitWithStdin := fs.Bool("exit-with-stdin", false, "shut down when stdin reaches EOF")
	if err := fs.Parse(args); err != nil {
		return exitBadConfig
	}
	if _, ok := os.LookupEnv("T2J_HTTP_ADDR"); !ok {
		cfg.HTTPAddr = "127.0.0.1:8090"
	}
	// Precedence: defaults < environment < config.json < flags. base is the first two; the
	// explicit layer of config.json is kept apart, so PATCH /t2j/config can rebuild from it.
	base := cfg.Clone()
	flagsApply := func(c *config.Config) {
		for dst, v := range map[*string]string{&c.DataDir: *dataDir, &c.CacheDir: *cacheDir, &c.HTTPAddr: *listen,
			&c.LogLevel: *logLevel, &c.LogFormat: *logFormat} {
			if v != "" {
				*dst = v
			}
		}
		c.ConfigPath = *configFile
	}
	layer := map[string]any{}
	if *configFile != "" {
		l, f, err := config.ReadLayer(*configFile)
		if err != nil {
			return fail(exitBadConfig, "%v", err)
		}
		layer = l
		cfg.Apply(f)
	}
	flagsApply(cfg)
	if err := cfg.Validate(); err != nil {
		return fail(exitBadConfig, "%v", err)
	}
	rebuild := func(f *config.File) (*config.Config, error) {
		c := base.Clone()
		c.Apply(f)
		flagsApply(c)
		return c, c.Validate()
	}
	if *tokenFile == "" {
		*tokenFile = cfg.APITokenFile
	}
	token := ""
	if *tokenFile != "" {
		b, err := os.ReadFile(*tokenFile)
		if err != nil {
			return fail(exitBadConfig, "reading API token: %v", err)
		}
		token = strings.TrimSpace(string(b))
		if token == "" {
			return fail(exitBadConfig, "API token file is empty")
		}
	}
	if token == "" && !loopbackAddr(cfg.HTTPAddr) {
		return fail(exitBadConfig, "listening on %s needs an API token (--api-token-file or T2J_API_TOKEN_FILE): without one anyone who reaches the port controls the engine", cfg.HTTPAddr)
	}
	for _, d := range []string{cfg.DataDir, cfg.CacheDir} {
		if err := os.MkdirAll(d, 0o755); err != nil {
			return fail(exitBadConfig, "creating %s: %v", d, err)
		}
	}

	log, levelVar, logCloser, err := logging.New(cfg.LogLevel, cfg.LogFormat, *logFile)
	if err != nil {
		return fail(exitBadConfig, "opening log: %v", err)
	}
	defer logCloser.Close()
	if *logFile != "" {
		if f, err := os.OpenFile(*logFile, os.O_WRONLY|os.O_APPEND|os.O_CREATE, 0o644); err == nil {
			debug.SetCrashOutput(f, debug.CrashOptions{})
			f.Close()
		}
	}
	slog.SetDefault(log)
	ignoreSIGPIPE()

	st, err := store.Open(cfg.DataDir)
	if err != nil {
		if errors.Is(err, bolt.ErrTimeout) {
			log.Error("data directory is in use by another instance", "data_dir", cfg.DataDir)
			return fail(exitDataLocked, "data directory %s is in use by another instance", cfg.DataDir)
		}
		log.Error("opening database", "err", err)
		return fail(exitError, "opening database: %v", err)
	}
	defer st.Close()
	instanceID, err := instanceID(cfg.DataDir)
	if err != nil {
		return fail(exitError, "instance id: %v", err)
	}

	ln, err := net.Listen("tcp", cfg.HTTPAddr)
	if err != nil {
		log.Error("API address in use", "listen", cfg.HTTPAddr, "err", err)
		return fail(exitPortInUse, "listen %s: %v", cfg.HTTPAddr, err)
	}

	log.Info("starting", "version", config.Version, "anacrolix", engine.AnacrolixVersion(), "listen", ln.Addr().String(),
		"data_dir", cfg.DataDir, "cache_dir", cfg.CacheDir, "network_mode", cfg.NetworkMode, "pid", os.Getpid())
	e, err := engine.New(cfg, log, st)
	if err != nil {
		ln.Close()
		log.Error("starting engine", "err", err)
		return fail(exitError, "starting engine: %v", err)
	}
	e.SetLogLevelFunc(func(l string) { levelVar.Set(logging.ParseLevel(l)) })
	e.SetConfigLayer(layer, rebuild)
	e.Start()

	started := time.Now()
	stop := make(chan string, 4)
	var once sync.Once
	shutdown := func(why string) { once.Do(func() { stop <- why }) }

	srv := api.New(e, cfg, log)
	srv.Token = token
	srv.RegisterManage(&api.Manage{InstanceID: instanceID, StartedAt: started, Token: token,
		Shutdown: func() { shutdown("api") }})
	hs := &http.Server{Handler: srv, ReadHeaderTimeout: 10 * time.Second, ErrorLog: slog.NewLogLogger(log.Handler(), slog.LevelWarn)}
	go func() {
		if err := hs.Serve(ln); err != nil && !errors.Is(err, http.ErrServerClosed) {
			log.Error("HTTP server", "err", err)
			shutdown("http-error")
		}
	}()

	infoPath := filepath.Join(cfg.DataDir, "engine.json")
	if err := writeEngineInfo(infoPath, ln.Addr().String(), instanceID, started); err != nil {
		log.Warn("writing engine.json", "err", err)
	}
	defer os.Remove(infoPath)

	sigs := make(chan os.Signal, 2)
	signal.Notify(sigs, os.Interrupt, syscall.SIGTERM)
	go func() {
		s := <-sigs
		shutdown("signal " + s.String())
	}()
	if *exitWithStdin {
		go func() {
			io.Copy(io.Discard, os.Stdin)
			shutdown("stdin closed")
		}()
	}
	log.Info("ready", "listen", ln.Addr().String(), "instance_id", instanceID)

	why := <-stop
	log.Info("shutting down", "reason", why)
	ctx, cancel := context.WithTimeout(context.Background(), 3*time.Second)
	hs.Shutdown(ctx) // streams are long-lived: give them a moment, then cut them
	cancel()
	hs.Close()
	if !srv.Wait(5 * time.Second) {
		log.Warn("some requests were still running at shutdown")
	}
	e.Close()
	log.Info("stopped")
	return exitOK
}

// loopbackAddr: the address only accepts connections from this machine.
func loopbackAddr(addr string) bool {
	host, _, err := net.SplitHostPort(addr)
	if err != nil {
		return false
	}
	if host == "localhost" {
		return true
	}
	ip := net.ParseIP(host)
	return ip != nil && ip.IsLoopback()
}

func instanceID(dir string) (string, error) {
	p := filepath.Join(dir, "instance-id")
	if b, err := os.ReadFile(p); err == nil && len(strings.TrimSpace(string(b))) >= 16 {
		return strings.TrimSpace(string(b)), nil
	}
	var b [16]byte
	if _, err := rand.Read(b[:]); err != nil {
		return "", err
	}
	b[6] = b[6]&0x0f | 0x40
	b[8] = b[8]&0x3f | 0x80
	h := hex.EncodeToString(b[:])
	id := h[0:8] + "-" + h[8:12] + "-" + h[12:16] + "-" + h[16:20] + "-" + h[20:]
	return id, writeAtomic(p, []byte(id+"\n"), 0o644)
}

func writeEngineInfo(path, listen, id string, started time.Time) error {
	buf, _ := json.Marshal(map[string]any{
		"pid":         os.Getpid(),
		"listen":      listen,
		"version":     config.Version,
		"api":         api.APIVersion,
		"instance_id": id,
		"started_at":  started.UTC().Format(time.RFC3339),
	})
	return writeAtomic(path, append(buf, '\n'), 0o644)
}

func writeAtomic(path string, data []byte, perm os.FileMode) error {
	tmp, err := os.CreateTemp(filepath.Dir(path), "."+filepath.Base(path)+".*")
	if err != nil {
		return err
	}
	if _, err := tmp.Write(data); err != nil {
		tmp.Close()
		os.Remove(tmp.Name())
		return err
	}
	if err := tmp.Chmod(perm); err != nil {
		tmp.Close()
		os.Remove(tmp.Name())
		return err
	}
	if err := tmp.Close(); err != nil {
		os.Remove(tmp.Name())
		return err
	}
	return os.Rename(tmp.Name(), path)
}

func importCmd(args []string) int {
	fs := flag.NewFlagSet("import-torrserver", flag.ContinueOnError)
	dataDir := fs.String("data-dir", "", "the engine's data directory (the engine must be stopped)")
	db := fs.String("db", "", "a copy of TorrServer's config.db")
	if err := fs.Parse(args); err != nil {
		return exitBadConfig
	}
	if *dataDir == "" || *db == "" {
		return fail(exitBadConfig, "import-torrserver needs --data-dir and --db")
	}
	st, err := store.Open(*dataDir)
	if err != nil {
		if errors.Is(err, bolt.ErrTimeout) {
			return fail(exitDataLocked, "data directory %s is in use: stop the engine or use POST /t2j/import/torrserver", *dataDir)
		}
		return fail(exitError, "%v", err)
	}
	defer st.Close()
	res, err := importer.FromTorrServerDB(*db, st)
	if err != nil {
		return fail(exitError, "%v", err)
	}
	json.NewEncoder(os.Stdout).Encode(res)
	return exitOK
}
