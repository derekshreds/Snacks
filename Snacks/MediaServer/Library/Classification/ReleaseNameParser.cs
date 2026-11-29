using System.Globalization;
using System.Text.RegularExpressions;

namespace Snacks.MediaServer.Library.Classification;

/// <summary>
///     Provider ids found in file/folder names (<c>{tmdb-603}</c>, <c>[tmdbid-603]</c>,
///     <c>{imdb-tt0133093}</c>, <c>{tvdb-81189}</c>).
/// </summary>
/// <param name="TmdbId"> TMDB id. </param>
/// <param name="ImdbId"> IMDb id (<c>tt…</c>, lower-case). </param>
/// <param name="TvdbId"> TheTVDB id. </param>
public sealed record ExternalIds(int? TmdbId = null, string? ImdbId = null, int? TvdbId = null)
{
    /// <summary> No ids. </summary>
    public static ExternalIds None { get; } = new();

    /// <summary> <see langword="true"/> when no id is set. </summary>
    public bool IsEmpty => TmdbId is null && ImdbId is null && TvdbId is null;

    /// <summary> This instance's ids, each missing one taken from <paramref name="fallback"/>. </summary>
    /// <param name="fallback"> Lower-priority ids. </param>
    public ExternalIds Or(ExternalIds? fallback)
        => fallback is null ? this : new ExternalIds(TmdbId ?? fallback.TmdbId, ImdbId ?? fallback.ImdbId, TvdbId ?? fallback.TvdbId);
}

/// <summary> Options shared by the classifiers. Deterministic for a given instance. </summary>
/// <param name="MaxYear">
///     Largest number accepted as a release year. A bare <c>2049</c> in <c>Galaxy.Run.2049.mkv</c>
///     is a title word while it lies in the future.
/// </param>
public sealed record ClassificationOptions(int MaxYear)
{
    /// <summary> Smallest number accepted as a release year. </summary>
    public const int MinYear = 1880;

    /// <summary> Options for "now": <see cref="MaxYear"/> = current UTC year + 1. </summary>
    public static ClassificationOptions CreateDefault() => new(DateTime.UtcNow.Year + 1);
}

/// <summary> Result of <see cref="ReleaseNameParser.Parse"/>. </summary>
/// <param name="Title"> Display title with ids, edition, year, quality tags, part and transcoder tags removed. </param>
/// <param name="Year"> Release year, when one was found. </param>
/// <param name="Edition"> Edition (<c>{edition-X}</c> verbatim, or a canonical name such as <c>Director's Cut</c>). </param>
/// <param name="PartNumber"> Stacked-part number (<c>cd1</c>, <c>part2</c>, <c>pt3</c>, <c>disc1</c>), when detected. </param>
/// <param name="Ids"> Provider ids tagged in the name. </param>
public sealed record ParsedReleaseName(string Title, int? Year, string? Edition, int? PartNumber, ExternalIds Ids);

/// <summary>
///     Parses one file or folder name (no extension, no path) into title / year / edition / part /
///     ids. Adapted from the prototype's <c>CatalogFilenameParser</c> and extended with:
///     Plex/Jellyfin id and edition tags, <c>[snacks]</c> stripping, explicit-vs-bare year rules,
///     edition suffixes and stacked parts. Pure and deterministic.
/// </summary>
public static partial class ReleaseNameParser
{
    /******************************************************************
     *  Patterns
     ******************************************************************/

    [GeneratedRegex(@"[\[{(]\s*(?<key>tmdbid|tmdb|imdbid|imdb|tvdbid|tvdb)\s*[-=:]\s*(?<value>tt\d{5,10}|\d{1,10})\s*[\]})]", RegexOptions.IgnoreCase)]
    private static partial Regex IdTag();

    [GeneratedRegex(@"\{\s*edition\s*[-=:]\s*(?<edition>[^}]+?)\s*\}", RegexOptions.IgnoreCase)]
    private static partial Regex EditionTag();

    [GeneratedRegex(@"^\s*\[[^\]]*\]\s*")]
    private static partial Regex LeadingGroup();

    /// <summary> Year in parentheses or brackets: <c>(2010)</c>, <c>[2010]</c>. </summary>
    [GeneratedRegex(@"[(\[]\s*(?<year>\d{4})\s*[)\]]")]
    private static partial Regex ExplicitYear();

    /// <summary> Bare four-digit number not glued to letters/digits. </summary>
    [GeneratedRegex(@"(?<![\p{L}\p{N}])(?<year>\d{4})(?![\p{L}\p{N}])")]
    private static partial Regex BareYear();

    /// <summary> Unambiguous release tags (resolution, source, codec): the title always ends before them. </summary>
    [GeneratedRegex(@"(?<![\p{L}\p{N}])(?:2160p|1080[pi]|720p|576[pi]|480[pi]|4k|blu-?ray|bdrip|brrip|bdremux|remux|web-?dl|webrip|hdtv|pdtv|dvdrip|dvdscr|hdrip|x26[45]|h\.?26[45]|hevc|xvid|divx|10bit)(?![\p{L}\p{N}])", RegexOptions.IgnoreCase)]
    private static partial Regex StrongQuality();

    /// <summary> Release tags that are also plausible title words: they cut only dotted release names. </summary>
    [GeneratedRegex(@"(?<![\p{L}\p{N}])(?:web|proper|repack|rerip|internal|limited|multi|subbed|dubbed|hdr10\+?|hdr|uhd|sdr|dv|dovi|amzn|nf|dsnp|hmax|atvp|aac|ac3|e-?ac-?3|ddp?5 1|dts(?:-?hd)?|truehd|atmos|avc|av1)(?![\p{L}\p{N}])", RegexOptions.IgnoreCase)]
    private static partial Regex WeakQuality();

    /// <summary> Stacked-part token anywhere after the year: <c>cd1</c>, <c>part 2</c>, <c>pt.3</c>, <c>disc1</c>. </summary>
    [GeneratedRegex(@"(?<![\p{L}\p{N}])(?:cd|dvd(?![ ._-]?[59](?![\p{N}]))|part|pt|disc|disk)[ ._-]?(?<part>\d{1,2})(?![\p{N}])", RegexOptions.IgnoreCase)]
    private static partial Regex PartAfterYear();

    /// <summary>
    ///     Trailing stacked-part token when the name has no year: <c>- cd1</c>, <c>.disc2</c>,
    ///     <c>part2</c> (attached digits only, so <c>… Part 2</c> stays a title).
    /// </summary>
    [GeneratedRegex(@"(?:[ ._-]+(?:cd|dvd|pt|disc|disk)[ ._-]?(?<part>\d{1,2})|[ ._-]*(?<![\p{L}])part(?<part>\d{1,2}))\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex TrailingPart();

    /// <summary> Edition phrases (canonicalized by <see cref="CanonicalEdition"/>). </summary>
    [GeneratedRegex(@"(?<![\p{L}\p{N}])(?:director['’]?s[ ._-]?cut|extended[ ._-]?(?:edition|cut|version)?|unrated(?:[ ._-]?(?:edition|cut))?|uncut|uncensored|theatrical(?:[ ._-]?(?:cut|edition|release|version))?|ultimate[ ._-]?(?:edition|cut)|final[ ._-]?cut|special[ ._-]?edition|collector['’]?s[ ._-]?edition|(?:\d{1,3}(?:st|nd|rd|th)[ ._-]?)?anniversary[ ._-]?edition|remastered|imax(?:[ ._-]?edition)?|criterion(?:[ ._-]?collection)?|redux|open[ ._-]?matte)(?![\p{L}\p{N}])", RegexOptions.IgnoreCase)]
    private static partial Regex EditionPhrase();

    /// <summary> Dots between single-letter tokens (acronyms) survive the dot→space conversion. </summary>
    [GeneratedRegex(@"(?<!(?:^|[^\p{L}\p{N}])\p{L})\.|\.(?!\p{L}(?:[^\p{L}\p{N}]|$))")]
    private static partial Regex SeparatorDot();

    [GeneratedRegex(@"[(\[{]\s*[)\]}]")]
    private static partial Regex EmptyBrackets();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();

    /******************************************************************
     *  Parsing
     ******************************************************************/

    /// <summary> Parses a file base name (no extension) or a folder name. </summary>
    /// <param name="name"> The name. </param>
    /// <param name="options"> Year bounds. </param>
    /// <param name="detectParts"> Look for stacked-part tokens (movies only). </param>
    public static ParsedReleaseName Parse(string name, ClassificationOptions options, bool detectParts = true)
    {
        ArgumentNullException.ThrowIfNull(options);
        var parsed = ParseCore(name ?? "", options, detectParts, stripLeadingGroup: true);
        // "[REC] (2007)": the bracket was the title, not a release group.
        // Only when stripping it left no usable title ("(2007)"); "[Group] 1917 (2019)" keeps the strip.
        return parsed.Title.Any(char.IsLetter) || parsed.Year != null
            ? parsed
            : ParseCore(name ?? "", options, detectParts, stripLeadingGroup: false);
    }

    private static ParsedReleaseName ParseCore(string name, ClassificationOptions options, bool detectParts, bool stripLeadingGroup)
    {
        var text = TranscoderTags.Strip(name);

        var ids = ExtractIds(ref text);
        string? edition = null;
        var editionTag = EditionTag().Match(text);
        if (editionTag.Success)
        {
            edition = editionTag.Groups["edition"].Value.Trim();
            text = EditionTag().Replace(text, "");
        }

        if (stripLeadingGroup) text = LeadingGroup().Replace(text, "");
        var dotted = IsDotted(text.Trim());
        text = NormalizeSeparators(text, dotted);

        // 1. Year: an explicit "(YYYY)" wins; otherwise a bare year only in a dotted release name or
        //    right before a release tag ("Movie Name 2010 1080p"). Never at index 0 ("1917").
        int? year = null;
        string title, after;
        var explicitYear = ExplicitYear().Matches(text).LastOrDefault(match => match.Index > 0 && IsYear(match.Groups["year"].Value, options));
        if (explicitYear != null)
        {
            year = int.Parse(explicitYear.Groups["year"].Value, CultureInfo.InvariantCulture);
            title = text[..explicitYear.Index];
            after = text[(explicitYear.Index + explicitYear.Length)..];
        }
        else
        {
            var strong = StrongQuality().Match(text);
            var region = strong.Success && strong.Index > 0 ? text[..strong.Index] : text;
            var bare = BareYear().Matches(region).LastOrDefault(match => match.Index > 0 && IsYear(match.Value, options));
            var acceptBare = bare != null && (dotted || (strong.Success && IsOnlyTrailer(region[(bare.Index + bare.Length)..])));
            if (acceptBare)
            {
                year = int.Parse(bare!.Value, CultureInfo.InvariantCulture);
                title = region[..bare.Index];
                after = text[(bare.Index + bare.Length)..];
            }
            else
            {
                title = region;
                after = strong.Success && strong.Index > 0 ? text[strong.Index..] : "";
                if (dotted)
                {
                    var weak = FirstReleaseWeakTag(title);
                    if (weak > 0) title = title[..weak];
                }
            }
        }

        // 2. Stacked part: after the year anywhere; without a year only as a trailing token.
        int? part = null;
        if (detectParts)
        {
            if (year != null)
            {
                var match = PartAfterYear().Matches(after).LastOrDefault();
                if (match != null) part = int.Parse(match.Groups["part"].Value, CultureInfo.InvariantCulture);
            }
            else
            {
                var match = TrailingPart().Match(title);
                if (match.Success && match.Index > 0)
                {
                    part = int.Parse(match.Groups["part"].Value, CultureInfo.InvariantCulture);
                    title = title[..match.Index];
                }
            }
        }

        // 3. Edition: from the text after the year, else a separated phrase ending the title.
        if (edition == null)
        {
            var match = EditionPhrase().Match(after);
            if (match.Success)
            {
                edition = CanonicalEdition(match.Value);
            }
            else
            {
                var trailing = TrailingEdition(title);
                if (trailing != null)
                {
                    edition = CanonicalEdition(trailing.Value.Phrase);
                    title = title[..trailing.Value.Index];
                }
            }
        }

        return new ParsedReleaseName(CleanTitle(title), year, edition, part, ids);
    }

    /// <summary>
    ///     Cleans free text that follows an episode marker into an episode title: separators
    ///     normalized, release tags and everything after them removed, edges trimmed.
    /// </summary>
    /// <param name="text"> Raw text (may be empty). </param>
    public static string CleanEpisodeTitle(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var cleaned = NormalizeSeparators(TranscoderTags.Strip(text), IsDotted(text.Trim()));
        var strong = StrongQuality().Match(cleaned);
        if (strong.Success) cleaned = cleaned[..strong.Index];
        if (IsDotted(text.Trim()))
        {
            var weak = FirstReleaseWeakTag(cleaned);
            if (weak >= 0) cleaned = cleaned[..weak];
        }
        return CleanTitle(cleaned);
    }

    /// <summary> Extracts and removes provider id tags from <paramref name="text"/>. </summary>
    /// <param name="text"> Name text; the tags are replaced with spaces. </param>
    public static ExternalIds ExtractIds(ref string text)
    {
        int? tmdb = null, tvdb = null;
        string? imdb = null;
        foreach (Match match in IdTag().Matches(text))
        {
            var key = match.Groups["key"].Value.ToLowerInvariant();
            var value = match.Groups["value"].Value;
            if (key.StartsWith("imdb", StringComparison.Ordinal))
            {
                if (value.StartsWith("tt", StringComparison.OrdinalIgnoreCase)) imdb ??= value.ToLowerInvariant();
                continue;
            }
            if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var number) || number <= 0) continue;
            if (key.StartsWith("tmdb", StringComparison.Ordinal)) tmdb ??= number;
            else tvdb ??= number;
        }
        text = IdTag().Replace(text, "");
        return new ExternalIds(tmdb, imdb, tvdb);
    }

    /// <summary> Final title cleanup: empty brackets removed, separators/brackets trimmed at the edges, spaces collapsed. </summary>
    /// <param name="title"> Raw title text. </param>
    public static string CleanTitle(string title)
    {
        var cleaned = EmptyBrackets().Replace(title, " ");
        cleaned = Whitespace().Replace(cleaned, " ").Trim(' ', '-', '–', '.', '_', ',', ':', ';', '+');
        // An opener left dangling at the end by a cut ("Movie (" before "(2010)" / "1080p)").
        cleaned = cleaned.TrimEnd('(', '[', '{', ' ', '-', '–', '.', '_');
        // Drop a dangling closing bracket whose opener was cut away with the year/quality tags.
        while (cleaned.Length > 0 && cleaned[^1] is ')' or ']' or '}' && Unbalanced(cleaned))
            cleaned = cleaned[..^1].TrimEnd(' ', '-', '.', '_');
        return Whitespace().Replace(cleaned, " ").Trim();
    }

    /******************************************************************
     *  Helpers
     ******************************************************************/

    /// <summary> <see langword="true"/> for a name using dots/underscores instead of spaces (a release name). </summary>
    /// <param name="text"> The name. </param>
    public static bool IsDotted(string text)
        => !text.Contains(' ') && (text.Contains('.') || text.Contains('_'));

    /// <summary> Underscores → spaces; in dotted names also dots → spaces, except inside acronyms (<c>S.H.I.E.L.D</c>). </summary>
    /// <param name="text"> The name. </param>
    /// <param name="dotted"> Whether <paramref name="text"/> is a dotted release name. </param>
    public static string NormalizeSeparators(string text, bool dotted)
    {
        var result = text.Replace('_', ' ');
        if (dotted) result = SeparatorDot().Replace(result, " ");
        return result;
    }

    /// <summary>
    ///     Index of the first weak release tag written in upper case (<c>PROPER</c>, <c>WEB</c>,
    ///     <c>AAC</c>, <c>HDR10+</c>), or -1. Release groups upper-case these tags; a capitalized
    ///     title word (<c>Charlottes.Web</c>) is not cut.
    /// </summary>
    private static int FirstReleaseWeakTag(string text)
    {
        foreach (Match match in WeakQuality().Matches(text))
        {
            if (match.Value.Any(char.IsLetter) && match.Value == match.Value.ToUpperInvariant()) return match.Index;
        }
        return -1;
    }

    private static bool IsYear(string value, ClassificationOptions options)
        => int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var year)
           && year >= ClassificationOptions.MinYear && year <= options.MaxYear;

    private static bool IsOnlyTrailer(string text)
        => string.IsNullOrWhiteSpace(EditionPhrase().Replace(text, " ").Trim(' ', '-', '.', '(', ')', '[', ']'));

    private static (int Index, string Phrase)? TrailingEdition(string title)
    {
        var trimmed = title.TrimEnd(' ', ')', ']', '-', '.');
        foreach (Match match in EditionPhrase().Matches(trimmed))
        {
            if (match.Index + match.Length != trimmed.Length || match.Index == 0) continue;
            // Only a separated suffix ("Movie - Director's Cut", "Movie (Extended Edition)") is an edition;
            // "The Extended Family" keeps its words.
            var before = title[..match.Index].TrimEnd();
            if (before.EndsWith('-') || before.EndsWith('–') || before.EndsWith('(') || before.EndsWith('['))
                return (before.TrimEnd('-', '–', '(', '[', ' ').Length, match.Value);
        }
        return null;
    }

    private static bool Unbalanced(string text)
    {
        var depth = 0;
        foreach (var character in text)
        {
            if (character is '(' or '[' or '{') depth++;
            else if (character is ')' or ']' or '}') depth--;
        }
        return depth < 0;
    }

    /// <summary> Canonical display name for a matched edition phrase. </summary>
    /// <param name="phrase"> The matched text (any case/separators). </param>
    public static string CanonicalEdition(string phrase)
    {
        var key = Whitespace().Replace(phrase.Replace('.', ' ').Replace('_', ' ').Replace('-', ' ').Replace("'", "").Replace("’", ""), " ").Trim().ToLowerInvariant();
        return key switch
        {
            "directors cut" or "directorscut" => "Director's Cut",
            "extended" => "Extended",
            "extended edition" or "extendededition" or "extended version" or "extendedversion" => "Extended Edition",
            "extended cut" or "extendedcut" => "Extended Cut",
            _ when key.StartsWith("unrated", StringComparison.Ordinal) => "Unrated",
            "uncut" => "Uncut",
            "uncensored" => "Uncensored",
            _ when key.StartsWith("theatrical", StringComparison.Ordinal) => "Theatrical Cut",
            "ultimate edition" or "ultimateedition" => "Ultimate Edition",
            "ultimate cut" or "ultimatecut" => "Ultimate Cut",
            "final cut" or "finalcut" => "Final Cut",
            "special edition" or "specialedition" => "Special Edition",
            "collectors edition" or "collectorsedition" => "Collector's Edition",
            _ when key.Contains("anniversary", StringComparison.Ordinal) => "Anniversary Edition",
            "remastered" => "Remastered",
            _ when key.StartsWith("imax", StringComparison.Ordinal) => "IMAX",
            _ when key.StartsWith("criterion", StringComparison.Ordinal) => "Criterion",
            "redux" => "Redux",
            "open matte" or "openmatte" => "Open Matte",
            _ => CultureInfo.InvariantCulture.TextInfo.ToTitleCase(key),
        };
    }
}
