using Snacks.Models;
using Snacks.Services;
using Snacks.Services.Slots;

namespace Snacks.MediaServer.Realtime.Node;

/// <summary>
///     The node's own enforcement of <c>PlaybackMaxConcurrency</c>: a node-local <see cref="SlotLedger"/> that
///     books only <see cref="SlotClass.Playback"/> chunks on this host's devices, with the caps the node advertises (its
///     <c>cluster.json</c> <see cref="ClusterConfig.PlaybackDevices"/>, defaults 3 hardware / 1 cpu, and the session limit).
///     The master books the same chunks in its ledger; this guards against a master that overcommits (an older build, two
///     masters). Batch encodes on a node keep their own slot pools.
/// </summary>
public sealed class NodePlaybackSlots
{
    private const string Self = "self";
    private readonly SlotLedger _ledger;

    /// <summary> Creates the slots over the live configuration and devices. </summary>
    /// <param name="config"> The node's current cluster configuration. </param>
    /// <param name="devices"> The node's detected devices. </param>
    public NodePlaybackSlots(Func<ClusterConfig> config, Func<IReadOnlyList<HardwareDevice>> devices)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(devices);
        _ledger = new SlotLedger(
            (_, _) => 0,                                                              // no batch here
            (_, deviceId) => ClusterCapacityPolicy.PlaybackDeviceCapacity(DeviceOf(devices(), deviceId), config().PlaybackDevices),
            (_, deviceId) => ClusterCapacityPolicy.PlaybackSessionLimit(config().PlaybackDevices, deviceId),
            _ => { });                                                                // chunk releases are not log lines
    }

    /// <summary> Books a slot for chunk <paramref name="chunkId"/> on <paramref name="deviceId"/>; null when the device is full. </summary>
    /// <param name="deviceId"> A device id (<c>apple</c>, <c>cpu</c> …). </param>
    /// <param name="chunkId"> The chunk id (<c>mc_</c> + 22 base62). </param>
    /// <returns> A scope that frees the slot when disposed (idempotent), or null. </returns>
    public IDisposable? TryAcquire(string deviceId, string chunkId)
    {
        if (!_ledger.TryReserve(Self, deviceId, chunkId, null, SlotClass.Playback)) return null;
        return new Lease(_ledger, chunkId);
    }

    /// <summary> Chunks running on <paramref name="deviceId"/>. </summary>
    /// <param name="deviceId"> A device id. </param>
    public int Running(string deviceId) => _ledger.UsedDeviceSlots(Self, deviceId, SlotClass.Playback);

    /// <summary> Chunks running on every device. </summary>
    public int RunningTotal => _ledger.EnumerateAll().Count;

    /// <summary> Chunks running per device (devices running none are absent). </summary>
    public IReadOnlyDictionary<string, int> RunningByDevice()
        => _ledger.EnumerateAll().GroupBy(r => r.DeviceId, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);

    private static HardwareDevice DeviceOf(IReadOnlyList<HardwareDevice> devices, string deviceId)
        => devices.FirstOrDefault(d => d.DeviceId == deviceId) ?? new HardwareDevice { DeviceId = deviceId };

    private sealed class Lease(SlotLedger ledger, string chunkId) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0) ledger.Release(chunkId, ReleaseReason.Completed);
        }
    }
}
