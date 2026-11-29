using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using SkiaSharp;
using Snacks.MediaServer;
using Snacks.MediaServer.Accounts;
using Snacks.MediaServer.Admin;
using Snacks.MediaServer.Api;
using Snacks.MediaServer.Realtime;
using Snacks.Services;
using Snacks.Tests.MediaServer.Accounts;
using Xunit;
using static Snacks.Tests.MediaServer.MediaSettingsTable;
using static Snacks.Tests.MediaServer.Accounts.MediaSettingsApi;

namespace Snacks.Tests.MediaServer;

/// <summary>
///     The module through a real HTTP pipeline (Kestrel on loopback, routing → AuthMiddleware →
///     controllers): transcoder-only mode on startup, runtime enable/disable via the admin API,
///     <c>GET /api/media/v1/server</c> (with the PIN renewal rule, following a save at once), the error envelope, and the
///     endpoint-metadata audit over <c>EndpointDataSource</c>. Through the settings API: every tuning setting is in the answer and a
///     bad value is named in the 400; an environment value the server cannot use runs as its default, is listed by its variable and
///     never refuses a save (for every <c>SNACKS_MEDIA_*</c> setting); a submitted value that breaks a rule against an environment
///     value is refused beside it, never silently replaced, and the refusal names the variable, its value and what the server runs.
/// </summary>
[Collection("EnvConfigOverrides")]
public sealed class MediaServerEndpointTests
{
    /******************************************************************
     *  Transcoder-only mode and runtime toggle
     ******************************************************************/

    [Fact]
    public async Task Off_on_startup_no_database_and_every_player_route_is_server_disabled()
    {
        using var work = new TempWorkDir();
        await using var host = await MediaServerWebHost.StartAsync(new FakeClusterRoleSource());

        foreach (var path in new[] { "/api/media/v1/server", "/api/media/v1/home", "/api/media/v1/does/not/exist" })
        {
            var response = await host.Client.GetAsync(path);
            response.StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await Envelope(response))["error"]!.GetValue<string>().Should().Be("server_disabled");
        }

        File.Exists(work.DatabasePath).Should().BeFalse();
        File.Exists(work.DatabasePath + "-wal").Should().BeFalse();
        Directory.Exists(Path.Combine(work.ConfigDir, "media-metadata")).Should().BeFalse();
        Directory.Exists(Path.Combine(work.Path, "transcode-cache")).Should().BeFalse();
    }

    [Fact]
    public async Task Runtime_enable_serves_the_server_probe_and_disable_turns_it_off_again()
    {
        using var work = new TempWorkDir();
        await using var host = await MediaServerWebHost.StartAsync(new FakeClusterRoleSource());

        var enabled = await PutSettings(host, enabled: true);
        enabled.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await Envelope(enabled);
        body["status"]!["state"]!.GetValue<string>().Should().Be("on");
        body["status"]!["database"]!["exists"]!.GetValue<bool>().Should().BeTrue();

        File.Exists(work.DatabasePath).Should().BeTrue();
        Directory.Exists(Path.Combine(work.ConfigDir, "media-metadata")).Should().BeTrue();
        Directory.Exists(Path.Combine(work.Path, "transcode-cache")).Should().BeTrue();

        var server = await host.Client.GetAsync("/api/media/v1/server");
        server.StatusCode.Should().Be(HttpStatusCode.OK);
        var info = await Envelope(server);
        info["name"]!.GetValue<string>().Should().Be("Snacks");
        info["version"]!.GetValue<string>().Should().Be(AppVersion.Current);
        info["apiVersion"]!.GetValue<int>().Should().Be(1);
        info["mediaServer"]!["accountsConfigured"]!.GetValue<bool>().Should().BeFalse();
        info["mediaServer"]!["householdProfiles"]!.GetValue<bool>().Should().BeFalse();
        info["features"]!.AsObject().Select(p => p.Key).Should().BeEquivalentTo(
            "directPlay", "directStream", "transcode", "abr", "hdr", "subtitles", "trickplay", "music", "cluster", "accessEndReason", "accessEndSignedOut",
            "pinRenewal");
        // Direct Play, Direct Stream, transcoding, text subtitles and music; the adaptive ladder; HDR; trickplay. The cluster flag is off on a
        // standalone server (it has no node to place a transcode on).
        // Sessions ended by an access change say "access". pinRenewal is an object (the renewal rule), every other member a flag. An end that
        // left the device unable to mint a token for the profile says signedOut, never pinRequired.
        info["features"]!.AsObject().Where(p => p.Value is JsonValue flag && flag.GetValue<bool>()).Select(p => p.Key).Should().BeEquivalentTo(
            "directPlay", "directStream", "transcode", "abr", "hdr", "subtitles", "trickplay", "music", "accessEndReason", "accessEndSignedOut");
        info["features"]!["pinRenewal"].Should().BeOfType<JsonObject>();

        var unknown = await host.Client.GetAsync("/api/media/v1/nothing-here");
        unknown.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await Envelope(unknown))["error"]!.GetValue<string>().Should().Be("not_found");

        var wrongMethod = await host.Client.PostAsync("/api/media/v1/server", null);
        wrongMethod.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await Envelope(wrongMethod))["error"]!.GetValue<string>().Should().Be("not_found");

        var disabled = await PutSettings(host, enabled: false);
        (await Envelope(disabled))["status"]!["state"]!.GetValue<string>().Should().Be("off");
        var after = await host.Client.GetAsync("/api/media/v1/server");
        after.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await Envelope(after))["error"]!.GetValue<string>().Should().Be("server_disabled");
    }

    [Fact]
    public async Task A_body_in_an_unsupported_content_type_gets_a_415_envelope_on_admin_routes()
    {
        using var work = new TempWorkDir();
        await using var host = await MediaServerWebHost.StartAsync(new FakeClusterRoleSource());

        // MVC's UnsupportedContentTypeFilter (order -3000) answers before the module's filters; the
        // always-run result filter must still turn its bare 415 into the envelope.
        var response = await host.Client.PutAsync("/api/media-server/settings",
            new StringContent("enabled=true", System.Text.Encoding.UTF8, "text/plain"));

        response.StatusCode.Should().Be(HttpStatusCode.UnsupportedMediaType);
        response.Headers.CacheControl?.NoStore.Should().BeTrue();
        var body = await Envelope(response);
        body["error"]!.GetValue<string>().Should().Be(MediaApiErrorCodes.UnsupportedMediaType);
        body["message"]!.GetValue<string>().Should().Contain("application/json");
        File.Exists(work.DatabasePath).Should().BeFalse("nothing was saved");
    }

    [Fact]
    public async Task An_encoded_body_gets_a_415_envelope_under_the_player_api_and_a_bare_415_elsewhere()
    {
        using var work = new TempWorkDir();
        await using var host = await MediaServerWebHost.StartAsync(new FakeClusterRoleSource());

        foreach (var (path, envelope) in new[] { ("/api/media/v1/server", true), ("/api/media-server/settings", false), ("/api/settings", false) })
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, path)
            {
                Content = new ByteArrayContent([0x1f, 0x8b, 0x08, 0x00]),
            };
            request.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
            request.Content.Headers.ContentEncoding.Add("gzip");

            var response = await host.Client.SendAsync(request);

            response.StatusCode.Should().Be(HttpStatusCode.UnsupportedMediaType, path);
            var text = await response.Content.ReadAsStringAsync();
            if (envelope)
            {
                var body = await Envelope(response);
                body["error"]!.GetValue<string>().Should().Be(MediaApiErrorCodes.UnsupportedMediaType);
                body["message"]!.GetValue<string>().Should().NotBeNullOrWhiteSpace();
                response.Headers.CacheControl?.NoStore.Should().BeTrue();
            }
            else
            {
                text.Should().BeEmpty($"{path} keeps the transcoder's bare 415");
            }
        }
    }

    [Fact]
    public async Task Server_probe_reports_accounts_and_household_profiles_from_the_database()
    {
        using var work = new TempWorkDir();
        await using var host = await MediaServerWebHost.StartAsync(new FakeClusterRoleSource());
        await PutSettings(host, enabled: true);

        var factory = (Microsoft.EntityFrameworkCore.IDbContextFactory<Snacks.MediaServer.Data.MediaServerDbContext>)
            host.Services.GetService(typeof(Microsoft.EntityFrameworkCore.IDbContextFactory<Snacks.MediaServer.Data.MediaServerDbContext>))!;
        await using (var db = await factory.CreateDbContextAsync())
        {
            db.PlayerUsers.Add(new Snacks.MediaServer.Data.PlayerUser { Username = "mom", DisplayName = "Mom", PasswordHash = "x", IsHouseholdProfile = true, CreatedAt = DateTime.UtcNow });
            await db.SaveChangesAsync();
        }

        var info = await Envelope(await host.Client.GetAsync("/api/media/v1/server"));
        info["mediaServer"]!["accountsConfigured"]!.GetValue<bool>().Should().BeTrue();
        info["mediaServer"]!["householdProfiles"]!.GetValue<bool>().Should().BeTrue();
    }

    [Fact]
    public async Task Invalid_settings_are_rejected_with_the_envelope_and_not_saved()
    {
        using var work = new TempWorkDir();
        await using var host = await MediaServerWebHost.StartAsync(new FakeClusterRoleSource());

        var response = await host.Client.PutAsJsonAsync("/api/media-server/settings", new { enabled = true, maxSessionsPerAccount = 0 });
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var body = await Envelope(response);
        body["error"]!.GetValue<string>().Should().Be("bad_request");
        body["message"]!.GetValue<string>().Should().Contain("Max sessions per account");

        var malformed = await host.Client.PutAsync("/api/media-server/settings",
            new StringContent("{ not json", System.Text.Encoding.UTF8, "application/json"));
        malformed.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await Envelope(malformed))["error"]!.GetValue<string>().Should().Be("bad_request");

        File.Exists(Path.Combine(work.ConfigDir, MediaServerSettingsStore.FileName)).Should().BeFalse();
        File.Exists(work.DatabasePath).Should().BeFalse();
    }

    [Fact]
    public async Task A_body_that_is_not_a_complete_settings_object_is_refused_and_nothing_changes()
    {
        // The GET answer's envelope sent back as is must not answer 200 and save a settings object of defaults (enabled false, every
        // limit reset), which would turn the media server off.
        using var work = new TempWorkDir();
        await using var host = await MediaServerWebHost.StartAsync(new FakeClusterRoleSource());
        (await PutSettings(host, enabled: true)).StatusCode.Should().Be(HttpStatusCode.OK);
        var before = (await Envelope(await host.Client.GetAsync("/api/media-server/settings")))["settings"]!.ToJsonString();
        var saved = await File.ReadAllTextAsync(Path.Combine(work.ConfigDir, MediaServerSettingsStore.FileName));

        var envelope = await (await host.Client.GetAsync("/api/media-server/settings")).Content.ReadAsStringAsync();
        var misspelt = JsonNode.Parse(before)!.AsObject();
        misspelt["maxSessionPerAccount"] = 5;
        foreach (var (label, body) in new[] { ("the GET envelope", envelope), ("a misspelt member", misspelt.ToJsonString()), ("no enabled", "{\"maxSessionsPerAccount\": 5}"), ("an empty object", "{}") })
        {
            var response = await host.Client.PutAsync("/api/media-server/settings", new StringContent(body, System.Text.Encoding.UTF8, "application/json"));
            response.StatusCode.Should().Be(HttpStatusCode.BadRequest, label);
            var error = await Envelope(response);
            error["error"]!.GetValue<string>().Should().Be("bad_request", label);
            error["message"]!.GetValue<string>().Should().MatchRegex(label == "a misspelt member" ? "maxSessionPerAccount" : label == "the GET envelope" ? "\"settings\"" : "enabled", label);
        }

        (await Envelope(await host.Client.GetAsync("/api/media-server/settings")))["settings"]!.ToJsonString().Should().Be(before, "nothing was saved");
        (await File.ReadAllTextAsync(Path.Combine(work.ConfigDir, MediaServerSettingsStore.FileName))).Should().Be(saved);
        (await host.Client.GetAsync("/api/media-server/status")).StatusCode.Should().Be(HttpStatusCode.OK);

        // The settings object itself, members in any case, still saves.
        var upper = JsonNode.Parse(before)!.AsObject();
        upper.Remove("serverName");
        upper["ServerName"] = "Synthetic Den";
        var ok = await host.Client.PutAsync("/api/media-server/settings", new StringContent(upper.ToJsonString(), System.Text.Encoding.UTF8, "application/json"));
        ok.StatusCode.Should().Be(HttpStatusCode.OK);
        (await Envelope(ok))["settings"]!["serverName"]!.GetValue<string>().Should().Be("Synthetic Den");
    }

    [Fact]
    public void Every_settings_member_is_known_to_the_body_check()
    {
        var names = JsonNode.Parse(System.Text.Json.JsonSerializer.Serialize(new MediaServerSettings(),
            new System.Text.Json.JsonSerializerOptions { PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase }))!.AsObject().Select(p => p.Key);
        SettingsBodyAttribute.Members.Should().BeEquivalentTo(names, "the check knows exactly the members the settings serialize");
    }

    [Fact]
    public async Task An_unwritable_storage_path_is_rejected_before_enabling()
    {
        using var work = new TempWorkDir();
        var blocker = Path.Combine(work.Path, "a-file");
        await File.WriteAllTextAsync(blocker, "x");
        await using var host = await MediaServerWebHost.StartAsync(new FakeClusterRoleSource());

        var response = await host.Client.PutAsJsonAsync("/api/media-server/settings", new { enabled = true, transcodeCachePath = blocker });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await Envelope(response))["message"]!.GetValue<string>().Should().StartWith("Transcode cache path");
        File.Exists(work.DatabasePath).Should().BeFalse();
    }

    [Fact]
    public async Task Worker_nodes_keep_the_media_server_off_even_when_enabled_in_settings()
    {
        using var work = new TempWorkDir();
        Directory.CreateDirectory(work.ConfigDir);
        await File.WriteAllTextAsync(Path.Combine(work.ConfigDir, MediaServerSettingsStore.FileName), """{ "Enabled": true }""");
        await using var host = await MediaServerWebHost.StartAsync(new FakeClusterRoleSource { IsNodeMode = true });

        var response = await host.Client.GetAsync("/api/media/v1/server");
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await Envelope(response))["error"]!.GetValue<string>().Should().Be("server_disabled");

        var status = await Envelope(await host.Client.GetAsync("/api/media-server/status"));
        status["nodeRole"]!.GetValue<bool>().Should().BeTrue();
        status["reason"]!.GetValue<string>().Should().Be("node_role");
        File.Exists(work.DatabasePath).Should().BeFalse();
    }

    [Fact]
    public async Task Enabled_in_settings_starts_with_the_host()
    {
        using var work = new TempWorkDir();
        Directory.CreateDirectory(work.ConfigDir);
        await File.WriteAllTextAsync(Path.Combine(work.ConfigDir, MediaServerSettingsStore.FileName), """{ "Enabled": true }""");
        await using var host = await MediaServerWebHost.StartAsync(new FakeClusterRoleSource());

        (await host.Client.GetAsync("/api/media/v1/server")).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Admin_media_server_routes_refuse_player_tokens()
    {
        using var work = new TempWorkDir();
        await using var host = await MediaServerWebHost.StartAsync(new FakeClusterRoleSource());

        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/media-server/settings");
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", PlayerTokenFormat.NewAccessToken());
        var response = await host.Client.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await Envelope(response))["error"]!.GetValue<string>().Should().Be("forbidden");
    }

    /******************************************************************
     *  Endpoint metadata audit
     ******************************************************************/

    [Fact]
    public async Task Every_media_server_endpoint_carries_the_right_auth_metadata()
    {
        using var work = new TempWorkDir();
        await using var host = await MediaServerWebHost.StartAsync(new FakeClusterRoleSource());
        var endpoints = host.RouteEndpoints;

        var player = endpoints.Where(e => Route(e).StartsWith("api/media/v1", StringComparison.OrdinalIgnoreCase)).ToList();
        player.Should().NotBeEmpty();
        foreach (var endpoint in player)
        {
            endpoint.Metadata.GetMetadata<IPlayerEndpointMetadata>().Should().NotBeNull($"{Route(endpoint)} must be a player endpoint");
            endpoint.Metadata.GetOrderedMetadata<PlayerAuthAttribute>().Should().ContainSingle($"{Route(endpoint)} must declare exactly one auth class");
            endpoint.Metadata.GetMetadata<MediaServerAdminAttribute>().Should().BeNull();
            endpoint.Metadata.GetMetadata<IAllowAnonymous>().Should().BeNull();
        }

        player.Single(e => Route(e) == "api/media/v1/server").Metadata.GetMetadata<PlayerAuthAttribute>()!.AuthClass
            .Should().Be(PlayerAuthClass.Anonymous);
        player.Where(e => e.Metadata.GetMetadata<PlayerAuthAttribute>()!.AuthClass == PlayerAuthClass.Anonymous)
            .Select(Route).Should().BeSubsetOf(new[]
            {
                "api/media/v1/server", "api/media/v1/auth/login", "api/media/v1/auth/token", "api/media/v1/{**path}",
            }, "only the contract's public routes (and the not-found catch-all) may be anonymous");

        var admin = endpoints.Where(e => Route(e).StartsWith("api/media-server", StringComparison.OrdinalIgnoreCase)
                                         || Route(e).StartsWith("media-server", StringComparison.OrdinalIgnoreCase)).ToList();
        admin.Should().NotBeEmpty();
        foreach (var endpoint in admin)
        {
            endpoint.Metadata.GetMetadata<MediaServerAdminAttribute>().Should().NotBeNull($"{Route(endpoint)} must be admin-authorized");
            endpoint.Metadata.GetMetadata<IPlayerEndpointMetadata>().Should().BeNull();
            endpoint.Metadata.GetMetadata<IAllowAnonymous>().Should().BeNull();
            AuthMiddleware.IsAllowlisted("/" + Route(endpoint)).Should().BeFalse($"{Route(endpoint)} must not bypass the control-panel login");
        }

        // Nothing outside the module may claim the player API's auth path.
        endpoints.Where(e => e.Metadata.GetMetadata<IPlayerEndpointMetadata>() != null)
                 .Should().OnlyContain(e => Route(e).StartsWith("api/media/v1", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Every_media_server_controller_carries_a_gate()
    {
        var controllers = typeof(MediaServerFeature).Assembly.GetTypes()
            .Where(t => t.Namespace?.StartsWith("Snacks.MediaServer", StringComparison.Ordinal) == true
                        && typeof(ControllerBase).IsAssignableFrom(t) && !t.IsAbstract)
            .ToList();

        controllers.Should().NotBeEmpty();
        foreach (var controller in controllers)
        {
            var isPlayer  = controller.GetCustomAttribute<PlayerEndpointAttribute>(inherit: true) != null;
            var isAdmin   = controller.GetCustomAttribute<MediaServerAdminAttribute>(inherit: true) != null;
            // Cluster-playback routes (node chunk routes, the master's media source) are a third class — gated by the
            // node playback gate or a capability token, never by the player or admin gates.
            var isCluster = controller.GetCustomAttributes(inherit: true).OfType<Snacks.MediaServer.Realtime.Node.IClusterPlaybackEndpointMetadata>().Any();
            (new[] { isPlayer, isAdmin, isCluster }.Count(b => b) == 1).Should().BeTrue(
                $"{controller.Name} must be exactly one of [PlayerEndpoint], [MediaServerAdmin] or a cluster-playback endpoint");
            if (isCluster)
            {
                controller.GetCustomAttribute<RouteAttribute>(inherit: true)?.Template.Should().StartWith("api/cluster/",
                    $"{controller.Name}: cluster-playback routes live under api/cluster/ (exempt from the control-panel login, cluster-authorized)");
                if (controller.GetCustomAttribute<Snacks.MediaServer.Realtime.Node.NodePlaybackEndpointAttribute>(inherit: true) != null)
                    controller.GetCustomAttributes<ServiceFilterAttribute>(inherit: true).Select(f => f.ServiceType).Should().Contain(typeof(ClusterAuthFilter),
                        $"{controller.Name}: node routes need the cluster secret");
            }
            controller.GetCustomAttribute<ApiControllerAttribute>(inherit: true).Should().BeNull(
                $"{controller.Name}: [ApiController]'s automatic 400 bypasses the error envelope");
        }
    }

    /******************************************************************
     *  Helpers
     ******************************************************************/

    private static string Route(Microsoft.AspNetCore.Routing.RouteEndpoint endpoint)
        => (endpoint.RoutePattern.RawText ?? "").TrimStart('/');

    private static async Task<HttpResponseMessage> PutSettings(MediaServerWebHost host, bool enabled)
    {
        var current = await Envelope(await host.Client.GetAsync("/api/media-server/settings"));
        var settings = current["settings"]!.AsObject();
        settings["enabled"] = enabled;
        return await host.Client.PutAsync("/api/media-server/settings",
            new StringContent(settings.ToJsonString(), System.Text.Encoding.UTF8, "application/json"));
    }

    private static async Task<JsonObject> Envelope(HttpResponseMessage response)
    {
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/json");
        return JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsObject();
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, true)]
    [InlineData(120, true)]
    [InlineData(121, false)]
    [InlineData(1440, false)]
    public async Task The_pin_renewal_playing_window_is_accepted_from_1_to_120_minutes_and_refused_outside_with_its_field_named(int minutes, bool accepted)
    {
        await using var h = await AccountsHarness.StartAsync();
        var response = await PutAsync(h, s => s["pinRenewalPlayingWindowMinutes"] = minutes);
        var body = await AccountsHarness.JsonAsync(response);
        if (accepted)
        {
            response.StatusCode.Should().Be(HttpStatusCode.OK, body.ToJsonString());
            (await SettingsAsync(h))["pinRenewalPlayingWindowMinutes"]!.GetValue<int>().Should().Be(minutes);
        }
        else
        {
            response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            body["error"]!.GetValue<string>().Should().Be("bad_request");
            body["fieldErrors"]!["pinRenewalPlayingWindowMinutes"]!.GetValue<string>().Should().Contain("between 1 and 120");
            (await SettingsAsync(h))["pinRenewalPlayingWindowMinutes"]!.GetValue<int>().Should().Be(10, "nothing was saved");
        }
    }

    [Fact]
    public async Task Every_tuning_setting_is_in_the_settings_answer_and_each_bad_value_is_named_in_the_400()
    {
        await using var h = await AccountsHarness.StartAsync();
        var settings = await SettingsAsync(h);
        foreach (var name in new[] { "accessTokenLifetimeMinutes", "pinRenewedTokenLifetimeMinutes", "pinRenewalHorizonHours", "tokenRequestBurst",
                                     "tokenRequestRefillSeconds", "pinLockoutFreeFailures", "pinLockoutInitialSeconds", "pinLockoutMaxMinutes",
                                     "playbackLeaseSeconds", "playbackStallTimeoutSeconds", "playbackLeadGraceSeconds", "clusterNodeSegmentTimeoutSeconds",
                                     "artworkPrerenderEnabled" })
            settings.ContainsKey(name).Should().BeTrue(name);
        var response = await PutAsync(h, s =>
        {
            s["accessTokenLifetimeMinutes"] = 2;
            s["playbackLeaseSeconds"] = 601;
        });
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var errors = (await AccountsHarness.JsonAsync(response))["fieldErrors"]!.AsObject();
        errors.Select(e => e.Key).Should().BeEquivalentTo(new[] { "accessTokenLifetimeMinutes", "playbackLeaseSeconds" });
    }

    /******************************************************************
     *  An environment value out of range
     ******************************************************************/

    [Fact]
    public async Task An_environment_value_out_of_range_runs_as_its_default_is_named_by_its_variable_and_never_refuses_a_save()
    {
        // Validating the raw SNACKS_MEDIA_* values on every PUT while the store runs their defaults would answer every save 400 for one bad
        // value — enabling the media server included — with the error on a field the pane locks (e.g. AccessTokenLifetimeMinutes=1).
        using var work = new TempWorkDir();
        try
        {
            EnvConfigOverrides.SetEnvironmentForTesting(new Dictionary<string, string>
            {
                ["SNACKS_MEDIA_AccessTokenLifetimeMinutes"] = "1",
                ["SNACKS_MEDIA_MaxSessionsPerAccount"] = "99",
            });
            await using var host = await MediaServerWebHost.StartAsync(new FakeClusterRoleSource());
            var loaded = await JsonAsync(await host.Client.GetAsync("/api/media-server/settings"));
            loaded["settings"]!["accessTokenLifetimeMinutes"]!.GetValue<int>().Should().Be(720, "the default runs");
            loaded["settings"]!["maxSessionsPerAccount"]!.GetValue<int>().Should().Be(3);
            var warnings = loaded["envWarnings"]!.AsArray();
            warnings.Select(w => w!["variable"]!.GetValue<string>()).Should().BeEquivalentTo("SNACKS_MEDIA_AccessTokenLifetimeMinutes", "SNACKS_MEDIA_MaxSessionsPerAccount");
            var token = warnings.Single(w => w!["field"]!.GetValue<string>() == "accessTokenLifetimeMinutes")!;
            token["value"]!.GetValue<string>().Should().Be("1");
            token["using"]!.GetValue<int>().Should().Be(720);
            token["message"]!.GetValue<string>().Should().Contain("between 3 and 10080");

            var enabled = await PutAsync(host.Client, s => s["enabled"] = true);
            var body = await JsonAsync(enabled);
            enabled.StatusCode.Should().Be(HttpStatusCode.OK, "enabling the media server is never refused for an environment value: " + body.ToJsonString());
            body["status"]!["state"]!.GetValue<string>().Should().Be("on");
            body["envWarnings"]!.AsArray().Should().HaveCount(2, "the PUT's answer names them too");

            var named = await PutAsync(host.Client, s => s["serverName"] = "Den");
            named.StatusCode.Should().Be(HttpStatusCode.OK, "a save of another field goes through");
            var after = await JsonAsync(await host.Client.GetAsync("/api/media-server/settings"));
            after["settings"]!["serverName"]!.GetValue<string>().Should().Be("Den");
            after["settings"]!["accessTokenLifetimeMinutes"]!.GetValue<int>().Should().Be(720);

            // A value the administrator submits is still checked, and only it is named.
            var refused = await PutAsync(host.Client, s => s["playbackLeaseSeconds"] = 601);
            refused.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            (await JsonAsync(refused))["fieldErrors"]!.AsObject().Select(e => e.Key).Should().BeEquivalentTo(new[] { "playbackLeaseSeconds" });
            (await PutAsync(host.Client, s => s["enabled"] = false)).StatusCode.Should().Be(HttpStatusCode.OK);
        }
        finally
        {
            EnvConfigOverrides.SetEnvironmentForTesting(null);
        }
    }

    /******************************************************************
     *  The renewal rule in GET /server
     ******************************************************************/

    [Fact]
    public async Task The_pin_renewal_rule_is_in_the_server_features_and_follows_a_settings_save_at_once()
    {
        // The Snacks Player hard-coded the 10 min window and always applied its own playing rule: an administrator's window (1–120 min) and
        // switch never reached it. GET /server now carries the rule as the server applies it, read on every answer.
        await using var h = await AccountsHarness.StartAsync();
        async Task<JsonObject> RuleAsync() => (await AccountsHarness.JsonAsync(await h.SendAsync(HttpMethod.Get, "server")))["features"]!["pinRenewal"]!.AsObject();
        var rule = await RuleAsync();
        rule.Select(p => p.Key).Should().BeEquivalentTo("requiresPlaying", "playingWindowMinutes", "advanceSeconds", "renewedLifetimeMinutes", "horizonHours",
                                                       "minimumExtensionSeconds", "capToRuntime", "runtimeSlackMinutes");
        rule["requiresPlaying"]!.GetValue<bool>().Should().BeTrue();
        rule["playingWindowMinutes"]!.GetValue<int>().Should().Be(10);
        rule["advanceSeconds"]!.GetValue<double>().Should().Be(0.5);
        rule["renewedLifetimeMinutes"]!.GetValue<double>().Should().Be(30);
        rule["horizonHours"]!.GetValue<double>().Should().Be(24);
        rule["minimumExtensionSeconds"]!.GetValue<double>().Should().Be(60);
        rule["capToRuntime"]!.GetValue<bool>().Should().BeFalse();
        rule["runtimeSlackMinutes"]!.GetValue<double>().Should().Be(30);

        (await PutAsync(h.Client, s =>
        {
            s["pinRenewalRequiresPlaying"] = false;
            s["pinRenewalPlayingWindowMinutes"] = 25;
            s["pinRenewedTokenLifetimeMinutes"] = 45;
            s["pinRenewalHorizonHours"] = 48;
            s["pinRenewalCapToRuntime"] = true;
        })).StatusCode.Should().Be(HttpStatusCode.OK);
        rule = await RuleAsync();
        rule["requiresPlaying"]!.GetValue<bool>().Should().BeFalse("the next answer follows the save");
        rule["playingWindowMinutes"]!.GetValue<int>().Should().Be(25);
        rule["renewedLifetimeMinutes"]!.GetValue<double>().Should().Be(45);
        rule["horizonHours"]!.GetValue<double>().Should().Be(48);
        rule["capToRuntime"]!.GetValue<bool>().Should().BeTrue();
    }

    [Fact]
    public async Task For_every_SNACKS_MEDIA_setting_and_every_value_it_cannot_use_enabling_and_saving_another_field_succeed_and_the_warning_names_the_variable()
    {
        // A save judged against the raw environment values would let one out of range still break a rule between fields —
        // PinLockoutInitialSeconds=5000 would refuse every save, enabling the media server included. Each row: the variable alone, the
        // settings re-read (ReloadForTests: the host keeps running), then a disable → enable and a save of another field, through the API.
        using var work = new TempWorkDir();
        var failures = new List<string>();
        try
        {
            EnvConfigOverrides.SetEnvironmentForTesting(new Dictionary<string, string>());
            await using var host = await MediaServerWebHost.StartAsync(new FakeClusterRoleSource());
            var store = host.Services.GetRequiredService<MediaServerSettingsStore>();
            var defaults = new MediaServerSettings();
            var n = 0;
            foreach (var (property, value, kind) in Rows())
            {
                n++;
                var variable = EnvConfigOverrides.MediaServerPrefix + property;
                var field = Camel(property);
                var label = $"{variable}={(value.Length > 20 ? value[..20] + "…" : value)}";
                EnvConfigOverrides.SetEnvironmentForTesting(new Dictionary<string, string> { [variable] = value });
                store.ReloadForTests();
                try
                {
                    var loaded = await GetAsync(host.Client);
                    var warning = loaded["envWarnings"]!.AsArray().FirstOrDefault(w => w!["variable"]!.GetValue<string>() == variable && w["field"]!.GetValue<string>() == field);
                    if (warning == null) { failures.Add($"{label}: no envWarning names the variable"); continue; }
                    var locked = loaded["envLocked"]!.AsArray().Select(p => p!.GetValue<string>()).Contains(field);
                    if (kind == Kind.Range)
                    {
                        if (!locked) failures.Add($"{label}: an environment value in force is locked");
                        var runs = loaded["settings"]![field]!.ToJsonString();
                        var expected = JsonSerializer.Serialize(typeof(MediaServerSettings).GetProperty(property)!.GetValue(defaults));
                        if (runs != expected) failures.Add($"{label}: runs {runs}, not the default {expected}");
                    }
                    else if (locked) failures.Add($"{label}: a skipped variable is not locked (its field stays editable)");

                    if ((await PutAsync(host.Client, s => s["enabled"] = false)) is { IsSuccessStatusCode: false } off)
                        failures.Add($"{label}: disabling answered {(int)off.StatusCode}: {await off.Content.ReadAsStringAsync()}");
                    var enabled = await PutAsync(host.Client, s => s["enabled"] = true);
                    if (!enabled.IsSuccessStatusCode) { failures.Add($"{label}: enabling answered {(int)enabled.StatusCode}: {await enabled.Content.ReadAsStringAsync()}"); continue; }
                    var other = property == nameof(MediaServerSettings.ServerName) ? "maxSessionsPerAccount" : "serverName";
                    JsonNode next = other == "serverName" ? JsonValue.Create($"Den {n}")! : JsonValue.Create(7);
                    var saved = await PutAsync(host.Client, s => s[other] = next.DeepClone());
                    if (!saved.IsSuccessStatusCode) { failures.Add($"{label}: saving {other} answered {(int)saved.StatusCode}: {await saved.Content.ReadAsStringAsync()}"); continue; }
                    var after = await GetAsync(host.Client);
                    if (after["settings"]![other]!.ToJsonString() != next.ToJsonString()) failures.Add($"{label}: {other} was not saved as submitted");
                    if (after["status"]!["state"]!.GetValue<string>() != "on") failures.Add($"{label}: the media server is not on");
                    if (!after["envWarnings"]!.AsArray().Any(w => w!["variable"]!.GetValue<string>() == variable)) failures.Add($"{label}: the PUT's answer lost the warning");
                }
                catch (Exception ex)
                {
                    failures.Add($"{label}: {ex.GetType().Name}: {ex.Message}");
                }
            }
            n.Should().BeGreaterThan(100, "every setting, each with every kind of value it cannot use");
            await PutAsync(host.Client, s => s["enabled"] = false);
        }
        finally
        {
            EnvConfigOverrides.SetEnvironmentForTesting(null);
        }
        failures.Should().BeEmpty();
    }

    /******************************************************************
     *  A submitted value against an environment value
     ******************************************************************/

    [Fact]
    public async Task A_submitted_value_that_breaks_a_rule_against_an_environment_value_is_refused_beside_it_never_silently_replaced()
    {
        // Env PinLockoutMaxMinutes=0 (out of range: the server runs 15) and a submitted first lock of 1000 s must not answer 200 and then run
        // the first lock as 5, silently: the save is refused beside the submitted field, naming the variable, and what was there stays.
        using var work = new TempWorkDir();
        try
        {
            EnvConfigOverrides.SetEnvironmentForTesting(new Dictionary<string, string> { ["SNACKS_MEDIA_PinLockoutMaxMinutes"] = "0" });
            await using var host = await MediaServerWebHost.StartAsync(new FakeClusterRoleSource());
            (await GetAsync(host.Client))["settings"]!["pinLockoutMaxMinutes"]!.GetValue<int>().Should().Be(15, "the default runs");
            var refused = await PutAsync(host.Client, s => s["pinLockoutInitialSeconds"] = 1000);
            refused.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            var fieldErrors = (await JsonAsync(refused))["fieldErrors"]!.AsObject();
            fieldErrors.Select(e => e.Key).Should().BeEquivalentTo(new[] { "pinLockoutInitialSeconds" }, "beside the submitted field");
            fieldErrors["pinLockoutInitialSeconds"]!.GetValue<string>().Should().Contain("SNACKS_MEDIA_PinLockoutMaxMinutes=0").And.Contain("the server runs 15");
            (await GetAsync(host.Client))["settings"]!["pinLockoutInitialSeconds"]!.GetValue<int>().Should().Be(5, "nothing was saved");

            (await PutAsync(host.Client, s => s["pinLockoutInitialSeconds"] = 900)).StatusCode.Should().Be(HttpStatusCode.OK, "15 min holds a 900 s first lock");
            (await GetAsync(host.Client))["settings"]!["pinLockoutInitialSeconds"]!.GetValue<int>().Should().Be(900, "saved as submitted");
        }
        finally
        {
            EnvConfigOverrides.SetEnvironmentForTesting(null);
        }
    }

    [Fact]
    public async Task An_environment_first_lock_yields_to_a_saved_longest_lock_and_once_in_force_refuses_a_shorter_one_naming_itself()
    {
        // With env PinLockoutInitialSeconds=3000 (in range) and the file's longest lock (15 min), refusing every save with a longest lock
        // under 50 min — enabling included — with a message naming no variable, beside a pane showing a first lock of 5, would leave the
        // administrator stuck. Instead the environment value yields while the saved longest lock cannot hold
        // it (saves go through, the warning stays), runs once a longest lock holds it, and then refuses a shorter one, naming itself and 3000.
        using var work = new TempWorkDir();
        try
        {
            EnvConfigOverrides.SetEnvironmentForTesting(new Dictionary<string, string> { ["SNACKS_MEDIA_PinLockoutInitialSeconds"] = "3000" });
            await using var host = await MediaServerWebHost.StartAsync(new FakeClusterRoleSource());
            var loaded = await GetAsync(host.Client);
            loaded["settings"]!["pinLockoutInitialSeconds"]!.GetValue<int>().Should().Be(5, "3000 s cannot run with a 15 min longest lock: it yields");
            loaded["envWarnings"]!.AsArray().Should().ContainSingle(w => w!["variable"]!.GetValue<string>() == "SNACKS_MEDIA_PinLockoutInitialSeconds");
            (await PutAsync(host.Client, s => s["enabled"] = true)).StatusCode.Should().Be(HttpStatusCode.OK, "enabling is never refused for it");
            (await PutAsync(host.Client, s => s["pinLockoutMaxMinutes"] = 10)).StatusCode.Should().Be(HttpStatusCode.OK, "judged against the 5 the server runs");
            var shorter = await GetAsync(host.Client);
            shorter["settings"]!["pinLockoutMaxMinutes"]!.GetValue<int>().Should().Be(10, "saved as submitted, never replaced");
            shorter["settings"]!["pinLockoutInitialSeconds"]!.GetValue<int>().Should().Be(5);

            (await PutAsync(host.Client, s => s["pinLockoutMaxMinutes"] = 60)).StatusCode.Should().Be(HttpStatusCode.OK);
            var held = await GetAsync(host.Client);
            held["settings"]!["pinLockoutInitialSeconds"]!.GetValue<int>().Should().Be(3000, "a 60 min longest lock holds it: in force");
            held["envWarnings"]!.AsArray().Should().BeEmpty();

            var refused = await PutAsync(host.Client, s => s["pinLockoutMaxMinutes"] = 10);
            refused.StatusCode.Should().Be(HttpStatusCode.BadRequest, "it would put the environment value in force out");
            var message = (await JsonAsync(refused))["fieldErrors"]!["pinLockoutMaxMinutes"]!.GetValue<string>();
            message.Should().Contain("SNACKS_MEDIA_PinLockoutInitialSeconds=3000").And.Contain("the server runs 3000",
                "the variable and the value the pane shows beside it — never a first lock that contradicts the message");
            (await GetAsync(host.Client))["settings"]!["pinLockoutMaxMinutes"]!.GetValue<int>().Should().Be(60, "nothing was saved");
            await PutAsync(host.Client, s => s["enabled"] = false);
        }
        finally
        {
            EnvConfigOverrides.SetEnvironmentForTesting(null);
        }
    }

    /******************************************************************
     *  A variable that is no value of its setting's type
     ******************************************************************/

    [Fact]
    public async Task A_variable_that_is_not_a_number_is_listed_by_its_variable_its_field_stays_editable_and_the_value_in_force_is_named()
    {
        // A non-numeric SNACKS_MEDIA_* value must not be only logged once and dropped (not locked, not in envWarnings: an editable field
        // with no hint that a variable was set). It is skipped as the docs promise (the field's own value runs and stays editable) and
        // listed.
        using var work = new TempWorkDir();
        try
        {
            EnvConfigOverrides.SetEnvironmentForTesting(new Dictionary<string, string> { ["SNACKS_MEDIA_PinLockoutInitialSeconds"] = "abc" });
            await using var host = await MediaServerWebHost.StartAsync(new FakeClusterRoleSource());
            var loaded = await GetAsync(host.Client);
            loaded["envLocked"]!.AsArray().Select(p => p!.GetValue<string>()).Should().NotContain("pinLockoutInitialSeconds", "skipped: not locked");
            var warning = loaded["envWarnings"]!.AsArray().Should().ContainSingle().Subject!;
            warning["variable"]!.GetValue<string>().Should().Be("SNACKS_MEDIA_PinLockoutInitialSeconds");
            warning["field"]!.GetValue<string>().Should().Be("pinLockoutInitialSeconds");
            warning["value"]!.GetValue<string>().Should().Be("abc");
            warning["message"]!.GetValue<string>().Should().Contain("whole number");
            // The pane shows this note under its field, so it never says "below".
            warning["message"]!.GetValue<string>().Should().EndWith("The saved value of this setting applies.").And.NotContain("below");
            warning["using"]!.GetValue<int>().Should().Be(5);

            (await PutAsync(host.Client, s => s["pinLockoutInitialSeconds"] = 20)).StatusCode.Should().Be(HttpStatusCode.OK, "the field is the administrator's");
            var after = await GetAsync(host.Client);
            after["settings"]!["pinLockoutInitialSeconds"]!.GetValue<int>().Should().Be(20, "in force");
            after["envWarnings"]!.AsArray().Single()!["using"]!.GetValue<int>().Should().Be(20, "the warning names the value in force");
        }
        finally
        {
            EnvConfigOverrides.SetEnvironmentForTesting(null);
        }
    }

    /******************************************************************
     *  The cluster flag in GET /server
     ******************************************************************/

    [Fact]
    public async Task The_cluster_flag_is_on_only_while_this_server_is_a_cluster_master_with_a_ready_compatible_node_that_accepts_playback_chunks()
    {
        // features.cluster says this server can place playback transcodes on cluster nodes: it runs as the cluster's master and at
        // least one node advertises playback chunks it can be given (the node's "Accept playback chunks" switch, the same chunk
        // protocol, its encoder self-tests done). Every answer reads the cluster as it is now.
        using var work = new TempWorkDir();
        var cluster = new ClusterStandIn(work.Path);
        await using var host = await MediaServerWebHost.StartAsync(new FakeClusterRoleSource(), services =>
        {
            services.AddSingleton<Snacks.MediaServer.Realtime.Node.IClusterPlaybackHost>(cluster);
            // Every read of the node list is current, and no liveness probe runs against the synthetic node's address.
            services.AddSingleton(new ClusterPlaybackDirectoryOptions { MaxAge = TimeSpan.Zero, ProbeInterval = TimeSpan.Zero });
        });
        (await PutSettings(host, enabled: true)).StatusCode.Should().Be(HttpStatusCode.OK);
        async Task<bool> ClusterFlagAsync()
        {
            var response = await host.Client.GetAsync("/api/media/v1/server");
            response.StatusCode.Should().Be(HttpStatusCode.OK);
            return (await Envelope(response))["features"]!["cluster"]!.GetValue<bool>();
        }

        (await ClusterFlagAsync()).Should().BeFalse("a standalone server encodes every playback chunk itself");

        var master = new Snacks.Models.ClusterConfig { Enabled = true, Role = "master", NodeId = "master-synthetic", NodeName = "synthetic-master" };
        cluster.Config = master;
        (await ClusterFlagAsync()).Should().BeFalse("a master with no node");

        var node = new Snacks.Models.ClusterNode
        {
            NodeId = "node-synthetic", Hostname = "synthetic-node", IpAddress = "127.0.0.1", Port = 6990, Role = "node",
            Status = Snacks.Models.NodeStatus.Online, LastHeartbeat = DateTime.UtcNow,
            Capabilities = new Snacks.Models.WorkerCapabilities(),
        };
        cluster.NodeList.Add(node);
        (await ClusterFlagAsync()).Should().BeFalse("the node does not accept playback chunks");

        var advert = new Snacks.Models.NodePlaybackCapabilities
        {
            ProtocolVersion = ClusterPlaybackProtocol.Version, CompatibilityId = ClusterPlaybackProtocol.CompatibilityId, AcceptsChunks = true, State = "testing",
        };
        node.Capabilities.Playback = advert;
        (await ClusterFlagAsync()).Should().BeFalse("the node's playback encoders are still being tested");

        advert.State = "ready";
        (await ClusterFlagAsync()).Should().BeTrue("a ready node accepts this master's playback chunks");

        advert.CompatibilityId = "another-build";
        (await ClusterFlagAsync()).Should().BeFalse("a node on another chunk protocol is never given a chunk");
        advert.CompatibilityId = ClusterPlaybackProtocol.CompatibilityId;
        (await ClusterFlagAsync()).Should().BeTrue();

        node.Status = Snacks.Models.NodeStatus.Offline;
        (await ClusterFlagAsync()).Should().BeFalse("an offline node is given no chunk");
        node.Status = Snacks.Models.NodeStatus.Online;
        (await ClusterFlagAsync()).Should().BeTrue();

        cluster.Config = new Snacks.Models.ClusterConfig { Enabled = false, Role = "master", NodeId = master.NodeId };
        (await ClusterFlagAsync()).Should().BeFalse("cluster mode is off, whatever nodes are still listed");

        await PutSettings(host, enabled: false);
    }

    /// <summary> A cluster whose configuration and node list a test sets directly. Synthetic names only. </summary>
    private sealed class ClusterStandIn(string workDirectory) : Snacks.MediaServer.Realtime.Node.IClusterPlaybackHost
    {
        public Snacks.Models.ClusterConfig Config { get; set; } = new();

        public event Action? ConfigApplied { add { } remove { } }

        public IReadOnlyList<Snacks.Models.HardwareDevice> LocalDevices => [];

        public List<Snacks.Models.ClusterNode> NodeList { get; } = [];

        public IReadOnlyCollection<Snacks.Models.ClusterNode> Nodes => NodeList;

        public string WorkDirectory { get; } = workDirectory;

        public string? MasterUrl => null;
    }
}
