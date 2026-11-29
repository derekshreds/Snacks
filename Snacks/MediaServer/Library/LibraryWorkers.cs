using System.Collections.Concurrent;
using System.Threading.Channels;
using Microsoft.EntityFrameworkCore;
using Snacks.MediaServer.Data;
using Snacks.MediaServer.Library.Cataloging;
using Snacks.MediaServer.Library.FileEvents;
using Snacks.MediaServer.Library.Scanning;

namespace Snacks.MediaServer.Library;

/******************************************************************
 *  Scan requests (scan triggers for the admin API and the scheduler)
 ******************************************************************/

/// <summary>
///     Front door for scan work. Requests are queued and run one at a time by <see cref="LibraryScanWorker"/>
///     (coalesced per library/folder; a full-scan request absorbs pending folder rescans of that library);
///     <see cref="ScanNowAsync"/> runs a scan on the caller's task. Probe work is signalled to
///     <see cref="LibraryProbeWorker"/>. Nothing here touches the database while the media server is off
///     (workers only run while enabled; queued requests survive a toggle in memory only).
/// </summary>
public sealed class LibraryScanService
{
    private readonly LibraryScanner _scanner;
    private readonly LibraryProbeService _probes;
    private readonly IDbContextFactory<MediaServerDbContext> _contextFactory;
    private readonly LibraryMutationGate _gate;
    private readonly LibraryScanTuning _tuning;
    private readonly TimeProvider _time;
    private readonly ConcurrentDictionary<(int LibraryId, string? Folder), ScanRequest> _queue = new();
    private readonly Channel<bool> _scanSignal  = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });
    private readonly Channel<bool> _probeSignal = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });

    /// <summary> Creates the service. </summary>
    public LibraryScanService(LibraryScanner scanner, LibraryProbeService probes, IDbContextFactory<MediaServerDbContext> contextFactory,
                              LibraryMutationGate gate, LibraryScanTuning tuning, TimeProvider time)
    {
        _scanner        = scanner;
        _probes         = probes;
        _contextFactory = contextFactory;
        _gate           = gate;
        _tuning         = tuning;
        _time           = time;
    }

    /// <summary> A queued scan. </summary>
    /// <param name="LibraryId"> Library. </param>
    /// <param name="Folder"> Folder for a targeted rescan, else <see langword="null"/>. </param>
    /// <param name="DueAt"> UTC time it may start. </param>
    /// <param name="IgnoreMissingGuard"> Admin override of the missing-file guard. </param>
    public sealed record ScanRequest(int LibraryId, string? Folder, DateTime DueAt, bool IgnoreMissingGuard);

    /// <summary> Queues a full scan of a library (manual, scheduled, after folder edits). </summary>
    /// <param name="libraryId"> The library. </param>
    /// <param name="ignoreMissingGuard"> Apply even if the missing-file guard would refuse (admin "scan anyway"). </param>
    public void RequestScan(int libraryId, bool ignoreMissingGuard = false)
    {
        foreach (var key in _queue.Keys.Where(k => k.LibraryId == libraryId && k.Folder != null).ToList())
            _queue.TryRemove(key, out _);
        var request = new ScanRequest(libraryId, null, Now(), ignoreMissingGuard);
        _queue.AddOrUpdate((libraryId, null), request,
            (_, existing) => existing with { DueAt = Min(existing.DueAt, request.DueAt), IgnoreMissingGuard = existing.IgnoreMissingGuard || ignoreMissingGuard });
        _scanSignal.Writer.TryWrite(true);
    }

    /// <summary> Queues a targeted rescan of one folder after <paramref name="delay"/> (stability, events, admin "rescan folder"). </summary>
    /// <param name="libraryId"> The library. </param>
    /// <param name="folder"> A folder inside one of the library's folders. </param>
    /// <param name="delay"> How long to wait before it may start. </param>
    /// <param name="ignoreMissingGuard"> Apply even if the missing-file guard would refuse (admin "scan anyway"). </param>
    public void RequestFolderRescan(int libraryId, string folder, TimeSpan delay, bool ignoreMissingGuard = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(folder);
        if (_queue.ContainsKey((libraryId, null))) return;   // a full scan is pending anyway
        var request = new ScanRequest(libraryId, folder, Now() + delay, ignoreMissingGuard);
        _queue.AddOrUpdate((libraryId, folder), request,
            (_, existing) => existing with { DueAt = Min(existing.DueAt, request.DueAt), IgnoreMissingGuard = existing.IgnoreMissingGuard || ignoreMissingGuard });
        _scanSignal.Writer.TryWrite(true);
    }

    /// <summary> Pending requests (admin display). </summary>
    public IReadOnlyList<ScanRequest> Pending => _queue.Values.OrderBy(r => r.DueAt).ToList();

    /// <summary> Runs a scan now on the caller's task (tests, "scan and wait"). Follows up deferred folders and probes. </summary>
    public async Task<LibraryScanResult> ScanNowAsync(int libraryId, LibraryScanOptions? options = null, CancellationToken cancellationToken = default)
    {
        var result = await _scanner.ScanAsync(libraryId, options, cancellationToken);
        AfterScan(result);
        return result;
    }

    /// <summary>
    ///     Re-probes one file (admin "re-probe"): marks it due now and wakes the probe worker. Returns
    ///     <see langword="false"/> when no file has that id.
    /// </summary>
    public async Task<bool> RequestReprobeAsync(int fileId, CancellationToken cancellationToken = default)
    {
        using (await _gate.EnterAsync(cancellationToken))
        {
            await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken);
            var updated = await db.LibraryFiles.Where(f => f.Id == fileId).ExecuteUpdateAsync(u => u
                .SetProperty(f => f.NextProbeAt, Now())
                .SetProperty(f => f.ProbeAttempts, 0)
                .SetProperty(f => f.ProbeError, (string?)null), cancellationToken);
            if (updated == 0) return false;
        }
        SignalProbe();
        return true;
    }

    /// <summary>
    ///     Retries every present file of a library whose last probe failed (admin "retry failed probes"): marks
    ///     them due now with a fresh attempt count and wakes the probe worker. A file that fails again goes back
    ///     to the normal backoff.
    /// </summary>
    /// <returns> Number of files queued. </returns>
    public async Task<int> RetryFailedProbesAsync(int libraryId, CancellationToken cancellationToken = default)
    {
        int updated;
        using (await _gate.EnterAsync(cancellationToken))
        {
            await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken);
            var now = Now();
            updated = await db.LibraryFiles
                .Where(f => f.ProbeError != null && f.MissingSince == null
                            && db.LibraryFileMembers.Any(m => m.LibraryFileId == f.Id && m.LibraryId == libraryId))
                .ExecuteUpdateAsync(u => u
                    .SetProperty(f => f.NextProbeAt, now)
                    .SetProperty(f => f.ProbeAttempts, 0)
                    .SetProperty(f => f.ProbeError, (string?)null), cancellationToken);
        }
        if (updated > 0) SignalProbe();
        return updated;
    }

    /// <summary> Whether a full scan of the library is queued (not yet running). </summary>
    public bool IsFullScanQueued(int libraryId) => _queue.ContainsKey((libraryId, null));

    /// <summary> <see cref="LibraryScanTuning.GuardRetryDelay"/>: when a scan the missing-file guard refused is retried. </summary>
    public TimeSpan GuardRetryDelay => _tuning.GuardRetryDelay;

    /// <summary> <see cref="RequestReprobeAsync(int, CancellationToken)"/> by path. </summary>
    public async Task<bool> RequestReprobeAsync(string path, CancellationToken cancellationToken = default)
    {
        int? id;
        await using (var db = await _contextFactory.CreateDbContextAsync(cancellationToken))
        {
            var key = Classification.PathKeys.Create(path);
            id = await db.LibraryFiles.AsNoTracking().Where(f => f.PathKey == key).Select(f => (int?)f.Id).FirstOrDefaultAsync(cancellationToken);
        }
        return id != null && await RequestReprobeAsync(id.Value, cancellationToken);
    }

    /// <summary> Wakes the probe worker. </summary>
    public void SignalProbe() => _probeSignal.Writer.TryWrite(true);

    /******************************************************************
     *  Worker plumbing
     ******************************************************************/

    internal ChannelReader<bool> ScanSignal => _scanSignal.Reader;

    internal ChannelReader<bool> ProbeSignal => _probeSignal.Reader;

    internal ScanRequest? TakeDue(out DateTime? nextDue)
    {
        var now = Now();
        nextDue = null;
        foreach (var request in _queue.Values.OrderBy(r => r.Folder != null).ThenBy(r => r.DueAt))
        {
            if (request.DueAt <= now)
            {
                if (_queue.TryRemove((request.LibraryId, request.Folder), out var taken)) return taken;
                continue;
            }
            nextDue = nextDue == null || request.DueAt < nextDue ? request.DueAt : nextDue;
        }
        return null;
    }

    /// <summary>
    ///     Runs a dequeued request. A scan that throws instead of reporting a result (e.g. its library row
    ///     could not be read) is queued again after <see cref="LibraryScanTuning.ScanRetryDelay"/> — with its
    ///     "scan anyway" override — rather than lost; the worker keeps running.
    /// </summary>
    internal async Task RunAsync(ScanRequest request, CancellationToken cancellationToken)
    {
        var options = new LibraryScanOptions { Folder = request.Folder, IgnoreMissingGuard = request.IgnoreMissingGuard };
        LibraryScanResult result;
        try
        {
            result = await _scanner.ScanAsync(request.LibraryId, options, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Media server: scan of library {LibraryId} could not run; retrying in {Delay}", request.LibraryId, _tuning.ScanRetryDelay);
            Requeue(request with { DueAt = Now() + _tuning.ScanRetryDelay });
            return;
        }
        AfterScan(result);
    }

    /// <summary> Puts a request back in the queue (earliest due time and either guard override win on a merge). </summary>
    private void Requeue(ScanRequest request)
    {
        if (request.Folder != null && _queue.ContainsKey((request.LibraryId, null))) return;   // a full scan is pending anyway
        _queue.AddOrUpdate((request.LibraryId, request.Folder), request,
            (_, existing) => existing with { DueAt = Min(existing.DueAt, request.DueAt), IgnoreMissingGuard = existing.IgnoreMissingGuard || request.IgnoreMissingGuard });
        _scanSignal.Writer.TryWrite(true);
    }

    internal LibraryProbeService Probes => _probes;

    private void AfterScan(LibraryScanResult result)
    {
        foreach (var folder in result.DeferredFolders)
            RequestFolderRescan(result.LibraryId, folder, _tuning.UnstableRescanDelay);
        if (result.ProbesPending) SignalProbe();
    }

    private DateTime Now() => _time.GetUtcNow().UtcDateTime;

    private static DateTime Min(DateTime a, DateTime b) => a <= b ? a : b;
}

/******************************************************************
 *  Hosted workers (run only while the media server is enabled)
 ******************************************************************/

/// <summary> Runs queued scans one at a time. </summary>
public sealed class LibraryScanWorker : MediaServerBackgroundService
{
    private readonly LibraryScanService _scans;

    /// <summary> Creates the worker. </summary>
    public LibraryScanWorker(MediaServerFeature feature, LibraryScanService scans) : base(feature) => _scans = scans;

    /// <inheritdoc/>
    protected override async Task RunWhileEnabledAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            var request = _scans.TakeDue(out var nextDue);
            if (request != null)
            {
                await _scans.RunAsync(request, cancellationToken);
                continue;
            }
            var wait = nextDue == null ? TimeSpan.FromMinutes(5) : nextDue.Value - DateTime.UtcNow;
            if (wait < TimeSpan.FromMilliseconds(50)) wait = TimeSpan.FromMilliseconds(50);
            if (wait > TimeSpan.FromMinutes(5)) wait = TimeSpan.FromMinutes(5);
            await WaitForSignalAsync(_scans.ScanSignal, wait, cancellationToken);
        }
    }

    internal static async Task WaitForSignalAsync(ChannelReader<bool> signal, TimeSpan wait, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(wait);
        try { await signal.ReadAsync(timeout.Token); }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { }
    }
}

/// <summary> Phase-2 worker: probes due files whenever signalled or a retry falls due. </summary>
public sealed class LibraryProbeWorker : MediaServerBackgroundService
{
    private readonly LibraryScanService _scans;

    /// <summary> Creates the worker. </summary>
    public LibraryProbeWorker(MediaServerFeature feature, LibraryScanService scans) : base(feature) => _scans = scans;

    /// <inheritdoc/>
    protected override async Task RunWhileEnabledAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            await _scans.Probes.ProbeDueAsync(null, cancellationToken);
            var next = await _scans.Probes.NextDueAtAsync(cancellationToken);
            var wait = next == null ? TimeSpan.FromMinutes(5) : next.Value - DateTime.UtcNow;
            if (wait < TimeSpan.FromSeconds(1)) wait = TimeSpan.FromSeconds(1);
            if (wait > TimeSpan.FromMinutes(5)) wait = TimeSpan.FromMinutes(5);
            await LibraryScanWorker.WaitForSignalAsync(_scans.ProbeSignal, wait, cancellationToken);
        }
    }
}

/// <summary> Applies queued transcoder file events (<see cref="MediaFileEventSink"/>) one at a time. </summary>
public sealed class MediaFileEventProcessor : MediaServerBackgroundService
{
    private readonly MediaFileEventSink _sink;
    private readonly LibraryFileEventHandler _handler;
    private readonly LibraryScanService _scans;

    /// <summary> Creates the processor. </summary>
    public MediaFileEventProcessor(MediaServerFeature feature, MediaFileEventSink sink, LibraryFileEventHandler handler, LibraryScanService scans)
        : base(feature)
    {
        _sink    = sink;
        _handler = handler;
        _scans   = scans;
    }

    /// <inheritdoc/>
    protected override async Task RunWhileEnabledAsync(CancellationToken cancellationToken)
    {
        await foreach (var fileEvent in _sink.Reader.ReadAllAsync(cancellationToken))
        {
            try
            {
                foreach (var rescan in await _handler.HandleAsync(fileEvent, cancellationToken))
                    _scans.RequestFolderRescan(rescan.LibraryId, rescan.Folder, TimeSpan.FromSeconds(5));
                _scans.SignalProbe();
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Media server: could not apply {Kind} event for {Path}; the next scan will reconcile it",
                            fileEvent.Kind, fileEvent.Path);
            }
        }
    }
}
