using Jellyfin.Plugin.Torr2Jelly.Api.Dtos;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using Jellyfin.Plugin.Torr2Jelly.Configuration;
using Jellyfin.Plugin.Torr2Jelly.Daemon;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Torr2Jelly.Engine;

public partial class StrmEngine
{
    // ------------------------------------------------------------------------------------------------------------
    // Alternate streams
    // ------------------------------------------------------------------------------------------------------------

    public string? ResolveItemDirectory(Guid itemId)
    {
        try
        {
            var item = _libraryManager.GetItemById(itemId);
            if (item == null) return null;

            if (!string.IsNullOrWhiteSpace(item.Path) && File.Exists(item.Path))
            {
                return Path.GetDirectoryName(item.Path);
            }
            if (!string.IsNullOrWhiteSpace(item.Path) && Directory.Exists(item.Path))
            {
                return item.Path;
            }
            if (!string.IsNullOrWhiteSpace(item.ContainingFolderPath) && Directory.Exists(item.ContainingFolderPath))
            {
                return item.ContainingFolderPath;
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to resolve directory for item {Id}", itemId);
        }
        return null;
    }

    public List<MovieStreamInfoDto> GetStreamsForDirectory(string targetDir, string? activeItemPath = null)
    {
        var result = new List<MovieStreamInfoDto>();
        try
        {
            if (!Directory.Exists(targetDir)) return result;

            var strmFiles = Directory.GetFiles(targetDir, "*.strm", SearchOption.TopDirectoryOnly);
            foreach (var strmFile in strmFiles)
            {
                var fileName = Path.GetFileName(strmFile);
                var baseName = Path.GetFileNameWithoutExtension(strmFile);
                var text = TryReadStrmText(strmFile);
                if (IsPlaceholderText(text))
                {
                    // A movie placeholder is not a version of the movie.
                    continue;
                }

                var hash = text != null && TorrentHash.TryExtractFromStrm(text, out var parsedHash) ? parsedHash : null;

                var isPrimary = (!string.IsNullOrWhiteSpace(activeItemPath) && strmFile.Equals(activeItemPath, StringComparison.OrdinalIgnoreCase))
                    || !baseName.Contains(" - ", StringComparison.Ordinal);

                var versionLabel = isPrimary ? "Основна версія" : "Версія";
                var dashIdx = baseName.IndexOf(" - ", StringComparison.Ordinal);
                if (dashIdx >= 0 && dashIdx + 3 < baseName.Length)
                {
                    versionLabel = baseName.Substring(dashIdx + 3).Trim();
                }
                else
                {
                    var bracketMatch = Regex.Match(baseName, @"\[([^\]]+)\]");
                    if (bracketMatch.Success)
                    {
                        versionLabel = bracketMatch.Groups[1].Value;
                    }
                }

                result.Add(new MovieStreamInfoDto
                {
                    Name = fileName,
                    Path = strmFile,
                    TorrentHash = hash,
                    VersionLabel = versionLabel,
                    IsPrimary = isPrimary
                });
            }

            return result.OrderByDescending(s => s.IsPrimary).ThenBy(s => s.Name, StringComparer.Ordinal).ToList();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to read streams for directory {Dir}", targetDir);
            return result;
        }
    }

    /// <summary>
    /// Deletes the .strm files of torrent <paramref name="hash"/> that sit directly in <paramref name="targetDir"/>
    /// (matched by the parsed hash, not by substring), plus their sidecar .nfo. The directory must lie inside a
    /// category root or a Jellyfin library root. Returns true when at least one file was deleted.
    /// </summary>
    public async Task<bool> DeleteStreamByHashAsync(string targetDir, string hash, CancellationToken cancellationToken = default)
    {
        var normalized = TorrentHash.Normalize(hash ?? string.Empty);
        if (!TorrentHash.IsValid(normalized))
        {
            _logger.LogWarning("Refusing to delete a stream for an invalid torrent hash: '{Hash}'", Truncate(hash, 64));
            return false;
        }

        await _lock.WaitAsync(cancellationToken);
        try
        {
            EnsureRecovered();
            var roots = GetManagedRoots();
            using var tx = BeginTransaction("delete stream " + normalized);
            var deleted = DeleteStreamByHashCore(targetDir, normalized, roots, tx, cancellationToken);
            Complete(tx, roots);
            return deleted;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to delete stream by hash {Hash} in {Dir}", normalized, targetDir);
            return false;
        }
        finally
        {
            _lock.Release();
        }
    }

    // Callers hold the engine lock and pass a valid, normalised hash and the managed roots (category + library roots).
    private bool DeleteStreamByHashCore(string targetDir, string hash, IReadOnlyList<CategoryRoot> roots, FileTransaction tx, CancellationToken ct)
    {
        var dir = Canonicalize(targetDir);
        if (dir == null || !Directory.Exists(dir))
        {
            return false;
        }

        if (FindContainingRoot(roots, dir) == null)
        {
            _logger.LogWarning("Refusing to delete streams in {Dir}: it is not inside a configured category folder or a Jellyfin library", dir);
            return false;
        }

        var deletedAny = false;
        foreach (var strmFile in Directory.EnumerateFiles(dir, "*.strm", StrmTopLevelEnumeration).ToList())
        {
            ct.ThrowIfCancellationRequested();

            if (!FileOwnedBy(strmFile, hash))
            {
                continue;
            }

            if (DeleteStrmWithSidecar(strmFile, tx))
            {
                deletedAny = true;
                ForgetRecordedFile(hash, strmFile);
                _logger.LogInformation("Deleted stream {File} for hash {Hash}", strmFile, hash);
            }
        }

        // A series torrent keeps its episodes in the season folders below its series folder; this top-folder delete
        // says nothing about them, so its placement stays (DeleteTorrentFilesAsync removes it with the episodes).
        if (_manifest.TryGet(hash, out var entry) && !entry.IsSeries)
        {
            var ownFolder = PathEquals(Canonicalize(entry.Dir) ?? entry.Dir, dir);
            var nothingLeft = !entry.AllFiles().Any(File.Exists);
            if ((deletedAny && (ownFolder || nothingLeft)) || (!deletedAny && ownFolder && nothingLeft))
            {
                // The version (or the item) is gone from here: forget its placement. Should the torrent stay in
                // TorrServer, a later sync finds whatever is left of it on disk and records that instead.
                _manifest.Remove(hash);
            }
        }

        if (deletedAny)
        {
            PruneEmptyDirectories(dir, tx, roots);
        }

        return deletedAny;
    }

    public async Task<AlternateStreamResultDto> AddAlternateStreamAsync(
        string targetDir,
        TorrTorrent torrent,
        AddAlternateStreamRequestDto request,
        CancellationToken cancellationToken = default,
        string? addedBy = null)
        => await AddAlternateStreamCoreAsync(targetDir, torrent, request, false, cancellationToken, addedBy);

    // Disk commit/registration only. Uploads stay outside this gate and are protected by durable markers.
    internal async Task<T> WithDiscoveryCommitLockAsync<T>(Func<Task<T>> commit, CancellationToken ct)
    {
        await _lock.WaitAsync(ct);
        try { EnsureRecovered(); return await commit(); }
        finally { _lock.Release(); }
    }

    internal async Task<AlternateStreamResultDto> CommitDiscoveryStreamAsync(string dir, TorrTorrent torrent, AddAlternateStreamRequestDto request, CancellationToken ct)
    {
        if (!RecoverDiscoveryFolder(dir)) return new AlternateStreamResultDto { ErrorMessage = "discovery recovery pending" };
        // A failed NFO/store write must not leave a broken stream in place of the placeholder.
        string[] RelevantFiles() => Directory.GetFiles(dir).Where(p =>
            Path.GetExtension(p).Equals(".strm", StringComparison.OrdinalIgnoreCase) ||
            Path.GetExtension(p).Equals(".nfo", StringComparison.OrdinalIgnoreCase)).ToArray();
        var before = RelevantFiles().ToDictionary(p => p, File.ReadAllBytes, PathComparer);
        var journal = DiscoveryPendingPath(torrent.Hash) + ".rollback.json";
        var backup = new DiscoveryRollback(dir, before.ToDictionary(p => Path.GetFileName(p.Key), p => p.Value));
        var json = System.Text.Json.JsonSerializer.Serialize(backup);
        if (json.Length > 4 * 1024 * 1024) return new AlternateStreamResultDto { ErrorMessage = "discovery backup is too large" };
        File.WriteAllText(journal + ".tmp", json);
        File.Move(journal + ".tmp", journal, true);
        var success = false;
        try
        {
            var result = await AddAlternateStreamCoreAsync(dir, torrent, request, true, ct);
            if (result.Success && (!FlushManifest() || !_manifest.IsPersisted(torrent.Hash)))
            {
                result.Success = false;
                result.ErrorMessage = "Could not persist discovery stream registration.";
            }
            success = result.Success;
            if (success)
                try { File.Delete(journal); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { _logger.LogWarning("Discovery journal cleanup deferred for {Hash}", torrent.Hash); }
            return result;
        }
        finally
        {
            if (!success)
            {
                ForgetPlacement(torrent.Hash);
                RecoverDiscoveryJournal(torrent.Hash);
            }
        }
    }

    private string DiscoveryPendingPath(string hash)
        => _discoveryMarkers.PathFor(hash);

    internal bool IsDiscoveryPending(string hash) => _discoveryMarkers.Read(hash) != null;
    internal DiscoveryMarker? GetDiscoveryMarker(string hash) => _discoveryMarkers.Read(hash);
    internal DiscoveryMarker BeginDiscoveryAttempt(string hash) => _discoveryMarkers.Begin(hash);
    internal bool IsCurrentDiscoveryAttempt(string hash, Guid nonce) => _discoveryMarkers.IsCurrent(hash, nonce);
    internal void RejectDiscoveryAttempt(string hash, Guid nonce) => _discoveryMarkers.Reject(hash, nonce);
    internal void CompleteDiscoveryAttempt(string hash, Guid nonce) => _discoveryMarkers.Complete(hash, nonce);
    internal void ClearDiscoveryMarker(string hash) => _discoveryMarkers.ClearForManual(hash);
    internal string? FindMoviePlaceholderDirectory(int tmdbId, string? imdbId)
    {
        var known = BuildPlaceholderIndex(GetCategoryRoots());
        if (imdbId != null && known.TryGetValue(imdbId, out var imdbFolder) && Directory.Exists(imdbFolder)) return imdbFolder;
        return known.TryGetValue(KeyTmdbMovie + tmdbId.ToString(CultureInfo.InvariantCulture), out var tmdbFolder) && Directory.Exists(tmdbFolder) ? tmdbFolder : null;
    }
    internal bool HasDiscoveryJournal(string hash) => File.Exists(DiscoveryPendingPath(hash) + ".rollback.json");

    private sealed record DiscoveryRollback(string Directory, Dictionary<string, byte[]> Files);

    internal bool RecoverDiscoveryJournal(string hash)
    {
        var path = DiscoveryPendingPath(hash) + ".rollback.json";
        if (!File.Exists(path)) return true;
        try
        {
            if (new FileInfo(path).Length > 4 * 1024 * 1024) return false;
            if (HasCommittedDiscoveryStream(hash)) { File.Delete(path); return true; }
            var journal = System.Text.Json.JsonSerializer.Deserialize<DiscoveryRollback>(File.ReadAllText(path));
            var dir = Canonicalize(journal?.Directory);
            var roots = GetCategoryRoots();
            if (journal?.Files == null || journal.Files.Values.Any(v => v == null) || dir == null || !Directory.Exists(dir) || IsCategoryOrLibraryRoot(dir, roots) || FindContainingRoot(roots, dir) == null) return false;
            if (journal.Files.Keys.Any(name => name != Path.GetFileName(name) || name is "." or ".." || name.IndexOfAny(new[] { '/', '\\', ':' }) >= 0 ||
                !(Path.GetExtension(name).Equals(".strm", StringComparison.OrdinalIgnoreCase) || Path.GetExtension(name).Equals(".nfo", StringComparison.OrdinalIgnoreCase)))) return false;
            // A new stream in this folder supersedes the old backup, even if TorrServer is offline.
            foreach (var stream in Directory.GetFiles(dir).Where(p => Path.GetExtension(p).Equals(".strm", StringComparison.OrdinalIgnoreCase)))
            {
                var owner = TryReadStrmHash(stream);
                if (owner == null || TorrentHash.Equal(owner, hash)) continue;
                if (!journal.Files.TryGetValue(Path.GetFileName(stream), out var original) || !File.ReadAllBytes(stream).SequenceEqual(original))
                {
                    ForgetPlacement(hash);
                    File.Delete(path);
                    return true;
                }
            }
            ForgetPlacement(hash);
            var complete = true;
            foreach (var file in Directory.GetFiles(dir))
            {
                var name = Path.GetFileName(file);
                if (journal.Files.ContainsKey(name)) continue;
                // Remove only files this commit could have introduced, never an unrelated version or sidecar.
                var ours = Path.GetExtension(file).Equals(".strm", StringComparison.OrdinalIgnoreCase) && File.ReadAllText(file).Contains("link=" + hash, StringComparison.OrdinalIgnoreCase);
                if (!ours) continue;
                try { File.Delete(file); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { complete = false; }
            }
            foreach (var (name, content) in journal.Files)
            {
                try { File.WriteAllBytes(Path.Combine(dir, name), content); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { complete = false; }
            }
            // The folder was put back outside the engine's transactions: read it again next time.
            _index.Invalidate();
            NotifyPathChanged(dir);
            if (complete) File.Delete(path);
            return complete;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            _logger.LogWarning("Discovery rollback journal for {Hash} could not be restored ({Type})", hash, ex.GetType().Name);
            return false;
        }
    }

    internal void DiscardDiscoveryJournal(string hash) => File.Delete(DiscoveryPendingPath(hash) + ".rollback.json");

    internal bool RecoverDiscoveryFolder(string folder)
    {
        foreach (var hash in GetDiscoveryPendingHashes().Where(HasDiscoveryJournal))
        {
            try
            {
                var path = DiscoveryPendingPath(hash) + ".rollback.json";
                if (new FileInfo(path).Length > 4 * 1024 * 1024) return false;
                var journal = System.Text.Json.JsonSerializer.Deserialize<DiscoveryRollback>(File.ReadAllText(path));
                if (journal == null) return false;
                if (!PathEquals(Canonicalize(journal.Directory) ?? string.Empty, Canonicalize(folder) ?? string.Empty)) continue;
                if (HasCommittedDiscoveryStream(hash)) DiscardDiscoveryJournal(hash);
                else if (!RecoverDiscoveryJournal(hash)) return false;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException) { return false; }
        }
        return true;
    }

    internal string[] GetDiscoveryPendingHashes()
    {
        var directory = Path.GetDirectoryName(DiscoveryPendingPath(new string('0', 40)))!;
        if (!Directory.Exists(directory)) return Array.Empty<string>();
        var names = Directory.GetFiles(directory).Select(Path.GetFileName).OfType<string>().ToArray();
        return names.Select(n => n.EndsWith(".rollback.json", StringComparison.Ordinal) ? n[..^14] : n)
            .Where(TorrentHash.IsValid).Distinct(StringComparer.OrdinalIgnoreCase).Where(h => _discoveryMarkers.Read(h) != null || HasDiscoveryJournal(h)).ToArray();
    }

    internal bool HasCommittedDiscoveryStream(string hash) => _manifest.TryGet(hash, out var entry) &&
        !string.IsNullOrEmpty(entry.StrmPath) && File.Exists(entry.StrmPath) && File.ReadAllText(entry.StrmPath).Contains("link=" + hash, StringComparison.OrdinalIgnoreCase);

    // Forgets a torrent's placement and saves the manifest at once.
    private void ForgetPlacement(string hash)
    {
        if (_manifest.Remove(hash))
        {
            FlushManifest();
        }
    }

    internal string? GetCommittedDiscoveryCategory(string hash) => _manifest.TryGet(hash, out var entry) && HasCommittedDiscoveryStream(hash)
        ? GetCategoryNameForPath(entry.Dir) : null;

    private async Task<AlternateStreamResultDto> AddAlternateStreamCoreAsync(
        string targetDir, TorrTorrent torrent, AddAlternateStreamRequestDto request, bool lockAlreadyHeld, CancellationToken cancellationToken,
        string? addedBy = null)
    {
        ArgumentNullException.ThrowIfNull(torrent);
        ArgumentNullException.ThrowIfNull(request);

        var hash = TorrentHash.Normalize(torrent.Hash ?? string.Empty);
        var result = new AlternateStreamResultDto
        {
            TorrentHash = hash
        };

        if (!TorrentHash.IsValid(hash))
        {
            _logger.LogWarning("Refusing to add an alternate stream for an invalid torrent hash: '{Hash}'", Truncate(torrent.Hash, 64));
            result.ErrorMessage = "invalid torrent hash";
            return result;
        }

        if (!lockAlreadyHeld) await _lock.WaitAsync(cancellationToken);
        if (!lockAlreadyHeld) EnsureRecovered();
        var entryBefore = _manifest.TryGet(hash, out var savedEntry) ? savedEntry : null;
        var oldHashForRestore = request.ReplaceExisting && TorrentHash.IsValid(TorrentHash.Normalize(request.OldTorrentHash ?? string.Empty))
            ? TorrentHash.Normalize(request.OldTorrentHash!) : null;
        var oldEntryBefore = oldHashForRestore != null && _manifest.TryGet(oldHashForRestore, out var savedOld) ? savedOld : null;
        try
        {
            var dir = Canonicalize(targetDir);
            if (dir == null || !Directory.Exists(dir))
            {
                result.ErrorMessage = "The target directory does not exist.";
                return result;
            }

            if (!lockAlreadyHeld)
            {
                if (!RecoverDiscoveryJournal(hash) || !RecoverDiscoveryFolder(dir)) { result.ErrorMessage = "discovery recovery pending"; return result; }
                _discoveryMarkers.ClearForManual(hash);
            }

            var roots = GetCategoryRoots();
            if (IsCategoryOrLibraryRoot(dir, roots))
            {
                // An item that lies loose in a library root has no folder of its own to hold alternate versions.
                result.ErrorMessage = "The target is a library root, not an item folder.";
                return result;
            }

            // A torrent added to a series keeps its episodes there; registering it as an alternate would drop that.
            if (_manifest.TryGet(hash, out var registered) && registered.IsSeries && Directory.Exists(registered.Dir))
            {
                result.ErrorMessage = "This torrent is already added to a series.";
                return result;
            }

            // Category roots only: this decides whether the folder is ours to (re)write metadata in. Library roots
            // are used further down solely to drop the replaced version.
            var insideCategoryRoots = FindContainingRoot(roots, dir) != null;

            var files = torrent.GetEffectiveFiles();
            var videoFiles = files.Where(f => EpisodeMatcher.IsVideoFile(f.Path)).ToList();
            if (videoFiles.Count == 0 && files.Count > 0)
            {
                videoFiles.Add(files[0]);
            }
            else if (videoFiles.Count == 0 && files.Count == 0)
            {
                videoFiles.Add(new TorrTorrentFile { Id = 1, Path = $"{Path.GetFileName(dir)}.mkv", Length = torrent.TorrentSize });
            }

            var mainFile = videoFiles.OrderByDescending(f => f.Length).FirstOrDefault() ?? videoFiles[0];

            var sizeBytes = mainFile.Length > 0 ? mainFile.Length : torrent.TorrentSize;
            var sizeFormatted = FormatFileSize(sizeBytes);

            var titleForQuality = !string.IsNullOrWhiteSpace(request.TorrentTitle)
                ? request.TorrentTitle
                : torrent.Title;

            var quality = !string.IsNullOrWhiteSpace(request.QualityTag)
                ? request.QualityTag
                : TitleCleaner.ExtractQualityTag(titleForQuality);

            var versionParts = new List<string>();
            if (!string.IsNullOrWhiteSpace(quality))
            {
                versionParts.Add(quality);
            }
            if (!string.IsNullOrWhiteSpace(sizeFormatted))
            {
                versionParts.Add($"({sizeFormatted})");
            }

            var versionLabel = versionParts.Count > 0 ? string.Join(" ", versionParts) : "Alternate";

            // The version being replaced (only valid hashes ever reach the disk operations).
            string? oldHash = null;
            if (request.ReplaceExisting && !string.IsNullOrWhiteSpace(request.OldTorrentHash))
            {
                var candidate = TorrentHash.Normalize(request.OldTorrentHash);
                if (TorrentHash.IsValid(candidate) && !TorrentHash.Equal(candidate, hash))
                {
                    oldHash = candidate;
                }
                else
                {
                    _logger.LogWarning("Ignoring invalid or identical OldTorrentHash '{Hash}' while adding an alternate stream", Truncate(request.OldTorrentHash, 64));
                }
            }

            var baseFolderName = Path.GetFileName(dir);
            var strmFileName = LayoutPlanner.StrmFileName($"{baseFolderName} - {versionLabel}", baseFolderName, hash, wholeNameSanitized: true);
            var strmPath = Path.Combine(dir, strmFileName);

            // A movie that so far has only a placeholder: the new stream takes the placeholder's place as the primary
            // file (same file name, overwritten in place) instead of becoming a "{folder} - {label}" version next to it.
            // With a real stream already there, nothing changes (a stray placeholder is removed below).
            string? placeholderPath = null;
            var folderPlaceholders = FindPlaceholderStrms(dir);
            if (folderPlaceholders.Count > 0 && !HasNonPlaceholderStrm(dir))
            {
                placeholderPath = folderPlaceholders.FirstOrDefault(p =>
                    string.Equals(Path.GetFileNameWithoutExtension(p), baseFolderName, PathComparison)) ?? folderPlaceholders[0];
                strmPath = placeholderPath;
            }

            if (placeholderPath == null && File.Exists(strmPath))
            {
                // Reuse the file when it already belongs to this torrent or to the version being replaced;
                // otherwise keep both versions apart.
                var existingOwner = TryReadStrmHash(strmPath);
                var reusable = existingOwner != null &&
                    (TorrentHash.Equal(existingOwner, hash) || (oldHash != null && TorrentHash.Equal(existingOwner, oldHash)));
                if (!reusable)
                {
                    var withHash = LayoutPlanner.StrmFileName($"{baseFolderName} - {versionLabel} [{hash[..8]}]", baseFolderName, hash, wholeNameSanitized: true);
                    strmPath = Path.Combine(dir, withHash);
                }
            }

            using var tx = BeginTransaction("add version " + hash);
            var streamUrl = LayoutPlanner.StreamUrl(_daemonManager.GetStreamBaseUrl(), hash, mainFile.Id);
            await tx.WriteTextIfChangedAsync(strmPath, streamUrl, cancellationToken);

            // Ensure movie.nfo exists and locks localized Ukrainian title so Jellyfin preserves Ukrainian metadata.
            // Outside the managed category roots the folder belongs to somebody else: existing NFOs are left alone.
            var itemTitle = !string.IsNullOrWhiteSpace(request.LocalizedTitle) ? request.LocalizedTitle : baseFolderName;
            var (cleanTitle, origTitle, year) = TitleCleaner.CleanTitleAndExtractYear(itemTitle);
            var titleToUse = !string.IsNullOrWhiteSpace(request.LocalizedTitle) ? request.LocalizedTitle : cleanTitle;
            var origToUse = !string.IsNullOrWhiteSpace(request.OriginalTitle) ? request.OriginalTitle : origTitle;
            var yearToUse = request.Year ?? year;

            await WriteMovieNfoAsync(tx, dir, baseFolderName, titleToUse, origToUse, yearToUse, request.TmdbId, request.ImdbId, createOnly: !insideCategoryRoots, cancellationToken);

            // Remember it, so syncing never turns this alternate into a standalone item.
            var previous = _manifest.TryGet(hash, out var known) ? known : null;
            var entry = new ManifestEntry
            {
                Kind = ManifestEntry.KindAlternate,
                Dir = dir,
                Category = GetCategoryNameForPath(dir, roots),
                StrmPath = strmPath,
                ItemId = request.TargetItemId,
                Title = !string.IsNullOrWhiteSpace(request.TorrentTitle) ? request.TorrentTitle : torrent.Title,
                TmdbId = request.TmdbId is > 0 ? request.TmdbId : previous?.TmdbId,
                ImdbId = NormalizeImdbId(request.ImdbId) ?? previous?.ImdbId,
                AddedBy = lockAlreadyHeld ? AddedByDiscovery : previous?.AddedBy ?? addedBy ?? AddedByUser,
                AddedUtc = previous?.AddedUtc ?? DateTime.UtcNow
            };
            entry.Files[mainFile.Id.ToString(CultureInfo.InvariantCulture)] = entry.Record(strmPath);
            _manifest.Set(hash, entry);

            // No placeholder is left next to a real stream (only inside the managed roots, like every other delete).
            var managedRoots = GetManagedRoots(roots);
            if (folderPlaceholders.Count > 0 && FindContainingRoot(managedRoots, dir) != null)
            {
                DeletePlaceholderStrms(dir, new[] { strmPath }, tx);
            }

            // Drop the replaced version only after the new one is safely on disk.
            if (oldHash != null)
            {
                DeleteStreamByHashCore(dir, oldHash, managedRoots, tx, cancellationToken);
            }

            Complete(tx, managedRoots);

            result.Success = true;
            result.StrmFilePath = strmPath;
            result.VersionLabel = versionLabel;
            _logger.LogInformation("Added alternate stream version '{Version}' for '{Folder}' in {Path}", versionLabel, baseFolderName, strmPath);
            return result;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            RestoreAfterFailedVersion(hash, entryBefore, oldHashForRestore, oldEntryBefore);
            throw;
        }
        catch (Exception ex)
        {
            RestoreAfterFailedVersion(hash, entryBefore, oldHashForRestore, oldEntryBefore);
            _logger.LogError(ex, "Failed to add alternate stream for torrent {Hash}", hash);
            result.Success = false;
            result.ErrorMessage = "Failed to add the alternate stream; see the Jellyfin log for details.";
            return result;
        }
        finally
        {
            if (!lockAlreadyHeld) _lock.Release();
        }
    }

    /// <summary>
    /// Puts torrent <paramref name="torrent"/> in the place of the movie stream of torrent <paramref name="oldHash"/>: the
    /// old .strm is overwritten in place with the new stream (the same file, so the same Jellyfin item with its watched
    /// state and metadata), the new torrent takes over the old one's placement with its kind (a movie folder of its own
    /// stays one: the sync keeps writing its NFO, "change category" still lays it out; a version stays a version) and the
    /// old one's placement is forgotten. All of it is one transaction. The old torrent stays in TorrServer: the caller
    /// removes it once nothing uses it. Refused unless the old torrent plays exactly one .strm, inside the managed roots
    /// (<see cref="MovieSwapSeveralFilesMessage"/> when it plays several), and the new torrent is not placed anywhere yet
    /// (neither in the manifest nor by its .strm files); <paramref name="mainFileId"/> is the new torrent's movie file.
    /// </summary>
    public async Task<AlternateStreamResultDto> ReplaceMovieStreamAsync(
        string oldHash, TorrTorrent torrent, int mainFileId, string? torrentTitle, CancellationToken cancellationToken = default, string? addedBy = null)
    {
        ArgumentNullException.ThrowIfNull(torrent);
        var hash = TorrentHash.Normalize(torrent.Hash ?? string.Empty);
        var old = TorrentHash.Normalize(oldHash ?? string.Empty);
        var result = new AlternateStreamResultDto { TorrentHash = hash };
        if (!TorrentHash.IsValid(hash) || !TorrentHash.IsValid(old) || TorrentHash.Equal(hash, old))
        {
            result.ErrorMessage = "invalid torrent hash";
            return result;
        }

        var main = torrent.GetEffectiveFiles().FirstOrDefault(f => f.Id == mainFileId && f.Id > 0);
        if (main == null)
        {
            result.ErrorMessage = "The new torrent's movie file is not in its file list.";
            return result;
        }

        await _lock.WaitAsync(cancellationToken);
        try
        {
            EnsureRecovered();
            if (!RecoverDiscoveryJournal(hash))
            {
                result.ErrorMessage = "discovery recovery pending";
                return result;
            }

            if (!_manifest.TryGet(old, out var oldEntry) || oldEntry.IsSeries || oldEntry.Kind == ManifestEntry.KindShow)
            {
                result.ErrorMessage = "The old torrent is not placed as a movie.";
                return result;
            }

            var files = oldEntry.AllFiles().Select(f => Canonicalize(f) ?? f).Distinct(PathComparer).ToList();
            if (files.Count != 1)
            {
                result.ErrorMessage = files.Count > 1 ? MovieSwapSeveralFilesMessage : "The old torrent plays no file.";
                return result;
            }

            var strmPath = files[0];
            var managedRoots = GetManagedRoots();
            if (!File.Exists(strmPath) || !FileOwnedBy(strmPath, old) || FindContainingRoot(managedRoots, strmPath) == null)
            {
                result.ErrorMessage = "The old torrent's stream file is not where the manifest says, or not in a managed folder.";
                return result;
            }

            var before = _manifest.TryGet(hash, out var existing) ? existing : null;
            if ((before != null && (before.IsSeries || before.AllFiles().Any(File.Exists))) || Index(managedRoots).FilesOf(hash).Any(s => File.Exists(s.Path)))
            {
                result.ErrorMessage = "The new torrent is already placed in the library.";
                return result;
            }

            if (!RecoverDiscoveryFolder(Path.GetDirectoryName(strmPath)!))
            {
                result.ErrorMessage = "discovery recovery pending";
                return result;
            }

            _discoveryMarkers.ClearForManual(hash);
            using var tx = BeginTransaction("replace movie " + hash);
            try
            {
                await tx.WriteTextIfChangedAsync(strmPath, LayoutPlanner.StreamUrl(_daemonManager.GetStreamBaseUrl(), hash, main.Id), cancellationToken);

                // The old placement, kind and all, now of the new torrent: only its files and name change.
                var entry = oldEntry.Clone();
                entry.Dir = Canonicalize(oldEntry.Dir) ?? oldEntry.Dir;
                entry.Category ??= GetCategoryNameForPath(entry.Dir, GetCategoryRoots());
                entry.Files.Clear();
                entry.Sources.Clear();
                var id = main.Id.ToString(CultureInfo.InvariantCulture);
                entry.Files[id] = entry.Record(strmPath);
                entry.Sources[id] = main.Path;
                entry.StrmPath = oldEntry.StrmPath != null || oldEntry.IsAlternate ? strmPath : null;
                entry.Title = !string.IsNullOrWhiteSpace(torrentTitle) ? torrentTitle : torrent.Title;
                entry.Stub = false;
                entry.SeasonMap = null;
                entry.PurgedUtc = null;
                entry.FolderGoneUtc = null;
                entry.GoneSinceUtc = null;
                entry.AddedBy = addedBy ?? oldEntry.AddedBy ?? AddedByUser;
                entry.AddedUtc = DateTime.UtcNow;
                _manifest.Set(hash, entry);
                _manifest.Remove(old);
                Complete(tx, managedRoots);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                tx.Rollback();
                RestoreEntry(hash, before);
                RestoreEntry(old, oldEntry);
                throw;
            }
            catch (Exception ex)
            {
                tx.Rollback();
                RestoreEntry(hash, before);
                RestoreEntry(old, oldEntry);
                _logger.LogError(ex, "Failed to put torrent {Hash} in the place of the movie stream of {Old}", hash, old);
                result.ErrorMessage = "Failed to write the stream file; see the Jellyfin log for details.";
                return result;
            }

            result.Success = true;
            result.StrmFilePath = strmPath;
            _logger.LogInformation("Torrent {Hash} now plays the movie stream {Path} in the place of {Old}", hash, strmPath, old);
            return result;
        }
        finally
        {
            _lock.Release();
        }
    }

    // The transaction took the files back; the manifest must say the same again.
    private void RestoreAfterFailedVersion(string hash, ManifestEntry? before, string? oldHash, ManifestEntry? oldBefore)
    {
        RestoreEntry(hash, before);
        if (oldHash != null && oldBefore != null && !TorrentHash.Equal(oldHash, hash))
        {
            RestoreEntry(oldHash, oldBefore);
        }
    }
}
