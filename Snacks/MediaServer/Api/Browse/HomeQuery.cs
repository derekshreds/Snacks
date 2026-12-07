using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Snacks.MediaServer.Accounts;
using Snacks.MediaServer.Api.State;
using Snacks.MediaServer.Data;

namespace Snacks.MediaServer.Api.Browse;

/// <summary>
///     <c>GET /home</c>: the hero and the rows, every one derived from <see cref="PlayerPolicy.Items"/>.
///     Row ids are collected first and summarized in one batch, so the statement count is fixed:
///     <list type="bullet">
///         <item><b>featured</b> (≤ 8): available movies and shows with a backdrop <em>and</em> a logo — a blend of recently
///               added, My List and never-watched titles, chosen and shuffled with a seed of (profile, six-hour bucket), so
///               the hero is stable for ~6 h (and the ETag with it);</item>
///         <item><b>continue</b>: in-progress movies and one card per show (its NextUp episode) by last play, at most 90 days
///               old, minus what the profile hid (until its next play);</item>
///         <item><b>recent-movies</b>, <b>recent-shows</b> ("New episodes", by the newest episode the profile may see —
///               <see cref="ItemsQuery.NewestLeafAdded"/>), <b>mylist</b> (movies and shows),
///               three <b>genre:&lt;name&gt;</b> rows picked from the profile's eight largest movie genres (seeded like the
///               hero) among those with at least <see cref="HomeOptions.MinGenreRowItems"/> titles (thinner genres are
///               skipped, never shown as one-card rows), <b>recent-music</b> (albums by their latest track play) and
///               <b>recent-albums</b>.</item>
///     </list>
///     Rows hold at most <see cref="RowSize"/> items; empty rows are omitted. Promotional rows (recently added, genres,
///     featured) only show available titles. Every card is a <see cref="HomeItemView"/>: the evidence, reasons and show
///     facts of <see cref="HomeEvidence"/> (a fixed number of batched statements more), and every row carries its
///     reason, layout, priority and landing flag (<see cref="HomeReasons"/>).
/// </summary>
public static class HomeQuery
{
    /// <summary> Items per row. </summary>
    public const int RowSize = 20;

    /// <summary> Featured items. </summary>
    public const int FeaturedSize = 8;

    /// <summary> Most recently added titles (with a backdrop and a logo) the featured selection draws from. </summary>
    public const int FeaturedRecentPool = 12;

    /// <summary> My List titles (with a backdrop and a logo) the featured selection draws from. </summary>
    public const int FeaturedListedPool = 4;

    /// <summary> The profile's largest movie genres the genre rows are picked from. </summary>
    public const int GenrePool = 8;

    /// <summary> The featured selection's stability window. </summary>
    public static readonly TimeSpan FeaturedWindow = TimeSpan.FromHours(6);

    /// <summary> The six-hour bucket of <paramref name="now"/> (part of the <c>/home</c> ETag). </summary>
    /// <param name="now"> UTC now. </param>
    public static long Bucket(DateTime now) => now.Ticks / FeaturedWindow.Ticks;

    /// <summary> Builds the home page with <see cref="HomeOptions.Default"/>. </summary>
    /// <param name="db"> The context. </param>
    /// <param name="principal"> The profile. </param>
    /// <param name="now"> UTC now. </param>
    /// <param name="cancellationToken"> Cancellation. </param>
    public static Task<HomeView> BuildAsync(MediaServerDbContext db, PlayerPrincipal principal, DateTime now, CancellationToken cancellationToken)
        => BuildAsync(db, principal, now, HomeOptions.Default, cancellationToken);

    /// <summary> Builds the home page. </summary>
    /// <param name="db"> The context. </param>
    /// <param name="principal"> The profile. </param>
    /// <param name="now"> UTC now. </param>
    /// <param name="options"> Row size floor and the viewer's time zone (both part of the ETag). </param>
    /// <param name="cancellationToken"> Cancellation. </param>
    public static async Task<HomeView> BuildAsync(MediaServerDbContext db, PlayerPrincipal principal, DateTime now, HomeOptions options,
                                                  CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);
        var userId    = principal.UserId;
        var states    = db.UserItemStates.AsNoTracking().Where(s => s.PlayerUserId == userId);
        var visible   = PlayerPolicy.Items(db, principal);
        var available = PlayerPolicy.Items(db, principal, requireAvailable: true);
        var seedState = ((ulong)(uint)userId << 32) ^ (ulong)Bucket(now);
        var seed      = ItemsQuery.SplitMix64(ref seedState);

        // ---- featured candidates ----
        var eligible = available.Where(i => (i.Type == CatalogItemType.Movie || i.Type == CatalogItemType.Show) && i.BackdropKey != null && i.LogoKey != null);
        var newest = ItemsQuery.NewestLeafAdded(db, principal);
        var recent = await eligible.OrderByDescending(newest).ThenByDescending(i => i.Id)
                                   .Select(i => i.Id).Take(FeaturedRecentPool).ToListAsync(cancellationToken);
        var listedFeatured = await (from i in eligible
                                    join s in states on i.Id equals s.CatalogItemId
                                    where s.InMyList
                                    orderby s.MyListAddedAt descending, i.Id
                                    select i.Id).Take(FeaturedListedPool).ToListAsync(cancellationToken);
        var unwatched = await ShuffledIds(eligible.Where(i => !states.Any(s => s.CatalogItemId == i.Id && (s.Completed || s.LastPlayedAt != null))),
                                          seed, 16, cancellationToken);
        var featuredIds = PickFeatured(recent, listedFeatured, unwatched, seed);

        // ---- poster rows ----
        var recentMovies = await available.Where(i => i.Type == CatalogItemType.Movie)
            .OrderByDescending(i => i.AddedAt).ThenByDescending(i => i.Id).Select(i => i.Id).Take(RowSize).ToListAsync(cancellationToken);
        var recentShowRows = await available.Where(i => i.Type == CatalogItemType.Show)
            .OrderByDescending(newest).ThenByDescending(i => i.Id).Select(WithDate(newest)).Take(RowSize).ToListAsync(cancellationToken);
        var recentShows = recentShowRows.Select(r => r.Id).ToList();
        // The newest episode the profile may see, per show of the row (its "added" reason).
        var newestEpisode = recentShowRows.ToDictionary(r => r.Id, r => DateTime.SpecifyKind(r.At, DateTimeKind.Utc));
        var myList = await (from i in visible
                            join s in states on i.Id equals s.CatalogItemId
                            where s.InMyList && (i.Type == CatalogItemType.Movie || i.Type == CatalogItemType.Show)
                            orderby s.MyListAddedAt descending, i.Id
                            select i.Id).Take(RowSize).ToListAsync(cancellationToken);

        // ---- genre rows: three of the profile's eight largest movie genres ----
        var topGenres = await (from i in available
                               where i.Type == CatalogItemType.Movie
                               join link in db.ItemGenres on i.Id equals link.CatalogItemId
                               group link by link.GenreId into g
                               orderby g.Count() descending, g.Key
                               select g.Key).Take(GenrePool).ToListAsync(cancellationToken);
        // Whether each candidate genre's row reaches the floor, with its name (one statement): genres below it are skipped
        // and the next of the seeded order takes their place, so a thin genre never becomes a one-card row. Each
        // count stops at the floor (a LIMIT per genre, not a count of every title of the eight genres).
        var rowEligible = available.Where(i => (i.Type == CatalogItemType.Movie || i.Type == CatalogItemType.Show) && i.PosterKey != null);
        var floor = Math.Clamp(options.MinGenreRowItems, 1, RowSize);
        var genreFacts = topGenres.Count == 0
            ? new Dictionary<int, (string Name, int Count)>()
            : (await db.Genres.AsNoTracking().Where(g => topGenres.Contains(g.Id))
                     .Select(g => new
                     {
                         g.Id, g.Name,
                         // (Ordered as the key is, so the LIMIT reads the genre's own index range and stops at the floor.)
                         Count = db.ItemGenres.Where(link => link.GenreId == g.Id && rowEligible.Any(i => i.Id == link.CatalogItemId))
                                   .OrderBy(link => link.CatalogItemId).Take(floor).Count(),
                     })
                     .ToListAsync(cancellationToken))
              .ToDictionary(g => g.Id, g => (g.Name, g.Count));
        var pickedGenres = Shuffle(topGenres, seed ^ 0x5bd1e995UL).Where(id => genreFacts.TryGetValue(id, out var fact) && fact.Count >= floor).Take(3).ToList();
        var genreRows = new List<(int GenreId, string Name, List<int> Ids)>();
        if (pickedGenres.Count > 0)
        {
            var names = genreFacts.ToDictionary(g => g.Key, g => g.Value.Name);
            foreach (var genreId in pickedGenres)
            {
                var ids = await (from i in available
                                 where (i.Type == CatalogItemType.Movie || i.Type == CatalogItemType.Show) && i.PosterKey != null
                                       && db.ItemGenres.Any(link => link.CatalogItemId == i.Id && link.GenreId == genreId)
                                 orderby i.CommunityRating == null, i.CommunityRating descending, i.Id
                                 select i.Id).Take(RowSize).ToListAsync(cancellationToken);
                if (names.TryGetValue(genreId, out var name)) genreRows.Add((genreId, name, ids));
            }
        }

        // ---- music ----
        var recentMusic = await (from i in visible
                                 join s in states on i.Id equals s.CatalogItemId
                                 where i.Type == CatalogItemType.Album && s.LastPlayedAt != null
                                 orderby s.LastPlayedAt descending, i.Id
                                 select i.Id).Take(RowSize).ToListAsync(cancellationToken);
        var recentAlbums = await available.Where(i => i.Type == CatalogItemType.Album)
            .OrderByDescending(i => i.AddedAt).ThenByDescending(i => i.Id).Select(i => i.Id).Take(RowSize).ToListAsync(cancellationToken);

        // ---- continue watching ----
        // NextUp is read once for the whole page — the decisive episodes of Continue's candidate
        // shows and of every title a row may show as a show card (featured, new episodes, My List, genres; movie ids among them
        // match no show) in one pass, which the cards' facts (HomeEvidence) reuse. It was two passes of up to three statements.
        var nextUp = new HomeNextUp();
        var showCandidates = featuredIds.Concat(recentShows).Concat(myList).Concat(genreRows.SelectMany(r => r.Ids)).ToList();
        var continueIds = await ContinueAsync(db, principal, now, nextUp, showCandidates, cancellationToken);

        // ---- one summary batch for every card, then one evidence batch ----
        var all = featuredIds.Concat(continueIds).Concat(recentMovies).Concat(recentShows).Concat(myList)
                             .Concat(genreRows.SelectMany(r => r.Ids)).Concat(recentMusic).Concat(recentAlbums).Distinct().ToList();
        var evidence  = await HomeEvidence.LoadAsync(db, principal, all, continueIds, featuredIds, nextUp, cancellationToken);
        var clock     = new HomeClock(now, options.TimeZone);
        // The Continue cards' session-free trickplay references (one statement, only when a card resumes a video version).
        if (options.Trickplay != null && evidence.ContinueFiles.Count > 0)
            evidence.ContinueTrickplay = await options.Trickplay.ContinueReferencesAsync(db, evidence.ContinueFiles, cancellationToken);
        // The ready motion previews of the hero and the poster rows (never Continue or music), from memory (one statement only
        // for a profile limited to some libraries); missing ones are queued in page order and never waited for.
        if (options.Previews is { Enabled: true } previews)
        {
            var cards = evidence.PreviewCards(featuredIds.Concat(recentMovies).Concat(recentShows).Concat(myList).Concat(genreRows.SelectMany(r => r.Ids)));
            if (cards.Count > 0)
            {
                var ready  = await previews.ReadyAsync(db, principal, cards, cancellationToken);
                var tokens = PlayerArtworkTokens.For(db);
                evidence.Previews = ready.ToDictionary(r => r.Key, r => new HomePreview(r.Value.Url, tokens.Url(r.Value.PosterKey)));
            }
        }

        // Each title's evidence is written once per response: on its first card — the hero first, then the
        // rows in order — and every later card of it names that row (HomeItemView.EvidenceFrom).
        var featured = Featured(evidence, featuredIds, clock, newestEpisode);
        var firstRow = featured.ToDictionary(f => f.Id, _ => "featured");
        var rows = new List<HomeRowView>();
        void Row(string id, string title, string kind, IEnumerable<int> ids)
        {
            var cards = new List<HomeItemView>();
            foreach (var itemId in ids)
            {
                if (!evidence.Items.ContainsKey(itemId)) continue;
                var card = HomeReasons.Card(evidence, itemId, id, clock, newestEpisode);
                if (firstRow.TryGetValue(itemId, out var first)) card = HomeReasons.Repeat(evidence, card, first);
                else firstRow[itemId] = id;
                cards.Add(card);
            }
            if (cards.Count > 0) rows.Add(HomeReasons.RowOf(id, title, kind, cards, clock, newestEpisode));
        }
        Row("continue", "Continue watching", "continue", continueIds);
        Row("recent-movies", "Recently added movies", "posters", recentMovies);
        Row("recent-shows", "New episodes", "posters", recentShows);
        Row("mylist", "My list", "posters", myList);
        foreach (var (_, name, ids) in genreRows) Row("genre:" + name, name, "posters", ids);
        Row("recent-music", "Recently played", "squares", recentMusic);
        Row("recent-albums", "Recently added albums", "squares", recentAlbums);
        return new HomeView(featured, rows);
    }

    /// <summary> An id and a date, projected in SQL. </summary>
    private sealed class IdAndDate
    {
        public int Id { get; init; }

        public DateTime At { get; init; }
    }

    /// <summary> <c>item => new IdAndDate { Id = item.Id, At = date(item) }</c> over <paramref name="date"/>'s own parameter. </summary>
    private static Expression<Func<CatalogItem, IdAndDate>> WithDate(Expression<Func<CatalogItem, DateTime>> date)
    {
        var item = date.Parameters[0];
        return Expression.Lambda<Func<CatalogItem, IdAndDate>>(
            Expression.MemberInit(Expression.New(typeof(IdAndDate)),
                                  Expression.Bind(typeof(IdAndDate).GetProperty(nameof(IdAndDate.Id))!, Expression.Property(item, nameof(CatalogItem.Id))),
                                  Expression.Bind(typeof(IdAndDate).GetProperty(nameof(IdAndDate.At))!, date.Body)),
            item);
    }

    /******************************************************************
     *  Continue watching
     ******************************************************************/

    /// <summary> Candidate pages Continue watching reads at most (each <see cref="RowSize"/> × 2 rows). </summary>
    public const int ContinuePages = 4;

    /// <summary>
    ///     Card ids of Continue watching, newest first: in-progress movies and, per show, its NextUp episode; within
    ///     <see cref="PlaybackRules.ContinueWindow"/>; minus items hidden since their last play; at most <see cref="RowSize"/>.
    ///     Shows are candidates only while they can produce a card — an in-progress episode, or a completed one plus an
    ///     available regular episode not yet completed — so caught-up shows (a bulk "mark watched" stamps them all) never
    ///     crowd real progress out of the row; candidates are read a page at a time (at most <see cref="ContinuePages"/>)
    ///     until the row is full.
    /// </summary>
    /// <param name="db"> The context. </param>
    /// <param name="principal"> The profile. </param>
    /// <param name="now"> UTC now. </param>
    /// <param name="cancellationToken"> Cancellation. </param>
    public static Task<List<int>> ContinueAsync(MediaServerDbContext db, PlayerPrincipal principal, DateTime now, CancellationToken cancellationToken)
        => ContinueAsync(db, principal, now, new HomeNextUp(), [], cancellationToken);

    /// <summary>
    ///     Continue watching's card ids (<see cref="ContinueAsync(MediaServerDbContext, PlayerPrincipal, DateTime, CancellationToken)"/>),
    ///     reading NextUp through <paramref name="nextUp"/>: the first candidate page's shows are read together with
    ///     <paramref name="alsoShows"/> (the other shows the page will carry), so the page needs one NextUp pass, not two.
    /// </summary>
    /// <param name="db"> The context. </param>
    /// <param name="principal"> The profile. </param>
    /// <param name="now"> UTC now. </param>
    /// <param name="nextUp"> The page's NextUp episodes (filled here, reused for the show cards). </param>
    /// <param name="alsoShows"> Ids of the page's other possible show cards, read in the same pass (ids of other types match no show). </param>
    /// <param name="cancellationToken"> Cancellation. </param>
    public static async Task<List<int>> ContinueAsync(MediaServerDbContext db, PlayerPrincipal principal, DateTime now, HomeNextUp nextUp,
                                                      IReadOnlyCollection<int> alsoShows, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(nextUp);
        ArgumentNullException.ThrowIfNull(alsoShows);
        var userId   = principal.UserId;
        var cutoff   = now - PlaybackRules.ContinueWindow;
        var states   = db.UserItemStates.AsNoTracking().Where(s => s.PlayerUserId == userId);
        var episodes = PlayerPolicy.Items(db, principal).Where(e => e.Type == CatalogItemType.Episode);
        var query = from s in states
                    where s.LastPlayedAt != null && s.LastPlayedAt >= cutoff
                          && (s.HiddenFromContinueAt == null || s.HiddenFromContinueAt < s.LastPlayedAt)
                    join i in PlayerPolicy.Items(db, principal) on s.CatalogItemId equals i.Id
                    where (i.Type == CatalogItemType.Movie && s.PositionSeconds > 0 && !s.Completed)
                          || (i.Type == CatalogItemType.Show
                              && (episodes.Any(e => e.GrandparentId == i.Id
                                                    && states.Any(es => es.CatalogItemId == e.Id && es.PositionSeconds > 0 && !es.Completed))
                                  || (episodes.Any(e => e.GrandparentId == i.Id && states.Any(es => es.CatalogItemId == e.Id && es.Completed))
                                      && episodes.Any(e => e.GrandparentId == i.Id && e.IsAvailable && e.ParentIndex > 0
                                                           && !states.Any(es => es.CatalogItemId == e.Id && es.Completed)))))
                    orderby s.LastPlayedAt descending, i.Id
                    select new { i.Id, i.Type };

        var cards = new List<int>();
        for (var page = 0; page < ContinuePages && cards.Count < RowSize; page++)
        {
            var candidates = await query.Skip(page * RowSize * 2).Take(RowSize * 2).ToListAsync(cancellationToken);
            var showIds = candidates.Where(c => c.Type == CatalogItemType.Show).Select(c => c.Id).ToList();
            await nextUp.EnsureAsync(db, principal, page == 0 ? showIds.Concat(alsoShows) : showIds, cancellationToken);
            foreach (var candidate in candidates)
            {
                if (candidate.Type == CatalogItemType.Movie) cards.Add(candidate.Id);
                else if (nextUp.Pick(candidate.Id, firstWhenUnwatched: false) is { } pick) cards.Add(pick.EpisodeId);
                if (cards.Count == RowSize) break;
            }
            if (candidates.Count < RowSize * 2) break;
        }
        return cards.Distinct().ToList();
    }

    /******************************************************************
     *  Featured
     ******************************************************************/

    /// <summary> Up to four recently added, two My List and the rest never-watched titles, deduplicated, shuffled. </summary>
    private static List<int> PickFeatured(List<int> recent, List<int> listed, List<int> unwatched, ulong seed)
    {
        var picked = new List<int>();
        void Take(IEnumerable<int> source, int count)
        {
            foreach (var id in source)
            {
                if (count <= 0 || picked.Count >= FeaturedSize) return;
                if (picked.Contains(id)) continue;
                picked.Add(id);
                count--;
            }
        }
        Take(Shuffle(recent, seed ^ 0x9e3779b9UL), 4);
        Take(listed, 2);
        Take(unwatched, FeaturedSize);
        Take(recent, FeaturedSize);
        return Shuffle(picked, seed ^ 0x85ebca6bUL);
    }

    /// <summary>
    ///     The featured cards: Home items (so the hero's stage has the same evidence as a row's) with their whole synopsis
    ///     (row cards carry ≤ 300 characters), the motion preview (null when none is ready) and a play target — a show's NextUp, or "Play S1 · E1" again once caught up (a show with no playable
    ///     episode is left out); a movie's Play or Resume.
    /// </summary>
    private static List<FeaturedItemView> Featured(HomeEvidence evidence, List<int> ids, HomeClock clock, IReadOnlyDictionary<int, DateTime> newestEpisode)
    {
        var featured = new List<FeaturedItemView>();
        foreach (var id in ids)
        {
            if (!evidence.Items.ContainsKey(id)) continue;
            var card = HomeReasons.Card(evidence, id, "featured", clock, newestEpisode);
            PlayTargetView? target;
            if (card.Type == "show")
            {
                target = card.PlayTarget;
                if (target == null) continue;
            }
            else
            {
                var resume = card.UserState is { Completed: false, PositionSeconds: > 0 };
                target = new PlayTargetView(card.Id, resume ? "Resume" : "Play", resume ? card.UserState.PositionSeconds : 0, card.DurationSeconds);
            }
            featured.Add(new FeaturedItemView(card) { Overview = evidence.FullOverviews.GetValueOrDefault(id), PlayTarget = target });
        }
        return featured;
    }

    /******************************************************************
     *  Seeded selection
     ******************************************************************/

    /// <summary> Up to <paramref name="take"/> ids of <paramref name="query"/> in a seeded pseudo-random order (computed in SQL). </summary>
    private static Task<List<int>> ShuffledIds(IQueryable<CatalogItem> query, ulong seed, int take, CancellationToken cancellationToken)
    {
        const long prime = 2_147_483_647;
        var state = seed;
        var a = (long)(ItemsQuery.SplitMix64(ref state) % (prime - 1)) + 1;
        var b = (long)(ItemsQuery.SplitMix64(ref state) % (prime - 1)) + 1;
        return query.OrderBy(i => (((long)i.Id * a + b) % prime) * (((long)i.Id * a + b) % prime) % prime).ThenBy(i => i.Id)
                    .Select(i => i.Id).Take(take).ToListAsync(cancellationToken);
    }

    /// <summary> Deterministic Fisher–Yates shuffle. </summary>
    private static List<int> Shuffle(IReadOnlyList<int> source, ulong seed)
    {
        var list  = source.ToList();
        var state = seed;
        for (var i = list.Count - 1; i > 0; i--)
        {
            var j = (int)(ItemsQuery.SplitMix64(ref state) % (ulong)(i + 1));
            (list[i], list[j]) = (list[j], list[i]);
        }
        return list;
    }
}

/// <summary>
///     The NextUp episodes of one <c>/home</c> build: <see cref="NextUpResolver.LoadDecisiveAsync"/>'s
///     decisive episodes per show, loaded once for every show the page needs — Continue watching's candidates and the show
///     cards' facts (<see cref="HomeEvidence"/>) share one pass. A show's set does not depend on the other shows read with
///     it, so every <see cref="NextUpResolver.Pick"/> over it answers as a pass of its own would. Shows already read are
///     never read again; ids that are not visible shows simply have no episodes.
/// </summary>
public sealed class HomeNextUp
{
    private readonly Dictionary<int, List<EpisodeFacts>> _byShow = new();
    private readonly HashSet<int> _read = new();

    /// <summary> Reads the decisive episodes of the <paramref name="showIds"/> not read yet (at most three statements; none when all were). </summary>
    /// <param name="db"> The context. </param>
    /// <param name="principal"> The profile (episodes through <see cref="PlayerPolicy"/>). </param>
    /// <param name="showIds"> Show ids (other ids match nothing). </param>
    /// <param name="cancellationToken"> Cancellation. </param>
    public async Task EnsureAsync(MediaServerDbContext db, PlayerPrincipal principal, IEnumerable<int> showIds, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(showIds);
        var missing = showIds.Where(id => !_read.Contains(id)).Distinct().ToList();
        if (missing.Count == 0) return;
        foreach (var episode in await NextUpResolver.LoadDecisiveAsync(db, principal, missing, cancellationToken))
        {
            if (!_byShow.TryGetValue(episode.ShowId, out var list)) _byShow[episode.ShowId] = list = new List<EpisodeFacts>();
            list.Add(episode);
        }
        _read.UnionWith(missing);
    }

    /// <summary> The decisive episodes of a show read before (empty when it has none the profile may see). </summary>
    /// <param name="showId"> A show id passed to <see cref="EnsureAsync"/>. </param>
    public IReadOnlyList<EpisodeFacts> EpisodesOf(int showId)
        => _read.Contains(showId) ? _byShow.TryGetValue(showId, out var list) ? list : [] : throw new InvalidOperationException($"show {showId} was not read");

    /// <summary> <see cref="NextUpResolver.Pick"/> over the show's decisive episodes (<see langword="null"/> when none). </summary>
    /// <param name="showId"> A show id passed to <see cref="EnsureAsync"/>. </param>
    /// <param name="firstWhenUnwatched"> See <see cref="NextUpResolver.Pick"/>. </param>
    public NextUpPick? Pick(int showId, bool firstWhenUnwatched)
    {
        var episodes = EpisodesOf(showId);
        return episodes.Count == 0 ? null : NextUpResolver.Pick(episodes, firstWhenUnwatched);
    }
}
