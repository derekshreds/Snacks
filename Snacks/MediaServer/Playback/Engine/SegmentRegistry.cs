using Snacks.MediaServer.Playback.Fmp4;
using Snacks.MediaServer.Playback.Planning;

namespace Snacks.MediaServer.Playback.Engine;

/// <summary> State of one segment of one rendition. </summary>
public enum SegmentState : byte
{
    /// <summary> Not produced and nobody is producing it. </summary>
    Missing,

    /// <summary> A job (queued or running) has claimed it. </summary>
    Claimed,

    /// <summary> The file is in the cache. </summary>
    Ready,
}

/// <summary> How a segment or init request ended. </summary>
public enum SegmentWaitOutcome
{
    /// <summary> The file is ready (and opened for the caller). </summary>
    Ready,

    /// <summary> Not ready within the wait timeout (answer <c>503 capacity</c> + <c>Retry-After</c>). </summary>
    Timeout,

    /// <summary> Production failed repeatedly; retried after a short cooldown (answer <c>503</c> + <c>Retry-After</c>). </summary>
    Failed,

    /// <summary> The stream set was closed (session ended). </summary>
    Closed,

    /// <summary>
    ///     The rendition can never be produced — its burn-in subtitle cannot be burned in (answer
    ///     <c>422 subtitle_burnin_unavailable</c>, no retry).
    /// </summary>
    Unavailable,
}

/// <summary> A request waiting for a segment (or for the init when <see cref="Index"/> is −1). </summary>
internal sealed class SegmentWaiter
{
    public SegmentWaiter(PlaybackStreamSet set, RenditionState rendition, int index, double requestedAt, bool inWindow, bool sequential = false)
    {
        Set         = set;
        Rendition   = rendition;
        Index       = index;
        RequestedAt = requestedAt;
        InWindow    = inWindow;
        Sequential  = sequential;
    }

    public PlaybackStreamSet Set { get; }
    public RenditionState Rendition { get; }
    public int Index { get; }
    public double RequestedAt { get; }
    /// <summary> Whether the segment lay in the set's window (re-evaluated when an implicit seek moves the window). </summary>
    public bool InWindow { get; set; }

    /// <summary> Whether the request followed the set's previous request of its kind (buffering ahead): never a seek. </summary>
    public bool Sequential { get; }
    public string? Error { get; set; }

    /// <summary>
    ///     The <c>503 capacity</c> reason the waiter was completed with (null: none) — set by whoever completes it,
    ///     so its answer does not depend on the rendition's state a moment later (an index scan that finished meanwhile).
    /// </summary>
    public string? Reason { get; set; }
    public TaskCompletionSource<SegmentWaitOutcome> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary> Scheduling deadline: when it was asked for (in window), or last (outside every window: lowest priority). </summary>
    public double Deadline => InWindow ? RequestedAt : double.MaxValue / 4;
}

/// <summary>
///     The registry record of one rendition: per-segment state (<see cref="SegmentState"/>), the job that claimed each
///     segment, waiters, failure bookkeeping and the init. Shared by every stream set that opened the same rendition key.
///     All members are guarded by the scheduler's lock.
/// </summary>
internal sealed class RenditionState
{
    public RenditionState(RenditionDescriptor descriptor, string directory)
    {
        Descriptor     = descriptor;
        Directory      = directory;
        DirectoryName  = Path.GetFileName(directory);
        var count      = descriptor.Count;
        States         = new SegmentState[count];
        Claims         = new PlaybackJob?[count];
        Failures       = new int[count];
        RetryNotBefore = new double[count];
        FailedUntil    = new double[count];
        SegmentInit    = new string?[count];
        SegmentProducer = new string?[count];
        RemoteRetries  = new int[count];
        SeekPlan       = descriptor.Plan;
    }

    /// <summary>
    ///     The plan this rendition's producers seek by — its own, or the same boundaries with the keyframe
    ///     index's seek points once they are known (a session created before the file's packet scan; <see cref="SegmentPlan.SeekFrom"/>
    ///     is not in the key, the frames are the same).
    /// </summary>
    public SegmentPlan SeekPlan { get; set; }

    /// <summary>
    ///     Reads the file's keyframe index (the session layer's packet scan), for a rendition whose plan has
    ///     no seek points; null when none was given (or it was used).
    /// </summary>
    public Func<CancellationToken, Task<Keyframes.KeyframeIndex?>>? IndexScan { get; set; }

    /// <summary> Until when (scheduler clock) the rendition waits for that scan: its requests answer "preparing". </summary>
    public double AwaitingIndexUntil { get; set; }

    /// <summary> The scan was asked for once (it is never asked again for this rendition). </summary>
    public bool IndexAsked { get; set; }

    /// <summary>
    ///     Consecutive "keeps failing" pauses without a produced segment; each doubles the next pause (up to
    ///     <see cref="PlaybackEngineOptions.MaxFailureCooldown"/>). Reset when a segment is Ready.
    /// </summary>
    public int BrokenEpisodes { get; set; }

    public RenditionDescriptor Descriptor { get; }
    public string Key => Descriptor.Key;
    public string Directory { get; }
    public string DirectoryName { get; }
    public int Count => States.Length;

    public SegmentState[] States { get; }
    public PlaybackJob?[] Claims { get; }
    public int[] Failures { get; }
    public double[] RetryNotBefore { get; }
    public double[] FailedUntil { get; }

    /// <summary> Times each segment was produced again elsewhere after its remote producer failed (reset when it is Ready). </summary>
    public int[] RemoteRetries { get; }
    public string? LastError { get; set; }

    /// <summary> Failures since this rendition last produced a segment (any segment). </summary>
    public int ConsecutiveFailures { get; set; }

    /// <summary> The whole rendition is failing (a broken source): no production until then (scheduler clock). </summary>
    public double BrokenUntil { get; set; }

    /// <summary>
    ///     <see cref="BrokenUntil"/> was set because no encoder of the cluster could take its chunk (scheduler
    ///     clock): its failed waits name <c>no_encoder</c> until then.
    /// </summary>
    public double NoEncoderUntil { get; set; }

    /// <summary>
    ///     Set when the rendition can never be produced (its burn-in subtitle cannot be burned in);
    ///     with <see cref="BrokenUntil"/> at its maximum, every wait answers <see cref="SegmentWaitOutcome.Unavailable"/>.
    /// </summary>
    public bool Unavailable { get; set; }

    /// <summary> Whether a client was ever given a file of this rendition (its init or a segment). </summary>
    public bool Served { get; set; }

    /// <summary> Whether an incompatible cached init was already dropped once. </summary>
    public bool InitHealed { get; set; }

    public Dictionary<int, List<SegmentWaiter>> Waiters { get; } = [];
    public List<SegmentWaiter> InitWaiters { get; } = [];
    public bool InitReady { get; set; }
    public Fmp4Track? InitTrack { get; set; }

    /// <summary>
    ///     Per-segment-init renditions (<see cref="RenditionDescriptor.PerSegmentInit"/>): the content hash of the producer
    ///     init of each Ready segment (null = the rendition's <c>init.mp4</c>), and of <c>init.mp4</c> itself.
    /// </summary>
    public string?[] SegmentInit { get; }

    /// <summary> Content hash of <c>init.mp4</c> (per-segment-init renditions). </summary>
    public string? PrimaryInit { get; set; }

    /// <summary>
    ///     Who wrote each Ready segment while this rendition was open — <c>local</c> or a node's opaque label
    ///     (<see cref="ChunkPlacement.Label"/>); null when it came from the cache (in memory only, never persisted).
    /// </summary>
    public string?[] SegmentProducer { get; }

    private readonly HashSet<int> _logged = [];
    private bool _logUnknown;

    /// <summary>
    ///     What this rendition's <see cref="ProducerInitLog"/> says now — the segments whose last line names an
    ///     init (<paramref name="logged"/>), or that it could not be read (<paramref name="unknown"/>: every segment may have one).
    /// </summary>
    public void SeedProducerLog(IEnumerable<int> logged, bool unknown)
    {
        lock (_logged)
        {
            _logged.UnionWith(logged);
            _logUnknown |= unknown;
        }
    }

    /// <summary>
    ///     Whether segment <paramref name="n"/> may have a producer-log line (it was produced before and then
    ///     evicted or deleted): its new file then needs a tombstone in the log first, or a restart could pair the new bytes with
    ///     the old producer's init. Called off the scheduler's lock by the segment's writer.
    /// </summary>
    public bool NeedsProducerTombstone(int n)
    {
        lock (_logged) return _logUnknown || _logged.Contains(n);
    }

    /// <summary> Records that segment <paramref name="n"/>'s last producer-log line now names an init (<paramref name="line"/>) or is a tombstone. </summary>
    public void ProducerLogged(int n, bool line)
    {
        lock (_logged)
        {
            if (line) _logged.Add(n);
            else _logged.Remove(n);
        }
    }

    /// <summary>
    ///     After a multi-segment transcode chunk of this rendition missed a forced IDR, its chunks cover one segment each
    ///     (the encoder is self-tested too).
    /// </summary>
    public bool SingleSegmentChunks { get; set; }

    /// <summary> Stream sets that opened this rendition. </summary>
    public int OpenCount { get; set; }

    /// <summary> Jobs (queued or running) producing this rendition. </summary>
    public HashSet<PlaybackJob> Jobs { get; } = [];

    public int ReadyCount
    {
        get
        {
            var ready = 0;
            foreach (var s in States) if (s == SegmentState.Ready) ready++;
            return ready;
        }
    }

    /// <summary> Whether new production of segment <paramref name="n"/> must wait (cooldown or retry delay). </summary>
    public bool IsBlocked(int n, double now) => BrokenUntil > now || FailedUntil[n] > now || RetryNotBefore[n] > now;

    /// <summary> Missing → Claimed(job). </summary>
    public bool TryClaim(int n, PlaybackJob job)
    {
        if (States[n] != SegmentState.Missing) return false;
        States[n] = SegmentState.Claimed;
        Claims[n] = job;
        return true;
    }

    /// <summary> Claimed(job) → Missing. </summary>
    public bool Release(int n, PlaybackJob job)
    {
        if (States[n] != SegmentState.Claimed || !ReferenceEquals(Claims[n], job)) return false;
        States[n] = SegmentState.Missing;
        Claims[n] = null;
        return true;
    }

    /// <summary> → Ready; completes the segment's waiters. </summary>
    public void MarkReady(int n)
    {
        ConsecutiveFailures = 0;
        BrokenEpisodes = 0;
        States[n]      = SegmentState.Ready;
        Claims[n]      = null;
        Failures[n]    = 0;
        RetryNotBefore[n] = 0;
        FailedUntil[n] = 0;
        Complete(n, SegmentWaitOutcome.Ready, null);
    }

    /// <summary> Ready → Missing (evicted or vanished). </summary>
    public void MarkMissing(int n)
    {
        if (States[n] != SegmentState.Ready) return;
        States[n] = SegmentState.Missing;
        SegmentProducer[n] = null;
    }

    public void AddWaiter(SegmentWaiter waiter)
    {
        if (waiter.Index < 0)
        {
            InitWaiters.Add(waiter);
            return;
        }
        if (!Waiters.TryGetValue(waiter.Index, out var list)) Waiters[waiter.Index] = list = [];
        list.Add(waiter);
    }

    public void RemoveWaiter(SegmentWaiter waiter)
    {
        if (waiter.Index < 0)
        {
            InitWaiters.Remove(waiter);
            return;
        }
        if (Waiters.TryGetValue(waiter.Index, out var list) && list.Remove(waiter) && list.Count == 0) Waiters.Remove(waiter.Index);
    }

    /// <summary> Completes and removes the waiters of segment <paramref name="n"/> (with a capacity <paramref name="reason"/>). </summary>
    public void Complete(int n, SegmentWaitOutcome outcome, string? error, string? reason = null)
    {
        if (!Waiters.Remove(n, out var list)) return;
        foreach (var waiter in list)
        {
            waiter.Error  = error;
            waiter.Reason = reason;
            waiter.Completion.TrySetResult(outcome);
        }
    }

    /// <summary> Completes and removes the init waiters (with a capacity <paramref name="reason"/>). </summary>
    public void CompleteInit(SegmentWaitOutcome outcome, string? error, string? reason = null)
    {
        foreach (var waiter in InitWaiters)
        {
            waiter.Error  = error;
            waiter.Reason = reason;
            waiter.Completion.TrySetResult(outcome);
        }
        InitWaiters.Clear();
    }

    /// <summary> Number of waiters (segments and init). </summary>
    public int WaiterCount
    {
        get
        {
            var count = InitWaiters.Count;
            foreach (var list in Waiters.Values) count += list.Count;
            return count;
        }
    }
}

/// <summary> Lifecycle of a job. </summary>
internal enum JobStatus
{
    Queued,
    Running,
    Finished,
}

/// <summary> One unit of production: a transcode chunk or a continuous run (plus an optional second output). </summary>
internal sealed class PlaybackJob
{
    public required string Id { get; init; }
    public required ChunkWork Work { get; set; }
    public required RenditionState Primary { get; init; }
    public RenditionState? Secondary { get; set; }
    public PlaybackStreamSet? Origin { get; init; }

    public JobStatus Status { get; set; } = JobStatus.Queued;
    public int PrimaryNext { get; set; }
    public int SecondaryNext { get; set; }
    public bool PrimaryDetached { get; set; }
    public bool SecondaryDetached { get; set; }
    public bool Urgent { get; init; }
    public bool InitOnly { get; set; }

    /// <summary>
    ///     Encode-ahead of the rung below a session's active one (<see cref="SchedulerLimits.LowerRungAhead"/>): the latest
    ///     deadline of all, stopped whenever a transcode job waits for a slot or the rung stops being the one below.
    /// </summary>
    public bool LowPriority { get; init; }

    /// <summary> Content hash of the init this job's producer wrote (per-segment-init renditions); null = <c>init.mp4</c>. </summary>
    public string? ProducerInit { get; set; }

    /// <summary> A chunk that gave up its claims from this segment on stops when it reaches it. </summary>
    public int? SplitAt { get; set; }

    /// <summary>
    ///     A transcode chunk run on to the plan's end and paced at its viewers' window end like a copy run
    ///     (<see cref="PlaybackEngineOptions.SequentialLeadSeconds"/>): its start decodes a long lead from the keyframe it seeks to,
    ///     which a run pays once and 30 s chunks pay again each. Made on this host (a chunk placed on a node stays bounded).
    /// </summary>
    public bool Sequential { get; set; }

    /// <summary>
    ///     Playback time the producer has decoded to before its first segment (its decode-progress reports),
    ///     null before the first report; with <see cref="DecodeFirstAt"/>/<see cref="DecodeFirstPosition"/> its decode speed.
    /// </summary>
    public double? DecodedTo { get; set; }

    /// <summary> When (scheduler clock) and where (playback time) the first decode-progress report came. </summary>
    public double DecodeFirstAt { get; set; }

    /// <inheritdoc cref="DecodeFirstAt"/>
    public double DecodeFirstPosition { get; set; }

    /// <summary>
    ///     Media seconds decoded per wall second during the lead (null until two reports 0.5 s apart), over its recent reports
    ///     (<see cref="DecodeSamples"/>), so it follows a change of speed — another lead decode that ends, a host that gets busy —
    ///     instead of averaging the whole lead.
    /// </summary>
    public double? DecodeRate { get; set; }

    /// <summary> When (scheduler clock) its decode position last advanced (null before the first report). </summary>
    public double? DecodeReportAt { get; set; }

    /// <summary> Its recent advancing decode reports (scheduler clock, playback time), oldest first; bounded. </summary>
    public Queue<(double At, double Position)> DecodeSamples { get; } = new();

    /// <summary>
    ///     Its speed window was restarted (another lead on the host started or ended) and has not measured since — no estimate
    ///     until it spans half a second (<see cref="DecodeRate"/>, the old share's speed, still weighs a split); the whole lead's average
    ///     does not stand in either.
    /// </summary>
    public bool DecodeRestarted { get; set; }

    /// <summary> Why the stall check stopped it (the allowance it applied), for the failure's message. </summary>
    public string? StallMessage { get; set; }

    /// <summary> The last time (scheduler clock) a session needed this job's segments. </summary>
    public double LastDemandAt { get; set; }

    /// <summary>
    ///     A request waited for one of its segments (only such a run is kept by the lead grace), or its client polled one, or asked
    ///     for its rendition at all while it ran — a quality played from segments that were ready before they were asked for is
    ///     asked for too.
    /// </summary>
    public bool Requested { get; set; }

    /// <summary> Kept only by the lead grace once (counted once). </summary>
    public bool GraceCounted { get; set; }

    /// <summary>
    ///     Kept only by the lead grace now (nobody fetches it): it uses spare capacity only and is the first
    ///     victim of a chunk someone needs (a primed or left quality never holds a slot against the one played).
    /// </summary>
    public bool GraceOnly { get; set; }

    /// <summary>
    ///     The init this chunk wrote while it seeks a preroll without an index, not counted until the chunk
    ///     writes a segment against it (a chunk that finds no frame writes an init of an encoder that never saw one).
    /// </summary>
    public (Fmp4Track? Track, string Path, long Bytes)? PendingInit { get; set; }

    /// <summary> Its placement's slot is given back while it waits paced in its sink. </summary>
    public bool Idle { get; set; }

    /// <summary> Since when placement has found no producer at all for this queued chunk (scheduler clock). </summary>
    public double? UnplaceableSince { get; set; }

    /// <summary> This (urgent) job already asked a running encode-ahead chunk to make room. </summary>
    public bool PreemptionRequested { get; set; }

    /// <summary> The chunk this job's preemption stopped (still <c>Running</c> while it is stopping); null once this job started. </summary>
    public PlaybackJob? PreemptionVictim { get; set; }

    public double CreatedAt { get; init; }
    public double StartedAt { get; set; }

    /// <summary> The device's load integral when the job started (for time-weighted sharing). </summary>
    public double DeviceLoadAtStart { get; set; }
    public double LastProgressAt { get; set; }

    /// <summary>
    ///     When (scheduler clock) its executor sent the work to its producer (<see cref="Fmp4.ISegmentSink.Dispatched"/>); null before. A node
    ///     chunk is judged silent only from then on: the master's own preparation is not the node's time.
    /// </summary>
    public double? DispatchedAt { get; set; }

    /// <summary> A segment of its is being written now (a node's body is being read): it is delivering, never silent. </summary>
    public bool Ingesting { get; set; }

    /// <summary>
    ///     When (scheduler clock) its last segment was delivered — written, skipped, or its write given up — so the time a node's body took to
    ///     read never counts as silence (<see cref="LastProgressAt"/> is stamped when the write begins).
    /// </summary>
    public double DeliveredAt { get; set; }

    /// <summary> The scheduler gave it up (a viewer needed its next file now and its node delivered nothing): asked once. </summary>
    public bool GiveUpRequested { get; set; }

    public bool BlockedInSink { get; set; }
    public double BlockedSince { get; set; }
    public double? FirstSegmentAt { get; set; }
    public int Written { get; set; }
    public int Discarded { get; set; }

    public string? StopReason { get; set; }
    public bool StopIsFailure { get; set; }
    public CancellationTokenSource Cancellation { get; } = new();
    public Task? Execution { get; set; }

    public bool Continuous => Primary.Descriptor.IsContinuous;
    public bool IsTranscode => Primary.Descriptor.Kind == RenditionKind.VideoTranscode;

    public int NextOf(RenditionState rendition) => ReferenceEquals(rendition, Primary) ? PrimaryNext : SecondaryNext;
    public bool DetachedOf(RenditionState rendition) => ReferenceEquals(rendition, Primary) ? PrimaryDetached : SecondaryDetached;
}

/// <summary>
///     The segment registry: every open rendition's <see cref="RenditionState"/>, keyed by the full cache
///     key. A rendition is created on first open — segments already in the cache are Ready at once — and dropped when no
///     stream set has it open and no job produces it any more (its files stay in the cache). Guarded by the scheduler's
///     lock.
/// </summary>
internal sealed class SegmentRegistry
{
    private readonly Dictionary<string, RenditionState> _byKey = new(StringComparer.Ordinal);
    private readonly Dictionary<string, RenditionState> _byDirectory = new(StringComparer.Ordinal);

    /// <summary> Open renditions. </summary>
    public IEnumerable<RenditionState> All => _byKey.Values;

    /// <summary> Number of open renditions. </summary>
    public int Count => _byKey.Count;

    /// <summary> The rendition of <paramref name="descriptor"/>, created from the cache's contents when new. </summary>
    /// <param name="descriptor"> The rendition. </param>
    /// <param name="cache"> The transcode cache. </param>
    /// <param name="producers">
    ///     A per-segment-init rendition's persisted segment → producer-init map (<see cref="ProducerInitLog"/>, read off the
    ///     scheduler's lock), or null when it has none.
    /// </param>
    public RenditionState GetOrAdd(RenditionDescriptor descriptor, TranscodeCache cache, ProducerInitSnapshot? producers = null)
    {
        if (_byKey.TryGetValue(descriptor.Key, out var existing)) return existing;
        var state = new RenditionState(descriptor, cache.RenditionDirectory(descriptor.Key));
        if (descriptor.PerSegmentInit)
            state.SeedProducerLog(producers?.Segments?.Keys ?? [], producers?.Unreadable ?? true);
        if (descriptor.PerSegmentInit && producers?.Segments is { } map)
        {
            // The segment → producer-init map written after each segment's rename. A segment is Ready only
            // when its line names an init that is still cached (init.mp4 by its content hash, or init-{hash}.mp4); a segment
            // without a line (a crash between its rename and the append) is produced again — never served with a wrong init.
            var primary = cache.HasInit(descriptor.Key) ? producers.PrimaryHash : null;
            foreach (var n in cache.SegmentsOf(descriptor.Key))
            {
                if (n < 0 || n >= state.Count || !map.TryGetValue(n, out var hash)) continue;
                if (hash == primary) state.States[n] = SegmentState.Ready;
                else if (cache.HasProducerInit(descriptor.Key, hash))
                {
                    state.States[n]      = SegmentState.Ready;
                    state.SegmentInit[n] = hash;
                }
            }
            state.PrimaryInit = primary;
        }
        // A per-segment-init rendition without a map whose cached segments came from several producers cannot tell which init
        // each one needs: those are produced again.
        else if (!descriptor.PerSegmentInit || !cache.HasProducerInits(descriptor.Key))
            foreach (var n in cache.SegmentsOf(descriptor.Key))
                if (n >= 0 && n < state.Count) state.States[n] = SegmentState.Ready;
        state.InitReady = cache.HasInit(descriptor.Key);
        _byKey[descriptor.Key] = state;
        _byDirectory[state.DirectoryName] = state;
        return state;
    }

    /// <summary> The open rendition stored in directory <paramref name="directoryName"/>, if any. </summary>
    /// <param name="directoryName"> <see cref="TranscodeCache.DirectoryName"/> of its key. </param>
    public RenditionState? ByDirectory(string directoryName) => _byDirectory.GetValueOrDefault(directoryName);

    /// <summary> Drops <paramref name="state"/> when nothing has it open and nothing produces it. </summary>
    /// <param name="state"> The rendition. </param>
    public void RemoveIfUnused(RenditionState state)
    {
        if (state.OpenCount > 0 || state.Jobs.Count > 0) return;
        if (_byKey.TryGetValue(state.Key, out var current) && ReferenceEquals(current, state))
        {
            _byKey.Remove(state.Key);
            _byDirectory.Remove(state.DirectoryName);
        }
    }
}

/// <summary> A per-segment-init rendition's persisted producer map as read from its directory. </summary>
/// <param name="Segments"> Segment → the content hash of the init it was written against (last line wins; a tombstone removes it). </param>
/// <param name="PrimaryHash"> <c>PlaybackScheduler.ContentHash</c> of the cached <c>init.mp4</c>, or null when there is none. </param>
/// <param name="Unreadable"> A log exists but could not be read (too large, an I/O error). </param>
internal sealed record ProducerInitSnapshot(IReadOnlyDictionary<int, string>? Segments, string? PrimaryHash, bool Unreadable = false);

/// <summary>
///     The append-only segment → producer-init log of a per-segment-init rendition: one line
///     <c>"{n} {hash16}"</c> in <c>producers.txt</c>, appended and flushed after segment n's atomic rename, so the mapping
///     survives a restart. Read once when the rendition is opened (off the scheduler's lock); the last line of a segment wins.
///     A segment produced again after its file was removed (evicted, deleted) first appends a <b>tombstone</b>
///     <c>"{n} -"</c>, flushed to disk, <b>before</b> its new file is renamed into place — so until its new line lands (or if
///     it never does) the segment reads as Missing after a restart, never as the old producer's. Not a cache entry: never
///     indexed or evicted — it goes with its rendition directory.
/// </summary>
internal static class ProducerInitLog
{
    /// <summary> File name inside the rendition directory. </summary>
    public const string FileName = "producers.txt";

    /// <summary> Longest log read (a longer one is unreadable: a rendition has at most 100 000 segments, re-productions add lines). </summary>
    private const long MaxBytes = 16L << 20;

    /// <summary> The hash text of a tombstone line. </summary>
    public const string Tombstone = "-";

    /// <summary> Test seam: makes <see cref="Append"/> fail for a (directory, segment). </summary>
    internal static Func<string, int, bool>? FailAppend { get; set; }

    private static readonly object[] Gates = Enumerable.Range(0, 64).Select(_ => new object()).ToArray();

    /// <summary> Reads the map and the primary init's hash of a rendition directory (no I/O errors escape). </summary>
    /// <param name="directory"> The rendition directory. </param>
    public static ProducerInitSnapshot Read(string directory)
    {
        Dictionary<int, string>? map = null;
        string? primary = null;
        var unreadable = false;
        try
        {
            var path = Path.Combine(directory, FileName);
            var info = new FileInfo(path);
            if (info.Exists && info.Length > MaxBytes) unreadable = true;
            else if (info.Exists)
            {
                map = [];
                foreach (var line in File.ReadLines(path))
                {
                    var space = line.IndexOf(' ');
                    if (space <= 0) continue;
                    if (!int.TryParse(line.AsSpan(0, space), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var n) || n < 0) continue;
                    var hash = line[(space + 1)..];
                    if (hash == Tombstone)
                    {
                        map.Remove(n);                             // re-produced since: Missing until its new line
                        continue;
                    }
                    if (hash.Length != 16 || !hash.All(char.IsAsciiHexDigitLower)) continue;
                    map[n] = hash;
                }
            }
            var init = Path.Combine(directory, "init.mp4");
            if (File.Exists(init)) primary = PlaybackScheduler.ContentHash(File.ReadAllBytes(init));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            map = null;                                            // unreadable: as without a map (mixed segments are produced again)
            unreadable = true;
        }
        return new ProducerInitSnapshot(map, primary, unreadable);
    }

    /// <summary> Appends <c>"{n} {hash}"</c> (callers swallow I/O errors: the segment is then re-produced after a restart). </summary>
    /// <param name="directory"> The rendition directory. </param>
    /// <param name="n"> Segment index. </param>
    /// <param name="hash"> 16 lower-case hex characters. </param>
    public static void Append(string directory, int n, string hash)
    {
        if (FailAppend?.Invoke(directory, n) == true) throw new IOException("synthetic producer-log append failure");
        var path = Path.Combine(directory, FileName);
        lock (Gates[(StringComparer.Ordinal.GetHashCode(directory) & int.MaxValue) % Gates.Length])
        {
            using var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read | FileShare.Delete, 256, FileOptions.None);
            var bytes = System.Text.Encoding.ASCII.GetBytes(n.ToString(System.Globalization.CultureInfo.InvariantCulture) + " " + hash + "\n");
            stream.Write(bytes);
            // Not fsynced: correctness never depends on it — a line lost to a power cut makes its segment Missing, and a line
            // that outlives its segment or init file finds them gone on the reseed (Missing as well).
            stream.Flush();
        }
    }

    /// <summary>
    ///     Appends the tombstone <c>"{n} -"</c> and flushes it to disk (fsync) — it must be durable before segment
    ///     n's new file is renamed into place. Throws on an I/O error: the segment is then not written (it is produced again).
    /// </summary>
    /// <param name="directory"> The rendition directory. </param>
    /// <param name="n"> Segment index. </param>
    public static void WriteTombstone(string directory, int n)
    {
        var path = Path.Combine(directory, FileName);
        lock (Gates[(StringComparer.Ordinal.GetHashCode(directory) & int.MaxValue) % Gates.Length])
        {
            using var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read | FileShare.Delete, 256, FileOptions.None);
            stream.Write(System.Text.Encoding.ASCII.GetBytes(n.ToString(System.Globalization.CultureInfo.InvariantCulture) + " " + Tombstone + "\n"));
            stream.Flush(flushToDisk: true);
        }
    }
}
