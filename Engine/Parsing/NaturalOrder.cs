using System;
using System.Collections.Generic;

namespace Jellyfin.Plugin.Torr2Jelly.Engine;

/// <summary>
/// Orders names the way people number files: "Show 2" before "Show 10" (runs of ASCII digits compare as numbers,
/// everything else ordinally). Used where files without episode markers are numbered by their order (audit S2: "1, 10,
/// 11, 2 серія" were numbered E1, E2, E3, E4).
/// </summary>
public sealed class NaturalOrder : IComparer<string>
{
    public static readonly NaturalOrder Instance = new();

    public int Compare(string? x, string? y)
    {
        if (ReferenceEquals(x, y))
        {
            return 0;
        }

        if (x == null)
        {
            return -1;
        }

        if (y == null)
        {
            return 1;
        }

        int i = 0, j = 0;
        while (i < x.Length && j < y.Length)
        {
            if (char.IsAsciiDigit(x[i]) && char.IsAsciiDigit(y[j]))
            {
                var si = i;
                var sj = j;
                while (i < x.Length && char.IsAsciiDigit(x[i])) i++;
                while (j < y.Length && char.IsAsciiDigit(y[j])) j++;
                var a = x.AsSpan(si, i - si).TrimStart('0');
                var b = y.AsSpan(sj, j - sj).TrimStart('0');
                if (a.Length != b.Length)
                {
                    return a.Length.CompareTo(b.Length);
                }

                var digits = a.SequenceCompareTo(b);
                if (digits != 0)
                {
                    return digits;
                }

                // Same number: fewer leading zeros first, so the order is total.
                var zeros = (i - si).CompareTo(j - sj);
                if (zeros != 0)
                {
                    return zeros;
                }

                continue;
            }

            var c = x[i].CompareTo(y[j]);
            if (c != 0)
            {
                return c;
            }

            i++;
            j++;
        }

        return (x.Length - i).CompareTo(y.Length - j);
    }
}
