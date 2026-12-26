package config

import (
	"bytes"
	"encoding/json"
	"fmt"
	"os"
	"time"
)

// File is config.json: every field optional; absent fields keep the value from the environment or
// the defaults. Sizes are bytes, times seconds.
type File struct {
	APIVersion int     `json:"api_version,omitempty"`
	Listen     *string `json:"listen,omitempty"`
	Cache      *struct {
		BudgetBytes    *int64   `json:"budget_bytes,omitempty"`
		MinFreeBytes   *int64   `json:"min_free_bytes,omitempty"`
		MinFreePercent *float64 `json:"min_free_percent,omitempty"`
	} `json:"cache,omitempty"`
	Network *struct {
		Mode               *string `json:"mode,omitempty"`
		PeerPort           *int    `json:"peer_port,omitempty"`
		PortFile           *string `json:"port_file,omitempty"`
		UTP                *bool   `json:"utp,omitempty"`
		DHT                *bool   `json:"dht,omitempty"`
		PEX                *bool   `json:"pex,omitempty"`
		LPD                *bool   `json:"lpd,omitempty"`
		IPv6               *bool   `json:"ipv6,omitempty"`
		ConnsPerTorrent    *int    `json:"conns_per_torrent,omitempty"`
		UploadLimitBytes   *int64  `json:"upload_limit_bytes,omitempty"`
		DownloadLimitBytes *int64  `json:"download_limit_bytes,omitempty"`
		Tunnel             *struct {
			WireguardConf         *string `json:"wireguard_conf,omitempty"`
			WireguardConfFile     *string `json:"wireguard_conf_file,omitempty"`
			NATPMP                *bool   `json:"nat_pmp,omitempty"`
			NATPMPGateway         *string `json:"nat_pmp_gateway,omitempty"`
			NATPMPIntervalSeconds *int    `json:"nat_pmp_interval_seconds,omitempty"`
			FetchLinksViaTunnel   *bool   `json:"fetch_links_via_tunnel,omitempty"`
		} `json:"tunnel,omitempty"`
	} `json:"network,omitempty"`
	Seeding *struct {
		Ratio                    *float64   `json:"ratio,omitempty"`
		Hours                    *float64   `json:"hours,omitempty"`
		MaxActive                *int       `json:"max_active,omitempty"`
		LimitWhileStreamingBytes *int64     `json:"limit_while_streaming_bytes,omitempty"`
		Resume                   *bool      `json:"resume,omitempty"`
		Rules                    []SeedRule `json:"rules,omitempty"`
	} `json:"seeding,omitempty"`
	Stream *struct {
		ReadaheadBytes         *int64 `json:"readahead_bytes,omitempty"`
		ProtectEdgesBytes      *int64 `json:"protect_edges_bytes,omitempty"`
		LingerSeconds          *int   `json:"linger_seconds,omitempty"`
		LingerMaxSeconds       *int   `json:"linger_max_seconds,omitempty"`
		MetadataTimeoutSeconds *int   `json:"metadata_timeout_seconds,omitempty"`
	} `json:"stream,omitempty"`
	Identity *struct {
		PeerIDPrefix  *string `json:"peer_id_prefix,omitempty"`
		UserAgent     *string `json:"user_agent,omitempty"`
		ClientVersion *string `json:"client_version,omitempty"`
	} `json:"identity,omitempty"`
	Log *struct {
		Level  *string `json:"level,omitempty"`
		Format *string `json:"format,omitempty"`
	} `json:"log,omitempty"`
}

// SeedRule overrides the seeding policy for torrents with a tracker on the host (a suffix match:
// "example.org" matches "tracker.example.org"). Ratio 0 means seed for the time only.
type SeedRule struct {
	TrackerHost string  `json:"tracker_host"`
	Ratio       float64 `json:"ratio"`
	Hours       float64 `json:"hours"`
}

// LoadFile reads config.json over c. A missing file is not an error.
func (c *Config) LoadFile(path string) error {
	buf, err := os.ReadFile(path)
	if os.IsNotExist(err) {
		return nil
	}
	if err != nil {
		return err
	}
	var f File
	dec := json.NewDecoder(bytes.NewReader(buf))
	dec.DisallowUnknownFields()
	if err := dec.Decode(&f); err != nil {
		return fmt.Errorf("%s: %w", path, err)
	}
	if f.APIVersion > 1 {
		return fmt.Errorf("%s: api_version %d is newer than this engine supports (1)", path, f.APIVersion)
	}
	c.apply(&f)
	return nil
}

func set[T any](dst *T, v *T) bool {
	if v != nil {
		*dst = *v
		return true
	}
	return false
}

func (c *Config) apply(f *File) {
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
			set(&c.Tunnel.FetchLinksViaTunnel, t.FetchLinksViaTunnel)
		}
	}
	if x := f.Seeding; x != nil {
		set(&c.SeedRatio, x.Ratio)
		if x.Hours != nil {
			c.SeedTime = time.Duration(*x.Hours * float64(time.Hour))
		}
		set(&c.SeedMaxActive, x.MaxActive)
		set(&c.SeedLimitWhileStreaming, x.LimitWhileStreamingBytes)
		set(&c.SeedResume, x.Resume)
		if x.Rules != nil {
			c.SeedRules = x.Rules
		}
	}
	if x := f.Stream; x != nil {
		set(&c.Readahead, x.ReadaheadBytes)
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
