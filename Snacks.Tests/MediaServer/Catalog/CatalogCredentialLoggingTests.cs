using System.Net;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Logging;
using Snacks.MediaServer.Catalog;
using Snacks.MediaServer.Catalog.Arr;
using Snacks.MediaServer.Catalog.Providers;
using Snacks.MediaServer.Catalog.Providers.Tmdb;
using Snacks.Models;
using Xunit;

namespace Snacks.Tests.MediaServer.Catalog;

/// <summary>
///     The TMDB key travels in the query string (v3) and the Arr keys in a header, so neither may reach a log line or
///     an exception: the real module registration is used (named clients from <c>AddMediaCatalog</c>, Microsoft logging
///     at Trace with HttpClientFactory's handlers, and the module's Serilog logger), only the primary handler is fake.
/// </summary>
[Collection(GlobalLogSinkCollection.Name)]   // asserts on the global Serilog sink, so it runs alone
public sealed class CatalogCredentialLoggingTests
{
    private const string ArrKey = "arr-secret-0f9e8d7c6b5a";

    [Fact]
    public async Task Neither_the_TMDB_key_nor_an_Arr_key_appears_in_any_log_line_or_exception()
    {
        var logs = new CapturingLoggerProvider();
        var seen = new RecordingHandler((request, _) => Task.FromResult(request.RequestUri!.AbsolutePath switch
        {
            "/3/movie/9001"  => TmdbRoutes.Standard(request),
            "/3/movie/1"     => Responses.Status(HttpStatusCode.Unauthorized),
            "/3/movie/2"     => Responses.Status(HttpStatusCode.InternalServerError),
            "/3/movie/3"     => throw new HttpRequestException($"connection reset while reading {request.RequestUri}"),
            "/3/movie/4"     => Responses.Json("{ broken"),
            "/api/v3/movie"  => Responses.Status(HttpStatusCode.Unauthorized),
            "/api/v3/series" => throw new HttpRequestException($"refused {request.RequestUri} {request.Headers}"),
            _                => Responses.Status(HttpStatusCode.NotFound),
        }));
        var integrations = new FakeIntegrations
        {
            Tmdb   = new TmdbIntegration { Enabled = true, ApiKey = TmdbHarness.V3Key },
            Radarr = new ArrIntegration { Enabled = true, BaseUrl = "http://radarr.test", ApiKey = ArrKey },
            Sonarr = new ArrIntegration { Enabled = true, BaseUrl = "http://sonarr.test", ApiKey = ArrKey },
        };
        using var module = new MediaServerTestContext(services =>
        {
            services.AddLogging(builder => builder.SetMinimumLevel(LogLevel.Trace).AddProvider(logs));
            services.AddSingleton<ICatalogIntegrations>(integrations);
            services.PostConfigureAll<HttpClientFactoryOptions>(options =>
                options.HttpMessageHandlerBuilderActions.Add(builder => builder.PrimaryHandler = seen));
        });
        using var serilog = CapturingSerilogSink.Install(out var sink);
        var tmdb = module.Services.GetRequiredService<TmdbMetadataProvider>();
        var arr = module.Services.GetRequiredService<ArrIdentityCatalog>();

        var failures = new List<Exception>();
        (await tmdb.GetMovieAsync(9001, null, default)).Should().NotBeNull();
        foreach (var id in new[] { 1, 2, 3, 4 })
        {
            try { await tmdb.GetMovieAsync(id, null, default); }
            catch (Exception ex) { failures.Add(ex); }
        }
        await arr.RefreshDueAsync(force: true, default);

        // The key really was sent (in the query for a v3 key, in the header for Arr) …
        seen.Requests.Should().Contain(request => request.Url.Contains("api_key=" + TmdbHarness.V3Key));
        seen.Requests.Should().Contain(request => request.ApiKeyHeader == ArrKey);
        // … yet it is nowhere in what gets logged or thrown.
        failures.Should().HaveCount(4).And.OnlyContain(ex => ex is MetadataProviderException);
        failures.Select(ex => ex.ToString()).Should().NotContain(text => text.Contains(TmdbHarness.V3Key) || text.Contains("api_key"));
        logs.Lines.Should().NotContain(line => line.Contains(TmdbHarness.V3Key) || line.Contains(ArrKey) || line.Contains("api_key"));
        logs.Lines.Should().NotContain(line => line.Contains("System.Net.Http.HttpClient.MediaServer"),
            "HttpClientFactory's request loggers are removed from the metadata clients");
        sink.Lines.Should().NotBeEmpty("the rejected key and the failed Arr refreshes are logged");
        // A failure prints the offending events (level, SourceContext, text) with the keys redacted.
        sink.Events.Where(e => e.Text.Contains(TmdbHarness.V3Key) || e.Text.Contains(ArrKey) || e.Text.Contains("api_key"))
            .Select(e => CapturingSerilogSink.Show(e, TmdbHarness.V3Key, ArrKey)).Should().BeEmpty("no Serilog event carries a key");
        arr.GetStatus(ArrSource.Radarr).LastError.Should().NotContain(ArrKey);
        arr.GetStatus(ArrSource.Sonarr).LastError.Should().NotBeNull().And.NotContain(ArrKey);
    }

    [Fact]
    public void Credential_descriptions_never_print_the_secret()
    {
        var v3 = TmdbCredential.From(new TmdbIntegration { Enabled = true, ApiKey = TmdbHarness.V3Key })!;
        var v4 = TmdbCredential.From(new TmdbIntegration { Enabled = true, ApiKey = "Bearer " + TmdbHarness.V4Token })!;

        v3.IsV3Key.Should().BeTrue();
        v4.IsV3Key.Should().BeFalse();
        v4.Secret.Should().Be(TmdbHarness.V4Token);
        v3.ToString().Should().NotContain(TmdbHarness.V3Key);
        v4.ToString().Should().NotContain("synthetic-read-access-token");
        v3.Fingerprint.Should().HaveLength(16).And.NotBe(v4.Fingerprint);
        TmdbCredential.From(new TmdbIntegration { Enabled = true, ApiKey = "two words" }).Should().BeNull();
        TmdbCredential.From(new TmdbIntegration { Enabled = true, ApiKey = "line\nbreak" }).Should().BeNull();
        TmdbCredential.From(new TmdbIntegration { Enabled = false, ApiKey = TmdbHarness.V3Key }).Should().BeNull();
    }
}
