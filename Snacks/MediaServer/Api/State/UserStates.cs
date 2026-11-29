using Microsoft.EntityFrameworkCore;
using Snacks.MediaServer.Accounts;
using Snacks.MediaServer.Api.Browse;
using Snacks.MediaServer.Data;

namespace Snacks.MediaServer.Api.State;

/// <summary>
///     Reads the contract <c>userState</c> of a set of items for one profile in a bounded number of queries: the
///     profile's own <see cref="UserItemState"/> rows (one query) plus, per container kind present, one grouped query over
///     its visible, available leaves:
///     <list type="bullet">
///         <item><b>shows</b> — regular episodes (season ≥ 1): <c>leafCount</c>, <c>watchedLeafCount</c> (completed),
///               <c>newLeafCount</c> (not completed and added after the later of the show's <c>lastPlayedAt</c> and its
///               My List time; 0 when the profile never watched or listed it); <c>completed</c> = every leaf watched;</item>
///         <item><b>seasons</b> — the same over the season's own episodes (season 0 included for the Specials season),
///               with the show's watch/list time as the "new" reference;</item>
///         <item><b>albums</b> — tracks: <c>leafCount</c>, <c>watchedLeafCount</c> = played tracks, <c>playCount</c> = summed plays;</item>
///         <item><b>artists</b> — <c>playCount</c> = summed plays of the album artist's tracks;</item>
///         <item><b>leaves</b> — their own row (tracks never carry a position or completion).</item>
///     </list>
///     Containers' <c>lastPlayedAt</c> comes from their own row, which <see cref="UserStateService"/> keeps at the latest
///     play of any leaf below them.
/// </summary>
public static class UserStates
{
    /// <summary> The state of an item the profile never touched (containers with zero counts). </summary>
    /// <param name="type"> The item's type. </param>
    public static UserStateView Empty(CatalogItemType type) => type switch
    {
        CatalogItemType.Show or CatalogItemType.Season => new UserStateView { LeafCount = 0, WatchedLeafCount = 0, NewLeafCount = 0 },
        CatalogItemType.Album                          => new UserStateView { LeafCount = 0, WatchedLeafCount = 0 },
        _                                              => new UserStateView(),
    };

    /// <summary> The <c>userState</c> of each of <paramref name="items"/> (by id). </summary>
    /// <param name="db"> The context. </param>
    /// <param name="principal"> The profile. </param>
    /// <param name="items"> Item ids with their types. </param>
    /// <param name="cancellationToken"> Cancellation. </param>
    public static async Task<Dictionary<int, UserStateView>> ReadAsync(MediaServerDbContext db, PlayerPrincipal principal,
                                                                       IReadOnlyCollection<(int Id, CatalogItemType Type)> items,
                                                                       CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(principal);
        var result = new Dictionary<int, UserStateView>();
        if (items.Count == 0) return result;

        var userId = principal.UserId;
        var states = db.UserItemStates.AsNoTracking().Where(s => s.PlayerUserId == userId);
        var ids    = items.Select(item => item.Id).Distinct().ToArray();
        // The own rows carry the profile's resume frame of each title (a correlated subquery of the same statement — no
        // statement more on any route): ready, this profile's, while in progress and not hidden from Continue. Every userState of
        // the title for this profile therefore carries it (a client's per-item state map replaces the whole state with the latest
        // one it sees). The frame at the stored position (± 1 s) when it is ready, else the newest one — the picture
        // of the previous stop stays until the new one exists (and during a session on another device), instead of the backdrop.
        // Only a frame made from the file's current version (a different cut replaced at the same path is not shown).
        var tolerance = Snacks.MediaServer.Playback.Extras.ResumeFrameGenerator.PositionTolerance;
        var ownRows = await states.Where(s => ids.Contains(s.CatalogItemId))
            .Select(s => new
            {
                State  = s,
                Hidden = s.HiddenFromContinueAt != null && !(s.LastPlayedAt > s.HiddenFromContinueAt),
                Frame  = s.Completed || s.PositionSeconds <= 0 || (s.HiddenFromContinueAt != null && !(s.LastPlayedAt > s.HiddenFromContinueAt))
                    ? null
                    : db.MediaAssets.Where(a => a.PlayerUserId == userId && a.CatalogItemId == s.CatalogItemId && a.Kind == MediaAssetKind.ResumeFrame
                                                && a.State == MediaAssetState.Ready && a.ArtworkKey != null && a.PositionSeconds != null
                                                && db.LibraryFiles.Any(f => f.Id == a.LibraryFileId && f.Size == a.FileSize && f.Mtime == a.FileMtime))
                                    .OrderByDescending(a => a.PositionSeconds >= s.PositionSeconds - tolerance && a.PositionSeconds <= s.PositionSeconds + tolerance)
                                    .ThenByDescending(a => a.Id)
                                    .Select(a => a.ArtworkKey).FirstOrDefault(),
                // The duration of the version the position was saved in, while in progress (a correlated subquery of the
                // same statement, through the title's own version links: a version re-linked elsewhere is not this title's).
                Played = s.Completed || s.PositionSeconds <= 0 || s.LastFileId == null
                    ? null
                    : (from link in db.CatalogItemFiles
                       where link.CatalogItemId == s.CatalogItemId && link.LibraryFileId == s.LastFileId
                       join file in db.LibraryFiles on link.LibraryFileId equals file.Id
                       select file.DurationSeconds).FirstOrDefault(),
            })
            .ToListAsync(cancellationToken);
        var own    = ownRows.ToDictionary(r => r.State.CatalogItemId, r => r.State);
        var hidden = ownRows.Where(r => r.Hidden).Select(r => r.State.CatalogItemId).ToHashSet();
        var frames = ownRows.Where(r => r.Frame != null).ToDictionary(r => r.State.CatalogItemId, r => r.Frame!);
        var played = ownRows.Where(r => r.Played is > 0).ToDictionary(r => r.State.CatalogItemId, r => r.Played);
        var tokens = frames.Count > 0 ? PlayerArtworkTokens.For(db) : null;

        int[] Of(CatalogItemType type) => items.Where(item => item.Type == type).Select(item => item.Id).Distinct().ToArray();
        var shows   = Of(CatalogItemType.Show);
        var seasons = Of(CatalogItemType.Season);
        var albums  = Of(CatalogItemType.Album);
        var artists = Of(CatalogItemType.Artist);
        var leaves  = PlayerPolicy.Items(db, principal, requireAvailable: true);
        // Each aggregate names its leaves by their parent alone (a show's grandchildren are its episodes, a
        // season's and an album's children its episodes and tracks, an artist's grandchildren its tracks) — no type term.
        // Without statistics SQLite took "Type = … AND IsAvailable" (two equality columns of the type index) over the parent
        // ids and read every episode or track of the catalog (8–15 ms of /home on a large catalog); by the parent index it
        // reads the page's own leaves.

        var showCounts = shows.Length == 0 ? new Dictionary<int, LeafCounts>() : await (
                from e in leaves
                where e.GrandparentId != null && e.ParentIndex > 0 && shows.Contains(e.GrandparentId!.Value)
                join own1 in states on e.Id equals own1.CatalogItemId into ownJoin
                from s in ownJoin.DefaultIfEmpty()
                join refJoin in states on e.GrandparentId equals (int?)refJoin.CatalogItemId into showJoin
                from r in showJoin.DefaultIfEmpty()
                select new
                {
                    Key       = e.GrandparentId!.Value,
                    Completed = s != null && s.Completed,
                    IsNew     = r != null && (r.LastPlayedAt != null || r.MyListAddedAt != null)
                                && (r.LastPlayedAt == null || e.AddedAt > r.LastPlayedAt)
                                && (r.MyListAddedAt == null || e.AddedAt > r.MyListAddedAt),
                })
            .GroupBy(x => x.Key)
            .Select(g => new LeafCounts(g.Key, g.Count(), g.Sum(x => x.Completed ? 1 : 0), g.Sum(x => !x.Completed && x.IsNew ? 1 : 0), 0))
            .ToDictionaryAsync(c => c.Key, cancellationToken);

        var seasonCounts = seasons.Length == 0 ? new Dictionary<int, LeafCounts>() : await (
                from e in leaves
                where e.ParentId != null && seasons.Contains(e.ParentId!.Value)
                join own1 in states on e.Id equals own1.CatalogItemId into ownJoin
                from s in ownJoin.DefaultIfEmpty()
                join refJoin in states on e.GrandparentId equals (int?)refJoin.CatalogItemId into showJoin
                from r in showJoin.DefaultIfEmpty()
                select new
                {
                    Key       = e.ParentId!.Value,
                    Completed = s != null && s.Completed,
                    IsNew     = r != null && (r.LastPlayedAt != null || r.MyListAddedAt != null)
                                && (r.LastPlayedAt == null || e.AddedAt > r.LastPlayedAt)
                                && (r.MyListAddedAt == null || e.AddedAt > r.MyListAddedAt),
                })
            .GroupBy(x => x.Key)
            .Select(g => new LeafCounts(g.Key, g.Count(), g.Sum(x => x.Completed ? 1 : 0), g.Sum(x => !x.Completed && x.IsNew ? 1 : 0), 0))
            .ToDictionaryAsync(c => c.Key, cancellationToken);

        var albumCounts = albums.Length == 0 ? new Dictionary<int, LeafCounts>() : await (
                from t in leaves
                where t.ParentId != null && albums.Contains(t.ParentId!.Value)
                join own1 in states on t.Id equals own1.CatalogItemId into ownJoin
                from s in ownJoin.DefaultIfEmpty()
                select new { Key = t.ParentId!.Value, Plays = s != null ? s.PlayCount : 0 })
            .GroupBy(x => x.Key)
            .Select(g => new LeafCounts(g.Key, g.Count(), g.Sum(x => x.Plays > 0 ? 1 : 0), 0, g.Sum(x => x.Plays)))
            .ToDictionaryAsync(c => c.Key, cancellationToken);

        var artistCounts = artists.Length == 0 ? new Dictionary<int, LeafCounts>() : await (
                from t in leaves
                where t.GrandparentId != null && artists.Contains(t.GrandparentId!.Value)
                join own1 in states on t.Id equals own1.CatalogItemId
                select new { Key = t.GrandparentId!.Value, Plays = own1.PlayCount })
            .GroupBy(x => x.Key)
            .Select(g => new LeafCounts(g.Key, 0, 0, 0, g.Sum(x => x.Plays)))
            .ToDictionaryAsync(c => c.Key, cancellationToken);

        foreach (var (id, type) in items)
        {
            if (result.ContainsKey(id)) continue;
            own.TryGetValue(id, out var row);
            result[id] = type switch
            {
                CatalogItemType.Movie or CatalogItemType.Episode => new UserStateView
                {
                    PositionSeconds = row?.PositionSeconds ?? 0,
                    Completed       = row?.Completed ?? false,
                    InMyList        = row?.InMyList ?? false,
                    PlayCount       = row?.PlayCount ?? 0,
                    LastPlayedAt    = Utc(row?.LastPlayedAt),
                    // One profile's picture — the private token family, served no-store.
                    ResumeFrame     = frames.TryGetValue(id, out var frame) ? tokens!.PrivateUrl(frame) : null,
                    HiddenFromContinue = hidden.Contains(id),
                    DurationSeconds = played.TryGetValue(id, out var duration) && duration is { } d ? Math.Round(d, 3) : null,
                },
                CatalogItemType.Track => new UserStateView
                {
                    InMyList     = row?.InMyList ?? false,
                    PlayCount    = row?.PlayCount ?? 0,
                    LastPlayedAt = Utc(row?.LastPlayedAt),
                },
                CatalogItemType.Show => Container(row, showCounts.GetValueOrDefault(id)) with { HiddenFromContinue = hidden.Contains(id) },
                CatalogItemType.Season => Container(row, seasonCounts.GetValueOrDefault(id)),
                CatalogItemType.Album => Album(row, albumCounts.GetValueOrDefault(id)),
                _ => new UserStateView
                {
                    InMyList     = row?.InMyList ?? false,
                    PlayCount    = artistCounts.GetValueOrDefault(id)?.Plays ?? 0,
                    LastPlayedAt = Utc(row?.LastPlayedAt),
                },
            };
        }
        return result;
    }

    private static UserStateView Container(UserItemState? row, LeafCounts? counts)
    {
        var leafCount = counts?.Leaves ?? 0;
        var watched   = counts?.Watched ?? 0;
        return new UserStateView
        {
            Completed        = leafCount > 0 && watched >= leafCount,
            InMyList         = row?.InMyList ?? false,
            LastPlayedAt     = Utc(row?.LastPlayedAt),
            LeafCount        = leafCount,
            WatchedLeafCount = watched,
            NewLeafCount     = counts?.New ?? 0,
        };
    }

    private static UserStateView Album(UserItemState? row, LeafCounts? counts) => new()
    {
        InMyList         = row?.InMyList ?? false,
        PlayCount        = counts?.Plays ?? 0,
        LastPlayedAt     = Utc(row?.LastPlayedAt),
        LeafCount        = counts?.Leaves ?? 0,
        WatchedLeafCount = counts?.Watched ?? 0,
    };

    private static DateTime? Utc(DateTime? value) => value is { } time ? DateTime.SpecifyKind(time, DateTimeKind.Utc) : null;

    /// <summary> Grouped leaf counts of one container. </summary>
    private sealed record LeafCounts(int Key, int Leaves, int Watched, int New, int Plays);
}
