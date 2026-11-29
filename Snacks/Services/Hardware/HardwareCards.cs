using Snacks.Models;

namespace Snacks.Services.Hardware;

/// <summary>
///     Card ids and vendor helpers. A card id is its vendor plus a card key — <c>intel:00:02.0</c> and
///     <c>amd:03:00.0</c> (Linux PCI slot; <c>intel:renderD128</c> without sysfs), <c>nvidia:1</c> (CUDA index),
///     <c>intel:1</c> (Windows DXGI adapter), <c>rockchip:0</c>. Single-instance devices (<c>apple</c>, <c>cpu</c>,
///     <c>music</c>) and older peers' per-vendor devices use the bare vendor, which is a valid id too.
/// </summary>
public static class HardwareCards
{
    /// <summary> The vendor part of a device id: everything before the first <c>:</c>, or the whole id. </summary>
    /// <param name="deviceId"> A card id or a bare vendor id. </param>
    public static string VendorOf(string? deviceId)
    {
        if (string.IsNullOrEmpty(deviceId)) return "";
        var colon = deviceId.IndexOf(':');
        return colon < 0 ? deviceId : deviceId[..colon];
    }

    /// <summary> The device's <see cref="HardwareDevice.Vendor"/>, or the vendor part of its id when an older peer sent none. </summary>
    /// <param name="device"> The device. </param>
    public static string VendorOf(HardwareDevice device)
    {
        ArgumentNullException.ThrowIfNull(device);
        return string.IsNullOrEmpty(device.Vendor) ? VendorOf(device.DeviceId) : device.Vendor;
    }

    /// <summary> <c>{vendor}:{key}</c>. </summary>
    /// <param name="vendor"> The vendor. </param>
    /// <param name="key"> The card key (PCI slot, render node, or index). </param>
    public static string CardId(string vendor, string key) => vendor + ":" + key;

    /// <summary> A PCI slot without the default <c>0000:</c> domain (<c>0000:03:00.0</c> → <c>03:00.0</c>); other domains stay. </summary>
    /// <param name="slot"> A sysfs <c>PCI_SLOT_NAME</c>. </param>
    public static string ShortPciSlot(string slot) =>
        slot.StartsWith("0000:", StringComparison.Ordinal) ? slot[5..] : slot;

    /// <summary> Whether <paramref name="deviceId"/> names one card (<c>vendor:key</c>) rather than a whole vendor. </summary>
    /// <param name="deviceId"> A device id. </param>
    public static bool IsCardId(string? deviceId) => deviceId?.Contains(':', StringComparison.Ordinal) == true;

    /// <summary>
    ///     Whether a hardware-acceleration preference selects <paramref name="deviceId"/>: the preference is the device's
    ///     vendor (<c>intel</c> selects every Intel card) or the device id itself (<c>nvidia:1</c> pins one card). The
    ///     non-vendor values <c>auto</c> and <c>none</c> select nothing here — callers apply their own rules to them.
    /// </summary>
    /// <param name="deviceId"> A device id. </param>
    /// <param name="preference"> <see cref="EncoderOptions.HardwareAcceleration"/>. </param>
    public static bool MatchesPreference(string? deviceId, string? preference)
    {
        if (string.IsNullOrEmpty(deviceId) || string.IsNullOrEmpty(preference)) return false;
        return string.Equals(deviceId, preference, StringComparison.OrdinalIgnoreCase)
            || string.Equals(VendorOf(deviceId), preference, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    ///     A per-device setting for <paramref name="deviceId"/>: its own entry, else — for a card — its vendor's entry, so a
    ///     setting saved before cards existed (<c>"nvidia": {…}</c>) applies to every card of that vendor.
    /// </summary>
    /// <typeparam name="T"> The setting type. </typeparam>
    /// <param name="settings"> Settings keyed by device id; null for none. </param>
    /// <param name="deviceId"> The device id. </param>
    /// <param name="setting"> The setting found. </param>
    public static bool TryGetDeviceSetting<T>(IReadOnlyDictionary<string, T>? settings, string? deviceId, out T setting)
    {
        setting = default!;
        if (settings == null || string.IsNullOrEmpty(deviceId)) return false;
        if (settings.TryGetValue(deviceId, out var own) && own != null) { setting = own; return true; }
        if (IsCardId(deviceId) && settings.TryGetValue(VendorOf(deviceId), out var vendor) && vendor != null) { setting = vendor; return true; }
        return false;
    }

    /// <summary>
    ///     The device list in the shape older masters understand (<see cref="WorkerCapabilities.Devices"/> on the wire):
    ///     one entry per vendor in place of its cards — id the bare vendor, the first card's name and node, the union of
    ///     the cards' codecs and encoders, and the sum of their default concurrency — and every other device as it is.
    ///     Entries carry only the fields older builds know, so a single-card host sends exactly what it always sent.
    /// </summary>
    /// <param name="devices"> This node's devices: cards plus <c>cpu</c>, <c>music</c>, …. </param>
    public static List<HardwareDevice> LegacyVendorDevices(IEnumerable<HardwareDevice> devices)
    {
        ArgumentNullException.ThrowIfNull(devices);
        var result = new List<HardwareDevice>();
        var vendors = new Dictionary<string, HardwareDevice>(StringComparer.Ordinal);
        foreach (var device in devices)
        {
            if (device == null) continue;
            if (!IsCardId(device.DeviceId))
            {
                result.Add(LegacyCopy(device, device.DeviceId));
                continue;
            }
            var vendor = VendorOf(device);
            if (!vendors.TryGetValue(vendor, out var entry))
            {
                entry = LegacyCopy(device, vendor);
                entry.SupportedCodecs.Clear();
                entry.Encoders.Clear();
                entry.DefaultConcurrency = 0;
                vendors[vendor] = entry;
                result.Add(entry);
            }
            foreach (var codec in device.SupportedCodecs ?? [])
                if (!entry.SupportedCodecs.Contains(codec, StringComparer.OrdinalIgnoreCase)) entry.SupportedCodecs.Add(codec);
            foreach (var encoder in device.Encoders ?? [])
                if (!entry.Encoders.Contains(encoder, StringComparer.OrdinalIgnoreCase)) entry.Encoders.Add(encoder);
            entry.DefaultConcurrency += Math.Max(0, device.DefaultConcurrency);
        }
        return result;
    }

    private static HardwareDevice LegacyCopy(HardwareDevice device, string id) => new()
    {
        DeviceId           = id,
        DisplayName        = device.DisplayName,
        SupportedCodecs    = new List<string>(device.SupportedCodecs ?? []),
        Encoders           = new List<string>(device.Encoders ?? []),
        DefaultConcurrency = device.DefaultConcurrency,
        IsHardware         = device.IsHardware,
        DevicePath         = device.DevicePath,
    };

    /// <summary> The card a worker runs a job on, and how it was chosen. </summary>
    /// <param name="Card"> The card (or device). </param>
    /// <param name="Exact"> The master named this device itself; false when a vendor id (or a card this node no longer has) was mapped. </param>
    /// <param name="Candidates"> How many cards could have taken a mapped job. </param>
    public sealed record WorkerCardChoice(HardwareDevice Card, bool Exact, int Candidates);

    /// <summary>
    ///     Maps the device a master named to one of this worker's devices: the device itself when the worker has it;
    ///     otherwise — a vendor id from a master that predates cards, or a card id the worker no longer has — the card of
    ///     that vendor with the most free slots that encodes the job's codec (and its exact encoder, when one is pinned),
    ///     ties in detection order. Null when no device fits. Never throws.
    /// </summary>
    /// <param name="requested"> <c>JobMetadata.DeviceId</c>. </param>
    /// <param name="devices"> This worker's detected devices. </param>
    /// <param name="codec"> The job's target codec. </param>
    /// <param name="exactEncoder"> The pinned encoder, if any. </param>
    /// <param name="freeSlots"> Free slots of a card on this worker. </param>
    public static WorkerCardChoice? ResolveWorkerCard(string requested, IReadOnlyList<HardwareDevice> devices, string? codec,
                                                      string? exactEncoder, Func<HardwareDevice, int> freeSlots)
    {
        if (string.IsNullOrEmpty(requested) || devices == null) return null;
        var exact = devices.FirstOrDefault(d => d != null && string.Equals(d.DeviceId, requested, StringComparison.Ordinal));
        if (exact != null) return new WorkerCardChoice(exact, true, 1);

        var vendor = VendorOf(requested);
        var candidates = devices
            .Select((device, order) => (device, order))
            .Where(c => c.device != null && IsCardId(c.device.DeviceId)
                        && string.Equals(VendorOf(c.device), vendor, StringComparison.Ordinal)
                        && TranscodingService.CanDeviceEncodeCodec(c.device, c.device.DeviceId, codec)
                        && (string.IsNullOrWhiteSpace(exactEncoder)
                            || (c.device.Encoders ?? []).Contains(exactEncoder, StringComparer.OrdinalIgnoreCase)))
            .ToList();
        if (candidates.Count == 0) return null;

        var best = candidates
            .OrderByDescending(c => SafeFree(freeSlots, c.device))
            .ThenBy(c => c.order)
            .First();
        return new WorkerCardChoice(best.device, false, candidates.Count);
    }

    private static int SafeFree(Func<HardwareDevice, int> freeSlots, HardwareDevice device)
    {
        try { return freeSlots(device); }
        catch (Exception) { return 0; }
    }

    /// <summary>
    ///     Whether <paramref name="device"/> may take an item beyond its codec list: Rockchip MPP encodes 8-bit only, so an
    ///     HDR source with tone mapping off goes elsewhere (to the CPU's libx265, which keeps HDR10) instead of losing its
    ///     HDR.
    /// </summary>
    /// <param name="device"> The device. </param>
    /// <param name="sourceIsHdr"> Whether the item's source is HDR. </param>
    /// <param name="tonemapHdrToSdr"> <see cref="EncoderOptions.TonemapHdrToSdr"/>. </param>
    public static bool KeepsSourceDynamicRange(HardwareDevice device, bool sourceIsHdr, bool tonemapHdrToSdr) =>
        !(sourceIsHdr && !tonemapHdrToSdr && string.Equals(VendorOf(device), "rockchip", StringComparison.Ordinal));
}
