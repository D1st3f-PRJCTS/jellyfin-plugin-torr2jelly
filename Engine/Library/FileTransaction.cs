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

/// <summary>
/// Every change the engine makes to the library (a .strm, an .nfo, a poster, a folder) goes through one of these.
/// Before a change is made it is written to a journal on disk: the path, what is there now (the old bytes of a file that
/// is overwritten or deleted) and the fingerprint of what will be there. <see cref="Commit"/> seals the journal;
/// anything else (an exception, a cancellation, a crash of Jellyfin) takes the changes back in reverse order, and a
/// journal left behind by a crash is taken back at the next start (<see cref="RecoverAll"/>).
///
/// Taking back is careful: a file is only removed or restored when it still holds exactly what this transaction wrote,
/// so a later change by someone else is never undone. Nothing is journaled until the first change: a run that changes
/// nothing costs nothing.
/// </summary>
internal sealed class FileTransaction : IDisposable
{
    /// <summary>Largest file whose old bytes are kept for taking back an overwrite or a delete.</summary>
    public const int MaxJournaledFileBytes = 16 * 1024 * 1024;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly string _journalDir;
    private readonly ILogger _logger;
    private readonly List<JournalOp> _ops = new();
    private readonly HashSet<string> _changedDirs = new(RootPolicy.PathComparer);
    private readonly Dictionary<string, string?> _finalState = new(RootPolicy.PathComparer);
    private string? _journalPath;
    private FileStream? _journal;
    private bool _done;

    public FileTransaction(string journalDir, ILogger logger, string label)
    {
        _journalDir = journalDir;
        _logger = logger;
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

    // ------------------------------------------------------------------------------------------------------------
    // Changes
    // ------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Writes <paramref name="content"/> (UTF-8 with BOM, as the plugin always has) unless the file already holds exactly
    /// that text. Returns true when written.
    /// </summary>
    public async Task<bool> WriteTextIfChangedAsync(string path, string content, CancellationToken ct)
    {
        byte[]? old = null;
        if (File.Exists(path))
        {
            try
            {
                var existing = await File.ReadAllTextAsync(path, ct);
                if (string.Equals(existing, content, StringComparison.Ordinal))
                {
                    return false;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // unreadable: fall through and try to write
            }

            old = ReadForJournal(path);
        }

        ct.ThrowIfCancellationRequested();
        var bytes = Encode(content);
        EnsureDirectory(Path.GetDirectoryName(path)!);
        Record(old == null && !File.Exists(path)
            ? new JournalOp { Op = "create", Path = path, New = Fingerprint(bytes) }
            : new JournalOp { Op = "overwrite", Path = path, New = Fingerprint(bytes), Old = old == null ? null : Convert.ToBase64String(old) });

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
    }

    /// <summary>Takes back every change, newest first. Safe to call more than once.</summary>
    public void Rollback()
    {
        if (_done)
        {
            return;
        }

        _done = true;
        if (_ops.Count == 0)
        {
            CloseAndDeleteJournal();
            return;
        }

        var complete = Undo(_ops, _logger);
        _logger.LogInformation("Took back {Count} change(s) of '{Label}'{Partial}", _ops.Count, Label, complete ? string.Empty : " (some could not be taken back, see above)");
        _finalState.Clear();
        if (complete)
        {
            CloseAndDeleteJournal();
        }
        else
        {
            // Keep the journal: the next start tries again (only what still matches is touched).
            _journal?.Dispose();
            _journal = null;
        }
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
    /// Takes back the changes of every journal a crashed run left behind (journals that were sealed are only removed).
    /// Returns the number of journals taken back.
    /// </summary>
    public static int RecoverAll(string journalDir, ILogger logger)
    {
        if (!Directory.Exists(journalDir))
        {
            return 0;
        }

        var recovered = 0;
        foreach (var file in Directory.EnumerateFiles(journalDir, "*.jsonl").OrderBy(f => f, StringComparer.Ordinal).ToList())
        {
            try
            {
                var ops = new List<JournalOp>();
                var committed = false;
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
                        committed = true;
                        break;
                    }

                    if (op.Op != "begin")
                    {
                        ops.Add(op);
                    }
                }

                if (!committed && ops.Count > 0)
                {
                    logger.LogWarning("Taking back {Count} change(s) of an interrupted library update ({File})", ops.Count, Path.GetFileName(file));
                    if (!Undo(ops, logger))
                    {
                        logger.LogWarning("Some changes of {File} could not be taken back; the journal is kept", Path.GetFileName(file));
                        continue;
                    }

                    recovered++;
                }

                File.Delete(file);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(ex, "Could not recover the change journal {File}", file);
            }
        }

        return recovered;
    }

    // ------------------------------------------------------------------------------------------------------------
    // Internals
    // ------------------------------------------------------------------------------------------------------------

    private static bool Undo(IReadOnlyList<JournalOp> ops, ILogger logger)
    {
        var complete = true;
        for (var i = ops.Count - 1; i >= 0; i--)
        {
            var op = ops[i];
            try
            {
                switch (op.Op)
                {
                    case "create":
                        if (File.Exists(op.Path) && Matches(op.Path, op.New))
                        {
                            File.Delete(op.Path);
                        }

                        break;
                    case "overwrite":
                        if (op.Old == null)
                        {
                            break;
                        }

                        if (!File.Exists(op.Path) || Matches(op.Path, op.New))
                        {
                            File.WriteAllBytes(op.Path, Convert.FromBase64String(op.Old));
                        }

                        break;
                    case "delete":
                        if (op.Old != null && !File.Exists(op.Path))
                        {
                            var dir = Path.GetDirectoryName(op.Path);
                            if (!string.IsNullOrEmpty(dir))
                            {
                                Directory.CreateDirectory(dir);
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
                        Directory.CreateDirectory(op.Path);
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

    internal static byte[] Encode(string content)
    {
        var preamble = Encoding.UTF8.GetPreamble();
        var body = Encoding.UTF8.GetBytes(content);
        var bytes = new byte[preamble.Length + body.Length];
        preamble.CopyTo(bytes, 0);
        body.CopyTo(bytes, preamble.Length);
        return bytes;
    }

    private static string Fingerprint(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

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

        WriteLine(op);
        _ops.Add(op);
    }

    private void WriteLine(JournalOp op)
    {
        var line = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(op, JsonOptions) + "\n");
        _journal!.Write(line, 0, line.Length);
        _journal.Flush(flushToDisk: false);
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

        /// <summary>SHA-256 of the bytes written.</summary>
        [JsonPropertyName("new")]
        public string? New { get; set; }

        /// <summary>Base64 of the bytes that were there before.</summary>
        [JsonPropertyName("old")]
        public string? Old { get; set; }
    }
}
