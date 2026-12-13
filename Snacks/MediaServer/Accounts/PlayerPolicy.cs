using System.Globalization;
using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Snacks.MediaServer.Data;

namespace Snacks.MediaServer.Accounts;

/// <summary>
///     What one profile may see: rating limits (ranks on <see cref="Catalog.Ratings.CertificationLadder"/>'s age-like
///     scale), whether unrated titles are allowed, and library access. Captured from <see cref="PlayerUser"/> (+ its
///     <see cref="PlayerUserLibrary"/> rows) whenever an access token is validated; any change to these fields bumps
///     <see cref="PlayerUser.Version"/>, so a snapshot is never older than the token it travels with.
/// </summary>
/// <param name="MaxMovieRank"> Highest allowed movie rank; <see langword="null"/> = no movie limit. </param>
/// <param name="MaxTvRank"> Highest allowed TV rank (shows, seasons, episodes); <see langword="null"/> = no TV limit. </param>
/// <param name="AllowUnrated"> Whether movies/TV without a rating rank (unrated or unmatched) are visible. </param>
/// <param name="AllLibraries"> Whether every library is visible (else only <paramref name="LibraryIds"/>). </param>
/// <param name="LibraryIds"> Allowed libraries when <paramref name="AllLibraries"/> is false (sorted, distinct). </param>
public sealed record PlayerViewerPolicy(int? MaxMovieRank, int? MaxTvRank, bool AllowUnrated, bool AllLibraries, IReadOnlyList<int> LibraryIds)
{
    /// <summary> No limit of any kind. </summary>
    public static PlayerViewerPolicy Unrestricted { get; } = new(null, null, true, true, []);

    /// <summary> Whether nothing is filtered (no rating limit, unrated allowed, every library). </summary>
    public bool IsUnrestricted => MaxMovieRank == null && MaxTvRank == null && AllowUnrated && AllLibraries;

    /// <summary> Whether any restriction applies — the contract's <c>User.restricted</c>. </summary>
    public bool IsRestricted => !IsUnrestricted;

    /// <summary>
    ///     A stable string identifying the policy's effect, e.g. <c>m13|t*|u0|l2,5</c>. Profiles with equal keys see
    ///     exactly the same items, so policy-dependent work (an SSE <c>items.changed</c> filter, a cache) can run once
    ///     per distinct key instead of once per connection.
    /// </summary>
    public string Key => string.Create(CultureInfo.InvariantCulture,
        $"m{MaxMovieRank?.ToString(CultureInfo.InvariantCulture) ?? "*"}|t{MaxTvRank?.ToString(CultureInfo.InvariantCulture) ?? "*"}" +
        $"|u{(AllowUnrated ? 1 : 0)}|l{(AllLibraries ? "*" : string.Join(',', LibraryIds))}");

    /// <summary> The policy of <paramref name="user"/> with its library allow-list rows. </summary>
    /// <param name="user"> The profile. </param>
    /// <param name="libraryIds"> Its <see cref="PlayerUserLibrary"/> library ids (ignored when it may see every library). </param>
    public static PlayerViewerPolicy For(PlayerUser user, IEnumerable<int> libraryIds)
    {
        ArgumentNullException.ThrowIfNull(user);
        ArgumentNullException.ThrowIfNull(libraryIds);
        return new PlayerViewerPolicy(user.MaxMovieRank, user.MaxTvRank, user.AllowUnrated, user.AllLibraries,
            user.AllLibraries ? [] : libraryIds.Distinct().Order().ToArray());
    }
}

/// <summary>
///     The single choke point through which player-API code reaches catalog items. Every
///     list, detail, search, count, facet, related, people, history, Continue-watching and event filter derives its items
///     from <see cref="Items"/> (or <see cref="Visible(MediaServerDbContext, IQueryable{CatalogItem}, PlayerPrincipal, bool)"/>),
///     never from <c>MediaServerDbContext.CatalogItems</c> — a source-scan test fails the build otherwise. Rules:
///     <list type="bullet">
///         <item>music (artists, albums, tracks) is never rating-filtered;</item>
///         <item>movies: <c>RatingRank ≤ MaxMovieRank</c>; shows, seasons and episodes: <c>RatingRank ≤ MaxTvRank</c>
///               (seasons and episodes carry their show's rank — the catalog keeps the copies in sync);</item>
///         <item><c>RatingRank == null</c> is unrated whatever <c>RatingSystem</c> says (unmatched titles too): visible
///               only when <c>AllowUnrated</c>;</item>
///         <item>library access (<c>AllLibraries = false</c>): only items with a <see cref="CatalogItemLibrary"/> row in an
///               allowed library. Those rows exist only for items with an <em>available</em> file in that library, so a
///               library-restricted profile never sees unavailable items, while an unrestricted one does
///               (<c>available: false</c>, rendered greyed by the player);</item>
///         <item>availability is not required by default (the contract's <c>available</c> flag lets clients grey an
///               offline title); pass <c>requireAvailable</c> where only playable items belong (e.g. featured).</item>
///     </list>
///     An item that is not visible is answered exactly like a missing one (<c>404 not_found</c>, never 403), and an alias
///     (<c>mergedInto</c>) may only be revealed when its target is visible.
/// </summary>
public static class PlayerPolicy
{
    /******************************************************************
     *  Queries
     ******************************************************************/

    /// <summary> The catalog items <paramref name="principal"/> may see (no tracking). The usual entry point. </summary>
    /// <param name="db"> The context. </param>
    /// <param name="principal"> The authenticated profile (its <see cref="PlayerPrincipal.Policy"/>). </param>
    /// <param name="requireAvailable"> Also require <see cref="CatalogItem.IsAvailable"/>. </param>
    public static IQueryable<CatalogItem> Items(MediaServerDbContext db, PlayerPrincipal principal, bool requireAvailable = false)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(principal);
        return Visible(db, db.CatalogItems.AsNoTracking(), principal.Policy, requireAvailable);
    }

    /// <summary> Restricts <paramref name="items"/> to what <paramref name="principal"/> may see. </summary>
    /// <param name="db"> The context <paramref name="items"/> comes from (library memberships are read from it). </param>
    /// <param name="items"> Items to filter. </param>
    /// <param name="principal"> The authenticated profile. </param>
    /// <param name="requireAvailable"> Also require <see cref="CatalogItem.IsAvailable"/>. </param>
    public static IQueryable<CatalogItem> Visible(MediaServerDbContext db, IQueryable<CatalogItem> items, PlayerPrincipal principal, bool requireAvailable = false)
    {
        ArgumentNullException.ThrowIfNull(principal);
        return Visible(db, items, principal.Policy, requireAvailable);
    }

    /// <summary>
    ///     Items browse lists, the letter index, facets and search show — available ones, and unavailable ones a
    ///     library still holds (an offline share keeps its memberships: greyed). A title none of whose files is in
    ///     any library (its library was deleted; a played or listed title is never purged) leaves them, and stays only in
    ///     Continue watching, My List and History. Leaves look at their own files, seasons and albums at their children's, shows
    ///     and artists at their grandchildren's; available items never reach the subqueries (<c>IsAvailable</c> first). An
    ///     artist also at the tracks it is credited on (<see cref="TrackArtist"/>), so a guest without albums
    ///     can be found in search. The artist browser separately requires an album.
    /// </summary>
    /// <param name="db"> The context the items come from. </param>
    public static Expression<Func<CatalogItem, bool>> InSomeLibrary(MediaServerDbContext db)
    {
        ArgumentNullException.ThrowIfNull(db);
        var links    = db.CatalogItemFiles;
        var members  = db.LibraryFileMembers;
        var children = db.CatalogItems;
        var credits  = db.TrackArtists;
        const CatalogItemType Movie = CatalogItemType.Movie, Episode = CatalogItemType.Episode, Track = CatalogItemType.Track,
                              Season = CatalogItemType.Season, Album = CatalogItemType.Album, Show = CatalogItemType.Show, Artist = CatalogItemType.Artist;
        return item => item.IsAvailable
            || ((item.Type == Movie || item.Type == Episode || item.Type == Track)
                && links.Any(l => l.CatalogItemId == item.Id && members.Any(m => m.LibraryFileId == l.LibraryFileId)))
            || ((item.Type == Season || item.Type == Album)
                && children.Any(c => c.ParentId == item.Id && links.Any(l => l.CatalogItemId == c.Id && members.Any(m => m.LibraryFileId == l.LibraryFileId))))
            || ((item.Type == Show || item.Type == Artist)
                && children.Any(c => c.GrandparentId == item.Id && links.Any(l => l.CatalogItemId == c.Id && members.Any(m => m.LibraryFileId == l.LibraryFileId))))
            || (item.Type == Artist
                && credits.Any(t => t.ArtistId == item.Id && links.Any(l => l.CatalogItemId == t.TrackId && members.Any(m => m.LibraryFileId == l.LibraryFileId))));
    }

    /// <summary>
    ///     Restricts <paramref name="items"/> to what a profile with <paramref name="policy"/> may see — for work shared by
    ///     every profile with the same <see cref="PlayerViewerPolicy.Key"/> (e.g. filtering an <c>items.changed</c> event once
    ///     per distinct policy). A <see langword="null"/> policy sees nothing.
    /// </summary>
    /// <param name="db"> The context <paramref name="items"/> comes from. </param>
    /// <param name="items"> Items to filter. </param>
    /// <param name="policy"> The policy. </param>
    /// <param name="requireAvailable"> Also require <see cref="CatalogItem.IsAvailable"/>. </param>
    public static IQueryable<CatalogItem> Visible(MediaServerDbContext db, IQueryable<CatalogItem> items, PlayerViewerPolicy? policy, bool requireAvailable = false)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(items);

        if (policy == null) return items.Where(_ => false);
        if (requireAvailable) items = items.Where(item => item.IsAvailable);
        if (policy.IsUnrestricted) return items;

        if (policy.MaxMovieRank != null || policy.MaxTvRank != null || !policy.AllowUnrated)
            items = items.Where(RatingPredicate(policy));

        if (!policy.AllLibraries)
        {
            var allowed     = policy.LibraryIds.ToArray();
            var memberships = db.CatalogItemLibraries;
            // Artist memberships roll up from albums. A guest can also be reached through a track
            // in an allowed library, even if the guest owns no albums in that library.
            items = items.Where(item => memberships.Any(member => member.CatalogItemId == item.Id && allowed.Contains(member.LibraryId))
                || (item.Type == CatalogItemType.Artist && db.TrackArtists.Any(credit => credit.ArtistId == item.Id
                    && memberships.Any(member => member.CatalogItemId == credit.TrackId && allowed.Contains(member.LibraryId)))));
        }
        return items;
    }

    /// <summary>
    ///     The files (versions) of item <paramref name="itemId"/> when the item is visible to <paramref name="principal"/> —
    ///     the only way to turn a client-supplied <c>versionId</c> into a file: filter this by id, so a version of another
    ///     (possibly restricted) item can never be reached through an allowed one. Empty when the item is not visible.
    ///     Library access applies to files too: a library-restricted profile only gets files with a
    ///     <see cref="LibraryFileMember"/> row in one of its libraries — the same title kept in an allowed and an excluded
    ///     library (a kids cut and an unrated cut, a clean and an explicit album) is one item with one version per file, and
    ///     the excluded library's file is never listed, streamed or played for that profile.
    /// </summary>
    /// <param name="db"> The context. </param>
    /// <param name="principal"> The authenticated profile. </param>
    /// <param name="itemId"> The requested item. </param>
    public static IQueryable<LibraryFile> VersionsOf(MediaServerDbContext db, PlayerPrincipal principal, int itemId)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(principal);
        var visible = Items(db, principal).Where(item => item.Id == itemId).Select(item => item.Id);
        var links   = db.CatalogItemFiles.Where(link => link.CatalogItemId == itemId && visible.Contains(link.CatalogItemId)).Select(link => link.LibraryFileId);
        var files   = db.LibraryFiles.AsNoTracking().Where(file => links.Contains(file.Id));
        if (principal.Policy is { AllLibraries: false } policy)
        {
            var allowed = policy.LibraryIds.ToArray();
            var members = db.LibraryFileMembers;
            files = files.Where(file => members.Any(member => member.LibraryFileId == file.Id && allowed.Contains(member.LibraryId)));
        }
        return files;
    }

    /// <summary> Of <paramref name="ids"/>, those a profile with <paramref name="policy"/> may see — one query. </summary>
    /// <param name="db"> The context. </param>
    /// <param name="policy"> The policy. </param>
    /// <param name="ids"> Candidate item ids. </param>
    /// <param name="cancellationToken"> Cancellation. </param>
    public static async Task<HashSet<int>> VisibleIdsAsync(MediaServerDbContext db, PlayerViewerPolicy policy, IReadOnlyCollection<int> ids,
                                                           CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(ids);
        if (ids.Count == 0) return [];
        var candidates = ids.Distinct().ToArray();
        var visible = await Visible(db, db.CatalogItems.AsNoTracking().Where(item => candidates.Contains(item.Id)), policy)
            .Select(item => item.Id)
            .ToListAsync(cancellationToken);
        return visible.ToHashSet();
    }

    /******************************************************************
     *  Rating Rule
     ******************************************************************/

    /// <summary>
    ///     The rating half of the policy for one item, in memory (library access is not considered). Mirrors the SQL
    ///     predicate exactly; tests pin the two against each other.
    /// </summary>
    /// <param name="policy"> The policy. </param>
    /// <param name="type"> The item's type. </param>
    /// <param name="ratingRank"> The item's rank (<see langword="null"/> = unrated). </param>
    public static bool AllowsRating(PlayerViewerPolicy policy, CatalogItemType type, int? ratingRank)
    {
        ArgumentNullException.ThrowIfNull(policy);
        int? limit = type switch
        {
            CatalogItemType.Movie => policy.MaxMovieRank,
            CatalogItemType.Show or CatalogItemType.Season or CatalogItemType.Episode => policy.MaxTvRank,
            _ => null,
        };
        if (type is CatalogItemType.Artist or CatalogItemType.Album or CatalogItemType.Track) return true;
        if (ratingRank == null) return policy.AllowUnrated;
        return limit == null || ratingRank <= limit;
    }

    /// <summary>
    ///     Builds the SQL rating predicate with the policy's constants baked in (no per-row null tests): one <c>CASE</c> over
    ///     the type — movies by the movie limit, shows/seasons/episodes by the TV limit, music always, any other type never.
    /// </summary>
    /// <remarks>
    ///     The same truth table as the <c>OR</c> of three
    ///     type terms it replaces, but no index term (the <c>OR</c> cost a rating-restricted profile's <c>/home</c> 42 % more). SQLite planned that <c>OR</c> as a MULTI-INDEX OR over the
    ///     <c>(Type, IsAvailable, SortTitle)</c> index — reading every movie, show, season, episode and track of the catalog
    ///     even when the query names a few ids or one show (each id lookup and per-show aggregate of a restricted Home was a
    ///     full scan, 3–9 ms apiece on a large catalog). A <c>CASE</c> leaves the query's own index (ids, show, type) to the
    ///     planner, as for an unrestricted profile.
    /// </remarks>
    private static Expression<Func<CatalogItem, bool>> RatingPredicate(PlayerViewerPolicy policy)
    {
        Expression<Func<CatalogItem, bool>> isMovie = item => item.Type == CatalogItemType.Movie;
        Expression<Func<CatalogItem, bool>> isTv    = item => item.Type == CatalogItemType.Show || item.Type == CatalogItemType.Season || item.Type == CatalogItemType.Episode;
        Expression<Func<CatalogItem, bool>> isMusic = item => item.Type == CatalogItemType.Artist || item.Type == CatalogItemType.Album || item.Type == CatalogItemType.Track;
        var parameter = isMovie.Parameters[0];
        Expression Body(Expression<Func<CatalogItem, bool>> part) => new ParameterSwap(part.Parameters[0], parameter).Visit(part.Body);
        var body = Expression.Condition(Body(isMovie), Body(Rank(policy.MaxMovieRank, policy.AllowUnrated)),
                                        Expression.Condition(Body(isTv), Body(Rank(policy.MaxTvRank, policy.AllowUnrated)), Body(isMusic)));
        return Expression.Lambda<Func<CatalogItem, bool>>(body, parameter);
    }

    private static Expression<Func<CatalogItem, bool>> Rank(int? limit, bool allowUnrated) => (limit, allowUnrated) switch
    {
        (null, true)     => item => true,
        (null, false)    => item => item.RatingRank != null,
        ({ } max, true)  => item => item.RatingRank == null || item.RatingRank <= max,
        ({ } max, false) => item => item.RatingRank != null && item.RatingRank <= max,
    };

    private sealed class ParameterSwap(ParameterExpression from, ParameterExpression to) : ExpressionVisitor
    {
        protected override Expression VisitParameter(ParameterExpression node) => node == from ? to : base.VisitParameter(node);
    }
}
