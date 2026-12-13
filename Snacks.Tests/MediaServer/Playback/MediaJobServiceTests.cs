using System.Collections.Concurrent;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Snacks.MediaServer.Data;
using Snacks.MediaServer.Library.FileEvents;
using Snacks.MediaServer.Playback.Extras;
using Snacks.MediaServer;
using Xunit;

namespace Snacks.Tests.MediaServer.Playback;

/// <summary>
///     The background media-job service with a scripted handler and the real database —
///     one job per content key, priority order and preemption at step boundaries, bounds, yielding to playback and the pause
///     (never for <see cref="MediaJobPriority.Playing"/>), restart survival with progress, cancellation when the file changes or
///     the transcoder replaces or deletes it, eviction that spares live sessions' and recently used assets, stale versions
///     dropped, and nothing at all while the media server is off or in a node's role. Synthetic names only.
/// </summary>
[Collection("EnvConfigOverrides")]
public sealed class MediaJobServiceTests
{
    /// <summary> A handler whose jobs run <see cref="MediaAsset.Units"/> steps of <see cref="UnitDelay"/> each. </summary>
    private class ScriptedHandler(MediaAssetKind kind = MediaAssetKind.Trickplay) : IMediaJobHandler, IMediaJobCapped
    {
        public MediaAssetKind Kind => kind;

        /// <summary> Thrown (when not null) after the steps, before the result. </summary>
        public Func<IMediaJobContext, Exception?>? Throw { get; set; }

        public TimeSpan UnitDelay { get; set; } = TimeSpan.FromMilliseconds(20);

        public long Cap { get; set; }

        /// <summary> Every run: (asset id, units already done at its start). </summary>
        public ConcurrentQueue<(int AssetId, int StartedAt)> Runs { get; } = new();

        public ConcurrentQueue<int> Finished { get; } = new();

        public ConcurrentQueue<int> Deleted { get; } = new();

        public Func<IMediaJobContext, MediaJobResult>? Result { get; set; }

        /// <summary> Called as each run starts, with its context. </summary>
        public Action<IMediaJobContext>? Started { get; set; }

        /// <summary> Every run's start, shared between handlers of several kinds (the order across kinds). </summary>
        public ConcurrentQueue<(MediaAssetKind Kind, int AssetId)>? Order { get; set; }

        public long CapBytes(MediaServerSettings settings) => Cap;

        public async Task<MediaJobResult> RunAsync(IMediaJobContext context, CancellationToken cancellationToken)
        {
            Runs.Enqueue((context.Asset.Id, context.Asset.Progress));
            Order?.Enqueue((Kind, context.Asset.Id));
            Started?.Invoke(context);
            Directory.Exists(context.ScratchDirectory).Should().BeTrue("each job gets an empty scratch folder");
            for (var unit = context.Asset.Progress; unit < context.Asset.Units; unit++)
            {
                await context.StepAsync(unit, unit * 100L, cancellationToken);
                await Task.Delay(UnitDelay, cancellationToken);
            }
            await context.StepAsync(context.Asset.Units, context.Asset.Units * 100L, cancellationToken);
            if (Throw?.Invoke(context) is { } exception) throw exception;
            Finished.Enqueue(context.Asset.Id);
            return Result?.Invoke(context) ?? MediaJobResult.Done(context.Asset.Units * 100L);
        }

        public long Delete(MediaAsset asset)
        {
            Deleted.Enqueue(asset.Id);
            return asset.Bytes;
        }

        public int Sweep(IReadOnlyCollection<MediaAsset> assets) => 0;
    }

    private sealed class Rig : IAsyncDisposable
    {
        public required MediaServerTestContext Context { get; init; }
        public required ScriptedHandler Handler { get; init; }
        public required MediaJobOptions Options { get; init; }
        public required string MediaFolder { get; init; }
        public bool Pressure;
        public HashSet<int> Pinned { get; } = [];
        private CancellationTokenSource? _host;

        public MediaJobService Service => Context.Services.GetRequiredService<MediaJobService>();

        public MediaServerDbContext Db() => Context.Services.GetRequiredService<IDbContextFactory<MediaServerDbContext>>().CreateDbContext();

        public async Task StartAsync(bool enable = true)
        {
            if (enable) await Context.SetEnabledAsync(true);
            _host = new CancellationTokenSource();
            await Service.StartAsync(_host.Token);
            if (enable) await EngineTestSupport.WaitUntilAsync(() => Service.IsRunning, "the service starts once the media server is on");
        }

        /// <summary> A library file backed by a real (small) file, so the service's on-disk version check holds. </summary>
        public async Task<LibraryFile> FileAsync(string name)
        {
            var path = Path.Combine(MediaFolder, name);
            await File.WriteAllBytesAsync(path, new byte[1000]);
            var info = new FileInfo(path);
            var file = new LibraryFile
            {
                Path = path, PathKey = path.ToLowerInvariant(), Directory = MediaFolder, FileName = name, Size = info.Length, Mtime = info.LastWriteTimeUtc.Ticks,
                Kind = LibraryFileKind.Video, VideoCodec = "h264", Width = 640, Height = 360, DurationSeconds = 60, AddedAt = DateTime.UtcNow,
            };
            await using var db = Db();
            db.LibraryFiles.Add(file);
            await db.SaveChangesAsync();
            return file;
        }

        public static MediaJobRequest Request(LibraryFile file, string key, MediaJobPriority priority, int units = 5) => new()
        {
            Kind = MediaAssetKind.Trickplay, ContentKey = key, LibraryFileId = file.Id, FileSize = file.Size, FileMtime = file.Mtime,
            GeneratorVersion = 1, ParamsJson = "{}", Units = units, Priority = priority,
        };

        public async Task<MediaAsset?> RowAsync(string key)
        {
            await using var db = Db();
            return await db.MediaAssets.AsNoTracking().FirstOrDefaultAsync(a => a.ContentKey == key);
        }

        public async Task WaitStateAsync(string key, MediaAssetState state, int seconds = 15)
            => await EngineTestSupport.WaitUntilAsync(() => RowAsync(key).GetAwaiter().GetResult()?.State == state, $"{key[..8]} is {state}", TimeSpan.FromSeconds(seconds));

        public async ValueTask DisposeAsync()
        {
            if (_host != null)
            {
                await Service.StopAsync(CancellationToken.None);
                _host.Dispose();
            }
            Context.Dispose();
        }
    }

    /// <summary> A handler that records <see cref="MediaJobService.Revision"/> inside its ready and drop hooks. </summary>
    private sealed class SettledHandler(MediaAssetKind kind) : ScriptedHandler(kind), IMediaJobSettled
    {
        public Func<long>? Revision { get; set; }

        public ConcurrentQueue<long> SeenInHook { get; } = new();

        public Task ReadyAsync(MediaAsset asset, CancellationToken cancellationToken)
        {
            SeenInHook.Enqueue(Revision!());
            return Task.CompletedTask;
        }

        public Task DroppedAsync(MediaAsset asset, MediaAssetState wasState, CancellationToken cancellationToken)
        {
            SeenInHook.Enqueue(Revision!());
            return Task.CompletedTask;
        }
    }

    /// <summary> A handler that names some of its assets as no longer wanted (<see cref="IMediaJobMaintained"/>). </summary>
    private sealed class MaintainedHandler(MediaAssetKind kind) : ScriptedHandler(kind), IMediaJobMaintained
    {
        public ConcurrentBag<int> Unwanted { get; } = [];

        public Task<IReadOnlyList<int>> StaleAsync(MediaServerDbContext db, CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<int>>(Unwanted.ToList());
    }

    /// <summary> Idle work of one kind: hands out what <see cref="Offer"/> holds once, then nothing (counts its looks). </summary>
    private sealed class OfferedBackfill(MediaAssetKind kind) : IMediaJobBackfill
    {
        private readonly ConcurrentQueue<MediaJobRequest> _offer = new();
        private int _looks;

        public MediaAssetKind Kind => kind;

        public int Looks => Volatile.Read(ref _looks);

        public void Offer(IEnumerable<MediaJobRequest> requests)
        {
            foreach (var request in requests) _offer.Enqueue(request);
        }

        public Task<IReadOnlyList<MediaJobRequest>> NextAsync(MediaServerDbContext db, int max, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _looks);
            var taken = new List<MediaJobRequest>();
            while (taken.Count < max && _offer.TryDequeue(out var request)) taken.Add(request);
            return Task.FromResult<IReadOnlyList<MediaJobRequest>>(taken);
        }
    }

    private static Rig NewRig(Action<MediaJobOptions>? tune = null, Action<MediaServerTestContext>? role = null, IMediaJobHandler? extra = null, ScriptedHandler? main = null,
                              IMediaJobBackfill? backfill = null)
    {
        var handler = main ?? new ScriptedHandler();
        Rig? rig = null;
        var options = new MediaJobOptions
        {
            IdlePoll = TimeSpan.FromMilliseconds(50), YieldPoll = TimeSpan.FromMilliseconds(20), MaintenanceInterval = TimeSpan.FromHours(1),
            BackfillInterval = TimeSpan.FromHours(1), RetryBackoff = TimeSpan.Zero,
            PlaybackPressureOverride = () => rig!.Pressure, PinnedFilesOverride = () => rig!.Pinned,
        };
        tune?.Invoke(options);
        var context = new MediaServerTestContext(services =>
        {
            services.AddSingleton<IMediaJobHandler>(handler);
            if (extra != null) services.AddSingleton(extra);
            if (backfill != null) services.AddSingleton(backfill);
            services.AddSingleton(options);
        });
        var media = Path.Combine(context.WorkDir, "media");
        Directory.CreateDirectory(media);
        rig = new Rig { Context = context, Handler = handler, Options = options, MediaFolder = media };
        role?.Invoke(context);
        return rig;
    }

    private static string Key(int n) => n.ToString("x64");

    /******************************************************************
     *  One job per key, order, bounds
     ******************************************************************/

    [Fact]
    public async Task One_content_key_makes_one_job_however_often_and_concurrently_it_is_asked_for()
    {
        await using var rig = NewRig();
        await rig.StartAsync();
        var file = await rig.FileAsync("one.mkv");
        var outcomes = await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => rig.Service.RequestAsync(Rig.Request(file, Key(1), MediaJobPriority.Interactive), default)));
        outcomes.Count(o => o == MediaJobRequestOutcome.Queued).Should().Be(1);
        outcomes.Should().OnlyContain(o => o == MediaJobRequestOutcome.Queued || o == MediaJobRequestOutcome.Pending);
        await rig.WaitStateAsync(Key(1), MediaAssetState.Ready);
        (await rig.Service.RequestAsync(Rig.Request(file, Key(1), MediaJobPriority.Playing), default)).Should().Be(MediaJobRequestOutcome.Ready);

        await using var db = rig.Db();
        (await db.MediaAssets.CountAsync()).Should().Be(1);
        rig.Handler.Runs.Should().ContainSingle();
        var row = await rig.RowAsync(Key(1));
        row!.UrlKey.Should().MatchRegex("^[0-9a-f]{64}$", "a random URL key is minted when it starts")
                   .And.NotBe(row.ContentKey, "URLs never derive from the content key");
        (row.Progress, row.Units, row.Bytes).Should().Be((5, 5, 500));
        rig.Service.Revision.Should().Be(0, "a set of a title on no one's Continue row is on no /home (previews and watched titles' sets move it)");
    }

    [Fact]
    public async Task A_request_for_a_job_that_is_just_starting_is_pending_and_never_queued_a_second_time()
    {
        // The window between a worker taking a job from the queue and the job's row turning Running: a request then (another
        // session of the same title) must join it, not queue the same key again.
        var started = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        await using var rig = NewRig(o => o.BeforeRun = _ =>
        {
            started.TrySetResult();
            return release.Task;
        });
        await rig.StartAsync();
        var file = await rig.FileAsync("starting.mkv");
        (await rig.Service.RequestAsync(Rig.Request(file, Key(1), MediaJobPriority.Interactive, units: 1), default)).Should().Be(MediaJobRequestOutcome.Queued);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        (await rig.Service.RequestAsync(Rig.Request(file, Key(1), MediaJobPriority.Playing, units: 1), default)).Should().Be(MediaJobRequestOutcome.Pending);
        (await rig.Service.SnapshotAsync(default)).Queued.Should().BeEmpty("the key is the claimed job's, not a second entry");
        release.SetResult();
        await rig.WaitStateAsync(Key(1), MediaAssetState.Ready);
        await Task.Delay(200);
        rig.Handler.Runs.Should().ContainSingle();
        (await rig.Service.SnapshotAsync(default)).Queued.Should().BeEmpty();
    }

    [Fact]
    public async Task Work_runs_by_priority_then_arrival_and_a_full_class_drops_new_requests_without_a_row()
    {
        await using var rig = NewRig(o => o.Capacity = new Dictionary<MediaJobPriority, int>
        {
            [MediaJobPriority.Playing] = 4, [MediaJobPriority.Interactive] = 4, [MediaJobPriority.HomeCandidate] = 4,
            [MediaJobPriority.Recent] = 4, [MediaJobPriority.Backfill] = 2,
        });
        await rig.StartAsync();
        var file = await rig.FileAsync("order.mkv");
        rig.Service.Pause();
        (await rig.Service.RequestAsync(Rig.Request(file, Key(1), MediaJobPriority.Backfill), default)).Should().Be(MediaJobRequestOutcome.Queued);
        (await rig.Service.RequestAsync(Rig.Request(file, Key(2), MediaJobPriority.Backfill), default)).Should().Be(MediaJobRequestOutcome.Queued);
        (await rig.Service.RequestAsync(Rig.Request(file, Key(3), MediaJobPriority.Backfill), default)).Should().Be(MediaJobRequestOutcome.Dropped);
        (await rig.RowAsync(Key(3))).Should().BeNull("a dropped request leaves nothing behind");
        (await rig.Service.RequestAsync(Rig.Request(file, Key(4), MediaJobPriority.HomeCandidate), default)).Should().Be(MediaJobRequestOutcome.Queued);
        (await rig.Service.RequestAsync(Rig.Request(file, Key(2), MediaJobPriority.Interactive), default)).Should().Be(MediaJobRequestOutcome.Pending, "raised");
        var snapshot = await rig.Service.SnapshotAsync(default);
        snapshot.Paused.Should().BeTrue();
        snapshot.Queued["trickplay"].Should().BeEquivalentTo(new Dictionary<string, int> { ["interactive"] = 1, ["homeCandidate"] = 1, ["backfill"] = 1 });
        rig.Handler.Runs.Should().BeEmpty("paused");

        rig.Service.Resume();
        foreach (var n in new[] { 1, 2, 4 }) await rig.WaitStateAsync(Key(n), MediaAssetState.Ready);
        var ids = new[] { 2, 4, 1 }.Select(n => rig.RowAsync(Key(n)).GetAwaiter().GetResult()!.Id).ToList();
        rig.Handler.Runs.Select(r => r.AssetId).Should().Equal(ids, "interactive, then home candidate, then backfill");
    }

    [Fact]
    public async Task Intro_and_credits_work_is_looked_for_and_runs_before_queued_previews_while_home_keeps_the_queue_busy()
    {
        // Idle work used to be looked for only once the queue was empty: a Home that kept queueing previews held intro and
        // credits detection back. Now it is looked for before a preview is taken, and runs first.
        var order = new ConcurrentQueue<(MediaAssetKind Kind, int AssetId)>();
        var previews = new ScriptedHandler(MediaAssetKind.Preview) { Order = order };
        var markers = new ScriptedHandler(MediaAssetKind.Markers) { Order = order };
        var supplier = new OfferedBackfill(MediaAssetKind.Markers);
        await using var rig = NewRig(o => o.BackfillInterval = TimeSpan.Zero, main: previews, extra: markers, backfill: supplier);
        await rig.StartAsync();
        var file = await rig.FileAsync("episode.mkv");
        rig.Service.Pause();
        foreach (var n in new[] { 1, 2, 3 })
            (await rig.Service.RequestAsync(Rig.Request(file, Key(n), MediaJobPriority.HomeCandidate, units: 2) with { Kind = MediaAssetKind.Preview }, default))
                .Should().Be(MediaJobRequestOutcome.Queued, "Home's cards queue their previews");
        await Task.Delay(200);                                            // a look begun before the pause has finished
        var looksWhilePaused = supplier.Looks;
        supplier.Offer(new[] { 11, 12 }.Select(n => Rig.Request(file, Key(n), MediaJobPriority.Backfill, units: 1) with { Kind = MediaAssetKind.Markers }));
        await Task.Delay(200);
        supplier.Looks.Should().Be(looksWhilePaused, "nothing is looked for while paused");

        rig.Service.Resume();
        foreach (var n in new[] { 1, 2, 3, 11, 12 }) await rig.WaitStateAsync(Key(n), MediaAssetState.Ready);
        order.Select(o => o.Kind).Should().Equal([MediaAssetKind.Markers, MediaAssetKind.Markers, MediaAssetKind.Preview, MediaAssetKind.Preview, MediaAssetKind.Preview],
            "intro and credits work is found before the first preview is taken, and runs before every preview, a Home card's included");
    }

    [Fact]
    public async Task Queued_work_its_handler_no_longer_wants_is_dropped_when_the_service_starts_before_it_can_run()
    {
        var handler = new MaintainedHandler(MediaAssetKind.Preview);
        await using var rig = NewRig(main: handler);
        await rig.StartAsync();
        var file = await rig.FileAsync("old-backfill.mkv");
        var settings = rig.Context.Settings.Current.Clone();
        settings.MediaJobsPaused = true;                                  // queued, never started
        rig.Context.Settings.Save(settings);
        (await rig.Service.RequestAsync(Rig.Request(file, Key(1), MediaJobPriority.Backfill, units: 1) with { Kind = MediaAssetKind.Preview }, default))
            .Should().Be(MediaJobRequestOutcome.Queued);
        (await rig.Service.RequestAsync(Rig.Request(file, Key(2), MediaJobPriority.Backfill, units: 1) with { Kind = MediaAssetKind.Preview }, default))
            .Should().Be(MediaJobRequestOutcome.Queued);
        handler.Unwanted.Add((await rig.RowAsync(Key(1)))!.Id);

        await rig.Context.SetEnabledAsync(false);
        await EngineTestSupport.WaitUntilAsync(() => !rig.Service.IsRunning, "the service stops with the media server");
        settings = rig.Context.Settings.Current.Clone();
        settings.MediaJobsPaused = false;
        rig.Context.Settings.Save(settings);
        await rig.Context.SetEnabledAsync(true);
        await rig.WaitStateAsync(Key(2), MediaAssetState.Ready);
        (await rig.RowAsync(Key(1))).Should().BeNull("dropped as the service started, before the queue was loaded");
        handler.Runs.Should().ContainSingle("only the wanted job ran");
    }

    [Fact]
    public async Task Rows_the_queue_had_no_room_for_come_back_in_its_order_intro_and_credits_before_previews()
    {
        await using var rig = NewRig(o => o.Capacity = new Dictionary<MediaJobPriority, int>
        {
            [MediaJobPriority.Playing] = 4, [MediaJobPriority.Interactive] = 4, [MediaJobPriority.HomeCandidate] = 4,
            [MediaJobPriority.Recent] = 4, [MediaJobPriority.Backfill] = 1,
        });
        await rig.StartAsync();
        var file = await rig.FileAsync("rows.mkv");
        var settings = rig.Context.Settings.Current.Clone();
        settings.MediaJobsPaused = true;                                  // the lasting switch: nothing runs after the restart
        rig.Context.Settings.Save(settings);
        await rig.Context.SetEnabledAsync(false);
        await EngineTestSupport.WaitUntilAsync(() => !rig.Service.IsRunning, "the service stops with the media server");

        // Two queued rows of the one-slot Backfill class: the older a preview, the newer intro and credits.
        await using (var db = rig.Db())
        {
            var at = DateTime.UtcNow.AddHours(-1);
            foreach (var (n, kind, minutes) in new[] { (1, MediaAssetKind.Preview, 0), (2, MediaAssetKind.Markers, 5) })
                db.MediaAssets.Add(new MediaAsset
                {
                    Kind = kind, LibraryFileId = file.Id, ContentKey = Key(n), FileSize = file.Size, FileMtime = file.Mtime, GeneratorVersion = 1,
                    State = MediaAssetState.Queued, Priority = (int)MediaJobPriority.Backfill, ParamsJson = "{}", Units = 1, RequestedAt = at.AddMinutes(minutes),
                });
            await db.SaveChangesAsync();
        }
        await rig.Context.SetEnabledAsync(true);
        await EngineTestSupport.WaitUntilAsync(() => rig.Service.IsRunning, "the service starts again");
        var queued = (await rig.Service.SnapshotAsync(default)).Queued;
        queued.Should().ContainKey("markers").WhoseValue.Should().BeEquivalentTo(new Dictionary<string, int> { ["backfill"] = 1 });
        queued.Should().NotContainKey("preview", "the newer intro and credits row took the one slot (it runs first), not the older preview");
    }

    /******************************************************************
     *  Preemption, yielding, pause
     ******************************************************************/

    [Fact]
    public async Task Better_work_preempts_a_running_job_at_its_next_step_and_the_job_resumes_where_it_was()
    {
        await using var rig = NewRig();
        await rig.StartAsync();
        var file = await rig.FileAsync("preempt.mkv");
        rig.Handler.UnitDelay = TimeSpan.FromMilliseconds(60);
        await rig.Service.RequestAsync(Rig.Request(file, Key(1), MediaJobPriority.Backfill, units: 20), default);
        await EngineTestSupport.WaitUntilAsync(() => rig.RowAsync(Key(1)).GetAwaiter().GetResult()!.Progress >= 3, "the backfill job is under way");

        await rig.Service.RequestAsync(Rig.Request(file, Key(2), MediaJobPriority.Playing, units: 2), default);
        await rig.WaitStateAsync(Key(2), MediaAssetState.Ready);
        await rig.WaitStateAsync(Key(1), MediaAssetState.Ready, 30);

        var backfill = (await rig.RowAsync(Key(1)))!.Id;
        var runs = rig.Handler.Runs.ToList();
        runs.Should().HaveCount(3, "backfill, the playing job, backfill again");
        runs[0].Should().Be((backfill, 0));
        runs[1].AssetId.Should().NotBe(backfill);
        runs[2].AssetId.Should().Be(backfill);
        runs[2].StartedAt.Should().BeGreaterThanOrEqualTo(3, "it resumed at its progress, not from the start");
        (await rig.Service.SnapshotAsync(default)).Preempted.Should().Be(1);
    }

    [Fact]
    public async Task Background_work_waits_while_playback_needs_the_encoders_or_while_paused_but_a_playing_title_never_waits()
    {
        await using var rig = NewRig();
        await rig.StartAsync();
        var file = await rig.FileAsync("yield.mkv");
        rig.Pinned.Add(file.Id);                                          // a live session plays it: its Playing work stays Playing
        rig.Pressure = true;
        await rig.Service.RequestAsync(Rig.Request(file, Key(1), MediaJobPriority.HomeCandidate, units: 3), default);
        await EngineTestSupport.WaitUntilAsync(() => rig.Service.SnapshotAsync(default).GetAwaiter().GetResult().Active is [{ Waiting: true }],
                                               "the home candidate waits at its first step");
        (await rig.Service.SnapshotAsync(default)).YieldingToPlayback.Should().BeTrue();

        await rig.Service.RequestAsync(Rig.Request(file, Key(2), MediaJobPriority.Playing, units: 3), default);
        await rig.WaitStateAsync(Key(2), MediaAssetState.Ready);
        (await rig.RowAsync(Key(1)))!.State.Should().NotBe(MediaAssetState.Ready, "still yielding to playback");

        rig.Pressure = false;
        await rig.WaitStateAsync(Key(1), MediaAssetState.Ready);

        // Paused (the setting): background work does not start; the title being played still gets its thumbnails.
        var settings = rig.Context.Settings.Current.Clone();
        settings.MediaJobsPaused = true;
        rig.Context.Settings.Save(settings);
        await rig.Service.RequestAsync(Rig.Request(file, Key(3), MediaJobPriority.Backfill, units: 1), default);
        await rig.Service.RequestAsync(Rig.Request(file, Key(4), MediaJobPriority.Playing, units: 1), default);
        await rig.WaitStateAsync(Key(4), MediaAssetState.Ready);
        await Task.Delay(300);
        (await rig.RowAsync(Key(3)))!.State.Should().Be(MediaAssetState.Queued);
        rig.Service.Resume();
        await rig.WaitStateAsync(Key(3), MediaAssetState.Ready);
    }

    /******************************************************************
     *  Restart survival, cancellation
     ******************************************************************/

    [Fact]
    public async Task Queued_and_running_work_survives_the_media_server_turning_off_and_on_and_resumes_at_its_progress()
    {
        await using var rig = NewRig();
        await rig.StartAsync();
        var file = await rig.FileAsync("restart.mkv");
        rig.Pinned.Add(file.Id);                                          // a live session plays it: its Playing work ignores the pause
        rig.Handler.UnitDelay = TimeSpan.FromMilliseconds(80);
        await rig.Service.RequestAsync(Rig.Request(file, Key(1), MediaJobPriority.Playing, units: 30), default);
        rig.Service.Pause();                                              // the backfill waits; the playing title's job does not
        await rig.Service.RequestAsync(Rig.Request(file, Key(2), MediaJobPriority.Backfill, units: 1), default);
        await EngineTestSupport.WaitUntilAsync(() => rig.RowAsync(Key(1)).GetAwaiter().GetResult()!.Progress >= 4, "under way");

        await rig.Context.SetEnabledAsync(false);
        await EngineTestSupport.WaitUntilAsync(() => !rig.Service.IsRunning, "the service stops with the media server");
        var stopped = (await rig.RowAsync(Key(1)))!;
        stopped.State.Should().Be(MediaAssetState.Running, "a stop writes nothing: the next start queues it again");
        stopped.Progress.Should().BeGreaterThanOrEqualTo(4);
        (await rig.RowAsync(Key(2)))!.State.Should().Be(MediaAssetState.Queued);
        (await rig.Service.RequestAsync(Rig.Request(file, Key(9), MediaJobPriority.Playing), default)).Should().Be(MediaJobRequestOutcome.Dropped, "off: nothing is queued");

        await rig.Context.SetEnabledAsync(true);
        await rig.WaitStateAsync(Key(1), MediaAssetState.Ready, 30);
        await rig.WaitStateAsync(Key(2), MediaAssetState.Ready);
        var row = (await rig.RowAsync(Key(1)))!;
        rig.Handler.Runs.Where(r => r.AssetId == row.Id).Select(r => r.StartedAt).Should().HaveCount(2).And.Contain(s => s >= 4, "resumed, not restarted");
    }

    [Fact]
    public async Task A_file_that_changes_on_disk_or_that_the_transcoder_replaces_stops_its_job_and_drops_the_asset()
    {
        await using var rig = NewRig();
        await rig.StartAsync();
        rig.Handler.UnitDelay = TimeSpan.FromMilliseconds(100);
        var changed = await rig.FileAsync("changed.mkv");
        await rig.Service.RequestAsync(Rig.Request(changed, Key(1), MediaJobPriority.Interactive, units: 40), default);
        await EngineTestSupport.WaitUntilAsync(() => rig.RowAsync(Key(1)).GetAwaiter().GetResult()!.Progress >= 1, "under way");
        await File.AppendAllTextAsync(changed.Path, "re-encoded");
        await EngineTestSupport.WaitUntilAsync(() => rig.RowAsync(Key(1)).GetAwaiter().GetResult() == null, "a stale version's asset is dropped");
        rig.Handler.Finished.Should().BeEmpty();
        rig.Handler.Deleted.Should().ContainSingle("its files go with it");

        // The transcoder deletes a file (library health): the running job stops at once, not at its next step.
        var deleted = await rig.FileAsync("deleted.mkv");
        rig.Handler.UnitDelay = TimeSpan.FromSeconds(30);
        await rig.Service.RequestAsync(Rig.Request(deleted, Key(2), MediaJobPriority.Interactive, units: 3), default);
        await EngineTestSupport.WaitUntilAsync(() => rig.Service.SnapshotAsync(default).GetAwaiter().GetResult().Active.Count == 1, "running");
        var clock = System.Diagnostics.Stopwatch.StartNew();
        rig.Context.Services.GetRequiredService<MediaFileEventSink>().FileDeleted(deleted.Path);
        await EngineTestSupport.WaitUntilAsync(() => rig.RowAsync(Key(2)).GetAwaiter().GetResult() == null, "the deleted file's asset is dropped");
        clock.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(10), "the event cancels the job mid-step");
    }

    [Fact]
    public async Task An_encode_holds_only_its_own_background_job_and_a_rollback_resumes_it_without_an_attempt()
    {
        var previews = new ScriptedHandler(MediaAssetKind.Preview);
        await using var rig = NewRig(extra: previews);
        await rig.StartAsync();
        var first = await rig.FileAsync("busy.mkv");
        var other = await rig.FileAsync("free.mkv");
        var sink = rig.Context.Services.GetRequiredService<MediaFileEventSink>();
        using (sink.BeginFileWrite(first.Path))
        {
            await rig.Service.RequestAsync(Rig.Request(first, Key(1), MediaJobPriority.HomeCandidate) with { Kind = MediaAssetKind.Preview }, default);
            await rig.Service.RequestAsync(Rig.Request(other, Key(2), MediaJobPriority.Backfill) with { Kind = MediaAssetKind.Preview }, default);
            await rig.WaitStateAsync(Key(2), MediaAssetState.Ready);
            var held = (await rig.RowAsync(Key(1)))!;
            (held.State, held.Attempts, held.StartedAt).Should().Be((MediaAssetState.Queued, 0, (DateTime?)null));
            previews.Runs.Should().ContainSingle();
        }
        await rig.WaitStateAsync(Key(1), MediaAssetState.Ready);
        previews.Runs.Should().HaveCount(2);
    }

    [Fact]
    public async Task A_failed_job_is_retried_a_few_times_then_refused_and_an_unavailable_one_never_again()
    {
        await using var rig = NewRig(o => o.MaxAttempts = 2);
        await rig.StartAsync();
        var file = await rig.FileAsync("fail.mkv");
        rig.Handler.Result = _ => MediaJobResult.Failure("synthetic failure");
        // A row the database holds as settled is answered from its settled state — the service saves and settles an outcome as
        // one step for requests (the next test pins the window).
        await rig.Service.RequestAsync(Rig.Request(file, Key(1), MediaJobPriority.Interactive, units: 1), default);
        await rig.WaitStateAsync(Key(1), MediaAssetState.Failed);
        (await rig.Service.RequestAsync(Rig.Request(file, Key(1), MediaJobPriority.Interactive, units: 1), default)).Should().Be(MediaJobRequestOutcome.Queued, "attempt 2");
        await EngineTestSupport.WaitUntilAsync(() => rig.RowAsync(Key(1)).GetAwaiter().GetResult() is { State: MediaAssetState.Failed, Attempts: 2 }, "failed twice");
        (await rig.Service.RequestAsync(Rig.Request(file, Key(1), MediaJobPriority.Interactive, units: 1), default)).Should().Be(MediaJobRequestOutcome.Refused);
        (await rig.Service.SnapshotAsync(default)).RecentFailures.Should().HaveCount(2).And.OnlyContain(f => f.Error == "synthetic failure");

        rig.Handler.Result = _ => MediaJobResult.Unavailable("no picture");
        await rig.Service.RequestAsync(Rig.Request(file, Key(2), MediaJobPriority.Interactive, units: 1), default);
        await rig.WaitStateAsync(Key(2), MediaAssetState.Unavailable);
        (await rig.Service.RequestAsync(Rig.Request(file, Key(2), MediaJobPriority.Playing, units: 1), default)).Should().Be(MediaJobRequestOutcome.Refused);
        rig.Handler.Runs.Should().HaveCount(3);
    }

    [Fact]
    public async Task A_request_while_an_outcome_is_being_saved_waits_for_it_and_is_never_answered_pending()
    {
        // The worker saved the failed row and has not settled the job in memory yet. A request in that window is not answered
        // Pending (memory still has the job claimed): it waits for the settle and is answered from the outcome — a failure with
        // attempts left is queued again.
        var saved  = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var issued = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var rig = NewRig(o =>
        {
            o.MaxAttempts = 2;
            o.AfterOutcomeSaved = async id =>
            {
                if (!saved.TrySetResult(id)) return;
                await issued.Task.WaitAsync(TimeSpan.FromSeconds(30));
            };
        });
        await rig.StartAsync();
        var file = await rig.FileAsync("settle.mkv");
        rig.Handler.Result = _ => MediaJobResult.Failure("synthetic failure");
        await rig.Service.RequestAsync(Rig.Request(file, Key(1), MediaJobPriority.Interactive, units: 1), default);
        await saved.Task.WaitAsync(TimeSpan.FromSeconds(30));
        (await rig.RowAsync(Key(1)))!.State.Should().Be(MediaAssetState.Failed, "the outcome is saved");
        var answer = rig.Service.RequestAsync(Rig.Request(file, Key(1), MediaJobPriority.Interactive, units: 1), default);   // memory's check ran here
        issued.SetResult();
        (await answer).Should().Be(MediaJobRequestOutcome.Queued, "the request waited for the settle, then queued attempt 2");
    }

    /******************************************************************
     *  Maintenance: caps, stale versions
     ******************************************************************/

    [Fact]
    public async Task Eviction_keeps_the_kind_within_its_cap_least_recently_used_first_and_spares_live_sessions_and_recent_use()
    {
        await using var rig = NewRig();
        await rig.StartAsync();
        rig.Handler.Cap = 1000;
        var now = DateTime.UtcNow;
        var files = new List<LibraryFile>();
        for (var i = 0; i < 4; i++) files.Add(await rig.FileAsync($"evict-{i}.mkv"));
        await using (var db = rig.Db())
        {
            // A: oldest; B: old but a live session plays its file; C: old; D: used minutes ago. 4 × 400 = 1600 > 1000.
            var used = new[] { now.AddDays(-9), now.AddDays(-8), now.AddDays(-7), now.AddMinutes(-5) };
            for (var i = 0; i < 4; i++)
                db.MediaAssets.Add(new MediaAsset
                {
                    Kind = MediaAssetKind.Trickplay, LibraryFileId = files[i].Id, ContentKey = Key(10 + i), FileSize = files[i].Size, FileMtime = files[i].Mtime,
                    GeneratorVersion = 1, State = MediaAssetState.Ready, ParamsJson = "{}", UrlKey = TrickplayLayout.NewUrlKey(), Units = 1, Progress = 1,
                    Bytes = 400, RequestedAt = used[i], ReadyAt = used[i], LastServedAt = used[i],
                });
            await db.SaveChangesAsync();
        }
        rig.Pinned.Add(files[1].Id);
        var revision = rig.Service.Revision;

        await rig.Service.MaintainAsync(default);

        (await rig.RowAsync(Key(10))).Should().BeNull("least recently used");
        (await rig.RowAsync(Key(11))).Should().NotBeNull("a live session plays it");
        (await rig.RowAsync(Key(12))).Should().BeNull("next least recently used: 800 ≤ 90 % of the cap");
        (await rig.RowAsync(Key(13))).Should().NotBeNull("used within the last hour");
        rig.Handler.Deleted.Should().HaveCount(2);
        rig.Service.Revision.Should().Be(revision, "these files are on no one's Continue row, so no /home carried their sets");
        (await rig.Service.SnapshotAsync(default)).Disk.Single(d => d.Kind == "trickplay").Should().Be(new MediaJobDiskInfo("trickplay", 2, 800, 1000));
    }

    [Fact]
    public async Task Maintenance_drops_assets_of_a_version_the_library_no_longer_has()
    {
        await using var rig = NewRig();
        await rig.StartAsync();
        var file = await rig.FileAsync("rescanned.mkv");
        await rig.Service.RequestAsync(Rig.Request(file, Key(1), MediaJobPriority.Interactive, units: 1), default);
        await rig.WaitStateAsync(Key(1), MediaAssetState.Ready);
        await using (var db = rig.Db())
            await db.LibraryFiles.Where(f => f.Id == file.Id).ExecuteUpdateAsync(s => s.SetProperty(f => f.Size, f => f.Size + 1));
        await rig.Service.MaintainAsync(default);
        (await rig.RowAsync(Key(1))).Should().BeNull();
        rig.Handler.Deleted.Should().ContainSingle();
    }


    /******************************************************************
     *  Preemption, deferrals, failures, caps and maintenance
     ******************************************************************/

    [Fact]
    public async Task A_playing_request_stops_a_running_lower_job_at_once_not_at_its_next_step_and_the_job_resumes_later()
    {
        // A preview encode is one unit (8–35 s here, minutes on a NAS); the shipped player fetches the manifest once.
        await using var rig = NewRig();
        await rig.StartAsync();
        var file = await rig.FileAsync("long-unit.mkv");
        rig.Handler.UnitDelay = TimeSpan.FromSeconds(30);
        await rig.Service.RequestAsync(Rig.Request(file, Key(1), MediaJobPriority.HomeCandidate, units: 2), default);
        await EngineTestSupport.WaitUntilAsync(() => rig.Service.SnapshotAsync(default).GetAwaiter().GetResult().Active.Count == 1, "the long unit runs");
        await Task.Delay(200);                                            // inside its 30 s unit now

        rig.Pinned.Add(file.Id);
        rig.Handler.UnitDelay = TimeSpan.FromMilliseconds(20);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        await rig.Service.RequestAsync(Rig.Request(file, Key(2), MediaJobPriority.Playing, units: 2), default);
        await rig.WaitStateAsync(Key(2), MediaAssetState.Ready);
        clock.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(10), "the running unit was stopped for the playing title, not waited for");
        (await rig.Service.SnapshotAsync(default)).Preempted.Should().Be(1);

        await rig.WaitStateAsync(Key(1), MediaAssetState.Ready, 30);
        var lower = (await rig.RowAsync(Key(1)))!;
        lower.Attempts.Should().Be(0, "a preemption is not a failed attempt");
        rig.Handler.Runs.Where(r => r.AssetId == lower.Id).Should().HaveCount(2, "queued again and run to the end");
    }

    [Fact]
    public async Task Playing_lasts_only_while_a_session_reads_the_file_and_is_never_stored()
    {
        // Playing must not outlive its session, ignore Pause or survive a restart.
        await using var rig = NewRig();
        await rig.StartAsync();
        var file = await rig.FileAsync("ended-session.mkv");
        rig.Service.Pause();
        (await rig.Service.RequestAsync(Rig.Request(file, Key(1), MediaJobPriority.Playing, units: 3), default)).Should().Be(MediaJobRequestOutcome.Queued);
        (await rig.RowAsync(Key(1)))!.Priority.Should().Be((int)MediaJobPriority.Interactive, "the database never stores Playing");
        // No live session reads the file: at its first step it becomes Interactive, so the pause applies.
        await EngineTestSupport.WaitUntilAsync(() => rig.Service.SnapshotAsync(default).GetAwaiter().GetResult().Active is [{ Waiting: true, Priority: "interactive" }],
                                               "the job of an ended session waits for the pause as an interactive job");
        (await rig.RowAsync(Key(1)))!.State.Should().Be(MediaAssetState.Running);
        rig.Service.Resume();
        await rig.WaitStateAsync(Key(1), MediaAssetState.Ready);

        // A Playing row left in the database (an older build) is lowered when the media server starts.
        await using (var db = rig.Db())
        {
            db.MediaAssets.Add(new MediaAsset
            {
                Kind = MediaAssetKind.Trickplay, LibraryFileId = file.Id, ContentKey = Key(2), FileSize = file.Size, FileMtime = file.Mtime, GeneratorVersion = 1,
                State = MediaAssetState.Queued, Priority = (int)MediaJobPriority.Playing, ParamsJson = "{}", Units = 1, RequestedAt = DateTime.UtcNow,
            });
            await db.SaveChangesAsync();
        }
        rig.Service.Pause();
        await rig.Context.SetEnabledAsync(false);
        await EngineTestSupport.WaitUntilAsync(() => !rig.Service.IsRunning, "off");
        var settings = rig.Context.Settings.Current.Clone();
        settings.MediaJobsPaused = true;
        rig.Context.Settings.Save(settings);
        await rig.Context.SetEnabledAsync(true);
        await EngineTestSupport.WaitUntilAsync(() => rig.Service.IsRunning, "on again");
        (await rig.RowAsync(Key(2)))!.Priority.Should().Be((int)MediaJobPriority.Interactive, "a restart never revives Playing work");
        await Task.Delay(300);
        (await rig.RowAsync(Key(2)))!.State.Should().Be(MediaAssetState.Queued, "paused: it no longer jumps the pause");
    }

    [Fact]
    public async Task A_deferred_job_is_queued_again_without_an_attempt_and_fails_only_after_too_many_deferrals_in_a_row()
    {
        // A time limit that ran out at idle priority, or a busy index builder, must not count as a failed attempt.
        await using var rig = NewRig(o => o.MaxDeferrals = 2);
        await rig.StartAsync();
        var file = await rig.FileAsync("deferred.mkv");
        var throws = 0;
        rig.Handler.Throw = _ => Interlocked.Increment(ref throws) <= 1 ? new MediaJobInterruptedException(MediaJobInterruption.Deferred, "synthetic time limit") : null;
        await rig.Service.RequestAsync(Rig.Request(file, Key(1), MediaJobPriority.Interactive, units: 1), default);
        await rig.WaitStateAsync(Key(1), MediaAssetState.Ready);
        var ready = (await rig.RowAsync(Key(1)))!;
        ready.Attempts.Should().Be(0, "a deferral is not an attempt");
        rig.Handler.Runs.Where(r => r.AssetId == ready.Id).Should().HaveCount(2);

        rig.Handler.Throw = _ => new MediaJobInterruptedException(MediaJobInterruption.Deferred, "synthetic time limit");
        await rig.Service.RequestAsync(Rig.Request(file, Key(2), MediaJobPriority.Interactive, units: 1), default);
        await rig.WaitStateAsync(Key(2), MediaAssetState.Failed);
        var failed = (await rig.RowAsync(Key(2)))!;
        failed.Attempts.Should().Be(1, "three deferrals in a row (more than MaxDeferrals = 2) are one failure");
        failed.Error.Should().Contain("Deferred 2 times in a row").And.Contain("synthetic time limit");
        rig.Handler.Runs.Where(r => r.AssetId == failed.Id).Should().HaveCount(3);
        (await rig.Service.SnapshotAsync(default)).Deferred.Should().Be(3, "one for the first asset, two for the second");
    }

    [Fact]
    public async Task An_unexpected_exception_records_only_its_type_and_a_failed_asset_queued_again_gets_a_new_url_key()
    {
        // An IOException's message names a sheet or preview path that holds the asset's live key.
        await using var rig = NewRig();
        await rig.StartAsync();
        var file = await rig.FileAsync("disk-full.mkv");
        string? leaked = null;
        rig.Handler.Throw = context =>
        {
            var metadata = Path.GetDirectoryName(Path.GetDirectoryName(context.ScratchDirectory))!;
            leaked = Path.Combine(metadata, "trickplay", "sheets", context.Asset.UrlKey![..2], TrickplayLayout.SheetKey(context.Asset.UrlKey, 0) + ".jpg.tmp");
            return new IOException($"Could not write '{leaked}': no space left on device");
        };
        await rig.Service.RequestAsync(Rig.Request(file, Key(1), MediaJobPriority.Interactive, units: 1), default);
        await rig.WaitStateAsync(Key(1), MediaAssetState.Failed);
        var failed = (await rig.RowAsync(Key(1)))!;
        failed.Error.Should().Be("IOException while making the trickplay.");
        var shown = (await rig.Service.SnapshotAsync(default)).RecentFailures.Single().Error;
        foreach (var text in new[] { failed.Error!, shown })
        {
            text.Should().NotContain(failed.UrlKey!).And.NotContain(TrickplayLayout.SheetKey(failed.UrlKey!, 0)).And.NotContain(Path.GetDirectoryName(leaked!)!);
        }
        // Handler texts are kept, minus paths under the metadata folder and any 64-hex run.
        rig.Service.Redact($"ffmpeg: '{leaked}' failed").Should().Be("ffmpeg: '<metadata file>' failed");
        rig.Service.Redact("token " + failed.UrlKey).Should().Be("token <key>");

        rig.Handler.Throw = null;
        (await rig.Service.RequestAsync(Rig.Request(file, Key(1), MediaJobPriority.Interactive, units: 1), default)).Should().Be(MediaJobRequestOutcome.Queued);
        await rig.WaitStateAsync(Key(1), MediaAssetState.Ready);
        (await rig.RowAsync(Key(1)))!.UrlKey.Should().MatchRegex("^[0-9a-f]{64}$").And.NotBe(failed.UrlKey, "a retried asset never reuses a key a failure text may have named");
    }

    [Fact]
    public async Task The_home_revision_moves_after_the_kinds_hooks_ran_and_never_for_resume_frames()
    {
        // Arch minor: the revision moved before the preview index was updated (a new ETag with an old body), and for every kind.
        var frames = new SettledHandler(MediaAssetKind.ResumeFrame);
        var previews = new SettledHandler(MediaAssetKind.Preview);
        await using var rig = NewRig(extra: frames, main: previews);
        previews.Revision = frames.Revision = () => rig.Service.Revision;
        await rig.StartAsync();
        var file = await rig.FileAsync("revision.mkv");
        var before = rig.Service.Revision;
        await rig.Service.RequestAsync(Rig.Request(file, Key(1), MediaJobPriority.Interactive, units: 1) with { Kind = MediaAssetKind.Preview }, default);
        await rig.WaitStateAsync(Key(1), MediaAssetState.Ready);
        await EngineTestSupport.WaitUntilAsync(() => rig.Service.Revision > before, "a ready preview moves the revision");
        previews.SeenInHook.Should().Equal([before], "the hook (the preview index) ran before the revision moved");

        var frame = Rig.Request(file, Key(2), MediaJobPriority.Interactive, units: 1) with { Kind = MediaAssetKind.ResumeFrame };
        var afterSet = rig.Service.Revision;
        await rig.Service.RequestAsync(frame, default);
        await rig.WaitStateAsync(Key(2), MediaAssetState.Ready);
        await Task.Delay(200);
        rig.Service.Revision.Should().Be(afterSet, "resume frames move the profile's state revision, not /home's asset revision");
        frames.SeenInHook.Should().ContainSingle();
    }

    [Fact]
    public async Task Above_the_hard_share_eviction_removes_recently_used_assets_too_and_new_work_is_refused_at_the_cap()
    {
        // The one-hour grace must not exempt everything handed out, and request paths must check the cap.
        await using var rig = NewRig();
        await rig.StartAsync();
        rig.Handler.Cap = 1000;
        var files = new List<LibraryFile>();
        for (var i = 0; i < 4; i++) files.Add(await rig.FileAsync($"hard-{i}.mkv"));
        var now = DateTime.UtcNow;
        await using (var db = rig.Db())
        {
            for (var i = 0; i < 4; i++)                                    // 4 × 400 = 1600, every one used minutes ago (inside the grace)
                db.MediaAssets.Add(new MediaAsset
                {
                    Kind = MediaAssetKind.Trickplay, LibraryFileId = files[i].Id, ContentKey = Key(20 + i), FileSize = files[i].Size, FileMtime = files[i].Mtime,
                    GeneratorVersion = 1, State = MediaAssetState.Ready, ParamsJson = "{}", UrlKey = TrickplayLayout.NewUrlKey(), Units = 1, Progress = 1, Bytes = 400,
                    RequestedAt = now.AddMinutes(-10 + i), ReadyAt = now.AddMinutes(-10 + i), LastServedAt = now.AddMinutes(-10 + i),
                });
            await db.SaveChangesAsync();
        }
        rig.Pinned.Add(files[0].Id);                                       // the least recently used one is read by a live session
        await rig.Service.MaintainAsync(default);
        (await rig.RowAsync(Key(20))).Should().NotBeNull("a live session's set is never evicted");
        (await rig.RowAsync(Key(21))).Should().BeNull("above 110 % of the cap the grace no longer protects it");
        (await rig.RowAsync(Key(22))).Should().BeNull();
        (await rig.RowAsync(Key(23))).Should().NotBeNull("down to the cap: 800 ≤ 1000");
        rig.Service.ReadyBytes(MediaAssetKind.Trickplay).Should().Be(800);

        // Exactly at the cap: a new asset below Playing is refused; a playing title's still made.
        await using (var db = rig.Db())
            await db.MediaAssets.Where(a => a.ContentKey == Key(23)).ExecuteUpdateAsync(s => s.SetProperty(a => a.Bytes, 600L));
        await rig.Service.MaintainAsync(default);
        rig.Service.ReadyBytes(MediaAssetKind.Trickplay).Should().Be(1000);
        var extra = await rig.FileAsync("hard-extra.mkv");
        (await rig.Service.RequestAsync(Rig.Request(extra, Key(30), MediaJobPriority.Interactive), default)).Should().Be(MediaJobRequestOutcome.Dropped);
        (await rig.Service.RequestAsync(Rig.Request(extra, Key(31), MediaJobPriority.HomeCandidate), default)).Should().Be(MediaJobRequestOutcome.Dropped);
        (await rig.RowAsync(Key(30))).Should().BeNull("refused before any row is written");
        rig.Pinned.Add(extra.Id);
        (await rig.Service.RequestAsync(Rig.Request(extra, Key(32), MediaJobPriority.Playing), default)).Should().Be(MediaJobRequestOutcome.Queued);
    }

    [Fact]
    public async Task Maintenance_drops_assets_of_a_file_in_no_library_at_once_and_of_one_missing_for_more_than_a_day()
    {
        // Removing a library must not leave its extras (and their URLs) for the 30-day missing-file grace.
        await using var rig = NewRig();
        await rig.StartAsync();
        var orphaned = await rig.FileAsync("orphaned.mkv");
        var blip = await rig.FileAsync("blip.mkv");
        var gone = await rig.FileAsync("gone.mkv");
        await using (var db = rig.Db())
        {
            var library = new Library { Name = "Synthetic Library", Kind = LibraryKind.Video };
            db.Libraries.Add(library);
            await db.SaveChangesAsync();
            db.LibraryFileMembers.AddRange(new LibraryFileMember { LibraryId = library.Id, LibraryFileId = blip.Id }, new LibraryFileMember { LibraryId = library.Id, LibraryFileId = gone.Id });
            await db.SaveChangesAsync();
        }
        foreach (var (file, key) in new[] { (orphaned, Key(1)), (blip, Key(2)), (gone, Key(3)) })
        {
            await rig.Service.RequestAsync(Rig.Request(file, key, MediaJobPriority.Interactive, units: 1), default);
            await rig.WaitStateAsync(key, MediaAssetState.Ready);
        }
        await using (var db = rig.Db())
        {
            var now = DateTime.UtcNow;
            await db.LibraryFiles.Where(f => f.Id == orphaned.Id).ExecuteUpdateAsync(s => s.SetProperty(f => f.MissingSince, now));            // a deleted library
            await db.LibraryFiles.Where(f => f.Id == blip.Id).ExecuteUpdateAsync(s => s.SetProperty(f => f.MissingSince, now.AddHours(-2)));  // a short outage
            await db.LibraryFiles.Where(f => f.Id == gone.Id).ExecuteUpdateAsync(s => s.SetProperty(f => f.MissingSince, now.AddDays(-2)));   // deleted from disk
        }
        await rig.Service.MaintainAsync(default);
        (await rig.RowAsync(Key(1))).Should().BeNull("in no library any more");
        (await rig.RowAsync(Key(2))).Should().NotBeNull("missing for a few hours, still in its library");
        (await rig.RowAsync(Key(3))).Should().BeNull("missing for more than a day");
    }

    [Fact]
    public async Task A_file_rewritten_in_place_with_the_same_size_stops_its_job_within_seconds_mid_unit()
    {
        // A same-size in-place rewrite (new mtime only) is seen within seconds mid-unit, not only at the next step.
        await using var rig = NewRig(o => o.FileWatchInterval = TimeSpan.FromMilliseconds(200));
        await rig.StartAsync();
        var file = await rig.FileAsync("rewritten.mkv");
        rig.Handler.UnitDelay = TimeSpan.FromSeconds(30);
        await rig.Service.RequestAsync(Rig.Request(file, Key(1), MediaJobPriority.Interactive, units: 2), default);
        await EngineTestSupport.WaitUntilAsync(() => rig.Service.SnapshotAsync(default).GetAwaiter().GetResult().Active.Count == 1, "running");
        await Task.Delay(300);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        File.SetLastWriteTimeUtc(file.Path, File.GetLastWriteTimeUtc(file.Path).AddMinutes(5));
        new FileInfo(file.Path).Length.Should().Be(file.Size, "same size: only the mtime tells");
        await EngineTestSupport.WaitUntilAsync(() => rig.RowAsync(Key(1)).GetAwaiter().GetResult() == null, "the stale version's asset is dropped");
        clock.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(10), "the file watch stops the job inside its 30 s unit");
        rig.Handler.Finished.Should().BeEmpty();
    }

    [Fact]
    public async Task Retry_failed_queues_every_failed_asset_again_with_its_attempts_reset()
    {
        await using var rig = NewRig(o => o.MaxAttempts = 1);
        await rig.StartAsync();
        var file = await rig.FileAsync("retry.mkv");
        rig.Handler.Result = _ => MediaJobResult.Failure("synthetic failure");
        await rig.Service.RequestAsync(Rig.Request(file, Key(1), MediaJobPriority.Interactive, units: 1), default);
        await rig.WaitStateAsync(Key(1), MediaAssetState.Failed);
        var failed = (await rig.RowAsync(Key(1)))!;
        (await rig.Service.RequestAsync(Rig.Request(file, Key(1), MediaJobPriority.Interactive, units: 1), default)).Should().Be(MediaJobRequestOutcome.Refused);

        (await rig.Service.SnapshotAsync(default)).FailedAssets.Should().Be(1, "the Jobs page offers Retry failed");
        rig.Handler.Result = null;
        (await rig.Service.RetryFailedAsync(default)).Should().Be(1);
        await rig.WaitStateAsync(Key(1), MediaAssetState.Ready);
        var ready = (await rig.RowAsync(Key(1)))!;
        ready.Attempts.Should().Be(0);
        ready.UrlKey.Should().NotBe(failed.UrlKey);
        var snapshot = await rig.Service.SnapshotAsync(default);
        snapshot.RecentFailures.Should().BeEmpty("the admin asked for a fresh start");
        snapshot.FailedAssets.Should().Be(0);
    }

    [Fact]
    public async Task Trickplay_backfill_skips_dolby_vision_profile_5_and_stops_at_eighty_percent_of_the_cap()
    {
        // No make→evict loop past the cap, and no backfill stalled behind ≥ 16 files that can never have a set.
        await using var rig = NewRig();
        await rig.StartAsync();
        rig.Handler.Cap = 1000;
        var plain = await rig.FileAsync("plain.mkv");
        var dolby = await rig.FileAsync("dolby-p5.mkv");
        await using (var db = rig.Db())
        {
            var library = new Library { Name = "Synthetic Thumbnails", Kind = LibraryKind.Video, TrickplayEnabled = true };
            db.Libraries.Add(library);
            await db.SaveChangesAsync();
            db.LibraryFileMembers.AddRange(new LibraryFileMember { LibraryId = library.Id, LibraryFileId = plain.Id }, new LibraryFileMember { LibraryId = library.Id, LibraryFileId = dolby.Id });
            await db.LibraryFiles.Where(f => f.Id == dolby.Id).ExecuteUpdateAsync(s => s.SetProperty(f => f.DolbyVisionProfile, 5));
            await db.SaveChangesAsync();
        }
        var trickplay = new TrickplayService(rig.Service, rig.Context.Services.GetRequiredService<IDbContextFactory<MediaServerDbContext>>());
        // One request per look: the newest file (Dolby Vision profile 5) must not take the look's only place.
        await using (var db = rig.Db())
            (await trickplay.NextAsync(db, 1, default)).Select(r => r.LibraryFileId).Should().Equal([plain.Id], "Dolby Vision profile 5 is never asked for");

        await using (var db = rig.Db())
        {
            db.MediaAssets.Add(new MediaAsset
            {
                Kind = MediaAssetKind.Trickplay, LibraryFileId = dolby.Id, ContentKey = Key(40), FileSize = dolby.Size, FileMtime = dolby.Mtime, GeneratorVersion = 1,
                State = MediaAssetState.Ready, ParamsJson = "{}", UrlKey = TrickplayLayout.NewUrlKey(), Units = 1, Progress = 1, Bytes = 800,
                RequestedAt = DateTime.UtcNow, ReadyAt = DateTime.UtcNow, LastServedAt = DateTime.UtcNow,
            });
            await db.SaveChangesAsync();
        }
        await rig.Service.MaintainAsync(default);                          // re-reads the ready bytes (800 of 1000)
        await using (var db = rig.Db())
            (await trickplay.NextAsync(db, 16, default)).Should().BeEmpty("at 80 % of the cap idle backfill stops (eviction goes down to 90 %: no make–evict loop)");
    }

    /******************************************************************
     *  Deferral counts, unreachable files and stale generator versions
     ******************************************************************/

    /// <summary> A handler of <see cref="MediaAssetKind.Preview"/> whose every run follows a script (run number from 1). </summary>
    private sealed class PlannedHandler(Func<int, IMediaJobContext, CancellationToken, Task<MediaJobResult>> plan) : IMediaJobHandler
    {
        private int _runs;

        public MediaAssetKind Kind => MediaAssetKind.Preview;

        public int Runs => Volatile.Read(ref _runs);

        public Task<MediaJobResult> RunAsync(IMediaJobContext context, CancellationToken cancellationToken) => plan(Interlocked.Increment(ref _runs), context, cancellationToken);

        public long Delete(MediaAsset asset) => 0;

        public int Sweep(IReadOnlyCollection<MediaAsset> assets) => 0;
    }

    /// <summary> A scripted handler whose assets are found by a content key naming generator version 2. </summary>
    private sealed class VersionedHandler() : ScriptedHandler(MediaAssetKind.Trickplay), IMediaJobVersioned
    {
        public int GeneratorVersion => 2;
    }

    [Fact]
    public async Task Progress_between_deferrals_starts_their_count_again_and_every_asset_has_a_ceiling_of_deferrals()
    {
        // The in-a-row count starts again on progress: a starved encode that moved its frame count must not count, or a slow
        // title would fail after MaxDeferrals.
        static MediaJobInterruptedException Defer(bool advanced) => new(MediaJobInterruption.Deferred, "synthetic starvation") { Advanced = advanced };
        var steps = new PlannedHandler(async (run, context, token) =>
        {
            switch (run)
            {
                case 1 or 2 or 4 or 6: throw Defer(false);                         // no progress: 1, 2 | 2 | 2
                case 3:                                                             // a unit done, then deferred: the count starts again (1)
                    await context.StepAsync(context.Asset.Progress + 1, 0, token);
                    throw Defer(false);
                case 5: throw Defer(true);                                          // frames inside the unit: starts again (1)
                default:
                    await context.StepAsync(context.Asset.Units, 0, token);
                    return MediaJobResult.Done(10);
            }
        });
        await using var rig = NewRig(o => { o.MaxDeferrals = 2; o.MaxDeferralsInAll = 6; }, extra: steps);
        await rig.StartAsync();
        var file = await rig.FileAsync("advancing.mkv");
        await rig.Service.RequestAsync(Rig.Request(file, Key(1), MediaJobPriority.Interactive, units: 4) with { Kind = MediaAssetKind.Preview }, default);
        await rig.WaitStateAsync(Key(1), MediaAssetState.Ready);
        (await rig.RowAsync(Key(1)))!.Attempts.Should().Be(0, "never three deferrals in a row without progress");
        steps.Runs.Should().Be(7);

        // A job that advances every time and still never finishes ends at the ceiling: one failed attempt, not a loop.
        var forever = new PlannedHandler((_, _, _) => throw Defer(true));
        await using var other = NewRig(o => { o.MaxDeferrals = 2; o.MaxDeferralsInAll = 6; }, extra: forever);
        await other.StartAsync();
        var looping = await other.FileAsync("looping.mkv");
        await other.Service.RequestAsync(Rig.Request(looping, Key(2), MediaJobPriority.Interactive, units: 1) with { Kind = MediaAssetKind.Preview }, default);
        await other.WaitStateAsync(Key(2), MediaAssetState.Failed);
        var failed = (await other.RowAsync(Key(2)))!;
        failed.Attempts.Should().Be(1);
        failed.Error.Should().Contain("Deferred 6 times").And.Contain("synthetic starvation");
        forever.Runs.Should().Be(7, "six deferrals, the seventh is the failure");
    }

    [Fact]
    public async Task A_decode_its_file_cut_short_after_frames_came_out_is_no_progress_and_fails_after_the_deferrals_in_a_row()
    {
        // An Unreadable deferral never carries Advanced, even when frames came out first: a persistent mid-file read error (a bad
        // sector, a flaky share whose stat still works: the step boundary never waits) would otherwise re-decode the unit up to
        // MaxDeferralsInAll times back to back. Nothing of the unit is kept, so it counts in a row — as the scan and the preview
        // encode cut short do.
        var unreadable = new PlannedHandler((_, _, _) => throw KeyframeDecoder.Deferral(KeyframeDecodeEnd.Unreadable, advanced: true, "the decode of sheet 0")!);
        await using var rig = NewRig(o => { o.MaxDeferrals = 2; o.MaxDeferralsInAll = 6; }, extra: unreadable);
        await rig.StartAsync();
        var file = await rig.FileAsync("bad-sector.mkv");
        await rig.Service.RequestAsync(Rig.Request(file, Key(1), MediaJobPriority.Interactive, units: 1) with { Kind = MediaAssetKind.Preview }, default);
        await rig.WaitStateAsync(Key(1), MediaAssetState.Failed);
        var failed = (await rig.RowAsync(Key(1)))!;
        failed.Attempts.Should().Be(1);
        failed.Error.Should().Contain("Deferred 2 times in a row").And.Contain("could not read its file part way");
        unreadable.Runs.Should().Be(3, "two deferrals in a row are allowed, the third is the failure — not six more re-decodes");

        // A starved decode that produced frames still starts the count again.
        KeyframeDecoder.Deferral(KeyframeDecodeEnd.Starved, advanced: true, "the decode")!.Advanced.Should().BeTrue();
        KeyframeDecoder.Deferral(KeyframeDecodeEnd.Unreadable, advanced: true, "the decode")!.Advanced.Should().BeFalse();
    }

    [Fact]
    public async Task A_file_that_is_briefly_unreachable_keeps_its_job_and_one_that_stays_away_is_deferred_with_its_progress()
    {
        // The 2 s file watch must not treat a missing file as a changed one — a 3 s rename-away (an SMB reconnect) must not kill a
        // running encode or drop its asset.
        await using var rig = NewRig(o =>
        {
            o.FileWatchInterval = TimeSpan.FromMilliseconds(100);
            o.FileUnreachableGrace = TimeSpan.FromSeconds(20);
            o.MaxDeferrals = 100;
            o.MaxDeferralsInAll = 100;
        });
        await rig.StartAsync();
        var file = await rig.FileAsync("share.mkv");
        rig.Handler.UnitDelay = TimeSpan.FromMilliseconds(700);
        await rig.Service.RequestAsync(Rig.Request(file, Key(1), MediaJobPriority.Interactive, units: 3), default);
        await EngineTestSupport.WaitUntilAsync(() => rig.Service.SnapshotAsync(default).GetAwaiter().GetResult().Active.Count == 1, "running");
        var away = file.Path + ".away";
        File.Move(file.Path, away);                                        // same size and mtime: the share reconnects
        await Task.Delay(1500);                                            // many watch ticks and a step boundary
        File.Move(away, file.Path);
        await rig.WaitStateAsync(Key(1), MediaAssetState.Ready);
        var kept = (await rig.RowAsync(Key(1)))!;
        kept.Attempts.Should().Be(0);
        rig.Handler.Runs.Where(r => r.AssetId == kept.Id).Should().ContainSingle("the job was never stopped");
        rig.Handler.Deleted.Should().BeEmpty("its files were never dropped");
        (await rig.Service.SnapshotAsync(default)).Deferred.Should().Be(0);

        // Away for longer than a step boundary waits: deferred with its progress, made when the file is back.
        rig.Options.FileUnreachableGrace = TimeSpan.FromMilliseconds(300);
        await rig.Service.RequestAsync(Rig.Request(file, Key(2), MediaJobPriority.Interactive, units: 3), default);
        await EngineTestSupport.WaitUntilAsync(() => rig.RowAsync(Key(2)).GetAwaiter().GetResult()!.Progress >= 1, "under way");
        File.Move(file.Path, away);
        await EngineTestSupport.WaitUntilAsync(() => rig.Service.SnapshotAsync(default).GetAwaiter().GetResult().Deferred >= 2, "deferred while the file is away");
        var waiting = (await rig.RowAsync(Key(2)))!;
        (waiting.Attempts, waiting.Progress >= 1).Should().Be((0, true), "no attempt counted and the progress kept");
        File.Move(away, file.Path);
        await rig.WaitStateAsync(Key(2), MediaAssetState.Ready);
        var made = (await rig.RowAsync(Key(2)))!;
        made.Attempts.Should().Be(0);
        rig.Handler.Runs.Where(r => r.AssetId == made.Id).Should().Contain(r => r.StartedAt >= 1, "a later run resumed where the first stopped");

        // An ffmpeg that failed while its file was out of reach (seen by the watch) is deferred, not a failed attempt. The outage
        // is shorter than the grace: a step boundary may meet it too (on a busy machine the outage can begin before the first
        // step or outlast the unit), and it waits it out instead of deferring; only the failure defers.
        rig.Options.FileUnreachableGrace = TimeSpan.FromSeconds(20);
        var failures = 0;
        rig.Handler.Result = context => context.Asset.ContentKey == Key(3) && Interlocked.Increment(ref failures) == 1
                                            ? MediaJobResult.Failure("synthetic read error during the outage")
                                            : MediaJobResult.Done(context.Asset.Units * 100L);
        rig.Handler.UnitDelay = TimeSpan.FromMilliseconds(1500);
        var started = new TaskCompletionSource<IMediaJobContext>(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Handler.Started = context => { if (context.Asset.ContentKey == Key(3)) started.TrySetResult(context); };
        var deferredBefore = (await rig.Service.SnapshotAsync(default)).Deferred;
        await rig.Service.RequestAsync(Rig.Request(file, Key(3), MediaJobPriority.Interactive, units: 1), default);
        var running = await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        File.Move(file.Path, away);
        // Back once the job has seen the outage: its watch inside the unit, or a step boundary that waits for the file when a
        // busy host ran no watch tick while it was away.
        await EngineTestSupport.WaitUntilAsync(() => running.FileUnreachableSightings() >= 1, "the job saw its file out of reach", TimeSpan.FromSeconds(10));
        File.Move(away, file.Path);
        await rig.WaitStateAsync(Key(3), MediaAssetState.Ready);
        (await rig.RowAsync(Key(3)))!.Attempts.Should().Be(0, "the failure came while the file could not be read");
        (await rig.Service.SnapshotAsync(default)).Deferred.Should().Be(deferredBefore + 1);
    }

    [Fact]
    public async Task Maintenance_drops_assets_another_generator_version_made_but_not_those_a_live_session_reads()
    {
        // After a trickplay generator-version bump the version-1 sets must not stay ready for good — counted toward the cap and
        // the 80 % backfill guard, their URLs answering 200.
        var handler = new VersionedHandler();
        await using var rig = NewRig(main: handler);
        await rig.StartAsync();
        var file = await rig.FileAsync("upgraded.mkv");
        var live = await rig.FileAsync("live.mkv");
        await using (var db = rig.Db())
        {
            foreach (var (n, target, version, state, bytes) in new[]
                     {
                         (1, file, 1, MediaAssetState.Ready, 300L), (2, file, 2, MediaAssetState.Ready, 500L), (3, file, 1, MediaAssetState.Queued, 0L),
                         (4, live, 1, MediaAssetState.Ready, 70L),
                     })
                db.MediaAssets.Add(new MediaAsset
                {
                    Kind = MediaAssetKind.Trickplay, LibraryFileId = target.Id, ContentKey = Key(n), FileSize = target.Size, FileMtime = target.Mtime, GeneratorVersion = version,
                    State = state, ParamsJson = "{}", Units = 1, Bytes = bytes, UrlKey = TrickplayLayout.NewUrlKey(), RequestedAt = DateTime.UtcNow,
                    ReadyAt = state == MediaAssetState.Ready ? DateTime.UtcNow : null, LastServedAt = DateTime.UtcNow,
                });
            await db.SaveChangesAsync();
        }
        rig.Pinned.Add(live.Id);
        await rig.Service.MaintainAsync(default);
        (await rig.RowAsync(Key(1))).Should().BeNull("a ready set of the old version goes with its files");
        (await rig.RowAsync(Key(3))).Should().BeNull("old-version work is never asked for again");
        (await rig.RowAsync(Key(2)))!.State.Should().Be(MediaAssetState.Ready);
        (await rig.RowAsync(Key(4))).Should().NotBeNull("a live session reads that file: kept until it ends");
        rig.Service.ReadyBytes(MediaAssetKind.Trickplay).Should().Be(570, "the cap and the backfill guard count the current version (and the pinned one) only");
        handler.Deleted.Should().HaveCount(2);

        rig.Pinned.Clear();
        await rig.Service.MaintainAsync(default);
        (await rig.RowAsync(Key(4))).Should().BeNull();
        rig.Service.ReadyBytes(MediaAssetKind.Trickplay).Should().Be(500);

        // The generators whose lookups name their version declare it; resume frames (found by profile, title and position) do not.
        typeof(TrickplayGenerator).Should().Implement<IMediaJobVersioned>();
        typeof(PreviewGenerator).Should().Implement<IMediaJobVersioned>();
        typeof(ResumeFrameGenerator).Should().NotImplement<IMediaJobVersioned>();
        var metadata = Path.Combine(rig.Context.WorkDir, "meta");
        var keyframes = new Snacks.MediaServer.Playback.Keyframes.KeyframeIndexService(new Snacks.MediaServer.Playback.Keyframes.KeyframeIndexOptions { MetadataPathOverride = metadata },
                                                                                       () => metadata);
        new TrickplayGenerator(keyframes, new TrickplayOptions { MetadataPathOverride = metadata }).GeneratorVersion.Should().Be(TrickplayLayout.GeneratorVersion);
        new PreviewGenerator(keyframes, new PreviewOptions { MetadataPathOverride = metadata }).GeneratorVersion.Should().Be(PreviewPlan.GeneratorVersion);
    }

    [Fact]
    public async Task With_two_workers_a_playing_request_stops_the_worst_running_job_and_spares_the_better_one()
    {
        // The preemption victim order needs two workers: with one worker any victim is the only job.
        await using var rig = NewRig();
        var settings = rig.Context.Settings.Current.Clone();
        settings.MediaJobConcurrency = 2;
        rig.Context.Settings.Save(settings);
        await rig.StartAsync();
        var file = await rig.FileAsync("two-workers.mkv");
        rig.Handler.UnitDelay = TimeSpan.FromSeconds(30);
        // The worse job starts first (so the older job is not the victim by age).
        await rig.Service.RequestAsync(Rig.Request(file, Key(1), MediaJobPriority.Backfill, units: 2), default);
        await EngineTestSupport.WaitUntilAsync(() => rig.Service.SnapshotAsync(default).GetAwaiter().GetResult().Active.Count == 1, "the backfill job runs");
        await Task.Delay(50);
        await rig.Service.RequestAsync(Rig.Request(file, Key(2), MediaJobPriority.HomeCandidate, units: 2), default);
        await EngineTestSupport.WaitUntilAsync(() => rig.Service.SnapshotAsync(default).GetAwaiter().GetResult().Active.Count == 2, "both run");
        var backfill = (await rig.RowAsync(Key(1)))!.Id;
        var home = (await rig.RowAsync(Key(2)))!.Id;

        rig.Pinned.Add(file.Id);
        rig.Handler.UnitDelay = TimeSpan.FromMilliseconds(20);
        await rig.Service.RequestAsync(Rig.Request(file, Key(3), MediaJobPriority.Playing, units: 1), default);
        await rig.WaitStateAsync(Key(3), MediaAssetState.Ready, 10);
        (await rig.Service.SnapshotAsync(default)).Preempted.Should().Be(1);
        rig.Handler.Runs.Where(r => r.AssetId == home).Should().ContainSingle("the home candidate was spared");
        (await rig.Service.SnapshotAsync(default)).Active.Should().Contain(a => a.AssetId == home, "it is still in its unit");
        await EngineTestSupport.WaitUntilAsync(() => rig.Handler.Runs.Count(r => r.AssetId == backfill) == 2, "the backfill job was stopped and queued again");
    }

    /******************************************************************
     *  Off and node role
     ******************************************************************/

    [Fact]
    public async Task With_the_media_server_off_the_service_does_nothing_and_touches_no_file()
    {
        await using var rig = NewRig();
        await rig.StartAsync(enable: false);
        await Task.Delay(300);
        rig.Service.IsRunning.Should().BeFalse();
        var request = new MediaJobRequest
        {
            Kind = MediaAssetKind.Trickplay, ContentKey = Key(1), LibraryFileId = 1, FileSize = 1, FileMtime = 1, GeneratorVersion = 1, ParamsJson = "{}",
            Priority = MediaJobPriority.Playing,
        };
        (await rig.Service.RequestAsync(request, default)).Should().Be(MediaJobRequestOutcome.Dropped);
        (await rig.Service.SnapshotAsync(default)).Running.Should().BeFalse();
        rig.Context.AnyDatabaseFileExists().Should().BeFalse("no mediaserver.db");
        Directory.Exists(rig.Context.DefaultMetadataPath).Should().BeFalse("no metadata folder, no scratch, no sheets");
        rig.Handler.Runs.Should().BeEmpty();
    }

    [Fact]
    public async Task On_a_cluster_node_the_service_never_runs_even_with_the_setting_on()
    {
        await using var rig = NewRig(role: context => context.Role.SetNodeMode(true));
        await rig.Context.SetEnabledAsync(true);
        rig.Context.Feature.IsEnabled.Should().BeFalse("a node never runs the media server");
        await rig.StartAsync(enable: false);
        await Task.Delay(300);
        rig.Service.IsRunning.Should().BeFalse();
        rig.Context.AnyDatabaseFileExists().Should().BeFalse();
        rig.Handler.Runs.Should().BeEmpty();
    }

    /******************************************************************
     *  The job context counts the looks that found its file out of reach
     ******************************************************************/

    [Fact]
    public async Task The_job_context_counts_the_looks_that_found_its_file_out_of_reach_and_a_look_now_makes_one()
    {
        // A keyframe decode compares this count before and after its ffmpeg (KeyframeDecoder): an outage the service's file watch or
        // a step boundary saw — or the look the decoder asks for when it ends — marks a decode with entries left over as cut short.
        // The file watch is slowed to an hour here, so every look counted is one this test asked for.
        long? reachable = null, gone = null, without = null, back = null;
        var steps = new PlannedHandler(async (_, context, token) =>
        {
            reachable = context.FileUnreachableSightings(lookNow: true);
            var away = context.File.Path + ".away";
            File.Move(context.File.Path, away);                                // same size and mtime: a share reconnecting
            gone = context.FileUnreachableSightings(lookNow: true);
            without = context.FileUnreachableSightings();
            File.Move(away, context.File.Path);
            back = context.FileUnreachableSightings(lookNow: true);
            await context.StepAsync(context.Asset.Units, 0, token);
            return MediaJobResult.Done(10);
        });
        await using var rig = NewRig(o => o.FileWatchInterval = TimeSpan.FromHours(1), extra: steps);
        await rig.StartAsync();
        var file = await rig.FileAsync("looked-at.mkv");
        await rig.Service.RequestAsync(Rig.Request(file, Key(1), MediaJobPriority.Interactive, units: 1) with { Kind = MediaAssetKind.Preview }, default);
        await rig.WaitStateAsync(Key(1), MediaAssetState.Ready);
        reachable.Should().Be(0, "a reachable file is no sighting");
        gone.Should().Be(1, "the look made now found it gone");
        without.Should().Be(1, "only a look counts");
        back.Should().Be(1, "a reachable file adds nothing");
        (await rig.RowAsync(Key(1)))!.Attempts.Should().Be(0);
    }

    /// <summary> A handler whose sweep of unnamed files fails (a file it cannot delete, a folder gone under it). </summary>
    private sealed class SweepFails(MediaAssetKind kind) : IMediaJobHandler
    {
        private int _sweeps;

        public int Sweeps => Volatile.Read(ref _sweeps);

        public MediaAssetKind Kind => kind;

        public Task<MediaJobResult> RunAsync(IMediaJobContext context, CancellationToken cancellationToken) => Task.FromResult(MediaJobResult.Done(10));

        public long Delete(MediaAsset asset) => 0;

        public int Sweep(IReadOnlyCollection<MediaAsset> assets)
        {
            Interlocked.Increment(ref _sweeps);
            throw new IOException("the folder went away under the sweep");
        }
    }

    [Fact]
    public async Task A_sweep_that_fails_at_the_start_does_not_fail_the_period_the_service_runs_at_once_and_jobs_complete()
    {
        // The start's sweep of files no asset names is best effort: its failure must not fail the whole period (the service would
        // stay down for its restart delay, every period).
        var sweeper = new SweepFails(MediaAssetKind.ResumeFrame);
        await using var rig = NewRig(extra: sweeper);
        await rig.StartAsync();                                       // waits until the service runs
        sweeper.Sweeps.Should().BeGreaterThanOrEqualTo(1, "the start swept (and failed)");
        rig.Service.FailedRuns.Should().Be(0, "the failed sweep did not fail the start");
        rig.Service.LastFailure.Should().BeNull();
        var file = await rig.FileAsync("after-a-failed-sweep.mkv");
        await rig.Service.RequestAsync(Rig.Request(file, Key(1), MediaJobPriority.Interactive), default);
        await rig.WaitStateAsync(Key(1), MediaAssetState.Ready);
        rig.Service.IsRunning.Should().BeTrue();
    }
}
