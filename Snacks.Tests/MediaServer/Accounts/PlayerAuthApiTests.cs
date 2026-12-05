using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Snacks.MediaServer;
using Snacks.MediaServer.Accounts;
using Snacks.MediaServer.Data;
using Snacks.Services;
using Snacks.Tests.MediaServer.Accounts;
using Xunit;
using static Snacks.Tests.MediaServer.Accounts.MediaSettingsApi;

namespace Snacks.Tests.MediaServer.Accounts;

/// <summary>
///     The sign-in API through the real pipeline (Kestrel loopback, AuthMiddleware, the player gate,
///     MVC): login / token / logout / profiles / me / preferences, household profiles, PIN flow and throttling, the refresh
///     token checked before any PIN hashing, login throttles per address and per username, the login semaphore, the device
///     cap, rehash on an older iteration count, no hash ever leaving the server, and a saved sign-in lifetime, PIN lockout or token
///     budget applying at the next token or attempt. Names and secrets are synthetic.
/// </summary>
[Collection("EnvConfigOverrides")]
public sealed class PlayerAuthApiTests
{
    /******************************************************************
     *  Sign-in
     ******************************************************************/

    [Fact]
    public async Task A_profile_without_a_pin_signs_in_and_uses_its_access_token()
    {
        await using var h = await AccountsHarness.StartAsync();
        var created = await h.CreatePlayerAsync("alex", new { displayName = "Alex Rivers", avatarColor = "#2BB673" });

        var login = await h.LoginAsync("  ALEX ");

        login.RefreshToken.Should().StartWith("snpr_").And.HaveLength(5 + 43);
        login.AccessToken.Should().StartWith("snpa_").And.HaveLength(5 + 43);
        login.Body["householdScoped"]!.GetValue<bool>().Should().BeFalse();
        DateTime.Parse(login.Body["expiresAt"]!.GetValue<string>()).ToUniversalTime()
            .Should().BeCloseTo(h.Clock.GetUtcNow().UtcDateTime.AddHours(12), TimeSpan.FromSeconds(1));
        var user = login.Body["user"]!.AsObject();
        user["id"]!.GetValue<int>().Should().Be(created["id"]!.GetValue<int>());
        user["username"]!.GetValue<string>().Should().Be("alex");
        user["displayName"]!.GetValue<string>().Should().Be("Alex Rivers");
        user["hasPin"]!.GetValue<bool>().Should().BeFalse();
        user["restricted"]!.GetValue<bool>().Should().BeFalse();
        user["avatar"]!["color"]!.GetValue<string>().Should().Be("#2bb673");
        user["avatar"]!["initials"]!.GetValue<string>().Should().Be("AR");

        var me = await h.SendAsync(HttpMethod.Get, "me", login.AccessToken);
        me.StatusCode.Should().Be(HttpStatusCode.OK);
        (await AccountsHarness.JsonAsync(me))["username"]!.GetValue<string>().Should().Be("alex");

        (await h.SendAsync(HttpMethod.Get, "me", login.RefreshToken)).StatusCode.Should().Be(HttpStatusCode.Unauthorized, "refresh tokens are not access tokens");
        (await h.SendAsync(HttpMethod.Get, "profiles", login.AccessToken)).StatusCode.Should().Be(HttpStatusCode.Unauthorized, "access tokens are not refresh tokens");
        (await h.SendAsync(HttpMethod.Get, "me")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        var profiles = await AccountsHarness.JsonAsync(await h.SendAsync(HttpMethod.Get, "profiles", login.RefreshToken));
        profiles["items"]!.AsArray().Select(p => p!["username"]!.GetValue<string>()).Should().Equal("alex");

        await using var db = await Db(h);
        var device = await db.PlayerDevices.SingleAsync();
        device.Name.Should().Be("Test device");
        device.Platform.Should().Be("linux");
        device.RefreshTokenHash.Should().Be(PlayerTokenFormat.Hash(login.RefreshToken)).And.NotBe(login.RefreshToken);
        (await db.PlayerAccessTokens.SingleAsync()).TokenHash.Should().Be(PlayerTokenFormat.Hash(login.AccessToken!));
        AssertNoSecretsReturned(h, db);
    }

    [Fact]
    public async Task Wrong_unknown_and_disabled_credentials_all_answer_401_after_a_full_hash()
    {
        await using var h = await AccountsHarness.StartAsync();
        await h.CreatePlayerAsync("sam");
        await h.CreatePlayerAsync("off", new { enabled = false });
        h.Hasher.VerifyPassword("warm", null); // build the dummy hash outside the measured calls

        foreach (var (username, password) in new[] { ("sam", "wrong-password"), ("nobody", "whatever-1"), ("off", AccountsHarness.Password) })
        {
            var before   = h.Hasher.Calls;
            var response = await h.SendAsync(HttpMethod.Post, "auth/login", body: new { username, password, deviceName = "d", platform = "linux" });
            response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
            response.Headers.WwwAuthenticate.ToString().Should().Be("Bearer");
            var error = await AccountsHarness.JsonAsync(response);
            error["error"]!.GetValue<string>().Should().Be("unauthorized");
            error["message"]!.GetValue<string>().Should().Be("The username or password is incorrect.");
            h.Hasher.Calls.Should().Be(before + 1, $"{username}: exactly one PBKDF2 comparison, whether or not the user exists");
            h.Hasher.Iterations[^1].Should().Be(h.Services.GetRequiredService<PlayerCredentialHashOptions>().PasswordIterations);
        }

        (await h.SendAsync(HttpMethod.Post, "auth/login", body: new { username = "sam" })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await h.SendAsync(HttpMethod.Post, "auth/login")).StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task A_password_stored_with_an_older_iteration_count_is_rehashed_at_sign_in()
    {
        await using var h = await AccountsHarness.StartAsync();
        var id = (await h.CreatePlayerAsync("legacy"))["id"]!.GetValue<int>();
        var older = new Pbkdf2PlayerCredentialHasher(new PlayerCredentialHashOptions { PasswordIterations = 1_000, MinimumIterations = 500 })
            .HashPassword(AccountsHarness.Password);
        await using (var db = await Db(h))
            await db.PlayerUsers.Where(u => u.Id == id).ExecuteUpdateAsync(set => set.SetProperty(u => u.PasswordHash, older));

        await h.LoginAsync("legacy");

        await using (var db = await Db(h))
        {
            var stored = await db.PlayerUsers.Where(u => u.Id == id).Select(u => new { u.PasswordHash, u.Version }).SingleAsync();
            stored.PasswordHash.Should().StartWith("pbkdf2-sha256.2000.").And.NotBe(older);
            stored.Version.Should().Be(0, "a rehash of the same password is not a security change");
        }
        (await h.LoginAsync("legacy")).AccessToken.Should().NotBeNull("the rehashed password still verifies");
    }

    [Fact]
    public async Task The_device_cap_answers_409_device_limit_with_the_devices()
    {
        await using var h = await AccountsHarness.StartAsync(o => o.MaxDevicesPerUser = 2);
        await h.CreatePlayerAsync("busy");
        var first = await h.LoginAsync("busy", deviceName: "Living room");
        await h.LoginAsync("busy", deviceName: "Laptop");

        var refused = await h.SendAsync(HttpMethod.Post, "auth/login", body: new { username = "busy", password = AccountsHarness.Password, deviceName = "Tablet", platform = "linux" });

        refused.StatusCode.Should().Be(HttpStatusCode.Conflict);
        var error = await AccountsHarness.JsonAsync(refused);
        error["error"]!.GetValue<string>().Should().Be("device_limit");
        var devices = error["devices"]!.AsArray();
        devices.Select(d => d!["name"]!.GetValue<string>()).Should().BeEquivalentTo("Living room", "Laptop");
        devices[0]!.AsObject().Select(p => p.Key).Should().BeEquivalentTo("id", "name", "platform", "createdAt", "lastSeenAt");

        (await h.SendAsync(HttpMethod.Post, "auth/logout", first.RefreshToken)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await h.LoginAsync("busy", deviceName: "Tablet")).AccessToken.Should().NotBeNull("a signed-out device frees its slot");
    }

    /******************************************************************
     *  Throttles and the login semaphore
     ******************************************************************/

    [Fact]
    public async Task Failed_sign_ins_are_throttled_per_username_and_per_address_with_retry_after()
    {
        await using var h = await AccountsHarness.StartAsync();
        await h.CreatePlayerAsync("target");
        await h.CreatePlayerAsync("other");

        // Per username, from three different addresses.
        for (var i = 0; i < 3; i++)
            (await Login(h, "target", "wrong-password", $"192.168.7.{10 + i}")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        var locked = await Login(h, "target", AccountsHarness.Password, "192.168.7.99");
        locked.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        var error = await AccountsHarness.JsonAsync(locked);
        error["error"]!.GetValue<string>().Should().Be("too_many_attempts");
        error["retryAfterSeconds"]!.GetValue<int>().Should().Be(5);
        locked.Headers.RetryAfter!.Delta.Should().Be(TimeSpan.FromSeconds(5));
        (await Login(h, "other", AccountsHarness.Password, "192.168.7.99")).StatusCode.Should().Be(HttpStatusCode.OK, "other usernames are unaffected");

        h.Clock.Advance(TimeSpan.FromSeconds(5));
        (await Login(h, "target", AccountsHarness.Password, "192.168.7.99")).StatusCode.Should().Be(HttpStatusCode.OK);

        // Per address, across usernames (the right-most X-Forwarded-For entry from a trusted proxy — loopback here).
        foreach (var name in new[] { "guess-a", "guess-b", "guess-c" })
            (await Login(h, name, "wrong-password", "10.0.0.5")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await Login(h, "other", AccountsHarness.Password, "10.0.0.5")).StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        (await Login(h, "other", AccountsHarness.Password, "10.0.0.6")).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_busy_login_semaphore_answers_503_capacity_without_consuming_attempts()
    {
        await using var h = await AccountsHarness.StartAsync(o => { o.HashConcurrency = 1; o.HashMaxWait = TimeSpan.FromMilliseconds(100); });
        await h.CreatePlayerAsync("patient");
        var gate = h.Services.GetRequiredService<PlayerHashGate>();

        using (var held = await gate.TryEnterAsync(CancellationToken.None))
        {
            held.Should().NotBeNull();
            for (var i = 0; i < 5; i++)
            {
                var busy = await h.SendAsync(HttpMethod.Post, "auth/login", body: new { username = "patient", password = AccountsHarness.Password, deviceName = "d", platform = "linux" });
                busy.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
                var error = await AccountsHarness.JsonAsync(busy);
                error["error"]!.GetValue<string>().Should().Be("capacity");
                error["retryAfterSeconds"]!.GetValue<int>().Should().Be(2);
                busy.Headers.RetryAfter!.Delta.Should().Be(TimeSpan.FromSeconds(2));
            }
        }

        (await h.LoginAsync("patient")).AccessToken.Should().NotBeNull("capacity refusals never count as failed attempts");
    }

    /******************************************************************
     *  PIN profiles and household profiles
     ******************************************************************/

    [Fact]
    public async Task A_pin_profile_gets_no_access_token_at_sign_in_and_unlocks_with_its_pin()
    {
        await using var h = await AccountsHarness.StartAsync();
        await h.EnableAdminAuthAsync();
        await h.CreatePlayerAsync("kid", new { pin = "2468", maxMovieRank = 8 });

        var login = await h.LoginAsync("kid");
        login.AccessToken.Should().BeNull();
        login.Body["expiresAt"]!.Should().BeNull();
        login.Body["user"]!["hasPin"]!.GetValue<bool>().Should().BeTrue();
        login.Body["user"]!["restricted"]!.GetValue<bool>().Should().BeTrue();

        var required = await h.SendAsync(HttpMethod.Post, "auth/token", body: new { refreshToken = login.RefreshToken });
        required.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await AccountsHarness.JsonAsync(required))["error"]!.GetValue<string>().Should().Be("pin_required");

        var token = await h.TokenAsync(login.RefreshToken, pin: "2468");
        (await h.MeStatusAsync(token)).Should().Be(HttpStatusCode.OK);
        await using var db = await Db(h);
        (await db.PlayerAccessTokens.SingleAsync()).PinVerified.Should().BeTrue();
    }

    [Fact]
    public async Task A_pin_profile_tells_players_how_long_its_pin_is_and_a_pin_from_before_is_learnt_at_its_next_unlock()
    {
        await using var h = await AccountsHarness.StartAsync();
        await h.EnableAdminAuthAsync();
        var kid = (await h.CreatePlayerAsync("kid", new { pin = "246810" }))["id"]!.GetValue<int>();
        (await h.LoginAsync("kid")).Body["user"]!["pinLength"]!.GetValue<int>().Should().Be(6, "the pad unlocks at its sixth digit");

        // A PIN set before the length was kept: no length until it unlocks once.
        await using (var db = await Db(h))
            await db.PlayerUsers.Where(u => u.Id == kid).ExecuteUpdateAsync(set => set.SetProperty(u => u.PinLength, (int?)null));
        var again = await h.LoginAsync("kid");
        again.Body["user"]!["pinLength"].Should().BeNull("unknown: the player keeps its Unlock key");
        var unlocked = await h.SendAsync(HttpMethod.Post, "auth/token", body: new { refreshToken = again.RefreshToken, pin = "246810" });
        unlocked.StatusCode.Should().Be(HttpStatusCode.OK);
        (await AccountsHarness.JsonAsync(unlocked))["user"]!["pinLength"]!.GetValue<int>().Should().Be(6, "learnt from the PIN just checked");
        await using (var db = await Db(h))
            (await db.PlayerUsers.SingleAsync(u => u.Id == kid)).PinLength.Should().Be(6);

        // A new PIN brings its own length; no PIN, no length.
        (await h.AdminAsync(HttpMethod.Put, $"/api/media-server/players/{kid}/pin", new { pin = "1357" })).IsSuccessStatusCode.Should().BeTrue();
        (await h.LoginAsync("kid")).Body["user"]!["pinLength"]!.GetValue<int>().Should().Be(4);
        (await h.AdminAsync(HttpMethod.Delete, $"/api/media-server/players/{kid}/pin")).IsSuccessStatusCode.Should().BeTrue();
        var open = (await h.LoginAsync("kid")).Body["user"]!;
        open["hasPin"]!.GetValue<bool>().Should().BeFalse();
        open["pinLength"].Should().BeNull();
    }

    [Fact]
    public async Task The_refresh_token_is_checked_before_any_pin_hashing_and_wrong_pins_back_off()
    {
        await using var h = await AccountsHarness.StartAsync();
        await h.EnableAdminAuthAsync();
        var kid = (await h.CreatePlayerAsync("kid", new { pin = "2468", isHouseholdProfile = true }))["id"]!.GetValue<int>();
        await h.CreatePlayerAsync("parent", new { isHouseholdProfile = true });
        var device = await h.LoginAsync("parent", deviceName: "Television");
        var other  = await h.LoginAsync("parent", deviceName: "Laptop");

        var before  = h.Hasher.Calls;
        var unknown = await h.SendAsync(HttpMethod.Post, "auth/token", body: new { refreshToken = PlayerTokenFormat.NewRefreshToken(), profileId = kid, pin = "1111" });
        unknown.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await h.SendAsync(HttpMethod.Post, "auth/token", body: new { refreshToken = "garbage", profileId = kid, pin = "1111" }))
            .StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await h.SendAsync(HttpMethod.Post, "auth/token", body: new { refreshToken = device.RefreshToken, profileId = kid }))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden);
        h.Hasher.Calls.Should().Be(before, "neither an unknown refresh token nor a missing PIN costs a hash");

        // Wrong PINs: two free, the third locks for 5 s (retryAfterSeconds), refusals while locked cost no hash.
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            var wrong = await h.SendAsync(HttpMethod.Post, "auth/token", body: new { refreshToken = device.RefreshToken, profileId = kid, pin = "1111" });
            wrong.StatusCode.Should().Be(HttpStatusCode.Forbidden);
            var error = await AccountsHarness.JsonAsync(wrong);
            error["error"]!.GetValue<string>().Should().Be("pin_invalid");
            if (attempt < 3) error["retryAfterSeconds"].Should().BeNull();
            else error["retryAfterSeconds"]!.GetValue<int>().Should().Be(5);
        }
        h.Hasher.Calls.Should().Be(before + 3);

        var lockedOut = await h.SendAsync(HttpMethod.Post, "auth/token", body: new { refreshToken = device.RefreshToken, profileId = kid, pin = "2468" });
        lockedOut.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await AccountsHarness.JsonAsync(lockedOut))["retryAfterSeconds"]!.GetValue<int>().Should().Be(5);
        var otherDevice = await h.SendAsync(HttpMethod.Post, "auth/token", body: new { refreshToken = other.RefreshToken, profileId = kid, pin = "2468" });
        (await AccountsHarness.JsonAsync(otherDevice))["error"]!.GetValue<string>().Should().Be("pin_invalid", "the per-profile key locks every device");
        var askWhileLocked = await AccountsHarness.JsonAsync(await h.SendAsync(HttpMethod.Post, "auth/token", body: new { refreshToken = other.RefreshToken, profileId = kid }));
        askWhileLocked["error"]!.GetValue<string>().Should().Be("pin_required", "the player opens its PIN pad on pin_required");
        askWhileLocked["retryAfterSeconds"]!.GetValue<int>().Should().Be(5, "and the pad can count the lock down");
        h.Hasher.Calls.Should().Be(before + 3);

        h.Clock.Advance(TimeSpan.FromSeconds(5));
        var fourth = await h.SendAsync(HttpMethod.Post, "auth/token", body: new { refreshToken = device.RefreshToken, profileId = kid, pin = "9999" });
        (await AccountsHarness.JsonAsync(fourth))["retryAfterSeconds"]!.GetValue<int>().Should().Be(10, "the lock doubles");
        h.Clock.Advance(TimeSpan.FromSeconds(10));
        (await h.MeStatusAsync(await h.TokenAsync(device.RefreshToken, kid, "2468"))).Should().Be(HttpStatusCode.OK);
        var after = await h.SendAsync(HttpMethod.Post, "auth/token", body: new { refreshToken = other.RefreshToken, profileId = kid, pin = "1111" });
        (await AccountsHarness.JsonAsync(after))["retryAfterSeconds"].Should().BeNull("a correct PIN clears the counters");
    }

    [Fact]
    public async Task Household_devices_list_and_switch_between_enabled_household_profiles_only()
    {
        await using var h = await AccountsHarness.StartAsync();
        var parent = (await h.CreatePlayerAsync("parent", new { displayName = "Parent", isHouseholdProfile = true }))["id"]!.GetValue<int>();
        var teen   = (await h.CreatePlayerAsync("teen", new { displayName = "Teen", isHouseholdProfile = true }))["id"]!.GetValue<int>();
        var away   = (await h.CreatePlayerAsync("away", new { displayName = "Away", isHouseholdProfile = true, enabled = false }))["id"]!.GetValue<int>();
        var guest  = (await h.CreatePlayerAsync("guest", new { displayName = "Guest" }))["id"]!.GetValue<int>();

        var household = await h.LoginAsync("parent");
        household.Body["householdScoped"]!.GetValue<bool>().Should().BeTrue();
        var listed = await AccountsHarness.JsonAsync(await h.SendAsync(HttpMethod.Get, "profiles", household.RefreshToken));
        listed["items"]!.AsArray().Select(p => p!["id"]!.GetValue<int>()).Should().Equal(parent, teen);

        var teenToken = await h.TokenAsync(household.RefreshToken, teen);
        (await AccountsHarness.JsonAsync(await h.SendAsync(HttpMethod.Get, "me", teenToken)))["id"]!.GetValue<int>().Should().Be(teen);
        foreach (var refused in new[] { away, guest, 9999 })
            (await h.SendAsync(HttpMethod.Post, "auth/token", body: new { refreshToken = household.RefreshToken, profileId = refused }))
                .StatusCode.Should().Be(HttpStatusCode.Forbidden);

        var personal = await h.LoginAsync("guest");
        personal.Body["householdScoped"]!.GetValue<bool>().Should().BeFalse();
        (await AccountsHarness.JsonAsync(await h.SendAsync(HttpMethod.Get, "profiles", personal.RefreshToken)))["items"]!.AsArray()
            .Select(p => p!["id"]!.GetValue<int>()).Should().Equal(guest);
        (await h.SendAsync(HttpMethod.Post, "auth/token", body: new { refreshToken = personal.RefreshToken, profileId = parent }))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await h.SendAsync(HttpMethod.Post, "auth/token", body: new { refreshToken = personal.RefreshToken, profileId = 0 }))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Logout_revokes_only_that_device_and_its_tokens()
    {
        await using var h = await AccountsHarness.StartAsync();
        await h.CreatePlayerAsync("viewer");
        var first  = await h.LoginAsync("viewer", deviceName: "One");
        var second = await h.LoginAsync("viewer", deviceName: "Two");

        (await h.SendAsync(HttpMethod.Post, "auth/logout", first.AccessToken)).StatusCode.Should().Be(HttpStatusCode.Unauthorized, "logout takes the refresh token");
        (await h.SendAsync(HttpMethod.Post, "auth/logout", first.RefreshToken)).StatusCode.Should().Be(HttpStatusCode.NoContent);

        (await h.MeStatusAsync(first.AccessToken!)).Should().Be(HttpStatusCode.Unauthorized);
        (await h.ProfilesStatusAsync(first.RefreshToken)).Should().Be(HttpStatusCode.Unauthorized);
        (await h.SendAsync(HttpMethod.Post, "auth/token", body: new { refreshToken = first.RefreshToken })).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await h.MeStatusAsync(second.AccessToken!)).Should().Be(HttpStatusCode.OK);
        (await h.ProfilesStatusAsync(second.RefreshToken)).Should().Be(HttpStatusCode.OK);
    }

    /******************************************************************
     *  Preferences
     ******************************************************************/

    [Fact]
    public async Task Preferences_default_validate_merge_and_persist_per_profile()
    {
        await using var h = await AccountsHarness.StartAsync();
        await h.CreatePlayerAsync("one");
        await h.CreatePlayerAsync("two");
        var one = (await h.LoginAsync("one")).AccessToken!;
        var two = (await h.LoginAsync("two")).AccessToken!;

        var defaults = await AccountsHarness.JsonAsync(await h.SendAsync(HttpMethod.Get, "me/preferences", one));
        defaults.ToJsonString().Should().Be("""{"audioLanguage":null,"subtitleLanguage":null,"subtitleMode":"foreign","subtitleType":"regular","autoForcedSubtitles":true,"autoplayNext":true}""");

        var saved = await h.SendAsync(HttpMethod.Put, "me/preferences", one, new { audioLanguage = "jpn", subtitleLanguage = "eng", subtitleMode = "always", subtitleType = "SDH", autoplayNext = false });
        saved.StatusCode.Should().Be(HttpStatusCode.OK);
        var partial = await AccountsHarness.JsonAsync(await h.SendAsync(HttpMethod.Put, "me/preferences", one, new { subtitleLanguage = (string?)null }));
        partial.ToJsonString().Should().Be("""{"audioLanguage":"jpn","subtitleLanguage":null,"subtitleMode":"always","subtitleType":"sdh","autoForcedSubtitles":true,"autoplayNext":false}""");

        var invalid = await h.SendAsync(HttpMethod.Put, "me/preferences", one, new { subtitleMode = "loud", audioLanguage = "japanese", subtitleType = "huge" });
        invalid.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await AccountsHarness.JsonAsync(invalid))["message"]!.GetValue<string>().Should().Contain("subtitleMode").And.Contain("audioLanguage").And.Contain("subtitleType");

        (await AccountsHarness.JsonAsync(await h.SendAsync(HttpMethod.Get, "me/preferences", one)))["audioLanguage"]!.GetValue<string>().Should().Be("jpn");
        (await AccountsHarness.JsonAsync(await h.SendAsync(HttpMethod.Get, "me/preferences", two)))["audioLanguage"].Should().BeNull("preferences are per profile");
        (await h.SendAsync(HttpMethod.Get, "me/preferences")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    /******************************************************************
     *  Gates
     ******************************************************************/

    [Fact]
    public async Task Accounts_configured_follows_enabled_players_and_the_disabled_gate_answers_first()
    {
        await using var h = await AccountsHarness.StartAsync();
        var server = await AccountsHarness.JsonAsync(await h.SendAsync(HttpMethod.Get, "server"));
        server["mediaServer"]!["accountsConfigured"]!.GetValue<bool>().Should().BeFalse();

        var id = (await h.CreatePlayerAsync("first"))["id"]!.GetValue<int>();
        server = await AccountsHarness.JsonAsync(await h.SendAsync(HttpMethod.Get, "server"));
        server["mediaServer"]!["accountsConfigured"]!.GetValue<bool>().Should().BeTrue();
        server["mediaServer"]!["householdProfiles"]!.GetValue<bool>().Should().BeFalse();
        var login = await h.LoginAsync("first");

        (await h.AdminAsync(HttpMethod.Put, $"/api/media-server/players/{id}", new { enabled = false })).StatusCode.Should().Be(HttpStatusCode.OK);
        server = await AccountsHarness.JsonAsync(await h.SendAsync(HttpMethod.Get, "server"));
        server["mediaServer"]!["accountsConfigured"]!.GetValue<bool>().Should().BeFalse("only enabled players count");

        await h.SetEnabledAsync(false);
        var disabled = await h.SendAsync(HttpMethod.Post, "auth/login", body: new { username = "first", password = AccountsHarness.Password });
        disabled.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await AccountsHarness.JsonAsync(disabled))["error"]!.GetValue<string>().Should().Be("server_disabled");
        (await AccountsHarness.JsonAsync(await h.SendAsync(HttpMethod.Get, "me", login.AccessToken)))["error"]!.GetValue<string>().Should().Be("server_disabled");
    }

    /******************************************************************
     *  Helpers
     ******************************************************************/

    private static Task<HttpResponseMessage> Login(AccountsHarness h, string username, string password, string forwardedFor)
        => h.SendAsync(HttpMethod.Post, "auth/login", body: new { username, password, deviceName = "d", platform = "linux" }, forwardedFor: forwardedFor);

    internal static async Task<MediaServerDbContext> Db(AccountsHarness h)
        => await h.Services.GetRequiredService<IDbContextFactory<MediaServerDbContext>>().CreateDbContextAsync();

    /// <summary> No response body seen by the harness contains a stored hash or a PBKDF2 string. </summary>
    internal static void AssertNoSecretsReturned(AccountsHarness h, MediaServerDbContext db)
    {
        var secrets = db.PlayerUsers.AsNoTracking().Select(u => u.PasswordHash).ToList()
            .Concat(db.PlayerUsers.AsNoTracking().Where(u => u.PinHash != null).Select(u => u.PinHash!).ToList())
            .Concat(db.PlayerDevices.AsNoTracking().Select(d => d.RefreshTokenHash).ToList())
            .Concat(db.PlayerAccessTokens.AsNoTracking().Select(t => t.TokenHash).ToList())
            .ToList();
        secrets.Should().NotBeEmpty();
        List<string> bodies;
        lock (h.Bodies) bodies = h.Bodies.ToList();
        bodies.Should().NotBeEmpty();
        foreach (var body in bodies)
        {
            body.Should().NotContain("pbkdf2", "no response may carry a password or PIN hash");
            foreach (var secret in secrets) body.Should().NotContain(secret);
        }
    }

    [Fact]
    public async Task A_saved_sign_in_lifetime_applies_to_the_next_token_at_once()
    {
        // The owner's PIN rule needs a short sign-in to be tried live (a real renewal while playing, a real lock while paused): 3 min.
        await using var h = await AccountsHarness.StartAsync();
        (await PutAsync(h, s => s["accessTokenLifetimeMinutes"] = 3)).StatusCode.Should().Be(HttpStatusCode.OK);
        var id = (await h.CreatePlayerAsync("short-sign-in"))["id"]!.GetValue<int>();
        var login = await h.LoginAsync("short-sign-in");
        var minted = await h.SendAsync(HttpMethod.Post, "auth/token", body: new { refreshToken = login.RefreshToken, profileId = id });
        minted.StatusCode.Should().Be(HttpStatusCode.OK);
        var expires = DateTime.Parse((await AccountsHarness.JsonAsync(minted))["expiresAt"]!.GetValue<string>(), System.Globalization.CultureInfo.InvariantCulture,
                                     System.Globalization.DateTimeStyles.RoundtripKind);
        expires.Should().BeCloseTo(h.Clock.GetUtcNow().UtcDateTime + TimeSpan.FromMinutes(3), TimeSpan.FromSeconds(1));
        h.Clock.Advance(TimeSpan.FromMinutes(3) + TimeSpan.FromSeconds(1));
        (await h.MeStatusAsync((await AccountsHarness.JsonAsync(minted))["accessToken"]!.GetValue<string>())).Should().Be(HttpStatusCode.Unauthorized, "it ran out");
    }

    [Fact]
    public async Task A_saved_pin_lockout_and_token_budget_apply_at_the_next_attempt()
    {
        await using var h = await AccountsHarness.StartAsync();
        await h.EnableAdminAuthAsync();                                   // a PIN is a parental control: it needs control-panel sign-in
        async Task<(int Id, string Refresh)> KidAsync(string name)
        {
            var id = (await h.CreatePlayerAsync(name, new { pin = "4826" }))["id"]!.GetValue<int>();
            return (id, (await h.LoginAsync(name)).RefreshToken);
        }
        Task<HttpResponseMessage> TryPin((int Id, string Refresh) kid, string pin)
            => h.SendAsync(HttpMethod.Post, "auth/token", body: new { refreshToken = kid.Refresh, profileId = kid.Id, pin });

        var first = await KidAsync("lockout-default");
        var wrong = await TryPin(first, "0000");
        wrong.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        wrong.Headers.RetryAfter.Should().BeNull("by default three wrong PINs are free");

        (await PutAsync(h, s =>
        {
            s["pinLockoutFreeFailures"] = 1;
            s["pinLockoutInitialSeconds"] = 30;
            s["tokenRequestBurst"] = 3;
        })).StatusCode.Should().Be(HttpStatusCode.OK);
        var second = await KidAsync("lockout-saved");
        wrong = await TryPin(second, "0000");
        wrong.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        wrong.Headers.RetryAfter!.Delta.Should().Be(TimeSpan.FromSeconds(30), "one free wrong PIN: the first locks, for the saved 30 s");
        for (var i = 0; i < 2; i++) (await TryPin(second, "4826")).StatusCode.Should().Be(HttpStatusCode.Forbidden, "locked: even the right PIN waits");
        (await TryPin(second, "4826")).StatusCode.Should().Be(HttpStatusCode.TooManyRequests, "a burst of 3: the device's fourth token request in a row waits");
    }
}
