using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Snacks.MediaServer.Data;
using Snacks.MediaServer.Library.FileEvents;
using Snacks.MediaServer.Playback.Engine;
using Snacks.MediaServer.Playback.Ffmpeg;
using Snacks.MediaServer.Playback.Sessions;

namespace Snacks.MediaServer.Playback.Extras;

// Part of MediaJobService: the worker loop — periods, workers, one job's run and finish, stopping jobs, and the step boundary.
public sealed partial class MediaJobService
{
    /******************************************************************
     *  Run
     ******************************************************************/

    /// <inheritdoc/>
    protected override string WorkerName => "background media jobs";

    /// <inheritdoc/>
    protected override async Task RunWhileEnabledAsync(CancellationToken cancellationToken)
    {
        try
        {
            await BeginPeriodAsync(cancellationToken).ConfigureAwait(false);
            if (_fileEvents != null) _fileEvents.Observed += OnFileEvent;
            if (_sessions != null) _sessions.Finished += OnSessionFinished;
            Interlocked.Increment(ref _period);
            _active = true;
            lock (_gate)
            {
                _backfillQuietUntil.Clear();
                _backfillStartsAt = Now + _options.BackfillInterval;  // idle work starts one interval after the media server
            }
            var workers = Enumerable.Range(0, Concurrency).Select(_ => Task.Run(() => WorkerAsync(cancellationToken), CancellationToken.None)).ToList();
            workers.Add(Task.Run(() => MaintenanceLoopAsync(cancellationToken), CancellationToken.None));
            await Task.WhenAll(workers).ConfigureAwait(false);
        }
        finally
        {
            _active = false;
            if (_fileEvents != null) _fileEvents.Observed -= OnFileEvent;
            if (_sessions != null) _sessions.Finished -= OnSessionFinished;
            lock (_gate)
            {
                _deferrals.Clear();
                _readyBytes.Clear();
                // Memory starts over at the next enabled period (the rows are the record).
                foreach (var waiter in _waiters.Values) waiter.TrySetResult();
                _waiters.Clear();
                _queue.RemoveWhere(_ => true);
                _known.Clear();
                _idleWorkers = 0;
                _claimed.Clear();
                _pausedOverride = null;                              // a runtime pause lasts until the module stops
            }
        }
    }

    /// <summary>
    ///     Start of an enabled period: running rows back to queued, stored <see cref="MediaJobPriority.Playing"/> lowered (no session
    ///     plays anything yet), the ready bytes per kind read, the queue loaded, scratch and orphans swept.
    /// </summary>
    private async Task BeginPeriodAsync(CancellationToken cancellationToken)
    {
        await using var db = await _contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        await db.MediaAssets.Where(a => a.State == MediaAssetState.Running)
                .ExecuteUpdateAsync(set => set.SetProperty(a => a.State, MediaAssetState.Queued), cancellationToken).ConfigureAwait(false);
        await db.MediaAssets.Where(a => a.Priority < (int)MediaJobPriority.Interactive)
                .ExecuteUpdateAsync(set => set.SetProperty(a => a.Priority, (int)MediaJobPriority.Interactive), cancellationToken).ConfigureAwait(false);
        await LoadReadyBytesAsync(db, cancellationToken).ConfigureAwait(false);
        TryDeleteDirectory(ScratchRoot);
        // Before the queue is loaded: work its handler no longer wants never starts (previews an earlier idle path queued for
        // titles no Home list holds). Best effort, as the sweep below: a failure never stops the period from starting.
        try
        {
            var dropped = await DropUnwantedAsync(db, [], rounds: 40, cancellationToken).ConfigureAwait(false);
            if (dropped > 0) _logger?.LogInformation("Media jobs: dropped {Count} queued assets no longer wanted", dropped);
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or IOException or Microsoft.Data.Sqlite.SqliteException or UnauthorizedAccessException)
        {
            _logger?.LogWarning(ex, "Media jobs: dropping unwanted assets at the start failed; maintenance tries again");
        }
        await TopUpAsync(db, cancellationToken).ConfigureAwait(false);
        // The start's sweep of files no asset names is best effort, as the maintenance pass's is (it runs again every SweepInterval) —
        // a file it could not delete or a folder gone under it never fails the start of the whole period (the service would then
        // stay down for its 30 s restart delay).
        try
        {
            await SweepAsync(db, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or IOException or Microsoft.Data.Sqlite.SqliteException or UnauthorizedAccessException)
        {
            _logger?.LogWarning(ex, "Media jobs: the sweep at the start failed; it runs again at the next maintenance");
        }
    }

    /// <summary> Reads the ready bytes per kind (one grouped statement). </summary>
    private async Task LoadReadyBytesAsync(MediaServerDbContext db, CancellationToken cancellationToken)
    {
        var sums = await db.MediaAssets.Where(a => a.State == MediaAssetState.Ready).GroupBy(a => a.Kind)
                           .Select(g => new { Kind = g.Key, Bytes = g.Sum(a => a.Bytes) }).ToListAsync(cancellationToken).ConfigureAwait(false);
        lock (_gate)
        {
            _readyBytes.Clear();
            foreach (var sum in sums) _readyBytes[sum.Kind] = sum.Bytes;
        }
    }

    /// <summary> Loads queued rows that are not in memory, best first (the queue's order), as far as each class has room. </summary>
    private async Task TopUpAsync(MediaServerDbContext db, CancellationToken cancellationToken)
    {
        var capacity = _options.Capacity ?? MediaJobQueue.DefaultCapacity;
        var total = capacity.Values.Sum();
        int inQueue;
        lock (_gate) inQueue = _queue.Count;
        if (inQueue >= total) return;
        // MediaJobQueue.Compare in SQL: the effective priority (intro and credits lifted to HomeCandidate), the kind, the own
        // priority — so rows the queue had no room for come back in the order they run (intro and credits before previews).
        const int homeCandidate = (int)MediaJobPriority.HomeCandidate;
        var rows = await db.MediaAssets.AsNoTracking().Where(a => a.State == MediaAssetState.Queued)
                           .OrderBy(a => a.Kind == MediaAssetKind.Markers && a.Priority > homeCandidate ? homeCandidate : a.Priority)
                           .ThenBy(MediaJobQueue.KindRankOf).ThenBy(a => a.Priority).ThenBy(a => a.RequestedAt).ThenBy(a => a.Id)
                           .Take(total).ToListAsync(cancellationToken).ConfigureAwait(false);
        var added = false;
        var full = rows.Count >= total;
        lock (_gate)
        {
            foreach (var row in rows)
            {
                if (_queue.Contains(row.ContentKey) || _running.ContainsKey(row.Id) || _claimed.Contains(row.Id)) continue;
                Remember(row);
                var result = _queue.Enqueue(row.ContentKey, row.Id, row.Kind, _known[row.ContentKey].Priority);
                if (result == MediaJobEnqueueResult.Added) added = true;
                else if (result == MediaJobEnqueueResult.Full) full = true;
            }
        }
        _overflow = full;
        if (added) Wake();
    }

    internal bool TranscoderBusy(string path) => _fileEvents?.IsBusy(path) == true;

    // Re-check held entries on the usual wake/idle poll. Other titles can run and a playing session
    // can still promote its own job. A held entry must never preempt a job that can actually run.
    private bool CanStart(MediaJobQueue.Entry entry)
        => entry.Priority == MediaJobPriority.Playing || entry.WaitingForPath == null || !TranscoderBusy(entry.WaitingForPath);

    private async Task WorkerAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            await LookAheadAsync(cancellationToken).ConfigureAwait(false);
            MediaJobQueue.Entry? entry;
            var paused = Paused;
            lock (_gate)
            {
                entry = _queue.Peek(e => (!paused || e.Priority == MediaJobPriority.Playing) && CanStart(e));
                if (entry != null)
                {
                    // Claimed: from now on a request for this key is pending (never queued a second time while it starts).
                    _queue.Remove(entry.ContentKey);
                    _claimed.Add(entry.AssetId);
                    if (_known.TryGetValue(entry.ContentKey, out var known)) known.State = MediaAssetState.Running;
                }
                else _idleWorkers++;
            }
            if (entry == null)
            {
                var woken = false;
                try { woken = await _wake.WaitAsync(_options.IdlePoll, cancellationToken).ConfigureAwait(false); }
                catch (OperationCanceledException) { return; }
                finally
                {
                    lock (_gate) _idleWorkers--;
                }
                if (!woken) await IdleAsync(cancellationToken).ConfigureAwait(false);
                continue;
            }
            try
            {
                await RunOneAsync(entry, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "Media jobs: a {Kind} job failed unexpectedly", entry.Kind);
            }
            finally
            {
                lock (_gate) _claimed.Remove(entry.AssetId);
            }
        }
    }

    /// <summary> Nothing queued for a while: refill from the database, then look for backfill work of every kind (when allowed). </summary>
    private async Task IdleAsync(CancellationToken cancellationToken)
    {
        try
        {
            await using var db = await _contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            // Only rows the queue had no room for are read back (nothing else is queued outside memory): an idle service reads
            // nothing more than its backfill look, once per BackfillInterval per kind.
            if (_overflow) await TopUpAsync(db, cancellationToken).ConfigureAwait(false);
            bool busy;
            lock (_gate) busy = _running.Count > 0 || _queue.Peek(CanStart) != null;
            var backfills = _peers?.Backfills ?? [];
            if (busy || backfills.Count == 0 || Paused || PlaybackPressure() || !_looking.Wait(0)) return;
            try
            {
                // Best kind first (intro and credits before previews); the queue orders what they add in any case.
                foreach (var kind in backfills.Select(b => b.Kind).Distinct().OrderBy(k => MediaJobQueue.EffectivePriority(k, MediaJobPriority.Recent))
                                              .ThenBy(MediaJobQueue.KindRank).ToList())
                    if (BackfillDue(kind)) await LookAsync(db, backfills, kind, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                _looking.Release();
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or IOException or Microsoft.Data.Sqlite.SqliteException)
        {
            _logger?.LogDebug(ex, "Media jobs: looking for idle work failed");
        }
    }

    /// <summary>
    ///     Before a worker takes the next queued job: idle work of a kind that would run before it (<see cref="MediaJobQueue.Compare"/>
    ///     at <see cref="MediaJobPriority.Recent"/>, the best idle work gets) is looked for first, when none of that kind is queued —
    ///     intro and credits detection never waits for the queue to empty while Home keeps it busy with previews. Nothing while the
    ///     queue is empty (<see cref="IdleAsync"/> looks then), while paused or while playback needs the encoders; one look at a time,
    ///     and a kind whose look found nothing is not looked for again for <see cref="MediaJobOptions.BackfillInterval"/>.
    /// </summary>
    private async Task LookAheadAsync(CancellationToken cancellationToken)
    {
        var backfills = _peers?.Backfills ?? [];
        if (backfills.Count == 0) return;
        List<MediaAssetKind> kinds;
        lock (_gate)
        {
            if (_queue.Peek(CanStart) is not { } next) return;
            var now = Now;
            kinds = backfills.Select(b => b.Kind).Distinct()
                             .Where(k => k != next.Kind && _queue.CountOfKind(k) == 0 && BackfillDueLocked(k, now)
                                         && MediaJobQueue.Compare(k, MediaJobPriority.Recent, next.Kind, next.Priority) < 0)
                             .OrderBy(k => MediaJobQueue.EffectivePriority(k, MediaJobPriority.Recent)).ThenBy(MediaJobQueue.KindRank).ToList();
        }
        if (kinds.Count == 0 || Paused || PlaybackPressure() || !_looking.Wait(0)) return;
        try
        {
            await using var db = await _contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            foreach (var kind in kinds) await LookAsync(db, backfills, kind, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or IOException or Microsoft.Data.Sqlite.SqliteException)
        {
            _logger?.LogDebug(ex, "Media jobs: looking for idle work failed");
        }
        finally
        {
            _looking.Release();
        }
    }

    /// <summary>
    ///     Asks every supplier of <paramref name="kind"/> for up to 16 requests and queues them (at <see cref="MediaJobPriority.Recent"/>
    ///     or <see cref="MediaJobPriority.Backfill"/>); none queued quiets the kind for <see cref="MediaJobOptions.BackfillInterval"/>.
    /// </summary>
    private async Task LookAsync(MediaServerDbContext db, IReadOnlyList<IMediaJobBackfill> backfills, MediaAssetKind kind, CancellationToken cancellationToken)
    {
        var found = 0;
        foreach (var backfill in backfills.Where(b => b.Kind == kind))
            foreach (var request in await backfill.NextAsync(db, 16, cancellationToken).ConfigureAwait(false))
                // Recent is an ordering label of idle work (recent additions before the rest), never above it.
                if (await RequestAsync(request with { Priority = request.Priority == MediaJobPriority.Recent ? MediaJobPriority.Recent : MediaJobPriority.Backfill },
                                       cancellationToken).ConfigureAwait(false) == MediaJobRequestOutcome.Queued)
                    found++;
        if (found == 0)
            lock (_gate) _backfillQuietUntil[kind] = Now + _options.BackfillInterval;
    }

    private bool BackfillDue(MediaAssetKind kind)
    {
        lock (_gate) return BackfillDueLocked(kind, Now);
    }

    /// <summary> Whether idle work of <paramref name="kind"/> may be looked for: the start delay is over and its last look found something (or long enough ago). </summary>
    private bool BackfillDueLocked(MediaAssetKind kind, DateTime now)
        => now >= _backfillStartsAt && now >= _backfillQuietUntil.GetValueOrDefault(kind, DateTime.MinValue);

    /// <summary>
    ///     Whether playback needs this host's encoders now (a transcode chunk this host could take waits, or every one of its own
    ///     playback slots is busy). This host's load only — a chunk queued for a node, or a busy cluster while local
    ///     encoding is off, never parks the master's previews, trickplay and resume frames.
    /// </summary>
    private bool PlaybackPressure()
    {
        if (_options.PlaybackPressureOverride is { } over) return over();
        if (_engine is not { IsStarted: true } engine) return false;
        try
        {
            return LocalPressure(engine.GetAdmission());
        }
        catch (ObjectDisposedException)
        {
            return false;
        }
    }

    /// <summary> Whether <paramref name="admission"/> shows this host's encoders needed by playback now. </summary>
    /// <param name="admission"> The playback engine's admission snapshot. </param>
    internal static bool LocalPressure(PlaybackAdmission admission)
        => admission.LocalQueuedTranscodes > 0 || (admission.LocalTranscodeSlots > 0 && admission.LocalRunningTranscodes >= admission.LocalTranscodeSlots);

    private async Task RunOneAsync(MediaJobQueue.Entry entry, CancellationToken cancellationToken)
    {
        if (_options.BeforeRun is { } beforeRun) await beforeRun(entry.AssetId).WaitAsync(cancellationToken).ConfigureAwait(false);
        MediaAsset asset;
        LibraryFile? file;
        await using (var db = await _contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false))
        {
            var row = await db.MediaAssets.FirstOrDefaultAsync(a => a.Id == entry.AssetId, cancellationToken).ConfigureAwait(false);
            if (row == null || row.ContentKey != entry.ContentKey || row.State != MediaAssetState.Queued)
            {
                lock (_gate)
                {
                    if (row == null) Forget(entry.ContentKey);
                    else Remember(row);
                }
                return;
            }
            file = await db.LibraryFiles.AsNoTracking().FirstOrDefaultAsync(f => f.Id == row.LibraryFileId, cancellationToken).ConfigureAwait(false);
            if (file == null || file.Size != row.FileSize || file.Mtime != row.FileMtime)
            {
                // Another version now (or gone): this asset can never be made.
                await DropAsync(db, row, cancellationToken).ConfigureAwait(false);
                return;
            }
            if (entry.Priority != MediaJobPriority.Playing && TranscoderBusy(file.Path))
            {
                // Stay queued without spending an attempt or holding a worker. A successful swap
                // invalidates the old request at the version check above. Rollback resumes it.
                lock (_gate)
                {
                    Remember(row);
                    if (_queue.Enqueue(row.ContentKey, row.Id, row.Kind, entry.Priority) == MediaJobEnqueueResult.Full)
                        _overflow = true;
                    else
                        _queue.Find(row.ContentKey)!.WaitingForPath = file.Path;
                }
                return;
            }
            if (!_handlers.ContainsKey(row.Kind) || file.MissingSince != null)
            {
                row.State   = MediaAssetState.Failed;
                row.Error   = file.MissingSince != null ? "The file is missing." : "No generator for this kind.";
                row.RetryAt = Now + _options.RetryBackoff;
                await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                lock (_gate) Settle(row);
                return;
            }
            row.UrlKey  ??= TrickplayLayout.NewUrlKey();
            row.State     = MediaAssetState.Running;
            row.StartedAt = Now;
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            asset = row;
        }

        var handler = _handlers[asset.Kind];
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var job = new Running
        {
            Entry = entry, Asset = asset, File = file, Stop = stop, Priority = entry.Priority, Progress = asset.Progress, Bytes = asset.Bytes, StartedAt = Now,
        };
        lock (_gate)
        {
            _running[asset.Id] = job;
            Remember(asset);
        }
        var scratch = Path.Combine(ScratchRoot, asset.Id.ToString(System.Globalization.CultureInfo.InvariantCulture));
        MediaJobResult? result = null;
        MediaJobInterruption? interruption = null;
        string? detail = null;
        var advanced = false;
        var clock = Stopwatch.StartNew();
        // The file is watched while the job runs — a replaced or rewritten file stops it now, not at its next step.
        using var watch = new Timer(_ => WatchFile(job), null, _options.FileWatchInterval, _options.FileWatchInterval);
        try
        {
            TryDeleteDirectory(scratch);
            Directory.CreateDirectory(scratch);
            result = await handler.RunAsync(new Context(this, job, scratch), stop.Token).ConfigureAwait(false);
        }
        catch (MediaJobInterruptedException ex)
        {
            interruption = ex.Reason;
            detail       = ex.Message;
            advanced     = ex.Advanced;
        }
        catch (OperationCanceledException) when (job.StaleRequested)
        {
            interruption = MediaJobInterruption.Stale;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            interruption = MediaJobInterruption.Stopped;
        }
        catch (OperationCanceledException) when (job.PreemptRequested)
        {
            interruption = MediaJobInterruption.Preempted;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // An unexpected exception's message can name a file under the metadata folder (a sheet or preview path
            // holds the asset's key): only its type is recorded; the debug log gets the message with such paths removed.
            result = MediaJobResult.Failure($"{ex.GetType().Name} while making the {Wire(asset.Kind)}.");
            _logger?.LogDebug("Media jobs: {Kind} for file {FileId} failed: {Error}{NewLine}{Stack}", Wire(asset.Kind), asset.LibraryFileId, Redact(ex.Message),
                              Environment.NewLine, ex.StackTrace);
        }
        finally
        {
            await watch.DisposeAsync().ConfigureAwait(false);
            KillProcesses(job);
            lock (_gate) _running.Remove(asset.Id);
            TryDeleteDirectory(scratch);
        }
        if (job.StaleRequested && interruption == null && result?.Kind != MediaJobResultKind.Ready) interruption = MediaJobInterruption.Stale;
        // A job stopped for better work whose ffmpeg died of the kill reports a failure: it is the preemption, not the file.
        if (job.PreemptRequested && interruption == null && result?.Kind == MediaJobResultKind.Failed) interruption = MediaJobInterruption.Preempted;
        // An ffmpeg that failed while its file could not be read (a share reconnecting) is not the file's fault.
        if (interruption == null && result?.Kind == MediaJobResultKind.Failed && (job.SawUnreachable || StateOf(job) == FileState.Unreachable))
        {
            interruption = MediaJobInterruption.Deferred;
            detail       = "its file could not be read for a while";
        }
        await FinishAsync(job, handler, result, interruption, detail, advanced, clock.Elapsed).ConfigureAwait(false);
    }

    /// <summary>
    ///     The file watch's tick: a changed file stops the job (its asset is then dropped). A missing or unreadable
    ///     one does not — ffmpeg holds it open, and a share that reconnects comes back; the job only remembers it.
    /// </summary>
    private void WatchFile(Running job)
    {
        if (job.StaleRequested || Interlocked.Exchange(ref job.Watching, 1) == 1) return;
        try
        {
            Look(job);
        }
        finally
        {
            Volatile.Write(ref job.Watching, 0);
        }
    }

    /// <summary>
    ///     One look at a running job's file: a changed one stops the job (stale); one out of reach is remembered and counted
    ///     (<see cref="IMediaJobContext.FileUnreachableSightings"/>), so a keyframe decode it cut short is told from an undecodable one.
    /// </summary>
    private static void Look(Running job)
    {
        switch (StateOf(job))
        {
            case FileState.Changed:
                job.StaleRequested = true;
                job.Cancel();
                break;
            case FileState.Unreachable:
                job.SawUnreachable = true;
                Interlocked.Increment(ref job.UnreachableSightings);
                break;
        }
    }

    [GeneratedRegex("[0-9A-Fa-f]{64}", RegexOptions.CultureInvariant)]
    private static partial Regex HexKey();

    /// <summary>
    ///     <paramref name="text"/> without any path under the metadata folder (sheet and preview paths carry their
    ///     asset's live key) and without any 64-hex run — what failure texts may hold when they are stored, logged or shown.
    /// </summary>
    internal string? Redact(string? text)
    {
        if (string.IsNullOrEmpty(text)) return text;
        string root;
        try { root = MetadataPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar); }
        catch (Exception ex) when (ex is ArgumentException or IOException or InvalidOperationException) { root = ""; }
        if (root.Length > 0)
            text = Regex.Replace(text, Regex.Escape(root) + @"[^\s'""|]*", "<metadata file>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        return HexKey().Replace(text, "<key>");
    }

    /// <summary>
    ///     Writes a job's outcome (nothing for a stop: the row stays running and is queued again at the next start). A deferral is a
    ///     preemption that counts: more than <see cref="MediaJobOptions.MaxDeferrals"/> in a row without progress —
    ///     units done or <paramref name="advanced"/> (frames inside the unit) start the count again — or more than
    ///     <see cref="MediaJobOptions.MaxDeferralsInAll"/> in all is a failure.
    /// </summary>
    private async Task FinishAsync(Running job, IMediaJobHandler handler, MediaJobResult? result, MediaJobInterruption? interruption, string? detail,
                                   bool advanced, TimeSpan elapsed)
    {
        if (interruption == MediaJobInterruption.Stopped) return;
        if (interruption == MediaJobInterruption.Deferred)
        {
            (int InRow, int InAll) count;
            lock (_gate)
            {
                var before = _deferrals.GetValueOrDefault(job.Asset.Id);
                var progressed = job.Progress > job.Asset.Progress || advanced;
                count = _deferrals[job.Asset.Id] = ((progressed ? 0 : before.InRow) + 1, before.InAll + 1);
            }
            if (count.InRow > Math.Max(0, _options.MaxDeferrals))
            {
                interruption = null;
                result       = MediaJobResult.Failure($"Deferred {count.InRow - 1} times in a row ({detail ?? "no progress"}).");
            }
            else if (count.InAll > Math.Max(1, _options.MaxDeferralsInAll))
            {
                interruption = null;
                result       = MediaJobResult.Failure($"Deferred {count.InAll - 1} times ({detail ?? "no progress"}).");
            }
        }
        try
        {
            await using var db = await _contexts.CreateDbContextAsync(CancellationToken.None).ConfigureAwait(false);
            var row = await db.MediaAssets.FirstOrDefaultAsync(a => a.Id == job.Asset.Id).ConfigureAwait(false);
            if (row == null)
            {
                handler.Delete(job.Asset);
                lock (_gate) Forget(job.Asset.ContentKey);
                return;
            }
            var now = Now;
            switch (interruption)
            {
                case MediaJobInterruption.Stale:
                    await DropAsync(db, row, CancellationToken.None).ConfigureAwait(false);
                    return;
                case MediaJobInterruption.Preempted or MediaJobInterruption.Deferred:
                    row.State    = MediaAssetState.Queued;
                    row.Progress = job.Progress;
                    row.Bytes    = job.Bytes;
                    row.Priority = (int)Stored(job.Priority);
                    await db.SaveChangesAsync().ConfigureAwait(false);
                    lock (_gate)
                    {
                        Remember(row);
                        _known[row.ContentKey].Priority = job.Priority;
                        _queue.Enqueue(row.ContentKey, row.Id, row.Kind, job.Priority);
                        if (interruption == MediaJobInterruption.Deferred) _deferred++;
                        else _preempted++;
                    }
                    Wake();
                    return;
            }
            lock (_gate) _deferrals.Remove(row.Id);
            switch (result!.Kind)
            {
                case MediaJobResultKind.Ready:
                    row.State    = MediaAssetState.Ready;
                    row.Bytes    = result.Bytes;
                    if (result.ArtworkKey != null) row.ArtworkKey = result.ArtworkKey;
                    if (result.ParamsJson is { Length: > 0 and <= 4096 } decided) row.ParamsJson = decided;
                    row.Progress = row.Units;
                    row.ReadyAt  = now;
                    row.LastServedAt ??= now;
                    row.Error    = null;
                    row.RetryAt  = null;
                    if (row.Units > 0) _unitSeconds[row.Kind] = Math.Max(0.05, elapsed.TotalSeconds / Math.Max(1, row.Units - job.Asset.Progress));
                    Interlocked.Increment(ref _completed);
                    break;
                case MediaJobResultKind.Unavailable:
                    handler.Delete(row);
                    row.State = MediaAssetState.Unavailable;
                    row.Error = Truncate(Redact(result.Error));
                    row.Bytes = 0;
                    break;
                default:
                    handler.Delete(row);
                    row.State    = MediaAssetState.Failed;
                    row.Attempts++;
                    row.Error    = Truncate(Redact(result.Error));
                    row.Bytes    = 0;
                    row.Progress = 0;
                    row.RetryAt  = now + _options.RetryBackoff * row.Attempts;
                    Interlocked.Increment(ref _failedCount);
                    lock (_gate)
                    {
                        _failures.AddFirst(new MediaJobFailureInfo(row.Id, Wire(row.Kind), row.LibraryFileId, row.Error ?? "failed", now));
                        while (_failures.Count > 20) _failures.RemoveLast();
                    }
                    _logger?.LogInformation("Media jobs: {Kind} for file {FileId} failed (attempt {Attempt}): {Error}", Wire(row.Kind), row.LibraryFileId, row.Attempts, row.Error);
                    break;
            }
            // Saved and settled in memory as one step for requests. A request's database path waits on _requests while the
            // outcome is saved, and memory's answer for a settling job defers to that wait, so no request is answered Pending
            // for a row the database already holds as settled.
            await _requests.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            try
            {
                lock (_gate) _settling.Add(row.Id);
                await db.SaveChangesAsync().ConfigureAwait(false);
                if (_options.AfterOutcomeSaved is { } saved) await saved(row.Id).ConfigureAwait(false);
                lock (_gate)
                {
                    Settle(row);
                    if (row.State == MediaAssetState.Ready) _readyBytes[row.Kind] = _readyBytes.GetValueOrDefault(row.Kind) + row.Bytes;
                }
            }
            finally
            {
                lock (_gate) _settling.Remove(row.Id);
                _requests.Release();
            }
            if (row.State == MediaAssetState.Ready)
            {
                await NotifyReadyAsync(handler, row).ConfigureAwait(false);
                // After the hook: a /home that reads the new revision also finds the preview in the in-memory index.
                if (await AffectsHomeAsync(row).ConfigureAwait(false)) Interlocked.Increment(ref _revision);
                CheckHardCap(row.Kind);
            }
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or IOException or Microsoft.Data.Sqlite.SqliteException)
        {
            _logger?.LogWarning(ex, "Media jobs: recording the outcome of asset {AssetId} failed", job.Asset.Id);
        }
    }

    private static string? Truncate(string? text) => text is { Length: > 1000 } ? text[..1000] : text;

    /// <summary> Deletes <paramref name="row"/> with its files (a version that changed or went). </summary>
    private async Task DropAsync(MediaServerDbContext db, MediaAsset row, CancellationToken cancellationToken)
    {
        _handlers.TryGetValue(row.Kind, out var handler);
        handler?.Delete(row);
        var was = row.State;
        db.MediaAssets.Remove(row);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        lock (_gate)
        {
            Forget(row.ContentKey);
            _queue.Remove(row.ContentKey);
            _deferrals.Remove(row.Id);
            if (was == MediaAssetState.Ready) _readyBytes[row.Kind] = Math.Max(0, _readyBytes.GetValueOrDefault(row.Kind) - row.Bytes);
        }
        if (handler is IMediaJobSettled settled)
        {
            try { await settled.DroppedAsync(row, was, CancellationToken.None).ConfigureAwait(false); }
            catch (Exception ex) when (ex is not OutOfMemoryException) { _logger?.LogDebug(ex, "Media jobs: a {Kind} drop hook failed", Wire(row.Kind)); }
        }
        if (was == MediaAssetState.Ready && await AffectsHomeAsync(row).ConfigureAwait(false)) Interlocked.Increment(ref _revision);    // after the hook (see FinishAsync)
    }

    /// <summary> A kind above <see cref="MediaJobOptions.HardCapShare"/> of its cap asks for an early maintenance pass (at most one a minute). </summary>
    private void CheckHardCap(MediaAssetKind kind)
    {
        var cap = CapBytes(kind);
        if (cap <= 0 || ReadyBytes(kind) <= cap * Math.Max(1, _options.HardCapShare)) return;
        lock (_gate)
        {
            if (Now - _lastEarlyMaintenance < _options.EarlyMaintenanceSpacing) return;
            _lastEarlyMaintenance = Now;
        }
        try { if (_maintainSoon.CurrentCount == 0) _maintainSoon.Release(); }
        catch (SemaphoreFullException) { /* already asked */ }
    }

    /// <summary> Tells a handler that wants to know that one of its assets is ready (resume frames publish the profile's new state). </summary>
    private async Task NotifyReadyAsync(IMediaJobHandler handler, MediaAsset row)
    {
        if (handler is not IMediaJobSettled settled) return;
        try { await settled.ReadyAsync(row, CancellationToken.None).ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { _logger?.LogDebug(ex, "Media jobs: a {Kind} ready hook failed", Wire(row.Kind)); }
    }

    /******************************************************************
     *  Stopping jobs
     ******************************************************************/

    private static void KillProcesses(Running job)
    {
        lock (job.Processes)
        {
            foreach (var process in job.Processes) MediaProcess.TryKill(process);
            job.Processes.Clear();
        }
    }

    /// <summary>
    ///     A session ended — queued <see cref="MediaJobPriority.Playing"/> work for its file is lowered to
    ///     <see cref="MediaJobPriority.Interactive"/> unless another live session still reads the file (a running job is lowered at
    ///     its next step).
    /// </summary>
    private void OnSessionFinished(EndedPlaybackSession ended)
    {
        HashSet<int> pinned;
        try { pinned = PinnedFiles(); }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException) { return; }
        if (pinned.Contains(ended.FileId)) return;
        lock (_gate)
            foreach (var entry in _queue.Entries.Where(e => e.Priority == MediaJobPriority.Playing).ToList())
                if (_known.TryGetValue(entry.ContentKey, out var known) && known.LibraryFileId == ended.FileId && _queue.Lower(entry.ContentKey, MediaJobPriority.Interactive))
                    known.Priority = MediaJobPriority.Interactive;
    }

    /// <summary> A transcoder replaced or deleted a file: a job reading it stops at once (its asset is dropped). </summary>
    private void OnFileEvent(MediaFileEvent change)
    {
        if (change.Kind is not (MediaFileEventKind.Replaced or MediaFileEventKind.Deleted)) return;
        var key = PlaybackLeaseRegistry.KeyOf(change.Path);
        List<Running> stale;
        lock (_gate) stale = _running.Values.Where(r => PlaybackLeaseRegistry.KeyOf(r.File.Path) == key).ToList();
        foreach (var job in stale)
        {
            job.StaleRequested = true;
            job.Cancel();
        }
    }

    /******************************************************************
     *  Step boundary
     ******************************************************************/

    private sealed class Context(MediaJobService service, Running job, string scratch) : IMediaJobContext
    {
        public MediaAsset Asset => job.Asset;

        public LibraryFile File => job.File;

        public string ScratchDirectory => scratch;

        public string FfmpegPath => service._binaries.Ffmpeg;

        public string FfprobePath => service._binaries.Ffprobe;

        public void Adopt(Process process)
        {
            ArgumentNullException.ThrowIfNull(process);
            lock (job.Processes) job.Processes.Add(process);
            BackgroundProcessPriority.Apply(process);
            if (OperatingSystem.IsLinux())
            {
                // Threads ffmpeg starts after the first call inherit the main thread's nice value; catch any started meanwhile.
                _ = Task.Delay(150).ContinueWith(_ => BackgroundProcessPriority.Apply(process), TaskScheduler.Default);
            }
        }

        public Task StepAsync(int unitsDone, long bytes, CancellationToken cancellationToken) => service.StepAsync(job, unitsDone, bytes, cancellationToken);

        public long FileUnreachableSightings(bool lookNow = false)
        {
            if (lookNow && !job.StaleRequested) Look(job);
            return Interlocked.Read(ref job.UnreachableSightings);
        }
    }

    private async Task StepAsync(Running job, int unitsDone, long bytes, CancellationToken cancellationToken)
    {
        // Playing lasts only while a session plays the file; then Pause, playback pressure and preemption apply.
        if (job.Priority == MediaJobPriority.Playing && !PinnedFiles().Contains(job.File.Id))
        {
            job.Priority = MediaJobPriority.Interactive;
            lock (_gate)
                if (_known.TryGetValue(job.Asset.ContentKey, out var lowered)) lowered.Priority = MediaJobPriority.Interactive;
        }
        if (unitsDone != job.Progress || bytes != job.Bytes)
        {
            job.Progress = unitsDone;
            job.Bytes    = bytes;
            await using var db = await _contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            await db.MediaAssets.Where(a => a.Id == job.Asset.Id)
                    .ExecuteUpdateAsync(set => set.SetProperty(a => a.Progress, unitsDone).SetProperty(a => a.Bytes, bytes), cancellationToken).ConfigureAwait(false);
            lock (_gate)
                if (_known.TryGetValue(job.Asset.ContentKey, out var known)) known.Progress = unitsDone;
        }
        Stopwatch? unreachableSince = null;
        while (true)
        {
            if (job.StaleRequested) throw new MediaJobInterruptedException(MediaJobInterruption.Stale);
            if (job.PreemptRequested) throw new MediaJobInterruptedException(MediaJobInterruption.Preempted);
            cancellationToken.ThrowIfCancellationRequested();
            switch (StateOf(job))
            {
                case FileState.Changed:
                    throw new MediaJobInterruptedException(MediaJobInterruption.Stale);
                case FileState.Unreachable:
                    // Wait for the file (a share reconnecting); defer with the progress kept if it stays away.
                    job.SawUnreachable = true;
                    Interlocked.Increment(ref job.UnreachableSightings);
                    unreachableSince ??= Stopwatch.StartNew();
                    if (unreachableSince.Elapsed >= _options.FileUnreachableGrace)
                        throw new MediaJobInterruptedException(MediaJobInterruption.Deferred, "its file could not be read");
                    job.Waiting = true;
                    await Task.Delay(_options.YieldPoll, cancellationToken).ConfigureAwait(false);
                    continue;
            }
            unreachableSince = null;
            bool preempt;
            lock (_gate) preempt = _idleWorkers == 0 && job.Priority != MediaJobPriority.Playing && _queue.HasBetterThan(job.Asset.Kind, job.Priority, CanStart);
            if (preempt) throw new MediaJobInterruptedException(MediaJobInterruption.Preempted);
            var wait = job.Priority != MediaJobPriority.Playing && (Paused || PlaybackPressure());
            job.Waiting = wait;
            if (!wait) return;
            await Task.Delay(_options.YieldPoll, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary> What a look at a running job's file found. </summary>
    private enum FileState
    {
        /// <summary> The version the job was asked for. </summary>
        Same,

        /// <summary> It exists with another size or mtime: another version (the asset is dropped). </summary>
        Changed,

        /// <summary> Missing or unreadable now (a share reconnecting, a rename): not a change — the job waits or is deferred. </summary>
        Unreachable,
    }

    /// <summary> Whether the job's file is still the version it was asked for, another one, or out of reach for now. </summary>
    private static FileState StateOf(Running job)
    {
        try
        {
            var info = new FileInfo(job.File.Path);
            if (!info.Exists) return FileState.Unreachable;
            return info.Length != job.Asset.FileSize || info.LastWriteTimeUtc.Ticks != job.Asset.FileMtime ? FileState.Changed : FileState.Same;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return FileState.Unreachable;
        }
    }
}
