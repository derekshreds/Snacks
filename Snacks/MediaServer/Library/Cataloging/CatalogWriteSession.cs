using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Snacks.MediaServer.Data;

namespace Snacks.MediaServer.Library.Cataloging;

/// <summary>
///     One unit of catalog work: a context, the current time, the items whose denormalized columns
///     must be refreshed (<see cref="Dirty"/>) and the libraries whose <c>Revision</c> must be bumped.
///     Created per batch by the scanner, the event handler and the identity service; always used under
///     <see cref="LibraryMutationGate"/>.
/// </summary>
public sealed class CatalogWriteSession
{
    private readonly Dictionary<string, CatalogItem> _roots = new(StringComparer.Ordinal);

    /// <summary> Creates a session over <paramref name="db"/>. </summary>
    /// <param name="db"> The unit-of-work context. </param>
    /// <param name="now"> UTC time stamped on created/updated rows. </param>
    public CatalogWriteSession(MediaServerDbContext db, DateTime now)
    {
        ArgumentNullException.ThrowIfNull(db);
        Db  = db;
        Now = now;
    }

    /// <summary> The context. </summary>
    public MediaServerDbContext Db { get; }

    /// <summary> UTC time of this unit of work. </summary>
    public DateTime Now { get; }

    /// <summary> Items (any level) whose rollups must be refreshed before commit. </summary>
    public HashSet<int> Dirty { get; } = new();

    /// <summary> Libraries whose content changed in this unit (revision bump + notification). </summary>
    public HashSet<int> ChangedLibraries { get; } = new();

    /// <summary> Items whose rows changed (for <c>items.changed</c>). Filled by <see cref="CommitAsync"/>. </summary>
    public HashSet<int> ChangedItems { get; } = new();

    /// <summary> Cached root lookups by identity key (cleared by <see cref="InvalidateCaches"/>). </summary>
    internal Dictionary<string, CatalogItem> Roots => _roots;

    /// <summary> Identity keys known to have no root (negative cache; a create removes its key). </summary>
    internal HashSet<string> MissingRoots { get; } = new(StringComparer.Ordinal);

    /// <summary> Cached seasons by (show, season index). </summary>
    internal Dictionary<(int ShowId, int Index), CatalogItem> Seasons { get; } = new();

    /// <summary> Cached numbered episodes by (show, season, number). </summary>
    internal Dictionary<(int ShowId, int Season, int Number), CatalogItem> Episodes { get; } = new();

    /// <summary> Shows whose seasons and numbered episodes are all in <see cref="Seasons"/>/<see cref="Episodes"/> (created here, or preloaded). </summary>
    internal HashSet<int> ChildrenCached { get; } = new();

    /// <summary>
    ///     Files this unit inserted. No catalog link to them can exist before this unit adds one, so
    ///     <see cref="CatalogWriter.LinkAsync"/> skips its existence query for them and leaves the insert to the
    ///     unit's next write (it is flushed before any lookup that reads links).
    /// </summary>
    public HashSet<int> NewFileIds { get; } = new();

    /// <summary> Links to <see cref="NewFileIds"/> this unit added (saved or still pending). </summary>
    internal HashSet<(int ItemId, int FileId)> NewFileLinks { get; } = new();

    /// <summary> Whether a link to a new file may still be unsaved. </summary>
    internal bool HasUnsavedLinks { get; set; }

    /// <summary>
    ///     Forgets cached lookups (after raw-SQL merges re-shape the hierarchy). Detaches every tracked entity:
    ///     callers save pending changes first (the identity primitives and the purger do).
    /// </summary>
    public void InvalidateCaches()
    {
        _roots.Clear();
        MissingRoots.Clear();
        Seasons.Clear();
        Episodes.Clear();
        ChildrenCached.Clear();
        // A merge may have moved links to a "new" file onto another item: look links up again.
        NewFileIds.Clear();
        NewFileLinks.Clear();
        HasUnsavedLinks = false;
        Db.ChangeTracker.Clear();
    }

    /// <summary> Saves links to new files that are still pending (before a query that reads links). </summary>
    internal async Task FlushLinksAsync(CancellationToken cancellationToken)
    {
        if (!HasUnsavedLinks) return;
        await Db.SaveChangesAsync(cancellationToken);
        HasUnsavedLinks = false;
    }

    /// <summary>
    ///     Refreshes the rollups of <see cref="Dirty"/> (and their ancestors) and bumps the revision of
    ///     every library in <see cref="ChangedLibraries"/> (plus the libraries of changed items).
    ///     Does not commit the caller's transaction.
    /// </summary>
    /// <param name="cancellationToken"> Cancels the work. </param>
    /// <returns> The new revision per bumped library. </returns>
    public async Task<IReadOnlyDictionary<int, long>> CommitAsync(CancellationToken cancellationToken)
    {
        // Libraries that gained or lost an item are collected here: the rows of an item that just became
        // unavailable are deleted by the refresh, so they cannot be looked up below.
        await CatalogRollups.RefreshAsync(Db, Dirty, Now, ChangedItems, ChangedLibraries, cancellationToken);
        Dirty.Clear();

        if (ChangedItems.Count > 0)
        {
            var ids = ChangedItems.ToList();
            foreach (var chunk in ids.Chunk(500))
                foreach (var libraryId in await Db.CatalogItemLibraries.AsNoTracking().Where(l => chunk.Contains(l.CatalogItemId))
                                                   .Select(l => l.LibraryId).Distinct().ToListAsync(cancellationToken))
                    ChangedLibraries.Add(libraryId);
        }

        var revisions = new Dictionary<int, long>();
        foreach (var libraryId in ChangedLibraries)
        {
            await Db.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE \"Libraries\" SET \"Revision\" = \"Revision\" + 1 WHERE \"Id\" = {libraryId}", cancellationToken);
            var revision = await Db.Libraries.AsNoTracking().Where(l => l.Id == libraryId).Select(l => (long?)l.Revision).FirstOrDefaultAsync(cancellationToken);
            if (revision != null) revisions[libraryId] = revision.Value;
        }
        return revisions;
    }

    /// <summary> Whether <paramref name="ex"/> is a SQLite UNIQUE/PRIMARY KEY violation (the find-or-create race path). </summary>
    public static bool IsUniqueViolation(DbUpdateException ex)
        => ex.InnerException is SqliteException { SqliteErrorCode: 19 } sqlite
           && (sqlite.SqliteExtendedErrorCode == 2067 || sqlite.SqliteExtendedErrorCode == 1555);
}

/// <summary>
///     Serializes every structural write to the media library (scans' diff + apply, probe results,
///     transcoder events, targeted operations, merges/splits/re-keys, purge, library CRUD). Expensive
///     file-system and ffprobe work happens <b>outside</b> the gate; only database units hold it, and
///     each re-validates what it read before writing. SQLite has a single writer anyway, so one
///     process-wide gate costs no parallelism and rules out lost updates between writers.
/// </summary>
public sealed class LibraryMutationGate
{
    private readonly SemaphoreSlim _semaphore = new(1, 1);

    /// <summary> Whether some unit holds the gate right now (tests assert slow I/O never runs while it is held). </summary>
    internal bool IsHeld => _semaphore.CurrentCount == 0;

    /// <summary> Waits for exclusive write access; dispose the result to release it. </summary>
    /// <param name="cancellationToken"> Cancels the wait. </param>
    public async Task<IDisposable> EnterAsync(CancellationToken cancellationToken)
    {
        await _semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
        return new Releaser(_semaphore);
    }

    private sealed class Releaser(SemaphoreSlim semaphore) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0) semaphore.Release();
        }
    }
}
