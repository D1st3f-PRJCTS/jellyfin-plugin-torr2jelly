using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.Torr2Jelly.Search;

/// <summary>One audio language the plugin knows how to recognise.</summary>
/// <param name="Code">ISO 639-1 ("uk"), the plugin's own name for the language.</param>
/// <param name="Label">ISO 639-2 in capitals ("UKR"), for short labels.</param>
/// <param name="TrackCodes">What a track's language field may say (ISO 639-1/639-2 codes, names).</param>
/// <param name="TrackWords">Word beginnings of a track's title that name the language ("Укр. дубляж"); one of two letters is a whole word.</param>
/// <param name="NameTokens">Whole words that name the language in a release name ("2xUkr/Eng").</param>
/// <param name="NameUk">The language's name in Ukrainian, for messages.</param>
public sealed record AudioLanguage(string Code, string Label, IReadOnlyList<string> TrackCodes, IReadOnlyList<string> TrackWords, IReadOnlyList<string> NameTokens, string NameUk);

/// <summary>
/// The audio languages the plugin recognises: in release names (which languages a release's audio and subtitles are
/// in), and in the tracks of a file (its .nfo, Jellyfin's streams). Only the language the user prefers
/// (<see cref="Configuration.PluginConfiguration.PreferredAudioLanguage"/>) ever decides anything; none is preferred
/// by default.
/// </summary>
public static class AudioLanguages
{
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(100);

    /// <summary>
    /// The languages, most common on the trackers in use first. Two-letter codes are never taken from release names
    /// ("It", "De" are words); "ua" is, as trackers write it ("Ukr/UA").
    /// </summary>
    public static IReadOnlyList<AudioLanguage> All { get; } = new[]
    {
        new AudioLanguage("uk", "UKR", new[] { "uk", "ukr", "ukrainian", "українська", "украинский" }, new[] { "ukr", "укр", "ua", "україн" },
            new[] { "ukr", "ua", "ukrainian", "укр", "українська", "українською", "українські" }, "українська"),
        new AudioLanguage("en", "ENG", new[] { "en", "eng", "english", "англійська", "английский" }, new[] { "eng", "англ", "english" },
            new[] { "eng", "english", "англ", "англійська" }, "англійська"),
        new AudioLanguage("pl", "POL", new[] { "pl", "pol", "polish", "польська", "польский" }, new[] { "pol", "поль", "polish", "polski" },
            new[] { "pol", "polish", "польська" }, "польська"),
        new AudioLanguage("de", "GER", new[] { "de", "ger", "deu", "german", "deutsch", "німецька", "немецкий" }, new[] { "ger", "deu", "нім", "german", "deutsch" },
            new[] { "ger", "deu", "german", "німецька" }, "німецька"),
        new AudioLanguage("fr", "FRE", new[] { "fr", "fre", "fra", "french", "français", "французька", "французский" }, new[] { "fre", "fra", "франц", "french" },
            new[] { "fre", "fra", "french", "французька" }, "французька"),
        new AudioLanguage("es", "SPA", new[] { "es", "spa", "spanish", "español", "іспанська", "испанский" }, new[] { "spa", "esp", "іспан", "spanish", "español" },
            new[] { "spa", "esp", "spanish", "іспанська" }, "іспанська"),
        new AudioLanguage("it", "ITA", new[] { "it", "ita", "italian", "italiano", "італійська", "итальянский" }, new[] { "ita", "італ", "italian", "italiano" },
            new[] { "ita", "italian", "італійська" }, "італійська"),
        new AudioLanguage("ja", "JPN", new[] { "ja", "jpn", "japanese", "японська", "японский" }, new[] { "jap", "jpn", "япон", "japanese" },
            new[] { "jap", "jpn", "japanese", "японська" }, "японська"),
        new AudioLanguage("ko", "KOR", new[] { "ko", "kor", "korean", "корейська", "корейский" }, new[] { "kor", "корей", "korean" },
            new[] { "kor", "korean", "корейська" }, "корейська"),
        new AudioLanguage("zh", "CHI", new[] { "zh", "chi", "zho", "chinese", "китайська", "китайский" }, new[] { "chn", "китай", "chinese", "mandarin", "cantonese" },
            new[] { "chn", "chinese", "китайська" }, "китайська"),
        new AudioLanguage("cs", "CZE", new[] { "cs", "cze", "ces", "czech", "чеська", "чешский" }, new[] { "cze", "чеськ", "czech" },
            new[] { "cze", "czech", "чеська" }, "чеська"),
        new AudioLanguage("pt", "POR", new[] { "pt", "por", "portuguese", "португальська", "португальский" }, new[] { "portug", "португ" },
            new[] { "portuguese", "португальська" }, "португальська"),
        new AudioLanguage("tr", "TUR", new[] { "tr", "tur", "turkish", "турецька", "турецкий" }, new[] { "turk", "турец" },
            new[] { "tur", "turkish", "турецька" }, "турецька"),
        new AudioLanguage("ru", "RUS", new[] { "ru", "rus", "russian", "російська", "русский" }, new[] { "rus", "рус", "russian", "росій" },
            new[] { "rus", "russian", "рус", "російська" }, "російська")
    };

    /// <summary>Track languages that say nothing about the language ("und", "mul"...).</summary>
    public static IReadOnlyCollection<string> Undetermined { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "", "und", "unk", "mis", "mul", "zxx" };

    private static readonly Dictionary<string, AudioLanguage> ByCode = All
        .SelectMany(l => l.TrackCodes.Append(l.Code).Append(l.Label).Select(c => (Code: c, Language: l)))
        .GroupBy(x => x.Code, StringComparer.OrdinalIgnoreCase)
        .ToDictionary(g => g.Key, g => g.First().Language, StringComparer.OrdinalIgnoreCase);

    // Each language's whole-word tokens in a release name; "2xUkr" counts (a digit and x before the word).
    private static readonly (AudioLanguage Language, Regex Pattern)[] NamePatterns = All
        .Select(l => (l, new Regex(@"(?:(?<=^|[^\p{L}])|(?<=\d[xх]))(?:" + string.Join("|", l.NameTokens.Select(Regex.Escape)) + @")(?=$|[^\p{L}])",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, RegexTimeout)))
        .ToArray();

    private static readonly Regex SubtitleWord = new(@"(?<!\p{L})(?:sub|subs|subtitles?|суб|субтитри|субтитрами)(?!\p{L})", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, RegexTimeout);
    private static readonly Regex SubtitleAhead = new(@"^[\s._-]*(?:sub|subs|subtitles?|суб|субтитри)(?!\p{L})", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, RegexTimeout);
    private static readonly char[] SegmentSeparators = { '|', '[', ']', '(', ')' };

    // Where the technical part of a release name starts: its year. A name without a year starts it at a season or episode
    // marker, a resolution, a source, a codec, a bracket or a "|". Language words before it are the title's (a Toloka
    // name's "(Сезон 1)" stands in its Ukrainian title, before the English one: only the year ends both).
    private static readonly Regex YearStart = new(@"(?<![\p{L}\d])(?:19|20)\d{2}(?!\d)", RegexOptions.CultureInvariant, RegexTimeout);

    private static readonly Regex TechStart = new(
        @"(?<![\p{L}\d])(?:s\d{1,2}(?:e\d{1,3})?(?!\p{L})|season|сезон|\d{3,4}[pi](?!\p{L})|web[ ._-]?(?:dl|rip)|(?:bd|br)[ ._-]?rip|blu[ ._-]?ray|remux|hdtv|hdrip|dvd[ ._-]?rip|x26[45]|h[ .]?26[45]|hevc)|[|\[]",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, RegexTimeout);

    // What may stand around language tokens in a group of their own: "(Ukr)", "[Ukr_Eng]", "(2xUkr/Eng)".
    private static readonly Regex GroupFiller = new(@"^[\s/._+,&|\-0-9xх]*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, RegexTimeout);

    // Between two languages of a list: a short run of separators with at least one that is not a space ("Russian English"
    // in a title is two words, "Ukr/Eng" is a list).
    private static readonly Regex ListSeparator = new(@"^(?=.*[/._+,&-])[\s/._+,&-]{1,3}$", RegexOptions.CultureInvariant, RegexTimeout);

    // Any language's token at the start of a text (after separators): "Sub" followed by one opens a subtitle list.
    private static readonly Regex LanguageAhead = new(
        @"^[\s._,:/-]*(?:" + string.Join("|", All.SelectMany(l => l.NameTokens).Distinct(StringComparer.OrdinalIgnoreCase).Select(Regex.Escape)) + @")(?=$|[^\p{L}])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, RegexTimeout);

    // "UKR Sub": the language right before "Sub" is the subtitles' one, unless "Sub" opens a list of languages of its own
    // ("Ukr.Eng.Sub.Ukr.Eng": English is audio, the list after "Sub" is the subtitles).
    private static bool SubtitlesFollow(string after)
    {
        var sub = SubtitleAhead.Match(after);
        return sub.Success && !LanguageAhead.IsMatch(after[sub.Length..]);
    }

    // Each language's word beginnings in a track title: at the start of a word only ("Digital" names no Italian, "Apollo"
    // no Polish); a two-letter one ("ua") is a whole word.
    private static readonly Dictionary<string, Regex> TrackWordPatterns = All.ToDictionary(
        l => l.Code,
        l => new Regex(@"(?<!\p{L})(?:" + string.Join("|", l.TrackWords.Select(w => Regex.Escape(w) + (w.Length <= 2 ? @"(?!\p{L})" : string.Empty))) + ")",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, RegexTimeout),
        StringComparer.Ordinal);

    /// <summary>The language for a code or name ("uk", "ukr", "UKR", "Ukrainian"); null when unknown.</summary>
    public static AudioLanguage? Find(string? code) =>
        !string.IsNullOrWhiteSpace(code) && ByCode.TryGetValue(code.Trim(), out var language) ? language : null;

    /// <summary>The ISO 639-1 code for a code or name, or an empty string for an unknown or empty one.</summary>
    public static string Normalize(string? code) => Find(code)?.Code ?? string.Empty;

    /// <summary>
    /// The languages a release name lists for its audio and for its subtitles, in the order the name gives them. A name
    /// usually lists the audio first and the subtitles after a separator ("2xUkr/Eng | Sub Ukr/Eng"): a language counts
    /// as subtitles when "Sub" precedes it in its own segment, or follows it right away without a list of its own
    /// ("UKR Sub"; but in "Ukr.Eng.Sub.Ukr.Eng" English is audio).
    /// </summary>
    public static (List<string> Audio, List<string> Subtitles) FromName(string? title)
    {
        var audio = new List<(int Index, string Code)>();
        var subtitles = new List<(int Index, string Code)>();
        var text = title ?? string.Empty;
        if (text.Length == 0 || text.Length > 2048)
        {
            return (new List<string>(), new List<string>());
        }

        try
        {
            var tokens = new List<(int Index, int Length, string Code)>();
            foreach (var (language, pattern) in NamePatterns)
            {
                foreach (Match token in pattern.Matches(text))
                {
                    tokens.Add((token.Index, token.Length, language.Code));
                }
            }

            // A language word in the title itself ("The English Ledger", "Russian Lanterns") names no audio: only the
            // technical part of the name lists languages, or a language list wherever it stands ("2xUkr", "Ukr/Eng"), a
            // group of languages of its own ("(Ukr)") or a language code at the very end ("Sample Movie Ukr").
            var techStart = YearStart.Match(text) is { Success: true } year ? year.Index
                : TechStart.Match(text) is { Success: true } start ? start.Index : text.Length;
            foreach (var token in tokens.Where(t => t.Index >= techStart || IsListed(t, tokens, text) || InLanguageGroup(t, tokens, text) || IsTrailingCode(t, text)))
            {
                var segmentStart = token.Index == 0 ? 0 : text.LastIndexOfAny(SegmentSeparators, token.Index - 1) + 1;
                var isSubtitle = SubtitleWord.IsMatch(text[segmentStart..token.Index]) || SubtitlesFollow(text[(token.Index + token.Length)..]);
                (isSubtitle ? subtitles : audio).Add((token.Index, token.Code));
            }
        }
        catch (RegexMatchTimeoutException)
        {
            // A pathological name: whatever was read so far stands.
        }

        static List<string> Ordered(List<(int Index, string Code)> found) => found.OrderBy(f => f.Index).Select(f => f.Code).Distinct(StringComparer.Ordinal).ToList();
        return (Ordered(audio), Ordered(subtitles));
    }

    // Whether a language token is written as part of a list of languages: a count before it ("2xUkr"), or another
    // language right next to it with nothing but separators between, one of them not a space ("Ukr/Eng", "UKR_ENG", "Ukr.Eng").
    private static bool IsListed((int Index, int Length, string Code) token, List<(int Index, int Length, string Code)> tokens, string text)
    {
        if (token.Index >= 2 && char.IsDigit(text[token.Index - 2]) && text[token.Index - 1] is 'x' or 'X' or 'х' or 'Х')
        {
            return true;
        }

        foreach (var other in tokens)
        {
            if (other.Index == token.Index)
            {
                continue;
            }

            var between = other.Index + other.Length <= token.Index
                ? text[(other.Index + other.Length)..token.Index]
                : token.Index + token.Length <= other.Index ? text[(token.Index + token.Length)..other.Index] : null;
            if (between != null && ListSeparator.IsMatch(between))
            {
                return true;
            }
        }

        return false;
    }

    // Whether a language token stands in a bracket group that holds nothing but languages ("(Ukr)", "[Ukr_Eng]").
    private static bool InLanguageGroup((int Index, int Length, string Code) token, List<(int Index, int Length, string Code)> tokens, string text)
    {
        var open = text.LastIndexOfAny(new[] { '(', '[' }, Math.Max(0, token.Index - 1));
        if (open < 0 || text.IndexOfAny(new[] { ')', ']' }, open, token.Index - open) >= 0)
        {
            return false;
        }

        var close = text.IndexOf(text[open] == '(' ? ')' : ']', token.Index + token.Length);
        if (close < 0)
        {
            return false;
        }

        // The group with every language token taken out must hold only separators (and a count like "2x").
        var rest = new System.Text.StringBuilder();
        var position = open + 1;
        foreach (var other in tokens.Where(t => t.Index > open && t.Index + t.Length <= close).OrderBy(t => t.Index))
        {
            if (other.Index >= position)
            {
                rest.Append(text, position, other.Index - position);
                position = other.Index + other.Length;
            }
        }

        rest.Append(text, position, close - position);
        return GroupFiller.IsMatch(rest.ToString());
    }

    // Whether a language token is a short code ("Ukr", "ENG", "UA", "укр") that ends the name: a full word ("Polish")
    // ending a title stays the title's.
    private static bool IsTrailingCode((int Index, int Length, string Code) token, string text)
    {
        var after = text[(token.Index + token.Length)..];
        return token.Length <= 3 && !after.Any(char.IsLetterOrDigit);
    }

    /// <summary>Whether a release name lists <paramref name="code"/> among its audio languages.</summary>
    public static bool HasAudio(string? title, string? code)
    {
        var language = Normalize(code);
        return language.Length > 0 && FromName(title).Audio.Contains(language, StringComparer.Ordinal);
    }

    /// <summary>
    /// Whether a track is in <paramref name="code"/>: by its language field when that names a known language (whatever
    /// its title says), otherwise by a word of its title that begins like the language's name ("Укр. дубляж", "English").
    /// </summary>
    public static bool TrackIs(string? trackLanguage, string? trackTitle, string? code)
    {
        var language = Find(code);
        if (language == null)
        {
            return false;
        }

        var field = (trackLanguage ?? string.Empty).Trim();
        if (field.Length > 0 && !Undetermined.Contains(field) && Find(field) is { } named)
        {
            return named.Code == language.Code;
        }

        try
        {
            return TrackWordPatterns[language.Code].IsMatch(trackTitle ?? string.Empty);
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }
    }

    /// <summary>The language's name for a message ("українська"), or the code itself.</summary>
    public static string NameOf(string? code) => Find(code)?.NameUk ?? (code ?? string.Empty);

    /// <summary>The language's short label ("UKR"), or the code in capitals.</summary>
    public static string LabelOf(string? code) => Find(code)?.Label ?? (code ?? string.Empty).ToUpperInvariant();
}
