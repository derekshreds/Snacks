using System.Net;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Snacks.MediaServer.Data;
using Snacks.MediaServer.Events;
using Xunit;

namespace Snacks.Tests.MediaServer.Browse;

/// <summary>
///     User-state mutations: StateChange contents, completion, container watched over visible leaves
///     only, truncation at 200, nextEpisode, Continue watching (90 days, hidden until the next play), played thresholds and
///     history, and the <c>userState.changed</c> publication.
/// </summary>
[Collection("EnvConfigOverrides")]
public sealed class UserStateTests
{
    private static Dictionary<int, JsonObject> Changed(JsonObject change)
        => change["changed"]!.AsArray().ToDictionary(c => c!["id"]!.GetValue<int>(), c => c!["userState"]!.AsObject());

    [Fact]
    public async Task Positions_completion_and_my_list_answer_a_state_change_with_ancestors()
    {
        await using var h = await BrowseHarness.StartAsync();
        var c = h.Catalog;
        var episode = c.OfType(CatalogItemType.Episode).First(e => e.RatingRank == 0);
        var events  = new List<UserStateChange>();
        h.Services.GetRequiredService<UserStateNotifier>().Changed += events.Add;

        var change = await h.MutateAsync(h.Adult, HttpMethod.Put, $"items/{episode.Id}/state", new { positionSeconds = 600 });
        change.Select(p => p.Key).Should().BeEquivalentTo("changed", "truncated", "nextEpisode");
        var states = Changed(change);
        states.Keys.Should().Equal(episode.Id, episode.ParentId!.Value, episode.GrandparentId!.Value);
        states[episode.Id]["positionSeconds"]!.GetValue<double>().Should().Be(600);
        states[episode.Id]["lastPlayedAt"].Should().NotBeNull();
        states[episode.GrandparentId!.Value]["lastPlayedAt"]!.GetValue<string>().Should().Be(states[episode.Id]["lastPlayedAt"]!.GetValue<string>(),
            "a play stamps the show");
        change["nextEpisode"]!["id"]!.GetValue<int>().Should().Be(episode.Id, "the in-progress episode is next up");
        change["truncated"]!.GetValue<bool>().Should().BeFalse();
        events.Should().ContainSingle().Which.UserId.Should().Be(h.Adult.UserId);

        // ≥ 90 % completes: position reset, a play counted, next episode moves on.
        var done = Changed(await h.MutateAsync(h.Adult, HttpMethod.Put, $"items/{episode.Id}/state", new { positionSeconds = 2200 }));
        done[episode.Id]["completed"]!.GetValue<bool>().Should().BeTrue();
        done[episode.Id]["positionSeconds"]!.GetValue<double>().Should().Be(0);
        done[episode.Id]["playCount"]!.GetValue<int>().Should().Be(1);
        done[episode.GrandparentId!.Value]["watchedLeafCount"]!.GetValue<int>().Should().Be(1);

        // completed:false resets; inMyList works on any type; position on a container is refused.
        var unwatched = Changed(await h.MutateAsync(h.Adult, HttpMethod.Put, $"items/{episode.Id}/state", new { completed = false }));
        unwatched[episode.Id]["completed"]!.GetValue<bool>().Should().BeFalse();
        unwatched[episode.Id]["playCount"]!.GetValue<int>().Should().Be(0);
        var listed = Changed(await h.MutateAsync(h.Adult, HttpMethod.Put, $"items/{episode.GrandparentId}/state", new { inMyList = true }));
        listed[episode.GrandparentId!.Value]["inMyList"]!.GetValue<bool>().Should().BeTrue();
        (await h.JsonAsync(h.Adult, "items?inMyList=true&type=movie,show&sort=listAdded&order=desc"))["items"]!.AsArray()
            .Select(i => i!["id"]!.GetValue<int>()).Should().Equal(episode.GrandparentId!.Value);

        foreach (var (path, body) in new (string, object?)[]
                 {
                     ($"items/{episode.GrandparentId}/state", new { positionSeconds = 10 }), ($"items/{episode.Id}/state", new { positionSeconds = -1 }),
                     ($"items/{episode.Id}/state", new { completed = "yes" }), ($"items/{episode.Id}/state", new { }),
                     ($"items/{c.OfType(CatalogItemType.Track).First().Id}/state", new { completed = true }),
                 })
        {
            var response = await h.SendAsync(h.Adult, HttpMethod.Put, path, body);
            response.StatusCode.Should().Be(HttpStatusCode.BadRequest, $"{path} {body}");
        }

        var bodiless = await h.SendAsync(h.Adult, HttpMethod.Put, $"items/{episode.Id}/state");
        bodiless.StatusCode.Should().Be(HttpStatusCode.UnsupportedMediaType, "a state change needs a JSON body");
        (await bodiless.Content.ReadAsStringAsync()).Should().Contain("\"unsupported_media_type\"");

        await using var db = h.Db();
        (await db.UserItemStates.CountAsync(s => s.PlayerUserId == h.Adult.UserId)).Should().Be(3, "rows are never deleted by state operations");
    }

    [Fact]
    public async Task Container_watched_touches_only_visible_leaves_and_reports_next_episode()
    {
        await using var h = await BrowseHarness.StartAsync();
        var c = h.Catalog;
        var show     = c.OfType(CatalogItemType.Show).First(s => s.Libraries.Contains(c.KidsLibraryId));
        var episodes = c.OfType(CatalogItemType.Episode).Where(e => e.GrandparentId == show.Id).ToList();
        await using (var db = h.Db())
            await db.CatalogItemLibraries.Where(m => m.CatalogItemId == episodes[3].Id && m.LibraryId == c.KidsLibraryId).ExecuteDeleteAsync();

        var season1 = episodes[0].ParentId!.Value;
        var change  = await h.MutateAsync(h.Library, HttpMethod.Post, $"items/{season1}/watched");
        var states  = Changed(change);
        states.Keys.Should().Contain([season1, show.Id]);
        states[season1]["completed"]!.GetValue<bool>().Should().BeTrue();
        change["nextEpisode"]!["id"]!.GetValue<int>().Should().Be(episodes[4].Id, "season 2's first visible episode follows (episode 4 is hidden)");

        var all = await h.MutateAsync(h.Library, HttpMethod.Post, $"items/{show.Id}/watched");
        Changed(all).Keys.Should().NotContain(episodes[3].Id);
        all["nextEpisode"].Should().BeNull("caught up");
        await using (var db = h.Db())
        {
            (await db.UserItemStates.AnyAsync(s => s.PlayerUserId == h.Library.UserId && s.CatalogItemId == episodes[3].Id)).Should().BeFalse(
                "the hidden episode is never written");
            (await db.UserItemStates.CountAsync(s => s.PlayerUserId == h.Library.UserId && s.Completed)).Should().Be(episodes.Count - 1);
        }

        var cleared = Changed(await h.MutateAsync(h.Library, HttpMethod.Delete, $"items/{show.Id}/watched"));
        cleared[show.Id]["watchedLeafCount"]!.GetValue<int>().Should().Be(0);
        (await h.SendAsync(h.Library, HttpMethod.Post, $"items/{c.OfType(CatalogItemType.Album).First().Id}/watched")).StatusCode
            .Should().Be(HttpStatusCode.NotFound, "music is outside this profile's libraries");
        (await h.SendAsync(h.Adult, HttpMethod.Post, $"items/{c.OfType(CatalogItemType.Album).First().Id}/watched")).StatusCode
            .Should().Be(HttpStatusCode.BadRequest, "music counts plays instead");
    }

    [Fact]
    public async Task Large_containers_truncate_the_change_list_at_200()
    {
        await using var h = await BrowseHarness.StartAsync(new SyntheticCatalogSpec(Movies: 2, Shows: 1, SeasonsPerShow: 5, EpisodesPerSeason: 50, Albums: 1, TracksPerAlbum: 1));
        var show   = h.Catalog.OfType(CatalogItemType.Show).Single().Id;
        var change = await h.MutateAsync(h.Adult, HttpMethod.Post, $"items/{show}/watched");
        change["truncated"]!.GetValue<bool>().Should().BeTrue();
        change["changed"]!.AsArray().Should().HaveCount(200);
        change["changed"]![0]!["id"]!.GetValue<int>().Should().Be(show, "the touched item comes first");
        Changed(change)[show]["watchedLeafCount"]!.GetValue<int>().Should().Be(250);
    }

    [Fact]
    public async Task Continue_watching_merges_movies_and_shows_hides_until_the_next_play_and_expires_after_90_days()
    {
        await using var h = await BrowseHarness.StartAsync();
        var c = h.Catalog;
        var movie    = c.OfType(CatalogItemType.Movie).First(m => m.Available && m.RatingRank == 0).Id;
        var show     = c.OfType(CatalogItemType.Show).First(s => s.RatingRank == 0);
        var episodes = c.OfType(CatalogItemType.Episode).Where(e => e.GrandparentId == show.Id).ToList();

        async Task<List<int>> ContinueRow()
        {
            var rows = (await h.JsonAsync(h.Adult, "home"))["rows"]!.AsArray();
            var row  = rows.FirstOrDefault(r => r!["id"]!.GetValue<string>() == "continue");
            if (row != null) row["kind"]!.GetValue<string>().Should().Be("continue");
            return row == null ? [] : row["items"]!.AsArray().Select(i => i!["id"]!.GetValue<int>()).ToList();
        }

        await h.MutateAsync(h.Adult, HttpMethod.Put, $"items/{episodes[0].Id}/state", new { completed = true });
        h.Accounts.Clock.Advance(TimeSpan.FromMinutes(5));
        await h.MutateAsync(h.Adult, HttpMethod.Put, $"items/{movie}/state", new { positionSeconds = 900 });
        (await ContinueRow()).Should().Equal(movie, episodes[1].Id);

        // Hiding the show's card (by its episode) and the movie.
        var hidden = await h.MutateAsync(h.Adult, HttpMethod.Delete, $"me/continue/{episodes[1].Id}");
        hidden["nextEpisode"]!["id"]!.GetValue<int>().Should().Be(episodes[1].Id);
        await h.MutateAsync(h.Adult, HttpMethod.Delete, $"me/continue/{movie}");
        (await ContinueRow()).Should().BeEmpty();

        // The next play brings the show back.
        h.Accounts.Clock.Advance(TimeSpan.FromMinutes(5));
        await h.MutateAsync(h.Adult, HttpMethod.Put, $"items/{episodes[1].Id}/state", new { positionSeconds = 120 });
        (await ContinueRow()).Should().Equal(episodes[1].Id);

        // Older than 90 days drops out (the activity is moved back rather than the clock: tokens expire too).
        await using (var db = h.Db())
        {
            await db.UserItemStates.Where(s => s.PlayerUserId == h.Adult.UserId)
                    .ExecuteUpdateAsync(set => set.SetProperty(s => s.LastPlayedAt, s => s.LastPlayedAt!.Value.AddDays(-89)));
            (await ContinueRow()).Should().Equal(episodes[1].Id);
            await db.UserItemStates.Where(s => s.PlayerUserId == h.Adult.UserId)
                    .ExecuteUpdateAsync(set => set.SetProperty(s => s.LastPlayedAt, s => s.LastPlayedAt!.Value.AddDays(-2)));
        }
        (await ContinueRow()).Should().BeEmpty();
        (await h.SendAsync(h.Adult, HttpMethod.Delete, $"me/continue/{c.OfType(CatalogItemType.Track).First().Id}")).StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Played_counts_a_track_only_past_its_threshold_and_writes_history()
    {
        await using var h = await BrowseHarness.StartAsync();
        var track = h.Catalog.OfType(CatalogItemType.Track).First();
        var events = new List<UserStateChange>();
        h.Services.GetRequiredService<UserStateNotifier>().Changed += events.Add;

        var tooShort = await h.MutateAsync(h.Adult, HttpMethod.Post, $"items/{track.Id}/played", new { secondsPlayed = 90 });
        tooShort.ToJsonString().Should().Be("{\"changed\":[],\"truncated\":false,\"nextEpisode\":null}");
        events.Should().BeEmpty();

        var counted = Changed(await h.MutateAsync(h.Adult, HttpMethod.Post, $"items/{track.Id}/played", new { secondsPlayed = 101 }));
        counted.Keys.Should().Equal(track.Id, track.ParentId!.Value, track.GrandparentId!.Value);
        counted[track.Id]["playCount"]!.GetValue<int>().Should().Be(1);
        counted[track.ParentId!.Value]["playCount"]!.GetValue<int>().Should().Be(1);
        counted[track.ParentId!.Value]["watchedLeafCount"]!.GetValue<int>().Should().Be(1);
        counted[track.GrandparentId!.Value]["playCount"]!.GetValue<int>().Should().Be(1);
        events.Should().ContainSingle();

        var home = await h.JsonAsync(h.Adult, "home");
        home["rows"]!.AsArray().Single(r => r!["id"]!.GetValue<string>() == "recent-music")!["items"]![0]!["id"]!.GetValue<int>()
            .Should().Be(track.ParentId!.Value, "albums by their latest track play");

        var history = await h.JsonAsync(h.Adult, "me/history");
        history["items"]!.AsArray().Should().ContainSingle().Which!["item"]!["id"]!.GetValue<int>().Should().Be(track.Id);
        await using (var db = h.Db())
        {
            var row = await db.PlaybackHistory.SingleAsync();
            row.PlayMethod.Should().Be(PlayMethod.DirectPlay);
            row.DeviceId.Should().NotBeNull();
            row.Completed.Should().BeTrue();
        }

        // 240 s counts even for a long track; anything but a track, or a bad body, is refused.
        await using (var db = h.Db())
            await db.CatalogItems.Where(i => i.Id == track.Id).ExecuteUpdateAsync(s => s.SetProperty(i => i.DurationSeconds, 1200));
        Changed(await h.MutateAsync(h.Adult, HttpMethod.Post, $"items/{track.Id}/played", new { secondsPlayed = 239 })).Should().BeEmpty();
        Changed(await h.MutateAsync(h.Adult, HttpMethod.Post, $"items/{track.Id}/played", new { secondsPlayed = 240 }))[track.Id]["playCount"]!.GetValue<int>().Should().Be(2);
        (await h.SendAsync(h.Adult, HttpMethod.Post, $"items/{h.Catalog.OfType(CatalogItemType.Movie).First().Id}/played", new { secondsPlayed = 999 }))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await h.SendAsync(h.Adult, HttpMethod.Post, $"items/{track.Id}/played", new { seconds = 999 })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await h.SendAsync(h.Adult, HttpMethod.Post, $"items/{track.Id}/played", new { secondsPlayed = -5 })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Specials_count_for_their_own_season_but_not_for_the_show()
    {
        await using var h = await BrowseHarness.StartAsync();
        var show = h.Catalog.OfType(CatalogItemType.Show).First(s => s.RatingRank == 0);
        int specialsId, specialId;
        await using (var db = h.Db())
        {
            var now = DateTime.UtcNow;
            CatalogItem Item(CatalogItemType type, int? parent, int? grandparent, int? index, int? parentIndex, string title) => new()
            {
                Type = type, ParentId = parent, GrandparentId = grandparent, Index = index, ParentIndex = parentIndex, Title = title,
                SortTitle = title.ToLowerInvariant(), NormalizedTitle = title.ToLowerInvariant(), RatingSystem = RatingSystem.Tv, RatingRank = 0,
                ContentRating = "TV-Y", MatchState = MatchState.Matched, IsAvailable = true, LeafCount = 1, AddedAt = now, UpdatedAt = now,
            };
            var specials = Item(CatalogItemType.Season, show.Id, null, 0, null, "Specials");
            db.CatalogItems.Add(specials);
            await db.SaveChangesAsync();
            var special = Item(CatalogItemType.Episode, specials.Id, show.Id, 1, 0, "Behind the scenes");
            db.CatalogItems.Add(special);
            await db.SaveChangesAsync();
            (specialsId, specialId) = (specials.Id, special.Id);
        }

        var detail = await h.JsonAsync(h.Adult, $"items/{show.Id}");
        detail["userState"]!["leafCount"]!.GetValue<int>().Should().Be(6, "the show counts regular episodes only");
        detail["seasons"]!.AsArray().Select(x => x!["index"]!.GetValue<int>()).Should().Equal(0, 1, 2);
        detail["seasons"]![0]!["userState"]!["leafCount"]!.GetValue<int>().Should().Be(1);

        var change = Changed(await h.MutateAsync(h.Adult, HttpMethod.Put, $"items/{specialId}/state", new { completed = true }));
        change[specialsId]["completed"]!.GetValue<bool>().Should().BeTrue();
        change[show.Id]["watchedLeafCount"]!.GetValue<int>().Should().Be(0);
        (await h.JsonAsync(h.Adult, $"items/{show.Id}"))["nextEpisode"]!["parentIndex"]!.GetValue<int>().Should().Be(1, "a watched special leads to S1 E1");
    }

    [Fact]
    public async Task New_episode_counts_follow_the_profiles_last_watch()
    {
        await using var h = await BrowseHarness.StartAsync();
        var show     = h.Catalog.OfType(CatalogItemType.Show).First(s => s.RatingRank == 0);
        var episodes = h.Catalog.OfType(CatalogItemType.Episode).Where(e => e.GrandparentId == show.Id).ToList();
        await h.MutateAsync(h.Adult, HttpMethod.Put, $"items/{episodes[0].Id}/state", new { completed = true });
        (await h.JsonAsync(h.Adult, $"items/{show.Id}"))["userState"]!["newLeafCount"]!.GetValue<int>().Should().Be(0);

        // Two episodes arrive after the watch.
        await using (var db = h.Db())
        {
            var later = h.Accounts.Clock.GetUtcNow().UtcDateTime.AddHours(1);
            var ids = new[] { episodes[4].Id, episodes[5].Id };
            await db.CatalogItems.Where(i => ids.Contains(i.Id)).ExecuteUpdateAsync(s => s.SetProperty(i => i.AddedAt, later));
        }
        h.Services.GetRequiredService<CatalogRevision>().Bump();
        var detail = await h.JsonAsync(h.Adult, $"items/{show.Id}");
        detail["userState"]!["newLeafCount"]!.GetValue<int>().Should().Be(2);
        detail["seasons"]![1]!["userState"]!["newLeafCount"]!.GetValue<int>().Should().Be(2);
        (await h.JsonAsync(h.Kid, $"items/{show.Id}"))["userState"]!["newLeafCount"]!.GetValue<int>().Should().Be(0, "the kid never watched it");
    }
}
