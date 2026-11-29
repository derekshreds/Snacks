using Microsoft.EntityFrameworkCore;
using Snacks.MediaServer.Data;

namespace Snacks.MediaServer.Library.Cataloging;

/// <summary>
///     Maintains the denormalized catalog columns and <see cref="CatalogItemLibrary"/> rows
///     <b>incrementally</b>: callers pass the items a transition touched
///     (leaves whose files changed, containers whose children changed) and only those items and their
///     ancestors are recomputed, each level from the level below. <see cref="RecomputeAllAsync"/> runs
///     the very same per-level logic over the whole catalog (repair/maintenance, and the oracle the
///     tests compare the incremental path against).
///     <list type="bullet">
///         <item><b>Leaf</b> (movie, episode, track): a linked file is <i>available</i> when
///         <c>MissingSince</c> is null and it has a library membership. <c>IsAvailable</c> = any
///         available file; <c>LeafCount</c> = 1/0; <c>AddedAt</c> = MIN of all linked files'
///         <c>AddedAt</c> (kept when no file is linked); <c>LastLeafAddedAt</c> = <c>AddedAt</c> when
///         available; <c>DefaultFileId</c> = <see cref="VersionPreference.ChooseDefault"/>;
///         <c>DurationSeconds</c>/<c>BadgesMask</c> from the default, else the best linked file;
///         libraries = libraries of the available files.</item>
///         <item><b>Container</b> (season, album, show, artist): <c>IsAvailable</c> = any child;
///         <c>LeafCount</c> = Σ children; <c>LastLeafAddedAt</c> = MAX children; <c>AddedAt</c> = MIN
///         children (kept when childless); libraries = ∪ children.</item>
///     </list>
///     Writes only values that differ (zero writes when nothing changed). Must run inside the caller's
///     unit of work; it saves between levels.
/// </summary>
public static class CatalogRollups
{
    private const int Chunk = 500;

    /// <summary> Leaf types (files link to these). </summary>
    public static bool IsLeaf(CatalogItemType type) => type is CatalogItemType.Movie or CatalogItemType.Episode or CatalogItemType.Track;

    private static bool IsMid(CatalogItemType type) => type is CatalogItemType.Season or CatalogItemType.Album;

    /// <summary>
    ///     Recomputes <paramref name="itemIds"/> (any types) and every ancestor of them. Pending changes
    ///     in <paramref name="db"/> are saved first.
    /// </summary>
    /// <param name="db"> The unit-of-work context. </param>
    /// <param name="itemIds"> Touched items. </param>
    /// <param name="now"> Timestamp for <c>UpdatedAt</c>. </param>
    /// <param name="changedItems"> Receives the ids of items whose row or libraries changed. </param>
    /// <param name="cancellationToken"> Cancels the work. </param>
    /// <returns> Number of row changes written. </returns>
    public static Task<int> RefreshAsync(MediaServerDbContext db, IEnumerable<int> itemIds, DateTime now,
                                         ISet<int>? changedItems, CancellationToken cancellationToken)
        => RefreshAsync(db, itemIds, now, changedItems, null, cancellationToken);

    /// <summary>
    ///     <see cref="RefreshAsync(MediaServerDbContext, IEnumerable{int}, DateTime, ISet{int}, CancellationToken)"/>,
    ///     also reporting every library whose <see cref="CatalogItemLibrary"/> rows were added or removed. The
    ///     removed rows are gone afterwards, so a caller cannot derive "the libraries an item just left" later
    ///     (with overlapping libraries, the other library's revision must bump too).
    /// </summary>
    /// <param name="db"> The unit-of-work context. </param>
    /// <param name="itemIds"> Touched items. </param>
    /// <param name="now"> Timestamp for <c>UpdatedAt</c>. </param>
    /// <param name="changedItems"> Receives the ids of items whose row or libraries changed. </param>
    /// <param name="changedLibraries"> Receives the ids of libraries that gained or lost an item. </param>
    /// <param name="cancellationToken"> Cancels the work. </param>
    /// <returns> Number of row changes written. </returns>
    public static async Task<int> RefreshAsync(MediaServerDbContext db, IEnumerable<int> itemIds, DateTime now,
                                               ISet<int>? changedItems, ISet<int>? changedLibraries, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(db);
        var sink = new ChangeSink(changedItems, changedLibraries);
        await db.SaveChangesAsync(cancellationToken);

        var ids = itemIds.Distinct().ToList();
        if (ids.Count == 0) return 0;

        var shapes = await LoadShapesAsync(db, ids, cancellationToken);
        var leaves = shapes.Where(s => IsLeaf(s.Type)).Select(s => s.Id).ToList();
        var mids   = shapes.Where(s => IsMid(s.Type)).Select(s => s.Id).ToHashSet();
        var tops   = shapes.Where(s => !IsLeaf(s.Type) && !IsMid(s.Type)).Select(s => s.Id).ToHashSet();

        var changes = await RecomputeLeavesAsync(db, leaves, now, sink, cancellationToken);

        foreach (var parent in shapes.Where(s => IsLeaf(s.Type) && s.ParentId != null).Select(s => s.ParentId!.Value))
            mids.Add(parent);
        var midShapes = await LoadShapesAsync(db, mids, cancellationToken);
        // A leaf's parent is a mid-level container except for movies (none); keep it robust anyway.
        foreach (var shape in midShapes.Where(s => !IsMid(s.Type))) { mids.Remove(shape.Id); tops.Add(shape.Id); }
        changes += await RecomputeContainersAsync(db, mids.ToList(), now, sink, cancellationToken);

        foreach (var parent in midShapes.Where(s => IsMid(s.Type) && s.ParentId != null).Select(s => s.ParentId!.Value))
            tops.Add(parent);
        changes += await RecomputeContainersAsync(db, tops.ToList(), now, sink, cancellationToken);
        return changes;
    }

    /// <summary>
    ///     Recomputes every item bottom-up with the same rules as <see cref="RefreshAsync"/>. Returns the
    ///     number of row changes: 0 means the incremental maintenance was exact.
    /// </summary>
    /// <param name="db"> A context (the caller owns the transaction, if any). </param>
    /// <param name="now"> Timestamp for <c>UpdatedAt</c>. </param>
    /// <param name="cancellationToken"> Cancels the work. </param>
    public static async Task<int> RecomputeAllAsync(MediaServerDbContext db, DateTime now, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(db);
        await db.SaveChangesAsync(cancellationToken);
        var all = await db.CatalogItems.AsNoTracking().Select(i => new { i.Id, i.Type }).ToListAsync(cancellationToken);
        var changes = await RecomputeLeavesAsync(db, all.Where(i => IsLeaf(i.Type)).Select(i => i.Id).ToList(), now, ChangeSink.None, cancellationToken);
        changes += await RecomputeContainersAsync(db, all.Where(i => IsMid(i.Type)).Select(i => i.Id).ToList(), now, ChangeSink.None, cancellationToken);
        changes += await RecomputeContainersAsync(db, all.Where(i => !IsLeaf(i.Type) && !IsMid(i.Type)).Select(i => i.Id).ToList(), now, ChangeSink.None, cancellationToken);
        return changes;
    }

    /******************************************************************
     *  Leaves
     ******************************************************************/

    private static async Task<int> RecomputeLeavesAsync(MediaServerDbContext db, List<int> leafIds, DateTime now,
                                                        ChangeSink sink, CancellationToken cancellationToken)
    {
        var changes = 0;
        foreach (var chunk in leafIds.Chunk(Chunk))
        {
            var items = await db.CatalogItems.Where(i => chunk.Contains(i.Id)).ToListAsync(cancellationToken);
            var files = await (from link in db.CatalogItemFiles
                               join file in db.LibraryFiles on link.LibraryFileId equals file.Id
                               where chunk.Contains(link.CatalogItemId)
                               select new LinkedFile(link.CatalogItemId, file.Id, file.MissingSince, file.AddedAt, file.Width, file.Height,
                                                     file.HdrFormat, file.Bitrate, file.IsStackedPart, file.DurationSeconds, file.AudioStreamsJson))
                              .AsNoTracking().ToListAsync(cancellationToken);
            var fileIds = files.Select(f => f.FileId).Distinct().ToList();
            var memberships = new List<LibraryFileMember>();
            foreach (var fileChunk in fileIds.Chunk(Chunk))
                memberships.AddRange(await db.LibraryFileMembers.AsNoTracking().Where(m => fileChunk.Contains(m.LibraryFileId)).ToListAsync(cancellationToken));
            var librariesByFile = memberships.GroupBy(m => m.LibraryFileId).ToDictionary(g => g.Key, g => g.Select(m => m.LibraryId).ToList());
            var filesByItem = files.GroupBy(f => f.ItemId).ToDictionary(g => g.Key, g => g.ToList());
            var desiredLibraries = new Dictionary<int, HashSet<int>>();

            foreach (var item in items)
            {
                var linked = filesByItem.GetValueOrDefault(item.Id) ?? [];
                var versions = linked.Select(f => new VersionFacts(f.FileId, f.Width, f.Height, f.HdrFormat, f.Bitrate, f.IsStackedPart,
                                                                   f.MissingSince == null && librariesByFile.ContainsKey(f.FileId))).ToList();
                var available = versions.Where(v => v.IsAvailable).ToList();
                var chosen    = VersionPreference.ChooseDefault(versions);
                var display   = chosen ?? versions.OrderBy(v => v, VersionPreference.BestFirst).FirstOrDefault();
                var displayFile = display == null ? null : linked.First(f => f.FileId == display.FileId);

                var addedAt   = linked.Count > 0 ? linked.Min(f => f.AddedAt) : item.AddedAt;
                var isAvail   = available.Count > 0;
                Set(item, isAvail, isAvail ? 1 : 0, isAvail ? addedAt : null, addedAt,
                    chosen?.FileId, displayFile?.DurationSeconds,
                    displayFile == null ? 0 : (int)VersionPreference.BadgesFor(displayFile.Width, displayFile.Height, displayFile.HdrFormat, displayFile.AudioStreamsJson));

                desiredLibraries[item.Id] = available.SelectMany(v => librariesByFile[v.FileId]).ToHashSet();
            }

            changes += await ApplyAsync(db, items, desiredLibraries, now, sink, cancellationToken);
        }
        return changes;
    }

    /******************************************************************
     *  Containers
     ******************************************************************/

    private static async Task<int> RecomputeContainersAsync(MediaServerDbContext db, List<int> containerIds, DateTime now,
                                                            ChangeSink sink, CancellationToken cancellationToken)
    {
        var changes = 0;
        foreach (var chunk in containerIds.Chunk(Chunk))
        {
            var items    = await db.CatalogItems.Where(i => chunk.Contains(i.Id)).ToListAsync(cancellationToken);
            var children = await db.CatalogItems.AsNoTracking()
                                   .Where(c => c.ParentId != null && chunk.Contains(c.ParentId.Value))
                                   .Select(c => new { ParentId = c.ParentId!.Value, c.IsAvailable, c.LeafCount, c.LastLeafAddedAt, c.AddedAt })
                                   .ToListAsync(cancellationToken);
            var childLibraries = await (from child in db.CatalogItems
                                        join cil in db.CatalogItemLibraries on child.Id equals cil.CatalogItemId
                                        where child.ParentId != null && chunk.Contains(child.ParentId.Value)
                                        select new { ParentId = child.ParentId!.Value, cil.LibraryId })
                                       .AsNoTracking().Distinct().ToListAsync(cancellationToken);
            var byParent = children.GroupBy(c => c.ParentId).ToDictionary(g => g.Key, g => g.ToList());
            var libsByParent = childLibraries.GroupBy(c => c.ParentId).ToDictionary(g => g.Key, g => g.Select(c => c.LibraryId).ToHashSet());
            var desiredLibraries = new Dictionary<int, HashSet<int>>();

            foreach (var item in items)
            {
                var kids = byParent.GetValueOrDefault(item.Id);
                if (kids == null || kids.Count == 0)
                {
                    Set(item, false, 0, null, item.AddedAt, null, item.DurationSeconds, item.BadgesMask);
                }
                else
                {
                    Set(item, kids.Any(k => k.IsAvailable), kids.Sum(k => k.LeafCount), kids.Max(k => k.LastLeafAddedAt),
                        kids.Min(k => k.AddedAt), null, item.DurationSeconds, item.BadgesMask);
                }
                desiredLibraries[item.Id] = libsByParent.GetValueOrDefault(item.Id) ?? [];
            }

            changes += await ApplyAsync(db, items, desiredLibraries, now, sink, cancellationToken);
        }
        return changes;
    }

    /******************************************************************
     *  Shared
     ******************************************************************/

    private static void Set(CatalogItem item, bool isAvailable, int leafCount, DateTime? lastLeafAddedAt, DateTime addedAt,
                            int? defaultFileId, double? durationSeconds, int badgesMask)
    {
        if (item.IsAvailable != isAvailable) item.IsAvailable = isAvailable;
        if (item.LeafCount != leafCount) item.LeafCount = leafCount;
        if (item.LastLeafAddedAt != lastLeafAddedAt) item.LastLeafAddedAt = lastLeafAddedAt;
        if (item.AddedAt != addedAt) item.AddedAt = addedAt;
        if (item.DefaultFileId != defaultFileId) item.DefaultFileId = defaultFileId;
        if (!Nullable.Equals(item.DurationSeconds, durationSeconds)) item.DurationSeconds = durationSeconds;
        if (item.BadgesMask != badgesMask) item.BadgesMask = badgesMask;
    }

    private static async Task<int> ApplyAsync(MediaServerDbContext db, List<CatalogItem> items, Dictionary<int, HashSet<int>> desired,
                                              DateTime now, ChangeSink sink, CancellationToken cancellationToken)
    {
        var ids = items.Select(i => i.Id).ToList();
        var existing = await db.CatalogItemLibraries.Where(l => ids.Contains(l.CatalogItemId)).ToListAsync(cancellationToken);
        var existingByItem = existing.GroupBy(l => l.CatalogItemId).ToDictionary(g => g.Key, g => g.ToList());
        var changes = 0;

        foreach (var item in items)
        {
            var itemChanged = false;
            var entry = db.Entry(item);
            entry.DetectChanges();
            if (entry.State == EntityState.Modified)
            {
                item.UpdatedAt = now;
                itemChanged = true;
                changes++;
            }

            var want = desired.GetValueOrDefault(item.Id) ?? [];
            var have = existingByItem.GetValueOrDefault(item.Id) ?? [];
            foreach (var row in have.Where(r => !want.Contains(r.LibraryId)))
            {
                db.CatalogItemLibraries.Remove(row);
                sink.Libraries?.Add(row.LibraryId);
                itemChanged = true;
                changes++;
            }
            foreach (var libraryId in want.Where(l => have.All(r => r.LibraryId != l)))
            {
                db.CatalogItemLibraries.Add(new CatalogItemLibrary { LibraryId = libraryId, CatalogItemId = item.Id });
                sink.Libraries?.Add(libraryId);
                itemChanged = true;
                changes++;
            }
            if (itemChanged) sink.Items?.Add(item.Id);
        }

        await db.SaveChangesAsync(cancellationToken);
        return changes;
    }

    private static async Task<List<ItemShape>> LoadShapesAsync(MediaServerDbContext db, IEnumerable<int> ids, CancellationToken cancellationToken)
    {
        var result = new List<ItemShape>();
        foreach (var chunk in ids.Distinct().Chunk(Chunk))
            result.AddRange(await db.CatalogItems.AsNoTracking().Where(i => chunk.Contains(i.Id))
                                    .Select(i => new ItemShape(i.Id, i.Type, i.ParentId)).ToListAsync(cancellationToken));
        return result;
    }

    private sealed record ItemShape(int Id, CatalogItemType Type, int? ParentId);

    /// <summary> Where a refresh reports what it changed (either set may be absent). </summary>
    private sealed record ChangeSink(ISet<int>? Items, ISet<int>? Libraries)
    {
        public static ChangeSink None { get; } = new(null, null);
    }

    private sealed record LinkedFile(int ItemId, int FileId, DateTime? MissingSince, DateTime AddedAt, int? Width, int? Height,
                                     HdrFormat HdrFormat, long? Bitrate, bool IsStackedPart, double? DurationSeconds, string? AudioStreamsJson);
}
