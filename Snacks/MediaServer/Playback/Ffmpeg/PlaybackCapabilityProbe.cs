using System.Diagnostics;
using Snacks.MediaServer.Playback.Decisions;
using Snacks.Models;
using Snacks.Services;

namespace Snacks.MediaServer.Playback.Ffmpeg;

/// <summary> What this host's ffmpeg can do for playback. </summary>
/// <param name="Capabilities"> Decider inputs (rung encoder, zscale tone map, DV tone mapper). </param>
/// <param name="FfmpegSignature">
///     Identity of the ffmpeg build (its <c>-version</c> first line): part of every rendition cache key, so an ffmpeg
///     upgrade never mixes old cached segments with new ones under one init.
/// </param>
/// <param name="Filters"> Every filter the build offers. </param>
/// <param name="BuildHash">
///     SHA-256 (16 hex characters) of the build's whole <c>-version</c> output — version, compiler, configure line and library
///     versions: the build part of every <see cref="EncoderSignature"/>.
/// </param>
public sealed record PlaybackEnvironment(PlaybackCapabilities Capabilities, string FfmpegSignature, IReadOnlySet<string> Filters, string BuildHash = "")
{
    /// <summary> The signature of <paramref name="encoder"/> on this build. </summary>
    /// <param name="encoder"> An encoder name. </param>
    public EncoderSignature SignatureOf(string encoder) => new(BuildHash, encoder, FfmpegPlaybackArgs.EncoderOptions(encoder));

    /// <summary>
    ///     The devices of this host's GPU vendor encoders (encoder → its <c>HardwareDevice</c>), from the
    ///     transcoder's hardware detection. Empty on macOS and without a detected GPU.
    /// </summary>
    public IReadOnlyDictionary<string, PlaybackEncoderDevice> EncoderDevices { get; init; } = new Dictionary<string, PlaybackEncoderDevice>(StringComparer.Ordinal);

    /// <summary>
    ///     libx264 when <see cref="PlaybackCapabilities.H264Encoder"/> is a GPU vendor's (offered only once its
    ///     self-test passed) and this build has libx264 — the H.264 encoder rungs use until then, and for good if it fails; else null.
    /// </summary>
    public string? FallbackH264 { get; init; }

    /// <summary> The device of <paramref name="encoder"/> on this host (<see cref="EncoderDevices"/>), or null. </summary>
    /// <param name="encoder"> An encoder name. </param>
    public PlaybackEncoderDevice? DeviceOf(string? encoder) => encoder != null && EncoderDevices.TryGetValue(encoder, out var device) ? device : null;

    /// <summary>
    ///     The build identity every rendition key carries: the <c>-version</c> first line plus the
    ///     <see cref="BuildHash"/> — two builds that print the same first line (Homebrew and the bundled 8.1.3) are told apart.
    /// </summary>
    public string RenditionSignature => BuildHash.Length > 0 ? FfmpegSignature + "|build=" + BuildHash : FfmpegSignature;
}

/// <summary>
///     Identity of one encoder configuration: the ffmpeg build (<see cref="PlaybackEnvironment.BuildHash"/>),
///     the encoder name and its fixed options. Two producers with the same signature make byte-compatible inits; self-test
///     results and measured speeds are kept per signature (cluster nodes advertise theirs).
/// </summary>
/// <param name="BuildHash"> The ffmpeg build. </param>
/// <param name="Encoder"> Encoder name (<c>libx264</c>, <c>h264_videotoolbox</c>, <c>hevc_videotoolbox</c>). </param>
/// <param name="Options"> Canonical fixed options (<see cref="FfmpegPlaybackArgs.EncoderOptions"/>). </param>
public sealed record EncoderSignature(string BuildHash, string Encoder, string Options)
{
    /// <summary> 22-character URL-safe id (128 bits of SHA-256). </summary>
    public string Id => Planning.SegmentPlan.UrlHash("snacks-encoder|" + BuildHash + "|" + Encoder + "|" + Options);
}

/// <summary>
///     Detects the playback environment once through the transcoder's <see cref="FfmpegCapabilityService"/> (encoders,
///     filters) and binary (<see cref="PlaybackBinaries"/>). The rung encoder is the detected hardware H.264 encoder only
///     where it is validated for playback (<c>h264_videotoolbox</c> on macOS), else <c>libx264</c>.
/// </summary>
/// <remarks>
///     Elsewhere the rung encoders are the best GPU device's H.264 and HEVC encoders the transcoder's own
///     hardware detection found working (NVIDIA, then Intel, then AMD), with libx264 as the fallback. They are only candidates:
///     each is offered once its self-test passed (<c>PlaybackEncoderRegistry.Offered</c>).
/// </remarks>
public sealed class PlaybackCapabilityProbe
{
    private readonly FfmpegCapabilityService _ffmpeg;
    private readonly Func<IReadOnlyList<HardwareDevice>?>? _devices;
    private readonly IPlaybackBinaries _binaries;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private PlaybackEnvironment? _cached;

    /// <summary> Creates the probe. </summary>
    /// <param name="ffmpeg"> The transcoder's capability inventory. </param>
    /// <param name="devices">
    ///     The transcoder's detected devices (<c>TranscodingService.GetDetectedDevices</c>; empty until its
    ///     detection finished — the environment is then not cached, so a GPU found a moment later is still used). The function
    ///     returns null where the host has no transcoder (no detection: no GPU encoder); a null function likewise.
    /// </param>
    /// <param name="binaries"> The ffmpeg whose <c>-version</c> signs the environment (default <see cref="PlaybackBinaries.Default"/>). </param>
    public PlaybackCapabilityProbe(FfmpegCapabilityService ffmpeg, Func<IReadOnlyList<HardwareDevice>?>? devices = null, IPlaybackBinaries? binaries = null)
    {
        ArgumentNullException.ThrowIfNull(ffmpeg);
        _ffmpeg   = ffmpeg;
        _devices  = devices;
        _binaries = binaries ?? PlaybackBinaries.Default;
    }

    /// <summary> The cached environment, or null before the first complete detection (no wait, no probe). </summary>
    public PlaybackEnvironment? Cached => _cached;

    /// <summary> The environment (detected on first use, then cached; <paramref name="refresh"/> re-detects). </summary>
    /// <param name="refresh"> Re-detect. </param>
    /// <param name="cancellationToken"> Cancels detection. </param>
    public async Task<PlaybackEnvironment> GetAsync(bool refresh = false, CancellationToken cancellationToken = default)
    {
        if (!refresh && _cached != null) return _cached;
        await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!refresh && _cached != null) return _cached;
            var encoders = await _ffmpeg.GetVideoEncodersAsync(refresh, cancellationToken).ConfigureAwait(false);
            var filters  = await _ffmpeg.GetFiltersAsync(cancellationToken).ConfigureAwait(false);
            var names    = encoders.Select(e => e.Encoder).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var (signature, buildHash) = await VersionAsync(_binaries.Ffmpeg, cancellationToken).ConfigureAwait(false);
            var macOs    = OperatingSystem.IsMacOS();
            IReadOnlyList<HardwareDevice>? detected = null;
            var detectionPending = false;
            if (!macOs && _devices != null)
            {
                try { detected = _devices(); }
                catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException) { detected = null; }
                // Detection always ends with a cpu device: an empty list means it is still running.
                detectionPending = detected is { Count: 0 };
            }
            var gpu      = GpuEncoders(detected ?? [], names, OperatingSystem.IsWindows());
            var h264     = gpu.H264 ?? ChooseEncoder(names, macOs);
            var environment = new PlaybackEnvironment(
                new PlaybackCapabilities
                {
                    H264Encoder           = h264,
                    HevcEncoder           = gpu.Hevc ?? ChooseHevcEncoder(names, macOs),
                    ZscaleToneMap         = filters.Contains("zscale") && filters.Contains("tonemap"),
                    // Tone mappers and the Dolby-Vision-aware one are validated by real runs before a session uses them
                    // (PlaybackEncoderRegistry.ToneMappersAsync); the filter list alone decides nothing more here.
                    DolbyVisionToneMapper = false,
                    Overlay               = filters.Contains("overlay"),
                },
                signature, filters, buildHash)
            {
                EncoderDevices = gpu.Devices,
                FallbackH264   = PlaybackEncoders.RequiresSelfTest(h264) && names.Contains(PlaybackEncoders.Libx264) ? PlaybackEncoders.Libx264 : null,
            };
            // Not cached while the transcoder's hardware detection is still running.
            if (encoders.Count > 0 && filters.Count > 0 && !detectionPending) _cached = environment;
            return environment;
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary> VideoToolbox H.264 on macOS when present, else libx264 when present, else none. </summary>
    /// <param name="encoders"> Detected encoder names. </param>
    /// <param name="macOs"> Whether this host is macOS. </param>
    public static string? ChooseEncoder(IReadOnlySet<string> encoders, bool macOs)
    {
        ArgumentNullException.ThrowIfNull(encoders);
        if (macOs && encoders.Contains(PlaybackEncoders.VideoToolboxH264)) return PlaybackEncoders.VideoToolboxH264;
        return encoders.Contains(PlaybackEncoders.Libx264) ? PlaybackEncoders.Libx264 : null;
    }

    /// <summary>
    ///     A hardware HEVC encoder for the 1080-class rung: VideoToolbox on macOS (validated for playback), else none — software HEVC
    ///     is too slow for playback. Elsewhere a GPU vendor's HEVC encoder comes from <see cref="GpuEncoders"/>.
    /// </summary>
    /// <param name="encoders"> Detected encoder names. </param>
    /// <param name="macOs"> Whether this host is macOS. </param>
    public static string? ChooseHevcEncoder(IReadOnlySet<string> encoders, bool macOs)
    {
        ArgumentNullException.ThrowIfNull(encoders);
        return macOs && encoders.Contains(PlaybackEncoders.VideoToolboxHevc) ? PlaybackEncoders.VideoToolboxHevc : null;
    }

    /// <summary> Device preference of GPU playback encoders: NVIDIA, then Intel, then AMD. </summary>
    private static readonly string[] GpuPreference = ["nvidia", "intel", "amd"];

    /// <summary>
    ///     The GPU vendor H.264 and HEVC encoders among <paramref name="devices"/> (the transcoder's detection:
    ///     each device lists the encoders its probe found working), in <see cref="GpuPreference"/> order, that this build has —
    ///     with the device each runs on. The H.264 and HEVC encoders may come from different devices.
    /// </summary>
    /// <param name="devices"> The transcoder's detected devices. </param>
    /// <param name="encoders"> This build's encoder names. </param>
    /// <param name="windows"> Whether this host is Windows. </param>
    public static (string? H264, string? Hevc, IReadOnlyDictionary<string, PlaybackEncoderDevice> Devices) GpuEncoders(
        IReadOnlyList<HardwareDevice> devices, IReadOnlySet<string> encoders, bool windows)
    {
        ArgumentNullException.ThrowIfNull(devices);
        ArgumentNullException.ThrowIfNull(encoders);
        string? h264 = null, hevc = null;
        var map = new Dictionary<string, PlaybackEncoderDevice>(StringComparer.Ordinal);
        foreach (var family in GpuPreference)
        {
            // Devices are cards (nvidia:0, intel:00:02.0, …): match the vendor, first card first.
            foreach (var device in devices.Where(d => d is { IsHardware: true } && Snacks.Services.Hardware.HardwareCards.VendorOf(d) == family))
            {
                foreach (var encoder in device.Encoders ?? [])
                {
                    if (!PlaybackEncoders.RequiresSelfTest(encoder) || !encoders.Contains(encoder)) continue;
                    if (PlaybackEncoders.IsHevc(encoder)) { if (hevc != null) continue; hevc = encoder; }
                    else { if (h264 != null) continue; h264 = encoder; }
                    map[encoder] = new PlaybackEncoderDevice(device.DeviceId, device.DevicePath, windows, device.ExplicitIndex ? device.Index : null);
                }
            }
        }
        return (h264, hevc, map);
    }

    private static async Task<(string Line, string Hash)> VersionAsync(string ffmpeg, CancellationToken cancellationToken)
    {
        try
        {
            // One MediaProcess run (10 s; a killed run is waited for, boundedly).
            var output = new CapturedOutput();
            var run = await MediaProcess.RunAsync(new ProcessSpec
            {
                FileName = ffmpeg, Arguments = ["-hide_banner", "-version"], RedirectStandardInput = false,
                Timeout = TimeSpan.FromSeconds(10), ReadOutput = output.ReadAsync,
            }, cancellationToken).ConfigureAwait(false);
            if (run.End == MediaProcessEnd.Cancelled) cancellationToken.ThrowIfCancellationRequested();
            if (run.End != MediaProcessEnd.Exited) return ("ffmpeg", "");
            var text  = output.Text;
            var first = text.Split('\n', 2)[0].Trim();
            var hash  = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text)))[..16];
            return (first.Length == 0 ? "ffmpeg" : first.Length > 200 ? first[..200] : first, hash);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            return ("ffmpeg", "");
        }
    }
}
