using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace Jellyfin.Plugin.Torr2Jelly.Daemon.Embedded;

/// <summary>
/// Outcome of one pass that brings the .strm files to the current base: <paramref name="Rewritten"/> files changed;
/// afterwards <paramref name="OnOldBase"/> files are still on an old base (they could not be written) and
/// <paramref name="Unreadable"/> folders of the scope could not be read in full. The pass stays owed while any remain.
/// </summary>
public sealed record StreamBasePass(int Rewritten, int OnOldBase, int Unreadable)
{
    /// <summary>What still keeps the pass owed.</summary>
    public int Remaining => OnOldBase + Unreadable;
}

/// <summary>
/// Which stream base URLs the .strm files were written with. When the base changes (the backend is switched, the
/// engine port changes) the old one is kept here until a pass over the library found nothing left to rewrite, so an
/// interrupted pass, or a line a sync computed just before the switch, is fixed by the next pass.
/// </summary>
public sealed class StreamBaseHistory
{
    public string Current { get; set; } = string.Empty;

    public List<string> Previous { get; set; } = new();

    /// <summary>A pass is still owed: set by a switch, cleared by a pass that found nothing to rewrite.</summary>
    public bool Pending { get; set; }

    public DateTime? SwitchedUtc { get; set; }

    public DateTime? LastRunUtc { get; set; }

    public int LastRewritten { get; set; }

    public int LastFailed { get; set; }

    /// <summary>Of <see cref="LastFailed"/>, the folders that could not be read (retried less often when only they remain).</summary>
    public int LastUnreadable { get; set; }

    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    public static string NormalizeBase(string? value) => (value ?? string.Empty).Trim().TrimEnd('/');

    public static StreamBaseHistory Load(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                return JsonSerializer.Deserialize<StreamBaseHistory>(File.ReadAllText(path)) ?? new StreamBaseHistory();
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            // a broken file only loses the history of old bases; the current one comes from the settings
        }

        return new StreamBaseHistory();
    }

    public void Save(string path)
    {
        EnginePaths.WritePrivateFile(path, JsonSerializer.Serialize(this, Options));
    }

    /// <summary>Records a change of the base: the old one joins the bases still to be rewritten.</summary>
    public void Switch(string oldBase, string newBase, DateTime now)
    {
        var o = NormalizeBase(oldBase);
        var n = NormalizeBase(newBase);
        Previous.RemoveAll(b => string.Equals(NormalizeBase(b), n, StringComparison.OrdinalIgnoreCase));
        if (o.Length > 0 && !string.Equals(o, n, StringComparison.OrdinalIgnoreCase) &&
            !Previous.Any(b => string.Equals(NormalizeBase(b), o, StringComparison.OrdinalIgnoreCase)))
        {
            Previous.Add(o);
        }

        // Only a handful of bases ever existed; keep the newest.
        if (Previous.Count > 10)
        {
            Previous.RemoveRange(0, Previous.Count - 10);
        }

        Current = n;
        Pending = Previous.Count > 0;
        SwitchedUtc = now;
    }
}
