using System.Diagnostics;
using System.Net;
using FluentAssertions;
using Snacks.MediaServer.Playback.Engine;
using Snacks.MediaServer.Playback.Ffmpeg;
using Snacks.MediaServer.Playback.Fmp4;
using Snacks.MediaServer.Playback.Keyframes;
using Snacks.MediaServer.Playback.Planning;
using Snacks.MediaServer.Realtime;
using Snacks.MediaServer.Realtime.Node;
using Snacks.Models;
using Snacks.Services.Slots;
using Snacks.Tests.MediaServer.Playback;
using Xunit;
using static Snacks.Tests.MediaServer.Realtime.PlacementCluster;

namespace Snacks.Tests.MediaServer.Realtime;

/// <summary>
///     The scheduler with chunk placement — a queued chunk holds no slot, every started one books exactly one ledger row and
///     gives it back whatever its outcome; a node that fails costs no segment a failure and its missing segments are produced
///     elsewhere at once (bounded per segment); a node's missed forced IDR downgrades that producer, never the rung; a producer's
///     chunk length is applied when it starts; admission counts the cluster's slots. Fake executor, real placement and ledger;
///     synthetic names only.
/// </summary>
public sealed class PlacedSchedulerTests : IDisposable
{
    private readonly string _work = Directory.CreateTempSubdirectory("snacks-placed-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_work, recursive: true); } catch { /* best effort */ }
    }

    private (PlaybackEngine Engine, FakeChunkExecutor Fake, PlacementCluster Cluster) Engine(string label, Action<PlacementCluster>? setup = null,
                                                                                               ClusterChunkPlacementOptions? options = null, int localSlots = 2,
                                                                                               Action<PlaybackEngineOptions>? configure = null,
                                                                                               Func<string, string, int>? libraryJobs = null,
                                                                                               IStreamPreemption? preemption = null)
    {
        // This host's libx264 encodes the 360p test rung at 20× (its benchmark seed); a node's advertised seed is 3 × its speed.
        var env = NodePlaybackFakes.Software;
        var registry = new Snacks.MediaServer.Playback.Encoders.PlaybackEncoderRegistry(
            new Snacks.MediaServer.Playback.Encoders.PlaybackEncoderOptions { BenchmarkWhenEnabled = false }, () => Path.Combine(_work, label + "-meta"), _ => Task.FromResult(env));
        registry.UseEnvironment(env);
        registry.RecordSpeed(new Snacks.MediaServer.Playback.Encoders.SpeedKey(env.SignatureOf(PlaybackEncoders.Libx264).Id, "synthetic", "480-h264", "plain"), 20);
        var cluster = new PlacementCluster(Path.Combine(_work, label + "-host"), localCap: localSlots, encoders: registry, options: options,
                                           libraryJobs: libraryJobs, preemption: preemption);
        setup?.Invoke(cluster);
        var fake = new FakeChunkExecutor();
        var engine = EngineTestSupport.Engine(fake, Path.Combine(_work, label), transcodeSlots: localSlots, configure: configure);
        engine.PlacementOverride = cluster.Placement;
        return (engine, fake, cluster);
    }

    [Fact]
    public async Task A_lone_viewers_encode_ahead_waits_for_its_own_slot_and_stops_no_library_job()
    {
        var preemption = new FakeStreamPreemption { Progress = { ["job-a"] = 30, ["job-b"] = 10 } };
        var (engine, fake, cluster) = Engine("lone-viewer", c =>
        {
            c.LocalEnabled = false;
            c.AddNode("node-n", [Encoder(PlaybackEncoders.NvencH264, speed: 10)], slots: 3);
            c.Ledger.TryReserve("node-n", "nvidia", "job-a", "a.mkv").Should().BeTrue();
            c.Ledger.TryReserve("node-n", "nvidia", "job-b", "b.mkv").Should().BeTrue();
        }, libraryJobs: (node, device) => device == "nvidia" ? 2 : 0, preemption: preemption);
        await using var _ = engine;
        var set = engine.Open(OpenRequest(EngineTestSupport.CopyPlan()));
        var pending = engine.GetSegmentAsync(set, set.Video[0], 0, CancellationToken.None);
        var first = await fake.NextAsync();
        first.Work.Placement!.NodeId.Should().Be("node-n", "the start takes the GPU's free slot beside two library jobs");
        await first.WriteAsync(0);
        (await pending).Dispose();

        await EngineTestSupport.WaitUntilAsync(() => engine.GetMetrics().QueuedJobs > 0, "encode-ahead waits for the GPU");
        await Task.Delay(300);
        preemption.Stopped.Should().BeEmpty("one stream runs beside two library jobs: its encode-ahead stops nothing");
        cluster.Ledger.Contains("job-a").Should().BeTrue();
        cluster.Ledger.Contains("job-b").Should().BeTrue();
        first.Complete();
        var next = await fake.NextAsync();
        next.Work.Placement!.NodeId.Should().Be("node-n", "the stream's own slot came back");
        preemption.Stopped.Should().BeEmpty();
    }

    private static PlaybackStreamSetRequest OpenRequest(SegmentPlan plan, string owner = "ps_placed", int fileId = 1) => new()
    {
        OwnerId = owner, Input = EngineTestSupport.Input(fileId), Plan = plan, FfmpegSignature = "ffmpeg test",
        Video = [new VideoRenditionRequest("360", Transcode: EngineTestSupport.Rung(), Open: true)],
    };

    private static int Rows(PlacementCluster cluster) => cluster.Ledger.EnumerateAll().Count(r => r.Class == SlotClass.Playback);

    [Fact]
    public async Task A_queued_chunk_holds_no_slot_and_every_started_chunk_gives_its_slot_back_whatever_its_outcome()
    {
        var (engine, fake, cluster) = Engine("slots", c => c.AddNode("node-a", [Encoder(PlaybackEncoders.Libx264, speed: 10)], slots: 1), localSlots: 1);
        await using var _ = engine;
        var set = engine.Open(OpenRequest(EngineTestSupport.CopyPlan()));
        var video = set.Video[0];
        var pending = engine.GetSegmentAsync(set, video, 0, CancellationToken.None);
        var first = await fake.NextAsync();
        first.Work.Placement.Should().NotBeNull();
        first.Work.Placement!.Remote.Should().BeFalse("a first chunk runs here: no node overhead");
        await first.WriteAsync(0);
        (await pending).Dispose();
        first.Complete();

        var runs = new List<FakeRun> { await fake.NextAsync(), await fake.NextAsync() };
        runs.Select(r => r.Work.Placement!.Remote).Should().BeEquivalentTo([false, true], "this host and the node each take one encode-ahead chunk");
        await EngineTestSupport.WaitUntilAsync(() => Rows(cluster) == 2, "two running chunks hold two rows");
        await EngineTestSupport.WaitUntilAsync(() => engine.GetMetrics().QueuedJobs > 0, "more encode-ahead waits");
        Rows(cluster).Should().Be(2, "a queued chunk holds no row");
        cluster.Ledger.EnumerateAll().Where(r => r.Class == SlotClass.Playback).Select(r => r.JobId).Should().BeEquivalentTo(runs.Select(r => r.Work.Id));

        runs[0].Fail("synthetic producer failure");
        runs[1].Finish(ChunkOutcome.Failure("node gone", 1) with { RetryElsewhere = true });
        await EngineTestSupport.WaitUntilAsync(() => fake.Runs.Count >= 5, "the next chunks start on the freed slots");
        await EngineTestSupport.WaitUntilAsync(() => Rows(cluster) == engine.GetMetrics().RunningTranscodeJobs, "rows follow running chunks");
        await engine.CloseAsync(set);
        await EngineTestSupport.WaitUntilAsync(() => Rows(cluster) == 0 && cluster.Placement.LocalRunning == 0, "closing stops every chunk and frees every slot");
    }

    [Fact]
    public async Task A_node_that_fails_costs_no_segment_a_failure_and_its_missing_segments_are_produced_here_at_once()
    {
        var (engine, fake, cluster) = Engine("failover", c =>
        {
            c.LocalEnabled = false;
            c.AddNode("node-a", [Encoder(PlaybackEncoders.Libx264, speed: 10)]);
        });
        await using var _ = engine;
        var set = engine.Open(OpenRequest(EngineTestSupport.CopyPlan()));
        var video = set.Video[0];
        var pending = engine.GetSegmentAsync(set, video, 0, CancellationToken.None);
        var remote = await fake.NextAsync();
        remote.Work.Placement!.NodeId.Should().Be("node-a");

        // The node dies (the remote executor reports it and gives the work back); this host may encode again.
        cluster.Placement.Report(remote.Work.Placement!, RemoteChunkVerdict.NodeFailed);
        cluster.LocalEnabled = true;
        remote.Finish(ChunkOutcome.Failure("the node did not answer", 1) with { RetryElsewhere = true });

        var local = await fake.NextAsync();
        local.Work.Placement!.Remote.Should().BeFalse("the node is cooling down: this host takes the segment at once");
        local.Work.Start.Should().Be(0);
        await local.WriteAsync(0);
        using (var segment = await pending) segment.Outcome.Should().Be(SegmentWaitOutcome.Ready, "the waiting request never saw the failure");
        local.Complete();
        var counters = engine.GetMetrics().Counters;
        counters.ChunksRequeued.Should().Be(1);
        counters.JobsFailed.Should().Be(0, "a node failure is not a segment failure");
        counters.WaitFailures.Should().Be(0);
    }

    [Fact]
    public async Task A_segment_no_node_ever_delivers_falls_back_to_the_ordinary_failure_bookkeeping()
    {
        var (engine, fake, cluster) = Engine("retries", c =>
        {
            c.LocalEnabled = false;
            c.AddNode("node-a", [Encoder(PlaybackEncoders.Libx264, speed: 10)]);
        }, new ClusterChunkPlacementOptions { NodeCooldown = TimeSpan.Zero });
        await using var _ = engine;
        var set = engine.Open(OpenRequest(EngineTestSupport.CopyPlan()));
        var pending = engine.GetSegmentAsync(set, set.Video[0], 0, CancellationToken.None);
        for (var attempt = 1; attempt <= PlaybackSchedulerRetries + 1; attempt++)
        {
            var run = await fake.NextAsync();
            run.Work.Start.Should().Be(0, $"attempt {attempt} produces segment 0 again");
            run.Finish(ChunkOutcome.Failure("the node did not answer", 1) with { RetryElsewhere = true });
        }
        var last = await fake.NextAsync();                         // started only after the fourth one finished
        var counters = engine.GetMetrics().Counters;
        counters.ChunksRequeued.Should().Be(PlaybackSchedulerRetries, "three retries elsewhere per segment …");
        counters.JobsFailed.Should().Be(1, "… then a failure counts, so a request can never wait for ever");
        await last.WriteAsync(0);
        (await pending).Dispose();
        last.Complete();
    }

    /// <summary> The next run that matches (runs of a closed set may still arrive first). </summary>
    private static async Task<FakeRun> NextAsync(FakeChunkExecutor fake, Func<FakeRun, bool> match)
    {
        while (true)
        {
            var run = await fake.NextAsync();
            if (match(run)) return run;
        }
    }

    /// <summary> <c>PlaybackScheduler.RemoteRetriesPerSegment</c>. </summary>
    private const int PlaybackSchedulerRetries = 3;

    [Fact]
    public async Task A_nodes_missed_forced_IDR_downgrades_that_producer_and_never_the_rung()
    {
        var (engine, fake, cluster) = Engine("downgrade", c =>
        {
            c.LocalEnabled = false;
            c.AddNode("node-a", [Encoder(PlaybackEncoders.Libx264, speed: 10)], slots: 1);
        });
        await using var _ = engine;
        var set = engine.Open(OpenRequest(EngineTestSupport.CopyPlan()));
        var pending = engine.GetSegmentAsync(set, set.Video[0], 0, CancellationToken.None);
        var first = await fake.NextAsync();
        await first.WriteAsync(0);
        (await pending).Dispose();
        first.Complete();

        var ahead = await fake.NextAsync();
        (ahead.Work.End - ahead.Work.Start).Should().BeGreaterThan(1, "a reliable producer gets ~30 s chunks");
        ahead.Work.Placement!.Remote.Should().BeTrue();
        ahead.Finish(new ChunkOutcome(ChunkOutcomeKind.Failed, "MissingSyncSample", [new SplitterIssue(SplitterIssueKind.MissingSyncSample, "synthetic", ahead.Work.Start + 1)],
                                      0, "", 1));
        var next = await fake.NextAsync();
        next.Work.Placement!.NodeId.Should().Be("node-a");
        (next.Work.End - next.Work.Start).Should().Be(1, "that (node, signature) gets one-segment chunks on this master");

        cluster.Nodes.Remove("node-a");
        cluster.LocalEnabled = true;
        await engine.CloseAsync(set);
        var again = engine.Open(OpenRequest(EngineTestSupport.CopyPlan(), owner: "ps_again"));
        var later = engine.GetSegmentAsync(again, again.Video[0], 30, CancellationToken.None);
        var urgent = await NextAsync(fake, r => r.Work.Start == 30);
        await urgent.WriteAsync(30);
        (await later).Dispose();
        urgent.Complete();
        var localAhead = await NextAsync(fake, r => r.Work.Start == 31);
        localAhead.Work.Placement!.Remote.Should().BeFalse();
        (localAhead.Work.End - localAhead.Work.Start).Should().BeGreaterThan(1, "the rung itself was not switched to one-segment chunks");
        localAhead.Complete();
    }

    [Fact]
    public async Task An_unreliable_producer_gets_its_chunk_cut_to_one_segment_and_the_rest_is_free_for_others()
    {
        var (engine, fake, cluster) = Engine("trim", c =>
        {
            c.LocalEnabled = false;
            c.AddNode("node-a", [Encoder(PlaybackEncoders.Libx264, reliable: false, speed: 10)], slots: 3);
        });
        await using var _ = engine;
        var set = engine.Open(OpenRequest(EngineTestSupport.CopyPlan()));
        var pending = engine.GetSegmentAsync(set, set.Video[0], 0, CancellationToken.None);
        var first = await fake.NextAsync();
        await first.WriteAsync(0);
        (await pending).Dispose();
        first.Complete();
        // Encode-ahead chunks of ~30 s are cut to one segment each when they start there; the claims past the cut go back, so
        // the next segments are taken by further one-segment chunks (each run here writes its segment and completes).
        var starts = new List<int>();
        for (var i = 0; i < 6; i++)
        {
            var run = await fake.NextAsync();
            (run.Work.End - run.Work.Start).Should().Be(1, "its forced IDRs are unreliable");
            starts.Add(run.Work.Start);
            await run.WriteAsync(run.Work.Start);
            run.Complete();
        }
        starts.Should().OnlyHaveUniqueItems();
        starts.Should().Contain(n => starts.Contains(n + 1), $"consecutive segments came from separate one-segment chunks ({string.Join(",", starts)})");
    }

    /// <summary> A real 64×36 Constrained Baseline libx264 init: not what the 640×360 High test rung declares. </summary>
    internal static readonly byte[] SmallInit = Convert.FromBase64String(
        "AAAAHGZ0eXBpc281AAACAGlzbzVpc282bXA0MQAAAsFtb292AAAAbG12aGQAAAAAAAAAAAAAAAAAAAPoAAAAAAABAAABAAAAAAAAAAAAAAAAAQAAAAAAAAAA" +
        "AAAAAAAAAAEAAAAAAAAAAAAAAAAAAEAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAACAAAB6HRyYWsAAABcdGtoZAAAAAMAAAAAAAAAAAAAAAEAAAAA" +
        "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAQAAAAAAAAAAAAAAAAAAAAEAAAAAAAAAAAAAAAAAAEAAAAAAQAAAACQAAAAAAYRtZGlhAAAAIG1kaGQAAAAAAAAAAAAA" +
        "AAAAADAAAAAAAFXEAAAAAAAtaGRscgAAAAAAAAAAdmlkZQAAAAAAAAAAAAAAAFZpZGVvSGFuZGxlcgAAAAEvbWluZgAAABR2bWhkAAAAAQAAAAAAAAAAAAAA" +
        "JGRpbmYAAAAcZHJlZgAAAAAAAAABAAAADHVybCAAAAABAAAA73N0YmwAAACjc3RzZAAAAAAAAAABAAAAk2F2YzEAAAAAAAAAAQAAAAAAAAAAAAAAAAAAAAAA" +
        "QAAkAEgAAABIAAAAAAAAAAEMTGF2YyBsaWJ4MjY0AAAAAAAAAAAAAAAAAAAAAAAAAAAY//8AAAAtYXZjQwFCwAr/4QAWZ0LACtoR/nwEQAAAAwBAAAAMA8SJ" +
        "qAEABGjOD8gAAAAQcGFzcAAAAAEAAAABAAAAEHN0dHMAAAAAAAAAAAAAABBzdHNjAAAAAAAAAAAAAAAUc3RzegAAAAAAAAAAAAAAAAAAABBzdGNvAAAAAAAA" +
        "AAAAAAAobXZleAAAACB0cmV4AAAAAAAAAAEAAAABAAAAAAAAAAAAAAAAAAAAPXVkdGEAAAA1bWV0YQAAAAAAAAAhaGRscgAAAAAAAAAAbWRpcmFwcGwAAAAA" +
        "AAAAAAAAAAAIaWxzdA==");

    [Fact]
    public async Task A_nodes_init_that_does_not_declare_the_open_rung_is_refused_and_this_hosts_is_not_checked()
    {
        var (engine, fake, cluster) = Engine("guard", c =>
        {
            c.LocalEnabled = false;
            c.AddNode("node-a", [Encoder(PlaybackEncoders.Libx264, speed: 10)]);
        });
        await using var _ = engine;
        var set = engine.Open(OpenRequest(EngineTestSupport.CopyPlan()));
        var pending = engine.GetSegmentAsync(set, set.Video[0], 0, CancellationToken.None);
        var remote = await fake.NextAsync();
        remote.Work.Placement!.Remote.Should().BeTrue();
        var info = Snacks.MediaServer.Playback.Fmp4.Fmp4InitParser.Parse(SmallInit);
        (await remote.Primary.WriteInitAsync(SmallInit, info, CancellationToken.None)).Should().Be(InitWriteOutcome.Incompatible,
            "a 64×36 Baseline init under a 640×360 High rung's key would be served to every session asking for it");
        // The node leaves and this host may encode before the failure is reported: the scheduler places the retry as soon as it
        // hears of it, on the thread pool, so a change made after it could come too late and the retry would go to the node again.
        cluster.Nodes.Remove("node-a");
        cluster.LocalEnabled = true;
        remote.Finish(ChunkOutcome.Failure("init refused", 1) with { RetryElsewhere = true });

        var local = await fake.NextAsync();
        local.Work.Placement!.Remote.Should().BeFalse();
        (await local.Primary.WriteInitAsync(SmallInit, info, CancellationToken.None)).Should().NotBe(InitWriteOutcome.Incompatible,
            "this host's own encoder is what decided the rung: its init is never second-guessed");
        await local.WriteAsync(0);
        (await pending).Dispose();
        local.Complete();
    }

    [Fact]
    public async Task Admission_counts_the_clusters_slots_and_refuses_when_nothing_can_encode()
    {
        var (engine, _, cluster) = Engine("admission", c => c.LocalEnabled = false);
        await using var __ = engine;
        engine.GetAdmission().CanMeet(TimeSpan.FromSeconds(20)).Should().BeFalse("local encoding is off and no node is ready");
        engine.GetAdmission().TranscodeSlots.Should().Be(0);
        cluster.AddNode("node-a", [Encoder(PlaybackEncoders.Libx264)], slots: 3);
        engine.GetAdmission().TranscodeSlots.Should().Be(3);
        engine.GetAdmission().CanMeet(TimeSpan.FromSeconds(20)).Should().BeTrue();
        _ = engine.Open(OpenRequest(EngineTestSupport.CopyPlan()));
        engine.GetMetrics().TranscodeSlots.Should().Be(3, "metrics show the cluster's slots");
        engine.GetAdmission().TranscodeSlots.Should().Be(3);
    }

    /******************************************************************
     *  Stalled node chunks and imminent preemption
     ******************************************************************/

    [Fact]
    public async Task A_remote_chunk_stopped_by_the_stall_check_cools_its_node_down()
    {
        var (engine, fake, cluster) = Engine("stall", c =>
        {
            c.LocalEnabled = false;
            c.AddNode("node-a", [Encoder(PlaybackEncoders.Libx264, speed: 10)]);
        });
        await using var _ = engine;
        engine.Options.StallTimeout = TimeSpan.FromMilliseconds(300);
        engine.Options.MaxStallTimeout = TimeSpan.FromMilliseconds(400);
        var set = engine.Open(OpenRequest(EngineTestSupport.CopyPlan()));
        var pending = engine.GetSegmentAsync(set, set.Video[0], 0, CancellationToken.None);
        var remote = await fake.NextAsync();
        remote.Work.Placement!.NodeId.Should().Be("node-a");

        // The node writes nothing: the scheduler's own stall check stops the chunk (its executor reports "stopped").
        (await remote.Outcome.WaitAsync(TimeSpan.FromSeconds(5))).Kind.Should().Be(ChunkOutcomeKind.Stopped);
        await EngineTestSupport.WaitUntilAsync(() => cluster.Placement.CoolingDown("node-a"), "the silent node gets no chunk for a while");
        engine.GetMetrics().Counters.ChunksRequeued.Should().Be(1);
        engine.GetMetrics().Counters.JobsFailed.Should().Be(0);
        pending.IsCompleted.Should().BeFalse("the request keeps waiting for another producer");
        await engine.CloseAsync(set);
    }

    /// <summary> 4 s segments: a first chunk covers two (≤ 8 s), so it holds its slot after its first segment; its follow-up starts 8 s on. </summary>
    private static SegmentPlan FourSecondPlan() => EngineTestSupport.CopyPlan(60, 4);

    /// <summary>
    ///     Two other sessions each run an encode-ahead chunk on this host's two slots — far ahead (segments needed ≥ 40 s from
    ///     now) or their follow-up (needed in 8 s); then a third session starts. Returns the third session's first chunk once it
    ///     wrote its first segment (it still holds its slot; its follow-up is queued, due in 8 s).
    /// </summary>
    /// <remarks>
    ///     The setup itself may preempt (one session's follow-up may stop the other's far-ahead chunk: the very rule under test), so
    ///     the returned <c>Baseline</c> is the preemption count once both parked chunks run; the tests count from it.
    /// </remarks>
    private static async Task<(PlaybackStreamSet Set, FakeRun First, long Baseline)> CrowdedStartAsync(PlaybackEngine engine, FakeChunkExecutor fake, bool farAhead)
    {
        var others = new[] { engine.Open(OpenRequest(FourSecondPlan(), "ps_other_b", fileId: 2)), engine.Open(OpenRequest(FourSecondPlan(), "ps_other_c", fileId: 3)) };
        var keys = others.Select(o => o.Video[0].Key).ToHashSet();
        var pending = others.Select(o => engine.GetSegmentAsync(o, o.Video[0], 0, CancellationToken.None)).ToList();
        await ParkAsync(engine, fake, keys, run => farAhead ? run.Work.Start >= 10 : run.Work.Start >= 2);
        foreach (var p in pending) (await p).Dispose();
        var baseline = engine.GetMetrics().Counters.Preempted;

        var set = engine.Open(OpenRequest(FourSecondPlan(), "ps_imminent", fileId: 4));
        var first = engine.GetSegmentAsync(set, set.Video[0], 0, CancellationToken.None);
        var a0 = await fake.NextAsync();
        a0.Work.Primary.Key.Should().Be(set.Video[0].Key);
        engine.GetMetrics().Counters.Preempted.Should().Be(baseline + 1, "the first chunk is urgent: it preempted one of the others");
        await a0.WriteAsync(0);
        (await first).Dispose();
        return (set, a0, baseline);
    }

    /// <summary>
    ///     Runs the other sessions' chunks to their end as they start until two of their encode-ahead chunks (those
    ///     <paramref name="parks"/> picks) hold both slots, and returns every parked run. The setup may preempt a parked chunk (one
    ///     session's follow-up stops the other's far-ahead chunk — the rule under test). The scheduler counts a preemption when it
    ///     decides it and cancels the run just after its lock, so under load a parked run could still look running: counted then,
    ///     the loop would end one chunk early, and that chunk's restart would start after it, ahead of the test's own chunks. A
    ///     parked run therefore counts only once every preemption counted so far has stopped its run.
    /// </summary>
    /// <remarks>
    ///     A preemption's victim need not be a parked run. The engine's tick loop runs on real time beside this setup: on a loaded host
    ///     a tick between the two sessions' first requests starts the first session's follow-up (segments 2–10) on the second slot, and
    ///     the second session's urgent first chunk then preempts that follow-up — a run this loop had already written and completed.
    ///     Counting only parked runs as victims, "preemptions == stopped parked runs" could never hold again and the loop would wait
    ///     for a run that never came (ParkAsync timing out on fake.NextAsync(10 s)). Every run seen is counted (a preempted one is
    ///     cancelled), and the setup ends only when no queued chunk of these sessions that would still preempt (one this setup does
    ///     not park) waits for a slot.
    /// </remarks>
    private static async Task<List<FakeRun>> ParkAsync(PlaybackEngine engine, FakeChunkExecutor fake, IReadOnlySet<string> keys, Func<FakeRun, bool> parks)
    {
        var baseline = engine.GetMetrics().Counters.Preempted;
        var parked = new List<FakeRun>();
        var seen = new List<FakeRun>();
        bool Settled()
        {
            var metrics = engine.GetMetrics();
            return parked.Count(r => !r.Outcome.IsCompleted) >= 2
                   && metrics.Counters.Preempted - baseline <= seen.Count(r => r.Cancelled && r.Outcome.IsCompleted)
                   && !metrics.Jobs.Any(j => j.Status == "queued" && keys.Contains(j.Key) && j.Start < parked.Min(r => r.Work.Start));
        }
        while (!Settled())
        {
            var run = await fake.NextAsync(TimeSpan.FromSeconds(10));
            seen.Add(run);
            keys.Should().Contain(run.Work.Primary.Key);
            if (parks(run))
            {
                parked.Add(run);
                continue;
            }
            for (var n = run.Work.Start; n < run.Work.End; n++) await run.WriteAsync(n);
            run.Complete();
        }
        return parked;
    }

    [Fact]
    public async Task An_imminent_follow_up_preempts_far_ahead_encode_ahead_of_another_session_once()
    {
        var (engine, fake, _) = Engine("imminent", localSlots: 2);
        await using var _e = engine;
        var (set, a0, baseline) = await CrowdedStartAsync(engine, fake, farAhead: true);

        // Its follow-up (segment 2 on, needed in 8 s) finds both slots taken: by its own first chunk and another session's
        // far-ahead chunk. It may preempt that chunk like an urgent one: ImminentPreemptSeconds = 10.
        var a1 = await fake.NextAsync();
        a1.Work.Primary.Key.Should().Be(set.Video[0].Key);
        a1.Work.Start.Should().Be(2);
        engine.GetMetrics().Counters.Preempted.Should().Be(baseline + 2, "one preemption for the imminent chunk");
        a0.Complete();
        await engine.CloseAsync(set);
    }

    [Fact]
    public async Task An_imminent_follow_up_preempts_nothing_while_its_first_chunk_waits_for_the_slot_it_preempted()
    {
        // A first chunk's victim takes a moment to stop, and the first chunk waits queued meanwhile. Its follow-up (needed in 8 s)
        // must not preempt the other session's far-ahead chunk then too — a preemption it could not use (the first chunk takes one
        // freed slot and the first-chunk-alone rule holds the follow-up back from the other, which goes to a restart of other work)
        // and the only one it had. Stops are held here until the test ends them, so the window is as long as the test needs.
        var (engine, fake, _) = Engine("imminent-held", localSlots: 2);
        await using var _e = engine;
        var others = new[] { engine.Open(OpenRequest(FourSecondPlan(), "ps_held_b", fileId: 2)), engine.Open(OpenRequest(FourSecondPlan(), "ps_held_c", fileId: 3)) };
        var pending = others.Select(o => engine.GetSegmentAsync(o, o.Video[0], 0, CancellationToken.None)).ToList();
        var parked = (await ParkAsync(engine, fake, others.Select(o => o.Video[0].Key).ToHashSet(), run => run.Work.Start >= 10)).Where(r => !r.Outcome.IsCompleted).ToList();
        foreach (var p in pending) (await p).Dispose();
        var baseline = engine.GetMetrics().Counters.Preempted;
        fake.HoldStops = true;

        var set = engine.Open(OpenRequest(FourSecondPlan(), "ps_held_a", fileId: 4));
        var mine = set.Video[0].Key;
        var first = engine.GetSegmentAsync(set, set.Video[0], 0, CancellationToken.None);
        await EngineTestSupport.WaitUntilAsync(() => parked.Count(r => r.Cancelled) == 1, "the first chunk preempted one far-ahead chunk, whose stop is held");
        var victim = parked.Single(r => r.Cancelled);
        var ticks = engine.GetMetrics().Counters.Ticks;
        await EngineTestSupport.WaitUntilAsync(() => engine.GetMetrics().Counters.Ticks >= ticks + 5, "the scheduler looked at the queue five more times");
        engine.GetMetrics().Counters.Preempted.Should().Be(baseline + 1, "the follow-up preempts nothing while its first chunk waits for its slot");
        parked.Count(r => r.Cancelled).Should().Be(1, "the other far-ahead chunk keeps running");

        // The victim ends: the first chunk runs and writes its first segment; now the follow-up preempts the other chunk and runs.
        victim.EndStop();
        var a0 = await fake.NextAsync();
        (a0.Work.Primary.Key, a0.Work.Start).Should().Be((mine, 0));
        await a0.WriteAsync(0);
        (await first).Dispose();
        await EngineTestSupport.WaitUntilAsync(() => parked.All(r => r.Cancelled), "the follow-up preempted the other far-ahead chunk");
        engine.GetMetrics().Counters.Preempted.Should().Be(baseline + 2);
        parked.Single(r => r != victim).EndStop();
        var a1 = await fake.NextAsync();
        (a1.Work.Primary.Key, a1.Work.Start).Should().Be((mine, 2), "the follow-up took the slot it preempted");

        fake.HoldStops = false;
        a0.Complete();
        await engine.CloseAsync(set);
    }

    /// <summary> Placement that answers "full" for the chunks a test names (another job took the slot), else asks the real one. </summary>
    private sealed class RefusingPlacement(IChunkPlacement inner) : IChunkPlacement
    {
        public System.Collections.Concurrent.ConcurrentDictionary<string, bool> Full { get; } = new(StringComparer.Ordinal);

        public ChunkPlacementResult TryPlace(ChunkPlacementRequest request)
            => Full.ContainsKey(request.ChunkId) ? new ChunkPlacementResult(null, Full: true) : inner.TryPlace(request);

        public void Release(ChunkPlacement placement) => inner.Release(placement);
        public int TranscodeSlots(int localLimit) => inner.TranscodeSlots(localLimit);
        public void Downgrade(ChunkPlacement placement) => inner.Downgrade(placement);
        public void Failed(ChunkPlacement placement) => inner.Failed(placement);
        public bool EncodesLocally => inner.EncodesLocally;
        public bool CanFree(RenditionDescriptor rendition, ChunkPlacement victim) => inner.CanFree(rendition, victim);
        public bool ProducerPending(RenditionDescriptor rendition) => inner.ProducerPending(rendition);
        public bool HasFreeProducer(ChunkPlacementRequest request, string? excludeNodeId) => inner.HasFreeProducer(request, excludeNodeId);
    }

    [Fact]
    public async Task Once_its_first_chunks_victim_has_stopped_a_follow_up_is_no_longer_held_back_by_the_still_queued_first_chunk()
    {
        // Pins "PreemptionVictim is { Status: Running }". The first chunk preempted a far-ahead chunk (whose stop is held); once that
        // victim has stopped, the first chunk is still queued (here: placement answers "full" for it — another job took the freed
        // slot). Its follow-up must no longer be held back by it: it takes the free slot. A bare "!= null" check would hold the
        // follow-up back for as long as the first chunk stayed queued.
        var (engine, fake, cluster) = Engine("victim-stopped", localSlots: 2);
        var refusing = new RefusingPlacement(cluster.Placement);
        engine.PlacementOverride = refusing;
        await using var _e = engine;
        var others = new[] { engine.Open(OpenRequest(FourSecondPlan(), "ps_stopped_b", fileId: 2)), engine.Open(OpenRequest(FourSecondPlan(), "ps_stopped_c", fileId: 3)) };
        var pending = others.Select(o => engine.GetSegmentAsync(o, o.Video[0], 0, CancellationToken.None)).ToList();
        var parked = (await ParkAsync(engine, fake, others.Select(o => o.Video[0].Key).ToHashSet(), run => run.Work.Start >= 10)).Where(r => !r.Outcome.IsCompleted).ToList();
        foreach (var p in pending) (await p).Dispose();
        fake.HoldStops = true;

        var set = engine.Open(OpenRequest(FourSecondPlan(), "ps_stopped_a", fileId: 4));
        var mine = set.Video[0].Key;
        var first = engine.GetSegmentAsync(set, set.Video[0], 0, CancellationToken.None);
        await EngineTestSupport.WaitUntilAsync(() => parked.Count(r => r.Cancelled) == 1, "the first chunk preempted one far-ahead chunk, whose stop is held");
        var victim = parked.Single(r => r.Cancelled);
        var firstChunk = engine.GetMetrics().Jobs.Single(j => j.Key == mine && j.Start == 0 && j.Status == "queued");
        refusing.Full[firstChunk.Id] = true;

        victim.EndStop();
        var follow = await NextAsync(fake, run => run.Work.Primary.Key == mine);
        follow.Work.Start.Should().BeGreaterThan(0, "the follow-up took the freed slot while the first chunk stays queued");
        engine.GetMetrics().Jobs.Single(j => j.Id == firstChunk.Id).Status.Should().Be("queued");

        refusing.Full.Clear();
        fake.HoldStops = false;
        follow.Complete();
        foreach (var run in parked.Where(r => r != victim)) run.Complete();
        var a0 = await NextAsync(fake, run => run.Work.Primary.Key == mine && run.Work.Start == 0);
        await a0.WriteAsync(0);
        (await first).Dispose();
        await engine.CloseAsync(set);
    }

    [Fact]
    public async Task Without_imminent_preemption_the_follow_up_waits_for_a_free_slot()
    {
        var (engine, fake, _) = Engine("imminent-off", localSlots: 2);
        await using var _e = engine;
        engine.Options.ImminentPreemptSeconds = 0;
        var (set, a0, baseline) = await CrowdedStartAsync(engine, fake, farAhead: true);

        await Task.Delay(400);
        engine.GetMetrics().Counters.Preempted.Should().Be(baseline + 1, "only the urgent first chunk preempted");
        fake.Runs.Should().NotContain(r => r.Work.Primary.Key == set.Video[0].Key && r.Work.Start == 2, "the follow-up waits");
        await a0.WriteAsync(1);
        a0.Complete();
        var a1 = await fake.NextAsync();
        a1.Work.Start.Should().Be(2, "it takes the slot its first chunk freed");
        await engine.CloseAsync(set);
    }

    [Fact]
    public async Task Imminent_preemption_of_other_sessions_has_a_five_second_cool_down_per_stream_set()
    {
        // On the scheduler's test clock, a set whose imminent chunk stopped another session's encode-ahead at t = 1000 may not do
        // it again before t = 1005 — a session restarting its follow-up cannot keep every other session's encode-ahead from
        // running — and may at 1005.5.
        var clock = 1000.0;
        var (engine, fake, _) = Engine("imminent-cool", localSlots: 2, configure: o => o.Clock = () => Volatile.Read(ref clock));
        await using var _e = engine;
        void At(double seconds) => Volatile.Write(ref clock, seconds);

        // Two other sessions park far-ahead encode-ahead (segments needed ≥ 40 s from now) on both slots.
        var others = new[] { engine.Open(OpenRequest(FourSecondPlan(), "ps_cool_b", fileId: 2)), engine.Open(OpenRequest(FourSecondPlan(), "ps_cool_c", fileId: 3)) };
        var otherKeys = others.Select(o => o.Video[0].Key).ToHashSet();
        var pending = others.Select(o => engine.GetSegmentAsync(o, o.Video[0], 0, CancellationToken.None)).ToList();
        await ParkAsync(engine, fake, otherKeys, run => run.Work.Start >= 10);
        foreach (var p in pending) (await p).Dispose();

        // The set under test: 40 s, so its follow-up (segments 2–9, needed in 8 s) is all that remains after its first chunk.
        var set = engine.Open(OpenRequest(EngineTestSupport.CopyPlan(10, 4), "ps_cool_a", fileId: 4));
        var mine = set.Video[0].Key;
        var first = engine.GetSegmentAsync(set, set.Video[0], 0, CancellationToken.None);
        var a0 = await fake.NextAsync();
        a0.Work.Primary.Key.Should().Be(mine, "its first chunk is urgent: it preempted one of the others");
        await a0.WriteAsync(0);
        (await first).Dispose();
        var a1 = await fake.NextAsync();
        (a1.Work.Primary.Key, a1.Work.Start).Should().Be((mine, 2), "its imminent follow-up preempted the other far-ahead chunk at t = 1000");
        var preempted = engine.GetMetrics().Counters.Preempted;

        // Its first chunk ends: the freed slot goes to another session's far-ahead work.
        await a0.WriteAsync(1);
        a0.Complete();
        var farB = await fake.NextAsync();
        otherKeys.Should().Contain(farB.Work.Primary.Key);
        // Its follow-up fails (a counted failure: segments 2–9 wait for their retry on the frozen clock); the slot goes to the other.
        a1.Fail("synthetic producer failure");
        var farC = await fake.NextAsync();
        otherKeys.Should().Contain(farC.Work.Primary.Key);
        engine.GetMetrics().Counters.Preempted.Should().Be(preempted);

        // t = 1001: the retry is due and imminent (8 s ahead), both slots hold other sessions' far-ahead work — within its cool-down.
        At(1001);
        await Task.Delay(500);
        engine.GetMetrics().Counters.Preempted.Should().Be(preempted, "one imminent preemption of another session per 5 s per stream set");
        farB.Outcome.IsCompleted.Should().BeFalse();
        farC.Outcome.IsCompleted.Should().BeFalse();
        fake.Runs.Count(r => r.Work.Primary.Key == mine).Should().Be(2, "the retry waits");

        // t = 1005.5: the cool-down has passed — the retry preempts one far-ahead chunk and runs.
        At(1005.5);
        var retry = await fake.NextAsync();
        (retry.Work.Primary.Key, retry.Work.Start).Should().Be((mine, 2));
        engine.GetMetrics().Counters.Preempted.Should().Be(preempted + 1);
        (farB.Outcome.IsCompleted ^ farC.Outcome.IsCompleted).Should().BeTrue("exactly one far-ahead chunk was stopped");
        await engine.CloseAsync(set);
    }

    [Fact]
    public async Task An_imminent_follow_up_never_preempts_a_chunk_needed_about_as_soon()
    {
        var (engine, fake, _) = Engine("imminent-near", localSlots: 2);
        await using var _e = engine;
        var (set, a0, baseline) = await CrowdedStartAsync(engine, fake, farAhead: false);

        await Task.Delay(400);
        engine.GetMetrics().Counters.Preempted.Should().Be(baseline + 1, "the other session's running follow-up is due in 8 s too: not 2 s later than this one");
        fake.Runs.Should().NotContain(r => r.Work.Primary.Key == set.Video[0].Key && r.Work.Start == 2);
        a0.Complete();
        await engine.CloseAsync(set);
    }

    private double _clock = 1000;

    private void Advance(double seconds) => Interlocked.Exchange(ref _clock, Volatile.Read(ref _clock) + seconds);

    /// <summary> An engine whose chunks go to one node (<paramref name="onNode"/>) or run on this host, on a fake clock. </summary>
    private (PlaybackEngine Engine, FakeChunkExecutor Fake, PlacementCluster Cluster) ClockedNodeEngine(string label, bool onNode)
    {
        var env = NodePlaybackFakes.Software;
        var registry = new Snacks.MediaServer.Playback.Encoders.PlaybackEncoderRegistry(
            new Snacks.MediaServer.Playback.Encoders.PlaybackEncoderOptions { BenchmarkWhenEnabled = false }, () => Path.Combine(_work, label + "-meta"), _ => Task.FromResult(env));
        registry.UseEnvironment(env);
        registry.RecordSpeed(new Snacks.MediaServer.Playback.Encoders.SpeedKey(env.SignatureOf(PlaybackEncoders.Libx264).Id, "synthetic", "480-h264", "plain"), 20);
        var cluster = new PlacementCluster(Path.Combine(_work, label + "-host"), localCap: 1, encoders: registry);
        if (onNode)
        {
            cluster.LocalEnabled = false;
            cluster.AddNode("node-a", [Encoder(PlaybackEncoders.Libx264, speed: 10)], slots: 1);
        }
        var fake = new FakeChunkExecutor();
        var engine = EngineTestSupport.Engine(fake, Path.Combine(_work, label), transcodeSlots: 1, configure: o =>
        {
            o.Clock              = () => Volatile.Read(ref _clock);
            o.SegmentWaitTimeout = TimeSpan.FromHours(1);
            o.PreparingAnswerAfter = TimeSpan.FromHours(1);
            o.FailureLimit       = 1;
        });
        engine.PlacementOverride = cluster.Placement;
        return (engine, fake, cluster);
    }

    private static PlaybackStreamSetRequest OpenRequestAt(string owner, SegmentPlan? plan = null, double start = 0) => new()
    {
        OwnerId = owner, Input = EngineTestSupport.Input(), Plan = plan ?? EngineTestSupport.CopyPlan(), FfmpegSignature = "ffmpeg test",
        Video = [new VideoRenditionRequest("360", Transcode: EngineTestSupport.Rung(), Open: true)], StartSeconds = start,
    };

    /// <summary> The fake executor answers the node executor's real bound at <paramref name="margin"/> for a chunk on a node. </summary>
    private static RemoteChunkExecutorOptions NodeBound(FakeChunkExecutor fake, double margin)
    {
        var options = new RemoteChunkExecutorOptions { StallMargin = TimeSpan.FromSeconds(margin) };
        fake.StallBound = w => w.Placement is { Remote: true } p ? RemoteChunkExecutor.StallBound(options, w, p) : null;
        return options;
    }

    /// <summary> A node chunk the scheduler stopped costs its segments no failure: they are produced elsewhere (here: this host). </summary>
    private static async Task ElsewhereAsync(FakeChunkExecutor fake, PlacementCluster cluster, Task<PlaybackFileResult> waiting)
    {
        cluster.LocalEnabled = true;
        var again = await fake.NextAsync();
        again.Work.Start.Should().Be(0, "the stalled node's segments are produced again");
        (again.Work.Placement?.Remote ?? false).Should().BeFalse();
        await again.WriteAsync(0);
        using (var segment = await waiting) segment.Outcome.Should().Be(SegmentWaitOutcome.Ready);
        again.Complete();
    }

    private void Ticks(PlaybackEngine engine, int n = 3)
    {
        for (var i = 0; i < n; i++) engine.Tick();
    }

    /******************************************************************
     *  A viewer needs a node chunk's next file now
     ******************************************************************/

    private readonly ManualHoldTime _hold = new();

    /// <summary>
    ///     An engine with the engine's own defaults (the 6 s need-now bound and its 5 s early mark, the 20 s hold, the 30 s stall allowance),
    ///     the scheduler on the test's clock and every hold on <see cref="_hold"/>; chunks are placed by a real placement that
    ///     <paramref name="setup"/> fills. A chunk the scheduler gives up cools its node, as the node executor reports it.
    /// </summary>
    private (PlaybackEngine Engine, FakeChunkExecutor Fake, PlacementCluster Cluster) NeedNowEngine(string label, Action<PlacementCluster> setup, int localCap = 1,
                                                                                                    Action<PlaybackEngineOptions>? configure = null)
    {
        var env = NodePlaybackFakes.Software;
        var registry = new Snacks.MediaServer.Playback.Encoders.PlaybackEncoderRegistry(
            new Snacks.MediaServer.Playback.Encoders.PlaybackEncoderOptions { BenchmarkWhenEnabled = false }, () => Path.Combine(_work, label + "-meta"), _ => Task.FromResult(env));
        registry.UseEnvironment(env);
        registry.RecordSpeed(new Snacks.MediaServer.Playback.Encoders.SpeedKey(env.SignatureOf(PlaybackEncoders.Libx264).Id, "synthetic", "480-h264", "plain"), 20);
        var cluster = new PlacementCluster(Path.Combine(_work, label + "-host"), localCap: localCap, encoders: registry);
        setup(cluster);
        var fake = new FakeChunkExecutor();
        fake.OnGiveUp = work =>
        {
            if (work.Placement is { } placement) cluster.Placement.Failed(placement);
        };
        var engine = EngineTestSupport.Engine(fake, Path.Combine(_work, label), transcodeSlots: localCap, configure: o =>
        {
            o.Clock              = () => Volatile.Read(ref _clock);
            o.HoldTime           = _hold;
            o.SegmentWaitTimeout = new PlaybackEngineOptions().SegmentWaitTimeout;
            configure?.Invoke(o);
        });
        engine.PlacementOverride = cluster.Placement;
        return (engine, fake, cluster);
    }

    private static void TwoNodes(PlacementCluster cluster, double speed = 10)
    {
        cluster.LocalEnabled = false;
        cluster.AddNode("node-a", [Encoder(PlaybackEncoders.Libx264, speed: speed)]);
        cluster.AddNode("node-b", [Encoder(PlaybackEncoders.Libx264, speed: speed)]);
    }

    /// <summary> Moves the scheduler's clock and the hold time on together, then lets the scheduler decide. </summary>
    private async Task StepAsync(PlaybackEngine engine, double seconds, params Task[] requests)
    {
        Advance(seconds);
        await _hold.StepAsync(seconds, requests);
        Ticks(engine);
    }

    /// <summary> Moves only the scheduler's clock on (a held request keeps waiting), then lets the scheduler decide. </summary>
    private void Clock(PlaybackEngine engine, double seconds)
    {
        Advance(seconds);
        Ticks(engine);
    }

    private static Task GivenUpAsync(FakeChunkExecutor fake, FakeRun run, string because)
        => EngineTestSupport.WaitUntilAsync(() => fake.GivenUp.Contains(run.Work.Id), because);

    /// <summary>
    ///     The first run started that <paramref name="match"/>es and is none of <paramref name="seen"/> (a state wait); when none comes, the
    ///     failure lists the engine's jobs and every run.
    /// </summary>
    private static async Task<FakeRun> RunAtAsync(PlaybackEngine engine, FakeChunkExecutor fake, Func<FakeRun, bool> match, params FakeRun[] seen)
    {
        bool Wanted(FakeRun r) => match(r) && !seen.Contains(r);
        try
        {
            await fake.WhenStartedAsync(Wanted);
        }
        catch (TimeoutException)
        {
            throw new TimeoutException("no such run started. Jobs: "
                                       + string.Join("; ", engine.GetMetrics().Jobs.Select(j => $"{j.Start}-{j.End} {j.Status} {j.NodeId}"))
                                       + " | runs: " + string.Join("; ", fake.Runs.Select(r => $"{r.Work.Start}-{r.Work.End} {r.Work.Placement?.NodeId} {(r.Outcome.IsCompleted ? "ended" : "running")}")));
        }
        return fake.Runs.First(Wanted);
    }

    /// <summary> A real init made to declare the 640×360 High level 3.0 test rung (what a node's producer of that rung writes). </summary>
    private static byte[] RungInit()
    {
        var init = (byte[])PlacedSchedulerTests.SmallInit.Clone();
        var entry = init.AsSpan().IndexOf("avc1"u8) + 4;          // the visual sample entry's body: width at +24, height at +26
        init[entry + 24] = 0x02;
        init[entry + 25] = 0x80;
        init[entry + 26] = 0x01;
        init[entry + 27] = 0x68;
        var config = init.AsSpan().IndexOf("avcC"u8) + 4;         // profile at +1, level at +3
        init[config + 1] = 0x64;
        init[config + 3] = 0x1E;
        return init;
    }

    // A stalled node chunk: the node segment wait (ClusterNodeSegmentTimeoutSeconds, 5–300 s) is what ends it across its whole range.
    // The scheduler's stalled-producer check waits the node's own bound (the executor's, the one its transport applies) plus a
    // slack, and stays the backstop when the transport never ends it; the ordinary allowance (30 s) alone would end a chunk with a
    // longer wait first. A chunk on this host keeps its allowance. Fake clock, a fake executor that answers the real bound, real placement.
    [Fact]
    public async Task A_250_s_node_wait_is_not_cut_short_at_31_s_and_the_transport_ends_the_chunk_just_past_its_bound()
    {
        var (engine, fake, cluster) = ClockedNodeEngine("m250", onNode: true);
        await using var __ = engine;
        var options = NodeBound(fake, 250);
        var set = engine.Open(OpenRequestAt("ps_stall_m250"));
        var waiting = engine.GetSegmentAsync(set, set.Video[0], 0, CancellationToken.None);
        var run = await fake.NextAsync();
        run.Work.Placement!.Remote.Should().BeTrue("local encoding is off: the node makes the chunk");
        var bound = RemoteChunkExecutor.StallBound(options, run.Work, run.Work.Placement!).TotalSeconds;
        bound.Should().BeGreaterThan(250, "twice a 5 s segment at the node's speed plus the 250 s wait");

        Advance(31);
        Ticks(engine);
        run.Cancelled.Should().BeFalse("31 s without a segment is past the ordinary allowance (30 s) but well inside the 250 s node wait");
        Advance(bound - 31 - 0.5);
        Ticks(engine);
        run.Cancelled.Should().BeFalse("half a second before the node wait ends, the scheduler still leaves it to the transport");

        // The transport's stall bound fires (as RemoteChunkExecutor reports it: the node failed, its segments go elsewhere).
        Advance(1);
        cluster.LocalEnabled = true;                              // "elsewhere": this host takes the missing segments
        run.Finish(ChunkOutcome.Failure(FormattableString.Invariant($"the node produced no segment 0 for {bound:0} s"), 1) with { RetryElsewhere = true });
        var again = await fake.NextAsync();
        again.Work.Start.Should().Be(0, "the missing segments are produced again at once");
        await again.WriteAsync(0);
        using (var segment = await waiting) segment.Outcome.Should().Be(SegmentWaitOutcome.Ready);
        again.Complete();
        await engine.CloseAsync(set);
    }

    [Fact]
    public async Task At_the_default_10_s_wait_the_transport_ends_a_stalled_node_chunk_first_and_the_scheduler_keeps_its_ordinary_30_s()
    {
        var (engine, fake, cluster) = ClockedNodeEngine("m10", onNode: true);
        await using var __ = engine;
        var options = NodeBound(fake, 10);
        var set = engine.Open(OpenRequestAt("ps_stall_m10"));
        var waiting = engine.GetSegmentAsync(set, set.Video[0], 0, CancellationToken.None);
        var run = await fake.NextAsync();
        var bound = RemoteChunkExecutor.StallBound(options, run.Work, run.Work.Placement!).TotalSeconds;
        bound.Should().BeInRange(10, 13, "twice a 5 s segment at the node's speed plus 10 s");

        Advance(bound + 0.5);
        Ticks(engine);
        run.Cancelled.Should().BeFalse("at ~11 s it is the transport that ends the chunk, never the scheduler first");
        Advance(29 - (bound + 0.5));
        Ticks(engine);
        run.Cancelled.Should().BeFalse("with no transport answer the scheduler waits its ordinary allowance (30 s), longer than the node bound + slack");
        Advance(2);
        engine.Tick();
        await EngineTestSupport.WaitUntilAsync(() => run.Cancelled, "the ordinary allowance");
        await ElsewhereAsync(fake, cluster, waiting);
        await engine.CloseAsync(set);
    }

    [Fact]
    public async Task When_the_transport_never_ends_a_250_s_chunk_the_scheduler_stops_it_at_the_node_bound_plus_the_slack()
    {
        var (engine, fake, cluster) = ClockedNodeEngine("backstop", onNode: true);
        await using var __ = engine;
        var options = NodeBound(fake, 250);
        var set = engine.Open(OpenRequestAt("ps_stall_backstop"));
        var waiting = engine.GetSegmentAsync(set, set.Video[0], 0, CancellationToken.None);
        var run = await fake.NextAsync();
        var bound = RemoteChunkExecutor.StallBound(options, run.Work, run.Work.Placement!).TotalSeconds;
        var slack = new PlaybackEngineOptions().NodeStallSlack.TotalSeconds;
        slack.Should().Be(5);

        Advance(bound + slack - 0.5);
        Ticks(engine);
        run.Cancelled.Should().BeFalse("the slack lets the transport (bound) answer first");
        Advance(1);
        engine.Tick();
        await EngineTestSupport.WaitUntilAsync(() => run.Cancelled, "the backstop: a transport that never answers does not hold the chunk for ever");
        await ElsewhereAsync(fake, cluster, waiting);
        await engine.CloseAsync(set);
    }

    [Fact]
    public async Task A_chunk_on_this_host_keeps_its_ordinary_stall_allowance_whatever_its_executor_answers()
    {
        var (engine, fake, _) = ClockedNodeEngine("local", onNode: false);
        await using var __ = engine;
        fake.StallBound = _ => TimeSpan.FromSeconds(250);          // even an executor that (wrongly) claims a bound for local work
        var set = engine.Open(OpenRequestAt("ps_stall_local"));
        var waiting = engine.GetSegmentAsync(set, set.Video[0], 0, CancellationToken.None);
        var run = await fake.NextAsync();
        (run.Work.Placement?.Remote ?? false).Should().BeFalse("this host makes the chunk");

        Advance(29);
        Ticks(engine);
        run.Cancelled.Should().BeFalse();
        Advance(2);
        engine.Tick();
        await EngineTestSupport.WaitUntilAsync(() => run.Cancelled, "30 s, exactly the ordinary allowance");
        using var failed = await waiting;
        failed.Error.Should().Be("stalled: no output for 30 s");
        await engine.CloseAsync(set);
    }

    // A silent node while a viewer waits: a chunk needed now is given up once the node has been silent past the floor and made on
    // another producer; work ahead of the viewer, a node producing at its expected speed, a long lead and time before dispatch never
    // count; a segment is made elsewhere at most three times.
    [Fact]
    public async Task A_start_frozen_on_its_node_is_made_on_another_node_within_about_3_s_and_its_init_is_served_without_a_503()
    {
        var (engine, fake, _) = NeedNowEngine("frozen-start", c => TwoNodes(c));
        await using var __ = engine;
        var set = engine.Open(OpenRequestAt("ps_needs_now_start"));
        var init = engine.GetInitAsync(set, set.Video[0], CancellationToken.None);
        var frozen = await RunAtAsync(engine, fake, r => r.Work.Start == 0);
        var node = frozen.Work.Placement!.NodeId;
        node.Should().NotBeNull("local encoding is off: a node makes the start");
        await _hold.SettledAsync(init);

        await StepAsync(engine, 2.4, init);
        fake.GivenUp.Should().BeEmpty("2.4 s without a file is inside the 2.5 s floor");
        frozen.Cancelled.Should().BeFalse();
        await StepAsync(engine, 1.1, init);
        await GivenUpAsync(fake, frozen, "3.5 s without a file while the viewer waits for the start: the frozen node's chunk is given up");

        // The rendition's init comes with the first output of any of its producers: one on the other node writes it.
        var other = await RunAtAsync(engine, fake, r => r.Work.Placement is { NodeId: { } id } && id != node, frozen);
        var bytes = RungInit();
        (await other.Primary.WriteInitAsync(bytes, Fmp4InitParser.Parse(bytes), CancellationToken.None)).Should().NotBe(InitWriteOutcome.Incompatible);
        using (var answer = await init) answer.Outcome.Should().Be(SegmentWaitOutcome.Ready, "served 200 in its first hold: no 503 at all");
        _hold.Seconds.Should().BeLessThan(5, "before the early mark");

        // And segment 0 itself is made on the other node.
        var first = engine.GetSegmentAsync(set, set.Video[0], 0, CancellationToken.None);
        var again = await RunAtAsync(engine, fake, r => r.Work.Start == 0, frozen);
        again.Work.Placement!.NodeId.Should().NotBeNull().And.NotBe(node, "it is made on the other node");
        await again.WriteAsync(0);
        using (var answer = await first) answer.Outcome.Should().Be(SegmentWaitOutcome.Ready);
        fake.GivenUp.Should().ContainSingle();
        again.Complete();
        await engine.CloseAsync(set);
    }

    [Fact]
    public async Task A_node_that_goes_silent_at_the_boundary_a_viewer_waits_at_is_given_up_once_the_2_5_s_floor_has_passed()
    {
        var (engine, fake, _) = NeedNowEngine("frozen-mid", c => TwoNodes(c));
        await using var __ = engine;
        var set = engine.Open(OpenRequestAt("ps_needs_now_mid", EngineTestSupport.CopyPlan(60, 4)));
        var video = set.Video[0];
        var first = engine.GetSegmentAsync(set, video, 0, CancellationToken.None);
        var run = await RunAtAsync(engine, fake, r => r.Work.Start == 0);
        run.Work.End.Should().Be(2, "two 4 s segments fit a first chunk");
        await StepAsync(engine, 0.5, first);
        await run.WriteAsync(0);
        (await first).Dispose();

        var next = engine.GetSegmentAsync(set, video, 1, CancellationToken.None);
        await _hold.SettledAsync(next);
        await StepAsync(engine, 2.2, next);
        fake.GivenUp.Should().BeEmpty("2.2 s after its last file is inside the floor");
        await StepAsync(engine, 0.55, next);
        await GivenUpAsync(fake, run, "2.75 s without its next file while the viewer waits at the boundary");

        var again = await RunAtAsync(engine, fake, r => r.Work.Start <= 1 && 1 < r.Work.End, run);
        again.Work.Placement!.NodeId.Should().NotBeNull().And.NotBe(run.Work.Placement!.NodeId);
        await again.WriteAsync(1);
        using (var answer = await next) answer.Outcome.Should().Be(SegmentWaitOutcome.Ready, "inside its first hold");
        again.Complete();
        await engine.CloseAsync(set);
    }

    [Fact]
    public async Task A_request_30_s_ahead_never_gives_a_silent_node_up_until_the_viewer_comes_within_10_s_of_it()
    {
        var (engine, fake, _) = NeedNowEngine("ahead", c => TwoNodes(c));
        await using var __ = engine;
        var set = engine.Open(OpenRequestAt("ps_needs_now_ahead"));
        var video = set.Video[0];
        var first = engine.GetSegmentAsync(set, video, 0, CancellationToken.None);
        var run0 = await RunAtAsync(engine, fake, r => r.Work.Start == 0);
        await run0.WriteAsync(0);
        (await first).Dispose();
        run0.Complete();
        var ahead = await RunAtAsync(engine, fake, r => r.Work.Start == 1);
        ahead.Work.End.Should().BeGreaterThan(6);
        ahead.Work.Placement!.Remote.Should().BeTrue();

        // 30 s past the playhead: buffer-ahead. It is 25 s past where the encode-ahead is, so a chunk of its own makes it.
        var far = engine.GetSegmentAsync(set, video, 6, CancellationToken.None);
        var producer = await RunAtAsync(engine, fake, r => r.Work.Start == 6);
        producer.Work.Placement!.Remote.Should().BeTrue();
        await _hold.SettledAsync(far);
        Clock(engine, 10);
        fake.GivenUp.Should().BeEmpty("a request 30 s ahead is buffer-ahead: nobody needs the chunk now");
        producer.Cancelled.Should().BeFalse();

        engine.ReportProgress(set, 22, PlaybackClientState.Playing);                  // the viewer comes within 8 s of segment 6
        Ticks(engine);
        await GivenUpAsync(fake, producer, "then it fails over at once");
        fake.GivenUp.Should().ContainSingle("the encode-ahead behind the viewer is not needed now");
        var again = await RunAtAsync(engine, fake, r => r.Work.Start == 6, producer);
        again.Work.Placement!.NodeId.Should().NotBe(producer.Work.Placement!.NodeId);
        await again.WriteAsync(6);
        using (var answer = await far) answer.Outcome.Should().Be(SegmentWaitOutcome.Ready);
        again.Complete();
        await engine.CloseAsync(set);
    }

    [Fact]
    public async Task A_node_producing_at_its_expected_speed_is_never_given_up_while_a_viewer_waits_on_each_next_file()
    {
        // One long encode-ahead chunk after the first, so a single producer serves the whole minute.
        var (engine, fake, _) = NeedNowEngine("steady", c => TwoNodes(c, speed: 1), configure: o =>
        {
            o.LaterChunkSeconds     = 300;
            o.MaxInFlightPerSession = 2;
        });
        await using var __ = engine;
        var set = engine.Open(OpenRequestAt("ps_needs_now_steady"));
        var video = set.Video[0];
        var first = engine.GetSegmentAsync(set, video, 0, CancellationToken.None);
        var run0 = await RunAtAsync(engine, fake, r => r.Work.Start == 0);
        await _hold.SettledAsync(first);
        await StepAsync(engine, 5 / run0.Work.Placement!.ExpectedSpeed, first);
        await run0.WriteAsync(0);
        (await first).Dispose();
        var run = await RunAtAsync(engine, fake, r => r.Work.Start == 1);
        run0.Complete();
        var every = 5 / run.Work.Placement!.ExpectedSpeed;                            // its expected time per 5 s file

        var n = 1;
        for (var elapsed = 0.0; elapsed < 60 && n < 58; n++, elapsed += every)
        {
            engine.ReportProgress(set, 5.0 * n - 5, PlaybackClientState.Playing);     // one file left in the viewer's buffer
            var request = engine.GetSegmentAsync(set, video, n, CancellationToken.None);
            await _hold.SettledAsync(request);
            await StepAsync(engine, every, request);
            await run.WriteAsync(n);
            using (var answer = await request) answer.Outcome.Should().Be(SegmentWaitOutcome.Ready);
        }
        fake.GivenUp.Should().BeEmpty("a node that delivers each file in its expected time is never given up, however long a viewer waits on it");

        // The same node then goes silent with the viewer waiting: it is given up.
        engine.ReportProgress(set, 5.0 * n - 5, PlaybackClientState.Playing);
        var stuck = engine.GetSegmentAsync(set, video, n, CancellationToken.None);
        await _hold.SettledAsync(stuck);
        Clock(engine, Math.Max(2.5, 1.5 * every + 0.75) + 0.5);
        await GivenUpAsync(fake, run, "silent past 1.5 × its expected time + 0.75 s (at least 2.5 s)");
        await engine.CloseAsync(set);
    }

    [Fact]
    public async Task A_segment_body_read_longer_than_the_wait_is_delivery_and_the_wait_starts_again_when_the_read_ends()
    {
        var (engine, fake, _) = NeedNowEngine("body", c => TwoNodes(c), configure: o =>
        {
            o.LaterChunkSeconds     = 300;
            o.MaxInFlightPerSession = 2;
        });
        await using var __ = engine;
        var set = engine.Open(OpenRequestAt("ps_needs_now_body"));
        var video = set.Video[0];
        var first = engine.GetSegmentAsync(set, video, 0, CancellationToken.None);
        var run0 = await RunAtAsync(engine, fake, r => r.Work.Start == 0);
        await run0.WriteAsync(0);
        (await first).Dispose();
        var run = await RunAtAsync(engine, fake, r => r.Work.Start == 1);
        run0.Complete();
        var next = engine.GetSegmentAsync(set, video, 1, CancellationToken.None);
        await run.WriteAsync(1);
        (await next).Dispose();

        // Segment 2's body takes 5 s to read (a slow link) while the viewer waits for it: the node delivers all along.
        engine.ReportProgress(set, 5, PlaybackClientState.Playing);
        var waited = engine.GetSegmentAsync(set, video, 2, CancellationToken.None);
        await _hold.SettledAsync(waited);
        var reading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var body = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var write = run.Primary.WriteSegmentAsync(new SegmentWrite(2, 1000, new SplitSegmentInfo(2, 1000, 1, 0, 1, 0, true, 0, 0), async (stream, ct) =>
        {
            reading.TrySetResult();
            await body.Task.WaitAsync(ct);
            await stream.WriteAsync(new byte[1000], ct);
        }), run.Token).AsTask();
        await reading.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Clock(engine, 5);
        fake.GivenUp.Should().BeEmpty("a body being read is delivery, never silence");
        body.SetResult();
        await write;
        (await waited).Dispose();

        // The wait for the next file runs from the end of that read, not from its start.
        engine.ReportProgress(set, 10, PlaybackClientState.Playing);
        var after = engine.GetSegmentAsync(set, video, 3, CancellationToken.None);
        await _hold.SettledAsync(after);
        Clock(engine, 2);
        fake.GivenUp.Should().BeEmpty("2 s after the last file arrived, though 7 s after it began to arrive");
        Clock(engine, 1.5);
        await GivenUpAsync(fake, run, "3.5 s after the last file arrived");
        await engine.CloseAsync(set);
    }

    [Fact]
    public async Task With_nothing_else_to_make_it_a_silent_start_is_kept_and_answered_preparing_until_another_node_can_take_it()
    {
        var (engine, fake, cluster) = NeedNowEngine("only-node", c =>
        {
            c.LocalEnabled = false;
            c.AddNode("node-a", [Encoder(PlaybackEncoders.Libx264, speed: 10)]);
        });
        await using var __ = engine;
        var set = engine.Open(OpenRequestAt("ps_needs_now_only"));
        var video = set.Video[0];
        var request = engine.GetSegmentAsync(set, video, 0, CancellationToken.None);
        var frozen = await RunAtAsync(engine, fake, r => r.Work.Start == 0);
        await _hold.SettledAsync(request);
        await StepAsync(engine, 4, request);
        fake.GivenUp.Should().BeEmpty("nothing else can make it: given up, its requests would be answered no_encoder");
        await StepAsync(engine, 1, request);
        using (var answer = await request)
        {
            answer.Outcome.Should().NotBe(SegmentWaitOutcome.Ready);
            answer.Reason.Should().Be(CapacityReasons.Preparing, "its producer runs: preparing, never busy");
        }
        fake.GivenUp.Should().BeEmpty();
        frozen.Cancelled.Should().BeFalse();

        // A second node joins: the viewer's retry finds something that can take the work, and the silent start is given up at once.
        cluster.AddNode("node-b", [Encoder(PlaybackEncoders.Libx264, speed: 10)]);
        var retry = engine.GetSegmentAsync(set, video, 0, CancellationToken.None);
        await _hold.SettledAsync(retry);
        Ticks(engine);
        await GivenUpAsync(fake, frozen, "another node can take it now");
        var again = await RunAtAsync(engine, fake, r => r.Work.Start == 0, frozen);
        again.Work.Placement!.NodeId.Should().Be("node-b");
        await again.WriteAsync(0);
        using (var served = await retry) served.Outcome.Should().Be(SegmentWaitOutcome.Ready);
        again.Complete();
        await engine.CloseAsync(set);
    }

    [Fact]
    public async Task A_silent_node_chunk_is_given_up_when_this_hosts_one_slot_runs_the_sessions_encode_ahead_and_its_replacement_preempts_that()
    {
        var (engine, fake, cluster) = NeedNowEngine("preempt", _ => { }, localCap: 1);
        await using var __ = engine;
        var set = engine.Open(OpenRequestAt("ps_needs_now_preempt"));
        var video = set.Video[0];
        var first = engine.GetSegmentAsync(set, video, 0, CancellationToken.None);
        var run0 = await RunAtAsync(engine, fake, r => r.Work.Start == 0);
        await run0.WriteAsync(0);
        (await first).Dispose();
        run0.Complete();
        var ahead = await RunAtAsync(engine, fake, r => r.Work.Start == 1);
        (ahead.Work.Placement?.Remote ?? false).Should().BeFalse("this host's one slot runs the session's encode-ahead");

        // A node joins, then the viewer seeks to 50 s: its chunk can only go to the node.
        cluster.AddNode("node-a", [Encoder(PlaybackEncoders.Libx264, speed: 10)]);
        engine.Seek(set, 50);
        var request = engine.GetSegmentAsync(set, video, 10, CancellationToken.None);
        var frozen = await RunAtAsync(engine, fake, r => r.Work.Start == 10);
        frozen.Work.Placement!.NodeId.Should().Be("node-a");
        await _hold.SettledAsync(request);
        Clock(engine, 3);
        await GivenUpAsync(fake, frozen, "this host's slot can be had: the session's own encode-ahead gives way to what the viewer needs now");
        await EngineTestSupport.WaitUntilAsync(() => ahead.Cancelled, "the replacement preempts the encode-ahead");
        var again = await RunAtAsync(engine, fake, r => r.Work.Start == 10, frozen);
        (again.Work.Placement?.Remote ?? false).Should().BeFalse("made on this host");
        await again.WriteAsync(10);
        using (var served = await request) served.Outcome.Should().Be(SegmentWaitOutcome.Ready);
        again.Complete();
        await engine.CloseAsync(set);
    }

    [Fact]
    public async Task A_far_start_that_decodes_a_300_s_lead_on_its_node_is_not_given_up_before_the_lead_and_the_floor_have_passed()
    {
        var (engine, fake, _) = NeedNowEngine("lead", c => TwoNodes(c));
        await using var __ = engine;
        var options = NodeBound(fake, 10);
        var index = new KeyframeIndex { FileId = 1, Size = 1, Mtime = 1, Source = KeyframeIndexSource.PacketScan, Keyframes = [0, 600] };
        var plan = SegmentPlanner.Plan(index, 3700, SegmentPlanMode.Fixed, 24);
        var set = engine.Open(OpenRequestAt("ps_needs_now_lead", plan, start: 300));
        var n = plan.SegmentAt(300);
        var request = engine.GetSegmentAsync(set, set.Video[0], n, CancellationToken.None);
        var run = await RunAtAsync(engine, fake, r => r.Work.Start == n);
        run.Work.Placement!.Remote.Should().BeTrue();
        var lead = FfmpegPlaybackArgs.DecodeLead(run.Work.Plan, n);
        lead.Should().BeGreaterThan(290, "the node decodes from the keyframe at 0 s");
        var bound = RemoteChunkExecutor.StallBound(options, run.Work, run.Work.Placement!).TotalSeconds;
        await _hold.SettledAsync(request);

        Clock(engine, lead + 2.4);
        fake.GivenUp.Should().BeEmpty("its lead decodes at real time: nothing can be due before the lead and the floor");
        Clock(engine, bound - (lead + 2.4) + 0.5);
        await GivenUpAsync(fake, run, "past the node's own bound the chunk is given up while the viewer waits");
        await engine.CloseAsync(set);
    }

    [Fact]
    public async Task Time_before_the_work_is_sent_never_counts_so_a_start_held_3_s_before_its_dispatch_is_not_given_up_at_3_s()
    {
        var (engine, fake, _) = NeedNowEngine("dispatch", c => TwoNodes(c));
        await using var __ = engine;
        fake.HoldDispatch = true;
        var set = engine.Open(OpenRequestAt("ps_needs_now_dispatch"));
        var request = engine.GetSegmentAsync(set, set.Video[0], 0, CancellationToken.None);
        var run = await RunAtAsync(engine, fake, r => r.Work.Start == 0);
        await _hold.SettledAsync(request);

        Clock(engine, 3);
        fake.GivenUp.Should().BeEmpty("the 3 s went on this host's own preparation: the node has had nothing to answer yet");
        run.Dispatch();
        Clock(engine, 2.4);
        fake.GivenUp.Should().BeEmpty("2.4 s since the work was sent");
        Clock(engine, 0.35);
        await GivenUpAsync(fake, run, "2.75 s since the work was sent");
        await engine.CloseAsync(set);
    }

    [Fact]
    public async Task Of_four_chunks_of_one_session_on_a_silent_node_only_the_one_needed_now_is_given_up_and_its_replacement_is_not_held_by_the_sessions_budget()
    {
        var (engine, fake, cluster) = NeedNowEngine("four", c =>
        {
            c.LocalEnabled = false;
            c.AddNode("node-a", [Encoder(PlaybackEncoders.Libx264, speed: 10)], slots: 4);
        });
        await using var __ = engine;
        var set = engine.Open(OpenRequestAt("ps_needs_now_four"));
        var video = set.Video[0];
        var first = engine.GetSegmentAsync(set, video, 0, CancellationToken.None);
        var run0 = await RunAtAsync(engine, fake, r => r.Work.Start == 0);
        await run0.WriteAsync(0);
        (await first).Dispose();
        run0.Complete();
        // The scheduler marks a job running before it hands the job to the executor on the thread pool: its count of four can come
        // before the fourth encode-ahead run exists.
        await fake.WhenStartedAsync(r => r.Work.Start > 0, 4);
        await EngineTestSupport.WaitUntilAsync(() => engine.GetMetrics().Jobs.Count(j => j.Status == "running" && j.NodeId == "node-a") == 4,
                                               "four encode-ahead chunks of the session run on the node: its whole in-flight budget");
        var running = fake.Runs.Where(r => r.Work.Start > 0 && !r.Outcome.IsCompleted).ToList();
        running.Should().HaveCount(4);
        var near = running.Single(r => r.Work.Start == 1);

        cluster.AddNode("node-b", [Encoder(PlaybackEncoders.Libx264, speed: 10)], slots: 4);
        var request = engine.GetSegmentAsync(set, video, 1, CancellationToken.None);
        await _hold.SettledAsync(request);
        Clock(engine, 3);
        await GivenUpAsync(fake, near, "the viewer needs its next file now");
        var again = await RunAtAsync(engine, fake, r => r.Work.Start == 1, near);
        again.Work.Placement!.NodeId.Should().Be("node-b", "made on the other node although the session's budget was all in flight");
        fake.GivenUp.Should().ContainSingle("the other three are not needed now: the node's own bounds still apply to them");
        running.Where(r => r != near).Should().OnlyContain(r => !r.Cancelled);
        await again.WriteAsync(1);
        using (var served = await request) served.Outcome.Should().Be(SegmentWaitOutcome.Ready);
        again.Complete();
        await engine.CloseAsync(set);
    }

    [Fact]
    public async Task A_segment_is_made_elsewhere_after_a_silent_node_at_most_three_times()
    {
        var (engine, fake, _) = NeedNowEngine("retries", c =>
        {
            c.LocalEnabled = false;
            foreach (var id in new[] { "node-a", "node-b", "node-c", "node-d", "node-e" }) c.AddNode(id, [Encoder(PlaybackEncoders.Libx264, speed: 10)]);
        });
        await using var __ = engine;
        var set = engine.Open(OpenRequestAt("ps_needs_now_retries"));
        var request = engine.GetSegmentAsync(set, set.Video[0], 0, CancellationToken.None);
        var run = await RunAtAsync(engine, fake, r => r.Work.Start == 0);
        await _hold.SettledAsync(request);
        var seen = new List<FakeRun> { run };
        for (var i = 1; i <= 3; i++)
        {
            Clock(engine, 3);
            await GivenUpAsync(fake, run, $"give-up {i} of the same segment");
            run = await RunAtAsync(engine, fake, r => r.Work.Start == 0, [.. seen]);
            seen.Add(run);
        }

        Clock(engine, 10);
        fake.GivenUp.Should().HaveCount(3, "a fourth would pass the three times a segment is made elsewhere at once: the node's own bounds end it");
        run.Cancelled.Should().BeFalse();
        await engine.CloseAsync(set);
    }

    private static PlaybackStreamSetRequest RungRequestFor(string owner, int fileId, VideoTranscodeSpec rung, string variant = "360") => new()
    {
        OwnerId = owner, Input = EngineTestSupport.Input(fileId), Plan = EngineTestSupport.CopyPlan(), FfmpegSignature = "ffmpeg test",
        Video = [new VideoRenditionRequest(variant, Transcode: rung, Open: true)],
    };

    private static async Task<FakeRun?> TryNextAsync(FakeChunkExecutor fake, TimeSpan timeout)
    {
        try { return await fake.NextAsync(timeout); }
        catch (OperationCanceledException) { return null; }
    }

    /// <summary> Runs started until one of <paramref name="key"/> does (null after <paramref name="timeout"/>). </summary>
    private static async Task<FakeRun?> FirstOfAsync(FakeChunkExecutor fake, string key, TimeSpan timeout)
    {
        var clock = Stopwatch.StartNew();
        while (clock.Elapsed < timeout)
            if (await TryNextAsync(fake, TimeSpan.FromMilliseconds(250)) is { } run && run.Work.Primary.Key == key) return run;
        return null;
    }

    /******************************************************************
     *  The start gate is placement's, not a cluster-wide count
     ******************************************************************/

    // Placement in the scheduler: placement is asked for every queued chunk (a cooling node's running chunks never freeze an idle
    // ready node), preemption takes only work whose slot the waiting rung could use, a rung no encoder can make is answered at once
    // (no_encoder), master-side media jobs yield to this host's load only, and each segment names its producer.
    [Fact]
    public async Task Running_chunks_of_a_cooling_node_never_keep_an_idle_ready_node_unused()
    {
        // node-a (2 slots) runs two of A's chunks; a NodeFailed lesson cools it while both still run; node-b (1 slot) joins idle.
        // The scheduler compared every running chunk (2) with slots that leave node-a out (1): placement was never asked and B's
        // first segment waited the whole segment wait. Placement decides now: B runs on node-b, and nothing on node-a is stopped
        // for it (a cooling node's slot is no use to B).
        var (engine, fake, cluster) = Engine("start-gate", c =>
        {
            c.LocalEnabled = false;
            c.AddNode("node-a", [Encoder(PlaybackEncoders.Libx264, speed: 10)], slots: 2);
        });
        await using var _e = engine;
        var a = engine.Open(RungRequestFor("ps_start_gate_a", 1, EngineTestSupport.Rung()));
        var pa = engine.GetSegmentAsync(a, a.Video[0], 0, CancellationToken.None);
        var a0 = await fake.NextAsync();
        await a0.WriteAsync(0);
        (await pa).Dispose();
        var a1 = await fake.NextAsync();
        (a0.Work.Placement!.NodeId, a1.Work.Placement!.NodeId).Should().Be(("node-a", "node-a"));
        await EngineTestSupport.WaitUntilAsync(() => engine.GetMetrics().QueuedJobs > 0, "A's further encode-ahead waits");

        cluster.Placement.Report(a1.Work.Placement!, RemoteChunkVerdict.NodeFailed);
        cluster.Placement.CoolingDown("node-a").Should().BeTrue();
        cluster.AddNode("node-b", [Encoder(PlaybackEncoders.Libx264, speed: 10)], slots: 1);

        var b = engine.Open(RungRequestFor("ps_start_gate_b", 2, EngineTestSupport.Rung()));
        var pb = engine.GetSegmentAsync(b, b.Video[0], 0, CancellationToken.None);
        var mine = await FirstOfAsync(fake, b.Video[0].Key, TimeSpan.FromSeconds(4));
        mine.Should().NotBeNull("B's first chunk is placed on the idle ready node, not held behind the cooling node's chunks");
        mine!.Work.Placement!.NodeId.Should().Be("node-b");
        await mine.WriteAsync(0);
        using (var result = await pb) result.Outcome.Should().Be(SegmentWaitOutcome.Ready);
        a1.Cancelled.Should().BeFalse("stopping work on the cooling node frees nothing B could use (a0 wrote its only segment: done)");
        await engine.CloseAsync(a);
        await engine.CloseAsync(b);
    }

    /******************************************************************
     *  Device-aware preemption
     ******************************************************************/

    [Fact]
    public async Task An_urgent_request_preempts_the_chunk_whose_device_its_rung_can_use_and_runs_there()
    {
        // node-h makes HEVC only, node-s libx264 only (1 slot each). C's HEVC encode-ahead runs on node-h, A's far-ahead H.264
        // encode-ahead on node-s; B asks for its first HEVC segment. The victim was A's (latest deadline) — twice — which B can never
        // use, and B timed out. Now only C's chunk qualifies: it is stopped and B runs on node-h.
        var (engine, fake, cluster) = Engine("preemption", c =>
        {
            c.LocalEnabled = false;
            c.AddNode("node-h", [Encoder(PlaybackEncoders.VideoToolboxHevc, speed: 10)], slots: 1);
            c.AddNode("node-s", [Encoder(PlaybackEncoders.Libx264, speed: 10)], slots: 1);
        });
        await using var _e = engine;
        var hevc = Rung1080(PlaybackEncoders.VideoToolboxHevc);

        var cset = engine.Open(RungRequestFor("ps_preempt_c", 3, hevc, "1080"));
        var pc = engine.GetSegmentAsync(cset, cset.Video[0], 0, CancellationToken.None);
        var c0 = await fake.NextAsync();
        c0.Work.Placement!.NodeId.Should().Be("node-h");
        await c0.WriteAsync(0);
        (await pc).Dispose();
        c0.Complete();
        var c1 = await fake.NextAsync();
        (c1.Work.Primary.Key, c1.Work.Placement!.NodeId).Should().Be((cset.Video[0].Key, "node-h"));

        var aset = engine.Open(RungRequestFor("ps_preempt_a", 1, EngineTestSupport.Rung()));
        var pa = engine.GetSegmentAsync(aset, aset.Video[0], 0, CancellationToken.None);
        FakeRun? far = null;
        for (var guard = 0; guard < 20 && far == null; guard++)
        {
            var run = await fake.NextAsync();
            run.Work.Primary.Key.Should().Be(aset.Video[0].Key);
            run.Work.Placement!.NodeId.Should().Be("node-s");
            if (run.Work.Start >= 10) { far = run; break; }
            for (var n = run.Work.Start; n < run.Work.End; n++) await run.WriteAsync(n);
            if (run.Work.Start == 0) (await pa).Dispose();
            run.Complete();
        }
        far.Should().NotBeNull();
        var baseline = engine.GetMetrics().Counters.Preempted;

        var bset = engine.Open(RungRequestFor("ps_preempt_b", 2, hevc, "1080"));
        var pb = engine.GetSegmentAsync(bset, bset.Video[0], 0, CancellationToken.None);
        var mine = await FirstOfAsync(fake, bset.Video[0].Key, TimeSpan.FromSeconds(4));
        mine.Should().NotBeNull("B's first chunk runs once the useful victim stopped");
        mine!.Work.Placement!.NodeId.Should().Be("node-h");
        c1.Cancelled.Should().BeTrue("the HEVC chunk on node-h is the one whose slot B can use");
        far!.Cancelled.Should().BeFalse("the libx264 chunk on node-s frees nothing for an HEVC rung");
        engine.GetMetrics().Counters.Preempted.Should().Be(baseline + 1);
        await mine.WriteAsync(0);
        using (var result = await pb) result.Outcome.Should().Be(SegmentWaitOutcome.Ready);
        await engine.CloseAsync(aset);
        await engine.CloseAsync(bset);
        await engine.CloseAsync(cset);
    }

    /******************************************************************
     *  No encoder at all → answered at once, reason no_encoder
     ******************************************************************/

    [Fact]
    public async Task A_rung_no_encoder_can_make_is_answered_at_once_with_no_encoder_and_runs_when_a_producer_is_back()
    {
        // Only a libx264 node is online and this host does not encode: an HEVC rung has no producer. Its request was held for the
        // whole segment wait, then a generic 503 — for ever. It is answered after the 1 s grace now, naming the cause.
        var (engine, fake, cluster) = Engine("no-encoder", c =>
        {
            c.LocalEnabled = false;
            c.AddNode("node-s", [Encoder(PlaybackEncoders.Libx264, speed: 10)], slots: 1);
        });
        await using var _e = engine;
        var set = engine.Open(RungRequestFor("ps_no_encoder", 5, Rung1080(PlaybackEncoders.VideoToolboxHevc), "1080"));
        using (var result = await engine.GetSegmentAsync(set, set.Video[0], 0, CancellationToken.None))
        {
            result.Outcome.Should().Be(SegmentWaitOutcome.Failed, "not a Timeout after the whole segment wait");
            result.Reason.Should().Be(CapacityReasons.NoEncoder);
        }
        using (var again = await engine.GetSegmentAsync(set, set.Video[0], 0, CancellationToken.None))
        {
            again.Outcome.Should().Be(SegmentWaitOutcome.Failed, "repeated requests are answered at once while no producer exists");
            again.Reason.Should().Be(CapacityReasons.NoEncoder);
        }
        engine.GetMetrics().Counters.NoEncoderFastFails.Should().BeGreaterThan(0);
        fake.Runs.Should().BeEmpty();

        // A VideoToolbox node comes online: the chunk still queued starts on it, and requests wait for it again.
        cluster.AddNode("node-h", [Encoder(PlaybackEncoders.VideoToolboxHevc, speed: 10)], slots: 1);
        var run = await fake.NextAsync();
        run.Work.Placement!.NodeId.Should().Be("node-h");
        var pending = engine.GetSegmentAsync(set, set.Video[0], 0, CancellationToken.None);
        await run.WriteAsync(0);
        using (var served = await pending) served.Outcome.Should().Be(SegmentWaitOutcome.Ready);
        await engine.CloseAsync(set);
    }

    [Fact]
    public async Task While_a_node_self_tests_an_encoder_of_the_rungs_family_the_request_waits_instead_of_answering_no_encoder()
    {
        var (engine, _, cluster) = Engine("no-encoder-testing", c =>
        {
            c.LocalEnabled = false;
            c.AddNode("node-h", [Encoder(PlaybackEncoders.VideoToolboxHevc, speed: 10)], slots: 1, tweak: a => a.State = NodePlaybackStates.Testing);
        });
        await using var _e = engine;
        var hevc = Rung1080(PlaybackEncoders.VideoToolboxHevc);
        cluster.Placement.ProducerPending(Open(hevc)).Should().BeTrue("node-h will be ready in a moment");
        cluster.Placement.ProducerPending(Open(EngineTestSupport.Rung())).Should().BeFalse("no node tests an H.264 encoder");
        var set = engine.Open(RungRequestFor("ps_no_encoder_testing", 6, hevc, "1080"));
        using var result = await engine.GetSegmentAsync(set, set.Video[0], 0, CancellationToken.None);
        result.Outcome.Should().Be(SegmentWaitOutcome.Timeout, "a producer may appear: the usual wait, never no_encoder");
        result.Reason.Should().Be(CapacityReasons.Busy);
        engine.GetMetrics().Counters.NoEncoderFastFails.Should().Be(0);
        await engine.CloseAsync(set);
    }

    [Fact]
    public async Task A_full_cluster_is_asked_once_per_rung_per_tick_not_once_per_queued_chunk()
    {
        // With the start gate, placement must not be asked for every queued chunk on every tick while every device is full: each
        // call walks the producers and scans the slot ledger, so the scheduler lock's hold would grow with queued chunks × producers ×
        // ledger rows (100 sessions / 24 nodes: 5.4–9.2 ms per tick, against 1.6). One node with one slot runs the
        // first session's chunk; twelve more sessions of the same rung queue theirs. Each tick asks placement about once.
        var (engine, fake, cluster) = Engine("full-cluster", c =>
        {
            c.LocalEnabled = false;
            c.AddNode("node-a", [Encoder(PlaybackEncoders.Libx264, speed: 10)], slots: 1);
        });
        await using var _e = engine;
        var rung = EngineTestSupport.Rung();
        var sets = Enumerable.Range(0, 13).Select(i => engine.Open(RungRequestFor($"ps_engr3_{i}", 40 + i, rung))).ToList();
        var waits = sets.Select(set => engine.GetSegmentAsync(set, set.Video[0], 0, CancellationToken.None)).ToList();
        (await fake.NextAsync()).Work.Placement!.NodeId.Should().Be("node-a");
        await EngineTestSupport.WaitUntilAsync(() => engine.GetMetrics().QueuedJobs >= 12, "the other twelve first chunks queue behind the one slot");

        var ticks = engine.GetMetrics().Counters.Ticks;
        var calls = cluster.Placement.TryPlaceCalls;
        await EngineTestSupport.WaitUntilAsync(() => engine.GetMetrics().Counters.Ticks >= ticks + 10, "ten more ticks");
        var perTick = (cluster.Placement.TryPlaceCalls - calls) / (double)(engine.GetMetrics().Counters.Ticks - ticks);
        perTick.Should().BeLessThanOrEqualTo(1.5, "one rung, the cluster full: placement is asked once per tick (twelve queued chunks)");
        fake.Runs.Should().HaveCount(1, "nothing else could start");
        foreach (var set in sets) await engine.CloseAsync(set);
        foreach (var wait in waits) (await wait).Dispose();
    }

    /******************************************************************
     *  Master-side media jobs yield to this host's load only
     ******************************************************************/

    [Fact]
    public async Task Chunks_queued_or_running_on_nodes_put_no_pressure_on_the_masters_media_jobs()
    {
        // Local encoding off, one node with one slot: A's chunk runs there and more of A's encode-ahead waits. Cluster-wide that is
        // "a chunk queued", which parked the master's previews, trickplay and resume frames; this host encodes nothing.
        var (engine, fake, cluster) = Engine("media-jobs", c =>
        {
            c.LocalEnabled = false;
            c.AddNode("node-a", [Encoder(PlaybackEncoders.Libx264, speed: 10)], slots: 1);
        });
        await using var _e = engine;
        var set = engine.Open(RungRequestFor("ps_media_jobs", 8, EngineTestSupport.Rung()));
        var pending = engine.GetSegmentAsync(set, set.Video[0], 0, CancellationToken.None);
        var run = await fake.NextAsync();
        await run.WriteAsync(0);
        (await pending).Dispose();
        run.Complete();
        var next = await fake.NextAsync();
        next.Work.Placement!.NodeId.Should().Be("node-a");
        await EngineTestSupport.WaitUntilAsync(() => engine.GetAdmission().QueuedTranscodes > 0, "more encode-ahead waits for the node");
        var admission = engine.GetAdmission();
        (admission.LocalTranscodeSlots, admission.LocalRunningTranscodes, admission.LocalQueuedTranscodes).Should().Be((0, 0, 0));
        Snacks.MediaServer.Playback.Extras.MediaJobService.LocalPressure(admission).Should().BeFalse("this host's encoders are idle");

        // Local encoding on: this host's own slots count again.
        cluster.LocalEnabled = true;
        await EngineTestSupport.WaitUntilAsync(() => engine.GetAdmission().LocalRunningTranscodes > 0, "this host takes encode-ahead too");
        admission = engine.GetAdmission();
        admission.LocalTranscodeSlots.Should().Be(2);
        Snacks.MediaServer.Playback.Extras.MediaJobService.LocalPressure(admission)
              .Should().Be(admission.LocalQueuedTranscodes > 0 || admission.LocalRunningTranscodes >= 2);
        await engine.CloseAsync(set);
    }

    /******************************************************************
     *  The producer label
     ******************************************************************/

    [Fact]
    public async Task A_segment_names_the_opaque_label_of_the_node_that_produced_it()
    {
        var (engine, fake, _) = Engine("producer-label", c =>
        {
            c.LocalEnabled = false;
            c.AddNode("zulu-node", [Encoder(PlaybackEncoders.Libx264, speed: 10)], slots: 1);
        });
        await using var _e = engine;
        var set = engine.Open(RungRequestFor("ps_producer_label", 7, EngineTestSupport.Rung()));
        var pending = engine.GetSegmentAsync(set, set.Video[0], 0, CancellationToken.None);
        var run = await fake.NextAsync();
        var label = ClusterPlaybackProtocol.NodeLabel("zulu-node");
        run.Work.Placement!.Label.Should().Be(label);
        label.Should().MatchRegex("^node-[0-9a-f]{8}$").And.NotContain("zulu", "never the node's id or host name");
        await run.WriteAsync(0);
        using (var segment = await pending)
        {
            segment.Outcome.Should().Be(SegmentWaitOutcome.Ready);
            segment.Producer.Should().Be(label);
        }
        using (var again = await engine.GetSegmentAsync(set, set.Video[0], 0, CancellationToken.None)) again.Producer.Should().Be(label, "served from the cache too");
        await engine.CloseAsync(set);
    }
}

/// <summary>
///     Open rungs: their key names the declared output only, a node's init must declare it, and the segment → producer-init map
///     survives a restart (a segment without a line, or whose init is gone, is produced again). Synthetic inits; no ffmpeg.
/// </summary>
public sealed class OpenRungTests : IDisposable
{
    private readonly string _work = Directory.CreateTempSubdirectory("snacks-open-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_work, recursive: true); } catch { /* best effort */ }
    }

    /// <summary> A real 64×36 libx264 init, and the same with another compressor name (a second producer's init). </summary>
    private static readonly byte[] InitA = Convert.FromBase64String(
        "AAAAHGZ0eXBpc281AAACAGlzbzVpc282bXA0MQAAAsFtb292AAAAbG12aGQAAAAAAAAAAAAAAAAAAAPoAAAAAAABAAABAAAAAAAAAAAAAAAAAQAAAAAAAAAA" +
        "AAAAAAAAAAEAAAAAAAAAAAAAAAAAAEAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAACAAAB6HRyYWsAAABcdGtoZAAAAAMAAAAAAAAAAAAAAAEAAAAA" +
        "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAQAAAAAAAAAAAAAAAAAAAAEAAAAAAAAAAAAAAAAAAEAAAAAAQAAAACQAAAAAAYRtZGlhAAAAIG1kaGQAAAAAAAAAAAAA" +
        "AAAAADAAAAAAAFXEAAAAAAAtaGRscgAAAAAAAAAAdmlkZQAAAAAAAAAAAAAAAFZpZGVvSGFuZGxlcgAAAAEvbWluZgAAABR2bWhkAAAAAQAAAAAAAAAAAAAA" +
        "JGRpbmYAAAAcZHJlZgAAAAAAAAABAAAADHVybCAAAAABAAAA73N0YmwAAACjc3RzZAAAAAAAAAABAAAAk2F2YzEAAAAAAAAAAQAAAAAAAAAAAAAAAAAAAAAA" +
        "QAAkAEgAAABIAAAAAAAAAAEMTGF2YyBsaWJ4MjY0AAAAAAAAAAAAAAAAAAAAAAAAAAAY//8AAAAtYXZjQwFCwAr/4QAWZ0LACtoR/nwEQAAAAwBAAAAMA8SJ" +
        "qAEABGjOD8gAAAAQcGFzcAAAAAEAAAABAAAAEHN0dHMAAAAAAAAAAAAAABBzdHNjAAAAAAAAAAAAAAAUc3RzegAAAAAAAAAAAAAAAAAAABBzdGNvAAAAAAAA" +
        "AAAAAAAobXZleAAAACB0cmV4AAAAAAAAAAEAAAABAAAAAAAAAAAAAAAAAAAAPXVkdGEAAAA1bWV0YQAAAAAAAAAhaGRscgAAAAAAAAAAbWRpcmFwcGwAAAAA" +
        "AAAAAAAAAAAIaWxzdA==");

    private static readonly byte[] InitB = Other(InitA);

    private static byte[] Other(byte[] init)
    {
        var copy = init.ToArray();
        var at = System.Text.Encoding.ASCII.GetString(copy).IndexOf("Lavc libx264", StringComparison.Ordinal);
        copy[at + 5] = (byte)'L';                                  // "Lavc Libx264": the same decoder config, other bytes
        return copy;
    }

    [Fact]
    public void An_open_key_names_the_declared_output_and_never_the_encoder_or_the_build()
    {
        var input = EngineTestSupport.Input(7);
        var plan = EngineTestSupport.CopyPlan();
        var vt = PlacementCluster.Rung1080();
        var x264 = vt with { Encoder = PlaybackEncoders.Libx264 };
        RenditionKeys.OpenVideo(input.Version, plan, vt).Should().Be(RenditionKeys.OpenVideo(input.Version, plan, x264), "any producer may write it");
        RenditionDescriptor.ForTranscode(input, plan, vt, "ffmpeg A", open: true).Key.Should().Be(RenditionDescriptor.ForTranscode(input, plan, x264, "ffmpeg B", open: true).Key);
        RenditionDescriptor.ForTranscode(input, plan, vt, "ffmpeg A").Key.Should().NotBe(RenditionDescriptor.ForTranscode(input, plan, vt, "ffmpeg A", open: true).Key,
                                                                                         "the pinned key is a different family");
        RenditionDescriptor.ForTranscode(input, plan, vt, "ffmpeg A").Key.Should().Be(RenditionKeys.Video(input.Version, plan, vt, "ffmpeg A"), "the pinned key is unchanged");
        foreach (var other in new[]
                 {
                     vt with { Bitrate = vt.Bitrate + 1000 }, vt with { Width = 1280, Height = 720 }, vt with { Level = "4.1" }, vt with { ToneMapper = ToneMapper.Zscale },
                     vt with { ToneMapper = ToneMapper.VideoToolbox }, vt with { Deinterlace = true }, vt with { FrameDecimation = 2 }, vt with { ColorPrimaries = "smpte170m" },
                     vt with { BurnIn = new BurnInSubtitle { Id = "e3", StreamIndex = 3 } }, vt with { Encoder = PlaybackEncoders.VideoToolboxHevc },
                 })
            RenditionKeys.OpenVideo(input.Version, plan, other).Should().NotBe(RenditionKeys.OpenVideo(input.Version, plan, vt), "the declared spec changed: " + other.DeclaredCanonical);
        vt.DeclaredCanonical.Should().NotContain("videotoolbox").And.NotContain("bf0").And.Contain("|L4.0|").And.Contain("|gv" + VideoTranscodeSpec.GraphVersion);
        var descriptor = RenditionDescriptor.ForTranscode(input, plan, vt, "ffmpeg A", open: true);
        descriptor.IsOpen.Should().BeTrue();
        descriptor.PerSegmentInit.Should().BeTrue("an open rung is always per-segment-init");
        var executed = descriptor.ExecutedBy(PlaybackEncoders.Libx264);
        executed.Key.Should().Be(descriptor.Key);
        executed.Transcode!.Encoder.Should().Be(PlaybackEncoders.Libx264);
        executed.Transcode.BFrames.Should().Be(3);
        FluentActions.Invoking(() => descriptor.ExecutedBy(PlaybackEncoders.VideoToolboxHevc)).Should().Throw<InvalidOperationException>("another codec family");
        FluentActions.Invoking(() => RenditionDescriptor.ForTranscode(input, plan, vt, "ffmpeg A").ExecutedBy(PlaybackEncoders.Libx264))
                     .Should().Throw<InvalidOperationException>("a pinned rung's key names its encoder");
    }

    [Fact]
    public void A_nodes_init_must_declare_the_open_rungs_codec_profile_level_and_size()
    {
        var info = Fmp4InitParser.Parse(InitA);                   // avc1.42c00a: Constrained Baseline 1.0, 64×36
        var rung = new VideoTranscodeSpec { Encoder = PlaybackEncoders.Libx264, Width = 64, Height = 36, Bitrate = 100_000, Level = "1.0" };
        info.Track.Codec.Should().StartWith("avc1.42");
        PlaybackScheduler.DeclaresRung(info, rung).Should().BeFalse("the rung declares High (avc1.64…)");
        var baseline = info with { Tracks = [info.Track with { Codec = "avc1.64000a" }] };
        PlaybackScheduler.DeclaresRung(baseline, rung).Should().BeTrue("profile 64 and level 0a, whatever the constraint flags");
        PlaybackScheduler.DeclaresRung(info with { Tracks = [info.Track with { Codec = "avc1.64400a" }] }, rung).Should().BeTrue("constraint flags differ between encoders");
        PlaybackScheduler.DeclaresRung(info with { Tracks = [info.Track with { Codec = "avc1.64000b" }] }, rung).Should().BeFalse("another level");
        PlaybackScheduler.DeclaresRung(baseline, rung with { Width = 66 }).Should().BeFalse("another size");
        PlaybackScheduler.DeclaresRung(info with { Tracks = [info.Track with { Codec = "hvc1.1.6.L30.B0" }] }, rung).Should().BeFalse("another codec");
        var hevc = new VideoTranscodeSpec { Encoder = PlaybackEncoders.VideoToolboxHevc, Width = 64, Height = 36, Bitrate = 100_000, Level = "1.0" };
        PlaybackScheduler.DeclaresRung(info with { Tracks = [info.Track with { Codec = "hvc1.1.6.L30.90", FourCc = "hvc1" }] }, hevc).Should().BeTrue();
        PlaybackScheduler.DeclaresRung(info with { Tracks = [info.Track with { Codec = "hvc1.1.6.L93.90" }] }, hevc).Should().BeFalse("another level");
    }

    private static PlaybackStreamSetRequest Request(string owner) => new()
    {
        OwnerId = owner, Input = EngineTestSupport.Input(9), Plan = EngineTestSupport.CopyPlan(), FfmpegSignature = "ffmpeg test",
        Video = [new VideoRenditionRequest("360", Transcode: EngineTestSupport.Rung(), Open: true)],
    };

    [Fact]
    public async Task Each_segments_producer_init_survives_a_restart_and_a_segment_without_its_line_or_init_is_produced_again()
    {
        var cache = Path.Combine(_work, "cache");
        string key, directory;
        var fake = new FakeChunkExecutor();
        await using (var engine = EngineTestSupport.Engine(fake, cache, transcodeSlots: 2, configure: o => o.WindowAheadSeconds = 120))
        {
            var set = engine.Open(Request("ps_one"));
            var video = set.Video[0];
            key = video.Key;
            directory = engine.Cache.RenditionDirectory(key);
            var first  = engine.GetSegmentAsync(set, video, 0, CancellationToken.None);
            var second = engine.GetSegmentAsync(set, video, 6, CancellationToken.None);
            var started = new[] { await fake.NextAsync(), await fake.NextAsync() };
            var a = started.Single(r => r.Work.Start == 0);        // the two first chunks start in either order
            var b = started.Single(r => r.Work.Start == 6);
            await a.Primary.WriteInitAsync(InitA, Fmp4InitParser.Parse(InitA), CancellationToken.None);
            await a.WriteAsync(a.Work.Start);
            await b.Primary.WriteInitAsync(InitB, Fmp4InitParser.Parse(InitB), CancellationToken.None);
            await b.WriteAsync(b.Work.Start);
            (await first).Dispose();
            (await second).Dispose();
            a.Complete();
            b.Complete();
            await engine.CloseAsync(set);
        }
        var log = File.ReadAllLines(Path.Combine(directory, ProducerInitLog.FileName));
        log.Should().Equal($"0 {PlaybackScheduler.ContentHash(InitA)}", $"6 {PlaybackScheduler.ContentHash(InitB)}");

        // A segment renamed into place whose line never made it (a crash between the two), and one whose init went away.
        File.WriteAllBytes(Path.Combine(directory, "12.m4s"), new byte[100]);
        File.WriteAllBytes(Path.Combine(directory, "18.m4s"), new byte[100]);
        File.AppendAllText(Path.Combine(directory, ProducerInitLog.FileName), "18 0123456789abcdef\n");

        var after = new FakeChunkExecutor();
        await using (var engine = EngineTestSupport.Engine(after, cache, transcodeSlots: 2))
        {
            var set = engine.Open(Request("ps_two"));
            var video = set.Video[0];
            video.Key.Should().Be(key);
            engine.StateOf(set, video, 0).Should().Be(SegmentState.Ready);
            engine.StateOf(set, video, 6).Should().Be(SegmentState.Ready);
            engine.StateOf(set, video, 12).Should().Be(SegmentState.Missing, "no line: produced again, never served with a guessed init");
            engine.StateOf(set, video, 18).Should().Be(SegmentState.Missing, "its producer's init is not cached");
            using (var init0 = await engine.GetSegmentInitAsync(set, video, 0, CancellationToken.None))
                await ReadAsync(init0).ContinueWith(t => t.Result.Should().Equal(InitA));
            using (var init6 = await engine.GetSegmentInitAsync(set, video, 6, CancellationToken.None))
                await ReadAsync(init6).ContinueWith(t => t.Result.Should().Equal(InitB, "segment 6's own producer init after the restart"));
            await engine.CloseAsync(set);
        }
    }

    private static async Task<byte[]> ReadAsync(PlaybackFileResult result)
    {
        result.Outcome.Should().Be(SegmentWaitOutcome.Ready);
        using var buffer = new MemoryStream();
        await result.Stream!.CopyToAsync(buffer);
        return buffer.ToArray();
    }

    [Fact]
    public async Task An_emptied_rendition_directory_goes_with_its_producer_log()
    {
        var cache = Path.Combine(_work, "evict");
        var fake = new FakeChunkExecutor();
        await using var engine = EngineTestSupport.Engine(fake, cache, transcodeSlots: 1, cacheMaxBytes: 1);
        var set = engine.Open(Request("ps_evict"));
        var video = set.Video[0];
        var directory = engine.Cache.RenditionDirectory(video.Key);
        var pending = engine.GetSegmentAsync(set, video, 0, CancellationToken.None);
        var run = await fake.NextAsync();
        await run.Primary.WriteInitAsync(InitA, Fmp4InitParser.Parse(InitA), CancellationToken.None);
        await run.WriteAsync(0);
        (await pending).Dispose();
        run.Complete();
        File.Exists(Path.Combine(directory, ProducerInitLog.FileName)).Should().BeTrue();
        await engine.CloseAsync(set);
        await EngineTestSupport.WaitUntilAsync(() => engine.GetMetrics().Renditions == 0, "the closed rendition left the registry (nothing pins it)");
        await EngineTestSupport.WaitUntilAsync(() => { engine.TrimCache(); return !Directory.Exists(directory); },
            "nothing of the rendition is left, its producer log included: " + Entries(directory));
    }

    /// <summary> The entries of <paramref name="directory"/> for a failure message ("" once it is gone, also mid-listing: the cache trims concurrently). </summary>
    private static string Entries(string directory)
    {
        try { return Directory.Exists(directory) ? string.Join(",", Directory.EnumerateFileSystemEntries(directory).Select(Path.GetFileName)) : ""; }
        catch (DirectoryNotFoundException) { return ""; }
    }
    /******************************************************************
     *  Tombstones: a segment produced again by another producer
     ******************************************************************/

    /// <summary> Produces segment <paramref name="n"/> of <paramref name="owner"/>'s open rung with <paramref name="init"/> on a fresh engine over <paramref name="cache"/>. </summary>
    private static async Task<string> ProduceAsync(string cache, string owner, int n, byte[] init, Func<string, int, bool>? failAppend = null)
    {
        var fake = new FakeChunkExecutor();
        await using var engine = EngineTestSupport.Engine(fake, cache, transcodeSlots: 1, configure: o => o.WindowAheadSeconds = 1);
        var set = engine.Open(Request(owner));
        var video = set.Video[0];
        var directory = engine.Cache.RenditionDirectory(video.Key);
        ProducerInitLog.FailAppend = failAppend;
        try
        {
            var pending = engine.GetSegmentAsync(set, video, n, CancellationToken.None);
            var run = await fake.NextAsync();
            run.Work.Start.Should().Be(n);
            await run.Primary.WriteInitAsync(init, Fmp4InitParser.Parse(init), CancellationToken.None);
            await run.WriteAsync(n);
            (await pending).Dispose();
            run.Complete();
            await engine.CloseAsync(set);
        }
        finally
        {
            ProducerInitLog.FailAppend = null;
        }
        return directory;
    }

    /// <summary>
    ///     Opens <paramref name="owner"/>'s rung on a fresh engine over <paramref name="cache"/> (a restart) and reports what it made of
    ///     segment <paramref name="n"/>: ready (with its init's content hash), or produced again. <c>Open</c> wakes the scheduler, whose
    ///     first pass claims a missing segment at the playhead at once, so a <c>StateOf</c> read right after <c>Open</c> sees Missing
    ///     or Claimed depending on which thread gets there first (Claimed when a test runs alone — its first <c>StateOf</c> call is
    ///     still being compiled — Missing in the class run). "Produced again" is therefore read from the real signal: the run the
    ///     engine starts at <paramref name="n"/> (only the playhead's segment, 0 here, is claimed at once).
    /// </summary>
    private static async Task<(bool ProducedAgain, string? Init)> RestartAsync(string cache, string owner, int n)
    {
        var fake = new FakeChunkExecutor();
        await using var engine = EngineTestSupport.Engine(fake, cache, transcodeSlots: 1, configure: o => o.WindowAheadSeconds = 1);
        var set = engine.Open(Request(owner));
        var video = set.Video[0];
        string? init = null;
        var producedAgain = engine.StateOf(set, video, n) != SegmentState.Ready;    // a ready segment never turns back
        if (producedAgain)
        {
            var run = await fake.NextAsync(TimeSpan.FromSeconds(30));
            run.Work.Start.Should().Be(n, "the restarted engine produces the segment again");
        }
        else
        {
            using var file = await engine.GetSegmentInitAsync(set, video, n, CancellationToken.None);
            using var buffer = new MemoryStream();
            await file.Stream!.CopyToAsync(buffer);
            init = PlaybackScheduler.ContentHash(buffer.ToArray());
        }
        await engine.CloseAsync(set);
        return (producedAgain, init);
    }

    [Fact]
    public async Task A_segment_produced_again_by_another_producer_is_never_paired_with_its_old_producers_init()
    {
        var cache = Path.Combine(_work, "tombstone");
        var directory = await ProduceAsync(cache, "ps_tomb_a", 0, InitA);
        File.ReadAllLines(Path.Combine(directory, ProducerInitLog.FileName)).Should().Equal($"0 {PlaybackScheduler.ContentHash(InitA)}");

        // Evicted (its file is gone, its line stays), then produced again by another producer whose final line never lands
        // (a full disk, a power cut before the append was durable).
        File.Delete(Path.Combine(directory, "0.m4s"));
        await ProduceAsync(cache, "ps_tomb_b", 0, InitB, failAppend: (dir, n) => dir == directory && n == 0);
        File.Exists(Path.Combine(directory, "0.m4s")).Should().BeTrue("the new bytes are in place");
        File.ReadAllLines(Path.Combine(directory, ProducerInitLog.FileName)).Should().Equal([$"0 {PlaybackScheduler.ContentHash(InitA)}", "0 -"], "the tombstone went first");

        (await RestartAsync(cache, "ps_tomb_c", 0)).ProducedAgain.Should().BeTrue(
            "the tombstone written before the rename says its producer is unknown: produced again, never served with init A");

        // With its line, a re-produced segment is its new producer's after a restart.
        File.Delete(Path.Combine(directory, "0.m4s"));
        await ProduceAsync(cache, "ps_tomb_d", 0, InitB);
        File.ReadAllLines(Path.Combine(directory, ProducerInitLog.FileName)).TakeLast(1).Should().Equal($"0 {PlaybackScheduler.ContentHash(InitB)}");
        var restarted = await RestartAsync(cache, "ps_tomb_e", 0);
        restarted.ProducedAgain.Should().BeFalse("its new producer's line is in place");
        restarted.Init.Should().Be(PlaybackScheduler.ContentHash(InitB));
    }

    /******************************************************************
     *  The in-process tombstone path
     ******************************************************************/

    [Fact]
    public async Task A_segment_evicted_and_produced_again_inside_one_open_session_gets_its_tombstone_first()
    {
        // The in-session case: one engine, the rendition open throughout — segment 0 and 6 are produced by A, their files are
        // evicted (deleted under the cache) and both are produced again by B in the same session. Nothing re-reads the log in
        // between, so only the in-process bookkeeping of A's lines can make B's productions write their tombstones.
        var cache = Path.Combine(_work, "in-process");
        var fake = new FakeChunkExecutor();
        string directory;
        await using (var engine = EngineTestSupport.Engine(fake, cache, transcodeSlots: 1, configure: o => o.WindowAheadSeconds = 1))
        {
            var set = engine.Open(Request("ps_in_process"));
            var video = set.Video[0];
            directory = engine.Cache.RenditionDirectory(video.Key);
            var log = Path.Combine(directory, ProducerInitLog.FileName);

            async Task ProduceAsync(int n, byte[] init)
            {
                var pending = engine.GetSegmentAsync(set, video, n, CancellationToken.None);
                var run = await fake.NextAsync();
                run.Work.Start.Should().Be(n);
                await run.Primary.WriteInitAsync(init, Fmp4InitParser.Parse(init), CancellationToken.None);
                await run.WriteAsync(n);
                (await pending).Dispose();
                run.Complete();
                await EngineTestSupport.WaitUntilAsync(() => engine.GetMetrics().RunningTranscodeJobs == 0, "the run finished");
            }

            await ProduceAsync(0, InitA);
            await ProduceAsync(6, InitA);
            File.ReadAllLines(log).Should().Equal($"0 {PlaybackScheduler.ContentHash(InitA)}", $"6 {PlaybackScheduler.ContentHash(InitA)}");

            // Evicted while the session plays on: the read path finds the file gone, marks the segment Missing and produces it again.
            File.Delete(Path.Combine(directory, "0.m4s"));
            ProducerInitLog.FailAppend = (dir, n) => dir == directory && n == 0;          // B's final line for 0 never lands
            try
            {
                await ProduceAsync(0, InitB);
            }
            finally
            {
                ProducerInitLog.FailAppend = null;
            }
            File.Delete(Path.Combine(directory, "6.m4s"));
            await ProduceAsync(6, InitB);
            await engine.CloseAsync(set);

            File.ReadAllLines(log).Should().Equal(
                [$"0 {PlaybackScheduler.ContentHash(InitA)}", $"6 {PlaybackScheduler.ContentHash(InitA)}", "0 -", "6 -", $"6 {PlaybackScheduler.ContentHash(InitB)}"],
                "each re-production's tombstone went before its new file — and before any line of its new producer");
        }

        (await RestartAsync(cache, "ps_in_process_after", 0)).ProducedAgain.Should().BeTrue(
            "B's bytes with A's line would decode with the wrong init: the tombstone makes it produced again");
        var six = await RestartAsync(cache, "ps_in_process_after", 6);
        six.ProducedAgain.Should().BeFalse("segment 6 has B's line");
        six.Init.Should().Be(PlaybackScheduler.ContentHash(InitB), "segment 6 is B's after the restart");
    }

    [Fact]
    public async Task A_first_production_writes_no_tombstone()
    {
        var cache = Path.Combine(_work, "no-tombstone");
        var directory = await ProduceAsync(cache, "ps_first", 0, InitA);
        File.ReadAllLines(Path.Combine(directory, ProducerInitLog.FileName)).Should().Equal([$"0 {PlaybackScheduler.ContentHash(InitA)}"], "nothing to supersede: no fsync per segment");
    }

}
