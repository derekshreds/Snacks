using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Snacks.MediaServer.Catalog.Providers;
using Snacks.Models;

namespace Snacks.MediaServer.Catalog.Arr;

/// <summary> A validated Sonarr/Radarr connection. <see cref="ToString"/> never prints the key. </summary>
internal sealed class ArrConnection
{
    private ArrConnection(ArrSource source, string baseUrl, string apiKey)
    {
        Source      = source;
        BaseUrl     = baseUrl;
        ApiKey      = apiKey;
        Fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(source + "\n" + baseUrl + "\n" + apiKey)))[..16];
    }

    /// <summary> Radarr or Sonarr. </summary>
    public ArrSource Source { get; }

    /// <summary> Base URL without a trailing slash. </summary>
    public string BaseUrl { get; }

    /// <summary> API key (sent only as the <c>X-Api-Key</c> header). </summary>
    public string ApiKey { get; }

    /// <summary> SHA-256 prefix of (source, URL, key): detects a changed connection without keeping the key around. </summary>
    public string Fingerprint { get; }

    /// <summary> Limiter bucket. </summary>
    public string LimiterKey => "arr:" + Source.ToString().ToLowerInvariant();

    /// <summary>
    ///     The connection for an enabled integration with an http(s) URL (no credentials, query or fragment in it) and a
    ///     key; <see langword="null"/> otherwise.
    /// </summary>
    /// <param name="source"> Radarr or Sonarr. </param>
    /// <param name="config"> The integration settings. </param>
    public static ArrConnection? From(ArrSource source, ArrIntegration? config)
    {
        if (config is not { Enabled: true } || string.IsNullOrWhiteSpace(config.ApiKey) || string.IsNullOrWhiteSpace(config.BaseUrl)) return null;
        var key = config.ApiKey.Trim();
        if (key.Any(ch => char.IsControl(ch) || char.IsWhiteSpace(ch) || ch > '~')) return null;
        if (!Uri.TryCreate(config.BaseUrl.Trim(), UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")
            || !string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
            return null;
        return new ArrConnection(source, uri.GetLeftPart(UriPartial.Path).TrimEnd('/'), key);
    }

    /// <inheritdoc/>
    public override string ToString() => $"{Source} {BaseUrl}";
}

/// <summary>
///     Reads the Sonarr/Radarr catalogs (v3 API) for identity hints. Requests go through the shared
///     <see cref="ProviderRequestLimiter"/> (bucket per Arr), carry the key only in <c>X-Api-Key</c>, never follow
///     redirects (a custom header would follow a redirect to another host), and parse the body as a stream — only the
///     few fields needed are kept, so a large Radarr library with embedded media info is never buffered whole.
///     Failures throw <see cref="MetadataProviderException"/> (<c>radarr</c>/<c>sonarr</c>) classified like TMDB's.
/// </summary>
internal sealed class ArrCatalogClient
{
    /// <summary> Named HTTP client for Arr requests. </summary>
    public const string ClientName = "MediaServer.Arr";

    private const int RequestsPerSecond = 5;
    private const int Concurrency = 2;
    private const long MaxResponseBytes = 512L * 1024 * 1024;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { MaxDepth = 64 };

    private readonly IHttpClientFactory _clients;
    private readonly ProviderRequestLimiter _limiter;

    /// <summary>
    ///     Deadline of one request, body included (5 min: a large Radarr list streams for a while). Responses are read with
    ///     <c>ResponseHeadersRead</c>, so <c>HttpClient.Timeout</c> ends at the headers; without this a paused Sonarr/Radarr
    ///     would hold the catalog refresh — and every matching pass waiting for it — for ever.
    /// </summary>
    public TimeSpan RequestTimeout { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary> Creates the client. </summary>
    /// <param name="clients"> HTTP client factory (<see cref="ClientName"/>). </param>
    /// <param name="limiter"> Shared request limiter. </param>
    public ArrCatalogClient(IHttpClientFactory clients, ProviderRequestLimiter limiter)
    {
        _clients = clients;
        _limiter = limiter;
    }

    /******************************************************************
     *  Endpoints
     ******************************************************************/

    /// <summary> Radarr <c>/api/v3/movie</c> (movies with their embedded <c>movieFile</c>). </summary>
    public Task<List<RadarrMovieWire>> GetMoviesAsync(ArrConnection connection, CancellationToken cancellationToken)
        => GetListAsync<RadarrMovieWire>(connection, "/api/v3/movie", cancellationToken);

    /// <summary> Sonarr <c>/api/v3/series</c>. </summary>
    public Task<List<SonarrSeriesWire>> GetSeriesAsync(ArrConnection connection, CancellationToken cancellationToken)
        => GetListAsync<SonarrSeriesWire>(connection, "/api/v3/series", cancellationToken);

    /// <summary> Sonarr <c>/api/v3/episodefile?seriesId=</c>. </summary>
    public Task<List<SonarrEpisodeFileWire>> GetEpisodeFilesAsync(ArrConnection connection, int seriesId, CancellationToken cancellationToken)
        => GetListAsync<SonarrEpisodeFileWire>(connection, $"/api/v3/episodefile?seriesId={seriesId}", cancellationToken);

    /// <summary> Sonarr <c>/api/v3/episode?seriesId=</c>. </summary>
    public Task<List<SonarrEpisodeWire>> GetEpisodesAsync(ArrConnection connection, int seriesId, CancellationToken cancellationToken)
        => GetListAsync<SonarrEpisodeWire>(connection, $"/api/v3/episode?seriesId={seriesId}", cancellationToken);

    /******************************************************************
     *  HTTP
     ******************************************************************/

    private async Task<List<T>> GetListAsync<T>(ArrConnection connection, string pathAndQuery, CancellationToken cancellationToken) where T : class
    {
        var provider = connection.Source.ToString().ToLowerInvariant();
        var uri = new Uri(connection.BaseUrl + pathAndQuery, UriKind.Absolute);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(RequestTimeout);
        HttpResponseMessage response;
        try
        {
            response = await _limiter.SendAsync(_clients.CreateClient(ClientName), () =>
            {
                var request = new HttpRequestMessage(HttpMethod.Get, uri);
                request.Headers.TryAddWithoutValidation("X-Api-Key", connection.ApiKey);
                request.Headers.Accept.ParseAdd("application/json");
                return request;
            }, connection.LimiterKey, RequestsPerSecond, Concurrency, deadline.Token).ConfigureAwait(false);
        }
        catch (ProviderRateLimitException ex)
        {
            throw new MetadataProviderException(provider, MetadataErrorKind.Transient, $"{connection.Source} is cooling down.",
                                                retryAfter: TimeSpan.FromSeconds(ex.RetryAfterSeconds));
        }
        catch (HttpRequestException)
        {
            throw new MetadataProviderException(provider, MetadataErrorKind.Transient, $"Could not reach {connection.Source}.");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new MetadataProviderException(provider, MetadataErrorKind.Transient, $"{connection.Source} took too long to respond.");
        }

        using (response)
        {
            var status = (int)response.StatusCode;
            if (!response.IsSuccessStatusCode)
            {
                var retryAfter = response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable
                    ? ProviderRequestLimiter.RetryDelay(response.Headers.RetryAfter, DateTimeOffset.UtcNow, TimeSpan.FromMinutes(1))
                    : (TimeSpan?)null;
                throw status switch
                {
                    401 or 403 => new MetadataProviderException(provider, MetadataErrorKind.Configuration,
                                                                $"{connection.Source} rejected the API key under Settings → Integrations.", status),
                    404 => new MetadataProviderException(provider, MetadataErrorKind.NotFound, $"{connection.Source} does not know this resource.", status),
                    408 or 429 or >= 500 => new MetadataProviderException(provider, MetadataErrorKind.Transient,
                                                                          $"{connection.Source} is temporarily unavailable (HTTP {status}).", status, retryAfter),
                    _ => new MetadataProviderException(provider, MetadataErrorKind.Permanent, $"{connection.Source} refused the request (HTTP {status}).", status),
                };
            }

            try
            {
                if (response.Content.Headers.ContentLength > MaxResponseBytes) throw new ResponseTooLargeException();
                await using var body = await response.Content.ReadAsStreamAsync(deadline.Token).ConfigureAwait(false);
                var items = new List<T>();
                await foreach (var item in JsonSerializer.DeserializeAsyncEnumerable<T>(new LimitedReadStream(body, MaxResponseBytes), JsonOptions, deadline.Token)
                                                         .ConfigureAwait(false))
                {
                    if (item != null) items.Add(item);
                }
                return items;
            }
            catch (JsonException)
            {
                throw new MetadataProviderException(provider, MetadataErrorKind.Permanent, $"{connection.Source} returned a response that could not be read.");
            }
            catch (ResponseTooLargeException)
            {
                throw new MetadataProviderException(provider, MetadataErrorKind.Permanent, $"{connection.Source} returned a response larger than allowed.");
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException)
            {
                // A reset or truncated body (HttpIOException is an IOException) or a broken compressed stream: back off.
                throw new MetadataProviderException(provider, MetadataErrorKind.Transient, $"The {connection.Source} response was interrupted.");
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new MetadataProviderException(provider, MetadataErrorKind.Transient, $"{connection.Source} took too long to respond.");
            }
        }
    }
}

/******************************************************************
 *  Arr response shapes (only the fields used)
 ******************************************************************/

internal sealed class RadarrMovieWire
{
    public int Id { get; set; }
    public string? Title { get; set; }
    public int? Year { get; set; }
    public string? Path { get; set; }
    public int? TmdbId { get; set; }
    public string? ImdbId { get; set; }
    public RadarrMovieFileWire? MovieFile { get; set; }
}

internal sealed class RadarrMovieFileWire
{
    public int Id { get; set; }
    public string? Path { get; set; }
    public string? RelativePath { get; set; }
}

internal sealed class SonarrSeriesWire
{
    public int Id { get; set; }
    public string? Title { get; set; }
    public int? Year { get; set; }
    public string? Path { get; set; }
    public int? TvdbId { get; set; }
    public int? TmdbId { get; set; }
    public string? ImdbId { get; set; }
    public SonarrStatisticsWire? Statistics { get; set; }
}

internal sealed class SonarrStatisticsWire
{
    public int? EpisodeFileCount { get; set; }
    public long? SizeOnDisk { get; set; }
}

internal sealed class SonarrEpisodeFileWire
{
    public int Id { get; set; }
    public int? SeriesId { get; set; }
    public string? Path { get; set; }
    public string? RelativePath { get; set; }
}

internal sealed class SonarrEpisodeWire
{
    public int Id { get; set; }
    public int? EpisodeFileId { get; set; }
    public int SeasonNumber { get; set; }
    public int EpisodeNumber { get; set; }
    public int? AbsoluteEpisodeNumber { get; set; }
    public string? AirDate { get; set; }
    public int? TvdbId { get; set; }
}
