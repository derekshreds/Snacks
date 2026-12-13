using System.Globalization;
using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Snacks.MediaServer.Accounts;
using Snacks.MediaServer.Data;
using Snacks.MediaServer.Library.Cataloging;

namespace Snacks.MediaServer.Api.Browse;

/// <summary>
///     The parsed query of <c>GET /items</c> and <c>GET /items/index</c>. <see cref="Key"/> is its
///     canonical form (part of the ETag).
/// </summary>
public sealed record ItemsFilter
{
    /// <summary> Default <c>type</c> when the query has none. </summary>
    public static readonly IReadOnlyList<CatalogItemType> DefaultTypes =
        [CatalogItemType.Movie, CatalogItemType.Show, CatalogItemType.Artist, CatalogItemType.Album];

    /// <summary> Item types (at least one). </summary>
    public required IReadOnlyList<CatalogItemType> Types { get; init; }

    /// <summary> Library filter. </summary>
    public int? LibraryId { get; init; }

    /// <summary> Genre name (case-insensitive). </summary>
    public string? Genre { get; init; }

    /// <summary> First year of a decade. </summary>
    public int? Decade { get; init; }

    /// <summary> Certification labels. </summary>
    public IReadOnlyList<string>? ContentRatings { get; init; }

    /// <summary> <c>4K</c>, <c>HD</c> or <c>SD</c>. </summary>
    public string? Resolution { get; init; }

    /// <summary> HDR filter. </summary>
    public bool? Hdr { get; init; }

    /// <summary> <c>true</c>, <c>false</c> or <c>inProgress</c>. </summary>
    public string? Watched { get; init; }

    /// <summary> My List filter. </summary>
    public bool? InMyList { get; init; }

    /// <summary> Sort key. </summary>
    public string Sort { get; init; } = "title";

    /// <summary> Seed of <c>sort=random</c>. </summary>
    public long? Seed { get; init; }

    /// <summary> Descending order. </summary>
    public bool Descending { get; init; }

    /// <summary> Offset. </summary>
    public int Skip { get; init; }

    /// <summary> Page size (≤ 200). </summary>
    public int Take { get; init; } = 60;

    /// <summary> Canonical form of every member (filters, sort, order, seed, paging). </summary>
    public string Key => string.Join('|',
        "t=" + string.Join(',', Types.Select(ItemSummaries.TypeName)),
        "l=" + LibraryId, "g=" + Genre?.ToLowerInvariant(), "d=" + Decade, "r=" + (ContentRatings == null ? "" : string.Join(',', ContentRatings)),
        "q=" + Resolution, "h=" + Hdr, "w=" + Watched, "m=" + InMyList,
        "s=" + Sort, "o=" + (Descending ? "desc" : "asc"), "x=" + Seed, "k=" + Skip, "n=" + Take);

    /// <summary> Sorts and their natural direction (descending unless noted). </summary>
    public static readonly IReadOnlyDictionary<string, bool> Sorts = new Dictionary<string, bool>(StringComparer.Ordinal)
    {
        ["added"] = true, ["title"] = false, ["year"] = true, ["rating"] = true, ["lastPlayed"] = true,
        ["listAdded"] = true, ["episodeAdded"] = true, ["random"] = false,
    };

    /// <summary> Parses a query string; every problem is reported in one <c>400 bad_request</c> sentence. </summary>
    /// <param name="query"> The request query. </param>
    /// <param name="forIndex"> <c>/items/index</c>: sort must be <c>title</c>; paging is ignored. </param>
    public static PlayerOutcome<ItemsFilter> Parse(IQueryCollection query, bool forIndex)
    {
        ArgumentNullException.ThrowIfNull(query);
        var problems = new List<string>();
        string? Text(string name) => query.TryGetValue(name, out var values) && values.Count > 0 && !string.IsNullOrEmpty(values[0]) ? values[0]!.Trim() : null;

        var types = ParseTypes(Text("type"), problems) ?? DefaultTypes;

        int? libraryId = null;
        if (Text("libraryId") is { } library)
        {
            if (int.TryParse(library, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0) libraryId = id;
            else problems.Add("libraryId must be a positive integer.");
        }

        var genre = Text("genre");
        if (genre is { Length: > 100 }) problems.Add("genre must be at most 100 characters.");

        int? decade = null;
        if (Text("decade") is { } decadeText)
        {
            var digits = decadeText.EndsWith('s') ? decadeText[..^1] : decadeText;
            if (int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var year) && year is >= 1800 and <= 2200 && year % 10 == 0) decade = year;
            else problems.Add("decade must be a decade's first year, e.g. 1990.");
        }

        IReadOnlyList<string>? ratings = null;
        if (Text("contentRating") is { } ratingText)
        {
            var list = ratingText.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct(StringComparer.Ordinal).ToList();
            if (list.Count == 0 || list.Count > 20 || list.Any(r => r.Length > 32)) problems.Add("contentRating must be up to 20 certifications of at most 32 characters.");
            else ratings = list;
        }

        var resolution = Text("resolution");
        if (resolution != null && resolution is not ("4K" or "HD" or "SD")) problems.Add("resolution must be 4K, HD or SD.");

        var hdr      = ParseBool(Text("hdr"), "hdr", problems);
        var inMyList = ParseBool(Text("inMyList"), "inMyList", problems);

        var watched = Text("watched");
        if (watched != null && watched is not ("true" or "false" or "inProgress")) problems.Add("watched must be true, false or inProgress.");

        var sort = Text("sort") ?? "title";
        if (!Sorts.ContainsKey(sort)) problems.Add("sort must be one of " + string.Join(", ", Sorts.Keys) + ".");
        else if (forIndex && sort != "title") problems.Add("The letter index needs sort=title.");

        long? seed = null;
        if (Text("seed") is { } seedText)
        {
            if (long.TryParse(seedText, NumberStyles.None, CultureInfo.InvariantCulture, out var value) && value <= int.MaxValue) seed = value;
            else problems.Add("seed must be an integer from 0 to 2147483647.");
        }
        if (sort == "random" && seed == null && !forIndex) problems.Add("sort=random requires a seed.");

        var order = Text("order");
        if (order != null && order is not ("asc" or "desc")) problems.Add("order must be asc or desc.");

        var skip = 0;
        var take = 60;
        if (!forIndex)
        {
            if (Text("skip") is { } skipText && (!int.TryParse(skipText, NumberStyles.None, CultureInfo.InvariantCulture, out skip) || skip > 10_000_000))
                problems.Add("skip must be an integer from 0 to 10000000.");
            if (Text("take") is { } takeText)
            {
                if (int.TryParse(takeText, NumberStyles.None, CultureInfo.InvariantCulture, out take)) take = Math.Min(take, 200);
                else problems.Add("take must be an integer from 0 to 200.");
            }
        }

        if (problems.Count > 0) return PlayerFailure.BadRequest(string.Join(" ", problems));
        return new ItemsFilter
        {
            Types          = types,
            LibraryId      = libraryId,
            Genre          = genre,
            Decade         = decade,
            ContentRatings = ratings,
            Resolution     = resolution,
            Hdr            = hdr,
            Watched        = watched,
            InMyList       = inMyList,
            Sort           = sort,
            Seed           = sort == "random" ? seed : null,
            Descending     = sort != "random" && (order == null ? Sorts.GetValueOrDefault(sort) : order == "desc"),
            Skip           = forIndex ? 0 : skip,
            Take           = forIndex ? 0 : take,
        };
    }

    /// <summary> Parses a comma list of item types; <see langword="null"/> when absent (problems recorded). </summary>
    /// <param name="text"> The parameter value. </param>
    /// <param name="problems"> Problem sentences. </param>
    public static IReadOnlyList<CatalogItemType>? ParseTypes(string? text, List<string> problems)
    {
        if (text == null) return null;
        var types = new List<CatalogItemType>();
        foreach (var part in text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            CatalogItemType? type = part switch
            {
                "movie" => CatalogItemType.Movie, "show" => CatalogItemType.Show, "season" => CatalogItemType.Season,
                "episode" => CatalogItemType.Episode, "artist" => CatalogItemType.Artist, "album" => CatalogItemType.Album,
                "track" => CatalogItemType.Track, _ => null,
            };
            if (type == null) { problems.Add($"Unknown type \"{(part.Length > 20 ? part[..20] : part)}\"."); continue; }
            if (!types.Contains(type.Value)) types.Add(type.Value);
        }
        if (types.Count == 0 && problems.Count == 0) problems.Add("type must list at least one of movie, show, season, episode, artist, album, track.");
        return types;
    }

    private static bool? ParseBool(string? text, string name, List<string> problems)
    {
        if (text == null) return null;
        if (text is "true" or "1") return true;
        if (text is "false" or "0") return false;
        problems.Add($"{name} must be true or false.");
        return null;
    }
}

/// <summary>
///     <c>GET /items</c> (+ facets) and <c>GET /items/index</c> over <see cref="PlayerPolicy.Items"/>: every filter, sort,
///     facet, count and letter is computed in SQL on the profile's visible items, in a fixed number of statements whatever
///     the page size (count, page, ≤ 7 for the summaries, 5 facets on the first page).
/// </summary>
public static class ItemsQuery
{
    /// <summary> Bits of the HDR badges (HDR10, HDR10+, HLG, DV). </summary>
    private const int HdrBits = (int)(CatalogBadges.Hdr10 | CatalogBadges.Hdr10Plus | CatalogBadges.Hlg | CatalogBadges.DolbyVision);

    /// <summary> Modulus of the seeded shuffle (2^31 − 1, prime): keeps every product below 2^63 in SQLite's integers. </summary>
    private const long ShufflePrime = 2_147_483_647;

    /// <summary> The facet dimensions (each is counted with the other filters applied). </summary>
    private enum Dimension { None, Genre, Decade, ContentRating, Resolution, Hdr }

    /******************************************************************
     *  Routes
     ******************************************************************/

    /// <summary> <c>GET /items</c>: the page, the total and (first page) facets. </summary>
    /// <param name="db"> The context. </param>
    /// <param name="principal"> The profile. </param>
    /// <param name="filter"> The parsed query (library access already checked). </param>
    /// <param name="cancellationToken"> Cancellation. </param>
    public static async Task<ItemsPageView> PageAsync(MediaServerDbContext db, PlayerPrincipal principal, ItemsFilter filter, CancellationToken cancellationToken)
    {
        var filtered = Filtered(db, principal, filter, Dimension.None);
        var total    = await filtered.CountAsync(cancellationToken);
        var rows     = filter.Take == 0 || filter.Skip >= total
            ? []
            : await Sorted(db, principal, filtered, filter).Skip(filter.Skip).Take(filter.Take).Select(ItemSummaries.Projection).ToListAsync(cancellationToken);
        var items    = await ItemSummaries.FromRowsAsync(db, principal, rows, cancellationToken);
        var facets   = filter.Skip == 0 ? await FacetsAsync(db, principal, filter, cancellationToken) : null;
        return new ItemsPageView { Items = items, Total = total, Facets = facets };
    }

    /// <summary> <c>GET /items/index</c>: offset and count of every rail letter in the title order of the filtered set. </summary>
    /// <param name="db"> The context. </param>
    /// <param name="principal"> The profile. </param>
    /// <param name="filter"> The parsed query. </param>
    /// <param name="cancellationToken"> Cancellation. </param>
    public static async Task<LetterIndexView> IndexAsync(MediaServerDbContext db, PlayerPrincipal principal, ItemsFilter filter, CancellationToken cancellationToken)
    {
        var counts = await Filtered(db, principal, filter, Dimension.None)
            .GroupBy(item => EF.Functions.Glob(item.SortTitle, "[a-z]*") ? item.SortTitle.Substring(0, 1).ToUpper() : "#")
            .Select(group => new { Letter = group.Key, Count = group.Count() })
            .ToListAsync(cancellationToken);
        var byLetter = counts.ToDictionary(entry => entry.Letter, entry => entry.Count, StringComparer.Ordinal);

        var letters = new[] { "#" }.Concat(Enumerable.Range('A', 26).Select(c => ((char)c).ToString())).ToList();
        if (filter.Descending) letters.Reverse();
        var total   = byLetter.Values.Sum();
        var entries = new LetterEntry[letters.Count];
        var offset  = 0;
        for (var i = 0; i < letters.Count; i++)
        {
            var count = byLetter.GetValueOrDefault(letters[i]);
            entries[i] = new LetterEntry(letters[i], Math.Min(offset, total), count);
            offset += count;
        }
        return new LetterIndexView(entries);
    }

    /******************************************************************
     *  Filtering
     ******************************************************************/

    /// <summary> The profile's visible items matching every filter of <paramref name="filter"/> except <paramref name="except"/>. </summary>
    private static IQueryable<CatalogItem> Filtered(MediaServerDbContext db, PlayerPrincipal principal, ItemsFilter filter, Dimension except)
    {
        var types  = filter.Types.ToArray();
        var userId = principal.UserId;
        var states = db.UserItemStates.AsNoTracking().Where(s => s.PlayerUserId == userId);
        var query  = PlayerPolicy.Items(db, principal).Where(item => types.Contains(item.Type));
        // A title of a deleted library leaves browse, the index and facets — but My List keeps it (greyed).
        if (filter.InMyList != true)
        {
            query = query.Where(PlayerPolicy.InSomeLibrary(db));
            // The Artists grid, shelves, A–Z index and facets all describe album artists.
            // A credit alone still gives a performer a searchable page and an Appears on section.
            if (types.Contains(CatalogItemType.Artist))
            {
                var albums = PlayerPolicy.Items(db, principal).Where(a => a.Type == CatalogItemType.Album)
                    .Where(PlayerPolicy.InSomeLibrary(db));
                if (filter.LibraryId is { } musicLibrary)
                    albums = albums.Where(a => db.CatalogItemLibraries.Any(m => m.CatalogItemId == a.Id && m.LibraryId == musicLibrary));
                var owners = albums.Where(a => a.ParentId != null).Select(a => a.ParentId!.Value);
                query = query.Where(item => item.Type != CatalogItemType.Artist || owners.Contains(item.Id));
            }
        }

        if (filter.LibraryId is { } libraryId)
        {
            var memberships = db.CatalogItemLibraries;
            query = query.Where(item => memberships.Any(m => m.CatalogItemId == item.Id && m.LibraryId == libraryId));
        }

        if (filter.Genre is { } genre && except != Dimension.Genre)
        {
            var lower  = genre.ToLowerInvariant();
            var links  = db.ItemGenres;
            var genres = db.Genres;
            query = query.Where(item => links.Any(link => link.CatalogItemId == item.Id
                                                           && genres.Any(g => g.Id == link.GenreId && (g.Name == genre || g.Name.ToLower() == lower))));
        }

        if (filter.Decade is { } decade && except != Dimension.Decade)
        {
            var end = decade + 10;
            query = query.Where(item => item.Year >= decade && item.Year < end);
        }

        if (filter.ContentRatings is { } ratings && except != Dimension.ContentRating)
        {
            var list = ratings.ToArray();
            query = query.Where(item => item.ContentRating != null && list.Contains(item.ContentRating));
        }

        if (filter.Resolution is { } resolution && except != Dimension.Resolution)
        {
            var bit = (int)(resolution switch { "4K" => CatalogBadges.FourK, "HD" => CatalogBadges.Hd, _ => CatalogBadges.Sd });
            query = query.Where(item => (item.BadgesMask & bit) != 0);
        }

        if (filter.Hdr is { } hdr && except != Dimension.Hdr)
            query = hdr ? query.Where(item => (item.BadgesMask & HdrBits) != 0) : query.Where(item => (item.BadgesMask & HdrBits) == 0);

        if (filter.InMyList is { } listed)
            query = listed
                ? query.Where(item => states.Any(s => s.CatalogItemId == item.Id && s.InMyList))
                : query.Where(item => !states.Any(s => s.CatalogItemId == item.Id && s.InMyList));

        if (filter.Watched is { } watched)
            query = query.Where(WatchedPredicate(db, principal, states, watched));

        return query;
    }

    /// <summary>
    ///     <c>watched</c> per type. Movies/episodes: <c>true</c> = completed, <c>false</c> = not completed, <c>inProgress</c>
    ///     = position &gt; 0 and not completed. Shows/seasons over their visible available leaves (shows: regular episodes):
    ///     <c>true</c> = at least one and all watched, <c>false</c> = watchedLeafCount &lt; leafCount, <c>inProgress</c> = some
    ///     but not all watched, or a leaf in progress. Tracks/albums use "played" for watched; artists are never watched.
    /// </summary>
    private static Expression<Func<CatalogItem, bool>> WatchedPredicate(MediaServerDbContext db, PlayerPrincipal principal,
                                                                        IQueryable<UserItemState> states, string watched)
    {
        var leaves = PlayerPolicy.Items(db, principal, requireAvailable: true);
        const CatalogItemType Movie = CatalogItemType.Movie, Episode = CatalogItemType.Episode, Show = CatalogItemType.Show,
                              Season = CatalogItemType.Season, Track = CatalogItemType.Track, Album = CatalogItemType.Album;

        return watched switch
        {
            "true" => item =>
                ((item.Type == Movie || item.Type == Episode) && states.Any(s => s.CatalogItemId == item.Id && s.Completed))
                || (item.Type == Track && states.Any(s => s.CatalogItemId == item.Id && s.PlayCount > 0))
                || (item.Type == Show
                    && leaves.Any(e => e.Type == Episode && e.GrandparentId == item.Id && e.ParentIndex > 0)
                    && !leaves.Any(e => e.Type == Episode && e.GrandparentId == item.Id && e.ParentIndex > 0
                                        && !states.Any(s => s.CatalogItemId == e.Id && s.Completed)))
                || (item.Type == Season
                    && leaves.Any(e => e.Type == Episode && e.ParentId == item.Id)
                    && !leaves.Any(e => e.Type == Episode && e.ParentId == item.Id && !states.Any(s => s.CatalogItemId == e.Id && s.Completed)))
                || (item.Type == Album
                    && leaves.Any(t => t.Type == Track && t.ParentId == item.Id)
                    && !leaves.Any(t => t.Type == Track && t.ParentId == item.Id && !states.Any(s => s.CatalogItemId == t.Id && s.PlayCount > 0))),
            "false" => item =>
                ((item.Type == Movie || item.Type == Episode) && !states.Any(s => s.CatalogItemId == item.Id && s.Completed))
                || (item.Type == Track && !states.Any(s => s.CatalogItemId == item.Id && s.PlayCount > 0))
                || (item.Type == Show && leaves.Any(e => e.Type == Episode && e.GrandparentId == item.Id && e.ParentIndex > 0
                                                        && !states.Any(s => s.CatalogItemId == e.Id && s.Completed)))
                || (item.Type == Season && leaves.Any(e => e.Type == Episode && e.ParentId == item.Id
                                                          && !states.Any(s => s.CatalogItemId == e.Id && s.Completed)))
                || (item.Type == Album && leaves.Any(t => t.Type == Track && t.ParentId == item.Id
                                                         && !states.Any(s => s.CatalogItemId == t.Id && s.PlayCount > 0)))
                || item.Type == CatalogItemType.Artist,
            _ => item =>
                ((item.Type == Movie || item.Type == Episode) && states.Any(s => s.CatalogItemId == item.Id && s.PositionSeconds > 0 && !s.Completed))
                || (item.Type == Show
                    && ((leaves.Any(e => e.Type == Episode && e.GrandparentId == item.Id && e.ParentIndex > 0
                                         && states.Any(s => s.CatalogItemId == e.Id && s.Completed))
                         && leaves.Any(e => e.Type == Episode && e.GrandparentId == item.Id && e.ParentIndex > 0
                                            && !states.Any(s => s.CatalogItemId == e.Id && s.Completed)))
                        || leaves.Any(e => e.Type == Episode && e.GrandparentId == item.Id
                                           && states.Any(s => s.CatalogItemId == e.Id && s.PositionSeconds > 0 && !s.Completed))))
                || (item.Type == Season
                    && ((leaves.Any(e => e.Type == Episode && e.ParentId == item.Id && states.Any(s => s.CatalogItemId == e.Id && s.Completed))
                         && leaves.Any(e => e.Type == Episode && e.ParentId == item.Id && !states.Any(s => s.CatalogItemId == e.Id && s.Completed)))
                        || leaves.Any(e => e.Type == Episode && e.ParentId == item.Id
                                           && states.Any(s => s.CatalogItemId == e.Id && s.PositionSeconds > 0 && !s.Completed))))
                || (item.Type == Album
                    && leaves.Any(t => t.Type == Track && t.ParentId == item.Id && states.Any(s => s.CatalogItemId == t.Id && s.PlayCount > 0))
                    && leaves.Any(t => t.Type == Track && t.ParentId == item.Id && !states.Any(s => s.CatalogItemId == t.Id && s.PlayCount > 0))),
        };
    }

    /******************************************************************
     *  Sorting
     ******************************************************************/

    /// <summary>
    ///     When a title's newest episode arrived, for this profile: the denormalized <c>LastLeafAddedAt</c> — except for a
    ///     show seen by a library-restricted profile, which only counts the episodes it may see. An episode added to an
    ///     excluded library must not move a show up its "New episodes" row (nor reveal activity in that library). Rating
    ///     limits need no such care: a show's episodes carry its rating.
    /// </summary>
    /// <param name="db"> The context. </param>
    /// <param name="principal"> The profile. </param>
    internal static Expression<Func<CatalogItem, DateTime>> NewestLeafAdded(MediaServerDbContext db, PlayerPrincipal principal)
    {
        if (principal.Policy is not { AllLibraries: false }) return item => item.LastLeafAddedAt ?? item.AddedAt;
        // Shows only (one indexed GrandparentId lookup each, evaluated for shows alone): other types keep their own date.
        var episodes = PlayerPolicy.Items(db, principal).Where(leaf => leaf.Type == CatalogItemType.Episode);
        return item => item.Type == CatalogItemType.Show
            ? episodes.Where(leaf => leaf.GrandparentId == item.Id).Max(leaf => (DateTime?)leaf.AddedAt) ?? item.AddedAt
            : item.LastLeafAddedAt ?? item.AddedAt;
    }

    /// <summary> Orders <paramref name="query"/> by the filter's sort; ties by id (ascending), missing values last. </summary>
    private static IOrderedQueryable<CatalogItem> Sorted(MediaServerDbContext db, PlayerPrincipal principal, IQueryable<CatalogItem> query, ItemsFilter filter)
    {
        var userId = principal.UserId;
        var states = db.UserItemStates.AsNoTracking().Where(s => s.PlayerUserId == userId);
        var desc   = filter.Descending;
        IOrderedQueryable<CatalogItem> ordered = filter.Sort switch
        {
            "title" => desc
                ? query.OrderByDescending(item => EF.Functions.Glob(item.SortTitle, "[a-z]*")).ThenByDescending(item => item.SortTitle)
                : query.OrderBy(item => EF.Functions.Glob(item.SortTitle, "[a-z]*")).ThenBy(item => item.SortTitle),
            "added"        => desc ? query.OrderByDescending(item => item.AddedAt) : query.OrderBy(item => item.AddedAt),
            "year"         => NullsLast(query, item => item.Year, desc),
            "rating"       => NullsLast(query, item => item.CommunityRating, desc),
            "episodeAdded" => desc
                ? query.OrderByDescending(NewestLeafAdded(db, principal))
                : query.OrderBy(NewestLeafAdded(db, principal)),
            "lastPlayed"   => NullsLast(query, item => states.Where(s => s.CatalogItemId == item.Id).Select(s => s.LastPlayedAt).FirstOrDefault(), desc),
            "listAdded"    => NullsLast(query, item => states.Where(s => s.CatalogItemId == item.Id && s.InMyList).Select(s => s.MyListAddedAt).FirstOrDefault(), desc),
            _              => Shuffled(query, filter.Seed ?? 0),
        };
        return ordered.ThenBy(item => item.Id);
    }

    private static IOrderedQueryable<CatalogItem> NullsLast<TKey>(IQueryable<CatalogItem> query, Expression<Func<CatalogItem, TKey>> key, bool descending)
    {
        var isNull = Expression.Lambda<Func<CatalogItem, bool>>(Expression.Equal(key.Body, Expression.Constant(null, typeof(TKey))), key.Parameters);
        var first  = query.OrderBy(isNull);
        return descending ? first.ThenByDescending(key) : first.ThenBy(key);
    }

    /// <summary>
    ///     A deterministic shuffle for <c>sort=random&amp;seed=n</c>: a seeded, non-linear hash of the id computed in SQL
    ///     (<c>((id·a + b) mod p)² + c) mod p</c>), so every page of the same seed shows a consistent order.
    /// </summary>
    private static IOrderedQueryable<CatalogItem> Shuffled(IQueryable<CatalogItem> query, long seed)
    {
        var state = (ulong)seed;
        long Next(long max) => (long)(SplitMix64(ref state) % (ulong)(max - 1)) + 1;
        var a = Next(ShufflePrime);
        var b = Next(ShufflePrime);
        var c = Next(ShufflePrime);
        return query.OrderBy(item => ((((long)item.Id * a + b) % ShufflePrime) * (((long)item.Id * a + b) % ShufflePrime) + c) % ShufflePrime);
    }

    /// <summary> SplitMix64 step (deterministic across runtimes, unlike <see cref="Random"/>). </summary>
    /// <param name="state"> Generator state (advanced). </param>
    public static ulong SplitMix64(ref ulong state)
    {
        var z = state += 0x9E3779B97F4A7C15UL;
        z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
        z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
        return z ^ (z >> 31);
    }

    /******************************************************************
     *  Facets
     ******************************************************************/

    private static async Task<FacetsView> FacetsAsync(MediaServerDbContext db, PlayerPrincipal principal, ItemsFilter filter, CancellationToken cancellationToken)
    {
        var links  = db.ItemGenres.AsNoTracking();
        var genres = db.Genres.AsNoTracking();
        var genreCounts = await (from item in Filtered(db, principal, filter, Dimension.Genre)
                                 join link in links on item.Id equals link.CatalogItemId
                                 join genre in genres on link.GenreId equals genre.Id
                                 group genre by genre.Name into g
                                 select new { Name = g.Key, Count = g.Count() }).ToListAsync(cancellationToken);

        var decades = await Filtered(db, principal, filter, Dimension.Decade)
            .Where(item => item.Year != null)
            .GroupBy(item => item.Year!.Value / 10 * 10)
            .Select(g => new { Decade = g.Key, Count = g.Count() })
            .ToListAsync(cancellationToken);

        var ratings = await Filtered(db, principal, filter, Dimension.ContentRating)
            .Where(item => item.ContentRating != null)
            .GroupBy(item => new { item.ContentRating, item.RatingSystem })
            .Select(g => new { g.Key.ContentRating, g.Key.RatingSystem, Rank = g.Min(item => item.RatingRank), Count = g.Count() })
            .ToListAsync(cancellationToken);

        var resolutionMask = (int)(CatalogBadges.FourK | CatalogBadges.Hd | CatalogBadges.Sd);
        var resolutions = await Filtered(db, principal, filter, Dimension.Resolution)
            .GroupBy(item => item.BadgesMask & resolutionMask)
            .Select(g => new { Bits = g.Key, Count = g.Count() })
            .ToListAsync(cancellationToken);

        var hdr = await Filtered(db, principal, filter, Dimension.Hdr).CountAsync(item => (item.BadgesMask & HdrBits) != 0, cancellationToken);

        int Resolution(CatalogBadges bit) => resolutions.Where(r => (r.Bits & (int)bit) != 0).Sum(r => r.Count);
        var resolutionFacets = new[] { ("4K", CatalogBadges.FourK), ("HD", CatalogBadges.Hd), ("SD", CatalogBadges.Sd) }
            .Select(r => new ResolutionFacet(r.Item1, Resolution(r.Item2))).Where(r => r.Count > 0).ToList();

        return new FacetsView
        {
            Genres  = genreCounts.OrderByDescending(g => g.Count).ThenBy(g => g.Name, StringComparer.OrdinalIgnoreCase).Select(g => new GenreFacet(g.Name, g.Count)).ToList(),
            Decades = decades.OrderByDescending(d => d.Decade).Select(d => new DecadeFacet(d.Decade, d.Count)).ToList(),
            ContentRatings = ratings
                .GroupBy(r => r.ContentRating!, StringComparer.Ordinal)
                .Select(g => new { Rating = g.Key, System = g.Min(r => r.RatingSystem == RatingSystem.Tv ? 1 : 0), Rank = g.Min(r => r.Rank ?? int.MaxValue), Count = g.Sum(r => r.Count) })
                .OrderBy(r => r.System).ThenBy(r => r.Rank).ThenBy(r => r.Rating, StringComparer.Ordinal)
                .Select(r => new RatingFacet(r.Rating, r.Count)).ToList(),
            Resolutions = resolutionFacets,
            Hdr         = hdr,
        };
    }
}
