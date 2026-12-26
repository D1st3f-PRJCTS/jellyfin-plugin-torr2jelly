# Configuration

Everything is set on **Dashboard → Torr2Jelly → Settings**. The settings are grouped; rare options sit under **Advanced** inside their group, and one **Save** button saves all of them. The configuration key of each field is given in brackets, for the settings API (`POST /Plugins/Torr2Jelly/Settings`, administrators only) and the plugin's configuration file.

Secrets (indexer keys, the TMDb key, the TorrServer login, the Telegram token and chat id, the WireGuard configuration) are write-only: once saved they are never shown or returned again; a box under the field removes the stored one.

- [Sources](#sources)
- [Automation](#automation)
- [Library](#library)
- [Streaming](#streaming)
- [Notifications](#notifications)
- [Interface](#interface)
- [Settings without a field](#settings-without-a-field)
- [Folder layout and naming](#folder-layout-and-naming)
- [Freeleech and trackers](#freeleech-and-trackers)
- [Placeholders](#placeholders)
- [Permissions and safety](#permissions-and-safety)
- [Troubleshooting](#troubleshooting)

## Sources

| Field | Default | |
| --- | --- | --- |
| Use Prowlarr, URL, API key (`EnableProwlarr`, `ProwlarrUrl`, `ProwlarrApiKey`) | on, empty | Prowlarr's base address and its API key (Prowlarr → Settings → General). **Test Prowlarr** checks the connection and lists its indexers. |
| Use Torznab, URL, API key (`EnableTorznab`, `TorznabUrl`, `TorznabApiKey`) | off | The full Torznab feed URL of one indexer (for Jackett, the feed URL it shows for an indexer) and its key. Results of all sources are merged and de-duplicated by info-hash. |
| Show only freeleech torrents (`FreeleechOnly`) | on | See [Freeleech and trackers](#freeleech-and-trackers). |
| TMDb API key (`TmdbApiKey`) | empty | A free v3 key or v4 read-access token from themoviedb.org (Settings → API). Needed for title lookups, placeholders, requests, the Trending now row and the automatic checks. **Test** checks it. |
| Trackers (`DisabledTrackers`, `TrackerRules`) | all on | One card per tracker known to Prowlarr; a tracker can be disabled. |

## Automation

### New episodes and placeholders

| Field | Default | |
| --- | --- | --- |
| Add new episodes automatically (`AutoEpisodesEnabled`) | on | The scheduled check of the series (see [how it works](how-it-works.md#new-episodes)). |
| Check every … minutes (`AutoEpisodesIntervalMinutes`) | 180 | The task's interval. |
| Take another release when the season's own one was not updated (`AutoEpisodesAllowOtherRelease`) | on | Otherwise only the release the season already comes from is taken. |
| Also find releases for series that are only placeholders (`AutoEpisodesFillPlaceholders`) | off | Series placeholders are otherwise searched only when someone requested them. |
| Find releases for movies that are only placeholders (`AutoMoviesFillPlaceholders`) | on | |
| "Trending now": allow releases without ids when title and year match exactly (`AutoPickAllowTitleMatch`) | off | For trackers that file no IMDb/TMDb ids. |

The per-series "watch" boxes in **Library → Waiting for a release** are stored in `AutoEpisodesDisabledSeries`. Without a field: `AutoEpisodesMaxSeriesPerRun` (10), `AutoMoviesMaxPerRun` (5).

### Quality and audio language

One profile for every automatic pick (new episodes, placeholder movies, requests, Trending now **Add**, versions in the preferred language). Manual adds are never filtered by it.

| Field | Default | |
| --- | --- | --- |
| Preferred audio language (`PreferredAudioLanguage`) | not set | ISO 639-1: `uk`, `en`, `pl`, `de`, `fr`, `es`, `it`, `ja` are offered (the server also accepts `ko`, `zh`, `cs`, `pt`, `tr` and `ru`). Not set: the language is not weighed at all. |
| Language is (`PreferredAudioMode`) | preferred | *preferred*: releases in it come first; *required*: others are refused, and so is a release that has the language only as a separate audio file (a `.strm` plays the video alone). Shown only with a language. |
| Maximum resolution (`QualityMaxResolution`) | no limit | A release whose name does not say is allowed. |
| HDR / Dolby Vision (`QualityHdrPreference`) | does not matter | prefer, avoid. |
| Skip Dolby Vision without an HDR10 layer (`QualityRejectDolbyVisionWithoutHdr`) | off | For TVs and projectors without DV. |
| Movie at least / at most, episode at most, MB (`QualityMinMovieSizeMb`, `QualityMaxMovieSizeMb`, `QualityMaxEpisodeSizeMb`) | 0 = no limit | Checked exactly on the files of the `.torrent`. |
| Add a version in the preferred language once one appears (`AudioUpgradeEnabled`) | on | Works only with a language set; see [how it works](how-it-works.md#preferred-audio-language). Without a field: `AudioUpgradeMaxPerRun` (5). |

Limits refuse, preferences only rank; identity is checked first and is never outweighed. Settings of releases up to 1.10 moved over once: "Ukrainian required" became Ukrainian, required; the old default left the language unset.

### Out-of-date releases

| Field | Default | |
| --- | --- | --- |
| Notice releases the tracker replaced or closed, and replace them (`StaleCheckEnabled`) | on | See [how it works](how-it-works.md#out-of-date-releases). |
| Look at each release every … hours (`StaleCheckIntervalHours`) | 24 | 6 – 720. |
| Searches per run (`StaleSearchesPerRun`) | 10 | One search covers every torrent of a title. |
| Replacements per run (`StaleReplacementsPerRun`) | 3 | 0: the check only notices them. |

### Requests

| Field | Default | |
| --- | --- | --- |
| Users can ask for titles (`RequestsEnabled`) | on | Users who may not search the trackers look titles up on TMDb on Jellyfin's search page and send a request. |
| Approve requests automatically (`RequestsAutoApprove`) | off | Otherwise a request waits on the Requests tab. An administrator's own requests are always approved. |
| Requests per user, within days (`RequestsPerUserLimit`, `RequestsPerUserDays`) | 5 in 7 | 0 = no limit; administrators have no limit. |

An approved movie becomes a placeholder that the verified automatic pick fills; an approved series becomes a placeholder that the new-episode check searches for. A request never removes anything from the library.

### Other users

| Field | Default | |
| --- | --- | --- |
| Non-admins can search releases (`AllowNonAdminSearch`) | off | Every search asks your private trackers. |
| Non-admins can add releases (`AllowNonAdminAdd`) | off | Every add fills the shared library. |

Other users never see the release links themselves (indexer keys are stripped). With both off they ask for titles through requests.

## Library

### Categories and folders

| Field | Default | |
| --- | --- | --- |
| Main media folder (`MediaRootPath`) | `/media` | Used for categories whose folder is not a full path. |
| Categories (`Categories`) | Movies, Shows, Cartoons, Anime | Each has a type (movies or series), a name and a folder; one per type is the default. A fresh install uses the relative folders `movies`, `shows`, `cartoons`, `anime`. **Auto-fill from Jellyfin** proposes one category per movie or TV library, using its first folder. |

A category folder must be inside (or be) a Jellyfin library folder, visible to and writable by the Jellyfin process. A folder is ignored, with a warning in the log, if it is a filesystem root, contains Jellyfin's own data, configuration, cache, log or plugin folders, or is a relative path with `..`.

### File and folder names

See [Folder layout and naming](#folder-layout-and-naming).

### Playback

| Field | Default | |
| --- | --- | --- |
| Play through the Jellyfin server (`RouteStreamsThroughJellyfin`) | on | Players (Android TV and others) play the file through the Jellyfin server at once instead of first trying the streaming address. Required for the built-in engine. See [how it works](how-it-works.md#playback). |
| Read duration and tracks of new releases (`ProbeStreamsOnAdd`) | on | Jellyfin reads up to 3 files of a just-added torrent, so duration, audio and subtitle tracks show before the first playback. |
| Nightly task: torrents to open / files to read per run (`ProbeBackfillMaxTorrents`, `ProbeBackfillMaxFiles`) | 5 / 40 | The task *Torr2Jelly Stream Details Backfill* (04:00) fills in the rest. Reading a closed torrent opens it (peers, trackers); 0 torrents: only torrents that are open anyway. |
| Write stream details into NFO files (`WriteStreamDetailsNfo`) | off | For Kodi and other programs; Jellyfin reads them from its own probe. |
| Warm up the next episode while one is playing (`PrewarmNextEpisodeEnabled`, `PrewarmMegabytes`) | on, 64 MB | See [how it works](how-it-works.md#next-episode-warm-up). |

## Streaming

One choice: **Built-in (recommended)** or **External TorrServer** (`Engine.Mode`: `Embedded` / `External`; a fresh install starts on the built-in engine, which it downloads, checks and starts by itself, without a VPN until one is stored; an updated installation keeps the backend it had, so one that used TorrServer stays on External). The other variant's fields are hidden. Switching is an explicit action, described in [how it works](how-it-works.md#switching-the-backend).

### Built-in engine

| Field | Default | |
| --- | --- | --- |
| Disk space for the cache (`Engine.CacheBudgetGb`) | 300 GB | One budget for all torrents together. |
| Upload limit (`Engine.UploadLimitKbps`) | 5120 KiB/s | 0 = unlimited. |
| Seed after viewing up to ratio / for at most hours (`Engine.SeedRatio`, `Engine.SeedHours`) | 1.0 / 72 | Ratio 0 = no seeding. |
| VPN: WireGuard configuration, Send all torrent traffic through WireGuard (`Engine.VpnEnabled`) | none, off | The configuration is stored in the engine folder, which only Jellyfin's account can open, and never shown again. The tunnel runs inside the engine (no root, no TUN device). When it is down there is no torrent traffic at all. |
| Open a port through the VPN (`Engine.NatPmp`) | on | NAT-PMP port forwarding at the VPN (for example ProtonVPN). |
| Private tracker hosts (`Engine.PrivateTrackerHosts`) | empty | When set, a private torrent announces only to trackers on these domains (a domain covers its subdomains: `example.org` covers `bt.example.org`). **Fill in from the engine's private torrents** proposes them. |
| Move the list from TorrServer | | Shown while a TorrServer address is set and answers. Reads a *copy* of TorrServer's `config.db` (path on the server, or upload); torrents keep their hash, title, category and data. The cache is not moved. |

Under **Advanced**:

| Field | Default | |
| --- | --- | --- |
| Cache folder (`Engine.CacheDirectory`) | `{Jellyfin data}/torr2jelly/engine/cache` | Never inside Jellyfin's cache folder (Jellyfin deletes files older than 30 days there). |
| Keep free on the cache disk (`Engine.MinFreeGb`) | 20 GB | |
| Download limit (`Engine.DownloadLimitKbps`) | 0 = unlimited | |
| Seeding limit while a stream plays (`Engine.SeedLimitWhileStreamingKbps`) | 1024 KiB/s | 0 = none. |
| Run the built-in engine next to TorrServer (`Engine.Enabled`) | off (on for a fresh install, which uses the built-in engine) | Shown while TorrServer is in use; needed to move the list. |
| Peer port (`Engine.PeerPort`) | 0 = automatic | With NAT-PMP the VPN assigns it. |
| Port-forwarding gateway (`Engine.NatPmpGateway`) | the VPN's DNS server | |
| DHT for public torrents (`Engine.Dht`) | off | Private torrents never use DHT. |
| Keep the engine running across Jellyfin restarts (`Engine.KeepRunningAcrossRestarts`) | off | Survives a restart Jellyfin does itself (Dashboard → Restart, after a plugin update); a restart of the container or system service stops it as well. |
| Engine port on this server (`Engine.ApiPort`) | 8091 | The engine listens on `127.0.0.1` only. |
| Data folder (`Engine.DataDirectory`) | `{Jellyfin data}/torr2jelly/engine/data` | Holds the engine database with the trackers' passkeys. On Windows restrict a folder of your own to Jellyfin's account, SYSTEM and Administrators (the status warns otherwise); on Linux and macOS the database is created owner-only. |
| Engine program (`Engine.BinaryPath`) | empty | For development builds, which carry no binaries. Empty: the engine of this release, downloaded from GitHub and checked against the SHA-256 built into the plugin. |

### External TorrServer

| Field | Default | |
| --- | --- | --- |
| TorrServer address (`ExternalTorrServerUrl`) | `http://torrserver:8090` | Used by the Jellyfin server for the API (add, list, remove, health). |
| TorrServer login (`ExternalTorrServerToken`) | empty | `user:password` (sent as Basic, TorrServer accounts) or a token (sent as Bearer). A user and password written into the address are sent as Basic too. |
| Let the plugin manage TorrServer's settings (`ManageTorrServerSettings`) | off (on for installations older than this switch) | Applies the values below when you save and about once a minute afterwards, and switches TorrServer's `RemoveCacheOnDrop` off. |
| Turn off DHT / peer exchange (`DisableDht`, `DisablePex`) | on | TorrServer can switch them off only for all torrents. |
| Upload limit (`UploadRateLimitKbps`) | 5120 KiB/s | TorrServer seeds only when this is above 0. |
| Keep the cache on disk, folder, size (`UseDiskCache`, `DiskCachePath`, `CacheSizeMb`) | on, empty, 100 GB | TorrServer applies the size to every torrent separately. Keep the folder outside Jellyfin's cache directory. |
| Preload, read ahead, keep a torrent open after playback (`PreloadCachePercent`, `ReaderReadAHeadPercent`, `TorrentDisconnectTimeout`) | 3 %, 95 %, 86400 s | Under **Advanced**. Changing them makes TorrServer restart its torrents; they are only applied when they differ. |
| Address written into the library files (`TorrServerStreamUrl`) | `http://torrserver:8090` | Under **Advanced**: only when players reach TorrServer under another address than Jellyfin does. Empty: the address above. |

The default host name `torrserver` resolves only where it is defined (for example one Docker network). If players sit outside it and playback does not go through the Jellyfin server, use an address they can reach, such as `http://192.168.1.10:8090`; files already written get it on the next sync.

## Notifications

| Field | Default | |
| --- | --- | --- |
| Send notifications, bot token, chat id (`TelegramEnabled`, `TelegramBotToken`, `TelegramChatId`) | on, empty | Active once a token and a chat id are set. **Send a test message** checks them. |
| New episodes, placeholder filled, version in the preferred language added, out-of-date releases, requests, failures (`NotifyNewEpisodes`, `NotifyPlaceholderFilled`, `NotifyAudioUpgrade`, `NotifyStaleReleases`, `NotifyRequests`, `NotifyFailures`) | on | Failures: streaming unreachable for five minutes (and back), a failed Torr2Jelly task. |
| Warn when free space is below (`NotifyLowDiskSpaceGb`) | 20 GB | 0 = never. |

## Interface

| Field | Default | |
| --- | --- | --- |
| Language (`DefaultLanguage`) | `uk` | Ukrainian or English, for the admin page and the plugin's parts of Jellyfin's web client (which otherwise follow the Jellyfin or browser language). |

## Settings without a field

| Key | Default | |
| --- | --- | --- |
| `AutoSyncTorrents`, `AutoSyncIntervalMinutes` | on, 15 (minimum 5) | The library sync task and its default trigger. |
| `ForwardedPortFilePath` | empty | External TorrServer only, with managed settings: a file holding a VPN-forwarded peer port (several candidates separated by `;`, the first valid one is used), pushed to TorrServer. |
| `AutoEpisodesMaxSeriesPerRun`, `AutoMoviesMaxPerRun`, `AudioUpgradeMaxPerRun` | 10, 5, 5 | How much each automatic run searches. |
| `PrewarmAfterSeconds` | 120 | How long an episode plays before the next one is warmed up. |

## Folder layout and naming

```text
<movie category folder>/
  Sample Movie (2020)/
    Sample Movie (2020).strm
    movie.nfo
<show category folder>/
  Sample Show (2021)/
    tvshow.nfo
    Season 01/
      Sample Show - S01E01.strm
```

**Settings → Library → File and folder names** (tokens: `{Title}`, `{Year}`, `{Season:00}`, `{EpisodeTag}`):

| Template | Default |
| --- | --- |
| Movie folder (`MovieFolderTemplate`) | `{Title} ({Year})` |
| Movie file (`MovieFileTemplate`) | `{Title} ({Year}).strm` |
| Series folder (`ShowFolderTemplate`) | `{Title} ({Year})` |
| Season folder (`ShowSeasonFolderTemplate`) | `Season {Season:00}` |
| Episode file (`ShowEpisodeFileTemplate`) | `{Title} - {EpisodeTag}.strm` |

**Name movies / series by the templates** (`EnableMovieRenaming`, `EnableShowRenaming`, on) turn renaming off, which keeps the torrent's own names. A torrent already in the library keeps its folder and file names whatever later templates would compute (see the [library manifest](how-it-works.md#library-manifest)). Extra versions of a movie are named `{name} - ….strm` next to the first.

## Freeleech and trackers

Freeleech means the download does not count against your statistics on the tracker: the indexer reports a download factor of 0 (or flags the release as freeleech). Half-price and similar discounts do not count.

- **Show only freeleech torrents** (on by default) hides every other release from every search, for every user. Turn it off to see all releases; the free ones carry a **Freeleech** chip.
- Every tracker known to Prowlarr gets a card under **Settings → Sources → Trackers** where it can be disabled.

## Placeholders

A placeholder is a library entry without a stream: Jellyfin shows the poster and metadata, and playing it fails until a stream exists.

- Add one from Jellyfin's search page (administrators, **Not on trackers? Add a placeholder**), under **Add → Titles without a release** (search TMDb, or paste a list such as `Sample Movie (2020)`, one per line; ambiguous lines offer up to three candidates), or through a request.
- Movies go to the default movie category and series to the default show category (or the category you pick). A placeholder is never created over something that already has a stream.
- It is replaced when a release is added: by the automatic pick, from a movie's **Torrent versions → Find releases**, or a series' **Add torrents to this series**.
- The page of a placeholder explains why it is still empty (**Why it is not here**), and the item carries a *Torr2Jelly: waiting* tag until it is filled.

## Permissions and safety

All plugin API endpoints require a Jellyfin login, except the static client script (`/Plugins/Torr2Jelly/search.js`), which the web client loads before anyone signs in.

| Action | Signed-in user | Administrator |
| --- | --- | --- |
| Search the indexers | only with "Non-admins can search releases" | yes |
| Add a release | only with "Non-admins can add releases" | yes |
| Look titles up on TMDb and send "I want to watch" requests; see and withdraw their own requests | yes (within the quota, while requests are on) | yes (no quota, approved at once) |
| See why an item has no stream | yes, without the release candidates | yes, with candidates and actions |
| Approve or reject requests, everybody's requests, the admin page, settings, the torrent list, server folder paths | no | yes |
| Torrent versions on a movie's page, adding torrents to a series, placeholders, the Trending now row | no | yes |

The requests search and the "Why it is not here" panel follow what Jellyfin lets each user see (library access, parental ratings, blocked tags): a regular user is never told that a title is in a library hidden from them. A request for such a title is an ordinary request of that user that waits for an administrator. With automatic approval on, such a request waits while others are approved at once, so a user can guess that the title is on the server. When requests are off, the requests search is refused too.

Other safeguards:

- **Indexer API keys** are stripped from the results and links sent to the browser and added back on the server.
- **Files are deleted conservatively.** Only `.strm` files that provably belong to a torrent (the info-hash in the file's URL) and only inside the category folders. Actions aimed at one torrent or movie version may also reach Jellyfin library folders.
- **No purge without a torrent list.** If the streaming backend is unreachable or returns no torrents, nothing is removed; files written in the last two minutes are never orphans, and a clean-up above a threshold asks for a separate confirmation.
- **Settings backup.** The plugin keeps JSON backups of its settings and restores them if its configuration file goes missing.

## Troubleshooting

**The "Torrents" section does not appear on the search page.** Hard-refresh the browser (the web client has to reload once after the plugin is installed or updated), check that an indexer is enabled and passes its test, and look for `Torr2Jelly` in the Jellyfin log.

**An item appears but does not play.** With the built-in engine, **Play through the Jellyfin server** must be on. With an external TorrServer, the address in the `.strm` file must be reachable from the device that plays (or from the Jellyfin server when it transcodes), and TorrServer must be running: open that URL from the device to test.

**A newly added torrent shows a single temporary file.** The streaming backend is still loading the torrent's metadata. The real files appear on the next sync (every 15 minutes, or **Library → Check the library**).

**No files are created when Jellyfin runs in Docker.** The category folder is probably not mounted into the container, or not writable by it. Also look in the log for a category ignored as an unsafe root.

**Files disappeared after "Check the library".** It removes the `.strm` files of torrents that are no longer in the streaming backend, after showing the list. Torrents removed from TorrServer directly lose their files too.

**The settings page shows HTTP 401.** Update the plugin: newer Jellyfin servers refuse the legacy authorization headers that releases before 1.0.19.1 used.
