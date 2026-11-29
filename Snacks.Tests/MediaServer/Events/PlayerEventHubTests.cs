using System.Diagnostics;
using System.Net;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Snacks.MediaServer.Data;
using Snacks.MediaServer.Events;
using Snacks.Tests.MediaServer.Accounts;
using Snacks.Tests.MediaServer.Browse;
using Xunit;

namespace Snacks.Tests.MediaServer.Events;

/// <summary>
///     <c>GET /api/media/v1/events</c> over a real Kestrel host: headers and pings, per-profile isolation
///     of <c>userState.changed</c>, library-access and rating filtering of <c>library.changed</c>/<c>items.changed</c>,
///     deleted libraries, the per-profile connection cap, <c>auth.revoked</c> on revocation and restriction changes,
///     <c>server.disabled</c>, slow consumers, no leaked connections and a prompt host shutdown. Profiles and titles are
///     synthetic (<see cref="BrowseHarness"/>: adult = no limit, kid = PG / TV-Y7 without unrated, library = Kids library).
/// </summary>
[Collection("EnvConfigOverrides")]
public sealed class PlayerEventHubTests
{
    private static readonly TimeSpan Wait  = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan Quiet = TimeSpan.FromMilliseconds(700);

    private static Task<BrowseHarness> StartAsync(int maxPerUser = 8, int pingMs = 25_000)
        => BrowseHarness.StartAsync(services: services => services.AddSingleton(new PlayerEventOptions
        {
            PingInterval          = TimeSpan.FromMilliseconds(pingMs),
            MaxConnectionsPerUser = maxPerUser,
        }));

    private static Task<EventStreamClient> OpenAsync(BrowseHarness h, BrowseHarness.Profile profile, bool read = true)
        => EventStreamClient.OpenAsync(h.Accounts.Host.Client.BaseAddress!, profile.AccessToken, read);

    private static PlayerEventHub Hub(BrowseHarness h) => h.Services.GetRequiredService<PlayerEventHub>();

    private static async Task WaitForConnectionsAsync(BrowseHarness h, int count)
    {
        var deadline = DateTime.UtcNow + Wait;
        while (Hub(h).ActiveConnections != count && DateTime.UtcNow < deadline) await Task.Delay(20);
        Hub(h).ActiveConnections.Should().Be(count);
    }

    private static int[] Ids(SseFrame frame) => frame.Json!["ids"]!.AsArray().Select(id => id!.GetValue<int>()).ToArray();

    [Fact]
    public async Task The_stream_opens_with_event_stream_headers_and_pings_on_the_configured_interval()
    {
        await using var h = await StartAsync(pingMs: 150);

        await using var stream = await OpenAsync(h, h.Adult);
        stream.Response.StatusCode.Should().Be(HttpStatusCode.OK);
        stream.Response.Content.Headers.ContentType!.MediaType.Should().Be("text/event-stream");
        stream.Response.Headers.CacheControl!.NoStore.Should().BeTrue();
        (await stream.NextAsync(_ => true, Wait))!.Comment.Should().Be("ok", "the first frame arrives at once");

        var watch = Stopwatch.StartNew();
        for (var i = 0; i < 4; i++) (await stream.NextAsync(f => f.IsPing, Wait)).Should().NotBeNull();
        watch.Elapsed.Should().BeGreaterThan(TimeSpan.FromMilliseconds(4 * 150 - 100), "pings follow the interval, not faster");
        watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(5));
        await WaitForConnectionsAsync(h, 1);

        // No bearer or a refresh token → 401 envelope; nothing registered.
        await using var anonymous = await EventStreamClient.OpenAsync(h.Accounts.Host.Client.BaseAddress!, null);
        anonymous.Response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await anonymous.Response.Content.ReadAsStringAsync()).Should().Contain("\"unauthorized\"");
        await using var refresh = await EventStreamClient.OpenAsync(h.Accounts.Host.Client.BaseAddress!, h.Adult.RefreshToken);
        refresh.Response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        // The remote-players gate applies: a public client relayed by a local proxy is refused (remote players are off).
        await using var remote = await EventStreamClient.OpenAsync(h.Accounts.Host.Client.BaseAddress!, h.Adult.AccessToken, forwardedFor: "203.0.113.9");
        remote.Response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await remote.Response.Content.ReadAsStringAsync()).Should().Contain("\"forbidden\"");
        Hub(h).ActiveConnections.Should().Be(1);
    }

    [Fact]
    public async Task UserState_changes_reach_only_that_profiles_streams_with_the_mutations_StateChange()
    {
        await using var h = await StartAsync();
        await using var adultA = await OpenAsync(h, h.Adult);
        await using var adultB = await OpenAsync(h, h.Adult);
        await using var kid    = await OpenAsync(h, h.Kid);
        await WaitForConnectionsAsync(h, 3);

        var movie  = h.Catalog.OfType(CatalogItemType.Movie).First(m => m.RatingRank == 0 && m.Available);
        var change = await h.MutateAsync(h.Adult, HttpMethod.Put, $"items/{movie.Id}/state", new { inMyList = true });

        foreach (var stream in new[] { adultA, adultB })
        {
            var frame = await stream.NextEventAsync(Wait);
            frame!.Event.Should().Be("userState.changed");
            JsonNode.DeepEquals(frame.Json, change).Should().BeTrue("the event carries the same StateChange the mutation returned");
        }
        (await kid.EventsWithinAsync(Quiet)).Should().BeEmpty("another profile never hears about it");

        // And the other way round.
        await h.MutateAsync(h.Kid, HttpMethod.Put, $"items/{movie.Id}/state", new { inMyList = true });
        (await kid.NextEventAsync(Wait))!.Event.Should().Be("userState.changed");
        (await adultA.EventsWithinAsync(Quiet)).Should().BeEmpty();
    }

    [Fact]
    public async Task Library_and_item_changes_are_filtered_by_library_access_and_rating_policy()
    {
        await using var h = await StartAsync();
        var c       = h.Catalog;
        var movies  = c.OfType(CatalogItemType.Movie).Where(m => m.Available).ToList();
        var gKids   = movies.First(m => m.RatingRank == 0 && m.Libraries.Contains(c.KidsLibraryId));
        var pgMain  = movies.First(m => m.RatingRank == 8 && !m.Libraries.Contains(c.KidsLibraryId));
        var rMain   = movies.First(m => m.RatingRank == 18 && !m.Libraries.Contains(c.KidsLibraryId));   // NC-17
        var rKids   = movies.First(m => m.RatingRank == 17 && m.Libraries.Contains(c.KidsLibraryId));
        var ids     = new[] { gKids.Id, pgMain.Id, rMain.Id, rKids.Id };
        var hub     = Hub(h);

        // Nobody listening: a change is not even queued, so no policy query runs.
        h.Services.GetRequiredService<LibraryChangeNotifier>().Publish(new Dictionary<int, long> { [c.MainLibraryId] = 40 }, ids);
        hub.PendingLibraryWork.Should().Be(0);
        hub.PolicyQueries.Should().Be(0);

        await using var adult   = await OpenAsync(h, h.Adult);
        await using var kid     = await OpenAsync(h, h.Kid);
        await using var kid2    = await OpenAsync(h, h.Kid);
        await using var library = await OpenAsync(h, h.Library);
        await WaitForConnectionsAsync(h, 4);

        h.Services.GetRequiredService<LibraryChangeNotifier>().Publish(new Dictionary<int, long> { [c.MainLibraryId] = 41 }, ids);

        async Task<(SseFrame? Library, SseFrame? Items)> Received(EventStreamClient stream)
        {
            var events = await stream.EventsWithinAsync(Quiet);
            return (events.SingleOrDefault(e => e.Event == "library.changed"), events.SingleOrDefault(e => e.Event == "items.changed"));
        }

        var (adultLibrary, adultItems) = await Received(adult);
        adultLibrary!.Json!["libraryId"]!.GetValue<int>().Should().Be(c.MainLibraryId);
        adultLibrary.Json!["revision"]!.GetValue<long>().Should().Be(41);
        Ids(adultItems!).Should().Equal(ids.Order());

        foreach (var stream in new[] { kid, kid2 })
        {
            var (kidLibrary, kidItems) = await Received(stream);
            kidLibrary.Should().NotBeNull("the kid profile may use every library");
            Ids(kidItems!).Should().Equal(new[] { gKids.Id, pgMain.Id }.Order(), "R titles are filtered out");
        }

        var (libraryLibrary, libraryItems) = await Received(library);
        libraryLibrary.Should().BeNull("the library-restricted profile may not use the main library");
        Ids(libraryItems!).Should().Equal(new[] { gKids.Id, rKids.Id }.Order(), "only titles in the Kids library, any rating");
        hub.PolicyQueries.Should().Be(2, "one query per distinct restricted policy (two kid streams share one); none for the unrestricted adult");

        // Nothing visible → no items.changed at all for that profile.
        h.Services.GetRequiredService<LibraryChangeNotifier>().Publish(new Dictionary<int, long> { [c.MainLibraryId] = 42 }, [rMain.Id]);
        (await Received(kid)).Items.Should().BeNull();
        (await Received(library)).Should().Be((null, null));
        Ids((await Received(adult)).Items!).Should().Equal(rMain.Id);

        // Too many ids (or a library-wide change) → {all:true}, still only for profiles that may use the library.
        h.Services.GetRequiredService<LibraryChangeNotifier>().Publish(new Dictionary<int, long> { [c.KidsLibraryId] = 7 },
            Enumerable.Range(1, LibraryChangeNotifier.MaxItemIds + 50).ToArray());
        foreach (var stream in new[] { adult, kid, library })
        {
            var (lib, items) = await Received(stream);
            lib!.Json!["libraryId"]!.GetValue<int>().Should().Be(c.KidsLibraryId);
            items!.Json!["all"]!.GetValue<bool>().Should().BeTrue();
        }
    }

    [Fact]
    public async Task A_change_to_offline_titles_only_moves_etags_and_reaches_the_profiles_that_may_see_every_library()
    {
        await using var h = await StartAsync();
        var c       = h.Catalog;
        var offline = c.OfType(CatalogItemType.Movie).First(m => !m.Available && m.RatingRank == 8).Id;   // PG, no file: no library row
        var path    = $"items/{offline}";
        var kidTag   = (await h.GetAsync(h.Kid, path)).Headers.ETag!.ToString();
        var adultTag = (await h.GetAsync(h.Adult, path)).Headers.ETag!.ToString();
        var listTag  = (await h.GetAsync(h.Kid, "items?type=movie&sort=title")).Headers.ETag!.ToString();

        await using var adult   = await OpenAsync(h, h.Adult);
        await using var kid     = await OpenAsync(h, h.Kid);
        await using var library = await OpenAsync(h, h.Library);
        await WaitForConnectionsAsync(h, 3);

        // A real catalog write that touches only this offline title: its certification now resolves to R (re-rate).
        await using (var db = h.Db())
            await db.CatalogItems.Where(i => i.Id == offline).ExecuteUpdateAsync(u => u
                .SetProperty(i => i.IdentityKey, "movie:tmdb:990001").SetProperty(i => i.CertificationsJson, "{\"US\":\"R\"}"));
        var rerated = await Snacks.MediaServer.Catalog.Ratings.CatalogRatings.ReRateAsync(
            h.Services.GetRequiredService<IDbContextFactory<MediaServerDbContext>>(),
            h.Services.GetRequiredService<Snacks.MediaServer.Library.Cataloging.LibraryMutationGate>(),
            h.Services.GetRequiredService<LibraryChangeNotifier>(), "US", DateTime.UtcNow, CancellationToken.None);
        rerated.Should().Be(1);

        // No library changed, yet no cached view of it may answer 304 any more.
        (await h.GetAsync(h.Kid, path, kidTag)).StatusCode.Should().Be(HttpStatusCode.NotFound, "the kid's PG title is R now");
        (await h.GetAsync(h.Adult, path, adultTag)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await h.GetAsync(h.Kid, "items?type=movie&sort=title", listTag)).StatusCode.Should().Be(HttpStatusCode.OK);

        var adultEvents = await adult.EventsWithinAsync(Quiet);
        adultEvents.Should().ContainSingle(e => e.Event == "items.changed");
        Ids(adultEvents.Single(e => e.Event == "items.changed")).Should().Equal(offline);
        adultEvents.Should().NotContain(e => e.Event == "library.changed", "no library changed");

        var kidEvents = await kid.EventsWithinAsync(Quiet);
        kidEvents.Should().ContainSingle(e => e.Event == "items.changed", "the kid could see the title until now");
        kidEvents.Single(e => e.Event == "items.changed").Json!["all"]!.GetValue<bool>().Should().BeTrue("the id it may no longer see is not named");
        (await library.EventsWithinAsync(Quiet)).Should().BeEmpty("a library-restricted profile never sees offline titles");
    }

    [Fact]
    public async Task A_deleted_library_is_announced_to_the_profiles_that_could_use_it()
    {
        await using var h = await StartAsync();
        await using var adult   = await OpenAsync(h, h.Adult);
        await using var library = await OpenAsync(h, h.Library);
        await WaitForConnectionsAsync(h, 2);

        var deleted = await h.Accounts.AdminAsync(HttpMethod.Delete, $"/api/media-server/libraries/{h.Catalog.MusicLibraryId}");
        deleted.StatusCode.Should().Be(HttpStatusCode.OK);

        var events = await adult.EventsWithinAsync(TimeSpan.FromSeconds(1.5));
        events.Should().Contain(e => e.Event == "library.changed"
                                     && e.Json!["libraryId"]!.GetValue<int>() == h.Catalog.MusicLibraryId
                                     && e.Json!["removed"] != null && e.Json!["removed"]!.GetValue<bool>());
        events.Should().Contain(e => e.Event == "items.changed" && e.Data == "{\"all\":true}");
        (await library.EventsWithinAsync(Quiet)).Should().BeEmpty("the Kids-only profile never could use the music library");
    }

    [Fact]
    public async Task Opening_more_than_the_cap_closes_the_oldest_stream_of_that_profile_only()
    {
        await using var h = await StartAsync(maxPerUser: 3);
        var streams = new List<EventStreamClient>();
        try
        {
            for (var i = 0; i < 3; i++)
            {
                streams.Add(await OpenAsync(h, h.Adult));
                await WaitForConnectionsAsync(h, i + 1);
            }
            await using var kid = await OpenAsync(h, h.Kid);
            await WaitForConnectionsAsync(h, 4);

            streams.Add(await OpenAsync(h, h.Adult));
            (await streams[0].EndsWithinAsync(Wait)).Should().BeTrue("the oldest stream is closed");
            streams[0].All.Should().NotContain(f => f.Event != null, "closed without an event");
            foreach (var other in streams.Skip(1)) other.Ended.IsCompleted.Should().BeFalse();
            kid.Ended.IsCompleted.Should().BeFalse("other profiles are not affected");
            await WaitForConnectionsAsync(h, 4);
            Hub(h).ConnectionsOf(h.Adult.UserId).Should().Be(3);
        }
        finally
        {
            foreach (var stream in streams) await stream.DisposeAsync();
        }
    }

    [Fact]
    public async Task Revoking_the_device_sends_auth_revoked_device_and_closes_only_that_devices_stream()
    {
        await using var h = await StartAsync();
        await using var adult = await OpenAsync(h, h.Adult);
        await using var kid   = await OpenAsync(h, h.Kid);
        await WaitForConnectionsAsync(h, 2);

        var devices  = await AccountsHarness.JsonAsync(await h.Accounts.AdminAsync(HttpMethod.Get, $"/api/media-server/players/{h.Adult.UserId}/devices"));
        var deviceId = devices["items"]!.AsArray().Single()!["id"]!.GetValue<int>();
        (await h.Accounts.AdminAsync(HttpMethod.Delete, $"/api/media-server/players/{h.Adult.UserId}/devices/{deviceId}")).StatusCode.Should().Be(HttpStatusCode.OK);

        var revoked = await adult.NextEventAsync(Wait);
        revoked!.Event.Should().Be("auth.revoked");
        revoked.Json!["reason"]!.GetValue<string>().Should().Be("device");
        (await adult.EndsWithinAsync(Wait)).Should().BeTrue("the stream closes after auth.revoked");
        (await kid.EventsWithinAsync(Quiet)).Should().BeEmpty();
        await WaitForConnectionsAsync(h, 1);

        // The token is dead for a new stream too.
        await using var again = await OpenAsync(h, h.Adult);
        again.Response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task A_restriction_change_revokes_the_profiles_streams_with_reason_profile_and_a_reminted_token_reconnects()
    {
        await using var h = await StartAsync();
        await using var kid   = await OpenAsync(h, h.Kid);
        await using var adult = await OpenAsync(h, h.Adult);
        await WaitForConnectionsAsync(h, 2);

        (await h.Accounts.AdminAsync(HttpMethod.Put, $"/api/media-server/players/{h.Kid.UserId}", new { maxMovieRank = 0 })).StatusCode.Should().Be(HttpStatusCode.OK);

        var revoked = await kid.NextEventAsync(Wait);
        revoked!.Event.Should().Be("auth.revoked");
        revoked.Json!["reason"]!.GetValue<string>().Should().Be("profile", "the device is still signed in; only the access token ended");
        (await kid.EndsWithinAsync(Wait)).Should().BeTrue();
        (await adult.EventsWithinAsync(Quiet)).Should().BeEmpty();

        var fresh = await h.Accounts.TokenAsync(h.Kid.RefreshToken);
        await using var reconnected = await EventStreamClient.OpenAsync(h.Accounts.Host.Client.BaseAddress!, fresh);
        reconnected.Response.StatusCode.Should().Be(HttpStatusCode.OK);
        await WaitForConnectionsAsync(h, 2);
    }

    [Fact]
    public async Task A_stream_whose_token_runs_out_closes_silently_just_before_expiry_and_a_refreshed_token_reconnects()
    {
        // Pings every 150 ms of real time; the token's 12 h expiry is on the harness's manual clock.
        await using var h = await StartAsync(pingMs: 150);
        await using var adult = await OpenAsync(h, h.Adult);
        await using var kid   = await OpenAsync(h, h.Kid);
        await WaitForConnectionsAsync(h, 2);
        var lifetime = h.Services.GetRequiredService<Snacks.MediaServer.Accounts.PlayerAccountOptions>().AccessTokenLifetime;
        var margin   = h.Services.GetRequiredService<PlayerEventOptions>().ExpiryMargin;

        // Outside the margin: pings keep coming and the stream stays open.
        h.Accounts.Clock.Advance(lifetime - margin - TimeSpan.FromSeconds(10));
        for (var i = 0; i < 3; i++) (await adult.NextAsync(f => f.IsPing, Wait)).Should().NotBeNull();
        (await adult.EndsWithinAsync(Quiet)).Should().BeFalse();

        // Inside the margin: the next ping ends both streams without any event (no auth.revoked, so no sign-in screen).
        h.Accounts.Clock.Advance(TimeSpan.FromSeconds(15));
        (await adult.EndsWithinAsync(Wait)).Should().BeTrue("the stream closes before its token expires");
        (await kid.EndsWithinAsync(Wait)).Should().BeTrue();
        adult.All.Where(f => f.Event != null).Should().BeEmpty("plain expiry is not a revocation");
        kid.All.Where(f => f.Event != null).Should().BeEmpty();
        await WaitForConnectionsAsync(h, 0);

        // The shell refreshes within its 60 s skew; the new token opens a new stream.
        var fresh = await h.Accounts.TokenAsync(h.Adult.RefreshToken);
        await using var reconnected = await EventStreamClient.OpenAsync(h.Accounts.Host.Client.BaseAddress!, fresh);
        reconnected.Response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await reconnected.NextAsync(f => f.IsPing, Wait)).Should().NotBeNull();
        (await reconnected.EndsWithinAsync(Quiet)).Should().BeFalse("a fresh token is far from its expiry");
    }

    [Fact]
    public async Task A_stream_whose_token_was_retired_by_the_per_profile_cap_closes_silently()
    {
        await using var h = await StartAsync(pingMs: 150);
        var options = h.Services.GetRequiredService<Snacks.MediaServer.Accounts.PlayerAccountOptions>();
        await using var adult = await OpenAsync(h, h.Adult);
        await WaitForConnectionsAsync(h, 1);

        // The same device mints the cap's worth of newer tokens for the same profile: the stream's token is retired.
        for (var i = 0; i < options.MaxAccessTokensPerProfile; i++)
        {
            h.Accounts.Clock.Advance(options.TokenRequestRefill);
            await h.Accounts.TokenAsync(h.Adult.RefreshToken);
        }
        (await adult.EndsWithinAsync(Wait)).Should().BeTrue("the next ping finds the token gone");
        adult.All.Where(f => f.Event != null).Should().BeEmpty("a replaced token is not a revocation: no sign-in screen");
        await WaitForConnectionsAsync(h, 0);
    }

    [Fact]
    public async Task Remote_streams_end_when_remote_players_are_turned_off_while_local_streams_stay()
    {
        await using var h = await StartAsync();
        var store    = h.Services.GetRequiredService<Snacks.MediaServer.MediaServerSettingsStore>();
        var settings = store.Current.Clone();
        settings.AllowRemotePlayers = true;
        store.Save(settings);

        await using var remote = await EventStreamClient.OpenAsync(h.Accounts.Host.Client.BaseAddress!, h.Adult.AccessToken, forwardedFor: "203.0.113.9");
        remote.Response.StatusCode.Should().Be(HttpStatusCode.OK, "remote players are allowed (control-panel sign-in is on)");
        await using var local = await OpenAsync(h, h.Adult);
        await WaitForConnectionsAsync(h, 2);

        settings = store.Current.Clone();
        settings.AllowRemotePlayers = false;
        store.Save(settings);

        (await remote.EndsWithinAsync(Wait)).Should().BeTrue("the remote stream ends at once, not at the next 25 s ping");
        remote.All.Where(f => f.Event != null).Should().BeEmpty("the reconnect gets the gate's answer; nobody is signed out");
        (await local.EndsWithinAsync(Quiet)).Should().BeFalse("a local stream is unaffected");
        await WaitForConnectionsAsync(h, 1);

        await using var again = await EventStreamClient.OpenAsync(h.Accounts.Host.Client.BaseAddress!, h.Adult.AccessToken, forwardedFor: "203.0.113.9");
        again.Response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Turning_the_media_server_off_sends_server_disabled_and_closes_every_stream()
    {
        await using var h = await StartAsync();
        await using var adult = await OpenAsync(h, h.Adult);
        await using var kid   = await OpenAsync(h, h.Kid);
        await WaitForConnectionsAsync(h, 2);

        await h.Accounts.SetEnabledAsync(false);
        foreach (var stream in new[] { adult, kid })
        {
            (await stream.NextEventAsync(Wait))!.Event.Should().Be("server.disabled");
            (await stream.EndsWithinAsync(Wait)).Should().BeTrue();
        }
        await WaitForConnectionsAsync(h, 0);

        await using var off = await OpenAsync(h, h.Adult);
        off.Response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await off.Response.Content.ReadAsStringAsync()).Should().Contain("\"server_disabled\"");
    }

    [Fact]
    public async Task Disconnected_and_unread_streams_leave_no_connection_behind_and_never_slow_publishers()
    {
        await using var h = await StartAsync();
        var notifier = h.Services.GetRequiredService<UserStateNotifier>();

        // A client that never reads: thousands of publications return at once.
        await using (var unread = await OpenAsync(h, h.Adult, read: false))
        {
            await WaitForConnectionsAsync(h, 1);
            var payload = new { changed = Enumerable.Range(1, 200).Select(i => new { id = i, userState = new { positionSeconds = i } }), truncated = false, nextEpisode = (object?)null };
            var watch = Stopwatch.StartNew();
            for (var i = 0; i < 5_000; i++) notifier.Publish(h.Adult.UserId, payload);
            watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(10), "a stalled stream never blocks the publisher");
        }
        await WaitForConnectionsAsync(h, 0);

        // Open and drop several streams; every one is forgotten.
        for (var i = 0; i < 5; i++)
        {
            await using var stream = await OpenAsync(h, i % 2 == 0 ? h.Adult : h.Kid);
            (await stream.NextAsync(f => f.Comment == "ok", Wait)).Should().NotBeNull();
        }
        await WaitForConnectionsAsync(h, 0);
        Hub(h).ConnectionsOf(h.Adult.UserId).Should().Be(0);
        Hub(h).ConnectionsOf(h.Kid.UserId).Should().Be(0);
    }

    [Fact]
    public async Task Stopping_the_host_with_open_streams_finishes_promptly()
    {
        var h = await StartAsync();
        var adult = await OpenAsync(h, h.Adult);
        var kid   = await OpenAsync(h, h.Kid);
        await WaitForConnectionsAsync(h, 2);

        var watch = Stopwatch.StartNew();
        await h.DisposeAsync();
        watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(10), "open streams end when the host stops instead of holding shutdown");
        (await adult.EndsWithinAsync(Wait)).Should().BeTrue();
        adult.All.Should().NotContain(f => f.Event == "server.disabled", "a restart is not the media server being turned off");
        await adult.DisposeAsync();
        await kid.DisposeAsync();
    }
}
