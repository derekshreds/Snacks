using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using SkiaSharp;
using Snacks.MediaServer.Catalog.Artwork;
using Xunit;

namespace Snacks.Tests.MediaServer.Catalog;

/// <summary>
///     <c>GET /api/media-server/artwork/{key}?w=</c> through the real pipeline (Kestrel loopback, AuthMiddleware, MVC):
///     the disabled gate, immutable cache headers and conditional requests, the envelope for unknown or malformed keys and
///     for widths outside the enumerated list.
/// </summary>
[Collection("EnvConfigOverrides")]
public sealed class MediaArtworkApiTests
{
    [Fact]
    public async Task While_off_the_route_answers_server_disabled()
    {
        using var work = new TempWorkDir();
        await using var host = await MediaServerWebHost.StartAsync(new FakeClusterRoleSource());

        var response = await host.Client.GetAsync($"/api/media-server/artwork/{new string('a', 64)}?w=185");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await Json(response))["error"]!.GetValue<string>().Should().Be("server_disabled");
    }

    [Fact]
    public async Task A_variant_is_served_with_immutable_caching_and_honours_if_none_match()
    {
        using var work = new TempWorkDir();
        await using var host = await StartEnabledAsync();
        var store = host.Services.GetRequiredService<IArtworkStore>();
        var key = (await store.IngestFromBytesAsync(TestImages.Solid(640, 360, SKColors.DarkSlateBlue), CancellationToken.None)).Key;

        var response = await host.Client.GetAsync($"/api/media-server/artwork/{key}?w=185");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType!.MediaType.Should().Be("image/webp");
        response.Headers.CacheControl!.ToString().Should().Contain("max-age=31536000").And.Contain("immutable");
        response.Headers.ETag!.Tag.Should().Be($"\"{key}-185\"");
        var bytes = await response.Content.ReadAsByteArrayAsync();
        response.Content.Headers.ContentLength.Should().Be(bytes.Length);
        using (var image = TestImages.Decode(bytes)) image.Width.Should().Be(185);
        File.Exists(Path.Combine(work.ConfigDir, "media-metadata", "artwork", "variants", key[..2], key[2..4], key, "185.webp")).Should().BeTrue();

        using var conditional = new HttpRequestMessage(HttpMethod.Get, $"/api/media-server/artwork/{key}?w=185");
        conditional.Headers.IfNoneMatch.Add(new EntityTagHeaderValue($"\"{key}-185\""));
        (await host.Client.SendAsync(conditional)).StatusCode.Should().Be(HttpStatusCode.NotModified);

        var largest = await host.Client.GetAsync($"/api/media-server/artwork/{key}");
        largest.StatusCode.Should().Be(HttpStatusCode.OK);
        largest.Headers.ETag!.Tag.Should().Be($"\"{key}-640\"", "an omitted width is the original's own 640 px (never snapped down to 500)");
    }

    [Fact]
    public async Task While_every_render_slot_is_taken_a_width_not_made_yet_is_answered_with_a_larger_one_made_and_cached_a_minute_only()
    {
        // The module renders Home's widths (342, 500, 780, 1920) as an image arrives; a width not made yet asked for while every
        // render slot is busy (a cold Home's burst) is answered at once with the nearest larger width made — its own ETag, cached a minute.
        using var work = new TempWorkDir();
        await using var host = await StartEnabledAsync();
        var store = (ArtworkStore)host.Services.GetRequiredService<IArtworkStore>();
        var key = (await store.IngestFromBytesAsync(TestImages.Solid(1280, 720, SKColors.DarkSlateBlue), CancellationToken.None)).Key;
        await Snacks.Tests.MediaServer.Playback.EngineTestSupport.WaitUntilAsync(() => store.PrerendersPending == 0 && store.PrerendersDone >= 4, "Home's widths are made", TimeSpan.FromSeconds(30));
        var slots = new List<SemaphoreSlim>();
        while (store.VariantSlots.Wait(0)) slots.Add(store.VariantSlots);
        HttpResponseMessage response;
        try { response = await host.Client.GetAsync($"/api/media-server/artwork/{key}?w=185"); }
        finally { foreach (var slot in slots) slot.Release(); }
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Headers.ETag!.Tag.Should().Be($"\"{key}-342\"", "the nearest larger width made");
        response.Headers.CacheControl!.Private.Should().BeTrue();
        response.Headers.CacheControl.MaxAge.Should().Be(TimeSpan.FromSeconds(60), "not the immutable year of an exact width");
        response.Headers.CacheControl.ToString().Should().NotContain("immutable");
        var exact = await host.Client.GetAsync($"/api/media-server/artwork/{key}?w=342");
        exact.Headers.CacheControl!.ToString().Should().Contain("immutable");
    }

    [Theory]
    [InlineData("0000000000000000000000000000000000000000000000000000000000000000")]
    [InlineData("ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789")]
    [InlineData("abc")]
    [InlineData("..%2F..%2F..%2Fetc%2Fpasswd")]
    [InlineData("a%2Fb")]
    [InlineData("abcdef0123456789abcdef0123456789abcdef0123456789abcdef0123456789.webp")]
    public async Task Unknown_or_malformed_keys_are_a_404_envelope(string key)
    {
        using var work = new TempWorkDir();
        await using var host = await StartEnabledAsync();

        var response = await host.Client.GetAsync($"/api/media-server/artwork/{key}?w=92");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await Json(response))["error"]!.GetValue<string>().Should().Be("not_found");
        response.Headers.CacheControl!.NoStore.Should().BeTrue();
    }

    [Theory]
    [InlineData("100")]
    [InlineData("abc")]
    [InlineData("-185")]
    [InlineData("4096")]
    public async Task A_width_outside_the_enumerated_list_is_a_400_envelope(string width)
    {
        using var work = new TempWorkDir();
        await using var host = await StartEnabledAsync();

        var response = await host.Client.GetAsync($"/api/media-server/artwork/{new string('b', 64)}?w={width}");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var body = await Json(response);
        body["error"]!.GetValue<string>().Should().Be("bad_request");
        body["message"]!.GetValue<string>().Should().Contain("3840");
    }

    private static async Task<MediaServerWebHost> StartEnabledAsync()
    {
        var host = await MediaServerWebHost.StartAsync(new FakeClusterRoleSource());
        var current = await Json(await host.Client.GetAsync("/api/media-server/settings"));
        var settings = current["settings"]!.AsObject();
        settings["enabled"] = true;
        var response = await host.Client.PutAsync("/api/media-server/settings",
            new StringContent(settings.ToJsonString(), System.Text.Encoding.UTF8, "application/json"));
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return host;
    }

    private static async Task<JsonObject> Json(HttpResponseMessage response)
        => JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsObject();
}
