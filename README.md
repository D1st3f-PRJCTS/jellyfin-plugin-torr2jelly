# Jellyfin Plugin Torr2Jelly

<p align="center">
  <img src="logo.png" alt="Torr2Jelly Plugin Logo" width="128" height="128" />
</p>

<p align="center">
  <strong>Search torrents from inside Jellyfin and stream them through TorrServer, with nothing downloaded up front.</strong>
</p>

---

Torr2Jelly is a Jellyfin plugin that turns torrents into a streamable Jellyfin library via [TorrServer](https://github.com/YouROK/TorrServer). When you add a release, the plugin hands it to TorrServer and writes small `.strm` files that point at TorrServer's stream endpoint (`/stream?link=<infohash>&index=<file>&play`), plus `.nfo` sidecars with TMDb/IMDb ids when they are known. The files go into category folders that you add to Jellyfin as libraries. Jellyfin scans them like any other media, and TorrServer fetches the torrent data on demand while you watch.

## Features

- **Indexer search** through [Prowlarr](https://prowlarr.com) (JSON API) and/or any Torznab endpoint (for example [Jackett](https://github.com/Jackett/Jackett)). Results from several indexers are merged and de-duplicated by info-hash.
- **Search by id, not only by name.** For a title that is already in the library (a movie's other versions, a series' new seasons, a trending movie) the indexers that support it are asked for its IMDb / TVDB / TMDb id, so the answer is exactly that title's releases whatever language their names are in. Indexers that only search names are asked by name at the same time; the two lists are merged and the releases that are certainly the title come first.
- **Search where you already are.** Results appear as a "Torrents" section at the bottom of Jellyfin's own search page and on the plugin's admin page. One click adds a release to TorrServer and generates the files.
- **Add by link or file.** Paste a magnet link or a `.torrent` URL on the admin page, or upload a `.torrent` file (also from a movie's or series' page). A file keeps the trackers and passkeys of private torrents, which a bare magnet link would lose.
- **Extra versions of a movie** (admins). From a movie's page, add another release as an additional version, using Jellyfin's native multi-version switching. Versions can be replaced or deleted.
- **New seasons for a series** (admins). From a series' page, add a release (for example a new season pack) and its episodes are written into that series' folder, season by season.
- **Categories.** Each category has a name, a type (movie or show) and a folder. File and folder names follow configurable templates. Season packs, multi-file torrents and releases with Ukrainian or Russian titles are handled.
- **Freeleech only.** One switch (on by default) hides every torrent that counts against your download statistics on the tracker, so searches show only freeleech releases. Trackers can also be enabled or disabled one by one.
- **Trending movies** (admins). A "Trending now" row on the home screen of Jellyfin Web shows what is popular on TMDB today or this week. **Add** puts the movie into the library and attaches a release on its own when one can be verified as that movie; otherwise it leaves a placeholder for a manual choice.
- **Placeholders.** Titles that have no stream yet can sit in the library as placeholders with their poster and metadata, for movies and for series. Add one from Jellyfin's search page, search TMDb by name on the admin page, or paste a whole list of titles. Adding a release later replaces the placeholder with the real stream.
- **"I want to watch" requests.** Users who may not search the trackers look a title up on TMDb on Jellyfin's search page and ask for it. An approved request becomes a placeholder that the verified automatic pick fills (a movie) or that the new-episode check searches for (a series). Requests can be approved automatically; each user has a quota. "My requests" on the home screen shows where each one stands.
- **Why is it not here.** The page of a placeholder, or of a series with missing episodes, says what the automatic check found: when it looked last and looks next, why there is no release yet, and who requested it. Administrators also see the candidates of the last check with the reason each was rejected, and can take one, search by hand or check again right away.
- **Overview tab** (admins): the streaming backend (TorrServer or the built-in engine, its speed and VPN), free disk space, the cache, what is waiting and the last runs of the background jobs.
- **Library sync.** The scheduled task "Torr2Jelly Library Sync" keeps the files in step with TorrServer. "Scan library" on the admin page also removes `.strm` files of torrents that no longer exist in TorrServer.
- **Optional TorrServer tuning.** Let the plugin manage TorrServer's cache settings (cache size, disk cache path, preload, read-ahead, disconnect timeout) and a VPN-forwarded peer port from the plugin. Off by default on new installs.
- **English and Ukrainian** interface.
- **Settings backup.** The plugin keeps JSON backups of its settings and restores them if its configuration file goes missing.

## How it works

```mermaid
flowchart LR
    IDX["Prowlarr / Torznab"] -->|search results| T2J["Torr2Jelly plugin<br/>(inside Jellyfin)"]
    T2J -->|add torrent| TS["TorrServer"]
    T2J -->|writes .strm + .nfo| LIB["Library folders"]
    LIB --> JF["Jellyfin"]
    JF --> CL["Clients"]
    TS -.->|stream| CL
```

1. You search; Torr2Jelly queries your indexers.
2. You add a release; the plugin adds the torrent to TorrServer and writes `.strm` and `.nfo` files into the category folder.
3. The plugin asks Jellyfin to scan the changed folder, and the item shows up like any other library item.
4. On playback the URL inside the `.strm` points at TorrServer, which streams the torrent. Depending on the client and on whether Jellyfin transcodes, that URL is opened by the client or by the Jellyfin server, so both must be able to reach it.

**Web client integration.** The plugin adds its script to Jellyfin's web client page while that page is served. This works with the read-only web directory of the official Docker image, survives Jellyfin updates and works under a Jellyfin base URL. The file on disk is never changed; a script tag that releases up to 1.2.3 wrote into a writable `index.html` is removed once at startup. The script does no background polling: it reacts when Jellyfin shows a page, so TV browsers and phones do no work while nothing changes.

## Compatibility

| Jellyfin | Status |
| --- | --- |
| 10.8 and older | not supported (plugin targets .NET 8 / ABI 10.9) |
| 10.9.x | supported (built against 10.9.11) |
| 10.10.x | supported |
| 10.11.x | supported |
| 12.0 – 12.4 | supported, tested on 12.4.0 |

One binary serves all of these versions. Every build is checked against the assemblies of each release line (see [Checks](#checks)), because Jellyfin changes method signatures between releases and such a break only shows at run time.

**Clients.** Playback of the generated items works in every Jellyfin client. The plugin's own UI (the search section, the versions dialog and the admin page) is part of the server's web client, so it is available wherever that web client is used: browsers, Jellyfin Media Player, and the mobile apps that load the server's web UI. Native TV apps (for example Android TV, Swiftfin, Roku, Kodi) can browse and play the added items but do not show the plugin UI.

## Requirements

- **TorrServer**, running and reachable from the Jellyfin server. Torr2Jelly does not install or start it. Alternatively, the plugin can run its own streaming engine instead (see [Embedded streaming engine](#embedded-streaming-engine-optional)); then no TorrServer is needed.
- **Two TorrServer addresses**, because the server that talks to TorrServer is not always the machine that plays the video:

  | Setting | Used for | Default |
  | --- | --- | --- |
  | **TorrServer address** | API calls from the Jellyfin server: adding, listing and removing torrents, health checks | `http://torrserver:8090` |
  | **Address written into the library files** (under Advanced) | Base URL written into every `.strm` file and opened at playback time. If left empty, the TorrServer URL is used. | `http://torrserver:8090` |

  An optional **TorrServer login** (a token or user:password; write-only, never shown again) authorizes the API calls: a token is sent as `Bearer` (a t2j-stream engine run on its own with a token), `user:password` as `Basic` (TorrServer accounts). A user and password written into the TorrServer URL are sent as `Basic` too.

  The defaults only work where the host name `torrserver` resolves (for example one Docker network). If players sit outside that network, set the Stream URL to an address they can reach, such as `http://192.168.1.10:8090`. Files already written get the new URL on the next sync.
- **An indexer:** Prowlarr, a Torznab endpoint, or both.
- **Category folders** that are inside (or are) Jellyfin library folders, visible to the Jellyfin process or container, and writable by it.

## Installation

1. In Jellyfin, open **Dashboard → Plugins → Repositories** and click **+**.
   - Repository name: `Torr2Jelly Repository`
   - Repository URL:
     ```text
     https://raw.githubusercontent.com/D1st3f-PRJCTS/jellyfin-plugin-torr2jelly/main/manifest.json
     ```
2. Open the **Catalog** tab, find **Torr2Jelly** and install it.
3. Restart Jellyfin.
4. Open **Dashboard → Torr2Jelly**.

To install a build from source instead, see [Building from source](#building-from-source).

## Setup

1. **TorrServer.** On **Settings → Streaming → External TorrServer**, enter the TorrServer address (the address written into the library files is under **Advanced**, see [Requirements](#requirements)), then press **Test TorrServer**.
2. **Indexers.** On **Settings → Sources**, tick **Use Prowlarr** and enter its URL and API key, and/or tick **Use Torznab** and enter the full Torznab feed URL of the indexer (for Jackett, the feed URL it shows for an indexer) and its API key. **Test Prowlarr** checks the Prowlarr connection.
3. **Categories.** On **Settings → Library → Categories and folders**, point each category at a folder. A new install starts with Movies and Shows (the defaults), plus Cartoons and Anime, using the relative folders `movies`, `shows`, `cartoons` and `anime` under the media root (`/media` by default). Absolute paths are used as they are, so entering the real paths is the least surprising option. **Auto-fill from Jellyfin** proposes one category per existing movie or TV library, using the library's first folder.
4. **Jellyfin libraries.** Under **Dashboard → Libraries**, create a Movies library and a Shows library that include those category folders (or reuse existing libraries whose folders you used above).
5. Press **Save Settings**.
6. **Search and add.** Use Jellyfin's search page or the **Search** tab of the admin page.

A fresh install shows the admin page in Ukrainian. Change this under **Settings → Interface**. The "Torrents" section on Jellyfin's search page follows the language chosen on the admin page in the same browser and otherwise the Jellyfin or browser language.

## Using it

### On Jellyfin's search page

Search for a title as usual. A "Torrents" section at the bottom lists matching releases from your indexers with their size and seeders; freeleech releases carry a **Freeleech** chip. An IMDb id typed as the query (`tt0700603`) is searched as an id. Choose the target category or library and press **Add**. The first eight results are shown, with **Show all** for the rest. Administrators who find nothing on the trackers (or press **Not on trackers? Add a placeholder**) get a list of TMDb matches with a button to add a placeholder. Once TorrServer has loaded the torrent's metadata the real files replace the temporary single file (see [Troubleshooting](#troubleshooting)).

Users who may not search the trackers (the default for everyone but administrators) see an **I want to watch** section instead: TMDb matches for the query, each marked when it is already in the library or requested, with a button to send a request. The release rows show the labels parsed from their names: audio and subtitle languages, resolution, HDR / Dolby Vision, source.

### On a movie's page (admins)

Administrators see an icon button (tooltip "Torrent versions") next to the usual buttons on movie pages. It opens a dialog with two tabs:

- **Versions** lists the movie's torrent versions and lets you delete one.
- **Add .torrent file** (next to the search field) adds a release from a file instead of the search results.
- **Find releases** searches for other releases: by the movie's IMDb id on the indexers that support id search, and by title and year on the others. Releases that are certainly this movie are listed first, then by seeders. **Add as version** adds a release next to the existing ones; **Replace current** swaps it in. Replacing and deleting ask for confirmation.

Jellyfin then offers the versions in its normal version picker. A torrent is removed from TorrServer only when no remaining `.strm` file uses it.

### On a series page (admins)

Administrators see an **Add torrents to this series** button on series pages. It opens with the releases of that series: found by its IMDb / TVDB id on the indexers that support id search, and by its name on the others (with and without the year the series began, so later seasons are not left out). Releases of the series itself come first, then by seeders. The search box is prefilled with a title the trackers can be searched for, and you can type your own query. **Add to this series** adds the release to TorrServer and writes its episodes straight into that series' existing folder, one `Season NN` folder per season, so a new season pack lands next to the seasons you already have. The series' own `tvshow.nfo` and artwork are left untouched. If TorrServer is still loading the torrent's file list, the episodes appear on the next sync.

### Why is it not here (movie and series pages)

On the page of a movie that is only a placeholder, or of a series that is a placeholder or misses aired episodes, a **Why it is not here** panel above the overview says what the automatic check found: what is missing, the reason there is no release yet, when it last looked and looks next, and who requested the title. A user without a request can send one from there. Administrators also get:

- the candidates of the last check, each with its labels, size, seeders and why it was rejected (not freeleech, no id, not the preferred audio language, another season, ...), plus how many releases were dropped for each reason;
- **Take this one** on a candidate (it asks first when the candidate was rejected), **Search by hand** (the movie's "Find releases" or the series dialog) and **Check now**, which checks this one title and follows the check until it ends;
- the [out-of-date releases](#out-of-date-releases-automatic) of the movie or series, with **Check now** and **Start over**. A movie or series that plays and has nothing else to explain shows them as **Release status**.

### Out-of-date releases (automatic)

A tracker that re-uploads a release (a season grows, a better copy absorbs the topic), closes or merges it stops tracking the old torrent: a private torrent then finds no peers and stops playing once its last seeders leave. A scheduled task (**Torr2Jelly Stale Releases**, every 6 hours) notices such torrents of the library: the tracker answers "not registered" or "frozen", the release's page lists another torrent, the release no longer shows up in the search, or it has had no seeders for a long time. One weak sign only makes it *suspicious*.

- A replacement at least as good (resolution, HDR, source) takes the old torrent's place; episodes and movies keep their watched state, and the old torrent goes only after the new one is written.
- A worse picture is added as one more version; the old version stays until its tracker confirms twice, at least 6 hours apart, that it is gone (for a series, the new version must have all its episodes).
- Nothing found: the torrent stays as it is and is looked for again once a day. A torrent everyone has watched gets no replacement.
- Nothing is deleted without a replacement in place, and what is being played is left for a later run.

**Settings → Automation → Out-of-date releases**: on/off, how often each release is looked at (hours, 6–720), searches per run (one search covers every torrent of a title) and replacements per run (0: only notice them). **Settings → Notifications** has a Telegram switch for them. The **Library** tab lists them (state, why in plain words, the tracker's answer, when, the candidates of the last search) with **Check now**, **Start over** (forgets what the check found; it looks again from scratch) and **Check all now**; the **Overview** counts those waiting for a replacement or for the tracker's confirmation.

### New episodes (automatic)

A scheduled task (**Torr2Jelly New Episodes**, every 3 hours by default) keeps the series of the library up to date:

1. For every series it asks TMDb how far the series has aired. A series that has everything costs one TMDb call and no tracker search; an ended one is looked at again in two weeks.
2. When the latest season in the library is behind, the trackers are searched for that season under the usual rules (tracker rules, freeleech). A release counts as this series when it carries the series' id, or, for trackers that file no ids, the series' exact title.
3. The candidate's `.torrent` is read before anything is added: it must contain at least one missing episode.
4. Single episodes, whole seasons and multi-season packs are all candidates. Trackers usually re-release a season under the same topic with one more episode, and the old torrent stops being tracked. So a torrent of the **same release** (same name, other counters) that contains everything the old torrent has **replaces** it: the episode files keep their names (the Jellyfin items and their watched state stay), and the old torrent leaves TorrServer. Any other release is **added next to** what is there; an episode it shares with the library becomes a second version of that episode, which Jellyfin shows as one episode with a version picker.
5. Preference: the release the season already comes from (same name, other counters), then the [quality profile](#quality-profile)'s score (preferred audio language, resolution, HDR, source, seeders). The release the season comes from is only checked for identity: the profile's limits never refuse it, so it keeps replacing the episodes in place.

Nothing found is retried after 6 hours, and daily once the episode has been missing for a week. At most 10 series are searched per run (the others wait for the next run). Series that are only placeholders are left alone unless the switch for them is on.

**Dashboard → Torr2Jelly → New episodes** has the switches, the list of series with what is missing and what was added last, a per-series "watch" checkbox, and **Check now**. `GET /Plugins/Torr2Jelly/Episodes` returns the same list; `POST /Plugins/Torr2Jelly/Episodes/Check` (optionally `?itemId=`) starts a check.

Seasons older than the latest one in the library are not back-filled, and a fully aired season is not re-checked for a re-release: add those from the series page.

### Placeholder movies (automatic)

The same task looks for a release for every movie that is only a placeholder (5 per run by default). Each one goes through exactly the "Trending now" **Add**: the release must name the movie by id (or, with "allow releases without ids", by exact title and year), pass the tracker and freeleech rules and hold one movie file; then it takes the placeholder's place. A movie without a release is looked at again after a day, and weekly once it has waited two weeks. The admin page lists every placeholder movie with the reason it is still waiting.

### Quality profile

**Settings → Automation → Quality and audio language** (`Quality*` and `PreferredAudio*` settings) holds one profile for every automatic pick (new episodes, placeholder movies, **Trending now** Add, the switch to the preferred audio language). Manual adds are never filtered by it.

- Preferred audio language (`PreferredAudioLanguage`: `uk`, `en`, `pl`, `de`, `fr`, `es`, `it`, `ja`…), *preferred* (ranked first) or *required* (other releases are refused). Not set by default: the language is then not weighed at all, which suits trackers that carry one language anyway. Settings of releases up to 1.10 move over once: "Ukrainian required" becomes Ukrainian, required; the old default leaves the language unset.
- Highest resolution (a release whose name does not say is allowed), HDR / Dolby Vision preference, refusing Dolby Vision without an HDR10 layer, size limits for a movie and for one episode.
- Limits refuse, preferences only rank. Identity is checked first and is never outweighed. Sizes are checked exactly on the files of the `.torrent`; before it is read, only "too small" (and "too large" past a 25 % margin) is decided from the release's size.
- With a language required, a release that has it only as a separate audio file (`.mka`, `.ac3`…) is refused: a `.strm` plays the video alone.

Every automatic pick keeps, per item, the releases it looked at with their score or the reason each was refused (also the releases the search dropped as not freeleech). `GET /Plugins/Torr2Jelly/Episodes` returns them with the series and placeholder movies. A `.torrent` that was downloaded once is remembered for 30 days (by the indexer's id for the release and its size): a release refused for what its files showed is not downloaded again, and each scheduled run downloads a bounded number of `.torrent` files.

### Preferred audio language (automatic)

The task **Torr2Jelly Preferred Audio Language** (every 12 hours) works only while a preferred audio language is set. It gives movies and episodes that are known to lack that language a version in it as soon as a release with it appears. "Known" means: the `.nfo` stream details (the file's own `.nfo`, or `movie.nfo` of a folder with a single movie file) or Jellyfin's streams list audio tracks and none is in the language, or the plugin itself took the item from a release whose name does not name it. A file nobody probed is never assumed to lack it. Movies everybody has watched and watched episodes are skipped.

The release in the language is added as one more version (Jellyfin groups versions); the old version is never removed, and the watched state of an item that is there stays as it is. A season is searched once for all its episodes without the language. When an added version turns out not to have it either, the item needs attention and is not searched again on its own: `POST /Plugins/Torr2Jelly/AudioUpgrade/Reset?itemId=…` sends it back. `GET /Plugins/Torr2Jelly/AudioUpgrade` lists everything with the releases looked at (the route `UkrUpgrade` of releases up to 1.10 still answers). Changing the language starts the list afresh.

A movie is recognised by the plugin's file naming: the folder `{name}` with `{name}.strm` and its versions `{name} - ….strm`. A movie whose files are named otherwise (another file template, several movies in one folder) is skipped without a message.

### Next-episode prewarm

While an episode plays (on any client, the TV apps too), after two minutes TorrServer fetches the first 64 MB and the last 8 MB of the next episode's file, so it starts at once. At most two prewarms run at a time, each file at most once in six hours, nothing while TorrServer keeps its cache in memory. `GET /Plugins/Torr2Jelly/Prewarm` shows the latest ones.

### Notifications (Telegram)

Set a bot token and a chat id (both write-only, like the indexer keys) to get messages about new episodes, filled placeholders and added movies, versions in the preferred audio language, and failures: TorrServer unreachable for five minutes (and back), little free disk space, a failed Torr2Jelly task. Each kind has its own switch; `POST /Plugins/Torr2Jelly/Notifications/Test` sends a test message.

### Watched state of what the plugin adds

Jellyfin keeps watched state by ids (series ids plus episode number, movie ids), not by the file, so an episode that was missing, a series marked watched as a whole, a placeholder or a Trakt import can make a file arrive already marked watched. When the plugin adds an episode that was not in the library, or fills a placeholder movie, it takes that carried-over mark off for every user, unless the user played the file after it was added. Nothing else in the library is touched, whatever its play count says: external players do not always count plays.

### Trending movies on the home screen (admins)

Administrators using Jellyfin Web get a **Trending now** row below the library folders, with today's or this week's TMDB movies. A poster opens the overview, cast, year, runtime, genres and the TMDB and IMDb ratings (shown separately). The row needs the TMDb API key from **Settings → Sources**. IMDb ratings come from IMDb's [daily non-commercial dataset](https://data.imdb.com/non-commercial-datasets/), which is refreshed in the background and kept compressed on disk; a rating that is missing there is shown as unavailable.

This row is an extension of Jellyfin Web; native clients do not show it. The items and streams it creates are ordinary library items.

**Add** first creates a placeholder in the library, then looks for a release it can prove is that movie:

1. The indexers are asked for the movie's IMDb id and, for indexers without id search, for its titles and year.
2. A search result is only a candidate when it is freeleech, has at least one seeder, carries an IMDb or TMDB id that matches (a conflicting id always rejects it; a result without any id is not enough), and has a known title of the movie followed by its release year in its name. Episodes, collections and packs are rejected.
3. The [quality profile](#quality-profile) refuses what is outside its limits and orders the rest by its score (with a preferred audio language set: releases whose name lists it among the audio first, `2xUkr/Eng`, `[UKR_ENG]`; "Sub Ukr" does not count). Audio languages come from the release name, not from an inspection of the tracks.
4. Only the `.torrent` metadata of a candidate is downloaded (up to 4 MiB). Its info-hash must match the search result, and it must contain exactly one identifiable movie file. Disc images, v2 / hybrid torrents, magnet-only results and links that need a redirect are left for a manual choice.
5. After the upload, TorrServer's own file list and file index are compared with the metadata before the stream is written.

Tracker metadata can be wrong: these checks reduce mistaken matches, they cannot certify what the video contains.

When no candidate passes, the placeholder stays and **Find manually** opens the release search for that movie. A tracker that fails is reported as a failed search, not as "no releases", and does not discard the results of the trackers that answered. Adding the same movie twice does not duplicate it.

An add runs as a background job with a five-minute budget. Closing or reloading the page does not cancel it, and reopening the movie resumes the status display. Job history is kept in memory for an hour and is lost when the server restarts; check the library before retrying then.

<details>
<summary>Recovery and safety details</summary>

- A torrent whose add failed or was interrupted is excluded from the scheduled sync. The markers and rollback journals for this live in `torr2jelly-discovery-pending/` under the Jellyfin data directory. Do not delete them by hand.
- Interrupted placeholder writes are restored at startup and periodically, also while TorrServer is offline. A newer stream in the folder supersedes an old rollback journal, and a completed, registered stream is always kept.
- While an add is running, the torrent carries a unique temporary category in TorrServer. Only that lease allows the plugin to remove a rejected torrent again, and only while the category still matches and no library stream uses the torrent. The category is set and read back after the upload.
- When ownership cannot be proven, the torrent stays in TorrServer and stays excluded from sync. A "rejected" marker is written only after the torrent is confirmed gone; it suppresses a stale sync for 15 minutes and never gives the right to remove anything.
- Discovery never takes over a torrent that was already in TorrServer.
- Adding a release manually clears the suppression for it at once, including adds without a category or without library sync.
- A stream that was written but whose final category could not be saved is not reported as a failure; recovery finishes the category later.
- Changes to TorrServer are made one at a time, so manual adds and automatic cleanup cannot interleave. A slow magnet add can therefore delay another add, category change or removal by up to its 60-second timeout. A cleanup that times out leaves its marker for the next recovery run.
- The scheduled and the explicit sync fetch a fresh torrent list while holding the engine lock, and the automatic category backfill skips suppressed torrents.

</details>

### Admin page (Dashboard → Torr2Jelly)

| Tab | What it does |
| --- | --- |
| **Overview** | The streaming backend (TorrServer or the built-in engine: working or not, torrents, download and upload speed, VPN and peer port), free space of each disk the plugin uses, the cache, what is waiting (series, placeholder movies, versions in the preferred audio language, out-of-date releases, requests), the next-episode warm-up and the last runs of the sync, new-episode and placeholder jobs (with what they did or why they failed). Opening it changes nothing. |
| **Add** | Three ways to add. **Search the trackers**: search your indexers, filter by category, sort by freeleech, seeders or size, and add a result to a chosen category. **Link or .torrent**: a magnet link or `.torrent` URL, or a chosen (or dropped) `.torrent` file, with an optional title, a category and "put it into the library right away"; uploading a file is for administrators only, files are limited to 4 MB. **Titles without a release**: search TMDb by title and add a movie or series as a placeholder, or paste a list of titles (one per line, optionally with a year); ambiguous lines offer up to three candidates. Needs a TMDb API key. |
| **Library** | The torrents (change a torrent's category, its files are moved; delete it together with its `.strm` files), what waits for a release (series, placeholder movies and versions in the preferred audio language, each with the candidates of its last check; **Check now** runs the checks at once), [out-of-date releases](#out-of-date-releases-automatic) (with **Check now** and **Start over**), series in several folders (merge after a dry run) and **Clean-up**: **Check the library** brings the library in line with the torrent list and lists files of torrents that are gone, deleted only after you confirm. |
| **Requests** | The users' requests: approve, reject (with a note the user sees), start a failed one again, or remove one. Removing or rejecting a request never touches the library. |
| **Settings** | Collapsible groups, rare options under **Advanced**: **Sources** (indexers, freeleech, TMDb key, trackers), **Automation** (new episodes and placeholders, quality and audio language, out-of-date releases, requests, other users), **Library** (categories and folders, file and folder names, playback), **Streaming** (built-in engine or external TorrServer), **Notifications** (Telegram) and **Interface** (language). One **Save** button saves all of it. |

### Library sync

- **Scheduled task.** "Torr2Jelly Library Sync" appears under **Dashboard → Scheduled Tasks** in the Library group. Its default trigger is every 15 minutes; change the schedule there. A run creates and updates files for the torrents in TorrServer, including torrents that were added to TorrServer directly rather than through the plugin. It never deletes files.
- **Check the library** (Library tab, Clean-up) does the same sync, additionally removes the `.strm` files of torrents that no longer exist in TorrServer, and asks Jellyfin to scan. If TorrServer cannot be reached, or reports no torrents at all, nothing is removed.
- `AutoSyncTorrents` (on by default) and `AutoSyncIntervalMinutes` (default 15, minimum 5) exist in the plugin configuration but have no field on the settings page. The interval only sets the task's default trigger.

### Folder layout and naming

```text
<movie category folder>/
  Title (Year)/
    Title (Year).strm
    movie.nfo
<show category folder>/
  Show (Year)/
    tvshow.nfo
    Season 01/
      Show - S01E01.strm
```

The names come from the templates under **Settings → Library → File and folder names** (available tokens: `{Title}`, `{Year}`, `{Season:00}`, `{EpisodeTag}`). Defaults:

| Template | Default |
| --- | --- |
| Movie folder | `{Title} ({Year})` |
| Movie file | `{Title} ({Year}).strm` |
| Series folder | `{Title} ({Year})` |
| Season folder | `Season {Season:00}` |
| Episode file | `{Title} - {EpisodeTag}.strm` |

The two "Rename ... using templates" switches turn renaming off for movies or series, which keeps the original torrent names.

### Freeleech and trackers

Freeleech here means the download does not count against your statistics on the tracker: the indexer reports a download factor of 0 (or flags the release as freeleech). Half-price and similar discounts do not count.

- **Show only freeleech torrents** (**Settings → Sources**, on by default) hides every other release from every search, for every user.
- Turn it off to see all releases; the free ones are marked with a **Freeleech** chip.
- On **Settings → Sources → Trackers**, every tracker known to Prowlarr gets a card where it can be disabled.

### Placeholders

A placeholder is a library entry without a stream: Jellyfin shows the poster and metadata, and playing it simply fails until a stream exists. Use it for titles you want to keep in the library but cannot stream yet.

- **TMDb key.** Paste a free TMDb API key (a v3 key or a v4 read-access token; get one at themoviedb.org under Settings → API) into **Settings → Sources → TMDb** and press **Test**. The key is used only to look titles up by name.
- **From Jellyfin's search page** (administrators): see [On Jellyfin's search page](#on-jellyfins-search-page).
- **Add → Titles without a release:** search by name, or paste a list such as `Dune (2021)` one per line.
- Movies go to the default movie category and series to the default show category (or the category you pick). A placeholder is never created over something that already has a stream.
- **Replacing it:** on a movie's page, add a release from **Torrent versions → Find releases**; on a series' page, use **Add torrents to this series**. The placeholder is removed automatically once a real stream exists.

### TorrServer cache settings (optional)

With **Let the plugin manage TorrServer's settings** ticked (**Settings → Streaming → External TorrServer**), the plugin applies the cache size, disk cache on/off and path, preload, read-ahead and disconnect timeout from the settings page to TorrServer when you save and about once a minute afterwards. Leave it off if you manage TorrServer yourself. It also switches TorrServer's `RemoveCacheOnDrop` option off.

Keep the disk cache path outside Jellyfin's own cache directory. Jellyfin's "Clean Cache Directory" task treats everything in there as its own: every day it tries to delete the old files, which either removes pieces of TorrServer's cache behind its back or, when Jellyfin lacks the permission, writes an error with a stack trace into the Jellyfin log for each file.

The plugin can additionally push a VPN-forwarded peer port. Set `ForwardedPortFilePath` to the file that holds the port; several candidate files can be given, separated by `;`, and the first one that exists and holds a valid port is used. This setting has no field on the settings page: set it through the plugin's settings API (`POST /Plugins/Torr2Jelly/Settings`, administrators only) or in the plugin's configuration file. It only takes effect while cache settings are pushed.

### Embedded streaming engine (optional)

Instead of an external TorrServer, the plugin can run its own streaming engine, **t2j-stream** (Go, anacrolix/torrent): it answers the same requests the plugin makes, numbers the files of a torrent the same way, keeps private torrents off DHT and PEX, sends the tracker events, keeps one disk budget for all torrents and seeds after viewing by ratio or time. The external TorrServer stays the default; nothing changes until you switch.

It lives under **Settings → Streaming**, as one choice: **Built-in (recommended)** or **External TorrServer**. Each shows only its own fields; an existing setup stays on External TorrServer until you switch.

- **The engine.** The plugin downloads the engine binary of its own release from GitHub (Linux x64/arm64, including the official Docker image, Windows x64, macOS x64/arm64), checks it against the SHA-256 compiled into the plugin, keeps it under `{Jellyfin data}/torr2jelly/engine/bin/`, and runs it as a child process on `127.0.0.1` only. It restarts the engine if it fails, shows its state (version, streams, torrents, cache use, VPN tunnel and forwarded port) and copies the engine's log into Jellyfin's log. By default the engine stops with Jellyfin. With **Keep the engine running across Jellyfin restarts** it survives a restart Jellyfin does itself (Dashboard → Restart, or after installing a plugin) and is picked up again; a restart of the Docker container or of the system service (systemd stops the whole service) stops it as well. A development build of the plugin carries no binaries: set **Engine program** (under Advanced) to a `t2j-stream` you built.
- **Folders and limits:** cache folder (never inside Jellyfin's cache folder, which Jellyfin empties of files older than 30 days), disk budget for all torrents together, free space to keep, upload and download limits, seeding ratio and hours. A data folder of your own outside the engine folder holds the engine database with the trackers' passkeys: on Windows restrict it yourself to Jellyfin's account, SYSTEM and Administrators (the engine status warns while other accounts can open it); on Linux and macOS the engine creates its database owner-only.
- **Network:** DHT is off; **DHT for public torrents** switches it on for public torrents only (private torrents never use it). **Private tracker hosts** (empty by default) limits the announces of private torrents to trackers on these domains, each covering its subdomains (`example.org` covers `bt.example.org`); **Fill in from the engine's private torrents** proposes the domains of the trackers found in their metadata, to check and save.
- **VPN:** paste a WireGuard configuration (stored in the engine folder, which only Jellyfin's account can open: mode 0700 on Linux and macOS, on Windows an ACL for that account, SYSTEM and Administrators only; never shown again or returned by the API) and tick **Send all torrent traffic through WireGuard**. Without it the page warns that trackers and peers see the server's address. Peers and trackers then only see the VPN address; when the tunnel is down there is no torrent traffic at all. **Open a port through the VPN** (NAT-PMP) asks the VPN (for example ProtonVPN) for a forwarded port. The tunnel runs inside the engine; neither root nor a TUN device is needed.
- **Move the list from TorrServer:** shown while a TorrServer address is set and TorrServer answers, as one-off help for the move. It shows at once how many torrents are missing in the engine. TorrServer's API does not hand out the `.torrent` metadata, so **Move the list** reads a *copy* of TorrServer's `config.db` (the live file is locked while TorrServer runs): give its path on the Jellyfin server, or upload the copy instead. Torrents keep their hash, title, category and data, so the library's `.strm` files stay valid. **TorrServer's cache is not moved**: the engine downloads again what is watched. (`POST /Plugins/Torr2Jelly/Engine/Import/Cache` still exists for those who want it; the page does not offer it.)
- **Switching** (choosing the other card) is an explicit action: a box says what changes (library files rewritten, torrents missing in the target) before anything happens. The built-in engine has to run first, so for the move the box offers **Start the engine** (it then runs next to TorrServer until you switch; cancelled or failed, it is turned off again), and without a VPN it asks you to confirm that trackers see the server's address. While TorrServer is in use and the built-in engine still runs next to it, the Overview and the TorrServer panel say so, with **Turn it off**. The built-in mode needs **Play through the Jellyfin server** (**Settings → Library → Playback**, on by default): the `.strm` files then point at `127.0.0.1`, which only the server can reach. The switch refuses while that is off or the target does not answer and asks again when the target lacks torrents of the library. It then changes the backend and the library rewrites the address in its `.strm` files (`http://torrserver:8090/stream?...` becomes `http://127.0.0.1:8091/stream?...`; the hash and file index stay), versions and placeholders included, atomically per file and under the library's lock, and again later until nothing is left; nothing is deleted. Jellyfin is told which folders changed, and it reads a `.strm` again whenever it is played. Jellyfin reads `.strm` files on the server, where `127.0.0.1` is the engine.

## Permissions and safety

All plugin API endpoints require a Jellyfin login. The one exception is the static client script (`/Plugins/Torr2Jelly/search.js`), which the web client has to load before anyone signs in.

| Action | Signed-in user | Administrator |
| --- | --- | --- |
| Search the indexers | only when "Non-admins can search releases" is on (off by default) | yes |
| Add a release (magnet link, `.torrent` URL or info-hash) | only when "Non-admins can add releases" is on (off by default) | yes |
| Look titles up on TMDb and send "I want to watch" requests; see and withdraw their own requests | yes (within the quota, while requests are on) | yes (no quota, approved at once) |
| See why an item has no stream | yes, without the release candidates | yes, with candidates and actions |
| Approve or reject requests, see everybody's requests, the Overview tab | no | yes |
| See server folder paths | no | yes |
| Settings, torrent list, category changes, deleting torrents, Check the library, TorrServer status | no | yes |
| Torrent versions on a movie's page, adding torrents to a series, placeholders, TMDb search, the Trending now row | no | yes |

With the two non-admin switches off, other users cannot reach your trackers at all; they ask for titles through requests instead.

The requests search and the "Why it is not here" panel follow what Jellyfin lets each user see (library access, parental ratings, blocked tags): a regular user is never told that a title is in a library hidden from them, and the panel of an item they cannot open does not exist for them. A request for such a title is an ordinary request of that user (it uses their quota) that waits for an administrator. One thing can still give it away: with automatic approval on, such a request waits for an administrator while others are approved at once, so a user can guess that the title is on the server. When requests are off, the requests search is refused too.

Other safeguards:

- **Indexer API keys** are stripped from the search results and links sent to the browser and re-added on the server when a release is added. Only the administrators' settings page loads the saved keys, because it edits them.
- **Files are deleted conservatively.** The plugin deletes only `.strm` files that it can prove belong to a torrent (the info-hash is parsed from the file's URL) and only inside the category folders. Actions aimed at one specific torrent or movie version may also reach Jellyfin library folders.
- **No purge without a torrent list.** If TorrServer is unreachable, or returns no torrents, nothing is removed. Files written in the last two minutes are not treated as orphans.
- **Unsafe category roots are refused.** A category folder is ignored (with a warning in the Jellyfin log) if it is a filesystem root, contains Jellyfin's own data, configuration, cache, log or plugin folders, or is a relative folder with `..` segments.

## Troubleshooting

**The "Torrents" section does not appear on the search page.**
Hard-refresh the browser. The web client has to reload its page once after the plugin is installed or updated. Also check that an indexer is enabled and passes its test, and look for `Torr2Jelly` lines in the Jellyfin log.

**The settings page shows HTTP 401.**
Update to 1.0.19.1 or newer. Newer Jellyfin servers disable legacy authorization headers, which older versions of the page still used.

**An item appears but does not play.**
The Stream URL must be reachable from the device that plays (or from the Jellyfin server, if it transcodes), and TorrServer must be running. A quick test is to open the URL stored in the `.strm` file from that device.

**A newly added torrent shows a single temporary file.**
TorrServer is still loading the torrent's metadata. The real files appear on the next sync: wait for the scheduled task or press **Check the library** (Library tab).

**No files are created when Jellyfin runs in Docker.**
The category folder is probably not mounted into the container, or the Jellyfin container cannot write to it. Also check the log for a category being ignored as an unsafe root.

**Files disappeared after "Check the library".**
Check the library removes the `.strm` files of torrents that are no longer in TorrServer. If you removed torrents from TorrServer directly, their files go too.

## Building from source

You need the .NET 8 SDK.

```bash
git clone https://github.com/D1st3f-PRJCTS/jellyfin-plugin-torr2jelly.git
cd jellyfin-plugin-torr2jelly
dotnet build -c Release
```

The plugin is `bin/Release/net8.0/Jellyfin.Plugin.Torr2Jelly.dll`. To install it by hand, copy it into `<jellyfin config>/plugins/Torr2Jelly_<version>/` (use the version from the `.csproj`) and restart Jellyfin.

### Checks

Both run in the GitHub Actions workflow on every push and need nothing but the .NET 8 SDK:

```bash
# Behaviour: search, release verification, intake, rollback and recovery, against fake HTTP responses and
# temporary library folders. No live Jellyfin, TorrServer or tracker is touched.
dotnet run --project Tests/DiscoveryTests.csproj -c Release

# Compatibility: every Jellyfin type and member the built plugin uses must exist, with the same signature, in the
# listed Jellyfin versions ("latest" is the newest stable release on NuGet).
dotnet run --project tools/AbiCheck -c Release -- bin/Release/net8.0/Jellyfin.Plugin.Torr2Jelly.dll 10.9.11 10.10.7 10.11.11 12.0.0 latest
```

**Releases.** Pushing a `v*` tag runs the GitHub Actions workflow, which builds the plugin and attaches `Torr2Jelly_<version>.zip` to a GitHub release. The same workflow also builds on pushes to `main` and on pull requests, without publishing. `manifest.json` lists every version with its download URL and the MD5 checksum of that zip.

## License

Distributed under the **MIT License**.
