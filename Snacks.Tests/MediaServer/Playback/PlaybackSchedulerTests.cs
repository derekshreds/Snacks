using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Snacks.MediaServer.Accounts;
using Snacks.MediaServer.Api.Playback;
using Snacks.MediaServer.Data;
using Snacks.MediaServer.Library.Probing;
using Snacks.MediaServer.Playback.Decisions;
using Snacks.MediaServer.Playback.Encoders;
using Snacks.MediaServer.Playback.Engine;
using Snacks.MediaServer.Playback.Extras;
using Snacks.MediaServer.Playback.Ffmpeg;
using Snacks.MediaServer.Playback.Fmp4;
using Snacks.MediaServer.Playback.Keyframes;
using Snacks.MediaServer.Playback.Planning;
using Snacks.MediaServer.Playback.Sessions;
using Snacks.MediaServer.Playback.Timeline;
using Snacks.Services;
using Snacks.Tests.MediaServer.Accounts;
using Snacks.Tests.MediaServer.Browse;
using Snacks.Tests.MediaServer.Catalog;
using Snacks.Tests.Pipeline;
using Xunit;
using static Snacks.Tests.MediaServer.Playback.EngineTestSupport;

namespace Snacks.Tests.MediaServer.Playback;

/// <summary>
///     The engine's state machine against a controllable executor: one encode serves two sessions,
///     cancellation only at refcount 0, deadlines, the demand window on seeks, first/later chunk sizing that stops before
///     the first Claimed/Ready segment, ≤ 4 jobs per session, re-queue then bounded failure, bounded waits, request
///     cancellation, pacing of continuous runs, and runs that stop when they reach someone else's segment.
/// </summary>
public sealed class PlaybackSchedulerTests : IDisposable
{
    private readonly string _cache = TempDirectory("sched");
    private readonly FakeChunkExecutor _executor = new();

    public void Dispose()
    {
        // Writes left blocked in their sink end with the stop of their run (OperationCanceledException): observed here.
        foreach (var write in _pacedWrites) _ = write.ContinueWith(t => t.Exception, TaskScheduler.Default);
        foreach (var task in _leftovers) _ = task.ContinueWith(t => t.Exception, TaskScheduler.Default);
        try { Directory.Delete(_cache, recursive: true); } catch { /* best effort */ }
    }

    [Fact]
    public async Task Two_sessions_on_the_same_rung_share_one_encode()
    {
        await using var engine = Engine(_executor, _cache);
        var plan = CopyPlan();
        var a = engine.Open(RungRequest(plan, owner: "ps_a"));
        var b = engine.Open(RungRequest(plan, owner: "ps_b"));
        var rung = a.Video[0];
        b.Video[0].Key.Should().Be(rung.Key, "same file version, plan and rung → same key");

        var first = await _executor.NextAsync();
        first.Work.Start.Should().Be(0);
        first.Work.End.Should().Be(1, "a first chunk is one segment (two 5 s segments exceed 8 s)");

        var getA = engine.GetSegmentAsync(a, rung, 0, CancellationToken.None);
        var getB = engine.GetSegmentAsync(b, b.Video[0], 0, CancellationToken.None);
        await WaitUntilAsync(() => engine.DemandOf(a, rung, 0) >= 4, "two waiters and two windows demand segment 0");
        engine.StateOf(a, rung, 0).Should().Be(SegmentState.Claimed);

        await first.WriteAsync(0, 1234);
        first.Complete();
        using var ra = await getA;
        using var rb = await getB;
        ra.Outcome.Should().Be(SegmentWaitOutcome.Ready);
        rb.Outcome.Should().Be(SegmentWaitOutcome.Ready);
        ra.Length.Should().Be(1234);
        _executor.Covering(rung.Key, 0).Should().Be(1, "segment 0 was produced once for both sessions");
        engine.StateOf(a, rung, 0).Should().Be(SegmentState.Ready);
    }

    [Fact]
    public async Task A_chunk_is_cancelled_only_when_no_session_needs_it()
    {
        await using var engine = Engine(_executor, _cache, transcodeSlots: 4);
        var plan = CopyPlan();
        var a = engine.Open(RungRequest(plan, owner: "ps_a"));
        var b = engine.Open(RungRequest(plan, owner: "ps_b"));
        var chunk = await _executor.NextAsync();
        chunk.Work.Start.Should().Be(0);

        engine.ReportProgress(a, 250, PlaybackClientState.Paused);          // A leaves; B's window still covers segment 0
        await Task.Delay(300);
        chunk.Cancelled.Should().BeFalse("B still needs segment 0");
        engine.DemandOf(b, b.Video[0], 0).Should().Be(1);

        await engine.CloseAsync(b);                                         // refcount 0 now
        await WaitUntilAsync(() => chunk.Cancelled, "the chunk lost its last demand");
        (await chunk.Outcome).Kind.Should().Be(ChunkOutcomeKind.Stopped);
        engine.StateOf(a, a.Video[0], 0).Should().Be(SegmentState.Missing, "a cancelled chunk releases its claims");
    }

    [Fact]
    public async Task A_far_seek_cancels_the_old_chunk_and_starts_at_the_first_missing_segment()
    {
        await using var engine = Engine(_executor, _cache, transcodeSlots: 2, configure: o => o.WindowAheadSeconds = 12);
        var plan = CopyPlan();
        var set  = engine.Open(RungRequest(plan));
        var rung = set.Video[0];

        var first = await _executor.NextAsync();
        var get0  = engine.GetSegmentAsync(set, rung, 0, CancellationToken.None);   // consumes the playhead reset
        await first.WriteAsync(0);
        first.Complete();
        (await get0).Dispose();

        // Segment 40 (t = 200) becomes Ready through an out-of-window request (lowest priority, still served).
        var get40 = engine.GetSegmentAsync(set, rung, 40, CancellationToken.None);
        FakeRun? r40 = null;
        await WaitUntilAsync(() => (r40 = _executor.Runs.FirstOrDefault(r => r.Work.Start == 40)) != null, "segment 40 is produced on request");
        await r40!.WriteAsync(40);
        r40.Complete();
        (await get40).Outcome.Should().Be(SegmentWaitOutcome.Ready);

        var ahead = await WaitForRunAsync(r => r.Work.Start == 1 && !r.Cancelled);
        ahead.Work.End.Should().Be(7, "later chunks cover ~30 s (six 5 s segments)");

        engine.ReportProgress(set, 200, PlaybackClientState.Paused);           // seek far ahead
        await WaitUntilAsync(() => ahead.Cancelled, "the old chunk lost its demand");
        var next = await WaitForRunAsync(r => r.Work.Start >= 40 && !ReferenceEquals(r, r40));
        next.Work.Start.Should().Be(41, "segment 40 is Ready, so the new chunk starts at the first Missing one");
    }

    [Fact]
    public async Task A_far_request_after_a_quiet_playhead_is_taken_as_a_seek_and_beats_encode_ahead()
    {
        // The real player reports a seek only on 'seeked', i.e. after the far segment arrived. Without an implicit seek that
        // request would wait at lowest priority behind encode-ahead for the old position (6–8 s observed).
        await using var engine = Engine(_executor, _cache, transcodeSlots: 1, configure: o => o.ImplicitSeekAfterSeconds = 0.2);
        var plan = CopyPlan();
        var set  = engine.Open(RungRequest(plan));
        var rung = set.Video[0];
        var first = await _executor.NextAsync();
        var get0  = engine.GetSegmentAsync(set, rung, 0, CancellationToken.None);
        await first.WriteAsync(0);
        first.Complete();
        (await get0).Dispose();
        var ahead = await WaitForRunAsync(r => r.Work.Start == 1 && !r.Cancelled);   // encode-ahead holds the only slot

        // Nothing moved the playhead for longer than the grace: a far request is the viewer's seek.
        await Task.Delay(400);
        var get40 = engine.GetSegmentAsync(set, rung, 40, CancellationToken.None);
        await WaitUntilAsync(() => ahead.Cancelled, "the old window's encode-ahead lost its demand");
        var seek = await WaitForRunAsync(r => r.Work.Start == 40 && !r.Cancelled);
        seek.Work.End.Should().BeLessThanOrEqualTo(42, "the next chunk after a seek is a small first chunk");
        engine.GetMetrics().Counters.ImplicitSeeks.Should().Be(1);
        engine.GetMetrics().Sets.Single().Playhead.Should().BeApproximately(plan.Boundaries[40], 1);
        await seek.WriteAsync(40);
        (await get40).Outcome.Should().Be(SegmentWaitOutcome.Ready);

        // A far request right after a progress report is not a seek yet; once the grace passes with nothing else
        // waiting in the window, the scheduler takes it as one.
        engine.ReportProgress(set, plan.Boundaries[40] + 1, PlaybackClientState.Playing);
        var get10 = engine.GetSegmentAsync(set, rung, 10, CancellationToken.None);
        engine.GetMetrics().Counters.ImplicitSeeks.Should().Be(1, "the playhead was set a moment ago");
        await WaitUntilAsync(() => engine.GetMetrics().Counters.ImplicitSeeks == 2, "the grace passed: the request is the seek");
        var back = await WaitForRunAsync(r => r.Work.Start == 10 && !r.Cancelled);
        await back.WriteAsync(10);
        (await get10).Outcome.Should().Be(SegmentWaitOutcome.Ready);
    }

    [Fact]
    public async Task A_chunk_stops_before_the_first_ready_segment()
    {
        var plan = CopyPlan();
        var key  = RenditionKeys.Video(Input().Version, plan, Rung(), "ffmpeg test");
        var cache = new TranscodeCache(_cache, () => 1L << 30);
        Directory.CreateDirectory(cache.RenditionDirectory(key));
        await File.WriteAllBytesAsync(cache.SegmentPath(key, 3), new byte[10]);
        await File.WriteAllBytesAsync(cache.SegmentPath(key, 4), new byte[10]);

        await using var engine = Engine(_executor, _cache, transcodeSlots: 4);
        var set = engine.Open(RungRequest(plan));
        engine.StateOf(set, set.Video[0], 3).Should().Be(SegmentState.Ready, "segments in the cache are Ready at open");

        var first = await _executor.NextAsync();
        (first.Work.Start, first.Work.End).Should().Be((0, 1));
        await first.WriteAsync(0);                                              // encode-ahead waits for the first segment
        var later = await WaitForRunAsync(r => r.Work.Start == 1);
        later.Work.End.Should().Be(3, "it stops before the first Ready segment");
        var after = await WaitForRunAsync(r => r.Work.Start == 5);
        after.Work.End.Should().Be(11);
    }

    [Fact]
    public async Task The_earliest_deadline_gets_the_free_slot()
    {
        await using var engine = Engine(_executor, _cache, transcodeSlots: 1);
        var plan = CopyPlan();
        var a = engine.Open(RungRequest(plan, owner: "ps_a"));
        var running = await _executor.NextAsync();
        running.Work.Start.Should().Be(0);

        var b = engine.Open(RungRequest(plan, start: 100, owner: "ps_b"));
        // Queued now: B's first chunk at segment 20 (needed now) and A's later chunk at segment 1 (needed in 5 s).
        await WaitUntilAsync(() => engine.GetMetrics().QueuedJobs >= 2, "both jobs are queued behind the single slot");
        await running.WriteAsync(0);
        running.Complete();

        var next = await _executor.NextAsync();
        next.Work.Start.Should().Be(20, "B's segment is due now, A's in 5 s");
    }

    [Fact]
    public async Task Admission_counts_first_chunks_waiting_for_a_slot()
    {
        await using var engine = Engine(_executor, _cache, transcodeSlots: 1);
        engine.GetAdmission().CanMeet(TimeSpan.FromSeconds(3)).Should().BeTrue("an idle engine starts a first chunk at once");
        for (var i = 0; i < 3; i++) engine.Open(RungRequest(CopyPlan(), owner: $"ps_{i}", bitrate: 1_000_000 + i));
        await _executor.NextAsync();
        // Wait for the three first chunks themselves (each session's job at segment 0). "Two queued jobs" is also met by the
        // first session's encode-ahead before the third session's first chunk exists, and the estimate then counts two urgent
        // jobs (3.0 s).
        await WaitUntilAsync(() => engine.GetMetrics().Jobs.Where(j => j.Start == 0).Select(j => j.Owner).Distinct().Count() == 3,
                             "the three sessions' first chunks exist (one running, two waiting for the only slot)");
        var admission = engine.GetAdmission();
        admission.QueuedTranscodes.Should().BeGreaterThanOrEqualTo(2);
        admission.EstimatedFirstSegmentSeconds.Should().BeApproximately(4.0, 0.01, "three first chunks ahead on one slot at the default 1 s each, then its own");
        admission.CanMeet(TimeSpan.FromSeconds(3)).Should().BeFalse();
        admission.CanMeet(TimeSpan.FromSeconds(20)).Should().BeTrue();
    }

    [Fact]
    public async Task Requests_decide_the_active_rendition_over_progress_reports()
    {
        await using var engine = Engine(_executor, _cache, transcodeSlots: 2);
        var set = engine.Open(new PlaybackStreamSetRequest
        {
            OwnerId = "ps_abr", Input = Input(), Plan = CopyPlan(), FfmpegSignature = "ffmpeg test",
            Video = [new VideoRenditionRequest("orig", Copy: new VideoCopySpec()), new VideoRenditionRequest("360", Transcode: Rung())],
        });
        var orig = set.Video[0];
        var rung = set.Video[1];
        engine.SetActive(set, rung, null);                                      // before any request: a report decides
        engine.GetMetrics().Sets.Single().ActiveVideo.Should().Be(rung.Key);

        var get = engine.GetSegmentAsync(set, rung, 0, CancellationToken.None); // the loader fetches the rung
        var chunk = await WaitForRunAsync(r => r.Work.Primary.Key == rung.Key && r.Work.Start == 0);
        engine.SetActive(set, orig, null);                                      // hls.js still reports the level it plays
        await Task.Delay(300);
        engine.GetMetrics().Sets.Single().ActiveVideo.Should().Be(rung.Key, "a recent request wins over a progress report");
        chunk.Cancelled.Should().BeFalse("encode-ahead does not flap during an ABR transition");
        await chunk.WriteAsync(0);
        (await get).Outcome.Should().Be(SegmentWaitOutcome.Ready);
    }

    [Fact]
    public async Task A_session_has_at_most_four_jobs_in_flight()
    {
        await using var engine = Engine(_executor, _cache, transcodeSlots: 1, configure: o => o.LaterChunkSeconds = 5);
        var set = engine.Open(RungRequest(CopyPlan()));
        await _executor.NextAsync();
        // Wait until the budget is full (a fixed delay is too short on a loaded host), then
        // give the scheduler time to overfill it before checking that it did not.
        await WaitUntilAsync(() => engine.GetMetrics().Sets.Single().Jobs == 4, "the session's budget fills with encode-ahead", TimeSpan.FromSeconds(10));
        await Task.Delay(400);
        var info = engine.GetMetrics();
        info.Sets.Single().Jobs.Should().Be(4, "the 90 s window wants 18 one-segment chunks, but the cap is 4");
        info.RunningTranscodeJobs.Should().Be(1);
    }

    [Fact]
    public async Task An_urgent_request_takes_the_place_of_the_least_urgent_queued_job_when_the_budget_is_full()
    {
        await using var engine = Engine(_executor, _cache, transcodeSlots: 1, configure: o => o.LaterChunkSeconds = 5);
        var set  = engine.Open(RungRequest(CopyPlan()));
        var rung = set.Video[0];
        var first = await _executor.NextAsync();
        var get0  = engine.GetSegmentAsync(set, rung, 0, CancellationToken.None);    // consumes the playhead reset
        await WaitUntilAsync(() => engine.GetMetrics().Sets.Single().Jobs == 4, "the budget fills with encode-ahead");
        engine.StateOf(set, rung, 3).Should().Be(SegmentState.Claimed);

        var get10 = engine.GetSegmentAsync(set, rung, 10, CancellationToken.None);   // in the window, nobody produces it
        await WaitUntilAsync(() => engine.StateOf(set, rung, 10) == SegmentState.Claimed, "the request gets a job");
        engine.StateOf(set, rung, 3).Should().Be(SegmentState.Missing, "the least urgent queued job made room");
        engine.GetMetrics().Sets.Single().Jobs.Should().Be(4);

        await first.WriteAsync(0);
        first.Complete();
        (await get0).Dispose();
        var next = await _executor.NextAsync();
        next.Work.Start.Should().Be(10, "the waiting request is the most urgent job");
        await next.WriteAsync(10);
        next.Complete();
        (await get10).Outcome.Should().Be(SegmentWaitOutcome.Ready);
    }

    [Fact]
    public async Task A_request_far_ahead_of_a_slow_chunk_takes_its_claims_and_preempts_encode_ahead()
    {
        await using var engine = Engine(_executor, _cache, transcodeSlots: 2, configure: o => o.ChunkSplitSeconds = 0.05);
        var set  = engine.Open(RungRequest(CopyPlan()));
        var rung = set.Video[0];
        var first = await _executor.NextAsync();
        var get0  = engine.GetSegmentAsync(set, rung, 0, CancellationToken.None);
        await first.WriteAsync(0);
        first.Complete();
        (await get0).Dispose();
        var ahead   = await WaitForRunAsync(r => r.Work.Start == 1);
        var further = await WaitForRunAsync(r => r.Work.Start == 7);           // both slots busy with encode-ahead
        await Task.Delay(100);
        await ahead.WriteAsync(1);                                              // measured speed: one 5 s segment per ~100 ms

        var get5  = engine.GetSegmentAsync(set, rung, 5, CancellationToken.None);   // claimed by `ahead`, four segments away
        var split = await WaitForRunAsync(r => r.Work.Start == 5);
        engine.GetMetrics().Counters.ChunksSplit.Should().Be(1);
        further.Cancelled.Should().BeTrue("the encode-ahead chunk due last made room for the request");
        engine.GetMetrics().Counters.Preempted.Should().Be(1);
        ahead.Cancelled.Should().BeFalse();

        await split.WriteAsync(5);
        split.Complete();
        (await get5).Outcome.Should().Be(SegmentWaitOutcome.Ready);
        for (var n = 2; n < 5; n++) await ahead.WriteAsync(n);
        await WaitUntilAsync(() => ahead.Cancelled, "the split chunk stops where it gave up its claims");
        engine.GetMetrics().Counters.JobsFailed.Should().Be(0, "splits and preemptions are not failures");
    }

    [Fact]
    public async Task A_failing_segment_is_requeued_then_fails_fast_without_hanging_the_request()
    {
        _executor.AutoFail = "corrupt input";
        await using var engine = Engine(_executor, _cache, configure: o => { o.FailureLimit = 3; o.FailureCooldown = TimeSpan.FromSeconds(30); });
        var set = engine.Open(RungRequest(CopyPlan()));
        var started = DateTime.UtcNow;
        using var result = await engine.GetSegmentAsync(set, set.Video[0], 0, CancellationToken.None);
        result.Outcome.Should().Be(SegmentWaitOutcome.Failed);
        result.Error.Should().Contain("corrupt input");
        result.RetryAfter.Should().BePositive();
        (DateTime.UtcNow - started).Should().BeLessThan(TimeSpan.FromSeconds(4), "three quick failures, then a bounded answer");
        _executor.Covering(set.Video[0].Key, 0).Should().Be(3, "the segment was re-queued until the failure limit");

        using var again = await engine.GetSegmentAsync(set, set.Video[0], 0, CancellationToken.None);
        again.Outcome.Should().Be(SegmentWaitOutcome.Failed, "during the cooldown requests fail at once");
        _executor.Covering(set.Video[0].Key, 0).Should().Be(3);
    }

    [Fact]
    public async Task A_rendition_failing_on_every_segment_is_paused_as_a_whole()
    {
        _executor.AutoFail = "broken source";
        await using var engine = Engine(_executor, _cache, configure: o => { o.FailureLimit = 2; o.FailureCooldown = TimeSpan.FromSeconds(30); });
        var set  = engine.Open(RungRequest(CopyPlan()));
        var rung = set.Video[0];
        await WaitUntilAsync(() => engine.GetMetrics().Counters.JobsFailed >= 2, "segment 0 failed twice (its own cooldown)");

        using (var at30 = await engine.GetSegmentAsync(set, rung, 30, CancellationToken.None))
            at30.Outcome.Should().Be(SegmentWaitOutcome.Failed, "segment 30 fails twice too: four failures in a row");
        var attempts = _executor.Runs.Count;
        using var at40 = await engine.GetSegmentAsync(set, rung, 40, CancellationToken.None);
        at40.Outcome.Should().Be(SegmentWaitOutcome.Failed, "the whole rendition is paused for the cooldown");
        at40.Error.Should().Contain("broken source");
        await Task.Delay(200);
        _executor.Runs.Count.Should().Be(attempts, "no new attempt on any segment during the cooldown");
    }

    [Fact]
    public async Task A_request_never_waits_beyond_the_timeout()
    {
        // Stepped on the hold clock (PlaybackEngineOptions.HoldTime), not on the wall clock. The hold answers Timeout exactly when its own
        // time reaches SegmentWaitTimeout, and not a step before. A real-time stopwatch around the whole call would be stretched by a loaded
        // host while the product decides on time. No bound loosened, no retry.
        var hold = new ManualHoldTime();
        await using var engine = Engine(_executor, _cache, transcodeSlots: 1, configure: o => { o.SegmentWaitTimeout = TimeSpan.FromSeconds(1); o.HoldTime = hold; });
        var a = engine.Open(RungRequest(CopyPlan()));
        await _executor.NextAsync();                                          // occupies the only slot and never writes
        var b = engine.Open(RungRequest(CopyPlan(), owner: "ps_b", bitrate: 2_000_000));
        var request = engine.GetSegmentAsync(b, b.Video[0], 0, CancellationToken.None);
        await hold.SettledAsync(request);                                     // held: its check at the timeout is armed
        await hold.StepAsync(0.999, request);
        request.IsCompleted.Should().BeFalse("not answered before the timeout (0.999 s of 1 s on the hold clock)");
        await hold.StepAsync(0.001, request);
        request.IsCompleted.Should().BeTrue("answered at the timeout, not later");
        using var result = await request;
        result.Outcome.Should().Be(SegmentWaitOutcome.Timeout);
        result.RetryAfter.Should().BePositive();
        hold.Seconds.Should().BeApproximately(1.0, 1e-9, "the whole wait, on the hold clock");
    }

    [Fact]
    public async Task An_aborted_request_takes_its_demand_with_it()
    {
        // Deterministic: the far request must neither become an implicit seek
        // (the window would move onto segment 50, so the abort would not remove its demand) nor lose its place to
        // encode-ahead (four encode-ahead jobs fill the session's budget, and a request outside the window cannot bump
        // one) — whichever the scheduler happened to evaluate first. A 4 s window leaves encode-ahead nothing to do.
        await using var engine = Engine(_executor, _cache, transcodeSlots: 4, configure: o => { o.ImplicitSeekAfterSeconds = 0; o.WindowAheadSeconds = 4; });
        var set = engine.Open(RungRequest(CopyPlan()));
        var first = await _executor.NextAsync();
        var get0 = engine.GetSegmentAsync(set, set.Video[0], 0, CancellationToken.None);
        await first.WriteAsync(0);
        first.Complete();
        (await get0).Dispose();

        using var abort = new CancellationTokenSource();
        var far = engine.GetSegmentAsync(set, set.Video[0], 50, abort.Token);  // outside the window
        var run = await WaitForRunAsync(r => r.Work.Start == 50);
        abort.Cancel();
        await FluentActions.Awaiting(() => far).Should().ThrowAsync<OperationCanceledException>();
        await WaitUntilAsync(() => run.Cancelled, "nobody wants segment 50 any more");
    }

    [Fact]
    public async Task A_continuous_run_is_paced_to_the_window_and_resumes_when_the_playhead_moves()
    {
        await using var engine = Engine(_executor, _cache, configure: o => o.WindowAheadSeconds = 90);
        var set = engine.Open(CopyRequest(CopyPlan()));
        var run = await _executor.NextAsync();
        run.Work.Continuous.Should().BeTrue();
        (run.Work.Start, run.Work.End).Should().Be((0, 60));

        for (var n = 0; n < 18; n++) await run.WriteAsync(n).WaitAsync(TimeSpan.FromSeconds(2));
        var blocked = run.WriteAsync(18);                                        // segment 19 starts at 95 s > 0 + 90 s
        await Task.Delay(300);
        blocked.IsCompleted.Should().BeFalse("the run waits at the window end");
        engine.GetMetrics().PacedRuns.Should().Be(1);
        run.Cancelled.Should().BeFalse("a paced run just ahead of the window keeps its demand");

        engine.ReportProgress(set, 30, PlaybackClientState.Paused);
        await blocked.WaitAsync(TimeSpan.FromSeconds(2));
        engine.StateOf(set, set.Video[0], 18).Should().Be(SegmentState.Ready);
        engine.StateOf(set, set.Video[0], 19).Should().Be(SegmentState.Claimed, "a continuous run claims one segment ahead");
    }

    [Fact]
    public async Task A_continuous_run_stops_when_it_reaches_a_segment_it_does_not_own()
    {
        var plan  = CopyPlan();
        var key   = RenditionKeys.Video(Input().Version, plan, new VideoCopySpec(), "ffmpeg test");
        var cache = new TranscodeCache(_cache, () => 1L << 30);
        Directory.CreateDirectory(cache.RenditionDirectory(key));
        await File.WriteAllBytesAsync(cache.SegmentPath(key, 3), new byte[10]);

        await using var engine = Engine(_executor, _cache);
        var set = engine.Open(CopyRequest(plan));
        var run = await _executor.NextAsync();
        await run.WriteAsync(0);
        await run.WriteAsync(1);
        await run.WriteAsync(2);
        await WaitUntilAsync(() => run.Cancelled, "segment 3 is Ready: the run joined it and stops");
        engine.StateOf(set, set.Video[0], 2).Should().Be(SegmentState.Ready);
        var next = await WaitForRunAsync(r => r.Work.Start == 4);
        next.Work.Continuous.Should().BeTrue("a new run continues at the first Missing segment after the Ready one");
    }

    [Fact]
    public async Task Closing_answers_waiters_and_stops_production()
    {
        await using var engine = Engine(_executor, _cache);
        var set = engine.Open(RungRequest(CopyPlan()));
        var run = await _executor.NextAsync();
        var get = engine.GetSegmentAsync(set, set.Video[0], 0, CancellationToken.None);
        await engine.CloseAsync(set);
        (await get).Outcome.Should().Be(SegmentWaitOutcome.Closed);
        run.Cancelled.Should().BeTrue("CloseAsync returns after the set's jobs stopped");
        (await engine.GetSegmentAsync(set, set.Video[0], 0, CancellationToken.None)).Outcome.Should().Be(SegmentWaitOutcome.Closed);
        engine.GetMetrics().StreamSets.Should().Be(0);
    }

    [Fact]
    public async Task Eviction_keeps_window_segments_and_marks_evicted_ones_missing()
    {
        await using var engine = Engine(_executor, _cache, cacheMaxBytes: 20_000);
        var set = engine.Open(CopyRequest(CopyPlan()));
        var run = await _executor.NextAsync();
        for (var n = 0; n < 18; n++) await run.WriteAsync(n, 1000);
        engine.ReportProgress(set, 120, PlaybackClientState.Paused);           // window [90, 210] → segments 18…42
        for (var n = 18; n < 30; n++) await run.WriteAsync(n, 1000);           // 30 KB > 20 KB
        engine.TrimCache();
        // The scheduler also trims on its own after writes, off the loop, and marks what it evicted Missing only after taking it out of the
        // cache; this call does not wait for that trim. So wait until no segment is still Ready but out of the cache — not until Evicted > 0,
        // which this call's own victims satisfy while the other trim is still marking segment 0 (a CI race).
        await WaitUntilAsync(() => Enumerable.Range(0, 30).All(n => engine.StateOf(set, set.Video[0], n) != SegmentState.Ready
                                                                    || engine.Cache.SegmentsOf(set.Video[0].Key).Contains(n)),
                             "every trim marked the segments it took out of the cache Missing");

        var metrics = engine.GetMetrics();
        metrics.CacheBytes.Should().BeLessThanOrEqualTo(20_000, "trimmed below the limit");
        for (var n = 18; n < 30; n++) engine.StateOf(set, set.Video[0], n).Should().Be(SegmentState.Ready, $"segment {n} is in the window");
        engine.StateOf(set, set.Video[0], 0).Should().Be(SegmentState.Missing, "the oldest segment outside the window went first");
        File.Exists(engine.Cache.SegmentPath(set.Video[0].Key, 0)).Should().BeFalse();
        File.Exists(engine.Cache.SegmentPath(set.Video[0].Key, 20)).Should().BeTrue();
        metrics.Counters.Evicted.Should().BeGreaterThan(0);
    }

    [Fact]
    public async Task Buffering_ahead_past_the_window_is_never_taken_as_a_seek()
    {
        // hls.js buffers up to 120 s ahead; taking every request past playhead + 90 s for a seek would mean urgent first
        // chunks, encode-ahead thrown away and other sessions preempted on every heartbeat. Requests that follow
        // the previous one of their kind are buffer-ahead.
        await using var engine = Engine(_executor, _cache, transcodeSlots: 4,
                                        configure: o => { o.WindowAheadSeconds = 20; o.ImplicitSeekAfterSeconds = 0.05; });
        var plan = CopyPlan();
        var set  = engine.Open(RungRequest(plan));
        var rung = set.Video[0];
        await Task.Delay(100);                                                 // the playhead is "quiet"
        for (var n = 0; n < 8; n++)                                           // 0 … 40 s: past the 20 s window
        {
            var get = engine.GetSegmentAsync(set, rung, n, CancellationToken.None);
            var run = await WaitForRunAsync(r => r.Work.Start <= n && n < r.Work.End && !r.Cancelled);
            await run.WriteAsync(n);
            using (var result = await get) result.Outcome.Should().Be(SegmentWaitOutcome.Ready);
            await Task.Delay(60);
        }
        engine.GetMetrics().Counters.ImplicitSeeks.Should().Be(0, "sequential requests are buffer-ahead");
        engine.GetMetrics().Sets.Single().Playhead.Should().Be(0);
    }

    [Fact]
    public async Task A_storm_of_far_requests_seeks_at_most_once_per_interval_and_never_starves_another_session()
    {
        // One session asking for far segments every ~1 s must not turn each into an urgent first chunk that preempts every
        // other session's encode-ahead.
        await using var engine = Engine(_executor, _cache, transcodeSlots: 2, configure: o =>
        {
            o.ImplicitSeekAfterSeconds      = 0.05;
            o.ImplicitSeekMinIntervalSeconds = 30;
        });
        var plan  = CopyPlan(segments: 200);
        var calm  = engine.Open(RungRequest(plan, owner: "ps_calm"));
        var storm = engine.Open(RungRequest(plan, owner: "ps_storm"));
        var calmFirst = await WaitForRunAsync(r => r.Work.Start == 0);
        var get0 = engine.GetSegmentAsync(calm, calm.Video[0], 0, CancellationToken.None);
        await calmFirst.WriteAsync(0);
        calmFirst.Complete();
        (await get0).Dispose();
        engine.ReportProgress(calm, 1, PlaybackClientState.Playing);
        var ahead = await WaitForRunAsync(r => r.Work.Start == 1 && !r.Cancelled);

        var pending = new List<Task<PlaybackFileResult>>();
        for (var i = 0; i < 5; i++)
        {
            await Task.Delay(80);
            pending.Add(engine.GetSegmentAsync(storm, storm.Video[0], 60 + i * 25, CancellationToken.None));
        }
        await Task.Delay(400);
        engine.GetMetrics().Counters.ImplicitSeeks.Should().Be(1, "while the first far request still waits, later ones are not seeks");
        ahead.Cancelled.Should().BeFalse("the other session's encode-ahead keeps running");
        engine.GetMetrics().Counters.Preempted.Should().BeLessThanOrEqualTo(1);
        await engine.CloseAsync(storm);
        foreach (var task in pending) (await task).Dispose();
    }

    [Fact]
    public async Task An_abandoned_far_request_lets_the_next_seek_through_at_once()
    {
        // Scrubbing: hls.js aborts the previous load when the viewer seeks again, so the new far request is a seek too.
        await using var engine = Engine(_executor, _cache, configure: o =>
        {
            o.ImplicitSeekAfterSeconds       = 0.05;
            o.ImplicitSeekMinIntervalSeconds = 30;
        });
        var set = engine.Open(RungRequest(CopyPlan(segments: 200)));
        var opening = await _executor.NextAsync();
        var get0 = engine.GetSegmentAsync(set, set.Video[0], 0, CancellationToken.None);   // the first request sets the playhead
        await opening.WriteAsync(0);
        (await get0).Dispose();
        await Task.Delay(100);
        using (var first = new CancellationTokenSource())
        {
            var far = engine.GetSegmentAsync(set, set.Video[0], 100, first.Token);
            await WaitUntilAsync(() => engine.GetMetrics().Counters.ImplicitSeeks == 1, "the first far request seeks");
            first.Cancel();
            await FluentActions.Awaiting(() => far).Should().ThrowAsync<OperationCanceledException>();
        }
        await Task.Delay(100);
        var next = engine.GetSegmentAsync(set, set.Video[0], 150, CancellationToken.None);
        await WaitUntilAsync(() => engine.GetMetrics().Counters.ImplicitSeeks == 2, "the next far request seeks at once");
        engine.GetMetrics().Sets.Single().Playhead.Should().Be(750);
        await engine.CloseAsync(set);
        (await next).Dispose();
    }

    [Fact]
    public async Task A_cache_over_its_limit_is_trimmed_when_pins_go_without_a_new_write()
    {
        // The trim request is not cleared while pins keep the cache above its limit.
        await using var engine = Engine(_executor, _cache, cacheMaxBytes: 10_000);
        var set = engine.Open(CopyRequest(CopyPlan()));
        var run = await _executor.NextAsync();
        for (var n = 0; n < 15; n++) await run.WriteAsync(n, 1000);            // 15 KB, every segment in the window
        engine.TrimCache();
        engine.GetMetrics().CacheBytes.Should().BeGreaterThan(10_000, "pinned by the window");
        await engine.CloseAsync(set);
        await WaitUntilAsync(() => engine.GetMetrics().CacheBytes <= 10_000, "trimmed once the pins went", TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task A_set_cannot_open_once_stopping_began()
    {
        // Open checks the disposal flag inside the lock: otherwise a create racing the module toggle could add a set after
        // StopAllAsync's snapshot that nobody ever closes.
        var cache = new TranscodeCache(_cache, () => 1L << 30);
        cache.Initialize();
        var scheduler = new PlaybackScheduler(new PlaybackEngineOptions(), _executor, cache, () => new SchedulerLimits(2, 8), null);
        await scheduler.StopAllAsync();
        FluentActions.Invoking(() => scheduler.Open(RungRequest(CopyPlan()))).Should().Throw<ObjectDisposedException>();
        await scheduler.DisposeAsync();
    }

    [Fact]
    public async Task A_set_holds_a_bounded_number_of_waiting_requests()
    {
        // Each waiting request is walked under the engine lock; one set may hold 16, more answer capacity at once.
        await using var engine = Engine(_executor, _cache, configure: o => o.MaxWaitersPerSet = 3);
        var set = engine.Open(RungRequest(CopyPlan()));
        var waiting = Enumerable.Range(10, 3).Select(n => engine.GetSegmentAsync(set, set.Video[0], n, CancellationToken.None)).ToList();
        await Task.Delay(100);
        var clock = Stopwatch.StartNew();
        using (var refused = await engine.GetSegmentAsync(set, set.Video[0], 20, CancellationToken.None))
        {
            refused.Outcome.Should().Be(SegmentWaitOutcome.Timeout);
            clock.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(1), "answered at once");
        }
        await engine.CloseAsync(set);
        foreach (var task in waiting) (await task).Dispose();
    }

    [Fact]
    public async Task Jobs_are_budgeted_per_session_across_its_replaced_sets()
    {
        // The four-job budget is per session, not per stream set, so PATCHes do not multiply it.
        await using var engine = Engine(_executor, _cache, transcodeSlots: 16, configure: o => o.MaxInFlightPerSession = 2);
        var plan = CopyPlan();
        var sets = Enumerable.Range(0, 4).Select(i => engine.Open(RungRequest(plan, start: i * 50, owner: "ps_same", bitrate: 1_000_000 + i))).ToList();
        await Task.Delay(300);
        engine.GetMetrics().Jobs.Count(j => j.Owner == "ps_same").Should().BeLessThanOrEqualTo(2);
        foreach (var set in sets) await engine.CloseAsync(set);
    }

    [Fact]
    public async Task A_retired_set_answers_requests_but_gets_no_encode_ahead()
    {
        await using var engine = Engine(_executor, _cache);
        var set = engine.Open(RungRequest(CopyPlan()));
        var first = await _executor.NextAsync();
        engine.Retire(set);
        await Task.Delay(200);
        first.Cancelled.Should().BeTrue("its window no longer demands anything");
        var get = engine.GetSegmentAsync(set, set.Video[0], 3, CancellationToken.None);
        var run = await WaitForRunAsync(r => r.Work.Start <= 3 && 3 < r.Work.End && !r.Cancelled);
        await run.WriteAsync(3);
        using (var result = await get) result.Outcome.Should().Be(SegmentWaitOutcome.Ready, "a request is still served");
        await engine.CloseAsync(set);
    }

    [Fact]
    public async Task A_paused_session_with_nothing_to_do_lets_the_loop_sleep()
    {
        // The loop must not tick every 250 ms while any set is open, paused ones included.
        await using var engine = Engine(_executor, _cache, configure: o => o.TickInterval = TimeSpan.FromMilliseconds(20));
        var set = engine.Open(CopyRequest(CopyPlan(segments: 4)));
        var run = await _executor.NextAsync();
        for (var n = 0; n < 4; n++) await run.WriteAsync(n);
        run.Complete();
        engine.ReportProgress(set, 0, PlaybackClientState.Paused);
        await WaitUntilAsync(() => engine.GetMetrics().Jobs.Count == 0, "the run finished");
        await Task.Delay(200);
        var before = engine.GetMetrics().Counters.Ticks;
        await Task.Delay(500);
        engine.GetMetrics().Counters.Ticks.Should().BeLessThanOrEqualTo(before + 1, "no ticks while nothing can change");
        engine.ReportProgress(set, 1, PlaybackClientState.Playing);
        // The loop's own counter is the signal, not a fixed delay — a playing set ticks again, however busy the host.
        await WaitUntilAsync(() => engine.GetMetrics().Counters.Ticks > before + 2, "a playing set ticks again");
        await engine.CloseAsync(set);
    }

    [Fact]
    public async Task A_cached_file_that_cannot_be_opened_answers_capacity_not_a_server_error()
    {
        // Not only "not found" is handled: a permission error must not escape as a 500.
        if (OperatingSystem.IsWindows()) return;
        await using var engine = Engine(_executor, _cache);
        var set = engine.Open(CopyRequest(CopyPlan()));
        var run = await _executor.NextAsync();
        await run.WriteAsync(0);
        var path = engine.Cache.SegmentPath(set.Video[0].Key, 0);
        File.SetUnixFileMode(path, UnixFileMode.None);
        try
        {
            using var result = await engine.GetSegmentAsync(set, set.Video[0], 0, CancellationToken.None);
            result.Outcome.Should().Be(SegmentWaitOutcome.Failed);
        }
        finally
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        await engine.CloseAsync(set);
    }

    [Fact]
    public async Task A_source_changed_on_disk_fails_its_requests_and_is_reported()
    {
        // The executor found the file on disk is not the version the work names.
        var executor = new ChangedSourceExecutor();
        await using var engine = Engine(executor, _cache);
        var changed = new List<PlaybackInput>();
        engine.SourceChanged += changed.Add;
        var set = engine.Open(RungRequest(CopyPlan()));
        using var result = await engine.GetSegmentAsync(set, set.Video[0], 0, CancellationToken.None);
        result.Outcome.Should().Be(SegmentWaitOutcome.Failed);
        await WaitUntilAsync(() => changed.Count > 0, "the engine reports the changed source");
        changed[0].Version.FileId.Should().Be(1);
        await engine.CloseAsync(set);
    }

    private sealed class ChangedSourceExecutor : IChunkExecutor
    {
        public string Name => "changed";

        public Task<ChunkOutcome> ExecuteAsync(ChunkWork work, ISegmentSink primary, ISegmentSink? secondary, CancellationToken cancellationToken)
            => Task.FromResult(ChunkOutcome.Changed("the source file changed on disk"));
    }

    /******************************************************************
     *  Far requests, the demand window and first-chunk priority
     ******************************************************************/

    /// <summary> Opens a rung session, produces its first chunk and returns the encode-ahead chunk that follows. </summary>
    private async Task<(PlaybackStreamSet Set, FakeRun Ahead)> StartAndWaitForEncodeAheadAsync(PlaybackEngine engine, string owner = "ps_test")
    {
        var set   = engine.Open(RungRequest(CopyPlan(), owner: owner));
        var first = await WaitForRunAsync(r => r.Work.Primary.Key == set.Video[0].Key && r.Work.Start == 0);
        var get0  = engine.GetSegmentAsync(set, set.Video[0], 0, CancellationToken.None);
        await first.WriteAsync(0);
        first.Complete();
        (await get0).Dispose();
        var ahead = await WaitForRunAsync(r => r.Work.Primary.Key == set.Video[0].Key && r.Work.Start == 1 && !r.Cancelled);
        return (set, ahead);
    }

    [Fact]
    public async Task A_request_outside_every_window_waits_and_never_preempts_encode_ahead()
    {
        // A request past the window is buffer-ahead or stale
        // and waits at the lowest priority; only a request inside its window may stop another job.
        await using var engine = Engine(_executor, _cache, transcodeSlots: 1, configure: o => o.ImplicitSeekAfterSeconds = 0);
        var (set, ahead) = await StartAndWaitForEncodeAheadAsync(engine);
        using var abort = new CancellationTokenSource();
        var far = engine.GetSegmentAsync(set, set.Video[0], 50, abort.Token);                  // t = 250 s, window ends at 130 s
        await Task.Delay(500);
        ahead.Cancelled.Should().BeFalse("a far request never preempts");
        engine.GetMetrics().Counters.Preempted.Should().Be(0);
        _executor.Runs.Should().NotContain(r => r.Work.Start == 50, "it waits for a free slot");
        abort.Cancel();
        await FluentActions.Awaiting(() => far).Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task A_far_request_is_not_a_first_chunk_and_never_holds_back_the_sessions_encode_ahead()
    {
        // An urgent far request must not become a small first chunk that, until it writes, holds back the session's own
        // encode-ahead for the position being watched.
        await using var engine = Engine(_executor, _cache, transcodeSlots: 2,
                                        configure: o => { o.ImplicitSeekAfterSeconds = 0; o.WindowAheadSeconds = 12; o.SeekJumpSeconds = 1000; });
        var (set, ahead) = await StartAndWaitForEncodeAheadAsync(engine);
        using var abort = new CancellationTokenSource();
        var far = engine.GetSegmentAsync(set, set.Video[0], 50, abort.Token);
        var farRun = await WaitForRunAsync(r => r.Work.Start == 50);             // the second slot
        farRun.Work.End.Should().BeGreaterThan(51, "buffer-ahead past the window gets an ordinary chunk, not a first chunk");
        for (var n = 1; n < 7; n++) await ahead.WriteAsync(n);
        ahead.Complete();
        engine.ReportProgress(set, 25, PlaybackClientState.Paused);             // segment 7 enters the window
        await WaitForRunAsync(r => r.Work.Start == 7 && !r.Cancelled);          // while the far chunk has written nothing
        abort.Cancel();
        await FluentActions.Awaiting(() => far).Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task A_request_two_minutes_ahead_is_inside_the_window_the_player_buffers_and_is_urgent()
    {
        // hls.js buffers 120 s ahead, so the window reaches 130 s. A request
        // at 125 s is in the window — urgent — and takes the only slot from encode-ahead that is due later.
        await using var engine = Engine(_executor, _cache, transcodeSlots: 1, configure: o => o.ImplicitSeekAfterSeconds = 0);
        var (set, ahead) = await StartAndWaitForEncodeAheadAsync(engine);
        var get = engine.GetSegmentAsync(set, set.Video[0], 25, CancellationToken.None);       // t = 125 s
        await WaitUntilAsync(() => ahead.Cancelled, "the in-window request preempts encode-ahead");
        engine.GetMetrics().Counters.Preempted.Should().Be(1);
        var run = await WaitForRunAsync(r => r.Work.Start == 25);
        await run.WriteAsync(25);
        using var result = await get;
        result.Outcome.Should().Be(SegmentWaitOutcome.Ready);
    }

    [Fact]
    public async Task A_first_chunk_holds_back_only_its_own_sessions_encode_ahead()
    {
        // While a session's first chunk has written nothing, that
        // session's encode-ahead waits (the first segment gets the CPU), but another session's encode-ahead does not.
        await using var engine = Engine(_executor, _cache, transcodeSlots: 3);
        var set   = engine.Open(RungRequest(CopyPlan(), start: 100, owner: "ps_new"));
        var first = await WaitForRunAsync(r => r.Work.Primary.Key == set.Video[0].Key && r.Work.Start == 20);
        first.Work.End.Should().Be(21, "a first chunk");
        var other      = engine.Open(RungRequest(CopyPlan(), owner: "ps_other"));
        var otherFirst = await WaitForRunAsync(r => r.Work.Primary.Key == other.Video[0].Key && r.Work.Start == 0);
        var get0 = engine.GetSegmentAsync(other, other.Video[0], 0, CancellationToken.None);
        await otherFirst.WriteAsync(0);
        otherFirst.Complete();
        (await get0).Dispose();
        // The other session's encode-ahead starts while this session's first chunk has written nothing …
        await WaitForRunAsync(r => r.Work.Primary.Key == other.Video[0].Key && r.Work.Start == 1 && !r.Cancelled);
        // … this session's own encode-ahead (a free slot is there) waits for its first segment.
        await Task.Delay(300);
        _executor.Runs.Should().NotContain(r => r.Work.Primary.Key == set.Video[0].Key && r.Work.Start == 21, "its own encode-ahead waits");
        var get = engine.GetSegmentAsync(set, set.Video[0], 20, CancellationToken.None);
        await first.WriteAsync(20);
        first.Complete();
        (await get).Dispose();
        await WaitForRunAsync(r => r.Work.Primary.Key == set.Video[0].Key && r.Work.Start == 21);
    }

    [Fact]
    public async Task An_encode_ahead_chunk_started_at_the_window_edge_finishes_instead_of_churning()
    {
        // A chunk made when its first segment entered the window writes about two segments, then loses demand for the rest
        // (past the window end); it must not be stopped only for a new chunk to re-encode it from its chunk start moments later.
        await using var engine = Engine(_executor, _cache, transcodeSlots: 2, configure: o => { o.WindowAheadSeconds = 12; o.ImplicitSeekAfterSeconds = 0; });
        var (set, ahead) = await StartAndWaitForEncodeAheadAsync(engine);
        (ahead.Work.Start, ahead.Work.End).Should().Be((1, 7), "about 30 s: segments 1–6, of which only 1–2 are in the 12 s window");
        await ahead.WriteAsync(1);
        await ahead.WriteAsync(2);
        await Task.Delay(400);                                                  // several ticks with segments 3–6 outside the window
        ahead.Cancelled.Should().BeFalse("the chunk keeps going within the slack past the window end");
        for (var n = 3; n < 7; n++) await ahead.WriteAsync(n);
        ahead.Complete();
        for (var n = 1; n < 7; n++) engine.StateOf(set, set.Video[0], n).Should().Be(SegmentState.Ready);
        _executor.Covering(set.Video[0].Key, 3).Should().Be(1, "no segment was encoded twice");

        // A seek far away still stops encode-ahead that nobody needs.
        engine.ReportProgress(set, 30, PlaybackClientState.Paused);
        var next = await WaitForRunAsync(r => r.Work.Start == 7 && !r.Cancelled);
        engine.ReportProgress(set, 250, PlaybackClientState.Paused);
        await WaitUntilAsync(() => next.Cancelled, "a seek away stops it");
    }

    private async Task<FakeRun> WaitForRunAsync(Func<FakeRun, bool> match)
    {
        FakeRun? found = null;
        await WaitUntilAsync(() => (found = _executor.Runs.FirstOrDefault(match)) != null, "a matching run starts");
        return found!;
    }

    private readonly List<Task> _pacedWrites = [];

    private string Cache(string label) => Path.Combine(_cache, label);

    /// <summary> A 300 s Direct Stream stream set: the copied video and a copied AAC track (two runs; one with single demux). </summary>
    private static PlaybackStreamSetRequest DirectStream(string owner, int fileId) => new()
    {
        OwnerId = owner, Input = EngineTestSupport.Input(fileId), Plan = EngineTestSupport.CopyPlan(60, 5), FfmpegSignature = "ffmpeg test",
        Video = [new VideoRenditionRequest("orig", Copy: new VideoCopySpec())],
        Audio = [new AudioRenditionSpec { StreamIndex = 1, Mode = AudioRenditionMode.Copy }],
    };

    /// <summary> A 300 s Direct Stream stream set of the copied video only (one run). </summary>
    private static PlaybackStreamSetRequest VideoOnly(string owner, int fileId) => DirectStream(owner, fileId) with { Audio = [] };

    private static bool Paced(PlaybackEngine engine, FakeRun run) => engine.GetMetrics().Jobs.Any(j => j.Id == run.Work.Id && j.Paced);

    /// <summary>
    ///     Writes <paramref name="run"/>'s segments from <paramref name="from"/> on until its sink paces it at the session's window
    ///     end (the scheduler marks it paced: the real signal, no timing).
    /// </summary>
    private async Task FillUntilPacedAsync(PlaybackEngine engine, FakeRun run, int from)
    {
        for (var n = from; n < run.Work.End; n++)
        {
            var write = run.WriteAsync(n);
            await EngineTestSupport.WaitUntilAsync(() => write.IsCompleted || Paced(engine, run), $"segment {n} written or the run paced");
            if (!write.IsCompleted)
            {
                _pacedWrites.Add(write);
                return;
            }
            await write;
        }
        throw new InvalidOperationException("The run reached its end without being paced.");
    }

    /// <summary> Starts a Direct Stream session: its video and audio runs start, write segment 0 (served), then pace. </summary>
    private async Task<(PlaybackStreamSet Set, FakeRun[] Runs)> PlayAsync(PlaybackEngine engine, FakeChunkExecutor fake, string owner, int fileId)
    {
        var set = engine.Open(DirectStream(owner, fileId));
        var video = engine.GetSegmentAsync(set, set.Video[0], 0, CancellationToken.None);
        var audio = engine.GetSegmentAsync(set, set.Audio[0], 0, CancellationToken.None);
        var runs = new[] { await fake.NextAsync(), await fake.NextAsync() };
        runs.Select(r => r.Work.Primary.Key).Should().BeEquivalentTo([set.Video[0].Key, set.Audio[0].Key], $"{owner}'s video and audio runs start at once");
        foreach (var run in runs) await run.WriteAsync(0);
        using (var v = await video) v.Outcome.Should().Be(SegmentWaitOutcome.Ready);
        using (var a = await audio) a.Outcome.Should().Be(SegmentWaitOutcome.Ready);
        foreach (var run in runs) await FillUntilPacedAsync(engine, run, 1);
        return (set, runs);
    }

    [Fact]
    public async Task Paced_runs_hold_no_copy_slot_so_every_session_playing_a_long_title_gets_its_first_segments()
    {
        // The many-sessions case in miniature (SchedulerLimits(2, 2)): three Direct Stream sessions of 300 s titles. Each session's
        // two runs fill its window and pace; if paced runs held both copy slots for the session's whole life, the second session's
        // runs would never start and its first segment would wait for the first session to end.
        var fake = new FakeChunkExecutor();
        await using var engine = EngineTestSupport.Engine(fake, Cache("three"), transcodeSlots: 2, copySlots: 2);
        var sessions = new List<(PlaybackStreamSet Set, FakeRun[] Runs)>();
        for (var i = 0; i < 3; i++) sessions.Add(await PlayAsync(engine, fake, $"ps_copy_{i}", fileId: 10 + i));

        var metrics = engine.GetMetrics();
        metrics.RunningCopyRuns.Should().Be(6, "every session keeps its runs alive");
        metrics.PacedRuns.Should().Be(6, "all of them wait at their window end");
        metrics.CopySlots.Should().Be(2);
        metrics.QueuedJobs.Should().Be(0);
        metrics.Counters.RunsEvicted.Should().Be(0, "far below the resident cap");
        foreach (var (set, _) in sessions) await engine.CloseAsync(set);
    }

    [Fact]
    public async Task A_burst_of_starts_gets_every_first_segment_before_any_run_reads_far_ahead_while_a_viewer_waits()
    {
        // 20 Direct Stream starts at once against SchedulerLimits(2, 8). Each run fills its window (130 s here) before it paces, one
        // segment per round — "slowly", as the test writes for it. The 8 producing runs must not hold their slots for that whole fill
        // while 12 viewers wait for their first segment (10–11 of 20 would wait 5–25 s live): a run more than
        // CopyContentionAheadSeconds (30 s) past its playhead pauses while a viewer waits, so no run writes past 35 s (the segment
        // that crosses 30 s) until every first segment is served. No clock: the test writes.
        var fake = new FakeChunkExecutor();
        await using var engine = EngineTestSupport.Engine(fake, Cache("burst"), transcodeSlots: 2, copySlots: 8,
                                                          configure: o =>
                                                          {
                                                              o.SegmentWaitTimeout = TimeSpan.FromMinutes(5);
                                                              // No real-clock early answer — the test writes, and a first segment answered
                                                              // "preparing" by a loaded host's clock is not the outcome this test judges.
                                                              o.PreparingAnswerAfter = TimeSpan.FromMinutes(5);
                                                              o.NeedNowHoldBound = TimeSpan.FromMinutes(5);
                                                          });
        var sets = Enumerable.Range(0, 20).Select(i => engine.Open(VideoOnly($"ps_burst_{i}", fileId: 300 + i))).ToList();
        var firsts = sets.Select(set => engine.GetSegmentAsync(set, set.Video[0], 0, CancellationToken.None)).ToList();
        var next = new Dictionary<FakeRun, int>();
        var writes = new Dictionary<FakeRun, Task>();
        var farthest = 0;
        while (firsts.Any(f => !f.IsCompleted))
        {
            var wrote = false;
            // Every run the scheduler started has reached the executor before the round is taken (a run reaching it late on a loaded
            // host would be skipped by the round while older runs write on past 30 s), and new runs' first segments go first.
            await EngineTestSupport.WaitUntilAsync(() => fake.Runs.Count >= engine.GetMetrics().Counters.CopyRunsStarted, "every started run reached the executor");
            var round = fake.Runs.OrderBy(r => next.ContainsKey(r) ? 1 : 0).ToArray();
            foreach (var run in round)
            {
                if (run.Cancelled || (writes.TryGetValue(run, out var open) && !open.IsCompleted)) continue;   // paced in its sink
                var n = next.GetValueOrDefault(run, run.Work.Start);
                if (n >= run.Work.End) continue;
                if (firsts.Any(f => !f.IsCompleted)) farthest = Math.Max(farthest, n);
                var write = run.WriteAsync(n);
                next[run] = n + 1;
                writes[run] = write;
                wrote = true;
                await EngineTestSupport.WaitUntilAsync(() => write.IsCompleted || Paced(engine, run), $"segment {n} of run {run.Work.Id} written or paced");
            }
            if (!wrote)
            {
                // Every run of this round is paced: the scheduler starts a queued one — counted against the round's own snapshot, as a
                // run may have started while the round wrote (counted after the round, it could wait for one more that never comes)
                // — or resumes a paced one once no viewer waits.
                bool Resumed() => round.Any(r => !r.Cancelled && writes.TryGetValue(r, out var w) && w.IsCompleted && next.GetValueOrDefault(r, r.Work.Start) < r.Work.End);
                await EngineTestSupport.WaitUntilAsync(() => fake.Runs.Count > round.Length || Resumed() || firsts.All(f => f.IsCompleted),
                                                       "a queued run starts once read-ahead paused");
            }
        }
        foreach (var first in firsts)
            using (var segment = await first) segment.Outcome.Should().Be(SegmentWaitOutcome.Ready);
        fake.Runs.Should().HaveCount(20, "one run per session, each started once");
        (farthest * 5).Should().BeLessThanOrEqualTo(30 + 5, "no run read further ahead than 30 s (plus the segment that crosses it) while a viewer waited");
        engine.GetMetrics().Counters.CopyContentions.Should().BeGreaterThan(0);
        foreach (var write in writes.Values.Where(w => !w.IsCompleted)) _pacedWrites.Add(write);
        foreach (var set in sets) await engine.CloseAsync(set);
    }

    [Fact]
    public async Task At_the_resident_cap_a_queued_run_stops_the_run_paced_longest_instead_of_waiting_for_a_session_to_end()
    {
        // Resident cap 2: the first session's two runs fill it and pace. The second session's two runs (its window primes both)
        // each stop one paced run and start at once — before the fix they waited, with no deadline, for the first session to end.
        var fake = new FakeChunkExecutor();
        await using var engine = EngineTestSupport.Engine(fake, Cache("evict"), copySlots: 8, residentRuns: 2);
        var (first, firstRuns) = await PlayAsync(engine, fake, "ps_evict_a", fileId: 20);
        var (second, secondRuns) = await PlayAsync(engine, fake, "ps_evict_b", fileId: 21);

        firstRuns.Should().OnlyContain(r => r.Cancelled, "each queued run stopped one paced run of the first session");
        secondRuns.Should().OnlyContain(r => !r.Cancelled);
        engine.GetMetrics().Counters.RunsEvicted.Should().Be(2);
        engine.GetMetrics().RunningCopyRuns.Should().Be(2, "never more live processes than the cap");
        // The first session keeps the segments it has: nothing of it is lost but two waiting processes.
        engine.StateOf(first, first.Video[0], 1).Should().Be(SegmentState.Ready);
        engine.GetAdmission().CanStartRuns(1).Should().BeFalse("4 runs needed by the open sessions, 2 allowed: a third session is refused at create");
        await engine.CloseAsync(first);
        await engine.CloseAsync(second);
    }

    [Fact]
    public async Task Admission_counts_the_runs_the_open_sessions_need_and_a_PATCH_replaced_set_needs_none()
    {
        var fake = new FakeChunkExecutor();
        await using var engine = EngineTestSupport.Engine(fake, Cache("demand"), residentRuns: 3);
        var (first, _) = await PlayAsync(engine, fake, "ps_demand_a", fileId: 30);
        var admission = engine.GetAdmission();
        admission.ResidentSlots.Should().Be(3);
        admission.ResidentDemand.Should().Be(2, "a copied video and its audio, two runs without single demux");
        admission.CanStartRuns(1).Should().BeTrue();
        admission.CanStartRuns(2).Should().BeFalse("a second Direct Stream session's two runs would not fit: refused at create, not admitted to wait");
        admission.CanStartRuns(0).Should().BeTrue("Direct Play needs no run");

        // A second set of the same renditions (another session of the same title) at the same position shares their runs: no new
        // demand. One 250 s later cannot (more than a run's window and reach) — one run per playhead cluster.
        var twin = engine.Open(DirectStream("ps_demand_b", 30));
        engine.GetAdmission().ResidentDemand.Should().Be(2);
        var later = engine.Open(DirectStream("ps_demand_c", 30) with { StartSeconds = 250 });
        engine.GetAdmission().ResidentDemand.Should().Be(4, "a session of the same title 250 s later needs runs of its own");
        engine.GetAdmission().CanStartRuns(1).Should().BeFalse("4 needed, 3 allowed");
        await engine.CloseAsync(later);
        engine.GetAdmission().ResidentDemand.Should().Be(2);
        engine.Retire(first);
        engine.GetAdmission().ResidentDemand.Should().Be(2, "the twin still needs them");
        await engine.CloseAsync(twin);
        engine.GetAdmission().ResidentDemand.Should().Be(0, "a set a PATCH replaced only answers requests: it needs no run of its own");
        await engine.CloseAsync(first);
    }

    [Fact]
    public async Task A_Direct_Stream_session_of_an_AAC_source_is_one_single_demux_run()
    {
        // The copied AAC track rides on the copied video's run, as an encoded track does.
        if (OperatingSystem.IsWindows()) return;
        var fake = new FakeChunkExecutor();
        await using var engine = EngineTestSupport.Engine(fake, Cache("single"), configure: o => o.SingleDemuxDirectStream = true);
        var set = engine.Open(DirectStream("ps_single", 40));
        var pending = engine.GetSegmentAsync(set, set.Video[0], 0, CancellationToken.None);
        var run = await fake.NextAsync();
        run.Work.Primary.Key.Should().Be(set.Video[0].Key);
        run.Work.Secondary.Should().NotBeNull("the copied AAC track is the run's second output");
        run.Work.Secondary!.Audio!.Mode.Should().Be(AudioRenditionMode.Copy);
        run.Work.Secondary.Key.Should().Be(set.Audio[0].Key);
        engine.GetAdmission().ResidentDemand.Should().Be(1, "one process for the session");
        await run.WriteAsync(0);
        await run.WriteAsync(0, secondary: true);
        (await pending).Dispose();
        using (var audio = await engine.GetSegmentAsync(set, set.Audio[0], 0, CancellationToken.None)) audio.Outcome.Should().Be(SegmentWaitOutcome.Ready);
        fake.Runs.Should().ContainSingle("no separate audio run");
        await engine.CloseAsync(set);
    }

    // One session runs two encodes and an audio run at once, as intended. Encode-ahead fills every free transcode slot inside the
    // session's window (the global PlaybackLocalMaxConcurrency, never more), the AAC audio run takes a copy slot, the session's jobs
    // stay within MaxInFlightPerSession, and another session's first chunk takes a slot from that encode-ahead at once.
    [Fact]
    public async Task A_lone_session_encodes_ahead_on_every_free_slot_and_yields_one_to_another_sessions_first_chunk()
    {
        await using var engine = Engine(_executor, _cache, transcodeSlots: 2, configure: o => o.LaterChunkSeconds = 5);
        var maxRunning = 0;
        void Sample() => maxRunning = Math.Max(maxRunning, engine.GetMetrics().RunningTranscodeJobs);
        var plan = CopyPlan();
        var a = engine.Open(new PlaybackStreamSetRequest
        {
            OwnerId = "ps_lone", Input = Input(51), Plan = plan, FfmpegSignature = "ffmpeg test",
            Video = [new VideoRenditionRequest("360", Transcode: Rung())],
            Audio = [new AudioRenditionSpec { StreamIndex = 1, Mode = AudioRenditionMode.Aac }],
            InitialAudioStreamIndex = 1,
        });
        var first = await WaitForRunAsync(r => r.Work.Primary.Key == a.Video[0].Key && r.Work.Start == 0);
        var get0 = engine.GetSegmentAsync(a, a.Video[0], 0, CancellationToken.None);
        await first.WriteAsync(0);
        first.Complete();
        (await get0).Dispose();

        // Its window wants 26 more segments: two encode-ahead chunks run (both slots), two more wait (the session's 4), and its
        // audio rendition's AAC run runs beside them on a copy slot. The scheduler counts a job running as it starts it, before its
        // run reaches the executor on the thread pool — wait for the two runs themselves (the scheduler's action), then read the
        // counters; a read of the executor between the two can find none.
        await _executor.WhenStartedAsync(r => r.Work.Primary.Key == a.Video[0].Key && r.Work.Start > 0, count: 2);
        await WaitUntilAsync(() => { Sample(); var m = engine.GetMetrics(); return m.RunningTranscodeJobs == 2 && m.RunningCopyRuns >= 1; },
                             "two encodes and the audio run of one session");
        var metrics = engine.GetMetrics();
        metrics.Jobs.Where(j => j.Status == "running" && j.Kind == RenditionKind.VideoTranscode).Select(j => j.Owner).Should().Equal("ps_lone", "ps_lone");
        metrics.Jobs.Count(j => j.Owner == "ps_lone").Should().BeLessThanOrEqualTo(4, "MaxInFlightPerSession");
        var ahead = _executor.Runs.Where(r => r.Work.Primary.Key == a.Video[0].Key && r.Work.Start > 0 && !r.Outcome.IsCompleted).ToList();
        ahead.Should().HaveCount(2);

        // Another session opens: its first chunk takes a slot from the lone session's encode-ahead (the later one) at once.
        var b = engine.Open(RungRequest(plan, owner: "ps_new", fileId: 52));
        var bFirst = await WaitForRunAsync(r => r.Work.Primary.Key == b.Video[0].Key && r.Work.Start == 0);
        Sample();
        ahead.OrderByDescending(r => r.Work.Start).First().Cancelled.Should().BeTrue("the later encode-ahead chunk was preempted");
        ahead.OrderBy(r => r.Work.Start).First().Cancelled.Should().BeFalse("the nearer one keeps running");
        for (var i = 0; i < 20; i++) { Sample(); await Task.Delay(20); }
        maxRunning.Should().BeLessThanOrEqualTo(2, "never more encodes than the transcode slots, whoever runs them");
        foreach (var run in _executor.Runs.Where(r => !r.Outcome.IsCompleted)) run.Fail("test over");
        bFirst.Cancelled.Should().BeFalse();
    }

    private static KeyframeIndex Index(params double[] keyframes) => new()
    {
        FileId = 1, Size = 1, Mtime = 1, Source = KeyframeIndexSource.PacketScan, Keyframes = keyframes,
    };

    private double _clock = 1000;

    private double Clock => Volatile.Read(ref _clock);

    private void Advance(double seconds) => Interlocked.Exchange(ref _clock, Volatile.Read(ref _clock) + seconds);

    private static SegmentPlan Dense() => SegmentPlanner.Plan(Index(Enumerable.Range(0, 900).Select(i => i * 4.0).ToArray()), 3600, SegmentPlanMode.Fixed, 24);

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

    [Fact]
    public async Task A_rendition_that_always_fails_starts_a_bounded_number_of_producers()
    {
        // Every producer fails at once, a viewer keeps playing for 20 minutes (scheduler clock). Each "keeps failing" pause doubles (10,
        // 20, 40 … up to 5 min) until a segment is made: a fixed 10 s pause would start about 6 producers per 20 s, ≈ 350 here.
        var fake = new FakeChunkExecutor { AutoFail = "synthetic: never works" };
        await using var engine = EngineTestSupport.Engine(fake, Cache("bounded"), configure: o =>
        {
            o.Clock = () => Clock;
            o.SegmentWaitTimeout = TimeSpan.FromSeconds(30);
        });
        var plan = SegmentPlanner.Plan(Index(Enumerable.Range(0, 900).Select(i => i * 4.0).ToArray()), 3600, SegmentPlanMode.Fixed, 24);
        var set = engine.Open(EngineTestSupport.RungRequest(plan, start: 600, owner: "ps_bounded"));
        engine.ReportProgress(set, 600, PlaybackClientState.Playing);
        for (var t = 0; t < 1200; t += 2)
        {
            Advance(2);
            engine.ReportProgress(set, 600, PlaybackClientState.Playing);   // the viewer waits at 600 s
            engine.Tick();
            await EngineTestSupport.WaitUntilAsync(() => engine.GetMetrics().Jobs.All(j => j.Status != "running"), "the failed producer finished");
        }
        var started = fake.Runs.Count;
        started.Should().BeGreaterThan(6, "it is retried");
        // Pauses 10, 20, 40, 80, 160, 300, 300, 300 (+ the segments' own 10 s cool-downs): at most 9 episodes of 2 × FailureLimit producers.
        started.Should().BeLessThanOrEqualTo(9 * 2 * new PlaybackEngineOptions().FailureLimit, "a bounded number of producers per hour");
        await engine.CloseAsync(set);
    }

    [Fact]
    public async Task An_init_written_by_a_chunk_that_found_no_frame_is_not_kept()
    {
        // A chunk seeking a preroll without an index found no frame: ffmpeg wrote its header anyway — an init of an encoder that never saw
        // a frame — and ended. Stored as the rendition's init and served, it would fail every later chunk "InitIncompatible" (seen
        // live, after the index arrived). It counts only once its chunk writes a segment.
        var fake = new FakeChunkExecutor();
        await using var engine = EngineTestSupport.Engine(fake, Cache("frameless-init"), configure: o => o.SegmentWaitTimeout = TimeSpan.FromSeconds(10));
        var plan = SegmentPlanner.Plan(null, 1300, SegmentPlanMode.Fixed, 24, seekBySearch: true);
        var set = engine.Open(EngineTestSupport.RungRequest(plan, start: 1000, owner: "ps_frameless"));
        var init = engine.GetInitAsync(set, set.Video[0], CancellationToken.None);
        var segment = engine.GetSegmentAsync(set, set.Video[0], 250, CancellationToken.None);
        var blind = await fake.NextAsync();
        var info = Snacks.MediaServer.Playback.Fmp4.Fmp4InitParser.Parse(SomeInit);
        (await blind.Primary.WriteInitAsync(SomeInit, info, CancellationToken.None)).Should().Be(InitWriteOutcome.Written);
        await Task.Delay(200);
        init.IsCompleted.Should().BeFalse("not served before a segment was written against it");
        blind.Complete();                                         // no segment: it found no frame
        var initPath = Path.Combine(engine.Cache.RenditionDirectory(set.Video[0].Key), "init.mp4");
        await EngineTestSupport.WaitUntilAsync(() => !File.Exists(initPath), "the frameless init is deleted");

        var next = await fake.NextAsync(TimeSpan.FromSeconds(10));
        (await next.Primary.WriteInitAsync(SomeInit, info, CancellationToken.None)).Should().Be(InitWriteOutcome.Written, "the next chunk writes the init afresh");
        await next.WriteAsync(next.Work.Start);
        using (var answer = await init) answer.Outcome.Should().Be(SegmentWaitOutcome.Ready, "served once a segment was written against it");
        File.Exists(initPath).Should().BeTrue();
        _ = segment.ContinueWith(t => t.Exception, TaskScheduler.Default);
        await engine.CloseAsync(set);
    }

    [Fact]
    public async Task A_rendition_that_keeps_failing_is_never_paused_longer_than_the_cap()
    {
        // The pause doubles per episode without a produced segment — up to MaxFailureCooldown: the longest gap between two producers stays
        // within the cap plus a segment's own cool-down (uncapped it would reach minutes, then hours).
        var fake = new FakeChunkExecutor { AutoFail = "synthetic: never works" };
        await using var engine = EngineTestSupport.Engine(fake, Cache("cap"), configure: o =>
        {
            o.Clock = () => Clock;
            o.SegmentWaitTimeout = TimeSpan.FromSeconds(30);
            o.FailureCooldown = TimeSpan.FromSeconds(10);
            o.MaxFailureCooldown = TimeSpan.FromSeconds(40);
        });
        var set = engine.Open(EngineTestSupport.RungRequest(Dense(), start: 600, owner: "ps_cap"));
        var starts = new List<double>();
        var seen = 0;
        for (var t = 0; t < 900; t += 2)
        {
            Advance(2);
            engine.ReportProgress(set, 600, PlaybackClientState.Playing);
            engine.Tick();
            await EngineTestSupport.WaitUntilAsync(() => engine.GetMetrics().Jobs.All(j => j.Status != "running"), "the failed producer finished");
            for (; seen < fake.Runs.Count; seen++) starts.Add(Clock);
        }
        starts.Should().HaveCountGreaterThan(20, "it keeps being retried");
        var gaps = starts.Zip(starts.Skip(1), (a, b) => b - a).ToList();
        gaps.Max().Should().BeLessThanOrEqualTo(40 + 10 + 4, "no pause past MaxFailureCooldown (plus a segment's cool-down and the test's 2 s steps)");
        gaps.Count(g => g >= 38).Should().BeGreaterThan(5, "the pause reached the cap and stayed there");
        await engine.CloseAsync(set);
    }

    private readonly List<Task> _leftovers = [];

    private readonly ManualHoldTime _hold = new();

    private void Leave(Task task) => _leftovers.Add(task);

    private static SegmentPlan Plan(params double[] keyframes) => SegmentPlanner.Plan(Index(keyframes), 3700, SegmentPlanMode.Fixed, 24);

    private static SegmentPlan OneKeyframe() => Plan(0);

    /// <summary> Two transcoded rungs: 720 (opened first: open primes it) and 360. </summary>
    private static PlaybackStreamSetRequest TwoRungs(SegmentPlan plan, double start, string owner, int fileId = 1) => new()
    {
        OwnerId = owner, Input = EngineTestSupport.Input(fileId), Plan = plan, FfmpegSignature = "ffmpeg test", StartSeconds = start,
        Video =
        [
            new VideoRenditionRequest("720", Transcode: new VideoTranscodeSpec { Encoder = PlaybackEncoders.Libx264, Width = 1280, Height = 720, Bitrate = 3_000_000, Level = "3.1" }),
            new VideoRenditionRequest("360", Transcode: EngineTestSupport.Rung()),
        ],
    };

    /// <summary> The test engine: real-time holds of 3 s with the early mark at 0.2 s, the scheduler on the test's clock. </summary>
    private PlaybackEngine RealHoldEngine(FakeChunkExecutor fake, string label, int slots = 4, Action<PlaybackEngineOptions>? configure = null)
        => EngineTestSupport.Engine(fake, Cache(label), transcodeSlots: slots, configure: o =>
        {
            o.Clock = () => Clock;
            o.StallTimeout = TimeSpan.FromSeconds(600);
            o.SegmentWaitTimeout = TimeSpan.FromSeconds(3);
            o.PreparingAnswerAfter = TimeSpan.FromMilliseconds(200);
            configure?.Invoke(o);
        });

    private static async Task<FakeRun> NextForAsync(FakeChunkExecutor fake, string key)
    {
        while (true)
        {
            var run = await fake.NextAsync();
            if (run.Work.Primary.Key == key) return run;
        }
    }

    private static FakeRun? Live(FakeChunkExecutor fake, string key) => fake.Runs.LastOrDefault(r => r.Work.Primary.Key == key && !r.Cancelled && !r.Outcome.IsCompleted);

    private static async Task DroppedAsync(Task<PlaybackFileResult> request)
    {
        try { (await request).Dispose(); }
        catch (OperationCanceledException) { /* dropped */ }
    }

    private void Ticks(PlaybackEngine engine, int times, double step = 0)
    {
        for (var i = 0; i < times; i++)
        {
            if (step > 0) Advance(step);
            engine.Tick();
        }
    }

    /// <summary> Answers <paramref name="request"/> with how long (real time) it took. </summary>
    private static async Task<(PlaybackFileResult Answer, double Seconds)> TimedAsync(Func<Task<PlaybackFileResult>> request)
    {
        var watch = Stopwatch.StartNew();
        var answer = await request();
        return (answer, watch.Elapsed.TotalSeconds);
    }

    /// <summary> <see cref="SomeInit"/> with another modification time: another producer's init (another hash), the same track. </summary>
    private static readonly byte[] OtherInit = Changed(SomeInit);

    private static byte[] Changed(byte[] init)
    {
        var copy = (byte[])init.Clone();
        var mvhd = System.Text.Encoding.ASCII.GetBytes("mvhd");
        var at = Enumerable.Range(0, copy.Length - 4).First(i => copy.AsSpan(i, 4).SequenceEqual(mvhd));
        copy[at + 4 + 4 + 4 + 3] = 1;                            // version/flags, creation time, then the modification time's last byte
        return copy;
    }

    /******************************************************************
     *  An index scan that fails or finds nothing
     ******************************************************************/

    private static SegmentPlan Unindexed() => SegmentPlanner.Plan(null, 1300, SegmentPlanMode.Fixed, 24, seekBySearch: true);

    /// <summary> Whether <paramref name="run"/> makes segment <paramref name="n"/> of <paramref name="key"/>. </summary>
    private static bool Covers(FakeRun run, string key, int n) => run.Work.Primary.Key == key && run.Work.Start <= n && n < run.Work.End;

    /******************************************************************
     *  Yields, polls, the grace range, placement and stopping producers
     ******************************************************************/

    /// <summary> Another viewer made the 360 rung's segments 400–409 at 1600 s (in the cache, its run gone). </summary>
    private async Task PrefetchLowAsync(PlaybackEngine engine, FakeChunkExecutor fake, string owner)
    {
        var earlier = engine.Open(EngineTestSupport.RungRequest(OneKeyframe(), start: 1600, owner: owner + "_earlier"));
        var made = engine.GetSegmentAsync(earlier, earlier.Video[0], 400, CancellationToken.None);
        var prefetch = await fake.NextAsync();
        for (var n = 400; n < 410; n++) await prefetch.WriteAsync(n);
        (await made).Dispose();
        await engine.CloseAsync(earlier);
        await EngineTestSupport.WaitUntilAsync(() => engine.GetMetrics().Jobs.All(j => j.Owner != owner + "_earlier"), "the earlier viewer's run is gone");
    }

    /// <summary>
    ///     The viewer of <paramref name="set"/> (two rungs at 1600 s, its 720 lead <paramref name="high"/> running) gives up 720 and steps down to
    ///     the cached 360: 720's run is kept only by the lead grace from then on.
    /// </summary>
    private static async Task StepDownAsync(PlaybackEngine engine, PlaybackStreamSet set, CancellationTokenSource gaveUp, Task<PlaybackFileResult> top)
    {
        gaveUp.Cancel();
        await DroppedAsync(top);
        using var cached = await engine.GetSegmentAsync(set, set.Video[1], 400, CancellationToken.None);
        cached.Outcome.Should().Be(SegmentWaitOutcome.Ready, "the lower quality's segment is in the cache");
    }

    private static PlaybackStreamSetRequest RungFor(SegmentPlan plan, double start, string owner, int fileId, string encoder = PlaybackEncoders.Libx264) => new()
    {
        OwnerId = owner, Input = EngineTestSupport.Input(fileId), Plan = plan, FfmpegSignature = "ffmpeg test", StartSeconds = start,
        Video = [new VideoRenditionRequest("360", Transcode: EngineTestSupport.Rung() with { Encoder = encoder })],
    };

    /// <summary>
    ///     The test engine: the contract's hold bounds unless a test sets its own (the need-now bound 6 s, its early mark 5 s, the long hold
    ///     20 s), every hold on <see cref="_hold"/>, the scheduler on the test's clock, no stall stop.
    /// </summary>
    private PlaybackEngine SteppedHoldEngine(FakeChunkExecutor fake, string label, int slots = 4, Action<PlaybackEngineOptions>? configure = null)
        => EngineTestSupport.Engine(fake, Cache(label), transcodeSlots: slots, configure: o =>
        {
            o.Clock = () => Clock;
            o.HoldTime = _hold;
            o.StallTimeout = TimeSpan.FromSeconds(600);
            o.SegmentWaitTimeout = new PlaybackEngineOptions().SegmentWaitTimeout;
            configure?.Invoke(o);
        });

    /// <summary> Steps the hold (and, with <paramref name="clockToo"/>, the scheduler's clock) one second at a time, <paramref name="seconds"/> times. </summary>
    private async Task StepAsync(int seconds, bool clockToo, params Task[] requests)
    {
        for (var i = 0; i < seconds; i++)
        {
            if (clockToo) Advance(1);
            await _hold.StepAsync(1, requests);
        }
    }

    /// <summary>
    ///     Steps the hold one second at a time (the scheduler's clock too with <paramref name="clockToo"/>) until <paramref name="request"/> is
    ///     answered — at most <paramref name="limit"/> steps (then the test fails instead of waiting on a hold nobody steps) — and returns the
    ///     answer and the hold time it came at (seconds since the hold began).
    /// </summary>
    private async Task<(PlaybackFileResult Answer, double At)> AnswerAsync(Task<PlaybackFileResult> request, int limit = 25, bool clockToo = false)
    {
        var from = _hold.Seconds;
        await _hold.SettledAsync(request);
        for (var i = 0; i < limit && !request.IsCompleted; i++)
        {
            if (clockToo) Advance(1);
            await _hold.StepAsync(1, request);
        }
        request.IsCompleted.Should().BeTrue($"answered within {limit} s of hold");
        return (await request, _hold.Seconds - from);
    }

    /// <summary>
    ///     A producer measured: <paramref name="encoder"/>'s chunk on another file writes its first segment <paramref name="seconds"/> after it
    ///     starts and its second one second later, then stops (so its encode speed, 8 s of media in <paramref name="seconds"/> + 1 s, is recorded).
    /// </summary>
    private async Task MeasureFirstSegmentAsync(PlaybackEngine engine, FakeChunkExecutor fake, string encoder, double seconds, int fileId)
    {
        var set = engine.Open(RungFor(Dense(), 0, "ps_measure_" + fileId, fileId, encoder));
        var request = engine.GetSegmentAsync(set, set.Video[0], 0, CancellationToken.None);
        var run = await NextForAsync(fake, set.Video[0].Key);
        Advance(seconds);
        await run.WriteAsync(0);
        (await request).Dispose();
        Advance(1);
        await run.WriteAsync(1);
        await engine.CloseAsync(set);
    }

    /// <summary> A request answered by stepping the hold to <paramref name="limit"/>; asserts it was answered then, not before. </summary>
    private async Task<PlaybackFileResult> AnsweredAtAsync(Task<PlaybackFileResult> request, double expected, bool clockToo = false)
    {
        var (answer, at) = await AnswerAsync(request, clockToo: clockToo);
        at.Should().Be(expected, "the hold's answer time");
        return answer;
    }

    /******************************************************************
     *  The need-now class follows the viewer through seeks and stalls
     ******************************************************************/

    /// <summary>
    ///     One slot held by another viewer's lead. This viewer asks at its start (1600 s: that request sets its playhead), then — playing for
    ///     <paramref name="playFirst"/> s when set — reports <paramref name="state"/> at <paramref name="reported"/>, and a second later asks
    ///     for the segment 16 s past that. Steps hold and clock together; returns the hold time it was answered at (null: not within
    ///     <paramref name="limit"/> s).
    /// </summary>
    private async Task<double?> AnsweredAfterAsync(string label, double reported, PlaybackClientState state, int limit, double playFirst = 0,
                                                    double quietFirst = 0, double ahead = 16)
    {
        var fake = new FakeChunkExecutor();
        await using var engine = SteppedHoldEngine(fake, label, slots: 1, configure: o => o.ImplicitSeekAfterSeconds = 0);
        var holder = engine.Open(RungFor(OneKeyframe(), 1600, "ps_" + label + "_holder", fileId: 1));
        (await fake.NextAsync()).Work.Sequential.Should().BeTrue();
        var set = engine.Open(RungFor(Dense(), 1600, "ps_" + label, fileId: 2));
        using (var opening = new CancellationTokenSource())
        {
            var start = engine.GetSegmentAsync(set, set.Video[0], 400, opening.Token);   // the first request sets the playhead (1600 s)
            await _hold.SettledAsync(start);
            opening.Cancel();
            try { (await start).Dispose(); } catch (OperationCanceledException) { /* dropped */ }
        }
        if (playFirst > 0)
        {
            engine.ReportProgress(set, 1600, PlaybackClientState.Playing);
            Advance(playFirst);
        }
        engine.ReportProgress(set, reported, state);
        Advance(1 + quietFirst);
        var n = (int)((reported + ahead - 1600) / 4) + 400;
        var request = engine.GetSegmentAsync(set, set.Video[0], n, CancellationToken.None);
        await _hold.SettledAsync(request);
        double? at = null;
        var from = _hold.Seconds;
        for (var i = 0; i < limit && at == null; i++)
        {
            Advance(1);
            await _hold.StepAsync(1, request);
            if (request.IsCompleted) at = _hold.Seconds - from;
        }
        if (request.IsCompleted) (await request).Dispose();
        else Leave(request);
        await engine.CloseAsync(set);
        await engine.CloseAsync(holder);
        return at;
    }

    /******************************************************************
     *  No request the session needs now is held past the bound
     ******************************************************************/

    // Request holds on real time (RealHoldEngine): the hold bound of a request the session needs now, an index scan that fails or
    // finds nothing, the poll windows (every init/{n} 503, the cap, implicit seeks, the metric), the grace lead's yield, and the
    // encode estimate of another session's run. Fake executor; the scheduler's clock is the test's.
    [Fact]
    public async Task A_request_needed_now_whose_estimate_misses_the_bound_is_answered_preparing_at_the_early_mark_and_a_buffer_ahead_one_is_held()
    {
        // A lead that fits the 20 s hold still gets an early answer, or the player's own 8 s first-byte rule fires first and it steps down.
        // Here the long hold is 8 s and the bound 1.5 s: segment 400 (at the playhead) is ~4.3 s away — within the long hold, not the bound.
        // The holds run on the test's hold time (ManualHoldTime), stepped exactly — no real-time margin a load can eat.
        var fake = new FakeChunkExecutor();
        await using var engine = RealHoldEngine(fake, "hold-early", configure: o =>
        {
            o.HoldTime = _hold;
            o.SegmentWaitTimeout = TimeSpan.FromSeconds(8);
            o.NeedNowHoldBound = TimeSpan.FromSeconds(1.5);
            o.PreparingAnswerAfter = TimeSpan.FromSeconds(0.6);
            o.NeedNowSeconds = 2.5;                               // the clock moves 1 s with no report since the open — 401 is 3 s past the extrapolated playhead
        });
        var set = engine.Open(EngineTestSupport.RungRequest(OneKeyframe(), start: 1600, owner: "ps_hold_early"));
        var video = set.Video[0];
        var now = engine.GetSegmentAsync(set, video, 400, CancellationToken.None);
        var run = await fake.NextAsync();
        run.Primary.DecodeProgress(1500);
        Advance(1);
        run.Primary.DecodeProgress(1530);                         // 30×: 70 s of lead left ≈ 2.3 s, then the segment's 2 s encode
        var ahead = engine.GetSegmentAsync(set, video, 401, CancellationToken.None);   // 3 s past the playhead: buffer-ahead (NeedNowSeconds 2.5)
        await _hold.SettledAsync(now, ahead);
        await _hold.StepAsync(0.6, now, ahead);
        now.IsCompleted.Should().BeTrue("answered at the early mark (0.6 s), within the bound (1.5 s)");
        using (var answer = await now)
        {
            answer.Outcome.Should().Be(SegmentWaitOutcome.Timeout);
            answer.Reason.Should().Be(CapacityReasons.Preparing, "needed now, and its estimate does not fit the bound");
            answer.ReadyInSeconds.Should().BeApproximately(70 / 30.0 + 2, 0.2);
            answer.RetryAfter.Should().Be(TimeSpan.FromSeconds(Math.Clamp(Math.Ceiling(answer.ReadyInSeconds!.Value) - 2, 2, 10)), "its estimate less two seconds");
        }
        for (var i = 0; i < 2; i++) await _hold.StepAsync(1, ahead);
        ahead.IsCompleted.Should().BeFalse("a buffer-ahead request with an estimate within the long hold is held past the bound (the player has a buffer)");
        await run.WriteAsync(400);
        await run.WriteAsync(401);
        using (var ready = await ahead) ready.Outcome.Should().Be(SegmentWaitOutcome.Ready, "the hold's latency benefit: answered when it is there");
        engine.GetMetrics().Counters.EarlyPreparingAnswers.Should().Be(1);
        await engine.CloseAsync(set);
    }

    [Fact]
    public async Task A_request_needed_now_whose_estimate_fits_the_bound_is_held_until_its_segment_is_ready()
    {
        // The bound is 3 s: at the 0.6 s early mark segment 400 is ~2 s away — it fits, so the request is held, not told to come back.
        var fake = new FakeChunkExecutor();
        await using var engine = RealHoldEngine(fake, "hold-fits", configure: o =>
        {
            o.HoldTime = _hold;
            o.SegmentWaitTimeout = TimeSpan.FromSeconds(8);
            o.NeedNowHoldBound = TimeSpan.FromSeconds(3);
            o.PreparingAnswerAfter = TimeSpan.FromSeconds(0.6);
        });
        var set = engine.Open(EngineTestSupport.RungRequest(OneKeyframe(), start: 1600, owner: "ps_hold_fits"));
        var video = set.Video[0];
        var request = engine.GetSegmentAsync(set, video, 400, CancellationToken.None);
        var run = await fake.NextAsync();
        run.Primary.DecodeProgress(1597);
        Advance(1);
        run.Primary.DecodeProgress(1599.5);                       // lead nearly done: ≈ 0.2 s of it and the 2 s encode
        await _hold.SettledAsync(request);
        await _hold.StepAsync(0.6, request);                      // the early mark
        await _hold.StepAsync(1, request);
        request.IsCompleted.Should().BeFalse("its estimate fits the rest of the bound: held");
        await run.WriteAsync(400);
        using (var answer = await request) answer.Outcome.Should().Be(SegmentWaitOutcome.Ready, "answered when the segment was there, within the bound");
        _hold.Seconds.Should().BeLessThan(3);
        engine.GetMetrics().Counters.EarlyPreparingAnswers.Should().Be(0);
        await engine.CloseAsync(set);
    }

    [Fact]
    public async Task No_request_needed_now_is_held_past_the_bound_busy_while_queued_and_a_buffer_ahead_one_keeps_the_long_hold()
    {
        // One slot, another viewer's lead in it (never preempted): this viewer's producer is queued. Needed now: busy at the bound (1.5 s), not
        // after the long hold (4 s). Its buffer-ahead request (8 s past the playhead) waits the long hold.
        var fake = new FakeChunkExecutor();
        await using var engine = RealHoldEngine(fake, "hold-queued", slots: 1, configure: o =>
        {
            o.HoldTime = _hold;
            o.SegmentWaitTimeout = TimeSpan.FromSeconds(4);
            o.NeedNowHoldBound = TimeSpan.FromSeconds(1.5);
            o.PreparingAnswerAfter = TimeSpan.FromSeconds(0.6);
            o.NeedNowSeconds = 5;
        });
        var holder = engine.Open(EngineTestSupport.RungRequest(OneKeyframe(), start: 1600, owner: "ps_hold_holder"));
        (await fake.NextAsync()).Work.Sequential.Should().BeTrue();
        var queued = engine.Open(EngineTestSupport.RungRequest(Dense(), start: 1600, owner: "ps_hold_queued", fileId: 2));
        var video = queued.Video[0];
        var needed = engine.GetSegmentAsync(queued, video, 400, CancellationToken.None);
        await _hold.SettledAsync(needed);
        var ahead = engine.GetSegmentAsync(queued, video, 402, CancellationToken.None);
        await _hold.SettledAsync(needed, ahead);
        await _hold.StepAsync(1, needed, ahead);
        needed.IsCompleted.Should().BeFalse("held up to the bound");
        await _hold.StepAsync(0.5, needed, ahead);
        needed.IsCompleted.Should().BeTrue("answered at the bound (1.5 s), not after the 4 s hold");
        using (var answer = await needed)
        {
            answer.Reason.Should().Be(CapacityReasons.Busy, "its producer has no slot: nothing prepares it");
            answer.RetryAfter.Should().Be(TimeSpan.FromSeconds(2));
        }
        await _hold.StepAsync(2.4, ahead);
        ahead.IsCompleted.Should().BeFalse("a buffer-ahead request keeps the long hold");
        await _hold.StepAsync(0.1, ahead);
        ahead.IsCompleted.Should().BeTrue("answered at the long hold's end (4 s)");
        using (var answer = await ahead) answer.Reason.Should().Be(CapacityReasons.Busy);
        engine.GetMetrics().Counters.NeedNowBoundAnswers.Should().Be(1);
        await engine.CloseAsync(queued);
        await engine.CloseAsync(holder);
    }

    [Fact]
    public async Task A_seek_reported_while_a_buffer_ahead_request_waits_brings_its_bound_in()
    {
        // The request asks 20 s past the playhead (buffer-ahead: the long hold, 8 s); the client then reports it is there (a seek): from the
        // next check on it is needed now, and is answered at the bound.
        var fake = new FakeChunkExecutor();
        await using var engine = RealHoldEngine(fake, "hold-seek", slots: 1, configure: o =>
        {
            o.HoldTime = _hold;
            o.SegmentWaitTimeout = TimeSpan.FromSeconds(8);
            o.NeedNowHoldBound = TimeSpan.FromSeconds(1.5);
            o.PreparingAnswerAfter = TimeSpan.FromSeconds(5);
            o.NeedNowSeconds = 3;
            o.ImplicitSeekAfterSeconds = 0;
        });
        var holder = engine.Open(EngineTestSupport.RungRequest(OneKeyframe(), start: 1600, owner: "ps_hold_seek_holder"));
        (await fake.NextAsync()).Work.Sequential.Should().BeTrue();
        var set = engine.Open(EngineTestSupport.RungRequest(Dense(), start: 1600, owner: "ps_hold_seek", fileId: 2));
        using (var opening = new CancellationTokenSource())   // its first request sets the playhead (1600 s)
        {
            var first = engine.GetSegmentAsync(set, set.Video[0], 400, opening.Token);
            await _hold.SettledAsync(first);
            opening.Cancel();
            await DroppedAsync(first);
        }
        var request = engine.GetSegmentAsync(set, set.Video[0], 405, CancellationToken.None);
        await _hold.SettledAsync(request);
        for (var i = 0; i < 2; i++) await _hold.StepAsync(1, request);
        request.IsCompleted.Should().BeFalse("buffer-ahead: past the bound it still waits");
        engine.ReportProgress(set, 1620, PlaybackClientState.Buffering);   // the viewer is at 1620 s now: the request is at its playhead
        await _hold.StepAsync(1, request);
        request.IsCompleted.Should().BeTrue("answered at the next check once it was needed now (the bound had passed), not after 8 s");
        using (var answer = await request) answer.Reason.Should().Be(CapacityReasons.Busy);
        await engine.CloseAsync(set);
        await engine.CloseAsync(holder);
    }

    [Fact]
    public async Task An_init_is_needed_now_until_the_client_has_asked_past_its_playhead()
    {
        // At the start the init is what the player needs first: the bound. Once its last fragment request is a buffer past the playhead
        // (a climb), another quality's init is buffer-ahead: the long hold.
        var fake = new FakeChunkExecutor();
        await using var engine = RealHoldEngine(fake, "hold-init", slots: 1, configure: o =>
        {
            o.HoldTime = _hold;
            o.SegmentWaitTimeout = TimeSpan.FromSeconds(4);
            o.NeedNowHoldBound = TimeSpan.FromSeconds(1.5);
            o.PreparingAnswerAfter = TimeSpan.FromSeconds(5);
            o.NeedNowSeconds = 5;
            o.ImplicitSeekAfterSeconds = 0;
        });
        var holder = engine.Open(EngineTestSupport.RungRequest(OneKeyframe(), start: 1600, owner: "ps_hold_init_holder"));
        (await fake.NextAsync()).Work.Sequential.Should().BeTrue();
        var set = engine.Open(TwoRungs(Dense(), 1600, "ps_hold_init", fileId: 2));
        var first = engine.GetInitAsync(set, set.Video[0], CancellationToken.None);
        await _hold.SettledAsync(first);
        await _hold.StepAsync(1, first);
        first.IsCompleted.Should().BeFalse();
        await _hold.StepAsync(0.5, first);
        first.IsCompleted.Should().BeTrue("the first init is needed now: the bound (1.5 s)");
        using (var answer = await first) answer.Reason.Should().Be(CapacityReasons.Busy);
        var asked = new List<Task<PlaybackFileResult>>();
        for (var n = 400; n <= 403; n++) asked.Add(engine.GetSegmentAsync(set, set.Video[0], n, CancellationToken.None));   // the player asked to 1612 s
        await _hold.SettledAsync([.. asked]);
        foreach (var task in asked) Leave(task);
        var climb = engine.GetInitAsync(set, set.Video[1], CancellationToken.None);
        await _hold.SettledAsync([.. asked, climb]);
        for (var i = 0; i < 3; i++) await _hold.StepAsync(1, [.. asked.Where(a => !a.IsCompleted), climb]);
        climb.IsCompleted.Should().BeFalse("its last request is 12 s past the playhead: the init of the quality it climbs to is buffer-ahead");
        await _hold.StepAsync(1, [.. asked.Where(a => !a.IsCompleted), climb]);
        climb.IsCompleted.Should().BeTrue("the long hold (4 s)");
        using (var answer = await climb) answer.Reason.Should().Be(CapacityReasons.Busy);
        await engine.CloseAsync(set);
        await engine.CloseAsync(holder);
    }

    [Fact]
    public async Task A_request_made_while_the_index_is_read_is_held_and_answered_preparing_with_the_index_waits_retry_after()
    {
        // The start target (1–2 s): a scan of a second must not cost a 5 s Retry-After. A request during the scan is held; one still
        // waiting at its early mark is answered "preparing", Retry-After 5.
        var fake = new FakeChunkExecutor();
        var scan = new TaskCompletionSource<KeyframeIndex?>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var engine = RealHoldEngine(fake, "index-held", configure: o => o.PreparingAnswerAfter = TimeSpan.FromSeconds(0.5));
        var set = engine.Open(EngineTestSupport.RungRequest(Unindexed(), start: 1000, owner: "ps_index_held") with { IndexScan = _ => scan.Task });
        var video = set.Video[0];
        Leave(engine.GetSegmentAsync(set, video, 250, CancellationToken.None));
        var blind = await fake.NextAsync();
        blind.Complete();                                         // no frame after its preroll: the index is read first
        await EngineTestSupport.WaitUntilAsync(() => engine.GetMetrics().Counters.IndexScans == 1, "the scan is asked for");
        var (answer, seconds) = await TimedAsync(() => engine.GetSegmentAsync(set, video, 250, CancellationToken.None));
        using (answer)
        {
            answer.Reason.Should().Be(CapacityReasons.Preparing, "the index is still being read");
            answer.RetryAfter.Should().Be(TimeSpan.FromSeconds(5), "the index wait's Retry-After");
        }
        seconds.Should().BeGreaterThan(0.4, "held to its early mark, not answered at once");

        // The scan ends during a request's hold: that request is answered by the producer that starts then.
        var waiting = engine.GetSegmentAsync(set, video, 250, CancellationToken.None);
        await Task.Delay(100);
        scan.SetResult(Index(Enumerable.Range(0, 400).Select(i => i * 4.0).ToArray()));
        var producer = await NextForAsync(fake, video.Key);
        await producer.WriteAsync(250);
        using (var ready = await waiting) ready.Outcome.Should().Be(SegmentWaitOutcome.Ready, "the scan ended within its hold: 200, no Retry-After");
        await engine.CloseAsync(set);
    }

    [Fact]
    public async Task An_index_scan_that_finds_nothing_or_fails_lets_the_waiting_and_the_next_requests_produce_at_once()
    {
        foreach (var (label, outcome) in new (string, Func<Task<KeyframeIndex?>>)[]
                 {
                     ("empty", () => Task.FromResult<KeyframeIndex?>(null)),
                     ("failed", () => Task.FromException<KeyframeIndex?>(new IOException("the file went away"))),
                 })
        {
            var fake = new FakeChunkExecutor();
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await using var engine = RealHoldEngine(fake, "index-" + label, configure: o =>
            {
                o.SegmentWaitTimeout = TimeSpan.FromSeconds(4);
                o.PreparingAnswerAfter = TimeSpan.FromSeconds(3);
            });
            var set = engine.Open(EngineTestSupport.RungRequest(Unindexed(), start: 1000, owner: "ps_index_" + label)
                                  with { IndexScan = async _ => { await gate.Task; return await outcome(); } });
            var video = set.Video[0];
            var first = engine.GetSegmentAsync(set, video, 250, CancellationToken.None);
            var blind = await fake.NextAsync();
            blind.Complete();
            await EngineTestSupport.WaitUntilAsync(() => engine.GetMetrics().Counters.IndexScans == 1, $"{label}: the scan is asked for");
            gate.SetResult();                                     // the scan ends with nothing (or throws)
            var again = await NextForAsync(fake, video.Key);      // a producer starts without the index at once — not after IndexWaitTimeout
            await again.WriteAsync(250);
            using (var answer = await first) answer.Outcome.Should().Be(SegmentWaitOutcome.Ready, $"{label}: the waiting request is served");
            var (next, seconds) = await TimedAsync(() => engine.GetSegmentAsync(set, video, 250, CancellationToken.None));
            using (next) next.Outcome.Should().Be(SegmentWaitOutcome.Ready, $"{label}: and the next is not answered \"preparing\"");
            seconds.Should().BeLessThan(1);
            engine.GetMetrics().Counters.PreparingAnswers.Should().Be(0, $"{label}: nothing was answered \"preparing\" after the scan ended");
            await engine.CloseAsync(set);
        }
    }

    /******************************************************************
     *  Poll windows
     ******************************************************************/

    [Fact]
    public async Task The_fake_executors_wait_for_started_runs_counts_only_matching_runs_and_completes_at_the_count()
    {
        // A self-test of the test support the poll-window and session-encode tests wait with — FakeChunkExecutor.WhenStartedAsync(match,
        // count) completes once COUNT runs that MATCH have started: not at the first match, and not at any count runs.
        var fake = new FakeChunkExecutor();
        var source = Path.Combine(_cache, "window-wait.mkv");
        File.WriteAllBytes(source, new byte[4096]);
        var info = new FileInfo(source);
        var input = new PlaybackInput(new SourceVersion(7, info.Length, info.LastWriteTimeUtc.Ticks), source);
        var rendition = RenditionDescriptor.ForTranscode(input, EngineTestSupport.CopyPlan(60, 4), EngineTestSupport.Rung(), "ffmpeg test");
        ChunkWork Work(int start) => new() { Id = ChunkWork.NewId(), Primary = rendition, Start = start, End = start + 3 };
        Func<FakeRun, bool> early = r => r.Work.Start < 30;
        async Task<bool> Pending(Task<FakeRun> wait) => await Task.WhenAny(wait, Task.Delay(TimeSpan.FromMilliseconds(300))) != wait;

        var waited = fake.WhenStartedAsync(early, 2);
        Leave(fake.ExecuteAsync(Work(0), null!, null, CancellationToken.None));     // a matching run (no sink: nothing is written)
        Leave(fake.ExecuteAsync(Work(40), null!, null, CancellationToken.None));    // one that does not match
        (await Pending(waited)).Should().BeTrue("one matching run of the two it waits for; the other does not match");
        Leave(fake.ExecuteAsync(Work(10), null!, null, CancellationToken.None));    // the second matching run
        (await waited).Work.Start.Should().Be(10, "completed by the second matching run");

        // Asked once enough runs started: at once, with the latest match; one that matches once of two never completes on others.
        (await fake.WhenStartedAsync(early, 2)).Work.Start.Should().Be(10);
        var never = fake.WhenStartedAsync(r => r.Work.Start == 40, 2);
        Leave(never);                                                               // it times out after the test (observed there)
        (await Pending(never)).Should().BeTrue("one run of the two matches");
    }

    [Fact]
    public async Task At_its_cap_a_set_gives_up_the_poll_window_answered_longest_ago_for_the_newest_and_the_metric_counts_them()
    {
        // One request may wait per set: every further one is answered at once (busy, Retry-After 2) — a window each. Past 64 the window
        // answered longest ago goes, not the new one.
        var fake = new FakeChunkExecutor();
        await using var engine = RealHoldEngine(fake, "window-cap", configure: o =>
        {
            o.MaxWaitersPerSet = 1;
            o.ImplicitSeekAfterSeconds = 0;
            o.SegmentWaitTimeout = TimeSpan.FromSeconds(30);
            o.PreparingAnswerAfter = TimeSpan.FromSeconds(30);
        });
        var set = engine.Open(EngineTestSupport.RungRequest(Dense(), start: 1600, owner: "ps_window_cap"));
        var video = set.Video[0];
        var held = engine.GetSegmentAsync(set, video, 400, CancellationToken.None);
        await EngineTestSupport.WaitUntilAsync(() => engine.GetMetrics().Waiters == 1, "one request waits");
        for (var n = 401; n <= 401 + PlaybackScheduler.MaxPollsPerSet; n++)
        {
            Advance(0.001);
            using var answer = await engine.GetSegmentAsync(set, video, n, CancellationToken.None);
            answer.Reason.Should().Be(CapacityReasons.Busy, "the set's one waiting slot is taken");
        }
        var metrics = engine.GetMetrics();
        metrics.PollWindows.Should().Be(PlaybackScheduler.MaxPollsPerSet, "the cap");
        metrics.Sets.Single(s => s.Id == set.Id).PollWindows.Should().Be(PlaybackScheduler.MaxPollsPerSet);
        metrics.Counters.PollWindowsOpened.Should().Be(PlaybackScheduler.MaxPollsPerSet + 1);
        metrics.Counters.PollWindowsEvicted.Should().Be(1);
        set.Polls.Should().ContainKey((video.Key, 401 + PlaybackScheduler.MaxPollsPerSet), "the newest answer is the one its client retries next");
        set.Polls.Should().NotContainKey((video.Key, 401), "the one answered longest ago gave way");
        Leave(held);
        await engine.CloseAsync(set);
    }

    [Fact]
    public async Task An_implicit_seek_ends_the_poll_windows_answered_before_it_at_a_request_and_at_a_tick()
    {
        // A request: the client asks far away after a quiet playhead — the seek is inferred when it arrives.
        var fake = new FakeChunkExecutor();
        await using var engine = RealHoldEngine(fake, "window-seek", configure: o =>
        {
            o.ImplicitSeekAfterSeconds = 2;
            o.HoldTime = _hold;
        });
        var set = engine.Open(TwoRungs(OneKeyframe(), 1600, "ps_window_seek"));
        var both = new[] { engine.GetSegmentAsync(set, set.Video[0], 400, CancellationToken.None), engine.GetSegmentAsync(set, set.Video[1], 400, CancellationToken.None) };
        await _hold.SettledAsync(both);
        // "Preparing" is a running producer — wait for the scheduler to start each lead (its run reaches the executor), not for the hold
        // alone: on a loaded 2-CPU host the early mark can come before the loop's tick and the request be answered "busy".
        await fake.WhenStartedAsync(r => Covers(r, set.Video[0].Key, 400));
        await fake.WhenStartedAsync(r => Covers(r, set.Video[1].Key, 400));
        await _hold.StepAsync(0.2, both);                         // the early mark: both leads answered preparing
        foreach (var answer in await Task.WhenAll(both))
            using (answer) answer.Reason.Should().Be(CapacityReasons.Preparing);
        engine.GetMetrics().PollWindows.Should().Be(2);
        Advance(3);                                               // quiet: the next far request is a seek
        var far = engine.GetSegmentAsync(set, set.Video[1], 700, CancellationToken.None);
        await EngineTestSupport.WaitUntilAsync(() => engine.GetMetrics().Counters.ImplicitSeeks == 1, "the far request is an implicit seek");
        engine.GetMetrics().PollWindows.Should().Be(0, "a seek: no answer before it is expected back");
        Leave(far);
        await engine.CloseAsync(set);

        // A tick: the far request came while the playhead had just moved (no seek then); it is inferred once the playhead stays quiet.
        var fake2 = new FakeChunkExecutor();
        var hold2 = new ManualHoldTime();
        await using var engine2 = RealHoldEngine(fake2, "window-seek-tick", configure: o =>
        {
            o.ImplicitSeekAfterSeconds = 2;
            o.NeedNowHoldBound = TimeSpan.FromSeconds(1);
            o.SegmentWaitTimeout = TimeSpan.FromSeconds(20);
            o.PreparingAnswerAfter = TimeSpan.FromSeconds(20);
            o.HoldTime = hold2;
        });
        var set2 = engine2.Open(EngineTestSupport.RungRequest(OneKeyframe(), start: 1600, owner: "ps_window_seek_tick"));
        var lead = engine2.GetSegmentAsync(set2, set2.Video[0], 400, CancellationToken.None);
        await hold2.SettledAsync(lead);
        await fake2.WhenStartedAsync(r => Covers(r, set2.Video[0].Key, 400));   // its producer runs (as above)
        await hold2.StepAsync(1, lead);                           // the need-now bound
        using (var answer = await lead)
            answer.Reason.Should().Be(CapacityReasons.Preparing, "needed now: answered within the bound");
        engine2.GetMetrics().PollWindows.Should().Be(1);
        // Far on the same quality (no switch), but the playhead was just set: no seek yet.
        var waiting = engine2.GetSegmentAsync(set2, set2.Video[0], 700, CancellationToken.None);
        await hold2.SettledAsync(waiting);                        // the request is in (marked and held): the seek would have been inferred by now
        engine2.GetMetrics().Counters.ImplicitSeeks.Should().Be(0);
        engine2.GetMetrics().PollWindows.Should().Be(1, "a request of the quality polled is no switch");
        Advance(3);
        engine2.Tick();
        engine2.GetMetrics().Counters.ImplicitSeeks.Should().Be(1, "the tick infers the seek");
        engine2.GetMetrics().PollWindows.Should().Be(0, "and its client is expected back for none of what it was answered before");
        Leave(waiting);
        await engine2.CloseAsync(set2);
    }

    [Fact]
    public async Task A_per_segment_init_answered_503_because_its_producer_init_is_gone_or_unreadable_opens_a_poll_window()
    {
        // A per-segment-init rendition: init.mp4 is the first producer's; a second producer's init is kept aside for its segment 100. With that init gone (evicted) or unreadable, init/0 is
        // answered 503 — and, like every capacity answer, its client is expected back (these two open a window too).
        foreach (var label in new[] { "gone", "unreadable" })
        {
            var fake = new FakeChunkExecutor();
            // With a 130 s window the scheduler's ticks could fill the session's four in-flight jobs with encode-ahead between the first
            // answer and the far request, and the far request's chunk would wait for a slot that never frees (fake runs never end) —
            // depending on how many 40 ms ticks a loaded host ran in that gap. No encode-ahead
            // here: the second producer starts at once, whatever the load.
            await using var engine = RealHoldEngine(fake, "window-initn-" + label, configure: o => o.WindowAheadSeconds = 0);
            var request = EngineTestSupport.RungRequest(Dense(), start: 0, owner: "ps_window_initn_" + label);
            request = request with { Video = [new VideoRenditionRequest("360", Transcode: EngineTestSupport.Rung(), PerSegmentInit: true)] };
            var set = engine.Open(request);
            var video = set.Video[0];
            var first = engine.GetSegmentAsync(set, video, 0, CancellationToken.None);
            var run = await fake.NextAsync();
            (await run.Primary.WriteInitAsync(SomeInit, Fmp4InitParser.Parse(SomeInit), CancellationToken.None)).Should().Be(InitWriteOutcome.Written);
            await run.WriteAsync(0);
            (await first).Dispose();
            // A second producer with an init of its own (another encoder): its segment 100 maps to that init, kept aside under its hash.
            var far = engine.GetSegmentAsync(set, video, 100, CancellationToken.None);
            FakeRun second;
            do second = await NextForAsync(fake, video.Key);
            while (second.Work.Start != 100);
            (await second.Primary.WriteInitAsync(OtherInit, Fmp4InitParser.Parse(OtherInit), CancellationToken.None)).Should().Be(InitWriteOutcome.Written);
            await second.WriteAsync(100);
            (await far).Dispose();
            using (var ok = await engine.GetSegmentInitAsync(set, video, 100, CancellationToken.None)) ok.Outcome.Should().Be(SegmentWaitOutcome.Ready);
            var producerInit = Directory.EnumerateFiles(engine.Cache.RenditionDirectory(video.Key), "init-*.mp4").Single();
            File.Delete(producerInit);
            if (label == "unreadable") Directory.CreateDirectory(producerInit);   // a path that cannot be opened as a file
            engine.GetMetrics().PollWindows.Should().Be(0);
            using (var answer = await engine.GetSegmentInitAsync(set, video, 100, CancellationToken.None))
            {
                answer.Outcome.Should().BeOneOf(SegmentWaitOutcome.Timeout, SegmentWaitOutcome.Failed);
                answer.RetryAfter.Should().BePositive();
            }
            engine.GetMetrics().PollWindows.Should().Be(1, $"{label}: init/0's answer opened its client's window");
            set.Polls.Should().ContainKey((video.Key, 100));
            await engine.CloseAsync(set);
        }
    }

    [Fact]
    public async Task A_waited_lead_that_is_being_stopped_makes_no_grace_lead_yield_and_a_live_one_does()
    {
        // s3-h: a producer stopped in phase 1 of a tick (unneeded, stalled) is still running at phase 4 — it is going away, nobody waits for
        // it. A lead kept by the grace must not yield to it.
        var fake = new FakeChunkExecutor();
        await using var engine = RealHoldEngine(fake, "waited", slots: 8, configure: o => o.ImplicitSeekAfterSeconds = 0);
        await PrefetchLowAsync(engine, fake, "ps_waited");
        var set = engine.Open(TwoRungs(OneKeyframe(), 1600, "ps_waited"));
        var high = await NextForAsync(fake, set.Video[0].Key);
        using var gaveUp = new CancellationTokenSource();
        var top = engine.GetSegmentAsync(set, set.Video[0], 400, gaveUp.Token);   // its viewer waits on 720: demanded

        var other = engine.Open(EngineTestSupport.RungRequest(OneKeyframe(), start: 1200, owner: "ps_waited_other", fileId: 2));
        var waited = await NextForAsync(fake, other.Video[0].Key);
        waited.Work.Sequential.Should().BeTrue("another viewer's far start: a waited producer facing a long lead");
        Ticks(engine, 2);
        high.Cancelled.Should().BeFalse("720 is demanded: no grace, no yield");

        fake.HoldStops = true;                                    // a stopped producer takes a moment to end
        engine.Seek(other, 0);                                    // that viewer goes back to the start: its far lead is unneeded
        Leave(engine.GetSegmentAsync(other, other.Video[0], 0, CancellationToken.None));
        Ticks(engine, 2);
        await EngineTestSupport.WaitUntilAsync(() => waited.Cancelled, "the far lead is being stopped (still running)");
        waited.Outcome.IsCompleted.Should().BeFalse();

        await StepDownAsync(engine, set, gaveUp, top);            // 720 is kept only by the grace now
        Ticks(engine, 5, step: 0.5);
        high.Cancelled.Should().BeFalse("the only waited lead is being stopped: nothing to yield to");
        engine.GetMetrics().Counters.LeadGraceYielded.Should().Be(0);
        engine.GetMetrics().Counters.LeadGraceKept.Should().BeGreaterThan(0);

        // Positive control: a live waited lead (a third viewer's far start) — the kept lead yields.
        var third = engine.Open(EngineTestSupport.RungRequest(OneKeyframe(), start: 1300, owner: "ps_waited_third", fileId: 3));
        (await NextForAsync(fake, third.Video[0].Key)).Work.Sequential.Should().BeTrue();
        engine.Tick();
        await EngineTestSupport.WaitUntilAsync(() => high.Cancelled, "a live waited lead: the kept lead yields");
        engine.GetMetrics().Counters.LeadGraceYielded.Should().Be(1);
        fake.HoldStops = false;
        foreach (var run in fake.Runs) run.EndStop();
        await engine.CloseAsync(third);
        await engine.CloseAsync(other);
        await engine.CloseAsync(set);
    }

    [Fact]
    public async Task Audio_requests_between_the_polls_of_two_video_rungs_end_no_video_poll_window()
    {
        // A real player fetches audio between its video polls. A fresh request of another rendition is a switch only within its kind:
        // an audio request leaves both video rungs expected (else the two video rungs livelock, each yielding to the other's run).
        // Every hold runs on a ManualHoldTime the test steps, so the audio fragment is dropped while it waits — always. Cancelled after a
        // real-time delay instead, it could meet a running audio run's "preparing" answer at this class's 200 ms early mark on a loaded
        // host and open an audio poll window: which came first would be the host's, not the product's.
        var fake = new FakeChunkExecutor();
        var hold = new ManualHoldTime();
        await using var engine = RealHoldEngine(fake, "polls", configure: o => o.HoldTime = hold);
        var request = TwoRungs(OneKeyframe(), 1600, "ps_polls") with { Audio = [new AudioRenditionSpec { StreamIndex = 1, Mode = AudioRenditionMode.Aac }] };
        var set = engine.Open(request);
        var high = set.Video[0];
        var low = set.Video[1];
        var audio = set.Audio[0];
        // Both rungs polled: held, then answered at their early mark (the hold stepped past it).
        async Task<PlaybackFileResult[]> PollAsync()
        {
            var polls = new[] { engine.GetSegmentAsync(set, high, 400, CancellationToken.None), engine.GetSegmentAsync(set, low, 400, CancellationToken.None) };
            await hold.SettledAsync(polls);
            await hold.StepAsync(1, polls);
            return await Task.WhenAll(polls);
        }
        foreach (var answer in await PollAsync())
            using (answer) answer.Reason.Should().Be(CapacityReasons.Preparing);
        var highRun = Live(fake, high.Key)!;
        var lowRun = Live(fake, low.Key)!;
        // Between two polls 1.7 s pass: within the polls' windows (Retry-After 1 s with no estimate + a tick + 1 s).
        for (var cycle = 0; cycle < 3; cycle++)
        {
            Advance(0.5);
            using (var asked = new CancellationTokenSource())
            {
                var fragment = engine.GetSegmentAsync(set, audio, 400 + cycle, asked.Token);   // an audio fragment between the polls
                await hold.SettledAsync(fragment);                // it waits (its hold stands still: no early mark comes)
                asked.Cancel();                                   // and the player drops it
                await DroppedAsync(fragment);
            }
            engine.GetMetrics().PollWindows.Should().Be(2, $"an audio request switches no video rung (cycle {cycle})");
            Ticks(engine, 3, step: 0.4);
            highRun.Cancelled.Should().BeFalse($"720 is polled (cycle {cycle})");
            lowRun.Cancelled.Should().BeFalse($"360 is polled (cycle {cycle})");
            foreach (var answer in await PollAsync())
                using (answer) answer.Reason.Should().Be(CapacityReasons.Preparing);
        }
        engine.GetMetrics().Counters.LeadGraceYielded.Should().Be(0);
        fake.Runs.Count(r => r.Work.Primary.Key == high.Key || r.Work.Primary.Key == low.Key).Should().Be(2, "no video lead was decoded twice");
        await engine.CloseAsync(set);
    }

    [Fact]
    public async Task A_request_held_to_the_end_of_its_hold_keeps_its_producer_for_retry_after_plus_the_slack()
    {
        // The hold's end answer (no early mark: it is set past the 1 s hold) is a capacity answer like the early one — its client is
        // expected back. Only 360 is retried; 720's lead stays until its answer's Retry-After plus the slack, then yields.
        var fake = new FakeChunkExecutor();
        await using var engine = RealHoldEngine(fake, "held", configure: o =>
        {
            o.SegmentWaitTimeout = TimeSpan.FromSeconds(1);
            o.PreparingAnswerAfter = TimeSpan.FromSeconds(5);
        });
        var set = engine.Open(TwoRungs(OneKeyframe(), 1600, "ps_held"));
        var high = set.Video[0];
        var low = set.Video[1];
        var watch = Stopwatch.StartNew();
        foreach (var answer in await Task.WhenAll(engine.GetSegmentAsync(set, high, 400, CancellationToken.None), engine.GetSegmentAsync(set, low, 400, CancellationToken.None)))
        {
            using (answer)
            {
                answer.Reason.Should().Be(CapacityReasons.Preparing, "at the hold's end its producer is in its lead");
                answer.RetryAfter.Should().Be(TimeSpan.FromSeconds(1), "no estimate: 1 s");
            }
        }
        watch.Elapsed.TotalSeconds.Should().BeGreaterThan(0.8, "held to the hold's end");
        engine.GetMetrics().PollWindows.Should().Be(2, "the hold's end answers opened their windows");
        var highRun = Live(fake, high.Key)!;
        var slack = TimeSpan.FromMilliseconds(40).TotalSeconds + PlaybackScheduler.PollLatencySeconds;
        Advance(0.5);
        Leave(engine.GetSegmentAsync(set, low, 400, CancellationToken.None));   // 360's retry (within its own window) waits: a waited producer
        Advance(0.5 + slack - 0.2);
        Ticks(engine, 3);
        highRun.Cancelled.Should().BeFalse("720 is within its hold-end answer's Retry-After plus the slack");
        Advance(0.4);
        engine.Tick();
        await EngineTestSupport.WaitUntilAsync(() => highRun.Cancelled, "past it, 720 is left and yields to 360's waited lead");
        await engine.CloseAsync(set);
    }

    [Fact]
    public async Task A_run_kept_by_the_grace_survives_a_seek_up_to_30_s_before_its_start_and_not_beyond()
    {
        // The grace range begins a window (30 s) before the run's start — a small backward seek (10–30 s) keeps it; 31 s does not.
        foreach (var (back, kept) in new[] { (10.0, true), (20.0, true), (29.0, true), (31.0, false) })
        {
            var fake = new FakeChunkExecutor();
            await using var engine = RealHoldEngine(fake, $"grace-{back}", slots: 8, configure: o => o.ImplicitSeekAfterSeconds = 0);
            var set = engine.Open(TwoRungs(OneKeyframe(), 1600, $"ps_grace_{back}"));
            var high = set.Video[0];
            var low = set.Video[1];
            var run = await NextForAsync(fake, high.Key);
            run.Work.Start.Should().Be(400);
            var first = engine.GetSegmentAsync(set, high, 400, CancellationToken.None);
            await run.WriteAsync(400);                            // past its lead: it is never yielded, only kept or not by its range
            (await first).Dispose();
            Leave(engine.GetSegmentAsync(set, low, 401, CancellationToken.None));   // the viewer steps down: 720 is nobody's now
            Ticks(engine, 2, step: 0.5);
            run.Cancelled.Should().BeFalse($"{back}: kept by the grace");
            engine.Seek(set, 1600 - back);
            Ticks(engine, 3, step: 0.5);
            if (kept)
            {
                await Task.Delay(300);
                run.Cancelled.Should().BeFalse($"a seek {back} s before the run's start is within the range");
            }
            else await EngineTestSupport.WaitUntilAsync(() => run.Cancelled, $"a seek {back} s before the run's start is outside the range");
            await engine.CloseAsync(set);
        }
    }

    [Fact]
    public async Task On_the_placed_path_a_run_kept_only_by_the_grace_does_not_hold_back_its_sessions_encode_ahead()
    {
        // Production registers ClusterChunkPlacement (MediaRealtimeRegistration), so queued transcodes start through TryStartPlacedLocked;
        // its "the session's encode-ahead waits for its own first chunk" gate must not count a run nobody fetches (kept only by the grace).
        var fake = new FakeChunkExecutor();
        await using var engine = RealHoldEngine(fake, "placed", slots: 4, configure: o => o.ImplicitSeekAfterSeconds = 0);
        var env = Snacks.Tests.MediaServer.Realtime.NodePlaybackFakes.Software;
        var registry = new Snacks.MediaServer.Playback.Encoders.PlaybackEncoderRegistry(
            new Snacks.MediaServer.Playback.Encoders.PlaybackEncoderOptions { BenchmarkWhenEnabled = false }, () => Path.Combine(_cache, "placed-meta"), _ => Task.FromResult(env));
        registry.UseEnvironment(env);
        registry.RecordSpeed(new Snacks.MediaServer.Playback.Encoders.SpeedKey(env.SignatureOf(PlaybackEncoders.Libx264).Id, "synthetic", "480-h264", "plain"), 20);
        var cluster = new Snacks.Tests.MediaServer.Realtime.PlacementCluster(Path.Combine(_cache, "placed-host"), localCap: 4, encoders: registry);
        engine.PlacementOverride = cluster.Placement;
        await PrefetchLowAsync(engine, fake, "ps_placed");
        var set = engine.Open(TwoRungs(OneKeyframe(), 1600, "ps_placed"));
        var high = await NextForAsync(fake, set.Video[0].Key);
        using var gaveUp = new CancellationTokenSource();
        var top = engine.GetSegmentAsync(set, set.Video[0], 400, gaveUp.Token);
        engine.Tick();
        await StepDownAsync(engine, set, gaveUp, top);
        for (var n = 401; n < 410; n++) (await engine.GetSegmentAsync(set, set.Video[1], n, CancellationToken.None)).Dispose();
        Ticks(engine, 2);
        high.Cancelled.Should().BeFalse("kept by the grace (nothing a viewer waits for decodes a lead)");
        var ahead = await NextForAsync(fake, set.Video[1].Key);
        ahead.Work.Start.Should().Be(410, "the played quality's encode-ahead starts beside the kept run: the run is nobody's first chunk");
        await engine.CloseAsync(set);
    }

    [Fact]
    public async Task A_queued_long_lead_start_whose_preemption_is_cooldown_blocked_makes_no_grace_lead_yield()
    {
        // The yield's waited producer runs. A far start that waits for a slot — its preemption of the other session's
        // runs blocked by the cooldown — takes no CPU; the lead kept by the grace decodes on until that start runs, then yields.
        var fake = new FakeChunkExecutor();
        await using var engine = RealHoldEngine(fake, "cooldown", slots: 2, configure: o => o.ImplicitSeekAfterSeconds = 0);
        await PrefetchLowAsync(engine, fake, "ps_cooldown");
        var set = engine.Open(TwoRungs(OneKeyframe(), 1600, "ps_cooldown"));
        var high = await NextForAsync(fake, set.Video[0].Key);
        using var gaveUp = new CancellationTokenSource();
        var top = engine.GetSegmentAsync(set, set.Video[0], 400, gaveUp.Token);

        var other = engine.Open(EngineTestSupport.RungRequest(Plan(0, 2000), start: 0, owner: "ps_cooldown_other", fileId: 2));
        var opening = await NextForAsync(fake, other.Video[0].Key);
        var made = engine.GetSegmentAsync(other, other.Video[0], 0, CancellationToken.None);
        await opening.WriteAsync(0);
        (await made).Dispose();
        await EngineTestSupport.WaitUntilAsync(() => engine.GetMetrics().RunningTranscodeJobs == 2, "both slots run");
        fake.HoldStops = true;
        other.LastPreemptionAt = Clock;                           // that session stopped another session's work just now: its cooldown runs
        engine.Seek(other, 1600);
        var far = engine.GetSegmentAsync(other, other.Video[0], 400, CancellationToken.None);
        await EngineTestSupport.WaitUntilAsync(() => engine.GetMetrics().Jobs.Any(j => j.Owner == "ps_cooldown_other" && j.Start == 400 && j.Status == "queued"),
                                               "the far start waits for a slot");

        await StepDownAsync(engine, set, gaveUp, top);            // 720 is kept only by the grace now
        Ticks(engine, 4, step: 0.5);                              // 2 s: within the 5 s cooldown
        high.Cancelled.Should().BeFalse("the far start is queued: it decodes nothing yet");
        engine.GetMetrics().Counters.LeadGraceYielded.Should().Be(0);

        // Positive control: the slot its own preemption is freeing comes free — the far start runs, and the kept lead yields to it.
        fake.HoldStops = false;
        foreach (var run in fake.Runs.Where(r => r.Cancelled)) run.EndStop();
        Ticks(engine, 2);
        await EngineTestSupport.WaitUntilAsync(() => high.Cancelled, "the far start runs: the kept lead yields (or gives its slot)");
        Leave(far);
        await engine.CloseAsync(other);
        await engine.CloseAsync(set);
    }

    [Fact]
    public async Task A_producer_its_client_polls_between_retries_is_a_waited_producer()
    {
        // rc6x-s3-polled-not-waited: another viewer's far request (not urgent: outside its window, implicit seeks off) was answered
        // "preparing" and its client polls it — nobody waits on it between the retries, yet it is the producer that viewer waits for.
        var fake = new FakeChunkExecutor();
        await using var engine = RealHoldEngine(fake, "polled", slots: 8, configure: o =>
        {
            o.ImplicitSeekAfterSeconds = 0;
            o.MaxInFlightPerSession = 8;
        });
        await PrefetchLowAsync(engine, fake, "ps_polled");
        var set = engine.Open(TwoRungs(OneKeyframe(), 1600, "ps_polled"));
        var high = await NextForAsync(fake, set.Video[0].Key);
        using var gaveUp = new CancellationTokenSource();
        var top = engine.GetSegmentAsync(set, set.Video[0], 400, gaveUp.Token);

        var other = engine.Open(EngineTestSupport.RungRequest(OneKeyframe(), start: 0, owner: "ps_polled_other", fileId: 2));
        var opening = await NextForAsync(fake, other.Video[0].Key);
        var first = engine.GetSegmentAsync(other, other.Video[0], 0, CancellationToken.None);
        await opening.WriteAsync(0);
        (await first).Dispose();
        using (var answer = await engine.GetSegmentAsync(other, other.Video[0], 400, CancellationToken.None))
            answer.Reason.Should().Be(CapacityReasons.Preparing, "its far producer decodes a 1600 s lead");
        engine.GetMetrics().Jobs.Should().Contain(j => j.Owner == "ps_polled_other" && j.Start == 400 && j.Status == "running", "its far lead runs, nobody waiting on it");

        await StepDownAsync(engine, set, gaveUp, top);
        engine.Tick();
        await EngineTestSupport.WaitUntilAsync(() => high.Cancelled, "the polled far lead is waited for: the kept lead yields");
        engine.GetMetrics().Counters.LeadGraceYielded.Should().Be(1);
        await engine.CloseAsync(other);
        await engine.CloseAsync(set);
    }

    [Fact]
    public async Task An_init_whose_only_producer_is_being_stopped_is_not_preparing()
    {
        // A producer being stopped prepares nothing — for init.mp4 too.
        var fake = new FakeChunkExecutor();
        await using var engine = RealHoldEngine(fake, "init-stop", configure: o => o.SegmentWaitTimeout = TimeSpan.FromSeconds(1));
        var set = engine.Open(EngineTestSupport.RungRequest(OneKeyframe(), start: 1600, owner: "ps_init_stop"));
        var video = set.Video[0];
        var run = await fake.NextAsync();
        run.Primary.DecodeProgress(100);
        Advance(1);
        run.Primary.DecodeProgress(130);
        using (var answer = await engine.GetInitAsync(set, video, CancellationToken.None))
            answer.Reason.Should().Be(CapacityReasons.Preparing, "positive control: its producer is in its lead");

        fake.HoldStops = true;
        engine.Retire(set);                                       // replaced by a PATCH: the run is nobody's — it is stopped
        Ticks(engine, 2);
        await EngineTestSupport.WaitUntilAsync(() => run.Cancelled, "the run is being stopped (still running)");
        using (var answer = await engine.GetInitAsync(set, video, CancellationToken.None))
        {
            answer.Outcome.Should().Be(SegmentWaitOutcome.Timeout);
            answer.Reason.Should().Be(CapacityReasons.Busy, "the only producer is going away: nothing prepares the init");
        }
        fake.HoldStops = false;
        run.EndStop();
        await engine.CloseAsync(set);
    }

    /******************************************************************
     *  The estimate of another session's run
     ******************************************************************/

    [Fact]
    public async Task A_request_split_off_another_sessions_run_with_its_budget_full_is_busy_not_preparing_on_that_runs_estimate()
    {
        // rc5-encode-eta residual: B asks a segment far past A's paced run (beyond its reach: split off for B), but B's in-flight budget is
        // full, so no chunk is made for it. The run will not produce it — "preparing, ready in N s" named a time nothing would meet.
        var fake = new FakeChunkExecutor();
        await using var engine = RealHoldEngine(fake, "split-eta", slots: 8, configure: o =>
        {
            o.WindowAheadSeconds = 8;
            o.ChunkAheadSlackSeconds = 0;
            o.ImplicitSeekAfterSeconds = 0;
            o.MaxInFlightPerSession = 1;
            o.SegmentWaitTimeout = TimeSpan.FromSeconds(1);
            o.PreparingAnswerAfter = TimeSpan.FromSeconds(5);
        });
        var a = engine.Open(EngineTestSupport.RungRequest(OneKeyframe(), start: 1600, owner: "ps_eta_a"));
        var first = engine.GetSegmentAsync(a, a.Video[0], 400, CancellationToken.None);
        var run = await fake.NextAsync();
        run.Primary.DecodeProgress(100);
        Advance(1);
        run.Primary.DecodeProgress(130);
        await run.WriteAsync(400);
        (await first).Dispose();
        await run.WriteAsync(401);
        Leave(run.WriteAsync(402));                               // paced at its viewer's window end
        await EngineTestSupport.WaitUntilAsync(() => engine.GetMetrics().Jobs.Any(j => j.Id == run.Work.Id && j.Paced), "A's run waits paced");

        var b = engine.Open(EngineTestSupport.RungRequest(OneKeyframe(), start: 100, owner: "ps_eta_b"));
        var own = await NextForAsync(fake, b.Video[0].Key);       // B's own start: its one job in flight
        own.Work.Start.Should().BeLessThan(400);
        // 420 (1680 s): 68 s past the run (beyond its 30 s reach) — split off for B; a chunk from the keyframe at 0 would come later than the
        // run, yet the run is not its producer: no encode estimate of it is answered.
        using (var answer = await engine.GetSegmentAsync(b, b.Video[0], 420, CancellationToken.None))
        {
            answer.Outcome.Should().Be(SegmentWaitOutcome.Timeout);
            answer.Reason.Should().Be(CapacityReasons.Busy, "nothing will produce it for B now: it waits for B's budget, not for A's run");
            answer.ReadyInSeconds.Should().BeNull();
        }
        run.Cancelled.Should().BeFalse("A's run stays with its viewer");
        await engine.CloseAsync(b);
        await engine.CloseAsync(a);
    }

    [Fact]
    public async Task A_window_restarted_before_any_speed_was_measured_has_no_speed_so_its_own_viewers_far_request_splits()
    {
        // Another lead restarts A's window before A measured a speed (its second report came 0.25 s after its first).
        // The restarted window is measured first; until then A has no decode speed at all — never the whole-lead average — so its
        // own viewer's request 32 s past the run (beyond its 30 s reach) splits off, as the rule for an unknown speed says. With the
        // average (2×) a chunk from the keyframe at 0 would reach 1632 s later than the run (816 s vs 815 s + 2 s) and nothing would split.
        var fake = new FakeChunkExecutor();
        await using var engine = RealHoldEngine(fake, "speed-fallback");
        var a = engine.Open(EngineTestSupport.RungRequest(OneKeyframe(), start: 1600, owner: "ps_speed_a"));
        Leave(engine.GetSegmentAsync(a, a.Video[0], 400, CancellationToken.None));
        var run = await NextForAsync(fake, a.Video[0].Key);
        run.Primary.DecodeProgress(0);
        Advance(0.25);
        run.Primary.DecodeProgress(0.5);                          // 2×, over a 0.25 s window: no speed yet
        var b = engine.Open(EngineTestSupport.RungRequest(OneKeyframe(), start: 900, owner: "ps_speed_b", fileId: 2));
        Leave(engine.GetSegmentAsync(b, b.Video[0], 225, CancellationToken.None));
        await NextForAsync(fake, b.Video[0].Key);                 // a lead starts beside it: A's window restarts
        Advance(0.3);
        run.Primary.DecodeProgress(1.1);                          // 0.55 s after its first report, 0.3 s into the restarted window
        engine.GetMetrics().Counters.ChunksSplit.Should().Be(0);
        Leave(engine.GetSegmentAsync(a, a.Video[0], 408, CancellationToken.None));
        await EngineTestSupport.WaitUntilAsync(() => engine.GetMetrics().Counters.ChunksSplit == 1, "A's far request splits: A has no speed yet");
        Live(fake, a.Video[0].Key)!.Work.Start.Should().Be(408, "the chunk starts at the far request");
        await engine.CloseAsync(b);
        await engine.CloseAsync(a);
    }

    /******************************************************************
     *  Every running producer of the asked file prepares it
     ******************************************************************/

    // Stepped holds (SteppedHoldEngine): every hold runs on ManualHoldTime, stepped by the test, and the scheduler's clock is the
    // test's (Advance) — nothing waits on a real-time hold. A running producer of the asked segment answers preparing with an honest
    // estimate at every producer kind (busy only without capacity); the need-now class follows a viewer through seeks and stalls it
    // reports as buffering; the 6 s bound's default; an expired window goes before a live one at the cap; the grace range's upper bound.
    [Fact]
    public async Task A_running_chunk_whose_first_segment_outlasts_the_bound_is_preparing_with_its_producers_time_counting_down_and_never_busy()
    {
        // With the 6 s need-now bound, a running non-lead producer whose first segment takes longer must not be answered busy (RA 2) — a
        // player steps down on busy at once, where the 20 s hold would have delivered it. Its producer measured 9 s for a first segment
        // (libx264 here; the VideoToolbox producer measured 1 s, so the engine-wide average, 5 s, is not what this chunk is estimated by).
        var fake = new FakeChunkExecutor();
        await using var engine = SteppedHoldEngine(fake, "estimate-local");
        await MeasureFirstSegmentAsync(engine, fake, PlaybackEncoders.Libx264, 9, fileId: 3);
        await MeasureFirstSegmentAsync(engine, fake, PlaybackEncoders.VideoToolboxH264, 1, fileId: 4);
        var set = engine.Open(RungFor(Dense(), 1600, "ps_estimate", fileId: 2));
        var video = set.Video[0];
        var request = engine.GetSegmentAsync(set, video, 400, CancellationToken.None);
        var run = await NextForAsync(fake, video.Key);
        run.Work.Sequential.Should().BeFalse("a keyframe every 4 s: an ordinary chunk");

        // Held to the early mark (5 s, the clock moving with it): its estimate (9 − 5 = 4 s) misses the bound's last second.
        using (var answer = await AnsweredAtAsync(request, 5, clockToo: true))
        {
            answer.Reason.Should().Be(CapacityReasons.Preparing, "its producer runs and makes this segment: not busy");
            answer.ReadyInSeconds.Should().Be(4, "its producer's own first-segment time (9 s), 5 s of it gone");
            answer.RetryAfter.Should().Be(TimeSpan.FromSeconds(2), "the estimate less 2 s");
        }

        // It counts down: a retry 7 s after the chunk started is told 2 s.
        Advance(2);
        using (var answer = await AnsweredAtAsync(engine.GetSegmentAsync(set, video, 400, CancellationToken.None), 5))
        {
            answer.Reason.Should().Be(CapacityReasons.Preparing);
            answer.ReadyInSeconds.Should().Be(2, "9 s less the 7 s it has run");
        }

        // An estimate that fits the bound's rest is held to the bound — and answered preparing there, never busy.
        Advance(1.5);
        using (var answer = await AnsweredAtAsync(engine.GetSegmentAsync(set, video, 400, CancellationToken.None), 6))
        {
            answer.Reason.Should().Be(CapacityReasons.Preparing, "at the bound a running producer is still preparing it");
            answer.ReadyInSeconds.Should().Be(0.5);
        }
        engine.GetMetrics().Counters.NeedNowBoundAnswers.Should().Be(1);

        // Overdue: nothing written for three of its first-segment times — still preparing (it runs), but no number any more.
        Advance(19);
        using (var answer = await AnsweredAtAsync(engine.GetSegmentAsync(set, video, 400, CancellationToken.None), 5))
        {
            answer.Reason.Should().Be(CapacityReasons.Preparing);
            answer.ReadyInSeconds.Should().BeNull("27.5 s without output against a 9 s first segment (three of them: 27 s): the estimate is stale");
            answer.RetryAfter.Should().Be(TimeSpan.FromSeconds(1), "no estimate: asked again after 1 s, its retry held again");
        }

        await run.WriteAsync(400);
        using (var ready = await engine.GetSegmentAsync(set, video, 400, CancellationToken.None)) ready.Outcome.Should().Be(SegmentWaitOutcome.Ready);
        await engine.CloseAsync(set);
    }

    [Fact]
    public async Task A_producers_first_segment_time_follows_its_recent_chunks_a_third_of_the_way_each()
    {
        // The estimate is the producer's recent first-segment time, not its first sample: libx264 measured 9 s, then 3 s → 9 + (3 − 9) / 3 = 7 s
        // (the engine-wide average would be 6 s, the latest sample 3 s, the first 9 s).
        var fake = new FakeChunkExecutor();
        await using var engine = SteppedHoldEngine(fake, "estimate-ewma");
        await MeasureFirstSegmentAsync(engine, fake, PlaybackEncoders.Libx264, 9, fileId: 3);
        await MeasureFirstSegmentAsync(engine, fake, PlaybackEncoders.Libx264, 3, fileId: 5);
        var set = engine.Open(RungFor(Dense(), 1600, "ps_estimate_ewma", fileId: 2));
        var video = set.Video[0];
        var request = engine.GetSegmentAsync(set, video, 400, CancellationToken.None);
        var run = await NextForAsync(fake, video.Key);
        using (var answer = await AnsweredAtAsync(request, 5, clockToo: true))
        {
            answer.Reason.Should().Be(CapacityReasons.Preparing);
            answer.ReadyInSeconds.Should().Be(2, "7 s (9 s moved a third of the way to 3 s), 5 s of it gone");
        }
        await run.WriteAsync(400);
        await engine.CloseAsync(set);
    }

    [Fact]
    public async Task A_chunk_placed_on_a_node_that_has_written_nothing_is_preparing_not_busy()
    {
        // A remote producer (local encoding off): an ordinary chunk on node-a. Nothing measured yet: the estimate is its first segment's 4 s
        // at the speed its placement expects. It runs and has written nothing: preparing (never busy at the bound).
        var cluster = new Snacks.Tests.MediaServer.Realtime.PlacementCluster(Path.Combine(_cache, "estimate-node-host")) { LocalEnabled = false };
        cluster.AddNode("node-a", [Snacks.Tests.MediaServer.Realtime.PlacementCluster.Encoder(PlaybackEncoders.Libx264)]);
        var fake = new FakeChunkExecutor();
        await using var engine = SteppedHoldEngine(fake, "estimate-node");
        engine.PlacementOverride = cluster.Placement;
        var request = RungFor(Dense(), 1600, "ps_estimate_node", fileId: 2);
        var set = engine.Open(request with { Video = [new VideoRenditionRequest("360", Transcode: EngineTestSupport.Rung(), Open: true)] });
        var video = set.Video[0];
        var asked = engine.GetSegmentAsync(set, video, 400, CancellationToken.None);
        var chunk = await NextForAsync(fake, video.Key);
        chunk.Work.Placement!.Remote.Should().BeTrue();
        var expected = Math.Round(4 / Math.Max(0.1, chunk.Work.Placement.ExpectedSpeed), 1);
        using (var answer = await AnsweredAtAsync(asked, expected > 1 ? 5 : 6))
        {
            answer.Reason.Should().Be(CapacityReasons.Preparing, "a node's running chunk makes it");
            answer.ReadyInSeconds.Should().Be(expected, "its first segment at the placement's expected speed");
        }
        await chunk.WriteAsync(400);
        using (var ready = await engine.GetSegmentAsync(set, video, 400, CancellationToken.None)) ready.Outcome.Should().Be(SegmentWaitOutcome.Ready);
        await engine.CloseAsync(set);
    }

    [Fact]
    public async Task The_init_of_a_running_ordinary_chunk_is_preparing_with_its_estimate_not_busy()
    {
        // A non-lead producer's init is preparing, not "moments away": on a slow host its start outlasts the bound, and the init would be
        // answered busy. Its producer measured a 9 s first segment at 0.8× (8 s of media in 10 s): the first segment's own encode is 5 s,
        // so the init comes about 4 s in.
        var fake = new FakeChunkExecutor();
        await using var engine = SteppedHoldEngine(fake, "estimate-init");
        await MeasureFirstSegmentAsync(engine, fake, PlaybackEncoders.Libx264, 9, fileId: 3);
        engine.GetMetrics().Counters.AverageTranscodeSpeed.Should().Be(0.8);
        var set = engine.Open(RungFor(Dense(), 1600, "ps_estimate_init", fileId: 2));
        var video = set.Video[0];
        var request = engine.GetInitAsync(set, video, CancellationToken.None);
        var run = await NextForAsync(fake, video.Key);
        using (var answer = await AnsweredAtAsync(request, 5))
        {
            answer.Reason.Should().Be(CapacityReasons.Preparing, "the init is needed now (no request since the open), its producer runs");
            answer.ReadyInSeconds.Should().Be(4);
        }
        run.Cancelled.Should().BeFalse();
        await engine.CloseAsync(set);
    }

    [Fact]
    public async Task A_copy_run_that_has_not_reached_the_segment_by_the_early_mark_is_preparing_not_busy()
    {
        // A continuous rendition (Direct Stream's copy): its run runs and has written nothing — no copy first segment was measured, so the
        // estimate is unknown: preparing without a number at the early mark (Retry-After 1 s), never busy at the bound.
        var fake = new FakeChunkExecutor();
        await using var engine = SteppedHoldEngine(fake, "estimate-copy");
        var set = engine.Open(EngineTestSupport.CopyRequest(EngineTestSupport.CopyPlan(), start: 0, owner: "ps_estimate_copy"));
        var video = set.Video[0];
        var request = engine.GetSegmentAsync(set, video, 0, CancellationToken.None);
        var run = await NextForAsync(fake, video.Key);
        using (var answer = await AnsweredAtAsync(request, 5))
        {
            answer.Reason.Should().Be(CapacityReasons.Preparing, "its copy run runs and makes it");
            answer.ReadyInSeconds.Should().BeNull();
            answer.RetryAfter.Should().Be(TimeSpan.FromSeconds(1));
        }
        // Its init (written with the run's first output) is being prepared too.
        using (var answer = await AnsweredAtAsync(engine.GetInitAsync(set, video, CancellationToken.None), 5)) answer.Reason.Should().Be(CapacityReasons.Preparing);
        run.Cancelled.Should().BeFalse();
        await engine.CloseAsync(set);
    }

    [Fact]
    public async Task A_copy_run_before_its_first_output_is_estimated_by_copy_runs_first_segments_never_by_transcodes()
    {
        // Before it writes, a copy run's estimate is what copy runs took for their first segment (8 s here), not a transcode's (9 s): a
        // Direct Stream's copy and an encode start at very different speeds.
        var fake = new FakeChunkExecutor();
        await using var engine = SteppedHoldEngine(fake, "estimate-copyavg");
        await MeasureFirstSegmentAsync(engine, fake, PlaybackEncoders.Libx264, 9, fileId: 3);
        var measured = engine.Open(EngineTestSupport.CopyRequest(EngineTestSupport.CopyPlan(), start: 0, owner: "ps_estimate_copyavg_a"));
        var first = engine.GetSegmentAsync(measured, measured.Video[0], 0, CancellationToken.None);
        var copy = await NextForAsync(fake, measured.Video[0].Key);
        Advance(8);
        await copy.WriteAsync(0);
        (await first).Dispose();
        await engine.CloseAsync(measured);
        var set = engine.Open(EngineTestSupport.CopyRequest(EngineTestSupport.CopyPlan(), start: 0, owner: "ps_estimate_copyavg_b") with { Input = EngineTestSupport.Input(7) });
        var request = engine.GetSegmentAsync(set, set.Video[0], 0, CancellationToken.None);
        var run = await NextForAsync(fake, set.Video[0].Key);
        using (var answer = await AnsweredAtAsync(request, 5, clockToo: true))
        {
            answer.Reason.Should().Be(CapacityReasons.Preparing);
            answer.ReadyInSeconds.Should().Be(3, "copy runs' first segment took 8 s, 5 s of it gone (a transcode's 9 s would say 4)");
        }
        run.Cancelled.Should().BeFalse();
        await engine.CloseAsync(set);
    }

    [Fact]
    public async Task A_copy_runs_first_segment_never_takes_a_place_among_the_producers_measured_first_segments()
    {
        // The per-producer first-segment times are ordinary transcode chunks' — a copy run has its own engine-wide average (the test
        // above) — and they hold at most 256
        // producers: a copy run's key (this host, no encoder) would take one of those places from a real producer. A copy run that wrote its
        // first segment leaves them as they were.
        var fake = new FakeChunkExecutor();
        await using var engine = SteppedHoldEngine(fake, "estimate-copykey");
        await MeasureFirstSegmentAsync(engine, fake, PlaybackEncoders.Libx264, 9, fileId: 3);
        var before = engine.FirstSegmentByProducer.Keys.ToList();
        before.Should().ContainSingle("libx264 on this host, measured");
        var measured = engine.Open(EngineTestSupport.CopyRequest(EngineTestSupport.CopyPlan(), start: 0, owner: "ps_estimate_copykey"));
        var first = engine.GetSegmentAsync(measured, measured.Video[0], 0, CancellationToken.None);
        var copy = await NextForAsync(fake, measured.Video[0].Key);
        Advance(8);
        await copy.WriteAsync(0);
        (await first).Dispose();
        await engine.CloseAsync(measured);
        engine.FirstSegmentByProducer.Keys.Should().BeEquivalentTo(before, "only transcode producers are measured one by one");
    }

    [Fact]
    public async Task A_copy_run_past_its_first_segment_is_estimated_at_its_own_speed_and_one_beyond_its_reach_is_busy_when_no_run_can_start()
    {
        // The run wrote segments 0–1 (10 s of media) in 2 s: 5× real time. Segment 4 (to 25 s) is 15 s on from where it stands: 3 s, 1 s of it
        // gone. A request 60 s on, past the run's reach (30 s), is no request of this run: with the copy slot taken, nothing makes it — busy.
        var fake = new FakeChunkExecutor();
        await using var engine = EngineTestSupport.Engine(fake, Path.Combine(_cache, "estimate-copyrate"), copySlots: 1, configure: o =>
        {
            o.Clock = () => Clock;
            o.HoldTime = _hold;
            o.StallTimeout = TimeSpan.FromSeconds(600);
            o.SegmentWaitTimeout = new PlaybackEngineOptions().SegmentWaitTimeout;
        });
        var set = engine.Open(EngineTestSupport.CopyRequest(EngineTestSupport.CopyPlan(), start: 0, owner: "ps_estimate_copyrate"));
        var video = set.Video[0];
        var first = engine.GetSegmentAsync(set, video, 0, CancellationToken.None);
        var run = await NextForAsync(fake, video.Key);
        Advance(1);
        await run.WriteAsync(0);
        (await first).Dispose();
        Advance(1);
        await run.WriteAsync(1);
        Advance(1);
        using (var answer = (await AnswerAsync(engine.GetSegmentAsync(set, video, 4, CancellationToken.None))).Answer)
        {
            answer.Reason.Should().Be(CapacityReasons.Preparing);
            answer.ReadyInSeconds.Should().Be(2, "15 s of media at its 5× from its last output (1 s ago): 3 − 1");
        }
        using (var far = (await AnswerAsync(engine.GetSegmentAsync(set, video, 12, CancellationToken.None))).Answer)
            far.Reason.Should().Be(CapacityReasons.Busy, "past the run's reach, and the one copy slot is its");
        await engine.CloseAsync(set);
    }

    [Fact]
    public async Task An_encode_phase_estimate_counts_down_from_the_runs_last_output_and_is_dropped_when_overdue()
    {
        // A sequential run past its lead (encode phase): segment 405 is 20 s of media from where it stands; at the engine's assumed 2× that is
        // 10 s — not whatever time has passed since the run's last output: it counts down, and is dropped after three segment times.
        var fake = new FakeChunkExecutor();
        await using var engine = SteppedHoldEngine(fake, "estimate-encode");
        var set = engine.Open(RungFor(OneKeyframe(), 1600, "ps_estimate_encode", fileId: 2));
        var video = set.Video[0];
        var first = engine.GetSegmentAsync(set, video, 400, CancellationToken.None);
        var run = await NextForAsync(fake, video.Key);
        run.Work.Sequential.Should().BeTrue();
        await run.WriteAsync(400);
        (await first).Dispose();
        engine.ReportProgress(set, 1612, PlaybackClientState.Playing);   // the viewer plays at 1612 s: segment 405 (1620 s) is needed now
        Advance(3);
        using (var answer = await AnsweredAtAsync(engine.GetSegmentAsync(set, video, 405, CancellationToken.None), 5))
        {
            answer.Reason.Should().Be(CapacityReasons.Preparing);
            answer.ReadyInSeconds.Should().Be(7, "10 s of encode from the last output, 3 s of it gone");
        }
        Advance(4.5);
        using (var answer = await AnsweredAtAsync(engine.GetSegmentAsync(set, video, 405, CancellationToken.None), 5))
        {
            answer.Reason.Should().Be(CapacityReasons.Preparing, "the run still runs");
            answer.ReadyInSeconds.Should().BeNull("7.5 s without output, three of its 2 s segment times past: stale");
        }
        await engine.CloseAsync(set);
    }

    [Fact]
    public async Task A_needed_segment_whose_producer_waits_for_a_slot_is_busy_at_the_default_bound()
    {
        // No capacity: one slot, another viewer's lead in it (never preempted). This viewer's producer is queued: busy at the bound.
        var fake = new FakeChunkExecutor();
        await using var engine = SteppedHoldEngine(fake, "estimate-queued", slots: 1);
        var holder = engine.Open(RungFor(OneKeyframe(), 1600, "ps_estimate_holder", fileId: 1));
        (await fake.NextAsync()).Work.Sequential.Should().BeTrue();
        var set = engine.Open(RungFor(Dense(), 1600, "ps_estimate_queued", fileId: 2));
        using (var answer = await AnsweredAtAsync(engine.GetSegmentAsync(set, set.Video[0], 400, CancellationToken.None), 6))
        {
            answer.Reason.Should().Be(CapacityReasons.Busy, "nothing runs for it");
            answer.RetryAfter.Should().Be(TimeSpan.FromSeconds(2));
        }
        engine.GetMetrics().Jobs.Should().Contain(j => j.Owner == "ps_estimate_queued" && j.Status == "queued");
        await engine.CloseAsync(set);
        await engine.CloseAsync(holder);
    }

    [Fact]
    public async Task After_a_seek_reported_buffering_a_request_16_s_past_it_turns_need_now_as_the_viewer_can_have_played_on()
    {
        // The player reports buffering on its seek and nothing when it plays on (its next report is the heartbeat, ≤ 10 s later). A
        // prediction frozen at the seek would keep a request 16 s past it buffer-ahead for the whole 20 s hold while the viewer plays into
        // it, and the player's 8 s rule could fire first. Extrapolated from the report (1 s before the request), it is needed now 6 s
        // into the hold (1640 + 7 = 1647 s, 9 s before it) — past the bound, so answered at that check.
        var answered = await AnsweredAfterAsync("extrapolate-seek", reported: 1640, PlaybackClientState.Buffering, limit: 9);
        answered.Should().Be(6, "needed now once the viewer can be within 10 s of it; the player's 8 s rule has not fired yet");
    }

    [Fact]
    public async Task After_a_stall_reported_buffering_and_played_through_without_a_report_a_request_16_s_past_it_turns_need_now()
    {
        // Playing from 1600, the viewer stalls at 1610 (reported buffering) and plays on when the segment comes, without a report.
        var answered = await AnsweredAfterAsync("extrapolate-stall", reported: 1610, PlaybackClientState.Buffering, limit: 9, playFirst: 10);
        answered.Should().Be(6);
    }

    [Fact]
    public async Task A_paused_viewer_is_not_extrapolated_so_its_request_16_s_ahead_keeps_the_long_hold()
    {
        // The control: a paused player reports at once when it resumes (player.js), so a pause is no reason to predict motion.
        var answered = await AnsweredAfterAsync("extrapolate-paused", reported: 1640, PlaybackClientState.Paused, limit: 9);
        answered.Should().BeNull("buffer-ahead while paused: the long hold");
    }

    [Fact]
    public async Task The_playhead_extrapolation_from_a_buffering_report_stops_at_30_s()
    {
        // MaxPlayheadExtrapolationSeconds (30): a player that reported buffering at 1640 and nothing for 40 s is predicted at most at 1670 —
        // a request at 1686 (16 s past that) is buffer-ahead, held past the bound.
        var answered = await AnsweredAfterAsync("extrapolate-cap", reported: 1640, PlaybackClientState.Buffering, limit: 9, quietFirst: 39, ahead: 46);
        answered.Should().BeNull("16 s past the 30 s-capped prediction: buffer-ahead, the long hold");
        var near = await AnsweredAfterAsync("extrapolate-cap-near", reported: 1640, PlaybackClientState.Buffering, limit: 9, quietFirst: 39, ahead: 38);
        near.Should().NotBeNull("8 s past the capped prediction: needed now").And.BeLessThanOrEqualTo(6);
    }

    /******************************************************************
     *  The contract's bound on the default options
     ******************************************************************/

    [Fact]
    public async Task On_default_options_a_request_needed_now_is_answered_at_6_s_and_a_buffer_ahead_one_at_20_s()
    {
        // The contract's numbers: a request the session needs now is answered within 6 s; one buffer-ahead keeps the 20 s hold. Every
        // other hold-bound case sets its own bound; here the options are the defaults.
        var defaults = new PlaybackEngineOptions();
        var fake = new FakeChunkExecutor();
        await using var engine = EngineTestSupport.Engine(fake, Path.Combine(_cache, "hold-defaults"), transcodeSlots: 1, configure: o =>
        {
            o.Clock = () => Clock;
            o.HoldTime = _hold;
            o.SegmentWaitTimeout = defaults.SegmentWaitTimeout;
        });
        var holder = engine.Open(RungFor(OneKeyframe(), 1600, "ps_hold_defaults_holder", fileId: 1));
        (await fake.NextAsync()).Work.Sequential.Should().BeTrue();
        var set = engine.Open(RungFor(Dense(), 1600, "ps_hold_defaults", fileId: 2));
        var now = engine.GetSegmentAsync(set, set.Video[0], 400, CancellationToken.None);
        await _hold.SettledAsync(now);
        var ahead = engine.GetSegmentAsync(set, set.Video[0], 403, CancellationToken.None);   // 12 s past the playhead
        await _hold.SettledAsync(now, ahead);
        for (var i = 0; i < 5; i++) await _hold.StepAsync(1, now, ahead);
        now.IsCompleted.Should().BeFalse("its producer is queued: not answered at the early mark");
        await _hold.StepAsync(1, now, ahead);
        now.IsCompleted.Should().BeTrue("answered at 6 s, 2 s below the player's 8 s rule");
        using (var answer = await now) answer.Reason.Should().Be(CapacityReasons.Busy);
        for (var i = 0; i < 13; i++) await _hold.StepAsync(1, ahead);
        ahead.IsCompleted.Should().BeFalse("buffer-ahead: held past the bound, to 20 s");
        await _hold.StepAsync(1, ahead);
        ahead.IsCompleted.Should().BeTrue("the long hold is 20 s");
        (await ahead).Dispose();
        await engine.CloseAsync(set);
        await engine.CloseAsync(holder);
    }

    /******************************************************************
     *  Playback activity marks, producer estimates and stopping producers
     ******************************************************************/

    [Fact]
    public async Task The_engine_marks_playback_busy_while_a_request_is_held_or_a_producer_has_no_first_segment_and_is_quiet_3_s_after()
    {
        // What background work yields to — the scheduler marks playback busy while a transcode producer
        // runs without its first segment or a request is held (every tick, and as a request starts to wait); busy ends 3 s after the last mark.
        var fake = new FakeChunkExecutor();
        var time = new ManualHoldTime();
        var activity = new Snacks.MediaServer.PlaybackActivity(time);
        // A window of a second: no encode-ahead chunk (its producer would mark playback busy on its own) — only what the test asks runs.
        await using var engine = SteppedHoldEngine(fake, "busy-marks", configure: o => o.WindowAheadSeconds = 1);
        engine.ActivityOverride = activity;
        activity.IsBusy.Should().BeFalse("nothing has played");
        var set = engine.Open(RungFor(Dense(), 1600, "ps_busy", fileId: 2));
        var request = engine.GetSegmentAsync(set, set.Video[0], 400, CancellationToken.None);
        var run = await NextForAsync(fake, set.Video[0].Key);
        await _hold.SettledAsync(request);
        activity.IsBusy.Should().BeTrue("a request is held and its producer has no first segment");
        for (var i = 0; i < 10; i++)
        {
            time.Advance(1);
            engine.Tick();
        }
        activity.IsBusy.Should().BeTrue("10 s on: every tick marked it again");
        await run.WriteAsync(400);
        (await request).Dispose();
        // Past its first segment the producer no longer marks it; a request held for a segment it has not written yet still does, every tick.
        run.Work.End.Should().BeGreaterThan(401, "401 is the same chunk's");
        var later = engine.GetSegmentAsync(set, set.Video[0], 401, CancellationToken.None);
        await _hold.SettledAsync(later);
        for (var i = 0; i < 5; i++)
        {
            time.Advance(1);
            engine.Tick();
        }
        activity.IsBusy.Should().BeTrue("5 s of a held request: the ticks marked it");
        await run.WriteAsync(401);
        (await later).Dispose();
        await engine.CloseAsync(set);
        time.Advance(2.9);
        activity.IsBusy.Should().BeTrue("2.9 s after the last mark");
        time.Advance(0.2);
        activity.IsBusy.Should().BeFalse("quiet for 3 s: background work may go on");
    }

    [Fact]
    public async Task A_lead_between_polls_marks_playback_busy_and_stops_marking_at_its_first_segment()
    {
        // A transcode producer before its first segment marks playback busy at every tick even
        // while no request is held — its client was answered "preparing" and polls; past its first segment it marks nothing more.
        var fake = new FakeChunkExecutor();
        var time = new ManualHoldTime();
        var activity = new Snacks.MediaServer.PlaybackActivity(time);
        await using var engine = SteppedHoldEngine(fake, "busy-poll", configure: o => o.WindowAheadSeconds = 1);
        engine.ActivityOverride = activity;
        var set = engine.Open(RungFor(Dense(), 1600, "ps_busy_poll", fileId: 5));
        var request = engine.GetSegmentAsync(set, set.Video[0], 400, CancellationToken.None);
        var run = await NextForAsync(fake, set.Video[0].Key);
        for (var i = 0; i < 10 && !request.IsCompleted; i++) await _hold.StepAsync(1, request);
        using (var answer = await request) answer.Outcome.Should().NotBe(SegmentWaitOutcome.Ready, "answered before its segment: its client polls");
        var gate = new SemaphoreSlim(0);
        engine.LoopGate = gate;                                   // only the ticks the test runs
        try
        {
            run.Cancelled.Should().BeFalse("a polled lead goes on");
            time.Advance(Snacks.MediaServer.PlaybackActivity.CreateSeconds + Snacks.MediaServer.PlaybackActivity.QuietSeconds + 0.1);
            activity.IsBusy.Should().BeFalse("every earlier mark is over");
            engine.Tick();
            activity.IsBusy.Should().BeTrue("a lead with no request held still marks playback busy");
            await run.WriteAsync(400);
            time.Advance(Snacks.MediaServer.PlaybackActivity.QuietSeconds + 0.1);
            engine.Tick();
            activity.IsBusy.Should().BeFalse("past its first segment, with no request held, it marks nothing");
        }
        finally
        {
            engine.LoopGate = null;
            gate.Release(10_000);
        }
        await engine.CloseAsync(set);
    }

    [Fact]
    public async Task A_local_producer_before_its_first_segment_marks_a_local_lead_and_past_it_nothing()
    {
        // The starvation floor's render waits for a moment with no local lead; the scheduler marks one apart
        // (LeadActive) for a transcode producer on this host before its first segment — a held request marks playback busy only.
        var fake = new FakeChunkExecutor();
        var time = new ManualHoldTime();
        var activity = new Snacks.MediaServer.PlaybackActivity(time);
        await using var engine = SteppedHoldEngine(fake, "local-lead", configure: o => o.WindowAheadSeconds = 1);
        engine.ActivityOverride = activity;
        var set = engine.Open(RungFor(Dense(), 1600, "ps_local_lead", fileId: 5));
        var request = engine.GetSegmentAsync(set, set.Video[0], 400, CancellationToken.None);
        var run = await NextForAsync(fake, set.Video[0].Key);
        for (var i = 0; i < 10 && !request.IsCompleted; i++) await _hold.StepAsync(1, request);
        using (var answer = await request) answer.Outcome.Should().NotBe(SegmentWaitOutcome.Ready, "answered before its segment: its client polls");
        var gate = new SemaphoreSlim(0);
        engine.LoopGate = gate;                                   // only the ticks the test runs
        try
        {
            time.Advance(Snacks.MediaServer.PlaybackActivity.CreateSeconds + Snacks.MediaServer.PlaybackActivity.QuietSeconds + 0.1);
            activity.LeadBusyFor.Should().Be(TimeSpan.Zero, "every earlier mark is over");
            engine.Tick();
            activity.LeadBusyFor.Should().BeGreaterThan(TimeSpan.Zero, "a local producer before its first segment: a local lead");
            activity.IsBusy.Should().BeTrue("and busy");
            await run.WriteAsync(400);
            time.Advance(Snacks.MediaServer.PlaybackActivity.QuietSeconds + 0.1);
            engine.Tick();
            activity.LeadBusyFor.Should().Be(TimeSpan.Zero, "past its first segment: no lead");
            run.Work.End.Should().BeGreaterThan(401, "401 is the same chunk's");
            var held = engine.GetSegmentAsync(set, set.Video[0], 401, CancellationToken.None);
            await _hold.SettledAsync(held);
            engine.Tick();
            activity.IsBusy.Should().BeTrue("a request held on this host marks playback busy");
            activity.LeadBusyFor.Should().Be(TimeSpan.Zero, "but it is no lead");
            await run.WriteAsync(401);
            (await held).Dispose();
        }
        finally
        {
            engine.LoopGate = null;
            gate.Release(10_000);
        }
        await engine.CloseAsync(set);
    }

    [Fact]
    public async Task A_node_producers_lead_and_requests_held_for_what_only_nodes_make_never_mark_this_host_busy()
    {
        // "Busy" does not count remote producers before their first segment, which cost this host no CPU — else near the 100-encode goal
        // this host's pre-render would run only at its 30 s floor. A lead on a node, and requests held for a rendition only nodes make,
        // mark nothing here (a create still does: it is this host's work).
        var cluster = new Snacks.Tests.MediaServer.Realtime.PlacementCluster(Path.Combine(_cache, "node-host")) { LocalEnabled = false };
        cluster.AddNode("node-a", [Snacks.Tests.MediaServer.Realtime.PlacementCluster.Encoder(PlaybackEncoders.Libx264)]);
        var fake = new FakeChunkExecutor();
        var time = new ManualHoldTime();
        var activity = new Snacks.MediaServer.PlaybackActivity(time);
        await using var engine = SteppedHoldEngine(fake, "node-remote", configure: o => o.WindowAheadSeconds = 1);
        engine.PlacementOverride = cluster.Placement;
        engine.ActivityOverride = activity;
        var set = engine.Open(RungFor(Dense(), 1600, "ps_node", fileId: 6) with { Video = [new VideoRenditionRequest("360", Transcode: EngineTestSupport.Rung(), Open: true)] });
        var first = engine.GetSegmentAsync(set, set.Video[0], 400, CancellationToken.None);
        var run = await NextForAsync(fake, set.Video[0].Key);
        run.Work.Placement!.Remote.Should().BeTrue("local encoding is off: node-a makes it");
        run.Work.End.Should().BeGreaterThan(401);
        await _hold.SettledAsync(first);
        var gate = new SemaphoreSlim(0);
        engine.LoopGate = gate;
        try
        {
            time.Advance(Snacks.MediaServer.PlaybackActivity.CreateSeconds + Snacks.MediaServer.PlaybackActivity.QuietSeconds + 0.1);
            activity.IsBusy.Should().BeFalse("the first request's own mark is over");
            engine.Tick();
            activity.IsBusy.Should().BeFalse("node-a's lead and a request held for what only node-a makes: no CPU of this host");
            var marks = activity.Marks;
            var second = engine.GetSegmentAsync(set, set.Video[0], 401, CancellationToken.None);
            await _hold.SettledAsync(first, second);
            engine.Tick();
            activity.Marks.Should().Be(marks, "neither a request held for node-a's chunk nor the tick marks this host busy");
            await run.WriteAsync(400);
            await run.WriteAsync(401);
            (await first).Dispose();
            (await second).Dispose();
        }
        finally
        {
            engine.LoopGate = null;
            gate.Release(10_000);
        }
        await engine.CloseAsync(set);
    }

    [Fact]
    public async Task A_nodes_first_segment_is_the_nodes_measurement_never_this_hosts()
    {
        // The producer key includes the placement: node-a's libx264 chunk is node-a's, not this host's libx264 (one encoder, two hosts, very
        // different first segments).
        var cluster = new Snacks.Tests.MediaServer.Realtime.PlacementCluster(Path.Combine(_cache, "estimate-key-host")) { LocalEnabled = false };
        cluster.AddNode("node-a", [Snacks.Tests.MediaServer.Realtime.PlacementCluster.Encoder(PlaybackEncoders.Libx264)]);
        var fake = new FakeChunkExecutor();
        await using var engine = SteppedHoldEngine(fake, "estimate-key");
        engine.PlacementOverride = cluster.Placement;
        var measured = engine.Open(RungFor(Dense(), 0, "ps_estimate_key", fileId: 3) with { Video = [new VideoRenditionRequest("360", Transcode: EngineTestSupport.Rung(), Open: true)] });
        var first = engine.GetSegmentAsync(measured, measured.Video[0], 0, CancellationToken.None);
        var run = await NextForAsync(fake, measured.Video[0].Key);
        run.Work.Placement!.Remote.Should().BeTrue("local encoding is off: node-a makes it");
        Advance(9);
        await run.WriteAsync(0);
        (await first).Dispose();
        Advance(1);
        await run.WriteAsync(1);
        await engine.CloseAsync(measured);
        var table = engine.FirstSegmentByProducer;
        table.Should().ContainSingle("one producer measured");
        table.Keys.Single().NodeId.Should().NotBeNull("node-a's measurement is keyed by node-a");
        table.Keys.Single().Producer.Should().NotBe(ChunkPlacement.LocalProducer);
        table.Values.Single().Should().Be(9);
        table.Should().NotContainKey(PlaybackProducerKey.Of(null, PlaybackEncoders.Libx264), "this host's libx264 measured nothing");
    }

    [Fact]
    public async Task An_init_one_of_whose_running_producers_has_no_estimate_is_preparing_with_no_estimate()
    {
        // Two ordinary chunks of one rung run: 400's has written nothing for 40 s (three of its producer's 9 s first segments: stale, no number),
        // 600's just started (9 s known). The init comes with whichever writes first: with one unknown, its soonest is unknown too.
        var fake = new FakeChunkExecutor();
        // Two viewers of the same rung (one rendition, two chunks): A's at 1600 s, B's — 40 s later — at 2400 s (each within its own window).
        await using var engine = SteppedHoldEngine(fake, "estimate-init-unknown", configure: o => o.ImplicitSeekAfterSeconds = 0);
        await MeasureFirstSegmentAsync(engine, fake, PlaybackEncoders.Libx264, 9, fileId: 3);
        var set = engine.Open(RungFor(Dense(), 1600, "ps_estimate_init_unknown_a", fileId: 2));
        var video = set.Video[0];
        Leave(engine.GetSegmentAsync(set, video, 400, CancellationToken.None));
        FakeRun run;
        do run = await NextForAsync(fake, video.Key);
        while (run.Work.Start != 400);
        Advance(40);
        var other = engine.Open(RungFor(Dense(), 2400, "ps_estimate_init_unknown_b", fileId: 2));
        other.Video[0].Key.Should().Be(video.Key, "one rendition, shared by both viewers");
        Leave(engine.GetSegmentAsync(other, other.Video[0], 600, CancellationToken.None));
        do run = await NextForAsync(fake, video.Key);
        while (run.Work.Start != 600);
        engine.PreparingNow(set, video, 400).Should().Be((true, (double?)null), "400's chunk is overdue: preparing, no number");
        engine.PreparingNow(other, other.Video[0], 600).ReadyIn.Should().Be(9, "600's chunk: its producer's 9 s");
        engine.PreparingNow(set, video, -1).Should().Be((true, (double?)null), "the init's soonest is unknown while one of its producers' is");
        await engine.CloseAsync(other);
        await engine.CloseAsync(set);
    }

    [Fact]
    public async Task A_sequential_runs_first_segment_is_no_measurement_of_its_producer()
    {
        // A far start's sequential run writes its first segment after its 60 s lead: that is the lead, not the producer's first-segment time —
        // the producer's ordinary chunks still take 3 s, and the next one is estimated so.
        var fake = new FakeChunkExecutor();
        await using var engine = SteppedHoldEngine(fake, "estimate-seq");
        await MeasureFirstSegmentAsync(engine, fake, PlaybackEncoders.Libx264, 3, fileId: 3);
        var far = engine.Open(RungFor(OneKeyframe(), 1600, "ps_estimate_seq", fileId: 4));
        var asked = engine.GetSegmentAsync(far, far.Video[0], 400, CancellationToken.None);
        var lead = await NextForAsync(fake, far.Video[0].Key);
        lead.Work.Sequential.Should().BeTrue("a 1600 s lead");
        Advance(60);
        await lead.WriteAsync(400);
        (await asked).Dispose();
        await engine.CloseAsync(far);
        engine.FirstSegmentByProducer[PlaybackProducerKey.Of(null, PlaybackEncoders.Libx264)].Should().Be(3, "the sequential run's 60 s are no first-segment time");
        var next = engine.Open(RungFor(Dense(), 1600, "ps_estimate_seq_next", fileId: 2));
        Leave(engine.GetSegmentAsync(next, next.Video[0], 400, CancellationToken.None));
        (await NextForAsync(fake, next.Video[0].Key)).Work.Sequential.Should().BeFalse();
        engine.PreparingNow(next, next.Video[0], 400).ReadyIn.Should().Be(3, "the producer's own ordinary chunks' time");
        await engine.CloseAsync(next);
    }

    [Fact]
    public async Task A_paced_runs_estimate_counts_from_now_while_it_waits_and_never_goes_stale()
    {
        // A sequential run past its lead waits paced at its window's end: it resumes for a request, so the estimate of a segment ahead is the
        // encode from where it stands, counted from now — the same however long it has waited (it writes nothing while paced, by design).
        var fake = new FakeChunkExecutor();
        await using var engine = SteppedHoldEngine(fake, "paced-paced");
        var set = engine.Open(RungFor(OneKeyframe(), 1600, "ps_paced", fileId: 2));
        var video = set.Video[0];
        var first = engine.GetSegmentAsync(set, video, 400, CancellationToken.None);
        var run = await NextForAsync(fake, video.Key);
        await run.WriteAsync(400);
        (await first).Dispose();
        var n = 401;
        while (true)
        {
            var write = run.WriteAsync(n);
            await EngineTestSupport.WaitUntilAsync(() => write.IsCompleted || engine.GetMetrics().Jobs.Any(j => j.Id == run.Work.Id && j.Paced), $"segment {n} written or the run paced");
            if (!write.IsCompleted) { Leave(write); break; }
            await write;
            n++;
        }
        var (preparing, readyIn) = engine.PreparingNow(set, video, n + 3);
        preparing.Should().BeTrue("the paced run produces on to it");
        readyIn.Should().NotBeNull().And.BeGreaterThan(0);
        Advance(30);
        engine.GetMetrics().Jobs.Should().Contain(j => j.Id == run.Work.Id && j.Paced, "still paced");
        engine.PreparingNow(set, video, n + 3).Should().Be((true, readyIn), "30 s of waiting paced: the same estimate, not counted down, not stale");
        await engine.CloseAsync(set);
    }

    [Fact]
    public async Task A_copy_run_being_stopped_prepares_nothing()
    {
        // A Direct Stream's copy run the viewer left (a seek far away) is stopped; until its process is gone it still runs — but it makes nothing
        // any more, so a request it would have answered is not told "preparing" (what replaces it answers).
        var fake = new FakeChunkExecutor();
        await using var engine = SteppedHoldEngine(fake, "stopping-stopping", configure: o => o.ImplicitSeekAfterSeconds = 0);
        var set = engine.Open(EngineTestSupport.CopyRequest(EngineTestSupport.CopyPlan(), start: 0, owner: "ps_stopping"));
        var video = set.Video[0];
        using (var asked = new CancellationTokenSource())
        {
            var request = engine.GetSegmentAsync(set, video, 0, asked.Token);
            await NextForAsync(fake, video.Key);
            engine.PreparingNow(set, video, 1).Preparing.Should().BeTrue("its copy run runs and is on its way");
            asked.Cancel();
            try { (await request).Dispose(); } catch (OperationCanceledException) { /* dropped */ }
        }
        var run = fake.Runs.Last(r => r.Work.Primary.Key == video.Key);
        fake.HoldStops = true;                                    // a stopped process takes a moment to end
        engine.Seek(set, 250);
        for (var i = 0; i < 3; i++) engine.Tick();
        await EngineTestSupport.WaitUntilAsync(() => run.Cancelled, "the left run is being stopped");
        run.Outcome.IsCompleted.Should().BeFalse("still running while it stops");
        engine.PreparingNow(set, video, 1).Preparing.Should().BeFalse("a run being stopped prepares nothing");
        run.EndStop();
        await engine.CloseAsync(set);
    }

    /******************************************************************
     *  At the cap, a window that expired since the last tick goes first
     ******************************************************************/

    [Fact]
    public async Task At_the_cap_a_window_expired_since_the_last_tick_goes_and_the_oldest_live_one_stays()
    {
        // Every tick prunes expired windows, so only one that ran out since the last tick can stand at the cap. The oldest window (preparing,
        // Retry-After 7: its producer measured a 9 s first segment) is live; a newer one (busy, Retry-After 2) expired: the new answer must take
        // the expired one's place, not the live one's. A tick every 30 s: none runs during the test but the ones its requests wake (a window
        // lasts its Retry-After + 31 s). Unknown estimates ask again after 1 s, so the oldest answer is an ordinary chunk with a measured
        // producer (an estimate past the bound).
        var fake = new FakeChunkExecutor();
        await using var engine = SteppedHoldEngine(fake, "window-cap", configure: o =>
        {
            o.MaxWaitersPerSet = 1;
            o.ImplicitSeekAfterSeconds = 0;
            o.PreparingAnswerAfter = TimeSpan.FromSeconds(1);
            o.TickInterval = TimeSpan.FromSeconds(30);
        });
        var slack = 30 + PlaybackScheduler.PollLatencySeconds;
        await MeasureFirstSegmentAsync(engine, fake, PlaybackEncoders.Libx264, 9, fileId: 3);
        var set = engine.Open(RungFor(Dense(), 1600, "ps_window_cap", fileId: 2));
        var video = set.Video[0];
        var t0 = Clock;
        var lead = engine.GetSegmentAsync(set, video, 400, CancellationToken.None);
        await NextForAsync(fake, video.Key);
        using (var answer = await AnsweredAtAsync(lead, 1))
        {
            answer.Reason.Should().Be(CapacityReasons.Preparing, "a chunk whose producer measured a 9 s first segment");
            answer.RetryAfter.Should().Be(TimeSpan.FromSeconds(7), "its 9 s estimate less 2 s");
        }
        var held = engine.GetSegmentAsync(set, video, 401, CancellationToken.None);   // takes the set's one waiting place
        await _hold.SettledAsync(held);
        Advance(0.5);
        using (var answer = await engine.GetSegmentAsync(set, video, 402, CancellationToken.None)) answer.Reason.Should().Be(CapacityReasons.Busy);
        Advance(2.5);
        for (var n = 403; n < 403 + PlaybackScheduler.MaxPollsPerSet - 2; n++)
            using (var answer = await engine.GetSegmentAsync(set, video, n, CancellationToken.None)) answer.RetryAfter.Should().Be(TimeSpan.FromSeconds(2));
        set.Polls.Should().HaveCount(PlaybackScheduler.MaxPollsPerSet, "at the cap");
        // A tick the requests above woke, late on a loaded host, could run after the Advance below and prune 402's expired window before the
        // test reads it (KeyNotFoundException at the indexer). The scheduling loop is held, and parked, before the clock passes that window:
        // only the request for 500 meets it at the cap.
        using var gate = new SemaphoreSlim(0);
        await engine.HoldLoopAsync(gate);
        try
        {
            // 402's window (answered at +0.5: 2 s + the slack) runs out first; the others (400 at +0: 7 s; 403… at +3: 2 s) stand.
            Advance(t0 + 0.5 + 2 + slack + 0.1 - Clock);
            set.Polls[(video.Key, 402)].Until.Should().BeLessThan(Clock);
            set.Polls[(video.Key, 400)].Until.Should().BeGreaterThan(Clock, "the oldest window is still live");
            set.Polls[(video.Key, 403)].Until.Should().BeGreaterThan(Clock);
            using (var answer = await engine.GetSegmentAsync(set, video, 500, CancellationToken.None)) answer.Reason.Should().Be(CapacityReasons.Busy);
            set.Polls.Should().ContainKey((video.Key, 400), "the oldest window is live: its client is still expected back");
            set.Polls.Should().NotContainKey((video.Key, 402), "the expired window is the one that goes");
            set.Polls.Should().ContainKey((video.Key, 500));
            set.Polls.Should().HaveCount(PlaybackScheduler.MaxPollsPerSet);
            engine.GetMetrics().Counters.PollWindowsEvicted.Should().Be(0, "nothing live was evicted");
        }
        finally
        {
            engine.LoopGate = null;
            gate.Release(10_000);
        }
        Leave(held);
        await engine.CloseAsync(set);
    }

    /******************************************************************
     *  The grace range's upper bound
     ******************************************************************/

    [Fact]
    public async Task A_run_kept_by_the_grace_survives_a_viewer_up_to_a_window_and_a_runs_reach_past_where_it_stands_and_not_beyond()
    {
        // The grace range ends a window (130 s) and a run's reach (30 s) past where the run stands (1604 s after its first segment): a viewer
        // 145 s past it keeps the run, one 165 s past stops it. C_s5bf pins the lower edge.
        foreach (var (ahead, kept) in new[] { (145.0, true), (165.0, false) })
        {
            var fake = new FakeChunkExecutor();
            await using var engine = SteppedHoldEngine(fake, $"grace-{ahead}", slots: 8, configure: o => o.ImplicitSeekAfterSeconds = 0);
            var set = engine.Open(TwoRungs(OneKeyframe(), 1600, $"ps_grace_{ahead}"));
            var high = set.Video[0];
            var low = set.Video[1];
            var run = await NextForAsync(fake, high.Key);
            run.Work.Start.Should().Be(400);
            var first = engine.GetSegmentAsync(set, high, 400, CancellationToken.None);
            await run.WriteAsync(400);                            // past its lead: it stands at 1604 s
            (await first).Dispose();
            Leave(engine.GetSegmentAsync(set, low, 401, CancellationToken.None));   // the viewer steps down: 720 is nobody's now
            for (var i = 0; i < 2; i++) { Advance(0.5); engine.Tick(); }
            run.Cancelled.Should().BeFalse($"{ahead}: kept by the grace");
            engine.Seek(set, 1604 + ahead);
            for (var i = 0; i < 3; i++) { Advance(0.5); engine.Tick(); }
            if (kept) run.Cancelled.Should().BeFalse($"a viewer {ahead} s past where the run stands is within its range");
            else run.Cancelled.Should().BeTrue($"a viewer {ahead} s past where the run stands is beyond its range");
            await engine.CloseAsync(set);
        }
    }

    /******************************************************************
     *  The scheduling loop's park counter
     ******************************************************************/

    [Fact]
    public async Task The_loop_counts_a_park_only_where_it_waits_at_a_held_gate_never_an_ordinary_tick()
    {
        // HoldLoopAsync trusts the park counter to mean "the loop waits at the gate, no tick in flight". Counted at every tick, it would
        // return with a tick running (a race that shows only now and then). With the loop's own tick count (a test hook), the counter's
        // contract is asserted directly.
        var cache = EngineTestSupport.TempDirectory("loop-parks");
        try
        {
            await using var engine = EngineTestSupport.Engine(new FakeChunkExecutor(), cache);
            var parks = engine.LoopCounts.Parks;
            for (var i = 0; i < 5; i++)
            {
                var ticks = engine.LoopCounts.Ticks;
                engine.WakeLoop();
                await EngineTestSupport.WaitUntilAsync(() => engine.LoopCounts.Ticks > ticks, "the loop ticked");
            }
            engine.LoopCounts.Parks.Should().Be(parks, "no gate was set: an ordinary tick is no park");

            using var gate = new SemaphoreSlim(0);
            await engine.HoldLoopAsync(gate);
            engine.LoopCounts.Parks.Should().Be(parks + 1, "held: it parked once");
            var held = engine.LoopCounts.Ticks;
            engine.WakeLoop();
            await Task.Delay(100);
            engine.LoopCounts.Ticks.Should().Be(held, "parked: no tick runs until the gate lets one through");
            gate.Release();
            await EngineTestSupport.WaitUntilAsync(() => engine.LoopCounts.Ticks == held + 1, "the gate let one tick through");
            engine.LoopGate = null;
            gate.Release();
        }
        finally
        {
            try { Directory.Delete(cache, recursive: true); } catch { /* best effort */ }
        }
    }

    /******************************************************************
     *  Level-triggered playback activity
     ******************************************************************/

    /// <summary> A fake whose runs take a while to stop after cancellation (an ffmpeg slow to exit). </summary>
    private sealed class SlowStop(FakeChunkExecutor inner, TimeSpan stop) : IChunkExecutor
    {
        public string Name => "slow-stop";

        public async Task<ChunkOutcome> ExecuteAsync(ChunkWork work, ISegmentSink primary, ISegmentSink? secondary, CancellationToken cancellationToken)
        {
            var outcome = await inner.ExecuteAsync(work, primary, secondary, cancellationToken);
            if (cancellationToken.IsCancellationRequested) await Task.Delay(stop, CancellationToken.None);
            return outcome;
        }

        public void GiveUp(ChunkWork work, TimeSpan silent) => inner.GiveUp(work, silent);
    }

    [Fact]
    public async Task A_session_closed_just_before_the_next_opens_leaves_playback_active()
    {
        // A close must not raise its false after waiting for its ffmpeg to exit (up to 10 s): a session deleted just before the
        // next one opened (the player's recreate, next-episode autoplay) would turn batch lowering off for the new one.
        var fake = new FakeChunkExecutor();
        await using var engine = EngineTestSupport.Engine(new SlowStop(fake, TimeSpan.FromMilliseconds(800)), Path.Combine(_cache, "activity"));
        var raised = new ConcurrentQueue<bool>();
        engine.ActiveChanged += raised.Enqueue;
        var plan = EngineTestSupport.CopyPlan();
        var a = engine.Open(EngineTestSupport.RungRequest(plan, owner: "ps_a"));
        var pending = engine.GetSegmentAsync(a, a.Video[0], 0, CancellationToken.None);
        await fake.NextAsync();
        var closing = engine.CloseAsync(a);
        await Task.Delay(100);
        var b = engine.Open(EngineTestSupport.RungRequest(plan, owner: "ps_b"));
        await closing;
        (await pending).Dispose();
        raised.Last().Should().BeTrue($"B is open (raised {string.Join(",", raised)})");
        await engine.CloseAsync(b);
        raised.Last().Should().BeFalse("nothing plays any more");
        raised.Should().Equal(true, false);
    }

    /******************************************************************
     *  Encode-ahead after a switch
     ******************************************************************/

    [Fact]
    public async Task After_a_switch_encode_ahead_of_the_new_rung_starts_where_the_client_asks_not_at_the_playhead()
    {
        // Started at the playhead, it would re-encode up to the client's whole buffer (60–120 s) that hls.js never fetches from
        // the new rung, at a deadline that cannot be preempted.
        var fake = new FakeChunkExecutor();
        await using var engine = EngineTestSupport.Engine(fake, Path.Combine(_cache, "switch"), transcodeSlots: 3, configure: o => { o.WindowAheadSeconds = 120; });
        var plan = EngineTestSupport.CopyPlan();
        var set = engine.Open(new PlaybackStreamSetRequest
        {
            OwnerId = "ps_switch", Input = EngineTestSupport.Input(91), Plan = plan, FfmpegSignature = "ffmpeg test",
            Video = [new VideoRenditionRequest("720", Transcode: EngineTestSupport.Rung(2_000_000)), new VideoRenditionRequest("360", Transcode: EngineTestSupport.Rung(600_000))],
        });
        var high = set.Video[0];
        var low = set.Video[1];
        engine.ReportProgress(set, 0, PlaybackClientState.Playing);
        // The client buffered the high rung to segment 10, then switches down: its next request is segment 11 of the low rung.
        for (var n = 0; n <= 10; n++)
        {
            var wait = engine.GetSegmentAsync(set, high, n, CancellationToken.None);
            while (!wait.IsCompleted)
            {
                foreach (var run in fake.Runs.Where(r => r.Work.Primary.Key == high.Key && !r.Outcome.IsCompleted))
                {
                    for (var i = run.Work.Start; i < run.Work.End; i++) await run.WriteAsync(i);
                    run.Complete();
                }
                await Task.Delay(10);
            }
            (await wait).Dispose();
        }
        // The high rung's encode-ahead stops (the client left it): its runs end, so slots are free for the low rung's.
        foreach (var run in fake.Runs.Where(r => r.Work.Primary.Key == high.Key && !r.Outcome.IsCompleted)) run.Fail("left");
        var switched = engine.GetSegmentAsync(set, low, 11, CancellationToken.None);
        await EngineTestSupport.WaitUntilAsync(() => fake.Runs.Any(r => r.Work.Primary.Key == low.Key), "the low rung starts");
        // The request's chunk finishes; encode-ahead of the low rung follows (one job per rendition at a time).
        var asked = fake.Runs.First(r => r.Work.Primary.Key == low.Key);
        for (var i = asked.Work.Start; i < asked.Work.End; i++) await asked.WriteAsync(i);
        asked.Complete();
        (await switched).Dispose();
        await EngineTestSupport.WaitUntilAsync(() => fake.Runs.Count(r => r.Work.Primary.Key == low.Key) >= 2, "encode-ahead of the low rung starts");
        await Task.Delay(200);
        fake.Runs.Where(r => r.Work.Primary.Key == low.Key).Should().OnlyContain(r => r.Work.Start >= 11,
            "nothing before the client's request on the new rung is encoded");
        foreach (var run in fake.Runs.Where(r => !r.Outcome.IsCompleted)) run.Fail("test over");
    }

    /******************************************************************
     *  Time-weighted device sharing
     ******************************************************************/

    [Fact]
    public async Task A_chunk_that_ran_alone_is_recorded_alone_when_another_starts_just_before_it_ends()
    {
        // Taken as the device's running count at the chunk's finish, the sharing factor would record a chunk that ran alone but
        // finished just after another started at twice its speed (over-admission).
        // The scheduler runs on a test clock (a wall clock is flaky on a loaded host), so every job's start and finish time is set
        // here and the time-weighted sharing is asserted exactly.
        var env = new PlaybackEnvironment(new PlaybackCapabilities { H264Encoder = PlaybackEncoders.Libx264 }, "ffmpeg test", new HashSet<string>(), "0123456789abcdef");
        var registry = new PlaybackEncoderRegistry(new PlaybackEncoderOptions { BenchmarkWhenEnabled = false, SpeedEwmaWeight = 1 }, () => Path.Combine(_cache, "alone-metadata"),
                                                   _ => Task.FromResult(env));
        registry.UseEnvironment(env);
        var fake = new FakeChunkExecutor();
        var clock = 1000.0;
        await using var engine = EngineTestSupport.Engine(fake, Path.Combine(_cache, "alone"), transcodeSlots: 2, configure: o =>
        {
            o.WindowAheadSeconds = 0; o.LaterChunkSeconds = 10; o.FirstChunkMaxSeconds = 10;
            o.ImplicitSeekAfterSeconds = 0;                                 // the far request stays encode-ahead-like (never urgent)
            o.Clock = () => Volatile.Read(ref clock);
        });
        engine.EncodersOverride = registry;
        void At(double seconds) => Volatile.Write(ref clock, seconds);
        var plan = EngineTestSupport.CopyPlan();
        var a = engine.Open(EngineTestSupport.RungRequest(plan, owner: "ps_alone_a", fileId: 101) with { SourceClass = "1080-h264-sdr" });

        // t = 1000–1000.5: the session's first chunk (urgent: left out of the table, but its 0.5 s on the device are in the
        // device's running integral — a sample taken from the raw integral would count them).
        var opening = engine.GetSegmentAsync(a, a.Video[0], 0, CancellationToken.None);
        var start = await fake.NextAsync();
        At(1000.5);
        for (var i = start.Work.Start; i < start.Work.End; i++) await start.WriteAsync(i);
        start.Complete();
        (await opening).Dispose();
        await EngineTestSupport.WaitUntilAsync(() => engine.GetMetrics().RunningTranscodeJobs == 0, "the opening chunk has left the device");
        registry.Speeds.Should().BeEmpty("a first chunk is not measured");

        // t = 1001: a request outside every window waits at the lowest priority (encode-ahead-like): that chunk is measured.
        At(1001);
        engine.ReportProgress(a, 0, PlaybackClientState.Paused);
        var far = engine.GetSegmentAsync(a, a.Video[0], 30, CancellationToken.None);
        var alone = await fake.NextAsync();
        alone.Work.Start.Should().Be(30);
        alone.Work.End.Should().BeGreaterThan(31, "the measured chunk writes at least two segments (a sample needs two)");
        // Its last segment is asked for too, so the chunk is demanded until its last write. Asked for only at 30, it would have no
        // demand left once 30 was served (outside every window, nobody waiting): a tick (every 40 ms here) between its two writes — a
        // loaded host preempting the test thread — would stop it as unneeded, its second write would be skipped, and one segment is no
        // sample ("Timed out waiting until the chunk's speed is recorded").
        var rest = engine.GetSegmentAsync(a, a.Video[0], alone.Work.End - 1, CancellationToken.None);

        // t = 1001.6: another chunk starts on the same device (a second session's first chunk, opened at the segment it asks
        // for: it takes the free slot, and no chunk of it at 0 exists to stop or to preempt the measured one).
        At(1001.6);
        var b = engine.Open(EngineTestSupport.RungRequest(plan, start: plan.Boundaries[20], owner: "ps_alone_b", fileId: 102) with { SourceClass = "1080-h264-sdr" });
        var other = engine.GetSegmentAsync(b, b.Video[0], 20, CancellationToken.None);
        var second = await fake.NextAsync();
        (second.Work.Primary.Key, second.Work.Start).Should().Be((b.Video[0].Key, 20));
        engine.GetMetrics().RunningTranscodeJobs.Should().Be(2);

        // t = 1002: the measured chunk ends. It ran 1.0 s: alone for 0.6 s, shared with one other for 0.4 s.
        At(1002);
        for (var i = alone.Work.Start; i < alone.Work.End; i++) await alone.WriteAsync(i);
        alone.Complete();
        await EngineTestSupport.WaitUntilAsync(() => registry.Speeds.Count > 0, "the chunk's speed is recorded");
        var media = plan.Boundaries[alone.Work.End] - plan.Boundaries[alone.Work.Start];
        var recorded = registry.Speeds.Values.Single().Speed;
        const double life = 1.0, sharing = (0.6 * 1 + 0.4 * 2) / life;     // the time-weighted mean: 1.4
        recorded.Should().BeApproximately(media / life * sharing, 1e-9,
            $"the speed alone is media / life × the mean sharing over its life ({media:F3} s in {life} s × {sharing}); the count at its finish (2) would record "
            + $"{media / life * 2:F4}, the device's raw integral (1.9) {media / life * 1.9:F4}");
        foreach (var run in fake.Runs.Where(r => !r.Outcome.IsCompleted)) run.Fail("test over");
        foreach (var pending in new[] { far, rest, other }) try { (await pending).Dispose(); } catch { /* ended */ }
    }

    /******************************************************************
     *  A rendition that can never be produced
     ******************************************************************/

    [Fact]
    public async Task The_verdict_that_a_rendition_cannot_be_produced_stops_its_other_chunks()
    {
        // A second chunk of the rendition (one a request waits for) is running when the first one reports that its subtitle cannot
        // be burned in; left alone it would run on for nothing (and a queued one would start on the next tick). The verdict stops
        // every other chunk of the rendition at once.
        var fake = new FakeChunkExecutor();
        await using var engine = EngineTestSupport.Engine(fake, Path.Combine(_cache, "verdict-siblings"));
        var set = engine.Open(EngineTestSupport.RungRequest(EngineTestSupport.CopyPlan(), owner: "ps_verdict_siblings", fileId: 122));
        var video = set.Video[0];
        var first = engine.GetSegmentAsync(set, video, 0, CancellationToken.None);
        var a = await fake.NextAsync();
        var n = a.Work.End + 2;                                            // inside the window, past the first chunk: a chunk of its own
        var seek = engine.GetSegmentAsync(set, video, n, CancellationToken.None);
        FakeRun? b = null;
        await EngineTestSupport.WaitUntilAsync(() => (b = fake.Runs.FirstOrDefault(r => r.Work.Start <= n && n < r.Work.End)) != null, "the requested chunk runs beside the first");
        b!.Cancelled.Should().BeFalse();
        a.Finish(ChunkOutcome.Unavailable("the subtitle track cannot be burned in: truncated", 1));
        using (var r0 = await first) r0.Outcome.Should().Be(SegmentWaitOutcome.Unavailable);
        using (var rn = await seek) rn.Outcome.Should().Be(SegmentWaitOutcome.Unavailable);
        b.Cancelled.Should().BeTrue("the verdict stops the rendition's other chunks");
        engine.GetMetrics().Jobs.Should().OnlyContain(j => j.Id == b.Work.Id, "nothing else of it is left (the stopped one finishes when its process ends)");
        b.EndStop();
        foreach (var other in fake.Runs.Where(r => !r.Outcome.IsCompleted)) other.Fail("test over");
    }

    [Fact]
    public async Task A_burn_in_rendition_whose_subtitle_cannot_be_burned_in_answers_unavailable_and_is_not_retried()
    {
        // Without a terminal answer every chunk would fail and be retried, and every segment would answer 503 capacity forever.
        var fake = new FakeChunkExecutor();
        await using var engine = EngineTestSupport.Engine(fake, Path.Combine(_cache, "unburnable"));
        var plan = EngineTestSupport.CopyPlan();
        var set = engine.Open(EngineTestSupport.RungRequest(plan, owner: "ps_unburnable", fileId: 121));
        var video = set.Video[0];
        var wait = engine.GetSegmentAsync(set, video, 0, CancellationToken.None);
        var run = await fake.NextAsync();
        run.Finish(ChunkOutcome.Unavailable("the subtitle track cannot be burned in: truncated", 1));   // the executor's mapping of a BurnInUnavailableException
        using (var result = await wait) result.Outcome.Should().Be(SegmentWaitOutcome.Unavailable);
        // Counted in jobs the scheduler creates, not runs the fake has seen — a job started just before the verdict reaches the
        // executor a moment later (the fake could show 2 runs where 1 was counted). The verdict drops or stops the rendition's other
        // jobs, so none is left, and none is created again.
        var created = engine.GetMetrics().Counters.JobsCreated;
        engine.GetMetrics().Jobs.Should().BeEmpty("the rendition's other jobs went with the verdict");
        using (var again = await engine.GetSegmentAsync(set, video, 3, CancellationToken.None)) again.Outcome.Should().Be(SegmentWaitOutcome.Unavailable, "terminal: no retry");
        using (var init = await engine.GetInitAsync(set, video, CancellationToken.None)) init.Outcome.Should().Be(SegmentWaitOutcome.Unavailable);
        await Task.Delay(300);
        engine.GetMetrics().Counters.JobsCreated.Should().Be(created, "nothing of it is produced any more");
        fake.Runs.Skip(1).Should().OnlyContain(r => r.Cancelled, "a chunk started before the verdict is stopped with it");
        foreach (var other in fake.Runs.Where(r => !r.Outcome.IsCompleted)) other.Fail("test over");
    }
}
