# Private library snapshots for the golden tests

`Tests/GoldenLayoutTests.cs` replays a real library: every file below the media root, the torrent list TorrServer
returned at the same time and the plugin's `alternate-streams.json`. A plugin update must not move, rename, rewrite
or delete a single file of it.

Such a snapshot lists what someone watches. It is **never committed**: keep it in a folder outside the repository
and point the tests at it:

```sh
python3 tools/corpus/build_corpus.py \
  --ssh <host> \
  --media-root <folder with the category folders, as the host sees it> \
  --plugin-data <Jellyfin data folder on the host> \
  --category Movies=movies:movie --category Shows=shows:show \
  --out ~/private-corpus/library-snapshot.json

T2J_CORPUS=~/private-corpus dotnet run --project Tests/DiscoveryTests.csproj -c Release
```

The script only reads: a directory walk, TorrServer's `list` (which does not wake torrents) and one JSON file.
Infohashes are replaced by stand-ins that keep their first 8 hex digits, because file names carry them
(`… [1a2b3c4d].strm`). Without `T2J_CORPUS` the golden tests print `SKIP`.

The category folders in the snapshot are relative to the media root; the test stages them below a temporary folder
with the naming templates `{Title} ({Year})`, `Season {Season:00}` and `{Title} - {EpisodeTag}.strm`.
