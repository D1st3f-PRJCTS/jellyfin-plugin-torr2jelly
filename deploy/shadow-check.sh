#!/bin/sh
# Smoke check of a running t2j-stream (shadow run): token rules, adding a public torrent (Sintel),
# HEAD and Range reads through /stream, health and TTFB metrics. Needs only sh and curl, e.g. in
# the gluetun network namespace:
#
#   docker run --rm --network container:gluetun -v "$PWD/t2j-stream:/w:ro" \
#     -e T2J_TOKEN_FILE=/w/data/api-token curlimages/curl sh /w/deploy/shadow-check.sh
#
# Settings (environment):
#   T2J_URL         engine address (default http://127.0.0.1:8091)
#   T2J_TOKEN       API token, or T2J_TOKEN_FILE: a file holding it (required)
#   TORRENT_URL     public .torrent to add (default: Sintel from webtorrent.io)
#   TORRENT_FILE    local .torrent instead of TORRENT_URL
#   FILE_MATCH      path suffix of the file to stream (default Sintel.mp4)
#   KEEP=1          keep the torrent afterwards (default: removed at the end)
#   TIMEOUT         seconds per stream request (default 120)
set -u

BASE=${T2J_URL:-http://127.0.0.1:8091}
TORRENT_URL=${TORRENT_URL:-https://webtorrent.io/torrents/sintel.torrent}
FILE_MATCH=${FILE_MATCH:-Sintel.mp4}
TIMEOUT=${TIMEOUT:-120}
TOKEN=${T2J_TOKEN:-}
if [ -z "$TOKEN" ] && [ -n "${T2J_TOKEN_FILE:-}" ]; then
	TOKEN=$(tr -d ' \r\n' < "$T2J_TOKEN_FILE")
fi
if [ -z "$TOKEN" ]; then
	echo "set T2J_TOKEN or T2J_TOKEN_FILE" >&2
	exit 2
fi
AUTH="Authorization: Bearer $TOKEN"
TMP=$(mktemp -d)
trap 'rm -rf "$TMP"' EXIT

PASS=0
FAIL=0
ok() { PASS=$((PASS + 1)); echo "  ok    $*"; }
bad() { FAIL=$((FAIL + 1)); echo "  FAIL  $*"; }
expect() { # expect <want> <got> <what>
	if [ "$2" = "$1" ]; then ok "$3 -> $2"; else bad "$3 -> $2 (want $1)"; fi
}
code() { curl -s -o /dev/null -w '%{http_code}' --max-time 30 "$@"; }
# field <json> <name>: a scalar JSON field (string or number), first occurrence
field() { printf '%s' "$1" | sed -n "s/.*\"$2\":\"\{0,1\}\([^\",}]*\).*/\1/p" | head -n 1; }

echo "== engine $BASE"
echo "  echo:    $(curl -s --max-time 10 "$BASE/echo")"
echo "  version: $(curl -s --max-time 10 "$BASE/t2j/version")"
H=$(curl -s --max-time 10 "$BASE/t2j/health")
[ -n "$H" ] || { echo "engine not reachable at $BASE" >&2; exit 1; }
echo "  health:  $H"

echo "== without a token: mutations refused, reads open"
expect 401 "$(code -X POST -H 'Content-Type: application/json' -d '{"action":"add","link":"magnet:?xt=urn:btih:0123456789abcdef0123456789abcdef01234567"}' "$BASE/torrents")" "POST /torrents add"
expect 401 "$(code -X POST -H 'Content-Type: application/json' -d '{"action":"rem","hash":"0123456789abcdef0123456789abcdef01234567"}' "$BASE/torrents")" "POST /torrents rem"
expect 401 "$(code -X POST -F 'file=@/dev/null' "$BASE/torrent/upload")" "POST /torrent/upload"
expect 401 "$(code -X POST -H 'Content-Type: application/json' -d '{"action":"set","sets":{}}' "$BASE/settings")" "POST /settings set"
expect 401 "$(code -X PATCH -H 'Content-Type: application/json' -d '{}' "$BASE/t2j/config")" "PATCH /t2j/config"
expect 401 "$(code -X POST "$BASE/t2j/shutdown")" "POST /t2j/shutdown"
expect 401 "$(code "$BASE/t2j/debug/client")" "GET /t2j/debug/client"
expect 401 "$(code "$BASE/stream?link=magnet:%3Fxt%3Durn:btih:0123456789abcdef0123456789abcdef01234567&index=1&play")" "GET /stream by magnet"
expect 200 "$(code -X POST -H 'Content-Type: application/json' -d '{"action":"list"}' "$BASE/torrents")" "POST /torrents list"
expect 200 "$(code -X POST -H 'Content-Type: application/json' -d '{"action":"get"}' "$BASE/settings")" "POST /settings get"
expect 401 "$(code -X POST -H 'Authorization: Bearer wrong' -H 'Content-Type: application/json' -d '{"action":"set","sets":{}}' "$BASE/settings")" "POST /settings set, wrong token"

echo "== add the test torrent"
if [ -n "${TORRENT_FILE:-}" ]; then
	cp "$TORRENT_FILE" "$TMP/t.torrent"
else
	curl -fsSL --max-time 60 -o "$TMP/t.torrent" "$TORRENT_URL" || { bad "download $TORRENT_URL"; }
fi
UP=$(curl -s --max-time 60 -H "$AUTH" -F "file=@$TMP/t.torrent;type=application/x-bittorrent" -F save=true -F category=Test "$BASE/torrent/upload")
HASH=$(field "$UP" hash)
if printf '%s' "$HASH" | grep -Eq '^[0-9a-f]{40}$'; then ok "upload -> hash $HASH"; else bad "upload: $UP"; echo "results: $PASS ok, $FAIL failed"; exit 1; fi
ID=$(printf '%s' "$UP" | sed 's/},{/}\n{/g' | grep "\"path\":\"[^\"]*$FILE_MATCH\"" | sed -n 's/.*"id":\([0-9]*\).*/\1/p' | head -n 1)
[ -n "$ID" ] && ok "file $FILE_MATCH -> id $ID" || { bad "no file matching $FILE_MATCH in: $UP"; ID=1; }
LOADED0=$(field "$(curl -s "$BASE/t2j/health")" loaded)

S="$BASE/stream?link=$HASH&index=$ID&play"
echo "== HEAD (answered from the stored info, the torrent stays out of the swarm)"
curl -s -I --max-time 30 "$S" > "$TMP/head"
sed 's/\r$//' "$TMP/head" | sed 's/^/    /'
expect 200 "$(sed -n '1s/^HTTP\/[0-9.]* \([0-9]*\).*/\1/p' "$TMP/head")" "HEAD status"
LEN=$(sed -n 's/^[Cc]ontent-[Ll]ength: *\([0-9]*\).*/\1/p' "$TMP/head")
grep -qi '^accept-ranges: bytes' "$TMP/head" && ok "Accept-Ranges: bytes" || bad "no Accept-Ranges"
[ -n "$LEN" ] && [ "$LEN" -gt 0 ] && ok "Content-Length $LEN" || bad "no Content-Length"
expect "$LOADED0" "$(field "$(curl -s "$BASE/t2j/health")" loaded)" "torrents loaded after HEAD (unchanged)"

rangeget() { # rangeget <label> <range> <expected bytes>
	out=$(curl -s -o "$TMP/body" --max-time "$TIMEOUT" -H "Range: bytes=$2" \
		-w '%{http_code} %{time_starttransfer} %{time_total} %{size_download} %{speed_download}' "$S")
	set -- "$1" "$2" "$3" $out
	printf '    %-22s range=%-24s code=%s ttfb=%ss total=%ss bytes=%s speed=%sB/s\n' "$1" "$2" "$4" "$5" "$6" "$7" "$8"
	[ "$4" = 206 ] && [ "$7" = "$3" ] && ok "$1" || bad "$1 (code $4, bytes $7, want 206 and $3)"
}
echo "== Range reads"
LEN=${LEN:-0}
MID=$((LEN / 2))
rangeget "start (cold)" "0-1048575" 1048576
rangeget "middle 2 MiB" "$MID-$((MID + 2097151))" 2097152
rangeget "tail 100000" "-100000" 100000
rangeget "start again (warm)" "0-1048575" 1048576
expect 416 "$(code -H "Range: bytes=$((LEN + 10))-" "$S")" "range past the end"

echo "== health"
echo "  $(curl -s --max-time 10 "$BASE/t2j/health")"
echo "== metrics"
curl -s --max-time 10 "$BASE/metrics" | grep -E '^t2j_(stream_ttfb_seconds_(sum|count)|stream_stalls_total|stream_requests_total|stream_start_errors_total|peers_connected|seeders_connected|download_speed_bytes|cache_used_bytes|cache_budget_bytes|disk_free_bytes|torrents_(stored|loaded|seeding)|peer_port)' | sed 's/^/    /'

if [ "${KEEP:-0}" != 1 ]; then
	expect 200 "$(code -X POST -H "$AUTH" -H 'Content-Type: application/json' -d "{\"action\":\"rem\",\"hash\":\"$HASH\"}" "$BASE/torrents")" "remove the test torrent"
fi

echo "results: $PASS ok, $FAIL failed"
[ "$FAIL" -eq 0 ]
