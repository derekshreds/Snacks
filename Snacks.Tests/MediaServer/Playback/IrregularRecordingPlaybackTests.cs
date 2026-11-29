using System.Diagnostics;
using System.Globalization;
using FluentAssertions;
using Snacks.MediaServer.Data;
using Snacks.MediaServer.Library.Probing;
using Snacks.MediaServer.Playback.Decisions;
using Snacks.MediaServer.Playback.Engine;
using Snacks.MediaServer.Playback.Ffmpeg;
using Snacks.MediaServer.Playback.Fmp4;
using Snacks.MediaServer.Playback.Keyframes;
using Snacks.MediaServer.Playback.Planning;
using Snacks.MediaServer.Playback.Timeline;
using Snacks.Services;
using Snacks.Tests.Pipeline;
using Xunit;

namespace Snacks.Tests.MediaServer.Playback;

/// <summary>
///     On real ffmpeg: a timestamp-searched recording whose GOPs are longer than the fixed plan's seek preroll plays every
///     segment from its boundary, and a copied AAC track with signal-loss holes is filled with silence on the grid instead
///     of collapsing or leaving a segment unproducible.
/// </summary>
[Collection(PlaybackMediaCollection.Name)]
public sealed class IrregularRecordingPlaybackTests(PlaybackTestMedia media) : IDisposable
{
    private readonly string _cache = EngineTestSupport.TempDirectory("carry");

    public void Dispose()
    {
        try { Directory.Delete(_cache, recursive: true); } catch { /* best effort */ }
    }

    private static async Task<PlaybackSource> SourceAsync(string path)
    {
        var probe = await new FfprobeMediaProbe(new FfprobeService()).ProbeAsync(path, LibraryFileKind.Video, CancellationToken.None);
        probe.Facts.Should().NotBeNull(probe.Error);
        var file = new LibraryFile { Path = path };
        probe.Facts!.ApplyTo(file);
        return PlaybackSource.From(file);
    }

    private PlaybackEngine NewEngine(IChunkExecutor executor, string cache) => new(new PlaybackEngineOptions
    {
        TickInterval        = TimeSpan.FromMilliseconds(40),
        WindowAheadSeconds  = 12,
        WindowBehindSeconds = 6,
        RetryDelay          = TimeSpan.FromMilliseconds(50),
        SegmentWaitTimeout  = TimeSpan.FromSeconds(30),
        // One segment per chunk: every boundary is a chunk start, so each boundary the preroll misses is met.
        FirstChunkMaxSeconds = 4,
        LaterChunkSeconds    = 4,
    }, executor, () => cache, () => new SchedulerLimits(2, 8), () => 1L << 30);

    /// <summary> The first sample's playback time of a served segment (box level; trun v1 negative CTS kept). </summary>
    private static double FirstPts(byte[] init, byte[] segment, string scratch)
    {
        var track = Fmp4InitParser.Parse(init).Track;
        var path = Path.Combine(scratch, Guid.NewGuid().ToString("N") + ".m4s");
        File.WriteAllBytes(path, segment);
        var samples = PlaybackTestMedia.Samples(path, track.Defaults);
        samples[0].IsSync.Should().BeTrue();
        return (double)samples[0].Pts / track.Timescale - PlaybackTimeline.MediaTimeOffsetSeconds;
    }

    private static async Task<byte[]> ReadAsync(PlaybackFileResult result, string what)
    {
        using (result)
        {
            result.Outcome.Should().Be(SegmentWaitOutcome.Ready, $"{what}: {result.Error}");
            using var copy = new MemoryStream();
            await result.Stream!.CopyToAsync(copy);
            return copy.ToArray();
        }
    }

    [FfmpegFact]
    public async Task A_fixed_plan_ts_whose_gops_outlast_the_seek_preroll_serves_every_segment_from_its_boundary()
    {
        // Before its packet scan finishes, a timestamp-searched recording plays on the fixed plan, whose chunks seek 8 s
        // before their boundary. With GOPs longer than that the search lands in the GOP before the boundary's, decoding
        // starts at the keyframe after the boundary, and the late segment is not written. Such a chunk runs again at once
        // with a doubled preroll that the whole file keeps, so the segment is never a 503 for good.
        const string name = "longgop11-600.ts";
        var source = await SourceAsync(media.Get(name));
        var origin = source.TimelineOrigin;
        var plan = SegmentPlanner.Plan(null, source.TimelineEnd, SegmentPlanMode.TwoLevel, source.FrameRate, source.StartTimeSeconds,
                                       origin: origin, seekBySearch: PlaybackTimeline.SeeksBySearch(source.Container));
        plan.Mode.Should().Be(SegmentPlanMode.Fixed, "no keyframe index yet");
        plan.SeekBySearch.Should().BeTrue();

        // Precondition: some boundaries' GOPs start more than the 8 s preroll (+ the CLI's 3/23 s) before them.
        var keyframes = PlaybackTestMedia.ProbeKeyframes(media.Get(name)).Select(k => k - origin).ToArray();
        var missed = Enumerable.Range(1, plan.Count - 1)
                               .Where(k => plan.Boundaries[k] - keyframes.Last(x => x <= plan.Boundaries[k] + 0.001) > FfmpegPlaybackArgs.FixedSeekPreroll + 0.15)
                               .ToList();
        missed.Should().NotBeEmpty("the clip must exercise the long-GOP case");

        var rung = new VideoTranscodeSpec { Encoder = PlaybackEncoders.Libx264, Width = 320, Height = 180, Bitrate = 400_000, Level = "3.0" };
        var scratch = media.NewDirectory("fixed-ts");
        var frame = 1 / source.FrameRate!.Value;

        // 1. Encode-ahead: a client plays every segment in order.
        await using (var executor = new LocalChunkExecutor(new LocalChunkExecutorOptions { Priority = null }))
        await using (var engine = NewEngine(executor, Path.Combine(_cache, "seq")))
        {
            var set = engine.Open(new PlaybackStreamSetRequest
            {
                OwnerId = "ps_fixedts", Input = media.Input(name, fileId: 31), Plan = plan, FfmpegSignature = "test-ffmpeg",
                Video = [new VideoRenditionRequest("180", Transcode: rung)],
            });
            var video = set.Video[0];
            var init = await ReadAsync(await engine.GetInitAsync(set, video, CancellationToken.None), "init");
            for (var n = 0; n < plan.Count; n++)
            {
                engine.ReportProgress(set, plan.Boundaries[n], PlaybackClientState.Playing);
                var bytes = await ReadAsync(await engine.GetSegmentAsync(set, video, n, CancellationToken.None), $"segment {n}");
                if (n > 0) FirstPts(init, bytes, scratch).Should().BeApproximately(plan.Boundaries[n], 1.5 * frame, $"segment {n} starts on its boundary");
            }
            var counters = engine.GetMetrics().Counters;
            counters.SeekPrerollEscalations.Should().BeGreaterThan(0, "a chunk landed past its boundary and the preroll grew");
            counters.JobsFailed.Should().Be(0, "a late start is retried, never counted as a failure");
            counters.WaitFailures.Should().Be(0);
        }

        // 2. A cold seek straight to a boundary the 8 s preroll misses (fresh cache, nothing learned yet).
        await using (var executor = new LocalChunkExecutor(new LocalChunkExecutorOptions { Priority = null }))
        await using (var engine = NewEngine(executor, Path.Combine(_cache, "seek")))
        {
            var target = missed[^1];
            var set = engine.Open(new PlaybackStreamSetRequest
            {
                OwnerId = "ps_fixedseek", Input = media.Input(name, fileId: 31), Plan = plan, FfmpegSignature = "test-ffmpeg",
                Video = [new VideoRenditionRequest("180", Transcode: rung)], StartSeconds = plan.Boundaries[target],
            });
            var video = set.Video[0];
            var clock = Stopwatch.StartNew();
            var bytes = await ReadAsync(await engine.GetSegmentAsync(set, video, target, CancellationToken.None), $"segment {target}");
            var init = await ReadAsync(await engine.GetInitAsync(set, video, CancellationToken.None), "init");
            FirstPts(init, bytes, scratch).Should().BeApproximately(plan.Boundaries[target], 1.5 * frame, "the seek target starts on its boundary");
            clock.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(10));
            engine.GetMetrics().Counters.JobsFailed.Should().Be(0);
        }
    }

    [FfmpegFact]
    public async Task A_copied_aac_track_with_holes_is_filled_with_silence_on_the_grid()
    {
        // Unfilled, a copied AAC track with a hole inside a segment plays the frames after the hole early (a fragment
        // stores only durations), and a hole as long as a segment leaves that segment unproducible (MissingSyncSample
        // → 503 for good). The splitter fills holes with silent AAC-LC frames on the 1024-sample grid.
        const string name = "aac-gap.mkv";
        var path = media.Get(name);
        var index = new KeyframeIndex { FileId = 32, Size = 1, Mtime = 1, Source = KeyframeIndexSource.PacketScan, Keyframes = PlaybackTestMedia.ProbeKeyframes(path) };
        var plan = SegmentPlanner.Plan(index, PlaybackTestMedia.ProbeDuration(path), SegmentPlanMode.Copy, 24);
        var whole = Enumerable.Range(0, plan.Count).Where(n => plan.Boundaries[n] > 12.7 && (n + 1 < plan.Count ? plan.Boundaries[n + 1] : plan.Duration) < 20.5).ToList();
        whole.Should().NotBeEmpty("one segment lies wholly inside the second hole");

        var dir = media.NewDirectory("aac-gap");
        var spec = new AudioRenditionSpec { StreamIndex = 1, Mode = AudioRenditionMode.Copy, Channels = 2 };
        var run = await PlaybackFfmpegRunner.RunAsync(PlaybackBinaries.FfmpegPath, FfmpegPlaybackArgs.AudioRun(media.Input(name, fileId: 32), plan, 0, spec),
                                                      new DirectorySegmentSink(dir), CancellationToken.None);
        run.Primary.Issues.Should().BeEmpty(run.StandardError);
        run.Primary.Segments.Select(s => s.Index).Should().Equal(Enumerable.Range(0, plan.Count), "every segment is produced, the silent one too");
        run.Primary.AudioFramesFilled.Should().BeInRange((int)(8.5 * 48000 / 1024), (int)(8.9 * 48000 / 1024), "both holes (0.7 s and 8 s) are filled");

        // Every frame sits on the grid, one after another: each segment begins where the previous one ended.
        var track = Fmp4InitParser.Parse(File.ReadAllBytes(Path.Combine(dir, "init.mp4"))).Track;
        long? next = null;
        foreach (var n in Enumerable.Range(0, plan.Count))
        {
            var samples = PlaybackTestMedia.Samples(Path.Combine(dir, $"{n}.m4s"), track.Defaults);
            samples.Should().OnlyContain(x => x.Duration == 1024);
            if (next is { } expected) samples[0].Dts.Should().Be(expected, $"segment {n} continues the grid");
            next = samples[0].Dts + samples.Sum(x => x.Duration);
        }

        // The joined rendition decodes without an error, and as long as the source audio's span.
        var joined = Path.Combine(dir, "joined.mp4");
        await using (var output = File.Create(joined))
        {
            foreach (var part in new[] { "init.mp4" }.Concat(Enumerable.Range(0, plan.Count).Select(n => $"{n}.m4s")))
                await output.WriteAsync(await File.ReadAllBytesAsync(Path.Combine(dir, part)));
        }
        var decode = Process.Start(new ProcessStartInfo(PlaybackBinaries.FfmpegPath, ["-v", "error", "-i", joined, "-f", "null", "-"])
        {
            RedirectStandardError = true, RedirectStandardOutput = true, UseShellExecute = false,
        })!;
        var errors = await decode.StandardError.ReadToEndAsync();
        await decode.WaitForExitAsync();
        decode.ExitCode.Should().Be(0);
        errors.Trim().Should().BeEmpty("the silent frames are valid AAC-LC");
        var frames = run.Primary.Segments.Sum(s => s.Samples);
        ((double)frames * 1024 / 48000).Should().BeApproximately(plan.Duration, 0.2, "no time was lost in the holes");
    }
}

/// <summary>
///     Encode-ahead churn: a transcode chunk that follows a stopped or short one starts
///     at the first Missing segment — inside a two-level copy segment when need be — so no Ready segment is
///     ever encoded again (fake executor).
/// </summary>
public sealed class EncodeAheadChurnTests : IDisposable
{
    private readonly string _cache = EngineTestSupport.TempDirectory("churn");

    public void Dispose()
    {
        try { Directory.Delete(_cache, recursive: true); } catch { /* best effort */ }
    }

    /// <summary> A two-level plan: 10 s copy segments, each cut into three 3.33 s sub-segments (chunk starts every third). </summary>
    private static SegmentPlan TwoLevelPlan(int copySegments = 8)
    {
        var index = new KeyframeIndex
        {
            FileId = 1, Size = 1, Mtime = 1, Source = KeyframeIndexSource.PacketScan,
            Keyframes = Enumerable.Range(0, copySegments).Select(i => i * 10.0).ToArray(),
        };
        return SegmentPlanner.Plan(index, copySegments * 10, SegmentPlanMode.TwoLevel, 24);
    }

    [Fact]
    public async Task A_chunk_after_a_short_one_starts_at_the_first_missing_segment_not_its_copy_boundary()
    {
        var plan = TwoLevelPlan();
        plan.ChunkStart.Take(6).Should().Equal(true, false, false, true, false, false);
        var executor = new FakeChunkExecutor();
        // The window ends inside the second chunk's range, so encode-ahead has nothing else to queue while it runs.
        await using var engine = EngineTestSupport.Engine(executor, _cache, transcodeSlots: 1, configure: o =>
        {
            o.WindowAheadSeconds = 20;
            o.LaterChunkSeconds  = 20;
        });
        var set = engine.Open(EngineTestSupport.RungRequest(plan));
        var rung = set.Video[0];

        // The first chunk is small: segments 0 and 1 (both fit in 8 s), not run on to the copy boundary at 3.
        var first = await executor.NextAsync();
        (first.Work.Start, first.Work.End).Should().Be((0, 2));
        await first.WriteAsync(0);
        await first.WriteAsync(1);
        first.Complete();

        // Encode-ahead continues at segment 2, a sub-boundary inside copy segment 0 (not walked back to 0, re-encoding 0–1).
        var second = await executor.NextAsync();
        second.Work.Start.Should().Be(2, "the chunk starts at the first Missing segment");
        plan.ChunkStart[second.Work.Start].Should().BeFalse("it starts inside a copy segment (keyframe seek + trim)");

        // It ends short after writing 2–4 (a producer that stopped early): the next one starts at 5, again mid copy segment.
        await second.WriteAsync(2);
        await second.WriteAsync(3);
        await second.WriteAsync(4);
        second.Complete();
        var third = await executor.NextAsync();
        third.Work.Start.Should().Be(5);
        engine.StateOf(set, rung, 4).Should().Be(SegmentState.Ready);
        engine.GetMetrics().Counters.TranscodeSegmentsDiscarded.Should().Be(0);
        third.Complete();
    }
}

/// <summary>
///     Encode-ahead follows the active rung only, plus — with <c>PlaybackEncodeAheadLowerRung</c> on — the rung just
///     below it at the lowest priority while a transcode slot is idle; it yields its slot to any other transcode at once.
/// </summary>
public sealed class LowerRungEncodeAheadTests : IDisposable
{
    private readonly string _cache = EngineTestSupport.TempDirectory("lower");

    public void Dispose()
    {
        try { Directory.Delete(_cache, recursive: true); } catch { /* best effort */ }
    }

    private PlaybackEngine Engine(FakeChunkExecutor executor, bool lowerRung) => new(new PlaybackEngineOptions
    {
        TickInterval       = TimeSpan.FromMilliseconds(40),
        SegmentWaitTimeout = TimeSpan.FromSeconds(5),
        RetryDelay         = TimeSpan.FromMilliseconds(20),
        WindowAheadSeconds = 20,
        SingleDemuxDirectStream = false,
        ImplicitSeekAfterSeconds = 0,          // the far request below must not move the window (only the yield may stop the lower rung)
    }, executor, () => _cache, () => new SchedulerLimits(2, 8, lowerRung), () => 1L << 30);

    private static PlaybackStreamSetRequest Ladder(SegmentPlan plan) => new()
    {
        OwnerId = "ps_ladder", Input = EngineTestSupport.Input(), Plan = plan, FfmpegSignature = "ffmpeg test",
        Video = [new VideoRenditionRequest("720", Transcode: EngineTestSupport.Rung(4_000_000)), new VideoRenditionRequest("480", Transcode: EngineTestSupport.Rung(1_500_000))],
        InitialVariantId = "720",
    };

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Only_the_active_rung_is_encoded_ahead_unless_the_lower_rung_option_is_on(bool lowerRung)
    {
        var plan = EngineTestSupport.CopyPlan(segments: 24, every: 5);
        var executor = new FakeChunkExecutor();
        await using var engine = Engine(executor, lowerRung);
        var set = engine.Open(Ladder(plan));
        var (r720, r480) = (set.Video[0], set.Video[1]);

        var first = await executor.NextAsync();
        first.Work.Primary.Key.Should().Be(r720.Key, "the active rung is primed");
        executor.Runs.Should().ContainSingle("nothing else starts before the first chunk's first segment");
        await first.WriteAsync(0);
        first.Complete();
        // Runs started in one scheduling pass may reach the executor in any order: find them by rung.
        await EngineTestSupport.WaitUntilAsync(() => executor.Runs.Any(r => r.Work.Primary.Key == r720.Key && r.Work.Start == 1), "encode-ahead follows the active rung");
        var ahead = executor.Runs.Single(r => r.Work.Primary.Key == r720.Key && r.Work.Start == 1);

        if (!lowerRung)
        {
            await Task.Delay(400);
            executor.Runs.Should().NotContain(r => r.Work.Primary.Key == r480.Key, "the rung below is never encoded ahead by default");
            ahead.Complete();
            return;
        }

        // A slot is idle and nothing waits: the rung below starts, at the lowest priority.
        await EngineTestSupport.WaitUntilAsync(() => executor.Runs.Any(r => r.Work.Primary.Key == r480.Key), "the rung below starts in the idle slot");
        var lower = executor.Runs.Single(r => r.Work.Primary.Key == r480.Key);
        lower.Work.Start.Should().Be(0);
        engine.GetMetrics().Jobs.Single(j => j.Key == r480.Key).Status.Should().Be("running");

        // The client's first request after open sets the playhead (here: segment 0, already Ready).
        (await engine.GetSegmentAsync(set, r720, 0, CancellationToken.None)).Dispose();
        // Another transcode needs a slot (a request beyond the active rung's claims): the lower rung yields at once.
        var wait = engine.GetSegmentAsync(set, r720, 12, CancellationToken.None);
        await EngineTestSupport.WaitUntilAsync(() => lower.Cancelled, "the lower rung gives up its slot");
        await EngineTestSupport.WaitUntilAsync(() => executor.Runs.Any(r => r.Work.Primary.Key == r720.Key && r.Work.Start == 12), "the waiting request's chunk starts");
        var requested = executor.Runs.Single(r => r.Work.Primary.Key == r720.Key && r.Work.Start == 12);
        await requested.WriteAsync(12);
        (await wait).Outcome.Should().Be(SegmentWaitOutcome.Ready);
        requested.Complete();
        ahead.Complete();
    }
}
