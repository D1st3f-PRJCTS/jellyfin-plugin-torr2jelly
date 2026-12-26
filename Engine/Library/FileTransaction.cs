using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Torr2Jelly.Engine;

/// <summary>What <see cref="FileTransaction.RecoverAll"/> did with the journals it found.</summary>
internal sealed record RecoveryReport(int TakenBack, int Stale, int Failed);

/// <summary>
/// Every change the engine makes to the library (a .strm, an .nfo, a poster, a folder) goes through one of these.
/// Before a change is made it is written (and flushed to disk) to a journal: the path, the time, what is there now (the
/// old bytes of a file that is overwritten or deleted) and the fingerprint of what will be there. <see cref="Commit"/>
/// seals the journal; anything else (an exception, a cancellation) takes the changes back at once, newest first.
///
/// Taking back is careful (audit F5, review): a change is only undone while the file still holds exactly what this
/// transaction wrote and has not been touched since; a folder is never created to put a file back; nothing below a
/// root that is not available (an unmounted disk) is touched. What cannot be taken back keeps its journal: the engine
/// retries it under its lock before its next operation, and after a second failure sets it aside as ".failed" for the
/// status page. A journal a crash left behind is taken back at the next start only while it is recent; an older one is
/// set aside as ".stale" and never replayed blindly.
/// </summary>
internal sealed class FileTransaction : IDisposable
{
    /// <summary>Largest file whose old bytes are kept for taking back an overwrite or a delete.</summary>
    public const int MaxJournaledFileBytes = 16 * 1024 * 1024;

    /// <summary>How long after a crash its journal may still be replayed at the next start.</summary>
    public static readonly TimeSpan ReplayWindow = TimeSpan.FromMinutes(30);

    // A file written by the transaction carries a modification time a little after the moment its change was journaled.
    private static readonly TimeSpan WriteSkew = TimeSpan.FromSeconds(10);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly string _journalDir;
    private readonly ILogger _logger;
    private readonly Func<string, bool> _isAvailable;
    private readonly List<JournalOp> _ops = new();
    private readonly HashSet<string> _changedDirs = new(RootPolicy.PathComparer);
    private readonly Dictionary<string, string?> _finalState = new(RootPolicy.PathComparer);
    private string? _journalPath;
    private FileStream? _journal;
    private bool _done;

    public FileTransaction(string journalDir, ILogger logger, string label, Func<string, bool>? isAvailable = null)
    {
        _journalDir = journalDir;
        _logger = logger;
        _isAvailable = isAvailable ?? (_ => true);
        Label = label;
    }

    public string Label { get; }

    /// <summary>Set by the engine when the .strm files this transaction writes are not new streams (a rewritten stream address).</summary>
    public bool QuietStrmWrites { get; set; }

    /// <summary>True once anything was changed.</summary>
    public bool HasChanges => _ops.Count > 0;

    /// <summary>The folders whose contents changed (the parent of every file written or deleted, every folder made or removed).</summary>
    public IReadOnlyCollection<string> ChangedDirectories => _changedDirs;

    /// <summary>
    /// Every file this transaction left changed: path → the text now in it (written), or null (deleted). Folders are
    /// not listed. Used to keep the in-memory library index in step without a rescan.
    /// </summary>
    public IReadOnlyDictionary<string, string?> FinalState => _finalState;

    /// <summary>
    /// Called with a folder just before the first change in it is made (its parent folder for a file, the folder itself
    /// for a folder made or removed). The engine tells Jellyfin's library monitor to look away from it, as Jellyfin's own
    /// metadata savers do around their writes, so that the monitor does not refresh (or rebase to a library root) on
    /// changes the plugin reports itself. Exceptions are swallowed.
    /// </summary>
    public Action<string>? BeforeChange { get; set; }

    /// <summary>
    /// Called once, when the transaction is finished (committed or taken back), with every folder
    /// <see cref="BeforeChange"/> was called for. Exceptions are swallowed.
    /// </summary>
    public Action<IReadOnlyCollection<string>>? Finished { get; set; }

    private readonly HashSet<string> _touchedDirs = new(RootPolicy.PathComparer);
    private bool _finishedRaised;

    /// <summary>The folders this transaction made (from its journal; their parents are not listed).</summary>
    public IReadOnlyCollection<string> CreatedDirectories => DirectoriesBy("mkdir");

    /// <summary>The folders this transaction removed (from its journal; their parents are not listed).</summary>
    public IReadOnlyCollection<string> RemovedDirectories => DirectoriesBy("rmdir");

    private List<string> DirectoriesBy(string op)
        => _ops.Where(o => o.Op == op).Select(o => o.Path).Distinct(RootPolicy.PathComparer).ToList();

    // ------------------------------------------------------------------------------------------------------------
    // Changes
    // ------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Writes <paramref name="content"/> unless the file already holds exactly
    /// that text. Returns true when written. A file that exists but cannot be read (so its old content could not be put
    /// back) is not overwritten: an <see cref="IOException"/> says why.
    /// </summary>
    public async Task<bool> WriteTextIfChangedAsync(string path, string content, CancellationToken ct)
    {
        byte[]? old = null;
        var existed = File.Exists(path);
        if (existed)
        {
            old = ReadForJournal(path);
            if (old == null)
            {
                throw new IOException("The file cannot be read (or is too large) to keep its old content: " + path);
            }

            if (string.Equals(Decode(old), content, StringComparison.Ordinal))
            {
                return false;
            }
        }

        ct.ThrowIfCancellationRequested();
        var bytes = Encode(content, ByteOrderMarkFor(path));
        EnsureDirectory(Path.GetDirectoryName(path)!);
        Record(existed
            ? new JournalOp { Op = "overwrite", Path = path, New = Fingerprint(bytes), Old = Convert.ToBase64String(old!) }
            : new JournalOp { Op = "create", Path = path, New = Fingerprint(bytes) });

        // Through a temporary file in the same folder: the file is always either the old or the new one, never half.
        var temporary = Path.Combine(Path.GetDirectoryName(path)!, "." + Path.GetFileName(path) + "." + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            await File.WriteAllBytesAsync(temporary, bytes, CancellationToken.None);
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary))
            {
                try { File.Delete(temporary); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }

        NoteWritten(path);
        NoteFile(path, content);
        return true;
    }

    /// <summary>Writes the file only when it does not exist yet. Returns true when written.</summary>
    public async Task<bool> CreateTextIfMissingAsync(string path, string content, CancellationToken ct)
    {
        if (File.Exists(path))
        {
            return false;
        }

        return await WriteTextIfChangedAsync(path, content, ct);
    }

    /// <summary>
    /// Moves a finished temporary file (e.g. a downloaded poster) to <paramref name="path"/>, which must not exist yet.
    /// Returns false when it does.
    /// </summary>
    public bool CreateFromTemporary(string temporaryPath, string path)
    {
        if (File.Exists(path))
        {
            return false;
        }

        EnsureDirectory(Path.GetDirectoryName(path)!);
        Record(new JournalOp { Op = "create", Path = path, New = Fingerprint(File.ReadAllBytes(temporaryPath)) });
        File.Move(temporaryPath, path, overwrite: false);
        NoteWritten(path);
        NoteFile(path, null, written: true);
        return true;
    }

    /// <summary>Creates the folder and any missing parents, journaling each one made.</summary>
    public void EnsureDirectory(string path)
    {
        if (string.IsNullOrEmpty(path) || Directory.Exists(path))
        {
            return;
        }

        var missing = new Stack<string>();
        var current = path;
        while (!string.IsNullOrEmpty(current) && !Directory.Exists(current))
        {
            missing.Push(current);
            current = Path.GetDirectoryName(current);
        }

        while (missing.Count > 0)
        {
            var dir = missing.Pop();
            Record(new JournalOp { Op = "mkdir", Path = dir });
            Directory.CreateDirectory(dir);
            _changedDirs.Add(dir);
            var parent = Path.GetDirectoryName(dir);
            if (!string.IsNullOrEmpty(parent))
            {
                _changedDirs.Add(parent);
            }
        }
    }

    /// <summary>Deletes a file, keeping its bytes in the journal. Returns false when it does not exist or cannot be deleted.</summary>
    public bool DeleteFile(string path)
    {
        if (!File.Exists(path))
        {
            return false;
        }

        var old = ReadForJournal(path);
        if (old == null)
        {
            _logger.LogWarning("Not deleting {File}: it cannot be read or is too large to keep for taking the change back", path);
            return false;
        }

        Record(new JournalOp { Op = "delete", Path = path, Old = Convert.ToBase64String(old) });
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Failed to delete {File}", path);
            return false;
        }

        NoteFile(path, null, written: false);
        return true;
    }

    /// <summary>Removes an empty folder. Returns false when it is not empty or cannot be removed.</summary>
    public bool DeleteEmptyDirectory(string path)
    {
        try
        {
            if (!Directory.Exists(path) || Directory.EnumerateFileSystemEntries(path).Any())
            {
                return false;
            }

            Record(new JournalOp { Op = "rmdir", Path = path });
            Directory.Delete(path, recursive: false);
            _changedDirs.Add(path);
            var parent = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(parent))
            {
                _changedDirs.Add(parent);
            }

            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogDebug(ex, "Could not remove the folder {Dir}", path);
            return false;
        }
    }

    // ------------------------------------------------------------------------------------------------------------
    // Outcome
    // ------------------------------------------------------------------------------------------------------------

    /// <summary>Seals the changes: nothing will be taken back.</summary>
    public void Commit()
    {
        if (_done)
        {
            return;
        }

        _done = true;
        if (_journal == null)
        {
            return;
        }

        try
        {
            WriteLine(new JournalOp { Op = "commit" });
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not seal the change journal {File}", _journalPath);
        }

        CloseAndDeleteJournal();
        RaiseFinished();
    }

    private void RaiseFinished()
    {
        if (_finishedRaised)
        {
            return;
        }

        _finishedRaised = true;
        if (_touchedDirs.Count == 0 || Finished == null)
        {
            return;
        }

        try
        {
            Finished(_touchedDirs.ToList());
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "A transaction-finished handler failed");
        }
    }

    private void NoteBeforeChange(JournalOp op)
    {
        if (op.Op is not ("create" or "overwrite" or "delete" or "mkdir" or "rmdir"))
        {
            return;
        }

        var dir = op.Op is "mkdir" or "rmdir" ? op.Path : Path.GetDirectoryName(op.Path);
        if (string.IsNullOrEmpty(dir) || !_touchedDirs.Add(dir) || BeforeChange == null)
        {
            return;
        }

        try
        {
            BeforeChange(dir);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "A before-change handler failed for {Dir}", dir);
        }
    }

    /// <summary>
    /// Takes back every change, newest first. Safe to call more than once. Returns false when something could not be
    /// taken back: the journal is then kept as ".pending" for the engine to retry before its next operation.
    /// </summary>
    public bool Rollback()
    {
        try
        {
            return RollbackCore();
        }
        finally
        {
            RaiseFinished();
        }
    }

    private bool RollbackCore()
    {
        if (_done)
        {
            return true;
        }

        _done = true;
        if (_ops.Count == 0)
        {
            CloseAndDeleteJournal();
            return true;
        }

        var complete = Undo(_ops, _logger, _isAvailable);
        _logger.LogInformation("Took back {Count} change(s) of '{Label}'{Partial}", _ops.Count, Label, complete ? string.Empty : " (some could not be taken back yet, see above)");
        _finalState.Clear();
        if (complete)
        {
            CloseAndDeleteJournal();
            return true;
        }

        _journal?.Dispose();
        _journal = null;
        SetAside(_journalPath, ".pending", _logger);
        return false;
    }

    public void Dispose()
    {
        if (!_done)
        {
            Rollback();
        }

        _journal?.Dispose();
        _journal = null;
    }

    // ------------------------------------------------------------------------------------------------------------
    // Recovery
    // ------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Deals with the journals left in <paramref name="journalDir"/>: a sealed one is removed; an unsealed one (a crash)
    /// is taken back when it is younger than <see cref="ReplayWindow"/> and set aside as ".stale" otherwise; a ".pending"
    /// one (a rollback that could not finish) is retried. Whatever still cannot be taken back is set aside as ".failed".
    /// Nothing below a root <paramref name="isAvailable"/> refuses is touched (such a journal stays for later).
    /// </summary>
    public static RecoveryReport RecoverAll(string journalDir, ILogger logger, Func<string, bool>? isAvailable = null, DateTime? now = null)
    {
        if (!Directory.Exists(journalDir))
        {
            return new RecoveryReport(0, 0, 0);
        }

        var available = isAvailable ?? (_ => true);
        var clock = now ?? DateTime.UtcNow;
        int takenBack = 0, stale = 0, failed = 0;
        var files = Directory.EnumerateFiles(journalDir, "*.jsonl").Concat(Directory.EnumerateFiles(journalDir, "*.pending"))
            .OrderBy(f => f, StringComparer.Ordinal).ToList();
        foreach (var file in files)
        {
            try
            {
                var (ops, committed) = ReadJournal(file);
                if (committed || ops.Count == 0)
                {
                    File.Delete(file);
                    continue;
                }

                var pending = file.EndsWith(".pending", StringComparison.Ordinal);
                var age = clock - File.GetLastWriteTimeUtc(file);
                if (!pending && age > ReplayWindow)
                {
                    logger.LogWarning("An interrupted library update ({File}, {Count} change(s)) is {Minutes} minutes old; it is set aside, not replayed", Path.GetFileName(file), ops.Count, (int)age.TotalMinutes);
                    SetAside(file, ".stale", logger);
                    stale++;
                    continue;
                }

                if (ops.Any(op => !available(op.Path)))
                {
                    // A disk that is not there: try again later, touch nothing now.
                    logger.LogWarning("An interrupted library update ({File}) names a folder that is unavailable right now; it waits", Path.GetFileName(file));
                    continue;
                }

                logger.LogWarning("Taking back {Count} change(s) of an interrupted library update ({File})", ops.Count, Path.GetFileName(file));
                if (Undo(ops, logger, available))
                {
                    File.Delete(file);
                    takenBack++;
                }
                else
                {
                    logger.LogWarning("Some changes of {File} could not be taken back; it is set aside as failed", Path.GetFileName(file));
                    SetAside(file, ".failed", logger);
                    failed++;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(ex, "Could not recover the change journal {File}", file);
            }
        }

        return new RecoveryReport(takenBack, stale, failed);
    }

    /// <summary>True when the folder holds journals that still have to be retried (".pending" or an unsealed ".jsonl").</summary>
    public static bool HasWork(string journalDir) =>
        Directory.Exists(journalDir) &&
        (Directory.EnumerateFiles(journalDir, "*.pending").Any() || Directory.EnumerateFiles(journalDir, "*.jsonl").Any());

    /// <summary>The journals set aside for a person to look at (".failed" and ".stale").</summary>
    public static IReadOnlyList<string> SetAsideJournals(string journalDir) =>
        Directory.Exists(journalDir)
            ? Directory.EnumerateFiles(journalDir, "*.failed").Concat(Directory.EnumerateFiles(journalDir, "*.stale")).Select(Path.GetFileName).OfType<string>().OrderBy(n => n, StringComparer.Ordinal).ToList()
            : Array.Empty<string>();

    private static (List<JournalOp> Ops, bool Committed) ReadJournal(string file)
    {
        var ops = new List<JournalOp>();
        foreach (var line in File.ReadLines(file))
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            JournalOp? op;
            try
            {
                op = JsonSerializer.Deserialize<JournalOp>(line, JsonOptions);
            }
            catch (JsonException)
            {
                // A line cut short by the crash: the change it announced was never started.
                break;
            }

            if (op == null)
            {
                continue;
            }

            if (op.Op == "commit")
            {
                return (ops, true);
            }

            if (op.Op == "mtime")
            {
                var written = ops.LastOrDefault(o => RootPolicy.PathEquals(o.Path, op.Path) && o.Op is "create" or "overwrite");
                if (written != null)
                {
                    written.M = op.M;
                }

                continue;
            }

            if (op.Op != "begin")
            {
                ops.Add(op);
            }
        }

        return (ops, false);
    }

    // ------------------------------------------------------------------------------------------------------------
    // Internals
    // ------------------------------------------------------------------------------------------------------------

    private static bool Undo(IReadOnlyList<JournalOp> ops, ILogger logger, Func<string, bool> available)
    {
        var complete = true;
        for (var i = ops.Count - 1; i >= 0; i--)
        {
            var op = ops[i];
            try
            {
                RemoveTemporaries(op.Path);
                if (!available(op.Path))
                {
                    complete = false;
                    logger.LogWarning("Not taking back the change to {Path} ({Op}): its folder is unavailable right now", op.Path, op.Op);
                    continue;
                }

                var parent = Path.GetDirectoryName(op.Path);
                switch (op.Op)
                {
                    case "create":
                        // Only what this transaction wrote and nobody touched since.
                        if (File.Exists(op.Path) && Matches(op.Path, op.New) && WrittenBy(op))
                        {
                            File.Delete(op.Path);
                        }

                        break;
                    case "overwrite":
                        if (op.Old != null && File.Exists(op.Path) && Matches(op.Path, op.New) && WrittenBy(op))
                        {
                            File.WriteAllBytes(op.Path, Convert.FromBase64String(op.Old));
                        }

                        break;
                    case "delete":
                        if (op.Old != null && !File.Exists(op.Path))
                        {
                            if (string.IsNullOrEmpty(parent) || !Directory.Exists(parent))
                            {
                                // Never a folder to put a file back.
                                complete = false;
                                logger.LogWarning("Cannot put back {Path}: its folder is gone", op.Path);
                                break;
                            }

                            File.WriteAllBytes(op.Path, Convert.FromBase64String(op.Old));
                        }

                        break;
                    case "mkdir":
                        if (Directory.Exists(op.Path) && !Directory.EnumerateFileSystemEntries(op.Path).Any())
                        {
                            Directory.Delete(op.Path, recursive: false);
                        }

                        break;
                    case "rmdir":
                        if (!Directory.Exists(op.Path))
                        {
                            if (string.IsNullOrEmpty(parent) || !Directory.Exists(parent))
                            {
                                complete = false;
                                logger.LogWarning("Cannot put back the folder {Path}: its parent is gone", op.Path);
                                break;
                            }

                            Directory.CreateDirectory(op.Path);
                        }

                        break;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException)
            {
                complete = false;
                logger.LogWarning(ex, "Could not take back the change to {Path} ({Op})", op.Path, op.Op);
            }
        }

        return complete;
    }

    // The file still carries the modification time this transaction's write gave it (journaled after the write), or,
    // for a journal cut before that, one from around the time the change was journaled: not a later write by someone.
    private static bool WrittenBy(JournalOp op)
    {
        try
        {
            var mtime = File.GetLastWriteTimeUtc(op.Path);
            if (op.M != null)
            {
                return Math.Abs((mtime - new DateTime(op.M.Value, DateTimeKind.Utc)).TotalSeconds) < 1;
            }

            return op.T == null || mtime <= new DateTime(op.T.Value, DateTimeKind.Utc) + WriteSkew;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    // A crash between writing the temporary file and moving it into place leaves ".{name}.{guid}.tmp" behind.
    private static void RemoveTemporaries(string path)
    {
        try
        {
            var dir = Path.GetDirectoryName(path);
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir))
            {
                return;
            }

            foreach (var temporary in Directory.EnumerateFiles(dir, "." + Path.GetFileName(path) + ".*.tmp"))
            {
                File.Delete(temporary);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            // best effort
        }
    }

    private static void SetAside(string? path, string suffix, ILogger logger)
    {
        if (path == null || !File.Exists(path))
        {
            return;
        }

        try
        {
            var stem = path;
            foreach (var known in new[] { ".jsonl", ".pending" })
            {
                if (stem.EndsWith(known, StringComparison.Ordinal))
                {
                    stem = stem[..^known.Length];
                }
            }

            File.Move(path, stem + suffix, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Could not set the change journal {File} aside", path);
        }
    }

    private static bool Matches(string path, string? fingerprint)
    {
        if (fingerprint == null)
        {
            return false;
        }

        try
        {
            return string.Equals(Fingerprint(File.ReadAllBytes(path)), fingerprint, StringComparison.Ordinal);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static byte[]? ReadForJournal(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (info.Length > MaxJournaledFileBytes)
            {
                return null;
            }

            return File.ReadAllBytes(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    // A .strm is the stream address alone, as players that take its first line for the URL expect: UTF-8 without a BOM.
    // Every other file (NFO) is written with the BOM, as the plugin always has. The text comparison ignores a BOM, so an
    // existing file is never rewritten only for it.
    internal static bool ByteOrderMarkFor(string path) => !path.EndsWith(".strm", StringComparison.OrdinalIgnoreCase);

    internal static byte[] Encode(string content, bool byteOrderMark = true)
    {
        var preamble = byteOrderMark ? Encoding.UTF8.GetPreamble() : Array.Empty<byte>();
        var body = Encoding.UTF8.GetBytes(content);
        var bytes = new byte[preamble.Length + body.Length];
        preamble.CopyTo(bytes, 0);
        body.CopyTo(bytes, preamble.Length);
        return bytes;
    }

    // The text of a file as File.ReadAllText reads it (a UTF-8 BOM is not part of the text).
    private static string Decode(byte[] bytes)
    {
        var preamble = Encoding.UTF8.GetPreamble();
        var start = bytes.Length >= preamble.Length && bytes.AsSpan(0, preamble.Length).SequenceEqual(preamble) ? preamble.Length : 0;
        return Encoding.UTF8.GetString(bytes, start, bytes.Length - start);
    }

    private static string Fingerprint(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    // The file's real modification time after the write, journaled: taking back compares with it exactly.
    private void NoteWritten(string path)
    {
        try
        {
            var mtime = File.GetLastWriteTimeUtc(path).Ticks;
            var op = _ops.LastOrDefault(o => RootPolicy.PathEquals(o.Path, path) && o.Op is "create" or "overwrite");
            if (op != null)
            {
                op.M = mtime;
            }

            WriteLine(new JournalOp { Op = "mtime", Path = path, M = mtime });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogDebug(ex, "Could not journal the modification time of {File}", path);
        }
    }

    private void NoteFile(string path, string? content, bool written = true)
    {
        _finalState[path] = written ? content ?? string.Empty : null;
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
        {
            _changedDirs.Add(dir);
        }
    }

    private void Record(JournalOp op)
    {
        if (_done)
        {
            throw new InvalidOperationException("The transaction is already finished.");
        }

        if (_journal == null)
        {
            Directory.CreateDirectory(_journalDir);
            _journalPath = Path.Combine(_journalDir, $"{DateTime.UtcNow:yyyyMMddHHmmssfff}-{Guid.NewGuid():N}.jsonl");
            _journal = new FileStream(_journalPath, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
            WriteLine(new JournalOp { Op = "begin", Path = Label });
        }

        op.T = DateTime.UtcNow.Ticks;
        WriteLine(op);
        _ops.Add(op);
        NoteBeforeChange(op);
    }

    private void WriteLine(JournalOp op)
    {
        var line = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(op, JsonOptions) + "\n");
        _journal!.Write(line, 0, line.Length);

        // On disk before the change it announces is made: a power cut must not leave a change without its journal.
        _journal.Flush(flushToDisk: true);
    }

    private void CloseAndDeleteJournal()
    {
        try
        {
            _journal?.Dispose();
            _journal = null;
            if (_journalPath != null && File.Exists(_journalPath))
            {
                File.Delete(_journalPath);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogDebug(ex, "Could not remove the change journal {File}", _journalPath);
        }
    }

    private sealed class JournalOp
    {
        [JsonPropertyName("op")]
        public string Op { get; set; } = string.Empty;

        [JsonPropertyName("path")]
        public string Path { get; set; } = string.Empty;

        /// <summary>When the change was journaled (UTC ticks), just before it was made.</summary>
        [JsonPropertyName("t")]
        public long? T { get; set; }

        /// <summary>The file's modification time right after the write (UTC ticks).</summary>
        [JsonPropertyName("m")]
        public long? M { get; set; }

        /// <summary>SHA-256 of the bytes written.</summary>
        [JsonPropertyName("new")]
        public string? New { get; set; }

        /// <summary>Base64 of the bytes that were there before.</summary>
        [JsonPropertyName("old")]
        public string? Old { get; set; }
    }
}
