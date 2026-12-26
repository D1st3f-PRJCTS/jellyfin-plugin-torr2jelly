using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.Torr2Jelly.Engine;

public static partial class TitleCleaner
{
    [GeneratedRegex(@"\b(19\d\d|20\d\d)\b", RegexOptions.Compiled)]
    private static partial Regex YearRegex();

    [GeneratedRegex(@"(?i)\(?\b(19\d\d|20\d\d)\s*[-–—]\s*(19\d\d|20\d\d)\b\)?", RegexOptions.Compiled)]
    private static partial Regex YearRangeRegex();

    [GeneratedRegex(@"(?i)\b(2160p|1080p|1080i|720p|576p|480p|4k|uhd|8k|bdremux|uhdremux|remux|bluray(-?remux)?|blu-ray(-?remux)?|bdrip|brrip|dvdrip|web-?dlrip|web-?rip|web-?dl|hdtvrip|hdtv|tvrip|satrip|camrip|telesync|x264|x265|h264|h265|hevc|avc|av1|xvid|divx|10bit|hdr|hdr10\+?|dv|dovi|dolby\s*vision|proper|repack|rerip|imax|ddp?5\.1|dd5\.1|ac3|dts(-hd)?|truehd|atmos|aac\d?|flac|mp3)\b", RegexOptions.Compiled)]
    private static partial Regex NoiseTokensRegex();

    [GeneratedRegex(@"\[[^\]]*\]", RegexOptions.Compiled)]
    private static partial Regex SquareBracketContentRegex();

    // Edition words: a year after one of them is the edition's ("Remastered 2017"), not the release year.
    [GeneratedRegex(@"(?i)\b(remaster(ed)?|restored|director'?s\s*cut|extended|unrated|uncut|theatrical|anniversary|edition|criterion|re-?release)\b", RegexOptions.Compiled)]
    private static partial Regex EditionWordsRegex();

    [GeneratedRegex(@"(?i)\s+a\.?k\.?a\.?\s+", RegexOptions.Compiled)]
    private static partial Regex AkaRegex();

    [GeneratedRegex(@"[._]+", RegexOptions.Compiled)]
    private static partial Regex DotsAndUnderscoresRegex();

    [GeneratedRegex(@"\s{2,}", RegexOptions.Compiled)]
    private static partial Regex MultipleSpacesRegex();

    [GeneratedRegex(@"(?i)\b(\d+x)?(ukr|eng|rus|pol|ger|fra)(\/(ukr|eng|rus|pol|ger|fra))*\b", RegexOptions.Compiled)]
    private static partial Regex AudioLangsRegex();

    [GeneratedRegex(@"(?i)\|\s*Sub\b.*$", RegexOptions.Compiled)]
    private static partial Regex SubtitleSuffixRegex();

    private static readonly Dictionary<string, string> TranslitMap = new(StringComparer.Ordinal)
    {
        ["А"] = "A", ["Б"] = "B", ["В"] = "V", ["Г"] = "H", ["Ґ"] = "G",
        ["Д"] = "D", ["Е"] = "E", ["Є"] = "Ye", ["Ж"] = "Zh", ["З"] = "Z",
        ["И"] = "Y", ["І"] = "I", ["Ї"] = "Yi", ["Й"] = "Y", ["К"] = "K",
        ["Л"] = "L", ["М"] = "M", ["Н"] = "N", ["О"] = "O", ["П"] = "P",
        ["Р"] = "R", ["С"] = "S", ["Т"] = "T", ["У"] = "U", ["Ф"] = "F",
        ["Х"] = "Kh", ["Ц"] = "Ts", ["Ч"] = "Ch", ["Ш"] = "Sh", ["Щ"] = "Shch",
        ["Ю"] = "Yu", ["Я"] = "Ya", ["ь"] = "", ["Ь"] = "", ["'"] = "", ["’"] = "",
        ["а"] = "a", ["б"] = "b", ["в"] = "v", ["г"] = "h", ["ґ"] = "g",
        ["д"] = "d", ["е"] = "e", ["є"] = "ye", ["ж"] = "zh", ["з"] = "z",
        ["и"] = "y", ["і"] = "i", ["ї"] = "yi", ["й"] = "y", ["к"] = "k",
        ["л"] = "l", ["м"] = "m", ["н"] = "n", ["о"] = "o", ["п"] = "p",
        ["р"] = "r", ["с"] = "s", ["т"] = "t", ["у"] = "u", ["ф"] = "f",
        ["х"] = "kh", ["ц"] = "ts", ["ч"] = "ch", ["ш"] = "sh", ["щ"] = "shch",
        ["ю"] = "yu", ["я"] = "ya"
    };

    public static string TransliterateUkrainianToLatin(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        var sb = new StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            var key = c.ToString();
            if (TranslitMap.TryGetValue(key, out var latin))
            {
                sb.Append(latin);
            }
            else
            {
                sb.Append(c);
            }
        }

        return sb.ToString();
    }

    public static string GetEnglishOrLatinTitle(string cleanTitle, string? originalTitle)
    {
        if (!string.IsNullOrWhiteSpace(originalTitle) && !originalTitle.Any(c => c >= 0x0400 && c <= 0x04FF))
        {
            return originalTitle.Trim();
        }

        if (!string.IsNullOrWhiteSpace(cleanTitle) && !cleanTitle.Any(c => c >= 0x0400 && c <= 0x04FF))
        {
            return cleanTitle.Trim();
        }

        var translit = TransliterateUkrainianToLatin(cleanTitle);
        return !string.IsNullOrWhiteSpace(translit) ? translit.Trim() : cleanTitle.Trim();
    }

    /// <summary>
    /// The title, an original title (the other half of "Укр назва / Original Title") and the year of a release name
    /// (audit S6). Rules, in order:
    /// <list type="number">
    /// <item>[...] tags go first, so a year inside them ("[Remastered 2017]") is never the year.</item>
    /// <item>A year range ("(2002-2007)") gives its first year; otherwise the year is the last one that comes before
    /// the first quality or edition word ("Terminator 2 1991 Remastered 2017" → 1991; "2001 A Space Odyssey 1968" →
    /// 1968), else the last one anywhere.</item>
    /// <item>Everything from the year on is release information and is cut ("Hellboy (2004) Director's Cut" →
    /// "Hellboy"); without a year, the name is cut at the first quality word, as long as that leaves a title.</item>
    /// <item>Season markers ("(S1)", "2 сезон", "S01E07"), audio tags and an "AKA ..." alias go.</item>
    /// </list>
    /// </summary>
    public static (string CleanTitle, string? OriginalTitle, int? Year) CleanTitleAndExtractYear(string rawTitle)
    {
        if (string.IsNullOrWhiteSpace(rawTitle))
        {
            return (string.Empty, null, null);
        }

        var text = rawTitle.Trim();
        var maxYear = DateTime.UtcNow.Year + 2;

        // 1. Square-bracket tags (tracker, group, audio, "[Remastered 2017]") go before anything is read from the name.
        var bracketMatches = SquareBracketContentRegex().Matches(text);
        if (bracketMatches.Count > 0)
        {
            var stripped = SquareBracketContentRegex().Replace(text, " ");
            if (stripped.Trim().Length >= 2)
            {
                text = stripped;
            }
        }

        // 2. The year, and where the title ends.
        int? extractedYear = null;
        var cutAt = -1;
        var yearRangeMatch = YearRangeRegex().Match(text);
        if (yearRangeMatch.Success &&
            int.TryParse(yearRangeMatch.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var startYear) &&
            startYear >= 1900 && startYear <= maxYear)
        {
            extractedYear = startYear;
            cutAt = yearRangeMatch.Index;
        }
        else
        {
            var firstNoise = NoiseTokensRegex().Match(text);
            var firstEdition = EditionWordsRegex().Match(text);
            var limit = Math.Min(firstNoise.Success ? firstNoise.Index : int.MaxValue, firstEdition.Success ? firstEdition.Index : int.MaxValue);
            Match? chosen = null;
            Match? lastAnywhere = null;
            foreach (Match m in YearRegex().Matches(text))
            {
                if (!int.TryParse(m.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var y) || y < 1900 || y > maxYear)
                {
                    continue;
                }

                lastAnywhere = m;
                if (m.Index < limit)
                {
                    chosen = m;
                }
            }

            chosen ??= lastAnywhere;
            if (chosen != null)
            {
                extractedYear = int.Parse(chosen.Value, NumberStyles.None, CultureInfo.InvariantCulture);
                cutAt = chosen.Index > 0 && text[chosen.Index - 1] == '(' ? chosen.Index - 1 : chosen.Index;
            }
        }

        if (cutAt > 0)
        {
            // 3. From the year on, it is release information.
            text = text[..cutAt];
        }
        else if (!extractedYear.HasValue)
        {
            // Without a year: cut at the first quality / release noise token.
            var noiseMatch = NoiseTokensRegex().Match(text);
            if (noiseMatch.Success && noiseMatch.Index > 2)
            {
                text = text[..noiseMatch.Index];
            }
        }

        // 4. Subtitle suffix ("| Sub Ukr/Eng"), season markers, audio language tags, other mentions of the year.
        text = SubtitleSuffixRegex().Replace(text, string.Empty);
        text = ReleaseNameParser.RemoveSeasonMarkers(text);
        text = AudioLangsRegex().Replace(text, string.Empty);
        if (extractedYear.HasValue && cutAt > 0)
        {
            text = Regex.Replace(text, @"\(?\b" + extractedYear.Value.ToString(CultureInfo.InvariantCulture) + @"\b\)?", " ");
        }
        else if (extractedYear.HasValue)
        {
            var yearStr = extractedYear.Value.ToString(CultureInfo.InvariantCulture);
            var yearIdx = text.LastIndexOf(yearStr, StringComparison.Ordinal);
            if (yearIdx >= 0)
            {
                text = text.Remove(yearIdx, yearStr.Length);
            }
        }

        // 5. "Title AKA Other Title": the first name is the title.
        var aka = AkaRegex().Match(text);
        if (aka.Success && aka.Index > 1)
        {
            text = text[..aka.Index];
        }

        // Clean dots and underscores
        text = DotsAndUnderscoresRegex().Replace(text, " ");
        text = text.Trim(' ', '-', '_', '.', '/', '\\', '(', ')', ':');
        text = MultipleSpacesRegex().Replace(text, " ").Trim();

        if (text.Length == 0 && extractedYear.HasValue && rawTitle.TrimStart().StartsWith(extractedYear.Value.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal))
        {
            // The title is the year ("2012"): keep it as the title.
            return (extractedYear.Value.ToString(CultureInfo.InvariantCulture), null, null);
        }

        // 6. Handle dual titles separated by "/" or "|"
        // e.g. "Матриця: Воскресіння / The Matrix Resurrections"
        string cleanTitle = text;
        string? originalTitle = null;

        var slashParts = text.Split(new[] { '/', '|' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(p => MultipleSpacesRegex().Replace(p.Trim(' ', '-', '_', '.', '(', ')'), " ").Trim())
            .Where(p => p.Length > 0)
            .ToList();
        if (slashParts.Count >= 2)
        {
            // "Укр назва / Інша укр назва / Original Title": the first Cyrillic part is the title, the last part without
            // Cyrillic the original. With no such pair, the first two parts as they come.
            static bool HasCyrillic(string part) => part.Any(c => c >= 0x0400 && c <= 0x04FF);
            var cyrillic = slashParts.FirstOrDefault(HasCyrillic);
            var latin = slashParts.LastOrDefault(p => !HasCyrillic(p));
            if (cyrillic != null && latin != null)
            {
                cleanTitle = cyrillic;
                originalTitle = latin;
            }
            else
            {
                cleanTitle = slashParts[0];
                originalTitle = slashParts[1];
            }
        }

        return (cleanTitle, originalTitle, extractedYear);
    }

    public static string FormatFolderTitle(string cleanTitle, int? year)
    {
        if (string.IsNullOrWhiteSpace(cleanTitle))
        {
            return year.HasValue ? $"({year.Value})" : string.Empty;
        }

        if (year.HasValue && !cleanTitle.Contains(year.Value.ToString(), StringComparison.Ordinal))
        {
            return $"{cleanTitle} ({year.Value})";
        }

        return cleanTitle;
    }

    /// <summary>Longest allowed single path segment (file or directory name), measured in UTF-8 bytes.</summary>
    public const int MaxSegmentBytes = 200;

    [GeneratedRegex(@"^(?<stem>.*?)(?<ext>\.[A-Za-z][A-Za-z0-9]{0,7})$", RegexOptions.Singleline)]
    private static partial Regex KnownExtensionRegex();

    /// <summary>
    /// Makes <paramref name="name"/> usable as exactly ONE path segment: path separators and reserved characters become
    /// spaces, control characters are removed, leading/trailing dots, dashes and spaces are trimmed, and the result is
    /// capped at <see cref="MaxSegmentBytes"/> UTF-8 bytes (a trailing extension such as ".strm" is kept).
    /// Never returns an empty string: an unusable name becomes "Untitled", or "Untitled {first 8 hash chars}" when a
    /// hash is supplied. Use <see cref="SanitizeFilenameOrEmpty"/> to chain several candidate names.
    /// </summary>
    public static string SanitizeFilename(string? name, string? hash = null)
    {
        var sanitized = SanitizeFilenameOrEmpty(name);
        return sanitized.Length > 0 ? sanitized : FallbackName(hash);
    }

    /// <summary>Same as <see cref="SanitizeFilename"/> but returns an empty string when nothing usable is left.</summary>
    public static string SanitizeFilenameOrEmpty(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return string.Empty;
        }

        var invalidChars = System.IO.Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(name.Length);

        foreach (var c in name)
        {
            if (c == ':' || c == '/' || c == '\\' || c == '|' || c == '*' || c == '?' || c == '"' || c == '<' || c == '>')
            {
                sb.Append(' ');
            }
            else if (char.IsControl(c))
            {
                // Tabs and line breaks keep neighbouring words apart; any other control character is dropped.
                if (char.IsWhiteSpace(c))
                {
                    sb.Append(' ');
                }
            }
            else if (char.GetUnicodeCategory(c) is UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator)
            {
                sb.Append(' ');
            }
            else if (!invalidChars.Contains(c))
            {
                sb.Append(c);
            }
        }

        var text = TrimName(MultipleSpacesRegex().Replace(sb.ToString(), " "));
        if (text.Length == 0)
        {
            return string.Empty;
        }

        return CapToByteLength(text, MaxSegmentBytes);
    }

    /// <summary>"Untitled", or "Untitled {first 8 chars}" when <paramref name="hash"/> is a usable hex string.</summary>
    public static string FallbackName(string? hash)
    {
        var h = hash?.Trim();
        if (!string.IsNullOrEmpty(h) && h.Length >= 8 && h[..8].All(Uri.IsHexDigit))
        {
            return $"Untitled {h[..8].ToLowerInvariant()}";
        }

        return "Untitled";
    }

    private static bool IsTrimChar(char c) => c == '.' || c == '-' || char.IsWhiteSpace(c);

    private static string TrimName(string text)
    {
        var start = 0;
        var end = text.Length;
        while (start < end && IsTrimChar(text[start]))
        {
            start++;
        }

        while (end > start && IsTrimChar(text[end - 1]))
        {
            end--;
        }

        return text.Substring(start, end - start);
    }

    private static string CapToByteLength(string text, int maxBytes)
    {
        if (Encoding.UTF8.GetByteCount(text) <= maxBytes)
        {
            return text;
        }

        var stem = text;
        var ext = string.Empty;
        var m = KnownExtensionRegex().Match(text);
        if (m.Success)
        {
            stem = m.Groups["stem"].Value;
            ext = m.Groups["ext"].Value;
        }

        var budget = maxBytes - Encoding.UTF8.GetByteCount(ext);
        var cut = new StringBuilder(stem.Length);
        var used = 0;
        foreach (var rune in stem.EnumerateRunes())
        {
            var len = rune.Utf8SequenceLength;
            if (used + len > budget)
            {
                break;
            }

            cut.Append(rune.ToString());
            used += len;
        }

        var trimmed = TrimName(cut.ToString());
        return trimmed.Length == 0 ? string.Empty : trimmed + ext;
    }

    public static string ExtractQualityTag(string rawTitle)
    {
        if (string.IsNullOrWhiteSpace(rawTitle))
        {
            return "1080p";
        }

        var matches = NoiseTokensRegex().Matches(rawTitle);

        var res = string.Empty;
        var hasRemux = false;
        var hasHdr = false;
        var hasDv = false;
        var is4K = false;
        var hasWebDl = false;

        foreach (Match m in matches)
        {
            var val = m.Value.ToLowerInvariant();
            if (val is "2160p" or "4k" or "uhd" or "uhdremux")
            {
                is4K = true;
            }
            else if (string.IsNullOrEmpty(res) && val is "1080p" or "1080i")
            {
                res = "1080p";
            }
            else if (string.IsNullOrEmpty(res) && val is "720p")
            {
                res = "720p";
            }

            if (val.Contains("remux") || val.Contains("bdremux") || val.Contains("uhdremux"))
            {
                hasRemux = true;
            }
            if (val is "hdr" or "hdr10" or "hdr10+")
            {
                hasHdr = true;
            }
            if (val is "dv" or "dovi" or "dolby vision")
            {
                hasDv = true;
            }
            if (val is "web-dl" or "webdl" or "web-dlrip" or "webrip")
            {
                hasWebDl = true;
            }
        }

        var parts = new List<string>();
        if (is4K)
        {
            parts.Add("4K");
        }
        else if (!string.IsNullOrEmpty(res))
        {
            parts.Add(res);
        }
        else
        {
            parts.Add("1080p");
        }

        if (hasDv)
        {
            parts.Add("DV");
        }
        else if (hasHdr)
        {
            parts.Add("HDR");
        }

        if (hasRemux)
        {
            parts.Add("Remux");
        }
        else if (hasWebDl)
        {
            parts.Add("WEB-DL");
        }

        return string.Join(" ", parts);
    }
}
