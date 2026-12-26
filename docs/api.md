# HTTP API

All routes are under `/Plugins/Torr2Jelly/` and need a Jellyfin login (an `Authorization: MediaBrowser … Token="…"` header, as Jellyfin's own clients send), except `search.js`. **Admin** routes need a server administrator. Answers are JSON; secrets are never returned.

## For every signed-in user

| Method and route | |
| --- | --- |
| `GET Capabilities` | What the caller may do (`IsAdmin`, `CanSearch`, `CanAdd`) and the preferred audio language (`PreferredAudioLanguage`, `""` when not set). |
| `GET Search?query=&category=` | Tracker search; for non-administrators only with "Non-admins can search releases". |
| `GET Libraries` | Movie and TV libraries a release can be added to (folders only for administrators). |
| `POST Torrents` | Adds a release (magnet, `.torrent` URL or info-hash); for non-administrators only with "Non-admins can add releases". |
| `GET Categories` | The configured category names. |
| `GET Items/{itemId}/Availability` | Why a movie or series has no stream yet (204 when there is nothing to explain); release candidates only for administrators. |
| `GET Requests/Search?query=` | TMDb lookup for "I want to watch" (never the trackers). |
| `GET Requests`, `POST Requests`, `DELETE Requests/{id}` | The caller's requests: list, send, withdraw. Administrators: `?all=true` lists everybody's, and `DELETE` removes any. |
| `GET search.js` | The web client script (no login). |

## Admin: library and torrents

| Method and route | |
| --- | --- |
| `GET Status` | Is the streaming backend reachable, how many torrents. |
| `GET Overview` | Everything the Overview tab shows (backend, speeds, disks, cache, what waits, last runs). |
| `GET Indexers` | Indexers known to Prowlarr. |
| `GET Torrents`, `DELETE Torrents/{hash}`, `GET Torrents/{hash}/Files` | The backend's torrents; delete one with its `.strm` files; its files. |
| `POST Torrents/{hash}/Recategorize` | Moves a torrent's files to another category. |
| `POST Torrents/File` | Adds a `.torrent` file (multipart: `File`, `Category`, `Title`, `SyncNow`). |
| `POST Library/Scan`, `POST Library/PurgeOrphans` | Sync and list files of torrents that are gone; delete them after confirmation (a separate confirmation above a threshold). |
| `POST Library/ScanTargeted?path=` | Tells Jellyfin that one path inside a category folder changed (a targeted refresh). |
| `GET Library/SeriesDuplicates`, `POST Library/SeriesMerge` | Series spread over several folders; merge them (without a confirmation token: the dry run). |
| `GET Items/{itemId}/Streams`, `GET Items/{itemId}/Alternatives`, `DELETE Items/{itemId}/Streams/{hash}` | A movie's torrent versions and other releases; delete a version. |
| `POST Items/{itemId}/AlternateStream` (and `/File`) | Adds a release to a movie as a version, or replaces the current one. |
| `POST Items/{itemId}/SeriesTorrent` (and `/File`) | Adds a release (for example a season pack) to an existing series. |
| `POST Placeholders`, `POST Placeholders/FromTitles` | Creates placeholders from ids, or from title lines such as `Sample Movie (2020)`. |
| `GET Tmdb/Search`, `POST Tmdb/Test` | TMDb lookup marking what is in the library; checks a key. |

## Admin: automatic jobs

| Method and route | |
| --- | --- |
| `GET Episodes`, `POST Episodes/Check?itemId=` | What the new-episode and placeholder check knows (with the candidates of the last check); start a check (one item or all). |
| `GET Stale?all=&itemId=`, `POST Stale/Check?hash=`, `POST Stale/Reset?hash=` | Out-of-date releases; start a check (one item or all); forget what the check found about one torrent. |
| `GET AudioUpgrade`, `POST AudioUpgrade/Check`, `POST AudioUpgrade/Reset?itemId=&season=` | Versions in the preferred audio language (the old route `UkrUpgrade` still answers for one release). |
| `GET Prewarm` | The latest next-episode warm-ups. |
| `GET Discover/Movies`, `GET Discover/Movies/{id}`, `POST Discover/Movies/{id}/Add`, `GET Discover/Jobs/{jobId}` | The Trending now row and its background adds. |
| `POST Requests/{id}/Approve`, `POST Requests/{id}/Reject` | Request decisions. |
| `POST Notifications/Test` | Sends a Telegram test message. |

## Admin: settings and streaming

| Method and route | |
| --- | --- |
| `GET Settings`, `POST Settings` | The plugin settings ([configuration.md](configuration.md)). `POST` merges the fields it is given; a secret is written only when non-empty, or removed with `Clear{Name}: true`. |
| `POST Daemon/Restart` | Re-checks the streaming backend. |
| `GET Engine/Status`, `POST Engine/Settings`, `POST Engine/Restart` | The built-in engine: state, health, settings. |
| `POST Engine/WireGuard`, `DELETE Engine/WireGuard` | Stores (write-only) or removes the WireGuard configuration. |
| `GET Engine/Mode/Preview?mode=`, `POST Engine/Mode` | What a switch of the backend would change; the switch itself (runs in the background, followed through `Engine/Status`). |
| `POST Engine/StreamBase/Rewrite` | Rewrites old backend addresses left in `.strm` files. |
| `GET Engine/Import/Preview`, `POST Engine/Import/TorrServer` (and `/Upload`) | Compares the engine with TorrServer; moves TorrServer's list from a copy of its `config.db`. |
| `POST Engine/Import/Cache`, `GET Engine/Import/Status` | Copies TorrServer's cached pieces into the engine, each checked against its hash (optional; the admin page does not offer it). |
| `GET Engine/PrivateTrackerHosts` | Suggested private tracker domains from the engine's private torrents. |
