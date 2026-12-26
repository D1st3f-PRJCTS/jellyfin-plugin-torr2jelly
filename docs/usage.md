# Using Torr2Jelly

- [On Jellyfin's search page](#on-jellyfins-search-page)
- [On a movie's page (administrators)](#on-a-movies-page-administrators)
- [On a series page (administrators)](#on-a-series-page-administrators)
- [Why it is not here](#why-it-is-not-here)
- [Requests](#requests)
- [The admin page](#the-admin-page)

## On Jellyfin's search page

Search for a title as usual. A **Torrents** section at the bottom lists matching releases from your indexers with their size, seeders and labels (resolution, HDR / Dolby Vision, source, and the preferred audio language when a release has it); freeleech releases carry a **Freeleech** chip. An IMDb id typed as the query (`tt0000001`) is searched as an id. Choose the target library and press **+**. The first eight results are shown, with **Show all** for the rest.

Administrators who find nothing on the trackers, or press **Not on trackers? Add a placeholder**, get TMDb matches with a button to add a placeholder. Once the backend has loaded a new torrent's metadata, its real files replace the temporary single file.

Users who may not search the trackers (by default everyone but administrators) see an **I want to watch** section instead: TMDb matches for the query, marked when they are already in the library or requested, with a button to send a request.

## On a movie's page (administrators)

A **Torrent versions** button next to the usual buttons opens a dialog:

- **Versions** lists the movie's torrent versions and lets you delete one.
- **Find releases** searches for other releases: by the movie's IMDb id where the indexer supports it, by title and year elsewhere. Releases that are certainly this movie come first. **Add as version** adds one next to the existing ones; **Replace current** swaps it in. Both ask for confirmation.
- **Add .torrent file** adds a release from a file.

Jellyfin offers the versions in its normal version picker. A torrent leaves the backend only when no remaining `.strm` file uses it.

## On a series page (administrators)

**Add torrents to this series** opens with that series' releases: found by its IMDb / TVDB id where the indexer supports it, by its name elsewhere (with and without its first year, so later seasons are not left out). Releases of the series itself come first. **Add to this series** writes the episodes straight into the series' existing folder, one `Season NN` folder per season, so a new season pack lands next to the seasons you have. The series' own `tvshow.nfo` and artwork are left alone. If the backend is still loading the torrent's file list, the episodes appear on the next sync.

## Why it is not here

On the page of a movie that is only a placeholder, or of a series that is a placeholder or misses aired episodes, a **Why it is not here** panel says what the automatic check found: what is missing, why there is no release yet, when it last looked and looks next, and who requested the title. A user without a request can send one from there. Administrators also get:

- the candidates of the last check with their labels, size, seeders and why each was rejected (not freeleech, no id, not in the preferred audio language, another season, …), and how many releases were dropped for each reason;
- **Take this one** (it asks first when the candidate was rejected), **Search by hand** and **Check now**, which checks this title and follows the check until it ends;
- the item's [out-of-date releases](how-it-works.md#out-of-date-releases), with **Check now** and **Start over**. A movie or series that plays and has nothing else to explain shows them as **Release status**.

## Requests

Users look a title up on TMDb on Jellyfin's search page and ask for it. "My requests" on the home screen shows where each one stands. An administrator approves or rejects requests on the **Requests** tab (a rejection can carry a note the user sees), or lets them be approved automatically; each user has a quota. An approved movie becomes a placeholder that the verified automatic pick fills; an approved series becomes a placeholder that the new-episode check searches for. Removing or rejecting a request never touches the library.

## The admin page

| Tab | What it does |
| --- | --- |
| **Overview** | The streaming backend (engine or TorrServer: working or not, torrents, download and upload speed, VPN and peer port), free space of each disk the plugin uses, the cache, what is waiting (series, placeholder movies, versions in the preferred audio language, out-of-date releases, requests), the next-episode warm-up and the last runs of the background jobs with what they did or why they failed. Opening it changes nothing. |
| **Add** | **Search the trackers**: search, filter by category, sort by freeleech, seeders or size, add to a chosen category. **Link or .torrent**: a magnet link or `.torrent` URL, or a chosen (or dropped) `.torrent` file (up to 4 MB), with an optional title, a category and "put it into the library right away". **Titles without a release**: search TMDb and add placeholders, one or a whole list. |
| **Library** | The torrents (change a category, its files are moved; delete with its `.strm` files), what waits for a release (series with a per-series "watch" box, placeholder movies, versions in the preferred audio language; **Check now**), out-of-date releases (**Check now**, **Start over**, **Check all now**), series in several folders (merge after a dry run), and **Check the library**, which lists files of torrents that are gone and deletes them only after you confirm. |
| **Requests** | Approve, reject, start a failed one again, or remove. |
| **Settings** | See [configuration.md](configuration.md). |
