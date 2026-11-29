using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Snacks.MediaServer.Accounts;
using Snacks.MediaServer.Api.State;
using Snacks.MediaServer.Data;
using Snacks.MediaServer.Library.Cataloging;

namespace Snacks.MediaServer.Api.Browse;

/// <summary>
///     <c>GET /items/{id}</c> for all seven types, <c>/items/{id}/children</c>, <c>/items/{id}/related</c> and
///     <c>/people/{id}</c>. Every item, child, related title, credit holder and alias target is reached
///     through <see cref="PlayerPolicy"/>; anything the profile may not see answers like a missing item.
/// </summary>
public static class DetailQuery
{
    /// <summary> Related titles listed. </summary>
    public const int RelatedSize = 12;

    /// <summary> Cast members listed. </summary>
    public const int CastSize = 30;

    /// <summary> Top tracks on an artist page. </summary>
    public const int TopTrackCount = 10;

    private static readonly Func<CatalogItem, SummaryRow> ToRow = ItemSummaries.Projection.Compile();

    private static readonly string[] CrewJobs = ["Creator", "Director", "Writer", "Screenplay"];

    /******************************************************************
     *  GET /items/{id}
     ******************************************************************/

    /// <summary> The detail shape of item <paramref name="id"/>, or <see langword="null"/> when the profile may not see it. </summary>
    /// <param name="db"> The context. </param>
    /// <param name="principal"> The profile. </param>
    /// <param name="id"> The item. </param>
    /// <param name="cancellationToken"> Cancellation. </param>
    public static async Task<ItemSummaryView?> ItemAsync(MediaServerDbContext db, PlayerPrincipal principal, int id, CancellationToken cancellationToken)
    {
        var item = await PlayerPolicy.Items(db, principal).FirstOrDefaultAsync(i => i.Id == id, cancellationToken);
        if (item == null) return null;
        var summary = (await ItemSummaries.FromRowsAsync(db, principal, [ToRow(item)], cancellationToken))[0];
        // The page's own title carries the stage artwork (textless backdrops, logo tone) its header draws from.
        summary = summary with { Artwork = ItemSummaries.WithStage(summary.Artwork, item.LogoKey, item.ArtworkMetaJson, item.BackdropsJson, PlayerArtworkTokens.For(db)) };

        switch (item.Type)
        {
            case CatalogItemType.Movie:
            {
                var (versions, preferred) = await VersionViews.ForItemAsync(db, principal, id, item.Type, item.DefaultFileId, cancellationToken);
                var (cast, crew) = await CreditsAsync(db, item.Id, cancellationToken);
                return new MovieDetailView(summary)
                {
                    Overview    = item.Overview,
                    Tagline     = item.Tagline,
                    ReleaseDate = item.ReleaseDate,
                    Studio      = item.Studio,
                    Versions    = versions,
                    Cast        = cast,
                    Crew        = crew,
                    Trailers    = Trailers(item.TrailersJson),
                    Related     = await RelatedAsync(db, principal, item, cancellationToken),
                    Chapters    = VersionViews.Chapters(preferred),
                };
            }
            case CatalogItemType.Show:
            {
                var seasons = await ChildRows(db, principal, item).ToListAsync(cancellationToken);
                var (cast, crew) = await CreditsAsync(db, item.Id, cancellationToken);
                var picks = await NextUpResolver.ResolveAsync(db, principal, [item.Id], firstWhenUnwatched: true, cancellationToken);
                var next  = picks.TryGetValue(item.Id, out var pick)
                    ? (await ItemSummaries.LoadAsync(db, principal, [pick.EpisodeId], cancellationToken)).FirstOrDefault()
                    : null;
                return new ShowDetailView(summary)
                {
                    Overview    = item.Overview,
                    Tagline     = item.Tagline,
                    Status      = item.Status,
                    Seasons     = await ItemSummaries.FromRowsAsync(db, principal, seasons, cancellationToken),
                    NextEpisode = next,
                    Cast        = cast,
                    Crew        = crew,
                    Trailers    = Trailers(item.TrailersJson),
                    Related     = await RelatedAsync(db, principal, item, cancellationToken),
                };
            }
            case CatalogItemType.Season:
            {
                var rows  = await ChildRows(db, principal, item).ToListAsync(cancellationToken);
                var ids   = rows.Select(r => r.Id).ToArray();
                var texts = await PlayerPolicy.Items(db, principal).Where(e => ids.Contains(e.Id))
                                              .Select(e => new { e.Id, e.Overview, e.ReleaseDate }).ToDictionaryAsync(e => e.Id, cancellationToken);
                var episodes = (await ItemSummaries.FromRowsAsync(db, principal, rows, cancellationToken))
                    .Select(e => new EpisodeListItemView(e) { Overview = texts.GetValueOrDefault(e.Id)?.Overview, ReleaseDate = texts.GetValueOrDefault(e.Id)?.ReleaseDate })
                    .ToList();
                return new SeasonDetailView(summary) { Overview = item.Overview, Show = summary.Parent, Episodes = episodes };
            }
            case CatalogItemType.Episode:
            {
                var (versions, preferred) = await VersionViews.ForItemAsync(db, principal, id, item.Type, item.DefaultFileId, cancellationToken);
                var (cast, _) = item.GrandparentId is { } showId ? await CreditsAsync(db, showId, cancellationToken) : ([], []);
                var (previous, next) = await NeighboursAsync(db, principal, item, cancellationToken);
                return new EpisodeDetailView(summary)
                {
                    Overview        = item.Overview,
                    ReleaseDate     = item.ReleaseDate,
                    Show            = summary.Grandparent,
                    Season          = summary.Parent,
                    Versions        = versions,
                    PreviousEpisode = previous,
                    NextEpisode     = next,
                    Cast            = cast,
                    Chapters        = VersionViews.Chapters(preferred),
                };
            }
            case CatalogItemType.Artist:
                return await ArtistAsync(db, principal, item, summary, cancellationToken);
            case CatalogItemType.Album:
            {
                var tracks = await ChildRows(db, principal, item).ToListAsync(cancellationToken);
                return new AlbumDetailView(summary)
                {
                    Overview             = item.Overview,
                    Credits              = CreditView.From(item.CreditsJson),
                    Artist               = summary.Parent,
                    Tracks               = await ItemSummaries.FromRowsAsync(db, principal, tracks, cancellationToken),
                    TotalDurationSeconds = tracks.Sum(t => t.DurationSeconds ?? 0),
                };
            }
            default:
            {
                var (versions, _) = await VersionViews.ForItemAsync(db, principal, id, item.Type, item.DefaultFileId, cancellationToken);
                return new TrackDetailView(summary) { Album = summary.Parent, Artist = summary.Grandparent, Versions = versions };
            }
        }
    }

    /// <summary>
    ///     For an id that is not visible: the merge target it was aliased to when the profile may see that target (the
    ///     contract's <c>mergedInto</c>), else <see langword="null"/> — a hidden target is never revealed.
    /// </summary>
    /// <param name="db"> The context. </param>
    /// <param name="principal"> The profile. </param>
    /// <param name="id"> The requested id. </param>
    /// <param name="cancellationToken"> Cancellation. </param>
    public static async Task<int?> MergedIntoAsync(MediaServerDbContext db, PlayerPrincipal principal, int id, CancellationToken cancellationToken)
    {
        var target = await CatalogIdentityService.ResolveAliasAsync(db, id, cancellationToken);
        if (target is not { } live || live == id) return null;
        return await PlayerPolicy.Items(db, principal).AnyAsync(i => i.Id == live, cancellationToken) ? live : null;
    }

    /******************************************************************
     *  Children, related, people
     ******************************************************************/

    /// <summary> <c>GET /items/{id}/children</c>; <see langword="null"/> when the item is not visible. </summary>
    /// <param name="db"> The context. </param>
    /// <param name="principal"> The profile. </param>
    /// <param name="id"> The item. </param>
    /// <param name="skip"> Offset. </param>
    /// <param name="take"> Page size (≤ 200). </param>
    /// <param name="cancellationToken"> Cancellation. </param>
    public static async Task<PageView<ItemSummaryView>?> ChildrenAsync(MediaServerDbContext db, PlayerPrincipal principal, int id, int skip, int take,
                                                                       CancellationToken cancellationToken)
    {
        var item = await PlayerPolicy.Items(db, principal).Where(i => i.Id == id).Select(i => new CatalogItem { Id = i.Id, Type = i.Type })
                                     .FirstOrDefaultAsync(cancellationToken);
        if (item == null) return null;
        if (item.Type is CatalogItemType.Movie or CatalogItemType.Episode or CatalogItemType.Track) return new PageView<ItemSummaryView>([], 0);
        var children = ChildRows(db, principal, item);
        var total    = await children.CountAsync(cancellationToken);
        var rows     = take == 0 ? [] : await children.Skip(skip).Take(take).ToListAsync(cancellationToken);
        return new PageView<ItemSummaryView>(await ItemSummaries.FromRowsAsync(db, principal, rows, cancellationToken), total);
    }

    /// <summary> <c>GET /items/{id}/related</c>; <see langword="null"/> when the item is not visible. </summary>
    /// <param name="db"> The context. </param>
    /// <param name="principal"> The profile. </param>
    /// <param name="id"> The item. </param>
    /// <param name="cancellationToken"> Cancellation. </param>
    public static async Task<List<ItemSummaryView>?> RelatedAsync(MediaServerDbContext db, PlayerPrincipal principal, int id, CancellationToken cancellationToken)
    {
        var item = await PlayerPolicy.Items(db, principal).Where(i => i.Id == id)
                                     .Select(i => new CatalogItem { Id = i.Id, Type = i.Type, CollectionTmdbId = i.CollectionTmdbId })
                                     .FirstOrDefaultAsync(cancellationToken);
        return item == null ? null : await RelatedAsync(db, principal, item, cancellationToken);
    }

    /// <summary> <c>GET /people/{id}</c>; <see langword="null"/> when unknown or none of their titles is visible. </summary>
    /// <param name="db"> The context. </param>
    /// <param name="principal"> The profile. </param>
    /// <param name="personId"> The person. </param>
    /// <param name="cancellationToken"> Cancellation. </param>
    public static async Task<PersonPageView?> PersonAsync(MediaServerDbContext db, PlayerPrincipal principal, int personId, CancellationToken cancellationToken)
    {
        var person = await db.People.AsNoTracking().Where(p => p.Id == personId).Select(p => new { p.Id, p.Name, p.ProfileKey })
                             .FirstOrDefaultAsync(cancellationToken);
        if (person == null) return null;
        var credited = db.Credits.Where(c => c.PersonId == personId).Select(c => c.CatalogItemId);
        var rows = await PlayerPolicy.Items(db, principal)
            .Where(i => credited.Contains(i.Id))
            .OrderBy(i => i.Year == null).ThenByDescending(i => i.Year).ThenBy(i => i.SortTitle).ThenBy(i => i.Id)
            .Take(200).Select(ItemSummaries.Projection).ToListAsync(cancellationToken);
        if (rows.Count == 0) return null;
        return new PersonPageView(new PersonView(person.Id, person.Name, PlayerArtworkTokens.For(db).Url(person.ProfileKey)),
                                  await ItemSummaries.FromRowsAsync(db, principal, rows, cancellationToken));
    }

    /******************************************************************
     *  Helpers
     ******************************************************************/

    /// <summary> The visible children of a container in display order. </summary>
    private static IQueryable<SummaryRow> ChildRows(MediaServerDbContext db, PlayerPrincipal principal, CatalogItem parent)
    {
        var parentId = parent.Id;
        var children = PlayerPolicy.Items(db, principal).Where(i => i.ParentId == parentId);
        return parent.Type switch
        {
            CatalogItemType.Show   => children.Where(i => i.Type == CatalogItemType.Season).OrderBy(i => i.Index).ThenBy(i => i.Id).Select(ItemSummaries.Projection),
            CatalogItemType.Season => children.Where(i => i.Type == CatalogItemType.Episode)
                                              .OrderBy(i => i.Index == null).ThenBy(i => i.Index).ThenBy(i => i.SortTitle).ThenBy(i => i.Id).Select(ItemSummaries.Projection),
            CatalogItemType.Artist => children.Where(i => i.Type == CatalogItemType.Album)
                                              .OrderBy(i => i.Year == null).ThenByDescending(i => i.Year).ThenByDescending(i => i.AddedAt).ThenByDescending(i => i.Id)
                                              .Select(ItemSummaries.Projection),
            _                      => children.Where(i => i.Type == CatalogItemType.Track)
                                              .OrderBy(i => i.ParentIndex).ThenBy(i => i.Index).ThenBy(i => i.SortTitle).ThenBy(i => i.Id).Select(ItemSummaries.Projection),
        };
    }

    /// <summary> Cast (billing order, ≤ 30) and crew (creators, directors, writers) of a movie or show. </summary>
    private static async Task<(List<CastView> Cast, List<CrewView> Crew)> CreditsAsync(MediaServerDbContext db, int itemId, CancellationToken cancellationToken)
    {
        var credits = await (from credit in db.Credits.AsNoTracking()
                             where credit.CatalogItemId == itemId
                             join person in db.People.AsNoTracking() on credit.PersonId equals person.Id
                             orderby credit.Order, credit.Id
                             select new { credit.Kind, credit.Character, credit.Job, PersonId = person.Id, person.Name, person.ProfileKey })
                            .ToListAsync(cancellationToken);
        var tokens = PlayerArtworkTokens.For(db);
        var cast = credits.Where(c => c.Kind == CreditKind.Cast).Take(CastSize)
                          .Select(c => new CastView(c.PersonId, c.Name, c.Character, tokens.Url(c.ProfileKey))).ToList();
        var crew = credits.Where(c => c.Kind == CreditKind.Crew && c.Job != null && CrewJobs.Contains(c.Job, StringComparer.OrdinalIgnoreCase))
                          .OrderBy(c => Array.FindIndex(CrewJobs, job => string.Equals(job, c.Job, StringComparison.OrdinalIgnoreCase)) switch { 0 => 0, 1 => 1, _ => 2 })
                          .DistinctBy(c => (c.PersonId, c.Job!.ToLowerInvariant()))
                          .Select(c => new CrewView(c.PersonId, c.Name, c.Job!)).ToList();
        return (cast, crew);
    }

    /// <summary> Candidates read per source of "More like this" (keyword matches; each genre's newest titles). </summary>
    internal const int RelatedCandidatesPerSource = 200;

    /// <summary> Genres of the title whose members are considered. </summary>
    internal const int RelatedGenres = 3;

    /// <summary>
    ///     "More like this" (≤ 12) for movies and shows, computed at query time: titles of the same type scored by shared
    ///     keywords (3 each), shared genres (2 each) and, for movies, the same TMDB collection (10); available titles only,
    ///     through the policy; ties by community rating then id. The candidate set is bounded whatever the library's size:
    ///     the <see cref="RelatedCandidatesPerSource"/> best keyword matches, the newest
    ///     <see cref="RelatedCandidatesPerSource"/> titles of each of the title's first <see cref="RelatedGenres"/> genres
    ///     (index range scans that stop at the limit — a genre covering half the library costs the same as a small one)
    ///     and the collection; four statements, then one scoring query over those candidates only.
    ///     <para>Every candidate source only counts <b>eligible</b> titles — the same type, available and visible to the
    ///     profile (a correlated primary-key probe through <see cref="PlayerPolicy"/> per index entry) — before its
    ///     <c>LIMIT</c>, so newer titles of another type or above the profile's rating can never fill a source and leave
    ///     the list empty. When few eligible titles share a genre the range scan reads further (at worst the whole
    ///     genre); it still stops at the limit.</para>
    /// </summary>
    private static async Task<List<ItemSummaryView>> RelatedAsync(MediaServerDbContext db, PlayerPrincipal principal, CatalogItem item,
                                                                  CancellationToken cancellationToken)
    {
        if (item.Type is not (CatalogItemType.Movie or CatalogItemType.Show)) return [];
        var id   = item.Id;
        var type = item.Type;

        // What may be suggested at all: same type, available, visible to this profile, not the title itself.
        var eligible = PlayerPolicy.Items(db, principal, requireAvailable: true).Where(i => i.Type == type && i.Id != id);

        // 1. The title's genres; 2. eligible titles sharing its keywords (selective), best matches first, capped.
        var genreIds   = await db.ItemGenres.AsNoTracking().Where(g => g.CatalogItemId == id).OrderBy(g => g.GenreId).Select(g => g.GenreId).ToListAsync(cancellationToken);
        var keywordIds = db.ItemKeywords.Where(k => k.CatalogItemId == id).Select(k => k.KeywordId);
        var byKeyword  = await db.ItemKeywords.AsNoTracking()
            .Where(k => keywordIds.Contains(k.KeywordId) && eligible.Any(i => i.Id == k.CatalogItemId))
            .GroupBy(k => k.CatalogItemId)
            .Select(g => new { Id = g.Key, Count = g.Count() })
            .OrderByDescending(g => g.Count).ThenByDescending(g => g.Id)
            .Take(RelatedCandidatesPerSource)
            .ToDictionaryAsync(g => g.Id, g => g.Count, cancellationToken);

        // 3. Each of the first genres' newest eligible titles: a reverse scan of the (GenreId, CatalogItemId) key, probing
        //    each entry's item, that stops at the limit.
        IQueryable<int>? byGenre = null;
        foreach (var genreId in genreIds.Take(RelatedGenres))
        {
            var range = db.ItemGenres.AsNoTracking().Where(g => g.GenreId == genreId && eligible.Any(i => i.Id == g.CatalogItemId))
                          .OrderByDescending(g => g.CatalogItemId).Select(g => g.CatalogItemId).Take(RelatedCandidatesPerSource);
            byGenre = byGenre == null ? range : byGenre.Concat(range);
        }
        var genreCandidates = byGenre == null ? [] : await byGenre.ToListAsync(cancellationToken);

        // 4. Score the candidates (plus the collection's titles) through the policy, in one statement.
        var candidates = byKeyword.Keys.Concat(genreCandidates).Distinct().ToArray();
        var genres     = genreIds.ToArray();
        int? collection = type == CatalogItemType.Movie ? item.CollectionTmdbId : null;
        if (candidates.Length == 0 && collection == null) return [];
        var scored = await eligible
            .Where(i => candidates.Contains(i.Id) || (collection != null && i.CollectionTmdbId == collection))
            .Select(i => new
            {
                i.Id, i.CommunityRating, i.CollectionTmdbId,
                Genres = db.ItemGenres.Count(g => g.CatalogItemId == i.Id && genres.Contains(g.GenreId)),
            })
            .ToListAsync(cancellationToken);
        var ids = scored
            .Select(r => (r.Id, r.CommunityRating,
                          Score: 3 * byKeyword.GetValueOrDefault(r.Id) + 2 * r.Genres + (collection != null && r.CollectionTmdbId == collection ? 10 : 0)))
            .Where(r => r.Score > 0)
            .OrderByDescending(r => r.Score).ThenBy(r => r.CommunityRating == null).ThenByDescending(r => r.CommunityRating).ThenBy(r => r.Id)
            .Take(RelatedSize).Select(r => r.Id).ToList();
        return await ItemSummaries.LoadAsync(db, principal, ids, cancellationToken);
    }

    /// <summary> The previous (<c>ItemRef</c>) and next (<c>ItemSummary</c>) episode of the same kind (regular or special). </summary>
    private static async Task<(ItemRefView? Previous, ItemSummaryView? Next)> NeighboursAsync(MediaServerDbContext db, PlayerPrincipal principal, CatalogItem episode,
                                                                                              CancellationToken cancellationToken)
    {
        if (episode.GrandparentId is not { } showId) return (null, null);
        var special  = (episode.ParentIndex ?? 0) == 0;
        var siblings = await PlayerPolicy.Items(db, principal)
            .Where(e => e.Type == CatalogItemType.Episode && e.GrandparentId == showId && (special ? (e.ParentIndex ?? 0) == 0 : e.ParentIndex > 0))
            .Select(e => new EpisodeFacts(e.Id, showId, e.ParentIndex ?? 0, e.Index, e.SortTitle, e.IsAvailable, e.DefaultFileId, false, 0, null, null))
            .ToListAsync(cancellationToken);
        var ordered = NextUpResolver.InOrder(siblings);
        var at = ordered.FindIndex(e => e.Id == episode.Id);
        if (at < 0) return (null, null);
        int? previousId = at > 0 ? ordered[at - 1].Id : null;
        int? nextId     = at + 1 < ordered.Count ? ordered[at + 1].Id : null;
        var ids = new[] { previousId, nextId }.OfType<int>().ToList();
        var summaries = (await ItemSummaries.LoadAsync(db, principal, ids, cancellationToken)).ToDictionary(s => s.Id);
        ItemRefView? previous = previousId is { } p && summaries.TryGetValue(p, out var before)
            ? new ItemRefView { Id = before.Id, Type = before.Type, Title = before.Title, Index = before.Index, Artwork = before.Artwork }
            : null;
        var next = nextId is { } n ? summaries.GetValueOrDefault(n) : null;
        return (previous, next);
    }

    /// <summary> Albums by the artist, albums of others it performs on, and its most played tracks. </summary>
    private static async Task<ArtistDetailView> ArtistAsync(MediaServerDbContext db, PlayerPrincipal principal, CatalogItem artist, ItemSummaryView summary,
                                                            CancellationToken cancellationToken)
    {
        var artistId = artist.Id;
        var userId   = principal.UserId;
        var visible  = PlayerPolicy.Items(db, principal);
        var albums   = await ChildRows(db, principal, artist).ToListAsync(cancellationToken);

        var performed = db.TrackArtists.Where(link => link.ArtistId == artistId).Select(link => link.TrackId);
        var appearsOnIds = visible.Where(t => t.Type == CatalogItemType.Track && performed.Contains(t.Id) && t.ParentId != null).Select(t => t.ParentId!.Value);
        var appearsOn = await visible
            .Where(a => a.Type == CatalogItemType.Album && a.ParentId != artistId && appearsOnIds.Contains(a.Id))
            .OrderBy(a => a.Year == null).ThenByDescending(a => a.Year).ThenBy(a => a.SortTitle).ThenBy(a => a.Id)
            .Take(200).Select(ItemSummaries.Projection).ToListAsync(cancellationToken);

        var states = db.UserItemStates.AsNoTracking().Where(s => s.PlayerUserId == userId);
        var topTrackIds = await (from t in visible
                                 where t.Type == CatalogItemType.Track && (t.GrandparentId == artistId || performed.Contains(t.Id))
                                 join album in visible on t.ParentId equals album.Id
                                 join state in states on t.Id equals state.CatalogItemId into joined
                                 from s in joined.DefaultIfEmpty()
                                 orderby (s == null ? 0 : s.PlayCount) descending, album.Year == null, album.Year descending, album.Id, t.ParentIndex, t.Index, t.Id
                                 select t.Id).Take(TopTrackCount).ToListAsync(cancellationToken);

        return new ArtistDetailView(summary)
        {
            Overview  = artist.Overview,
            Credits   = CreditView.From(artist.CreditsJson),
            Albums    = await ItemSummaries.FromRowsAsync(db, principal, albums, cancellationToken),
            AppearsOn = await ItemSummaries.FromRowsAsync(db, principal, appearsOn, cancellationToken),
            TopTracks = await ItemSummaries.LoadAsync(db, principal, topTrackIds, cancellationToken),
        };
    }

    /// <summary> <c>TrailersJson</c> verbatim as <c>[{name, site, key}]</c> (<c>null</c> or unreadable → empty). </summary>
    private static List<TrailerView> Trailers(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Array) return [];
            var trailers = new List<TrailerView>();
            foreach (var entry in document.RootElement.EnumerateArray())
            {
                string? Text(string name) => entry.ValueKind == JsonValueKind.Object && entry.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
                    ? value.GetString() : null;
                if (Text("key") is { } key && Text("site") is { } site) trailers.Add(new TrailerView(Text("name") ?? "", site, key));
            }
            return trailers;
        }
        catch (JsonException)
        {
            return [];
        }
    }
}
