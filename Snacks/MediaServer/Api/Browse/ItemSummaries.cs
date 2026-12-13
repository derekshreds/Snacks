using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Query;
using Snacks.MediaServer.Accounts;
using Snacks.MediaServer.Api.State;
using Snacks.MediaServer.Catalog.Artwork;
using Snacks.MediaServer.Data;
using Snacks.MediaServer.Library.Cataloging;

namespace Snacks.MediaServer.Api.Browse;

/// <summary>
///     The columns of a <see cref="CatalogItem"/> an <c>ItemSummary</c> needs (no overview, trailers or other large
///     text), projected in SQL by <see cref="ItemSummaries.Projection"/>.
/// </summary>
public sealed class SummaryRow
{
    /// <summary> Item id. </summary>
    public int Id { get; init; }

    /// <summary> Type. </summary>
    public CatalogItemType Type { get; init; }

    /// <summary> Parent id. </summary>
    public int? ParentId { get; init; }

    /// <summary> Grandparent id. </summary>
    public int? GrandparentId { get; init; }

    /// <summary> Index. </summary>
    public int? Index { get; init; }

    /// <summary> Parent index. </summary>
    public int? ParentIndex { get; init; }

    /// <summary> Title. </summary>
    public string Title { get; init; } = "";

    /// <summary> Sort title. </summary>
    public string SortTitle { get; init; } = "";

    /// <summary> Year. </summary>
    public int? Year { get; init; }

    /// <summary> Track performer. </summary>
    public string? ArtistName { get; init; }

    /// <summary> Certification. </summary>
    public string? ContentRating { get; init; }

    /// <summary> Runtime. </summary>
    public int? RuntimeMinutes { get; init; }

    /// <summary> Default version duration. </summary>
    public double? DurationSeconds { get; init; }

    /// <summary> Community rating. </summary>
    public double? CommunityRating { get; init; }

    /// <summary> Poster key. </summary>
    public string? PosterKey { get; init; }

    /// <summary> Backdrop key. </summary>
    public string? BackdropKey { get; init; }

    /// <summary> Logo key. </summary>
    public string? LogoKey { get; init; }

    /// <summary> Thumb key. </summary>
    public string? ThumbKey { get; init; }

    /// <summary> Ambient colors. </summary>
    public string? ColorsJson { get; init; }

    /// <summary> Artwork sizes and logo tone (<see cref="ArtworkMeta"/>). </summary>
    public string? ArtworkMetaJson { get; init; }

    /// <summary> Badge bits. </summary>
    public int BadgesMask { get; init; }

    /// <summary> Added time. </summary>
    public DateTime AddedAt { get; init; }

    /// <summary> Availability. </summary>
    public bool IsAvailable { get; init; }

    /// <summary> Default version (leaves). </summary>
    public int? DefaultFileId { get; init; }
}

/// <summary>
///     Builds <c>ItemSummary</c>s for a page of items in a bounded number of set-based queries, whatever the page size:
///     the rows themselves (one projection), their parent/grandparent <c>ItemRef</c>s (one), genres (one) and the
///     profile's <c>userState</c> (<see cref="UserStates.ReadAsync"/>: own rows plus at most one grouped query per
///     container kind on the page). Every catalog read goes through <see cref="PlayerPolicy"/>; an item the profile may
///     not see is dropped (and a hidden parent is reported as <c>null</c>).
/// </summary>
public static class ItemSummaries
{
    /// <summary> SQL projection of the summary columns. </summary>
    public static readonly Expression<Func<CatalogItem, SummaryRow>> Projection = item => new SummaryRow
    {
        Id              = item.Id,
        Type            = item.Type,
        ParentId        = item.ParentId,
        GrandparentId   = item.GrandparentId,
        Index           = item.Index,
        ParentIndex     = item.ParentIndex,
        Title           = item.Title,
        SortTitle       = item.SortTitle,
        Year            = item.Year,
        ArtistName      = item.ArtistName,
        ContentRating   = item.ContentRating,
        RuntimeMinutes  = item.RuntimeMinutes,
        DurationSeconds = item.DurationSeconds,
        CommunityRating = item.CommunityRating,
        PosterKey       = item.PosterKey,
        BackdropKey     = item.BackdropKey,
        LogoKey         = item.LogoKey,
        ThumbKey        = item.ThumbKey,
        ColorsJson      = item.ColorsJson,
        ArtworkMetaJson = item.ArtworkMetaJson,
        BadgesMask      = item.BadgesMask,
        AddedAt         = item.AddedAt,
        IsAvailable     = item.IsAvailable,
        DefaultFileId   = item.DefaultFileId,
    };

    /// <summary> Badge labels in contract order, with their bits. </summary>
    private static readonly (CatalogBadges Bit, string Label)[] BadgeLabels =
    [
        (CatalogBadges.FourK, "4K"), (CatalogBadges.Hd, "HD"), (CatalogBadges.Sd, "SD"),
        (CatalogBadges.Hdr10, "HDR10"), (CatalogBadges.Hdr10Plus, "HDR10+"), (CatalogBadges.Hlg, "HLG"), (CatalogBadges.DolbyVision, "DV"),
        (CatalogBadges.Surround51, "5.1"), (CatalogBadges.Surround71, "7.1"), (CatalogBadges.Atmos, "Atmos"),
    ];

    /******************************************************************
     *  Loading
     ******************************************************************/

    /// <summary> Summaries of <paramref name="ids"/> in that order; ids the profile may not see (or unknown) are dropped. </summary>
    /// <param name="db"> The context. </param>
    /// <param name="principal"> The profile. </param>
    /// <param name="ids"> Item ids (duplicates keep their first position). </param>
    /// <param name="cancellationToken"> Cancellation. </param>
    public static async Task<List<ItemSummaryView>> LoadAsync(MediaServerDbContext db, PlayerPrincipal principal, IReadOnlyList<int> ids,
                                                              CancellationToken cancellationToken)
    {
        if (ids.Count == 0) return [];
        var distinct = ids.Distinct().ToArray();
        var rows = await PlayerPolicy.Items(db, principal).Where(item => distinct.Contains(item.Id)).Select(Projection).ToListAsync(cancellationToken);
        var byId = rows.ToDictionary(row => row.Id);
        var ordered = distinct.Where(byId.ContainsKey).Select(id => byId[id]).ToList();
        return await FromRowsAsync(db, principal, ordered, cancellationToken);
    }

    /// <summary> Summaries of rows already projected with <see cref="Projection"/> (from a policy-filtered query), in order. </summary>
    /// <param name="db"> The context. </param>
    /// <param name="principal"> The profile. </param>
    /// <param name="rows"> The rows. </param>
    /// <param name="cancellationToken"> Cancellation. </param>
    public static Task<List<ItemSummaryView>> FromRowsAsync(MediaServerDbContext db, PlayerPrincipal principal, IReadOnlyList<SummaryRow> rows,
                                                            CancellationToken cancellationToken)
        => FromRowsAsync(db, principal, rows,
                         refIds => PlayerPolicy.Items(db, principal).Where(item => refIds.Contains(item.Id)).Select(Projection).ToListAsync(cancellationToken),
                         cancellationToken);

    /// <summary>
    ///     <see cref="LoadAsync(MediaServerDbContext, PlayerPrincipal, IReadOnlyList{int}, CancellationToken)"/> with more
    ///     columns read in the same statements (not in a statement of their
    ///     own): <paramref name="extra"/> of every item the profile may see, <paramref name="refExtra"/> of every
    ///     parent/grandparent ref it may see. The summaries are exactly <see cref="LoadAsync(MediaServerDbContext, PlayerPrincipal, IReadOnlyList{int}, CancellationToken)"/>'s.
    /// </summary>
    /// <typeparam name="TExtra"> The items' extra columns. </typeparam>
    /// <typeparam name="TRefExtra"> The refs' extra columns. </typeparam>
    /// <param name="db"> The context. </param>
    /// <param name="principal"> The profile. </param>
    /// <param name="ids"> Item ids (duplicates keep their first position). </param>
    /// <param name="extra"> A projection of an item's extra columns (translated to SQL with the summary's). </param>
    /// <param name="refExtra"> A projection of a ref's extra columns. </param>
    /// <param name="cancellationToken"> Cancellation. </param>
    public static async Task<(List<ItemSummaryView> Summaries, Dictionary<int, TExtra> Extras, Dictionary<int, TRefExtra> RefExtras)> LoadAsync<TExtra, TRefExtra>(
        MediaServerDbContext db, PlayerPrincipal principal, IReadOnlyList<int> ids, Expression<Func<CatalogItem, TExtra>> extra,
        Expression<Func<CatalogItem, TRefExtra>> refExtra, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ids);
        var extras    = new Dictionary<int, TExtra>();
        var refExtras = new Dictionary<int, TRefExtra>();
        if (ids.Count == 0) return ([], extras, refExtras);
        var distinct = ids.Distinct().ToArray();
        var rows = await PlayerPolicy.Items(db, principal).Where(item => distinct.Contains(item.Id)).Select(With(extra)).ToListAsync(cancellationToken);
        foreach (var row in rows) extras[row.Row.Id] = row.Extra;
        var byId = rows.ToDictionary(row => row.Row.Id, row => row.Row);
        var ordered = distinct.Where(byId.ContainsKey).Select(id => byId[id]).ToList();
        var summaries = await FromRowsAsync(db, principal, ordered, async refIds =>
        {
            var refRows = await PlayerPolicy.Items(db, principal).Where(item => refIds.Contains(item.Id)).Select(With(refExtra)).ToListAsync(cancellationToken);
            foreach (var row in refRows) refExtras[row.Row.Id] = row.Extra;
            return refRows.Select(row => row.Row).ToList();
        }, cancellationToken);
        return (summaries, extras, refExtras);
    }

    /// <summary> A summary row and the extra columns projected with it. </summary>
    /// <typeparam name="TExtra"> The extra columns. </typeparam>
    public sealed class RowWith<TExtra>
    {
        /// <summary> The summary columns. </summary>
        public SummaryRow Row { get; init; } = null!;

        /// <summary> The extra columns. </summary>
        public TExtra Extra { get; init; } = default!;
    }

    /// <summary> <c>item => new RowWith { Row = Projection(item), Extra = extra(item) }</c> (one projection, one statement). </summary>
    private static Expression<Func<CatalogItem, RowWith<TExtra>>> With<TExtra>(Expression<Func<CatalogItem, TExtra>> extra)
    {
        ArgumentNullException.ThrowIfNull(extra);
        var item = Projection.Parameters[0];
        var type = typeof(RowWith<TExtra>);
        return Expression.Lambda<Func<CatalogItem, RowWith<TExtra>>>(
            Expression.MemberInit(Expression.New(type),
                                  Expression.Bind(type.GetProperty(nameof(RowWith<TExtra>.Row))!, Projection.Body),
                                  Expression.Bind(type.GetProperty(nameof(RowWith<TExtra>.Extra))!,
                                                  ReplacingExpressionVisitor.Replace(extra.Parameters[0], item, extra.Body))),
            item);
    }

    private static async Task<List<ItemSummaryView>> FromRowsAsync(MediaServerDbContext db, PlayerPrincipal principal, IReadOnlyList<SummaryRow> rows,
                                                                   Func<int[], Task<List<SummaryRow>>> loadRefs, CancellationToken cancellationToken)
    {
        if (rows.Count == 0) return [];

        var tokens = PlayerArtworkTokens.For(db);
        var refIds = rows.SelectMany(ParentIdsOf).Distinct().ToArray();
        var refs = refIds.Length == 0
            ? new Dictionary<int, ItemRefView>()
            : (await loadRefs(refIds)).ToDictionary(row => row.Id, row => RefOf(row, tokens));

        var genreHolders = rows.Where(row => row.Type is CatalogItemType.Movie or CatalogItemType.Show or CatalogItemType.Artist or CatalogItemType.Album)
                               .Select(row => row.Id).ToArray();
        var genres = genreHolders.Length == 0
            ? new Dictionary<int, List<string>>()
            : (await (from link in db.ItemGenres.AsNoTracking()
                      join genre in db.Genres.AsNoTracking() on link.GenreId equals genre.Id
                      where genreHolders.Contains(link.CatalogItemId)
                      orderby genre.Name
                      select new { link.CatalogItemId, genre.Name }).ToListAsync(cancellationToken))
                .GroupBy(entry => entry.CatalogItemId)
                .ToDictionary(group => group.Key, group => group.Select(entry => entry.Name).ToList());

        var states = await UserStates.ReadAsync(db, principal, rows.Select(row => (row.Id, row.Type)).ToList(), cancellationToken);

        // Availability on the artist row rolls up from albums. A guest found through search can
        // still play and queue songs from albums owned by someone else.
        var guests = rows.Where(row => row.Type == CatalogItemType.Artist && !row.IsAvailable).Select(row => row.Id).ToArray();
        var playableGuests = guests.Length == 0 ? null : await (
            from credit in db.TrackArtists
            where guests.Contains(credit.ArtistId)
            join track in PlayerPolicy.Items(db, principal, requireAvailable: true) on credit.TrackId equals track.Id
            select credit.ArtistId).Distinct().ToHashSetAsync(cancellationToken);
        return rows.Select(row =>
        {
            var item = Summary(row, refs, genres, states, tokens);
            return playableGuests?.Contains(row.Id) == true ? item with { Available = true } : item;
        }).ToList();
    }

    /******************************************************************
     *  Shapes
     ******************************************************************/

    /// <summary> The contract name of a type (<c>movie</c> …). </summary>
    /// <param name="type"> The type. </param>
    public static string TypeName(CatalogItemType type) => type switch
    {
        CatalogItemType.Movie   => "movie",
        CatalogItemType.Show    => "show",
        CatalogItemType.Season  => "season",
        CatalogItemType.Episode => "episode",
        CatalogItemType.Artist  => "artist",
        CatalogItemType.Album   => "album",
        _                       => "track",
    };

    /// <summary> Whether the type is a playable leaf (movie, episode, track). </summary>
    /// <param name="type"> The type. </param>
    public static bool IsLeaf(CatalogItemType type) => type is CatalogItemType.Movie or CatalogItemType.Episode or CatalogItemType.Track;

    /// <summary> The <c>ItemRef</c> of a row. </summary>
    /// <param name="row"> The row. </param>
    /// <param name="tokens"> The server's artwork URL tokens (<see cref="PlayerArtworkTokens.For"/>). </param>
    public static ItemRefView RefOf(SummaryRow row, PlayerArtworkTokens tokens) => new()
    {
        Id      = row.Id,
        Type    = TypeName(row.Type),
        Title   = row.Title,
        Index   = row.Index,
        Artwork = ArtworkOf(row.PosterKey, row.BackdropKey, row.LogoKey, row.ThumbKey, row.ColorsJson, row.ArtworkMetaJson, tokens),
    };

    /// <summary>
    ///     The <c>Artwork</c> object for stored keys, colors and sizes: URLs carry tokens, never content keys (invalid keys
    ///     are reported as missing, and so are their sizes).
    /// </summary>
    public static ArtworkView ArtworkOf(string? poster, string? backdrop, string? logo, string? thumb, string? colorsJson, string? metaJson,
                                        PlayerArtworkTokens tokens)
    {
        ArgumentNullException.ThrowIfNull(tokens);
        var meta = ArtworkMeta.Parse(metaJson);
        return new ArtworkView
        {
            Poster   = tokens.Url(poster),
            Backdrop = tokens.Url(backdrop),
            Logo     = tokens.Url(logo),
            Thumb    = tokens.Url(thumb),
            Colors   = ArtworkColors.Parse(colorsJson),
            Sizes    = new ArtworkSizesView(SizeOf(poster, meta.Poster), SizeOf(backdrop, meta.Backdrop), SizeOf(logo, meta.Logo), SizeOf(thumb, meta.Thumb)),
        };
    }

    /// <summary>
    ///     <paramref name="artwork"/> with the stage members the decision-first Home and the detail page draw from
    ///     (<c>backdropTextless</c>, <c>backdrops</c>, <c>logoTone</c>), from the item's stored artwork facts.
    /// </summary>
    /// <param name="artwork"> The item's artwork. </param>
    /// <param name="logoKey"> Its logo key (no logo, no tone). </param>
    /// <param name="metaJson"> <c>CatalogItem.ArtworkMetaJson</c>. </param>
    /// <param name="backdropsJson"> <c>CatalogItem.BackdropsJson</c>. </param>
    /// <param name="tokens"> The server's artwork URL tokens. </param>
    public static ArtworkView WithStage(ArtworkView artwork, string? logoKey, string? metaJson, string? backdropsJson, PlayerArtworkTokens tokens)
    {
        ArgumentNullException.ThrowIfNull(artwork);
        ArgumentNullException.ThrowIfNull(tokens);
        var backdrops = ArtworkBackdrops.Parse(backdropsJson)
            .Select(b => new ArtworkImageView(tokens.Url(b.Key)!, b.Width > 0 ? b.Width : null, b.Height > 0 ? b.Height : null))
            .ToList();
        return artwork with
        {
            BackdropTextless = backdrops.FirstOrDefault()?.Url,
            // Left out when none is known (never written as []).
            Backdrops        = backdrops.Count == 0 ? null : backdrops,
            LogoTone         = ArtworkKeys.IsValid(logoKey) ? ArtworkToneMeter.Name(ArtworkMeta.Parse(metaJson).LogoTone) : null,
        };
    }

    private static ArtworkSizeView? SizeOf(string? key, ArtworkSize? size)
        => ArtworkKeys.IsValid(key) && size is { } value ? new ArtworkSizeView(value.Width, value.Height) : null;

    /// <summary> Badge labels of a mask, in contract order. </summary>
    /// <param name="mask"> <c>CatalogItem.BadgesMask</c>. </param>
    public static IReadOnlyList<string> Badges(int mask)
    {
        if (mask == 0) return [];
        var badges = new List<string>(4);
        foreach (var (bit, label) in BadgeLabels)
            if (((CatalogBadges)mask & bit) != 0) badges.Add(label);
        return badges;
    }

    private static IEnumerable<int> ParentIdsOf(SummaryRow row)
    {
        switch (row.Type)
        {
            case CatalogItemType.Season:
            case CatalogItemType.Album:
                if (row.ParentId is { } parent) yield return parent;
                break;
            case CatalogItemType.Episode:
            case CatalogItemType.Track:
                if (row.ParentId is { } p) yield return p;
                if (row.GrandparentId is { } g) yield return g;
                break;
        }
    }

    private static ItemSummaryView Summary(SummaryRow row, Dictionary<int, ItemRefView> refs, Dictionary<int, List<string>> genres,
                                           Dictionary<int, UserStateView> states, PlayerArtworkTokens tokens)
    {
        ItemRefView? Ref(int? id) => id is { } value && refs.TryGetValue(value, out var view) ? view : null;
        var (parent, grandparent) = row.Type switch
        {
            CatalogItemType.Season or CatalogItemType.Album     => (Ref(row.ParentId), null),
            CatalogItemType.Episode or CatalogItemType.Track    => (Ref(row.ParentId), Ref(row.GrandparentId)),
            _                                                  => ((ItemRefView?)null, (ItemRefView?)null),
        };
        return new ItemSummaryView
        {
            Id              = row.Id,
            Type            = TypeName(row.Type),
            Title           = row.Title,
            SortTitle       = row.SortTitle,
            Year            = row.Year,
            Parent          = parent,
            Grandparent     = grandparent,
            Index           = row.Index,
            ParentIndex     = row.Type is CatalogItemType.Episode or CatalogItemType.Track ? row.ParentIndex : null,
            ArtistName      = row.Type == CatalogItemType.Track ? row.ArtistName : null,
            ContentRating   = row.ContentRating,
            RuntimeMinutes  = row.RuntimeMinutes,
            DurationSeconds = IsLeaf(row.Type) ? row.DurationSeconds : null,
            Genres          = genres.TryGetValue(row.Id, out var names) ? names : [],
            CommunityRating = row.CommunityRating,
            Artwork         = ArtworkOf(row.PosterKey, row.BackdropKey, row.LogoKey, row.ThumbKey, row.ColorsJson, row.ArtworkMetaJson, tokens),
            Badges          = Badges(row.BadgesMask),
            AddedAt         = DateTime.SpecifyKind(row.AddedAt, DateTimeKind.Utc),
            Available       = row.IsAvailable,
            UserState       = states.TryGetValue(row.Id, out var state) ? state : UserStates.Empty(row.Type),
        };
    }
}
