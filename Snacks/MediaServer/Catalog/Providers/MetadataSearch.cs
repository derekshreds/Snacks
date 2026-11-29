using Snacks.MediaServer.Library.Classification;

namespace Snacks.MediaServer.Catalog.Providers;

/// <summary> A confident search match. </summary>
/// <param name="Result"> The chosen hit. </param>
/// <param name="YearRelaxed"> <see langword="true"/> when it matched only within ±1 year. </param>
/// <param name="Language"> Language of the search that matched. </param>
public sealed record MetadataSearchMatch(MetadataSearchResult Result, bool YearRelaxed, string Language);

/// <summary> Why <see cref="MetadataSearch.SearchAsync"/> did or did not find a confident match. </summary>
public enum MetadataSearchVerdict
{
    /// <summary> Exactly one title matched (<see cref="MetadataSearchOutcome.Match"/>). </summary>
    Matched,

    /// <summary> No title with this name (and year) exists at the provider. </summary>
    NotFound,

    /// <summary> Several distinct titles match equally well (<see cref="MetadataSearchOutcome.Candidates"/>): never guessed. </summary>
    Ambiguous,

    /// <summary> A movie without a year (or a blank title): not searched at all. </summary>
    NeedsYear,
}

/// <summary> The outcome of a confident search, with the competing candidates when ambiguous. </summary>
/// <param name="Verdict"> What happened. </param>
/// <param name="Match"> The match when <see cref="MetadataSearchVerdict.Matched"/>. </param>
/// <param name="Candidates"> The equally good candidates when <see cref="MetadataSearchVerdict.Ambiguous"/> (at most 5). </param>
public sealed record MetadataSearchOutcome(MetadataSearchVerdict Verdict, MetadataSearchMatch? Match, IReadOnlyList<MetadataSearchResult> Candidates)
{
    /// <summary> Nothing found. </summary>
    public static MetadataSearchOutcome NotFound { get; } = new(MetadataSearchVerdict.NotFound, null, []);
}

/// <summary>
///     The automatic-match rule over provider searches (the prototype's <c>ConfidentMatch</c>, extended): accept a
///     hit only when exactly one distinct title has the same normalized title (<see cref="TitleNormalizer.Normalize"/>,
///     the normalizer the scanner keys local titles with) and a matching year. Titles are compared first; a title
///     equal only to a candidate's <i>original</i> title is the fallback, used when no candidate's title matches
///     (a film named in its original language). Popularity is never used to break a tie — an ambiguous search stays
///     unmatched for the admin.
/// </summary>
public static class MetadataSearch
{
    /// <summary> The fallback search language (files are most often named in English). </summary>
    public const string EnglishLanguage = "en-US";

    /// <summary> Candidates reported for an ambiguous search. </summary>
    public const int MaxAmbiguousCandidates = 5;

    /// <summary>
    ///     Picks the single confident candidate, or <see langword="null"/>.
    ///     <list type="bullet">
    ///         <item>Movies require a year (avoids binding a remake or namesake); shows may omit it.</item>
    ///         <item>The year must be within <paramref name="yearTolerance"/> of the candidate's (release / first-air) year.</item>
    ///         <item>The title must normalize to the same string as <paramref name="title"/>; only when no candidate's
    ///         title does, a candidate's original title may.</item>
    ///     </list>
    /// </summary>
    /// <param name="candidates"> Search hits. </param>
    /// <param name="kind"> Movie or show. </param>
    /// <param name="title"> The local title. </param>
    /// <param name="year"> The local year. </param>
    /// <param name="yearTolerance"> 0 for the exact pass, 1 for the relaxed pass. </param>
    public static MetadataSearchResult? PickConfident(
        IReadOnlyList<MetadataSearchResult> candidates, MetadataMediaKind kind, string title, int? year, int yearTolerance = 0)
    {
        var tier = Tier(candidates, kind, title, year, yearTolerance);
        return tier.Count == 1 ? tier[0] : null;
    }

    /// <summary>
    ///     The candidates that compete for <paramref name="title"/>: distinct titles of <paramref name="kind"/> within the
    ///     year tolerance whose title normalizes equal to it — or, when there are none, whose original title does.
    ///     Empty for a blank title or a movie without a year.
    /// </summary>
    private static IReadOnlyList<MetadataSearchResult> Tier(
        IReadOnlyList<MetadataSearchResult> candidates, MetadataMediaKind kind, string title, int? year, int yearTolerance)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        var normalized = TitleNormalizer.Normalize(title);
        if (normalized.Length == 0 || (kind == MetadataMediaKind.Movie && year == null)) return [];

        var eligible = candidates
            .Where(candidate => candidate.Kind == kind
                                && (year == null || (candidate.Year is { } candidateYear && Math.Abs(candidateYear - year.Value) <= yearTolerance)))
            .ToList();
        var byTitle = eligible.Where(candidate => TitleNormalizer.Normalize(candidate.Title) == normalized)
                              .DistinctBy(candidate => candidate.TmdbId).ToList();
        if (byTitle.Count > 0) return byTitle;
        return eligible.Where(candidate => candidate.OriginalTitle != null && TitleNormalizer.Normalize(candidate.OriginalTitle) == normalized)
                       .DistinctBy(candidate => candidate.TmdbId).ToList();
    }

    /// <summary>
    ///     Searches for a confident match, in order: the metadata language with the exact year; the same language
    ///     without a year filter, accepting ±1 year (release-date disagreements between regions); then the same two
    ///     passes in English when the metadata language is not English (files named in English, titles localized).
    ///     An ambiguous pass (two distinct matching titles) stops the search: a looser pass could only pick between
    ///     the same candidates by luck.
    /// </summary>
    /// <param name="provider"> The active provider. </param>
    /// <param name="kind"> Movie or show. </param>
    /// <param name="title"> The local title. </param>
    /// <param name="year"> The local year (show: first-air year). </param>
    /// <param name="language"> The metadata language (<see cref="MediaServerSettings.EffectiveMetadataLanguage"/>). </param>
    /// <param name="bypassCache"> Admin Refresh. </param>
    /// <param name="cancellationToken"> Cancels the searches. </param>
    /// <returns> The match, or <see langword="null"/>. </returns>
    public static async Task<MetadataSearchMatch?> FindConfidentAsync(
        IMediaMetadataProvider provider, MetadataMediaKind kind, string title, int? year, string language, bool bypassCache,
        CancellationToken cancellationToken)
        => (await SearchAsync(provider, kind, title, year, language, bypassCache, cancellationToken).ConfigureAwait(false)).Match;

    /// <summary>
    ///     <see cref="FindConfidentAsync"/> with the reason when nothing was chosen: <see cref="MetadataSearchVerdict.Ambiguous"/>
    ///     (with the competing candidates), <see cref="MetadataSearchVerdict.NotFound"/>, or
    ///     <see cref="MetadataSearchVerdict.NeedsYear"/> (nothing was searched).
    /// </summary>
    /// <param name="provider"> The active provider. </param>
    /// <param name="kind"> Movie or show. </param>
    /// <param name="title"> The local title. </param>
    /// <param name="year"> The local year (show: first-air year). </param>
    /// <param name="language"> The metadata language. </param>
    /// <param name="bypassCache"> Admin Refresh. </param>
    /// <param name="cancellationToken"> Cancels the searches. </param>
    public static async Task<MetadataSearchOutcome> SearchAsync(
        IMediaMetadataProvider provider, MetadataMediaKind kind, string title, int? year, string language, bool bypassCache,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(provider);
        if (TitleNormalizer.Normalize(title).Length == 0 || (kind == MetadataMediaKind.Movie && year == null))
            return new MetadataSearchOutcome(MetadataSearchVerdict.NeedsYear, null, []);

        string[] languages = string.Equals(language, EnglishLanguage, StringComparison.OrdinalIgnoreCase) ? [language] : [language, EnglishLanguage];
        foreach (var lang in languages)
        {
            var options = new MetadataRequestOptions { Language = lang, BypassCache = bypassCache };
            var exact = await provider.SearchAsync(kind, title, year, options, cancellationToken).ConfigureAwait(false);
            if (Decide(exact, kind, title, year, 0, lang, relaxed: false) is { } first) return first;

            if (year == null) continue;
            var relaxed = await provider.SearchAsync(kind, title, null, options, cancellationToken).ConfigureAwait(false);
            if (Decide(relaxed, kind, title, year, 1, lang, relaxed: true) is { } second) return second;
        }
        return MetadataSearchOutcome.NotFound;
    }

    /// <summary> A final outcome for one pass (matched or ambiguous), or <see langword="null"/> to try the next pass. </summary>
    private static MetadataSearchOutcome? Decide(IReadOnlyList<MetadataSearchResult> results, MetadataMediaKind kind, string title, int? year,
                                                 int tolerance, string language, bool relaxed)
    {
        var tier = Tier(results, kind, title, year, tolerance);
        return tier.Count switch
        {
            0 => null,
            1 => new MetadataSearchOutcome(MetadataSearchVerdict.Matched, new MetadataSearchMatch(tier[0], relaxed, language), []),
            _ => new MetadataSearchOutcome(MetadataSearchVerdict.Ambiguous, null, tier.Take(MaxAmbiguousCandidates).ToList()),
        };
    }
}
