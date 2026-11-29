using FluentAssertions;
using Snacks.MediaServer.Playback.Decisions;
using Snacks.MediaServer.Playback.Encoders;
using Snacks.MediaServer.Playback.Ffmpeg;
using Snacks.MediaServer.Playback.Keyframes;
using Snacks.MediaServer.Playback.Planning;
using Snacks.MediaServer.Playback.Playlists;
using Snacks.MediaServer.Realtime;
using Snacks.MediaServer.Realtime.Node;
using Snacks.Models;
using Snacks.Services;
using Snacks.Tests.MediaServer.Realtime;
using Xunit;

namespace Snacks.Tests.MediaServer.Playback;

/// <summary>
///     The GPU vendors' playback encoders (NVENC, Quick Sync, VAAPI, AMF). This Mac has none of that
///     hardware, so the argv of each is pinned here and checked against what the Docker image's jellyfin-ffmpeg 7.1.4-3 accepts
///     (its <c>ffmpeg -h encoder=…</c>, <see cref="Jellyfin"/>); the device init is the transcoder's own; and each encoder is
///     offered only after its self-test passed (fail closed to libx264), on the master and on nodes alike.
/// </summary>
public sealed class GpuPlaybackEncoderTests
{
    /******************************************************************
     *  jellyfin-ffmpeg 7.1.4-3 (noble, amd64): what -h encoder=… lists
     ******************************************************************/

    /// <summary> One encoder's <c>-h encoder=</c> output: pixel formats, private option names, enum values of the options used. </summary>
    private sealed record EncoderHelp(string PixelFormats, string Options, Dictionary<string, string> Values);

    /// <summary>
    ///     Extracted from <c>ffmpeg -hide_banner -h encoder=&lt;name&gt;</c> of jellyfin-ffmpeg7 7.1.4-3-noble (the Dockerfile's pin), run in
    ///     a linux/amd64 container on 2026-11-05.
    /// </summary>
    private static readonly Dictionary<string, EncoderHelp> Jellyfin = new()
    {
        ["h264_nvenc"] = new(
            PixelFormats: "yuv420p nv12 p010le yuv444p p016le yuv444p16le bgr0 bgra rgb0 rgba x2rgb10le x2bgr10le gbrp gbrp16le cuda",
            Options: "2pass a53cc aq-strength aud b_adapt b_ref_mode bluray-compat cbr coder constrained-encoding cq delay dpb_size extra_sei forced-idr gpu init_qpB init_qpI init_qpP intra-refresh ldkfs level max_slice_size multipass no-scenecut nonref_p preset profile qp qp_cb_offset qp_cr_offset rc rc-lookahead rgb_mode single-slice-intra-refresh spatial-aq spatial_aq strict_gop surfaces temporal-aq temporal_aq tune udu_sei weighted_pred zerolatency",
            Values: new Dictionary<string, string>
            {
                ["preset"] = "default slow medium fast hp hq bd ll llhq llhp lossless losslesshp p1 p2 p3 p4 p5 p6 p7",
                ["profile"] = "baseline main high high444p",
                ["level"] = "auto 1 1.0 1b 1.0b 1.1 1.2 1.3 2 2.0 2.1 2.2 3 3.0 3.1 3.2 4 4.0 4.1 4.2 5 5.0 5.1 5.2 6.0 6.1 6.2",
                ["rc"] = "constqp vbr cbr vbr_minqp ll_2pass_quality ll_2pass_size vbr_2pass cbr_ld_hq cbr_hq vbr_hq",
            }),
        ["hevc_nvenc"] = new(
            PixelFormats: "yuv420p nv12 p010le yuv444p p016le yuv444p16le bgr0 bgra rgb0 rgba x2rgb10le x2bgr10le gbrp gbrp16le cuda",
            Options: "2pass a53cc aq-strength aud b_ref_mode bluray-compat cbr constrained-encoding cq delay dpb_size extra_sei forced-idr gpu init_qpB init_qpI init_qpP intra-refresh ldkfs level max_slice_size multipass no-scenecut nonref_p preset profile qp qp_cb_offset qp_cr_offset rc rc-lookahead rgb_mode s12m_tc single-slice-intra-refresh spatial-aq spatial_aq strict_gop surfaces temporal-aq temporal_aq tier tune udu_sei weighted_pred zerolatency",
            Values: new Dictionary<string, string>
            {
                ["preset"] = "default slow medium fast hp hq bd ll llhq llhp lossless losslesshp p1 p2 p3 p4 p5 p6 p7",
                ["profile"] = "main main10 rext",
                ["level"] = "auto 1 1.0 2 2.0 2.1 3 3.0 3.1 4 4.0 4.1 5 5.0 5.1 5.2 6 6.0 6.1 6.2",
                ["rc"] = "constqp vbr cbr vbr_minqp ll_2pass_quality ll_2pass_size vbr_2pass cbr_ld_hq cbr_hq vbr_hq",
            }),
        ["h264_qsv"] = new(
            PixelFormats: "nv12 qsv",
            Options: "a53cc adaptive_b adaptive_i async_depth aud avbr_accuracy avbr_convergence b_strategy bitrate_limit cavlc dblk_idc extbrc forced_idr idr_interval int_ref_cycle_dist int_ref_cycle_size int_ref_qp_delta int_ref_type look_ahead look_ahead_depth look_ahead_downsampling low_delay_brc low_power max_dec_frame_buffering max_frame_size max_frame_size_i max_frame_size_p max_qp_b max_qp_i max_qp_p max_slice_size mbbrc min_qp_b min_qp_i min_qp_p p_strategy pic_timing_sei preset profile qsv_params rdo recovery_point_sei repeat_pps scenario single_sei_nal_unit skip_frame",
            Values: new Dictionary<string, string>
            {
                ["preset"] = "veryfast faster fast medium slow slower veryslow",
                ["profile"] = "unknown baseline main high",
            }),
        ["hevc_qsv"] = new(
            PixelFormats: "nv12 p010le p012le yuyv422 y210le qsv bgra x2rgb10le vuyx xv30le",
            Options: "adaptive_b adaptive_i async_depth aud avbr_accuracy avbr_convergence b_strategy dblk_idc extbrc forced_idr gpb idr_interval int_ref_cycle_dist int_ref_cycle_size int_ref_qp_delta int_ref_type load_plugin load_plugins look_ahead_depth low_delay_brc low_power main10sp max_frame_size max_frame_size_i max_frame_size_p max_qp_b max_qp_i max_qp_p max_slice_size mbbrc min_qp_b min_qp_i min_qp_p p_strategy pic_timing_sei preset profile qsv_params rdo recovery_point_sei scenario skip_frame tier tile_cols tile_rows transform_skip",
            Values: new Dictionary<string, string>
            {
                ["preset"] = "veryfast faster fast medium slow slower veryslow",
                ["profile"] = "unknown main main10 mainsp rext scc",
            }),
        ["h264_vaapi"] = new(
            PixelFormats: "vaapi",
            Options: "async_depth aud b_depth blbrc coder idr_interval level low_power max_frame_size profile qp quality rc_mode sei",
            Values: new Dictionary<string, string>
            {
                ["profile"] = "constrained_baseline main high high10",
                ["level"] = "1 1.1 1.2 1.3 2 2.1 2.2 3 3.1 3.2 4 4.1 4.2 5 5.1 5.2 6 6.1 6.2",
                ["rc_mode"] = "auto CQP CBR VBR ICQ QVBR AVBR",
            }),
        ["hevc_vaapi"] = new(
            PixelFormats: "vaapi",
            Options: "async_depth aud b_depth blbrc idr_interval level low_power max_frame_size profile qp rc_mode sei tier tiles",
            Values: new Dictionary<string, string>
            {
                ["profile"] = "main main10 rext",
                ["level"] = "1 2 2.1 3 3.1 4 4.1 5 5.1 5.2 6 6.1 6.2",
                ["rc_mode"] = "auto CQP CBR VBR ICQ QVBR AVBR",
            }),
        ["h264_amf"] = new(
            PixelFormats: "nv12 yuv420p bgra bgr0",
            Options: "async_depth aud bf bf_delta_qp bf_ref bf_ref_delta_qp coder enforce_hrd filler_data forced_idr frame_skipping header_spacing high_motion_quality_boost_enable intra_refresh_mb latency level log_to_dbg max_au_size max_b_frames me_half_pel me_quarter_pel pa_activity_type pa_adaptive_mini_gop pa_caq_strength pa_frame_sad_enable pa_high_motion_quality_boost_mode pa_initial_qp_after_scene_change pa_lookahead_buffer_depth pa_ltr_enable pa_max_qp_before_force_skip pa_paq_mode pa_scene_change_detection_enable pa_scene_change_detection_sensitivity pa_static_scene_detection_enable pa_static_scene_detection_sensitivity pa_taq_mode preanalysis preencode preset profile qp_b qp_i qp_p quality qvbr_quality_level rc usage vbaq",
            Values: new Dictionary<string, string>
            {
                ["preset"] = "balanced speed quality",
                ["profile"] = "main high constrained_baseline constrained_high",
                ["level"] = "auto 1.0 1.1 1.2 1.3 2.0 2.1 2.2 3.0 3.1 3.2 4.0 4.1 4.2 5.0 5.1 5.2 6.0 6.1 6.2",
                ["rc"] = "cqp cbr vbr_peak vbr_latency qvbr hqvbr hqcbr",
                ["usage"] = "transcoding ultralowlatency lowlatency webcam high_quality lowlatency_high_quality",
                ["quality"] = "balanced speed quality",
            }),
        ["hevc_amf"] = new(
            PixelFormats: "nv12 yuv420p p010le bgra bgr0",
            Options: "async_depth aud enforce_hrd filler_data forced_idr gops_per_idr header_insertion_mode high_motion_quality_boost_enable latency level log_to_dbg max_au_size max_qp_i max_qp_p me_half_pel me_quarter_pel min_qp_i min_qp_p pa_activity_type pa_caq_strength pa_frame_sad_enable pa_high_motion_quality_boost_mode pa_initial_qp_after_scene_change pa_lookahead_buffer_depth pa_ltr_enable pa_max_qp_before_force_skip pa_paq_mode pa_scene_change_detection_enable pa_scene_change_detection_sensitivity pa_static_scene_detection_enable pa_static_scene_detection_sensitivity pa_taq_mode preanalysis preencode preset profile profile_tier qp_i qp_p quality qvbr_quality_level rc skip_frame usage vbaq",
            Values: new Dictionary<string, string>
            {
                ["preset"] = "quality balanced speed",
                ["profile"] = "main main10",
                ["level"] = "auto 1.0 2.0 2.1 3.0 3.1 4.0 4.1 5.0 5.1 5.2 6.0 6.1 6.2",
                ["rc"] = "cqp cbr vbr_peak vbr_latency qvbr hqvbr hqcbr",
                ["usage"] = "transcoding ultralowlatency lowlatency webcam high_quality lowlatency_high_quality",
                ["quality"] = "quality balanced speed",
            }),
    };

    /// <summary> Options every encoder takes from libavcodec's generic table (not in its private list). </summary>
    private static readonly HashSet<string> Generic = ["c:v", "b:v", "maxrate", "bufsize", "g", "bf", "tag:v"];

    private static readonly PlaybackInput Input = new(new SourceVersion(5, 100, 200), "/media/Movies/Synthetic Title (2024)/Synthetic Title (2024).mkv");

    private static SegmentPlan Plan() => new()
    {
        Mode = SegmentPlanMode.Fixed, Duration = 12, Boundaries = [0, 4, 8], KeyframeAt = [0, 4, 8], ChunkStart = [true, true, true], CopyIndex = [0, 1, 2], FrameRate = 24,
    };

    private static VideoTranscodeSpec Rung(string encoder, bool hdr = false) => new()
    {
        Encoder = encoder, Width = 1280, Height = 720, Bitrate = 4_000_000, Level = "4.0",
        Range = hdr ? VideoRange.Pq : VideoRange.Sdr,
        ColorPrimaries = hdr ? "bt2020" : "bt709", ColorTransfer = hdr ? "smpte2084" : "bt709", ColorSpace = hdr ? "bt2020nc" : "bt709",
    };

    private static readonly PlaybackEncoderDevice Intel = new("intel", "/dev/dri/renderD129", false);

    /// <summary> The encoder part of an argv: from <c>-c:v</c> up to <c>-force_key_frames</c>. </summary>
    private static List<string> EncoderPart(IReadOnlyList<string> argv)
    {
        var from = argv.ToList().IndexOf("-c:v");
        var to = argv.ToList().IndexOf("-force_key_frames");
        return argv.Skip(from).Take(to - from).ToList();
    }

    public static TheoryData<string, bool, string> Vendors => new()
    {
        { PlaybackEncoders.NvencH264, false, "-c:v h264_nvenc -preset fast -profile:v high -level:v 4.0 -rc vbr -spatial_aq 1 -b:v 4000k -maxrate 4400k -bufsize 4000k -g 600 -bf 0 -forced-idr 1 -no-scenecut 1" },
        { PlaybackEncoders.NvencHevc, false, "-c:v hevc_nvenc -preset fast -profile:v main -level:v 4.0 -tag:v hvc1 -rc vbr -spatial_aq 1 -b:v 4000k -maxrate 4400k -bufsize 4000k -g 600 -bf 0 -forced-idr 1 -no-scenecut 1" },
        { PlaybackEncoders.NvencHevc, true,  "-c:v hevc_nvenc -preset fast -profile:v main10 -level:v 4.0 -tag:v hvc1 -rc vbr -spatial_aq 1 -b:v 4000k -maxrate 4400k -bufsize 4000k -g 600 -bf 0 -forced-idr 1 -no-scenecut 1" },
        { PlaybackEncoders.QsvH264,   false, "-c:v h264_qsv -preset veryfast -profile:v high -b:v 4000k -maxrate 4400k -bufsize 4000k -g 600 -bf 0 -forced_idr 1 -adaptive_i 0 -adaptive_b 0" },
        { PlaybackEncoders.QsvHevc,   false, "-c:v hevc_qsv -preset veryfast -profile:v main -tag:v hvc1 -b:v 4000k -maxrate 4400k -bufsize 4000k -g 600 -bf 0 -forced_idr 1 -adaptive_i 0 -adaptive_b 0" },
        { PlaybackEncoders.QsvHevc,   true,  "-c:v hevc_qsv -preset veryfast -profile:v main10 -tag:v hvc1 -b:v 4000k -maxrate 4400k -bufsize 4000k -g 600 -bf 0 -forced_idr 1 -adaptive_i 0 -adaptive_b 0" },
        { PlaybackEncoders.VaapiH264, false, "-c:v h264_vaapi -profile:v high -level:v 4 -rc_mode VBR -b:v 4000k -maxrate 4400k -bufsize 4000k -g 600 -bf 0" },
        { PlaybackEncoders.VaapiHevc, false, "-c:v hevc_vaapi -profile:v main -level:v 4 -tag:v hvc1 -rc_mode VBR -b:v 4000k -maxrate 4400k -bufsize 4000k -g 600 -bf 0" },
        { PlaybackEncoders.VaapiHevc, true,  "-c:v hevc_vaapi -profile:v main10 -level:v 4 -tag:v hvc1 -rc_mode VBR -b:v 4000k -maxrate 4400k -bufsize 4000k -g 600 -bf 0" },
        { PlaybackEncoders.AmfH264,   false, "-c:v h264_amf -usage transcoding -quality speed -profile:v high -level:v 4.0 -rc vbr_peak -enforce_hrd 1 -b:v 4000k -maxrate 4400k -bufsize 4000k -g 600 -bf 0 -forced_idr 1" },
        { PlaybackEncoders.AmfHevc,   false, "-c:v hevc_amf -usage transcoding -quality speed -profile:v main -level:v 4.0 -tag:v hvc1 -rc vbr_peak -enforce_hrd 1 -b:v 4000k -maxrate 4400k -bufsize 4000k -g 600 -bf 0 -forced_idr 1" },
        { PlaybackEncoders.AmfHevc,   true,  "-c:v hevc_amf -usage transcoding -quality speed -profile:v main10 -level:v 4.0 -tag:v hvc1 -rc vbr_peak -enforce_hrd 1 -b:v 4000k -maxrate 4400k -bufsize 4000k -g 600 -bf 0 -forced_idr 1" },
    };

    /******************************************************************
     *  Argv
     ******************************************************************/

    [Theory]
    [MemberData(nameof(Vendors))]
    public void Each_vendors_rung_has_the_playback_invariants_and_only_options_jellyfin_ffmpeg_accepts(string encoder, bool hdr, string expected)
    {
        var chunk = FfmpegPlaybackArgs.TranscodeChunk(Input, Plan(), 1, 1, Rung(encoder, hdr), encoderDevice: Intel).Arguments.Arguments;
        var part = EncoderPart(chunk);
        part.Should().Equal(expected.Split(' '));
        // The self-test and benchmark encode with exactly the same options.
        EncoderPart(FfmpegPlaybackArgs.SelfTestRun(Rung(encoder, hdr), PlaybackEncoderRegistry.SelfTestPlan(), 0, encoderDevice: Intel).Arguments.Arguments).Should().Equal(part);

        // Every option is one this encoder lists (or libavcodec's generic one), every named value one it accepts.
        var help = Jellyfin[encoder];
        var names = help.Options.Split(' ').ToHashSet(StringComparer.Ordinal);
        for (var i = 0; i < part.Count; i += 2)
        {
            var option = part[i].TrimStart('-');
            var name = option.Replace(":v", "", StringComparison.Ordinal);
            if (Generic.Contains(option)) continue;
            names.Should().Contain(name, $"{encoder} must list -{name}");
            if (help.Values.TryGetValue(name, out var values)) values.Split(' ').Should().Contain(part[i + 1], $"{encoder} -{name}");
        }
        // The frames it gets are a pixel format it lists (VAAPI: uploaded to vaapi surfaces).
        var graph = chunk[chunk.ToList().IndexOf("-vf") + 1];
        var format = graph.Split(',').Last(f => f.StartsWith("format=", StringComparison.Ordinal))["format=".Length..].Split('|')[^1];
        help.PixelFormats.Split(' ').Should().Contain(format);
        // Playback invariants: forced IDRs on every boundary, a fixed 600-frame GOP, no B-frames, a VBV of 1.1x / 1x the target.
        chunk[chunk.ToList().IndexOf("-force_key_frames") + 1].Should().Be("3.9995,7.9995");
        part.Should().ContainInOrder("-g", "600").And.ContainInOrder("-bf", "0").And.ContainInOrder("-maxrate", "4400k").And.ContainInOrder("-bufsize", "4000k");
    }

    [Fact]
    public void Vaapi_and_quick_sync_open_their_device_exactly_as_the_transcoders_software_decode_init()
    {
        static IEnumerable<string> Flat(IReadOnlyList<(string Option, string Value)> pairs) => pairs.SelectMany(p => new[] { p.Option, p.Value });
        static IEnumerable<string> Transcoder(string flags) => flags.Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(t => t != "-y");

        var amd = new PlaybackEncoderDevice("amd", "/dev/dri/renderD128", false);
        Flat(FfmpegPlaybackArgs.EncoderDeviceOptions(PlaybackEncoders.VaapiH264, amd))
            .Should().Equal(Transcoder(TranscodingService.GetInitFlags("amd", "/dev/dri/renderD128", isWindows: false, linuxIntelQsv: false, hwDecode: false)))
            .And.Equal("-init_hw_device", "vaapi=hw:/dev/dri/renderD128", "-filter_hw_device", "hw");
        Flat(FfmpegPlaybackArgs.EncoderDeviceOptions(PlaybackEncoders.VaapiHevc, Intel))
            .Should().Equal(Transcoder(TranscodingService.GetInitFlags("intel", "/dev/dri/renderD129", isWindows: false, linuxIntelQsv: false, hwDecode: false)));
        Flat(FfmpegPlaybackArgs.EncoderDeviceOptions(PlaybackEncoders.QsvH264, Intel))
            .Should().Equal(Transcoder(TranscodingService.GetInitFlags("intel", "/dev/dri/renderD129", isWindows: false, linuxIntelQsv: true, hwDecode: false)))
            .And.Equal("-init_hw_device", "vaapi=va:/dev/dri/renderD129", "-init_hw_device", "qsv=hw@va", "-filter_hw_device", "hw");
        Flat(FfmpegPlaybackArgs.EncoderDeviceOptions(PlaybackEncoders.QsvHevc, new PlaybackEncoderDevice("intel", null, Windows: true)))
            .Should().Equal("-init_hw_device", "qsv=hw", "-filter_hw_device", "hw");
        // NVENC and AMF open their own device and decode nothing on the GPU (every chunk runs a software graph).
        foreach (var encoder in new[] { PlaybackEncoders.NvencH264, PlaybackEncoders.NvencHevc, PlaybackEncoders.AmfH264, PlaybackEncoders.AmfHevc, PlaybackEncoders.Libx264, PlaybackEncoders.VideoToolboxH264 })
            FfmpegPlaybackArgs.EncoderDeviceOptions(encoder, Intel).Should().BeEmpty();

        // The device options come before the input; no -hwaccel anywhere.
        var argv = FfmpegPlaybackArgs.TranscodeChunk(Input, Plan(), 1, 1, Rung(PlaybackEncoders.VaapiH264), encoderDevice: Intel).Arguments.Arguments.ToList();
        argv.IndexOf("-init_hw_device").Should().BeLessThan(argv.IndexOf("-i"));
        argv.Should().NotContain("-hwaccel");
        FfmpegPlaybackArgs.TranscodeChunk(Input, Plan(), 1, 1, Rung(PlaybackEncoders.NvencH264)).Arguments.Arguments.Should().NotContain("-hwaccel").And.NotContain("-init_hw_device");
    }

    [Fact]
    public void A_vaapi_rung_uploads_with_the_transcoders_terminator_and_quick_sync_takes_nv12()
    {
        // The transcoder's terminator after software filters (SW decode + VAAPI encode).
        VideoFilterBuilder.Emit(null, false, "scale=1280:720", useVaapi: true, canHwDecode: false, vaapiFormat: "nv12").Should().EndWith(",format=nv12|vaapi,hwupload ");
        VideoFilterBuilder.Emit(null, false, "scale=1280:720", useVaapi: true, canHwDecode: false, vaapiFormat: "p010").Should().EndWith(",format=p010|vaapi,hwupload ");
        FfmpegPlaybackArgs.VideoFilter(Rung(PlaybackEncoders.VaapiH264)).Should().EndWith(",setsar=1,format=nv12|vaapi,hwupload");
        FfmpegPlaybackArgs.VideoFilter(Rung(PlaybackEncoders.VaapiHevc, hdr: true)).Should().EndWith(",setsar=1,format=p010|vaapi,hwupload");
        FfmpegPlaybackArgs.VideoFilter(Rung(PlaybackEncoders.QsvH264)).Should().EndWith(",setsar=1,format=nv12");
        FfmpegPlaybackArgs.VideoFilter(Rung(PlaybackEncoders.QsvHevc, hdr: true)).Should().EndWith(",setsar=1,format=p010le");
        FfmpegPlaybackArgs.VideoFilter(Rung(PlaybackEncoders.NvencH264)).Should().EndWith(",setsar=1").And.Contain("format=yuv420p");
        // libx264 and VideoToolbox rungs are byte-for-byte what they were.
        FfmpegPlaybackArgs.VideoFilter(Rung(PlaybackEncoders.Libx264)).Should().Be("scale=1280:720:flags=bicubic:out_range=tv,format=yuv420p,setparams=range=tv:color_primaries=bt709:color_trc=bt709:colorspace=bt709,setsar=1");
        // A burn-in graph hands the encoder the same frames.
        var burn = Rung(PlaybackEncoders.VaapiH264) with { BurnIn = new BurnInSubtitle { Id = "e3", StreamIndex = 3 } };
        FfmpegPlaybackArgs.BurnInGraph(burn).Should().EndWith(",setsar=1,format=nv12|vaapi,hwupload[o]");
    }

    [Fact]
    public void A_gpu_tone_mapper_that_owns_the_filter_device_never_pairs_with_vaapi_or_quick_sync()
    {
        ToneMappers.PairsWith(ToneMapper.OpenCl, PlaybackEncoders.VaapiH264).Should().BeFalse();
        ToneMappers.PairsWith(ToneMapper.Libplacebo, PlaybackEncoders.QsvH264).Should().BeFalse();
        ToneMappers.PairsWith(ToneMapper.Qsv, PlaybackEncoders.VaapiHevc).Should().BeFalse();
        ToneMappers.PairsWith(ToneMapper.Qsv, PlaybackEncoders.QsvH264).Should().BeTrue();
        ToneMappers.PairsWith(ToneMapper.Tonemapx, PlaybackEncoders.VaapiH264).Should().BeTrue();
        ToneMappers.PairsWith(ToneMapper.OpenCl, PlaybackEncoders.NvencH264).Should().BeTrue();
        new ToneMapperSupport(ToneMapper.OpenCl, true, []).Serves(PlaybackEncoders.VaapiH264, burnIn: false).Should().BeFalse();
        new ToneMapperSupport(ToneMapper.OpenCl, true, []).Serves(PlaybackEncoders.Libx264, burnIn: false).Should().BeTrue();

        var mapped = Rung(PlaybackEncoders.VaapiH264) with { ToneMapper = ToneMapper.OpenCl };
        var act = () => FfmpegPlaybackArgs.TranscodeChunk(Input, Plan(), 1, 1, mapped, encoderDevice: Intel);
        act.Should().Throw<ArgumentException>();
        // The Quick Sync mapper's device serves the Quick Sync encoder: one device, no second filter device.
        var qsv = FfmpegPlaybackArgs.TranscodeChunk(Input, Plan(), 1, 1, Rung(PlaybackEncoders.QsvH264) with { ToneMapper = ToneMapper.Qsv }, encoderDevice: Intel).Arguments.Arguments;
        qsv.Count(a => a == "-filter_hw_device").Should().Be(1);
        qsv.Should().ContainInOrder("-init_hw_device", "qsv=qs", "-filter_hw_device", "qs");
    }

    [Fact]
    public void Every_vendor_has_its_own_signature_and_one_admission_device_per_gpu()
    {
        PlaybackEncoders.GpuVendors.Select(FfmpegPlaybackArgs.EncoderOptions).Should().OnlyHaveUniqueItems().And.NotContain("");
        PlaybackEncoderRegistry.DeviceOf(PlaybackEncoders.NvencH264).Should().Be("nvidia").And.Be(PlaybackEncoderRegistry.DeviceOf(PlaybackEncoders.NvencHevc));
        PlaybackEncoderRegistry.DeviceOf(PlaybackEncoders.QsvHevc).Should().Be("intel");
        PlaybackEncoderRegistry.DeviceOf(PlaybackEncoders.AmfH264).Should().Be("amd");
        PlaybackEncoderRegistry.DeviceOf(PlaybackEncoders.VaapiHevc).Should().Be("vaapi");
        PlaybackEncoderRegistry.DeviceOf(PlaybackEncoders.VideoToolboxHevc).Should().Be("videotoolbox");
        PlaybackEncoderRegistry.DeviceOf(PlaybackEncoders.Libx264).Should().Be("cpu");
        PlaybackEncoders.GpuVendors.Should().OnlyContain(e => PlaybackEncoders.RequiresSelfTest(e) && PlaybackEncoders.IsKnown(e));
        PlaybackEncoders.RequiresSelfTest(PlaybackEncoders.VideoToolboxH264).Should().BeFalse();
        PlaybackEncoders.RequiresSelfTest(PlaybackEncoders.Libx264).Should().BeFalse();
    }

    /******************************************************************
     *  Detection → candidates
     ******************************************************************/

    [Fact]
    public void The_probe_takes_the_transcoders_detected_gpu_encoders_nvidia_first_then_intel_then_amd()
    {
        var build = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "libx264", "h264_nvenc", "hevc_nvenc", "h264_qsv", "hevc_qsv", "h264_vaapi", "hevc_vaapi", "h264_amf" };
        HardwareDevice Device(string id, string? path, params string[] encoders) => new() { DeviceId = id, IsHardware = true, DevicePath = path, Encoders = [.. encoders] };
        var cpu = new HardwareDevice { DeviceId = "cpu", IsHardware = true, Encoders = ["libx264"] };

        var hybrid = PlaybackCapabilityProbe.GpuEncoders([cpu, Device("intel", "/dev/dri/renderD128", "h264_qsv", "hevc_qsv"), Device("nvidia", null, "h264_nvenc", "hevc_nvenc", "av1_nvenc")], build, windows: false);
        hybrid.H264.Should().Be("h264_nvenc");
        hybrid.Hevc.Should().Be("hevc_nvenc");
        hybrid.Devices["h264_nvenc"].Should().Be(new PlaybackEncoderDevice("nvidia", null, false));

        var amd = PlaybackCapabilityProbe.GpuEncoders([Device("amd", "/dev/dri/renderD129", "h264_vaapi", "hevc_vaapi"), cpu], build, windows: false);
        (amd.H264, amd.Hevc).Should().Be(("h264_vaapi", "hevc_vaapi"));
        amd.Devices["hevc_vaapi"].Should().Be(new PlaybackEncoderDevice("amd", "/dev/dri/renderD129", false));

        // An H.264-only NVIDIA part leaves HEVC to the next device; an encoder this build lacks is never chosen.
        var split = PlaybackCapabilityProbe.GpuEncoders([Device("nvidia", null, "h264_nvenc"), Device("amd", null, "h264_amf", "hevc_amf")], build, windows: true);
        (split.H264, split.Hevc).Should().Be(("h264_nvenc", (string?)null));
        // No GPU (or detection not finished): no candidate, libx264 rungs as before.
        PlaybackCapabilityProbe.GpuEncoders([cpu], build, windows: false).H264.Should().BeNull();
        PlaybackCapabilityProbe.GpuEncoders([], build, windows: false).Devices.Should().BeEmpty();
    }

    /// <summary>
    ///     Detection reports one device per card (<c>nvidia:0</c>, <c>amd:0b:00.0</c>): playback picks the first card of the
    ///     preferred vendor, NVENC names that GPU when several exist so the chunk encodes on the card its slot is booked on,
    ///     and a node accepts producers whose device is a card of the encoder's family (AMD VAAPI included).
    /// </summary>
    [Fact]
    public void Playback_uses_the_first_card_of_the_vendor_and_names_it_when_several_exist()
    {
        var build = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "libx264", "h264_nvenc", "hevc_nvenc", "h264_vaapi", "hevc_vaapi" };
        var cards = new List<HardwareDevice>
        {
            new() { DeviceId = "amd:0b:00.0", Vendor = "amd", IsHardware = true, DevicePath = "/dev/dri/renderD129", Encoders = ["h264_vaapi", "hevc_vaapi"] },
            new() { DeviceId = "nvidia:0", Vendor = "nvidia", IsHardware = true, Index = 0, ExplicitIndex = true, Encoders = ["h264_nvenc", "hevc_nvenc"] },
            new() { DeviceId = "nvidia:1", Vendor = "nvidia", IsHardware = true, Index = 1, ExplicitIndex = true, Encoders = ["h264_nvenc", "hevc_nvenc"] },
        };

        var gpu = PlaybackCapabilityProbe.GpuEncoders(cards, build, windows: false);
        (gpu.H264, gpu.Hevc).Should().Be(("h264_nvenc", "hevc_nvenc"));
        gpu.Devices["h264_nvenc"].Should().Be(new PlaybackEncoderDevice("nvidia:0", null, false, 0));

        var second = FfmpegPlaybackArgs.TranscodeChunk(Input, Plan(), 1, 1, Rung(PlaybackEncoders.NvencH264),
            encoderDevice: new PlaybackEncoderDevice("nvidia:1", null, false, 1)).Arguments.Arguments.ToList();
        second[second.IndexOf("-gpu") + 1].Should().Be("1");
        FfmpegPlaybackArgs.TranscodeChunk(Input, Plan(), 1, 1, Rung(PlaybackEncoders.NvencH264),
            encoderDevice: new PlaybackEncoderDevice("nvidia:0", null, false)).Arguments.Arguments.Should().NotContain("-gpu");

        FfmpegPlaybackArgs.EncoderDeviceOptions(PlaybackEncoders.VaapiHevc, new PlaybackEncoderDevice("amd:0b:00.0", "/dev/dri/renderD129", false))
            .Should().Contain(("-init_hw_device", "vaapi=hw:/dev/dri/renderD129"));

        ClusterPlaybackProtocol.DeviceRunsEncoder("nvidia:1", "h264_nvenc").Should().BeTrue();
        ClusterPlaybackProtocol.DeviceRunsEncoder("amd:0b:00.0", "hevc_vaapi").Should().BeTrue();
        ClusterPlaybackProtocol.DeviceRunsEncoder("amd", "hevc_vaapi").Should().BeTrue();
        ClusterPlaybackProtocol.DeviceRunsEncoder("intel:00:02.0", "h264_nvenc").Should().BeFalse();
        ClusterPlaybackProtocol.DeviceRunsEncoder("cpu", "libx264").Should().BeTrue();
        ClusterPlaybackProtocol.DeviceRunsEncoder("nvidia", "libx264").Should().BeFalse();
    }

    /******************************************************************
     *  Gate: offered only once the self-test passed
     ******************************************************************/

    private static readonly PlaybackEnvironment Gpu = new(
        new PlaybackCapabilities { H264Encoder = PlaybackEncoders.NvencH264, HevcEncoder = PlaybackEncoders.NvencHevc, Overlay = true },
        "ffmpeg version synthetic-1", new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "overlay", "zscale", "tonemap" }, NodePlaybackFakes.BuildHash)
    {
        FallbackH264   = PlaybackEncoders.Libx264,
        EncoderDevices = new Dictionary<string, PlaybackEncoderDevice> { ["h264_nvenc"] = new("nvidia", null, false), ["hevc_nvenc"] = new("nvidia", null, false) },
    };

    private static EncoderSelfTest Test(string encoder, bool usable, bool reliable, string? error = null, bool transient = false)
        => new(Gpu.SignatureOf(encoder).Id, encoder, usable, reliable, true, usable ? "avc1.64001f" : null, error, DateTime.UtcNow, 100, transient);

    [Fact]
    public async Task A_gpu_vendors_encoder_is_offered_only_once_its_self_test_passed_else_rungs_use_libx264()
    {
        var root = Directory.CreateTempSubdirectory("snacks-gpu-encoder-").FullName;
        try
        {
            await using var registry = new PlaybackEncoderRegistry(new PlaybackEncoderOptions { BenchmarkWhenEnabled = false }, () => root, _ => Task.FromResult(Gpu));
            registry.UseEnvironment(Gpu);
            PlaybackCapabilities Offered() => registry.Offered(Gpu.Capabilities, Gpu.FallbackH264, startTests: false);

            // Untested: fail closed.
            Offered().Should().Match<PlaybackCapabilities>(c => c.H264Encoder == PlaybackEncoders.Libx264 && c.HevcEncoder == null);
            // Usable but its forced IDRs did not land: still libx264 (one-segment chunks would not be worth the GPU).
            registry.Record(Test(PlaybackEncoders.NvencH264, usable: true, reliable: false, "MissingSyncSample"));
            Offered().H264Encoder.Should().Be(PlaybackEncoders.Libx264);
            // Passed: the GPU.
            registry.Record(Test(PlaybackEncoders.NvencH264, usable: true, reliable: true));
            registry.Record(Test(PlaybackEncoders.NvencHevc, usable: true, reliable: true));
            Offered().Should().Match<PlaybackCapabilities>(c => c.H264Encoder == PlaybackEncoders.NvencH264 && c.HevcEncoder == PlaybackEncoders.NvencHevc);
            // Failed (a driver too old, too slow): libx264 again, no HEVC.
            registry.Record(Test(PlaybackEncoders.NvencH264, usable: false, reliable: false, "Cannot load libcuda.so.1", transient: true));
            registry.Record(Test(PlaybackEncoders.NvencHevc, usable: false, reliable: false, "0.9× realtime at 1080p"));
            Offered().Should().Match<PlaybackCapabilities>(c => c.H264Encoder == PlaybackEncoders.Libx264 && c.HevcEncoder == null);

            // VideoToolbox is offered until a self-test finds it unusable.
            var vt = NodePlaybackFakes.VideoToolbox;
            registry.Offered(vt.Capabilities, vt.FallbackH264, startTests: false).Should().BeSameAs(vt.Capabilities);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void A_gpu_vendors_self_test_fails_below_the_minimum_speed_or_without_a_speed()
    {
        var passed = Test(PlaybackEncoders.QsvH264, usable: true, reliable: true);
        PlaybackEncoderRegistry.SpeedVerdict(passed, 6.2).Should().BeSameAs(passed);
        PlaybackEncoderRegistry.SpeedVerdict(passed, PlaybackEncoderRegistry.MinimumGpuSpeed).Should().BeSameAs(passed);
        var slow = PlaybackEncoderRegistry.SpeedVerdict(passed, 0.9);
        slow.Should().Match<EncoderSelfTest>(t => !t.Usable && !t.Transient && t.Error!.Contains("0.9× realtime at 1080p"));
        PlaybackEncoderRegistry.SpeedVerdict(passed, null).Should().Match<EncoderSelfTest>(t => !t.Usable && t.Transient);
    }

    [Fact]
    public void The_software_tone_map_path_is_validated_through_libx264_on_a_gpu_host()
    {
        PlaybackEncoderRegistry.SoftwareConsumer(Gpu).Should().Be(PlaybackEncoders.Libx264);
        PlaybackEncoderRegistry.SoftwareConsumer(NodePlaybackFakes.VideoToolbox).Should().Be(PlaybackEncoders.VideoToolboxH264);
        PlaybackEncoderRegistry.SoftwareConsumer(NodePlaybackFakes.Software).Should().Be(PlaybackEncoders.Libx264);
    }

    /******************************************************************
     *  Nodes
     ******************************************************************/

    private static NodePlaybackCapabilities Advertise(PlaybackEnvironment env, IReadOnlyList<HardwareDevice> devices, ClusterConfig? config = null, params EncoderSelfTest[] tests)
        => NodePlaybackAdvertisementBuilder.Build(new NodePlaybackAdvertisementBuilder.Input(config ?? FakeClusterPlaybackHost.OpenNode(), devices, NodePlaybackStates.Ready, env, [], tests));

    [Fact]
    public void A_node_offers_libx264_beside_its_gpu_and_the_gpu_only_once_it_passed()
    {
        HardwareDevice[] devices = [new() { DeviceId = "nvidia", Encoders = ["h264_nvenc", "hevc_nvenc"] }, new() { DeviceId = "cpu", IsHardware = true }];
        NodePlaybackAdvertisementBuilder.OfferedEncoders(Gpu).Should().Equal(PlaybackEncoders.NvencH264, PlaybackEncoders.Libx264, PlaybackEncoders.NvencHevc);

        var untested = Advertise(Gpu, devices);
        untested.Encoders.Should().OnlyContain(e => !e.Usable);
        untested.Encoders.Select(e => (e.Encoder, e.DeviceId)).Should().Equal(("h264_nvenc", "nvidia"), ("libx264", "cpu"), ("hevc_nvenc", "nvidia"));
        // The consumer NVENC session limit defaults to 5 (batch and playback together); a configured one wins.
        untested.Devices.Single(d => d.DeviceId == "nvidia").MaxSessions.Should().Be(ClusterCapacityPolicy.DefaultNvidiaSessionLimit);
        untested.Devices.Single(d => d.DeviceId == "cpu").MaxSessions.Should().BeNull();
        var configured = FakeClusterPlaybackHost.OpenNode();
        configured.PlaybackDevices = new() { ["nvidia"] = new PlaybackDeviceSetting { MaxSessions = 12 } };
        Advertise(Gpu, devices, configured).Devices.Single(d => d.DeviceId == "nvidia").MaxSessions.Should().Be(12);

        var passed = Advertise(Gpu, devices, null, Test(PlaybackEncoders.NvencH264, true, true), Test(PlaybackEncoders.Libx264, true, true), Test(PlaybackEncoders.NvencHevc, true, false, "late IDR"));
        passed.Encoders.Single(e => e.Encoder == "h264_nvenc").Should().Match<NodePlaybackEncoder>(e => e.Usable && e.Error == null);
        passed.Encoders.Single(e => e.Encoder == "libx264").Usable.Should().BeTrue();
        passed.Encoders.Single(e => e.Encoder == "hevc_nvenc").Should().Match<NodePlaybackEncoder>(e => !e.Usable && e.Error == "late IDR");

        // The cluster dashboard names each device's playback encoder.
        ClusterChunkPlacement.EncoderLabel(passed, "nvidia").Should().Be("NVENC (self-test passed)");
        ClusterChunkPlacement.EncoderLabel(passed, "cpu").Should().Be("libx264 — NVENC failed its self-test: late IDR");
        ClusterChunkPlacement.EncoderLabel(untested, "nvidia").Should().BeNull();
        var vt = NodePlaybackFakes.VideoToolbox;
        var mac = Advertise(vt, [new HardwareDevice { DeviceId = "apple" }], null,
                            new EncoderSelfTest(vt.SignatureOf(PlaybackEncoders.VideoToolboxH264).Id, PlaybackEncoders.VideoToolboxH264, true, true, true, "avc1.64001f", null, DateTime.UtcNow, 9));
        ClusterChunkPlacement.EncoderLabel(mac, "apple").Should().Be("VideoToolbox");
    }

    [Fact]
    public void An_amd_gpus_vaapi_encoders_run_on_the_amd_device_and_software_mode_drops_the_gpu()
    {
        var env = Gpu with
        {
            Capabilities   = Gpu.Capabilities with { H264Encoder = PlaybackEncoders.VaapiH264, HevcEncoder = PlaybackEncoders.VaapiHevc },
            EncoderDevices = new Dictionary<string, PlaybackEncoderDevice> { ["h264_vaapi"] = new("amd", "/dev/dri/renderD128", false) },
        };
        HardwareDevice[] devices = [new() { DeviceId = "amd", Encoders = ["h264_vaapi", "hevc_vaapi"], DevicePath = "/dev/dri/renderD128" }];
        Advertise(env, devices).Encoders.Where(e => e.Encoder.EndsWith("_vaapi", StringComparison.Ordinal)).Should().OnlyContain(e => e.DeviceId == "amd");
        ClusterPlaybackProtocol.ClusterDeviceOf(PlaybackEncoders.VaapiH264, devices).Should().Be("amd");
        ClusterPlaybackProtocol.ClusterDeviceOf(PlaybackEncoders.VaapiH264, null).Should().Be("intel");

        var software = NodePlaybackEnvironment.ApplyPreference(env, ClusterConfig.PlaybackEncoderSoftware, hasLibx264: true);
        software.Capabilities.H264Encoder.Should().Be(PlaybackEncoders.Libx264);
        software.FallbackH264.Should().BeNull();
        software.EncoderDevices.Should().BeEmpty();
        NodePlaybackAdvertisementBuilder.OfferedEncoders(software).Should().Equal(PlaybackEncoders.Libx264);
    }
}
