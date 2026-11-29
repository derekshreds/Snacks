using System.Net;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SkiaSharp;
using Snacks.MediaServer.Api.Browse;
using Snacks.MediaServer.Catalog.Artwork;
using Snacks.MediaServer.Data;
using Snacks.Tests.MediaServer.Catalog;
using Xunit;

namespace Snacks.Tests.MediaServer.Browse;

/// <summary>
///     Wire shapes of the browse routes over a real Kestrel host: exact member sets of
///     ItemSummary / ItemRef / Artwork / userState / FeaturedItem / Version and of each per-type detail, the list
///     envelopes, paging and validation errors.
/// </summary>
[Collection("EnvConfigOverrides")]
public sealed class BrowseContractTests
{
    private static readonly string[] SummaryKeys =
    [
        "id", "type", "title", "sortTitle", "year", "parent", "grandparent", "index", "parentIndex", "artistName", "contentRating",
        "runtimeMinutes", "durationSeconds", "genres", "communityRating", "artwork", "badges", "addedAt", "available", "userState",
    ];

    private static readonly string[] UserStateKeys =
        ["positionSeconds", "completed", "inMyList", "playCount", "lastPlayedAt", "leafCount", "watchedLeafCount", "newLeafCount"];

    private static readonly string[] ArtworkMembers = ["poster", "backdrop", "logo", "thumb", "colors", "sizes"];

    /// <summary> Stage artwork (Home items and their refs, the detail item): each when known (<c>backdrops</c> too). </summary>
    private static readonly string[] StageOptionalMembers = ["backdrops", "backdropTextless", "logoTone"];

    /// <summary> What a Home item adds to an ItemSummary. </summary>
    internal static readonly string[] HomeItemKeys =
    [
        "overview", "tagline", "castPreview", "directors", "creators", "hasTrailer", "ratings", "reason", "remainingSeconds", "nextEpisode",
        "playTarget", "chapters", "seasonCount", "status", "endYear",
    ];

    /// <summary> Where an item's artwork carries the stage members. </summary>
    private enum Stage
    {
        None,
        Item,
        ItemAndRefs,
    }

    private static void ShouldBeArtwork(JsonNode? node, bool stage)
    {
        var artwork = node!.AsObject();
        var keys = artwork.Select(p => p.Key).ToList();
        if (stage)
        {
            keys.Should().Contain(ArtworkMembers);
            keys.Except(ArtworkMembers).Should().BeSubsetOf(StageOptionalMembers);
            if (artwork["backdrops"] is JsonArray backdrops) backdrops.Should().NotBeEmpty("an empty list is left out");
        }
        else
        {
            keys.Should().BeEquivalentTo(ArtworkMembers, artwork.ToJsonString());
        }
        artwork["sizes"]!.AsObject().Select(p => p.Key).Should().BeEquivalentTo("poster", "backdrop", "logo", "thumb");
    }

    private static readonly string[] RefKeys = ["id", "type", "title", "index", "artwork"];

    private static readonly string[] VersionKeys =
    [
        "id", "label", "edition", "container", "durationSeconds", "sizeBytes", "bitrate", "video", "audio", "subtitles", "episodes",
        "playable", "unplayableReason",
    ];

    private static void ShouldBeSummary(JsonNode? node, params string[] extra) => ShouldBeSummary(node, Stage.None, extra);

    private static void ShouldBeSummary(JsonNode? node, Stage stage, params string[] extra)
    {
        var item = node!.AsObject();
        item.Select(p => p.Key).Should().BeEquivalentTo(SummaryKeys.Concat(extra), item.ToJsonString());
        item["userState"]!.AsObject().Select(p => p.Key).Should().BeEquivalentTo(UserStateKeys);
        ShouldBeArtwork(item["artwork"], stage != Stage.None);
        foreach (var refName in new[] { "parent", "grandparent" })
            if (item[refName] is JsonObject reference)
            {
                reference.Select(p => p.Key).Should().BeEquivalentTo(RefKeys);
                ShouldBeArtwork(reference["artwork"], stage == Stage.ItemAndRefs);
            }
        item["addedAt"]!.GetValue<string>().Should().EndWith("Z");
    }

    [Fact]
    public async Task Item_summaries_carry_parents_artwork_badges_genres_and_state()
    {
        await using var h = await BrowseHarness.StartAsync();
        var episode = h.Catalog.OfType(CatalogItemType.Episode).First();
        var page = await h.JsonAsync(h.Adult, "items?type=episode&take=1&sort=added&order=asc");
        ShouldBeSummary(page["items"]![0]);
        var first = page["items"]![0]!.AsObject();
        first["parent"]!["type"]!.GetValue<string>().Should().Be("season");
        first["grandparent"]!["type"]!.GetValue<string>().Should().Be("show");
        first["parentIndex"]!.GetValue<int>().Should().BeGreaterThan(0);
        first["durationSeconds"]!.GetValue<double>().Should().Be(2400);
        first["grandparent"]!["artwork"]!["poster"]!.GetValue<string>().Should().StartWith("/api/media/v1/artwork/");

        var movie = h.Catalog.OfType(CatalogItemType.Movie).First(m => m.Available && h.Catalog.Featurable.Contains(m.Id));
        var detail = await h.JsonAsync(h.Adult, $"items/{movie.Id}");
        detail["artwork"]!["colors"]!.AsObject().Select(p => p.Key).Should().BeEquivalentTo("background", "accent");
        await using (var db = h.Db())
            detail["artwork"]!["backdrop"]!.GetValue<string>().Should().Be(PlayerArtworkTokens.For(db).Url(SyntheticCatalog.Key("backdrop", movie.Id)),
                                                                           "artwork URLs carry the server's token, never the content key");
        detail["genres"]!.AsArray().Select(g => g!.GetValue<string>()).Should().BeEquivalentTo(h.Catalog.GenresOf[movie.Id]);
        detail["badges"]!.AsArray().Should().NotBeEmpty();
        detail["parent"].Should().BeNull();
        detail["durationSeconds"]!.GetValue<double>().Should().BeGreaterThan(0);

        var show = await h.JsonAsync(h.Adult, $"items/{h.Catalog.OfType(CatalogItemType.Show).First().Id}");
        show["durationSeconds"].Should().BeNull("containers have no duration");
        show["userState"]!["leafCount"]!.GetValue<int>().Should().Be(6);
        show["userState"]!["newLeafCount"]!.GetValue<int>().Should().Be(0);
        episode.Type.Should().Be(CatalogItemType.Episode);
    }

    [Fact]
    public async Task Item_detail_has_the_exact_members_of_each_type()
    {
        await using var h = await BrowseHarness.StartAsync();
        var c = h.Catalog;
        var movie  = c.OfType(CatalogItemType.Movie).First(m => m.Available).Id;
        var show   = c.OfType(CatalogItemType.Show).First().Id;
        var season = c.OfType(CatalogItemType.Season).First(s => s.ParentId == show).Id;
        var ep     = c.OfType(CatalogItemType.Episode).First(e => e.ParentId == season).Id;
        var artist = c.OfType(CatalogItemType.Artist).First().Id;
        var album  = c.OfType(CatalogItemType.Album).First().Id;
        var track  = c.OfType(CatalogItemType.Track).First().Id;

        var m = await h.JsonAsync(h.Adult, $"items/{movie}");
        ShouldBeSummary(m, Stage.Item, "overview", "tagline", "releaseDate", "studio", "versions", "cast", "crew", "trailers", "related", "chapters");
        m["versions"]![0]!.AsObject().Select(p => p.Key).Should().BeEquivalentTo(VersionKeys);
        m["cast"]![0]!.AsObject().Select(p => p.Key).Should().BeEquivalentTo("personId", "name", "character", "profile");
        m["crew"]![0]!.AsObject().Select(p => p.Key).Should().BeEquivalentTo("personId", "name", "job");
        m["crew"]![0]!["job"]!.GetValue<string>().Should().Be("Director");
        m["related"]!.AsArray().Count.Should().BeLessThanOrEqualTo(12);
        foreach (var related in m["related"]!.AsArray()) ShouldBeSummary(related);

        var s = await h.JsonAsync(h.Adult, $"items/{show}");
        ShouldBeSummary(s, Stage.Item, "overview", "tagline", "status", "seasons", "nextEpisode", "cast", "crew", "trailers", "related");
        s["seasons"]!.AsArray().Select(x => x!["index"]!.GetValue<int>()).Should().Equal(1, 2);
        ShouldBeSummary(s["nextEpisode"], []);
        s["nextEpisode"]!["parentIndex"]!.GetValue<int>().Should().Be(1, "nothing watched: the show starts at S1 E1");
        s["nextEpisode"]!["index"]!.GetValue<int>().Should().Be(1);
        s["crew"]![0]!["job"]!.GetValue<string>().Should().Be("Creator");

        var se = await h.JsonAsync(h.Adult, $"items/{season}");
        ShouldBeSummary(se, Stage.Item, "overview", "show", "episodes");
        se["show"]!.AsObject().Select(p => p.Key).Should().BeEquivalentTo(RefKeys);
        foreach (var episode in se["episodes"]!.AsArray()) ShouldBeSummary(episode, "overview", "releaseDate");

        var e = await h.JsonAsync(h.Adult, $"items/{ep}");
        ShouldBeSummary(e, Stage.Item, "overview", "releaseDate", "show", "season", "versions", "previousEpisode", "nextEpisode", "cast", "chapters");
        e["previousEpisode"].Should().BeNull("the first episode has none");
        e["nextEpisode"]!["index"]!.GetValue<int>().Should().Be(2);
        e["cast"]!.AsArray().Should().NotBeEmpty("episodes carry the show's cast");

        var ar = await h.JsonAsync(h.Adult, $"items/{artist}");
        ShouldBeSummary(ar, Stage.Item, "overview", "credits", "albums", "appearsOn", "topTracks");
        ar["credits"]!.AsObject().Count.Should().Be(0, "nothing was fetched online for this artist");
        ar["albums"]!.AsArray().Should().NotBeEmpty();
        ar["topTracks"]!.AsArray().Count.Should().BeLessThanOrEqualTo(10);

        var al = await h.JsonAsync(h.Adult, $"items/{album}");
        ShouldBeSummary(al, Stage.Item, "overview", "credits", "artist", "tracks", "totalDurationSeconds");
        al["tracks"]!.AsArray().Select(t => t!["index"]!.GetValue<int>()).Should().BeInAscendingOrder();
        al["totalDurationSeconds"]!.GetValue<double>().Should().Be(al["tracks"]!.AsArray().Sum(t => t!["durationSeconds"]!.GetValue<double>()));
        al["artwork"]!["poster"]!.GetValue<string>().Should().Be(al["artwork"]!["thumb"]!.GetValue<string>(), "album poster == thumb");

        var t = await h.JsonAsync(h.Adult, $"items/{track}");
        ShouldBeSummary(t, Stage.Item, "album", "artist", "versions");
        t["versions"]![0]!["container"]!.GetValue<string>().Should().Be("flac");
        t["userState"]!["positionSeconds"]!.GetValue<double>().Should().Be(0);
    }

    [Fact]
    public async Task Home_has_a_stable_featured_hero_and_rows_in_contract_order()
    {
        await using var h = await BrowseHarness.StartAsync();
        var home = await h.JsonAsync(h.Adult, "home");
        home.Select(p => p.Key).Should().BeEquivalentTo("featured", "rows");
        var featured = home["featured"]!.AsArray();
        featured.Count.Should().BeInRange(1, 8);
        foreach (var item in featured)
        {
            ShouldBeSummary(item, Stage.ItemAndRefs, [.. HomeItemKeys, "previewUrl"]);
            item!["artwork"]!["backdrop"].Should().NotBeNull();
            item["artwork"]!["logo"].Should().NotBeNull();
            item["available"]!.GetValue<bool>().Should().BeTrue();
            item["previewUrl"].Should().BeNull();
            item["playTarget"]!.AsObject().Select(p => p.Key).Should().BeEquivalentTo("itemId", "label", "positionSeconds", "durationSeconds");
        }
        var rows = home["rows"]!.AsArray().Select(r => r!["id"]!.GetValue<string>()).ToList();
        rows.Should().NotContain(["continue", "mylist", "recent-music"], "nothing was played or listed yet");
        rows.Should().StartWith(["recent-movies", "recent-shows"]);
        rows.Last().Should().Be("recent-albums");
        rows.Count(r => r.StartsWith("genre:", StringComparison.Ordinal)).Should().Be(3);
        // A title's evidence is written on its first card only (the hero first, then the rows in order): a later card of it
        // is a summary with its own reason and chapters, naming the row of the first.
        var firstRow = featured.ToDictionary(f => f!["id"]!.GetValue<int>(), _ => "featured");
        var repeats = 0;
        foreach (var row in home["rows"]!.AsArray())
        {
            row!.AsObject().Select(p => p.Key).Should().BeEquivalentTo("id", "title", "kind", "items", "reason", "layout", "priority", "landing", "tags");
            row["reason"]!.AsObject().Select(p => p.Key).Should().BeEquivalentTo("kind", "text", "anchorItemId", "source");
            row["items"]!.AsArray().Count.Should().BeInRange(1, 20);
            var rowId = row["id"]!.GetValue<string>();
            foreach (var item in row["items"]!.AsArray())
            {
                var id = item!["id"]!.GetValue<int>();
                if (firstRow.TryGetValue(id, out var first))
                {
                    ShouldBeSummary(item, Stage.None, "reason", "chapters", "evidenceFrom");
                    item["evidenceFrom"]!.GetValue<string>().Should().Be(first);
                    repeats++;
                }
                else
                {
                    ShouldBeSummary(item, Stage.ItemAndRefs, HomeItemKeys);
                    firstRow[id] = rowId;
                }
            }
        }
        repeats.Should().BeGreaterThan(0, "the synthetic Home shows some titles twice (the hero and a recently-added row)");

        var again = await h.JsonAsync(h.Adult, "home");
        again["featured"]!.AsArray().Select(f => f!["id"]!.GetValue<int>()).Should().Equal(featured.Select(f => f!["id"]!.GetValue<int>()),
            "the hero is stable within the six-hour window");
    }

    [Fact]
    public async Task Items_paging_facets_and_validation_follow_the_contract()
    {
        await using var h = await BrowseHarness.StartAsync();
        var first = await h.JsonAsync(h.Adult, "items?type=movie&sort=title&take=10");
        first.Select(p => p.Key).Should().BeEquivalentTo("items", "total", "facets");
        first["total"]!.GetValue<int>().Should().Be(30);
        first["items"]!.AsArray().Count.Should().Be(10);
        first["facets"]!.AsObject().Select(p => p.Key).Should().BeEquivalentTo("genres", "decades", "contentRatings", "resolutions", "hdr");
        first["facets"]!["genres"]![0]!.AsObject().Select(p => p.Key).Should().BeEquivalentTo("name", "count");
        first["facets"]!["decades"]![0]!.AsObject().Select(p => p.Key).Should().BeEquivalentTo("decade", "count");
        first["facets"]!["contentRatings"]![0]!.AsObject().Select(p => p.Key).Should().BeEquivalentTo("rating", "count");
        first["facets"]!["resolutions"]!.AsArray().Select(r => r!["name"]!.GetValue<string>()).Should().Equal("4K", "HD", "SD");

        var second = await h.JsonAsync(h.Adult, "items?type=movie&sort=title&skip=10&take=10");
        second.Select(p => p.Key).Should().BeEquivalentTo("items", "total");
        var ids = first["items"]!.AsArray().Concat(second["items"]!.AsArray()).Select(i => i!["id"]!.GetValue<int>()).ToList();
        ids.Should().OnlyHaveUniqueItems();

        // A facet ignores its own dimension but honours the others.
        var drama = await h.JsonAsync(h.Adult, "items?type=movie&genre=drama&take=1");
        drama["total"]!.GetValue<int>().Should().Be(h.Catalog.GenresOf.Count(g => h.Catalog[g.Key].Type == CatalogItemType.Movie && g.Value.Contains("Drama")));
        var allMovies = h.Catalog.GenresOf.Where(g => h.Catalog[g.Key].Type == CatalogItemType.Movie).ToList();
        drama["facets"]!["genres"]!.AsArray().ToDictionary(g => g!["name"]!.GetValue<string>(), g => g!["count"]!.GetValue<int>())
            .Should().BeEquivalentTo(allMovies.SelectMany(g => g.Value).GroupBy(name => name).ToDictionary(g => g.Key, g => g.Count()),
                                     "the genre facet is counted without the genre filter");
        drama["facets"]!["decades"]!.AsArray().Sum(d => d!["count"]!.GetValue<int>())
            .Should().Be(allMovies.Count(g => g.Value.Contains("Drama") && h.Catalog.Years[g.Key] != null), "other facets keep the genre filter");


        foreach (var bad in new[] { "items?sort=random", "items?type=film", "items?decade=1995", "items?watched=maybe", "items?take=-1", "items?sort=bogus",
                                    "items?libraryId=x", "items/index?sort=added" })
        {
            var response = await h.GetAsync(h.Adult, bad);
            response.StatusCode.Should().Be(HttpStatusCode.BadRequest, bad);
            (await response.Content.ReadAsStringAsync()).Should().Contain("\"bad_request\"");
        }
        (await h.GetAsync(h.Adult, "items?libraryId=999")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await h.GetAsync(h.Adult, "items/abc")).StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Take_is_capped_at_200()
    {
        await using var h = await BrowseHarness.StartAsync(new SyntheticCatalogSpec(Movies: 230, Shows: 1, SeasonsPerShow: 1, EpisodesPerSeason: 1, Albums: 1, TracksPerAlbum: 1));
        var big = await h.JsonAsync(h.Adult, "items?type=movie&take=500");
        big["total"]!.GetValue<int>().Should().Be(230);
        big["items"]!.AsArray().Count.Should().Be(200, "take is capped at 200");
        (await h.JsonAsync(h.Adult, "items?type=movie&take=0"))["items"]!.AsArray().Should().BeEmpty();
        (await h.JsonAsync(h.Adult, $"items/{h.Catalog.OfType(CatalogItemType.Show).Single().Id}/children?take=900"))["items"]!.AsArray().Should().ContainSingle();
    }

    [Fact]
    public async Task Random_order_is_deterministic_per_seed_and_pages_do_not_overlap()
    {
        await using var h = await BrowseHarness.StartAsync();
        async Task<List<int>> Page(int seed, int skip) => (await h.JsonAsync(h.Adult, $"items?type=movie&sort=random&seed={seed}&skip={skip}&take=10"))["items"]!
            .AsArray().Select(i => i!["id"]!.GetValue<int>()).ToList();
        var a = await Page(7, 0);
        (await Page(7, 0)).Should().Equal(a);
        var all = a.Concat(await Page(7, 10)).Concat(await Page(7, 20)).ToList();
        all.Should().OnlyHaveUniqueItems().And.HaveCount(30);
        (await Page(8, 0)).Should().NotEqual(a, "another seed shuffles differently");
        a.Should().NotBeInAscendingOrder("the order is shuffled");
    }

    [Fact]
    public async Task The_letter_index_matches_the_title_order()
    {
        await using var h = await BrowseHarness.StartAsync();
        await using (var db = h.Db())
        {
            // Titles across the rail: digits ("#"), letters and a non-Latin title (also "#").
            var movies = h.Catalog.OfType(CatalogItemType.Movie).Take(4).Select(m => m.Id).ToList();
            var titles = new[] { ("2001 Odyssey", "2001 odyssey"), ("Alpha Test", "alpha test"), ("Zulu Night", "zulu night"), ("Ёлка", "ёлка") };
            for (var i = 0; i < 4; i++)
                await db.CatalogItems.Where(c => c.Id == movies[i]).ExecuteUpdateAsync(s => s.SetProperty(c => c.Title, titles[i].Item1).SetProperty(c => c.SortTitle, titles[i].Item2));
        }
        var index   = await h.JsonAsync(h.Adult, "items/index?type=movie");
        var letters = index["letters"]!.AsArray().Select(l => l!.AsObject()).ToList();
        letters.Select(l => l["letter"]!.GetValue<string>()).Should().Equal(new[] { "#" }.Concat(Enumerable.Range('A', 26).Select(c => ((char)c).ToString())));
        var titlesInOrder = (await h.JsonAsync(h.Adult, "items?type=movie&sort=title&take=200"))["items"]!.AsArray().Select(i => i!["sortTitle"]!.GetValue<string>()).ToList();
        foreach (var letter in letters.Where(l => l["count"]!.GetValue<int>() > 0))
        {
            var offset = letter["offset"]!.GetValue<int>();
            var count  = letter["count"]!.GetValue<int>();
            var name   = letter["letter"]!.GetValue<string>();
            titlesInOrder.Skip(offset).Take(count).Should().AllSatisfy(t =>
                (name == "#" ? !(t[0] >= 'a' && t[0] <= 'z') : char.ToUpperInvariant(t[0]).ToString() == name).Should().BeTrue(t));
        }
        letters.Single(l => l["letter"]!.GetValue<string>() == "#")["count"]!.GetValue<int>().Should().Be(2);
        letters.Sum(l => l["count"]!.GetValue<int>()).Should().Be(30);
    }

    [Fact]
    public async Task Children_related_people_search_libraries_and_me_shapes()
    {
        await using var h = await BrowseHarness.StartAsync();
        var c = h.Catalog;
        var show = c.OfType(CatalogItemType.Show).First().Id;
        var children = await h.JsonAsync(h.Adult, $"items/{show}/children?take=1");
        children.Select(p => p.Key).Should().BeEquivalentTo("items", "total");
        children["total"]!.GetValue<int>().Should().Be(2);
        children["items"]!.AsArray().Should().ContainSingle();
        (await h.JsonAsync(h.Adult, $"items/{c.OfType(CatalogItemType.Movie).First().Id}/children"))["total"]!.GetValue<int>().Should().Be(0);

        var related = await h.JsonAsync(h.Adult, $"items/{c.OfType(CatalogItemType.Movie).First(m => m.Available).Id}/related");
        related.Select(p => p.Key).Should().BeEquivalentTo("items");

        var movie  = c.OfType(CatalogItemType.Movie).First(m => m.Available && m.RatingRank == 0).Id;
        var person = await h.JsonAsync(h.Adult, $"people/{c.PeopleOf[movie][0]}");
        person.Select(p => p.Key).Should().BeEquivalentTo("person", "items");
        person["person"]!.AsObject().Select(p => p.Key).Should().BeEquivalentTo("id", "name", "profile");
        person["items"]!.AsArray().Select(i => i!["id"]!.GetValue<int>()).Should().Contain(movie);
        (await h.GetAsync(h.Adult, "people/999999")).StatusCode.Should().Be(HttpStatusCode.NotFound);

        var search = await h.JsonAsync(h.Adult, "search?q=%20Movie%20000&types=track,movie,show&take=3");
        search["query"]!.GetValue<string>().Should().Be("Movie 000");
        search["groups"]!.AsArray().Select(g => g!["type"]!.GetValue<string>()).Should().Equal("track", "movie", "show");
        search["groups"]![0]!["items"]!.AsArray().Should().BeEmpty("empty groups are included");
        search["groups"]![1]!["items"]!.AsArray().Should().HaveCount(3);
        search["groups"]![1]!["items"]![0]!["title"]!.GetValue<string>().Should().StartWith("Movie 000");
        var defaults = await h.JsonAsync(h.Adult, "search?q=episode");
        defaults["groups"]!.AsArray().Select(g => g!["type"]!.GetValue<string>()).Should().Equal("movie", "show", "episode", "artist", "album", "track");
        defaults["groups"]![2]!["items"]!.AsArray().Should().HaveCount(8, "default take is 8");
        (await h.JsonAsync(h.Adult, "search?q=%20%20"))["groups"]!.AsArray().Should().AllSatisfy(g => g!["items"]!.AsArray().Should().BeEmpty());

        var libraries = await h.JsonAsync(h.Adult, "libraries");
        var library = libraries["items"]![0]!.AsObject();
        library.Select(p => p.Key).Should().BeEquivalentTo("id", "name", "kind", "itemCounts", "scan");
        library["itemCounts"]!.AsObject().Select(p => p.Key).Should().BeEquivalentTo("movie", "show", "album", "artist");
        library["scan"]!.AsObject().Select(p => p.Key).Should().BeEquivalentTo("state", "itemsFound", "itemsMatched", "startedAt");
        library["scan"]!["state"]!.GetValue<string>().Should().Be("idle");

        (await h.JsonAsync(h.Adult, "me/history")).Select(p => p.Key).Should().BeEquivalentTo("items", "total");
        (await h.JsonAsync(h.Adult, "me/sessions")).ToJsonString().Should().Be("{\"items\":[]}");
        var end = await h.SendAsync(h.Adult, HttpMethod.Delete, "me/sessions/ps_doesnotexist01");
        end.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await end.Content.ReadAsStringAsync()).Should().Contain("\"not_found\"");
    }

    [Fact]
    public async Task Artwork_is_served_from_the_store_immutable_with_an_etag()
    {
        await using var h = await BrowseHarness.StartAsync();
        var store  = h.Services.GetRequiredService<IArtworkStore>();
        var ingest = await store.IngestFromBytesAsync(TestImages.Solid(400, 600, new SKColor(30, 60, 120)), default);

        string token;
        await using (var db = h.Db()) token = PlayerArtworkTokens.For(db).Encode(ingest.Key);
        token.Should().MatchRegex("^[0-9a-f]{64}$", "the shell's route allow-list requires 64 hex").And.NotBe(ingest.Key);

        var response = await h.GetAsync(h.Adult, $"artwork/{token}?w=185");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Headers.CacheControl!.Private.Should().BeTrue("player pictures are cached privately");
        response.Headers.CacheControl!.MaxAge.Should().Be(TimeSpan.FromDays(365));
        response.Headers.CacheControl!.ToString().Should().Contain("immutable");
        response.Content.Headers.ContentType!.MediaType.Should().Be("image/webp");
        var etag = response.Headers.ETag!.ToString();
        etag.Should().Be($"\"{token}-185\"", "the ETag names the token, not the content key");
        (await h.GetAsync(h.Adult, $"artwork/{token}?w=185", etag)).StatusCode.Should().Be(HttpStatusCode.NotModified);
        (await h.GetAsync(h.Adult, $"artwork/{token}")).StatusCode.Should().Be(HttpStatusCode.OK);

        (await h.GetAsync(h.Adult, $"artwork/{token}?w=100")).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await h.GetAsync(h.Adult, $"artwork/{token.ToUpperInvariant()}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await h.GetAsync(h.Adult, $"artwork/{new string('a', 64)}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await h.GetAsync(h.Adult, $"artwork/{ingest.Key}")).StatusCode.Should().Be(HttpStatusCode.NotFound, "a content key (computable from a public image) is no capability");
        (await h.Accounts.SendAsync(HttpMethod.Get, $"artwork/{token}")).StatusCode.Should().Be(HttpStatusCode.Unauthorized, "a bearer is still required");
    }
}
