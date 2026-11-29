using System.Text.Json;
using System.Text.Json.Serialization;

namespace Snacks.MediaServer.Catalog.Providers.Tmdb;

/******************************************************************
 *  TMDB v3 response shapes (internal; mapped by TmdbMapper)
 *
 *  Only the fields the catalog uses are declared; everything else in
 *  a response is skipped by the deserializer. Property names follow
 *  TMDB's snake_case via the naming policy; the ISO fields need an
 *  explicit name because the policy keeps digits together.
 ******************************************************************/

/// <summary> Serializer options for TMDB responses. </summary>
internal static class TmdbJson
{
    /// <summary> snake_case, numbers tolerated as strings, unknown members ignored. </summary>
    public static JsonSerializerOptions Options { get; } = new()
    {
        PropertyNamingPolicy        = JsonNamingPolicy.SnakeCaseLower,
        NumberHandling              = JsonNumberHandling.AllowReadingFromString,
        PropertyNameCaseInsensitive = false,
        MaxDepth                    = 32,
    };
}

internal sealed class TmdbNamedWire
{
    public int Id { get; set; }
    public string? Name { get; set; }
}

internal sealed class TmdbCollectionWire
{
    public int Id { get; set; }
    public string? Name { get; set; }
}

internal sealed class TmdbImageWire
{
    public string? FilePath { get; set; }
    [JsonPropertyName("iso_639_1")] public string? Language { get; set; }
    public int? Width { get; set; }
    public int? Height { get; set; }
    public double? VoteAverage { get; set; }
    public int? VoteCount { get; set; }
}

internal sealed class TmdbImagesWire
{
    public List<TmdbImageWire>? Posters { get; set; }
    public List<TmdbImageWire>? Backdrops { get; set; }
    public List<TmdbImageWire>? Logos { get; set; }
}

internal sealed class TmdbVideoWire
{
    public string? Name { get; set; }
    public string? Site { get; set; }
    public string? Key { get; set; }
    public string? Type { get; set; }
    public bool? Official { get; set; }
    [JsonPropertyName("iso_639_1")] public string? Language { get; set; }
    public string? PublishedAt { get; set; }
}

internal sealed class TmdbVideosWire
{
    public List<TmdbVideoWire>? Results { get; set; }
}

internal sealed class TmdbCastWire
{
    public int Id { get; set; }
    public string? Name { get; set; }
    public string? Character { get; set; }
    public int? Order { get; set; }
    public string? ProfilePath { get; set; }
}

internal sealed class TmdbCrewWire
{
    public int Id { get; set; }
    public string? Name { get; set; }
    public string? Job { get; set; }
    public string? Department { get; set; }
    public string? ProfilePath { get; set; }
}

internal sealed class TmdbCreditsWire
{
    public List<TmdbCastWire>? Cast { get; set; }
    public List<TmdbCrewWire>? Crew { get; set; }
}

internal sealed class TmdbRoleWire
{
    public string? Character { get; set; }
    public int? EpisodeCount { get; set; }
}

internal sealed class TmdbJobWire
{
    public string? Job { get; set; }
    public int? EpisodeCount { get; set; }
}

internal sealed class TmdbAggregateCastWire
{
    public int Id { get; set; }
    public string? Name { get; set; }
    public string? ProfilePath { get; set; }
    public int? Order { get; set; }
    public int? TotalEpisodeCount { get; set; }
    public List<TmdbRoleWire>? Roles { get; set; }
}

internal sealed class TmdbAggregateCrewWire
{
    public int Id { get; set; }
    public string? Name { get; set; }
    public string? ProfilePath { get; set; }
    public string? Department { get; set; }
    public int? TotalEpisodeCount { get; set; }
    public List<TmdbJobWire>? Jobs { get; set; }
}

internal sealed class TmdbAggregateCreditsWire
{
    public List<TmdbAggregateCastWire>? Cast { get; set; }
    public List<TmdbAggregateCrewWire>? Crew { get; set; }
}

internal sealed class TmdbReleaseDateWire
{
    public string? Certification { get; set; }
    public int? Type { get; set; }
}

internal sealed class TmdbReleaseCountryWire
{
    [JsonPropertyName("iso_3166_1")] public string? Country { get; set; }
    public List<TmdbReleaseDateWire>? ReleaseDates { get; set; }
}

internal sealed class TmdbReleaseDatesWire
{
    public List<TmdbReleaseCountryWire>? Results { get; set; }
}

internal sealed class TmdbContentRatingWire
{
    [JsonPropertyName("iso_3166_1")] public string? Country { get; set; }
    public string? Rating { get; set; }
}

internal sealed class TmdbContentRatingsWire
{
    public List<TmdbContentRatingWire>? Results { get; set; }
}

/// <summary> Movie keywords are under <c>keywords.keywords</c>. </summary>
internal sealed class TmdbMovieKeywordsWire
{
    public List<TmdbNamedWire>? Keywords { get; set; }
}

/// <summary> TV keywords are under <c>keywords.results</c>. </summary>
internal sealed class TmdbShowKeywordsWire
{
    public List<TmdbNamedWire>? Results { get; set; }
}

internal sealed class TmdbExternalIdsWire
{
    public string? ImdbId { get; set; }
    public int? TvdbId { get; set; }
}

internal sealed class TmdbMovieWire
{
    public int Id { get; set; }
    public string? Title { get; set; }
    public string? OriginalTitle { get; set; }
    public string? OriginalLanguage { get; set; }
    public string? Tagline { get; set; }
    public string? Overview { get; set; }
    public string? ReleaseDate { get; set; }
    public int? Runtime { get; set; }
    public double? VoteAverage { get; set; }
    public int? VoteCount { get; set; }
    public string? PosterPath { get; set; }
    public string? BackdropPath { get; set; }
    public string? ImdbId { get; set; }
    public TmdbCollectionWire? BelongsToCollection { get; set; }
    public List<TmdbNamedWire>? Genres { get; set; }
    public List<TmdbNamedWire>? ProductionCompanies { get; set; }
    public TmdbCreditsWire? Credits { get; set; }
    public TmdbVideosWire? Videos { get; set; }
    public TmdbReleaseDatesWire? ReleaseDates { get; set; }
    public TmdbImagesWire? Images { get; set; }
    public TmdbMovieKeywordsWire? Keywords { get; set; }
    public TmdbExternalIdsWire? ExternalIds { get; set; }
}

internal sealed class TmdbSeasonSummaryWire
{
    public int? Id { get; set; }
    public int SeasonNumber { get; set; }
    public string? Name { get; set; }
    public string? Overview { get; set; }
    public string? AirDate { get; set; }
    public int? EpisodeCount { get; set; }
    public string? PosterPath { get; set; }
}

internal sealed class TmdbShowWire
{
    public int Id { get; set; }
    public string? Name { get; set; }
    public string? OriginalName { get; set; }
    public string? OriginalLanguage { get; set; }
    public string? Tagline { get; set; }
    public string? Overview { get; set; }
    public string? FirstAirDate { get; set; }
    public string? LastAirDate { get; set; }
    public string? Status { get; set; }
    public bool? InProduction { get; set; }
    public List<int>? EpisodeRunTime { get; set; }
    public double? VoteAverage { get; set; }
    public int? VoteCount { get; set; }
    public string? PosterPath { get; set; }
    public string? BackdropPath { get; set; }
    public List<TmdbNamedWire>? Genres { get; set; }
    public List<TmdbNamedWire>? Networks { get; set; }
    public List<TmdbNamedWire>? ProductionCompanies { get; set; }
    public List<TmdbCastWire>? CreatedBy { get; set; }
    public List<TmdbSeasonSummaryWire>? Seasons { get; set; }
    public TmdbAggregateCreditsWire? AggregateCredits { get; set; }
    public TmdbContentRatingsWire? ContentRatings { get; set; }
    public TmdbImagesWire? Images { get; set; }
    public TmdbVideosWire? Videos { get; set; }
    public TmdbShowKeywordsWire? Keywords { get; set; }
    public TmdbExternalIdsWire? ExternalIds { get; set; }
}

internal sealed class TmdbEpisodeWire
{
    public int? Id { get; set; }
    public int SeasonNumber { get; set; }
    public int EpisodeNumber { get; set; }
    public string? Name { get; set; }
    public string? Overview { get; set; }
    public string? AirDate { get; set; }
    public int? Runtime { get; set; }
    public double? VoteAverage { get; set; }
    public int? VoteCount { get; set; }
    public string? StillPath { get; set; }
    public int? ShowId { get; set; }
}

internal sealed class TmdbSeasonWire
{
    public int? Id { get; set; }
    public int SeasonNumber { get; set; }
    public string? Name { get; set; }
    public string? Overview { get; set; }
    public string? AirDate { get; set; }
    public string? PosterPath { get; set; }
    public List<TmdbEpisodeWire>? Episodes { get; set; }
}

internal sealed class TmdbSearchItemWire
{
    public int Id { get; set; }
    public string? Title { get; set; }
    public string? Name { get; set; }
    public string? OriginalTitle { get; set; }
    public string? OriginalName { get; set; }
    public string? OriginalLanguage { get; set; }
    public string? ReleaseDate { get; set; }
    public string? FirstAirDate { get; set; }
    public string? Overview { get; set; }
    public double? Popularity { get; set; }
    public string? PosterPath { get; set; }
    public bool? Adult { get; set; }
}

internal sealed class TmdbSearchWire
{
    public List<TmdbSearchItemWire>? Results { get; set; }
}

internal sealed class TmdbFindWire
{
    public List<TmdbSearchItemWire>? MovieResults { get; set; }
    public List<TmdbSearchItemWire>? TvResults { get; set; }
    public List<TmdbEpisodeWire>? TvEpisodeResults { get; set; }
}
