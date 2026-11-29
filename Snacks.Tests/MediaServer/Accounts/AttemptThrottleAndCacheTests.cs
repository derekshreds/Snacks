using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using FluentAssertions;
using SkiaSharp;
using Snacks.MediaServer;
using Snacks.MediaServer.Accounts;
using Snacks.Tests.MediaServer.Accounts;
using Xunit;

namespace Snacks.Tests.MediaServer.Accounts;

/// <summary>
///     The attempt throttle (3 free failures, then 5 s doubling to 15 min, reserved before verification; the first lock at every free-failure count) and the access-token
///     validation cache (versions, eviction, the fill-race generation guard, bounds). Pure — no host.
/// </summary>
public sealed class AttemptThrottleAndCacheTests
{
    /******************************************************************
     *  Throttle
     ******************************************************************/

    [Fact]
    public void Three_failures_are_free_then_the_lock_starts_at_five_seconds_and_doubles_up_to_fifteen_minutes()
    {
        var clock    = new ManualClock();
        var throttle = new AttemptThrottle(new AttemptThrottleOptions(), clock);

        throttle.TryBegin("k").Allowed.Should().BeTrue();
        throttle.TryBegin("k").Allowed.Should().BeTrue();
        throttle.RetryAfterSeconds("k").Should().Be(0, "two failures are still free");
        throttle.TryBegin("k").Allowed.Should().BeTrue("the third attempt runs");
        throttle.RetryAfterSeconds("k").Should().Be(5, "after the third failure the key is locked for 5 s");

        var refused = throttle.TryBegin("k");
        refused.Should().Be(new ThrottleDecision(false, 5));

        var expected = new[] { 10, 20, 40, 80, 160, 320, 640, 900, 900 };
        foreach (var seconds in expected)
        {
            clock.Advance(TimeSpan.FromSeconds(throttle.RetryAfterSeconds("k")));
            throttle.TryBegin("k").Allowed.Should().BeTrue();
            throttle.RetryAfterSeconds("k").Should().Be(seconds);
        }
    }

    [Fact]
    public void Concurrent_attempts_are_reserved_before_verification_so_only_the_free_ones_run()
    {
        var throttle = new AttemptThrottle(new AttemptThrottleOptions(), new ManualClock());

        var allowed = 0;
        Parallel.For(0, 200, _ => { if (throttle.TryBegin("login-user:target").Allowed) Interlocked.Increment(ref allowed); });

        allowed.Should().Be(3, "every attempt counts before its password is checked");
    }

    [Fact]
    public void A_success_clears_a_key_and_a_cancel_gives_back_only_its_own_reservation()
    {
        var throttle = new AttemptThrottle(new AttemptThrottleOptions(), new ManualClock());
        for (var i = 0; i < 3; i++) throttle.TryBegin("ip", "user");
        throttle.RetryAfterSeconds("ip").Should().Be(5);

        throttle.Succeeded("user");
        throttle.RetryAfterSeconds("user").Should().Be(0);
        throttle.Cancel("ip");
        throttle.RetryAfterSeconds("ip").Should().Be(0, "two failures remain: free again");
        throttle.TryBegin("ip").Allowed.Should().BeTrue();
        throttle.RetryAfterSeconds("ip").Should().Be(5, "the third failure locks again");
    }

    [Fact]
    public void Any_locked_key_refuses_and_reports_the_longest_wait()
    {
        var throttle = new AttemptThrottle(new AttemptThrottleOptions(), new ManualClock());
        for (var i = 0; i < 4; i++) throttle.TryBegin("pin:7:3");

        var decision = throttle.TryBegin("pin:9:3", "pin:7:3");

        decision.Allowed.Should().BeFalse();
        decision.RetryAfterSeconds.Should().Be(5, "the fourth attempt was refused without counting, so the 5 s lock stands");
        throttle.RetryAfterSeconds("pin:9:3").Should().Be(0, "a refused attempt reserves nothing");
    }

    [Fact]
    public void Idle_keys_are_forgotten_and_the_table_stays_bounded()
    {
        var clock    = new ManualClock();
        var throttle = new AttemptThrottle(new AttemptThrottleOptions { MaxKeys = 100 }, clock);
        for (var i = 0; i < 2; i++) throttle.TryBegin("old");
        clock.Advance(TimeSpan.FromHours(2));
        throttle.TryBegin("old");
        throttle.RetryAfterSeconds("old").Should().Be(0, "failures older than an hour no longer count");

        for (var i = 0; i < 1_000; i++) throttle.TryBegin($"spray:{i}");
        throttle.Count.Should().BeLessThanOrEqualTo(100);
    }

    /******************************************************************
     *  Validation cache
     ******************************************************************/

    private static readonly DateTime Now = new(2026, 10, 28, 12, 0, 0, DateTimeKind.Utc);

    private static CachedAccessToken Token(int user = 1, int device = 10, int userVersion = 0, int deviceVersion = 0)
        => new(100, user, device, userVersion, deviceVersion, Now.AddHours(12), false, false, PlayerViewerPolicy.Unrestricted);

    [Fact]
    public void A_cached_token_is_served_until_its_ttl_or_expiry()
    {
        var cache = new PlayerTokenCache(new PlayerTokenCacheOptions { TimeToLive = TimeSpan.FromMinutes(1) });
        cache.Store("h", Token(), cache.Generation, Now).Should().BeTrue();

        cache.TryGet("h", Now.AddSeconds(59)).Should().NotBeNull();
        cache.TryGet("h", Now.AddSeconds(60)).Should().BeNull("the TTL bounds how long a database read is trusted");
        cache.Store("h", Token() with { ExpiresAt = Now.AddSeconds(10) }, cache.Generation, Now);
        cache.TryGet("h", Now.AddSeconds(10)).Should().BeNull("an expired token is never served");
    }

    [Fact]
    public void Version_bumps_evict_at_once_and_only_the_affected_entries()
    {
        var cache = new PlayerTokenCache(new PlayerTokenCacheOptions { TimeToLive = TimeSpan.FromHours(1) });
        cache.Store("x-d1", Token(user: 1, device: 10), cache.Generation, Now);
        cache.Store("x-d2", Token(user: 1, device: 11), cache.Generation, Now);
        cache.Store("y-d3", Token(user: 2, device: 12), cache.Generation, Now);
        cache.Store("x-d3", Token(user: 1, device: 12), cache.Generation, Now);

        cache.DeviceProfilesRevoked(12, keptUserId: 1);
        cache.TryGet("y-d3", Now).Should().BeNull();
        cache.TryGet("x-d3", Now).Should().NotBeNull();

        cache.DeviceChanged(10, 1);
        cache.TryGet("x-d1", Now).Should().BeNull();
        cache.TryGet("x-d2", Now).Should().NotBeNull();

        cache.UserChanged(1, 1);
        cache.TryGet("x-d2", Now).Should().BeNull();
        cache.TryGet("x-d3", Now).Should().BeNull();
    }

    [Fact]
    public void A_hit_whose_user_or_device_version_is_no_longer_current_is_a_miss()
    {
        var cache = new PlayerTokenCache(new PlayerTokenCacheOptions { TimeToLive = TimeSpan.FromHours(1) });
        cache.Store("old", Token(user: 1, device: 10, userVersion: 0), cache.Generation, Now);
        // Another token of the same profile validated later from the database, after a bump: the newer version wins.
        cache.Store("new", Token(user: 1, device: 11, userVersion: 1), cache.Generation, Now).Should().BeTrue();
        cache.TryGet("old", Now).Should().BeNull("its user version is stale even though nothing evicted it");
        cache.TryGet("new", Now).Should().NotBeNull();

        cache.Store("device-old", Token(user: 2, device: 20, deviceVersion: 0), cache.Generation, Now);
        cache.Store("device-new", Token(user: 3, device: 20, deviceVersion: 2), cache.Generation, Now).Should().BeTrue();
        cache.TryGet("device-old", Now).Should().BeNull();
        cache.TryGet("device-new", Now).Should().NotBeNull();
    }

    [Fact]
    public void A_read_that_raced_an_invalidation_is_not_cached()
    {
        var cache = new PlayerTokenCache(new PlayerTokenCacheOptions { TimeToLive = TimeSpan.FromHours(1) });
        var generationBeforeRead = cache.Generation;
        cache.UserChanged(1, 3); // committed while the validation was reading

        cache.Store("h", Token(user: 1, userVersion: 2), generationBeforeRead, Now).Should().BeFalse();
        cache.TryGet("h", Now).Should().BeNull();

        cache.Store("h", Token(user: 1, userVersion: 2), cache.Generation, Now).Should().BeFalse("a newer user version is already known");
        cache.Store("h", Token(user: 1, userVersion: 3), cache.Generation, Now).Should().BeTrue();
    }

    [Fact]
    public void Deleted_users_and_a_cleared_cache_serve_nothing_and_the_size_is_bounded()
    {
        var cache = new PlayerTokenCache(new PlayerTokenCacheOptions { TimeToLive = TimeSpan.FromHours(1), MaxEntries = 50 });
        cache.Store("a", Token(user: 1, device: 10), cache.Generation, Now);
        cache.Store("b", Token(user: 2, device: 10), cache.Generation, Now);
        cache.UserDeleted(1, [10]);
        cache.TryGet("a", Now).Should().BeNull();
        cache.TryGet("b", Now).Should().BeNull("the deleted user's devices go with it");

        for (var i = 0; i < 500; i++) cache.Store($"t{i}", Token(user: 100 + i, device: 1000 + i), cache.Generation, Now.AddMilliseconds(i));
        cache.Count.Should().BeLessThanOrEqualTo(50);
        cache.Clear();
        cache.Count.Should().Be(0);
    }

    /******************************************************************
     *  The first lock at every free-failure count
     ******************************************************************/

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(20)]
    public void At_every_free_failure_count_the_first_lock_lasts_the_initial_lock_and_each_further_wrong_pin_doubles_it(int free)
    {
        // "First lock … each further wrong PIN doubles it": at 0 free failures the first wrong PIN locks for the first lock, not twice it.
        var clock = new ManualClock();
        var throttle = new AttemptThrottle(new AttemptThrottleOptions { FreeFailures = free, InitialLock = TimeSpan.FromSeconds(10), MaxLock = TimeSpan.FromHours(1) }, clock);
        var lockAt = Math.Max(1, free);
        for (var failure = 1; failure < lockAt; failure++)
        {
            throttle.TryBegin("pin:1:2").Allowed.Should().BeTrue();
            throttle.RetryAfterSeconds("pin:1:2").Should().Be(0, $"wrong PIN {failure} of {free} free: no lock");
        }
        foreach (var seconds in new[] { 10, 20, 40 })
        {
            throttle.TryBegin("pin:1:2").Allowed.Should().BeTrue();
            throttle.RetryAfterSeconds("pin:1:2").Should().Be(seconds, $"{free} free: the first lock is 10 s, each further wrong PIN doubles it");
            clock.Advance(TimeSpan.FromSeconds(seconds));
        }
    }
}
