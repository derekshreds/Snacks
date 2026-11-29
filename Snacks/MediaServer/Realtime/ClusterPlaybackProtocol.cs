using System.Globalization;
using Snacks.MediaServer.Playback.Encoders;
using Snacks.MediaServer.Playback.Ffmpeg;
using Snacks.MediaServer.Playback.Planning;
using Snacks.Models;

namespace Snacks.MediaServer.Realtime;

/// <summary>
///     Identities shared by the master and node halves of cluster playback: the chunk protocol version and compatibility
///     id, the cluster device of a playback encoder, a producer's id
///     (node + encoder signature) and the filters a node advertises. Pure; no I/O.
/// </summary>
public static class ClusterPlaybackProtocol
{
    /// <summary> Version of the node chunk wire protocol (<c>NodePlaybackCapabilities.ProtocolVersion</c>). </summary>
    public const int Version = 1;

    /// <summary>
    ///     The image subtitle formats this build's nodes burn in (<c>NodePlaybackCapabilities.BurnInFormats</c>,
    ///     <c>BurnInSubtitle.FormatName</c>). A node that advertises none (an older build) is given PGS burn-in chunks only: it
    ///     refuses any other chunk file as not PGS, which would end the rendition for every viewer.
    /// </summary>
    public static IReadOnlyList<string> BurnInFormats { get; } = ["pgs", "vobsub", "dvb"];

    /// <summary> Whether a node advertising <paramref name="advert"/> burns in <paramref name="burnIn"/>. </summary>
    /// <param name="advert"> The node's advertisement. </param>
    /// <param name="burnIn"> The rung's burn-in track. </param>
    public static bool BurnsIn(NodePlaybackCapabilities advert, BurnInSubtitle burnIn)
    {
        ArgumentNullException.ThrowIfNull(advert);
        ArgumentNullException.ThrowIfNull(burnIn);
        if (!advert.Overlay) return false;
        return burnIn.Format == BurnInFormat.Pgs || (advert.BurnInFormats ?? []).Contains(BurnInSubtitle.FormatName(burnIn.Format), StringComparer.Ordinal);
    }

    /// <summary>
    ///     22-character id of everything master and node must share for a chunk's bytes to be what the master's key promises:
    ///     the wire protocol, the box splitter (<see cref="RenditionKeys.SplitterVersion"/>), the rung graph
    ///     (<see cref="VideoTranscodeSpec.GraphVersion"/>), the tone-map validation graph and the app version. The master
    ///     places chunks only on nodes advertising its own id; a node refuses work naming another.
    /// </summary>
    public static string CompatibilityId { get; } = SegmentPlan.UrlHash(string.Create(CultureInfo.InvariantCulture,
        $"snacks-cluster-playback|v{Version}|splitter={RenditionKeys.SplitterVersion}|gv={VideoTranscodeSpec.GraphVersion}|tmgv={PlaybackEncoderRegistry.ToneMapperGraphVersion}|app={AppVersion.Current}"));

    /// <summary>
    ///     The transcoder's cluster device (<c>HardwareDevice.DeviceId</c>, the <c>SlotLedger</c> key) that runs
    ///     <paramref name="encoder"/>: VideoToolbox → <c>apple</c>, libx264/libx265 → <c>cpu</c>, NVENC → <c>nvidia</c>,
    ///     Quick Sync → <c>intel</c>, AMF → <c>amd</c>, VAAPI → <c>intel</c> (the family the transcoder registers VAAPI
    ///     under unless the node detected an AMD render node — callers with a device list should prefer the device whose
    ///     encoders include it). Null for an encoder that is none of these.
    /// </summary>
    /// <param name="encoder"> An ffmpeg encoder name. </param>
    public static string? ClusterDeviceOf(string? encoder)
    {
        if (string.IsNullOrEmpty(encoder)) return null;
        if (encoder.EndsWith("_videotoolbox", StringComparison.Ordinal)) return "apple";
        if (encoder is "libx264" or "libx265") return "cpu";
        if (encoder.EndsWith("_nvenc", StringComparison.Ordinal)) return "nvidia";
        if (encoder.EndsWith("_qsv", StringComparison.Ordinal)) return "intel";
        if (encoder.EndsWith("_amf", StringComparison.Ordinal)) return "amd";
        if (encoder.EndsWith("_vaapi", StringComparison.Ordinal)) return "intel";
        return null;
    }

    /// <summary>
    ///     <see cref="ClusterDeviceOf(string?)"/> preferring the detected device whose encoders include
    ///     <paramref name="encoder"/> — an AMD GPU's VAAPI encoders run on <c>amd</c>, not the <c>intel</c> the name alone gives.
    /// </summary>
    /// <param name="encoder"> An ffmpeg encoder name. </param>
    /// <param name="devices"> The host's detected devices (the transcoder's <c>HardwareDevice</c> list). </param>
    public static string? ClusterDeviceOf(string? encoder, IEnumerable<HardwareDevice>? devices)
    {
        if (string.IsNullOrEmpty(encoder)) return null;
        foreach (var device in devices ?? [])
            if (device is { IsHardware: true } && !string.IsNullOrEmpty(device.DeviceId) && device.DeviceId != "cpu"
                && (device.Encoders ?? []).Contains(encoder, StringComparer.Ordinal))
                return device.DeviceId;
        return ClusterDeviceOf(encoder);
    }

    /// <summary>
    ///     Whether a device id can be the device that runs <paramref name="encoder"/>: its vendor
    ///     (<c>nvidia</c> of <c>nvidia:1</c>) is the encoder's family — VAAPI runs on Intel or AMD cards.
    /// </summary>
    /// <param name="deviceId"> A device id: a card (<c>vendor:key</c>) or a bare vendor, <c>cpu</c>, <c>apple</c>. </param>
    /// <param name="encoder"> An ffmpeg encoder name. </param>
    public static bool DeviceRunsEncoder(string? deviceId, string? encoder)
    {
        if (string.IsNullOrEmpty(deviceId) || string.IsNullOrEmpty(encoder)) return false;
        var vendor = Snacks.Services.Hardware.HardwareCards.VendorOf(deviceId);
        if (encoder.EndsWith("_vaapi", StringComparison.Ordinal)) return vendor is "intel" or "amd";
        var family = ClusterDeviceOf(encoder);
        return family != null && string.Equals(vendor, family, StringComparison.Ordinal);
    }

    /// <summary>
    ///     The id under which the master keeps what it learned about one producer — a node's encoder signature — next to its
    ///     own: 22 URL-safe characters of (node id, signature id). Two nodes with the same ffmpeg build share signature ids but
    ///     not hardware, so their self-tests and speeds are never merged.
    /// </summary>
    /// <param name="nodeId"> The node's cluster id. </param>
    /// <param name="signatureId"> <see cref="EncoderSignature.Id"/> on that node. </param>
    public static string ProducerId(string nodeId, string signatureId)
    {
        ArgumentException.ThrowIfNullOrEmpty(nodeId);
        ArgumentException.ThrowIfNullOrEmpty(signatureId);
        return SegmentPlan.UrlHash("snacks-producer|" + nodeId + "|" + signatureId);
    }

    /// <summary>
    ///     How players see a node (<c>transcode.nodes</c>): <c>node-</c> + 8 hex characters of a hash of its cluster
    ///     id — stable for that node, distinct between nodes, and saying nothing about the machine (host names stay in the admin
    ///     views).
    /// </summary>
    /// <param name="nodeId"> The node's cluster id. </param>
    public static string NodeLabel(string nodeId)
    {
        ArgumentException.ThrowIfNullOrEmpty(nodeId);
        var hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes("snacks-node-label|" + nodeId));
        return "node-" + Convert.ToHexStringLower(hash.AsSpan(0, 4));
    }

    /// <summary>
    ///     Filters a node advertises when its ffmpeg has them: tone mappers, hardware scalers, the overlays,
    ///     and the plumbing the rung graphs need. Anything else in its build is not advertised.
    /// </summary>
    public static IReadOnlyList<string> AdvertisedFilters { get; } =
    [
        "zscale", "tonemap", "tonemap_opencl", "tonemapx", "libplacebo", "scale_cuda", "scale_vt", "vpp_qsv",
        "overlay", "overlay_cuda", "overlay_opencl", "overlay_qsv", "overlay_vaapi", "overlay_videotoolbox",
        "hwdownload", "hwupload", "setparams", "trim", "bwdif",
    ];

    /// <summary> Filters that run on a GPU: removed from a node's environment when it offers software encoders only. </summary>
    public static IReadOnlySet<string> HardwareFilters { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        "scale_vt", "tonemap_opencl", "libplacebo", "scale_cuda", "vpp_qsv",
        "overlay_cuda", "overlay_opencl", "overlay_qsv", "overlay_vaapi", "overlay_videotoolbox",
    };
}
