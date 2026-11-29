namespace Snacks.Services.Slots;

/// <summary>
///     Streams first: what the media server's chunk placement asks when a stream finds every GPU full — whether a library
///     job (a <see cref="SlotClass.Batch"/> row) may be stopped for it, and stopping it. Called under the playback scheduler's
///     lock: both members are in-memory and return at once (the stop itself runs in the background).
/// </summary>
public interface IStreamPreemption
{
    /// <summary>
    ///     Whether the library job of <paramref name="row"/> may be stopped for a stream now — encoding (not uploading,
    ///     downloading, muxing or placing its output) — and its progress (placement never stops one at
    ///     <see cref="StreamPreemption.FinishingProgress"/> or beyond).
    /// </summary>
    /// <param name="row"> A batch reservation. </param>
    /// <param name="progress"> Its encode progress (0–100). </param>
    bool CanPreempt(SlotReservation row, out int progress);

    /// <summary>
    ///     Stops the library job of <paramref name="row"/> and requeues it as pending: not a failure, no retry count, the
    ///     reason on its card. False when it is already stopping or gone.
    /// </summary>
    /// <param name="row"> A batch reservation <see cref="CanPreempt"/> accepted. </param>
    bool Preempt(SlotReservation row);

    /// <summary> Why <see cref="CanPreempt"/> refuses <paramref name="row"/>, for the log line saying a stream could stop nothing. </summary>
    /// <param name="row"> A batch reservation. </param>
    string WhyNot(SlotReservation row) => "it is not encoding now";
}

/// <summary>
///     <see cref="IStreamPreemption"/> over the transcoder: this host's jobs through <see cref="TranscodingService"/>, a
///     node's through <see cref="ClusterService"/>'s cancel path (the job is then requeued on the master).
/// </summary>
internal sealed class StreamPreemption : IStreamPreemption
{
    /// <summary> What the stopped job's card and log say. </summary>
    internal const string Reason = "Stopped to free the encoder for a stream; requeued";

    /// <summary> A job this far encoded is finishing: never stopped. </summary>
    internal const int FinishingProgress = 90;

    private readonly ClusterService _cluster;
    private readonly TranscodingService _transcoding;

    /// <summary> Creates the preemption over the cluster's services. </summary>
    /// <param name="cluster"> The cluster (a node's jobs, this host's id). </param>
    /// <param name="transcoding"> This host's jobs. </param>
    internal StreamPreemption(ClusterService cluster, TranscodingService transcoding)
    {
        _cluster     = cluster;
        _transcoding = transcoding;
    }

    /// <inheritdoc/>
    public bool CanPreempt(SlotReservation row, out int progress)
    {
        progress = 0;
        if (row is not { Class: SlotClass.Batch }) return false;
        return row.NodeId == _cluster.GetConfig().NodeId
            ? _transcoding.DescribePreemptableLocalJob(row.JobId, out progress)
            : _cluster.DescribePreemptableRemoteJob(row, out progress);
    }

    /// <inheritdoc/>
    public string WhyNot(SlotReservation row)
        => row.NodeId == _cluster.GetConfig().NodeId
            ? _transcoding.WhyNotPreemptableLocalJob(row.JobId)
            : $"it is {row.Phase.ToWireString().ToLowerInvariant()} on its node";

    /// <inheritdoc/>
    public bool Preempt(SlotReservation row)
    {
        if (row is not { Class: SlotClass.Batch }) return false;
        return row.NodeId == _cluster.GetConfig().NodeId
            ? _transcoding.PreemptLocalJob(row.JobId)
            : _cluster.PreemptRemoteJob(row.JobId, row.NodeId);
    }
}
