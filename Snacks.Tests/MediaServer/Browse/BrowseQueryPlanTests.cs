using System.Data.Common;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Snacks.MediaServer.Accounts;
using Snacks.MediaServer.Api.Browse;
using Snacks.MediaServer.Data;
using Xunit;

namespace Snacks.Tests.MediaServer.Browse;

/// <summary>
///     SQLite's plans of the Home statements (without them <c>/home</c> cost a rating-restricted profile 42 % more).
///     Without statistics it read the whole catalog where a query names a few ids or parents — a rating predicate written
///     as an <c>OR</c> of type terms became a MULTI-INDEX OR over the type index, and a leaf aggregate's <c>Type = …</c> term
///     beat the parent ids. Every Home statement of every profile kind must use the query's own ids/parents instead.
///     Synthetic catalog only.
/// </summary>
public sealed class BrowseQueryPlanTests
{
    /// <summary> Records <c>EXPLAIN QUERY PLAN</c> of every statement a context runs (with the statement's own parameters). </summary>
    private sealed class PlanRecorder : DbCommandInterceptor
    {
        public List<(string Sql, string Plan)> Plans { get; } = [];

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData,
                                                                                          InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            using var explain = command.Connection!.CreateCommand();
            explain.CommandText = "EXPLAIN QUERY PLAN " + command.CommandText;
            foreach (DbParameter parameter in command.Parameters)
            {
                var copy = explain.CreateParameter();
                copy.ParameterName = parameter.ParameterName;
                copy.Value = parameter.Value;
                explain.Parameters.Add(copy);
            }
            using var reader = explain.ExecuteReader();
            var plan = new List<string>();
            while (reader.Read()) plan.Add(reader.GetValue(3)?.ToString() ?? "");
            Plans.Add((command.CommandText, string.Join("\n", plan)));
            return ValueTask.FromResult(result);
        }
    }

    [Fact]
    public async Task Home_never_reads_the_whole_catalog_for_a_few_ids_or_parents()
    {
        using var data = await BrowseDatabase.CreateAsync(new SyntheticCatalogSpec(Movies: 120, Shows: 30, SeasonsPerShow: 2, EpisodesPerSeason: 6, Albums: 8) { LongShowEpisodes = 200 });
        var now = DateTime.UtcNow;
        await using (var db = data.Context())
        {
            // Activity for every profile: several started shows on My List (time left over more than one show — a single id
            // reads as an equality, which hides a bad plan), a played album, a movie in progress.
            var shows = data.Catalog.OfType(CatalogItemType.Show).Where(s => s.RatingRank == 0 && s.Libraries.Contains(data.Catalog.KidsLibraryId)).Select(s => s.Id).ToList();
            shows.Count.Should().BeGreaterThanOrEqualTo(4);
            var movie = data.Catalog.OfType(CatalogItemType.Movie).First(m => m.Available && m.RatingRank == 0).Id;
            var track = data.Catalog.OfType(CatalogItemType.Track).First();
            for (var user = 1; user <= 3; user++)
            {
                foreach (var show in shows)
                {
                    var episode = data.Catalog.Items.First(e => e.Type == CatalogItemType.Episode && e.GrandparentId == show).Id;
                    db.UserItemStates.AddRange(
                        new UserItemState { PlayerUserId = user, CatalogItemId = episode, Completed = true, PlayCount = 1, LastPlayedAt = now, UpdatedAt = now },
                        new UserItemState { PlayerUserId = user, CatalogItemId = show, LastPlayedAt = now, InMyList = true, MyListAddedAt = now, UpdatedAt = now });
                }
                db.UserItemStates.AddRange(
                    new UserItemState { PlayerUserId = user, CatalogItemId = movie, PositionSeconds = 600, LastPlayedAt = now, UpdatedAt = now },
                    new UserItemState { PlayerUserId = user, CatalogItemId = track.Id, PlayCount = 2, LastPlayedAt = now, UpdatedAt = now },
                    new UserItemState { PlayerUserId = user, CatalogItemId = track.ParentId!.Value, LastPlayedAt = now, UpdatedAt = now });
            }
            await db.SaveChangesAsync();
        }

        foreach (var principal in new[]
                 {
                     TestPolicies.Principal(1, TestPolicies.Adult), TestPolicies.Principal(2, TestPolicies.Kid),
                     TestPolicies.Principal(3, TestPolicies.KidsLibrary(data.Catalog.KidsLibraryId)),
                 })
        {
            var recorder = new PlanRecorder();
            await using var db = new MediaServerDbContext(new DbContextOptionsBuilder<MediaServerDbContext>(data.Database.Options).AddInterceptors(recorder).Options);
            var home = await HomeQuery.BuildAsync(db, principal, now, new HomeOptions { MinGenreRowItems = 1 }, default);
            home.Rows.Should().NotBeEmpty();
            home.Featured.Concat(home.Rows.SelectMany(r => r.Items)).Where(i => i.EvidenceFrom == null && i.Type == "show" && i.RemainingSeconds != null)
                .Select(i => i.Id).Distinct().Count().Should().BeGreaterThanOrEqualTo(4, "the time left of several started shows was read");
            recorder.Plans.Should().NotBeEmpty();
            foreach (var (sql, plan) in recorder.Plans)
            {
                plan.Should().NotContain("MULTI-INDEX OR", $"a policy predicate is no index term ({principal.Policy!.Key}):\n{sql}");
                // A statement naming ids or parents reads by them, never by the type index (which reads every item of a type).
                var named = sql.Contains("\"c\".\"Id\" IN (", StringComparison.Ordinal) || sql.Contains("\"c\".\"GrandparentId\" IN (", StringComparison.Ordinal)
                            || sql.Contains("\"c\".\"ParentId\" IN (", StringComparison.Ordinal);
                if (named && !sql.Contains("ORDER BY", StringComparison.Ordinal))
                    plan.Should().NotContain("IX_CatalogItems_Type_IsAvailable", $"{principal.Policy!.Key}: by its ids or parents\n{sql}\n{plan}");
            }
        }
    }
}
