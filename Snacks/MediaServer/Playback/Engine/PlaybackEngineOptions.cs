namespace Snacks.MediaServer.Playback.Engine;

/// <summary>
///     Tunables of the playback engine; tests shorten the timeouts. Limits that an administrator sets (concurrency, cache
///     size, cache path) come from <c>MediaServerSettings</c> unless an override is set here.
/// </summary>
public sealed class PlaybackEngineOptions
{
    /******************************************************************
     *  Demand window
     ******************************************************************/

    /// <summary> Seconds behind the playhead a session's demand window reaches. </summary>
    public double WindowBehindSeconds { get; set; } = 30;

    /// <summary>
    ///     Seconds ahead of the playhead a session's demand window reaches — the target buffer. The player's hls.js buffers up to
    ///     <c>maxMaxBufferLength</c> = 120 s ahead (its target exceeds 90 s for every level under 5.3 Mb/s), so the window covers
    ///     that plus one segment.
    /// </summary>
    public double WindowAheadSeconds { get; set; } = 130;

    /// <summary>
    ///     How far a "playing" playhead is extrapolated past the last progress report (reports arrive every 10 s; a client
    ///     that stops reporting does not drag production along for ever).
    /// </summary>
    public double MaxPlayheadExtrapolationSeconds { get; set; } = 30;

    /// <summary>
    ///     Requests decide which rendition a session fetches: a <c>SetActive</c> report (progress <c>variantId</c>) is
    ///     ignored for a kind (video/audio) that had a request within this many seconds, so ABR transitions never flap
    ///     encode-ahead between levels.
    /// </summary>
    public double ActiveRequestGraceSeconds { get; set; } = 10;

    /// <summary> A progress report this far from the extrapolated playhead counts as a seek (first-chunk sizing again). </summary>
    public double SeekJumpSeconds { get; set; } = 15;

    /// <summary>
    ///     A segment request outside the window counts as a seek to that segment (the playhead moves there and the next
    ///     chunk is a small first chunk) when the playhead has not been set for this long. hls.js fetches a far
    ///     segment only after the viewer seeks, and a player may report that seek only once the segment has arrived;
    ///     without this the request would wait at lowest priority behind encode-ahead for the old position. A request
    ///     right after a report or a seek (stale, already in flight) keeps the lowest priority. 0 = off.
    /// </summary>
    public double ImplicitSeekAfterSeconds { get; set; } = 1;

    /// <summary>
    ///     Shortest interval between two implicit seeks of one stream set: a client storming far requests gets at most one
    ///     urgent fresh start per interval; its other far requests wait at the lowest priority.
    /// </summary>
    public double ImplicitSeekMinIntervalSeconds { get; set; } = 3;

    /******************************************************************
     *  Requests
     ******************************************************************/

    /// <summary>
    ///     How long a segment or init request the session does not need yet (buffer-ahead: more than <see cref="NeedNowSeconds"/> past its
    ///     playhead) waits before answering "capacity". A request it needs now is answered within
    ///     <see cref="NeedNowHoldBound"/>.
    /// </summary>
    public TimeSpan SegmentWaitTimeout { get; set; } = TimeSpan.FromSeconds(20);

    /// <summary>
    ///     The longest a request the session needs now (<see cref="NeedNowSeconds"/>) is held before it is answered —
    ///     200, or <c>503 capacity</c>: <c>preparing</c> with its estimate while its producer prepares it, else <c>busy</c> /
    ///     <c>no_encoder</c>. A contract bound below a player's own first-byte rule (8 s after a fragment's first request while under 1 s
    ///     is buffered): without it a lead that fits the 20 s hold gets no early answer, the player's rule fires first and it steps down
    ///     rung after rung (a 1080p one-keyframe film at 1 200 s: 1080 → 720 → 480, back on 1080p only at 97 s).
    /// </summary>
    public TimeSpan NeedNowHoldBound { get; set; } = TimeSpan.FromSeconds(6);

    /// <summary>
    ///     A request is one the session needs now when its segment starts less than this far past the session's playhead
    ///     (the start or seek position until a report, then the reported position extrapolated while playing) — the client's buffer is
    ///     about empty, so its first-byte rule runs. An init request is when the client's last request of the kind is that close (or there
    ///     was none since the open or a seek). Errors of the extrapolation go the safe way: a stalled player is behind the predicted
    ///     playhead, so its request looks nearer, never further.
    /// </summary>
    public double NeedNowSeconds { get; set; } = 10;

    /// <summary>
    ///     How far a session's first segment may be predicted at session create and still be admitted (the engine's admission
    ///     horizon: one ~20 s segment wait — not <see cref="NeedNowHoldBound"/>, which bounds a hold, not a start).
    /// </summary>
    public TimeSpan AdmissionWaitHorizon { get; set; } = TimeSpan.FromSeconds(20);

    /// <summary> <c>Retry-After</c> suggested with a timed-out or failed segment request. </summary>
    public TimeSpan RetryAfter { get; set; } = TimeSpan.FromSeconds(2);

    /******************************************************************
     *  Scheduling
     ******************************************************************/

    /// <summary> Jobs (queued + running) one session may have in flight across all its stream sets. </summary>
    public int MaxInFlightPerSession { get; set; } = 4;

    /// <summary> Requests one stream set may have waiting at once; more answer <c>503 capacity</c> at once. </summary>
    public int MaxWaitersPerSet { get; set; } = 16;

    /// <summary> The first transcode chunk after open/seek covers one segment, or two when both fit in this many seconds. </summary>
    public double FirstChunkMaxSeconds { get; set; } = 8;

    /// <summary> Later transcode chunks cover about this many seconds. </summary>
    public double LaterChunkSeconds { get; set; } = 30;

    /// <summary>
    ///     A transcode chunk whose start decodes more than this many seconds of source before its first
    ///     kept frame (<see cref="Ffmpeg.FfmpegPlaybackArgs.DecodeLead"/>: a fixed plan's boundary far past the index keyframe it decodes
    ///     from — a one-keyframe film, a screen recording with GOPs of minutes) is a <b>sequential run</b>: it runs on to the plan's
    ///     end, paced at its viewers' window end like a copy run, so the source is decoded once from the play position. Chunks of
    ///     30 s would each decode from that keyframe again — measured on a 1080p24 one-keyframe film: 31 s of wall time and 158 CPU
    ///     seconds for the 30 s chunk at 1600 s (slower than real time), about 18 times the CPU of one sequential pass over the whole
    ///     film. Below it (GOPs up to a minute) chunks stay 30 s, each decoding at most this much before its boundary. A run is
    ///     made on this host; a chunk placed on a node stays bounded. 0 turns sequential runs off.
    ///     <para>A run ends at the first boundary after its start whose own lead is at most this long (the
    ///     boundary just after the next index keyframe): with keyframes 60–120 s apart it covers the rest of one GOP and 30 s chunks
    ///     go on from there; with one keyframe (or none for the rest of the file) it runs to the plan's end. Measured (1080p H.264 →
    ///     VideoToolbox H.264 on an Apple A18 Pro): a 30 s chunk costs ≈ 3.5 CPU-s plus ≈ 0.087 CPU-s per second of lead.
    ///     A chunk started at a random point of a GOP pays half a GOP on average: +2.6 CPU-s (+74 %) at 60 s GOPs, +3.9 (+111 %) at 90 s,
    ///     +5.2 (+149 %) at 120 s — and up to 60 × 0.087 ≈ 5.2 CPU-s at this threshold. A run decodes its lead once, ends one GOP later
    ///     at most, and paced holds no producing slot (<see cref="SchedulerLimits.TranscodeJobs"/>) — only its resident process. A
    ///     lower threshold would turn ordinary 30–60 s GOP chunks into runs for at most the same lead.</para>
    /// </summary>
    public double SequentialLeadSeconds { get; set; } = 60;

    /// <summary>
    ///     How long a sequential run that is still decoding its lead (or paced after it) is kept once nobody
    ///     fetches its rendition any more — a player's quality switch during the lead decode — while its session's playhead stays
    ///     inside the run's range (a seek elsewhere still stops it). Coming back to that quality then finds the lead decoded instead of
    ///     decoding it again. As long as <see cref="IdleRunTimeout"/>: a player climbs back at the end of its buffer, about a minute or
    ///     two after it stepped down. 0 = no grace.
    ///     <para>On spare CPU only — a kept run still decoding its lead is stopped as soon as a producer a viewer waits for runs on
    ///     this host (the quality stepped down to, another viewer's start): otherwise two lead decodes of one 4K HEVC source each run
    ///     at half speed and the picture the player waits for comes last. It is kept when the player steps down to something already
    ///     made (or made on a node), and once its lead is decoded (paced, it uses no CPU).</para>
    /// </summary>
    public double LeadGraceSeconds { get; set; } = 120;

    /// <summary>
    ///     A request whose segment's producer is decoding a long lead is answered <c>503 capacity</c>
    ///     <c>reason: "preparing"</c> (with <c>Retry-After</c> and, when known, <c>X-Snacks-Ready-In</c>) after this long instead of
    ///     after the whole <see cref="SegmentWaitTimeout"/> — before a player's own first-byte timer (8 s) gives up on the quality —
    ///     unless the producer's progress says the segment comes within the rest of the wait.
    /// </summary>
    public TimeSpan PreparingAnswerAfter { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>
    ///     The longest a rendition waits for the keyframe index scan it asked for (its requests answer
    ///     <c>503 capacity</c> <c>reason: "preparing"</c> meanwhile, and no chunk of it starts); then it produces without the index.
    /// </summary>
    public TimeSpan IndexWaitTimeout { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>
    ///     The longest pause of a rendition that keeps failing. The pause doubles from
    ///     <see cref="FailureCooldown"/> with each consecutive episode without a produced segment, so a rendition that can never be
    ///     made starts at most 2 × <see cref="FailureLimit"/> producers per this long, not per <see cref="FailureCooldown"/>.
    /// </summary>
    public TimeSpan MaxFailureCooldown { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>
    ///     A continuous run whose next segment is at most this far (media seconds) before a wanted segment is left to reach
    ///     it instead of starting a second run (a copy run moves at hundreds of times realtime, an AAC encode at 25–105×).
    /// </summary>
    public double RunReachSeconds { get; set; } = 30;

    /// <summary> A continuous run stays alive while its next segment is at most this far past a session's window end. </summary>
    public double RunAheadSlackSeconds { get; set; } = 30;

    /// <summary>
    ///     While a continuous run that a viewer waits for is queued behind the copy cap
    ///     (<see cref="SchedulerLimits.CopyRuns"/>), a producing run whose next segment lies more than this far (media seconds)
    ///     past its sessions' playheads pauses at its next segment — reading ahead yields its slot to a first segment, as a
    ///     lower rung's encode-ahead yields a transcode slot. Its viewer still has this much ready; it resumes when no one waits.
    /// </summary>
    public double CopyContentionAheadSeconds { get; set; } = 30;

    /// <summary>
    ///     A transcode chunk stays alive while the segment it produces next starts at most this far past the window end of
    ///     a session fetching its rung: <see cref="LaterChunkSeconds"/> plus the longest copy segment Direct Stream keeps
    ///     (20 s), i.e. the whole chunk. Encode-ahead creates a chunk when its first segment enters the window; without
    ///     the slack it would lose its demand after about two segments, be stopped, and moments later re-encode from its chunk
    ///     start. A seek away still stops it.
    /// </summary>
    public double ChunkAheadSlackSeconds { get; set; } = 50;

    /// <summary> A continuous run that has waited (paced) this long for demand is stopped; it restarts at k when needed. </summary>
    public TimeSpan IdleRunTimeout { get; set; } = TimeSpan.FromMinutes(2);

    /// <summary>
    ///     A running job that writes nothing for this long while not paced is killed and re-queued. A transcode chunk gets
    ///     more when its segments need longer at the measured encode speed (a slow host, a 10 s GOP-forced segment):
    ///     <see cref="StallTimeoutFor"/>.
    ///     <para>Before its first segment a chunk that decodes a long lead counts its decode progress as
    ///     progress (a sequential run reports it: <see cref="Fmp4.ISegmentSink.DecodeProgress"/>) — stalled means no output and no
    ///     decode advance for this allowance, however long the lead. A chunk that cannot report it (a node's, a bounded long-GOP
    ///     chunk) gets its lead at real time on top, up to <see cref="MaxStallTimeout"/>: never the measured encode speed, which says
    ///     nothing about how fast this source decodes.</para>
    /// </summary>
    public TimeSpan StallTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary> Longest stall allowance <see cref="StallTimeoutFor"/> ever gives. </summary>
    public TimeSpan MaxStallTimeout { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>
    ///     A chunk whose executor has its own stall bound (a cluster node's segment wait:
    ///     <see cref="IChunkExecutor.StallBoundFor"/>) is stopped as stalled only past that bound plus this slack, when that is longer
    ///     than its ordinary allowance — so the node segment wait (<c>ClusterNodeSegmentTimeoutSeconds</c>, 5–300 s) is what ends it,
    ///     and this check stays the backstop for a transport that never does. The ordinary allowance alone
    ///     (<see cref="StallTimeout"/>, 30 s) would end it first whenever the segment wait is longer.
    /// </summary>
    public TimeSpan NodeStallSlack { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>
    ///     A running chunk on a cluster node is given up at once, and made elsewhere, when a viewer needs its next file now (a request
    ///     held under <see cref="NeedNowSeconds"/>, or the init of a start), the node has delivered nothing for this many times the
    ///     expected time of that file plus <see cref="NodeNeedNowStallSlack"/> (at least <see cref="NodeNeedNowStallMin"/>, at most the
    ///     node's own bound) since the work was sent or since its last file, and something else can take the work now. A raised node
    ///     segment wait is for a node no viewer is waiting on. 0 turns the rule off.
    /// </summary>
    internal double NodeNeedNowStallFactor { get; set; } = 1.5;

    /// <summary> What <see cref="NodeNeedNowStallFactor"/>'s wait adds to its multiple of the expected time. </summary>
    internal TimeSpan NodeNeedNowStallSlack { get; set; } = TimeSpan.FromSeconds(0.75);

    /// <summary> The shortest wait of <see cref="NodeNeedNowStallFactor"/>: a node is never given up sooner. </summary>
    internal TimeSpan NodeNeedNowStallMin { get; set; } = TimeSpan.FromSeconds(2.5);

    /// <summary>
    ///     A job's stall allowance: <see cref="StallTimeout"/>, or three times the time its longest segment needs at
    ///     <paramref name="rate"/> (media seconds per wall second; unknown → 1), whichever is longer, up to
    ///     <see cref="MaxStallTimeout"/>.
    /// </summary>
    /// <param name="longestSegmentSeconds"> The longest segment of the job's range. </param>
    /// <param name="rate"> Measured encode speed, if any. </param>
    public double StallTimeoutFor(double longestSegmentSeconds, double? rate)
    {
        var speed = rate is > 0.01 ? rate.Value : 1.0;
        var needed = 3 * longestSegmentSeconds / speed;
        return Math.Min(MaxStallTimeout.TotalSeconds, Math.Max(StallTimeout.TotalSeconds, needed));
    }

    /// <summary>
    ///     A requested segment claimed by a transcode chunk that would need longer than this to reach it (at its measured
    ///     speed) is taken from that chunk and started at once (a seek inside the window while encode-ahead runs).
    /// </summary>
    public double ChunkSplitSeconds { get; set; } = 2.0;

    /// <summary>
    ///     An urgent job (first chunk, requested segment) waiting for a transcode slot stops the running encode-ahead chunk
    ///     whose deadline is at least this much later (a seek otherwise waits for unrelated chunks).
    /// </summary>
    public double PreemptMarginSeconds { get; set; } = 2.0;

    /// <summary>
    ///     A queued encode-ahead chunk whose earliest segment a session needs within this many seconds may preempt
    ///     running encode-ahead whose segments are needed at least <see cref="PreemptMarginSeconds"/> later, as an urgent
    ///     chunk may (0 = only urgent chunks preempt). Applies with chunk placement.
    /// </summary>
    public double ImminentPreemptSeconds { get; set; } = 10;

    /// <summary> Failures of the same segment before its requests fail fast (for <see cref="FailureCooldown"/>). </summary>
    public int FailureLimit { get; set; } = 3;

    /// <summary> How long a segment that failed <see cref="FailureLimit"/> times answers "failed" before it is retried. </summary>
    public TimeSpan FailureCooldown { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary> Delay before a failed segment is retried, multiplied by its failure count. </summary>
    public TimeSpan RetryDelay { get; set; } = TimeSpan.FromMilliseconds(250);

    /// <summary> Scheduler tick while anything is open (it also wakes on every demand change). </summary>
    public TimeSpan TickInterval { get; set; } = TimeSpan.FromMilliseconds(250);

    /// <summary>
    ///     Use one demuxing ffmpeg for a copied video and its audio rendition — encoded to AAC or a copied AAC track — that start
    ///     at the same segment: a Direct Stream session is then one process. POSIX only (the second output is a FIFO); otherwise
    ///     two runs.
    /// </summary>
    public bool SingleDemuxDirectStream { get; set; } = true;

    /******************************************************************
     *  Overrides (tests, embedding)
     ******************************************************************/

    /// <summary> Overrides <c>MediaServerSettings.PlaybackLocalMaxConcurrency</c>. </summary>
    public int? MaxTranscodeJobsOverride { get; set; }

    /// <summary> Overrides <c>MediaServerSettings.PlaybackLocalMaxCopyRuns</c>. </summary>
    public int? MaxCopyRunsOverride { get; set; }

    /// <summary> Overrides <c>MediaServerSettings.PlaybackLocalMaxResidentRuns</c>. </summary>
    public int? MaxResidentRunsOverride { get; set; }

    /// <summary> Overrides <c>MediaServerSettings.PlaybackEncodeAheadLowerRung</c>. </summary>
    public bool? EncodeAheadLowerRungOverride { get; set; }

    /// <summary> Overrides the cache size limit (bytes). </summary>
    public long? CacheMaxBytesOverride { get; set; }

    /// <summary> Overrides the transcode cache directory. </summary>
    public string? CachePathOverride { get; set; }

    /// <summary>
    ///     Test seam: the scheduler's clock in seconds (monotonic), in place of its own stopwatch, so a test sets every
    ///     job's start and finish time exactly (the device-load integral, speed samples, windows and stall checks all read
    ///     it). Null in production.
    /// </summary>
    internal Func<double>? Clock { get; set; }

    /// <summary>
    ///     Test seam: the time a request's hold is measured and waited on — its early mark, the need-now bound, the
    ///     long hold and the re-checks between them (<see cref="TimeProvider.GetTimestamp"/> and the timers of
    ///     <c>Task.WaitAsync</c>) — so a test steps a hold exactly instead of sleeping through it. Null in production: real time
    ///     (<see cref="TimeProvider.System"/>).
    /// </summary>
    internal TimeProvider? HoldTime { get; set; }
}
