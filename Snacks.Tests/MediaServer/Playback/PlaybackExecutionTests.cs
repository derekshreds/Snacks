using System.Diagnostics;
using System.Globalization;
using System.Runtime;
using FluentAssertions;
using Snacks.MediaServer.Data;
using Snacks.MediaServer.Library.Probing;
using Snacks.MediaServer.Playback.Decisions;
using Snacks.MediaServer.Playback.Engine;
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

/// <summary> A <see cref="FfmpegFactAttribute"/> that also needs <c>zscale</c> + <c>tonemap</c> in the resolved ffmpeg. </summary>
public sealed class ZscaleFactAttribute : FactAttribute
{
    public ZscaleFactAttribute()
    {
        if (!FfmpegTestSupport.Available) Skip = "requires ffmpeg/ffprobe with libx265 on PATH";
        else if (!PlaybackTestMedia.HasFilter("zscale") || !PlaybackTestMedia.HasFilter("tonemap"))
            Skip = "requires an ffmpeg with zscale (libzimg) — e.g. FFMPEG_PATH=electron-app/ffmpeg/ffmpeg";
    }
}

/// <summary>
///     End-to-end foundations on generated media: probe facts → decider → planner → argv → ffmpeg → splitter → playlist,
///     for the anamorphic, high-frame-rate and HDR (tone-mapped, when zscale exists) rungs.
/// </summary>
[Collection(PlaybackMediaCollection.Name)]
public sealed class PlaybackExecutionTests(PlaybackTestMedia media)
{
    private static DeviceProfile Sdr1080() => DeviceProfile.Normalize(new DeviceProfileRequest
    {
        DirectPlay = new DirectPlayProfileRequest { Containers = ["mp4"], VideoCodecs = ["h264"], AudioCodecs = ["aac"] },
        Mse = new MseProfileRequest { VideoCodecs = [new() { Codec = "h264", MaxLevel = 52 }, new() { Codec = "hevc", MaxBitDepth = 10 }], AudioCodecs = ["aac"] },
        MaxWidth = 1920, MaxHeight = 1080, MaxAudioChannels = 2,
    }, out _)!;

    /// <summary> A device that can neither direct-play nor take a copied stream: everything is transcoded. </summary>
    private static DeviceProfile TranscodeOnly() => DeviceProfile.Normalize(new DeviceProfileRequest
    {
        Mse = new MseProfileRequest { VideoCodecs = [new() { Codec = "vp9", MaxBitDepth = 8 }], AudioCodecs = ["aac"] },
        MaxWidth = 1920, MaxHeight = 1080, MaxAudioChannels = 2,
    }, out _)!;

    private static async Task<PlaybackSource> SourceAsync(string path)
    {
        var probe = await new FfprobeMediaProbe(new FfprobeService()).ProbeAsync(path, LibraryFileKind.Video, CancellationToken.None);
        var file = new LibraryFile { Id = 1, Path = path, Kind = LibraryFileKind.Video };
        probe.Facts!.ApplyTo(file);
        return PlaybackSource.From(file);
    }

    private async Task<(SegmentPlan Plan, PlaybackRunResult Result, string Directory)> TranscodeFirstChunkAsync(string name, PlaybackDecision decision, PlaybackSource source)
    {
        var path = media.Get(name);
        var index = new KeyframeIndex { FileId = 1, Size = 1, Mtime = 1, Source = KeyframeIndexSource.PacketScan, Keyframes = PlaybackTestMedia.ProbeKeyframes(path) };
        var plan = SegmentPlanner.Plan(index, source.TimelineEnd, decision.PlanMode!.Value, source.FrameRate);
        var next = Enumerable.Range(1, plan.Count - 1).FirstOrDefault(n => plan.ChunkStart[n], plan.Count);
        var dir = media.NewDirectory(name);
        var result = await PlaybackFfmpegRunner.RunAsync(PlaybackBinaries.FfmpegPath, FfmpegPlaybackArgs.TranscodeChunk(media.Input(name), plan, 0, next, decision.Rung!),
                                                         new DirectorySegmentSink(dir), CancellationToken.None);
        result.Primary.Issues.Should().BeEmpty(result.StandardError);
        result.Primary.Segments.Select(s => s.Index).Should().Equal(Enumerable.Range(0, next));
        result.Primary.Track!.Codec.Should().Be(decision.Rung!.Codec);
        (result.Primary.Track.Width, result.Primary.Track.Height).Should().Be((decision.Rung.Width, decision.Rung.Height));
        return (plan, result, dir);
    }

    [FfmpegFact]
    public async Task An_anamorphic_source_becomes_a_square_pixel_rung()
    {
        var source = await SourceAsync(media.Get("anamorphic.mkv"));
        (source.SarNum, source.SarDen).Should().Be((32, 27));
        var decision = PlaybackDecider.Decide(source, TranscodeOnly(), new PlaybackOptions(), new PlaybackCapabilities { H264Encoder = PlaybackEncoders.Libx264 });
        decision.Method.Should().Be(PlaybackMethod.Transcode);
        (decision.Rung!.Width, decision.Rung.Height).Should().Be((854, 480), "720×480 at SAR 32:27 displays as 16:9");
        await TranscodeFirstChunkAsync("anamorphic.mkv", decision, source);   // checks the init's 854×480 sample entry
    }

    [FfmpegFact]
    public async Task A_high_frame_rate_source_is_decimated_and_still_splits_per_plan()
    {
        var source = await SourceAsync(media.Get("hfr.mp4"));
        source.FrameRate.Should().BeApproximately(119.88, 0.01);
        var decision = PlaybackDecider.Decide(source, TranscodeOnly(), new PlaybackOptions(), new PlaybackCapabilities { H264Encoder = PlaybackEncoders.Libx264 });
        decision.Rung!.FrameDecimation.Should().Be(2);
        var (_, result, dir) = await TranscodeFirstChunkAsync("hfr.mp4", decision, source);
        var init = Fmp4InitParser.Parse(File.ReadAllBytes(Path.Combine(dir, "init.mp4"))).Track;
        var samples = PlaybackTestMedia.Samples(Path.Combine(dir, "0.m4s"), init.Defaults);
        var seconds = samples.Sum(s => s.Duration) / (double)init.Timescale;
        (samples.Count / seconds).Should().BeApproximately(59.94, 1.0, "every second frame is kept");
        result.Primary.Segments[0].SyncFirst.Should().BeTrue();
    }

    [ZscaleFact]
    public async Task An_hdr10_source_on_an_sdr_display_is_tone_mapped_to_bt709()
    {
        var source = await SourceAsync(media.Get("hevc-hdr.mkv"));
        source.Hdr.Should().Be(HdrFormat.Hdr10);
        var capabilities = new PlaybackCapabilities { H264Encoder = PlaybackEncoders.Libx264, ZscaleToneMap = true };
        var decision = PlaybackDecider.Decide(source, Sdr1080(), new PlaybackOptions(), capabilities);
        decision.Method.Should().Be(PlaybackMethod.Transcode, "an SDR display (no hdr entries) gets the tone-mapped rung");
        decision.Rung!.ToneMap.Should().BeTrue();
        var (plan, _, dir) = await TranscodeFirstChunkAsync("hevc-hdr.mkv", decision, source);
        var init = Fmp4InitParser.Parse(File.ReadAllBytes(Path.Combine(dir, "init.mp4"))).Track;
        init.Color.Should().Be((1, 1, 1), "BT.709 primaries, transfer and matrix after the hable tone map");
        PlaylistWriter.Media(plan).Should().Contain("#EXT-X-MAP:URI=\"init.mp4\"");
    }

    [FfmpegFact]
    public async Task The_capability_probe_reports_this_hosts_encoder_and_filters()
    {
        var environment = await new PlaybackCapabilityProbe(new FfmpegCapabilityService()).GetAsync();
        environment.FfmpegSignature.Should().StartWith("ffmpeg version");
        environment.Filters.Should().Contain("scale").And.Contain("aresample");
        environment.Capabilities.H264Encoder.Should().Be(OperatingSystem.IsMacOS() && PlaybackTestMedia.HasEncoder("h264_videotoolbox")
            ? PlaybackEncoders.VideoToolboxH264 : PlaybackEncoders.Libx264);
        environment.Capabilities.ZscaleToneMap.Should().Be(PlaybackTestMedia.HasFilter("zscale"));
        environment.Capabilities.DolbyVisionToneMapper.Should().BeFalse();
    }

    private static async Task<PlaybackRunResult> RunAsync(PlaybackRun run, string directory)
        => await PlaybackFfmpegRunner.RunAsync(PlaybackBinaries.FfmpegPath, run with { Splitter = run.Splitter with { SpillDirectory = directory } },
                                               new DirectorySegmentSink(directory), CancellationToken.None);

    private static async Task<PlaybackSource> ProbedSourceAsync(string path)
    {
        var probe = await new FfprobeMediaProbe(new FfprobeService()).ProbeAsync(path, LibraryFileKind.Video, CancellationToken.None);
        probe.Facts.Should().NotBeNull(probe.Error);
        var file = new LibraryFile { Path = path };
        probe.Facts!.ApplyTo(file);
        return PlaybackSource.From(file);
    }

    private static SegmentPlan FixedPlan(double duration, double fps) => SegmentPlanner.Plan(null, duration, SegmentPlanMode.Fixed, fps, 0);

    /// <summary> The init and segments of a run joined into one MP4. </summary>
    private static string Join(string directory, IEnumerable<int> segments)
    {
        var joined = Path.Combine(directory, "joined.mp4");
        using var output = File.Create(joined);
        foreach (var part in new[] { "init.mp4" }.Concat(segments.Select(n => n.ToString(CultureInfo.InvariantCulture) + ".m4s")))
            output.Write(File.ReadAllBytes(Path.Combine(directory, part)));
        return joined;
    }

    /// <summary> Runs ffmpeg and returns stdout and stderr. </summary>
    private static (byte[] Stdout, string Stderr) Ffmpeg(params string[] args)
    {
        var start = new ProcessStartInfo(PlaybackBinaries.FfmpegPath) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var a in args) start.ArgumentList.Add(a);
        using var process = Process.Start(start)!;
        var err = process.StandardError.ReadToEndAsync();
        using var buffer = new MemoryStream();
        process.StandardOutput.BaseStream.CopyTo(buffer);
        process.WaitForExit();
        return (buffer.ToArray(), err.Result);
    }

    /// <summary> The luma plane of the first frame of <paramref name="path"/> (decoded as yuv420p, no range conversion). </summary>
    private static byte[] Luma(string path, int width, int height)
    {
        var (raw, _) = Ffmpeg("-hide_banner", "-loglevel", "error", "-i", path, "-frames:v", "1", "-f", "rawvideo", "-pix_fmt", "yuv420p", "pipe:1");
        raw.Length.Should().BeGreaterThanOrEqualTo(width * height);
        return raw[..(width * height)];
    }

    /******************************************************************
     *  Full range
     ******************************************************************/

    // What a transcoded rung's graph and argv make of the source, on real ffmpeg: full-range sources come out limited, interlaced
    // ones deinterlaced, rotated ones upright at their shown size, a two-level chunk at a close-keyframe copy boundary reads all it
    // needs, a libx264 rung stays under its declared BANDWIDTH, and decimation follows the frames' times.
    [FfmpegFact]
    public async Task A_full_range_source_comes_out_limited_range_through_the_plain_and_the_burn_in_graph()
    {
        // Scale converts the input range: kept, with the tail's setparams only relabelling it, full-range codes would come out
        // tagged tv — crushed shadows and clipped highlights on every rung, a picture change at every ABR switch.
        var input = media.Input("fullrange.mp4");
        var plan = FixedPlan(4, 24);
        var rung = new VideoTranscodeSpec { Encoder = PlaybackEncoders.Libx264, Width = 640, Height = 360, Bitrate = 20_000_000, Level = "3.1" };
        var expected = Enumerable.Range(0, 8).Select(i => 16 + (16 + i * 34) * 219.0 / 255).ToArray();   // full → limited

        var plainDir = media.NewDirectory("fullrange-plain");
        (await RunAsync(FfmpegPlaybackArgs.TranscodeChunk(input, plan, 0, 1, rung), plainDir)).Primary.Issues.Should().BeEmpty();
        var burnDir = media.NewDirectory("fullrange-burn");
        var sup = Path.Combine(burnDir, "clear.sup");
        await File.WriteAllBytesAsync(sup, PgsDisplaySets.Clear(640, 360, 0));
        var burned = rung with { BurnIn = new BurnInSubtitle { Id = "e9", StreamIndex = 9 } };
        (await RunAsync(FfmpegPlaybackArgs.TranscodeChunk(input, plan, 0, 1, burned, burnIn: new BurnInChunk(sup, 0)), burnDir)).Primary.Issues.Should().BeEmpty();

        foreach (var (label, dir) in new[] { ("plain", plainDir), ("burn-in", burnDir) })
        {
            var luma = Luma(Join(dir, [0]), 640, 360);
            for (var i = 0; i < 8; i++)
                ((double)luma[180 * 640 + i * 80 + 40]).Should().BeApproximately(expected[i], 2, $"{label}: full-range code {16 + i * 34} → limited");
        }
        FfmpegPlaybackArgs.ScaleAndMap(ToneMapper.None, 640, 360).Should().Contain(":out_range=tv");
        FfmpegPlaybackArgs.ScaleAndMap(ToneMapper.OpenCl, 640, 360).Should().StartWith("scale=640:360:flags=bicubic:out_range=tv,");
        FfmpegPlaybackArgs.ScaleAndMap(ToneMapper.Tonemapx, 640, 360).Should().StartWith("scale=640:360:flags=bicubic:out_range=tv,");
        rung.Canonical.Should().Contain("|gv" + VideoTranscodeSpec.GraphVersion.ToString(CultureInfo.InvariantCulture), "segments of the mislabelling graph are never served");
    }

    /******************************************************************
     *  Interlaced sources
     ******************************************************************/

    [FfmpegFact]
    public async Task An_interlaced_source_is_deinterlaced_on_every_rung_and_never_copied()
    {
        // Without a deinterlacer a 1080i source would keep its combing on every rung, tagged progressive.
        var source = await ProbedSourceAsync(media.Get("interlaced.ts"));
        source.FieldOrder.Should().Be("tt");
        source.Interlaced.Should().BeTrue();
        var caps = new PlaybackCapabilities { H264Encoder = PlaybackEncoders.Libx264, ZscaleToneMap = true, Overlay = true };
        var profile = DeviceProfile.Normalize(new DeviceProfileRequest
        {
            Mse = new MseProfileRequest { VideoCodecs = [new() { Codec = "h264", MaxLevel = 52 }], AudioCodecs = ["aac"] }, MaxWidth = 1920, MaxHeight = 1080,
        }, out _)!;
        var ladder = TranscodeRungPlanner.Ladder(source, profile, new PlaybackOptions(), caps, ToneMapper.None, 160_000);
        ladder.Should().NotBeEmpty().And.OnlyContain(r => r.Deinterlace && r.Canonical.Contains("|di=bwdif"));

        var input = media.Input("interlaced.ts");
        var plan = SegmentPlanner.Plan(null, source.TimelineEnd, SegmentPlanMode.Fixed, source.FrameRate, source.StartTimeSeconds,
                                       origin: source.TimelineOrigin, seekBySearch: PlaybackTimeline.SeeksBySearch(source.Container));
        var dir = media.NewDirectory("interlaced");
        var run = await RunAsync(FfmpegPlaybackArgs.TranscodeChunk(input, plan, 0, 1, ladder[0]), dir);
        run.Primary.Issues.Should().BeEmpty(run.StandardError);
        FfmpegPlaybackArgs.TranscodeChunk(input, plan, 0, 1, ladder[0]).Arguments.Arguments.Should().Contain(a => a.Contains(FfmpegPlaybackArgs.Deinterlacer));
        var (_, idet) = Ffmpeg("-hide_banner", "-i", Join(dir, [0]), "-vf", "idet", "-f", "null", "-");
        var line = idet.Split('\n').Last(l => l.Contains("Multi frame detection", StringComparison.Ordinal));
        int Count(string label) => int.Parse(System.Text.RegularExpressions.Regex.Match(line, label + @":\s*(\d+)").Groups[1].Value, CultureInfo.InvariantCulture);
        var total = Count("TFF") + Count("BFF") + Count("Progressive") + Count("Undetermined");
        total.Should().BeGreaterThan(50);
        ((double)Count("Progressive") / total).Should().BeGreaterThanOrEqualTo(0.95, $"idet: {line.Trim()}");

        // The copy shows the fields' combing in Chromium: an interlaced H.264 never Direct Streams; and VideoToolbox frames are
        // never deinterlaced, so an interlaced HDR source takes the next mapper.
        var h264i = source with { Container = "matroska", VideoCodec = "h264", VideoProfile = "High", VideoLevel = 40, PixelFormat = "yuv420p" };
        PlaybackDecider.Decide(h264i, profile, new PlaybackOptions(), caps).Method.Should().Be(PlaybackMethod.Transcode);
        var hdr = new PlaybackSource
        {
            Container = "matroska", VideoCodec = "hevc", Width = 1920, Height = 1080, BitDepth = 10, PixelFormat = "yuv420p10le", ColorTransfer = "smpte2084",
            Hdr = HdrFormat.Hdr10, FieldOrder = "tt", DurationSeconds = 60,
        };
        var mac = new PlaybackCapabilities
        {
            H264Encoder = PlaybackEncoders.VideoToolboxH264,
            ToneMappers = [new ToneMapperSupport(ToneMapper.VideoToolbox, true, [PlaybackEncoders.VideoToolboxH264], Hlg: true), new ToneMapperSupport(ToneMapper.Zscale, true, [], Hlg: true)],
        };
        PlaybackDecider.ChooseToneMapper(hdr, mac, burnIn: false, dolbyVisionProfile5: false)!.Value.Mapper.Should().Be(ToneMapper.Zscale);
        PlaybackDecider.ChooseToneMapper(hdr with { FieldOrder = "progressive" }, mac, burnIn: false, dolbyVisionProfile5: false)!.Value.Mapper.Should().Be(ToneMapper.VideoToolbox);
        var act = () => FfmpegPlaybackArgs.TranscodeChunk(input, plan, 0, 1, ladder[0] with { ToneMapper = ToneMapper.VideoToolbox });
        act.Should().Throw<ArgumentException>("bwdif cannot take VideoToolbox frames");
    }

    /******************************************************************
     *  Rotation
     ******************************************************************/

    [FfmpegFact]
    public async Task A_rotated_source_is_planned_and_transcoded_upright_at_its_shown_size()
    {
        // Rungs planned on the coded 1920×1080 while ffmpeg autorotates the frames would squash the portrait picture into
        // landscape (and the copied Original, which keeps its matrix, would flip at every ABR switch).
        var source = await ProbedSourceAsync(media.Get("rotated.mp4"));
        source.Rotation.Should().Be(90);
        (source.DisplayWidth, source.DisplayHeight).Should().Be((1080, 1920));
        var caps = new PlaybackCapabilities { H264Encoder = PlaybackEncoders.Libx264 };
        var mse = DeviceProfile.Normalize(new DeviceProfileRequest
        {
            Mse = new MseProfileRequest { VideoCodecs = [new() { Codec = "h264", MaxLevel = 52 }], AudioCodecs = ["aac"] }, MaxWidth = 1920, MaxHeight = 1920,
        }, out _)!;
        var ladder = TranscodeRungPlanner.Ladder(source, mse, new PlaybackOptions(), caps, ToneMapper.None, 0);
        ladder.Select(r => (r.Width, r.Height)).Should().Equal((608, 1080), (406, 720), (270, 480));
        var decision = PlaybackDecider.Decide(source, mse with { DirectPlayContainers = new HashSet<string>() }, new PlaybackOptions(), caps);
        decision.Method.Should().Be(PlaybackMethod.DirectStream);
        var original = decision.Variants.Single(v => v.IsOriginal);
        (original.Width, original.Height).Should().Be((1080, 1920), "the master's RESOLUTION is the size shown");
        var landscape = mse with { MaxHeight = 1080 };
        PlaybackDecider.Decide(source, landscape with { DirectPlayContainers = new HashSet<string>() }, new PlaybackOptions(), caps).Method.Should().Be(PlaybackMethod.Transcode,
            "shown 1920 high, it is above a 1080-high device's maximum");

        // The rung's frame is the autorotated picture (not squashed): compare it with ffmpeg's own autorotate at that size.
        var input = media.Input("rotated.mp4");
        var plan = FixedPlan(4, 24);
        var dir = media.NewDirectory("rotated");
        (await RunAsync(FfmpegPlaybackArgs.TranscodeChunk(input, plan, 0, 1, ladder[0]), dir)).Primary.Issues.Should().BeEmpty();
        var (_, psnr) = Ffmpeg("-hide_banner", "-i", Join(dir, [0]), "-i", input.Path, "-lavfi", "[1:v]scale=608:1080,format=yuv420p[ref];[0:v]format=yuv420p[out];[out][ref]psnr", "-frames:v", "24", "-f", "null", "-");
        var average = double.Parse(System.Text.RegularExpressions.Regex.Match(psnr, @"average:([0-9.]+)").Groups[1].Value, CultureInfo.InvariantCulture);
        average.Should().BeGreaterThan(30, "the rung shows the upright picture");
        ProbeFactsMapper.RotationOf(new Snacks.Models.Stream { SideDataList = [new Snacks.Models.StreamSideData { SideDataType = "Display Matrix", Rotation = -90 }] }).Should().Be(270);
        ProbeFactsMapper.RotationOf(new Snacks.Models.Stream { SideDataList = [new Snacks.Models.StreamSideData { SideDataType = "Display Matrix", Rotation = 0 }] }).Should().BeNull();
        PlaybackDecider.ChooseToneMapper(new PlaybackSource { VideoCodec = "hevc", PixelFormat = "yuv420p10le", ColorTransfer = "smpte2084", Hdr = HdrFormat.Hdr10, Rotation = 90 },
            new PlaybackCapabilities
            {
                H264Encoder = PlaybackEncoders.VideoToolboxH264,
                ToneMappers = [new ToneMapperSupport(ToneMapper.VideoToolbox, true, [PlaybackEncoders.VideoToolboxH264], Hlg: true), new ToneMapperSupport(ToneMapper.Zscale, true, [], Hlg: true)],
            }, burnIn: false, dolbyVisionProfile5: false)!.Value.Mapper.Should().Be(ToneMapper.Zscale, "VideoToolbox frames are not autorotated");
    }

    /******************************************************************
     *  A close keyframe pair at a two-level copy boundary
     ******************************************************************/

    [FfmpegFact]
    public async Task A_two_level_chunk_at_a_close_keyframe_copy_boundary_seeks_from_a_real_keyframe_and_writes_full_segments()
    {
        // Such a boundary is an accurate start; a seek from KeyframeAt[k − 1] + 0.135 — a sub-boundary, not a keyframe — lands
        // Matroska on the copy keyframe before it and the input -t stops early: the first chunk would encode 0 frames (a
        // permanent 503), a long one would publish a short last segment.
        var path = media.Get("close-kf.mkv");
        var index = new KeyframeIndex { FileId = 61, Size = 1, Mtime = 1, Source = KeyframeIndexSource.PacketScan, Keyframes = PlaybackTestMedia.ProbeKeyframes(path) };
        var plan = SegmentPlanner.Plan(index, PlaybackTestMedia.ProbeDuration(path), SegmentPlanMode.TwoLevel, 24);
        plan.Mode.Should().Be(SegmentPlanMode.TwoLevel);
        var k = Enumerable.Range(1, plan.Count - 1).First(n => plan.ChunkStart[n] && Math.Abs(plan.Boundaries[n] - 10) < 0.01);
        plan.NeedsAccurateSeek(k).Should().BeTrue("10 s has another keyframe 0.083 s after it");
        plan.ChunkStart[k - 1].Should().BeFalse("the copy segment before it is split");
        var rung = new VideoTranscodeSpec { Encoder = PlaybackEncoders.Libx264, Width = 320, Height = 180, Bitrate = 600_000, Level = "3.1" };
        var input = media.Input("close-kf.mkv", fileId: 61);
        var frames = PlaybackTestMedia.ProbeFrames(path);

        foreach (var m in new[] { 1, plan.Count - k })
        {
            var run = FfmpegPlaybackArgs.TranscodeChunk(input, plan, k, m, rung);
            var argv = run.Arguments.Arguments.ToList();
            var ss = double.Parse(argv[argv.IndexOf("-ss") + 1], CultureInfo.InvariantCulture);
            var c = k - 1;
            while (c > 0 && !plan.ChunkStart[c]) c--;
            ss.Should().BeApproximately(c == 0 ? 0 : plan.KeyframeAt[c] + PlaybackTimeline.KeyframeSeekMargin, 1e-6, "it seeks from the previous chunk start's real keyframe");
            ss.Should().BeLessThan(plan.KeyframeAt[k - 1], "not from the sub-boundary before it");
            var dir = media.NewDirectory("close-" + m);
            var result = await RunAsync(run, dir);
            result.Primary.Issues.Should().BeEmpty(result.StandardError);
            var end = Math.Min(k + m, plan.Count);
            result.Primary.Segments.Select(s => s.Index).Should().Equal(Enumerable.Range(k, end - k), $"a {m}-segment chunk writes every segment");
            var track = Fmp4InitParser.Parse(File.ReadAllBytes(Path.Combine(dir, "init.mp4"))).Track;
            for (var n = k; n < end; n++)
            {
                var samples = PlaybackTestMedia.Samples(Path.Combine(dir, $"{n}.m4s"), track.Defaults);
                var stop = n + 1 < plan.Count ? plan.Boundaries[n + 1] : plan.Duration;
                var wanted = frames.Count(f => f >= plan.Boundaries[n] - 0.002 && f < stop - 0.002);
                samples.Should().HaveCount(wanted, $"segment {n} [{plan.Boundaries[n]:0.000}, {stop:0.000}) holds every frame");
            }
        }
    }

    /******************************************************************
     *  BANDWIDTH honest under libx264
     ******************************************************************/

    [FfmpegFact]
    public async Task Every_libx264_segment_over_a_complexity_step_stays_under_the_declared_bandwidth()
    {
        // With BANDWIDTH the VBV maximum rate and a buffer of 2 × target, a 4 s libx264 segment reaches 1.3 × its target
        // (5.21 Mb/s against 4.40 declared) over a complexity step. The buffer is 1 × target and the rung declares the VBV bound
        // over its plan's shortest counted window.
        var input = media.Input("vbvstep.mkv");
        var plan = FixedPlan(16, 24);
        var rung = new VideoTranscodeSpec { Encoder = PlaybackEncoders.Libx264, Width = 1280, Height = 720, Bitrate = 4_000_000, Level = "3.1" };
        rung.BufferSize.Should().Be(rung.Bitrate);
        var window = Snacks.MediaServer.Api.Playback.PlaybackSessionService.PeakWindow(plan);
        window.Should().Be(4, "4 s fixed segments: max(½ · 4, 4)");
        var declared = rung.PeakBitrate(window);
        declared.Should().Be(rung.MaxRate + rung.BufferSize / 4);
        var dir = media.NewDirectory("vbvstep");
        var run = await RunAsync(FfmpegPlaybackArgs.TranscodeChunk(input, plan, 0, plan.Count, rung), dir);
        run.Primary.Issues.Should().BeEmpty(run.StandardError);
        var rates = Enumerable.Range(0, plan.Count).Select(n => new FileInfo(Path.Combine(dir, $"{n}.m4s")).Length * 8 / plan.DurationOf(n)).ToList();
        rates.Max().Should().BeGreaterThan(rung.Bitrate * 0.9, "the noise half really pushes the rung");
        rates.Should().OnlyContain(r => r <= declared, $"segment rates {string.Join(", ", rates.Select(r => (r / 1e6).ToString("0.00", CultureInfo.InvariantCulture)))} Mb/s, declared {declared / 1e6:0.00}");
    }

    /******************************************************************
     *  m8 — decimation by time
     ******************************************************************/

    [FfmpegFact]
    public async Task Decimation_keeps_frames_by_their_times_so_a_source_slower_than_its_nominal_rate_keeps_them_all()
    {
        // Decimation by frame count (not(mod(n,d))) would lose every other real frame of a variable-frame-rate source whose
        // nominal rate is a timebase guess (120). It keeps a frame (d − ½) source frames after the last kept one.
        var hfr = await ProbedSourceAsync(media.Get("hfr.mp4"));
        var rung = TranscodeRungPlanner.Ladder(hfr, DeviceProfile.Normalize(new DeviceProfileRequest
        {
            Mse = new MseProfileRequest { VideoCodecs = [new() { Codec = "h264", MaxLevel = 52 }], AudioCodecs = ["aac"] }, MaxWidth = 1920, MaxHeight = 1080,
        }, out _)!, new PlaybackOptions(), new PlaybackCapabilities { H264Encoder = PlaybackEncoders.Libx264 }, ToneMapper.None, 0)[0];
        rung.FrameDecimation.Should().Be(2);
        rung.DecimationSpacing.Should().BeApproximately(1.5 / hfr.FrameRate!.Value, 1e-9);
        FfmpegPlaybackArgs.VideoFilter(rung).Should().Contain("prev_selected_t");

        // 119.88 fps: every other frame, as before.
        var plan = FixedPlan(6, 120000.0 / 1001);
        var dir = media.NewDirectory("hfr");
        (await RunAsync(FfmpegPlaybackArgs.TranscodeChunk(media.Input("hfr.mp4"), plan, 0, 1, rung), dir)).Primary.Issues.Should().BeEmpty();
        var track = Fmp4InitParser.Parse(File.ReadAllBytes(Path.Combine(dir, "init.mp4"))).Track;
        PlaybackTestMedia.Samples(Path.Combine(dir, "0.m4s"), track.Defaults).Count.Should().BeCloseTo((int)Math.Round(4 * 120000.0 / 1001 / 2), 1);

        // The same rung on a 24 fps source (a source whose frames are farther apart than its nominal rate): every frame stays.
        var slow = media.NewDirectory("slow");
        var slowPlan = SegmentPlanner.Plan(new KeyframeIndex { FileId = 2, Size = 1, Mtime = 1, Source = KeyframeIndexSource.PacketScan, Keyframes = PlaybackTestMedia.ProbeKeyframes(media.Get("engine.mkv")) },
                                           PlaybackTestMedia.ProbeDuration(media.Get("engine.mkv")), SegmentPlanMode.Copy, 24);
        var small = rung with { Width = 320, Height = 180, Level = "3.1", Encoder = PlaybackEncoders.Libx264 };
        (await RunAsync(FfmpegPlaybackArgs.TranscodeChunk(media.Input("engine.mkv"), slowPlan, 0, 1, small), slow)).Primary.Issues.Should().BeEmpty();
        var slowTrack = Fmp4InitParser.Parse(File.ReadAllBytes(Path.Combine(slow, "init.mp4"))).Track;
        PlaybackTestMedia.Samples(Path.Combine(slow, "0.m4s"), slowTrack.Defaults).Count.Should().Be((int)Math.Round(slowPlan.DurationOf(0) * 24), "frames 1/24 s apart are all kept");
    }
}

/// <summary> Runs alone (no other collection starts processes meanwhile), so open-descriptor counts are exact. </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class PlaybackSerialCollection
{
    /// <summary> Collection name. </summary>
    public const string Name = "PlaybackSerial";
}

/// <summary> Process hygiene of the playback runner. </summary>
[Collection(PlaybackSerialCollection.Name)]
public sealed class PlaybackProcessHygieneTests : IClassFixture<PlaybackTestMedia>
{
    private readonly PlaybackTestMedia media;

    public PlaybackProcessHygieneTests(PlaybackTestMedia media) => this.media = media;

    [FfmpegFact]
    public async Task A_run_releases_its_pipes_without_waiting_for_a_garbage_collection()
    {
        // stdout/stderr read synchronously are not closed by Process.Dispose; left open, every Direct Stream run would keep
        // up to four pipe descriptors until the next GC (56 → 166 over about 40 sessions).
        if (!OperatingSystem.IsMacOS() && !OperatingSystem.IsLinux()) return;
        var path = media.Get("engine.mkv");
        var index = new KeyframeIndex { FileId = 1, Size = 1, Mtime = 1, Source = KeyframeIndexSource.PacketScan, Keyframes = PlaybackTestMedia.ProbeKeyframes(path) };
        var plan = SegmentPlanner.Plan(index, PlaybackTestMedia.ProbeDuration(path), SegmentPlanMode.Copy);
        var input = media.Input("engine.mkv");
        async Task RunAsync()
        {
            var dir = media.NewDirectory("fd");
            var result = await PlaybackFfmpegRunner.RunAsync(PlaybackBinaries.FfmpegPath, FfmpegPlaybackArgs.VideoCopyRun(input, plan, 0, new VideoCopySpec(), end: 2),
                                                             new DirectorySegmentSink(dir), CancellationToken.None);
            result.Primary.Segments.Should().HaveCount(2);
        }
        await RunAsync();                                                          // warm up (thread pool, first-use handles)
        GC.Collect();
        GC.WaitForPendingFinalizers();
        var before = OpenDescriptors();
        // No garbage collection while the runs go: a leaked pipe would otherwise be closed by its finalizer anyway.
        var noGc = GC.TryStartNoGCRegion(200L << 20);
        try
        {
            for (var i = 0; i < 15; i++) await RunAsync();
            (OpenDescriptors() - before).Should().BeLessThan(10, "each run's pipes are closed when it ends (no finalizer needed)");
        }
        finally
        {
            if (noGc && GCSettings.LatencyMode == GCLatencyMode.NoGCRegion) GC.EndNoGCRegion();
        }
    }

    private static int OpenDescriptors()
        => Directory.EnumerateFileSystemEntries(OperatingSystem.IsMacOS() ? "/dev/fd" : "/proc/self/fd").Count();

    [Fact]
    public async Task Killing_a_wrapper_script_takes_the_tool_it_started_with_it_and_a_native_tool_is_killed_alone()
    {
        // Module kills do not walk every process of the machine (macOS) for a native ffmpeg, which starts no children — but a tool
        // path that is a script (a wrapper an operator or a test points FFMPEG_PATH at) runs the real tool as its child, and killing
        // only the script would leave that ffmpeg running and holding the output pipe (a hang).
        if (OperatingSystem.IsWindows() || !File.Exists("/bin/sleep")) return;
        var script = Path.Combine(media.NewDirectory("kill-wrapper"), "wrapper.sh");
        await File.WriteAllTextAsync(script, "#!/bin/sh\n/bin/sleep 30 &\necho $!\nwait\n");
        File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        using var wrapper = Process.Start(new ProcessStartInfo(script) { RedirectStandardOutput = true, UseShellExecute = false })!;
        var child = int.Parse((await wrapper.StandardOutput.ReadLineAsync())!.Trim(), System.Globalization.CultureInfo.InvariantCulture);
        PlaybackBinaries.MayStartChildren(wrapper).Should().BeTrue("a script runs the tool as its child");
        PlaybackBinaries.Kill(wrapper);
        await wrapper.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
        await EngineTestSupport.WaitUntilAsync(() => !Alive(child), "the script's child is killed with it");

        using var native = Process.Start(new ProcessStartInfo("/bin/sleep", "30") { UseShellExecute = false })!;
        PlaybackBinaries.MayStartChildren(native).Should().BeFalse("a native binary: only the process itself is killed");
        PlaybackBinaries.Kill(native);
        await native.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));

        static bool Alive(int pid)
        {
            try
            {
                using var process = Process.GetProcessById(pid);
                return !process.HasExited;
            }
            catch (ArgumentException) { return false; }
            catch (InvalidOperationException) { return false; }
        }
    }
}
