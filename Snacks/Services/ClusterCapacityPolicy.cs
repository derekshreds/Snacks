using Snacks.Models;

namespace Snacks.Services;

/// <summary>
///     Pure cluster scheduling rules for device enablement, slot capacity,
///     and dispatchable node states.
/// </summary>
internal static class ClusterCapacityPolicy
{
    /// <summary>
    ///     Whether a device takes work: its own setting, else (for a card) its vendor's — a setting saved before cards
    ///     existed covers every card of that vendor — else enabled.
    /// </summary>
    internal static bool IsDeviceEnabled(NodeSettings? settings, string deviceId)
    {
        if (settings?.DeviceSettings == null) return true;
        return !Hardware.HardwareCards.TryGetDeviceSetting(settings.DeviceSettings, deviceId, out var device) || device.Enabled;
    }

    internal static int EffectiveDeviceCapacity(
        HardwareDevice device,
        NodeSettings? settings,
        bool isMaster,
        int? masterMusicConcurrency)
    {
        if (device.DeviceId == "cpu") return 1;

        if (settings?.DeviceSettings != null
            && Hardware.HardwareCards.TryGetDeviceSetting(settings.DeviceSettings, device.DeviceId, out var configured)
            && configured.MaxConcurrency.HasValue)
        {
            return Math.Max(0, configured.MaxConcurrency.Value);
        }

        if (device.DeviceId == "music" && isMaster && masterMusicConcurrency.HasValue)
            return Math.Max(0, masterMusicConcurrency.Value);

        return Math.Max(0, device.DefaultConcurrency);
    }

    internal static bool HasFreeSlot(
        IReadOnlyCollection<HardwareDevice>? devices,
        NodeSettings? settings,
        bool isMaster,
        int? masterMusicConcurrency,
        Func<string, int> usedSlots)
    {
        if (devices == null || devices.Count == 0) return false;

        foreach (var device in devices)
        {
            if (!IsDeviceEnabled(settings, device.DeviceId)) continue;

            int capacity = EffectiveDeviceCapacity(
                device,
                settings,
                isMaster,
                masterMusicConcurrency);

            if (capacity > 0 && usedSlots(device.DeviceId) < capacity)
                return true;
        }

        return false;
    }

    internal static bool IsDispatchableStatus(NodeStatus status) =>
        status is NodeStatus.Online
            or NodeStatus.Busy
            or NodeStatus.Uploading
            or NodeStatus.Downloading;

    /******************************************************************
     *  Playback chunks — separate from the batch caps above
     ******************************************************************/

    /// <summary> Default <c>PlaybackMaxConcurrency</c> of a hardware encode device (≈ 6 sessions per VideoToolbox at ≥ 1×; 3 leaves batch room). </summary>
    internal const int DefaultHardwarePlaybackConcurrency = 3;

    /// <summary> Default <c>PlaybackMaxConcurrency</c> of the <c>cpu</c> device. </summary>
    internal const int DefaultCpuPlaybackConcurrency = 1;

    /// <summary> Largest accepted <see cref="PlaybackDeviceSetting.MaxConcurrency"/>. </summary>
    internal const int MaxPlaybackConcurrency = 32;

    /// <summary> Largest accepted <see cref="PlaybackDeviceSetting.MaxSessions"/>. </summary>
    internal const int MaxSessionLimit = 64;

    /// <summary>
    ///     This instance's playback cap for one of its devices: the configured <see cref="PlaybackDeviceSetting.MaxConcurrency"/>
    ///     (clamped to 0–32), else 1 for <c>cpu</c> and 3 for any other device; 0 for the synthetic <c>music</c> device. Keyed
    ///     on the device id, never <see cref="HardwareDevice.IsHardware"/> (the cpu device reports itself as hardware). Never
    ///     goes through <see cref="EffectiveDeviceCapacity"/>, whose cpu cap of 1 is a batch rule.
    /// </summary>
    /// <param name="device"> The device. </param>
    /// <param name="settings"> <see cref="ClusterConfig.PlaybackDevices"/>. </param>
    internal static int PlaybackDeviceCapacity(HardwareDevice device, IReadOnlyDictionary<string, PlaybackDeviceSetting>? settings)
        => PlaybackDeviceCapacity(device, settings, null);

    /// <summary>
    ///     <see cref="PlaybackDeviceCapacity(HardwareDevice, IReadOnlyDictionary{string, PlaybackDeviceSetting}?)"/> of this
    ///     instance's own device, whose default (no <c>playbackDevices</c> entry) is <paramref name="localDefault"/> when the media
    ///     server runs here — its own playback encode limit — instead of the node defaults (3 hardware / 1 cpu).
    /// </summary>
    /// <param name="device"> The device. </param>
    /// <param name="settings"> <see cref="ClusterConfig.PlaybackDevices"/>. </param>
    /// <param name="localDefault"> The media server's <c>PlaybackLocalMaxConcurrency</c>, or null. </param>
    internal static int PlaybackDeviceCapacity(HardwareDevice device, IReadOnlyDictionary<string, PlaybackDeviceSetting>? settings, int? localDefault)
    {
        ArgumentNullException.ThrowIfNull(device);
        if (string.Equals(device.DeviceId, "music", StringComparison.Ordinal)) return 0;
        if (Hardware.HardwareCards.TryGetDeviceSetting(settings, device.DeviceId, out var configured) && configured?.MaxConcurrency is int value)
            return Math.Clamp(value, 0, MaxPlaybackConcurrency);
        if (localDefault is > 0) return Math.Clamp(localDefault.Value, 0, MaxPlaybackConcurrency);
        return string.Equals(device.DeviceId, "cpu", StringComparison.Ordinal) ? DefaultCpuPlaybackConcurrency : DefaultHardwarePlaybackConcurrency;
    }

    /// <summary>
    ///     This instance's hardware session limit of <paramref name="deviceId"/> (1–64): the configured one, else —
    ///     now that NVENC encodes playback chunks — <see cref="DefaultNvidiaSessionLimit"/> for <c>nvidia</c>, else null.
    ///     Only playback reservations consult it (a transcoder-only install never makes one).
    /// </summary>
    /// <param name="settings"> <see cref="ClusterConfig.PlaybackDevices"/>. </param>
    /// <param name="deviceId"> Device id. </param>
    internal static int? PlaybackSessionLimit(IReadOnlyDictionary<string, PlaybackDeviceSetting>? settings, string deviceId)
        => Hardware.HardwareCards.TryGetDeviceSetting(settings, deviceId, out var configured) && configured?.MaxSessions is int value
            ? Math.Clamp(value, 1, MaxSessionLimit)
            : string.Equals(Hardware.HardwareCards.VendorOf(deviceId), "nvidia", StringComparison.Ordinal) ? DefaultNvidiaSessionLimit : null;

    /// <summary>
    ///     The <c>nvidia</c> device's session limit when none is configured — consumer GeForce drivers allow 5
    ///     NVENC sessions at once (since 2023; earlier ones 3), batch and playback together. With the defaults (2 batch + 3
    ///     playback) it changes nothing; it stops a raised playback or batch concurrency from failing encodes at the driver.
    ///     Professional and data-centre cards have no such limit: set <c>maxSessions</c> higher there.
    /// </summary>
    internal const int DefaultNvidiaSessionLimit = 5;

    /// <summary>
    ///     A remote node's playback cap for <paramref name="deviceId"/> as it advertises it; 0 when it advertises nothing
    ///     (an older node, a closed gate) or does not accept chunks now.
    /// </summary>
    /// <param name="advertisement"> <see cref="WorkerCapabilities.Playback"/>. </param>
    /// <param name="deviceId"> Device id. </param>
    internal static int AdvertisedPlaybackCapacity(NodePlaybackCapabilities? advertisement, string deviceId)
    {
        if (advertisement is not { AcceptsChunks: true } || advertisement.Devices == null) return 0;
        var device = advertisement.Devices.FirstOrDefault(d => d != null && string.Equals(d.DeviceId, deviceId, StringComparison.Ordinal));
        return device == null ? 0 : Math.Clamp(device.MaxConcurrency, 0, MaxPlaybackConcurrency);
    }

    /******************************************************************
     *  Master-set playback limits (NodeSettings)
     ******************************************************************/

    /// <summary> Largest accepted <see cref="DeviceConcurrencySetting.MaxConcurrency"/> (Library jobs) in the dialog. </summary>
    internal const int MaxLibraryJobs = 16;

    /// <summary> The master's "Max encodes" (<c>T</c>) of a device (card, else vendor entry), clamped to 1–64; null when not set. </summary>
    /// <param name="settings"> The node's settings on the master. </param>
    /// <param name="deviceId"> Device id. </param>
    internal static int? MasterMaxEncodes(NodeSettings? settings, string deviceId)
        => Hardware.HardwareCards.TryGetDeviceSetting(settings?.DeviceSettings, deviceId, out var device) && device?.MaxEncodes is int value
            ? Math.Clamp(value, 1, MaxSessionLimit)
            : null;

    /// <summary> The master's "Streams" (<c>P</c>) of a device (card, else vendor entry), clamped to 0–32; null when not set. </summary>
    /// <param name="settings"> The node's settings on the master. </param>
    /// <param name="deviceId"> Device id. </param>
    internal static int? MasterStreams(NodeSettings? settings, string deviceId)
        => Hardware.HardwareCards.TryGetDeviceSetting(settings?.DeviceSettings, deviceId, out var device) && device?.Streams is int value
            ? Math.Clamp(value, 0, MaxPlaybackConcurrency)
            : null;

    /// <summary>
    ///     The playback cap the master books for (node, device): its own Streams when set — for a remote node never above what
    ///     the node advertises, so a node that has not applied it yet (or an older node that never will) is not overcommitted —
    ///     else <paramref name="fallback"/>; never above Max encodes. A remote node the master switched off gets 0.
    /// </summary>
    /// <param name="settings"> The node's settings on the master. </param>
    /// <param name="deviceId"> Device id. </param>
    /// <param name="fallback"> This instance's own cap (self), or the node's advertised one (remote). </param>
    /// <param name="remote"> Whether the device is a remote node's. </param>
    internal static int MasterPlaybackCapacity(NodeSettings? settings, string deviceId, int fallback, bool remote)
    {
        if (remote && settings?.AcceptPlaybackChunks == false) return 0;
        var cap = MasterStreams(settings, deviceId) is int streams ? (remote ? Math.Min(streams, fallback) : streams) : fallback;
        return MasterMaxEncodes(settings, deviceId) is int total ? Math.Min(cap, total) : cap;
    }

    /// <summary>
    ///     The node's playback configuration with the master's settings for it laid over its own <c>cluster.json</c>, field by
    ///     field: <c>AcceptPlaybackChunks</c>, and per device Streams → <see cref="PlaybackDeviceSetting.MaxConcurrency"/> and Max
    ///     encodes → <see cref="PlaybackDeviceSetting.MaxSessions"/>. A field the master left unset keeps the node's own value;
    ///     with nothing set, <paramref name="local"/> itself.
    /// </summary>
    /// <param name="local"> The node's own configuration (never modified). </param>
    /// <param name="master"> The master's settings for this node, from the cluster state it polls. </param>
    internal static ClusterConfig OverlayMasterPlayback(ClusterConfig local, NodeSettings? master)
    {
        ArgumentNullException.ThrowIfNull(local);
        var devices = master?.DeviceSettings?.Where(d => d.Value != null && (d.Value.Streams != null || d.Value.MaxEncodes != null)).ToList() ?? [];
        if (master?.AcceptPlaybackChunks == null && devices.Count == 0) return local;
        var playback = local.PlaybackDevices == null
            ? new Dictionary<string, PlaybackDeviceSetting>(StringComparer.Ordinal)
            : local.PlaybackDevices.ToDictionary(d => d.Key, d => new PlaybackDeviceSetting { MaxConcurrency = d.Value?.MaxConcurrency, MaxSessions = d.Value?.MaxSessions },
                                                 StringComparer.Ordinal);
        foreach (var (deviceId, setting) in devices)
        {
            playback.TryGetValue(deviceId, out var own);
            if (own == null && Hardware.HardwareCards.TryGetDeviceSetting(local.PlaybackDevices, deviceId, out var vendor)) own = vendor;
            playback[deviceId] = new PlaybackDeviceSetting
            {
                MaxConcurrency = setting.Streams ?? own?.MaxConcurrency,
                MaxSessions    = setting.MaxEncodes ?? own?.MaxSessions,
            };
        }
        return local.WithPlayback(master?.AcceptPlaybackChunks ?? local.AcceptPlaybackChunks, playback.Count == 0 ? null : playback);
    }

    /// <summary>
    ///     Why the per-device numbers the master saves for a node are refused, or null: Library jobs 0–16, Max encodes 1–64,
    ///     Streams 0–32, and neither Library jobs nor Streams above Max encodes.
    /// </summary>
    /// <param name="settings"> The per-device settings being saved. </param>
    internal static string? ValidateDeviceSettings(IReadOnlyDictionary<string, DeviceConcurrencySetting>? settings)
    {
        if (settings == null) return null;
        foreach (var (deviceId, device) in settings)
        {
            if (device == null) continue;
            if (device.MaxConcurrency is < 0 or > MaxLibraryJobs) return $"{deviceId}: Library jobs must be 0–{MaxLibraryJobs}.";
            if (device.MaxEncodes is < 1 or > MaxSessionLimit) return $"{deviceId}: Max encodes must be 1–{MaxSessionLimit}.";
            if (device.Streams is < 0 or > MaxPlaybackConcurrency) return $"{deviceId}: Streams must be 0–{MaxPlaybackConcurrency}.";
            if (device.MaxEncodes is int total)
            {
                if (device.MaxConcurrency > total) return $"{deviceId}: Library jobs can't be more than Max encodes.";
                if (device.Streams > total) return $"{deviceId}: Streams can't be more than Max encodes.";
            }
        }
        return null;
    }

    /// <summary> A remote node's advertised hardware session limit for <paramref name="deviceId"/>, or null. </summary>
    /// <param name="advertisement"> <see cref="WorkerCapabilities.Playback"/>. </param>
    /// <param name="deviceId"> Device id. </param>
    internal static int? AdvertisedSessionLimit(NodePlaybackCapabilities? advertisement, string deviceId)
    {
        var device = advertisement?.Devices?.FirstOrDefault(d => d != null && string.Equals(d.DeviceId, deviceId, StringComparison.Ordinal));
        return device?.MaxSessions is int value ? Math.Clamp(value, 1, MaxSessionLimit) : null;
    }
}
