using System.Net;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SkiaSharp;
using Snacks.MediaServer.Accounts;
using Snacks.MediaServer.Api;
using Snacks.MediaServer.Api.Browse;
using Snacks.MediaServer.Catalog.Artwork;
using Snacks.MediaServer.Data;
using Snacks.MediaServer.Events;
using Snacks.Tests.MediaServer.Catalog;
using Xunit;

namespace Snacks.Tests.MediaServer.Browse;

/// <summary>
///     Weak ETags of <c>/home</c>, <c>/items</c>, <c>/items/index</c> and <c>/items/{id}</c>: computed
///     without the list query (a matching <c>If-None-Match</c> answers <c>304</c> even when the catalog tables are
///     unreadable), and invalidated by catalog changes, the profile's own state changes, policy changes, library deletes
///     and the six-hour featured window — but not by another profile's state.
/// </summary>
[Collection("EnvConfigOverrides")]
public sealed class BrowseETagTests
{
    private static string[] Paths(BrowseHarness h)
        => ["home", "items?type=movie&sort=title", "items/index?type=movie", $"items/{h.Catalog.OfType(CatalogItemType.Movie).First(m => m.RatingRank == 0).Id}"];

    private static async Task<string> ETagAsync(BrowseHarness h, BrowseHarness.Profile profile, string path)
    {
        var response = await h.GetAsync(profile, path);
        response.StatusCode.Should().Be(HttpStatusCode.OK, path);
        response.Headers.CacheControl!.NoCache.Should().BeTrue();
        response.Headers.CacheControl!.Private.Should().BeTrue();
        var etag = response.Headers.ETag!;
        etag.IsWeak.Should().BeTrue();
        return etag.ToString();
    }

    [Fact]
    public async Task A_matching_etag_answers_304_before_any_database_work()
    {
        await using var h = await BrowseHarness.StartAsync();
        foreach (var path in Paths(h))
        {
            var etag = await ETagAsync(h, h.Adult, path);
            var again = await h.GetAsync(h.Adult, path, etag);
            again.StatusCode.Should().Be(HttpStatusCode.NotModified, path);
            again.Headers.ETag!.ToString().Should().Be(etag);
            (await again.Content.ReadAsByteArrayAsync()).Should().BeEmpty();
            (await h.GetAsync(h.Adult, path, "\"other\", " + etag.Replace("W/", ""))).StatusCode.Should().Be(HttpStatusCode.NotModified, "weak comparison, lists");
            (await h.GetAsync(h.Adult, path, "*")).StatusCode.Should().Be(HttpStatusCode.OK, "'*' is ignored (RFC 9110: only after the checks)");
            (await h.GetAsync(h.Adult, path, "W/\"stale\"")).StatusCode.Should().Be(HttpStatusCode.OK);
        }

        // With the catalog table gone, a conditional request still answers 304: no query ran.
        var tags = new Dictionary<string, string>();
        foreach (var path in Paths(h)) tags[path] = await ETagAsync(h, h.Adult, path);
        await using (var db = h.Db()) await db.Database.ExecuteSqlRawAsync("ALTER TABLE \"CatalogItems\" RENAME TO \"CatalogItemsAway\"");
        foreach (var path in Paths(h))
        {
            (await h.GetAsync(h.Adult, path, tags[path])).StatusCode.Should().Be(HttpStatusCode.NotModified, path);
            (await h.GetAsync(h.Adult, path)).StatusCode.Should().Be(HttpStatusCode.InternalServerError, "the unconditional request does query");
        }
        await using (var db = h.Db()) await db.Database.ExecuteSqlRawAsync("ALTER TABLE \"CatalogItemsAway\" RENAME TO \"CatalogItems\"");
    }

    [Fact]
    public async Task If_none_match_star_never_turns_a_hidden_unknown_or_inaccessible_view_into_304()
    {
        await using var h = await BrowseHarness.StartAsync();
        var hidden = h.Catalog.OfType(CatalogItemType.Movie).First(m => m.RatingRank == 17).Id;
        (await h.GetAsync(h.Kid, $"items/{hidden}", "*")).StatusCode.Should().Be(HttpStatusCode.NotFound, "a hidden title");
        (await h.GetAsync(h.Kid, "items/999999", "*")).StatusCode.Should().Be(HttpStatusCode.NotFound, "an unknown id");
        (await h.GetAsync(h.Library, $"items?libraryId={h.Catalog.MusicLibraryId}", "*")).StatusCode.Should().Be(HttpStatusCode.NotFound, "an excluded library");
        (await h.GetAsync(h.Library, $"items/index?libraryId={h.Catalog.MusicLibraryId}", "*")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Catalog_and_own_state_changes_invalidate_while_other_profiles_do_not()
    {
        await using var h = await BrowseHarness.StartAsync();
        var tags = new Dictionary<string, string>();
        foreach (var path in Paths(h)) tags[path] = await ETagAsync(h, h.Adult, path);

        // Another profile's state change leaves this profile's tags alone.
        var movie = h.Catalog.OfType(CatalogItemType.Movie).First(m => m.RatingRank == 0).Id;
        await h.MutateAsync(h.Kid, HttpMethod.Put, $"items/{movie}/state", new { inMyList = true });
        foreach (var path in Paths(h)) (await h.GetAsync(h.Adult, path, tags[path])).StatusCode.Should().Be(HttpStatusCode.NotModified, path);

        // Its own state change invalidates every view.
        await h.MutateAsync(h.Adult, HttpMethod.Put, $"items/{movie}/state", new { positionSeconds = 300 });
        foreach (var path in Paths(h))
        {
            (await h.GetAsync(h.Adult, path, tags[path])).StatusCode.Should().Be(HttpStatusCode.OK, path);
            tags[path] = await ETagAsync(h, h.Adult, path);
        }

        // A committed library change invalidates every view.
        h.Services.GetRequiredService<LibraryChangeNotifier>().Publish(new Dictionary<int, long> { [h.Catalog.MainLibraryId] = 99 }, [movie]);
        foreach (var path in Paths(h))
        {
            (await h.GetAsync(h.Adult, path, tags[path])).StatusCode.Should().Be(HttpStatusCode.OK, path);
            tags[path] = await ETagAsync(h, h.Adult, path);
        }

        // Deleting a library (no other library left to publish for) still invalidates.
        var deleted = await h.Accounts.AdminAsync(HttpMethod.Delete, $"/api/media-server/libraries/{h.Catalog.MusicLibraryId}");
        deleted.StatusCode.Should().Be(HttpStatusCode.OK);
        foreach (var path in Paths(h)) (await h.GetAsync(h.Adult, path, tags[path])).StatusCode.Should().Be(HttpStatusCode.OK, path);

        // Different queries never share a tag.
        (await ETagAsync(h, h.Adult, "items?type=movie&sort=title&skip=10")).Should().NotBe(await ETagAsync(h, h.Adult, "items?type=movie&sort=title"));
        (await ETagAsync(h, h.Kid, "items?type=movie&sort=title")).Should().NotBe(await ETagAsync(h, h.Adult, "items?type=movie&sort=title"));
    }

    [Fact]
    public async Task Policy_changes_and_the_featured_window_invalidate()
    {
        await using var h = await BrowseHarness.StartAsync();
        var tags = new Dictionary<string, string>();
        foreach (var path in Paths(h)) tags[path] = await ETagAsync(h, h.Kid, path);

        var update = await h.Accounts.AdminAsync(HttpMethod.Put, $"/api/media-server/players/{h.Kid.UserId}", new { maxMovieRank = 13 });
        update.StatusCode.Should().Be(HttpStatusCode.OK);
        (await h.GetAsync(h.Kid, "home")).StatusCode.Should().Be(HttpStatusCode.Unauthorized, "a policy change ends the access token");
        var token = await h.Accounts.TokenAsync(h.Kid.RefreshToken);
        var kid   = h.Kid with { AccessToken = token };
        foreach (var path in Paths(h)) (await h.GetAsync(kid, path, tags[path])).StatusCode.Should().Be(HttpStatusCode.OK, path);

        // Start just past a window boundary so "one hour later" can never cross into the next window, whatever the
        // wall-clock time the test runs at (the clock starts at the real UTC time).
        var now        = h.Accounts.Clock.GetUtcNow().UtcDateTime;
        var nextWindow = new DateTime((HomeQuery.Bucket(now) + 1) * HomeQuery.FeaturedWindow.Ticks, DateTimeKind.Utc);
        if (nextWindow - now < TimeSpan.FromHours(2)) h.Accounts.Clock.Advance(nextWindow - now + TimeSpan.FromMinutes(1));
        var home = await ETagAsync(h, kid, "home");
        h.Accounts.Clock.Advance(TimeSpan.FromHours(1));
        (await h.GetAsync(kid, "home", home)).StatusCode.Should().Be(HttpStatusCode.NotModified, "within the same six-hour window");
        h.Accounts.Clock.Advance(TimeSpan.FromHours(6));
        (await h.GetAsync(kid, "home", home)).StatusCode.Should().Be(HttpStatusCode.OK, "a new featured window");
    }

    /******************************************************************
     *  Player JSON is never cached
     ******************************************************************/

    [Fact]
    public async Task Every_player_json_get_says_how_it_may_be_cached_and_files_keep_their_own()
    {
        await using var h = await BrowseHarness.StartAsync();
        var show   = h.Catalog.OfType(CatalogItemType.Show).First(s => s.RatingRank == 0).Id;
        var movie  = h.Catalog.OfType(CatalogItemType.Movie).First(m => m.Available && m.RatingRank == 0).Id;
        var person = h.Catalog.PeopleOf[movie].First();
        await h.MutateAsync(h.Adult, HttpMethod.Put, $"items/{movie}/state", new { positionSeconds = 600 });
        foreach (var route in new[] { "me", "me/preferences", "me/history", "me/sessions", "libraries", "search?q=movie", $"people/{person}",
                                      $"items/{show}/children", $"items/{movie}/related" })
        {
            var response = await h.GetAsync(h.Adult, route);
            response.StatusCode.Should().Be(HttpStatusCode.OK, route);
            response.Headers.NonValidated["Cache-Control"].ToString().Should().Be(PlayerEndpointAttribute.PrivateNoStore, route);
        }
        // Routes that chose their own caching keep it: revalidated by ETag.
        foreach (var route in new[] { "home", "items?type=movie", $"items/{movie}" })
            (await h.GetAsync(h.Adult, route)).Headers.NonValidated["Cache-Control"].ToString().Should().Be("private, no-cache", route);
        // An error keeps its no-store; a file keeps its own (immutable artwork).
        (await h.GetAsync(h.Adult, "items/999999")).Headers.NonValidated["Cache-Control"].ToString().Should().Be("no-store");
        var poster = await h.Services.GetRequiredService<IArtworkStore>().IngestFromBytesAsync(TestImages.Solid(300, 450, new SKColor(10, 10, 140)), default);
        string token;
        await using (var db = h.Db()) token = PlayerArtworkTokens.For(db).Encode(poster.Key);
        (await h.GetAsync(h.Adult, $"artwork/{token}?w=92")).Headers.NonValidated["Cache-Control"].ToString().Should().Be(MediaStreamController.ArtworkCacheControl);
    }
}
