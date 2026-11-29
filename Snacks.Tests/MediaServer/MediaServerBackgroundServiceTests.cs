using System.Collections.Concurrent;
using FluentAssertions;
using Serilog.Events;
using Snacks.MediaServer;
using Snacks.Tests.MediaServer.Catalog;
using Snacks.Tests.MediaServer.Events;
using Snacks.Tests.MediaServer.Playback;
using Xunit;

namespace Snacks.Tests.MediaServer;

/// <summary>
///     Workers built on <see cref="MediaServerBackgroundService"/> do nothing while the media server
///     is off, run once it is enabled, stop when it is disabled or the host stops, and survive failures.
/// </summary>
[Collection(GlobalLogSinkCollection.Name)]   // two tests assert on the global Serilog sink; the collection runs alone (its classes set SNACKS_WORK_DIR too)
public sealed class MediaServerBackgroundServiceTests : IDisposable
{
    private readonly MediaServerTestContext _ctx = new();

    public void Dispose() => _ctx.Dispose();

    [Fact]
    public async Task Worker_idles_while_off_runs_while_enabled_and_stops_on_disable()
    {
        await _ctx.Feature.InitializeAsync();
        var worker = new RecordingWorker(_ctx.Feature);
        await worker.StartAsync(CancellationToken.None);

        await Task.Delay(100);
        worker.Runs.Should().Be(0, "nothing may run while the media server is off");

        await _ctx.SetEnabledAsync(true);
        await Eventually(() => worker.Runs == 1 && worker.Running);

        await _ctx.SetEnabledAsync(false);
        await Eventually(() => !worker.Running && worker.Cancellations == 1);

        await _ctx.SetEnabledAsync(true);
        await Eventually(() => worker.Runs == 2 && worker.Running);

        await worker.StopAsync(CancellationToken.None);
        worker.Running.Should().BeFalse();
        worker.Cancellations.Should().Be(2);
    }

    [Fact]
    public async Task Stopping_the_host_while_off_returns_promptly()
    {
        await _ctx.Feature.InitializeAsync();
        var worker = new RecordingWorker(_ctx.Feature);
        await worker.StartAsync(CancellationToken.None);

        await worker.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));

        worker.Runs.Should().Be(0);
    }

    [Fact]
    public async Task A_failing_run_is_restarted_instead_of_stopping_the_host()
    {
        await _ctx.SetEnabledAsync(true);
        var worker = new FailingWorker(_ctx.Feature);
        await worker.StartAsync(CancellationToken.None);

        await Eventually(() => worker.Attempts >= 2);

        await worker.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task A_failed_run_is_kept_for_its_caller_and_retried_after_1_s_doubling_to_the_30_s_cap()
    {
        // A run that threw must not leave the worker down for a whole 30 s restart delay (the event streams, the session sweeper or the media
        // jobs, after one transient error at boot), nor leave a caller waiting for it to time out: the failure is kept, and the restarts come
        // after 1 s, 2 s, 4 s … at most 30 s.
        MediaServerBackgroundService.RestartDelayAfter(1, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(30)).Should().Be(TimeSpan.FromSeconds(1));
        MediaServerBackgroundService.RestartDelayAfter(2, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(30)).Should().Be(TimeSpan.FromSeconds(2));
        MediaServerBackgroundService.RestartDelayAfter(5, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(30)).Should().Be(TimeSpan.FromSeconds(16));
        MediaServerBackgroundService.RestartDelayAfter(6, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(30)).Should().Be(TimeSpan.FromSeconds(30));
        MediaServerBackgroundService.RestartDelayAfter(60, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(30)).Should().Be(TimeSpan.FromSeconds(30));

        await _ctx.SetEnabledAsync(true);
        var worker = new FailsOnceWorker(_ctx.Feature);
        await worker.StartAsync(CancellationToken.None);
        await Eventually(() => worker.LastFailure != null);
        worker.LastFailure.Should().BeOfType<IOException>().Which.Message.Should().Be("database is locked", "the run's own exception, at once");
        worker.FailedRuns.Should().Be(1);
        var failedAt = DateTime.UtcNow;
        await Eventually(() => worker.Running);
        (DateTime.UtcNow - failedAt).Should().BeLessThan(TimeSpan.FromSeconds(5), "the first restart comes after 1 s, not the 30 s cap");
        await worker.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task The_test_harness_fails_at_once_with_the_workers_own_exception_instead_of_timing_out_without_a_cause()
    {
        var started = DateTime.UtcNow;
        var wait = () => Snacks.Tests.MediaServer.Browse.BrowseHarness.WaitForWorkerAsync(() => false, () => new IOException("database is locked"),
                                                                                           "the background media-job service", TimeSpan.FromSeconds(30));
        (await wait.Should().ThrowAsync<InvalidOperationException>()).WithInnerException<IOException>().WithMessage("database is locked");
        (DateTime.UtcNow - started).Should().BeLessThan(TimeSpan.FromSeconds(5), "at once, not after the 30 s timeout");
        var quiet = () => Snacks.Tests.MediaServer.Browse.BrowseHarness.WaitForWorkerAsync(() => false, () => null, "the worker", TimeSpan.FromMilliseconds(50));
        await quiet.Should().ThrowAsync<TimeoutException>();
    }

    private sealed class FailsOnceWorker(MediaServerFeature feature) : MediaServerBackgroundService(feature)
    {
        private int _attempts;
        private volatile bool _running;

        public bool Running => _running;

        protected override async Task RunWhileEnabledAsync(CancellationToken cancellationToken)
        {
            if (Interlocked.Increment(ref _attempts) == 1) throw new IOException("database is locked");
            _running = true;
            try { await Task.Delay(Timeout.Infinite, cancellationToken); }
            finally { _running = false; }
        }
    }

    private static async Task Eventually(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition() && DateTime.UtcNow < deadline)
            await Task.Delay(10);
        condition().Should().BeTrue();
    }

    private sealed class RecordingWorker : MediaServerBackgroundService
    {
        private int _runs;
        private int _cancellations;
        private volatile bool _running;

        public RecordingWorker(MediaServerFeature feature) : base(feature) { }

        public int Runs => Volatile.Read(ref _runs);

        public int Cancellations => Volatile.Read(ref _cancellations);

        public bool Running => _running;

        protected override async Task RunWhileEnabledAsync(CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _runs);
            _running = true;
            try
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }
            finally
            {
                _running = false;
                Interlocked.Increment(ref _cancellations);
            }
        }
    }

    private sealed class FailingWorker : MediaServerBackgroundService
    {
        private int _attempts;

        public FailingWorker(MediaServerFeature feature) : base(feature) { }

        public int Attempts => Volatile.Read(ref _attempts);

        protected override TimeSpan RestartDelay => TimeSpan.FromMilliseconds(20);

        protected override Task RunWhileEnabledAsync(CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _attempts);
            throw new InvalidOperationException("boom");
        }
    }

    /// <summary>
    ///     A worker whose run <c>n</c> (from 0) goes on for <see cref="RunFor"/>(n) on its clock and then fails; <see cref="AtStart"/> runs as a
    ///     run begins. Starts are recorded on the clock's timestamp (the wall clock may be stepped).
    /// </summary>
    private sealed class TimedFailer(MediaServerFeature feature, Func<int, TimeSpan> runFor) : MediaServerBackgroundService(feature)
    {
        private int _runs;

        public ConcurrentQueue<double> Starts { get; } = new();

        public Func<int, TimeSpan> RunFor { get; } = runFor;

        public Action<int>? AtStart { get; init; }

        protected override async Task RunWhileEnabledAsync(CancellationToken cancellationToken)
        {
            var run = Interlocked.Increment(ref _runs) - 1;
            Starts.Enqueue(Time.GetTimestamp() / (double)Time.TimestampFrequency);
            AtStart?.Invoke(run);
            await Task.Delay(RunFor(run), Time, cancellationToken);
            throw new IOException("database is locked");
        }
    }

    /// <summary> Steps <paramref name="clock"/> one second at a time, each once the worker waits on it, until <paramref name="done"/>. </summary>
    private static async Task StepAsync(ManualTimeProvider clock, Func<bool> done, int limitSeconds)
    {
        for (var second = 0; second < limitSeconds && !done(); second++)
        {
            await EngineTestSupport.WaitUntilAsync(() => clock.ActiveTimers == 1 || done(), "the worker waits on its clock");
            if (done()) break;
            clock.Advance(TimeSpan.FromSeconds(1));
        }
        done().Should().BeTrue($"within {limitSeconds} s of the worker's clock");
    }

    /// <summary> A worker whose run <c>n</c> (from 0) goes on for <see cref="RunFor"/>(n) on its clock and then fails. </summary>
    private sealed class WallClockTimedFailer(MediaServerFeature feature, Func<int, TimeSpan> runFor) : MediaServerBackgroundService(feature)
    {
        private int _runs;

        /// <summary> When each run began, in seconds of the clock since it started. </summary>
        public ConcurrentQueue<double> Starts { get; } = new();

        public DateTimeOffset Origin { get; init; }

        public Func<int, TimeSpan> RunFor { get; } = runFor;

        protected override async Task RunWhileEnabledAsync(CancellationToken cancellationToken)
        {
            var run = Interlocked.Increment(ref _runs) - 1;
            Starts.Enqueue((Time.GetUtcNow() - Origin).TotalSeconds);
            await Task.Delay(RunFor(run), Time, cancellationToken);
            throw new IOException("database is locked");
        }
    }

    /// <summary> A worker whose every run goes on for <paramref name="runFor"/> on its clock and then fails. Starts on the clock's timestamp. </summary>
    private sealed class FixedRunFailer(MediaServerFeature feature, TimeSpan runFor) : MediaServerBackgroundService(feature)
    {
        public ConcurrentQueue<double> Starts { get; } = new();

        protected override async Task RunWhileEnabledAsync(CancellationToken cancellationToken)
        {
            Starts.Enqueue(Time.GetTimestamp() / (double)Time.TimestampFrequency);
            await Task.Delay(runFor, Time, cancellationToken);
            throw new IOException("database is locked");
        }
    }

    /// <summary> A worker whose run goes on until its token is cancelled; counts the runs it began. </summary>
    private sealed class HeldRun(MediaServerFeature feature) : MediaServerBackgroundService(feature)
    {
        private int _runs;

        public int RunsStarted => Volatile.Read(ref _runs);

        protected override async Task RunWhileEnabledAsync(CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _runs);
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        }
    }

    private static List<string> RestartErrors(CapturingSerilogSink sink)
        => sink.Events.Where(e => e.Level >= LogEventLevel.Error && e.Text.Contains("failed; restarting", StringComparison.Ordinal)).Select(CapturingSerilogSink.Show).ToList();

    /// <summary>
    ///     The restart back-off starts over only after a healthy run (5 min). Starting it over after any run of 30 s meant a worker that
    ///     failed every ~31 s was restarted after 1 s each time (an error every ~32 s, for ever). On an injected clock: every restart and its
    ///     delay exactly.
    /// </summary>
    [Fact]
    public async Task A_worker_failing_every_31_s_backs_off_1_2_4_8_16_30_s_and_a_healthy_run_starts_the_back_off_over()
    {
        await _ctx.SetEnabledAsync(true);
        var clock = new ManualTimeProvider();
        // Runs 0–7 fail after 31 s; run 8 after 4 min (not yet healthy); run 9 after a healthy 5 min; runs 10 on after 31 s again.
        var worker = new WallClockTimedFailer(_ctx.Feature, run => TimeSpan.FromSeconds(run switch { 8 => 240, 9 => 300, _ => 31 })) { Time = clock, Origin = clock.GetUtcNow() };
        await worker.StartAsync(CancellationToken.None);
        try
        {
            await StepAsync(clock, () => worker.Starts.Count >= 12, 1500);
            var starts = worker.Starts.ToArray();
            var delays = Enumerable.Range(0, 11).Select(i => starts[i + 1] - (starts[i] + worker.RunFor(i).TotalSeconds)).ToArray();
            delays.Should().Equal([1, 2, 4, 8, 16, 30, 30, 30, 30, 1, 2],
                                  "1 s, doubling to the 30 s cap while it keeps failing (31 s and 4 min runs are not healthy); a 5 min run starts it over");
            worker.FailedRuns.Should().Be(11);
            worker.LastFailure.Should().BeOfType<IOException>();
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task A_worker_failing_at_once_restarts_after_1_s_then_doubles_to_the_30_s_cap()
    {
        await _ctx.SetEnabledAsync(true);
        var clock = new ManualTimeProvider();
        var worker = new WallClockTimedFailer(_ctx.Feature, _ => TimeSpan.Zero) { Time = clock, Origin = clock.GetUtcNow() };
        await worker.StartAsync(CancellationToken.None);
        try
        {
            await StepAsync(clock, () => worker.Starts.Count >= 8, 300);
            var starts = worker.Starts.ToArray();
            var delays = Enumerable.Range(0, 7).Select(i => starts[i + 1] - starts[i]).ToArray();
            delays.Should().Equal([1, 2, 4, 8, 16, 30, 30], "the first restart after 1 s, then doubling to the cap");
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    /// <summary>
    ///     A run is timed on the clock's monotonic timestamp, as the restart waits are: a wall-clock step during a run does not make it
    ///     healthy. On an injected clock: every restart and its delay exactly.
    /// </summary>
    [Fact]
    public async Task A_wall_clock_step_during_a_short_run_does_not_make_it_healthy()
    {
        // Runs fail after 31 s. During run 2 the wall clock steps 10 min forward (an NTP correction at boot): read on the wall clock the run
        // would be 10.5 min long — healthy — and restart after 1 s; on the timestamp it lasted 31 s, so the back-off goes on doubling.
        await _ctx.SetEnabledAsync(true);
        var clock = new ManualTimeProvider();
        var worker = new TimedFailer(_ctx.Feature, _ => TimeSpan.FromSeconds(31))
        {
            Time = clock,
            AtStart = run => { if (run == 2) clock.StepWallClock(TimeSpan.FromMinutes(10)); },
        };
        await worker.StartAsync(CancellationToken.None);
        try
        {
            await StepAsync(clock, () => worker.Starts.Count >= 5, 400);
            var starts = worker.Starts.ToArray();
            var delays = Enumerable.Range(0, 4).Select(i => starts[i + 1] - (starts[i] + 31)).ToArray();
            delays.Should().Equal([1, 2, 4, 8], "a 31 s run is not healthy, whatever the wall clock did meanwhile");
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task A_wall_clock_step_back_does_not_make_a_healthy_run_short()
    {
        // The other way: run 1 goes on for a healthy 5 min while the wall clock steps 10 min back. On the timestamp it was 5 min: the back-off
        // starts over (1 s); read on the wall clock the run would be negative and the wait 2 s.
        await _ctx.SetEnabledAsync(true);
        var clock = new ManualTimeProvider();
        var worker = new TimedFailer(_ctx.Feature, run => TimeSpan.FromSeconds(run == 1 ? 300 : 0))
        {
            Time = clock,
            AtStart = run => { if (run == 1) clock.StepWallClock(-TimeSpan.FromMinutes(10)); },
        };
        await worker.StartAsync(CancellationToken.None);
        try
        {
            await StepAsync(clock, () => worker.Starts.Count >= 3, 400);
            var starts = worker.Starts.ToArray();
            (starts[1] - starts[0]).Should().Be(1, "the first restart after 1 s");
            (starts[2] - (starts[1] + 300)).Should().Be(1, "a 5 min run is healthy: the back-off starts over");
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task Turning_the_media_server_off_and_on_starts_the_back_off_over()
    {
        // A worker failing at once backs off 1, 2, 4, 8, 16 s; the media server is turned off during that wait and on again: the first
        // failure of the new period is restarted after 1 s again, not after the 30 s the old period had reached.
        await _ctx.SetEnabledAsync(true);
        var clock = new ManualTimeProvider();
        var worker = new TimedFailer(_ctx.Feature, _ => TimeSpan.Zero) { Time = clock };
        await worker.StartAsync(CancellationToken.None);
        try
        {
            await StepAsync(clock, () => worker.Starts.Count >= 5, 100);
            await EngineTestSupport.WaitUntilAsync(() => clock.ActiveTimers == 1, "the fifth failure's wait (16 s) is armed");
            await _ctx.SetEnabledAsync(false);
            await EngineTestSupport.WaitUntilAsync(() => clock.ActiveTimers == 0, "the wait ends with the period");
            worker.Starts.Count.Should().Be(5, "nothing runs while it is off");
            await _ctx.SetEnabledAsync(true);
            await StepAsync(clock, () => worker.Starts.Count >= 7, 100);
            var starts = worker.Starts.ToArray();
            var delays = Enumerable.Range(0, 4).Select(i => starts[i + 1] - starts[i]).ToArray();
            delays.Should().Equal([1, 2, 4, 8], "the old period's back-off");
            (starts[6] - starts[5]).Should().Be(1, "a new period starts the back-off over (not the old period's 30 s)");
            worker.FailedRuns.Should().BeGreaterThanOrEqualTo(6, "runs 0–5 failed (run 6 may have failed too by now)");
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    /******************************************************************
     *  A clean disable or host stop during a run is not a failure
     ******************************************************************/

    [Fact]
    public async Task Turning_the_media_server_off_during_a_run_is_no_failure()
    {
        // The run's period ends (its token is cancelled) and the run returns by its OperationCanceledException: the normal way out. It is not
        // counted (FailedRuns, LastFailure), not logged as "failed; restarting" at Error, and does not grow the back-off.
        using var serilog = CapturingSerilogSink.Install(out var sink);
        await _ctx.SetEnabledAsync(true);
        var worker = new HeldRun(_ctx.Feature);
        await worker.StartAsync(CancellationToken.None);
        try
        {
            await EngineTestSupport.WaitUntilAsync(() => worker.RunsStarted == 1, "the first run is under way");
            await _ctx.SetEnabledAsync(false);
            await _ctx.SetEnabledAsync(true);
            // The loop is sequential: a second run begins only after the first one's ending was handled.
            await EngineTestSupport.WaitUntilAsync(() => worker.RunsStarted == 2, "the next period's run began, so the first run's end was handled");
            worker.FailedRuns.Should().Be(0, "a disable during a run is the normal way out, not a failure");
            worker.LastFailure.Should().BeNull();
            RestartErrors(sink).Should().BeEmpty("no \"failed; restarting\" Error for a disable");
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    [Fact]
    public async Task Stopping_the_host_during_a_run_is_no_failure()
    {
        using var serilog = CapturingSerilogSink.Install(out var sink);
        await _ctx.SetEnabledAsync(true);
        var worker = new HeldRun(_ctx.Feature);
        await worker.StartAsync(CancellationToken.None);
        await EngineTestSupport.WaitUntilAsync(() => worker.RunsStarted == 1, "the run is under way");
        await worker.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));   // the worker's loop has returned
        worker.FailedRuns.Should().Be(0, "a host stop during a run is the normal way out, not a failure");
        worker.LastFailure.Should().BeNull();
        RestartErrors(sink).Should().BeEmpty("no \"failed; restarting\" Error at shutdown");
    }

    /******************************************************************
     *  The run's length in the clock's own timestamp units (the production
     *  frequency is 1e9 on macOS and Linux)
     ******************************************************************/

    [Fact]
    public async Task A_31_s_run_is_unhealthy_on_a_clock_at_the_production_timestamp_frequency()
    {
        // Runs fail after 31 s: shorter than the 5 min healthy run, so the back-off doubles — 1, 2, 4, 8 s. Read as raw timestamp units (no
        // conversion), a 31 s run at 1e9 per second is 3.1e10 TimeSpan ticks = 51 min: "healthy", and every restart would come after 1 s.
        // A test clock at TimeSpan.TicksPerSecond would hide the bug: there that conversion is a factor of 1.
        await _ctx.SetEnabledAsync(true);
        var clock = new ManualTimeProvider(1_000_000_000);
        clock.TimestampFrequency.Should().Be(1_000_000_000, "the production frequency, explicit");
        var worker = new FixedRunFailer(_ctx.Feature, TimeSpan.FromSeconds(31)) { Time = clock };
        await worker.StartAsync(CancellationToken.None);
        try
        {
            for (var second = 0; second < 400 && worker.Starts.Count < 5; second++)
            {
                await EngineTestSupport.WaitUntilAsync(() => clock.ActiveTimers == 1 || worker.Starts.Count >= 5, "the worker waits on its clock");
                if (worker.Starts.Count >= 5) break;
                clock.Advance(TimeSpan.FromSeconds(1));
            }
            worker.Starts.Count.Should().BeGreaterThanOrEqualTo(5, "within 400 s of the worker's clock");
            var starts = worker.Starts.ToArray();
            var delays = Enumerable.Range(0, 4).Select(i => starts[i + 1] - (starts[i] + 31)).ToArray();
            delays.Should().Equal([1, 2, 4, 8], "a 31 s run is not healthy: the back-off doubles");
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
        }
    }
}
