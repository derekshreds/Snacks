using System.Net;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Snacks.MediaServer.Data;
using Xunit;

namespace Snacks.Tests.MediaServer.Accounts;

/// <summary>
///     The token invalidation matrix: after each security-relevant change, the <b>next</b> request fails at once on exactly
///     the right tokens (the validation cache TTL is one hour here, so nothing passes by waiting) and every other token keeps
///     working. World: household profiles X (devices D1, D2) and Y (devices D3, D4 — D4 switched to X), and an unrelated
///     profile Z (D5). Every token is validated once first so it sits in the cache. Synthetic names and secrets.
/// </summary>
[Collection("EnvConfigOverrides")]
public sealed class TokenInvalidationMatrixTests
{
    private const HttpStatusCode Ok   = HttpStatusCode.OK;
    private const HttpStatusCode Gone = HttpStatusCode.Unauthorized;

    public static TheoryData<string> Changes => new()
    {
        "displayName", "maxMovieRank", "maxTvRank", "allowUnrated", "libraryAccess", "householdFlag", "pinSet",
        "password", "disable", "delete", "signOutEverywhere", "deviceRevoke", "logout", "profileSwitch", "expiry",
    };

    [Theory]
    [MemberData(nameof(Changes))]
    public async Task The_next_request_fails_at_once_on_exactly_the_affected_tokens(string change)
    {
        await using var h = await AccountsHarness.StartAsync();
        var w = await World.BuildAsync(h);

        // Warm the cache: every access token validated once.
        foreach (var (name, token) in w.Access) (await h.MeStatusAsync(token)).Should().Be(Ok, name);

        var expectedAccess  = w.Access.Keys.ToDictionary(name => name, _ => Ok);
        var expectedRefresh = w.Refresh.Keys.ToDictionary(name => name, _ => Ok);
        void AccessGone(params string[] names) { foreach (var name in names) expectedAccess[name] = Gone; }
        void RefreshGone(params string[] names) { foreach (var name in names) expectedRefresh[name] = Gone; }

        switch (change)
        {
            case "displayName":
                await Admin(h, HttpMethod.Put, $"players/{w.X}", new { displayName = "Renamed" });
                break;
            case "maxMovieRank":
                await Admin(h, HttpMethod.Put, $"players/{w.X}", new { maxMovieRank = 13 });
                AccessGone("x@D1", "x@D2", "x@D4");
                break;
            case "maxTvRank":
                await Admin(h, HttpMethod.Put, $"players/{w.X}", new { maxTvRank = "TV-PG" });
                AccessGone("x@D1", "x@D2", "x@D4");
                break;
            case "allowUnrated":
                await Admin(h, HttpMethod.Put, $"players/{w.X}", new { allowUnrated = false });
                AccessGone("x@D1", "x@D2", "x@D4");
                break;
            case "libraryAccess":
                await Admin(h, HttpMethod.Put, $"players/{w.X}", new { allLibraries = false, libraryIds = new[] { w.LibraryId } });
                AccessGone("x@D1", "x@D2", "x@D4");
                break;
            case "householdFlag":
                await Admin(h, HttpMethod.Put, $"players/{w.X}", new { isHouseholdProfile = false });
                AccessGone("x@D1", "x@D2", "x@D4");
                break;
            case "pinSet":
                await Admin(h, HttpMethod.Put, $"players/{w.X}/pin", new { pin = "1357" });
                AccessGone("x@D1", "x@D2", "x@D4");
                break;
            case "password":
                await Admin(h, HttpMethod.Put, $"players/{w.X}/password", new { password = "a-new-password-2" });
                AccessGone("x@D1", "x@D2", "x@D4");
                RefreshGone("D1", "D2");
                break;
            case "disable":
                await Admin(h, HttpMethod.Put, $"players/{w.X}", new { enabled = false });
                AccessGone("x@D1", "x@D2", "x@D4");
                RefreshGone("D1", "D2");
                break;
            case "delete":
                await Admin(h, HttpMethod.Delete, $"players/{w.X}?confirm=x-profile");
                AccessGone("x@D1", "x@D2", "x@D4");
                RefreshGone("D1", "D2");
                break;
            case "signOutEverywhere":
                await Admin(h, HttpMethod.Post, $"players/{w.X}/sign-out");
                AccessGone("x@D1", "x@D2", "x@D4");
                RefreshGone("D1", "D2");
                break;
            case "deviceRevoke":
                await Admin(h, HttpMethod.Delete, $"players/{w.X}/devices/{w.DeviceIds["D1"]}");
                AccessGone("x@D1");
                RefreshGone("D1");
                break;
            case "logout":
                (await h.SendAsync(HttpMethod.Post, "auth/logout", w.Refresh["D2"])).StatusCode.Should().Be(HttpStatusCode.NoContent);
                AccessGone("x@D2");
                RefreshGone("D2");
                break;
            case "profileSwitch":
                (await h.MeStatusAsync(await h.TokenAsync(w.Refresh["D3"], w.X))).Should().Be(Ok, "the switched-to profile works on D3");
                AccessGone("y@D3");
                break;
            case "expiry":
                h.Clock.Advance(TimeSpan.FromHours(12));
                AccessGone(w.Access.Keys.ToArray());
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(change));
        }

        foreach (var (name, token) in w.Access)
            (await h.MeStatusAsync(token)).Should().Be(expectedAccess[name], $"{change}: access token {name}");
        foreach (var (name, token) in w.Refresh)
            (await h.ProfilesStatusAsync(token)).Should().Be(expectedRefresh[name], $"{change}: refresh token of {name}");

        // Where X's device survived, a fresh token for X can be minted again (and reflects the change).
        if (expectedRefresh["D1"] == Ok && change is not "pinSet" and not "delete")
            (await h.MeStatusAsync(await h.TokenAsync(w.Refresh["D1"]))).Should().Be(Ok, $"{change}: D1 can re-mint X");
        if (change == "pinSet")
            (await h.SendAsync(HttpMethod.Post, "auth/token", body: new { refreshToken = w.Refresh["D1"] })).StatusCode
                .Should().Be(HttpStatusCode.Forbidden, "X now needs its PIN");
        if (change == "householdFlag")
            (await h.SendAsync(HttpMethod.Post, "auth/token", body: new { refreshToken = w.Refresh["D4"], profileId = w.X })).StatusCode
                .Should().Be(HttpStatusCode.Forbidden, "Y's household device can no longer switch to X");
        if (change is "disable" or "password" or "delete")
            (await h.SendAsync(HttpMethod.Post, "auth/login", body: new { username = "x-profile", password = AccountsHarness.Password })).StatusCode
                .Should().Be(Gone, "the old password no longer signs X in");
    }

    [Fact]
    public async Task Changing_or_clearing_a_pin_invalidates_tokens_and_switches_the_unlock_rule()
    {
        await using var h = await AccountsHarness.StartAsync();
        await h.EnableAdminAuthAsync();
        var kid = (await h.CreatePlayerAsync("kid", new { pin = "2468" }))["id"]!.GetValue<int>();
        var device = await h.LoginAsync("kid");
        var token  = await h.TokenAsync(device.RefreshToken, pin: "2468");
        (await h.MeStatusAsync(token)).Should().Be(Ok);

        await Admin(h, HttpMethod.Put, $"players/{kid}/pin", new { pin = "3579" });
        (await h.MeStatusAsync(token)).Should().Be(Gone);
        (await h.SendAsync(HttpMethod.Post, "auth/token", body: new { refreshToken = device.RefreshToken, pin = "2468" })).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        token = await h.TokenAsync(device.RefreshToken, pin: "3579");
        (await h.MeStatusAsync(token)).Should().Be(Ok);

        await Admin(h, HttpMethod.Delete, $"players/{kid}/pin");
        (await h.MeStatusAsync(token)).Should().Be(Gone);
        (await h.MeStatusAsync(await h.TokenAsync(device.RefreshToken))).Should().Be(Ok, "no PIN needed any more");
        (await h.ProfilesStatusAsync(device.RefreshToken)).Should().Be(Ok, "a PIN change never signs the device out");
    }

    [Fact]
    public async Task Refresh_tokens_slide_for_ninety_days_and_device_writes_happen_at_most_hourly()
    {
        await using var h = await AccountsHarness.StartAsync();
        await h.CreatePlayerAsync("traveller");
        var device = await h.LoginAsync("traveller");
        DateTime LastSeen()
        {
            using var db = PlayerAuthApiTests.Db(h).GetAwaiter().GetResult();
            return db.PlayerDevices.AsNoTracking().Single().LastSeenAt;
        }
        var signedIn = LastSeen();

        h.Clock.Advance(TimeSpan.FromMinutes(30));
        await h.TokenAsync(device.RefreshToken);
        LastSeen().Should().Be(signedIn, "no device write within the hour");

        h.Clock.Advance(TimeSpan.FromDays(80));
        var token = await h.TokenAsync(device.RefreshToken);
        LastSeen().Should().BeAfter(signedIn.AddDays(80));
        (await h.MeStatusAsync(token)).Should().Be(Ok);

        h.Clock.Advance(TimeSpan.FromDays(15)); // day 95: alive because it was used on day 80
        token = await h.TokenAsync(device.RefreshToken);
        (await h.MeStatusAsync(token)).Should().Be(Ok);

        h.Clock.Advance(TimeSpan.FromHours(11));
        (await h.MeStatusAsync(token)).Should().Be(Ok);
        h.Clock.Advance(TimeSpan.FromHours(1));
        (await h.MeStatusAsync(token)).Should().Be(Gone, "access tokens last 12 hours");

        h.Clock.Advance(TimeSpan.FromDays(91)); // unused for more than 90 days
        (await h.SendAsync(HttpMethod.Post, "auth/token", body: new { refreshToken = device.RefreshToken })).StatusCode.Should().Be(Gone);
        (await h.ProfilesStatusAsync(device.RefreshToken)).Should().Be(Gone);
    }

    [Fact]
    public async Task The_sweep_removes_expired_tokens_and_long_dead_devices_only()
    {
        await using var h = await AccountsHarness.StartAsync();
        var id = (await h.CreatePlayerAsync("sweeper"))["id"]!.GetValue<int>();
        var revoked = await h.LoginAsync("sweeper", deviceName: "Old phone");
        var live    = await h.LoginAsync("sweeper", deviceName: "Television");
        (await h.SendAsync(HttpMethod.Post, "auth/logout", revoked.RefreshToken)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        int itemId;
        await using (var db = await PlayerAuthApiTests.Db(h))
        {
            var item = new CatalogItem { Type = CatalogItemType.Movie, Title = "Film", SortTitle = "film", NormalizedTitle = "film", AddedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
            db.CatalogItems.Add(item);
            await db.SaveChangesAsync();
            itemId = item.Id;
            var oldDevice = await db.PlayerDevices.SingleAsync(d => d.Name == "Old phone");
            db.PlaybackHistory.Add(new PlaybackHistory { PlayerUserId = id, CatalogItemId = itemId, TitleSnapshot = "Film", DeviceId = oldDevice.Id, StartedAt = DateTime.UtcNow });
            await db.SaveChangesAsync();
        }
        var worker = h.Services.GetServices<Microsoft.Extensions.Hosting.IHostedService>().OfType<Snacks.MediaServer.Accounts.PlayerAccountMaintenanceWorker>().Single();

        (await worker.SweepAsync(CancellationToken.None)).Should().Be((0, 0), "nothing has expired yet");

        h.Clock.Advance(TimeSpan.FromDays(31));
        (await h.TokenAsync(live.RefreshToken)).Should().StartWith("snpa_"); // keeps the television alive
        var (tokens, devices) = await worker.SweepAsync(CancellationToken.None);
        tokens.Should().Be(1, "the television's first access token expired long ago");
        devices.Should().Be(1, "the phone was signed out more than 30 days ago");

        await using (var db = await PlayerAuthApiTests.Db(h))
        {
            (await db.PlayerDevices.Select(d => d.Name).ToListAsync()).Should().Equal("Television");
            (await db.PlaybackHistory.SingleAsync()).DeviceId.Should().BeNull("history survives its device");
            (await db.PlayerAccessTokens.CountAsync()).Should().Be(1);
        }
    }

    /******************************************************************
     *  Helpers
     ******************************************************************/

    private static async Task Admin(AccountsHarness h, HttpMethod method, string path, object? body = null)
    {
        var response = await h.AdminAsync(method, "/api/media-server/" + path, body);
        response.StatusCode.Should().Be(Ok, await response.Content.ReadAsStringAsync());
    }

    /// <summary> The matrix world (control-panel sign-in on, so parental controls can be saved). </summary>
    private sealed class World
    {
        public int X, Y, Z, LibraryId;
        public Dictionary<string, string> Access  { get; } = new();
        public Dictionary<string, string> Refresh { get; } = new();
        public Dictionary<string, int> DeviceIds  { get; } = new();

        public static async Task<World> BuildAsync(AccountsHarness h)
        {
            await h.EnableAdminAuthAsync();
            var w = new World();
            await using (var db = await PlayerAuthApiTests.Db(h))
            {
                var library = new Library { Name = "Family", Kind = LibraryKind.Video, FoldersJson = "[]", CreatedAt = DateTime.UtcNow };
                db.Libraries.Add(library);
                await db.SaveChangesAsync();
                w.LibraryId = library.Id;
            }
            w.X = (await h.CreatePlayerAsync("x-profile", new { isHouseholdProfile = true }))["id"]!.GetValue<int>();
            w.Y = (await h.CreatePlayerAsync("y-profile", new { isHouseholdProfile = true }))["id"]!.GetValue<int>();
            w.Z = (await h.CreatePlayerAsync("z-profile"))["id"]!.GetValue<int>();

            var d1 = await h.LoginAsync("x-profile", deviceName: "D1");
            var d2 = await h.LoginAsync("x-profile", deviceName: "D2");
            var d3 = await h.LoginAsync("y-profile", deviceName: "D3");
            var d4 = await h.LoginAsync("y-profile", deviceName: "D4");
            var d5 = await h.LoginAsync("z-profile", deviceName: "D5");
            w.Access["x@D1"] = d1.AccessToken!;
            w.Access["x@D2"] = d2.AccessToken!;
            w.Access["y@D3"] = d3.AccessToken!;
            w.Access["x@D4"] = await h.TokenAsync(d4.RefreshToken, w.X); // household switch on Y's device
            w.Access["z@D5"] = d5.AccessToken!;
            (w.Refresh["D1"], w.Refresh["D2"], w.Refresh["D3"], w.Refresh["D4"], w.Refresh["D5"])
                = (d1.RefreshToken, d2.RefreshToken, d3.RefreshToken, d4.RefreshToken, d5.RefreshToken);

            await using (var db = await PlayerAuthApiTests.Db(h))
                foreach (var device in await db.PlayerDevices.AsNoTracking().ToListAsync())
                    w.DeviceIds[device.Name] = device.Id;
            return w;
        }
    }
}
