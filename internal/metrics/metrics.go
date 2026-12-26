// Package metrics defines the Prometheus metrics of the service.
package metrics

import (
	"github.com/prometheus/client_golang/prometheus"
	"github.com/prometheus/client_golang/prometheus/collectors"
)

type Metrics struct {
	Registry *prometheus.Registry

	StreamTTFB       *prometheus.HistogramVec // labels: cache (warm|cold)
	StreamStalls     prometheus.Counter
	StreamStallTime  prometheus.Histogram
	StreamsActive    prometheus.Gauge
	StreamsTotal     *prometheus.CounterVec // labels: method, code
	StreamBytes      prometheus.Counter
	StreamStartError *prometheus.CounterVec // labels: reason

	TorrentLoads   *prometheus.CounterVec // labels: reason
	TorrentUnloads *prometheus.CounterVec // labels: reason
	PortChanges    *prometheus.CounterVec // labels: result
	SettingsSets   prometheus.Counter
	WriteErrors    prometheus.Counter
	TrackerProbes  *prometheus.CounterVec // labels: host, result (ok|failure|error)
}

// New creates the metrics. gauges are callbacks read at scrape time.
func New(g Gauges) *Metrics {
	r := prometheus.NewRegistry()
	r.MustRegister(collectors.NewGoCollector(), collectors.NewProcessCollector(collectors.ProcessCollectorOpts{}))
	m := &Metrics{
		Registry: r,
		StreamTTFB: prometheus.NewHistogramVec(prometheus.HistogramOpts{
			Name:    "t2j_stream_ttfb_seconds",
			Help:    "Time from a stream request to its first body byte. cache=warm when the first piece was on disk.",
			Buckets: []float64{0.01, 0.05, 0.1, 0.25, 0.5, 1, 2, 3, 5, 8, 13, 20, 30, 60},
		}, []string{"cache"}),
		StreamStalls: prometheus.NewCounter(prometheus.CounterOpts{
			Name: "t2j_stream_stalls_total",
			Help: "Reads of a stream that blocked longer than the stall threshold.",
		}),
		StreamStallTime: prometheus.NewHistogram(prometheus.HistogramOpts{
			Name:    "t2j_stream_stall_seconds",
			Help:    "Duration of stream reads that blocked longer than the stall threshold.",
			Buckets: []float64{2, 3, 5, 8, 13, 20, 30, 60, 120},
		}),
		StreamsActive: prometheus.NewGauge(prometheus.GaugeOpts{
			Name: "t2j_streams_active",
			Help: "Open stream requests.",
		}),
		StreamsTotal: prometheus.NewCounterVec(prometheus.CounterOpts{
			Name: "t2j_stream_requests_total",
			Help: "Stream requests by method and status code.",
		}, []string{"method", "code"}),
		StreamBytes: prometheus.NewCounter(prometheus.CounterOpts{
			Name: "t2j_stream_bytes_total",
			Help: "Body bytes sent to stream clients.",
		}),
		StreamStartError: prometheus.NewCounterVec(prometheus.CounterOpts{
			Name: "t2j_stream_start_errors_total",
			Help: "Stream requests that failed before sending data, by reason.",
		}, []string{"reason"}),
		TorrentLoads: prometheus.NewCounterVec(prometheus.CounterOpts{
			Name: "t2j_torrent_loads_total",
			Help: "Torrents added to the BitTorrent client, by reason.",
		}, []string{"reason"}),
		TorrentUnloads: prometheus.NewCounterVec(prometheus.CounterOpts{
			Name: "t2j_torrent_unloads_total",
			Help: "Torrents dropped from the BitTorrent client, by reason.",
		}, []string{"reason"}),
		PortChanges: prometheus.NewCounterVec(prometheus.CounterOpts{
			Name: "t2j_peer_port_changes_total",
			Help: "Peer port changes, by result.",
		}, []string{"result"}),
		SettingsSets: prometheus.NewCounter(prometheus.CounterOpts{
			Name: "t2j_settings_sets_total",
			Help: "/settings set requests.",
		}),
	}
	m.WriteErrors = prometheus.NewCounter(prometheus.CounterOpts{
		Name: "t2j_piece_write_errors_total",
		Help: "Piece writes that failed; the torrent pauses downloading until the disk has room.",
	})
	r.MustRegister(m.WriteErrors)
	m.TrackerProbes = prometheus.NewCounterVec(prometheus.CounterOpts{
		Name: "t2j_tracker_probes_total",
		Help: "Tracker probes (one-off announces of stored torrents) by tracker host and result: ok, failure (the tracker refused), error (no answer).",
	}, []string{"host", "result"})
	r.MustRegister(m.TrackerProbes)
	r.MustRegister(m.StreamTTFB, m.StreamStalls, m.StreamStallTime, m.StreamsActive, m.StreamsTotal,
		m.StreamBytes, m.StreamStartError, m.TorrentLoads, m.TorrentUnloads, m.PortChanges, m.SettingsSets)

	gauge := func(name, help string, f func() float64) {
		r.MustRegister(prometheus.NewGaugeFunc(prometheus.GaugeOpts{Name: name, Help: help}, f))
	}
	counter := func(name, help string, f func() float64) {
		r.MustRegister(prometheus.NewCounterFunc(prometheus.CounterOpts{Name: name, Help: help}, f))
	}
	gauge("t2j_cache_used_bytes", "Torrent data on disk, all torrents.", g.CacheUsed)
	gauge("t2j_cache_budget_bytes", "Disk budget for torrent data.", g.CacheBudget)
	gauge("t2j_cache_budget_ratio", "Used share of the disk budget.", func() float64 {
		if b := g.CacheBudget(); b > 0 {
			return g.CacheUsed() / b
		}
		return 0
	})
	gauge("t2j_disk_free_bytes", "Free space on the cache file system.", g.DiskFree)
	gauge("t2j_disk_min_free_bytes", "Floor of free space kept on the cache file system.", g.DiskMinFree)
	gauge("t2j_cache_open_files", "Open piece files.", g.OpenFiles)
	counter("t2j_cache_evicted_bytes_total", "Bytes of pieces evicted.", g.EvictedBytes)
	counter("t2j_cache_evicted_pieces_total", "Pieces evicted.", g.EvictedPieces)
	counter("t2j_cache_verified_pieces_total", "Pieces from disk whose hash was checked on first read and matched.", g.VerifiedOK)
	counter("t2j_cache_verify_failures_total", "Pieces from disk that failed the hash check and were deleted.", g.VerifyFailed)
	counter("t2j_cache_writes_refused_total", "Piece writes refused because the disk floor was reached.", g.WritesRefused)

	gauge("t2j_torrents_stored", "Torrents in the database.", g.TorrentsStored)
	gauge("t2j_torrents_loaded", "Torrents loaded in the BitTorrent client.", g.TorrentsLoaded)
	gauge("t2j_torrents_seeding", "Loaded torrents kept only by the seeding policy.", g.TorrentsSeeding)
	gauge("t2j_peers_connected", "Connected peers over loaded torrents.", g.PeersConnected)
	gauge("t2j_seeders_connected", "Connected seeders over loaded torrents.", g.SeedersConnected)
	gauge("t2j_peers_known", "Known peers over loaded torrents.", g.PeersKnown)
	gauge("t2j_download_speed_bytes", "Download rate of piece data, bytes per second.", g.DownloadSpeed)
	gauge("t2j_upload_speed_bytes", "Upload rate of piece data, bytes per second.", g.UploadSpeed)
	counter("t2j_downloaded_bytes_total", "Useful piece data downloaded from peers.", g.DownloadedTotal)
	counter("t2j_uploaded_bytes_total", "Piece data uploaded to peers.", g.UploadedTotal)
	counter("t2j_piece_hash_failures_total", "Downloaded pieces that failed their hash check.", g.PieceHashFailures)
	gauge("t2j_peer_port", "Current peer port.", g.PeerPort)
	gauge("t2j_upload_limit_bytes", "Global upload limit, bytes per second (0: none).", g.UploadLimit)
	return m
}

// Gauges are read at scrape time.
type Gauges struct {
	CacheUsed, CacheBudget, DiskFree, DiskMinFree, OpenFiles                 func() float64
	EvictedBytes, EvictedPieces, VerifiedOK, VerifyFailed, WritesRefused     func() float64
	TorrentsStored, TorrentsLoaded, TorrentsSeeding                          func() float64
	PeersConnected, SeedersConnected, PeersKnown, DownloadSpeed, UploadSpeed func() float64
	DownloadedTotal, UploadedTotal, PieceHashFailures, PeerPort, UploadLimit func() float64
}
