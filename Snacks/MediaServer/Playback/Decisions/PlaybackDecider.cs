using System.Globalization;
using Snacks.MediaServer.Data;
using Snacks.MediaServer.Library.Probing;
using Snacks.MediaServer.Playback.Ffmpeg;
using Snacks.MediaServer.Playback.Planning;
using Snacks.MediaServer.Playback.Playlists;

using Snacks.MediaServer.Playback.Timeline;

namespace Snacks.MediaServer.Playback.Decisions;

/// <summary> How a session plays (contract <c>method</c>). </summary>
public enum PlaybackMethod
{
    /// <summary> The original file over HTTP Range (<c>…/file</c>). </summary>
    DirectPlay,

    /// <summary> Video copied into fMP4 HLS, audio copied or AAC (Original variant, plus a lower rung where useful). </summary>
    DirectStream,

    /// <summary> Video transcoded: the ladder of H.264 (and, for the 1080 class, hardware HEVC) rungs. </summary>
    Transcode,
}

/// <summary> Reasons a version is not playable on this device (<c>Version.unplayableReason</c>). </summary>
public static class UnplayableReasons
{
    /// <summary> Dolby Vision profile 5 without a DV-aware tone mapper. </summary>
    public const string DolbyVisionProfile5 = "dolby_vision_p5_unsupported";

    /// <summary> HDR source, SDR client, and no tone mapper validated on this server (none of the detected mappers ran). </summary>
    public const string HdrToneMapUnavailable = "hdr_tonemap_unavailable";

    /// <summary>
    ///     The selected image subtitle cannot be burned in: a format other than PGS, VobSub and DVB, a track that turned out
    ///     empty or malformed, or no <c>overlay</c> filter. A property of the request, not of the version (answered when such a
    ///     track is selected).
    /// </summary>
    public const string SubtitleBurnInUnavailable = "subtitle_burnin_unavailable";

    /// <summary> A transcode is needed but no H.264 encoder is available. </summary>
    public const string TranscodeUnavailable = "transcode_unavailable";

    /// <summary> The file has no usable video stream facts (not probed, or audio only). </summary>
    public const string NoVideo = "no_video";

    /// <summary>
    ///     HLS is needed and the timeline is longer than any plan (<see cref="Planning.SegmentPlanner.MaxPlanSeconds"/>,
    ///     about 4.6 days): a duration nothing could check. Direct Play is not affected. A property of the request, like
    ///     <see cref="SubtitleBurnInUnavailable"/>.
    /// </summary>
    public const string DurationUnsupported = "duration_unsupported";
}

/// <summary> One audio rendition of an HLS session. </summary>
/// <param name="Spec"> How it is produced (copy / AAC). </param>
/// <param name="SourceCodec"> The source stream's codec. </param>
/// <param name="SourceChannels"> The source stream's channels. </param>
/// <param name="Language"> Language tag. </param>
/// <param name="Title"> Stream title. </param>
/// <param name="Selected"> Whether this is the session's selected track. </param>
public sealed record PlannedAudio(AudioRenditionSpec Spec, string SourceCodec, int SourceChannels, string? Language, string? Title, bool Selected)
{
    /// <summary> ffprobe stream index (the contract's <c>audioTracks[].index</c>). </summary>
    public int StreamIndex => Spec.StreamIndex;

    /// <summary> Codec string of the rendition: <c>mp4a.40.2</c> for AAC-LC copy and encode, <c>ac-3</c> / <c>ec-3</c> for a copied Dolby track. </summary>
    public string Codec => Spec.Mode == AudioRenditionMode.Copy ? PlaybackDecider.Normalize(SourceCodec) switch
    {
        "ac3"  => "ac-3",
        "eac3" => "ec-3",
        _      => "mp4a.40.2",
    } : "mp4a.40.2";

    /// <summary> Channels as served. </summary>
    public int Channels => Spec.Mode == AudioRenditionMode.Copy ? SourceChannels : Spec.Channels;
}

/// <summary> One video variant (contract <c>variants[]</c>). </summary>
/// <param name="Id"> <c>orig</c> or the rung height (<c>1080</c>, <c>720</c> …). </param>
/// <param name="Label"> Display label (<c>Original · 4K HDR10</c>, <c>1080p</c>). </param>
/// <param name="Width"> Width as served. </param>
/// <param name="Height"> Height as served. </param>
/// <param name="Bitrate">
///     Video bitrate (bits/s). The copied Original: its measured average over the copy plan once known
///     (<see cref="CopyPeakBound.AverageBitsPerSecond"/>), else the file's.
/// </param>
/// <param name="Codec"> <c>h264</c>, <c>hevc</c> … </param>
/// <param name="Hdr"> <c>hdr10</c>, <c>hlg</c> or null. </param>
/// <param name="Range"> <c>VIDEO-RANGE</c>. </param>
/// <param name="FrameRate"> Frame rate as served. </param>
/// <param name="Transcode"> The rung's spec (transcoded variants); null for the copied Original. </param>
public sealed record PlannedVariant(string Id, string Label, int Width, int Height, long Bitrate, string Codec, string? Hdr, VideoRange Range, double FrameRate,
                                    VideoTranscodeSpec? Transcode = null)
{
    /// <summary> Whether this is the copied Original. </summary>
    public bool IsOriginal => Id == PlaybackDecider.OriginalVariantId;
}

/// <summary> The decider's verdict for one (file, device, request). </summary>
public sealed record PlaybackDecision
{
    /// <summary> Whether the version can be played at all. </summary>
    public bool Playable { get; init; } = true;

    /// <summary> Why not (see <see cref="UnplayableReasons"/>). </summary>
    public string? UnplayableReason { get; init; }

    /// <summary> Direct Play, Direct Stream or Transcode. </summary>
    public PlaybackMethod Method { get; init; }

    /// <summary> Why the file is not direct-played (contract <c>transcode.reason</c>); null for Direct Play. </summary>
    public string? Reason { get; init; }

    /// <summary> ffprobe index of the selected audio stream (null when the file has none). </summary>
    public int? SelectedAudioIndex { get; init; }

    /// <summary> Copy options of the Original variant (Direct Stream). </summary>
    public VideoCopySpec? VideoCopy { get; init; }

    /// <summary> The top transcoded rung, when one is listed (every rung: <see cref="Rungs"/>). </summary>
    public VideoTranscodeSpec? Rung => Rungs.Count == 0 ? null : Rungs[0];

    /// <summary> Every transcoded rung listed, best first (the specs of the non-Original <see cref="Variants"/>). </summary>
    public IReadOnlyList<VideoTranscodeSpec> Rungs => Variants.Where(v => v.Transcode != null).Select(v => v.Transcode!).ToList();

    /// <summary> Video variants, best first: the Original (Direct Stream) and the transcoded ladder. </summary>
    public IReadOnlyList<PlannedVariant> Variants { get; init; } = [];

    /// <summary> Audio renditions (every audio track of the file; HLS only). </summary>
    public IReadOnlyList<PlannedAudio> Audio { get; init; } = [];

    /// <summary> Plan mode for HLS sessions (Copy for Direct Stream, TwoLevel for Transcode); null for Direct Play. </summary>
    public SegmentPlanMode? PlanMode { get; init; }

    /// <summary> An unplayable verdict. </summary>
    /// <param name="reason"> One of <see cref="UnplayableReasons"/>. </param>
    public static PlaybackDecision Unplayable(string reason) => new() { Playable = false, UnplayableReason = reason };
}

/// <summary>
///     Chooses Direct Play / Direct Stream / Transcode for one file, device profile and request. Pure: no I/O, no
///     clock — table-tested against the Electron 43.8.3 facts:
///     <list type="bullet">
///         <item>MKV plays through <c>&lt;video src&gt;</c> but never through MSE: Direct Play needs the container in
///               <c>directPlay.containers</c>; HLS always remuxes into fMP4.</item>
///         <item>AC-3, E-AC-3, DTS and TrueHD "direct play" silently (no sound) and ALAC fails: they are never
///               direct-played whatever the client claims; HLS sessions get AAC renditions.</item>
///         <item>Dolby Vision codec strings are unsupported: DV is direct-played only to a device that lists the file's
///               profile in <c>profile.dolbyVision</c> (its own DV decoder and display), and copied with DV kept to it
///               (<c>dvh1</c> CODECS, the Original alone); elsewhere profiles 8.1/7 stream as HEVC HDR10 (<c>hvc1</c>, RPU
///               stripped), 8.4 as HLG, and 5 is unplayable without a DV-aware tone mapper.</item>
///         <item><c>audioTracks</c> needs the AudioVideoTracks feature: a non-default audio track Direct Plays only with
///               <c>audioTrackSwitching</c>.</item>
///     </list>
///     Scope: video copy only for H.264 (8-bit 4:2:0) and HEVC (4:2:0); the transcoded ladder of
///     <see cref="TranscodeRungPlanner.Ladder"/>; HDR→SDR through the best validated tone mapper
///     (<see cref="ChooseToneMapper"/>); PGS burn-in; AAC audio renditions (AAC-LC copied, anything else
///     encoded).
///     <para><b>HDR matrix.</b> A PQ source (HDR10, HDR10+ — its dynamic metadata rides along in a copy and is
///     ignored by tone mapping — and Dolby Vision 7/8.1 base layers) plays as PQ where the device lists <c>hdr10</c>, an HLG
///     source (HLG, Dolby Vision 8.4) as HLG where it lists <c>hlg</c>; otherwise it is tone-mapped to SDR. Dolby Vision 5
///     (IPTPQc2, no HDR10 base) is never copied and is tone-mapped only by a Dolby-Vision-aware mapper.</para>
/// </summary>
public static class PlaybackDecider
{
    /// <summary> Variant id of the copied original. </summary>
    public const string OriginalVariantId = "orig";

    /// <summary>
    ///     Audio codecs never direct-played on a browser-shaped profile (silent or failing on Electron 43.8.3, whatever its
    ///     <c>canPlayType</c> says). A profile with <see cref="DeviceProfile.ExactCodecs"/> lists its real decoders and is believed.
    /// </summary>
    public static IReadOnlySet<string> NeverDirectPlayAudio { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        "ac3", "eac3", "dts", "truehd", "mlp", "alac",
    };

    /// <summary> Decides. </summary>
    /// <param name="source"> The file. </param>
    /// <param name="profile"> The validated device profile. </param>
    /// <param name="options"> Request options. </param>
    /// <param name="capabilities"> Server capabilities. </param>
    public static PlaybackDecision Decide(PlaybackSource source, DeviceProfile profile, PlaybackOptions options, PlaybackCapabilities capabilities)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(capabilities);
        var decision = DecideOnce(source, profile, options, capabilities);
        return decision.Playable ? decision : Fallback(decision, source, profile, options, capabilities);
    }

    /// <summary>
    ///     <c>transcode.reason</c> prefix of a session the server sends with a tool missing rather than refuse: the picture
    ///     may not be what the device expects (HDR on an SDR display looks flat), but it plays.
    /// </summary>
    public const string FallbackReason = "sent as it is: ";

    /// <summary> Whether <paramref name="decision"/> is a last resort (<see cref="Fallback"/>), not something the rules found playable. </summary>
    /// <param name="decision"> A decision. </param>
    public static bool IsFallback(PlaybackDecision decision)
        => decision?.Reason?.StartsWith(FallbackReason, StringComparison.Ordinal) == true;

    /// <summary>
    ///     What is sent when the rules found nothing that converts the file for the device: something the device may still
    ///     play, never a refusal while one is left.
    ///     <list type="bullet">
    ///         <item>HDR that needed a tone mapper or an encoder this server lacks: the HDR picture itself (copied or
    ///               direct-played, the audio converted as usual), decided as if the display took HDR — it looks flat on an
    ///               SDR display, but it plays;</item>
    ///         <item>else the file itself (Direct Play), to a device that direct-plays at all (a profile listing containers),
    ///               unless Direct Play already failed on it or an image subtitle must be burned in.</item>
    ///     </list>
    ///     Dolby Vision profile 5 to a device without Dolby Vision has none: its base layer is IPT, whose colours only a
    ///     Dolby-Vision-aware mapper gets right.
    /// </summary>
    private static PlaybackDecision Fallback(PlaybackDecision refused, PlaybackSource source, DeviceProfile profile, PlaybackOptions options, PlaybackCapabilities capabilities)
    {
        var reason = refused.UnplayableReason;
        // Profile 5 to a device that shows it as Dolby Vision, which only a transcode refused (a lower quality, a bitrate cap, a
        // burned-in subtitle: its frames need the Dolby-Vision-aware mapper): the Original with its Dolby Vision, over the
        // quality or cap; without the subtitle, which the players turn off on subtitle_burnin_unavailable and play on.
        if (reason == UnplayableReasons.DolbyVisionProfile5 && source.DolbyVisionProfile is { } dvProfile && profile.DolbyVisionProfiles.Contains(dvProfile))
        {
            if (options.BurnIn != null) return PlaybackDecision.Unplayable(UnplayableReasons.SubtitleBurnInUnavailable);
            var original = DecideOnce(source, profile, options with { Quality = "auto", MaxBitrate = null }, capabilities);
            if (original.Playable)
                return original with { Reason = FallbackReason + "this server can't make Dolby Vision profile 5 smaller, so the Original is sent" };
        }
        if (reason is UnplayableReasons.DolbyVisionProfile5 or UnplayableReasons.SubtitleBurnInUnavailable) return refused;
        if (reason is UnplayableReasons.HdrToneMapUnavailable or UnplayableReasons.TranscodeUnavailable && RangeOf(source) is var range && range != VideoRange.Sdr)
        {
            var name = range == VideoRange.Hlg ? "hlg" : "hdr10";
            var hdrDisplay = profile with { Hdr = new HashSet<string>(profile.Hdr.Append(name), StringComparer.Ordinal) };
            var asHdr = DecideOnce(source, hdrDisplay, options, capabilities);
            if (asHdr.Playable)
                return asHdr with
                {
                    Reason = FallbackReason + (reason == UnplayableReasons.TranscodeUnavailable ? "this server has no H.264 encoder" : "no tone mapper on this server")
                             + (profile.Hdr.Contains(name) ? "" : ", so HDR is sent to an SDR display"),
                };
        }
        if (options.AllowDirectPlay && options.BurnIn == null && profile.DirectPlayContainers.Count > 0)
            return new PlaybackDecision
            {
                Method             = PlaybackMethod.DirectPlay,
                Reason             = FallbackReason + reason switch
                {
                    UnplayableReasons.TranscodeUnavailable  => "this server has no H.264 encoder",
                    UnplayableReasons.NoVideo               => "the file's video could not be read",
                    UnplayableReasons.HdrToneMapUnavailable => "no tone mapper on this server",
                    _                                       => reason,
                },
                SelectedAudioIndex = SelectAudio(source, options.AudioStreamIndex)?.Index,
            };
        return refused;
    }

    private static PlaybackDecision DecideOnce(PlaybackSource source, DeviceProfile profile, PlaybackOptions options, PlaybackCapabilities capabilities)
    {
        if (string.IsNullOrEmpty(source.VideoCodec) || source.Width is not > 0 || source.Height is not > 0)
            return PlaybackDecision.Unplayable(UnplayableReasons.NoVideo);

        // Dolby Vision: kept for a device that decodes and shows the file's profile (profile.dolbyVision), else what the base
        // layer presents as, or unplayable. "Profile 5" stands for every Dolby Vision stream without a backward-compatible
        // base layer (profile 10.0, the AV1 analogue, would otherwise play as SDR IPT): any decoded frame of it needs the
        // Dolby-Vision-aware mapper, so only a device that shows it as Dolby Vision gets it without one.
        var dv = source.Hdr == HdrFormat.DolbyVision;
        var dvNative = dv && source.DolbyVisionProfile is { } dvProfile && profile.DolbyVisionProfiles.Contains(dvProfile);
        var noCompatibleBase = dv && HasNoCompatibleBaseLayer(source);
        var dvProfile5 = noCompatibleBase && !dvNative;
        if (dvProfile5 && !capabilities.DolbyVisionToneMapper)
            return PlaybackDecision.Unplayable(UnplayableReasons.DolbyVisionProfile5);
        var range = RangeOf(source);
        // What the base layer presents as (a transcode encodes that, never Dolby Vision), and what the Original is shown as.
        var baseHdrName = range switch
        {
            VideoRange.Pq  => source.Hdr == HdrFormat.Hdr10Plus ? "hdr10plus" : "hdr10",
            VideoRange.Hlg => "hlg",
            _              => null,
        };
        var hdrName = dvNative ? "dolbyvision" : baseHdrName;
        var displaysBaseHdr = baseHdrName == null || profile.Hdr.Contains(baseHdrName) || (baseHdrName == "hdr10plus" && profile.Hdr.Contains("hdr10"));
        var displaysHdr = dvNative || displaysBaseHdr;

        var audio    = SelectAudio(source, options.AudioStreamIndex);
        var codec    = Normalize(source.VideoCodec);
        // Sizes as shown (a quarter-turned file is shown, and checked, at its swapped size). A numeric quality keeps the Original
        // only when its class (QualityClass: the smallest 16:9 box holding it) is not above it — the box its transcoded rungs are
        // fitted into, so a 2.76:1 1920×696 file at quality 720 is transcoded to 1280×464 whether or not its video could be
        // copied (by its height alone it would be kept, as "1080p").
        var wantsLower = options.QualityHeight is { } q && !QualityClass.Keeps(q, source.DisplayWidth!.Value, source.DisplayHeight!.Value);
        // A cap is compared with what each method sends: Direct Play the whole file (every track), Direct Stream the copied
        // video and the selected audio rendition (the file rate would refuse the copy of a 5 Mb/s video in a 12.7 Mb/s
        // multi-audio Matroska file under a 10 Mb/s cap). Without the copy's measurement yet, the file rate stands in (an upper bound).
        var renditions = PlanAudio(source, profile, audio);
        var capped     = options.MaxBitrate is { } cap && source.Bitrate is { } rate && rate > cap;
        var copyCapped = options.MaxBitrate is { } limit && CopyRate(source, options, renditions) is { } sent && sent > limit;
        var tooLarge = source.DisplayWidth > profile.MaxWidth || source.DisplayHeight > profile.MaxHeight;

        // 1. Direct Play.
        var directBlock = DirectPlayBlocker(source, profile, options, audio, codec, dv && !dvNative, displaysHdr, wantsLower, capped, tooLarge);
        if (directBlock == null)
            return new PlaybackDecision { Method = PlaybackMethod.DirectPlay, SelectedAudioIndex = audio?.Index };

        // 2. Direct Stream (video copy into fMP4).
        var copyBlock = !options.AllowCopy ? CopyRefusalReason(options)
                      : options.BurnIn != null ? BurnInReason
                      : dvProfile5 ? "Dolby Vision profile 5 needs tone mapping"
                      : CopyBlocker(source, profile, codec, displaysHdr, wantsLower, copyCapped, tooLarge);
        if (copyBlock == null)
        {
            // The dovi_rpu bitstream filter takes HEVC and AV1 only (ffmpeg refuses it on a profile 9 H.264 base layer, whose
            // copy would never be produced); an H.264 base layer is copied as is (its RPU NAL units are ignored).
            var copy = new VideoCopySpec { TagHvc1 = codec == "hevc", StripDolbyVisionRpu = dv && !dvNative && codec is "hevc" or "av1", KeepDolbyVision = dvNative };
            // The Original's bitrate is the copied video's measured average when the plan is known (not the file's, which counts
            // every audio track — session variants[].bitrate and admission's upload reservation read it).
            var original = new PlannedVariant(OriginalVariantId, "Original · " + ResolutionLabel(source.DisplayWidth!.Value, source.DisplayHeight!.Value) + HdrLabel(hdrName),
                                              source.DisplayWidth.Value, source.DisplayHeight.Value, options.CopyPeak?.AverageBitsPerSecond ?? source.Bitrate ?? 0,
                                              codec, hdrName, range, source.FrameRate ?? 0);
            var variants = new List<PlannedVariant> { original };
            // The Original plus every rung lower than it, all on the copy plan. One VIDEO-RANGE per ladder: SDR rungs join only
            // an SDR Original, and HDR rungs (HEVC Main10, the source's PQ or HLG kept) join an HDR Original, when this host's
            // HEVC encoder passed the HDR self-test and the client's MSE plays HEVC — the session can then step down on a slow
            // link without leaving HDR.
            // A kept Dolby Vision Original stands alone: a rung would be the base layer only (HDR10, or for profile 5 colours
            // that only a Dolby-Vision-aware mapper gets right), and a player stepping to it would leave Dolby Vision.
            var ladderRange = dvNative ? (VideoRange?)null
                            : range == VideoRange.Sdr ? VideoRange.Sdr
                            : TranscodeRungPlanner.MakesHdrRungs(capabilities, profile) ? range
                            : (VideoRange?)null;
            if (ladderRange is { } rungRange)
            {
                var audioBits = AudioBits(renditions);
                // A rung is lower than the Original in class, or in the bitrate it has without the copy's bound (a 360p copy at
                // 700 kb/s has no 360p rung, though the bound would shrink one to 600 kb/s). That bitrate is compared
                // with the copied video's own (the copy plan's measured average; the file's rate counts every audio track —
                // a 5 Mb/s 1080p video with 5 Mb/s of interleaved audio would get an 8 Mb/s 1080 rung, shrunk to 7.7 Mb/s), and the
                // size by class (a 1998×1080 file's 1920×1038 rung is no lower picture, only maybe a cheaper one).
                var sourceClass = QualityClass.Of(source.DisplayWidth!.Value, source.DisplayHeight!.Value);
                var videoRate   = options.CopyPeak?.AverageBitsPerSecond ?? source.Bitrate ?? long.MaxValue;
                bool Permitted(VideoTranscodeSpec rung)
                    => QualityClass.Of(rung.Width, rung.Height) < sourceClass
                       || TranscodeRungPlanner.TargetFor(rung.Width, rung.Height, options.MaxBitrate, audioBits, out _) < videoRate;
                var permitted = TranscodeRungPlanner.Boxed(source, profile, options, capabilities, ToneMapper.None, audioBits, hdr: rungRange).Where(r => Permitted(r.Rung)).ToList();
                IEnumerable<VideoTranscodeSpec> rungs = permitted.Select(r => r.Rung);
                if (options.CopyPeak is { } peak && permitted.Count > 0)
                {
                    // Those rungs are planned again under the copied Original's measured peak, as under a client maxBitrate and
                    // from the same top box — a class the peak starves gives way to a smaller box (StarvedShare), the others are
                    // shrunk — and a rung whose VBV bound still reaches the peak is left out. Both sides declare honestly (the
                    // Original its measured peak, each rung its bound) and the Original tops the ladder (declaring a 2.5 Mb/s
                    // 1080p copy at 5.59 Mb/s, above a 4 Mb/s 720p rung's bound, would keep players on 480p/720p encodes on links
                    // that carry the copy).
                    // And no rung targets more than the copied video's own average — a rung of a lower class too (a 720p encode
                    // at 4 Mb/s below a 1080p VBR copy averaging 2.94 Mb/s would send more bits than the free copy on links that
                    // take its lower peak).
                    var copyCap = VideoTranscodeSpec.MaxBitrateUnder(peak.PeakBitsPerSecond, peak.WindowSeconds) + audioBits;
                    if (peak.AverageBitsPerSecond is { } average) copyCap = Math.Min(copyCap, average + audioBits);
                    var bounded = options with { MaxBitrate = options.MaxBitrate is { } own ? Math.Min(own, copyCap) : copyCap };
                    rungs = TranscodeRungPlanner.Boxed(source, profile, bounded, capabilities, ToneMapper.None, audioBits, permitted[0].Box, rungRange)
                        .Select(r => r.Rung).Where(r => Permitted(r) && r.PeakBitrate(peak.WindowSeconds) < peak.PeakBitsPerSecond);
                }
                foreach (var rung in rungs) variants.Add(RungVariant(rung, source));
            }
            return new PlaybackDecision
            {
                Method             = PlaybackMethod.DirectStream,
                Reason             = directBlock,
                SelectedAudioIndex = audio?.Index,
                VideoCopy          = copy,
                Variants           = variants,
                Audio              = renditions,
                PlanMode           = SegmentPlanMode.Copy,
            };
        }

        // 3. Transcode: the whole ladder on a two-level plan, no Original; HDR tone-mapped to SDR with the best validated
        //    mapper; an image subtitle burned into every rung.
        if (capabilities.H264Encoder == null) return PlaybackDecision.Unplayable(UnplayableReasons.TranscodeUnavailable);
        var burnIn = options.BurnIn != null;
        if (burnIn && !capabilities.Overlay) return PlaybackDecision.Unplayable(UnplayableReasons.SubtitleBurnInUnavailable);
        // Under a maxBitrate cap (create or PATCH: the player's slow-link cap) an HDR source the device shows as
        // HDR stays HDR — the HDR rungs that fit the cap (HEVC Main10, the source's PQ or HLG; VIDEO-RANGE PQ/HLG), as the Direct Stream
        // ladder lists them, when this host's HEVC encoder passed the HDR self-test and the client's MSE plays 10-bit HEVC. Tone-mapped SDR
        // only when no HDR rung fits, the encoder cannot make one, the device lacks the kind, the source is Dolby Vision 5 (no HDR10
        // base), or an image subtitle is burned in (the overlay is composed on the tone-mapped SDR frames, the path validated for
        // burn-in), so a cap that refuses the copy does not turn an HDR session into a tone-mapped ladder. A picked quality below
        // the source keeps the SDR ladder (a numeric quality is a client-side level lock on an HLS session).
        if (options.MaxBitrate != null && !wantsLower && range != VideoRange.Sdr && displaysBaseHdr && !noCompatibleBase && !burnIn
            && TranscodeRungPlanner.MakesHdrRungs(capabilities, profile))
        {
            var hdrLadder = TranscodeRungPlanner.Boxed(source, profile, options, capabilities, ToneMapper.None, AudioBits(renditions), hdr: range)
                                                .Select(r => r.Rung).ToList();
            if (hdrLadder.Count > 0)
                return new PlaybackDecision
                {
                    Method             = PlaybackMethod.Transcode,
                    Reason             = copyBlock,
                    SelectedAudioIndex = audio?.Index,
                    Variants           = hdrLadder.Select(r => RungVariant(r, source)).ToList(),
                    Audio              = renditions,
                    PlanMode           = SegmentPlanMode.TwoLevel,
                };
        }
        var mapper = ToneMapper.None;
        var ladderCapabilities = capabilities;
        if (range != VideoRange.Sdr || noCompatibleBase)
        {
            if (ChooseToneMapper(source, capabilities, burnIn, noCompatibleBase) is not { } chosen)
                return PlaybackDecision.Unplayable(noCompatibleBase ? UnplayableReasons.DolbyVisionProfile5 : UnplayableReasons.HdrToneMapUnavailable);
            mapper = chosen.Mapper;
            // A hardware HEVC encoder takes the 1080 class only when the mapper's frames reach it in a validated way.
            if (!chosen.HevcServed) ladderCapabilities = capabilities with { HevcEncoder = null };
        }
        var ladder = TranscodeRungPlanner.Ladder(source, profile, options, ladderCapabilities, mapper, AudioBits(renditions));
        if (ladder.Count == 0) return PlaybackDecision.Unplayable(UnplayableReasons.TranscodeUnavailable);
        return new PlaybackDecision
        {
            Method             = PlaybackMethod.Transcode,
            Reason             = copyBlock,
            SelectedAudioIndex = audio?.Index,
            Variants           = ladder.Select(r => RungVariant(r, source)).ToList(),
            Audio              = renditions,
            PlanMode           = SegmentPlanMode.TwoLevel,
        };
    }

    /******************************************************************
     *  Rules
     ******************************************************************/

    /// <summary> <c>transcode.reason</c> of a session that burns an image subtitle in. </summary>
    public const string BurnInReason = "image subtitles are burned in";

    /// <summary>
    ///     <c>transcode.reason</c> (and the session log line, and the admin Now playing card) of a copy the session layer
    ///     refused, worded after <see cref="PlaybackOptions.CopyRefusal"/> — one wording for every refusal ("the keyframe index is
    ///     not ready yet") would send an operator chasing a file with keyframes 30 s apart to the wrong cause.
    /// </summary>
    /// <param name="options"> Options whose <see cref="PlaybackOptions.CopyRefusal"/> is set. </param>
    public static string CopyRefusalReason(PlaybackOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var amount = options.CopyRefusalAmount is { } value && double.IsFinite(value) && value > 0 ? value : (double?)null;
        string Seconds(double s) => Math.Floor(s).ToString("0", CultureInfo.InvariantCulture);
        return options.CopyRefusal switch
        {
            CopyRefusal.IndexUnreadable         => "the file's keyframes could not be read to its end",
            CopyRefusal.KeyframesTooFarApart    => amount is { } apart ? $"keyframes are up to {Seconds(apart)} s apart" : "keyframes are too far apart",
            CopyRefusal.EndsFarPastLastKeyframe => amount is { } past ? $"the file runs {Seconds(past)} s past its last keyframe" : "the file runs far past its last keyframe",
            CopyRefusal.SegmentTooLarge         => amount is { } bytes
                                                       ? $"keyframes are up to {Math.Ceiling(bytes / (1 << 20)).ToString("0", CultureInfo.InvariantCulture)} MB apart"
                                                       : "keyframes are too many bytes apart",
            _                                   => "the keyframe index is not ready yet",
        };
    }

    /// <summary>
    ///     The best validated tone mapper for <paramref name="source"/> (preference: VideoToolbox, libplacebo, OpenCL,
    ///     tonemapx, QSV, zscale), or null when none serves it:
    ///     <list type="bullet">
    ///         <item>VideoToolbox must decode the source into GPU frames: HEVC 4:2:0 only (no AV1/VP9 HDR here);</item>
    ///         <item>Dolby Vision profile 5 takes only the Dolby-Vision-aware libplacebo;</item>
    ///         <item>the mapper must serve the H.264 rung encoder (burn-in: through software frames). <c>HevcServed</c> says
    ///               whether it also serves the hardware HEVC encoder; if not, the 1080 class stays H.264.</item>
    ///     </list>
    /// </summary>
    /// <param name="source"> An HDR (or Dolby Vision 5) source. </param>
    /// <param name="capabilities"> Server capabilities (validated mappers). </param>
    /// <param name="burnIn"> Whether an overlay follows the mapper. </param>
    /// <param name="dolbyVisionProfile5"> Whether the source is Dolby Vision profile 5. </param>
    public static (ToneMapper Mapper, bool HevcServed)? ChooseToneMapper(PlaybackSource source, PlaybackCapabilities capabilities, bool burnIn, bool dolbyVisionProfile5)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(capabilities);
        if (capabilities.H264Encoder is not { } h264) return null;
        var usable = capabilities.UsableToneMappers;
        // Profile 5 takes a mapper that applies Dolby Vision (a libplacebo flagged by the capabilities, or one whose filter
        // has the option), one kept for profile 5 only (libplacebo) last; ordinary HDR never takes one kept for profile 5.
        bool AppliesDolbyVision(ToneMapperSupport s) => s.DolbyVision || (s.Mapper == ToneMapper.Libplacebo && capabilities.DolbyVisionToneMapper);
        if (dolbyVisionProfile5)
            return Choose(s => AppliesDolbyVision(s) && !s.DolbyVisionOnly) ?? Choose(s => AppliesDolbyVision(s));
        return Choose(s => !s.DolbyVisionOnly);

        (ToneMapper Mapper, bool HevcServed)? Choose(Func<ToneMapperSupport, bool> allowed)
        {
            foreach (var mapper in ToneMappers.Preference)
            {
                if (usable.FirstOrDefault(m => m.Mapper == mapper) is not { } support || !allowed(support)) continue;
                if (Serving(mapper, support) is { } chosen) return chosen;
            }
            return null;
        }

        (ToneMapper Mapper, bool HevcServed)? Serving(ToneMapper mapper, ToneMapperSupport support)
        {
            var codec = Normalize(source.VideoCodec);
            if (mapper == ToneMapper.VideoToolbox && !(codec == "hevc" && IsChroma420(source.PixelFormat))) return null;
            // VideoToolbox frames are never autorotated (a rotated source comes out squashed) nor deinterlaced (bwdif takes
            // software frames), so such sources take the next mapper; an HLG source takes only a mapper the HLG pattern
            // validated (scale_vt maps 75 % HLG to luma ≈ 150: dark and desaturated).
            if (mapper == ToneMapper.VideoToolbox && (source.Rotation != 0 || source.Interlaced)) return null;
            if (RangeOf(source) == VideoRange.Hlg && !support.Hlg) return null;
            if (!support.Serves(h264, burnIn)) return null;
            return (mapper, capabilities.HevcEncoder is { } hevc && support.Serves(hevc, burnIn));
        }
    }

    /// <summary>
    ///     The burn-in description of an image subtitle track, or null when it cannot be burned in: PGS (embedded
    ///     <c>hdmv_pgs_subtitle</c> or a <c>.sup</c> sidecar), VobSub (embedded <c>dvd_subtitle</c> or an <c>.idx</c>/<c>.sub</c>
    ///     sidecar pair) and DVB (embedded <c>dvb_subtitle</c>). VobSub and DVB need a per-chunk re-timed copy; ffmpeg's own
    ///     Matroska muxer writes one (<c>-c copy</c> trimmed from the last event before a chunk, measured correct across chunk
    ///     joins). Other image formats (XSUB …) are refused (<c>subtitle_burnin_unavailable</c>).
    /// </summary>
    /// <param name="track"> An image track. </param>
    /// <param name="sidecarVersion"> The version of a sidecar's file(s) (sidecar tracks: <c>{size}-{mtime}</c>, or for a VobSub pair one over both). </param>
    public static BurnInSubtitle? BurnInFor(StoredSubtitleStream track, string? sidecarVersion = null)
    {
        ArgumentNullException.ThrowIfNull(track);
        if (!track.ImageBased || ImageFormatOf(track.Codec) is not { } format) return null;
        if (string.Equals(track.Source, "embedded", StringComparison.Ordinal))
            return track.Index is >= 0 ? new BurnInSubtitle { Id = track.Id, StreamIndex = track.Index, Format = format } : null;
        if (string.IsNullOrEmpty(track.File)) return null;
        // A VobSub sidecar is an .idx (ffmpeg's vobsub demuxer) with its .sub beside it.
        if (format == BurnInFormat.VobSub && (string.IsNullOrEmpty(track.Companion) || !track.File.EndsWith(".idx", StringComparison.OrdinalIgnoreCase))) return null;
        if (format == BurnInFormat.Dvb) return null;                       // DVB comes embedded in recordings only
        return new BurnInSubtitle { Id = track.Id, SidecarFile = track.File, SidecarVersion = sidecarVersion, Format = format };
    }

    /// <summary> Whether a subtitle codec (ffprobe name or sidecar format) is PGS. </summary>
    /// <param name="codec"> The codec. </param>
    public static bool IsPgs(string? codec) => (codec ?? "").ToLowerInvariant() is "hdmv_pgs_subtitle" or "pgssub" or "pgs" or "sup";

    /// <summary> The burn-in format of an image subtitle codec (ffprobe name or sidecar format), or null when it has none. </summary>
    /// <param name="codec"> The codec. </param>
    public static BurnInFormat? ImageFormatOf(string? codec)
    {
        if (IsPgs(codec)) return BurnInFormat.Pgs;
        return (codec ?? "").ToLowerInvariant() switch
        {
            "dvd_subtitle" or "dvdsub" or "vobsub" => BurnInFormat.VobSub,
            "dvb_subtitle" or "dvbsub"             => BurnInFormat.Dvb,
            _                                      => null,
        };
    }

    /// <summary> Why the file cannot be direct-played, or null when it can. </summary>
    private static string? DirectPlayBlocker(PlaybackSource source, DeviceProfile profile, PlaybackOptions options, StoredAudioStream? audio, string codec,
                                             bool dolbyVision, bool displaysHdr, bool wantsLower, bool capped, bool tooLarge)
    {
        if (!options.AllowDirectPlay) return "direct play failed on this device";
        if (options.BurnIn != null) return BurnInReason;
        var container = ContainerName(source.Container);
        if (container == null || !profile.DirectPlayContainers.Contains(container)) return $"container {source.Container ?? "unknown"} not supported";
        if (dolbyVision) return "Dolby Vision is not supported for direct play";
        if (!profile.DirectPlayVideoCodecs.Contains(codec)) return $"video codec {codec} not supported";
        if (!DecodesBitDepth(source, profile, codec)) return $"video codec {codec} {source.BitDepth}-bit not supported";
        if (!displaysHdr) return "HDR is not supported by this display";
        if (tooLarge) return $"resolution {source.DisplayWidth}x{source.DisplayHeight} above the device's maximum";
        if (wantsLower) return $"quality {options.Quality}p requested";
        if (capped) return CappedReason;
        if (audio != null)
        {
            var audioCodec = Normalize(audio.Codec);
            if ((!profile.ExactCodecs && NeverDirectPlayAudio.Contains(audioCodec)) || !profile.DirectPlayAudioCodecs.Contains(audioCodec))
                return $"audio codec {audioCodec} not supported";
            if (!IsDefaultTrack(source, audio) && !profile.AudioTrackSwitching) return "audio track switching not supported";
        }
        return null;
    }

    /// <summary> Why the video cannot be copied into fMP4 for MSE, or null when it can. </summary>
    private static string? CopyBlocker(PlaybackSource source, DeviceProfile profile, string codec, bool displaysHdr, bool wantsLower, bool capped, bool tooLarge)
    {
        if (codec is not ("h264" or "hevc")) return $"video codec {codec} is transcoded";
        // Chromium does not deinterlace, so a copy shows the fields' combing; a transcoded rung
        // deinterlaces (bwdif). Direct Play is left to the client.
        if (source.Interlaced) return "interlaced video is deinterlaced";
        if (!profile.MseVideoCodecs.TryGetValue(codec, out var mse)) return $"video codec {codec} not supported";
        if (!IsChroma420(source.PixelFormat)) return $"video pixel format {source.PixelFormat} not supported";
        var depth = source.BitDepth ?? 8;
        if (codec == "h264")
        {
            if (depth > 8 || IsHighBitDepthH264Profile(source.VideoProfile)) return $"video codec h264 {depth}-bit not supported";
            if (mse.MaxLevel is { } max && source.VideoLevel is { } level && level > max) return $"h264 level {level} above the device's {max}";
        }
        else if (depth > mse.MaxBitDepth)
        {
            return $"video codec {codec} {depth}-bit not supported";
        }
        if (!displaysHdr) return "HDR needs tone mapping for this display";
        if (tooLarge) return $"resolution {source.DisplayWidth}x{source.DisplayHeight} above the device's maximum";
        if (wantsLower) return "a lower quality was requested";
        if (capped) return CappedReason;
        return null;
    }

    /// <summary>
    ///     <c>transcode.reason</c> of a copy that a <c>maxBitrate</c> cap refused (the last check of the copy rules, so it is
    ///     the reason only when nothing else blocks the copy).
    /// </summary>
    public const string CappedReason = "bitrate above the requested cap";

    /// <summary>
    ///     What a Direct Stream session sends (bits/s): the copied video's measured average (<see cref="CopyPeakBound.AverageBitsPerSecond"/>)
    ///     plus the selected audio rendition; before the copy plan is measured, the file's bitrate (an upper bound: it counts
    ///     every track); <see langword="null"/> when neither is known.
    /// </summary>
    /// <param name="source"> The file. </param>
    /// <param name="options"> Request options (<see cref="PlaybackOptions.CopyPeak"/>). </param>
    /// <param name="renditions"> The planned audio renditions. </param>
    private static long? CopyRate(PlaybackSource source, PlaybackOptions options, IReadOnlyList<PlannedAudio> renditions)
        => options.CopyPeak?.AverageBitsPerSecond is { } average ? average + AudioBits(renditions) : source.Bitrate;

    private static bool DecodesBitDepth(PlaybackSource source, DeviceProfile profile, string codec)
    {
        var depth = source.BitDepth ?? 8;
        if (codec == "h264") return depth <= 8 && !IsHighBitDepthH264Profile(source.VideoProfile);
        if (depth <= 8) return true;
        return profile.MseVideoCodecs.TryGetValue(codec, out var mse) && mse.MaxBitDepth >= depth;
    }

    private static bool IsHighBitDepthH264Profile(string? profile)
    {
        var p = (profile ?? "").ToLowerInvariant();
        return p.Contains("10") || p.Contains("4:2:2") || p.Contains("4:4:4") || p.Contains("422") || p.Contains("444");
    }

    internal static bool IsChroma420(string? pixelFormat)
    {
        if (string.IsNullOrEmpty(pixelFormat)) return true;
        var p = pixelFormat.ToLowerInvariant();
        return p.StartsWith("yuv420", StringComparison.Ordinal) || p.StartsWith("yuvj420", StringComparison.Ordinal)
               || p is "nv12" or "p010le" or "p010be" or "nv21";
    }

    /// <summary>
    ///     Every audio stream as a rendition: AAC-LC copied (MSE takes it), AC-3 / E-AC-3 copied for a device that plays them
    ///     (<see cref="DeviceProfile.ExactCodecs"/> and its MSE list), anything else encoded to AAC. AAC is encoded too
    ///     <list type="bullet">
    ///         <item>from MPEG-TS, AVI and the other containers Chromium never plays directly: their audio often has gaps
    ///               (DVR signal loss) that a copy cannot fill, while <c>aresample=async=1</c> pads them;</item>
    ///         <item>when the playback timeline starts more than <see cref="PlaybackTimeline.MaxJumpableLead"/> before the
    ///               file (a Matroska file starting at 2.5 s): the encode pads audio segment 0 from t = 0 like the video's
    ///               anchor filler, so there is no start gap hls.js would refuse to jump after a seek back into it.</item>
    ///     </list>
    /// </summary>
    private static List<PlannedAudio> PlanAudio(PlaybackSource source, DeviceProfile profile, StoredAudioStream? selected)
    {
        var list = new List<PlannedAudio>();
        var lead = (source.StartTimeSeconds is { } start && double.IsFinite(start) ? start : 0) - source.TimelineOrigin;
        var copyable = (source.Container ?? "").ToLowerInvariant() is "" or "mp4" or "m4v" or "mov" or "matroska" or "webm" or "m4a"
                       && lead <= PlaybackTimeline.MaxJumpableLead;
        foreach (var stream in source.Audio)
        {
            var codec = Normalize(stream.Codec);
            var copy = copyable && codec == "aac" && profile.MseAudioCodecs.Contains("aac") && IsAacLc(stream.Profile) && stream.Channels is > 0 and <= 8;
            // AC-3 and E-AC-3 (Atmos too: its JOC rides in the E-AC-3 frames) copied for a device whose exact codec lists
            // name them (its own decoder or passthrough), on their 1536-sample frame grid; a browser's MSE gets AAC.
            var dolby = copyable && codec is "ac3" or "eac3" && profile.ExactCodecs && profile.MseAudioCodecs.Contains(codec) && stream.Channels is > 0 and <= 8;
            var surround = stream.Channels >= 6 && profile.MaxAudioChannels >= 6;
            var spec = copy
                ? new AudioRenditionSpec { StreamIndex = stream.Index, Mode = AudioRenditionMode.Copy, Channels = stream.Channels, Bitrate = (int)Math.Min(int.MaxValue, stream.Bitrate ?? 160_000) }
                : dolby
                ? new AudioRenditionSpec
                  {
                      StreamIndex = stream.Index, Mode = AudioRenditionMode.Copy, Channels = stream.Channels, FrameSamples = DolbyFrameSamples,
                      Bitrate = (int)Math.Min(int.MaxValue, stream.Bitrate ?? (codec == "eac3" ? 768_000 : 640_000)),
                  }
                : new AudioRenditionSpec { StreamIndex = stream.Index, Mode = AudioRenditionMode.Aac, Channels = surround ? 6 : 2, Bitrate = surround ? 384_000 : 160_000 };
            list.Add(new PlannedAudio(spec, codec, stream.Channels, stream.Language, stream.Title, selected != null && stream.Index == selected.Index));
        }
        return list;
    }

    /// <summary> Samples per AC-3 / E-AC-3 frame as ISO BMFF stores them (6 blocks of 256). </summary>
    public const int DolbyFrameSamples = 1536;

    private static long AudioBits(IReadOnlyList<PlannedAudio> audio)
        => audio.Where(a => a.Selected).Select(a => (long)a.Spec.Bitrate).DefaultIfEmpty(audio.Count == 0 ? 0 : 160_000).Max();

    private static bool IsAacLc(string? profile) => string.IsNullOrEmpty(profile) || string.Equals(profile, "LC", StringComparison.OrdinalIgnoreCase);

    /// <summary> The stream the request names, else the default-disposition stream, else the first. </summary>
    public static StoredAudioStream? SelectAudio(PlaybackSource source, int? streamIndex)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (source.Audio.Count == 0) return null;
        if (streamIndex is { } wanted && source.Audio.FirstOrDefault(a => a.Index == wanted) is { } chosen) return chosen;
        return source.Audio.FirstOrDefault(a => a.Default) ?? source.Audio[0];
    }

    private static bool IsDefaultTrack(PlaybackSource source, StoredAudioStream audio)
        => ReferenceEquals(audio, source.Audio.FirstOrDefault(a => a.Default) ?? source.Audio[0]);

    /// <summary>
    ///     Whether a Dolby Vision stream has no backward-compatible base layer (IPTPQc2: profile 5, and profile 10.0 — AV1 with
    ///     base-layer signal compatibility 0): it is shown only through a Dolby-Vision-aware tone mapper.
    /// </summary>
    /// <param name="source"> A Dolby Vision source. </param>
    public static bool HasNoCompatibleBaseLayer(PlaybackSource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        return source.DolbyVisionProfile == 5 || (source.DolbyVisionProfile == 10 && source.DolbyVisionCompatibility == 0);
    }

    /// <summary>
    ///     The range the variant presents (DV P8.4 → HLG; P7/P8.1 → PQ). An untagged Dolby Vision
    ///     stream is read from its base-layer compatibility id when the record has one (1/6 HDR10, 4 HLG, 2 SDR; 0 = no
    ///     compatible base, PQ through the profile-5 path), so profiles 9 and 10.x are decided like 8.x.
    /// </summary>
    public static VideoRange RangeOf(PlaybackSource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        var transfer = source.ColorTransfer?.ToLowerInvariant();
        return source.Hdr switch
        {
            HdrFormat.Hdr10 or HdrFormat.Hdr10Plus => VideoRange.Pq,
            HdrFormat.Hlg                          => VideoRange.Hlg,
            HdrFormat.DolbyVision                  => transfer switch
            {
                "arib-std-b67"                             => VideoRange.Hlg,   // P8.4
                "smpte2084"                                => VideoRange.Pq,    // P7 / P8.1 base layer
                null or "" or "unknown" or "unspecified"   => source.DolbyVisionCompatibility switch
                {
                    0 or 1 or 6 => VideoRange.Pq,
                    4           => VideoRange.Hlg,
                    2           => VideoRange.Sdr,
                    _           => source.DolbyVisionProfile is 5 or 7 or 8 ? VideoRange.Pq : VideoRange.Sdr,
                },
                _                                          => VideoRange.Sdr,   // P8.2 / P9: SDR base layer
            },
            _                                      => transfer switch { "smpte2084" => VideoRange.Pq, "arib-std-b67" => VideoRange.Hlg, _ => VideoRange.Sdr },
        };
    }

    /// <summary> A rung's variant: id = its height (<c>804</c>), label = its class (<c>1080p</c>, not the height, <c>804p</c>). </summary>
    /// <remarks>
    ///     An HDR rung is labelled and declared as HDR (<c>1080p HDR10</c>, <c>hdr10</c> / <c>hlg</c>, its
    ///     VIDEO-RANGE): HDR10+ and Dolby Vision sources give HDR10 rungs (only their static metadata is re-encoded).
    /// </remarks>
    private static PlannedVariant RungVariant(VideoTranscodeSpec rung, PlaybackSource source)
    {
        var hdr = rung.Range switch { VideoRange.Pq => "hdr10", VideoRange.Hlg => "hlg", _ => null };
        return new(rung.Height.ToString(CultureInfo.InvariantCulture), QualityClass.Label(rung.Width, rung.Height) + HdrLabel(hdr),
                   rung.Width, rung.Height, rung.Bitrate, rung.VideoCodec, hdr, rung.Range, (source.FrameRate ?? 24000.0 / 1001) / rung.FrameDecimation, rung);
    }

    /// <summary>
    ///     <c>480p</c>, <c>720p</c>, <c>1080p</c>, <c>4K</c> or <c>8K</c>: the name of the frame size's class (<see cref="QualityClass"/>;
    ///     a 1920×696 picture is <c>1080p</c> because quality 720 does not keep it, a 2560×1440 one <c>4K</c> because quality
    ///     1080 does not).
    /// </summary>
    /// <param name="width"> Displayed width. </param>
    /// <param name="height"> Displayed height. </param>
    public static string ResolutionLabel(int width, int height) => QualityClass.Label(width, height);

    private static string HdrLabel(string? hdr) => hdr switch
    {
        "hdr10"     => " HDR10",
        "hdr10plus"   => " HDR10+",
        "hlg"         => " HLG",
        "dolbyvision" => " Dolby Vision",
        _             => "",
    };

    /// <summary> Lower-case codec name with common aliases folded (<c>h265</c> → <c>hevc</c>, <c>avc</c> → <c>h264</c>). </summary>
    public static string Normalize(string? codec) => (codec ?? "").Trim().ToLowerInvariant() switch
    {
        "h265" or "hev1" or "hvc1" => "hevc",
        "avc" or "avc1"            => "h264",
        "e-ac-3" or "ec-3"         => "eac3",
        "ac-3"                     => "ac3",
        var other                  => other,
    };

    /// <summary> The device-profile container name of a probed container (<c>m4v</c> → <c>mp4</c>). </summary>
    private static string? ContainerName(string? container) => (container ?? "").ToLowerInvariant() switch
    {
        "mp4" or "m4v"  => "mp4",
        "mov"           => "mov",
        "matroska"      => "matroska",
        "webm"          => "webm",
        ""              => null,
        var other       => other,
    };
}
