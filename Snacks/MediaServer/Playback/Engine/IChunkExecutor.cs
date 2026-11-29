using System.Security.Cryptography;
using Snacks.MediaServer.Playback.Ffmpeg;
using Snacks.MediaServer.Playback.Fmp4;
using Snacks.MediaServer.Playback.Planning;

namespace Snacks.MediaServer.Playback.Engine;

/******************************************************************
 *  Work description (the executor seam)
 ******************************************************************/

/// <summary>
///     One unit of production the scheduler hands to an <see cref="IChunkExecutor"/>: a rendition (plus, for the
///     single-demux Direct Stream run, an AAC rendition on a second output) and the segment range to produce. Pure data
///     — the same description serves the local executor and the remote one.
/// </summary>
/// <remarks>
///     <para><b>Ranges.</b> A transcode chunk produces <c>[Start, End)</c>; <c>Start</c> is always a
///     <c>SegmentPlan.ChunkStart</c> (on two-level plans the scheduler may start a chunk before the first segment it
///     needs and discard what it already has). A continuous run (copy video, audio) starts at <c>Start</c> and runs to
///     <c>End</c> (normally the plan's end); the engine stops it earlier by cancelling its token.</para>
///     <para><b>Remote seam.</b> A <c>RemoteChunkExecutor</c> implements <see cref="IChunkExecutor.ExecuteAsync"/> by
///     posting the work (rendition spec = the ChunkSpec, plan boundaries, range, source version → media-source token or
///     shared path) to a node and streaming the node's init and segments into the same <see cref="ISegmentSink"/>s; the
///     master keeps the claims, pacing, cache and waiters. Only transcode chunks are meant to leave the master: copy
///     runs are paced by backpressure through their sink, which a remote producer cannot honour cheaply.</para>
/// </remarks>
public sealed record ChunkWork
{
    /// <summary> Work id: <c>mc_</c> + 22 base62 characters (the node endpoints validate this shape). </summary>
    public required string Id { get; init; }

    /// <summary> The rendition written to the primary output. </summary>
    public required RenditionDescriptor Primary { get; init; }

    /// <summary>
    ///     An audio rendition written to the second output of a single-demux Direct Stream run: encoded to AAC, or a copied AAC
    ///     track.
    /// </summary>
    public RenditionDescriptor? Secondary { get; init; }

    /// <summary> Segment the producer starts at. </summary>
    public required int Start { get; init; }

    /// <summary> Exclusive end segment. </summary>
    public required int End { get; init; }

    /// <summary>
    ///     Where a local producer may put temporary files (splitter spill files, the FIFO of a single-demux run); the
    ///     engine passes a folder of the transcode cache, whose startup cleanup removes leftovers. Optional.
    /// </summary>
    public string? ScratchDirectory { get; init; }

    /// <summary>
    ///     Transcode chunks of a fixed plan without a keyframe index: seconds the producer seeks before the start boundary
    ///     (null = <c>FfmpegPlaybackArgs.FixedSeekPreroll</c>). The engine doubles it for a source whose chunk landed past
    ///     its boundary (a GOP longer than the preroll in a timestamp-searched container). It changes where
    ///     decoding begins, never the frames encoded, so it is not part of any cache key.
    /// </summary>
    public double? SeekPreroll { get; init; }

    /// <summary>
    ///     Where a transcode chunk runs (set by the scheduler when it starts the chunk on a placed slot); null = this host
    ///     without placement (continuous runs, engines built without one).
    /// </summary>
    public ChunkPlacement? Placement { get; init; }

    /// <summary> Whether this is a continuous run (copy video / audio) rather than a bounded transcode chunk. </summary>
    public bool Continuous => Primary.IsContinuous;

    /// <summary>
    ///     The plan the producer seeks by when it knows more than the rendition's own — the same boundaries
    ///     (the same key, playlist and segments) with the keyframe index's seek points (<see cref="SegmentPlan.SeekFrom"/>) that a
    ///     session created before the file's packet scan lacked. Null = <see cref="RenditionDescriptor.Plan"/>.
    /// </summary>
    public SegmentPlan? SeekPlan { get; init; }

    /// <summary> The plan the producer builds its arguments from: <see cref="SeekPlan"/>, else the rendition's. </summary>
    public SegmentPlan Plan => SeekPlan ?? Primary.Plan;

    /// <summary>
    ///     A sequential run (a transcode chunk to the plan's end or the next close keyframe, paced at
    ///     its window end) made on this host: its producer reports its decode position while it decodes its lead
    ///     (<see cref="Fmp4.ISegmentSink.DecodeProgress"/>) and reads a long forced-keyframe list from a file.
    /// </summary>
    public bool Sequential { get; init; }

    /// <summary> A new work id (128 bits of randomness in 22 base62 characters). </summary>
    public static string NewId() => "mc_" + Base62(22);

    internal static string Base62(int length)
    {
        const string alphabet = "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz";
        Span<char> chars = stackalloc char[length];
        for (var i = 0; i < length; i++) chars[i] = alphabet[RandomNumberGenerator.GetInt32(alphabet.Length)];
        return new string(chars);
    }
}

/// <summary> How a piece of work ended. </summary>
public enum ChunkOutcomeKind
{
    /// <summary> The producer exited cleanly and every segment it reached was written. </summary>
    Completed,

    /// <summary> The work was cancelled through its token (the engine stopped it on purpose, or it was shut down). </summary>
    Stopped,

    /// <summary> The producer failed, the splitter reported an issue, or the output could not be written. </summary>
    Failed,

    /// <summary>
    ///     The source on disk is no longer the version the work names (size or modification time differ — replaced in place
    ///     before the library noticed): nothing was produced. The engine ends the sessions reading it (<c>source_changed</c>).
    /// </summary>
    SourceChanged,

    /// <summary>
    ///     The work can never produce this rendition — its burn-in subtitle cannot be burned in
    ///     (<see cref="BurnInUnavailableException"/>). The engine stops the rendition; its segments answer
    ///     <see cref="SegmentWaitOutcome.Unavailable"/>.
    /// </summary>
    Unavailable,
}

/// <summary> What an executor reports back. </summary>
/// <param name="Kind"> Completed, stopped or failed. </param>
/// <param name="Error"> A one-line reason for a failure (splitter issues or the exception). </param>
/// <param name="Issues"> Splitter issues of every output. </param>
/// <param name="ExitCode"> The producer's exit code (−1 when it was killed or never ran). </param>
/// <param name="StandardError"> The bounded tail of the producer's diagnostics. </param>
/// <param name="ElapsedMilliseconds"> Wall time of the work. </param>
public sealed record ChunkOutcome(ChunkOutcomeKind Kind, string? Error, IReadOnlyList<SplitterIssue> Issues, int ExitCode,
                                  string StandardError, long ElapsedMilliseconds)
{
    /// <summary>
    ///     The <b>producer</b> failed, not the segments (a node that stopped answering, stalled, stopped the chunk or
    ///     refused it): the scheduler produces them again elsewhere at once and counts no failure against them (bounded per
    ///     segment), and placement keeps that node out for a while.
    /// </summary>
    public bool RetryElsewhere { get; init; }

    /// <summary> A stopped outcome. </summary>
    /// <param name="elapsed"> Wall time. </param>
    public static ChunkOutcome Stopped(long elapsed) => new(ChunkOutcomeKind.Stopped, null, [], -1, "", elapsed);

    /// <summary> A failed outcome. </summary>
    /// <param name="error"> Why. </param>
    /// <param name="elapsed"> Wall time. </param>
    /// <param name="standardError"> Producer diagnostics. </param>
    public static ChunkOutcome Failure(string error, long elapsed, string standardError = "") => new(ChunkOutcomeKind.Failed, error, [], -1, standardError, elapsed);

    /// <summary> A source-changed outcome. </summary>
    /// <param name="error"> What differs. </param>
    public static ChunkOutcome Changed(string error) => new(ChunkOutcomeKind.SourceChanged, error, [], -1, "", 0);

    /// <summary> An outcome that can never succeed for this rendition (its burn-in subtitle cannot be burned in). </summary>
    /// <param name="error"> Why. </param>
    /// <param name="elapsed"> Wall time. </param>
    public static ChunkOutcome Unavailable(string error, long elapsed) => new(ChunkOutcomeKind.Unavailable, error, [], -1, "", elapsed);
}

/******************************************************************
 *  Burn-in subtitles
 ******************************************************************/

/// <summary>
///     Supplies the per-chunk subtitle file of a burn-in chunk: the track is extracted once per (file version, track), and
///     each chunk gets a small re-timed <c>.sup</c> whose first display set is at or before the chunk's first output frame.
///     The local executor writes it next to its other scratch files; the remote executor sends the same bytes with the work.
/// </summary>
public interface IBurnInSubtitleSource
{
    /// <summary>
    ///     Writes the chunk's <c>.sup</c> for source times <c>[<paramref name="from"/>, <paramref name="to"/>)</c> into
    ///     <paramref name="directory"/>, waiting for the track's extraction when it is not done yet.
    /// </summary>
    /// <param name="input"> The video. </param>
    /// <param name="subtitle"> The burn-in track. </param>
    /// <param name="from"> Source time of the chunk's first output frame (its start boundary + the plan's origin). </param>
    /// <param name="to"> Source time the chunk reads to. </param>
    /// <param name="directory"> Scratch folder. </param>
    /// <param name="name"> A unique file name stem (the work id). </param>
    /// <param name="cancellationToken"> Stops the wait. </param>
    Task<BurnInChunk> PrepareChunkAsync(PlaybackInput input, BurnInSubtitle subtitle, double from, double to, string directory, string name,
                                        CancellationToken cancellationToken);
}

/// <summary>
///     The image subtitle a burn-in chunk needs cannot be burned in for good: the track is not PGS,
///     empty, malformed or over <c>PgsDisplaySets</c>' structure bounds. The engine stops producing the rendition and answers its
///     segments <c>422 subtitle_burnin_unavailable</c> instead of <c>503</c> forever.
/// </summary>
public sealed class BurnInUnavailableException : Exception
{
    /// <summary> Creates the exception. </summary>
    /// <param name="message"> Why (logged; never sent to a client). </param>
    /// <param name="inner"> The cause. </param>
    public BurnInUnavailableException(string message, Exception? inner = null) : base(message, inner) { }
}

/******************************************************************
 *  Executor
 ******************************************************************/

/// <summary>
///     Produces the segments of a <see cref="ChunkWork"/> into the sinks the engine provides. The local implementation
///     runs ffmpeg on this host (<see cref="LocalChunkExecutor"/>); a remote one has the same contract.
/// </summary>
/// <remarks>
///     Contract: write the init and every segment through the sinks (they make files appear atomically, update the
///     segment registry and may block to pace a continuous run); return when the producer is gone. Cancellation of
///     <c>cancellationToken</c> must stop the producer and end in <see cref="ChunkOutcomeKind.Stopped"/> — never leave a
///     process behind. Never throw for producer failures: report them as <see cref="ChunkOutcomeKind.Failed"/>.
/// </remarks>
public interface IChunkExecutor
{
    /// <summary> Name for diagnostics and metrics (<c>local</c>, a node name …). </summary>
    string Name { get; }

    /// <summary> Runs the work. </summary>
    /// <param name="work"> What to produce. </param>
    /// <param name="primary"> Sink of the primary output. </param>
    /// <param name="secondary"> Sink of the second output (required exactly when <see cref="ChunkWork.Secondary"/> is set). </param>
    /// <param name="cancellationToken"> Stops the work. </param>
    Task<ChunkOutcome> ExecuteAsync(ChunkWork work, ISegmentSink primary, ISegmentSink? secondary, CancellationToken cancellationToken);

    /// <summary>
    ///     How long this executor itself waits for <paramref name="work"/>'s next segment before it
    ///     gives the chunk up — a cluster node's segment wait (<c>RemoteChunkExecutor.StallBound</c>, which follows
    ///     <c>ClusterNodeSegmentTimeoutSeconds</c>) — or <see langword="null"/> when it has no such bound (this host's chunks). The
    ///     scheduler's stalled-producer check waits at least this long (plus a slack) for such a chunk, so the executor's own bound is
    ///     the one that ends it and the check stays a backstop.
    /// </summary>
    /// <param name="work"> A chunk this executor runs. </param>
    TimeSpan? StallBoundFor(ChunkWork work) => null;

    /// <summary>
    ///     The scheduler gives <paramref name="work"/> up: it runs on a cluster node that has delivered nothing for
    ///     <paramref name="silent"/> while a viewer needs its next file now, and something else can make it at once. The executor ends the
    ///     chunk without waiting for the node (its <c>DELETE</c> goes in the background), tells placement the node stalled, and returns a
    ///     failure to be made elsewhere (<see cref="ChunkOutcome.RetryElsewhere"/>). No-op by default (this host's chunks are never
    ///     given up this way).
    /// </summary>
    /// <param name="work"> A chunk this executor runs. </param>
    /// <param name="silent"> How long the node has delivered nothing (since the work was sent, or since its last file). </param>
    void GiveUp(ChunkWork work, TimeSpan silent) { }
}
