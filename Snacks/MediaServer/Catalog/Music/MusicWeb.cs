using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using Snacks.MediaServer.Catalog.Artwork;
using Snacks.MediaServer.Catalog.Providers;

namespace Snacks.MediaServer.Catalog.Music;

/// <summary> A pacing bucket of the shared <see cref="ProviderRequestLimiter"/> for one music source. </summary>
/// <param name="Key"> Limiter key. </param>
/// <param name="Interval"> Least time between two request starts. </param>
/// <param name="Concurrency"> Requests in flight. </param>
/// <param name="Source"> How messages name the source. </param>
/// <param name="KeyProtected"> Whether a 401/403 means a rejected key (fanart.tv) rather than a refused request. </param>
public sealed record MusicBucket(string Key, TimeSpan Interval, int Concurrency, string Source, bool KeyProtected = false)
{
    /// <summary> MusicBrainz asks for one request per second on average: one every 1.1 s, one at a time. </summary>
    public static MusicBucket MusicBrainz { get; } = new("musicbrainz", TimeSpan.FromMilliseconds(1100), 1, "MusicBrainz");

    /// <summary> Cover Art Archive (no stated limit) and the archive.org hosts it redirects to. </summary>
    public static MusicBucket CoverArt { get; } = new("coverartarchive", TimeSpan.FromMilliseconds(250), 2, "the Cover Art Archive");

    /// <summary> Wikidata, Wikipedia and Commons APIs: one request at a time, as Wikimedia asks. </summary>
    public static MusicBucket Wikimedia { get; } = new("wikimedia", TimeSpan.FromMilliseconds(500), 1, "Wikimedia");

    /// <summary> Commons image downloads. </summary>
    public static MusicBucket WikimediaImages { get; } = new("wikimedia-images", TimeSpan.FromMilliseconds(250), 2, "Wikimedia Commons");

    /// <summary> fanart.tv API. </summary>
    public static MusicBucket Fanart { get; } = new("fanarttv", TimeSpan.FromMilliseconds(250), 2, "fanart.tv", KeyProtected: true);

    /// <summary> fanart.tv image downloads. </summary>
    public static MusicBucket FanartImages { get; } = new("fanarttv-images", TimeSpan.FromMilliseconds(250), 2, "fanart.tv");

    /// <summary> TheAudioDB's v1 API with its free key: 30 requests a minute are allowed, so one every 2.1 s, one at a time. </summary>
    public static MusicBucket AudioDb { get; } = new("theaudiodb", TimeSpan.FromMilliseconds(2100), 1, "TheAudioDB", KeyProtected: true);

    /// <summary> TheAudioDB's v2 API with the user's own (premium) key: 100 requests a minute are allowed, so one every 0.65 s. </summary>
    public static MusicBucket AudioDbPremium { get; } = new("theaudiodb-v2", TimeSpan.FromMilliseconds(650), 1, "TheAudioDB", KeyProtected: true);

    /// <summary> TheAudioDB image downloads. </summary>
    public static MusicBucket AudioDbImages { get; } = new("theaudiodb-images", TimeSpan.FromMilliseconds(250), 2, "TheAudioDB");
}

/// <summary>
///     The transport of the music sources: every request goes through the shared <see cref="ProviderRequestLimiter"/>
///     (its own bucket per source), carries only the Snacks User-Agent (<see cref="UserAgent"/>) and the headers a caller
///     names, never follows a redirect on its own, and reads bounded bodies. JSON answers are cached in memory
///     (single-flight). Image downloads follow redirects by hand, only to hosts the caller allows, at most three hops.
///     Failures are <see cref="MetadataProviderException"/>s: 429/5xx/network = transient, 401/403 of a key-protected
///     source = configuration, 404/410 = not found (a <see langword="null"/> result), other 4xx = permanent.
/// </summary>
public sealed class MusicWeb : IDisposable
{
    /// <summary> Named HTTP client for every music source. </summary>
    public const string ClientName = "MediaServer.Music";

    private const int MaxJsonBytes = 4 * 1024 * 1024;
    private const int MaxRedirects = 3;
    private static readonly ProviderCachePolicy JsonPolicy = new(TimeSpan.FromHours(6), TimeSpan.FromHours(1));

    private readonly IHttpClientFactory _clients;
    private readonly ProviderRequestLimiter _limiter;
    private readonly ProviderResponseCache _cache = new(32L * 1024 * 1024);

    /// <summary> Creates the transport. </summary>
    public MusicWeb(IHttpClientFactory clients, ProviderRequestLimiter limiter)
    {
        ArgumentNullException.ThrowIfNull(clients);
        ArgumentNullException.ThrowIfNull(limiter);
        _clients = clients;
        _limiter = limiter;
    }

    /// <summary>
    ///     <c>Snacks/&lt;version&gt; ( https://github.com/derekshreds/Snacks )</c>: the application, its version and the project
    ///     page — the contact MusicBrainz and Wikimedia ask for — and nothing about the user, the server or the install.
    /// </summary>
    public static string UserAgent { get; } = BuildUserAgent();

    /// <summary> Deadline of one image download including its redirects and body (90 s, as the artwork store's). </summary>
    internal TimeSpan DownloadTimeout { get; set; } = TimeSpan.FromSeconds(90);

    /// <summary> Network fetches made through the JSON cache (tests). </summary>
    internal int CacheMisses => _cache.Fetches;

    /// <summary> Tests: pace every bucket at this interval instead of the source's own (no test waits a second per request). </summary>
    internal TimeSpan? PacingForTests { get; set; }

    /// <summary>
    ///     The test assembly sets this so no host it builds reaches the real music sources (they need no key that could be
    ///     withheld instead, as TMDB's is): music matching then stays off unless a test opts in with <see cref="SendForTests"/>.
    /// </summary>
    internal static bool WithheldByDefault { get; set; }

    /// <summary> Tests: <see langword="true"/> lets this instance send (to the test's fake network) despite <see cref="WithheldByDefault"/>. </summary>
    internal bool? SendForTests { get; set; }

    /// <summary> Whether requests may be sent at all. </summary>
    public bool CanSend => SendForTests ?? !WithheldByDefault;

    private static readonly AsyncLocal<bool> InteractiveFlow = new();
    private int _interactive;

    /// <summary>
    ///     Marks the calling flow as an administrator waiting on the answer (a Fix-match search, a fix, a refresh): while
    ///     such a scope is open, background requests wait before they queue, so the administrator's requests take the next
    ///     turns of each source's pacing (MusicBrainz still sees at most one request per 1.1 s). Dispose to end it.
    /// </summary>
    public IDisposable Interactive()
    {
        Interlocked.Increment(ref _interactive);
        InteractiveFlow.Value = true;
        return new InteractiveScope(this);
    }

    private sealed class InteractiveScope(MusicWeb web) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            InteractiveFlow.Value = false;
            Interlocked.Decrement(ref web._interactive);
        }
    }

    /// <summary> A background request waits while an administrator's scope is open (<see cref="Interactive"/>). </summary>
    private async Task YieldToInteractiveAsync(CancellationToken cancellationToken)
    {
        if (InteractiveFlow.Value) return;
        while (Volatile.Read(ref _interactive) > 0) await Task.Delay(50, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    ///     GETs JSON (cached; <paramref name="bypass"/> skips cached answers). <see langword="null"/> when the source says the
    ///     resource does not exist.
    /// </summary>
    /// <param name="bucket"> The source's pacing bucket. </param>
    /// <param name="url"> The https URL, built by the caller from validated parts. </param>
    /// <param name="headers"> Extra headers (a key); their values only ever reach the cache key as a fingerprint. </param>
    /// <param name="bypass"> Skip cached answers (admin refresh). </param>
    /// <param name="cancellationToken"> Stops waiting. </param>
    public Task<string?> GetJsonAsync(MusicBucket bucket, Uri url, IReadOnlyList<KeyValuePair<string, string>>? headers, bool bypass,
                                      CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(bucket);
        ArgumentNullException.ThrowIfNull(url);
        var key = bucket.Key + "|" + Fingerprint(headers) + "|" + url.AbsoluteUri;
        return _cache.GetOrFetchAsync(key, JsonPolicy, bypass, async token =>
        {
            var (body, _) = await SendAsync(bucket, url, headers, accept: "application/json", MaxJsonBytes, token).ConfigureAwait(false);
            if (body == null) return new ProviderFetch<string>(null, 256);
            return new ProviderFetch<string>(Encoding.UTF8.GetString(body), body.Length);
        }, cancellationToken);
    }

    /// <summary>
    ///     Downloads an image, following redirects only while <paramref name="allowed"/> accepts the next URL (at most three
    ///     hops; https only). <see langword="null"/> when the source has no such image or a redirect leaves the allowed hosts.
    /// </summary>
    /// <param name="bucket"> The source's pacing bucket (also used for the redirect hops). </param>
    /// <param name="url"> The first URL. </param>
    /// <param name="allowed"> Whether a URL may be requested. </param>
    /// <param name="cancellationToken"> Cancels the download. </param>
    public async Task<byte[]?> GetImageAsync(MusicBucket bucket, Uri url, Func<Uri, bool> allowed, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(bucket);
        ArgumentNullException.ThrowIfNull(url);
        ArgumentNullException.ThrowIfNull(allowed);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(DownloadTimeout);
        var current = url;
        try
        {
            for (var hop = 0; hop <= MaxRedirects; hop++)
            {
                if (!IsPlainHttps(current) || !allowed(current))
                {
                    Log.Debug("Media server: a {Source} image redirect to an unexpected host was not followed", bucket.Source);
                    return null;
                }
                var (body, location) = await SendAsync(bucket, current, null, accept: "image/*", ArtworkLimits.MaxBytes, deadline.Token).ConfigureAwait(false);
                if (location == null) return body;
                current = location;
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw Transient(bucket, $"Downloading an image from {bucket.Source} took too long.", null);
        }
        Log.Debug("Media server: a {Source} image redirected too often; skipped", bucket.Source);
        return null;
    }

    /// <summary> Whether <paramref name="url"/> is https on the default port with no user info. </summary>
    public static bool IsPlainHttps(Uri url)
        => url.IsAbsoluteUri && url.Scheme == Uri.UriSchemeHttps && url.IsDefaultPort && string.IsNullOrEmpty(url.UserInfo);

    /// <inheritdoc/>
    public void Dispose() => _cache.Dispose();

    /******************************************************************
     *  Helpers
     ******************************************************************/

    /// <summary> One GET: the body (null on 404/410) or the redirect target. </summary>
    private async Task<(byte[]? Body, Uri? Location)> SendAsync(MusicBucket bucket, Uri url, IReadOnlyList<KeyValuePair<string, string>>? headers,
                                                                string accept, int maxBytes, CancellationToken cancellationToken)
    {
        if (!CanSend) throw new MetadataProviderException(bucket.Source, MetadataErrorKind.Configuration, "Music sources are not reachable in this process.");
        await YieldToInteractiveAsync(cancellationToken).ConfigureAwait(false);
        HttpResponseMessage response;
        try
        {
            response = await _limiter.SendAsync(_clients.CreateClient(ClientName), () =>
            {
                var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
                request.Headers.TryAddWithoutValidation("Accept", accept);
                if (headers != null)
                    foreach (var (name, value) in headers) request.Headers.TryAddWithoutValidation(name, value);
                return request;
            }, bucket.Key, PacingForTests ?? bucket.Interval, bucket.Concurrency, cancellationToken).ConfigureAwait(false);
        }
        catch (ProviderRateLimitException ex)
        {
            throw Transient(bucket, $"{Capitalized(bucket.Source)} asked Snacks to slow down; music matching continues shortly.",
                            TimeSpan.FromSeconds(ex.RetryAfterSeconds));
        }
        catch (HttpRequestException)
        {
            throw Transient(bucket, $"Could not reach {bucket.Source}.", null);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw Transient(bucket, $"{Capitalized(bucket.Source)} did not answer in time.", null);
        }

        using (response)
        {
            var status = (int)response.StatusCode;
            if (status is 301 or 302 or 303 or 307 or 308)
            {
                var location = response.Headers.Location;
                return (null, location == null ? null : location.IsAbsoluteUri ? location : new Uri(url, location));
            }
            if (status is 404 or 410) return (null, null);
            if (status is 401 or 403 && bucket.KeyProtected)
                throw new MetadataProviderException(bucket.Source, MetadataErrorKind.Configuration, $"{Capitalized(bucket.Source)} refused the key (HTTP {status}).", status);
            if (status == 429 || status >= 500)
                throw Transient(bucket, $"{Capitalized(bucket.Source)} is busy (HTTP {status}); music matching continues shortly.",
                                ProviderRequestLimiter.RetryDelay(response.Headers.RetryAfter, DateTimeOffset.UtcNow, TimeSpan.Zero) is { } delay && delay > TimeSpan.Zero ? delay : null,
                                status);
            if (status is < 200 or >= 300)
                throw new MetadataProviderException(bucket.Source, MetadataErrorKind.Permanent, $"{Capitalized(bucket.Source)} refused the request (HTTP {status}).", status);
            try
            {
                return (await BoundedReads.ReadAsync(response.Content, maxBytes, cancellationToken).ConfigureAwait(false), null);
            }
            catch (ResponseTooLargeException)
            {
                throw new MetadataProviderException(bucket.Source, MetadataErrorKind.Permanent, $"{Capitalized(bucket.Source)} sent more than Snacks accepts.");
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException)
            {
                throw Transient(bucket, $"The answer from {bucket.Source} was cut off.", null);
            }
        }
    }

    private static MetadataProviderException Transient(MusicBucket bucket, string message, TimeSpan? retryAfter, int? status = null)
        => new(bucket.Source, MetadataErrorKind.Transient, message, status, retryAfter);

    private static string Capitalized(string text) => text.Length == 0 ? text : char.ToUpperInvariant(text[0]) + text[1..];

    /// <summary> A SHA-256 prefix of the header values (keys), so a changed key never reads another key's cached answers. </summary>
    private static string Fingerprint(IReadOnlyList<KeyValuePair<string, string>>? headers)
    {
        if (headers == null || headers.Count == 0) return "-";
        var text = string.Join("\n", headers.Select(h => h.Key + "=" + h.Value));
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..16];
    }

    private static string BuildUserAgent()
    {
        var assembly = typeof(MusicWeb).Assembly;
        var version = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
                      ?? assembly.GetName().Version?.ToString(3) ?? "0";
        var plus = version.IndexOf('+');
        if (plus >= 0) version = version[..plus];
        var clean = new string(version.Where(ch => char.IsAsciiLetterOrDigit(ch) || ch is '.' or '-').ToArray());
        return $"Snacks/{(clean.Length == 0 ? "0" : clean)} ( https://github.com/derekshreds/Snacks )";
    }
}
