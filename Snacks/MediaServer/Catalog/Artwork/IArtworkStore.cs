using Snacks.MediaServer.Catalog.Providers;

namespace Snacks.MediaServer.Catalog.Artwork;

/// <summary>
///     The content-addressed artwork store under <c>metadataPath/artwork</c>. Originals are validated
///     (<see cref="ArtworkCodec"/>), keyed by the full SHA-256 of their bytes and kept while the catalog references
///     them; resized variants for the enumerated widths (<see cref="ArtworkKeys.Widths"/>, plus the original's own width
///     when it is narrower than a request) are rendered lazily on first request, cached in a size-bounded LRU
///     (<c>ArtworkCacheMaxMb</c>) and never upscaled.
///     <list type="bullet">
///         <item><b>Ingest</b> (catalog workers): <see cref="IngestFromProviderAsync"/> for provider refs (TMDB and demo
///         fixtures), <see cref="IngestFromUrlAsync"/> for an <c>https://image.tmdb.org</c> URL,
///         <see cref="IngestFromFileAsync"/> / <see cref="IngestFromBytesAsync"/> for local covers. Every ingest returns
///         the key, the display size and the ambient colors (<c>ColorsJson</c>). Ingesting bytes the store already
///         holds decodes nothing and refreshes the original's grace period.</item>
///         <item><b>Read path</b> (admin thumbnails, the player route): <see cref="OpenVariantAsync"/> — files only,
///         never the database; responses for one key and width never change (serve them as immutable).</item>
///         <item><b>Housekeeping</b> (<see cref="ArtworkMaintenanceWorker"/>): <see cref="TrimVariantsAsync"/> and
///         <see cref="CollectGarbageAsync"/>.</item>
///     </list>
///     <para><b>Never call the ingest methods while holding <c>LibraryMutationGate</c> or a <c>CatalogWriteSession</c>:</b>
///     they download, read files and decode. Ingest first, then write the returned keys in a short session — within
///     <see cref="ArtworkStoreOptions.OriginalGrace"/>, or the garbage collector may remove the unreferenced original.</para>
/// </summary>
public interface IArtworkStore
{
    /// <summary> Validates and stores <paramref name="bytes"/> (JPEG, PNG or WebP, ≤ 20 MB, ≤ 40 MP). </summary>
    /// <param name="bytes"> The image. </param>
    /// <param name="cancellationToken"> Cancels the work. </param>
    /// <exception cref="ArtworkRejectedException"> The image failed validation. </exception>
    Task<ArtworkIngestResult> IngestFromBytesAsync(byte[] bytes, CancellationToken cancellationToken);

    /// <summary> Reads a local image file (folder cover, demo fixture) and ingests it; at most 20 MB is read. </summary>
    /// <param name="path"> Absolute path. </param>
    /// <param name="cancellationToken"> Cancels the work. </param>
    /// <exception cref="ArtworkRejectedException"> The path is not absolute, or the image failed validation. </exception>
    /// <exception cref="IOException"> The file cannot be read. </exception>
    Task<ArtworkIngestResult> IngestFromFileAsync(string path, CancellationToken cancellationToken);

    /// <summary>
    ///     Downloads and ingests a TMDB image: only <c>https://image.tmdb.org/t/p/{size}/{file}.(jpg|jpeg|png|webp)</c>
    ///     (any other scheme, host, port, user info, query or path is refused before a request is made), through the
    ///     shared <c>tmdb-images</c> limiter bucket, no redirects, with a streaming 20 MB cut-off and a 90 s deadline.
    ///     <see langword="null"/> when TMDB answers 404.
    /// </summary>
    /// <param name="url"> The image URL. </param>
    /// <param name="cancellationToken"> Cancels the download. </param>
    /// <exception cref="ArtworkRejectedException"> Refused URL, or the image failed validation. </exception>
    /// <exception cref="MetadataProviderException"> The download failed (<c>Transient</c> or <c>Permanent</c>). </exception>
    Task<ArtworkIngestResult?> IngestFromUrlAsync(Uri url, CancellationToken cancellationToken);

    /// <summary>
    ///     Fetches a provider image ref with the provider that produced it (<see cref="IMediaMetadataProvider.FetchImageAsync"/>:
    ///     TMDB or demo fixtures) and ingests the bytes. <see langword="null"/> when the provider says the image is gone.
    /// </summary>
    /// <param name="provider"> The provider that returned <paramref name="image"/>. </param>
    /// <param name="image"> The ref. </param>
    /// <param name="cancellationToken"> Cancels the work. </param>
    /// <exception cref="ArtworkRejectedException"> The image failed validation. </exception>
    /// <exception cref="MetadataProviderException"> The provider failed. </exception>
    Task<ArtworkIngestResult?> IngestFromProviderAsync(IMediaMetadataProvider provider, MetadataImageRef image, CancellationToken cancellationToken);

    /// <summary>
    ///     An artist image from album covers, most recent first: four or more covers → a 2×2 mosaic of the first four
    ///     (1000×1000 JPEG, stored as a normal content-keyed original and memoized per cover set, so an unchanged set is
    ///     never re-rendered); one to three → the first cover itself; none (or none stored) → <see langword="null"/>.
    /// </summary>
    /// <param name="coverKeys"> Album cover keys, most recent first (invalid or unknown keys are skipped). </param>
    /// <param name="cancellationToken"> Cancels the work. </param>
    Task<ArtworkIngestResult?> ComposeArtistImageAsync(IReadOnlyList<string> coverKeys, CancellationToken cancellationToken);

    /// <summary> What the store knows about an original; <see langword="null"/> for an invalid or unknown key. </summary>
    /// <param name="key"> Content key. </param>
    ArtworkInfo? GetInfo(string key);

    /// <summary>
    ///     Restarts the grace period of a stored original about to be referenced again (under the same per-key lock the
    ///     garbage collector re-checks an original's age under, so the two never race) and returns its info;
    ///     <see langword="null"/> when the key is invalid or the original is gone (ingest it again).
    /// </summary>
    /// <param name="key"> Content key. </param>
    /// <param name="cancellationToken"> Cancels the wait for the key's lock. </param>
    Task<ArtworkInfo?> TouchAsync(string key, CancellationToken cancellationToken);

    /// <summary>
    ///     The original a named source (a provider image, see <see cref="RememberSourceAsync"/>) produced earlier, with its
    ///     grace period restarted like <see cref="TouchAsync"/>; <see langword="null"/> when the source is unknown or its
    ///     original is gone. Records live on disk beside the originals (one small file per source) and are collected with
    ///     the original they point at. Never throws for an unreadable record.
    /// </summary>
    /// <param name="sourceId"> The source's name (provider, kind and path; a local file also with its size and time). </param>
    /// <param name="cancellationToken"> Cancels the work. </param>
    Task<ArtworkIngestResult?> FindSourceAsync(string sourceId, CancellationToken cancellationToken);

    /// <summary> Records that <paramref name="sourceId"/> produced original <paramref name="key"/> (best effort: a failed write is only logged). </summary>
    /// <param name="sourceId"> The source's name. </param>
    /// <param name="key"> The content key it produced. </param>
    /// <param name="cancellationToken"> Cancels the write. </param>
    Task RememberSourceAsync(string sourceId, string key, CancellationToken cancellationToken);

    /// <summary>
    ///     Opens the variant for <paramref name="width"/> (one of <see cref="ArtworkKeys.Widths"/>, or
    ///     <see langword="null"/> for the largest), rendering it on first request. The width served is
    ///     <see cref="ArtworkKeys.EffectiveWidth"/>: never above the original, and the original's own width when it is
    ///     narrower than the request (never a smaller enumerated width). Concurrent requests for one variant share
    ///     one render. Reads files only. <see langword="null"/> for an invalid or unknown key.
    /// </summary>
    /// <param name="key"> Content key (validated: 64 lower-case hex characters). </param>
    /// <param name="width"> Requested width, or <see langword="null"/>. </param>
    /// <param name="cancellationToken"> Stops waiting (a shared render continues for the other requests). </param>
    /// <exception cref="ArgumentOutOfRangeException"> <paramref name="width"/> is not an enumerated width. </exception>
    Task<ArtworkVariant?> OpenVariantAsync(string key, int? width, CancellationToken cancellationToken);

    /// <summary>
    ///     Evicts least-recently-used variants until the variant cache is within <c>ArtworkCacheMaxMb</c> (down to 90 %).
    ///     Originals are a separate tree and are never touched.
    /// </summary>
    /// <param name="cancellationToken"> Cancels the walk. </param>
    Task<ArtworkTrimResult> TrimVariantsAsync(CancellationToken cancellationToken);

    /// <summary>
    ///     Deletes originals (with their variants) that are not in <paramref name="referencedKeys"/> and were neither
    ///     ingested nor re-ingested within <see cref="ArtworkStoreOptions.OriginalGrace"/>, plus the store's own stale
    ///     temporary, memo and orphaned info files. Files the store did not name are never deleted.
    /// </summary>
    /// <param name="referencedKeys"> Every key the catalog references (<see cref="ArtworkReferences.LoadAsync"/>). </param>
    /// <param name="cancellationToken"> Cancels the walk. </param>
    Task<ArtworkCollectResult> CollectGarbageAsync(IReadOnlySet<string> referencedKeys, CancellationToken cancellationToken);

    /// <summary>
    ///     Deletes one original (with its info and variants) now, under the same per-key lock ingests and the
    ///     collector take — unless it was ingested or re-ingested within <paramref name="minimumAge"/> (someone may be about to
    ///     reference it). The caller has checked that nothing references it. <see langword="false"/> when the key is invalid, the
    ///     original is gone, too young, or could not be deleted.
    /// </summary>
    /// <param name="key"> Content key. </param>
    /// <param name="minimumAge"> How long ago it must have been written. </param>
    /// <param name="cancellationToken"> Cancels the wait for the key's lock. </param>
    Task<bool> DeleteOriginalAsync(string key, TimeSpan minimumAge, CancellationToken cancellationToken);
}

/// <summary> Outcome of <see cref="IArtworkStore.TrimVariantsAsync"/>. </summary>
/// <param name="Deleted"> Variants evicted. </param>
/// <param name="FreedBytes"> Bytes freed. </param>
/// <param name="CachedBytes"> Variant bytes left. </param>
public sealed record ArtworkTrimResult(int Deleted, long FreedBytes, long CachedBytes);

/// <summary> Outcome of <see cref="IArtworkStore.CollectGarbageAsync"/>. </summary>
/// <param name="OriginalsDeleted"> Unreferenced originals removed. </param>
/// <param name="OriginalsKept"> Originals kept (referenced or still in their grace period). </param>
/// <param name="FreedBytes"> Bytes freed (originals and their variants). </param>
public sealed record ArtworkCollectResult(int OriginalsDeleted, int OriginalsKept, long FreedBytes);

/// <summary> Tunables of the artwork store (singleton; tests shorten them). </summary>
public sealed class ArtworkStoreOptions
{
    /// <summary>
    ///     How long an unreferenced original survives after its last ingest (24 h). Covers the time between an ingest
    ///     and the catalog write that references its key.
    /// </summary>
    public TimeSpan OriginalGrace { get; set; } = TimeSpan.FromHours(24);

    /// <summary> Variant renders running at once (2; a 40 MP PNG decodes to 160 MB). </summary>
    public int VariantConcurrency { get; set; } = 2;

    /// <summary> Ingest decodes running at once (1; ingest decodes at thumbnail scale where the format allows). </summary>
    public int IngestConcurrency { get; set; } = 1;

    /// <summary> Overall deadline of one URL download (90 s). </summary>
    public TimeSpan DownloadTimeout { get; set; } = TimeSpan.FromSeconds(90);

    /// <summary>
    ///     The widths rendered in the background as soon as an artwork is ingested, and the other
    ///     ones of this set once any of its widths is first asked for — so a cold Home's cards find their variants made instead of each
    ///     waiting for a render (30–280 ms apiece, up to 510 ms under load, two at a time). Empty (the default of this class) renders on
    ///     demand only; the module's registration sets <see cref="HomeWidths"/>.
    /// </summary>
    public IReadOnlyList<int> PrerenderWidths { get; set; } = [];

    /// <summary> The widths a player's Home asks for (its cards and backdrops at 1× and 2×: 342, 500, 780, 1920). </summary>
    public static readonly IReadOnlyList<int> HomeWidths = [342, 500, 780, 1920];

    /// <summary>
    ///     The share of the variant budget past which nothing more is pre-rendered (renders asked for still are): a large
    ///     library's background renders never push the variants that are being used out of the cache.
    /// </summary>
    public double PrerenderBudgetShare { get; set; } = 0.8;

    /// <summary>
    ///     After each background render the worker rests this many times as long as the render took (at least
    ///     <see cref="PrerenderRestFloor"/>) before the next one — so a scan's burst of new artwork takes at most about a third of one core
    ///     (2), never a whole core beside a starting playback. 0 renders back to back.
    /// </summary>
    public double PrerenderPacing { get; set; } = 2;

    /// <summary> The shortest rest between two background renders (50 ms). </summary>
    public static readonly TimeSpan PrerenderRestFloor = TimeSpan.FromMilliseconds(50);

    /// <summary> Test hook: the clock the background worker times its renders and rests on (default: the system's). </summary>
    internal TimeProvider? PrerenderTime { get; set; }

    /// <summary>
    ///     Test hook: the clock of a render's 2 min deadline
    ///     (default: the system's) — so a test can show that a paused render's deadline does not run while it pauses.
    /// </summary>
    internal TimeProvider? RenderTime { get; set; }

    /// <summary> Test hook: fixed store root instead of <c>metadataPath/artwork</c>. </summary>
    internal string? RootOverride { get; set; }

    /// <summary> Test hook: variant budget in bytes instead of <c>ArtworkCacheMaxMb</c>. </summary>
    internal long? VariantBudgetOverride { get; set; }
}
