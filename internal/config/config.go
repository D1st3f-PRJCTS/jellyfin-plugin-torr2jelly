// Package config reads the service configuration from environment variables.
//
// Every setting has a default that suits the shadow run next to TorrServer; see README.md for the
// full list. Sizes accept the suffixes K, M, G, T (powers of 1024) and an optional trailing "B";
// durations use Go syntax ("90s", "72h") or a bare number of seconds.
package config

import (
	"fmt"
	"os"
	"strconv"
	"strings"
	"time"
)

// Version is the service version, set at build time with -ldflags "-X t2j-stream/internal/config.Version=...".
var Version = "0.1.0-dev"

type Config struct {
	// HTTP API address, e.g. ":8090".
	HTTPAddr string
	// config.json the configuration was read from, and is written back to on PATCH /t2j/config.
	ConfigPath string
	// Directory of the database (bbolt) and other state.
	DataDir string
	// Directory of the piece cache. Must not be shared with another program.
	CacheDir string

	// Total bytes of torrent data kept on disk across all torrents.
	CacheBudget int64
	// CacheBudget came from the environment: /settings CacheSize does not change it.
	CacheBudgetLocked bool
	// Lower bound of free space on the cache file system, bytes. Takes precedence over the budget.
	MinFreeBytes int64
	// Lower bound of free space as a percentage of the file system size (0-100). The larger of
	// MinFreeBytes and MinFreePercent applies.
	MinFreePercent float64

	// Peer port (TCP and uTP). 0 picks a random free port.
	PeerPort int
	// Optional file holding the forwarded port (gluetun /tmp/gluetun/forwarded_port). Polled.
	PortFile         string
	PortFileInterval time.Duration

	// "direct" (host network) or "tunnel" (userspace WireGuard).
	NetworkMode string
	Tunnel      TunnelConfig

	EnableDHT  bool
	EnablePEX  bool // anacrolix never runs PEX for private torrents, whatever this says.
	EnableLPD  bool // ditto for local peer discovery.
	EnableUTP  bool
	EnableIPv6 bool

	// Peer connections per torrent (TorrServer ConnectionsLimit).
	ConnsPerTorrent int
	// When not empty, a private torrent announces only to trackers on these hosts (suffix match).
	PrivateTrackerHosts []string

	// Bytes per second; 0 is unlimited.
	UploadLimit         int64
	UploadLimitLocked   bool
	DownloadLimit       int64
	DownloadLimitLocked bool
	// Upload limit shared by torrents that are only seeding while at least one stream is open; 0 is
	// no extra limit.
	SeedLimitWhileStreaming int64

	// Seeding after a viewing: until the torrent's ratio reaches SeedRatio or SeedTime passes since
	// the last reader, whichever comes first. SeedRatio 0 means seed for the time only.
	SeedEnabled bool
	SeedRatio   float64
	SeedTime    time.Duration
	// Seeding starts only after a real viewing: at least this share of the torrent, or
	// SeedMinBytes, downloaded (so probes and prefetches do not start it).
	SeedMinShare float64
	SeedMinBytes int64
	// Most seeding torrents that are not complete (still leeching in the trackers' eyes).
	SeedMaxIncomplete int
	// Most torrents kept loaded for seeding at once (those with the nearest deadline stop first).
	SeedMaxActive int
	// Per-tracker overrides of SeedRatio and SeedTime.
	SeedRules []SeedRule
	// Resume seeding of torrents whose policy has not finished after a restart.
	SeedResume bool

	// How long a torrent stays loaded after its last reader (TorrServer TorrentDisconnectTimeout).
	Linger time.Duration
	// Upper bound for Linger when it is set through /settings.
	LingerMax time.Duration

	// Readahead of a stream reader, bytes.
	Readahead int64
	// Most streams at once (503 beyond); 0 is no limit.
	MaxStreams int
	// Least time between two tracker probes of one torrent.
	ProbeMinInterval time.Duration
	// The first and last ProtectEdges bytes of a file being streamed are fetched early and never
	// evicted while it is streamed (container indexes of MKV/MP4).
	ProtectEdges int64
	// Waiting for metadata (magnet links) and for a torrent to start streaming.
	MetadataTimeout time.Duration
	// A read blocking longer than this is counted as a stall.
	StallThreshold time.Duration

	// Client identity. Defaults are the honest anacrolix/t2j-stream ones.
	PeerIDPrefix  string
	UserAgent     string
	ClientVersion string

	// Body of /echo.
	EchoVersion string

	// Optional ffprobe binary for /ffp.
	FFProbePath string

	// File holding the API token (also --api-token-file).
	APITokenFile string

	LogLevel  string
	LogFormat string // json or text
	Debug     bool   // anacrolix debug logging
}

type TunnelConfig struct {
	WireguardConf     string
	WireguardConfFile string
	NATPMP            bool
	// Defaults to the first DNS server of the WireGuard config (10.2.0.1 at ProtonVPN).
	NATPMPGateway  string
	NATPMPInterval time.Duration
	// How often a tunnel that is not up is tried again.
	RetryInterval time.Duration
	// Fetch http(s) .torrent links through the tunnel too (they usually point at Prowlarr on the
	// local network, so by default they do not).
	FetchLinksViaTunnel bool
}

func Load() (*Config, error) {
	c := &Config{
		HTTPAddr:                ":8090",
		DataDir:                 "/data",
		CacheDir:                "/cache",
		CacheBudget:             300 << 30,
		MinFreeBytes:            20 << 30,
		MinFreePercent:          5,
		PeerPort:                0,
		NetworkMode:             "direct",
		Tunnel:                  TunnelConfig{NATPMP: true, NATPMPInterval: 45 * time.Second, RetryInterval: 30 * time.Second},
		PortFileInterval:        10 * time.Second,
		EnableDHT:               false,
		EnablePEX:               true,
		EnableLPD:               false,
		EnableUTP:               true,
		EnableIPv6:              false,
		ConnsPerTorrent:         50,
		UploadLimit:             5 << 20,
		SeedLimitWhileStreaming: 1 << 20,
		SeedEnabled:             true,
		SeedRatio:               1.0,
		SeedTime:                7 * 24 * time.Hour,
		SeedMinShare:            0.10,
		SeedMinBytes:            500 << 20,
		SeedMaxActive:           30,
		SeedMaxIncomplete:       10,
		// UNIT3D trackers count a hit-and-run when a torrent is seeded for less than 7 days
		// (UTOPIA): seed for the time there, whatever the ratio.
		SeedRules:        []SeedRule{{TrackerHost: "utp.to", Ratio: 0, Hours: 168}},
		MaxStreams:       32,
		ProbeMinInterval: 10 * time.Minute,
		SeedResume:       true,
		Linger:           60 * time.Second,
		LingerMax:        time.Hour,
		Readahead:        64 << 20,
		ProtectEdges:     16 << 20,
		MetadataTimeout:  60 * time.Second,
		StallThreshold:   2 * time.Second,
		EchoVersion:      "t2j-stream/" + Version,
		LogLevel:         "info",
		LogFormat:        "json",
	}
	var errs []string
	str := func(key string, dst *string) {
		if v, ok := os.LookupEnv(key); ok {
			*dst = strings.TrimSpace(v)
		}
	}
	size := func(key string, dst *int64) bool {
		v, ok := os.LookupEnv(key)
		if !ok || strings.TrimSpace(v) == "" {
			return false
		}
		n, err := ParseSize(v)
		if err != nil {
			errs = append(errs, fmt.Sprintf("%s: %v", key, err))
			return false
		}
		*dst = n
		return true
	}
	integer := func(key string, dst *int) {
		v, ok := os.LookupEnv(key)
		if !ok || strings.TrimSpace(v) == "" {
			return
		}
		n, err := strconv.Atoi(strings.TrimSpace(v))
		if err != nil {
			errs = append(errs, fmt.Sprintf("%s: %v", key, err))
			return
		}
		*dst = n
	}
	float := func(key string, dst *float64) {
		v, ok := os.LookupEnv(key)
		if !ok || strings.TrimSpace(v) == "" {
			return
		}
		f, err := strconv.ParseFloat(strings.TrimSpace(v), 64)
		if err != nil {
			errs = append(errs, fmt.Sprintf("%s: %v", key, err))
			return
		}
		*dst = f
	}
	boolean := func(key string, dst *bool) {
		v, ok := os.LookupEnv(key)
		if !ok || strings.TrimSpace(v) == "" {
			return
		}
		b, err := strconv.ParseBool(strings.TrimSpace(v))
		if err != nil {
			errs = append(errs, fmt.Sprintf("%s: %v", key, err))
			return
		}
		*dst = b
	}
	duration := func(key string, dst *time.Duration) {
		v, ok := os.LookupEnv(key)
		if !ok || strings.TrimSpace(v) == "" {
			return
		}
		d, err := ParseDuration(v)
		if err != nil {
			errs = append(errs, fmt.Sprintf("%s: %v", key, err))
			return
		}
		*dst = d
	}

	str("T2J_HTTP_ADDR", &c.HTTPAddr)
	str("T2J_DATA_DIR", &c.DataDir)
	str("T2J_CACHE_DIR", &c.CacheDir)
	c.CacheBudgetLocked = size("T2J_CACHE_BUDGET", &c.CacheBudget)
	size("T2J_MIN_FREE", &c.MinFreeBytes)
	float("T2J_MIN_FREE_PERCENT", &c.MinFreePercent)
	integer("T2J_PEER_PORT", &c.PeerPort)
	str("T2J_PORT_FILE", &c.PortFile)
	duration("T2J_PORT_FILE_INTERVAL", &c.PortFileInterval)
	str("T2J_NETWORK_MODE", &c.NetworkMode)
	str("T2J_WG_CONF_FILE", &c.Tunnel.WireguardConfFile)
	boolean("T2J_NAT_PMP", &c.Tunnel.NATPMP)
	str("T2J_NAT_PMP_GATEWAY", &c.Tunnel.NATPMPGateway)
	duration("T2J_NAT_PMP_INTERVAL", &c.Tunnel.NATPMPInterval)
	duration("T2J_TUNNEL_RETRY", &c.Tunnel.RetryInterval)
	boolean("T2J_DHT", &c.EnableDHT)
	boolean("T2J_PEX", &c.EnablePEX)
	boolean("T2J_LPD", &c.EnableLPD)
	boolean("T2J_UTP", &c.EnableUTP)
	boolean("T2J_IPV6", &c.EnableIPv6)
	integer("T2J_CONNS_PER_TORRENT", &c.ConnsPerTorrent)
	c.UploadLimitLocked = size("T2J_UPLOAD_LIMIT", &c.UploadLimit)
	c.DownloadLimitLocked = size("T2J_DOWNLOAD_LIMIT", &c.DownloadLimit)
	size("T2J_SEED_LIMIT_WHILE_STREAMING", &c.SeedLimitWhileStreaming)
	boolean("T2J_SEED_ENABLED", &c.SeedEnabled)
	float("T2J_SEED_RATIO", &c.SeedRatio)
	integer("T2J_SEED_MAX_INCOMPLETE", &c.SeedMaxIncomplete)
	integer("T2J_MAX_STREAMS", &c.MaxStreams)
	str("T2J_API_TOKEN_FILE", &c.APITokenFile)
	if v, ok := os.LookupEnv("T2J_PRIVATE_TRACKER_HOSTS"); ok {
		c.PrivateTrackerHosts = splitHosts(v)
	}
	duration("T2J_SEED_TIME", &c.SeedTime)
	integer("T2J_SEED_MAX_ACTIVE", &c.SeedMaxActive)
	boolean("T2J_SEED_RESUME", &c.SeedResume)
	duration("T2J_LINGER", &c.Linger)
	duration("T2J_LINGER_MAX", &c.LingerMax)
	duration("T2J_PROBE_MIN_INTERVAL", &c.ProbeMinInterval)
	size("T2J_READAHEAD", &c.Readahead)
	size("T2J_PROTECT_EDGES", &c.ProtectEdges)
	duration("T2J_METADATA_TIMEOUT", &c.MetadataTimeout)
	duration("T2J_STALL_THRESHOLD", &c.StallThreshold)
	str("T2J_PEER_ID_PREFIX", &c.PeerIDPrefix)
	str("T2J_USER_AGENT", &c.UserAgent)
	str("T2J_CLIENT_VERSION", &c.ClientVersion)
	str("T2J_ECHO_VERSION", &c.EchoVersion)
	str("T2J_FFPROBE", &c.FFProbePath)
	str("T2J_LOG_LEVEL", &c.LogLevel)
	str("T2J_LOG_FORMAT", &c.LogFormat)
	boolean("T2J_DEBUG", &c.Debug)

	if len(errs) > 0 {
		return nil, fmt.Errorf("configuration: %s", strings.Join(errs, "; "))
	}
	return c, c.Validate()
}

// Validate checks values and fills derived ones; call it again after LoadFile and flags.
func (c *Config) Validate() error {
	var errs []string
	if c.NetworkMode != "direct" && c.NetworkMode != "tunnel" {
		errs = append(errs, "network mode must be direct or tunnel")
	}
	if c.PeerPort < 0 || c.PeerPort > 65535 {
		errs = append(errs, "T2J_PEER_PORT: out of range")
	}
	if len(c.PeerIDPrefix) > 20 {
		errs = append(errs, "T2J_PEER_ID_PREFIX: longer than 20 bytes")
	}
	if c.SeedRatio < 0 {
		errs = append(errs, "seeding ratio must not be negative")
	}
	if c.SeedMaxIncomplete < 0 || c.MaxStreams < 0 {
		errs = append(errs, "limits must not be negative")
	}
	if c.MinFreePercent < 0 || c.MinFreePercent > 90 {
		errs = append(errs, "T2J_MIN_FREE_PERCENT: must be 0-90")
	}
	if c.ConnsPerTorrent <= 0 {
		c.ConnsPerTorrent = 50
	}
	if c.Readahead < 1<<20 {
		c.Readahead = 1 << 20
	}
	if c.LingerMax < c.Linger {
		c.LingerMax = c.Linger
	}
	if c.ProbeMinInterval <= 0 {
		c.ProbeMinInterval = 10 * time.Minute
	}
	switch {
	case c.Tunnel.NATPMPInterval <= 0:
		c.Tunnel.NATPMPInterval = 45 * time.Second
	case c.Tunnel.NATPMPInterval < 5*time.Second:
		c.Tunnel.NATPMPInterval = 5 * time.Second
	}
	switch {
	case c.Tunnel.RetryInterval <= 0:
		c.Tunnel.RetryInterval = 30 * time.Second
	case c.Tunnel.RetryInterval < time.Second:
		c.Tunnel.RetryInterval = time.Second
	}
	if len(errs) > 0 {
		return fmt.Errorf("configuration: %s", strings.Join(errs, "; "))
	}
	return nil
}

func splitHosts(s string) []string {
	var out []string
	for _, h := range strings.FieldsFunc(s, func(r rune) bool { return r == ',' || r == ' ' || r == ';' }) {
		if h = strings.ToLower(strings.TrimSpace(h)); h != "" {
			out = append(out, h)
		}
	}
	return out
}

// ParseSize reads "300G", "1.5T", "64MB", "1048576".
func ParseSize(s string) (int64, error) {
	s = strings.ToUpper(strings.TrimSpace(s))
	s = strings.TrimSuffix(s, "IB")
	s = strings.TrimSuffix(s, "B")
	mult := float64(1)
	if n := len(s); n > 0 {
		switch s[n-1] {
		case 'K':
			mult = 1 << 10
		case 'M':
			mult = 1 << 20
		case 'G':
			mult = 1 << 30
		case 'T':
			mult = 1 << 40
		}
		if mult != 1 {
			s = s[:n-1]
		}
	}
	f, err := strconv.ParseFloat(strings.TrimSpace(s), 64)
	if err != nil || f < 0 {
		return 0, fmt.Errorf("invalid size %q", s)
	}
	return int64(f * mult), nil
}

// ParseDuration reads Go durations or a bare number of seconds.
func ParseDuration(s string) (time.Duration, error) {
	s = strings.TrimSpace(s)
	if n, err := strconv.ParseFloat(s, 64); err == nil {
		return time.Duration(n * float64(time.Second)), nil
	}
	d, err := time.ParseDuration(s)
	if err != nil {
		return 0, fmt.Errorf("invalid duration %q", s)
	}
	return d, nil
}
