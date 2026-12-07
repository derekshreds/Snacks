using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Snacks.MediaServer.Data;
using Snacks.MediaServer.Library.FileEvents;
using Snacks.MediaServer.Playback.Engine;
using Snacks.MediaServer.Playback.Ffmpeg;
using Snacks.MediaServer.Playback.Sessions;

namespace Snacks.MediaServer.Playback.Extras;

/// <summary> Tunables and test seams of <see cref="MediaJobService"/>. </summary>
public sealed class MediaJobOptions
{
    /// <summary> How often maintenance runs (stale versions, caps, served times, the queue top-up). </summary>
    public TimeSpan MaintenanceInterval { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary> How often the orphan sweep runs (it also runs at every start). </summary>
    public TimeSpan SweepInterval { get; set; } = TimeSpan.FromHours(6);

    /// <summary> How long an idle worker sleeps before it looks for backfill work. </summary>
    public TimeSpan IdlePoll { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary> Backfill is first looked for this long after the media server starts, then at most this often when a look found nothing. </summary>
    public TimeSpan BackfillInterval { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary> How often a yielding job re-checks playback demand and the pause. </summary>
    public TimeSpan YieldPoll { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary> An asset handed out or served within this time is never evicted. </summary>
    public TimeSpan ServedGrace { get; set; } = TimeSpan.FromHours(1);

    /// <summary> Failed runs of one content key before it is no longer retried. </summary>
    public int MaxAttempts { get; set; } = 3;

    /// <summary> Wait before a failed asset may be tried again (multiplied by its attempts). </summary>
    public TimeSpan RetryBackoff { get; set; } = TimeSpan.FromMinutes(30);

    /// <summary> Content keys whose state is kept in memory (queued and running ones always are). </summary>
    public int KnownLimit { get; set; } = 20_000;

    /// <summary> Overrides <see cref="MediaJobQueue.DefaultCapacity"/>. </summary>
    public IReadOnlyDictionary<MediaJobPriority, int>? Capacity { get; set; }

    /// <summary>
    ///     Deferrals in a row (a starved ffmpeg, an unreadable file, a busy index builder) after
    ///     which a job counts as failed; a deferral after the job advanced (units done, or frames inside the unit) starts the count again.
    /// </summary>
    public int MaxDeferrals { get; set; } = 4;

    /// <summary>
    ///     Deferrals of one asset in all (progress or not) per enabled period after which it counts as failed — a
    ///     job that keeps advancing and then starving still ends.
    /// </summary>
    public int MaxDeferralsInAll { get; set; } = 16;

    /// <summary>
    ///     How often a running job's file is checked (a changed size or mtime stops the job at once). A missing or unreadable
    ///     file is not a change (a share reconnecting): the job keeps running.
    /// </summary>
    public TimeSpan FileWatchInterval { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary> How long a step boundary waits for an unreadable file to come back before the job is deferred. </summary>
    public TimeSpan FileUnreachableGrace { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>
    ///     Share of a kind's cap above which eviction also removes assets used within <see cref="ServedGrace"/>
    ///     (never one a live session reads), and a newly ready asset asks for an early maintenance pass.
    /// </summary>
    public double HardCapShare { get; set; } = 1.1;

    /// <summary> A missing file's assets are dropped once it has been missing this long (at once when it is in no library). </summary>
    public TimeSpan MissingGrace { get; set; } = TimeSpan.FromDays(1);

    /// <summary> Shortest spacing of maintenance passes asked for early. </summary>
    public TimeSpan EarlyMaintenanceSpacing { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary> Test seam: replaces the playback-demand signal. </summary>
    internal Func<bool>? PlaybackPressureOverride { get; set; }

    /// <summary> Test seam: awaited by a worker after it took a job from the queue and before the job starts (the claimed window). </summary>
    internal Func<int, Task>? BeforeRun { get; set; }

    /// <summary>
    ///     Test seam: awaited by a worker after it saved a job's outcome and before it settles the job in
    ///     memory (the settling window; requests wait on it).
    /// </summary>
    internal Func<int, Task>? AfterOutcomeSaved { get; set; }

    /// <summary> Test seam: replaces the files live sessions read (never evicted). </summary>
    internal Func<IReadOnlyCollection<int>>? PinnedFilesOverride { get; set; }

    /// <summary> Test seam: replaces the metadata path. </summary>
    internal string? MetadataPathOverride { get; set; }

    /// <summary> Test seam: the clock (UTC). </summary>
    internal Func<DateTime>? Clock { get; set; }
}

/// <summary> Supplies idle (backfill) work of one kind. </summary>
public interface IMediaJobBackfill
{
    /// <summary> The kind. </summary>
    MediaAssetKind Kind { get; }

    /// <summary> Up to <paramref name="max"/> requests for assets that are missing (they are queued at <see cref="MediaJobPriority.Backfill"/>). </summary>
    /// <param name="db"> A context. </param>
    /// <param name="max"> Most requests. </param>
    /// <param name="cancellationToken"> Cancellation. </param>
    Task<IReadOnlyList<MediaJobRequest>> NextAsync(MediaServerDbContext db, int max, CancellationToken cancellationToken);
}

/// <summary> What the service knows about one content key (a snapshot). </summary>
/// <param name="Id"> <c>MediaAsset.Id</c>. </param>
/// <param name="Kind"> Kind. </param>
/// <param name="State"> State. </param>
/// <param name="UrlKey"> Random URL key (null before the first run). </param>
/// <param name="ParamsJson"> Parameters. </param>
/// <param name="LibraryFileId"> The file. </param>
/// <param name="Progress"> Units done. </param>
/// <param name="Units"> Units in all. </param>
/// <param name="Priority"> Queue priority (queued/running). </param>
public sealed record MediaAssetInfo(int Id, MediaAssetKind Kind, MediaAssetState State, string? UrlKey, string ParamsJson, int LibraryFileId, int Progress,
                                    int Units, MediaJobPriority Priority)
{
    /// <summary> Whether it will not change by itself any more (ready, failed or unavailable). </summary>
    public bool Settled => State is MediaAssetState.Ready or MediaAssetState.Failed or MediaAssetState.Unavailable;
}

/// <summary>
///     The one background media-job service of the media server: trickplay sheets now, motion
///     previews and resume frames through further <see cref="IMediaJobHandler"/>s. One entry per content key, ordered by
///     <see cref="MediaJobPriority"/> and kind (<see cref="MediaJobQueue.Compare"/>: intro and credits detection before every
///     motion preview), bounded per class; idle work of a kind that ranks above the next queued job is looked for before that job
///     is taken, the rest once the queue is empty; jobs run on the CPU at the lowest process priority, one at a time by
///     default (<c>MediaJobConcurrency</c>); a job below <see cref="MediaJobPriority.Playing"/> waits at its step boundaries
///     while playback needs this host's encoders or the work is paused, and gives way to better work there; queued and running
///     jobs survive a restart (their <see cref="MediaAsset"/> rows), a changed or deleted file stops its job.
///     <para><b>Off:</b> like every module worker it is inert until the media server is on — no thread, timer, file or database
///     access — and the media server is never on in a cluster node's role, so a node never runs it.</para>
/// </summary>
public sealed partial class MediaJobService : MediaServerBackgroundService
{
    private sealed class Known
    {
        public int Id;
        public MediaAssetKind Kind;
        public MediaAssetState State;
        public string? UrlKey;
        public string ParamsJson = "{}";
        public int LibraryFileId;
        public int Progress;
        public int Units;
        public int Attempts;
        public DateTime? RetryAt;
        public MediaJobPriority Priority;
        public long Touched;

        public MediaAssetInfo Snapshot() => new(Id, Kind, State, UrlKey, ParamsJson, LibraryFileId, Progress, Units, Priority);
    }

    private sealed class Running
    {
        public required MediaJobQueue.Entry Entry;
        public required MediaAsset Asset;
        public required LibraryFile File;
        public required CancellationTokenSource Stop;
        public readonly List<Process> Processes = [];
        public MediaJobPriority Priority;
        public volatile bool Waiting;
        public volatile bool StaleRequested;
        public volatile bool PreemptRequested;
        public volatile bool SawUnreachable;                         // the file could not be read at some point
        public long UnreachableSightings;                            // looks that found it out of reach (Interlocked)
        public int Watching;
        public int Progress;
        public long Bytes;
        public DateTime StartedAt;

        /// <summary> Stops the job now (its ffmpeg is killed by the token); never throws. </summary>
        public void Cancel()
        {
            try { Stop.Cancel(); }
            catch (ObjectDisposedException) { /* finished */ }
        }
    }

    private readonly IDbContextFactory<MediaServerDbContext> _contexts;
    private readonly MediaServerSettingsStore _settings;
    private readonly MediaServerPaths _paths;
    private readonly Dictionary<MediaAssetKind, IMediaJobHandler> _handlers;
    private readonly MediaServerPeers? _peers;
    private readonly MediaJobOptions _options;
    private readonly ILogger<MediaJobService>? _logger;
    private readonly PlaybackEngine? _engine;
    private readonly PlaybackSessionManager? _sessions;
    private readonly MediaFileEventSink? _fileEvents;
    private readonly IPlaybackBinaries _binaries;

    private readonly object _gate = new();
    private readonly MediaJobQueue _queue;
    private readonly Dictionary<string, Known> _known = new(StringComparer.Ordinal);
    private readonly Dictionary<int, Running> _running = new();
    private readonly HashSet<int> _claimed = new();                  // taken from the queue by a worker, not running yet
    private readonly HashSet<int> _settling = new();                 // outcome being saved (under _requests)
    private readonly Dictionary<string, TaskCompletionSource> _waiters = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<int, DateTime> _served = new();
    private readonly LinkedList<MediaJobFailureInfo> _failures = new();
    private readonly SemaphoreSlim _wake = new(0, int.MaxValue);
    private readonly SemaphoreSlim _requests = new(1, 1);
    private volatile bool _active;
    private bool? _pausedOverride;
    private bool _pausedSetting;                                     // MediaJobsPaused as last saved (a change clears the override)
    private int _idleWorkers;
    private long _touchClock;
    private long _revision;
    private long _completed, _failedCount, _preempted, _evicted, _deferred;
    private readonly Dictionary<int, (int InRow, int InAll)> _deferrals = new();  // asset id → deferrals in a row / in all this period
    private readonly Dictionary<MediaAssetKind, long> _readyBytes = new();        // ready bytes per kind (loaded per period, kept by Ready/Drop)
    private readonly SemaphoreSlim _maintainSoon = new(0, 1);
    private DateTime _lastEarlyMaintenance = DateTime.MinValue;
    private DateTime? _lastMaintenanceAt;
    private DateTime _lastSweepAt = DateTime.MinValue;
    private DateTime _backfillStartsAt = DateTime.MinValue;          // idle work starts one BackfillInterval after the media server
    private readonly Dictionary<MediaAssetKind, DateTime> _backfillQuietUntil = new();  // per kind, after a look that found nothing (under _gate)
    private readonly SemaphoreSlim _looking = new(1, 1);             // one look for idle work at a time, across workers
    private volatile bool _overflow;                                 // queued rows may exist that the queue had no room for

    /// <summary> Creates the service (DI). </summary>
    /// <param name="feature"> The media server switch. </param>
    /// <param name="contexts"> mediaserver.db. </param>
    /// <param name="settings"> Settings (concurrency, caps, pause). </param>
    /// <param name="paths"> Storage paths. </param>
    /// <param name="handlers"> One handler per kind. </param>
    /// <param name="options"> Tunables. </param>
    /// <param name="logger"> Logger. </param>
    /// <param name="engine"> The playback engine (playback demand); optional. </param>
    /// <param name="sessions"> Live sessions (assets they use are never evicted); optional. </param>
    /// <param name="fileEvents"> Transcoder file events (a replaced or deleted file stops its job at once); optional. </param>
    /// <param name="peers">
    ///     The idle-work suppliers (<see cref="IMediaJobBackfill"/>), resolved on first use: they depend on this service, so taking
    ///     them in the constructor would be a dependency cycle (<see cref="MediaServerPeers"/>); optional (no backfill).
    /// </param>
    /// <param name="binaries"> The ffmpeg and ffprobe jobs run (default <see cref="PlaybackBinaries.Default"/>). </param>
    public MediaJobService(MediaServerFeature feature, IDbContextFactory<MediaServerDbContext> contexts, MediaServerSettingsStore settings, MediaServerPaths paths,
                           IEnumerable<IMediaJobHandler> handlers, MediaJobOptions options,
                           ILogger<MediaJobService>? logger = null, PlaybackEngine? engine = null, PlaybackSessionManager? sessions = null,
                           MediaFileEventSink? fileEvents = null, MediaServerPeers? peers = null, IPlaybackBinaries? binaries = null)
        : base(feature)
    {
        ArgumentNullException.ThrowIfNull(contexts);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(handlers);
        ArgumentNullException.ThrowIfNull(options);
        _contexts   = contexts;
        _settings   = settings;
        _paths      = paths;
        _handlers   = handlers.GroupBy(h => h.Kind).ToDictionary(g => g.Key, g => g.First());
        _peers      = peers;
        _options    = options;
        _logger     = logger;
        _engine     = engine;
        _sessions   = sessions;
        _fileEvents = fileEvents;
        _binaries   = binaries ?? PlaybackBinaries.Default;
        _queue      = new MediaJobQueue(options.Capacity);
        _pausedSetting = settings.Current.MediaJobsPaused;
        settings.Saved += OnSettingsSaved;
    }

    /// <summary>
    ///     A settings save that changes <c>MediaJobsPaused</c> (the Settings tab, or the admin Jobs page's pause/resume)
    ///     makes the setting decide again — a runtime <see cref="Pause"/>/<see cref="Resume"/> from before never masks a later
    ///     change of the lasting switch. Other saves leave a runtime override alone.
    /// </summary>
    private void OnSettingsSaved()
    {
        var paused = _settings.Current.MediaJobsPaused;
        lock (_gate)
        {
            if (paused == _pausedSetting) return;
            _pausedSetting  = paused;
            _pausedOverride = null;
        }
        if (!paused) Wake();
    }

    /// <summary> How long a job waits before it defers itself because the keyframe-index builder is busy. </summary>
    public static readonly TimeSpan BusyPause = TimeSpan.FromSeconds(5);

    /******************************************************************
     *  State
     ******************************************************************/

    /// <summary> Whether the service runs (the media server is on and the service finished starting). </summary>
    public bool IsRunning => _active;

    /// <summary>
    ///     Which enabled period of the media server this is (1 for the first, then one more each time the media server is
    ///     turned on again): memory built from the database during one period (the in-memory preview index) is rebuilt in the next.
    /// </summary>
    public int Period => Volatile.Read(ref _period);

    private int _period;

    /// <summary>
    ///     Changes whenever an asset <c>/home</c> may show becomes ready or goes (eviction, a changed file): part of the ETags of
    ///     responses that carry those URLs (<c>/home</c>), so a new URL is never hidden behind a <c>304</c>. It moves
    ///     after the kind's ready/drop hooks ran (the in-memory preview index is current when a request reads the new value), and
    ///     only for what <c>/home</c> shows (<see cref="AffectsHomeAsync"/>): previews, and trickplay sets of titles on someone's
    ///     Continue watching — never resume frames (they move the profile's own state revision).
    /// </summary>
    public long Revision => Interlocked.Read(ref _revision);

    /// <summary>
    ///     Whether a change of <paramref name="row"/> can change some <c>/home</c> (background work would otherwise move every
    ///     profile's tag): every preview (any card may show one); a trickplay set only when its title — or, for
    ///     an episode, its show — was played within Continue watching's window by some profile (only Continue cards carry a set; a
    ///     title that gets on the row later moves the profile's state revision itself); never a resume frame. Over-estimating only
    ///     costs a <c>200</c>; a failed look counts as yes.
    /// </summary>
    private async Task<bool> AffectsHomeAsync(MediaAsset row)
    {
        if (row.Kind == MediaAssetKind.Preview) return true;
        if (row.Kind != MediaAssetKind.Trickplay) return false;
        try
        {
            await using var db = await _contexts.CreateDbContextAsync(CancellationToken.None).ConfigureAwait(false);
            var cutoff = Now - Api.State.PlaybackRules.ContinueWindow;
            var items = db.CatalogItemFiles.Where(l => l.LibraryFileId == row.LibraryFileId).Select(l => l.CatalogItemId);
            var shows = db.CatalogItems.Where(i => items.Contains(i.Id) && i.GrandparentId != null).Select(i => i.GrandparentId);
            return await db.UserItemStates.AnyAsync(s => s.LastPlayedAt != null && s.LastPlayedAt >= cutoff
                                                         && (items.Contains(s.CatalogItemId)
                                                             || db.CatalogItems.Any(e => e.Id == s.CatalogItemId && e.GrandparentId != null && shows.Contains(e.GrandparentId))))
                           .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or IOException or Microsoft.Data.Sqlite.SqliteException)
        {
            _logger?.LogDebug(ex, "Media jobs: whether a trickplay set shows on /home could not be read (the ETags move)");
            return true;
        }
    }

    /// <summary> Bytes of the ready assets of <paramref name="kind"/> (memory; corrected by every maintenance pass). </summary>
    /// <param name="kind"> A kind. </param>
    public long ReadyBytes(MediaAssetKind kind)
    {
        lock (_gate) return _readyBytes.GetValueOrDefault(kind);
    }

    /// <summary> The disk cap of <paramref name="kind"/> in bytes for the current settings (0 = none). </summary>
    /// <param name="kind"> A kind. </param>
    public long CapBytes(MediaAssetKind kind) => _handlers.TryGetValue(kind, out var handler) ? CapOf(handler, _settings.Current) : 0;

    /// <summary> The priority a row stores: never <see cref="MediaJobPriority.Playing"/> (that lasts only while a session plays the file). </summary>
    private static MediaJobPriority Stored(MediaJobPriority priority) => priority == MediaJobPriority.Playing ? MediaJobPriority.Interactive : priority;

    /// <summary> Whether lower-priority work is paused (the <c>MediaJobsPaused</c> setting, or <see cref="Pause"/>). </summary>
    public bool Paused
    {
        get
        {
            lock (_gate) return _pausedOverride ?? _settings.Current.MediaJobsPaused;
        }
    }

    /// <summary>
    ///     Pauses background work until <see cref="Resume"/> or the media server stops (Playing-priority work still runs). Not
    ///     persisted: the <c>MediaJobsPaused</c> setting is the lasting switch.
    /// </summary>
    public void Pause()
    {
        lock (_gate) _pausedOverride = true;
    }

    /// <summary> Resumes background work (overrides the setting until the next restart). </summary>
    public void Resume()
    {
        lock (_gate) _pausedOverride = false;
        Wake();
    }

    private DateTime Now => _options.Clock?.Invoke() ?? DateTime.UtcNow;

    private string MetadataPath => _options.MetadataPathOverride ?? _paths.ResolveMetadataPath(_settings.Current);

    private string ScratchRoot => Path.Combine(MetadataPath, ".media-jobs");

    private int Concurrency => Math.Clamp(_settings.Current.MediaJobConcurrency, 1, 4);

    /******************************************************************
     *  Telemetry
     ******************************************************************/

    /// <summary> Lower-case wire name of a kind. </summary>
    /// <param name="kind"> A kind. </param>
    public static string Wire(MediaAssetKind kind) => kind switch
    {
        MediaAssetKind.Trickplay   => "trickplay",
        MediaAssetKind.Preview     => "preview",
        MediaAssetKind.ResumeFrame => "resumeFrame",
        MediaAssetKind.Markers     => "markers",
        _                          => kind.ToString().ToLowerInvariant(),
    };

    /// <summary> Lower-case wire name of a priority. </summary>
    /// <param name="priority"> A priority. </param>
    public static string Wire(MediaJobPriority priority) => priority switch
    {
        MediaJobPriority.Playing       => "playing",
        MediaJobPriority.Interactive   => "interactive",
        MediaJobPriority.HomeCandidate => "homeCandidate",
        MediaJobPriority.Recent        => "recent",
        _                              => "backfill",
    };

    /// <summary> The admin Jobs panel's view: queue, running jobs, counters, failures and disk per kind. </summary>
    /// <param name="cancellationToken"> Cancellation. </param>
    public async Task<MediaJobSnapshot> SnapshotAsync(CancellationToken cancellationToken)
    {
        var disk = new List<MediaJobDiskInfo>();
        var failedAssets = 0;
        if (_active)
        {
            await using var db = await _contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            failedAssets = await db.MediaAssets.CountAsync(a => a.State == MediaAssetState.Failed, cancellationToken).ConfigureAwait(false);
            var sums = await db.MediaAssets.Where(a => a.State == MediaAssetState.Ready).GroupBy(a => a.Kind)
                               .Select(g => new { Kind = g.Key, Count = g.Count(), Bytes = g.Sum(a => a.Bytes) })
                               .ToListAsync(cancellationToken).ConfigureAwait(false);
            var settings = _settings.Current;
            foreach (var kind in Enum.GetValues<MediaAssetKind>())
            {
                var sum = sums.FirstOrDefault(s => s.Kind == kind);
                var cap = _handlers.TryGetValue(kind, out var handler) ? CapOf(handler, settings) : 0;
                disk.Add(new MediaJobDiskInfo(Wire(kind), sum?.Count ?? 0, sum?.Bytes ?? 0, cap));
            }
        }
        lock (_gate)
        {
            var queued = _queue.Entries.GroupBy(e => e.Kind)
                               .ToDictionary(g => Wire(g.Key),
                                             g => (IReadOnlyDictionary<string, int>)g.GroupBy(e => e.Priority).ToDictionary(p => Wire(p.Key), p => p.Count()));
            var active = _running.Values.Select(r => new MediaJobRunInfo(r.Asset.Id, Wire(r.Asset.Kind), Wire(r.Priority), r.Asset.LibraryFileId, r.File.FileName,
                                                                         r.Progress, r.Asset.Units, r.StartedAt, r.Waiting)).ToList();
            return new MediaJobSnapshot
            {
                Running = _active, Paused = _pausedOverride ?? _settings.Current.MediaJobsPaused, YieldingToPlayback = _running.Values.Any(r => r.Waiting),
                Active = active, Queued = queued, Disk = disk, Completed = Interlocked.Read(ref _completed), Failed = Interlocked.Read(ref _failedCount),
                Preempted = _preempted, Deferred = _deferred, FailedAssets = failedAssets, Evicted = Interlocked.Read(ref _evicted), RecentFailures = _failures.ToList(),
                LastMaintenanceAt = _lastMaintenanceAt,
            };
        }
    }
}

/// <summary> A handler whose kind has a disk cap (eviction keeps its ready assets within it). </summary>
public interface IMediaJobCapped
{
    /// <summary> The cap in bytes for <paramref name="settings"/> (0 = none). </summary>
    /// <param name="settings"> Current settings. </param>
    long CapBytes(MediaServerSettings settings);
}
