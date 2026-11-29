using Snacks.Models;
using Snacks.Services.Hardware;

namespace Snacks.Services.Routing;

/// <summary>
///     Router for <see cref="MediaKind.Video"/>. Video jobs target real
///     hardware encoder families (cpu / intel / nvidia / amd) and respect
///     the cluster's codec / 4K / hwaccel preferences. Scoring is the
///     pre-extraction logic that previously lived in
///     <c>ClusterService.ScoreSlot</c>.
/// </summary>
public sealed class VideoJobRouter : IJobKindRouter
{
    private readonly TranscodingService _transcoder;

    public VideoJobRouter(TranscodingService transcoder) => _transcoder = transcoder;

    public MediaKind Kind => MediaKind.Video;

    /// <summary> Video uses real hardware devices; no synthetic id. </summary>
    public string? SyntheticDeviceId => null;

    public void PinRemoteEncoderOptions(EncoderOptions options, string deviceId, Func<string, string?> devicePathResolver)
    {
        // The master assigned this job to a specific device family — pin the
        // hardware acceleration so the encode lands where the scheduler intended
        // (and not on whichever device "auto" would have picked locally). CPU
        // jobs map to "none". HardwareDevicePath resolves the local /dev render
        // node so jobs land on the right adapter on hybrid laptops where the
        // discrete GPU may claim renderD128 and the iGPU sits on renderD129.
        // The id is one of this worker's cards (ClusterNodeJobService resolved it): the job
        // runs on the card's vendor and carries the card for its node, index and driver.
        options.HardwareAcceleration = deviceId == "cpu" ? "none" : HardwareCards.VendorOf(deviceId);
        options.HardwareDevicePath   = deviceId == "cpu" ? null : devicePathResolver(deviceId);
        options.HardwareCardId       = HardwareCards.IsCardId(deviceId) ? deviceId : null;
    }

    public int ScoreSlot(ClusterNode node, HardwareDevice device, WorkItem item, EncoderOptions options, ScoreContext ctx)
    {
        // Video never lands on the synthetic music device.
        if (device.DeviceId == "music") return -100;

        var ns = ctx.GetNodeSettings(node.NodeId);
        if (ns != null)
        {
            if (ns.Only4K   == true && !item.Is4K) return -100;
            if (ns.Exclude4K == true && item.Is4K) return -100;
        }

        var caps = node.Capabilities;
        if (caps == null) return item.VideoPlan is { IsAdvanced: true } ? -100 : 1;

        if (item.VideoPlan is { IsAdvanced: true } plan
            && caps.AdvancedVideoProtocolVersion < plan.ProtocolVersion)
            return -100;

        var exactEncoder = item.VideoPlan?.ExplicitEncoder;
        if (!string.IsNullOrWhiteSpace(exactEncoder)
            && !device.Encoders.Contains(exactEncoder, StringComparer.OrdinalIgnoreCase))
            return -100;

        if (caps.AvailableDiskSpaceBytes < item.Size * 2.5)
            return -100;

        // Codec-to-device match: every device must be able to encode the codec
        // the job is asking for. CPU supports all three; hardware devices may
        // not (e.g. AV1 requires recent silicon).
        var requestedCodec = (options.Codec ?? "").ToLowerInvariant();
        var codecKey = requestedCodec switch
        {
            "h265" or "hevc" => "h265",
            "h264" or "avc"  => "h264",
            "av1"            => "av1",
            _                => requestedCodec,
        };
        if (!device.SupportedCodecs.Any(c => c.Equals(codecKey, StringComparison.OrdinalIgnoreCase)))
            return -50;

        // An HDR source with tone mapping off keeps its HDR only off an 8-bit-only device
        // (Rockchip MPP): such a device counts as unable to encode it, so CPU can take it.
        // A pinned exact encoder is the user's choice and is never held back by it.
        bool sourceIsHdr = item.SourceIsHdr || (item.Probe != null && FfprobeService.IsHdr(item.Probe));
        bool KeepsHdr(HardwareDevice d) => HardwareCards.KeepsSourceDynamicRange(d, sourceIsHdr, options.TonemapHdrToSdr);
        if (string.IsNullOrWhiteSpace(exactEncoder) && !KeepsHdr(device)) return -50;

        // CPU is reserved for explicit "Software" jobs and for "auto" jobs on
        // nodes with no usable hardware encoder for the requested codec. Under
        // "auto" with hardware that can do the codec, or any specific-vendor
        // preference, CPU is excluded outright — we'd rather queue a job than
        // silently spend it on a slow software encode while a GPU sits idle.
        // "Usable" means present, enabled, and capable of the requested codec —
        // an Intel iGPU without AV1 encode shouldn't lock out the CPU on an AV1
        // job, otherwise the node deadlocks.
        var hw = options.HardwareAcceleration?.ToLower() ?? "auto";
        bool isCpu = device.DeviceId == "cpu";
        bool nodeHasUsableHardware = caps.Devices?.Any(d =>
            d.DeviceId != "cpu"
            && ctx.IsDeviceEnabled(node, d.DeviceId)
            && d.SupportedCodecs.Any(c => c.Equals(codecKey, StringComparison.OrdinalIgnoreCase))
            && KeepsHdr(d)) == true;
        // For an explicit vendor pick, is that vendor's device present, enabled, and
        // codec-capable on this node? When it isn't (absent, or present-but-incapable
        // like AV1 on a pre-RDNA3 Radeon) CPU is allowed as a software fallback so the
        // job isn't stranded forever. Mirrors TryReserveLocalDeviceSlot's
        // selectedVendorCanEncode on the local path.
        bool selectedVendorUsable = caps.Devices?.Any(d =>
            d.DeviceId != "cpu"
            && HardwareCards.MatchesPreference(d.DeviceId, hw)
            && ctx.IsDeviceEnabled(node, d.DeviceId)
            && d.SupportedCodecs.Any(c => c.Equals(codecKey, StringComparison.OrdinalIgnoreCase))
            && KeepsHdr(d)) == true;

        if (string.IsNullOrWhiteSpace(exactEncoder))
        {
            if (hw == "none" && !isCpu) return -50;                                          // software-only ⇒ CPU only
            if (hw != "none" && hw != "auto" && isCpu && selectedVendorUsable) return -50;   // specific vendor (usable) ⇒ never CPU; otherwise CPU is the software fallback
            if (hw == "auto" && isCpu && nodeHasUsableHardware) return -50;                  // auto + usable HW ⇒ never CPU
            if (hw != "none" && !isCpu && !HardwareCards.MatchesPreference(device.DeviceId, hw)
                && hw != "auto") return -50;                                                 // specific vendor (or card) ⇒ wrong family
        }

        int score = 1;
        if (!string.IsNullOrWhiteSpace(exactEncoder))                                       score += 20;
        else if (hw == "none")                                                             score += 6;
        else if (hw == "auto")                                                             score += isCpu ? 5 : 8;
        else if (HardwareCards.MatchesPreference(device.DeviceId, hw))                     score += 12;

        // Spread load: lightly prefer slots on devices with more headroom so a
        // node with two free NVENC slots takes the next two jobs before we start
        // filling its single QSV slot.
        int cap  = ctx.EffectiveDeviceCapacity(node, device);
        int used = ctx.UsedDeviceSlots(node, device.DeviceId);
        score += Math.Max(0, cap - used);

        return score;
    }

    public Task EncodeRemoteAsync(WorkItem item, EncoderOptions options, CancellationToken ct)
        => _transcoder.ConvertVideoForRemoteAsync(item, options, ct);

    public string ExpectedOutputExtension(EncoderOptions options) =>
        TranscodingService.FormatExtension(options.Format);
}
