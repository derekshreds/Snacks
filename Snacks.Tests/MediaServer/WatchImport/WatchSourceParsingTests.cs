using System.Text.Json;
using System.Xml.Linq;
using FluentAssertions;
using Snacks.MediaServer.WatchImport;
using Xunit;

namespace Snacks.Tests.MediaServer.WatchImport;

/// <summary>
///     How Plex's and Jellyfin's answers are read: a library item's watched state, plays, last view, resume position, file paths
///     and provider ids; Plex's accounts and the per-account server tokens; Jellyfin's users. The Plex shapes follow the documented
///     API and python-plexapi's parsing (<c>userID</c>, <c>accessToken</c> of a <c>shared_servers</c> entry); synthetic values only.
/// </summary>
public sealed class WatchSourceParsingTests
{
    private static JsonElement Json(string text) => JsonDocument.Parse(text).RootElement.Clone();

    [Fact]
    public void A_plex_item_gives_its_watch_state_files_and_ids_and_unwatched_items_are_left_out()
    {
        var movie = Json("""
            { "ratingKey": "10", "type": "movie", "title": "Synthetic Film", "year": 2001, "viewCount": 2, "lastViewedAt": 1764000000,
              "duration": 6000000, "Guid": [ { "id": "imdb://tt0000001" }, { "id": "tmdb://501" }, { "id": "tvdb://901" } ],
              "Media": [ { "Part": [ { "file": "/data/movies/Synthetic Film (2001)/Synthetic Film (2001).mkv" } ] },
                         { "Part": [ { "file": "/data/movies/Synthetic Film (2001)/Synthetic Film (2001) - 4K.mkv" } ] } ] }
            """);
        var title = PlexWatchSource.ParseItem(movie, SourceTitleKind.Movie, null)!;
        (title.Watched, title.PlayCount, title.PositionSeconds, title.DurationSeconds).Should().Be((true, 2, 0d, (double?)6000d));
        title.LastPlayedAt.Should().Be(DateTimeOffset.FromUnixTimeSeconds(1764000000).UtcDateTime);
        (title.TmdbId, title.ImdbId, title.TvdbId).Should().Be(((int?)501, "tt0000001", (int?)901));
        title.Paths.Should().HaveCount(2, "every version's file");

        var episode = Json("""
            { "type": "episode", "title": "Pilot", "grandparentTitle": "Synthetic Show", "grandparentRatingKey": "20", "parentIndex": 1, "index": 2,
              "viewOffset": 754000, "lastViewedAt": 1764100000, "duration": 1800000, "Guid": [ { "id": "tvdb://777" } ] }
            """);
        var inProgress = PlexWatchSource.ParseItem(episode, SourceTitleKind.Episode, new PlexWatchSource.Ids(301, "tt0000002", 401))!;
        (inProgress.Watched, inProgress.PositionSeconds, inProgress.Season, inProgress.Episode).Should().Be((false, 754d, (int?)1, (int?)2));
        (inProgress.TvdbId, inProgress.ShowTmdbId, inProgress.ShowImdbId, inProgress.ShowTvdbId).Should().Be(((int?)777, (int?)301, "tt0000002", (int?)401));
        inProgress.Display.Should().Be("Synthetic Show · S1 E2 · Pilot");

        PlexWatchSource.ParseItem(Json("""{ "type": "movie", "title": "Never seen", "viewCount": 0 }"""), SourceTitleKind.Movie, null).Should().BeNull();
    }

    [Fact]
    public void Plex_accounts_and_the_server_tokens_plex_tv_gives_the_owner_are_read_by_account_id()
    {
        var accounts = XDocument.Parse("""
            <MediaContainer friendlyName="myPlex" identifier="com.plexapp.plugins.myplex" size="2">
              <User id="1001" title="Synthetic Friend" username="friend1" email="friend@example.invalid" home="0" restricted="0">
                <Server id="5" serverId="7" machineIdentifier="abc123" name="Synthetic Server" />
              </User>
              <User id="1002" title="Synthetic Kid" username="" email="" home="1" restricted="1" />
            </MediaContainer>
            """);
        var users = PlexWatchSource.ParseAccounts(accounts);
        users.Select(u => (u.Id, u.Name, u.Email)).Should().Equal(("1001", "Synthetic Friend", "friend@example.invalid"), ("1002", "Synthetic Kid", null));

        var shares = XDocument.Parse("""
            <MediaContainer friendlyName="myPlex" identifier="com.plexapp.plugins.myplex" machineIdentifier="abc123" size="1">
              <SharedServer id="55" username="friend1" email="friend@example.invalid" userID="1001" accessToken="synthetic-token-1001" name="Synthetic Server" />
            </MediaContainer>
            """);
        PlexWatchSource.ParseSharedTokens(shares).Should().BeEquivalentTo(new Dictionary<string, string> { ["1001"] = "synthetic-token-1001" },
            "the kid's account has no share of this server, so it cannot be read");
    }

    [Fact]
    public void Jellyfin_users_and_items_are_read_with_their_user_data_and_disabled_users_cannot_be_imported()
    {
        var users = JellyfinWatchSource.ParseUsers(Json("""
            [ { "Name": "Synthetic Admin", "Id": "u1", "Policy": { "IsAdministrator": true, "IsDisabled": false } },
              { "Name": "Synthetic Guest", "Id": "u2", "Policy": { "IsAdministrator": false, "IsDisabled": true } } ]
            """));
        users.Select(u => (u.Id, u.Owner, u.Importable)).Should().Equal(("u1", true, true), ("u2", false, false));

        var played = JellyfinWatchSource.ParseItem(Json("""
            { "Name": "Synthetic Film", "Id": "i1", "Type": "Movie", "ProductionYear": 2001, "RunTimeTicks": 60000000000,
              "Path": "/media/movies/Synthetic Film (2001)/Synthetic Film (2001).mkv",
              "ProviderIds": { "Tmdb": "501", "Imdb": "tt0000001", "Tvdb": "" },
              "UserData": { "PlaybackPositionTicks": 0, "PlayCount": 3, "Played": true, "LastPlayedDate": "2026-11-20T21:15:00.0000000Z" } }
            """), null)!;
        (played.Watched, played.PlayCount, played.DurationSeconds, played.TmdbId, played.ImdbId, played.TvdbId).Should().Be((true, 3, (double?)6000d, (int?)501, "tt0000001", (int?)null));
        played.LastPlayedAt.Should().Be(new DateTime(2026, 11, 20, 21, 15, 0, DateTimeKind.Utc));

        var resumable = JellyfinWatchSource.ParseItem(Json("""
            { "Name": "Pilot", "Id": "i2", "Type": "Episode", "SeriesName": "Synthetic Show", "SeriesId": "s1", "ParentIndexNumber": 1, "IndexNumber": 2,
              "Path": "/media/tv/Synthetic Show/Season 01/S01E02.mkv", "ProviderIds": { "Tvdb": "777" },
              "UserData": { "PlaybackPositionTicks": 7540000000, "PlayCount": 0, "Played": false, "LastPlayedDate": "2026-11-21T08:00:00Z" } }
            """), (301, "tt0000002", 401))!;
        (resumable.Watched, resumable.PositionSeconds, resumable.Season, resumable.Episode, resumable.ShowTmdbId).Should().Be((false, 754d, (int?)1, (int?)2, (int?)301));

        JellyfinWatchSource.ParseItem(Json("""{ "Name": "A folder", "Type": "Folder", "UserData": { "Played": true } }"""), null).Should().BeNull();
    }
}
