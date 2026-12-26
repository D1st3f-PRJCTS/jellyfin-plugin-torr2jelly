#!/usr/bin/env python3
"""Builds a private library snapshot for the golden layout tests (Tests/GoldenLayoutTests.cs).

Read-only on the server: it lists the files below the media root, asks TorrServer for its torrent list
(action "list", which does not wake torrents) and reads the plugin's alternate-streams.json. Infohashes are
replaced by stand-ins that keep their first 8 hex digits (file names carry them). Nothing secret is kept, but
the result lists what someone watches: keep it OUT of the repository (see README.md).
"""
import argparse
import hashlib
import json
import shlex
import subprocess
import sys

REMOTE_LAYOUT = r'''
import os, re, json, sys
root = sys.argv[1]
out = []
for base, dirs, files in os.walk(root):
    for name in files:
        path = os.path.join(base, name)
        rel = os.path.relpath(path, root)
        entry = {"p": rel}
        if name.lower().endswith(".strm"):
            try:
                text = open(path, encoding="utf-8-sig", errors="replace").read(4096).strip()
            except OSError:
                text = ""
            m = re.search(r"link=([0-9a-fA-F]{40})", text)
            i = re.search(r"index=(\d+)", text)
            ph = re.search(r"t2j-placeholder\?([^\s]*)", text)
            if m:
                entry["h"] = m.group(1).lower()
                entry["i"] = int(i.group(1)) if i else 1
            elif ph:
                entry["ph"] = ph.group(1)
        out.append(entry)
print(json.dumps(out, ensure_ascii=False))
'''


def ssh(host, command, stdin=None):
    result = subprocess.run(["ssh", "-o", "BatchMode=yes", host, command], input=stdin, capture_output=True, text=True, check=True)
    return result.stdout


def stand_in(h):
    return h[:8] + hashlib.sha1(("t2j-corpus:" + h).encode()).hexdigest()[8:] if h else h


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--ssh", required=True, help="ssh host of the server")
    parser.add_argument("--media-root", required=True, help="folder that holds the category folders, as seen on the host")
    parser.add_argument("--plugin-data", required=True, help="the plugin's data folder on the host (holds torr2jelly/alternate-streams.json)")
    parser.add_argument("--jellyfin-container", default="jellyfin", help="container that can reach TorrServer")
    parser.add_argument("--torrserver", default="http://torrserver:8090", help="TorrServer address as the container sees it")
    parser.add_argument("--category", action="append", required=True, metavar="NAME=FOLDER:TYPE",
                        help="a category as configured, e.g. Movies=movies:movie (repeat)")
    parser.add_argument("--stream-base", default="http://torrserver:8090", help="the stream address the .strm files use")
    parser.add_argument("--out", required=True, help="output file (outside the repository)")
    args = parser.parse_args()

    layout = json.loads(ssh(args.ssh, "python3 - " + shlex.quote(args.media_root), REMOTE_LAYOUT))
    raw = json.loads(ssh(args.ssh, "docker exec " + shlex.quote(args.jellyfin_container) + " curl -s -m 30 -X POST "
                         + shlex.quote(args.torrserver + "/torrents") + " -H 'Content-Type: application/json' -d '{\"action\":\"list\"}'"))
    try:
        legacy = json.loads(ssh(args.ssh, "cat " + shlex.quote(args.plugin_data.rstrip("/") + "/torr2jelly/alternate-streams.json")))
    except subprocess.CalledProcessError:
        legacy = {}

    torrents = []
    for t in raw:
        data = json.loads(t.get("data") or "{}").get("TorrServer", {})
        files = [{"id": f["id"], "path": f["path"], "length": f.get("length", 0)} for f in data.get("Files", [])]
        torrents.append({"hash": stand_in(t["hash"].lower()), "title": t.get("title", ""), "category": t.get("category", ""),
                         "size": int(t.get("torrent_size") or 0), "files": files})

    media = args.media_root.rstrip("/") + "/"
    alternates = {}
    for h, v in legacy.items():
        if not v.get("targetDir", "").startswith(media):
            continue
        strm = v.get("strmPath") or ""
        alternates[stand_in(h.lower())] = {"targetDir": v["targetDir"][len(media):],
                                            "strmPath": strm[len(media):] if strm.startswith(media) else "",
                                            "kind": v.get("kind", "alternate")}

    entries = []
    for e in layout:
        if "h" in e:
            e["h"] = stand_in(e["h"])
        entries.append(e)

    categories = []
    for spec in args.category:
        name, rest = spec.split("=", 1)
        folder, kind = rest.split(":", 1)
        categories.append({"name": name, "folder": folder, "type": kind})

    doc = {"source": "library snapshot; infohashes replaced by stand-ins keeping the first 8 hex digits",
           "streamBase": args.stream_base, "categories": categories,
           "layout": entries, "torrents": torrents, "alternateStreams": alternates}
    with open(args.out, "w", encoding="utf-8") as f:
        json.dump(doc, f, ensure_ascii=False)
    print(f"{len(entries)} files, {len(torrents)} torrents, {len(alternates)} registrations -> {args.out}", file=sys.stderr)


if __name__ == "__main__":
    main()
