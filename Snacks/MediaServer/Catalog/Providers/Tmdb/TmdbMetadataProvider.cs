using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
using Snacks.Services.Tmdb;

namespace Snacks.MediaServer.Catalog.Providers.Tmdb;

/// <summary> Whether TMDB can be used right now. </summary>
public enum TmdbAvailability
{
    /// <summary> Turned on, with a key (the user's or the built-in) that was not rejected. </summary>
    Ready,

    /// <summary> The media server's "Fetch titles and artwork from TMDB" setting is off. </summary>
    Disabled,

    /// <summary> The user's key cannot be sent (or no built-in token is in effect). </summary>
    NotConfigured,

    /// <summary> TMDB answered 401/403 for the current key. Cleared by a successful call or a key change. </summary>
    CredentialsRejected,
}

/// <summary>
///     TMDB v3 client implementing <see cref="IMediaMetadataProvider"/>.
///     <list type="bullet">
///         <item><b>Requests:</b> movie details with <c>credits,videos,release_dates,images,keywords,external_ids</c>;
///         show details with <c>aggregate_credits,content_ratings,images,videos,keywords,external_ids</c> (once per
///         show); season details once per season; <c>search/movie|tv</c>; <c>find/{id}</c>.</item>
///         <item><b>Language:</b> <c>language</c> = the metadata language; images
///         <c>include_image_language={lang},null,en</c>; videos <c>include_video_language={lang},en,null</c>. A missing
///         overview (or episode title/overview) in a non-<c>en-US</c> language is filled from an <c>en-US</c> request.</item>
///         <item><b>Credentials:</b> the TMDB key under Settings → Connections, else Snacks' built-in token
///         (<see cref="TmdbCredential.Resolve"/>) — a v3 key goes in <c>api_key</c> (TMDB requires that), a
///         v4 token in <c>Authorization: Bearer</c>. The named HTTP clients have all HttpClientFactory loggers removed,
///         redirects off, and no exception or log line built here contains a URL, so the key never reaches a log.</item>
///         <item><b>Throughput:</b> every request goes through <see cref="ProviderRequestLimiter"/>
///         (<c>tmdb-api</c>, <c>tmdb-images</c>); responses are cached and single-flighted by
///         <see cref="ProviderResponseCache"/> (bypass for Refresh).</item>
///     </list>
/// </summary>
public sealed partial class TmdbMetadataProvider : IMediaMetadataProvider, IDisposable
{
    /// <summary> Named HTTP client for <c>api.themoviedb.org</c>. </summary>
    public const string ApiClientName = "MediaServer.Tmdb";

    /// <summary> Named HTTP client for <c>image.tmdb.org</c>. </summary>
    public const string ImageClientName = "MediaServer.TmdbImages";

    /// <summary> Limiter bucket for API requests. </summary>
    public const string ApiProviderKey = "tmdb-api";

    /// <summary> Limiter bucket for image downloads. </summary>
    public const string ImageProviderKey = "tmdb-images";

    private const string ProviderName = "tmdb";
    private const string ApiBase = "https://api.themoviedb.org/3/";
    private const string FallbackLanguage = "en-US";
    private const int ApiRequestsPerSecond = 10;
    private const int ApiConcurrency = 4;
    /// <summary> Request starts per second of the <see cref="ImageProviderKey"/> bucket (shared with the artwork store). </summary>
    internal const int ImageRequestsPerSecond = 8;

    /// <summary> Downloads in flight in the <see cref="ImageProviderKey"/> bucket (shared with the artwork store). </summary>
    internal const int ImageConcurrency = 3;

    private static readonly ProviderCachePolicy SearchPolicy  = new(TimeSpan.FromMinutes(30), TimeSpan.FromMinutes(30));
    private static readonly ProviderCachePolicy DetailsPolicy = new(TimeSpan.FromHours(2), TimeSpan.FromHours(1));
    private static readonly ProviderCachePolicy FindPolicy    = new(TimeSpan.FromHours(6), TimeSpan.FromHours(1));

    private readonly IHttpClientFactory       _clients;
    private readonly ICatalogIntegrations     _integrations;
    private readonly ProviderRequestLimiter   _limiter;
    private readonly MediaServerSettingsStore _settings;
    private readonly ProviderResponseCache    _cache = new(64L * 1024 * 1024);
    private volatile string?                  _rejectedFingerprint;

    /// <summary> Creates the provider. </summary>
    /// <param name="clients"> HTTP client factory (named clients <see cref="ApiClientName"/> / <see cref="ImageClientName"/>). </param>
    /// <param name="integrations"> The Integrations TMDB key. </param>
    /// <param name="limiter"> Shared request limiter. </param>
    /// <param name="settings"> Media server settings (metadata language). </param>
    public TmdbMetadataProvider(IHttpClientFactory clients, ICatalogIntegrations integrations, ProviderRequestLimiter limiter, MediaServerSettingsStore settings)
    {
        ArgumentNullException.ThrowIfNull(clients);
        ArgumentNullException.ThrowIfNull(integrations);
        ArgumentNullException.ThrowIfNull(limiter);
        ArgumentNullException.ThrowIfNull(settings);
        _clients      = clients;
        _integrations = integrations;
        _limiter      = limiter;
        _settings     = settings;
    }

    /// <inheritdoc/>
    public string Name => ProviderName;

    /// <summary> Network fetches made through the response cache (tests). </summary>
    internal int CacheMisses => _cache.Fetches;

    /// <summary>
    ///     Deadline of one image download, body included (90 s, as <see cref="Artwork.ArtworkStoreOptions.DownloadTimeout"/>).
    ///     Responses are read with <c>ResponseHeadersRead</c>, so <c>HttpClient.Timeout</c> ends at the headers: without
    ///     this, a server that stalls mid-body would hold the matcher's pass and an image transfer permit for ever.
    /// </summary>
    internal TimeSpan ImageDownloadTimeout { get; set; } = TimeSpan.FromSeconds(90);

    /******************************************************************
     *  Status
     ******************************************************************/

    /// <summary>
    ///     Whether TMDB is usable: <see cref="TmdbAvailability.Disabled"/> while the media server's "Fetch titles and
    ///     artwork from TMDB" setting is off; otherwise the user's key or token from Settings → Connections → TMDb, or
    ///     Snacks' built-in token when that field is empty (<see cref="TmdbCredential.Resolve"/>). The transcoder's
    ///     original-language lookup switch is not consulted.
    /// </summary>
    public TmdbAvailability Availability
    {
        get
        {
            if (!_settings.Current.FetchTmdbMetadata) return TmdbAvailability.Disabled;
            var credential = Credential;
            if (credential == null) return TmdbAvailability.NotConfigured;
            return credential.Fingerprint == _rejectedFingerprint ? TmdbAvailability.CredentialsRejected : TmdbAvailability.Ready;
        }
    }

    /// <summary> <see langword="true"/> when requests go out with Snacks' built-in token (the user entered no key). </summary>
    public bool UsesBuiltInCredential => Credential?.IsBuiltIn == true;

    /// <summary>
    ///     The built-in token this provider falls back to; <see langword="null"/> = <see cref="TmdbBuiltInCredential.Token"/>.
    ///     Tests set a stand-in so they never send Snacks' real token.
    /// </summary>
    internal string? BuiltInToken { get; set; }

    private TmdbCredential? Credential => TmdbCredential.Resolve(_integrations.Tmdb, BuiltInToken);

    /// <summary> What a rejected built-in token tells the administrator. </summary>
    internal const string BuiltInRejectedMessage = TmdbBuiltInCredential.RejectedMessage;

    /// <summary> What matching says while the media server's TMDB setting is off. </summary>
    internal const string TurnedOffMessage = "TMDB is turned off in the media server settings.";

    /// <summary> Nothing goes to TMDB while the media server's "Fetch titles and artwork from TMDB" setting is off. </summary>
    private void ThrowIfTurnedOff()
    {
        if (!_settings.Current.FetchTmdbMetadata)
            throw new MetadataProviderException(ProviderName, MetadataErrorKind.Configuration, TurnedOffMessage);
    }

    /******************************************************************
     *  IMediaMetadataProvider
     ******************************************************************/

    /// <inheritdoc/>
    public async Task<IReadOnlyList<MetadataSearchResult>> SearchAsync(
        MetadataMediaKind kind, string title, int? year, MetadataRequestOptions? options, CancellationToken cancellationToken)
    {
        var query = (title ?? "").Trim();
        if (query.Length is 0 or > 200 || year is < 1850 or > 2200)
            throw new MetadataProviderException(ProviderName, MetadataErrorKind.Permanent, "Search needs a title of up to 200 characters and a plausible year.");
        var language = LanguageOf(options);
        var path = (kind == MetadataMediaKind.Movie ? "search/movie" : "search/tv")
                   + $"?query={Uri.EscapeDataString(query)}&include_adult=false&language={language}&page=1";
        if (year.HasValue) path += (kind == MetadataMediaKind.Movie ? "&primary_release_year=" : "&first_air_date_year=") + year.Value;

        var results = await GetJsonAsync<TmdbSearchWire, IReadOnlyList<MetadataSearchResult>>(
            path, wire => (wire.Results ?? []).Select(row => TmdbMapper.SearchResult(row, kind)).OfType<MetadataSearchResult>()
                                              .DistinctBy(result => result.TmdbId).Take(MetadataLimits.MaxSearchResults).ToList(),
            SearchPolicy, options, cancellationToken).ConfigureAwait(false);
        return results ?? [];
    }

    /// <inheritdoc/>
    public async Task<MovieMetadata?> GetMovieAsync(int tmdbId, MetadataRequestOptions? options, CancellationToken cancellationToken)
    {
        RequireId(tmdbId);
        var language = LanguageOf(options);
        var path = $"movie/{tmdbId}?append_to_response=credits,videos,release_dates,images,keywords,external_ids&language={language}"
                   + $"&include_image_language={ImageLanguages(language)}&include_video_language={VideoLanguages(language)}";
        var movie = await GetJsonAsync<TmdbMovieWire, MovieMetadata>(
            path, wire => wire.Id == tmdbId ? TmdbMapper.Movie(wire, language) : throw UnexpectedTitle(),
            DetailsPolicy, options, cancellationToken).ConfigureAwait(false);
        if (movie == null || movie.Overview != null || language == FallbackLanguage) return movie;

        // The translation has no overview: fill the text from English (one cached base request).
        var english = await GetJsonAsync<TmdbMovieWire, MovieMetadata>(
            $"movie/{tmdbId}?language={FallbackLanguage}", wire => TmdbMapper.Movie(wire, FallbackLanguage),
            DetailsPolicy, options, cancellationToken).ConfigureAwait(false);
        return english == null ? movie : movie with
        {
            Overview = english.Overview,
            Tagline  = movie.Tagline ?? english.Tagline,
            Title    = string.IsNullOrEmpty(movie.Title) ? english.Title : movie.Title,
        };
    }

    /// <inheritdoc/>
    public async Task<ShowMetadata?> GetShowAsync(int tmdbId, MetadataRequestOptions? options, CancellationToken cancellationToken)
    {
        RequireId(tmdbId);
        var language = LanguageOf(options);
        var path = $"tv/{tmdbId}?append_to_response=aggregate_credits,content_ratings,images,videos,keywords,external_ids&language={language}"
                   + $"&include_image_language={ImageLanguages(language)}&include_video_language={VideoLanguages(language)}";
        var show = await GetJsonAsync<TmdbShowWire, ShowMetadata>(
            path, wire => wire.Id == tmdbId ? TmdbMapper.Show(wire, language) : throw UnexpectedTitle(),
            DetailsPolicy, options, cancellationToken).ConfigureAwait(false);
        if (show == null || show.Overview != null || language == FallbackLanguage) return show;

        var english = await GetJsonAsync<TmdbShowWire, ShowMetadata>(
            $"tv/{tmdbId}?language={FallbackLanguage}", wire => TmdbMapper.Show(wire, FallbackLanguage),
            DetailsPolicy, options, cancellationToken).ConfigureAwait(false);
        return english == null ? show : show with
        {
            Overview = english.Overview,
            Tagline  = show.Tagline ?? english.Tagline,
            Title    = string.IsNullOrEmpty(show.Title) ? english.Title : show.Title,
        };
    }

    /// <inheritdoc/>
    public async Task<SeasonMetadata?> GetSeasonAsync(int showTmdbId, int seasonNumber, MetadataRequestOptions? options, CancellationToken cancellationToken)
    {
        RequireId(showTmdbId);
        if (seasonNumber is < 0 or > 10_000)
            throw new MetadataProviderException(ProviderName, MetadataErrorKind.Permanent, "The season number is out of range.");
        var language = LanguageOf(options);
        var season = await GetJsonAsync<TmdbSeasonWire, SeasonMetadata>(
            $"tv/{showTmdbId}/season/{seasonNumber}?language={language}",
            wire => wire.SeasonNumber == seasonNumber ? TmdbMapper.Season(wire, showTmdbId, language) : throw UnexpectedTitle(),
            DetailsPolicy, options, cancellationToken).ConfigureAwait(false);
        if (season == null || language == FallbackLanguage || !NeedsEnglish(season)) return season;

        var english = await GetJsonAsync<TmdbSeasonWire, SeasonMetadata>(
            $"tv/{showTmdbId}/season/{seasonNumber}?language={FallbackLanguage}", wire => TmdbMapper.Season(wire, showTmdbId, FallbackLanguage),
            DetailsPolicy, options, cancellationToken).ConfigureAwait(false);
        return english == null ? season : MergeEnglish(season, english);
    }

    /// <inheritdoc/>
    public async Task<ExternalIdFindResult> FindByExternalIdAsync(
        ExternalIdSource source, string externalId, MetadataRequestOptions? options, CancellationToken cancellationToken)
    {
        var id = (externalId ?? "").Trim();
        var valid = source == ExternalIdSource.Imdb ? ImdbIdPattern().IsMatch(id) : TvdbIdPattern().IsMatch(id);
        if (!valid) throw new MetadataProviderException(ProviderName, MetadataErrorKind.Permanent, "The external id is not a valid IMDb or TVDB id.");
        var language = LanguageOf(options);
        var result = await GetJsonAsync<TmdbFindWire, ExternalIdFindResult>(
            $"find/{id}?external_source={(source == ExternalIdSource.Imdb ? "imdb_id" : "tvdb_id")}&language={language}",
            TmdbMapper.Find, FindPolicy, options, cancellationToken).ConfigureAwait(false);
        return result ?? ExternalIdFindResult.Empty;
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<MetadataEpisodeRef>> FindEpisodesByAirDateAsync(
        int showTmdbId, DateOnly airDate, MetadataRequestOptions? options, CancellationToken cancellationToken)
    {
        var show = await GetShowAsync(showTmdbId, options, cancellationToken).ConfigureAwait(false);
        if (show == null) return [];
        var found = new List<MetadataEpisodeRef>();
        foreach (var seasonNumber in AirDateCandidateSeasons(show.Seasons, airDate))
        {
            var season = await GetSeasonAsync(showTmdbId, seasonNumber, options, cancellationToken).ConfigureAwait(false);
            found.AddRange((season?.Episodes ?? [])
                .Where(episode => episode.AirDate == airDate)
                .Select(episode => new MetadataEpisodeRef(showTmdbId, episode.SeasonNumber, episode.EpisodeNumber, episode.TmdbId, episode.Title)));
            if (found.Count > 0) break;
        }
        return found;
    }

    /// <inheritdoc/>
    public async Task<MetadataImageData?> FetchImageAsync(MetadataImageRef image, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(image);
        ThrowIfTurnedOff();
        var valid = image.Origin == MetadataImageOrigin.Tmdb
                    && (image.Kind == MetadataImageKind.Logo ? TmdbImages.IsValidLogoPath(image.Path) : TmdbImages.IsValidPath(image.Path));
        if (!valid) throw new MetadataProviderException(ProviderName, MetadataErrorKind.Permanent, "The image is not a TMDB raster image.");
        var uri = TmdbImages.Url(image.Path, TmdbImages.SizeFor(image.Kind));

        // One deadline for the whole download, body included (the caller's token alone never ends a stalled body).
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(ImageDownloadTimeout);
        using var response = await SendAsync(_clients.CreateClient(ImageClientName), () => new HttpRequestMessage(HttpMethod.Get, uri),
                                             ImageProviderKey, ImageRequestsPerSecond, ImageConcurrency, credential: null, deadline.Token, cancellationToken)
                                 .ConfigureAwait(false);
        if (response == null) return null;
        var mediaType = response.Content.Headers.ContentType?.MediaType?.ToLowerInvariant();
        if (mediaType is not ("image/jpeg" or "image/png" or "image/webp"))
            throw new MetadataProviderException(ProviderName, MetadataErrorKind.Permanent, "TMDB returned something other than a JPEG, PNG or WebP image.");
        try
        {
            var bytes = await BoundedReads.ReadAsync(response.Content, MetadataLimits.MaxImageBytes, deadline.Token).ConfigureAwait(false);
            return new MetadataImageData(bytes, mediaType, image);
        }
        catch (ResponseTooLargeException)
        {
            throw new MetadataProviderException(ProviderName, MetadataErrorKind.Permanent, "The image is larger than 20 MB.");
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException)
        {
            // A reset or truncated body (HttpIOException is an IOException) or a broken compressed stream: try later.
            throw new MetadataProviderException(ProviderName, MetadataErrorKind.Transient, "The image download was interrupted.");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new MetadataProviderException(ProviderName, MetadataErrorKind.Transient, "The image download took too long.");
        }
    }

    /// <inheritdoc/>
    public void Dispose() => _cache.Dispose();

    /******************************************************************
     *  Air-date lookup and language merge (pure)
     ******************************************************************/

    /// <summary>
    ///     Seasons that can hold an episode aired on <paramref name="airDate"/>: the latest regular season that started
    ///     on or before it, then the one after it (late-starting listings), then specials — at most three.
    /// </summary>
    /// <param name="seasons"> The show's seasons. </param>
    /// <param name="airDate"> The air date. </param>
    internal static IReadOnlyList<int> AirDateCandidateSeasons(IReadOnlyList<MetadataSeasonSummary> seasons, DateOnly airDate)
    {
        var regular = seasons.Where(season => season.SeasonNumber > 0).OrderBy(season => season.SeasonNumber).ToList();
        var candidates = new List<int>();
        var started = regular.LastOrDefault(season => season.AirDate is { } start && start <= airDate);
        if (started != null)
        {
            candidates.Add(started.SeasonNumber);
            var next = regular.FirstOrDefault(season => season.SeasonNumber > started.SeasonNumber);
            if (next != null) candidates.Add(next.SeasonNumber);
        }
        else if (regular.Count > 0)
        {
            candidates.Add(regular[0].SeasonNumber);
        }
        if (seasons.Any(season => season.SeasonNumber == 0)) candidates.Add(0);
        return candidates.Take(3).ToList();
    }

    private static bool NeedsEnglish(SeasonMetadata season)
        => season.Overview == null && season.Episodes.Count == 0
           || season.Episodes.Any(episode => episode.Overview == null || episode.Title == null || IsPlaceholderEpisodeTitle(episode.Title));

    private static SeasonMetadata MergeEnglish(SeasonMetadata season, SeasonMetadata english)
    {
        var byNumber = english.Episodes.ToDictionary(episode => episode.EpisodeNumber);
        return season with
        {
            Name     = season.Name ?? english.Name,
            Overview = season.Overview ?? english.Overview,
            Episodes = season.Episodes.Select(episode =>
            {
                if (!byNumber.TryGetValue(episode.EpisodeNumber, out var fallback)) return episode;
                var title = episode.Title == null || (IsPlaceholderEpisodeTitle(episode.Title) && fallback.Title != null && !IsPlaceholderEpisodeTitle(fallback.Title))
                    ? fallback.Title ?? episode.Title
                    : episode.Title;
                return episode with { Title = title, Overview = episode.Overview ?? fallback.Overview };
            }).ToList(),
        };
    }

    /// <summary> TMDB's untranslated placeholder titles ("Episode 5", "Folge 5", "Épisode 5", …). </summary>
    /// <param name="title"> An episode title. </param>
    internal static bool IsPlaceholderEpisodeTitle(string title) => PlaceholderEpisodeTitle().IsMatch(title);

    [GeneratedRegex(@"^(episode|episodio|episódio|épisode|folge|aflevering|afsnit|avsnitt|jakso|odcinek|epizod|epizoda|серия|エピソード)\s*\d+$",
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PlaceholderEpisodeTitle();

    [GeneratedRegex(@"^tt\d{1,12}$", RegexOptions.CultureInvariant)]
    private static partial Regex ImdbIdPattern();

    [GeneratedRegex(@"^\d{1,12}$", RegexOptions.CultureInvariant)]
    private static partial Regex TvdbIdPattern();

    /******************************************************************
     *  HTTP
     ******************************************************************/

    /// <summary>
    ///     Cached, single-flighted GET of <paramref name="pathAndQuery"/> mapped through <paramref name="map"/>;
    ///     <see langword="null"/> on 404.
    /// </summary>
    private async Task<T?> GetJsonAsync<TWire, T>(
        string pathAndQuery, Func<TWire, T> map, ProviderCachePolicy policy, MetadataRequestOptions? options, CancellationToken cancellationToken)
        where TWire : class where T : class
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfTurnedOff();
        var credential = Credential
                         ?? throw new MetadataProviderException(ProviderName, MetadataErrorKind.Configuration,
                                                               "The TMDB key under Settings → Connections → TMDb can't be used. Fix it, or clear it to use Snacks' built-in TMDB key.");
        var key = credential.Fingerprint + "|" + pathAndQuery;
        return await _cache.GetOrFetchAsync<T>(key, policy, options?.BypassCache == true, async token =>
        {
            try
            {
                var uri = new Uri(ApiBase + pathAndQuery + (credential.IsV3Key
                    ? (pathAndQuery.Contains('?') ? "&" : "?") + "api_key=" + Uri.EscapeDataString(credential.Secret)
                    : ""));
                using var response = await SendAsync(_clients.CreateClient(ApiClientName), () =>
                {
                    var request = new HttpRequestMessage(HttpMethod.Get, uri);
                    if (!credential.IsV3Key) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credential.Secret);
                    request.Headers.Accept.ParseAdd("application/json");
                    return request;
                }, ApiProviderKey, ApiRequestsPerSecond, ApiConcurrency, credential, token, token).ConfigureAwait(false);
                if (response == null) return new ProviderFetch<T>(null, 0);

                if (response.Content.Headers.ContentLength > MetadataLimits.MaxJsonBytes) throw new ResponseTooLargeException();
                await using var body = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
                var limited = new LimitedReadStream(body, MetadataLimits.MaxJsonBytes);
                var wire = await JsonSerializer.DeserializeAsync<TWire>(limited, TmdbJson.Options, token).ConfigureAwait(false)
                           ?? throw new JsonException();
                return new ProviderFetch<T>(map(wire), limited.BytesRead);
            }
            catch (JsonException)
            {
                throw new MetadataProviderException(ProviderName, MetadataErrorKind.Permanent, "TMDB returned a response that could not be read.");
            }
            catch (ResponseTooLargeException)
            {
                throw new MetadataProviderException(ProviderName, MetadataErrorKind.Permanent, "TMDB returned a response larger than allowed.");
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException)
            {
                // A reset or truncated body (HttpIOException is an IOException) or a broken compressed stream: try later.
                throw new MetadataProviderException(ProviderName, MetadataErrorKind.Transient, "The TMDB response was interrupted.");
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                // The fetch's own deadline (callers stop waiting on their own tokens).
                throw new MetadataProviderException(ProviderName, MetadataErrorKind.Transient, "TMDB took too long to respond.");
            }
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    ///     Sends through the limiter and classifies the outcome: success → the response; 404 → <see langword="null"/>;
    ///     everything else → <see cref="MetadataProviderException"/>. Nothing here includes the request URL. A cancellation
    ///     of <paramref name="cancellationToken"/> that <paramref name="callerToken"/> did not ask for (HttpClient.Timeout or
    ///     a download deadline) is a transient failure.
    /// </summary>
    private async Task<HttpResponseMessage?> SendAsync(
        HttpClient client, Func<HttpRequestMessage> requestFactory, string providerKey, int rate, int concurrency,
        TmdbCredential? credential, CancellationToken cancellationToken, CancellationToken callerToken)
    {
        HttpResponseMessage response;
        try
        {
            response = await _limiter.SendAsync(client, requestFactory, providerKey, rate, concurrency, cancellationToken).ConfigureAwait(false);
        }
        catch (ProviderRateLimitException ex)
        {
            throw new MetadataProviderException(ProviderName, MetadataErrorKind.Transient, "TMDB is cooling down after rate limiting.",
                                                retryAfter: TimeSpan.FromSeconds(ex.RetryAfterSeconds));
        }
        catch (HttpRequestException)
        {
            throw new MetadataProviderException(ProviderName, MetadataErrorKind.Transient, "Could not reach TMDB.");
        }
        catch (OperationCanceledException) when (!callerToken.IsCancellationRequested)
        {
            // HttpClient.Timeout or the download deadline.
            throw new MetadataProviderException(ProviderName, MetadataErrorKind.Transient, "TMDB took too long to respond.");
        }

        if (response.IsSuccessStatusCode)
        {
            if (credential != null && credential.Fingerprint == _rejectedFingerprint) _rejectedFingerprint = null;
            return response;
        }

        var status     = (int)response.StatusCode;
        var retryAfter = response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable
            ? ProviderRequestLimiter.RetryDelay(response.Headers.RetryAfter, DateTimeOffset.UtcNow, TimeSpan.FromSeconds(30))
            : (TimeSpan?)null;
        response.Dispose();

        switch (status)
        {
            case 401 or 403 when credential != null:
                _rejectedFingerprint = credential.Fingerprint;
                Log.Warning("Media server: TMDB rejected the configured API key ({Credential}); matching pauses until the key is fixed",
                            credential.IsBuiltIn ? "built-in token" : credential.IsV3Key ? "v3 key" : "v4 token");
                throw new MetadataProviderException(ProviderName, MetadataErrorKind.Configuration,
                                                    credential.IsBuiltIn
                                                        ? BuiltInRejectedMessage
                                                        : "TMDB rejected the configured API key. Check it under Settings → Integrations.", status);
            case 404:
                return null;
            case 408 or 425 or 429 or >= 500:
                throw new MetadataProviderException(ProviderName, MetadataErrorKind.Transient, $"TMDB is temporarily unavailable (HTTP {status}).",
                                                    status, retryAfter);
            default:
                throw new MetadataProviderException(ProviderName, MetadataErrorKind.Permanent, $"TMDB refused the request (HTTP {status}).", status);
        }
    }

    /******************************************************************
     *  Helpers
     ******************************************************************/

    private string LanguageOf(MetadataRequestOptions? options)
    {
        var requested = options?.Language;
        if (string.IsNullOrWhiteSpace(requested)) return _settings.Current.EffectiveMetadataLanguage;
        return new MediaServerSettings { MetadataLanguage = requested }.EffectiveMetadataLanguage;
    }

    private static string ImageLanguages(string language)
        => string.Join(',', TmdbMapper.LanguageOrder(language).Select(code => code ?? "null"));

    private static string VideoLanguages(string language)
    {
        var primary = TmdbMapper.PrimaryLanguage(language);
        return primary == "en" ? "en,null" : $"{primary},en,null";
    }

    private static void RequireId(int tmdbId)
    {
        if (tmdbId <= 0) throw new MetadataProviderException(ProviderName, MetadataErrorKind.Permanent, "The TMDB id must be positive.");
    }

    private static MetadataProviderException UnexpectedTitle()
        => new(ProviderName, MetadataErrorKind.Permanent, "TMDB returned a different title than the one requested.");
}
