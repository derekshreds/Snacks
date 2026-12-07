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

// Part of MediaJobService: maintenance — served times, assets of changed or missing files, caps and eviction, and the sweep of files no asset names.
public sealed partial class MediaJobService
{
    /******************************************************************
     *  Maintenance
     ******************************************************************/

    private async Task MaintenanceLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            // Every interval, or earlier when a kind went past its hard cap (CheckHardCap).
            try { await _maintainSoon.WaitAsync(_options.MaintenanceInterval, cancellationToken).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
            try
            {
                await MaintainAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or IOException or Microsoft.Data.Sqlite.SqliteException or UnauthorizedAccessException)
            {
                _logger?.LogWarning(ex, "Media jobs: maintenance failed");
            }
        }
    }

    /// <summary>
    ///     Drops the assets the handlers no longer want (<see cref="IMediaJobMaintained.StaleAsync"/>; never one in
    ///     <paramref name="running"/>), up to 500 per handler and round, for at most <paramref name="rounds"/> rounds or until a round
    ///     finds none. Returns how many were dropped.
    /// </summary>
    private async Task<int> DropUnwantedAsync(MediaServerDbContext db, IReadOnlyCollection<int> running, int rounds, CancellationToken cancellationToken)
    {
        var dropped = 0;
        for (var round = 0; round < Math.Max(1, rounds); round++)
        {
            var thisRound = 0;
            foreach (var maintained in _handlers.Values.OfType<IMediaJobMaintained>())
            {
                var ids = (await maintained.StaleAsync(db, cancellationToken).ConfigureAwait(false)).Where(id => !running.Contains(id)).Distinct().Take(500).ToArray();
                if (ids.Length == 0) continue;
                foreach (var row in await db.MediaAssets.Where(a => ids.Contains(a.Id)).ToListAsync(cancellationToken).ConfigureAwait(false))
                {
                    await DropAsync(db, row, cancellationToken).ConfigureAwait(false);
                    thisRound++;
                }
            }
            dropped += thisRound;
            if (thisRound == 0) break;
        }
        return dropped;
    }

    /// <summary>
    ///     One maintenance pass (also callable by tests): served times are written, assets of versions that changed or went are
    ///     dropped (also of a file in no library any more, or missing for <see cref="MediaJobOptions.MissingGrace"/>),
    ///     each kind is kept within its cap (least recently used first; never one a live session uses or — up to
    ///     <see cref="MediaJobOptions.HardCapShare"/> of the cap — one used within <see cref="MediaJobOptions.ServedGrace"/>), the
    ///     ready bytes are re-read, the queue is topped up and — every <see cref="MediaJobOptions.SweepInterval"/> — files no asset
    ///     names are deleted.
    /// </summary>
    /// <param name="cancellationToken"> Cancellation. </param>
    internal async Task MaintainAsync(CancellationToken cancellationToken)
    {
        await using var db = await _contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);

        // ---- served times ----
        foreach (var (id, at) in _served.ToArray())
        {
            _served.TryRemove(new KeyValuePair<int, DateTime>(id, at));
            await db.MediaAssets.Where(a => a.Id == id && (a.LastServedAt == null || a.LastServedAt < at))
                    .ExecuteUpdateAsync(set => set.SetProperty(a => a.LastServedAt, at), cancellationToken).ConfigureAwait(false);
        }

        // ---- versions that changed (a rescan saw another size or mtime) or files that left the libraries ----
        // A file in no library (a deleted library) loses its assets at once; one missing from disk after a day (a short outage keeps
        // them; the scanner never marks files under an unreachable root missing). Both are made again on demand if the file returns.
        var running = RunningIds();
        var missingCutoff = Now - _options.MissingGrace;
        var stale = await (from a in db.MediaAssets
                           join f in db.LibraryFiles on a.LibraryFileId equals f.Id
                           where a.FileSize != f.Size || a.FileMtime != f.Mtime
                                 || (f.MissingSince != null && (f.MissingSince < missingCutoff || !db.LibraryFileMembers.Any(m => m.LibraryFileId == f.Id)))
                           select a).Take(500).ToListAsync(cancellationToken).ConfigureAwait(false);
        foreach (var row in stale.Where(r => !running.Contains(r.Id))) await DropAsync(db, row, cancellationToken).ConfigureAwait(false);

        // ---- assets another generator version made (never handed out again: their lookups name the version) ----
        var pinnedFiles = PinnedFiles().ToArray();
        foreach (var handler in _handlers.Values)
        {
            if (handler is not IMediaJobVersioned versioned) continue;
            var kind = handler.Kind;
            var current = versioned.GeneratorVersion;
            var old = await db.MediaAssets.Where(a => a.Kind == kind && a.GeneratorVersion != current && !pinnedFiles.Contains(a.LibraryFileId))
                              .OrderBy(a => a.Id).Take(500).ToListAsync(cancellationToken).ConfigureAwait(false);
            foreach (var row in old.Where(r => !running.Contains(r.Id))) await DropAsync(db, row, cancellationToken).ConfigureAwait(false);
        }

        // ---- assets their handler no longer wants (resume frames of a moved, watched or hidden position; previews the idle path
        //      queued for titles no Home list holds) ----
        await DropUnwantedAsync(db, running, rounds: 1, cancellationToken).ConfigureAwait(false);

        // ---- the handlers' own clean-up (pictures of dropped resume frames that were too young to delete) ----
        foreach (var housekeeping in _handlers.Values.OfType<IMediaJobHousekeeping>())
        {
            try { await housekeeping.HousekeepAsync(db, cancellationToken).ConfigureAwait(false); }
            catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or IOException or Microsoft.Data.Sqlite.SqliteException or UnauthorizedAccessException)
            {
                _logger?.LogDebug(ex, "Media jobs: a handler's clean-up failed");
            }
        }

        // ---- caps ----
        var settings = _settings.Current;
        foreach (var handler in _handlers.Values)
        {
            var cap = CapOf(handler, settings);
            if (cap <= 0) continue;
            await EvictAsync(db, handler, cap, cancellationToken).ConfigureAwait(false);
        }

        await LoadReadyBytesAsync(db, cancellationToken).ConfigureAwait(false);
        await TopUpAsync(db, cancellationToken).ConfigureAwait(false);
        if (Now - _lastSweepAt >= _options.SweepInterval) await SweepAsync(db, cancellationToken).ConfigureAwait(false);
        _lastMaintenanceAt = Now;
    }

    private static long CapOf(IMediaJobHandler handler, MediaServerSettings settings)
        => handler is IMediaJobCapped capped ? capped.CapBytes(settings) : 0;

    private HashSet<int> RunningIds()
    {
        lock (_gate) return [.. _running.Keys];
    }

    /// <summary> Files that live sessions read: their assets are never evicted. </summary>
    private HashSet<int> PinnedFiles()
    {
        if (_options.PinnedFilesOverride is { } over) return [.. over()];
        var pinned = new HashSet<int>();
        if (_sessions == null) return pinned;
        foreach (var session in _sessions.All())
        {
            pinned.Add(session.Playback.File.Id);
            foreach (var retired in _sessions.RetiredOf(session)) pinned.Add(retired.File.Id);
        }
        return pinned;
    }

    private async Task EvictAsync(MediaServerDbContext db, IMediaJobHandler handler, long cap, CancellationToken cancellationToken)
    {
        var kind  = handler.Kind;
        var total = await db.MediaAssets.Where(a => a.Kind == kind && a.State == MediaAssetState.Ready).SumAsync(a => a.Bytes, cancellationToken).ConfigureAwait(false);
        if (total <= cap) return;
        var target = (long)(cap * 0.9);
        var pinned = PinnedFiles().ToArray();
        var fresh  = Now - _options.ServedGrace;
        var candidates = await db.MediaAssets.Where(a => a.Kind == kind && a.State == MediaAssetState.Ready && !pinned.Contains(a.LibraryFileId)
                                                         && (a.LastServedAt ?? a.ReadyAt ?? a.RequestedAt) < fresh)
                                 .OrderBy(a => a.LastServedAt ?? a.ReadyAt ?? a.RequestedAt).ThenBy(a => a.Id)
                                 .Take(500).ToListAsync(cancellationToken).ConfigureAwait(false);
        foreach (var row in candidates)
        {
            if (total <= target) break;
            if (_served.ContainsKey(row.Id)) continue;
            total -= row.Bytes;
            await DropAsync(db, row, cancellationToken).ConfigureAwait(false);
            Interlocked.Increment(ref _evicted);
        }

        // The grace never lets a kind grow without bound (a client that keeps touching new assets): above the hard
        // share the least recently used go down to the cap whatever their age — never one a live session reads.
        if (total <= cap * Math.Max(1, _options.HardCapShare)) return;
        var recent = await db.MediaAssets.Where(a => a.Kind == kind && a.State == MediaAssetState.Ready && !pinned.Contains(a.LibraryFileId))
                             .OrderBy(a => a.LastServedAt ?? a.ReadyAt ?? a.RequestedAt).ThenBy(a => a.Id)
                             .Take(500).ToListAsync(cancellationToken).ConfigureAwait(false);
        foreach (var row in recent)
        {
            if (total <= cap) break;
            total -= row.Bytes;
            await DropAsync(db, row, cancellationToken).ConfigureAwait(false);
            Interlocked.Increment(ref _evicted);
        }
    }

    private async Task SweepAsync(MediaServerDbContext db, CancellationToken cancellationToken)
    {
        foreach (var handler in _handlers.Values)
        {
            var kind = handler.Kind;
            var assets = await db.MediaAssets.AsNoTracking().Where(a => a.Kind == kind && a.UrlKey != null).ToListAsync(cancellationToken).ConfigureAwait(false);
            var deleted = handler.Sweep(assets);
            if (deleted > 0) _logger?.LogInformation("Media jobs: removed {Count} {Kind} files no asset names", deleted, Wire(kind));
        }
        _lastSweepAt = Now;
    }

    private static void TryDeleteDirectory(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* best effort; swept at the next start */ }
    }
}
