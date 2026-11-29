using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Snacks.MediaServer.Data;
using Snacks.MediaServer.Library.Probing;
using Snacks.MediaServer.Playback.Decisions;
using Snacks.MediaServer.Playback.Encoders;
using Snacks.MediaServer.Playback.Engine;
using Snacks.MediaServer.Playback.Ffmpeg;
using Snacks.MediaServer.Playback.Fmp4;
using Snacks.MediaServer.Playback.Keyframes;
using Snacks.MediaServer.Playback.Planning;
using Snacks.MediaServer.Playback.Sessions;
using Snacks.MediaServer.Playback.Subtitles;
using Snacks.MediaServer.Playback.Timeline;
using Snacks.Services;
using Snacks.Tests.MediaServer.Accounts;
using Snacks.Tests.Pipeline;
using Xunit;

namespace Snacks.Tests.MediaServer.Playback;

/// <summary> Wraps the local executor and records every piece of work. </summary>
internal sealed class RecordingExecutor(LocalChunkExecutor inner) : IChunkExecutor, IAsyncDisposable
{
    public ConcurrentQueue<ChunkWork> Works { get; } = new();
    public ConcurrentQueue<ChunkOutcome> Outcomes { get; } = new();
    public LocalChunkExecutor Inner => inner;
    public string Name => inner.Name;

    public async Task<ChunkOutcome> ExecuteAsync(ChunkWork work, ISegmentSink primary, ISegmentSink? secondary, CancellationToken cancellationToken)
    {
        Works.Enqueue(work);
        var outcome = await inner.ExecuteAsync(work, primary, secondary, cancellationToken);
        Outcomes.Enqueue(outcome);
        return outcome;
    }

    public int Covering(string key, int n) => Works.Count(w => w.Primary.Key == key && w.Start <= n && n < w.End);

    public void GiveUp(ChunkWork work, TimeSpan silent) => ((IChunkExecutor)inner).GiveUp(work, silent);

    public ValueTask DisposeAsync() => inner.DisposeAsync();
}

/// <summary>
///     The engine end to end on real ffmpeg: Direct Stream copy video + AAC copy + AC-3→AAC (single demux) joined across
///     paced runs; a copy run restarted at k after a seek is byte-identical to a continuous run; transcode chunks join
///     frame-exactly; two sessions share one real encode; a corrupt source fails fast and boundedly; no ffmpeg survives
///     disposal.
/// </summary>
[Collection(PlaybackMediaCollection.Name)]
public sealed class PlaybackEngineTests(PlaybackTestMedia media) : IDisposable
{
    private readonly string _cache = EngineTestSupport.TempDirectory("real");

    public void Dispose()
    {
        try { Directory.Delete(_cache, recursive: true); } catch { /* best effort */ }
    }

    private const string Signature = "test-ffmpeg";

    private (PlaybackInput Input, SegmentPlan Copy, SegmentPlan TwoLevel) Clip()
    {
        var input = media.Input("engine.mkv", fileId: 9);
        var index = new KeyframeIndex
        {
            FileId = 9, Size = 1, Mtime = 1, Source = KeyframeIndexSource.PacketScan,
            Keyframes = PlaybackTestMedia.ProbeKeyframes(input.Path),
        };
        var duration = PlaybackTestMedia.ProbeDuration(input.Path);
        return (input, SegmentPlanner.Plan(index, duration, SegmentPlanMode.Copy, 24), SegmentPlanner.Plan(index, duration, SegmentPlanMode.TwoLevel, 24));
    }

    private PlaybackEngine NewEngine(RecordingExecutor executor, Action<PlaybackEngineOptions>? configure = null, int transcodeSlots = 2)
    {
        var options = new PlaybackEngineOptions
        {
            TickInterval        = TimeSpan.FromMilliseconds(40),
            WindowAheadSeconds  = 12,
            WindowBehindSeconds = 6,
            RetryDelay          = TimeSpan.FromMilliseconds(50),
        };
        configure?.Invoke(options);
        return new PlaybackEngine(options, executor, () => _cache, () => new SchedulerLimits(transcodeSlots, 8), () => 1L << 30);
    }

    private static RecordingExecutor NewExecutor() => new(new LocalChunkExecutor(new LocalChunkExecutorOptions { Priority = null }));

    /// <summary> Plays a rendition like a client: init, then every segment in order, reporting progress as it goes. </summary>
    private static async Task<string> PlayAsync(PlaybackEngine engine, PlaybackStreamSet set, RenditionHandle rendition, string output, int first = 0, int? end = null)
    {
        await using var joined = File.Create(output);
        using (var init = await engine.GetInitAsync(set, rendition, CancellationToken.None))
        {
            init.Outcome.Should().Be(SegmentWaitOutcome.Ready, init.Error);
            await init.Stream!.CopyToAsync(joined);
        }
        for (var n = first; n < (end ?? set.Plan.Count); n++)
        {
            engine.ReportProgress(set, set.Plan.Boundaries[n], PlaybackClientState.Playing);
            using var segment = await engine.GetSegmentAsync(set, rendition, n, CancellationToken.None);
            segment.Outcome.Should().Be(SegmentWaitOutcome.Ready, $"segment {n}: {segment.Error}");
            await segment.Stream!.CopyToAsync(joined);
        }
        return output;
    }

    /// <summary> Every packet of a joined fragmented MP4: (pts, duration) in seconds, sorted by pts. </summary>
    private static List<(double Pts, double Duration)> Packets(string path)
    {
        var start = new ProcessStartInfo(PlaybackBinaries.FfprobePath) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var a in new[] { "-v", "error", "-show_entries", "packet=pts_time,duration_time", "-of", "csv=p=0", path }) start.ArgumentList.Add(a);
        using var process = Process.Start(start)!;
        var err = process.StandardError.ReadToEndAsync();
        var lines = process.StandardOutput.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries);
        process.WaitForExit();
        _ = err.Result;
        return lines.Select(l => l.Split(','))
                    .Where(p => p.Length >= 2 && p[0] != "N/A")
                    .Select(p => (double.Parse(p[0], CultureInfo.InvariantCulture), p[1] == "N/A" ? 0 : double.Parse(p[1], CultureInfo.InvariantCulture)))
                    .OrderBy(p => p.Item1).ToList();
    }

    /// <summary> Video: every frame once, no gap or overlap beyond one frame (24 fps). </summary>
    private static void AssertContinuousVideo(string joined, int expectedFrames)
    {
        var packets = Packets(joined);
        packets.Should().HaveCount(expectedFrames, "every source frame appears exactly once");
        var frame = 1.0 / 24;
        for (var i = 1; i < packets.Count; i++)
        {
            var gap = packets[i].Pts - packets[i - 1].Pts;
            gap.Should().BeInRange(frame - 0.002, frame + 0.002, $"frames {i - 1}→{i} at {packets[i].Pts:0.000} join without a gap or overlap");
        }
    }

    [FfmpegFact]
    public async Task Direct_stream_copy_and_audio_renditions_join_across_paced_runs()
    {
        var (input, plan, _) = Clip();
        await using var executor = NewExecutor();
        await using var engine = NewEngine(executor);
        var set = engine.Open(new PlaybackStreamSetRequest
        {
            OwnerId = "ps_ds", Input = input, Plan = plan, FfmpegSignature = Signature,
            Video = [new VideoRenditionRequest("orig", Copy: new VideoCopySpec())],
            Audio = [new AudioRenditionSpec { StreamIndex = 1, Mode = AudioRenditionMode.Copy }, new AudioRenditionSpec { StreamIndex = 2, Mode = AudioRenditionMode.Aac }],
            InitialAudioStreamIndex = 2,
        });
        var video = set.Video[0];
        var ac3 = set.Audio.Single(a => a.AudioStreamIndex == 2);
        var aac = set.Audio.Single(a => a.AudioStreamIndex == 1);

        // Video and the AC-3→AAC rendition are produced by one demuxing ffmpeg on POSIX.
        await EngineTestSupport.WaitUntilAsync(() => !executor.Works.IsEmpty, "the stream set is primed at open");
        var primed = executor.Works.First();
        primed.Primary.Key.Should().Be(video.Key);
        if (!OperatingSystem.IsWindows())
        {
            primed.Secondary.Should().NotBeNull("the copied video and the AAC-encoded audio start together");
            primed.Secondary!.Key.Should().Be(ac3.Key);
        }

        var dir = media.NewDirectory("ds");
        var videoFile = await PlayAsync(engine, set, video, Path.Combine(dir, "video.mp4"));
        AssertContinuousVideo(videoFile, 60 * 24);

        engine.Seek(set, 0);
        foreach (var audio in new[] { ac3, aac })
        {
            var joined = await PlayAsync(engine, set, audio, Path.Combine(dir, $"audio{audio.AudioStreamIndex}.mp4"));
            var packets = Packets(joined);
            for (var i = 1; i < packets.Count; i++)
                (packets[i].Pts - packets[i - 1].Pts).Should().BeApproximately(1024.0 / 48000, 0.0005, $"audio {audio.AudioStreamIndex} is continuous at {packets[i].Pts:0.000}");
            packets[^1].Pts.Should().BeGreaterThan(10 + plan.Duration - 0.1);
            // Each segment starts on the 1024-sample grid within half a frame of the video boundary.
            var defaults = Fmp4InitParser.Parse(File.ReadAllBytes(engine.Cache.InitPath(audio.Key))).Track.Defaults;
            for (var n = 1; n < plan.Count; n++)
            {
                var first = PlaybackTestMedia.Samples(engine.Cache.SegmentPath(audio.Key, n), defaults)[0];
                (first.Dts / 48000.0 - PlaybackTimeline.MediaTimeOffsetSeconds).Should().BeApproximately(plan.Boundaries[n], 0.0107 + 1e-6, $"audio {audio.AudioStreamIndex} segment {n}");
                ((first.Dts - 480_000) % 1024).Should().Be(0, "frames sit on the global 1024-sample grid (+10 s offset)");
            }
        }
        await engine.CloseAsync(set);
        executor.Inner.RunningProcessIds.Should().BeEmpty();
    }

    [FfmpegFact]
    public async Task A_copy_run_restarts_at_k_after_a_seek_with_byte_identical_segments()
    {
        var (input, plan, _) = Clip();
        var reference = media.NewDirectory("ref");
        var full = await PlaybackFfmpegRunner.RunAsync(PlaybackBinaries.FfmpegPath, FfmpegPlaybackArgs.VideoCopyRun(input, plan, 0, new VideoCopySpec()), new DirectorySegmentSink(reference), CancellationToken.None);
        full.Primary.Issues.Should().BeEmpty();

        await using var executor = NewExecutor();
        await using var engine = NewEngine(executor);
        var set = engine.Open(new PlaybackStreamSetRequest
        {
            OwnerId = "ps_seek", Input = input, Plan = plan, FfmpegSignature = Signature,
            Video = [new VideoRenditionRequest("orig", Copy: new VideoCopySpec())],
        });
        var video = set.Video[0];
        (await engine.GetSegmentAsync(set, video, 0, CancellationToken.None)).Dispose();
        (await engine.GetSegmentAsync(set, video, 1, CancellationToken.None)).Dispose();

        var k = plan.SegmentAt(45);
        engine.Seek(set, 45);
        // The old run waits paced at the 12 s window end, under 30 s (RunReachSeconds) before k. A request for k that reaches the
        // scheduler before the tick that applies the seek keeps that run alive — it is within reach, so it remuxes on to k (correct,
        // and cheap) — and no run starts at k, the very run this test checks for (a race on a heavily loaded host). The seek's tick
        // stops it (nothing needs it) and starts the new window's run at k; the request comes after that.
        await EngineTestSupport.WaitUntilAsync(() => engine.GetMetrics().Jobs.All(j => j.Key != video.Key || j.Start >= k), "the seek stopped the run nothing needs");
        using (var atK = await engine.GetSegmentAsync(set, video, k, CancellationToken.None)) atK.Outcome.Should().Be(SegmentWaitOutcome.Ready);
        for (var n = k + 1; n < Math.Min(k + 3, plan.Count); n++) (await engine.GetSegmentAsync(set, video, n, CancellationToken.None)).Dispose();

        executor.Works.Should().Contain(w => w.Primary.Key == video.Key && w.Start == k && w.Continuous, "a new continuous run started at the seek target");
        for (var n = k; n < Math.Min(k + 3, plan.Count); n++)
            File.ReadAllBytes(engine.Cache.SegmentPath(video.Key, n)).Should().Equal(File.ReadAllBytes(Path.Combine(reference, $"{n}.m4s")), $"segment {n} from the restarted run");
        File.ReadAllBytes(engine.Cache.InitPath(video.Key)).Should().Equal(File.ReadAllBytes(Path.Combine(reference, "init.mp4")));
        engine.StateOf(set, video, plan.SegmentAt(20)).Should().NotBe(SegmentState.Ready, "the old run stopped: nothing between the window and the seek target was produced");
    }

    [FfmpegFact]
    public async Task Transcode_chunks_join_frame_exactly()
    {
        var (input, _, plan) = Clip();
        await using var executor = NewExecutor();
        await using var engine = NewEngine(executor, o => o.LaterChunkSeconds = 10);
        var rung = new VideoTranscodeSpec { Encoder = PlaybackEncoders.Libx264, Width = 320, Height = 180, Bitrate = 600_000, Level = "3.0" };
        var set = engine.Open(new PlaybackStreamSetRequest
        {
            OwnerId = "ps_tc", Input = input, Plan = plan, FfmpegSignature = Signature,
            Video = [new VideoRenditionRequest("180", Transcode: rung)],
        });
        var video = set.Video[0];
        var joined = await PlayAsync(engine, set, video, Path.Combine(media.NewDirectory("tc"), "rung.mp4"));
        AssertContinuousVideo(joined, 60 * 24);

        var works = executor.Works.Where(w => w.Primary.Key == video.Key).ToList();
        works.Count.Should().BeGreaterThanOrEqualTo(4, "the rung is produced by several independent chunks");
        // A chunk starts at the first segment it must produce — a copy boundary, or a sub-boundary
        // decoded from its copy segment's keyframe — so no chunk ever encodes a segment that was already Ready.
        works.Skip(1).Should().OnlyContain(w => works.Any(o => o.End == w.Start) || plan.ChunkStart[w.Start], "each chunk starts where another ended or on a copy boundary");
        engine.GetMetrics().Counters.TranscodeSegmentsDiscarded.Should().Be(0, "no Ready segment is encoded again");
        works[0].End.Should().BeLessThanOrEqualTo(works[0].Start + 3, "the first chunk is small");
        engine.GetMetrics().Counters.JobsFailed.Should().Be(0);
    }

    [FfmpegFact]
    public async Task Two_sessions_share_one_real_encode()
    {
        var (input, _, plan) = Clip();
        await using var executor = NewExecutor();
        await using var engine = NewEngine(executor);
        var rung = new VideoTranscodeSpec { Encoder = PlaybackEncoders.Libx264, Width = 320, Height = 180, Bitrate = 600_000, Level = "3.0" };
        PlaybackStreamSetRequest Request(string owner) => new()
        {
            OwnerId = owner, Input = input, Plan = plan, FfmpegSignature = Signature,
            Video = [new VideoRenditionRequest("180", Transcode: rung)], StartSeconds = 30,
        };
        var a = engine.Open(Request("ps_a"));
        var b = engine.Open(Request("ps_b"));
        var k = plan.SegmentAt(30);
        var results = await Task.WhenAll(engine.GetSegmentAsync(a, a.Video[0], k, CancellationToken.None), engine.GetSegmentAsync(b, b.Video[0], k, CancellationToken.None));
        results.Should().OnlyContain(r => r.Outcome == SegmentWaitOutcome.Ready);
        results[0].Length.Should().Be(results[1].Length);
        foreach (var r in results) r.Dispose();
        executor.Covering(a.Video[0].Key, k).Should().Be(1, "one encode served both sessions");
    }

    [FfmpegFact]
    public async Task A_corrupt_source_is_requeued_then_fails_boundedly()
    {
        var dir = media.NewDirectory("corrupt");
        var path = Path.Combine(dir, "Broken Title (2021).mkv");
        var random = new Random(7);
        var bytes = new byte[512 * 1024];
        random.NextBytes(bytes);
        await File.WriteAllBytesAsync(path, bytes);
        var input = new PlaybackInput(new SourceVersion(31, bytes.Length, new FileInfo(path).LastWriteTimeUtc.Ticks), path);
        var plan = EngineTestSupport.CopyPlan(segments: 6, every: 5);

        await using var executor = NewExecutor();
        await using var engine = NewEngine(executor, o => o.FailureLimit = 3);
        var set = engine.Open(new PlaybackStreamSetRequest
        {
            OwnerId = "ps_bad", Input = input, Plan = plan, FfmpegSignature = Signature,
            Video = [new VideoRenditionRequest("180", Transcode: new VideoTranscodeSpec { Encoder = PlaybackEncoders.Libx264, Width = 320, Height = 180, Bitrate = 600_000, Level = "3.0" })],
        });
        var clock = Stopwatch.StartNew();
        using var result = await engine.GetSegmentAsync(set, set.Video[0], 0, CancellationToken.None);
        clock.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(20), "a waiter is never held beyond the wait timeout");
        result.Outcome.Should().Be(SegmentWaitOutcome.Failed);
        executor.Covering(set.Video[0].Key, 0).Should().Be(3, "re-queued until the failure limit");
        executor.Outcomes.Should().OnlyContain(o => o.Kind == ChunkOutcomeKind.Failed);
        // Encode-ahead may have tried segment 1 meanwhile (also failing); closing leaves nothing running.
        await engine.CloseAsync(set);
        executor.Inner.RunningProcessIds.Should().BeEmpty();
    }

    [FfmpegFact]
    public async Task No_ffmpeg_survives_disposal()
    {
        var (input, plan, twoLevel) = Clip();
        var executor = NewExecutor();
        var engine = NewEngine(executor);
        var copy = engine.Open(new PlaybackStreamSetRequest
        {
            OwnerId = "ps_copy", Input = input, Plan = plan, FfmpegSignature = Signature,
            Video = [new VideoRenditionRequest("orig", Copy: new VideoCopySpec())],
            Audio = [new AudioRenditionSpec { StreamIndex = 2, Mode = AudioRenditionMode.Aac }],
        });
        var rung = engine.Open(new PlaybackStreamSetRequest
        {
            OwnerId = "ps_rung", Input = input, Plan = twoLevel, FfmpegSignature = Signature,
            Video = [new VideoRenditionRequest("180", Transcode: new VideoTranscodeSpec { Encoder = PlaybackEncoders.Libx264, Width = 320, Height = 180, Bitrate = 600_000, Level = "3.0" })],
        });
        (await engine.GetSegmentAsync(copy, copy.Video[0], 0, CancellationToken.None)).Dispose();
        (await engine.GetSegmentAsync(rung, rung.Video[0], 0, CancellationToken.None)).Dispose();
        // The copy run now waits (paced) at the window end with ffmpeg blocked on its pipe.
        await EngineTestSupport.WaitUntilAsync(() => engine.GetMetrics().PacedRuns > 0, "a copy run is paced");
        executor.Inner.RunningProcessIds.Should().NotBeEmpty();
        var started = executor.Inner.StartedProcessIds.ToList();

        await engine.DisposeAsync();
        await executor.DisposeAsync();
        executor.Inner.RunningProcessIds.Should().BeEmpty();
        foreach (var pid in started) ProcessIsGone(pid).Should().BeTrue($"ffmpeg {pid} was killed and reaped");
        ChildFfmpegProcesses(media.Directory).Should().BeEmpty("no ffmpeg child of the test process reading the clip survives");
    }

    private static bool ProcessIsGone(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return process.HasExited || !process.ProcessName.Contains("ffmpeg", StringComparison.OrdinalIgnoreCase);
        }
        catch (ArgumentException)
        {
            return true;
        }
    }

    /// <summary>
    ///     ffmpeg processes whose parent is this test process and whose arguments mention <paramref name="marker"/> (other
    ///     test collections may run their own ffmpeg in parallel). POSIX <c>ps</c>; empty elsewhere.
    /// </summary>
    private static List<string> ChildFfmpegProcesses(string marker)
    {
        if (OperatingSystem.IsWindows()) return [];
        var start = new ProcessStartInfo("ps") { RedirectStandardOutput = true, UseShellExecute = false };
        foreach (var a in new[] { "-axo", "pid=,ppid=,args=" }) start.ArgumentList.Add(a);
        using var ps = Process.Start(start)!;
        var lines = ps.StandardOutput.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries);
        ps.WaitForExit();
        var self = Environment.ProcessId.ToString(CultureInfo.InvariantCulture);
        return lines.Select(l => l.Trim().Split(' ', 3, StringSplitOptions.RemoveEmptyEntries))
                    .Where(p => p.Length == 3 && p[1] == self && p[2].Contains("ffmpeg", StringComparison.OrdinalIgnoreCase) && p[2].Contains(marker, StringComparison.Ordinal))
                    .Select(p => string.Join(' ', p)).ToList();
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

    /// <summary> Records every chunk's range; otherwise the real executor. </summary>
    private sealed class RangeRecordingExecutor(IChunkExecutor inner) : IChunkExecutor
    {
        public ConcurrentQueue<(int Start, int End)> Chunks { get; } = new();
        public string Name => inner.Name;

        public Task<ChunkOutcome> ExecuteAsync(ChunkWork work, ISegmentSink primary, ISegmentSink? secondary, CancellationToken cancellationToken)
        {
            Chunks.Enqueue((work.Start, work.End));
            return inner.ExecuteAsync(work, primary, secondary, cancellationToken);
        }

        public void GiveUp(ChunkWork work, TimeSpan silent) => inner.GiveUp(work, silent);
    }

    /******************************************************************
     *  Late starts a whole segment past the boundary
     ******************************************************************/

    [FfmpegTheory]
    [InlineData("longgop16-600.ts")]
    [InlineData("longgop20-600.ts")]
    public async Task A_fixed_plan_ts_whose_gops_outlast_preroll_plus_a_segment_grows_its_preroll_and_never_fails(string name)
    {
        // With GOPs over preroll + segment (8 + 4 s) the decode starts at a keyframe at or after the NEXT boundary: the start lands
        // a whole segment late. That is a preroll miss and must grow the preroll — never a failure (the chunk would fail with the
        // same preroll until 503 for good) and never an unreliable forced IDR (the rung would be switched to 1-segment chunks with a
        // healthy encoder re-tested).
        var path = media.Get(name);
        var probe = await new FfprobeMediaProbe(new FfprobeService()).ProbeAsync(path, LibraryFileKind.Video, CancellationToken.None);
        var file = new LibraryFile { Path = path };
        probe.Facts!.ApplyTo(file);
        var source = PlaybackSource.From(file);
        var origin = source.TimelineOrigin;
        var plan = SegmentPlanner.Plan(null, source.TimelineEnd, SegmentPlanMode.TwoLevel, source.FrameRate, source.StartTimeSeconds,
                                       origin: origin, seekBySearch: PlaybackTimeline.SeeksBySearch(source.Container));
        plan.Mode.Should().Be(SegmentPlanMode.Fixed);
        var keyframes = PlaybackTestMedia.ProbeKeyframes(path).Select(k => k - origin).ToArray();
        // Precondition: some boundary's decode (from the keyframe after its 8 s preroll) begins at or past the next boundary.
        var far = Enumerable.Range(1, plan.Count - 2)
                            .Where(k => keyframes.FirstOrDefault(x => x >= plan.Boundaries[k] - FfmpegPlaybackArgs.FixedSeekPreroll - 0.2, double.MaxValue) >= plan.Boundaries[k + 1] - 0.01)
                            .ToList();
        far.Should().NotBeEmpty("the clip must land a whole segment late");
        var rung = new VideoTranscodeSpec { Encoder = PlaybackEncoders.Libx264, Width = 320, Height = 180, Bitrate = 400_000, Level = "3.0" };
        var frame = 1 / source.FrameRate!.Value;

        PlaybackEngine NewEngine(IChunkExecutor executor, string label) => new(new PlaybackEngineOptions
        {
            TickInterval = TimeSpan.FromMilliseconds(40), WindowAheadSeconds = 12, WindowBehindSeconds = 6, RetryDelay = TimeSpan.FromMilliseconds(50),
            SegmentWaitTimeout = TimeSpan.FromSeconds(40), FirstChunkMaxSeconds = 8, LaterChunkSeconds = 12,
        }, executor, () => Path.Combine(_cache, name + "-" + label), () => new SchedulerLimits(2, 8), () => 1L << 30);

        async Task PlayAsync(PlaybackEngine engine, int from, int count, string owner)
        {
            var set = engine.Open(new PlaybackStreamSetRequest
            {
                OwnerId = owner, Input = media.Input(name, fileId: 71), Plan = plan, FfmpegSignature = "test-ffmpeg",
                Video = [new VideoRenditionRequest("180", Transcode: rung)], StartSeconds = plan.Boundaries[from],
            });
            var video = set.Video[0];
            var init = await ReadAsync(await engine.GetInitAsync(set, video, CancellationToken.None), "init");
            var track = Fmp4InitParser.Parse(init).Track;
            for (var n = from; n < Math.Min(plan.Count, from + count); n++)
            {
                engine.ReportProgress(set, plan.Boundaries[n], PlaybackClientState.Playing);
                var bytes = await ReadAsync(await engine.GetSegmentAsync(set, video, n, CancellationToken.None), $"segment {n}");
                var scratch = Path.Combine(_cache, Guid.NewGuid().ToString("N") + ".m4s");
                await File.WriteAllBytesAsync(scratch, bytes);
                var samples = PlaybackTestMedia.Samples(scratch, track.Defaults);
                samples[0].IsSync.Should().BeTrue();
                ((double)samples[0].Pts / track.Timescale - PlaybackTimeline.MediaTimeOffsetSeconds).Should().BeApproximately(plan.Boundaries[n], 1.5 * frame, $"segment {n} starts on its boundary");
            }
        }

        // 1. Playing from the start: multi-segment encode-ahead chunks meet far boundaries before any preroll was learned.
        await using (var real = new LocalChunkExecutor(new LocalChunkExecutorOptions { Priority = null }))
        {
            var recording = new RangeRecordingExecutor(real);
            await using var engine = NewEngine(recording, "seq");
            await PlayAsync(engine, 0, Math.Min(plan.Count, far.Max() + 6), "ps_gop_seq");
            var counters = engine.GetMetrics().Counters;
            counters.SeekPrerollEscalations.Should().BeGreaterThan(0, "a late start grew the preroll");
            counters.JobsFailed.Should().Be(0, "a late start is a lesson, never a failure");
            counters.WaitFailures.Should().Be(0);
            var chunks = recording.Chunks.ToList();
            var lateAt = chunks.FindIndex(c => c.End - c.Start >= 2 && far.Contains(c.Start));
            lateAt.Should().BeGreaterThanOrEqualTo(0, "a multi-segment chunk started at a far boundary");
            // Measured: after the late start's retry, encode-ahead goes on in 3-segment chunks ([13,15) [15,18) …); had the rung been
            // switched to 1-segment chunks, every later chunk would be a single segment.
            chunks.Skip(lateAt + 1).TakeLast(4).Where(c => c.End < plan.Count).Should().Contain(c => c.End - c.Start >= 2,
                $"the rung kept multi-segment chunks: a preroll miss is not an unreliable forced IDR ({string.Join(" ", chunks.Select(c => $"[{c.Start},{c.End})"))})");
        }

        // 2. A cold seek straight to a far boundary (fresh cache, nothing learned).
        await using (var real = new LocalChunkExecutor(new LocalChunkExecutorOptions { Priority = null }))
        await using (var engine = NewEngine(real, "seek"))
        {
            await PlayAsync(engine, far[0], 4, "ps_gop_seek");
            engine.GetMetrics().Counters.JobsFailed.Should().Be(0);
        }
    }

    [Fact]
    public async Task A_producer_never_runs_on_a_file_whose_size_or_time_changed()
    {
        // The executor's own on-disk check: the work names a file version; a file replaced in place before the library noticed
        // is reported, and no process starts.
        var path = Path.Combine(media.NewDirectory("changed-file"), "Changed In Place (2018).mkv");
        await File.WriteAllBytesAsync(path, new byte[2048]);
        var info = new FileInfo(path);
        var plan = EngineTestSupport.CopyPlan(segments: 4);
        await using var executor = new LocalChunkExecutor(binaries: new TestPlaybackBinaries { Ffmpeg = Path.Combine(media.Directory, "no-such-ffmpeg") });
        ChunkWork Work(SourceVersion version)
        {
            var input = new PlaybackInput(version, path);
            return new ChunkWork { Id = ChunkWork.NewId(), Primary = RenditionDescriptor.ForTranscode(input, plan, EngineTestSupport.Rung(), "ffmpeg test"), Start = 0, End = 1,
                                   ScratchDirectory = media.NewDirectory("changed-scratch") };
        }
        var sink = new Snacks.MediaServer.Playback.Fmp4.DirectorySegmentSink(media.NewDirectory("changed-out"));

        var bigger = await executor.ExecuteAsync(Work(new SourceVersion(1, info.Length + 1, info.LastWriteTimeUtc.Ticks)), sink, null, CancellationToken.None);
        bigger.Kind.Should().Be(ChunkOutcomeKind.SourceChanged);
        var touched = await executor.ExecuteAsync(Work(new SourceVersion(1, info.Length, info.LastWriteTimeUtc.Ticks - 1)), sink, null, CancellationToken.None);
        touched.Kind.Should().Be(ChunkOutcomeKind.SourceChanged);
        executor.StartedProcessIds.Should().BeEmpty("nothing was started for a changed file");

        // The same work on the version on disk gets as far as starting ffmpeg (absent here): a failure, not a change.
        var same = await executor.ExecuteAsync(Work(new SourceVersion(1, info.Length, info.LastWriteTimeUtc.Ticks)), sink, null, CancellationToken.None);
        same.Kind.Should().Be(ChunkOutcomeKind.Failed);
    }
}
