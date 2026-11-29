namespace Snacks.MediaServer.Catalog.Providers;

/******************************************************************
 *  Provider results (typed, immutable)
 *
 *  Everything a metadata provider returns is one of these records —
 *  no provider JSON leaks out. Strings are trimmed and length-capped,
 *  ids are positive, image paths and trailer keys are validated by
 *  the provider before they get here. Lists are never null.
 ******************************************************************/

/// <summary> Movie or show (the two root kinds providers know). </summary>
public enum MetadataMediaKind
{
    /// <summary> A film. </summary>
    Movie,

    /// <summary> A TV series. </summary>
    Show,
}

/// <summary> What an image depicts (decides the TMDB size requested and how the artwork store uses it). </summary>
public enum MetadataImageKind
{
    /// <summary> Portrait key art (movie, show or season). </summary>
    Poster,

    /// <summary> Landscape background art; textless when one exists. </summary>
    Backdrop,

    /// <summary> Transparent title logo (PNG only). </summary>
    Logo,

    /// <summary> Episode still (stored as the episode's thumb). </summary>
    Still,

    /// <summary> Person portrait. </summary>
    Profile,
}

/// <summary> Where the bytes of an image come from. </summary>
public enum MetadataImageOrigin
{
    /// <summary> <c>https://image.tmdb.org/t/p/{size}{Path}</c>; <see cref="MetadataImageRef.Path"/> is a validated TMDB file path. </summary>
    Tmdb,

    /// <summary> A local file (demo fixtures); <see cref="MetadataImageRef.Path"/> is an absolute path inside the fixture folder. </summary>
    LocalFile,
}

/// <summary>
///     A reference to an image a provider can fetch with <see cref="IMediaMetadataProvider.FetchImageAsync"/>. It is
///     never a URL supplied by the provider's response: TMDB refs carry only a validated file path
///     (<c>/abc123.jpg</c>) that the provider turns into an <c>image.tmdb.org</c> https URL, fixture refs an
///     absolute path the fixture provider checked to lie inside its folder.
/// </summary>
/// <param name="Origin"> Where the bytes come from. </param>
/// <param name="Path"> TMDB file path or absolute local path (see <see cref="MetadataImageOrigin"/>). </param>
/// <param name="Kind"> What the image depicts. </param>
public sealed record MetadataImageRef(MetadataImageOrigin Origin, string Path, MetadataImageKind Kind)
{
    /// <summary> ISO 639-1 language of text in the image (logos, posters); <see langword="null"/> = textless/unknown. </summary>
    public string? Language { get; init; }

    /// <summary> Width in pixels the provider reported for the original, when known. </summary>
    public int? Width { get; init; }

    /// <summary> Height in pixels the provider reported for the original, when known. </summary>
    public int? Height { get; init; }
}

/// <summary> Bytes of a fetched image (not yet validated: the artwork store checks magic bytes, dimensions and size). </summary>
/// <param name="Bytes"> The body, at most <see cref="MetadataLimits.MaxImageBytes"/>. </param>
/// <param name="ContentType"> Media type the source declared (<c>image/jpeg</c>, …), when known. </param>
/// <param name="Source"> The ref that was fetched. </param>
public sealed record MetadataImageData(byte[] Bytes, string? ContentType, MetadataImageRef Source);

/// <summary> Poster, backdrop and title logo chosen for an item (any may be missing). </summary>
/// <param name="Poster"> Poster in the metadata language when one exists. </param>
/// <param name="Backdrop"> Backdrop, textless preferred (the logo is drawn over it). </param>
/// <param name="Logo"> PNG title logo: metadata language, then textless, then English. </param>
public sealed record MetadataArtwork(MetadataImageRef? Poster, MetadataImageRef? Backdrop, MetadataImageRef? Logo)
{
    /// <summary> No artwork. </summary>
    public static MetadataArtwork None { get; } = new(null, null, null);

    /// <summary>
    ///     Backdrops known to carry no burned-in title (TMDB images without a language; fixture files declared textless),
    ///     best first, at most four (the stage's storyboard). From TMDB, <see cref="Backdrop"/> is the first of them when
    ///     any exists.
    /// </summary>
    public IReadOnlyList<MetadataImageRef> Backdrops { get; init; } = [];

    /// <summary> Value equality, <see cref="Backdrops"/> compared element by element. </summary>
    /// <param name="other"> The other artwork. </param>
    public bool Equals(MetadataArtwork? other)
        => other is not null && Equals(Poster, other.Poster) && Equals(Backdrop, other.Backdrop) && Equals(Logo, other.Logo)
           && Backdrops.SequenceEqual(other.Backdrops);

    /// <inheritdoc/>
    public override int GetHashCode() => HashCode.Combine(Poster, Backdrop, Logo, Backdrops.Count);
}

/// <summary> A genre. </summary>
/// <param name="TmdbId"> TMDB genre id, when known. </param>
/// <param name="Name"> Display name in the metadata language. </param>
public sealed record MetadataGenre(int? TmdbId, string Name);

/// <summary> A keyword (drives "more like this"). </summary>
/// <param name="TmdbId"> TMDB keyword id. </param>
/// <param name="Name"> Keyword text. </param>
public sealed record MetadataKeyword(int TmdbId, string Name);

/// <summary> A cast member (top <see cref="MetadataLimits.MaxCast"/> by billing order). </summary>
/// <param name="PersonTmdbId"> TMDB person id. </param>
/// <param name="Name"> Display name. </param>
/// <param name="Character"> Character played (for shows: the most frequent role). </param>
/// <param name="Order"> Billing order (0 = first). </param>
/// <param name="Profile"> Portrait, when TMDB has one. </param>
public sealed record MetadataCastMember(int PersonTmdbId, string Name, string? Character, int Order, MetadataImageRef? Profile);

/// <summary> A crew member with one of the kept jobs (<see cref="MetadataLimits.CrewJobs"/>). </summary>
/// <param name="PersonTmdbId"> TMDB person id. </param>
/// <param name="Name"> Display name. </param>
/// <param name="Job"> <c>Director</c>, <c>Writer</c>, <c>Screenplay</c> or <c>Creator</c>. </param>
/// <param name="Order"> Order within the crew list (creators and directors first). </param>
/// <param name="Profile"> Portrait, when TMDB has one. </param>
public sealed record MetadataCrewMember(int PersonTmdbId, string Name, string Job, int Order, MetadataImageRef? Profile);

/// <summary> A trailer in the contract's shape (<c>{name, site: "YouTube", key}</c>). </summary>
/// <param name="Name"> Video title. </param>
/// <param name="Site"> Always <c>YouTube</c>. </param>
/// <param name="Key"> YouTube video id (11 characters, validated). </param>
public sealed record MetadataTrailer(string Name, string Site, string Key);

/// <summary> A certification published for one country (input to <see cref="Ratings.CertificationLadder.Resolve"/>). </summary>
/// <param name="Country"> ISO 3166-1 alpha-2. </param>
/// <param name="Certification"> As published (<c>PG-13</c>, <c>TV-MA</c>, <c>12</c>). </param>
public sealed record MetadataCertification(string Country, string Certification);

/// <summary> Other databases' ids for a title. </summary>
/// <param name="ImdbId"> IMDb id (<c>tt…</c>). </param>
/// <param name="TvdbId"> TheTVDB id (shows). </param>
public sealed record MetadataExternalIds(string? ImdbId, int? TvdbId)
{
    /// <summary> No external ids. </summary>
    public static MetadataExternalIds None { get; } = new(null, null);
}

/// <summary> One search hit. </summary>
/// <param name="Kind"> Movie or show. </param>
/// <param name="TmdbId"> TMDB id. </param>
/// <param name="Title"> Title in the request language. </param>
/// <param name="OriginalTitle"> Title in the original language. </param>
/// <param name="OriginalLanguage"> ISO 639-1 original language. </param>
/// <param name="Year"> Release year (movies) or first-air year (shows). </param>
/// <param name="ReleaseDate"> Release / first-air date. </param>
/// <param name="Overview"> Short description. </param>
/// <param name="Popularity"> Provider popularity (for display order only — never a match criterion). </param>
/// <param name="Poster"> Poster, for the fix-match picker. </param>
public sealed record MetadataSearchResult(
    MetadataMediaKind Kind, int TmdbId, string Title, string? OriginalTitle, string? OriginalLanguage, int? Year,
    DateOnly? ReleaseDate, string? Overview, double Popularity, MetadataImageRef? Poster);

/// <summary> Movie details (TMDB <c>movie/{id}</c> with credits, videos, release dates, images, keywords and external ids). </summary>
public sealed record MovieMetadata
{
    /// <summary> TMDB id. </summary>
    public required int TmdbId { get; init; }

    /// <summary> Title in the metadata language. </summary>
    public required string Title { get; init; }

    /// <summary> Original-language title. </summary>
    public string? OriginalTitle { get; init; }

    /// <summary> ISO 639-1 original language. </summary>
    public string? OriginalLanguage { get; init; }

    /// <summary> Tagline. </summary>
    public string? Tagline { get; init; }

    /// <summary> Overview (English when the metadata language has none). </summary>
    public string? Overview { get; init; }

    /// <summary> Primary release date. </summary>
    public DateOnly? ReleaseDate { get; init; }

    /// <summary> Release year. </summary>
    public int? Year { get; init; }

    /// <summary> Runtime in minutes. </summary>
    public int? RuntimeMinutes { get; init; }

    /// <summary> Community rating 0–10 (null when nobody voted). </summary>
    public double? CommunityRating { get; init; }

    /// <summary> Votes behind <see cref="CommunityRating"/> (null with it). </summary>
    public int? CommunityRatingVotes { get; init; }

    /// <summary> First production company. </summary>
    public string? Studio { get; init; }

    /// <summary> <c>belongs_to_collection</c> id. </summary>
    public int? CollectionTmdbId { get; init; }

    /// <summary> Collection name, for logs/admin. </summary>
    public string? CollectionName { get; init; }

    /// <summary> IMDb id. </summary>
    public MetadataExternalIds ExternalIds { get; init; } = MetadataExternalIds.None;

    /// <summary> Genres (≤ <see cref="MetadataLimits.MaxGenres"/>). </summary>
    public IReadOnlyList<MetadataGenre> Genres { get; init; } = [];

    /// <summary> Keywords (≤ <see cref="MetadataLimits.MaxKeywords"/>). </summary>
    public IReadOnlyList<MetadataKeyword> Keywords { get; init; } = [];

    /// <summary> Top cast by billing order. </summary>
    public IReadOnlyList<MetadataCastMember> Cast { get; init; } = [];

    /// <summary> Directors and writers. </summary>
    public IReadOnlyList<MetadataCrewMember> Crew { get; init; } = [];

    /// <summary> YouTube trailers and teasers, best first. </summary>
    public IReadOnlyList<MetadataTrailer> Trailers { get; init; } = [];

    /// <summary> Certifications for the supported rating countries. </summary>
    public IReadOnlyList<MetadataCertification> Certifications { get; init; } = [];

    /// <summary> Poster, backdrop, logo. </summary>
    public MetadataArtwork Artwork { get; init; } = MetadataArtwork.None;

    /// <summary> Language the text was requested in (<c>de-DE</c>). </summary>
    public required string Language { get; init; }
}

/// <summary> One season as listed in the show's details. </summary>
/// <param name="SeasonNumber"> 0 = specials. </param>
/// <param name="TmdbId"> TMDB season id. </param>
/// <param name="Name"> Season name. </param>
/// <param name="Overview"> Season overview. </param>
/// <param name="AirDate"> First air date of the season. </param>
/// <param name="EpisodeCount"> Episodes TMDB lists. </param>
/// <param name="Poster"> Season poster. </param>
public sealed record MetadataSeasonSummary(
    int SeasonNumber, int? TmdbId, string? Name, string? Overview, DateOnly? AirDate, int EpisodeCount, MetadataImageRef? Poster);

/// <summary> Show details (TMDB <c>tv/{id}</c> with aggregate credits, content ratings, images, videos, keywords, external ids). </summary>
public sealed record ShowMetadata
{
    /// <summary> TMDB id. </summary>
    public required int TmdbId { get; init; }

    /// <summary> Name in the metadata language. </summary>
    public required string Title { get; init; }

    /// <summary> Original-language name. </summary>
    public string? OriginalTitle { get; init; }

    /// <summary> ISO 639-1 original language. </summary>
    public string? OriginalLanguage { get; init; }

    /// <summary> Tagline. </summary>
    public string? Tagline { get; init; }

    /// <summary> Overview (English when the metadata language has none). </summary>
    public string? Overview { get; init; }

    /// <summary> First air date. </summary>
    public DateOnly? FirstAirDate { get; init; }

    /// <summary> Show year = first-air year. </summary>
    public int? Year { get; init; }

    /// <summary> Provider status (<c>Returning Series</c>, <c>Ended</c>, <c>Canceled</c>, …). </summary>
    public string? Status { get; init; }

    /// <summary> <see langword="true"/> while the show is still being made (drives the weekly refresh). </summary>
    public bool InProduction { get; init; }

    /// <summary> Typical episode runtime in minutes. </summary>
    public int? EpisodeRuntimeMinutes { get; init; }

    /// <summary> Community rating 0–10. </summary>
    public double? CommunityRating { get; init; }

    /// <summary> Votes behind <see cref="CommunityRating"/> (null with it). </summary>
    public int? CommunityRatingVotes { get; init; }

    /// <summary> Last air date (TMDB <c>last_air_date</c>): an ended show's last episode. </summary>
    public DateOnly? LastAirDate { get; init; }

    /// <summary> First network (or production company). </summary>
    public string? Studio { get; init; }

    /// <summary> IMDb and TVDB ids. </summary>
    public MetadataExternalIds ExternalIds { get; init; } = MetadataExternalIds.None;

    /// <summary> Seasons by number (specials included as season 0). </summary>
    public IReadOnlyList<MetadataSeasonSummary> Seasons { get; init; } = [];

    /// <summary> Genres. </summary>
    public IReadOnlyList<MetadataGenre> Genres { get; init; } = [];

    /// <summary> Keywords. </summary>
    public IReadOnlyList<MetadataKeyword> Keywords { get; init; } = [];

    /// <summary> Top cast across all seasons (aggregate credits). </summary>
    public IReadOnlyList<MetadataCastMember> Cast { get; init; } = [];

    /// <summary> Creators, then directors and writers by episode count. </summary>
    public IReadOnlyList<MetadataCrewMember> Crew { get; init; } = [];

    /// <summary> YouTube trailers and teasers, best first. </summary>
    public IReadOnlyList<MetadataTrailer> Trailers { get; init; } = [];

    /// <summary> Content ratings for the supported rating countries. </summary>
    public IReadOnlyList<MetadataCertification> Certifications { get; init; } = [];

    /// <summary> Poster, backdrop, logo. </summary>
    public MetadataArtwork Artwork { get; init; } = MetadataArtwork.None;

    /// <summary> Language the text was requested in. </summary>
    public required string Language { get; init; }
}

/// <summary> One episode from a season's details. </summary>
/// <param name="SeasonNumber"> Season number. </param>
/// <param name="EpisodeNumber"> Episode number within the season. </param>
/// <param name="TmdbId"> TMDB episode id. </param>
/// <param name="Title"> Episode title (English when the metadata language has none). </param>
/// <param name="Overview"> Episode overview (English fallback). </param>
/// <param name="AirDate"> Air date. </param>
/// <param name="RuntimeMinutes"> Runtime. </param>
/// <param name="CommunityRating"> Community rating 0–10. </param>
/// <param name="Still"> Episode still. </param>
public sealed record EpisodeMetadata(
    int SeasonNumber, int EpisodeNumber, int? TmdbId, string? Title, string? Overview, DateOnly? AirDate,
    int? RuntimeMinutes, double? CommunityRating, MetadataImageRef? Still);

/// <summary> Season details (TMDB <c>tv/{id}/season/{n}</c>), fetched once per season. </summary>
public sealed record SeasonMetadata
{
    /// <summary> The show's TMDB id. </summary>
    public required int ShowTmdbId { get; init; }

    /// <summary> Season number (0 = specials). </summary>
    public required int SeasonNumber { get; init; }

    /// <summary> TMDB season id. </summary>
    public int? TmdbId { get; init; }

    /// <summary> Season name. </summary>
    public string? Name { get; init; }

    /// <summary> Season overview. </summary>
    public string? Overview { get; init; }

    /// <summary> First air date. </summary>
    public DateOnly? AirDate { get; init; }

    /// <summary> Season poster. </summary>
    public MetadataImageRef? Poster { get; init; }

    /// <summary> Episodes by number. </summary>
    public IReadOnlyList<EpisodeMetadata> Episodes { get; init; } = [];

    /// <summary> Language the text was requested in. </summary>
    public required string Language { get; init; }
}

/// <summary> Which external database an id belongs to (TMDB <c>find</c>). </summary>
public enum ExternalIdSource
{
    /// <summary> IMDb (<c>tt…</c>, movies and shows; <c>tt…</c> episode ids too). </summary>
    Imdb,

    /// <summary> TheTVDB (series or episode ids). </summary>
    Tvdb,
}

/// <summary> An episode TMDB matched an external id or an air date to. </summary>
/// <param name="ShowTmdbId"> The show's TMDB id. </param>
/// <param name="SeasonNumber"> TMDB season number. </param>
/// <param name="EpisodeNumber"> TMDB episode number. </param>
/// <param name="TmdbId"> TMDB episode id. </param>
/// <param name="Title"> Episode title, when known. </param>
public sealed record MetadataEpisodeRef(int ShowTmdbId, int SeasonNumber, int EpisodeNumber, int? TmdbId, string? Title);

/// <summary> Result of a TMDB <c>find</c> by external id. </summary>
/// <param name="MovieTmdbIds"> Movies with that id. </param>
/// <param name="ShowTmdbIds"> Shows with that id. </param>
/// <param name="Episodes"> Episodes with that id (TVDB/IMDb episode ids). </param>
public sealed record ExternalIdFindResult(IReadOnlyList<int> MovieTmdbIds, IReadOnlyList<int> ShowTmdbIds, IReadOnlyList<MetadataEpisodeRef> Episodes)
{
    /// <summary> Nothing found. </summary>
    public static ExternalIdFindResult Empty { get; } = new([], [], []);

    /// <summary> The single movie, or <see langword="null"/> when there are none or several. </summary>
    public int? SingleMovie => MovieTmdbIds.Count == 1 ? MovieTmdbIds[0] : null;

    /// <summary> The single show, or <see langword="null"/> when there are none or several. </summary>
    public int? SingleShow => ShowTmdbIds.Count == 1 ? ShowTmdbIds[0] : null;
}

/// <summary> Per-request options. </summary>
public sealed record MetadataRequestOptions
{
    /// <summary> Defaults: the configured metadata language, cached responses allowed. </summary>
    public static MetadataRequestOptions Default { get; } = new();

    /// <summary> For an admin "Refresh": skip cached responses (the fresh response replaces them). </summary>
    public static MetadataRequestOptions Refresh { get; } = new() { BypassCache = true };

    /// <summary> Language (<c>de-DE</c>); <see langword="null"/> = <see cref="MediaServerSettings.EffectiveMetadataLanguage"/>. </summary>
    public string? Language { get; init; }

    /// <summary> Skip the response cache (still single-flighted; the result overwrites the cache). </summary>
    public bool BypassCache { get; init; }
}

/// <summary> Limits applied to every provider result. </summary>
public static class MetadataLimits
{
    /// <summary> Cast members kept per item (top by billing order). </summary>
    public const int MaxCast = 30;

    /// <summary> Cast members whose profile picture the matcher should prefetch; later ones keep <c>ProfileKey = null</c>. </summary>
    public const int ProfilePrefetchCount = 20;

    /// <summary> Crew members kept per item. </summary>
    public const int MaxCrew = 20;

    /// <summary> Crew jobs kept (<c>Creator</c> comes from a show's <c>created_by</c>). </summary>
    public static IReadOnlyList<string> CrewJobs { get; } = ["Creator", "Director", "Screenplay", "Writer"];

    /// <summary> Genres kept per item. </summary>
    public const int MaxGenres = 12;

    /// <summary> Keywords kept per item. </summary>
    public const int MaxKeywords = 50;

    /// <summary> Trailers kept per item. </summary>
    public const int MaxTrailers = 6;

    /// <summary> Search results kept per query. </summary>
    public const int MaxSearchResults = 20;

    /// <summary> Largest image accepted from any source (anything over 20 MB is rejected). </summary>
    public const int MaxImageBytes = 20 * 1024 * 1024;

    /// <summary> Largest metadata (JSON) response accepted. </summary>
    public const int MaxJsonBytes = 16 * 1024 * 1024;
}
