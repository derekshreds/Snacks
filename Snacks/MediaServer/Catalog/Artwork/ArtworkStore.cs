using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using SkiaSharp;
using Snacks.MediaServer.Catalog.Providers;
using Snacks.MediaServer.Catalog.Providers.Tmdb;

namespace Snacks.MediaServer.Catalog.Artwork;

/// <summary>
///     File-system implementation of <see cref="IArtworkStore"/> under <c>metadataPath/artwork</c> (resolved per
///     operation, so a storage move at runtime takes effect at once; nothing is created on disk until the first ingest).
///     <code>
///     artwork/originals/ab/cd/&lt;key&gt;        the original bytes (extension-less; the key is their SHA-256)
///     artwork/originals/ab/cd/&lt;key&gt;.json   ArtworkInfo: format, display size, alpha, colors
///     artwork/variants/ab/cd/&lt;key&gt;/&lt;w&gt;.webp|png   rendered variants (LRU, ArtworkCacheMaxMb)
///     artwork/derived/ab/&lt;hash&gt;             memos: artist-mosaic cover set → mosaic key; provider image source → key
///     artwork/tmp/                         temporary files; every write is temp + rename (atomic)
///     </code>
///     <para><b>Concurrency.</b> Writes and deletes of one original serialize on a per-key stripe lock, so the garbage
///     collector re-checks an original's age under the same lock an ingest uses to refresh it. Variant renders are
///     single-flighted per (key, width) and bounded by <see cref="ArtworkStoreOptions.VariantConcurrency"/>; ingest
///     decodes by <see cref="ArtworkStoreOptions.IngestConcurrency"/>. The read path never queries the database.</para>
/// </summary>
public sealed partial class ArtworkStore : IArtworkStore, IDisposable, IAsyncDisposable
{
    private const string OriginalsFolder = "originals";
    private const string VariantsFolder = "variants";
    private const string DerivedFolder = "derived";
    private const string TempFolder = "tmp";
    private const string MosaicMemoVersion = "artist-mosaic-v1";
    private const string SourceMemoVersion = "source-v1";
    private const int MosaicTile = 500;
    private const string ProviderName = "tmdb";
    private static readonly TimeSpan TempFileAge = TimeSpan.FromHours(1);
    private static readonly TimeSpan RenderDeadline = TimeSpan.FromMinutes(2);

    // Home's widths rendered in the background (one at a time, through the same slots and single flights as a request's).
    private readonly System.Threading.Channels.Channel<(string Key, int Width)> _prerender =
        System.Threading.Channels.Channel.CreateUnbounded<(string Key, int Width)>(new System.Threading.Channels.UnboundedChannelOptions { SingleReader = true });
    private readonly ConcurrentDictionary<(string Key, int Width), byte> _prerenderQueued = new();
    private int _prerendersDone;
    // The worker is owned by the media server's lifecycle — one run per enabled period, registered with the
    // feature (turning it off or stopping the host cancels the run, and the feature waits for it within MediaServerFeature.WorkerStopBound),
    // and stopped for good when the store is disposed (its channel completed). It was started once and never stopped: a render went on
    // writing after the host stopped, after the media server was turned off, and after a test fixture had deleted the work tree.
    private readonly object _workerSync = new();
    private readonly CancellationTokenSource _disposed = new();
    private readonly MediaServerFeature? _feature;
    private Task _worker = Task.CompletedTask;
    private CancellationToken _workerStop = new(canceled: true);
    private int _disposing;

    private static readonly JsonSerializerOptions InfoJson = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private readonly MediaServerPaths? _paths;
    private readonly MediaServerSettingsStore? _settings;
    private readonly PlaybackActivity? _activity;
    private int _prerenderFailures;
    private long _prerenderYields;
    private long _prerenderAborts;
    private long _prerenderPauses;
    // What the worker's last yield to playback ended with (the worker alone touches them).
    private bool _floorReleased;
    private TimeSpan _yielded;
    // Per-key back-off. The worker alone touches _deferred, _failedKeysInRun and _rendererFailures.
    private readonly ConcurrentDictionary<string, KeyFailure> _keyFailures = new(StringComparer.Ordinal);
    private readonly List<(string Key, int Width)> _deferred = [];
    private readonly HashSet<string> _failedKeysInRun = new(StringComparer.Ordinal);
    private int _rendererFailures;
    // Keys whose original's decode was rejected, with the original's identity then (OriginalIdentity): a request
    // answers "no image" for them at once, without decoding again, until the original changes. Any render may write it.
    // Bounded by forgetting the OLDEST entry at the cap, never by clearing them all.
    private readonly BoundedMemo _rejected = new(MaxRejectedKeys);
    /// <summary> The most rejected keys remembered (a store of corrupt originals cannot grow it without end). </summary>
    private const int MaxRejectedKeys = 4096;
    // Serialises RememberRejected's check-then-set (two widths of one original rejected at once).
    private readonly object _rejectedSync = new();
    // Keys whose original could not be READ, with the original's signature then — only so
    // that its Warning is logged once per original. Never consulted to answer a request (an I/O error can pass: every ask reads it again).
    // Bounded as _rejected is (the oldest forgotten at the cap).
    private readonly BoundedMemo _unreadable = new(MaxRejectedKeys);
    private readonly ArtworkStoreOptions _options;
    private readonly ProviderRequestLimiter _limiter;
    private readonly IHttpClientFactory _clients;
    private readonly TimeProvider _time;
    private readonly SemaphoreSlim _variantSlots;
    private readonly SemaphoreSlim _ingestSlots;
    private readonly SemaphoreSlim[] _stripes = Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();
    private readonly ConcurrentDictionary<string, Lazy<Task<string?>>> _renders = new(StringComparer.Ordinal);
    // The background render of a flight (a request that joins it ends its pauses).
    private readonly ConcurrentDictionary<string, PrerenderGate> _gates = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, ArtworkInfo> _infos = new(StringComparer.Ordinal);
    private readonly ArtworkVariantIndex _index = new();
    private readonly object _rootSync = new();
    private string? _root;
    private int _trimming;
    private int _rendersStarted;
    private int _identityReads;

    /// <summary> Creates the store over the media server's metadata path. </summary>
    /// <param name="paths"> Storage locations. </param>
    /// <param name="settings"> Media server settings (<c>MetadataPath</c>, <c>ArtworkCacheMaxMb</c>). </param>
    /// <param name="options"> Tunables. </param>
    /// <param name="limiter"> The shared provider limiter (<c>tmdb-images</c> bucket). </param>
    /// <param name="clients"> HTTP clients (<see cref="TmdbMetadataProvider.ImageClientName"/>). </param>
    /// <param name="time"> Clock. </param>
    /// <param name="activity"> Playback starting or decoding a lead — the background pre-render yields to it. </param>
    /// <param name="feature">
    ///     The media server switch — the background pre-render runs only while it is on, as a registered
    ///     worker run of its enabled period (null: no switch, e.g. a library-only composition; the store's disposal still stops it).
    /// </param>
    public ArtworkStore(MediaServerPaths paths, MediaServerSettingsStore settings, ArtworkStoreOptions options,
                        ProviderRequestLimiter limiter, IHttpClientFactory clients, TimeProvider time, PlaybackActivity? activity = null,
                        MediaServerFeature? feature = null)
        : this(options, limiter, clients, time, activity, settings)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(settings);
        _paths    = paths;
        _feature  = feature;
        if (feature != null) feature.StateChanged += OnFeatureStateChanged;
    }

    /// <summary> Test view: the pre-render worker's current run (completed when none runs). </summary>
    internal Task PrerenderWorker
    {
        get { lock (_workerSync) return _worker; }
    }

    /// <summary> Test view: canceled once the worker's current run is told to stop. </summary>
    internal CancellationToken PrerenderStopping
    {
        get { lock (_workerSync) return _workerStop; }
    }

    /// <summary> Test constructor: <see cref="ArtworkStoreOptions.RootOverride"/> and <see cref="ArtworkStoreOptions.VariantBudgetOverride"/> must be set. </summary>
    internal ArtworkStore(ArtworkStoreOptions options, ProviderRequestLimiter limiter, IHttpClientFactory clients, TimeProvider time,
                          PlaybackActivity? activity = null, MediaServerSettingsStore? settings = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(limiter);
        ArgumentNullException.ThrowIfNull(clients);
        ArgumentNullException.ThrowIfNull(time);
        _activity     = activity;
        _settings     = settings;
        _options      = options;
        _limiter      = limiter;
        _clients      = clients;
        _time         = time;
        _variantSlots = new SemaphoreSlim(Math.Clamp(options.VariantConcurrency, 1, 16));
        _ingestSlots  = new SemaphoreSlim(Math.Clamp(options.IngestConcurrency, 1, 16));
    }

    /// <summary> Test hook: variant renders started (single-flight assertions). </summary>
    internal int RendersStarted => Volatile.Read(ref _rendersStarted);

    /// <summary> Test hook: content reads (sha256) of an original made to check a remembered identity. </summary>
    internal int IdentityReads => Volatile.Read(ref _identityReads);

    /// <summary> Test hook: background pre-renders finished (made or found made). </summary>
    internal int PrerendersDone => Volatile.Read(ref _prerendersDone);

    /// <summary> Test hook: pre-renders queued or running. </summary>
    internal int PrerendersPending => _prerenderQueued.Count;

    /// <summary> Test hook: waits of the pre-render for playback to go quiet. </summary>
    internal long PrerenderYields => Interlocked.Read(ref _prerenderYields);

    /// <summary> Test hook: background renders that failed with an unexpected error (the worker went on). </summary>
    internal int PrerenderFailures => Volatile.Read(ref _prerenderFailures);

    /// <summary> Test hook: throws in the worker before a render (an unexpected failure). </summary>
    internal Action<string, int>? PrerenderFault { get; set; }

    /// <summary>
    ///     Whether the background pre-render runs — the module configured widths and the owner's switch
    ///     (<see cref="MediaServerSettings.ArtworkPrerenderEnabled"/>, read live: off stops queuing and drops what is queued) is on.
    /// </summary>
    /// <remarks> And the media server is on (a store without a switch: always). </remarks>
    private bool PrerenderEnabled => _options.PrerenderWidths.Count > 0 && (_settings?.Current.ArtworkPrerenderEnabled ?? true) && (_feature?.IsEnabled ?? true);

    /// <summary> While playback stays busy, one background render still goes this often (the starvation floor). </summary>
    internal static readonly TimeSpan PrerenderStarvationFloor = TimeSpan.FromSeconds(30);

    /// <summary>
    ///     The first back-off after an unexpected failure (doubling, at most <see cref="PrerenderMaxBackoff"/>) —
    ///     A failing key's, and the worker's once the renderer itself fails.
    /// </summary>
    internal static readonly TimeSpan PrerenderBackoff = TimeSpan.FromSeconds(5);

    /// <summary> The longest back-off. </summary>
    internal static readonly TimeSpan PrerenderMaxBackoff = TimeSpan.FromMinutes(2);

    /// <summary> A key whose background renders failed this many times (the renderer otherwise working) is skipped until it changes. </summary>
    internal const int PrerenderKeyGiveUp = 3;

    /// <summary>
    ///     Test hook: background renders stopped before their end — only when the owner's switch went off while one paused (a playback
    ///     start pauses a render, <see cref="PrerenderPauses"/>; it never stops it).
    /// </summary>
    internal long PrerenderAborts => Interlocked.Read(ref _prerenderAborts);

    /// <summary> Test hook: failures in a row of <paramref name="key"/>'s background renders (0: none recorded). </summary>
    internal int KeyFailureCount(string key) => _keyFailures.TryGetValue(key, out var failure) ? failure.Count : 0;

    /// <summary> Test hook: whether the worker gave <paramref name="key"/> up (until it changes). </summary>
    internal bool KeyGivenUp(string key) => _keyFailures.TryGetValue(key, out var failure) && failure.GivenUp;

    /// <summary> Test hook: pauses of background renders between their steps (each went on where it stopped). </summary>
    internal long PrerenderPauses => Interlocked.Read(ref _prerenderPauses);

    /// <summary>
    ///     Test hook: called as each step of a render runs (after any pause before it) — <c>read</c>, <c>decode</c>,
    ///     <c>resize</c>, <c>encode</c>, then <c>encoded</c> before the write.
    /// </summary>
    internal Action<string, string>? RenderStepHook { get; set; }

    /// <summary>
    ///     The starvation floor's render (one per <see cref="PrerenderStarvationFloor"/> of
    ///     busy playback) never runs beside a local lead before its first segment: before each of its steps it waits for a moment with none —
    ///     at most this long per step. With local leads that never leave such a moment (a host that starts a local transcode every second for
    ///     minutes), one step goes per minute: the backlog still advances.
    /// </summary>
    internal static readonly TimeSpan PrerenderLeadGapBound = TimeSpan.FromSeconds(60);

    /// <summary> Test hook: renders running now (single flights; a background one counts once it began). </summary>
    internal int RenderFlights => _renders.Count;

    /// <summary> Test hook: callers that joined a render already running. </summary>
    internal int RenderJoins => Volatile.Read(ref _renderJoins);

    private int _renderJoins;

    /// <summary> Test hook: the render slots (a test takes them all to stand for a burst of renders). </summary>
    internal SemaphoreSlim VariantSlots => _variantSlots;

    /// <summary> The store's root directory (<c>metadataPath/artwork</c>). </summary>
    internal string RootDirectory => Root();

    /******************************************************************
     *  Ingest
     ******************************************************************/

    /// <inheritdoc/>
    public async Task<ArtworkIngestResult> IngestFromBytesAsync(byte[] bytes, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        if (bytes.Length == 0) throw new ArtworkRejectedException(ArtworkRejectReason.Empty);
        if (bytes.Length > ArtworkLimits.MaxBytes) throw new ArtworkRejectedException(ArtworkRejectReason.TooLarge);
        if (ArtworkCodec.Sniff(bytes) == null) throw new ArtworkRejectedException(ArtworkRejectReason.UnsupportedFormat);

        var key  = ArtworkKeys.Compute(bytes);
        var root = Root();
        var existing = await RefreshExistingAsync(root, key, cancellationToken).ConfigureAwait(false);
        if (existing != null) return ArtworkIngestResult.From(existing, created: false);

        ArtworkInfo info;
        await _ingestSlots.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            info = Analyze(key, bytes);
        }
        finally
        {
            _ingestSlots.Release();
        }

        var stripe = Stripe(key);
        await stripe.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var original = OriginalPath(root, key);
            if (!File.Exists(original)) await WriteAtomicAsync(root, original, bytes, durable: true, cancellationToken).ConfigureAwait(false);
            SetWritten(original);
            await WriteAtomicAsync(root, InfoPath(root, key), JsonSerializer.SerializeToUtf8Bytes(info, InfoJson), durable: true, cancellationToken)
                .ConfigureAwait(false);
            _infos[key] = info;
        }
        finally
        {
            stripe.Release();
        }
        QueuePrerender(root, key, info, except: null);         // Home's widths before the first Home asks
        return ArtworkIngestResult.From(info, created: true);
    }

    /// <inheritdoc/>
    public async Task<ArtworkIngestResult> IngestFromFileAsync(string path, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) || path.Any(char.IsControl))
            throw new ArtworkRejectedException(ArtworkRejectReason.RefusedSource);
        byte[] bytes;
        await using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 64 * 1024,
                                                 FileOptions.Asynchronous | FileOptions.SequentialScan))
        {
            if (stream.CanSeek && stream.Length > ArtworkLimits.MaxBytes) throw new ArtworkRejectedException(ArtworkRejectReason.TooLarge);
            try
            {
                bytes = await BoundedReads.ReadAsync(stream, ArtworkLimits.MaxBytes, cancellationToken).ConfigureAwait(false);
            }
            catch (ResponseTooLargeException)
            {
                throw new ArtworkRejectedException(ArtworkRejectReason.TooLarge);
            }
        }
        return await IngestFromBytesAsync(bytes, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<ArtworkIngestResult?> IngestFromUrlAsync(Uri url, CancellationToken cancellationToken)
    {
        if (!IsAllowedImageUrl(url)) throw new ArtworkRejectedException(ArtworkRejectReason.RefusedSource);

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(_options.DownloadTimeout);
        byte[] bytes;
        try
        {
            using var response = await _limiter.SendAsync(_clients.CreateClient(TmdbMetadataProvider.ImageClientName),
                                                          () => new HttpRequestMessage(HttpMethod.Get, url),
                                                          TmdbMetadataProvider.ImageProviderKey,
                                                          TmdbMetadataProvider.ImageRequestsPerSecond,
                                                          TmdbMetadataProvider.ImageConcurrency,
                                                          deadline.Token).ConfigureAwait(false);
            var status = (int)response.StatusCode;
            if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone) return null;
            if (status is 408 or 425 or 429 or >= 500)
            {
                var retryAfter = ProviderRequestLimiter.RetryDelay(response.Headers.RetryAfter, _time.GetUtcNow(), TimeSpan.FromSeconds(30));
                throw new MetadataProviderException(ProviderName, MetadataErrorKind.Transient,
                                                    $"image.tmdb.org is temporarily unavailable (HTTP {status}).", status, retryAfter);
            }
            if (!response.IsSuccessStatusCode)
                throw new MetadataProviderException(ProviderName, MetadataErrorKind.Permanent, $"image.tmdb.org refused the request (HTTP {status}).", status);
            if (response.Content.Headers.ContentLength > ArtworkLimits.MaxBytes) throw new ArtworkRejectedException(ArtworkRejectReason.TooLarge);
            bytes = await BoundedReads.ReadAsync(response.Content, ArtworkLimits.MaxBytes, deadline.Token).ConfigureAwait(false);
        }
        catch (ResponseTooLargeException)
        {
            throw new ArtworkRejectedException(ArtworkRejectReason.TooLarge);
        }
        catch (ProviderRateLimitException ex)
        {
            throw new MetadataProviderException(ProviderName, MetadataErrorKind.Transient, "TMDB images are cooling down after rate limiting.",
                                                retryAfter: TimeSpan.FromSeconds(ex.RetryAfterSeconds));
        }
        catch (HttpRequestException)
        {
            throw new MetadataProviderException(ProviderName, MetadataErrorKind.Transient, "Could not reach image.tmdb.org.");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new MetadataProviderException(ProviderName, MetadataErrorKind.Transient, "The image download took too long.");
        }
        return await IngestFromBytesAsync(bytes, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<ArtworkIngestResult?> IngestFromProviderAsync(IMediaMetadataProvider provider, MetadataImageRef image, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(provider);
        ArgumentNullException.ThrowIfNull(image);
        var data = await provider.FetchImageAsync(image, cancellationToken).ConfigureAwait(false);
        return data == null ? null : await IngestFromBytesAsync(data.Bytes, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    ///     <see langword="true"/> only for <c>https://image.tmdb.org/t/p/{size}/{file}.(jpg|jpeg|png|webp)</c> on the
    ///     default port with no user info, query or fragment (the path is checked after <see cref="Uri"/> normalized
    ///     dot segments, and may hold no escapes).
    /// </summary>
    /// <param name="url"> The candidate. </param>
    public static bool IsAllowedImageUrl(Uri? url)
        => url is { IsAbsoluteUri: true }
           && url.Scheme == Uri.UriSchemeHttps
           && string.Equals(url.IdnHost, TmdbImages.Host, StringComparison.Ordinal)
           && url.IsDefaultPort
           && url.UserInfo.Length == 0
           && url.Query.Length == 0
           && url.Fragment.Length == 0
           && TmdbImagePath().IsMatch(url.AbsolutePath);

    [GeneratedRegex(@"^/t/p/(?:original|[wh][0-9]{1,4})/[A-Za-z0-9_-]{1,100}\.(?:jpg|jpeg|png|webp)$", RegexOptions.CultureInvariant)]
    private static partial Regex TmdbImagePath();

    /// <summary> Validates, decodes at thumbnail scale and measures one original (no I/O). </summary>
    private static ArtworkInfo Analyze(string key, byte[] bytes)
    {
        using var bitmap = ArtworkCodec.Decode(bytes, ArtworkColorPicker.SampleSize, out var header);
        var opaque = ArtworkCodec.IsOpaque(bitmap);
        return new ArtworkInfo
        {
            Key      = key,
            Format   = header.Format,
            Width    = header.Width,
            Height   = header.Height,
            HasAlpha = !opaque,
            Colors   = ArtworkColorPicker.Pick(bitmap),
            Bytes    = bytes.Length,
            Tone     = opaque ? null : ArtworkToneMeter.Measure(bitmap),
            Version  = ArtworkInfo.CurrentVersion,
        };
    }

    /// <summary>
    ///     When the original is stored: restarts its grace period and returns its info (no decode — except once for an
    ///     image with transparency whose info predates tones, <see cref="ArtworkInfo.CurrentVersion"/>: it is analyzed
    ///     again from the stored original, never downloaded again).
    /// </summary>
    private async Task<ArtworkInfo?> RefreshExistingAsync(string root, string key, CancellationToken cancellationToken)
    {
        var stripe = Stripe(key);
        await stripe.WaitAsync(cancellationToken).ConfigureAwait(false);
        bool upgrade;
        ArtworkInfo? info;
        try
        {
            var original = OriginalPath(root, key);
            if (!File.Exists(original)) return null;
            info = ReadInfo(root, key);
            if (info == null) return null;   // the caller re-analyzes and rewrites the info file
            SetWritten(original);
            upgrade = info.HasAlpha && info.Version < ArtworkInfo.CurrentVersion;
        }
        finally
        {
            stripe.Release();
        }
        if (!upgrade) return info;
        _infos.TryRemove(key, out _);
        return await RebuildInfoAsync(root, key, cancellationToken).ConfigureAwait(false) ?? info;
    }

    /******************************************************************
     *  Artist mosaic
     ******************************************************************/

    /// <inheritdoc/>
    public async Task<ArtworkIngestResult?> ComposeArtistImageAsync(IReadOnlyList<string> coverKeys, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(coverKeys);
        var root  = Root();
        var known = coverKeys.Where(ArtworkKeys.IsValid).Distinct(StringComparer.Ordinal)
                             .Select(key => ReadInfo(root, key)).OfType<ArtworkInfo>().ToList();
        if (known.Count == 0) return null;
        if (known.Count < 4) return ArtworkIngestResult.From(known[0], created: false);

        var set = known.Take(4).ToList();
        var memo = MemoPath(root, ArtworkKeys.Compute(Encoding.UTF8.GetBytes(MosaicMemoVersion + "\n" + string.Join("\n", set.Select(i => i.Key)))));
        if (ReadMemo(memo) is { } memoKey && await RefreshExistingAsync(root, memoKey, cancellationToken).ConfigureAwait(false) is { } memoInfo)
            return ArtworkIngestResult.From(memoInfo, created: false);

        byte[] mosaic;
        await _ingestSlots.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            mosaic = await RenderMosaicAsync(root, set, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _ingestSlots.Release();
        }
        var result = await IngestFromBytesAsync(mosaic, cancellationToken).ConfigureAwait(false);
        await WriteAtomicAsync(root, memo, Encoding.ASCII.GetBytes(result.Key), durable: false, cancellationToken).ConfigureAwait(false);
        return result;
    }

    /// <summary> 2×2 mosaic, tiles in order top-left, top-right, bottom-left, bottom-right; each a centred square crop. </summary>
    private static async Task<byte[]> RenderMosaicAsync(string root, IReadOnlyList<ArtworkInfo> covers, CancellationToken cancellationToken)
    {
        using var canvasBitmap = new SKBitmap(new SKImageInfo(MosaicTile * 2, MosaicTile * 2, SKColorType.Rgba8888, SKAlphaType.Opaque, SKColorSpace.CreateSrgb()));
        using (var canvas = new SKCanvas(canvasBitmap))
        {
            canvas.Clear(SKColors.Black);
            for (var i = 0; i < covers.Count; i++)
            {
                var cover = covers[i];
                var bytes = await File.ReadAllBytesAsync(OriginalPath(root, cover.Key), cancellationToken).ConfigureAwait(false);
                var minWidth = cover.Width >= cover.Height
                    ? (int)Math.Ceiling(MosaicTile * (double)cover.Width / cover.Height)
                    : MosaicTile;
                using var decoded = ArtworkCodec.Decode(bytes, minWidth, out _);
                var side = Math.Min(decoded.Width, decoded.Height);
                using var square = new SKBitmap();
                if (!decoded.ExtractSubset(square, SKRectI.Create((decoded.Width - side) / 2, (decoded.Height - side) / 2, side, side)))
                    throw new ArtworkRejectedException(ArtworkRejectReason.Corrupt);
                var x = i % 2 * MosaicTile;
                var y = i / 2 * MosaicTile;
                if (side >= MosaicTile)
                {
                    using var tile = ArtworkCodec.Resize(square, MosaicTile);
                    canvas.DrawBitmap(tile, x, y, new SKSamplingOptions(SKFilterMode.Nearest), null);
                }
                else
                {
                    canvas.DrawBitmap(square, SKRect.Create(side, side), SKRect.Create(x, y, MosaicTile, MosaicTile),
                                      new SKSamplingOptions(SKCubicResampler.Mitchell), null);
                }
            }
        }
        return ArtworkCodec.EncodeJpeg(canvasBitmap);
    }

    /******************************************************************
     *  Read path
     ******************************************************************/

    /// <inheritdoc/>
    public ArtworkInfo? GetInfo(string key) => ArtworkKeys.IsValid(key) ? ReadInfo(Root(), key) : null;

    /// <inheritdoc/>
    public Task<ArtworkInfo?> TouchAsync(string key, CancellationToken cancellationToken)
        => ArtworkKeys.IsValid(key) ? RefreshExistingAsync(Root(), key, cancellationToken) : Task.FromResult<ArtworkInfo?>(null);

    /// <inheritdoc/>
    public async Task<ArtworkIngestResult?> FindSourceAsync(string sourceId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(sourceId)) return null;
        var root = Root();
        if (ReadMemo(SourceMemoPath(root, sourceId)) is not { } key) return null;
        var info = await RefreshExistingAsync(root, key, cancellationToken).ConfigureAwait(false);
        return info == null ? null : ArtworkIngestResult.From(info, created: false);
    }

    /// <inheritdoc/>
    public async Task RememberSourceAsync(string sourceId, string key, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(sourceId) || !ArtworkKeys.IsValid(key)) return;
        var root = Root();
        try
        {
            await WriteAtomicAsync(root, SourceMemoPath(root, sourceId), Encoding.ASCII.GetBytes(key), durable: false, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Debug("Media server: could not record an artwork source ({Error}); it is fetched again next time", ex.GetType().Name);
        }
    }

    /// <summary> The memo file of a named source (its name is a SHA-256 of the versioned source name: no path material). </summary>
    private static string SourceMemoPath(string root, string sourceId)
        => MemoPath(root, ArtworkKeys.Compute(Encoding.UTF8.GetBytes(SourceMemoVersion + "\n" + sourceId)));

    /// <inheritdoc/>
    public async Task<ArtworkVariant?> OpenVariantAsync(string key, int? width, CancellationToken cancellationToken)
    {
        if (width is { } requested && !ArtworkKeys.IsAllowedWidth(requested)) throw new ArgumentOutOfRangeException(nameof(width));
        if (!ArtworkKeys.IsValid(key)) return null;
        var root = Root();
        var info = ReadInfo(root, key) ?? await RebuildInfoAsync(root, key, cancellationToken, request: true).ConfigureAwait(false);
        if (info == null) return null;

        var effective = ArtworkKeys.EffectiveWidth(info.Width, width);
        if (effective == null)
            return OpenOriginal(root, key, info);

        for (var attempt = 0; attempt < 2; attempt++)
        {
            var path = FindVariant(root, key, effective.Value, info);
            // An original whose decode was rejected and that has not changed since
            // is "no image" at once — not decoded again with a Warning on every ask, and not queued again (the worker keeps its own tries).
            if (path == null && Rejected(root, key, info)) return null;
            if (path == null)
            {
                // A width not made yet is queued in the background with the rest of Home's widths; when every render slot is
                // taken (a cold Home's burst of cards) the nearest larger width already made is served at once instead of waiting for a slot
                // (briefly cached: the exact one replaces it); otherwise — or with none made — it is rendered now.
                if (_options.PrerenderWidths.Count > 0)
                {
                    QueuePrerender(root, key, info, except: null, also: effective.Value);
                    if (_variantSlots.CurrentCount == 0 && Nearest(root, key, effective.Value, info) is { } nearer)
                    {
                        _index.Touch(nearer.Path, Now);
                        var substitute = Open(nearer.Path, ContentTypeOf(nearer.Path), nearer.Width, $"\"{key}-{nearer.Width.ToString(CultureInfo.InvariantCulture)}\"");
                        if (substitute != null) return substitute with { Substitute = true };
                    }
                }
                try
                {
                    path = await RenderAsync(root, key, effective.Value, info, cancellationToken).ConfigureAwait(false);
                }
                catch (ArtworkRejectedException)
                {
                    return null;                                         // An image that cannot be decoded: no image
                }
            }
            if (path == null) return null;
            _index.Touch(path, Now);
            var opened = Open(path, ContentTypeOf(path), effective.Value, $"\"{key}-{effective.Value.ToString(CultureInfo.InvariantCulture)}\"");
            if (opened != null) return opened;
            // Evicted between lookup and open: render again once.
        }
        return null;
    }

    /// <summary>
    ///     The smallest width already made of <paramref name="key"/> that is larger than <paramref name="width"/> and at most
    ///     twice it (sharp where the width asked for is shown, and not many times its bytes), or null.
    /// </summary>
    private static (string Path, int Width)? Nearest(string root, string key, int width, ArtworkInfo info)
    {
        foreach (var candidate in ArtworkKeys.Widths)
        {
            if (candidate <= width || candidate > 2 * width) continue;
            if (ArtworkKeys.EffectiveWidth(info.Width, candidate) is not { } effective || effective <= width) continue;
            if (FindVariant(root, key, effective, info) is { } path) return (path, effective);
        }
        return null;
    }

    /// <summary>
    ///     Queues the background render of <see cref="ArtworkStoreOptions.PrerenderWidths"/> of <paramref name="key"/> (and
    ///     <paramref name="also"/>) that are not made yet — each width as this original makes it (never above its own), once — unless the
    ///     variants already fill <see cref="ArtworkStoreOptions.PrerenderBudgetShare"/> of their budget. One worker renders them in turn.
    ///     Never a key the worker gave up on (<see cref="PrerenderKeyGiveUp"/>) while it is unchanged; a changed
    ///     one starts over.
    /// </summary>
    private void QueuePrerender(string root, string key, ArtworkInfo info, int? except, int? also = null)
    {
        if (!PrerenderEnabled) return;
        if (_index.Loaded && _index.Bytes > Budget() * _options.PrerenderBudgetShare) return;
        if (GivenUp(root, key, info)) return;
        var widths = _options.PrerenderWidths.Select(w => ArtworkKeys.EffectiveWidth(info.Width, w)).Append(also).OfType<int>().Distinct();
        var queued = false;
        foreach (var width in widths)
        {
            if (width == except || FindVariant(root, key, width, info) != null || !_prerenderQueued.TryAdd((key, width), 0)) continue;
            _prerender.Writer.TryWrite((key, width));
            queued = true;
        }
        // Also when nothing new was queued but widths still wait (a run that stopped with a backlog: an ask restarts it).
        if (queued || !_prerenderQueued.IsEmpty) EnsureWorker();
    }

    /// <summary>
    ///     Starts the worker's run unless one is running — registered with the media server's current enabled
    ///     period (refused while it is off or turning off: nothing renders until it is on again) and stopped by that period's end or the
    ///     store's disposal.
    /// </summary>
    private void EnsureWorker()
    {
        lock (_workerSync)
        {
            if (!_worker.IsCompleted || _disposed.IsCancellationRequested) return;
            MediaServerFeature.WorkerRun? run = null;
            var period = CancellationToken.None;
            if (_feature != null)
            {
                period = _feature.EnabledToken;
                run    = _feature.TryBeginRun(period, "the background artwork renderer");
                if (run == null) return;
            }
            var stop = CancellationTokenSource.CreateLinkedTokenSource(period, _disposed.Token).Token;
            _workerStop = stop;
            _worker     = Task.Run(() => PrerenderLoopAsync(stop))
                              .ContinueWith(_ => run?.Dispose(), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
    }

    /// <summary> The media server back on with widths still queued: the worker's run of the new period. </summary>
    private void OnFeatureStateChanged(object? sender, MediaServerStateChangedEventArgs args)
    {
        // The widths still queued or put off (_prerenderQueued holds both; the channel is single-reader, which does not count).
        if (args.Current == MediaServerState.On && !_prerenderQueued.IsEmpty && PrerenderEnabled) EnsureWorker();
    }

    /// <summary>
    ///     Stops the pre-render worker for good — its channel completed, its run cancelled (a render in flight
    ///     stops before its next step and never writes), and awaited for at most <see cref="MediaServerFeature.WorkerStopBound"/> (a Warning
    ///     names it if it overruns). The container disposes the store at host disposal.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposing, 1) != 0) return;
        if (_feature != null) _feature.StateChanged -= OnFeatureStateChanged;
        _prerender.Writer.TryComplete();
        _disposed.Cancel();
        Task worker;
        lock (_workerSync) worker = _worker;
        try
        {
            await worker.WaitAsync(MediaServerFeature.WorkerStopBound).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            Log.Warning("Media server: the background artwork renderer was still running {Bound} after the artwork store was disposed", MediaServerFeature.WorkerStopBound);
        }
    }

    /// <inheritdoc cref="DisposeAsync"/>
    public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();

    /// <summary>
    ///     Renders the queued widths one at a time (a request's render of the same width joins it), resting
    ///     <see cref="ArtworkStoreOptions.PrerenderPacing"/> times each render's own time after it (at least
    ///     <see cref="ArtworkStoreOptions.PrerenderRestFloor"/>): background work, never a full core beside a starting playback.
    /// </summary>
    /// <remarks>
    ///     <para>Before each render the worker yields to playback — it waits while <see cref="PlaybackActivity"/>
    ///     is busy (a transcode producer before its first segment, a held request, a create less than 5 s old; busy until 3 s after the last of
    ///     them), at most <see cref="PrerenderStarvationFloor"/> per render, so the backlog never stops (a large one finishes in quiet time).
    ///     Pacing alone left the backlog of a fresh scan taking ≈ 0.24 core from a starting stress-film lead (+1.67 s to its first picture).
    ///     With the owner's switch off nothing queued is rendered. A render already running when a playback starts gives the CPU back
    ///     between its steps (running to its end beside the start would cost the start): it pauses there and goes on with what it made,
    ///     never stopped and done again (<see cref="PrerenderGate"/>); the floor's render pauses only for a local lead before its first
    ///     segment.</para>
    ///     <para>The worker is the only one and must outlive any failure: an unexpected exception is logged and
    ///     the worker goes on. It backs off <b>per key</b> — a width that fails puts off its key's widths
    ///     (<see cref="PrerenderBackoff"/>, doubling while the key goes on failing, at most <see cref="PrerenderMaxBackoff"/>) while every other
    ///     key goes on at once, and a key that failed <see cref="PrerenderKeyGiveUp"/> times is skipped until it changes (a player's request
    ///     still renders it); a back-off of the whole worker would let a run of one key's failing widths stall the whole backlog (5, 10, 20,
    ///     40, 80 s, then 2 min each). A renderer that fails every key is still caught: once two keys failed with no success
    ///     between, the worker itself backs off after each failure (5 s, doubling to 2 min; a success resets it) and that failed width is done
    ///     with (rendered when asked).</para>
    /// </remarks>
    /// <param name="stop"> The run's stop — the media server turned off, the host stopping, the store disposed. </param>
    private async Task PrerenderLoopAsync(CancellationToken stop)
    {
        var time = _options.PrerenderTime ?? TimeProvider.System;
        while (!stop.IsCancellationRequested)
        {
            try
            {
                while (await NextPrerenderAsync(time, stop).ConfigureAwait(false) is { } next)
                    await PrerenderOneAsync(time, next.Key, next.Width, stop).ConfigureAwait(false);
                return;                                                   // the channel was completed: nothing more will come
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                return;                                                   // Stopped (what is still queued waits for the next run)
            }
            catch (Exception ex)
            {
                // Outside one render's own handling (the reader, the clock): logged, and the loop starts over after a back-off.
                Log.Warning(ex, "Media server: the background artwork renderer failed; it starts again shortly");
                await PauseAsync(time, RendererBackoff(++_rendererFailures), stop).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    ///     The next width to render — a put-off width whose key's back-off is over (oldest first), else the next
    ///     queued one (put off when its key is backing off; dropped when its key was given up on and is unchanged); when only put-off widths
    ///     remain, it waits for the first back-off to end or a new width to come. Null when the channel is completed and nothing is put off.
    /// </summary>
    private async Task<(string Key, int Width)?> NextPrerenderAsync(TimeProvider time, CancellationToken cancellationToken)
    {
        var completed = false;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();             // Nothing more is taken once the run is told to stop
            var now = time.GetTimestamp();
            for (var i = 0; i < _deferred.Count; i++)
            {
                var item = _deferred[i];
                if (KeyWait(item.Key, now) > TimeSpan.Zero) continue;
                _deferred.RemoveAt(i);
                return item;
            }
            if (!completed && _prerender.Reader.TryRead(out var next))
            {
                if (_keyFailures.TryGetValue(next.Key, out var failure) && failure.GivenUp)
                {
                    Finished(next.Key, next.Width);                       // given up and unchanged (a change cleared it as it queued)
                    continue;
                }
                if (KeyWait(next.Key, now) > TimeSpan.Zero)
                {
                    _deferred.Add(next);
                    continue;
                }
                return next;
            }
            if (_deferred.Count == 0)
            {
                if (completed || !await _prerender.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false)) return null;
                continue;
            }
            var wait = _deferred.Min(item => KeyWait(item.Key, now));
            if (completed)
            {
                await PauseAsync(time, wait, cancellationToken).ConfigureAwait(false);
                continue;
            }
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var arrived = _prerender.Reader.WaitToReadAsync(stop.Token).AsTask();
            var elapsed = Task.Delay(wait, time, stop.Token);
            await Task.WhenAny(arrived, elapsed).ConfigureAwait(false);
            if (arrived.IsCompletedSuccessfully && !arrived.Result) completed = true;
            stop.Cancel();
        }
    }

    /// <summary> One width — yield to playback, render, rest; never throws. </summary>
    private async Task PrerenderOneAsync(TimeProvider time, string key, int width, CancellationToken stop)
    {
        var rendered = false;
        var failed = false;
        var started = time.GetTimestamp();
        PrerenderGate? gate = null;
        var made = false;
        try
        {
            while (true)
            {
                // A stopped run renders nothing more (the width is done with; it queues again when asked).
                if (!PrerenderEnabled || stop.IsCancellationRequested) return;
                await YieldToPlaybackAsync(time, stop).ConfigureAwait(false);
                if (!PrerenderEnabled || stop.IsCancellationRequested) return;
                PrerenderFault?.Invoke(key, width);
                started = time.GetTimestamp();
                var root = Root();
                if (ReadInfo(root, key) is not { } info || FindVariant(root, key, width, info) != null) break;
                rendered = true;
                gate = Gate(time, stop);                                 // The render stops at its next step, and never writes, once stopped
                try
                {
                    // Made only when a variant came out — null (the original gone)
                    // is neither a success nor a failure; a rejected decode throws and is the key's failure (below).
                    made = await RenderAsync(root, key, width, info, CancellationToken.None, gate).ConfigureAwait(false) != null;
                    break;
                }
                catch (PrerenderYieldedException)
                {
                    // A playback start pauses a render between its steps (it goes on where it stopped);
                    // it stops only when the owner's switch went off meanwhile — then nothing more is rendered (the loop ends just above).
                    rendered = false;
                    Interlocked.Increment(ref _prerenderAborts);
                }
            }
        }
        catch (ArtworkRejectedException ex)
        {
            // An original that cannot be decoded (or resized, or encoded) is the key's failure — backed off and given
            // up after three like any other; counting it as made would start the key's failures over (RenderCoreAsync logged it).
            failed = true;
            Interlocked.Increment(ref _prerenderFailures);
            Log.Debug(ex, "Media server: a background artwork render of {Key} at {Width} was rejected", key, width);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            Log.Debug(ex, "Media server: a background artwork render of {Key} at {Width} did not finish", key, width);
        }
        catch (Exception ex)
        {
            failed = true;
            Interlocked.Increment(ref _prerenderFailures);
            Log.Warning(ex, "Media server: a background artwork render of {Key} at {Width} failed; the renderer goes on", key, width);
        }
        finally
        {
            if (!failed) Finished(key, width);
        }
        if (failed)
        {
            await FailedAsync(time, key, width, stop).ConfigureAwait(false);
            return;
        }
        _failedKeysInRun.Clear();                                         // a success (or a width with nothing to do): the renderer works
        _rendererFailures = 0;
        // A key's failures count in a row — one that renders is no longer failing.
        if (made) _keyFailures.TryRemove(key, out _);
        if (rendered && _options.PrerenderPacing > 0)
        {
            // The render's own working time (its pauses are not work).
            var spent = time.GetElapsedTime(started) - (gate?.Paused ?? TimeSpan.Zero);
            if (spent < TimeSpan.Zero) spent = TimeSpan.Zero;
            var rest = TimeSpan.FromTicks(Math.Max(ArtworkStoreOptions.PrerenderRestFloor.Ticks, (long)(spent.Ticks * _options.PrerenderPacing)));
            await Task.Delay(rest, time, stop).ConfigureAwait(false);    // A stop ends the rest (the run then ends)
        }
    }

    /// <summary>
    ///     After an unexpected failure of <paramref name="key"/> at <paramref name="width"/>. While it is the only
    ///     key that failed since the last success, the key is to blame: its widths are put off (<see cref="PrerenderBackoff"/> doubled per
    ///     failure of the key, at most <see cref="PrerenderMaxBackoff"/>; this width too, to be tried again), or — at its
    ///     <see cref="PrerenderKeyGiveUp"/>th failure — skipped until it changes. Once a second key failed with no success between, the
    ///     renderer is: this width is done with and the worker pauses (5 s, doubling to 2 min while failures go on).
    /// </summary>
    private async Task FailedAsync(TimeProvider time, string key, int width, CancellationToken stop)
    {
        _failedKeysInRun.Add(key);
        if (_failedKeysInRun.Count < 2)
        {
            var root = Root();
            var failure = _keyFailures.GetOrAdd(key, _ => new KeyFailure());
            failure.Count++;
            failure.Identity = Identity(root, key, ReadInfo(root, key));   // one read per failure, never per ask
            if (failure.Count >= PrerenderKeyGiveUp)
            {
                failure.GivenUp = true;
                Log.Warning("Media server: background renders of artwork {Key} failed {Count} times; it is skipped until it changes (a request still renders it unless its decode was rejected)",
                            key, failure.Count);
                Finished(key, width);
                for (var i = _deferred.Count - 1; i >= 0; i--)
                {
                    if (_deferred[i].Key != key) continue;
                    Finished(key, _deferred[i].Width);
                    _deferred.RemoveAt(i);
                }
                return;
            }
            failure.RetryAt = time.GetTimestamp() + (long)(Backoff(failure.Count).TotalSeconds * time.TimestampFrequency);
            _deferred.Add((key, width));
            return;
        }
        Finished(key, width);
        await PauseAsync(time, RendererBackoff(++_rendererFailures), stop).ConfigureAwait(false);
    }

    /// <summary> A queued width is done with (made, found made, given up, or failed for good): no longer pending. </summary>
    private void Finished(string key, int width)
    {
        _prerenderQueued.TryRemove((key, width), out _);
        Interlocked.Increment(ref _prerendersDone);
    }

    /// <summary> How long <paramref name="key"/>'s widths are still put off (zero when it is not backing off). </summary>
    private TimeSpan KeyWait(string key, long now)
    {
        if (!_keyFailures.TryGetValue(key, out var failure) || failure.RetryAt <= now) return TimeSpan.Zero;
        var time = _options.PrerenderTime ?? TimeProvider.System;
        return TimeSpan.FromSeconds((double)(failure.RetryAt - now) / time.TimestampFrequency);
    }

    /// <summary> <see cref="PrerenderBackoff"/> doubled for each failure after the first, at most <see cref="PrerenderMaxBackoff"/>. </summary>
    private static TimeSpan Backoff(int failures)
        => TimeSpan.FromTicks(Math.Min(PrerenderMaxBackoff.Ticks, PrerenderBackoff.Ticks << Math.Clamp(failures - 1, 0, 10)));

    /// <summary> The worker's pause after the <paramref name="failures"/>th failure in a row of a failing renderer. </summary>
    private static TimeSpan RendererBackoff(int failures) => Backoff(failures);

    /// <summary> Waits <paramref name="wait"/> on the worker's clock (ended early by <paramref name="stop"/>); never throws. </summary>
    private static async Task PauseAsync(TimeProvider time, TimeSpan wait, CancellationToken stop = default)
    {
        try { await Task.Delay(wait, time, stop).ConfigureAwait(false); }
        catch (Exception ex) { Log.Debug(ex, "Media server: the background artwork renderer's pause was cut short"); }
    }

    /// <summary>
    ///     Whether <paramref name="key"/>'s original was rejected by a decode and has not changed since. A changed
    ///     original is forgotten here and decoded again. Only a REJECTED decode counts: a key the worker gave up for other failures (a renderer
    ///     that fails, not the image) is still rendered by a request. "Changed" is read
    ///     from its <see cref="OriginalIdentity"/> (<see cref="StillSame"/>: no read unless a file time moved), not from info + length alone.
    /// </summary>
    private bool Rejected(string root, string key, ArtworkInfo info)
    {
        if (!_rejected.TryGetValue(key, out var known)) return false;
        if (StillSame(root, key, info, known) is not { } current)
        {
            _rejected.TryRemove(key, known);
            return false;
        }
        if (current != known) _rejected.Replace(key, known, current);   // the same content, its times moved: the next ask is cheap again
        return true;
    }

    /// <summary>
    ///     Remembers a rejected decode of <paramref name="key"/> (<paramref name="identity"/>: the original the
    ///     decode read); false when it was already known (the same content). Not remembered: <see cref="ArtworkRejectReason.TooManyPixels"/> —
    ///     besides an image too large it is also what a failed pixel allocation says (ArtworkCodec: TryAllocPixels, a halving that returned
    ///     nothing), which may pass; such a request renders again.
    /// </summary>
    private bool RememberRejected(string key, OriginalIdentity identity, ArtworkRejectReason reason)
    {
        if (reason == ArtworkRejectReason.TooManyPixels) return true;
        if (_rejected.TryGetValue(key, out var known) && SameContent(known, identity))
        {
            if (known != identity) _rejected.Replace(key, known, identity);
            return false;
        }
        _rejected.Set(key, identity);                      // at the cap the OLDEST key is forgotten (never all of them at once)
        return true;
    }

    /// <summary>
    ///     <see cref="RememberRejected"/> under one lock, so of two widths of one original rejected at
    ///     the same moment (a request's own width beside the worker's) exactly one is first — one Warning per original.
    /// </summary>
    private bool RememberRejectedOnce(string key, OriginalIdentity identity, ArtworkRejectReason reason)
    {
        lock (_rejectedSync) return RememberRejected(key, identity, reason);
    }

    /// <summary> Test view: whether requests answer <paramref name="key"/> "no image" without decoding it. </summary>
    internal bool KeyRejected(string key) => ReadInfo(Root(), key) is { } info && Rejected(Root(), key, info);

    /// <summary> Test view: how many rejected originals the request memo holds. </summary>
    internal int RejectedCount => _rejected.Count;

    /// <summary> Test view: how many unreadable originals the Warning memo holds. </summary>
    internal int UnreadableCount => _unreadable.Count;

    /// <summary>
    ///     Whether <paramref name="key"/> was given up on and has not changed since; a changed one (its info or
    ///     its original's content) is forgiven and starts over. Read from the failure's <see cref="OriginalIdentity"/> as the request memo
    ///     is — info + length alone would keep a repaired same-length original given up (its other widths never made) until a restart.
    /// </summary>
    private bool GivenUp(string root, string key, ArtworkInfo info)
    {
        if (!_keyFailures.TryGetValue(key, out var failure)) return false;
        if (failure.Identity is { } known && StillSame(root, key, info, known) is { } current)
        {
            if (current != known) failure.Identity = current;   // the same content, its times moved: the next check is cheap again
            return failure.GivenUp;
        }
        _keyFailures.TryRemove(new KeyValuePair<string, KeyFailure>(key, failure));
        return false;
    }

    /// <summary>
    ///     What the memos and the give-up record remember of an original — its info, and its CONTENT (a
    ///     sha256 of its bytes; null when they could not be read), with the length and the two file times read just before those bytes as a
    ///     cheap first check. Info + length alone would leave an original repaired in place at the same length "no image" and given up until
    ///     a restart. A moved write time alone is not a change — this
    ///     store moves it itself on every ingest of the same bytes (<see cref="RefreshExistingAsync"/>, the grace period) — so a moved time is
    ///     settled by the content, read once then. In memory only: the stored <see cref="ArtworkInfo"/> is unchanged.
    /// </summary>
    /// <remarks>
    ///     <c>VerifiedAt</c> is when the content was last read (the store's clock, UTC
    ///     ticks). Every memo built on it is NEGATIVE — a rejected decode, a give-up, an unreadable original — so once it is older than
    ///     <see cref="NegativeMemoRecheck"/> the next check reads the content again even when the length and both file times are unchanged:
    ///     an original rewritten in place with its length, write time and file kept (unseen by the cheap check) is seen within that bound,
    ///     and an unchanged one is re-armed by that one read. The creation time can only add a read: the no-read answer needs every field
    ///     equal, so a creation time that moves (or a platform that reports none) costs one read and never turns a changed original into
    ///     an unchanged one.
    /// </remarks>
    private sealed record OriginalIdentity(string Info, long Length, long WriteTicks, long BirthTicks, string? Hash, long VerifiedAt);

    /// <summary>
    ///     How old a negative memo's content check may be before an ask reads the original again (at most
    ///     one sha256 read of that original per bound, and only when it is asked).
    /// </summary>
    internal static readonly TimeSpan NegativeMemoRecheck = TimeSpan.FromMinutes(10);

    /// <summary> The original's length and its write and creation times (UTC ticks), from one look at the file; length −1 when it is not there. </summary>
    private static (long Length, long WriteTicks, long BirthTicks) Stat(string root, string key)
    {
        try
        {
            var file = new FileInfo(OriginalPath(root, key));
            return file.Exists ? (file.Length, file.LastWriteTimeUtc.Ticks, file.CreationTimeUtc.Ticks) : (-1, 0, 0);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return (-1, 0, 0); }
    }

    private static string InfoText(ArtworkInfo? info) => info == null ? "-" : JsonSerializer.Serialize(info, InfoJson);

    /// <summary> The sha256 of the original's bytes as they are now (one read), or null when they cannot be read. </summary>
    private static string? ContentHash(string root, string key)
    {
        try
        {
            using var stream = new FileStream(OriginalPath(root, key), FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 64 * 1024,
                                              FileOptions.SequentialScan);
            return Convert.ToHexString(SHA256.HashData(stream));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return null; }
    }

    /// <summary>
    ///     The identity of <paramref name="key"/>'s original now: from <paramref name="bytes"/> just read (with <paramref name="stat"/> taken
    ///     before that read), or with ONE read of the original. Taken when a decode is rejected, a background render fails or a read fails —
    ///     never on an ask.
    /// </summary>
    private OriginalIdentity Identity(string root, string key, ArtworkInfo? info, byte[]? bytes = null,
                                      (long Length, long WriteTicks, long BirthTicks)? stat = null)
    {
        var (length, write, birth) = stat ?? Stat(root, key);
        var hash = bytes != null ? Convert.ToHexString(SHA256.HashData(bytes)) : ContentHash(root, key);
        return new OriginalIdentity(InfoText(info), length, write, birth, hash, _time.GetUtcNow().UtcTicks);
    }

    /// <summary>
    ///     Whether <paramref name="key"/>'s original is still the one <paramref name="known"/> names: <paramref name="known"/> itself when its
    ///     info, length and file times are unchanged (no read); when only a time moved, ONE read settles it — the same content gives
    ///     <paramref name="known"/> with the new times (so the next check is cheap again), other content gives null; null when the info or the
    ///     length changed (no read).
    /// </summary>
    /// <remarks>
    ///     The no-read answer also needs the content check to be younger than <see cref="NegativeMemoRecheck"/> (on the store's
    ///     clock, either way: a clock set back re-reads too); otherwise ONE read settles it as above, and the same content re-arms it.
    /// </remarks>
    private OriginalIdentity? StillSame(string root, string key, ArtworkInfo? info, OriginalIdentity known)
    {
        if (InfoText(info) != known.Info) return null;
        var (length, write, birth) = Stat(root, key);
        if (length != known.Length) return null;
        var now = _time.GetUtcNow().UtcTicks;
        if (write == known.WriteTicks && birth == known.BirthTicks && Math.Abs(now - known.VerifiedAt) < NegativeMemoRecheck.Ticks) return known;
        Interlocked.Increment(ref _identityReads);
        return ContentHash(root, key) == known.Hash ? known with { WriteTicks = write, BirthTicks = birth, VerifiedAt = now } : null;
    }

    /// <summary> The same original content (info, length, bytes), whatever its file times. </summary>
    private static bool SameContent(OriginalIdentity a, OriginalIdentity b) => a.Info == b.Info && a.Length == b.Length && a.Hash == b.Hash;

    /// <summary>
    ///     How the background render about to begin gives way to playback between its steps (null: nothing
    ///     tracks playback) — from where the worker's yield left it: quiet playback, or the starvation floor (<see cref="PrerenderGate"/>).
    /// </summary>
    private PrerenderGate? Gate(TimeProvider time, CancellationToken stop)
        => _activity is { } activity ? new PrerenderGate(this, activity, time, _floorReleased, _yielded, stop) : null;

    /// <summary>
    ///     A background render's pauses between its steps — reading the original,
    ///     decoding, resizing, encoding. Stopping a render when a playback starts and doing it all again later would throw a finished
    ///     variant away on a start during the encode, and the floor's render, stopped by every create or held request after quiet, could
    ///     never finish under continuous starts (5 begun, 5 stopped, none done in 150 s). So it pauses and goes on where it stopped, keeping what it
    ///     made (the original's bytes, the decoded and resized images; its render slot is given back while it pauses):
    ///     <list type="bullet">
    ///         <item>a render that began on quiet playback pauses after a playback start while playback stays busy — for what is left of the
    ///               <see cref="PrerenderStarvationFloor"/> its width already waited — then goes on as the floor's;</item>
    ///         <item>the floor's render (one per 30 s of busy playback, however busy) pauses only for a local lead before its first segment
    ///               (<see cref="PlaybackActivity.LeadBusyFor"/>): never beside one, so a start converges on "pre-render off" — at most
    ///               <see cref="PrerenderLeadGapBound"/> per step, so it advances even when local leads never leave a gap. Creates, held
    ///               requests and leads on cluster nodes do not pause it: under continuous starts the backlog still advances one width per
    ///               floor;</item>
    ///         <item>a request that joins it (a player wants the width) ends its pauses at once.</item>
    ///     </list>
    ///     A step already running is not interrupted (one decode or encode, tens of milliseconds); nothing is ever done twice.
    /// </summary>
    private sealed class PrerenderGate
    {
        private readonly TaskCompletionSource _wanted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly ArtworkStore _store;
        private readonly PlaybackActivity _activity;
        private readonly TimeProvider _time;
        private TimeSpan _waited;

        /// <summary> A gate for a render beginning now. </summary>
        /// <param name="store"> The store (its counters). </param>
        /// <param name="activity"> Playback activity. </param>
        /// <param name="time"> The worker's clock. </param>
        /// <param name="floor"> Whether the starvation floor released it (playback busy all along). </param>
        /// <param name="waited"> How long its width already waited for busy playback. </param>
        /// <param name="stop"> The worker run's stop. </param>
        public PrerenderGate(ArtworkStore store, PlaybackActivity activity, TimeProvider time, bool floor, TimeSpan waited, CancellationToken stop)
        {
            _store    = store;
            _activity = activity;
            _time     = time;
            _waited   = waited;
            Floor     = floor;
            Stop      = stop;
        }

        /// <summary> The worker run's stop (the media server turned off, the host stopping, the store disposed). </summary>
        public CancellationToken Stop { get; }

        /// <summary>
        ///     Once the run is told to stop, a render no request joined stops before its next step and before
        ///     its write (it gives way, as to a playback start; a request that joins later renders the width itself).
        /// </summary>
        public void ThrowIfStopped()
        {
            if (Stop.IsCancellationRequested && !_wanted.Task.IsCompleted) throw new PrerenderYieldedException();
        }

        /// <summary> Whether it is the floor's render (it waits for local leads only). </summary>
        public bool Floor { get; private set; }

        /// <summary> How long it paused in all (not working time: the rest after it does not count it). </summary>
        public TimeSpan Paused { get; private set; }

        /// <summary> A request joined the render: it never pauses again (and a pause ends at once). </summary>
        public void Want() => _wanted.TrySetResult();

        /// <summary> Whether it must pause before its next step. </summary>
        public bool MustPause()
        {
            if (_wanted.Task.IsCompleted) return false;
            // A render that began on quiet playback: busy now means a playback started since (a create, a held request, a lead).
            if (!Floor && _activity.BusyFor > TimeSpan.Zero)
            {
                if (_waited < PrerenderStarvationFloor) return true;
                Floor = true;
            }
            return Floor && _activity.LeadBusyFor > TimeSpan.Zero;
        }

        /// <summary> The pause <see cref="MustPause"/> asked for; never throws. </summary>
        public async Task PauseAsync()
        {
            var from = _time.GetTimestamp();
            Interlocked.Increment(ref _store._prerenderPauses);
            // While playback is busy, for what is left of the floor; then as the floor's render.
            while (!Floor && !_wanted.Task.IsCompleted && !Stop.IsCancellationRequested && _activity.BusyFor is var busy && busy > TimeSpan.Zero)
            {
                var left = PrerenderStarvationFloor - _waited - _time.GetElapsedTime(from);
                if (left <= TimeSpan.Zero)
                {
                    Floor = true;
                    break;
                }
                await DelayAsync(busy < left ? busy : left).ConfigureAwait(false);
            }
            _waited += _time.GetElapsedTime(from);
            // The floor's render: never beside a local lead, at most PrerenderLeadGapBound per step.
            var gap = _time.GetTimestamp();
            while (Floor && !_wanted.Task.IsCompleted && !Stop.IsCancellationRequested && _activity.LeadBusyFor is var lead && lead > TimeSpan.Zero)
            {
                var left = PrerenderLeadGapBound - _time.GetElapsedTime(gap);
                if (left <= TimeSpan.Zero) break;
                await DelayAsync(lead < left ? lead : left).ConfigureAwait(false);
            }
            Paused += _time.GetElapsedTime(from);
        }

        private async Task DelayAsync(TimeSpan wait)
        {
            Interlocked.Increment(ref _store._prerenderYields);
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(Stop);   // A stop ends the pause
            var elapsed = Task.Delay(wait < PrerenderYieldStep ? PrerenderYieldStep : wait, _time, stop.Token);
            await Task.WhenAny(elapsed, _wanted.Task).ConfigureAwait(false);
            stop.Cancel();
        }
    }

    /// <summary>
    ///     Waits while playback is busy (<see cref="PlaybackActivity"/>), for at most
    ///     <see cref="PrerenderStarvationFloor"/> from now; returns at once when nothing tracks playback or it is quiet.
    /// </summary>
    private async Task YieldToPlaybackAsync(TimeProvider time, CancellationToken stop)
    {
        _floorReleased = false;
        _yielded = TimeSpan.Zero;
        if (_activity is not { } activity) return;
        var from = time.GetTimestamp();
        while (activity.BusyFor is var busy && busy > TimeSpan.Zero)
        {
            var left = PrerenderStarvationFloor - time.GetElapsedTime(from);
            _yielded = time.GetElapsedTime(from);
            if (left <= TimeSpan.Zero)
            {
                _floorReleased = true;                                   // The floor's render (PrerenderGate)
                return;                                                  // the floor: one render now, however busy playback is
            }
            Interlocked.Increment(ref _prerenderYields);
            var wait = busy < left ? busy : left;
            await Task.Delay(wait < PrerenderYieldStep ? PrerenderYieldStep : wait, time, stop).ConfigureAwait(false);   // ends early once the run is told to stop
        }
        _yielded = time.GetElapsedTime(from);
    }

    /// <summary> The shortest pause of a yield (a busy time about to end is re-read after it). </summary>
    internal static readonly TimeSpan PrerenderYieldStep = TimeSpan.FromMilliseconds(50);

    /// <summary> Failures of a key in the background, and when its widths may be tried again (worker clock). </summary>
    /// <summary>
    ///     A memo of at most <c>capacity</c> keys that, when full, forgets its OLDEST entry. Clearing every key at the cap would make a
    ///     store with more bad originals than that decode and warn them all again in a burst after each clear. Reads and removals are
    ///     lock-free; <see cref="Set"/> runs under the caller's lock (<c>_rejectedSync</c>). Each entry carries
    ///     the sequence number of its last <see cref="Set"/>; the order queue may hold stale records (a key removed, or set again later), which
    ///     eviction skips, and it is compacted once it holds twice the capacity.
    /// </summary>
    private sealed class BoundedMemo(int capacity)
    {
        private readonly ConcurrentDictionary<string, (OriginalIdentity Value, long Seq)> _entries = new(StringComparer.Ordinal);
        private readonly Queue<(string Key, long Seq)> _order = new();
        private long _seq;

        public int Count => _entries.Count;

        public bool IsEmpty => _entries.IsEmpty;

        public bool TryGetValue(string key, [System.Diagnostics.CodeAnalysis.MaybeNullWhen(false)] out OriginalIdentity value)
        {
            if (_entries.TryGetValue(key, out var entry))
            {
                value = entry.Value;
                return true;
            }
            value = null;
            return false;
        }

        /// <summary> Removes <paramref name="key"/> only while it still holds <paramref name="value"/>. </summary>
        public void TryRemove(string key, OriginalIdentity value)
        {
            if (_entries.TryGetValue(key, out var entry) && entry.Value == value)
                _entries.TryRemove(new KeyValuePair<string, (OriginalIdentity Value, long Seq)>(key, entry));
        }

        public void TryRemove(string key) => _entries.TryRemove(key, out _);

        /// <summary>
        ///     Replaces <paramref name="key"/>'s value while it still holds <paramref name="old"/> (the same original, its
        ///     file times moved), keeping its place in the order — a re-check is not a new entry.
        /// </summary>
        public void Replace(string key, OriginalIdentity old, OriginalIdentity value)
        {
            if (_entries.TryGetValue(key, out var entry) && entry.Value == old) _entries.TryUpdate(key, (value, entry.Seq), entry);
        }

        /// <summary> Remembers <paramref name="key"/> as the newest entry; a new key at the cap first forgets the oldest. Under the caller's lock. </summary>
        public void Set(string key, OriginalIdentity value)
        {
            var seq = ++_seq;
            if (!_entries.ContainsKey(key))
            {
                while (_entries.Count >= capacity && _order.TryDequeue(out var oldest))
                {
                    if (_entries.TryGetValue(oldest.Key, out var entry) && entry.Seq == oldest.Seq)
                        _entries.TryRemove(new KeyValuePair<string, (OriginalIdentity Value, long Seq)>(oldest.Key, entry));
                }
            }
            _entries[key] = (value, seq);
            _order.Enqueue((key, seq));
            if (_order.Count > 2 * capacity)
            {
                var live = _order.Where(o => _entries.TryGetValue(o.Key, out var entry) && entry.Seq == o.Seq).ToList();
                _order.Clear();
                foreach (var o in live) _order.Enqueue(o);
            }
        }
    }

    private sealed class KeyFailure
    {
        public int Count;
        public long RetryAt;
        public bool GivenUp;
        public OriginalIdentity? Identity;
    }

    /// <summary> A background render stopped because a playback started (it is done again later). </summary>
    private sealed class PrerenderYieldedException() : Exception("A background artwork render gave way to a playback start.");

    /// <summary>
    ///     Renders <paramref name="key"/> at <paramref name="width"/>, joining a render of it already running. A background render passes
    ///     its <paramref name="gate"/> and gives way between its steps: it pauses there and goes on (<see cref="PrerenderGate"/>). A request that joins a background render ends its pauses (a player waits for the width),
    ///     and when it stopped (the owner's switch went off) renders the width itself (a request never gives way).
    /// </summary>
    private async Task<string?> RenderAsync(string root, string key, int width, ArtworkInfo info, CancellationToken cancellationToken, PrerenderGate? gate = null)
    {
        var flight = key + "/" + width.ToString(CultureInfo.InvariantCulture);
        while (true)
        {
            var created = false;
            var lazy = _renders.GetOrAdd(flight, _ =>
            {
                created = true;
                return new Lazy<Task<string?>>(() => RenderCoreAsync(root, key, width, info, gate), LazyThreadSafetyMode.ExecutionAndPublication);
            });
            if (!created) Interlocked.Increment(ref _renderJoins);
            var task = lazy.Value;
            // A request joining a background render ends its pauses (the render registered its gate as it began).
            if (!created && gate == null && _gates.TryGetValue(flight, out var joined)) joined.Want();
            _ = task.ContinueWith(_ => _renders.TryRemove(new KeyValuePair<string, Lazy<Task<string?>>>(flight, lazy)),
                                  CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            try
            {
                // One caller giving up never cancels the shared render.
                return await task.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (PrerenderYieldedException) when (gate == null)
            {
                _renders.TryRemove(new KeyValuePair<string, Lazy<Task<string?>>>(flight, lazy));
            }
        }
    }

    private async Task<string?> RenderCoreAsync(string root, string key, int width, ArtworkInfo info, PrerenderGate? gate = null)
    {
        var flight = key + "/" + width.ToString(CultureInfo.InvariantCulture);
        if (gate != null) _gates[flight] = gate;                         // before any await: a request that joins finds it
        using var deadline = new CancellationTokenSource(RenderDeadline, _options.RenderTime ?? TimeProvider.System);
        var holding = false;
        try
        {
            await SlotAsync().ConfigureAwait(false);
            holding = true;
            if (FindVariant(root, key, width, info) is { } done) return done;
            await StepAsync("read").ConfigureAwait(false);
            byte[] bytes;
            var stat = Stat(root, key);                                  // before the read, so a later change moves it
            try
            {
                bytes = await File.ReadAllBytesAsync(OriginalPath(root, key), deadline.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                return null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                OriginalUnreadable(root, key, info, ex);                 // no image for this ask (not a 500); read again on the next
                return null;
            }
            OriginalReadable(key);

            Interlocked.Increment(ref _rendersStarted);
            byte[] encoded;
            ArtworkFormat format;
            // Only a refused DECODE says the original cannot be decoded. A resize or encode refusal
            // (a resize or an encoder that returned nothing, e.g. out of memory) may pass: it is not remembered and logs as an ordinary failure.
            var decoding = true;
            try
            {
                await StepAsync("decode").ConfigureAwait(false);
                using var decoded = ArtworkCodec.Decode(bytes, width, out _);
                decoding = false;
                await StepAsync("resize").ConfigureAwait(false);
                using var resized = ArtworkCodec.Resize(decoded, width);
                await StepAsync("encode").ConfigureAwait(false);
                (encoded, format) = ArtworkCodec.EncodeVariant(resized, info.HasAlpha);
            }
            catch (ArtworkRejectedException ex)
            {
                // Thrown on, not answered null — a request still gets null
                // (OpenVariantAsync), and the background worker counts it as the key's failure (never as a made image).
                // Remembered with the original's signature, so requests stop decoding it; the Warning once per
                // original (the worker's later tries of the same one log at Debug).
                // With the identity of the bytes this decode read (their hash, no second read).
                if (decoding && !RememberRejectedOnce(key, Identity(root, key, info, bytes, stat), ex.Reason))
                {
                    Log.Debug("Media server: artwork {Key} still cannot be decoded for a variant", key);
                    throw;
                }
                Log.Warning("Media server: artwork {Key} could not be decoded for a variant", key);
                throw;
            }
            // No pause here — the variant is made and writing it is cheap. Looking for a playback start here would throw the
            // finished variant away (its decode, resize and encode done again later).
            RenderStepHook?.Invoke(key, "encoded");
            gate?.ThrowIfStopped();                                      // Never written once its run stopped

            var path = VariantPath(root, key, width, format);
            await WriteAtomicAsync(root, path, encoded, durable: false, deadline.Token).ConfigureAwait(false);
            _index.Add(path, encoded.Length, Now);
            _rejected.TryRemove(key);                             // the original decodes after all
            TrimIfOverBudget(root);
            return path;
        }
        finally
        {
            if (holding) _variantSlots.Release();
            if (gate != null) _gates.TryRemove(new KeyValuePair<string, PrerenderGate>(flight, gate));
        }

        // A background render pauses between its steps when playback asks (PrerenderGate) — its slot given
        // back meanwhile, its deadline counting working time only — and goes on with what it made; it stops only when the owner's switch went
        // off meanwhile. A request's render never pauses.
        async Task StepAsync(string step)
        {
            if (gate != null && gate.MustPause())
            {
                deadline.CancelAfter(Timeout.InfiniteTimeSpan);
                _variantSlots.Release();
                holding = false;
                await gate.PauseAsync().ConfigureAwait(false);
                deadline.CancelAfter(RenderDeadline);
                await SlotAsync().ConfigureAwait(false);
                holding = true;
                if (!PrerenderEnabled) throw new PrerenderYieldedException();
            }
            RenderStepHook?.Invoke(key, step);
            gate?.ThrowIfStopped();                                      // Its run stopped: no next step
        }

        // A background render waiting for a render slot stops with its run (it gives way: a request that
        // joined it renders the width itself) — not after the 2 min deadline, past the feature's stop bound.
        async Task SlotAsync()
        {
            if (gate == null)
            {
                await _variantSlots.WaitAsync(deadline.Token).ConfigureAwait(false);
                return;
            }
            using var either = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token, gate.Stop);
            try
            {
                await _variantSlots.WaitAsync(either.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (gate.Stop.IsCancellationRequested && !deadline.IsCancellationRequested)
            {
                throw new PrerenderYieldedException();
            }
        }
    }

    private static string? FindVariant(string root, string key, int width, ArtworkInfo info)
    {
        var webp = VariantPath(root, key, width, ArtworkFormat.Webp);
        if (!info.HasAlpha) return File.Exists(webp) ? webp : null;
        var png = VariantPath(root, key, width, ArtworkFormat.Png);
        return File.Exists(png) ? png : File.Exists(webp) ? webp : null;
    }

    private static ArtworkVariant? Open(string path, string contentType, int width, string etag)
    {
        try
        {
            var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 64 * 1024,
                                        FileOptions.Asynchronous | FileOptions.SequentialScan);
            return new ArtworkVariant(stream, contentType, stream.Length, width, etag);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    /// <summary> The original served as is (narrower than the smallest width); null when it is gone or cannot be read. </summary>
    private ArtworkVariant? OpenOriginal(string root, string key, ArtworkInfo info)
    {
        ArtworkVariant? opened;
        try
        {
            opened = Open(OriginalPath(root, key), ArtworkFormats.ContentType(info.Format), info.Width, $"\"{key}-o\"");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            OriginalUnreadable(root, key, info, ex);
            return null;
        }
        if (opened != null) OriginalReadable(key);
        return opened;
    }

    /// <summary>
    ///     An original that is there but cannot be read — no permission, a file another
    ///     process holds locked, a NAS read error — is "no image" for this ask, like a missing one; before, the error left the request (500
    ///     "unhandled error"). Unlike a rejected decode it is NOT remembered as no image: an I/O error can pass, so the next ask reads it again
    ///     and is served once it can be read. The Warning naming the key is logged once per original (its <see cref="OriginalIdentity"/>), as the
    ///     "could not be decoded" one; later failures of the same original log at Debug; a read that succeeds forgets it.
    /// </summary>
    private void OriginalUnreadable(string root, string key, ArtworkInfo? info, Exception ex)
    {
        // Per original as the request memo is (its OriginalIdentity; the hash of bytes that cannot be read
        // is null, so a moved time alone with the original still unreadable is the same original).
        bool first;
        lock (_rejectedSync)
        {
            var current = _unreadable.TryGetValue(key, out var known) ? StillSame(root, key, info, known) : null;
            first = current == null;
            if (first) _unreadable.Set(key, Identity(root, key, info));   // at the cap the OLDEST key is forgotten
            else if (current != known) _unreadable.Replace(key, known!, current!);   // Re-checked at the bound, re-armed
        }
        if (first) Log.Warning("Media server: the original of artwork {Key} could not be read ({Error}); it is answered as no image until it can be", key, ex.GetType().Name);
        else Log.Debug("Media server: the original of artwork {Key} still cannot be read ({Error})", key, ex.GetType().Name);
    }

    /// <summary> The original was read — a later failure to read it warns again. </summary>
    private void OriginalReadable(string key)
    {
        if (!_unreadable.IsEmpty) _unreadable.TryRemove(key);
    }

    private static string ContentTypeOf(string path)
        => path.EndsWith(".png", StringComparison.Ordinal) ? "image/png" : "image/webp";

    /// <summary>
    ///     Info file missing or damaged but the original present (an interrupted ingest): re-analyze it. For a
    ///     <paramref name="request"/>, an original that cannot be read is no image (null), as a missing one; an ingest's refresh still sees the error.
    /// </summary>
    private async Task<ArtworkInfo?> RebuildInfoAsync(string root, string key, CancellationToken cancellationToken, bool request = false)
    {
        var original = OriginalPath(root, key);
        if (!File.Exists(original)) return null;
        byte[] bytes;
        try
        {
            bytes = await File.ReadAllBytesAsync(original, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
        catch (Exception ex) when (request && (ex is IOException or UnauthorizedAccessException))
        {
            OriginalUnreadable(root, key, null, ex);                     // as a missing original (not a 500); read again on the next ask
            return null;
        }
        if (bytes.Length > ArtworkLimits.MaxBytes || !string.Equals(ArtworkKeys.Compute(bytes), key, StringComparison.Ordinal)) return null;

        ArtworkInfo info;
        await _ingestSlots.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            info = Analyze(key, bytes);
        }
        catch (ArtworkRejectedException)
        {
            return null;
        }
        finally
        {
            _ingestSlots.Release();
        }
        await WriteAtomicAsync(root, InfoPath(root, key), JsonSerializer.SerializeToUtf8Bytes(info, InfoJson), durable: true, cancellationToken)
            .ConfigureAwait(false);
        _infos[key] = info;
        return info;
    }

    private ArtworkInfo? ReadInfo(string root, string key)
    {
        if (_infos.TryGetValue(key, out var cached)) return cached;
        var path = InfoPath(root, key);
        try
        {
            if (!File.Exists(path) || !File.Exists(OriginalPath(root, key))) return null;
            var info = JsonSerializer.Deserialize<ArtworkInfo>(File.ReadAllBytes(path), InfoJson);
            if (info == null || !string.Equals(info.Key, key, StringComparison.Ordinal) || info.Width <= 0 || info.Height <= 0) return null;
            if (_infos.Count > 50_000) _infos.Clear();
            _infos[key] = info;
            return info;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    /******************************************************************
     *  Housekeeping
     ******************************************************************/

    /// <inheritdoc/>
    public Task<ArtworkTrimResult> TrimVariantsAsync(CancellationToken cancellationToken)
        => Task.Run(() =>
        {
            var root = Root();
            if (Interlocked.Exchange(ref _trimming, 1) == 1) return new ArtworkTrimResult(0, 0, _index.Bytes);
            try
            {
                if (!_index.Loaded) _index.Load(Path.Combine(root, VariantsFolder), cancellationToken);
                var (deleted, freed) = DeleteVictims(_index.TakeVictims(Budget()));
                return new ArtworkTrimResult(deleted, freed, _index.Bytes);
            }
            finally
            {
                Volatile.Write(ref _trimming, 0);
            }
        }, cancellationToken);

    private void TrimIfOverBudget(string root)
    {
        var budget = Budget();
        if (_index.Bytes <= budget || Interlocked.Exchange(ref _trimming, 1) == 1) return;
        try
        {
            if (!_index.Loaded) _index.Load(Path.Combine(root, VariantsFolder), CancellationToken.None);
            DeleteVictims(_index.TakeVictims(budget));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warning(ex, "Media server: could not trim the artwork variant cache");
        }
        finally
        {
            Volatile.Write(ref _trimming, 0);
        }
    }

    private static (int Deleted, long Freed) DeleteVictims(List<(string Path, long Size)> victims)
    {
        int deleted = 0;
        long freed = 0;
        foreach (var (path, size) in victims)
        {
            try
            {
                File.Delete(path);
                deleted++;
                freed += size;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Still in use on a platform without delete-sharing: it is re-indexed by the next walk.
            }
        }
        return (deleted, freed);
    }

    /// <inheritdoc/>
    public async Task<ArtworkCollectResult> CollectGarbageAsync(IReadOnlySet<string> referencedKeys, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(referencedKeys);
        var root = Root();
        var cutoff = Now - _options.OriginalGrace;
        int deleted = 0, kept = 0;
        long freed = 0;

        // 1. Originals: unreferenced and past their grace (re-checked under the key's lock an ingest takes to refresh it).
        foreach (var file in Walk(Path.Combine(root, OriginalsFolder)))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var name = file.Name;
            if (ArtworkKeys.IsValid(name))
            {
                if (!string.Equals(file.FullName, OriginalPath(root, name), StringComparison.Ordinal)) continue;   // not where the store puts it
                if (referencedKeys.Contains(name) || file.LastWriteTimeUtc > cutoff)
                {
                    kept++;
                    continue;
                }
                switch (await DeleteIfOlderAsync(root, file, name, cutoff, cancellationToken).ConfigureAwait(false))
                {
                    case { Deleted: true } gone:
                        freed += gone.Freed;
                        deleted++;
                        break;
                    case { Young: true }:
                        kept++;
                        break;
                }
            }
            else if (name.EndsWith(".json", StringComparison.Ordinal) && ArtworkKeys.IsValid(name[..^5])
                     && file.LastWriteTimeUtc <= cutoff && !File.Exists(OriginalPath(root, name[..^5])))
            {
                TryDelete(file.FullName);   // info of an original that is gone
            }
        }

        // 2. Variant folders whose original is gone (rendered while it was being deleted).
        foreach (var directory in WalkKeyDirectories(Path.Combine(root, VariantsFolder)))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (File.Exists(OriginalPath(root, directory.Name)) || directory.LastWriteTimeUtc > cutoff) continue;
            freed += DeleteVariants(root, directory.Name);
        }

        // 3. Memos (mosaics, provider sources) pointing at a deleted original; temporary files of interrupted writes.
        foreach (var memo in Walk(Path.Combine(root, DerivedFolder)))
        {
            if (!ArtworkKeys.IsValid(memo.Name) || memo.LastWriteTimeUtc > cutoff) continue;
            if (ReadMemo(memo.FullName) is not { } target || !File.Exists(OriginalPath(root, target))) TryDelete(memo.FullName);
        }
        foreach (var temp in Walk(Path.Combine(root, TempFolder)))
            if (temp.Name.EndsWith(".tmp", StringComparison.Ordinal) && temp.LastWriteTimeUtc < DateTime.UtcNow - TempFileAge)
                TryDelete(temp.FullName);

        return new ArtworkCollectResult(deleted, kept, freed);
    }

    /// <inheritdoc/>
    public async Task<bool> DeleteOriginalAsync(string key, TimeSpan minimumAge, CancellationToken cancellationToken)
    {
        if (!ArtworkKeys.IsValid(key)) return false;
        var root = Root();
        var file = new FileInfo(OriginalPath(root, key));
        if (!file.Exists) return false;
        return (await DeleteIfOlderAsync(root, file, key, Now - minimumAge, cancellationToken).ConfigureAwait(false)).Deleted;
    }

    /// <summary>
    ///     Deletes the original <paramref name="file"/> of <paramref name="key"/> with its info and variants when it was last written
    ///     at or before <paramref name="cutoff"/>, re-checked under the key's lock (an ingest refreshes the time under it).
    /// </summary>
    private async Task<(bool Deleted, bool Young, long Freed)> DeleteIfOlderAsync(string root, FileInfo file, string key, DateTime cutoff, CancellationToken cancellationToken)
    {
        var stripe = Stripe(key);
        await stripe.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            file.Refresh();
            if (!file.Exists) return (false, false, 0);
            if (file.LastWriteTimeUtc > cutoff) return (false, true, 0);
            var size = file.Length;
            file.Delete();
            _infos.TryRemove(key, out _);
            _keyFailures.TryRemove(key, out _);                           // Nothing is kept of a deleted key
            TryDelete(InfoPath(root, key));
            return (true, false, size + DeleteVariants(root, key));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warning(ex, "Media server: could not delete unreferenced artwork {Key}", key);
            return (false, false, 0);
        }
        finally
        {
            stripe.Release();
        }
    }

    private long DeleteVariants(string root, string key)
    {
        var directory = VariantDirectory(root, key);
        _index.RemoveDirectory(directory);
        if (!Directory.Exists(directory)) return 0;
        long size = 0;
        foreach (var file in new DirectoryInfo(directory).EnumerateFiles())
        {
            try
            {
                var length = file.Length;
                file.Delete();
                size += length;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* next collection */ }
        }
        try { Directory.Delete(directory); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* not empty yet */ }
        return size;
    }

    private static IEnumerable<FileInfo> Walk(string directory)
        => Directory.Exists(directory)
            ? new DirectoryInfo(directory).EnumerateFiles("*", new EnumerationOptions
              {
                  RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint,
              })
            : [];

    /// <summary> <c>variants/ab/cd/&lt;key&gt;</c> directories (named by a valid key). </summary>
    private static IEnumerable<DirectoryInfo> WalkKeyDirectories(string variantsRoot)
        => Directory.Exists(variantsRoot)
            ? new DirectoryInfo(variantsRoot).EnumerateDirectories("*", new EnumerationOptions
              {
                  RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint, MaxRecursionDepth = 2,
              }).Where(d => ArtworkKeys.IsValid(d.Name))
            : [];

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* next collection */ }
    }

    /******************************************************************
     *  Paths and helpers
     ******************************************************************/

    private string Root()
    {
        var root = _options.RootOverride ?? Path.Combine(_paths!.ResolveMetadataPath(_settings!.Current), "artwork");
        if (!string.Equals(root, Volatile.Read(ref _root), StringComparison.Ordinal))
        {
            lock (_rootSync)
            {
                if (!string.Equals(root, _root, StringComparison.Ordinal))
                {
                    _infos.Clear();
                    _index.Reset();
                    Volatile.Write(ref _root, root);
                }
            }
        }
        return root;
    }

    private long Budget()
        => _options.VariantBudgetOverride ?? (long)Math.Max(64, _settings!.Current.ArtworkCacheMaxMb) * 1024 * 1024;

    private DateTime Now => _time.GetUtcNow().UtcDateTime;

    private SemaphoreSlim Stripe(string key) => _stripes[Convert.ToInt32(key[..2], 16) % _stripes.Length];

    /// <summary> Stamps an original with the store clock's time: its grace period starts now. </summary>
    private void SetWritten(string path)
    {
        try { File.SetLastWriteTimeUtc(path, Now); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* grace is best effort */ }
    }

    internal static string OriginalPath(string root, string key) => Path.Combine(root, OriginalsFolder, key[..2], key[2..4], key);

    internal static string InfoPath(string root, string key) => OriginalPath(root, key) + ".json";

    internal static string VariantDirectory(string root, string key) => Path.Combine(root, VariantsFolder, key[..2], key[2..4], key);

    internal static string VariantPath(string root, string key, int width, ArtworkFormat format)
        => Path.Combine(VariantDirectory(root, key), width.ToString(CultureInfo.InvariantCulture) + "." + ArtworkFormats.Extension(format));

    private static string MemoPath(string root, string hash) => Path.Combine(root, DerivedFolder, hash[..2], hash);

    /// <summary>
    ///     <see langword="true"/> for <c>&lt;width&gt;.webp</c> / <c>.png</c> with a width a variant may have
    ///     (<see cref="ArtworkKeys.IsVariantWidth"/>: an enumerated width or an original's own width), written canonically.
    /// </summary>
    internal static bool IsVariantFileName(string name)
    {
        var dot = name.IndexOf('.');
        if (dot <= 0) return false;
        var extension = name[(dot + 1)..];
        return extension is "webp" or "png"
               && int.TryParse(name.AsSpan(0, dot), NumberStyles.None, CultureInfo.InvariantCulture, out var width)
               && ArtworkKeys.IsVariantWidth(width)
               && name[..dot] == width.ToString(CultureInfo.InvariantCulture);
    }

    private static string? ReadMemo(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            var text = File.ReadAllText(path).Trim();
            return ArtworkKeys.IsValid(text) ? text : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary> Writes through a temporary file in <c>artwork/tmp</c> and renames it into place (atomic on one volume). </summary>
    private static async Task WriteAtomicAsync(string root, string destination, byte[] bytes, bool durable, CancellationToken cancellationToken)
    {
        var temp = Path.Combine(root, TempFolder);
        Directory.CreateDirectory(temp);
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        var tempFile = Path.Combine(temp, Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            await using (var stream = new FileStream(tempFile, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024, FileOptions.Asynchronous))
            {
                await stream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
                if (durable) stream.Flush(flushToDisk: true);
            }
            File.Move(tempFile, destination, overwrite: true);
        }
        finally
        {
            if (File.Exists(tempFile)) TryDelete(tempFile);
        }
    }
}
