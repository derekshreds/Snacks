using System.Net;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SkiaSharp;
using Snacks.MediaServer.Accounts;
using Snacks.MediaServer.Data;
using Snacks.Tests.MediaServer.Catalog;
using Xunit;

namespace Snacks.Tests.MediaServer.Browse;

/// <summary>
///     The viewing policy on every browse/state/stream route: restricted or missing content is <c>404</c>
///     (never 403; <c>mergedInto</c> only for visible targets), and lists, totals, facets, letters, search, related, people,
///     next-up, featured, library counts and history contain only what the profile may see.
/// </summary>
[Collection("EnvConfigOverrides")]
public sealed class BrowsePolicyTests
{
    private static bool KidSees(SyntheticItem item) => PlayerPolicy.AllowsRating(TestPolicies.Kid, item.Type, item.RatingRank);

    private static IEnumerable<int> Ids(JsonNode? array) => array!.AsArray().Select(i => i!["id"]!.GetValue<int>());

    [Fact]
    public async Task Restricted_items_answer_not_found_on_every_route()
    {
        await using var h = await BrowseHarness.StartAsync();
        var c = h.Catalog;
        var rMovie = c.OfType(CatalogItemType.Movie).First(m => m.RatingRank == 17 && m.Available).Id;
        var maShow = c.OfType(CatalogItemType.Show).First(s => s.RatingRank == 17).Id;
        var maEp   = c.OfType(CatalogItemType.Episode).First(e => e.GrandparentId == maShow).Id;
        var track  = c.OfType(CatalogItemType.Track).First().Id;

        async Task ExpectNotFound(BrowseHarness.Profile profile, HttpMethod method, string path, object? body = null)
        {
            var response = await h.SendAsync(profile, method, path, body);
            var text = await response.Content.ReadAsStringAsync();
            response.StatusCode.Should().Be(HttpStatusCode.NotFound, $"{method} {path}: {text}");
            text.Should().Contain("\"not_found\"").And.NotContain("mergedInto");
        }

        foreach (var id in new[] { rMovie, maShow, maEp })
        {
            await ExpectNotFound(h.Kid, HttpMethod.Get, $"items/{id}");
            await ExpectNotFound(h.Kid, HttpMethod.Get, $"items/{id}/children");
            await ExpectNotFound(h.Kid, HttpMethod.Get, $"items/{id}/related");
            await ExpectNotFound(h.Kid, HttpMethod.Put, $"items/{id}/state", new { inMyList = true });
            await ExpectNotFound(h.Kid, HttpMethod.Post, $"items/{id}/watched");
            await ExpectNotFound(h.Kid, HttpMethod.Delete, $"items/{id}/watched");
            await ExpectNotFound(h.Kid, HttpMethod.Delete, $"me/continue/{id}");
            await ExpectNotFound(h.Kid, HttpMethod.Get, $"items/{id}/stream");
        }
        // The library profile sees only the Kids library: no music at all.
        await ExpectNotFound(h.Library, HttpMethod.Get, $"items/{track}");
        await ExpectNotFound(h.Library, HttpMethod.Post, $"items/{track}/played", new { secondsPlayed = 300 });
        await ExpectNotFound(h.Library, HttpMethod.Get, $"items/{track}/stream");
        await ExpectNotFound(h.Library, HttpMethod.Get, "items?libraryId=" + c.MusicLibraryId);
        await ExpectNotFound(h.Kid, HttpMethod.Get, "items/999999");

        // Nothing restricted is written for the profile that may not see it.
        await using var db = h.Db();
        (await db.UserItemStates.CountAsync(s => s.PlayerUserId == h.Kid.UserId || s.PlayerUserId == h.Library.UserId)).Should().Be(0);
        (await h.GetAsync(h.Adult, $"items/{rMovie}")).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Aliases_reveal_only_visible_merge_targets()
    {
        await using var h = await BrowseHarness.StartAsync();
        var c = h.Catalog;
        var gMovie = c.OfType(CatalogItemType.Movie).First(m => m.RatingRank == 0 && m.Available).Id;
        var rMovie = c.OfType(CatalogItemType.Movie).First(m => m.RatingRank == 17 && m.Available).Id;
        await using (var db = h.Db())
        {
            db.CatalogItemAliases.AddRange(new CatalogItemAlias { OldId = 900_001, NewId = gMovie }, new CatalogItemAlias { OldId = 900_002, NewId = rMovie });
            await db.SaveChangesAsync();
        }

        var visible = await h.GetAsync(h.Kid, "items/900001");
        visible.StatusCode.Should().Be(HttpStatusCode.NotFound);
        var body = JsonNode.Parse(await visible.Content.ReadAsStringAsync())!;
        body["error"]!.GetValue<string>().Should().Be("not_found");
        body["mergedInto"]!.GetValue<int>().Should().Be(gMovie);

        var hidden = await h.GetAsync(h.Kid, "items/900002");
        hidden.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await hidden.Content.ReadAsStringAsync()).Should().NotContain("mergedInto");
        var forAdult = JsonNode.Parse(await (await h.GetAsync(h.Adult, "items/900002")).Content.ReadAsStringAsync())!;
        forAdult["mergedInto"]!.GetValue<int>().Should().Be(rMovie);

        var state = await h.SendAsync(h.Kid, HttpMethod.Put, "items/900001/state", new { inMyList = true });
        JsonNode.Parse(await state.Content.ReadAsStringAsync())!["mergedInto"]!.GetValue<int>().Should().Be(gMovie, "state routes point at the merge target too");
    }

    [Fact]
    public async Task Lists_counts_facets_letters_and_search_contain_only_visible_items()
    {
        await using var h = await BrowseHarness.StartAsync();
        var c = h.Catalog;
        var kidMovies = c.OfType(CatalogItemType.Movie).Where(KidSees).Select(m => m.Id).ToHashSet();
        kidMovies.Should().NotBeEmpty();

        var page = await h.JsonAsync(h.Kid, "items?type=movie&take=200");
        page["total"]!.GetValue<int>().Should().Be(kidMovies.Count);
        Ids(page["items"]).Should().BeSubsetOf(kidMovies);
        page["facets"]!["contentRatings"]!.AsArray().Select(r => r!["rating"]!.GetValue<string>()).Should().BeSubsetOf(["G", "PG"]);
        page["facets"]!["genres"]!.AsArray().Sum(g => g!["count"]!.GetValue<int>())
            .Should().Be(kidMovies.Sum(id => c.GenresOf[id].Count), "genre facet counts only visible movies");
        page["facets"]!["decades"]!.AsArray().Sum(d => d!["count"]!.GetValue<int>()).Should().Be(kidMovies.Count(id => c.Years[id] != null));

        var index = await h.JsonAsync(h.Kid, "items/index?type=movie");
        index["letters"]!.AsArray().Sum(l => l!["count"]!.GetValue<int>()).Should().Be(kidMovies.Count);

        var search = await h.JsonAsync(h.Kid, "search?q=movie&types=movie&take=50");
        Ids(search["groups"]![0]!["items"]).Should().BeSubsetOf(kidMovies).And.HaveCount(Math.Min(50, kidMovies.Count));

        var visibleMovie = kidMovies.First(id => c[id].Available);
        Ids((await h.JsonAsync(h.Kid, $"items/{visibleMovie}/related"))["items"]).Should().BeSubsetOf(kidMovies);
        Ids((await h.JsonAsync(h.Kid, $"items/{visibleMovie}"))["related"]).Should().BeSubsetOf(kidMovies);

        var home = await h.JsonAsync(h.Kid, "home");
        var kidVisible = c.Items.Where(KidSees).Select(i => i.Id).ToHashSet();
        Ids(home["featured"]).Should().BeSubsetOf(kidVisible);
        foreach (var row in home["rows"]!.AsArray()) Ids(row!["items"]).Should().BeSubsetOf(kidVisible, row["id"]!.GetValue<string>());

        // A person credited on visible and hidden titles lists only the visible ones; one with only hidden titles is 404.
        var shared = c.PeopleOf.Where(p => c[p.Key].Type == CatalogItemType.Movie).SelectMany(p => p.Value.Select(person => (person, item: p.Key)))
                      .GroupBy(x => x.person).First(g => g.Any(x => kidMovies.Contains(x.item)) && g.Any(x => !kidMovies.Contains(x.item)
                                                                                                         && c[x.item].Type == CatalogItemType.Movie));
        Ids((await h.JsonAsync(h.Kid, $"people/{shared.Key}"))["items"]).Should().BeSubsetOf(kidVisible);
        var hiddenOnly = c.PeopleOf.SelectMany(p => p.Value.Select(person => (person, item: p.Key))).GroupBy(x => x.person)
                          .First(g => g.All(x => !KidSees(c[x.item])));
        (await h.GetAsync(h.Kid, $"people/{hiddenOnly.Key}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Library_access_limits_libraries_counts_filters_and_next_up()
    {
        await using var h = await BrowseHarness.StartAsync();
        var c = h.Catalog;
        var libraries = await h.JsonAsync(h.Library, "libraries");
        libraries["items"]!.AsArray().Select(l => l!["id"]!.GetValue<int>()).Should().Equal(c.KidsLibraryId);
        var kids = libraries["items"]![0]!["itemCounts"]!;
        kids["movie"]!.GetValue<int>().Should().Be(c.OfType(CatalogItemType.Movie).Count(m => m.Libraries.Contains(c.KidsLibraryId)));
        kids["show"]!.GetValue<int>().Should().Be(c.OfType(CatalogItemType.Show).Count(s => s.Libraries.Contains(c.KidsLibraryId)));
        (await h.GetAsync(h.Library, "items?libraryId=" + c.MainLibraryId)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await h.JsonAsync(h.Library, "items?type=movie&libraryId=" + c.KidsLibraryId))["total"]!.GetValue<int>().Should().Be(kids["movie"]!.GetValue<int>());

        // Adult library counts follow the rating policy for the kid profile.
        var kidLibraries = await h.JsonAsync(h.Kid, "libraries");
        var main = kidLibraries["items"]!.AsArray().First(l => l!["id"]!.GetValue<int>() == c.MainLibraryId)!;
        main["itemCounts"]!["movie"]!.GetValue<int>().Should().Be(c.OfType(CatalogItemType.Movie).Count(m => m.Available && KidSees(m)));

        // An episode outside the profile's libraries is skipped by NextUp (and by the show's counts).
        var show     = c.OfType(CatalogItemType.Show).First(s => s.Libraries.Contains(c.KidsLibraryId));
        var episodes = c.OfType(CatalogItemType.Episode).Where(e => e.GrandparentId == show.Id).ToList();
        await using (var db = h.Db())
            await db.CatalogItemLibraries.Where(m => m.CatalogItemId == episodes[1].Id && m.LibraryId == c.KidsLibraryId).ExecuteDeleteAsync();
        await h.MutateAsync(h.Library, HttpMethod.Put, $"items/{episodes[0].Id}/state", new { completed = true });
        var detail = await h.JsonAsync(h.Library, $"items/{show.Id}");
        detail["nextEpisode"]!["id"]!.GetValue<int>().Should().Be(episodes[2].Id, "episode 2 is in a library this profile cannot see");
        detail["userState"]!["leafCount"]!.GetValue<int>().Should().Be(episodes.Count - 1);
        (await h.GetAsync(h.Library, $"items/{episodes[1].Id}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task History_omits_titles_that_became_hidden()
    {
        await using var h = await BrowseHarness.StartAsync();
        var c = h.Catalog;
        var gMovie = c.OfType(CatalogItemType.Movie).First(m => m.RatingRank == 0 && m.Available).Id;
        var rMovie = c.OfType(CatalogItemType.Movie).First(m => m.RatingRank == 17 && m.Available).Id;
        await using (var db = h.Db())
        {
            var now = DateTime.UtcNow;
            foreach (var (item, hours) in new[] { (gMovie, 3), (rMovie, 2), (gMovie, 1) })
                db.PlaybackHistory.Add(new PlaybackHistory
                {
                    PlayerUserId = h.Kid.UserId, CatalogItemId = item, TitleSnapshot = "Synthetic", StartedAt = now.AddHours(-hours),
                    EndedAt = now.AddHours(-hours).AddMinutes(30), StartPosition = 0, EndPosition = 1800, Completed = hours == 1, PlayMethod = PlayMethod.DirectStream,
                });
            await db.SaveChangesAsync();
        }
        var history = await h.JsonAsync(h.Kid, "me/history");
        history["total"]!.GetValue<int>().Should().Be(2);
        var entries = history["items"]!.AsArray();
        entries.Select(e => e!["item"]!["id"]!.GetValue<int>()).Should().Equal(gMovie, gMovie);
        entries[0]!.AsObject().Select(p => p.Key).Should().BeEquivalentTo("item", "startedAt", "endedAt", "completed");
        entries[0]!["completed"]!.GetValue<bool>().Should().BeTrue("newest first");
        (await h.JsonAsync(h.Kid, "me/history?skip=1&take=1"))["items"]!.AsArray().Should().ContainSingle();
        (await h.GetAsync(h.Kid, "me/history?take=x")).StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Titles_no_library_holds_leave_browse_search_index_and_facets_but_stay_in_the_profiles_own_rows()
    {
        await using var h = await BrowseHarness.StartAsync();
        var movies  = h.Catalog.OfType(CatalogItemType.Movie).Where(m => m.Available && m.Libraries.Length == 1).Take(2).ToList();
        var deleted = movies[0].Id;
        var offline = movies[1].Id;
        await h.MutateAsync(h.Adult, HttpMethod.Put, $"items/{deleted}/state", new { positionSeconds = 600, inMyList = true });
        string title;
        await using (var db = h.Db())
        {
            title = await db.CatalogItems.Where(i => i.Id == deleted).Select(i => i.Title).SingleAsync();
            db.PlaybackHistory.Add(new PlaybackHistory
            {
                PlayerUserId = h.Adult.UserId, CatalogItemId = deleted, TitleSnapshot = title, StartedAt = DateTime.UtcNow.AddMinutes(-20),
                EndedAt = DateTime.UtcNow, EndPosition = 600, PlayMethod = PlayMethod.DirectPlay,
            });
            await db.SaveChangesAsync();
        }
        var before = await h.JsonAsync(h.Adult, "items?type=movie&take=200");
        var beforeIndex = (await h.JsonAsync(h.Adult, "items/index?type=movie"))["letters"]!.AsArray().Sum(l => l!["count"]!.GetValue<int>());
        Ids(before["items"]).Should().Contain([deleted, offline]);

        // The first title's library is deleted (its file keeps no membership: what a library delete leaves); the second's share
        // went offline (its membership stays): both are unavailable.
        await using (var db = h.Db())
        {
            var file = h.Catalog.FileOf[deleted];
            await db.LibraryFileMembers.Where(m => m.LibraryFileId == file).ExecuteDeleteAsync();
            await db.CatalogItemLibraries.Where(l => l.CatalogItemId == deleted || l.CatalogItemId == offline).ExecuteDeleteAsync();
            await db.CatalogItems.Where(i => i.Id == deleted || i.Id == offline).ExecuteUpdateAsync(u => u.SetProperty(i => i.IsAvailable, false));
        }

        var after = await h.JsonAsync(h.Adult, "items?type=movie&take=200");
        Ids(after["items"]).Should().NotContain(deleted, "no library holds it any more").And.Contain(offline, "an offline share's title stays, greyed");
        after["total"]!.GetValue<int>().Should().Be(before["total"]!.GetValue<int>() - 1);
        after["facets"]!["decades"]!.AsArray().Sum(d => d!["count"]!.GetValue<int>())
            .Should().Be(before["facets"]!["decades"]!.AsArray().Sum(d => d!["count"]!.GetValue<int>()) - (h.Catalog.Years[deleted] != null ? 1 : 0));
        (await h.JsonAsync(h.Adult, "items/index?type=movie"))["letters"]!.AsArray().Sum(l => l!["count"]!.GetValue<int>()).Should().Be(beforeIndex - 1);
        var search = await h.JsonAsync(h.Adult, "search?q=" + Uri.EscapeDataString(title) + "&types=movie&take=50");
        Ids(search["groups"]![0]!["items"]).Should().NotContain(deleted);

        // The profile's own rows keep it: Continue watching, My List (also the /items page the player's My List reads), History.
        var continueRow = (await h.JsonAsync(h.Adult, "home"))["rows"]!.AsArray().First(r => r!["id"]!.GetValue<string>() == "continue")!;
        Ids(continueRow["items"]).Should().Contain(deleted);
        Ids((await h.JsonAsync(h.Adult, "items?inMyList=true&type=movie,show&sort=listAdded&order=desc"))["items"]).Should().Contain(deleted);
        (await h.JsonAsync(h.Adult, "me/history")).ToJsonString().Should().Contain($"\"id\":{deleted}");
        (await h.JsonAsync(h.Adult, $"items/{deleted}"))["available"]!.GetValue<bool>().Should().BeFalse("its detail still answers, greyed");
    }

    [Fact]
    public async Task Artist_browse_counts_album_owners_while_search_and_appears_on_keep_guest_credits()
    {
        await using var h = await BrowseHarness.StartAsync();
        var album = h.Catalog.OfType(CatalogItemType.Album).First();
        var track = h.Catalog.OfType(CatalogItemType.Track).First(t => t.ParentId == album.Id);
        var owners = h.Catalog.OfType(CatalogItemType.Album).Select(a => a.ParentId!.Value).Distinct().ToArray();
        var music = h.Catalog.MusicLibraryId;
        int guest;
        await using (var db = h.Db())
        {
            var singer = new CatalogItem { Type = CatalogItemType.Artist, Title = "Guest Singer", SortTitle = "guest singer", NormalizedTitle = "guest singer" };
            db.CatalogItems.Add(singer);
            await db.SaveChangesAsync();
            guest = singer.Id;
            db.TrackArtists.Add(new TrackArtist { TrackId = track.Id, ArtistId = guest });
            await db.SaveChangesAsync();
            // Credit-only artists have no album memberships of their own.
            var allowed = TestPolicies.Principal(1, TestPolicies.KidsLibrary(music));
            (await PlayerPolicy.Items(db, allowed).AnyAsync(i => i.Id == guest)).Should().BeTrue();
            (await PlayerPolicy.Items(db, TestPolicies.Principal(1, TestPolicies.KidsLibrary(h.Catalog.KidsLibraryId)))
                .AnyAsync(i => i.Id == guest)).Should().BeFalse();
        }

        var page = await h.JsonAsync(h.Adult, "items?type=artist&take=100");
        Ids(page["items"]).Should().BeEquivalentTo(owners);
        page["total"]!.GetValue<int>().Should().Be(owners.Length);
        var index = await h.JsonAsync(h.Adult, "items/index?type=artist");
        index["letters"]!.AsArray().Sum(l => l!["count"]!.GetValue<int>()).Should().Be(owners.Length);
        var libraries = await h.JsonAsync(h.Adult, "libraries");
        var library = libraries["items"]!.AsArray().Single(l => l!["id"]!.GetValue<int>() == music);
        library!["itemCounts"]!["artist"]!.GetValue<int>().Should().Be(owners.Length);

        var search = await h.JsonAsync(h.Adult, "search?q=Guest%20Singer&types=artist");
        Ids(search["groups"]![0]!["items"]).Should().Contain(guest);
        search["groups"]![0]!["items"]![0]!["available"]!.GetValue<bool>().Should().BeTrue("the guest's song can be queued from search");
        var detail = await h.JsonAsync(h.Adult, $"items/{guest}");
        Ids(detail["albums"]).Should().BeEmpty();
        Ids(detail["appearsOn"]).Should().Equal(album.Id);
        Ids(detail["topTracks"]).Should().Equal(track.Id);
        (await h.GetAsync(h.Library, $"items/{guest}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Shows_seasons_albums_artists_and_guest_artists_follow_the_libraries_of_their_files()
    {
        // The season/album and show/artist walks of InSomeLibrary each need a test (turning either off must fail one), and a guest
        // artist known only from a track credit must stay searchable.
        await using var h = await BrowseHarness.StartAsync();
        var show   = h.Catalog.OfType(CatalogItemType.Show).First(s => s.Id != h.Catalog.LongShowId).Id;
        var season = h.Catalog.OfType(CatalogItemType.Season).First(s => s.ParentId == show).Id;
        var artist = h.Catalog.OfType(CatalogItemType.Artist).First().Id;
        var album  = h.Catalog.OfType(CatalogItemType.Album).First(a => a.ParentId == artist).Id;
        var track  = h.Catalog.OfType(CatalogItemType.Track).First(t => t.ParentId == album).Id;
        int guest;
        await using (var db = h.Db())
        {
            var item = new CatalogItem { Type = CatalogItemType.Artist, Title = "Synthetic Guest", SortTitle = "Synthetic Guest", NormalizedTitle = "synthetic guest", IsAvailable = true };
            db.CatalogItems.Add(item);
            await db.SaveChangesAsync();
            guest = item.Id;
            db.TrackArtists.Add(new TrackArtist { TrackId = track, ArtistId = guest });
            db.CatalogItemLibraries.Add(new CatalogItemLibrary { CatalogItemId = guest, LibraryId = h.Catalog.MusicLibraryId });
            await db.SaveChangesAsync();
            // An offline share: each of them unavailable, every file still a member of its library.
            int[] offline = [show, season, artist, album, guest];
            await db.CatalogItems.Where(i => offline.Contains(i.Id)).ExecuteUpdateAsync(u => u.SetProperty(i => i.IsAvailable, false));
        }
        int[] all = [show, season, artist, album, guest];
        async Task<List<int>> Kept()
        {
            await using var db = h.Db();
            return await db.CatalogItems.Where(PlayerPolicy.InSomeLibrary(db)).Where(i => all.Contains(i.Id)).Select(i => i.Id).ToListAsync();
        }
        (await Kept()).Should().BeEquivalentTo(all, "an offline share keeps them: the show and season through their episodes, the album and artist through their tracks, the guest through its credit");
        var artists = Ids((await h.JsonAsync(h.Adult, "items?type=artist"))["items"]);
        artists.Should().Contain(artist).And.NotContain(guest, "an offline album still belongs to its album artist");
        var search = await h.JsonAsync(h.Adult, "search?q=" + Uri.EscapeDataString("Synthetic Guest") + "&types=artist&take=10");
        Ids(search["groups"]![0]!["items"]).Should().Contain(guest, "a guest artist whose tracks are in a library is found");

        // Their files' libraries go (a library delete leaves no file membership): every one of them leaves.
        await using (var db = h.Db())
        {
            var files = h.Catalog.OfType(CatalogItemType.Episode).Where(e => e.GrandparentId == show)
                         .Concat(h.Catalog.OfType(CatalogItemType.Track).Where(t => t.GrandparentId == artist))
                         .Select(i => h.Catalog.FileOf[i.Id]).ToList();
            await db.LibraryFileMembers.Where(m => files.Contains(m.LibraryFileId)).ExecuteDeleteAsync();
        }
        (await Kept()).Should().BeEmpty("no library holds a file of theirs any more");
    }
}
