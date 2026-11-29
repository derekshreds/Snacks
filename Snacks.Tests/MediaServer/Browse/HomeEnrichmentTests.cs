using System.Net;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Snacks.MediaServer;
using Snacks.MediaServer.Accounts;
using Snacks.MediaServer.Api.Browse;
using Snacks.MediaServer.Catalog.Artwork;
using Snacks.MediaServer.Data;
using Snacks.MediaServer.Events;
using Snacks.MediaServer.Library.Probing;
using Xunit;

namespace Snacks.Tests.MediaServer.Browse;

/// <summary>
///     <c>GET /home</c> for the decision-first Home over a real Kestrel host: every
///     card carries what its stage shows (evidence equal to its detail page, ratings, stage artwork with sizes, show facts
///     that let Play start without a fetch, exact time left, Continue chapters), every row its reason/layout/priority/
///     landing, day texts only with <c>?tz=</c>, ETags that move with every input — and a restricted profile finds no
///     restricted title anywhere (cards, refs, next episodes, chapters, counts, people). Synthetic names only.
/// </summary>
[Collection("EnvConfigOverrides")]
public sealed class HomeEnrichmentTests
{
    private static long _revision = 1000;

    /******************************************************************
     *  Helpers
     ******************************************************************/

    private static IEnumerable<(string Row, JsonObject Card)> Cards(JsonObject home)
    {
        foreach (var featured in home["featured"]!.AsArray()) yield return ("featured", featured!.AsObject());
        foreach (var row in home["rows"]!.AsArray())
            foreach (var item in row!["items"]!.AsArray())
                yield return (row["id"]!.GetValue<string>(), item!.AsObject());
    }

    private static JsonObject? Row(JsonObject home, string id)
        => home["rows"]!.AsArray().Select(r => r!.AsObject()).FirstOrDefault(r => r["id"]!.GetValue<string>() == id);

    /// <summary>
    ///     The card of <paramref name="id"/> in <paramref name="row"/>, with its evidence: a later card of a title (evidence
    ///     once per response) is merged with the first card it names, as a client reads it.
    /// </summary>
    private static JsonObject Card(JsonObject home, string row, int id)
    {
        var card = RawCard(home, row, id);
        if (card["evidenceFrom"] is not { } from) return card;
        var first = Cards(home).First(c => Id(c.Card) == id).Card;
        from.GetValue<string>().Should().Be(Cards(home).First(c => Id(c.Card) == id).Row, "a repeated card names the row of the first");
        first["evidenceFrom"].Should().BeNull();
        var merged = card.DeepClone().AsObject();
        foreach (var member in HomeItemView.EvidenceMembers)
        {
            merged.ContainsKey(member).Should().BeFalse($"a repeated card leaves {member} out");
            merged[member] = first[member]?.DeepClone();
        }
        merged["artwork"] = first["artwork"]!.DeepClone();
        foreach (var reference in new[] { "parent", "grandparent" })
            if (first[reference] is JsonObject r) merged[reference] = r.DeepClone();
        merged.Remove("evidenceFrom");
        return merged;
    }

    /// <summary> The card exactly as written. </summary>
    private static JsonObject RawCard(JsonObject home, string row, int id)
        => Row(home, row)!["items"]!.AsArray().Select(i => i!.AsObject()).Single(i => i["id"]!.GetValue<int>() == id);

    private static int Id(JsonNode? node) => node!["id"]!.GetValue<int>();

    /// <summary> A committed catalog change, as every catalog writer publishes it. </summary>
    private static void Publish(BrowseHarness h, params int[] ids)
        => h.Services.GetRequiredService<LibraryChangeNotifier>().Publish(new Dictionary<int, long> { [h.Catalog.MainLibraryId] = Interlocked.Increment(ref _revision) }, ids);

    private static async Task EditAsync(BrowseHarness h, int id, Action<CatalogItem> edit)
    {
        await using (var db = h.Db())
        {
            var item = await db.CatalogItems.SingleAsync(i => i.Id == id);
            edit(item);
            await db.SaveChangesAsync();
        }
        Publish(h, id);
    }

    private static async Task<string> ETagAsync(BrowseHarness h, BrowseHarness.Profile profile, string path = "home")
    {
        var response = await h.GetAsync(profile, path);
        response.StatusCode.Should().Be(HttpStatusCode.OK, path);
        return response.Headers.ETag!.ToString();
    }

    private static async Task<List<CatalogItem>> EpisodesAsync(BrowseHarness h, int showId)
    {
        await using var db = h.Db();
        return await db.CatalogItems.AsNoTracking().Where(e => e.Type == CatalogItemType.Episode && e.GrandparentId == showId)
                       .OrderBy(e => e.ParentIndex).ThenBy(e => e.Index).ToListAsync();
    }

    /******************************************************************
     *  Evidence and ratings
     ******************************************************************/

    [Fact]
    public async Task Cards_carry_the_evidence_of_their_detail_page_so_focusing_one_needs_no_fetch()
    {
        await using var h = await BrowseHarness.StartAsync();
        var first = Id(Row(await h.JsonAsync(h.Adult, "home"), "recent-movies")!["items"]![0]);
        var longOverview = string.Join(' ', Enumerable.Range(0, 120).Select(i => "premise" + i));
        await EditAsync(h, first, m =>
        {
            m.TrailersJson = """[{"name":"Synthetic Trailer","site":"YouTube","key":"Abc123Def45"}]""";
            m.Overview = longOverview;
            m.CommunityRatingVotes = 1234;
        });
        await using (var db = h.Db())
        {
            // A job stored in another casing still counts, as on the detail page.
            var codirector = new Person { Name = "Synthetic Codirector", TmdbId = 990_002 };
            db.People.Add(codirector);
            await db.SaveChangesAsync();
            db.Credits.Add(new Credit { CatalogItemId = first, PersonId = codirector.Id, Kind = CreditKind.Crew, Job = "director", Order = 1 });
            await db.SaveChangesAsync();
        }
        Publish(h, first);

        var home = await h.JsonAsync(h.Adult, "home");
        var compared = 0;
        foreach (var (_, card) in Cards(home).Where(c => c.Card["type"]!.GetValue<string>() is "movie" or "show").DistinctBy(c => Id(c.Card)))
        {
            var id = Id(card);
            var detail = await h.JsonAsync(h.Adult, $"items/{id}");
            card["overview"]?.GetValue<string>().Should().Be(HomeEvidence.ClipOverview(detail["overview"]?.GetValue<string>()), $"item {id}");
            card["tagline"]?.GetValue<string>().Should().Be(detail["tagline"]?.GetValue<string>());
            card["castPreview"]!.AsArray().Select(p => (p!["personId"]!.GetValue<int>(), p["name"]!.GetValue<string>())).Should()
                .Equal(detail["cast"]!.AsArray().Take(3).Select(p => (p!["personId"]!.GetValue<int>(), p["name"]!.GetValue<string>())));
            string[] Crew(string job) => detail["crew"]!.AsArray().Where(c => string.Equals(c!["job"]!.GetValue<string>(), job, StringComparison.OrdinalIgnoreCase))
                                                         .Select(c => c!["name"]!.GetValue<string>()).Distinct().Take(2).ToArray();
            card["directors"]!.AsArray().Select(n => n!.GetValue<string>()).Should().Equal(Crew("Director"));
            card["creators"]!.AsArray().Select(n => n!.GetValue<string>()).Should().Equal(card["type"]!.GetValue<string>() == "show" ? Crew("Creator") : []);
            card["hasTrailer"]!.GetValue<bool>().Should().Be(detail["trailers"]!.AsArray().Count > 0);
            var rating = detail["communityRating"]?.GetValue<double>();
            card["ratings"]!.AsArray().Select(r => (r!["source"]!.GetValue<string>(), r["value"]!.GetValue<double>(), r["scale"]!.GetValue<int>()))
                .Should().Equal(rating is { } value ? [("tmdb", value, 10)] : Array.Empty<(string, double, int)>());
            if (++compared == 20) break;
        }
        compared.Should().BeGreaterThanOrEqualTo(10);

        var edited = Card(home, "recent-movies", first);
        edited["hasTrailer"]!.GetValue<bool>().Should().BeTrue();
        edited["directors"]!.AsArray().Select(n => n!.GetValue<string>()).Should().Contain("Synthetic Codirector").And.HaveCount(2);
        var overview = edited["overview"]!.GetValue<string>();
        overview.Length.Should().BeLessThanOrEqualTo(300);
        overview.Should().EndWith("…");
        longOverview.Should().StartWith(overview[..^1]);
        edited["ratings"]![0]!["votes"]!.GetValue<int>().Should().Be(1234);
        edited["seasonCount"].Should().BeNull("show facts are for shows");
        edited["nextEpisode"].Should().BeNull();
        edited["playTarget"].Should().BeNull("movies play themselves; only shows (and the hero) carry a target");
        edited["remainingSeconds"]!.GetValue<double>().Should().Be(edited["durationSeconds"]!.GetValue<double>(), "not started: the whole movie");

        // The hero keeps its whole synopsis (FeaturedItem.overview as before); the same title in a row is cut.
        var hero = Id(home["featured"]![0]);
        await EditAsync(h, hero, m => m.Overview = longOverview);
        var again = await h.JsonAsync(h.Adult, "home");
        again["featured"]!.AsArray().Single(f => Id(f) == hero)!["overview"]!.GetValue<string>().Should().Be(longOverview);
        // A row card of a featured title is a repeat: it names the hero, which carries the evidence.
        foreach (var (row, card) in Cards(again).Where(c => c.Row != "featured" && Id(c.Card) == hero))
        {
            card["evidenceFrom"]!.GetValue<string>().Should().Be("featured", row);
            card.ContainsKey("overview").Should().BeFalse(row);
        }
    }

    /******************************************************************
     *  Next episode / play target, time left, show facts
     ******************************************************************/

    [Fact]
    public async Task Show_cards_play_without_a_fetch_and_know_their_seasons_status_end_and_exact_time_left()
    {
        await using var h = await BrowseHarness.StartAsync();
        var shows = Row(await h.JsonAsync(h.Adult, "home"), "recent-shows")!["items"]!.AsArray().Select(Id).ToList();
        var (partly, fresh, caughtUp) = (shows[0], shows[1], shows[2]);
        await EditAsync(h, partly, s => { s.Status = "Ended"; s.LastAirDate = new DateOnly(2022, 5, 1); });
        await EditAsync(h, fresh, s => { s.Status = "Returning Series"; s.LastAirDate = new DateOnly(2026, 1, 1); });
        var episodes = await EpisodesAsync(h, partly);
        await h.MutateAsync(h.Adult, HttpMethod.Post, $"items/{episodes[0].Id}/watched");
        await h.MutateAsync(h.Adult, HttpMethod.Put, $"items/{episodes[1].Id}/state", new { positionSeconds = 600 });
        await h.MutateAsync(h.Adult, HttpMethod.Post, $"items/{caughtUp}/watched");

        var home = await h.JsonAsync(h.Adult, "home");
        var card = Card(home, "recent-shows", partly);
        card["nextEpisode"]!.AsObject().Select(p => p.Key).Should().BeEquivalentTo(
            "id", "type", "title", "parentIndex", "index", "runtimeMinutes", "durationSeconds", "releaseDate", "positionSeconds", "remainingSeconds",
            "userState");
        Id(card["nextEpisode"]).Should().Be(episodes[1].Id, "the in-progress episode");
        card["nextEpisode"]!["type"]!.GetValue<string>().Should().Be("episode");
        card["nextEpisode"]!["positionSeconds"]!.GetValue<double>().Should().Be(600);
        // Its own userState, as any item's — what a client's "Resume or Play" reads.
        var nextState = card["nextEpisode"]!["userState"]!.AsObject();
        nextState.Select(p => p.Key).Should().BeEquivalentTo("positionSeconds", "completed", "inMyList", "playCount", "lastPlayedAt", "leafCount",
                                                              "watchedLeafCount", "newLeafCount");
        nextState["positionSeconds"]!.GetValue<double>().Should().Be(600);
        nextState["completed"]!.GetValue<bool>().Should().BeFalse();
        nextState["lastPlayedAt"].Should().NotBeNull();
        nextState["leafCount"].Should().BeNull("a leaf");
        var detailState = (await h.JsonAsync(h.Adult, $"items/{episodes[1].Id}"))["userState"]!.AsObject();
        nextState.ToJsonString().Should().Be(detailState.ToJsonString(), "the episode page's own userState");
        card["nextEpisode"]!["remainingSeconds"]!.GetValue<double>().Should().Be(2400 - 600);
        card["playTarget"]!["itemId"]!.GetValue<int>().Should().Be(episodes[1].Id);
        card["playTarget"]!["label"]!.GetValue<string>().Should().Be("Resume S1 · E2");
        card["playTarget"]!["positionSeconds"]!.GetValue<double>().Should().Be(600);
        card["remainingSeconds"]!.GetValue<double>().Should().Be(2400 - 600 + 4 * 2400, "exact: the in-progress episode's rest plus every unwatched one");
        card["seasonCount"]!.GetValue<int>().Should().Be(2);
        card["status"]!.GetValue<string>().Should().Be("Ended");
        card["endYear"]!.GetValue<int>().Should().Be(2022);
        card["reason"]!["kind"]!.GetValue<string>().Should().Be("episodesLeft");
        card["reason"]!["text"]!.GetValue<string>().Should().Be("5 episodes left");
        (await h.JsonAsync(h.Adult, $"items/{partly}"))["nextEpisode"]!["id"]!.GetValue<int>().Should().Be(episodes[1].Id, "the show page agrees");

        var untouched = Card(home, "recent-shows", fresh);
        var freshEpisodes = await EpisodesAsync(h, fresh);
        Id(untouched["nextEpisode"]).Should().Be(freshEpisodes[0].Id, "never watched: S1 E1");
        untouched["nextEpisode"]!["positionSeconds"]!.GetValue<double>().Should().Be(0);
        untouched["playTarget"]!["label"]!.GetValue<string>().Should().Be("Play S1 · E1");
        untouched["nextEpisode"]!["userState"]!["positionSeconds"]!.GetValue<double>().Should().Be(0);
        untouched["remainingSeconds"].Should().BeNull("a show not started has no time left (its stage shows its seasons)");
        untouched["endYear"].Should().BeNull("a returning show has no end year");

        var done = Card(home, "recent-shows", caughtUp);
        done["nextEpisode"].Should().BeNull("caught up: nothing is next");
        done["playTarget"]!["label"]!.GetValue<string>().Should().Be("Play S1 · E1", "Play starts the show again, as the hero does");
        done["remainingSeconds"]!.GetValue<double>().Should().Be(0);
        done["reason"]!["kind"]!.GetValue<string>().Should().Be("watched");
        done["reason"]!["text"].Should().BeNull("'Watched in …' names a day: only with ?tz=");
    }

    /// <summary>
    ///     A show card's <c>nextEpisode.userState</c> is the episode's own — My List and play count
    ///     included, not only the position. The values come from the decisive-episode read of NextUp and the show facts of the
    ///     page's evidence, so a test whose episode is neither in My List nor played before cannot tell them
    ///     from <c>false</c>/<c>0</c>.
    /// </summary>
    [Fact]
    public async Task A_show_cards_next_episode_user_state_carries_my_list_and_play_count_as_its_detail_page()
    {
        await using var h = await BrowseHarness.StartAsync();
        var home0 = await h.JsonAsync(h.Adult, "home");
        var show = Cards(home0).Where(c => c.Card["type"]!.GetValue<string>() == "show" && c.Card["evidenceFrom"] == null).Select(c => Id(c.Card)).First();
        var episodes = await EpisodesAsync(h, show);
        var next = episodes[1].Id;
        await h.MutateAsync(h.Adult, HttpMethod.Post, $"items/{episodes[0].Id}/watched");
        await h.MutateAsync(h.Adult, HttpMethod.Put, $"items/{next}/state", new { inMyList = true, positionSeconds = 600 });
        await using (var db = h.Db())
        {
            var row = await db.UserItemStates.SingleAsync(s => s.PlayerUserId == h.Adult.UserId && s.CatalogItemId == next);
            row.PlayCount = 2;                                                     // as after two earlier full plays
            await db.SaveChangesAsync();
        }
        // A state write of the profile's own moves the page's revision, so Home is computed again with the play count.
        await h.MutateAsync(h.Adult, HttpMethod.Put, $"items/{next}/state", new { positionSeconds = 601 });

        var detail = (await h.JsonAsync(h.Adult, $"items/{next}"))["userState"]!.AsObject();
        detail["inMyList"]!.GetValue<bool>().Should().BeTrue();
        detail["playCount"]!.GetValue<int>().Should().Be(2);
        var home = await h.JsonAsync(h.Adult, "home");
        var card = Cards(home).First(c => Id(c.Card) == show && c.Card["evidenceFrom"] == null).Card;
        Id(card["nextEpisode"]).Should().Be(next, "the in-progress episode is next");
        var state = card["nextEpisode"]!["userState"]!.AsObject();
        state["inMyList"]!.GetValue<bool>().Should().BeTrue("the next episode is in My List");
        state["playCount"]!.GetValue<int>().Should().BeGreaterThan(0, "the next episode was played before");
        state["positionSeconds"]!.GetValue<double>().Should().Be(601);
        state.ToJsonString().Should().Be(detail.ToJsonString(), "nextEpisode.userState is the episode page's own");
    }

    /// <summary>
    ///     The time left counts each default version once (a multi-episode file is not counted once per episode), treats the rest of a watched file as watched (as NextUp does), and is
    ///     <c>null</c> (not 0) for a started show with no available episode the profile may see.
    /// </summary>
    [Fact]
    public async Task A_shows_time_left_counts_a_multi_episode_file_once_and_is_unknown_without_episodes()
    {
        await using var h = await BrowseHarness.StartAsync();
        var show = Id(Row(await h.JsonAsync(h.Adult, "home"), "recent-shows")!["items"]![0]);
        var episodes = await EpisodesAsync(h, show);
        episodes.Should().HaveCount(6, "two seasons of three");
        await using (var db = h.Db())
        {
            // S1 E1–E2 in one 80-minute file (both episodes carry the file's duration, as the catalog rollups write it).
            var first  = await db.CatalogItems.SingleAsync(e => e.Id == episodes[0].Id);
            var second = await db.CatalogItems.SingleAsync(e => e.Id == episodes[1].Id);
            var file   = await db.LibraryFiles.SingleAsync(f => f.Id == first.DefaultFileId);
            file.DurationSeconds = first.DurationSeconds = second.DurationSeconds = 4800;
            db.CatalogItemFiles.Add(new CatalogItemFile { CatalogItemId = second.Id, LibraryFileId = file.Id });
            second.DefaultFileId = file.Id;
            await db.SaveChangesAsync();
        }
        Publish(h, show, episodes[0].Id, episodes[1].Id);

        await h.MutateAsync(h.Adult, HttpMethod.Put, $"items/{episodes[0].Id}/state", new { positionSeconds = 600 });
        Card(await h.JsonAsync(h.Adult, "home"), "recent-shows", show)["remainingSeconds"]!.GetValue<double>()
            .Should().Be(4800 - 600 + 4 * 2400, "the double episode's file once, less where E1 stopped, and the other four");

        await h.MutateAsync(h.Adult, HttpMethod.Post, $"items/{episodes[0].Id}/watched");
        var watched = Card(await h.JsonAsync(h.Adult, "home"), "recent-shows", show);
        watched["remainingSeconds"]!.GetValue<double>().Should().Be(4 * 2400, "E2 is on the watched file: NextUp moves past it");
        Id(watched["nextEpisode"]).Should().Be(episodes[2].Id, "the show page's NextUp skips the rest of the file too");

        // A started show on My List whose episodes are all gone: time left unknown, not "nothing left".
        var gone = h.Catalog.OfType(CatalogItemType.Show).First(s => s.Id != show && s.RatingRank == 0).Id;
        var goneEpisodes = await EpisodesAsync(h, gone);
        await h.MutateAsync(h.Adult, HttpMethod.Post, $"items/{goneEpisodes[0].Id}/watched");
        await h.MutateAsync(h.Adult, HttpMethod.Put, $"items/{gone}/state", new { inMyList = true });
        await using (var db = h.Db())
        {
            foreach (var item in await db.CatalogItems.Where(i => i.Id == gone || i.GrandparentId == gone || i.ParentId == gone).ToListAsync())
                item.IsAvailable = false;
            await db.SaveChangesAsync();
        }
        Publish(h, gone);
        var listed = Card(await h.JsonAsync(h.Adult, "home"), "mylist", gone);
        listed["remainingSeconds"].Should().BeNull("no available episode: unknown");
        listed["seasonCount"]!.GetValue<int>().Should().Be(0);
    }

    /// <summary>
    ///     Each title's evidence is written once per response — on its first card (the hero first,
    ///     then the rows in order); a later card of it names that row and carries only its own reason and chapters.
    /// </summary>
    [Fact]
    public async Task Each_titles_evidence_is_written_once_per_response()
    {
        await using var h = await BrowseHarness.StartAsync();
        var hero = Id((await h.JsonAsync(h.Adult, "home"))["featured"]![0]);
        await h.MutateAsync(h.Adult, HttpMethod.Put, $"items/{hero}/state", new { inMyList = true });
        var response = await h.GetAsync(h.Adult, "home");
        var text = await response.Content.ReadAsStringAsync();
        var home = JsonNode.Parse(text)!.AsObject();

        var first = new Dictionary<int, string>();
        int repeats = 0, cards = 0;
        foreach (var (row, card) in Cards(home))
        {
            cards++;
            var id = Id(card);
            if (!first.TryGetValue(id, out var firstRow))
            {
                first[id] = row;
                card.ContainsKey("evidenceFrom").Should().BeFalse($"{row}: the first card of {id} carries its evidence");
                foreach (var member in HomeItemView.EvidenceMembers) card.ContainsKey(member).Should().BeTrue($"{row} {id} {member}");
                continue;
            }
            repeats++;
            card["evidenceFrom"]!.GetValue<string>().Should().Be(firstRow);
            foreach (var member in HomeItemView.EvidenceMembers) card.ContainsKey(member).Should().BeFalse($"{row} {id} {member}");
            card["artwork"]!.AsObject().Select(p => p.Key).Should().NotContain(["backdrops", "backdropTextless", "logoTone"]);
            card.ContainsKey("reason").Should().BeTrue("a card's own reason");
            card.ContainsKey("chapters").Should().BeTrue();
        }
        repeats.Should().BeGreaterThan(0);
        RawCard(home, "mylist", hero)["evidenceFrom"]!.GetValue<string>().Should().Be("featured");
        RawCard(home, "mylist", hero)["reason"]!["kind"]!.GetValue<string>().Should().Be("inMyList", "the row's own reason stays");
        text.Length.Should().BeLessThan(cards * 2000, "about the size of a summary per card, not a summary plus evidence");
    }

    /******************************************************************
     *  Reasons in Continue, chapters
     ******************************************************************/

    /// <summary>
    ///     A Continue card's chapters are those of the version Resume plays — the one this profile
    ///     last played when it is still there and allowed (session create's choice), else the default.
    /// </summary>
    [Fact]
    public async Task Continue_chapters_follow_the_version_the_profile_last_played()
    {
        await using var h = await BrowseHarness.StartAsync();
        var movie = h.Catalog.OfType(CatalogItemType.Movie).First(m => m.Available && m.RatingRank == 0).Id;
        int extended;
        await using (var db = h.Db())
        {
            var theatrical = await db.LibraryFiles.SingleAsync(f => f.Id == h.Catalog.FileOf[movie]);
            theatrical.ChaptersJson = StoredJson.SerializeList(new[] { new StoredChapter(0, 600, "Synthetic Theatrical Opening") });
            var cut = NewFile("/media/movies/synthetic-extended-cut.mkv", 9000, StoredJson.SerializeList(new[] { new StoredChapter(0, 900, "Synthetic Extended Opening") }));
            db.LibraryFiles.Add(cut);
            await db.SaveChangesAsync();
            db.CatalogItemFiles.Add(new CatalogItemFile { CatalogItemId = movie, LibraryFileId = cut.Id });
            db.LibraryFileMembers.Add(new LibraryFileMember { LibraryId = h.Catalog.MainLibraryId, LibraryFileId = cut.Id });
            await db.SaveChangesAsync();
            extended = cut.Id;
        }
        Publish(h, movie);
        await h.MutateAsync(h.Adult, HttpMethod.Put, $"items/{movie}/state", new { positionSeconds = 600 });
        string Chapter(JsonObject home) => Card(home, "continue", movie)["chapters"]![0]!["title"]!.GetValue<string>();
        Chapter(await h.JsonAsync(h.Adult, "home")).Should().Be("Synthetic Theatrical Opening", "nothing played yet: the default version");

        async Task SetLastFileAsync(int? fileId)
        {
            await using var db = h.Db();
            (await db.UserItemStates.SingleAsync(s => s.PlayerUserId == h.Adult.UserId && s.CatalogItemId == movie)).LastFileId = fileId;
            await db.SaveChangesAsync();
            h.Services.GetRequiredService<UserStateNotifier>().Bump(h.Adult.UserId);
        }
        await SetLastFileAsync(extended);
        Chapter(await h.JsonAsync(h.Adult, "home")).Should().Be("Synthetic Extended Opening", "Resume plays the extended cut it played last");

        await using (var db = h.Db())
        {
            (await db.LibraryFiles.SingleAsync(f => f.Id == extended)).MissingSince = DateTime.UtcNow;
            await db.SaveChangesAsync();
        }
        Publish(h, movie);
        Chapter(await h.JsonAsync(h.Adult, "home")).Should().Be("Synthetic Theatrical Opening", "a missing last version: the default again");
    }

    [Fact]
    public async Task Continue_cards_say_what_is_left_and_carry_the_chapters_of_the_version_they_resume()
    {
        await using var h = await BrowseHarness.StartAsync();
        var movie = h.Catalog.OfType(CatalogItemType.Movie).First(m => m.Available && m.RatingRank == 0).Id;
        await using (var db = h.Db())
        {
            var file = await db.LibraryFiles.SingleAsync(f => f.Id == h.Catalog.FileOf[movie]);
            file.ChaptersJson = StoredJson.SerializeList(new[] { new StoredChapter(0, 300, "Synthetic Opening"), new StoredChapter(300, 900, "Synthetic Middle") });
            await db.SaveChangesAsync();
        }
        Publish(h, movie);
        var shows = h.Catalog.OfType(CatalogItemType.Show).Where(s => s.RatingRank == 0 || s.RatingRank == 7).Select(s => s.Id).Take(2).ToList();
        var nextUp = await EpisodesAsync(h, shows[0]);
        var playing = await EpisodesAsync(h, shows[1]);
        await h.MutateAsync(h.Adult, HttpMethod.Put, $"items/{movie}/state", new { positionSeconds = 600 });
        await h.MutateAsync(h.Adult, HttpMethod.Post, $"items/{nextUp[0].Id}/watched");
        await h.MutateAsync(h.Adult, HttpMethod.Put, $"items/{playing[1].Id}/state", new { positionSeconds = 120 });

        var home = await h.JsonAsync(h.Adult, "home");
        var row = Row(home, "continue")!;
        row["landing"]!.GetValue<bool>().Should().BeTrue("Home lands on Continue watching when it exists");
        home["rows"]!.AsArray().Count(r => r!["landing"]!.GetValue<bool>()).Should().Be(1);

        var movieCard = Card(home, "continue", movie);
        var left = movieCard["durationSeconds"]!.GetValue<double>() - 600;
        movieCard["remainingSeconds"]!.GetValue<double>().Should().Be(left);
        movieCard["reason"]!.AsObject().Select(p => p.Key).Should().BeEquivalentTo("kind", "text", "source");
        movieCard["reason"]!["kind"]!.GetValue<string>().Should().Be("continue");
        movieCard["reason"]!["text"]!.GetValue<string>().Should().Be(HomeReasons.Remaining(left));
        movieCard["chapters"]!.AsArray().Select(c => c!["title"]!.GetValue<string>()).Should().Equal("Synthetic Opening", "Synthetic Middle");
        movieCard["chapters"]![1]!["startSeconds"]!.GetValue<double>().Should().Be(300);

        var playingCard = Card(home, "continue", playing[1].Id);
        playingCard["reason"]!["text"]!.GetValue<string>().Should().Be("S1 E2 · 38 min left");
        playingCard["chapters"].Should().BeNull("no chapters in the file");
        var nextCard = Card(home, "continue", nextUp[1].Id);
        nextCard["reason"]!["kind"]!.GetValue<string>().Should().Be("nextEpisode");
        nextCard["reason"]!["text"]!.GetValue<string>().Should().Be("Next episode · S1 E2", "the player's wording for a next episode");
        nextCard["castPreview"]!.AsArray().Select(p => p!["personId"]!.GetValue<int>()).Should()
            .BeSubsetOf(h.Catalog.PeopleOf[shows[0]], "an episode shows its show's cast").And.HaveCount(3);
        nextCard["creators"]!.AsArray().Should().ContainSingle();
        nextCard["directors"]!.AsArray().Should().BeEmpty();
        nextCard["overview"].Should().BeNull("synthetic episodes have no overview");

        foreach (var (rowId, card) in Cards(home).Where(c => c.Row != "continue"))
            card["chapters"].Should().BeNull($"chapters only in Continue ({rowId})");
    }

    /******************************************************************
     *  Row metadata, the genre floor
     ******************************************************************/

    [Fact]
    public async Task Rows_carry_their_reason_layout_priority_and_landing_and_the_genre_floor_is_a_setting()
    {
        await using var h = await BrowseHarness.StartAsync();
        var recent = Row(await h.JsonAsync(h.Adult, "home"), "recent-movies")!["items"]!.AsArray().Select(Id).Take(3).ToList();
        var now = h.Accounts.Clock.GetUtcNow().UtcDateTime;
        foreach (var id in recent) await EditAsync(h, id, m => m.AddedAt = now.AddDays(-2));

        var home = await h.JsonAsync(h.Adult, "home");
        var rows = home["rows"]!.AsArray().Select(r => r!.AsObject()).ToList();
        rows.Should().NotContain(r => r["id"]!.GetValue<string>() == "continue");
        rows.Should().OnlyContain(r => r["layout"]!.GetValue<string>() == "rail" && r["tags"] == null && !r["landing"]!.GetValue<bool>());
        rows.Select(r => r["priority"]!.GetValue<int>()).Should().BeInDescendingOrder();
        rows.Should().OnlyContain(r => r["reason"]!["source"]!.GetValue<string>() == "rules" && r["reason"]!["anchorItemId"] == null);
        var kinds = rows.ToDictionary(r => r["id"]!.GetValue<string>(), r => r["reason"]!["kind"]!.GetValue<string>());
        kinds["recent-movies"].Should().Be("recentlyAdded");
        kinds["recent-shows"].Should().Be("newEpisodes");
        kinds["recent-albums"].Should().Be("recentlyAdded");
        kinds.Where(k => k.Key.StartsWith("genre:", StringComparison.Ordinal)).Should().OnlyContain(k => k.Value == "genre");
        Row(home, "recent-movies")!["reason"]!["text"]!.GetValue<string>().Should().Be("3 added in the past week");
        Row(home, "recent-shows")!["reason"]!["text"].Should().BeNull("no new episodes for this profile");
        Row(home, "recent-albums")!["reason"]!["text"].Should().BeNull("nothing added this week");

        // Genre rows meet the floor; raising it is a settings change that moves the tag (no catalog change).
        var genres = rows.Where(r => r["id"]!.GetValue<string>().StartsWith("genre:", StringComparison.Ordinal)).ToList();
        genres.Should().OnlyContain(r => r["items"]!.AsArray().Count >= MediaServerSettings.DefaultHomeMinGenreRowItems);
        var tag = await ETagAsync(h, h.Adult);
        var store = h.Services.GetRequiredService<MediaServerSettingsStore>();
        var settings = store.Current.Clone();
        settings.HomeMinGenreRowItems = 20;
        store.Save(settings);
        (await h.GetAsync(h.Adult, "home", tag)).StatusCode.Should().Be(HttpStatusCode.OK, "the floor is part of the tag");
        (await h.JsonAsync(h.Adult, "home"))["rows"]!.AsArray().Should().NotContain(r => r!["id"]!.GetValue<string>().StartsWith("genre:", StringComparison.Ordinal),
            "no synthetic genre has 20 titles");
        settings.HomeMinGenreRowItems = 0;
        var invalid = () => store.Save(settings);
        invalid.Should().Throw<Exception>("1–20");
    }

    /******************************************************************
     *  Day texts, tz and the ETag
     ******************************************************************/

    [Fact]
    public async Task Day_texts_need_the_viewers_time_zone_which_is_part_of_the_etag()
    {
        await using var h = await BrowseHarness.StartAsync();
        var recent = Row(await h.JsonAsync(h.Adult, "home"), "recent-movies")!["items"]!.AsArray().Select(Id).Take(2).ToList();
        var today = h.Accounts.Clock.GetUtcNow().UtcDateTime.Date;
        await EditAsync(h, recent[0], m => m.AddedAt = today);
        await EditAsync(h, recent[1], m => m.AddedAt = today.AddDays(-1).AddHours(12));

        var plain = await h.JsonAsync(h.Adult, "home");
        foreach (var id in recent)
        {
            Card(plain, "recent-movies", id)["reason"]!["kind"]!.GetValue<string>().Should().Be("recentlyAdded");
            Card(plain, "recent-movies", id)["reason"]!["text"].Should().BeNull("without tz the player words the day itself");
        }
        var utc = await h.JsonAsync(h.Adult, "home?tz=UTC");
        Card(utc, "recent-movies", recent[0])["reason"]!["text"]!.GetValue<string>().Should().Be("Added today");
        Card(utc, "recent-movies", recent[1])["reason"]!["text"]!.GetValue<string>().Should().Be("Added yesterday");

        var bad = await h.GetAsync(h.Adult, "home?tz=Europe%2FBerlin%3Bx");
        bad.StatusCode.Should().Be(HttpStatusCode.BadRequest, "malformed");
        JsonNode.Parse(await bad.Content.ReadAsStringAsync())!["error"]!.GetValue<string>().Should().Be("bad_request");
        (await h.GetAsync(h.Adult, "home?tz=..%2F..%2Fetc%2Fpasswd")).StatusCode.Should().Be(HttpStatusCode.BadRequest);

        var plainTag = await ETagAsync(h, h.Adult);

        // A well-formed zone this server does not know costs only the day texts, not the page — the body and
        // the tag are those without tz.
        var unknown = await h.GetAsync(h.Adult, "home?tz=Not/AZone");
        unknown.StatusCode.Should().Be(HttpStatusCode.OK);
        unknown.Headers.ETag!.ToString().Should().Be(plainTag);
        var unknownHome = JsonNode.Parse(await unknown.Content.ReadAsStringAsync())!.AsObject();
        foreach (var id in recent) Card(unknownHome, "recent-movies", id)["reason"]!["text"].Should().BeNull();
        unknownHome.ToJsonString().Should().Be(plain.ToJsonString());
        var utcTag   = await ETagAsync(h, h.Adult, "home?tz=UTC");
        var farTag   = await ETagAsync(h, h.Adult, "home?tz=Pacific/Kiritimati");
        new[] { plainTag, utcTag, farTag }.Should().OnlyHaveUniqueItems("the zone (and the viewer's date there) is part of the tag");
        (await h.GetAsync(h.Adult, "home?tz=UTC", utcTag)).StatusCode.Should().Be(HttpStatusCode.NotModified);
        (await h.GetAsync(h.Adult, "home?tz=UTC", plainTag)).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task The_etag_moves_when_evidence_changes_and_the_body_follows()
    {
        await using var h = await BrowseHarness.StartAsync();
        var home = await h.JsonAsync(h.Adult, "home");
        var movie = Id(Row(home, "recent-movies")!["items"]![0]);
        var show  = Id(Row(home, "recent-shows")!["items"]![0]);
        var tag = await ETagAsync(h, h.Adult);

        await EditAsync(h, movie, m => m.Overview = "A synthetic premise, rewritten.");
        (await h.GetAsync(h.Adult, "home", tag)).StatusCode.Should().Be(HttpStatusCode.OK, "an overview change is a catalog change");
        Card(await h.JsonAsync(h.Adult, "home"), "recent-movies", movie)["overview"]!.GetValue<string>().Should().Be("A synthetic premise, rewritten.");
        tag = await ETagAsync(h, h.Adult);

        int lead;
        await using (var db = h.Db())
        {
            var person = new Person { Name = "Synthetic Lead", TmdbId = 990_001 };
            db.People.Add(person);
            await db.SaveChangesAsync();
            db.Credits.Add(new Credit { CatalogItemId = movie, PersonId = person.Id, Kind = CreditKind.Cast, Character = "Lead", Order = -1 });
            await db.SaveChangesAsync();
            lead = person.Id;
        }
        Publish(h, movie);
        (await h.GetAsync(h.Adult, "home", tag)).StatusCode.Should().Be(HttpStatusCode.OK, "a cast change moves the tag");
        var castCard = Card(await h.JsonAsync(h.Adult, "home"), "recent-movies", movie);
        castCard["castPreview"]![0]!["personId"]!.GetValue<int>().Should().Be(lead, "billing order");
        castCard["castPreview"]!.AsArray().Should().HaveCount(3);
        tag = await ETagAsync(h, h.Adult);

        await EditAsync(h, show, s => { s.Status = "Canceled"; s.LastAirDate = new DateOnly(2019, 2, 3); });
        (await h.GetAsync(h.Adult, "home", tag)).StatusCode.Should().Be(HttpStatusCode.OK);
        Card(await h.JsonAsync(h.Adult, "home"), "recent-shows", show)["endYear"]!.GetValue<int>().Should().Be(2019);
        tag = await ETagAsync(h, h.Adult);
        (await h.GetAsync(h.Adult, "home", tag)).StatusCode.Should().Be(HttpStatusCode.NotModified, "nothing changed since");
    }

    /******************************************************************
     *  Sizes, textless backdrops and logo tone
     ******************************************************************/

    [Fact]
    public async Task Stage_artwork_carries_sizes_textless_backdrops_and_the_logo_tone_on_home_and_detail_only()
    {
        await using var h = await BrowseHarness.StartAsync();
        var home0 = await h.JsonAsync(h.Adult, "home");
        var movie = Row(home0, "recent-movies")!["items"]!.AsArray().Select(i => i!.AsObject())
                                                         .First(i => i["artwork"]!["logo"] != null && i["artwork"]!["backdrop"] != null);
        var id = Id(movie);
        var extra = SyntheticCatalog.Key("extra-backdrop", id);
        await EditAsync(h, id, m =>
        {
            m.ArtworkMetaJson = new ArtworkMeta { Poster = new ArtworkSize(780, 1170), Backdrop = new ArtworkSize(3840, 2160), Logo = new ArtworkSize(499, 180), LogoTone = ArtworkTone.Light }.ToJson();
            m.BackdropsJson = ArtworkBackdrops.ToJson([new ArtworkBackdrop(m.BackdropKey!, 3840, 2160), new ArtworkBackdrop(extra, 1920, 1080)]);
        });
        var show = h.Catalog.OfType(CatalogItemType.Show).First(s => s.RatingRank == 0).Id;
        await EditAsync(h, show, s =>
        {
            s.ArtworkMetaJson = new ArtworkMeta { Poster = new ArtworkSize(600, 900), LogoTone = ArtworkTone.Dark }.ToJson();
            s.LogoKey = SyntheticCatalog.Key("logo", s.Id);
            s.BackdropsJson = ArtworkBackdrops.ToJson([new ArtworkBackdrop(SyntheticCatalog.Key("show-textless", s.Id), 2560, 1440)]);
        });
        var episode = (await EpisodesAsync(h, show))[0].Id;
        await h.MutateAsync(h.Adult, HttpMethod.Put, $"items/{episode}/state", new { positionSeconds = 60 });

        var response = await h.GetAsync(h.Adult, "home");
        var text = await response.Content.ReadAsStringAsync();
        var home = JsonNode.Parse(text)!.AsObject();
        PlayerArtworkTokens tokens;
        await using (var db = h.Db()) tokens = PlayerArtworkTokens.For(db);
        var art = Card(home, "recent-movies", id)["artwork"]!.AsObject();
        art["sizes"]!["poster"]!.AsObject().Select(p => (p.Key, p.Value!.GetValue<int>())).Should().Equal(("width", 780), ("height", 1170));
        art["sizes"]!["backdrop"]!["width"]!.GetValue<int>().Should().Be(3840);
        art["sizes"]!["logo"]!["width"]!.GetValue<int>().Should().Be(499, "the client never draws the logo wider than 499 px");
        art["sizes"]!["thumb"].Should().BeNull();
        art["backdropTextless"]!.GetValue<string>().Should().Be(art["backdrop"]!.GetValue<string>(), "the main backdrop is the textless one");
        art["backdrops"]!.AsArray().Select(b => b!["url"]!.GetValue<string>()).Should().Equal(art["backdrop"]!.GetValue<string>(), tokens.Url(extra));
        art["backdrops"]![1]!["width"]!.GetValue<int>().Should().Be(1920);
        art["logoTone"]!.GetValue<string>().Should().Be("light");
        text.Should().NotContain(extra, "URLs carry tokens, never content keys");

        var continueCard = Card(home, "continue", episode);
        continueCard["grandparent"]!["artwork"]!["backdrops"]![0]!["url"]!.GetValue<string>().Should().Be(tokens.Url(SyntheticCatalog.Key("show-textless", show)),
            "an episode's stage uses its show's textless backdrop");
        continueCard["grandparent"]!["artwork"]!["logoTone"]!.GetValue<string>().Should().Be("dark");
        continueCard["grandparent"]!["artwork"]!["sizes"]!["poster"]!["height"]!.GetValue<int>().Should().Be(900);

        // Grids: sizes yes, stage members no. Detail: the page's own title has them.
        var grid = await h.JsonAsync(h.Adult, "items?type=movie&take=200");
        var gridArt = grid["items"]!.AsArray().Single(i => Id(i) == id)!["artwork"]!.AsObject();
        gridArt["sizes"]!["logo"]!["height"]!.GetValue<int>().Should().Be(180);
        gridArt.Select(p => p.Key).Should().NotContain(["backdrops", "backdropTextless", "logoTone"]);
        var detail = await h.JsonAsync(h.Adult, $"items/{id}");
        detail["artwork"]!["backdrops"]!.AsArray().Should().HaveCount(2);
        detail["artwork"]!["logoTone"]!.GetValue<string>().Should().Be("light");
        foreach (var related in detail["related"]!.AsArray()) related!["artwork"]!.AsObject().ContainsKey("backdrops").Should().BeFalse();
    }

    /// <summary>
    ///     An episode's Continue card keeps its show's stage artwork (textless backdrops, logo
    ///     tone, sizes) when the show is <i>not</i> itself a card on the page — the ref facts (<c>ItemSummaries.LoadAsync</c>'s
    ///     ref extras) then are the only source; in the test above the show is also a card, whose facts mask the ref path. A
    ///     60-show catalog has shows beyond Home's rows.
    /// </summary>
    [Fact]
    public async Task An_episode_whose_show_is_not_a_card_keeps_the_shows_stage_artwork_on_its_continue_card()
    {
        await using var h = await BrowseHarness.StartAsync(new SyntheticCatalogSpec(Shows: 60));
        var home0 = await h.JsonAsync(h.Adult, "home");
        var onPage = Cards(home0).Select(c => Id(c.Card)).ToHashSet();
        var candidates = h.Catalog.OfType(CatalogItemType.Show).Where(s => s.RatingRank == 0 && !onPage.Contains(s.Id)).Select(s => s.Id).ToList();
        candidates.Should().NotBeEmpty("a 60-show catalog has shows that are not on the adult's Home");
        PlayerArtworkTokens tokens;
        await using (var db = h.Db()) tokens = PlayerArtworkTokens.For(db);
        var checkedShows = 0;
        foreach (var show in candidates)
        {
            var episodes = await EpisodesAsync(h, show);
            if (episodes.Count == 0) continue;
            await EditAsync(h, show, s =>
            {
                s.ArtworkMetaJson = new ArtworkMeta { Poster = new ArtworkSize(600, 900), LogoTone = ArtworkTone.Dark }.ToJson();
                s.LogoKey = SyntheticCatalog.Key("logo", s.Id);
                s.BackdropsJson = ArtworkBackdrops.ToJson([new ArtworkBackdrop(SyntheticCatalog.Key("show-textless", s.Id), 2560, 1440)]);
            });
            await h.MutateAsync(h.Adult, HttpMethod.Put, $"items/{episodes[0].Id}/state", new { positionSeconds = 60 });
            var home = await h.JsonAsync(h.Adult, "home");
            if (Cards(home).Any(c => Id(c.Card) == show)) continue;                // it became a card (a recently watched row): try the next
            var card = Card(home, "continue", episodes[0].Id);
            Id(card["grandparent"]).Should().Be(show);
            var art = card["grandparent"]!["artwork"]!.AsObject();
            art["logoTone"].Should().NotBeNull("the episode's stage uses its show's logo tone although the show is not a card");
            art["logoTone"]!.GetValue<string>().Should().Be("dark");
            art["backdrops"]!.AsArray().Should().ContainSingle();
            art["backdrops"]![0]!["url"]!.GetValue<string>().Should().Be(tokens.Url(SyntheticCatalog.Key("show-textless", show)),
                "an episode's stage uses its show's textless backdrop");
            art["sizes"]!["poster"]!["height"]!.GetValue<int>().Should().Be(900);
            Cards(home).Should().NotContain(c => Id(c.Card) == show, "the show is still not a card");
            checkedShows++;
            break;
        }
        checkedShows.Should().Be(1, "a show stayed off the page while one of its episodes is in Continue");
    }

    /******************************************************************
     *  Policy
     ******************************************************************/

    [Fact]
    public async Task A_restricted_profile_finds_no_restricted_title_anywhere_on_home()
    {
        await using var h = await BrowseHarness.StartAsync();
        var c = h.Catalog;
        var now = h.Accounts.Clock.GetUtcNow().UtcDateTime;

        // Rating-restricted: the kid has state on titles above its limits (from before the limit), and those titles are new.
        var hiddenMovies = c.OfType(CatalogItemType.Movie).Where(m => m.Available && m.RatingRank is 17 or 18).Take(3).Select(m => m.Id).ToList();
        var hiddenShow   = c.OfType(CatalogItemType.Show).First(s => s.RatingRank == 17).Id;
        var hiddenEp     = (await EpisodesAsync(h, hiddenShow))[0].Id;
        await using (var db = h.Db())
        {
            foreach (var id in hiddenMovies) (await db.CatalogItems.SingleAsync(i => i.Id == id)).AddedAt = now;
            db.UserItemStates.Add(new UserItemState { PlayerUserId = h.Kid.UserId, CatalogItemId = hiddenMovies[0], PositionSeconds = 900, LastPlayedAt = now, UpdatedAt = now });
            db.UserItemStates.Add(new UserItemState { PlayerUserId = h.Kid.UserId, CatalogItemId = hiddenMovies[1], InMyList = true, MyListAddedAt = now, UpdatedAt = now });
            db.UserItemStates.Add(new UserItemState { PlayerUserId = h.Kid.UserId, CatalogItemId = hiddenEp, PositionSeconds = 300, LastPlayedAt = now, UpdatedAt = now });
            db.UserItemStates.Add(new UserItemState { PlayerUserId = h.Kid.UserId, CatalogItemId = hiddenShow, LastPlayedAt = now, UpdatedAt = now });
            await db.SaveChangesAsync();
        }

        // Library-restricted: a Kids show gets a third season whose only episode lives in the main library alone, and a
        // movie in both libraries gets a second, default version kept only in the main library, with its own chapters.
        var kidsShow  = c.OfType(CatalogItemType.Show).First(s => s.Libraries.Contains(c.KidsLibraryId) && s.RatingRank == 0).Id;
        var kidsMovie = c.OfType(CatalogItemType.Movie).First(m => m.Available && m.Libraries.Contains(c.KidsLibraryId) && m.RatingRank == 0).Id;
        int hiddenEpisode;
        await using (var db = h.Db())
        {
            var show = await db.CatalogItems.SingleAsync(i => i.Id == kidsShow);
            var season = NewItem(CatalogItemType.Season, "Season 3", show, now, index: 3, parent: show.Id);
            db.CatalogItems.Add(season);
            await db.SaveChangesAsync();
            var episode = NewItem(CatalogItemType.Episode, "Hidden Episode Zed", show, now, index: 1, parent: season.Id, grandparent: show.Id, parentIndex: 3);
            db.CatalogItems.Add(episode);
            await db.SaveChangesAsync();
            var file = NewFile("/media/shows/hidden/S03E01.mkv", 2400, null);
            db.LibraryFiles.Add(file);
            await db.SaveChangesAsync();
            db.CatalogItemFiles.Add(new CatalogItemFile { CatalogItemId = episode.Id, LibraryFileId = file.Id });
            db.LibraryFileMembers.Add(new LibraryFileMember { LibraryId = c.MainLibraryId, LibraryFileId = file.Id });
            db.CatalogItemLibraries.AddRange(new CatalogItemLibrary { LibraryId = c.MainLibraryId, CatalogItemId = season.Id },
                                             new CatalogItemLibrary { LibraryId = c.MainLibraryId, CatalogItemId = episode.Id });
            episode.DefaultFileId = file.Id;
            episode.DurationSeconds = 2400;
            hiddenEpisode = episode.Id;

            var kidsFile = await db.LibraryFiles.SingleAsync(f => f.Id == c.FileOf[kidsMovie]);
            kidsFile.ChaptersJson = StoredJson.SerializeList(new[] { new StoredChapter(0, 60, "Kids Chapter") });
            var mainOnly = NewFile("/media/movies/main-only-cut.mkv", 7200, StoredJson.SerializeList(new[] { new StoredChapter(0, 60, "Hidden Chapter Yew") }));
            db.LibraryFiles.Add(mainOnly);
            await db.SaveChangesAsync();
            db.CatalogItemFiles.Add(new CatalogItemFile { CatalogItemId = kidsMovie, LibraryFileId = mainOnly.Id });
            db.LibraryFileMembers.Add(new LibraryFileMember { LibraryId = c.MainLibraryId, LibraryFileId = mainOnly.Id });
            (await db.CatalogItems.SingleAsync(i => i.Id == kidsMovie)).DefaultFileId = mainOnly.Id;
            await db.SaveChangesAsync();
        }
        Publish(h, kidsShow, kidsMovie, hiddenEpisode);
        await h.MutateAsync(h.Library, HttpMethod.Post, $"items/{kidsShow}/watched");
        await h.MutateAsync(h.Library, HttpMethod.Put, $"items/{kidsMovie}/state", new { positionSeconds = 600 });
        await h.MutateAsync(h.Adult, HttpMethod.Put, $"items/{kidsMovie}/state", new { positionSeconds = 600 });

        foreach (var (profile, policy, hiddenTexts) in new (BrowseHarness.Profile, PlayerViewerPolicy, string[])[]
                 {
                     (h.Kid, TestPolicies.Kid, hiddenMovies.Select(id => $"\"Movie {c.Items.IndexOf(c[id]):D5}\"").ToArray()),
                     (h.Library, TestPolicies.KidsLibrary(c.KidsLibraryId), ["Hidden Episode Zed", "Hidden Chapter Yew"]),
                 })
        {
            var response = await h.GetAsync(profile, "home?tz=UTC");
            var text = await response.Content.ReadAsStringAsync();
            response.StatusCode.Should().Be(HttpStatusCode.OK, text);
            var home = JsonNode.Parse(text)!.AsObject();
            foreach (var hidden in hiddenTexts) text.Should().NotContain(hidden);

            // Every item id anywhere in the body (cards, refs, next episodes, play targets, anchors) is visible to the profile.
            var ids = new HashSet<int>();
            var people = new List<(int Holder, int Person)>();
            void Walk(JsonNode? node, int? holder)
            {
                switch (node)
                {
                    case JsonObject obj:
                        // A card's cast belongs to its own title (an episode's: its show's).
                        var self = obj["type"]?.GetValue<string>() == "episode" ? obj["grandparent"]?["id"]?.GetValue<int>()
                                 : obj["id"] is JsonValue idValue && idValue.TryGetValue<int>(out var own) ? own : null;
                        foreach (var (key, value) in obj)
                        {
                            if (key is "id" or "itemId" or "anchorItemId" && value is JsonValue v && v.TryGetValue<int>(out var number)) ids.Add(number);
                            if (key == "castPreview" && self is { } holderId)
                                foreach (var person in value!.AsArray()) people.Add((holderId, person!["personId"]!.GetValue<int>()));
                        }
                        foreach (var (key, value) in obj)
                            if (key != "castPreview") Walk(value, self);
                        break;
                    case JsonArray array:
                        foreach (var item in array) Walk(item, holder);
                        break;
                }
            }
            Walk(home, null);
            await using (var db = h.Db())
            {
                var visible = await PlayerPolicy.VisibleIdsAsync(db, policy, ids, default);
                ids.Except(visible).Should().BeEmpty("nothing on Home names a title the profile may not see");
            }
            people.Should().OnlyContain(p => c.PeopleOf[p.Holder].Contains(p.Person), "cast comes from the card's own (visible) title");
            Cards(home).Should().OnlyContain(card => card.Card["reason"] == null || card.Card["reason"]!["kind"] != null);
        }

        // The library profile: the Kids show counts only what the profile may see (two seasons, nothing left, nothing next)
        // while the adult sees the third season and its episode; the movie resumes the Kids version's chapters.
        var library = await h.JsonAsync(h.Library, "home");
        var kidsCard = Cards(library).First(card => Id(card.Card) == kidsShow).Card;
        kidsCard["seasonCount"]!.GetValue<int>().Should().Be(2);
        kidsCard["remainingSeconds"]!.GetValue<double>().Should().Be(0);
        kidsCard["nextEpisode"].Should().BeNull();
        kidsCard["playTarget"]!["itemId"]!.GetValue<int>().Should().NotBe(hiddenEpisode);
        Card(library, "continue", kidsMovie)["chapters"]!.AsArray().Select(ch => ch!["title"]!.GetValue<string>()).Should().Equal("Kids Chapter");

        var adult = await h.JsonAsync(h.Adult, "home");
        var adultCard = Cards(adult).First(card => Id(card.Card) == kidsShow).Card;
        adultCard["seasonCount"]!.GetValue<int>().Should().Be(3);
        adultCard["remainingSeconds"].Should().BeNull("the adult has not started the show");
        await h.MutateAsync(h.Adult, HttpMethod.Post, $"items/{(await EpisodesAsync(h, kidsShow))[0].Id}/watched");
        adult = await h.JsonAsync(h.Adult, "home");
        Cards(adult).First(card => Id(card.Card) == kidsShow).Card["remainingSeconds"]!.GetValue<double>().Should().Be(6 * 2400,
            "the adult counts the third season's episode too");
        Card(adult, "continue", kidsMovie)["chapters"]!.AsArray().Select(ch => ch!["title"]!.GetValue<string>()).Should().Equal(["Hidden Chapter Yew"],
            "the adult resumes the default version");
    }

    private static CatalogItem NewItem(CatalogItemType type, string title, CatalogItem show, DateTime now, int index, int parent, int? grandparent = null,
                                       int? parentIndex = null)
        => new()
        {
            Type = type, Title = title, SortTitle = title.ToLowerInvariant(), NormalizedTitle = title.ToLowerInvariant(), Index = index, ParentId = parent,
            GrandparentId = grandparent, ParentIndex = parentIndex, RatingSystem = show.RatingSystem, RatingRank = show.RatingRank,
            ContentRating = show.ContentRating, MatchState = MatchState.Matched, IsAvailable = true, LeafCount = 1, AddedAt = now, UpdatedAt = now,
            LastLeafAddedAt = now,
        };

    private static LibraryFile NewFile(string path, double duration, string? chapters)
        => new()
        {
            Path = path, PathKey = path, Directory = Path.GetDirectoryName(path)!, FileName = Path.GetFileName(path), Size = 1000, Kind = LibraryFileKind.Video,
            HdrFormat = HdrFormat.None, AddedAt = DateTime.UtcNow, DurationSeconds = duration, Container = "matroska", Width = 1920, Height = 1080,
            ChaptersJson = chapters,
        };
}
