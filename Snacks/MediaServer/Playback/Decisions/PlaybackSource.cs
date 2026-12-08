using Snacks.MediaServer.Data;
using Snacks.MediaServer.Library.Probing;
using Snacks.MediaServer.Playback.Ffmpeg;

namespace Snacks.MediaServer.Playback.Decisions;

/// <summary> The probed facts of one video file the decider needs (from <c>LibraryFile</c>). </summary>
public sealed record PlaybackSource
{
    /// <summary> <c>LibraryFile.Id</c>. </summary>
    public int FileId { get; init; }

    /// <summary> Container short name (<c>matroska</c>, <c>mp4</c>, <c>mov</c>, <c>webm</c>, <c>avi</c>, <c>mpegts</c> …). </summary>
    public string? Container { get; init; }

    /// <summary> Duration in seconds. </summary>
    public double DurationSeconds { get; init; }

    /// <summary> Overall bitrate in bits per second. </summary>
    public long? Bitrate { get; init; }

    /// <summary> Container start time (informational; the timeline is source PTS). </summary>
    public double? StartTimeSeconds { get; init; }

    /// <summary> Video codec (<c>h264</c>, <c>hevc</c>, <c>av1</c>, <c>vp9</c>, <c>mpeg2video</c> …). </summary>
    public string? VideoCodec { get; init; }

    /// <summary> Video profile (<c>High</c>, <c>High 10</c>, <c>Main 10</c> …). </summary>
    public string? VideoProfile { get; init; }

    /// <summary> Video level as ffprobe reports it (H.264: <c>level_idc</c>, e.g. 40; HEVC: 30 × level, e.g. 150). </summary>
    public int? VideoLevel { get; init; }

    /// <summary> Coded width. </summary>
    public int? Width { get; init; }

    /// <summary> Coded height. </summary>
    public int? Height { get; init; }

    /// <summary> Sample aspect ratio numerator. </summary>
    public int? SarNum { get; init; }

    /// <summary> Sample aspect ratio denominator. </summary>
    public int? SarDen { get; init; }

    /// <summary> Bit depth. </summary>
    public int? BitDepth { get; init; }

    /// <summary> Pixel format (<c>yuv420p</c>, <c>yuv420p10le</c>, <c>yuv422p</c> …). </summary>
    public string? PixelFormat { get; init; }

    /// <summary> Average frame rate. </summary>
    public double? FrameRate { get; init; }

    /// <summary> Colour primaries tag. </summary>
    public string? ColorPrimaries { get; init; }

    /// <summary> Transfer tag (<c>smpte2084</c> = PQ, <c>arib-std-b67</c> = HLG). </summary>
    public string? ColorTransfer { get; init; }

    /// <summary> Matrix tag. </summary>
    public string? ColorSpace { get; init; }

    /// <summary> HDR format. </summary>
    public HdrFormat Hdr { get; init; }

    /// <summary> Dolby Vision profile (5, 7, 8 …) when <see cref="Hdr"/> is Dolby Vision. </summary>
    public int? DolbyVisionProfile { get; init; }

    /// <summary>
    ///     Dolby Vision base-layer signal compatibility id from the configuration record (0 = no compatible base layer, the
    ///     IPT-coded profiles 5 and 10.0; 1 HDR10; 2 SDR; 4 HLG; 6 Blu-ray HDR10); null without a record.
    /// </summary>
    public int? DolbyVisionCompatibility { get; init; }

    /// <summary> Display rotation (90, 180, 270 degrees counter-clockwise; 0 = shown as coded). ffmpeg rotates decoded frames by it. </summary>
    public int Rotation { get; init; }

    /// <summary> ffprobe <c>field_order</c> (<c>progressive</c>, <c>tt</c>, <c>bb</c>, <c>tb</c>, <c>bt</c>), or null. </summary>
    public string? FieldOrder { get; init; }

    /// <summary> Whether the video is interlaced (field order <c>tt</c>, <c>bb</c>, <c>tb</c> or <c>bt</c>): transcoded rungs deinterlace it. </summary>
    public bool Interlaced => FieldOrder is "tt" or "bb" or "tb" or "bt";

    /// <summary> Whether the picture is shown a quarter turn from its coding (rotation 90 or 270: width and height swap). </summary>
    public bool QuarterTurn => Rotation is 90 or 270;

    /// <summary> Width of the decoded frame as shown (after ffmpeg's autorotate: the coded height for a quarter turn). </summary>
    public int? DisplayWidth => QuarterTurn ? Height : Width;

    /// <summary> Height of the decoded frame as shown (after ffmpeg's autorotate: the coded width for a quarter turn). </summary>
    public int? DisplayHeight => QuarterTurn ? Width : Height;

    /// <summary> Audio streams in file order. </summary>
    public IReadOnlyList<StoredAudioStream> Audio { get; init; } = [];

    /// <summary> Subtitle tracks (embedded and sidecars). </summary>
    public IReadOnlyList<StoredSubtitleStream> Subtitles { get; init; } = [];

    /// <summary> Chapters (playback timeline). </summary>
    public IReadOnlyList<StoredChapter> Chapters { get; init; } = [];

    /// <summary> The facts of <paramref name="file"/>. </summary>
    /// <param name="file"> A probed library file. </param>
    public static PlaybackSource From(LibraryFile file)
    {
        ArgumentNullException.ThrowIfNull(file);
        return new PlaybackSource
        {
            FileId             = file.Id,
            Container          = file.Container,
            DurationSeconds    = file.DurationSeconds ?? 0,
            Bitrate            = file.Bitrate,
            StartTimeSeconds   = file.StartTimeSeconds,
            VideoCodec         = file.VideoCodec,
            VideoProfile       = file.VideoProfile,
            VideoLevel         = file.VideoLevel,
            Width              = file.Width,
            Height             = file.Height,
            SarNum             = file.SarNum,
            SarDen             = file.SarDen,
            BitDepth           = file.BitDepth,
            PixelFormat        = file.PixelFormat,
            FrameRate          = file.FrameRate,
            ColorPrimaries     = file.ColorPrimaries,
            ColorTransfer      = file.ColorTransfer,
            ColorSpace         = file.ColorSpace,
            Hdr                = file.HdrFormat,
            DolbyVisionProfile = file.DolbyVisionProfile,
            DolbyVisionCompatibility = file.DolbyVisionCompatibility,
            Rotation           = file.Rotation is 90 or 180 or 270 ? file.Rotation.Value : 0,
            FieldOrder         = file.FieldOrder,
            Audio              = StoredJson.DeserializeList<StoredAudioStream>(file.AudioStreamsJson),
            Subtitles          = StoredJson.DeserializeList<StoredSubtitleStream>(file.SubtitleStreamsJson),
            Chapters           = StoredJson.DeserializeList<StoredChapter>(file.ChaptersJson),
        };
    }

    /// <summary>
    ///     Source time of the end of the file. ffprobe's format duration is measured from the container start for MP4,
    ///     MPEG-TS … (end = <c>start_time + duration</c>), but Matroska/WebM store the Segment's Duration, which already is
    ///     the end timestamp (end = <c>max(start_time, duration)</c>; a Matroska file starting at 2.5 s otherwise reported a
    ///     timeline 2.5 s too long). A plan's duration is this minus <see cref="TimelineOrigin"/>.
    /// </summary>
    public double TimelineEnd
    {
        get
        {
            var start = StartTimeSeconds is { } s && double.IsFinite(s) ? s : 0;
            var matroska = (Container ?? "").ToLowerInvariant() is "matroska" or "webm";
            return matroska && DurationSeconds > start ? DurationSeconds : start + DurationSeconds;
        }
    }

    /// <summary>
    ///     Seconds past the end its keyframe index allows (<see cref="ClampedTo"/>) before a source's end is not
    ///     believed — and at least as much as the indexed part itself. A real ending (credits in one long GOP) is never cut by a
    ///     duration that is merely somewhat long; one past the video by an hour and more is (a subtitle event that never ends:
    ///     49.7 days).
    /// </summary>
    public const double IndexOverrunSeconds = 3600;

    /// <summary>
    ///     This source with its end no later than <paramref name="index"/> allows — its last keyframe plus its longest
    ///     keyframe spacing — when <see cref="TimelineEnd"/> lies more than <see cref="IndexOverrunSeconds"/> (and more than the
    ///     indexed span) past that: a container duration the probe could not correct (no stream reported one) would otherwise
    ///     plan a million segments. The bitrate scales with it (a size over the wrong duration). Else this instance.
    ///     <para>An index with a single keyframe gives no spacing, so it never shortens a source: assuming a last GOP there (10 s,
    ///     say) would cut a real 3700 s film with one keyframe (an intra-refresh or <c>keyint=infinite</c> encode, a long screen
    ///     recording) to 10 s, whose one copied segment would then never play. A duration no index can check is bounded by the
    ///     planner instead (<see cref="Planning.SegmentPlanner.MaxPlanSeconds"/>).</para>
    /// </summary>
    /// <param name="index"> The version's keyframe index (source PTS), or null. </param>
    public PlaybackSource ClampedTo(Keyframes.KeyframeIndex? index)
    {
        if (index == null || !index.IsWellFormed() || index.Keyframes.Length < 2) return this;
        var keyframes = index.Keyframes;
        var spacing = 0.0;
        for (var i = 1; i < keyframes.Length; i++) spacing = Math.Max(spacing, keyframes[i] - keyframes[i - 1]);
        var end = keyframes[^1] + spacing;
        var start = StartTimeSeconds is { } s && double.IsFinite(s) ? s : 0;
        if (!(TimelineEnd - end > Math.Max(IndexOverrunSeconds, end - start)) || end <= start) return this;
        var matroska = (Container ?? "").ToLowerInvariant() is "matroska" or "webm";
        var content = ContentSeconds;
        return this with
        {
            DurationSeconds = matroska ? end : end - start,
            Bitrate         = Bitrate is > 0 && content > 0 ? (long)Math.Ceiling(Bitrate.Value * content / (end - start)) : Bitrate,
        };
    }

    /// <summary>
    ///     Length of the content from its container start to its end (<see cref="TimelineEnd"/> − start time): what two
    ///     versions compare, whatever their start times (a Matroska file's duration otherwise includes its lead).
    /// </summary>
    public double ContentSeconds => TimelineEnd - (StartTimeSeconds is { } s && double.IsFinite(s) ? s : 0);

    /// <summary> Source PTS of playback time 0 of an HLS playback (<see cref="Timeline.PlaybackTimeline.Origin"/>). </summary>
    public double TimelineOrigin => Timeline.PlaybackTimeline.Origin(Container, StartTimeSeconds);

    /// <summary>
    ///     Display aspect ratio as shown (SAR applied, then the rotation: a quarter turn inverts it — a 1920×1080 file rotated
    ///     90° is shown 1080×1920); 16:9 when unknown.
    /// </summary>
    public double DisplayAspect
    {
        get
        {
            if (Width is not > 0 || Height is not > 0) return 16.0 / 9;
            var sar = SarNum is > 0 && SarDen is > 0 ? (double)SarNum.Value / SarDen.Value : 1;
            var coded = Width.Value * sar / Height.Value;
            return QuarterTurn ? 1 / coded : coded;
        }
    }
}

/// <summary> What the server can produce (capability-detected once). </summary>
public sealed record PlaybackCapabilities
{
    /// <summary> The H.264 encoder for the rung (<c>h264_videotoolbox</c> on macOS, else <c>libx264</c>); null = none. </summary>
    public string? H264Encoder { get; init; }

    /// <summary>
    ///     A hardware HEVC encoder (<c>hevc_videotoolbox</c> on macOS; null = none). Rungs of the 1080 class use it when the
    ///     client's MSE plays HEVC; software HEVC is never used for playback.
    /// </summary>
    public string? HevcEncoder { get; init; }

    /// <summary>
    ///     The HEVC encoder that also passed the 10-bit HDR self-test (Main10 with BT.2020 PQ tags, forced IDRs
    ///     on every boundary): an HDR Direct Stream session may then list HEVC Main10 rungs beside its Original. Null = none.
    /// </summary>
    public string? HdrEncoder { get; init; }

    /// <summary>
    ///     Whether ffmpeg has <c>zscale</c> (libzimg) for the software HDR→SDR tone map — the filter list alone. Used only while
    ///     <see cref="ToneMappers"/> is unknown (null): a validated list replaces it.
    /// </summary>
    public bool ZscaleToneMap { get; init; }

    /// <summary>
    ///     The tone mappers a real run on this host validated, best first; null = not validated (then
    ///     <see cref="ZscaleToneMap"/> decides); empty = none works here.
    /// </summary>
    public IReadOnlyList<ToneMapperSupport>? ToneMappers { get; init; }

    /// <summary> Whether a Dolby-Vision-aware tone mapper exists (needed for profile 5): <c>libplacebo</c> with Dolby Vision support, validated. </summary>
    public bool DolbyVisionToneMapper { get; init; }

    /// <summary> Whether ffmpeg has the <c>overlay</c> filter: image (PGS) subtitles can be burned in. </summary>
    public bool Overlay { get; init; }

    /// <summary> The mappers usable for decisions: the validated list, else zscale when the filter list has it. </summary>
    public IReadOnlyList<ToneMapperSupport> UsableToneMappers
        => ToneMappers ?? (ZscaleToneMap ? [new ToneMapperSupport(ToneMapper.Zscale, SoftwareFrames: true, HardwareEncoders: [], Hlg: true)] : []);
}

/// <summary> A tone mapper a validation run proved on this host. </summary>
/// <param name="Mapper"> The mapper. </param>
/// <param name="SoftwareFrames">
///     Its graph ending in software <c>yuv420p</c> frames ran and tone-mapped a PQ test pattern into the expected band (any
///     encoder takes those; the burn-in overlay needs them).
/// </param>
/// <param name="HardwareEncoders"> Encoders that took its GPU frames directly in a validated run (VideoToolbox frames into VideoToolbox encoders). </param>
/// <param name="Hlg">
///     It also mapped the HLG pattern into the bands (VideoToolbox's <c>scale_vt</c> does not: 75 % HLG lands at
///     luma ≈ 150, darker than HLG shown unmapped). An HLG source takes only a mapper validated for HLG; false when unknown.
/// </param>
/// <param name="DolbyVisionOnly">
///     Used only for Dolby Vision profile 5, and only when no other mapper that applies Dolby Vision serves it: libplacebo,
///     which ordinary HDR does not take (it keeps the mappers it was measured with).
/// </param>
/// <param name="DolbyVision">
///     Its filter applies Dolby Vision RPUs (libplacebo's <c>apply_dolbyvision</c>, Jellyfin's tonemapx <c>apply_dovi</c>),
///     so profile 5, whose base layer is IPT, comes out in its real colours.
/// </param>
public sealed record ToneMapperSupport(ToneMapper Mapper, bool SoftwareFrames, IReadOnlyList<string> HardwareEncoders, bool Hlg = false, bool DolbyVisionOnly = false,
                                       bool DolbyVision = false)
{
    /// <summary>
    ///     Whether a rung of <paramref name="encoder"/> (with an overlay when <paramref name="burnIn"/>) can use this mapper —
    ///     never a pairing whose mapper and encoder would both need the filter device (<see cref="ToneMappers.PairsWith"/>).
    /// </summary>
    /// <param name="encoder"> The rung's encoder. </param>
    /// <param name="burnIn"> Whether the rung burns in subtitles. </param>
    public bool Serves(string encoder, bool burnIn)
        => ToneMappers.PairsWith(Mapper, encoder)
           && (ToneMappers.KeepsHardwareFrames(Mapper, encoder, burnIn) ? HardwareEncoders.Contains(encoder) : SoftwareFrames);
}

/// <summary> Why a session's video may not be copied into HLS (<see cref="PlaybackOptions.CopyRefusal"/>). </summary>
public enum CopyRefusal
{
    /// <summary> The video may be copied. </summary>
    None,

    /// <summary> The file has no keyframe index yet (no container index: its packet scan is queued or running). </summary>
    IndexPending,

    /// <summary>
    ///     The file's packet scan stopped before its end or failed lately (its packets end well before the file does, a
    ///     read error, the scan budget): no index for <c>KeyframeIndexOptions.ScanRetryAfter</c>.
    /// </summary>
    IndexUnreadable,

    /// <summary> Two keyframes inside the file are more than <c>MaxCopySegmentSeconds</c> apart (screen recordings, broken encodes). </summary>
    KeyframesTooFarApart,

    /// <summary>
    ///     The file runs more than <c>MaxCopySegmentSeconds</c> past its last keyframe (a last GOP that long, or audio that runs on
    ///     after the video ends: the last copy segment spans both, since every rendition shares one plan).
    /// </summary>
    EndsFarPastLastKeyframe,

    /// <summary> A copy segment would hold more than <c>MaxCopySegmentBytes</c>. </summary>
    SegmentTooLarge,
}

/// <summary> The session's request options that influence the decision. </summary>
public sealed record PlaybackOptions
{
    /// <summary> ffprobe stream index of the chosen audio stream; null = the file's default. </summary>
    public int? AudioStreamIndex { get; init; }

    /// <summary> <c>auto</c>, <c>original</c>, <c>2160</c>, <c>1080</c>, <c>720</c> or <c>480</c>. </summary>
    public string Quality { get; init; } = "auto";

    /// <summary> Bitrate cap in bits per second (whole stream), if any. </summary>
    public long? MaxBitrate { get; init; }

    /// <summary> False after a Direct Play decode failure (the client retries without it). </summary>
    public bool AllowDirectPlay { get; init; } = true;

    /// <summary>
    ///     The image subtitle to burn in: forces a transcode of every rung with the track overlaid. Resolved by the session layer
    ///     from the selected track (<see cref="PlaybackDecider.BurnInFor"/>).
    /// </summary>
    public BurnInSubtitle? BurnIn { get; init; }

    /// <summary>
    ///     False when the video may not be copied into HLS (<see cref="CopyRefusal"/> says why): the file has no keyframe index
    ///     yet (no Cues, MPEG-TS, a fragmented MP4 …), so its plan is fixed-length and only a transcode can follow it, or its
    ///     copy segments would be too long or too large.
    /// </summary>
    public bool AllowCopy => CopyRefusal == CopyRefusal.None;

    /// <summary>
    ///     Why the video may not be copied, resolved by the session layer from the keyframe index and the copy plan; the decider
    ///     words the transcode reason after it (in the log, the player's <c>transcode.reason</c> and the admin page), so each
    ///     refusal names its own cause.
    /// </summary>
    public CopyRefusal CopyRefusal { get; init; }

    /// <summary> The measure behind <see cref="CopyRefusal"/>: seconds (span refusals) or bytes (<see cref="CopyRefusal.SegmentTooLarge"/>). </summary>
    public double? CopyRefusalAmount { get; init; }

    /// <summary>
    ///     The copied Original's measured peak over the plan's counted window, resolved by the session layer
    ///     from the keyframe index and the copy plan: the rungs of a Direct Stream ladder are planned under it, so each declares
    ///     less <c>BANDWIDTH</c> than the Original. Null before the plan exists (and for every other decision).
    /// </summary>
    public CopyPeakBound? CopyPeak { get; init; }

    /// <summary> The requested height of a numeric <see cref="Quality"/>; null for auto/original. </summary>
    public int? QualityHeight => int.TryParse(Quality, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var h) ? h : null;

    /// <summary> Valid <see cref="Quality"/> values. </summary>
    public static IReadOnlyList<string> Qualities { get; } = ["auto", "original", "2160", "1080", "720", "480"];
}

/// <summary>
///     The bound a Direct Stream ladder's rungs are planned under: the copied Original's declared video peak
///     and the window rung peaks count over (<c>PlaybackSessionService.PeakWindow</c>), so a rung's
///     <see cref="VideoTranscodeSpec.PeakBitrate"/> over <paramref name="WindowSeconds"/> is compared with the same
///     number the master declares for the Original.
/// </summary>
/// <param name="PeakBitsPerSecond"> The Original's peak per-segment video bit rate (<c>PlaybackSessionService.CopyBandwidth</c>). </param>
/// <param name="WindowSeconds"> The shortest window a rung's <c>BANDWIDTH</c> counts over. </param>
/// <param name="AverageBitsPerSecond">
///     The copied video's average bit rate over the plan: a rung of the Original's class is listed only below it (not
///     below the file's bitrate, which counts every audio track); null = unknown (the file's bitrate).
/// </param>
public sealed record CopyPeakBound(long PeakBitsPerSecond, double WindowSeconds, long? AverageBitsPerSecond = null);
