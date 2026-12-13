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

// Part of MediaJobService: the persisted queue — requests (memory, then mediaserver.db rows) and the asset rows they settle, drop and retry.
public sealed partial class MediaJobService
{
    /******************************************************************
     *  Requests
     ******************************************************************/

    /// <summary>
    ///     Asks for <paramref name="request"/>'s asset: already made → <see cref="MediaJobRequestOutcome.Ready"/>; queued or
    ///     running → <see cref="MediaJobRequestOutcome.Pending"/> (its priority is raised to the request's, never lowered); new →
    ///     a <see cref="MediaAsset"/> row and a queue entry. One content key is one job, whoever asks how often. Never throws for
    ///     an ordinary failure (the request is then <see cref="MediaJobRequestOutcome.Dropped"/>).
    ///     <para>A new asset of a capped kind is refused (dropped) below <see cref="MediaJobPriority.Playing"/>
    ///     while the kind's ready bytes are at its cap; a <see cref="MediaJobPriority.Playing"/> request that finds no idle worker
    ///     stops the worst running job below it at once (it is queued again with its progress).</para>
    /// </summary>
    /// <param name="request"> What to make. </param>
    /// <param name="cancellationToken"> Cancellation. </param>
    public async Task<MediaJobRequestOutcome> RequestAsync(MediaJobRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!_active || !Feature.IsEnabled) return MediaJobRequestOutcome.Dropped;
        Running? victim = null;
        try
        {
            return await RequestCoreAsync(request, v => victim = v, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            victim?.Cancel();                                         // outside the lock: killing its ffmpeg runs callbacks
        }
    }

    private async Task<MediaJobRequestOutcome> RequestCoreAsync(MediaJobRequest request, Action<Running> preempt, CancellationToken cancellationToken)
    {
        lock (_gate)
            if (FromMemoryLocked(request, preempt) is { } known) return known;

        try
        {
            await _requests.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return MediaJobRequestOutcome.Dropped;
        }
        try
        {
            lock (_gate)
            {
                if (FromMemoryLocked(request, preempt) is { } known) return known;
                if (_queue.CountOf(request.Priority) >= (_options.Capacity ?? MediaJobQueue.DefaultCapacity).GetValueOrDefault(request.Priority, 32))
                    return MediaJobRequestOutcome.Dropped;
                if (request.Priority != MediaJobPriority.Playing && AtCapLocked(request.Kind)) return MediaJobRequestOutcome.Dropped;
            }
            await using var db = await _contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            var row = await db.MediaAssets.FirstOrDefaultAsync(a => a.ContentKey == request.ContentKey, cancellationToken).ConfigureAwait(false);
            var now = Now;
            if (row == null)
            {
                // A replacement may have kept a finished clip with its original generation key. A fresh
                // plan for the new streams must not queue a second clip, even before the index warms.
                if (request.Kind == MediaAssetKind.Preview &&
                    await db.MediaAssets.AnyAsync(a => a.Kind == MediaAssetKind.Preview && a.LibraryFileId == request.LibraryFileId
                                                       && a.State == MediaAssetState.Ready && a.UrlKey != null
                                                       && a.GeneratorVersion == request.GeneratorVersion
                                                       && a.FileSize == request.FileSize && a.FileMtime == request.FileMtime, cancellationToken).ConfigureAwait(false))
                    return MediaJobRequestOutcome.Ready;

                row = new MediaAsset
                {
                    Kind = request.Kind, LibraryFileId = request.LibraryFileId, CatalogItemId = request.CatalogItemId, PlayerUserId = request.PlayerUserId,
                    ContentKey = request.ContentKey, FileSize = request.FileSize, FileMtime = request.FileMtime, TimelineShift = request.TimelineShift,
                    GeneratorVersion = request.GeneratorVersion, State = MediaAssetState.Queued, Priority = (int)Stored(request.Priority),
                    ParamsJson = request.ParamsJson, Units = request.Units, RequestedAt = now, PositionSeconds = request.PositionSeconds,
                };
                db.MediaAssets.Add(row);
                await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            }
            else if (row.State == MediaAssetState.Failed && Retryable(row.Attempts, row.RetryAt, now))
            {
                row.State    = MediaAssetState.Queued;
                row.Priority = (int)Stored(request.Priority);
                row.UrlKey   = null;                                   // its files went with the failure: a new run, a new URL key
                await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            }
            else if (row.State == MediaAssetState.Running && !IsRunningHere(row.Id))
            {
                row.State = MediaAssetState.Queued;                    // left running by a stop: queued again
                await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            }
            lock (_gate)
            {
                Remember(row);
                return FromMemoryLocked(request, preempt) ?? MediaJobRequestOutcome.Dropped;
            }
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or IOException or Microsoft.Data.Sqlite.SqliteException)
        {
            _logger?.LogDebug(ex, "Media jobs: a request could not be recorded");
            return MediaJobRequestOutcome.Dropped;
        }
        catch (OperationCanceledException)
        {
            return MediaJobRequestOutcome.Dropped;
        }
        finally
        {
            _requests.Release();
        }
    }

    private bool IsRunningHere(int assetId)
    {
        lock (_gate) return _running.ContainsKey(assetId) || _claimed.Contains(assetId);
    }

    private bool Retryable(int attempts, DateTime? retryAt, DateTime now)
        => attempts < Math.Max(1, _options.MaxAttempts) && (retryAt == null || retryAt <= now);

    /// <summary> Whether <paramref name="kind"/>'s ready bytes are at its cap (a capped kind only). </summary>
    private bool AtCapLocked(MediaAssetKind kind)
        => _handlers.TryGetValue(kind, out var handler) && CapOf(handler, _settings.Current) is > 0 and var cap && _readyBytes.GetValueOrDefault(kind) >= cap;

    /// <summary>
    ///     The running job a new <see cref="MediaJobPriority.Playing"/> entry stops at once — the worst one below
    ///     <see cref="MediaJobPriority.Playing"/> in the queue's order (<see cref="MediaJobQueue.Compare"/>) — when no worker is idle,
    ///     none is starting (a starting job meets the entry at its first step) and none was already asked to stop. Marked here;
    ///     cancelled by the caller outside the lock.
    /// </summary>
    private Running? PreemptionVictimLocked()
    {
        if (_idleWorkers > 0 || _claimed.Count > _running.Count || _running.Values.Any(r => r.PreemptRequested)) return null;
        var victim = _running.Values.Where(r => r.Priority != MediaJobPriority.Playing && !r.StaleRequested)
                             .OrderByDescending(r => MediaJobQueue.EffectivePriority(r.Asset.Kind, r.Priority)).ThenByDescending(r => MediaJobQueue.KindRank(r.Asset.Kind))
                             .ThenByDescending(r => r.Priority).ThenByDescending(r => r.StartedAt).FirstOrDefault();
        if (victim != null) victim.PreemptRequested = true;
        return victim;
    }

    /// <summary> The outcome of a request answered from memory, queueing or raising as needed; null when the key is unknown here. </summary>
    private MediaJobRequestOutcome? FromMemoryLocked(MediaJobRequest request, Action<Running>? preempt = null)
    {
        if (!_known.TryGetValue(request.ContentKey, out var known)) return null;
        known.Touched = ++_touchClock;
        switch (known.State)
        {
            case MediaAssetState.Ready:
                return MediaJobRequestOutcome.Ready;
            case MediaAssetState.Unavailable:
                return MediaJobRequestOutcome.Refused;
            case MediaAssetState.Failed:
                // A retry (attempts left, back-off over) goes through the database path, which queues the row again.
                return Retryable(known.Attempts, known.RetryAt, Now) ? null : MediaJobRequestOutcome.Refused;
            case MediaAssetState.Running:
                if (_running.TryGetValue(known.Id, out var running))
                {
                    if (request.Priority < running.Priority) running.Priority = known.Priority = request.Priority;
                    return MediaJobRequestOutcome.Pending;
                }
                // Its outcome is being saved: the database path waits for it and answers from the settled state.
                if (_settling.Contains(known.Id)) return null;
                return _claimed.Contains(known.Id) ? MediaJobRequestOutcome.Pending : null;
            default:
                var result = _queue.Enqueue(request.ContentKey, known.Id, known.Kind, request.Priority);
                if (result == MediaJobEnqueueResult.Full) return MediaJobRequestOutcome.Dropped;
                if (request.Priority < known.Priority) known.Priority = request.Priority;
                if (result is MediaJobEnqueueResult.Added or MediaJobEnqueueResult.Raised)
                {
                    Wake();
                    if (request.Priority == MediaJobPriority.Playing && preempt != null && PreemptionVictimLocked() is { } victim) preempt(victim);
                }
                return result == MediaJobEnqueueResult.Added ? MediaJobRequestOutcome.Queued : MediaJobRequestOutcome.Pending;
        }
    }

    /// <summary> Records <paramref name="row"/> in memory (and in the queue when it is queued). </summary>
    private void Remember(MediaAsset row)
    {
        if (!_known.TryGetValue(row.ContentKey, out var known))
        {
            if (_known.Count >= Math.Max(256, _options.KnownLimit)) TrimKnownLocked();
            _known[row.ContentKey] = known = new Known();
        }
        known.Id            = row.Id;
        known.Kind          = row.Kind;
        known.State         = row.State;
        known.UrlKey        = row.UrlKey;
        known.ParamsJson    = row.ParamsJson;
        known.LibraryFileId = row.LibraryFileId;
        known.Progress      = row.Progress;
        known.Units         = row.Units;
        known.Attempts      = row.Attempts;
        known.RetryAt       = row.RetryAt;
        known.Priority      = (MediaJobPriority)Math.Clamp(row.Priority, 0, (int)MediaJobPriority.Backfill);
        known.Touched       = ++_touchClock;
    }

    /// <summary> Forgets the least recently touched settled keys (the database still has them). </summary>
    private void TrimKnownLocked()
    {
        var settled = _known.Where(k => k.Value.State is not (MediaAssetState.Queued or MediaAssetState.Running))
                            .OrderBy(k => k.Value.Touched).Take(Math.Max(1, _known.Count / 4)).Select(k => k.Key).ToList();
        foreach (var key in settled) _known.Remove(key);
    }

    /// <summary> What memory knows about <paramref name="contentKey"/> (no database access: hot paths). </summary>
    /// <param name="contentKey"> A content key. </param>
    public MediaAssetInfo? Find(string contentKey)
    {
        lock (_gate) return _known.TryGetValue(contentKey, out var known) ? known.Snapshot() : null;
    }

    /// <summary> <see cref="Find"/>, else the database (and memory learns it). </summary>
    /// <param name="contentKey"> A content key. </param>
    /// <param name="cancellationToken"> Cancellation. </param>
    public async Task<MediaAssetInfo?> LoadAsync(string contentKey, CancellationToken cancellationToken)
    {
        if (Find(contentKey) is { } known) return known;
        if (!_active) return null;
        await using var db = await _contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var row = await db.MediaAssets.AsNoTracking().FirstOrDefaultAsync(a => a.ContentKey == contentKey, cancellationToken).ConfigureAwait(false);
        if (row == null) return null;
        lock (_gate)
        {
            Remember(row);
            return _known[row.ContentKey].Snapshot();
        }
    }

    /// <summary>
    ///     Waits until <paramref name="contentKey"/> settles (ready, failed, unavailable) or <paramref name="wait"/> passes, and
    ///     returns what memory knows then.
    /// </summary>
    /// <param name="contentKey"> A content key. </param>
    /// <param name="wait"> Longest wait. </param>
    /// <param name="cancellationToken"> Cancellation. </param>
    public async Task<MediaAssetInfo?> WaitAsync(string contentKey, TimeSpan wait, CancellationToken cancellationToken)
    {
        Task waiter;
        lock (_gate)
        {
            if (!_known.TryGetValue(contentKey, out var known) || known.State is not (MediaAssetState.Queued or MediaAssetState.Running) || wait <= TimeSpan.Zero)
                return known?.Snapshot();
            if (!_waiters.TryGetValue(contentKey, out var source))
                _waiters[contentKey] = source = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            waiter = source.Task;
        }
        try { await waiter.WaitAsync(wait, cancellationToken).ConfigureAwait(false); }
        catch (TimeoutException) { /* still pending */ }
        return Find(contentKey);
    }

    /// <summary> Records that an asset was handed out or served (eviction keeps recently used assets; flushed by maintenance). </summary>
    /// <param name="assetId"> <c>MediaAsset.Id</c>. </param>
    public void Touch(int assetId)
    {
        if (assetId > 0) _served[assetId] = Now;
    }

    /// <summary> Units-per-second rate of finished jobs of a kind (for Retry-After estimates); null before any. </summary>
    private readonly ConcurrentDictionary<MediaAssetKind, double> _unitSeconds = new();

    /// <summary> An estimate of the seconds until <paramref name="contentKey"/> is ready (1–30). </summary>
    /// <param name="contentKey"> A content key. </param>
    public int EstimateSeconds(string contentKey)
    {
        MediaAssetInfo? info = Find(contentKey);
        if (info == null) return 5;
        var perUnit = _unitSeconds.GetValueOrDefault(info.Kind, 0.5);
        double seconds;
        lock (_gate)
        {
            var left = Math.Max(1, info.Units - info.Progress);
            seconds = left * perUnit;
            if (info.State == MediaAssetState.Queued) seconds += _running.Count * 5 + _queue.Entries.TakeWhile(e => e.ContentKey != contentKey).Count() * 5;
        }
        return (int)Math.Clamp(Math.Ceiling(seconds), 1, 30);
    }

    private void Wake()
    {
        if (_wake.CurrentCount < 8) _wake.Release();
    }

    /******************************************************************
     *  Asset rows
     ******************************************************************/

    /// <summary>
    ///     Drops the assets <paramref name="assetIds"/> names with their files (a resume frame replaced by a newer one); a
    ///     running one is left alone. Returns the assets dropped.
    /// </summary>
    /// <param name="assetIds"> <c>MediaAsset.Id</c>s. </param>
    /// <param name="cancellationToken"> Cancellation. </param>
    public async Task<int> DropAsync(IReadOnlyCollection<int> assetIds, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(assetIds);
        if (assetIds.Count == 0 || !_active) return 0;
        var running = RunningIds();
        var ids = assetIds.Where(id => !running.Contains(id)).Distinct().ToArray();
        if (ids.Length == 0) return 0;
        await using var db = await _contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var rows = await db.MediaAssets.Where(a => ids.Contains(a.Id)).ToListAsync(cancellationToken).ConfigureAwait(false);
        foreach (var row in rows) await DropAsync(db, row, cancellationToken).ConfigureAwait(false);
        return rows.Count;
    }

    /// <summary>
    ///     Drops the assets <paramref name="assetIds"/> names that are still queued — never one a worker took or
    ///     runs (resume frames: a newer position replaces the queued frame of the same profile and title). Returns the assets dropped.
    /// </summary>
    /// <param name="assetIds"> <c>MediaAsset.Id</c>s. </param>
    /// <param name="cancellationToken"> Cancellation. </param>
    public async Task<int> DropQueuedAsync(IReadOnlyCollection<int> assetIds, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(assetIds);
        if (assetIds.Count == 0 || !_active) return 0;
        int[] ids;
        lock (_gate)
        {
            // Out of the queue first, under the lock a worker claims under: none of them can start while it is dropped.
            ids = assetIds.Where(id => !_running.ContainsKey(id) && !_claimed.Contains(id)).Distinct().ToArray();
            foreach (var entry in _queue.Entries.Where(e => ids.Contains(e.AssetId)).ToList()) _queue.Remove(entry.ContentKey);
        }
        if (ids.Length == 0) return 0;
        await using var db = await _contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var rows = await db.MediaAssets.Where(a => ids.Contains(a.Id) && a.State == MediaAssetState.Queued).ToListAsync(cancellationToken).ConfigureAwait(false);
        foreach (var row in rows) await DropAsync(db, row, cancellationToken).ConfigureAwait(false);
        return rows.Count;
    }

    /// <summary>
    ///     Admin "Retry failed": every failed asset is queued again with its attempts reset and a new URL key to
    ///     come (its files went with the failure). Returns how many.
    /// </summary>
    /// <param name="cancellationToken"> Cancellation. </param>
    public async Task<int> RetryFailedAsync(CancellationToken cancellationToken)
    {
        if (!_active) return 0;
        await using var db = await _contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var count = await db.MediaAssets.Where(a => a.State == MediaAssetState.Failed)
                            .ExecuteUpdateAsync(set => set.SetProperty(a => a.State, MediaAssetState.Queued).SetProperty(a => a.Attempts, 0)
                                                          .SetProperty(a => a.RetryAt, (DateTime?)null).SetProperty(a => a.UrlKey, (string?)null)
                                                          .SetProperty(a => a.Error, (string?)null).SetProperty(a => a.Progress, 0).SetProperty(a => a.Bytes, 0L),
                                                cancellationToken).ConfigureAwait(false);
        lock (_gate)
        {
            foreach (var key in _known.Where(k => k.Value.State == MediaAssetState.Failed).Select(k => k.Key).ToList()) _known.Remove(key);
            _failures.Clear();
        }
        if (count == 0) return 0;
        _overflow = true;
        await TopUpAsync(db, cancellationToken).ConfigureAwait(false);
        return count;
    }

    /// <summary> Records a settled row and releases its waiters. </summary>
    private void Settle(MediaAsset row)
    {
        Remember(row);
        if (_waiters.Remove(row.ContentKey, out var waiter)) waiter.TrySetResult();
    }

    private void Forget(string contentKey)
    {
        _known.Remove(contentKey);
        if (_waiters.Remove(contentKey, out var waiter)) waiter.TrySetResult();
    }
}
