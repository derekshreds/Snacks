using Snacks.Models;

namespace Snacks.Services.Cluster;

/// <summary>
///     Transcoder-owned holder of this instance's playback-chunk advertisement: the optional
///     <see cref="WorkerCapabilities.Playback"/> member every capabilities payload (heartbeat, handshake, cluster state)
///     carries. The node-side playback runtime of the media server module publishes a snapshot when its gate opens and after
///     every self-test, and clears it when the gate closes; <c>ClusterDiscoveryService.GetCapabilities</c> only reads it, so the
///     heartbeat path never probes anything. Has no dependencies, so it can be constructed anywhere in the transcoder graph.
/// </summary>
public sealed class ClusterPlaybackAdvertisement
{
    private NodePlaybackCapabilities? _current;

    /// <summary>
    ///     The current advertisement, or <see langword="null"/> (the default, and always while the gate is closed): then the
    ///     capabilities payload omits the member entirely.
    /// </summary>
    public NodePlaybackCapabilities? Current => Volatile.Read(ref _current);

    /// <summary> Replaces the advertisement. Publish a new instance for every change; never mutate a published one. </summary>
    /// <param name="advertisement"> The snapshot, or <see langword="null"/> to stop advertising. </param>
    public void Publish(NodePlaybackCapabilities? advertisement) => Volatile.Write(ref _current, advertisement);

    /// <summary>
    ///     The media server's own playback encode limit on this instance (<c>PlaybackLocalMaxConcurrency</c>), set by the
    ///     module's chunk placement while it runs; <see langword="null"/> otherwise. It is the default playback cap of this
    ///     instance's own devices when <c>cluster.json</c> names none (an explicit <c>playbackDevices</c> entry wins), so the
    ///     master's local playback chunks — booked in the slot ledger like a node's — keep the concurrency a single-host media
    ///     server had. Read only on the playback resolver path (never while no playback chunk is booked).
    /// </summary>
    public Func<int?>? LocalPlaybackCapacity { get; set; }

    /// <summary>
    ///     The playback-chunk slots of this master and its nodes as its media server books them, for the cluster
    ///     dashboard (<c>GET /api/cluster-admin/status</c> → <c>playbackSlots</c>). Set by the module's chunk placement; it answers
    ///     <see langword="null"/> while the media server is off, and so does an instance whose module never ran — then the status
    ///     carries no playback member at all and the dashboard is exactly the transcoder's.
    /// </summary>
    public Func<IReadOnlyList<NodePlaybackSlotUsage>?>? SlotUsage { get; set; }

    /// <summary>
    ///     This host's own playback-chunk slots as a cluster node — the chunks it encodes for the master — for its
    ///     own dashboard. Set by the node-side playback runtime while its gate is open (cleared when it closes); it answers
    ///     <see langword="null"/> while the gate is closed. The status uses it only when <see cref="SlotUsage"/> answers
    ///     nothing, so a host whose media server runs is never listed twice.
    /// </summary>
    public Func<NodePlaybackSlotUsage?>? NodeSlotUsage { get; set; }
}
