using System.Net;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SkiaSharp;
using Snacks.MediaServer.Api;
using Snacks.MediaServer.Api.Browse;
using Snacks.MediaServer.Catalog.Artwork;
using Snacks.MediaServer.Data;
using Snacks.Tests.MediaServer.Catalog;
using Xunit;
using static Snacks.Tests.MediaServer.Browse.ResumeFrameTestData;

namespace Snacks.Tests.MediaServer.Browse;

/// <summary>
///     Player artwork URLs carry per-server tokens, not content keys: the SHA-256 of a public
///     poster is no capability, so a restricted profile cannot probe whether the server holds a title it may not see.
/// </summary>
[Collection("EnvConfigOverrides")]
public sealed class ArtworkTokenTests
{
    [Fact]
    public async Task A_restricted_profile_cannot_probe_a_hidden_titles_artwork_by_its_content_key()
    {
        await using var h = await BrowseHarness.StartAsync();
        var store  = h.Services.GetRequiredService<IArtworkStore>();
        var poster = await store.IngestFromBytesAsync(TestImages.Solid(300, 450, new SKColor(140, 20, 20)), default);
        var hidden = h.Catalog.OfType(CatalogItemType.Movie).First(m => m.Available && m.RatingRank == 17).Id;
        await using (var db = h.Db())
            await db.CatalogItems.Where(i => i.Id == hidden).ExecuteUpdateAsync(u => u.SetProperty(i => i.PosterKey, poster.Key));

        // The kid knows (or computes from the public image) the content key: that gets nothing — as for a missing image.
        (await h.GetAsync(h.Kid, $"artwork/{poster.Key}?w=92")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await h.GetAsync(h.Kid, $"artwork/{SyntheticCatalog.Key("poster", 424242)}?w=92")).StatusCode.Should().Be(HttpStatusCode.NotFound);

        // The adult may see the title: its response carries a working token URL.
        var detail = await h.JsonAsync(h.Adult, $"items/{hidden}");
        var url    = detail["artwork"]!["poster"]!.GetValue<string>();
        url.Should().StartWith(PlayerArtworkTokens.UrlPrefix).And.NotContain(poster.Key);
        var token  = url[PlayerArtworkTokens.UrlPrefix.Length..];
        (await h.GetAsync(h.Adult, $"artwork/{token}?w=92")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await h.GetAsync(h.Kid, $"items/{hidden}")).StatusCode.Should().Be(HttpStatusCode.NotFound, "and the kid never receives that token");
    }

    [Fact]
    public async Task On_the_player_route_a_larger_width_answered_while_every_render_slot_is_taken_is_cached_a_minute_only()
    {
        // A width not made yet asked for while every render slot is busy (a cold Home's burst) is answered at once with
        // the nearest larger width made. On the player route too that answer is cached a minute (its own ETag, under the URL's token),
        // never the immutable year an exact width gets.
        await using var h = await BrowseHarness.StartAsync();
        var store = (ArtworkStore)h.Services.GetRequiredService<IArtworkStore>();
        var key   = (await store.IngestFromBytesAsync(TestImages.Solid(1280, 720, SKColors.DarkSlateBlue), default)).Key;
        await Snacks.Tests.MediaServer.Playback.EngineTestSupport.WaitUntilAsync(() => store.PrerendersPending == 0 && store.PrerendersDone >= 4,
                                                                                 "Home's widths are made", TimeSpan.FromSeconds(30));
        string token;
        await using (var db = h.Db()) token = PlayerArtworkTokens.For(db).Encode(key);
        var slots = new List<SemaphoreSlim>();
        while (store.VariantSlots.Wait(0)) slots.Add(store.VariantSlots);
        HttpResponseMessage response;
        try { response = await h.GetAsync(h.Adult, $"artwork/{token}?w=185"); }
        finally { foreach (var slot in slots) slot.Release(); }
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Headers.ETag!.Tag.Should().Be($"\"{token}-342\"", "the nearest larger width made, under the URL's token");
        response.Headers.CacheControl!.Private.Should().BeTrue();
        response.Headers.CacheControl.MaxAge.Should().Be(TimeSpan.FromSeconds(60), "not the immutable year of an exact width");
        response.Headers.CacheControl.ToString().Should().NotContain("immutable");
        var exact = await h.GetAsync(h.Adult, $"artwork/{token}?w=342");
        exact.StatusCode.Should().Be(HttpStatusCode.OK);
        exact.Headers.CacheControl!.ToString().Should().Contain("immutable");
    }

    [Fact]
    public void Tokens_round_trip_are_per_server_and_the_secret_is_created_once_beside_the_database()
    {
        using var first  = new TempMediaDatabase();
        using var second = new TempMediaDatabase();
        var key = SyntheticCatalog.Key("poster", 7);

        using var a = first.CreateContext();
        using var b = second.CreateContext();
        var tokensA = PlayerArtworkTokens.For(a);
        var token   = tokensA.Encode(key);
        token.Should().MatchRegex("^[0-9a-f]{64}$").And.NotBe(key);
        tokensA.TryResolve(token, out var resolved).Should().BeTrue();
        resolved.Should().Be(key);
        tokensA.Url(key).Should().Be(PlayerArtworkTokens.UrlPrefix + token);
        tokensA.Url("not-a-key").Should().BeNull();
        tokensA.TryResolve("ZZ" + token[2..], out _).Should().BeFalse("not a token's shape");

        PlayerArtworkTokens.For(b).Encode(key).Should().NotBe(token, "another server has another secret");
        using var again = first.CreateContext();
        PlayerArtworkTokens.For(again).Encode(key).Should().Be(token, "stable for one database");

        var secret = Path.Combine(Path.GetDirectoryName(first.DatabasePath)!, PlayerArtworkTokens.FileName);
        File.Exists(secret).Should().BeTrue();
        File.ReadAllText(secret).Should().MatchRegex("^[0-9a-f]{64}$").And.NotContain(token);
        if (!OperatingSystem.IsWindows())
            File.GetUnixFileMode(secret).Should().Be(UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    [Fact]
    public async Task A_resume_frame_is_served_through_the_private_token_family_and_never_kept_by_a_cache()
    {
        await using var h = await BrowseHarness.StartAsync();
        var store   = h.Services.GetRequiredService<IArtworkStore>();
        var picture = await store.IngestFromBytesAsync(TestImages.Solid(320, 180, new SKColor(20, 120, 40)), default);
        var movie   = h.Catalog.OfType(CatalogItemType.Movie).First(m => m.Available && m.RatingRank == 0).Id;
        await h.MutateAsync(h.Adult, HttpMethod.Put, $"items/{movie}/state", new { positionSeconds = 600 });
        await using (var db = h.Db())
        {
            db.MediaAssets.Add(Frame(h.Catalog.FileOf[movie], movie, h.Adult.UserId, 600, picture.Key));
            await db.SaveChangesAsync();
        }

        var url = (await h.JsonAsync(h.Adult, $"items/{movie}"))["userState"]!["resumeFrame"]!.GetValue<string>();
        string shared;
        await using (var db = h.Db())
        {
            var tokens = PlayerArtworkTokens.For(db);
            url.Should().Be(tokens.PrivateUrl(picture.Key)).And.NotBe(tokens.Url(picture.Key));
            shared = tokens.Encode(picture.Key);
        }

        // The private URL: 200, no-store. The same picture's shared-family URL (a poster's): immutable, as before.
        var own = await h.GetAsync(h.Adult, url[PlayerArtworkTokens.UrlPrefix.Length..].Insert(0, "artwork/") + "?w=185");
        own.StatusCode.Should().Be(HttpStatusCode.OK);
        // The literal: comparing with the constant itself would pass whatever the constant said.
        own.Headers.NonValidated["Cache-Control"].ToString().Should().Be("private, no-store", "one profile's picture is never kept by a cache");
        var poster = await h.GetAsync(h.Adult, $"artwork/{shared}?w=185");
        poster.StatusCode.Should().Be(HttpStatusCode.OK);
        poster.Headers.NonValidated["Cache-Control"].ToString().Should().Be(MediaStreamController.ArtworkCacheControl);

        // A shared-family token decrypted as a private one (or the reverse) names no picture: 404, as for any guess.
        await using (var db = h.Db())
        {
            var tokens = PlayerArtworkTokens.For(db);
            tokens.TryResolvePrivate(shared, out var wrong).Should().BeTrue();
            wrong.Should().NotBe(picture.Key);
        }
        (await h.GetAsync(h.Adult, $"artwork/{SyntheticCatalog.Key("frame", 99)}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }
}
