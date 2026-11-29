using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Snacks.MediaServer.Library.Classification;

/// <summary>
///     Title normalization shared by classification, identity keys and browse sorting.
///     <list type="bullet">
///         <item><see cref="Normalize"/> → <c>CatalogItem.NormalizedTitle</c> and every identity hash.</item>
///         <item><see cref="SortTitle"/> → <c>CatalogItem.SortTitle</c> (for example <c>"Dune: Part Two"</c> → <c>"dune part two"</c>).</item>
///     </list>
///     Both are pure and culture-invariant; changing them changes local identity keys, so they are
///     versioned only through a deliberate re-key migration.
/// </summary>
public static partial class TitleNormalizer
{
    /// <summary> Dots inside a single-letter acronym (<c>S.H.I.E.L.D.</c>, <c>A.I.</c>) — removed so the letters join. </summary>
    [GeneratedRegex(@"(?<=(?:^|[^\p{L}\p{N}])\p{L})\.(?=\p{L}(?:[^\p{L}\p{N}]|$))")]
    private static partial Regex AcronymDot();

    /// <summary> Apostrophe-like characters, removed without a gap (<c>Director's</c> → <c>directors</c>). </summary>
    private const string Apostrophes = "'’‘`´ʼ";

    /// <summary> Leading English articles stripped by <see cref="SortTitle"/>. </summary>
    private static readonly string[] LeadingArticles = ["the ", "a ", "an "];

    /// <summary>
    ///     Latin letters that NFKD does not decompose but users type without the stroke/ligature
    ///     (<c>Ø</c>, <c>Æ</c>, <c>ß</c> …), folded after lower-casing so "Ølstykke" and "Olstykke" agree.
    /// </summary>
    private static readonly Dictionary<char, string> LetterFolds = new()
    {
        ['ø'] = "o", ['ł'] = "l", ['đ'] = "d", ['ħ'] = "h", ['ı'] = "i", ['ŀ'] = "l",
        ['æ'] = "ae", ['œ'] = "oe", ['ß'] = "ss", ['þ'] = "th", ['ð'] = "d",
    };

    /******************************************************************
     *  NormalizedTitle
     ******************************************************************/

    /// <summary>
    ///     NFKD → diacritics removed → <c>&amp;</c> becomes <c>and</c> → apostrophes and acronym
    ///     dots removed → every other non-letter/non-digit becomes a space → whitespace collapsed →
    ///     lower-case (invariant) → stroke/ligature letters folded (<c>ø</c>→<c>o</c>, <c>æ</c>→<c>ae</c>,
    ///     <c>ß</c>→<c>ss</c>). Digits and non-Latin letters are kept. A title consisting only
    ///     of symbols falls back to its trimmed, lower-cased form so distinct symbol titles do not
    ///     collapse to the same empty key.
    /// </summary>
    /// <param name="title"> Display title (may be <see langword="null"/>). </param>
    /// <returns> The normalized title, or <c>""</c> for a blank input. </returns>
    public static string Normalize(string? title)
    {
        if (string.IsNullOrWhiteSpace(title)) return "";
        var text = AcronymDot().Replace(title.Trim(), "").Replace("&", " and ");
        text = text.Normalize(NormalizationForm.FormKD);

        var builder = new StringBuilder(text.Length);
        var pendingSpace = false;
        foreach (var rune in text.EnumerateRunes())
        {
            var category = Rune.GetUnicodeCategory(rune);
            if (category is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark)
                continue;
            if (rune.IsBmp && Apostrophes.Contains((char)rune.Value))
                continue;
            if (Rune.IsLetterOrDigit(rune))
            {
                if (pendingSpace && builder.Length > 0) builder.Append(' ');
                pendingSpace = false;
                var lower = Rune.ToLowerInvariant(rune);
                if (lower.IsBmp && LetterFolds.TryGetValue((char)lower.Value, out var folded)) builder.Append(folded);
                else builder.Append(lower.ToString());
            }
            else
            {
                pendingSpace = true;
            }
        }

        return builder.Length > 0 ? builder.ToString() : title.Trim().ToLowerInvariant();
    }

    /******************************************************************
     *  SortTitle
     ******************************************************************/

    /// <summary>
    ///     <see cref="Normalize"/> with one leading English article (<c>the</c>/<c>a</c>/<c>an</c>)
    ///     removed when something follows it; otherwise the normalized title unchanged.
    /// </summary>
    /// <param name="title"> Display title. </param>
    public static string SortTitle(string? title)
    {
        var normalized = Normalize(title);
        foreach (var article in LeadingArticles)
        {
            if (normalized.Length > article.Length && normalized.StartsWith(article, StringComparison.Ordinal))
                return normalized[article.Length..];
        }
        return normalized;
    }
}
