package api_test

import (
	"encoding/json"
	"net/http"
	"net/http/httptest"
	"reflect"
	"sort"
	"strings"
	"testing"

	"github.com/anacrolix/torrent/bencode"
	"github.com/anacrolix/torrent/metainfo"

	"t2j-stream/internal/store"
)

// putWithInfo stores a synthetic torrent with its info.
func putWithInfo(t *testing.T, v *env, name string, trackers [][]string) string {
	t.Helper()
	info := metainfo.Info{Name: name, PieceLength: 16384, Pieces: make([]byte, 20), Length: 16384}
	ib, err := bencode.Marshal(info)
	if err != nil {
		t.Fatal(err)
	}
	h := metainfo.HashBytes(ib).HexString()
	if err := v.st.Put(&store.Record{Hash: h, Title: name, Name: name, Size: 16384, Trackers: trackers}, ib); err != nil {
		t.Fatal(err)
	}
	return h
}

func sortedKeys(m map[string]any) []string {
	var out []string
	for k := range m {
		out = append(out, k)
	}
	sort.Strings(out)
	return out
}

func TestProbeAction(t *testing.T) {
	tr := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		b, _ := bencode.Marshal(map[string]any{"complete": 5, "incomplete": 3, "interval": 1800, "peers": ""})
		w.Write(b)
	}))
	defer tr.Close()
	v := newEnv(t, nil)
	const tok = "probe-token"
	v.api.Token = tok
	bearer := map[string]string{"Authorization": "Bearer " + tok}
	h := putWithInfo(t, v, "Probe.mkv", [][]string{{tr.URL + "/announce?passkey=SECRETPASSKEY"}})

	// Before any probe: no "trackers" in list and get.
	for _, x := range listTorrents(t, v) {
		if _, ok := x["trackers"]; ok {
			t.Errorf("trackers before a probe: %v", x)
		}
	}

	if code, _ := v.postJSON("/torrents", map[string]any{"action": "probe", "hash": h}, nil); code != http.StatusUnauthorized {
		t.Errorf("probe without the token: %d", code)
	}
	if code, _ := v.postJSON("/torrents", map[string]any{"action": "probe"}, bearer); code != http.StatusBadRequest {
		t.Errorf("probe without a hash: %d", code)
	}
	if code, _ := v.postJSON("/torrents", map[string]any{"action": "probe", "hash": h, "mode": "scrape"}, bearer); code != http.StatusBadRequest {
		t.Errorf("unsupported mode: %d", code)
	}
	if code, _ := v.postJSON("/torrents", map[string]any{"action": "probe", "hash": strings.Repeat("ef", 20)}, bearer); code != http.StatusNotFound {
		t.Errorf("unknown hash: %d", code)
	}

	code, body := v.postJSON("/torrents", map[string]any{"action": "probe", "hash": h, "mode": "announce"}, bearer)
	if code != http.StatusOK {
		t.Fatalf("probe %d %s", code, body)
	}
	var res map[string]any
	if err := json.Unmarshal(body, &res); err != nil {
		t.Fatal(err)
	}
	if k := sortedKeys(res); !reflect.DeepEqual(k, []string{"hash", "note", "probed", "retry_after", "trackers"}) {
		t.Errorf("answer keys %v", k)
	}
	if res["probed"] != true || res["note"] != "" || res["hash"] != h {
		t.Errorf("answer %s", body)
	}
	trs, _ := res["trackers"].([]any)
	if len(trs) != 1 {
		t.Fatalf("trackers %s", body)
	}
	entry := trs[0].(map[string]any)
	if k := sortedKeys(entry); !reflect.DeepEqual(k, []string{"at", "fails", "host", "lastOk", "leechers", "ok", "seeders", "tier"}) {
		t.Errorf("entry keys %v", k)
	}
	if entry["host"] != "127.0.0.1" || entry["ok"] != true || entry["seeders"] != 5.0 || entry["leechers"] != 3.0 || entry["fails"] != 0.0 || entry["tier"] != 0.0 {
		t.Errorf("entry %v", entry)
	}
	if strings.Contains(string(body), "SECRETPASSKEY") {
		t.Error("passkey in the answer")
	}

	// list and get carry the same entry
	var listed map[string]any
	for _, x := range listTorrents(t, v) {
		if x["hash"] == h {
			listed = x
		}
	}
	if lt, _ := listed["trackers"].([]any); len(lt) != 1 || !reflect.DeepEqual(lt[0], entry) {
		t.Errorf("list trackers %v", listed["trackers"])
	}
	code, body = v.postJSON("/torrents", map[string]any{"action": "get", "hash": h}, nil)
	var got map[string]any
	json.Unmarshal(body, &got)
	if gt, _ := got["trackers"].([]any); code != 200 || len(gt) != 1 || !reflect.DeepEqual(gt[0], entry) {
		t.Errorf("get trackers %d %s", code, body)
	}

	// At once again: too soon, with the stored state.
	code, body = v.postJSON("/torrents", map[string]any{"action": "probe", "hash": h}, bearer)
	json.Unmarshal(body, &res)
	if code != 200 || res["probed"] != false || res["note"] != "too soon" || res["retry_after"].(float64) < 1 {
		t.Errorf("second probe %d %s", code, body)
	}
}

// A probe already running: the next request is refused at once with 429 and Retry-After.
func TestProbeBusyAnswer(t *testing.T) {
	release := make(chan struct{})
	reached := make(chan struct{}, 1)
	tr := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		if r.URL.Query().Get("event") == "started" {
			select {
			case reached <- struct{}{}:
			default:
			}
			<-release
		}
		b, _ := bencode.Marshal(map[string]any{"complete": 1, "incomplete": 0, "interval": 1800, "peers": ""})
		w.Write(b)
	}))
	defer tr.Close()
	v := newEnv(t, nil)
	slow := putWithInfo(t, v, "Busy1.mkv", [][]string{{tr.URL + "/announce"}})
	other := putWithInfo(t, v, "Busy2.mkv", [][]string{{tr.URL + "/announce"}})
	done := make(chan int, 1)
	go func() {
		code, _ := v.postJSON("/torrents", map[string]any{"action": "probe", "hash": slow}, nil)
		done <- code
	}()
	<-reached
	code, hdr, body := v.do("POST", "/torrents", strings.NewReader(`{"action":"probe","hash":"`+other+`"}`), map[string]string{"Content-Type": "application/json"})
	if code != http.StatusTooManyRequests || hdr.Get("Retry-After") != "10" || !strings.Contains(string(body), "probe busy") {
		t.Errorf("busy answer %d %q %s", code, hdr.Get("Retry-After"), body)
	}
	close(release)
	if code := <-done; code != 200 {
		t.Errorf("first probe %d", code)
	}
}
