package config

import (
	"bytes"
	"encoding/json"
	"fmt"
	"os"
	"path/filepath"
	"strings"
	"time"
)

// File is config.json (and the body of GET/PATCH /t2j/config): every field optional; absent fields
// keep the value from the environment or the defaults. Sizes are bytes, times seconds.
type File struct {
	APIVersion int           `json:"api_version,omitempty"`
	Listen     *string       `json:"listen,omitempty"`
	Cache      *FileCache    `json:"cache,omitempty"`
	Network    *FileNetwork  `json:"network,omitempty"`
	Seeding    *FileSeeding  `json:"seeding,omitempty"`
	Stream     *FileStream   `json:"stream,omitempty"`
	Identity   *FileIdentity `json:"identity,omitempty"`
	Log        *FileLog      `json:"log,omitempty"`
}

type FileCache struct {
	BudgetBytes    *int64   `json:"budget_bytes,omitempty"`
	MinFreeBytes   *int64   `json:"min_free_bytes,omitempty"`
	MinFreePercent *float64 `json:"min_free_percent,omitempty"`
}

type FileNetwork struct {
	Mode                *string     `json:"mode,omitempty"`
	PeerPort            *int        `json:"peer_port,omitempty"`
	PortFile            *string     `json:"port_file,omitempty"`
	UTP                 *bool       `json:"utp,omitempty"`
	DHT                 *bool       `json:"dht,omitempty"`
	PEX                 *bool       `json:"pex,omitempty"`
	LPD                 *bool       `json:"lpd,omitempty"`
	IPv6                *bool       `json:"ipv6,omitempty"`
	ConnsPerTorrent     *int        `json:"conns_per_torrent,omitempty"`
	PrivateTrackerHosts []string    `json:"private_tracker_hosts,omitempty"`
	UploadLimitBytes    *int64      `json:"upload_limit_bytes,omitempty"`
	DownloadLimitBytes  *int64      `json:"download_limit_bytes,omitempty"`
	Tunnel              *FileTunnel `json:"tunnel,omitempty"`
}

type FileTunnel struct {
	WireguardConf         *string `json:"wireguard_conf,omitempty"`
	WireguardConfFile     *string `json:"wireguard_conf_file,omitempty"`
	NATPMP                *bool   `json:"nat_pmp,omitempty"`
	NATPMPGateway         *string `json:"nat_pmp_gateway,omitempty"`
	NATPMPIntervalSeconds *int    `json:"nat_pmp_interval_seconds,omitempty"`
	RetrySeconds          *int    `json:"retry_seconds,omitempty"`
	FetchLinksViaTunnel   *bool   `json:"fetch_links_via_tunnel,omitempty"`
}

type FileSeeding struct {
	Enabled                  *bool      `json:"enabled,omitempty"`
	Ratio                    *float64   `json:"ratio,omitempty"`
	Hours                    *float64   `json:"hours,omitempty"`
	MaxActive                *int       `json:"max_active,omitempty"`
	MaxIncomplete            *int       `json:"max_incomplete,omitempty"`
	MinShare                 *float64   `json:"min_share,omitempty"`
	MinBytes                 *int64     `json:"min_bytes,omitempty"`
	LimitWhileStreamingBytes *int64     `json:"limit_while_streaming_bytes,omitempty"`
	Resume                   *bool      `json:"resume,omitempty"`
	Rules                    []SeedRule `json:"rules,omitempty"`
}

type FileStream struct {
	ReadaheadBytes         *int64 `json:"readahead_bytes,omitempty"`
	MaxConcurrent          *int   `json:"max_concurrent,omitempty"`
	ProtectEdgesBytes      *int64 `json:"protect_edges_bytes,omitempty"`
	LingerSeconds          *int   `json:"linger_seconds,omitempty"`
	LingerMaxSeconds       *int   `json:"linger_max_seconds,omitempty"`
	MetadataTimeoutSeconds *int   `json:"metadata_timeout_seconds,omitempty"`
}

type FileIdentity struct {
	PeerIDPrefix  *string `json:"peer_id_prefix,omitempty"`
	UserAgent     *string `json:"user_agent,omitempty"`
	ClientVersion *string `json:"client_version,omitempty"`
}

type FileLog struct {
	Level  *string `json:"level,omitempty"`
	Format *string `json:"format,omitempty"`
}

// SeedRule overrides the seeding policy for torrents with a tracker on the host (a suffix match:
// "example.org" matches "tracker.example.org"). Ratio 0 means seed for the time only.
type SeedRule struct {
	TrackerHost string  `json:"tracker_host"`
	Ratio       float64 `json:"ratio"`
	Hours       float64 `json:"hours"`
}

// DecodeFile reads config.json text strictly (unknown fields are errors).
func DecodeFile(buf []byte) (*File, error) {
	var f File
	dec := json.NewDecoder(bytes.NewReader(buf))
	dec.DisallowUnknownFields()
	if err := dec.Decode(&f); err != nil {
		return nil, err
	}
	if f.APIVersion > 1 {
		return nil, fmt.Errorf("api_version %d is newer than this engine supports (1)", f.APIVersion)
	}
	return &f, nil
}

// LoadFile reads config.json over c. A missing file is not an error.
func (c *Config) LoadFile(path string) error {
	c.ConfigPath = path
	buf, err := os.ReadFile(path)
	if os.IsNotExist(err) {
		return nil
	}
	if err != nil {
		return err
	}
	f, err := DecodeFile(buf)
	if err != nil {
		return fmt.Errorf("%s: %w", path, err)
	}
	c.Apply(f)
	return nil
}

func set[T any](dst *T, v *T) bool {
	if v != nil {
		*dst = *v
		return true
	}
	return false
}

// Apply sets the fields present in f.
func (c *Config) Apply(f *File) {
	set(&c.HTTPAddr, f.Listen)
	if x := f.Cache; x != nil {
		if set(&c.CacheBudget, x.BudgetBytes) {
			c.CacheBudgetLocked = true
		}
		set(&c.MinFreeBytes, x.MinFreeBytes)
		set(&c.MinFreePercent, x.MinFreePercent)
	}
	if x := f.Network; x != nil {
		set(&c.NetworkMode, x.Mode)
		set(&c.PeerPort, x.PeerPort)
		set(&c.PortFile, x.PortFile)
		set(&c.EnableUTP, x.UTP)
		set(&c.EnableDHT, x.DHT)
		set(&c.EnablePEX, x.PEX)
		set(&c.EnableLPD, x.LPD)
		set(&c.EnableIPv6, x.IPv6)
		set(&c.ConnsPerTorrent, x.ConnsPerTorrent)
		if x.PrivateTrackerHosts != nil {
			c.PrivateTrackerHosts = nil
			for _, h := range x.PrivateTrackerHosts {
				if h = strings.ToLower(strings.TrimSpace(h)); h != "" {
					c.PrivateTrackerHosts = append(c.PrivateTrackerHosts, h)
				}
			}
		}
		if set(&c.UploadLimit, x.UploadLimitBytes) {
			c.UploadLimitLocked = true
		}
		if set(&c.DownloadLimit, x.DownloadLimitBytes) {
			c.DownloadLimitLocked = true
		}
		if t := x.Tunnel; t != nil {
			set(&c.Tunnel.WireguardConf, t.WireguardConf)
			set(&c.Tunnel.WireguardConfFile, t.WireguardConfFile)
			set(&c.Tunnel.NATPMP, t.NATPMP)
			set(&c.Tunnel.NATPMPGateway, t.NATPMPGateway)
			if t.NATPMPIntervalSeconds != nil {
				c.Tunnel.NATPMPInterval = time.Duration(*t.NATPMPIntervalSeconds) * time.Second
			}
			if t.RetrySeconds != nil {
				c.Tunnel.RetryInterval = time.Duration(*t.RetrySeconds) * time.Second
			}
			set(&c.Tunnel.FetchLinksViaTunnel, t.FetchLinksViaTunnel)
		}
	}
	if x := f.Seeding; x != nil {
		set(&c.SeedEnabled, x.Enabled)
		set(&c.SeedRatio, x.Ratio)
		set(&c.SeedMaxIncomplete, x.MaxIncomplete)
		set(&c.SeedMinShare, x.MinShare)
		set(&c.SeedMinBytes, x.MinBytes)
		if x.Hours != nil {
			c.SeedTime = time.Duration(*x.Hours * float64(time.Hour))
		}
		set(&c.SeedMaxActive, x.MaxActive)
		set(&c.SeedLimitWhileStreaming, x.LimitWhileStreamingBytes)
		set(&c.SeedResume, x.Resume)
		if x.Rules != nil {
			c.SeedRules = append([]SeedRule(nil), x.Rules...)
		}
	}
	if x := f.Stream; x != nil {
		set(&c.Readahead, x.ReadaheadBytes)
		set(&c.MaxStreams, x.MaxConcurrent)
		set(&c.ProtectEdges, x.ProtectEdgesBytes)
		if x.LingerSeconds != nil {
			c.Linger = time.Duration(*x.LingerSeconds) * time.Second
		}
		if x.LingerMaxSeconds != nil {
			c.LingerMax = time.Duration(*x.LingerMaxSeconds) * time.Second
		}
		if x.MetadataTimeoutSeconds != nil {
			c.MetadataTimeout = time.Duration(*x.MetadataTimeoutSeconds) * time.Second
		}
	}
	if x := f.Identity; x != nil {
		set(&c.PeerIDPrefix, x.PeerIDPrefix)
		set(&c.UserAgent, x.UserAgent)
		set(&c.ClientVersion, x.ClientVersion)
	}
	if x := f.Log; x != nil {
		set(&c.LogLevel, x.Level)
		set(&c.LogFormat, x.Format)
	}
}

func p[T any](v T) *T { return &v }

// ToFile is the whole configuration as config.json.
func (c *Config) ToFile() *File {
	rules := c.SeedRules
	if rules == nil {
		rules = []SeedRule{}
	}
	return &File{
		APIVersion: 1,
		Listen:     p(c.HTTPAddr),
		Cache: &FileCache{
			BudgetBytes:    p(c.CacheBudget),
			MinFreeBytes:   p(c.MinFreeBytes),
			MinFreePercent: p(c.MinFreePercent),
		},
		Network: &FileNetwork{
			Mode:                p(c.NetworkMode),
			PeerPort:            p(c.PeerPort),
			PortFile:            p(c.PortFile),
			UTP:                 p(c.EnableUTP),
			DHT:                 p(c.EnableDHT),
			PEX:                 p(c.EnablePEX),
			LPD:                 p(c.EnableLPD),
			IPv6:                p(c.EnableIPv6),
			ConnsPerTorrent:     p(c.ConnsPerTorrent),
			PrivateTrackerHosts: append([]string{}, c.PrivateTrackerHosts...),
			UploadLimitBytes:    p(c.UploadLimit),
			DownloadLimitBytes:  p(c.DownloadLimit),
			Tunnel: &FileTunnel{
				WireguardConf:         p(c.Tunnel.WireguardConf),
				WireguardConfFile:     p(c.Tunnel.WireguardConfFile),
				NATPMP:                p(c.Tunnel.NATPMP),
				NATPMPGateway:         p(c.Tunnel.NATPMPGateway),
				NATPMPIntervalSeconds: p(int(c.Tunnel.NATPMPInterval / time.Second)),
				RetrySeconds:          p(int(c.Tunnel.RetryInterval / time.Second)),
				FetchLinksViaTunnel:   p(c.Tunnel.FetchLinksViaTunnel),
			},
		},
		Seeding: &FileSeeding{
			Enabled:                  p(c.SeedEnabled),
			Ratio:                    p(c.SeedRatio),
			MaxIncomplete:            p(c.SeedMaxIncomplete),
			MinShare:                 p(c.SeedMinShare),
			MinBytes:                 p(c.SeedMinBytes),
			Hours:                    p(c.SeedTime.Hours()),
			MaxActive:                p(c.SeedMaxActive),
			LimitWhileStreamingBytes: p(c.SeedLimitWhileStreaming),
			Resume:                   p(c.SeedResume),
			Rules:                    rules,
		},
		Stream: &FileStream{
			ReadaheadBytes:         p(c.Readahead),
			MaxConcurrent:          p(c.MaxStreams),
			ProtectEdgesBytes:      p(c.ProtectEdges),
			LingerSeconds:          p(int(c.Linger / time.Second)),
			LingerMaxSeconds:       p(int(c.LingerMax / time.Second)),
			MetadataTimeoutSeconds: p(int(c.MetadataTimeout / time.Second)),
		},
		Identity: &FileIdentity{
			PeerIDPrefix:  p(c.PeerIDPrefix),
			UserAgent:     p(c.UserAgent),
			ClientVersion: p(c.ClientVersion),
		},
		Log: &FileLog{Level: p(c.LogLevel), Format: p(c.LogFormat)},
	}
}

// Clone is a copy that shares nothing mutable with c.
func (c *Config) Clone() *Config {
	n := *c
	n.SeedRules = append([]SeedRule(nil), c.SeedRules...)
	n.PrivateTrackerHosts = append([]string(nil), c.PrivateTrackerHosts...)
	return &n
}

// MergePatch applies an RFC 7386 JSON merge patch to target (both decoded JSON objects).
func MergePatch(target, patch map[string]any) map[string]any {
	if target == nil {
		target = map[string]any{}
	}
	for k, v := range patch {
		if v == nil {
			delete(target, k)
			continue
		}
		if pm, ok := v.(map[string]any); ok {
			tm, _ := target[k].(map[string]any)
			target[k] = MergePatch(tm, pm)
			continue
		}
		target[k] = v
	}
	return target
}

// WriteFile writes f as config.json, atomically and readable by the owner only.
func WriteFile(path string, f *File) error {
	buf, err := json.MarshalIndent(f, "", "  ")
	if err != nil {
		return err
	}
	return writeAtomic(path, append(buf, '\n'))
}

func writeAtomic(path string, buf []byte) error {
	tmp, err := os.CreateTemp(filepath.Dir(path), "."+filepath.Base(path)+".*")
	if err != nil {
		return err
	}
	defer os.Remove(tmp.Name())
	if err := tmp.Chmod(0o600); err != nil {
		tmp.Close()
		return err
	}
	if _, err := tmp.Write(buf); err != nil {
		tmp.Close()
		return err
	}
	if err := tmp.Close(); err != nil {
		return err
	}
	return os.Rename(tmp.Name(), path)
}

// ReadLayer reads config.json as decoded JSON (the explicitly set fields), checking it too.
// A missing file is an empty layer.
func ReadLayer(path string) (map[string]any, *File, error) {
	buf, err := os.ReadFile(path)
	if os.IsNotExist(err) {
		return map[string]any{}, &File{}, nil
	}
	if err != nil {
		return nil, nil, err
	}
	f, err := DecodeFile(buf)
	if err != nil {
		return nil, nil, fmt.Errorf("%s: %w", path, err)
	}
	var layer map[string]any
	if err := json.Unmarshal(buf, &layer); err != nil || layer == nil {
		return nil, nil, fmt.Errorf("%s: not a JSON object", path)
	}
	return layer, f, nil
}

// WriteLayer writes the explicitly set fields as config.json, atomically and readable by the owner
// only (it may hold a WireGuard key).
func WriteLayer(path string, layer map[string]any) error {
	out := make(map[string]any, len(layer)+1)
	for k, v := range layer {
		out[k] = v
	}
	if _, ok := out["api_version"]; !ok {
		out["api_version"] = 1
	}
	buf, err := json.MarshalIndent(out, "", "  ")
	if err != nil {
		return err
	}
	return writeAtomic(path, append(buf, '\n'))
}
