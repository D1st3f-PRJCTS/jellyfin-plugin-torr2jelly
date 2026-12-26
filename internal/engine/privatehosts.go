package engine

import (
	"net"
	"net/url"
	"sort"
	"strings"

	"golang.org/x/net/publicsuffix"
)

// PrivateHost is a registered domain the private torrents announce to.
type PrivateHost struct {
	Host     string   `json:"host"`
	Torrents int      `json:"torrents"`
	Trackers []string `json:"trackers"`
}

// PrivateHosts answers GET /t2j/trackers/private-hosts: a suggestion for
// network.private_tracker_hosts, read from the stored torrents only.
type PrivateHosts struct {
	Hosts                   []PrivateHost `json:"hosts"`
	PrivateTorrents         int           `json:"private_torrents"`
	TorrentsWithoutTrackers int           `json:"torrents_without_trackers"`
}

// PrivateTrackerHosts collects the hosts of the first tracker tier of every stored private
// torrent, grouped by registered domain (eTLD+1: bt.example.org -> example.org,
// tracker.example.co.uk -> example.co.uk). IP addresses and single-label names are kept as they
// are. Only host names leave here, never paths or passkeys. Nothing is loaded or announced.
func (e *Engine) PrivateTrackerHosts() PrivateHosts {
	type agg struct {
		torrents map[string]bool
		trackers map[string]bool
	}
	groups := map[string]*agg{}
	out := PrivateHosts{Hosts: []PrivateHost{}}
	for _, r := range e.store.List() {
		if !r.Private {
			continue
		}
		out.PrivateTorrents++
		var hosts []string
		if len(r.Trackers) > 0 {
			for _, tr := range r.Trackers[0] {
				if h := trackerHost(tr); h != "" {
					hosts = append(hosts, h)
				}
			}
		}
		if len(hosts) == 0 {
			out.TorrentsWithoutTrackers++
			continue
		}
		for _, h := range hosts {
			d := registeredDomain(h)
			g := groups[d]
			if g == nil {
				g = &agg{torrents: map[string]bool{}, trackers: map[string]bool{}}
				groups[d] = g
			}
			g.torrents[r.Hash] = true
			g.trackers[h] = true
		}
	}
	for d, g := range groups {
		ph := PrivateHost{Host: d, Torrents: len(g.torrents)}
		for h := range g.trackers {
			ph.Trackers = append(ph.Trackers, h)
		}
		sort.Strings(ph.Trackers)
		out.Hosts = append(out.Hosts, ph)
	}
	sort.Slice(out.Hosts, func(i, j int) bool {
		if out.Hosts[i].Torrents != out.Hosts[j].Torrents {
			return out.Hosts[i].Torrents > out.Hosts[j].Torrents
		}
		return out.Hosts[i].Host < out.Hosts[j].Host
	})
	return out
}

// trackerHost is the lower-case host name of a tracker URL (no scheme, port, path or query).
func trackerHost(tr string) string {
	u, err := url.Parse(strings.TrimSpace(tr))
	if err != nil {
		return ""
	}
	return strings.TrimSuffix(strings.ToLower(u.Hostname()), ".")
}

func registeredDomain(h string) string {
	if net.ParseIP(h) != nil || !strings.Contains(h, ".") {
		return h
	}
	if d, err := publicsuffix.EffectiveTLDPlusOne(h); err == nil {
		return d
	}
	return h
}
