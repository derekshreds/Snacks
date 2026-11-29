using Snacks.MediaServer.Library.Identity;

namespace Snacks.MediaServer.Library.Classification;

/// <summary> What a video file is, as far as the catalog is concerned. </summary>
public enum VideoFileRole
{
    /// <summary> Feature content: a movie, an episode, or one stacked part of a movie. Cataloged. </summary>
    Main,

    /// <summary> Local extra (featurette, deleted scene, interview, short, …). Not cataloged in v1. </summary>
    Extra,

    /// <summary> Trailer. Not cataloged in v1. </summary>
    Trailer,

    /// <summary> Release sample. Never cataloged. </summary>
    Sample,
}

/// <summary> Leaf item type a main video file links to. </summary>
public enum VideoItemKind
{
    /// <summary> A movie (root = the movie itself). </summary>
    Movie,

    /// <summary> One or more episodes (root = the show). </summary>
    Episode,
}

/// <summary> How the episode number(s) of a file were obtained. </summary>
public enum EpisodeNumbering
{
    /// <summary> Season and episode from the file name (<c>S01E02</c>, <c>1x02</c>). </summary>
    Standard,

    /// <summary>
    ///     Episode number without a season in the file name (<c>E12</c>, <c>- 12 -</c>, anime
    ///     <c>[Group] Title - 112</c>); the season comes from the Season folder, else 1. The catalog matcher may
    ///     remap absolute numbers against TMDB seasons.
    /// </summary>
    Absolute,

    /// <summary>
    ///     Air date in the file name (<c>2024-03-01</c>, <c>2024.03.01</c>): season = the air-date year
    ///     (a Season folder is ignored so numbers stay unique), index = month × 100 + day
    ///     (<c>2024-03-01</c> → season 2024, episode 301). The catalog matcher re-numbers by TMDB air date.
    /// </summary>
    Date,

    /// <summary> No number at all: season 0, keyed by the normalized episode title. </summary>
    Unnumbered,
}

/// <summary> Episode facts parsed from a path. </summary>
/// <param name="Season"> Season index (0 = specials/unnumbered). </param>
/// <param name="Numbers"> Episode indexes covered by the file, ascending (empty when unnumbered); several = multi-episode file. </param>
/// <param name="Numbering"> How the numbers were obtained. </param>
/// <param name="Title"> Episode title from the file name, if any (display). </param>
/// <param name="AirDate"> Air date for date-based files. </param>
public sealed record EpisodeInfo(int Season, IReadOnlyList<int> Numbers, EpisodeNumbering Numbering, string? Title, DateOnly? AirDate);

/// <summary>
///     Result of <see cref="VideoPathClassifier.Classify"/> for one video path.
///     Root fields (<see cref="Title"/>, <see cref="Year"/>, <see cref="Ids"/>) describe the movie
///     for movies and the <b>show</b> for episodes.
/// </summary>
public sealed record VideoClassification
{
    /// <summary> The classified path, as given. </summary>
    public required string Path { get; init; }

    /// <summary> The file's directory, as written in <see cref="Path"/>. </summary>
    public required string Directory { get; init; }

    /// <summary> File name with extension. </summary>
    public required string FileName { get; init; }

    /// <summary> Library root containing the file, or <see langword="null"/> when none did. </summary>
    public string? LibraryRoot { get; init; }

    /// <summary> <see langword="true"/> when the file sits directly in a library root. </summary>
    public bool IsDirectlyUnderRoot { get; init; }

    /// <summary> Main content or a skipped extra/trailer/sample. </summary>
    public VideoFileRole Role { get; init; }

    /// <summary> Why the file is skipped (e.g. <c>extras folder 'Featurettes'</c>), when <see cref="Role"/> is not Main. </summary>
    public string? SkipReason { get; init; }

    /// <summary> Movie or episode(s). </summary>
    public VideoItemKind Kind { get; init; }

    /// <summary> The name carries the transcoder's <c>[snacks]</c> tag. </summary>
    public bool IsSnacksOutput { get; init; }

    /// <summary>
    ///     Base name without extension and transcoder tags: equal for a source and its
    ///     <c>[snacks]</c> output in the same folder (rebinding rule 2 compares it normalized).
    /// </summary>
    public required string ContentBaseName { get; init; }

    /// <summary> Movie title, or series title for episodes (display form). </summary>
    public required string Title { get; init; }

    /// <summary> Movie release year, or the series year (from the series folder) for episodes. </summary>
    public int? Year { get; init; }

    /// <summary> <see cref="TitleNormalizer.Normalize"/> of <see cref="Title"/>. </summary>
    public string NormalizedTitle => TitleNormalizer.Normalize(Title);

    /// <summary> <see cref="TitleNormalizer.SortTitle"/> of <see cref="Title"/>. </summary>
    public string SortTitle => TitleNormalizer.SortTitle(Title);

    /// <summary>
    ///     Provider ids tagged in names. Movies: the file name first, then its movie folder.
    ///     Episodes: the series folder only (an id in an episode file name is ambiguous).
    /// </summary>
    public ExternalIds Ids { get; init; } = ExternalIds.None;

    /// <summary> The name segment the ids came from (for hint evidence), if any. </summary>
    public string? IdsSource { get; init; }

    /// <summary>
    ///     Absolute path of the series folder (episodes) or movie folder (movies in their own
    ///     folder); <see langword="null"/> when the file sits directly in a root or a shared folder.
    /// </summary>
    public string? ItemFolder { get; init; }

    /// <summary> Edition (<c>Director's Cut</c>, <c>{edition-X}</c>); never part of identity. </summary>
    public string? Edition { get; init; }

    /// <summary> One part of a stacked movie (<c>cd1</c>, <c>part2</c> …); never grouped as a version. </summary>
    public bool IsStackedPart => PartNumber != null;

    /// <summary> Stacked part number. </summary>
    public int? PartNumber { get; init; }

    /// <summary> Episode facts when <see cref="Kind"/> is <see cref="VideoItemKind.Episode"/>. </summary>
    public EpisodeInfo? Episode { get; init; }

    /// <summary>
    ///     The network-free local root key: <c>movie:local:…</c> / <c>show:local:…</c> (stacked parts
    ///     carry the part in the hash). Equal for a source and its <c>[snacks]</c> output.
    /// </summary>
    public string LocalRootKey => Kind == VideoItemKind.Movie
        ? IdentityKeys.MovieLocal(Title, Year, PartNumber)
        : IdentityKeys.ShowLocal(Title, Year);

    /// <summary>
    ///     The root key for a resolved TMDB id (from an identity hint or the catalog matcher), keeping the
    ///     stacked-part suffix so parts never merge into one item: <c>movie:tmdb:{id}[:part:{n}]</c> /
    ///     <c>show:tmdb:{id}</c>. Without an id, <see cref="LocalRootKey"/>.
    /// </summary>
    /// <param name="tmdbId"> The TMDB id, or <see langword="null"/>. </param>
    public string RootKeyFor(int? tmdbId) => tmdbId is not > 0
        ? LocalRootKey
        : Kind == VideoItemKind.Movie ? IdentityKeys.MovieTmdb(tmdbId.Value, PartNumber) : IdentityKeys.ShowTmdb(tmdbId.Value);

    /// <summary> Child identities: one per episode the file covers (empty for movies). </summary>
    public IReadOnlyList<EpisodeIdentity> EpisodeIdentities => Episode == null
        ? []
        : Episode.Numbers.Count == 0
            ? [new EpisodeIdentity(Episode.Season, null, TitleNormalizer.Normalize(Episode.Title ?? ContentBaseName))]
            : Episode.Numbers.Select(number => new EpisodeIdentity(Episode.Season, number, null)).ToArray();
}
