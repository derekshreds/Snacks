using System.Globalization;
using FluentAssertions;
using Snacks.MediaServer.Playback.Engine;
using Snacks.MediaServer.Playback.Extras;
using Snacks.MediaServer.Playback.Ffmpeg;
using Snacks.MediaServer.Playback.Fmp4;
using Snacks.MediaServer.Playback.Keyframes;
using Snacks.MediaServer.Playback.Planning;
using Snacks.MediaServer.Playback.Timeline;
using Snacks.Tests.Pipeline;
using Xunit;

namespace Snacks.Tests.MediaServer.Playback;

/// <summary>
///     Golden tests of the playback argv builders: exact argument order (input
///     <c>-t</c> before <c>-i</c>, <c>file:</c> inputs), invariant number formatting, and the splitter options each run
///     needs. Execution against generated media is in <see cref="BoxSplitterTests"/> and <see cref="PlaybackExecutionTests"/>.
/// </summary>
public sealed class FfmpegPlaybackArgsTests : IDisposable
{
    /// <summary> A folder for the paths of keyframe-list side files (only named in the argv; deleted with the test). </summary>
    private readonly string _work = Directory.CreateTempSubdirectory("snacks-args-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_work, recursive: true); } catch { /* best effort */ }
    }

    private static readonly PlaybackInput Input = new(new SourceVersion(5, 100, 200), "/media/Movies/Synthetic Title (2024)/Synthetic Title (2024).mkv");

    private static SegmentPlan Plan() => new()
    {
        Mode       = SegmentPlanMode.Copy,
        Duration   = 30.03,
        Boundaries = [0, 5.005, 10.01, 15.015, 20.02, 25.025],
        KeyframeAt = [0.021, 5.005, 10.01, 15.015, 20.02, 25.025],
        ChunkStart = [true, true, true, true, true, true],
        CopyIndex  = [0, 1, 2, 3, 4, 5],
    };

    private const string File = "file:/media/Movies/Synthetic Title (2024)/Synthetic Title (2024).mkv";
    private const string VideoMux = "-map_metadata -1 -map_chapters -1 -fflags +bitexact -flags:v +bitexact -avoid_negative_ts disabled -output_ts_offset 10 -video_track_timescale 90000 -movflags frag_keyframe+empty_moov+default_base_moof+frag_discont+negative_cts_offsets -f mp4";
    private const string AudioMux = "-map_metadata -1 -map_chapters -1 -fflags +bitexact -flags:a +bitexact -avoid_negative_ts disabled -output_ts_offset 10 -movflags empty_moov+default_base_moof+frag_discont+negative_cts_offsets -frag_duration 500000 -f mp4";

    private static List<string> Expect(params string[] parts) => parts.SelectMany(p => p.StartsWith("file:") || p.StartsWith("select=") || p.StartsWith("scale=") || p.StartsWith("zscale=") ? [p] : p.Split(' ')).ToList();

    [Fact]
    public void A_copy_run_seeks_one_segment_early_and_copies_with_the_recipe_mux_flags()
    {
        FfmpegPlaybackArgs.VideoCopyRun(Input, Plan(), 0, new VideoCopySpec()).Arguments.Arguments.Should().Equal(Expect(
            "-hide_banner -loglevel warning -nostdin -noaccurate_seek -seek_timestamp 1 -ss 0.000000 -copyts -i", File,
            "-map 0:V:0 -c:v copy", VideoMux, "pipe:1"));
        var run = FfmpegPlaybackArgs.VideoCopyRun(Input, Plan(), 3, new VideoCopySpec { TagHvc1 = true, StripDolbyVisionRpu = true });
        run.Arguments.Arguments.Should().Equal(Expect(
            "-hide_banner -loglevel warning -nostdin -noaccurate_seek -seek_timestamp 1 -ss 10.145000 -copyts -i", File,
            "-map 0:V:0 -c:v copy -bsf:v dovi_rpu=strip=1 -tag:v hvc1", VideoMux, "pipe:1"));
        run.Splitter.Should().Match<BoxSplitterOptions>(o => o.Kind == SplitterTrackKind.Video && o.First == 3 && o.End == 6 && o.Duration == 30.03);
        run.Splitter.RunStartTimes!.Should().Equal(0.021, 5.005, 10.01, 15.015, 20.02, 25.025);
        FfmpegPlaybackArgs.VideoCopyRun(Input, Plan(), 3, new VideoCopySpec(), end: 4).Splitter.End.Should().Be(4);
    }

    [Fact]
    public void Audio_runs_copy_aac_or_encode_on_the_1024_sample_grid()
    {
        FfmpegPlaybackArgs.AudioRun(Input, Plan(), 2, new AudioRenditionSpec { StreamIndex = 1, Mode = AudioRenditionMode.Copy }).Arguments.Arguments.Should().Equal(Expect(
            "-hide_banner -loglevel warning -nostdin -noaccurate_seek -seek_timestamp 1 -ss 5.140000 -copyts -i", File,
            "-map 0:1 -vn -sn -dn -c:a copy", AudioMux, "pipe:1"));
        // The grid start = (floor(10.01 · 48000 / 1024) − 2) · 1024 = 467 · 1024 = 478208 samples = 9.962667 s.
        var aac = FfmpegPlaybackArgs.AudioRun(Input, Plan(), 2, new AudioRenditionSpec { StreamIndex = 2, Mode = AudioRenditionMode.Aac, Channels = 6, Bitrate = 384_000 });
        aac.Arguments.Arguments.Should().Equal(Expect(
            "-hide_banner -loglevel warning -nostdin -noaccurate_seek -seek_timestamp 1 -ss 9.962667 -copyts -i", File,
            "-map 0:2 -vn -sn -dn -af aresample=48000:async=1:first_pts=478208 -ac 6 -c:a aac -b:a 384k", AudioMux, "pipe:1"));
        aac.Splitter.Should().Match<BoxSplitterOptions>(o => o.Kind == SplitterTrackKind.Audio && o.AudioFrameSamples == 1024 && o.First == 2);
        FfmpegPlaybackArgs.AacGridStart(0).Should().Be(0);
        FfmpegPlaybackArgs.AacGridStart(0.05).Should().Be(0, "never before the start");
    }

    [Fact]
    public void A_transcode_chunk_reads_past_its_end_and_forces_an_idr_before_every_boundary()
    {
        var x264 = new VideoTranscodeSpec { Encoder = PlaybackEncoders.Libx264, Width = 1280, Height = 720, Bitrate = 3_556_000, Level = "3.1" };
        var run = FfmpegPlaybackArgs.TranscodeChunk(Input, Plan(), 2, 2, x264);
        run.Arguments.Arguments.Should().Equal(Expect(
            "-hide_banner -loglevel warning -nostdin -noaccurate_seek -seek_timestamp 1 -ss 10.145000 -t 10.375000 -copyts -i", File,
            "-map 0:V:0 -an -sn -dn -vf",
            "scale=1280:720:flags=bicubic:out_range=tv,format=yuv420p,setparams=range=tv:color_primaries=bt709:color_trc=bt709:colorspace=bt709,setsar=1",
            "-fps_mode passthrough -enc_time_base demux",
            "-c:v libx264 -preset veryfast -profile:v high -level:v 3.1 -b:v 3556k -maxrate 3911k -bufsize 3556k -g 600 -keyint_min 600 -sc_threshold 0 -bf 3 -forced-idr 1 -x264-params open-gop=0:scenecut=0",
            "-force_key_frames 10.0095,15.0145,20.0195", VideoMux, "pipe:1"));
        run.Splitter.Should().Match<BoxSplitterOptions>(o => o.First == 2 && o.End == 4 && o.StartTolerance == null);

        // The first chunk starts at 0 and the last reads to the end of the file.
        var first = FfmpegPlaybackArgs.TranscodeChunk(Input, Plan(), 0, 1, x264).Arguments.Arguments;
        first.Should().ContainInOrder("-ss", "0.000000", "-t", "5.505000", "-copyts", "-i");
        first.Should().ContainInOrder("-force_key_frames", "0.0000,5.0045");
        var last = FfmpegPlaybackArgs.TranscodeChunk(Input, Plan(), 4, 9, x264).Arguments.Arguments;
        last.Should().ContainInOrder("-ss", "20.155000", "-t", "10.875000");
        last.Should().ContainInOrder("-force_key_frames", "20.0195,25.0245");
    }

    [Fact]
    public void The_videotoolbox_rung_pins_its_profile_level_and_no_b_frames()
    {
        var vt = new VideoTranscodeSpec { Encoder = PlaybackEncoders.VideoToolboxH264, Width = 1920, Height = 1080, Bitrate = 8_000_000, Level = "4.0" };
        vt.Codec.Should().Be("avc1.640028");
        FfmpegPlaybackArgs.TranscodeChunk(Input, Plan(), 1, 1, vt).Arguments.Arguments.Should().ContainInOrder(Expect(
            "-c:v h264_videotoolbox -profile:v high -level:v 4.0 -b:v 8000k -maxrate 8800k -bufsize 8000k -g 600 -bf 0 -allow_sw 0 -force_key_frames 5.0045,10.0095"));
    }

    [Fact]
    public void Tone_mapping_decimation_and_anamorphic_sources_shape_the_filter()
    {
        var tone = new VideoTranscodeSpec { Encoder = PlaybackEncoders.Libx264, Width = 1920, Height = 1080, Bitrate = 8_000_000, Level = "4.0", ToneMapper = ToneMapper.Zscale };
        FfmpegPlaybackArgs.VideoFilter(tone).Should().Be(
            "zscale=w=1920:h=1080:f=bicubic,zscale=t=linear:npl=100,format=gbrpf32le,zscale=p=bt709,tonemap=hable:desat=0,zscale=t=bt709:m=bt709:r=tv,format=yuv420p," +
            FfmpegPlaybackArgs.HdrSideDataDrop + "," +                       // no mdcv/clli on an SDR rung
            "setparams=range=tv:color_primaries=bt709:color_trc=bt709:colorspace=bt709,setsar=1");
        var fast = new VideoTranscodeSpec { Encoder = PlaybackEncoders.Libx264, Width = 854, Height = 480, Bitrate = 1_581_000, Level = "3.1", FrameDecimation = 2, ColorPrimaries = "smpte170m", ColorTransfer = "smpte170m", ColorSpace = "smpte170m" };
        FfmpegPlaybackArgs.VideoFilter(fast).Should().Be(
            "select='not(mod(n\\,2))',scale=854:480:flags=bicubic:out_range=tv,format=yuv420p,setparams=range=tv:color_primaries=smpte170m:color_trc=smpte170m:colorspace=smpte170m,setsar=1");
        FfmpegPlaybackArgs.TranscodeChunk(Input, Plan(), 1, 1, fast).Splitter.StartTolerance.Should().BeApproximately(2 / 60.0 + 0.001, 1e-9);

        // Inner sub-boundaries of a two-level plan need not sit on a frame: up to one frame late, no gap.
        var sdr = new VideoTranscodeSpec { Encoder = PlaybackEncoders.Libx264, Width = 1280, Height = 720, Bitrate = 3_556_000, Level = "3.1" };
        var twoLevel = SegmentPlanner.TwoLevel(Plan(), 24000.0 / 1001);
        var first = Enumerable.Range(0, twoLevel.Count).First(n => twoLevel.ChunkStart[n]);
        FfmpegPlaybackArgs.TranscodeChunk(Input, twoLevel, first, 2, sdr).Splitter
            .Should().Match<BoxSplitterOptions>(o => o.StartTolerance == 0.11 && o.EndAtNextSyncSample);
        FfmpegPlaybackArgs.TranscodeChunk(Input, Plan(), 2, 2, sdr).Splitter.EndAtNextSyncSample.Should().BeFalse("copy-plan boundaries are source keyframes");
    }

    [Fact]
    public void Open_gop_adjusted_and_fixed_plans_seek_accurately_to_the_boundary()
    {
        var spec = new VideoTranscodeSpec { Encoder = PlaybackEncoders.Libx264, Width = 1280, Height = 720, Bitrate = 3_556_000, Level = "3.1" };
        var adjusted = Plan() with { Boundaries = [0, 4.88, 9.885, 14.89, 19.895, 24.9], OpenGopAdjusted = true };
        var run = FfmpegPlaybackArgs.TranscodeChunk(Input, adjusted, 2, 1, spec);
        // A keyframe seek at or before the boundary plus a trim of the decoded frames on their source timestamps (ffmpeg's
        // own accurate seek trims at ss + the container start under -copyts).
        // Decoding starts at the previous plan keyframe (5.005 + 0.135): a seek right at the boundary may land after it.
        run.Arguments.Arguments.Should().ContainInOrder("-noaccurate_seek", "-seek_timestamp", "1", "-ss", "5.140000", "-t", "10.250000", "-copyts", "-i");
        run.Arguments.Arguments.Should().Contain(a => a.StartsWith("trim=start=9.884500,", StringComparison.Ordinal));
        run.Arguments.Arguments.Should().ContainInOrder("-force_key_frames", "9.8845,14.8895");
        run.Splitter.RunStartTimes!.Should().Equal(null, 4.88, 9.885, 14.89, 19.895, 24.9);

        var fixedPlan = SegmentPlanner.Plan(null, 30, SegmentPlanMode.TwoLevel);
        var fixedRun = FfmpegPlaybackArgs.TranscodeChunk(Input, fixedPlan, 2, 1, spec);
        // The fixed preroll (8 s) before the boundary at 8 s.
        fixedRun.Arguments.Arguments.Should().ContainInOrder("-noaccurate_seek", "-seek_timestamp", "1", "-ss", "0.000000", "-t", "12.500000");
        fixedRun.Arguments.Arguments.Should().Contain(a => a.StartsWith("trim=start=7.999500,", StringComparison.Ordinal));
        fixedRun.Splitter.StartTolerance.Should().Be(0.11);
        fixedRun.Splitter.RunStartTimes![0].Should().BeNull("the first frame's time is unknown without an index");
        FfmpegPlaybackArgs.TranscodeChunk(Input, fixedPlan, 0, 1, spec).Arguments.Arguments.Should().NotContain(a => a.StartsWith("trim=", StringComparison.Ordinal), "segment 0 starts at the file's start");
    }

    [Fact]
    public void The_first_chunk_of_a_file_whose_timeline_starts_late_reads_only_to_its_own_end()
    {
        // Chunk 0 reads from the file's start (-ss 0) and an input -t counts from where the read lands — the file's start,
        // 600 s into this TS recording's clock — so its duration is the stop minus the origin. With the absolute stop as the
        // duration it would read the whole recording, and segment 0 would wait for the encode up to the next keyframe after
        // its end boundary (4.1 s on a 12 s-GOP TS; ≈ 1 s with the right duration).
        var rung = new VideoTranscodeSpec { Encoder = PlaybackEncoders.Libx264, Width = 320, Height = 180, Bitrate = 400_000, Level = "3.0" };
        var late = SegmentPlanner.Plan(null, 721.4, SegmentPlanMode.TwoLevel, 24, 601.4, seekBySearch: true, origin: 601.386667);
        late.Origin.Should().BeGreaterThan(600);
        FfmpegPlaybackArgs.TranscodeChunk(Input, late, 0, 1, rung).Arguments.Arguments
            .Should().ContainInOrder("-ss", "0.000000", "-t", PlaybackTimelineSeconds(late.Boundaries[1] + 0.5), "-copyts");
        FfmpegPlaybackArgs.TranscodeChunk(Input, late, 0, 3, rung).Arguments.Arguments
            .Should().ContainInOrder("-ss", "0.000000", "-t", PlaybackTimelineSeconds(late.Boundaries[3] + 0.5), "-copyts");
        // A file on its own clock (origin 0) is unchanged.
        var zero = SegmentPlanner.Plan(null, 120, SegmentPlanMode.TwoLevel, 24, 0);
        FfmpegPlaybackArgs.TranscodeChunk(Input, zero, 0, 1, rung).Arguments.Arguments
            .Should().ContainInOrder("-ss", "0.000000", "-t", PlaybackTimelineSeconds(zero.Boundaries[1] + 0.5), "-copyts");

        static string PlaybackTimelineSeconds(double t) => t.ToString("0.000000", CultureInfo.InvariantCulture);
    }

    [Fact]
    public void A_fixed_plan_without_an_index_seeks_its_preroll_early_and_checks_its_start_to_a_frame_until_the_preroll_peaks()
    {
        // A fixed plan without a keyframe index seeks a preroll before each boundary (8 s, then 16,
        // 32, 60 after late starts). While the preroll can still grow, the run's first frame may be at most 1.5 frames
        // past its boundary — later means decoding began at the keyframe after it; at 60 s the usual 0.11 s applies.
        var plan = SegmentPlanner.Plan(null, 120, SegmentPlanMode.TwoLevel, 24, 0, seekBySearch: true);
        plan.Mode.Should().Be(SegmentPlanMode.Fixed);
        plan.FrameRate.Should().Be(24);
        var rung = new VideoTranscodeSpec { Encoder = PlaybackEncoders.Libx264, Width = 320, Height = 180, Bitrate = 400_000, Level = "3.0" };
        var k = 10;
        FfmpegPlaybackArgs.PrerollSeek(plan, k).Should().BeTrue();
        string Ss(PlaybackRun run) => run.Arguments.Arguments[run.Arguments.Arguments.ToList().IndexOf("-ss") + 1];

        var first = FfmpegPlaybackArgs.TranscodeChunk(Input, plan, k, 1, rung);
        Ss(first).Should().Be(PlaybackTimelineSeconds(plan.Boundaries[k] - 8));
        // An input -t counts from the packet the seek lands on. A timestamp-searched container lands near -ss, so its
        // duration from -ss stands; one seeked through its own index lands on the keyframe at or before -ss (up to a GOP
        // earlier) and reads the preroll longer — a duration from -ss would cut the chunk's last segment short there.
        first.Arguments.Arguments.Should().ContainInOrder("-t", PlaybackTimelineSeconds(plan.Boundaries[k + 1] + 0.5 - (plan.Boundaries[k] - 8)), "-copyts");
        var unsearched = SegmentPlanner.Plan(null, 120, SegmentPlanMode.TwoLevel, 24, 0);
        unsearched.SeekBySearch.Should().BeFalse();
        FfmpegPlaybackArgs.TranscodeChunk(Input, unsearched, k, 1, rung).Arguments.Arguments
            .Should().ContainInOrder("-t", PlaybackTimelineSeconds(unsearched.Boundaries[k + 1] + 0.5 - (unsearched.Boundaries[k] - 8) + 8), "-copyts");
        // … but never more than -ss itself (it cannot land before the file's start): 40 − 32 = 8 s.
        FfmpegPlaybackArgs.TranscodeChunk(Input, unsearched, k, 1, rung, seekPreroll: 32).Arguments.Arguments
            .Should().ContainInOrder("-t", PlaybackTimelineSeconds(unsearched.Boundaries[k + 1] + 0.5 - (unsearched.Boundaries[k] - 32) + (unsearched.Boundaries[k] - 32)), "-copyts");
        first.Splitter.RunStartTolerance.Should().BeApproximately(1.5 / 24, 1e-9);
        first.Splitter.StartTolerance.Should().Be(0.11, "inner boundaries keep the late-IDR allowance");

        var deeper = FfmpegPlaybackArgs.TranscodeChunk(Input, plan, k, 1, rung, seekPreroll: 32);
        Ss(deeper).Should().Be(PlaybackTimelineSeconds(plan.Boundaries[k] - 32));
        deeper.Splitter.RunStartTolerance.Should().NotBeNull();

        var last = FfmpegPlaybackArgs.TranscodeChunk(Input, plan, k, 1, rung, seekPreroll: FfmpegPlaybackArgs.MaxSeekPreroll);
        last.Splitter.RunStartTolerance.Should().BeNull("at the longest preroll the boundary's GOP was reached");
        FfmpegPlaybackArgs.NextSeekPreroll(8).Should().Be(16);
        FfmpegPlaybackArgs.NextSeekPreroll(32).Should().Be(60);
        FfmpegPlaybackArgs.NextSeekPreroll(60).Should().BeNull();

        // Indexed fixed plans know their keyframe (no preroll, no tight check); copy and two-level plans never preroll.
        var indexed = plan with { SeekFrom = plan.Boundaries.Select(b => Math.Max(0.001, b - 3)).ToArray() };
        FfmpegPlaybackArgs.PrerollSeek(indexed, k).Should().BeFalse();
        FfmpegPlaybackArgs.TranscodeChunk(Input, indexed, k, 1, rung).Splitter.RunStartTolerance.Should().BeNull();
        FfmpegPlaybackArgs.PrerollSeek(Plan(), 3).Should().BeFalse();
        var act = () => FfmpegPlaybackArgs.TranscodeChunk(Input, plan, k, 1, rung, seekPreroll: -1);
        act.Should().Throw<ArgumentOutOfRangeException>();

        static string PlaybackTimelineSeconds(double t) => t.ToString("0.000000", CultureInfo.InvariantCulture);
    }

    [Fact]
    public void A_chunk_starting_inside_a_two_level_copy_segment_seeks_to_that_segments_keyframe_and_trims()
    {
        // Any sub-boundary may start a chunk. It decodes from the keyframe of its copy segment — not
        // from the previous sub-boundary (not a keyframe) — and trims to its own boundary.
        var index = new KeyframeIndex { FileId = 1, Size = 1, Mtime = 1, Source = KeyframeIndexSource.PacketScan, Keyframes = [0, 10, 20, 30] };
        var plan = SegmentPlanner.Plan(index, 40, SegmentPlanMode.TwoLevel, 24);
        plan.ChunkStart.Take(4).Should().Equal(true, false, false, true);
        var rung = new VideoTranscodeSpec { Encoder = PlaybackEncoders.Libx264, Width = 320, Height = 180, Bitrate = 400_000, Level = "3.0" };
        string Arg(PlaybackRun run, string name) => run.Arguments.Arguments[run.Arguments.Arguments.ToList().IndexOf(name) + 1];

        foreach (var k in new[] { 4, 5 })                                   // sub-boundaries of copy segment 1 (keyframe 10)
        {
            var run = FfmpegPlaybackArgs.TranscodeChunk(Input, plan, k, 1, rung);
            Arg(run, "-ss").Should().Be("10.135000", $"segment {k} decodes from its copy segment's keyframe");
            Arg(run, "-vf").Should().StartWith("trim=start=" + (plan.Boundaries[k] - 0.0005).ToString("0.000000", CultureInfo.InvariantCulture) + ",");
            run.Splitter.First.Should().Be(k);
        }
        var searched = plan with { SeekBySearch = true };
        Arg(FfmpegPlaybackArgs.TranscodeChunk(Input, searched, 5, 1, rung), "-ss").Should().Be("9.500000", "a searched container aims before the keyframe");
        Arg(FfmpegPlaybackArgs.TranscodeChunk(Input, plan, 1, 1, rung), "-ss").Should().Be("0.000000", "copy segment 0 decodes from the start");
        Arg(FfmpegPlaybackArgs.TranscodeChunk(Input, plan, 3, 1, rung), "-ss").Should().Be("10.135000", "a copy boundary keeps the no-preroll seek");
        FfmpegPlaybackArgs.TranscodeChunk(Input, plan, 3, 1, rung).Arguments.Arguments.Should().NotContain(a => a.StartsWith("trim=", StringComparison.Ordinal));
    }

    [Fact]
    public void The_single_demux_run_writes_video_to_stdout_and_aac_to_the_second_output()
    {
        var aac = new AudioRenditionSpec { StreamIndex = 2, Mode = AudioRenditionMode.Aac };
        var run = FfmpegPlaybackArgs.DirectStreamRun(Input, Plan(), 3, new VideoCopySpec(), aac, "file:/cache/run.fifo");
        // G = floor((10.01 − 1) · 48000 / 1024) · 1024 = 422 · 1024 = 432128.
        run.Arguments.Arguments.Should().Equal(Expect(
            "-hide_banner -loglevel warning -nostdin -y -noaccurate_seek -seek_timestamp 1 -ss 10.145000 -copyts -i", File,
            "-map 0:V:0 -c:v copy", VideoMux, "pipe:1",
            "-map 0:2 -af aresample=48000:async=1:first_pts=432128 -ac 2 -c:a aac -b:a 160k", AudioMux, "file:/cache/run.fifo"));
        run.Secondary!.Kind.Should().Be(SplitterTrackKind.Audio);
    }

    [Fact]
    public void The_single_demux_run_copies_an_aac_track_with_the_separate_copy_runs_seek()
    {
        // A Direct Stream session of an AAC source is one process — the copied track goes to the second
        // output with the same input seek the separate copy run makes, so its packets (and segments) are the same.
        var copy = new AudioRenditionSpec { StreamIndex = 2, Mode = AudioRenditionMode.Copy };
        var run = FfmpegPlaybackArgs.DirectStreamRun(Input, Plan(), 3, new VideoCopySpec(), copy, "file:/cache/run.fifo");
        run.Arguments.Arguments.Should().Equal(Expect(
            "-hide_banner -loglevel warning -nostdin -y -noaccurate_seek -seek_timestamp 1 -ss 10.145000 -copyts -i", File,
            "-map 0:V:0 -c:v copy", VideoMux, "pipe:1",
            "-map 0:2 -c:a copy", AudioMux, "file:/cache/run.fifo"));
        run.Secondary.Should().BeEquivalentTo(FfmpegPlaybackArgs.AudioRun(Input, Plan(), 3, copy).Splitter, "the splitter cuts it as the separate copy run's");
        var separate = FfmpegPlaybackArgs.AudioRun(Input, Plan(), 3, copy).Arguments.Arguments;
        separate.TakeWhile(a => a != "-i").Should().Equal(run.Arguments.Arguments.Where(a => a != "-y").TakeWhile(a => a != "-i"), "the same input seek");
    }

    [Fact]
    public void Arguments_are_invariant_inputs_absolute_and_ranges_checked()
    {
        var saved = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("fr-FR");
            var args = FfmpegPlaybackArgs.TranscodeChunk(Input, Plan(), 2, 2, new VideoTranscodeSpec { Encoder = PlaybackEncoders.Libx264, Width = 2, Height = 2, Bitrate = 300_000, Level = "3.1" }).Arguments.Arguments;
            args.Should().Contain("10.145000").And.Contain("10.0095,15.0145,20.0195").And.NotContain(a => a.Contains("10,145"));
        }
        finally
        {
            CultureInfo.CurrentCulture = saved;
        }
        var relative = () => FfmpegPlaybackArgs.VideoCopyRun(Input with { Path = "movie.mkv" }, Plan(), 0, new VideoCopySpec());
        relative.Should().Throw<ArgumentException>("inputs are absolute file: URLs only");
        PlaybackBinaries.FileUrl("/a/http:b.mkv").Should().Be("file:/a/http:b.mkv");
        var outside = () => FfmpegPlaybackArgs.VideoCopyRun(Input, Plan(), 6, new VideoCopySpec());
        outside.Should().Throw<ArgumentOutOfRangeException>();
        var twoLevel = SegmentPlanner.TwoLevel(Plan(), 25);
        var notCopy = () => FfmpegPlaybackArgs.VideoCopyRun(Input, twoLevel, 0, new VideoCopySpec());
        notCopy.Should().Throw<ArgumentException>("never mix (a) Original with (b) sub-segments");
        // NVENC, Quick Sync, VAAPI and AMF have argv (GpuPlaybackEncoderTests); any other encoder has none.
        var badEncoder = () => FfmpegPlaybackArgs.TranscodeChunk(Input, Plan(), 0, 1, new VideoTranscodeSpec { Encoder = "h264_v4l2m2m", Width = 2, Height = 2, Bitrate = 1, Level = "3.1" });
        badEncoder.Should().Throw<ArgumentException>();
    }

    private static KeyframeIndex Index(params double[] keyframes) => new()
    {
        FileId = 1, Size = 1, Mtime = 1, Source = KeyframeIndexSource.PacketScan, Keyframes = keyframes,
    };

    /// <summary> The plan of a 3700 s film with one keyframe, at 0 (fixed 4 s boundaries; each seeks from that keyframe). </summary>
    private static SegmentPlan OneKeyframe(double duration = 3700, SegmentPlannerOptions? options = null)
        => SegmentPlanner.Plan(Index(0), duration, SegmentPlanMode.Fixed, 24, options: options);

    private static string Arg(PlaybackRun run, string name) => run.Arguments.Arguments[run.Arguments.Arguments.ToList().IndexOf(name) + 1];

    private static string Seconds(double t) => t.ToString("0.000000", CultureInfo.InvariantCulture);

    /******************************************************************
     *  The forced-keyframe list
     ******************************************************************/

    public static TheoryData<string> Encoders => new()
    {
        PlaybackEncoders.Libx264, PlaybackEncoders.VideoToolboxH264, PlaybackEncoders.VideoToolboxHevc, PlaybackEncoders.NvencH264,
        PlaybackEncoders.NvencHevc, PlaybackEncoders.QsvH264, PlaybackEncoders.QsvHevc, PlaybackEncoders.VaapiH264, PlaybackEncoders.VaapiHevc,
        PlaybackEncoders.AmfH264, PlaybackEncoders.AmfHevc,
    };

    /// <summary> The length of the command line Windows' CreateProcess gets for <paramref name="args"/> (each joined by a space, quoted when it holds one). </summary>
    private static int WindowsCommandLine(string program, IEnumerable<string> args)
        => args.Prepend(program).Sum(a => a.Length + (a.Contains(' ') || a.Length == 0 ? 2 : 0) + 1) - 1;

    private static VideoTranscodeSpec EncoderSpec(string encoder) => new()
    {
        Encoder = encoder, Width = 1280, Height = 720, Bitrate = 3_000_000, Level = "3.1",
    };

    [Fact]
    public void A_fixed_plan_from_an_index_seeks_from_its_keyframe_at_0_and_reads_to_the_chunk_end()
    {
        var rung = EngineTestSupport.Rung();
        var plan = OneKeyframe();
        plan.SeekFrom.Should().NotBeNull().And.OnlyContain(s => s == 0, "the one keyframe is at 0");
        foreach (var k in new[] { 16, 100, 400, 924 })
        {
            FfmpegPlaybackArgs.PrerollSeek(plan, k).Should().BeFalse($"segment {k}: the index says where decoding starts — no preroll guess");
            FfmpegPlaybackArgs.DecodeLead(plan, k).Should().BeApproximately(plan.Boundaries[k], 1e-9);
            var end = Math.Min(k + 8, plan.Count);
            var run = FfmpegPlaybackArgs.TranscodeChunk(EngineTestSupport.Input(), plan, k, 8, rung);
            Arg(run, "-ss").Should().Be(Seconds(0), $"segment {k} decodes from the file's one keyframe");
            var stop = end < plan.Count ? plan.Boundaries[end] + PlaybackTimeline.ChunkReadPastEnd : plan.Duration + 1;
            Arg(run, "-t").Should().Be(Seconds(stop), "the read limit counts from where decoding starts, so it reaches the chunk's end");
            Arg(run, "-vf").Should().Contain("trim=start=" + Seconds(plan.Boundaries[k] - PlaybackTimeline.ForcedKeyframeLead));
            run.Splitter.RunStartTolerance.Should().BeNull("no preroll to escalate");
        }

        // A long first GOP (the next keyframe at 300 s): its boundaries decode from 0, the ones after it from 300.
        var screen = SegmentPlanner.Plan(Index(0, 300, 600), 900, SegmentPlanMode.Fixed, 24);
        var inFirst = screen.SegmentAt(200);
        Arg(FfmpegPlaybackArgs.TranscodeChunk(EngineTestSupport.Input(), screen, inFirst, 4, rung), "-ss").Should().Be(Seconds(0));
        Arg(FfmpegPlaybackArgs.TranscodeChunk(EngineTestSupport.Input(), screen, screen.SegmentAt(450), 4, rung), "-ss").Should().Be(Seconds(300.135));
        // A timestamp-searched container aims its margin before the keyframe, never before the file's start.
        var searched = screen with { SeekBySearch = true };
        Arg(FfmpegPlaybackArgs.TranscodeChunk(EngineTestSupport.Input(), searched, inFirst, 4, rung), "-ss").Should().Be(Seconds(0));
        // No index: still the preroll.
        var noIndex = SegmentPlanner.Plan(null, 900, SegmentPlanMode.Fixed, 24);
        FfmpegPlaybackArgs.PrerollSeek(noIndex, 50).Should().BeTrue();
        FfmpegPlaybackArgs.DecodeLead(noIndex, 50).Should().Be(0);
        FfmpegPlaybackArgs.DecodeLead(EngineTestSupport.CopyPlan(), 5).Should().Be(0, "a copy plan's chunks start on their keyframe");
    }

    [Theory]
    [MemberData(nameof(Encoders))]
    public void A_runs_forced_keyframes_come_from_a_file_that_holds_exactly_the_list_and_its_command_line_stays_bounded(string encoder)
    {
        // A sequential run lists one forced keyframe per remaining segment: from 64 s into a 10 h one-keyframe film, 8984 entries —
        // 99 000 characters on the command line, three times what Windows' CreateProcess takes. The list goes to a file (FFmpeg's
        // -/option: the same value, so the same keyframes, for every encoder) and the command line stays a few thousand characters.
        var spec = EncoderSpec(encoder);
        var plan = OneKeyframe(36_000);
        var file = Path.Combine(_work, ".mc_synthetic.keys");
        foreach (var k in new[] { 16, 4500, plan.Count - 2 })
        {
            var inline = FfmpegPlaybackArgs.TranscodeChunk(EngineTestSupport.Input(), plan, k, plan.Count - k, spec, decodeProgress: true);
            var filed  = FfmpegPlaybackArgs.TranscodeChunk(EngineTestSupport.Input(), plan, k, plan.Count - k, spec, decodeProgress: true, forcedKeyframesFile: file);
            var keys   = inline.Arguments.Arguments[inline.Arguments.Arguments.ToList().IndexOf("-force_key_frames") + 1];
            if (plan.Count - k + 1 > FfmpegPlaybackArgs.MaxInlineForcedKeyframes)
            {
                filed.Arguments.Arguments.Should().NotContain("-force_key_frames");
                var at = filed.Arguments.Arguments.ToList().IndexOf("-/force_key_frames");
                at.Should().BeGreaterThan(0);
                filed.Arguments.Arguments[at + 1].Should().Be(PlaybackBinaries.FileUrl(file));
                filed.SideFiles.Should().ContainSingle().Which.Should().Be(new PlaybackSideFile(file, keys), "the file holds the list exactly");
                // Everything else is the argv the list form has.
                filed.Arguments.Arguments.Where((_, i) => i != at && i != at + 1)
                     .Should().Equal(inline.Arguments.Arguments.Where((a, i) => a != "-force_key_frames" && (i == 0 || inline.Arguments.Arguments[i - 1] != "-force_key_frames")));
            }
            else filed.Arguments.Arguments.Should().Equal(inline.Arguments.Arguments, "a short list stays on the command line");
            WindowsCommandLine(@"C:\Program Files\Snacks\ffmpeg\ffmpeg.exe", filed.Arguments.Arguments).Should().BeLessThan(8_000);
        }
        // The list form of the same run does not fit.
        var listForm = FfmpegPlaybackArgs.TranscodeChunk(EngineTestSupport.Input(), plan, 16, plan.Count - 16, spec);
        WindowsCommandLine(@"C:\Program Files\Snacks\ffmpeg\ffmpeg.exe", listForm.Arguments.Arguments).Should().BeGreaterThan(32_767);
    }

    [Fact]
    public void A_nodes_chunk_and_every_ordinary_chunk_keep_their_keyframes_inline_and_carry_no_decode_tap()
    {
        // A node's chunk covers at most 64 segments (65 entries); ordinary chunks 1–9: the side file is never used for them, and an argv
        // without the tap is the plain list form.
        var spec = EngineTestSupport.Rung();
        var plan = OneKeyframe();
        var node = FfmpegPlaybackArgs.TranscodeChunk(EngineTestSupport.Input(), plan, 400, Snacks.MediaServer.Realtime.NodeChunkLimits.MaxSegmentsPerChunk, spec,
                                                     forcedKeyframesFile: Path.Combine(_work, ".mc_node.keys"));
        node.SideFiles.Should().BeEmpty();
        node.Arguments.Arguments.Should().Contain("-force_key_frames");
        node.ReportsDecodeProgress.Should().BeFalse("only a sequential run asks for the tap");
        node.Arguments.Arguments.Should().Equal(FfmpegPlaybackArgs.TranscodeChunk(EngineTestSupport.Input(), plan, 400, Snacks.MediaServer.Realtime.NodeChunkLimits.MaxSegmentsPerChunk, spec).Arguments.Arguments);
        var dense = SegmentPlanner.Plan(Index(Enumerable.Range(0, 900).Select(i => i * 2.0).ToArray()), 1800, SegmentPlanMode.Fixed, 24);
        var chunk = FfmpegPlaybackArgs.TranscodeChunk(EngineTestSupport.Input(), dense, 100, 8, spec, decodeProgress: true, forcedKeyframesFile: Path.Combine(_work, ".mc_x.keys"));
        chunk.ReportsDecodeProgress.Should().BeFalse("a 0.4 s lead has nothing to report");
        chunk.Arguments.Arguments.Should().Equal(FfmpegPlaybackArgs.TranscodeChunk(EngineTestSupport.Input(), dense, 100, 8, spec).Arguments.Arguments);
    }

    [Fact]
    public void The_decode_progress_tap_is_one_branch_before_the_trim_and_its_lines_parse()
    {
        var spec = EngineTestSupport.Rung();
        var plan = OneKeyframe();
        var run = FfmpegPlaybackArgs.TranscodeChunk(EngineTestSupport.Input(), plan, 400, 20, spec, decodeProgress: true);
        run.ReportsDecodeProgress.Should().BeTrue();
        var vf = run.Arguments.Arguments[run.Arguments.Arguments.ToList().IndexOf("-vf") + 1];
        var leadEnd = plan.Boundaries[400] - PlaybackTimeline.ForcedKeyframeLead;
        var tap = FfmpegPlaybackArgs.DecodeProgressTap(leadEnd);
        tap.Should().Be("split[m][t];[t]trim=end=" + PlaybackTimeline.Seconds(leadEnd) + @",select=isnan(prev_selected_t)+gte(t-prev_selected_t\,5.000000),"
                        + @"metadata=mode=add:key=snacks_lead:value=1,metadata=mode=print:direct=1:file=pipe\\:2,nullsink;[m]");
        var plain = FfmpegPlaybackArgs.TranscodeChunk(EngineTestSupport.Input(), plan, 400, 20, spec);
        vf.Should().Be(tap + plain.Arguments.Arguments[plain.Arguments.Arguments.ToList().IndexOf("-vf") + 1], "the tap heads the chain; the rest is unchanged");
        run.Arguments.Arguments.Where(a => a != vf).Should().Equal(plain.Arguments.Arguments.Where((a, i) => i != plain.Arguments.Arguments.ToList().IndexOf("-vf") + 1),
                                                                  "nothing else in the argv changes");
        FfmpegPlaybackArgs.TryParseDecodePosition("frame:12   pts:60000   pts_time:60", out var at).Should().BeTrue();
        at.Should().Be(60);
        FfmpegPlaybackArgs.TryParseDecodePosition("snacks_lead=1", out at).Should().BeTrue();
        double.IsNaN(at).Should().BeTrue();
        FfmpegPlaybackArgs.TryParseDecodePosition("[mp4 @ 0x1] No meaningful edit list will be written", out _).Should().BeFalse();
    }
}
