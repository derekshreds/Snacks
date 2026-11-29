using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Snacks.MediaServer.Catalog.Arr;
using Snacks.MediaServer.Catalog.Matching;
using Snacks.MediaServer.Catalog.Providers;
using Snacks.MediaServer.Library.Probing;
using Snacks.Tests.MediaServer.MediaLibrary;
using Xunit;

namespace Snacks.Tests.MediaServer.Catalog;

/// <summary>
///     <c>/api/media-server/catalog</c> through the real pipeline (Kestrel loopback, AuthMiddleware, MVC, the hosted scan,
///     probe and matching workers) with the fake probe and a programmable provider: the disabled gate, live matching to a
///     listed reason, filters and validation (envelope errors), TMDB search, fix match, lock, refresh (a transient failure
///     answers <c>503 capacity</c>) and refresh all. Names are synthetic; the network is never used.
/// </summary>
[Collection("EnvConfigOverrides")]
public sealed class MediaCatalogApiTests
{
    private readonly FakeMediaProbe _probe = new();
    private readonly FakeMetadataProvider _provider = new();
    private readonly FakeSelector _selector;

    public MediaCatalogApiTests() => _selector = new FakeSelector(_provider);

    private Task<MediaServerWebHost> StartAsync()
        => MediaServerWebHost.StartAsync(new FakeClusterRoleSource(), services =>
        {
            services.AddSingleton<IMediaProbe>(_probe);
            services.AddSingleton<IMetadataProviderSelector>(_selector);
            services.AddSingleton<IArrIdentityLookup>(new FakeArrLookup());
            services.AddSingleton(new CatalogMatchingOptions { InitialDelay = TimeSpan.Zero, WakeDebounce = TimeSpan.FromMilliseconds(50) });
        });

    [Fact]
    public async Task While_off_the_catalog_api_answers_server_disabled_and_the_page_is_not_found()
    {
        using var work = new TempWorkDir();
        await using var host = await StartAsync();

        foreach (var path in new[] { "/api/media-server/catalog/status", "/api/media-server/catalog/items", "/api/media-server/catalog/search?type=movie&q=x" })
        {
            var response = await host.Client.GetAsync(path);
            response.StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await Json(response))["error"]!.GetValue<string>().Should().Be("server_disabled");
        }
        (await host.Client.PostAsync("/api/media-server/catalog/refresh", JsonContent.Create(new { }))).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await host.Client.GetAsync("/media-server/catalog")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        File.Exists(work.DatabasePath).Should().BeFalse();
    }

    [Fact]
    public async Task Titles_are_matched_live_listed_with_reasons_and_can_be_searched_fixed_locked_and_refreshed()
    {
        using var work = new TempWorkDir();
        await using var host = await StartAsync();
        await EnableAsync(host);
        _provider.AddMovie(91101, "Alpha Light", 2001);
        _provider.AddMovie(91102, "Zeta Reel Proper", 1999);
        var movies = Path.Combine(work.Path, "uploads", "movies");
        WriteMedia(Path.Combine(movies, "Alpha Light (2001)", "Alpha Light (2001).mkv"));
        WriteMedia(Path.Combine(movies, "Zeta Reel (1999)", "Zeta Reel (1999).mkv"));
        var created = await host.Client.PostAsJsonAsync("/api/media-server/libraries", new { name = "Movies", kind = "video", folders = new[] { movies }, scanIntervalMinutes = 0 });
        created.StatusCode.Should().Be(HttpStatusCode.Created);
        var libraryId = (await Json(created))["library"]!["id"]!.GetValue<int>();

        var status = await WaitForAsync(host, s => s["counts"]!["matched"]!.GetValue<int>() == 1 && s["counts"]!["unmatched"]!.GetValue<int>() == 1);
        status["matcher"]!["provider"]!.GetValue<string>().Should().Be("fake");
        status["arr"]!["radarr"]!["configured"]!.GetValue<bool>().Should().BeFalse();

        var attention = await Json(await host.Client.GetAsync($"/api/media-server/catalog/items?libraryId={libraryId}"));
        attention["total"]!.GetValue<int>().Should().Be(1);
        var zeta = attention["items"]!.AsArray().Single()!;
        zeta["title"]!.GetValue<string>().Should().Be("Zeta Reel");
        zeta["matchState"]!.GetValue<string>().Should().Be("unmatched");
        zeta["issue"]!.GetValue<string>().Should().Be("notfound");
        zeta["note"]!.GetValue<string>().Should().Contain("Zeta Reel");
        zeta["nextAttemptAt"]!.GetValue<string>().Should().EndWith("Z");
        zeta["libraries"]!.AsArray().Select(l => l!.GetValue<int>()).Should().Equal(libraryId);
        var zetaId = zeta["id"]!.GetValue<int>();

        var matched = await Json(await host.Client.GetAsync("/api/media-server/catalog/items?state=matched&type=movie"));
        var alpha = matched["items"]!.AsArray().Single()!;
        alpha["tmdbId"]!.GetValue<int>().Should().Be(91101);
        alpha["posterKey"]!.GetValue<string>().Should().MatchRegex("^[0-9a-f]{64}$");
        (await host.Client.GetAsync($"/api/media-server/artwork/{alpha["posterKey"]!.GetValue<string>()}?w=92")).StatusCode.Should().Be(HttpStatusCode.OK);

        var detail = await Json(await host.Client.GetAsync($"/api/media-server/catalog/items/{zetaId}"));
        detail["files"]!.AsArray().Should().ContainSingle().Which!["fileName"]!.GetValue<string>().Should().Be("Zeta Reel (1999).mkv");

        foreach (var bad in new[] { "items?state=bogus", "items?type=episode", "items?take=500", "items?skip=-1", "search?type=album&q=x", "search?type=movie&q=" })
        {
            var response = await host.Client.GetAsync($"/api/media-server/catalog/{bad}");
            response.StatusCode.Should().Be(HttpStatusCode.BadRequest, bad);
            (await Json(response))["error"]!.GetValue<string>().Should().Be("bad_request");
        }
        (await host.Client.GetAsync("/api/media-server/catalog/items/999999")).StatusCode.Should().Be(HttpStatusCode.NotFound);

        var search = await Json(await host.Client.GetAsync("/api/media-server/catalog/search?type=movie&q=Zeta%20Reel%20Proper&year=1999"));
        search["results"]!.AsArray().Single()!["tmdbId"]!.GetValue<int>().Should().Be(91102);

        var fix = await host.Client.PostAsJsonAsync($"/api/media-server/catalog/items/{zetaId}/match", new { tmdbId = 91102 });
        fix.StatusCode.Should().Be(HttpStatusCode.OK);
        var fixedItem = (await Json(fix))["item"]!;
        fixedItem["matchState"]!.GetValue<string>().Should().Be("manual");
        fixedItem["locked"]!.GetValue<bool>().Should().BeTrue();
        fixedItem["title"]!.GetValue<string>().Should().Be("Zeta Reel Proper");
        (await host.Client.PostAsJsonAsync($"/api/media-server/catalog/items/{zetaId}/match", new { })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var unknown = await host.Client.PostAsJsonAsync($"/api/media-server/catalog/items/{zetaId}/match", new { tmdbId = 99999 });
        unknown.StatusCode.Should().Be(HttpStatusCode.NotFound);

        var unlock = await host.Client.PutAsJsonAsync($"/api/media-server/catalog/items/{zetaId}/lock", new { locked = false });
        unlock.StatusCode.Should().Be(HttpStatusCode.OK);
        (await Json(unlock))["item"]!["locked"]!.GetValue<bool>().Should().BeFalse();
        (await host.Client.PutAsJsonAsync($"/api/media-server/catalog/items/{zetaId}/lock", new { })).StatusCode.Should().Be(HttpStatusCode.BadRequest);

        (await host.Client.PostAsync($"/api/media-server/catalog/items/{zetaId}/refresh", JsonContent.Create(new { }))).StatusCode.Should().Be(HttpStatusCode.OK);
        (await host.Client.PostAsJsonAsync($"/api/media-server/catalog/items/{zetaId}/split", new { })).StatusCode.Should().Be(HttpStatusCode.BadRequest);

        _provider.Fail = call => call.StartsWith("movie:", StringComparison.Ordinal) ? FakeMetadataProvider.Transient(TimeSpan.FromSeconds(42)) : null;
        var busy = await host.Client.PostAsync($"/api/media-server/catalog/items/{zetaId}/refresh", JsonContent.Create(new { }));
        busy.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        var envelope = await Json(busy);
        envelope["error"]!.GetValue<string>().Should().Be("capacity");
        envelope["retryAfterSeconds"]!.GetValue<int>().Should().Be(42);
        busy.Headers.RetryAfter!.Delta.Should().Be(TimeSpan.FromSeconds(42));
        _provider.Fail = null;

        var all = await host.Client.PostAsync("/api/media-server/catalog/refresh", JsonContent.Create(new { }));
        all.StatusCode.Should().Be(HttpStatusCode.Accepted);
        (await Json(all))["queued"]!.GetValue<int>().Should().Be(2);
    }

    [Fact]
    public async Task Refresh_all_without_a_provider_answers_bad_request_and_queues_nothing()
    {
        using var work = new TempWorkDir();
        await using var host = await StartAsync();
        await EnableAsync(host);
        var movies = Path.Combine(work.Path, "uploads", "movies");
        WriteMedia(Path.Combine(movies, "Lone Reel (2003)", "Lone Reel (2003).mkv"));
        (await host.Client.PostAsJsonAsync("/api/media-server/libraries", new { name = "Movies", kind = "video", folders = new[] { movies }, scanIntervalMinutes = 0 }))
            .StatusCode.Should().Be(HttpStatusCode.Created);
        // Wait until the matcher looked the title up (one attempt, backing off) before the provider goes away.
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while ((await Json(await host.Client.GetAsync("/api/media-server/catalog/items?state=all")))["items"]!.AsArray()
                   .SingleOrDefault()?["attempts"]?.GetValue<int>() != 1)
        {
            DateTime.UtcNow.Should().BeBefore(deadline, "the matcher records its first attempt");
            await Task.Delay(100);
        }
        _selector.Provider = null;
        var before = (await Json(await host.Client.GetAsync("/api/media-server/catalog/items?state=all"))).ToJsonString();

        var response = await host.Client.PostAsync("/api/media-server/catalog/refresh", JsonContent.Create(new { }));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, "nothing can be refreshed without a provider (as Fix match, Refresh and search answer)");
        var envelope = await Json(response);
        envelope["error"]!.GetValue<string>().Should().Be("bad_request");
        envelope["message"]!.GetValue<string>().Should().Be("No metadata provider is configured.");
        (await Json(await host.Client.GetAsync("/api/media-server/catalog/items?state=all"))).ToJsonString()
            .Should().Be(before, "no backoff was reset and no title was made due");
    }

    private static async Task EnableAsync(MediaServerWebHost host)
    {
        var current = await Json(await host.Client.GetAsync("/api/media-server/settings"));
        var settings = current["settings"]!.AsObject();
        settings["enabled"] = true;
        var response = await host.Client.PutAsync("/api/media-server/settings",
            new StringContent(settings.ToJsonString(), System.Text.Encoding.UTF8, "application/json"));
        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    private static void WriteMedia(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, JsonSerializer.Serialize(new FakeMedia(), StoredJson.Options));
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddHours(-1));
    }

    private static async Task<JsonNode> WaitForAsync(MediaServerWebHost host, Func<JsonNode, bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        JsonNode? status = null;
        while (DateTime.UtcNow < deadline)
        {
            status = await Json(await host.Client.GetAsync("/api/media-server/catalog/status"));
            if (condition(status)) return status;
            await Task.Delay(100);
        }
        throw new TimeoutException($"The catalog never reached the expected state: {status?.ToJsonString()}");
    }

    private static async Task<JsonObject> Json(HttpResponseMessage response)
        => JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsObject();
}
