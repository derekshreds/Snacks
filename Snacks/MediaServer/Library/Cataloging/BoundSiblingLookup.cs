using Microsoft.EntityFrameworkCore;
using Snacks.MediaServer.Data;
using Snacks.MediaServer.Library.Classification;
using Snacks.MediaServer.Library.Identity;
using Snacks.MediaServer.Library.Scanning;

namespace Snacks.MediaServer.Library.Cataloging;

/// <summary>
///     <see cref="IBoundSiblingLookup"/> against <c>mediaserver.db</c> (contract in its XML docs): available
///     files of the library in the same title folder (movies: the movie folder or a sub-folder of it;
///     episodes: anywhere under the series folder) — or, without a title folder, in the same directory —
///     that are linked to a root carrying a TMDB id. A movie sibling must also classify to the asking file's
///     local root key (title + year, ignoring the stacked part): a folder named without a year may hold
///     "Title (1984)" and "Title (2021)", and lending the 1984 film's id to the 2021 file would make it a
///     version of the wrong film. Siblings that disagree yield nothing. One indexed range query
///     on <c>LibraryFiles.Directory</c>, run on the caller's context when it passes one, so a
///     sibling bound earlier in the same scan batch is visible.
/// </summary>
public sealed class BoundSiblingLookup : IBoundSiblingLookup
{
    private readonly IDbContextFactory<MediaServerDbContext> _contextFactory;

    /// <summary> Creates the lookup. </summary>
    public BoundSiblingLookup(IDbContextFactory<MediaServerDbContext> contextFactory)
    {
        ArgumentNullException.ThrowIfNull(contextFactory);
        _contextFactory = contextFactory;
    }

    /// <inheritdoc/>
    public async ValueTask<BoundSibling?> FindAsync(BoundSiblingQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (query.Db != null) return await FindAsync(query.Db, query, cancellationToken);
        await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken);
        return await FindAsync(db, query, cancellationToken);
    }

    private static async Task<BoundSibling?> FindAsync(MediaServerDbContext db, BoundSiblingQuery query, CancellationToken cancellationToken)
    {

        var folder    = query.ItemFolder ?? query.Directory;
        var separator = LibraryPaths.IsWindowsStyle(folder) ? '\\' : '/';
        var trimmed   = folder.TrimEnd('/', '\\');
        var low       = trimmed + separator;
        var high      = trimmed + (char)(separator + 1);
        var underFolder = query.ItemFolder != null;
        var libraryId = query.LibraryId;

        var rows = await (from file in db.LibraryFiles
                          join member in db.LibraryFileMembers on file.Id equals member.LibraryFileId
                          join link in db.CatalogItemFiles on file.Id equals link.LibraryFileId
                          join leaf in db.CatalogItems on link.CatalogItemId equals leaf.Id
                          where member.LibraryId == libraryId && file.MissingSince == null
                                && (file.Directory == trimmed || file.Directory == folder
                                    || underFolder && string.Compare(file.Directory, low) >= 0 && string.Compare(file.Directory, high) < 0)
                          orderby file.Id   // deterministic sample (and no EF row-limit-without-order warning)
                          select new { file.Path, leaf.Id, leaf.Type, leaf.GrandparentId })
                         .AsNoTracking().Take(200).ToListAsync(cancellationToken);
        if (rows.Count == 0) return null;

        var wantType = query.Kind == VideoItemKind.Movie ? CatalogItemType.Movie : CatalogItemType.Episode;
        var rootIds = rows.Where(r => r.Type == wantType)
                          .Select(r => (r.Path, RootId: wantType == CatalogItemType.Movie ? r.Id : r.GrandparentId ?? 0))
                          .Where(r => r.RootId != 0).ToList();
        if (rootIds.Count == 0) return null;

        var distinct = rootIds.Select(r => r.RootId).Distinct().ToList();
        var roots = await db.CatalogItems.AsNoTracking().Where(i => distinct.Contains(i.Id) && i.TmdbId != null)
                            .Select(i => new { i.Id, i.TmdbId, i.ImdbId, i.IdentityKey }).ToListAsync(cancellationToken);
        if (roots.Count == 0) return null;

        IReadOnlyList<string>? libraryRoots = null;
        var candidates = new List<(int RootId, int TmdbId, string? ImdbId, string Path)>();
        foreach (var (path, rootId) in rootIds)
        {
            var root = roots.FirstOrDefault(r => r.Id == rootId);
            if (root == null) continue;
            // Movies (with or without a title folder) and loose episodes: only a sibling that classifies to the
            // same local root. Episodes under a series folder share it by construction (the key is the folder's).
            if (!underFolder || query.Kind == VideoItemKind.Movie)
            {
                libraryRoots ??= LibraryFolders.Parse(await db.Libraries.AsNoTracking().Where(l => l.Id == libraryId)
                                                              .Select(l => l.FoldersJson).FirstOrDefaultAsync(cancellationToken));
                var sibling = VideoPathClassifier.Classify(path, libraryRoots);
                // Other stacked parts of the same title share the TMDB id: compare keys without ":part:{n}".
                if (WithoutPart(sibling.LocalRootKey) != WithoutPart(query.LocalRootKey))
                    continue;
            }
            candidates.Add((root.Id, root.TmdbId!.Value, root.ImdbId, path));
        }

        var tmdbIds = candidates.Select(c => c.TmdbId).Distinct().ToList();
        if (tmdbIds.Count != 1) return null;
        var best = candidates[0];
        return new BoundSibling(best.RootId, best.TmdbId, best.ImdbId, best.Path);
    }

    private static string WithoutPart(string key)
    {
        var index = key.IndexOf(":part:", StringComparison.Ordinal);
        return index < 0 ? key : key[..index];
    }
}
