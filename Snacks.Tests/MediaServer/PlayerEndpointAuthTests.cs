using System.Net;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Snacks.MediaServer.Accounts;
using Snacks.MediaServer.Api;
using Snacks.Services;
using Xunit;

namespace Snacks.Tests.MediaServer;

/// <summary>
///     AuthMiddleware branching on endpoint metadata for player endpoints:
///     disabled gate before auth, remote gate, the three auth classes, no fall-through
///     to the local-network/no-login branch, admin credentials ignored, and player tokens refused
///     on every other endpoint. Uses the real gate and feature with a fake authenticator.
/// </summary>
[Collection("EnvConfigOverrides")]
public sealed class PlayerEndpointAuthTests : IDisposable
{
    private const string Lan    = "192.168.1.20";
    private const string Public = "203.0.113.9";

    private readonly FakePlayerAuthenticator _authenticator = new();
    private readonly MediaServerTestContext  _ctx;

    public PlayerEndpointAuthTests()
    {
        _ctx = new MediaServerTestContext(services => services.AddSingleton<IPlayerAuthenticator>(_authenticator));
    }

    public void Dispose() => _ctx.Dispose();

    private IPlayerRequestGate Gate => _ctx.Services.GetRequiredService<IPlayerRequestGate>();

    /******************************************************************
     *  Disabled gate
     ******************************************************************/

    [Fact]
    public async Task Disabled_media_server_answers_server_disabled_before_any_auth()
    {
        await _ctx.Feature.InitializeAsync();

        var (passed, ctx) = await Invoke(PlayerAuthClass.Access, Lan, bearer: FakePlayerAuthenticator.AccessToken);

        passed.Should().BeFalse();
        ctx.Response.StatusCode.Should().Be(404);
        (await Error(ctx)).Should().Be("server_disabled");
        _authenticator.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task Disabled_beats_the_remote_gate_too()
    {
        await _ctx.Feature.InitializeAsync();

        var (_, ctx) = await Invoke(PlayerAuthClass.Anonymous, Public);

        ctx.Response.StatusCode.Should().Be(404);
        (await Error(ctx)).Should().Be("server_disabled");
    }

    /******************************************************************
     *  Auth classes
     ******************************************************************/

    [Fact]
    public async Task Anonymous_endpoints_pass_without_credentials_and_set_no_principal()
    {
        await _ctx.SetEnabledAsync(true);

        var (passed, ctx) = await Invoke(PlayerAuthClass.Anonymous, Lan);

        passed.Should().BeTrue();
        ctx.GetPlayerPrincipal().Should().BeNull();
    }

    [Fact]
    public async Task Access_endpoints_require_a_token_even_on_the_lan_without_a_login()
    {
        await _ctx.SetEnabledAsync(true);
        _ctx.AdminAuth.IsAuthRequired().Should().BeFalse();

        var (passed, ctx) = await Invoke(PlayerAuthClass.Access, Lan);

        passed.Should().BeFalse("player endpoints never fall through to the LAN no-login branch");
        ctx.Response.StatusCode.Should().Be(401);
        ctx.Response.Headers.WWWAuthenticate.ToString().Should().Be("Bearer");
        (await Error(ctx)).Should().Be("unauthorized");
    }

    [Fact]
    public async Task A_valid_access_token_authenticates_and_sets_the_player_principal()
    {
        await _ctx.SetEnabledAsync(true);

        var (passed, ctx) = await Invoke(PlayerAuthClass.Access, Lan, bearer: FakePlayerAuthenticator.AccessToken);

        passed.Should().BeTrue();
        var principal = ctx.GetPlayerPrincipal();
        principal.Should().NotBeNull();
        principal!.AuthClass.Should().Be(PlayerAuthClass.Access);
        principal.UserId.Should().Be(7);
        principal.AccessTokenId.Should().Be(11);
    }

    [Fact]
    public async Task Refresh_tokens_are_accepted_only_on_device_endpoints()
    {
        await _ctx.SetEnabledAsync(true);

        var (accessPassed, accessCtx) = await Invoke(PlayerAuthClass.Access, Lan, bearer: FakePlayerAuthenticator.RefreshToken);
        accessPassed.Should().BeFalse();
        accessCtx.Response.StatusCode.Should().Be(401);
        _authenticator.Calls.Should().BeEmpty("a refresh token is never even offered as an access token");

        var (devicePassed, deviceCtx) = await Invoke(PlayerAuthClass.Device, Lan, bearer: FakePlayerAuthenticator.RefreshToken);
        devicePassed.Should().BeTrue();
        deviceCtx.GetPlayerPrincipal()!.AuthClass.Should().Be(PlayerAuthClass.Device);

        var (wrongPassed, wrongCtx) = await Invoke(PlayerAuthClass.Device, Lan, bearer: FakePlayerAuthenticator.AccessToken);
        wrongPassed.Should().BeFalse();
        wrongCtx.Response.StatusCode.Should().Be(401);
    }

    [Fact]
    public async Task Unknown_tokens_are_rejected()
    {
        await _ctx.SetEnabledAsync(true);

        var (passed, ctx) = await Invoke(PlayerAuthClass.Access, Lan, bearer: PlayerTokenFormat.NewAccessToken());

        passed.Should().BeFalse();
        ctx.Response.StatusCode.Should().Be(401);
        (await Error(ctx)).Should().Be("unauthorized");
    }

    [Fact]
    public async Task Admin_cookies_and_api_keys_are_ignored_on_player_endpoints()
    {
        await _ctx.SetEnabledAsync(true);
        _ctx.EnableAdminAuth();
        var apiKey = _ctx.AdminAuth.GenerateApiKey();
        var cookie = _ctx.AdminAuth.IssueToken("admin");
        _ctx.AdminAuth.ValidateApiKey(apiKey).Should().BeTrue();

        var (byBearer, _) = await Invoke(PlayerAuthClass.Access, Lan, bearer: apiKey);
        var (byHeader, _) = await Invoke(PlayerAuthClass.Access, Lan, headers: ("X-Api-Key", apiKey));
        var (byCookie, cookieCtx) = await Invoke(PlayerAuthClass.Access, Lan, headers: ("Cookie", $"{AuthService.CookieName}={cookie}"));

        byBearer.Should().BeFalse();
        byHeader.Should().BeFalse();
        byCookie.Should().BeFalse();
        cookieCtx.Response.StatusCode.Should().Be(401);
    }

    [Fact]
    public async Task A_player_endpoint_without_an_auth_class_fails_closed_as_access()
    {
        await _ctx.SetEnabledAsync(true);

        var (passed, ctx) = await Invoke(authClass: null, Lan);

        passed.Should().BeFalse();
        ctx.Response.StatusCode.Should().Be(401);
    }

    /******************************************************************
     *  Remote gate
     ******************************************************************/

    [Fact]
    public async Task Remote_players_are_refused_without_admin_auth_even_if_allowed_in_settings()
    {
        await _ctx.SetEnabledAsync(true, s => s.AllowRemotePlayers = true);

        var (passed, ctx) = await Invoke(PlayerAuthClass.Anonymous, Public);

        passed.Should().BeFalse();
        ctx.Response.StatusCode.Should().Be(403);
        (await Error(ctx)).Should().Be("forbidden");
    }

    [Fact]
    public async Task Remote_refusal_names_the_switch_exactly_as_the_settings_tab_labels_it()
    {
        await _ctx.SetEnabledAsync(true);

        var (_, ctx) = await Invoke(PlayerAuthClass.Anonymous, Public);

        ctx.Response.Body.Position = 0;
        using var doc = await JsonDocument.ParseAsync(ctx.Response.Body);
        var message = doc.RootElement.GetProperty("message").GetString();

        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, "Snacks.sln"))) root = root.Parent;
        var view = await File.ReadAllTextAsync(Path.Combine(root!.FullName, "Snacks", "Views", "MediaServer", "_MediaServerSettings.cshtml"));
        var label = System.Text.RegularExpressions.Regex.Match(view, "for=\"mediaServerAllowRemotePlayers\">([^<]+)<").Groups[1].Value;

        label.Should().NotBeNullOrWhiteSpace();
        message.Should().Contain($"\"{label}\"");
    }

    [Fact]
    public async Task Remote_players_are_refused_when_admin_auth_is_on_but_remote_players_are_off()
    {
        await _ctx.SetEnabledAsync(true);
        _ctx.EnableAdminAuth();

        var (passed, ctx) = await Invoke(PlayerAuthClass.Access, Public, bearer: FakePlayerAuthenticator.AccessToken);

        passed.Should().BeFalse();
        ctx.Response.StatusCode.Should().Be(403);
        _authenticator.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task Remote_players_are_admitted_with_admin_auth_on_and_remote_players_allowed()
    {
        await _ctx.SetEnabledAsync(true, s => s.AllowRemotePlayers = true);
        _ctx.EnableAdminAuth();

        var (passed, _) = await Invoke(PlayerAuthClass.Access, Public, bearer: FakePlayerAuthenticator.AccessToken);
        var (noToken, ctx) = await Invoke(PlayerAuthClass.Access, Public);

        passed.Should().BeTrue();
        noToken.Should().BeFalse();
        ctx.Response.StatusCode.Should().Be(401);
    }

    [Fact]
    public async Task A_lan_proxy_relaying_a_public_client_is_remote()
    {
        await _ctx.SetEnabledAsync(true);

        var (passed, ctx) = await Invoke(PlayerAuthClass.Anonymous, "172.17.0.5", headers: ("X-Forwarded-For", Public));

        passed.Should().BeFalse();
        ctx.Response.StatusCode.Should().Be(403);
    }

    [Fact]
    public async Task The_remote_without_auth_escape_hatch_does_not_apply_to_players()
    {
        // SNACKS_ALLOW_REMOTE_WITHOUT_AUTH is read once at type load; the gate never consults it.
        await _ctx.SetEnabledAsync(true);
        var gate = (PlayerRequestGate)Gate;

        gate.IsClientAllowed(Request(Public)).Should().BeFalse();
        gate.IsClientAllowed(Request(Lan)).Should().BeTrue();
    }

    /******************************************************************
     *  Player tokens elsewhere
     ******************************************************************/

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Player_tokens_are_refused_on_non_player_endpoints(bool adminAuthOn)
    {
        await _ctx.SetEnabledAsync(true);
        if (adminAuthOn) _ctx.EnableAdminAuth();

        foreach (var token in new[] { FakePlayerAuthenticator.AccessToken, FakePlayerAuthenticator.RefreshToken })
        {
            var ctx = Request(Lan, path: "/api/settings", bearer: token);
            var passed = await RunMiddleware(ctx);

            passed.Should().BeFalse();
            ctx.Response.StatusCode.Should().Be(403);
            (await Error(ctx)).Should().Be("forbidden");
        }
    }

    [Fact]
    public async Task Player_tokens_are_refused_on_admin_endpoints_even_while_the_media_server_is_off()
    {
        await _ctx.Feature.InitializeAsync();

        var ctx = Request(Lan, path: "/api/media-server/settings", bearer: FakePlayerAuthenticator.AccessToken);

        (await RunMiddleware(ctx)).Should().BeFalse();
        ctx.Response.StatusCode.Should().Be(403);
    }

    [Theory]
    [InlineData("/api/health")]
    [InlineData("/api/cluster/heartbeat")]
    [InlineData("/js/main.js")]
    public async Task A_player_shaped_bearer_does_not_refuse_the_always_public_routes(string path)
    {
        // HEAD must not let these through whatever the Authorization header says — with the module off too.
        await _ctx.Feature.InitializeAsync();
        _ctx.EnableAdminAuth();

        (await RunMiddleware(Request(Public, path: path, bearer: FakePlayerAuthenticator.AccessToken))).Should().BeTrue();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_valid_api_key_is_admitted_beside_a_player_bearer_or_as_one(bool adminAuthOn)
    {
        // An operator may pick a SNACKS_API_KEY that looks like a player token and send it as a bearer, or a
        // client may send a valid X-Api-Key beside a player bearer: both prove admin access.
        await _ctx.Feature.InitializeAsync();
        if (adminAuthOn) _ctx.EnableAdminAuth();
        var playerShapedKey = FakePlayerAuthenticator.AccessToken + "-operator-chosen";
        Environment.SetEnvironmentVariable("SNACKS_API_KEY", playerShapedKey);   // the test context restores it

        (await RunMiddleware(Request(Public, path: "/api/settings", bearer: playerShapedKey))).Should().BeTrue("the key is valid");
        (await RunMiddleware(Request(Public, path: "/api/settings", bearer: FakePlayerAuthenticator.AccessToken,
                                     headers: ("X-Api-Key", playerShapedKey)))).Should().BeTrue("X-Api-Key wins over the bearer");

        var wrongKey = Request(Lan, path: "/api/settings", bearer: FakePlayerAuthenticator.AccessToken, headers: ("X-Api-Key", "snk_wrong"));
        (await RunMiddleware(wrongKey)).Should().BeFalse("an invalid key does not excuse a player token");
        wrongKey.Response.StatusCode.Should().Be(403);
    }

    [Fact]
    public async Task A_player_bearer_on_the_lan_with_no_login_is_still_refused_on_admin_routes()
    {
        await _ctx.Feature.InitializeAsync();

        var ctx = Request("127.0.0.1", path: "/api/settings", bearer: FakePlayerAuthenticator.AccessToken);
        (await RunMiddleware(ctx)).Should().BeFalse("a player token never rides the no-login LAN branch");
        ctx.Response.StatusCode.Should().Be(403);
        (await Error(ctx)).Should().Be("forbidden");
    }

    [Fact]
    public async Task Non_player_endpoints_keep_their_existing_behaviour()
    {
        await _ctx.SetEnabledAsync(true);

        (await RunMiddleware(Request(Lan, path: "/api/settings"))).Should().BeTrue("LAN without a login keeps open access");
        var remote = Request(Public, path: "/api/settings");
        (await RunMiddleware(remote)).Should().BeFalse();
        remote.Response.StatusCode.Should().Be(403);
    }

    [Fact]
    public async Task An_authenticator_failure_answers_server_error_in_the_envelope()
    {
        using var ctx = new MediaServerTestContext(services => services.AddSingleton<IPlayerAuthenticator, ThrowingAuthenticator>());
        await ctx.SetEnabledAsync(true);
        var gate = ctx.Services.GetRequiredService<IPlayerRequestGate>();

        var request = Request(Lan, bearer: FakePlayerAuthenticator.AccessToken);
        request.SetEndpoint(PlayerEndpoint(PlayerAuthClass.Access));
        var passed = false;
        await new AuthMiddleware(_ => { passed = true; return Task.CompletedTask; }).InvokeAsync(request, ctx.AdminAuth, gate);

        passed.Should().BeFalse();
        request.Response.StatusCode.Should().Be(500);
        (await Error(request)).Should().Be("server_error");
    }

    private sealed class ThrowingAuthenticator : IPlayerAuthenticator
    {
        public ValueTask<PlayerPrincipal?> AuthenticateDeviceAsync(string refreshToken, HttpContext context, CancellationToken cancellationToken)
            => throw new InvalidOperationException("database unavailable");

        public ValueTask<PlayerPrincipal?> AuthenticateAccessAsync(string accessToken, HttpContext context, CancellationToken cancellationToken)
            => throw new InvalidOperationException("database unavailable");
    }

    [Fact]
    public async Task Without_a_registered_gate_player_endpoints_are_not_found()
    {
        var ctx = Request(Lan);
        ctx.SetEndpoint(PlayerEndpoint(PlayerAuthClass.Anonymous));
        var passed = false;
        await new AuthMiddleware(_ => { passed = true; return Task.CompletedTask; }).InvokeAsync(ctx, _ctx.AdminAuth, playerGate: null);

        passed.Should().BeFalse();
        ctx.Response.StatusCode.Should().Be(404);
    }

    /******************************************************************
     *  Helpers
     ******************************************************************/

    private async Task<(bool Passed, DefaultHttpContext Context)> Invoke(
        PlayerAuthClass? authClass, string remote, string? bearer = null, params (string Name, string Value)[] headers)
    {
        var ctx = Request(remote, bearer: bearer, headers: headers);
        ctx.SetEndpoint(PlayerEndpoint(authClass));
        return (await RunMiddleware(ctx), ctx);
    }

    private async Task<bool> RunMiddleware(HttpContext ctx)
    {
        var passed = false;
        await new AuthMiddleware(_ => { passed = true; return Task.CompletedTask; }).InvokeAsync(ctx, _ctx.AdminAuth, Gate);
        return passed;
    }

    private static Endpoint PlayerEndpoint(PlayerAuthClass? authClass)
    {
        var metadata = new List<object> { new PlayerEndpointAttribute() };
        if (authClass != null) metadata.Add(new PlayerAuthAttribute(authClass.Value));
        return new Endpoint(_ => Task.CompletedTask, new EndpointMetadataCollection(metadata), "test player endpoint");
    }

    private static DefaultHttpContext Request(string remote, string path = "/api/media/v1/home", string? bearer = null, params (string Name, string Value)[] headers)
    {
        var ctx = new DefaultHttpContext();
        ctx.Request.Path = path;
        ctx.Connection.RemoteIpAddress = IPAddress.Parse(remote);
        if (bearer != null) ctx.Request.Headers.Authorization = "Bearer " + bearer;
        foreach (var (name, value) in headers) ctx.Request.Headers.Append(name, value);
        ctx.Response.Body = new MemoryStream();
        return ctx;
    }

    private static async Task<string?> Error(HttpContext ctx)
    {
        ctx.Response.ContentType.Should().StartWith("application/json");
        ctx.Response.Body.Position = 0;
        using var doc = await JsonDocument.ParseAsync(ctx.Response.Body);
        doc.RootElement.TryGetProperty("message", out _).Should().BeTrue("the contract envelope always carries a message");
        return doc.RootElement.GetProperty("error").GetString();
    }
}
