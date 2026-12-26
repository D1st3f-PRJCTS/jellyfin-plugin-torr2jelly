package engine

import "t2j-stream/internal/store"

// Health is the engine part of /t2j/health.
type Health struct {
	Status       string         `json:"status"`
	StatusReason string         `json:"status_reason,omitempty"`
	Streams      int64          `json:"streams"`
	Torrents     map[string]int `json:"torrents"`
	Cache        map[string]any `json:"cache"`
	Network      map[string]any `json:"network"`
}

func (e *Engine) Health() Health {
	loaded, seeding := e.counts()
	h := Health{
		Status:  "ok",
		Streams: e.streams.Load(),
		Torrents: map[string]int{
			"stored":  len(e.store.List()),
			"loaded":  loaded,
			"seeding": seeding,
		},
		Cache: map[string]any{
			"used":      e.cache.Used(),
			"budget":    e.cache.Budget(),
			"disk_free": e.cache.DiskFree(),
			"min_free":  e.cache.MinFree(),
		},
		Network: map[string]any{
			"mode":           e.conf().NetworkMode,
			"socket_network": e.socks.Network().Name(),
			"peer_port":      e.socks.Port(),
			"port_source":    e.portSource(),
			"tcp_conns":      e.socks.Conns(),
		},
	}
	if e.tunnelMode() {
		th := e.tunnelHealth()
		h.Network["tunnel"] = th
		if th["state"] != "up" {
			h.Status, h.StatusReason = "degraded", "tunnel "+th["state"].(string)+": no torrent traffic"
			if msg, ok := th["error"].(string); ok {
				h.StatusReason += " (" + msg + ")"
			}
		}
	}
	if mode, sn := e.conf().NetworkMode, e.socks.Network().Name(); mode != sn && h.Status == "ok" {
		h.Status, h.StatusReason = "degraded", "sockets are on the "+sn+" network, mode is "+mode
	}
	if e.cache.DiskFree() < e.cache.MinFree() {
		h.Status, h.StatusReason = "degraded", "free disk space below the floor"
	}
	return h
}

func (e *Engine) portSource() string {
	e.mu.Lock()
	defer e.mu.Unlock()
	if e.portSrc == "" {
		return "config"
	}
	return e.portSrc
}

// Store is the torrent database.
func (e *Engine) Store() *store.Store { return e.store }
