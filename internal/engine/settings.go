package engine

import (
	"encoding/json"
	"fmt"
	"time"

	"golang.org/x/time/rate"

	"t2j-stream/internal/compat"
)

// Settings TorrServer clients send, and what they do here:
//
//	CacheSize                -> total disk budget (unless T2J_CACHE_BUDGET is set)
//	TorrentDisconnectTimeout -> how long a torrent stays loaded after its last reader, capped by
//	                            T2J_LINGER_MAX; seeding is the separate seeding policy
//	PeersListenPort          -> peer port, changed in place, streams continue
//	UploadRateLimit          -> global upload limit, KiB/s (unless T2J_UPLOAD_LIMIT is set)
//	DownloadRateLimit        -> global download limit, KiB/s (unless T2J_DOWNLOAD_LIMIT is set)
//	ConnectionsLimit         -> peer connections per torrent
//
// Nothing here drops a torrent or a stream. Every other field is kept and returned as it was set.

func (e *Engine) defaultSettings() compat.BTSets {
	return compat.BTSets{
		CacheSize:                e.conf().CacheBudget,
		ReaderReadAHead:          95,
		PreloadCache:             0,
		UseDisk:                  true,
		TorrentsSavePath:         e.conf().CacheDir,
		RetrackersMode:           0,
		TorrentDisconnectTimeout: int(e.conf().Linger / time.Second),
		EnableIPv6:               e.conf().EnableIPv6,
		DisableTCP:               false,
		DisableUTP:               !e.conf().EnableUTP,
		DisableUPNP:              true,
		DisableDHT:               !e.conf().EnableDHT,
		DisablePEX:               !e.conf().EnablePEX,
		DownloadRateLimit:        kib(e.conf().DownloadLimit),
		UploadRateLimit:          kib(e.conf().UploadLimit),
		ConnectionsLimit:         e.conf().ConnsPerTorrent,
		PeersListenPort:          e.conf().PeerPort,
		EnableLPD:                e.conf().EnableLPD,
		FriendlyName:             "t2j-stream",
	}
}

func kib(bytesPerSec int64) int {
	if bytesPerSec <= 0 {
		return 0
	}
	return int((bytesPerSec + 1023) / 1024)
}

func (e *Engine) loadSettings() {
	buf := e.store.Settings()
	if buf == nil {
		return
	}
	var raw map[string]json.RawMessage
	if err := json.Unmarshal(buf, &raw); err != nil {
		e.log.Warn("stored settings unreadable, using defaults", "err", err)
		return
	}
	s := e.settings
	if err := mergeSettings(&s, raw); err != nil {
		e.log.Warn("stored settings unreadable, using defaults", "err", err)
		return
	}
	e.settings = s
}

// Settings is the /settings "get" answer: the stored object with the values in effect for the
// fields that mean something here.
func (e *Engine) Settings() compat.BTSets {
	e.mu.Lock()
	s := e.settings
	e.mu.Unlock()
	s.PeersListenPort = e.socks.Port()
	if e.conf().CacheBudgetLocked {
		// Return what the client set, so a client comparing values does not push them again.
	} else {
		s.CacheSize = e.cache.Budget()
	}
	s.DisableDHT = !e.conf().EnableDHT
	s.DisableUTP = !e.conf().EnableUTP
	s.DisableUPNP = true
	s.EnableLPD = e.conf().EnableLPD
	return s
}

// ApplySettings handles /settings "set". Only the keys present in raw change; TorrServer replaces the
// whole object, but merging keeps a client that sends a partial object from resetting the rest.
func (e *Engine) ApplySettings(raw map[string]json.RawMessage) error {
	e.M.SettingsSets.Inc()
	e.mu.Lock()
	s := e.settings
	e.mu.Unlock()
	if err := mergeSettings(&s, raw); err != nil {
		return err
	}
	e.applyMappedSettings(s, true)
	e.mu.Lock()
	port := s.PeersListenPort
	s.PeersListenPort = e.settings.PeersListenPort
	e.settings = s
	e.mu.Unlock()
	if _, ok := raw["PeersListenPort"]; ok && port > 0 && port != e.socks.Port() {
		if err := e.SetPeerPort(port, "settings"); err != nil {
			e.log.Warn("settings: peer port not changed", "port", port, "err", err)
		}
	}
	e.persistSettings()
	return nil
}

func mergeSettings(s *compat.BTSets, raw map[string]json.RawMessage) error {
	// Round-trip through JSON: unmarshalling the present keys over the current object changes
	// exactly those fields.
	buf, err := json.Marshal(raw)
	if err != nil {
		return err
	}
	if err := json.Unmarshal(buf, s); err != nil {
		return fmt.Errorf("settings: %w", err)
	}
	return nil
}

func (e *Engine) persistSettings() {
	e.mu.Lock()
	s := e.settings
	e.mu.Unlock()
	buf, err := json.Marshal(s)
	if err == nil {
		err = e.store.PutSettings(buf)
	}
	if err != nil {
		e.log.Error("saving settings", "err", err)
	}
}

// applyMappedSettings puts the mapped fields of s into effect. logChanges is false at startup.
func (e *Engine) applyMappedSettings(s compat.BTSets, logChanges bool) {
	var changes []any
	if !e.conf().CacheBudgetLocked && s.CacheSize > 0 && s.CacheSize != e.cache.Budget() {
		changes = append(changes, "cache_budget", s.CacheSize)
		e.cache.SetBudget(s.CacheSize)
	}
	if s.TorrentDisconnectTimeout > 0 {
		l := time.Duration(s.TorrentDisconnectTimeout) * time.Second
		if l > e.conf().LingerMax {
			l = e.conf().LingerMax
		}
		e.mu.Lock()
		if l != e.linger {
			changes = append(changes, "linger", l.String())
			e.linger = l
		}
		e.mu.Unlock()
	}
	if !e.conf().UploadLimitLocked {
		want := limitOfKiB(s.UploadRateLimit)
		if want != e.upLimiter.Limit() {
			changes = append(changes, "upload_limit_kib", s.UploadRateLimit)
			e.upLimiter.SetLimit(want)
		}
	}
	if !e.conf().DownloadLimitLocked {
		want := limitOfKiB(s.DownloadRateLimit)
		if want != e.downLimiter.Limit() {
			changes = append(changes, "download_limit_kib", s.DownloadRateLimit)
			e.downLimiter.SetLimit(want)
		}
	}
	if s.ConnectionsLimit > 0 {
		e.mu.Lock()
		if s.ConnectionsLimit != e.conns {
			changes = append(changes, "conns_per_torrent", s.ConnectionsLimit)
			e.conns = s.ConnectionsLimit
			for _, a := range e.active {
				a.t.SetMaxEstablishedConns(e.conns)
			}
		}
		e.mu.Unlock()
	}
	if logChanges && len(changes) > 0 {
		e.log.Info("settings applied", changes...)
	}
}

func limitOfKiB(kib int) rate.Limit {
	if kib <= 0 {
		return rate.Inf
	}
	return rate.Limit(kib * 1024)
}
