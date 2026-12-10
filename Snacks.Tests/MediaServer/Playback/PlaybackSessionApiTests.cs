using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Routing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Serilog.Events;
using Snacks.Json;
using Snacks.MediaServer.Accounts;
using Snacks.MediaServer.Api;
using Snacks.MediaServer.Api.Browse;
using Snacks.MediaServer.Api.Playback;
using Snacks.MediaServer.Data;
using Snacks.MediaServer.Events;
using Snacks.MediaServer.Library.Probing;
using Snacks.MediaServer.Playback.Extras;
using Snacks.MediaServer.Playback.Decisions;
using Snacks.MediaServer.Playback.Engine;
using Snacks.MediaServer.Playback.Ffmpeg;
using Snacks.MediaServer.Playback.Keyframes;
using Snacks.MediaServer.Playback.Planning;
using Snacks.MediaServer.Playback.Sessions;
using Snacks.MediaServer.Playback.Subtitles;
using Snacks.MediaServer.Realtime;
using Snacks.Models;
using Snacks.Services;
using Snacks.Tests.Fixtures;
using Snacks.Tests.MediaServer.Accounts;
using Snacks.Tests.MediaServer.Browse;
using Snacks.Tests.MediaServer.Catalog;
using Snacks.Tests.MediaServer.Events;
using Snacks.Tests.Pipeline;
using Xunit;

namespace Snacks.Tests.MediaServer.Playback;

/// <summary>
///     Playback sessions over the real player API on generated clips with real ffmpeg: create, the
///     session shape, master/media playlists, init and segments that decode, WebVTT, progress, PATCH, DELETE, the Direct
///     Play file, in-memory hot-path authorization (no database command per request), stream limits, expiry, revocation,
///     admin end, module off, and the transcoder's bounded wait for a session's source lease (<c>source_changed</c>).
/// </summary>
[Collection("EnvConfigOverrides")]
public sealed partial class PlaybackSessionApiTests(PlaybackTestMedia media, Xunit.Abstractions.ITestOutputHelper output) : IClassFixture<PlaybackTestMedia>
{
    [GeneratedRegex("^ps_[A-Za-z0-9]{22}$")]
    private static partial Regex SessionIdShape();

    // The shell's playlist URI grammar (SnacksPlayer electron/routes.cjs RELATIVE_URI + token segments).
    [GeneratedRegex(@"^(video/[A-Za-z0-9_-]{1,128}|audio/[0-9]{1,4})/[A-Za-z0-9_-]{1,128}/index\.m3u8$")]
    private static partial Regex ShellRenditionUri();

    private static string Base(JsonObject session) => "/api/media/v1/playback/sessions/" + session["sessionId"]!.GetValue<string>() + "/";

    /// <summary> The adult profile's stored state of an item (resume point, completion). </summary>
    private static async Task<UserItemState> AdultStateAsync(SessionHarness h, int itemId)
    {
        await using var db = h.Browse.Db();
        return await db.UserItemStates.AsNoTracking().SingleAsync(s => s.PlayerUserId == h.Browse.Adult.UserId && s.CatalogItemId == itemId);
    }

    /// <summary> The adult profile reports progress on its session (200 expected). </summary>
    private static async Task AdultReportsProgressAsync(SessionHarness h, JsonObject session, double position, string state)
        => (await h.SendAsync(h.Browse.Adult, HttpMethod.Post, Base(session) + "progress", new { positionSeconds = position, state }))
            .StatusCode.Should().Be(HttpStatusCode.OK);

    /// <summary> The adult profile ends its session, with a final position or none (204 expected). </summary>
    private static async Task AdultEndsSessionAsync(SessionHarness h, JsonObject session, double? position)
        => (await h.SendAsync(h.Browse.Adult, HttpMethod.Delete, Base(session).TrimEnd('/') + (position is { } p ? FormattableString.Invariant($"?positionSeconds={p}") : "")))
            .StatusCode.Should().Be(HttpStatusCode.NoContent);

    private static async Task<JsonObject> BodyAsync(HttpResponseMessage response) => JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsObject();

    private static List<string> Lines(string text, string prefix) => text.Split('\n').Where(l => l.StartsWith(prefix, StringComparison.Ordinal)).ToList();

    private static List<string> Uris(string playlist) => playlist.Split('\n').Where(l => l.Length > 0 && !l.StartsWith('#')).ToList();

    /// <summary> Decodes init + segments with ffprobe; the number of frames read. </summary>
    private static int DecodedFrames(string directory, string name, byte[] init, IEnumerable<byte[]> segments, string stream)
    {
        var path = Path.Combine(directory, name);
        using (var file = File.Create(path))
        {
            file.Write(init);
            foreach (var segment in segments) file.Write(segment);
        }
        var start = new ProcessStartInfo(PlaybackBinaries.FfprobePath) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var a in new[] { "-v", "error", "-select_streams", stream, "-count_frames", "-show_entries", "stream=nb_read_frames", "-of", "csv=p=0", path })
            start.ArgumentList.Add(a);
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEnd();
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        error.Trim().Should().BeEmpty("the concatenated init + segments decode cleanly");
        return int.Parse(output.Trim().Split('\n')[0], System.Globalization.CultureInfo.InvariantCulture);
    }

    private static async Task WaitForNoProcessesAsync(SessionHarness h, TimeSpan timeout)
    {
        var executor = h.Services.GetRequiredService<LocalChunkExecutor>();
        var watch = Stopwatch.StartNew();
        while (executor.RunningProcessIds.Count > 0 && watch.Elapsed < timeout) await Task.Delay(20);
        executor.RunningProcessIds.Should().BeEmpty("every playback ffmpeg is gone within {0}", timeout);
    }

    [FfmpegFact]
    public async Task A_Direct_Stream_session_serves_decodable_renditions_and_text_subtitles_then_ends_with_a_history_row()
    {
        await using var h = await SessionHarness.StartAsync();
        var movie  = h.Movie();
        var fileId = await h.UseMediaAsync(movie, media.Get("h264.mkv"));
        var session = await h.CreateAsync(h.Browse.Adult, new { itemId = movie, startPositionSeconds = 0, subtitleId = "off", profile = Profiles.MseOnly });

        // The session shape the player reads.
        var id = session["sessionId"]!.GetValue<string>();
        id.Should().MatchRegex(SessionIdShape().ToString());
        session["itemId"]!.GetValue<int>().Should().Be(movie);
        session["versionId"]!.GetValue<int>().Should().Be(fileId);
        session["method"]!.GetValue<string>().Should().Be("directStream");
        session["playbackUrl"]!.GetValue<string>().Should().Be($"/api/media/v1/playback/sessions/{id}/master.m3u8");
        session["mimeType"]!.GetValue<string>().Should().Be("application/vnd.apple.mpegurl");
        session["heartbeatSeconds"]!.GetValue<int>().Should().Be(10);
        session["transcode"]!["reason"]!.GetValue<string>().Should().Contain("container");
        session["transcode"]!["nodes"]!.AsArray().Should().BeEmpty();
        session["trickplayUrl"]!.GetValue<string>().Should().Be($"/api/media/v1/playback/sessions/{id}/trickplay.json", "a video version has seek thumbnails (no query)");
        session["variants"]!.AsArray().Select(v => v!["id"]!.GetValue<string>()).Should().Equal("orig");
        var audio = session["audioTracks"]!.AsArray();
        audio.Select(a => (a!["index"]!.GetValue<int>(), a["codec"]!.GetValue<string>(), a["selected"]!.GetValue<bool>(), a["inPlaylist"]!.GetValue<bool>()))
             .Should().Equal((1, "aac", true, true), (2, "ac3", false, true));
        audio[0]!["label"]!.GetValue<string>().Should().Be("English · Stereo");
        var subtitle = session["subtitleTracks"]!.AsArray().Single()!;
        subtitle["imageBased"]!.GetValue<bool>().Should().BeFalse();
        subtitle["selected"]!.GetValue<bool>().Should().BeFalse("subtitleId off");
        var vttUrl = subtitle["url"]!.GetValue<string>();
        vttUrl.Should().Be($"/api/media/v1/playback/sessions/{id}/subtitles/{subtitle["id"]!.GetValue<string>()}.vtt");
        session["markers"]!.AsObject().Select(p => p.Value).Should().AllSatisfy(v => v.Should().BeNull());
        (DateTime.Parse(session["expiresAt"]!.GetValue<string>()).ToUniversalTime() - h.Clock.GetUtcNow().UtcDateTime).TotalSeconds.Should().BeApproximately(60, 1);

        // Master: one Original variant with its init's CODECS, two AAC renditions; URIs fit the shell's allow-list.
        var master = await h.TextAsync(h.Browse.Adult, session["playbackUrl"]!.GetValue<string>());
        var inf = Lines(master, "#EXT-X-STREAM-INF:").Single();
        inf.Should().Contain("CODECS=\"avc1.").And.Contain("mp4a.40.2").And.Contain("RESOLUTION=640x360").And.Contain("VIDEO-RANGE=SDR").And.Contain("AUDIO=\"aud\"");
        var renditions = Lines(master, "#EXT-X-MEDIA:TYPE=AUDIO").Select(l => Regex.Match(l, "URI=\"([^\"]+)\"").Groups[1].Value).ToList();
        renditions.Should().HaveCount(2);
        Uris(master).Concat(renditions).Should().AllSatisfy(u => u.Should().MatchRegex(ShellRenditionUri().ToString()));

        var directory = media.NewDirectory("session-ds");
        var video = Uris(master).Single();
        var videoPlaylist = await h.TextAsync(h.Browse.Adult, Base(session) + video);
        videoPlaylist.Should().Contain("#EXT-X-VERSION:7").And.Contain("#EXT-X-MAP:URI=\"init.mp4\"").And.Contain("#EXT-X-ENDLIST");
        var segments = Uris(videoPlaylist);
        segments.Should().AllSatisfy(s => s.Should().MatchRegex(@"^[0-9]+\.m4s$"));
        var folder = Base(session) + video[..video.LastIndexOf('/')] + "/";
        var init = await h.BytesAsync(h.Browse.Adult, folder + "init.mp4", Retried503.Preparing);
        var first = new List<byte[]>();
        foreach (var name in segments.Take(3)) first.Add(await h.BytesAsync(h.Browse.Adult, folder + name, Retried503.Preparing));
        DecodedFrames(directory, "video.mp4", init, first, "v:0").Should().BeGreaterThan(24);
        (await h.BytesAsync(h.Browse.Adult, folder + "init/1.mp4", Retried503.None))   // segment 1 and the init are in the cache
            .Should().Equal(init, "the per-segment init is the rendition's single init");
        foreach (var rendition in renditions)
        {
            var playlist = await h.TextAsync(h.Browse.Adult, Base(session) + rendition);
            var audioFolder = Base(session) + rendition[..rendition.LastIndexOf('/')] + "/";
            var audioInit = await h.BytesAsync(h.Browse.Adult, audioFolder + "init.mp4", Retried503.Preparing);
            var audioSegments = new List<byte[]>();
            foreach (var name in Uris(playlist).Take(2)) audioSegments.Add(await h.BytesAsync(h.Browse.Adult, audioFolder + name, Retried503.Preparing));
            DecodedFrames(directory, rendition.Split('/')[1] + ".mp4", audioInit, audioSegments, "a:0").Should().BeGreaterThan(100);
        }
        var vtt = await h.SendAsync(h.Browse.Adult, HttpMethod.Get, vttUrl);
        vtt.StatusCode.Should().Be(HttpStatusCode.OK);
        vtt.Content.Headers.ContentType!.ToString().Should().StartWith("text/vtt");
        (await vtt.Content.ReadAsStringAsync()).Should().StartWith("WEBVTT").And.Contain("First cue");

        // Hot paths are authorized in memory: not one database command while the session's media is fetched. (First its seek
        // thumbnails, made in the background since session create, are done — that job's own bookkeeping is not a hot path.)
        (await h.SendAsync(h.Browse.Adult, HttpMethod.Get, Base(session) + "trickplay.json")).StatusCode.Should().Be(HttpStatusCode.OK);
        h.Commands.Reset();
        await h.TextAsync(h.Browse.Adult, session["playbackUrl"]!.GetValue<string>());
        await h.TextAsync(h.Browse.Adult, Base(session) + video);
        await h.BytesAsync(h.Browse.Adult, folder + "init.mp4", Retried503.Preparing);
        foreach (var name in segments.Take(4)) await h.BytesAsync(h.Browse.Adult, folder + name, Retried503.Preparing);
        await h.TextAsync(h.Browse.Adult, Base(session) + renditions[1]);
        await h.TextAsync(h.Browse.Adult, vttUrl);
        h.Commands.Count.Should().Be(0, "playlists, init, segments and WebVTT read only the in-memory session: {0}", string.Join(" | ", h.Commands.Commands));

        // Someone else's session is 404 (never 403); no token is 401; malformed ids, unknown keys and segment numbers are 404.
        foreach (var url in new[] { session["playbackUrl"]!.GetValue<string>(), folder + segments[0], vttUrl })
            (await h.SendAsync(h.Browse.Kid, HttpMethod.Get, url)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await h.SendAsync(h.Browse.Kid, HttpMethod.Post, Base(session) + "progress", new { positionSeconds = 1 })).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await h.SendAsync(h.Browse.Kid, HttpMethod.Delete, Base(session).TrimEnd('/'))).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await h.SendAsync(null, HttpMethod.Get, session["playbackUrl"]!.GetValue<string>())).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await h.SendAsync(h.Browse.Adult, HttpMethod.Get, "playback/sessions/ps_short/master.m3u8")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await h.SendAsync(h.Browse.Adult, HttpMethod.Get, folder.Replace(video.Split('/')[2], "AAAAAAAAAAAAAAAAAAAAAA") + "0.m4s")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await h.SendAsync(h.Browse.Adult, HttpMethod.Get, folder + "999.m4s")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await h.SendAsync(h.Browse.Adult, HttpMethod.Get, folder + "x1.m4s")).StatusCode.Should().Be(HttpStatusCode.NotFound);

        // Progress renews the lease and saves the resume point with the version actually played.
        h.Clock.Advance(TimeSpan.FromSeconds(30));
        var progress = await h.SendAsync(h.Browse.Adult, HttpMethod.Post, Base(session) + "progress", new { positionSeconds = 12.5, state = "playing", variantId = "orig" });
        progress.StatusCode.Should().Be(HttpStatusCode.OK);
        var expires = JsonNode.Parse(await progress.Content.ReadAsStringAsync())!["expiresAt"]!.GetValue<string>();
        (DateTime.Parse(expires).ToUniversalTime() - h.Clock.GetUtcNow().UtcDateTime).TotalSeconds.Should().BeApproximately(60, 1);
        (await h.SendAsync(h.Browse.Adult, HttpMethod.Post, Base(session) + "progress", new { state = "playing" })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await h.SendAsync(h.Browse.Adult, HttpMethod.Post, Base(session) + "progress", new { positionSeconds = 1, state = "dancing" })).StatusCode.Should().Be(HttpStatusCode.BadRequest);

        var mine = JsonNode.Parse(await h.TextAsync(h.Browse.Adult, "me/sessions"))!["items"]!.AsArray().Single()!;
        mine["sessionId"]!.GetValue<string>().Should().Be(id);
        mine["deviceName"]!.GetValue<string>().Should().Be("Test device");
        mine["item"]!["id"]!.GetValue<int>().Should().Be(movie);
        mine["method"]!.GetValue<string>().Should().Be("directStream");
        JsonNode.Parse(await h.TextAsync(h.Browse.Kid, "me/sessions"))!["items"]!.AsArray().Should().BeEmpty();

        // DELETE saves the final position, ends the session (410 afterwards) and leaves one history row.
        (await h.SendAsync(h.Browse.Adult, HttpMethod.Delete, Base(session).TrimEnd('/') + "?positionSeconds=14.25")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        var gone = await h.SendAsync(h.Browse.Adult, HttpMethod.Get, session["playbackUrl"]!.GetValue<string>());
        gone.StatusCode.Should().Be(HttpStatusCode.Gone);
        (await gone.Content.ReadAsStringAsync()).Should().Contain("\"session_expired\"");
        (await h.SendAsync(h.Browse.Kid, HttpMethod.Get, session["playbackUrl"]!.GetValue<string>())).StatusCode.Should().Be(HttpStatusCode.NotFound, "an ended session is still someone else's");
        await WaitForNoProcessesAsync(h, TimeSpan.FromSeconds(5));
        h.Services.GetRequiredService<PlaybackLeaseRegistry>().IsLeased(media.Get("h264.mkv")).Should().BeFalse();

        await using var db = h.Browse.Db();
        var history = await db.PlaybackHistory.AsNoTracking().Where(r => r.PlayerUserId == h.Browse.Adult.UserId).ToListAsync();
        history.Should().ContainSingle();
        history[0].PlayMethod.Should().Be(PlayMethod.DirectStream);
        history[0].LibraryFileId.Should().Be(fileId);
        // Stored = session time − container start: 0 from FFmpeg 8.1's ffprobe, ≈ −0.021 s (the AAC track's encoder delay) from
        // 7.1's, the Docker image's (Linux CI parity).
        var stored = 14.25 - PlaybackTestMedia.ProbeContainerStart(media.Get("h264.mkv"));
        history[0].EndPosition.Should().BeApproximately(stored, 0.0005);
        history[0].EndedAt.Should().NotBeNull();
        var state = await db.UserItemStates.AsNoTracking().SingleAsync(s => s.PlayerUserId == h.Browse.Adult.UserId && s.CatalogItemId == movie);
        state.PositionSeconds.Should().BeApproximately(stored, 0.0005);
        state.LastFileId.Should().Be(fileId);
    }

    [FfmpegFact]
    public async Task Direct_Play_serves_the_file_with_ranges_and_a_PATCH_to_an_audio_track_it_cannot_play_switches_to_Direct_Stream()
    {
        // The replaced Direct Play URL's grace runs on the session clock, which this test moves by hand — "answers before the
        // grace ends, 404 after" holds at any load (by the wall clock it would not).
        var clock = new TimerClock();
        var grace = TimeSpan.FromSeconds(20);
        await using var h = await SessionHarness.StartAsync(new PlaybackSessionOptions { SweepInterval = TimeSpan.FromHours(1), ReplacedRenditionGrace = grace },
                                                            s => s.AddSingleton<TimeProvider>(clock));
        var movie = h.Movie();
        // An XSUB track: image-based and not burnable (PGS, VobSub and DVB are).
        var image = new StoredSubtitleStream { Id = "e9", Source = "embedded", Index = 9, Codec = "xsub", Language = "eng", ImageBased = true };
        await h.UseMediaAsync(movie, media.Get("h264.mkv"), file =>
            file.SubtitleStreamsJson = StoredJson.SerializeList(StoredJson.DeserializeList<StoredSubtitleStream>(file.SubtitleStreamsJson).Append(image).ToList()));
        var session = await h.CreateAsync(h.Browse.Adult, new { itemId = movie, startPositionSeconds = 2, subtitleId = "off", profile = Profiles.Electron });
        var id = session["sessionId"]!.GetValue<string>();
        session["method"]!.GetValue<string>().Should().Be("directPlay", "MKV with an AAC default track direct-plays through <video src>");
        session["playbackUrl"]!.GetValue<string>().Should().EndWith("/file");
        session["mimeType"]!.GetValue<string>().Should().Be("video/x-matroska");
        session["transcode"].Should().BeNull();
        session["variants"]!.AsArray().Single()!["id"]!.GetValue<string>().Should().Be("orig");
        var spanish = session["audioTracks"]!.AsArray().Single(a => a!["codec"]!.GetValue<string>() == "ac3")!;
        spanish["inPlaylist"]!.GetValue<bool>().Should().BeFalse("AC-3 never direct-plays: switching to it needs a PATCH");
        var pgs = session["subtitleTracks"]!.AsArray().Single(t => t!["id"]!.GetValue<string>() == "e9")!;
        pgs["imageBased"]!.GetValue<bool>().Should().BeTrue();
        pgs["url"].Should().BeNull();

        var bytes = await File.ReadAllBytesAsync(media.Get("h264.mkv"));
        var range = await h.SendAsync(h.Browse.Adult, HttpMethod.Get, session["playbackUrl"]!.GetValue<string>(), range: "bytes=100-1123");
        range.StatusCode.Should().Be(HttpStatusCode.PartialContent);
        (await range.Content.ReadAsByteArrayAsync()).Should().Equal(bytes[100..1124]);
        var head = await h.SendAsync(h.Browse.Adult, HttpMethod.Head, session["playbackUrl"]!.GetValue<string>());
        head.Content.Headers.ContentLength.Should().Be(bytes.Length);
        (await h.SendAsync(h.Browse.Adult, HttpMethod.Get, Base(session) + "master.m3u8")).StatusCode.Should().Be(HttpStatusCode.NotFound);

        // An XSUB track cannot be burned in → 422 subtitle_burnin_unavailable, the session unchanged; a text
        // track is selected in place (no reload).
        var refused = await h.SendAsync(h.Browse.Adult, HttpMethod.Patch, Base(session).TrimEnd('/'), new { subtitleId = "e9", positionSeconds = 3 });
        refused.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        JsonNode.Parse(await refused.Content.ReadAsStringAsync())!["error"]!.GetValue<string>().Should().Be("subtitle_burnin_unavailable");
        var text = JsonNode.Parse(await (await h.SendAsync(h.Browse.Adult, HttpMethod.Patch, Base(session).TrimEnd('/'), new { subtitleId = "e3", positionSeconds = 3 })).Content.ReadAsStringAsync())!;
        text["playbackUrl"]!.GetValue<string>().Should().EndWith("/file");
        text["subtitleTracks"]!.AsArray().Where(t => t!["selected"]!.GetValue<bool>()).Select(t => t!["id"]!.GetValue<string>()).Should().Equal("e3");

        // The Spanish AC-3 track: Direct Stream with AAC renditions, same session id, starting at the PATCH position.
        var live = h.Sessions.All().Single(s => s.Id == id);
        var timers = clock.Waiting(grace);
        var patched = JsonNode.Parse(await (await h.SendAsync(h.Browse.Adult, HttpMethod.Patch, Base(session).TrimEnd('/'),
            new { audioIndex = spanish["index"]!.GetValue<int>(), positionSeconds = 10.5 })).Content.ReadAsStringAsync())!.AsObject();
        patched["sessionId"]!.GetValue<string>().Should().Be(id);
        patched["method"]!.GetValue<string>().Should().Be("directStream");
        patched["playbackUrl"]!.GetValue<string>().Should().EndWith("/master.m3u8");
        patched["startPositionSeconds"]!.GetValue<double>().Should().Be(10.5);
        patched["audioTracks"]!.AsArray().Where(a => a!["selected"]!.GetValue<bool>()).Select(a => a!["codec"]!.GetValue<string>()).Should().Equal("ac3");
        var master = await h.TextAsync(h.Browse.Adult, patched["playbackUrl"]!.GetValue<string>());
        Lines(master, "#EXT-X-MEDIA:TYPE=AUDIO").Single(l => l.Contains("DEFAULT=YES")).Should().Contain("LANGUAGE=\"spa\"");
        // The replaced Direct Play file keeps answering through its grace, then the session plays only HLS.
        (await h.SendAsync(h.Browse.Adult, HttpMethod.Get, session["playbackUrl"]!.GetValue<string>(), range: "bytes=0-9")).StatusCode.Should().Be(HttpStatusCode.PartialContent);
        h.Sessions.RetiredOf(live).Should().ContainSingle("the replaced playback waits out its grace");
        await EngineTestSupport.WaitUntilAsync(() => clock.Waiting(grace) > timers, "the replaced playback's grace timer started");
        clock.Advance(grace - TimeSpan.FromSeconds(1));
        (await h.SendAsync(h.Browse.Adult, HttpMethod.Get, session["playbackUrl"]!.GetValue<string>(), range: "bytes=0-9")).StatusCode.Should().Be(HttpStatusCode.PartialContent,
            "a second before its grace ends");
        clock.Advance(TimeSpan.FromSeconds(1));
        await EngineTestSupport.WaitUntilAsync(() => h.Sessions.RetiredOf(live).Count == 0, "the grace ended and the replaced playback was closed", TimeSpan.FromSeconds(10));
        (await h.SendAsync(h.Browse.Adult, HttpMethod.Get, session["playbackUrl"]!.GetValue<string>(), range: "bytes=0-9")).StatusCode.Should().Be(HttpStatusCode.NotFound);

        (await h.SendAsync(h.Browse.Adult, HttpMethod.Delete, Base(session).TrimEnd('/'))).StatusCode.Should().Be(HttpStatusCode.NoContent);
        await WaitForNoProcessesAsync(h, TimeSpan.FromSeconds(5));
    }

    [FfmpegFact]
    public async Task The_preferred_audio_language_is_the_selected_track_when_the_create_names_none_played_directly_where_the_device_switches_tracks_else_the_default_rendition()
    {
        await using var h = await SessionHarness.StartAsync();
        var movie = h.Movie();
        await h.UseMediaAsync(movie, media.Get("h264.mkv")); // English AAC (the file's default), then Spanish AC-3
        (await h.SendAsync(h.Browse.Adult, HttpMethod.Put, "me/preferences", new { audioLanguage = "spa" })).StatusCode.Should().Be(HttpStatusCode.OK);
        static List<string?> Selected(JsonObject session)
            => session["audioTracks"]!.AsArray().Where(a => a!["selected"]!.GetValue<bool>()).Select(a => a!["language"]?.GetValue<string>()).ToList();

        // The TV (its own AC-3 decoder, any track of a file): the file itself, with the Spanish track named for the player to
        // switch to — the file's own default is English.
        var tv = await h.CreateAsync(h.Browse.Adult, new { itemId = movie, subtitleId = "off", profile = Profiles.Tv });
        tv["method"]!.GetValue<string>().Should().Be("directPlay", "the TV plays the Spanish AC-3 track of the file itself");
        Selected(tv).Should().Equal("spa");
        (await h.SendAsync(h.Browse.Adult, HttpMethod.Delete, Base(tv).TrimEnd('/'))).StatusCode.Should().Be(HttpStatusCode.NoContent);

        // The desktop (AC-3 never direct-plays in Chromium): HLS whose default audio rendition is the Spanish one.
        var desktop = await h.CreateAsync(h.Browse.Adult, new { itemId = movie, subtitleId = "off", profile = Profiles.Electron });
        desktop["method"]!.GetValue<string>().Should().Be("directStream");
        Selected(desktop).Should().Equal("spa");
        var master = await h.TextAsync(h.Browse.Adult, desktop["playbackUrl"]!.GetValue<string>());
        Lines(master, "#EXT-X-MEDIA:TYPE=AUDIO").Single(l => l.Contains("DEFAULT=YES")).Should().Contain("LANGUAGE=\"spa\"");
        (await h.SendAsync(h.Browse.Adult, HttpMethod.Delete, Base(desktop).TrimEnd('/'))).StatusCode.Should().Be(HttpStatusCode.NoContent);
        await WaitForNoProcessesAsync(h, TimeSpan.FromSeconds(5));
    }

    [FfmpegFact]
    public async Task A_transcode_only_session_serves_its_rung_from_the_start_and_after_a_far_seek_and_stops_ffmpeg_at_the_end()
    {
        await using var h = await SessionHarness.StartAsync();
        var movie = h.Movie();
        await h.UseMediaAsync(movie, media.Get("engine.mkv"));
        var session = await h.CreateAsync(h.Browse.Adult, new { itemId = movie, startPositionSeconds = 0, profile = Profiles.TranscodeOnly });
        session["method"]!.GetValue<string>().Should().Be("transcode");
        var rung = session["variants"]!.AsArray().Single()!;
        rung["id"]!.GetValue<string>().Should().Be("180");
        rung["codec"]!.GetValue<string>().Should().Be("h264");

        var master = await h.TextAsync(h.Browse.Adult, session["playbackUrl"]!.GetValue<string>());
        Lines(master, "#EXT-X-STREAM-INF:").Single().Should().Contain("CODECS=\"avc1.6400").And.Contain("RESOLUTION=320x180");
        var video = Uris(master).Single();
        var playlist = await h.TextAsync(h.Browse.Adult, Base(session) + video);
        var segments = Uris(playlist);
        var durations = Regex.Matches(playlist, @"#EXTINF:([0-9.]+),").Select(m => double.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture)).ToList();
        durations.Should().AllSatisfy(d => d.Should().BeLessThanOrEqualTo(4.0 + 1e-6), "transcode-only sessions use the two-level plan (≤ 4 s pieces)");
        var folder = Base(session) + video[..video.LastIndexOf('/')] + "/";
        var directory = media.NewDirectory("session-tc");
        var init = await h.BytesAsync(h.Browse.Adult, folder + "init.mp4", Retried503.Preparing);
        var watch = Stopwatch.StartNew();
        var zero = await h.BytesAsync(h.Browse.Adult, folder + segments[0], Retried503.Preparing);
        watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(15));
        DecodedFrames(directory, "first.mp4", init, [zero], "v:0").Should().BeGreaterThan(10);

        // A far seek: progress reports the new playhead, the segment there is produced on demand.
        var far = segments.Count * 3 / 4;
        (await h.SendAsync(h.Browse.Adult, HttpMethod.Post, Base(session) + "progress", new { positionSeconds = durations.Take(far).Sum() + 0.1, state = "buffering" }))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        var later = await h.BytesAsync(h.Browse.Adult, folder + segments[far], Retried503.Preparing);
        DecodedFrames(directory, "far.mp4", init, [later], "v:0").Should().BeGreaterThan(10);

        (await h.SendAsync(h.Browse.Adult, HttpMethod.Delete, Base(session).TrimEnd('/'))).StatusCode.Should().Be(HttpStatusCode.NoContent);
        await WaitForNoProcessesAsync(h, TimeSpan.FromSeconds(5));
        (await h.Browse.Db().PlaybackHistory.AsNoTracking().SingleAsync()).PlayMethod.Should().Be(PlayMethod.Transcode);
    }

    [FfmpegFact]
    public async Task Create_resumes_validates_and_reports_unplayable_versions_and_the_next_episode()
    {
        await using var h = await SessionHarness.StartAsync();
        var movie = h.Movie();
        await h.UseMediaAsync(movie, media.Get("h264-offset.mp4"));

        // Resume per user state (startPositionSeconds null); a completed title starts at 0.
        (await h.SendAsync(h.Browse.Adult, HttpMethod.Put, $"items/{movie}/state", new { positionSeconds = 7.5 })).StatusCode.Should().Be(HttpStatusCode.OK);
        var resumed = await h.CreateAsync(h.Browse.Adult, new { itemId = movie, profile = Profiles.Electron });
        // Stored positions count from the container start: 7.5 s into this file is t = 1.4 + 7.5.
        resumed["startPositionSeconds"]!.GetValue<double>().Should().BeApproximately(7.5 + 1.4, 0.05);
        resumed["method"]!.GetValue<string>().Should().Be("directPlay");
        resumed["durationSeconds"]!.GetValue<double>().Should().BeInRange(12.9, 13.6, "the playback timeline ends at start_time (1.4 s) + duration");
        await h.SendAsync(h.Browse.Adult, HttpMethod.Delete, Base(resumed).TrimEnd('/'));
        (await h.SendAsync(h.Browse.Adult, HttpMethod.Post, $"items/{movie}/watched")).StatusCode.Should().Be(HttpStatusCode.OK);
        var restarted = await h.CreateAsync(h.Browse.Adult, new { itemId = movie, profile = Profiles.Electron });
        restarted["startPositionSeconds"]!.GetValue<double>().Should().Be(0);
        await h.SendAsync(h.Browse.Adult, HttpMethod.Delete, Base(restarted).TrimEnd('/'));

        // Validation and errors.
        async Task<(HttpStatusCode Status, string Code)> Create(object body)
        {
            var response = await h.SendAsync(h.Browse.Adult, HttpMethod.Post, "playback/sessions", body);
            var json = JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
            return (response.StatusCode, json["error"]?.GetValue<string>() ?? "");
        }
        (await Create(new { itemId = movie })).Should().Be((HttpStatusCode.BadRequest, "bad_request"), "profile is required");
        (await Create(new { itemId = movie, quality = "4k", profile = Profiles.Electron })).Should().Be((HttpStatusCode.BadRequest, "bad_request"));
        (await Create(new { itemId = movie, profile = new { maxWidth = 5 } })).Should().Be((HttpStatusCode.BadRequest, "bad_request"));
        (await Create(new { itemId = 999_999, profile = Profiles.Electron })).Should().Be((HttpStatusCode.NotFound, "not_found"));
        (await Create(new { itemId = movie, versionId = 999_999, profile = Profiles.Electron })).Should().Be((HttpStatusCode.NotFound, "not_found"));
        var track = h.Browse.Catalog.OfType(CatalogItemType.Track).First().Id;
        (await Create(new { itemId = track, profile = Profiles.Electron })).Should().Be((HttpStatusCode.BadRequest, "bad_request"), "tracks stream from /items/{id}/stream");
        var kidsOnly = h.Browse.Catalog.OfType(CatalogItemType.Movie).First(m => m.Available && m.RatingRank == 17).Id;
        var forKid = await h.SendAsync(h.Browse.Kid, HttpMethod.Post, "playback/sessions", new { itemId = kidsOnly, profile = Profiles.Electron });
        forKid.StatusCode.Should().Be(HttpStatusCode.NotFound, "restricted titles are reported as missing");

        // HDR10 on an SDR display: tone-mapped when this ffmpeg has zscale, else its HDR picture is copied as it is.
        var hdr = h.Movie(1);
        await h.UseMediaAsync(hdr, media.Get("hevc-hdr.mkv"));
        var answer = await h.SendAsync(h.Browse.Adult, HttpMethod.Post, "playback/sessions", new { itemId = hdr, profile = Profiles.MseOnly });
        var body = JsonNode.Parse(await answer.Content.ReadAsStringAsync())!;
        // Any validated tone mapper (zscale in the bundled build, VideoToolbox's scale_vt on macOS) transcodes it.
        if (PlaybackTestMedia.HasFilter("zscale") || (OperatingSystem.IsMacOS() && PlaybackTestMedia.HasFilter("scale_vt")))
        {
            answer.StatusCode.Should().Be(HttpStatusCode.OK);
            body["method"]!.GetValue<string>().Should().Be("transcode");
            await h.SendAsync(h.Browse.Adult, HttpMethod.Delete, Base(body.AsObject()).TrimEnd('/'));
        }
        else
        {
            answer.StatusCode.Should().Be(HttpStatusCode.OK, "never refused while the picture itself can be sent");
            body["transcode"]!["reason"]!.GetValue<string>().Should().StartWith(PlaybackDecider.FallbackReason);
            await h.SendAsync(h.Browse.Adult, HttpMethod.Delete, Base(body.AsObject()).TrimEnd('/'));
        }

        // An episode's next is the following episode of its show.
        var show = h.Browse.Catalog.OfType(CatalogItemType.Show).First(s => s.RatingRank == 0);
        var episodes = h.Browse.Catalog.OfType(CatalogItemType.Episode).Where(e => e.GrandparentId == show.Id).ToList();
        await h.UseMediaAsync(episodes[0].Id, media.Get("h264-offset.mp4"));
        var episode = await h.CreateAsync(h.Browse.Adult, new { itemId = episodes[0].Id, profile = Profiles.Electron });
        episode["next"]!["id"]!.GetValue<int>().Should().Be(episodes[1].Id);
        await h.SendAsync(h.Browse.Adult, HttpMethod.Delete, Base(episode).TrimEnd('/'));
    }

    [FfmpegFact]
    public async Task The_stream_limit_counts_live_sessions_and_answers_429_with_the_active_sessions()
    {
        await using var h = await SessionHarness.StartAsync();
        var settings = AccountsHarness.JsonAsync(await h.Browse.Accounts.Client.GetAsync("/api/media-server/settings"));
        var current = (await settings)["settings"]!.AsObject();
        current["maxSessionsPerAccount"] = 2;
        (await h.Browse.Accounts.Client.PutAsync("/api/media-server/settings", new StringContent(current.ToJsonString(), System.Text.Encoding.UTF8, "application/json")))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        var movie = h.Movie();
        await h.UseMediaAsync(movie, media.Get("h264-offset.mp4"));

        var one = await h.CreateAsync(h.Browse.Adult, new { itemId = movie, profile = Profiles.Electron });
        var two = await h.CreateAsync(h.Browse.Adult, new { itemId = movie, profile = Profiles.Electron });
        var third = await h.CreateAsync(h.Browse.Adult, new { itemId = movie, profile = Profiles.Electron }, (HttpStatusCode)429);
        third["error"]!.GetValue<string>().Should().Be("stream_limit");
        var active = third["activeSessions"]!.AsArray();
        active.Select(a => a!["sessionId"]!.GetValue<string>()).Should().BeEquivalentTo(one["sessionId"]!.GetValue<string>(), two["sessionId"]!.GetValue<string>());
        active.Should().AllSatisfy(a =>
        {
            a!["deviceName"]!.GetValue<string>().Should().Be("Test device");
            a["item"]!["id"]!.GetValue<int>().Should().Be(movie);
        });
        (await h.CreateAsync(h.Browse.Kid, new { itemId = movie, profile = Profiles.Electron }))["sessionId"].Should().NotBeNull("another profile has its own limit");

        (await h.SendAsync(h.Browse.Adult, HttpMethod.Delete, Base(one).TrimEnd('/'))).StatusCode.Should().Be(HttpStatusCode.NoContent);
        await h.CreateAsync(h.Browse.Adult, new { itemId = movie, profile = Profiles.Electron });
    }

    [FfmpegFact]
    public async Task Expiry_admin_end_profile_end_and_revocation_publish_session_ended_and_stop_ffmpeg()
    {
        await using var h = await SessionHarness.StartAsync();
        var movie = h.Movie();
        await h.UseMediaAsync(movie, media.Get("engine.mkv"));
        await using var events = await EventStreamClient.OpenAsync(h.Browse.Accounts.Host.Client.BaseAddress!, h.Browse.Adult.AccessToken);
        async Task<string?> EndedReason(string id)
            => (await events.NextAsync(f => f.Event == "session.ended" && f.Json!["sessionId"]!.GetValue<string>() == id, TimeSpan.FromSeconds(10)))?.Json!["reason"]!.GetValue<string>();

        // Expiry: no progress for 60 s (lease); progress renews it.
        var expiring = await h.CreateAsync(h.Browse.Adult, new { itemId = movie, profile = Profiles.MseOnly });
        await h.TextAsync(h.Browse.Adult, expiring["playbackUrl"]!.GetValue<string>());
        h.Clock.Advance(TimeSpan.FromSeconds(50));
        await h.SendAsync(h.Browse.Adult, HttpMethod.Post, Base(expiring) + "progress", new { positionSeconds = 1, state = "paused" });
        h.Clock.Advance(TimeSpan.FromSeconds(50));
        (await h.Sessions.SweepAsync()).Should().Be(0, "progress renewed the lease");
        h.Clock.Advance(TimeSpan.FromSeconds(11));
        (await h.Sessions.SweepAsync()).Should().Be(1);
        (await EndedReason(expiring["sessionId"]!.GetValue<string>())).Should().Be("expired");
        (await h.SendAsync(h.Browse.Adult, HttpMethod.Post, Base(expiring) + "progress", new { positionSeconds = 1 })).StatusCode.Should().Be(HttpStatusCode.Gone);
        await WaitForNoProcessesAsync(h, TimeSpan.FromSeconds(5));

        // Admin end and the profile's own "stop on that device".
        var byAdmin = await h.CreateAsync(h.Browse.Adult, new { itemId = movie, profile = Profiles.MseOnly });
        var list = await AccountsHarness.JsonAsync(await h.Browse.Accounts.Client.GetAsync("/api/media-server/sessions"));
        list["items"]!.AsArray().Single()!["sessionId"]!.GetValue<string>().Should().Be(byAdmin["sessionId"]!.GetValue<string>());
        (await h.Browse.Accounts.AdminAsync(HttpMethod.Delete, "/api/media-server/sessions/" + byAdmin["sessionId"]!.GetValue<string>())).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await EndedReason(byAdmin["sessionId"]!.GetValue<string>())).Should().Be("admin");
        (await h.Browse.Accounts.AdminAsync(HttpMethod.Delete, "/api/media-server/sessions/ps_0000000000000000000000")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        var byProfile = await h.CreateAsync(h.Browse.Adult, new { itemId = movie, profile = Profiles.MseOnly });
        (await h.SendAsync(h.Browse.Kid, HttpMethod.Delete, "me/sessions/" + byProfile["sessionId"]!.GetValue<string>())).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await h.SendAsync(h.Browse.Adult, HttpMethod.Delete, "me/sessions/" + byProfile["sessionId"]!.GetValue<string>())).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await EndedReason(byProfile["sessionId"]!.GetValue<string>())).Should().Be("revoked");

        // Revocation (sign out everywhere): session.ended {revoked} reaches the stream before its auth.revoked.
        var revoked = await h.CreateAsync(h.Browse.Adult, new { itemId = movie, profile = Profiles.MseOnly });
        await h.TextAsync(h.Browse.Adult, revoked["playbackUrl"]!.GetValue<string>());
        (await h.Browse.Accounts.AdminAsync(HttpMethod.Post, $"/api/media-server/players/{h.Browse.Adult.UserId}/sign-out")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await EndedReason(revoked["sessionId"]!.GetValue<string>())).Should().Be("revoked");
        (await events.NextAsync(f => f.Event == "auth.revoked", TimeSpan.FromSeconds(10))).Should().NotBeNull();
        var names = events.All.Where(f => f.Event != null).Select(f => f.Event).ToList();
        names.LastIndexOf("session.ended").Should().BeLessThan(names.IndexOf("auth.revoked"));
        await WaitForNoProcessesAsync(h, TimeSpan.FromSeconds(5));
        h.Sessions.Count.Should().Be(0);
    }

    [FfmpegFact]
    public async Task Turning_the_media_server_off_ends_every_session_and_stops_every_playback_ffmpeg()
    {
        await using var h = await SessionHarness.StartAsync();
        var movie = h.Movie();
        await h.UseMediaAsync(movie, media.Get("engine.mkv"));
        var transcode = await h.CreateAsync(h.Browse.Adult, new { itemId = movie, profile = Profiles.TranscodeOnly });
        var copy = await h.CreateAsync(h.Browse.Adult, new { itemId = movie, profile = Profiles.MseOnly });
        await h.TextAsync(h.Browse.Adult, copy["playbackUrl"]!.GetValue<string>());
        h.Sessions.Count.Should().Be(2);

        await h.Browse.Accounts.SetEnabledAsync(false);
        await WaitForNoProcessesAsync(h, TimeSpan.FromSeconds(5));
        var watch = Stopwatch.StartNew();
        while (h.Sessions.Count > 0 && watch.Elapsed < TimeSpan.FromSeconds(5)) await Task.Delay(20);
        h.Sessions.Count.Should().Be(0);
        h.Services.GetRequiredService<PlaybackLeaseRegistry>().LeasedPaths.Should().Be(0);
        var off = await h.SendAsync(h.Browse.Adult, HttpMethod.Get, transcode["playbackUrl"]!.GetValue<string>());
        off.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await off.Content.ReadAsStringAsync()).Should().Contain("\"server_disabled\"");
    }

    [FfmpegFact]
    public async Task A_replace_waits_for_the_sessions_lease_then_proceeds_and_the_session_ends_with_source_changed()
    {
        await using var h = await SessionHarness.StartAsync();
        var settings = (await AccountsHarness.JsonAsync(await h.Browse.Accounts.Client.GetAsync("/api/media-server/settings")))["settings"]!.AsObject();
        settings["playbackLeaseWaitSeconds"] = 1;
        (await h.Browse.Accounts.Client.PutAsync("/api/media-server/settings", new StringContent(settings.ToJsonString(), System.Text.Encoding.UTF8, "application/json")))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        var work = Environment.GetEnvironmentVariable("SNACKS_WORK_DIR")!;
        var folder = Directory.CreateDirectory(Path.Combine(work, "uploads", "Movies", "Leased Film (2005)")).FullName;
        var staging = Directory.CreateDirectory(Path.Combine(work, "encode")).FullName;
        var source = Path.Combine(folder, "Leased Film (2005).mkv");
        File.Copy(media.Get("h264.mkv"), source);
        var movie = h.Movie();
        await h.UseMediaAsync(movie, source);
        var leases = h.Services.GetRequiredService<Snacks.Services.IPlaybackLeaseRegistry>();
        leases.Should().BeOfType<PlaybackLeaseRegistry>("the media server replaces the transcoder's no-op registry");
        using var db = new InMemoryDb();
        // The replace's waits are measured where they happen — the lease registry — not as the wall time of the whole replace (file
        // moves, the work-item log, the repository), which under load alone can take over a second.
        var recorded = new RecordingLeases(leases);

        async Task<(TimeSpan Elapsed, WorkItem Item)> ReplaceAsync(string path)
        {
            var output = Path.Combine(staging, Path.GetFileNameWithoutExtension(path) + " [snacks].mkv");
            File.WriteAllText(output, "encoded");
            var item = new WorkItem { FileName = Path.GetFileName(path), Path = path, Size = new FileInfo(path).Length, Kind = MediaKind.Video, Status = WorkItemStatus.Processing };
            using var service = new TranscodingService(new FileService(), new FfprobeService(), new NullHubContext(), db.CreateRepository(), playbackLeases: recorded);
            var watch = Stopwatch.StartNew();
            // The output is a stand-in text file ("encoded") and this test is about the lease wait, not
            // output validation: the duration check would rightly refuse it, so it is turned off here.
            await service.HandleRemoteCompletion(item, output, new EncoderOptions { DeleteOriginalFile = true, CheckOutputDuration = false });
            return (watch.Elapsed, item);
        }

        // Module on, nobody plays the file: no wait at all.
        var other = Path.Combine(folder, "Unplayed (2005).mkv");
        File.WriteAllBytes(other, new byte[64]);
        (await ReplaceAsync(other)).Item.Status.Should().Be(WorkItemStatus.Completed);
        recorded.Waits.Should().BeEmpty("nobody plays the file: the replace never waits for a playback lease");

        // A session leases its source: the replace waits for the bound (1 s), proceeds, and the session ends with source_changed.
        await using var events = await EventStreamClient.OpenAsync(h.Browse.Accounts.Host.Client.BaseAddress!, h.Browse.Adult.AccessToken);
        var session = await h.CreateAsync(h.Browse.Adult, new { itemId = movie, profile = Profiles.MseOnly });
        await h.TextAsync(h.Browse.Adult, session["playbackUrl"]!.GetValue<string>());
        leases.IsLeased(source).Should().BeTrue();
        leases.IsLeased(source.ToUpperInvariant()).Should().Be(OperatingSystem.IsMacOS() || OperatingSystem.IsWindows(), "paths compare like the file system does");
        var (elapsed, replaced) = await ReplaceAsync(source);
        var bounded = recorded.Waits.Should().ContainSingle("the replace waited once, for the session's lease").Subject;
        bounded.Released.Should().BeFalse("the session still read the file when the bound passed");
        bounded.Duration.Should().BeGreaterThanOrEqualTo(TimeSpan.FromMilliseconds(950)).And.BeLessThan(TimeSpan.FromSeconds(5), "it waited for the bound (1 s), not longer");
        elapsed.Should().BeGreaterThanOrEqualTo(bounded.Duration);
        replaced.Status.Should().Be(WorkItemStatus.Completed);
        File.ReadAllText(source).Should().Be("encoded", "the transcoder proceeded after the bound");
        var ended = await events.NextAsync(f => f.Event == "session.ended", TimeSpan.FromSeconds(10));
        ended!.Json!["reason"]!.GetValue<string>().Should().Be("source_changed");
        (await h.SendAsync(h.Browse.Adult, HttpMethod.Get, session["playbackUrl"]!.GetValue<string>())).StatusCode.Should().Be(HttpStatusCode.Gone);
        await WaitForNoProcessesAsync(h, TimeSpan.FromSeconds(5));
        leases.IsLeased(source).Should().BeFalse();

        // A lease released during the wait lets the replace go on at once.
        File.Copy(media.Get("h264.mkv"), source, overwrite: true);
        await h.UseMediaAsync(movie, source);
        var second = await h.CreateAsync(h.Browse.Adult, new { itemId = movie, profile = Profiles.Electron });
        settings["playbackLeaseWaitSeconds"] = 30;
        await h.Browse.Accounts.Client.PutAsync("/api/media-server/settings", new StringContent(settings.ToJsonString(), System.Text.Encoding.UTF8, "application/json"));
        // The session ends once the replace waits on its lease — after a fixed delay a slow start of the replace could see the
        // lease already released and never wait.
        while (recorded.WaitStarted.Wait(0)) { }
        var replace = ReplaceAsync(source);
        (await recorded.WaitStarted.WaitAsync(TimeSpan.FromSeconds(30))).Should().BeTrue("the replace waits on the session's lease");
        await Task.Delay(400);
        replace.IsCompleted.Should().BeFalse("the replace waits while the session plays");
        (await h.SendAsync(h.Browse.Adult, HttpMethod.Delete, Base(second).TrimEnd('/'))).StatusCode.Should().Be(HttpStatusCode.NoContent);
        var released = await replace;
        var early = recorded.Waits.Should().HaveCount(2).And.Subject.Last();
        early.Released.Should().BeTrue("the session's end released the lease during the wait");
        early.Duration.Should().BeLessThan(TimeSpan.FromSeconds(10), "it went on when the lease was released, not after its 30 s bound");
        released.Item.Status.Should().Be(WorkItemStatus.Completed);
    }

    /// <summary> A lease registry that records every wait the transcoder makes on it (its result and how long it took). </summary>
    private sealed class RecordingLeases(IPlaybackLeaseRegistry inner) : IPlaybackLeaseRegistry
    {
        public System.Collections.Concurrent.ConcurrentQueue<(string Path, bool Released, TimeSpan Duration)> Waits { get; } = new();

        /// <summary> Released once each time a wait starts (before it looks at the lease). </summary>
        public SemaphoreSlim WaitStarted { get; } = new(0);

        public bool IsLeased(string path) => inner.IsLeased(path);

        public async Task<bool> WaitForReleaseAsync(string path, TimeSpan timeout, CancellationToken cancellationToken = default)
        {
            WaitStarted.Release();
            var watch = Stopwatch.StartNew();
            var released = await inner.WaitForReleaseAsync(path, timeout, cancellationToken);
            Waits.Enqueue((path, released, watch.Elapsed));
            return released;
        }

        public IDisposable Acquire(string path, long size, long mtime) => inner.Acquire(path, size, mtime);
    }

    [FfmpegFact]
    public async Task A_ts_recording_starting_ten_minutes_in_plays_from_zero_and_resumes_on_its_own_timeline()
    {
        // A DVR recording whose clock starts at 600 s must not show a 10-minute lead or empty first segments (never produced),
        // and its positions compared with the duration must not complete it at once.
        await using var h = await SessionHarness.StartAsync();
        var movie = h.Movie();
        await h.UseMediaAsync(movie, media.Get("late-600.ts"));
        var session = await h.CreateAsync(h.Browse.Adult, new { itemId = movie, startPositionSeconds = 0, profile = Profiles.Electron });
        session["method"]!.GetValue<string>().Should().NotBe("directPlay", "Chromium cannot play MPEG-TS directly");
        session["durationSeconds"]!.GetValue<double>().Should().BeInRange(23, 25.5, "the timeline is the file's own, not its clock");

        var master = await h.TextAsync(h.Browse.Adult, session["playbackUrl"]!.GetValue<string>());
        var video = Uris(master).First(u => u.StartsWith("video/", StringComparison.Ordinal));
        var playlist = await h.TextAsync(h.Browse.Adult, Base(session) + video);
        var folder = Base(session) + video[..video.LastIndexOf('/')] + "/";
        var init = await h.BytesAsync(h.Browse.Adult, folder + "init.mp4", Retried503.Preparing);
        var segment0 = await h.BytesAsync(h.Browse.Adult, folder + Uris(playlist)[0], Retried503.Preparing);
        DecodedFrames(media.NewDirectory("ts-session"), "ts0.mp4", init, [segment0], "v:0").Should().BeGreaterThan(50, "segment 0 is produced");

        (await h.SendAsync(h.Browse.Adult, HttpMethod.Post, Base(session) + "progress", new { positionSeconds = 15.0, state = "paused" })).StatusCode.Should().Be(HttpStatusCode.OK);
        (await h.SendAsync(h.Browse.Adult, HttpMethod.Delete, Base(session).TrimEnd('/'))).StatusCode.Should().Be(HttpStatusCode.NoContent);
        var state = await h.Browse.Db().UserItemStates.AsNoTracking().SingleAsync(s => s.CatalogItemId == movie);
        state.Completed.Should().BeFalse("15 s of a 24 s recording is not complete");
        state.PositionSeconds.Should().BeApproximately(15, 0.1, "stored from the container start");
        var resumed = await h.CreateAsync(h.Browse.Adult, new { itemId = movie, profile = Profiles.Electron });
        resumed["startPositionSeconds"]!.GetValue<double>().Should().BeApproximately(15, 0.1);
        await h.SendAsync(h.Browse.Adult, HttpMethod.Delete, Base(resumed).TrimEnd('/'));
        await WaitForNoProcessesAsync(h, TimeSpan.FromSeconds(5));
    }

    [FfmpegFact]
    public async Task Positions_of_a_file_starting_late_are_stored_from_its_container_start_for_resume_completion_and_other_versions()
    {
        // A Matroska file whose first frame is
        // at 2.5 s plays on t = source PTS, but its stored resume position counts from the container start, so it means the
        // same on a version that starts at 0 and compares with the item's duration.
        await using var h = await SessionHarness.StartAsync();
        var movie = h.Movie();
        var late = await h.UseMediaAsync(movie, media.Get("late-2500.mkv"));
        var plain = await h.AddVersionAsync(movie, media.Get("h264.mkv"));

        var a = await h.CreateAsync(h.Browse.Adult, new { itemId = movie, versionId = late, startPositionSeconds = 0, profile = Profiles.Electron });
        a["method"]!.GetValue<string>().Should().Be("directPlay");
        (await h.SendAsync(h.Browse.Adult, HttpMethod.Post, Base(a) + "progress", new { positionSeconds = 15.0, state = "paused" })).StatusCode.Should().Be(HttpStatusCode.OK);
        (await h.SendAsync(h.Browse.Adult, HttpMethod.Delete, Base(a).TrimEnd('/'))).StatusCode.Should().Be(HttpStatusCode.NoContent);
        async Task<UserItemState> State() => await h.Browse.Db().UserItemStates.AsNoTracking().SingleAsync(s => s.CatalogItemId == movie);
        (await State()).PositionSeconds.Should().BeApproximately(12.5, 0.05, "15 s on the file's clock is 12.5 s from its container start");

        var again = await h.CreateAsync(h.Browse.Adult, new { itemId = movie, versionId = late, profile = Profiles.Electron });
        again["startPositionSeconds"]!.GetValue<double>().Should().BeApproximately(15, 0.05, "resume lands on the same frame");
        await h.SendAsync(h.Browse.Adult, HttpMethod.Delete, Base(again).TrimEnd('/'));
        var other = await h.CreateAsync(h.Browse.Adult, new { itemId = movie, versionId = plain, profile = Profiles.Electron });
        other["startPositionSeconds"]!.GetValue<double>().Should().BeApproximately(12.5, 0.05, "the version starting at 0 resumes 12.5 s in");
        // Its progress is stored on the same scale: 20 s there is 20 s from the start.
        (await h.SendAsync(h.Browse.Adult, HttpMethod.Post, Base(other) + "progress", new { positionSeconds = 20.0, state = "paused" })).StatusCode.Should().Be(HttpStatusCode.OK);
        await h.SendAsync(h.Browse.Adult, HttpMethod.Delete, Base(other).TrimEnd('/'));
        (await State()).PositionSeconds.Should().BeApproximately(20, 0.05);

        // Completion compares the stored position with the duration: 24.5 s on the late file's clock is 22 s in — not
        // yet 90 % of the title.
        var near = await h.CreateAsync(h.Browse.Adult, new { itemId = movie, versionId = late, startPositionSeconds = 0, profile = Profiles.Electron });
        (await h.SendAsync(h.Browse.Adult, HttpMethod.Delete, Base(near).TrimEnd('/') + "?positionSeconds=24.5")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        var state = await State();
        state.PositionSeconds.Should().BeApproximately(22, 0.05);
        state.Completed.Should().BeFalse();
        await WaitForNoProcessesAsync(h, TimeSpan.FromSeconds(5));
    }

    [FfmpegFact]
    public async Task A_long_gop_ts_recording_transcodes_ahead_and_after_a_seek_without_holes()
    {
        // A TS seek lands past its keyframe, so a transcode chunk of an H.264 MPEG-TS after the first could start a GOP late,
        // publish a 2.5 s hole and stall the player. Encode-ahead and a seek give segments that each start on their boundary
        // and decode cleanly.
        await using var h = await SessionHarness.StartAsync();
        var movie = h.Movie();
        var path = media.Get("longgop-600.ts");
        var fileId = await h.UseMediaAsync(movie, path);
        // The packet scan a first session queues (an MPEG-TS has no container index) has finished: the indexed plan.
        var info = new FileInfo(path);
        var index = await h.Services.GetRequiredService<Snacks.MediaServer.Playback.Keyframes.KeyframeIndexService>()
            .ScanAsync(new Snacks.MediaServer.Playback.Keyframes.KeyframeSource(new Snacks.MediaServer.Playback.Keyframes.SourceVersion(fileId, info.Length, info.LastWriteTimeUtc.Ticks),
                                                                               path, "mpegts", "h264"), CancellationToken.None);
        index.Should().NotBeNull();
        var session = await h.CreateAsync(h.Browse.Adult, new { itemId = movie, startPositionSeconds = 0, profile = Profiles.TranscodeOnly });
        session["method"]!.GetValue<string>().Should().Be("transcode");
        var master = await h.TextAsync(h.Browse.Adult, session["playbackUrl"]!.GetValue<string>());
        var video = Uris(master).First(u => u.StartsWith("video/", StringComparison.Ordinal));
        var playlist = await h.TextAsync(h.Browse.Adult, Base(session) + video);
        var folder = Base(session) + video[..video.LastIndexOf('/')] + "/";
        var extinf = Lines(playlist, "#EXTINF:").Select(l => double.Parse(l["#EXTINF:".Length..].TrimEnd(','), System.Globalization.CultureInfo.InvariantCulture)).ToList();
        extinf[0].Should().BeLessThan(3.5, "the two-level plan on the keyframe index (4 s GOPs split in two), not the fixed one");
        var starts = new List<double> { 0 };
        foreach (var d in extinf) starts.Add(starts[^1] + d);
        var segments = Uris(playlist);
        var init = await h.BytesAsync(h.Browse.Adult, folder + "init.mp4", Retried503.Preparing);
        var defaults = Snacks.MediaServer.Playback.Fmp4.Fmp4InitParser.Parse(init).Track.Defaults;
        var directory = media.NewDirectory("ts-ahead");

        async Task Check(int n)
        {
            var bytes = await h.BytesAsync(h.Browse.Adult, folder + segments[n], Retried503.Preparing);
            var path = Path.Combine(directory, n + ".m4s");
            await File.WriteAllBytesAsync(path, bytes);
            var first = PlaybackTestMedia.Samples(path, defaults).Min(x => x.Pts) / (double)Snacks.MediaServer.Playback.Timeline.PlaybackTimeline.VideoTimescale
                        - Snacks.MediaServer.Playback.Timeline.PlaybackTimeline.MediaTimeOffsetSeconds;
            if (n > 0) first.Should().BeApproximately(starts[n], 0.06, $"segment {n} starts on its boundary");
            DecodedFrames(directory, $"d{n}.mp4", init, [bytes], "v:0").Should().BeGreaterThan((int)(extinf[n] * 20), $"segment {n} is whole");
        }
        for (var n = 0; n < 6; n++) await Check(n);                                   // 0 … ~24 s: several chunks
        await Check(segments.Count - 2);                                             // a seek near the end
        await Check(segments.Count - 1);
        h.Engine.GetMetrics().Counters.JobsFailed.Should().Be(0, "no chunk started late or with another init");
        await h.SendAsync(h.Browse.Adult, HttpMethod.Delete, Base(session).TrimEnd('/'));
        await WaitForNoProcessesAsync(h, TimeSpan.FromSeconds(5));
    }

    [FfmpegFact]
    public async Task A_subtitle_that_can_never_be_shown_answers_not_found_instead_of_capacity()
    {
        // A refused (linked) sidecar and a track ffmpeg cannot convert must not answer 503 + Retry-After 10, or players
        // retry a permanent failure for ever.
        if (OperatingSystem.IsWindows()) return;
        await using var h = await SessionHarness.StartAsync();
        var movie = h.Movie();
        var directory = media.NewDirectory("linked-sidecar");
        var video = Path.Combine(directory, "Linked Sidecar (2021).mkv");
        File.Copy(media.Get("h264.mkv"), video);
        var outside = Path.Combine(media.NewDirectory("linked-outside"), "secret.srt");
        await File.WriteAllTextAsync(outside, "1\n00:00:01,000 --> 00:00:02,000\nOUTSIDE\n");
        File.CreateSymbolicLink(Path.Combine(directory, "Linked Sidecar (2021).eng.srt"), outside);
        await h.UseMediaAsync(movie, video, file =>
        {
            var tracks = StoredJson.DeserializeList<StoredSubtitleStream>(file.SubtitleStreamsJson).ToList();
            tracks.Add(new StoredSubtitleStream { Id = "x1a2b3c4d5e6f", Source = "sidecar", File = "Linked Sidecar (2021).eng.srt", Codec = "srt", Language = "eng" });
            file.SubtitleStreamsJson = System.Text.Json.JsonSerializer.Serialize(tracks, StoredJson.Options);
        });
        var session = await h.CreateAsync(h.Browse.Adult, new { itemId = movie, startPositionSeconds = 0, profile = Profiles.Electron });
        var url = session["subtitleTracks"]!.AsArray().Select(t => t!["url"]?.GetValue<string>()).First(u => u != null && u.Contains("x1a2b3c4d5e6f"))!;
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var response = await h.SendAsync(h.Browse.Adult, HttpMethod.Get, url);
            response.StatusCode.Should().Be(HttpStatusCode.NotFound, "a link is refused for good");
            JsonNode.Parse(await response.Content.ReadAsStringAsync())!["error"]!.GetValue<string>().Should().Be("not_found");
            response.Headers.RetryAfter.Should().BeNull();
        }
        await h.SendAsync(h.Browse.Adult, HttpMethod.Delete, Base(session).TrimEnd('/'));
    }

    [FfmpegFact]
    public async Task A_file_changed_on_disk_before_the_library_noticed_is_not_played_from_stale_facts()
    {
        // The cache and keyframe-index identity must not come from the database row: a file replaced in place under the
        // same name would mix old and new content under one key.
        await using var h = await SessionHarness.StartAsync();
        var movie = h.Movie();
        var copy = Path.Combine(media.NewDirectory("changed"), "Changed Title (2018).mkv");
        File.Copy(media.Get("h264.mkv"), copy);
        await h.UseMediaAsync(movie, copy);
        await using (var stream = new FileStream(copy, FileMode.Append)) stream.Write(new byte[16]);
        var response = await h.SendAsync(h.Browse.Adult, HttpMethod.Post, "playback/sessions", new { itemId = movie, profile = Profiles.MseOnly });
        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        response.Headers.RetryAfter.Should().NotBeNull();
        // The re-read starts at once, so the player is told to retry in 2 s, not 15 s.
        response.Headers.RetryAfter!.Delta.Should().Be(TimeSpan.FromSeconds(2));
        var error = JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
        error["error"]!.GetValue<string>().Should().Be("capacity");
        error["retryAfterSeconds"]!.GetValue<int>().Should().Be(2);
    }

    [FfmpegFact]
    public async Task A_credential_change_while_a_session_is_being_created_refuses_its_registration()
    {
        // A create that passed the gate before a revocation and registered afterwards must not survive it.
        await using var h = await SessionHarness.StartAsync();
        var manager = h.Sessions;
        var userId = h.Browse.Adult.UserId;
        var stamp = manager.CredentialStamp;
        var reservation = manager.TryReserve(userId)!;
        h.Services.GetRequiredService<PlayerCredentialNotifier>().Publish(new PlayerCredentialChange(PlayerCredentialChangeKind.UserChanged, userId, null, []));
        var session = PlaybackLeaseEdgeTests.SessionFor(userId);
        manager.Register(session, reservation, stamp).Should().Be(PlaybackRegistration.Revoked);
        manager.SessionsOf(userId).Should().BeEmpty();
        var other = manager.TryReserve(userId)!;
        manager.Register(PlaybackLeaseEdgeTests.SessionFor(userId), other, manager.CredentialStamp).Should().Be(PlaybackRegistration.Registered);
        await manager.EndAllAsync(PlaybackEndReason.Deleted);
    }

    [FfmpegFact]
    public async Task A_paused_player_neither_overwrites_nor_unwatches_what_another_device_stored_and_sends_no_event_per_heartbeat()
    {
        await using var h = await SessionHarness.StartAsync();
        var movie = h.Movie();
        await h.UseMediaAsync(movie, media.Get("h264.mkv"));
        var container = PlaybackTestMedia.ProbeContainerStart(media.Get("h264.mkv"));
        var events = new List<UserStateChange>();
        h.Services.GetRequiredService<UserStateNotifier>().Changed += events.Add;

        // The laptop plays to 12 s and is left paused, still reporting every heartbeat.
        var laptop = await h.CreateAsync(h.Browse.Adult, new { itemId = movie, startPositionSeconds = 0, profile = Profiles.Electron });
        await AdultReportsProgressAsync(h, laptop, 12, "paused");
        (await AdultStateAsync(h, movie)).PositionSeconds.Should().BeApproximately(12 - container, 0.01);

        // The TV resumes there, plays on and stops at 18 s.
        h.Clock.Advance(TimeSpan.FromSeconds(20));
        var tv = await h.CreateAsync(h.Browse.Adult, new { itemId = movie, profile = Profiles.Electron });
        tv["startPositionSeconds"]!.GetValue<double>().Should().BeApproximately(12, 0.01);
        await AdultReportsProgressAsync(h, tv, 15, "playing");
        await AdultEndsSessionAsync(h, tv, 18);
        (await AdultStateAsync(h, movie)).PositionSeconds.Should().BeApproximately(18 - container, 0.01);

        // The laptop's next paused heartbeats keep its lease and move nothing — no write, no event. One reports 12.4 s, within the
        // mark's 1 s of where it last wrote (a player's paused position jitters): still nothing.
        events.Clear();
        for (var beat = 0; beat < 3; beat++)
        {
            h.Clock.Advance(TimeSpan.FromSeconds(10));
            await AdultReportsProgressAsync(h, laptop, beat == 1 ? 12.4 : 12, "paused");
        }
        (await AdultStateAsync(h, movie)).PositionSeconds.Should().BeApproximately(18 - container, 0.01, "the paused laptop must not put the resume point back to 12 s");
        events.Should().BeEmpty("a paused heartbeat changes nothing, so it publishes nothing");

        // The TV finishes the film: the paused laptop does not un-watch it.
        h.Clock.Advance(TimeSpan.FromSeconds(5));
        var end = await h.CreateAsync(h.Browse.Adult, new { itemId = movie, profile = Profiles.Electron });
        await AdultEndsSessionAsync(h, end, 23.5);
        (await AdultStateAsync(h, movie)).Completed.Should().BeTrue();
        h.Clock.Advance(TimeSpan.FromSeconds(10));
        await AdultReportsProgressAsync(h, laptop, 12, "paused");
        var finished = await AdultStateAsync(h, movie);
        finished.Completed.Should().BeTrue("a paused player elsewhere must not un-watch a finished title");
        finished.PositionSeconds.Should().Be(0);

        // Still saved: the laptop moving on (the user pressed play there) — last writer wins — and its stop at a new position.
        h.Clock.Advance(TimeSpan.FromSeconds(10));
        await AdultReportsProgressAsync(h, laptop, 14, "playing");
        var moved = await AdultStateAsync(h, movie);
        moved.Completed.Should().BeFalse();
        moved.PositionSeconds.Should().BeApproximately(14 - container, 0.01);
        await AdultEndsSessionAsync(h, laptop, 16);
        (await AdultStateAsync(h, movie)).PositionSeconds.Should().BeApproximately(16 - container, 0.01);
    }

    [FfmpegFact]
    public async Task A_late_final_position_of_an_ended_session_is_saved_only_while_nothing_else_played_the_title_after_its_last_save()
    {
        await using var h = await SessionHarness.StartAsync();
        var movie = h.Movie();
        await h.UseMediaAsync(movie, media.Get("h264.mkv"));
        var container = PlaybackTestMedia.ProbeContainerStart(media.Get("h264.mkv"));

        // (a) The laptop paused at 12 s, slept, and its session expired; the TV then played on to 18 s.
        var laptop = await h.CreateAsync(h.Browse.Adult, new { itemId = movie, startPositionSeconds = 0, profile = Profiles.Electron });
        await AdultReportsProgressAsync(h, laptop, 12, "paused");
        // (a′) The TV writes before the laptop's lease lapses (the lapse comes up to a minute after the laptop's last write).
        h.Clock.Advance(TimeSpan.FromSeconds(20));
        var tv = await h.CreateAsync(h.Browse.Adult, new { itemId = movie, profile = Profiles.Electron });
        await AdultReportsProgressAsync(h, tv, 16, "playing");
        h.Clock.Advance(TimeSpan.FromSeconds(41));
        (await h.Sessions.SweepAsync()).Should().Be(1, "the laptop's lease lapsed; the TV's was renewed");
        await AdultEndsSessionAsync(h, tv, 18);

        // The woken laptop's DELETE: at its own last position it changes nothing; at another one it is too late.
        h.Clock.Advance(TimeSpan.FromSeconds(5));
        await AdultEndsSessionAsync(h, laptop, 12);
        (await AdultStateAsync(h, movie)).PositionSeconds.Should().BeApproximately(18 - container, 0.01);
        await AdultEndsSessionAsync(h, laptop, 13);
        (await AdultStateAsync(h, movie)).PositionSeconds.Should().BeApproximately(18 - container, 0.01, "the TV played the title after the laptop's last save");

        // (b) The laptop recreates its session at its playhead and stays paused: nothing is written.
        var recreated = await h.CreateAsync(h.Browse.Adult, new { itemId = movie, startPositionSeconds = 12, profile = Profiles.Electron });
        h.Clock.Advance(TimeSpan.FromSeconds(10));
        await AdultReportsProgressAsync(h, recreated, 12, "paused");
        (await AdultStateAsync(h, movie)).PositionSeconds.Should().BeApproximately(18 - container, 0.01);
        await AdultEndsSessionAsync(h, recreated, null);

        // Still saved: a late final position with no other writer since the session's last save.
        h.Clock.Advance(TimeSpan.FromSeconds(5));
        var alone = await h.CreateAsync(h.Browse.Adult, new { itemId = movie, profile = Profiles.Electron });
        await AdultReportsProgressAsync(h, alone, 19, "playing");
        h.Clock.Advance(TimeSpan.FromSeconds(61));
        (await h.Sessions.SweepAsync()).Should().Be(1);
        await AdultEndsSessionAsync(h, alone, 20.5);
        (await AdultStateAsync(h, movie)).PositionSeconds.Should().BeApproximately(20.5 - container, 0.01);
        // A client repeating that late position writes (and publishes) nothing more.
        var events = new List<UserStateChange>();
        h.Services.GetRequiredService<UserStateNotifier>().Changed += events.Add;
        h.Clock.Advance(TimeSpan.FromSeconds(5));
        await AdultEndsSessionAsync(h, alone, 20.5);
        events.Should().BeEmpty("the late position is where the ended session last wrote");
        // … and a start-over that pauses early (another session's start position, not this one's mark) is saved too.
        var over = await h.CreateAsync(h.Browse.Adult, new { itemId = movie, startPositionSeconds = 0, profile = Profiles.Electron });
        h.Clock.Advance(TimeSpan.FromSeconds(10));
        await AdultReportsProgressAsync(h, over, 11, "paused");
        (await AdultStateAsync(h, movie)).PositionSeconds.Should().BeApproximately(11 - container, 0.01);
        await AdultEndsSessionAsync(h, over, null);
    }

    [FfmpegFact]
    public async Task The_history_row_and_the_resume_point_judge_completion_against_the_version_played()
    {
        // The 24 s clip is the default (the item's duration); a 40 s all-intra cut is another version of the title.
        await using var h = await SessionHarness.StartAsync();
        var movie = h.Movie();
        await h.UseMediaAsync(movie, media.Get("h264.mkv"));
        var longer = await h.AddVersionAsync(movie, media.Get("allintra.mkv"));
        var session = await h.CreateAsync(h.Browse.Adult, new { itemId = movie, versionId = longer, startPositionSeconds = 0, profile = Profiles.Electron });
        await AdultReportsProgressAsync(h, session, 20, "playing");
        await AdultEndsSessionAsync(h, session, 23);

        var state = await AdultStateAsync(h, movie);
        state.Completed.Should().BeFalse("23 s of a 40 s cut is 57 %, though it is 96 % of the 24 s default");
        state.PositionSeconds.Should().BeApproximately(23, 0.01);
        await using var db = h.Browse.Db();
        var history = await db.PlaybackHistory.AsNoTracking().SingleAsync(r => r.PlayerUserId == h.Browse.Adult.UserId && r.CatalogItemId == movie);
        history.LibraryFileId.Should().Be(longer);
        history.Completed.Should().BeFalse();

        // The Continue card reads its progress against the same version — its durationSeconds is the 40 s cut Resume plays, not the
        // 24 s default (23 s of it would show as 96 % and "1 s left").
        var home = await h.Browse.JsonAsync(h.Browse.Adult, "home");
        var card = home["rows"]!.AsArray().First(r => r!["id"]!.GetValue<string>() == "continue")!["items"]!.AsArray()
                                .First(i => i!["id"]!.GetValue<int>() == movie)!;
        await using var files = h.Browse.Db();
        var cut = await files.LibraryFiles.AsNoTracking().Where(f => f.Id == longer).Select(f => f.DurationSeconds).SingleAsync();
        card["durationSeconds"]!.GetValue<double>().Should().BeApproximately(cut!.Value, 0.001, "the duration of the version Resume plays");
        card["userState"]!["positionSeconds"]!.GetValue<double>().Should().BeApproximately(23, 0.01);
    }

    [FfmpegFact]
    public async Task A_matroska_whose_subtitle_runs_ten_hours_direct_streams_on_its_pictures_timeline()
    {
        // The container's 36 000 s (a subtitle cue that never ends) must not be the duration: it would make a fixed transcode plan of
        // 9 000 segments, a seek bar of ten hours and a title that could never be watched; the video and audio last 30 s.
        await using var h = await SessionHarness.StartAsync();
        var movie = h.Movie();
        await h.UseMediaAsync(movie, Snacks.Tests.MediaServer.MediaLibrary.ProbeTestMedia.LongCueMkv(media.NewDirectory("long-cue")));
        await using (var db = h.Browse.Db())
            (await db.CatalogItems.Where(i => i.Id == movie).Select(i => i.DurationSeconds).SingleAsync()).Should().BeInRange(29.9, 30.2);
        var session = await h.CreateAsync(h.Browse.Adult, new { itemId = movie, startPositionSeconds = 0, profile = Profiles.MseOnly });
        session["method"]!.GetValue<string>().Should().Be("directStream");
        session["durationSeconds"]!.GetValue<double>().Should().BeInRange(29.9, 30.2);
        var master = await h.TextAsync(h.Browse.Adult, session["playbackUrl"]!.GetValue<string>());
        var video = master.Split('\n').First(l => l.StartsWith("video/", StringComparison.Ordinal));
        var playlist = await h.TextAsync(h.Browse.Adult, Base(session) + video);
        playlist.Split('\n').Count(l => l.StartsWith("#EXTINF:", StringComparison.Ordinal)).Should().BeInRange(5, 12, "a 30 s timeline");
        await AdultEndsSessionAsync(h, session, null);

        // A row cataloged before the probe fix (not yet probed again) keeps its 36 000 s: the session ends where the keyframe
        // index does instead of planning ten hours.
        var stale = h.Movie(skip: 1);
        await h.UseMediaAsync(stale, Snacks.Tests.MediaServer.MediaLibrary.ProbeTestMedia.LongCueMkv(media.NewDirectory("long-cue-stale")), f => f.DurationSeconds = 36_000);
        var clamped = await h.CreateAsync(h.Browse.Adult, new { itemId = stale, startPositionSeconds = 0, profile = Profiles.MseOnly });
        clamped["method"]!.GetValue<string>().Should().Be("directStream");
        clamped["durationSeconds"]!.GetValue<double>().Should().BeInRange(29, 32, "the last keyframe plus the longest spacing");
        await AdultEndsSessionAsync(h, clamped, null);
    }

    [FfmpegFact]
    public async Task Session_ended_reaches_the_stream_before_auth_revoked_even_when_the_streams_recheck_wins_the_race()
    {
        await using var h = await SessionHarness.StartAsync();
        var movie = h.Movie();
        await h.UseMediaAsync(movie, media.Get("h264.mkv"));
        await using var events = await EventStreamClient.OpenAsync(h.Browse.Accounts.Host.Client.BaseAddress!, h.Browse.Adult.AccessToken);
        (await events.NextAsync(f => f.Comment == "ok", TimeSpan.FromSeconds(10))).Should().NotBeNull("the stream is open");
        var session = await h.CreateAsync(h.Browse.Adult, new { itemId = movie, profile = Profiles.Electron });
        var id = session["sessionId"]!.GetValue<string>();

        // Force the losing interleaving of the revoke race: right after the hub asked the stream to re-check, the publish waits until the
        // stream has written auth.revoked and closed — so any credential subscriber still to run posts to a closed stream.
        var notifier = h.Services.GetRequiredService<PlayerCredentialNotifier>();
        var field    = typeof(PlayerCredentialNotifier).GetField(nameof(PlayerCredentialNotifier.Changed), BindingFlags.Instance | BindingFlags.NonPublic)!;
        var handlers = ((Action<PlayerCredentialChange>)field.GetValue(notifier)!).GetInvocationList().Cast<Action<PlayerCredentialChange>>().ToList();
        var hub      = handlers.Single(d => d.Target is PlayerEventHub);
        void WaitForClose(PlayerCredentialChange _)
        {
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
            while (!events.All.Any(f => f.Event == "auth.revoked") && DateTime.UtcNow < deadline) Thread.Sleep(5);
        }
        field.SetValue(notifier, Delegate.Combine([hub, (Action<PlayerCredentialChange>)WaitForClose, .. handlers.Where(d => d != hub)]));

        (await h.Browse.Accounts.AdminAsync(HttpMethod.Post, $"/api/media-server/players/{h.Browse.Adult.UserId}/sign-out")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await events.NextAsync(f => f.Event == "auth.revoked", TimeSpan.FromSeconds(10))).Should().NotBeNull();
        await events.Ended.WaitAsync(TimeSpan.FromSeconds(10));
        var names = events.All.Where(f => f.Event != null).Select(f => f.Event == "session.ended" ? "session.ended:" + f.Json!["sessionId"]!.GetValue<string>() : f.Event).ToList();
        names.Should().Contain("session.ended:" + id, "the revoked profile's session must be told it ended ({0})", string.Join(", ", names));
        names.IndexOf("session.ended:" + id).Should().BeLessThan(names.IndexOf("auth.revoked"));
        h.Sessions.Count.Should().Be(0);
    }

    [FfmpegFact]
    public async Task A_transcoded_segment_and_the_init_of_segment_n_name_their_producer()
    {
        await using var h = await SessionHarness.StartAsync();
        var movie = h.Movie();
        await h.UseMediaAsync(movie, media.Get("engine.mkv"));
        var session = await h.CreateAsync(h.Browse.Adult, new { itemId = movie, startPositionSeconds = 0, profile = Profiles.TranscodeOnly });
        session["method"]!.GetValue<string>().Should().Be("transcode");
        var master = await h.TextAsync(h.Browse.Adult, session["playbackUrl"]!.GetValue<string>());
        var video = Uris(master).Single();
        var playlist = await h.TextAsync(h.Browse.Adult, Base(session) + video);
        var folder = Base(session) + video[..video.LastIndexOf('/')] + "/";
        var segment = await h.SendAsync(h.Browse.Adult, HttpMethod.Get, folder + Uris(playlist)[0]);
        segment.StatusCode.Should().Be(HttpStatusCode.OK);
        segment.Headers.GetValues(PlaybackController.ProducerHeader).Single().Should().Be("local", "this server encoded it");
        var init = await h.SendAsync(h.Browse.Adult, HttpMethod.Get, folder + "init/0.mp4");
        init.StatusCode.Should().Be(HttpStatusCode.OK);
        init.Headers.GetValues(PlaybackController.ProducerHeader).Single().Should().Be("local", "the init of segment 0 is its producer's");
        (await h.SendAsync(h.Browse.Adult, HttpMethod.Delete, Base(session).TrimEnd('/'))).StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    [FfmpegFact]
    public async Task A_transcode_reason_names_keyframes_30_s_apart_or_audio_running_on_past_the_video()
    {
        await using var h = await SessionHarness.StartAsync();
        // Mike: Cues present, so the index is ready — its keyframes are 30 s apart.
        var mike = h.Movie();
        await h.UseMediaAsync(mike, media.Get("longgop30.mkv"));
        var longGop = await h.CreateAsync(h.Browse.Adult, new { itemId = mike, profile = Profiles.Electron });
        longGop["method"]!.GetValue<string>().Should().Be("transcode");
        longGop["transcode"]!["reason"]!.GetValue<string>().Should().Be("keyframes are up to 30 s apart", "not 'the keyframe index is not ready yet'");
        await h.SendAsync(h.Browse.Adult, HttpMethod.Delete, Base(longGop).TrimEnd('/'));

        // 20 s of video (last keyframe at 18 s) and 45 s of audio: the last copy segment would span 27 s.
        var tail = h.Movie(1);
        await h.UseMediaAsync(tail, media.Get("audiotail.mkv"));
        var session = await h.CreateAsync(h.Browse.Adult, new { itemId = tail, profile = Profiles.Electron });
        session["method"]!.GetValue<string>().Should().Be("transcode");
        var reason = session["transcode"]!["reason"]!.GetValue<string>();
        var match = System.Text.RegularExpressions.Regex.Match(reason, @"^the file runs (\d+) s past its last keyframe$");
        match.Success.Should().BeTrue(reason);
        int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture).Should().BeInRange(25, 29, "45 s of audio, the last keyframe at 16 or 18 s");
        await h.SendAsync(h.Browse.Adult, HttpMethod.Delete, Base(session).TrimEnd('/'));
    }

    /// <summary>
    ///     A transcode whose audio runs on past its video plays to the end — the video holds its last frame for the rest of the
    ///     timeline, so no video segment past the last frame answers "still being prepared" forever (audiotail.mkv: segments
    ///     5–11; mpeg2tail.mkv: 8–9) and a player never freezes there.
    /// </summary>
    [FfmpegTheory]
    [InlineData("audiotail.mkv", 20.0)]          // AC-3 45 s past an H.264 video of 20 s (a copy refused: 27 s past its last keyframe)
    [InlineData("mpeg2tail.mkv", 20.0)]          // AAC 27 s past an MPEG-2 video of 20 s (an ordinary transcode)
    public async Task A_transcode_whose_audio_outlasts_its_video_serves_every_video_segment_to_the_end(string clip, double videoSeconds)
    {
        await using var h = await SessionHarness.StartAsync();
        var movie = h.Movie();
        await h.UseMediaAsync(movie, media.Get(clip));
        var session = await h.CreateAsync(h.Browse.Adult, new { itemId = movie, profile = Profiles.Electron });
        session["method"]!.GetValue<string>().Should().Be("transcode");
        var duration = session["durationSeconds"]!.GetValue<double>();
        duration.Should().BeGreaterThan(videoSeconds + 5, "the timeline runs to the end of the audio");
        var root = Base(session);
        var master = await h.TextAsync(h.Browse.Adult, root + "master.m3u8");
        var variant = master.Split('\n').Select(l => l.Trim()).Last(l => l.Length > 0 && !l.StartsWith('#'));
        var playlist = await h.TextAsync(h.Browse.Adult, root + variant);
        var folder = root + variant[..(variant.LastIndexOf('/') + 1)];
        var lines = playlist.Split('\n').Select(l => l.Trim()).ToList();
        var segments = lines.Where(l => l.Length > 0 && !l.StartsWith('#')).ToList();
        var lengths = lines.Where(l => l.StartsWith("#EXTINF:")).Select(l => double.Parse(l[8..].Split(',')[0], CultureInfo.InvariantCulture)).ToList();
        var maps = lines.Where(l => l.StartsWith("#EXT-X-MAP")).Select(l => l.Split("URI=\"")[1].Split('"')[0]).ToList();
        lengths.Sum().Should().BeApproximately(duration, 0.1, "the video playlist promises the whole timeline");
        var past = 0;
        var total = 0;
        var dir = media.NewDirectory("tail-" + Path.GetFileNameWithoutExtension(clip));
        // A 503 is allowed only where a producer may be starting on a slow host — the first segment (and its init), and the first segment
        // past the video's last frame (the held frame's producer); every other segment is served within its hold, with no 503 at all
        // (never "still being prepared" for every segment past the last frame).
        var firstTail = Enumerable.Range(0, segments.Count).First(i => lengths.Take(i).Sum() >= videoSeconds);
        for (var n = 0; n < segments.Count; n++)
        {
            var allow = n == 0 || n == firstTail ? Retried503.Preparing : Retried503.None;
            var init = await h.BytesAsync(h.Browse.Adult, folder + maps[Math.Min(n, maps.Count - 1)], allow);
            var bytes = await h.BytesAsync(h.Browse.Adult, folder + segments[n], allow);                 // 200, not "still being prepared"
            var joined = Path.Combine(dir, n.ToString(CultureInfo.InvariantCulture) + ".mp4");
            File.WriteAllBytes(joined, init.Concat(bytes).ToArray());
            var frames = CountFrames(joined);
            total += frames;
            var start = lengths.Take(n).Sum();
            var expected = (int)Math.Round(lengths[n] * 24);
            if (start + lengths[n] < videoSeconds - 0.001) frames.Should().Be(expected, $"segment {n} ({start:0.###} s) holds the video's own frames");
            else
            {
                // From the segment the video ends in (or at): its last frame held. A boundary at or past the video's end takes its IDR on the frame
                // after it (the splitter's tolerance at fixed and sub-segment boundaries), so a segment there may hold one frame more
                // or less than its span — never a gap.
                if (start >= videoSeconds) past++;
                frames.Should().BeInRange(expected - 1, expected + 1, $"segment {n} ({start:0.###} s) holds its span with the last frame held");
            }
        }
        past.Should().BeGreaterThan(0, "the playlist has segments past the video's last frame, and each was made");
        h.CapacityRetryLog.Should().OnlyContain(r => r.Reason == "preparing", "only preparing was retried");
        h.CapacityRetryLog.Select(r => r.Url).Should().OnlyContain(u => u.EndsWith("/" + segments[0], StringComparison.Ordinal) || u.EndsWith("/" + segments[firstTail], StringComparison.Ordinal)
                                                                         || u.EndsWith("/" + maps[0], StringComparison.Ordinal) || u.EndsWith("/" + maps[Math.Min(firstTail, maps.Count - 1)], StringComparison.Ordinal),
                                                                    "a 503 came only where a producer starts");
        total.Should().BeInRange((int)Math.Round(duration * 24) - 1, (int)Math.Round(duration * 24) + 1, "the video covers the whole timeline, frame for frame");
        await h.SendAsync(h.Browse.Adult, HttpMethod.Delete, root.TrimEnd('/'));
    }

    [FfmpegFact]
    public async Task An_hour_long_film_with_one_keyframe_plays_its_whole_duration_and_an_unchecked_49_day_one_is_refused()
    {
        // The keyframe-index clamp must not assume a 10 s last GOP for a one-keyframe index: the 3700 s "Oscar Single Key" would play
        // as 10 s (one copied segment that never plays). It plays all of it, as a transcode on the fixed plan (one 3700 s GOP is no
        // copy segment).
        await using var h = await SessionHarness.StartAsync();
        var oscar = h.Movie();
        await h.UseMediaAsync(oscar, media.Get("onekey.mkv"));
        var session = await h.CreateAsync(h.Browse.Adult, new { itemId = oscar, profile = Profiles.MseOnly });    // no Direct Play (an MSE-only client)
        session["durationSeconds"]!.GetValue<double>().Should().BeApproximately(3700, 1, "the probe verified it from the video stream");
        session["method"]!.GetValue<string>().Should().Be("transcode");
        var root = Base(session);
        var master = await h.TextAsync(h.Browse.Adult, root + "master.m3u8");
        var variant = master.Split('\n').Select(l => l.Trim()).Last(l => l.Length > 0 && !l.StartsWith('#'));
        var playlist = await h.TextAsync(h.Browse.Adult, root + variant);
        playlist.Split('\n').Count(l => l.StartsWith("#EXTINF:")).Should().Be(925, "fixed 4 s segments over 3700 s");

        // And every segment of it plays: a chunk past the first minute that seeks a preroll before its boundary from the one keyframe
        // at 0 must still encode its frames (reading about two prerolls plus the chunk and encoding nothing, segments 16 on would
        // answer 503 for ever). Segments past the preroll, far seeks and the last one are fetched; each must be 200 and hold its own
        // frames (1 fps: four frames at 4n … 4n + 3 s), so the picture advances.
        var lines = playlist.Split('\n').Select(l => l.Trim()).ToList();
        var segments = lines.Where(l => l.Length > 0 && !l.StartsWith('#')).ToList();
        var maps = lines.Where(l => l.StartsWith("#EXT-X-MAP")).Select(l => l.Split("URI=\"")[1].Split('"')[0]).ToList();
        var folder = root + variant[..(variant.LastIndexOf('/') + 1)];
        var dir = media.NewDirectory("onekey-fetch");
        double? origin = null;
        foreach (var n in new[] { 0, 1, 8, 16, 17, 18, 20, 30, 100, 400, 401, 924 })
        {
            var bytes = await SegmentAsync(h, folder + segments[n]);
            var init = await h.BytesAsync(h.Browse.Adult, folder + maps[Math.Min(n, maps.Count - 1)], Retried503.Preparing);
            var joined = Path.Combine(dir, n.ToString(CultureInfo.InvariantCulture) + ".mp4");
            File.WriteAllBytes(joined, init.Concat(bytes).ToArray());
            var pts = FramePts(joined);
            origin ??= pts[0];
            pts.Select(p => Math.Round(p - origin.Value, 2)).Should().Equal(Enumerable.Range(4 * n, 4).Select(s => (double)s),
                $"segment {n} holds the frames of {4 * n}–{4 * n + 3} s");
        }
        await h.SendAsync(h.Browse.Adult, HttpMethod.Delete, root.TrimEnd('/'));

        // The same file with a container duration nothing checks (a wrong Segment Duration, no stream end, one keyframe):
        // 4,294,989 s is longer than any plan — refused, never a million-segment playlist.
        var bogus = h.Movie(1);
        await h.UseMediaAsync(bogus, media.Get("onekey.mkv"), file => file.DurationSeconds = 4_294_989);
        var refused = await h.SendAsync(h.Browse.Adult, HttpMethod.Post, "/api/media/v1/playback/sessions", new { itemId = bogus, profile = Profiles.MseOnly });
        refused.StatusCode.Should().Be(System.Net.HttpStatusCode.UnprocessableEntity);
        JsonNode.Parse(await refused.Content.ReadAsStringAsync())!["error"]!.GetValue<string>().Should().Be(UnplayableReasons.DurationUnsupported);
    }

    /// <summary>
    ///     GET a media segment as a player does — a 503 "still being prepared" is retried after its Retry-After for up to a
    ///     minute; anything else must be 200.
    /// </summary>
    private static async Task<byte[]> SegmentAsync(SessionHarness h, string url)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(60);
        while (true)
        {
            var response = await h.SendAsync(h.Browse.Adult, HttpMethod.Get, url);
            if (response.StatusCode == System.Net.HttpStatusCode.ServiceUnavailable && DateTime.UtcNow < deadline)
            {
                await Task.Delay(response.Headers.RetryAfter?.Delta is { } wait && wait < TimeSpan.FromSeconds(5) ? wait : TimeSpan.FromSeconds(1));
                continue;
            }
            response.StatusCode.Should().Be(System.Net.HttpStatusCode.OK, $"GET {url}: {await response.Content.ReadAsStringAsync()}");
            return await response.Content.ReadAsByteArrayAsync();
        }
    }

    /// <summary> The presentation times of a file's video frames (ffprobe), in order. </summary>
    private static List<double> FramePts(string path)
    {
        var start = new System.Diagnostics.ProcessStartInfo(Snacks.MediaServer.Playback.Ffmpeg.PlaybackBinaries.FfprobePath)
        {
            RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false,
        };
        foreach (var arg in new[] { "-v", "error", "-select_streams", "v:0", "-show_entries", "frame=pts_time", "-of", "csv=p=0", path })
            start.ArgumentList.Add(arg);
        using var process = System.Diagnostics.Process.Start(start)!;
        var output = process.StandardOutput.ReadToEnd();
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        error.Trim().Should().BeEmpty("the segment decodes cleanly");
        return output.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                     .Select(l => double.Parse(l.Trim().TrimEnd(','), CultureInfo.InvariantCulture)).Order().ToList();
    }

    private static int CountFrames(string path)
    {
        var start = new System.Diagnostics.ProcessStartInfo(Snacks.MediaServer.Playback.Ffmpeg.PlaybackBinaries.FfprobePath)
        {
            RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false,
        };
        foreach (var arg in new[] { "-v", "error", "-select_streams", "v:0", "-count_frames", "-show_entries", "stream=nb_read_frames", "-of", "csv=p=0", path })
            start.ArgumentList.Add(arg);
        using var process = System.Diagnostics.Process.Start(start)!;
        var output = process.StandardOutput.ReadToEnd();
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        error.Trim().Should().BeEmpty("the segment decodes cleanly");
        return int.Parse(output.Trim().Split('\n')[0], CultureInfo.InvariantCulture);
    }

    [FfmpegFact]
    public async Task A_patch_whose_new_view_cannot_be_built_discards_the_new_set_and_lease_and_keeps_the_old_ones()
    {
        // PATCH opens the new stream set and lease, then builds the view; a throw there must not leave the new
        // set producing or the file leased twice, and the session keeps playing what it played.
        await using var h = await SessionHarness.StartAsync();
        var movie = h.Movie();
        await h.UseMediaAsync(movie, media.Get("engine.mkv"));
        var other = await h.AddVersionAsync(movie, media.Get("h264.mkv"));
        var session = await h.CreateAsync(h.Browse.Adult, new { itemId = movie, startPositionSeconds = 0, profile = Profiles.TranscodeOnly,
                                                                versionId = h.Browse.Catalog.FileOf[movie] });
        var basePath = "/api/media/v1/playback/sessions/" + session["sessionId"]!.GetValue<string>();
        var master = await h.TextAsync(h.Browse.Adult, session["playbackUrl"]!.GetValue<string>());
        var registry = h.Services.GetRequiredService<PlaybackLeaseRegistry>();
        var path = media.Get("engine.mkv");
        registry.LeasesOf(path).Should().HaveCount(1);
        h.Engine.GetMetrics().StreamSets.Should().Be(1);
        // The old rung's first segment is made before the PATCH (its first encode may answer preparing on a slow host); after the
        // failed PATCH the old rung serves it at once, with no 503 — the subject here.
        var video = master.Split('\n').First(l => l.StartsWith("video/", StringComparison.Ordinal));
        var folder = basePath + "/" + video[..video.LastIndexOf('/')] + "/";
        (await h.BytesAsync(h.Browse.Adult, folder + "0.m4s", Retried503.Preparing)).Should().NotBeEmpty("the old rung's first segment, made before the PATCH");

        var service = h.Services.GetRequiredService<PlaybackSessionService>();
        service.ViewFault = _ => throw new InvalidOperationException("synthetic view failure");
        try
        {
            // Another version: new renditions, so the PATCH opens a new stream set and lease before it builds the view.
            var failed = await h.SendAsync(h.Browse.Adult, HttpMethod.Patch, basePath, new { versionId = other, positionSeconds = 5 });
            failed.StatusCode.Should().Be(HttpStatusCode.InternalServerError);
        }
        finally
        {
            service.ViewFault = null;
        }
        await EngineTestSupport.WaitUntilAsync(() => h.Engine.GetMetrics().StreamSets == 1, "the new stream set is discarded");
        registry.LeasesOf(path).Should().HaveCount(1, "the session's own lease is kept");
        registry.LeasesOf(media.Get("h264.mkv")).Should().BeEmpty("the new version's lease was released");
        (await h.TextAsync(h.Browse.Adult, session["playbackUrl"]!.GetValue<string>())).Should().Be(master, "the session keeps its renditions");
        (await h.BytesAsync(h.Browse.Adult, folder + "0.m4s", Retried503.None)).Should().NotBeEmpty("the old rung still serves, at once");

        // Without the fault the same PATCH succeeds.
        var patched = JsonNode.Parse(await (await h.SendAsync(h.Browse.Adult, HttpMethod.Patch, basePath, new { versionId = other, positionSeconds = 5 })).Content.ReadAsStringAsync())!.AsObject();
        patched["sessionId"]!.GetValue<string>().Should().Be(session["sessionId"]!.GetValue<string>());
        patched["versionId"]!.GetValue<int>().Should().Be(other);
        (await h.SendAsync(h.Browse.Adult, HttpMethod.Delete, basePath)).StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    // A 410 session_expired says why the session ended, variants carry their quality class, and the session tells where the first
    // picture is.
    [FfmpegFact]
    public async Task An_ended_session_says_why_and_variants_carry_their_quality_and_the_first_frame()
    {
        await using var h = await SessionHarness.StartAsync();
        var movie = h.Movie();
        await h.UseMediaAsync(movie, media.Get("late-2500.mkv"));

        // The first picture of a Matroska file whose clock starts at 2.5 s is at 2.5 s on its timeline.
        var session = await h.CreateAsync(h.Browse.Adult, new { itemId = movie, startPositionSeconds = 0, profile = Profiles.MseOnly });
        session["firstFrameSeconds"]!.GetValue<double>().Should().BeApproximately(2.5, 0.01);
        // Every variant names its quality class (what a quality PATCH names).
        session["variants"]!.AsArray().Select(v => v!["quality"]!.GetValue<string>()).Should().Contain("original").And.OnlyHaveUniqueItems();
        session["variants"]!.AsArray().Where(v => v!["id"]!.GetValue<string>() != "orig").Should()
            .OnlyContain(v => v!["quality"]!.GetValue<string>() == "480" || v["quality"]!.GetValue<string>() == "720" || v["quality"]!.GetValue<string>() == "1080");

        var movie2 = h.Movie();
        await h.UseMediaAsync(movie2, media.Get("ladder.mkv"));
        var ladder = await h.CreateAsync(h.Browse.Adult, new { itemId = movie2, startPositionSeconds = 0, profile = Profiles.MseOnly });
        ladder["variants"]!.AsArray().Select(v => v!["id"]!.GetValue<string>() + ":" + v["quality"]!.GetValue<string>()).Should().Equal("1080:1080", "720:720", "480:480");
        (await h.SendAsync(h.Browse.Adult, HttpMethod.Delete, Base(ladder).TrimEnd('/'))).StatusCode.Should().Be(HttpStatusCode.NoContent);

        // 410 session_expired names the end — the client deleted it.
        (await h.SendAsync(h.Browse.Adult, HttpMethod.Delete, Base(session).TrimEnd('/'))).StatusCode.Should().Be(HttpStatusCode.NoContent);
        var gone = await h.SendAsync(h.Browse.Adult, HttpMethod.Get, Base(session) + "master.m3u8");
        gone.StatusCode.Should().Be(HttpStatusCode.Gone);
        var body = await BodyAsync(gone);
        body["error"]!.GetValue<string>().Should().Be("session_expired");
        body["reason"]!.GetValue<string>().Should().Be("deleted");
        var late = await h.SendAsync(h.Browse.Adult, HttpMethod.Post, Base(session) + "progress", new { positionSeconds = 5, state = "playing" });
        late.StatusCode.Should().Be(HttpStatusCode.Gone);
        (await BodyAsync(late))["reason"]!.GetValue<string>().Should().Be("deleted");
        Snacks.MediaServer.Api.Playback.PlaybackSessionService.QualityOf(new Snacks.MediaServer.Playback.Decisions.PlannedVariant(
            "536", "536p", 1280, 536, 2_000_000, "h264", null, Snacks.MediaServer.Playback.Playlists.VideoRange.Sdr, 24,
            new Snacks.MediaServer.Playback.Ffmpeg.VideoTranscodeSpec { Encoder = "libx264", Width = 1280, Height = 536, Bitrate = 2_000_000, Level = "3.1" }))
            .Should().Be("720", "a 2.39:1 1280×536 rung is the 720 class");
    }

    // Background readers (index builds, probes, subtitle conversions) yield to the transcoder's replace. Stand-in tools are shell
    // scripts (POSIX only).
    [Fact]
    public async Task A_replace_with_only_background_readers_on_the_file_proceeds_at_once()
    {
        // The packet scan (up to 10 min, often after its session ended), the open-GOP probe and subtitle extraction take no
        // ordinary leases: with them a replace or Library Health delete with nothing playing would wait the whole 120 s bound
        // (+ grace) and then move the file while ffprobe still reads it.
        if (OperatingSystem.IsWindows()) return;
        var ffprobe = media.Tool("reader-tools", "ffprobe", "exec sleep 30");
        var ffmpeg  = media.Tool("reader-tools-ffmpeg", "ffmpeg", "exec sleep 30");
        var metadata = media.NewDirectory("reader-metadata");
        await using var h = await AccountsHarness.StartAsync(services: s =>
        {
            s.AddSingleton(new KeyframeIndexOptions { MetadataPathOverride = metadata });
            s.AddSingleton(new VttOptions { MetadataPathOverride = metadata });
            new TestPlaybackBinaries { Ffprobe = ffprobe }.For<KeyframeIndexService>(s);
            new TestPlaybackBinaries { Ffmpeg = ffmpeg }.For<VttService>(s);
        });
        var registry  = h.Services.GetRequiredService<PlaybackLeaseRegistry>();
        var keyframes = h.Services.GetRequiredService<KeyframeIndexService>();
        var vtt       = h.Services.GetRequiredService<VttService>();
        var path = Path.Combine(media.NewDirectory("reader-file"), "Background Read (2019).ts");
        await File.WriteAllBytesAsync(path, new byte[4096]);
        var info = new FileInfo(path);

        var scan = keyframes.ScanAsync(new KeyframeSource(new SourceVersion(61, info.Length, info.LastWriteTimeUtc.Ticks), path, "mpegts", "h264"), CancellationToken.None);
        var file = new LibraryFile { Id = 61, Path = path, Directory = Path.GetDirectoryName(path)!, Size = info.Length, Mtime = info.LastWriteTimeUtc.Ticks,
                                     SubtitleStreamsJson = "[{\"id\":\"e4\",\"source\":\"embedded\",\"index\":4,\"codec\":\"subrip\"}]" };
        var conversion = vtt.GetPathAsync(file, new StoredSubtitleStream { Id = "e4", Source = "embedded", Index = 4, Codec = "subrip" }, CancellationToken.None);
        await EngineTestSupport.WaitUntilAsync(() => registry.LeasesOf(path).Count == 2 && vtt.Running == 1, "a scan and an extraction read the file");

        var watch = Stopwatch.StartNew();
        (await registry.WaitForReleaseAsync(path, TimeSpan.FromMinutes(2)).WaitAsync(TimeSpan.FromSeconds(15))).Should().BeTrue("only background readers held it");
        watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(5), "they stop at once instead of holding the transcoder for the 120 s bound");
        registry.IsLeased(path).Should().BeFalse();
        vtt.Running.Should().Be(0, "the extraction's ffmpeg is gone");
        (await scan).Should().BeNull("the scan stopped");
        await FluentActions.Awaiting(() => conversion).Should().ThrowAsync<SubtitleUnavailableException>();

        // A reader starting while a replace waits for a playback yields at once; the playback keeps the wait going.
        var session = registry.Acquire(path, info.Length, info.LastWriteTimeUtc.Ticks);
        var waiting = registry.WaitForReleaseAsync(path, TimeSpan.FromSeconds(30));
        var late = keyframes.ScanAsync(new KeyframeSource(new SourceVersion(62, info.Length, info.LastWriteTimeUtc.Ticks), path, "mpegts", "h264"), CancellationToken.None);
        (await late.WaitAsync(TimeSpan.FromSeconds(5))).Should().BeNull("a reader that starts during a wait is revoked as it starts");
        waiting.IsCompleted.Should().BeFalse("the playback still holds the file");
        session.Dispose();
        (await waiting.WaitAsync(TimeSpan.FromSeconds(5))).Should().BeTrue();
    }

    private const string Pin = "4826";

    private static string Base(string sessionId) => "/api/media/v1/playback/sessions/" + sessionId + "/";

    private static DateTime Stamp(JsonNode? node) => DateTime.Parse(node!.GetValue<string>(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);

    private static DateTime Now(SessionHarness h) => h.Clock.GetUtcNow().UtcDateTime;

    private static async Task<HttpResponseMessage> ProgressAsync(SessionHarness h, BrowseHarness.Profile profile, string sessionId, double position, string state = "playing")
        => await h.SendAsync(profile, HttpMethod.Post, Base(sessionId) + "progress", new { positionSeconds = position, state });

    private static async Task<string> SessionAsync(SessionHarness h, BrowseHarness.Profile profile, int item, object? deviceProfile = null)
        => (await h.CreateAsync(profile, new { itemId = item, startPositionSeconds = 0, profile = deviceProfile ?? Profiles.Electron }))["sessionId"]!.GetValue<string>();

    /// <summary> A harness whose PIN tokens live <paramref name="pinToken"/> (a renewal extends one only near its end). </summary>
    private async Task<(SessionHarness H, int Movie)> StartWithPinTokensAsync(TimeSpan pinToken, PlaybackSessionOptions? options = null, int maxTokens = 10)
    {
        var h = await SessionHarness.StartAsync(options, s => s.AddSingleton(new PlayerAccountOptions { AccessTokenLifetime = pinToken, MaxAccessTokensPerProfile = maxTokens }));
        var movie = h.Movie();
        await h.UseMediaAsync(movie, media.Get("h264.mkv"));
        return (h, movie);
    }

    /******************************************************************
     *  Preparing versus busy on the wire
     ******************************************************************/

    /// <summary> A harness with a fake producer that never writes, the engine on a test clock and its holds on <paramref name="hold"/>. </summary>
    private static Task<SessionHarness> FakeProducerAsync(FakeChunkExecutor fake, ManualHoldTime hold, Microsoft.Extensions.Logging.ILoggerProvider? logs = null,
                                                         int? slots = null, Func<double>? clock = null)
    {
        var options = new PlaybackEngineOptions
        {
            TickInterval = TimeSpan.FromMilliseconds(40), SingleDemuxDirectStream = false, HoldTime = hold, Clock = clock ?? (() => 1000),
            MaxTranscodeJobsOverride = slots,
        };
        return SessionHarness.StartAsync(services: s =>
        {
            s.AddSingleton<IChunkExecutor>(fake);
            s.AddSingleton(options);
            if (logs != null) s.AddSingleton(logs);
        });
    }

    /// <summary> The session's first video variant's folder (…/video/{variant}/{hash}/) and its first audio rendition's (…/audio/{index}/{hash}/, or null). </summary>
    private static async Task<(string Video, string? Audio)> RenditionRootsAsync(SessionHarness h, string masterUrl)
    {
        var master = await h.TextAsync(h.Browse.Adult, masterUrl);
        var folder = masterUrl[..(masterUrl.LastIndexOf('/') + 1)];
        var variant = master.Split('\n').First(l => l.StartsWith("video/", StringComparison.Ordinal)).Trim();
        var audio = System.Text.RegularExpressions.Regex.Match(master, "URI=\"(audio/[^\"]+/)index\\.m3u8\"");
        return (folder + variant[..(variant.LastIndexOf('/') + 1)], audio.Success ? folder + audio.Groups[1].Value : null);
    }

    private static List<string> StartLines(Snacks.Tests.MediaServer.Realtime.CapturingLoggerProvider logs, string session)
        => logs.Lines.Where(l => l.Contains("Playback start " + session, StringComparison.Ordinal)).ToList();

    private static double StartStep(string line, string name)
    {
        var match = System.Text.RegularExpressions.Regex.Match(line, name + @" ([0-9]+) ms");
        match.Success.Should().BeTrue($"{name} in: {line}");
        return double.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
    }

    private static (int All, int Master, int Video, int Audio) StartCapacity(string line)
    {
        var match = System.Text.RegularExpressions.Regex.Match(line, @"503s before it ([0-9]+) \(master ([0-9]+), video ([0-9]+), audio ([0-9]+)\)");
        match.Success.Should().BeTrue($"the 503 counts in: {line}");
        int At(int group) => int.Parse(match.Groups[group].Value, CultureInfo.InvariantCulture);
        return (At(1), At(2), At(3), At(4));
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

    /******************************************************************
     *  "access" versus "revoked"
     ******************************************************************/

    private static async Task<(string Reason, int EndedAt, int RevokedAt, bool? TokenRevoked)> EndedAsync(EventStreamClient events, string sessionId)
    {
        var ended = await events.NextAsync(f => f.Event == "session.ended" && f.Json!["sessionId"]!.GetValue<string>() == sessionId, TimeSpan.FromSeconds(10));
        ended.Should().NotBeNull($"session.ended for {sessionId}");
        var names = events.All.Select(f => f.Event).ToList();
        var endedAt = events.All.ToList().FindIndex(f => f.Event == "session.ended" && f.Json?["sessionId"]?.GetValue<string>() == sessionId);
        var revokedAt = names.IndexOf("auth.revoked");
        var revoked = ended!.Json!["tokenRevoked"] is { } flag ? flag.GetValue<bool>() : (bool?)null;
        return (ended.Json!["reason"]!.GetValue<string>(), endedAt, revokedAt, revoked);
    }

    /// <summary> A new profile signed in on a device of its own (with its PIN when given). </summary>
    private static async Task<BrowseHarness.Profile> OwnDeviceProfileAsync(SessionHarness h, string username, string? pin = null, bool household = false, string device = "Own device")
    {
        var body = new JsonObject { ["isHouseholdProfile"] = household };
        if (pin != null) body["pin"] = pin;
        var id = (await h.Browse.Accounts.CreatePlayerAsync(username, body))["id"]!.GetValue<int>();
        var login = await h.Browse.Accounts.LoginAsync(username, deviceName: device);
        var token = login.AccessToken ?? await h.Browse.Accounts.TokenAsync(login.RefreshToken, id, pin);
        return new BrowseHarness.Profile(id, token, login.RefreshToken);
    }

    /// <summary> Household profile <paramref name="userId"/> on <paramref name="device"/>'s household device (its refresh token). </summary>
    private static async Task<BrowseHarness.Profile> OnDeviceAsync(SessionHarness h, BrowseHarness.Profile device, int userId, string? pin = null)
        => new(userId, await h.Browse.Accounts.TokenAsync(device.RefreshToken, userId, pin), device.RefreshToken);

    /// <summary> What a client meets after an end, per the hint: <c>POST /auth/token</c> silently, and with the PIN. </summary>
    private sealed record Mint(HttpStatusCode Status, string? Error);

    private static async Task<Mint> MintAsync(SessionHarness h, BrowseHarness.Profile viewer, string? pin)
    {
        var response = await h.Browse.Accounts.SendAsync(HttpMethod.Post, "auth/token", body: new { refreshToken = viewer.RefreshToken, profileId = viewer.UserId, pin });
        var body = await AccountsHarness.JsonAsync(response);
        return new Mint(response.StatusCode, body["error"]?.GetValue<string>());
    }

    /// <summary>
    ///     Plays <paramref name="viewer"/>'s session, applies <paramref name="change"/> while a progress report with the session's token is in
    ///     flight (it passed the gate), and checks, in order: the report's <c>410</c>, <c>session.ended</c>, the <c>auth.revoked</c> behind it,
    ///     and what the mint the hint points at answers. Returns the number of checks made.
    /// </summary>
    private static async Task CheckEndAsync(SessionHarness h, int movie, string label, BrowseHarness.Profile viewer, Func<Task> change, string reason,
                                            bool? pinRequired, string? signedOut, string authRevoked, Mint silent, string? pin = null, Mint? withPin = null)
    {
        var accounts = h.Browse.Accounts;
        var session = await SessionAsync(h, viewer, movie);
        await using var events = await EventStreamClient.OpenAsync(accounts.Host.Client.BaseAddress!, viewer.AccessToken);
        var service = h.Services.GetRequiredService<PlaybackSessionService>();
        service.AfterLeaseRenewed = _ =>
        {
            service.AfterLeaseRenewed = null;
            change().GetAwaiter().GetResult();
        };
        var report = await h.SendAsync(viewer, HttpMethod.Post, Base(session) + "progress", new { positionSeconds = 7, state = "playing" });
        service.AfterLeaseRenewed = null;

        // 1. The in-flight request's 410 (a held request's first word of the end).
        report.StatusCode.Should().Be(HttpStatusCode.Gone, $"{label}: the report in flight");
        var envelope = await AccountsHarness.JsonAsync(report);
        envelope["reason"]!.GetValue<string>().Should().Be(reason, $"{label}: the 410's reason");
        envelope["tokenRevoked"]!.GetValue<bool>().Should().BeTrue($"{label}: the request's own token went with the change");
        Said(envelope, $"{label}: the 410");

        // 2. session.ended, then auth.revoked behind it.
        var ended = await events.NextAsync(f => f.Event == "session.ended" && f.Json!["sessionId"]!.GetValue<string>() == session, TimeSpan.FromSeconds(10));
        ended.Should().NotBeNull($"{label}: session.ended");
        ended!.Json!["reason"]!.GetValue<string>().Should().Be(reason, $"{label}: session.ended's reason");
        ended.Json!["tokenRevoked"]!.GetValue<bool>().Should().BeTrue($"{label}: session.ended's tokenRevoked");
        Said(ended.Json!.AsObject(), $"{label}: session.ended");
        var revoked = await events.NextAsync(f => f.Event == "auth.revoked", TimeSpan.FromSeconds(10));
        revoked.Should().NotBeNull($"{label}: auth.revoked");
        revoked!.Json!["reason"]!.GetValue<string>().Should().Be(authRevoked, $"{label}: auth.revoked's reason");
        var frames = events.All.ToList();
        frames.FindIndex(f => f.Event == "session.ended").Should().BeLessThan(frames.FindIndex(f => f.Event == "auth.revoked"), $"{label}: the end first");

        // 3. The ended session's record (what a later request's 410 is built from) says the same — and so does that 410, to a bearer the end
        //    revoked.
        var (_, record) = h.Sessions.Find(session, viewer.UserId);
        record.Should().NotBeNull($"{label}: the ended session's record");
        record!.PinRequired.Should().Be(pinRequired, $"{label}: the record's pinRequired");
        record.SignedOut.Should().Be(signedOut, $"{label}: the record's signedOut");
        var fromRecord = await ExecuteAsync(h, PlaybackSessionService.SessionExpired(record), PlayerTokenFormat.NewAccessToken());
        fromRecord["tokenRevoked"]!.GetValue<bool>().Should().BeTrue($"{label}: the record's 410 to a bearer that is not valid");
        Said(fromRecord, $"{label}: the record's 410");
        // To a bearer valid now (a client that already signed in again or picked another profile): false, and neither hint.
        var valid = await ExecuteAsync(h, PlaybackSessionService.SessionExpired(record), h.Browse.Adult.AccessToken);
        valid["tokenRevoked"]!.GetValue<bool>().Should().BeFalse($"{label}: the 410 to a valid bearer");
        valid.ContainsKey("signedOut").Should().BeFalse($"{label}: no signedOut beside tokenRevoked: false");
        valid.ContainsKey("pinRequired").Should().BeFalse($"{label}: no pinRequired beside tokenRevoked: false");

        // 4. What the hint promises: signedOut device → every mint 401; profile → 403 forbidden; pinRequired true → the PIN works, false → silently.
        (await MintAsync(h, viewer, null)).Should().Be(silent, $"{label}: the silent mint");
        if (withPin != null) (await MintAsync(h, viewer, pin)).Should().Be(withPin, $"{label}: the mint with the PIN");

        void Said(JsonObject json, string where)
        {
            if (signedOut == null) json.ContainsKey("signedOut").Should().BeFalse($"{where}: no signedOut");
            else json["signedOut"]!.GetValue<string>().Should().Be(signedOut, $"{where}: signedOut");
            if (pinRequired == null) json.ContainsKey("pinRequired").Should().BeFalse($"{where}: no pinRequired");
            else json["pinRequired"]!.GetValue<bool>().Should().Be(pinRequired.Value, $"{where}: pinRequired");
        }
    }

    /// <summary> Executes <paramref name="result"/> as an answer to a request with <paramref name="bearer"/>; its JSON envelope. </summary>
    private static async Task<JsonObject> ExecuteAsync(SessionHarness h, IActionResult result, string bearer)
    {
        var http = new DefaultHttpContext { RequestServices = h.Services };
        http.Request.Headers.Authorization = "Bearer " + bearer;
        http.Response.Body = new MemoryStream();
        await result.ExecuteResultAsync(new ActionContext(http, new RouteData(), new ActionDescriptor()));
        http.Response.StatusCode.Should().Be(StatusCodes.Status410Gone);
        http.Response.Body.Position = 0;
        return JsonNode.Parse(await new StreamReader(http.Response.Body).ReadToEndAsync())!.AsObject();
    }

    private static readonly Mint Ok = new(HttpStatusCode.OK, null);

    private static readonly Mint SignedOutMint = new(HttpStatusCode.Unauthorized, "unauthorized");

    private static readonly Mint Forbidden = new(HttpStatusCode.Forbidden, "forbidden");

    private static readonly Mint PinMint = new(HttpStatusCode.Forbidden, "pin_required");

    private static async Task<double?> StoredAsync(SessionHarness h, int userId, int movie)
    {
        await using var db = h.Browse.Db();
        return (await db.UserItemStates.AsNoTracking().SingleOrDefaultAsync(s => s.PlayerUserId == userId && s.CatalogItemId == movie))?.PositionSeconds;
    }

    /// <summary> Ends the session from inside its next progress report: after its lease was renewed, before its save is decided. </summary>
    private static void EndInFlight(SessionHarness h)
    {
        var service = h.Services.GetRequiredService<PlaybackSessionService>();
        service.AfterLeaseRenewed = renewed =>
        {
            service.AfterLeaseRenewed = null;
            h.Sessions.EndAsync(renewed, PlaybackEndReason.Admin).GetAwaiter().GetResult();   // an end that keeps the profile's version
        };
    }

    /******************************************************************
     *  The held 410 of a client that went away
     ******************************************************************/

    /// <summary> The harness's services, with the request's loggers captured. </summary>
    private sealed class Capturing : IServiceProvider
    {
        private readonly IServiceProvider _inner;
        private readonly Func<Type, object?>? _also;
        private readonly ILoggerFactory _factory;

        public Capturing(IServiceProvider inner, Func<Type, object?>? also = null)
        {
            _inner   = inner;
            _also    = also;
            _factory = LoggerFactory.Create(builder => builder.SetMinimumLevel(LogLevel.Trace).AddProvider(Logs));
        }

        public CapturingLoggerProvider Logs { get; } = new();

        public object? GetService(Type serviceType)
        {
            if (_also?.Invoke(serviceType) is { } given) return given;
            if (serviceType == typeof(ILoggerFactory)) return _factory;
            if (serviceType.IsGenericType && serviceType.GetGenericTypeDefinition() == typeof(ILogger<>))
                return Activator.CreateInstance(typeof(Logger<>).MakeGenericType(serviceType.GetGenericArguments()), _factory);
            return _inner.GetService(serviceType);
        }
    }

    private static async Task<int?> VersionAsync(SessionHarness h, int userId)
    {
        await using var db = h.Browse.Db();
        return await db.PlayerUsers.AsNoTracking().Where(u => u.Id == userId).Select(u => (int?)u.Version).SingleOrDefaultAsync();
    }

    private static PlaybackSession Live(SessionHarness h, BrowseHarness.Profile profile, string session) => h.Sessions.Find(session, profile.UserId).Live!;

    /// <summary> A JSON body whose first bytes go at once and whose rest waits for <paramref name="release"/> (a slow uplink). </summary>
    private sealed class HeldBody(string head, string tail, Task release) : HttpContent
    {
        protected override async Task SerializeToStreamAsync(System.IO.Stream stream, System.Net.TransportContext? context)
        {
            await stream.WriteAsync(Encoding.UTF8.GetBytes(head));
            await stream.FlushAsync();
            await release;
            await stream.WriteAsync(Encoding.UTF8.GetBytes(tail));
        }

        protected override bool TryComputeLength(out long length)
        {
            length = Encoding.UTF8.GetByteCount(head) + Encoding.UTF8.GetByteCount(tail);
            return true;
        }
    }

    /// <summary>
    ///     A progress report sent and stamped by the server (its request began: <see cref="ProgressStartAttribute"/>) whose body is held after
    ///     its first bytes until <see cref="ReleaseAsync"/>.
    /// </summary>
    private sealed class LateReport : IAsyncDisposable
    {
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private HttpClient _client = null!;
        private Task<HttpResponseMessage> _response = null!;

        public static async Task<LateReport> SendAsync(SessionHarness h, BrowseHarness.Profile profile, string session, double position, string state = "paused")
        {
            var late = new LateReport();
            var service = h.Services.GetRequiredService<PlaybackSessionService>();
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            service.ProgressStarted = () =>
            {
                service.ProgressStarted = null;
                started.TrySetResult();
            };
            late._client = new HttpClient { BaseAddress = h.Browse.Accounts.Host.Client.BaseAddress, Timeout = TimeSpan.FromSeconds(60) };
            var request = new HttpRequestMessage(HttpMethod.Post, Base(session) + "progress")
            {
                Content = new HeldBody(FormattableString.Invariant($"{{\"positionSeconds\":{position},"), $"\"state\":\"{state}\"}}", late._release.Task),
            };
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", profile.AccessToken);
            late._response = late._client.SendAsync(request);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10));     // a state wait: the server stamped the request, its body is not whole
            return late;
        }

        /// <summary> Sends the rest of the body; the answer. </summary>
        public async Task<HttpResponseMessage> ReleaseAsync()
        {
            _release.TrySetResult();
            var response = await _response;
            await response.Content.LoadIntoBufferAsync();
            return response;
        }

        public async ValueTask DisposeAsync()
        {
            _release.TrySetResult();
            try { (await _response).Dispose(); }
            catch (Exception) { /* the answer was the test's */ }
            _client.Dispose();
        }
    }

    /******************************************************************
     *  Removing a profile whose sessions play logs no Error
     ******************************************************************/

    /// <summary> A new HOUSEHOLD profile signed in on a device of its own, named <paramref name="device"/>. </summary>
    private static async Task<BrowseHarness.Profile> HouseholdProfileAsync(SessionHarness h, string username, string device)
    {
        var id = (await h.Browse.Accounts.CreatePlayerAsync(username, new JsonObject { ["isHouseholdProfile"] = true }))["id"]!.GetValue<int>();
        var login = await h.Browse.Accounts.LoginAsync(username, deviceName: device);
        var token = login.AccessToken ?? await h.Browse.Accounts.TokenAsync(login.RefreshToken, id);
        return new BrowseHarness.Profile(id, token, login.RefreshToken);
    }

    /// <summary> A new profile signed in on a device of its own; <paramref name="extra"/> adds create fields (e.g. its library list). </summary>
    private static async Task<BrowseHarness.Profile> OwnDeviceProfileWithFieldsAsync(SessionHarness h, string username, JsonObject? extra = null)
    {
        var body = extra ?? new JsonObject();
        body["isHouseholdProfile"] = false;
        var id = (await h.Browse.Accounts.CreatePlayerAsync(username, body))["id"]!.GetValue<int>();
        var login = await h.Browse.Accounts.LoginAsync(username, deviceName: "Own device");
        var token = login.AccessToken ?? await h.Browse.Accounts.TokenAsync(login.RefreshToken, id);
        return new BrowseHarness.Profile(id, token, login.RefreshToken);
    }

    /// <summary> Holds the media database's write lock on a separate, non-pooled connection (SQLite's BEGIN IMMEDIATE). </summary>
    private static SqliteConnection HoldWriteLock(SessionHarness h)
    {
        using var scope = h.Services.CreateScope();
        using var db = scope.ServiceProvider.GetRequiredService<IDbContextFactory<MediaServerDbContext>>().CreateDbContext();
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder(db.Database.GetConnectionString()) { Pooling = false }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "BEGIN IMMEDIATE;";
        command.ExecuteNonQuery();
        return connection;
    }

    /// <summary> Releases the hold after <paramref name="seconds"/> of real time, on its own (never on the test's thread). </summary>
    private static Task ReleaseAfter(SqliteConnection hold, double seconds, Stopwatch since, Action<TimeSpan> released) => Task.Run(async () =>
    {
        await Task.Delay(TimeSpan.FromSeconds(seconds));
        using (var command = hold.CreateCommand())
        {
            command.CommandText = "ROLLBACK;";
            command.ExecuteNonQuery();
        }
        hold.Dispose();
        released(since.Elapsed);
    });

    /// <summary> Starts a played session and returns it live, with the capture's position before its end (shared by the history-write cases). </summary>
    private async Task<(SessionHarness H, PlaybackSession Live, int Movie, CapturingLoggerProvider Capture)> PlayedSessionAsync()
    {
        var capture = new CapturingLoggerProvider();
        var h = await SessionHarness.StartAsync(services: collection => collection.AddSingleton<ILoggerProvider>(capture));
        var movie = h.Movie();
        await h.UseMediaAsync(movie, media.Get("h264.mkv"));
        var id = (await h.CreateAsync(h.Browse.Adult, new { itemId = movie, startPositionSeconds = 0, profile = Profiles.Electron }))["sessionId"]!.GetValue<string>();
        (await h.SendAsync(h.Browse.Adult, HttpMethod.Post, "/api/media/v1/playback/sessions/" + id + "/progress", new { positionSeconds = 12, state = "playing" }))
            .EnsureSuccessStatusCode();
        h.Clock.Advance(TimeSpan.FromSeconds(4));
        return (h, h.Sessions.Find(id, h.Browse.Adult.UserId).Live!, movie, capture);
    }

    private static List<string> HistoryWarnings(CapturingLoggerProvider capture, int from, string reason)
        => capture.Entries.Skip(from).Where(e => e.Level == LogLevel.Warning && e.Text.Contains("Could not write the playback history", StringComparison.Ordinal)
                                                 && e.Text.Contains(reason, StringComparison.Ordinal))
                  .Select(e => e.Text.Length > 300 ? e.Text[..300] : e.Text).ToList();

    [FfmpegFact]
    public async Task Access_changes_end_the_profiles_sessions_access_and_sign_outs_revoked_each_ahead_of_auth_revoked()
    {
        var (h, movie) = await StartMovieAsync();
        await using var _ = h;
        var address = h.Browse.Accounts.Host.Client.BaseAddress!;
        var accounts = h.Browse.Accounts;

        // Every case checks the 410 envelope — asked by whoever can still reach the session after the
        // change (a new sign-in of the profile, with its new PIN or password; a disabled profile once enabled again).
        // And tokenRevoked — on the event and the envelope, and what it promises: a recreate with the token the
        // device held answers 401 when it is true (the client re-authenticates first), 200 when it is false.
        var checkedEnvelopes = 0;
        var checkedRecreates = 0;
        async Task CheckAsync(string label, BrowseHarness.Profile profile, Func<Task> change, string expected, bool streamRevoked,
                              Func<Task<BrowseHarness.Profile>> asker, bool tokenRevoked = true)
        {
            var session = await SessionAsync(h, profile, movie);
            await using var events = await EventStreamClient.OpenAsync(address, profile.AccessToken);
            await change();
            var (reason, endedAt, revokedAt, eventRevoked) = await EndedAsync(events, session);
            reason.Should().Be(expected, label);
            eventRevoked.Should().Be(tokenRevoked, $"{label}: session.ended's tokenRevoked");
            var recreate = await h.SendAsync(profile, HttpMethod.Post, "/api/media/v1/playback/sessions",
                                             new { itemId = movie, startPositionSeconds = 3, profile = Profiles.Electron });
            if (tokenRevoked) recreate.StatusCode.Should().Be(HttpStatusCode.Unauthorized, $"{label}: tokenRevoked — the device's token went with the change");
            else
            {
                recreate.StatusCode.Should().Be(HttpStatusCode.OK, $"{label}: no tokenRevoked — the token still works: recreate at once");
                var again = (await AccountsHarness.JsonAsync(recreate))["sessionId"]!.GetValue<string>();
                (await h.SendAsync(profile, HttpMethod.Delete, Base(again).TrimEnd('/'))).StatusCode.Should().Be(HttpStatusCode.NoContent);
            }
            checkedRecreates++;
            if (streamRevoked)
            {
                (await events.NextAsync(f => f.Event == "auth.revoked", TimeSpan.FromSeconds(10))).Should().NotBeNull($"{label}: auth.revoked");
                endedAt.Should().BeLessThan(events.All.Select(f => f.Event).ToList().IndexOf("auth.revoked"), $"{label}: the end is written ahead of auth.revoked");
            }
            var (_, ended) = h.Sessions.Find(session, profile.UserId);
            PlaybackSessionManager.ReasonName(ended!.Reason).Should().Be(expected, $"{label}: the session's record");
            var owner = await asker();
            var response = await ProgressAsync(h, owner, session, 3);
            response.StatusCode.Should().Be(HttpStatusCode.Gone, label);
            var envelope = await AccountsHarness.JsonAsync(response);
            envelope["error"]!.GetValue<string>().Should().Be("session_expired", label);
            envelope["reason"]!.GetValue<string>().Should().Be(expected, $"{label}: the 410 envelope");
            // The 410 answers for the token it is asked with — the asker's is valid (signed in after the change): false, whatever the end
            // revoked (the end's value would invite a client that had signed in again to do it twice).
            envelope["tokenRevoked"]!.GetValue<bool>().Should().BeFalse($"{label}: the 410 answers for the asker's valid token");
            envelope.ContainsKey("pinRequired").Should().BeFalse($"{label}: pinRequired goes only with tokenRevoked: true");
            checkedEnvelopes++;
        }

        var setPin = await ProfileAsync(h, "access-set-pin");
        await CheckAsync("PIN set", setPin, async () => (await accounts.AdminAsync(HttpMethod.Put, $"/api/media-server/players/{setPin.UserId}/pin", new { pin = Pin })).EnsureSuccessStatusCode(),
                         "access", streamRevoked: true, asker: async () => await DeviceAsync(h, "access-set-pin", setPin.UserId, Pin, "Asker"));
        var clearPin = await ProfileAsync(h, "access-clear-pin", Pin);
        await CheckAsync("PIN removed", clearPin, async () => (await accounts.AdminAsync(HttpMethod.Delete, $"/api/media-server/players/{clearPin.UserId}/pin")).EnsureSuccessStatusCode(),
                         "access", streamRevoked: true, asker: async () => await DeviceAsync(h, "access-clear-pin", clearPin.UserId, null, "Asker"));
        var changePin = await ProfileAsync(h, "access-change-pin", Pin);
        await CheckAsync("PIN changed", changePin, async () => (await accounts.AdminAsync(HttpMethod.Put, $"/api/media-server/players/{changePin.UserId}/pin", new { pin = "9753" })).EnsureSuccessStatusCode(),
                         "access", streamRevoked: true, asker: async () => await DeviceAsync(h, "access-change-pin", changePin.UserId, "9753", "Asker"));
        var limits = await ProfileAsync(h, "access-limits");
        await CheckAsync("rating limit", limits, async () => (await accounts.AdminAsync(HttpMethod.Put, $"/api/media-server/players/{limits.UserId}", new { maxMovieRank = 8 })).EnsureSuccessStatusCode(),
                         "access", streamRevoked: true, asker: async () => await DeviceAsync(h, "access-limits", limits.UserId, null, "Asker"));
        var household = await ProfileAsync(h, "access-household");
        await CheckAsync("household flag", household, async () => (await accounts.AdminAsync(HttpMethod.Put, $"/api/media-server/players/{household.UserId}", new { isHouseholdProfile = true })).EnsureSuccessStatusCode(),
                         "access", streamRevoked: true, asker: async () => await DeviceAsync(h, "access-household", household.UserId, null, "Asker"));
        var disabled = await ProfileAsync(h, "access-disabled");
        await CheckAsync("profile disabled", disabled, async () => (await accounts.AdminAsync(HttpMethod.Put, $"/api/media-server/players/{disabled.UserId}", new { enabled = false })).EnsureSuccessStatusCode(),
                         "access", streamRevoked: true, asker: async () =>
                         {
                             (await accounts.AdminAsync(HttpMethod.Put, $"/api/media-server/players/{disabled.UserId}", new { enabled = true })).EnsureSuccessStatusCode();
                             return await DeviceAsync(h, "access-disabled", disabled.UserId, null, "Asker");
                         });

        // The device's tokens minted for another profile: the profile it left ends "access".
        var first = await ProfileAsync(h, "access-hh-first", extra: new { isHouseholdProfile = true });
        var next = (await accounts.CreatePlayerAsync("access-hh-next", new { isHouseholdProfile = true }))["id"]!.GetValue<int>();
        await CheckAsync("profile switch on the device", first, async () => await accounts.TokenAsync(first.RefreshToken, next), "access", streamRevoked: true,
                         asker: async () => await DeviceAsync(h, "access-hh-first", first.UserId, null, "Asker"));

        // Revocations stay "revoked": stopped from another device, the device's sign-out, a password change, sign out everywhere.
        var stopped = await ProfileAsync(h, "access-stopped");
        var elsewhere = await DeviceAsync(h, "access-stopped", stopped.UserId, null, "Elsewhere");
        await CheckAsync("stopped from another device", stopped, async () =>
        {
            var list = await AccountsHarness.JsonAsync(await h.SendAsync(elsewhere, HttpMethod.Get, "/api/media/v1/me/sessions"));
            foreach (var item in list["items"]!.AsArray())
                (await h.SendAsync(elsewhere, HttpMethod.Delete, "/api/media/v1/me/sessions/" + item!["sessionId"]!.GetValue<string>())).StatusCode.Should().Be(HttpStatusCode.NoContent);
        }, "revoked", streamRevoked: false, asker: () => Task.FromResult(stopped), tokenRevoked: false);
        var signedOut = await ProfileAsync(h, "access-signed-out");
        await CheckAsync("device sign-out", signedOut, async () => (await accounts.SendAsync(HttpMethod.Post, "auth/logout", signedOut.RefreshToken)).EnsureSuccessStatusCode(),
                         "revoked", streamRevoked: true, asker: async () => await DeviceAsync(h, "access-signed-out", signedOut.UserId, null, "Asker"));
        var password = await ProfileAsync(h, "access-password");
        await CheckAsync("password changed", password, async () => (await accounts.AdminAsync(HttpMethod.Put, $"/api/media-server/players/{password.UserId}/password", new { password = "another-horse-8" })).EnsureSuccessStatusCode(),
                         "revoked", streamRevoked: true, asker: async () =>
                         {
                             var login = await accounts.LoginAsync("access-password", "another-horse-8", "Asker");
                             return new BrowseHarness.Profile(password.UserId, login.AccessToken!, login.RefreshToken);
                         });
        var everywhere = await ProfileAsync(h, "access-everywhere");
        await CheckAsync("sign out everywhere", everywhere, async () => (await accounts.AdminAsync(HttpMethod.Post, $"/api/media-server/players/{everywhere.UserId}/sign-out")).EnsureSuccessStatusCode(),
                         "revoked", streamRevoked: true, asker: async () => await DeviceAsync(h, "access-everywhere", everywhere.UserId, null, "Asker"));
        checkedEnvelopes.Should().Be(11, "every case's 410 envelope was read");
        checkedRecreates.Should().Be(11, "every case's recreate with the device's token was tried");

        // A disabled profile's devices are signed out: another profile's session on one of them ends "revoked", its own "access".
        var owner = await ProfileAsync(h, "access-owner", extra: new { isHouseholdProfile = true });
        var guestId = (await accounts.CreatePlayerAsync("access-guest", new { isHouseholdProfile = true }))["id"]!.GetValue<int>();
        var ownSession = await SessionAsync(h, owner, movie);
        var guestOnOwners = new BrowseHarness.Profile(guestId, await accounts.TokenAsync(owner.RefreshToken, guestId), owner.RefreshToken);
        var guestSession = await SessionAsync(h, guestOnOwners, movie);
        h.Sessions.Find(ownSession, owner.UserId).Live.Should().BeNull("the switch ended the owner's session on that device (access)");
        (await accounts.AdminAsync(HttpMethod.Put, $"/api/media-server/players/{owner.UserId}", new { enabled = false })).EnsureSuccessStatusCode();
        await EngineTestSupport.WaitUntilAsync(() => h.Sessions.Find(guestSession, guestId).Ended != null, "the guest's session on the owner's device ends");
        h.Sessions.Find(guestSession, guestId).Ended!.Reason.Should().Be(PlaybackEndReason.Revoked, "its device was signed out");
        h.Sessions.Find(guestSession, guestId).Ended!.TokenRevoked.Should().BeTrue("the signed-out device's tokens went with it");
        h.Sessions.Find(ownSession, owner.UserId).Ended!.Reason.Should().Be(PlaybackEndReason.Access);
        h.Sessions.Find(ownSession, owner.UserId).Ended!.TokenRevoked.Should().BeTrue("the switch deleted the device's tokens for the profile it left");
        (await h.SendAsync(owner, HttpMethod.Post, "/api/media/v1/playback/sessions", new { itemId = movie, startPositionSeconds = 0, profile = Profiles.Electron }))
            .StatusCode.Should().Be(HttpStatusCode.Unauthorized, "the owner's old token is gone");

        // An end no credential can cause says nothing of the token — an administrator's stop answers its 410 without tokenRevoked.
        var stoppedByAdmin = await ProfileAsync(h, "access-admin-stop");
        var adminSession = await SessionAsync(h, stoppedByAdmin, movie);
        (await accounts.AdminAsync(HttpMethod.Delete, "/api/media-server/sessions/" + adminSession)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        var adminEnded = await AccountsHarness.JsonAsync(await ProgressAsync(h, stoppedByAdmin, adminSession, 3));
        adminEnded["reason"]!.GetValue<string>().Should().Be("admin");
        adminEnded.ContainsKey("tokenRevoked").Should().BeFalse("an admin's stop is no credential change: the token is not spoken of");

        // A household flag change resets the profile's devices — another profile's session on one of them ends "access" with its token gone.
        var flagged = await ProfileAsync(h, "access-flag-owner", extra: new { isHouseholdProfile = true });
        var visitorId = (await accounts.CreatePlayerAsync("access-flag-visitor", new { isHouseholdProfile = true }))["id"]!.GetValue<int>();
        var visitor = new BrowseHarness.Profile(visitorId, await accounts.TokenAsync(flagged.RefreshToken, visitorId), flagged.RefreshToken);
        var visitorSession = await SessionAsync(h, visitor, movie);
        (await accounts.AdminAsync(HttpMethod.Put, $"/api/media-server/players/{flagged.UserId}", new { isHouseholdProfile = false })).EnsureSuccessStatusCode();
        await EngineTestSupport.WaitUntilAsync(() => h.Sessions.Find(visitorSession, visitorId).Ended != null, "the visitor's session on the reset device ends");
        h.Sessions.Find(visitorSession, visitorId).Ended!.Reason.Should().Be(PlaybackEndReason.Access, "the device was reset, not signed out");
        h.Sessions.Find(visitorSession, visitorId).Ended!.TokenRevoked.Should().BeTrue("the reset device's tokens, the visitor's included, stopped working");
        (await h.SendAsync(visitor, HttpMethod.Post, "/api/media/v1/playback/sessions", new { itemId = movie, startPositionSeconds = 0, profile = Profiles.Electron }))
            .StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [FfmpegFact]
    public async Task A_save_that_finds_the_profile_changed_under_its_session_ends_it_access_with_its_token_revoked()
    {
        // The credential change raced the session (its publish not seen yet): the save's own check finds the profile's version moved.
        var (h, movie) = await StartMovieAsync();
        await using var _ = h;
        var viewer = await ProfileAsync(h, "access-raced");
        var session = await SessionAsync(h, viewer, movie);
        await using (var db = h.Browse.Db())
        {
            await db.PlayerUsers.Where(u => u.Id == viewer.UserId).ExecuteUpdateAsync(u => u.SetProperty(x => x.Version, x => x.Version + 1));
            // As every version bump does (PlayerRevocations.BumpUserAsync) — the profile's tokens are gone from the
            // database; the gate's cache, not yet told, still lets the request in (the race), and its 410 is answered for that token: revoked.
            await db.PlayerAccessTokens.Where(t => t.PlayerUserId == viewer.UserId).ExecuteDeleteAsync();
        }
        var response = await ProgressAsync(h, viewer, session, 12);
        response.StatusCode.Should().Be(HttpStatusCode.Gone);
        var envelope = await AccountsHarness.JsonAsync(response);
        envelope["reason"]!.GetValue<string>().Should().Be("access", "an access change found by the save");
        envelope["tokenRevoked"]!.GetValue<bool>().Should().BeTrue("the profile's version moved — every token of it stopped working");
        h.Sessions.Find(session, viewer.UserId).Ended!.Reason.Should().Be(PlaybackEndReason.Access);
    }

    [FfmpegFact]
    public async Task A_save_that_finds_the_title_out_of_the_profiles_view_ends_it_access_with_its_token_kept()
    {
        // No credential changed — the title's rating moved above the profile's limit (a metadata refresh): the
        // session ends "access" with tokenRevoked false, and the same token still works (its recreate is answered on its own: not found).
        var (h, movie) = await StartMovieAsync();
        await using var _ = h;
        var viewer = await ProfileAsync(h, "view-out-of-view", extra: new { maxMovieRank = 4 });
        var session = await SessionAsync(h, viewer, movie);
        await using var events = await EventStreamClient.OpenAsync(h.Browse.Accounts.Host.Client.BaseAddress!, viewer.AccessToken);
        await using (var db = h.Browse.Db())
            await db.CatalogItems.Where(i => i.Id == movie).ExecuteUpdateAsync(u => u.SetProperty(x => x.RatingRank, 9));
        var response = await ProgressAsync(h, viewer, session, 12);
        response.StatusCode.Should().Be(HttpStatusCode.Gone);
        var envelope = await AccountsHarness.JsonAsync(response);
        envelope["reason"]!.GetValue<string>().Should().Be("access");
        envelope["tokenRevoked"]!.GetValue<bool>().Should().BeFalse("nothing revoked the profile's token: only the title left its view");
        var (reason, _, _, eventRevoked) = await EndedAsync(events, session);
        reason.Should().Be("access");
        eventRevoked.Should().BeFalse("session.ended says the same");
        (await h.SendAsync(viewer, HttpMethod.Get, "/api/media/v1/me")).StatusCode.Should().Be(HttpStatusCode.OK, "the token still works");
        (await h.SendAsync(viewer, HttpMethod.Post, "/api/media/v1/playback/sessions", new { itemId = movie, startPositionSeconds = 12, profile = Profiles.Electron }))
            .StatusCode.Should().Be(HttpStatusCode.NotFound, "the recreate is refused for the title, not the token");
    }

    /******************************************************************
     *  The 410 answers for the requesting token; pinRequired; serverTime
     ******************************************************************/

    [FfmpegFact]
    public async Task A_pin_set_while_a_pinless_profile_plays_sends_its_player_to_the_pin_pad_and_a_410_to_its_new_token_says_not_revoked()
    {
        // The player's cached hasPin (false) would send it to a doomed recreate and a refused silent refresh before the PIN pad, so
        // session.ended says pinRequired beside tokenRevoked; and a request with the token the player got after the PIN pad is told
        // tokenRevoked: false (true would invite a second sign-in).
        var (h, movie) = await StartMovieAsync();
        await using var _ = h;
        var accounts = h.Browse.Accounts;
        var viewer = await ProfileAsync(h, "pin-pin-set");
        var session = await SessionAsync(h, viewer, movie);
        await using var events = await EventStreamClient.OpenAsync(accounts.Host.Client.BaseAddress!, viewer.AccessToken);
        (await accounts.AdminAsync(HttpMethod.Put, $"/api/media-server/players/{viewer.UserId}/pin", new { pin = Pin })).EnsureSuccessStatusCode();
        var ended = await events.NextAsync(f => f.Event == "session.ended" && f.Json!["sessionId"]!.GetValue<string>() == session, TimeSpan.FromSeconds(10));
        ended!.Json!["reason"]!.GetValue<string>().Should().Be("access");
        ended.Json!["tokenRevoked"]!.GetValue<bool>().Should().BeTrue();
        ended.Json!["pinRequired"]!.GetValue<bool>().Should().BeTrue("the profile has a PIN now: the PIN pad at once");

        // What the player then meets: the old token is gone, a silent sign-in is refused, the PIN signs in.
        (await h.SendAsync(viewer, HttpMethod.Post, "/api/media/v1/playback/sessions", new { itemId = movie, startPositionSeconds = 3, profile = Profiles.Electron }))
            .StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        var silent = await accounts.SendAsync(HttpMethod.Post, "auth/token", body: new { refreshToken = viewer.RefreshToken, profileId = viewer.UserId });
        silent.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await AccountsHarness.JsonAsync(silent))["error"]!.GetValue<string>().Should().Be("pin_required");
        var signedIn = new BrowseHarness.Profile(viewer.UserId, await accounts.TokenAsync(viewer.RefreshToken, viewer.UserId, Pin), viewer.RefreshToken);

        var gone = await ProgressAsync(h, signedIn, session, 3);
        gone.StatusCode.Should().Be(HttpStatusCode.Gone);
        var envelope = await AccountsHarness.JsonAsync(gone);
        envelope["reason"]!.GetValue<string>().Should().Be("access");
        envelope["tokenRevoked"]!.GetValue<bool>().Should().BeFalse("this request's token works — recreate at once, no second sign-in");
        envelope.ContainsKey("pinRequired").Should().BeFalse("pinRequired goes only with tokenRevoked: true");
        var again = await h.SendAsync(signedIn, HttpMethod.Post, "/api/media/v1/playback/sessions", new { itemId = movie, startPositionSeconds = 3, profile = Profiles.Electron });
        again.StatusCode.Should().Be(HttpStatusCode.OK, "the recreate with that token");
    }

    [FfmpegFact]
    public async Task A_report_in_flight_with_the_old_token_when_the_pin_is_set_is_told_its_token_went_and_that_the_pin_is_required()
    {
        // The other side: a request made with the token the change revoked (here a progress report that passed the gate just before the
        // PIN was set) is told tokenRevoked: true, with the end's pinRequired.
        var (h, movie) = await StartMovieAsync();
        await using var _ = h;
        var accounts = h.Browse.Accounts;
        var viewer = await ProfileAsync(h, "report-in-flight");
        var session = await SessionAsync(h, viewer, movie);
        var service = h.Services.GetRequiredService<Snacks.MediaServer.Api.Playback.PlaybackSessionService>();
        service.AfterLeaseRenewed = renewed =>
        {
            service.AfterLeaseRenewed = null;
            accounts.AdminAsync(HttpMethod.Put, $"/api/media-server/players/{viewer.UserId}/pin", new { pin = Pin }).GetAwaiter().GetResult().EnsureSuccessStatusCode();
        };
        var response = await ProgressAsync(h, viewer, session, 7);
        response.StatusCode.Should().Be(HttpStatusCode.Gone);
        var envelope = await AccountsHarness.JsonAsync(response);
        envelope["reason"]!.GetValue<string>().Should().Be("access");
        envelope["tokenRevoked"]!.GetValue<bool>().Should().BeTrue("the request's own token is the one the PIN set revoked");
        envelope["pinRequired"]!.GetValue<bool>().Should().BeTrue();
        (await accounts.MeStatusAsync(viewer.AccessToken)).Should().Be(HttpStatusCode.Unauthorized, "that token is gone");
    }

    [FfmpegFact]
    public async Task A_progress_answer_is_its_own_renewals_even_when_the_clock_and_the_live_lease_move_before_it_is_written_stored_or_not()
    {
        // The clock moves 1 s and another renewal moves the session's live lease after this report's renewal and before its answer — on a
        // stored report and on one that is not stored (less than 2 s after the last save): the answer is still this renewal's.
        var (h, movie) = await StartMovieAsync();
        await using var _ = h;
        var adult = h.Browse.Adult;
        var session = await SessionAsync(h, adult, movie);
        var live = h.Sessions.Find(session, adult.UserId).Live!;
        var lease = h.Sessions.Options.Lease;
        var service = h.Services.GetRequiredService<Snacks.MediaServer.Api.Playback.PlaybackSessionService>();
        foreach (var (label, step, stored) in new[] { ("stored", 5.0, true), ("not stored", 0.5, false) })
        {
            h.Clock.Advance(TimeSpan.FromSeconds(step));
            var renewedAt = Now(h);
            service.AfterLeaseRenewed = renewed =>
            {
                service.AfterLeaseRenewed = null;
                h.Clock.Advance(TimeSpan.FromSeconds(1));
                h.Sessions.Renew(live, 4, Snacks.MediaServer.Playback.Engine.PlaybackClientState.Playing, playing: true);   // the live lease moves on
            };
            var body = await AccountsHarness.JsonAsync(await ProgressAsync(h, adult, session, 4));
            if (!stored) body["stored"]!.GetValue<bool>().Should().BeFalse("less than 2 s after the last save: the answer that writes nothing");
            Stamp(body["serverTime"]).Should().Be(renewedAt, $"{label}: the moment this report's lease was renewed, not when the answer was written");
            Stamp(body["expiresAt"]).Should().Be(renewedAt + lease, $"{label}: this renewal's end, not the live lease's");
            live.ExpiresAt.Should().Be(renewedAt + TimeSpan.FromSeconds(1) + lease, $"{label}: (the live lease did move)");
        }
    }

    [Fact]
    public async Task A_bearer_past_its_expiry_is_not_valid_now_though_its_row_is_still_in_the_database()
    {
        // The 410's tokenRevoked reads the bearer from the database; one past its expiry but not deleted yet must not count as valid (a held
        // request that outlived its token).
        await using var h = await SessionHarness.StartAsync();
        var authenticator = h.Services.GetRequiredService<Snacks.MediaServer.Accounts.PlayerAuthenticator>();
        var token = h.Browse.Adult.AccessToken;
        (await authenticator.IsValidNowAsync(token, CancellationToken.None)).Should().BeTrue();
        h.Clock.Advance(TimeSpan.FromDays(8));                           // past any access token's life (at most 7 days)
        (await authenticator.IsValidNowAsync(token, CancellationToken.None)).Should().BeFalse("expired: a 410 asked with it says tokenRevoked: true");
        await using var db = await h.Services.GetRequiredService<IDbContextFactory<MediaServerDbContext>>().CreateDbContextAsync();
        var hash = Snacks.MediaServer.Accounts.PlayerTokenFormat.Hash(token);
        (await db.PlayerAccessTokens.AnyAsync(row => row.TokenHash == hash)).Should().BeTrue("its row is still there: only its expiry says it is not valid");
    }

    [FfmpegFact]
    public async Task A_progress_answers_server_time_is_the_moment_its_lease_was_renewed_even_when_the_lease_is_saved_meanwhile()
    {
        // serverTime is not the new lease end minus the lease read again: a lease saved between the two would skew that answer.
        var (h, movie) = await StartMovieAsync();
        await using var _ = h;
        var adult = h.Browse.Adult;
        var session = await SessionAsync(h, adult, movie);
        var service = h.Services.GetRequiredService<Snacks.MediaServer.Api.Playback.PlaybackSessionService>();
        service.AfterLeaseRenewed = renewed =>
        {
            service.AfterLeaseRenewed = null;
            h.Sessions.Options.Lease = TimeSpan.FromSeconds(30);           // a lease saved in between
        };
        h.Clock.Advance(TimeSpan.FromSeconds(5));
        var answered = Now(h);
        var body = await AccountsHarness.JsonAsync(await ProgressAsync(h, adult, session, 4));
        Stamp(body["serverTime"]).Should().Be(answered, "the moment the lease was renewed");
        (Stamp(body["expiresAt"]) - Stamp(body["serverTime"])).Should().Be(TimeSpan.FromSeconds(60), "the lease that renewal used");
        h.Sessions.Options.Lease = TimeSpan.FromSeconds(60);
    }

    /******************************************************************
     *  The writer, and what each report wrote
     ******************************************************************/

    [FfmpegFact]
    public async Task Every_progress_answer_says_exactly_what_it_wrote_and_only_session_writes_name_their_session()
    {
        var (h, movie) = await StartMovieAsync();
        await using var _ = h;
        var adult = h.Browse.Adult;
        var published = new List<UserStateChange>();
        h.Services.GetRequiredService<UserStateNotifier>().Changed += published.Add;
        var session = await SessionAsync(h, adult, movie);

        async Task<JsonObject> Report(string label, double position, string state, bool stored)
        {
            published.Clear();
            var response = await ProgressAsync(h, adult, session, position, state);
            response.StatusCode.Should().Be(HttpStatusCode.OK, label);
            var body = await AccountsHarness.JsonAsync(response);
            body["stored"]!.GetValue<bool>().Should().Be(stored, label);
            var serverTime = Stamp(body["serverTime"]);
            serverTime.Should().Be(Now(h), $"{label}: the server's clock");
            Stamp(body["expiresAt"]).Should().Be(serverTime + TimeSpan.FromSeconds(60), $"{label}: the lease from it");
            if (stored)
            {
                var change = published.Should().ContainSingle($"{label}: one userState.changed").Subject;
                change.UserId.Should().Be(adult.UserId, "events go to the profile only");
                var view = (StateChangeView)change.Payload;
                var entry = view.Changed.Single(c => c.Id == movie);
                entry.Writer.Should().NotBeNull($"{label}: a session write").And.Be(new StateWriterView(session));
                view.Changed.Should().OnlyContain(c => c.Writer != null && c.Writer.SessionId == session);
                Stamp(body["lastPlayedAt"]).Should().Be(entry.UserState.LastPlayedAt!.Value, $"{label}: the stamp the event carries");
                JsonSerializer.Serialize(view, PlayerJson.Options).Should().Contain($"\"writer\":{{\"sessionId\":\"{session}\"}}");
            }
            else
            {
                published.Should().BeEmpty($"{label}: nothing written, nothing published");
                body.ContainsKey("lastPlayedAt").Should().BeFalse(label);
            }
            return body;
        }

        await Report("heartbeat", 12, "playing", stored: true);
        await Report("a report 0 s later in the same state", 12.5, "playing", stored: false);
        h.Clock.Advance(TimeSpan.FromSeconds(3));
        await Report("a pause where it last wrote", 12.4, "paused", stored: false);
        h.Clock.Advance(TimeSpan.FromSeconds(3));
        await Report("a seek back below the resume point", 3, "playing", stored: false);
        h.Clock.Advance(TimeSpan.FromSeconds(3));
        await Report("a seek on", 18, "playing", stored: true);
        h.Clock.Advance(TimeSpan.FromSeconds(3));
        await Report("a stop (pause) after it", 19.5, "paused", stored: true);
        h.Clock.Advance(TimeSpan.FromSeconds(3));
        var done = await Report("completion (≥ 90 %)", 22.5, "playing", stored: true);
        done["stored"]!.GetValue<bool>().Should().BeTrue();

        // The DELETE's final position names the session too.
        h.Clock.Advance(TimeSpan.FromSeconds(3));
        var second = await SessionAsync(h, adult, movie);
        published.Clear();
        (await h.SendAsync(adult, HttpMethod.Delete, Base(second).TrimEnd('/') + "?positionSeconds=14")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        ((StateChangeView)published.Single().Payload).Changed.Should().OnlyContain(c => c.Writer == new StateWriterView(second));

        // Every other write kind has none — in its own answer and in its event.
        async Task NoWriter(string label, HttpMethod method, string path, object? body = null)
        {
            published.Clear();
            var response = await h.SendAsync(adult, method, path, body);
            response.IsSuccessStatusCode.Should().BeTrue(label);
            (await response.Content.ReadAsStringAsync()).Should().NotContain("\"writer\"", label);
            published.Should().NotBeEmpty(label);
            published.Select(p => (StateChangeView)p.Payload).SelectMany(v => v.Changed).Should().OnlyContain(c => c.Writer == null, label);
        }
        await NoWriter("PUT state", HttpMethod.Put, $"/api/media/v1/items/{movie}/state", new { positionSeconds = 11 });
        await NoWriter("watched", HttpMethod.Post, $"/api/media/v1/items/{movie}/watched");
        await NoWriter("unwatched", HttpMethod.Delete, $"/api/media/v1/items/{movie}/watched");
        await NoWriter("My List", HttpMethod.Put, $"/api/media/v1/items/{movie}/state", new { inMyList = true });
        await NoWriter("PUT position again", HttpMethod.Put, $"/api/media/v1/items/{movie}/state", new { positionSeconds = 13 });
        await NoWriter("hide from Continue", HttpMethod.Delete, $"/api/media/v1/me/continue/{movie}");

        // A late final position of an ended session names that session.
        var late = await SessionAsync(h, adult, movie);
        (await ProgressAsync(h, adult, late, 12)).StatusCode.Should().Be(HttpStatusCode.OK);
        h.Clock.Advance(TimeSpan.FromSeconds(61));
        await h.Sessions.SweepAsync();
        published.Clear();
        (await h.SendAsync(adult, HttpMethod.Delete, Base(late).TrimEnd('/') + "?positionSeconds=16")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        ((StateChangeView)published.Single().Payload).Changed.Should().OnlyContain(c => c.Writer == new StateWriterView(late), "the tombstone's own write");
    }

    [FfmpegFact]
    public async Task A_save_that_fails_without_ending_the_session_answers_200_stored_false_and_is_logged_and_counted()
    {
        // The title is no longer a movie (a re-match made it something that keeps no position): the save is refused (400 inside, not an
        // access change), the session goes on.
        var (h, movie) = await StartMovieAsync();
        await using var _ = h;
        var adult = h.Browse.Adult;
        var session = await SessionAsync(h, adult, movie);
        await using (var db = h.Browse.Db())
            await db.CatalogItems.Where(i => i.Id == movie).ExecuteUpdateAsync(i => i.SetProperty(x => x.Type, CatalogItemType.Show));
        var before = h.Sessions.ProgressSaveFailures;
        var response = await ProgressAsync(h, adult, session, 12);
        response.StatusCode.Should().Be(HttpStatusCode.OK, "the lease was renewed: the report is answered");
        var body = await AccountsHarness.JsonAsync(response);
        body["stored"]!.GetValue<bool>().Should().BeFalse("nothing was written");
        h.Sessions.ProgressSaveFailures.Should().Be(before + 1);
        var admin = await AccountsHarness.JsonAsync(await h.Browse.Accounts.Client.GetAsync("/api/media-server/sessions"));
        admin["progressSaveFailures"]!.GetValue<long>().Should().Be(before + 1);
        h.Sessions.Find(session, adult.UserId).Live.Should().NotBeNull("a failed save never ends the session");
    }

    /******************************************************************
     *  The lease and the clock
     ******************************************************************/

    [FfmpegFact]
    public async Task The_create_and_the_patch_answers_name_the_configured_lease_and_the_servers_clock()
    {
        var (h, movie) = await StartMovieAsync(new PlaybackSessionOptions { Lease = TimeSpan.FromSeconds(45) });
        await using var _ = h;
        var created = await h.CreateAsync(h.Browse.Adult, new { itemId = movie, startPositionSeconds = 0, profile = Profiles.MseOnly });
        created["leaseSeconds"]!.GetValue<int>().Should().Be(45, "the configured lease, not a literal");
        Stamp(created["serverTime"]).Should().Be(Now(h));
        (Stamp(created["expiresAt"]) - Stamp(created["serverTime"])).Should().Be(TimeSpan.FromSeconds(45));
        h.Clock.Advance(TimeSpan.FromSeconds(5));
        var patch = await h.SendAsync(h.Browse.Adult, HttpMethod.Patch, Base(created["sessionId"]!.GetValue<string>()).TrimEnd('/'), new { maxBitrate = 900_000, positionSeconds = 2 });
        patch.StatusCode.Should().Be(HttpStatusCode.OK);
        var patched = await AccountsHarness.JsonAsync(patch);
        patched["leaseSeconds"]!.GetValue<int>().Should().Be(45);
        Stamp(patched["serverTime"]).Should().Be(Now(h), "the PATCH's own answer time");
        var progress = await AccountsHarness.JsonAsync(await ProgressAsync(h, h.Browse.Adult, created["sessionId"]!.GetValue<string>(), 2));
        (Stamp(progress["expiresAt"]) - Stamp(progress["serverTime"])).Should().Be(TimeSpan.FromSeconds(45), "progress renews by the same lease");
    }

    /******************************************************************
     *  The played version's duration, its planned index, its subtitle codecs
     ******************************************************************/

    [FfmpegFact]
    public async Task UserState_carries_the_duration_of_the_version_the_position_was_saved_in()
    {
        // Two versions: the default (24 s) and a 60 s cut played. The position saved (30 s: past the default's end) belongs to the cut.
        var (h, movie) = await StartMovieAsync();
        await using var _ = h;
        var adult = h.Browse.Adult;
        var cut = await h.AddVersionAsync(movie, media.Get("engine.mkv"));
        int cutDuration;
        await using (var db = h.Browse.Db())
            cutDuration = (int)Math.Round((await db.LibraryFiles.SingleAsync(f => f.Id == cut)).DurationSeconds!.Value * 1000);
        var none = await h.Browse.JsonAsync(adult, $"items/{movie}");
        none["userState"]!["durationSeconds"].Should().BeNull("not in progress: no played version's duration");
        var session = (await h.CreateAsync(adult, new { itemId = movie, versionId = cut, startPositionSeconds = 0, profile = Profiles.Electron }))["sessionId"]!.GetValue<string>();
        (await ProgressAsync(h, adult, session, 30)).StatusCode.Should().Be(HttpStatusCode.OK);
        var detail = await h.Browse.JsonAsync(adult, $"items/{movie}");
        string facts;
        await using (var db = h.Browse.Db())
        {
            var row = await db.UserItemStates.AsNoTracking().SingleAsync(r => r.PlayerUserId == adult.UserId && r.CatalogItemId == movie);
            var links = await db.CatalogItemFiles.AsNoTracking().Where(l => l.CatalogItemId == movie).Select(l => l.LibraryFileId).ToListAsync();
            facts = $"row: position {row.PositionSeconds}, completed {row.Completed}, lastFile {row.LastFileId}; links [{string.Join(",", links)}]; cut {cut}; userState {detail["userState"]!.ToJsonString()}";
        }
        detail["userState"]!["durationSeconds"].Should().NotBeNull(facts);
        ((int)Math.Round(detail["userState"]!["durationSeconds"]!.GetValue<double>() * 1000)).Should().Be(cutDuration, "the version played");
        var list = await h.Browse.JsonAsync(adult, "items?type=movie&take=200");
        var card = list["items"]!.AsArray().Single(i => i!["id"]!.GetValue<int>() == movie)!;
        ((int)Math.Round(card["userState"]!["durationSeconds"]!.GetValue<double>() * 1000)).Should().Be(cutDuration, "/items userState too");
        card["durationSeconds"]!.GetValue<double>().Should().NotBeApproximately(cutDuration / 1000.0, 0.01, "the item's own is the default version's");
        var home = await h.Browse.JsonAsync(adult, "home");
        var continueCard = home["rows"]!.AsArray().Single(r => r!["id"]!.GetValue<string>() == "continue")!["items"]!.AsArray().Single(i => i!["id"]!.GetValue<int>() == movie)!;
        ((int)Math.Round(continueCard["userState"]!["durationSeconds"]!.GetValue<double>() * 1000)).Should().Be(cutDuration);
        // remainingSeconds is an evidence member: only the title's first card on Home writes it — the hero (`featured`) or a row's card;
        // a repeated card names that one in evidenceFrom.
        var firstCard = home["featured"]!.AsArray().Concat(home["rows"]!.AsArray().SelectMany(r => r!["items"]!.AsArray()))
                                         .First(i => i!["id"]!.GetValue<int>() == movie && i["evidenceFrom"] == null)!;
        firstCard["remainingSeconds"].Should().NotBeNull("the first card writes the evidence members");
        firstCard["remainingSeconds"]!.GetValue<double>().Should().BeApproximately(cutDuration / 1000.0 - (30 - PlaybackTestMedia.ProbeContainerStart(media.Get("engine.mkv"))), 0.6,
                                                                               "the time left of the version played, not of the default version");
    }

    [FfmpegFact]
    public async Task A_patch_after_the_first_plays_video_scan_finished_keeps_the_index_its_playback_was_planned_from()
    {
        // With VideoBytesScanWait 1 s, a first play that did not wait for the whole video packet scan plans from the Matroska Cues;
        // the scan ends in the background. A PATCH that changes nothing else keeps that playback — no new stream set, the same master —
        // rather than re-plan from the scan's video-only offsets and swap the renditions. The title's next session plans from the scan.
        await using var h = await SessionHarness.StartAsync(new PlaybackSessionOptions
        {
            SweepInterval = TimeSpan.FromHours(1), ReplacedRenditionGrace = TimeSpan.FromMilliseconds(300), VideoBytesScanWait = TimeSpan.Zero,
        });
        var movie = h.Movie();
        var fileId = await h.UseMediaAsync(movie, media.Get("ds1080.mkv"));
        var session = await h.CreateAsync(h.Browse.Adult, new { itemId = movie, startPositionSeconds = 0, profile = Profiles.Electron });
        session["method"]!.GetValue<string>().Should().Be("directStream");
        var id = session["sessionId"]!.GetValue<string>();
        var masterUrl = session["playbackUrl"]!.GetValue<string>();
        var master = await h.TextAsync(h.Browse.Adult, masterUrl);

        LibraryFile file;
        await using (var db = h.Browse.Db()) file = await db.LibraryFiles.AsNoTracking().SingleAsync(f => f.Id == fileId);
        var keyframes = h.Services.GetRequiredService<Snacks.MediaServer.Playback.Keyframes.KeyframeIndexService>();
        var source = new Snacks.MediaServer.Playback.Keyframes.KeyframeSource(new Snacks.MediaServer.Playback.Keyframes.SourceVersion(file.Id, file.Size, file.Mtime),
            file.Path, file.Container, file.VideoCodec,
            Snacks.MediaServer.Api.Playback.PlaybackSessionService.UnratedCopiedAudio(Snacks.MediaServer.Playback.Decisions.PlaybackSource.From(file)));
        var scanned = await keyframes.VideoBytesAsync(source, TimeSpan.FromSeconds(60), CancellationToken.None);
        scanned.Should().NotBeNull("the scan the create did not wait for ends");
        scanned!.ByteSpan.Should().Be(Snacks.MediaServer.Playback.Keyframes.KeyframeByteSpan.Video);

        var opened = h.Engine.GetMetrics().Counters.SetsOpened;
        var patch = await h.SendAsync(h.Browse.Adult, HttpMethod.Patch, Base(id).TrimEnd('/'), new { positionSeconds = 4 });
        patch.StatusCode.Should().Be(HttpStatusCode.OK, await patch.Content.ReadAsStringAsync());
        h.Engine.GetMetrics().Counters.SetsOpened.Should().Be(opened, "a PATCH that changes nothing else keeps its renditions");
        (await h.TextAsync(h.Browse.Adult, masterUrl)).Should().Be(master);

        var next = await h.CreateAsync(h.Browse.Adult, new { itemId = movie, startPositionSeconds = 0, profile = Profiles.Electron });
        (await h.TextAsync(h.Browse.Adult, next["playbackUrl"]!.GetValue<string>())).Should().NotBe(master, "the next session plans from the scan's offsets");
        (await h.SendAsync(h.Browse.Adult, HttpMethod.Delete, Base(next["sessionId"]!.GetValue<string>()).TrimEnd('/'))).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await h.SendAsync(h.Browse.Adult, HttpMethod.Delete, Base(id).TrimEnd('/'))).StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    [FfmpegFact]
    public async Task A_sessions_subtitle_tracks_name_their_codec()
    {
        var (h, movie) = await StartMovieAsync();
        await using var _ = h;
        var created = await h.CreateAsync(h.Browse.Adult, new { itemId = movie, startPositionSeconds = 0, profile = Profiles.Electron });
        var tracks = created["subtitleTracks"]!.AsArray();
        tracks.Should().NotBeEmpty("the clip carries a SubRip track");
        foreach (var track in tracks)
        {
            var codec = track!["codec"]!.GetValue<string>();
            codec.Should().NotBeNullOrEmpty();
            var version = (await h.Browse.JsonAsync(h.Browse.Adult, $"items/{movie}"))["versions"]!.AsArray()
                .SelectMany(v => v!["subtitles"]!.AsArray()).Single(s => s!["id"]!.GetValue<string>() == track["id"]!.GetValue<string>())!;
            codec.Should().Be(version["codec"]!.GetValue<string>(), "the version's subtitles[].codec");
        }
    }

    /******************************************************************
     *  Over HTTP: the capacity answer's reason, estimate and Retry-After
     ******************************************************************/

    [FfmpegFact]
    public async Task A_segment_and_its_init_answered_503_name_reason_estimate_and_retry_after_on_the_wire_within_the_bound()
    {
        // A fake producer: a one-keyframe film's boundary 28 s in is a "long lead" here (SequentialLeadSeconds 3 s); the run reports its
        // decode position, never writes. Needed now (the session's start), so answered within the 2 s bound. The engine's clock and its
        // holds are the test's (a measured decode speed, no real-time staleness), so the estimate is always there and every check runs.
        var fake = new FakeChunkExecutor();
        var hold = new ManualHoldTime();
        double clock = 1000;
        var options = new Snacks.MediaServer.Playback.Engine.PlaybackEngineOptions
        {
            TickInterval = TimeSpan.FromMilliseconds(40), SegmentWaitTimeout = TimeSpan.FromSeconds(10), NeedNowHoldBound = TimeSpan.FromSeconds(2),
            PreparingAnswerAfter = TimeSpan.FromSeconds(1), SequentialLeadSeconds = 3, SingleDemuxDirectStream = false,
            HoldTime = hold, Clock = () => Volatile.Read(ref clock),
        };
        await using var h = await SessionHarness.StartAsync(services: s =>
        {
            s.AddSingleton<Snacks.MediaServer.Playback.Engine.IChunkExecutor>(fake);
            s.AddSingleton(options);
        });
        var movie = h.Movie();
        await h.UseMediaAsync(movie, media.Get("onekey.mkv"));
        var session = await h.CreateAsync(h.Browse.Adult, new { itemId = movie, startPositionSeconds = 30, profile = Profiles.TranscodeOnly });
        var masterUrl = session["playbackUrl"]!.GetValue<string>();
        var master = await h.TextAsync(h.Browse.Adult, masterUrl);
        var variant = master.Split('\n').First(l => l.Length > 0 && !l.StartsWith('#')).Trim();
        var root = masterUrl[..(masterUrl.LastIndexOf('/') + 1)] + variant[..(variant.LastIndexOf('/') + 1)];
        var playlist = (await h.TextAsync(h.Browse.Adult, root + "index.m3u8")).Split('\n');
        var lengths = playlist.Where(l => l.StartsWith("#EXTINF:", StringComparison.Ordinal)).Select(l => double.Parse(l[8..].Split(',')[0], CultureInfo.InvariantCulture)).ToList();
        var startAt = session["startPositionSeconds"]!.GetValue<double>();
        var n = Enumerable.Range(0, lengths.Count).First(i => lengths.Take(i + 1).Sum() > startAt + 1e-6);
        FakeRun run;
        do run = await fake.NextAsync(TimeSpan.FromSeconds(10));
        while (run.Work.Primary.Kind != Snacks.MediaServer.Playback.Engine.RenditionKind.VideoTranscode);
        run.Work.Sequential.Should().BeTrue("a 28 s lead (more than the 3 s set here)");
        run.Primary.DecodeProgress(run.Work.Plan.Origin + 4);
        Interlocked.Exchange(ref clock, 1001);
        run.Primary.DecodeProgress(run.Work.Plan.Origin + 8);     // 4× its lead
        foreach (var route in new[] { $"{n}.m4s", "init.mp4" })
        {
            var request = h.SendAsync(h.Browse.Adult, HttpMethod.Get, root + route);
            var from = hold.Seconds;
            await hold.SettledAsync(request);
            await hold.StepAsync(1, request);                      // the early mark: the estimate misses the bound's rest
            request.IsCompleted.Should().BeTrue($"{route}: needed now, answered at the early mark — within the 2 s bound");
            (hold.Seconds - from).Should().Be(1);
            var response = await request;
            var text = await response.Content.ReadAsStringAsync();
            response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable, $"{route}: {text}");
            var body = JsonNode.Parse(text)!;
            body["error"]!.GetValue<string>().Should().Be("capacity", route);
            body["reason"]!.GetValue<string>().Should().Be("preparing", route);
            var retry = body["retryAfterSeconds"]!.GetValue<int>();
            response.Headers.RetryAfter!.Delta.Should().Be(TimeSpan.FromSeconds(retry), $"{route}: the header says the body's Retry-After");
            var ready = body["readyInSeconds"]!.GetValue<int>();
            ready.Should().BePositive($"{route}: the lead's measured speed gives an estimate");
            response.Headers.GetValues("X-Snacks-Ready-In").Single().Should().Be(ready.ToString(CultureInfo.InvariantCulture), $"{route}: the header carries the estimate");
            retry.Should().Be(Math.Clamp(ready - 2, 2, 10), $"{route}: Retry-After is the estimate less two seconds");
        }
        (await h.SendAsync(h.Browse.Adult, HttpMethod.Delete, Base(session["sessionId"]!.GetValue<string>()).TrimEnd('/'))).StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    [FfmpegFact]
    public async Task A_per_segment_init_is_the_video_init_on_the_start_line()
    {
        // A cluster rendition records an init per segment (init/{n}.mp4) — the player loads that as its video init: the start line stamps it.
        var logs = new Snacks.Tests.MediaServer.Realtime.CapturingLoggerProvider();
        await using var h = await SessionHarness.StartAsync(services: s => s.AddSingleton<Microsoft.Extensions.Logging.ILoggerProvider>(logs));
        var movie = h.Movie();
        await h.UseMediaAsync(movie, media.Get("h264.mkv"));
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var session = await h.CreateAsync(h.Browse.Adult, new { itemId = movie, startPositionSeconds = 0, profile = Profiles.TranscodeOnly });
        var id = session["sessionId"]!.GetValue<string>();
        var (video, _) = await RenditionRootsAsync(h, session["playbackUrl"]!.GetValue<string>());
        await Task.Delay(300);
        var videoAt = clock.Elapsed.TotalMilliseconds;
        await h.BytesAsync(h.Browse.Adult, video + "init/0.mp4", Retried503.Preparing);
        await h.BytesAsync(h.Browse.Adult, video + "0.m4s", Retried503.Preparing);
        var line = StartLines(logs, id).Should().ContainSingle().Subject;
        StartStep(line, "init").Should().BeGreaterThanOrEqualTo(videoAt - 50, "init/0.mp4 is the video's init");
        (await h.SendAsync(h.Browse.Adult, HttpMethod.Delete, Base(id).TrimEnd('/'))).StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    [FfmpegFact]
    public async Task A_segment_whose_running_chunk_has_not_written_it_by_the_early_mark_is_503_preparing_with_its_estimate_on_the_wire()
    {
        var fake = new FakeChunkExecutor();
        var hold = new ManualHoldTime();
        var logs = new Snacks.Tests.MediaServer.Realtime.CapturingLoggerProvider();
        await using var h = await FakeProducerAsync(fake, hold, logs);
        var movie = h.Movie();
        await h.UseMediaAsync(movie, media.Get("h264.mkv"));
        var session = await h.CreateAsync(h.Browse.Adult, new { itemId = movie, startPositionSeconds = 0, profile = Profiles.TranscodeOnly });
        var masterUrl = session["playbackUrl"]!.GetValue<string>();
        var master = await h.TextAsync(h.Browse.Adult, masterUrl);
        var variant = master.Split('\n').First(l => l.StartsWith("video/", StringComparison.Ordinal)).Trim();
        var root = masterUrl[..(masterUrl.LastIndexOf('/') + 1)] + variant[..(variant.LastIndexOf('/') + 1)];
        var request = h.SendAsync(h.Browse.Adult, HttpMethod.Get, root + "0.m4s");
        FakeRun run;
        do run = await fake.NextAsync(TimeSpan.FromSeconds(10));
        while (run.Work.Primary.Kind != RenditionKind.VideoTranscode);
        run.Work.Sequential.Should().BeFalse();
        await hold.SettledAsync(request);
        for (var i = 0; i < 4; i++) await hold.StepAsync(1, request);
        request.IsCompleted.Should().BeFalse("held to the early mark");
        for (var i = 0; i < 2 && !request.IsCompleted; i++) await hold.StepAsync(1, request);
        request.IsCompleted.Should().BeTrue("answered by the 6 s bound: at the early mark, or at the bound when its estimate fit the rest of it");
        var response = await request;
        var text = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable, text);
        var body = JsonNode.Parse(text)!;
        body["error"]!.GetValue<string>().Should().Be("capacity");
        body["reason"]!.GetValue<string>().Should().Be("preparing", "its chunk runs and makes this segment (never busy at the 6 s bound)");
        var ready = body["readyInSeconds"]!.GetValue<int>();
        response.Headers.GetValues("X-Snacks-Ready-In").Single().Should().Be(ready.ToString(CultureInfo.InvariantCulture));
        response.Headers.RetryAfter!.Delta.Should().Be(TimeSpan.FromSeconds(Math.Clamp(ready - 2, 2, 10)));

        // The segment comes: its start line counts the 503 before it.
        await run.WriteAsync(0);
        (await h.SendAsync(h.Browse.Adult, HttpMethod.Get, root + "0.m4s")).StatusCode.Should().Be(HttpStatusCode.OK);
        var sessionId = session["sessionId"]!.GetValue<string>();
        logs.Lines.Where(l => l.Contains("Playback start " + sessionId, StringComparison.Ordinal)).Should().ContainSingle()
            .Which.Should().Contain("503s before it 1").And.Contain("from local");
        (await h.SendAsync(h.Browse.Adult, HttpMethod.Delete, Base(sessionId).TrimEnd('/'))).StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    [FfmpegFact]
    public async Task The_start_line_stamps_the_videos_init_and_first_byte_never_the_audios_and_counts_every_503_by_kind()
    {
        // hls.js loads the audio rendition's init and first fragment beside (usually before) the video's; the line must not stamp them as
        // the start's "init" and "first media byte" (live, that read 238 ms where the video's first segment came at 1229 ms). Here the
        // audio is fetched first, then — 400 ms later — the video: the line's init and first byte are the video's. Its 503 counts are the
        // retried reads', by kind.
        var logs = new Snacks.Tests.MediaServer.Realtime.CapturingLoggerProvider();
        await using var h = await SessionHarness.StartAsync(services: s => s.AddSingleton<Microsoft.Extensions.Logging.ILoggerProvider>(logs));
        var movie = h.Movie();
        await h.UseMediaAsync(movie, media.Get("h264.mkv"));
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var session = await h.CreateAsync(h.Browse.Adult, new { itemId = movie, startPositionSeconds = 0, profile = Profiles.TranscodeOnly });
        var id = session["sessionId"]!.GetValue<string>();
        var (video, audio) = await RenditionRootsAsync(h, session["playbackUrl"]!.GetValue<string>());
        audio.Should().NotBeNull("a transcoded session has an audio rendition of its own");
        await h.BytesAsync(h.Browse.Adult, audio + "init.mp4", Retried503.Preparing);
        await h.BytesAsync(h.Browse.Adult, audio + "0.m4s", Retried503.Preparing);
        StartLines(logs, id).Should().BeEmpty("the audio's first byte is not the start's");
        await Task.Delay(400);
        var videoAt = clock.Elapsed.TotalMilliseconds;
        await h.BytesAsync(h.Browse.Adult, video + "init.mp4", Retried503.Preparing);
        await h.BytesAsync(h.Browse.Adult, video + "0.m4s", Retried503.Preparing);
        var line = StartLines(logs, id).Should().ContainSingle().Subject;
        StartStep(line, "init").Should().BeGreaterThanOrEqualTo(videoAt - 50, "the video's init, asked 400 ms after the audio was served");
        StartStep(line, "first media byte").Should().BeGreaterThanOrEqualTo(StartStep(line, "init"));
        var (all, master, videos, audios) = StartCapacity(line);
        all.Should().Be(master + videos + audios);
        all.Should().Be(h.CapacityRetryLog.Count, "every retried 503 came before the video's first byte");
        audios.Should().Be(h.CapacityRetryLog.Count(r => r.Url.Contains("/audio/", StringComparison.Ordinal)));
        videos.Should().Be(h.CapacityRetryLog.Count(r => r.Url.Contains("/video/", StringComparison.Ordinal)));
        (await h.SendAsync(h.Browse.Adult, HttpMethod.Delete, Base(id).TrimEnd('/'))).StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    [FfmpegFact]
    public async Task A_masters_503_counts_on_the_start_line_and_a_422_does_not()
    {
        // The master's 503s are counted, and only capacity answers are — never a 422. A Direct Stream
        // master waiting for its Original's init answers 503 preparing at its early mark (counted, as the master's); a rendition that can never
        // be made answers 422 (not a capacity answer: not counted).
        var fake = new FakeChunkExecutor();
        var hold = new ManualHoldTime();
        var logs = new Snacks.Tests.MediaServer.Realtime.CapturingLoggerProvider();
        await using var h = await FakeProducerAsync(fake, hold, logs);
        var movie = h.Movie();
        await h.UseMediaAsync(movie, media.Get("ds1080.mkv"));
        var session = await h.CreateAsync(h.Browse.Adult, new { itemId = movie, startPositionSeconds = 0, profile = Profiles.Electron });
        session["method"]!.GetValue<string>().Should().Be("directStream");
        var id = session["sessionId"]!.GetValue<string>();
        var request = h.SendAsync(h.Browse.Adult, HttpMethod.Get, session["playbackUrl"]!.GetValue<string>());
        FakeRun run;
        do run = await fake.NextAsync(TimeSpan.FromSeconds(10));
        while (run.Work.Primary.Kind != RenditionKind.VideoCopy);
        await hold.SettledAsync(request);
        for (var i = 0; i < 5 && !request.IsCompleted; i++) await hold.StepAsync(1, request);
        (await request).StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        run.Finish(Snacks.MediaServer.Playback.Engine.ChunkOutcome.Unavailable("synthetic: can never be made", 1));
        await EngineTestSupport.WaitUntilAsync(() => h.Engine.GetMetrics().Jobs.All(j => j.Id != run.Work.Id), "the copy run ended unavailable");
        var refused = await h.SendAsync(h.Browse.Adult, HttpMethod.Get, session["playbackUrl"]!.GetValue<string>());
        refused.StatusCode.Should().NotBe(HttpStatusCode.ServiceUnavailable, "the Original can never be made: no capacity answer");
        (await h.SendAsync(h.Browse.Adult, HttpMethod.Delete, Base(id).TrimEnd('/'))).StatusCode.Should().Be(HttpStatusCode.NoContent);
        var line = StartLines(logs, id).Should().ContainSingle().Subject;
        line.Should().Contain("ended with no media served");
        StartCapacity(line).Should().Be((1, 1, 0, 0), "the master's one 503 — and nothing for the answer that was no 503");
    }

    [FfmpegFact]
    public async Task A_head_marks_no_first_byte_the_decision_is_stamped_when_made_and_server_timing_is_in_ms_on_every_create_answer()
    {
        var logs = new Snacks.Tests.MediaServer.Realtime.CapturingLoggerProvider();
        await using var h = await SessionHarness.StartAsync(services: s => s.AddSingleton<Microsoft.Extensions.Logging.ILoggerProvider>(logs));
        var movie = h.Movie();
        await h.UseMediaAsync(movie, media.Get("h264.mkv"));
        var service = h.Services.GetRequiredService<Snacks.MediaServer.Api.Playback.PlaybackSessionService>();

        // A slow decision (300 ms) is stamped where it ends: "decided" is never the create's own arrival.
        service.DecisionFault = () => Thread.Sleep(300);
        var direct = await h.SendAsync(h.Browse.Adult, HttpMethod.Post, "playback/sessions", new { itemId = movie, startPositionSeconds = 0, profile = Profiles.Electron });
        service.DecisionFault = null;
        direct.StatusCode.Should().Be(HttpStatusCode.OK);
        h.Engine.Activity.Should().NotBeNull("the module tracks playback activity");
        h.Engine.Activity!.BusyFor.Should().BeGreaterThan(TimeSpan.FromSeconds(6.5), "a create marks playback starting for 5 s, then 3 s of quiet");
        var timing = direct.Headers.GetValues("Server-Timing").Single();
        timing.Should().MatchRegex(@"^create;dur=[0-9]+\.[0-9]$");
        double.Parse(timing["create;dur=".Length..], CultureInfo.InvariantCulture).Should().BeInRange(300, 10_000, "milliseconds: the create took at least its 300 ms decision");
        var body = await AccountsHarness.JsonAsync(direct);
        body["method"]!.GetValue<string>().Should().Be("directPlay");
        var id = body["sessionId"]!.GetValue<string>();

        // A HEAD on the Direct Play file is no media byte; the first GET is.
        (await h.SendAsync(h.Browse.Adult, HttpMethod.Head, body["playbackUrl"]!.GetValue<string>())).StatusCode.Should().Be(HttpStatusCode.OK);
        StartLines(logs, id).Should().BeEmpty("a HEAD serves no media byte");
        (await h.SendAsync(h.Browse.Adult, HttpMethod.Get, body["playbackUrl"]!.GetValue<string>(), range: "bytes=0-1023")).StatusCode.Should().Be(HttpStatusCode.PartialContent);
        var line = StartLines(logs, id).Should().ContainSingle().Subject;
        StartStep(line, "decided").Should().BeGreaterThanOrEqualTo(300, "the decision's own stamp");
        StartStep(line, "create").Should().BeGreaterThanOrEqualTo(StartStep(line, "decided"));
        (await h.SendAsync(h.Browse.Adult, HttpMethod.Delete, Base(id).TrimEnd('/'))).StatusCode.Should().Be(HttpStatusCode.NoContent);

        // Every answer of the create carries it — a body that is not JSON (refused before the action runs), JSON that is not an object,
        // a missing bearer (the gate's own 401).
        foreach (var (label, content, bearer) in new[]
                 {
                     ("malformed JSON", "{\"itemId\": ", true),
                     ("not an object", "42", true),
                     ("no bearer", "{}", false),
                 })
        {
            using var message = new HttpRequestMessage(HttpMethod.Post, "/api/media/v1/playback/sessions") { Content = new StringContent(content, System.Text.Encoding.UTF8, "application/json") };
            if (bearer) message.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", h.Browse.Adult.AccessToken);
            var answer = await h.Browse.Accounts.Host.Client.SendAsync(message);
            answer.StatusCode.Should().Be(bearer ? HttpStatusCode.BadRequest : HttpStatusCode.Unauthorized, label);
            answer.Headers.TryGetValues("Server-Timing", out var values).Should().BeTrue($"{label}: Server-Timing on a {(int)answer.StatusCode}");
            values!.Single().Should().MatchRegex(@"^create;dur=[0-9]+\.[0-9]$", label);
        }
    }

    [FfmpegFact]
    public async Task A_copied_segment_names_its_producer_local()
    {
        // The contract: every segment whose producer is known names it in X-Snacks-Producer — a Direct Stream's copied video and audio
        // segments are this server's: "local".
        await using var h = await SessionHarness.StartAsync();
        var movie = h.Movie();
        await h.UseMediaAsync(movie, media.Get("ds1080.mkv"));
        var session = await h.CreateAsync(h.Browse.Adult, new { itemId = movie, startPositionSeconds = 0, profile = Profiles.Electron });
        session["method"]!.GetValue<string>().Should().Be("directStream");
        var (video, audio) = await RenditionRootsAsync(h, session["playbackUrl"]!.GetValue<string>());
        foreach (var url in new[] { video + "0.m4s" }.Concat(audio == null ? [] : new[] { audio + "0.m4s" }))
        {
            await h.BytesAsync(h.Browse.Adult, url, Retried503.Preparing);
            var served = await h.SendAsync(h.Browse.Adult, HttpMethod.Get, url);
            served.StatusCode.Should().Be(HttpStatusCode.OK, url);
            served.Headers.GetValues(Snacks.MediaServer.Api.PlaybackController.ProducerHeader).Single().Should().Be("local", url);
        }
        (await h.SendAsync(h.Browse.Adult, HttpMethod.Delete, Base(session["sessionId"]!.GetValue<string>()).TrimEnd('/'))).StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    [FfmpegFact]
    public async Task A_harness_read_that_allows_no_503_fails_at_once_on_a_preparing_answer()
    {
        // Where no 503 may come, even a "preparing" one fails the read at once (a None that retried preparing would pass silently). The
        // producer runs and has not written the segment at its early mark.
        var fake = new FakeChunkExecutor();
        var hold = new ManualHoldTime();
        await using var h = await FakeProducerAsync(fake, hold);
        var movie = h.Movie();
        await h.UseMediaAsync(movie, media.Get("h264.mkv"));
        var session = await h.CreateAsync(h.Browse.Adult, new { itemId = movie, startPositionSeconds = 0, profile = Profiles.TranscodeOnly });
        var (video, _) = await RenditionRootsAsync(h, session["playbackUrl"]!.GetValue<string>());
        var read = h.BytesAsync(h.Browse.Adult, video + "0.m4s", Retried503.None);
        FakeRun run;
        do run = await fake.NextAsync(TimeSpan.FromSeconds(10));
        while (run.Work.Primary.Kind != RenditionKind.VideoTranscode);
        await hold.SettledAsync(read);
        for (var i = 0; i < 6 && !read.IsCompleted; i++) await hold.StepAsync(1, read);
        var failure = await FluentActions.Awaiting(() => read).Should().ThrowAsync<Exception>("None allows no 503 — not even preparing");
        failure.Which.Message.Should().Contain("allows only as None").And.Contain("\"reason\":\"preparing\"");
        h.CapacityRetryLog.Should().ContainSingle().Which.Reason.Should().Be("preparing", "recorded, then refused");
        (await h.SendAsync(h.Browse.Adult, HttpMethod.Delete, Base(session["sessionId"]!.GetValue<string>()).TrimEnd('/'))).StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    [FfmpegFact]
    public async Task A_harness_read_retries_a_running_producers_preparing_and_records_it()
    {
        // The harness's BytesAsync retries what it allows and records each retry: here the producer runs and has not written the segment by
        // the bound — preparing, retried after its Retry-After, then 200 once written. A busy answer would have failed the read at once.
        var fake = new FakeChunkExecutor();
        var hold = new ManualHoldTime();
        await using var h = await FakeProducerAsync(fake, hold);
        var movie = h.Movie();
        await h.UseMediaAsync(movie, media.Get("h264.mkv"));
        var session = await h.CreateAsync(h.Browse.Adult, new { itemId = movie, startPositionSeconds = 0, profile = Profiles.TranscodeOnly });
        var masterUrl = session["playbackUrl"]!.GetValue<string>();
        var master = await h.TextAsync(h.Browse.Adult, masterUrl);
        var variant = master.Split('\n').First(l => l.StartsWith("video/", StringComparison.Ordinal)).Trim();
        var root = masterUrl[..(masterUrl.LastIndexOf('/') + 1)] + variant[..(variant.LastIndexOf('/') + 1)];
        var read = h.BytesAsync(h.Browse.Adult, root + "0.m4s", Retried503.Preparing);
        FakeRun run;
        do run = await fake.NextAsync(TimeSpan.FromSeconds(10));
        while (run.Work.Primary.Kind != RenditionKind.VideoTranscode);
        await hold.SettledAsync(read);
        for (var i = 0; i < 6 && h.CapacityRetries == 0; i++) await hold.StepAsync(1, read);
        await EngineTestSupport.WaitUntilAsync(() => h.CapacityRetries == 1, "the 503 was retried");
        await run.WriteAsync(0);
        (await read).Should().NotBeEmpty();
        h.CapacityRetryLog.Should().ContainSingle().Which.Reason.Should().Be("preparing");
        (await h.SendAsync(h.Browse.Adult, HttpMethod.Delete, Base(session["sessionId"]!.GetValue<string>()).TrimEnd('/'))).StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    [FfmpegFact]
    public async Task A_harness_read_that_allows_only_preparing_fails_at_once_on_a_busy_answer_and_records_it()
    {
        // The other side: one transcode slot, taken by session A's chunk (its request is held, its file never written); session B's first
        // segment has no producer that can run — busy at the 6 s bound. A read allowing only preparing must fail at that answer, at once
        // (a harness that retried every capacity 503 silently would let a wrong busy pass unnoticed).
        var fake = new FakeChunkExecutor();
        var hold = new ManualHoldTime();
        await using var h = await FakeProducerAsync(fake, hold, slots: 1);
        var a = h.Movie();
        var b = h.Movie(1);
        await h.UseMediaAsync(a, media.Get("h264.mkv"));
        await h.UseMediaAsync(b, media.Get("h264.mkv"));
        async Task<(string Root, string SessionId)> OpenAsync(int item)
        {
            var session = await h.CreateAsync(h.Browse.Adult, new { itemId = item, startPositionSeconds = 0, profile = Profiles.TranscodeOnly });
            var masterUrl = session["playbackUrl"]!.GetValue<string>();
            var master = await h.TextAsync(h.Browse.Adult, masterUrl);
            var variant = master.Split('\n').First(l => l.StartsWith("video/", StringComparison.Ordinal)).Trim();
            return (masterUrl[..(masterUrl.LastIndexOf('/') + 1)] + variant[..(variant.LastIndexOf('/') + 1)], session["sessionId"]!.GetValue<string>());
        }
        var (rootA, sessionA) = await OpenAsync(a);
        var heldA = h.SendAsync(h.Browse.Adult, HttpMethod.Get, rootA + "0.m4s");
        FakeRun run;
        do run = await fake.NextAsync(TimeSpan.FromSeconds(10));
        while (run.Work.Primary.Kind != RenditionKind.VideoTranscode);
        var (rootB, sessionB) = await OpenAsync(b);
        var readB = h.BytesAsync(h.Browse.Adult, rootB + "0.m4s", Retried503.Preparing);
        await hold.SettledAsync(readB);
        for (var i = 0; i < 8 && !readB.IsCompleted; i++) await hold.StepAsync(1, readB);
        (await Task.WhenAny(readB, Task.Delay(TimeSpan.FromSeconds(30)))).Should().BeSameAs(readB, "the read ends at the first answer it does not allow");
        var failure = await FluentActions.Awaiting(() => readB).Should().ThrowAsync<Exception>();
        failure.Which.Message.Should().Contain("allows only as Preparing").And.Contain("\"reason\":\"busy\"");
        h.CapacityRetryLog.Should().ContainSingle().Which.Reason.Should().Be("busy", "recorded before it failed");
        run.Token.IsCancellationRequested.Should().BeFalse("session A's chunk kept the slot (B did not preempt it)");
        await run.WriteAsync(0);
        (await heldA).StatusCode.Should().BeOneOf(HttpStatusCode.OK, HttpStatusCode.ServiceUnavailable);
        foreach (var id in new[] { sessionA, sessionB })
            (await h.SendAsync(h.Browse.Adult, HttpMethod.Delete, Base(id).TrimEnd('/'))).StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    [FfmpegFact]
    public async Task A_direct_stream_master_waiting_for_its_originals_init_answers_preparing_as_the_init_did_not_busy()
    {
        // The master waits for the Original's init (its copy run writes it with its first output). The init is preparing — its run runs — and
        // the master's 503 keeps that reason, never busy.
        var fake = new FakeChunkExecutor();
        var hold = new ManualHoldTime();
        await using var h = await FakeProducerAsync(fake, hold);
        var movie = h.Movie();
        await h.UseMediaAsync(movie, media.Get("ds1080.mkv"));
        var session = await h.CreateAsync(h.Browse.Adult, new { itemId = movie, startPositionSeconds = 0, profile = Profiles.Electron });
        session["method"]!.GetValue<string>().Should().Be("directStream");
        var request = h.SendAsync(h.Browse.Adult, HttpMethod.Get, session["playbackUrl"]!.GetValue<string>());
        FakeRun run;
        do run = await fake.NextAsync(TimeSpan.FromSeconds(10));
        while (run.Work.Primary.Kind != RenditionKind.VideoCopy);
        await hold.SettledAsync(request);
        for (var i = 0; i < 5 && !request.IsCompleted; i++) await hold.StepAsync(1, request);
        var response = await request;
        var text = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable, text);
        JsonNode.Parse(text)!["reason"]!.GetValue<string>().Should().Be("preparing", "the master says what its init answered");
        hold.Seconds.Should().Be(5, "answered at the early mark: the copy run's time is unknown (no copy measured yet)");
        response.Headers.RetryAfter!.Delta.Should().Be(TimeSpan.FromSeconds(1), "no estimate: asked again after 1 s");
        (await h.SendAsync(h.Browse.Adult, HttpMethod.Delete, Base(session["sessionId"]!.GetValue<string>()).TrimEnd('/'))).StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    [FfmpegFact]
    public async Task A_direct_stream_masters_preparing_answer_carries_its_inits_estimate_once_copy_runs_were_measured()
    {
        // The master's 503 says what the Original's init answered — its reason and, when known, its estimate in the header as on
        // a segment. A first title's copy run wrote its first segment 8 s after it started; a second title's master, answered while its copy
        // run has not written yet, carries that run's estimate (8 s less the time gone) in the body and in X-Snacks-Ready-In.
        var fake = new FakeChunkExecutor();
        var hold = new ManualHoldTime();
        await using var h = await FakeProducerAsync(fake, hold, clock: () => 1000 + hold.Seconds);
        var first = h.Movie();
        var second = h.Movie(1);
        await h.UseMediaAsync(first, media.Get("ds1080.mkv"));
        await h.UseMediaAsync(second, media.Get("ds1080multi.mkv"));
        async Task<(string SessionId, Task<HttpResponseMessage> Master, FakeRun Run)> OpenAsync(int item)
        {
            var session = await h.CreateAsync(h.Browse.Adult, new { itemId = item, startPositionSeconds = 0, profile = Profiles.Electron });
            session["method"]!.GetValue<string>().Should().Be("directStream");
            var master = h.SendAsync(h.Browse.Adult, HttpMethod.Get, session["playbackUrl"]!.GetValue<string>());
            FakeRun run;
            do run = await fake.NextAsync(TimeSpan.FromSeconds(10));
            while (run.Work.Primary.Kind != RenditionKind.VideoCopy);
            return (session["sessionId"]!.GetValue<string>(), master, run);
        }
        async Task<(HttpResponseMessage Response, JsonNode Body)> AnsweredAsync(Task<HttpResponseMessage> master)
        {
            await hold.SettledAsync(master);
            for (var i = 0; i < 10 && !master.IsCompleted; i++) await hold.StepAsync(1, master);
            var response = await master;
            var text = await response.Content.ReadAsStringAsync();
            response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable, text);
            return (response, JsonNode.Parse(text)!);
        }

        var (session1, master1, run1) = await OpenAsync(first);
        var (unmeasured, body1) = await AnsweredAsync(master1);
        body1["reason"]!.GetValue<string>().Should().Be("preparing");
        unmeasured.Headers.Contains(Snacks.MediaServer.Api.PlaybackController.ReadyInHeader).Should().BeFalse("no copy run measured yet: no estimate");
        hold.Advance(8 - hold.Seconds);
        await run1.WriteAsync(0);
        (await h.SendAsync(h.Browse.Adult, HttpMethod.Delete, Base(session1).TrimEnd('/'))).StatusCode.Should().Be(HttpStatusCode.NoContent);

        var (session2, master2, run2) = await OpenAsync(second);
        var startedAt = hold.Seconds;
        var (estimated, body2) = await AnsweredAsync(master2);
        body2["reason"]!.GetValue<string>().Should().Be("preparing", "its copy run runs");
        var readyIn = body2["readyInSeconds"]!.GetValue<int>();
        readyIn.Should().Be((int)Math.Ceiling(8 - (hold.Seconds - startedAt)), "copy runs' first segment took 8 s");
        readyIn.Should().BePositive();
        estimated.Headers.GetValues(Snacks.MediaServer.Api.PlaybackController.ReadyInHeader).Should().ContainSingle()
                 .Which.Should().Be(readyIn.ToString(CultureInfo.InvariantCulture), "the init's estimate on the wire, as on a segment");
        run2.Cancelled.Should().BeFalse();
        (await h.SendAsync(h.Browse.Adult, HttpMethod.Delete, Base(session2).TrimEnd('/'))).StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    /******************************************************************
     *  An episode's writer; the default lease
     ******************************************************************/

    [FfmpegFact]
    public async Task An_episodes_progress_names_its_session_on_the_episode_its_season_and_its_show()
    {
        await using var h = await SessionHarness.StartAsync();
        var episode = h.Browse.Catalog.OfType(CatalogItemType.Episode).First(e => e.Available);
        await h.UseMediaAsync(episode.Id, media.Get("h264.mkv"));
        var published = new List<UserStateChange>();
        h.Services.GetRequiredService<UserStateNotifier>().Changed += published.Add;
        var session = await SessionAsync(h, h.Browse.Adult, episode.Id);
        published.Clear();
        var answer = await AccountsHarness.JsonAsync(await ProgressAsync(h, h.Browse.Adult, session, 12));
        answer["stored"]!.GetValue<bool>().Should().BeTrue();
        var view = (StateChangeView)published.Should().ContainSingle().Subject.Payload;
        view.Changed.Select(c => c.Id).Should().Contain([episode.Id, episode.ParentId!.Value, episode.GrandparentId!.Value], "the episode, its season and its show");
        view.Changed.Should().OnlyContain(c => c.Writer == new StateWriterView(session), "every entry of the write names the session");
        JsonSerializer.Serialize(view, PlayerJson.Options).Split($"\"writer\":{{\"sessionId\":\"{session}\"}}").Length.Should().Be(view.Changed.Count + 1);
    }

    [FfmpegFact]
    public async Task On_the_default_options_the_session_answers_name_the_60_s_lease()
    {
        // The configured-lease test sets 45 s; a lease of 60 s or more is where TimeSpan.Seconds and TotalSeconds part (60 s → 0).
        await using var h = await SessionHarness.StartAsync();
        var movie = h.Movie();
        await h.UseMediaAsync(movie, media.Get("h264.mkv"));
        var created = await h.CreateAsync(h.Browse.Adult, new { itemId = movie, startPositionSeconds = 0, profile = Profiles.MseOnly });
        created["leaseSeconds"]!.GetValue<int>().Should().Be(60, "the default lease");
        (Stamp(created["expiresAt"]) - Stamp(created["serverTime"])).Should().Be(TimeSpan.FromSeconds(60));
        var patch = await h.SendAsync(h.Browse.Adult, HttpMethod.Patch, Base(created["sessionId"]!.GetValue<string>()).TrimEnd('/'), new { maxBitrate = 900_000, positionSeconds = 2 });
        (await AccountsHarness.JsonAsync(patch))["leaseSeconds"]!.GetValue<int>().Should().Be(60);
    }

    /******************************************************************
     *  F: the start timeline line (one Information line per session)
     ******************************************************************/

    [FfmpegFact]
    public async Task Each_session_writes_one_start_timeline_line_with_its_steps_in_order_and_no_token()
    {
        var logs = new Snacks.Tests.MediaServer.Realtime.CapturingLoggerProvider();
        await using var h = await SessionHarness.StartAsync(services: s => s.AddSingleton<Microsoft.Extensions.Logging.ILoggerProvider>(logs));
        var movie = h.Movie();
        await h.UseMediaAsync(movie, media.Get("h264.mkv"));
        List<string> Lines(string session) => logs.Lines.Where(l => l.Contains("Playback start " + session, StringComparison.Ordinal)).ToList();
        static double Step(string line, string name)
        {
            var match = System.Text.RegularExpressions.Regex.Match(line, name + @" ([0-9]+) ms");
            match.Success.Should().BeTrue($"{name} in: {line}");
            return double.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
        }

        // Direct Play: the create, then the first range is its first media byte.
        var direct = await h.CreateAsync(h.Browse.Adult, new { itemId = movie, startPositionSeconds = 0, profile = Profiles.Electron });
        direct["method"]!.GetValue<string>().Should().Be("directPlay");
        var directId = direct["sessionId"]!.GetValue<string>();
        Lines(directId).Should().BeEmpty("nothing served yet");
        (await h.SendAsync(h.Browse.Adult, HttpMethod.Get, direct["playbackUrl"]!.GetValue<string>(), range: "bytes=0-1023")).StatusCode.Should().Be(HttpStatusCode.PartialContent);
        (await h.SendAsync(h.Browse.Adult, HttpMethod.Get, direct["playbackUrl"]!.GetValue<string>(), range: "bytes=1024-2047")).StatusCode.Should().Be(HttpStatusCode.PartialContent);
        var line = Lines(directId).Should().ContainSingle("one line per session, at its first media byte").Subject;
        line.Should().StartWith("Information ").And.Contain("(DirectPlay)").And.Contain("master -").And.Contain("init -");
        Step(line, "first media byte").Should().BeGreaterThanOrEqualTo(Step(line, "create"));

        // Transcode: create → master → init → first segment, in that order.
        var hls = await h.CreateAsync(h.Browse.Adult, new { itemId = movie, startPositionSeconds = 0, profile = Profiles.TranscodeOnly });
        var hlsId = hls["sessionId"]!.GetValue<string>();
        var masterUrl = hls["playbackUrl"]!.GetValue<string>();
        var master = await h.TextAsync(h.Browse.Adult, masterUrl);
        var variant = master.Split('\n').First(l => l.StartsWith("video/", StringComparison.Ordinal)).Trim();
        var root = masterUrl[..(masterUrl.LastIndexOf('/') + 1)] + variant[..(variant.LastIndexOf('/') + 1)];
        await h.BytesAsync(h.Browse.Adult, root + "init.mp4", Retried503.Preparing);
        await h.BytesAsync(h.Browse.Adult, root + "0.m4s", Retried503.Preparing);
        line = Lines(hlsId).Should().ContainSingle().Subject;
        line.Should().Contain("(Transcode)").And.Contain("from local");
        var steps = new[] { "decided", "create", "master", "init", "first media byte" }.Select(name => Step(line, name)).ToList();
        steps.Should().BeInAscendingOrder("each step after the one before");

        // A session that ends with nothing served writes its line at its end. The create answer names the server's own time.
        var created = await h.SendAsync(h.Browse.Adult, HttpMethod.Post, "playback/sessions", new { itemId = movie, startPositionSeconds = 0, profile = Profiles.TranscodeOnly });
        created.StatusCode.Should().Be(HttpStatusCode.OK);
        created.Headers.GetValues("Server-Timing").Single().Should().MatchRegex(@"^create;dur=[0-9]+\.[0-9]$");
        var idle = await AccountsHarness.JsonAsync(created);
        var idleId = idle["sessionId"]!.GetValue<string>();
        (await h.SendAsync(h.Browse.Adult, HttpMethod.Delete, Base(idleId).TrimEnd('/'))).StatusCode.Should().Be(HttpStatusCode.NoContent);
        Lines(idleId).Should().ContainSingle().Which.Should().Contain("ended with no media served").And.Contain("first media byte -");

        // No secret and no profile data in any of them.
        foreach (var text in Lines(directId).Concat(Lines(hlsId)).Concat(Lines(idleId)))
        {
            text.Should().NotContain(h.Browse.Adult.AccessToken).And.NotContain(h.Browse.Adult.RefreshToken).And.NotContain("Movie ");
            text.Should().NotContain(media.Get("h264.mkv"));
        }
        foreach (var s in new[] { directId, hlsId }) await h.SendAsync(h.Browse.Adult, HttpMethod.Delete, Base(s).TrimEnd('/'));
        Lines(directId).Should().ContainSingle("ending after its first byte writes no second line");
    }

    /******************************************************************
     *  Text tracks that read the same keep apart
     ******************************************************************/

    [FfmpegFact]
    public async Task Every_member_of_a_subtitle_label_clash_is_told_apart_by_format_and_then_by_its_title()
    {
        // Suffixing the format inside the loop over the list it changes would leave the last member of a clash its bare label, and two
        // English ASS tracks would both read "English · ASS".
        await using var h = await SessionHarness.StartAsync();
        var movie = h.Movie();
        await h.UseMediaAsync(movie, media.Get("ass-two.mkv"));
        var session = await h.CreateAsync(h.Browse.Adult, new { itemId = movie, startPositionSeconds = 0, profile = Profiles.Electron });
        var labels = session["subtitleTracks"]!.AsArray().Select(t => t!["label"]!.GetValue<string>()).ToList();
        labels.Should().Equal("English · ASS · Signs", "English · ASS · Full", "English · SRT", "French");
        labels.Should().OnlyHaveUniqueItems();
    }

    /******************************************************************
     *  The first-play scan wait, by its behaviour (not only the option's default)
     ******************************************************************/

    [FfmpegFact]
    public async Task A_first_direct_stream_play_does_not_wait_for_a_video_scan_it_predicts_takes_2_s_and_plans_from_the_container()
    {
        // The read rate assumed here makes the clip's one-time video packet scan a predicted 2 s: more than the 1 s a first play waits,
        // so the create plans from the Matroska Cues and the scan finishes for the title's next session. Under a 3 s wait the first
        // create would have waited for the scan and planned from it.
        var path = media.Get("ds1080.mkv");
        var size = new FileInfo(path).Length;
        await using var h = await SessionHarness.StartAsync(services: s => s.AddSingleton(new KeyframeIndexOptions { AssumedScanBytesPerSecond = size / 2.0 }));
        new PlaybackSessionOptions().VideoBytesScanWait.Should().Be(TimeSpan.FromSeconds(1));
        var movie = h.Movie();
        var fileId = await h.UseMediaAsync(movie, path);
        var first = await h.CreateAsync(h.Browse.Adult, new { itemId = movie, startPositionSeconds = 0, profile = Profiles.Electron });
        first["method"]!.GetValue<string>().Should().Be("directStream");
        var firstMaster = await h.TextAsync(h.Browse.Adult, first["playbackUrl"]!.GetValue<string>());

        LibraryFile file;
        await using (var db = h.Browse.Db()) file = await db.LibraryFiles.AsNoTracking().SingleAsync(f => f.Id == fileId);
        var keyframes = h.Services.GetRequiredService<KeyframeIndexService>();
        var source = new KeyframeSource(new SourceVersion(file.Id, file.Size, file.Mtime), file.Path, file.Container, file.VideoCodec,
            Snacks.MediaServer.Api.Playback.PlaybackSessionService.UnratedCopiedAudio(Snacks.MediaServer.Playback.Decisions.PlaybackSource.From(file)));
        (await keyframes.VideoBytesAsync(source, TimeSpan.FromSeconds(60), CancellationToken.None))!.ByteSpan.Should().Be(KeyframeByteSpan.Video, "the scan ran on");
        var next = await h.CreateAsync(h.Browse.Adult, new { itemId = movie, startPositionSeconds = 0, profile = Profiles.Electron });
        var nextMaster = await h.TextAsync(h.Browse.Adult, next["playbackUrl"]!.GetValue<string>());
        nextMaster.Should().NotBe(firstMaster, "the first create did not wait for the scan: it planned from the container, the next one from the scan");
    }

    // An end that left the session's device unable to mint a token for its profile says so — signedOut: "device" (the device's
    // sign-in ended) or "profile" (the device may no longer use the profile) — on session.ended and the 410, beside tokenRevoked: true,
    // and never says pinRequired there; every other credential end keeps pinRequired. A PIN removed while playing: the silent mint works.
    [FfmpegFact]
    public async Task Each_end_reason_sends_its_client_to_the_pin_pad_a_silent_mint_sign_in_or_the_picker_and_that_mint_answers_so()
    {
        var (h, movie) = await StartMovieAsync();
        await using var _ = h;
        var accounts = h.Browse.Accounts;
        async Task Admin(HttpMethod method, string path, object? body = null) => (await accounts.AdminAsync(method, path, body)).EnsureSuccessStatusCode();

        // The profile's own changes, its own device: the device stays signed in — the usual pinRequired.
        var pinSet = await OwnDeviceProfileAsync(h, "end-pin-set");
        await CheckEndAsync(h, movie, "PIN set", pinSet, () => Admin(HttpMethod.Put, $"/api/media-server/players/{pinSet.UserId}/pin", new { pin = Pin }),
                            "access", true, null, "profile", PinMint, Pin, Ok);
        var limitsNoPin = await OwnDeviceProfileAsync(h, "end-limits-no-pin");
        await CheckEndAsync(h, movie, "rating limit, no PIN", limitsNoPin, () => Admin(HttpMethod.Put, $"/api/media-server/players/{limitsNoPin.UserId}", new { maxMovieRank = 8 }),
                            "access", false, null, "profile", Ok);
        var limits = await OwnDeviceProfileAsync(h, "end-limits", Pin);
        await CheckEndAsync(h, movie, "rating limit, PIN profile", limits, () => Admin(HttpMethod.Put, $"/api/media-server/players/{limits.UserId}", new { maxMovieRank = 8 }),
                            "access", true, null, "profile", PinMint, Pin, Ok);
        var flagOwn = await OwnDeviceProfileAsync(h, "end-flag-own", household: true);
        await CheckEndAsync(h, movie, "household flag removed, own device", flagOwn,
                            () => Admin(HttpMethod.Put, $"/api/media-server/players/{flagOwn.UserId}", new { isHouseholdProfile = false }),
                            "access", false, null, "profile", Ok);

        // The profile's own device signed out — signedOut device, no pinRequired, and the PIN cannot help (401 both ways).
        var password = await OwnDeviceProfileAsync(h, "end-password", Pin);
        await CheckEndAsync(h, movie, "password changed, own device", password,
                            () => Admin(HttpMethod.Put, $"/api/media-server/players/{password.UserId}/password", new { password = "another-horse-8" }),
                            "revoked", null, "device", "device", SignedOutMint, Pin, SignedOutMint);
        var everywhere = await OwnDeviceProfileAsync(h, "end-everywhere", Pin);
        await CheckEndAsync(h, movie, "sign out everywhere, own device", everywhere,
                            () => Admin(HttpMethod.Post, $"/api/media-server/players/{everywhere.UserId}/sign-out"),
                            "revoked", null, "device", "device", SignedOutMint, Pin, SignedOutMint);
        var disabled = await OwnDeviceProfileAsync(h, "end-disabled", Pin);
        await CheckEndAsync(h, movie, "disabled, own device", disabled,
                            () => Admin(HttpMethod.Put, $"/api/media-server/players/{disabled.UserId}", new { enabled = false }),
                            "access", null, "device", "device", SignedOutMint, Pin, SignedOutMint);
        var adminRevoke = await OwnDeviceProfileAsync(h, "end-admin-revoke", Pin, device: "Revoked device");
        await CheckEndAsync(h, movie, "the device signed out by the administrator", adminRevoke, async () =>
        {
            var list = await AccountsHarness.JsonAsync(await accounts.AdminAsync(HttpMethod.Get, $"/api/media-server/players/{adminRevoke.UserId}/devices"));
            var id = list["items"]!.AsArray().Single(d => d!["name"]!.GetValue<string>() == "Revoked device")!["id"]!.GetValue<int>();
            await Admin(HttpMethod.Delete, $"/api/media-server/players/{adminRevoke.UserId}/devices/{id}");
        }, "revoked", null, "device", "device", SignedOutMint, Pin, SignedOutMint);
        var logout = await OwnDeviceProfileAsync(h, "end-logout");
        await CheckEndAsync(h, movie, "the device's own sign-out", logout,
                            async () => (await accounts.SendAsync(HttpMethod.Post, "auth/logout", logout.RefreshToken)).EnsureSuccessStatusCode(),
                            "revoked", null, "device", "device", SignedOutMint);
        var deleted = await OwnDeviceProfileAsync(h, "end-deleted", Pin);
        await CheckEndAsync(h, movie, "deleted, own device", deleted,
                            () => Admin(HttpMethod.Delete, $"/api/media-server/players/{deleted.UserId}?confirm=end-deleted"),
                            "revoked", null, "device", "device", SignedOutMint, Pin, SignedOutMint);

        // Another account's household device: still signed in. A sign-out of the profile's own devices leaves it usable there (the PIN works);
        // a disable, a deletion or the household flag removed takes the profile off it (403 forbidden: the picker).
        var owner = await OwnDeviceProfileAsync(h, "end-owner", household: true, device: "Living room");
        var kidPassword = (await accounts.CreatePlayerAsync("end-kid-password", new { isHouseholdProfile = true, pin = Pin }))["id"]!.GetValue<int>();
        var kidOnOwners = await OnDeviceAsync(h, owner, kidPassword, Pin);
        await CheckEndAsync(h, movie, "password changed, on another account's household device", kidOnOwners,
                            () => Admin(HttpMethod.Put, $"/api/media-server/players/{kidPassword}/password", new { password = "another-horse-8" }),
                            "revoked", true, null, "profile", PinMint, Pin, Ok);
        var kidDisabled = (await accounts.CreatePlayerAsync("end-kid-disabled", new { isHouseholdProfile = true, pin = Pin }))["id"]!.GetValue<int>();
        var disabledOnOwners = await OnDeviceAsync(h, owner, kidDisabled, Pin);
        await CheckEndAsync(h, movie, "disabled, on another account's household device", disabledOnOwners,
                            () => Admin(HttpMethod.Put, $"/api/media-server/players/{kidDisabled}", new { enabled = false }),
                            "access", null, "profile", "profile", Forbidden, Pin, Forbidden);
        // (A second household device: each device's token-request budget is 10 at a burst.)
        var playroom = await OwnDeviceProfileAsync(h, "end-playroom", household: true, device: "Playroom");
        var kidFlag = (await accounts.CreatePlayerAsync("end-kid-flag", new { isHouseholdProfile = true }))["id"]!.GetValue<int>();
        var flagOnOwners = await OnDeviceAsync(h, playroom, kidFlag);
        await CheckEndAsync(h, movie, "household flag removed, on another account's household device", flagOnOwners,
                            () => Admin(HttpMethod.Put, $"/api/media-server/players/{kidFlag}", new { isHouseholdProfile = false }),
                            "access", null, "profile", "profile", Forbidden);
        var kidDeleted = (await accounts.CreatePlayerAsync("end-kid-deleted", new { isHouseholdProfile = true }))["id"]!.GetValue<int>();
        var deletedOnOwners = await OnDeviceAsync(h, playroom, kidDeleted);
        await CheckEndAsync(h, movie, "deleted, on another account's household device", deletedOnOwners,
                            () => Admin(HttpMethod.Delete, $"/api/media-server/players/{kidDeleted}?confirm=end-kid-deleted"),
                            "revoked", null, "profile", "profile", Forbidden);
        foreach (var device in new[] { owner, playroom })
        {
            var profiles = await AccountsHarness.JsonAsync(await accounts.SendAsync(HttpMethod.Get, "profiles", device.RefreshToken));
            var ids = profiles["items"]!.AsArray().Select(p => p!["id"]!.GetValue<int>()).ToList();
            ids.Should().Contain(device.UserId, "the picker the hint points at still offers the device's own profile");
            ids.Should().Contain(kidPassword, "a password change of a household profile leaves it on the household devices");
            ids.Should().NotContain([kidDisabled, kidFlag, kidDeleted], "… and none the hint said was taken off this device");
        }

        // Another household profile on a device of the profile that changed.
        var flagged = await OwnDeviceProfileAsync(h, "end-flagged", household: true, device: "Den");
        var guestOnFlagged = await OnDeviceAsync(h, flagged, (await accounts.CreatePlayerAsync("end-guest-flagged", new { isHouseholdProfile = true }))["id"]!.GetValue<int>());
        await CheckEndAsync(h, movie, "the device's own profile left the household, another household profile on it", guestOnFlagged,
                            () => Admin(HttpMethod.Put, $"/api/media-server/players/{flagged.UserId}", new { isHouseholdProfile = false }),
                            "access", null, "profile", "profile", Forbidden);
        var signedOutOwner = await OwnDeviceProfileAsync(h, "end-out-owner", household: true, device: "Kitchen");
        var guestOnSignedOut = await OnDeviceAsync(h, signedOutOwner, (await accounts.CreatePlayerAsync("end-guest-out", new { isHouseholdProfile = true }))["id"]!.GetValue<int>());
        await CheckEndAsync(h, movie, "the device's own profile signed out everywhere, another household profile on it", guestOnSignedOut,
                            () => Admin(HttpMethod.Post, $"/api/media-server/players/{signedOutOwner.UserId}/sign-out"),
                            "revoked", null, "device", "device", SignedOutMint);

        // A profile switch on the device: the device's own profile is still usable there (nothing more is said).
        var switcher = await OwnDeviceProfileAsync(h, "end-switcher", household: true, device: "Study");
        var other = (await accounts.CreatePlayerAsync("end-switch-to", new { isHouseholdProfile = true }))["id"]!.GetValue<int>();
        await CheckEndAsync(h, movie, "profile switch on the device", switcher, async () => await accounts.TokenAsync(switcher.RefreshToken, other),
                            "access", null, null, "profile", Ok);
    }

    /******************************************************************
     *  A PIN removed while the profile plays
     ******************************************************************/

    [FfmpegFact]
    public async Task A_pin_removed_while_playing_says_pinRequired_false_and_the_silent_mint_and_the_recreate_at_the_position_succeed()
    {
        var (h, movie) = await StartMovieAsync();
        await using var _ = h;
        var accounts = h.Browse.Accounts;
        var kid = await OwnDeviceProfileAsync(h, "gone-kid", Pin);
        await CheckEndAsync(h, movie, "PIN removed", kid,
                            async () => (await accounts.AdminAsync(HttpMethod.Delete, $"/api/media-server/players/{kid.UserId}/pin")).EnsureSuccessStatusCode(),
                            "access", false, null, "profile", Ok);
        // The player's next steps: the silent mint (no PIN pad), then the create at the position.
        var token = await accounts.TokenAsync(kid.RefreshToken, kid.UserId);
        var again = await h.CreateAsync(new BrowseHarness.Profile(kid.UserId, token, kid.RefreshToken), new { itemId = movie, startPositionSeconds = 7, profile = Profiles.Electron });
        again["sessionId"]!.GetValue<string>().Should().StartWith("ps_");
    }

    /******************************************************************
     *  A held request whose client went away before its 410
     ******************************************************************/

    [Fact]
    public async Task The_410_of_a_request_whose_client_went_away_ends_quietly_without_an_exception_or_an_answer()
    {
        // Reading the bearer with RequestAborted must not let the OperationCanceledException escape the result (an error out of result
        // execution for every held request a client gave up on after a revoking end).
        await using var h = await SessionHarness.StartAsync();
        using var aborted = new CancellationTokenSource();
        await aborted.CancelAsync();
        var http = new DefaultHttpContext { RequestServices = h.Services, RequestAborted = aborted.Token };
        http.Request.Headers.Authorization = "Bearer " + PlayerTokenFormat.NewAccessToken();
        http.Response.Body = new MemoryStream();
        var result = PlaybackSessionService.SessionExpired(PlaybackEndReason.Revoked, tokenRevoked: true, signedOut: PlaybackSessionManager.SignedOutDevice);
        var act = () => result.ExecuteResultAsync(new ActionContext(http, new RouteData(), new ActionDescriptor()));
        await act.Should().NotThrowAsync("a client that went away is no error");
        http.Response.Body.Length.Should().Be(0, "nobody to answer");
        http.Response.StatusCode.Should().Be(StatusCodes.Status200OK, "the response was left untouched: no 410 was written");

        // The same request with its client still there is answered (the end's word: its token is not in the database).
        var live = new DefaultHttpContext { RequestServices = h.Services };
        live.Request.Headers.Authorization = "Bearer " + PlayerTokenFormat.NewAccessToken();
        live.Response.Body = new MemoryStream();
        await result.ExecuteResultAsync(new ActionContext(live, new RouteData(), new ActionDescriptor()));
        live.Response.StatusCode.Should().Be(StatusCodes.Status410Gone);
        live.Response.Body.Position = 0;
        var envelope = JsonNode.Parse(await new StreamReader(live.Response.Body).ReadToEndAsync())!.AsObject();
        envelope["tokenRevoked"]!.GetValue<bool>().Should().BeTrue();
        envelope["signedOut"]!.GetValue<string>().Should().Be("device");
        envelope.ContainsKey("pinRequired").Should().BeFalse();
    }

    /******************************************************************
     *  The in-flight progress report's 410
     ******************************************************************/

    [FfmpegFact]
    public async Task A_report_in_flight_when_its_session_ends_is_saved_first_and_then_answered_410()
    {
        // Even when its position was saved first: a report that passed its renewal when the end came still stores its position (the
        // end kept the profile's version), and is answered 410, not 200.
        var (h, movie) = await StartMovieAsync();
        await using var _ = h;
        var adult = h.Browse.Adult;
        var session = await SessionAsync(h, adult, movie);
        (await ProgressAsync(h, adult, session, 12)).StatusCode.Should().Be(HttpStatusCode.OK);   // the film is 24 s: mid-way, past the 10 s minimum
        var first = await StoredAsync(h, adult.UserId, movie);
        first.Should().NotBeNull("the first report saved");
        h.Clock.Advance(TimeSpan.FromSeconds(3));                 // past the 2 s between saves: this report saves

        EndInFlight(h);
        var report = await ProgressAsync(h, adult, session, 16);
        report.StatusCode.Should().Be(HttpStatusCode.Gone, "its session ended while it was answered");
        (await AccountsHarness.JsonAsync(report))["reason"]!.GetValue<string>().Should().Be("admin");
        (await StoredAsync(h, adult.UserId, movie)).Should().BeApproximately(first!.Value + 4, 0.1, "its position was saved before the 410");
    }

    [FfmpegFact]
    public async Task A_throttled_report_in_flight_when_its_session_ends_is_answered_410_not_200()
    {
        // A report less than 2 s after the last save is not saved — and when its session ended meanwhile it is answered 410 like any
        // other, never 200 (its client would carry on with a session that is gone).
        var (h, movie) = await StartMovieAsync();
        await using var _ = h;
        var adult = h.Browse.Adult;
        var session = await SessionAsync(h, adult, movie);
        (await ProgressAsync(h, adult, session, 12)).StatusCode.Should().Be(HttpStatusCode.OK);
        var first = await StoredAsync(h, adult.UserId, movie);
        first.Should().NotBeNull("the first report saved");

        EndInFlight(h);
        var report = await ProgressAsync(h, adult, session, 13);    // within 2 s of the save: throttled
        report.StatusCode.Should().Be(HttpStatusCode.Gone);
        (await AccountsHarness.JsonAsync(report))["reason"]!.GetValue<string>().Should().Be("admin");
        (await StoredAsync(h, adult.UserId, movie)).Should().Be(first, "a throttled report saves nothing");
    }

    [Fact]
    public async Task The_410_of_a_request_whose_client_went_away_logs_nothing()
    {
        // Beside "no exception and no answer", the other half of a quiet end: nothing is logged.
        await using var h = await SessionHarness.StartAsync();
        using var aborted = new CancellationTokenSource();
        await aborted.CancelAsync();
        var services = new Capturing(h.Services);
        var http = new DefaultHttpContext { RequestServices = services, RequestAborted = aborted.Token };
        http.Request.Headers.Authorization = "Bearer " + PlayerTokenFormat.NewAccessToken();
        http.Response.Body = new MemoryStream();
        var result = PlaybackSessionService.SessionExpired(PlaybackEndReason.Revoked, tokenRevoked: true, signedOut: PlaybackSessionManager.SignedOutDevice);
        await result.ExecuteResultAsync(new ActionContext(http, new RouteData(), new ActionDescriptor()));
        http.Response.Body.Length.Should().Be(0, "nobody to answer");
        services.Logs.Lines.Should().BeEmpty("a client that went away is no error, and nothing is logged for it");
    }

    [Fact]
    public async Task A_cancellation_that_is_not_the_clients_is_not_taken_for_a_client_that_went_away()
    {
        // Only the request's own abort is swallowed. A cancellation from elsewhere while the bearer is read (a database timeout, the
        // host stopping) with the client still there is an error of the request, not silence with an empty 200.
        await using var h = await SessionHarness.StartAsync();
        var services = new Capturing(h.Services, type => type == typeof(PlayerAuthenticator)
            ? throw new OperationCanceledException("a timeout that is not the client's") : (object?)null);
        var http = new DefaultHttpContext { RequestServices = services };
        http.Request.Headers.Authorization = "Bearer " + PlayerTokenFormat.NewAccessToken();
        http.Response.Body = new MemoryStream();
        var result = PlaybackSessionService.SessionExpired(PlaybackEndReason.Revoked, tokenRevoked: true, signedOut: PlaybackSessionManager.SignedOutDevice);
        var act = () => result.ExecuteResultAsync(new ActionContext(http, new RouteData(), new ActionDescriptor()));
        (await act.Should().ThrowAsync<OperationCanceledException>()).WithMessage("a timeout that is not the client's");
        http.RequestAborted.IsCancellationRequested.Should().BeFalse("the client is still there");
    }

    /******************************************************************
     *  The late report is saved (the positive control: lost before)
     ******************************************************************/

    // A progress report already sent when its session ends, whose last body bytes come just after the end, is saved (the DELETE
    // path's late save) and answered the same 410: a report a fraction of a second slower must not be lost. The report's body is held
    // after its first bytes (LateReport).
    [FfmpegFact]
    public async Task A_paused_report_already_sent_when_its_session_ends_is_saved_though_its_body_comes_just_after()
    {
        // A PAUSED report whose last body byte arrives 0.3 s after the session ended is saved first (the end kept the profile's version),
        // then answered the same 410 — the stored position must not stay at the previous report.
        var (h, movie) = await StartMovieAsync();
        await using var _ = h;
        var adult = h.Browse.Adult;
        var session = await SessionAsync(h, adult, movie);
        (await ProgressAsync(h, adult, session, 12)).StatusCode.Should().Be(HttpStatusCode.OK);   // the film is 24 s: mid-way, past the 10 s minimum
        var first = await StoredAsync(h, adult.UserId, movie);
        first.Should().NotBeNull("the first report saved");
        h.Clock.Advance(TimeSpan.FromSeconds(4));

        await using var late = await LateReport.SendAsync(h, adult, session, 16);
        h.Clock.Advance(TimeSpan.FromSeconds(1));                 // it began before the end
        await h.Sessions.EndAsync(Live(h, adult, session), PlaybackEndReason.Admin);   // an end that keeps the profile's version
        h.Clock.Advance(TimeSpan.FromMilliseconds(300));          // its last bytes 0.3 s after the end
        var report = await late.ReleaseAsync();

        report.StatusCode.Should().Be(HttpStatusCode.Gone, "its session ended: the same 410");
        (await AccountsHarness.JsonAsync(report))["reason"]!.GetValue<string>().Should().Be("admin");
        (await StoredAsync(h, adult.UserId, movie)).Should().BeApproximately(first!.Value + 4, 0.1, "the report was sent before the end: its position is saved");
    }

    [FfmpegFact]
    public async Task A_late_report_whose_body_completes_at_the_windows_end_is_saved_and_one_past_it_or_sent_after_the_end_is_not()
    {
        var (h, movie) = await StartMovieAsync();
        await using var _ = h;
        var adult = h.Browse.Adult;
        // The window's size is pinned by literals (about 5 s), never by the constant itself —
        // a test measured against LateReportWindow passes for any window.
        PlaybackSessionService.LateReportWindow.Should().Be(TimeSpan.FromSeconds(5));

        // At the window's end, to the tick: saved.
        var edge = await SessionAsync(h, adult, movie);
        (await ProgressAsync(h, adult, edge, 12)).StatusCode.Should().Be(HttpStatusCode.OK);
        var first = await StoredAsync(h, adult.UserId, movie);
        h.Clock.Advance(TimeSpan.FromSeconds(4));
        await using (var late = await LateReport.SendAsync(h, adult, edge, 16))
        {
            h.Clock.Advance(TimeSpan.FromSeconds(1));
            await h.Sessions.EndAsync(Live(h, adult, edge), PlaybackEndReason.Admin);
            h.Clock.Advance(TimeSpan.FromSeconds(5));
            (await late.ReleaseAsync()).StatusCode.Should().Be(HttpStatusCode.Gone);
        }
        var saved = await StoredAsync(h, adult.UserId, movie);
        saved.Should().BeApproximately(first!.Value + 4, 0.1, "its body completed within the window");

        // A second past the window: not saved.
        var past = await SessionAsync(h, adult, movie);
        h.Clock.Advance(TimeSpan.FromSeconds(4));
        await using (var late = await LateReport.SendAsync(h, adult, past, 19))
        {
            h.Clock.Advance(TimeSpan.FromSeconds(1));
            await h.Sessions.EndAsync(Live(h, adult, past), PlaybackEndReason.Admin);
            h.Clock.Advance(TimeSpan.FromSeconds(6));
            (await late.ReleaseAsync()).StatusCode.Should().Be(HttpStatusCode.Gone);
        }
        (await StoredAsync(h, adult.UserId, movie)).Should().BeApproximately(saved!.Value, 0.01, "its body came after the window: a report of a session long gone");

        // A report sent after the end (its request began at or after it): not saved, however soon its body comes.
        var after = await SessionAsync(h, adult, movie);
        h.Clock.Advance(TimeSpan.FromSeconds(4));
        await h.Sessions.EndAsync(Live(h, adult, after), PlaybackEndReason.Admin);
        (await ProgressAsync(h, adult, after, 19, "paused")).StatusCode.Should().Be(HttpStatusCode.Gone);
        (await StoredAsync(h, adult.UserId, movie)).Should().BeApproximately(saved.Value, 0.01, "sent after the end");
    }

    [FfmpegFact]
    public async Task A_late_report_never_overwrites_the_final_position_its_sessions_DELETE_saved()
    {
        // The player's DELETE (with its final position) can overtake a report still on the wire: the DELETE's position is the newer one, and
        // the session wrote it after the report began — the report's own position is not saved over it.
        var (h, movie) = await StartMovieAsync();
        await using var _ = h;
        var adult = h.Browse.Adult;
        var session = await SessionAsync(h, adult, movie);
        (await ProgressAsync(h, adult, session, 12)).StatusCode.Should().Be(HttpStatusCode.OK);
        var first = await StoredAsync(h, adult.UserId, movie);
        h.Clock.Advance(TimeSpan.FromSeconds(4));

        await using var late = await LateReport.SendAsync(h, adult, session, 16);
        h.Clock.Advance(TimeSpan.FromSeconds(1));
        (await h.SendAsync(adult, HttpMethod.Delete, Base(session).TrimEnd('/') + "?positionSeconds=20")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await StoredAsync(h, adult.UserId, movie)).Should().BeApproximately(first!.Value + 8, 0.1, "the DELETE's final position");
        h.Clock.Advance(TimeSpan.FromMilliseconds(300));
        var report = await late.ReleaseAsync();

        report.StatusCode.Should().Be(HttpStatusCode.Gone);
        (await StoredAsync(h, adult.UserId, movie)).Should().BeApproximately(first.Value + 8, 0.1, "the DELETE's position is newer than the report's");
    }

    /******************************************************************
     *  The ends that withdraw the profile's right to write still refuse it
     ******************************************************************/

    [FfmpegFact]
    public async Task Sign_out_everywhere_a_password_change_and_a_removed_profile_still_refuse_the_late_report()
    {
        // These ends move the profile's version (sign out everywhere, a password change) or remove the profile: the state write's version
        // check refuses the late save, as it refuses the in-flight one. The 410 is the same.
        var (h, movie) = await StartMovieAsync();
        await using var _ = h;
        var accounts = h.Browse.Accounts;
        var ends = new (string Label, Func<BrowseHarness.Profile, string, Task> End, bool Removed)[]
        {
            ("sign out everywhere", (p, n) => Admin(HttpMethod.Post, $"/api/media-server/players/{p.UserId}/sign-out"), false),
            ("password changed", (p, n) => Admin(HttpMethod.Put, $"/api/media-server/players/{p.UserId}/password", new { password = "another-horse-8" }), false),
            ("profile removed", (p, n) => Admin(HttpMethod.Delete, $"/api/media-server/players/{p.UserId}?confirm={n}"), true),
        };
        var index = 0;
        foreach (var (label, end, removed) in ends)
        {
            var name = "late-refuse-" + index++;
            var viewer = await OwnDeviceProfileAsync(h, name);
            var session = await SessionAsync(h, viewer, movie);
            (await ProgressAsync(h, viewer, session, 12)).StatusCode.Should().Be(HttpStatusCode.OK, label);
            var first = await StoredAsync(h, viewer.UserId, movie);
            first.Should().NotBeNull($"{label}: the first report saved");
            var version = await VersionAsync(h, viewer.UserId);
            h.Clock.Advance(TimeSpan.FromSeconds(4));

            await using (var late = await LateReport.SendAsync(h, viewer, session, 16))
            {
                h.Clock.Advance(TimeSpan.FromSeconds(1));
                await end(viewer, name);
                await EngineTestSupport.WaitUntilAsync(() => h.Sessions.Find(session, viewer.UserId).Ended != null, $"{label}: the change ended the session");
                if (removed) (await VersionAsync(h, viewer.UserId)).Should().BeNull($"{label}: the profile is gone");
                else (await VersionAsync(h, viewer.UserId)).Should().NotBe(version, $"{label}: the profile's version moved");
                h.Clock.Advance(TimeSpan.FromMilliseconds(300));
                (await late.ReleaseAsync()).StatusCode.Should().Be(HttpStatusCode.Gone, label);
            }
            var stored = await StoredAsync(h, viewer.UserId, movie);
            (stored == null || Math.Abs(stored.Value - first!.Value) < 0.01).Should().BeTrue($"{label}: the late report is refused (stored {stored})");
        }

        async Task Admin(HttpMethod method, string path, object? body = null) => (await accounts.AdminAsync(method, path, body)).EnsureSuccessStatusCode();
    }

    /******************************************************************
     *  A PLAYING or BUFFERING report across a saving end is saved
     ******************************************************************/

    [FfmpegTheory]
    [InlineData("playing")]
    [InlineData("buffering")]
    public async Task A_playing_or_buffering_report_already_sent_when_its_session_ends_is_saved_though_its_body_comes_just_after(string state)
    {
        // A late report in its other states: the player reports "playing" every few seconds and "buffering" while it
        // waits, so the report in flight at an end is as often one of those as a pause. An admin end keeps the profile's version: saved.
        var (h, movie) = await StartMovieAsync();
        await using var _ = h;
        var adult = h.Browse.Adult;
        var session = await SessionAsync(h, adult, movie);
        (await ProgressAsync(h, adult, session, 12)).StatusCode.Should().Be(HttpStatusCode.OK);   // the film is 24 s: mid-way, past the 10 s minimum
        var first = await StoredAsync(h, adult.UserId, movie);
        first.Should().NotBeNull("the first report saved");
        h.Clock.Advance(TimeSpan.FromSeconds(4));

        await using var late = await LateReport.SendAsync(h, adult, session, 16, state);
        h.Clock.Advance(TimeSpan.FromSeconds(1));                 // it began before the end
        await h.Sessions.EndAsync(Live(h, adult, session), PlaybackEndReason.Admin);   // a saving end
        h.Clock.Advance(TimeSpan.FromMilliseconds(300));          // its last bytes 0.3 s after the end
        var report = await late.ReleaseAsync();

        report.StatusCode.Should().Be(HttpStatusCode.Gone, "its session ended: the same 410");
        (await AccountsHarness.JsonAsync(report))["reason"]!.GetValue<string>().Should().Be("admin");
        (await StoredAsync(h, adult.UserId, movie)).Should().BeApproximately(first!.Value + 4, 0.1,
            $"a {state} report was sent before the end: its position is saved, as a paused one's is");
    }

    /******************************************************************
     *  A restricted profile's library list narrowed is a refusing end
     ******************************************************************/

    [FfmpegFact]
    public async Task Narrowing_a_restricted_profiles_library_list_ends_its_session_for_access_and_refuses_the_late_report()
    {
        // The profile may use two libraries (AllLibraries false throughout) and plays a title of the second; the list is narrowed to the
        // first. New library access is a security change: the profile's version moves, its session ends for "access" (session.ended), and
        // a report already in flight is refused by the state write's version check — the same 410.
        var h = await SessionHarness.StartAsync();
        await using var _ = h;
        var catalog = h.Browse.Catalog;
        var movie = catalog.OfType(CatalogItemType.Movie)
            .First(m => m.Available && m.RatingRank is 0 or 8 && m.Libraries.Contains(catalog.MainLibraryId) && !m.Libraries.Contains(catalog.KidsLibraryId)).Id;
        await h.UseMediaAsync(movie, media.Get("h264.mkv"));
        var viewer = await OwnDeviceProfileWithFieldsAsync(h, "removal-library-narrow",
            new JsonObject { ["allLibraries"] = false, ["libraryIds"] = new JsonArray(catalog.KidsLibraryId, catalog.MainLibraryId) });

        var session = await SessionAsync(h, viewer, movie);
        (await ProgressAsync(h, viewer, session, 12)).StatusCode.Should().Be(HttpStatusCode.OK);
        var first = await StoredAsync(h, viewer.UserId, movie);
        first.Should().NotBeNull("the first report saved");
        var version = await VersionAsync(h, viewer.UserId);
        h.Clock.Advance(TimeSpan.FromSeconds(4));

        await using (var late = await LateReport.SendAsync(h, viewer, session, 16, "paused"))
        {
            h.Clock.Advance(TimeSpan.FromSeconds(1));
            (await h.Browse.Accounts.AdminAsync(HttpMethod.Put, $"/api/media-server/players/{viewer.UserId}",
                new { allLibraries = false, libraryIds = new[] { catalog.KidsLibraryId } })).EnsureSuccessStatusCode();
            await EngineTestSupport.WaitUntilAsync(() => h.Sessions.Find(session, viewer.UserId).Ended != null, "the narrowed list ended the session");
            h.Sessions.Find(session, viewer.UserId).Ended!.Reason.Should().Be(PlaybackEndReason.Access, "new library access ends the session for access");
            (await VersionAsync(h, viewer.UserId)).Should().NotBe(version, "new library access is a security change: the profile's version moved");
            h.Clock.Advance(TimeSpan.FromMilliseconds(300));
            var report = await late.ReleaseAsync();
            report.StatusCode.Should().Be(HttpStatusCode.Gone);
            (await AccountsHarness.JsonAsync(report))["reason"]!.GetValue<string>().Should().Be("access");
        }
        (await StoredAsync(h, viewer.UserId, movie)).Should().BeApproximately(first!.Value, 0.01, "a refusing end: the late report is not saved");
    }

    /******************************************************************
     *  L-A1ENDS: the two saving end classes the contract did not list
     ******************************************************************/

    [FfmpegFact]
    public async Task Another_profiles_session_on_a_device_a_sign_out_everywhere_signed_out_saves_its_late_report()
    {
        // The refusal is per the session's OWN profile (the state write's version check): "sign out everywhere" of X moves X's version and
        // signs out X's devices, which ends household profile Y's session on X's device too — but Y's version did not move, so Y's report
        // already in flight is saved (then the same 410).
        var (h, movie) = await StartMovieAsync();
        await using var _ = h;
        var x = await HouseholdProfileAsync(h, "removal-ends-x", "X's device");
        var y = await HouseholdProfileAsync(h, "removal-ends-y", "Y's device");
        var yOnX = new BrowseHarness.Profile(y.UserId, await h.Browse.Accounts.TokenAsync(x.RefreshToken, y.UserId), x.RefreshToken);
        var session = await SessionAsync(h, yOnX, movie);
        (await ProgressAsync(h, yOnX, session, 12)).StatusCode.Should().Be(HttpStatusCode.OK);
        var first = await StoredAsync(h, y.UserId, movie);
        first.Should().NotBeNull("the first report saved");
        var yVersion = await VersionAsync(h, y.UserId);
        h.Clock.Advance(TimeSpan.FromSeconds(4));

        await using (var late = await LateReport.SendAsync(h, yOnX, session, 16, "paused"))
        {
            h.Clock.Advance(TimeSpan.FromSeconds(1));
            (await h.Browse.Accounts.AdminAsync(HttpMethod.Post, $"/api/media-server/players/{x.UserId}/sign-out")).EnsureSuccessStatusCode();
            await EngineTestSupport.WaitUntilAsync(() => h.Sessions.Find(session, y.UserId).Ended != null, "X's sign-out everywhere ended Y's session on X's device");
            h.Sessions.Find(session, y.UserId).Ended!.SignedOut.Should().Be(PlaybackSessionManager.SignedOutDevice, "X's device was signed out");
            (await VersionAsync(h, y.UserId)).Should().Be(yVersion, "Y's own version did not move");
            h.Clock.Advance(TimeSpan.FromMilliseconds(300));
            (await late.ReleaseAsync()).StatusCode.Should().Be(HttpStatusCode.Gone);
        }
        (await StoredAsync(h, y.UserId, movie)).Should().BeApproximately(first!.Value + 4, 0.1,
            "another profile's session on the signed-out device: its own profile's version stands, so its late report is saved");
    }

    [FfmpegFact]
    public async Task A_session_stopped_from_another_device_saves_its_late_report()
    {
        // DELETE /me/sessions/{id} (MeController.EndSession: "revoked", no token revoked, no credential changed) keeps the profile's version:
        // a saving end. The report already in flight from the stopped device is saved, then answered the same 410.
        var (h, movie) = await StartMovieAsync();
        await using var _ = h;
        var adult = h.Browse.Adult;
        var session = await SessionAsync(h, adult, movie);
        (await ProgressAsync(h, adult, session, 12)).StatusCode.Should().Be(HttpStatusCode.OK);
        var first = await StoredAsync(h, adult.UserId, movie);
        first.Should().NotBeNull("the first report saved");
        h.Clock.Advance(TimeSpan.FromSeconds(4));

        await using (var late = await LateReport.SendAsync(h, adult, session, 16, "paused"))
        {
            h.Clock.Advance(TimeSpan.FromSeconds(1));
            (await h.SendAsync(adult, HttpMethod.Delete, "me/sessions/" + session)).StatusCode.Should().Be(HttpStatusCode.NoContent, "stopped from another device");
            h.Sessions.Find(session, adult.UserId).Ended!.Reason.Should().Be(PlaybackEndReason.Revoked);
            h.Clock.Advance(TimeSpan.FromMilliseconds(300));
            var report = await late.ReleaseAsync();
            report.StatusCode.Should().Be(HttpStatusCode.Gone);
            (await AccountsHarness.JsonAsync(report))["reason"]!.GetValue<string>().Should().Be("revoked");
        }
        (await StoredAsync(h, adult.UserId, movie)).Should().BeApproximately(first!.Value + 4, 0.1, "a stream stopped from another device is a saving end");
    }

    /******************************************************************
     *  L-A1RACE: a DELETE between a late report's guard and its save stays
     ******************************************************************/

    [FfmpegFact]
    public async Task A_DELETE_recorded_between_a_late_reports_guard_and_its_save_is_never_overwritten()
    {
        // The late report passes its guard (the session last wrote before the report began); then, before its save, the player's DELETE of
        // the ended session writes its final position. The DELETE's position is newer than the report's: it stays. Reading the
        // session's mark a second time for the save would pass the DELETE's own time, and the report would overwrite it.
        var (h, movie) = await StartMovieAsync();
        await using var _ = h;
        var adult = h.Browse.Adult;
        var service = h.Services.GetRequiredService<PlaybackSessionService>();
        var session = await SessionAsync(h, adult, movie);
        (await ProgressAsync(h, adult, session, 12)).StatusCode.Should().Be(HttpStatusCode.OK);
        var first = await StoredAsync(h, adult.UserId, movie);
        first.Should().NotBeNull("the first report saved");
        h.Clock.Advance(TimeSpan.FromSeconds(4));

        await using var late = await LateReport.SendAsync(h, adult, session, 16, "paused");
        h.Clock.Advance(TimeSpan.FromSeconds(1));
        await h.Sessions.EndAsync(Live(h, adult, session), PlaybackEndReason.Admin);   // a saving end
        h.Clock.Advance(TimeSpan.FromMilliseconds(300));
        var deleted = 0;
        service.LateSaveGuarded = async () =>
        {
            service.LateSaveGuarded = null;
            h.Clock.Advance(TimeSpan.FromMilliseconds(100));      // the DELETE lands a moment later
            (await h.SendAsync(adult, HttpMethod.Delete, Base(session).TrimEnd('/') + "?positionSeconds=20")).StatusCode.Should().Be(HttpStatusCode.NoContent);
            Interlocked.Increment(ref deleted);
        };
        try
        {
            var report = await late.ReleaseAsync();
            report.StatusCode.Should().Be(HttpStatusCode.Gone);
        }
        finally
        {
            service.LateSaveGuarded = null;
        }

        deleted.Should().Be(1, "the DELETE landed between the late report's guard and its save");
        (await StoredAsync(h, adult.UserId, movie)).Should().BeApproximately(first!.Value + 8, 0.1, "the DELETE's final position is newer than the report's: it stays");
    }

    // A session ended while another write holds the media database's write lock: the end returns at once (no thread blocked), stops
    // waiting for the row at its 10 s bound while the lock is held (the token honoured), and the row is written once the lock frees,
    // with no "Could not write" Warning. The holds are real SQLite locks held for real seconds (the waits are SQLite's own), so these
    // tests take the hold's length.
    [FfmpegTheory]
    [InlineData(14.0)]
    [InlineData(40.0)]
    public async Task A_session_ended_while_another_write_holds_the_media_database_blocks_no_thread_and_its_history_row_is_written(double hold)
    {
        var capture = new CapturingLoggerProvider();
        var h = await SessionHarness.StartAsync(services: collection => collection.AddSingleton<ILoggerProvider>(capture));
        await using var _ = h;
        var movie = h.Movie();
        await h.UseMediaAsync(movie, media.Get("h264.mkv"));
        var id = (await h.CreateAsync(h.Browse.Adult, new { itemId = movie, startPositionSeconds = 0, profile = Profiles.Electron }))["sessionId"]!.GetValue<string>();
        (await h.SendAsync(h.Browse.Adult, HttpMethod.Post, "/api/media/v1/playback/sessions/" + id + "/progress", new { positionSeconds = 12, state = "playing" }))
            .EnsureSuccessStatusCode();   // played: its end writes a history row
        h.Clock.Advance(TimeSpan.FromSeconds(4));
        var live = h.Sessions.Find(id, h.Browse.Adult.UserId).Live!;
        var from = capture.Entries.Count;

        var since = Stopwatch.StartNew();
        var releasedAt = TimeSpan.Zero;
        var release = ReleaseAfter(HoldWriteLock(h), hold, since, at => releasedAt = at);
        TimeSpan returnedAt, endedAt;
        bool completedOnReturn;
        try
        {
            // Called on the test's own thread, as a player's DELETE, an admin end or the sweeper call it.
            var end = h.Sessions.EndAsync(live, PlaybackEndReason.Admin);
            returnedAt        = since.Elapsed;
            completedOnReturn = end.IsCompleted;
            await end.WaitAsync(TimeSpan.FromSeconds(90));
            endedAt = since.Elapsed;
        }
        finally
        {
            await release.WaitAsync(TimeSpan.FromSeconds(90));
        }
        await h.Sessions.HistoryWritesSettled().WaitAsync(TimeSpan.FromSeconds(90));   // the row's write, once the lock is free

        await using var db = h.Browse.Db();
        var rows = await db.PlaybackHistory.AsNoTracking().CountAsync(row => row.PlayerUserId == h.Browse.Adult.UserId && row.CatalogItemId == movie);
        var lost = capture.Entries.Skip(from).Where(e => e.Text.Contains("Could not write the playback history", StringComparison.Ordinal))
                          .Select(e => $"{e.Level}: {(e.Text.Length > 300 ? e.Text[..300] : e.Text)}").ToList();
        var bound = PlaybackSessionManager.HistoryWaitBound;
        // The real-time margins, kept for every run (a pass records them too): returned vs 2 s, ended vs the bound + 2 s and vs the release.
        output.WriteLine($"hold {hold} s: returned {returnedAt.TotalSeconds:F3} s (completed then {completedOnReturn}); ended {endedAt.TotalSeconds:F3} s; lock released {releasedAt.TotalSeconds:F3} s; rows {rows}; lost {lost.Count}");
        using (new AssertionScope($"a session end under a {hold} s hold (returned {returnedAt.TotalSeconds:F3} s, completed then {completedOnReturn}; ended {endedAt.TotalSeconds:F3} s; lock released {releasedAt.TotalSeconds:F3} s)"))
        {
            returnedAt.Should().BeLessThan(TimeSpan.FromSeconds(2), "the ending thread is never blocked on the media database's write lock");
            endedAt.Should().BeLessThan(bound + TimeSpan.FromSeconds(2), "the end stops waiting for its row at its {0} bound (the token honoured)", bound);
            endedAt.Should().BeLessThan(releasedAt, "it ended while the other write still held the lock");
            rows.Should().Be(1, "the history row is never lost: it is written once the lock frees");
            lost.Should().BeEmpty("no history write was given up");
        }
    }

    /// <summary>
    ///     With ONE attempt allowed, a row whose lock is held longer than one attempt's wait is given up with exactly ONE Warning and
    ///     never written — also after the lock frees — and that one attempt waits about one busy_timeout step (5 s, measured; literals
    ///     here), not Microsoft.Data.Sqlite's 30 s busy loop, which would sit until the 12 s release and write the row.
    /// </summary>
    [FfmpegFact]
    public async Task A_history_row_locked_past_its_last_attempt_is_given_up_with_one_warning_after_one_busy_step()
    {
        var (h, live, movie, capture) = await PlayedSessionAsync();
        await using var _ = h;
        h.Sessions.HistoryAttempts = 1;
        var from = capture.Entries.Count;
        var since = Stopwatch.StartNew();
        var releasedAt = TimeSpan.Zero;
        var release = ReleaseAfter(HoldWriteLock(h), 12.0, since, at => releasedAt = at);
        TimeSpan returnedAt, warnedAt = TimeSpan.MaxValue;
        try
        {
            var end = h.Sessions.EndAsync(live, PlaybackEndReason.Admin);
            returnedAt = since.Elapsed;
            // The give-up's time, read as it happens (the capture carries no timestamps): polled every 50 ms until the release.
            while (since.Elapsed < TimeSpan.FromSeconds(11.5) && HistoryWarnings(capture, from, "stayed locked through 1 attempts").Count == 0)
                await Task.Delay(50);
            if (HistoryWarnings(capture, from, "stayed locked through 1 attempts").Count > 0) warnedAt = since.Elapsed;
            await end.WaitAsync(TimeSpan.FromSeconds(90));
        }
        finally
        {
            await release.WaitAsync(TimeSpan.FromSeconds(90));
        }
        await h.Sessions.HistoryWritesSettled().WaitAsync(TimeSpan.FromSeconds(90));
        await Task.Delay(TimeSpan.FromSeconds(2));   // nothing retries after the give-up, also once the lock is free

        await using var db = h.Browse.Db();
        var rows = await db.PlaybackHistory.AsNoTracking().CountAsync(row => row.PlayerUserId == h.Browse.Adult.UserId && row.CatalogItemId == movie);
        var givenUp = HistoryWarnings(capture, from, "stayed locked through 1 attempts");
        var any = HistoryWarnings(capture, from, "");
        output.WriteLine($"give-up: returned {returnedAt.TotalSeconds:F3} s; warned {(warnedAt == TimeSpan.MaxValue ? "never" : warnedAt.TotalSeconds.ToString("F3"))} s; released {releasedAt.TotalSeconds:F3} s; rows {rows}; warnings {any.Count}");
        using (new AssertionScope($"one attempt under a 12 s hold (returned {returnedAt.TotalSeconds:F3} s; warned {warnedAt.TotalSeconds:F3} s; released {releasedAt.TotalSeconds:F3} s)"))
        {
            returnedAt.Should().BeLessThan(TimeSpan.FromSeconds(2), "the ending thread is never blocked");
            givenUp.Should().HaveCount(1, "a row given up after its attempts says so exactly once");
            any.Should().HaveCount(1, "no other history Warning for this row");
            rows.Should().Be(0, "a given-up row is not written later (nothing retries it)");
            warnedAt.Should().BeGreaterThan(TimeSpan.FromSeconds(5 - 1), "the attempt waited one busy_timeout step");
            warnedAt.Should().BeLessThan(TimeSpan.FromSeconds(5 + 2), "one attempt waits about one busy_timeout step, not the 30 s command timeout");
        }
    }

    /// <summary>
    ///     A history write waiting for a held lock when the manager stops — StopAsync returns inside its 15 s bound with NO history work
    ///     left running (every write settled), the row's one Warning already logged ("the server stopped before the media database was
    ///     free"), and no row is written when the lock frees afterwards. An attempt still inside Microsoft.Data.Sqlite's 30 s busy loop
    ///     when StopAsync returns at 15 s would log its Warning only after the release.
    /// </summary>
    [FfmpegFact]
    public async Task A_history_write_waiting_for_a_held_lock_at_host_stop_is_settled_before_StopAsync_returns_and_writes_nothing()
    {
        var (h, live, movie, capture) = await PlayedSessionAsync();
        await using var _ = h;
        var from = capture.Entries.Count;
        var since = Stopwatch.StartNew();
        var hold = HoldWriteLock(h);
        TimeSpan stopReturnedAt;
        bool settledOnReturn;
        int warnedOnReturn;
        try
        {
            await h.Sessions.EndAsync(live, PlaybackEndReason.Admin).WaitAsync(TimeSpan.FromSeconds(30));   // ends at its 10 s bound, row pending
            var stopFrom = since.Elapsed;
            await h.Sessions.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(60));
            stopReturnedAt  = since.Elapsed - stopFrom;
            settledOnReturn = h.Sessions.HistoryWritesSettled().IsCompleted;
            warnedOnReturn  = HistoryWarnings(capture, from, "the server stopped before the media database was free").Count;
        }
        finally
        {
            using (var command = hold.CreateCommand())
            {
                command.CommandText = "ROLLBACK;";
                command.ExecuteNonQuery();
            }
            hold.Dispose();   // the lock frees only now, after StopAsync returned
        }
        await h.Sessions.HistoryWritesSettled().WaitAsync(TimeSpan.FromSeconds(90));
        await Task.Delay(TimeSpan.FromSeconds(3));

        await using var db = h.Browse.Db();
        var rows = await db.PlaybackHistory.AsNoTracking().CountAsync(row => row.PlayerUserId == h.Browse.Adult.UserId && row.CatalogItemId == movie);
        var stopped = HistoryWarnings(capture, from, "the server stopped before the media database was free");
        var any = HistoryWarnings(capture, from, "");
        output.WriteLine($"host stop: StopAsync took {stopReturnedAt.TotalSeconds:F3} s; settled then {settledOnReturn}; warned then {warnedOnReturn}; rows {rows}; warnings {any.Count}");
        using (new AssertionScope($"host stop during a hold (StopAsync {stopReturnedAt.TotalSeconds:F3} s, settled then {settledOnReturn}, warned then {warnedOnReturn})"))
        {
            stopReturnedAt.Should().BeLessThan(TimeSpan.FromSeconds(15 + 1), "StopAsync keeps its 15 s bound");
            settledOnReturn.Should().BeTrue("no history attempt outlives StopAsync (one busy_timeout step, then the stop is honoured)");
            warnedOnReturn.Should().Be(1, "the unwritten row's one Warning is logged before StopAsync returns");
            stopped.Should().HaveCount(1, "exactly one Warning for the row");
            any.Should().HaveCount(1, "no other history Warning for this row");
            rows.Should().Be(0, "no row is written after the stop, also once the lock frees");
        }
    }

    /// <summary>
    ///     The intro and credits detected for a version (its season's shared sound: MarkerAnalyzer) reach the session the player
    ///     reads, at its create and again when a change of audio opens the playback anew.
    /// </summary>
    [FfmpegFact]
    public async Task A_session_carries_the_intro_and_credits_detected_for_its_version_through_a_reopen()
    {
        await using var h = await SessionHarness.StartAsync();
        var movie  = h.Movie();
        var fileId = await h.UseMediaAsync(movie, media.Get("h264.mkv"));
        await using (var db = await h.Services.GetRequiredService<IDbContextFactory<MediaServerDbContext>>().CreateDbContextAsync())
        {
            var file = await db.LibraryFiles.SingleAsync(f => f.Id == fileId);
            db.MediaAssets.Add(new MediaAsset
            {
                Kind = MediaAssetKind.Markers, LibraryFileId = fileId, ContentKey = MarkerAnalyzer.ContentKey(file), FileSize = file.Size, FileMtime = file.Mtime,
                GeneratorVersion = MarkerAnalyzer.Version, State = MediaAssetState.Ready, UrlKey = new string('c', 64), RequestedAt = DateTime.UtcNow,
                ParamsJson = """{"v":1,"start":0,"intro":[5.5,12.25],"credits":20.75,"partners":4}""",
            });
            await db.SaveChangesAsync();
        }
        static double?[] Markers(JsonObject s) =>
            [s["markers"]!["introStartSeconds"]?.GetValue<double>(), s["markers"]!["introEndSeconds"]?.GetValue<double>(), s["markers"]!["creditsStartSeconds"]?.GetValue<double>()];

        var session = await h.CreateAsync(h.Browse.Adult, new { itemId = movie, startPositionSeconds = 0, subtitleId = "off", profile = Profiles.MseOnly });
        Markers(session).Should().Equal(5.5, 12.25, 20.75);
        var patched = JsonNode.Parse(await (await h.SendAsync(h.Browse.Adult, HttpMethod.Patch, Base(session).TrimEnd('/'), new { audioIndex = 2, positionSeconds = 3 }))
                                          .Content.ReadAsStringAsync())!.AsObject();
        patched["sessionId"]!.GetValue<string>().Should().Be(session["sessionId"]!.GetValue<string>());
        Markers(patched).Should().Equal(5.5, 12.25, 20.75);
    }
}
