using System.Globalization;
using System.Text;
using Snacks.MediaServer.Playback.Keyframes;
using Snacks.MediaServer.Playback.Planning;
using Snacks.MediaServer.Playback.Timeline;

namespace Snacks.MediaServer.Playback.Ffmpeg;

/// <summary> A source file a playback run reads: its version (cache identity) and absolute path. </summary>
/// <param name="Version"> File id, size and mtime. </param>
/// <param name="Path">
///     Absolute path, resolved only from a <c>LibraryFile</c> row the session may play (<c>PlayerPolicy.VersionsOf</c> /
///     <c>VersionViews.PlayableFileAsync</c>).
/// </param>
public sealed record PlaybackInput(SourceVersion Version, string Path);

/// <summary> Video of a Direct Stream variant: the source stream copied. </summary>
public sealed record VideoCopySpec
{
    /// <summary> Write the <c>hvc1</c> sample entry (HEVC; MKV has no fourcc and ffmpeg defaults to <c>hev1</c>). </summary>
    public bool TagHvc1 { get; init; }

    /// <summary> Strip Dolby Vision RPUs (<c>-bsf:v dovi_rpu=strip=1</c>) so P7/P8 base layers play as HDR10/HLG. </summary>
    public bool StripDolbyVisionRpu { get; init; }

    /// <summary>
    ///     Keep Dolby Vision for a device that shows it: the RPUs stay in the stream and the init carries the source's
    ///     <c>dvcC</c>/<c>dvvC</c> record, which ffmpeg's MP4 muxer writes only under <c>-strict unofficial</c>.
    /// </summary>
    public bool KeepDolbyVision { get; init; }

    /// <summary> Canonical text of everything that changes the bytes of this variant's segments. </summary>
    public string Canonical => $"copy|hvc1={(TagHvc1 ? 1 : 0)}|dvstrip={(StripDolbyVisionRpu ? 1 : 0)}" + (KeepDolbyVision ? "|dvkeep=1" : "");
}

/// <summary> Encoders a playback rung may use (each validated for playback; <c>hevc_videotoolbox</c> for Main SDR). </summary>
public static class PlaybackEncoders
{
    /// <summary> Software H.264 (any platform). </summary>
    public const string Libx264 = "libx264";

    /// <summary> Apple VideoToolbox H.264 (macOS; validated for playback on this platform). </summary>
    public const string VideoToolboxH264 = "h264_videotoolbox";

    /// <summary>
    ///     Apple VideoToolbox HEVC (macOS hardware). Measured: Main profile with <c>-tag:v hvc1</c>, no B-frames,
    ///     forced keyframes honoured, and no <c>-level</c> option — it picks the smallest level whose picture size and Main-tier
    ///     bitrate hold the stream (<see cref="VideoTranscodeSpec.HevcLevelFor"/>).
    /// </summary>
    public const string VideoToolboxHevc = "hevc_videotoolbox";

    /******************************************************************
     *  GPU vendors — offered only after their self-test passed
     ******************************************************************/

    /// <summary> NVIDIA NVENC H.264. </summary>
    public const string NvencH264 = "h264_nvenc";

    /// <summary> NVIDIA NVENC HEVC. </summary>
    public const string NvencHevc = "hevc_nvenc";

    /// <summary> Intel Quick Sync H.264. </summary>
    public const string QsvH264 = "h264_qsv";

    /// <summary> Intel Quick Sync HEVC. </summary>
    public const string QsvHevc = "hevc_qsv";

    /// <summary> VAAPI H.264 (Intel or AMD on Linux). </summary>
    public const string VaapiH264 = "h264_vaapi";

    /// <summary> VAAPI HEVC (Intel or AMD on Linux). </summary>
    public const string VaapiHevc = "hevc_vaapi";

    /// <summary> AMD AMF H.264 (Windows). </summary>
    public const string AmfH264 = "h264_amf";

    /// <summary> AMD AMF HEVC (Windows). </summary>
    public const string AmfHevc = "hevc_amf";

    /// <summary>
    ///     The GPU vendors' encoders: their argv follows the transcoder's per-vendor branches, but they are not validated for
    ///     playback as VideoToolbox is, so a host offers one only once its self-test passed
    ///     (<see cref="RequiresSelfTest"/>); until then, and when it fails, rungs use libx264.
    /// </summary>
    public static IReadOnlyList<string> GpuVendors { get; } = [NvencH264, NvencHevc, QsvH264, QsvHevc, VaapiH264, VaapiHevc, AmfH264, AmfHevc];

    /// <summary> Whether <paramref name="encoder"/> is offered only after a passed self-test (a GPU vendor's, <see cref="GpuVendors"/>). </summary>
    /// <param name="encoder"> An encoder name. </param>
    public static bool RequiresSelfTest(string? encoder) => encoder is NvencH264 or NvencHevc or QsvH264 or QsvHevc or VaapiH264 or VaapiHevc or AmfH264 or AmfHevc;

    /// <summary> Whether <paramref name="encoder"/> produces HEVC. </summary>
    /// <param name="encoder"> An encoder name. </param>
    public static bool IsHevc(string? encoder) => encoder is VideoToolboxHevc or NvencHevc or QsvHevc or VaapiHevc or AmfHevc;

    /// <summary> Whether <paramref name="encoder"/> is one a playback rung can use (libx264, VideoToolbox or a GPU vendor's). </summary>
    /// <param name="encoder"> An encoder name. </param>
    public static bool IsKnown(string? encoder) => encoder is Libx264 or VideoToolboxH264 or VideoToolboxHevc || RequiresSelfTest(encoder);

    /// <summary>
    ///     How the admin views name a GPU vendor's encoder family (<c>NVENC</c>, <c>Quick Sync</c>, <c>VAAPI</c>, <c>AMF</c>,
    ///     <c>VideoToolbox</c>, <c>libx264</c>).
    /// </summary>
    /// <param name="encoder"> An encoder name. </param>
    public static string FamilyName(string? encoder)
    {
        if (string.IsNullOrEmpty(encoder)) return "";
        if (encoder.EndsWith("_nvenc", StringComparison.Ordinal)) return "NVENC";
        if (encoder.EndsWith("_qsv", StringComparison.Ordinal)) return "Quick Sync";
        if (encoder.EndsWith("_vaapi", StringComparison.Ordinal)) return "VAAPI";
        if (encoder.EndsWith("_amf", StringComparison.Ordinal)) return "AMF";
        if (encoder.EndsWith("_videotoolbox", StringComparison.Ordinal)) return "VideoToolbox";
        return encoder;
    }
}

/// <summary>
///     The device a GPU vendor's playback encoder runs on, as this host's transcoder detected it
///     (<c>HardwareDevice</c>). Never part of a key or of the cluster wire: every producer resolves its own.
/// </summary>
/// <param name="ClusterDevice"> The transcoder's device id (a card such as <c>nvidia:0</c> or <c>intel:00:02.0</c>, or a vendor from an older detection): the slot-ledger key. </param>
/// <param name="DevicePath"> The render node a VAAPI or Quick Sync encoder opens (Linux); null = the transcoder's default. </param>
/// <param name="Windows"> Whether the producing host is Windows (Quick Sync opens its device differently there). </param>
/// <param name="GpuIndex"> The card's index when commands must name it (several cards of its vendor): NVENC <c>-gpu</c>, a Windows Quick Sync adapter; null otherwise. </param>
public sealed record PlaybackEncoderDevice(string ClusterDevice, string? DevicePath, bool Windows, int? GpuIndex = null);

/// <summary>
///     How a rung maps HDR (PQ/HLG) to SDR BT.709. Each is capability-detected and validated by a
///     real run on this host before a session may use it (<c>PlaybackEncoderRegistry.ToneMappersAsync</c>); the mapper is
///     part of the rung's cache key.
/// </summary>
public enum ToneMapper
{
    /// <summary> No tone mapping (an SDR source). </summary>
    None = 0,

    /// <summary> Software: <c>zscale</c> (libzimg) + <c>tonemap=hable</c> (~50 fps 4K → 1080p on Apple Silicon). </summary>
    Zscale,

    /// <summary>
    ///     Apple hardware: VideoToolbox decode, <c>scale_vt</c> colour conversion with a highlight roll-off (~99 fps
    ///     4K → 1080p). Frames stay on the GPU into a VideoToolbox encoder; a software consumer (libx264, the burn-in overlay)
    ///     gets them through <c>hwdownload,format=p010le</c> (nv12 fails).
    /// </summary>
    VideoToolbox,

    /// <summary> <c>libplacebo</c> (Vulkan; BT.2390). The only Dolby-Vision-aware mapper (profile 5) when built with it. Not on this Mac's builds. </summary>
    Libplacebo,

    /// <summary> <c>tonemap_opencl</c> (hable). Not on this Mac's builds. </summary>
    OpenCl,

    /// <summary> <c>tonemapx</c> (jellyfin-ffmpeg's SIMD software mapper, BT.2390). Not on this Mac's builds. </summary>
    Tonemapx,

    /// <summary> Intel Quick Sync <c>vpp_qsv</c> (<c>tonemap=1</c>). Not on this Mac's builds. </summary>
    Qsv,
}

/// <summary> Names of <see cref="ToneMapper"/> in keys, settings and logs. </summary>
public static class ToneMappers
{
    /// <summary> Preference order: hardware first, software zscale last. </summary>
    public static IReadOnlyList<ToneMapper> Preference { get; } =
        [ToneMapper.VideoToolbox, ToneMapper.Libplacebo, ToneMapper.OpenCl, ToneMapper.Tonemapx, ToneMapper.Qsv, ToneMapper.Zscale];

    /// <summary> Short name (<c>zscale</c>, <c>videotoolbox</c>, <c>libplacebo</c>, <c>opencl</c>, <c>tonemapx</c>, <c>qsv</c>). </summary>
    /// <param name="mapper"> A mapper. </param>
    public static string Name(ToneMapper mapper) => mapper switch
    {
        ToneMapper.Zscale       => "zscale",
        ToneMapper.VideoToolbox => "videotoolbox",
        ToneMapper.Libplacebo   => "libplacebo",
        ToneMapper.OpenCl       => "opencl",
        ToneMapper.Tonemapx     => "tonemapx",
        ToneMapper.Qsv          => "qsv",
        _                       => "none",
    };

    /// <summary> The ffmpeg filters a mapper needs (all must be in the build's filter list before it is validated). </summary>
    /// <param name="mapper"> A mapper. </param>
    public static IReadOnlyList<string> RequiredFilters(ToneMapper mapper) => mapper switch
    {
        ToneMapper.Zscale       => ["zscale", "tonemap"],
        ToneMapper.VideoToolbox => ["scale_vt", "hwdownload"],
        ToneMapper.Libplacebo   => ["libplacebo"],
        ToneMapper.OpenCl       => ["tonemap_opencl", "hwupload", "hwdownload"],
        ToneMapper.Tonemapx     => ["tonemapx"],
        ToneMapper.Qsv          => ["vpp_qsv", "hwupload", "hwdownload"],
        _                       => [],
    };

    /// <summary>
    ///     Whether the mapper's frames stay on a device a hardware encoder takes directly: VideoToolbox frames into a
    ///     VideoToolbox encoder (no download). Every other combination ends in software <c>yuv420p</c> frames.
    /// </summary>
    /// <param name="mapper"> A mapper. </param>
    /// <param name="encoder"> The rung's encoder. </param>
    /// <param name="burnIn"> Whether an overlay (software) follows the mapper. </param>
    public static bool KeepsHardwareFrames(ToneMapper mapper, string encoder, bool burnIn)
        => mapper == ToneMapper.VideoToolbox && !burnIn && encoder is PlaybackEncoders.VideoToolboxH264 or PlaybackEncoders.VideoToolboxHevc;

    /// <summary>
    ///     Whether one chunk can run <paramref name="mapper"/> before <paramref name="encoder"/>. A VAAPI or Quick
    ///     Sync encoder opens the graph's filter device (its upload target), which the OpenCL, Vulkan and Quick Sync mappers
    ///     own already; only Quick Sync after the Quick Sync mapper shares it. Every other pairing needs no shared device.
    /// </summary>
    /// <param name="mapper"> A mapper. </param>
    /// <param name="encoder"> The rung's encoder. </param>
    public static bool PairsWith(ToneMapper mapper, string encoder) => encoder switch
    {
        PlaybackEncoders.VaapiH264 or PlaybackEncoders.VaapiHevc => mapper is not (ToneMapper.OpenCl or ToneMapper.Libplacebo or ToneMapper.Qsv),
        PlaybackEncoders.QsvH264 or PlaybackEncoders.QsvHevc     => mapper is not (ToneMapper.OpenCl or ToneMapper.Libplacebo),
        _                                                        => true,
    };
}

/// <summary> The format of an image subtitle track a rung burns in (VobSub and DVB beside PGS). </summary>
public enum BurnInFormat
{
    /// <summary> PGS (<c>hdmv_pgs_subtitle</c>, a <c>.sup</c> sidecar): each chunk gets a re-timed <c>.sup</c>. </summary>
    Pgs,

    /// <summary> VobSub (<c>dvd_subtitle</c>, an <c>.idx</c>/<c>.sub</c> sidecar pair): each chunk gets a trimmed Matroska copy. </summary>
    VobSub,

    /// <summary> DVB (<c>dvb_subtitle</c>, recordings): each chunk gets a trimmed Matroska copy. </summary>
    Dvb,
}

/// <summary>
///     The image subtitle track a rung burns in: a PGS track, extracted once per (file version, track) to a <c>.sup</c>
///     sidecar, of which every chunk gets a small re-timed copy (<c>Subtitles/PgsDisplaySets</c>). Or a VobSub or DVB
///     track, extracted once per (file version, track) to a Matroska file (<c>.mks</c>, with
///     the list of its packet times), of which every chunk gets a trimmed copy from the last event that starts at or before the
///     chunk's first frame (ffmpeg <c>-c copy</c>, rebased to that event, put back on the source clock with <c>-itsoffset</c>).
/// </summary>
public sealed record BurnInSubtitle
{
    /// <summary> The contract subtitle id (<c>e3</c> embedded, a sidecar's stable id). </summary>
    public required string Id { get; init; }

    /// <summary> The track's format; PGS unless set. </summary>
    public BurnInFormat Format { get; init; }

    /// <summary> ffprobe stream index of an embedded track. </summary>
    public int? StreamIndex { get; init; }

    /// <summary> File name of a sidecar <c>.sup</c> in the video's folder (sidecar tracks only). </summary>
    public string? SidecarFile { get; init; }

    /// <summary>
    ///     <c>{size}-{mtime ticks}</c> of the sidecar file when the session was decided: a sidecar can change without the video
    ///     changing, so its own version is part of the key (embedded tracks are covered by the video's version).
    /// </summary>
    public string? SidecarVersion { get; init; }

    /// <summary>
    ///     Seconds a <c>.sup</c> sidecar's times are behind source PTS — the video's container start time, the
    ///     rule text sidecars follow (<see cref="Subtitles.VttOptions.ShiftSidecarsByStartTime"/>: sidecars are authored on the
    ///     0-based clock players show). 0 for embedded tracks, which carry source PTS.
    /// </summary>
    public double SidecarShiftSeconds { get; init; }

    /// <summary>
    ///     The video's container start time (source PTS of its first packet), where the track's 32-bit
    ///     PGS times are unwrapped from. Derived from the file version, so not part of the key.
    /// </summary>
    public double SourceStartSeconds { get; init; }

    /// <summary>
    ///     Canonical text appended to the rung's key. A VobSub or DVB track adds its format (its chunks are burned with another
    ///     graph, the canvas stretched to the frame); a PGS track's text carries no format token.
    /// </summary>
    public string Canonical => "bi=" + Id + (SidecarVersion is { } version ? "@" + version : "")
                               + (SidecarShiftSeconds != 0 ? "@s" + ((long)Math.Round(SidecarShiftSeconds * 1_000_000)).ToString(CultureInfo.InvariantCulture) : "")
                               + (Format != BurnInFormat.Pgs ? "@f=" + FormatName(Format) : "");

    /// <summary> Whether each chunk gets a trimmed Matroska copy of the track (VobSub, DVB) rather than a re-timed <c>.sup</c> (PGS). </summary>
    public bool Matroska => Format != BurnInFormat.Pgs;

    /// <summary> The wire and key name of <paramref name="format"/> (<c>pgs</c>, <c>vobsub</c>, <c>dvb</c>). </summary>
    /// <param name="format"> A format. </param>
    public static string FormatName(BurnInFormat format) => format switch
    {
        BurnInFormat.VobSub => "vobsub",
        BurnInFormat.Dvb    => "dvb",
        _                   => "pgs",
    };

    /// <summary> The format named <paramref name="name"/> (<see cref="FormatName"/>; null or empty = PGS), or null when it is none. </summary>
    /// <param name="name"> A wire name. </param>
    public static BurnInFormat? ParseFormat(string? name) => name switch
    {
        null or "" or "pgs" => BurnInFormat.Pgs,
        "vobsub"            => BurnInFormat.VobSub,
        "dvb"               => BurnInFormat.Dvb,
        _                   => null,
    };
}

/// <summary>
///     The per-chunk subtitle input of a burn-in chunk: a <c>.sup</c> written for the chunk's range (its first display set
///     at or before the chunk's first frame) whose times are relative to <paramref name="OffsetSeconds"/>, the source time
///     ffmpeg adds back with <c>-itsoffset</c> (PGS times are 32-bit at 90 kHz: relative times never wrap). For
///     a VobSub or DVB track, a Matroska copy of the track trimmed from the last event that starts at or before the chunk's first
///     frame, its time 0 being that event (<paramref name="OffsetSeconds"/>, on the source clock).
/// </summary>
/// <param name="Path"> Absolute path of the chunk's <c>.sup</c>. </param>
/// <param name="OffsetSeconds"> Source time of PTS 0 in the file. </param>
public sealed record BurnInChunk(string Path, double OffsetSeconds);

/// <summary>
///     Video of a transcoded rung, fully resolved so every producer of the rung emits the same profile, level,
///     keyframe interval, B-frames, colour tags and exact frame size.
/// </summary>
public sealed record VideoTranscodeSpec
{
    /// <summary>
    ///     <see cref="PlaybackEncoders.Libx264"/>, <see cref="PlaybackEncoders.VideoToolboxH264"/>, <see cref="PlaybackEncoders.VideoToolboxHevc"/>,
    ///     or one of <see cref="PlaybackEncoders.GpuVendors"/>.
    /// </summary>
    public required string Encoder { get; init; }

    /// <summary> Output width (even; anamorphic sources are converted to square pixels). </summary>
    public required int Width { get; init; }

    /// <summary> Output height (even). </summary>
    public required int Height { get; init; }

    /// <summary> Target bitrate in bits per second. </summary>
    public required long Bitrate { get; init; }

    /// <summary> VBV maximum rate (bits per second; 1.1 × target). </summary>
    public long MaxRate => Bitrate * 11 / 10;

    /// <summary>
    ///     VBV buffer (bits): 1 × target. A 2 × buffer lets a 4 s libx264 segment reach 1.3 × its target over complexity steps
    ///     (measured 5.21 Mb/s at a 4 Mb/s rung), above the declared <c>BANDWIDTH</c>.
    /// </summary>
    public long BufferSize => Bitrate;

    /// <summary>
    ///     The most bits per second any window of at least <paramref name="windowSeconds"/> can carry under the rung's VBV
    ///     (maximum rate plus the whole buffer spent in that window): the honest <c>BANDWIDTH</c> of a rung whose segments
    ///     count over such windows.
    /// </summary>
    /// <param name="windowSeconds"> The shortest window that counts (see <c>PlaybackSessionService.PeakWindow</c>). </param>
    public long PeakBitrate(double windowSeconds) => PeakOf(Bitrate, windowSeconds);

    /// <summary> <see cref="PeakBitrate"/> of a rung whose target is <paramref name="bitrate"/>. </summary>
    private static long PeakOf(long bitrate, double windowSeconds)
        => bitrate * 11 / 10 + (long)Math.Ceiling(bitrate / Math.Max(1.0, double.IsFinite(windowSeconds) ? windowSeconds : 1.0));

    /// <summary>
    ///     The largest target (whole kb/s) whose <see cref="PeakBitrate"/> over <paramref name="windowSeconds"/> stays below
    ///     <paramref name="peakBitsPerSecond"/>; 0 when none does (the cap a Direct Stream ladder's rungs are
    ///     planned under, so each declares less than the copied Original's measured peak).
    /// </summary>
    /// <param name="peakBitsPerSecond"> The bound (exclusive). </param>
    /// <param name="windowSeconds"> The window the peak counts over (as for <see cref="PeakBitrate"/>). </param>
    public static long MaxBitrateUnder(long peakBitsPerSecond, double windowSeconds)
    {
        if (peakBitsPerSecond <= 1) return 0;
        var window = Math.Max(1.0, double.IsFinite(windowSeconds) ? windowSeconds : 1.0);
        var bitrate = (long)Math.Floor((peakBitsPerSecond - 1) / (1.1 + 1 / window)) / 1000 * 1000;
        while (bitrate > 0 && PeakOf(bitrate, window) >= peakBitsPerSecond) bitrate -= 1000;
        return Math.Max(0, bitrate);
    }

    /// <summary>
    ///     Whether interlaced source frames are deinterlaced (<c>bwdif</c>, one frame per frame) before scaling (a 1080i
    ///     source otherwise keeps its combing on every rung, tagged progressive). Part of the key.
    /// </summary>
    public bool Deinterlace { get; init; }

    /// <summary>
    ///     Least time between two kept frames of a decimated rung (<see cref="FrameDecimation"/> &gt; 1): (d − ½) source frame
    ///     intervals, so decimation follows the frames' times (a variable-frame-rate source whose frames are farther apart keeps
    ///     them all). 0 = by count (<c>not(mod(n,d))</c>, specs made without a source frame rate).
    /// </summary>
    public double DecimationSpacing { get; init; }

    /// <summary>
    ///     Level as ffmpeg takes it (<c>3.1</c>, <c>4.0</c>, <c>4.2</c> …); pins the CODECS string. H.264 encoders get it as
    ///     <c>-level:v</c>; for HEVC VideoToolbox (which has no level option) it is the level the encoder picks.
    /// </summary>
    public required string Level { get; init; }

    /// <summary> Keep every n-th source frame (1 = source frame rate; &gt; 60 fps sources are decimated). </summary>
    public int FrameDecimation { get; init; } = 1;

    /// <summary> How HDR (PQ/HLG) is mapped to SDR BT.709 (<see cref="ToneMapper.None"/> for an SDR source). Part of the key. </summary>
    public ToneMapper ToneMapper { get; init; }

    /// <summary> Whether the rung tone-maps HDR to SDR. </summary>
    public bool ToneMap => ToneMapper != ToneMapper.None;

    /// <summary>
    ///     The rung's dynamic range — <see cref="Playlists.VideoRange.Sdr"/> (the default), or an HDR rung
    ///     that keeps the source's PQ or HLG: HEVC Main10, BT.2020, 10-bit frames, the source's static HDR10 metadata (mastering
    ///     display, content light level) passed through, never tone-mapped. Part of the key only when set.
    /// </summary>
    public Playlists.VideoRange Range { get; init; } = Playlists.VideoRange.Sdr;

    /// <summary> Whether the rung keeps HDR (<see cref="Range"/> is PQ or HLG). </summary>
    public bool Hdr => Range != Playlists.VideoRange.Sdr;

    /// <summary>
    ///     An HDR rung whose source VideoToolbox decodes (HEVC 4:2:0, not rotated or interlaced): a VideoToolbox
    ///     HEVC encoder then decodes, scales (<c>scale_vt</c>, no colour conversion) and encodes on the GPU — measured 0.43 CPU-s
    ///     for 6 s of 4K PQ → 1080p against 5.8 CPU-s through software frames, with the same PQ, BT.2020 and mastering metadata.
    ///     Any other producer of the rung ignores it (software frames). Part of the pinned key only (<see cref="Canonical"/>): the
    ///     declared output is the same either way.
    /// </summary>
    public bool VideoToolboxFrames { get; init; }

    /// <summary> Whether this rung's graph runs on VideoToolbox frames (<see cref="VideoToolboxFrames"/> with a VideoToolbox HEVC encoder). </summary>
    public bool KeepsVideoToolboxFrames => VideoToolboxFrames && Hdr && Encoder == PlaybackEncoders.VideoToolboxHevc && ToneMapper == ToneMapper.None && BurnIn == null && !Deinterlace;

    /// <summary> The image subtitle burned into every frame, if any. Part of the key. </summary>
    public BurnInSubtitle? BurnIn { get; init; }

    /// <summary>
    ///     The same rung without tone mapping or burn-in (encoder self-tests and benchmarks run on synthetic SDR frames). An HDR
    ///     rung stays HDR (10-bit, its tags) but on software frames: a synthetic source has no VideoToolbox frames.
    /// </summary>
    public VideoTranscodeSpec Plain => ToneMapper == ToneMapper.None && BurnIn == null && !VideoToolboxFrames
        ? this
        : this with { ToneMapper = ToneMapper.None, BurnIn = null, VideoToolboxFrames = false };

    /// <summary> Output colour primaries tag (<c>bt709</c>, <c>smpte170m</c>, <c>bt470bg</c>). </summary>
    public string ColorPrimaries { get; init; } = "bt709";

    /// <summary> Output transfer tag. </summary>
    public string ColorTransfer { get; init; } = "bt709";

    /// <summary> Output matrix tag. </summary>
    public string ColorSpace { get; init; } = "bt709";

    /// <summary> <c>h264</c> or <c>hevc</c> (the session's <c>variants[].codec</c>). </summary>
    public string VideoCodec => PlaybackEncoders.IsHevc(Encoder) ? "hevc" : "h264";

    /// <summary>
    ///     RFC 6381 codec string the rung declares: H.264 High at <see cref="Level"/> (<c>avc1.6400XX</c>), or HEVC Main at
    ///     the level VideoToolbox picks (<c>hvc1.1.6.L{30 × level}.B0</c>, as measured).
    /// </summary>
    /// <remarks> An HDR rung declares HEVC Main10 (<c>hvc1.2.4.L{30 × level}.B0</c>). </remarks>
    public string Codec => PlaybackEncoders.IsHevc(Encoder)
        ? (Hdr ? "hvc1.2.4.L" : "hvc1.1.6.L") + LevelIdc.ToString(CultureInfo.InvariantCulture) + ".B0"
        : "avc1.6400" + LevelIdc.ToString("X2", CultureInfo.InvariantCulture);

    /// <summary> <c>level_idc</c> of <see cref="Level"/>: H.264 10 × level (4.0 → 40), HEVC 30 × level (4.0 → 120). </summary>
    public int LevelIdc => (int)Math.Round(double.Parse(Level, CultureInfo.InvariantCulture) * (PlaybackEncoders.IsHevc(Encoder) ? 30 : 10));

    /// <summary>
    ///     B-frames pinned per encoder: x264 veryfast uses 3, VideoToolbox (H.264 and HEVC) emits none, and every GPU vendor's
    ///     encoder is told none (<c>-bf 0</c>), like VideoToolbox.
    /// </summary>
    public int BFrames => Encoder == PlaybackEncoders.Libx264 ? 3 : 0;

    /// <summary> GOP length: long enough that only the forced boundary IDRs occur (600). </summary>
    public int GopFrames => 600;

    /// <summary>
    ///     Canonical text of everything that changes the bytes of this rung's segments. A plain rung's text carries <c>tm0</c>;
    ///     a tone-mapped rung names its mapper (<c>tm=zscale</c>; its inits drop the source's <c>mdcv</c>/<c>clli</c>) and a
    ///     burn-in track adds its own token.
    /// </summary>
    /// <remarks>
    ///     The graph (<see cref="GraphVersion"/>) changes the bytes of every rung — limited-range output from full-range sources,
    ///     a 1 × VBV buffer, time-based decimation — so the text names the VBV and the graph version: segments of earlier graphs
    ///     are never mixed with new ones (or served after a graph change).
    /// </remarks>
    public string Canonical => string.Create(CultureInfo.InvariantCulture,
        $"{VideoCodec}|{Encoder}|{Width}x{Height}|{Bitrate}|vbv{MaxRate}/{BufferSize}|L{Level}|bf{BFrames}|g{GopFrames}|dec{FrameDecimation}{DecimationToken}|{ToneMapToken}|{ColorPrimaries}/{ColorTransfer}/{ColorSpace}|gv{GraphVersion}")
        + (Deinterlace ? "|di=bwdif" : "")
        + (BurnIn is { } burnIn ? "|" + burnIn.Canonical : "")
        + HdrToken + (KeepsVideoToolboxFrames ? "|vtf" : "");

    /// <summary>
    ///     The <b>declared</b> output of the rung — what every producer of an open
    ///     (per-segment-init) rendition must emit, whichever encoder or node runs it: <see cref="Canonical"/> without the encoder
    ///     name and its B-frames (per producer, recorded per segment through its init), and without the encoder's fixed options
    ///     or the ffmpeg build (the open key names neither). Codec family, size, rate control, level (which pins the
    ///     <c>CODECS</c> string), GOP, decimation, tone mapper, colour tags, deinterlacer, burn-in and the graph version stay.
    /// </summary>
    public string DeclaredCanonical => string.Create(CultureInfo.InvariantCulture,
        $"{VideoCodec}|{Width}x{Height}|{Bitrate}|vbv{MaxRate}/{BufferSize}|L{Level}|g{GopFrames}|dec{FrameDecimation}{DecimationToken}|{ToneMapToken}|{ColorPrimaries}/{ColorTransfer}/{ColorSpace}|gv{GraphVersion}")
        + (Deinterlace ? "|di=bwdif" : "")
        + (BurnIn is { } burnIn ? "|" + burnIn.Canonical : "")
        + HdrToken;

    /// <summary> <c>|hdr=pq</c> or <c>|hdr=hlg</c> for an HDR rung; empty for SDR. </summary>
    private string HdrToken => Range switch
    {
        Playlists.VideoRange.Pq  => "|hdr=pq",
        Playlists.VideoRange.Hlg => "|hdr=hlg",
        _                        => "",
    };

    /// <summary>
    ///     Version of the rung graphs (<c>FfmpegPlaybackArgs</c>): bump whenever a filter, its options or an encoder option
    ///     changes what a rung's segments contain, so cached segments of the old graph are never served or mixed with new ones.
    ///     2: <c>out_range=tv</c>, VBV 1 × target, time-based decimation, BT.2020 SDR tags kept.
    /// </summary>
    public const int GraphVersion = 2;

    private string DecimationToken => FrameDecimation > 1 && DecimationSpacing > 0
        ? "@" + ((long)Math.Round(DecimationSpacing * 1_000_000)).ToString(CultureInfo.InvariantCulture) + "us"
        : "";

    private string ToneMapToken => ToneMapper switch
    {
        ToneMapper.None => "tm0",
        var mapper      => "tm=" + ToneMappers.Name(mapper),
    };

    /// <summary>
    ///     The HEVC level VideoToolbox gives a Main stream (measured: 640×360 at 1 Mb/s → 2.1, 854×480 at 8 Mb/s and
    ///     1280×720 → 3.1, 1920×1080 and 1440×1080 at 8 Mb/s → 4, 1920×1080 at 30 Mb/s → 5.1, 2560×1440 and 3840×2160 → 5; the
    ///     frame rate does not change it): the smallest level whose luma picture size and Main-tier bitrate hold the stream
    ///     (ITU-T H.265 Table A.8).
    /// </summary>
    /// <param name="width"> Width. </param>
    /// <param name="height"> Height. </param>
    /// <param name="bitrate"> Target bitrate (bits/s). </param>
    public static string HevcLevelFor(int width, int height, long bitrate)
    {
        var luma = (long)width * height;
        foreach (var (name, maxLuma, maxKbps) in HevcLevels)
            if (luma <= maxLuma && bitrate <= maxKbps * 1000L) return name;
        return "6.2";
    }

    private static readonly (string Name, long MaxLuma, long MaxKbps)[] HevcLevels =
    [
        ("1.0", 36_864, 128),
        ("2.0", 122_880, 1_500),
        ("2.1", 245_760, 3_000),
        ("3.0", 552_960, 6_000),
        ("3.1", 983_040, 10_000),
        ("4.0", 2_228_224, 12_000),
        ("4.1", 2_228_224, 20_000),
        ("5.0", 8_912_896, 25_000),
        ("5.1", 8_912_896, 40_000),
        ("5.2", 8_912_896, 60_000),
    ];
}

/// <summary> How an audio rendition is produced. </summary>
public enum AudioRenditionMode
{
    /// <summary> The source track copied: AAC-LC, or AC-3 / E-AC-3 for a device whose exact codec lists name them. </summary>
    Copy,

    /// <summary> Decoded and encoded to AAC-LC on the global 1024-sample grid. </summary>
    Aac,
}

/// <summary> One audio rendition: a source audio stream copied or transcoded to AAC. </summary>
public sealed record AudioRenditionSpec
{
    /// <summary> ffprobe stream index of the source audio stream (<c>StoredAudioStream.Index</c>). </summary>
    public required int StreamIndex { get; init; }

    /// <summary> Copy or AAC. </summary>
    public required AudioRenditionMode Mode { get; init; }

    /// <summary> Output channels (AAC: 2, or 6 when the client takes 5.1 and the source has it). </summary>
    public int Channels { get; init; } = 2;

    /// <summary> AAC bitrate in bits per second (160k stereo). </summary>
    public int Bitrate { get; init; } = 160_000;

    /// <summary>
    ///     Samples per frame of the rendition's codec, the grid the splitter snaps its frames to: 1024 for AAC, 1536 for a
    ///     copied AC-3 or E-AC-3 track (one ISO BMFF sample of either is 6 blocks of 256).
    /// </summary>
    public int FrameSamples { get; init; } = PlaybackTimeline.AacFrameSamples;

    /// <summary> Canonical text of everything that changes the bytes of this rendition's segments. </summary>
    public string Canonical => Mode == AudioRenditionMode.Copy
        ? string.Create(CultureInfo.InvariantCulture, $"a{StreamIndex}|copy") + (FrameSamples == PlaybackTimeline.AacFrameSamples ? "" : "|f" + FrameSamples.ToString(CultureInfo.InvariantCulture))
        : string.Create(CultureInfo.InvariantCulture, $"a{StreamIndex}|aac|{Channels}ch|{Bitrate}|48000");
}

/// <summary>
///     Cache keys of renditions. The URL slot <c>{planHash}</c> of <c>video/{variantId}/{planHash}/…</c> and
///     <c>audio/{index}/{planHash}/…</c> carries this key: it covers the plan (<see cref="SegmentPlan.Hash"/>), the
///     source version, the rendition's byte-relevant parameters, the splitter algorithm and the producing ffmpeg build,
///     so it changes whenever the bytes at that URL would.
/// </summary>
public static class RenditionKeys
{
    /// <summary>
    ///     Version of the box splitter's output rules; bump on any change to how segments are re-packed. 2: segment 0's
    ///     anchor uses filler samples instead of stretching the first frame. 3: fillers only before an
    ///     IDR (a CRA-start copy is stretched again), and a run's first segment that does not start on its boundary is
    ///     never written — also retires segments earlier versions published from late-landing MPEG-TS chunks.
    /// </summary>
    public const int SplitterVersion = 3;

    /// <summary> Key of a copy (Original) video rendition. </summary>
    /// <param name="input"> Source version. </param>
    /// <param name="plan"> The plan. </param>
    /// <param name="spec"> Copy options. </param>
    /// <param name="ffmpegSignature"> Identity of the ffmpeg build (e.g. its <c>-version</c> first line). </param>
    public static string Video(SourceVersion input, SegmentPlan plan, VideoCopySpec spec, string ffmpegSignature)
        => Key("video", input, plan, spec?.Canonical ?? throw new ArgumentNullException(nameof(spec)), ffmpegSignature);

    /// <summary> Key of a transcoded video rung (the encoder is part of it: different encoders' bytes never mix). </summary>
    /// <param name="input"> Source version. </param>
    /// <param name="plan"> The plan. </param>
    /// <param name="spec"> The rung. </param>
    /// <param name="ffmpegSignature"> Identity of the ffmpeg build. </param>
    /// <remarks>
    ///     The key also names the encoder's fixed options (<see cref="FfmpegPlaybackArgs.EncoderOptions"/>,
    ///     the option part of its <see cref="EncoderSignature"/>); <paramref name="ffmpegSignature"/> carries the build hash, so a
    ///     different build or option set never reuses another's init.
    /// </remarks>
    public static string Video(SourceVersion input, SegmentPlan plan, VideoTranscodeSpec spec, string ffmpegSignature)
        => Key("video", input, plan, (spec?.Canonical ?? throw new ArgumentNullException(nameof(spec))) + "|enc=" + FfmpegPlaybackArgs.EncoderOptions(spec.Encoder), ffmpegSignature);

    /// <summary>
    ///     Key of an <b>open</b> transcoded rung — one any capable producer on any node
    ///     may write, each segment served with its own producer's init (<c>init/{n}.mp4</c>). It names the declared output only
    ///     (<see cref="VideoTranscodeSpec.DeclaredCanonical"/>), never the encoder, its options or the ffmpeg build, so a cached
    ///     segment is valid for every session asking for this key; the pinned key (<see cref="Video(SourceVersion, SegmentPlan, VideoTranscodeSpec, string)"/>)
    ///     is unchanged. The two families never collide (<c>video-open</c>).
    /// </summary>
    /// <param name="input"> Source version. </param>
    /// <param name="plan"> The plan. </param>
    /// <param name="spec"> The rung as decided (its encoder is not part of the key). </param>
    public static string OpenVideo(SourceVersion input, SegmentPlan plan, VideoTranscodeSpec spec)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(spec);
        var text = new StringBuilder()
            .Append("snacks-rendition|video-open")
            .Append("|splitter=").Append(SplitterVersion.ToString(CultureInfo.InvariantCulture))
            .Append("|src=").Append(input.ToString())
            .Append("|plan=").Append(plan.Hash)
            .Append('|').Append(spec.DeclaredCanonical)
            .Append("|psi");
        return SegmentPlan.UrlHash(text.ToString());
    }

    /// <summary> Key of an audio rendition: per (file version, track, plan), never per session. </summary>
    /// <param name="input"> Source version. </param>
    /// <param name="plan"> The plan. </param>
    /// <param name="spec"> The rendition. </param>
    /// <param name="ffmpegSignature"> Identity of the ffmpeg build. </param>
    public static string Audio(SourceVersion input, SegmentPlan plan, AudioRenditionSpec spec, string ffmpegSignature)
        => Key("audio", input, plan, spec?.Canonical ?? throw new ArgumentNullException(nameof(spec)), ffmpegSignature);

    private static string Key(string kind, SourceVersion input, SegmentPlan plan, string spec, string ffmpegSignature)
    {
        ArgumentNullException.ThrowIfNull(plan);
        var text = new StringBuilder()
            .Append("snacks-rendition|").Append(kind)
            .Append("|splitter=").Append(SplitterVersion.ToString(CultureInfo.InvariantCulture))
            .Append("|src=").Append(input.ToString())
            .Append("|plan=").Append(plan.Hash)
            .Append('|').Append(spec)
            .Append("|ff=").Append(ffmpegSignature ?? "");
        return SegmentPlan.UrlHash(text.ToString());
    }
}
