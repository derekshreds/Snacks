using System.Diagnostics;
using Snacks.MediaServer.Playback.Ffmpeg;
using Snacks.MediaServer.Playback.Fmp4;
using Snacks.MediaServer.Playback.Planning;

namespace Snacks.MediaServer.Playback.Engine;

/// <summary> Concurrency limits the scheduler reads at every tick (settings may change at runtime). </summary>
/// <param name="TranscodeJobs"> Transcode chunks running at once (<c>PlaybackLocalMaxConcurrency</c>). </param>
/// <param name="CopyRuns">
///     Copy runs (video remux, audio) <b>producing</b> at once (<c>PlaybackLocalMaxCopyRuns</c>). A run paced at its window end
///     (blocked in its sink, ≈ 0 CPU) does not count — else it would hold its slot for its viewer's whole session, and the
///     ninth HLS viewer of a master would wait minutes.
/// </param>
/// <param name="LowerRungAhead">
///     Also encode ahead the rung just below a session's active one, at the lowest priority, while transcode slots are idle
///     (<c>PlaybackEncodeAheadLowerRung</c>, default off).
/// </param>
/// <param name="ResidentRuns">
///     Copy and audio processes kept alive at once, paced ones included (<c>PlaybackLocalMaxResidentRuns</c>).
///     At the limit a queued run stops the run that has waited (paced) longest — runs restart at any segment — and session
///     create refuses a new HLS session whose runs would not fit.
/// </param>
internal readonly record struct SchedulerLimits(int TranscodeJobs, int CopyRuns, bool LowerRungAhead = false, int ResidentRuns = SchedulerLimits.DefaultResidentRuns)
{
    /// <summary> Default of <see cref="ResidentRuns"/> (<c>MediaServerSettings.PlaybackLocalMaxResidentRuns</c>). </summary>
    public const int DefaultResidentRuns = 256;
}

/// <summary>
///     The playback engine's core: segment registry, demand windows, deadlines, job creation and
///     cancellation, slot accounting and the producer sinks — all under one lock, never awaited under. A single loop
///     re-evaluates everything on every demand change and every <see cref="PlaybackEngineOptions.TickInterval"/> while
///     anything is open.
/// </summary>
/// <remarks>
///     <para><b>Registry.</b> Each segment of each open rendition is Missing, Claimed(job) or Ready. A job claims its
///     segments when it is created (queued jobs hold claims too, so a second session never starts a duplicate); a
///     continuous run claims one segment ahead as it goes.</para>
///     <para><b>Demand.</b> A session's window is <c>[playhead − 30 s, playhead + 130 s]</c> (the player buffers up to 120 s) on the rendition it fetches
///     (its "active" video and audio); a waiting request adds demand for its segment (outside the window: lowest
///     priority). Refcount of a segment = waiters + windows covering it; its deadline = the earliest of the waiters'
///     request times and the moments the playing sessions reach it.</para>
///     <para><b>Jobs.</b> For every active rendition the first Missing segment from the playhead to the window end, and
///     every Missing segment with a waiter, becomes a candidate; a new job starts there and stops before the first
///     Claimed/Ready segment. Transcode chunks: 1–2 segments after open/seek, then ~30 s; on two-level plans they start
///     at the copy boundary at or before the first Missing segment and end on one. Continuous runs (copy video, audio)
///     run to the end, paced by their sink to the window end, and stop when they reach a segment someone else has.
///     A job is cancelled only when none of its remaining segments has demand.</para>
///     <para><b>Failures.</b> A failed, stalled or short job releases its claims and the segment it was on is
///     re-queued after a short delay; after <see cref="PlaybackEngineOptions.FailureLimit"/> failures that segment's
///     requests fail fast for <see cref="PlaybackEngineOptions.FailureCooldown"/>. A session never ends because of it.</para>
/// </remarks>
internal sealed partial class PlaybackScheduler : IAsyncDisposable
{
    private readonly object _gate = new();
    private readonly PlaybackEngineOptions _options;
    private readonly IChunkExecutor _executor;
    private readonly Func<SchedulerLimits> _limits;
    private readonly Microsoft.Extensions.Logging.ILogger? _logger;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly SegmentRegistry _registry = new();
    private readonly Dictionary<string, PlaybackStreamSet> _sets = new(StringComparer.Ordinal);
    private readonly List<PlaybackJob> _jobs = [];
    private readonly CancellationTokenSource _stopping = new();
    private readonly PlaybackEngineCounters _counters = new();

    /// <summary> Transcoded segments written per producer since the engine started (guarded by <c>_gate</c>; at most 256 producers). </summary>
    private readonly Dictionary<PlaybackProducerKey, long> _producerSegments = new();

    /// <summary>
    ///     Each producer's recent first-segment time of an ordinary transcode chunk (start → first segment written,
    ///     seconds; a moving average; guarded by <c>_gate</c>; at most 256 producers) — the honest start of a running chunk's estimate.
    /// </summary>
    private readonly Dictionary<PlaybackProducerKey, double> _firstSegmentByProducer = new();
    private TaskCompletionSource _wake = NewSignal();
    private bool _copyContention;                                    // a waited-for run is queued at the copy cap
    private readonly Dictionary<string, ChunkPlacementResult> _placementMemo = new(StringComparer.Ordinal);   // one tick's unplaced classes
    private Task? _loop;
    private bool _trimRequested;
    private double _lastTrim = double.MinValue;
    private double _trimRetryAfter = 1;
    private int _trimming;
    private bool _closing;
    private double _retryHorizon = double.MinValue;
    private int _disposed;

    /// <summary>
    ///     Seek preroll learned per source version for fixed-plan chunks: a chunk that landed past its
    ///     boundary doubles it, and every later chunk of that file starts with it.
    /// </summary>
    private readonly Dictionary<Keyframes.SourceVersion, double> _seekPrerolls = [];

    /// <summary>
    ///     Per encode device: transcode jobs running now, since when, and the time integral of that count — so a chunk's
    ///     sharing is averaged over its life (not just the count at its finish).
    /// </summary>
    private readonly Dictionary<string, (int Running, double Since, double Integral)> _deviceLoad = new(StringComparer.Ordinal);

    /// <summary> How long an urgent job of one stream set waits before it may stop another set's encode-ahead again. </summary>
    private const double PreemptCooldownSeconds = 5;

    /// <summary>
    ///     Raised (off the scheduler's lock) when a producer found its source changed on disk: the sessions reading it must
    ///     end (<c>source_changed</c>) and its keyframe index is stale.
    /// </summary>
    public event Action<PlaybackInput>? SourceChanged;

    /// <summary> Raised (off the lock) when the number of open stream sets goes from 0 to 1 (true) or back to 0 (false). </summary>
    public event Action<bool>? ActiveChanged;

    private readonly object _activeGate = new();
    private bool _raisedActive;

    /// <summary>
    ///     Publishes whether a stream set is open now — level-triggered: the state is read when it is raised, under one gate,
    ///     and only a change is raised. A close raises its edge after waiting up to 10 s for its ffmpeg to exit, so a stale
    ///     <c>false</c> from a session deleted just before the next one opened (the player's recreate, next-episode autoplay)
    ///     would otherwise turn batch lowering off for the new session's whole playback.
    /// </summary>
    private void RaiseActive()
    {
        lock (_activeGate)
        {
            bool active;
            lock (_gate) active = _sets.Count > 0;
            if (active == _raisedActive) return;
            _raisedActive = active;
            try { ActiveChanged?.Invoke(active); }
            catch (Exception ex) { _logger?.LogWarning(ex, "A playback activity subscriber threw"); }
        }
    }

    /// <summary> What the encoder self-test knows about an encoder (null = not tested: assumed reliable). </summary>
    internal Func<string, Encoders.EncoderTraits?>? EncoderTraits { get; init; }

    /// <summary> A transcode chunk missed a forced IDR: its encoder should be (re)tested. </summary>
    internal Action<string>? EncoderSuspect { get; init; }

    /// <summary>
    ///     A finished transcode chunk's speed (rung, source class, media s / wall s, chunks sharing its device, and the
    ///     producer's speed-table id: null for this host's encoder, else <see cref="ChunkPlacement.ProducerId"/>).
    /// </summary>
    internal Action<VideoTranscodeSpec, string?, double, double, string?>? ChunkSpeed { get; init; }

    /// <summary>
    ///     Where transcode chunks run (this host or cluster nodes; <c>Realtime.ClusterChunkPlacement</c>). Null = this host
    ///     only, gated by <see cref="SchedulerLimits.TranscodeJobs"/> alone.
    /// </summary>
    internal IChunkPlacement? Placement { get; init; }

    /// <summary>
    ///     Marked at every tick while a transcode producer runs without its first segment or a request is held,
    ///     and when a request starts to wait — the background work that takes CPU (the artwork pre-render) yields meanwhile. Null: none.
    /// </summary>
    internal PlaybackActivity? Activity { get; init; }

    /// <summary>
    ///     Test hook: each tick of the scheduling loop takes one count first — a test lets
    ///     ticks through one at a time, ordering a request and a tick the way a loaded host's starved loop thread can. Null in production.
    /// </summary>
    internal SemaphoreSlim? LoopGate { get; set; }

    private long _loopParks;

    /// <summary> Test hook: how often the loop reached a held <see cref="LoopGate"/> (it waits there: no tick in flight). </summary>
    internal long LoopParks => Interlocked.Read(ref _loopParks);

    private long _loopTicks;

    /// <summary>
    ///     Test hook: how many ticks the loop ran — with no
    ///     gate set, <see cref="LoopParks"/> must not move however many there are (only a parked loop counts).
    /// </summary>
    internal long LoopTicks => Interlocked.Read(ref _loopTicks);

    /// <summary> Test hook: wakes the loop (so it reaches a gate just set). </summary>
    internal void WakeLoop() => Wake();

    /// <summary>
    ///     How many times one segment may be produced again elsewhere at once after its <b>producer</b> failed
    ///     (<see cref="ChunkOutcome.RetryElsewhere"/>, a remote chunk that stalled) before such a failure counts against it.
    /// </summary>
    internal const int RemoteRetriesPerSegment = 3;

    /// <summary> Creates the scheduler (call <see cref="Start"/> to run its loop). </summary>
    /// <param name="options"> Tunables. </param>
    /// <param name="executor"> Produces the work. </param>
    /// <param name="cache"> The initialized transcode cache. </param>
    /// <param name="limits"> Current concurrency limits. </param>
    /// <param name="logger"> Optional logger. </param>
    public PlaybackScheduler(PlaybackEngineOptions options, IChunkExecutor executor, TranscodeCache cache, Func<SchedulerLimits> limits, Microsoft.Extensions.Logging.ILogger? logger)
    {
        _options  = options;
        _executor = executor;
        Cache     = cache;
        _limits   = limits;
        _logger   = logger;
    }

    /// <summary> The transcode cache. </summary>
    public TranscodeCache Cache { get; }

    /// <summary> Temporary files of local producers (spill files, FIFOs): inside the cache, cleaned at startup. </summary>
    private string ScratchDirectory => Path.Combine(Cache.Root, "tmp");

    /// <summary> Seconds since the scheduler started (monotonic); a test's <see cref="PlaybackEngineOptions.Clock"/> when set. </summary>
    private double Now => _options.Clock?.Invoke() ?? _clock.Elapsed.TotalSeconds;

    /// <summary> Starts the scheduling loop. </summary>
    public void Start() => _loop ??= Task.Run(LoopAsync);

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary> Re-evaluates demand now (and releases paced runs to re-check). </summary>
    private void Wake() => Interlocked.Exchange(ref _wake, NewSignal()).TrySetResult();

    /******************************************************************
     *  Stream sets
     ******************************************************************/

    /// <summary> Opens a stream set and primes its initial renditions at the start position. </summary>
    /// <param name="request"> The renditions and start. </param>
    public PlaybackStreamSet Open(PlaybackStreamSetRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrEmpty(request.OwnerId);
        if (request.Video.Count == 0 && request.Audio.Count == 0) throw new ArgumentException("A stream set needs at least one rendition.", nameof(request));
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        var video = request.Video.Select(v =>
        {
            ArgumentException.ThrowIfNullOrEmpty(v.VariantId);
            if ((v.Copy == null) == (v.Transcode == null)) throw new ArgumentException($"Variant '{v.VariantId}' needs exactly one of copy or transcode.", nameof(request));
            var descriptor = v.Copy != null
                ? RenditionDescriptor.ForCopy(request.Input, request.Plan, v.Copy, request.FfmpegSignature)
                : RenditionDescriptor.ForTranscode(request.Input, request.Plan, v.Transcode!, request.FfmpegSignature, v.PerSegmentInit, v.Open);
            return new RenditionHandle(descriptor, v.VariantId, null);
        }).ToList();
        var audio = request.Audio.Select(a => new RenditionHandle(RenditionDescriptor.ForAudio(request.Input, request.Plan, a, request.FfmpegSignature), null, a.StreamIndex)).ToList();
        if (video.Select(v => v.VariantId).Distinct(StringComparer.Ordinal).Count() != video.Count) throw new ArgumentException("Variant ids must be unique.", nameof(request));
        if (audio.Select(a => a.AudioStreamIndex).Distinct().Count() != audio.Count) throw new ArgumentException("Audio stream indexes must be unique.", nameof(request));

        var set = new PlaybackStreamSet("ss_" + ChunkWork.Base62(22), request, video, audio) { OpenedAt = Now };
        // The persisted segment → producer-init maps of per-segment-init renditions, read here (off the lock) for a
        // rendition the registry reseeds from the cache.
        var producers = video.Where(v => v.Descriptor.PerSegmentInit)
                             .ToDictionary(v => v.Key, v => ProducerInitLog.Read(Cache.RenditionDirectory(v.Key)), StringComparer.Ordinal);
        bool becameActive;
        lock (_gate)
        {
            // Checked under the lock: a set opened after StopAllAsync took its snapshot would never be closed.
            ObjectDisposedException.ThrowIf(_closing, this);
            foreach (var handle in video.Concat(audio))
            {
                var state = _registry.GetOrAdd(handle.Descriptor, Cache, producers.GetValueOrDefault(handle.Key));
                if (set.States.TryAdd(state.Key, state)) state.OpenCount++;
                // A rendition opened before its file had an index learns the seek points a later session's
                // plan has (the same key: seek points are not in it), and keeps a way to read the index while it has none.
                if (state.SeekPlan.SeekFrom == null && request.Plan.SeekFrom != null && request.Plan.Hash == state.Descriptor.PlanHash) state.SeekPlan = request.Plan;
                if (state.SeekPlan.SeekFrom == null && state.SeekPlan.Mode == SegmentPlanMode.Fixed) state.IndexScan ??= request.IndexScan;
            }
            set.Playhead    = Math.Clamp(request.StartSeconds, 0, Math.Max(0, request.Plan.Duration - 0.001));
            set.PlayheadAt  = Now;
            set.ClientState = PlaybackClientState.Buffering;
            var initialVideo = request.InitialVariantId == null ? video.FirstOrDefault() : video.FirstOrDefault(v => v.VariantId == request.InitialVariantId);
            var initialAudio = request.InitialAudioStreamIndex == null ? audio.FirstOrDefault() : audio.FirstOrDefault(a => a.AudioStreamIndex == request.InitialAudioStreamIndex);
            set.ActiveVideo = initialVideo == null ? null : set.States[initialVideo.Key];
            set.ActiveAudio = initialAudio == null ? null : set.States[initialAudio.Key];
            _sets[set.Id] = set;
            _counters.SetsOpened++;
            becameActive = _sets.Count == 1;
        }
        if (becameActive) RaiseActive();
        Wake();
        return set;
    }

    /// <summary> Records a progress report: the playhead, and whether it advances. </summary>
    public void ReportProgress(PlaybackStreamSet set, double positionSeconds, PlaybackClientState state)
    {
        ArgumentNullException.ThrowIfNull(set);
        if (!double.IsFinite(positionSeconds)) throw new ArgumentOutOfRangeException(nameof(positionSeconds));
        lock (_gate)
        {
            if (set.IsClosed) return;
            var now = Now;
            var position = Math.Clamp(positionSeconds, 0, set.Plan.Duration);
            if (Math.Abs(position - PredictedPlayheadLocked(set, now)) > _options.SeekJumpSeconds)
            {
                set.FreshStart = true;
                set.LastVideoIndex = set.LastAudioIndex = -1;          // a seek: the last requests say nothing about what comes next
                ForgetPollsLocked(set);                                // nor is the client expected back for them
            }
            set.Playhead    = position;
            set.PlayheadAt  = now;
            set.ClientState = state;
            if (Cache.IsOverLimit) _trimRequested = true;          // the window moved: pinned segments may have come free
        }
        Wake();
    }

    /// <summary>
    ///     A seek, PATCH or reload: the next segment request sets the playhead and the next transcode chunk
    ///     is a small first chunk. With a position, the playhead moves there at once.
    /// </summary>
    public void Seek(PlaybackStreamSet set, double? positionSeconds)
    {
        ArgumentNullException.ThrowIfNull(set);
        lock (_gate)
        {
            if (set.IsClosed) return;
            if (positionSeconds is { } position && double.IsFinite(position))
            {
                set.Playhead   = Math.Clamp(position, 0, set.Plan.Duration);
                set.PlayheadAt = Now;
            }
            set.ResetPending = true;
            set.FreshStart   = true;
            set.LastVideoIndex = set.LastAudioIndex = -1;
            ForgetPollsLocked(set);                                    // what it was answered before is left
        }
        Wake();
    }

    /// <summary>
    ///     Sets the video and/or audio rendition the client fetches (encode-ahead follows it). Segment and init requests
    ///     are the better signal: while requests of a kind arrived within <see cref="PlaybackEngineOptions.ActiveRequestGraceSeconds"/>,
    ///     a report for that kind is ignored (hls.js reports the level it plays while its loader already fetches the next).
    /// </summary>
    public void SetActive(PlaybackStreamSet set, RenditionHandle? video, RenditionHandle? audio)
    {
        ArgumentNullException.ThrowIfNull(set);
        lock (_gate)
        {
            if (set.IsClosed) return;
            var now = Now;
            if (video != null && now - set.VideoRequestedAt > _options.ActiveRequestGraceSeconds && set.States.TryGetValue(video.Key, out var v)) set.ActiveVideo = v;
            if (audio != null && now - set.AudioRequestedAt > _options.ActiveRequestGraceSeconds && set.States.TryGetValue(audio.Key, out var a)) set.ActiveAudio = a;
        }
        Wake();
    }

    /// <summary>
    ///     Closes a set: its waiters answer <see cref="SegmentWaitOutcome.Closed"/>, its demand goes, and every job no
    ///     other set needs is stopped (the processes are gone when this returns, bounded by 10 s).
    /// </summary>
    public async Task CloseAsync(PlaybackStreamSet set)
    {
        ArgumentNullException.ThrowIfNull(set);
        var cancel = new List<PlaybackJob>();
        var wait   = new List<Task>();
        bool becameIdle;
        lock (_gate)
        {
            if (!_sets.Remove(set.Id)) return;
            becameIdle = _sets.Count == 0;
            set.MarkClosed();
            var now = Now;
            foreach (var state in set.States.Values)
            {
                foreach (var n in state.Waiters.Keys.ToList())
                {
                    foreach (var waiter in state.Waiters[n].Where(w => ReferenceEquals(w.Set, set)).ToList())
                    {
                        state.RemoveWaiter(waiter);
                        waiter.Completion.TrySetResult(SegmentWaitOutcome.Closed);
                    }
                }
                foreach (var waiter in state.InitWaiters.Where(w => ReferenceEquals(w.Set, set)).ToList())
                {
                    state.RemoveWaiter(waiter);
                    waiter.Completion.TrySetResult(SegmentWaitOutcome.Closed);
                }
                state.OpenCount--;
            }
            foreach (var job in _jobs.ToList())
            {
                if (!set.States.ContainsKey(job.Primary.Key) && (job.Secondary == null || !set.States.ContainsKey(job.Secondary.Key))) continue;
                if (job.StopReason != null || HasInterestLocked(job, now)) continue;
                if (job.Status == JobStatus.Queued) DropQueuedLocked(job);
                else
                {
                    StopLocked(job, "closed", failure: false, cancel);
                    if (job.Execution != null) wait.Add(job.Execution);
                }
            }
            foreach (var state in set.States.Values) _registry.RemoveIfUnused(state);
            _counters.SetsClosed++;
            if (Cache.IsOverLimit) _trimRequested = true;          // its window no longer pins anything
        }
        CancelAll(cancel);
        Wake();
        await WaitQuietlyAsync(wait, TimeSpan.FromSeconds(10)).ConfigureAwait(false);
        if (becameIdle) RaiseActive();
    }

    /// <summary> Closes every set and stops every job (module disabled, host stopping); returns when all processes are gone. </summary>
    public async Task StopAllAsync()
    {
        List<PlaybackStreamSet> sets;
        lock (_gate)
        {
            _closing = true;                                       // no set opens and no job starts from now on
            sets = _sets.Values.ToList();
        }
        foreach (var set in sets) await CloseAsync(set).ConfigureAwait(false);
        var cancel = new List<PlaybackJob>();
        var wait   = new List<Task>();
        lock (_gate)
        {
            foreach (var job in _jobs.ToList())
            {
                if (job.Status == JobStatus.Queued) DropQueuedLocked(job);
                else
                {
                    if (job.StopReason == null) StopLocked(job, "shutdown", failure: false, cancel);
                    if (job.Execution != null) wait.Add(job.Execution);
                }
            }
        }
        CancelAll(cancel);
        await WaitQuietlyAsync(wait, TimeSpan.FromSeconds(15)).ConfigureAwait(false);
    }

    /******************************************************************
     *  Metrics and admission
     ******************************************************************/

    /// <summary> A snapshot of the engine's state. </summary>
    public PlaybackEngineMetrics Metrics()
    {
        lock (_gate)
        {
            var now = Now;
            var limits = _limits();
            return new PlaybackEngineMetrics
            {
                StreamSets           = _sets.Count,
                Renditions           = _registry.Count,
                TranscodeSlots       = Placement == null ? limits.TranscodeJobs : TranscodeSlotsLocked(limits),
                CopySlots            = limits.CopyRuns,
                ResidentSlots        = limits.ResidentRuns,
                RunningTranscodeJobs = _jobs.Count(j => j.Status == JobStatus.Running && j.IsTranscode),
                RunningCopyRuns      = _jobs.Count(j => j.Status == JobStatus.Running && !j.IsTranscode),
                QueuedJobs           = _jobs.Count(j => j.Status == JobStatus.Queued),
                PacedRuns            = _jobs.Count(j => j.BlockedInSink),
                Waiters              = _registry.All.Sum(r => r.WaiterCount),
                PollWindows          = _sets.Values.Sum(s => StandingPollsLocked(s, now)),
                CacheBytes           = Cache.TotalBytes,
                CacheMaxBytes        = Cache.MaxBytes,
                CacheFiles           = Cache.Count,
                Counters             = _counters.Snapshot(),
                Jobs = _jobs.Select(j =>
                {
                    // Where a running transcode chunk runs (this host or a node, device, encoder); null while queued
                    // or for copy and audio runs, which always run here.
                    var placed = j.IsTranscode && j.Status == JobStatus.Running ? PlaybackProducerKey.Of(j.Work.Placement, j.Work.Primary.Transcode?.Encoder) : (PlaybackProducerKey?)null;
                    return new PlaybackJobInfo(
                        j.Id, j.Primary.Descriptor.Kind, j.Primary.Key, j.Secondary?.Key, j.Work.Start, j.Work.End, j.Status.ToString().ToLowerInvariant(),
                        j.Origin?.OwnerId, j.PrimaryNext, j.Written, j.Discarded, j.BlockedInSink,
                        j.Status == JobStatus.Running ? now - j.StartedAt : 0, j.FirstSegmentAt is { } f ? f - j.StartedAt : null)
                    {
                        Producer = placed?.Producer,
                        NodeId   = placed?.NodeId,
                        Device   = placed?.Device,
                        Encoder  = placed?.Encoder,
                    };
                }).ToList(),
                Sets = _sets.Values.Select(s =>
                {
                    var playhead = PredictedPlayheadLocked(s, now);
                    return new PlaybackStreamSetInfo(s.Id, s.OwnerId, playhead, s.ClientState, s.ActiveVideo?.Key, s.ActiveAudio?.Key,
                                                     _jobs.Count(j => ReferenceEquals(j.Origin, s)))
                    {
                        ActiveVideoVariantId    = s.ActiveVideoVariantId,
                        PollWindows             = StandingPollsLocked(s, now),
                        ReadyAheadSeconds       = ReadyAheadLocked(s.ActiveVideo, playhead),
                    Retired                 = s.Retired,
                        TranscodeSpeed          = s.TranscodeSpeed is { } speed ? Math.Round(speed, 3) : null,
                        TranscodeChunksMeasured = s.TranscodeChunksMeasured,
                        Producers               = s.ProducerMix,
                    };
                }).ToList(),
                Producers = ProducersLocked(),
            };
        }
    }

    /// <summary> <paramref name="set"/>'s poll windows that stand now (expected back, not run out). </summary>
    private static int StandingPollsLocked(PlaybackStreamSet set, double now) => set.Polls.Values.Count(w => w.Expected && w.Until >= now);

    /// <summary>
    ///     How far the segments of <paramref name="state"/> (a set's active video rendition) are ready past
    ///     <paramref name="playhead"/> without a gap — the server-side buffer the admin "Now playing" page shows (seconds, one
    ///     decimal); null before the client fetched any video. Bounded by the rendition's segment count (under <c>_gate</c>).
    /// </summary>
    private static double? ReadyAheadLocked(RenditionState? state, double playhead)
    {
        if (state == null || state.States.Length == 0) return null;
        var descriptor = state.Descriptor;
        var end = playhead;
        for (var n = descriptor.Plan.SegmentAt(playhead); n < state.States.Length && state.States[n] == SegmentState.Ready; n++) end = descriptor.EndOf(n);
        return Math.Round(Math.Max(0, end - playhead), 1);
    }

    /// <summary>
    ///     Records that <paramref name="job"/>, an ordinary transcode chunk, wrote its first segment
    ///     <paramref name="seconds"/> after it started (under <c>_gate</c>): its producer's moving average (the newest third, so a host that
    ///     got busy is followed within a few chunks).
    /// </summary>
    private void RecordFirstSegmentLocked(PlaybackJob job, double seconds)
    {
        if (!double.IsFinite(seconds) || seconds < 0) return;
        var key = ProducerOf(job);
        if (_firstSegmentByProducer.TryGetValue(key, out var average)) _firstSegmentByProducer[key] = average + (seconds - average) / 3;
        else if (_firstSegmentByProducer.Count < 256) _firstSegmentByProducer[key] = seconds;
    }

    /// <summary> Counts one transcoded segment of <paramref name="producer"/> engine-wide (under <c>_gate</c>; bounded). </summary>
    private void CountProducerLocked(PlaybackProducerKey producer)
    {
        if (_producerSegments.TryGetValue(producer, out var n)) _producerSegments[producer] = n + 1;
        else if (_producerSegments.Count < 256) _producerSegments[producer] = 1;
    }

    /// <summary>
    ///     Every producer that wrote a transcoded segment since the engine started or runs a transcode chunk now (under
    ///     <c>_gate</c>): this host first, then nodes by name, then device and encoder.
    /// </summary>
    private List<PlaybackProducerInfo> ProducersLocked()
    {
        var running = new Dictionary<PlaybackProducerKey, int>();
        foreach (var job in _jobs)
        {
            if (!job.IsTranscode || job.Status != JobStatus.Running) continue;
            var key = PlaybackProducerKey.Of(job.Work.Placement, job.Work.Primary.Transcode?.Encoder);
            running[key] = running.GetValueOrDefault(key) + 1;
        }
        return _producerSegments.Keys.Union(running.Keys)
                                .Select(k => new PlaybackProducerInfo(k.Producer, k.NodeId, k.Device, k.Encoder, running.GetValueOrDefault(k), _producerSegments.GetValueOrDefault(k)))
                                .OrderBy(p => p.NodeId == null ? 0 : 1).ThenBy(p => p.Producer, StringComparer.Ordinal)
                                .ThenBy(p => p.Device, StringComparer.Ordinal).ThenBy(p => p.Encoder, StringComparer.Ordinal).ToList();
    }

    /// <summary>
    ///     How soon a new session's first transcoded segment could be ready (session create admission), whether its
    ///     copy and audio runs fit and this host's own encode pressure.
    /// </summary>
    public PlaybackAdmission Admission()
    {
        lock (_gate)
        {
            var limits  = _limits();
            var slots   = TranscodeSlotsLocked(limits);
            // A sequential run paced in its sink is resident, not running — it neither delays a new session nor counts as this
            // host's encode pressure (else it would park previews and trickplay for whole one-keyframe sessions).
            var running = _jobs.Count(j => j.Status == JobStatus.Running && j.IsTranscode && !j.Idle);
            var queued  = _jobs.Count(j => j.Status == JobStatus.Queued && j.IsTranscode);
            // This host's share — chunks it runs (placed here, or every chunk without placement) against its own limit.
            var localSlots = Placement == null || Placement.EncodesLocally ? Math.Max(1, limits.TranscodeJobs) : 0;
            var localRunning = _jobs.Count(j => j.Status == JobStatus.Running && j.IsTranscode && !j.Idle && j.Work.Placement is null or { Remote: false });
            var demand = ResidentDemandLocked();
            PlaybackAdmission With(PlaybackAdmission admission) => admission with
            {
                ResidentDemand = demand, ResidentSlots = Math.Max(1, limits.ResidentRuns),
                LocalRunningTranscodes = localRunning, LocalQueuedTranscodes = localSlots > 0 ? queued : 0, LocalTranscodeSlots = localSlots,
            };
            // No slot anywhere (local encoding off, no node ready) — no first segment can come.
            if (slots <= 0) return With(new PlaybackAdmission(0, running, queued, double.PositiveInfinity));
            // Encode-ahead gives way to a first chunk (preemption), so only urgent work stands in front of a new session.
            var urgent  = _jobs.Count(j => j.Status != JobStatus.Finished && FirstChunkLocked(j));
            var first   = _counters.AverageFirstSegment(transcode: true) ?? 1.0;
            var waitForSlot = urgent < slots ? 0 : Math.Ceiling((urgent - slots + 1.0) / slots) * first;
            return With(new PlaybackAdmission(slots, running, queued, waitForSlot + first));
        }
    }

    /// <summary> Test and simulation hook: transcode jobs running now (cheaper than <see cref="Metrics"/>). </summary>
    internal int RunningTranscodeCount
    {
        get { lock (_gate) return _jobs.Count(j => j.Status == JobStatus.Running && j.IsTranscode); }
    }

    /// <summary> Test hook: the state of one segment. </summary>
    internal SegmentState StateOf(PlaybackStreamSet set, RenditionHandle handle, int n)
    {
        lock (_gate) return set.States[handle.Key].States[n];
    }

    /// <summary> Test hook: the demand refcount of one segment. </summary>
    internal int DemandOf(PlaybackStreamSet set, RenditionHandle handle, int n)
    {
        lock (_gate) return DemandLocked(set.States[handle.Key], n, Now);
    }

    /******************************************************************
     *  Disposal
     ******************************************************************/

    /// <summary> Stops everything and ends the loop. </summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        await StopAllAsync().ConfigureAwait(false);
        _stopping.Cancel();
        Wake();
        if (_loop != null) await _loop.ConfigureAwait(false);
        _stopping.Dispose();
    }
}
