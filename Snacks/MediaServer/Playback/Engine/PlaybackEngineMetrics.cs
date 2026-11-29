using Snacks.MediaServer.Playback.Fmp4;

namespace Snacks.MediaServer.Playback.Engine;

/******************************************************************
 *  Request results
 ******************************************************************/

/// <summary>
///     The additive <c>reason</c> of a <c>503 capacity</c> answer, one vocabulary for session create and for segment and init
///     requests. Players that do not know it keep retrying after <c>Retry-After</c>.
/// </summary>
public static class CapacityReasons
{
    /// <summary> Every producer that could serve it is occupied (or this server already runs as many sessions as it can): retry. </summary>
    public const string Busy = "busy";

    /// <summary>
    ///     No encoder that can make this quality is online now (every capable cluster node is offline, cooling down or excluded,
    ///     none is self-testing, and this server does not encode playback itself): a player steps down to a quality another encoder
    ///     makes, or to the original, instead of waiting.
    /// </summary>
    public const string NoEncoder = "no_encoder";

    /// <summary>
    ///     The segment is being prepared — its producer decodes the source from the nearest keyframe,
    ///     minutes before it (a film with one keyframe, GOPs of minutes), or the file's keyframe index is being read first. It will
    ///     come without anything else changing: a player waits <c>Retry-After</c> (the <c>X-Snacks-Ready-In</c> header, when sent, is
    ///     the server's estimate in seconds) on the same quality instead of stepping down — a lower quality decodes the same source
    ///     from the same keyframe.
    /// </summary>
    public const string Preparing = "preparing";
}

/// <summary>
///     The answer to a segment or init request: the opened file (the caller serves and disposes it) or why there is
///     none. Map <see cref="SegmentWaitOutcome.Timeout"/> and <see cref="SegmentWaitOutcome.Failed"/> to
///     <c>503 capacity</c> + <c>Retry-After</c> (never 404/410 while the session lives) and
///     <see cref="SegmentWaitOutcome.Closed"/> to <c>410 session_expired</c>.
/// </summary>
public sealed class PlaybackFileResult : IDisposable
{
    private PlaybackFileResult(SegmentWaitOutcome outcome, FileStream? stream, Fmp4Track? track, string? error, TimeSpan retryAfter,
                               string? reason = null, string? producer = null)
    {
        Outcome    = outcome;
        Stream     = stream;
        Track      = track;
        Error      = error;
        RetryAfter = retryAfter;
        Reason     = reason;
        Producer   = producer;
    }

    /// <summary> Ready, timeout, failed or closed. </summary>
    public SegmentWaitOutcome Outcome { get; }

    /// <summary> The file opened for reading (Ready only; shared read + delete, so eviction never blocks it). </summary>
    public FileStream? Stream { get; }

    /// <summary> Length of <see cref="Stream"/> in bytes. </summary>
    public long Length => Stream?.Length ?? 0;

    /// <summary> For an init: its parsed track (codec string for the master playlist, size, timescale). </summary>
    public Fmp4Track? Track { get; }

    /// <summary> Why production failed (Failed only; diagnostics, never sent to players verbatim). </summary>
    public string? Error { get; }

    /// <summary> Suggested <c>Retry-After</c> for Timeout and Failed. </summary>
    public TimeSpan RetryAfter { get; }

    /// <summary>
    ///     Why a Timeout or Failed answer has no file, as the <c>503 capacity</c> body's additive <c>reason</c>
    ///     names it — <see cref="CapacityReasons.Busy"/> (every producer is occupied: retry), <see cref="CapacityReasons.NoEncoder"/>
    ///     (no encoder that can make this rendition is online now) — or null (a production failure).
    /// </summary>
    public string? Reason { get; }

    /// <summary>
    ///     With <see cref="CapacityReasons.Preparing"/>, the server's estimate of the seconds until the
    ///     segment is ready (from its producer's decode progress); null when it has none.
    /// </summary>
    public double? ReadyInSeconds { get; init; }

    /// <summary>
    ///     Who produced a Ready segment — <c>local</c> or a node's opaque label (<c>node-xxxxxxxx</c>, as <c>transcode.nodes</c>
    ///     names it). Every segment this engine wrote names its producer, copied video and audio segments too (always <c>local</c>:
    ///     copy and audio runs never run on a node); null only when not known (a segment found in the cache after a restart) and
    ///     for inits (<c>init/{n}</c> names segment n's).
    ///     Sent as <c>X-Snacks-Producer</c>.
    /// </summary>
    public string? Producer { get; }

    internal static PlaybackFileResult Ready(FileStream stream, Fmp4Track? track, string? producer = null)
        => new(SegmentWaitOutcome.Ready, stream, track, null, TimeSpan.Zero, producer: producer);
    internal static PlaybackFileResult Timeout(TimeSpan retryAfter) => new(SegmentWaitOutcome.Timeout, null, null, null, retryAfter, CapacityReasons.Busy);

    /// <summary> Not ready yet because its producer decodes a long lead or the keyframe index is read first. </summary>
    internal static PlaybackFileResult Preparing(TimeSpan retryAfter, double? readyIn)
        => new(SegmentWaitOutcome.Timeout, null, null, null, retryAfter, CapacityReasons.Preparing) { ReadyInSeconds = readyIn };
    internal static PlaybackFileResult Failed(string? error, TimeSpan retryAfter, string? reason = null) => new(SegmentWaitOutcome.Failed, null, null, error, retryAfter, reason);
    internal static PlaybackFileResult Closed() => new(SegmentWaitOutcome.Closed, null, null, null, TimeSpan.Zero);
    internal static PlaybackFileResult Unavailable(string? error) => new(SegmentWaitOutcome.Unavailable, null, null, error, TimeSpan.Zero);

    /// <summary>
    ///     A request that waited for <paramref name="answer"/>'s file (the init of segment n waits for its segment) answered as
    ///     that wait was — the same outcome, <c>Retry-After</c>, reason and estimate; a reasonless timeout here would answer
    ///     <c>init/{n}.mp4</c> <c>busy</c> while its segment was <c>preparing</c>.
    /// </summary>
    /// <param name="answer"> The other wait's answer (not Ready; its file, if any, is not taken over). </param>
    internal static PlaybackFileResult AnsweredAs(PlaybackFileResult answer) => answer.Outcome switch
    {
        SegmentWaitOutcome.Ready       => throw new ArgumentException("A Ready answer carries its own file.", nameof(answer)),
        SegmentWaitOutcome.Closed      => Closed(),
        SegmentWaitOutcome.Unavailable => Unavailable(answer.Error),
        _                              => new(answer.Outcome, null, null, answer.Error, answer.RetryAfter, answer.Reason) { ReadyInSeconds = answer.ReadyInSeconds },
    };

    /// <inheritdoc/>
    public void Dispose() => Stream?.Dispose();
}

/// <summary>
///     How soon a new session's first transcoded segment could be ready. The session layer answers
///     <c>503 capacity</c> when <see cref="EstimatedFirstSegmentSeconds"/> cannot meet the first-segment deadline
///     (the segment wait timeout).
/// </summary>
/// <param name="TranscodeSlots"> Transcode chunks that may run at once. </param>
/// <param name="RunningTranscodes"> Transcode chunks running. </param>
/// <param name="QueuedTranscodes"> Transcode chunks waiting for a slot. </param>
/// <param name="EstimatedFirstSegmentSeconds"> Queue wait (in measured chunk times) + measured first-segment time. </param>
public sealed record PlaybackAdmission(int TranscodeSlots, int RunningTranscodes, int QueuedTranscodes, double EstimatedFirstSegmentSeconds)
{
    /// <summary> Whether a first segment is plausible within <paramref name="deadline"/>. </summary>
    /// <param name="deadline"> The first-segment deadline. </param>
    public bool CanMeet(TimeSpan deadline) => EstimatedFirstSegmentSeconds <= deadline.TotalSeconds;

    /// <summary>
    ///     The copy and audio processes the open sessions need (one per distinct active continuous rendition, a
    ///     single-demux pair once), whether or not they are running at this moment.
    /// </summary>
    public int ResidentDemand { get; init; }

    /// <summary> Copy and audio processes that may be alive at once (<c>PlaybackLocalMaxResidentRuns</c>). </summary>
    public int ResidentSlots { get; init; } = int.MaxValue;

    /// <summary>
    ///     Whether a new session whose playback needs <paramref name="runs"/> continuous runs (a Direct Stream
    ///     video copy with its audio: one single-demux run on Linux and macOS, two on Windows; a transcoded session's audio: one)
    ///     fits beside the open sessions' runs — else session create answers <c>503 capacity</c> <c>reason: "busy"</c> instead of
    ///     admitting a viewer whose segments would wait for another session to end.
    /// </summary>
    /// <param name="runs"> The new session's continuous runs. </param>
    public bool CanStartRuns(int runs) => runs <= 0 || (long)ResidentDemand + runs <= ResidentSlots;

    /// <summary>
    ///     This host's own transcode chunks running now (placed locally; all of them without placement) and its
    ///     playback encode limit (0 while local encoding is off) — the pressure master-side media jobs yield to.
    /// </summary>
    public int LocalRunningTranscodes { get; init; }

    /// <summary> Queued transcode chunks this host could take (local encoding on). </summary>
    public int LocalQueuedTranscodes { get; init; }

    /// <summary> This host's playback encode slots (0 while local encoding is off). </summary>
    public int LocalTranscodeSlots { get; init; }
}

/******************************************************************
 *  Metrics
 ******************************************************************/

/// <summary> One job, as metrics show it. </summary>
/// <param name="Id"> Work id. </param>
/// <param name="Kind"> Rendition kind. </param>
/// <param name="Key"> Rendition key. </param>
/// <param name="SecondaryKey"> Key of the second output (single demux). </param>
/// <param name="Start"> First segment. </param>
/// <param name="End"> Exclusive end. </param>
/// <param name="Status"> <c>queued</c>, <c>running</c>. </param>
/// <param name="Owner"> Session that created it. </param>
/// <param name="Next"> Next segment of the primary output. </param>
/// <param name="Written"> Segments written. </param>
/// <param name="Discarded"> Segments discarded (someone else had them). </param>
/// <param name="Paced"> Whether it waits for demand (continuous runs). </param>
/// <param name="RunningSeconds"> Wall time since start. </param>
/// <param name="FirstSegmentSeconds"> Start → first segment written. </param>
public sealed record PlaybackJobInfo(string Id, RenditionKind Kind, string Key, string? SecondaryKey, int Start, int End, string Status,
                                     string? Owner, int Next, int Written, int Discarded, bool Paced, double RunningSeconds, double? FirstSegmentSeconds)
{
    /// <summary> Where a running transcode chunk runs — <c>local</c> or the node's host name; null while queued and for copy and audio runs. </summary>
    public string? Producer { get; init; }

    /// <summary> The node's cluster id when the chunk runs on a node; null on this host. </summary>
    public string? NodeId { get; init; }

    /// <summary> The device the chunk runs on (<c>apple</c>, <c>cpu</c> …), when known. </summary>
    public string? Device { get; init; }

    /// <summary> The encoder as executed (a node's own encoder for an open rung). </summary>
    public string? Encoder { get; init; }
}

/// <summary>
///     One producer of transcoded segments, engine-wide (admin node mix): this host or a cluster node, per device and
///     encoder — transcode chunks it runs now and segments it wrote since the engine started.
/// </summary>
/// <param name="Producer"> <c>local</c> or the node's host name. </param>
/// <param name="NodeId"> The node's cluster id; null for this host. </param>
/// <param name="Device"> The device (<c>apple</c>, <c>cpu</c> …), when known. </param>
/// <param name="Encoder"> The encoder as executed. </param>
/// <param name="RunningChunks"> Transcode chunks running there now. </param>
/// <param name="Segments"> Transcoded segments it wrote since the engine started. </param>
public sealed record PlaybackProducerInfo(string Producer, string? NodeId, string? Device, string? Encoder, int RunningChunks, long Segments);

/// <summary> One stream set, as metrics show it. </summary>
/// <param name="Id"> Set id. </param>
/// <param name="Owner"> Session id. </param>
/// <param name="Playhead"> Extrapolated playhead (t). </param>
/// <param name="State"> Client state. </param>
/// <param name="ActiveVideo"> Key of the video rendition it fetches. </param>
/// <param name="ActiveAudio"> Key of the audio rendition it fetches. </param>
/// <param name="Jobs"> Jobs it created that are queued or running. </param>
public sealed record PlaybackStreamSetInfo(string Id, string Owner, double Playhead, PlaybackClientState State, string? ActiveVideo, string? ActiveAudio, int Jobs)
{
    /// <summary> The variant id of <see cref="ActiveVideo"/> (<c>orig</c>, <c>1080</c> …); null before any video request. </summary>
    public string? ActiveVideoVariantId { get; init; }

    /// <summary> This set's client poll windows standing now (see <see cref="PlaybackEngineMetrics.PollWindows"/>). </summary>
    public int PollWindows { get; init; }

    /// <summary> A PATCH replaced the set; it answers its last requests for a short grace. </summary>
    public bool Retired { get; init; }

    /// <summary>
    ///     Measured speed of the transcode chunks this set started (media seconds per wall second, EWMA over chunks that wrote
    ///     ≥ 2 segments, as run — shared devices included); null until one finished.
    /// </summary>
    public double? TranscodeSpeed { get; init; }

    /// <summary> Chunks folded into <see cref="TranscodeSpeed"/>. </summary>
    public int TranscodeChunksMeasured { get; init; }

    /// <summary>
    ///     Seconds of the active video rendition ready on this server past <see cref="Playhead"/> without a gap (the
    ///     server-side buffer); null before the client fetched any video.
    /// </summary>
    public double? ReadyAheadSeconds { get; init; }

    /// <summary> The set's transcoded segments per producer, device and encoder, most first (<see cref="PlaybackStreamSet.ProducerMix"/>). </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public IReadOnlyList<PlaybackProducerSegments> Producers { get; init; } = [];
}

/// <summary> Cumulative counters since the engine started. </summary>
public sealed record PlaybackEngineCounterSnapshot
{
    /// <summary> Stream sets opened. </summary>
    public long SetsOpened { get; init; }

    /// <summary> Stream sets closed. </summary>
    public long SetsClosed { get; init; }

    /// <summary> Jobs created. </summary>
    public long JobsCreated { get; init; }

    /// <summary> Transcode chunks started. </summary>
    public long TranscodeJobsStarted { get; init; }

    /// <summary> Copy runs started. </summary>
    public long CopyRunsStarted { get; init; }

    /// <summary> Jobs that completed. </summary>
    public long JobsCompleted { get; init; }

    /// <summary> Jobs stopped on purpose (no demand, joined, idle, closed). </summary>
    public long JobsStopped { get; init; }

    /// <summary> Queued jobs dropped before they ran. </summary>
    public long JobsDropped { get; init; }

    /// <summary> Jobs that failed (re-queued). </summary>
    public long JobsFailed { get; init; }

    /// <summary> Segments written. </summary>
    public long SegmentsProduced { get; init; }

    /// <summary> Requests answered at once from the cache. </summary>
    public long SegmentsImmediate { get; init; }

    /// <summary> Requests answered after waiting for production. </summary>
    public long SegmentsWaited { get; init; }

    /// <summary> Requests that timed out (503). </summary>
    public long WaitTimeouts { get; init; }

    /// <summary> Requests answered "failed" (503). </summary>
    public long WaitFailures { get; init; }

    /// <summary> Files evicted from the cache. </summary>
    public long Evicted { get; init; }

    /// <summary> Transcode chunks that gave up claims to a requested segment far ahead of them. </summary>
    public long ChunksSplit { get; init; }

    /// <summary> Encode-ahead chunks stopped to free a slot for an urgent one. </summary>
    public long Preempted { get; init; }

    /// <summary> Out-of-window requests taken as seeks (<see cref="PlaybackEngineOptions.ImplicitSeekAfterSeconds"/>). </summary>
    public long ImplicitSeeks { get; init; }

    /// <summary> Scheduling passes run (the loop sleeps while nothing time-dependent is open). </summary>
    public long Ticks { get; init; }

    /// <summary>
    ///     Fixed-plan chunks that landed past their boundary and were retried with a doubled seek preroll (a GOP longer
    ///     than the preroll in a timestamp-searched source).
    /// </summary>
    public long SeekPrerollEscalations { get; init; }

    /// <summary>
    ///     Segments a transcode chunk encoded and then discarded because they were already Ready (should stay 0: a chunk
    ///     starts at the first Missing segment).
    /// </summary>
    public long TranscodeSegmentsDiscarded { get; init; }

    /// <summary>
    ///     Remote chunks whose node failed (unreachable, stalled, stopped or refused the chunk) and whose missing
    ///     segments were produced again elsewhere at once, with no failure counted against them.
    /// </summary>
    public long ChunksRequeued { get; init; }

    /// <summary>
    ///     Paced copy and audio runs stopped to make room for a queued one at
    ///     <see cref="PlaybackEngineMetrics.ResidentSlots"/> (the run waiting longest; it restarts at any segment when needed).
    /// </summary>
    public long RunsEvicted { get; init; }

    /// <summary>
    ///     Times a run a viewer waited for was held back by the copy cap, so the runs reading ahead
    ///     paused for it (<see cref="PlaybackEngineOptions.CopyContentionAheadSeconds"/>).
    /// </summary>
    public long CopyContentions { get; init; }

    /// <summary>
    ///     Transcode chunks made sequential runs — started where decoding needed a long lead
    ///     (<see cref="PlaybackEngineOptions.SequentialLeadSeconds"/>), run on to the plan's end and paced at the window end.
    /// </summary>
    public long SequentialRuns { get; init; }

    /// <summary>
    ///     Segment and init requests answered <c>503 capacity</c> <c>reason: "preparing"</c> — their
    ///     producer was decoding a long lead, or the file's keyframe index was being read first.
    /// </summary>
    public long PreparingAnswers { get; init; }

    /// <summary>
    ///     Keyframe index scans asked for because a fixed plan without an index found no frame to start from
    ///     (a one-keyframe recording played before its packet scan); its renditions then seek by the index.
    /// </summary>
    public long IndexScans { get; init; }

    /// <summary>
    ///     Sequential runs kept alive after their rendition stopped being fetched (a quality switch during the
    ///     lead decode), for <see cref="PlaybackEngineOptions.LeadGraceSeconds"/> while their session plays inside their range.
    /// </summary>
    public long LeadGraceKept { get; init; }

    /// <summary>
    ///     Runs kept only by the lead grace that were stopped while still decoding their lead because a producer a
    ///     viewer waits for ran on this host (a first picture never shares the CPU with a quality nobody fetches).
    /// </summary>
    public long LeadGraceYielded { get; init; }

    /// <summary> Client poll windows opened (a capacity answer for a rendition not already polled). </summary>
    public long PollWindowsOpened { get; init; }

    /// <summary> Poll windows a stream set at its cap (64) gave up — the one answered longest ago — for a newer answer. </summary>
    public long PollWindowsEvicted { get; init; }

    /// <summary> <c>preparing</c> answers given at the early mark (the estimate did not fit the rest of the hold). </summary>
    public long EarlyPreparingAnswers { get; init; }

    /// <summary> Requests the session needed now answered at the hold bound (6 s) rather than the 20 s hold's end. </summary>
    public long NeedNowBoundAnswers { get; init; }

    /// <summary>
    ///     Renditions whose transcode chunk no encoder of the cluster could take (every capable producer offline,
    ///     cooling or excluded, none self-testing), answered at once with <c>503 capacity</c> <c>reason: "no_encoder"</c>.
    /// </summary>
    public long NoEncoderFastFails { get; init; }

    /// <summary> Average transcode speed (media seconds per wall second). </summary>
    public double? AverageTranscodeSpeed { get; init; }

    /// <summary> Average wait of waited requests (seconds). </summary>
    public double? AverageWaitSeconds { get; init; }

    /// <summary> Longest wait of a waited request (seconds). </summary>
    public double MaxWaitSeconds { get; init; }

    /// <summary> Average start → first segment of transcode chunks (seconds). </summary>
    public double? AverageTranscodeFirstSegmentSeconds { get; init; }

    /// <summary> Average start → first segment of copy runs (seconds). </summary>
    public double? AverageCopyFirstSegmentSeconds { get; init; }

    /// <summary> Average transcode chunk wall time (seconds). </summary>
    public double? AverageTranscodeJobSeconds { get; init; }
}

/// <summary> A snapshot of the engine (admin "Now playing", diagnostics, tests). </summary>
public sealed record PlaybackEngineMetrics
{
    /// <summary> Open stream sets. </summary>
    public int StreamSets { get; init; }

    /// <summary> Open renditions. </summary>
    public int Renditions { get; init; }

    /// <summary> Transcode slots. </summary>
    public int TranscodeSlots { get; init; }

    /// <summary> Copy runs that may produce at once (<c>PlaybackLocalMaxCopyRuns</c>; paced runs do not count). </summary>
    public int CopySlots { get; init; }

    /// <summary> Copy and audio processes that may be alive at once, paced ones included (<c>PlaybackLocalMaxResidentRuns</c>). </summary>
    public int ResidentSlots { get; init; }

    /// <summary> Transcode chunks running. </summary>
    public int RunningTranscodeJobs { get; init; }

    /// <summary> Copy runs running (paced ones included). </summary>
    public int RunningCopyRuns { get; init; }

    /// <summary> Jobs waiting for a slot. </summary>
    public int QueuedJobs { get; init; }

    /// <summary> Continuous runs waiting for demand. </summary>
    public int PacedRuns { get; init; }

    /// <summary> Requests waiting. </summary>
    public int Waiters { get; init; }

    /// <summary>
    ///     Client poll windows standing now, over every stream set — renditions a client was answered <c>503</c> for and is
    ///     expected back to within that answer's <c>Retry-After</c> and the slack (they count as demanded).
    /// </summary>
    public int PollWindows { get; init; }

    /// <summary> Bytes in the transcode cache. </summary>
    public long CacheBytes { get; init; }

    /// <summary> Cache limit. </summary>
    public long CacheMaxBytes { get; init; }

    /// <summary> Files in the cache. </summary>
    public int CacheFiles { get; init; }

    /// <summary> Cumulative counters. </summary>
    public PlaybackEngineCounterSnapshot Counters { get; init; } = new();

    /// <summary> Queued and running jobs. </summary>
    public IReadOnlyList<PlaybackJobInfo> Jobs { get; init; } = [];

    /// <summary> Open stream sets. </summary>
    public IReadOnlyList<PlaybackStreamSetInfo> Sets { get; init; } = [];

    /// <summary>
    ///     Every producer of transcoded segments since the engine started (this host first, then cluster nodes), with the
    ///     chunks each runs now — the engine-wide node mix. Empty before the first transcode.
    /// </summary>
    public IReadOnlyList<PlaybackProducerInfo> Producers { get; init; } = [];
}

/// <summary> Mutable counters (guarded by the scheduler's lock). </summary>
internal sealed class PlaybackEngineCounters
{
    private double _waitTotal;
    private double _firstTranscodeTotal, _firstCopyTotal, _transcodeJobTotal;
    private long _firstTranscodeCount, _firstCopyCount, _transcodeJobCount;

    public long SetsOpened, SetsClosed, JobsCreated, TranscodeJobsStarted, CopyRunsStarted, JobsCompleted, JobsStopped, JobsDropped, JobsFailed;
    public long SegmentsProduced, SegmentsImmediate, SegmentsWaited, WaitTimeouts, WaitFailures, Evicted, ChunksSplit, Preempted, ImplicitSeeks, Ticks;
    public long SeekPrerollEscalations, TranscodeSegmentsDiscarded, ChunksRequeued, RunsEvicted, NoEncoderFastFails, CopyContentions, SequentialRuns;
    public long PreparingAnswers, IndexScans, LeadGraceKept, LeadGraceYielded;
    public long PollWindowsOpened, PollWindowsEvicted, EarlyPreparingAnswers, NeedNowBoundAnswers;
    public double MaxWait;
    private double _rateTotal;
    private long _rateCount;

    public void RecordTranscodeRate(double mediaSecondsPerSecond)
    {
        _rateTotal += mediaSecondsPerSecond;
        _rateCount++;
    }

    /// <summary> Average transcode speed (media seconds per wall second) of finished chunks. </summary>
    public double? AverageTranscodeRate => _rateCount == 0 ? null : _rateTotal / _rateCount;

    public void JobStarted(bool transcode)
    {
        if (transcode) TranscodeJobsStarted++;
        else CopyRunsStarted++;
    }

    public void RecordWait(double seconds)
    {
        _waitTotal += seconds;
        MaxWait = Math.Max(MaxWait, seconds);
    }

    public void RecordFirstSegment(bool transcode, double seconds)
    {
        if (transcode) { _firstTranscodeTotal += seconds; _firstTranscodeCount++; }
        else { _firstCopyTotal += seconds; _firstCopyCount++; }
    }

    public void RecordTranscodeJob(double seconds)
    {
        _transcodeJobTotal += seconds;
        _transcodeJobCount++;
    }

    public double? AverageFirstSegment(bool transcode)
        => transcode ? (_firstTranscodeCount == 0 ? null : _firstTranscodeTotal / _firstTranscodeCount)
                     : (_firstCopyCount == 0 ? null : _firstCopyTotal / _firstCopyCount);

    public double? AverageTranscodeJob => _transcodeJobCount == 0 ? null : _transcodeJobTotal / _transcodeJobCount;

    public PlaybackEngineCounterSnapshot Snapshot() => new()
    {
        SetsOpened = SetsOpened, SetsClosed = SetsClosed, JobsCreated = JobsCreated,
        TranscodeJobsStarted = TranscodeJobsStarted, CopyRunsStarted = CopyRunsStarted,
        JobsCompleted = JobsCompleted, JobsStopped = JobsStopped, JobsDropped = JobsDropped, JobsFailed = JobsFailed,
        SegmentsProduced = SegmentsProduced, SegmentsImmediate = SegmentsImmediate, SegmentsWaited = SegmentsWaited,
        WaitTimeouts = WaitTimeouts, WaitFailures = WaitFailures, Evicted = Evicted, ChunksSplit = ChunksSplit, Preempted = Preempted, ImplicitSeeks = ImplicitSeeks, Ticks = Ticks,
        SeekPrerollEscalations = SeekPrerollEscalations, TranscodeSegmentsDiscarded = TranscodeSegmentsDiscarded, ChunksRequeued = ChunksRequeued,
        RunsEvicted = RunsEvicted, NoEncoderFastFails = NoEncoderFastFails, CopyContentions = CopyContentions, SequentialRuns = SequentialRuns,
        PreparingAnswers = PreparingAnswers, IndexScans = IndexScans, LeadGraceKept = LeadGraceKept, LeadGraceYielded = LeadGraceYielded,
        PollWindowsOpened = PollWindowsOpened, PollWindowsEvicted = PollWindowsEvicted, EarlyPreparingAnswers = EarlyPreparingAnswers,
        NeedNowBoundAnswers = NeedNowBoundAnswers,
        AverageTranscodeSpeed = AverageTranscodeRate,
        AverageWaitSeconds = SegmentsWaited == 0 ? null : _waitTotal / SegmentsWaited,
        MaxWaitSeconds = MaxWait,
        AverageTranscodeFirstSegmentSeconds = AverageFirstSegment(true),
        AverageCopyFirstSegmentSeconds = AverageFirstSegment(false),
        AverageTranscodeJobSeconds = AverageTranscodeJob,
    };
}
