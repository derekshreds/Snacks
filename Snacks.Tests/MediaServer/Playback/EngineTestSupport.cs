using System.Collections.Concurrent;
using System.Threading.Channels;
using Snacks.MediaServer.Playback.Engine;
using Snacks.MediaServer.Playback.Ffmpeg;
using Snacks.MediaServer.Playback.Fmp4;
using Snacks.MediaServer.Playback.Keyframes;
using Snacks.MediaServer.Playback.Planning;

namespace Snacks.Tests.MediaServer.Playback;

/// <summary>
///     An <see cref="IChunkExecutor"/> the test drives: every piece of work becomes a <see cref="FakeRun"/> that writes
///     segments only when told to, and finishes when told to (or when the engine cancels it → Stopped).
/// </summary>
internal sealed class FakeChunkExecutor : IChunkExecutor
{
    private readonly Channel<FakeRun> _started = Channel.CreateUnbounded<FakeRun>();

    public string Name => "fake";

    /// <summary> Every run ever started, in order. </summary>
    public ConcurrentQueue<FakeRun> Runs { get; } = new();

    /// <summary> When set, every run fails at once with this message. </summary>
    public string? AutoFail { get; set; }

    /// <summary>
    ///     While set, a run the scheduler stops does not end until the test calls <see cref="FakeRun.EndStop"/> (a real producer takes
    ///     a moment to stop: the scheduler meanwhile decides with its victim still running).
    /// </summary>
    public bool HoldStops { get; set; }

    /// <summary> What <see cref="StallBoundFor"/> answers (a node executor's own bound; default none). </summary>
    public Func<ChunkWork, TimeSpan?>? StallBound { get; set; }

    public TimeSpan? StallBoundFor(ChunkWork work) => StallBound?.Invoke(work);

    /// <summary>
    ///     While set, a run does not report its dispatch when it starts: the test calls <see cref="FakeRun.Dispatch"/> later (a node
    ///     executor first prepares the work on this host — the source token, a burn-in subtitle file — and only then sends it).
    /// </summary>
    public bool HoldDispatch { get; set; }

    /// <summary> The work ids the scheduler gave up, in order (a node that delivered nothing while a viewer waited). </summary>
    public ConcurrentQueue<string> GivenUp { get; } = new();

    /// <summary> Called for work the scheduler gives up, before its run ends (the node executor tells placement the node stalled). </summary>
    public Action<ChunkWork>? OnGiveUp { get; set; }

    /// <summary>
    ///     The scheduler gives up <paramref name="work"/>: its run ends as the node executor ends such a chunk — failed, to be made
    ///     elsewhere at once.
    /// </summary>
    public void GiveUp(ChunkWork work, TimeSpan silent)
    {
        GivenUp.Enqueue(work.Id);
        OnGiveUp?.Invoke(work);
        Runs.FirstOrDefault(r => r.Work.Id == work.Id)?.Finish(
            ChunkOutcome.Failure($"given up: nothing from the node for {silent.TotalSeconds:0.#} s while a viewer waited", 1) with { RetryElsewhere = true });
    }

    public Task<ChunkOutcome> ExecuteAsync(ChunkWork work, ISegmentSink primary, ISegmentSink? secondary, CancellationToken cancellationToken)
    {
        var run = new FakeRun(work, primary, secondary, cancellationToken, () => HoldStops);
        if (!HoldDispatch) run.Dispatch();                         // before anyone sees the run: a started run has been sent
        lock (_waiting)
        {
            Runs.Enqueue(run);
            for (var i = _waiting.Count - 1; i >= 0; i--)
            {
                var (match, count, done) = _waiting[i];
                if (Runs.Count(match) < count) continue;
                _waiting.RemoveAt(i);
                done.TrySetResult(run);
            }
        }
        _started.Writer.TryWrite(run);
        if (AutoFail != null) run.Fail(AutoFail);
        return run.Outcome;
    }

    /// <summary> The next run started (waits up to <paramref name="timeout"/>, default 5 s). </summary>
    public async Task<FakeRun> NextAsync(TimeSpan? timeout = null)
    {
        using var cts = new CancellationTokenSource(timeout ?? TimeSpan.FromSeconds(5));
        return await _started.Reader.ReadAsync(cts.Token);
    }

    private readonly List<(Func<FakeRun, bool> Match, int Count, TaskCompletionSource<FakeRun> Done)> _waiting = [];

    /// <summary>
    ///     Completes once <paramref name="count"/> runs matching <paramref name="match"/> have started — the scheduler's own action (it
    ///     marks a job running, then hands it to this executor on the thread pool), awaited as it happens rather than read from the
    ///     scheduler's counters before a loaded host ran it. Waits up to <paramref name="timeout"/> (default 10 s: a state wait, not a
    ///     timing).
    /// </summary>
    public Task<FakeRun> WhenStartedAsync(Func<FakeRun, bool> match, int count = 1, TimeSpan? timeout = null)
    {
        var done = new TaskCompletionSource<FakeRun>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_waiting)
        {
            if (Runs.Count(match) >= count) return Task.FromResult(Runs.Last(match));
            _waiting.Add((match, count, done));
        }
        return done.Task.WaitAsync(timeout ?? TimeSpan.FromSeconds(10));
    }

    /// <summary> Runs started so far whose range covers segment <paramref name="n"/> of <paramref name="key"/>. </summary>
    public int Covering(string key, int n) => Runs.Count(r => r.Work.Primary.Key == key && r.Work.Start <= n && n < r.Work.End);
}

/// <summary> One piece of work of the <see cref="FakeChunkExecutor"/>. </summary>
internal sealed class FakeRun
{
    private readonly TaskCompletionSource<ChunkOutcome> _outcome = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public FakeRun(ChunkWork work, ISegmentSink primary, ISegmentSink? secondary, CancellationToken token, Func<bool>? holdStops = null)
    {
        Work      = work;
        Primary   = primary;
        Secondary = secondary;
        Token     = token;
        token.Register(() =>
        {
            if (holdStops?.Invoke() != true) EndStop();
        });
    }

    /// <summary> Ends a stopped run (at once when it is stopped, unless its executor holds stops then). </summary>
    public void EndStop() => _outcome.TrySetResult(ChunkOutcome.Stopped(0));

    public ChunkWork Work { get; }
    public ISegmentSink Primary { get; }
    public ISegmentSink? Secondary { get; }
    public CancellationToken Token { get; }
    public Task<ChunkOutcome> Outcome => _outcome.Task;
    public bool Cancelled => Token.IsCancellationRequested;

    /// <summary> Whether the run reported its dispatch (the work was sent to its producer). </summary>
    public bool Dispatched { get; private set; }

    /// <summary> Reports the dispatch through the sink, as a node executor does just before it sends the work (a test may run without one). </summary>
    public void Dispatch()
    {
        Dispatched = true;
        Primary?.Dispatched();
    }

    /// <summary> Writes segment <paramref name="n"/> (<paramref name="bytes"/> bytes) through the sink; may block (pacing). </summary>
    public Task WriteAsync(int n, int bytes = 1000, bool secondary = false)
    {
        var info  = new SplitSegmentInfo(n, bytes, 1, 0, 1, 0, true, 0, 0);
        var write = new SegmentWrite(n, bytes, info, (stream, ct) => stream.WriteAsync(new byte[bytes], ct).AsTask());
        return (secondary ? Secondary! : Primary).WriteSegmentAsync(write, Token).AsTask();
    }

    public void Complete() => _outcome.TrySetResult(new ChunkOutcome(ChunkOutcomeKind.Completed, null, [], 0, "", 1));

    public void Fail(string error) => _outcome.TrySetResult(ChunkOutcome.Failure(error, 1, "synthetic failure"));

    /// <summary> Ends the run with <paramref name="outcome"/> (splitter issues, Unavailable …). </summary>
    public void Finish(ChunkOutcome outcome) => _outcome.TrySetResult(outcome);
}

/// <summary> Plans, specs and engines for engine tests. </summary>
internal static class EngineTestSupport
{
    /// <summary> A copy plan with a keyframe every <paramref name="every"/> seconds. </summary>
    public static SegmentPlan CopyPlan(int segments = 60, double every = 5)
    {
        var index = new KeyframeIndex
        {
            FileId = 1, Size = 1, Mtime = 1, Source = KeyframeIndexSource.PacketScan,
            Keyframes = Enumerable.Range(0, segments).Select(i => i * every).ToArray(),
        };
        return SegmentPlanner.Copy(index, segments * every);
    }

    public static PlaybackInput Input(int fileId = 1) => new(new SourceVersion(fileId, 1000, 1), Path.Combine(Path.GetTempPath(), $"snacks-fake-{fileId}.mkv"));

    public static VideoTranscodeSpec Rung(long bitrate = 1_000_000) => new()
    {
        Encoder = PlaybackEncoders.Libx264, Width = 640, Height = 360, Bitrate = bitrate, Level = "3.0",
    };

    public static PlaybackEngine Engine(IChunkExecutor executor, string cacheRoot, int transcodeSlots = 2, int copySlots = 8,
                                        long cacheMaxBytes = 1L << 30, Action<PlaybackEngineOptions>? configure = null,
                                        int residentRuns = SchedulerLimits.DefaultResidentRuns)
    {
        var options = new PlaybackEngineOptions
        {
            TickInterval       = TimeSpan.FromMilliseconds(40),
            SegmentWaitTimeout = TimeSpan.FromSeconds(5),
            RetryDelay         = TimeSpan.FromMilliseconds(20),
            SingleDemuxDirectStream = false,
        };
        configure?.Invoke(options);
        return new PlaybackEngine(options, executor, () => cacheRoot, () => new SchedulerLimits(transcodeSlots, copySlots, ResidentRuns: residentRuns), () => cacheMaxBytes);
    }

    public static PlaybackStreamSetRequest RungRequest(SegmentPlan plan, double start = 0, string owner = "ps_test", long bitrate = 1_000_000, int fileId = 1) => new()
    {
        OwnerId = owner, Input = Input(fileId), Plan = plan, FfmpegSignature = "ffmpeg test",
        Video = [new VideoRenditionRequest("360", Transcode: Rung(bitrate))], StartSeconds = start,
    };

    public static PlaybackStreamSetRequest CopyRequest(SegmentPlan plan, double start = 0, string owner = "ps_test") => new()
    {
        OwnerId = owner, Input = Input(), Plan = plan, FfmpegSignature = "ffmpeg test",
        Video = [new VideoRenditionRequest("orig", Copy: new VideoCopySpec())], StartSeconds = start,
    };

    /// <summary> Polls <paramref name="condition"/> until true (fails after <paramref name="timeout"/>, default 5 s). </summary>
    public static async Task WaitUntilAsync(Func<bool> condition, string because, TimeSpan? timeout = null)
    {
        var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(5));
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("Timed out waiting until " + because);
            await Task.Delay(10);
        }
    }

    public static string TempDirectory(string label) => Directory.CreateTempSubdirectory("snacks-engine-" + label + "-").FullName;
}

/// <summary>
///     The time a request's hold runs on (<c>PlaybackEngineOptions.HoldTime</c>), moved only by the test — the early mark, the need-now
///     bound, the long hold and the 1 s re-checks are stepped exactly, with no real-time sleep a loaded host can stretch. Its timers are
///     the hold's <c>Task.WaitAsync</c> timeouts: one is armed while a held request waits for its next check.
/// </summary>
internal sealed class ManualHoldTime : TimeProvider
{
    private readonly object _sync = new();
    private readonly List<HoldTimer> _timers = [];
    private readonly long _frequency;
    private long _ticks;

    /// <summary>
    ///     The timestamp runs at <paramref name="timestampFrequency"/> per second, by default the production 1,000,000,000 (the monotonic
    ///     clock's nanoseconds on macOS and Linux), not <see cref="TimeSpan.TicksPerSecond"/>: at a frequency of TicksPerSecond a missing
    ///     timestamp-to-ticks conversion is a factor of 1 and no test can see it.
    /// </summary>
    public ManualHoldTime(long timestampFrequency = ProductionTimestampFrequency)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(timestampFrequency);
        _frequency = timestampFrequency;
    }

    /// <summary> The production timestamp frequency (<see cref="System.Diagnostics.Stopwatch.Frequency"/> on macOS and Linux). </summary>
    public const long ProductionTimestampFrequency = 1_000_000_000;

    /// <inheritdoc/>
    public override long TimestampFrequency => _frequency;

    /// <inheritdoc/>
    public override long GetTimestamp()
    {
        lock (_sync) return (long)((Int128)_ticks * _frequency / TimeSpan.TicksPerSecond);
    }

    /// <inheritdoc/>
    public override DateTimeOffset GetUtcNow()
    {
        lock (_sync) return new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero).AddTicks(_ticks);
    }

    /// <summary> Seconds the hold time has moved. </summary>
    public double Seconds
    {
        get { lock (_sync) return _ticks / (double)TimeSpan.TicksPerSecond; }
    }

    /// <summary> Timers armed and not fired (one per held request waiting for its next check). </summary>
    public int Armed
    {
        get { lock (_sync) return _timers.Count; }
    }

    /// <inheritdoc/>
    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new HoldTimer(this, callback, state);
        timer.Change(dueTime, period);
        return timer;
    }

    /// <summary> Moves the hold time on by <paramref name="seconds"/>; every timer due by then fires (on the thread pool). </summary>
    public void Advance(double seconds)
    {
        List<HoldTimer> due;
        lock (_sync)
        {
            _ticks += (long)Math.Round(seconds * TimeSpan.TicksPerSecond);
            due = _timers.Where(t => t.DueAt <= _ticks).ToList();
            foreach (var timer in due) _timers.Remove(timer);
        }
        foreach (var timer in due) ThreadPool.UnsafeQueueUserWorkItem(_ => timer.Fire(), null);
    }

    /// <summary>
    ///     Steps the hold time by <paramref name="seconds"/> and waits (real time, up to 10 s: a state wait, not a timing) until every one
    ///     of <paramref name="requests"/> is either answered or armed again for its next check.
    /// </summary>
    public async Task StepAsync(double seconds, params Task[] requests)
    {
        Advance(seconds);
        await SettledAsync(requests);
    }

    /// <summary> Waits (a state wait, up to 10 s) until every request of <paramref name="requests"/> is answered or armed for its next check. </summary>
    public async Task SettledAsync(params Task[] requests)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (Armed < requests.Count(r => !r.IsCompleted))
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException($"held requests did not settle: {Armed} armed, {requests.Count(r => !r.IsCompleted)} waiting");
            await Task.Delay(5);
        }
    }

    private sealed class HoldTimer(ManualHoldTime owner, TimerCallback callback, object? state) : ITimer
    {
        public long DueAt { get; private set; }

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            lock (owner._sync)
            {
                owner._timers.Remove(this);
                if (dueTime == Timeout.InfiniteTimeSpan) return true;
                DueAt = owner._ticks + Math.Max(0, dueTime.Ticks);
                owner._timers.Add(this);
            }
            return true;
        }

        public void Fire() => callback(state);

        public void Dispose()
        {
            lock (owner._sync) owner._timers.Remove(this);
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
