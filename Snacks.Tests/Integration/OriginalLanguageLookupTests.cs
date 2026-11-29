using System.Net;
using System.Text;
using FluentAssertions;
using Snacks.Models;
using Snacks.Services;
using Xunit;

namespace Snacks.Tests.Integration;

/// <summary>
///     Pins the failure behavior of the Sonarr/Radarr original-language lookup that the
///     dispatch path depends on: an HttpClient timeout (a TaskCanceledException with an
///     un-cancelled caller token) must degrade to null — NOT propagate and unwind the
///     scheduler — and failures must be negative-cached so a struggling Arr instance
///     isn't re-fetched on every dispatch. Mutates the process-wide SNACKS_WORK_DIR,
///     so it must share the EnvConfigOverrides collection with every other suite
///     that touches that env var — xUnit runs distinct collections in parallel, and
///     an un-collected class racing ApiKeyAuthTests flips the work dir mid-test
///     (auth.json written to one dir, validated against another).
/// </summary>
[Collection("EnvConfigOverrides")]
public sealed class OriginalLanguageLookupTests : IDisposable
{
    private const string TvPath = "/tv/Some Show (2020)/Season 01/Some Show - S01E01.mkv";

    private readonly string  _workDir;
    private readonly string? _priorWorkDir;

    public OriginalLanguageLookupTests()
    {
        _workDir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"snacks-lookup-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_workDir);
        _priorWorkDir = Environment.GetEnvironmentVariable("SNACKS_WORK_DIR");
        Environment.SetEnvironmentVariable("SNACKS_WORK_DIR", _workDir);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("SNACKS_WORK_DIR", _priorWorkDir);
        try { Directory.Delete(_workDir, recursive: true); } catch { }
    }

    private static IntegrationService NewService(StubHandler handler)
    {
        var svc = new IntegrationService(new ConfigFileService(new FileService()), new StubFactory(handler));
        svc.SaveConfig(new IntegrationConfig
        {
            Sonarr = new ArrIntegration { Enabled = true, BaseUrl = "http://sonarr.test:8989", ApiKey = "k" },
            Radarr = new ArrIntegration { Enabled = true, BaseUrl = "http://radarr.test:7878", ApiKey = "k" },
        });
        return svc;
    }

    private static StubHandler CatalogHandler(string json) => new(_ => new HttpResponseMessage(HttpStatusCode.OK)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json"),
    });


    [Fact]
    public async Task Timeout_with_uncancelled_token_returns_null_instead_of_throwing()
    {
        // HttpClient timeouts surface as TaskCanceledException even when the caller
        // passed CancellationToken.None — the scheduler's exact call shape.
        var handler = new StubHandler(_ => throw new TaskCanceledException("timed out"));
        var svc = NewService(handler);

        var result = await svc.LookupOriginalLanguageAsync(TvPath, "sonarr", CancellationToken.None);

        result.Should().BeNull();
        handler.Calls.Should().Be(1);
    }


    [Fact]
    public async Task Genuine_caller_cancellation_still_propagates()
    {
        var handler = new StubHandler(_ => throw new TaskCanceledException("cancelled"));
        var svc = NewService(handler);

        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => svc.LookupOriginalLanguageAsync(TvPath, "sonarr", cts.Token));
    }


    [Fact]
    public async Task Failed_fetch_is_negative_cached()
    {
        var handler = new StubHandler(_ => throw new TaskCanceledException("timed out"));
        var svc = NewService(handler);

        (await svc.LookupOriginalLanguageAsync(TvPath, "sonarr", CancellationToken.None)).Should().BeNull();
        (await svc.LookupOriginalLanguageAsync(TvPath, "sonarr", CancellationToken.None)).Should().BeNull();

        // Second lookup within the failure TTL must not re-hit the endpoint.
        handler.Calls.Should().Be(1);
    }


    [Fact]
    public async Task NonSuccess_status_is_negative_cached()
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        var svc = NewService(handler);

        (await svc.LookupOriginalLanguageAsync(TvPath, "sonarr", CancellationToken.None)).Should().BeNull();
        (await svc.LookupOriginalLanguageAsync(TvPath, "sonarr", CancellationToken.None)).Should().BeNull();

        handler.Calls.Should().Be(1);
    }


    [Fact]
    public async Task Successful_fetch_resolves_language_and_caches_the_catalogue()
    {
        const string json = """[{"path":"/tv/Some Show (2020)","originalLanguage":{"name":"English"}}]""";
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        });
        var svc = NewService(handler);

        (await svc.LookupOriginalLanguageAsync(TvPath, "sonarr", CancellationToken.None)).Should().Be("en");
        (await svc.LookupOriginalLanguageAsync(TvPath, "sonarr", CancellationToken.None)).Should().Be("en");

        handler.Calls.Should().Be(1);
    }


    /******************************************************************
     *  Folder-name fallback (Arr paths that don't prefix the local path)
     ******************************************************************/

    [Theory]
    [InlineData("sonarr", """[{"path":"/tv/Mr. Robot (2015)","originalLanguage":{"name":"English"}}]""",
                "/mnt/media/TV/Mr. Robot (2015)/Season 01/Mr. Robot - S01E01.mkv", "en")]
    [InlineData("radarr", """[{"path":"/movies/Mr. Nobody (2009)","originalLanguage":{"name":"French"}}]""",
                "/mnt/media/Movies/Mr. Nobody (2009)/Mr. Nobody (2009) Bluray-1080p.mkv", "fr")]
    public async Task Fallback_matches_folder_names_containing_dots(string provider, string catalog, string path, string expected)
    {
        // A dot in a directory name is not a file extension: "Mr. Robot (2015)" must not
        // be compared as "Mr".
        var svc = NewService(CatalogHandler(catalog));

        (await svc.LookupOriginalLanguageAsync(path, provider, CancellationToken.None)).Should().Be(expected);
    }


    [Theory]
    [InlineData(@"D:\Media\Movies\TRON - Legacy (2010).mkv")]
    [InlineData("/mnt/media/Movies/TRON - Legacy (2010)/TRON - Legacy (2010).mkv")]
    public async Task Fallback_still_matches_a_movie_file_named_like_the_arr_folder(string path)
    {
        // Flat layout (file directly in Movies) relies on the file name minus its extension.
        var svc = NewService(CatalogHandler("""[{"path":"/movies/TRON - Legacy (2010)","originalLanguage":{"name":"English"}}]"""));

        (await svc.LookupOriginalLanguageAsync(path, "radarr", CancellationToken.None)).Should().Be("en");
    }


    /******************************************************************
     *  TMDb: a key of your own, else Snacks' built-in token
     ******************************************************************/

    private const string BuiltInStandIn = "eyJhbGciOiJIUzI1NiJ9.synthetic-built-in-token.signature";
    private const string UserV3Key      = "0123456789abcdef0123456789abcdef";

    private static IntegrationService NewTmdbService(StubHandler handler, bool lookupOn, string apiKey)
    {
        var svc = new IntegrationService(new ConfigFileService(new FileService()), new StubFactory(handler)) { TmdbBuiltInToken = BuiltInStandIn };
        svc.SaveConfig(new IntegrationConfig { Tmdb = new TmdbIntegration { Enabled = lookupOn, ApiKey = apiKey } });
        return svc;
    }

    [Fact]
    public async Task TMDb_lookup_needs_no_key_and_sends_the_built_in_token_as_a_bearer()
    {
        var handler = CatalogHandler("""{"results":[{"original_language":"ja"}]}""");
        var svc = NewTmdbService(handler, lookupOn: true, apiKey: "");

        (await svc.LookupOriginalLanguageAsync(TvPath, "tmdb", CancellationToken.None)).Should().Be("ja");
        (await svc.LookupOriginalLanguageAsync(TvPath, "Auto", CancellationToken.None)).Should().Be("ja", "Auto still picks TMDb when its lookup is on");

        handler.Seen.Should().HaveCount(2).And.OnlyContain(seen => seen.Authorization == "Bearer " + BuiltInStandIn
                                                                   && seen.Url.StartsWith("https://api.themoviedb.org/3/search/tv?")
                                                                   && !seen.Url.Contains("api_key") && !seen.Url.Contains("synthetic-built-in-token"));
    }

    [Fact]
    public async Task TMDb_lookup_uses_a_key_of_your_own_first()
    {
        var handler = CatalogHandler("""{"results":[{"original_language":"fr"}]}""");
        var svc = NewTmdbService(handler, lookupOn: true, apiKey: UserV3Key);

        (await svc.LookupOriginalLanguageAsync(TvPath, "tmdb", CancellationToken.None)).Should().Be("fr");

        handler.Seen.Single().Authorization.Should().BeNull();
        handler.Seen.Single().Url.Should().Contain("api_key=" + UserV3Key);
    }

    [Fact]
    public async Task TMDb_lookup_switched_off_sends_nothing_even_with_the_built_in_token()
    {
        var handler = CatalogHandler("""{"results":[{"original_language":"ja"}]}""");
        var svc = NewTmdbService(handler, lookupOn: false, apiKey: "");

        (await svc.LookupOriginalLanguageAsync(TvPath, "tmdb", CancellationToken.None)).Should().BeNull();
        (await svc.LookupOriginalLanguageAsync(TvPath, "Auto", CancellationToken.None)).Should().BeNull();

        handler.Calls.Should().Be(0);
    }

    [Theory]
    [InlineData("", HttpStatusCode.OK, true, "TMDb connection OK (Snacks' built-in key)")]
    [InlineData("", HttpStatusCode.Unauthorized, false, "Snacks' built-in TMDB key was rejected. Enter your own key under Settings → Connections → TMDb.")]
    [InlineData(UserV3Key, HttpStatusCode.OK, true, "TMDb connection OK")]
    [InlineData(UserV3Key, HttpStatusCode.Unauthorized, false, "HTTP 401")]
    public async Task TMDb_test_checks_the_entered_key_or_else_the_built_in_one(string apiKey, HttpStatusCode status, bool ok, string message)
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(status) { Content = new StringContent("{}", Encoding.UTF8, "application/json") });
        var svc = NewTmdbService(handler, lookupOn: false, apiKey: "");

        (await svc.TestTmdbAsync(apiKey)).Should().Be((ok, message));

        handler.Seen.Single().Url.Should().StartWith("https://api.themoviedb.org/3/configuration");
        handler.Seen.Single().Authorization.Should().Be(apiKey.Length == 0 ? "Bearer " + BuiltInStandIn : null);
    }

    [Fact]
    public void The_built_in_token_is_never_in_the_settings_API_or_what_cluster_workers_pull()
    {
        var svc = NewTmdbService(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)), lookupOn: true, apiKey: "");

        var settings = (Microsoft.AspNetCore.Mvc.JsonResult)new Snacks.Controllers.IntegrationsController(svc).Get();
        var forWorkers = (Microsoft.AspNetCore.Mvc.JsonResult)new Snacks.Controllers.ClusterController(null!, svc, null!, null!, null!, null!).GetIntegrations();

        var settingsJson = System.Text.Json.JsonSerializer.Serialize(settings.Value);
        var workersJson  = System.Text.Json.JsonSerializer.Serialize(forWorkers.Value);
        settingsJson.Should().NotContain("synthetic-built-in-token").And.NotContain(Snacks.Services.Tmdb.TmdbBuiltInCredential.ShippedToken);
        workersJson.Should().NotContain("synthetic-built-in-token").And.NotContain(Snacks.Services.Tmdb.TmdbBuiltInCredential.ShippedToken);
        ((IntegrationConfig)forWorkers.Value!).Tmdb.ApiKey.Should().BeEmpty("only a key the user entered is shared; each worker has the built-in token itself");
        System.Text.Json.Nodes.JsonNode.Parse(settingsJson)!["tmdb"]!["apiKey"]!.GetValue<string>().Should().BeEmpty();
    }


    /******************************************************************
     *  HTTP stubs
     ******************************************************************/

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _respond;
        public int Calls;
        public readonly System.Collections.Concurrent.ConcurrentQueue<(string Url, string? Authorization)> Seen = new();

        public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) => _respond = respond;

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Calls);
            Seen.Enqueue((request.RequestUri!.AbsoluteUri, request.Headers.Authorization?.ToString()));
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(_respond(request));
        }
    }

    private sealed class StubFactory : IHttpClientFactory
    {
        private readonly StubHandler _handler;
        public StubFactory(StubHandler handler) => _handler = handler;
        public HttpClient CreateClient(string name) => new(_handler, disposeHandler: false);
    }
}
