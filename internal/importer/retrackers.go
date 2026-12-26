package importer

import (
	"encoding/json"
	"net/url"
	"strings"

	bolt "go.etcd.io/bbolt"
)

// TorrServer appends public "retrackers" to every torrent it opens (RetrackersMode 1: its default
// list or a remote one; plus trackers.txt from its config directory) and saves the torrent with
// them. A private torrent must announce to its own trackers only (BEP 27).
//
// TorrServer keeps a .torrent's trackers as one tier (it flattens the announce list), and the
// retrackers come as further tiers. So for a private torrent the first tier is kept and the rest
// dropped; from the first tier, the known retrackers are dropped too.

// builtinRetrackers is TorrServer's built-in default list (settings.DefaultTrackersText).
var builtinRetrackers = []string{
	"http://retracker.local/announce",
	"http://bt4.t-ru.org/ann?magnet",
	"http://retracker.mgts.by:80/announce",
	"http://tracker.city9x.com:2710/announce",
	"http://tracker.electro-torrent.pl:80/announce",
	"http://tracker.internetwarriors.net:1337/announce",
	"http://tracker2.itzmx.com:6961/announce",
	"udp://opentor.org:2710",
	"udp://public.popcorn-tracker.org:6969/announce",
	"udp://tracker.opentrackr.org:1337/announce",
	"http://bt.svao-ix.ru/announce",
	"udp://explodie.org:6969/announce",
	"wss://tracker.btorrent.xyz",
	"wss://tracker.openwebtorrent.com",
}

// Retrackers is a set of tracker URLs known to be TorrServer's additions.
type Retrackers map[string]bool

func NewRetrackers(extra ...string) Retrackers {
	r := Retrackers{}
	for _, u := range builtinRetrackers {
		r.add(u)
	}
	for _, u := range extra {
		r.add(u)
	}
	return r
}

func (r Retrackers) add(u string) {
	if u = normTracker(u); u != "" {
		r[u] = true
	}
}

// AddList adds a newline-separated list (TorrServer's DefaultTrackers setting, trackers.txt).
func (r Retrackers) AddList(text string) {
	for _, line := range strings.Split(text, "\n") {
		line = strings.TrimSpace(line)
		if line != "" && !strings.HasPrefix(line, "#") {
			r.add(line)
		}
	}
}

func normTracker(u string) string {
	u = strings.TrimSpace(u)
	p, err := url.Parse(u)
	if err != nil || p.Host == "" {
		return strings.ToLower(u)
	}
	p.Scheme = strings.ToLower(p.Scheme)
	p.Host = strings.ToLower(p.Host)
	return p.String()
}

// CleanPrivate is the tracker list a private torrent imported from TorrServer keeps, and what was
// dropped.
func (r Retrackers) CleanPrivate(tiers [][]string) (kept [][]string, dropped []string) {
	for i, tier := range tiers {
		var t []string
		for _, tr := range tier {
			if i > 0 || r[normTracker(tr)] {
				dropped = append(dropped, tr)
				continue
			}
			t = append(t, tr)
		}
		if len(t) > 0 {
			kept = append(kept, t)
		}
	}
	return kept, dropped
}

// addFromSettings adds TorrServer's configured default trackers (bucket "Settings", key "BitTorr").
func (r Retrackers) addFromSettings(tx *bolt.Tx) {
	b := tx.Bucket([]byte("Settings"))
	if b == nil {
		return
	}
	v := b.Get([]byte("BitTorr"))
	if v == nil {
		return
	}
	var s struct{ DefaultTrackers string }
	if json.Unmarshal(v, &s) == nil {
		r.AddList(s.DefaultTrackers)
	}
}
