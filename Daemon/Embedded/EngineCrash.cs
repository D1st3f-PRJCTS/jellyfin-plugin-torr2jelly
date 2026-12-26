using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.Torr2Jelly.Daemon.Embedded;

/// <summary>
/// Recognises a Go crash in what the engine writes to stderr. The Go runtime exits with code 2 after a panic, the same
/// code the engine uses for a bad configuration; a crash must be restarted at once, a bad configuration must not be
/// hammered.
/// </summary>
internal static class EngineCrash
{
    internal enum Line
    {
        Other,

        /// <summary><c>panic: …</c> or <c>fatal error: …</c>: the first line of a crash.</summary>
        Start,

        /// <summary><c>goroutine 123 [running]:</c>: the stack dump that follows a crash.</summary>
        GoroutineDump
    }

    private static readonly Regex Goroutine = new(@"^goroutine \d+ \[", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public static Line Classify(string? line)
    {
        var text = (line ?? string.Empty).TrimStart().TrimStart('"');
        if (text.StartsWith("panic: ", System.StringComparison.Ordinal) ||
            text.StartsWith("fatal error: ", System.StringComparison.Ordinal))
        {
            return Line.Start;
        }

        return Goroutine.IsMatch(text) ? Line.GoroutineDump : Line.Other;
    }
}
