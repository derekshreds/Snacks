using Microsoft.EntityFrameworkCore;
using Snacks.MediaServer.Data;
using Snacks.MediaServer.Library.Scanning;

namespace Snacks.MediaServer.Library;

/// <summary>
///     Scheduled scans. While the media server is enabled it wakes every
///     <see cref="LibraryScanTuning.SchedulerTick"/> (after <see cref="LibraryScanTuning.SchedulerInitialDelay"/>)
///     and queues a full scan of a library whose <c>ScanIntervalMinutes</c> (0 = manual only) has elapsed since
///     its last full scan (<c>LastScanCompletedAt</c>; a library never scanned is due at once). A full scan the
///     missing-file guard refused records its start but no completion; such a library is due again
///     <see cref="LibraryScanTuning.GuardRetryDelay"/> after that start (or its interval, if shorter) — soon enough
///     to pick up a share that was briefly unmounted, without a scan every tick while it stays away.
///     <list type="bullet">
///         <item><b>Staggered:</b> at most one library is queued per tick — the most overdue one — so a restart
///         after a long downtime, or several libraries sharing an interval, never queue every scan at once.
///         The scan worker runs them one at a time anyway.</item>
///         <item><b>Skips</b> a library that is scanning right now or already has a full scan queued (manual,
///         folder edit, previous tick).</item>
///         <item>Targeted rescans (stability deferrals, transcoder events, admin "rescan folder") are queued
///         with their own due time by <see cref="LibraryScanService"/> and run by <see cref="LibraryScanWorker"/>;
///         they never move a library's full-scan clock.</item>
///     </list>
///     Creates a database context only while the feature is enabled (the base class runs it only then) and
///     stops on disable or shutdown.
/// </summary>
public sealed class LibraryScanScheduler : MediaServerBackgroundService
{
    private readonly IDbContextFactory<MediaServerDbContext> _contextFactory;
    private readonly LibraryScanService _scans;
    private readonly LibraryStatusService _status;
    private readonly LibraryScanTuning _tuning;
    private readonly TimeProvider _time;

    /// <summary> Creates the scheduler. </summary>
    public LibraryScanScheduler(MediaServerFeature feature, IDbContextFactory<MediaServerDbContext> contextFactory, LibraryScanService scans,
                                LibraryStatusService status, LibraryScanTuning tuning, TimeProvider time)
        : base(feature)
    {
        _contextFactory = contextFactory;
        _scans          = scans;
        _status         = status;
        _tuning         = tuning;
        _time           = time;
    }

    /// <inheritdoc/>
    protected override async Task RunWhileEnabledAsync(CancellationToken cancellationToken)
    {
        await Task.Delay(_tuning.SchedulerInitialDelay, _time, cancellationToken);
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await TickAsync(cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Log.Warning(ex, "Media server: the scan scheduler could not check the libraries; retrying next tick");
            }
            await Task.Delay(_tuning.SchedulerTick, _time, cancellationToken);
        }
    }

    /// <summary>
    ///     One scheduler pass: queues a full scan of the most overdue eligible library.
    /// </summary>
    /// <param name="cancellationToken"> Cancels the pass. </param>
    /// <returns> The library whose scan was queued, or <see langword="null"/> when none was due. </returns>
    internal async Task<int?> TickAsync(CancellationToken cancellationToken)
    {
        List<ScheduledLibrary> libraries;
        await using (var db = await _contextFactory.CreateDbContextAsync(cancellationToken))
        {
            libraries = await db.Libraries.AsNoTracking()
                .Where(l => l.ScanIntervalMinutes > 0)
                .Select(l => new ScheduledLibrary(l.Id, l.ScanIntervalMinutes, l.LastScanCompletedAt, l.LastScanStartedAt))
                .ToListAsync(cancellationToken);
        }

        var now    = _time.GetUtcNow().UtcDateTime;
        var queued = _scans.Pending.Where(r => r.Folder == null).Select(r => r.LibraryId).ToHashSet();
        var next   = libraries
            .Where(l => !queued.Contains(l.Id) && _status.Get(l.Id).State != LibraryActivity.Scanning)
            .Select(l => (Library: l, DueAt: DueAt(l)))
            .Where(l => l.DueAt <= now)
            .OrderBy(l => l.DueAt)
            .ThenBy(l => l.Library.Id)
            .Select(l => (int?)l.Library.Id)
            .FirstOrDefault();

        if (next is { } id)
        {
            Log.Information("Media server: scheduled scan of library {LibraryId}", id);
            _scans.RequestScan(id);
        }
        return next;
    }

    /// <summary> When a library's next scheduled scan is due (UTC); <see cref="DateTime.MinValue"/> when it was never scanned. </summary>
    /// <param name="intervalMinutes"> The library's interval (> 0). </param>
    /// <param name="lastScanCompletedAt"> End of its last full scan. </param>
    public static DateTime NextScanAt(int intervalMinutes, DateTime? lastScanCompletedAt)
        => lastScanCompletedAt is { } last ? last.AddMinutes(intervalMinutes) : DateTime.MinValue;

    /// <summary>
    ///     <see cref="NextScanAt(int, DateTime?)"/>, except after a full scan the missing-file guard refused (its
    ///     <c>LastScanStartedAt</c> is later than <c>LastScanCompletedAt</c>, which only a refused scan leaves
    ///     behind): then it is due <paramref name="guardRetryDelay"/> (or the interval, if shorter) after that start.
    /// </summary>
    /// <param name="intervalMinutes"> The library's interval (> 0). </param>
    /// <param name="lastScanCompletedAt"> End of its last applied full scan. </param>
    /// <param name="lastScanStartedAt"> Start of its last full scan, applied or refused. </param>
    /// <param name="guardRetryDelay"> <see cref="LibraryScanTuning.GuardRetryDelay"/>. </param>
    public static DateTime NextScanAt(int intervalMinutes, DateTime? lastScanCompletedAt, DateTime? lastScanStartedAt, TimeSpan guardRetryDelay)
    {
        if (lastScanStartedAt is { } started && (lastScanCompletedAt == null || started > lastScanCompletedAt))
        {
            var interval = TimeSpan.FromMinutes(intervalMinutes);
            return started + (guardRetryDelay < interval ? guardRetryDelay : interval);
        }
        return NextScanAt(intervalMinutes, lastScanCompletedAt);
    }

    private DateTime DueAt(ScheduledLibrary library)
        => NextScanAt(library.IntervalMinutes, library.LastScanCompletedAt, library.LastScanStartedAt, _tuning.GuardRetryDelay);

    private sealed record ScheduledLibrary(int Id, int IntervalMinutes, DateTime? LastScanCompletedAt, DateTime? LastScanStartedAt);
}
