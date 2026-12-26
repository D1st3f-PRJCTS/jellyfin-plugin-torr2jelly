<p align="center">
  <img src="logo.png" alt="Torr2Jelly" width="120" height="120">
</p>

<h1 align="center">Torr2Jelly</h1>

<p align="center">
  <strong>Stream torrents in Jellyfin like any other library item, with nothing downloaded up front.</strong>
</p>

<p align="center">
  <a href="https://github.com/D1st3f/jellyfin-plugin-torr2jelly/releases/latest"><img alt="Latest release" src="https://img.shields.io/github/v/release/D1st3f/jellyfin-plugin-torr2jelly?label=release"></a>
  <img alt="Jellyfin 10.9 – 12.4" src="https://img.shields.io/badge/Jellyfin-10.9%20%E2%80%93%2012.4-00a4dc">
  <a href="LICENSE"><img alt="License: MIT" src="https://img.shields.io/github/license/D1st3f/jellyfin-plugin-torr2jelly"></a>
  <a href="https://github.com/D1st3f/jellyfin-plugin-torr2jelly/actions/workflows/build-and-release.yml"><img alt="Build" src="https://github.com/D1st3f/jellyfin-plugin-torr2jelly/actions/workflows/build-and-release.yml/badge.svg"></a>
</p>

Torr2Jelly is a Jellyfin plugin. You find a release on your trackers (from Jellyfin's own search page), and it shows up in your library within seconds: poster, metadata, episodes in their seasons. When you press play, the torrent streams on demand. The plugin writes small `.strm` files into ordinary library folders, so every Jellyfin client can play them, TV apps included.

## Features

- **Stream, don't download.** A release becomes a library item at once; data is fetched while you watch, from a cache with a disk budget.
- **Built-in streaming engine.** No separate TorrServer needed: the plugin downloads, verifies and runs its own engine (`t2j-stream`). An existing TorrServer setup keeps working as before.
- **WireGuard for the torrent traffic only.** Paste a WireGuard configuration and only the torrent traffic goes through the VPN, with NAT-PMP port forwarding. If the tunnel is down there is no torrent traffic at all. No root or TUN device needed.
- **Private-tracker friendly.** Private torrents never use DHT or peer exchange, announce only to their own trackers, and seed after viewing by ratio or time.
- **Search where you are.** Results from Prowlarr or Torznab indexers appear right on Jellyfin's search page and on the admin page, with labels for resolution, HDR, source and your preferred audio language. Titles already in the library are searched by their IMDb / TVDB / TMDb id.
- **New episodes on their own.** A scheduled check adds episodes as they air and replaces a season whose release the tracker re-uploaded, keeping watched state.
- **Placeholders.** Keep titles without a release in the library with poster and metadata; the automatic pick fills them when a release can be verified.
- **Out-of-date releases fixed automatically.** When a tracker re-uploads, closes or merges a release, the plugin notices and puts the current torrent in its place. Nothing is deleted before the replacement is there.
- **Preferred audio language.** Prefer or require a language (or none) for every automatic pick, and add a version in that language once one appears.
- **Versions.** Several releases of a movie or an episode appear as Jellyfin versions with the usual picker.
- **Fast, targeted library updates.** Jellyfin is told exactly which files changed, so new items appear in seconds without a library scan.
- **And more:** "I want to watch" requests for other users, a Trending now row, Telegram notifications, next-episode warm-up, English and Ukrainian interface.

## Screenshots

| Overview | Add |
| --- | --- |
| ![Overview tab: streaming backend, disks, cache, what waits, last runs](docs/images/overview.png) | ![Add tab: tracker search with labels](docs/images/add.png) |

| Library | Jellyfin search page |
| --- | --- |
| ![Library tab: torrents, what waits, out-of-date releases](docs/images/library.png) | ![Torrents section on Jellyfin's search page](docs/images/search-page.png) |

<p align="center">
  <img src="docs/images/settings-mobile.png" alt="Settings on a phone: groups and the streaming choice" width="300">
  <br><sub>Settings on a phone</sub>
</p>

## Installation

1. In Jellyfin, open **Dashboard → Plugins → Repositories** and add a repository:
   - **Name:** `Torr2Jelly`
   - **URL:** the manifest below
     ```text
     https://raw.githubusercontent.com/D1st3f/jellyfin-plugin-torr2jelly/main/manifest.json
     ```
2. Open **Catalog**, find **Torr2Jelly** and install it.
3. Restart Jellyfin, then open **Dashboard → Torr2Jelly**.

The page opens in Ukrainian on a fresh install; switch it under **Settings → Interface**.

## Quick start

1. **Streaming.** Nothing to do: a fresh install streams with the **built-in engine** right away. On its first start the plugin downloads the engine of its own release for your platform (Linux x64/arm64 including the official Docker image, Windows x64, macOS x64/arm64), checks it against a SHA-256 built into the plugin and starts it; **Overview** and **Settings → Streaming** show it running. An installation that is updated keeps the backend it had (an existing TorrServer setup stays on *External TorrServer*; switching is under **Settings → Streaming**).
2. **VPN (optional, recommended).** Under the built-in engine, paste your WireGuard configuration (`wg.conf`), store it, and tick **Send all torrent traffic through WireGuard**. With a VPN that supports it (for example ProtonVPN), tick **Open a port through the VPN** for NAT-PMP port forwarding. Without a VPN the page warns that trackers and peers see the server's address.
3. **Private trackers.** Fill in **Private tracker hosts**, or press **Fill in from the engine's private torrents** and check the proposal. Private torrents then announce only to those domains.
4. **Indexers.** Under **Settings → Sources**, enable Prowlarr and/or a Torznab feed with its API key. Add a free TMDb API key for title lookups, placeholders and the automatic checks.
5. **Folders.** Under **Settings → Library → Categories and folders**, point each category (Movies, Shows, …) at a folder that is part of a Jellyfin library. **Auto-fill from Jellyfin** proposes one category per existing library.
6. **Save**, then search on Jellyfin's search page or under **Add**.

Folders must be visible to and writable by the Jellyfin process (in Docker: mounted into the container).

### Using an external TorrServer

Choose **External TorrServer** under **Settings → Streaming** (an installation updated from a TorrServer setup is already on it) and enter its address (and, if it has accounts, a login). If players reach TorrServer under another address than Jellyfin does, set it under **Advanced**. **Let the plugin manage TorrServer's settings** pushes the cache, DHT/PEX and upload settings to TorrServer; leave it off if you configure TorrServer yourself.

Moving to the built-in engine later is one explicit step: **Move the list from TorrServer** brings the torrents over from a copy of TorrServer's `config.db` (the cache is not moved; the engine downloads again what is watched), and the switch rewrites the address in the library files. Nothing is deleted.

## The admin page

Five tabs under **Dashboard → Torr2Jelly**:

| Tab | What it is for |
| --- | --- |
| **Overview** | Is streaming working (engine or TorrServer, speed, VPN, peer port), disk space, cache, what is waiting, the last runs of the background jobs. Opening it changes nothing. |
| **Add** | Search the trackers, add a magnet link or `.torrent` (link or file), or add titles without a release as placeholders (one or a whole list). |
| **Library** | The torrents (category, delete), what waits for a release, out-of-date releases, series spread over several folders (merge after a dry run), clean-up of files whose torrent is gone. |
| **Requests** | Approve or reject what users asked for. Nothing in the library changes by a request. |
| **Settings** | Sources, Automation, Library, Streaming, Notifications, Interface; rare options under **Advanced**. One **Save** for everything. |

More documentation:

- [docs/usage.md](docs/usage.md): the search page, movie and series pages, "Why it is not here", requests, every tab in detail.
- [docs/configuration.md](docs/configuration.md): every setting, folder layout and naming, permissions, more troubleshooting.
- [docs/how-it-works.md](docs/how-it-works.md): playback, the library files, the streaming backends, the automatic jobs.
- [docs/api.md](docs/api.md): the HTTP API.

## Troubleshooting

<details>
<summary><strong>An item appears but does not play</strong></summary>

- Check **Overview**: the streaming card must say *works*.
- Built-in engine: playback goes through the Jellyfin server (**Settings → Library → Playback → Play through the Jellyfin server**, on by default), because the library files point at `127.0.0.1`.
- External TorrServer: the address in the library files must be reachable from the device that plays, or from the Jellyfin server when it transcodes. Open the URL from a `.strm` file on that device to test.
- A torrent without seeders cannot start; the Library tab shows out-of-date releases and why.
</details>

<details>
<summary><strong>New episodes do not appear</strong></summary>

- **Library → Waiting for a release** lists every series with what is missing, when it was checked and why nothing was taken; **Check now** runs the check at once (it also runs every 3 hours).
- The check needs the TMDb key, and a release must name the series by id or, on trackers without ids, by its exact title. The quality profile and the freeleech switch can refuse releases; the reasons are listed per series.
- A torrent whose file list is still loading shows its episodes on the next sync (every 15 minutes, or **Library → Check the library**).
</details>

<details>
<summary><strong>The VPN does not come up</strong></summary>

- **Settings → Streaming** shows the tunnel state and the last error under the built-in engine.
- The configuration needs `[Interface]` (`PrivateKey`, `Address`) and `[Peer]` (`PublicKey`, `Endpoint`, `AllowedIPs`). Store it again after changing it at your provider.
- Port forwarding needs NAT-PMP support at the VPN; the gateway is the VPN's DNS server unless set under **Advanced**.
- While the tunnel is down there is no torrent traffic at all, by design; what is already cached keeps playing.
</details>

<details>
<summary><strong>The "Torrents" section is missing on the search page</strong></summary>

Hard-refresh the browser once after installing or updating the plugin, and check that an indexer is enabled and passes its test. Native TV apps play the items but do not show the plugin's own UI.
</details>

<details>
<summary><strong>Where are the logs?</strong></summary>

**Dashboard → Logs**, lines with `Torr2Jelly`. The built-in engine's log is copied into the Jellyfin log. The scheduled tasks (*Torr2Jelly Library Sync*, *New Episodes & Placeholders*, *Stale Releases*, *Preferred Audio Language*, *Stream Details Backfill*) are under **Dashboard → Scheduled Tasks**.
</details>

More cases: [docs/configuration.md#troubleshooting](docs/configuration.md#troubleshooting).

## Compatibility

| Jellyfin | |
| --- | --- |
| 10.9, 10.10, 10.11 | supported |
| 12.0 – 12.4 | supported (tested on 12.4) |
| 10.8 and older | not supported |

One build serves all of them; every build is checked against the assemblies of each release line. Playback works in every Jellyfin client. The plugin's own UI (search section, dialogs, admin page) is part of Jellyfin's web client: browsers, Jellyfin Media Player and the apps that load the server's web UI.

## Building from source

Requires the .NET 8 SDK.

```bash
dotnet build -c Release
dotnet run --project Tests/DiscoveryTests.csproj -c Release      # behaviour tests, no live services
dotnet run --project tools/AbiCheck -c Release -- \
  bin/Release/net8.0/Jellyfin.Plugin.Torr2Jelly.dll 10.9.11 10.10.7 10.11.11 12.0.0 latest
```

Copy `bin/Release/net8.0/Jellyfin.Plugin.Torr2Jelly.dll` into `<jellyfin config>/plugins/Torr2Jelly_<version>/` and restart Jellyfin. A development build carries no engine binaries: build `t2j-stream` from [`engine/`](engine/README.md) (Go) and set **Engine program** under **Advanced**. Pushing a `v*` tag builds and publishes a release.

## Contributing

Issues and pull requests are welcome. Please run the tests and the compatibility check above. Tests and examples use made-up titles only; tests against a private corpus read it from `T2J_CORPUS` and are skipped without it.

## License

[MIT](LICENSE)
