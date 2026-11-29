using Microsoft.EntityFrameworkCore;
using Snacks.MediaServer.Accounts;
using Snacks.MediaServer.Data;
using Snacks.MediaServer.Library.Classification;

namespace Snacks.MediaServer.Api.Browse;

/// <summary> One full-text hit: the item id (FTS rowid) and its bm25 rank (lower is better). </summary>
public sealed class SearchHit
{
    /// <summary> <c>CatalogItems.Id</c>. </summary>
    public int Id { get; init; }

    /// <summary> FTS5 <c>rank</c> (bm25; more negative = better). </summary>
    public double Rank { get; init; }
}

/// <summary>
///     <c>GET /search</c> over the FTS5 index (<c>CatalogItemSearch</c>: title, original title, artist
///     and series title; <c>unicode61 remove_diacritics 2</c>, so "amelie" finds "Amélie"). Every word of the query is a
///     prefix term (<c>"wor"*</c>), all must match. One statement per requested type (≤ 7), each joined to
///     <see cref="PlayerPolicy.Items"/> and limited to <c>take</c>; within a group: exact title first, then titles that start
///     with the query, then bm25 rank, then title.
/// </summary>
public static class SearchQuery
{
    /// <summary> Default and maximum results per group. </summary>
    public const int DefaultTake = 8, MaxTake = 50;

    /// <summary> Default groups. </summary>
    public static readonly IReadOnlyList<CatalogItemType> DefaultTypes =
        [CatalogItemType.Movie, CatalogItemType.Show, CatalogItemType.Episode, CatalogItemType.Artist, CatalogItemType.Album, CatalogItemType.Track];

    /// <summary> Words used from one query. </summary>
    private const int MaxTerms = 8;

    /// <summary> The FTS5 MATCH expression for a query (<see langword="null"/> when it has no searchable word). </summary>
    /// <param name="query"> The user's text. </param>
    public static string? MatchExpression(string query)
    {
        var words = TitleNormalizer.Normalize(query).Split(' ', StringSplitOptions.RemoveEmptyEntries).Take(MaxTerms).ToList();
        if (words.Count == 0) return null;
        return string.Join(' ', words.Select(word => "\"" + word.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"*"));
    }

    /// <summary> Runs the search. </summary>
    /// <param name="db"> The context. </param>
    /// <param name="principal"> The profile. </param>
    /// <param name="query"> The trimmed query. </param>
    /// <param name="types"> Groups in order. </param>
    /// <param name="take"> Results per group (≤ 50). </param>
    /// <param name="cancellationToken"> Cancellation. </param>
    public static async Task<SearchView> RunAsync(MediaServerDbContext db, PlayerPrincipal principal, string query, IReadOnlyList<CatalogItemType> types, int take,
                                                  CancellationToken cancellationToken)
    {
        var match = MatchExpression(query);
        if (match == null || take == 0)
            return new SearchView(query, types.Select(t => new SearchGroupView(ItemSummaries.TypeName(t), [])).ToList());

        var normalized = TitleNormalizer.Normalize(query);
        var prefix     = normalized + "%";
        var groups     = new List<(CatalogItemType Type, List<SummaryRow> Rows)>();
        foreach (var type in types)
        {
            var hits = db.Database.SqlQueryRaw<SearchHit>(
                "SELECT rowid AS \"Id\", rank AS \"Rank\" FROM \"" + Data.MediaServerSearchSchema.TableName + "\" WHERE \"" +
                Data.MediaServerSearchSchema.TableName + "\" MATCH {0}", match);
            // Titles of deleted libraries are not found.
            var rows = await (from hit in hits
                              join item in PlayerPolicy.Items(db, principal).Where(PlayerPolicy.InSomeLibrary(db)) on hit.Id equals item.Id
                              where item.Type == type
                              orderby item.NormalizedTitle == normalized ? 0 : EF.Functions.Like(item.NormalizedTitle, prefix) ? 1 : 2,
                                      hit.Rank, item.SortTitle, item.Id
                              select item).Take(take).Select(ItemSummaries.Projection).ToListAsync(cancellationToken);
            groups.Add((type, rows));
        }

        var summaries = (await ItemSummaries.FromRowsAsync(db, principal, groups.SelectMany(g => g.Rows).DistinctBy(r => r.Id).ToList(), cancellationToken))
            .ToDictionary(s => s.Id);
        return new SearchView(query, groups.Select(g => new SearchGroupView(ItemSummaries.TypeName(g.Type),
                                                                            g.Rows.Select(r => summaries[r.Id]).ToList())).ToList());
    }
}
