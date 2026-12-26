using System.Text.Json;
using MediaBrowser.Common.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Torr2Jelly.Engine;

/// <summary>One run of a background job (library sync, new-episode check, placeholder movies) as the status tab shows it.</summary>
public sealed class RunRecordDto
{
    public Guid Id { get; set; } = Guid.NewGuid();

    /// <summary>sync | episodes | movies | request.</summary>
    public string Kind { get; set; } = string.Empty;

    /// <summary>schedule | manual.</summary>
    public string Trigger { get; set; } = "schedule";

    public DateTime StartedUtc { get; set; }
    public DateTime? FinishedUtc { get; set; }

    /// <summary>running | ok | warning (finished, part failed) | failed | cancelled | skipped.</summary>
    public string Outcome { get; set; } = "running";

    /// <summary>What the run did, by stable key (checked, searched, added, synced, failed, waiting, ...).</summary>
    public Dictionary<string, int> Counts { get; set; } = new();

    /// <summary>Optional free-text detail (series names that got episodes, the first sync error).</summary>
    public string? Summary { get; set; }

    /// <summary>What went wrong, without links or keys (exception type, or a fixed code).</summary>
    public string? Error { get; set; }
}

/// <summary>
/// The last runs of the plugin's background jobs, kept in memory and in a small JSON file in the plugin data folder, so
/// the status tab can say when something last ran and whether it failed. Recording never throws: a journal that cannot
/// be written must not break the job it describes.
/// </summary>
public sealed class RunJournal
{
    private const int MaxRecords = 100;

    private readonly ILogger<RunJournal> _logger;
    private readonly string _path;
    private readonly object _lock = new();
    private List<RunRecordDto>? _records;

    public RunJournal(IApplicationPaths paths, ILogger<RunJournal> logger)
    {
        _logger = logger;
        _path = Path.Combine(paths.DataPath, "torr2jelly-runs.json");
    }

    /// <summary>Raised once a run has finished (any outcome). Handlers must not throw.</summary>
    public event Action<RunRecordDto>? Recorded;

    internal Func<DateTime> Clock { get; set; } = () => DateTime.UtcNow;

    /// <summary>Starts a run; dispose the scope when the job is done. A scope left open is recorded as cancelled.</summary>
    public RunScope Begin(string kind, string trigger = "schedule")
    {
        var record = new RunRecordDto { Kind = kind, Trigger = trigger, StartedUtc = Clock() };
        lock (_lock)
        {
            var records = Load();
            records.Insert(0, record);
            if (records.Count > MaxRecords)
            {
                records.RemoveRange(MaxRecords, records.Count - MaxRecords);
            }

            // Written at once: a run cut short by a crash then shows up as interrupted after the restart.
            Save();
        }

        return new RunScope(this, record);
    }

    /// <summary>The latest runs first (copies).</summary>
    public List<RunRecordDto> Recent(int max = 30)
    {
        lock (_lock)
        {
            return Load().Take(Math.Max(0, max)).Select(Copy).ToList();
        }
    }

    /// <summary>The latest finished run of <paramref name="kind"/>, or null.</summary>
    public RunRecordDto? LastFinished(string kind)
    {
        lock (_lock)
        {
            var found = Load().FirstOrDefault(r => r.Kind == kind && r.Outcome != "running");
            return found == null ? null : Copy(found);
        }
    }

    internal void Finish(RunRecordDto record, string outcome, Dictionary<string, int>? counts, string? summary, string? error)
    {
        RunRecordDto snapshot;
        lock (_lock)
        {
            record.Outcome = outcome;
            record.Counts = counts ?? new Dictionary<string, int>();
            record.Summary = Truncate(summary, 300);
            record.Error = Truncate(error, 300);
            record.FinishedUtc = Clock();
            snapshot = Copy(record);
            Save();
        }

        try
        {
            Recorded?.Invoke(snapshot);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "A run journal listener failed");
        }
    }

    /// <summary>A fixed, key-free description of a failure: the code of the plugin's own exceptions, else the type name.</summary>
    public static string Describe(Exception ex) => ex switch
    {
        TmdbException tmdb => "TMDb: " + tmdb.Code,
        DiscoveryException discovery => discovery.Code,
        OperationCanceledException => "cancelled",
        _ => ex.GetType().Name
    };

    private static RunRecordDto Copy(RunRecordDto r) => new()
    {
        Id = r.Id,
        Kind = r.Kind,
        Trigger = r.Trigger,
        StartedUtc = r.StartedUtc,
        FinishedUtc = r.FinishedUtc,
        Outcome = r.Outcome,
        Counts = new Dictionary<string, int>(r.Counts ?? new Dictionary<string, int>()),
        Summary = r.Summary,
        Error = r.Error
    };

    private static string? Truncate(string? text, int max) =>
        string.IsNullOrEmpty(text) ? text : text.Length <= max ? text : text[..max];

    private List<RunRecordDto> Load()
    {
        if (_records != null)
        {
            return _records;
        }

        try
        {
            if (File.Exists(_path))
            {
                var stored = JsonSerializer.Deserialize<List<RunRecordDto>>(File.ReadAllText(_path)) ?? new List<RunRecordDto>();

                // A run that was still going when Jellyfin stopped never finished.
                foreach (var r in stored.Where(r => r.Outcome == "running"))
                {
                    r.Outcome = "cancelled";
                    r.Error ??= "interrupted";
                }

                _records = stored.OrderByDescending(r => r.StartedUtc).Take(MaxRecords).ToList();
                return _records;
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            _logger.LogWarning("The run journal could not be read ({Type}); starting empty", ex.GetType().Name);
        }

        _records = new List<RunRecordDto>();
        return _records;
    }

    private void Save()
    {
        try
        {
            var temp = _path + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(Load()));
            File.Move(temp, _path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning("The run journal could not be written ({Type})", ex.GetType().Name);
        }
    }
}

/// <summary>An open run of <see cref="RunJournal"/>. Exactly one of the outcomes is recorded.</summary>
public sealed class RunScope : IDisposable
{
    private readonly RunJournal _journal;
    private readonly RunRecordDto _record;
    private int _done;

    internal RunScope(RunJournal journal, RunRecordDto record)
    {
        _journal = journal;
        _record = record;
    }

    public void Succeed(RunSummary summary) => Complete("ok", summary.Counts, summary.Text, null);

    /// <summary>The job finished, but part of it failed (some torrents could not be synced).</summary>
    public void Warn(RunSummary summary) => Complete("warning", summary.Counts, summary.Text, null);

    public void Skip(string? summary) => Complete("skipped", null, summary, null);

    public void Fail(Exception ex) =>
        Complete(ex is OperationCanceledException ? "cancelled" : "failed", null, null, RunJournal.Describe(ex));

    public void Dispose() => Complete("cancelled", null, null, "interrupted");

    private void Complete(string outcome, Dictionary<string, int>? counts, string? summary, string? error)
    {
        if (Interlocked.Exchange(ref _done, 1) == 0)
        {
            _journal.Finish(_record, outcome, counts, summary, error);
        }
    }
}

/// <summary>Counts and an optional detail line of a finished run.</summary>
public sealed record RunSummary(Dictionary<string, int> Counts, string? Text = null);

/// <summary>Builds the <see cref="RunSummary"/> of each job's report.</summary>
public static class RunSummaries
{
    public static RunSummary Episodes(EpisodesRunReport report) => new(
        new Dictionary<string, int> { ["checked"] = report.Checked, ["searched"] = report.Searched, ["added"] = report.Added },
        report.Changes.Count > 0 ? string.Join("; ", report.Changes.Take(5)) : null);

    public static RunSummary Movies(MoviesRunReport report) => new(
        new Dictionary<string, int> { ["checked"] = report.Checked, ["added"] = report.Added },
        report.Changes.Count > 0 ? string.Join("; ", report.Changes.Take(5)) : null);

    public static RunSummary Sync(FullSyncReport report) => new(
        new Dictionary<string, int>
        {
            ["synced"] = report.Synced,
            ["failed"] = report.Failed,
            ["waiting"] = report.SkippedNotReady
        },
        report.Errors.Count > 0 ? report.Errors[0] : null);
}
