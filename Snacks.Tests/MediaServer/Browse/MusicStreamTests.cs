using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Snacks.MediaServer.Api;
using Snacks.MediaServer.Data;
using Snacks.MediaServer.Playback.Music;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Snacks.Tests.MediaServer.Browse;

/// <summary>
///     <c>GET|HEAD /items/{id}/stream</c>: Range support, tracks only, the file always from the track's
///     own version row (never from the request), <c>409 media_unavailable</c> for a missing or vanished file, the policy.
/// </summary>
[Collection("EnvConfigOverrides")]
public sealed class MusicStreamTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("snacks-stream-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_folder, recursive: true); } catch { /* best effort */ }
    }

    private async Task<(int TrackId, byte[] Bytes, string Path)> AudioAsync(BrowseHarness h)
    {
        var track = h.Catalog.OfType(CatalogItemType.Track).First();
        var bytes = Enumerable.Range(0, 10_000).Select(i => (byte)(i * 7 % 251)).ToArray();
        var path  = Path.Combine(_folder, "01 Synthetic Song.flac");
        await File.WriteAllBytesAsync(path, bytes);
        await using var db = h.Db();
        var fileId = h.Catalog.FileOf[track.Id];
        await db.LibraryFiles.Where(f => f.Id == fileId).ExecuteUpdateAsync(s => s.SetProperty(f => f.Path, path).SetProperty(f => f.Size, bytes.Length));
        return (track.Id, bytes, path);
    }

    private static HttpRequestMessage Request(BrowseHarness.Profile profile, HttpMethod method, string path, string? range = null)
    {
        var request = new HttpRequestMessage(method, "/api/media/v1/" + path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", profile.AccessToken);
        if (range != null) request.Headers.TryAddWithoutValidation("Range", range);
        return request;
    }

    [Fact]
    public async Task A_track_streams_whole_or_by_range()
    {
        await using var h = await BrowseHarness.StartAsync();
        var (id, bytes, _) = await AudioAsync(h);
        using var client = new HttpClient { BaseAddress = h.Accounts.Host.Client.BaseAddress };

        using var whole = await client.SendAsync(Request(h.Adult, HttpMethod.Get, $"items/{id}/stream?codecs=aac,mp3,opus,flac"));
        whole.StatusCode.Should().Be(HttpStatusCode.OK);
        whole.Content.Headers.ContentType!.MediaType.Should().Be("audio/flac");
        whole.Headers.AcceptRanges.Should().Contain("bytes");
        whole.Headers.CacheControl!.NoStore.Should().BeTrue();
        (await whole.Content.ReadAsByteArrayAsync()).Should().Equal(bytes);

        using var part = await client.SendAsync(Request(h.Adult, HttpMethod.Get, $"items/{id}/stream", "bytes=100-199"));
        part.StatusCode.Should().Be(HttpStatusCode.PartialContent);
        part.Content.Headers.ContentRange!.ToString().Should().Be("bytes 100-199/10000");
        (await part.Content.ReadAsByteArrayAsync()).Should().Equal(bytes[100..200]);

        using var tail = await client.SendAsync(Request(h.Adult, HttpMethod.Get, $"items/{id}/stream", "bytes=-50"));
        tail.StatusCode.Should().Be(HttpStatusCode.PartialContent);
        (await tail.Content.ReadAsByteArrayAsync()).Should().Equal(bytes[^50..]);

        using var open = await client.SendAsync(Request(h.Adult, HttpMethod.Get, $"items/{id}/stream", "bytes=9990-"));
        (await open.Content.ReadAsByteArrayAsync()).Should().Equal(bytes[9990..]);

        using var beyond = await client.SendAsync(Request(h.Adult, HttpMethod.Get, $"items/{id}/stream", "bytes=20000-"));
        beyond.StatusCode.Should().Be(HttpStatusCode.RequestedRangeNotSatisfiable);
        beyond.Content.Headers.ContentRange!.ToString().Should().Be("bytes */10000");
        (await beyond.Content.ReadAsStringAsync()).Should().Contain("\"bad_request\"");

        using var head = await client.SendAsync(Request(h.Adult, HttpMethod.Head, $"items/{id}/stream"));
        head.StatusCode.Should().Be(HttpStatusCode.OK);
        head.Content.Headers.ContentLength.Should().Be(10_000);
        (await head.Content.ReadAsByteArrayAsync()).Should().BeEmpty();

        // Nothing in the request can name another file.
        using var sneaky = await client.SendAsync(Request(h.Adult, HttpMethod.Get, $"items/{id}/stream?path=%2Fetc%2Fpasswd&file=..%2F..%2Fsecret"));
        (await sneaky.Content.ReadAsByteArrayAsync()).Should().Equal(bytes);
    }

    [Fact]
    public async Task A_stream_is_listed_for_the_control_panel_with_how_it_was_served()
    {
        await using var h = await BrowseHarness.StartAsync();
        var (id, _, _) = await AudioAsync(h);
        using var client = new HttpClient { BaseAddress = h.Accounts.Host.Client.BaseAddress };
        using var whole = await client.SendAsync(Request(h.Adult, HttpMethod.Get, $"items/{id}/stream?codecs=aac,mp3,opus,flac"));
        whole.StatusCode.Should().Be(HttpStatusCode.OK);

        var listed = h.Services.GetRequiredService<MusicListeningTracker>().Snapshot().Should().ContainSingle().Subject;
        listed.ItemId.Should().Be(id);
        listed.Delivery.Should().Be("original");
        listed.ClientCodecs.Should().Equal("aac", "mp3", "opus", "flac");

        using var sessions = await h.Accounts.AdminAsync(HttpMethod.Get, "/api/media-server/sessions");
        sessions.StatusCode.Should().Be(HttpStatusCode.OK);
        var music = JsonNode.Parse(await sessions.Content.ReadAsStringAsync())!["music"]!.AsArray();
        music.Should().ContainSingle();
        music[0]!["itemId"]!.GetValue<int>().Should().Be(id);
        music[0]!["delivery"]!.GetValue<string>().Should().Be("original");
        await using (var db = h.Db())
            music[0]!["title"]!.GetValue<string>().Should().Be((await db.CatalogItems.SingleAsync(i => i.Id == id)).Title, "the control panel names the track");
        music[0]!["profileName"]!.GetValue<string>().Should().NotBeNullOrEmpty();
        music[0]!["deviceName"]!.GetValue<string>().Should().NotBeNullOrEmpty();
    }

    [Fact]
    public async Task A_play_s_history_row_says_how_the_track_was_served()
    {
        await using var h = await BrowseHarness.StartAsync();
        var (id, _, _) = await AudioAsync(h);
        await using (var db = h.Db())
            await db.CatalogItems.Where(i => i.Id == id).ExecuteUpdateAsync(set => set.SetProperty(i => i.DurationSeconds, 200.0));
        using var client = new HttpClient { BaseAddress = h.Accounts.Host.Client.BaseAddress };
        using var stream = await client.SendAsync(Request(h.Adult, HttpMethod.Get, $"items/{id}/stream?codecs=aac,flac"));
        stream.StatusCode.Should().Be(HttpStatusCode.OK);
        var tracker = h.Services.GetRequiredService<MusicListeningTracker>();
        var device = tracker.Snapshot().Should().ContainSingle().Subject.DeviceId;

        async Task<PlayMethod> PlayedAsync()
        {
            using var played = Request(h.Adult, HttpMethod.Post, $"items/{id}/played");
            played.Content = JsonContent.Create(new { secondsPlayed = 150 });
            (await client.SendAsync(played)).IsSuccessStatusCode.Should().BeTrue();
            await using var db = h.Db();
            return (await db.PlaybackHistory.Where(row => row.CatalogItemId == id).OrderByDescending(row => row.Id).FirstAsync()).PlayMethod;
        }

        (await PlayedAsync()).Should().Be(PlayMethod.DirectPlay, "the original file was sent");
        // The same device sent the AAC transcode instead (as /stream does for a player without FLAC).
        await using (var db = h.Db())
        {
            var file = await db.LibraryFiles.SingleAsync(f => f.Id == h.Catalog.FileOf[id]);
            tracker.Streamed(1, device, new MusicTrackNames(id, "", null, null, 200), file, MusicDelivery.Aac, ["aac"], 256_000);
        }
        (await PlayedAsync()).Should().Be(PlayMethod.Transcode);
    }

    [Fact]
    public async Task Only_visible_available_tracks_stream()
    {
        await using var h = await BrowseHarness.StartAsync();
        var (id, _, path) = await AudioAsync(h);
        using var client = new HttpClient { BaseAddress = h.Accounts.Host.Client.BaseAddress };
        async Task<(HttpStatusCode Status, string Body)> Get(BrowseHarness.Profile profile, string route)
        {
            using var response = await client.SendAsync(Request(profile, HttpMethod.Get, route));
            return (response.StatusCode, await response.Content.ReadAsStringAsync());
        }

        var movie = h.Catalog.OfType(CatalogItemType.Movie).First(m => m.Available).Id;
        (await Get(h.Adult, $"items/{movie}/stream")).Should().Match<(HttpStatusCode Status, string Body)>(r => r.Status == HttpStatusCode.BadRequest && r.Body.Contains("bad_request"));
        (await Get(h.Library, $"items/{id}/stream")).Status.Should().Be(HttpStatusCode.NotFound, "music is outside the profile's libraries");
        (await Get(h.Adult, "items/999999/stream")).Status.Should().Be(HttpStatusCode.NotFound);
        (await Get(h.Adult, $"items/{id}/stream?codecs=AAC!")).Status.Should().Be(HttpStatusCode.BadRequest);
        (await h.Accounts.SendAsync(HttpMethod.Get, $"items/{id}/stream")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        File.Delete(path);
        var vanished = await Get(h.Adult, $"items/{id}/stream");
        vanished.Status.Should().Be(HttpStatusCode.Conflict);
        vanished.Body.Should().Contain("\"media_unavailable\"");

        await using (var db = h.Db())
        {
            var fileId = h.Catalog.FileOf[id];
            await db.LibraryFiles.Where(f => f.Id == fileId).ExecuteUpdateAsync(s => s.SetProperty(f => f.MissingSince, DateTime.UtcNow));
        }
        (await Get(h.Adult, $"items/{id}/stream")).Body.Should().Contain("\"media_unavailable\"");
    }

    [Theory]
    [InlineData("", 100, true)]
    [InlineData("bytes=0-99", 100, true)]
    [InlineData("bytes=99-", 100, true)]
    [InlineData("bytes=100-", 100, false)]
    [InlineData("bytes=-0", 100, false)]
    [InlineData("bytes=-10", 0, false)]
    [InlineData("bytes=0-0,5-9", 100, true)]
    [InlineData("items=0-1", 100, true)]
    public void Only_a_single_unsatisfiable_range_is_refused(string header, long length, bool satisfiable)
        => MediaStreamController.RangeSatisfiable(header, length).Should().Be(satisfiable);

    [Theory]
    [InlineData("flac", "a.flac", "audio/flac")]
    [InlineData("mp3", "a.mp3", "audio/mpeg")]
    [InlineData("mov,mp4,m4a,3gp,3g2,mj2", "a.m4a", "audio/mp4")]
    [InlineData(null, "a.m4a", "audio/mp4")]
    [InlineData("ogg", "a.opus", "audio/ogg")]
    [InlineData("wav", "a.wav", "audio/wav")]
    [InlineData(null, "a.xyz", "application/octet-stream")]
    public void Audio_content_types_follow_the_probed_container(string? container, string path, string expected)
        => MediaStreamController.AudioContentType(container, path).Should().Be(expected);
}
