namespace Snacks.MediaServer.Playback.Engine;

/// <summary>
///     The playback engine facade the session layer drives: open a stream set for a resolved file, plan and tracks; request
///     init and segments (each request waits up to 20 s, then answers "capacity"); report the playhead; close. Behind it:
///     the segment registry, demand windows, the scheduler, the transcode cache and an <see cref="IChunkExecutor"/> (local
///     ffmpeg, or remote cluster nodes).
/// </summary>
/// <remarks>
///     <para><b>Lazy.</b> Nothing happens until the first <see cref="Open"/> (or <see cref="Cache"/>): only then is the
///     cache directory created, its partial files cleaned and the scheduler started. A transcoder-only install never
///     constructs or starts it.</para>
///     <para><b>Lifecycle.</b> When the media server is turned off (and when the host stops) every stream set is closed
///     and every ffmpeg process is killed; the next <see cref="Open"/> starts afresh with the current settings
///     (cache path included).</para>
/// </remarks>
public sealed class PlaybackEngine : IAsyncDisposable, IDisposable
{
    private readonly object _gate = new();
    private readonly PlaybackEngineOptions _options;
    private readonly IChunkExecutor _executor;
    private readonly Func<string> _cacheRoot;
    private readonly Func<SchedulerLimits> _limits;
    private readonly Func<long> _cacheMaxBytes;
    private readonly Microsoft.Extensions.Logging.ILogger? _logger;
    private readonly MediaServerFeature? _feature;
    private readonly MediaServerSettingsStore? _settings;
    private readonly Encoders.PlaybackEncoderRegistry? _encoders;
    private readonly IChunkPlacement? _placement;
    private readonly PlaybackActivity? _activity;
    private PlaybackScheduler? _scheduler;
    private int _disposed;

    /// <summary>
    ///     Raised when a producer found its source changed on disk (replaced in place before the library noticed): the
    ///     session layer ends the sessions reading it with <c>source_changed</c> and drops its keyframe index.
    /// </summary>
    public event Action<Ffmpeg.PlaybackInput>? SourceChanged;

    /// <summary>
    ///     Raised when playback becomes active (the first stream set opens: true) or idle (the last one closed and its
    ///     processes are gone: false). Batch encodes run at a lower priority in between.
    /// </summary>
    public event Action<bool>? ActiveChanged;

    /// <summary> Whether any stream set is open (playback ffmpeg may be running). </summary>
    public bool IsActive => GetMetrics().StreamSets > 0;

    /// <summary> Creates the engine (DI). </summary>
    /// <param name="paths"> Media server paths (transcode cache). </param>
    /// <param name="settings"> Settings (concurrency, cache size, cache path). </param>
    /// <param name="feature"> The media server switch: turning it off stops everything. </param>
    /// <param name="executor"> Produces segments. </param>
    /// <param name="options"> Tunables. </param>
    /// <param name="logger"> Logger. </param>
    /// <param name="encoders"> Encoder self-tests and speeds: chunk sizing and admission; optional. </param>
    /// <param name="placement"> Where transcode chunks run (this host or cluster nodes); optional (this host only). </param>
    /// <param name="activity"> Marked while playback starts or decodes a lead (background work yields); optional. </param>
    public PlaybackEngine(MediaServerPaths paths, MediaServerSettingsStore settings, MediaServerFeature feature, IChunkExecutor executor,
                          PlaybackEngineOptions options, ILogger<PlaybackEngine> logger, Encoders.PlaybackEncoderRegistry? encoders = null,
                          IChunkPlacement? placement = null, PlaybackActivity? activity = null)
        : this(options, executor,
               () => options.CachePathOverride ?? paths.ResolveTranscodeCachePath(settings.Current),
               () => new SchedulerLimits(options.MaxTranscodeJobsOverride ?? settings.Current.PlaybackLocalMaxConcurrency,
                                         options.MaxCopyRunsOverride ?? settings.Current.PlaybackLocalMaxCopyRuns,
                                         options.EncodeAheadLowerRungOverride ?? settings.Current.PlaybackEncodeAheadLowerRung,
                                         options.MaxResidentRunsOverride ?? settings.Current.PlaybackLocalMaxResidentRuns),
               () => options.CacheMaxBytesOverride ?? (long)Math.Max(1, settings.Current.TranscodeCacheMaxGb) << 30,
               logger)
    {
        _feature   = feature;
        _settings  = settings;
        _encoders  = encoders;
        _placement = placement;
        _activity  = activity;
        feature.StateChanged += OnFeatureStateChanged;
        settings.Saved += OnSettingsSaved;
    }

    /// <summary> Test constructor. </summary>
    /// <param name="options"> Tunables. </param>
    /// <param name="executor"> Produces segments. </param>
    /// <param name="cacheRoot"> Cache directory. </param>
    /// <param name="limits"> Concurrency limits. </param>
    /// <param name="cacheMaxBytes"> Cache size limit. </param>
    /// <param name="logger"> Optional logger. </param>
    internal PlaybackEngine(PlaybackEngineOptions options, IChunkExecutor executor, Func<string> cacheRoot, Func<SchedulerLimits> limits,
                            Func<long> cacheMaxBytes, Microsoft.Extensions.Logging.ILogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(executor);
        _options       = options;
        _executor      = executor;
        _cacheRoot     = cacheRoot;
        _limits        = limits;
        _cacheMaxBytes = cacheMaxBytes;
        _logger        = logger;
    }

    /// <summary> Tunables. </summary>
    public PlaybackEngineOptions Options => _options;

    /// <summary> Test hook: the encoder registry an engine built with the test constructor uses (set before the first open). </summary>
    internal Encoders.PlaybackEncoderRegistry? EncodersOverride { get; set; }

    /// <summary> Test hook: the placement an engine built with the test constructor uses (set before the first open). </summary>
    internal IChunkPlacement? PlacementOverride { get; set; }

    private IChunkPlacement? Placement => _placement ?? PlacementOverride;

    /// <summary> Test hook: the playback-activity tracker an engine built with the test constructor marks. </summary>
    internal PlaybackActivity? ActivityOverride { get; set; }

    /// <summary> What the engine marks while playback starts or decodes a lead (null: nothing is marked). </summary>
    public PlaybackActivity? Activity => _activity ?? ActivityOverride;

    /// <summary> Whether the engine has started (a set was opened since the last stop). </summary>
    public bool IsStarted
    {
        get { lock (_gate) return _scheduler != null; }
    }

    /// <summary> The transcode cache (starts the engine). The music whole-file transcodes live in its <c>f/</c> folder. </summary>
    public TranscodeCache Cache => Scheduler.Cache;

    private PlaybackScheduler Scheduler
    {
        get
        {
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed != 0, this);
                if (_scheduler != null) return _scheduler;
                var cache = new TranscodeCache(_cacheRoot(), _cacheMaxBytes);
                cache.Initialize();
                if (cache.PartialFilesRemoved > 0)
                    _logger?.LogInformation("Playback cache: removed {Count} partial files left by an interrupted run", cache.PartialFilesRemoved);
                var encoders = _encoders ?? EncodersOverride;
                _scheduler = new PlaybackScheduler(_options, _executor, cache, _limits, _logger)
                {
                    EncoderTraits  = encoders == null ? null : encoders.Traits,
                    EncoderSuspect = encoders == null ? null : encoders.EnsureTested,
                    ChunkSpeed     = encoders == null ? null : encoders.RecordChunk,
                    Placement      = Placement,
                    Activity       = Activity,
                };
                _scheduler.SourceChanged += OnSourceChanged;
                _scheduler.ActiveChanged += OnActiveChanged;
                _scheduler.Start();
                // A cache already over a (lowered) limit is trimmed now, not on the next write.
                if (cache.IsOverLimit) _scheduler.RequestTrim();
                return _scheduler;
            }
        }
    }

    /******************************************************************
     *  Stream sets
     ******************************************************************/

    /// <summary>
    ///     Opens a stream set: registers its renditions (sharing segments with every other set of the same keys), sets
    ///     the playhead to <see cref="PlaybackStreamSetRequest.StartSeconds"/> and starts producing the initial video and
    ///     audio rendition there, so the init and first segment are under way before the client asks.
    /// </summary>
    /// <param name="request"> File, plan, renditions, start. </param>
    /// <exception cref="ArgumentException"> A copy rendition on a non-copy plan, duplicate ids, no renditions. </exception>
    public PlaybackStreamSet Open(PlaybackStreamSetRequest request) => Scheduler.Open(request);

    /// <summary>
    ///     Segment <paramref name="n"/> of a rendition, opened for reading. Waits up to the segment wait timeout (20 s)
    ///     while it is produced; a request is demand (outside the session's window: lowest priority). The first request
    ///     after open / <see cref="Seek"/> sets the playhead to the segment's start. Cancelling the request removes its
    ///     demand.
    /// </summary>
    /// <param name="set"> The stream set. </param>
    /// <param name="rendition"> One of its renditions. </param>
    /// <param name="n"> Segment index (0 … plan count − 1). </param>
    /// <param name="cancellationToken"> The request's abort. </param>
    public Task<PlaybackFileResult> GetSegmentAsync(PlaybackStreamSet set, RenditionHandle rendition, int n, CancellationToken cancellationToken)
    {
        if (n < 0 || n >= (rendition ?? throw new ArgumentNullException(nameof(rendition))).Descriptor.Count) throw new ArgumentOutOfRangeException(nameof(n));
        return RouteAsync(set, s => s.WaitForAsync(set, rendition, n, cancellationToken));
    }

    /// <summary>
    ///     The rendition's init segment (<c>init.mp4</c>), opened, with its parsed track (<see cref="PlaybackFileResult.Track"/>:
    ///     the RFC 6381 codec string for the master playlist). Starts production at the playhead when nothing produces
    ///     the rendition yet.
    /// </summary>
    /// <param name="set"> The stream set. </param>
    /// <param name="rendition"> One of its renditions. </param>
    /// <param name="cancellationToken"> The request's abort. </param>
    public Task<PlaybackFileResult> GetInitAsync(PlaybackStreamSet set, RenditionHandle rendition, CancellationToken cancellationToken)
        => RouteAsync(set, s => s.WaitForAsync(set, rendition, -1, cancellationToken));

    /// <summary>
    ///     The init of whichever producer wrote segment <paramref name="n"/> (<c>…/init/{n}.mp4</c>): waits
    ///     for segment <paramref name="n"/>, then returns its producer's init — the rendition's <c>init.mp4</c>, or for a
    ///     per-segment-init rendition (<see cref="RenditionDescriptor.PerSegmentInit"/>) the init recorded for that segment
    ///     by content hash (remote producers use the same mapping).
    /// </summary>
    /// <param name="set"> The stream set. </param>
    /// <param name="rendition"> One of its renditions. </param>
    /// <param name="n"> Segment index. </param>
    /// <param name="cancellationToken"> The request's abort. </param>
    public Task<PlaybackFileResult> GetSegmentInitAsync(PlaybackStreamSet set, RenditionHandle rendition, int n, CancellationToken cancellationToken)
    {
        if (n < 0 || n >= (rendition ?? throw new ArgumentNullException(nameof(rendition))).Descriptor.Count) throw new ArgumentOutOfRangeException(nameof(n));
        return RouteAsync(set, s => s.WaitForSegmentInitAsync(set, rendition, n, cancellationToken));
    }

    /// <summary>
    ///     A progress report (<c>POST …/progress</c>): moves the playhead and with it the demand window
    ///     <c>[t − 30 s, t + 130 s]</c> (<see cref="PlaybackEngineOptions.WindowAheadSeconds"/>). While <see cref="PlaybackClientState.Playing"/> the playhead is extrapolated with
    ///     the wall clock between reports (at most 30 s). A jump beyond 15 s counts as a seek.
    /// </summary>
    /// <param name="set"> The stream set. </param>
    /// <param name="positionSeconds"> Playback time t. </param>
    /// <param name="state"> Playing, paused or buffering. </param>
    public void ReportProgress(PlaybackStreamSet set, double positionSeconds, PlaybackClientState state)
        => Route(set, s => s.ReportProgress(set, positionSeconds, state));

    /// <summary>
    ///     A seek / PATCH / reload: the next segment request sets the playhead and the next transcode chunk is a small first
    ///     chunk. Chunks that fall out of the window are cancelled once nothing else needs them.
    /// </summary>
    /// <param name="set"> The stream set. </param>
    /// <param name="positionSeconds"> The new position when known (PATCH <c>positionSeconds</c>). </param>
    public void Seek(PlaybackStreamSet set, double? positionSeconds = null) => Route(set, s => s.Seek(set, positionSeconds));

    /// <summary>
    ///     Sets the rendition the client fetches (e.g. from progress <c>variantId</c> or after a PATCH); encode-ahead
    ///     follows it. Segment and init requests do this implicitly and win: a report is ignored for a kind that had a
    ///     request within <see cref="PlaybackEngineOptions.ActiveRequestGraceSeconds"/> (10 s).
    /// </summary>
    /// <param name="set"> The stream set. </param>
    /// <param name="video"> Video rendition, or null to keep. </param>
    /// <param name="audio"> Audio rendition, or null to keep. </param>
    public void SetActive(PlaybackStreamSet set, RenditionHandle? video, RenditionHandle? audio) => Route(set, s => s.SetActive(set, video, audio));

    /// <summary>
    ///     Closes a set (session ended, PATCH that replaces the set): waiting requests answer
    ///     <see cref="SegmentWaitOutcome.Closed"/>, its demand is released, and the jobs no other set needs are stopped —
    ///     their ffmpeg processes are gone when this returns (bounded by 10 s).
    /// </summary>
    /// <param name="set"> The stream set. </param>
    public Task CloseAsync(PlaybackStreamSet set)
    {
        ArgumentNullException.ThrowIfNull(set);
        PlaybackScheduler? scheduler;
        lock (_gate) scheduler = _scheduler;
        return scheduler?.CloseAsync(set) ?? Task.CompletedTask;
    }

    /// <summary>
    ///     Marks a set a PATCH replaced: it keeps answering requests for its grace period but gets no encode-ahead of its
    ///     own (the session's new set does the work).
    /// </summary>
    /// <param name="set"> The replaced stream set. </param>
    public void Retire(PlaybackStreamSet set) => Route(set, s => s.Retire(set));

    /// <summary> Closes every set and kills every playback process (module turned off, host stopping). </summary>
    public async Task StopAllAsync()
    {
        PlaybackScheduler? scheduler;
        lock (_gate)
        {
            scheduler  = _scheduler;
            _scheduler = null;
        }
        if (scheduler != null) await scheduler.DisposeAsync().ConfigureAwait(false);
    }

    /******************************************************************
     *  Diagnostics
     ******************************************************************/

    /// <summary> A snapshot of jobs, sets, cache and counters (empty when not started). </summary>
    public PlaybackEngineMetrics GetMetrics()
    {
        PlaybackScheduler? scheduler;
        lock (_gate) scheduler = _scheduler;
        return scheduler?.Metrics() ?? new PlaybackEngineMetrics();
    }

    /// <summary>
    ///     How soon a new session's first transcoded segment could be ready: session create answers <c>503 capacity</c>
    ///     when <see cref="PlaybackAdmission.CanMeet"/> fails for the segment wait timeout.
    /// </summary>
    public PlaybackAdmission GetAdmission()
    {
        PlaybackScheduler? scheduler;
        lock (_gate) scheduler = _scheduler;
        if (scheduler != null) return scheduler.Admission();
        var limits = _limits();
        var resident = Math.Max(1, limits.ResidentRuns);          // nothing open yet, but one session may need more
        if (Placement is not { } placement) return new PlaybackAdmission(Math.Max(1, limits.TranscodeJobs), 0, 0, 1.0) { ResidentSlots = resident };
        var slots = placement.TranscodeSlots(Math.Max(1, limits.TranscodeJobs));
        return (slots > 0 ? new PlaybackAdmission(slots, 0, 0, 1.0) : new PlaybackAdmission(0, 0, 0, double.PositiveInfinity)) with { ResidentSlots = resident };
    }

    /// <summary> Asks the scheduler to evict (off the caller's thread) when the cache is over its limit. </summary>
    public void RequestTrim()
    {
        PlaybackScheduler? scheduler;
        lock (_gate) scheduler = _scheduler;
        scheduler?.RequestTrim();
    }

    /// <summary> Evicts least-recently-used cache files beyond the size limit (also runs automatically after writes). </summary>
    public void TrimCache()
    {
        PlaybackScheduler? scheduler;
        lock (_gate) scheduler = _scheduler;
        scheduler?.TrimCache();
    }

    /// <summary> Test hook: the registry state of one segment. </summary>
    internal SegmentState StateOf(PlaybackStreamSet set, RenditionHandle rendition, int n) => Scheduler.StateOf(set, rendition, n);

    /// <summary> Test hook: the demand refcount of one segment. </summary>
    internal int DemandOf(PlaybackStreamSet set, RenditionHandle rendition, int n) => Scheduler.DemandOf(set, rendition, n);

    /// <summary> Test hook: run one scheduling pass now. </summary>
    internal void Tick() => Scheduler.Tick();

    /// <summary> Test hook: what a request for segment <paramref name="index"/> arriving now would be told. </summary>
    internal (bool Preparing, double? ReadyIn) PreparingNow(PlaybackStreamSet set, RenditionHandle handle, int index) => Scheduler.PreparingNow(set, handle, index);

    /// <summary> Test hook: ticks the scheduling loop ran, and how often it parked at a held gate. </summary>
    internal (long Ticks, long Parks) LoopCounts => (Scheduler.LoopTicks, Scheduler.LoopParks);

    /// <summary> Test hook: wakes the scheduling loop (one more tick). </summary>
    internal void WakeLoop() => Scheduler.WakeLoop();

    /// <summary> Test hook: each tick of the scheduling loop takes one count of it first (null: none). </summary>
    internal SemaphoreSlim? LoopGate
    {
        set => Scheduler.LoopGate = value;
    }

    /// <summary>
    ///     Test hook: holds the scheduling loop at <paramref name="gate"/> and returns once it waits there — from
    ///     then on no tick runs but those the test runs, until the gate is released (a tick in flight when the gate was set has finished).
    /// </summary>
    internal async Task HoldLoopAsync(SemaphoreSlim gate)
    {
        var parks = Scheduler.LoopParks;
        Scheduler.LoopGate = gate;
        Scheduler.WakeLoop();
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        while (Scheduler.LoopParks == parks)
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("the scheduling loop did not reach its gate");
            await Task.Delay(5).ConfigureAwait(false);
        }
    }

    /// <summary> Test hook: the per-producer first-segment times measured so far. </summary>
    internal IReadOnlyDictionary<PlaybackProducerKey, double> FirstSegmentByProducer => Scheduler.FirstSegmentByProducer;

    /******************************************************************
     *  Plumbing
     ******************************************************************/

    private Task<PlaybackFileResult> RouteAsync(PlaybackStreamSet set, Func<PlaybackScheduler, Task<PlaybackFileResult>> call)
    {
        ArgumentNullException.ThrowIfNull(set);
        PlaybackScheduler? scheduler;
        lock (_gate) scheduler = _scheduler;
        return scheduler == null || set.IsClosed ? Task.FromResult(PlaybackFileResult.Closed()) : call(scheduler);
    }

    private void Route(PlaybackStreamSet set, Action<PlaybackScheduler> call)
    {
        ArgumentNullException.ThrowIfNull(set);
        PlaybackScheduler? scheduler;
        lock (_gate) scheduler = _scheduler;
        if (scheduler != null && !set.IsClosed) call(scheduler);
    }

    private void OnActiveChanged(bool active)
    {
        try { ActiveChanged?.Invoke(active); }
        catch (Exception ex) { _logger?.LogWarning(ex, "A playback activity subscriber threw"); }
    }

    private void OnSourceChanged(Ffmpeg.PlaybackInput input)
    {
        try { SourceChanged?.Invoke(input); }
        catch (Exception ex) { _logger?.LogWarning(ex, "A playback source-change subscriber threw"); }
    }

    private void OnSettingsSaved()
    {
        // A lowered cache limit applies at once (the scheduler trims off its loop).
        PlaybackScheduler? scheduler;
        lock (_gate) scheduler = _scheduler;
        scheduler?.RequestTrim();
    }

    private void OnFeatureStateChanged(object? sender, MediaServerStateChangedEventArgs e)
    {
        if (e.Current == MediaServerState.On)
        {
            // Index the cache (a recursive scan) in the background now, not inside the first session's create request.
            _ = Task.Run(() =>
            {
                try { _ = Cache; }
                catch (Exception ex) when (ex is not OutOfMemoryException) { _logger?.LogWarning(ex, "Preparing the playback cache failed"); }
            });
            return;
        }
        _ = Task.Run(async () =>
        {
            try { await StopAllAsync().ConfigureAwait(false); }
            catch (Exception ex) { _logger?.LogError(ex, "Stopping playback after the media server was turned off failed"); }
        });
    }

    /// <summary> Stops everything (every playback process is gone when this returns). </summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        if (_feature != null) _feature.StateChanged -= OnFeatureStateChanged;
        if (_settings != null) _settings.Saved -= OnSettingsSaved;
        PlaybackScheduler? scheduler;
        lock (_gate)
        {
            scheduler  = _scheduler;
            _scheduler = null;
        }
        if (scheduler != null) await scheduler.DisposeAsync().ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();
}
