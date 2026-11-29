using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Snacks.MediaServer.Data;
using Snacks.MediaServer.Playback.Encoders;
using Snacks.MediaServer.Playback.Ffmpeg;
using Snacks.MediaServer.Playback.Sessions;

namespace Snacks.MediaServer.Playback.Extras;

/// <summary> One trickplay set: the file facts, its layout on one timeline and its content key. </summary>
/// <param name="Source"> The file's facts. </param>
/// <param name="Layout"> Geometry and ticks. </param>
/// <param name="ContentKey"> The set's content key. </param>
public sealed record TrickplayTicket(TrickplaySource Source, TrickplayLayout Layout, string ContentKey)
{
    /// <summary> The job request of this set at <paramref name="priority"/>. </summary>
    /// <param name="priority"> Scheduling priority. </param>
    public MediaJobRequest Request(MediaJobPriority priority) => new()
    {
        Kind = MediaAssetKind.Trickplay, ContentKey = ContentKey, LibraryFileId = Source.FileId, FileSize = Source.Size, FileMtime = Source.Mtime,
        TimelineShift = Layout.Shift, GeneratorVersion = TrickplayLayout.GeneratorVersion, ParamsJson = Layout.ToJson(), Units = Layout.Sheets,
        Priority = priority,
    };
}

/// <summary> What the manifest route answers. </summary>
public enum TrickplayManifestState
{
    /// <summary> 200 with the manifest. </summary>
    Ready,

    /// <summary> 503 capacity + Retry-After: still being made. </summary>
    Pending,

    /// <summary> 404: it cannot be made for this file (or failed for good). </summary>
    Gone,
}

/// <summary> The manifest route's answer. </summary>
/// <param name="State"> Ready, pending or gone. </param>
/// <param name="Manifest"> The manifest (ready). </param>
/// <param name="RetryAfterSeconds"> Suggested wait (pending). </param>
public sealed record TrickplayManifestResult(TrickplayManifestState State, TrickplayManifest? Manifest = null, int RetryAfterSeconds = 0);

/// <summary>
///     Trickplay for the session layer, <c>/home</c> and <c>/items/{id}</c>: which set a playback
///     shows (its file version on its timeline), the session manifest (in memory: the hot path never reads the database for a
///     set the session asked for), the triggers — session create (<see cref="MediaJobPriority.Playing"/>), detail open
///     (<see cref="MediaJobPriority.Interactive"/>, throttled per profile and once per version an hour), <c>/home</c> Continue
///     cards (<see cref="MediaJobPriority.HomeCandidate"/>, at most 12 per page) and idle backfill for libraries with
///     <c>TrickplayEnabled</c> — and the session-free Continue reference.
/// </summary>
public sealed class TrickplayService : IMediaJobBackfill
{
    /// <summary> Longest the manifest route waits for a set being made before it answers 503 + Retry-After. </summary>
    public static readonly TimeSpan ManifestWait = TimeSpan.FromSeconds(10);

    /// <summary> Detail opens of one profile that may queue a set within <see cref="DetailWindow"/>. </summary>
    public const int DetailBudget = 30;

    /// <summary> The window of <see cref="DetailBudget"/>; also how long one version is not asked for again by detail opens. </summary>
    public static readonly TimeSpan DetailWindow = TimeSpan.FromMinutes(10);

    /// <summary> Continue cards of one <c>/home</c> response whose missing set may be queued. </summary>
    public const int HomeBudget = 12;

    /// <summary>
    ///     Share of <c>TrickplayCacheMaxGb</c> above which idle backfill asks for no more sets (eviction goes down to
    ///     90 %, so backfill never refills what eviction just removed), as previews do.
    /// </summary>
    public const double BackfillCapShare = PreviewService.BackfillCapShare;

    private readonly MediaJobService _jobs;
    private readonly IDbContextFactory<MediaServerDbContext> _contexts;
    private readonly PlaybackEncoderRegistry? _encoders;
    private readonly ILogger<TrickplayService>? _logger;
    private readonly ConcurrentDictionary<(int FileId, long Size, long Mtime, long Shift), TrickplayTicket?> _tickets = new();
    private readonly ConcurrentDictionary<string, TrickplayManifest> _manifests = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<int, (DateTime Start, int Count)> _detailBudget = new();
    private readonly ConcurrentDictionary<int, DateTime> _recentFiles = new();
    private readonly ConcurrentDictionary<int, byte> _ineligible = new();
    private readonly Func<DateTime> _clock;

    /// <summary> Creates the service (DI). </summary>
    /// <param name="jobs"> The background media-job service. </param>
    /// <param name="contexts"> mediaserver.db. </param>
    /// <param name="logger"> Logger. </param>
    /// <param name="encoders"> Tone-mapper validation (whether an HDR source can have a set); optional. </param>
    public TrickplayService(MediaJobService jobs, IDbContextFactory<MediaServerDbContext> contexts, ILogger<TrickplayService>? logger = null,
                            PlaybackEncoderRegistry? encoders = null)
        : this(jobs, contexts, logger, encoders, null) { }

    internal TrickplayService(MediaJobService jobs, IDbContextFactory<MediaServerDbContext> contexts, ILogger<TrickplayService>? logger,
                              PlaybackEncoderRegistry? encoders, Func<DateTime>? clock)
    {
        ArgumentNullException.ThrowIfNull(jobs);
        ArgumentNullException.ThrowIfNull(contexts);
        _jobs     = jobs;
        _contexts = contexts;
        _logger   = logger;
        _encoders = encoders;
        _clock    = clock ?? (() => DateTime.UtcNow);
    }

    /// <inheritdoc/>
    public MediaAssetKind Kind => MediaAssetKind.Trickplay;

    /// <summary> The background media-job service (its <see cref="MediaJobService.Revision"/> moves ETags). </summary>
    public MediaJobService Jobs => _jobs;

    /******************************************************************
     *  Which set
     ******************************************************************/

    /// <summary>
    ///     The set <paramref name="file"/> shows on the timeline whose time 0 is source PTS <paramref name="shift"/>, or null when
    ///     it can have none (no video or duration; Dolby Vision profile 5; HDR when this host's validation found no CPU tone
    ///     mapper).
    /// </summary>
    /// <param name="file"> The version. </param>
    /// <param name="shift"> The timeline shift (a session's <c>TimelineShift</c>; <see cref="TrickplaySource.HlsShift"/> elsewhere). </param>
    public TrickplayTicket? Ticket(LibraryFile file, double shift)
    {
        ArgumentNullException.ThrowIfNull(file);
        var key = (file.Id, file.Size, file.Mtime, (long)Math.Round(shift * 1e6));
        if (_tickets.TryGetValue(key, out var known)) return known;
        var source = TrickplaySource.Of(file);
        TrickplayTicket? ticket = null;
        if (source.DolbyVisionProfile != 5 && TrickplayLayout.For(source, shift) is { } layout && (!layout.ToneMap || ToneMapPossible(source)))
            ticket = new TrickplayTicket(source, layout, layout.ContentKey(source));
        if (_tickets.Count > 20_000) _tickets.Clear();
        _tickets[key] = ticket;
        return ticket;
    }

    /// <summary>
    ///     Whether an HDR source can be tone-mapped on the CPU here: once the host's tone mappers were validated (an HDR session
    ///     always waits for that), only when zscale passed; before, the job decides (and reports the set unavailable).
    /// </summary>
    private bool ToneMapPossible(TrickplaySource source)
    {
        var results = _encoders?.ToneMapperResults;
        if (results is not { Count: > 0 }) return true;
        var hlg = source.Hdr == HdrFormat.Hlg || string.Equals(source.ColorTransfer, "arib-std-b67", StringComparison.OrdinalIgnoreCase);
        var zscale = results.Where(r => r.Mapper == ToneMappers.Name(ToneMapper.Zscale) && r.Passed).ToList();
        // Each mapper is validated on a PQ pattern (consumer "software") and an HLG one ("software+hlg").
        return zscale.Any(r => !r.Consumer.EndsWith("+hlg", StringComparison.Ordinal))
               && (!hlg || zscale.Any(r => r.Consumer.EndsWith("+hlg", StringComparison.Ordinal)));
    }

    /// <summary> The set of a session's playback (its version on its timeline), or null. </summary>
    /// <param name="playback"> A session's playback. </param>
    public TrickplayTicket? Ticket(SessionPlayback playback)
    {
        ArgumentNullException.ThrowIfNull(playback);
        return Ticket(playback.File, playback.TimelineShift);
    }

    /******************************************************************
     *  Triggers
     ******************************************************************/

    /// <summary>
    ///     Session create / PATCH: queues the playback's set at <see cref="MediaJobPriority.Playing"/> (off the request: never
    ///     delays the session). Returns whether the session has a set (its <c>trickplayUrl</c> is non-null).
    /// </summary>
    /// <param name="playback"> The session's playback. </param>
    public bool RequestForSession(SessionPlayback playback)
    {
        if (Ticket(playback) is not { } ticket) return false;
        if (_jobs.Find(ticket.ContentKey) is { State: MediaAssetState.Ready }) return true;
        _ = Task.Run(() => _jobs.RequestAsync(ticket.Request(MediaJobPriority.Playing), CancellationToken.None));
        return true;
    }

    /// <summary>
    ///     Detail open of a movie or episode: queues its default version's set at <see cref="MediaJobPriority.Interactive"/> — at
    ///     most <see cref="DetailBudget"/> per profile per <see cref="DetailWindow"/>, and one version once per window (a client
    ///     opening every title never makes more than one job per version, and never many at once). Off the request.
    /// </summary>
    /// <param name="userId"> The profile. </param>
    /// <param name="fileId"> The default version's <c>LibraryFile.Id</c>. </param>
    /// <returns> Whether a request was started. </returns>
    public bool RequestForDetail(int userId, int fileId)
    {
        if (!_jobs.IsRunning || fileId <= 0) return false;
        var now = _clock();
        if (_recentFiles.TryGetValue(fileId, out var at) && now - at < DetailWindow) return false;
        var spent = _detailBudget.AddOrUpdate(userId, _ => (now, 1),
                                              (_, old) => now - old.Start >= DetailWindow ? (now, 1) : (old.Start, old.Count + 1));
        if (spent.Count > DetailBudget) return false;
        if (_recentFiles.Count > 50_000) _recentFiles.Clear();
        _recentFiles[fileId] = now;
        _ = Task.Run(async () =>
        {
            try
            {
                await using var db = await _contexts.CreateDbContextAsync(CancellationToken.None).ConfigureAwait(false);
                var file = await db.LibraryFiles.AsNoTracking().FirstOrDefaultAsync(f => f.Id == fileId && f.MissingSince == null).ConfigureAwait(false);
                if (file == null || Ticket(file, TrickplaySource.Of(file).HlsShift) is not { } ticket) return;
                await _jobs.RequestAsync(ticket.Request(MediaJobPriority.Interactive), CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or IOException or Microsoft.Data.Sqlite.SqliteException)
            {
                _logger?.LogDebug(ex, "Trickplay: a detail-open request failed");
            }
        });
        return true;
    }

    /******************************************************************
     *  Session manifest (hot path: memory only for a set the session asked for)
     ******************************************************************/

    /// <summary>
    ///     The manifest of a session's set: ready → it; being made → waits up to <paramref name="wait"/>, then pending with a
    ///     Retry-After estimate; cannot be made → gone.
    /// </summary>
    /// <param name="playback"> The session's playback. </param>
    /// <param name="wait"> Longest wait for a set being made. </param>
    /// <param name="cancellationToken"> The request's token. </param>
    public Task<TrickplayManifestResult> ManifestAsync(SessionPlayback playback, TimeSpan wait, CancellationToken cancellationToken)
        => ManifestAsync(Ticket(playback), wait, cancellationToken);

    /// <summary> The manifest of <paramref name="ticket"/>'s set (see the session overload). </summary>
    /// <param name="ticket"> The set (null: gone). </param>
    /// <param name="wait"> Longest wait for a set being made. </param>
    /// <param name="cancellationToken"> The request's token. </param>
    public async Task<TrickplayManifestResult> ManifestAsync(TrickplayTicket? ticket, TimeSpan wait, CancellationToken cancellationToken)
    {
        if (ticket == null) return new TrickplayManifestResult(TrickplayManifestState.Gone);
        var info = _jobs.Find(ticket.ContentKey);
        if (info == null)
        {
            // Not asked for yet (a request dropped while the queue was full) or forgotten by memory: ask now.
            await _jobs.RequestAsync(ticket.Request(MediaJobPriority.Playing), cancellationToken).ConfigureAwait(false);
            info = _jobs.Find(ticket.ContentKey) ?? await _jobs.LoadAsync(ticket.ContentKey, cancellationToken).ConfigureAwait(false);
        }
        if (info is { Settled: false }) info = await _jobs.WaitAsync(ticket.ContentKey, wait, cancellationToken).ConfigureAwait(false);
        return info switch
        {
            { State: MediaAssetState.Ready, UrlKey: { } urlKey } => Ready(info, ticket, urlKey),
            { State: MediaAssetState.Failed or MediaAssetState.Unavailable } => new TrickplayManifestResult(TrickplayManifestState.Gone),
            _ => new TrickplayManifestResult(TrickplayManifestState.Pending, RetryAfterSeconds: _jobs.EstimateSeconds(ticket.ContentKey)),
        };
    }

    private TrickplayManifestResult Ready(MediaAssetInfo info, TrickplayTicket ticket, string urlKey)
    {
        _jobs.Touch(info.Id);
        var manifest = _manifests.GetOrAdd(ticket.ContentKey + "|" + urlKey, _ => (TrickplayLayout.FromJson(info.ParamsJson) ?? ticket.Layout).Manifest(urlKey));
        if (_manifests.Count > 4096) _manifests.Clear();
        return new TrickplayManifestResult(TrickplayManifestState.Ready, manifest);
    }

    /******************************************************************
     *  Continue reference (/home)
     ******************************************************************/

    /// <summary>
    ///     The session-free references of Continue cards: for each card's version (<paramref name="files"/>: item id → the version
    ///     Resume plays, already chosen through the profile's policy), its set on the HLS timeline when ready, with
    ///     <c>timeOffsetSeconds</c> (stored position → tile time). Missing sets are queued at
    ///     <see cref="MediaJobPriority.HomeCandidate"/> (at most <see cref="HomeBudget"/>; never waited for). One statement.
    /// </summary>
    /// <param name="db"> The request's context. </param>
    /// <param name="files"> Item id → the version's facts. </param>
    /// <param name="cancellationToken"> Cancellation. </param>
    public async Task<IReadOnlyDictionary<int, TrickplayManifest>> ContinueReferencesAsync(MediaServerDbContext db, IReadOnlyDictionary<int, TrickplaySource> files,
                                                                                           CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(files);
        var result = new Dictionary<int, TrickplayManifest>();
        if (files.Count == 0) return result;
        var tickets = new Dictionary<int, TrickplayTicket>();
        foreach (var (itemId, source) in files)
        {
            var shift = source.HlsShift;
            if (source.DolbyVisionProfile == 5 || TrickplayLayout.For(source, shift) is not { } layout || (layout.ToneMap && !ToneMapPossible(source))) continue;
            tickets[itemId] = new TrickplayTicket(source, layout, layout.ContentKey(source));
        }
        if (tickets.Count == 0) return result;
        var keys = tickets.Values.Select(t => t.ContentKey).Distinct().ToArray();
        var ready = await db.MediaAssets.AsNoTracking()
                            .Where(a => keys.Contains(a.ContentKey) && a.State == MediaAssetState.Ready && a.UrlKey != null)
                            .Select(a => new { a.Id, a.ContentKey, a.UrlKey, a.ParamsJson })
                            .ToDictionaryAsync(a => a.ContentKey, cancellationToken).ConfigureAwait(false);
        var missing = new List<TrickplayTicket>();
        foreach (var (itemId, ticket) in tickets)
        {
            if (ready.TryGetValue(ticket.ContentKey, out var asset) && TrickplayLayout.FromJson(asset.ParamsJson) is { } layout)
            {
                var start = ticket.Source.StartTimeSeconds is { } s && double.IsFinite(s) ? s : 0;
                result[itemId] = layout.Manifest(asset.UrlKey!, start - layout.Shift);
                _jobs.Touch(asset.Id);
            }
            else missing.Add(ticket);
        }
        if (missing.Count > 0 && _jobs.IsRunning)
        {
            var queue = missing.Where(t => _jobs.Find(t.ContentKey) == null).Take(HomeBudget).ToList();
            if (queue.Count > 0)
                _ = Task.Run(async () =>
                {
                    foreach (var ticket in queue) await _jobs.RequestAsync(ticket.Request(MediaJobPriority.HomeCandidate), CancellationToken.None).ConfigureAwait(false);
                });
        }
        return result;
    }

    /******************************************************************
     *  Backfill
     ******************************************************************/

    /// <summary>
    ///     Idle backfill (libraries with <c>TrickplayEnabled</c>, newest files first): nothing once ready sets use
    ///     <see cref="BackfillCapShare"/> of the cap; never a Dolby Vision profile 5 file or one that cannot have a
    ///     set here (remembered, so the same files never block the look again).
    /// </summary>
    /// <param name="db"> A context. </param>
    /// <param name="max"> Most requests. </param>
    /// <param name="cancellationToken"> Cancellation. </param>
    public async Task<IReadOnlyList<MediaJobRequest>> NextAsync(MediaServerDbContext db, int max, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(db);
        var cap = _jobs.CapBytes(Kind);
        if (cap > 0 && _jobs.ReadyBytes(Kind) >= cap * BackfillCapShare) return [];
        var libraries = await db.Libraries.AsNoTracking().Where(l => l.TrickplayEnabled && l.Kind == LibraryKind.Video).Select(l => l.Id)
                                .ToListAsync(cancellationToken).ConfigureAwait(false);
        if (libraries.Count == 0) return [];
        var generator = TrickplayLayout.GeneratorVersion;
        var skip = _ineligible.Keys.ToArray();
        var files = await db.LibraryFiles.AsNoTracking()
                            .Where(f => f.Kind == LibraryFileKind.Video && f.MissingSince == null && f.VideoCodec != null && f.DurationSeconds > 0
                                        && (f.DolbyVisionProfile == null || f.DolbyVisionProfile != 5) && !skip.Contains(f.Id)
                                        && db.LibraryFileMembers.Any(m => m.LibraryFileId == f.Id && libraries.Contains(m.LibraryId))
                                        && !db.MediaAssets.Any(a => a.LibraryFileId == f.Id && a.Kind == MediaAssetKind.Trickplay && a.FileSize == f.Size
                                                                    && a.FileMtime == f.Mtime && a.GeneratorVersion == generator))
                            .OrderByDescending(f => f.AddedAt).ThenByDescending(f => f.Id)
                            .Take(Math.Max(1, max)).ToListAsync(cancellationToken).ConfigureAwait(false);
        var requests = new List<MediaJobRequest>();
        foreach (var file in files)
        {
            if (Ticket(file, TrickplaySource.Of(file).HlsShift) is { } ticket) requests.Add(ticket.Request(MediaJobPriority.Backfill));
            else if (_ineligible.Count < 10_000) _ineligible[file.Id] = 0;     // e.g. HDR without a validated CPU tone mapper
        }
        return requests;
    }
}
