using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Snacks.MediaServer.Data;
using Snacks.MediaServer.Library;
using Snacks.MediaServer.Library.Probing;
using Snacks.MediaServer.Library.Scanning;
using Xunit;
using LibraryEntity = Snacks.MediaServer.Data.Library;

namespace Snacks.Tests.MediaServer.MediaLibrary;

/// <summary>
///     Scheduled scans: interval per library (0 = manual), one library per tick (most overdue first), skipping
///     libraries that are scanning or already queued; no database while the media server is off; the worker
///     stops on disable. Also: targeted rescans never move a library's full-scan clock.
/// </summary>
[Collection("EnvConfigOverrides")]
public sealed class LibraryScanSchedulerTests : IDisposable
{
    private readonly LibraryScanTuning _tuning = new() { SchedulerInitialDelay = TimeSpan.FromMilliseconds(20), SchedulerTick = TimeSpan.FromMilliseconds(40) };
    private readonly MediaServerTestContext _ctx;

    public LibraryScanSchedulerTests()
    {
        _ctx = new MediaServerTestContext(services =>
        {
            services.AddSingleton(_tuning);
            services.AddSingleton<IMediaProbe>(new FakeMediaProbe());
        });
    }

    public void Dispose() => _ctx.Dispose();

    private LibraryScanService Scans => _ctx.Services.GetRequiredService<LibraryScanService>();

    private LibraryStatusService Status => _ctx.Services.GetRequiredService<LibraryStatusService>();

    private LibraryScanScheduler? _scheduler;

    // Built directly: resolving every IHostedService would also build the SignalR broadcasters.
    private LibraryScanScheduler Scheduler => _scheduler ??= ActivatorUtilities.CreateInstance<LibraryScanScheduler>(_ctx.Services);

    [Fact]
    public async Task While_off_the_scheduler_does_nothing_and_creates_no_database()
    {
        await _ctx.Feature.InitializeAsync();
        var scheduler = Scheduler;
        await scheduler.StartAsync(CancellationToken.None);

        await Task.Delay(300);
        await scheduler.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));

        _ctx.AnyDatabaseFileExists().Should().BeFalse();
        Scans.Pending.Should().BeEmpty();
    }

    [Fact]
    public async Task One_overdue_library_per_tick_most_overdue_first_skipping_manual_busy_and_queued_libraries()
    {
        await _ctx.SetEnabledAsync(true);
        var now = DateTime.UtcNow;
        var overdue1h = await AddLibraryAsync("Overdue 1 h", 60, now.AddHours(-2));
        var overdue2h = await AddLibraryAsync("Overdue 2 h", 60, now.AddHours(-3));
        var manual    = await AddLibraryAsync("Manual", 0, null);
        var notDue    = await AddLibraryAsync("Not due", 360, now.AddHours(-1));
        var never     = await AddLibraryAsync("Never scanned", 30, null);
        var busy      = await AddLibraryAsync("Busy", 60, now.AddHours(-5));
        Status.ScanStarted(busy, now);

        (await Scheduler.TickAsync(CancellationToken.None)).Should().Be(never, "a library never scanned is the most overdue");
        (await Scheduler.TickAsync(CancellationToken.None)).Should().Be(overdue2h, "one library per tick, the queued one is skipped");
        (await Scheduler.TickAsync(CancellationToken.None)).Should().Be(overdue1h);
        (await Scheduler.TickAsync(CancellationToken.None)).Should().BeNull("manual, not-yet-due and scanning libraries are skipped");

        Scans.Pending.Where(r => r.Folder == null).Select(r => r.LibraryId).Should().BeEquivalentTo([never, overdue2h, overdue1h]);
        Scans.Pending.Should().NotContain(r => r.LibraryId == manual || r.LibraryId == notDue || r.LibraryId == busy);

        Status.ScanFinished(busy, now, new LibraryScanCounts(), [], null);
        (await Scheduler.TickAsync(CancellationToken.None)).Should().Be(busy, "once its scan ends it is eligible again");
    }

    [Fact]
    public async Task A_queued_folder_rescan_does_not_hide_a_due_full_scan()
    {
        await _ctx.SetEnabledAsync(true);
        var library = await AddLibraryAsync("Movies", 60, DateTime.UtcNow.AddHours(-2));
        Scans.RequestFolderRescan(library, Path.Combine(_ctx.WorkDir, "uploads", "movies", "A"), TimeSpan.FromMinutes(2));

        (await Scheduler.TickAsync(CancellationToken.None)).Should().Be(library);
        Scans.Pending.Should().ContainSingle(r => r.LibraryId == library && r.Folder == null, "the full scan absorbs the folder rescan");
    }

    [Fact]
    public async Task The_running_scheduler_queues_a_due_library_after_enable_and_stops_on_disable()
    {
        await _ctx.Feature.InitializeAsync();
        var scheduler = Scheduler;
        await scheduler.StartAsync(CancellationToken.None);
        try
        {
            await _ctx.SetEnabledAsync(true);
            var library = await AddLibraryAsync("Shows", 30, DateTime.UtcNow.AddDays(-1));

            await Eventually(() => Scans.Pending.Any(r => r.LibraryId == library && r.Folder == null));

            await _ctx.SetEnabledAsync(false);
            foreach (var request in Scans.Pending.ToList())
                Scans.TakeDue(out _);   // drain
            await Task.Delay(300);
            Scans.Pending.Should().BeEmpty("a disabled scheduler queues nothing");
        }
        finally
        {
            await scheduler.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public void The_scheduler_is_registered_as_a_hosted_service()
    {
        new ServiceCollection().AddMediaLibrary()
            .Should().Contain(d => d.ServiceType == typeof(Microsoft.Extensions.Hosting.IHostedService)
                                   && d.ImplementationType == typeof(LibraryScanScheduler));
    }

    [Fact]
    public void Next_scan_time_is_the_last_full_scan_plus_the_interval()
    {
        var last = new DateTime(2026, 10, 1, 12, 0, 0, DateTimeKind.Utc);
        LibraryScanScheduler.NextScanAt(360, last).Should().Be(last.AddHours(6));
        LibraryScanScheduler.NextScanAt(360, null).Should().Be(DateTime.MinValue);
    }

    [Fact]
    public async Task A_scan_the_guard_refused_is_retried_after_the_retry_delay_not_a_whole_interval_later()
    {
        // A refused scan records its start but not a completion.
        await _ctx.SetEnabledAsync(true);
        var now = DateTime.UtcNow;
        var justRefused = await AddLibraryAsync("Just refused", 360, now.AddHours(-7), lastStarted: now.AddMinutes(-2));
        var refusedEarlier = await AddLibraryAsync("Refused earlier", 360, now.AddHours(-7), lastStarted: now.AddMinutes(-20));
        var refusedRecentlyApplied = await AddLibraryAsync("Applied an hour ago, refused now", 360, now.AddHours(-1), lastStarted: now.AddMinutes(-1));

        (await Scheduler.TickAsync(CancellationToken.None)).Should().Be(refusedEarlier, "its retry delay (15 min) has passed");
        (await Scheduler.TickAsync(CancellationToken.None)).Should().BeNull("a just-refused library waits for the retry delay, not every tick");
        Scans.Pending.Should().NotContain(r => r.LibraryId == justRefused || r.LibraryId == refusedRecentlyApplied);

        var completed = now.AddHours(-1);
        var started = now.AddMinutes(-1);
        LibraryScanScheduler.NextScanAt(360, completed, started, TimeSpan.FromMinutes(15)).Should().Be(started.AddMinutes(15),
            "sooner than the interval after the last applied scan");
        LibraryScanScheduler.NextScanAt(10, completed, started, TimeSpan.FromMinutes(15)).Should().Be(started.AddMinutes(10),
            "never later than the interval itself");
        LibraryScanScheduler.NextScanAt(360, completed, completed.AddMinutes(-5), TimeSpan.FromMinutes(15)).Should().Be(completed.AddHours(6),
            "an applied scan (started before it completed) keeps the interval");
    }

    private async Task<int> AddLibraryAsync(string name, int interval, DateTime? lastCompleted, DateTime? lastStarted = null)
    {
        var factory = _ctx.Services.GetRequiredService<IDbContextFactory<MediaServerDbContext>>();
        await using var db = await factory.CreateDbContextAsync();
        var folder = Path.Combine(_ctx.WorkDir, "uploads", name);
        Directory.CreateDirectory(folder);
        var row = new LibraryEntity
        {
            Name = name, Kind = LibraryKind.Video, FoldersJson = LibraryFolders.Serialize([folder]), ScanIntervalMinutes = interval,
            CreatedAt = DateTime.UtcNow.AddDays(-30), LastScanCompletedAt = lastCompleted, LastScanStartedAt = lastStarted ?? lastCompleted,
        };
        db.Libraries.Add(row);
        await db.SaveChangesAsync();
        return row.Id;
    }

    private static async Task Eventually(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition() && DateTime.UtcNow < deadline)
            await Task.Delay(10);
        condition().Should().BeTrue();
    }
}

/// <summary> Targeted rescans report through the in-memory status and never move the full-scan clock. </summary>
[Collection("EnvConfigOverrides")]
public sealed class TargetedRescanBookkeepingTests : IDisposable
{
    private readonly LibraryHarness _h = new();

    public void Dispose() => _h.Dispose();

    [Fact]
    public async Task A_targeted_rescan_keeps_the_full_scan_times_and_a_no_change_one_writes_nothing()
    {
        var library = await _h.CreateLibraryAsync(LibraryKind.Video);
        _h.Write("Alpha (2001)/Alpha (2001).mkv");
        await _h.ScanAndProbeAsync(library);

        LibraryEntity full;
        await using (var db = _h.Db()) full = await db.Libraries.AsNoTracking().SingleAsync();
        full.LastScanCompletedAt.Should().NotBeNull();

        _h.Writes.Reset();
        _h.Writes.Enabled = true;
        var targeted = await _h.ScanAsync(library, new LibraryScanOptions { Folder = _h.PathOf("Alpha (2001)") });
        _h.Writes.Enabled = false;

        targeted.Completed.Should().BeTrue();
        _h.Writes.Writes.Should().BeEmpty("a no-change targeted rescan writes nothing, not even bookkeeping");
        await using (var db = _h.Db())
        {
            var after = await db.Libraries.AsNoTracking().SingleAsync();
            after.LastScanStartedAt.Should().Be(full.LastScanStartedAt);
            after.LastScanCompletedAt.Should().Be(full.LastScanCompletedAt);
        }
        _h.Services.GetRequiredService<LibraryStatusService>().Get(library).Counts.FilesSeen.Should().Be(1, "the live status reports the targeted rescan");
    }
}
