package compat

// Stat is TorrServer's torrent state (server/torr/state/state.go).
type Stat int

const (
	StatAdded Stat = iota
	StatGettingInfo
	StatPreload
	StatWorking
	StatClosed
	StatInDB
)

func (s Stat) String() string {
	switch s {
	case StatAdded:
		return "Torrent added"
	case StatGettingInfo:
		return "Torrent getting info"
	case StatPreload:
		return "Torrent preload"
	case StatWorking:
		return "Torrent working"
	case StatClosed:
		return "Torrent closed"
	case StatInDB:
		return "Torrent in db"
	default:
		return "Torrent unknown status"
	}
}

// TorrentStatus has the field names, JSON tags and omitempty rules of TorrServer's
// state.TorrentStatus, so every reader of TorrServer's /torrents and /stream?stat answers keeps
// working. Fields TorrServer fills only for active torrents are left zero (and so omitted) for
// stored ones.
type TorrentStatus struct {
	Title               string     `json:"title"`
	Category            string     `json:"category"`
	Poster              string     `json:"poster"`
	Data                string     `json:"data,omitempty"`
	Timestamp           int64      `json:"timestamp"`
	Name                string     `json:"name,omitempty"`
	Hash                string     `json:"hash,omitempty"`
	TorrsHash           string     `json:"torrs_hash,omitempty"`
	Stat                Stat       `json:"stat"`
	StatString          string     `json:"stat_string"`
	LoadedSize          int64      `json:"loaded_size,omitempty"`
	TorrentSize         int64      `json:"torrent_size,omitempty"`
	PreloadedBytes      int64      `json:"preloaded_bytes,omitempty"`
	PreloadSize         int64      `json:"preload_size,omitempty"`
	DownloadSpeed       float64    `json:"download_speed,omitempty"`
	UploadSpeed         float64    `json:"upload_speed,omitempty"`
	TotalPeers          int        `json:"total_peers,omitempty"`
	PendingPeers        int        `json:"pending_peers,omitempty"`
	ActivePeers         int        `json:"active_peers,omitempty"`
	ConnectedSeeders    int        `json:"connected_seeders,omitempty"`
	HalfOpenPeers       int        `json:"half_open_peers,omitempty"`
	BytesWritten        int64      `json:"bytes_written,omitempty"`
	BytesWrittenData    int64      `json:"bytes_written_data,omitempty"`
	BytesRead           int64      `json:"bytes_read,omitempty"`
	BytesReadData       int64      `json:"bytes_read_data,omitempty"`
	BytesReadUsefulData int64      `json:"bytes_read_useful_data,omitempty"`
	ChunksWritten       int64      `json:"chunks_written,omitempty"`
	ChunksRead          int64      `json:"chunks_read,omitempty"`
	ChunksReadUseful    int64      `json:"chunks_read_useful,omitempty"`
	ChunksReadWasted    int64      `json:"chunks_read_wasted,omitempty"`
	PiecesDirtiedGood   int64      `json:"pieces_dirtied_good,omitempty"`
	PiecesDirtiedBad    int64      `json:"pieces_dirtied_bad,omitempty"`
	DurationSeconds     float64    `json:"duration_seconds,omitempty"`
	BitRate             string     `json:"bit_rate,omitempty"`
	FileStats           []FileStat `json:"file_stats,omitempty"`
	// Not in TorrServer: the last tracker probe of the torrent, absent until it is probed.
	Trackers []TrackerStatus `json:"trackers,omitempty"`
}

// TrackerStatus is what one tracker answered to the last probe. At and LastOK are unix seconds;
// Seeders and Leechers come from the last OK answer (LastOK, 0 when there was none).
type TrackerStatus struct {
	Host     string `json:"host"`
	Tier     int    `json:"tier"`
	OK       bool   `json:"ok"`
	Error    string `json:"error,omitempty"`
	At       int64  `json:"at"`
	Fails    int    `json:"fails"`
	Seeders  int    `json:"seeders"`
	Leechers int    `json:"leechers"`
	LastOK   int64  `json:"lastOk,omitempty"`
}
