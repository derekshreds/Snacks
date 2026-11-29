using Microsoft.EntityFrameworkCore;
using Snacks.MediaServer.Data;

namespace Snacks.MediaServer.Library.Cataloging;

/// <summary> What one purge removed. </summary>
/// <param name="Files"> Files deleted. </param>
/// <param name="Items"> Catalog items deleted. </param>
public sealed record PurgeResult(int Files, int Items);

/// <summary>
///     Purge: files missing — or without any library membership — for longer
///     than the grace period are deleted (links cascade; <c>DefaultFileId</c>, <c>LastFileId</c> and history
///     file pointers are set null); then catalog items are deleted <b>bottom-up</b> when they and their
///     descendants have no linked file, no <c>UserItemState</c>, no <c>PlaybackHistory</c>, and (artists) no
///     <c>TrackArtist</c> credit. Aliases pointing at a purged item are removed first (the alias FK is
///     Restrict). Purge never deletes a row that holds user state, so it can never reduce the number of
///     <c>UserItemState</c> rows.
/// </summary>
public static class LibraryPurger
{
    /// <summary> Runs a purge inside <paramref name="session"/>. </summary>
    /// <param name="session"> The unit of work (transaction open). </param>
    /// <param name="libraryId"> Limit file purge to this library's members (plus membership-less files); <see langword="null"/> = all. </param>
    /// <param name="cutoff"> Files missing since before this UTC time are purged. </param>
    /// <param name="cancellationToken"> Cancels the work. </param>
    public static async Task<PurgeResult> PurgeAsync(CatalogWriteSession session, int? libraryId, DateTime cutoff, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);
        var db = session.Db;
        await db.SaveChangesAsync(cancellationToken);

        // 1. Files past the grace period.
        var expired = db.LibraryFiles.Where(f => f.MissingSince != null && f.MissingSince < cutoff);
        if (libraryId != null)
        {
            var id = libraryId.Value;
            expired = expired.Where(f => db.LibraryFileMembers.Any(m => m.LibraryFileId == f.Id && m.LibraryId == id)
                                         || !db.LibraryFileMembers.Any(m => m.LibraryFileId == f.Id));
        }
        var fileIds = await expired.Select(f => f.Id).ToListAsync(cancellationToken);
        var files = 0;
        foreach (var chunk in fileIds.Chunk(500))
        {
            var items = await db.CatalogItemFiles.AsNoTracking().Where(l => chunk.Contains(l.LibraryFileId))
                                .Select(l => l.CatalogItemId).Distinct().ToListAsync(cancellationToken);
            foreach (var item in items) session.Dirty.Add(item);
            files += await db.LibraryFiles.Where(f => chunk.Contains(f.Id)).ExecuteDeleteAsync(cancellationToken);
        }
        if (files > 0)
            await session.CommitAsync(cancellationToken);   // rollups after the links disappeared

        // 2. Items with nothing left, bottom-up (leaves → seasons/albums → shows/artists).
        var purged = 0;
        for (var level = 0; level < 4; level++)
        {
            var candidates = await db.CatalogItems.AsNoTracking()
                .Where(i => !db.CatalogItems.Any(c => c.ParentId == i.Id)
                            && !db.CatalogItems.Any(c => c.GrandparentId == i.Id)
                            && !db.CatalogItemFiles.Any(l => l.CatalogItemId == i.Id)
                            && !db.UserItemStates.Any(s => s.CatalogItemId == i.Id)
                            && !db.PlaybackHistory.Any(h => h.CatalogItemId == i.Id)
                            && !db.TrackArtists.Any(t => t.ArtistId == i.Id))
                .Select(i => new { i.Id, i.ParentId }).ToListAsync(cancellationToken);
            if (candidates.Count == 0) break;
            foreach (var chunk in candidates.Chunk(500))
            {
                var ids = chunk.Select(c => c.Id).ToList();
                await db.CatalogItemAliases.Where(a => ids.Contains(a.NewId)).ExecuteDeleteAsync(cancellationToken);
                await db.CatalogItems.Where(i => i.DefaultFileId != null && ids.Contains(i.Id)).ExecuteUpdateAsync(
                    u => u.SetProperty(i => i.DefaultFileId, (int?)null), cancellationToken);
                purged += await db.CatalogItems.Where(i => ids.Contains(i.Id)).ExecuteDeleteAsync(cancellationToken);
                foreach (var parent in chunk.Where(c => c.ParentId != null)) session.Dirty.Add(parent.ParentId!.Value);
                foreach (var id in ids) session.Dirty.Remove(id);
            }
        }
        if (purged > 0) session.InvalidateCaches();
        return new PurgeResult(files, purged);
    }
}
