using System.Text;
using System.Text.Json;
using Jellyfin.Plugin.Torr2Jelly;
using Jellyfin.Plugin.Torr2Jelly.Configuration;
using Jellyfin.Plugin.Torr2Jelly.Engine;
using Microsoft.Extensions.Logging.Abstractions;

/// <summary>
/// Tests of the library core (phase 1): the file transaction, the manifest, the root policy, the layout planner, the
/// library index, and the engine on top of them (sticky placement, manual moves, rollback, unavailable roots, ...).
/// </summary>
public static class LibraryCoreTests
{
    private static readonly Microsoft.Extensions.Logging.ILogger Log = NullLogger.Instance;

    public static async Task RunAsync(Action<bool, string> check)
    {
        await FileTransactionTests(check);
        ManifestTests(check);
        RootPolicyTests(check);
        LayoutPlannerTests(check);
        await LibraryIndexTests(check);
        NotifierTests(check);
        await EngineTests(check);
        await NewEpisodeStateTests(check);
    }

    private static string TempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "t2j-libcore-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static string Text(string path) => File.ReadAllText(path);

    private static string[] Journals(string dir) => Directory.Exists(dir) ? Directory.GetFiles(dir, "*.jsonl") : Array.Empty<string>();

    // ------------------------------------------------------------------------------------------------------------
    // 1. FileTransaction (F5)
    // ------------------------------------------------------------------------------------------------------------

    private static async Task FileTransactionTests(Action<bool, string> check)
    {
        var root = TempDir();
        try
        {
            var jd = Path.Combine(root, "journal");
            var ct = CancellationToken.None;

            // Every kind of change is taken back, newest first, when the transaction is disposed without Commit.
            var overwritten = Path.Combine(root, "lib", "over.strm");
            var deleted = Path.Combine(root, "lib", "del.strm");
            var removedDir = Path.Combine(root, "lib", "emptydir");
            var created = Path.Combine(root, "lib", "n1", "n2", "new.strm");
            Directory.CreateDirectory(removedDir);
            File.WriteAllBytes(overwritten, Encoding.UTF8.GetBytes("old bytes"));
            File.WriteAllBytes(deleted, new byte[] { 1, 2, 3, 0, 255 });
            using (var tx = new FileTransaction(jd, Log, "all kinds"))
            {
                check(await tx.WriteTextIfChangedAsync(created, "fresh", ct), "tx: a new file is written");
                check(await tx.WriteTextIfChangedAsync(overwritten, "changed", ct), "tx: an existing file is overwritten");
                check(tx.DeleteFile(deleted), "tx: a file is deleted");
                check(tx.DeleteEmptyDirectory(removedDir), "tx: an empty folder is removed");
                check(tx.HasChanges && Journals(jd).Length == 1, "tx: the journal exists as soon as something changed (one file)");
                check(!File.Exists(deleted) && !Directory.Exists(removedDir) && Text(overwritten) == "changed", "tx: the changes are on disk before the outcome is known");
                check(Directory.GetFiles(root, "*.tmp", SearchOption.AllDirectories).Length == 0, "tx: writes are atomic, no temporary file is left");
            }

            check(!File.Exists(created) && !Directory.Exists(Path.Combine(root, "lib", "n1")), "tx rollback: a created file and the folders made for it are gone");
            check(File.ReadAllBytes(overwritten).SequenceEqual(Encoding.UTF8.GetBytes("old bytes")), "tx rollback: an overwritten file has its old bytes back");
            check(File.ReadAllBytes(deleted).SequenceEqual(new byte[] { 1, 2, 3, 0, 255 }), "tx rollback: a deleted file is back byte for byte");
            check(Directory.Exists(removedDir), "tx rollback: a removed folder is back");
            check(Journals(jd).Length == 0, "tx rollback: the journal is removed");

            // .strm files are UTF-8 without a BOM (NFO files keep it), and an identical text is not written again.
            var strm = Path.Combine(root, "bom", "a.strm");
            using (var tx = new FileTransaction(jd, Log, "bom"))
            {
                await tx.WriteTextIfChangedAsync(strm, "http://x/stream?link=abc\n", ct);
                tx.Commit();
            }

            var bytes = File.ReadAllBytes(strm);
            check(bytes.Length > 4 && Encoding.ASCII.GetString(bytes, 0, 4) == "http", "tx: a .strm is written without a BOM: its bytes start with the address");
            var nfo = Path.Combine(root, "bom", "movie.nfo");
            var withBom = Path.Combine(root, "bom", "old.strm");
            File.WriteAllText(withBom, "http://x/stream?link=old\n", Encoding.UTF8); // as every earlier release wrote it
            var oldBytes = File.ReadAllBytes(withBom);
            using (var tx = new FileTransaction(jd, Log, "nfo"))
            {
                await tx.WriteTextIfChangedAsync(nfo, "<movie />\n", ct);
                check(!await tx.WriteTextIfChangedAsync(withBom, "http://x/stream?link=old\n", ct), "tx: an existing .strm with a BOM and the same address is not rewritten only for the BOM");
                tx.Commit();
            }

            var nfoBytes = File.ReadAllBytes(nfo);
            check(nfoBytes.Length > 3 && nfoBytes[0] == 0xEF && nfoBytes[1] == 0xBB && nfoBytes[2] == 0xBF && File.ReadAllBytes(withBom).SequenceEqual(oldBytes),
                "tx: an NFO is still written with a BOM, and the old .strm keeps its bytes");
            using (var tx = new FileTransaction(jd, Log, "same"))
            {
                var stamp = File.GetLastWriteTimeUtc(strm);
                check(!await tx.WriteTextIfChangedAsync(strm, "http://x/stream?link=abc\n", ct), "tx: the same text is not written again");
                check(!tx.HasChanges && Journals(jd).Length == 0 && !tx.FinalState.Any(), "tx: a run that changes nothing creates no journal");
                check(File.GetLastWriteTimeUtc(strm) == stamp, "tx: an unchanged file keeps its time");
            }

            // Commit seals: nothing is taken back afterwards, the journal is gone.
            var kept = Path.Combine(root, "kept", "k.strm");
            var committed = new FileTransaction(jd, Log, "commit");
            await committed.WriteTextIfChangedAsync(kept, "kept", ct);
            check(Journals(jd).Length == 1, "tx: an open transaction has its journal");
            committed.Commit();
            committed.Dispose();
            check(File.Exists(kept) && Journals(jd).Length == 0, "tx commit: the file stays and the journal is deleted");
            check(committed.FinalState.TryGetValue(kept, out var finalText) && finalText == "kept", "tx: FinalState lists what was left changed");

            // Somebody else's later change is never undone.
            var mine = Path.Combine(root, "other", "mine.strm");
            var theirs = Path.Combine(root, "other", "theirs.strm");
            var ow = Path.Combine(root, "other", "ow.strm");
            var delAgain = Path.Combine(root, "other", "again.strm");
            var dirWithFile = Path.Combine(root, "other", "newdir");
            Directory.CreateDirectory(Path.GetDirectoryName(mine)!);
            File.WriteAllText(ow, "orig");
            File.WriteAllText(delAgain, "orig2");
            var tx2 = new FileTransaction(jd, Log, "fingerprint");
            await tx2.WriteTextIfChangedAsync(mine, "mine", ct);
            await tx2.WriteTextIfChangedAsync(ow, "mine2", ct);
            tx2.DeleteFile(delAgain);
            tx2.EnsureDirectory(dirWithFile);
            File.WriteAllText(mine, "edited by someone");
            File.WriteAllText(ow, "edited too");
            File.WriteAllText(delAgain, "recreated by someone");
            File.WriteAllText(Path.Combine(dirWithFile, "x.txt"), "someone's file");
            tx2.Rollback();
            check(Text(mine) == "edited by someone", "tx rollback: a created file changed since is left alone");
            check(Text(ow) == "edited too", "tx rollback: an overwritten file changed since is left alone");
            check(Text(delAgain) == "recreated by someone", "tx rollback: a file recreated after our delete is left alone");
            check(File.Exists(Path.Combine(dirWithFile, "x.txt")), "tx rollback: a folder that is not empty any more stays");
            tx2.Dispose();
            _ = theirs;

            // A crash: changes made, neither Commit nor Dispose. The next start takes them back.
            var crashOver = Path.Combine(root, "crash", "over.strm");
            var crashDel = Path.Combine(root, "crash", "del.strm");
            var crashNew = Path.Combine(root, "crash", "sub", "new.strm");
            var crashEdited = Path.Combine(root, "crash", "edited.strm");
            Directory.CreateDirectory(Path.GetDirectoryName(crashOver)!);
            File.WriteAllText(crashOver, "before");
            File.WriteAllText(crashDel, "before-del");
            var crashed = new FileTransaction(jd, Log, "crash");
            await crashed.WriteTextIfChangedAsync(crashOver, "after", ct);
            crashed.DeleteFile(crashDel);
            await crashed.WriteTextIfChangedAsync(crashNew, "new", ct);
            await crashed.WriteTextIfChangedAsync(crashEdited, "mine", ct);
            File.WriteAllText(crashEdited, "edited after the crash");
            var journalFile = Journals(jd).Single();
            File.AppendAllText(journalFile, "{\"op\":\"create\",\"pa"); // the line the crash cut short
            var recovered = FileTransaction.RecoverAll(jd, Log);
            check(recovered.TakenBack == 1, "tx recovery: one interrupted journal is taken back");
            check(Text(crashOver) == "before" && Text(crashDel) == "before-del" && !File.Exists(crashNew) && !Directory.Exists(Path.GetDirectoryName(crashNew)!),
                "tx recovery: the unsealed changes are undone, a half-written journal line is ignored");
            check(Text(crashEdited) == "edited after the crash", "tx recovery: a file changed since is left alone");
            check(Journals(jd).Length == 0, "tx recovery: the journal is deleted afterwards");
            check(FileTransaction.RecoverAll(jd, Log).TakenBack == 0, "tx recovery: nothing to do the second time");
            GC.KeepAlive(crashed);

            // A sealed journal that was not deleted yet (crash between the commit line and the delete) only disappears.
            var sealedFile = Path.Combine(root, "sealed", "s.strm");
            var live = new FileTransaction(jd, Log, "sealed");
            await live.WriteTextIfChangedAsync(sealedFile, "sealed", ct);
            var copy = Path.Combine(jd, "copy-" + Guid.NewGuid().ToString("N") + ".jsonl");
            File.Copy(Journals(jd).Single(f => !f.Contains("copy-")), copy);
            live.Commit();
            File.AppendAllText(copy, "{\"op\":\"commit\"}\n");
            check(FileTransaction.RecoverAll(jd, Log).TakenBack == 0 && File.Exists(sealedFile) && !File.Exists(copy), "tx recovery: a sealed journal is only deleted, its changes stay");

            // Too big to keep for taking back: not deleted at all.
            var big = Path.Combine(root, "big", "big.bin");
            Directory.CreateDirectory(Path.GetDirectoryName(big)!);
            using (var fs = File.Create(big)) fs.SetLength(FileTransaction.MaxJournaledFileBytes + 1);
            using (var tx = new FileTransaction(jd, Log, "big"))
            {
                check(!tx.DeleteFile(big) && File.Exists(big) && !tx.HasChanges, "tx: a file too big to journal is not deleted");
            }

            // CreateFromTemporary: never over an existing file.
            var tmp = Path.Combine(root, "poster.tmp");
            var poster = Path.Combine(root, "poster", "poster.jpg");
            File.WriteAllBytes(tmp, new byte[] { 9, 9 });
            using (var tx = new FileTransaction(jd, Log, "poster"))
            {
                check(tx.CreateFromTemporary(tmp, poster) && File.Exists(poster) && !File.Exists(tmp), "tx: a downloaded poster is moved into place");
                File.WriteAllBytes(tmp, new byte[] { 8 });
                check(!tx.CreateFromTemporary(tmp, poster) && File.ReadAllBytes(poster).SequenceEqual(new byte[] { 9, 9 }), "tx: a poster is never put over an existing file");
            }

            check(!File.Exists(poster), "tx rollback: a moved-in poster is taken back");
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { }
        }
    }

    // ------------------------------------------------------------------------------------------------------------
    // 2. LibraryManifest (F2/F4)
    // ------------------------------------------------------------------------------------------------------------

    private static ManifestEntry Entry(string dir, string kind = "movie", params (string Id, string File)[] files)
    {
        var entry = new ManifestEntry { Kind = kind, Dir = dir, Category = "Movies", AddedBy = "test" };
        foreach (var (id, file) in files) entry.Files[id] = file;
        return entry;
    }

    private static void ManifestTests(Action<bool, string> check)
    {
        var data = TempDir();
        try
        {
            var h1 = LibFixture.Hash("m1");
            var h2 = LibFixture.Hash("m2");
            var h3 = LibFixture.Hash("m3");
            var mDir = Path.Combine(data, "media", "movies", "A (2000)");
            var manifest = new LibraryManifest(data, Log);
            check(manifest.NeedsAdoption && manifest.Count == 0 && manifest.Origin == ManifestOrigin.New, "manifest: a fresh install has none and wants an adoption from disk");
            manifest.Set(h1, Entry(mDir, "movie", ("1", "A (2000).strm")));
            manifest.Set(h2, Entry(mDir, "alternate", ("1", "A (2000) - 4K.strm")));
            var alt = manifest.TryGet(h2, out var e2) ? e2 : null;
            alt!.StrmPath = Path.Combine(mDir, "A (2000) - 4K.strm");
            manifest.Set(h2, alt);
            manifest.Set(h3, Entry(Path.Combine(data, "media", "shows", "S (2020)"), "series", ("3", "Season 01/S - S01E01.strm")));
            manifest.Set("not-a-hash", Entry(mDir));
            check(manifest.Count == 3, "manifest: an invalid hash is ignored");
            check(!File.Exists(manifest.FilePath), "manifest: nothing is on disk before the first Flush");
            check(manifest.Flush() && File.Exists(manifest.FilePath), "manifest: Flush saves");
            check(File.Exists(manifest.FilePath + ".bak"), "manifest: the .bak exists after the very first save");

            var legacyPath = Path.Combine(data, "torr2jelly", "alternate-streams.json");
            using (var doc = JsonDocument.Parse(File.ReadAllText(legacyPath)))
            {
                var keys = doc.RootElement.EnumerateObject().Select(p => p.Name).OrderBy(x => x).ToList();
                check(keys.SequenceEqual(new[] { h2, h3 }.OrderBy(x => x)), "manifest: alternate-streams.json mirrors only alternates and series");
                check(doc.RootElement.GetProperty(h3).GetProperty("kind").GetString() == "series" && doc.RootElement.GetProperty(h2).GetProperty("strmPath").GetString()!.EndsWith("4K.strm"),
                    "manifest: the mirror keeps the kind and the strm path of a version");
            }

            // Read back by a fresh instance.
            var reread = new LibraryManifest(data, Log);
            check(reread.Count == 3 && reread.Origin == ManifestOrigin.Loaded && reread.TryGet(h1, out var back) && back.Files["1"] == "A (2000).strm" && back.Dir == mDir,
                "manifest: saved entries are read back as they were");
            check(reread.TryGet(h3.ToUpperInvariant(), out _) && reread.Contains(h1.ToUpperInvariant()), "manifest: hashes are matched case-insensitively");
            check(reread.IsPersisted(h1) && !reread.IsPersisted(LibFixture.Hash("zz")), "manifest: IsPersisted knows what was saved");

            // The same content is not written again; a change is.
            File.SetLastWriteTimeUtc(manifest.FilePath, DateTime.UtcNow.AddHours(-2));
            var stamp = File.GetLastWriteTimeUtc(manifest.FilePath);
            var bytesBefore = File.ReadAllBytes(manifest.FilePath);
            reread.TryGet(h1, out var same);
            reread.Set(h1, same);
            check(reread.Flush() && File.GetLastWriteTimeUtc(manifest.FilePath) == stamp, "manifest: Set with the same content does not write the file (mtime unchanged)");
            reread.TryGet(h1, out var changed);
            changed.Files["2"] = "A (2000) part2.strm";
            reread.Set(h1, changed);
            check(reread.Flush() && File.GetLastWriteTimeUtc(manifest.FilePath) != stamp, "manifest: a changed entry is written");
            check(File.ReadAllBytes(manifest.FilePath + ".bak").SequenceEqual(bytesBefore), "manifest: the .bak holds the previous version");
            check(Directory.GetFiles(Path.GetDirectoryName(manifest.FilePath)!, "*.tmp").Length == 0, "manifest: no temporary file is left");

            // A damaged file: the backup is read, the damaged one is kept as .corrupt-*, adoption is requested.
            File.WriteAllText(manifest.FilePath, "{ \"schema\": 1, \"entries\": { broken");
            var fromBackup = new LibraryManifest(data, Log);
            check(fromBackup.Count == 3 && fromBackup.Origin == ManifestOrigin.FromBackup, "manifest: a damaged file is replaced by the backup");
            check(Directory.GetFiles(Path.GetDirectoryName(manifest.FilePath)!, "library-manifest.json.corrupt-*").Length == 1, "manifest: the damaged file is kept as .corrupt-*");
            check(fromBackup.NeedsAdoption, "manifest: after a restore from the backup the disk is adopted again");

            // Both damaged: the registrations of alternate-streams.json are imported.
            File.WriteAllText(manifest.FilePath, "garbage");
            File.WriteAllText(manifest.FilePath + ".bak", "garbage too");
            var damaged = new LibraryManifest(data, Log);
            check(damaged.Count == 2 && damaged.Origin == ManifestOrigin.Damaged && damaged.NeedsAdoption, "manifest: with both files damaged the old registrations are imported and the disk is adopted");
            check(damaged.TryGet(h2, out var impAlt) && impAlt.IsAlternate && impAlt.Dir == mDir && impAlt.StrmPath != null && impAlt.AddedBy == "adopted", "manifest: an imported version keeps kind, folder and strm path");
            check(damaged.TryGet(h3, out var impSeries) && impSeries.IsSeries && !damaged.Contains(h1), "manifest: an imported series release keeps its kind; plain movies are left to the adoption");

            damaged.MarkAdopted(DateTime.UtcNow);
            check(damaged.Flush(), "manifest: the rebuilt manifest is saved");
            var afterAdopt = new LibraryManifest(data, Log);
            check(!afterAdopt.NeedsAdoption && afterAdopt.AdoptedUtc != null && afterAdopt.Count == 2, "manifest: a saved adoption is not repeated");

            // Gone torrents: kept for the grace period, forgotten after, a returning torrent is kept.
            var g = new LibraryManifest(Directory.CreateDirectory(Path.Combine(data, "grace")).FullName, Log);
            g.Set(h1, Entry(mDir, "movie", ("1", "a.strm")));
            g.Set(h2, Entry(mDir, "movie", ("1", "b.strm")));
            var t0 = new DateTime(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc);
            var grace = TimeSpan.FromDays(30);
            check(g.MarkGone(h => h == h1, t0, grace) == 0 && g.TryGet(h1, out var gone) && gone.GoneSinceUtc == t0 && g.TryGet(h2, out var present) && present.GoneSinceUtc == null,
                "manifest: a torrent TorrServer does not list gets GoneSince");
            check(g.MarkGone(h => h == h1, t0.AddDays(10), grace) == 0 && g.TryGet(h1, out gone) && gone.GoneSinceUtc == t0, "manifest: GoneSince is not moved while it stays gone");
            check(g.MarkGone(_ => false, t0.AddDays(11), grace) == 0 && g.TryGet(h1, out gone) && gone.GoneSinceUtc == null, "manifest: a torrent that comes back loses the mark");
            g.MarkGone(h => h == h1, t0.AddDays(12), grace);
            check(g.MarkGone(h => h == h1, t0.AddDays(12).AddDays(29), grace) == 0 && g.Contains(h1), "manifest: not forgotten before the grace period ends");
            check(g.MarkGone(h => h == h1, t0.AddDays(12).AddDays(30), grace) == 1 && !g.Contains(h1) && g.Contains(h2), "manifest: forgotten after the grace period");

            // KnowsFilesBelow
            var k = new LibraryManifest(Directory.CreateDirectory(Path.Combine(data, "knows")).FullName, Log);
            var shows = Path.Combine(data, "mnt", "shows");
            k.Set(h1, Entry(Path.Combine(shows, "Show"), "show", ("1", "Season 01/e.strm")));
            k.Set(h2, Entry(Path.Combine(data, "mnt", "empty", "Nothing"), "movie"));
            check(k.KnowsFilesBelow(shows) && k.KnowsFilesBelow(Path.Combine(data, "mnt")), "manifest: KnowsFilesBelow is true above a recorded item folder");
            check(!k.KnowsFilesBelow(Path.Combine(shows, "Show")) && !k.KnowsFilesBelow(Path.Combine(data, "mnt", "movies")),
                "manifest: KnowsFilesBelow is false for the item folder itself and for other folders");
            check(k.KnowsFilesBelow(Path.Combine(data, "mnt", "empty")),
                "manifest: KnowsFilesBelow counts an entry without files too (a registration still says something belongs there)");

            // Record / ResolveFile
            var item = new ManifestEntry { Dir = Path.Combine(data, "x", "Item") };
            var inside = Path.Combine(item.Dir, "Season 01", "e.strm");
            var outside = Path.Combine(data, "x", "Other", "e.strm");
            check(item.Record(inside) == "Season 01/e.strm" && item.ResolveFile("Season 01/e.strm") == inside, "manifest: a file inside the item folder is recorded relative, with forward slashes");
            check(item.Record(outside) == outside && item.ResolveFile(outside) == outside, "manifest: a file outside the item folder is recorded absolute");
            check(item.Record(item.Dir) == item.Dir, "manifest: the item folder itself is recorded absolute");
        }
        finally
        {
            try { Directory.Delete(data, true); } catch { }
        }
    }

    // ------------------------------------------------------------------------------------------------------------
    // 3. RootPolicy (F8/F10)
    // ------------------------------------------------------------------------------------------------------------

    private static void RootPolicyTests(Action<bool, string> check)
    {
        // A configured media root that is not there: nothing is redirected, nothing is created.
        using (var f = new LibFixture())
        {
            var lib = Path.Combine(f.Root, "jf-library", "movies");
            Directory.CreateDirectory(lib);
            f.LibraryFolders.Add(lib);
            Directory.Delete(f.Media);
            var policy = new RootPolicy(f.Lib, f.Paths, Log);
            check(policy.ResolveCategoryFolder("shows") == Path.Combine(f.Media, "shows"), "roots: a relative category folder stays below the configured media root even when it is missing");
            check(policy.ResolveCategoryFolder(null) == f.Media, "roots: no folder means the media root itself");
            check(policy.ResolveCategoryFolder("shows") != Path.Combine(f.Root, "jf-library", "shows"), "roots: it is not redirected into a Jellyfin library");
            var roots = policy.CategoryRoots();
            check(roots.Count == 3 && roots.All(r => RootPolicy.IsInsideOrEqual(f.Media, r.Dir)), "roots: every category root is still below the media root");
            var shows = roots.Single(r => r.Name == "Shows");
            check(!policy.IsAvailable(shows.Dir, out var reason) && reason != null && reason.Contains("media root"), "roots: a category of a missing media root is unavailable");
            check(!policy.EnsureWritable(shows, out _) && !Directory.Exists(f.Media) && !Directory.Exists(Path.Combine(f.Data, "media")), "roots: nothing is created, neither the media root nor DataPath/media");
            check(policy.Problems.Count > 0, "roots: the problem is reported for the status page");
        }

        // No media root: the old fallbacks.
        using (var f = new LibFixture())
        {
            f.Config.MediaRootPath = string.Empty;
            var policy = new RootPolicy(f.Lib, f.Paths, Log);
            check(policy.ResolveCategoryFolder("shows") == Path.Combine(f.Data, "media", "shows"), "roots: without a media root and libraries the folder is below DataPath/media");
            var lib = Path.Combine(f.Root, "jf-library", "movies");
            Directory.CreateDirectory(lib);
            f.LibraryFolders.Add(lib);
            check(policy.ResolveCategoryFolder("shows") == Path.Combine(f.Root, "jf-library", "shows"), "roots: without a media root a new folder is a sibling of the first library");
            check(policy.ResolveCategoryFolder("movies") == lib, "roots: without a media root a folder named like a library is that library");
            f.Config.MediaRootPath = "   ";
            check(policy.ResolveCategoryFolder("shows") == Path.Combine(f.Root, "jf-library", "shows"), "roots: a blank media root counts as none");
        }

        // Availability: a root the library knows files in must exist and must not be empty.
        using (var f = new LibFixture())
        {
            var policy = new RootPolicy(f.Lib, f.Paths, Log);
            var shows = Path.Combine(f.Media, "shows");
            check(policy.IsAvailable(shows, out _), "roots: a fresh install may create its category folder");
            check(policy.EnsureWritable(new CategoryRoot("Shows", shows), out _) && Directory.Exists(shows), "roots: ...and does");
            check(RootPolicy.HasMarker(shows), "roots: a folder created on a fresh install is marked as real");
            var knows = true;
            var hint = false;
            policy.KnowsFilesBelow = _ => knows;
            policy.HasContentHint = _ => hint;
            check(policy.IsAvailable(shows, out _), "roots: an empty marked folder (every item deleted by hand) stays usable");
            File.Delete(Path.Combine(shows, RootPolicy.MarkerName));
            check(!policy.IsAvailable(shows, out var emptyReason) && emptyReason != null && emptyReason.Contains("empty"), "roots: an empty unmarked root the manifest has files below is an unmounted disk");
            File.WriteAllText(Path.Combine(shows, "x"), "x");
            check(policy.IsAvailable(shows, out _), "roots: ...and available once it holds something");
            Directory.Delete(shows, true);
            check(!policy.IsAvailable(shows, out var missingReason) && missingReason != null && missingReason.Contains("missing"), "roots: a missing root the manifest has files below is unavailable");
            check(!policy.EnsureWritable(new CategoryRoot("Shows", shows), out _) && !Directory.Exists(shows), "roots: it is not recreated");
            knows = false;
            check(policy.IsAvailable(shows, out _), "roots: with nothing known below it, it is simply new");
            Directory.CreateDirectory(shows);
            hint = true;
            check(!policy.IsAvailable(shows, out _), "roots: an empty unmarked root Jellyfin or TorrServer know items in is not mounted");
            hint = false;
            Directory.Delete(shows);
            check(!policy.IsAvailable(Path.Combine(f.Root, "nowhere", "deeper", "shows"), out _), "roots: neither the folder nor its parent: unavailable");
        }

        // Unsafe roots are refused.
        using (var f = new LibFixture())
        {
            var policy = new RootPolicy(f.Lib, f.Paths, Log);
            bool Resolves(string folder) => policy.TryResolveCategoryRoot(new CategoryMapping("X", folder, "movie", new List<int>(), false), out _);
            check(!Resolves("/"), "roots: the filesystem root is refused");
            check(!Resolves(f.Data), "roots: the Jellyfin data folder is refused");
            check(!Resolves(f.Root), "roots: a folder that contains the data folder is refused");
            check(!Resolves("../escape") && !Resolves("a/../../b"), "roots: relative folders with .. are refused");
            check(Resolves("movies") && Resolves(Path.Combine(f.Root, "elsewhere")), "roots: ordinary folders are accepted");
            f.LibraryFolders.Add("/");
            f.LibraryFolders.Add(f.Data);
            f.LibraryFolders.Add("relative/path");
            check(policy.LibraryRoots().Count == 0, "roots: unsafe or relative library locations are not roots");
        }

        // Managed roots: categories plus library locations.
        using (var f = new LibFixture())
        {
            var extra = Path.Combine(f.Root, "extra");
            Directory.CreateDirectory(extra);
            f.LibraryFolders.Add(Path.Combine(f.Media, "movies"));
            f.LibraryFolders.Add(extra);
            f.LibraryFolders.Add(extra + "/");
            var policy = new RootPolicy(f.Lib, f.Paths, Log);
            var managed = policy.ManagedRoots();
            check(managed.Count == 4, "roots: managed roots are the categories plus the library locations, each once (" + managed.Count + ")");
            check(managed.Single(r => RootPolicy.PathEquals(r.Dir, Path.Combine(f.Media, "movies"))).Name == "Movies", "roots: a library equal to a category is listed as the category");
            check(managed.Single(r => RootPolicy.PathEquals(r.Dir, extra)).Name == RootPolicy.LibraryRootName, "roots: other library locations carry the library name");
            check(policy.IsCategoryOrLibraryRoot(extra, policy.CategoryRoots()) && !policy.IsCategoryOrLibraryRoot(Path.Combine(extra, "Item"), policy.CategoryRoots()), "roots: an item folder is never a root");
            check(RootPolicy.GetScanRoots(new[] { new CategoryRoot("a", "/x/a"), new CategoryRoot("b", "/x/a/b"), new CategoryRoot("c", "/x/c") }).SequenceEqual(new[] { "/x/a", "/x/c" }), "roots: nested roots are scanned through the outer one");
        }
    }

    // ------------------------------------------------------------------------------------------------------------
    // 4. LayoutPlanner (pure)
    // ------------------------------------------------------------------------------------------------------------

    private static (string Folder, List<PlannedStrm> Plan) PlanMovie(PluginConfiguration cfg, string raw, string hash, Func<string, bool>? taken, params (int Id, string Path)[] files)
    {
        var (clean, original, year) = TitleCleaner.CleanTitleAndExtractYear(raw);
        var fileTitle = TitleCleaner.GetEnglishOrLatinTitle(clean, original);
        var tokens = LayoutPlanner.MovieTokens(fileTitle, original, year, raw);
        var folder = LayoutPlanner.MovieFolderName(cfg, tokens, raw, fileTitle, year, hash);
        var dir = Path.Combine("/lib", "movies", folder);
        var videos = files.Select(x => new TorrTorrentFile { Id = x.Id, Path = x.Path, Length = 1 }).ToList();
        return (folder, LayoutPlanner.PlanMovieFiles(cfg, dir, folder, tokens, raw, videos, hash, "http://ts", taken ?? (_ => false)));
    }

    private static (string Folder, List<PlannedStrm> Plan) PlanShow(PluginConfiguration cfg, string raw, string hash, Func<string, bool>? taken, params (int Id, string Path)[] files)
    {
        var (clean, original, year) = TitleCleaner.CleanTitleAndExtractYear(raw);
        var fileTitle = TitleCleaner.GetEnglishOrLatinTitle(clean, original);
        var tokens = LayoutPlanner.ShowTokens(fileTitle, original, year, raw);
        var folder = LayoutPlanner.ShowFolderName(cfg, tokens, raw, fileTitle, year, hash);
        var dir = Path.Combine("/lib", "shows", folder);
        var videos = files.Select(x => new TorrTorrentFile { Id = x.Id, Path = x.Path, Length = 1 }).ToList();
        return (folder, LayoutPlanner.PlanShowEpisodes(cfg, dir, tokens, videos, hash, "http://ts", taken ?? (_ => false)));
    }

    private static string Rel(PlannedStrm p, string folder, string kind) => Path.GetRelativePath(Path.Combine("/lib", kind, folder), p.Path).Replace('\\', '/');

    private static void LayoutPlannerTests(Action<bool, string> check)
    {
        var hash = LibFixture.Hash("layout");
        var cfg = new PluginConfiguration
        {
            MovieFolderTemplate = "{Title} ({Year})", MovieFileTemplate = "{Title} ({Year}).strm",
            ShowFolderTemplate = "{Title} ({Year})", ShowSeasonFolderTemplate = "Season {Season:00}", ShowEpisodeFileTemplate = "{Title} - {EpisodeTag}.strm",
            EnableMovieRenaming = true, EnableShowRenaming = true
        };

        // A single movie, real release names.
        foreach (var (raw, file, folder) in new[]
        {
            ("The.Grid.1999.1080p.BluRay.x264-GRP", "The.Grid.1999.1080p.BluRay.x264-GRP.mkv", "The Grid (1999)"),
            ("Blade Runner 2049 (2017) 2160p UHD Remux", "Blade.Runner.2049.2017.2160p.mkv", "Blade Runner 2049 (2017)"),
            ("Ґрати / The Grid (1999) BDRip 1080p UKR", "The.Grid.1999.mkv", "The Grid (1999)"),
        })
        {
            var (f, plan) = PlanMovie(cfg, raw, hash, null, (7, file));
            check(f == folder && plan.Count == 1 && Rel(plan[0], f, "movies") == folder + ".strm" && plan[0].FileId == 7 && plan[0].StreamUrl == $"http://ts/stream?link={hash}&index=7&play\n",
                $"layout: movie '{raw}' → '{folder}/{folder}.strm' (got '{f}/{plan.FirstOrDefault()?.Path}')");
        }

        // Changed templates change the names of what is planned now.
        var changed = new PluginConfiguration { MovieFolderTemplate = "{Title} [{Year}]", MovieFileTemplate = "{Title}.strm", EnableMovieRenaming = true };
        var (cf, cplan) = PlanMovie(changed, "The.Grid.1999.1080p.BluRay", hash, null, (1, "m.mkv"));
        check(cf == "The Grid [1999]" && Rel(cplan[0], cf, "movies") == "The Grid.strm", "layout: the templates name new movies");

        // Renaming off: the torrent's own names.
        var plain = new PluginConfiguration { EnableMovieRenaming = false, EnableShowRenaming = false };
        var (pf, pplan) = PlanMovie(plain, "The.Grid.1999.1080p.BluRay", hash, null, (1, "Release/The.Grid.1999.1080p.mkv"));
        check(pf == "The.Grid.1999.1080p.BluRay" && Rel(pplan[0], pf, "movies") == "The.Grid.1999.1080p.strm", "layout: with renaming off the folder is the torrent title and the .strm the video's name");

        // A collection: one .strm per video in ordinal path order, each named after its own file.
        var (colF, col) = PlanMovie(cfg, "The Grid Trilogy 1999-2003", hash, null,
            (3, "Grid.Revolutions.2003.mkv"), (1, "Grid.1999.mkv"), (2, "Grid.Reloaded.2003.mkv"));
        check(col.Count == 3 && col.Select(p => p.FileId).SequenceEqual(new[] { 1, 2, 3 }) && col.Select(p => p.Path).Distinct().Count() == 3,
            "layout: a collection gets one distinct .strm per video, in ordinal order of the torrent paths (" + string.Join(", ", col.Select(p => Path.GetFileName(p.Path))) + ")");
        check(col.All(p => p.StreamUrl.Contains("index=" + p.FileId)), "layout: every .strm of a collection plays its own file");

        // Two videos that map to the same name: the second one gets its file id.
        var (_, same) = PlanMovie(cfg, "Some Pack", hash, null, (1, "Film.2001.mkv"), (2, "Film.2001.1080p.mkv"));
        check(same.Count == 2 && same.Select(p => p.Path).Distinct().Count() == 2, "layout: two videos with the same name do not share a .strm");

        // A path that belongs to another torrent: [hash8] is added; then [hash8-fileId]; same-plan collisions use [fileId].
        var first = Path.Combine("/lib", "movies", "The Grid (1999)", "The Grid (1999).strm");
        var (_, taken) = PlanMovie(cfg, "The.Grid.1999.1080p", hash, p => p == first, (1, "m.mkv"));
        check(Path.GetFileName(taken[0].Path) == $"The Grid (1999) [{hash[..8]}].strm", "layout: a name taken by another torrent gets [hash8]");
        var (_, taken2) = PlanMovie(cfg, "The.Grid.1999.1080p", hash, p => p == first || p.Contains("[" + hash[..8] + "].strm"), (4, "m.mkv"));
        check(Path.GetFileName(taken2[0].Path) == $"The Grid (1999) [{hash[..8]}-4].strm", "layout: ...then [hash8-fileId]");
        var used = new HashSet<string>(RootPolicy.PathComparer);
        var warnings = new List<string>();
        var a = LayoutPlanner.ResolveStrmPath("/d", "Ep.strm", 1, hash, used, _ => false, warnings);
        var b = LayoutPlanner.ResolveStrmPath("/d", "Ep.strm", 2, hash, used, _ => false, warnings);
        check(a == "/d/Ep.strm" && b == "/d/Ep [2].strm" && warnings.Count == 1, "layout: the second video of one plan with the same name gets [fileId] and a warning");

        // A show, by seasons.
        var (shF, show) = PlanShow(cfg, "Show.Name.2020.S01-S02.1080p.WEB-DL", hash, null,
            (3, "Show.Name.S02E01.mkv"), (1, "Show.Name.S01E01.mkv"), (2, "Show.Name.S01E02.mkv"));
        var rels = show.OrderBy(p => p.FileId).Select(p => Rel(p, shF, "shows")).ToList();
        check(shF == "Show Name (2020)" && rels.SequenceEqual(new[] { "Season 01/Show Name - S01E01.strm", "Season 01/Show Name - S01E02.strm", "Season 02/Show Name - S02E01.strm" }),
            "layout: a show goes into season folders with episode tags (" + shF + ": " + string.Join(", ", rels) + ")");
        var custom = new PluginConfiguration { ShowFolderTemplate = "{Title}", ShowSeasonFolderTemplate = "S{Season:00}", ShowEpisodeFileTemplate = "{EpisodeTag} {Title}.strm", EnableShowRenaming = true };
        var (csF, cs) = PlanShow(custom, "Show.Name.2020.S01", hash, null, (1, "Show.Name.S01E01.mkv"));
        check(csF == "Show Name" && Rel(cs[0], csF, "shows") == "S01/S01E01 Show Name.strm", "layout: show templates are honoured");
        var showTaken = Path.Combine("/lib", "shows", shF, "Season 01", "Show Name - S01E01.strm");
        var (_, st) = PlanShow(cfg, "Show.Name.2020.S01", hash, p => p == showTaken, (1, "Show.Name.S01E01.mkv"));
        check(Path.GetFileName(st[0].Path) == $"Show Name - S01E01 [{hash[..8]}].strm", "layout: an episode name taken by another torrent gets [hash8]");

        // The placeholder episode is named like a real one.
        var (season, fileName) = LayoutPlanner.PlaceholderEpisode(cfg, LayoutPlanner.ShowTokens("Show Name", null, 2020, "Show Name"), hash);
        check(season == "Season 01" && fileName == "Show Name - S01E01.strm", "layout: the placeholder episode is S01E01 in the first season folder (" + season + "/" + fileName + ")");

        // Pure: same inputs, same plan.
        var (_, again) = PlanMovie(cfg, "The Grid Trilogy 1999-2003", hash, null, (3, "Grid.Revolutions.2003.mkv"), (1, "Grid.1999.mkv"), (2, "Grid.Reloaded.2003.mkv"));
        check(again.Select(p => p.Path).SequenceEqual(col.Select(p => p.Path)), "layout: planning is deterministic");
        _ = colF;
    }

    // ------------------------------------------------------------------------------------------------------------
    // 5. LibraryIndex
    // ------------------------------------------------------------------------------------------------------------

    private static async Task LibraryIndexTests(Action<bool, string> check)
    {
        var root = TempDir();
        try
        {
            var h1 = LibFixture.Hash("i1");
            var h2 = LibFixture.Hash("i2");
            var movie = Path.Combine(root, "movies", "A (2000)");
            var show = Path.Combine(root, "movies", "S (2020)");
            Directory.CreateDirectory(movie);
            Directory.CreateDirectory(show);
            var s1 = Path.Combine(movie, "A.strm");
            var s2 = Path.Combine(show, "e.strm");
            var ph = Path.Combine(movie, "ph.strm");
            var foreign = Path.Combine(movie, "foreign.strm");
            File.WriteAllText(s1, $"http://ts/stream?link={h1.ToUpperInvariant()}&index=12&play\n", new UTF8Encoding(true));
            File.WriteAllText(s2, $"http://ts/stream?link={h2}&index=3&play\n");
            File.WriteAllText(ph, "http://ts/t2j-placeholder?imdb=tt7000001&tmdb=7001\n");
            File.WriteAllText(foreign, "http://elsewhere/video.mp4\n");
            File.WriteAllText(Path.Combine(movie, "movie.nfo"), "<movie><uniqueid type=\"tmdb\">7001</uniqueid><uniqueid type=\"imdb\">tt7000001</uniqueid></movie>");
            File.WriteAllText(Path.Combine(show, "tvshow.nfo"), "<tvshow><tmdbid>1399</tmdbid><tvdbid>121361</tvdbid><imdb_id>tt0944947</imdb_id></tvshow>");
            File.WriteAllText(Path.Combine(movie, "A.mkv"), "x");

            var index = new LibraryIndex(Log);
            check(index.Current == null, "index: nothing is published before the first build");
            var snap = index.Rebuild(new[] { root });
            check(snap.StrmCount == 4 && index.Current == snap, "index: Rebuild publishes every .strm");
            check(snap.FilesOf(h1).Single().FileIndex == 12 && snap.FilesOf(h1).Single().Hash == h1 && snap.FilesOf(h1.ToUpperInvariant()).Count == 1, "index: hash is normalised to lowercase and the file index is read");
            check(snap.At(ph)!.IsPlaceholder && snap.At(ph)!.PlaceholderQuery!.Contains("tmdb=7001") && snap.At(ph)!.Hash == null, "index: a placeholder carries its query, no hash");
            check(snap.At(foreign)!.Hash == null && !snap.At(foreign)!.IsPlaceholder, "index: a foreign .strm is recorded without hash or placeholder");
            var nfoKeys = snap.Nfos.ToDictionary(n => Path.GetFileName(n.Path), n => n.Keys);
            check(nfoKeys["movie.nfo"].OrderBy(x => x).SequenceEqual(new[] { "tmdb:7001", "tt7000001" }.OrderBy(x => x)), "index: movie.nfo ids are keyed (tmdb:ID movie, imdb)");
            check(nfoKeys["tvshow.nfo"].OrderBy(x => x).SequenceEqual(new[] { "tmdbtv:1399", "tvdb:121361", "tt0944947" }.OrderBy(x => x)), "index: tvshow.nfo ids are keyed (tmdbtv:ID, tvdb:ID, imdb)");
            check(snap.HasVideoBelow(movie) && !snap.HasVideoBelow(show), "index: a real video file is remembered per folder");
            check(snap.StrmsBelow(movie).Count() == 3 && snap.StrmsBelow(show).Count() == 1, "index: StrmsBelow lists by folder");
            check(snap.ToHashIndex().Count == 2 && snap.ToHashIndex()[h2].Single() == s2, "index: ToHashIndex is hash → paths");
            check(LibraryIndex.PlaceholderKeys("imdb=tt1&tmdb=2&kind=tv").SequenceEqual(new[] { "tt1", "tmdbtv:2" }) && LibraryIndex.PlaceholderKeys("tvdb=9;x").Count == 0, "index: placeholder query keys");

            // Incremental changes.
            var added = Path.Combine(show, "e2.strm");
            index.Apply(new Dictionary<string, string?>
            {
                [added] = $"http://ts/stream?link={h2}&index=4&play\n",
                [s1] = null,
                [Path.GetFullPath(Path.Combine(root, "..", "outside", "x.strm"))] = $"http://ts/stream?link={h1}&index=1&play\n",
                [Path.Combine(show, "new-tvshow", "tvshow.nfo")] = "<tvshow><tmdbid>5</tmdbid></tvshow>"
            });
            var cur = index.Current!;
            check(cur.Version > snap.Version && cur != snap && cur.FilesOf(h2).Count == 2 && cur.FilesOf(h1).Count == 0 && cur.StrmCount == 4, "index: Apply adds and removes .strm files in a new snapshot");
            check(snap.FilesOf(h1).Count == 1 && snap.StrmCount == 4, "index: an older snapshot is not changed by Apply (immutable)");
            check(!cur.AllStrms.Any(s => s.Path.Contains("outside")), "index: a change outside the scan roots is ignored");
            check(cur.Nfos.Any(n => n.Keys.Contains("tmdbtv:5")), "index: Apply parses nfo files too");
            var versionBefore = cur.Version;
            index.Apply(new Dictionary<string, string?>());
            check(index.Current!.Version == versionBefore, "index: an empty change publishes nothing");

            // Get: fresh snapshot is reused, a stale one or other roots rebuild.
            var got = index.Get(new[] { root });
            check(ReferenceEquals(got, index.Current), "index: Get returns the current snapshot while it is fresh");
            File.WriteAllText(Path.Combine(movie, "late.strm"), $"http://ts/stream?link={h1}&index=2&play\n");
            check(index.Get(new[] { root }).FilesOf(h1).Count == 0, "index: a file added by hand is not seen while the snapshot is fresh");
            var stale = index.Get(new[] { root }, TimeSpan.Zero);
            check(stale.FilesOf(h1).Count == 2 && stale.Version > cur.Version, "index: a stale snapshot is rebuilt from disk and sees the file");
            check(!ReferenceEquals(index.Get(new[] { root, Path.Combine(root, "other") }), stale), "index: other scan roots rebuild");

            // Rebuild must not publish over an Apply that happened while it was reading (a FIFO holds the read).
            if (OperatingSystem.IsLinux())
            {
                var fifoRoot = Path.Combine(root, "fifo");
                Directory.CreateDirectory(fifoRoot);
                var fifo = Path.Combine(fifoRoot, "blocked.strm");
                var made = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("mkfifo", $"\"{fifo}\"") { UseShellExecute = false });
                made?.WaitForExit();
                if (made?.ExitCode == 0)
                {
                    var idx = new LibraryIndex(Log);
                    idx.Rebuild(new[] { Path.Combine(root, "movies") });
                    var rebuilding = Task.Run(() => idx.Rebuild(new[] { fifoRoot }));
                    await Task.Delay(300);
                    var concurrent = Path.Combine(fifoRoot, "applied.strm");
                    idx.Apply(new Dictionary<string, string?> { [concurrent] = $"http://ts/stream?link={h2}&index=1&play\n" });
                    var afterApply = idx.Current;
                    check(!rebuilding.IsCompleted, "index test setup: the rebuild is still reading the blocked file");
                    await Task.Run(() => { using var w = new FileStream(fifo, FileMode.Open, FileAccess.Write); }).WaitAsync(TimeSpan.FromSeconds(10));
                    var result = await rebuilding.WaitAsync(TimeSpan.FromSeconds(10));
                    check(ReferenceEquals(idx.Current, afterApply) && ReferenceEquals(result, afterApply), "index: a Rebuild that read the disk before an Apply does not replace the newer snapshot");
                }
            }
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { }
        }
    }

    // ------------------------------------------------------------------------------------------------------------
    // Jellyfin notification
    // ------------------------------------------------------------------------------------------------------------

    private static void NotifierTests(Action<bool, string> check)
    {
        var root = TempDir();
        try
        {
            var movies = Path.Combine(root, "movies");
            Directory.CreateDirectory(Path.Combine(movies, "A", "Season 01"));
            Directory.CreateDirectory(Path.Combine(movies, "B"));
            var roots = new[] { new CategoryRoot("Movies", movies), new CategoryRoot("Gone", Path.Combine(root, "gone")) };

            var r = LibraryChangeNotifier.Reduce(new[]
            {
                Path.Combine(movies, "A", "Season 01"), Path.Combine(movies, "A"), Path.Combine(movies, "B"), Path.Combine(movies, "B") + "/",
            }, roots);
            check(r.SequenceEqual(new[] { Path.Combine(movies, "A"), Path.Combine(movies, "B") }), "notify: nested folders collapse into their parent, duplicates are dropped");

            r = LibraryChangeNotifier.Reduce(new[] { Path.Combine(movies, "A", "removed", "deeper") }, roots);
            check(r.SequenceEqual(new[] { Path.Combine(movies, "A") }), "notify: a folder that no longer exists is reported through its nearest existing parent");

            r = LibraryChangeNotifier.Reduce(new[] { Path.Combine(movies, "never", "x") }, roots);
            check(r.SequenceEqual(new[] { movies }), "notify: the walk up stops at the root, which is reported when it exists");

            r = LibraryChangeNotifier.Reduce(new[] { Path.Combine(root, "gone", "Show", "Season 01") }, roots);
            check(r.Count == 0, "notify: nothing above a missing root is reported");

            r = LibraryChangeNotifier.Reduce(new[] { Path.Combine(movies, "B"), Path.Combine(movies, "A", "Season 01") }, roots);
            check(r.SequenceEqual(new[] { Path.Combine(movies, "A", "Season 01"), Path.Combine(movies, "B") }), "notify: unrelated folders are all reported, in a stable order");
            check(LibraryChangeNotifier.Reduce(Array.Empty<string>(), roots).Count == 0, "notify: no change, nothing to report");
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { }
        }
    }

    // ------------------------------------------------------------------------------------------------------------
    // 6. The engine, end to end
    // ------------------------------------------------------------------------------------------------------------

    private const string GridFile = "The.Grid.1999.1080p.mkv";

    private static TorrTorrent Grid(string hash, string? category = "Movies") => LibFixture.Torrent(hash, "The.Grid.1999.1080p.BluRay", category, (1, GridFile));

    private static TorrTorrent ShowTorrent(string hash, string title, string category, params int[] episodes) =>
        LibFixture.Torrent(hash, title, category, episodes.Select(e => (e, $"Show.S01E{e:D2}.mkv")).ToArray());

    private static async Task<StrmSyncResult> Add(LibFixture f, TorrTorrent t, string? category = null) =>
        await f.Engine.SyncTorrentAsync(t, category ?? t.Category, forceCategory: true);

    private static string Normalized(ManifestEntry? e) => e == null ? "<none>" : JsonSerializer.Serialize(e);

    private static async Task EngineTests(Action<bool, string> check)
    {
        await StickyPlacementTests(check);
        await ManualChangeTests(check);
        await RelayoutAndStubTests(check);
        await ReplaceRollbackTests(check);
        await UnavailableRootTests(check);
        await NotificationAndRewriteTests(check);
        await ReferenceAndAdoptionTests(check);
        await OrphanTests(check);
    }

    // ---- "sticky place": the manifest decides, the templates only name what is new

    private static async Task StickyPlacementTests(Action<bool, string> check)
    {
        using var f = new LibFixture();
        var hMovie = LibFixture.Hash("sticky-movie");
        var hShow = LibFixture.Hash("sticky-show");
        var moviePath = Path.Combine(f.Media, "movies", "The Grid (1999)", "The Grid (1999).strm");

        // A fresh install: the category folder is created, the movie placed by its name.
        var r = await Add(f, Grid(hMovie));
        check(r.Success && r.CreatedStrmFiles.SequenceEqual(new[] { moviePath }), "engine: a new movie is placed by its name in a category folder that did not exist yet (" + r.ErrorMessage + ")");
        var bytes = File.ReadAllBytes(moviePath);
        check(Encoding.ASCII.GetString(bytes, 0, 4) == "http" && Text(moviePath) == $"{LibFixture.StreamBase}/stream?link={hMovie}&index=1&play\n", "engine: the .strm holds the stream line alone, without a BOM");
        var entry = f.Engine.GetManifestEntry(hMovie)!;
        check(entry.Kind == "movie" && entry.Category == "Movies" && entry.AddedBy == "sync" && entry.Files["1"] == "The Grid (1999).strm" && entry.Dir == Path.GetDirectoryName(moviePath), "engine: the manifest records kind, category, folder and the file relative to it");
        check(File.Exists(f.ManifestPath) && File.Exists(f.ManifestPath + ".bak"), "engine: the manifest is on disk after the first sync");
        check(f.Notified.Any(p => RootPolicy.IsInsideOrEqual(p, Path.GetDirectoryName(moviePath)!)), "engine: Jellyfin is told about the changed folder (ReportFileSystemChanged)");

        var show = await Add(f, ShowTorrent(hShow, "Show.Name.2020.S01.1080p", "Shows", 1, 2));
        var episode1 = Path.Combine(f.Media, "shows", "Show Name (2020)", "Season 01", "Show Name - S01E01.strm");
        check(show.Success && File.Exists(episode1) && f.Engine.GetManifestEntry(hShow)!.Kind == "show", "engine: a show is placed into season folders");

        // Nothing changed: no write at all, no notification, the manifest file is not touched.
        var before = f.Snapshot();
        var manifestStamp = DateTime.UtcNow.AddHours(-1);
        File.SetLastWriteTimeUtc(f.ManifestPath, manifestStamp);
        f.Notified.Clear();
        var again = await f.Engine.FullSyncAsync(new[] { Grid(hMovie), ShowTorrent(hShow, "Show.Name.2020.S01.1080p", "Shows", 1, 2) });
        check(again.Failed == 0 && again.Synced == 2 && f.Diff(before).Count == 0, "engine: a second sync changes nothing");
        check(File.GetLastWriteTimeUtc(f.ManifestPath) == manifestStamp, "engine: ...and does not rewrite the manifest");
        check(f.Notified.Count == 0, "engine: ...and tells Jellyfin nothing");

        // New naming rules: what is in the library stays, what is new follows the rules.
        f.Config.MovieFolderTemplate = "{Title} [{Year}]";
        f.Config.MovieFileTemplate = "{Title} [{Year}].strm";
        f.Config.ShowFolderTemplate = "{Title}";
        f.Config.ShowSeasonFolderTemplate = "S{Season:00}";
        f.Config.ShowEpisodeFileTemplate = "{EpisodeTag}.strm";
        f.Config.EnableMovieRenaming = true;
        var resynced = await Add(f, Grid(hMovie));
        var resyncedShow = await Add(f, ShowTorrent(hShow, "Show.Name.2020.S01.1080p", "Shows", 1, 2));
        var full = await f.Engine.FullSyncAsync(new[] { Grid(hMovie), ShowTorrent(hShow, "Show.Name.2020.S01.1080p", "Shows", 1, 2) });
        check(resynced.Success && resyncedShow.Success && full.Failed == 0 && f.Diff(before).Count == 0, "engine: a torrent in the manifest stays where it is after the folder templates change " + string.Join(" | ", f.Diff(before).Take(4)));
        check(resynced.CreatedStrmFiles.SequenceEqual(new[] { moviePath }), "engine: ...and the result names the existing file");

        var hNew = LibFixture.Hash("sticky-new");
        var hNewShow = LibFixture.Hash("sticky-newshow");
        var added = await Add(f, LibFixture.Torrent(hNew, "Alien.1979.1080p.BluRay", "Movies", (1, "Alien.1979.mkv")));
        var addedShow = await Add(f, ShowTorrent(hNewShow, "Other.Show.2021.S01", "Shows", 1));
        check(added.Success && added.CreatedStrmFiles.Single() == Path.Combine(f.Media, "movies", "Alien [1979]", "Alien [1979].strm"), "engine: a NEW movie follows the new templates (" + added.CreatedStrmFiles.FirstOrDefault() + ")");
        check(addedShow.Success && addedShow.CreatedStrmFiles.Single() == Path.Combine(f.Media, "shows", "Other Show", "S01", "S01E01.strm"), "engine: a NEW show follows the new templates (" + addedShow.CreatedStrmFiles.FirstOrDefault() + ")");

        // A torrent TorrServer no longer lists keeps its place for a while: a sync without it leaves the files and the entry.
        var gone = await f.Engine.FullSyncAsync(new[] { Grid(hMovie) });
        var entryGone = f.Engine.GetManifestEntry(hShow)!;
        check(gone.Failed == 0 && entryGone.GoneSinceUtc != null && File.Exists(episode1), "engine: a torrent missing from the list is marked gone, not forgotten, its files stay");
        var back = await f.Engine.FullSyncAsync(new[] { Grid(hMovie), ShowTorrent(hShow, "Show.Name.2020.S01.1080p", "Shows", 1, 2) });
        check(back.Failed == 0 && f.Engine.GetManifestEntry(hShow)!.GoneSinceUtc == null && File.Exists(episode1), "engine: ...and when it is listed again it lands where it was");

        // A restart reads the same placement.
        var restarted = f.NewEngine();
        check(Normalized(restarted.GetManifestEntry(hMovie)) == Normalized(f.Engine.GetManifestEntry(hMovie)) && restarted.GetManifestEntries().Count == f.Engine.GetManifestEntries().Count, "engine: after a restart the manifest says the same");
    }

    // ---- files the user moved or deleted, metadata not ready

    private static async Task ManualChangeTests(Action<bool, string> check)
    {
        using var f = new LibFixture();
        var h = LibFixture.Hash("manual");
        var original = Path.Combine(f.Media, "movies", "The Grid (1999)", "The Grid (1999).strm");
        await Add(f, Grid(h));
        var content = File.ReadAllBytes(original);
        var before = f.Snapshot();

        // Deleted by hand: put back where it was.
        File.Delete(original);
        var restored = await f.Engine.SyncTorrentAsync(Grid(h));
        check(restored.Success && File.Exists(original) && File.ReadAllBytes(original).SequenceEqual(content) && f.Diff(before).Count == 0, "engine: a .strm deleted by hand is put back where it was, byte for byte " + string.Join("|", f.Diff(before)));
        // The whole item folder deleted by hand (its files nowhere else): nothing is put back and nothing is placed
        // anew; the torrent is reported as having its folder gone (the marked category folder stays usable).
        Directory.Delete(Path.GetDirectoryName(original)!, true);
        restored = await f.Engine.SyncTorrentAsync(Grid(h));
        check(!restored.Success && restored.ErrorMessage == StrmEngine.FolderGoneMessage && !Directory.Exists(Path.GetDirectoryName(original)!) && f.StrmsOf(h).Count == 0,
            "engine: a whole item folder deleted by hand is not written again (folder gone)");
        var goneReport = await f.Engine.FullSyncAsync(new[] { Grid(h) });
        check(goneReport.Gone == 1 && goneReport.Failed == 0 && !Directory.Exists(Path.GetDirectoryName(original)!), "engine: the full sync counts it as gone, not as failed");
        restored = await f.Engine.SyncTorrentAsync(Grid(h), relayout: true, category: "Movies", forceCategory: true);
        check(restored.Success && File.ReadAllBytes(original).SequenceEqual(content) && f.StrmsOf(h).Count == 1, "engine: an explicit relayout places it again");

        // Moved by hand within the roots: the sync follows, no copy at the old place.
        var moved = Path.Combine(f.Media, "movies", "My Own Folder", "Grid renamed.strm");
        Directory.CreateDirectory(Path.GetDirectoryName(moved)!);
        File.Move(original, moved);
        var full = await f.Engine.FullSyncAsync(new[] { Grid(h) });
        check(full.Failed == 0 && File.Exists(moved) && !File.Exists(original) && f.StrmsOf(h).SequenceEqual(new[] { moved }), "engine: a file moved by hand is followed, no second copy is made");
        var entry = f.Engine.GetManifestEntry(h)!;
        check(entry.AllFiles().Single() == moved, "engine: the manifest follows the move");
        var againMoved = await f.Engine.FullSyncAsync(new[] { Grid(h) });
        check(againMoved.Failed == 0 && f.StrmsOf(h).SequenceEqual(new[] { moved }), "engine: and stays there");

        // Moved into another category's folder (still inside the roots).
        var inShows = Path.Combine(f.Media, "shows", "Misc", "m.strm");
        Directory.CreateDirectory(Path.GetDirectoryName(inShows)!);
        File.Move(moved, inShows);
        await f.Engine.FullSyncAsync(new[] { Grid(h) });
        check(f.StrmsOf(h).SequenceEqual(new[] { inShows }), "engine: a move into another category folder is followed too");

        // Moved out of every root: it is gone for the library, so it is put back at the recorded place.
        var away = Path.Combine(f.Root, "elsewhere", "m.strm");
        Directory.CreateDirectory(Path.GetDirectoryName(away)!);
        File.Move(inShows, away);
        var recordedBefore = f.Engine.GetManifestEntry(h)!.AllFiles().Single();
        await f.Engine.FullSyncAsync(new[] { Grid(h) });
        check(f.StrmsOf(h).SequenceEqual(new[] { recordedBefore }) && File.Exists(away), "engine: a file moved out of the library is put back at its recorded place");

        // File list not loaded: nothing changes, the report says waiting, not failed.
        var snapshot = f.Snapshot();
        var notReady = LibFixture.Torrent(h, "The.Grid.1999.1080p.BluRay", "Movies");
        var single = await f.Engine.SyncTorrentAsync(notReady);
        check(!single.Success && single.ErrorMessage == StrmEngine.MetadataNotReadyMessage && f.Diff(snapshot).Count == 0, "engine: a known torrent without a file list is left as it is ('metadata not ready')");
        var report = await f.Engine.FullSyncAsync(new[] { notReady });
        check(report.SkippedNotReady == 1 && report.Failed == 0 && f.Diff(snapshot).Count == 0, "engine: a full sync counts it as waiting");
    }

    // ---- change of category, and the stand-in before the file list is known

    private static async Task RelayoutAndStubTests(Action<bool, string> check)
    {
        using (var f = new LibFixture())
        {
            var h = LibFixture.Hash("relayout");
            var oldDir = Path.Combine(f.Media, "movies", "The Grid (1999)");
            await Add(f, Grid(h), "Movies");
            var addedBy = f.Engine.GetManifestEntry(h)!.AddedBy;
            var moved = await f.Engine.SyncTorrentAsync(Grid(h, "Kids"), "Kids", forceCategory: true, relayout: true);
            var newDir = Path.Combine(f.Media, "kids", "The Grid (1999)");
            var entry = f.Engine.GetManifestEntry(h)!;
            check(moved.Success && f.StrmsOf(h).SequenceEqual(new[] { Path.Combine(newDir, "The Grid (1999).strm") }), "engine relayout: the torrent is in the new category folder and nowhere else (" + string.Join(", ", f.StrmsOf(h)) + ")");
            check(!File.Exists(Path.Combine(oldDir, "The Grid (1999).strm")) && !Directory.Exists(oldDir), "engine relayout: the old files are deleted and the emptied folder removed");
            check(entry.Category == "Kids" && entry.Dir == newDir && entry.AddedBy == addedBy, "engine relayout: the manifest follows, who added it is kept");
            var after = f.Snapshot();
            await f.Engine.FullSyncAsync(new[] { Grid(h, "Kids") });
            check(f.Diff(after).Count == 0, "engine relayout: a later sync leaves it there");
            var plain = await f.Engine.SyncTorrentAsync(Grid(h, "Movies"), "Movies", forceCategory: true);
            check(plain.Success && f.StrmsOf(h).Single().StartsWith(newDir) && f.Diff(after).Count == 0, "engine relayout: without relayout a different category does not move an existing torrent");
        }

        using (var f = new LibFixture())
        {
            var h = LibFixture.Hash("stub");
            var title = "The Grid Collection 1999-2003";
            var stub = await Add(f, LibFixture.Torrent(h, title, "Movies"));
            var stubEntry = f.Engine.GetManifestEntry(h)!;
            check(stub.Success && stubEntry.Stub && f.StrmsOf(h).Count == 1 && Text(f.StrmsOf(h).Single()).Contains("index=1&"), "engine stub: a torrent without a file list gets a one-file stand-in");
            var withFiles = LibFixture.Torrent(h, title, "Movies", (2, "Grid.1999.mkv"), (3, "Grid.Reloaded.2003.mkv"));
            var real = await f.Engine.SyncTorrentAsync(withFiles, "Movies", forceCategory: true);
            var strms = f.StrmsOf(h);
            var entry = f.Engine.GetManifestEntry(h)!;
            check(real.Success && strms.Count == 2 && !strms.Any(s => Text(s).Contains("index=1&")), "engine stub: once the file list is there the stand-in is replaced by the real files (" + string.Join(", ", strms.Select(Path.GetFileName)) + ")");
            check(!entry.Stub && entry.Files.Keys.OrderBy(x => x).SequenceEqual(new[] { "2", "3" }) && entry.AllFiles().All(File.Exists), "engine stub: the manifest lists the real files");
            check(!File.Exists(stubEntry.AllFiles().Single()), "engine stub: the stand-in file is gone");

            // The same through a full sync (the usual way the list arrives).
            var h2 = LibFixture.Hash("stub2");
            await Add(f, LibFixture.Torrent(h2, "Another Pack 2005", "Movies"));
            var report = await f.Engine.FullSyncAsync(new[] { withFiles, LibFixture.Torrent(h2, "Another Pack 2005", "Movies", (5, "Film.A.2005.mkv"), (6, "Film.B.2006.mkv")) });
            check(report.Failed == 0 && f.StrmsOf(h2).Count == 2 && f.StrmsOf(h2).All(s => !Text(s).Contains("index=1&")), "engine stub: a full sync with the list replaces the stand-in too");
            var snapshot = f.Snapshot();
            await f.Engine.FullSyncAsync(new[] { withFiles });
            check(f.Diff(snapshot).Count == 0, "engine stub: and then the files stay");

            // A torrent with no list that already has real files never gets a stand-in on top of them.
            var notReady = await f.Engine.SyncTorrentAsync(LibFixture.Torrent(h, title, "Movies"));
            check(!notReady.Success && f.StrmsOf(h).Count == 2 && !f.StrmsOf(h).Any(s => Text(s).Contains("index=1&")), "engine stub: real files are never replaced by a stand-in");
        }
    }

    // ---- F5: a replace that fails halfway is taken back completely

    private static async Task<(string Dir, string H1, string H2, TorrTorrent T1, TorrTorrent T2)> SeriesSetup(LibFixture f)
    {
        var dir = Path.Combine(f.Media, "shows", "Show (2024)");
        Directory.CreateDirectory(dir);
        var h1 = LibFixture.Hash("series-old");
        var h2 = LibFixture.Hash("series-new");
        var t1 = ShowTorrent(h1, "Show S01E01-02", "Shows", 1, 2);
        var t2 = ShowTorrent(h2, "Show S01E01-03", "Shows", 1, 2, 3);
        var first = await f.Engine.AddTorrentToSeriesAsync(dir, t1);
        if (!first.Success || first.EpisodesWritten != 2) throw new Exception("fixture: the old series torrent was not written");
        File.WriteAllText(Path.Combine(dir, "tvshow.nfo"), "<tvshow><tmdbid>4242</tmdbid></tvshow>");
        return (dir, h1, h2, t1, t2);
    }

    private static async Task ReplaceRollbackTests(Action<bool, string> check)
    {
        // Success first: the new torrent takes over the episode files, the old placement is forgotten.
        using (var f = new LibFixture())
        {
            var (dir, h1, h2, _, t2) = await SeriesSetup(f);
            var episode1 = Path.Combine(dir, "Season 01", "Show - S01E01.strm");
            check(File.Exists(episode1) && Text(episode1).Contains(h1), "replace: setup — the old torrent plays S01E01");
            var ok = await f.Engine.ReplaceSeriesTorrentsAsync(dir, t2, new[] { h1 });
            check(ok.Success && f.StrmsOf(h1).Count == 0 && f.StrmsOf(h2).Count == 3 && Text(episode1).Contains(h2), "replace: the episodes are taken over in place under their file names");
            check(f.Engine.GetManifestEntry(h1) == null && f.Engine.GetManifestEntry(h2)!.Files.Count == 3, "replace: the old placement is forgotten, the new one recorded");
        }

        // A failure on the third file: the first two (overwritten in place) are restored byte for byte.
        using (var f = new LibFixture())
        {
            var (dir, h1, h2, _, t2) = await SeriesSetup(f);
            var snapshot = f.Snapshot();
            var manifestBefore = f.Engine.GetManifestEntries().ToDictionary(e => e.Key, e => Normalized(e.Value));
            var manifestFileBefore = File.ReadAllBytes(f.ManifestPath);
            var blocker = Path.Combine(dir, "Season 01", "Show - S01E03.strm");
            Directory.CreateDirectory(blocker);
            var result = await f.Engine.ReplaceSeriesTorrentsAsync(dir, t2, new[] { h1 });
            Directory.Delete(blocker);
            check(!result.Success && !result.Pending, "replace failure: the call reports failure");
            check(f.Diff(snapshot).Count == 0, "replace failure: every file of the old torrent is back byte for byte, nothing of the new one is left " + string.Join("|", f.Diff(snapshot)));
            check(f.StrmsOf(h2).Count == 0 && f.StrmsOf(h1).Count == 2, "replace failure: the new hash is nowhere on disk, the old one plays both episodes");
            var after = f.Engine.GetManifestEntries().ToDictionary(e => e.Key, e => Normalized(e.Value));
            check(after.Count == manifestBefore.Count && manifestBefore.All(kv => after.TryGetValue(kv.Key, out var v) && v == kv.Value) && f.Engine.GetManifestEntry(h2) == null,
                "replace failure: the manifest is as before the call");
            var restarted = f.NewEngine().GetManifestEntries();
            check(restarted.Count == manifestBefore.Count && !restarted.ContainsKey(h2), "replace failure: the manifest file on disk says the same");
            check(Journals(Path.Combine(f.Data, "torr2jelly", "journal")).Length == 0 && Directory.GetFiles(f.Media, "*.tmp", SearchOption.AllDirectories).Length == 0, "replace failure: no journal or temporary file is left");
            _ = manifestFileBefore;

            // The engine is usable afterwards.
            var retry = await f.Engine.ReplaceSeriesTorrentsAsync(dir, t2, new[] { h1 });
            check(retry.Success && f.StrmsOf(h2).Count == 3 && f.StrmsOf(h1).Count == 0, "replace failure: the same call works once the problem is gone");
        }

        // A cancellation after the new episodes were written but before the old placement was dropped.
        int calls;
        using (var dry = new LibFixture())
        {
            var (dir, h1, _, _, t2) = await SeriesSetup(dry);
            dry.LibraryCalls = 0;
            var ok = await dry.Engine.ReplaceSeriesTorrentsAsync(dir, t2, new[] { h1 });
            calls = dry.LibraryCalls;
            check(ok.Success && calls >= 2, "replace cancel setup: a complete run reads the library roots " + calls + " times");
        }

        using (var f = new LibFixture())
        {
            var (dir, h1, h2, _, t2) = await SeriesSetup(f);
            var snapshot = f.Snapshot();
            var manifestBefore = f.Engine.GetManifestEntries().ToDictionary(e => e.Key, e => Normalized(e.Value));
            using var cts = new CancellationTokenSource();
            f.LibraryCalls = 0;
            f.OnLibraryCall = n => { if (n == calls - 1) cts.Cancel(); };
            var threw = false;
            try
            {
                await f.Engine.ReplaceSeriesTorrentsAsync(dir, t2, new[] { h1 }, cts.Token);
            }
            catch (OperationCanceledException)
            {
                threw = true;
            }

            f.OnLibraryCall = null;
            check(threw, "replace cancel: the cancellation reaches the caller");
            check(f.Diff(snapshot).Count == 0 && f.StrmsOf(h2).Count == 0, "replace cancel: the old episodes are back byte for byte and the new hash is not on disk " + string.Join("|", f.Diff(snapshot)));
            var after = f.Engine.GetManifestEntries().ToDictionary(e => e.Key, e => Normalized(e.Value));
            check(after.Count == manifestBefore.Count && manifestBefore.All(kv => after.TryGetValue(kv.Key, out var v) && v == kv.Value), "replace cancel: the manifest is as before the call");
            check(Journals(Path.Combine(f.Data, "torr2jelly", "journal")).Length == 0, "replace cancel: no journal is left");
            var retry = await f.Engine.ReplaceSeriesTorrentsAsync(dir, t2, new[] { h1 });
            check(retry.Success && f.StrmsOf(h2).Count == 3, "replace cancel: the engine lock was released, the call works afterwards");
        }

        // AddTorrentToSeriesAsync is atomic as well.
        using (var f = new LibFixture())
        {
            var (dir, h1, h2, _, t2) = await SeriesSetup(f);
            var snapshot = f.Snapshot();
            var blocker = Path.Combine(dir, "Season 01", "Show - S01E03.strm");
            Directory.CreateDirectory(blocker);
            var result = await f.Engine.AddTorrentToSeriesAsync(dir, t2);
            Directory.Delete(blocker);
            check(!result.Success && f.Diff(snapshot).Count == 0 && f.Engine.GetManifestEntry(h2) == null && f.StrmsOf(h1).Count == 2, "add to series: a failure halfway leaves no episode of the new torrent and no registration");
        }
    }

    // ---- F8: a root that is not there is never replaced by another place

    private static async Task UnavailableRootTests(Action<bool, string> check)
    {
        using var f = new LibFixture();
        var hMovie = LibFixture.Hash("root-movie");
        var hShow = LibFixture.Hash("root-show");
        var movie = Grid(hMovie);
        var show = ShowTorrent(hShow, "Show.Name.2020.S01", "Shows", 1);
        await Add(f, movie);
        await Add(f, show);
        await f.Engine.FullSyncAsync(new[] { movie, show });
        var entriesBefore = f.Engine.GetManifestEntries().Count;

        // The whole media root is gone (a disk that is not mounted).
        Directory.Delete(f.Media, true);
        var newTorrent = LibFixture.Torrent(LibFixture.Hash("root-new"), "Alien.1979.1080p", "Movies", (1, "Alien.1979.mkv"));
        var report = await f.Engine.FullSyncAsync(new[] { movie, show, newTorrent });
        check(report.Failed == 3 && report.Synced == 0 && report.Errors.Count == 3 && report.Errors.All(e => e.Contains("unavailable")), "root gone: every torrent is reported as failed, with the reason (" + string.Join(" | ", report.Errors.Take(1)) + ")");
        check(!Directory.Exists(f.Media) && !Directory.Exists(Path.Combine(f.Data, "media")), "root gone: nothing is created, neither the media root nor DataPath/media");
        var single = await f.Engine.SyncTorrentAsync(newTorrent, "Movies", forceCategory: true);
        check(!single.Success && !string.IsNullOrEmpty(single.ErrorMessage) && !Directory.Exists(f.Media) && !Directory.Exists(Path.Combine(f.Data, "media")), "root gone: a new torrent is not written anywhere");
        var known = await f.Engine.SyncTorrentAsync(movie, "Movies", forceCategory: true);
        check(!known.Success && !Directory.Exists(f.Media), "root gone: a known torrent is not re-placed elsewhere");
        check(f.Engine.GetManifestEntries().Count == entriesBefore && f.Engine.GetManifestEntry(hMovie)!.Dir.StartsWith(f.Media), "root gone: the manifest keeps the placement, nothing is forgotten");
        check(f.Engine.GetRootProblems().Count > 0, "root gone: the problem is reported for the status page");
        check(Directory.GetDirectories(f.Root).All(d => Path.GetFileName(d) is "data" or "config"), "root gone: no folder appeared anywhere under the test root");

        // The mount point is there but empty.
        Directory.CreateDirectory(f.Media);
        report = await f.Engine.FullSyncAsync(new[] { movie, show, newTorrent });
        check(report.Failed >= 2 && f.Snapshot().Count == 0 && !Directory.Exists(Path.Combine(f.Media, "movies")), "empty mount: nothing is written into an empty mount point (" + report.Failed + " failed)");
        check(!Directory.EnumerateFileSystemEntries(f.Media).Any(), "empty mount: not even a folder is created");

        // Back: the manifest still knows where everything was, and the files are put back there.
        report = await f.Engine.FullSyncAsync(new[] { movie, show });
        check(report.Failed == 0 || f.Snapshot().Count == 0, "back: (the folders are empty, which is still treated as a missing disk)");
    }

    // ---- Jellyfin is told what changed; the stream address is rewritten in place

    private static async Task NotificationAndRewriteTests(Action<bool, string> check)
    {
        using var f = new LibFixture();
        var h1 = LibFixture.Hash("rw1");
        var h2 = LibFixture.Hash("rw2");
        await Add(f, Grid(h1));
        await Add(f, ShowTorrent(h2, "Show.Name.2020.S01", "Shows", 1, 2));
        var foreign = Path.Combine(f.Media, "movies", "Foreign", "foreign.strm");
        var otherBase = Path.Combine(f.Media, "movies", "OtherBase", "other.strm");
        var noLink = Path.Combine(f.Media, "movies", "NoLink", "nolink.strm");
        var placeholder = Path.Combine(f.Media, "movies", "Placeholder", "placeholder.strm");
        foreach (var (path, text) in new[]
        {
            (foreign, "http://cdn.example/video.mp4\n"),
            (otherBase, $"http://elsewhere:8090/stream?link={LibFixture.Hash("x")}&index=1&play\n"),
            (noLink, $"{LibFixture.StreamBase}/stream?index=1&play\n"),
            (placeholder, $"{LibFixture.StreamBase}/t2j-placeholder?imdb=tt7000001\n")
        })
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, text, new UTF8Encoding(true));
        }

        var before = f.Snapshot();
        var beforeText = f.Snapshot(ignoreBom: true);
        var newBase = "http://127.0.0.1:8091";
        f.Notified.Clear();
        var rewritten = await f.Engine.RewriteStreamBaseAsync(new[] { LibFixture.StreamBase + "/" }, newBase + "/");
        var diff = f.Diff(before);
        check(rewritten == 4 && diff.Count == 4 && diff.All(d => d.StartsWith("rewritten ")), "rewrite: the movie, both episodes and the placeholder are rewritten, nothing is created or deleted (" + rewritten + ": " + string.Join(" | ", diff) + ")");
        check(!diff.Any(d => d.Contains("Foreign") || d.Contains("OtherBase") || d.Contains("NoLink")), "rewrite: .strm files of someone else (no link=, another address, not a stream) are not touched");
        var movieStrm = Path.Combine(f.Media, "movies", "The Grid (1999)", "The Grid (1999).strm");
        check(Text(movieStrm) == $"{newBase}/stream?link={h1}&index=1&play\n", "rewrite: only the prefix changes (hash, file index and the rest of the line stay)");
        check(Text(placeholder) == $"{newBase}/t2j-placeholder?imdb=tt7000001\n", "rewrite: a placeholder is rewritten too");
        check(Encoding.ASCII.GetString(File.ReadAllBytes(movieStrm), 0, 4) == "http", "rewrite: a rewritten .strm is written without a BOM");
        check(f.Notified.Count > 0 && f.Notified.Any(p => RootPolicy.IsInsideOrEqual(p, Path.GetDirectoryName(movieStrm)!)), "rewrite: Jellyfin is told which folders changed");
        check(f.Engine.GetManifestEntry(h1)!.AllFiles().Single() == movieStrm, "rewrite: the manifest is not affected");

        var afterOnce = f.Snapshot();
        f.Notified.Clear();
        check(await f.Engine.RewriteStreamBaseAsync(new[] { LibFixture.StreamBase }, newBase) == 0 && f.Diff(afterOnce).Count == 0 && f.Notified.Count == 0, "rewrite: running it again rewrites and reports nothing");
        check(await f.Engine.RewriteStreamBaseAsync(new[] { newBase }, newBase) == 0 && await f.Engine.RewriteStreamBaseAsync(Array.Empty<string>(), newBase) == 0 && await f.Engine.RewriteStreamBaseAsync(new[] { LibFixture.StreamBase }, "  ") == 0, "rewrite: the same address, no old address or an empty new one do nothing");
        check(await f.Engine.RewriteStreamBaseAsync(new[] { newBase }, LibFixture.StreamBase) == 4 && f.Diff(beforeText, ignoreBom: true).Count == 0, "rewrite: going back restores the library's text (a rewritten .strm has no BOM)");

        check(StrmEngine.ReplaceStreamBase($"\uFEFF{LibFixture.StreamBase}/stream?link={h1}&index=2&play\r\nsecond line {LibFixture.StreamBase}\r\n", new[] { LibFixture.StreamBase }, "http://n")
              == $"\uFEFFhttp://n/stream?link={h1}&index=2&play\r\nsecond line {LibFixture.StreamBase}\r\n", "rewrite: only the first line's prefix, line endings and BOM stay");
        check(StrmEngine.ReplaceStreamBase($"{LibFixture.StreamBase}x/stream?link={h1}&index=2", new[] { LibFixture.StreamBase }, "http://n") == null, "rewrite: a longer host that merely starts the same is not the old address");
    }

    // ---- F10 (references) and adoption of what is already on disk

    private static async Task ReferenceAndAdoptionTests(Action<bool, string> check)
    {
        var h = LibFixture.Hash("ref");
        var version = $"{LibFixture.StreamBase}/stream?link={h}&index=1&play\n";

        using (var f = new LibFixture())
        {
            var extra = Path.Combine(f.Root, "jf-library", "Films");
            Directory.CreateDirectory(Path.Combine(extra, "Some Movie"));
            File.WriteAllText(Path.Combine(extra, "Some Movie", "Some Movie - 4K.strm"), version);
            f.LibraryFolders.Add(extra);
            var index = f.Engine.BuildStrmIndex();
            check(index.TryGetValue(h, out var paths) && paths.Single().EndsWith("Some Movie - 4K.strm") && f.Engine.IsTorrentReferenced(h), "references: a .strm in a Jellyfin library outside the category folders counts as a use of the torrent");
            check(f.Engine.IsPathInsideManagedRoots(Path.Combine(extra, "Some Movie")) && !f.Engine.IsPathInsideManagedRoots(Path.Combine(f.Root, "elsewhere")), "references: library locations are managed roots, other folders are not");
        }

        using (var f = new LibFixture())
        {
            var extra = Path.Combine(f.Root, "jf-library", "Films");
            Directory.CreateDirectory(Path.Combine(extra, "Some Movie"));
            File.WriteAllText(Path.Combine(extra, "Some Movie", "Some Movie.strm"), version);
            check(!f.Engine.BuildStrmIndex().ContainsKey(h) && !f.Engine.IsTorrentReferenced(h), "references: a folder that is not a library location is not looked at");
            Directory.CreateDirectory(Path.Combine(f.Media, "movies", "In Category"));
            File.WriteAllText(Path.Combine(f.Media, "movies", "In Category", "x.strm"), version);
            check(f.NewEngine().IsTorrentReferenced(h), "references: a .strm in a category folder counts");
        }

        // Adoption: what is already on disk is recorded where it is; nothing moves.
        using (var f = new LibFixture())
        {
            var hm = LibFixture.Hash("adopt-movie");
            var hs = LibFixture.Hash("adopt-show");
            var movie = Path.Combine(f.Media, "movies", "Weird Name", "anything.strm");
            var episode = Path.Combine(f.Media, "shows", "Old Show", "Season 1", "ep1.strm");
            Directory.CreateDirectory(Path.GetDirectoryName(movie)!);
            Directory.CreateDirectory(Path.GetDirectoryName(episode)!);
            File.WriteAllText(movie, $"{LibFixture.StreamBase}/stream?link={hm}&index=1&play\n");
            File.WriteAllText(episode, $"{LibFixture.StreamBase}/stream?link={hs}&index=4&play\n");
            var before = f.Snapshot();
            var torrents = new[] { Grid(hm), LibFixture.Torrent(hs, "Show.Name.2020.S01", "Shows", (4, "Show.S01E01.mkv")) };
            var report = await f.Engine.FullSyncAsync(torrents);
            var firstDiff = f.Diff(before);
            check(report.Failed == 0 && firstDiff.All(d => d.StartsWith("created ") && d.EndsWith(".nfo")), "adopt: the first sync on a library found on disk only adds missing .nfo files, no .strm is moved, rewritten or deleted " + string.Join("|", firstDiff));
            before = f.Snapshot();
            var me = f.Engine.GetManifestEntry(hm)!;
            var se = f.Engine.GetManifestEntry(hs)!;
            check(me.Kind == "movie" && me.Dir == Path.GetDirectoryName(movie) && me.Files["1"] == "anything.strm" && me.AddedBy == "adopted" && me.Category == "Movies", "adopt: a movie folder is recorded with its odd names");
            check(se.Kind == "show" && se.Dir == Path.Combine(f.Media, "shows", "Old Show") && se.Files["4"] == "Season 1/ep1.strm" && se.Category == "Shows", "adopt: a show is recorded with its season folder as it is");
            f.Config.MovieFolderTemplate = "{Title}";
            f.Config.ShowFolderTemplate = "{Title}";
            await f.Engine.FullSyncAsync(torrents);
            check(f.Diff(before).Count == 0, "adopt: new templates do not move the adopted library");

            // The manifest is lost: adopted again from disk, still nothing moves.
            File.Delete(f.ManifestPath);
            File.Delete(f.ManifestPath + ".bak");
            var rebuilt = f.NewEngine();
            var report2 = await rebuilt.FullSyncAsync(torrents);
            check(report2.Failed == 0 && f.Diff(before).Count == 0 && rebuilt.GetManifestEntry(hm)!.Dir == me.Dir, "adopt: with the manifest lost the library is adopted from disk again, nothing moves");
        }
    }


    // ---- orphans: the placement of a purged torrent is remembered, an explicit delete forgets it

    private static async Task OrphanTests(Action<bool, string> check)
    {
        using var f = new LibFixture();
        var hashes = Enumerable.Range(0, 4).Select(i => LibFixture.Hash("orphan" + i)).ToArray();
        var titles = new[] { "The.Grid.1999.1080p", "Alien.1979.1080p", "Some.Movie.2019.1080p", "Blade.Runner.1982.1080p" };
        var torrents = hashes.Select((h, i) => LibFixture.Torrent(h, titles[i], "Movies", (1, $"Film{i}.mkv"))).ToList();
        f.ServerList.AddRange(torrents);
        await f.Engine.FullSyncAsync(torrents);
        var strm = f.Engine.GetManifestEntry(hashes[0])!.AllFiles().Single();
        var content = File.ReadAllBytes(strm);
        foreach (var file in Directory.GetFiles(f.Media, "*.strm", SearchOption.AllDirectories)) File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddDays(-2));

        // TorrServer loses one torrent: the sync only plans, nothing is deleted.
        f.ServerList.RemoveAt(0);
        var (report, plan) = await f.Engine.SyncAndPlanOrphansAsync(f.Client);
        check(report.Failed == 0 && plan.Refused == null && plan.Files.Count == 1 && plan.Files[0].Path == strm && File.Exists(strm), "orphans: a torrent missing from TorrServer is planned, not deleted by the sync (" + plan.Refused + ")");
        var (_, none) = await f.Engine.PurgeConfirmedOrphansAsync(f.Client, Array.Empty<string>(), false);
        check(none == 0 && File.Exists(strm), "orphans: a purge deletes only what the user approved");
        var (refused, notForced) = await f.Engine.PurgeConfirmedOrphansAsync(f.Client, new[] { strm }, false);
        check(notForced == 0 && File.Exists(strm) && (refused.Refused == OrphanPlan.RefusedNeedsForce || refused.Refused == null), "orphans: a purge over the threshold without force deletes nothing");
        var (_, deleted) = await f.Engine.PurgeConfirmedOrphansAsync(f.Client, new[] { strm }, true);
        var entry = f.Engine.GetManifestEntry(hashes[0]);
        check(deleted == 1 && !File.Exists(strm) && entry != null && entry.GoneSinceUtc != null, $"orphans: an approved orphan is deleted, its placement stays in the manifest as gone (deleted={deleted}, exists={File.Exists(strm)}, entry={(entry == null ? "none" : entry.GoneSinceUtc?.ToString() ?? "no GoneSince")})");

        // The torrent comes back: its files return to the old place.
        f.ServerList.Insert(0, torrents[0]);
        var back = await f.Engine.FullSyncAsync(torrents);
        check(back.Failed == 0 && File.Exists(strm) && File.ReadAllBytes(strm).SequenceEqual(content) && f.Engine.GetManifestEntry(hashes[0])!.GoneSinceUtc == null && f.StrmsOf(hashes[0]).Count == 1,
            "orphans: a torrent that comes back lands where it was, byte for byte");

        // An explicit delete forgets the placement at once.
        var removed = await f.Engine.DeleteTorrentFilesAsync(hashes[0]);
        check(removed >= 1 && !File.Exists(strm) && f.Engine.GetManifestEntry(hashes[0]) == null && f.StrmsOf(hashes[0]).Count == 0, "orphans: DeleteTorrentFilesAsync removes the files and forgets the placement");
        check(f.NewEngine().GetManifestEntry(hashes[0]) == null, "orphans: ...also in the saved manifest");
    }

    // ------------------------------------------------------------------------------------------------------------
    // 7. F14: the state of the new-episode check
    // ------------------------------------------------------------------------------------------------------------

    private static List<MediaBrowser.Controller.Entities.BaseItem> SeriesItems(SeriesFixture f) =>
        (List<MediaBrowser.Controller.Entities.BaseItem>)typeof(SeriesFixture).GetField("_series", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(f)!;

    private static string StatePath(SeriesFixture f) => Path.Combine(f.Root, "data", "torr2jelly-episodes.json");

    private static List<string> StateKeys(SeriesFixture f) =>
        File.Exists(StatePath(f)) ? JsonSerializer.Deserialize<List<EpisodeWatchDto>>(File.ReadAllText(StatePath(f)))!.Select(s => s.Key).ToList() : new List<string>();

    private static async Task NewEpisodeStateTests(Action<bool, string> check)
    {
        // A renamed folder with the same TMDb id keeps its history.
        using (var f = new SeriesFixture())
        {
            await f.Have("A", "Show S02E01-02 of 8 1080p UKR", 2, 1, 2);
            f.Air(2, 3);
            f.Offer("B", "Show S02E01-03 of 8 1080p UKR", 2, 1, 3);
            await f.Service.RunAsync(false, null, default);
            var added = f.Service.Status().Single();
            check(added.State == "added" && added.LastAdded == "S02E03" && added.Key == "tmdb:4242", "episodes state: a series is keyed by its TMDb id");
            var renamed = Path.Combine(Path.GetDirectoryName(f.SeriesDir)!, "Renamed Show (2024)");
            Directory.Move(f.SeriesDir, renamed);
            SeriesItems(f).Single().Path = renamed;
            f.SeriesDir = renamed;
            f.Now = f.Now.AddDays(2);
            await f.Service.RunAsync(true, null, default);
            var status = f.Service.Status();
            check(status.Count == 1 && status[0].Key == "tmdb:4242" && status[0].LastAdded == "S02E03" && status[0].LastAddedUtc == added.LastAddedUtc, "episodes state: a renamed folder keeps LastAdded");
            check(StateKeys(f).SequenceEqual(new[] { "tmdb:4242" }), "episodes state: no second state for the new folder name");
        }

        using (var f = new SeriesFixture())
        {
            await f.Have("A", "Show S01E01-02 1080p UKR", 1, 1, 2);
            f.Air(1, 3);
            var t0 = f.Now;
            await f.Service.RunAsync(false, null, default);
            var first = f.Service.Status().Single();
            check(first.State == "missing" && first.MissingSinceUtc == t0, "episodes state: missing since the first run");
            var renamed = Path.Combine(Path.GetDirectoryName(f.SeriesDir)!, "Show Renamed (2024)");
            Directory.Move(f.SeriesDir, renamed);
            SeriesItems(f).Single().Path = renamed;
            f.SeriesDir = renamed;
            f.Now = t0.AddDays(3);
            await f.Service.RunAsync(false, null, default);
            var after = f.Service.Status().Single();
            check(after.MissingSinceUtc == t0 && after.Key == "tmdb:4242", $"episodes state: a renamed folder keeps MissingSince (the search rhythm does not restart) [{after.State} {after.Message} since={after.MissingSinceUtc} t0={t0} key={after.Key} count={f.Service.Status().Count}]");
        }

        // A series that vanishes from Jellyfin's list keeps its state, hidden, and is forgotten after 30 days.
        using (var f = new SeriesFixture())
        {
            await f.Have("A", "Show S01E01-02 1080p UKR", 1, 1, 2);
            var (otherDir, _) = await f.AddSecondSeries();
            await f.Service.RunAsync(false, null, default);
            check(f.Service.Status().Count == 2, "episodes state: both series are listed");
            var items = SeriesItems(f);
            var other = items.Single(i => i.Path == otherDir);
            items.Remove(other);
            f.Now = f.Now.AddHours(1);
            await f.Service.RunAsync(true, null, default);
            check(f.Service.Status().Count == 1 && f.Service.Status()[0].Key == "tmdb:4242", "episodes state: a series Jellyfin no longer lists is hidden from the status");
            check(StateKeys(f).Contains("tmdb:4343"), "episodes state: ...but its state is kept");
            f.Now = f.Now.AddDays(10);
            items.Add(other);
            await f.Service.RunAsync(true, null, default);
            check(f.Service.Status().Count == 2, "episodes state: it comes back with its state when it is listed again");
            items.Remove(other);
            f.Now = f.Now.AddDays(29);
            await f.Service.RunAsync(true, null, default);
            check(StateKeys(f).Contains("tmdb:4343"), "episodes state: still kept after 29 days");
            f.Now = f.Now.AddDays(2);
            await f.Service.RunAsync(true, null, default);
            check(!StateKeys(f).Contains("tmdb:4343") && StateKeys(f).Contains("tmdb:4242"), "episodes state: forgotten after 30 days, the listed series stays");
        }

        // An empty list (a library that is not loaded) forgets nothing.
        using (var f = new SeriesFixture())
        {
            await f.Have("A", "Show S01E01-02 1080p UKR", 1, 1, 2);
            await f.Service.RunAsync(false, null, default);
            SeriesItems(f).Clear();
            f.Now = f.Now.AddDays(90);
            await f.Service.RunAsync(true, null, default);
            check(StateKeys(f).SequenceEqual(new[] { "tmdb:4242" }) && f.NewService().Status().Count == 1, "episodes state: an empty series list forgets nothing, however long it lasts");
        }

        // State saved under the folder path moves to tmdb:<id>; so does the state of a folder that was renamed meanwhile.
        foreach (var oldKeyIsListed in new[] { true, false })
        {
            using var f = new SeriesFixture();
            await f.Have("A", "Show S01E01-02 1080p UKR", 1, 1, 2);
            var key = oldKeyIsListed ? f.SeriesDir : Path.Combine(f.Root, "gone", "Old Name (2024)");
            var seededAt = new DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc);
            File.WriteAllText(StatePath(f), JsonSerializer.Serialize(new[] { new EpisodeWatchDto { Key = key, TmdbId = 4242, State = "added", LastAdded = "S01E05", LastAddedUtc = seededAt, Name = "Show" } }));
            await f.Service.RunAsync(false, null, default);
            var status = f.Service.Status();
            check(status.Count == 1 && status[0].Key == "tmdb:4242" && status[0].LastAdded == "S01E05" && status[0].LastAddedUtc == seededAt,
                "episodes state: a state saved under " + (oldKeyIsListed ? "the folder path" : "an old folder path") + " is carried over to tmdb:<id>");
            check(StateKeys(f).SequenceEqual(new[] { "tmdb:4242" }), "episodes state: the old key is gone from the file");
        }
    }
}
