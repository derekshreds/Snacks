using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using SkiaSharp;
using Snacks.MediaServer;
using Snacks.MediaServer.Accounts;
using Snacks.MediaServer.Api.State;
using Snacks.MediaServer.Data;
using Snacks.MediaServer.Playback.Extras;
using Snacks.MediaServer.Playback.Ffmpeg;
using Snacks.Tests.MediaServer.Browse;
using Snacks.Tests.Pipeline;
using Xunit;

namespace Snacks.Tests.MediaServer.Playback;

/// <summary>
///     Resume frames through the player API with the real (bundled) ffmpeg: ending a
///     session makes the frame at the keyframe at or before the profile's resume position (session time → stored position →
///     source PTS); it rides in every <c>userState</c> of the title for that profile — Continue and My List cards of <c>/home</c>,
///     <c>/items/{id}</c> — and never another profile's; the ETags that carry it move when it appears; a new position replaces it
///     (the old one hidden at once, its row dropped when the new one is ready); watched or hidden titles lose it at once and
///     maintenance drops the row; the lookup is an index search inside the existing own-state statement. Synthetic catalog and clips.
/// </summary>
[Collection("EnvConfigOverrides")]
public sealed class ResumeFrameApiTests(PlaybackTestMedia media) : IClassFixture<PlaybackTestMedia>
{
    /// <summary>
    ///     A 40 s clip whose colour changes every second at x.5 s of its own time (index ⌊t + 0.5⌋ + 1), a keyframe on every whole
    ///     second; <paramref name="name"/>'s extension picks the container (an MP4 is moved to start 1.4 s in).
    /// </summary>
    private string ColourClip(string name = "colour.mkv")
    {
        var directory = media.NewDirectory("resume-api");
        var path = Path.Combine(directory, name.EndsWith(".mp4", StringComparison.Ordinal) ? "plain.mkv" : name);
        var source = "color=c=black:s=320x180:r=24:d=40,format=gbrp," +
                     "geq=r='mod((floor(T+0.5)+1)*53\\,256)':g='mod((floor(T+0.5)+1)*101\\,256)':b='mod((floor(T+0.5)+1)*197\\,256)',format=yuv420p";
        var start = new ProcessStartInfo(PlaybackBinaries.FfmpegPath) { RedirectStandardError = true, UseShellExecute = false };
        foreach (var arg in new[] { "-hide_banner", "-loglevel", "error", "-y", "-f", "lavfi", "-i", source, "-f", "lavfi", "-i", "sine=f=440:r=48000:d=40",
                                    "-c:v", "libx264", "-preset", "ultrafast", "-bf", "2", "-g", "24", "-keyint_min", "24", "-sc_threshold", "0", "-pix_fmt", "yuv420p",
                                    "-c:a", "aac", "-ac", "2", path })
            start.ArgumentList.Add(arg);
        using (var process = Process.Start(start)!)
        {
            var error = process.StandardError.ReadToEnd();
            process.WaitForExit();
            process.ExitCode.Should().Be(0, error);
        }
        if (!name.EndsWith(".mp4", StringComparison.Ordinal)) return path;
        var moved = Path.Combine(directory, name);
        var remux = new ProcessStartInfo(PlaybackBinaries.FfmpegPath) { RedirectStandardError = true, UseShellExecute = false };
        foreach (var arg in new[] { "-hide_banner", "-loglevel", "error", "-y", "-i", path, "-c", "copy", "-output_ts_offset", "1.4", "-movflags", "+faststart", moved })
            remux.ArgumentList.Add(arg);
        using (var process = Process.Start(remux)!)
        {
            var error = process.StandardError.ReadToEnd();
            process.WaitForExit();
            process.ExitCode.Should().Be(0, error);
        }
        return moved;
    }

    private static (int R, int G, int B) Colour(int index) => (index * 53 % 256, index * 101 % 256, index * 197 % 256);

    private static Task<SessionHarness> StartAsync(MediaJobOptions? jobs = null, ResumeFrameOptions? frames = null, TestPlaybackBinaries? jobBinaries = null)
        => SessionHarness.StartAsync(services: collection =>
        {
            // Positions saved with PUT /items/{id}/state here stand for state rows; frames of saved positions are covered by
            // PlaybackAdminApiTests — off here, so "another profile never gets it" sees only session-made frames.
            collection.AddSingleton(frames ?? new ResumeFrameOptions { SavedPerWindow = 0 });
            if (jobs != null) collection.AddSingleton(jobs);
            jobBinaries?.For<MediaJobService>(collection);
        });

    /// <summary> Artwork originals on disk (replaced frames must not pile up). </summary>
    private static int Originals(SessionHarness h)
    {
        var settings = h.Services.GetRequiredService<MediaServerSettingsStore>().Current;
        var root = Path.Combine(h.Services.GetRequiredService<MediaServerPaths>().ResolveMetadataPath(settings), "artwork", "originals");
        return Directory.Exists(root) ? Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).Count(f => !f.EndsWith(".json", StringComparison.Ordinal)) : 0;
    }

    private static async Task<int> QueuedFramesAsync(SessionHarness h)
    {
        await using var db = h.Browse.Db();
        return await db.MediaAssets.CountAsync(a => a.Kind == MediaAssetKind.ResumeFrame && a.State == MediaAssetState.Queued);
    }

    private static async Task WaitFramesSettledAsync(SessionHarness h)
        => await EngineTestSupport.WaitUntilAsync(() =>
        {
            using var db = h.Browse.Db();
            return !db.MediaAssets.Any(a => a.Kind == MediaAssetKind.ResumeFrame && (a.State == MediaAssetState.Queued || a.State == MediaAssetState.Running));
        }, "no resume frame is queued or running", TimeSpan.FromSeconds(60));

    private static string Base(JsonObject session) => "/api/media/v1/playback/sessions/" + session["sessionId"]!.GetValue<string>();

    /// <summary> Plays <paramref name="movie"/> and ends the session at <paramref name="seconds"/> (session time). </summary>
    private static async Task EndAtAsync(SessionHarness h, BrowseHarness.Profile profile, int movie, double seconds)
    {
        var session = await h.CreateAsync(profile, new { itemId = movie, startPositionSeconds = 0, profile = Profiles.Electron });
        (await h.SendAsync(profile, HttpMethod.Post, Base(session) + "/progress", new { positionSeconds = 3.0, state = "playing" })).StatusCode.Should().Be(HttpStatusCode.OK);
        (await h.SendAsync(profile, HttpMethod.Delete, Base(session) + "?positionSeconds=" + seconds.ToString(CultureInfo.InvariantCulture)))
            .StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    private static async Task<JsonObject> UserStateAsync(SessionHarness h, BrowseHarness.Profile profile, int item)
        => (await h.Browse.JsonAsync(profile, $"items/{item}"))["userState"]!.AsObject();

    private static async Task<string> WaitFrameAsync(SessionHarness h, BrowseHarness.Profile profile, int item, string? notThis = null)
    {
        string? frame = null;
        await EngineTestSupport.WaitUntilAsync(() =>
        {
            frame = UserStateAsync(h, profile, item).GetAwaiter().GetResult()["resumeFrame"]?.GetValue<string>();
            return frame != null && frame != notThis;
        }, "the resume frame is made after the session ends", TimeSpan.FromSeconds(60));
        return frame!;
    }

    private static async Task<(int R, int G, int B)> MeanColourAsync(SessionHarness h, BrowseHarness.Profile profile, string url)
    {
        var bytes = await h.BytesAsync(profile, url, Retried503.None);   // a stored resume frame — no producer, no 503
        using var bitmap = SKBitmap.Decode(bytes)!;
        double r = 0, g = 0, b = 0;
        var n = 0;
        for (var y = bitmap.Height / 8; y < bitmap.Height * 7 / 8; y += 5)
            for (var x = bitmap.Width / 8; x < bitmap.Width * 7 / 8; x += 5) { var c = bitmap.GetPixel(x, y); r += c.Red; g += c.Green; b += c.Blue; n++; }
        return ((int)(r / n), (int)(g / n), (int)(b / n));
    }

    private static double Distance((int R, int G, int B) a, (int R, int G, int B) b) => (Math.Abs(a.R - b.R) + Math.Abs(a.G - b.G) + Math.Abs(a.B - b.B)) / 3.0;

    private static IEnumerable<(string Row, JsonObject Card)> RowCards(JsonObject home)
        => home["rows"]!.AsArray().SelectMany(r => r!["items"]!.AsArray().Select(c => (r["id"]!.GetValue<string>(), c!.AsObject())));

    [FfmpegFact]
    public async Task Ending_a_session_makes_the_frame_where_the_profile_stopped_in_every_userState_of_that_profile_and_no_other()
    {
        // The frame's job is held once claimed, so the detail's ETag can be read after the session's own saves and before the frame.
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        SessionHarness? harness = null;
        await using var h = harness = await StartAsync(new MediaJobOptions
        {
            BeforeRun = async id =>
            {
                await using var db = harness!.Browse.Db();
                if (!await db.MediaAssets.AnyAsync(a => a.Id == id && a.Kind == MediaAssetKind.ResumeFrame)) return;
                held.TrySetResult();
                await release.Task;
            },
        });
        var movie = h.Movie();
        var clip = ColourClip();
        await h.UseMediaAsync(movie, clip);
        (await h.SendAsync(h.Browse.Adult, HttpMethod.Put, $"items/{movie}/state", new { inMyList = true })).StatusCode.Should().Be(HttpStatusCode.OK);

        await EndAtAsync(h, h.Browse.Adult, movie, 12.6);
        await held.Task.WaitAsync(TimeSpan.FromSeconds(30));
        var tag = (await h.Browse.GetAsync(h.Browse.Adult, $"items/{movie}")).Headers.ETag!.Tag;
        (await UserStateAsync(h, h.Browse.Adult, movie)).ContainsKey("resumeFrame").Should().BeFalse("not made yet");
        release.TrySetResult();
        var frame = await WaitFrameAsync(h, h.Browse.Adult, movie);
        frame.Should().StartWith("/api/media/v1/artwork/");
        // The profile's state revision moves when the frame's StateChange is published (right after the row turns ready).
        await EngineTestSupport.WaitUntilAsync(() => h.Browse.GetAsync(h.Browse.Adult, $"items/{movie}", tag).GetAwaiter().GetResult().StatusCode == HttpStatusCode.OK,
                                               "the frame moves the detail's ETag (state revision)", TimeSpan.FromSeconds(10));
        var state = await UserStateAsync(h, h.Browse.Adult, movie);
        // Stored = session time − container start (≈ −0.021 s from FFmpeg 7.1's ffprobe for this AAC track, 0 from 8.1's).
        state["positionSeconds"]!.GetValue<double>().Should().BeApproximately(12.6 - PlaybackTestMedia.ProbeContainerStart(clip), 0.01);
        // The keyframe at or before 12.6 s is at 12 s: colour index 13 (12.5–13.5 would be 14; the next keyframe, 13 s, 14).
        Distance(await MeanColourAsync(h, h.Browse.Adult, frame + "?w=342"), Colour(13)).Should().BeLessThan(14, "the keyframe at or before the resume position");

        // Every userState of the title for this profile carries it: Continue and My List cards alike.
        var home = await h.Browse.JsonAsync(h.Browse.Adult, "home");
        var cards = RowCards(home).Where(c => c.Card["id"]!.GetValue<int>() == movie).ToList();
        cards.Select(c => c.Row).Should().Contain(["continue", "mylist"]);
        cards.Should().OnlyContain(c => c.Card["userState"]!["resumeFrame"]!.GetValue<string>() == frame);

        // Another profile at the same position never gets it (its own frame comes only from its own session).
        (await h.SendAsync(h.Browse.Kid, HttpMethod.Put, $"items/{movie}/state", new { positionSeconds = 12.6 })).StatusCode.Should().Be(HttpStatusCode.OK);
        (await UserStateAsync(h, h.Browse.Kid, movie)).ContainsKey("resumeFrame").Should().BeFalse("another profile's frame");
        var otherHome = await h.Browse.JsonAsync(h.Browse.Kid, "home");
        RowCards(otherHome).Should().Contain(c => c.Row == "continue" && c.Card["id"]!.GetValue<int>() == movie);
        otherHome.ToJsonString().Should().NotContain(frame[(frame.LastIndexOf('/') + 1)..]);

        // Watched: gone at once (read-time rule), and maintenance drops the row.
        (await h.SendAsync(h.Browse.Adult, HttpMethod.Post, $"items/{movie}/watched")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await UserStateAsync(h, h.Browse.Adult, movie)).ContainsKey("resumeFrame").Should().BeFalse();
        await h.Services.GetRequiredService<MediaJobService>().MaintainAsync(CancellationToken.None);
        await using var db = h.Browse.Db();
        (await db.MediaAssets.CountAsync(a => a.Kind == MediaAssetKind.ResumeFrame)).Should().Be(0, "maintenance drops frames of watched titles");
    }

    [FfmpegFact]
    public async Task A_new_position_keeps_the_old_frame_until_its_own_is_ready_which_then_replaces_it()
    {
        await using var h = await StartAsync();
        var movie = h.Movie();
        await h.UseMediaAsync(movie, ColourClip());
        await EndAtAsync(h, h.Browse.Adult, movie, 12.6);
        var first = await WaitFrameAsync(h, h.Browse.Adult, movie);

        // Hidden from Continue: gone at once (the next play shows the title again).
        (await h.SendAsync(h.Browse.Adult, HttpMethod.Delete, $"me/continue/{movie}")).IsSuccessStatusCode.Should().BeTrue();
        (await UserStateAsync(h, h.Browse.Adult, movie)).ContainsKey("resumeFrame").Should().BeFalse("removed from Continue watching");

        // Another session to 20.3 s: the stored position moved, but the picture of the previous stop stays — on this
        // device's Continue and on every other — until the frame of the new position is ready …
        var session = await h.CreateAsync(h.Browse.Adult, new { itemId = movie, startPositionSeconds = 15, profile = Profiles.Electron });
        (await h.SendAsync(h.Browse.Adult, HttpMethod.Post, Base(session) + "/progress", new { positionSeconds = 20.3, state = "paused" })).StatusCode.Should().Be(HttpStatusCode.OK);
        (await UserStateAsync(h, h.Browse.Adult, movie))["resumeFrame"]!.GetValue<string>().Should().Be(first, "the frame of 12.6 s stays until the new one is ready");
        // … and the frame of the new position replaces it once the session ends.
        (await h.SendAsync(h.Browse.Adult, HttpMethod.Delete, Base(session) + "?positionSeconds=20.3")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        var second = await WaitFrameAsync(h, h.Browse.Adult, movie, notThis: first);
        Distance(await MeanColourAsync(h, h.Browse.Adult, second + "?w=342"), Colour(21)).Should().BeLessThan(14, "the keyframe at 20 s");
        await EngineTestSupport.WaitUntilAsync(() =>
        {
            using var db = h.Browse.Db();
            return db.MediaAssets.Count(a => a.Kind == MediaAssetKind.ResumeFrame && a.CatalogItemId == movie) == 1;
        }, "the older frame's row is dropped when the newer one is ready", TimeSpan.FromSeconds(20));
    }

    [FfmpegFact]
    public async Task The_frame_is_at_the_keyframe_at_or_before_where_the_session_stopped_in_session_time()
    {
        await using var h = await StartAsync();
        var movie = h.Movie();
        await h.UseMediaAsync(movie, ColourClip("lead.mp4"));                      // MP4 starting 1.4 s in: Direct Play, t = source PTS
        var session = await h.CreateAsync(h.Browse.Adult, new { itemId = movie, startPositionSeconds = 0, profile = Profiles.Electron });
        session["method"]!.GetValue<string>().Should().Be("directPlay");
        (await h.SendAsync(h.Browse.Adult, HttpMethod.Post, Base(session) + "/progress", new { positionSeconds = 3.0, state = "playing" })).StatusCode.Should().Be(HttpStatusCode.OK);
        (await h.SendAsync(h.Browse.Adult, HttpMethod.Delete, Base(session) + "?positionSeconds=21.2")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        var frame = await WaitFrameAsync(h, h.Browse.Adult, movie);
        (await UserStateAsync(h, h.Browse.Adult, movie))["positionSeconds"]!.GetValue<double>().Should().BeApproximately(19.8, 0.05, "stored = t − container start (≈ 1.4 s)");
        // Session t 21.2 = source PTS 21.2: the keyframe at or before it is 20.4 (clip time 19, colour 20). Reading the stored 19.8
        // as a source time would show 19.4 (colour 19); the nearest keyframe would be 21.4 (colour 21).
        var colour = await MeanColourAsync(h, h.Browse.Adult, frame + "?w=342");
        Distance(colour, Colour(20)).Should().BeLessThan(14);
        Distance(colour, Colour(19)).Should().BeGreaterThan(20);
        Distance(colour, Colour(21)).Should().BeGreaterThan(20);
    }

    /// <summary> A context factory a test never uses. </summary>
    private sealed class ThrowingContexts : IDbContextFactory<MediaServerDbContext>
    {
        public MediaServerDbContext CreateDbContext() => throw new InvalidOperationException("not used");
    }

    /// <summary> Records <c>EXPLAIN QUERY PLAN</c> of every statement a context runs. </summary>
    private sealed class PlanRecorder : DbCommandInterceptor
    {
        public List<(string Sql, string Plan)> Plans { get; } = [];

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData,
                                                                                          InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            using var explain = command.Connection!.CreateCommand();
            explain.CommandText = "EXPLAIN QUERY PLAN " + command.CommandText;
            foreach (DbParameter parameter in command.Parameters)
            {
                var copy = explain.CreateParameter();
                copy.ParameterName = parameter.ParameterName;
                copy.Value = parameter.Value;
                explain.Parameters.Add(copy);
            }
            using var reader = explain.ExecuteReader();
            var plan = new List<string>();
            while (reader.Read()) plan.Add(reader.GetValue(3)?.ToString() ?? "");
            Plans.Add((command.CommandText, string.Join("\n", plan)));
            return ValueTask.FromResult(result);
        }
    }

    [Fact]
    public async Task The_frame_is_read_by_an_index_search_inside_the_own_state_statement()
    {
        using var data = await BrowseDatabase.CreateAsync(new SyntheticCatalogSpec(Movies: 40, Shows: 2, SeasonsPerShow: 1, EpisodesPerSeason: 3, Albums: 1));
        var movies = data.Catalog.OfType(CatalogItemType.Movie).Select(m => m.Id).Take(30).ToList();
        await using (var db = data.Context())
        {
            var file = data.Catalog.FileOf[movies[0]];
            foreach (var id in movies)
                db.UserItemStates.Add(new UserItemState { PlayerUserId = 1, CatalogItemId = id, PositionSeconds = 60, LastPlayedAt = DateTime.UtcNow, Completed = id == movies[2] });
            // Profile 1's frame of movie 0 at its position (and an older one 1.5 s off); profile 2's frame of movie 1 at profile 1's
            // position (never profile 1's); every other frame 1.5 s off. Frames carry the file version they were made
            // from — one of movie 3 does not (the file was replaced since).
            for (var user = 1; user <= 3; user++)
                foreach (var id in movies)
                    db.MediaAssets.Add(new MediaAsset
                    {
                        Kind = MediaAssetKind.ResumeFrame, LibraryFileId = file, CatalogItemId = id, PlayerUserId = user, ContentKey = TrickplayLayout.NewUrlKey(),
                        State = MediaAssetState.Ready, ParamsJson = "{}", UrlKey = TrickplayLayout.NewUrlKey(), ArtworkKey = TrickplayLayout.NewUrlKey(),
                        PositionSeconds = (user, id) == (1, movies[0]) || (user, id) == (1, movies[2]) ? 60.4 : (user, id) == (2, movies[1]) ? 60.2 : 61.5,
                        RequestedAt = DateTime.UtcNow, FileSize = (user, id) == (1, movies[3]) ? 999 : 1000,
                    });
            db.MediaAssets.Add(new MediaAsset
            {
                Kind = MediaAssetKind.ResumeFrame, LibraryFileId = file, CatalogItemId = movies[0], PlayerUserId = 1, ContentKey = TrickplayLayout.NewUrlKey(),
                State = MediaAssetState.Ready, ParamsJson = "{}", UrlKey = TrickplayLayout.NewUrlKey(), ArtworkKey = TrickplayLayout.NewUrlKey(),
                PositionSeconds = 58.5, RequestedAt = DateTime.UtcNow, FileSize = 1000,
            });
            await db.SaveChangesAsync();
        }
        Dictionary<int, (int? CatalogItemId, double? PositionSeconds, string? ArtworkKey)> keys;
        await using (var db = data.Context())
            keys = await db.MediaAssets.Where(a => a.PlayerUserId == 1).ToDictionaryAsync(a => a.Id, a => (a.CatalogItemId, a.PositionSeconds, a.ArtworkKey));
        var recorder = new PlanRecorder();
        await using (var db = new MediaServerDbContext(new DbContextOptionsBuilder<MediaServerDbContext>(data.Database.Options).AddInterceptors(recorder).Options))
        {
            var states = await UserStates.ReadAsync(db, TestPolicies.Principal(1, TestPolicies.Adult), movies.Select(id => (id, CatalogItemType.Movie)).ToList(), default);
            var tokens = Snacks.MediaServer.Api.Browse.PlayerArtworkTokens.For(db);
            string? Shown(int id)
                => states[id].ResumeFrame is { } url && tokens.TryResolvePrivate(url[Snacks.MediaServer.Api.Browse.PlayerArtworkTokens.UrlPrefix.Length..], out var key) ? key : null;
            states[movies[0]].ResumeFrame.Should().StartWith("/api/media/v1/artwork/", "this profile's frame within 1 s of its position");
            Shown(movies[0]).Should().Be(keys.Values.Single(k => k.CatalogItemId == movies[0] && k.PositionSeconds == 60.4).ArtworkKey, "the matching frame wins over an older one");
            // A title in progress shows its newest frame until one of its position is ready — the profile's own, never
            // another profile's at the right position; none for a watched title or a frame of another file version.
            Shown(movies[1]).Should().Be(keys.Values.Single(k => k.CatalogItemId == movies[1]).ArtworkKey);
            states[movies[2]].ResumeFrame.Should().BeNull("a watched title's");
            states[movies[3]].ResumeFrame.Should().BeNull("made from another version of the file");
            states.Where(s => s.Key != movies[2] && s.Key != movies[3]).Should().OnlyContain(s => s.Value.ResumeFrame != null);
        }
        // Maintenance drops the frames no title in progress shows (a watched title's too, whatever its stored position; frames of
        // profiles with no state) and keeps each in-progress title's newest one; the older one of movie 0 goes (a newer one is ready).
        var metadata = Directory.CreateTempSubdirectory("snacks-resume-stale-").FullName;
        try
        {
            var generator = new ResumeFrameGenerator(new ThrowingContexts(), new Snacks.MediaServer.Playback.Keyframes.KeyframeIndexService(
                                                         new Snacks.MediaServer.Playback.Keyframes.KeyframeIndexOptions { MetadataPathOverride = metadata }, () => metadata),
                                                     new ResumeFrameOptions());
            await using var db = data.Context();
            var kept = await db.MediaAssets.Where(a => a.PlayerUserId == 1 && a.CatalogItemId == movies[0] && a.PositionSeconds == 60.4).Select(a => a.Id).SingleAsync();
            var older = await db.MediaAssets.Where(a => a.PlayerUserId == 1 && a.CatalogItemId == movies[0] && a.PositionSeconds == 58.5).Select(a => a.Id).SingleAsync();
            var watched = await db.MediaAssets.Where(a => a.PlayerUserId == 1 && a.CatalogItemId == movies[2]).Select(a => a.Id).SingleAsync();
            var stale = await generator.StaleAsync(db, default);
            stale.Should().Contain(watched).And.NotContain(kept).And.HaveCount(movies.Count * 2 + 1, "profiles 2 and 3 have no state; profile 1 loses the watched title's frame");
            stale.Should().NotContain(older, "the newest ready frame of a title in progress stays (when a frame is made, the ready hook drops the older ones)");
        }
        finally
        {
            Directory.Delete(metadata, recursive: true);
        }
        var own = recorder.Plans.Where(p => p.Sql.Contains("\"MediaAssets\"", StringComparison.Ordinal)).ToList();
        own.Should().ContainSingle("the frame is read inside the own-state statement, not by a statement of its own");
        own[0].Plan.Should().Contain("IX_MediaAssets_PlayerUserId_CatalogItemId").And.NotContain("SCAN m", "an index search per own row");
        recorder.Plans.Should().NotContain(p => p.Plan.Contains("SCAN MediaAssets", StringComparison.Ordinal) || p.Plan.Contains("SCAN m\n", StringComparison.Ordinal));
    }

    /******************************************************************
     *  Bounded resume-frame work: late saves, queued jobs and windows
     ******************************************************************/

    [FfmpegFact]
    public async Task A_hundred_late_final_positions_on_one_ended_session_make_at_most_one_more_frame()
    {
        // DELETE …/sessions/{id}?positionSeconds= on an ENDED session must not queue a frame (and a new picture) on every call,
        // and the one late frame is of the stored position, not of the FIRST late position (13 s here).
        await using var h = await StartAsync(frames: new ResumeFrameOptions { SavedPerWindow = 0, LateFrameMaxWait = TimeSpan.FromMinutes(5) });
        var movie = h.Movie();
        var clip = ColourClip();
        await h.UseMediaAsync(movie, clip);
        var stored = 13 + 99 * 0.2 - PlaybackTestMedia.ProbeContainerStart(clip);     // session time − container start
        var originalsBefore = Originals(h);
        var session = await h.CreateAsync(h.Browse.Adult, new { itemId = movie, startPositionSeconds = 0, profile = Profiles.Electron });
        (await h.SendAsync(h.Browse.Adult, HttpMethod.Post, Base(session) + "/progress", new { positionSeconds = 3.0, state = "playing" })).StatusCode.Should().Be(HttpStatusCode.OK);
        (await h.SendAsync(h.Browse.Adult, HttpMethod.Delete, Base(session) + "?positionSeconds=12.6")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        var ended = await WaitFrameAsync(h, h.Browse.Adult, movie);

        var maxQueued = 0;
        for (var i = 0; i < 100; i++)
        {
            var position = (13 + i * 0.2).ToString(CultureInfo.InvariantCulture);     // up to 32.8 s of 40: still in progress
            (await h.SendAsync(h.Browse.Adult, HttpMethod.Delete, Base(session) + "?positionSeconds=" + position)).StatusCode.Should().Be(HttpStatusCode.NoContent,
                "a late final position is still saved");
            if (i % 10 == 0) maxQueued = Math.Max(maxQueued, await QueuedFramesAsync(h));
        }
        maxQueued = Math.Max(maxQueued, await QueuedFramesAsync(h));
        await WaitFramesSettledAsync(h);
        maxQueued.Should().BeLessThanOrEqualTo(1, "one queued frame at most");
        (Originals(h) - originalsBefore).Should().BeLessThanOrEqualTo(2, "the session's frame and one for the late position, never one per call");
        // A late position within a second of the one the ended session last wrote moves nothing, so the stored one is
        // within that second of the last.
        var final = (await UserStateAsync(h, h.Browse.Adult, movie))["positionSeconds"]!.GetValue<double>();
        final.Should().BeApproximately(stored, Snacks.MediaServer.Playback.Sessions.ProgressMark.Tolerance, "the last position (within a second) is stored");
        // … and the one late frame is of that position: the profile's userState shows it.
        await WaitFrameAsync(h, h.Browse.Adult, movie, notThis: ended);
        await WaitFramesSettledAsync(h);
        await using var db = h.Browse.Db();
        (await db.MediaAssets.Where(a => a.Kind == MediaAssetKind.ResumeFrame && a.State == MediaAssetState.Ready).Select(a => a.PositionSeconds).ToListAsync())
            .Should().ContainSingle().Which.Should().BeApproximately(final, 0.01, "the frame of the position stored last");
        (Originals(h) - originalsBefore).Should().BeLessThanOrEqualTo(2);
    }

    [FfmpegFact]
    public async Task A_replaced_frames_picture_is_deleted_at_once_unless_another_profiles_frame_shows_the_same_picture()
    {
        // M1/m7: replaced pictures stayed for the artwork collector's grace (≈ 30 h) and their tokens kept resolving.
        await using var h = await StartAsync(frames: new ResumeFrameOptions { SavedPerWindow = 0, PictureDeleteGrace = TimeSpan.Zero });
        var movie = h.Movie();
        await h.UseMediaAsync(movie, ColourClip());
        await EndAtAsync(h, h.Browse.Adult, movie, 12.6);
        var adultFirst = await WaitFrameAsync(h, h.Browse.Adult, movie);
        await EndAtAsync(h, h.Browse.Kid, movie, 12.6);
        var kidFrame = await WaitFrameAsync(h, h.Browse.Kid, movie);
        string shared;
        await using (var db = h.Browse.Db())
        {
            var keys = await db.MediaAssets.Where(a => a.Kind == MediaAssetKind.ResumeFrame && a.CatalogItemId == movie).Select(a => a.ArtworkKey).Distinct().ToListAsync();
            keys.Should().ContainSingle("two profiles at the same keyframe make the same picture");
            shared = keys[0]!;
        }
        var store = h.Services.GetRequiredService<Snacks.MediaServer.Catalog.Artwork.IArtworkStore>();

        // The adult moves on: its old frame is dropped, but the kid's frame still names the picture.
        await EndAtAsync(h, h.Browse.Adult, movie, 20.3);
        var adultSecond = await WaitFrameAsync(h, h.Browse.Adult, movie, notThis: adultFirst);
        await EngineTestSupport.WaitUntilAsync(() =>
        {
            using var db = h.Browse.Db();
            return db.MediaAssets.Count(a => a.Kind == MediaAssetKind.ResumeFrame && a.PlayerUserId == h.Browse.Adult.UserId) == 1;
        }, "the adult's older frame is dropped", TimeSpan.FromSeconds(20));
        store.GetInfo(shared).Should().NotBeNull("the kid's frame still shows it");
        (await h.SendAsync(h.Browse.Kid, HttpMethod.Get, kidFrame + "?w=342")).StatusCode.Should().Be(HttpStatusCode.OK);

        // The kid watches it: its frame goes, nothing names the picture any more, so it is deleted now (not in ≈ 30 h).
        (await h.SendAsync(h.Browse.Kid, HttpMethod.Post, $"items/{movie}/watched")).StatusCode.Should().Be(HttpStatusCode.OK);
        await h.Services.GetRequiredService<MediaJobService>().MaintainAsync(CancellationToken.None);
        store.GetInfo(shared).Should().BeNull("deleted from the artwork store at once");
        (await h.SendAsync(h.Browse.Kid, HttpMethod.Get, kidFrame + "?w=342")).StatusCode.Should().Be(HttpStatusCode.NotFound, "its token no longer resolves to a picture");
        adultSecond.Should().NotBe(kidFrame);
    }

    [FfmpegFact]
    public async Task A_newer_position_replaces_the_queued_frame_of_the_same_profile_and_title()
    {
        // One queued frame job per (profile, title) — a newer position replaces it instead of adding a row.
        await using var h = await StartAsync();
        var movie = h.Movie();
        var file = await h.UseMediaAsync(movie, ColourClip());
        var jobs = h.Services.GetRequiredService<MediaJobService>();
        await EngineTestSupport.WaitUntilAsync(() => jobs.IsRunning, "the job service runs", TimeSpan.FromSeconds(20));
        jobs.Pause();
        var frames = h.Services.GetRequiredService<ResumeFrameService>();
        foreach (var position in new[] { 12.6, 14.2, 16.0, 18.4, 20.3 })
        {
            (await h.SendAsync(h.Browse.Adult, HttpMethod.Put, $"items/{movie}/state", new { positionSeconds = position })).StatusCode.Should().Be(HttpStatusCode.OK);
            (await frames.RequestAsync(h.Browse.Adult.UserId, movie, file, default)).Should().Be(MediaJobRequestOutcome.Queued);
        }
        await using var db = h.Browse.Db();
        var queued = await db.MediaAssets.AsNoTracking().Where(a => a.Kind == MediaAssetKind.ResumeFrame && a.PlayerUserId == h.Browse.Adult.UserId).ToListAsync();
        queued.Should().ContainSingle("each newer position dropped the queued older frame").Which.PositionSeconds.Should().BeApproximately(20.3, 0.01);
        (await jobs.SnapshotAsync(default)).Queued["resumeFrame"].Values.Sum().Should().Be(1, "and its queue entry");
    }

    [FfmpegFact]
    public async Task Session_ends_ask_for_frames_within_a_per_profile_window()
    {
        // The window applies to session ends (and late saves) too, not only to positions saved with PUT.
        await using var h = await StartAsync(frames: new ResumeFrameOptions { SavedPerWindow = 0, EndedPerWindow = 1 });
        var movie = h.Movie();
        await h.UseMediaAsync(movie, ColourClip());
        await EndAtAsync(h, h.Browse.Adult, movie, 12.6);
        var first = await WaitFrameAsync(h, h.Browse.Adult, movie);
        await EndAtAsync(h, h.Browse.Adult, movie, 20.3);
        await Task.Delay(1500);
        await WaitFramesSettledAsync(h);
        // The window's one frame was used: no frame is made for 20.3 s — Continue keeps the previous stop's.
        (await UserStateAsync(h, h.Browse.Adult, movie))["resumeFrame"]!.GetValue<string>().Should().Be(first);
        await using var db = h.Browse.Db();
        (await db.MediaAssets.CountAsync(a => a.Kind == MediaAssetKind.ResumeFrame && a.PositionSeconds > 15)).Should().Be(0);
    }

    /******************************************************************
     *  Starved encodes, late frames and replaced pictures
     ******************************************************************/

    /// <summary> An ffmpeg stand-in that gets no CPU for 3 s before the real ffmpeg starts (bash, POSIX only like every real-ffmpeg suite). </summary>
    private string SleepFirst()
    {
        var path = Path.Combine(media.NewDirectory("resume-scripts"), "sleep-first.sh");
        File.WriteAllText(path, "#!/bin/bash\nsleep 3\nexec '" + PlaybackBinaries.FfmpegPath.Replace("'", "'\\''", StringComparison.Ordinal) + "' \"$@\"\n");
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return path;
    }

    [FfmpegFact]
    public async Task A_frame_whose_decode_waits_for_cpu_longer_than_the_stall_limit_is_made_without_a_failed_attempt()
    {
        // A background ffmpeg that gets no CPU for the stall limit (nice 19 behind busy encoders) must not be a counted failure
        // (three would refuse the title). The stall limit is CPU time: the job finishes and its row never counts an attempt.
        await using var h = await StartAsync(frames: new ResumeFrameOptions { SavedPerWindow = 0, StallCpu = TimeSpan.FromSeconds(1) },
                                             jobBinaries: new TestPlaybackBinaries { Ffmpeg = SleepFirst() });
        var movie = h.Movie();
        await h.UseMediaAsync(movie, ColourClip());
        await EndAtAsync(h, h.Browse.Adult, movie, 12.6);
        await WaitFrameAsync(h, h.Browse.Adult, movie);
        await using var db = h.Browse.Db();
        var row = await db.MediaAssets.AsNoTracking().SingleAsync(a => a.Kind == MediaAssetKind.ResumeFrame);
        (row.State, row.Attempts, row.Error).Should().Be((MediaAssetState.Ready, 0, (string?)null));
        (await h.Services.GetRequiredService<MediaJobService>().SnapshotAsync(default)).Failed.Should().Be(0);
    }

    [FfmpegFact]
    public async Task A_burst_of_late_final_positions_gets_one_frame_of_the_position_stored_last()
    {
        // The once-per-ended-session late frame is not taken for the first late position: another client's later late saves
        // would then leave the stored position without a frame (no resumeFrame at all).
        await using var h = await StartAsync(frames: new ResumeFrameOptions { SavedPerWindow = 0, LateFrameQuiet = TimeSpan.FromSeconds(2) });
        var movie = h.Movie();
        await h.UseMediaAsync(movie, ColourClip());
        var originalsBefore = Originals(h);
        var session = await h.CreateAsync(h.Browse.Adult, new { itemId = movie, startPositionSeconds = 0, profile = Profiles.Electron });
        (await h.SendAsync(h.Browse.Adult, HttpMethod.Post, Base(session) + "/progress", new { positionSeconds = 3.0, state = "playing" })).StatusCode.Should().Be(HttpStatusCode.OK);
        (await h.SendAsync(h.Browse.Adult, HttpMethod.Delete, Base(session) + "?positionSeconds=12.6")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        var ended = await WaitFrameAsync(h, h.Browse.Adult, movie);

        foreach (var position in new[] { 14.2, 18.4, 22.3, 26.8 })
        {
            (await h.SendAsync(h.Browse.Adult, HttpMethod.Delete, Base(session) + "?positionSeconds=" + position.ToString(CultureInfo.InvariantCulture)))
                .StatusCode.Should().Be(HttpStatusCode.NoContent);
            await Task.Delay(150);                                         // spaced, but inside the quiet time
        }
        var late = await WaitFrameAsync(h, h.Browse.Adult, movie, notThis: ended);
        // The keyframe at or before 26.8 s is at 26 s: colour index 27.
        Distance(await MeanColourAsync(h, h.Browse.Adult, late + "?w=342"), Colour(27)).Should().BeLessThan(14, "the frame of the position stored last");
        await WaitFramesSettledAsync(h);
        await using var db = h.Browse.Db();
        (await db.MediaAssets.CountAsync(a => a.Kind == MediaAssetKind.ResumeFrame && a.PositionSeconds > 13 && a.PositionSeconds < 26)).Should().Be(0, "no frame per call");
        (Originals(h) - originalsBefore).Should().BeLessThanOrEqualTo(2, "the session's frame and the late one");
    }

    [FfmpegFact]
    public async Task Pictures_of_frames_replaced_seconds_apart_are_deleted_by_a_later_maintenance_pass()
    {
        // Positions saved a few seconds apart replace frames whose pictures are younger than the two-minute grace; those must not
        // stay for the artwork collector (24 h): about a day's worth of pictures per profile.
        await using var h = await StartAsync(frames: new ResumeFrameOptions { SavedPerWindow = 20 });
        var movie = h.Movie();
        await h.UseMediaAsync(movie, ColourClip());
        var originalsBefore = Originals(h);
        string? frame = null;
        foreach (var position in new[] { 12.6, 18.4, 24.2, 30.1 })
        {
            (await h.SendAsync(h.Browse.Adult, HttpMethod.Put, $"items/{movie}/state", new { positionSeconds = position })).StatusCode.Should().Be(HttpStatusCode.OK);
            frame = await WaitFrameAsync(h, h.Browse.Adult, movie, notThis: frame);
        }
        await EngineTestSupport.WaitUntilAsync(() =>
        {
            using var db = h.Browse.Db();
            return db.MediaAssets.Count(a => a.Kind == MediaAssetKind.ResumeFrame && a.PlayerUserId == h.Browse.Adult.UserId) == 1;
        }, "the older frames are dropped", TimeSpan.FromSeconds(20));
        var generator = h.Services.GetServices<IMediaJobHandler>().OfType<ResumeFrameGenerator>().Single();
        (Originals(h) - originalsBefore).Should().Be(4, "the three replaced pictures were too young to delete at once (the race the grace guards)");
        generator.PendingPictureDeletes.Should().Be(3);

        // The grace passes (the pictures' times moved back an hour): the next maintenance pass deletes them; the shown one stays.
        var settings = h.Services.GetRequiredService<MediaServerSettingsStore>().Current;
        var root = Path.Combine(h.Services.GetRequiredService<MediaServerPaths>().ResolveMetadataPath(settings), "artwork", "originals");
        foreach (var original in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)) File.SetLastWriteTimeUtc(original, DateTime.UtcNow.AddHours(-1));
        await h.Services.GetRequiredService<MediaJobService>().MaintainAsync(CancellationToken.None);
        (Originals(h) - originalsBefore).Should().Be(1, "only the picture of the frame shown now is left");
        generator.PendingPictureDeletes.Should().Be(0);
        (await h.SendAsync(h.Browse.Adult, HttpMethod.Get, frame + "?w=342")).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Maintenance_drops_frames_of_purged_titles_and_keeps_only_the_newest_frames_of_a_profile()
    {
        // m3: frames whose title was purged (CatalogItemId set to null) were never stale; nothing bounded a profile's frames.
        using var data = await BrowseDatabase.CreateAsync(new SyntheticCatalogSpec(Movies: 12, Shows: 1, SeasonsPerShow: 1, EpisodesPerSeason: 2, Albums: 1));
        var movies = data.Catalog.OfType(CatalogItemType.Movie).Select(m => m.Id).Take(12).ToList();
        int orphan;
        await using (var db = data.Context())
        {
            var file = data.Catalog.FileOf[movies[0]];
            foreach (var id in movies)
                db.UserItemStates.Add(new UserItemState { PlayerUserId = 1, CatalogItemId = id, PositionSeconds = 60, LastPlayedAt = DateTime.UtcNow });
            foreach (var id in movies)                                       // 12 frames, each still at its profile's position
                db.MediaAssets.Add(new MediaAsset
                {
                    Kind = MediaAssetKind.ResumeFrame, LibraryFileId = file, CatalogItemId = id, PlayerUserId = 1, ContentKey = TrickplayLayout.NewUrlKey(),
                    State = MediaAssetState.Ready, ParamsJson = "{}", UrlKey = TrickplayLayout.NewUrlKey(), ArtworkKey = TrickplayLayout.NewUrlKey(), PositionSeconds = 60.2,
                    RequestedAt = DateTime.UtcNow,
                });
            var purged = new MediaAsset
            {
                Kind = MediaAssetKind.ResumeFrame, LibraryFileId = file, CatalogItemId = null, PlayerUserId = 2, ContentKey = TrickplayLayout.NewUrlKey(),
                State = MediaAssetState.Ready, ParamsJson = "{}", UrlKey = TrickplayLayout.NewUrlKey(), ArtworkKey = TrickplayLayout.NewUrlKey(), PositionSeconds = 60.2,
                RequestedAt = DateTime.UtcNow,
            };
            db.MediaAssets.Add(purged);
            await db.SaveChangesAsync();
            orphan = purged.Id;
        }
        var metadata = Directory.CreateTempSubdirectory("snacks-resume-ceiling-").FullName;
        try
        {
            var generator = new ResumeFrameGenerator(new ThrowingContexts(), new Snacks.MediaServer.Playback.Keyframes.KeyframeIndexService(
                                                         new Snacks.MediaServer.Playback.Keyframes.KeyframeIndexOptions { MetadataPathOverride = metadata }, () => metadata),
                                                     new ResumeFrameOptions { MaxPerProfile = 10 });
            await using var db = data.Context();
            var oldest = await db.MediaAssets.Where(a => a.PlayerUserId == 1).OrderBy(a => a.Id).Select(a => a.Id).Take(2).ToListAsync();
            var stale = await generator.StaleAsync(db, default);
            stale.Should().BeEquivalentTo(oldest.Append(orphan), "the purged title's frame, and profile 1's two oldest beyond its ten newest");
        }
        finally
        {
            Directory.Delete(metadata, recursive: true);
        }
    }
}
