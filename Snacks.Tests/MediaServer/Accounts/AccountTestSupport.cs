using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using SkiaSharp;
using Snacks.MediaServer;
using Snacks.MediaServer.Accounts;
using Snacks.Services;
using Snacks.Tests.MediaServer.Accounts;
using Xunit;

namespace Snacks.Tests.MediaServer.Accounts;

/******************************************************************
 *  Account test support. Classes using AccountsHarness join
 *  [Collection("EnvConfigOverrides")] (it sets SNACKS_WORK_DIR).
 *  Names, passwords and PINs are synthetic test values.
 ******************************************************************/

/// <summary> A clock the test moves by hand (timers stay real). </summary>
internal sealed class ManualClock(DateTimeOffset start) : TimeProvider
{
    private DateTimeOffset _now = start;

    public ManualClock() : this(new DateTimeOffset(DateTime.UtcNow.Ticks / TimeSpan.TicksPerSecond * TimeSpan.TicksPerSecond, TimeSpan.Zero)) { }

    public override DateTimeOffset GetUtcNow() => _now;

    public void Advance(TimeSpan by) => _now += by;
}

/// <summary> The real PBKDF2 hasher, counting every derivation and the iteration counts used. </summary>
internal sealed class CountingCredentialHasher(PlayerCredentialHashOptions options) : Pbkdf2PlayerCredentialHasher(options)
{
    private readonly List<int> _iterations = new();

    public int Calls
    {
        get { lock (_iterations) return _iterations.Count; }
    }

    public IReadOnlyList<int> Iterations
    {
        get { lock (_iterations) return _iterations.ToList(); }
    }

    protected override byte[] Derive(string secret, byte[] salt, int iterations)
    {
        lock (_iterations) _iterations.Add(iterations);
        return base.Derive(secret, salt, iterations);
    }
}

/// <summary> Knobs of <see cref="AccountsHarness"/>. </summary>
internal sealed class AccountsHarnessOptions
{
    /// <summary> Long by default: tests prove invalidation never waits for the cache TTL. </summary>
    public TimeSpan CacheTimeToLive { get; set; } = TimeSpan.FromHours(1);

    public int HashConcurrency { get; set; } = 4;

    public TimeSpan HashMaxWait { get; set; } = TimeSpan.FromSeconds(5);

    public int MaxDevicesPerUser { get; set; } = 20;

    /// <summary> Cheap PBKDF2 for speed (the format and rehash rules are the same). </summary>
    public PlayerCredentialHashOptions Hashing { get; set; } = new() { PasswordIterations = 2_000, PinIterations = 1_000, MinimumIterations = 500 };
}

/// <summary>
///     A Kestrel loopback host with the media server enabled, a manual clock, a counting hasher and cheap PBKDF2.
///     <see cref="Client"/> is the control-panel client (carries an API key once <see cref="EnableAdminAuthAsync"/> ran);
///     player calls go through <see cref="SendAsync"/> with an explicit bearer.
/// </summary>
internal sealed class AccountsHarness : IAsyncDisposable
{
    public const string Password = "correct-horse-7";

    private readonly TempWorkDir _work;
    private readonly HttpClient  _player;

    private AccountsHarness(TempWorkDir work, MediaServerWebHost host, ManualClock clock, CountingCredentialHasher hasher)
    {
        _work   = work;
        _player = new HttpClient { BaseAddress = host.Client.BaseAddress };
        Host   = host;
        Clock  = clock;
        Hasher = hasher;
    }

    public MediaServerWebHost Host { get; }

    public ManualClock Clock { get; }

    public CountingCredentialHasher Hasher { get; }

    public HttpClient Client => Host.Client;

    public IServiceProvider Services => Host.Services;

    /// <summary> Every response body seen (for the "never returns a hash" checks). </summary>
    public List<string> Bodies { get; } = new();

    public static async Task<AccountsHarness> StartAsync(Action<AccountsHarnessOptions>? configure = null, Action<IServiceCollection>? services = null)
    {
        var options = new AccountsHarnessOptions();
        configure?.Invoke(options);
        var work   = new TempWorkDir();
        var clock  = new ManualClock();
        var hasher = new CountingCredentialHasher(options.Hashing);
        var host = await MediaServerWebHost.StartAsync(new FakeClusterRoleSource(), collection =>
        {
            collection.AddSingleton<TimeProvider>(clock);
            collection.AddSingleton(options.Hashing);
            collection.AddSingleton<IPlayerCredentialHasher>(hasher);
            collection.AddSingleton(new PlayerHashGateOptions { MaxConcurrency = options.HashConcurrency, MaxWait = options.HashMaxWait, RetryAfterSeconds = 2 });
            collection.AddSingleton(new PlayerTokenCacheOptions { TimeToLive = options.CacheTimeToLive });
            // Bound to the settings as the module's own instance is (the defaults are the same), so a saved
            // setting reaches the accounts layer here as in production.
            collection.AddSingleton(sp => Snacks.MediaServer.MediaServerTuning.Bind(new PlayerAccountOptions { MaxDevicesPerUser = options.MaxDevicesPerUser },
                                                                                   sp.GetService<Snacks.MediaServer.MediaServerSettingsStore>()));
            services?.Invoke(collection);
        });
        var harness = new AccountsHarness(work, host, clock, hasher);
        await harness.SetEnabledAsync(true);
        return harness;
    }

    public async Task SetEnabledAsync(bool enabled)
    {
        var current  = await JsonAsync(await Client.GetAsync("/api/media-server/settings"));
        var settings = current["settings"]!.AsObject();
        settings["enabled"] = enabled;
        var response = await Client.PutAsync("/api/media-server/settings", new StringContent(settings.ToJsonString(), Encoding.UTF8, "application/json"));
        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    /// <summary> Turns control-panel sign-in on and authenticates <see cref="Client"/> with an API key. </summary>
    public Task EnableAdminAuthAsync()
    {
        var auth = Services.GetRequiredService<AuthService>();
        auth.UpdateConfig(enabled: true, username: "admin", newPassword: "admin-password-for-tests");
        Client.DefaultRequestHeaders.Remove("X-Api-Key");
        Client.DefaultRequestHeaders.Add("X-Api-Key", auth.GenerateApiKey());
        return Task.CompletedTask;
    }

    public Task DisableAdminAuthAsync()
    {
        var auth = Services.GetRequiredService<AuthService>();
        auth.UpdateConfig(enabled: false, username: "admin", newPassword: null);
        return Task.CompletedTask;
    }

    /******************************************************************
     *  Admin API
     ******************************************************************/

    /// <summary> Creates a player through the admin API (201 expected) and returns its <c>player</c> object. </summary>
    public async Task<JsonObject> CreatePlayerAsync(string username, object? extra = null)
    {
        var body = JsonNode.Parse(System.Text.Json.JsonSerializer.Serialize(extra ?? new { }))!.AsObject();
        body["username"] = username;
        body["password"] ??= Password;
        var response = await Client.PostAsync("/api/media-server/players", new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"));
        await Remember(response);
        var json = await JsonAsync(response);
        response.StatusCode.Should().Be(HttpStatusCode.Created, json.ToJsonString());
        return json["player"]!.AsObject();
    }

    public async Task<HttpResponseMessage> AdminAsync(HttpMethod method, string path, object? body = null)
    {
        using var request = new HttpRequestMessage(method, path);
        if (body != null) request.Content = JsonContent.Create(body);
        var response = await Client.SendAsync(request);
        await Remember(response);
        return response;
    }

    /******************************************************************
     *  Player API
     ******************************************************************/

    public async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, string? bearer = null, object? body = null,
                                                     string? forwardedFor = null)
    {
        using var request = new HttpRequestMessage(method, "/api/media/v1/" + path.TrimStart('/'));
        if (bearer != null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        if (forwardedFor != null) request.Headers.Add("X-Forwarded-For", forwardedFor);
        if (body != null) request.Content = JsonContent.Create(body);
        // Player requests never carry the control-panel key.
        var response = await _player.SendAsync(request);
        await Remember(response);
        return response;
    }

    /// <summary> Signs in (200 expected). </summary>
    public async Task<Login> LoginAsync(string username, string password = Password, string deviceName = "Test device")
    {
        var response = await SendAsync(HttpMethod.Post, "auth/login", body: new { username, password, deviceName, platform = "linux" });
        var json = await JsonAsync(response);
        response.StatusCode.Should().Be(HttpStatusCode.OK, json.ToJsonString());
        return new Login(json["refreshToken"]!.GetValue<string>(), json["accessToken"]?.GetValue<string>(), json);
    }

    /// <summary> Mints an access token (200 expected). </summary>
    public async Task<string> TokenAsync(string refreshToken, int? profileId = null, string? pin = null)
    {
        var response = await SendAsync(HttpMethod.Post, "auth/token", body: new { refreshToken, profileId, pin });
        var json = await JsonAsync(response);
        response.StatusCode.Should().Be(HttpStatusCode.OK, json.ToJsonString());
        return json["accessToken"]!.GetValue<string>();
    }

    /// <summary> Status of <c>GET /me</c> with an access token. </summary>
    public async Task<HttpStatusCode> MeStatusAsync(string accessToken) => (await SendAsync(HttpMethod.Get, "me", accessToken)).StatusCode;

    /// <summary> Status of <c>GET /profiles</c> with a refresh token. </summary>
    public async Task<HttpStatusCode> ProfilesStatusAsync(string refreshToken) => (await SendAsync(HttpMethod.Get, "profiles", refreshToken)).StatusCode;

    public static async Task<JsonObject> JsonAsync(HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync();
        return string.IsNullOrEmpty(text) ? new JsonObject() : JsonNode.Parse(text)!.AsObject();
    }

    private async Task Remember(HttpResponseMessage response)
    {
        await response.Content.LoadIntoBufferAsync();
        var text = await response.Content.ReadAsStringAsync();
        lock (Bodies) Bodies.Add(text);
    }

    public async ValueTask DisposeAsync()
    {
        _player.Dispose();
        await Host.DisposeAsync();
        _work.Dispose();
    }

    /// <summary> A sign-in result. </summary>
    internal sealed record Login(string RefreshToken, string? AccessToken, JsonObject Body);
}

/// <summary> Reads and saves the media server settings through <c>/api/media-server/settings</c>. </summary>
internal static class MediaSettingsApi
{
    internal static async Task<JsonObject> JsonAsync(HttpResponseMessage response) => JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsObject();

    internal static async Task<JsonObject> GetAsync(HttpClient client) => await JsonAsync(await client.GetAsync("/api/media-server/settings"));

    internal static async Task<HttpResponseMessage> PutAsync(HttpClient client, Action<JsonObject> change)
    {
        var settings = (await GetAsync(client))["settings"]!.AsObject();
        change(settings);
        return await client.PutAsync("/api/media-server/settings", new StringContent(settings.ToJsonString(), Encoding.UTF8, "application/json"));
    }

    internal static async Task<JsonObject> SettingsAsync(AccountsHarness h)
        => (await AccountsHarness.JsonAsync(await h.Client.GetAsync("/api/media-server/settings")))["settings"]!.AsObject();

    internal static async Task<HttpResponseMessage> PutAsync(AccountsHarness h, Action<JsonObject> change)
    {
        var settings = await SettingsAsync(h);
        change(settings);
        return await h.Client.PutAsync("/api/media-server/settings", new StringContent(settings.ToJsonString(), Encoding.UTF8, "application/json"));
    }
}
