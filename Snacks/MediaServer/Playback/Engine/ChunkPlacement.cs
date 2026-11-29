using Snacks.MediaServer.Playback.Ffmpeg;

namespace Snacks.MediaServer.Playback.Engine;

/******************************************************************
 *  Placement
 ******************************************************************/

/// <summary>
///     Where one transcode chunk runs: this host's encoder, or a cluster node's producer. Pure data — the scheduler
///     attaches it to the <see cref="ChunkWork"/> it starts (<see cref="ChunkWork.Placement"/>) and the executor dispatches on
///     it. Copy and audio runs are never placed: they stay on the master.
/// </summary>
public sealed record ChunkPlacement
{
    /// <summary> The node's cluster id; <see langword="null"/> = this host. </summary>
    public string? NodeId { get; init; }

    /// <summary>
    ///     The producer as players may see it — <c>local</c>, or the node's opaque label (<c>node-xxxxxxxx</c>, as
    ///     the session view's <c>transcode.nodes</c> names it; never a host name). Sent as <c>X-Snacks-Producer</c>.
    /// </summary>
    public string Label { get; init; } = LocalProducer;

    /// <summary> Display name of the producer: <c>local</c>, or the node's host name (diagnostics, history <c>VideoNode</c>). </summary>
    public string Producer { get; init; } = LocalProducer;

    /// <summary> The encoder that runs the chunk (the rung <b>as executed</b>; on a node, one of its advertised encoders). </summary>
    public required string Encoder { get; init; }

    /// <summary> The node's encoder signature id (remote only). </summary>
    public string? SignatureId { get; init; }

    /// <summary>
    ///     The speed-table id of the producer (<c>ClusterPlaybackProtocol.ProducerId(node, signature)</c>); <see langword="null"/>
    ///     for this host, whose speeds keep the plain signature id as their key.
    /// </summary>
    public string? ProducerId { get; init; }

    /// <summary>
    ///     The device whose time the chunk shares, as the scheduler's load integral keys it: this host's
    ///     <c>PlaybackEncoderRegistry.DeviceOf(encoder)</c> (<c>videotoolbox</c>, <c>cpu</c>), or <c>{nodeId}/{clusterDevice}</c>.
    /// </summary>
    public required string DeviceKey { get; init; }

    /// <summary> The transcoder's cluster device id (<c>apple</c>, <c>cpu</c> …: the slot ledger key), when known. </summary>
    public string? ClusterDevice { get; init; }

    /// <summary> Most segments one chunk may cover on this producer (1 for an encoder whose forced IDRs are unreliable). </summary>
    public int? MaxSegments { get; init; }

    /// <summary> The node's base URL (remote only). </summary>
    public Uri? NodeBaseUrl { get; init; }

    /// <summary> The node's address as the master sees it (the media-source token's peer scope; remote only). </summary>
    public string? PeerAddress { get; init; }

    /// <summary> Whether the node reads the source on shared storage (else through a media-source token). </summary>
    public bool SharedPath { get; init; }

    /// <summary> Expected speed of this chunk on this slot (× realtime, sharing counted): bounds the remote stall and deadline. </summary>
    public double ExpectedSpeed { get; init; } = 1;

    /// <summary> Whether the chunk runs on a cluster node. </summary>
    public bool Remote => NodeId != null;

    /// <summary> The placement's handle (its slot-ledger row); released by the scheduler when the job finishes. </summary>
    internal IDisposable? Reservation { get; init; }

    /// <summary> Producer name of this host. </summary>
    public const string LocalProducer = "local";
}

/// <summary>
///     Who produced a transcoded segment, as the admin node mix tells producers apart — this host (<c>local</c>, no node
///     id) or a node (its host name and cluster id), the device it ran on (the transcoder's device id: <c>apple</c>, <c>cpu</c>,
///     <c>nvidia</c> …; null for a chunk run without placement) and the encoder as executed.
/// </summary>
/// <param name="Producer"> <c>local</c> or the node's host name (<see cref="ChunkPlacement.Producer"/>). </param>
/// <param name="NodeId"> The node's cluster id; null for this host. </param>
/// <param name="Device"> The device id, when known. </param>
/// <param name="Encoder"> The encoder that ran the chunk, when known. </param>
public readonly record struct PlaybackProducerKey(string Producer, string? NodeId, string? Device, string? Encoder)
{
    /// <summary> The producer of a chunk with <paramref name="placement"/> (null = this host, unplaced) running <paramref name="encoder"/>. </summary>
    /// <param name="placement"> The chunk's placement, if it was placed. </param>
    /// <param name="encoder"> The rung's encoder (used when the chunk has no placement). </param>
    public static PlaybackProducerKey Of(ChunkPlacement? placement, string? encoder)
        => placement == null
            ? new PlaybackProducerKey(ChunkPlacement.LocalProducer, null, null, encoder)
            : new PlaybackProducerKey(placement.Producer, placement.NodeId, placement.ClusterDevice ?? placement.DeviceKey, placement.Encoder);
}

/// <summary> One producer's share of a stream set's transcoded segments (<see cref="PlaybackStreamSet.ProducerMix"/>). </summary>
/// <param name="Key"> The producer. </param>
/// <param name="Segments"> Transcoded segments it wrote for the set. </param>
public readonly record struct PlaybackProducerSegments(PlaybackProducerKey Key, int Segments);

/// <summary> What the scheduler asks placement for one queued transcode chunk (under its lock). </summary>
/// <param name="ChunkId"> The work id (<c>mc_</c> + 22 base62: the slot ledger's playback row). </param>
/// <param name="Rendition"> The rung (its key family decides whether remote producers may write it). </param>
/// <param name="Start"> First segment. </param>
/// <param name="End"> Exclusive end. </param>
/// <param name="Urgent"> A first chunk after open/seek or a requested segment (the fastest free slot wins). </param>
/// <param name="SourceClass"> The session's source class (speed key), if known. </param>
/// <param name="LocalLimit"> This host's playback encode limit (<c>PlaybackLocalMaxConcurrency</c>). </param>
/// <param name="MayPreempt">
///     Streams first: a chunk a viewer waits for (<paramref name="Urgent"/>: a start, a seek or a requested segment) may stop a
///     library job when every GPU is full, before the CPU is used. Encode-ahead never does: it waits for its stream's own slot
///     (a stream's next chunk usually follows its current one within a second), and becomes urgent if a viewer catches up with it.
/// </param>
public readonly record struct ChunkPlacementRequest(string ChunkId, RenditionDescriptor Rendition, int Start, int End, bool Urgent, string? SourceClass, int LocalLimit,
                                                    bool MayPreempt = false);

/// <summary> Placement's answer. </summary>
/// <param name="Placement"> Where the chunk runs, or null. </param>
/// <param name="Full">
///     When null: whether a producer could run it but has no free slot now (the scheduler may preempt encode-ahead), as opposed
///     to no producer being able to run it at all (preempting would not help).
/// </param>
public readonly record struct ChunkPlacementResult(ChunkPlacement? Placement, bool Full);

/// <summary>
///     Decides where transcode chunks run (<c>Realtime.ClusterChunkPlacement</c>). Called by the scheduler <b>under its
///     lock</b>: every member must be in-memory only — no I/O, no awaiting, never a call back into the scheduler.
/// </summary>
public interface IChunkPlacement
{
    /// <summary>
    ///     A producer with a free slot for <paramref name="request"/>, its slot reserved (the slot ledger's playback row), or why
    ///     not. The caller releases it with <see cref="Release"/> once the job finished.
    /// </summary>
    /// <param name="request"> The chunk. </param>
    ChunkPlacementResult TryPlace(ChunkPlacementRequest request);

    /// <summary> Frees <paramref name="placement"/>'s slot (idempotent). </summary>
    /// <param name="placement"> A placement <see cref="TryPlace"/> returned. </param>
    void Release(ChunkPlacement placement);

    /// <summary>
    ///     A local sequential run waits paced in its sink (<paramref name="idle"/> true: its ffmpeg is blocked on its pipe, ≈ 0 CPU)
    ///     or produces again (false). An idle run takes none of this host's playback slots — as a paced copy run takes no copy
    ///     slot — unless its device has a hardware session limit (its encoder session stays open: the ledger
    ///     keeps counting it). Resuming takes the slot back even when another chunk took it meanwhile (for a moment one more chunk
    ///     encodes than the limit, as copy runs do). Idempotent per state; a no-op for remote placements.
    /// </summary>
    /// <param name="placement"> A local placement <see cref="TryPlace"/> returned. </param>
    /// <param name="idle"> Whether the run waits in its sink now. </param>
    void Idle(ChunkPlacement placement, bool idle) { }

    /// <summary>
    ///     Transcode chunks the cluster may run at once now (this host's limit when local encoding is on, plus every ready node's
    ///     playback slots): encode-ahead of the lower rung and the first-segment admission estimate. It is not the scheduler's start
    ///     gate — the scheduler asks <see cref="TryPlace"/> for every queued chunk (its per-device caps are the gate), since this
    ///     count leaves a cooling node out while its chunks still run.
    /// </summary>
    /// <param name="localLimit"> This host's playback encode limit. </param>
    int TranscodeSlots(int localLimit);

    /// <summary>
    ///     A remote producer's chunk missed a forced IDR (<c>MissingSyncSample</c> on a multi-segment chunk): that (node,
    ///     signature) gets 1-segment chunks from now on — on the master only; the node's own result is not touched.
    /// </summary>
    /// <param name="placement"> The chunk's placement. </param>
    void Downgrade(ChunkPlacement placement);

    /// <summary>
    ///     A remote chunk was stopped by the scheduler's own stall check (its executor reports it as stopped, so it
    ///     learned nothing): its node is treated as failed — no new chunk for a while. No-op for placements without nodes.
    /// </summary>
    /// <param name="placement"> The chunk's placement. </param>
    void Failed(ChunkPlacement placement)
    {
    }

    /// <summary> Whether this host encodes playback chunks itself (<c>PlaybackLocalEncodingEnabled</c>). </summary>
    bool EncodesLocally => true;

    /// <summary>
    ///     Whether stopping the running chunk placed at <paramref name="victim"/> frees a slot a chunk of
    ///     <paramref name="rendition"/> could take — a device of a producer that passes every hard filter for its rung now (a node
    ///     device of another codec family, a mapper the rung does not use or a cooling node frees nothing for it), or this host's
    ///     encoder while local encoding is on. The scheduler preempts only such victims.
    /// </summary>
    /// <param name="rendition"> The queued chunk's rung. </param>
    /// <param name="victim"> A running chunk's placement. </param>
    bool CanFree(RenditionDescriptor rendition, ChunkPlacement victim) => true;

    /// <summary>
    ///     Whether a producer of <paramref name="rendition"/> may become usable soon by itself — a node
    ///     self-testing an encoder of the rung's codec family. While none is, a chunk no producer can take answers its requests at
    ///     once (<c>503 capacity</c> <c>reason: "no_encoder"</c>) instead of holding each for the whole segment wait.
    /// </summary>
    /// <param name="rendition"> The queued chunk's rung. </param>
    bool ProducerPending(RenditionDescriptor rendition) => false;

    /// <summary>
    ///     A key shared by every request <see cref="TryPlace"/> answers alike while no slot is freed — the
    ///     rung, whether it is open, the local limit and the source class — or null when this request's answer is its own (a range
    ///     kept on this host after a refusal). The scheduler asks placement once per key per tick: a request it could not place
    ///     stands for every queued chunk of that key until the next tick, so a full cluster costs one call per rung, not one per
    ///     queued chunk.
    /// </summary>
    /// <param name="request"> The chunk's request. </param>
    string? PlacementClass(ChunkPlacementRequest request) => null;

    /// <summary>
    ///     Whether a producer could take <paramref name="request"/> now — <see cref="TryPlace"/>'s own test of a free slot, without
    ///     reserving one — leaving out every producer of node <paramref name="excludeNodeId"/> (the node a chunk of it is given up on).
    ///     False by default.
    /// </summary>
    /// <param name="request"> The chunk's request. </param>
    /// <param name="excludeNodeId"> A node whose producers do not count, or null. </param>
    bool HasFreeProducer(ChunkPlacementRequest request, string? excludeNodeId) => false;
}

/// <summary> Whether a rung may be written by producers other than this host (decided at session open). </summary>
public interface IRenditionProducers
{
    /// <summary>
    ///     Whether placement could put a chunk of <paramref name="rung"/> on another producer than this host's encoder: a compatible
    ///     node is configured to produce it (ready with a usable producer, or still self-testing one), or local encoding is off. Such a rung is opened as an <b>open</b> rendition —
    ///     keyed by its declared spec, a producer init per segment.
    /// </summary>
    /// <param name="rung"> The rung as decided. </param>
    bool MayMix(VideoTranscodeSpec rung);

    /// <summary>
    ///     The cluster nodes placement may run <paramref name="rung"/>'s chunks on now (the session view's <c>transcode.nodes</c>), as
    ///     opaque per-node labels (players never see host names).
    /// </summary>
    /// <param name="rung"> The rung as decided. </param>
    IReadOnlyList<string> NodesFor(VideoTranscodeSpec rung);

    /// <summary>
    ///     The HEVC encoder a ready cluster node makes playback chunks with now, for a master that has none of its
    ///     own — only while this host does not encode playback itself (it would otherwise be handed an encoder it cannot run); null
    ///     otherwise.
    /// </summary>
    string? RemoteHevcEncoder() => null;

    /// <summary>
    ///     The HEVC encoder name HDR rungs may be planned with on producers elsewhere when this host has no
    ///     HDR-tested one (local encoding off); null = none.
    /// </summary>
    string? RemoteHdrEncoder() => null;
}
