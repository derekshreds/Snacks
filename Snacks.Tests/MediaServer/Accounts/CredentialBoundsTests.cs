using System.Net;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Snacks.MediaServer.Accounts;
using Snacks.MediaServer.Data;
using Xunit;

namespace Snacks.Tests.MediaServer.Accounts;

/// <summary>
///     Bounds on successful credential operations: <c>POST /auth/token</c> per-device budget and per-profile
///     live-token cap (retired tokens leave the validation cache at once), per-device cache stamps (a profile switch on one
///     device does not stop other devices' tokens from being cached), pruned cache side maps, a per-username sign-in
///     budget checked before any hashing, a best-effort sliding-expiry write, and the sweep forgetting deleted devices.
///     Names and passwords are synthetic.
/// </summary>
[Collection("EnvConfigOverrides")]
public sealed class CredentialBoundsTests
{
    private static readonly DateTime Now = new(2026, 3, 1, 12, 0, 0, DateTimeKind.Utc);

    private static async Task<int> TokenRowsAsync(AccountsHarness h, int userId)
    {
        await using var db = h.Services.GetRequiredService<IDbContextFactory<MediaServerDbContext>>().CreateDbContext();
        return await db.PlayerAccessTokens.CountAsync(t => t.PlayerUserId == userId);
    }

    [Fact]
    public async Task Token_requests_are_budgeted_per_device_and_live_tokens_are_capped_per_profile()
    {
        await using var h = await AccountsHarness.StartAsync();
        var options = h.Services.GetRequiredService<PlayerAccountOptions>();
        var player  = await h.CreatePlayerAsync("budget-profile");
        var userId  = player["id"]!.GetValue<int>();
        var device  = await h.LoginAsync("budget-profile");
        var other   = await h.LoginAsync("budget-profile", deviceName: "Second device");

        // A tight loop on one device: the burst succeeds, the rest answer 429 with a wait — and add no rows.
        var statuses = new List<HttpStatusCode>();
        for (var i = 0; i < 200; i++)
            statuses.Add((await h.SendAsync(HttpMethod.Post, "auth/token", body: new { refreshToken = device.RefreshToken })).StatusCode);
        statuses.Count(s => s == HttpStatusCode.OK).Should().Be(options.TokenRequestBurst);
        statuses.Skip(options.TokenRequestBurst).Should().AllSatisfy(s => s.Should().Be(HttpStatusCode.TooManyRequests));
        var refused = await AccountsHarness.JsonAsync(await h.SendAsync(HttpMethod.Post, "auth/token", body: new { refreshToken = device.RefreshToken }));
        refused["error"]!.GetValue<string>().Should().Be("too_many_attempts");
        refused["retryAfterSeconds"]!.GetValue<int>().Should().BeInRange(1, (int)Math.Ceiling(options.TokenRequestRefill.TotalSeconds));

        // The budget is per device: the other device of the same profile is unaffected.
        await h.TokenAsync(other.RefreshToken);

        // Refills over time; however many are minted, each (device, profile) keeps at most the cap of live rows.
        for (var i = 0; i < 25; i++)
        {
            h.Clock.Advance(options.TokenRequestRefill);
            await h.TokenAsync(device.RefreshToken);
        }
        await using var db = h.Services.GetRequiredService<IDbContextFactory<MediaServerDbContext>>().CreateDbContext();
        var deviceId = await db.PlayerDevices.Where(d => d.RefreshTokenHash == PlayerTokenFormat.Hash(device.RefreshToken)).Select(d => d.Id).SingleAsync();
        (await db.PlayerAccessTokens.CountAsync(t => t.PlayerDeviceId == deviceId && t.PlayerUserId == userId)).Should().Be(options.MaxAccessTokensPerProfile);
        (await TokenRowsAsync(h, userId)).Should().Be(options.MaxAccessTokensPerProfile + 2, "plus the second device's login and minted tokens");
    }

    [Fact]
    public async Task A_token_retired_by_the_cap_fails_at_once_even_while_cached_and_the_newest_ones_keep_working()
    {
        await using var h = await AccountsHarness.StartAsync(o => o.CacheTimeToLive = TimeSpan.FromHours(6));
        var options = h.Services.GetRequiredService<PlayerAccountOptions>();
        await h.CreatePlayerAsync("cap-profile");
        var login  = await h.LoginAsync("cap-profile");
        var oldest = login.AccessToken!;
        (await h.MeStatusAsync(oldest)).Should().Be(HttpStatusCode.OK, "validated and cached");

        var newest = new List<string>();
        for (var i = 0; i < options.MaxAccessTokensPerProfile; i++)
        {
            h.Clock.Advance(options.TokenRequestRefill);
            newest.Add(await h.TokenAsync(login.RefreshToken));
        }
        (await h.MeStatusAsync(oldest)).Should().Be(HttpStatusCode.Unauthorized, "the retired token left the cache with its row");
        foreach (var token in newest) (await h.MeStatusAsync(token)).Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_sign_in_loop_is_limited_per_username_before_any_hashing()
    {
        await using var h = await AccountsHarness.StartAsync();
        var options = h.Services.GetRequiredService<PlayerAccountOptions>();
        await h.CreatePlayerAsync("loop-profile");
        await h.CreatePlayerAsync("calm-profile");

        for (var i = 0; i < options.SignInBurst; i++)
        {
            var login = await h.LoginAsync("loop-profile");
            (await h.SendAsync(HttpMethod.Post, "auth/logout", login.RefreshToken)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        }

        var hashes  = h.Hasher.Calls;
        var refused = await h.SendAsync(HttpMethod.Post, "auth/login", body: new { username = "loop-profile", password = AccountsHarness.Password, deviceName = "Loop", platform = "linux" });
        refused.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        (await AccountsHarness.JsonAsync(refused))["error"]!.GetValue<string>().Should().Be("too_many_attempts");
        h.Hasher.Calls.Should().Be(hashes, "an exhausted account is refused before the password is hashed");
        await using (var db = h.Services.GetRequiredService<IDbContextFactory<MediaServerDbContext>>().CreateDbContext())
            (await db.PlayerDevices.CountAsync()).Should().Be(options.SignInBurst, "the refused sign-in created no device");

        await h.LoginAsync("calm-profile");   // another account is unaffected
        h.Clock.Advance(options.SignInRefill);
        await h.LoginAsync("loop-profile");   // one more after the refill
    }

    [Fact]
    public async Task A_failed_sliding_expiry_write_never_fails_the_request_and_is_retried_on_the_next_one()
    {
        await using var h = await AccountsHarness.StartAsync(o => o.CacheTimeToLive = TimeSpan.FromHours(6));
        var options = h.Services.GetRequiredService<PlayerAccountOptions>();
        await h.CreatePlayerAsync("touch-profile");
        var login = await h.LoginAsync("touch-profile");
        (await h.MeStatusAsync(login.AccessToken!)).Should().Be(HttpStatusCode.OK, "validated and cached");

        h.Clock.Advance(options.DeviceTouchInterval + TimeSpan.FromMinutes(1));
        var factory = h.Services.GetRequiredService<IDbContextFactory<MediaServerDbContext>>();
        await using (var db = factory.CreateDbContext()) await db.Database.ExecuteSqlRawAsync("ALTER TABLE \"PlayerDevices\" RENAME TO \"PlayerDevicesAway\"");
        (await h.MeStatusAsync(login.AccessToken!)).Should().Be(HttpStatusCode.OK, "the touch is best effort: a cached valid token still works");
        await using (var db = factory.CreateDbContext()) await db.Database.ExecuteSqlRawAsync("ALTER TABLE \"PlayerDevicesAway\" RENAME TO \"PlayerDevices\"");

        (await h.MeStatusAsync(login.AccessToken!)).Should().Be(HttpStatusCode.OK);
        await using (var db = factory.CreateDbContext())
            (await db.PlayerDevices.Select(d => d.LastSeenAt).SingleAsync()).Should().Be(h.Clock.GetUtcNow().UtcDateTime, "the failed write was retried, not skipped for an hour");
    }

    [Fact]
    public async Task The_sweep_forgets_the_touch_bookkeeping_of_the_devices_it_deletes()
    {
        await using var h = await AccountsHarness.StartAsync();
        var options = h.Services.GetRequiredService<PlayerAccountOptions>();
        await h.CreatePlayerAsync("sweep-profile");
        var login = await h.LoginAsync("sweep-profile");
        (await h.MeStatusAsync(login.AccessToken!)).Should().Be(HttpStatusCode.OK);
        var authenticator = h.Services.GetRequiredService<PlayerAuthenticator>();
        authenticator.TrackedDevices.Should().Be(1);

        h.Clock.Advance(options.RefreshTokenLifetime + options.DeviceRetention + TimeSpan.FromDays(1));
        var worker = h.Services.GetServices<Microsoft.Extensions.Hosting.IHostedService>().OfType<PlayerAccountMaintenanceWorker>().Single();
        (await worker.SweepAsync(CancellationToken.None)).Devices.Should().Be(1);
        authenticator.TrackedDevices.Should().Be(0);
    }

    [Fact]
    public async Task Pin_attempts_are_counted_in_their_own_throttle_apart_from_sign_in_attempts()
    {
        await using var h = await AccountsHarness.StartAsync();
        await h.CreatePlayerAsync("pin-parent", new { isHouseholdProfile = true });
        await h.EnableAdminAuthAsync();
        var kid   = await h.CreatePlayerAsync("pin-kid", new { isHouseholdProfile = true, pin = "4321" });
        var login = await h.LoginAsync("pin-parent");
        var signIns = h.Services.GetRequiredService<AttemptThrottle>();
        var pins    = h.Services.GetRequiredKeyedService<AttemptThrottle>(PlayerAccountService.PinThrottleKey);
        pins.Should().NotBeSameAs(signIns);
        var before = signIns.Count;

        var wrong = await h.SendAsync(HttpMethod.Post, "auth/token", body: new { refreshToken = login.RefreshToken, profileId = kid["id"]!.GetValue<int>(), pin = "0000" });
        (await AccountsHarness.JsonAsync(wrong))["error"]!.GetValue<string>().Should().Be("pin_invalid");
        pins.Count.Should().Be(2, "per (device, profile) and per profile");
        signIns.Count.Should().Be(before, "a sign-in flood can never prune PIN counters, and PINs never fill the sign-in table");
    }

    [Fact]
    public async Task Oversized_player_request_bodies_are_refused_before_they_are_read()
    {
        await using var h = await AccountsHarness.StartAsync();
        await h.CreatePlayerAsync("body-profile");
        var login  = await h.LoginAsync("body-profile");
        var hashes = h.Hasher.Calls;
        using var client = new HttpClient { BaseAddress = h.Host.Client.BaseAddress };

        static string LoginJson(int passwordLength) => $"{{\"username\":\"body-profile\",\"password\":\"{new string('x', passwordLength)}\"}}";

        // Declared length over the anonymous limit: 413 in the envelope, nothing hashed.
        using var declared = new StringContent(LoginJson(100_000), System.Text.Encoding.UTF8, "application/json");
        var big = await client.PostAsync("/api/media/v1/auth/login", declared);
        big.StatusCode.Should().Be(HttpStatusCode.RequestEntityTooLarge);
        (await big.Content.ReadAsStringAsync()).Should().Contain("\"bad_request\"");

        // Chunked (no declared length): reading stops at the limit; never a success, never hashed.
        var chunked = new StreamContent(new MemoryStream(System.Text.Encoding.UTF8.GetBytes(LoginJson(200_000))));
        chunked.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
        using (var request = new HttpRequestMessage(HttpMethod.Post, "/api/media/v1/auth/login") { Content = chunked })
        {
            request.Headers.TransferEncodingChunked = true;
            var response = await client.SendAsync(request);
            response.StatusCode.Should().Be(HttpStatusCode.RequestEntityTooLarge);
        }
        h.Hasher.Calls.Should().Be(hashes, "no oversized password reached the hasher");

        // Authenticated routes allow a larger (still small) body.
        var movie = new string('x', Snacks.MediaServer.Api.PlayerRequestGate.MaxBodyBytes + 1);
        (await h.SendAsync(HttpMethod.Put, "me/preferences", login.AccessToken, new { subtitleLanguage = movie })).StatusCode
            .Should().Be(HttpStatusCode.RequestEntityTooLarge);
        (await h.SendAsync(HttpMethod.Put, "me/preferences", login.AccessToken, new { subtitleMode = "always" })).StatusCode
            .Should().Be(HttpStatusCode.OK);
        (await h.SendAsync(HttpMethod.Post, "auth/login", body: new { username = "body-profile", password = AccountsHarness.Password })).StatusCode
            .Should().Be(HttpStatusCode.OK, "an ordinary sign-in is far below the limit");
    }

    [Fact]
    public async Task A_sign_in_table_flooded_from_one_ipv6_network_or_many_addresses_never_blocks_an_unrelated_sign_in()
    {
        // A tiny table (10 keys) stands in for the real 20,000. Addresses are unique-local / private, so they count as local
        // players; the harness connects over loopback, which is a trusted proxy, so X-Forwarded-For names the client.
        await using var h = await AccountsHarness.StartAsync(services: c => c.AddSingleton(new AttemptThrottleOptions { MaxKeys = 10 }));
        await h.CreatePlayerAsync("calm-profile");
        await h.CreatePlayerAsync("victim-profile");
        var throttle = h.Services.GetRequiredService<AttemptThrottle>();

        // 10 ms between attempts orders the keys by age, and the whole test stays well inside the first 5 s lock.
        Task<HttpResponseMessage> Login(string username, string password, string from)
        {
            h.Clock.Advance(TimeSpan.FromMilliseconds(10));
            return h.SendAsync(HttpMethod.Post, "auth/login", body: new { username, password, deviceName = "d", platform = "linux" }, forwardedFor: from);
        }

        // 1. One host rotating through its /64: a fresh address and three wrong passwords per invented username. The /64 is one
        //    key, so after its three free failures every further address of it is refused — it can never fill the table.
        var statuses = new List<HttpStatusCode>();
        for (var pair = 0; pair < 10; pair++)
            for (var attempt = 0; attempt < 3; attempt++)
                statuses.Add((await Login($"invented-{pair}", "wrong-password", $"fd12:3456:789a:1::{pair * 3 + attempt + 1:x}")).StatusCode);
        statuses.Take(3).Should().AllSatisfy(s => s.Should().Be(HttpStatusCode.Unauthorized));
        statuses.Skip(3).Should().AllSatisfy(s => s.Should().Be(HttpStatusCode.TooManyRequests), "every address of the /64 shares its lock");
        throttle.Count.Should().Be(2, "one key for the /64 and one for the only username it reached");
        (await Login("calm-profile", AccountsHarness.Password, "192.168.40.7")).StatusCode.Should().Be(HttpStatusCode.OK);

        // 2. A victim's username locked out (three wrong passwords), then many networks each burn their three free failures on
        //    rotating usernames: the table fills with locked-out address keys. The oldest of those make room; the victim's
        //    counter is never one of them.
        for (var i = 0; i < 3; i++)
            (await Login("victim-profile", "wrong-password", "192.168.40.50")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        for (var network = 0; network < 12; network++)
            for (var attempt = 0; attempt < 3; attempt++)
                (await Login($"rotating-{network * 3 + attempt}", "wrong-password", $"fd12:3456:789a:{network + 100:x}::1")).StatusCode
                    .Should().Be(HttpStatusCode.Unauthorized);
        throttle.Count.Should().BeLessThanOrEqualTo(10);

        (await Login("calm-profile", AccountsHarness.Password, "192.168.40.8")).StatusCode.Should().Be(HttpStatusCode.OK,
            "a full table gives up locked-out address keys instead of refusing everyone");
        var victim = await Login("victim-profile", AccountsHarness.Password, "192.168.40.9");
        victim.StatusCode.Should().Be(HttpStatusCode.TooManyRequests, "the victim's username counter survived the flood");
        throttle.RetryAfterSeconds("login-user:victim-profile").Should().BeGreaterThan(0);
    }

    /******************************************************************
     *  Units
     ******************************************************************/

    [Fact]
    public void Ipv6_sign_in_clients_are_keyed_by_their_64_prefix()
    {
        static string Key(string peer, string? forwarded = null, params string[] trusted)
        {
            var headers = new HeaderDictionary();
            if (forwarded != null) headers["X-Forwarded-For"] = forwarded;
            return Snacks.Services.ClientNetwork.GetTrustedClientKey(System.Net.IPAddress.Parse(peer), headers,
                                                                     Snacks.Services.ClientNetwork.ParseNetworks(string.Join(',', trusted)));
        }

        // A host rotating its interface identifier stays one key; another /64 is another key.
        Key("2001:db8:1:2::1").Should().Be("2001:db8:1:2::/64");
        Key("2001:db8:1:2:a1b2:c3d4:e5f6:789").Should().Be("2001:db8:1:2::/64");
        Key("fe80::1%3").Should().Be("fe80::/64", "the scope id is dropped");
        Key("2001:db8:1:3::1").Should().Be("2001:db8:1:3::/64");
        // Believed hops and the "stop at the proxy" fallbacks are keyed the same way.
        Key("127.0.0.1", "2001:db8:9:9:1:2:3:4").Should().Be("2001:db8:9:9::/64");
        Key("::1", "[2001:db8:9:9::5]:443").Should().Be("2001:db8:9:9::/64");
        Key("2001:db8:aa:1::2", "garbage", "2001:db8:aa:1::/64").Should().Be("2001:db8:aa:1::/64");
        Key("2001:db8:aa:1::2", "198.51.100.4", "2001:db8:aa:1::/64").Should().Be("198.51.100.4");
        // IPv4 (and IPv4-mapped) clients keep their full address.
        Key("192.168.1.20").Should().Be("192.168.1.20");
        Key("::ffff:192.168.1.21").Should().Be("192.168.1.21");
        Key("127.0.0.1", "203.0.113.9").Should().Be("203.0.113.9");
        // A forwarded hop written IPv4-mapped (dual-stack proxies forward their socket address that way) is the IPv4
        // client, not the shared "::/64" every such client would otherwise fall into.
        Key("127.0.0.1", "::ffff:203.0.113.9").Should().Be("203.0.113.9");
        Key("::1", "::ffff:198.51.100.7").Should().Be("198.51.100.7");
        Key("127.0.0.1", "::ffff:203.0.113.9").Should().NotBe(Key("127.0.0.1", "::ffff:203.0.113.10"));
    }

    [Fact]
    public void A_full_table_gives_up_the_oldest_locked_out_address_keys_but_never_account_or_pin_keys()
    {
        var clock    = new ManualClock(new DateTimeOffset(Now));
        var throttle = new AttemptThrottle(new AttemptThrottleOptions { MaxKeys = 10 }, clock);
        void Escalate(AttemptThrottle target, string key)   // three failures: locked for 5 s; 100 ms apart, so every lock still holds
        {
            for (var i = 0; i < 3; i++) target.TryBegin(key).Allowed.Should().BeTrue(key);
            clock.Advance(TimeSpan.FromMilliseconds(100));
        }

        Escalate(throttle, "login-user:victim");
        Escalate(throttle, "pin-profile:7");
        for (var i = 0; i < 8; i++) Escalate(throttle, $"{AttemptThrottle.AddressKeyPrefix}fd00:{i:x}::/64");
        throttle.Count.Should().Be(10, "every key reached a lock");

        // A new sign-in needs two keys: the two least recently attempted address keys make room.
        var allowed = throttle.TryBegin($"{AttemptThrottle.AddressKeyPrefix}192.168.1.5", "login-user:newcomer");
        allowed.Allowed.Should().BeTrue();
        throttle.Count.Should().Be(10);
        throttle.TryBegin($"{AttemptThrottle.AddressKeyPrefix}fd00:0::/64").Allowed.Should().BeTrue("the oldest address key was forgotten: a fresh count");
        throttle.RetryAfterSeconds($"{AttemptThrottle.AddressKeyPrefix}fd00:7::/64").Should().BeGreaterThan(0, "the newest address keys stay");
        throttle.RetryAfterSeconds("login-user:victim").Should().BeGreaterThan(0, "account counters are never evicted");
        throttle.RetryAfterSeconds("pin-profile:7").Should().BeGreaterThan(0, "PIN counters are never evicted");

        // An attempt never evicts its own key: the oldest address key, back after its lock with a new username, keeps
        // counting (4 failures → a 10 s lock) and the next oldest address key makes room instead.
        var own = new AttemptThrottle(new AttemptThrottleOptions { MaxKeys = 4 }, clock);
        foreach (var key in new[] { "login-ip:10.1.0.1", "login-ip:10.1.0.2", "login-user:u1", "login-user:u2" }) Escalate(own, key);
        clock.Advance(TimeSpan.FromSeconds(6));
        own.TryBegin("login-ip:10.1.0.1", "login-user:fresh").Allowed.Should().BeTrue();
        own.RetryAfterSeconds("login-ip:10.1.0.1").Should().BeGreaterThan(5, "the curve continued, it was not reset by its own eviction");
        own.Count.Should().Be(4);
        own.TryBegin("login-ip:10.1.0.2").Allowed.Should().BeTrue();
        own.RetryAfterSeconds("login-ip:10.1.0.2").Should().Be(0, "the other address key was the one forgotten: it starts a fresh count");

        // The same holds for keys below a lock (step 2): the attempt's own address key, two failures in and the least
        // recently attempted, is not dropped to make room for its new username key, so its third failure locks it.
        var below = new AttemptThrottle(new AttemptThrottleOptions { MaxKeys = 4 }, clock);
        foreach (var _ in Enumerable.Range(0, 2)) below.TryBegin("login-ip:10.2.0.1").Allowed.Should().BeTrue();
        foreach (var user in new[] { "login-user:b1", "login-user:b2", "login-user:b3" })
        {
            clock.Advance(TimeSpan.FromMilliseconds(100));
            below.TryBegin(user).Allowed.Should().BeTrue();
        }
        below.Count.Should().Be(4);
        below.RetryAfterSeconds("login-ip:10.2.0.1").Should().Be(0, "two failures are still free");
        below.TryBegin("login-ip:10.2.0.1", "login-user:b4").Allowed.Should().BeTrue();
        below.RetryAfterSeconds("login-ip:10.2.0.1").Should().BeGreaterThan(0, "its third failure counted on the kept key and locked it");
        below.Count.Should().Be(4, "a newer username key below the lock made room instead");
        below.RetryAfterSeconds("login-user:b1").Should().Be(0);

        // With no address key left to give up, a new key is refused rather than resetting an account or PIN counter.
        var crowded = new AttemptThrottle(new AttemptThrottleOptions { MaxKeys = 3 }, clock);
        foreach (var key in new[] { "login-user:a", "login-user:b", "pin-profile:c" })
            for (var i = 0; i < 3; i++) crowded.TryBegin(key);
        crowded.TryBegin($"{AttemptThrottle.AddressKeyPrefix}192.168.1.6").Allowed.Should().BeFalse();
        crowded.Count.Should().Be(3);
    }

    [Fact]
    public void The_sign_in_address_key_believes_x_forwarded_for_only_from_trusted_proxies()
    {
        static string Key(string peer, string? forwarded, params string[] trusted)
        {
            var headers = new HeaderDictionary();
            if (forwarded != null) headers["X-Forwarded-For"] = forwarded;
            return Snacks.Services.ClientNetwork.GetTrustedClientKey(System.Net.IPAddress.Parse(peer), headers,
                                                                     Snacks.Services.ClientNetwork.ParseNetworks(string.Join(',', trusted)));
        }

        // A LAN client rotating the header keeps its own socket address (it is no proxy).
        Key("10.8.0.5", "10.8.0.7").Should().Be("10.8.0.5");
        Key("10.8.0.5", "10.8.0.8").Should().Be("10.8.0.5");
        Key("192.168.1.20", "203.0.113.9, 10.0.0.1").Should().Be("192.168.1.20");
        // A proxy on this machine (loopback) or a configured one is believed: the right-most entry it did not add itself.
        Key("127.0.0.1", "10.8.0.7").Should().Be("10.8.0.7");
        Key("::ffff:127.0.0.1", "spoofed, 198.51.100.4").Should().Be("198.51.100.4");
        Key("172.17.0.2", "198.51.100.4, 172.17.0.3", "172.17.0.0/16").Should().Be("198.51.100.4", "a chain of trusted proxies is skipped");
        Key("172.17.0.2", "garbage", "172.17.0.2").Should().Be("172.17.0.2", "an unparseable hop stops at the proxy");
        Key("172.17.0.2", null, "172.17.0.2").Should().Be("172.17.0.2");
        Key("203.0.113.5", "10.0.0.1, 10.0.0.2").Should().Be("203.0.113.5");
    }

    [Fact]
    public void A_key_that_reached_a_lock_is_remembered_for_a_day_not_an_hour()
    {
        var clock    = new ManualClock(new DateTimeOffset(Now));
        var throttle = new AttemptThrottle(new AttemptThrottleOptions(), clock);
        for (var i = 0; i < 4; i++)
        {
            throttle.TryBegin("pin-profile:9").Allowed.Should().BeTrue();
            clock.Advance(TimeSpan.FromSeconds(throttle.RetryAfterSeconds("pin-profile:9")));
        }

        // A patient guesser waits an hour after the last lock: no free attempts come back.
        clock.Advance(TimeSpan.FromHours(1));
        throttle.TryBegin("pin-profile:9").Allowed.Should().BeTrue();
        throttle.RetryAfterSeconds("pin-profile:9").Should().BeGreaterThan(5, "the curve continues where it was");

        // A day of quiet forgets it; a key that never reached a lock is forgotten after an hour as before.
        clock.Advance(TimeSpan.FromHours(25));
        throttle.TryBegin("pin-profile:9").Allowed.Should().BeTrue();
        throttle.RetryAfterSeconds("pin-profile:9").Should().Be(0);
        throttle.TryBegin("login-user:quiet").Allowed.Should().BeTrue();
        clock.Advance(TimeSpan.FromHours(1));
        throttle.TryBegin("login-user:quiet").Allowed.Should().BeTrue();
        throttle.TryBegin("login-user:quiet").Allowed.Should().BeTrue();
        throttle.RetryAfterSeconds("login-user:quiet").Should().Be(0, "two failures within the hour, after the first was forgotten");
    }

    [Fact]
    public void A_full_table_never_evicts_an_escalated_account_or_pin_counter_and_refuses_new_keys_instead()
    {
        var clock    = new ManualClock(new DateTimeOffset(Now));
        var throttle = new AttemptThrottle(new AttemptThrottleOptions { MaxKeys = 10 }, clock);
        for (var i = 0; i < 3; i++) throttle.TryBegin("pin-profile:target");       // escalated: locked for 5 s
        clock.Advance(TimeSpan.FromSeconds(6));                                       // unlocked, still escalated

        for (var i = 0; i < 30; i++) throttle.TryBegin($"login-user:flood{i}");      // a flood of fresh keys
        throttle.Count.Should().BeLessThanOrEqualTo(10);
        throttle.TryBegin("pin-profile:target").Allowed.Should().BeTrue();
        throttle.RetryAfterSeconds("pin-profile:target").Should().BeGreaterThan(5, "the target's counter survived the flood");

        // Fill the table with escalated keys: a new key is refused, not let in by evicting one.
        for (var k = 0; k < 10; k++)
            for (var i = 0; i < 3; i++) throttle.TryBegin($"pin-profile:locked{k}");
        throttle.Count.Should().Be(10, "every key left has reached a lock");
        var refused = throttle.TryBegin("login-user:newcomer");
        refused.Allowed.Should().BeFalse();
        refused.RetryAfterSeconds.Should().Be(60);
        throttle.RetryAfterSeconds("pin-profile:target").Should().BeGreaterThan(0, "still remembered");
    }

    private static CachedAccessToken Token(int tokenId, int user, int device)
        => new(tokenId, user, device, 1, 1, Now.AddHours(12), false, false, PlayerViewerPolicy.Unrestricted);

    [Fact]
    public void A_profile_switch_or_retired_tokens_stamp_only_their_device()
    {
        var cache = new PlayerTokenCache(new PlayerTokenCacheOptions());
        var generation = cache.Generation;
        cache.DeviceProfilesRevoked(1, keptUserId: 5);
        cache.Store("other-device", Token(1, 5, 2), generation, Now).Should().BeTrue("a switch on device 1 says nothing about device 2");
        cache.Store("same-device", Token(2, 5, 1), generation, Now).Should().BeFalse("a read that raced the switch on its own device is not cached");

        generation = cache.Generation;
        cache.Store("kept", Token(3, 5, 3), generation, Now).Should().BeTrue();
        cache.TokensRetired(3, [3]);
        cache.TryGet("kept", Now).Should().BeNull("a retired token is evicted");
        cache.Store("racing", Token(4, 5, 3), generation, Now).Should().BeFalse();
        cache.Store("elsewhere", Token(5, 6, 4), generation, Now).Should().BeTrue();

        generation = cache.Generation;
        cache.UserChanged(99, 2);
        cache.Store("after-user-change", Token(6, 7, 8), generation, Now).Should().BeFalse("user/device changes still refuse every racing read");
    }

    [Fact]
    public void The_caches_side_maps_stay_bounded_under_churn()
    {
        var cache = new PlayerTokenCache(new PlayerTokenCacheOptions { MaxEntries = 50 });
        for (var i = 0; i < 5_000; i++)
        {
            cache.Store($"t{i}", Token(i, 1_000 + i, 100_000 + i), cache.Generation, Now.AddMilliseconds(i));
            if (i % 3 == 0) cache.DeviceProfilesRevoked(100_000 + i, 1_000 + i);
            if (i % 7 == 0) cache.UserDeleted(1_000 + i, [100_000 + i]);
        }
        cache.Count.Should().BeLessThanOrEqualTo(50);
        cache.TrackedIds.Should().BeLessThanOrEqualTo(4 * 50 + 3, "versions and stamps are pruned to what entries reference");
        cache.Store("fresh", Token(9_999, 77, 88), cache.Generation, Now.AddHours(1)).Should().BeTrue("pruning never blocks later fills");
    }

    [Fact]
    public void Rate_buckets_allow_a_burst_then_refill_and_stay_bounded()
    {
        var clock   = new ManualClock(new DateTimeOffset(Now));
        var buckets = new RateBuckets(new RateBucketOptions(3, TimeSpan.FromSeconds(10), MaxKeys: 100), clock);
        for (var i = 0; i < 3; i++) buckets.TryTake("device:1").Allowed.Should().BeTrue();
        var refused = buckets.TryTake("device:1");
        refused.Allowed.Should().BeFalse();
        refused.RetryAfterSeconds.Should().Be(10);
        buckets.RetryAfterSeconds("device:1").Should().Be(10);
        buckets.TryTake("device:2").Allowed.Should().BeTrue("keys are independent");

        clock.Advance(TimeSpan.FromSeconds(5));
        buckets.RetryAfterSeconds("device:1").Should().Be(5);
        clock.Advance(TimeSpan.FromSeconds(5));
        buckets.TryTake("device:1").Allowed.Should().BeTrue("one request came back after 10 s");
        buckets.TryTake("device:1").Allowed.Should().BeFalse();

        for (var i = 0; i < 1_000; i++) buckets.TryTake($"churn:{i}");
        buckets.Count.Should().BeLessThanOrEqualTo(100);
    }
}
