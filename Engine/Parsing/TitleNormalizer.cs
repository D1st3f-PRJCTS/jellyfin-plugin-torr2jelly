using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace Jellyfin.Plugin.Torr2Jelly.Engine;

/// <summary>
/// The one way titles are compared: case, diacritics, apostrophes and punctuation do not matter. Replaces three
/// normalisers that disagreed (audit S3): the Ukrainian apostrophe U+02BC ("Сімʼя") is a modifier LETTER in Unicode, so
/// one of them kept it as part of the word while another dropped the ASCII apostrophe of "Сім'я", and the two never
/// met. Compatibility forms (fullwidth letters and digits, ligatures) fold to their plain form.
/// </summary>
public static class TitleNormalizer
{
    /// <summary>
    /// Apostrophes and their look-alikes, dropped inside words: ' ’ ‘ ʼ (U+02BC) ʹ (U+02B9) ʻ (U+02BB) ` ´ ′ (U+2032).
    /// </summary>
    public static bool IsApostrophe(char ch) => ch is '\'' or '\u2019' or '\u2018' or '\u02BC' or '\u02B9' or '\u02BB' or '`' or '\u00B4' or '\u2032';

    /// <summary>
    /// The words of a text: lowercase, without diacritics and apostrophes, split at everything that is not a letter or
    /// a digit ("Spider-Man: Brand New Day" gives spider, man, brand, new, day; "Сімʼя" and "Сім'я" both give сімя).
    /// When <paramref name="boundary"/> is given, it is emitted once for every run of part separators ( ) [ ] / |.
    /// </summary>
    public static List<string> Words(string? text, string? boundary = null)
    {
        var tokens = new List<string>();
        if (string.IsNullOrWhiteSpace(text))
        {
            return tokens;
        }

        var current = new StringBuilder();
        void Flush()
        {
            if (current.Length > 0)
            {
                tokens.Add(current.ToString());
                current.Clear();
            }
        }

        foreach (var ch in text.Normalize(NormalizationForm.FormKD))
        {
            var category = CharUnicodeInfo.GetUnicodeCategory(ch);
            if (category == UnicodeCategory.NonSpacingMark || IsApostrophe(ch))
            {
                continue;
            }

            if (char.IsLetterOrDigit(ch))
            {
                current.Append(char.ToLowerInvariant(ch));
                continue;
            }

            Flush();
            if (boundary != null && ch is '(' or ')' or '[' or ']' or '/' or '|' &&
                (tokens.Count == 0 || !ReferenceEquals(tokens[^1], boundary)))
            {
                tokens.Add(boundary);
            }
        }

        Flush();
        return tokens;
    }

    /// <summary>The words of <paramref name="text"/> joined by single spaces ("The Lord of the Rings: The Two Towers" → "the lord of the rings the two towers").</summary>
    public static string Normalize(string? text) => string.Join(' ', Words(text));

    /// <summary>Only the letters and digits, lowercase ("DAN DA DAN" and "Dandadan" both give "dandadan").</summary>
    public static string Compact(string? text) => string.Concat(Words(text));

    /// <summary>True when two titles are the same title (see <see cref="Normalize"/>).</summary>
    public static bool Same(string? a, string? b)
    {
        var left = Normalize(a);
        return left.Length > 0 && string.Equals(left, Normalize(b), StringComparison.Ordinal);
    }
}
