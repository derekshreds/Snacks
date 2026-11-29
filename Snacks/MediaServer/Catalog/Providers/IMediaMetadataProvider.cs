namespace Snacks.MediaServer.Catalog.Providers;

/// <summary>
///     A metadata provider: TMDB (<see cref="Tmdb.TmdbMetadataProvider"/>) or the demo fixtures
///     (<see cref="Fixtures.FixtureMetadataProvider"/>). Callers obtain the active one from
///     <see cref="MetadataProviderSelector.Select"/>.
///     <para><b>Contract.</b></para>
///     <list type="bullet">
///         <item>Lookups of one resource return <see langword="null"/> when the provider says it does not exist
///         (HTTP 404); searches return an empty list.</item>
///         <item>Every other failure throws <see cref="MetadataProviderException"/> with a
///         <see cref="MetadataProviderException.Kind"/>: <c>Transient</c> (timeouts, 5xx, 429, network — retry later,
///         honour <see cref="MetadataProviderException.RetryAfter"/>; never mark an item as failed for it),
///         <c>Configuration</c> (credentials rejected — pause matching and tell the admin), <c>Permanent</c> (a
///         malformed, oversized or refused request/response — retry only with backoff).</item>
///         <item>Cancellation of the caller's token throws <see cref="OperationCanceledException"/>.</item>
///         <item>Responses are cached and single-flighted; <see cref="MetadataRequestOptions.BypassCache"/> forces a fresh
///         fetch for an admin Refresh. Network throughput is bounded by the shared <see cref="ProviderRequestLimiter"/>,
///         so callers may issue requests as fast as they like.</item>
///         <item>Never call a provider while holding <c>LibraryMutationGate</c> or a <c>CatalogWriteSession</c>.</item>
///     </list>
/// </summary>
public interface IMediaMetadataProvider
{
    /// <summary> Short provider name for logs and the admin UI (<c>tmdb</c>, <c>fixtures</c>). </summary>
    string Name { get; }

    /// <summary>
    ///     Searches movies or shows by title, filtered to <paramref name="year"/> when given (movies: primary release
    ///     year; shows: first-air year). One request; <see cref="MetadataSearch.FindConfidentAsync"/> layers the
    ///     ±1-year and English-title fallbacks on top.
    /// </summary>
    /// <param name="kind"> Movie or show. </param>
    /// <param name="title"> Title to search (1–200 characters). </param>
    /// <param name="year"> Year filter, or <see langword="null"/>. </param>
    /// <param name="options"> Language / cache bypass. </param>
    /// <param name="cancellationToken"> Cancels the request. </param>
    Task<IReadOnlyList<MetadataSearchResult>> SearchAsync(
        MetadataMediaKind kind, string title, int? year, MetadataRequestOptions? options, CancellationToken cancellationToken);

    /// <summary> Movie details; <see langword="null"/> when the id does not exist. </summary>
    /// <param name="tmdbId"> TMDB movie id. </param>
    /// <param name="options"> Language / cache bypass. </param>
    /// <param name="cancellationToken"> Cancels the request. </param>
    Task<MovieMetadata?> GetMovieAsync(int tmdbId, MetadataRequestOptions? options, CancellationToken cancellationToken);

    /// <summary> Show details (fetch once per show); <see langword="null"/> when the id does not exist. </summary>
    /// <param name="tmdbId"> TMDB show id. </param>
    /// <param name="options"> Language / cache bypass. </param>
    /// <param name="cancellationToken"> Cancels the request. </param>
    Task<ShowMetadata?> GetShowAsync(int tmdbId, MetadataRequestOptions? options, CancellationToken cancellationToken);

    /// <summary> Season details with its episodes (fetch once per season); <see langword="null"/> when the season does not exist. </summary>
    /// <param name="showTmdbId"> TMDB show id. </param>
    /// <param name="seasonNumber"> Season number (0 = specials). </param>
    /// <param name="options"> Language / cache bypass. </param>
    /// <param name="cancellationToken"> Cancels the request. </param>
    Task<SeasonMetadata?> GetSeasonAsync(int showTmdbId, int seasonNumber, MetadataRequestOptions? options, CancellationToken cancellationToken);

    /// <summary> Translates an IMDb or TVDB id (title or episode) to TMDB ids. </summary>
    /// <param name="source"> The external database. </param>
    /// <param name="externalId"> <c>tt1234567</c> for IMDb, digits for TVDB. </param>
    /// <param name="options"> Language / cache bypass. </param>
    /// <param name="cancellationToken"> Cancels the request. </param>
    Task<ExternalIdFindResult> FindByExternalIdAsync(
        ExternalIdSource source, string externalId, MetadataRequestOptions? options, CancellationToken cancellationToken);

    /// <summary>
    ///     Finds the episode(s) of a show that aired on <paramref name="airDate"/> — for date-named files and for
    ///     Arr/TVDB numbering that differs from TMDB's. Uses the show's season air windows, then season details
    ///     (both cached). Empty when none aired that day; several when TMDB lists more than one.
    /// </summary>
    /// <param name="showTmdbId"> TMDB show id. </param>
    /// <param name="airDate"> The air date. </param>
    /// <param name="options"> Language / cache bypass. </param>
    /// <param name="cancellationToken"> Cancels the requests. </param>
    Task<IReadOnlyList<MetadataEpisodeRef>> FindEpisodesByAirDateAsync(
        int showTmdbId, DateOnly airDate, MetadataRequestOptions? options, CancellationToken cancellationToken);

    /// <summary>
    ///     Downloads an image this provider referenced: TMDB refs only from <c>https://image.tmdb.org</c>, fixture refs
    ///     only from inside the fixture folder; at most <see cref="MetadataLimits.MaxImageBytes"/> (larger →
    ///     <c>Permanent</c>). <see langword="null"/> when the image no longer exists. The bytes are unvalidated —
    ///     the artwork store checks them.
    /// </summary>
    /// <param name="image"> A ref returned by this provider. </param>
    /// <param name="cancellationToken"> Cancels the download. </param>
    Task<MetadataImageData?> FetchImageAsync(MetadataImageRef image, CancellationToken cancellationToken);
}

/// <summary> How a provider call failed (see <see cref="IMediaMetadataProvider"/>). </summary>
public enum MetadataErrorKind
{
    /// <summary> Timeouts, 5xx, 429, network errors, limiter cooldown: retry later; not the item's fault. </summary>
    Transient,

    /// <summary> The provider rejected the configured credentials (401/403): pause and tell the admin. </summary>
    Configuration,

    /// <summary> The resource does not exist (only thrown where <see langword="null"/> cannot express it). </summary>
    NotFound,

    /// <summary> A refused request (other 4xx) or a malformed / oversized / unexpected response: back off. </summary>
    Permanent,
}

/// <summary>
///     A classified provider failure. Messages are fixed sentences: they never contain credentials, request URLs or
///     response bodies, and no inner exception is attached (its message could).
/// </summary>
public sealed class MetadataProviderException : Exception
{
    /// <summary> Creates the exception. </summary>
    /// <param name="provider"> Provider name (<c>tmdb</c>). </param>
    /// <param name="kind"> Classification. </param>
    /// <param name="message"> A fixed, credential-free sentence. </param>
    /// <param name="statusCode"> HTTP status, when there was a response. </param>
    /// <param name="retryAfter"> Provider-requested delay, when known. </param>
    public MetadataProviderException(string provider, MetadataErrorKind kind, string message, int? statusCode = null, TimeSpan? retryAfter = null)
        : base(message)
    {
        Provider   = provider;
        Kind       = kind;
        StatusCode = statusCode;
        RetryAfter = retryAfter;
    }

    /// <summary> Provider name. </summary>
    public string Provider { get; }

    /// <summary> Classification. </summary>
    public MetadataErrorKind Kind { get; }

    /// <summary> HTTP status, when there was a response. </summary>
    public int? StatusCode { get; }

    /// <summary> Delay the provider asked for (Retry-After or limiter cooldown). </summary>
    public TimeSpan? RetryAfter { get; }

    /// <summary> <see langword="true"/> for <see cref="MetadataErrorKind.Transient"/>. </summary>
    public bool IsTransient => Kind == MetadataErrorKind.Transient;
}
