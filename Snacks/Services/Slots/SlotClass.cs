namespace Snacks.Services.Slots;

/// <summary>
///     What a <see cref="SlotReservation"/> books a device for. Batch encodes (the transcoder's queue, local
///     and remote) and playback transcode chunks of the optional media server share one ledger so each sees the other's
///     load on a device, but every batch-side consumer — dispatch, heartbeat projections, the dashboard, orphan loops —
///     reads <see cref="Batch"/> rows only. With no <see cref="Playback"/> row in the ledger every number is the one it
///     was before slot classes existed.
/// </summary>
public enum SlotClass
{
    /// <summary> A transcoder job (a <c>WorkItem</c>): the only class before playback chunks existed, and the default everywhere. </summary>
    Batch = 0,

    /// <summary>
    ///     A playback transcode chunk (<c>mc_</c> + 22 base62 characters, see <see cref="SlotLedger.IsPlaybackJobId"/>),
    ///     reserved and always released by the media server's chunk executor. Never reported, reconciled, reaped or
    ///     cancelled by batch logic.
    /// </summary>
    Playback = 1,
}
