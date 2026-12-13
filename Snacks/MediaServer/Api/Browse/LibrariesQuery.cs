using Microsoft.EntityFrameworkCore;
using Snacks.MediaServer.Accounts;
using Snacks.MediaServer.Data;
using Snacks.MediaServer.Library;

namespace Snacks.MediaServer.Api.Browse;

/// <summary>
///     <c>GET /libraries</c> and the library-access check of <c>libraryId</c> filters. Only libraries the
///     profile may access are listed; <c>itemCounts</c> and the scan's <c>itemsFound</c>/<c>itemsMatched</c> count the
///     titles the profile may see (one grouped query for every library), and the scan <c>state</c>/<c>startedAt</c> come
///     from the in-memory library status — no per-library round trips.
/// </summary>
public static class LibrariesQuery
{
    /// <summary> Whether <paramref name="libraryId"/> exists and the profile may access it (else the route answers 404). </summary>
    /// <param name="db"> The context. </param>
    /// <param name="principal"> The profile. </param>
    /// <param name="libraryId"> The requested library. </param>
    /// <param name="cancellationToken"> Cancellation. </param>
    public static async Task<bool> IsAccessibleAsync(MediaServerDbContext db, PlayerPrincipal principal, int libraryId, CancellationToken cancellationToken)
    {
        var policy = principal.Policy;
        if (policy == null) return false;
        if (!policy.AllLibraries && !policy.LibraryIds.Contains(libraryId)) return false;
        return await db.Libraries.AsNoTracking().AnyAsync(l => l.Id == libraryId, cancellationToken);
    }

    /// <summary> The profile's libraries with visible counts and scan status. </summary>
    /// <param name="db"> The context. </param>
    /// <param name="principal"> The profile. </param>
    /// <param name="status"> In-memory scan status. </param>
    /// <param name="cancellationToken"> Cancellation. </param>
    public static async Task<ItemsView<PlayerLibraryView>> ListAsync(MediaServerDbContext db, PlayerPrincipal principal, LibraryStatusService status,
                                                                     CancellationToken cancellationToken)
    {
        var policy = principal.Policy;
        if (policy == null) return new ItemsView<PlayerLibraryView>([]);
        var allowed   = policy.LibraryIds.ToArray();
        var libraries = await db.Libraries.AsNoTracking()
            .Where(l => policy.AllLibraries || allowed.Contains(l.Id))
            .OrderBy(l => l.Name).ThenBy(l => l.Id)
            .Select(l => new { l.Id, l.Name, l.Kind }).ToListAsync(cancellationToken);
        if (libraries.Count == 0) return new ItemsView<PlayerLibraryView>([]);

        var ids    = libraries.Select(l => l.Id).ToArray();
        var albums = PlayerPolicy.Items(db, principal).Where(item => item.Type == CatalogItemType.Album);
        var counts = await (from member in db.CatalogItemLibraries.AsNoTracking()
                            where ids.Contains(member.LibraryId)
                            join item in PlayerPolicy.Items(db, principal) on member.CatalogItemId equals item.Id
                            where item.Type == CatalogItemType.Movie || item.Type == CatalogItemType.Show
                                  || item.Type == CatalogItemType.Album
                                  || (item.Type == CatalogItemType.Artist && albums.Any(a => a.ParentId == item.Id
                                      && db.CatalogItemLibraries.Any(m => m.CatalogItemId == a.Id && m.LibraryId == member.LibraryId)))
                            group item by new { member.LibraryId, item.Type } into g
                            select new
                            {
                                g.Key.LibraryId,
                                g.Key.Type,
                                Count   = g.Count(),
                                Matched = g.Sum(i => i.MatchState == MatchState.Matched || i.MatchState == MatchState.Manual ? 1 : 0),
                            }).ToListAsync(cancellationToken);

        var views = libraries.Select(library =>
        {
            int Count(CatalogItemType type) => counts.Where(c => c.LibraryId == library.Id && c.Type == type).Sum(c => c.Count);
            var roots   = counts.Where(c => c.LibraryId == library.Id && c.Type != CatalogItemType.Artist).ToList();
            var current = status.Get(library.Id);
            return new PlayerLibraryView(
                library.Id,
                library.Name,
                library.Kind == LibraryKind.Music ? "music" : "video",
                new LibraryItemCountsView(Count(CatalogItemType.Movie), Count(CatalogItemType.Show), Count(CatalogItemType.Album), Count(CatalogItemType.Artist)),
                new LibraryScanView(current.State.ToString().ToLowerInvariant(), roots.Sum(c => c.Count), roots.Sum(c => c.Matched),
                                    current.StartedAt is { } started ? DateTime.SpecifyKind(started, DateTimeKind.Utc) : null));
        }).ToList();
        return new ItemsView<PlayerLibraryView>(views);
    }
}
