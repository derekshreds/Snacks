using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Snacks.MediaServer.Playback.Engine;
using Snacks.MediaServer.Playback.Ffmpeg;
using Snacks.MediaServer.Playback.Fmp4;
using Snacks.MediaServer.Playback.Keyframes;
using Snacks.MediaServer.Playback.Planning;
using Snacks.MediaServer.Playback.Playlists;

namespace Snacks.MediaServer.Realtime;

/******************************************************************
 *  Wire DTOs (node chunk protocol v1)
 ******************************************************************/

/// <summary>
///     The body of <c>POST /api/cluster/media-chunks</c>: one transcode chunk
///     the master decided — plan, range and the rung spec <b>as executed</b> by the chosen producer — for a node to run. The
///     node never recomputes a plan, a spec or a bitrate from the source (the master's scanned index decides them); it
///     rebuilds the argv with <c>FfmpegPlaybackArgs.TranscodeChunk</c> from exactly these values. Explicit DTOs, not the
///     engine records, so the wire format is versioned on its own (<see cref="ProtocolVersion"/>); the master also sends the
///     plan hash and the spec's canonical text, which the node recomputes — a lossy mapping on either side is refused.
/// </summary>
public sealed class NodeChunkWork
{
    /// <summary> <see cref="ClusterPlaybackProtocol.Version"/>. </summary>
    public int ProtocolVersion { get; set; }

    /// <summary> <see cref="ClusterPlaybackProtocol.CompatibilityId"/> of the master; the node refuses another one. </summary>
    public string CompatibilityId { get; set; } = "";

    /// <summary> The chunk id (<c>mc_</c> + 22 base62; the master's <see cref="ChunkWork.Id"/>). </summary>
    public string ChunkId { get; set; } = "";

    /// <summary> Which of the node's encoders runs it. </summary>
    public NodeChunkProducer Producer { get; set; } = new();

    /// <summary> Where the node reads the source. </summary>
    public NodeChunkSource Source { get; set; } = new();

    /// <summary> The session plan. </summary>
    public NodeChunkPlan Plan { get; set; } = new();

    /// <summary> <see cref="SegmentPlan.Hash"/> of <see cref="Plan"/> as the master computed it. </summary>
    public string PlanHash { get; set; } = "";

    /// <summary> First segment of the chunk. </summary>
    public int K { get; set; }

    /// <summary> Segments in the chunk (1–<see cref="NodeChunkLimits.MaxSegmentsPerChunk"/>). </summary>
    public int M { get; set; }

    /// <summary> The rung as executed (its <c>encoder</c> is the producer's). </summary>
    public NodeChunkSpec Spec { get; set; } = new();

    /// <summary> <see cref="VideoTranscodeSpec.Canonical"/> of <see cref="Spec"/> as the master computed it. </summary>
    public string SpecCanonical { get; set; } = "";

    /// <summary> <see cref="ChunkWork.SeekPreroll"/> (fixed plans without an index), or null. </summary>
    public double? SeekPreroll { get; set; }

    /// <summary> The chunk's re-timed <c>.sup</c> (burn-in rungs only; prepared on the master). </summary>
    public NodeChunkBurnIn? BurnIn { get; set; }

    /// <summary>
    ///     Seconds the chunk may run from the node's receipt (1–3600). Relative on purpose: two hosts'
    ///     clocks may differ; the master keeps the absolute expiry of its own media-source token.
    /// </summary>
    public int DeadlineSeconds { get; set; }
}

/// <summary> The producer of a chunk: one of the node's advertised encoder signatures. </summary>
public sealed class NodeChunkProducer
{
    /// <summary> <c>EncoderSignature.Id</c> the node advertised. </summary>
    public string SignatureId { get; set; } = "";

    /// <summary> Encoder name (<c>libx264</c>, <c>h264_videotoolbox</c>, <c>hevc_videotoolbox</c>). </summary>
    public string Encoder { get; set; } = "";

    /// <summary> The cluster device (<see cref="ClusterPlaybackProtocol.ClusterDeviceOf"/>). </summary>
    public string DeviceId { get; set; } = "";
}

/// <summary> The source version and how the node reaches it: exactly one of a shared path or a media-source token. </summary>
public sealed class NodeChunkSource
{
    /// <summary> The master's library file id. </summary>
    public int FileId { get; set; }

    /// <summary> Size in bytes of the version the plan was made for. </summary>
    public long Size { get; set; }

    /// <summary> Its last-write time (UTC ticks). </summary>
    public long MtimeUtcTicks { get; set; }

    /// <summary> The master's path of the file on shared storage (the node maps and validates it). </summary>
    public string? SharedPath { get; set; }

    /// <summary>
    ///     A media-source capability token (43 base64url characters). The node builds the URL itself from the master URL it
    ///     already heartbeats to (the master never names a host for the node's ffmpeg to fetch).
    /// </summary>
    public string? MediaSourceToken { get; set; }
}

/// <summary> <see cref="SegmentPlan"/> on the wire. </summary>
public sealed class NodeChunkPlan
{
    /// <summary> <c>copy</c>, <c>twoLevel</c> or <c>fixed</c>. </summary>
    public string Mode { get; set; } = "";

    /// <summary> <see cref="SegmentPlan.Duration"/>. </summary>
    public double Duration { get; set; }

    /// <summary> <see cref="SegmentPlan.Boundaries"/>. </summary>
    public double[] Boundaries { get; set; } = [];

    /// <summary> <see cref="SegmentPlan.KeyframeAt"/>. </summary>
    public double[] KeyframeAt { get; set; } = [];

    /// <summary> <see cref="SegmentPlan.ChunkStart"/>. </summary>
    public bool[] ChunkStart { get; set; } = [];

    /// <summary> <see cref="SegmentPlan.CopyIndex"/>. </summary>
    public int[] CopyIndex { get; set; } = [];

    /// <summary> <see cref="SegmentPlan.OpenGopAdjusted"/>. </summary>
    public bool OpenGopAdjusted { get; set; }

    /// <summary> <see cref="SegmentPlan.OpenGopUnadjusted"/>. </summary>
    public bool OpenGopUnadjusted { get; set; }

    /// <summary> <see cref="SegmentPlan.CloseKeyframe"/>. </summary>
    public bool[]? CloseKeyframe { get; set; }

    /// <summary> <see cref="SegmentPlan.SeekFrom"/>. </summary>
    public double[]? SeekFrom { get; set; }

    /// <summary> <see cref="SegmentPlan.Origin"/>. </summary>
    public double Origin { get; set; }

    /// <summary> <see cref="SegmentPlan.SeekBySearch"/>. </summary>
    public bool SeekBySearch { get; set; }

    /// <summary> <see cref="SegmentPlan.FrameRate"/>. </summary>
    public double? FrameRate { get; set; }
}

/// <summary> <see cref="VideoTranscodeSpec"/> on the wire (fully resolved). </summary>
public sealed class NodeChunkSpec
{
    /// <summary> <see cref="VideoTranscodeSpec.Encoder"/>. </summary>
    public string Encoder { get; set; } = "";

    /// <summary> <see cref="VideoTranscodeSpec.Width"/>. </summary>
    public int Width { get; set; }

    /// <summary> <see cref="VideoTranscodeSpec.Height"/>. </summary>
    public int Height { get; set; }

    /// <summary> <see cref="VideoTranscodeSpec.Bitrate"/>. </summary>
    public long Bitrate { get; set; }

    /// <summary> <see cref="VideoTranscodeSpec.Level"/>. </summary>
    public string Level { get; set; } = "";

    /// <summary> <see cref="VideoTranscodeSpec.FrameDecimation"/>. </summary>
    public int FrameDecimation { get; set; } = 1;

    /// <summary> <see cref="VideoTranscodeSpec.DecimationSpacing"/>. </summary>
    public double DecimationSpacing { get; set; }

    /// <summary> <see cref="VideoTranscodeSpec.Deinterlace"/>. </summary>
    public bool Deinterlace { get; set; }

    /// <summary> <see cref="ToneMappers.Name"/> of <see cref="VideoTranscodeSpec.ToneMapper"/> (<c>none</c> for SDR). </summary>
    public string ToneMapper { get; set; } = "none";

    /// <summary> <see cref="VideoTranscodeSpec.ColorPrimaries"/>. </summary>
    public string ColorPrimaries { get; set; } = "bt709";

    /// <summary> <see cref="VideoTranscodeSpec.ColorTransfer"/>. </summary>
    public string ColorTransfer { get; set; } = "bt709";

    /// <summary> <see cref="VideoTranscodeSpec.ColorSpace"/>. </summary>
    public string ColorSpace { get; set; } = "bt709";

    /// <summary> <see cref="VideoTranscodeSpec.BurnIn"/>, if any. </summary>
    public NodeChunkBurnInTrack? BurnIn { get; set; }

    /// <summary>
    ///     <see cref="VideoTranscodeSpec.Range"/> of an HDR rung (<c>pq</c>, <c>hlg</c>); omitted for SDR, so an SDR
    ///     chunk's work carries no range. A node of an older build ignores it, rebuilds the spec as SDR and refuses the chunk (its
    ///     spec text differs); the master gives HDR chunks only to nodes that advertise an HDR-tested HEVC encoder.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Range { get; set; }

    /// <summary> <see cref="VideoTranscodeSpec.VideoToolboxFrames"/> (omitted when false). </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool VideoToolboxFrames { get; set; }
}

/// <summary> <see cref="BurnInSubtitle"/> on the wire (identity only: the node gets the chunk's own <c>.sup</c> bytes). </summary>
public sealed class NodeChunkBurnInTrack
{
    /// <summary> <see cref="BurnInSubtitle.Id"/>. </summary>
    public string Id { get; set; } = "";

    /// <summary> <see cref="BurnInSubtitle.StreamIndex"/>. </summary>
    public int? StreamIndex { get; set; }

    /// <summary> <see cref="BurnInSubtitle.SidecarFile"/>. </summary>
    public string? SidecarFile { get; set; }

    /// <summary> <see cref="BurnInSubtitle.SidecarVersion"/>. </summary>
    public string? SidecarVersion { get; set; }

    /// <summary> <see cref="BurnInSubtitle.SidecarShiftSeconds"/>. </summary>
    public double SidecarShiftSeconds { get; set; }

    /// <summary> <see cref="BurnInSubtitle.SourceStartSeconds"/>. </summary>
    public double SourceStartSeconds { get; set; }

    /// <summary>
    ///     <see cref="BurnInSubtitle.Format"/> (<c>vobsub</c>, <c>dvb</c>); absent for PGS, so a PGS chunk's work
    ///     carries no format. A node offers the formats it takes in <c>NodePlaybackCapabilities.BurnInFormats</c>.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Format { get; set; }
}

/// <summary>
///     The chunk's re-timed PGS file, made on the master by <c>IBurnInSubtitleSource.PrepareChunkAsync</c> — or,
///     for a VobSub or DVB rung, the chunk's trimmed Matroska copy of the track.
/// </summary>
public sealed class NodeChunkBurnIn
{
    /// <summary> The chunk file's bytes (<c>.sup</c>, or Matroska for VobSub/DVB), base64 (≤ <see cref="NodeChunkLimits.MaxSupBytes"/> decoded). </summary>
    public string SupBase64 { get; set; } = "";

    /// <summary> <see cref="BurnInChunk.OffsetSeconds"/>. </summary>
    public double OffsetSeconds { get; set; }
}

/// <summary> How a node chunk ended (<see cref="ChunkOutcome"/> on the wire; the stderr tail is redacted). </summary>
public sealed class NodeChunkOutcomeDto
{
    /// <summary> <c>completed</c>, <c>stopped</c>, <c>failed</c>, <c>sourceChanged</c> or <c>unavailable</c>. </summary>
    public string Kind { get; set; } = "";

    /// <summary> <see cref="ChunkOutcome.Error"/>. </summary>
    public string? Error { get; set; }

    /// <summary> <see cref="ChunkOutcome.Issues"/>. </summary>
    public List<NodeChunkIssueDto> Issues { get; set; } = [];

    /// <summary> <see cref="ChunkOutcome.ExitCode"/>. </summary>
    public int ExitCode { get; set; } = -1;

    /// <summary> <see cref="ChunkOutcome.StandardError"/> (bounded; the media-source token is redacted). </summary>
    public string StandardError { get; set; } = "";

    /// <summary> <see cref="ChunkOutcome.ElapsedMilliseconds"/> on the node. </summary>
    public long ElapsedMilliseconds { get; set; }
}

/// <summary> <see cref="SplitterIssue"/> on the wire. </summary>
public sealed class NodeChunkIssueDto
{
    /// <summary> <see cref="SplitterIssueKind"/> name. </summary>
    public string Kind { get; set; } = "";

    /// <summary> Detail. </summary>
    public string Message { get; set; } = "";

    /// <summary> The segment concerned. </summary>
    public int? Segment { get; set; }

    /// <summary> Start mismatch: where the run started. </summary>
    public double? Actual { get; set; }

    /// <summary> Start mismatch: where it should have. </summary>
    public double? Expected { get; set; }
}

/// <summary> <c>GET /api/cluster/media-chunks/{chunkId}</c>. </summary>
public sealed class NodeChunkStatusDto
{
    /// <summary> The chunk id. </summary>
    public string ChunkId { get; set; } = "";

    /// <summary> <c>running</c> or <c>ended</c>. </summary>
    public string State { get; set; } = "";

    /// <summary> First segment. </summary>
    public int Start { get; set; }

    /// <summary> Exclusive end segment. </summary>
    public int End { get; set; }

    /// <summary> Whether the init is ready. </summary>
    public bool Init { get; set; }

    /// <summary> Segments ready, in order. </summary>
    public List<int> Segments { get; set; } = [];

    /// <summary> The outcome once ended. </summary>
    public NodeChunkOutcomeDto? Outcome { get; set; }
}

/// <summary> Every non-2xx body of the node chunk routes and the media source. </summary>
public sealed class NodeChunkErrorBody
{
    /// <summary> One of <see cref="NodeChunkErrors"/>. </summary>
    public string Error { get; set; } = "";

    /// <summary> Why, for logs (never a path, a token or the secret). </summary>
    public string? Detail { get; set; }

    /// <summary> <c>503 busy</c>: what is full (<c>chunks</c>, <c>device</c>, <c>disk</c>, <c>testing</c>). </summary>
    public string? Reason { get; set; }

    /// <summary> Terminal segment answers: how the chunk ended. </summary>
    public NodeChunkOutcomeDto? Outcome { get; set; }
}

/// <summary> <c>202</c> of <c>POST /api/cluster/media-chunks</c>. </summary>
public sealed class NodeChunkAccepted
{
    /// <summary> The chunk id. </summary>
    public string ChunkId { get; set; } = "";

    /// <summary> Whether a chunk with this id already ran or runs (a repeated POST): nothing new was started. </summary>
    public bool Existing { get; set; }
}

/******************************************************************
 *  Protocol constants
 ******************************************************************/

/// <summary>
///     Error codes of the node chunk routes and the media source (the <c>error</c> member), shared by the node and the master's
///     client so both sides read one scheme (documented in the cluster-internal API).
/// </summary>
public static class NodeChunkErrors
{
    /// <summary> 400: malformed body, id or segment index. </summary>
    public const string BadRequest = "bad_request";

    /// <summary> 413: the body is over <see cref="NodeChunkLimits.MaxBodyBytes"/>. </summary>
    public const string TooLarge = "too_large";

    /// <summary> 409: another protocol, compatibility id, plan hash or spec text (master and node builds differ). Never retry on this node until its advertisement changes. </summary>
    public const string Incompatible = "incompatible";

    /// <summary> 409: the producer signature is not one this node has now (ffmpeg changed since its advertisement) or it is unusable. Re-read the advertisement. </summary>
    public const string SignatureMismatch = "signature_mismatch";

    /// <summary> 409: the rung needs a tone mapper, filter or overlay this node has not validated. Never place such a rung here. </summary>
    public const string Unsupported = "unsupported";

    /// <summary> 409: the source differs from the version the work names (shared path: the node's view; media source: the master's). </summary>
    public const string SourceChanged = "source_changed";

    /// <summary> 409: the node cannot read the source this way (shared path refused, master URL unknown or unreachable, token refused). Try the other access. </summary>
    public const string SourceUnavailable = "source_unavailable";

    /// <summary> 409 on a segment, init or status: the chunk failed before producing it (<c>outcome</c> says why). </summary>
    public const string Failed = "failed";

    /// <summary> 410: the chunk was stopped (cancelled, deadline, node stopping) before producing it. </summary>
    public const string Stopped = "stopped";

    /// <summary> 422: the burn-in subtitle cannot be burned in (terminal; no retry anywhere). </summary>
    public const string Unavailable = "unavailable";

    /// <summary> 503: the node is full or not ready (<c>reason</c>); retry elsewhere or later. </summary>
    public const string Busy = "busy";

    /// <summary> 404: unknown chunk (never accepted, expired or deleted), segment outside the chunk, or an unknown/expired media-source token. </summary>
    public const string NotFound = "not_found";
}

/// <summary> <c>reason</c> values of <c>503 busy</c>. </summary>
public static class NodeChunkBusyReasons
{
    /// <summary> As many chunks run as the node advertises (<c>maxConcurrentChunks</c>). </summary>
    public const string Chunks = "chunks";

    /// <summary> The producer's device has no free playback slot (its <c>maxConcurrency</c> or session limit). </summary>
    public const string Device = "device";

    /// <summary> The node's chunk output would exceed its disk cap. </summary>
    public const string Disk = "disk";

    /// <summary> The node is still self-testing its encoders. </summary>
    public const string Testing = "testing";
}

/// <summary> Response headers of the node's init and segment answers. </summary>
public static class NodeChunkHeaders
{
    /// <summary> SHA-256 of the body (64 lower-case hex). </summary>
    public const string ContentSha256 = "X-Snacks-Content-Sha256";

    /// <summary> Init: <c>PlaybackScheduler.ContentHash</c> (16 hex) — the producer init's identity. </summary>
    public const string InitHash = "X-Snacks-Init-Hash";

    /// <summary> Segment: <see cref="SplitSegmentInfo"/> as <c>index;bytes;samples;firstPts;duration;planStart;sync;elapsedMs;bmdt</c> (invariant). </summary>
    public const string SegmentInfo = "X-Snacks-Segment-Info";
}

/// <summary> Bounds of the node chunk protocol. </summary>
public static class NodeChunkLimits
{
    /// <summary> Largest <c>POST</c> body (a 2 MB <c>.sup</c> is ≈ 2.7 MB of base64). </summary>
    public const int MaxBodyBytes = 4 * 1024 * 1024;

    /// <summary> Largest burn-in <c>.sup</c> (decoded). </summary>
    public const int MaxSupBytes = 2 * 1024 * 1024;

    /// <summary> Most segments one chunk may produce. </summary>
    public const int MaxSegmentsPerChunk = 64;

    /// <summary> Most segments a plan may have. </summary>
    public const int MaxPlanSegments = 100_000;

    /// <summary> Longest a long-poll waits before <c>204</c>. </summary>
    public static readonly TimeSpan LongPoll = TimeSpan.FromSeconds(20);

    /// <summary> Largest init the master accepts. </summary>
    public const int MaxInitBytes = 1024 * 1024;

    /// <summary> Largest segment the master accepts (a 4 s segment at 400 Mb/s is 200 MB). </summary>
    public const long MaxSegmentBytes = 512L * 1024 * 1024;
}

/******************************************************************
 *  Mapping and validation
 ******************************************************************/

/// <summary> A <see cref="NodeChunkWork"/> the node validated and turned back into engine values. </summary>
/// <param name="ChunkId"> The chunk id. </param>
/// <param name="Producer"> The producer. </param>
/// <param name="Version"> The source version. </param>
/// <param name="SharedPath"> The master's shared path, or null. </param>
/// <param name="MediaSourceToken"> The media-source token, or null. </param>
/// <param name="Plan"> The plan. </param>
/// <param name="K"> First segment. </param>
/// <param name="M"> Segment count. </param>
/// <param name="Spec"> The rung as executed. </param>
/// <param name="SeekPreroll"> The seek preroll, or null. </param>
/// <param name="Sup"> The burn-in <c>.sup</c> bytes, or null. </param>
/// <param name="SupOffsetSeconds"> Their offset. </param>
/// <param name="Deadline"> How long the chunk may run. </param>
public sealed record DecodedNodeChunk(string ChunkId, NodeChunkProducer Producer, SourceVersion Version, string? SharedPath, string? MediaSourceToken,
                                      SegmentPlan Plan, int K, int M, VideoTranscodeSpec Spec, double? SeekPreroll, byte[]? Sup, double SupOffsetSeconds,
                                      TimeSpan Deadline)
{
    /// <summary> Exclusive end segment. </summary>
    public int End => K + M;
}

/// <summary> Why a node refuses work: an HTTP status and one of <see cref="NodeChunkErrors"/>. </summary>
/// <param name="Status"> HTTP status. </param>
/// <param name="Error"> Error code. </param>
/// <param name="Detail"> Why (no paths, tokens or secrets). </param>
/// <param name="Reason"> <c>503 busy</c>: what is full. </param>
public sealed record NodeChunkRefusal(int Status, string Error, string Detail, string? Reason = null)
{
    internal static NodeChunkRefusal Bad(string detail) => new(400, NodeChunkErrors.BadRequest, detail);

    internal static NodeChunkRefusal Incompatible(string detail) => new(409, NodeChunkErrors.Incompatible, detail);
}

/// <summary>
///     The node chunk protocol's mapping between engine values and the wire: the master builds a
///     <see cref="NodeChunkWork"/> from its <see cref="ChunkWork"/> (<see cref="Create"/>); the node validates one and gets the
///     engine values back (<see cref="Decode"/>) — every number finite and in range, every name that reaches an ffmpeg filter
///     graph from a closed alphabet, array lengths consistent, and the recomputed plan hash and spec text equal to what the
///     master sent. Pure.
/// </summary>
public static partial class NodeChunkWire
{
    /// <summary> JSON options of the protocol (camelCase, case-insensitive reads, no trailing commas or comments). </summary>
    public static JsonSerializerOptions Json { get; } = new()
    {
        PropertyNamingPolicy        = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition      = JsonIgnoreCondition.WhenWritingNull,
        MaxDepth                    = 16,
    };

    /// <summary> Whether <paramref name="id"/> is a chunk id (<c>mc_</c> + 22 base62) — checked before any filesystem use. </summary>
    /// <param name="id"> A candidate. </param>
    public static bool IsChunkId(string? id) => id != null && ChunkIdPattern().IsMatch(id);

    /// <summary> Whether <paramref name="token"/> has the media-source token shape (43 base64url characters). </summary>
    /// <param name="token"> A candidate. </param>
    public static bool IsTokenShape(string? token) => token != null && TokenPattern().IsMatch(token);

    // \z, never $: $ also matches before a trailing newline ("mc_…\n" would pass).
    /// <summary> Whether <paramref name="bytes"/> start with the EBML magic of a Matroska file. </summary>
    internal static bool IsMatroska(ReadOnlySpan<byte> bytes) => bytes.Length >= 16 && bytes[0] == 0x1A && bytes[1] == 0x45 && bytes[2] == 0xDF && bytes[3] == 0xA3;

    [GeneratedRegex("^mc_[A-Za-z0-9]{22}\\z", RegexOptions.CultureInvariant)]
    private static partial Regex ChunkIdPattern();

    [GeneratedRegex("^[A-Za-z0-9_-]{43}\\z", RegexOptions.CultureInvariant)]
    private static partial Regex TokenPattern();

    [GeneratedRegex("^[A-Za-z0-9_-]{1,64}\\z", RegexOptions.CultureInvariant)]
    private static partial Regex IdentifierPattern();

    [GeneratedRegex("^[a-z0-9-]{1,24}\\z", RegexOptions.CultureInvariant)]
    private static partial Regex ColourTagPattern();

    [GeneratedRegex("^[1-6](\\.[0-9])?\\z", RegexOptions.CultureInvariant)]
    private static partial Regex LevelPattern();

    [GeneratedRegex("^[0-9]{1,20}-[0-9]{1,20}\\z", RegexOptions.CultureInvariant)]
    private static partial Regex SidecarVersionPattern();

    [GeneratedRegex("^[A-Za-z0-9._-]{1,64}\\z", RegexOptions.CultureInvariant)]
    private static partial Regex BurnInIdPattern();

    /// <summary>
    ///     The encoders a node may be asked to run (those with playback argv): libx264, VideoToolbox and the
    ///     GPU vendors' (<see cref="PlaybackEncoders.GpuVendors"/>), which a node offers only once its self-test passed.
    /// </summary>
    public static IReadOnlySet<string> Encoders { get; } = new HashSet<string>(
        [PlaybackEncoders.Libx264, PlaybackEncoders.VideoToolboxH264, PlaybackEncoders.VideoToolboxHevc, .. PlaybackEncoders.GpuVendors], StringComparer.Ordinal);

    /// <summary> Wire name of a plan mode. </summary>
    /// <param name="mode"> A mode. </param>
    public static string ModeName(SegmentPlanMode mode) => mode switch
    {
        SegmentPlanMode.Copy     => "copy",
        SegmentPlanMode.TwoLevel => "twoLevel",
        _                        => "fixed",
    };

    /******************************************************************
     *  Master side
     ******************************************************************/

    /// <summary>
    ///     The wire work of a transcode <paramref name="work"/> for one producer (master side). <paramref name="work"/>'s
    ///     transcode spec is the rung <b>as executed</b>: its encoder must be <paramref name="producer"/>'s.
    /// </summary>
    /// <param name="work"> The scheduler's chunk (a bounded transcode chunk). </param>
    /// <param name="producer"> The node's encoder signature that runs it. </param>
    /// <param name="source"> How the node reads the source (the version is taken from <paramref name="work"/>). </param>
    /// <param name="sup"> The chunk's <c>.sup</c> bytes (burn-in rungs only). </param>
    /// <param name="supOffsetSeconds"> Their offset (<see cref="BurnInChunk.OffsetSeconds"/>). </param>
    /// <param name="deadline"> How long the chunk may run on the node. </param>
    /// <exception cref="ArgumentException"> Not a transcode chunk, the encoder differs from the producer's, or the burn-in bytes do not match the spec. </exception>
    public static NodeChunkWork Create(ChunkWork work, NodeChunkProducer producer, NodeChunkSource source, byte[]? sup, double supOffsetSeconds, TimeSpan deadline)
    {
        ArgumentNullException.ThrowIfNull(work);
        ArgumentNullException.ThrowIfNull(producer);
        ArgumentNullException.ThrowIfNull(source);
        if (work.Primary.Kind != RenditionKind.VideoTranscode || work.Primary.Transcode is not { } spec || work.Secondary != null)
            throw new ArgumentException("Only transcode chunks run on nodes (copy and audio runs stay on the master).", nameof(work));
        if (spec.Encoder != producer.Encoder) throw new ArgumentException("The spec's encoder must be the producer's (the rung as executed).", nameof(producer));
        if ((spec.BurnIn == null) != (sup == null)) throw new ArgumentException("A burn-in rung needs its chunk's .sup, and only a burn-in rung takes one.", nameof(sup));
        var plan = work.Plan;                                      // with the index's seek points once known
        var version = work.Primary.Input.Version;
        return new NodeChunkWork
        {
            ProtocolVersion = ClusterPlaybackProtocol.Version,
            CompatibilityId = ClusterPlaybackProtocol.CompatibilityId,
            ChunkId         = work.Id,
            Producer        = new NodeChunkProducer { SignatureId = producer.SignatureId, Encoder = producer.Encoder, DeviceId = producer.DeviceId },
            Source          = new NodeChunkSource
            {
                FileId = version.FileId, Size = version.Size, MtimeUtcTicks = version.Mtime,
                SharedPath = source.SharedPath, MediaSourceToken = source.MediaSourceToken,
            },
            Plan = new NodeChunkPlan
            {
                Mode              = ModeName(plan.Mode),
                Duration          = plan.Duration,
                Boundaries        = plan.Boundaries.ToArray(),
                KeyframeAt        = plan.KeyframeAt.ToArray(),
                ChunkStart        = plan.ChunkStart.ToArray(),
                CopyIndex         = plan.CopyIndex.ToArray(),
                OpenGopAdjusted   = plan.OpenGopAdjusted,
                OpenGopUnadjusted = plan.OpenGopUnadjusted,
                CloseKeyframe     = plan.CloseKeyframe?.ToArray(),
                SeekFrom          = plan.SeekFrom?.ToArray(),
                Origin            = plan.Origin,
                SeekBySearch      = plan.SeekBySearch,
                FrameRate         = plan.FrameRate,
            },
            PlanHash      = work.Primary.PlanHash,
            K             = work.Start,
            M             = work.End - work.Start,
            Spec          = SpecOf(spec),
            SpecCanonical = spec.Canonical,
            SeekPreroll   = work.SeekPreroll,
            BurnIn        = sup == null ? null : new NodeChunkBurnIn { SupBase64 = Convert.ToBase64String(sup), OffsetSeconds = supOffsetSeconds },
            DeadlineSeconds = (int)Math.Clamp(Math.Ceiling(deadline.TotalSeconds), 1, 3600),
        };
    }

    private static NodeChunkSpec SpecOf(VideoTranscodeSpec spec) => new()
    {
        Encoder           = spec.Encoder,
        Width             = spec.Width,
        Height            = spec.Height,
        Bitrate           = spec.Bitrate,
        Level             = spec.Level,
        FrameDecimation   = spec.FrameDecimation,
        DecimationSpacing = spec.DecimationSpacing,
        Deinterlace       = spec.Deinterlace,
        ToneMapper        = ToneMappers.Name(spec.ToneMapper),
        ColorPrimaries    = spec.ColorPrimaries,
        ColorTransfer     = spec.ColorTransfer,
        ColorSpace        = spec.ColorSpace,
        BurnIn            = spec.BurnIn is not { } burnIn ? null : new NodeChunkBurnInTrack
        {
            Id = burnIn.Id, StreamIndex = burnIn.StreamIndex, SidecarFile = burnIn.SidecarFile, SidecarVersion = burnIn.SidecarVersion,
            SidecarShiftSeconds = burnIn.SidecarShiftSeconds, SourceStartSeconds = burnIn.SourceStartSeconds,
            Format = burnIn.Format == BurnInFormat.Pgs ? null : BurnInSubtitle.FormatName(burnIn.Format),
        },
        Range              = RangeName(spec.Range),
        VideoToolboxFrames = spec.VideoToolboxFrames,
    };

    /// <summary> The wire name of an HDR rung's range (<c>pq</c>, <c>hlg</c>); null for SDR. </summary>
    private static string? RangeName(VideoRange range) => range switch
    {
        VideoRange.Pq  => "pq",
        VideoRange.Hlg => "hlg",
        _              => null,
    };

    /******************************************************************
     *  Node side
     ******************************************************************/

    /// <summary>
    ///     Validates <paramref name="wire"/> and maps it back to engine values (node side), or says why not: <c>400</c> for
    ///     anything malformed or out of range, <c>409 incompatible</c> for another protocol, build or a lossy mapping,
    ///     <c>409 unsupported</c> for an encoder no node runs, <c>422 unavailable</c> for a <c>.sup</c> that is not PGS.
    /// </summary>
    /// <param name="wire"> The posted work (null = an empty body). </param>
    /// <param name="refusal"> Why it was refused. </param>
    public static DecodedNodeChunk? Decode(NodeChunkWork? wire, out NodeChunkRefusal? refusal)
    {
        refusal = null;
        try
        {
            return DecodeCore(wire, out refusal);
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException or OverflowException or InvalidOperationException)
        {
            refusal = NodeChunkRefusal.Bad("the work is malformed");
            return null;
        }
    }

    private static DecodedNodeChunk? DecodeCore(NodeChunkWork? wire, out NodeChunkRefusal? refusal)
    {
        refusal = null;
        if (wire == null) { refusal = NodeChunkRefusal.Bad("no work"); return null; }
        if (wire.ProtocolVersion != ClusterPlaybackProtocol.Version) { refusal = NodeChunkRefusal.Incompatible("another chunk protocol version"); return null; }
        if (!string.Equals(wire.CompatibilityId, ClusterPlaybackProtocol.CompatibilityId, StringComparison.Ordinal))
        {
            refusal = NodeChunkRefusal.Incompatible("another master build (compatibility id)");
            return null;
        }
        if (!IsChunkId(wire.ChunkId)) { refusal = NodeChunkRefusal.Bad("chunkId must be mc_ + 22 base62 characters"); return null; }

        // Producer.
        var producer = wire.Producer;
        if (producer == null || !IdentifierPattern().IsMatch(producer.SignatureId ?? "") || string.IsNullOrEmpty(producer.Encoder) || string.IsNullOrEmpty(producer.DeviceId))
        {
            refusal = NodeChunkRefusal.Bad("producer must name a signature id, an encoder and a device");
            return null;
        }
        if (!Encoders.Contains(producer.Encoder)) { refusal = new NodeChunkRefusal(409, NodeChunkErrors.Unsupported, "no playback argv for this encoder"); return null; }
        if (!ClusterPlaybackProtocol.DeviceRunsEncoder(producer.DeviceId, producer.Encoder)) { refusal = NodeChunkRefusal.Bad("producer.deviceId is not the encoder's device"); return null; }

        // Source.
        var source = wire.Source;
        if (source == null || source.FileId <= 0 || source.Size < 0 || source.MtimeUtcTicks <= 0)
        {
            refusal = NodeChunkRefusal.Bad("source must name a file id, size and modification time");
            return null;
        }
        var shared = !string.IsNullOrEmpty(source.SharedPath);
        var token  = !string.IsNullOrEmpty(source.MediaSourceToken);
        if (shared == token) { refusal = NodeChunkRefusal.Bad("source needs exactly one of sharedPath or mediaSourceToken"); return null; }
        if (shared && (source.SharedPath!.Length > 4096 || source.SharedPath.Contains('\0') || !Path.IsPathFullyQualified(source.SharedPath)))
        {
            refusal = NodeChunkRefusal.Bad("sharedPath must be an absolute path");
            return null;
        }
        if (token && !IsTokenShape(source.MediaSourceToken)) { refusal = NodeChunkRefusal.Bad("mediaSourceToken must be 43 base64url characters"); return null; }

        // Plan.
        var plan = PlanOf(wire.Plan, out var planError);
        if (plan == null) { refusal = NodeChunkRefusal.Bad(planError!); return null; }
        if (!string.Equals(plan.Hash, wire.PlanHash, StringComparison.Ordinal)) { refusal = NodeChunkRefusal.Incompatible("the plan hash differs (plan mapping)"); return null; }
        if (wire.K < 0 || wire.K >= plan.Count || wire.M < 1 || wire.M > NodeChunkLimits.MaxSegmentsPerChunk || (long)wire.K + wire.M > plan.Count)
        {
            refusal = NodeChunkRefusal.Bad($"k and m must give 1–{NodeChunkLimits.MaxSegmentsPerChunk} segments inside the plan");
            return null;
        }
        if (wire.SeekPreroll is { } preroll && !(double.IsFinite(preroll) && preroll > 0 && preroll <= FfmpegPlaybackArgs.MaxSeekPreroll))
        {
            refusal = NodeChunkRefusal.Bad("seekPreroll must be in (0, 60] seconds");
            return null;
        }
        if (wire.DeadlineSeconds is < 1 or > 3600) { refusal = NodeChunkRefusal.Bad("deadlineSeconds must be 1–3600"); return null; }

        // Spec.
        var spec = SpecFrom(wire.Spec, out var specError);
        if (spec == null) { refusal = NodeChunkRefusal.Bad(specError!); return null; }
        if (spec.Encoder != producer.Encoder) { refusal = NodeChunkRefusal.Bad("spec.encoder must be the producer's encoder"); return null; }
        if (!string.Equals(spec.Canonical, wire.SpecCanonical, StringComparison.Ordinal)) { refusal = NodeChunkRefusal.Incompatible("the spec text differs (spec mapping)"); return null; }
        if (spec.Deinterlace && spec.ToneMapper == ToneMapper.VideoToolbox) { refusal = NodeChunkRefusal.Bad("a deinterlaced rung is never tone-mapped on VideoToolbox frames"); return null; }

        // Burn-in.
        byte[]? sup = null;
        double offset = 0;
        if ((spec.BurnIn == null) != (wire.BurnIn == null)) { refusal = NodeChunkRefusal.Bad("burnIn must be sent exactly for a burn-in rung"); return null; }
        if (wire.BurnIn is { } burnIn)
        {
            if (burnIn.SupBase64 is not { Length: > 0 and <= (NodeChunkLimits.MaxSupBytes / 3 + 1) * 4 })
            {
                refusal = new NodeChunkRefusal(413, NodeChunkErrors.TooLarge, "the burn-in .sup is empty or over 2 MB");
                return null;
            }
            sup = Convert.FromBase64String(burnIn.SupBase64);
            if (sup.Length > NodeChunkLimits.MaxSupBytes) { refusal = new NodeChunkRefusal(413, NodeChunkErrors.TooLarge, "the burn-in .sup is over 2 MB"); return null; }
            if (!(double.IsFinite(burnIn.OffsetSeconds) && burnIn.OffsetSeconds >= 0 && burnIn.OffsetSeconds < 1e7))
            {
                refusal = NodeChunkRefusal.Bad("burnIn.offsetSeconds must be a finite non-negative time");
                return null;
            }
            // Every PGS segment starts with the "PG" magic, every Matroska file with the EBML magic: a chunk file that is not what
            // its rung's format says can never be burned in (terminal, like the master's BurnInUnavailableException).
            if (spec.BurnIn!.Matroska ? !IsMatroska(sup) : sup.Length < 13 || sup[0] != (byte)'P' || sup[1] != (byte)'G')
            {
                refusal = new NodeChunkRefusal(422, NodeChunkErrors.Unavailable,
                                               spec.BurnIn.Matroska ? "the burn-in subtitle is not a Matroska file" : "the burn-in subtitle is not a PGS stream");
                return null;
            }
            offset = burnIn.OffsetSeconds;
        }

        return new DecodedNodeChunk(wire.ChunkId, new NodeChunkProducer { SignatureId = producer.SignatureId!, Encoder = producer.Encoder, DeviceId = producer.DeviceId },
                                    new SourceVersion(source.FileId, source.Size, source.MtimeUtcTicks),
                                    shared ? source.SharedPath : null, token ? source.MediaSourceToken : null,
                                    plan, wire.K, wire.M, spec, wire.SeekPreroll, sup, offset, TimeSpan.FromSeconds(wire.DeadlineSeconds));
    }

    private static SegmentPlan? PlanOf(NodeChunkPlan? wire, out string? error)
    {
        error = null;
        if (wire == null) { error = "plan is required"; return null; }
        SegmentPlanMode mode;
        switch (wire.Mode)
        {
            case "copy": mode = SegmentPlanMode.Copy; break;
            case "twoLevel": mode = SegmentPlanMode.TwoLevel; break;
            case "fixed": mode = SegmentPlanMode.Fixed; break;
            default: error = "plan.mode must be copy, twoLevel or fixed"; return null;
        }
        var count = wire.Boundaries?.Length ?? 0;
        if (count is < 1 or > NodeChunkLimits.MaxPlanSegments) { error = $"plan.boundaries must have 1–{NodeChunkLimits.MaxPlanSegments} entries"; return null; }
        if (wire.KeyframeAt?.Length != count || wire.ChunkStart?.Length != count || wire.CopyIndex?.Length != count
            || (wire.CloseKeyframe != null && wire.CloseKeyframe.Length != count) || (wire.SeekFrom != null && wire.SeekFrom.Length != count))
        {
            error = "every plan array must have one entry per boundary";
            return null;
        }
        if (!Finite(wire.Duration) || !Finite(wire.Origin) || wire.Origin < 0 || (wire.FrameRate is { } fps && !(Finite(fps) && fps > 0 && fps <= 1000)))
        {
            error = "plan.duration, origin and frameRate must be finite (origin ≥ 0, 0 < frameRate ≤ 1000)";
            return null;
        }
        var boundaries = wire.Boundaries!;
        if (boundaries[0] != 0) { error = "plan.boundaries[0] must be 0"; return null; }
        for (var n = 0; n < count; n++)
        {
            if (!Finite(boundaries[n]) || (n > 0 && !(boundaries[n] > boundaries[n - 1])) || !Finite(wire.KeyframeAt![n])
                || wire.CopyIndex![n] < 0 || wire.CopyIndex[n] >= count || (wire.SeekFrom is { } from && !Finite(from[n])))
            {
                error = "plan boundaries must ascend and every value must be finite and in range";
                return null;
            }
        }
        if (!(wire.Duration > boundaries[^1])) { error = "plan.duration must end after the last boundary"; return null; }
        if (!wire.ChunkStart![0]) { error = "plan.chunkStart[0] must be true"; return null; }
        return new SegmentPlan
        {
            Mode              = mode,
            Duration          = wire.Duration,
            Boundaries        = boundaries.ToArray(),
            KeyframeAt        = wire.KeyframeAt!.ToArray(),
            ChunkStart        = wire.ChunkStart.ToArray(),
            CopyIndex         = wire.CopyIndex!.ToArray(),
            OpenGopAdjusted   = wire.OpenGopAdjusted,
            OpenGopUnadjusted = wire.OpenGopUnadjusted,
            CloseKeyframe     = wire.CloseKeyframe?.ToArray(),
            SeekFrom          = wire.SeekFrom?.ToArray(),
            Origin            = wire.Origin,
            SeekBySearch      = wire.SeekBySearch,
            FrameRate         = wire.FrameRate,
        };
    }

    private static VideoTranscodeSpec? SpecFrom(NodeChunkSpec? wire, out string? error)
    {
        error = null;
        if (wire == null) { error = "spec is required"; return null; }
        if (!Encoders.Contains(wire.Encoder ?? "")) { error = "spec.encoder is not a playback encoder"; return null; }
        if (wire.Width is < 16 or > 8192 || wire.Height is < 16 or > 8192 || wire.Width % 2 != 0 || wire.Height % 2 != 0)
        {
            error = "spec width and height must be even, 16–8192";
            return null;
        }
        if (wire.Bitrate is < 10_000 or > 1_000_000_000) { error = "spec.bitrate must be 10 kb/s–1 Gb/s"; return null; }
        if (!LevelPattern().IsMatch(wire.Level ?? "")) { error = "spec.level must look like 4.0"; return null; }
        if (wire.FrameDecimation is < 1 or > 16 || !Finite(wire.DecimationSpacing) || wire.DecimationSpacing is < 0 or > 1)
        {
            error = "spec decimation must be 1–16 with a spacing of 0–1 s";
            return null;
        }
        // Colour tags reach the filter graph (setparams=…): a closed alphabet, so nothing can be appended to the graph.
        if (!ColourTagPattern().IsMatch(wire.ColorPrimaries ?? "") || !ColourTagPattern().IsMatch(wire.ColorTransfer ?? "") || !ColourTagPattern().IsMatch(wire.ColorSpace ?? ""))
        {
            error = "spec colour tags must be ffmpeg colour names";
            return null;
        }
        var mapper = Enum.GetValues<ToneMapper>().Cast<ToneMapper?>().FirstOrDefault(m => ToneMappers.Name(m!.Value) == wire.ToneMapper);
        if (mapper == null) { error = "spec.toneMapper is not a tone mapper"; return null; }
        // An HDR rung's range; it is HEVC and never tone-mapped.
        VideoRange? range = wire.Range switch { null => VideoRange.Sdr, "pq" => VideoRange.Pq, "hlg" => VideoRange.Hlg, _ => null };
        if (range == null) { error = "spec.range must be pq or hlg"; return null; }
        if (range != VideoRange.Sdr && (mapper != ToneMapper.None || !PlaybackEncoders.IsHevc(wire.Encoder)))
        {
            error = "an HDR spec is HEVC and not tone-mapped";
            return null;
        }
        if (wire.VideoToolboxFrames && range == VideoRange.Sdr) { error = "spec.videoToolboxFrames needs an HDR range"; return null; }
        BurnInSubtitle? burnIn = null;
        if (wire.BurnIn is { } track)
        {
            if (!BurnInIdPattern().IsMatch(track.Id ?? "") || track.StreamIndex is < 0 or > 10_000
                || (track.SidecarFile != null && (track.SidecarFile.Length is 0 or > 255 || track.SidecarFile.IndexOfAny(['/', '\\', '\0']) >= 0))
                || (track.SidecarVersion != null && !SidecarVersionPattern().IsMatch(track.SidecarVersion))
                || !Finite(track.SidecarShiftSeconds) || !Finite(track.SourceStartSeconds) || BurnInSubtitle.ParseFormat(track.Format) is null)
            {
                error = "spec.burnIn is malformed";
                return null;
            }
            burnIn = new BurnInSubtitle
            {
                Id = track.Id!, StreamIndex = track.StreamIndex, SidecarFile = track.SidecarFile, SidecarVersion = track.SidecarVersion,
                SidecarShiftSeconds = track.SidecarShiftSeconds, SourceStartSeconds = track.SourceStartSeconds,
                Format = BurnInSubtitle.ParseFormat(track.Format)!.Value,
            };
        }
        return new VideoTranscodeSpec
        {
            Encoder           = wire.Encoder!,
            Width             = wire.Width,
            Height            = wire.Height,
            Bitrate           = wire.Bitrate,
            Level             = wire.Level!,
            FrameDecimation   = wire.FrameDecimation,
            DecimationSpacing = wire.DecimationSpacing,
            Deinterlace       = wire.Deinterlace,
            ToneMapper        = mapper.Value,
            ColorPrimaries    = wire.ColorPrimaries!,
            ColorTransfer     = wire.ColorTransfer!,
            ColorSpace        = wire.ColorSpace!,
            BurnIn            = burnIn,
            Range             = range.Value,
            VideoToolboxFrames = wire.VideoToolboxFrames,
        };
    }

    private static bool Finite(double value) => double.IsFinite(value);

    /******************************************************************
     *  Outcomes and segment headers
     ******************************************************************/

    /// <summary> <paramref name="outcome"/> on the wire, its stderr passed through <paramref name="redact"/>. </summary>
    /// <param name="outcome"> The node's outcome. </param>
    /// <param name="redact"> Removes the media-source token (and anything else secret) from text. </param>
    public static NodeChunkOutcomeDto ToDto(ChunkOutcome outcome, Func<string, string>? redact = null)
    {
        ArgumentNullException.ThrowIfNull(outcome);
        redact ??= text => text;
        return new NodeChunkOutcomeDto
        {
            Kind   = KindName(outcome.Kind),
            Error  = outcome.Error == null ? null : redact(outcome.Error),
            Issues = outcome.Issues.Select(i => new NodeChunkIssueDto
            {
                Kind = i.Kind.ToString(), Message = redact(i.Message), Segment = i.Segment, Actual = i.Actual, Expected = i.Expected,
            }).ToList(),
            ExitCode            = outcome.ExitCode,
            StandardError       = redact(outcome.StandardError ?? ""),
            ElapsedMilliseconds = outcome.ElapsedMilliseconds,
        };
    }

    /// <summary> The engine outcome of a wire outcome (unknown kinds and issue kinds read as failures). </summary>
    /// <param name="dto"> The node's outcome. </param>
    public static ChunkOutcome FromDto(NodeChunkOutcomeDto dto)
    {
        ArgumentNullException.ThrowIfNull(dto);
        var kind = dto.Kind switch
        {
            "completed"     => ChunkOutcomeKind.Completed,
            "stopped"       => ChunkOutcomeKind.Stopped,
            "sourceChanged" => ChunkOutcomeKind.SourceChanged,
            "unavailable"   => ChunkOutcomeKind.Unavailable,
            _               => ChunkOutcomeKind.Failed,
        };
        var issues = (dto.Issues ?? []).Select(i => new SplitterIssue(
            Enum.TryParse<SplitterIssueKind>(i.Kind, ignoreCase: false, out var k) && Enum.IsDefined(k) ? k : SplitterIssueKind.ProducerFailed,
            i.Message ?? "", i.Segment, i.Actual, i.Expected)).ToList();
        return new ChunkOutcome(kind, dto.Error, issues, dto.ExitCode, dto.StandardError ?? "", dto.ElapsedMilliseconds);
    }

    /// <summary> Wire name of an outcome kind. </summary>
    /// <param name="kind"> A kind. </param>
    public static string KindName(ChunkOutcomeKind kind) => kind switch
    {
        ChunkOutcomeKind.Completed     => "completed",
        ChunkOutcomeKind.Stopped       => "stopped",
        ChunkOutcomeKind.SourceChanged => "sourceChanged",
        ChunkOutcomeKind.Unavailable   => "unavailable",
        _                              => "failed",
    };

    /// <summary> The <see cref="NodeChunkHeaders.SegmentInfo"/> value of <paramref name="info"/>. </summary>
    /// <param name="info"> A segment's facts. </param>
    public static string SegmentInfoHeader(SplitSegmentInfo info)
    {
        ArgumentNullException.ThrowIfNull(info);
        return string.Join(';',
            info.Index.ToString(CultureInfo.InvariantCulture), info.Bytes.ToString(CultureInfo.InvariantCulture),
            info.Samples.ToString(CultureInfo.InvariantCulture), info.FirstPts.ToString("R", CultureInfo.InvariantCulture),
            info.Duration.ToString("R", CultureInfo.InvariantCulture), info.PlanStart.ToString("R", CultureInfo.InvariantCulture),
            info.SyncFirst ? "1" : "0", info.ElapsedMilliseconds.ToString(CultureInfo.InvariantCulture),
            info.BaseMediaDecodeTime.ToString(CultureInfo.InvariantCulture));
    }

    /// <summary> Parses a <see cref="NodeChunkHeaders.SegmentInfo"/> value (null when malformed). </summary>
    /// <param name="header"> The header value. </param>
    public static SplitSegmentInfo? ParseSegmentInfo(string? header)
    {
        var parts = header?.Split(';');
        if (parts is not { Length: 9 }) return null;
        const NumberStyles integer = NumberStyles.AllowLeadingSign;
        const NumberStyles real = NumberStyles.Float;
        var c = CultureInfo.InvariantCulture;
        if (!int.TryParse(parts[0], integer, c, out var index) || !long.TryParse(parts[1], integer, c, out var bytes)
            || !int.TryParse(parts[2], integer, c, out var samples) || !double.TryParse(parts[3], real, c, out var firstPts)
            || !double.TryParse(parts[4], real, c, out var duration) || !double.TryParse(parts[5], real, c, out var planStart)
            || parts[6] is not ("0" or "1") || !long.TryParse(parts[7], integer, c, out var elapsed) || !long.TryParse(parts[8], integer, c, out var bmdt))
            return null;
        if (!Finite(firstPts) || !Finite(duration) || !Finite(planStart) || index < 0 || bytes < 0 || samples < 0) return null;
        return new SplitSegmentInfo(index, bytes, samples, firstPts, duration, planStart, parts[6] == "1", elapsed, bmdt);
    }
}
