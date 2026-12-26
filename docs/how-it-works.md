# How it works

- [The big picture](#the-big-picture)
- [Playback](#playback)
- [The library files](#the-library-files): [manifest](#library-manifest), [transactions](#file-transactions), [targeted refresh](#targeted-refresh), [watched state](#watched-state)
- [Streaming backends](#streaming-backends): [built-in engine](#built-in-engine), [switching the backend](#switching-the-backend)
- [Automatic jobs](#automatic-jobs): [library sync](#library-sync), [new episodes](#new-episodes), [placeholder movies](#placeholder-movies), [preferred audio language](#preferred-audio-language), [out-of-date releases](#out-of-date-releases), [next-episode warm-up](#next-episode-warm-up)
- [Trending now](#trending-now)
- [Web client integration](#web-client-integration)

## The big picture

```mermaid
flowchart LR
    IDX["Prowlarr / Torznab"] -->|search results| T2J["Torr2Jelly<br/>(inside Jellyfin)"]
    T2J -->|add torrent| BE["Streaming backend<br/>built-in engine or TorrServer"]
    T2J -->|writes .strm + .nfo| LIB["Library folders"]
    LIB --> JF["Jellyfin"]
    JF --> CL["Clients"]
    BE -.->|stream| JF
```

1. You search; the plugin asks your indexers. For a title already in the library it asks by IMDb / TVDB / TMDb id where the indexer supports it, and by name elsewhere; the releases that are certainly the title come first.
2. You add a release; the plugin hands the torrent to the streaming backend and writes `.strm` files (one per video file, pointing at `{backend}/stream?link=<infohash>&index=<file>&play`) and `.nfo` files with the ids it knows into the category folder.
3. Jellyfin is told exactly which paths changed, and the items appear.
4. On playback the backend streams the torrent on demand.

A `.torrent` file keeps the trackers and passkeys of a private torrent, which a bare magnet link would lose; adding a file is for administrators.

## Playback

For a `.strm` Jellyfin offers the stream as a remote source. Clients that may open remote URLs themselves (Android TV and others) then try the internal streaming address first, which is often unreachable from their network; after a few seconds they give up and ask for a remux. With **Play through the Jellyfin server** (on by default) the plugin edits Jellyfin's PlaybackInfo answers so that this never happens:

- **Jellyfin 10.11 and later:** the source is presented as a library file. Clients direct-play `/Videos/{id}/stream?static=true`, which Jellyfin answers by proxying the item's real path with Range requests. No ffmpeg, seeking works, the backend stays internal.
- **Jellyfin 10.9 and 10.10:** these proxy a remote source without Range, so direct play could not seek. The request asks for no direct play, and the client starts the remux at once.

Jellyfin re-reads a `.strm` file whenever it is played. With the built-in engine the files point at `127.0.0.1`, which only the server can reach, so this setting is required there.

## The library files

### Library manifest

For every torrent placed in the library, the plugin records where its files are (`{Jellyfin data}/torr2jelly/library-manifest.json`, written atomically with a `.bak` copy). A torrent that is in the manifest keeps its folder and file names, whatever later versions of the name parsers or the naming templates would compute. A damaged manifest is set aside and rebuilt from the files on disk, which is always possible because every `.strm` says which torrent and file it plays.

### File transactions

Every change to the library (a `.strm`, an `.nfo`, a poster, a folder) goes through a transaction. Before a change is made it is journaled and flushed to disk: the path, what is there now (the old bytes of a file that is overwritten or deleted) and the fingerprint of what will be there. A failure or cancellation takes the changes back at once, newest first; a change is only undone while the file still holds exactly what the transaction wrote, a folder is never created to put a file back, and nothing below an unavailable root (an unmounted disk) is touched. A journal that a crash left behind is taken back at the next start only while it is recent.

### Targeted refresh

Instead of a library scan, the plugin asks Jellyfin to refresh the nearest existing folder item of each change with only the changed paths listed, as Jellyfin's own Live TV recordings do. New files become items, vanished ones are removed, and only the listed items get their metadata refreshed. Changes are collected into one refresh a moment after the last of them, and Jellyfin's real-time monitor is told to look away from the folders a transaction changes, so nothing is refreshed twice. Where this is not possible the plugin falls back to reporting the changed folders, and as a last resort to a library scan. It works the same in Jellyfin 10.9 to 12.x.

### Watched state

Jellyfin keeps watched state by ids (series ids plus episode number, movie ids), not by file. An episode that was missing, a series marked watched as a whole, a placeholder or a Trakt import can therefore make a new file arrive already marked watched. When the plugin adds an episode that was not in the library, or fills a placeholder movie, it takes that carried-over mark off for every user, unless the user played the file after it was added. Nothing else in the library is touched. When the plugin moves files (merging series folders), it carries the watched state over to the new items.

## Streaming backends

### Built-in engine

`t2j-stream` (Go, anacrolix/torrent) answers the same requests the plugin makes of TorrServer and numbers the files of a torrent the same way, so existing `.strm` files keep working. Beyond that:

- one disk budget for all torrents, evicting the least recently read pieces but never those around an open stream, with a floor of free disk space;
- private torrents per BEP 27: no DHT, PEX or LSD, and no foreign trackers added;
- proper tracker events, and seeding after viewing by ratio or time, with a speed limit while a stream plays;
- a userspace WireGuard tunnel for all swarm traffic, with NAT-PMP port forwarding; fail-closed: no tunnel, no swarm traffic;
- pieces found on disk after a restart are verified against their hash before they are served.

The plugin downloads the engine binary of its own release from GitHub, checks it against the SHA-256 compiled into the plugin, keeps it under `{Jellyfin data}/torr2jelly/engine/bin/` and runs it as a child process on `127.0.0.1` only. It restarts the engine if it fails, shows its state (version, streams, torrents, cache, tunnel, forwarded port) and copies its log into Jellyfin's log. The engine's source is in [`engine/`](../engine/README.md).

### Switching the backend

A fresh install needs no switch: it starts on the built-in engine. For an installation on TorrServer (or one going back to it), choosing the other variant under **Settings → Streaming** opens a box that says what the switch changes (how many library torrents, how many are missing in the target, how many files are rewritten) before anything happens:

- To the built-in engine: the engine must run first, so the box offers **Start the engine** (it then runs next to TorrServer until you switch; cancelled or failed, it is turned off again). Without a VPN it asks you to confirm that trackers see the server's address. **Move the list from TorrServer** brings TorrServer's torrents over beforehand; the cache is not moved.
- The switch refuses while **Play through the Jellyfin server** is off or the target does not answer, and asks again when the target lacks torrents of the library.
- It then changes the backend and rewrites the address in the library's `.strm` files (`http://torrserver:8090/stream?...` becomes `http://127.0.0.1:8091/stream?...`; hash and file index stay), versions and placeholders included, atomically per file and under the library's lock, and again later until nothing is left. Nothing is deleted.

While TorrServer is in use and the built-in engine still runs next to it, the Overview and the TorrServer panel say so, with **Turn it off**.

## Automatic jobs

| Scheduled task (Dashboard → Scheduled Tasks) | Default |
| --- | --- |
| Torr2Jelly Library Sync | every 15 minutes |
| Torr2Jelly New Episodes & Placeholders | every 3 hours |
| Torr2Jelly Stale Releases | every 6 hours |
| Torr2Jelly Preferred Audio Language | every 12 hours |
| Torr2Jelly Stream Details Backfill | daily at 04:00 |

Every automatic pick keeps, per item, the releases it looked at with their score or the reason each was refused; the Library tab and the **Why it is not here** panel show them. A `.torrent` downloaded once is remembered for 30 days (by the indexer's id for the release and its size), so a release refused for its files is not downloaded again, and each run downloads a bounded number of `.torrent` files.

### Library sync

A sync creates and updates files for the torrents in the backend, including torrents added there directly, and never deletes files. **Library → Check the library** does the same and also lists the `.strm` files of torrents that are gone, removed only after you confirm. If the backend cannot be reached or reports no torrents at all, nothing is removed.

### New episodes

1. For every series the check asks TMDb how far it has aired. A series that has everything costs one TMDb call and no tracker search; an ended one is looked at again in two weeks.
2. When the latest season in the library is behind, the trackers are searched for that season (tracker rules, freeleech). A release counts as the series when it carries the series' id, or, on trackers without ids, its exact title.
3. The candidate's `.torrent` is read before anything is added: it must contain at least one missing episode.
4. Trackers usually re-release a season under the same topic with one more episode, and the old torrent stops being tracked. A torrent of the same release (same name, other counters) that contains everything the old one has **replaces** it: the episode files keep their names, so items and watched state stay. Any other release is **added next to** what is there; a shared episode becomes a second version.
5. Preference: the release the season already comes from, then the quality profile's score (preferred audio language, resolution, HDR, source, seeders).

Nothing found is retried after 6 hours, and daily once an episode has been missing for a week. At most 10 series are searched per run. Older seasons are not back-filled and a fully aired season is not re-checked; add those from the series page.

### Placeholder movies

The same task looks for a release for every movie that is only a placeholder (5 per run). The release must name the movie by id (or, with "allow releases without ids", by exact title and year), pass the tracker and freeleech rules and hold one movie file; then it takes the placeholder's place. A movie without a release is looked at again after a day, and weekly once it has waited two weeks.

### Preferred audio language

Works only while a preferred audio language is set. Movies and episodes known to lack it get a version in it as soon as a release with it appears. "Known" means: the `.nfo` stream details (the file's own `.nfo`, or `movie.nfo` of a folder with a single movie file) or Jellyfin's streams list audio tracks and none is in the language, or the plugin itself took the item from a release whose name does not name it. A file nobody probed is never assumed to lack it; watched items are skipped.

The release is added as one more version; the old one is never removed. A season is searched once for all its episodes. When an added version turns out not to have the language either, the item needs attention and is not searched again on its own (**Look again** sends it back). Each language keeps its own findings. Audio languages of a release come from its name (`2xUkr/Eng`, `[UKR_ENG]`; "Sub Ukr" is subtitles), not from an inspection of the tracks.

### Out-of-date releases

A tracker that re-uploads a release (a season grows, a better copy absorbs the topic), closes or merges it stops tracking the old torrent: a private torrent then finds no peers and stops playing once its last seeders leave. The check notices it from the tracker's answer to the built-in engine's announces ("not registered", "frozen"), the release's page listing another torrent, the release no longer showing up in the search, or no seeders for a long time. One weak sign only makes it *suspicious*.

- A replacement at least as good (resolution, HDR, source) takes the old torrent's place; items keep their watched state, and the old torrent goes only after the new one is written.
- A worse picture is added as one more version; the old one stays until its tracker confirms twice, at least 6 hours apart, that it is gone (for a series, the new version must have all its episodes).
- Nothing found: the torrent stays and is looked for again once a day. A torrent everyone has watched gets no replacement.
- Nothing is deleted without a replacement in place, and what is being played is left for a later run.

### Next-episode warm-up

While an episode plays (on any client), after two minutes the backend fetches the first 64 MB and the last 8 MB of the next episode's file, so it starts at once. At most two run at a time, each file at most once in six hours, nothing while TorrServer keeps its cache in memory.

## Trending now

Administrators using Jellyfin Web get a **Trending now** row on the home screen with today's or this week's TMDB movies, with overview, cast and the TMDB and IMDb ratings (from IMDb's daily non-commercial dataset). **Add** creates a placeholder, then looks for a release it can prove is that movie:

1. The indexers are asked for the movie's IMDb id and, where id search is missing, for its titles and year.
2. A result is a candidate only when it is freeleech, has a seeder, carries a matching IMDb or TMDB id (a conflicting id always rejects it), and names a known title of the movie followed by its year. Episodes, collections and packs are rejected.
3. The quality profile refuses what is outside its limits and orders the rest.
4. Only the candidate's `.torrent` metadata is downloaded (up to 4 MiB); its info-hash must match and it must hold exactly one identifiable movie file. Disc images, v2/hybrid torrents and magnet-only results are left for a manual choice.
5. After the upload, the backend's own file list is compared with the metadata before the stream is written.

Tracker metadata can be wrong: these checks reduce mistaken matches, they cannot certify what the video contains. When no candidate passes, the placeholder stays and **Find manually** opens the release search. An add runs in the background with a five-minute budget; closing the page does not cancel it.

<details>
<summary>Recovery and safety details of automatic adds</summary>

- A torrent whose add failed or was interrupted is excluded from the scheduled sync. Its markers and rollback journals live in `torr2jelly-discovery-pending/` under the Jellyfin data directory; do not delete them by hand.
- Interrupted placeholder writes are restored at startup and periodically, also while the backend is offline. A completed, registered stream is always kept.
- While an add runs, the torrent carries a unique temporary category. Only that lease allows the plugin to remove a rejected torrent again, and only while the category still matches and no library stream uses it.
- When ownership cannot be proven, the torrent stays and stays excluded from sync. Discovery never takes over a torrent that was already in the backend.
- Changes to the backend are made one at a time, so manual adds and automatic clean-up cannot interleave.

</details>

## Web client integration

The plugin adds its script to Jellyfin's web client page while that page is served. This works with the read-only web directory of the official Docker image, survives Jellyfin updates and works under a base URL; the file on disk is never changed. The script does no background polling: it reacts when Jellyfin shows a page, so TV browsers and phones do no work while nothing changes. Native TV apps (Android TV, Swiftfin, Roku, Kodi) browse and play the items but do not show the plugin's UI.
