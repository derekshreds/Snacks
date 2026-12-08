using System.Diagnostics;
using System.Globalization;
using FluentAssertions;
using Snacks.MediaServer.Data;
using Snacks.MediaServer.Library.Probing;
using Snacks.MediaServer.Playback.Decisions;
using Snacks.MediaServer.Playback.Encoders;
using Snacks.MediaServer.Playback.Ffmpeg;
using Snacks.MediaServer.Playback.Fmp4;
using Snacks.MediaServer.Playback.Keyframes;
using Snacks.MediaServer.Playback.Planning;
using Snacks.MediaServer.Playback.Playlists;
using Snacks.MediaServer.Playback.Subtitles;
using Snacks.MediaServer.Playback.Timeline;
using Snacks.Services;
using Snacks.Tests.Pipeline;
using Xunit;

namespace Snacks.Tests.MediaServer.Playback;

/// <summary>
///     Decision tables (pure): the HDR matrix (HDR10 / HDR10+ / HLG / Dolby Vision profiles × the device's HDR
///     capabilities), the tone-mapper choice (preference, validation, source codec, encoders, burn-in), the rung keys, and
///     image-subtitle burn-in (which tracks, what it forces, defaults).
/// </summary>
public sealed class HdrBurnInDecisionTests
{
    private static DeviceProfile Device(string[] hdr, bool hevc = true)
        => DeviceProfile.Normalize(new DeviceProfileRequest
        {
            DirectPlay = new DirectPlayProfileRequest { Containers = ["mp4", "mov", "matroska", "webm"], VideoCodecs = ["h264", "hevc", "av1", "vp9"], AudioCodecs = ["aac", "mp3", "opus", "flac"] },
            Mse = new MseProfileRequest
            {
                VideoCodecs = hevc
                    ? [new() { Codec = "h264", MaxLevel = 52 }, new() { Codec = "hevc", MaxBitDepth = 10 }, new() { Codec = "av1", MaxBitDepth = 10 }]
                    : [new() { Codec = "h264", MaxLevel = 52 }],
                AudioCodecs = ["aac"],
            },
            Hdr = [.. hdr], MaxWidth = 3840, MaxHeight = 2160, MaxAudioChannels = 2, AudioTrackSwitching = true,
        }, out _)!;

    private static readonly DeviceProfile Sdr = Device([]);
    private static readonly DeviceProfile Hdr10Only = Device(["hdr10"]);
    private static readonly DeviceProfile HdrBoth = Device(["hdr10", "hlg"]);

    private static readonly ToneMapperSupport VtFull = new(ToneMapper.VideoToolbox, true, [PlaybackEncoders.VideoToolboxH264, PlaybackEncoders.VideoToolboxHevc]);
    // As validated on this Mac: zscale maps HLG into the bands, VideoToolbox's scale_vt does not.
    private static readonly ToneMapperSupport ZscaleOk = new(ToneMapper.Zscale, true, [], Hlg: true);

    /// <summary> This Mac with the bundled ffmpeg after validation: VideoToolbox H.264 + HEVC, scale_vt and zscale, overlay. </summary>
    private static readonly PlaybackCapabilities Mac = new()
    {
        H264Encoder = PlaybackEncoders.VideoToolboxH264, HevcEncoder = PlaybackEncoders.VideoToolboxHevc, ZscaleToneMap = true,
        ToneMappers = [VtFull, ZscaleOk], Overlay = true,
    };

    private static PlaybackSource Source(string codec = "hevc", HdrFormat hdr = HdrFormat.Hdr10, string? transfer = "smpte2084", int? dvProfile = null,
                                         string container = "matroska", string pixelFormat = "yuv420p10le") => new()
    {
        FileId = 7, Container = container, DurationSeconds = 600, Bitrate = 40_000_000, VideoCodec = codec, VideoProfile = codec == "hevc" ? "Main 10" : null,
        Width = 3840, Height = 2160, BitDepth = 10, PixelFormat = pixelFormat, FrameRate = 24000.0 / 1001, ColorPrimaries = "bt2020",
        ColorTransfer = transfer, ColorSpace = "bt2020nc", Hdr = hdr, DolbyVisionProfile = dvProfile,
        Audio = [new StoredAudioStream { Index = 1, Codec = "aac", Profile = "LC", Channels = 2, Default = true, Language = "eng" }],
    };

    private static PlaybackDecision Decide(PlaybackSource source, DeviceProfile device, PlaybackCapabilities? caps = null, PlaybackOptions? options = null)
        => PlaybackDecider.Decide(source, device, options ?? new PlaybackOptions(), caps ?? Mac);

    /******************************************************************
     *  HDR matrix
     ******************************************************************/

    /// <summary>
    ///     Source format × device HDR capabilities → method, the range it presents, and the tone mapper (none for passthrough).
    ///     Rows: HDR10, HDR10+, HLG, Dolby Vision 8.1 / 7 (PQ base), 8.4 (HLG base), 8.2 (SDR base) on SDR, HDR10-only and
    ///     HDR10+HLG devices.
    /// </summary>
    [Theory]
    [InlineData("hdr10",  "smpte2084",    null, "sdr",   "transcode",    "SDR", "videotoolbox", null)]
    [InlineData("hdr10",  "smpte2084",    null, "hdr10", "directPlay",   null,  null,           "hdr10")]
    [InlineData("hdr10+", "smpte2084",    null, "hdr10", "directPlay",   null,  null,           "hdr10plus")]
    [InlineData("hdr10+", "smpte2084",    null, "sdr",   "transcode",    "SDR", "videotoolbox", null)]
    [InlineData("hlg",    "arib-std-b67", null, "both",  "directPlay",   null,  null,           "hlg")]
    [InlineData("hlg",    "arib-std-b67", null, "hdr10", "transcode",    "SDR", "zscale",       null)]
    [InlineData("hlg",    "arib-std-b67", null, "sdr",   "transcode",    "SDR", "zscale",       null)]
    [InlineData("dv",     "smpte2084",    8,    "hdr10", "directStream", "PQ",  null,           "hdr10")]
    [InlineData("dv",     "smpte2084",    7,    "both",  "directStream", "PQ",  null,           "hdr10")]
    [InlineData("dv",     "arib-std-b67", 8,    "both",  "directStream", "HLG", null,           "hlg")]
    [InlineData("dv",     "arib-std-b67", 8,    "hdr10", "transcode",    "SDR", "zscale",       null)]
    [InlineData("dv",     "smpte2084",    8,    "sdr",   "transcode",    "SDR", "videotoolbox", null)]
    [InlineData("dv",     "bt709",        8,    "sdr",   "directStream", "SDR", null,           null)]
    public void The_hdr_matrix_passes_through_what_the_device_shows_and_tone_maps_the_rest(string format, string transfer, int? dvProfile, string device,
                                                                                         string method, string? range, string? mapper, string? hdrLabel)
    {
        var hdr = format switch { "hdr10" => HdrFormat.Hdr10, "hdr10+" => HdrFormat.Hdr10Plus, "hlg" => HdrFormat.Hlg, _ => HdrFormat.DolbyVision };
        var profile = device switch { "sdr" => Sdr, "hdr10" => Hdr10Only, _ => HdrBoth };
        var decision = Decide(Source(hdr: hdr, transfer: transfer, dvProfile: dvProfile, pixelFormat: transfer == "bt709" ? "yuv420p" : "yuv420p10le"), profile);
        PlaybackNamesOf(decision.Method).Should().Be(method);
        if (method == "directPlay")
        {
            decision.Variants.Should().BeEmpty();
            return;
        }
        var top = decision.Variants[0];
        top.Range.ToString().ToUpperInvariant().Should().Be(range);
        top.Hdr.Should().Be(hdrLabel);
        if (mapper == null)
        {
            decision.Variants.Where(v => v.Transcode != null).Should().OnlyContain(v => !v.Transcode!.ToneMap);
        }
        else
        {
            decision.Variants.Should().OnlyContain(v => v.Transcode != null && ToneMappers.Name(v.Transcode.ToneMapper) == mapper && v.Range == VideoRange.Sdr);
            decision.Variants.Should().OnlyContain(v => v.Transcode!.ColorPrimaries == "bt709" && v.Transcode.ColorTransfer == "bt709" && v.Transcode.ColorSpace == "bt709");
        }
        // One VIDEO-RANGE per session ladder.
        decision.Variants.Select(v => v.Range).Distinct().Should().ContainSingle();
        if (format == "dv" && method == "directStream") decision.VideoCopy!.StripDolbyVisionRpu.Should().BeTrue("P7/P8 base layers stream without dvcC/dvvC");
    }

    private static string PlaybackNamesOf(PlaybackMethod method) => method switch
    {
        PlaybackMethod.DirectPlay   => "directPlay",
        PlaybackMethod.DirectStream => "directStream",
        _                           => "transcode",
    };

    [Fact]
    public void Dolby_vision_never_direct_plays_and_profile_five_needs_a_validated_dv_aware_mapper()
    {
        Decide(Source(hdr: HdrFormat.DolbyVision, dvProfile: 8), HdrBoth).Method.Should().Be(PlaybackMethod.DirectStream);

        var p5 = Source(hdr: HdrFormat.DolbyVision, transfer: null, dvProfile: 5);
        Decide(p5, HdrBoth).UnplayableReason.Should().Be(UnplayableReasons.DolbyVisionProfile5, "VideoToolbox and zscale ignore the RPU");
        Decide(p5, HdrBoth, Mac with { DolbyVisionToneMapper = true }).UnplayableReason.Should().Be(UnplayableReasons.DolbyVisionProfile5,
            "a DV-capable flag without a validated libplacebo is not a mapper");
        var placebo = Mac with { DolbyVisionToneMapper = true, ToneMappers = [VtFull, new ToneMapperSupport(ToneMapper.Libplacebo, true, []), ZscaleOk] };
        var decision = Decide(p5, HdrBoth, placebo);
        decision.Method.Should().Be(PlaybackMethod.Transcode, "profile 5 is never copied, not even to an HDR display");
        decision.Reason.Should().Be("Dolby Vision profile 5 needs tone mapping");
        decision.Variants.Should().OnlyContain(v => v.Transcode!.ToneMapper == ToneMapper.Libplacebo);
        // Without a DV-aware build, libplacebo still maps ordinary HDR but not profile 5.
        Decide(p5, HdrBoth, placebo with { DolbyVisionToneMapper = false }).UnplayableReason.Should().Be(UnplayableReasons.DolbyVisionProfile5);
    }

    [Fact]
    public void Libplacebo_converts_dolby_vision_profile_five_only()
    {
        // The Mac app's build: VideoToolbox, libplacebo (on MoltenVK, kept for profile 5) and zscale all validated. Ordinary HDR
        // keeps the mappers it had before libplacebo validated — VideoToolbox, else zscale — and profile 5 takes libplacebo.
        var mac = Mac with
        {
            DolbyVisionToneMapper = true,
            ToneMappers = [VtFull, new ToneMapperSupport(ToneMapper.Libplacebo, true, [], Hlg: true, DolbyVisionOnly: true, DolbyVision: true), ZscaleOk],
        };
        PlaybackDecider.ChooseToneMapper(Source(), mac, burnIn: false, dolbyVisionProfile5: false)!.Value.Mapper.Should().Be(ToneMapper.VideoToolbox);
        PlaybackDecider.ChooseToneMapper(Source(transfer: "arib-std-b67", hdr: HdrFormat.Hlg), mac, burnIn: false, dolbyVisionProfile5: false)!.Value.Mapper
            .Should().Be(ToneMapper.Zscale, "scale_vt is not validated for HLG, and libplacebo is kept for profile 5");
        PlaybackDecider.ChooseToneMapper(Source(codec: "av1"), mac, burnIn: false, dolbyVisionProfile5: false)!.Value.Mapper
            .Should().Be(ToneMapper.Zscale, "VideoToolbox decodes HEVC only");
        var p5 = Source(hdr: HdrFormat.DolbyVision, transfer: null, dvProfile: 5);
        PlaybackDecider.ChooseToneMapper(p5, mac, burnIn: false, dolbyVisionProfile5: true)!.Value.Mapper.Should().Be(ToneMapper.Libplacebo);
        Decide(p5, Sdr, mac).Variants.Should().OnlyContain(v => v.Transcode!.ToneMapper == ToneMapper.Libplacebo);

        // With Jellyfin's tonemapx applying Dolby Vision too, profile 5 takes it: libplacebo is the last resort.
        var withTonemapx = mac with { ToneMappers = [.. mac.ToneMappers!, new ToneMapperSupport(ToneMapper.Tonemapx, true, [], Hlg: true, DolbyVision: true)] };
        PlaybackDecider.ChooseToneMapper(p5, withTonemapx, burnIn: false, dolbyVisionProfile5: true)!.Value.Mapper.Should().Be(ToneMapper.Tonemapx);
    }

    [Fact]
    public void Jellyfins_tonemapx_converts_dolby_vision_profile_five_on_the_cpu()
    {
        // The Docker image: no GPU, no libplacebo (Jellyfin's arm64 build has none); tonemapx's apply_dovi applies the RPUs.
        var docker = new PlaybackCapabilities
        {
            H264Encoder = PlaybackEncoders.Libx264, ZscaleToneMap = true, Overlay = true, DolbyVisionToneMapper = true,
            ToneMappers = [new ToneMapperSupport(ToneMapper.Tonemapx, true, [], Hlg: true, DolbyVision: true), ZscaleOk],
        };
        var p5 = Source(hdr: HdrFormat.DolbyVision, transfer: null, dvProfile: 5);
        var decision = Decide(p5, Sdr, docker);
        decision.Method.Should().Be(PlaybackMethod.Transcode);
        decision.Variants.Should().OnlyContain(v => v.Transcode!.ToneMapper == ToneMapper.Tonemapx);
        // A tonemapx without the option (a build that cannot apply Dolby Vision) is not a profile-5 mapper.
        var older = docker with { DolbyVisionToneMapper = false, ToneMappers = [new ToneMapperSupport(ToneMapper.Tonemapx, true, [], Hlg: true), ZscaleOk] };
        Decide(p5, Sdr, older).UnplayableReason.Should().Be(UnplayableReasons.DolbyVisionProfile5);
        // Ordinary HDR10 keeps the first mapper in preference order, as before.
        Decide(Source(), Sdr, docker).Variants[0].Transcode!.ToneMapper.Should().Be(ToneMapper.Tonemapx);
    }

    /******************************************************************
     *  Tone-mapper choice
     ******************************************************************/

    [Fact]
    public void The_mapper_is_the_best_validated_one_that_serves_the_source_and_the_rung_encoders()
    {
        var hdr = Source();
        // Preference: VideoToolbox > libplacebo > OpenCL > tonemapx > QSV > zscale.
        var all = Mac with
        {
            ToneMappers = [ZscaleOk, new(ToneMapper.Qsv, true, []), new(ToneMapper.Tonemapx, true, []), new(ToneMapper.OpenCl, true, []), new(ToneMapper.Libplacebo, true, []), VtFull],
        };
        PlaybackDecider.ChooseToneMapper(hdr, all, burnIn: false, dolbyVisionProfile5: false)!.Value.Mapper.Should().Be(ToneMapper.VideoToolbox);
        foreach (var (without, next) in new[]
                 {
                     (ToneMapper.VideoToolbox, ToneMapper.Libplacebo), (ToneMapper.Libplacebo, ToneMapper.OpenCl), (ToneMapper.OpenCl, ToneMapper.Tonemapx),
                     (ToneMapper.Tonemapx, ToneMapper.Qsv), (ToneMapper.Qsv, ToneMapper.Zscale),
                 })
        {
            all = all with { ToneMappers = all.ToneMappers!.Where(m => m.Mapper != without).ToList() };
            PlaybackDecider.ChooseToneMapper(hdr, all, false, false)!.Value.Mapper.Should().Be(next);
        }

        // VideoToolbox must decode the source into GPU frames: HEVC 4:2:0 only.
        foreach (var other in new[] { Source(codec: "av1"), Source(codec: "vp9"), Source(pixelFormat: "yuv422p10le") })
            PlaybackDecider.ChooseToneMapper(other, Mac, false, false)!.Value.Mapper.Should().Be(ToneMapper.Zscale);

        // A VideoToolbox mapper validated only into the H.264 encoder keeps the 1080 class on H.264.
        var h264Only = Mac with { ToneMappers = [new ToneMapperSupport(ToneMapper.VideoToolbox, true, [PlaybackEncoders.VideoToolboxH264])] };
        PlaybackDecider.ChooseToneMapper(hdr, h264Only, false, false).Should().Be((ToneMapper.VideoToolbox, false));
        Decide(hdr, Sdr, h264Only).Variants.Should().OnlyContain(v => v.Codec == "h264");
        Decide(hdr, Sdr).Variants[0].Codec.Should().Be("hevc", "both VideoToolbox encoders took scale_vt's frames in validation");
        Decide(hdr, Device([], hevc: false)).Variants.Should().OnlyContain(v => v.Codec == "h264", "the device does not play HEVC");

        // Validation says none works here → no tone mapping, even though zscale is in the filter list (the validated list wins):
        // the HDR picture is sent as it is (flat on an SDR display) rather than refused.
        var flat = Decide(hdr, Sdr, Mac with { ToneMappers = [] });
        flat.Method.Should().Be(PlaybackMethod.DirectPlay);
        PlaybackDecider.IsFallback(flat).Should().BeTrue();
        flat.Reason.Should().Be("sent as it is: no tone mapper on this server, so HDR is sent to an SDR display");
        // Not validated (no registry): the fallback rule — zscale from the filter list.
        Decide(hdr, Sdr, Mac with { ToneMappers = null }).Variants[0].Transcode!.ToneMapper.Should().Be(ToneMapper.Zscale);
        PlaybackDecider.IsFallback(Decide(hdr, Sdr, Mac with { ToneMappers = null, ZscaleToneMap = false })).Should().BeTrue();
    }

    [Fact]
    public void Burn_in_on_hdr_needs_a_mapper_whose_frames_reach_software()
    {
        var burn = new PlaybackOptions { BurnIn = new BurnInSubtitle { Id = "e3", StreamIndex = 3 } };
        var hwOnly = Mac with { ToneMappers = [new ToneMapperSupport(ToneMapper.VideoToolbox, false, [PlaybackEncoders.VideoToolboxH264, PlaybackEncoders.VideoToolboxHevc]), ZscaleOk] };
        Decide(Source(), Sdr, hwOnly).Variants[0].Transcode!.ToneMapper.Should().Be(ToneMapper.VideoToolbox, "no overlay: GPU frames go straight to VideoToolbox");
        Decide(Source(), Sdr, hwOnly, burn).Variants.Should().OnlyContain(v => v.Transcode!.ToneMapper == ToneMapper.Zscale && v.Transcode.BurnIn == burn.BurnIn,
            "the overlay needs software frames, and VideoToolbox's download path was not validated");
        Decide(Source(), Sdr, Mac, burn).Variants.Should().OnlyContain(v => v.Transcode!.ToneMapper == ToneMapper.VideoToolbox);
        ToneMappers.KeepsHardwareFrames(ToneMapper.VideoToolbox, PlaybackEncoders.VideoToolboxH264, burnIn: true).Should().BeFalse();
        ToneMappers.KeepsHardwareFrames(ToneMapper.VideoToolbox, PlaybackEncoders.Libx264, burnIn: false).Should().BeFalse();
        ToneMappers.KeepsHardwareFrames(ToneMapper.VideoToolbox, PlaybackEncoders.VideoToolboxHevc, burnIn: false).Should().BeTrue();
        ToneMappers.KeepsHardwareFrames(ToneMapper.Zscale, PlaybackEncoders.VideoToolboxH264, burnIn: false).Should().BeFalse();
    }

    /******************************************************************
     *  Keys and pipelines
     ******************************************************************/

    [Fact]
    public void The_mapper_the_burned_track_and_the_graph_version_are_in_the_rung_key()
    {
        var plain = new VideoTranscodeSpec { Encoder = PlaybackEncoders.VideoToolboxH264, Width = 1920, Height = 1080, Bitrate = 8_000_000, Level = "4.0" };
        // Every rung key names its graph — limited-range output, a 1 × VBV buffer, time-based decimation (graph version 2,
        // the VBV named) — so segments of an older graph are never served or mixed with new ones.
        plain.Canonical.Should().Be("h264|h264_videotoolbox|1920x1080|8000000|vbv8800000/8000000|L4.0|bf0|g600|dec1|tm0|bt709/bt709/bt709|gv2");
        (plain with { ToneMapper = ToneMapper.Zscale }).Canonical.Should().Be("h264|h264_videotoolbox|1920x1080|8000000|vbv8800000/8000000|L4.0|bf0|g600|dec1|tm=zscale|bt709/bt709/bt709|gv2");
        (plain with { ToneMapper = ToneMapper.VideoToolbox }).Canonical.Should().Contain("|tm=videotoolbox|");
        var burned = plain with { BurnIn = new BurnInSubtitle { Id = "e3", StreamIndex = 3 } };
        burned.Canonical.Should().EndWith("|bi=e3");
        (plain with { BurnIn = new BurnInSubtitle { Id = "xab12", SidecarFile = "Movie.eng.sup", SidecarVersion = "123-456" } }).Canonical.Should().EndWith("|bi=xab12@123-456");

        var source = new SourceVersion(1, 100, 200);
        var plan = SegmentPlanner.Plan(null, 60, SegmentPlanMode.Fixed, 24, 0);
        var keys = new[]
        {
            plain, plain with { ToneMapper = ToneMapper.Zscale }, plain with { ToneMapper = ToneMapper.VideoToolbox }, plain with { ToneMapper = ToneMapper.Libplacebo },
            burned, burned with { BurnIn = new BurnInSubtitle { Id = "e4", StreamIndex = 4 } }, burned with { ToneMapper = ToneMapper.VideoToolbox },
        }.Select(s => RenditionKeys.Video(source, plan, s, "ffmpeg 8.1.3")).ToList();
        keys.Should().OnlyHaveUniqueItems();
        plain.Plain.Should().BeSameAs(plain);
        (burned with { ToneMapper = ToneMapper.VideoToolbox }).Plain.Should().Be(plain, "self-tests and benchmarks run without mapper or overlay");
    }

    [Fact]
    public void Each_pipeline_has_its_own_speed_key()
    {
        var rung = new VideoTranscodeSpec { Encoder = PlaybackEncoders.VideoToolboxH264, Width = 1920, Height = 1080, Bitrate = 8_000_000, Level = "4.0" };
        var burn = new BurnInSubtitle { Id = "e3", StreamIndex = 3 };
        PlaybackEncoderRegistry.PipelineOf(rung).Should().Be("plain");
        PlaybackEncoderRegistry.PipelineOf(rung with { ToneMapper = ToneMapper.Zscale }).Should().Be("tonemap-zscale");
        PlaybackEncoderRegistry.PipelineOf(rung with { ToneMapper = ToneMapper.VideoToolbox }).Should().Be("tonemap-videotoolbox");
        PlaybackEncoderRegistry.PipelineOf(rung with { BurnIn = burn }).Should().Be("burnin");
        PlaybackEncoderRegistry.PipelineOf(rung with { ToneMapper = ToneMapper.Zscale, BurnIn = burn }).Should().Be("tonemap-zscale+burnin");
        // Until measured: the GPU mapper is slower than plain but faster than zscale; an overlay costs a little more.
        PlaybackEncoderRegistry.PipelineFactor("plain").Should().Be(1.0);
        PlaybackEncoderRegistry.PipelineFactor("tonemap-videotoolbox").Should().BeLessThan(1.0).And.BeGreaterThan(PlaybackEncoderRegistry.PipelineFactor("tonemap-zscale"));
        PlaybackEncoderRegistry.PipelineFactor("burnin").Should().BeLessThan(1.0);
        PlaybackEncoderRegistry.PipelineFactor("tonemap-zscale+burnin").Should().BeLessThan(PlaybackEncoderRegistry.PipelineFactor("tonemap-zscale"));
    }

    /******************************************************************
     *  Burn-in decisions
     ******************************************************************/

    private static PlaybackSource SdrH264() => Source(codec: "h264", hdr: HdrFormat.None, transfer: "bt709", pixelFormat: "yuv420p") with
    {
        Width = 1920, Height = 1080, BitDepth = 8, VideoProfile = "High", VideoLevel = 40, Bitrate = 6_000_000, ColorPrimaries = "bt709", ColorSpace = "bt709",
    };

    [Fact]
    public void A_burned_in_track_forces_a_transcode_of_every_rung_and_needs_the_overlay_filter()
    {
        var burnIn = new BurnInSubtitle { Id = "e3", StreamIndex = 3 };
        Decide(SdrH264(), HdrBoth).Method.Should().Be(PlaybackMethod.DirectPlay);
        var decision = Decide(SdrH264(), HdrBoth, options: new PlaybackOptions { BurnIn = burnIn });
        decision.Method.Should().Be(PlaybackMethod.Transcode);
        decision.Reason.Should().Be("image subtitles are burned in");
        decision.PlanMode.Should().Be(SegmentPlanMode.TwoLevel, "transcode-only sessions use the two-level plan (no Original in the ladder)");
        decision.Variants.Should().HaveCount(3).And.OnlyContain(v => v.Transcode != null && v.Transcode.BurnIn == burnIn && !v.Transcode.ToneMap);
        // Without the copy, the Original is never offered, whatever the quality.
        Decide(SdrH264(), HdrBoth, options: new PlaybackOptions { BurnIn = burnIn, Quality = "original" }).Variants.Should().NotContain(v => v.IsOriginal);
        Decide(SdrH264(), HdrBoth, Mac with { Overlay = false }, new PlaybackOptions { BurnIn = burnIn }).UnplayableReason
            .Should().Be(UnplayableReasons.SubtitleBurnInUnavailable);
    }

    [Theory]
    [InlineData("embedded", "hdmv_pgs_subtitle", true)]
    [InlineData("embedded", "pgssub", true)]
    [InlineData("sidecar", "pgs", true)]
    [InlineData("embedded", "dvd_subtitle", true)]                   // VobSub and DVB burn in too
    [InlineData("embedded", "dvb_subtitle", true)]
    [InlineData("sidecar", "vobsub", true)]
    [InlineData("embedded", "xsub", false)]
    [InlineData("embedded", "subrip", false)]
    public void Pgs_vobsub_and_dvb_tracks_can_be_burned_in(string source, string codec, bool burnable)
    {
        var vobsub = codec == "vobsub";
        var track = new StoredSubtitleStream
        {
            Id = source == "embedded" ? "e5" : "x1a2b", Source = source, Index = source == "embedded" ? 5 : null,
            File = source == "sidecar" ? (vobsub ? "Movie.eng.idx" : "Movie.eng.sup") : null, Companion = vobsub ? "Movie.eng.sub" : null,
            Codec = codec, ImageBased = codec != "subrip",
        };
        var burnIn = PlaybackDecider.BurnInFor(track, source == "sidecar" ? "10-20" : null);
        if (!burnable)
        {
            burnIn.Should().BeNull();
            return;
        }
        burnIn!.Id.Should().Be(track.Id);
        burnIn.Format.Should().Be(codec switch { "dvd_subtitle" or "vobsub" => BurnInFormat.VobSub, "dvb_subtitle" => BurnInFormat.Dvb, _ => BurnInFormat.Pgs });
        if (source == "embedded") burnIn.StreamIndex.Should().Be(5);
        else burnIn.Should().Match<BurnInSubtitle>(b => b.SidecarFile == track.File && b.SidecarVersion == "10-20" && b.StreamIndex == null);
        // A PGS track's key text is what it was; the others name their format (their chunks use another graph).
        burnIn.Canonical.Should().EndWith(burnIn.Format == BurnInFormat.Pgs ? (source == "embedded" ? "bi=e5" : "@10-20") : "@f=" + BurnInSubtitle.FormatName(burnIn.Format));
    }

    [Fact]
    public void Defaults_may_choose_a_burnable_image_track_but_prefer_text_and_never_an_unburnable_one()
    {
        StoredSubtitleStream Track(string id, string codec, bool forced, string language = "eng", bool image = true)
            => new() { Id = id, Source = "embedded", Index = int.Parse(id[1..]), Codec = codec, Forced = forced, Language = language, ImageBased = image };
        static bool Burnable(StoredSubtitleStream t) => PlaybackDecider.BurnInFor(t) != null;

        // Foreign-language audio, "foreign" mode: a full English track; only PGS exists → it is chosen (and burned in).
        var pgsOnly = new[] { Track("e3", "hdmv_pgs_subtitle", forced: false) };
        SubtitleDefaults.Choose(pgsOnly, "fre", "eng", null, "foreign").Should().BeNull("without burn-in no image track is chosen");
        SubtitleDefaults.Choose(pgsOnly, "fre", "eng", null, "foreign", burnable: Burnable).Should().Be("e3");
        // English audio: only a forced track; a forced PGS is chosen (design: forced defaults apply to image tracks too).
        var forced = new[] { Track("e3", "hdmv_pgs_subtitle", forced: false), Track("e4", "hdmv_pgs_subtitle", forced: true) };
        SubtitleDefaults.Choose(forced, "eng", "eng", null, "foreign", burnable: Burnable).Should().Be("e4");
        // A text track wins a tie (no transcode needed), even against a default-flagged PGS.
        var tie = new[] { Track("e3", "hdmv_pgs_subtitle", forced: true) with { Default = true }, Track("e5", "subrip", forced: true, image: false) };
        SubtitleDefaults.Choose(tie, "eng", "eng", null, "foreign", burnable: Burnable).Should().Be("e5");
        // A forced VobSub is burnable, so a default like a PGS one; an XSUB track cannot be burned in: never a default.
        SubtitleDefaults.Choose([Track("e6", "dvd_subtitle", forced: true)], "eng", "eng", null, "forced", burnable: Burnable).Should().Be("e6");
        SubtitleDefaults.Choose([Track("e7", "dvb_subtitle", forced: true)], "eng", "eng", null, "forced", burnable: Burnable).Should().Be("e7");
        SubtitleDefaults.Choose([Track("e6", "xsub", forced: true)], "eng", "eng", null, "forced", burnable: Burnable).Should().BeNull();
    }

    [Fact]
    public void An_hlg_source_takes_only_a_mapper_validated_for_hlg()
    {
        // scale_vt maps 75 % HLG to luma ≈ 150 (darker than HLG shown unmapped) and desaturates it; it must not be chosen for an
        // HLG HEVC title on an SDR client when only PQ was validated.
        var hlg = new PlaybackSource { VideoCodec = "hevc", PixelFormat = "yuv420p10le", ColorTransfer = "arib-std-b67", Hdr = HdrFormat.Hlg };
        var caps = new PlaybackCapabilities
        {
            H264Encoder = PlaybackEncoders.VideoToolboxH264,
            ToneMappers = [new ToneMapperSupport(ToneMapper.VideoToolbox, true, [PlaybackEncoders.VideoToolboxH264], Hlg: false), new ToneMapperSupport(ToneMapper.Zscale, true, [], Hlg: true)],
        };
        PlaybackDecider.ChooseToneMapper(hlg, caps, burnIn: false, dolbyVisionProfile5: false)!.Value.Mapper.Should().Be(ToneMapper.Zscale);
        PlaybackDecider.ChooseToneMapper(hlg with { ColorTransfer = "smpte2084", Hdr = HdrFormat.Hdr10 }, caps, burnIn: false, dolbyVisionProfile5: false)!.Value.Mapper
            .Should().Be(ToneMapper.VideoToolbox, "PQ through scale_vt is correct");
        PlaybackDecider.ChooseToneMapper(hlg, caps with { ToneMappers = [caps.ToneMappers![0]] }, burnIn: false, dolbyVisionProfile5: false).Should().BeNull(
            "no mapper validated for HLG: hdr_tonemap_unavailable rather than a dark picture");
        new PlaybackCapabilities { H264Encoder = PlaybackEncoders.Libx264, ZscaleToneMap = true }.UsableToneMappers.Single().Hlg.Should().BeTrue();
    }
}
