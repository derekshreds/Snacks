using System.Net;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SkiaSharp;
using Snacks.MediaServer.Accounts;
using Snacks.MediaServer.Api.Browse;
using Snacks.MediaServer.Api.State;
using Snacks.MediaServer.Data;
using Snacks.MediaServer.Events;
using Snacks.MediaServer.Playback.Extras;
using Snacks.MediaServer.Playback.Keyframes;
using Snacks.Tests.MediaServer.Catalog;
using Xunit;
using static Snacks.Tests.MediaServer.Browse.ResumeFrameTestData;

namespace Snacks.Tests.MediaServer.Browse;

/// <summary>
///     User-state rules: a multi-episode file's episodes complete and un-watch together, a show marked unwatched leaves Continue
///     watching, seeking past 90 % twice is one play, caught-up shows never crowd real progress out of Continue, a principal holding an
///     outdated profile version writes nothing, completion and the clamp follow the played version's duration, a late final position
///     never overwrites a newer play, a title hidden from Continue says so in its state, and the Continue picture stays until the new
///     one exists and only for the file's current version. Data is synthetic.
/// </summary>
[Collection("EnvConfigOverrides")]
public sealed class UserStateRulesTests
{
    private static Dictionary<int, JsonObject> Changed(JsonObject change)
        => change["changed"]!.AsArray().ToDictionary(c => c!["id"]!.GetValue<int>(), c => c!["userState"]!.AsObject());

    private static async Task<List<int>> ContinueRowAsync(BrowseHarness h, BrowseHarness.Profile profile)
    {
        var row = (await h.JsonAsync(profile, "home"))["rows"]!.AsArray().FirstOrDefault(r => r!["id"]!.GetValue<string>() == "continue");
        return row == null ? [] : row["items"]!.AsArray().Select(i => i!["id"]!.GetValue<int>()).ToList();
    }

    /// <summary>
    ///     Makes episodes [1] and [2] of a show one file (<c>S01E02-E03</c>): the second also links episode [1]'s file — as its
    ///     default, unless <paramref name="sharedIsDefault"/> is false (then episode [2] keeps its own single-episode file as
    ///     default and the shared file is a second version).
    /// </summary>
    private static async Task<(SyntheticItem Show, List<SyntheticItem> Episodes, int SharedFile)> MultiEpisodeShowAsync(BrowseHarness h, bool sharedIsDefault = true)
    {
        var show     = h.Catalog.OfType(CatalogItemType.Show).First(s => s.RatingRank == 0);
        var episodes = h.Catalog.OfType(CatalogItemType.Episode).Where(e => e.GrandparentId == show.Id).ToList();
        var shared   = h.Catalog.FileOf[episodes[1].Id];
        await using var db = h.Db();
        db.CatalogItemFiles.Add(new CatalogItemFile { CatalogItemId = episodes[2].Id, LibraryFileId = shared });
        await db.SaveChangesAsync();
        if (sharedIsDefault)
            await db.CatalogItems.Where(i => i.Id == episodes[2].Id).ExecuteUpdateAsync(s => s.SetProperty(i => i.DefaultFileId, shared));
        return (show, episodes, shared);
    }

    private static async Task<List<UserItemState>> StatesAsync(BrowseHarness h, params int[] itemIds)
    {
        await using var db = h.Db();
        return await db.UserItemStates.AsNoTracking().Where(s => s.PlayerUserId == h.Adult.UserId && itemIds.Contains(s.CatalogItemId)).ToListAsync();
    }

    [Fact]
    public async Task The_episodes_of_a_multi_episode_file_complete_and_unwatch_together()
    {
        await using var h = await BrowseHarness.StartAsync();
        var (show, episodes, _) = await MultiEpisodeShowAsync(h);

        // Played as E02: E03 (same file) completes too, and both are in the StateChange.
        var change = Changed(await h.MutateAsync(h.Adult, HttpMethod.Put, $"items/{episodes[1].Id}/state", new { completed = true }));
        change[episodes[1].Id]["completed"]!.GetValue<bool>().Should().BeTrue();
        change[episodes[2].Id]["completed"]!.GetValue<bool>().Should().BeTrue("the file covered E03 as well");
        change[show.Id]["watchedLeafCount"]!.GetValue<int>().Should().Be(2);

        // Every other episode watched one by one: the show is complete and leaves watched=false.
        foreach (var episode in episodes.Where((_, i) => i is not (1 or 2)))
            await h.MutateAsync(h.Adult, HttpMethod.Post, $"items/{episode.Id}/watched");
        var showState = (await h.JsonAsync(h.Adult, $"items/{show.Id}"))["userState"]!;
        showState["watchedLeafCount"]!.GetValue<int>().Should().Be(showState["leafCount"]!.GetValue<int>());
        showState["completed"]!.GetValue<bool>().Should().BeTrue();
        (await h.JsonAsync(h.Adult, "items?type=show&watched=false&take=200"))["items"]!.AsArray()
            .Select(i => i!["id"]!.GetValue<int>()).Should().NotContain(show.Id);

        // Un-watching either episode of the file un-watches both; a position near the end completes both again.
        var cleared = Changed(await h.MutateAsync(h.Adult, HttpMethod.Delete, $"items/{episodes[2].Id}/watched"));
        cleared[episodes[1].Id]["completed"]!.GetValue<bool>().Should().BeFalse();
        cleared[episodes[2].Id]["completed"]!.GetValue<bool>().Should().BeFalse();
        var again = Changed(await h.MutateAsync(h.Adult, HttpMethod.Put, $"items/{episodes[1].Id}/state", new { positionSeconds = 2300 }));
        again[episodes[2].Id]["completed"]!.GetValue<bool>().Should().BeTrue();

        // An unrelated single-file episode never drags others along.
        var single = Changed(await h.MutateAsync(h.Kid, HttpMethod.Put, $"items/{episodes[0].Id}/state", new { completed = true }));
        single.Keys.Should().NotContain(episodes[2].Id);
    }

    [Fact]
    public async Task A_session_completion_through_the_shared_file_completes_the_sibling_episode()
    {
        await using var h = await BrowseHarness.StartAsync();
        var (_, episodes, shared) = await MultiEpisodeShowAsync(h);
        var service = h.Services.GetRequiredService<UserStateService>();
        var principal = await PrincipalAsync(h, h.Adult);

        var outcome = await service.SaveProgressAsync(principal, episodes[1].Id, 2300, shared, null, countPlay: true, 10, CancellationToken.None);
        outcome.Succeeded.Should().BeTrue();
        outcome.Value!.Changed.Select(c => c.Id).Should().Contain(episodes[2].Id);
        await using var db = h.Db();
        var states = await db.UserItemStates.Where(s => s.PlayerUserId == h.Adult.UserId && (s.CatalogItemId == episodes[1].Id || s.CatalogItemId == episodes[2].Id))
                             .ToListAsync();
        states.Should().HaveCount(2).And.OnlyContain(s => s.Completed && s.PlayCount == 1);
    }

    [Fact]
    public async Task A_session_playing_the_multi_episode_version_completes_the_sibling_even_when_the_default_is_a_single_episode_file()
    {
        await using var h = await BrowseHarness.StartAsync();
        var (_, episodes, shared) = await MultiEpisodeShowAsync(h, sharedIsDefault: false);
        var service   = h.Services.GetRequiredService<UserStateService>();
        var principal = await PrincipalAsync(h, h.Adult);

        // E03 is played from the S01E02-E03 file although its default version is its own single-episode file.
        var outcome = await service.SaveProgressAsync(principal, episodes[2].Id, 2300, shared, null, countPlay: true, 10, CancellationToken.None);
        outcome.Succeeded.Should().BeTrue();
        outcome.Value!.Changed.Select(c => c.Id).Should().Contain(episodes[1].Id, "the played file covered E02 as well");
        (await StatesAsync(h, episodes[1].Id, episodes[2].Id)).Should().HaveCount(2).And.OnlyContain(s => s.Completed && s.PlayCount == 1);
    }

    [Fact]
    public async Task A_session_playing_a_single_episode_version_completes_no_sibling_even_when_the_default_is_the_multi_episode_file()
    {
        await using var h = await BrowseHarness.StartAsync();
        var (_, episodes, _) = await MultiEpisodeShowAsync(h);
        var service   = h.Services.GetRequiredService<UserStateService>();
        var principal = await PrincipalAsync(h, h.Adult);

        // E03's default is the S01E02-E03 file, but its own single-episode version was the one played.
        var single  = h.Catalog.FileOf[episodes[2].Id];
        var outcome = await service.SaveProgressAsync(principal, episodes[2].Id, 2300, single, null, countPlay: true, 10, CancellationToken.None);
        outcome.Succeeded.Should().BeTrue();
        outcome.Value!.Changed.Select(c => c.Id).Should().NotContain(episodes[1].Id, "E02 was not in the played file");
        (await StatesAsync(h, episodes[1].Id)).Should().BeEmpty("no sibling changed");
        (await StatesAsync(h, episodes[2].Id)).Should().ContainSingle(s => s.Completed && s.LastFileId == single);
    }

    [Fact]
    public async Task A_played_file_that_is_not_a_version_of_the_episode_is_refused_and_nothing_is_written()
    {
        await using var h = await BrowseHarness.StartAsync();
        var (_, episodes, _) = await MultiEpisodeShowAsync(h);
        var service   = h.Services.GetRequiredService<UserStateService>();
        var principal = await PrincipalAsync(h, h.Adult);

        // E01's file is no version of E03: refused, so no caller can store a foreign LastFileId.
        var foreign = h.Catalog.FileOf[episodes[0].Id];
        var outcome = await service.SaveProgressAsync(principal, episodes[2].Id, 2300, foreign, null, countPlay: true, 10, CancellationToken.None);
        outcome.Succeeded.Should().BeFalse();
        outcome.Failure!.Code.Should().Be("bad_request");
        outcome.Failure.Status.Should().Be(400);
        (await StatesAsync(h, episodes[0].Id, episodes[1].Id, episodes[2].Id)).Should().BeEmpty("nothing was written");

        // A version of another title entirely (a movie's file) is refused the same way; the episode's own file works.
        var movieFile = h.Catalog.FileOf[h.Catalog.OfType(CatalogItemType.Movie).First(m => m.Available).Id];
        (await service.SaveProgressAsync(principal, episodes[2].Id, 600, movieFile, null, countPlay: false, 10, CancellationToken.None))
            .Failure!.Code.Should().Be("bad_request");
        var own = h.Catalog.FileOf[episodes[2].Id];
        (await service.SaveProgressAsync(principal, episodes[2].Id, 600, own, null, countPlay: false, 10, CancellationToken.None)).Succeeded.Should().BeTrue();
        (await StatesAsync(h, episodes[2].Id)).Should().ContainSingle(s => s.LastFileId == own && s.PositionSeconds == 600);
    }

    [Fact]
    public async Task A_show_marked_unwatched_again_leaves_continue_watching()
    {
        await using var h = await BrowseHarness.StartAsync();
        var shows = h.Catalog.OfType(CatalogItemType.Show).Where(s => s.RatingRank == 0 || s.RatingRank == 7).Take(2).ToList();
        var neverPlayed = shows[0].Id;
        var played      = shows[1].Id;
        var playedFirst = h.Catalog.OfType(CatalogItemType.Episode).First(e => e.GrandparentId == played).Id;

        // Never played: marked watched, then unwatched.
        await h.MutateAsync(h.Adult, HttpMethod.Post, $"items/{neverPlayed}/watched");
        await h.MutateAsync(h.Adult, HttpMethod.Delete, $"items/{neverPlayed}/watched");
        // Played for real (one episode done), then the whole show marked unwatched to start over later.
        await h.MutateAsync(h.Adult, HttpMethod.Put, $"items/{playedFirst}/state", new { completed = true });
        (await ContinueRowAsync(h, h.Adult)).Should().NotBeEmpty();
        await h.MutateAsync(h.Adult, HttpMethod.Delete, $"items/{played}/watched");

        (await ContinueRowAsync(h, h.Adult)).Should().BeEmpty("nothing is completed or in progress any more");
        (await h.JsonAsync(h.Adult, $"items/{played}"))["nextEpisode"]!["id"]!.GetValue<int>().Should().Be(playedFirst,
            "the show page still offers S1 · E1");
    }

    [Fact]
    public async Task Seeking_past_ninety_percent_twice_in_one_viewing_counts_one_play()
    {
        await using var h = await BrowseHarness.StartAsync();
        var movie = h.Catalog.OfType(CatalogItemType.Movie).First(m => m.Available && m.RatingRank == 0).Id;
        var duration = (await h.JsonAsync(h.Adult, $"items/{movie}"))["durationSeconds"]!.GetValue<double>();

        async Task<int> PlayCountAfter(object body) => Changed(await h.MutateAsync(h.Adult, HttpMethod.Put, $"items/{movie}/state", body))[movie]["playCount"]!.GetValue<int>();
        (await PlayCountAfter(new { positionSeconds = 0.95 * duration })).Should().Be(1);
        (await PlayCountAfter(new { positionSeconds = 0.5 * duration })).Should().Be(1, "scrubbing back keeps the count");
        (await PlayCountAfter(new { positionSeconds = 0.95 * duration })).Should().Be(1, "reaching the end again is the same viewing");
        (await PlayCountAfter(new { positionSeconds = 0.4 * duration })).Should().Be(1);
        (await PlayCountAfter(new { completed = true })).Should().Be(2, "an explicit completion of an unfinished re-watch counts");
    }

    [Fact]
    public async Task Caught_up_shows_never_crowd_real_progress_out_of_continue_watching()
    {
        // More caught-up shows than Continue ever pages through (4 × 40 candidates): only filtering them out in the query
        // keeps the real progress in the row.
        await using var h = await BrowseHarness.StartAsync(new SyntheticCatalogSpec(Movies: 6, Shows: 170, SeasonsPerShow: 1, EpisodesPerSeason: 2,
                                                                                    Albums: 1, TracksPerAlbum: 1));
        var (movie, started, startedNext) = await RealProgressAsync(h);

        // Now: a profile migrating from another server marks 165 finished shows watched.
        foreach (var show in h.Catalog.OfType(CatalogItemType.Show).Select(s => s.Id).Where(id => id != started).Take(165))
            await h.MutateAsync(h.Adult, HttpMethod.Post, $"items/{show}/watched");

        (await ContinueRowAsync(h, h.Adult)).Should().Equal([startedNext, movie], "caught-up shows have no card and take no slot");
    }

    [Fact]
    public async Task Shows_whose_next_episode_cannot_be_picked_do_not_empty_continue_watching()
    {
        // 45 shows whose last episode was watched out of order pass the query's filter (an earlier episode is open) but have
        // no next episode: Continue reads further candidates instead of stopping at the first 40.
        await using var h = await BrowseHarness.StartAsync(new SyntheticCatalogSpec(Movies: 6, Shows: 48, SeasonsPerShow: 1, EpisodesPerSeason: 2,
                                                                                    Albums: 1, TracksPerAlbum: 1));
        var (movie, started, startedNext) = await RealProgressAsync(h);
        foreach (var show in h.Catalog.OfType(CatalogItemType.Show).Select(s => s.Id).Where(id => id != started).Take(45))
        {
            var last = h.Catalog.OfType(CatalogItemType.Episode).Last(e => e.GrandparentId == show).Id;
            await h.MutateAsync(h.Adult, HttpMethod.Put, $"items/{last}/state", new { completed = true });
        }

        (await ContinueRowAsync(h, h.Adult)).Should().Equal([startedNext, movie]);
    }

    /// <summary> Two hours ago: a movie half watched, then a show's first episode watched. </summary>
    private static async Task<(int Movie, int Show, int ShowNext)> RealProgressAsync(BrowseHarness h)
    {
        var movie   = h.Catalog.OfType(CatalogItemType.Movie).First(m => m.Available).Id;
        var show    = h.Catalog.OfType(CatalogItemType.Show).First().Id;
        var first   = h.Catalog.OfType(CatalogItemType.Episode).First(e => e.GrandparentId == show).Id;
        var next    = h.Catalog.OfType(CatalogItemType.Episode).Where(e => e.GrandparentId == show).Skip(1).First().Id;
        await h.MutateAsync(h.Adult, HttpMethod.Put, $"items/{movie}/state", new { positionSeconds = 1200 });
        h.Accounts.Clock.Advance(TimeSpan.FromMinutes(1));
        await h.MutateAsync(h.Adult, HttpMethod.Put, $"items/{first}/state", new { completed = true });
        h.Accounts.Clock.Advance(TimeSpan.FromHours(2));
        return (movie, show, next);
    }

    [Fact]
    public async Task A_principal_with_an_outdated_profile_version_writes_and_publishes_nothing()
    {
        await using var h = await BrowseHarness.StartAsync();
        var movie   = h.Catalog.OfType(CatalogItemType.Movie).First(m => m.Available && m.RatingRank == 13).Id;
        var service = h.Services.GetRequiredService<UserStateService>();
        var current = await PrincipalAsync(h, h.Kid);
        var events  = new List<UserStateChange>();
        h.Services.GetRequiredService<UserStateNotifier>().Changed += events.Add;

        // A session created before the admin narrowed the profile still holds the old, wider policy (and version).
        var stale = new PlayerPrincipal
        {
            AuthClass = PlayerAuthClass.Access, UserId = h.Kid.UserId, DeviceId = current.DeviceId, UserVersion = current.UserVersion - 1,
            Policy = PlayerViewerPolicy.Unrestricted,
        };
        var refused = await service.SaveProgressAsync(stale, movie, 600, null, null, countPlay: true, 10, CancellationToken.None);
        refused.Succeeded.Should().BeFalse();
        refused.Failure!.Code.Should().Be("unauthorized");
        events.Should().BeEmpty();
        await using (var db = h.Db())
            (await db.UserItemStates.AnyAsync(s => s.PlayerUserId == h.Kid.UserId)).Should().BeFalse("nothing was written under the old policy");

        var accepted = await service.SetStateAsync(current, h.Catalog.OfType(CatalogItemType.Movie).First(m => m.Available && m.RatingRank == 0).Id,
                                                   new StateEdit(null, null, true), CancellationToken.None);
        accepted.Succeeded.Should().BeTrue("the current version writes");
        events.Should().ContainSingle();
    }

    /// <summary> The profile's current access principal, as the gate would build it. </summary>
    private static async Task<PlayerPrincipal> PrincipalAsync(BrowseHarness h, BrowseHarness.Profile profile)
        => (await h.Services.GetRequiredService<PlayerAuthenticator>().ValidateAccessTokenAsync(profile.AccessToken, CancellationToken.None))!;

    private static async Task<UserItemState> StateAsync(BrowseHarness h, int itemId)
    {
        await using var db = h.Db();
        return await db.UserItemStates.AsNoTracking().SingleAsync(s => s.PlayerUserId == h.Adult.UserId && s.CatalogItemId == itemId);
    }

    /// <summary>
    ///     Gives <paramref name="itemId"/> a default version of <paramref name="defaultSeconds"/> (the item's duration) and adds a
    ///     second version of <paramref name="otherSeconds"/> in the same libraries; returns (default file, other file).
    /// </summary>
    private static async Task<(int Default, int Other)> TwoVersionsAsync(BrowseHarness h, int itemId, double defaultSeconds, double otherSeconds)
    {
        var first = h.Catalog.FileOf[itemId];
        await using var db = h.Db();
        await db.LibraryFiles.Where(f => f.Id == first).ExecuteUpdateAsync(u => u.SetProperty(f => f.DurationSeconds, defaultSeconds));
        await db.CatalogItems.Where(i => i.Id == itemId).ExecuteUpdateAsync(u => u.SetProperty(i => i.DurationSeconds, defaultSeconds));
        var other = new LibraryFile
        {
            Path = $"/synthetic/c2/{itemId}-other.mkv", PathKey = $"/synthetic/c2/{itemId}-other.mkv", Directory = "/synthetic/c2",
            FileName = $"{itemId}-other.mkv", Size = 1000, Mtime = 0, Kind = LibraryFileKind.Video, AddedAt = DateTime.UtcNow,
            DurationSeconds = otherSeconds, Container = "matroska",
        };
        db.LibraryFiles.Add(other);
        await db.SaveChangesAsync();
        db.CatalogItemFiles.Add(new CatalogItemFile { CatalogItemId = itemId, LibraryFileId = other.Id });
        foreach (var library in await db.LibraryFileMembers.Where(m => m.LibraryFileId == first).Select(m => m.LibraryId).ToListAsync())
            db.LibraryFileMembers.Add(new LibraryFileMember { LibraryId = library, LibraryFileId = other.Id });
        await db.SaveChangesAsync();
        return (first, other.Id);
    }

    private static async Task<string?> FrameKeyAsync(BrowseHarness h, int itemId)
    {
        var url = (await h.JsonAsync(h.Adult, $"items/{itemId}"))["userState"]!["resumeFrame"]?.GetValue<string>();
        if (url == null) return null;
        url.Should().StartWith(PlayerArtworkTokens.UrlPrefix);
        await using var db = h.Db();
        PlayerArtworkTokens.For(db).TryResolvePrivate(url[PlayerArtworkTokens.UrlPrefix.Length..], out var key).Should().BeTrue();
        return key;
    }

    /******************************************************************
     *  The played version's duration
     ******************************************************************/

    [Fact]
    public async Task Completion_and_the_clamp_follow_the_duration_of_the_version_played()
    {
        await using var h = await BrowseHarness.StartAsync();
        var movies    = h.Catalog.OfType(CatalogItemType.Movie).Where(m => m.Available && m.RatingRank == 0).ToList();
        var service   = h.Services.GetRequiredService<UserStateService>();
        var principal = await PrincipalAsync(h, h.Adult);

        // A 60 s default (the item's duration) beside a 90 s cut: 56 s into the 90 s cut is not watched; 82 s is.
        var (_, extended) = await TwoVersionsAsync(h, movies[0].Id, 60, 90);
        (await service.SaveProgressAsync(principal, movies[0].Id, 56, extended, null, countPlay: true, 10, CancellationToken.None)).Succeeded.Should().BeTrue();
        var state = await StateAsync(h, movies[0].Id);
        state.Completed.Should().BeFalse("56 s of a 90 s cut is 62 %, not the 93 % of the 60 s default");
        state.PositionSeconds.Should().Be(56);
        (await service.SaveProgressAsync(principal, movies[0].Id, 82, extended, null, countPlay: true, 10, CancellationToken.None)).Succeeded.Should().BeTrue();
        (await StateAsync(h, movies[0].Id)).Completed.Should().BeTrue("82 s of 90 s is past 90 %");

        // The reverse: a 90 s default and a 60 s cut — 58 s into the short cut completes it (no credits marker needed).
        var (_, theatrical) = await TwoVersionsAsync(h, movies[1].Id, 90, 60);
        (await service.SaveProgressAsync(principal, movies[1].Id, 58, theatrical, null, countPlay: true, 10, CancellationToken.None)).Succeeded.Should().BeTrue();
        var reverse = await StateAsync(h, movies[1].Id);
        reverse.Completed.Should().BeTrue();
        reverse.PlayCount.Should().Be(1);

        // PUT /state judges a position against the version last played: 75 s resumes the 90 s cut (the default would complete it).
        var (_, cut) = await TwoVersionsAsync(h, movies[2].Id, 60, 90);
        (await service.SaveProgressAsync(principal, movies[2].Id, 30, cut, null, countPlay: true, 10, CancellationToken.None)).Succeeded.Should().BeTrue();
        var change = await h.MutateAsync(h.Adult, HttpMethod.Put, $"items/{movies[2].Id}/state", new { positionSeconds = 75 });
        var put = change["changed"]!.AsArray().Single(c => c!["id"]!.GetValue<int>() == movies[2].Id)!["userState"]!;
        put["completed"]!.GetValue<bool>().Should().BeFalse();
        put["positionSeconds"]!.GetValue<double>().Should().Be(75);
        // … and clamps to that version's end, not to the default's 60 s.
        await h.MutateAsync(h.Adult, HttpMethod.Put, $"items/{movies[2].Id}/state", new { positionSeconds = 80 });
        (await StateAsync(h, movies[2].Id)).PositionSeconds.Should().Be(80);
    }

    /******************************************************************
     *  A late final position never overwrites a newer play
     ******************************************************************/

    [Fact]
    public async Task A_late_save_is_written_only_while_no_other_write_played_the_title_after_its_mark()
    {
        await using var h = await BrowseHarness.StartAsync();
        var movie     = h.Catalog.OfType(CatalogItemType.Movie).First(m => m.Available && m.RatingRank == 0).Id;
        var service   = h.Services.GetRequiredService<UserStateService>();
        var principal = await PrincipalAsync(h, h.Adult);
        var events    = new List<UserStateChange>();
        h.Services.GetRequiredService<UserStateNotifier>().Changed += events.Add;

        // No row yet: nothing played after any mark, so the late position is written.
        var mark = h.Accounts.Clock.GetUtcNow().UtcDateTime;
        h.Accounts.Clock.Advance(TimeSpan.FromSeconds(5));
        (await service.SaveProgressAsync(principal, movie, 600, null, null, false, 10, CancellationToken.None, notPlayedAfter: mark)).Value!.Changed.Should().NotBeEmpty();
        (await StateAsync(h, movie)).PositionSeconds.Should().Be(600);

        // That write played the title after the mark: a second late position for the same mark is dropped, with no event.
        events.Clear();
        var refused = await service.SaveProgressAsync(principal, movie, 1800, null, null, false, 10, CancellationToken.None, notPlayedAfter: mark);
        refused.Succeeded.Should().BeTrue();
        refused.Value!.Changed.Should().BeEmpty();
        events.Should().BeEmpty();
        (await StateAsync(h, movie)).PositionSeconds.Should().Be(600, "another device's newer progress wins over a stale player's final position");

        // A mark at (or after) the last play: written. A completion elsewhere is never undone by a late position either.
        var after = h.Accounts.Clock.GetUtcNow().UtcDateTime;
        h.Accounts.Clock.Advance(TimeSpan.FromSeconds(5));
        (await service.SaveProgressAsync(principal, movie, 900, null, null, false, 10, CancellationToken.None, notPlayedAfter: after)).Value!.Changed.Should().NotBeEmpty();
        (await StateAsync(h, movie)).PositionSeconds.Should().Be(900);
        await h.MutateAsync(h.Adult, HttpMethod.Post, $"items/{movie}/watched");
        (await service.SaveProgressAsync(principal, movie, 1200, null, null, false, 10, CancellationToken.None, notPlayedAfter: after)).Value!.Changed.Should().BeEmpty();
        var watched = await StateAsync(h, movie);
        watched.Completed.Should().BeTrue("a stale player cannot un-watch a title finished elsewhere");
        watched.PositionSeconds.Should().Be(0);
    }

    /******************************************************************
     *  hiddenFromContinue
     ******************************************************************/

    [Fact]
    public async Task A_title_hidden_from_continue_says_so_in_its_state_until_it_is_played_again()
    {
        await using var h = await BrowseHarness.StartAsync();
        var movie = h.Catalog.OfType(CatalogItemType.Movie).First(m => m.Available && m.RatingRank == 0).Id;
        await h.MutateAsync(h.Adult, HttpMethod.Put, $"items/{movie}/state", new { positionSeconds = 600 });
        (await h.JsonAsync(h.Adult, $"items/{movie}"))["userState"]!.AsObject().ContainsKey("hiddenFromContinue").Should().BeFalse("omitted while false");

        // The hide's own StateChange (also the userState.changed every other device gets) and every later read carry it.
        h.Accounts.Clock.Advance(TimeSpan.FromSeconds(5));
        var hide = await h.MutateAsync(h.Adult, HttpMethod.Delete, $"me/continue/{movie}");
        hide["changed"]!.AsArray().Single(c => c!["id"]!.GetValue<int>() == movie)!["userState"]!["hiddenFromContinue"]!.GetValue<bool>().Should().BeTrue();
        (await h.JsonAsync(h.Adult, $"items/{movie}"))["userState"]!["hiddenFromContinue"]!.GetValue<bool>().Should().BeTrue();

        // An episode's card hides the episode and its show; both states say so.
        var show    = h.Catalog.OfType(CatalogItemType.Show).First(s => s.RatingRank == 0);
        var episode = h.Catalog.OfType(CatalogItemType.Episode).First(e => e.GrandparentId == show.Id && e.Available);
        await h.MutateAsync(h.Adult, HttpMethod.Put, $"items/{episode.Id}/state", new { positionSeconds = 300 });
        h.Accounts.Clock.Advance(TimeSpan.FromSeconds(5));
        var changed = (await h.MutateAsync(h.Adult, HttpMethod.Delete, $"me/continue/{episode.Id}"))["changed"]!.AsArray()
                          .ToDictionary(c => c!["id"]!.GetValue<int>(), c => c!["userState"]!.AsObject());
        changed[episode.Id]["hiddenFromContinue"]!.GetValue<bool>().Should().BeTrue();
        changed[show.Id]["hiddenFromContinue"]!.GetValue<bool>().Should().BeTrue();

        // Played again: the flag is gone from the change and from reads.
        h.Accounts.Clock.Advance(TimeSpan.FromSeconds(5));
        var replay = await h.MutateAsync(h.Adult, HttpMethod.Put, $"items/{movie}/state", new { positionSeconds = 700 });
        replay["changed"]!.AsArray().Single(c => c!["id"]!.GetValue<int>() == movie)!["userState"]!.AsObject().ContainsKey("hiddenFromContinue").Should().BeFalse();
        (await h.JsonAsync(h.Adult, $"items/{movie}"))["userState"]!.AsObject().ContainsKey("hiddenFromContinue").Should().BeFalse();
    }

    [Fact]
    public async Task The_continue_picture_stays_until_the_new_one_is_ready_and_only_for_the_files_current_version()
    {
        await using var h = await BrowseHarness.StartAsync();
        var movie  = h.Catalog.OfType(CatalogItemType.Movie).First(m => m.Available && m.RatingRank == 0).Id;
        var file   = h.Catalog.FileOf[movie];
        var userId = h.Adult.UserId;
        var older  = SyntheticCatalog.Key("frame", 1);
        var newer  = SyntheticCatalog.Key("frame", 2);
        await h.MutateAsync(h.Adult, HttpMethod.Put, $"items/{movie}/state", new { positionSeconds = 600 });
        await using (var db = h.Db())
        {
            db.MediaAssets.Add(Frame(file, movie, userId, 300, older));
            db.MediaAssets.Add(Frame(file, movie, userId, 600, newer));
            await db.SaveChangesAsync();
        }

        // At its position: that frame. The position moved on (another stop, another device): the newest frame stays, not none.
        (await FrameKeyAsync(h, movie)).Should().Be(newer);
        await h.MutateAsync(h.Adult, HttpMethod.Put, $"items/{movie}/state", new { positionSeconds = 1200 });
        (await FrameKeyAsync(h, movie)).Should().Be(newer, "the picture of the previous stop stays until the new one is ready");
        // Back at the older frame's position: the matching frame wins over the newer one.
        await h.MutateAsync(h.Adult, HttpMethod.Put, $"items/{movie}/state", new { positionSeconds = 300.5 });
        (await FrameKeyAsync(h, movie)).Should().Be(older);

        // Maintenance keeps the newest ready frame of a title in progress and drops the one a newer ready frame replaced.
        var generator = new ResumeFrameGenerator(h.Services.GetRequiredService<IDbContextFactory<MediaServerDbContext>>(),
                                                 h.Services.GetRequiredService<KeyframeIndexService>(), new ResumeFrameOptions());
        await h.MutateAsync(h.Adult, HttpMethod.Put, $"items/{movie}/state", new { positionSeconds = 1500 });
        await using (var db = h.Db())
        {
            var stale = await generator.StaleAsync(db, CancellationToken.None);
            var ids = await db.MediaAssets.Where(a => a.Kind == MediaAssetKind.ResumeFrame).OrderBy(a => a.Id).Select(a => a.Id).ToListAsync();
            stale.Should().Equal(ids[0]);
        }

        // A file replaced at the same path (another size or mtime): no frame of the old content is shown.
        await using (var db = h.Db())
            await db.LibraryFiles.Where(f => f.Id == file).ExecuteUpdateAsync(u => u.SetProperty(f => f.Size, 2000));
        (await FrameKeyAsync(h, movie)).Should().BeNull("the frame was made from another version of the file");
        await using (var db = h.Db())
        {
            db.MediaAssets.Add(Frame(file, movie, userId, 1500, SyntheticCatalog.Key("frame", 3), size: 2000));
            await db.SaveChangesAsync();
        }
        (await FrameKeyAsync(h, movie)).Should().Be(SyntheticCatalog.Key("frame", 3));
    }
}
