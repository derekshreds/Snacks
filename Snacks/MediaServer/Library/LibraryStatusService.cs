using System.Collections.Concurrent;

namespace Snacks.MediaServer.Library;

/// <summary> What a library is doing right now. </summary>
public enum LibraryActivity
{
    /// <summary> Nothing running. </summary>
    Idle,

    /// <summary> Phase 1: enumerating folders and writing transitions. </summary>
    Scanning,

    /// <summary> Phase 2: files of the library are waiting for (or in) ffprobe. </summary>
    Probing,

    /// <summary> Provider matching (set by the catalog matcher). </summary>
    Matching,
}

/// <summary> Counters of the current (or last) scan of a library. </summary>
public sealed record LibraryScanCounts
{
    /// <summary> Media files seen on disk. </summary>
    public int FilesSeen { get; init; }

    /// <summary> New files indexed. </summary>
    public int FilesAdded { get; init; }

    /// <summary> Files whose content changed (re-probe queued). </summary>
    public int FilesChanged { get; init; }

    /// <summary> Files marked missing. </summary>
    public int FilesMissing { get; init; }

    /// <summary> Missing files that came back. </summary>
    public int FilesReturned { get; init; }

    /// <summary> Files rebound in place (moves/renames). </summary>
    public int FilesRebound { get; init; }

    /// <summary> Files deferred because they were still being written. </summary>
    public int FilesDeferred { get; init; }

    /// <summary> Files purged after the grace period. </summary>
    public int FilesPurged { get; init; }

    /// <summary> Catalog items purged. </summary>
    public int ItemsPurged { get; init; }
}

/// <summary> Snapshot of one library's activity (admin page, <c>/libraries</c>, events). </summary>
public sealed record LibraryStatus
{
    /// <summary> Library id. </summary>
    public required int LibraryId { get; init; }

    /// <summary> Current activity. </summary>
    public LibraryActivity State { get; init; }

    /// <summary> UTC start of the running activity (or of the last scan when idle). </summary>
    public DateTime? StartedAt { get; init; }

    /// <summary> UTC completion of the last scan. </summary>
    public DateTime? CompletedAt { get; init; }

    /// <summary> Folder of the running (or last) scan when it was a targeted rescan; <see langword="null"/> for a full scan. </summary>
    public string? Folder { get; init; }

    /// <summary> Counters of the running or last scan. </summary>
    public LibraryScanCounts Counts { get; init; } = new();

    /// <summary> Files waiting for their first probe. </summary>
    public int ProbePending { get; init; }

    /// <summary> Root items (movies, shows, artists, albums) available in the library — API <c>itemsFound</c>. </summary>
    public int ItemsFound { get; init; }

    /// <summary> Of those, items with provider metadata — API <c>itemsMatched</c> (the catalog matcher maintains matching). </summary>
    public int ItemsMatched { get; init; }

    /// <summary> Last scan error. </summary>
    public string? LastError { get; init; }

    /// <summary> Warnings of the last scan (missing guard, unreachable roots, unreadable folders). </summary>
    public IReadOnlyList<string> Warnings { get; init; } = [];
}

/// <summary>
///     In-memory activity per library (<c>idle|scanning|probing|matching</c>, counters, start time, last
///     error/warnings). The scanner and probe worker write it; the catalog matcher calls <see cref="SetMatching"/>;
///     the library admin API, the player API's <c>/libraries</c> and its event hub read it through
///     <see cref="MediaLibraryService.GetStatusAsync"/> (which adds the database counts).
///     <see cref="Changed"/> fires on every transition (subscribers must not block).
/// </summary>
public sealed class LibraryStatusService
{
    private readonly ConcurrentDictionary<int, Entry> _entries = new();

    /// <summary> Raised with the library id after any status change. </summary>
    public event Action<int>? Changed;

    /// <summary>
    ///     Raised with the library id when a deleted library is forgotten (<see cref="Remove"/>), after
    ///     <see cref="Changed"/>. The player API's catalog revision listens to it: deleting the last library publishes no
    ///     <c>LibraryChange</c>, yet its items' availability changed.
    /// </summary>
    public event Action<int>? LibraryRemoved;

    /// <summary> The in-memory part of a library's status. </summary>
    public LibraryStatus Get(int libraryId)
    {
        var entry = _entries.GetOrAdd(libraryId, _ => new Entry());
        lock (entry)
        {
            return new LibraryStatus
            {
                LibraryId   = libraryId,
                State       = entry.Scanning ? LibraryActivity.Scanning
                            : entry.Probing ? LibraryActivity.Probing
                            : entry.Matching ? LibraryActivity.Matching
                            : LibraryActivity.Idle,
                StartedAt   = entry.Scanning ? entry.ScanStartedAt : entry.Probing ? entry.ProbeStartedAt : entry.Matching ? entry.MatchStartedAt : entry.ScanStartedAt,
                CompletedAt = entry.ScanCompletedAt,
                Folder      = entry.ScanFolder,
                Counts      = entry.Counts,
                LastError   = entry.LastError,
                Warnings    = entry.Warnings,
            };
        }
    }

    /// <summary> Marks a scan as started (counters reset). </summary>
    /// <param name="libraryId"> The library. </param>
    /// <param name="startedAt"> UTC start. </param>
    /// <param name="folder"> The folder of a targeted rescan; <see langword="null"/> for a full scan. </param>
    public void ScanStarted(int libraryId, DateTime startedAt, string? folder = null)
        => Update(libraryId, e =>
        {
            e.Scanning      = true;
            e.ScanStartedAt = startedAt;
            e.ScanFolder    = folder;
            e.Counts        = new LibraryScanCounts();
            e.LastError     = null;
        });

    /// <summary> Publishes running counters. </summary>
    public void ScanProgress(int libraryId, LibraryScanCounts counts) => Update(libraryId, e => e.Counts = counts);

    /// <summary> Marks a scan as finished. </summary>
    public void ScanFinished(int libraryId, DateTime completedAt, LibraryScanCounts counts, IReadOnlyList<string> warnings, string? error)
        => Update(libraryId, e =>
        {
            e.Scanning = false;
            e.ScanCompletedAt = completedAt;
            e.Counts = counts;
            e.Warnings = warnings;
            e.LastError = error;
        });

    /// <summary> Sets or clears the probing flag (phase 2 has pending files). </summary>
    public void SetProbing(int libraryId, bool probing, DateTime now)
        => Update(libraryId, e =>
        {
            if (probing && !e.Probing) e.ProbeStartedAt = now;
            e.Probing = probing;
        });

    /// <summary> Sets or clears the matching flag (the catalog matcher). </summary>
    public void SetMatching(int libraryId, bool matching, DateTime now)
        => Update(libraryId, e =>
        {
            if (matching && !e.Matching) e.MatchStartedAt = now;
            e.Matching = matching;
        });

    /// <summary> Forgets a deleted library. </summary>
    public void Remove(int libraryId)
    {
        _entries.TryRemove(libraryId, out _);
        RaiseChanged(libraryId);
        var handlers = LibraryRemoved;
        if (handlers == null) return;
        foreach (var handler in handlers.GetInvocationList().Cast<Action<int>>())
        {
            try { handler(libraryId); }
            catch (Exception ex) { Log.Warning(ex, "Media server: a library-removed subscriber threw"); }
        }
    }

    private void Update(int libraryId, Action<Entry> change)
    {
        var entry = _entries.GetOrAdd(libraryId, _ => new Entry());
        lock (entry) change(entry);
        RaiseChanged(libraryId);
    }

    private void RaiseChanged(int libraryId)
    {
        var handlers = Changed;
        if (handlers == null) return;
        foreach (var handler in handlers.GetInvocationList().Cast<Action<int>>())
        {
            try { handler(libraryId); }
            catch (Exception ex) { Log.Warning(ex, "Media server: a library-status subscriber threw"); }
        }
    }

    private sealed class Entry
    {
        public bool Scanning;
        public bool Probing;
        public bool Matching;
        public DateTime? ScanStartedAt;
        public DateTime? ScanCompletedAt;
        public string? ScanFolder;
        public DateTime? ProbeStartedAt;
        public DateTime? MatchStartedAt;
        public LibraryScanCounts Counts = new();
        public string? LastError;
        public IReadOnlyList<string> Warnings = [];
    }
}
