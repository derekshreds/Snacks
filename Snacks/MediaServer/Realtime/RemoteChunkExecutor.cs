using System.Diagnostics;
using System.Net;
using Snacks.MediaServer.Playback.Engine;
using Snacks.MediaServer.Playback.Ffmpeg;
using Snacks.MediaServer.Playback.Fmp4;
using Snacks.MediaServer.Playback.Sessions;
using Snacks.MediaServer.Playback.Timeline;

namespace Snacks.MediaServer.Realtime;

/// <summary> Tunables of <see cref="RemoteChunkExecutor"/>. </summary>
public sealed class RemoteChunkExecutorOptions
{
    /// <summary> The remote stall bound is this many times the expected time of the chunk's longest segment … </summary>
    public double StallSegmentFactor { get; set; } = 2;

    /// <summary> … plus this margin (10 s by default; <see cref="MediaServerSettings.ClusterNodeSegmentTimeoutSeconds"/>, 5–300 s). </summary>
    public TimeSpan StallMargin { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary> The default <see cref="StallMargin"/> (10 s): <see cref="MaxStall"/> is the bound's cap at it. </summary>
    public static readonly TimeSpan DefaultStallMargin = TimeSpan.FromSeconds(10);

    /// <summary>
    ///     Longest the stall bound may be (before the chunk's decode lead) at the default margin. A margin above the default raises
    ///     the cap by as much, so every value of <see cref="MediaServerSettings.ClusterNodeSegmentTimeoutSeconds"/> (5–300 s) takes
    ///     effect — capped at this alone, a margin above ~170 s would change nothing.
    /// </summary>
    public TimeSpan MaxStall { get; set; } = TimeSpan.FromMinutes(3);

    /// <summary> The node's deadline for a chunk is this many times its expected encode time … </summary>
    public double DeadlineFactor { get; set; } = 4;

    /// <summary>
    ///     … plus this margin, plus whatever <see cref="StallMargin"/> adds above its default, like the stall bound's cap
    ///     (<see cref="RemoteChunkExecutor.Deadline"/>): a node gives a chunk up at its deadline, so otherwise a short chunk stalled
    ///     on a node would be handed elsewhere after ~4 × its expected time + 60 s whatever the configured segment wait.
    /// </summary>
    public TimeSpan DeadlineMargin { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary> Overrides the transport's tunables (tests); the stall bound and long-poll are still set per chunk. </summary>
    internal RemoteChunkTransportOptions? Transport { get; set; }
}

/// <summary>
///     Runs a placed transcode chunk on a cluster node: the same <see cref="ChunkWork"/> and the same <see cref="ISegmentSink"/>s as
///     <see cref="LocalChunkExecutor"/>, so the master keeps every claim (the init CAS, the segment registry, pacing, the cache).
///     Around the node transport it
///     <list type="number">
///         <item>holds a playback lease on the source for the chunk's whole life (the transcoder never replaces it meanwhile);</item>
///         <item>re-checks the source version on the master;</item>
///         <item>offers the source on shared storage when the node may read it, else issues a media-source token scoped to the
///               file version and that node — revoked on every exit;</item>
///         <item>for a burn-in rung, prepares the chunk's <c>.sup</c> on the master (<see cref="IBurnInSubtitleSource"/>) and ships its
///               bytes and offset;</item>
///         <item>sends the rung <b>as executed</b> by the node's producer (its encoder; the rendition key stays the declared one);</item>
///         <item>streams the node's init and segments into the sinks, with a stall bound of 2 × the expected segment time + 10 s;</item>
///         <item>reports what it learned to placement (overhead, cool-downs, exclusions) and maps the node's answer to an outcome:
///               a node that failed is <see cref="ChunkOutcome.RetryElsewhere"/> (the scheduler re-queues the missing segments at once,
///               the session goes on), <c>422 unavailable</c> is terminal, a shared-path <c>source_changed</c> the master's own view
///               contradicts is the node's mount, not a changed file.</item>
///     </list>
///     Never throws for node or network failures.
/// </summary>
public sealed class RemoteChunkExecutor
{
    private readonly ClusterPlaybackHttp _http;
    private readonly ClusterMediaSourceTokens _tokens;
    private readonly PlaybackLeaseRegistry? _leases;
    private readonly IBurnInSubtitleSource? _subtitles;
    private readonly ClusterChunkPlacement? _placement;
    private readonly RemoteChunkExecutorOptions _options;
    private readonly Microsoft.Extensions.Logging.ILogger? _logger;
    private readonly string _scratch;

    /// <summary> Each running chunk's give-up signal (<see cref="GiveUp"/>), by work id. </summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, GiveUpSignal> _running = new(StringComparer.Ordinal);

    /// <summary> A running chunk's give-up: its token, and how long its node had delivered nothing when it was given up. </summary>
    private sealed class GiveUpSignal : IDisposable
    {
        public CancellationTokenSource Source { get; } = new();
        public double SilentSeconds { get; set; }
        public void Dispose() => Source.Dispose();
    }

    /// <summary> Creates the executor (DI). </summary>
    /// <param name="http"> The node clients. </param>
    /// <param name="tokens"> Media-source tokens. </param>
    /// <param name="leases"> Source leases. </param>
    /// <param name="placement"> Placement (feedback). </param>
    /// <param name="options"> Tunables. </param>
    /// <param name="logger"> Logger. </param>
    /// <param name="subtitles"> Per-chunk burn-in subtitle files. </param>
    public RemoteChunkExecutor(ClusterPlaybackHttp http, ClusterMediaSourceTokens tokens, PlaybackLeaseRegistry leases, ClusterChunkPlacement placement,
                               RemoteChunkExecutorOptions options, ILogger<RemoteChunkExecutor> logger, IBurnInSubtitleSource? subtitles = null)
        : this(http, tokens, leases, placement, options, (Microsoft.Extensions.Logging.ILogger)logger, subtitles)
    {
    }

    /// <summary> Test constructor. </summary>
    /// <param name="http"> The node clients. </param>
    /// <param name="tokens"> Media-source tokens. </param>
    /// <param name="leases"> Source leases (optional). </param>
    /// <param name="placement"> Placement feedback (optional). </param>
    /// <param name="options"> Tunables. </param>
    /// <param name="logger"> Logger. </param>
    /// <param name="subtitles"> Burn-in subtitles. </param>
    /// <param name="scratch"> Folder for the chunk <c>.sup</c> files (default: the system temp directory). </param>
    internal RemoteChunkExecutor(ClusterPlaybackHttp http, ClusterMediaSourceTokens tokens, PlaybackLeaseRegistry? leases, ClusterChunkPlacement? placement,
                                 RemoteChunkExecutorOptions options, Microsoft.Extensions.Logging.ILogger? logger, IBurnInSubtitleSource? subtitles = null, string? scratch = null)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(tokens);
        ArgumentNullException.ThrowIfNull(options);
        _http      = http;
        _tokens    = tokens;
        _leases    = leases;
        _placement = placement;
        _options   = options;
        _logger    = logger;
        _subtitles = subtitles;
        _scratch   = scratch ?? Path.GetTempPath();
    }

    /// <summary> Runs <paramref name="work"/> on the node its <see cref="ChunkWork.Placement"/> names. </summary>
    /// <param name="work"> A placed transcode chunk. </param>
    /// <param name="primary"> The rendition's sink. </param>
    /// <param name="cancellationToken"> Stops the chunk (→ Stopped; the node's chunk is deleted). </param>
    public async Task<ChunkOutcome> ExecuteAsync(ChunkWork work, ISegmentSink primary, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(work);
        ArgumentNullException.ThrowIfNull(primary);
        var clock = Stopwatch.StartNew();
        if (work.Placement is not { Remote: true, NodeBaseUrl: not null } placement || work.Primary.Transcode is not { } spec || work.Secondary != null)
            return ChunkOutcome.Failure("not a placed remote transcode chunk", 0);
        var input = work.Primary.Input;
        var version = input.Version;
        using var lease = _leases?.Acquire(input.Path, version.Size, version.Mtime);
        string? token = null;
        string? supPath = null;
        // The chunk is also given up when its node is found lost (or stops answering another chunk).
        var nodeLoss = _placement != null && placement.NodeId is { Length: > 0 } lossNode ? _placement.NodeLossToken(lossNode) : CancellationToken.None;
        // The scheduler may give the chunk up (GiveUp: a viewer needs its next file now and the node delivers nothing). Registered before
        // the work is sent, so no give-up is missed; it stops this host's own preparation too, and the transfer like a lost node — the
        // node's DELETE then goes in the background.
        using var giveUp = new GiveUpSignal();
        try
        {
            _running[work.Id] = giveUp;
            using var prepare = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, giveUp.Source.Token);
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(nodeLoss, giveUp.Source.Token);
            if (LocalChunkExecutor.SourceDiffers(input) is { } changed) return ChunkOutcome.Changed(changed);
            var deadline = Deadline(_options, work, placement);

            // The source: shared storage when this node may read it, else a token scoped to this file version and node.
            NodeChunkSource source;
            if (placement.SharedPath) source = new NodeChunkSource { SharedPath = Path.GetFullPath(input.Path) };
            else
            {
                var peers = await ClusterMediaSourceTokens.PeersOfAsync(placement.PeerAddress, prepare.Token).ConfigureAwait(false);
                var issue = await _tokens.IssueAsync(input, placement.NodeId!, peers, DateTime.UtcNow + deadline, prepare.Token).ConfigureAwait(false);
                if (issue.Grant is not { } grant)
                    return issue.Failure == MediaSourceIssueFailure.SourceChanged
                        ? ChunkOutcome.Changed(issue.Detail ?? "the source changed")
                        : ChunkOutcome.Failure("no media-source token: " + (issue.Detail ?? issue.Failure.ToString()), clock.ElapsedMilliseconds);
                token  = grant.Token;
                source = new NodeChunkSource { MediaSourceToken = token };
            }

            // Burn-in: the chunk's own re-timed .sup is made here, next to the source, and shipped with the work.
            byte[]? sup = null;
            double offset = 0;
            if (spec.BurnIn is { } burnIn)
            {
                if (_subtitles == null) return ChunkOutcome.Failure("burn-in subtitles are not available on this executor", clock.ElapsedMilliseconds);
                var plan = work.Plan;
                var from = plan.Boundaries[work.Start] + plan.Origin;
                // Through the latest frame the chunk's input decodes (a preroll seek reads past the stop).
                var to   = FfmpegPlaybackArgs.ChunkReadEnd(plan, work.Start, work.End - work.Start, work.SeekPreroll);
                Directory.CreateDirectory(_scratch);
                var chunk = await _subtitles.PrepareChunkAsync(input, burnIn, from, to, _scratch, work.Id, prepare.Token).ConfigureAwait(false);
                supPath = chunk.Path;
                if (new FileInfo(chunk.Path).Length > NodeChunkLimits.MaxSupBytes)
                {
                    // Every node would get the same file — these segments are this host's to burn in (none is
                    // charged a failure; with local encoding off they fail as usual).
                    _placement?.LocalOnly(work.Primary.Key, work.Start, work.End);
                    return ChunkOutcome.Failure("the chunk's subtitle file is too large to send to a node", clock.ElapsedMilliseconds) with { RetryElsewhere = true };
                }
                sup    = await File.ReadAllBytesAsync(chunk.Path, prepare.Token).ConfigureAwait(false);
                offset = chunk.OffsetSeconds;
            }

            // The rung as executed by the node's producer; the rendition (key, plan, input) is the master's.
            var executed = work with { Primary = work.Primary.ExecutedBy(placement.Encoder) };
            var producer = new NodeChunkProducer { SignatureId = placement.SignatureId ?? "", Encoder = placement.Encoder, DeviceId = placement.ClusterDevice ?? "" };
            var wire = NodeChunkWire.Create(executed, producer, source, sup, offset, deadline);
            var transport = TransportOptions(work, placement);
            // The node's time starts now: the scheduler judges its silence from here, not from this host's preparation above.
            primary.Dispatched();
            // The loss token goes in on its own, so a chunk given up with its node does not wait for that node's DELETE.
            var result = await RemoteChunkTransport.RunAsync(_http.For(placement.NodeBaseUrl), wire, primary, transport, stop.Token, cancellationToken).ConfigureAwait(false);
            if (token != null) result = result with { Outcome = Redacted(result.Outcome, token) };
            // Given up while segments were still missing (one that lands after every segment came changes nothing: the chunk delivered).
            if (result.Outcome.Kind == ChunkOutcomeKind.Stopped && !cancellationToken.IsCancellationRequested && giveUp.Source.IsCancellationRequested
                && result.SegmentsFetched < work.End - work.Start)
                return GaveUp(work, placement, giveUp, clock);
            if (result.Outcome.Kind == ChunkOutcomeKind.Stopped && !cancellationToken.IsCancellationRequested && nodeLoss.IsCancellationRequested)
            {
                // The node was found lost while this chunk ran: its missing segments go elsewhere now.
                _logger?.LogInformation("Cluster playback: chunk {Chunk} on node {Node} given up: the node is lost", work.Id, placement.Producer);
                return ChunkOutcome.Failure("the node is lost", clock.ElapsedMilliseconds) with { RetryElsewhere = true };
            }
            return Interpret(work, placement, spec, result);
        }
        catch (BurnInUnavailableException ex)
        {
            // Terminal for the rendition: its segments answer 422 subtitle_burnin_unavailable.
            return ChunkOutcome.Unavailable(ex.Message, clock.ElapsedMilliseconds);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return ChunkOutcome.Stopped(clock.ElapsedMilliseconds);
        }
        catch (OperationCanceledException) when (giveUp.Source.IsCancellationRequested)
        {
            return GaveUp(work, placement, giveUp, clock);
        }
        catch (OperationCanceledException) when (nodeLoss.IsCancellationRequested)
        {
            return ChunkOutcome.Failure("the node is lost", clock.ElapsedMilliseconds) with { RetryElsewhere = true };
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return ChunkOutcome.Failure("remote chunk: " + ex.GetType().Name + ": " + ex.Message, clock.ElapsedMilliseconds);
        }
        finally
        {
            _running.TryRemove(new KeyValuePair<string, GiveUpSignal>(work.Id, giveUp));
            if (token != null) _tokens.Revoke(token);
            if (supPath != null) try { File.Delete(supPath); } catch { /* the temp folder's own cleanup */ }
        }
    }

    /// <summary>
    ///     Gives up the running chunk of <paramref name="work"/> (<see cref="IChunkExecutor.GiveUp"/>): its transfer stops at once, the node's
    ///     copy is deleted in the background, and <see cref="ExecuteAsync"/> returns a failure to be made elsewhere. Nothing when it does not
    ///     run (it ended meanwhile).
    /// </summary>
    /// <param name="work"> A chunk this executor runs. </param>
    /// <param name="silent"> How long its node had delivered nothing. </param>
    public void GiveUp(ChunkWork work, TimeSpan silent)
    {
        ArgumentNullException.ThrowIfNull(work);
        if (!_running.TryGetValue(work.Id, out var signal)) return;
        signal.SilentSeconds = silent.TotalSeconds;
        try { signal.Source.Cancel(); }
        catch (ObjectDisposedException) { /* it ended meanwhile */ }
    }

    /// <summary> The scheduler gave the chunk up: placement learns that its node stalled, and its missing segments are made elsewhere at once. </summary>
    private ChunkOutcome GaveUp(ChunkWork work, ChunkPlacement placement, GiveUpSignal signal, Stopwatch clock)
    {
        try { _placement?.Report(placement, RemoteChunkVerdict.Stalled); }
        catch (Exception ex) { _logger?.LogDebug(ex, "Cluster playback: placement feedback failed"); }
        var silent = Math.Round(signal.SilentSeconds, 1);
        _logger?.LogInformation("Cluster playback: chunk {Chunk} on node {Node} given up: nothing from it for {Seconds} s while a viewer waited; made elsewhere",
                                work.Id, placement.Producer, silent);
        return ChunkOutcome.Failure(FormattableString.Invariant($"given up: nothing from the node for {silent:0.#} s while a viewer waited"),
                                    clock.ElapsedMilliseconds) with { RetryElsewhere = true };
    }

    /// <summary>
    ///     The stall bound of <see cref="TransportOptions"/>, with the chunk's decode lead at real time — the placement's expected speed
    ///     is the node's <i>encode</i> speed of small pictures, which says nothing about how fast it decodes this source (a 4K HEVC lead
    ///     decodes far slower than an SD rung encodes). Capped at <see cref="RemoteChunkExecutorOptions.MaxStall"/> plus what the margin
    ///     adds above its default (<see cref="RemoteChunkExecutorOptions.DefaultStallMargin"/>) — the same cap at the default, and the
    ///     whole configured margin on top of it above that.
    /// </summary>
    internal static TimeSpan StallBound(RemoteChunkExecutorOptions options, ChunkWork work, ChunkPlacement placement)
        => StallBound(options, work, placement, options.StallMargin);

    /// <summary> <see cref="StallBound(RemoteChunkExecutorOptions, ChunkWork, ChunkPlacement)"/> at the node segment wait <paramref name="stallMargin"/>. </summary>
    internal static TimeSpan StallBound(RemoteChunkExecutorOptions options, ChunkWork work, ChunkPlacement placement, TimeSpan stallMargin)
    {
        var plan = work.Plan;
        var longest = 0.0;
        for (var n = work.Start; n < Math.Min(work.End, plan.Count); n++) longest = Math.Max(longest, plan.DurationOf(n));
        var speed = Math.Max(0.05, placement.ExpectedSpeed);
        var margin = stallMargin.TotalSeconds;
        var cap = options.MaxStall.TotalSeconds + Math.Max(0, margin - RemoteChunkExecutorOptions.DefaultStallMargin.TotalSeconds);
        return TimeSpan.FromSeconds(Math.Min(cap, options.StallSegmentFactor * longest / speed + margin)
                                    + Math.Min(3600, FfmpegPlaybackArgs.DecodeLead(plan, work.Start)));
    }

    /// <summary> <paramref name="outcome"/> with every trace of <paramref name="token"/> removed (defence in depth — the node redacts too). </summary>
    private static ChunkOutcome Redacted(ChunkOutcome outcome, string token)
    {
        string R(string? text) => Node.MediaSourceTokenText.Redact(text ?? "", token);
        return outcome with
        {
            Error         = outcome.Error == null ? null : R(outcome.Error),
            StandardError = R(outcome.StandardError),
            Issues        = outcome.Issues.Select(i => i with { Message = R(i.Message) }).ToList(),
        };
    }

    /// <summary>
    ///     <see cref="StallBound(RemoteChunkExecutorOptions, ChunkWork, ChunkPlacement)"/> of a chunk placed on a node (what the
    ///     scheduler's stalled-producer check defers to: <see cref="IChunkExecutor.StallBoundFor"/>), or <see langword="null"/> for one
    ///     that is not.
    /// </summary>
    /// <param name="work"> A chunk. </param>
    public TimeSpan? StallBoundFor(ChunkWork work)
    {
        ArgumentNullException.ThrowIfNull(work);
        return work.Placement is { Remote: true } placement ? StallBound(_options, work, placement) : null;
    }

    /// <summary>
    ///     The node's deadline for <paramref name="work"/>: <see cref="RemoteChunkExecutorOptions.DeadlineFactor"/> × its expected time
    ///     (<see cref="ExpectedSeconds"/>) + <see cref="RemoteChunkExecutorOptions.DeadlineMargin"/>, plus whatever
    ///     <see cref="RemoteChunkExecutorOptions.StallMargin"/> adds above its default (so the node segment wait is what ends a stalled
    ///     chunk), at most an hour. At the default margin (or below it) nothing is added.
    ///     <para>The grown deadline is the node's backstop only. The master gives a chunk up at the deadline it would have without the
    ///     raise (<see cref="SlowProducerBound"/>) unless it is in a stall then, and a stall it lets run ends by that deadline plus the
    ///     raise — no later than this one — so below the hour cap every node chunk ends by the master's own bounds, before the node's
    ///     deadline (and its 30 s grace). Otherwise a node that kept producing below its speed would hold its chunk the whole raise
    ///     longer. At the hour cap (a chunk whose deadline, with the raise, reaches 3,600 s: expected to take more than
    ///     (3,540 s − the raise) / 4, in practice a far start of a film with few keyframes whose decode lead dominates) the cap can end
    ///     a chunk before its segment wait does: a stall that began late, or a first segment whose wait — the lead at real time plus
    ///     the segment wait — passes the hour and the node's 30 s grace (a lead of more than 3,630 s less the wait's own part,
    ///     ~3,380 s at a 250 s wait; at the default wait only where its own part is over the grace, as the wait counts at most
    ///     3,600 s of lead). The node then stops the chunk at its deadline plus its grace, and the rest is made elsewhere at once.</para>
    /// </summary>
    /// <param name="options"> The executor's tunables. </param>
    /// <param name="work"> The chunk. </param>
    /// <param name="placement"> Its node placement. </param>
    internal static TimeSpan Deadline(RemoteChunkExecutorOptions options, ChunkWork work, ChunkPlacement placement)
    {
        var above = Math.Max(0, options.StallMargin.TotalSeconds - RemoteChunkExecutorOptions.DefaultStallMargin.TotalSeconds);
        return TimeSpan.FromSeconds(Math.Min(3600, ExpectedSeconds(work, placement) * options.DeadlineFactor + options.DeadlineMargin.TotalSeconds + above));
    }

    /// <summary>
    ///     When a raised node segment wait grew the node's <see cref="Deadline"/>, the deadline the chunk would have without the raise —
    ///     4 × its expected time + 60 s, at most an hour — after which the master gives the chunk up while its node still produces it
    ///     (<see cref="RemoteChunkTransportOptions.SlowProducerDeadline"/>), and the wait that counts as a stall then:
    ///     <see cref="StallBound(RemoteChunkExecutorOptions, ChunkWork, ChunkPlacement)"/> at the default wait. A stall the master lets
    ///     run past that deadline began at least that bound before it, so the configured wait ends it within the raise — by the grown
    ///     deadline below the hour cap (see <see cref="Deadline"/> for the cap). Null when the deadline was not grown (the default wait
    ///     or below it, or the hour cap either way): the node's deadline is the bound.
    /// </summary>
    /// <param name="options"> The executor's tunables. </param>
    /// <param name="work"> The chunk. </param>
    /// <param name="placement"> Its node placement. </param>
    internal static (TimeSpan Deadline, TimeSpan Stall)? SlowProducerBound(RemoteChunkExecutorOptions options, ChunkWork work, ChunkPlacement placement)
    {
        var before = TimeSpan.FromSeconds(Math.Min(3600, ExpectedSeconds(work, placement) * options.DeadlineFactor + options.DeadlineMargin.TotalSeconds));
        if (Deadline(options, work, placement) <= before) return null;
        return (before, StallBound(options, work, placement, RemoteChunkExecutorOptions.DefaultStallMargin));
    }

    /// <summary>
    ///     Expected wall seconds of the chunk on its slot (media ÷ the placement's expected speed), plus its decode lead
    ///     (<see cref="FfmpegPlaybackArgs.DecodeLead"/>) — the source the node decodes from the keyframe it seeks to before the chunk's
    ///     first frame (a far boundary of a one-keyframe film: up to the whole film) — at real time, not at the placement's encode speed.
    /// </summary>
    internal static double ExpectedSeconds(ChunkWork work, ChunkPlacement placement)
    {
        var plan = work.Plan;
        var media = 0.0;
        for (var n = work.Start; n < Math.Min(work.End, plan.Count); n++) media += plan.DurationOf(n);
        return media / Math.Max(0.05, placement.ExpectedSpeed) + FfmpegPlaybackArgs.DecodeLead(plan, work.Start);
    }

    /// <summary>
    ///     The transport's bounds for this chunk: stall = 2 × the longest segment's expected time + 10 s (plus its decode lead's
    ///     expected time — the node writes nothing while it decodes up to the chunk's first frame); long-polls no longer than it.
    /// </summary>
    private RemoteChunkTransportOptions TransportOptions(ChunkWork work, ChunkPlacement placement)
    {
        var stall = StallBound(_options, work, placement);
        var basis = _options.Transport ?? new RemoteChunkTransportOptions();
        // A raised wait ends stalls; a chunk still producing at the deadline it would have without the raise goes elsewhere then.
        var slow  = SlowProducerBound(_options, work, placement);
        return new RemoteChunkTransportOptions
        {
            SubmitTimeout        = basis.SubmitTimeout,
            LongPoll             = stall < basis.LongPoll ? stall : basis.LongPoll,
            StallTimeout         = stall,
            BodyTimeout          = basis.BodyTimeout,
            Retries              = basis.Retries,
            RetryDelay           = basis.RetryDelay,
            CancelTimeout        = basis.CancelTimeout,
            SlowProducerDeadline = slow?.Deadline,
            SlowProducerStall    = slow?.Stall ?? stall,
            Time                 = basis.Time,
        };
    }

    /// <summary> Maps the node's answer to the scheduler's outcome and tells placement what it learned. </summary>
    private ChunkOutcome Interpret(ChunkWork work, ChunkPlacement placement, VideoTranscodeSpec spec, RemoteChunkResult result)
    {
        var outcome = result.Outcome;
        var verdict = RemoteChunkVerdict.Delivered;
        var elsewhere = false;
        if (result.Refusal is { } refusal)
        {
            (verdict, elsewhere) = refusal.Error switch
            {
                NodeChunkErrors.Busy              => (RemoteChunkVerdict.Busy, true),
                NodeChunkErrors.Incompatible      => (RemoteChunkVerdict.Incompatible, true),
                NodeChunkErrors.SignatureMismatch => (RemoteChunkVerdict.SignatureGone, true),
                NodeChunkErrors.Unsupported       => (RemoteChunkVerdict.Unsupported, true),
                NodeChunkErrors.SourceUnavailable => (RemoteChunkVerdict.SourceUnavailable, true),
                NodeChunkErrors.SourceChanged or NodeChunkErrors.Unavailable => (RemoteChunkVerdict.Delivered, false),
                // No answer to the submit at all — the node is gone, like an unanswered pull, so its other running
                // chunks are given up at once (NodeUnreachable), not each after its own stall bound.
                RemoteChunkTransport.NoAnswer     => (RemoteChunkVerdict.NodeUnreachable, true),
                // A wrong secret, a gate closed since its advertisement, anything else: the node is out for a while.
                _                                 => (RemoteChunkVerdict.NodeFailed, true),
            };
        }
        else
        {
            switch (result.Failure)
            {
                case RemoteChunkFailure.Unreachable:
                    verdict   = RemoteChunkVerdict.NodeUnreachable;
                    elsewhere = true;
                    break;
                case RemoteChunkFailure.Transport:
                case RemoteChunkFailure.NodeStopped:
                // A node too slow for its chunk cools off, like one whose own deadline stopped the chunk (NodeStopped).
                case RemoteChunkFailure.Overdue:
                    verdict   = RemoteChunkVerdict.NodeFailed;
                    elsewhere = true;
                    break;
                case RemoteChunkFailure.InitRefused:
                    // Its init does not declare the open rung (another level, size or codec): never this producer for this rung kind.
                    verdict   = RemoteChunkVerdict.Unsupported;
                    elsewhere = true;
                    break;
            }
        }
        // A node's source_changed is its view of the file: the master's own view decides (for tokens too — a proxy that drops the
        // HEAD's length must not end every session of the file). Unchanged here ⇒ that node cannot read the source the way it was
        // offered.
        if (outcome.Kind == ChunkOutcomeKind.SourceChanged && LocalChunkExecutor.SourceDiffers(work.Primary.Input) == null)
        {
            verdict   = RemoteChunkVerdict.SourceUnavailable;
            elsewhere = true;
            outcome   = ChunkOutcome.Failure(placement.SharedPath ? "the node reads another version of the file on shared storage"
                                                                  : "the node reports a source change this server does not see", outcome.ElapsedMilliseconds);
        }
        // The other direction — the file was replaced while the node read it. The master's media source answers the
        // first changed read with 409 and revokes the file's tokens, so the node's ffmpeg just fails; the master's view says why.
        else if (outcome.Kind == ChunkOutcomeKind.Failed && result.Refusal == null && LocalChunkExecutor.SourceDiffers(work.Primary.Input) is { } changed)
        {
            verdict   = RemoteChunkVerdict.Delivered;
            elsewhere = false;
            outcome   = ChunkOutcome.Changed(changed) with { ElapsedMilliseconds = outcome.ElapsedMilliseconds };
        }
        // A producer already on one-segment chunks that still misses its forced IDR cannot make this rung: keep that
        // (node, encoder, pipeline) off it and produce the segment elsewhere (a multi-segment miss downgrades it in the scheduler) —
        // for a while (MissedForcedIdr expires), not for the node's whole uptime: the miss may be that source's.
        else if (outcome.Kind == ChunkOutcomeKind.Failed && work.End - work.Start <= 1 && result.Refusal == null
                 && outcome.Issues.Any(i => i.Kind == SplitterIssueKind.MissingSyncSample)
                 && !outcome.Issues.Any(i => i.LateStart && i.Segment == work.Start))
        {
            verdict   = RemoteChunkVerdict.MissedForcedIdr;
            elsewhere = true;
        }
        double? overhead = null;
        // A start that decoded a long lead first measured the source, not the node's overhead.
        if (result.FirstSegmentMilliseconds is { } first && result.SegmentsFetched > 0 && FfmpegPlaybackArgs.DecodeLead(work.Plan, work.Start) <= FfmpegPlaybackArgs.MaxSeekPreroll)
        {
            var plan = work.Plan;
            overhead = first / 1000.0 - plan.DurationOf(work.Start) / Math.Max(0.05, placement.ExpectedSpeed);
        }
        try { _placement?.Report(placement, verdict, overhead, spec); }
        catch (Exception ex) { _logger?.LogDebug(ex, "Cluster playback: placement feedback failed"); }
        if (elsewhere)
        {
            _logger?.LogInformation("Cluster playback: chunk {Chunk} on node {Node} ended without its segments ({Verdict}: {Error})",
                                    work.Id, placement.Producer, verdict, outcome.Error ?? result.Refusal?.Error);
            if (outcome.Kind != ChunkOutcomeKind.Stopped)
                outcome = (outcome.Kind == ChunkOutcomeKind.Failed ? outcome : ChunkOutcome.Failure(outcome.Error ?? "the node failed", outcome.ElapsedMilliseconds)) with { RetryElsewhere = true };
        }
        return outcome;
    }
}

/// <summary>
///     The engine's executor when cluster placement is on: a chunk placed on a node runs through
///     <see cref="RemoteChunkExecutor"/>, everything else (this host's transcode chunks, copy and audio runs) through
///     <see cref="LocalChunkExecutor"/> exactly as without placement.
/// </summary>
public sealed class PlacedChunkExecutor : IChunkExecutor
{
    private readonly IChunkExecutor _local;
    private readonly RemoteChunkExecutor _remote;

    /// <summary> Creates the dispatcher. </summary>
    /// <param name="local"> This host's executor. </param>
    /// <param name="remote"> The node executor. </param>
    public PlacedChunkExecutor(IChunkExecutor local, RemoteChunkExecutor remote)
    {
        ArgumentNullException.ThrowIfNull(local);
        ArgumentNullException.ThrowIfNull(remote);
        _local  = local;
        _remote = remote;
    }

    /// <inheritdoc/>
    public string Name => "placed";

    /// <inheritdoc/>
    public Task<ChunkOutcome> ExecuteAsync(ChunkWork work, ISegmentSink primary, ISegmentSink? secondary, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(work);
        return work.Placement is { Remote: true } && secondary == null
            ? _remote.ExecuteAsync(work, primary, cancellationToken)
            : _local.ExecuteAsync(work, primary, secondary, cancellationToken);
    }

    /// <inheritdoc/>
    /// <remarks> A chunk this dispatcher sends to a node has the node executor's own bound; any other, the local executor's. </remarks>
    public TimeSpan? StallBoundFor(ChunkWork work)
    {
        ArgumentNullException.ThrowIfNull(work);
        return work.Placement is { Remote: true } && work.Secondary == null ? _remote.StallBoundFor(work) : _local.StallBoundFor(work);
    }

    /// <inheritdoc/>
    /// <remarks> A chunk this dispatcher sent to a node is given up by the node executor; any other is the local executor's to ignore. </remarks>
    public void GiveUp(ChunkWork work, TimeSpan silent)
    {
        ArgumentNullException.ThrowIfNull(work);
        if (work.Placement is { Remote: true } && work.Secondary == null) _remote.GiveUp(work, silent);
        else _local.GiveUp(work, silent);
    }
}
