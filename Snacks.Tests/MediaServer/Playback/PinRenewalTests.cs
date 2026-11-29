using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Snacks.Json;
using Snacks.MediaServer.Accounts;
using Snacks.MediaServer.Api.Browse;
using Snacks.MediaServer.Data;
using Snacks.MediaServer.Events;
using Snacks.MediaServer.Playback.Engine;
using Snacks.MediaServer.Playback.Keyframes;
using Snacks.MediaServer.Playback.Sessions;
using Snacks.MediaServer.Realtime;
using Snacks.Tests.MediaServer.Accounts;
using Snacks.Tests.MediaServer.Browse;
using Snacks.Tests.MediaServer.Events;
using Snacks.Tests.Pipeline;
using Xunit;

namespace Snacks.Tests.MediaServer.Playback;

/// <summary>
///     Renewing a PIN profile's access token while a film plays, over the real player API: a renewal needs a live session of the
///     bearer's own profile that is playing (an advancing position), every condition is read again under the mint lock, and the
///     owner's hardening options hold. Paused, ended or other-profile sessions renew nothing. Synthetic names; generated clips.
/// </summary>
[Collection("EnvConfigOverrides")]
public sealed class PinRenewalTests(PlaybackTestMedia media) : IClassFixture<PlaybackTestMedia>
{
    private const string Pin = "4826";

    private static string Base(string sessionId) => "/api/media/v1/playback/sessions/" + sessionId + "/";

    private static DateTime Stamp(JsonNode? node) => DateTime.Parse(node!.GetValue<string>(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);

    private static DateTime Now(SessionHarness h) => h.Clock.GetUtcNow().UtcDateTime;

    private static async Task<(HttpStatusCode Status, JsonObject Body)> RenewAsync(SessionHarness h, string refreshToken, int profileId, string? bearer)
    {
        var response = await h.Browse.Accounts.SendAsync(HttpMethod.Post, "auth/token", bearer, new { refreshToken, profileId, renew = true });
        return (response.StatusCode, await AccountsHarness.JsonAsync(response));
    }

    private static void PinRequired((HttpStatusCode Status, JsonObject Body) answer, string because)
    {
        answer.Status.Should().Be(HttpStatusCode.Forbidden, because);
        answer.Body["error"]!.GetValue<string>().Should().Be("pin_required", because);
        answer.Body.ContainsKey("accessToken").Should().BeFalse(because);
    }

    private static async Task<HttpResponseMessage> ProgressAsync(SessionHarness h, BrowseHarness.Profile profile, string sessionId, double position, string state = "playing")
        => await h.SendAsync(profile, HttpMethod.Post, Base(sessionId) + "progress", new { positionSeconds = position, state });

    private static async Task<string> SessionAsync(SessionHarness h, BrowseHarness.Profile profile, int item, object? deviceProfile = null)
        => (await h.CreateAsync(profile, new { itemId = item, startPositionSeconds = 0, profile = deviceProfile ?? Profiles.Electron }))["sessionId"]!.GetValue<string>();

    /// <summary>
    ///     Keeps <paramref name="session"/>'s lease until <paramref name="until"/>, one report every <see cref="KeepAliveStep"/>: <paramref name="state"/> at
    ///     <paramref name="position"/> — or, without a state, <c>playing</c> on a loop of the 24 s clip (5 s, 15 s, 5 s …: every second
    ///     report plays on), as a playing player reports (the owner's playing rule, on by default, renews only then).
    /// </summary>
    private static async Task KeepAliveAsync(SessionHarness h, BrowseHarness.Profile profile, string session, DateTime until, string? state = null, double position = 5)
    {
        var loop = 0;
        Task<HttpResponseMessage> Report() => state == null ? ProgressAsync(h, profile, session, ++loop % 2 == 0 ? 5 : 15, "playing") : ProgressAsync(h, profile, session, position, state);
        while (Now(h) + KeepAliveStep <= until)
        {
            h.Clock.Advance(KeepAliveStep);
            (await Report()).StatusCode.Should().Be(HttpStatusCode.OK);
        }
        if (until > Now(h)) h.Clock.Advance(until - Now(h));
        (await Report()).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    /// <summary>
    ///     The keep-alive's step — one second short of the 60 s lease (<c>PlaybackSession.Lease</c>), never the whole of it. The sweeper
    ///     sweeps at once when a session registers (<c>PlaybackSessionManager.RunWhileEnabledAsync</c>), on the thread pool; a step of the
    ///     whole lease before a report would leave the session at <c>ExpiresAt == now</c>, so a wake sweep that ran late on a loaded host
    ///     would end it <c>Expired</c> and the report would meet 410. Every step and the last one (to <c>until</c>) stay inside the lease.
    /// </summary>
    private static readonly TimeSpan KeepAliveStep = TimeSpan.FromSeconds(59);

    /// <summary> Sets one media server setting through the admin API (any JSON value). </summary>
    private static async Task SetAsync(SessionHarness h, string name, JsonNode value)
    {
        var settings = (await AccountsHarness.JsonAsync(await h.Browse.Accounts.Client.GetAsync("/api/media-server/settings")))["settings"]!.AsObject();
        settings[name] = value;
        (await h.Browse.Accounts.Client.PutAsync("/api/media-server/settings", new StringContent(settings.ToJsonString(), Encoding.UTF8, "application/json")))
            .StatusCode.Should().Be(HttpStatusCode.OK);
    }

    /// <summary> A harness whose PIN tokens live <paramref name="pinToken"/> (a renewal extends one only near its end). </summary>
    private async Task<(SessionHarness H, int Movie)> StartWithPinTokensAsync(TimeSpan pinToken, PlaybackSessionOptions? options = null, int maxTokens = 10)
    {
        var h = await SessionHarness.StartAsync(options, s => s.AddSingleton(new PlayerAccountOptions { AccessTokenLifetime = pinToken, MaxAccessTokensPerProfile = maxTokens }));
        var movie = h.Movie();
        await h.UseMediaAsync(movie, media.Get("h264.mkv"));
        return (h, movie);
    }

    /// <summary> Two household PIN profiles; the device signed in by the first, switched to the second with its PIN. </summary>
    private static async Task<(BrowseHarness.Profile B, int A, string Refresh, int DeviceId)> HouseholdAsync(SessionHarness h, string tag)
    {
        var accounts = h.Browse.Accounts;
        var a = (await accounts.CreatePlayerAsync(tag + "-a", new { pin = Pin, isHouseholdProfile = true }))["id"]!.GetValue<int>();
        var b = (await accounts.CreatePlayerAsync(tag + "-b", new { pin = Pin, isHouseholdProfile = true }))["id"]!.GetValue<int>();
        var login = await accounts.LoginAsync(tag + "-a", deviceName: "Household device");
        var bToken = await accounts.TokenAsync(login.RefreshToken, b, Pin);
        int deviceId;
        await using (var db = h.Browse.Db()) deviceId = await db.PlayerAccessTokens.Where(t => t.PlayerUserId == b).Select(t => t.PlayerDeviceId).FirstAsync();
        return (new BrowseHarness.Profile(b, bToken, login.RefreshToken), a, login.RefreshToken, deviceId);
    }

    /******************************************************************
     *  Every condition read again under the mint lock
     ******************************************************************/

    /// <summary>
    ///     A household device playing B (a PIN profile) whose 2 min PIN token is near its end; <paramref name="between"/> runs after the renewal's
    ///     checks outside the mint lock and before the lock (<see cref="PlayerAccountService.RenewalChecked"/>). Returns the renewal's answer.
    /// </summary>
    private async Task<(HttpStatusCode Status, JsonObject Body)> RenewAcrossAsync(string tag, Func<SessionHarness, (BrowseHarness.Profile B, int A, string Refresh, string Session), Task> between,
                                                                                 bool playingRule = true)
    {
        var (h, movie) = await StartWithPinTokensAsync(TimeSpan.FromMinutes(2), maxTokens: 2);
        await using var _ = h;
        if (!playingRule) await SetAsync(h, "pinRenewalRequiresPlaying", false);
        var (b, a, refresh, _) = await HouseholdAsync(h, tag);
        var session = await SessionAsync(h, b, movie);
        await KeepAliveAsync(h, b, session, Now(h) + TimeSpan.FromMinutes(1));
        var service = h.Services.GetRequiredService<PlayerAccountService>();
        var ran = false;
        service.RenewalChecked = async () =>
        {
            service.RenewalChecked = null;
            ran = true;
            await between(h, (b, a, refresh, session));
        };
        var answer = await RenewAsync(h, refresh, b.UserId, b.AccessToken);
        ran.Should().BeTrue("the renewal passed its checks outside the lock");
        return answer;
    }

    /******************************************************************
     *  The owner's hardening options (off by default)
     ******************************************************************/

    [FfmpegFact]
    public async Task By_default_renewal_needs_playing_and_no_runtime_cap_and_with_the_playing_rule_off_a_paused_session_renews()
    {
        // A paused player may go to the PIN screen: the playing rule is on by default, the runtime cap off; the owner can turn the rule off,
        // and then a session that only reports paused keeps renewing.
        var (h, movie) = await StartWithPinTokensAsync(TimeSpan.FromMinutes(10));
        await using var _ = h;
        var settings = (await AccountsHarness.JsonAsync(await h.Browse.Accounts.Client.GetAsync("/api/media-server/settings")))["settings"]!;
        settings["pinRenewalRequiresPlaying"]!.GetValue<bool>().Should().BeTrue("on by default");
        settings["pinRenewalPlayingWindowMinutes"]!.GetValue<int>().Should().Be(10);
        settings["pinRenewalCapToRuntime"]!.GetValue<bool>().Should().BeFalse("off by default");
        new Snacks.MediaServer.MediaServerSettings().PinRenewalRequiresPlaying.Should().BeTrue();

        var kid = await KidAsync(h, "rule-default");
        var session = await SessionAsync(h, kid, movie);
        await KeepAliveAsync(h, kid, session, Now(h) + TimeSpan.FromMinutes(9) - TimeSpan.FromSeconds(30), state: "paused");
        PinRequired(await RenewAsync(h, kid.RefreshToken, kid.UserId, kid.AccessToken), "paused since it started: no playing within 10 min");

        await SetAsync(h, "pinRenewalRequiresPlaying", false);
        var renewed = await RenewAsync(h, kid.RefreshToken, kid.UserId, kid.AccessToken);
        renewed.Status.Should().Be(HttpStatusCode.OK, "the rule off: a live session is all a renewal asks");
        Stamp(renewed.Body["expiresAt"]).Should().Be(Now(h) + TimeSpan.FromMinutes(30), "no runtime cap by default (the 24 s clip ended long ago)");
    }

    /// <summary> A PIN profile (not a household one) signed in on its own device, its access token minted with the PIN. </summary>
    private static async Task<BrowseHarness.Profile> KidAsync(SessionHarness h, string username)
    {
        var id = (await h.Browse.Accounts.CreatePlayerAsync(username, new { pin = Pin }))["id"]!.GetValue<int>();
        var login = await h.Browse.Accounts.LoginAsync(username);
        return new BrowseHarness.Profile(id, await h.Browse.Accounts.TokenAsync(login.RefreshToken, id, Pin), login.RefreshToken);
    }

    [FfmpegFact]
    public async Task Playing_renews_a_pause_is_refused_at_once_buffering_after_play_renews_within_the_window_and_playing_again_renews()
    {
        // The playing rule (on by default): playing → renews. A pause — the latest report of the device's live sessions says "paused" — is
        // refused at once, not renewed for up to 10 min after the last playing report (the player already counts a pause so). Buffering
        // after playing (not a pause) renews within the window; past it → 403; a new advancing playing report renews
        // again (a refusal is not sticky). "Advancing": a playing report more than 0.5 s past the position the session last recorded.
        var (h, movie) = await StartWithPinTokensAsync(TimeSpan.FromMinutes(10));
        await using var _ = h;
        var kid = await KidAsync(h, "rule-playing");
        var session = await SessionAsync(h, kid, movie);
        h.Clock.Advance(TimeSpan.FromSeconds(20));
        (await ProgressAsync(h, kid, session, 6, "playing")).StatusCode.Should().Be(HttpStatusCode.OK);   // it plays: 0 → 6
        var playedAt = Now(h);
        var first = await RenewAsync(h, kid.RefreshToken, kid.UserId, kid.AccessToken);
        first.Status.Should().Be(HttpStatusCode.OK, "it plays");
        var token = first.Body["accessToken"]!.GetValue<string>();
        var current = kid with { AccessToken = token };
        await KeepAliveAsync(h, current, session, playedAt + TimeSpan.FromMinutes(2), state: "paused");   // then pauses at 5
        PinRequired(await RenewAsync(h, kid.RefreshToken, kid.UserId, token), "the latest report says paused — refused at once, though it played 2 min ago");
        (await ProgressAsync(h, current, session, 5, "buffering")).StatusCode.Should().Be(HttpStatusCode.OK);
        var second = await RenewAsync(h, kid.RefreshToken, kid.UserId, token);
        second.Status.Should().Be(HttpStatusCode.OK, "the latest report is no pause, and it played 2 min ago: within the 10 min window");
        token = second.Body["accessToken"]!.GetValue<string>();
        current = kid with { AccessToken = token };
        await KeepAliveAsync(h, current, session, playedAt + TimeSpan.FromMinutes(11), state: "buffering");
        PinRequired(await RenewAsync(h, kid.RefreshToken, kid.UserId, token), "buffering for 11 min: no advancing playing report within 10");
        (await ProgressAsync(h, current, session, 5, "playing")).StatusCode.Should().Be(HttpStatusCode.OK);   // "playing" at the same place
        (await ProgressAsync(h, current, session, 5.3, "playing")).StatusCode.Should().Be(HttpStatusCode.OK); // 0.3 s on: within the jitter
        h.Clock.Advance(TimeSpan.FromSeconds(7));
        PinRequired(await RenewAsync(h, kid.RefreshToken, kid.UserId, token), "a playing report that does not move on is no playback");
        (await ProgressAsync(h, current, session, 9, "playing")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await RenewAsync(h, kid.RefreshToken, kid.UserId, token)).Status.Should().Be(HttpStatusCode.OK, "it plays again");
    }

    [FfmpegFact]
    public async Task The_latest_advancing_playing_report_of_the_devices_sessions_counts_and_a_buffering_one_never_does()
    {
        // Two sessions of the profile on the device: A played 11 min ago and has been buffering since; B then reports buffering that moves on (a
        // buffering report is no playback: still refused), then playing that moves on — the latest advancing report of any of them counts.
        // And the latest report of any of them must not say paused — A pausing after B played refuses again.
        var (h, movie) = await StartWithPinTokensAsync(TimeSpan.FromMinutes(10));
        await using var _ = h;
        var kid = await KidAsync(h, "rule-latest");
        var a = await SessionAsync(h, kid, movie);
        h.Clock.Advance(TimeSpan.FromSeconds(20));
        (await ProgressAsync(h, kid, a, 6, "playing")).StatusCode.Should().Be(HttpStatusCode.OK);
        var playedAt = Now(h);
        await KeepAliveAsync(h, kid, a, playedAt + TimeSpan.FromMinutes(9), state: "buffering");
        var renewed = await RenewAsync(h, kid.RefreshToken, kid.UserId, kid.AccessToken);
        renewed.Status.Should().Be(HttpStatusCode.OK, "A played 9 min ago");
        var current = kid with { AccessToken = renewed.Body["accessToken"]!.GetValue<string>() };
        await KeepAliveAsync(h, current, a, playedAt + TimeSpan.FromMinutes(11), state: "buffering");
        var b = await SessionAsync(h, current, movie);
        (await ProgressAsync(h, current, b, 3, "buffering")).StatusCode.Should().Be(HttpStatusCode.OK);
        h.Clock.Advance(TimeSpan.FromSeconds(5));
        (await ProgressAsync(h, current, b, 9, "buffering")).StatusCode.Should().Be(HttpStatusCode.OK);
        PinRequired(await RenewAsync(h, kid.RefreshToken, kid.UserId, current.AccessToken), "buffering that moves on is no playing report; A's was 11 min ago");
        (await ProgressAsync(h, current, b, 15, "playing")).StatusCode.Should().Be(HttpStatusCode.OK);
        var again = await RenewAsync(h, kid.RefreshToken, kid.UserId, current.AccessToken);
        again.Status.Should().Be(HttpStatusCode.OK, "B's advancing playing report is the latest of the device's sessions (A's, 11 min old, is not the one that counts)");
        current = kid with { AccessToken = again.Body["accessToken"]!.GetValue<string>() };
        h.Clock.Advance(TimeSpan.FromMinutes(2));
        (await ProgressAsync(h, current, b, 20, "playing")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await ProgressAsync(h, current, a, 5, "paused")).StatusCode.Should().Be(HttpStatusCode.OK);
        PinRequired(await RenewAsync(h, kid.RefreshToken, kid.UserId, current.AccessToken), "the latest report of the device's sessions (A's) says paused");
        (await ProgressAsync(h, current, b, 21, "playing")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await RenewAsync(h, kid.RefreshToken, kid.UserId, current.AccessToken)).Status.Should().Be(HttpStatusCode.OK, "B's playing report is the latest again");
    }

    /// <summary> A new profile (no restrictions; a PIN when given), signed in on a new device, with its access token (minted with the PIN). </summary>
    private static async Task<BrowseHarness.Profile> ProfileAsync(SessionHarness h, string username, string? pin = null, object? extra = null, string device = "Test device")
    {
        var body = JsonNode.Parse(JsonSerializer.Serialize(extra ?? new { }))!.AsObject();
        if (pin != null) body["pin"] = pin;
        var player = await h.Browse.Accounts.CreatePlayerAsync(username, body);
        var id = player["id"]!.GetValue<int>();
        var login = await h.Browse.Accounts.LoginAsync(username, deviceName: device);
        var token = login.AccessToken ?? await h.Browse.Accounts.TokenAsync(login.RefreshToken, id, pin);
        return new BrowseHarness.Profile(id, token, login.RefreshToken);
    }

    /// <summary> Another device of <paramref name="profile"/>'s user: its refresh token and a fresh access token (with the PIN). </summary>
    private static async Task<BrowseHarness.Profile> DeviceAsync(SessionHarness h, string username, int profileId, string? pin, string device)
    {
        var login = await h.Browse.Accounts.LoginAsync(username, deviceName: device);
        var token = login.AccessToken ?? await h.Browse.Accounts.TokenAsync(login.RefreshToken, profileId, pin);
        return new BrowseHarness.Profile(profileId, token, login.RefreshToken);
    }

    private async Task<(SessionHarness H, int Movie)> StartMovieAsync(PlaybackSessionOptions? options = null, Action<IServiceCollection>? services = null)
    {
        var h = await SessionHarness.StartAsync(options, services);
        var movie = h.Movie();
        await h.UseMediaAsync(movie, media.Get("h264.mkv"));
        return (h, movie);
    }

    /// <summary>
    ///     Keeps <paramref name="session"/>'s lease until <paramref name="until"/>: a <c>playing</c> report a minute, with
    ///     <paramref name="profile"/>'s token. A renewal needs an advancing playing position within 10 min (on by default) — the 24 s
    ///     clip plays a loop here: every other report is 10 s on from the one before.
    /// </summary>
    private static async Task KeepAliveEachMinuteAsync(SessionHarness h, BrowseHarness.Profile profile, string session, DateTime until)
    {
        while (Now(h) + TimeSpan.FromMinutes(1) <= until)
        {
            h.Clock.Advance(TimeSpan.FromMinutes(1));
            (await PlayingAsync(h, profile, session)).StatusCode.Should().Be(HttpStatusCode.OK);
        }
        if (until > Now(h)) h.Clock.Advance(until - Now(h));
        (await PlayingAsync(h, profile, session)).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    private static int _loop;

    /// <summary> A <c>playing</c> report of the looping clip: 5 s, 15 s, 5 s, 15 s … (each second one plays on). </summary>
    private static Task<HttpResponseMessage> PlayingAsync(SessionHarness h, BrowseHarness.Profile profile, string session)
        => ProgressAsync(h, profile, session, Interlocked.Increment(ref _loop) % 2 == 0 ? 5 : 15, "playing");

    /// <summary> A PIN profile's own access token lives 10 min here, so a renewal at its end extends it. </summary>
    private static void ShortPinTokens(IServiceCollection services)
        => services.AddSingleton(new Snacks.MediaServer.Accounts.PlayerAccountOptions { AccessTokenLifetime = TimeSpan.FromMinutes(10) });

    /******************************************************************
     *  A PIN profile's token renewed while it plays
     ******************************************************************/

    [FfmpegFact]
    public async Task A_pin_profiles_token_is_renewed_during_its_own_live_session_on_its_own_device_and_refused_in_every_other_case()
    {
        // A renewal must extend the token it renews by at least a minute, so each one is made near its bearer's end, as
        // the player makes it (expiresAt − 60 s); the PIN token lives 10 min here.
        var (h, movie) = await StartMovieAsync(services: ShortPinTokens);
        await using var _ = h;
        var kid = await ProfileAsync(h, "pin-renew", Pin);
        var pinTokenEnds = Now(h) + TimeSpan.FromMinutes(10);
        async Task<(HttpStatusCode Status, JsonObject Body)> Renew(string? bearer, string? refresh = null)
        {
            h.Clock.Advance(TimeSpan.FromSeconds(7));             // the device's token budget refills one request per 6 s
            return await RenewAsync(h, refresh ?? kid.RefreshToken, kid.UserId, bearer);
        }
        void Refused((HttpStatusCode Status, JsonObject Body) answer, string because)
        {
            answer.Status.Should().Be(HttpStatusCode.Forbidden, because);
            answer.Body["error"]!.GetValue<string>().Should().Be("pin_required", because + " — exactly as without the feature");
        }

        Refused(await Renew(kid.AccessToken), "no playback session of the profile on this device");
        var session = await SessionAsync(h, kid, movie);
        await KeepAliveEachMinuteAsync(h, kid, session, pinTokenEnds - TimeSpan.FromSeconds(67));
        var renewed = await Renew(kid.AccessToken);              // at the PIN token's end − 60 s
        renewed.Status.Should().Be(HttpStatusCode.OK, renewed.Body.ToJsonString());
        Stamp(renewed.Body["expiresAt"]).Should().Be(Now(h) + TimeSpan.FromMinutes(30), "a renewed token lives 30 min");
        renewed.Body["user"]!["id"]!.GetValue<int>().Should().Be(kid.UserId);
        var token = renewed.Body["accessToken"]!.GetValue<string>();
        token.Should().NotBe(kid.AccessToken);
        (await h.Browse.Accounts.MeStatusAsync(token)).Should().Be(HttpStatusCode.OK, "the renewal is PIN-verified like the token it renews");
        (await h.Browse.Accounts.MeStatusAsync(kid.AccessToken)).Should().Be(HttpStatusCode.OK, "the old token stays valid until its own expiry");
        Refused(await Renew(token), "renewed again at once it would end 7 s later than the token it renews — less than a minute");
        var current = kid with { AccessToken = token };
        await KeepAliveEachMinuteAsync(h, current, session, Stamp(renewed.Body["expiresAt"]) - TimeSpan.FromSeconds(67));
        var chained = await Renew(token);
        chained.Status.Should().Be(HttpStatusCode.OK, "a renewal renews too (the chain), near its end");
        var chainedToken = chained.Body["accessToken"]!.GetValue<string>();
        current = kid with { AccessToken = chainedToken };
        await KeepAliveEachMinuteAsync(h, current, session, Stamp(chained.Body["expiresAt"]) - TimeSpan.FromSeconds(67));

        Refused(await Renew(null), "no bearer");
        Refused(await Renew("snpa_not-a-token"), "a bearer that is no token");
        Refused(await Renew(h.Browse.Adult.AccessToken), "the bearer of another profile");
        var other = await DeviceAsync(h, "pin-renew", kid.UserId, Pin, "Other device");
        Refused(await Renew(other.AccessToken), "the bearer of another device of the same profile");
        Refused(await Renew(other.AccessToken, other.RefreshToken), "that device has no live session of the profile");
        var mine = await DeviceAsync(h, "pin-renew", kid.UserId, Pin, "Third device");
        Refused(await Renew(mine.AccessToken, kid.RefreshToken), "a bearer minted on another device, presented with this device's refresh token");
        Refused(await Renew(token), "an expired bearer (the first renewal's token ran out)");
        (await PlayingAsync(h, current, session)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await Renew(chainedToken)).Status.Should().Be(HttpStatusCode.OK, "the live chain's token still renews");

        // A token minted without the PIN for this profile (it validates nowhere: defence in depth) is never renewed.
        await using (var db = h.Browse.Db())
        {
            var device = await db.PlayerDevices.Where(d => d.PlayerUserId == kid.UserId).OrderBy(d => d.Id).FirstAsync();
            db.PlayerAccessTokens.Add(new PlayerAccessToken
            {
                TokenHash = Snacks.MediaServer.Accounts.PlayerTokenFormat.Hash("snpa_unverified-token"), PlayerUserId = kid.UserId, PlayerDeviceId = device.Id,
                CreatedAt = Now(h), ExpiresAt = Now(h) + TimeSpan.FromSeconds(90), PinVerified = false,
            });
            await db.SaveChangesAsync();
        }
        Refused(await Renew("snpa_unverified-token"), "a bearer that was not PIN-verified");

        // The lease lapsed (no report for more than 60 s): not live — even before the sweep ends it. A fresh PIN token (10 min) at its end renews.
        var fresh = await h.Browse.Accounts.TokenAsync(kid.RefreshToken, kid.UserId, Pin);
        var freshEnds = Now(h) + TimeSpan.FromMinutes(10);
        h.Clock.Advance(TimeSpan.FromSeconds(61));
        Refused(await Renew(fresh), "the session's lease lapsed");
        (await h.Sessions.SweepAsync()).Should().Be(1);
        var again = await SessionAsync(h, kid with { AccessToken = fresh }, movie);
        await KeepAliveEachMinuteAsync(h, kid with { AccessToken = fresh }, again, freshEnds - TimeSpan.FromSeconds(67));
        (await Renew(fresh)).Status.Should().Be(HttpStatusCode.OK, "a live session again");
        (await h.SendAsync(kid with { AccessToken = fresh }, HttpMethod.Delete, Base(again).TrimEnd('/'))).StatusCode.Should().Be(HttpStatusCode.NoContent);
        Refused(await Renew(fresh), "the session ended");

        // Not on sign-in: a PIN profile's sign-in still gets no access token.
        var login = await h.Browse.Accounts.SendAsync(HttpMethod.Post, "auth/login", body: new
        {
            username = "pin-renew", password = AccountsHarness.Password, deviceName = "Renew device", platform = "linux", renew = true,
        });
        var json = await AccountsHarness.JsonAsync(login);
        login.StatusCode.Should().Be(HttpStatusCode.OK);
        json["accessToken"].Should().BeNull("renew means nothing to /auth/login");
    }

    [FfmpegFact]
    public async Task A_renewal_chain_never_ends_later_than_24_h_after_the_pin_and_the_profile_locks_within_30_min_of_its_last_session()
    {
        // Every renewal extends the token it renews by at least a minute — the PIN token lives 30 min here, so the
        // chain renews every 29 min from the start.
        var (h, movie) = await StartMovieAsync(services: s => s.AddSingleton(new Snacks.MediaServer.Accounts.PlayerAccountOptions { AccessTokenLifetime = TimeSpan.FromMinutes(30) }));
        await using var _ = h;
        var kid = await ProfileAsync(h, "pin-chain", Pin);
        var pinAt = Now(h);
        var session = await SessionAsync(h, kid, movie);
        var bearer = kid.AccessToken;
        DateTime expires = default;
        var renewals = 0;
        while (true)
        {
            // Every 29 min: a report a minute (the lease, with the token the player holds now) and a renewal (at expiresAt − 60 s).
            var current = kid with { AccessToken = bearer };
            for (var i = 0; i < 29; i++)
            {
                h.Clock.Advance(TimeSpan.FromMinutes(1));
                var beat = await PlayingAsync(h, current, session);
                beat.StatusCode.Should().Be(HttpStatusCode.OK, $"renewal {renewals}, minute {i + 1}: {await beat.Content.ReadAsStringAsync()}");
            }
            var (status, body) = await RenewAsync(h, kid.RefreshToken, kid.UserId, bearer);
            if (status != HttpStatusCode.OK)
            {
                status.Should().Be(HttpStatusCode.Forbidden);
                body["error"]!.GetValue<string>().Should().Be("pin_required");
                break;
            }
            renewals++;
            expires = Stamp(body["expiresAt"]);
            expires.Should().Be(new[] { Now(h) + TimeSpan.FromMinutes(30), pinAt + TimeSpan.FromHours(24) }.Min(), $"renewal {renewals}");
            bearer = body["accessToken"]!.GetValue<string>();
            renewals.Should().BeLessThan(80);
            if (expires == pinAt + TimeSpan.FromHours(24))
            {
                // The horizon: this token is the chain's last. At its end the PIN is due, the session still live.
                var final = kid with { AccessToken = bearer };
                while (Now(h) < expires - TimeSpan.FromMinutes(1))
                {
                    h.Clock.Advance(TimeSpan.FromMinutes(1));
                    (await PlayingAsync(h, final, session)).StatusCode.Should().Be(HttpStatusCode.OK);
                }
                // A minute before the horizon a renewal would end where the token it renews ends — refused, so the player stops renewing
                // and asks for the PIN (a 200 with the same expiry would have a player renewing before every request in its last minute
                // spend the device's token budget, the PIN entry due at the horizon included).
                var (atHorizon, refused) = await RenewAsync(h, kid.RefreshToken, kid.UserId, bearer);
                atHorizon.Should().Be(HttpStatusCode.Forbidden, "a renewal that would not extend the token is refused");
                refused["error"]!.GetValue<string>().Should().Be("pin_required");
                refused.ContainsKey("accessToken").Should().BeFalse();
                h.Clock.Advance(expires - Now(h) + TimeSpan.FromSeconds(1));
                (status, body) = await RenewAsync(h, kid.RefreshToken, kid.UserId, bearer);
                status.Should().Be(HttpStatusCode.Forbidden, "past the horizon");
                body["error"]!.GetValue<string>().Should().Be("pin_required");
                break;
            }
        }
        expires.Should().Be(pinAt + TimeSpan.FromHours(24), "the chain's last token ends exactly 24 h after the PIN was entered");
        renewals.Should().BeGreaterThan(45, "a film started within the 24 h keeps playing on renewals until then");
        (await h.Browse.Accounts.MeStatusAsync(bearer)).Should().Be(HttpStatusCode.Unauthorized, "past the horizon the PIN is due whatever plays");

        // Once its last session ends, the profile locks within the renewed token's 30 min.
        var fresh = await DeviceAsync(h, "pin-chain", kid.UserId, Pin, "Second device");
        var freshEnds = Now(h) + TimeSpan.FromMinutes(30);
        var second = await SessionAsync(h, fresh, movie);
        await KeepAliveEachMinuteAsync(h, fresh, second, freshEnds - TimeSpan.FromMinutes(1));   // a renewal is made near its bearer's end
        var (ok, renewal) = await RenewAsync(h, fresh.RefreshToken, kid.UserId, fresh.AccessToken);
        ok.Should().Be(HttpStatusCode.OK);
        var last = renewal["accessToken"]!.GetValue<string>();
        (await h.SendAsync(fresh, HttpMethod.Delete, Base(second).TrimEnd('/'))).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await RenewAsync(h, fresh.RefreshToken, kid.UserId, last)).Status.Should().Be(HttpStatusCode.Forbidden, "no session: no renewal");
        h.Clock.Advance(TimeSpan.FromMinutes(30) + TimeSpan.FromSeconds(1));
        (await h.Browse.Accounts.MeStatusAsync(last)).Should().Be(HttpStatusCode.Unauthorized, "locked again 30 min after its last renewal");
    }

    [FfmpegFact]
    public async Task Renewals_spend_the_devices_token_request_budget_and_one_every_29_min_has_a_wide_margin()
    {
        var (h, movie) = await StartMovieAsync(services: ShortPinTokens);
        await using var _ = h;
        var kid = await ProfileAsync(h, "pin-budget", Pin);
        var ends = Now(h) + TimeSpan.FromMinutes(10);
        var session = await SessionAsync(h, kid, movie);
        await KeepAliveEachMinuteAsync(h, kid, session, ends - TimeSpan.FromMinutes(1));   // near the token's end and a full bucket: 10 requests
        var statuses = new List<HttpStatusCode>();
        for (var i = 0; i < 11; i++) statuses.Add((await RenewAsync(h, kid.RefreshToken, kid.UserId, kid.AccessToken)).Status);
        statuses.Take(10).Should().OnlyContain(s => s == HttpStatusCode.OK, "the burst: 10 per device");
        statuses[10].Should().Be(HttpStatusCode.TooManyRequests, "renewals count against the device's token budget");
        var options = new Snacks.MediaServer.Accounts.PlayerAccountOptions();
        (TimeSpan.FromMinutes(29) / options.TokenRequestRefill).Should().BeGreaterThan(250, "one renewal per 29 min against a refill every 6 s: ~290 × margin");
        options.RenewedAccessTokenLifetime.Should().Be(TimeSpan.FromMinutes(30));
        options.PinRenewalHorizon.Should().Be(TimeSpan.FromHours(24));
    }

    /******************************************************************
     *  The bearer must be the renewed profile's
     ******************************************************************/

    [FfmpegFact]
    public async Task Another_profiles_pin_verified_bearer_never_renews_a_profile_whose_session_still_runs_on_the_device()
    {
        // The reachable case: B's tokens expired and were purged while its session's lease still runs, so minting A on the
        // device deleted nothing (switched 0) and ended nothing. A's PIN-verified bearer, near its own end (a renewal would extend it),
        // presented for B: refused — the bearer must belong to the profile it renews.
        var (h, movie) = await StartWithPinTokensAsync(TimeSpan.FromMinutes(2), new PlaybackSessionOptions
        {
            SweepInterval = TimeSpan.FromHours(1), ReplacedRenditionGrace = TimeSpan.FromMilliseconds(300), Lease = TimeSpan.FromMinutes(15),
        });
        await using var _ = h;
        var (b, a, refresh, device) = await HouseholdAsync(h, "bearer");
        var session = await SessionAsync(h, b, movie);
        h.Clock.Advance(TimeSpan.FromSeconds(10));
        (await ProgressAsync(h, b, session, 10)).StatusCode.Should().Be(HttpStatusCode.OK);   // B plays (its last report before its token went)
        await using (var db = h.Browse.Db()) await db.PlayerAccessTokens.Where(t => t.PlayerUserId == b.UserId).ExecuteDeleteAsync();   // the purge
        var aToken = await h.Browse.Accounts.TokenAsync(refresh, a, Pin);
        h.Sessions.HasLiveSession(b.UserId, device).Should().BeTrue("nothing ended B's session: the switch deleted no token of it");
        h.Clock.Advance(TimeSpan.FromMinutes(1));
        PinRequired(await RenewAsync(h, refresh, b.UserId, aToken), "A's bearer for B");
        h.Sessions.Find(session, b.UserId).Live.Should().NotBeNull();
        var renewedA = await RenewAsync(h, refresh, a, aToken);
        PinRequired(renewedA, "A has no live session on the device");
    }

    [FfmpegFact]
    public async Task A_bearer_retired_between_the_renewal_checks_and_the_mint_lock_is_refused()
    {
        // MaxAccessTokensPerProfile 2: two PIN mints of B on the device retire the bearer (no version bump, no session ended).
        var answer = await RenewAcrossAsync("mint-retired", async (h, x) =>
        {
            for (var i = 0; i < 2; i++) await h.Browse.Accounts.TokenAsync(x.Refresh, x.B.UserId, Pin);
            (await h.Browse.Accounts.MeStatusAsync(x.B.AccessToken)).Should().Be(HttpStatusCode.Unauthorized, "the bearer was retired");
            h.Sessions.Find(x.Session, x.B.UserId).Live.Should().NotBeNull("its session still runs");
        });
        PinRequired(answer, "the bearer is gone when the lock is taken");
    }

    [FfmpegFact]
    public async Task A_profile_switch_on_the_device_between_the_renewal_checks_and_the_mint_lock_is_refused()
    {
        var answer = await RenewAcrossAsync("mint-switch", async (h, x) => await h.Browse.Accounts.TokenAsync(x.Refresh, x.A, Pin));
        PinRequired(answer, "the device now plays for A");
    }

    [FfmpegTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_session_stopped_from_another_device_between_the_renewal_checks_and_the_mint_lock_is_refused(bool playingRule)
    {
        // The bearer stays (a stop is no credential change): only the live-session condition, read again under the lock, refuses it — with the
        // owner's playing rule on (its last advancing report counts live sessions only) and off (then the in-lock live-session check alone).
        var tag = playingRule ? "mint-stop" : "mint-stop-off";
        var answer = await RenewAcrossAsync(tag, async (h, x) =>
        {
            var login = await h.Browse.Accounts.LoginAsync(tag + "-b", deviceName: "Elsewhere");
            var elsewhere = new BrowseHarness.Profile(x.B.UserId, await h.Browse.Accounts.TokenAsync(login.RefreshToken, x.B.UserId, Pin), login.RefreshToken);
            (await h.SendAsync(elsewhere, HttpMethod.Delete, "/api/media/v1/me/sessions/" + x.Session)).StatusCode.Should().Be(HttpStatusCode.NoContent);
            (await h.Browse.Accounts.MeStatusAsync(x.B.AccessToken)).Should().Be(HttpStatusCode.OK, "the bearer is still valid");
        }, playingRule);
        PinRequired(answer, "no live session when the lock is taken");
    }

    [FfmpegFact]
    public async Task A_configured_playing_window_is_honoured_to_the_second()
    {
        // The window is the configured one (3 min here, not the 10 min default) and its edge is exact — a renewal
        // 1 s inside it renews, 1 s past it is refused. Two kids played at the same moment and report buffering since (no pause, no play), so
        // each renewal is the first of its own chain (the minimum extension cannot be what refuses it).
        var (h, movie) = await StartWithPinTokensAsync(TimeSpan.FromMinutes(10));
        await using var _ = h;
        await SetAsync(h, "pinRenewalPlayingWindowMinutes", 3);
        var inside = await KidAsync(h, "window-inside");
        var outside = await KidAsync(h, "window-outside");
        var insideSession = await SessionAsync(h, inside, movie);
        var outsideSession = await SessionAsync(h, outside, movie);
        h.Clock.Advance(TimeSpan.FromSeconds(20));
        (await ProgressAsync(h, inside, insideSession, 6, "playing")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await ProgressAsync(h, outside, outsideSession, 6, "playing")).StatusCode.Should().Be(HttpStatusCode.OK);
        var playedAt = Now(h);
        foreach (var step in new[] { 50, 50, 50, 29 })                         // buffering reports keep both leases: 2 min 59 s
        {
            h.Clock.Advance(TimeSpan.FromSeconds(step));
            (await ProgressAsync(h, inside, insideSession, 6, "buffering")).StatusCode.Should().Be(HttpStatusCode.OK);
            (await ProgressAsync(h, outside, outsideSession, 6, "buffering")).StatusCode.Should().Be(HttpStatusCode.OK);
        }
        (Now(h) - playedAt).Should().Be(TimeSpan.FromSeconds(179));
        (await RenewAsync(h, inside.RefreshToken, inside.UserId, inside.AccessToken)).Status.Should().Be(HttpStatusCode.OK, "2 min 59 s after playing: inside a 3 min window");
        h.Clock.Advance(TimeSpan.FromSeconds(2));
        PinRequired(await RenewAsync(h, outside.RefreshToken, outside.UserId, outside.AccessToken), "3 min 1 s after playing: past the configured 3 min (the default 10 would renew)");
    }

    [FfmpegFact]
    public async Task Another_devices_playing_ended_sessions_and_expired_leases_never_count_toward_a_renewal()
    {
        // The rule is per device and per live session — the same kid playing on another device renews nothing
        // here; a session that played and was then ended, or whose lease ran out (not swept yet: the harness's sweep waits an hour), counts no more.
        var (h, movie) = await StartWithPinTokensAsync(TimeSpan.FromMinutes(10));
        await using var _ = h;
        var kid = await KidAsync(h, "rule-device");
        var login = await h.Browse.Accounts.LoginAsync("rule-device", deviceName: "Other device");
        var other = new BrowseHarness.Profile(kid.UserId, await h.Browse.Accounts.TokenAsync(login.RefreshToken, kid.UserId, Pin), login.RefreshToken);
        var here = await SessionAsync(h, kid, movie);
        var there = await SessionAsync(h, other, movie);
        h.Clock.Advance(TimeSpan.FromSeconds(20));
        (await ProgressAsync(h, kid, here, 0, "buffering")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await ProgressAsync(h, other, there, 6, "playing")).StatusCode.Should().Be(HttpStatusCode.OK);
        PinRequired(await RenewAsync(h, kid.RefreshToken, kid.UserId, kid.AccessToken), "the other device plays; this one has never played");
        (await RenewAsync(h, other.RefreshToken, other.UserId, other.AccessToken)).Status.Should().Be(HttpStatusCode.OK, "the device that plays renews");

        // A session of this device that played, then ended (DELETE): its playing is gone with it.
        var ended = await SessionAsync(h, kid, movie);
        h.Clock.Advance(TimeSpan.FromSeconds(5));
        (await ProgressAsync(h, kid, ended, 6, "playing")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await h.SendAsync(kid, HttpMethod.Delete, Base(ended).TrimEnd('/'))).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await ProgressAsync(h, kid, here, 0, "buffering")).StatusCode.Should().Be(HttpStatusCode.OK);
        PinRequired(await RenewAsync(h, kid.RefreshToken, kid.UserId, kid.AccessToken), "the session that played ended");

        // A session of this device that played, then went quiet past its 60 s lease (still in the table): its playing counts no more.
        var lapsed = await SessionAsync(h, kid, movie);
        h.Clock.Advance(TimeSpan.FromSeconds(5));
        (await ProgressAsync(h, kid, lapsed, 6, "playing")).StatusCode.Should().Be(HttpStatusCode.OK);
        for (var i = 0; i < 2; i++)
        {
            h.Clock.Advance(TimeSpan.FromSeconds(31));
            (await ProgressAsync(h, kid, here, 0, "buffering")).StatusCode.Should().Be(HttpStatusCode.OK);   // only "here" reports
        }
        h.Sessions.Find(lapsed, kid.UserId).Live.Should().NotBeNull("not swept yet: its lease ran out 2 s ago");
        PinRequired(await RenewAsync(h, kid.RefreshToken, kid.UserId, kid.AccessToken), "the session that played is past its lease: its playing counts no more");
        (await ProgressAsync(h, kid, here, 9, "playing")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await RenewAsync(h, kid.RefreshToken, kid.UserId, kid.AccessToken)).Status.Should().Be(HttpStatusCode.OK, "a live session of this device plays: the control");
    }

    /******************************************************************
     *  The renewal rule: per device, live sessions only, the window's edge, under the mint lock
     ******************************************************************/

    [FfmpegFact]
    public async Task Another_devices_pause_never_refuses_this_devices_renewal()
    {
        // The latest report is read per device: the same kid paused on another device after this one played is not this device's pause.
        var (h, movie) = await StartWithPinTokensAsync(TimeSpan.FromMinutes(10));
        await using var _ = h;
        var kid = await KidAsync(h, "pause-elsewhere");
        var login = await h.Browse.Accounts.LoginAsync("pause-elsewhere", deviceName: "Other device");
        var other = new BrowseHarness.Profile(kid.UserId, await h.Browse.Accounts.TokenAsync(login.RefreshToken, kid.UserId, Pin), login.RefreshToken);
        var here = await SessionAsync(h, kid, movie);
        var there = await SessionAsync(h, other, movie);
        h.Clock.Advance(TimeSpan.FromSeconds(20));
        (await ProgressAsync(h, kid, here, 6, "playing")).StatusCode.Should().Be(HttpStatusCode.OK);
        h.Clock.Advance(TimeSpan.FromSeconds(1));
        (await ProgressAsync(h, other, there, 6, "paused")).StatusCode.Should().Be(HttpStatusCode.OK);   // the profile's latest report, on the other device
        (await RenewAsync(h, kid.RefreshToken, kid.UserId, kid.AccessToken)).Status.Should().Be(HttpStatusCode.OK, "this device plays: another device's pause is not its");
        PinRequired(await RenewAsync(h, other.RefreshToken, other.UserId, other.AccessToken), "the paused device itself is refused");
    }

    [FfmpegFact]
    public async Task A_paused_report_of_a_session_past_its_lease_never_decides_a_renewal()
    {
        // Only live sessions count: a session whose lease ran out (not swept yet: the harness sweeps hourly) made the device's latest report
        // — a pause — and must not refuse the renewal the live session's playing earns. The lease is shortened between the two reports, so the
        // pausing session lapses first although it reported last.
        var (h, movie) = await StartWithPinTokensAsync(TimeSpan.FromMinutes(10));
        await using var _ = h;
        var kid = await KidAsync(h, "lapsed-pause");
        var playing = await SessionAsync(h, kid, movie);
        var lapsed = await SessionAsync(h, kid, movie);
        h.Clock.Advance(TimeSpan.FromSeconds(20));
        (await ProgressAsync(h, kid, playing, 6, "playing")).StatusCode.Should().Be(HttpStatusCode.OK);         // its lease: 60 s, to t = 80 s
        await SetAsync(h, "playbackLeaseSeconds", 30);
        h.Clock.Advance(TimeSpan.FromSeconds(5));
        (await ProgressAsync(h, kid, lapsed, 3, "paused")).StatusCode.Should().Be(HttpStatusCode.OK);           // the latest report; its lease 30 s, to t = 55 s
        h.Clock.Advance(TimeSpan.FromSeconds(31));
        h.Sessions.Find(lapsed, kid.UserId).Live.Should().NotBeNull("not swept yet: its lease ran out 1 s ago");
        h.Sessions.Find(playing, kid.UserId).Live!.ExpiresAt.Should().BeAfter(Now(h), "the playing session is live");
        (await RenewAsync(h, kid.RefreshToken, kid.UserId, kid.AccessToken)).Status.Should().Be(HttpStatusCode.OK, "a lapsed session's pause does not decide");
    }

    [FfmpegFact]
    public async Task The_playing_window_includes_its_last_second()
    {
        // The window's edge, exactly: a renewal at the window's very end (3 min after the advancing report, to the tick) renews.
        var (h, movie) = await StartWithPinTokensAsync(TimeSpan.FromMinutes(10));
        await using var _ = h;
        await SetAsync(h, "pinRenewalPlayingWindowMinutes", 3);
        var kid = await KidAsync(h, "window-edge");
        var session = await SessionAsync(h, kid, movie);
        h.Clock.Advance(TimeSpan.FromSeconds(20));
        (await ProgressAsync(h, kid, session, 6, "playing")).StatusCode.Should().Be(HttpStatusCode.OK);
        var playedAt = Now(h);
        foreach (var step in new[] { 50, 50, 50, 30 })
        {
            h.Clock.Advance(TimeSpan.FromSeconds(step));
            (await ProgressAsync(h, kid, session, 6, "buffering")).StatusCode.Should().Be(HttpStatusCode.OK);
        }
        (Now(h) - playedAt).Should().Be(TimeSpan.FromMinutes(3));
        (await RenewAsync(h, kid.RefreshToken, kid.UserId, kid.AccessToken)).Status.Should().Be(HttpStatusCode.OK, "exactly at the window's end: still inside it");
    }

    [FfmpegFact]
    public async Task A_pause_reported_between_the_renewal_checks_and_the_mint_lock_is_refused()
    {
        // The pause is read again under the mint lock (RenewalUntil runs before and under it), so a pause that lands between the
        // two refuses the renewal.
        var answer = await RenewAcrossAsync("mint-pause", async (h, x) =>
            (await ProgressAsync(h, x.B, x.Session, 5, "paused")).StatusCode.Should().Be(HttpStatusCode.OK));
        PinRequired(answer, "paused when the lock is taken");
    }

    [FfmpegFact]
    public async Task The_runtime_cap_option_caps_a_renewal_at_the_titles_straight_through_end_plus_30_min()
    {
        // The 24 s clip started at 0 when the session was created: watched straight through it ends 24 s later; a renewal lasts at most 30 min past
        // that (not 30 min from the renewal, whatever the title).
        var (h, movie) = await StartWithPinTokensAsync(TimeSpan.FromMinutes(10));
        await using var _ = h;
        await SetAsync(h, "pinRenewalCapToRuntime", true);
        var kid = await KidAsync(h, "hardening-b");
        var created = await h.CreateAsync(kid, new { itemId = movie, startPositionSeconds = 0, profile = Profiles.Electron });
        var startedAt = Now(h);
        var duration = created["durationSeconds"]!.GetValue<double>();
        var session = created["sessionId"]!.GetValue<string>();
        await KeepAliveAsync(h, kid, session, startedAt + TimeSpan.FromMinutes(9));
        var renewed = await RenewAsync(h, kid.RefreshToken, kid.UserId, kid.AccessToken);
        renewed.Status.Should().Be(HttpStatusCode.OK);
        Stamp(renewed.Body["expiresAt"]).Should().BeCloseTo(startedAt + TimeSpan.FromSeconds(duration) + TimeSpan.FromMinutes(30), TimeSpan.FromMilliseconds(5),
            "the title's end watched straight through + 30 min, before now + 30 min");
        (Stamp(renewed.Body["expiresAt"]) - Now(h)).Should().BeLessThan(TimeSpan.FromMinutes(30));
    }
}
