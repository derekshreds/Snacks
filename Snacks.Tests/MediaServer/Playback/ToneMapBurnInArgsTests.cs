using FluentAssertions;
using Snacks.MediaServer.Playback.Ffmpeg;
using Snacks.MediaServer.Playback.Keyframes;
using Snacks.MediaServer.Playback.Planning;
using Xunit;

namespace Snacks.Tests.MediaServer.Playback;

/// <summary>
///     Golden argv of the tone-map and burn-in graphs: every tone mapper's chain (VideoToolbox and zscale run on this host; libplacebo,
///     OpenCL, tonemapx and QSV are argv-only here and reach a session only after the same validation run on a host that has
///     them), the hardware decode flags, the GPU-frame download, and a burn-in chunk's second input and overlay graph.
/// </summary>
public sealed class ToneMapBurnInArgsTests
{
    private static readonly PlaybackInput Input = new(new SourceVersion(5, 100, 200), "/media/Movies/Synthetic HDR (2024)/Synthetic HDR (2024).mkv");
    private const string File = "file:/media/Movies/Synthetic HDR (2024)/Synthetic HDR (2024).mkv";
    private const string Tail = "setparams=range=tv:color_primaries=bt709:color_trc=bt709:colorspace=bt709,setsar=1";

    /// <summary> A tone-mapped rung's tail: the HDR side data dropped first (no mdcv/clli on an SDR rung), then the tags. </summary>
    private const string TmTail = FfmpegPlaybackArgs.HdrSideDataDrop + "," + Tail;

    private static SegmentPlan Plan() => new()
    {
        Mode       = SegmentPlanMode.Copy,
        Duration   = 30.03,
        Boundaries = [0, 5.005, 10.01, 15.015, 20.02, 25.025],
        KeyframeAt = [0.021, 5.005, 10.01, 15.015, 20.02, 25.025],
        ChunkStart = [true, true, true, true, true, true],
        CopyIndex  = [0, 1, 2, 3, 4, 5],
    };

    private static VideoTranscodeSpec Rung(string encoder, ToneMapper mapper, BurnInSubtitle? burnIn = null) => new()
    {
        Encoder = encoder, Width = 1920, Height = 1080, Bitrate = 8_000_000, Level = PlaybackEncoders.IsHevc(encoder) ? "4.0" : "4.0", ToneMapper = mapper, BurnIn = burnIn,
    };

    private static IReadOnlyList<string> Args(PlaybackRun run) => run.Arguments.Arguments;

    [Fact]
    public void Videotoolbox_tone_mapping_decodes_on_the_gpu_and_keeps_its_frames_there_for_a_videotoolbox_encoder()
    {
        var args = Args(FfmpegPlaybackArgs.TranscodeChunk(Input, Plan(), 1, 1, Rung(PlaybackEncoders.VideoToolboxH264, ToneMapper.VideoToolbox)));
        args.Take(9).Should().Equal("-hide_banner", "-loglevel", "warning", "-nostdin", "-hwaccel", "videotoolbox", "-hwaccel_output_format", "videotoolbox_vld", "-noaccurate_seek");
        args[args.ToList().IndexOf("-i") + 1].Should().Be(File);
        args[args.ToList().IndexOf("-vf") + 1].Should().Be("scale_vt=w=1920:h=1080:color_matrix=bt709:color_primaries=bt709:color_transfer=bt709," + TmTail);
        // HEVC VideoToolbox takes the GPU frames too (its CODECS is still the predicted Main level).
        var hevc = Rung(PlaybackEncoders.VideoToolboxHevc, ToneMapper.VideoToolbox);
        Args(FfmpegPlaybackArgs.TranscodeChunk(Input, Plan(), 1, 1, hevc)).Should().Contain("scale_vt=w=1920:h=1080:color_matrix=bt709:color_primaries=bt709:color_transfer=bt709," + TmTail);
        hevc.Codec.Should().Be("hvc1.1.6.L120.B0");
        // A software encoder gets them downloaded as P010 (nv12 fails), then 8-bit.
        var x264 = Args(FfmpegPlaybackArgs.TranscodeChunk(Input, Plan(), 1, 1, Rung(PlaybackEncoders.Libx264, ToneMapper.VideoToolbox)));
        x264[x264.ToList().IndexOf("-vf") + 1].Should().Be(
            "scale_vt=w=1920:h=1080:color_matrix=bt709:color_primaries=bt709:color_transfer=bt709,hwdownload,format=p010le,format=yuv420p," + TmTail);
        // The hardware decoder applies to the source input only; an accurate start still trims first (frames on the GPU).
        var accurate = Args(FfmpegPlaybackArgs.TranscodeChunk(Input, Plan() with { OpenGopAdjusted = true }, 2, 1, Rung(PlaybackEncoders.VideoToolboxH264, ToneMapper.VideoToolbox)));
        accurate[accurate.ToList().IndexOf("-vf") + 1].Should().StartWith("trim=start=10.009500,scale_vt=");
    }

    [Fact]
    public void Every_mapper_has_its_documented_graph_and_devices()
    {
        FfmpegPlaybackArgs.ScaleAndMap(ToneMapper.None, 1280, 720).Should().Be("scale=1280:720:flags=bicubic:out_range=tv,format=yuv420p");
        FfmpegPlaybackArgs.ScaleAndMap(ToneMapper.Zscale, 1280, 720).Should().Be(
            "zscale=w=1280:h=720:f=bicubic,zscale=t=linear:npl=100,format=gbrpf32le,zscale=p=bt709,tonemap=hable:desat=0,zscale=t=bt709:m=bt709:r=tv,format=yuv420p");
        FfmpegPlaybackArgs.ScaleAndMap(ToneMapper.Libplacebo, 1280, 720).Should().Be(
            "libplacebo=w=1280:h=720:tonemapping=bt.2390:colorspace=bt709:color_primaries=bt709:color_trc=bt709:range=tv:format=yuv420p");
        FfmpegPlaybackArgs.ScaleAndMap(ToneMapper.OpenCl, 1280, 720).Should().Be(
            "scale=1280:720:flags=bicubic:out_range=tv,format=p010le,hwupload,tonemap_opencl=tonemap=hable:desat=0:t=bt709:m=bt709:p=bt709:r=tv:format=nv12,hwdownload,format=nv12,format=yuv420p");
        FfmpegPlaybackArgs.ScaleAndMap(ToneMapper.Tonemapx, 1280, 720).Should().Be(
            "scale=1280:720:flags=bicubic:out_range=tv,tonemapx=tonemap=bt2390:desat=0:t=bt709:m=bt709:p=bt709:r=tv:format=yuv420p");
        FfmpegPlaybackArgs.ScaleAndMap(ToneMapper.Qsv, 1280, 720).Should().Be(
            "format=p010le,hwupload=extra_hw_frames=16,vpp_qsv=w=1280:h=720:tonemap=1:format=nv12:out_color_matrix=bt709:out_color_primaries=bt709:out_color_transfer=bt709,hwdownload,format=nv12,format=yuv420p");

        string[] Devices(ToneMapper mapper)
        {
            var args = Args(FfmpegPlaybackArgs.TranscodeChunk(Input, Plan(), 1, 1, Rung(PlaybackEncoders.Libx264, mapper)));
            return args.Skip(4).TakeWhile(a => a != "-noaccurate_seek").ToArray();
        }
        Devices(ToneMapper.None).Should().BeEmpty();
        Devices(ToneMapper.Zscale).Should().BeEmpty();
        Devices(ToneMapper.Tonemapx).Should().BeEmpty();
        Devices(ToneMapper.Libplacebo).Should().Equal("-init_hw_device", "vulkan=vk", "-filter_hw_device", "vk");
        Devices(ToneMapper.OpenCl).Should().Equal("-init_hw_device", "opencl=ocl", "-filter_hw_device", "ocl");
        Devices(ToneMapper.Qsv).Should().Equal("-init_hw_device", "qsv=qs", "-filter_hw_device", "qs");
        Devices(ToneMapper.VideoToolbox).Should().Equal("-hwaccel", "videotoolbox", "-hwaccel_output_format", "videotoolbox_vld");

        // Every mapper names the filters it needs (capability detection checks them before validating).
        foreach (var mapper in ToneMappers.Preference) ToneMappers.RequiredFilters(mapper).Should().NotBeEmpty();
        ToneMappers.Preference.Should().Equal(ToneMapper.VideoToolbox, ToneMapper.Libplacebo, ToneMapper.OpenCl, ToneMapper.Tonemapx, ToneMapper.Qsv, ToneMapper.Zscale);
    }

    [Fact]
    public void A_burn_in_chunk_reads_its_own_sup_at_an_offset_and_overlays_it_after_the_tone_map()
    {
        var burnIn = new BurnInSubtitle { Id = "e3", StreamIndex = 3 };
        var chunk = new BurnInChunk("/cache/tmp/.mc_abc.sup.partial", 9);
        var args = Args(FfmpegPlaybackArgs.TranscodeChunk(Input, Plan(), 2, 1, Rung(PlaybackEncoders.VideoToolboxH264, ToneMapper.Zscale, burnIn), burnIn: chunk)).ToList();
        var input0 = args.IndexOf(File);
        args.Skip(input0 + 1).Take(6).Should().Equal("-itsoffset", "9.000000", "-f", "sup", "-i", "file:/cache/tmp/.mc_abc.sup.partial");
        args[args.IndexOf("-filter_complex") + 1].Should().Be(
            "[0:V:0]zscale=w=1920:h=1080:f=bicubic,zscale=t=linear:npl=100,format=gbrpf32le,zscale=p=bt709,tonemap=hable:desat=0,zscale=t=bt709:m=bt709:r=tv,format=yuv420p[v];" +
            "[1:s]scale=1920:1080:force_original_aspect_ratio=decrease[s];" +
            "[v][s]overlay=x=(W-w)/2:y=(H-h)/2:eof_action=pass:format=auto,format=yuv420p," + TmTail + "[o]");
        args.Skip(args.IndexOf("-filter_complex") + 2).Take(5).Should().Equal("-map", "[o]", "-an", "-sn", "-dn");
        args.Should().NotContain("-vf");

        // VideoToolbox frames are downloaded for the overlay; the trim of an accurate start stays first on [0:V:0].
        var vt = Args(FfmpegPlaybackArgs.TranscodeChunk(Input, Plan() with { OpenGopAdjusted = true }, 2, 1, Rung(PlaybackEncoders.VideoToolboxH264, ToneMapper.VideoToolbox, burnIn), burnIn: chunk)).ToList();
        vt[vt.IndexOf("-filter_complex") + 1].Should().StartWith(
            "[0:V:0]trim=start=10.009500,scale_vt=w=1920:h=1080:color_matrix=bt709:color_primaries=bt709:color_transfer=bt709,hwdownload,format=p010le,format=yuv420p[v];");
        // A plain SDR burn-in rung.
        var sdr = Args(FfmpegPlaybackArgs.TranscodeChunk(Input, Plan(), 2, 1, Rung(PlaybackEncoders.Libx264, ToneMapper.None, burnIn), burnIn: chunk)).ToList();
        sdr[sdr.IndexOf("-filter_complex") + 1].Should().StartWith("[0:V:0]scale=1920:1080:flags=bicubic:out_range=tv,format=yuv420p[v];[1:s]scale=1920:1080");

        // The file is required exactly for a burn-in rung.
        var refuse = () => FfmpegPlaybackArgs.TranscodeChunk(Input, Plan(), 2, 1, Rung(PlaybackEncoders.Libx264, ToneMapper.None, burnIn));
        refuse.Should().Throw<ArgumentException>();
        var stray = () => FfmpegPlaybackArgs.TranscodeChunk(Input, Plan(), 2, 1, Rung(PlaybackEncoders.Libx264, ToneMapper.None), burnIn: chunk);
        stray.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Self_tests_and_benchmarks_run_the_plain_rung()
    {
        var rung = Rung(PlaybackEncoders.VideoToolboxH264, ToneMapper.VideoToolbox, new BurnInSubtitle { Id = "e3", StreamIndex = 3 });
        var plan = Snacks.MediaServer.Playback.Encoders.PlaybackEncoderRegistry.SelfTestPlan();
        var args = Args(FfmpegPlaybackArgs.SelfTestRun(rung, plan, 0));
        args.Should().NotContain("-hwaccel").And.NotContain("-filter_complex");
        args[args.ToList().IndexOf("-vf") + 1].Should().Be("scale=1920:1080:flags=bicubic:out_range=tv,format=yuv420p," + Tail);
    }
}
