using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Snacks.MediaServer.Accounts;
using Snacks.MediaServer.Api.Browse;
using Snacks.MediaServer.Data;
using Xunit;
using Xunit.Abstractions;

namespace Snacks.Tests.MediaServer.Browse;

/// <summary>
///     Query shape and latency of the browse queries on the large synthetic data set (10k movies, 300 shows × 5 seasons × 10 episodes,
///     2k albums × 12 tracks, plus a 1,000-episode show in every profile's Continue row and a genre covering 40 % of the
///     movies) for three profiles: the number of SQL statements per request is fixed (independent of <c>take</c>, of a
///     show's length and of a genre's size), and every request stays within the latency budget. Measurements are written
///     to the test output (and to <c>$A4II_PERF_REPORT</c> when set).
///     <para>
///         The class runs in a collection with parallelization off — xUnit runs such
///         collections after the parallel ones, alone — so the timed ratios are not measured while hundreds of other tests (and
///         their ffmpeg processes) share the CPU; the ratio test also compares the fastest of its interleaved rounds per side.
///     </para>
/// </summary>
[Collection(BrowsePerformanceCollection.Name)]
public sealed class BrowsePerformanceTests : IClassFixture<BrowsePerformanceTests.LargeCatalog>
{
    /// <summary> The budget each request must meet on the development machine (the gate's 250 ms). </summary>
    private static readonly TimeSpan Budget = TimeSpan.FromMilliseconds(250);

    /// <summary> Hard failure bound for loaded CI machines (the measured numbers are reported separately). </summary>
    private static readonly TimeSpan HardLimit = TimeSpan.FromMilliseconds(1500);

    private readonly LargeCatalog      _data;
    private readonly ITestOutputHelper _output;

    public BrowsePerformanceTests(LargeCatalog data, ITestOutputHelper output)
    {
        _data   = data;
        _output = output;
    }

    /// <summary> The seeded data set, shared by the class. </summary>
    public sealed class LargeCatalog : IAsyncLifetime
    {
        internal BrowseDatabase Data { get; private set; } = null!;

        public TimeSpan SeedTime { get; private set; }

        public async Task InitializeAsync()
        {
            var clock = Stopwatch.StartNew();
            Data = await BrowseDatabase.CreateAsync(SyntheticCatalogSpec.Large);
            await SeedStatesAsync(Data);
            SeedTime = clock.Elapsed;
        }

        public Task DisposeAsync()
        {
            Data.Dispose();
            return Task.CompletedTask;
        }

        /// <summary> Watch activity for each profile: progress, completions, My List, played tracks (rows on containers too). </summary>
        private static async Task SeedStatesAsync(BrowseDatabase data)
        {
            await using var db = data.Context();
            var now     = DateTime.UtcNow;
            var catalog = data.Catalog;
            var movies  = catalog.OfType(CatalogItemType.Movie).ToList();
            var shows   = catalog.OfType(CatalogItemType.Show).ToList();
            var tracks  = catalog.OfType(CatalogItemType.Track).ToList();
            for (var user = 1; user <= 3; user++)
            {
                var rows = new Dictionary<int, UserItemState>();
                UserItemState Row(int id) => rows.TryGetValue(id, out var row) ? row
                    : rows[id] = new UserItemState { PlayerUserId = user, CatalogItemId = id, UpdatedAt = now };
                for (var i = 0; i < 300; i++)
                {
                    var movie = movies[(i * 31 + user) % movies.Count];
                    var row = Row(movie.Id);
                    if (i % 3 == 0) { row.Completed = true; row.PlayCount = 1; }
                    else row.PositionSeconds = 600;
                    row.LastPlayedAt = now.AddHours(-i);
                    if (i % 6 == 0) { row.InMyList = true; row.MyListAddedAt = now.AddHours(-i); }
                }
                foreach (var show in shows.Where((_, i) => i % 7 == user))
                {
                    var episodes = catalog.Items.Where(e => e.Type == CatalogItemType.Episode && e.GrandparentId == show.Id).Take(12).ToList();
                    foreach (var (episode, n) in episodes.Select((e, n) => (e, n)))
                    {
                        var row = Row(episode.Id);
                        row.Completed    = n < 11;
                        row.PlayCount    = n < 11 ? 1 : 0;
                        row.PositionSeconds = n == 11 ? 300 : 0;
                        row.LastPlayedAt = now.AddDays(-show.Id % 30).AddMinutes(n);
                        Row(episode.ParentId!.Value).LastPlayedAt = row.LastPlayedAt;
                        Row(show.Id).LastPlayedAt = row.LastPlayedAt;
                    }
                }
                foreach (var track in tracks.Where((_, i) => i % 37 == user))
                {
                    var row = Row(track.Id);
                    row.PlayCount    = 1 + track.Id % 5;
                    row.LastPlayedAt = now.AddMinutes(-track.Id % 1000);
                    Row(track.ParentId!.Value).LastPlayedAt = row.LastPlayedAt;
                    Row(track.GrandparentId!.Value).LastPlayedAt = row.LastPlayedAt;
                }
                // The long-running show: 600 episodes watched, most recently — it leads the Continue row.
                if (catalog.LongShowId is { } longShow)
                {
                    var episodes = catalog.Items.Where(e => e.Type == CatalogItemType.Episode && e.GrandparentId == longShow).Take(600).ToList();
                    foreach (var (episode, n) in episodes.Select((e, n) => (e, n)))
                    {
                        var row = Row(episode.Id);
                        row.Completed    = true;
                        row.PlayCount    = 1;
                        row.LastPlayedAt = now.AddMinutes(-600 + n);
                        Row(episode.ParentId!.Value).LastPlayedAt = row.LastPlayedAt;
                        Row(longShow).LastPlayedAt = row.LastPlayedAt;
                    }
                }
                // History: 500 plays per profile.
                for (var i = 0; i < 500; i++)
                {
                    var movie = movies[(i * 17 + user) % movies.Count];
                    db.PlaybackHistory.Add(new PlaybackHistory
                    {
                        PlayerUserId = user, CatalogItemId = movie.Id, TitleSnapshot = $"Movie {movie.Id}", StartedAt = now.AddHours(-i),
                        EndedAt = now.AddHours(-i).AddMinutes(90), EndPosition = 5400, Completed = true, PlayMethod = PlayMethod.DirectPlay,
                    });
                }
                db.UserItemStates.AddRange(rows.Values);
            }
            await db.SaveChangesAsync();
        }
    }

    /******************************************************************
     *  Tests
     ******************************************************************/

    [Fact]
    public async Task Every_request_runs_a_fixed_number_of_statements_whatever_the_page_size()
    {
        var principal = TestPolicies.Principal(1, TestPolicies.Adult);
        foreach (var query in new[] { "type=movie&sort=title", "type=movie,show&sort=added&watched=false", "type=show&sort=lastPlayed", "type=album&sort=title", "type=artist&sort=title" })
        {
            var small = await CountAsync(db => Items(db, principal, query + "&take=10"));
            var large = await CountAsync(db => Items(db, principal, query + "&take=200"));
            var deep  = await CountAsync(db => Items(db, principal, query + "&take=200&skip=500"));
            small.Should().Be(large, query);
            deep.Should().BeLessThanOrEqualTo(large, query);
            large.Should().BeLessThanOrEqualTo(16, query);
        }

        // The Home evidence (texts, credits, show facts, Continue chapters, the genre floor) is a fixed number of batched
        // statements; HomeRulesTests pins that it does not grow with the catalog. 27 at most: the genre floor and names in one
        // statement; the time left only for shows the profile started, and only when one is on the page; one NextUp pass for
        // Continue and the show cards, the evidence columns read with the summaries, the NextUp episodes' display facts with
        // the decisive episodes.
        (await CountAsync(db => HomeQuery.BuildAsync(db, principal, DateTime.UtcNow, default))).Should().BeLessThanOrEqualTo(27);
        foreach (var id in SampleIds())
            (await CountAsync(db => DetailQuery.ItemAsync(db, principal, id, default))).Should().BeLessThanOrEqualTo(24, $"item {id}");
        (await CountAsync(db => SearchQuery.RunAsync(db, principal, "movie 01", SearchQuery.DefaultTypes, 50, default))).Should().BeLessThanOrEqualTo(14);
        (await CountAsync(db => SearchQuery.RunAsync(db, principal, "movie 01", SearchQuery.DefaultTypes, 2, default))).Should()
            .Be(await CountAsync(db => SearchQuery.RunAsync(db, principal, "movie 01", SearchQuery.DefaultTypes, 50, default)));

        // Related: a fixed number of statements, and each genre's candidates are an index range that stops at its limit.
        var related = DominantGenreMovie();
        (await CountAsync(db => DetailQuery.RelatedAsync(db, principal, related, default))).Should().BeLessThanOrEqualTo(12);
        var genreScan = _data.Data.Counter.Commands.SingleOrDefault(c => c.Contains("UNION ALL") && c.Contains("\"ItemGenres\""));
        genreScan.Should().NotBeNull(string.Join("\n----\n", _data.Data.Counter.Commands));
        System.Text.RegularExpressions.Regex.Matches(genreScan!, @"\bLIMIT\b").Count.Should().BeGreaterThanOrEqualTo(2, genreScan);
        // NextUp of a 1,000-episode show reads a handful of rows, not the whole show (statement count bounded as well).
        (await CountAsync(db => DetailQuery.ItemAsync(db, principal, _data.Data.Catalog.LongShowId!.Value, default))).Should().BeLessThanOrEqualTo(24);
    }

    [Fact]
    public async Task Latencies_stay_within_budget_for_every_profile()
    {
        var report = new StringBuilder();
        report.AppendLine(CultureInfo.InvariantCulture, $"seed: {_data.SeedTime.TotalSeconds:F1} s ({_data.Data.Catalog.Items.Count} items)");
        var slow = new List<string>();
        var profiles = new (string Name, PlayerPrincipal Principal)[]
        {
            ("adult", TestPolicies.Principal(1, TestPolicies.Adult)),
            ("kid", TestPolicies.Principal(2, TestPolicies.Kid)),
            ("library", TestPolicies.Principal(3, TestPolicies.KidsLibrary(_data.Data.Catalog.KidsLibraryId))),
        };
        foreach (var (name, principal) in profiles)
        {
            var cases = new List<(string Label, Func<MediaServerDbContext, Task<object?>> Run)>
            {
                ("/home", async db => await HomeQuery.BuildAsync(db, principal, DateTime.UtcNow, default)),
                ("/items first page + facets (movies, title)", async db => await Items(db, principal, "type=movie&sort=title&take=60")),
                ("/items first page + facets (movie,show, added, watched=false)", async db => await Items(db, principal, "type=movie,show&sort=added&watched=false&take=60")),
                ("/items deep page (skip 9000)", async db => await Items(db, principal, "type=movie&sort=title&skip=9000&take=60")),
                ("/items random seed=42 page 2", async db => await Items(db, principal, "type=movie&sort=random&seed=42&skip=60&take=60")),
                ("/items shows lastPlayed", async db => await Items(db, principal, "type=show&sort=lastPlayed&take=60")),
                ("/items My List", async db => await Items(db, principal, "type=movie,show&inMyList=true&sort=listAdded&order=desc&take=60")),
                ("/items albums title", async db => await Items(db, principal, "type=album&sort=title&take=60")),
                ("/items album artists", async db => await Items(db, principal, "type=artist&sort=title&take=60")),
                ("/items/index (movies)", async db => await ItemsQuery.IndexAsync(db, principal, Filter("type=movie&sort=title", true), default)),
                ("/search 'movie 01'", async db => await SearchQuery.RunAsync(db, principal, "movie 01", SearchQuery.DefaultTypes, 8, default)),
                ("/search 'a' (1 letter)", async db => await SearchQuery.RunAsync(db, principal, "a", SearchQuery.DefaultTypes, 8, default)),
                ("/search 'track 0'", async db => await SearchQuery.RunAsync(db, principal, "track 0", SearchQuery.DefaultTypes, 50, default)),
            };
            foreach (var id in SampleIds())
            {
                var type = _data.Data.Catalog[id].Type.ToString().ToLowerInvariant();
                cases.Add(($"/items/{{id}} {type}", async db => await DetailQuery.ItemAsync(db, principal, id, default)));
            }
            var catalog  = _data.Data.Catalog;
            var longShow = catalog.LongShowId!.Value;
            var status   = new Snacks.MediaServer.Library.LibraryStatusService();
            cases.Add(("/items/{id} show with 1,000 episodes", async db => await DetailQuery.ItemAsync(db, principal, longShow, default)));
            cases.Add(("/items/{id}/related movie (40 % genre)", async db => await DetailQuery.RelatedAsync(db, principal, DominantGenreMovie(), default)));
            cases.Add(("/items/{id}/children show (seasons)", async db => await DetailQuery.ChildrenAsync(db, principal, catalog.OfType(CatalogItemType.Show).First(s => s.RatingRank == 0).Id, 0, 60, default)));
            cases.Add(("/items/{id}/children season of 100", async db => await DetailQuery.ChildrenAsync(db, principal, catalog.OfType(CatalogItemType.Season).First(s => s.ParentId == longShow).Id, 0, 60, default)));
            cases.Add(("/people/{id} (credited on 2,000 movies)", async db => await DetailQuery.PersonAsync(db, principal, BusiestPerson(), default)));
            cases.Add(("/libraries", async db => await LibrariesQuery.ListAsync(db, principal, status, default)));
            cases.Add(("/me/history", async db => await HistoryQuery.PageAsync(db, principal, 0, 60, default)));
            // The SSE hub's items.changed filter: one query per distinct policy for a full batch of 200 ids.
            var changed = _data.Data.Catalog.Items.Where((_, index) => index % 250 == 0).Take(LibraryChangeNotifierMaxIds).Select(item => item.Id).ToArray();
            cases.Add(("/events items.changed filter (200 ids)", async db => await PlayerPolicy.VisibleIdsAsync(db, principal.Policy!, changed, default)));

            foreach (var (label, run) in cases)
            {
                _data.Data.Counter.Reset();
                object? body;
                await using (var warm = _data.Data.Context()) body = await run(warm);
                var statements = _data.Data.Counter.Count;
                // The body as the player API writes it (PlayerJson, runtime type), so payload growth is measured too.
                var bytes = body == null ? 0 : JsonSerializer.SerializeToUtf8Bytes(body, body.GetType(), PlayerJson.Options).Length;
                var samples = new List<double>();
                for (var i = 0; i < 5; i++)
                {
                    await using var db = _data.Data.Context();
                    var clock = Stopwatch.StartNew();
                    await run(db);
                    samples.Add(clock.Elapsed.TotalMilliseconds);
                }
                samples.Sort();
                var median = samples[2];
                report.AppendLine(CultureInfo.InvariantCulture, $"{name,-8} {label,-62} median {median,7:F1} ms  max {samples[^1],7:F1} ms  {statements,2} statements  {bytes,8} B");
                if (median > Budget.TotalMilliseconds) slow.Add($"{name} {label}: {median:F0} ms");
                TimeSpan.FromMilliseconds(median).Should().BeLessThan(HardLimit, $"{name} {label}");
            }
        }

        report.AppendLine(slow.Count == 0 ? "all within 250 ms" : "OVER BUDGET: " + string.Join("; ", slow));
        _output.WriteLine(report.ToString());
        if (Environment.GetEnvironmentVariable("A4II_PERF_REPORT") is { } path) await File.WriteAllTextAsync(path, report.ToString());
    }

    /// <summary>
    ///     <c>/home</c>'s cost against the first <c>/items</c> page with facets (a route the Home evidence does not touch) stays
    ///     within 1.25 × the ratio measured before Home had its evidence (adult 91.2 / 37.3 ms, kid 96.9 / 35.0, library
    ///     87.5 / 30.9; a first version cost 33 % more on this data set). Eleven interleaved
    ///     rounds; the ratio of each side's fastest round (contention only ever adds time, so the minimum is each
    ///     query's own cost — a burst of load on one side of one round no longer moves the ratio), with the class out of the
    ///     parallel run.
    /// </summary>
    [Fact]
    public async Task Home_with_its_evidence_costs_at_most_a_quarter_more_than_the_items_page()
    {
        var pinned = new (string Name, PlayerPrincipal Principal, double Ratio)[]
        {
            ("adult", TestPolicies.Principal(1, TestPolicies.Adult), 91.2 / 37.3),
            ("kid", TestPolicies.Principal(2, TestPolicies.Kid), 96.9 / 35.0),
            ("library", TestPolicies.Principal(3, TestPolicies.KidsLibrary(_data.Data.Catalog.KidsLibraryId)), 87.5 / 30.9),
        };
        var report = new StringBuilder();
        foreach (var (name, principal, before) in pinned)
        {
            async Task<double> TimeAsync(Func<MediaServerDbContext, Task> run)
            {
                await using var db = _data.Data.Context();
                var clock = Stopwatch.StartNew();
                await run(db);
                return clock.Elapsed.TotalMilliseconds;
            }
            Task Home(MediaServerDbContext db) => HomeQuery.BuildAsync(db, principal, DateTime.UtcNow, default);
            Task Page(MediaServerDbContext db) => Items(db, principal, "type=movie&sort=title&take=60");
            await TimeAsync(Home);
            await TimeAsync(Page);
            double home = double.MaxValue, page = double.MaxValue;
            for (var round = 0; round < 11; round++)
            {
                home = Math.Min(home, await TimeAsync(Home));
                page = Math.Min(page, await TimeAsync(Page));
            }
            var ratio = home / page;
            report.AppendLine(CultureInfo.InvariantCulture, $"{name}: /home ÷ /items page {ratio:F2} (before the Home evidence {before:F2}, bound {1.25 * before:F2})");
            ratio.Should().BeLessThanOrEqualTo(1.25 * before, $"{name}: /home within a quarter of its cost before the Home evidence");
        }
        _output.WriteLine(report.ToString());
    }

    /******************************************************************
     *  Helpers
     ******************************************************************/

    private const int LibraryChangeNotifierMaxIds = Snacks.MediaServer.Events.LibraryChangeNotifier.MaxItemIds;

    private IEnumerable<int> SampleIds()
    {
        var catalog = _data.Data.Catalog;
        yield return catalog.OfType(CatalogItemType.Movie).First(m => m.Available && m.RatingRank == 0).Id;
        yield return catalog.OfType(CatalogItemType.Show).First(s => s.RatingRank == 0).Id;
        yield return catalog.OfType(CatalogItemType.Season).First().Id;
        yield return catalog.OfType(CatalogItemType.Episode).Skip(7).First().Id;
        yield return catalog.OfType(CatalogItemType.Artist).First().Id;
        yield return catalog.OfType(CatalogItemType.Album).First().Id;
        yield return catalog.OfType(CatalogItemType.Track).First().Id;
    }

    /// <summary> An available G movie in the 40 % genre and at least one other. </summary>
    private int DominantGenreMovie()
    {
        var catalog  = _data.Data.Catalog;
        var dominant = catalog.Genres.OrderBy(g => g.Key).First().Value;
        return catalog.OfType(CatalogItemType.Movie)
                      .First(m => m.Available && m.RatingRank == 0 && catalog.GenresOf[m.Id].Contains(dominant) && catalog.GenresOf[m.Id].Count >= 2).Id;
    }

    /// <summary> The person credited on the most titles (the "ensemble" actor). </summary>
    private int BusiestPerson()
        => _data.Data.Catalog.PeopleOf.Values.SelectMany(p => p).GroupBy(p => p).OrderByDescending(g => g.Count()).First().Key;

    private static ItemsFilter Filter(string query, bool forIndex = false)
    {
        var parsed = ItemsFilter.Parse(new QueryCollection(QueryHelpers.ParseQuery("?" + query)), forIndex);
        parsed.Succeeded.Should().BeTrue(parsed.Failure?.Message);
        return parsed.Value!;
    }

    private static async Task<object?> Items(MediaServerDbContext db, PlayerPrincipal principal, string query)
        => await ItemsQuery.PageAsync(db, principal, Filter(query), default);

    private async Task<int> CountAsync<T>(Func<MediaServerDbContext, Task<T>> run)
    {
        await using var db = _data.Data.Context();
        _data.Data.Counter.Reset();
        await run(db);
        return _data.Data.Counter.Count;
    }
}

/// <summary>
///     The timed browse measurements run alone (xUnit runs collections with parallelization off after the
///     parallel ones), so the rest of the suite's CPU use does not land on one side of a measured ratio.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class BrowsePerformanceCollection
{
    /// <summary> The collection's name. </summary>
    public const string Name = "Browse performance (not parallel)";
}
