package compat

// BTSets mirrors TorrServer's settings object (server/settings/btsets.go): /settings "get" returns
// it and "set" takes it back. Field names are Go's default JSON names, as in TorrServer. Only a few
// fields mean something here (see engine.applySettings); the rest are stored and returned as they
// were set, so a client that writes the whole object back changes nothing by accident.
type BTSets struct {
	CacheSize       int64
	ReaderReadAHead int
	PreloadCache    int

	UseDisk           bool
	TorrentsSavePath  string
	RemoveCacheOnDrop bool

	ForceEncrypt             bool
	RetrackersMode           int
	TrackersListURL          string
	DefaultTrackers          string
	TorrentDisconnectTimeout int
	EnableDebug              bool

	EnableDLNA    bool
	EnableBonjour bool
	FriendlyName  string

	EnableRutorSearch bool

	EnableTorznabSearch bool
	TorznabUrls         []TorznabConfig

	TMDBSettings TMDBConfig

	EnableIPv6        bool
	DisableTCP        bool
	DisableUTP        bool
	DisableUPNP       bool
	DisableDHT        bool
	DisablePEX        bool
	DisableUpload     bool
	DownloadRateLimit int // KiB/s, 0 is unlimited
	UploadRateLimit   int // KiB/s, 0 is unlimited
	ConnectionsLimit  int
	PeersListenPort   int

	EnableLPD bool
	LPDIPv6   bool

	SslPort int
	SslCert string
	SslKey  string

	ResponsiveMode bool

	ShowFSActiveTorr bool

	StoreSettingsInJson bool
	StoreViewedInJson   bool

	TrackTimecode bool

	MergeAllM3U bool
}

type TorznabConfig struct {
	Host       string
	Key        string
	Name       string
	Categories string
	CatType    string
}

type TMDBConfig struct {
	APIKey     string
	APIURL     string
	ImageURL   string
	ImageURLRu string
}
