using System.Globalization;
using Snacks.MediaServer.Playback.Ffmpeg;
using Snacks.MediaServer.Playback.Playlists;

namespace Snacks.MediaServer.Playback.Decisions;

/// <summary>
///     Resolves the transcoded ladder: a top rung at min(source, 1080, client maximum, requested
///     quality) — never upscaled — and every standard rung below it (720p, 480p). Each rung keeps square pixels (anamorphic
///     SAR compensated), the source frame rate (only &gt; 60 fps is decimated) and an explicit level, so the <c>CODECS</c>
///     string is known before the first chunk exists. Pure.
/// </summary>
/// <remarks>
///     <para><b>Bitrates.</b> 1080p 8 Mb/s, 720p 4 Mb/s, 480p 1.5 Mb/s at 16:9; a rung of another shape or height takes the
///     bitrate of the smallest standard rung at or above its height class, scaled by its pixel count against that rung's
///     16:9 size (a 2.39:1 1920×804 rung: 8 Mb/s × 1920·804 / 1920·1080 = 5.956 Mb/s; 640×360: 1.5 Mb/s × 640·360 / 854·480).
///     A <c>maxBitrate</c> cap lowers every rung to the cap minus the selected audio; a rung that is then not cheaper than
///     the one above it is dropped.</para>
///     <para><b>Codec.</b> H.264 High, or HEVC Main when the client's MSE plays HEVC and a hardware HEVC encoder exists —
///     for the 1080 class only (where HEVC saves the most; lower rungs stay on the faster, universally decodable H.264).</para>
/// </remarks>
public static class TranscodeRungPlanner
{
    /// <summary> Bitrate of a 1920×1080 rung. </summary>
    public const long ReferenceBitrate = 8_000_000;

    /// <summary> Floor of a rung's video bitrate. </summary>
    public const long MinimumBitrate = 300_000;

    /// <summary> Highest rung height. </summary>
    public const int MaxRungHeight = 1080;

    /// <summary> Highest rung width. </summary>
    public const int MaxRungWidth = 1920;

    /// <summary> Highest frame rate kept as is. </summary>
    public const double MaxFrameRate = 60.5;

    /// <summary> A standard rung below the top one is left out when it is within this many lines of it (a 500p top has no 480p). </summary>
    public const int MinimumRungStep = 40;

    /// <summary>
    ///     Under a <c>maxBitrate</c> cap, a top rung capped below this share of its class bitrate gives way to the next class
    ///     (a 1080p rung at 0.8 Mb/s looks worse than a 480p one at the same rate). 3.84 Mb/s still keeps 1080p (48 %).
    /// </summary>
    public const double StarvedShare = 0.45;

    /// <summary> The standard ladder: height class, bitrate at 16:9, the 16:9 size it is quoted for. </summary>
    public static IReadOnlyList<(int Height, long Bitrate, int Width)> StandardRungs { get; } =
    [
        (1080, 8_000_000, 1920),
        (720,  4_000_000, 1280),
        (480,  1_500_000, 854),
    ];

    /// <summary>
    ///     The ladder, best first; empty when the source has no usable size or no rung fits the client's level. The first
    ///     rung is the one <see cref="Plan"/> plans alone.
    /// </summary>
    /// <remarks>
    ///     Each rung fills a box: the source's display size fitted into it, never upscaled. The top rung's box is 1920×1080
    ///     limited by the client's maximum and a requested quality (stepping down while the client's H.264 level refuses it
    ///     or a cap starves it); the lower rungs' boxes are the standard 1280×720 and 854×480. A rung's <i>class</i> is the
    ///     smallest standard box that holds it: it sets the bitrate (scaled by pixel count) and the codec (HEVC for the
    ///     1080 class only).
    /// </remarks>
    /// <param name="source"> The file. </param>
    /// <param name="profile"> The device. </param>
    /// <param name="options"> Request (quality, maxBitrate). </param>
    /// <param name="capabilities"> Encoders available (H.264; optional hardware HEVC). </param>
    /// <param name="toneMapper"> How an HDR source is mapped to SDR (<see cref="ToneMapper.None"/> for SDR); every rung carries it. </param>
    /// <param name="audioBitsPerSecond"> Bitrate of the selected audio rendition (subtracted from a cap). </param>
    /// <remarks> Every rung also carries <see cref="PlaybackOptions.BurnIn"/>: a burned-in subtitle is in each rung's key. </remarks>
    public static IReadOnlyList<VideoTranscodeSpec> Ladder(PlaybackSource source, DeviceProfile profile, PlaybackOptions options, PlaybackCapabilities capabilities,
                                                           ToneMapper toneMapper, long audioBitsPerSecond)
        => Boxed(source, profile, options, capabilities, toneMapper, audioBitsPerSecond).Select(r => r.Rung).ToList();

    /// <summary>
    ///     <see cref="Ladder"/> with the box each rung fills; with <paramref name="firstBox"/> the ladder is planned from that
    ///     box down (it limits the top box and every standard one), as from a rung another plan of this source chose (a
    ///     Direct Stream ladder's rungs under the copy's peak are planned from the top rung the ladder has without
    ///     that bound, so a rung the decider leaves out never shapes the ones it keeps).
    /// </summary>
    /// <param name="source"> The file. </param>
    /// <param name="profile"> The device. </param>
    /// <param name="options"> Request (quality, maxBitrate). </param>
    /// <param name="capabilities"> Encoders available (H.264; optional hardware HEVC). </param>
    /// <param name="toneMapper"> How an HDR source is mapped to SDR (<see cref="ToneMapper.None"/> for SDR); every rung carries it. </param>
    /// <param name="audioBitsPerSecond"> Bitrate of the selected audio rendition (subtracted from a cap). </param>
    /// <param name="firstBox"> The largest box to plan from, if any. </param>
    /// <param name="hdr">
    ///     An HDR ladder (the source's PQ or HLG kept): every rung HEVC Main10 on
    ///     <see cref="PlaybackCapabilities.HdrEncoder"/>, BT.2020 with the source's transfer; empty without that encoder, with a tone
    ///     mapper, or when the client's MSE does not play HEVC. <see cref="VideoRange.Sdr"/> = the SDR ladder.
    /// </param>
    public static IReadOnlyList<(VideoTranscodeSpec Rung, (int Width, int Height) Box)> Boxed(PlaybackSource source, DeviceProfile profile, PlaybackOptions options,
                                                                                             PlaybackCapabilities capabilities, ToneMapper toneMapper, long audioBitsPerSecond,
                                                                                             (int Width, int Height)? firstBox = null, VideoRange hdr = VideoRange.Sdr)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(capabilities);
        if (capabilities.H264Encoder == null || source.DisplayWidth is not > 0 || source.DisplayHeight is not > 0) return [];
        if (hdr != VideoRange.Sdr && (toneMapper != ToneMapper.None || !MakesHdrRungs(capabilities, profile))) return [];

        var maxWidth  = Math.Min(MaxRungWidth, profile.MaxWidth);
        var maxHeight = Math.Min(MaxRungHeight, profile.MaxHeight);
        if (options.QualityHeight is { } quality)
        {
            maxHeight = Math.Min(maxHeight, quality);
            maxWidth  = Math.Min(maxWidth, Even(quality * 16.0 / 9));
        }
        if (firstBox is { } first)
        {
            maxWidth  = Math.Min(maxWidth, first.Width);
            maxHeight = Math.Min(maxHeight, first.Height);
        }
        var hevc = capabilities.HevcEncoder != null && profile.MseVideoCodecs.ContainsKey("hevc");

        // The top rung: the largest permitted box, stepping down while the client's H.264 level refuses the rung or a bitrate
        // cap would starve it below StarvedShare of its class bitrate (a lower rung at its own bitrate looks better).
        var boxes = new List<(int Width, int Height)> { (maxWidth, maxHeight) };
        foreach (var (w, h) in new[] { (1280, 720), (960, 540), (854, 480), (640, 360) })
            if (w <= maxWidth && h <= maxHeight && !boxes.Contains((w, h))) boxes.Add((w, h));
        var ladder = new List<(VideoTranscodeSpec Rung, (int Width, int Height) Box)>();
        for (var i = 0; i < boxes.Count && ladder.Count == 0; i++)
        {
            var rung = Rung(source, profile, options, capabilities, boxes[i], hevc, toneMapper, audioBitsPerSecond, out var classBitrate, hdr);
            if (rung == null) continue;
            if (options.MaxBitrate != null && rung.Bitrate < StarvedShare * classBitrate && i + 1 < boxes.Count) continue;
            ladder.Add((rung, boxes[i]));
        }
        if (ladder.Count == 0) return [];

        // Every standard rung clearly below it (a 500p top has no 480p), cheaper and smaller than the rung above.
        foreach (var (height, _, width) in StandardRungs)
        {
            if (width > maxWidth || height > maxHeight) continue;
            var rung = Rung(source, profile, options, capabilities, (width, height), hevc, toneMapper, audioBitsPerSecond, out _, hdr);
            if (rung == null || rung.Height > ladder[0].Rung.Height - MinimumRungStep) continue;
            if (rung.Bitrate >= ladder[^1].Rung.Bitrate || rung.Height >= ladder[^1].Rung.Height) continue;
            ladder.Add((rung, (width, height)));
        }
        return ladder;
    }

    /// <summary>
    ///     Whether HDR rungs can be made for <paramref name="profile"/>: an HEVC encoder that passed the HDR
    ///     self-test (<see cref="PlaybackCapabilities.HdrEncoder"/>, with the HEVC encoder it is) and a client whose MSE plays
    ///     10-bit HEVC (an 8-bit HEVC decoder cannot play Main10).
    /// </summary>
    /// <param name="capabilities"> Server capabilities. </param>
    /// <param name="profile"> The device. </param>
    public static bool MakesHdrRungs(PlaybackCapabilities capabilities, DeviceProfile profile)
    {
        ArgumentNullException.ThrowIfNull(capabilities);
        ArgumentNullException.ThrowIfNull(profile);
        return capabilities.HdrEncoder != null && capabilities.HevcEncoder != null
               && profile.MseVideoCodecs.TryGetValue("hevc", out var hevc) && hevc.MaxBitDepth >= 10;
    }

    /// <summary> The top rung of the <see cref="Ladder"/>; <see langword="null"/> when there is none. </summary>
    /// <param name="source"> The file. </param>
    /// <param name="profile"> The device. </param>
    /// <param name="options"> Request (quality, maxBitrate). </param>
    /// <param name="encoder"> The H.264 encoder (<see cref="PlaybackEncoders.Libx264"/> or <see cref="PlaybackEncoders.VideoToolboxH264"/>). </param>
    /// <param name="toneMapper"> How an HDR source is mapped to SDR (<see cref="ToneMapper.None"/> for SDR). </param>
    /// <param name="audioBitsPerSecond"> Bitrate of the selected audio rendition (subtracted from a cap). </param>
    public static VideoTranscodeSpec? Plan(PlaybackSource source, DeviceProfile profile, PlaybackOptions options, string encoder, ToneMapper toneMapper, long audioBitsPerSecond)
        => Ladder(source, profile, options, new PlaybackCapabilities { H264Encoder = encoder }, toneMapper, audioBitsPerSecond).FirstOrDefault();

    /// <summary>
    ///     The rung that fills <paramref name="box"/>: the source's display size fitted into it, never upscaled (a 2.39:1
    ///     source gets 1920×804, 1280×536 and 854×358; a 4:3 one 1440×1080, 960×720 and 640×480), or null when no level of
    ///     the client takes it. <paramref name="classBitrate"/> = its bitrate before any cap.
    /// </summary>
    private static VideoTranscodeSpec? Rung(PlaybackSource source, DeviceProfile profile, PlaybackOptions options, PlaybackCapabilities capabilities,
                                            (int Width, int Height) box, bool hevc, ToneMapper toneMapper, long audioBitsPerSecond, out long classBitrate,
                                            VideoRange hdr = VideoRange.Sdr)
    {
        var fps        = source.FrameRate is > 1 and < 1000 ? source.FrameRate.Value : 24000.0 / 1001;
        var decimation = fps > MaxFrameRate ? (int)Math.Ceiling(fps / 60.0 - 1e-9) : 1;
        var outFps     = fps / decimation;

        // The size as shown: a rotated source is planned on its autorotated frame (a 1920×1080 file
        // with a 90° matrix gets 608×1080, not its portrait picture squashed into 1920×1080).
        var (width, height) = Size(source.DisplayHeight!.Value, source.DisplayAspect, box.Height, box.Width);
        var rungClass = ClassOf(width, height);
        var bitrate = TargetFor(width, height, options.MaxBitrate, audioBitsPerSecond, out classBitrate);
        var (primaries, transfer, matrix) = toneMapper != ToneMapper.None ? ("bt709", "bt709", "bt709") : SdrTags(source);

        string encoder, level;
        if (hdr != VideoRange.Sdr)
        {
            // An HDR rung is HEVC Main10 at every size, BT.2020 with the source's transfer (HDR10+ and Dolby
            // Vision keep their static HDR10 layer: the dynamic metadata does not survive a re-encode).
            encoder   = capabilities.HdrEncoder!;
            level     = VideoTranscodeSpec.HevcLevelFor(width, height, bitrate);
            primaries = "bt2020";
            transfer  = hdr == VideoRange.Hlg ? "arib-std-b67" : "smpte2084";
            matrix    = "bt2020nc";
        }
        else if (hevc && rungClass >= MaxRungHeight)
        {
            encoder = capabilities.HevcEncoder!;
            level   = VideoTranscodeSpec.HevcLevelFor(width, height, bitrate);
        }
        else
        {
            encoder = capabilities.H264Encoder!;
            if (LevelFor(width, height, outFps, bitrate * 11 / 10) is not { } h264Level) return null;
            if (profile.MseVideoCodecs.TryGetValue("h264", out var h264) && h264.MaxLevel is { } max && LevelIdc(h264Level) > max) return null;
            level = h264Level;
        }
        return new VideoTranscodeSpec
        {
            Encoder         = encoder,
            Width           = width,
            Height          = height,
            Bitrate         = bitrate,
            Level           = level,
            FrameDecimation = decimation,
            DecimationSpacing = decimation > 1 ? (decimation - 0.5) / fps : 0,
            Deinterlace     = source.Interlaced,
            ToneMapper      = toneMapper,
            BurnIn          = options.BurnIn,
            ColorPrimaries  = primaries,
            ColorTransfer   = transfer,
            ColorSpace      = matrix,
            Range           = hdr,
            // Decoded and scaled on VideoToolbox when it can decode the source (as its tone mapper requires).
            VideoToolboxFrames = hdr != VideoRange.Sdr && encoder == PlaybackEncoders.VideoToolboxHevc && PlaybackDecider.Normalize(source.VideoCodec) == "hevc"
                                 && PlaybackDecider.IsChroma420(source.PixelFormat) && source.Rotation == 0 && !source.Interlaced && options.BurnIn == null,
        };
    }

    /// <summary>
    ///     The target bitrate of a <paramref name="width"/>×<paramref name="height"/> rung under a whole-stream
    ///     <paramref name="maxBitrate"/>: its class bitrate (<see cref="BitrateFor"/>), lowered to the cap minus the audio, at
    ///     least <see cref="MinimumBitrate"/>.
    /// </summary>
    /// <param name="width"> Width. </param>
    /// <param name="height"> Height. </param>
    /// <param name="maxBitrate"> Whole-stream cap, if any. </param>
    /// <param name="audioBitsPerSecond"> Bitrate of the selected audio rendition (subtracted from the cap). </param>
    /// <param name="classBitrate"> The bitrate before any cap. </param>
    public static long TargetFor(int width, int height, long? maxBitrate, long audioBitsPerSecond, out long classBitrate)
    {
        classBitrate = BitrateFor(width, height, ClassOf(width, height));
        return maxBitrate is { } cap ? Math.Min(classBitrate, Math.Max(MinimumBitrate, cap - audioBitsPerSecond)) : classBitrate;
    }

    /// <summary>
    ///     The class of a <paramref name="width"/>×<paramref name="height"/> rung: the height of the smallest standard box holding
    ///     it (<see cref="QualityClass.Of"/>, at most the 1080 class: a rung never exceeds 1920×1080).
    /// </summary>
    /// <param name="width"> Width. </param>
    /// <param name="height"> Height. </param>
    public static int ClassOf(int width, int height) => Math.Min(MaxRungHeight, QualityClass.Of(width, height));

    /// <summary> Output size: height ≤ cap, width from the display aspect, both even, width ≤ its cap. </summary>
    /// <param name="sourceHeight"> Source height as shown (the coded width of a quarter-turned source). </param>
    /// <param name="aspect"> Display aspect ratio (SAR and rotation applied). </param>
    /// <param name="heightCap"> Height cap. </param>
    /// <param name="widthCap"> Width cap. </param>
    public static (int Width, int Height) Size(int sourceHeight, double aspect, int heightCap, int widthCap)
    {
        var height = Math.Min(sourceHeight, heightCap);
        var width = Even(height * aspect);
        if (width > widthCap)
        {
            width  = Even(widthCap);
            height = Even(width / aspect);
        }
        return (Math.Max(2, width), Math.Max(2, Even(height)));
    }

    /// <summary>
    ///     Bitrate of a <paramref name="width"/>×<paramref name="height"/> rung of class <paramref name="heightClass"/>: the
    ///     class's bitrate (1080: 8 Mb/s, 720: 4 Mb/s, 480: 1.5 Mb/s) scaled by pixel count against its 16:9 box, rounded to
    ///     whole kb/s, at least <see cref="MinimumBitrate"/>.
    /// </summary>
    /// <param name="width"> Width. </param>
    /// <param name="height"> Height. </param>
    /// <param name="heightClass"> The rung's class (<see cref="ClassOf"/>); default = the smallest standard height ≥ <paramref name="height"/>. </param>
    public static long BitrateFor(int width, int height, int? heightClass = null)
    {
        var target = heightClass ?? height;
        var reference = StandardRungs[0];
        foreach (var rung in StandardRungs) if (rung.Height >= target) reference = rung;   // descending: the last one ≥ target is the smallest
        var pixels = (double)reference.Width * reference.Height;
        return Math.Max(MinimumBitrate, (long)Math.Round(reference.Bitrate * (double)width * height / pixels / 1000) * 1000);
    }

    /// <summary>
    ///     The smallest H.264 level (from 3.1) whose frame size, macroblock rate and High-profile bitrate limits
    ///     (ITU-T H.264 Table A-1) hold the rung; null when none does.
    /// </summary>
    /// <param name="width"> Width. </param>
    /// <param name="height"> Height. </param>
    /// <param name="fps"> Output frame rate. </param>
    /// <param name="maxRate"> VBV maximum rate in bits per second. </param>
    public static string? LevelFor(int width, int height, double fps, long maxRate)
    {
        var frameMbs = (long)Math.Ceiling(width / 16.0) * (long)Math.Ceiling(height / 16.0);
        var mbps = frameMbs * fps;
        foreach (var (name, maxMbps, maxFs, maxBrKbps) in Levels)
        {
            if (frameMbs <= maxFs && mbps <= maxMbps && maxRate <= maxBrKbps * 1250L) return name;   // High: 1.25 × MaxBR
        }
        return null;
    }

    private static readonly (string Name, long MaxMbps, long MaxFs, long MaxBrKbps)[] Levels =
    [
        ("3.1", 108_000, 3_600, 14_000),
        ("3.2", 216_000, 5_120, 20_000),
        ("4.0", 245_760, 8_192, 20_000),
        ("4.1", 245_760, 8_192, 50_000),
        ("4.2", 522_240, 8_704, 50_000),
        ("5.0", 589_824, 22_080, 135_000),
        ("5.1", 983_040, 36_864, 240_000),
        ("5.2", 2_073_600, 36_864, 240_000),
    ];

    private static int LevelIdc(string level) => (int)Math.Round(double.Parse(level, CultureInfo.InvariantCulture) * 10);

    /// <summary>
    ///     Colour tags of an SDR rung: scaling keeps the source's matrix and primaries, so the source's known SDR tags — the
    ///     BT.709/601 family, and BT.2020 primaries with the BT.2020 non-constant-luminance matrix and an SDR transfer (a 10-bit
    ///     SDR camera or UHD-SDR file — tagging it BT.709 over BT.2020 samples would shift hues);
    ///     untagged sources are assumed BT.709 when HD and SMPTE 170M when SD (the usual decoder assumption). Every value is
    ///     from this allow-list (the tags reach a filter graph).
    /// </summary>
    internal static (string, string, string) SdrTags(PlaybackSource source)
    {
        static bool Known(string? v) => v is "bt709" or "smpte170m" or "bt470bg" or "bt470m";
        static bool SdrTransfer(string? v) => v is "bt709" or "smpte170m" or "bt470bg" or "bt470m" or "gamma22" or "gamma28";
        if (Known(source.ColorPrimaries) && Known(source.ColorSpace) && SdrTransfer(source.ColorTransfer))
            return (source.ColorPrimaries!, source.ColorTransfer!, source.ColorSpace!);
        if (source.ColorPrimaries == "bt2020" && source.ColorSpace == "bt2020nc" && (SdrTransfer(source.ColorTransfer) || source.ColorTransfer is "bt2020-10" or "bt2020-12"))
            return ("bt2020", source.ColorTransfer!, "bt2020nc");
        return source.DisplayHeight >= 720 || source.DisplayWidth >= 1280 || source.Height >= 720 || source.Width >= 1280
            ? ("bt709", "bt709", "bt709") : ("smpte170m", "smpte170m", "smpte170m");
    }

    private static int Even(double value) => (int)Math.Round(value / 2, MidpointRounding.AwayFromZero) * 2;
}
