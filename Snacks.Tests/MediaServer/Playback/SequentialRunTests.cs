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
///     Sequential runs: sources whose keyframes are minutes apart — a one-keyframe film, a long screen recording. A fixed plan built
///     from their index knows where each boundary's decoding starts, the keyframe at 0 included (a chunk past the first minute must
///     never read too little and encode nothing). A chunk that must decode a long lead before its first frame is a sequential run to
///     the plan's end, paced at the window end like a copy run, so the lead is decoded once and not once per 30 s chunk.
///     <list type="bullet">
///         <item>The stall watchdog counts decode progress and never derives a lead's time from the measured encode speed; a paced
///               run takes no producing slot and is never preempted during its lead; one run passes through cached segments; a
///               run ends at the next close keyframe; an unindexed source waits for its index, and every failure loop is bounded.</item>
///         <item>A quality step-down keeps the lead decode for a grace period, from where the viewer is; requests learn it is being
///               prepared, and both inits answer like their segment; a quality the player left during its lead never decodes beside
///               the one it waits for, and one its client polls is never left.</item>
///         <item>An estimate counts down, follows the current decode speed and is dropped when its producer stops moving;
///               "preparing" ends with its producer, whatever ends it; a run's side file never outlives the server.</item>
///     </list>
///     Fake executor (the scheduler's clock often driven by the test; holds and early marks run on real time) and, for the
///     executor's argv and side files, a stand-in ffmpeg; synthetic names only.
/// </summary>
public sealed class SequentialRunTests : IDisposable
{
    private readonly string _work = Directory.CreateTempSubdirectory("snacks-sequential-").FullName;
    private readonly List<Task> _pacedWrites = [];

    public void Dispose()
    {
        foreach (var write in _pacedWrites) _ = write.ContinueWith(t => t.Exception, TaskScheduler.Default);
        foreach (var task in _leftovers) _ = task.ContinueWith(t => t.Exception, TaskScheduler.Default);
        try { Directory.Delete(_work, recursive: true); } catch { /* best effort */ }
    }

    private string Cache(string label) => Path.Combine(_work, label);

    private static KeyframeIndex Index(params double[] keyframes) => new()
    {
        FileId = 1, Size = 1, Mtime = 1, Source = KeyframeIndexSource.PacketScan, Keyframes = keyframes,
    };

    /// <summary> The plan of a 3700 s film with one keyframe, at 0 (fixed 4 s boundaries; each seeks from that keyframe). </summary>
    private static SegmentPlan OneKeyframe(double duration = 3700, SegmentPlannerOptions? options = null)
        => SegmentPlanner.Plan(Index(0), duration, SegmentPlanMode.Fixed, 24, options: options);

    private static string Arg(PlaybackRun run, string name) => run.Arguments.Arguments[run.Arguments.Arguments.ToList().IndexOf(name) + 1];

    private static string Seconds(double t) => t.ToString("0.000000", CultureInfo.InvariantCulture);

    private static bool Paced(PlaybackEngine engine, FakeRun run) => engine.GetMetrics().Jobs.Any(j => j.Id == run.Work.Id && j.Paced);

    /// <summary> Writes <paramref name="run"/>'s segments from <paramref name="from"/> until its sink paces it; returns the last segment written. </summary>
    private async Task<int> FillUntilPacedAsync(PlaybackEngine engine, FakeRun run, int from)
    {
        for (var n = from; n < run.Work.End; n++)
        {
            var write = run.WriteAsync(n);
            await EngineTestSupport.WaitUntilAsync(() => write.IsCompleted || Paced(engine, run), $"segment {n} written or the run paced");
            if (!write.IsCompleted)
            {
                _pacedWrites.Add(write);
                return n;
            }
            await write;
        }
        throw new InvalidOperationException("The run reached its end without being paced.");
    }

    /// <summary> Writes segments <paramref name="from"/> … <paramref name="to"/>; only the last may be left paced in the sink. </summary>
    private async Task WriteThroughAsync(PlaybackEngine engine, FakeRun run, int from, int to)
    {
        for (var n = from; n <= to; n++)
        {
            var write = run.WriteAsync(n);
            await EngineTestSupport.WaitUntilAsync(() => write.IsCompleted || Paced(engine, run), $"segment {n} written or the run paced");
            if (write.IsCompleted)
            {
                await write;
                continue;
            }
            n.Should().Be(to, "the run produces up to the segment requested before it waits again");
            _pacedWrites.Add(write);
        }
    }

    [Fact]
    public async Task A_start_far_into_a_one_keyframe_film_is_one_paced_run_to_the_end_not_a_chunk_per_30_s()
    {
        var fake = new FakeChunkExecutor();
        await using var engine = EngineTestSupport.Engine(fake, Cache("run"), configure: o => o.ChunkSplitSeconds = 0.01);
        var plan = OneKeyframe();
        var set = engine.Open(EngineTestSupport.RungRequest(plan, start: 1600, owner: "ps_run"));
        var first = engine.GetSegmentAsync(set, set.Video[0], 400, CancellationToken.None);
        var run = await fake.NextAsync();
        run.Work.Start.Should().Be(400);
        run.Work.End.Should().Be(plan.Count, "a start 1600 s past the keyframe it decodes from runs on to the plan's end");
        engine.GetMetrics().Counters.SequentialRuns.Should().Be(1);

        // It fills the window (1600 + 130 s: up to segment 432, which starts at 1728 s) and then waits in its sink.
        var last = await FillUntilPacedAsync(engine, run, 400);
        using (var segment = await first) segment.Outcome.Should().Be(SegmentWaitOutcome.Ready);
        last.Should().Be(plan.SegmentAt(1600 + 130), "paced at the window end, as a copy run");
        for (var i = 0; i < 5; i++) engine.Tick();
        fake.Runs.Should().ContainSingle("the window is the run's: no encode-ahead chunk beside it decodes the film again");

        // A request a few segments past where it paused (within a run's reach) resumes it — not a new chunk split off there, which
        // would decode the 1700 s lead again. (ChunkSplitSeconds is tiny here: a bounded chunk would be split at once.)
        var near = engine.GetSegmentAsync(set, set.Video[0], last + 7, CancellationToken.None);
        await EngineTestSupport.WaitUntilAsync(() => _pacedWrites[^1].IsCompleted, "the paced write returns: the run produces again");
        await WriteThroughAsync(engine, run, last + 1, last + 7);
        using (var segment = await near) segment.Outcome.Should().Be(SegmentWaitOutcome.Ready);
        fake.Runs.Should().ContainSingle("the run reached the request itself");

        // The viewer plays on: the run follows the window (paced again further on), still the only producer.
        engine.ReportProgress(set, 1700, PlaybackClientState.Paused);
        if (_pacedWrites[^1] is { IsCompleted: false } held) await held.WaitAsync(TimeSpan.FromSeconds(5));
        var further = await FillUntilPacedAsync(engine, run, last + 8);
        further.Should().Be(plan.SegmentAt(1700 + 130));
        fake.Runs.Should().ContainSingle();
        run.Cancelled.Should().BeFalse();
        await engine.CloseAsync(set);
        await EngineTestSupport.WaitUntilAsync(() => engine.GetMetrics().Jobs.Count == 0, "the run is finished");
        // Its wall time was mostly waiting in its sink, and its start mostly decoding the lead: neither measures the encoder.
        var counters = engine.GetMetrics().Counters;
        counters.AverageTranscodeSpeed.Should().BeNull("a paced run's media ÷ wall time is the viewer's pace, not the encoder's speed");
        counters.AverageTranscodeFirstSegmentSeconds.Should().BeNull("a start that decoded a 1600 s lead says nothing about the next session's first segment");
    }

    [Theory]
    [InlineData(50.0, 60.0)]          // keyframes 50 s apart: every lead is under the threshold — 30 s chunks, as before
    [InlineData(1e9, 0.0)]            // one keyframe, sequential runs turned off
    public async Task A_lead_under_the_threshold_or_with_runs_off_keeps_ordinary_chunks(double every, double threshold)
    {
        var fake = new FakeChunkExecutor();
        await using var engine = EngineTestSupport.Engine(fake, Cache("chunks-" + every), configure: o => o.SequentialLeadSeconds = threshold);
        var keyframes = every > 3700 ? new[] { 0.0 } : Enumerable.Range(0, (int)(3700 / every)).Select(i => i * every).ToArray();
        var plan = SegmentPlanner.Plan(Index(keyframes), 3700, SegmentPlanMode.Fixed, 24);
        var set = engine.Open(EngineTestSupport.RungRequest(plan, start: 1620, owner: "ps_chunks"));
        var first = engine.GetSegmentAsync(set, set.Video[0], plan.SegmentAt(1620), CancellationToken.None);
        var run = await fake.NextAsync();
        (run.Work.End - run.Work.Start).Should().BeLessThanOrEqualTo(2, "a first chunk of one or two segments");
        engine.GetMetrics().Counters.SequentialRuns.Should().Be(0);
        await run.WriteAsync(run.Work.Start);
        using (var segment = await first) segment.Outcome.Should().Be(SegmentWaitOutcome.Ready);
        await engine.CloseAsync(set);
    }

    [Fact]
    public async Task A_chunk_decoding_a_long_lead_is_not_killed_as_stalled_before_its_first_segment()
    {
        // 0.2 s segments: the ordinary stall allowance of a first chunk is 3 × its longest segment at an unknown speed (≈ 0.6 s,
        // StallTimeout 0.3 s here). A start 300 s past its keyframe writes nothing while ffmpeg decodes those 300 s: it gets that long
        // on top (at most MaxStallTimeout) — a bounded chunk here (sequential runs only from 10,000 s of lead), so the only difference
        // between the two chunks is the lead.
        var options = new SegmentPlannerOptions { FixedSegment = 0.2 };
        var fake = new FakeChunkExecutor();
        await using var engine = EngineTestSupport.Engine(fake, Cache("stall"), configure: o =>
        {
            o.StallTimeout = TimeSpan.FromMilliseconds(300);
            o.SequentialLeadSeconds = 10_000;
            o.SegmentWaitTimeout = TimeSpan.FromSeconds(30);
        });
        var longLead = engine.Open(EngineTestSupport.RungRequest(OneKeyframe(600, options), start: 300, owner: "ps_lead", fileId: 2));
        var waiting = engine.GetSegmentAsync(longLead, longLead.Video[0], longLead.Plan.SegmentAt(300), CancellationToken.None);
        var decoding = await fake.NextAsync();
        (decoding.Work.End - decoding.Work.Start).Should().BeLessThanOrEqualTo(2, "a first chunk of one or two 0.2 s segments");

        // The control: the same segments from a dense index (each boundary its own keyframe) — no lead, the ordinary allowance.
        var dense = SegmentPlanner.Plan(Index(Enumerable.Range(0, 3000).Select(i => i * 0.2).ToArray()), 600, SegmentPlanMode.Fixed, 24, options: options);
        var noLead = engine.Open(EngineTestSupport.RungRequest(dense, start: 300, owner: "ps_nolead", fileId: 3));
        var other = engine.GetSegmentAsync(noLead, noLead.Video[0], dense.SegmentAt(300), CancellationToken.None);
        var silent = await fake.NextAsync();
        FfmpegPlaybackArgs.DecodeLead(dense, silent.Work.Start).Should().BeLessThan(0.3);

        await EngineTestSupport.WaitUntilAsync(() => silent.Cancelled, "the chunk without a lead is stopped as stalled", TimeSpan.FromSeconds(10));
        await Task.Delay(1500);                                            // more than twice the ordinary allowance past it
        decoding.Cancelled.Should().BeFalse("300 s of lead are still being decoded");
        await decoding.WriteAsync(decoding.Work.Start);
        using (var segment = await waiting) segment.Outcome.Should().Be(SegmentWaitOutcome.Ready);
        _ = other.ContinueWith(t => t.Exception, TaskScheduler.Default);
        await engine.CloseAsync(longLead);
        await engine.CloseAsync(noLead);
    }

    private double _clock = 1000;

    private double Clock => Volatile.Read(ref _clock);

    private void Advance(double seconds) => Interlocked.Exchange(ref _clock, Volatile.Read(ref _clock) + seconds);

    private static bool Alive(PlaybackEngine engine, FakeRun run) => engine.GetMetrics().Jobs.Any(j => j.Id == run.Work.Id);

    /// <summary> Waits until a request the test cancelled has ended (its waiter is gone). </summary>
    private static async Task DroppedAsync(Task<PlaybackFileResult> request)
    {
        try { (await request).Dispose(); }
        catch (OperationCanceledException) { /* dropped */ }
    }

    /// <summary> The next run started for <paramref name="key"/> (runs of other renditions — leftovers of a closed session — skipped). </summary>
    private static async Task<FakeRun> NextForAsync(FakeChunkExecutor fake, string key)
    {
        while (true)
        {
            var run = await fake.NextAsync();
            if (run.Work.Primary.Key == key) return run;
        }
    }

    /// <summary>
    ///     Raises the engine's measured average encode speed: a dense plan's first chunk (8 s of media) written in 0.01 s of its clock — the
    ///     test's (<see cref="Clock"/>): the engine runs on it (<c>o.Clock = () =&gt; Clock</c>), so the speed is exact.
    ///     The chunk is always STOPPED, never completed (once it has written its segments a tick stops it, or its set's close does), and a
    ///     stopped chunk does record its speed (every ended job is marked finished, <c>PlaybackScheduler.Jobs.cs</c>). On THIS manual clock,
    ///     though, a chunk that ends before <c>Advance(0.01)</c> has zero elapsed time and records nothing — a tick between the last write
    ///     and the advance (150 ms of real time there) would fail the wait. So the scheduler's loop is held
    ///     (<see cref="PlaybackEngine.LoopGate"/>) from the chunk's start to its end, and the run is taken by its own key.
    /// </summary>
    private async Task MeasureFastEncodesAsync(PlaybackEngine engine, FakeChunkExecutor fake)
    {
        var dense = SegmentPlanner.Plan(Index(Enumerable.Range(0, 900).Select(i => i * 4.0).ToArray()), 3600, SegmentPlanMode.Fixed, 24);
        var set = engine.Open(EngineTestSupport.RungRequest(dense, owner: "ps_fast", fileId: 9));
        var first = engine.GetSegmentAsync(set, set.Video[0], 0, CancellationToken.None);
        var run = await NextForAsync(fake, set.Video[0].Key);
        using var gate = new SemaphoreSlim(0);
        engine.LoopGate = gate;                                   // no tick from here to the chunk's end
        try
        {
            for (var n = run.Work.Start; n < run.Work.End; n++) await run.WriteAsync(n);
            Advance(0.01);
            run.Complete();
            (await first).Dispose();
            await EngineTestSupport.WaitUntilAsync(() => engine.GetMetrics().Counters.AverageTranscodeSpeed > 100, "fast encodes measured");
        }
        finally
        {
            engine.LoopGate = null;
            gate.Release(1000);
        }
        await engine.CloseAsync(set);
    }

    /// <summary> A real 64×36 libx264 init (the same bytes as <c>PlacedSchedulerTests</c>' fixture). </summary>
    private static readonly byte[] SomeInit = Convert.FromBase64String(
        "AAAAHGZ0eXBpc281AAACAGlzbzVpc282bXA0MQAAAsFtb292AAAAbG12aGQAAAAAAAAAAAAAAAAAAAPoAAAAAAABAAABAAAAAAAAAAAAAAAAAQAAAAAAAAAA" +
        "AAAAAAAAAAEAAAAAAAAAAAAAAAAAAEAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAACAAAB6HRyYWsAAABcdGtoZAAAAAMAAAAAAAAAAAAAAAEAAAAA" +
        "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAQAAAAAAAAAAAAAAAAAAAAEAAAAAAAAAAAAAAAAAAEAAAAAAQAAAACQAAAAAAYRtZGlhAAAAIG1kaGQAAAAAAAAAAAAA" +
        "AAAAADAAAAAAAFXEAAAAAAAtaGRscgAAAAAAAAAAdmlkZQAAAAAAAAAAAAAAAFZpZGVvSGFuZGxlcgAAAAEvbWluZgAAABR2bWhkAAAAAQAAAAAAAAAAAAAA" +
        "JGRpbmYAAAAcZHJlZgAAAAAAAAABAAAADHVybCAAAAABAAAA73N0YmwAAACjc3RzZAAAAAAAAAABAAAAk2F2YzEAAAAAAAAAAQAAAAAAAAAAAAAAAAAAAAAA" +
        "QAAkAEgAAABIAAAAAAAAAAEMTGF2YyBsaWJ4MjY0AAAAAAAAAAAAAAAAAAAAAAAAAAAY//8AAAAtYXZjQwFCwAr/4QAWZ0LACtoR/nwEQAAAAwBAAAAMA8SJ" +
        "qAEABGjOD8gAAAAQcGFzcAAAAAEAAAABAAAAEHN0dHMAAAAAAAAAAAAAABBzdHNjAAAAAAAAAAAAAAAUc3RzegAAAAAAAAAAAAAAAAAAABBzdGNvAAAAAAAA" +
        "AAAAAAAobXZleAAAACB0cmV4AAAAAAAAAAEAAAABAAAAAAAAAAAAAAAAAAAAPXVkdGEAAAA1bWV0YQAAAAAAAAAhaGRscgAAAAAAAAAAbWRpcmFwcGwAAAAA" +
        "AAAAAAAAAAAIaWxzdA==");

    private readonly List<Task> _leftovers = [];

    private static SegmentPlan Dense() => SegmentPlanner.Plan(Index(Enumerable.Range(0, 900).Select(i => i * 4.0).ToArray()), 3600, SegmentPlanMode.Fixed, 24);

    private void Leave(Task task) => _leftovers.Add(task);

    /// <summary>
    ///     Another viewer made the 360 rung's segments 400–409; then the viewer of <paramref name="owner"/> opens both rungs at 1600 s, asks
    ///     720 (its lead decode starts) and steps down to 360 — served from the cache. Returns the left 720 run (kept by the grace) and
    ///     the 360 encode-ahead run from 410 (a lead decode nobody waits for yet).
    /// </summary>
    private async Task<(PlaybackStreamSet Set, FakeRun High, FakeRun? Ahead)> StepDownToCachedExpectingAheadAsync(PlaybackEngine engine, FakeChunkExecutor fake, string owner, bool expectAhead = true)
    {
        var plan = OneKeyframe();
        var earlier = engine.Open(EngineTestSupport.RungRequest(plan, start: 1600, owner: owner + "_earlier"));
        var made = engine.GetSegmentAsync(earlier, earlier.Video[0], 400, CancellationToken.None);
        var prefetch = await fake.NextAsync();
        for (var n = 400; n < 410; n++) await prefetch.WriteAsync(n);
        (await made).Dispose();
        await engine.CloseAsync(earlier);
        await EngineTestSupport.WaitUntilAsync(() => engine.GetMetrics().Jobs.Count == 0, "the earlier viewer's run is gone");

        var set = engine.Open(TwoRungs(plan, 1600, owner));
        var high = await fake.NextAsync();
        high.Work.Primary.Key.Should().Be(set.Video[0].Key, "open primes the first quality");
        using (var gaveUp = new CancellationTokenSource())
        {
            var top = engine.GetSegmentAsync(set, set.Video[0], 400, gaveUp.Token);
            engine.Tick();                                        // its request waits on it
            Advance(8);
            gaveUp.Cancel();
            await DroppedAsync(top);
        }
        using (var cached = await engine.GetSegmentAsync(set, set.Video[1], 400, CancellationToken.None))
            cached.Outcome.Should().Be(SegmentWaitOutcome.Ready, "the lower quality's segment is in the cache");
        FakeRun? ahead = null;
        if (expectAhead)
        {
            ahead = await NextForAsync(fake, set.Video[1].Key);
            ahead.Work.Start.Should().Be(410, "encode-ahead after the cached segments");
        }
        engine.Tick();
        return (set, high, ahead);
    }

    /******************************************************************
     *  The executor's tap and side file (a stand-in ffmpeg)
     ******************************************************************/

    /// <summary>
    ///     A stand-in ffmpeg: the option-file probe runs the real one; every other call records its argv and a copy of its forced-keyframe
    ///     file, then exits 0, exits 1, or waits to be killed (<paramref name="mode"/>).
    /// </summary>
    private string StandInRecordingKeys(string mode)
    {
        var folder = Directory.CreateDirectory(Path.Combine(_work, "bin-" + mode)).FullName;
        var script = Path.Combine(folder, "ffmpeg");
        var end = mode switch { "ok" => "exit 0", "fail" => "echo 'synthetic failure' >&2; exit 1", _ => "exec sleep 30" };
        File.WriteAllText(script, $$"""
            #!/bin/bash
            case " $* " in *"nullsrc=s=16x16"*) exec '{{PlaybackBinaries.FfmpegPath}}' "$@" ;; esac
            printf '%s\n' "$@" > '{{folder}}/argv.txt'
            keys=""; prev=""
            for a in "$@"; do [ "$prev" = "-/force_key_frames" ] && keys="${a#file:}"; prev="$a"; done
            if [ -n "$keys" ] && [ -f "$keys" ]; then cp "$keys" '{{folder}}/seen.keys'; fi
            {{end}}
            """.Replace("\r", ""));
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return script;
    }

    /// <summary> A transcode of segments 400–900 of a one-keyframe plan (a 1600 s lead, 500 forced keyframes) on a real file. </summary>
    private ChunkWork Work(bool sequential, string scratch)
    {
        var source = Path.Combine(_work, "source.mkv");
        if (!File.Exists(source)) File.WriteAllBytes(source, new byte[4096]);
        var info = new FileInfo(source);
        var input = new PlaybackInput(new SourceVersion(1, info.Length, info.LastWriteTimeUtc.Ticks), source);
        var plan = OneKeyframe();
        return new ChunkWork
        {
            Id = ChunkWork.NewId(), Primary = RenditionDescriptor.ForTranscode(input, plan, EngineTestSupport.Rung(), "ffmpeg test"),
            Start = 400, End = 900, ScratchDirectory = scratch, Sequential = sequential,
        };
    }

    private static SegmentPlan Plan(params double[] keyframes) => SegmentPlanner.Plan(Index(keyframes), 3700, SegmentPlanMode.Fixed, 24);

    /// <summary> Two transcoded rungs: 720 (loaded first: open primes it) and 360. </summary>
    private static PlaybackStreamSetRequest TwoRungs(SegmentPlan plan, double start, string owner, int fileId = 1) => new()
    {
        OwnerId = owner, Input = EngineTestSupport.Input(fileId), Plan = plan, FfmpegSignature = "ffmpeg test", StartSeconds = start,
        Video =
        [
            new VideoRenditionRequest("720", Transcode: new VideoTranscodeSpec { Encoder = PlaybackEncoders.Libx264, Width = 1280, Height = 720, Bitrate = 3_000_000, Level = "3.1" }),
            new VideoRenditionRequest("360", Transcode: EngineTestSupport.Rung()),
        ],
    };

    /// <summary> Three transcoded rungs: 1080, 720, 360. </summary>
    private static PlaybackStreamSetRequest ThreeRungs(SegmentPlan plan, double start, string owner) => new()
    {
        OwnerId = owner, Input = EngineTestSupport.Input(), Plan = plan, FfmpegSignature = "ffmpeg test", StartSeconds = start,
        Video =
        [
            new VideoRenditionRequest("1080", Transcode: new VideoTranscodeSpec { Encoder = PlaybackEncoders.Libx264, Width = 1920, Height = 1080, Bitrate = 6_000_000, Level = "4.0" }),
            new VideoRenditionRequest("720", Transcode: new VideoTranscodeSpec { Encoder = PlaybackEncoders.Libx264, Width = 1280, Height = 720, Bitrate = 3_000_000, Level = "3.1" }),
            new VideoRenditionRequest("360", Transcode: EngineTestSupport.Rung()),
        ],
    };

    private PlaybackEngine ClockedEngine(FakeChunkExecutor fake, string label, int slots = 4, Action<PlaybackEngineOptions>? configure = null)
        => EngineTestSupport.Engine(fake, Cache(label), transcodeSlots: slots, configure: o =>
        {
            o.Clock = () => Clock;
            o.StallTimeout = TimeSpan.FromSeconds(600);
            o.SegmentWaitTimeout = TimeSpan.FromSeconds(3);
            o.PreparingAnswerAfter = TimeSpan.FromMilliseconds(200);
            configure?.Invoke(o);
        });

    /// <summary> The run of <paramref name="key"/> that is still alive (the latest started), or null. </summary>
    private static FakeRun? Live(FakeChunkExecutor fake, string key) => fake.Runs.LastOrDefault(r => r.Work.Primary.Key == key && !r.Cancelled && !r.Outcome.IsCompleted);

    /// <summary> Ticks the scheduler <paramref name="times"/> times, the test clock moving <paramref name="step"/> s before each. </summary>
    private void Ticks(PlaybackEngine engine, int times, double step = 0)
    {
        for (var i = 0; i < times; i++)
        {
            if (step > 0) Advance(step);
            engine.Tick();
        }
    }

    /******************************************************************
     *  The yield's waited producer
     ******************************************************************/

    /// <summary>
    ///     Another viewer made the 360 rung's segments 400–409; then the viewer of <paramref name="owner"/> opens both rungs at 1600 s, asks
    ///     720 (its lead decode starts), gives up and steps down to 360 — served from the cache. Returns the left 720 run (kept by the grace).
    /// </summary>
    private async Task<(PlaybackStreamSet Set, FakeRun High)> StepDownToCachedAsync(PlaybackEngine engine, FakeChunkExecutor fake, string owner)
    {
        var plan = OneKeyframe();
        var earlier = engine.Open(EngineTestSupport.RungRequest(plan, start: 1600, owner: owner + "_earlier"));
        var made = engine.GetSegmentAsync(earlier, earlier.Video[0], 400, CancellationToken.None);
        var prefetch = await fake.NextAsync();
        for (var n = 400; n < 410; n++) await prefetch.WriteAsync(n);
        (await made).Dispose();
        await engine.CloseAsync(earlier);
        await EngineTestSupport.WaitUntilAsync(() => engine.GetMetrics().Jobs.All(j => j.Owner != owner + "_earlier"), "the earlier viewer's run is gone");

        var set = engine.Open(TwoRungs(plan, 1600, owner));
        var high = await fake.NextAsync();
        high.Work.Primary.Key.Should().Be(set.Video[0].Key, "open primes the first quality");
        using (var gaveUp = new CancellationTokenSource())
        {
            var top = engine.GetSegmentAsync(set, set.Video[0], 400, gaveUp.Token);
            engine.Tick();
            Advance(8);
            gaveUp.Cancel();
            await DroppedAsync(top);
        }
        using (var cached = await engine.GetSegmentAsync(set, set.Video[1], 400, CancellationToken.None))
            cached.Outcome.Should().Be(SegmentWaitOutcome.Ready, "the lower quality's segment is in the cache");
        engine.Tick();
        return (set, high);
    }

    /******************************************************************
     *  Side files only when needed
     ******************************************************************/

    /// <summary> A stand-in ffmpeg: the option-file probe runs the real one; every other call records its argv and the files in its scratch folder. </summary>
    private string StandInListingScratch(string scratch)
    {
        var folder = Directory.CreateDirectory(Path.Combine(_work, "bin-" + Path.GetFileName(scratch))).FullName;
        var script = Path.Combine(folder, "ffmpeg");
        File.WriteAllText(script, $$"""
            #!/bin/bash
            case " $* " in *"nullsrc=s=16x16"*) exec '{{PlaybackBinaries.FfmpegPath}}' "$@" ;; esac
            printf '%s\n' "$@" > '{{folder}}/argv.txt'
            ls -A '{{scratch}}' > '{{folder}}/scratch.txt'
            exit 0
            """.Replace("\r", ""));
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return script;
    }

    [Fact]
    public async Task On_a_node_a_far_start_is_an_ordinary_bounded_chunk_that_is_never_paced()
    {
        // Pacing is backpressure through the sink, which a node's chunk cannot honour: placed on a node (local encoding off) the start
        // is a chunk of at most 64 segments that runs through without waiting at the window end.
        var cluster = new Snacks.Tests.MediaServer.Realtime.PlacementCluster(Path.Combine(_work, "node-host")) { LocalEnabled = false };
        cluster.AddNode("node-a", [Snacks.Tests.MediaServer.Realtime.PlacementCluster.Encoder(PlaybackEncoders.Libx264)]);
        var fake = new FakeChunkExecutor();
        await using var engine = EngineTestSupport.Engine(fake, Cache("node"));
        engine.PlacementOverride = cluster.Placement;
        var request = EngineTestSupport.RungRequest(OneKeyframe(), start: 1600, owner: "ps_node");
        var set = engine.Open(request with { Video = [new VideoRenditionRequest("360", Transcode: EngineTestSupport.Rung(), Open: true)] });
        var first = engine.GetSegmentAsync(set, set.Video[0], 400, CancellationToken.None);
        var chunk = await fake.NextAsync();
        chunk.Work.Placement!.Remote.Should().BeTrue();
        chunk.Work.End.Should().Be(400 + Snacks.MediaServer.Realtime.NodeChunkLimits.MaxSegmentsPerChunk);
        chunk.Work.Sequential.Should().BeFalse("its producer cannot be paced: no decode tap, no forced-keyframe file");
        engine.GetMetrics().Counters.SequentialRuns.Should().Be(0, "a start placed on a node is an ordinary chunk, not counted as a run");
        for (var n = chunk.Work.Start; n < chunk.Work.End; n++)
        {
            var write = chunk.WriteAsync(n);
            await EngineTestSupport.WaitUntilAsync(() => write.IsCompleted || Paced(engine, chunk), $"segment {n} written");
            write.IsCompleted.Should().BeTrue($"segment {n}: a node's chunk is never paced");
        }
        (await first).Dispose();
        await engine.CloseAsync(set);
    }

    /******************************************************************
     *  The stall watchdog
     ******************************************************************/

    [Fact]
    public async Task A_long_lead_is_allowed_at_real_time_whatever_encode_speed_the_engine_measured()
    {
        // A lead allowed "at the measured encode speed" would, once small fast chunks raised the engine-wide average past 100×, give a
        // 300 s lead 0.3 + 300 / 800 ≈ 0.7 s and kill it mid-decode (a 4K HEVC far start, then 503 for ever). The encode speed of
        // other pictures says nothing about how fast this source decodes: the lead is allowed at real time.
        var fake = new FakeChunkExecutor();
        await using var engine = EngineTestSupport.Engine(fake, Cache("realtime"), configure: o =>
        {
            o.Clock = () => Clock;
            o.StallTimeout = TimeSpan.FromMilliseconds(300);
            o.SequentialLeadSeconds = 10_000;                     // a bounded chunk: it cannot report its decode progress
        });
        await MeasureFastEncodesAsync(engine, fake);
        var options = new SegmentPlannerOptions { FixedSegment = 0.2 };
        var set = engine.Open(EngineTestSupport.RungRequest(OneKeyframe(600, options), start: 300, owner: "ps_rt"));
        var waiting = engine.GetSegmentAsync(set, set.Video[0], set.Plan.SegmentAt(300), CancellationToken.None);
        var decoding = await NextForAsync(fake, set.Video[0].Key);
        FfmpegPlaybackArgs.DecodeLead(set.Plan, decoding.Work.Start).Should().BeApproximately(300, 0.5);

        Advance(30);                                              // 40 × what the encode average would allow, a tenth of real time
        for (var i = 0; i < 3; i++) engine.Tick();
        decoding.Cancelled.Should().BeFalse("300 s of lead at real time: 300 s are allowed, not 300 s at the encode average");
        await decoding.WriteAsync(decoding.Work.Start);
        using (var segment = await waiting) segment.Outcome.Should().Be(SegmentWaitOutcome.Ready);
        await engine.CloseAsync(set);
    }

    [Fact]
    public async Task A_lead_that_reports_no_progress_is_capped_and_the_failure_names_the_allowance_it_applied()
    {
        // Without decode progress a lead is allowed at real time — but never past MaxStallTimeout: a dead producer is stopped. The
        // failure says how long it was given (the bound it applied, not a fixed "30 s").
        var fake = new FakeChunkExecutor();
        await using var engine = EngineTestSupport.Engine(fake, Cache("cap"), configure: o =>
        {
            o.Clock = () => Clock;
            o.StallTimeout = TimeSpan.FromSeconds(1);
            o.MaxStallTimeout = TimeSpan.FromSeconds(20);
            o.SequentialLeadSeconds = 10_000;
            o.FailureLimit = 1;
            o.SegmentWaitTimeout = TimeSpan.FromSeconds(30);
            o.PreparingAnswerAfter = TimeSpan.FromSeconds(30);
        });
        var options = new SegmentPlannerOptions { FixedSegment = 0.2 };
        var set = engine.Open(EngineTestSupport.RungRequest(OneKeyframe(600, options), start: 300, owner: "ps_cap"));
        var waiting = engine.GetSegmentAsync(set, set.Video[0], set.Plan.SegmentAt(300), CancellationToken.None);
        var decoding = await fake.NextAsync();

        Advance(19);
        for (var i = 0; i < 3; i++) engine.Tick();
        decoding.Cancelled.Should().BeFalse("within MaxStallTimeout");
        Advance(2);
        engine.Tick();
        await EngineTestSupport.WaitUntilAsync(() => decoding.Cancelled, "a lead with no sign of progress is stopped at MaxStallTimeout");
        using var failed = await waiting;
        failed.Outcome.Should().Be(SegmentWaitOutcome.Failed);
        failed.Error.Should().Be("stalled: no output for 20 s (a 300 s lead allowed at real time)");
        await engine.CloseAsync(set);
    }

    [Fact]
    public async Task A_run_that_reports_its_decode_progress_is_stalled_only_when_decoding_stops()
    {
        // A sequential run reports how far it has decoded (the tap on its decoded frames): while that advances it is never stalled,
        // however long its lead — past MaxStallTimeout too; when it stops advancing, the ordinary allowance applies.
        var fake = new FakeChunkExecutor();
        await using var engine = EngineTestSupport.Engine(fake, Cache("progress"), configure: o =>
        {
            o.Clock = () => Clock;
            o.StallTimeout = TimeSpan.FromSeconds(1);
            o.MaxStallTimeout = TimeSpan.FromSeconds(20);
            o.FailureLimit = 1;
            o.SegmentWaitTimeout = TimeSpan.FromSeconds(30);
            o.PreparingAnswerAfter = TimeSpan.FromSeconds(30);
        });
        var set = engine.Open(EngineTestSupport.RungRequest(OneKeyframe(), start: 1600, owner: "ps_tap"));
        var waiting = engine.GetSegmentAsync(set, set.Video[0], 400, CancellationToken.None);
        var run = await fake.NextAsync();
        run.Work.Sequential.Should().BeTrue("a 1600 s lead: a sequential run, made on this host, reporting its decode position");

        for (var t = 1; t <= 40; t++)                             // 40 s of wall time decoding 40 s of source per second
        {
            Advance(1);
            run.Primary.DecodeProgress(t * 40.0);
            engine.Tick();
        }
        run.Cancelled.Should().BeFalse("its decoding advanced every second, for twice MaxStallTimeout");
        var allowance = new PlaybackEngineOptions { StallTimeout = TimeSpan.FromSeconds(1) }.StallTimeoutFor(4, null);
        Advance(allowance + 1);                                   // decoding stops
        engine.Tick();
        await EngineTestSupport.WaitUntilAsync(() => run.Cancelled, "no output and no decode advance for the ordinary allowance");
        using var failed = await waiting;
        failed.Error.Should().Be(FormattableString.Invariant($"stalled: no output and no decode progress for {allowance:0.#} s (decoded to 1600 s of a lead ending at 1600 s)"));
        await engine.CloseAsync(set);
    }

    [Fact]
    public async Task A_failed_run_is_retried_from_its_waiter_even_when_the_playhead_was_extrapolated_past_it()
    {
        // A player reports "playing" while it waits (seen live on 4K): were the engine to extrapolate the playhead past the waited segment,
        // encode-ahead would start a run there while the waiter's own retry starts another — two decodes of the same lead, two at a
        // time. A run is never started past a waiting segment that decodes from the same keyframe: the waiter's run covers both.
        var fake = new FakeChunkExecutor();
        await using var engine = EngineTestSupport.Engine(fake, Cache("extrapolated"), configure: o =>
        {
            o.Clock = () => Clock;
            o.SegmentWaitTimeout = TimeSpan.FromSeconds(60);
            o.PreparingAnswerAfter = TimeSpan.FromSeconds(60);
            o.RetryDelay = TimeSpan.FromSeconds(1);
        });
        var plan = OneKeyframe();
        var set = engine.Open(EngineTestSupport.RungRequest(plan, start: 1600, owner: "ps_extra"));
        var waiting = engine.GetSegmentAsync(set, set.Video[0], 400, CancellationToken.None);
        var first = await fake.NextAsync();
        engine.ReportProgress(set, 1600, PlaybackClientState.Playing);
        Advance(12);                                              // the playhead is extrapolated to ≈ 1612 s (segment 403)
        first.Fail("synthetic: the producer died during its lead");
        await EngineTestSupport.WaitUntilAsync(() => !Alive(engine, first), "the failed run is gone");
        for (var i = 0; i < 5; i++) engine.Tick();               // 400 waits for its retry delay; 403 is in the window
        fake.Runs.Should().ContainSingle("nothing starts past the waited segment of the same keyframe interval");
        Advance(1.5);
        engine.Tick();
        var retry = await fake.NextAsync();
        retry.Work.Start.Should().Be(400);
        retry.Work.End.Should().Be(plan.Count);
        for (var i = 0; i < 5; i++) engine.Tick();
        fake.Runs.Should().HaveCount(2);
        await retry.WriteAsync(400);
        using (var segment = await waiting) segment.Outcome.Should().Be(SegmentWaitOutcome.Ready);
        await engine.CloseAsync(set);
    }

    [Fact]
    public async Task A_sequential_run_that_failed_is_retried_as_one_run_not_cut_into_pieces()
    {
        // A killed run's range is not retried as 1–5-segment pieces, each decoding the whole lead, two at a time (seen live on 4K).
        var fake = new FakeChunkExecutor();
        await using var engine = EngineTestSupport.Engine(fake, Cache("retry"), configure: o => o.SegmentWaitTimeout = TimeSpan.FromSeconds(10));
        var plan = OneKeyframe();
        var set = engine.Open(EngineTestSupport.RungRequest(plan, start: 1600, owner: "ps_retry"));
        var waiting = engine.GetSegmentAsync(set, set.Video[0], 400, CancellationToken.None);
        var first = await fake.NextAsync();
        first.Fail("synthetic: the producer died during its lead");
        var retry = await fake.NextAsync();
        retry.Work.Start.Should().Be(400);
        retry.Work.End.Should().Be(plan.Count, "the whole range again, as one run");
        retry.Work.Sequential.Should().BeTrue();
        for (var i = 0; i < 5; i++) engine.Tick();
        fake.Runs.Should().HaveCount(2, "no piece beside it decodes the lead a third time");
        await retry.WriteAsync(400);
        using (var segment = await waiting) segment.Outcome.Should().Be(SegmentWaitOutcome.Ready);
        await engine.CloseAsync(set);
    }

    /******************************************************************
     *  Slots and preemption
     ******************************************************************/

    [Fact]
    public async Task A_retried_run_decoding_its_lead_again_is_not_preempted_by_another_sessions_first_chunk()
    {
        // One slot. The first run writes a segment and dies; its retry (encode-ahead now, not urgent) decodes its lead again when
        // another session's first chunk wants the slot. Such a retry (and the restart of a preempted run) is not stopped like any
        // encode-ahead, which would throw its lead away; the other session waits for the slot instead.
        var fake = new FakeChunkExecutor();
        await using var engine = EngineTestSupport.Engine(fake, Cache("lead-victim"), transcodeSlots: 1, configure: o => o.SegmentWaitTimeout = TimeSpan.FromSeconds(10));
        var set = engine.Open(EngineTestSupport.RungRequest(OneKeyframe(), start: 1600, owner: "ps_lead"));
        var first = engine.GetSegmentAsync(set, set.Video[0], 400, CancellationToken.None);
        var run = await fake.NextAsync();
        run.Work.Sequential.Should().BeTrue();
        await run.WriteAsync(400);
        (await first).Dispose();
        run.Fail("synthetic");
        var again = await fake.NextAsync();
        again.Work.Start.Should().Be(401);
        engine.GetMetrics().Jobs.Single(j => j.Id == again.Work.Id).FirstSegmentSeconds.Should().BeNull("it decodes its lead");

        var other = engine.Open(EngineTestSupport.RungRequest(EngineTestSupport.CopyPlan(), owner: "ps_other", fileId: 2));
        var wanted = engine.GetSegmentAsync(other, other.Video[0], 0, CancellationToken.None);
        for (var i = 0; i < 10; i++) engine.Tick();
        again.Cancelled.Should().BeFalse("a run is never preempted during its lead decode");
        fake.Runs.Should().HaveCount(2, "the other session's first chunk waits for the slot");
        _ = wanted.ContinueWith(t => t.Exception, TaskScheduler.Default);
        await engine.CloseAsync(other);
        await engine.CloseAsync(set);
    }

    [Fact]
    public async Task An_encode_ahead_chunk_decoding_a_long_lead_with_runs_off_is_not_preempted()
    {
        // Sequential runs off (or a chunk a node or a one-segment rung makes): the same film's encode-ahead chunk decodes its 1608 s lead
        // when another session's first chunk wants the one slot. It is encode-ahead, but stopping it throws the decoded lead away.
        var fake = new FakeChunkExecutor();
        await using var engine = EngineTestSupport.Engine(fake, Cache("lead-bounded"), transcodeSlots: 1, configure: o =>
        {
            o.SequentialLeadSeconds = 0;
            o.SegmentWaitTimeout = TimeSpan.FromSeconds(10);
        });
        var set = engine.Open(EngineTestSupport.RungRequest(OneKeyframe(), start: 1600, owner: "ps_bounded_lead"));
        var first = engine.GetSegmentAsync(set, set.Video[0], 400, CancellationToken.None);
        var run = await fake.NextAsync();
        run.Work.Sequential.Should().BeFalse("runs are off");
        for (var n = run.Work.Start; n < run.Work.End; n++) await run.WriteAsync(n);
        (await first).Dispose();
        run.Complete();
        var ahead = await fake.NextAsync();
        ahead.Work.Start.Should().Be(run.Work.End, "encode-ahead goes on from there");
        engine.GetMetrics().Jobs.Single(j => j.Id == ahead.Work.Id).FirstSegmentSeconds.Should().BeNull();

        var other = engine.Open(EngineTestSupport.RungRequest(EngineTestSupport.CopyPlan(), owner: "ps_bounded_other", fileId: 2));
        var wanted = engine.GetSegmentAsync(other, other.Video[0], 0, CancellationToken.None);
        for (var i = 0; i < 10; i++) engine.Tick();
        ahead.Cancelled.Should().BeFalse("never preempted while it decodes its lead");
        _ = wanted.ContinueWith(t => t.Exception, TaskScheduler.Default);
        await engine.CloseAsync(other);
        await engine.CloseAsync(set);
    }

    [Fact]
    public async Task An_urgent_run_decoding_its_lead_is_not_preempted_by_another_sessions_first_chunk()
    {
        var fake = new FakeChunkExecutor();
        await using var engine = EngineTestSupport.Engine(fake, Cache("lead-urgent"), transcodeSlots: 1, configure: o => o.SegmentWaitTimeout = TimeSpan.FromSeconds(10));
        var set = engine.Open(EngineTestSupport.RungRequest(OneKeyframe(), start: 1600, owner: "ps_lead_u"));
        var first = engine.GetSegmentAsync(set, set.Video[0], 400, CancellationToken.None);
        var run = await fake.NextAsync();
        var other = engine.Open(EngineTestSupport.RungRequest(EngineTestSupport.CopyPlan(), owner: "ps_other_u", fileId: 2));
        var wanted = engine.GetSegmentAsync(other, other.Video[0], 0, CancellationToken.None);
        for (var i = 0; i < 10; i++) engine.Tick();
        run.Cancelled.Should().BeFalse();
        fake.Runs.Should().ContainSingle();
        _ = wanted.ContinueWith(t => t.Exception, TaskScheduler.Default);
        _ = first.ContinueWith(t => t.Exception, TaskScheduler.Default);
        await engine.CloseAsync(other);
        await engine.CloseAsync(set);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_paced_run_holds_no_producing_slot_and_no_encode_pressure(bool placed)
    {
        // One slot. The one-keyframe session's run fills its window and waits in its sink (≈ 0 CPU): it is resident, not producing —
        // another session's first chunk starts beside it without stopping it (a preempted run would re-decode its lead later),
        // and this host's encode pressure (which parks previews and trickplay) does not count it. With placement (the production
        // path) its local slot is given back while it waits and taken back when it produces.
        var fake = new FakeChunkExecutor();
        Snacks.Tests.MediaServer.Realtime.PlacementCluster? cluster = placed ? new(Path.Combine(_work, "pace-host"), localCap: 1) : null;
        await using var engine = EngineTestSupport.Engine(fake, Cache("pace-" + placed), transcodeSlots: 1);
        if (cluster != null) engine.PlacementOverride = cluster.Placement;
        var set = engine.Open(EngineTestSupport.RungRequest(OneKeyframe(), start: 1600, owner: "ps_pace"));
        var first = engine.GetSegmentAsync(set, set.Video[0], 400, CancellationToken.None);
        var run = await fake.NextAsync();
        await FillUntilPacedAsync(engine, run, 400);
        (await first).Dispose();
        var admission = engine.GetAdmission();
        admission.LocalRunningTranscodes.Should().Be(0, "a paced run is not encoding");
        MediaJobService.LocalPressure(admission).Should().BeFalse("previews and trickplay are not parked by a paced run");
        if (cluster != null) cluster.Placement.Describe().LocalRunning.Should().Be(0, "its local slot is given back while it waits");

        var other = engine.Open(EngineTestSupport.RungRequest(EngineTestSupport.CopyPlan(), owner: "ps_beside", fileId: 2));
        var wanted = engine.GetSegmentAsync(other, other.Video[0], 0, CancellationToken.None);
        var next = await fake.NextAsync();
        next.Work.Primary.Key.Should().Be(other.Video[0].Key);
        run.Cancelled.Should().BeFalse("the paced run is not preempted: it takes no slot");
        await next.WriteAsync(0);
        using (var segment = await wanted) segment.Outcome.Should().Be(SegmentWaitOutcome.Ready);
        next.Complete();
        await engine.CloseAsync(other);

        // The viewer plays on: the run produces again (its slot taken back), then waits again.
        engine.ReportProgress(set, 1640, PlaybackClientState.Paused);
        await _pacedWrites[^1].WaitAsync(TimeSpan.FromSeconds(5));
        await FillUntilPacedAsync(engine, run, plan(set).SegmentAt(1600 + 130) + 1);
        if (cluster != null) cluster.Placement.Describe().LocalRunning.Should().Be(0);
        run.Cancelled.Should().BeFalse();
        await engine.CloseAsync(set);
        if (cluster != null) cluster.Ledger.UsedDeviceSlots(Snacks.Tests.MediaServer.Realtime.PlacementCluster.MasterId, "cpu", Snacks.Services.Slots.SlotClass.Playback).Should().Be(0);

        static SegmentPlan plan(PlaybackStreamSet s) => s.Plan;
    }

    [Fact]
    public async Task A_producing_run_whose_restart_decodes_a_long_lead_is_not_preempted()
    {
        // One slot. A one-keyframe run 1600 s in produces toward its viewer's request: restarting it would decode those 1600 s again (live:
        // ≈ 100 CPU-s per restart, seven in 200 s under a rule that only checked its viewer's buffer), so another session's first chunk
        // waits until the run paces (then it holds no slot). A run whose restart decodes no more than an ordinary chunk yields as before.
        var fake = new FakeChunkExecutor();
        await using var engine = EngineTestSupport.Engine(fake, Cache("cost"), transcodeSlots: 1, configure: o => o.SegmentWaitTimeout = TimeSpan.FromSeconds(10));
        var set = engine.Open(EngineTestSupport.RungRequest(OneKeyframe(), start: 1600, owner: "ps_cost"));
        var first = engine.GetSegmentAsync(set, set.Video[0], 400, CancellationToken.None);
        var run = await fake.NextAsync();
        run.Primary.DecodeProgress(800);                           // decoding at a known speed
        await Task.Delay(600);
        run.Primary.DecodeProgress(1000);
        await run.WriteAsync(400);
        (await first).Dispose();
        engine.ReportProgress(set, 1600, PlaybackClientState.Playing);   // it produces on toward its window (not paced): encode-ahead

        var other = engine.Open(EngineTestSupport.RungRequest(EngineTestSupport.CopyPlan(), owner: "ps_cost_o", fileId: 2));
        var wanted = engine.GetSegmentAsync(other, other.Video[0], 0, CancellationToken.None);
        for (var i = 0; i < 10; i++) engine.Tick();
        run.Cancelled.Should().BeFalse("its restart would decode 1600 s");
        fake.Runs.Should().ContainSingle();
        _ = wanted.ContinueWith(t => t.Exception, TaskScheduler.Default);
        await engine.CloseAsync(other);
        await engine.CloseAsync(set);
    }

    [Fact]
    public async Task A_run_kept_only_by_the_lead_grace_gives_its_slot_to_the_quality_being_played()
    {
        // One slot. The player asked for the 720 quality, its lead decode started, and it stepped down to 360. The grace keeps the 720 run
        // (coming back to it finds the lead decoded) — but only on spare capacity: the quality being played takes the slot (live: a
        // played rung waited 23 s behind another rung's lead).
        var fake = new FakeChunkExecutor();
        await using var engine = EngineTestSupport.Engine(fake, Cache("grace-slot"), transcodeSlots: 1, configure: o => o.SegmentWaitTimeout = TimeSpan.FromSeconds(10));
        var set = engine.Open(TwoRungs(OneKeyframe(), 1600, "ps_grace_slot"));
        var primed = await fake.NextAsync();
        primed.Work.Primary.Key.Should().Be(set.Video[0].Key, "open primes the first quality");
        using (var gaveUp = new CancellationTokenSource())
        {
            var top = engine.GetSegmentAsync(set, set.Video[0], 400, gaveUp.Token);
            engine.Tick();                                        // its request waits on it: it is kept by the grace when left
            gaveUp.Cancel();
            await DroppedAsync(top);
        }
        var played = engine.GetSegmentAsync(set, set.Video[1], 400, CancellationToken.None);
        var low = await fake.NextAsync();
        low.Work.Primary.Key.Should().Be(set.Video[1].Key, "the played quality got the slot");
        primed.Cancelled.Should().BeTrue("a run kept only by the grace yields to one someone needs");
        await low.WriteAsync(400);
        using (var segment = await played) segment.Outcome.Should().Be(SegmentWaitOutcome.Ready);
        await engine.CloseAsync(set);
    }

    [Fact]
    public async Task A_quality_the_player_never_asked_for_is_not_kept_by_the_grace()
    {
        // Spare slots. Open primes the first quality; the player asks for another at once: the primed run is stopped as unneeded — the
        // grace keeps only a quality the player asked for and left.
        var fake = new FakeChunkExecutor();
        await using var engine = EngineTestSupport.Engine(fake, Cache("grace-unasked"), transcodeSlots: 4, configure: o => o.SegmentWaitTimeout = TimeSpan.FromSeconds(10));
        var set = engine.Open(TwoRungs(OneKeyframe(), 1600, "ps_grace_unasked"));
        var primed = await fake.NextAsync();
        var played = engine.GetSegmentAsync(set, set.Video[1], 400, CancellationToken.None);
        var low = await NextForAsync(fake, set.Video[1].Key);
        for (var i = 0; i < 5; i++) engine.Tick();
        await EngineTestSupport.WaitUntilAsync(() => primed.Cancelled, "the primed quality nobody asked for is stopped");
        engine.GetMetrics().Counters.LeadGraceKept.Should().Be(0);
        low.Cancelled.Should().BeFalse();
        _ = played.ContinueWith(t => t.Exception, TaskScheduler.Default);
        await engine.CloseAsync(set);
    }

    [Fact]
    public async Task A_run_does_not_wait_paced_after_its_last_segment()
    {
        // Keyframes 300 s apart: a start 100 s past one is a run to the boundary of the next (segment 150 at 600 s). Its viewer's window
        // reaches its last segment but not the one after: having written its last segment it ends — it does not wait in its sink for
        // a segment it will never write (a resident process for nothing until IdleRunTimeout).
        var fake = new FakeChunkExecutor();
        await using var engine = EngineTestSupport.Engine(fake, Cache("last-pace"));
        var plan = SegmentPlanner.Plan(Index(0, 300, 600, 900), 1200, SegmentPlanMode.Fixed, 24);
        var start = plan.SegmentAt(467);
        var set = engine.Open(EngineTestSupport.RungRequest(plan, start: 467, owner: "ps_last_pace"));
        var first = engine.GetSegmentAsync(set, set.Video[0], start, CancellationToken.None);
        var run = await fake.NextAsync();
        engine.ReportProgress(set, 467, PlaybackClientState.Paused);   // its request set the playhead to 464 s: the window now ends at 597 s
        run.Work.Sequential.Should().BeTrue("164 s past its keyframe");
        run.Work.End.Should().Be(plan.SegmentAt(600));
        plan.Boundaries[run.Work.End - 1].Should().BeLessThanOrEqualTo(597, "its last segment is in the window");
        plan.Boundaries[run.Work.End].Should().BeGreaterThan(597, "the next one is not");
        for (var n = run.Work.Start; n < run.Work.End; n++)
        {
            var write = run.WriteAsync(n);
            try { await EngineTestSupport.WaitUntilAsync(() => write.IsCompleted, $"segment {n} written"); }
            catch (TimeoutException)
            {
                var m = engine.GetMetrics();
                throw new TimeoutException($"segment {n} of [{run.Work.Start}, {run.Work.End}): jobs {string.Join(";", m.Jobs.Select(j => $"{j.Start}-{j.End} next {j.Next} paced {j.Paced} {j.Status}"))} sets {string.Join(";", m.Sets.Select(x => $"{x.Playhead} {x.ReadyAheadSeconds}"))}");
            }
            await write;
            if (n == run.Work.Start) (await first).Dispose();
        }
        // The last write returned: nothing more to wait for.
        await engine.CloseAsync(set);
    }

    /******************************************************************
     *  Cached segments inside a far start
     ******************************************************************/

    [Fact]
    public async Task Cached_segments_inside_a_far_start_are_passed_through_by_one_run()
    {
        // Segments 410–415 were made first (another session). A start at 1600 s: one run from 400 that passes through 410–415 (it
        // decodes them anyway, and discards them) to the plan's end — not one ending at 410 and a second run at 416 that would decode
        // the whole lead again.
        var fake = new FakeChunkExecutor();
        await using var engine = EngineTestSupport.Engine(fake, Cache("gap"), configure: o =>
        {
            o.SegmentWaitTimeout = TimeSpan.FromSeconds(10);
            o.Clock = () => Clock;                                // the fast encodes are measured on the test's clock (a real one makes the setup flaky)
        });
        var plan = OneKeyframe();
        var early = engine.Open(EngineTestSupport.RungRequest(plan, start: 1640, owner: "ps_gap_a"));
        var made = engine.GetSegmentAsync(early, early.Video[0], 410, CancellationToken.None);
        var prefetch = await fake.NextAsync();
        prefetch.Work.Start.Should().Be(410);
        for (var n = 410; n <= 415; n++) await prefetch.WriteAsync(n);
        (await made).Dispose();
        await engine.CloseAsync(early);
        await EngineTestSupport.WaitUntilAsync(() => prefetch.Cancelled || engine.GetMetrics().Jobs.Count == 0, "the first run is gone");

        await MeasureFastEncodesAsync(engine, fake);              // speeds as a real host measures them (encode ≫ 2×)
        var set = engine.Open(EngineTestSupport.RungRequest(plan, start: 1600, owner: "ps_gap_b"));
        var waiting = engine.GetSegmentAsync(set, set.Video[0], 400, CancellationToken.None);
        var run = await NextForAsync(fake, set.Video[0].Key);
        run.Primary.DecodeProgress(400);
        Advance(0.6);
        run.Primary.DecodeProgress(1000);                          // decoding 1 000 media-s per s
        run.Work.Start.Should().Be(400);
        run.Work.End.Should().Be(plan.Count, "one run past the cached segments");
        // One of the cached segments goes (evicted): its next request finds it Missing; the run makes it as it passes — no other chunk.
        File.Delete(engine.Cache.SegmentPath(set.Video[0].Key, 412));
        var evicted = engine.GetSegmentAsync(set, set.Video[0], 412, CancellationToken.None);
        for (var n = 400; n < 420; n++)
        {
            var write = run.WriteAsync(n);
            await EngineTestSupport.WaitUntilAsync(() => write.IsCompleted || Paced(engine, run), $"segment {n} written or discarded");
            if (!write.IsCompleted) { _pacedWrites.Add(write); break; }
            await write;
            if (n == 400) (await waiting).Dispose();
        }
        for (var i = 0; i < 5; i++) engine.Tick();
        fake.Runs.Count(r => r.Work.Primary.Key == set.Video[0].Key).Should().Be(2, "the prefetch and one run: no second lead decode for the segments after the cached ones");
        using (var remade = await evicted) remade.Outcome.Should().Be(SegmentWaitOutcome.Ready, "the run made the evicted segment as it passed it");
        engine.StateOf(set, set.Video[0], 416).Should().Be(SegmentState.Ready, "the run made the segments after the cached ones");
        await engine.CloseAsync(set);
    }

    /******************************************************************
     *  Quality switches during a lead
     ******************************************************************/

    [Fact]
    public async Task A_step_down_during_the_lead_keeps_the_left_runs_decode_for_its_grace_and_a_seek_away_still_stops_it()
    {
        // The step-down here is to a quality already made (another viewer's segments): nothing waits for a lead decode, so the left
        // one is kept — one that a viewer waits for would make it yield (a test of its own). The seek away is
        // tried on a run past its lead (paced, it never yields), so only the grace's range stops it.
        var fake = new FakeChunkExecutor();
        await using var engine = EngineTestSupport.Engine(fake, Cache("grace"), transcodeSlots: 4, configure: o =>
        {
            o.Clock = () => Clock;
            o.LeadGraceSeconds = 60;
            o.SegmentWaitTimeout = TimeSpan.FromSeconds(30);
            o.PreparingAnswerAfter = TimeSpan.FromSeconds(30);
        });
        var plan = OneKeyframe();
        var earlier = engine.Open(EngineTestSupport.RungRequest(plan, start: 1600, owner: "ps_grace_earlier"));
        var made = engine.GetSegmentAsync(earlier, earlier.Video[0], 400, CancellationToken.None);
        var prefetch = await fake.NextAsync();
        for (var n = 400; n < 410; n++) await prefetch.WriteAsync(n);
        (await made).Dispose();
        await engine.CloseAsync(earlier);
        await EngineTestSupport.WaitUntilAsync(() => engine.GetMetrics().Jobs.Count == 0, "the other viewer's run is gone");

        var set = engine.Open(TwoRungs(plan, 1600, "ps_grace"));
        using var abort = new CancellationTokenSource();
        var top = engine.GetSegmentAsync(set, set.Video[0], 400, abort.Token);
        var high = await fake.NextAsync();
        high.Work.Primary.Key.Should().Be(set.Video[0].Key);
        engine.Tick();                                            // its request waits on it
        Advance(8);
        abort.Cancel();                                           // the player gave up on the top rung after 8 s …
        await DroppedAsync(top);
        using (var low = await engine.GetSegmentAsync(set, set.Video[1], 400, CancellationToken.None))   // … and asks the rung below
            low.Outcome.Should().Be(SegmentWaitOutcome.Ready, "made by the other viewer");
        var lower = await NextForAsync(fake, set.Video[1].Key);
        lower.Work.Start.Should().Be(410, "the rung below is encoded ahead past the cached segments");

        for (var i = 0; i < 5; i++) { Advance(10); engine.Tick(); }
        high.Cancelled.Should().BeFalse("its lead decode is kept for the grace while the playhead stays in its range");
        engine.GetMetrics().Counters.LeadGraceKept.Should().Be(1);
        Advance(20);
        engine.Tick();
        await EngineTestSupport.WaitUntilAsync(() => high.Cancelled, "the grace ended");
        lower.Cancelled.Should().BeFalse();

        // Again on the top rung (its lead decoded), then away: a seek elsewhere ends the grace at once.
        var again = engine.GetSegmentAsync(set, set.Video[0], 401, CancellationToken.None);
        var high2 = await NextForAsync(fake, set.Video[0].Key);
        engine.Tick();                                            // its request waits on it: it would be kept by the grace …
        await high2.WriteAsync(401);
        (await again).Dispose();
        engine.Seek(set, 3000);                                   // … but the player seeks far away
        _ = engine.GetSegmentAsync(set, set.Video[1], 750, CancellationToken.None).ContinueWith(t => t.Exception, TaskScheduler.Default);
        for (var i = 0; i < 3; i++) { Advance(1); engine.Tick(); }
        await EngineTestSupport.WaitUntilAsync(() => high2.Cancelled, "a seek outside its range stops it");
        engine.GetMetrics().Counters.LeadGraceYielded.Should().Be(0, "it stopped for the seek, not by yielding (it was past its lead)");
        await engine.CloseAsync(set);
    }

    [Fact]
    public async Task A_request_waiting_for_a_lead_decode_is_answered_preparing_with_an_estimate()
    {
        var fake = new FakeChunkExecutor();
        await using var engine = EngineTestSupport.Engine(fake, Cache("preparing"), configure: o =>
        {
            o.SegmentWaitTimeout = TimeSpan.FromSeconds(20);
            o.PreparingAnswerAfter = TimeSpan.FromMilliseconds(400);
            // The decode speed is measured on the test's clock — a real 600 ms sleep that oversleeps 1.3 s on a loaded host reads as a
            // third of the speed (an estimate of 65.3 s against "< 60").
            o.Clock = () => Clock;
        });
        var set = engine.Open(EngineTestSupport.RungRequest(OneKeyframe(), start: 1600, owner: "ps_prep"));
        var started = DateTime.UtcNow;
        var waiting = engine.GetSegmentAsync(set, set.Video[0], 400, CancellationToken.None);
        var run = await fake.NextAsync();
        using (var first = await waiting)
        {
            first.Outcome.Should().Be(SegmentWaitOutcome.Timeout);
            first.Reason.Should().Be(CapacityReasons.Preparing, "its producer decodes a 1600 s lead");
            first.ReadyInSeconds.Should().BeNull("no progress report yet: no estimate");
            (DateTime.UtcNow - started).Should().BeLessThan(TimeSpan.FromSeconds(5), "answered before a player's 8 s first-byte timer");
        }
        run.Primary.DecodeProgress(100);
        Advance(0.6);
        run.Primary.DecodeProgress(130);                           // 50 media-s per s: about 30 s to go, more than the wait
        var asked = DateTime.UtcNow;
        using (var second = await engine.GetSegmentAsync(set, set.Video[0], 400, CancellationToken.None))
        {
            (DateTime.UtcNow - asked).Should().BeLessThan(TimeSpan.FromSeconds(5), "its estimate is past the wait: answered early");
            second.Reason.Should().Be(CapacityReasons.Preparing);
            second.ReadyInSeconds.Should().NotBeNull().And.BeGreaterThan(20).And.BeLessThan(60);
            second.RetryAfter.Should().BeGreaterThanOrEqualTo(TimeSpan.FromSeconds(2)).And.BeLessThanOrEqualTo(TimeSpan.FromSeconds(10));
        }
        engine.GetMetrics().Counters.PreparingAnswers.Should().Be(2);
        await engine.CloseAsync(set);
    }

    [Fact]
    public async Task Coming_back_past_a_paced_runs_reach_resumes_it_when_that_is_sooner_than_decoding_the_lead_again()
    {
        // A player climbing back to a quality asks for it at the end of its buffer, a minute or more past where that quality's run
        // waits. Splitting the run there (beyond RunReachSeconds) would start a chunk that decodes the whole lead again; the run
        // reaches the segment after one encode of that minute — far sooner when the encoder is fast — so it produces on to it.
        var fake = new FakeChunkExecutor();
        await using var engine = EngineTestSupport.Engine(fake, Cache("climb"), configure: o =>
        {
            o.SegmentWaitTimeout = TimeSpan.FromSeconds(10);
            o.Clock = () => Clock;                                // the fast encodes are measured on the test's clock (a real one makes the setup flaky)
        });
        await MeasureFastEncodesAsync(engine, fake);
        var set = engine.Open(EngineTestSupport.RungRequest(OneKeyframe(), start: 1600, owner: "ps_climb"));
        var first = engine.GetSegmentAsync(set, set.Video[0], 400, CancellationToken.None);
        var run = await NextForAsync(fake, set.Video[0].Key);
        run.Primary.DecodeProgress(400);
        Advance(0.6);
        run.Primary.DecodeProgress(1000);                          // 1000 media-s per s
        var last = await FillUntilPacedAsync(engine, run, 400);
        (await first).Dispose();

        var far = last + 20;                                       // 80 s past where the run waits: beyond its reach
        var climb = engine.GetSegmentAsync(set, set.Video[0], far, CancellationToken.None);
        await EngineTestSupport.WaitUntilAsync(() => _pacedWrites[^1].IsCompleted, "the paced run produces on toward the request");
        for (var n = last + 1; n <= far; n++)
        {
            var write = run.WriteAsync(n);
            await EngineTestSupport.WaitUntilAsync(() => write.IsCompleted || Paced(engine, run), $"segment {n} written");
            if (!write.IsCompleted) { _pacedWrites.Add(write); break; }
            await write;
        }
        using (var segment = await climb) segment.Outcome.Should().Be(SegmentWaitOutcome.Ready);
        fake.Runs.Count(r => r.Work.Primary.Key == set.Video[0].Key).Should().Be(1, "no chunk decoded the 1600 s lead again");
        engine.GetMetrics().Counters.ChunksSplit.Should().Be(0);
        await engine.CloseAsync(set);
    }

    [Fact]
    public async Task Another_sessions_request_past_a_runs_reach_gets_its_own_run()
    {
        // The same film, another viewer 80 s past where the first viewer's run waits: however fast the encoder, the run stays with its
        // own viewer — the other viewer's request splits it there and starts its own run.
        var fake = new FakeChunkExecutor();
        await using var engine = EngineTestSupport.Engine(fake, Cache("other"), configure: o =>
        {
            o.SegmentWaitTimeout = TimeSpan.FromSeconds(10);
            o.Clock = () => Clock;                                // the fast encodes are measured on the test's clock (a real one makes the setup flaky)
        });
        await MeasureFastEncodesAsync(engine, fake);
        var plan = OneKeyframe();
        var mine = engine.Open(EngineTestSupport.RungRequest(plan, start: 1600, owner: "ps_mine"));
        var first = engine.GetSegmentAsync(mine, mine.Video[0], 400, CancellationToken.None);
        var run = await NextForAsync(fake, mine.Video[0].Key);
        run.Primary.DecodeProgress(400);
        Advance(0.6);
        run.Primary.DecodeProgress(1000);
        var last = await FillUntilPacedAsync(engine, run, 400);
        (await first).Dispose();

        var theirs = engine.Open(EngineTestSupport.RungRequest(plan, start: plan.Boundaries[last + 20], owner: "ps_theirs"));
        var far = engine.GetSegmentAsync(theirs, theirs.Video[0], last + 20, CancellationToken.None);
        var own = await NextForAsync(fake, theirs.Video[0].Key);
        own.Work.Start.Should().Be(last + 20, "the other viewer's run starts at its request");
        run.Cancelled.Should().BeFalse("the first viewer's run goes on (it stops where the other one starts)");
        engine.GetMetrics().Counters.ChunksSplit.Should().Be(1);
        await own.WriteAsync(last + 20);
        using (var segment = await far) segment.Outcome.Should().Be(SegmentWaitOutcome.Ready);
        await engine.CloseAsync(theirs);
        await engine.CloseAsync(mine);
    }

    /******************************************************************
     *  GOPs of 60–120 s
     ******************************************************************/

    [Fact]
    public async Task A_run_in_a_long_gop_ends_at_the_boundary_after_the_next_keyframe()
    {
        // Keyframes 90 s apart: a start 70 s past its keyframe decodes that lead once, runs to the first boundary just after the next
        // keyframe (lead ≤ 60 s again), and 30 s chunks go on from there — never a run to the end of the file, holding a slot.
        var fake = new FakeChunkExecutor();
        await using var engine = EngineTestSupport.Engine(fake, Cache("gop"));
        var plan = SegmentPlanner.Plan(Index(Enumerable.Range(0, 42).Select(i => i * 90.0).ToArray()), 3700, SegmentPlanMode.Fixed, 24);
        var start = plan.SegmentAt(160);
        FfmpegPlaybackArgs.DecodeLead(plan, start).Should().BeGreaterThan(60);
        var set = engine.Open(EngineTestSupport.RungRequest(plan, start: plan.Boundaries[start], owner: "ps_gop"));
        var waiting = engine.GetSegmentAsync(set, set.Video[0], start, CancellationToken.None);
        var run = await fake.NextAsync();
        run.Work.Sequential.Should().BeTrue();
        var end = Enumerable.Range(start + 1, plan.Count - start - 1).First(n => FfmpegPlaybackArgs.DecodeLead(plan, n) <= 60);
        plan.SeekFrom![end].Should().Be(180, "the boundary just after the next keyframe");
        run.Work.End.Should().Be(end);
        await run.WriteAsync(start);
        (await waiting).Dispose();
        await engine.CloseAsync(set);
    }

    /******************************************************************
     *  Item 7: an unindexed one-keyframe source, and bounded retries
     ******************************************************************/

    [Fact]
    public async Task An_unindexed_source_whose_chunk_finds_no_frame_waits_for_its_index_then_seeks_by_it()
    {
        // A TS recording with one keyframe played before its packet scan: its plan has no seek points, so a chunk seeks a preroll before
        // its boundary and finds no keyframe — rather than retry producer after producer (81 in 394 s, live), the rendition asks for
        // the file's index once, answers "preparing" meanwhile (no producer starts), and then seeks by it: a sequential run from 0.
        var fake = new FakeChunkExecutor();
        await using var engine = EngineTestSupport.Engine(fake, Cache("index"), configure: o => o.SegmentWaitTimeout = TimeSpan.FromSeconds(10));
        var plan = SegmentPlanner.Plan(null, 1300, SegmentPlanMode.Fixed, 24, seekBySearch: true);
        var scan = new TaskCompletionSource<KeyframeIndex?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var asked = 0;
        var set = engine.Open(EngineTestSupport.RungRequest(plan, start: 1000, owner: "ps_index") with
        {
            IndexScan = _ => { Interlocked.Increment(ref asked); return scan.Task; },
        });
        var waiting = engine.GetSegmentAsync(set, set.Video[0], 250, CancellationToken.None);
        var blind = await fake.NextAsync();
        FfmpegPlaybackArgs.PrerollSeek(blind.Work.Plan, blind.Work.Start).Should().BeTrue();
        await EngineTestSupport.WaitUntilAsync(() => engine.GetMetrics().Jobs.Any(j => j.Status == "queued"), "encode-ahead queued behind the first chunk");
        blind.Complete();                                          // ended without a segment: no frame after its preroll
        using (var answer = await waiting)
        {
            answer.Reason.Should().Be(CapacityReasons.Preparing);
        }
        await EngineTestSupport.WaitUntilAsync(() => Volatile.Read(ref asked) == 1, "the index is asked for");
        using (var meanwhile = await engine.GetSegmentAsync(set, set.Video[0], 250, CancellationToken.None))
            meanwhile.Reason.Should().Be(CapacityReasons.Preparing, "answered at once while the index is read");
        for (var i = 0; i < 10; i++) engine.Tick();
        fake.Runs.Should().ContainSingle("no producer starts while the index is read");
        engine.GetMetrics().Counters.IndexScans.Should().Be(1);

        scan.SetResult(Index(0));
        var run = await fake.NextAsync();                          // the window's demand starts it once the index is in
        var indexed = engine.GetSegmentAsync(set, set.Video[0], 250, CancellationToken.None);
        run.Work.Plan.SeekFrom.Should().NotBeNull("it seeks by the index now");
        run.Work.Plan.Hash.Should().Be(plan.Hash, "the same plan, key and playlist");
        run.Work.Sequential.Should().BeTrue("1000 s past the one keyframe: a sequential run");
        await run.WriteAsync(250);
        using (var segment = await indexed) segment.Outcome.Should().Be(SegmentWaitOutcome.Ready);
        Volatile.Read(ref asked).Should().Be(1, "asked once");
        await engine.CloseAsync(set);
    }

    /******************************************************************
     *  Item 8
     ******************************************************************/

    [Fact]
    public async Task Lower_rung_encode_ahead_and_a_one_segment_start_are_never_sequential_runs()
    {
        var fake = new FakeChunkExecutor();
        await using var engine = new PlaybackEngine(new PlaybackEngineOptions
        {
            TickInterval = TimeSpan.FromMilliseconds(40), SegmentWaitTimeout = TimeSpan.FromSeconds(5), RetryDelay = TimeSpan.FromMilliseconds(20),
            SingleDemuxDirectStream = false,
        }, fake, () => Cache("lower"), () => new SchedulerLimits(4, 8, LowerRungAhead: true), () => 1L << 30);
        var plan = OneKeyframe();
        var set = engine.Open(TwoRungs(plan, 1600, "ps_lower"));
        var waiting = engine.GetSegmentAsync(set, set.Video[0], 400, CancellationToken.None);
        var main = await fake.NextAsync();
        main.Work.Sequential.Should().BeTrue();
        await main.WriteAsync(400);
        (await waiting).Dispose();
        var lower = await fake.NextAsync();
        lower.Work.Primary.Key.Should().Be(set.Video[1].Key, "the rung below is encoded ahead at the lowest priority");
        lower.Work.Sequential.Should().BeFalse("lower-rung encode-ahead yields its slot to anything: it never holds a process to the end");
        engine.GetMetrics().Jobs.Single(j => j.Id == lower.Work.Id).End.Should().BeLessThan(plan.Count);
        await engine.CloseAsync(set);

        // A start at the last segment: one segment, never a sequential run (it would wait paced after it).
        var fake2 = new FakeChunkExecutor();
        await using var engine2 = EngineTestSupport.Engine(fake2, Cache("last"));
        var last = engine2.Open(EngineTestSupport.RungRequest(plan, start: plan.Boundaries[^1], owner: "ps_last"));
        var lastSegment = engine2.GetSegmentAsync(last, last.Video[0], plan.Count - 1, CancellationToken.None);
        var one = await fake2.NextAsync();
        one.Work.Sequential.Should().BeFalse();
        (one.Work.End - one.Work.Start).Should().Be(1);
        await one.WriteAsync(plan.Count - 1).WaitAsync(TimeSpan.FromSeconds(5));
        (await lastSegment).Dispose();
        engine2.GetMetrics().Counters.SequentialRuns.Should().Be(0);
        await engine2.CloseAsync(last);
    }

    /******************************************************************
     *  The init is answered like the first segment
     ******************************************************************/

    [Fact]
    public async Task An_init_asked_beside_the_first_fragment_is_answered_preparing_from_the_runs_lead_and_held_once_its_estimate_fits()
    {
        // hls.js asks a quality's init in parallel with its first fragment. The init is written with the run's first output, after the
        // lead: the fragment answered "preparing" after 5 s, the init must not answer "busy" after the whole 20 s hold.
        var fake = new FakeChunkExecutor();
        await using var engine = EngineTestSupport.Engine(fake, Cache("init"), configure: o =>
        {
            o.Clock = () => Clock;
            o.StallTimeout = TimeSpan.FromSeconds(120);
            o.SegmentWaitTimeout = TimeSpan.FromSeconds(20);
            o.PreparingAnswerAfter = TimeSpan.FromMilliseconds(400);
        });
        var set = engine.Open(EngineTestSupport.RungRequest(OneKeyframe(), start: 1600, owner: "ps_init"));
        var started = DateTime.UtcNow;
        var init = engine.GetInitAsync(set, set.Video[0], CancellationToken.None);
        var segment = engine.GetSegmentAsync(set, set.Video[0], 400, CancellationToken.None);
        var run = await fake.NextAsync();
        run.Work.Sequential.Should().BeTrue("a 1600 s lead");
        using (var first = await init)
        {
            first.Outcome.Should().Be(SegmentWaitOutcome.Timeout);
            first.Reason.Should().Be(CapacityReasons.Preparing, "the run that will write the init decodes a 1600 s lead");
            first.ReadyInSeconds.Should().BeNull("no progress report yet: no estimate");
            first.RetryAfter.Should().Be(TimeSpan.FromSeconds(1), "an unknown estimate asks again in 1 s");
            (DateTime.UtcNow - started).Should().BeLessThan(TimeSpan.FromSeconds(5), "answered with the fragment, before a player's 8 s first-byte timer");
        }
        using (var fragment = await segment) fragment.Reason.Should().Be(CapacityReasons.Preparing);

        run.Primary.DecodeProgress(100);
        Advance(1);
        run.Primary.DecodeProgress(130);                          // 30 media-s per s: 49 s to the lead's end, more than the hold
        var asked = DateTime.UtcNow;
        using (var second = await engine.GetInitAsync(set, set.Video[0], CancellationToken.None))
        {
            (DateTime.UtcNow - asked).Should().BeLessThan(TimeSpan.FromSeconds(5));
            second.Reason.Should().Be(CapacityReasons.Preparing);
            second.ReadyInSeconds.Should().BeApproximately((1600 - 130) / 30.0, 0.1, "the rest of the lead at the measured decode speed (the init needs no encode)");
            second.RetryAfter.Should().Be(TimeSpan.FromSeconds(10), "the estimate, at most 10 s");
        }
        using (var fragment = await engine.GetSegmentAsync(set, set.Video[0], 400, CancellationToken.None))
            fragment.ReadyInSeconds.Should().BeApproximately((1600 - 130) / 30.0 + 4 / 2.0, 0.1, "the fragment adds its encode");

        // Nearly at the lead's end: the estimates fit the hold, so the requests wait for what the run writes.
        Advance(0.5);
        run.Primary.DecodeProgress(1590);
        var heldInit = engine.GetInitAsync(set, set.Video[0], CancellationToken.None);
        var heldSegment = engine.GetSegmentAsync(set, set.Video[0], 400, CancellationToken.None);
        await Task.Delay(1200);
        heldInit.IsCompleted.Should().BeFalse("the init's estimate fits the hold: it waits instead of answering at the early mark");
        heldSegment.IsCompleted.Should().BeFalse("so does the fragment's");
        var info = Fmp4InitParser.Parse(SomeInit);
        (await run.Primary.WriteInitAsync(SomeInit, info, CancellationToken.None)).Should().Be(InitWriteOutcome.Written);
        using (var ready = await heldInit) ready.Outcome.Should().Be(SegmentWaitOutcome.Ready);
        await run.WriteAsync(400);
        using (var ready = await heldSegment) ready.Outcome.Should().Be(SegmentWaitOutcome.Ready);
        engine.GetMetrics().Counters.PreparingAnswers.Should().Be(4);
        await engine.CloseAsync(set);
    }

    [Fact]
    public async Task An_init_or_segment_whose_producer_is_queued_or_has_no_long_lead_is_never_answered_preparing()
    {
        // An ordinary chunk writes the init with its first frame: the request waits for it. A rendition whose run waits for a slot is busy.
        var fake = new FakeChunkExecutor();
        await using (var engine = EngineTestSupport.Engine(fake, Cache("init-plain"), configure: o =>
        {
            o.SegmentWaitTimeout = TimeSpan.FromSeconds(10);
            o.PreparingAnswerAfter = TimeSpan.FromMilliseconds(300);
        }))
        {
            var set = engine.Open(EngineTestSupport.RungRequest(Dense(), start: 1600, owner: "ps_plain"));
            var init = engine.GetInitAsync(set, set.Video[0], CancellationToken.None);
            var chunk = await fake.NextAsync();
            chunk.Work.Sequential.Should().BeFalse("keyframes every 4 s");
            await Task.Delay(1200);
            init.IsCompleted.Should().BeFalse("its producer has no long lead: the init comes with its first frame");
            (await chunk.Primary.WriteInitAsync(SomeInit, Fmp4InitParser.Parse(SomeInit), CancellationToken.None)).Should().Be(InitWriteOutcome.Written);
            using (var ready = await init) ready.Outcome.Should().Be(SegmentWaitOutcome.Ready);
            await engine.CloseAsync(set);
        }

        // One slot, taken by another viewer's run decoding its lead (never preempted): this viewer's run is queued — "busy", at the hold's end.
        var fake2 = new FakeChunkExecutor();
        await using var busy = EngineTestSupport.Engine(fake2, Cache("init-queued"), transcodeSlots: 1, configure: o =>
        {
            o.SegmentWaitTimeout = TimeSpan.FromSeconds(2);
            o.PreparingAnswerAfter = TimeSpan.FromMilliseconds(300);
        });
        var first = busy.Open(EngineTestSupport.RungRequest(OneKeyframe(), start: 1600, owner: "ps_first"));
        var holder = await fake2.NextAsync();
        holder.Work.Sequential.Should().BeTrue();
        var queued = busy.Open(EngineTestSupport.RungRequest(OneKeyframe(), start: 1600, owner: "ps_queued", fileId: 2));
        var asked = DateTime.UtcNow;
        var queuedInit = busy.GetInitAsync(queued, queued.Video[0], CancellationToken.None);
        var queuedSegment = busy.GetSegmentAsync(queued, queued.Video[0], 400, CancellationToken.None);
        using (var answer = await queuedInit)
        {
            answer.Outcome.Should().Be(SegmentWaitOutcome.Timeout);
            answer.Reason.Should().Be(CapacityReasons.Busy, "its producer has not started: no slot");
            (DateTime.UtcNow - asked).Should().BeGreaterThan(TimeSpan.FromSeconds(1.5), "held to the end of the wait, not answered at the early mark");
        }
        using (var answer = await queuedSegment) answer.Reason.Should().Be(CapacityReasons.Busy);
        busy.GetMetrics().Jobs.Where(j => j.Status == "running").Should().ContainSingle("the other viewer's lead keeps its slot");
        busy.GetMetrics().Counters.PreparingAnswers.Should().Be(0);
        await busy.CloseAsync(queued);
        await busy.CloseAsync(first);
    }

    [Fact]
    public async Task While_the_files_index_is_read_the_init_and_every_segment_request_are_answered_preparing_with_its_retry_after()
    {
        // The requests already waiting when the index wait starts — the init's too — are held while the index is read (a scan of a
        // second answers them 200: the start target is 1–2 s) and answered at their early mark if it still reads — with the index
        // wait's reason and Retry-After, not the ordinary 2 s (the contract says 5), and never left until their hold runs out ("busy").
        var fake = new FakeChunkExecutor();
        await using var engine = EngineTestSupport.Engine(fake, Cache("index"), configure: o =>
        {
            o.SegmentWaitTimeout = TimeSpan.FromSeconds(10);
            o.PreparingAnswerAfter = TimeSpan.FromSeconds(1);
        });
        var plan = SegmentPlanner.Plan(null, 1300, SegmentPlanMode.Fixed, 24, seekBySearch: true);
        var scan = new TaskCompletionSource<KeyframeIndex?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var set = engine.Open(EngineTestSupport.RungRequest(plan, start: 1000, owner: "ps_index") with { IndexScan = _ => scan.Task });
        var asked = DateTime.UtcNow;
        var init = engine.GetInitAsync(set, set.Video[0], CancellationToken.None);
        var segment = engine.GetSegmentAsync(set, set.Video[0], 250, CancellationToken.None);
        var blind = await fake.NextAsync();
        FfmpegPlaybackArgs.PrerollSeek(blind.Work.Plan, blind.Work.Start).Should().BeTrue();
        blind.Complete();                                         // no frame after its preroll: the index is read first
        foreach (var answer in new[] { await segment, await init })
        {
            using (answer)
            {
                answer.Reason.Should().Be(CapacityReasons.Preparing);
                answer.RetryAfter.Should().Be(TimeSpan.FromSeconds(5), "the index wait's Retry-After, also for a request that waited when it began");
            }
        }
        (DateTime.UtcNow - asked).Should().BeGreaterThan(TimeSpan.FromSeconds(0.9), "held to the early mark while the index is read")
            .And.BeLessThan(TimeSpan.FromSeconds(5), "answered at the early mark — not at the hold's end");
        using (var later = await engine.GetInitAsync(set, set.Video[0], CancellationToken.None))
        {
            later.Reason.Should().Be(CapacityReasons.Preparing);
            later.RetryAfter.Should().Be(TimeSpan.FromSeconds(5));
        }
        using (var later = await engine.GetSegmentAsync(set, set.Video[0], 251, CancellationToken.None))
        {
            later.Reason.Should().Be(CapacityReasons.Preparing);
            later.RetryAfter.Should().Be(TimeSpan.FromSeconds(5));
        }
        engine.GetMetrics().Counters.PreparingAnswers.Should().Be(4, "every one of them is a \"preparing\" answer");
        scan.SetResult(Index(0));
        var run = await fake.NextAsync();
        run.Work.Plan.SeekFrom.Should().NotBeNull();
        await engine.CloseAsync(set);
    }

    /******************************************************************
     *  A quality left during its lead never decodes beside the one waited for
     ******************************************************************/

    [Fact]
    public async Task A_quality_left_during_its_lead_yields_to_the_quality_the_player_waits_for()
    {
        // Spare slots (4). The player asked for 720, its lead decode started, and it stepped down to 360 (kept by the grace on "spare
        // capacity", the left run would decode the same source beside the run the player waits for, each at half speed). The waited-for
        // run has the CPU to itself: the left one stops.
        var fake = new FakeChunkExecutor();
        await using var engine = EngineTestSupport.Engine(fake, Cache("yield"), transcodeSlots: 4, configure: o =>
        {
            o.Clock = () => Clock;
            o.SegmentWaitTimeout = TimeSpan.FromSeconds(30);
            o.PreparingAnswerAfter = TimeSpan.FromSeconds(30);
        });
        var set = engine.Open(TwoRungs(OneKeyframe(), 1600, "ps_yield"));
        using var gaveUp = new CancellationTokenSource();
        var top = engine.GetSegmentAsync(set, set.Video[0], 400, gaveUp.Token);
        var high = await fake.NextAsync();
        high.Work.Primary.Key.Should().Be(set.Video[0].Key);
        engine.Tick();                                            // its request waits on it
        Advance(5);
        gaveUp.Cancel();
        await DroppedAsync(top);
        var low = engine.GetSegmentAsync(set, set.Video[1], 400, CancellationToken.None);
        var lower = await NextForAsync(fake, set.Video[1].Key);
        engine.Tick();
        await EngineTestSupport.WaitUntilAsync(() => high.Cancelled, "the left quality's lead stops for the one the player waits for");
        var counters = engine.GetMetrics().Counters;
        counters.LeadGraceYielded.Should().Be(1);
        counters.Preempted.Should().Be(0, "it yielded; nothing needed its slot");
        for (var i = 0; i < 3; i++) { Advance(1); engine.Tick(); }
        lower.Cancelled.Should().BeFalse("the waited-for run goes on");
        await lower.WriteAsync(400);
        using (var segment = await low) segment.Outcome.Should().Be(SegmentWaitOutcome.Ready);
        await engine.CloseAsync(set);
    }

    [Fact]
    public async Task Nothing_waited_for_keeps_a_left_lead_for_its_grace_and_another_viewers_start_makes_it_yield()
    {
        var fake = new FakeChunkExecutor();
        await using var engine = EngineTestSupport.Engine(fake, Cache("yield-other"), transcodeSlots: 4, configure: o =>
        {
            o.Clock = () => Clock;
            o.SegmentWaitTimeout = TimeSpan.FromSeconds(30);
            o.PreparingAnswerAfter = TimeSpan.FromSeconds(30);
        });
        var (set, high, ahead) = await StepDownToCachedExpectingAheadAsync(engine, fake, "ps_grace_other");
        for (var i = 0; i < 4; i++) { Advance(5); engine.Tick(); }
        high.Cancelled.Should().BeFalse("no viewer waits for anything: the left quality keeps decoding for its grace");
        ahead!.Cancelled.Should().BeFalse();
        engine.GetMetrics().Counters.LeadGraceKept.Should().Be(1);
        engine.GetMetrics().Counters.LeadGraceYielded.Should().Be(0, "encode-ahead nobody waits for yet is not a reason to yield");

        // Another viewer starts far into another film: its first picture comes before a quality nobody fetches — from the moment its start
        // runs (open primes it), before its player has asked for anything: it is urgent, and its viewer is about to wait for it.
        var other = engine.Open(EngineTestSupport.RungRequest(OneKeyframe(), start: 1200, owner: "ps_grace_viewer", fileId: 2));
        var start = await NextForAsync(fake, other.Video[0].Key);
        engine.Tick();
        await EngineTestSupport.WaitUntilAsync(() => high.Cancelled, "another viewer's start: the grace run yields");
        engine.GetMetrics().Counters.LeadGraceYielded.Should().Be(1);
        var theirs = engine.GetSegmentAsync(other, other.Video[0], 300, CancellationToken.None);
        start.Cancelled.Should().BeFalse();
        ahead.Cancelled.Should().BeFalse("only a run kept by the grace yields");
        Leave(theirs);
        await engine.CloseAsync(other);
        await engine.CloseAsync(set);
    }

    [Fact]
    public async Task A_left_run_past_its_lead_is_kept_beside_a_waited_lead_while_its_grace_and_range_hold()
    {
        // Paced after its lead, a kept run uses no CPU: a lead decode someone waits for is no reason to stop it. Its grace still ends, and
        // a seek out of its range still stops it.
        var fake = new FakeChunkExecutor();
        await using var engine = EngineTestSupport.Engine(fake, Cache("grace-paced"), transcodeSlots: 4, configure: o =>
        {
            o.Clock = () => Clock;
            o.LeadGraceSeconds = 60;
            o.SegmentWaitTimeout = TimeSpan.FromSeconds(30);
            o.PreparingAnswerAfter = TimeSpan.FromSeconds(30);
        });
        var set = engine.Open(TwoRungs(OneKeyframe(), 1600, "ps_paced"));
        var top = engine.GetSegmentAsync(set, set.Video[0], 400, CancellationToken.None);
        var high = await fake.NextAsync();
        engine.Tick();
        await high.WriteAsync(400);                               // its lead is decoded
        (await top).Dispose();
        var low = engine.GetSegmentAsync(set, set.Video[1], 401, CancellationToken.None);   // the player switches; the new quality decodes its lead
        var lower = await NextForAsync(fake, set.Video[1].Key);
        engine.Tick();
        Leave(high.WriteAsync(401));                              // nobody fetches 720 now: it waits paced after its next segment
        await EngineTestSupport.WaitUntilAsync(() => engine.GetMetrics().Jobs.Any(j => j.Id == high.Work.Id && j.Paced), "the left run waits paced");
        for (var i = 0; i < 4; i++) { Advance(10); engine.Tick(); }
        high.Cancelled.Should().BeFalse("past its lead it costs nothing: kept for its grace beside the waited lead");
        lower.Cancelled.Should().BeFalse();
        engine.GetMetrics().Counters.LeadGraceYielded.Should().Be(0);
        engine.GetMetrics().Counters.LeadGraceKept.Should().Be(1);
        Advance(25);
        engine.Tick();
        await EngineTestSupport.WaitUntilAsync(() => high.Cancelled, "the grace ended");

        // Back on 720 (its lead decoded again), then a seek out of its range: stopped at once although it is past its lead.
        var again = engine.GetSegmentAsync(set, set.Video[0], 402, CancellationToken.None);
        var high2 = await NextForAsync(fake, set.Video[0].Key);
        engine.Tick();
        await high2.WriteAsync(402);
        (await again).Dispose();
        engine.Seek(set, 3000);
        Leave(engine.GetSegmentAsync(set, set.Video[1], 750, CancellationToken.None));
        for (var i = 0; i < 3; i++) { Advance(1); engine.Tick(); }
        await EngineTestSupport.WaitUntilAsync(() => high2.Cancelled, "a seek out of its range ends the grace");
        Leave(low);
        await engine.CloseAsync(set);
    }

    [Fact]
    public async Task A_start_made_on_a_cluster_node_does_not_make_a_local_left_lead_yield()
    {
        // The waited-for quality is made on a node (this host's one slot holds the left quality's lead): it takes none of this host's
        // CPU, so the kept lead decode goes on.
        var fake = new FakeChunkExecutor();
        var cluster = new Snacks.Tests.MediaServer.Realtime.PlacementCluster(Path.Combine(_work, "node-yield"), localCap: 1);
        cluster.AddNode("node-yield", [Snacks.Tests.MediaServer.Realtime.PlacementCluster.Encoder(PlaybackEncoders.Libx264)]);
        await using var engine = EngineTestSupport.Engine(fake, Cache("node-yield"), transcodeSlots: 1, configure: o =>
        {
            o.Clock = () => Clock;
            o.SegmentWaitTimeout = TimeSpan.FromSeconds(30);
            o.PreparingAnswerAfter = TimeSpan.FromSeconds(30);
        });
        engine.PlacementOverride = cluster.Placement;
        var request = TwoRungs(OneKeyframe(), 1600, "ps_node_yield");
        // 360 is an open rung (any producer may make it: a node too); 720 is made here.
        var set = engine.Open(request with { Video = [request.Video[0], new VideoRenditionRequest("360", Transcode: EngineTestSupport.Rung(), Open: true)] });
        using var gaveUp = new CancellationTokenSource();
        var top = engine.GetSegmentAsync(set, set.Video[0], 400, gaveUp.Token);
        var high = await fake.NextAsync();
        high.Work.Placement.Should().NotBeNull();
        high.Work.Placement!.Remote.Should().BeFalse("the left quality decodes here");
        engine.Tick();
        Advance(5);
        gaveUp.Cancel();
        await DroppedAsync(top);
        var low = engine.GetSegmentAsync(set, set.Video[1], 400, CancellationToken.None);
        var lower = await NextForAsync(fake, set.Video[1].Key);
        lower.Work.Placement!.Remote.Should().BeTrue("this host's slot is taken: the start goes to the node");
        for (var i = 0; i < 3; i++) { Advance(1); engine.Tick(); }
        high.Cancelled.Should().BeFalse("a node's decode takes nothing from this host");
        engine.GetMetrics().Counters.LeadGraceYielded.Should().Be(0);
        Leave(low);
        await engine.CloseAsync(set);
    }

    [Fact]
    public async Task A_run_kept_only_by_the_grace_is_not_a_first_chunk_new_sessions_wait_for()
    {
        // One slot, held by the left quality's lead decode (kept by the grace). Admission estimates a new session's first segment from the
        // first chunks in flight: the kept run is nobody's first chunk (not counted as if a start occupied the slot), nor does it
        // hold back its own session's encode-ahead (see StepDownToCachedAsync).
        var fake = new FakeChunkExecutor();
        await using var engine = EngineTestSupport.Engine(fake, Cache("grace-admission"), transcodeSlots: 1, configure: o =>
        {
            o.Clock = () => Clock;
            o.SegmentWaitTimeout = TimeSpan.FromSeconds(30);
            o.PreparingAnswerAfter = TimeSpan.FromSeconds(30);
        });
        var (set, high, _) = await StepDownToCachedExpectingAheadAsync(engine, fake, "ps_grace_admit", expectAhead: false);
        for (var i = 0; i < 3; i++) { Advance(1); engine.Tick(); }
        high.Cancelled.Should().BeFalse("kept by the grace");
        engine.GetMetrics().Counters.LeadGraceKept.Should().Be(1);
        var first = engine.GetMetrics().Counters.AverageTranscodeFirstSegmentSeconds ?? 1.0;
        engine.GetAdmission().EstimatedFirstSegmentSeconds.Should().BeApproximately(first, 1e-9, "no first chunk is in flight: a new session does not wait for a slot");
        await engine.CloseAsync(set);
    }

    /******************************************************************
     *  Estimates
     ******************************************************************/

    [Fact]
    public async Task An_estimate_counts_down_between_reports_and_is_dropped_once_its_producer_stops_moving()
    {
        var fake = new FakeChunkExecutor();
        await using var engine = EngineTestSupport.Engine(fake, Cache("eta-age"), configure: o =>
        {
            o.Clock = () => Clock;
            o.StallTimeout = TimeSpan.FromSeconds(120);
            o.SegmentWaitTimeout = TimeSpan.FromSeconds(3);
            o.PreparingAnswerAfter = TimeSpan.FromMilliseconds(200);
        });
        var set = engine.Open(EngineTestSupport.RungRequest(OneKeyframe(), start: 1600, owner: "ps_age"));
        Leave(engine.GetSegmentAsync(set, set.Video[0], 400, CancellationToken.None));
        var run = await fake.NextAsync();
        run.Primary.DecodeProgress(100);
        Advance(1);
        run.Primary.DecodeProgress(150);                          // 50 media-s per s
        async Task<PlaybackFileResult> AskAsync() => await engine.GetSegmentAsync(set, set.Video[0], 400, CancellationToken.None);

        double first;
        using (var answer = await AskAsync())
        {
            answer.Reason.Should().Be(CapacityReasons.Preparing);
            first = answer.ReadyInSeconds!.Value;
            first.Should().BeApproximately((1600 - 150) / 50.0 + 4 / 2.0, 0.2, "the rest of the lead at 50×, then the segment's encode");
        }
        Advance(0.5);
        using (var answer = await AskAsync())
            answer.ReadyInSeconds.Should().BeApproximately(first - 0.5, 0.2, "half a second later, half a second sooner");
        Advance(2.0);                                             // no report for 2.5 s — dozens of its 0.1 s intervals
        using (var answer = await AskAsync())
        {
            answer.Reason.Should().Be(CapacityReasons.Preparing, "it is still its producer");
            answer.ReadyInSeconds.Should().BeNull("the decode stopped moving: a figure nothing moves toward is not given");
            answer.RetryAfter.Should().Be(TimeSpan.FromSeconds(1), "no estimate: 1 s");
        }
        run.Primary.DecodeProgress(300);
        using (var answer = await AskAsync())
            answer.ReadyInSeconds.Should().NotBeNull("it moves again").And.BeLessThan(first);
        await engine.CloseAsync(set);
    }

    [Fact]
    public async Task Past_its_lead_a_runs_estimate_is_its_encode_and_is_dropped_when_it_stops_writing()
    {
        var fake = new FakeChunkExecutor();
        await using var engine = EngineTestSupport.Engine(fake, Cache("eta-encode"), configure: o =>
        {
            o.Clock = () => Clock;
            o.StallTimeout = TimeSpan.FromSeconds(120);
            o.SegmentWaitTimeout = TimeSpan.FromSeconds(3);
            o.PreparingAnswerAfter = TimeSpan.FromMilliseconds(200);
        });
        var set = engine.Open(EngineTestSupport.RungRequest(OneKeyframe(), start: 1600, owner: "ps_encode"));
        var first = engine.GetSegmentAsync(set, set.Video[0], 400, CancellationToken.None);
        var run = await fake.NextAsync();
        await run.WriteAsync(400);                                // its lead is decoded; it produces on (the window wants 401 …)
        (await first).Dispose();
        using (var answer = await engine.GetSegmentAsync(set, set.Video[0], 405, CancellationToken.None))
        {
            answer.Reason.Should().Be(CapacityReasons.Preparing, "a sequential run on its way to the segment");
            answer.ReadyInSeconds.Should().BeApproximately((1620 + 4 - 1604) / 2.0, 0.1, "the encode from where it is (2× without a measurement)");
        }
        Advance(5);                                               // nothing written for 5 s: within three of its 2 s segments
        using (var answer = await engine.GetSegmentAsync(set, set.Video[0], 405, CancellationToken.None))
            answer.ReadyInSeconds.Should().NotBeNull();
        Advance(2);                                               // 7 s: overdue
        using (var answer = await engine.GetSegmentAsync(set, set.Video[0], 405, CancellationToken.None))
        {
            answer.Reason.Should().Be(CapacityReasons.Preparing);
            answer.ReadyInSeconds.Should().BeNull("it stopped writing: no figure");
        }
        await engine.CloseAsync(set);
    }

    [Fact]
    public async Task An_estimate_follows_the_speed_its_lead_decodes_at_now()
    {
        // 20 s at 10× (another lead shared the CPU), then 12 s at 100× alone: the estimate uses the recent speed, not the lead's average
        // (the average would run ≈ 7.5 s long after two leads of one source decoded together).
        var fake = new FakeChunkExecutor();
        await using var engine = EngineTestSupport.Engine(fake, Cache("eta-speed"), configure: o =>
        {
            o.Clock = () => Clock;
            o.StallTimeout = TimeSpan.FromSeconds(120);
            o.SegmentWaitTimeout = TimeSpan.FromSeconds(3);
            o.PreparingAnswerAfter = TimeSpan.FromMilliseconds(200);
        });
        var set = engine.Open(EngineTestSupport.RungRequest(OneKeyframe(), start: 1600, owner: "ps_speed"));
        Leave(engine.GetSegmentAsync(set, set.Video[0], 400, CancellationToken.None));
        var run = await fake.NextAsync();
        var at = 0.0;
        for (var t = 1; t <= 20; t++) { Advance(1); at += 10; run.Primary.DecodeProgress(at); }
        for (var t = 1; t <= 12; t++) { Advance(1); at += 100; run.Primary.DecodeProgress(at); }
        at.Should().Be(1400);
        using var answer = await engine.GetSegmentAsync(set, set.Video[0], 400, CancellationToken.None);
        answer.Reason.Should().Be(CapacityReasons.Preparing);
        answer.ReadyInSeconds.Should().BeApproximately(200 / 100.0 + 4 / 2.0, 0.3, "200 s of lead left at today's 100×, then the encode (the average, 45×, says 6.4 s)");
        await engine.CloseAsync(set);
    }

    /******************************************************************
     *  Item 6: "preparing" ends with its producer; progress, estimates and bounds
     ******************************************************************/

    [Fact]
    public async Task A_producer_being_stopped_prepares_nothing_and_its_replacement_answers_with_its_own_progress()
    {
        // The stall watchdog stopped the run; it takes a moment to end (held here). Meanwhile the request is not answered "preparing" from
        // a producer that will never write its segment — then its retry answers, with no estimate of its own yet.
        var fake = new FakeChunkExecutor { HoldStops = true };
        await using var engine = EngineTestSupport.Engine(fake, Cache("stopping"), configure: o =>
        {
            o.Clock = () => Clock;
            o.StallTimeout = TimeSpan.FromSeconds(1);
            o.SegmentWaitTimeout = TimeSpan.FromSeconds(1.5);
            o.PreparingAnswerAfter = TimeSpan.FromMilliseconds(300);
        });
        var set = engine.Open(EngineTestSupport.RungRequest(OneKeyframe(), start: 1600, owner: "ps_stopping"));
        Leave(engine.GetSegmentAsync(set, set.Video[0], 400, CancellationToken.None));
        var run = await fake.NextAsync();
        run.Primary.DecodeProgress(100);
        Advance(1);
        run.Primary.DecodeProgress(150);
        using (var answer = await engine.GetSegmentAsync(set, set.Video[0], 400, CancellationToken.None))
            answer.ReadyInSeconds.Should().NotBeNull("it reports its progress");

        Advance(new PlaybackEngineOptions { StallTimeout = TimeSpan.FromSeconds(1) }.StallTimeoutFor(4, null) + 1);
        engine.Tick();
        await EngineTestSupport.WaitUntilAsync(() => run.Cancelled, "the watchdog stops it");
        var asked = DateTime.UtcNow;
        using (var answer = await engine.GetSegmentAsync(set, set.Video[0], 400, CancellationToken.None))
        {
            answer.Reason.Should().Be(CapacityReasons.Busy, "a producer being stopped prepares nothing");
            (DateTime.UtcNow - asked).Should().BeGreaterThan(TimeSpan.FromSeconds(1.2), "not answered at the early mark");
        }
        run.EndStop();
        await EngineTestSupport.WaitUntilAsync(() => engine.GetMetrics().Jobs.All(j => j.Id != run.Work.Id), "the stopped run has ended");
        Advance(1);                                               // past its retry delay
        engine.Tick();
        var retry = await fake.NextAsync();
        retry.Work.Start.Should().Be(400);
        using (var answer = await engine.GetSegmentAsync(set, set.Video[0], 400, CancellationToken.None))
        {
            answer.Reason.Should().Be(CapacityReasons.Preparing, "its retry decodes the lead again");
            answer.ReadyInSeconds.Should().BeNull("the retry has reported nothing yet: the stopped run's numbers are not reused");
        }
        await engine.CloseAsync(set);
    }

    [Fact]
    public async Task A_producer_that_fails_for_the_last_time_ends_preparing_at_once()
    {
        var fake = new FakeChunkExecutor();
        await using var engine = EngineTestSupport.Engine(fake, Cache("crash"), configure: o =>
        {
            o.FailureLimit = 1;
            o.SegmentWaitTimeout = TimeSpan.FromSeconds(20);
            o.PreparingAnswerAfter = TimeSpan.FromSeconds(20);
        });
        var set = engine.Open(EngineTestSupport.RungRequest(OneKeyframe(), start: 1600, owner: "ps_crash"));
        var waiting = engine.GetSegmentAsync(set, set.Video[0], 400, CancellationToken.None);
        var run = await fake.NextAsync();
        run.Primary.DecodeProgress(100);
        await Task.Delay(300);
        var crashed = DateTime.UtcNow;
        run.Fail("synthetic: decoder crashed");
        using (var answer = await waiting)
        {
            answer.Outcome.Should().Be(SegmentWaitOutcome.Failed);
            answer.Reason.Should().BeNull("a production failure, not preparing");
            answer.Error.Should().Contain("decoder crashed");
            (DateTime.UtcNow - crashed).Should().BeLessThan(TimeSpan.FromSeconds(3), "answered when it failed");
        }
        using (var again = await engine.GetSegmentAsync(set, set.Video[0], 400, CancellationToken.None))
        {
            again.Outcome.Should().Be(SegmentWaitOutcome.Failed, "the segment cools down: answered at once");
            again.Reason.Should().BeNull();
        }
        await engine.CloseAsync(set);
    }

    [Fact]
    public async Task A_decode_position_that_repeats_or_goes_back_is_not_progress()
    {
        var fake = new FakeChunkExecutor();
        await using var engine = EngineTestSupport.Engine(fake, Cache("repeat"), configure: o =>
        {
            o.Clock = () => Clock;
            o.StallTimeout = TimeSpan.FromSeconds(1);
            o.FailureLimit = 1;
            o.SegmentWaitTimeout = TimeSpan.FromSeconds(60);
            o.PreparingAnswerAfter = TimeSpan.FromSeconds(60);
        });
        var set = engine.Open(EngineTestSupport.RungRequest(OneKeyframe(), start: 1600, owner: "ps_repeat"));
        var waiting = engine.GetSegmentAsync(set, set.Video[0], 400, CancellationToken.None);
        var run = await fake.NextAsync();
        run.Primary.DecodeProgress(500);
        var allowance = new PlaybackEngineOptions { StallTimeout = TimeSpan.FromSeconds(1) }.StallTimeoutFor(4, null);
        for (var t = 1; t <= allowance + 2; t++)
        {
            Advance(1);
            run.Primary.DecodeProgress(t % 2 == 0 ? 500 : 480);   // the same line again, or an earlier one
            engine.Tick();
        }
        await EngineTestSupport.WaitUntilAsync(() => run.Cancelled, "no advance for the allowance: stalled, however many lines it printed");
        using var failed = await waiting;
        failed.Error.Should().StartWith("stalled: no output and no decode progress");
        await engine.CloseAsync(set);
    }

    [FfmpegFact]
    public async Task Only_a_sequential_run_carries_the_decode_progress_tap()
    {
        if (OperatingSystem.IsWindows()) return;                  // a bash stand-in
        var ffmpeg = StandInRecordingKeys("fail");
        var argv = Path.Combine(Path.GetDirectoryName(ffmpeg)!, "argv.txt");
        await using var executor = new LocalChunkExecutor(new LocalChunkExecutorOptions { Priority = null }, binaries: new TestPlaybackBinaries { Ffmpeg = ffmpeg });
        foreach (var sequential in new[] { true, false })
        {
            File.Delete(argv);
            var scratch = Directory.CreateDirectory(Path.Combine(_work, "tap-" + sequential)).FullName;
            await executor.ExecuteAsync(Work(sequential, scratch), new DirectorySegmentSink(Path.Combine(scratch, "out")), null, CancellationToken.None);
            var args = await File.ReadAllLinesAsync(argv);
            string.Join(' ', args).Contains("snacks_lead").Should().Be(sequential, sequential ? "a sequential run reports its decode position" : "an ordinary chunk's argv is unchanged");
        }
    }

    [FfmpegFact]
    public async Task A_runs_side_file_is_gone_after_every_end_and_its_name_is_one_the_startup_cleanup_removes()
    {
        if (OperatingSystem.IsWindows()) return;                  // a bash stand-in
        if (!await PlaybackBinaries.SupportsOptionFilesAsync(PlaybackBinaries.FfmpegPath)) return;   // FFmpeg < 7: the list stays inline
        var names = new List<string>();
        foreach (var mode in new[] { "ok", "fail", "hang" })
        {
            var ffmpeg = StandInRecordingKeys(mode);
            var folder = Path.GetDirectoryName(ffmpeg)!;
            var scratch = Directory.CreateDirectory(Path.Combine(_work, "side-" + mode, TranscodeCache.ScratchFolder)).FullName;
            await using var executor = new LocalChunkExecutor(new LocalChunkExecutorOptions { Priority = null }, binaries: new TestPlaybackBinaries { Ffmpeg = ffmpeg });
            using var stop = new CancellationTokenSource();
            var work = Work(sequential: true, scratch);
            var running = executor.ExecuteAsync(work, new DirectorySegmentSink(Path.Combine(_work, "side-" + mode, "out")), null, stop.Token);
            await EngineTestSupport.WaitUntilAsync(() => File.Exists(Path.Combine(folder, "argv.txt")), $"the {mode} stand-in ran", TimeSpan.FromSeconds(20));
            if (mode == "hang") stop.Cancel();
            var outcome = await running.WaitAsync(TimeSpan.FromSeconds(20));
            if (mode == "hang") outcome.Kind.Should().Be(ChunkOutcomeKind.Stopped, "killed when its work was cancelled");
            else outcome.Kind.Should().NotBe(ChunkOutcomeKind.Stopped, $"it ended by itself ({mode})");
            var args = await File.ReadAllLinesAsync(Path.Combine(folder, "argv.txt"));
            var keys = args.SkipWhile(a => a != "-/force_key_frames").Skip(1).First();
            keys.Should().StartWith("file:");
            var path = keys["file:".Length..];
            Path.GetDirectoryName(path).Should().Be(scratch, "in the cache's scratch folder");
            var expected = FfmpegPlaybackArgs.TranscodeChunk(work.Primary.Input, work.Plan, work.Start, work.End - work.Start, work.Primary.Transcode!,
                                                             decodeProgress: true, forcedKeyframesFile: path).SideFiles.Single().Content;
            (await File.ReadAllTextAsync(Path.Combine(folder, "seen.keys"))).Should().Be(expected, "ffmpeg read the run's whole keyframe list from it");
            File.Exists(path).Should().BeFalse($"deleted after the run ({mode})");
            Directory.EnumerateFiles(scratch).Should().BeEmpty($"nothing of the run is left ({mode})");
            names.Add(Path.GetFileName(path));
        }

        // A crash leaves the file behind: the cache's startup cleanup removes exactly such files from tmp/.
        var root = Path.Combine(_work, "crashed-cache");
        var cache = new TranscodeCache(root, () => 1L << 30);
        cache.Initialize();
        var tmp = Directory.CreateDirectory(Path.Combine(root, TranscodeCache.ScratchFolder)).FullName;
        foreach (var name in names) File.WriteAllText(Path.Combine(tmp, name), "0,4,8");
        File.WriteAllText(Path.Combine(tmp, "notes.keys"), "not ours");            // not a producer's name
        new TranscodeCache(root, () => 1L << 30).Initialize();
        names.Should().OnlyContain(name => !File.Exists(Path.Combine(tmp, name)), "a crash's side files are cleaned at the next start");
        File.Exists(Path.Combine(tmp, "notes.keys")).Should().BeTrue("only the cache's own temporary names are deleted");
    }

    /******************************************************************
     *  init.mp4 and init/{n}.mp4 answer like their segment
     ******************************************************************/

    [Fact]
    public async Task Both_inits_answer_preparing_with_the_segments_retry_after_at_the_early_mark_and_init_n_carries_the_segments_estimate()
    {
        // init/{n}.mp4 (the init of segment n's producer: every open rung lists it before each segment) answers like its segment — never
        // "busy", Retry-After 10, no estimate, at the early mark while its segment is "preparing".
        var fake = new FakeChunkExecutor();
        await using var engine = ClockedEngine(fake, "init-early");
        var set = engine.Open(EngineTestSupport.RungRequest(OneKeyframe(), start: 1600, owner: "ps_init_early"));
        var video = set.Video[0];
        var started = DateTime.UtcNow;
        var initN = engine.GetSegmentInitAsync(set, video, 400, CancellationToken.None);
        var run = await fake.NextAsync();
        run.Work.Sequential.Should().BeTrue("a 1600 s lead");
        using (var first = await initN)
        {
            first.Outcome.Should().Be(SegmentWaitOutcome.Timeout);
            first.Reason.Should().Be(CapacityReasons.Preparing, "its segment's producer decodes a 1600 s lead");
            first.RetryAfter.Should().Be(TimeSpan.FromSeconds(1), "no estimate yet: the segment's 1 s");
            first.ReadyInSeconds.Should().BeNull();
            (DateTime.UtcNow - started).Should().BeLessThan(TimeSpan.FromSeconds(2.5), "at the early mark, not at the hold's end");
        }

        run.Primary.DecodeProgress(100);
        Advance(1);
        run.Primary.DecodeProgress(130);                          // 30×: 49 s to the lead's end
        var answers = await Task.WhenAll(engine.GetSegmentAsync(set, video, 400, CancellationToken.None),
                                         engine.GetSegmentInitAsync(set, video, 400, CancellationToken.None),
                                         engine.GetInitAsync(set, video, CancellationToken.None));
        using var segment = answers[0];
        using var ofSegment = answers[1];
        using var init = answers[2];
        segment.Reason.Should().Be(CapacityReasons.Preparing);
        ofSegment.Reason.Should().Be(CapacityReasons.Preparing);
        ofSegment.RetryAfter.Should().Be(segment.RetryAfter, "init/{n} is answered exactly as its segment");
        ofSegment.ReadyInSeconds.Should().Be(segment.ReadyInSeconds, "the same estimate: it comes once its segment is there");
        segment.ReadyInSeconds.Should().BeApproximately((1600 - 130) / 30.0 + 4 / 2.0, 0.1, "the rest of the lead, then the segment's encode");
        init.Reason.Should().Be(CapacityReasons.Preparing);
        init.ReadyInSeconds.Should().BeApproximately((1600 - 130) / 30.0, 0.1, "init.mp4 is written with the first output: no encode term");
        init.RetryAfter.Should().Be(TimeSpan.FromSeconds(10));
        engine.GetMetrics().Counters.PreparingAnswers.Should().Be(4, "every one of them a \"preparing\" answer");

        // Once the segment is there, both inits are served at once.
        (await run.Primary.WriteInitAsync(SomeInit, Fmp4InitParser.Parse(SomeInit), CancellationToken.None)).Should().Be(InitWriteOutcome.Written);
        Leave(run.WriteAsync(400));
        await EngineTestSupport.WaitUntilAsync(() => engine.GetMetrics().Jobs.Any(j => j.Id == run.Work.Id && j.Written == 1), "the first segment is written");
        var asked = DateTime.UtcNow;
        using (var ready = await engine.GetSegmentInitAsync(set, video, 400, CancellationToken.None)) ready.Outcome.Should().Be(SegmentWaitOutcome.Ready);
        using (var ready = await engine.GetInitAsync(set, video, CancellationToken.None)) ready.Outcome.Should().Be(SegmentWaitOutcome.Ready);
        (DateTime.UtcNow - asked).Should().BeLessThan(TimeSpan.FromSeconds(1), "served at once");
        await engine.CloseAsync(set);
    }

    [Fact]
    public async Task At_the_holds_end_both_inits_and_the_segment_answer_preparing_while_their_producer_is_in_its_lead()
    {
        // No early mark (it is set past the hold): the hold's end decides — the init must not answer "busy" there.
        var fake = new FakeChunkExecutor();
        await using var engine = ClockedEngine(fake, "init-end", configure: o =>
        {
            o.SegmentWaitTimeout = TimeSpan.FromSeconds(1);
            o.PreparingAnswerAfter = TimeSpan.FromSeconds(5);
        });
        var set = engine.Open(EngineTestSupport.RungRequest(OneKeyframe(), start: 1600, owner: "ps_init_end"));
        var video = set.Video[0];
        var requests = new[]
        {
            engine.GetInitAsync(set, video, CancellationToken.None), engine.GetSegmentInitAsync(set, video, 400, CancellationToken.None),
            engine.GetSegmentAsync(set, video, 400, CancellationToken.None),
        };
        var run = await fake.NextAsync();
        run.Primary.DecodeProgress(100);
        Advance(1);
        run.Primary.DecodeProgress(150);
        var started = DateTime.UtcNow;
        foreach (var answer in await Task.WhenAll(requests))
        {
            using (answer)
            {
                answer.Outcome.Should().Be(SegmentWaitOutcome.Timeout);
                answer.Reason.Should().Be(CapacityReasons.Preparing, "at the hold's end its producer is still in its lead");
                answer.ReadyInSeconds.Should().NotBeNull();
            }
        }
        (DateTime.UtcNow - started).Should().BeLessThan(TimeSpan.FromSeconds(2));
        await engine.CloseAsync(set);
    }

    [Fact]
    public async Task Both_inits_of_a_queued_producer_are_busy_at_the_holds_end()
    {
        // One slot, taken by another viewer's lead (never preempted): this viewer's producer is queued — "busy", for init/{n} too.
        var fake = new FakeChunkExecutor();
        await using var engine = ClockedEngine(fake, "init-queued", slots: 1, configure: o => o.SegmentWaitTimeout = TimeSpan.FromSeconds(1.5));
        var holder = engine.Open(EngineTestSupport.RungRequest(OneKeyframe(), start: 1600, owner: "ps_init_holder"));
        (await fake.NextAsync()).Work.Sequential.Should().BeTrue();
        var queued = engine.Open(EngineTestSupport.RungRequest(OneKeyframe(), start: 1600, owner: "ps_init_queued", fileId: 2));
        var asked = DateTime.UtcNow;
        var answers = await Task.WhenAll(engine.GetSegmentInitAsync(queued, queued.Video[0], 400, CancellationToken.None),
                                         engine.GetInitAsync(queued, queued.Video[0], CancellationToken.None),
                                         engine.GetSegmentAsync(queued, queued.Video[0], 400, CancellationToken.None));
        foreach (var answer in answers)
        {
            using (answer)
            {
                answer.Outcome.Should().Be(SegmentWaitOutcome.Timeout);
                answer.Reason.Should().Be(CapacityReasons.Busy, "its producer has no slot yet: nothing is being prepared");
                answer.RetryAfter.Should().Be(TimeSpan.FromSeconds(2));
            }
        }
        (DateTime.UtcNow - asked).Should().BeGreaterThan(TimeSpan.FromSeconds(1.2), "held to the hold's end, not answered at the early mark");
        engine.GetMetrics().Counters.PreparingAnswers.Should().Be(0);
        await engine.CloseAsync(queued);
        await engine.CloseAsync(holder);
    }

    [Fact]
    public async Task An_init_one_of_whose_producers_is_past_or_without_a_lead_waits_for_it_and_otherwise_takes_the_soonest_lead_estimate()
    {
        // Keyframes at 0 and 2000 s: segment 400 (1600 s) decodes a 1600 s lead, segment 501 (2004 s) a 4 s one. The init is written with
        // whichever producer's first output comes first: with a short-lead chunk running it comes within moments — not "preparing".
        var fake = new FakeChunkExecutor();
        await using var engine = ClockedEngine(fake, "init-mixed", configure: o => o.SegmentWaitTimeout = TimeSpan.FromSeconds(4));
        var set = engine.Open(EngineTestSupport.RungRequest(Plan(0, 2000), start: 1600, owner: "ps_init_mixed"));
        var video = set.Video[0];
        Leave(engine.GetSegmentAsync(set, video, 400, CancellationToken.None));
        var lead = await fake.NextAsync();
        lead.Work.Sequential.Should().BeTrue();
        lead.Primary.DecodeProgress(100);
        Advance(1);
        lead.Primary.DecodeProgress(150);
        Leave(engine.GetSegmentAsync(set, video, 501, CancellationToken.None));
        var plain = await NextForAsync(fake, video.Key);
        plain.Work.Start.Should().Be(501);
        FfmpegPlaybackArgs.DecodeLead(plain.Work.Plan, 501).Should().BeLessThan(10, "next to a keyframe");
        var init = engine.GetInitAsync(set, video, CancellationToken.None);
        await Task.Delay(800);
        init.IsCompleted.Should().BeFalse("a producer without a long lead writes the init within moments: it is waited for, not \"preparing\"");
        (await plain.Primary.WriteInitAsync(SomeInit, Fmp4InitParser.Parse(SomeInit), CancellationToken.None)).Should().Be(InitWriteOutcome.Written);
        using (var ready = await init) ready.Outcome.Should().Be(SegmentWaitOutcome.Ready);
        await engine.CloseAsync(set);

        // Keyframes at 0 and 1000 s: two runs in their leads, 600 s (from 1000) and 900 s (from 0) to go at the same speed — the init's
        // estimate is the sooner one, with no encode term.
        var fake2 = new FakeChunkExecutor();
        await using var two = ClockedEngine(fake2, "init-soonest");
        var set2 = two.Open(EngineTestSupport.RungRequest(Plan(0, 1000), start: 900, owner: "ps_init_soonest"));
        var video2 = set2.Video[0];
        Leave(two.GetSegmentAsync(set2, video2, 225, CancellationToken.None));
        var near = await fake2.NextAsync();
        near.Work.Start.Should().Be(225);
        Advance(1);                                               // a far request after a quiet second: the viewer's seek (urgent)
        Leave(two.GetSegmentAsync(set2, video2, 400, CancellationToken.None));
        var far = await NextForAsync(fake2, video2.Key);
        far.Work.Start.Should().Be(400);
        near.Primary.DecodeProgress(0);
        far.Primary.DecodeProgress(1000);
        Advance(1);
        near.Primary.DecodeProgress(20);                          // 20×: 880 s left → 44 s
        far.Primary.DecodeProgress(1020);                         // 20×: 580 s left → 29 s
        using var answer = await two.GetInitAsync(set2, video2, CancellationToken.None);
        answer.Reason.Should().Be(CapacityReasons.Preparing);
        answer.ReadyInSeconds.Should().BeApproximately(580 / 20.0, 0.2, "the soonest of its producers' lead estimates");
        await two.CloseAsync(set2);
    }

    /******************************************************************
     *  The index wait
     ******************************************************************/

    [Fact]
    public async Task Requests_waiting_when_the_index_wait_begins_are_held_and_answered_preparing_with_its_retry_after_while_it_lasts()
    {
        // Requests waiting when the index wait begins (the init's too) are not answered at once — they are held, and one still waiting at
        // its early mark is answered with the index wait's reason and Retry-After, counted. (Answered at the wait's start, a scan of a
        // second would cost each of them a 5 s Retry-After; the start target is 1–2 s.)
        var fake = new FakeChunkExecutor();
        var scan = new TaskCompletionSource<KeyframeIndex?>(TaskCreationOptions.RunContinuationsAsynchronously);
        // The early mark runs on a stepped hold clock: on the real clock a test thread late by ~0.9 s (a loaded host) would find the
        // requests already answered at their early mark and fail the "held" check.
        var hold = new ManualHoldTime();
        await using var engine = EngineTestSupport.Engine(fake, Cache("s2"), configure: o =>
        {
            o.HoldTime = hold;
            o.Clock = () => Clock;
            o.SegmentWaitTimeout = TimeSpan.FromSeconds(10);
            o.PreparingAnswerAfter = TimeSpan.FromSeconds(1);
        });
        var plan = SegmentPlanner.Plan(null, 1300, SegmentPlanMode.Fixed, 24, seekBySearch: true);
        var set = engine.Open(EngineTestSupport.RungRequest(plan, start: 1000, owner: "ps_index_wait") with { IndexScan = _ => scan.Task });
        var init = engine.GetInitAsync(set, set.Video[0], CancellationToken.None);
        var segment = engine.GetSegmentAsync(set, set.Video[0], 250, CancellationToken.None);
        var initN = engine.GetSegmentInitAsync(set, set.Video[0], 250, CancellationToken.None);
        var blind = await fake.NextAsync();
        await Task.Delay(100);                                    // all three wait on it
        blind.Complete();                                         // no frame after its preroll: the index is read first
        await EngineTestSupport.WaitUntilAsync(() => engine.GetMetrics().Counters.IndexScans == 1, "the index scan is asked for");
        await Task.Delay(300);
        await hold.SettledAsync(init, segment, initN);
        new[] { init, segment, initN }.Should().OnlyContain(t => !t.IsCompleted, "held while the index is read — not answered at once");
        await hold.StepAsync(1, init, segment, initN);              // their early mark
        foreach (var answer in await Task.WhenAll(segment, init, initN))
        {
            using (answer)
            {
                answer.Reason.Should().Be(CapacityReasons.Preparing, "answered because the index was being read");
                answer.RetryAfter.Should().Be(TimeSpan.FromSeconds(5), "that wait's Retry-After");
            }
        }
        hold.Seconds.Should().BeGreaterThanOrEqualTo(1, "at their early mark");
        var counters = engine.GetMetrics().Counters;
        counters.IndexScans.Should().Be(1);
        counters.PreparingAnswers.Should().Be(3);
        scan.SetResult(null);
        await engine.CloseAsync(set);
    }

    [Fact]
    public async Task Another_viewers_start_without_a_long_lead_does_not_make_a_left_lead_yield_and_one_facing_a_long_lead_does()
    {
        // Not every urgent local start counts as "waited" — another viewer's 0.3 s first chunk must not stop a lead someone will come back to.
        var fake = new FakeChunkExecutor();
        // Room for both viewers' encode-ahead beside the far start: with every slot full the far start preempts the left lead instead
        // ("a run kept only by the lead grace is always a victim") — a different rule, which the engine's own ticks could reach first.
        await using var engine = ClockedEngine(fake, "yield-short", slots: 8);
        var (set, high) = await StepDownToCachedAsync(engine, fake, "ps_yield_short");
        engine.GetMetrics().Counters.LeadGraceKept.Should().Be(1);
        var other = engine.Open(EngineTestSupport.RungRequest(Dense(), start: 1200, owner: "ps_yield_viewer", fileId: 2));
        var theirs = engine.GetSegmentAsync(other, other.Video[0], 300, CancellationToken.None);
        var start = await NextForAsync(fake, other.Video[0].Key);
        FfmpegPlaybackArgs.DecodeLead(start.Work.Plan, start.Work.Start).Should().BeLessThan(10, "keyframes every 4 s");
        Ticks(engine, 5, step: 0.5);
        high.Cancelled.Should().BeFalse("a start that writes its first segment within moments is no reason to drop a lead");
        engine.GetMetrics().Counters.LeadGraceYielded.Should().Be(0);
        await start.WriteAsync(300);
        (await theirs).Dispose();

        var far = engine.Open(EngineTestSupport.RungRequest(OneKeyframe(), start: 1200, owner: "ps_yield_far", fileId: 3));
        var farStart = await NextForAsync(fake, far.Video[0].Key);
        farStart.Work.Sequential.Should().BeTrue();
        engine.Tick();
        await EngineTestSupport.WaitUntilAsync(() => high.Cancelled, "a start that decodes a long lead itself: the left lead yields");
        engine.GetMetrics().Counters.LeadGraceYielded.Should().Be(1);
        engine.GetMetrics().Counters.Preempted.Should().Be(0, "a slot was free: the left lead yielded, nothing was preempted");
        await engine.CloseAsync(far);
        await engine.CloseAsync(other);
        await engine.CloseAsync(set);
    }

    [Fact]
    public async Task A_long_lead_producer_past_its_first_segment_is_no_longer_waited_for()
    {
        // Another viewer's far start (urgent, long lead) has written its first segment and produces on for a waiting request: it is past its
        // lead. A quality left during its lead after that is kept for its grace.
        var fake = new FakeChunkExecutor();
        await using var engine = ClockedEngine(fake, "yield-first");
        var other = engine.Open(EngineTestSupport.RungRequest(OneKeyframe(), start: 1200, owner: "ps_yield_first_viewer", fileId: 2));
        var theirs = await fake.NextAsync();
        theirs.Work.Sequential.Should().BeTrue();
        var first = other.Video[0];
        var made = engine.GetSegmentAsync(other, first, 300, CancellationToken.None);
        await theirs.WriteAsync(300);
        (await made).Dispose();
        Leave(engine.GetSegmentAsync(other, first, 302, CancellationToken.None));    // it produces on for this one

        var (set, high) = await StepDownToCachedAsync(engine, fake, "ps_yield_first");
        Ticks(engine, 5, step: 0.5);
        high.Cancelled.Should().BeFalse("no producer a viewer waits for decodes a lead: the left lead keeps its grace");
        engine.GetMetrics().Counters.LeadGraceYielded.Should().Be(0);
        theirs.Cancelled.Should().BeFalse();
        await engine.CloseAsync(set);
        await engine.CloseAsync(other);
    }

    [Fact]
    public async Task A_request_waiting_on_a_long_lead_producer_that_is_not_urgent_makes_a_left_lead_yield()
    {
        // "Urgent or requested": a far request outside its window (implicit seeks off) is not urgent, but someone waits for its producer.
        var fake = new FakeChunkExecutor();
        // Implicit seeks off; room for the viewer's encode-ahead beside the far request (its in-flight budget, the slots): nothing queues.
        await using var engine = ClockedEngine(fake, "yield-requested", slots: 8, configure: o =>
        {
            o.ImplicitSeekAfterSeconds = 0;
            o.MaxInFlightPerSession = 8;
        });
        var (set, high) = await StepDownToCachedAsync(engine, fake, "ps_yield_requested");
        var other = engine.Open(EngineTestSupport.RungRequest(OneKeyframe(), start: 0, owner: "ps_yield_req_viewer", fileId: 2));
        var opening = await NextForAsync(fake, other.Video[0].Key);
        opening.Work.Start.Should().Be(0, "its first chunk, at its start");
        var first = engine.GetSegmentAsync(other, other.Video[0], 0, CancellationToken.None);   // its first request: its playhead is at 0
        await opening.WriteAsync(0);
        (await first).Dispose();
        Ticks(engine, 2);
        high.Cancelled.Should().BeFalse("a start with no lead is no reason");
        var asked = engine.GetSegmentAsync(other, other.Video[0], 400, CancellationToken.None);   // far outside its window: not urgent
        FakeRun farRun;
        do farRun = await NextForAsync(fake, other.Video[0].Key);
        while (farRun.Work.Start != 400);                         // (its encode-ahead from 2 on starts beside it)
        farRun.Work.Sequential.Should().BeTrue("a 1600 s lead, outside its viewer's window and not after a seek: not urgent");
        engine.Tick();
        await EngineTestSupport.WaitUntilAsync(() => high.Cancelled, "a request waits on a long-lead producer: the left lead yields");
        engine.GetMetrics().Counters.LeadGraceYielded.Should().Be(1);
        Leave(asked);
        await engine.CloseAsync(other);
        await engine.CloseAsync(set);
    }

    /******************************************************************
     *  A rendition its client polls is never left
     ******************************************************************/

    [Fact]
    public async Task A_client_polling_two_rungs_during_their_leads_keeps_both_leads_and_gets_both_segments()
    {
        // Each rung has no waiter between its answer and its retry, and only the rung asked last is the set's active one: were that all,
        // each would yield to the other's run in turn — nothing delivered in 360 s, 37 lead runs (live). Both are polled: neither is left.
        var fake = new FakeChunkExecutor();
        await using var engine = ClockedEngine(fake, "poll-two");
        var set = engine.Open(TwoRungs(OneKeyframe(), 1600, "ps_poll_two"));
        var high = set.Video[0];
        var low = set.Video[1];
        var answers = await Task.WhenAll(engine.GetSegmentAsync(set, high, 400, CancellationToken.None), engine.GetSegmentAsync(set, low, 400, CancellationToken.None));
        foreach (var answer in answers) using (answer) answer.Reason.Should().Be(CapacityReasons.Preparing);
        var highRun = Live(fake, high.Key)!;
        var lowRun = Live(fake, low.Key)!;
        for (var cycle = 0; cycle < 3; cycle++)
        {
            Ticks(engine, 4, step: 0.4);                          // 1.6 s: within the answers' windows (Retry-After 1 s + a tick + 1 s)
            highRun.Cancelled.Should().BeFalse($"the 720 rung is polled (cycle {cycle})");
            lowRun.Cancelled.Should().BeFalse($"the 360 rung is polled (cycle {cycle})");
            answers = await Task.WhenAll(engine.GetSegmentAsync(set, high, 400, CancellationToken.None), engine.GetSegmentAsync(set, low, 400, CancellationToken.None));
            foreach (var answer in answers) using (answer) answer.Reason.Should().Be(CapacityReasons.Preparing);
        }
        var counters = engine.GetMetrics().Counters;
        counters.LeadGraceYielded.Should().Be(0);
        counters.LeadGraceKept.Should().Be(0, "a polled rung is demanded, never kept only by the grace");
        fake.Runs.Count(r => r.Work.Primary.Key == high.Key || r.Work.Primary.Key == low.Key).Should().Be(2, "no lead was decoded twice");
        Leave(highRun.WriteAsync(400));
        Leave(lowRun.WriteAsync(400));
        foreach (var answer in await Task.WhenAll(engine.GetSegmentAsync(set, high, 400, CancellationToken.None), engine.GetSegmentAsync(set, low, 400, CancellationToken.None)))
            using (answer) answer.Outcome.Should().Be(SegmentWaitOutcome.Ready);
        await engine.CloseAsync(set);
    }

    [Fact]
    public async Task A_client_polling_the_init_and_segment_of_three_rungs_keeps_every_lead()
    {
        // Three rungs: init + first fragment of every rung asked together, each retried after its Retry-After.
        var fake = new FakeChunkExecutor();
        await using var engine = ClockedEngine(fake, "poll-three");
        var set = engine.Open(ThreeRungs(OneKeyframe(), 1600, "ps_poll_three"));
        Task<PlaybackFileResult[]> AskAll() => Task.WhenAll(set.Video.SelectMany(v => new[]
        {
            engine.GetInitAsync(set, v, CancellationToken.None), engine.GetSegmentAsync(set, v, 400, CancellationToken.None),
        }));
        foreach (var answer in await AskAll()) using (answer) answer.Reason.Should().Be(CapacityReasons.Preparing);
        var runs = set.Video.Select(v => Live(fake, v.Key)!).ToList();
        runs.Should().OnlyContain(r => r != null);
        for (var cycle = 0; cycle < 2; cycle++)
        {
            Ticks(engine, 5, step: 0.3);                          // 1.5 s: within the answers' windows (Retry-After 1 s + a tick + 1 s)
            runs.Should().OnlyContain(r => !r.Cancelled, $"every rung is polled (cycle {cycle})");
            foreach (var answer in await AskAll()) using (answer) answer.Reason.Should().Be(CapacityReasons.Preparing);
        }
        engine.GetMetrics().Counters.LeadGraceYielded.Should().Be(0);
        fake.Runs.Count.Should().Be(3, "one lead per rung");
        await engine.CloseAsync(set);
    }

    [Fact]
    public async Task A_rung_is_polled_until_its_answers_retry_after_plus_the_slack_and_left_once_that_passes()
    {
        // Both rungs answered (Retry-After 1 s: no estimate yet); only 360 is asked again (within its own window). 720 is still expected
        // back until 1 s + a tick + 1 s after its answer — not yielded then — and yields once that has passed.
        var fake = new FakeChunkExecutor();
        await using var engine = ClockedEngine(fake, "poll-window");
        var set = engine.Open(TwoRungs(OneKeyframe(), 1600, "ps_poll_window"));
        var high = set.Video[0];
        var low = set.Video[1];
        foreach (var answer in await Task.WhenAll(engine.GetSegmentAsync(set, high, 400, CancellationToken.None), engine.GetSegmentAsync(set, low, 400, CancellationToken.None)))
            using (answer) answer.RetryAfter.Should().Be(TimeSpan.FromSeconds(1));
        var highRun = Live(fake, high.Key)!;
        var slack = TimeSpan.FromMilliseconds(40).TotalSeconds + 1.0;          // the tests' tick + PollLatencySeconds
        Advance(0.5);
        Leave(engine.GetSegmentAsync(set, low, 400, CancellationToken.None));   // 360's retry: its waiter now
        Advance(0.5 + slack - 0.15);                                            // 1 s + slack − 0.15 s after 720's answer
        Ticks(engine, 3);
        highRun.Cancelled.Should().BeFalse("720 is still within its answer's Retry-After plus the slack");
        Advance(0.3);                                                           // past it
        engine.Tick();
        await EngineTestSupport.WaitUntilAsync(() => highRun.Cancelled, "720 was not asked again: it is left, and yields to the lead 360's request waits for");
        engine.GetMetrics().Counters.LeadGraceYielded.Should().Be(1);
        await engine.CloseAsync(set);
    }

    [Fact]
    public async Task A_fresh_request_for_another_rung_is_a_switch_the_rung_left_yields_at_once()
    {
        // The shipped player steps down after a 503: it asks the lower quality at once and never retries the one it left. That one is left
        // at once (the yield: the left 4K lead stops decoding beside the waited one within a tick).
        var fake = new FakeChunkExecutor();
        await using var engine = ClockedEngine(fake, "poll-switch");
        var set = engine.Open(TwoRungs(OneKeyframe(), 1600, "ps_poll_switch"));
        using (var answer = await engine.GetSegmentAsync(set, set.Video[0], 400, CancellationToken.None)) answer.Reason.Should().Be(CapacityReasons.Preparing);
        var highRun = Live(fake, set.Video[0].Key)!;
        Ticks(engine, 3);
        highRun.Cancelled.Should().BeFalse("polled: it is expected back");
        Leave(engine.GetSegmentAsync(set, set.Video[1], 400, CancellationToken.None));
        await NextForAsync(fake, set.Video[1].Key);
        engine.Tick();
        await EngineTestSupport.WaitUntilAsync(() => highRun.Cancelled, "a fresh request for the lower quality: the one left yields at once");
        engine.GetMetrics().Counters.LeadGraceYielded.Should().Be(1);
        await engine.CloseAsync(set);
    }

    [Fact]
    public async Task A_client_alternating_two_rungs_one_at_a_time_converges_its_retries_are_not_switches()
    {
        // One request at a time: 720 (answered), then 360 at once — indistinguishable from a step-down, 720 yields. 720's request again
        // within its window is a retry, not a switch: 360 stays expected. From then on both leads run and both segments come.
        var fake = new FakeChunkExecutor();
        await using var engine = ClockedEngine(fake, "poll-alternate");
        var set = engine.Open(TwoRungs(OneKeyframe(), 1600, "ps_poll_alternate"));
        var high = set.Video[0];
        var low = set.Video[1];
        (await engine.GetSegmentAsync(set, high, 400, CancellationToken.None)).Dispose();
        var firstHigh = Live(fake, high.Key)!;
        (await engine.GetSegmentAsync(set, low, 400, CancellationToken.None)).Dispose();
        await EngineTestSupport.WaitUntilAsync(() => firstHigh.Cancelled, "720 was left (a fresh request for 360)");
        var lowRun = Live(fake, low.Key)!;
        // Each request comes 0.9 s after the other rung's and 1.8 s after its own last answer: within its window (Retry-After 1 s with no
        // estimate, + a tick + 1 s = 2.04 s).
        for (var cycle = 0; cycle < 4; cycle++)
        {
            Advance(0.6);
            (await engine.GetSegmentAsync(set, high, 400, CancellationToken.None)).Dispose();   // within 720's window: a retry
            Ticks(engine, 2, step: 0.15);
            lowRun.Cancelled.Should().BeFalse($"360 is still expected back: 720's request was a retry (cycle {cycle})");
            Advance(0.6);
            (await engine.GetSegmentAsync(set, low, 400, CancellationToken.None)).Dispose();    // within 360's window: a retry
            Ticks(engine, 2, step: 0.15);
        }
        var highRun = Live(fake, high.Key)!;
        highRun.Cancelled.Should().BeFalse();
        lowRun.Cancelled.Should().BeFalse();
        fake.Runs.Count(r => r.Work.Primary.Key == high.Key).Should().Be(2, "720's lead was decoded once more after the first switch, then kept");
        engine.GetMetrics().Counters.LeadGraceYielded.Should().Be(1, "only the first switch");
        Leave(highRun.WriteAsync(400));
        Leave(lowRun.WriteAsync(400));
        foreach (var answer in await Task.WhenAll(engine.GetSegmentAsync(set, high, 400, CancellationToken.None), engine.GetSegmentAsync(set, low, 400, CancellationToken.None)))
            using (answer) answer.Outcome.Should().Be(SegmentWaitOutcome.Ready);
        await engine.CloseAsync(set);
    }

    [Fact]
    public async Task A_rung_asked_for_and_left_before_any_tick_saw_its_new_run_is_still_a_quality_the_player_asked_for()
    {
        // A request's run is made by the tick its request woke, and is marked "asked for" at once: marked only at the next tick's interest
        // check, a client's early answer and step-down to 360 before that tick (a loaded host's starved loop thread) would stop 720's run
        // as nobody's ("unneeded") instead of keeping it by the lead grace, yielding to 360's waited lead. The loop is held here exactly
        // there: one tick at a time.
        var fake = new FakeChunkExecutor();
        var hold = new ManualHoldTime();
        var gate = new SemaphoreSlim(0);
        await using var engine = ClockedEngine(fake, "poll-race", configure: o =>
        {
            o.HoldTime = hold;
            o.TickInterval = TimeSpan.FromHours(1);                 // only the ticks a request wakes
        });
        engine.LoopGate = gate;                                       // before the open: no tick primes 720 before its request
        var set = engine.Open(TwoRungs(OneKeyframe(), 1600, "ps_poll_race"));
        var high = set.Video[0];
        var low = set.Video[1];
        var asked = engine.GetSegmentAsync(set, high, 400, CancellationToken.None);
        gate.Release();                                               // one tick: the one 720's request woke, which makes its run
        var highRun = await NextForAsync(fake, high.Key);
        await hold.SettledAsync(asked);
        await hold.StepAsync(1, asked);                               // past the 200 ms early mark: answered preparing (no tick meanwhile)
        using (var answer = await asked) answer.Reason.Should().Be(CapacityReasons.Preparing);
        Leave(engine.GetSegmentAsync(set, low, 400, CancellationToken.None));   // the player steps down at once: a fresh request, a switch
        gate.Release(10_000);                                         // the ticks run now
        await EngineTestSupport.WaitUntilAsync(() => highRun.Cancelled, "720 was left (a fresh request for 360)");
        engine.GetMetrics().Counters.LeadGraceYielded.Should().Be(1, "the run of a quality the player asked for is kept by the grace and yields to the waited lead — not stopped as nobody's");
        await engine.CloseAsync(set);
    }

    [Fact]
    public async Task A_run_made_for_a_waiting_init_is_a_quality_the_player_asked_for_before_any_tick_saw_it()
    {
        // A far start's first request is often the rung's init. The run
        // that init's tick makes is marked "asked for" at creation too — the step-down to 360 before the next tick keeps it by the lead grace
        // (it yields to 360's waited lead), never stops it as nobody's.
        var fake = new FakeChunkExecutor();
        var hold = new ManualHoldTime();
        var gate = new SemaphoreSlim(0);
        await using var engine = ClockedEngine(fake, "poll-init", configure: o =>
        {
            o.HoldTime = hold;
            o.TickInterval = TimeSpan.FromHours(1);
        });
        engine.LoopGate = gate;
        var set = engine.Open(TwoRungs(OneKeyframe(), 1600, "ps_poll_init_other"));
        var high = set.Video[0];
        var low = set.Video[1];
        var asked = engine.GetInitAsync(set, high, CancellationToken.None);
        gate.Release();                                               // one tick: the one 720's init woke, which makes its run
        var highRun = await NextForAsync(fake, high.Key);
        highRun.Work.Sequential.Should().BeTrue("a far start of a one-keyframe film: a sequential run");
        await hold.SettledAsync(asked);
        for (var i = 0; i < 10 && !asked.IsCompleted; i++) await hold.StepAsync(1, asked);   // its early mark (no tick meanwhile)
        using (var answer = await asked) answer.Reason.Should().Be(CapacityReasons.Preparing);
        Leave(engine.GetSegmentAsync(set, low, 400, CancellationToken.None));
        gate.Release(10_000);
        await EngineTestSupport.WaitUntilAsync(() => highRun.Cancelled, "720 was left (a fresh request for 360)");
        engine.GetMetrics().Counters.LeadGraceYielded.Should().Be(1, "the init's run is a quality the player asked for: kept by the grace, yielding to the waited lead");
        await engine.CloseAsync(set);
    }

    [Fact]
    public async Task A_seek_ends_every_poll_and_a_request_after_the_window_is_a_switch()
    {
        var fake = new FakeChunkExecutor();
        await using var engine = ClockedEngine(fake, "poll-seek");
        var set = engine.Open(TwoRungs(OneKeyframe(), 1600, "ps_poll_seek"));
        var high = set.Video[0];
        var low = set.Video[1];
        foreach (var answer in await Task.WhenAll(engine.GetSegmentAsync(set, high, 400, CancellationToken.None), engine.GetSegmentAsync(set, low, 400, CancellationToken.None)))
            answer.Dispose();
        var highRun = Live(fake, high.Key)!;
        var lowRun = Live(fake, low.Key)!;

        // 360's retry comes after its window: a fresh request — of another rung than 720, a switch: 720 is no longer expected.
        Advance(1 + 1.04 + 0.5);                                 // Retry-After 1 s (no estimate) + the slack + 0.5 s
        Leave(engine.GetSegmentAsync(set, low, 400, CancellationToken.None));
        engine.Tick();
        await EngineTestSupport.WaitUntilAsync(() => highRun.Cancelled, "720's window had passed and 360 was asked afresh");
        lowRun.Cancelled.Should().BeFalse("its request waits on it");
        await engine.CloseAsync(set);

        // A seek: nothing the client was answered before is expected back.
        var fake2 = new FakeChunkExecutor();
        await using var engine2 = ClockedEngine(fake2, "poll-seek2");
        var set2 = engine2.Open(TwoRungs(OneKeyframe(), 1600, "ps_poll_seek2"));
        foreach (var answer in await Task.WhenAll(engine2.GetSegmentAsync(set2, set2.Video[0], 400, CancellationToken.None),
                                                  engine2.GetSegmentAsync(set2, set2.Video[1], 400, CancellationToken.None)))
            answer.Dispose();
        var high2 = Live(fake2, set2.Video[0].Key)!;
        var low2 = Live(fake2, set2.Video[1].Key)!;
        Ticks(engine2, 2);
        high2.Cancelled.Should().BeFalse();
        engine2.Seek(set2, 1610);                                // within both runs' grace range: only the polls end
        // 360's retry of the same segment, within its window: a retry, not a switch — only the seek can have ended 720's poll.
        Leave(engine2.GetSegmentAsync(set2, set2.Video[1], 400, CancellationToken.None));
        engine2.Tick();
        await EngineTestSupport.WaitUntilAsync(() => high2.Cancelled, "after the seek 720 is not polled: it is left, and yields");
        low2.Cancelled.Should().BeFalse();
        await engine2.CloseAsync(set2);
    }

    [Fact]
    public async Task A_rung_whose_init_alone_is_polled_is_not_left()
    {
        // The client retries 720's init (answered "preparing") while it waits for 360's segment: 720's lead is not yielded to 360's.
        var fake = new FakeChunkExecutor();
        await using var engine = ClockedEngine(fake, "poll-init");
        var set = engine.Open(TwoRungs(OneKeyframe(), 1600, "ps_poll_init"));
        var high = set.Video[0];
        var low = set.Video[1];
        foreach (var answer in await Task.WhenAll(engine.GetInitAsync(set, high, CancellationToken.None), engine.GetSegmentAsync(set, low, 400, CancellationToken.None)))
            using (answer) answer.Reason.Should().Be(CapacityReasons.Preparing);
        var highRun = Live(fake, high.Key)!;
        for (var cycle = 0; cycle < 2; cycle++)
        {
            Advance(0.8);                                         // within 360's window (Retry-After 1 s + a tick + 1 s)
            // 360's retry (its lead goes on: a waited producer), answered before the next one is made, as a client does.
            using (var retry = await engine.GetSegmentAsync(set, low, 400, CancellationToken.None)) retry.Reason.Should().Be(CapacityReasons.Preparing);
            Ticks(engine, 3, step: 0.3);
            highRun.Cancelled.Should().BeFalse($"720's init is polled (cycle {cycle})");
            using (var init = await engine.GetInitAsync(set, high, CancellationToken.None)) init.Reason.Should().Be(CapacityReasons.Preparing);
        }
        engine.GetMetrics().Counters.LeadGraceYielded.Should().Be(0);
        await engine.CloseAsync(set);
    }

    [Fact]
    public async Task A_poll_keeps_only_the_producer_of_the_segment_polled()
    {
        // Keyframes at 0 and 2400 s. The viewer polls 400 (a run from 400 to 600), then seeks to 3000 s on the same quality (750: a run from
        // 2400) and polls that. The seek (inferred from the far request) ends 400's poll at once; 750's poll keeps its own
        // producer only — the run from 400 is nobody's, and far from the viewer.
        var fake = new FakeChunkExecutor();
        await using var engine = ClockedEngine(fake, "poll-index");
        var set = engine.Open(EngineTestSupport.RungRequest(Plan(0, 2400), start: 1600, owner: "ps_poll_index"));
        var video = set.Video[0];
        using (var answer = await engine.GetSegmentAsync(set, video, 400, CancellationToken.None)) answer.Reason.Should().Be(CapacityReasons.Preparing);
        var near = Live(fake, video.Key)!;
        near.Work.End.Should().Be(600, "the run ends after the next keyframe");
        Ticks(engine, 2);
        near.Cancelled.Should().BeFalse("400 is polled");
        Advance(2);
        using (var answer = await engine.GetSegmentAsync(set, video, 750, CancellationToken.None)) answer.Reason.Should().Be(CapacityReasons.Preparing);
        var far = Live(fake, video.Key)!;
        far.Work.Start.Should().Be(750);
        Ticks(engine, 2);
        await EngineTestSupport.WaitUntilAsync(() => near.Cancelled, "only 750 is polled now: the run from 400 is left (and far from the viewer)");
        far.Cancelled.Should().BeFalse("750's poll keeps its own producer");
        await engine.CloseAsync(set);
    }

    [Fact]
    public async Task A_poll_window_that_runs_out_alone_frees_the_run_it_kept()
    {
        // A seek ends poll windows, so the tests above do not show the window's own expiry freeing a run. Here nothing ends it but time:
        // no implicit seek (off), the viewer's playhead at 3000 s (its first request, 750, set it: a run
        // from the 2400 s keyframe), and a far request for 400 (an ordinary chunk from the 1600 s keyframe) answered preparing — that chunk is
        // kept only by 400's window, until it runs out (Retry-After + the slack).
        var fake = new FakeChunkExecutor();
        await using var engine = ClockedEngine(fake, "poll-expiry", configure: o => o.ImplicitSeekAfterSeconds = 0);
        var set = engine.Open(EngineTestSupport.RungRequest(Plan(0, 1600, 2400), start: 3000, owner: "ps_poll_expiry"));
        var video = set.Video[0];
        using (var answer = await engine.GetSegmentAsync(set, video, 750, CancellationToken.None)) answer.Reason.Should().Be(CapacityReasons.Preparing);
        var viewers = Live(fake, video.Key)!;
        viewers.Work.Start.Should().Be(750);
        await viewers.WriteAsync(750);                            // past its lead: no lead holds back other work
        TimeSpan retryAfter;
        using (var answer = await engine.GetSegmentAsync(set, video, 400, CancellationToken.None))
        {
            answer.Reason.Should().Be(CapacityReasons.Preparing, "its chunk runs");
            retryAfter = answer.RetryAfter;
        }
        var polled = fake.Runs.Last(r => r.Work.Primary.Key == video.Key && r.Work.Start == 400);
        engine.GetMetrics().Counters.ImplicitSeeks.Should().Be(0, "no seek ended the window");
        var slack = TimeSpan.FromMilliseconds(40).TotalSeconds + PlaybackScheduler.PollLatencySeconds;
        Ticks(engine, 2);
        polled.Cancelled.Should().BeFalse("400 is polled: its client is expected back within Retry-After + the slack");
        Advance(retryAfter.TotalSeconds + slack - 0.2);
        Ticks(engine, 2);
        polled.Cancelled.Should().BeFalse("still within its window");
        Advance(0.4);
        Ticks(engine, 2);
        await EngineTestSupport.WaitUntilAsync(() => polled.Cancelled, "the window ran out: the chunk from 400 is nobody's (far from the viewer)");
        viewers.Cancelled.Should().BeFalse("the viewer's own run stays");
        await engine.CloseAsync(set);
    }

    [Fact]
    public async Task A_paced_run_produces_on_to_a_segment_its_client_polls_between_the_retries()
    {
        // Past its lead a run waits paced at its viewers' window end; a request beyond it (within its range) makes it produce — and it is
        // not paused again in every gap between the client's retries.
        var fake = new FakeChunkExecutor();
        await using var engine = ClockedEngine(fake, "poll-paced", configure: o =>
        {
            o.WindowAheadSeconds = 8;
            o.ChunkAheadSlackSeconds = 0;
            o.ImplicitSeekAfterSeconds = 0;                       // the far request does not move the window: only its poll moves the run
        });
        var set = engine.Open(EngineTestSupport.RungRequest(OneKeyframe(), start: 1600, owner: "ps_poll_paced"));
        var video = set.Video[0];
        var first = engine.GetSegmentAsync(set, video, 400, CancellationToken.None);
        var run = await fake.NextAsync();
        run.Primary.DecodeProgress(100);
        Advance(1);
        run.Primary.DecodeProgress(130);                         // 30×: a chunk started further on would decode its own lead again
        await run.WriteAsync(400);
        (await first).Dispose();
        await run.WriteAsync(401);
        var paced = run.WriteAsync(402);                         // next 1612 s: past the 8 s window — it waits paced
        await EngineTestSupport.WaitUntilAsync(() => engine.GetMetrics().Jobs.Any(j => j.Id == run.Work.Id && j.Paced), "the run waits paced");
        Ticks(engine, 3);
        run.Cancelled.Should().BeFalse("the quality its viewer plays from");
        using (var answer = await engine.GetSegmentAsync(set, video, 409, CancellationToken.None))
        {
            answer.Reason.Should().Be(CapacityReasons.Preparing, "a sequential run on its way to it");
            answer.ReadyInSeconds.Should().BeApproximately((1640 - 1612) / 2.0, 0.1, "the encode from where it is (402 written: next 403)");
        }
        await paced.WaitAsync(TimeSpan.FromSeconds(3));
        var gap = run.WriteAsync(403);
        (await Task.WhenAny(gap, Task.Delay(1500))).Should().BeSameAs(gap, "between the answer and the retry the polled segment keeps the run producing");
        run.Cancelled.Should().BeFalse("it produced on — it was not stopped");
        var next = run.WriteAsync(404);
        (await Task.WhenAny(next, Task.Delay(1500))).Should().BeSameAs(next, "and on");
        engine.GetMetrics().Jobs.Single(j => j.Id == run.Work.Id).Written.Should().Be(5, "400–404 written");
        run.Cancelled.Should().BeFalse();
        await engine.CloseAsync(set);
    }

    /******************************************************************
     *  The grace range from where the viewer is
     ******************************************************************/

    [Fact]
    public async Task The_playing_rungs_run_is_kept_through_a_climb_attempt_and_a_climbs_own_lead_is_not_kept_when_the_player_steps_back()
    {
        // The playing quality's run produces up to its viewer's window end — far more than WindowBehind ahead of the playhead. A grace range
        // measured from where the run stands would make the run it played "unneeded" the moment the player tried a higher quality, and
        // stepping back would decode its 4K lead again (315–351 CPU-s per attempt, live).
        var fake = new FakeChunkExecutor();
        await using var engine = ClockedEngine(fake, "grace-climb");
        var set = engine.Open(TwoRungs(OneKeyframe(), 1600, "ps_grace_climb"));
        var high = set.Video[0];
        var low = set.Video[1];
        var primed = Live(fake, high.Key);
        var first = engine.GetSegmentAsync(set, low, 400, CancellationToken.None);
        var lowRun = await NextForAsync(fake, low.Key);
        for (var n = 400; n <= 420; n++) await lowRun.WriteAsync(n);   // 84 s ahead of the playhead (1600 s) — the window wants more
        (await first).Dispose();
        lowRun.Cancelled.Should().BeFalse();
        if (primed != null) await EngineTestSupport.WaitUntilAsync(() => primed.Cancelled, "the primed quality it never fetched is gone");

        // The climb: 720 at the buffer's end (1660 s), its lead decode starts and is answered "preparing".
        using (var climb = await engine.GetSegmentAsync(set, high, 415, CancellationToken.None)) climb.Reason.Should().Be(CapacityReasons.Preparing);
        var climbRun = Live(fake, high.Key)!;
        climbRun.Work.Start.Should().Be(415);
        Ticks(engine, 4, step: 0.5);
        lowRun.Cancelled.Should().BeFalse("the playing quality's run is where its viewer is: kept through the climb attempt");

        // The player steps back (a fresh request of 360: a switch). The climb's lead started a buffer (60 s) ahead of the playhead: not kept
        // — it would decode on for a climb the player has given up.
        using (var back = await engine.GetSegmentAsync(set, low, 416, CancellationToken.None)) back.Outcome.Should().Be(SegmentWaitOutcome.Ready, "made before the climb");
        Ticks(engine, 2, step: 0.5);
        await EngineTestSupport.WaitUntilAsync(() => climbRun.Cancelled, "a lead that started a buffer ahead of its viewer is not kept once left");
        lowRun.Cancelled.Should().BeFalse();
        fake.Runs.Count(r => r.Work.Primary.Key == low.Key).Should().Be(1, "the played quality's lead was decoded once");
        engine.GetMetrics().Counters.LeadGraceYielded.Should().Be(0, "nothing anyone waits for decodes a lead");
        await engine.CloseAsync(set);
    }

    [Fact]
    public async Task A_quality_played_from_ready_segments_long_after_its_run_started_is_kept_through_a_climb_attempt()
    {
        // The played quality's run was made by encode-ahead (no request ever waited on it: every segment was ready when asked for), and the
        // viewer has played 200 s past where it started. Neither makes it "unneeded" at a climb attempt.
        var fake = new FakeChunkExecutor();
        await using var engine = ClockedEngine(fake, "grace-ready");
        var plan = OneKeyframe();
        var earlier = engine.Open(EngineTestSupport.RungRequest(plan, start: 1600, owner: "ps_grace_ready_earlier"));
        var made = engine.GetSegmentAsync(earlier, earlier.Video[0], 400, CancellationToken.None);
        var prefetch = await fake.NextAsync();
        await prefetch.WriteAsync(400);
        (await made).Dispose();
        await engine.CloseAsync(earlier);
        await EngineTestSupport.WaitUntilAsync(() => engine.GetMetrics().Jobs.Count == 0, "the earlier viewer's run is gone");

        var set = engine.Open(TwoRungs(plan, 1600, "ps_grace_ready"));
        var high = set.Video[0];
        var low = set.Video[1];
        using (var cached = await engine.GetSegmentAsync(set, low, 400, CancellationToken.None)) cached.Outcome.Should().Be(SegmentWaitOutcome.Ready, "in the cache");
        var lowRun = await NextForAsync(fake, low.Key);
        lowRun.Work.Start.Should().Be(401, "encode-ahead after the cached segment");
        for (var n = 401; n <= 470; n++)
        {
            await lowRun.WriteAsync(n);                          // ahead of every request: none waits on it
            if (n <= 465) (await engine.GetSegmentAsync(set, low, n, CancellationToken.None)).Dispose();
            if (n % 2 == 0) engine.ReportProgress(set, Math.Max(1600, 4.0 * n - 80), PlaybackClientState.Playing);   // playing, 8 s per report
        }
        // The playhead at 1800 s (200 s past where the run started), the run at 1884 s.
        Ticks(engine, 2);
        lowRun.Cancelled.Should().BeFalse();

        using (var climb = await engine.GetSegmentAsync(set, high, 465, CancellationToken.None)) climb.Reason.Should().Be(CapacityReasons.Preparing);
        Ticks(engine, 4, step: 0.5);
        lowRun.Cancelled.Should().BeFalse("its viewer plays it: kept through the climb attempt, however long ago the run started");
        using (var back = await engine.GetSegmentAsync(set, low, 466, CancellationToken.None)) back.Outcome.Should().Be(SegmentWaitOutcome.Ready);
        fake.Runs.Count(r => r.Work.Primary.Key == low.Key).Should().Be(2, "the earlier viewer's run and this one: nothing decoded again");
        await engine.CloseAsync(set);
    }

    [Fact]
    public async Task A_seek_away_from_a_kept_run_still_stops_it_forward_or_back()
    {
        // A second keyframe at 2400 s ends both runs there (segment 600): a window elsewhere covers none of their segments.
        foreach (var (label, target) in new[] { ("forward", 3000.0), ("back", 1000.0) })
        {
            var fake = new FakeChunkExecutor();
            await using var engine = ClockedEngine(fake, "grace-seek-" + label);
            var set = engine.Open(TwoRungs(Plan(0, 2400), 1600, "ps_grace_seek_" + label));
            var high = set.Video[0];
            var low = set.Video[1];
            var first = engine.GetSegmentAsync(set, low, 400, CancellationToken.None);
            var lowRun = await NextForAsync(fake, low.Key);
            for (var n = 400; n <= 420; n++) await lowRun.WriteAsync(n);
            (await first).Dispose();
            (await engine.GetSegmentAsync(set, high, 415, CancellationToken.None)).Dispose();
            (await engine.GetSegmentAsync(set, low, 416, CancellationToken.None)).Dispose();
            Ticks(engine, 2, step: 0.5);
            lowRun.Cancelled.Should().BeFalse("kept through the climb attempt");

            engine.Seek(set, target);
            Leave(engine.GetSegmentAsync(set, low, (int)(target / 4), CancellationToken.None));
            Ticks(engine, 3, step: 0.5);
            await EngineTestSupport.WaitUntilAsync(() => lowRun.Cancelled, $"a seek {label} to {target} s stops the kept run");
            await engine.CloseAsync(set);
        }
    }

    /******************************************************************
     *  Estimates
     ******************************************************************/

    [Fact]
    public async Task When_another_lead_on_the_host_ends_or_starts_an_estimate_follows_its_new_speed_at_once()
    {
        // Two leads of one source share the CPU; one ends. A plain 10 s speed window lags the other's speed-up: its estimate ran 8.6 s
        // long (live). A lead's start or end restarts the others' windows.
        var fake = new FakeChunkExecutor();
        await using var engine = ClockedEngine(fake, "estimate-two");
        var a = engine.Open(EngineTestSupport.RungRequest(OneKeyframe(), start: 1600, owner: "ps_estimate_a"));
        Leave(engine.GetSegmentAsync(a, a.Video[0], 400, CancellationToken.None));
        var runA = await fake.NextAsync();
        var b = engine.Open(EngineTestSupport.RungRequest(OneKeyframe(), start: 600, owner: "ps_estimate_b", fileId: 2));
        var bFirst = engine.GetSegmentAsync(b, b.Video[0], 150, CancellationToken.None);
        var runB = await NextForAsync(fake, b.Video[0].Key);
        double atA = 0, atB = 0;
        runA.Primary.DecodeProgress(atA);
        runB.Primary.DecodeProgress(atB);
        for (var i = 0; i < 40; i++)                            // 10 s together, each at 20×
        {
            Advance(0.25);
            runA.Primary.DecodeProgress(atA += 5);
            runB.Primary.DecodeProgress(atB += 5);
        }
        await runB.WriteAsync(150);                              // B's lead is over
        (await bFirst).Dispose();
        for (var i = 0; i < 3; i++) { Advance(0.25); runA.Primary.DecodeProgress(atA += 10); }   // 0.75 s alone at 40×
        using (var answer = await engine.GetSegmentAsync(a, a.Video[0], 400, CancellationToken.None))
            answer.ReadyInSeconds.Should().BeApproximately((1600 - atA) / 40.0 + 4 / 2.0, 0.5, "its speed since the other lead ended (the window's mean says ≈ 28×)");

        // A new lead starts beside it: A drops to 20× again — at once in its estimate.
        var c = engine.Open(EngineTestSupport.RungRequest(OneKeyframe(), start: 900, owner: "ps_estimate_c", fileId: 3));
        Leave(engine.GetSegmentAsync(c, c.Video[0], 225, CancellationToken.None));
        await NextForAsync(fake, c.Video[0].Key);
        for (var i = 0; i < 3; i++) { Advance(0.25); runA.Primary.DecodeProgress(atA += 5); }
        using (var answer = await engine.GetSegmentAsync(a, a.Video[0], 400, CancellationToken.None))
            answer.ReadyInSeconds.Should().BeApproximately((1600 - atA) / 20.0 + 4 / 2.0, 0.6, "its speed since the other lead started");
        await engine.CloseAsync(c);
        await engine.CloseAsync(b);
        await engine.CloseAsync(a);
    }

    [Fact]
    public async Task A_restarted_speed_window_gives_no_estimate_until_it_spans_half_a_second()
    {
        // 30 s at 10×, then 12 s at 100×; another lead starts and restarts the window. The restarted window is measured before it is
        // used — one report a quarter of a second later is too short a window, so the answer has no estimate ("preparing" without a
        // number), not the old share's speed (live: +12 s right after the other lead ended). Never the whole lead's average (≈ 36×).
        var fake = new FakeChunkExecutor();
        await using var engine = ClockedEngine(fake, "estimate-restart");
        var a = engine.Open(EngineTestSupport.RungRequest(OneKeyframe(), start: 1600, owner: "ps_estimate_retry_a"));
        Leave(engine.GetSegmentAsync(a, a.Video[0], 400, CancellationToken.None));
        var run = await fake.NextAsync();
        var at = 0.0;
        run.Primary.DecodeProgress(at);
        for (var t = 0; t < 30; t++) { Advance(1); run.Primary.DecodeProgress(at += 10); }
        for (var t = 0; t < 48; t++) { Advance(0.25); run.Primary.DecodeProgress(at += 25); }
        at.Should().Be(1500);
        using (var answer = await engine.GetSegmentAsync(a, a.Video[0], 400, CancellationToken.None))
            answer.ReadyInSeconds.Should().BeApproximately((1600 - at) / 100.0 + 4 / 2.0, 0.2, "before the restart: the window's speed (100×)");
        var b = engine.Open(EngineTestSupport.RungRequest(OneKeyframe(), start: 900, owner: "ps_estimate_retry_b", fileId: 2));
        Leave(engine.GetSegmentAsync(b, b.Video[0], 225, CancellationToken.None));
        await NextForAsync(fake, b.Video[0].Key);                 // a lead starts beside it: A's window restarts
        Advance(0.25);
        run.Primary.DecodeProgress(at += 12.5);
        using (var answer = await engine.GetSegmentAsync(a, a.Video[0], 400, CancellationToken.None))
        {
            answer.Reason.Should().Be(CapacityReasons.Preparing);
            answer.ReadyInSeconds.Should().BeNull("the restarted window has not measured yet: no estimate from the old share (nor the whole lead's ≈ 36×)");
        }
        for (var i = 0; i < 3; i++) { Advance(0.25); run.Primary.DecodeProgress(at += 12.5); }
        using (var answer = await engine.GetSegmentAsync(a, a.Video[0], 400, CancellationToken.None))
            answer.ReadyInSeconds.Should().BeApproximately((1600 - at) / 50.0 + 4 / 2.0, 0.2, "once the restarted window spans half a second: its speed (50×)");
        await engine.CloseAsync(b);
        await engine.CloseAsync(a);
    }

    [Fact]
    public async Task An_estimate_stands_for_three_of_its_report_intervals_then_is_dropped()
    {
        // 5× with the tap's 5 s step: a report every second. The estimate is dropped after three intervals (3 s, more than the 2 s floor).
        var fake = new FakeChunkExecutor();
        await using var engine = ClockedEngine(fake, "estimate-stale");
        var set = engine.Open(EngineTestSupport.RungRequest(OneKeyframe(), start: 1600, owner: "ps_estimate_stale"));
        Leave(engine.GetSegmentAsync(set, set.Video[0], 400, CancellationToken.None));
        var run = await fake.NextAsync();
        var at = 100.0;
        run.Primary.DecodeProgress(at);
        for (var i = 0; i < 4; i++) { Advance(1); run.Primary.DecodeProgress(at += FfmpegPlaybackArgs.DecodeProgressStepSeconds); }
        Advance(2.5);                                             // 2.5 report intervals without one
        using (var answer = await engine.GetSegmentAsync(set, set.Video[0], 400, CancellationToken.None))
            answer.ReadyInSeconds.Should().NotBeNull("within three of its intervals");
        Advance(1);                                               // 3.5
        using (var answer = await engine.GetSegmentAsync(set, set.Video[0], 400, CancellationToken.None))
        {
            answer.Reason.Should().Be(CapacityReasons.Preparing);
            answer.ReadyInSeconds.Should().BeNull("three intervals without an advancing report");
        }
        await engine.CloseAsync(set);
    }

    [FfmpegFact]
    public async Task A_side_file_is_made_only_for_a_sequential_run_whose_keyframe_list_is_too_long_for_the_command_line()
    {
        if (OperatingSystem.IsWindows()) return;                  // a bash stand-in
        if (!await PlaybackBinaries.SupportsOptionFilesAsync(PlaybackBinaries.FfmpegPath)) return;   // FFmpeg < 7: always inline
        var source = Path.Combine(_work, "source.mkv");
        File.WriteAllBytes(source, new byte[4096]);
        var info = new FileInfo(source);
        var input = new PlaybackInput(new SourceVersion(1, info.Length, info.LastWriteTimeUtc.Ticks), source);
        var plan = OneKeyframe();
        foreach (var (label, sequential, segments, file) in new[] { ("long-run", true, 500, true), ("short-run", true, FfmpegPlaybackArgs.MaxInlineForcedKeyframes - 2, false), ("chunk", false, 500, false) })
        {
            var scratch = Directory.CreateDirectory(Path.Combine(_work, "side-file-" + label, TranscodeCache.ScratchFolder)).FullName;
            var ffmpeg = StandInListingScratch(scratch);
            await using var executor = new LocalChunkExecutor(new LocalChunkExecutorOptions { Priority = null }, binaries: new TestPlaybackBinaries { Ffmpeg = ffmpeg });
            var work = new ChunkWork
            {
                Id = ChunkWork.NewId(), Primary = RenditionDescriptor.ForTranscode(input, plan, EngineTestSupport.Rung(), "ffmpeg test"),
                Start = 400, End = 400 + segments, ScratchDirectory = scratch, Sequential = sequential,
            };
            await executor.ExecuteAsync(work, new DirectorySegmentSink(Path.Combine(_work, "side-file-" + label, "out")), null, CancellationToken.None);
            var folder = Path.GetDirectoryName(ffmpeg)!;
            var args = await File.ReadAllLinesAsync(Path.Combine(folder, "argv.txt"));
            var seen = (await File.ReadAllLinesAsync(Path.Combine(folder, "scratch.txt"))).Where(l => l.Length > 0).ToList();
            args.Contains("-/force_key_frames").Should().Be(file, $"{label}: a side file only for a sequential run with more than {FfmpegPlaybackArgs.MaxInlineForcedKeyframes} forced keyframes");
            seen.Count(n => n.EndsWith(TranscodeCache.OptionFileSuffix, StringComparison.Ordinal)).Should().Be(file ? 1 : 0, $"{label}: what was in the scratch folder while ffmpeg ran");
            Directory.EnumerateFiles(scratch).Should().BeEmpty($"{label}: nothing is left after it");
        }
    }
}
