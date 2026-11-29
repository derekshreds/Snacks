namespace Snacks.Models;

/// <summary>
///     What a cluster node offers for playback transcode chunks: carried as the optional
///     <see cref="WorkerCapabilities.Playback"/> member of the existing heartbeat/handshake capabilities. Present only while the
///     node's playback gate is open (cluster role + <see cref="ClusterConfig.AcceptPlaybackChunks"/> + shared secret); a closed
///     gate omits the member, so the payload is the one a node without playback sends. An older master ignores it; a newer
///     master reading an older node finds none and gives it no playback slots.
/// </summary>
/// <remarks>
///     A published instance is a snapshot: the node builds a new one for every change and never mutates one it published
///     (heartbeat serialisation reads it concurrently). It carries no paths, secrets or process output.
/// </remarks>
public sealed class NodePlaybackCapabilities
{
    /// <summary> Version of the chunk wire protocol the node speaks (1). </summary>
    public int ProtocolVersion { get; set; }

    /// <summary>
    ///     Identity of everything that must match between master and node for a chunk to be byte-compatible (wire protocol,
    ///     box splitter, rung graph, tone-map graph, app version): the master places chunks only on nodes advertising its own.
    /// </summary>
    public string CompatibilityId { get; set; } = "";

    /// <summary> Whether the node accepts chunk work now (the gate is open). </summary>
    public bool AcceptsChunks { get; set; }

    /// <summary> <c>testing</c> (self-tests running), <c>ready</c> (results below) or <c>failed</c> (no usable encoder). </summary>
    public string State { get; set; } = "testing";

    /// <summary> First line of the node's <c>ffmpeg -version</c>. </summary>
    public string? FfmpegVersion { get; set; }

    /// <summary> 16-hex hash of the node's whole <c>ffmpeg -version</c> output (the build part of encoder signatures). </summary>
    public string? FfmpegBuildHash { get; set; }

    /// <summary> Playback-relevant filters the node's ffmpeg has (tone mappers, hardware scalers, overlays …). </summary>
    public List<string> Filters { get; set; } = new();

    /// <summary> Hardware acceleration methods the node's ffmpeg lists (<c>ffmpeg -hwaccels</c>). </summary>
    public List<string> HwAccels { get; set; } = new();

    /// <summary> <c>auto</c> or <c>software</c> (<see cref="ClusterConfig.PlaybackEncoder"/>). </summary>
    public string EncoderPreference { get; set; } = ClusterConfig.PlaybackEncoderAuto;

    /// <summary> Self-test results of the encoders the node offers. </summary>
    public List<NodePlaybackEncoder> Encoders { get; set; } = new();

    /// <summary> Tone mappers validated on the node (best first). </summary>
    public List<NodePlaybackToneMapper> ToneMappers { get; set; } = new();

    /// <summary> Whether a validated mapper handles Dolby Vision profile 5. </summary>
    public bool DolbyVision { get; set; }

    /// <summary> Whether the node's ffmpeg has the <c>overlay</c> filter (image-subtitle burn-in). </summary>
    public bool Overlay { get; set; }

    /// <summary>
    ///     The image subtitle formats the node burns in (<c>pgs</c>, <c>vobsub</c>, <c>dvb</c>). Null (an older
    ///     node, which sends none) means PGS only.
    /// </summary>
    public List<string>? BurnInFormats { get; set; }

    /// <summary> Per-device playback capacities the node enforces. </summary>
    public List<NodePlaybackDevice> Devices { get; set; } = new();

    /// <summary> Most chunks the node runs at once (the sum of its devices' playback capacities). </summary>
    public int MaxConcurrentChunks { get; set; }

    /// <summary> When the self-tests behind this advertisement finished (UTC); null while testing. </summary>
    public DateTime? TestedAt { get; set; }
}

/// <summary> One encoder a node offers for playback chunks, with its forced-IDR / init-stability self-test. </summary>
public sealed class NodePlaybackEncoder
{
    /// <summary> Encoder signature id (22 characters: build hash + encoder + fixed options). </summary>
    public string SignatureId { get; set; } = "";

    /// <summary> ffmpeg encoder name (<c>libx264</c>, <c>h264_videotoolbox</c>, <c>hevc_videotoolbox</c>). </summary>
    public string Encoder { get; set; } = "";

    /// <summary> <c>h264</c> or <c>hevc</c>. </summary>
    public string Codec { get; set; } = "";

    /// <summary> The cluster device that runs it (<see cref="HardwareDevice.DeviceId"/>: <c>apple</c>, <c>cpu</c> …). </summary>
    public string DeviceId { get; set; } = "";

    /// <summary> The encoder ran and produced decodable fragmented MP4. </summary>
    public bool Usable { get; set; }

    /// <summary> Every forced IDR landed on its frame (false → one-segment chunks). </summary>
    public bool ForcedIdrReliable { get; set; }

    /// <summary> Runs starting elsewhere wrote byte-identical inits. </summary>
    public bool InitStable { get; set; }

    /// <summary> RFC 6381 codec string of the self-test's init (for diagnostics). </summary>
    public string? CodecString { get; set; }

    /// <summary> The result is a failure that may pass on another try (it is retried after an hour or at the next gate open). </summary>
    public bool Transient { get; set; }

    /// <summary> When the self-test ran (UTC). </summary>
    public DateTime TestedAt { get; set; }

    /// <summary> Plain-pipeline benchmark speeds (× realtime, the device alone) by rung class (<c>1080-h264</c> …). </summary>
    public Dictionary<string, double> Speeds { get; set; } = new();

    /// <summary>
    ///     Why a GPU vendor's encoder is not offered (its self-test's reason), for the cluster dashboard. Omitted
    ///     when it is offered, untested, or not a GPU vendor's.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Error { get; set; }

    /// <summary>
    ///     An HEVC encoder that also passed the 10-bit HDR self-test — the master gives it HDR rung chunks (HEVC
    ///     Main10, PQ or HLG kept). Omitted when false; an older node never sends it, so it never gets an HDR chunk.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool Hdr10 { get; set; }
}

/// <summary> One tone mapper validated on a node (mirrors the media server's <c>ToneMapperSupport</c>). </summary>
public sealed class NodePlaybackToneMapper
{
    /// <summary> Mapper name (<c>zscale</c>, <c>videotoolbox</c>, <c>libplacebo</c>, <c>opencl</c>, <c>tonemapx</c>, <c>qsv</c>). </summary>
    public string Mapper { get; set; } = "";

    /// <summary> Validated into software frames (any software encoder or the burn-in overlay). </summary>
    public bool SoftwareFrames { get; set; }

    /// <summary> Hardware encoders validated to take the mapper's frames directly. </summary>
    public List<string> HardwareEncoders { get; set; } = new();

    /// <summary> Also validated on an HLG source. </summary>
    public bool Hlg { get; set; }
}

/// <summary> Playback capacity of one node device. </summary>
public sealed class NodePlaybackDevice
{
    /// <summary> <see cref="HardwareDevice.DeviceId"/>. </summary>
    public string DeviceId { get; set; } = "";

    /// <summary> Playback chunks the device runs at once (<c>PlaybackMaxConcurrency</c>). </summary>
    public int MaxConcurrency { get; set; }

    /// <summary> The device's hardware session limit (batch + playback), if one is configured. </summary>
    public int? MaxSessions { get; set; }
}

/// <summary>
///     One instance's playback-chunk slots as the master's media server books them (the cluster dashboard shows them
///     beside, never inside, the batch device chips). Produced only while the master's media server runs; the cluster status
///     omits it otherwise, so a transcoder-only dashboard is unchanged.
/// </summary>
public sealed class NodePlaybackSlotUsage
{
    /// <summary> The instance's cluster node id (the master's own id for its local playback encodes). </summary>
    public string NodeId { get; set; } = "";

    /// <summary> Playback transcode chunks it runs now. </summary>
    public int Used { get; set; }

    /// <summary> Playback chunks it may run at once (the master: <c>PlaybackLocalMaxConcurrency</c>; a node: its advertised caps). </summary>
    public int Capacity { get; set; }

    /// <summary>
    ///     <c>ready</c>, <c>testing</c> (self-tests running), <c>failed</c> (no usable encoder), <c>cooling</c> (a chunk just failed
    ///     there), <c>stale</c> (no recent heartbeat), <c>incompatible</c> (another Snacks build) or <c>excluded</c> (
    ///     its refusals left it no chunk, e.g. it could not read the source; retried after 10 min).
    /// </summary>
    public string State { get; set; } = "ready";

    /// <summary>
    ///     Why the node gets no playback chunks of one kind, when the master knows more than <see cref="State"/>
    ///     says — <c>media source refused: connected from X, registered as Y</c> while it is kept off reading sources over HTTP
    ///     because its reads came from another address than the one it is registered at. Omitted when there is nothing to add.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Detail { get; set; }

    /// <summary> Per-device detail (devices with playback capacity or running chunks). </summary>
    public List<DevicePlaybackSlotUsage> Devices { get; set; } = new();
}

/// <summary> Playback-chunk slots of one device (<see cref="NodePlaybackSlotUsage.Devices"/>). </summary>
public sealed class DevicePlaybackSlotUsage
{
    /// <summary> <see cref="HardwareDevice.DeviceId"/> (<c>apple</c>, <c>cpu</c>, <c>nvidia</c> …). </summary>
    public string DeviceId { get; set; } = "";

    /// <summary> Playback chunks running on it now. </summary>
    public int Used { get; set; }

    /// <summary> Playback chunks it may run at once. </summary>
    public int Capacity { get; set; }

    /// <summary>
    ///     The playback encoder on this device as the cluster dashboard names it — <c>VideoToolbox</c>,
    ///     <c>NVENC (self-test passed)</c>, <c>libx264</c>, or on the cpu device <c>libx264 — NVENC failed its self-test: …</c>.
    ///     Omitted when unknown.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Encoder { get; set; }
}
