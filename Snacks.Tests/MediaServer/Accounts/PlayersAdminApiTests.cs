using System.Net;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Snacks.MediaServer.Data;
using Xunit;

namespace Snacks.Tests.MediaServer.Accounts;

/// <summary>
///     <c>/api/media-server/players…</c> (the Players &amp; households admin API): disabled gate, create/update validation in
///     one envelope message, rating limits as ranks or certifications (explicit <c>null</c> vs omitted), library access,
///     the parental-controls guard (<c>admin_auth_required</c> while control-panel sign-in is off; removals allowed), the
///     not-tamper-proof flag, devices and revoke, delete with confirmation removing everything bottom-up, and no hash in any
///     response. Synthetic names and secrets.
/// </summary>
[Collection("EnvConfigOverrides")]
public sealed class PlayersAdminApiTests
{
    [Fact]
    public async Task While_off_the_players_api_answers_server_disabled()
    {
        await using var h = await AccountsHarness.StartAsync();
        await h.SetEnabledAsync(false);

        foreach (var (method, path) in new[] { (HttpMethod.Get, "/api/media-server/players"), (HttpMethod.Post, "/api/media-server/players"),
                                               (HttpMethod.Delete, "/api/media-server/players/1?confirm=x"), (HttpMethod.Post, "/api/media-server/players/1/sign-out") })
        {
            var response = await h.AdminAsync(method, path, method == HttpMethod.Post ? new { } : null);
            response.StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await AccountsHarness.JsonAsync(response))["error"]!.GetValue<string>().Should().Be("server_disabled");
        }
    }

    [Fact]
    public async Task Create_validates_everything_at_once_and_the_list_carries_the_page_options()
    {
        await using var h = await AccountsHarness.StartAsync();
        var libraryId = await AddLibraryAsync(h, "Family Films");

        var invalid = await h.AdminAsync(HttpMethod.Post, "/api/media-server/players",
            new { username = "x", password = "short", pin = "12", displayName = "", avatarColor = "red", maxMovieRank = 99 });
        invalid.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var message = (await AccountsHarness.JsonAsync(invalid))["message"]!.GetValue<string>();
        message.Should().Contain("Username").And.Contain("Password").And.Contain("PIN").And.Contain("Display name").And.Contain("avatarColor").And.Contain("maxMovieRank");

        await h.CreatePlayerAsync("Parent.One", new { displayName = "Parent One", isHouseholdProfile = true });
        var duplicate = await h.AdminAsync(HttpMethod.Post, "/api/media-server/players", new { username = "PARENT.ONE", password = "long-enough-1" });
        (await AccountsHarness.JsonAsync(duplicate))["message"]!.GetValue<string>().Should().Contain("already in use");

        var list = await AccountsHarness.JsonAsync(await h.AdminAsync(HttpMethod.Get, "/api/media-server/players"));
        list["adminAuthEnabled"]!.GetValue<bool>().Should().BeFalse();
        list["notTamperProof"]!.GetValue<bool>().Should().BeFalse();
        list["ratingCountry"]!.GetValue<string>().Should().Be("US");
        list["ratings"]!["movie"]!.AsArray().Select(r => r!["label"]!.GetValue<string>()).Should().Equal("G", "PG", "PG-13", "R", "NC-17");
        list["ratings"]!["tv"]!.AsArray().Select(r => r!["rank"]!.GetValue<int>()).Should().Equal(0, 7, 8, 10, 14, 17);
        list["libraries"]!.AsArray().Single()!["id"]!.GetValue<int>().Should().Be(libraryId);
        list["rules"]!["pinPattern"]!.GetValue<string>().Should().Be("^[0-9]{4,8}$");
        var player = list["items"]!.AsArray().Single()!.AsObject();
        player["username"]!.GetValue<string>().Should().Be("parent.one");
        player["isHouseholdProfile"]!.GetValue<bool>().Should().BeTrue();
        player["avatar"]!["initials"]!.GetValue<string>().Should().Be("PO");
        player["lastSeenAt"].Should().BeNull();
        player["activeDevices"]!.GetValue<int>().Should().Be(0);
    }

    [Fact]
    public async Task Parental_controls_need_control_panel_sign_in_but_removing_them_does_not()
    {
        await using var h = await AccountsHarness.StartAsync();
        var libraryId = await AddLibraryAsync(h, "Kids");
        var id = (await h.CreatePlayerAsync("kid"))["id"]!.GetValue<int>();

        foreach (var restriction in new object[] { new { maxMovieRank = 8 }, new { maxTvRank = "TV-Y7" }, new { allowUnrated = false },
                                                   new { allLibraries = false, libraryIds = new[] { libraryId } } })
        {
            var refused = await h.AdminAsync(HttpMethod.Put, $"/api/media-server/players/{id}", restriction);
            refused.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            (await AccountsHarness.JsonAsync(refused))["error"]!.GetValue<string>().Should().Be("admin_auth_required");
        }
        (await h.AdminAsync(HttpMethod.Put, $"/api/media-server/players/{id}/pin", new { pin = "2468" })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var create = await h.AdminAsync(HttpMethod.Post, "/api/media-server/players", new { username = "kid2", password = "long-enough-1", maxMovieRank = 8 });
        (await AccountsHarness.JsonAsync(create))["error"]!.GetValue<string>().Should().Be("admin_auth_required");

        await h.EnableAdminAuthAsync();
        var saved = await AccountsHarness.JsonAsync(await h.AdminAsync(HttpMethod.Put, $"/api/media-server/players/{id}",
            new { maxMovieRank = "PG-13", maxTvRank = 10, allowUnrated = false, allLibraries = false, libraryIds = new[] { libraryId } }));
        var player = saved["player"]!;
        player["maxMovieRank"]!.GetValue<int>().Should().Be(13);
        player["maxMovieRating"]!.GetValue<string>().Should().Be("PG-13");
        player["maxTvRating"]!.GetValue<string>().Should().Be("TV-PG");
        player["restricted"]!.GetValue<bool>().Should().BeTrue();
        player["libraryIds"]!.AsArray().Select(l => l!.GetValue<int>()).Should().Equal(libraryId);
        (await h.AdminAsync(HttpMethod.Put, $"/api/media-server/players/{id}/pin", new { pin = "2468" })).StatusCode.Should().Be(HttpStatusCode.OK);

        // Sign-in turned off again: restrictions stay enforced, the page warns, and only removals are accepted.
        await h.DisableAdminAuthAsync();
        (await AccountsHarness.JsonAsync(await h.AdminAsync(HttpMethod.Get, "/api/media-server/players")))["notTamperProof"]!.GetValue<bool>().Should().BeTrue();
        (await h.AdminAsync(HttpMethod.Put, $"/api/media-server/players/{id}", new { maxMovieRank = 17 })).StatusCode.Should().Be(HttpStatusCode.BadRequest, "loosening is still a change to a limit");
        var omitted = await AccountsHarness.JsonAsync(await h.AdminAsync(HttpMethod.Put, $"/api/media-server/players/{id}", new { displayName = "Kiddo" }));
        omitted["player"]!["maxMovieRank"]!.GetValue<int>().Should().Be(13, "an omitted member keeps its value");
        var cleared = await AccountsHarness.JsonAsync(await h.AdminAsync(HttpMethod.Put, $"/api/media-server/players/{id}",
            new { maxMovieRank = (int?)null, allowUnrated = true, allLibraries = true }));
        cleared["player"]!["maxMovieRank"].Should().BeNull("an explicit null removes the limit");
        cleared["player"]!["maxTvRank"]!.GetValue<int>().Should().Be(10);
        cleared["player"]!["libraryIds"]!.AsArray().Should().BeEmpty();
        (await h.AdminAsync(HttpMethod.Delete, $"/api/media-server/players/{id}/pin")).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Library_access_needs_known_libraries_and_at_least_one()
    {
        await using var h = await AccountsHarness.StartAsync();
        await h.EnableAdminAuthAsync();
        var id = (await h.CreatePlayerAsync("limited"))["id"]!.GetValue<int>();

        var none = await h.AdminAsync(HttpMethod.Put, $"/api/media-server/players/{id}", new { allLibraries = false });
        (await AccountsHarness.JsonAsync(none))["message"]!.GetValue<string>().Should().Contain("at least one library");
        var unknown = await h.AdminAsync(HttpMethod.Put, $"/api/media-server/players/{id}", new { allLibraries = false, libraryIds = new[] { 4242 } });
        (await AccountsHarness.JsonAsync(unknown))["message"]!.GetValue<string>().Should().Contain("4242");
        (await h.AdminAsync(HttpMethod.Put, $"/api/media-server/players/{id}", new { libraryIds = "all" })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await h.AdminAsync(HttpMethod.Put, "/api/media-server/players/999", new { displayName = "Nobody" })).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Devices_are_listed_and_revoked_per_player_only()
    {
        await using var h = await AccountsHarness.StartAsync();
        var owner = (await h.CreatePlayerAsync("owner"))["id"]!.GetValue<int>();
        var other = (await h.CreatePlayerAsync("other"))["id"]!.GetValue<int>();
        var tv = await h.LoginAsync("owner", deviceName: "Television");
        await h.LoginAsync("owner", deviceName: "Phone");
        await h.LoginAsync("other", deviceName: "Elsewhere");

        var devices = (await AccountsHarness.JsonAsync(await h.AdminAsync(HttpMethod.Get, $"/api/media-server/players/{owner}/devices")))["items"]!.AsArray();
        devices.Select(d => d!["name"]!.GetValue<string>()).Should().BeEquivalentTo("Television", "Phone");
        devices.Should().OnlyContain(d => d!["active"]!.GetValue<bool>() && d["revokedAt"] == null);
        var tvId = devices.Single(d => d!["name"]!.GetValue<string>() == "Television")!["id"]!.GetValue<int>();

        (await h.AdminAsync(HttpMethod.Delete, $"/api/media-server/players/{other}/devices/{tvId}")).StatusCode.Should().Be(HttpStatusCode.NotFound, "a device of another player");
        var detail = await AccountsHarness.JsonAsync(await h.AdminAsync(HttpMethod.Delete, $"/api/media-server/players/{owner}/devices/{tvId}"));
        detail["devices"]!.AsArray().Single(d => d!["id"]!.GetValue<int>() == tvId)!["active"]!.GetValue<bool>().Should().BeFalse();
        detail["counts"]!["activeDevices"]!.GetValue<int>().Should().Be(1);
        detail["player"]!["activeDevices"]!.GetValue<int>().Should().Be(1);
        detail["player"]!["lastSeenAt"].Should().NotBeNull();
        (await h.ProfilesStatusAsync(tv.RefreshToken)).Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Delete_needs_the_username_and_removes_the_profile_bottom_up()
    {
        await using var h = await AccountsHarness.StartAsync();
        var leaving = (await h.CreatePlayerAsync("leaving", new { isHouseholdProfile = true }))["id"]!.GetValue<int>();
        var staying = (await h.CreatePlayerAsync("staying", new { isHouseholdProfile = true }))["id"]!.GetValue<int>();
        var shared  = await h.LoginAsync("leaving", deviceName: "Shared TV");
        var stayingToken = await h.TokenAsync(shared.RefreshToken, staying); // staying switched to on leaving's device
        var own = await h.LoginAsync("staying", deviceName: "Own");

        int itemId, sharedDeviceId;
        await using (var db = await PlayerAuthApiTests.Db(h))
        {
            var item = new CatalogItem { Type = CatalogItemType.Movie, Title = "Some Film", SortTitle = "some film", NormalizedTitle = "some film", AddedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
            db.CatalogItems.Add(item);
            await db.SaveChangesAsync();
            itemId = item.Id;
            sharedDeviceId = (await db.PlayerDevices.SingleAsync(d => d.Name == "Shared TV")).Id;
            db.UserItemStates.AddRange(new UserItemState { PlayerUserId = leaving, CatalogItemId = itemId, PositionSeconds = 30, UpdatedAt = DateTime.UtcNow },
                                       new UserItemState { PlayerUserId = staying, CatalogItemId = itemId, InMyList = true, UpdatedAt = DateTime.UtcNow });
            db.PlaybackHistory.AddRange(
                new PlaybackHistory { PlayerUserId = leaving, CatalogItemId = itemId, TitleSnapshot = "Some Film", DeviceId = sharedDeviceId, StartedAt = DateTime.UtcNow },
                new PlaybackHistory { PlayerUserId = staying, CatalogItemId = itemId, TitleSnapshot = "Some Film", DeviceId = sharedDeviceId, StartedAt = DateTime.UtcNow });
            await db.SaveChangesAsync();
        }

        var preview = await AccountsHarness.JsonAsync(await h.AdminAsync(HttpMethod.Get, $"/api/media-server/players/{leaving}"));
        preview["counts"]!.ToJsonString().Should().Be("""{"devices":1,"activeDevices":1,"itemStates":1,"history":1}""");

        var unconfirmed = await h.AdminAsync(HttpMethod.Delete, $"/api/media-server/players/{leaving}");
        unconfirmed.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await AccountsHarness.JsonAsync(unconfirmed))["message"]!.GetValue<string>().Should().Contain("confirm=leaving");
        (await h.AdminAsync(HttpMethod.Delete, $"/api/media-server/players/{leaving}?confirm=staying")).StatusCode.Should().Be(HttpStatusCode.BadRequest);

        var deleted = await AccountsHarness.JsonAsync(await h.AdminAsync(HttpMethod.Delete, $"/api/media-server/players/{leaving}?confirm=LEAVING"));
        deleted.ToJsonString().Should().Be($$$"""{"id":{{{leaving}}},"deleted":true,"removed":{"devices":1,"activeDevices":1,"itemStates":1,"history":1}}""");

        await using (var db = await PlayerAuthApiTests.Db(h))
        {
            (await db.PlayerUsers.AnyAsync(u => u.Id == leaving)).Should().BeFalse();
            (await db.PlayerDevices.AnyAsync(d => d.Id == sharedDeviceId)).Should().BeFalse();
            (await db.UserItemStates.Select(s => s.PlayerUserId).ToListAsync()).Should().Equal(staying);
            var history = await db.PlaybackHistory.SingleAsync();
            history.PlayerUserId.Should().Be(staying);
            history.DeviceId.Should().BeNull("the other profile's history keeps its row; the deleted device is cleared");
            (await db.PlayerAccessTokens.AnyAsync(t => t.PlayerDeviceId == sharedDeviceId)).Should().BeFalse();
            PlayerAuthApiTests.AssertNoSecretsReturned(h, db);
        }
        (await h.MeStatusAsync(stayingToken)).Should().Be(HttpStatusCode.Unauthorized, "a token minted on the deleted profile's device dies with it");
        (await h.MeStatusAsync(own.AccessToken!)).Should().Be(HttpStatusCode.OK);
        (await h.AdminAsync(HttpMethod.Get, $"/api/media-server/players/{leaving}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Password_reset_rejects_short_passwords_and_the_new_one_signs_in()
    {
        await using var h = await AccountsHarness.StartAsync();
        var id = (await h.CreatePlayerAsync("reset-me"))["id"]!.GetValue<int>();

        (await h.AdminAsync(HttpMethod.Put, $"/api/media-server/players/{id}/password", new { password = "short" })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await h.AdminAsync(HttpMethod.Put, $"/api/media-server/players/{id}/password", new { password = "brand-new-pass-3" })).StatusCode.Should().Be(HttpStatusCode.OK);

        (await h.LoginAsync("reset-me", "brand-new-pass-3")).AccessToken.Should().NotBeNull();
        await using var db = await PlayerAuthApiTests.Db(h);
        PlayerAuthApiTests.AssertNoSecretsReturned(h, db);
    }

    private static async Task<int> AddLibraryAsync(AccountsHarness h, string name)
    {
        await using var db = await PlayerAuthApiTests.Db(h);
        var library = new Library { Name = name, Kind = LibraryKind.Video, FoldersJson = "[]", CreatedAt = DateTime.UtcNow };
        db.Libraries.Add(library);
        await db.SaveChangesAsync();
        return library.Id;
    }
}
