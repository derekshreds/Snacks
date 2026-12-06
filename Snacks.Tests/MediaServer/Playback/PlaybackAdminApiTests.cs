using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Snacks.Hubs;
using Snacks.MediaServer;
using Snacks.MediaServer.Admin;
using Snacks.MediaServer.Data;
using Snacks.MediaServer.Playback.Extras;
using Snacks.MediaServer.Playback.Ffmpeg;
using Snacks.Tests.MediaServer.Accounts;
using Snacks.Tests.MediaServer.Browse;
using Snacks.Tests.Pipeline;
using Xunit;

namespace Snacks.Tests.MediaServer.Playback;

/// <summary>
///     The admin playback pages' APIs — History (<c>GET /api/media-server/history</c>: every profile's plays, newest
///     first, names, device, method, node and the stretch watched; filters and paging), Now playing's additions to
///     <c>GET /api/media-server/sessions</c> (profile name, type, duration, the server-side buffer), Background jobs
///     (<c>GET /api/media-server/jobs</c>, pause/resume saved as the lasting switch, a later settings change deciding again),
///     Encoders (<c>GET /api/media-server/encoders</c>), the <c>MediaServerPlaybackStatus</c> push (counts only) and the resume
///     frame of a position saved without a session (<c>PUT /items/{id}/state</c>, bounded per profile). Synthetic names only.
/// </summary>
[Collection("EnvConfigOverrides")]                    // the harnesses set SNACKS_WORK_DIR (MediaServerTestSupport)
public sealed class PlaybackAdminApiTests(PlaybackTestMedia media) : IClassFixture<PlaybackTestMedia>
{
    private static async Task<JsonObject> AdminJsonAsync(AccountsHarness accounts, string path, HttpStatusCode expected = HttpStatusCode.OK)
    {
        var response = await accounts.AdminAsync(HttpMethod.Get, path);
        var text = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(expected, text);
        return JsonNode.Parse(text)!.AsObject();
    }

    /******************************************************************
     *  History
     ******************************************************************/

    [Fact]
    public async Task History_lists_every_profiles_plays_newest_first_with_names_device_method_node_and_the_stretch_watched_and_filters_and_pages()
    {
        await using var h = await BrowseHarness.StartAsync();
        await h.Accounts.EnableAdminAuthAsync();                          // history needs control-panel sign-in
        var start = new DateTime(2026, 10, 1, 12, 0, 0, DateTimeKind.Utc);
        int movie, episode, adultDevice, kidDevice;
        string episodeShow;
        await using (var db = h.Db())
        {
            movie   = await db.CatalogItems.Where(i => i.Type == CatalogItemType.Movie).OrderBy(i => i.Id).Select(i => i.Id).FirstAsync();
            var ep  = await db.CatalogItems.Where(i => i.Type == CatalogItemType.Episode && i.GrandparentId != null).OrderBy(i => i.Id).FirstAsync();
            episode = ep.Id;
            episodeShow = await db.CatalogItems.Where(i => i.Id == ep.GrandparentId).Select(i => i.Title).FirstAsync();
            adultDevice = await db.PlayerDevices.Where(d => d.PlayerUserId == h.Adult.UserId).Select(d => d.Id).FirstAsync();
            kidDevice   = await db.PlayerDevices.Where(d => d.PlayerUserId == h.Kid.UserId).Select(d => d.Id).FirstAsync();
            db.PlaybackHistory.AddRange(
                new PlaybackHistory { PlayerUserId = h.Adult.UserId, CatalogItemId = movie, TitleSnapshot = "Synthetic Movie Then", DeviceId = adultDevice,
                                      StartedAt = start, EndedAt = start.AddMinutes(50), StartPosition = 600, EndPosition = 3000, PlayMethod = PlayMethod.Transcode,
                                      VideoNode = "node-synthetic-a" },
                new PlaybackHistory { PlayerUserId = h.Kid.UserId, CatalogItemId = episode, TitleSnapshot = "Synthetic Episode", DeviceId = kidDevice,
                                      StartedAt = start.AddDays(1), EndedAt = start.AddDays(1).AddMinutes(30), StartPosition = 0, EndPosition = 1500,
                                      Completed = true, PlayMethod = PlayMethod.DirectPlay },
                new PlaybackHistory { PlayerUserId = h.Adult.UserId, CatalogItemId = movie, TitleSnapshot = "Synthetic Movie Again", DeviceId = null,
                                      StartedAt = start.AddDays(2), EndedAt = start.AddDays(2).AddMinutes(5), StartPosition = 3000, EndPosition = 2900,
                                      PlayMethod = PlayMethod.DirectStream });
            await db.SaveChangesAsync();
        }

        var all = await AdminJsonAsync(h.Accounts, "/api/media-server/history");
        all["total"]!.GetValue<int>().Should().Be(3);
        var items = all["items"]!.AsArray().Select(i => i!.AsObject()).ToList();
        items.Select(i => i["title"]!.GetValue<string>()).Should().Equal("Synthetic Movie Again", "Synthetic Episode", "Synthetic Movie Then");

        var latest = items[0];
        latest["deviceId"].Should().BeNull("the device was deleted; the row stays");
        latest["deviceName"].Should().BeNull();
        latest["method"]!.GetValue<string>().Should().Be("directStream");
        latest["watchedSeconds"]!.GetValue<double>().Should().Be(0, "a play that ended before it started counts nothing, never a negative span");
        latest["elapsedSeconds"]!.GetValue<double>().Should().Be(300);

        var kidRow = items[1];
        kidRow["profileName"]!.GetValue<string>().Should().NotBeNullOrEmpty();
        kidRow["userId"]!.GetValue<int>().Should().Be(h.Kid.UserId);
        kidRow["itemType"]!.GetValue<string>().Should().Be("episode");
        kidRow["showTitle"]!.GetValue<string>().Should().Be(episodeShow);
        kidRow["seasonNumber"].Should().NotBeNull();
        kidRow["completed"]!.GetValue<bool>().Should().BeTrue();
        kidRow["deviceName"]!.GetValue<string>().Should().NotBeNullOrEmpty();
        kidRow["method"]!.GetValue<string>().Should().Be("directPlay");

        var first = items[2];
        first["videoNode"]!.GetValue<string>().Should().Be("node-synthetic-a");
        first["method"]!.GetValue<string>().Should().Be("transcode");
        first["watchedSeconds"]!.GetValue<double>().Should().Be(2400);
        first["startedAt"]!.GetValue<DateTime>().ToUniversalTime().Should().Be(start, "UTC on the wire");
        first["showTitle"].Should().BeNull("a movie has no show");

        // Filter options: every profile and the devices.
        all["profiles"]!.AsArray().Select(p => p!["id"]!.GetValue<int>()).Should().Contain([h.Adult.UserId, h.Kid.UserId, h.Library.UserId]);
        all["devices"]!.AsArray().Select(d => d!["id"]!.GetValue<int>()).Should().Contain([adultDevice, kidDevice]);

        // Filters: profile, device, title, date range (from inclusive, to exclusive).
        (await AdminJsonAsync(h.Accounts, $"/api/media-server/history?userId={h.Adult.UserId}"))["total"]!.GetValue<int>().Should().Be(2);
        (await AdminJsonAsync(h.Accounts, $"/api/media-server/history?deviceId={kidDevice}"))["items"]!.AsArray().Single()!["title"]!.GetValue<string>().Should().Be("Synthetic Episode");
        (await AdminJsonAsync(h.Accounts, $"/api/media-server/history?itemId={movie}"))["total"]!.GetValue<int>().Should().Be(2);
        var day = await AdminJsonAsync(h.Accounts, "/api/media-server/history?from=" + Uri.EscapeDataString(start.AddDays(1).ToString("O", CultureInfo.InvariantCulture))
                                                    + "&to=" + Uri.EscapeDataString(start.AddDays(2).ToString("O", CultureInfo.InvariantCulture)));
        day["items"]!.AsArray().Select(i => i!["title"]!.GetValue<string>()).Should().Equal("Synthetic Episode");
        // An offset instant is the same instant.
        (await AdminJsonAsync(h.Accounts, "/api/media-server/history?from=" + Uri.EscapeDataString("2026-10-03T14:00:00+02:00")))["total"]!.GetValue<int>().Should().Be(1);

        // Paging: newest first, one per page.
        var second = await AdminJsonAsync(h.Accounts, "/api/media-server/history?skip=1&take=1");
        second["total"]!.GetValue<int>().Should().Be(3);
        second["items"]!.AsArray().Single()!["title"]!.GetValue<string>().Should().Be("Synthetic Episode");
        (await AdminJsonAsync(h.Accounts, "/api/media-server/history?skip=5"))["items"]!.AsArray().Should().BeEmpty();
    }

    [Fact]
    public async Task History_names_every_invalid_parameter_and_answers_server_disabled_while_the_media_server_is_off()
    {
        await using var h = await BrowseHarness.StartAsync();
        await h.Accounts.EnableAdminAuthAsync();
        var bad = await AdminJsonAsync(h.Accounts, "/api/media-server/history?take=0&skip=-1&userId=x&from=yesterday", HttpStatusCode.BadRequest);
        bad["error"]!.GetValue<string>().Should().Be("bad_request");
        var message = bad["message"]!.GetValue<string>();
        message.Should().Contain("take").And.Contain("skip").And.Contain("userId").And.Contain("from");
        (await AdminJsonAsync(h.Accounts, "/api/media-server/history?from=2026-10-02T00:00:00Z&to=2026-10-01T00:00:00Z", HttpStatusCode.BadRequest))["message"]!
            .GetValue<string>().Should().Contain("later");
        (await AdminJsonAsync(h.Accounts, "/api/media-server/history?take=201", HttpStatusCode.BadRequest))["message"]!.GetValue<string>().Should().Contain("200");

        await h.Accounts.SetEnabledAsync(false);
        foreach (var path in new[] { "/api/media-server/history", "/api/media-server/jobs", "/api/media-server/encoders", "/api/media-server/sessions" })
            (await AdminJsonAsync(h.Accounts, path, HttpStatusCode.NotFound))["error"]!.GetValue<string>().Should().Be("server_disabled", path);
        foreach (var path in new[] { "/api/media-server/jobs/pause", "/api/media-server/jobs/resume" })
            (await h.Accounts.AdminAsync(HttpMethod.Post, path, new { })).StatusCode.Should().Be(HttpStatusCode.NotFound, path);
        // (The pages themselves — /media-server/now-playing, /history, /encoders, /jobs — need the published app's views: their
        // 404 while off and 200 while on are checked by e2e 07.)
    }

    [Fact]
    public async Task History_needs_control_panel_sign_in()
    {
        // As with the parental controls: a lasting log of every profile's viewing (kids
        // included) is not readable by the whole local network while sign-in is off.
        await using var h = await BrowseHarness.StartAsync();
        await h.Accounts.DisableAdminAuthAsync();                         // the default of a real install
        var refused = await AdminJsonAsync(h.Accounts, "/api/media-server/history", HttpStatusCode.BadRequest);
        refused["error"]!.GetValue<string>().Should().Be("admin_auth_required");
        refused["message"]!.GetValue<string>().Should().Contain("sign-in");
        (await AdminJsonAsync(h.Accounts, "/api/media-server/sessions")).ContainsKey("items").Should().BeTrue("Now playing stays readable on the local network");
        await h.Accounts.EnableAdminAuthAsync();
        (await AdminJsonAsync(h.Accounts, "/api/media-server/history")).ContainsKey("items").Should().BeTrue();
    }

    /******************************************************************
     *  Cross-site request guard
     ******************************************************************/

    [Fact]
    public async Task Unsafe_admin_requests_a_cross_site_page_could_forge_are_refused_and_the_control_panels_are_not()
    {
        await using var h = await BrowseHarness.StartAsync();
        var jobs = h.Services.GetRequiredService<MediaJobService>();
        await EngineTestSupport.WaitUntilAsync(() => jobs.IsRunning, "the job service runs", TimeSpan.FromSeconds(20));
        await h.Accounts.DisableAdminAuthAsync();                         // sign-in off (the default): the local network is trusted
        using var bare = new HttpClient { BaseAddress = h.Accounts.Client.BaseAddress };   // no key, no header: what a cross-site page sends

        // A body-less POST (what fetch(…, {mode: 'no-cors'}) or a form can send) → 403; nothing changed.
        foreach (var path in new[] { "/api/media-server/jobs/pause", "/api/media-server/jobs/retry-failed", "/api/media-server/encoders/retest" })
        {
            var forged = await bare.PostAsync(path, null);
            forged.StatusCode.Should().Be(HttpStatusCode.Forbidden, path);
            JsonNode.Parse(await forged.Content.ReadAsStringAsync())!["error"]!.GetValue<string>().Should().Be("forbidden");
        }
        (await bare.PostAsync("/api/media-server/jobs/pause", new StringContent("x", System.Text.Encoding.UTF8, "text/plain"))).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await bare.DeleteAsync("/api/media-server/sessions/no-such-session")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        jobs.Paused.Should().BeFalse("the forged pause did nothing");
        (await bare.GetAsync("/api/media-server/jobs")).StatusCode.Should().Be(HttpStatusCode.OK, "reads are not guarded");

        // The control panel (X-Requested-With), a JSON body, or the API key pass.
        using (var request = new HttpRequestMessage(HttpMethod.Post, "/api/media-server/jobs/pause"))
        {
            request.Headers.Add("X-Requested-With", "XMLHttpRequest");
            (await bare.SendAsync(request)).StatusCode.Should().Be(HttpStatusCode.OK);
        }
        jobs.Paused.Should().BeTrue();
        (await bare.PostAsync("/api/media-server/jobs/resume", new StringContent("{}", System.Text.Encoding.UTF8, "application/json"))).StatusCode.Should().Be(HttpStatusCode.OK);
        jobs.Paused.Should().BeFalse();
        var retried = await (await h.Accounts.AdminAsync(HttpMethod.Post, "/api/media-server/jobs/retry-failed")).Content.ReadAsStringAsync();
        JsonNode.Parse(retried)!["retried"]!.GetValue<int>().Should().Be(0);
        JsonNode.Parse(retried)!["jobs"]!["running"]!.GetValue<bool>().Should().BeTrue();

        // Off: the module's own answer comes first, as before.
        await h.Accounts.SetEnabledAsync(false);
        var off = await bare.PostAsync("/api/media-server/jobs/pause", null);
        off.StatusCode.Should().Be(HttpStatusCode.NotFound);
        JsonNode.Parse(await off.Content.ReadAsStringAsync())!["error"]!.GetValue<string>().Should().Be("server_disabled");
    }

    /******************************************************************
     *  Background jobs
     ******************************************************************/

    [Fact]
    public async Task Pause_and_resume_save_the_lasting_switch_and_a_later_settings_change_decides_again()
    {
        await using var h = await BrowseHarness.StartAsync();
        var jobs = h.Services.GetRequiredService<MediaJobService>();
        var store = h.Services.GetRequiredService<MediaServerSettingsStore>();
        await EngineTestSupport.WaitUntilAsync(() => jobs.IsRunning, "the job service runs", TimeSpan.FromSeconds(20));

        var view = await AdminJsonAsync(h.Accounts, "/api/media-server/jobs");
        view["running"]!.GetValue<bool>().Should().BeTrue();
        view["paused"]!.GetValue<bool>().Should().BeFalse();
        view["pausedPinned"]!.GetValue<bool>().Should().BeFalse();
        view["concurrency"]!.GetValue<int>().Should().Be(1);
        view["disk"]!.AsArray().Select(d => d!["kind"]!.GetValue<string>()).Should().BeEquivalentTo("trickplay", "preview", "resumeFrame", "markers");
        view["settings"]!["trickplayCacheMaxGb"]!.GetValue<int>().Should().Be(20);
        view["settings"]!["previewCacheMaxGb"]!.GetValue<int>().Should().Be(10);
        view["libraries"]!.AsArray().Should().NotBeEmpty("the synthetic catalog's video libraries");

        var paused = await (await h.Accounts.AdminAsync(HttpMethod.Post, "/api/media-server/jobs/pause", new { })).Content.ReadAsStringAsync();
        JsonNode.Parse(paused)!["paused"]!.GetValue<bool>().Should().BeTrue();
        JsonNode.Parse(paused)!["pausedSetting"]!.GetValue<bool>().Should().BeTrue();
        store.Current.MediaJobsPaused.Should().BeTrue("pause is the lasting switch, saved");
        jobs.Paused.Should().BeTrue();

        (await h.Accounts.AdminAsync(HttpMethod.Post, "/api/media-server/jobs/resume", new { })).StatusCode.Should().Be(HttpStatusCode.OK);
        store.Current.MediaJobsPaused.Should().BeFalse();
        jobs.Paused.Should().BeFalse();

        // A runtime override from before never masks a later change of the setting (the Settings tab).
        jobs.Resume();
        var settings = (await AdminJsonAsync(h.Accounts, "/api/media-server/settings"))["settings"]!.AsObject();
        settings["mediaJobsPaused"] = true;
        (await h.Accounts.AdminAsync(HttpMethod.Put, "/api/media-server/settings", settings)).StatusCode.Should().Be(HttpStatusCode.OK);
        jobs.Paused.Should().BeTrue("the saved switch decides once it changed");
        // … while a save that leaves it alone keeps a runtime override.
        jobs.Resume();
        settings["serverName"] = "Synthetic Server";
        (await h.Accounts.AdminAsync(HttpMethod.Put, "/api/media-server/settings", settings)).StatusCode.Should().Be(HttpStatusCode.OK);
        jobs.Paused.Should().BeFalse();
    }

    /******************************************************************
     *  Now playing, encoders, the playback push
     ******************************************************************/

    [FfmpegFact]
    public async Task The_sessions_view_names_the_profile_and_shows_what_is_ready_ahead_and_the_push_carries_counts_only()
    {
        var hub = new RecordingHubContext();
        await using var h = await SessionHarness.StartAsync(services: s => s.AddSingleton<IHubContext<TranscodingHub>>(hub));
        var movie = h.Movie();
        await h.UseMediaAsync(movie, media.Get("h264.mkv"));
        string adultName;
        await using (var db = h.Browse.Db())
            adultName = await db.PlayerUsers.Where(u => u.Id == h.Browse.Adult.UserId).Select(u => u.DisplayName).FirstAsync();

        var session = await h.CreateAsync(h.Browse.Adult, new { itemId = movie, startPositionSeconds = 0, subtitleId = "off", profile = Profiles.MseOnly });
        session["method"]!.GetValue<string>().Should().Be("directStream");
        var id = session["sessionId"]!.GetValue<string>();
        // The start is pushed (coalesced: one push per window).
        await EngineTestSupport.WaitUntilAsync(() => hub.Sent.Any(m => Count(m, "sessions") == 1 && Count(m, "created") == 1), "a push when the session started",
                                               TimeSpan.FromSeconds(10));
        var basePath = "/api/media/v1/playback/sessions/" + id + "/";
        var master = await h.TextAsync(h.Browse.Adult, session["playbackUrl"]!.GetValue<string>());
        var video = master.Split('\n').First(l => l.StartsWith("video/", StringComparison.Ordinal)).Trim();
        var folder = video[..video.LastIndexOf('/')];
        await h.TextAsync(h.Browse.Adult, basePath + video);
        await h.BytesAsync(h.Browse.Adult, basePath + folder + "/init.mp4", Retried503.Preparing);
        for (var n = 0; n < 3; n++) await h.BytesAsync(h.Browse.Adult, basePath + folder + $"/{n}.m4s", Retried503.Preparing);
        await h.SendAsync(h.Browse.Adult, HttpMethod.Post, basePath + "progress", new { positionSeconds = 0.0, state = "playing" });

        JsonObject row = null!;
        await EngineTestSupport.WaitUntilAsync(() =>
        {
            var list = AdminJsonAsync(h.Browse.Accounts, "/api/media-server/sessions").GetAwaiter().GetResult();
            row = list["items"]!.AsArray().Single(i => i!["sessionId"]!.GetValue<string>() == id)!.AsObject();
            return row["readyAheadSeconds"]?.GetValue<double>() > 0;
        }, "the copied segments are ready ahead of the player", TimeSpan.FromSeconds(30));
        row["profileName"]!.GetValue<string>().Should().Be(string.IsNullOrWhiteSpace(adultName) ? "adult-profile" : adultName);
        row["itemType"]!.GetValue<string>().Should().Be("movie");
        row["durationSeconds"]!.GetValue<double>().Should().BeGreaterThan(0);
        row["readyAheadSeconds"]!.GetValue<double>().Should().BeLessThanOrEqualTo(row["durationSeconds"]!.GetValue<double>());

        // Direct Play has no server-side buffer; an episode names its show, season and number.
        int episode;
        string show;
        await using (var db = h.Browse.Db())
        {
            var ep = await db.CatalogItems.Where(i => i.Type == CatalogItemType.Episode && i.GrandparentId != null && i.ParentIndex != null && i.Index != null)
                             .OrderBy(i => i.Id).FirstAsync();
            episode = ep.Id;
            show = await db.CatalogItems.Where(i => i.Id == ep.GrandparentId).Select(i => i.Title).FirstAsync();
        }
        await h.UseMediaAsync(episode, media.Get("h264.mkv"));
        var direct = await h.CreateAsync(h.Browse.Adult, new { itemId = episode, startPositionSeconds = 0, subtitleId = "off", profile = Profiles.Electron });
        direct["method"]!.GetValue<string>().Should().Be("directPlay");
        var directRow = (await AdminJsonAsync(h.Browse.Accounts, "/api/media-server/sessions"))["items"]!.AsArray()
                        .Single(i => i!["sessionId"]!.GetValue<string>() == direct["sessionId"]!.GetValue<string>())!;
        directRow["readyAheadSeconds"].Should().BeNull();
        directRow["itemType"]!.GetValue<string>().Should().Be("episode");
        directRow["showTitle"]!.GetValue<string>().Should().Be(show);
        directRow["seasonNumber"].Should().NotBeNull();
        directRow["episodeNumber"].Should().NotBeNull();
        row["showTitle"].Should().BeNull("a movie has no show");

        foreach (var s in new[] { id, direct["sessionId"]!.GetValue<string>() })
            (await h.SendAsync(h.Browse.Adult, HttpMethod.Delete, "/api/media/v1/playback/sessions/" + s)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        await EngineTestSupport.WaitUntilAsync(() => hub.Sent.Any(m => Count(m, "sessions") == 0 && Count(m, "ended") == 2),
                                               "a push after the last session ended", TimeSpan.FromSeconds(15));
        var pushes = hub.Sent.Where(m => m.Method == MediaPlaybackStatusBroadcaster.EventName).ToList();
        pushes.Should().NotBeEmpty();
        foreach (var push in pushes)
            JsonSerializer.SerializeToElement(push.Payload).EnumerateObject().Select(p => p.Name).Should().BeEquivalentTo(["sessions", "created", "ended"],
                "counts only: no title, profile or session id reaches every control-panel tab");
    }

    [FfmpegFact]
    public async Task The_encoders_view_lists_this_servers_encoders_with_their_self_tests_tone_mappers_and_speeds()
    {
        await using var h = await SessionHarness.StartAsync();
        var view = await AdminJsonAsync(h.Browse.Accounts, "/api/media-server/encoders");
        view["probed"]!.GetValue<bool>().Should().BeTrue();
        var h264 = view["h264Encoder"]!.GetValue<string>();
        h264.Should().NotBeNullOrEmpty();
        var encoders = view["encoders"]!.AsArray().Select(e => e!.AsObject()).ToList();
        encoders.Should().Contain(e => e["encoder"]!.GetValue<string>() == h264 && e["role"]!.GetValue<string>() == "h264");
        encoders.Should().Contain(e => e["encoder"]!.GetValue<string>() == PlaybackEncoders.Libx264, "the software fallback is always listed");
        encoders.Should().OnlyContain(e => e["signatureId"]!.GetValue<string>().Length > 0 && e["device"] != null);
        view["toneMappers"]!.AsArray().Should().NotBeNull();
        view["speeds"]!.AsArray().Should().NotBeNull();
        view["nodes"]!.AsArray().Should().BeEmpty("no cluster node here");

        // Re-test forgets and runs again (the existing route the page's button calls); the view keeps answering meanwhile.
        (await h.Browse.Accounts.AdminAsync(HttpMethod.Post, "/api/media-server/encoders/retest", new { })).StatusCode.Should().Be(HttpStatusCode.Accepted);
        (await AdminJsonAsync(h.Browse.Accounts, "/api/media-server/encoders"))["probed"]!.GetValue<bool>().Should().BeTrue();
    }

    /******************************************************************
     *  Resume frames of positions saved without a session
     ******************************************************************/

    [FfmpegFact]
    public async Task A_position_saved_without_a_session_gets_its_resume_frame_and_a_profile_cannot_queue_more_than_its_window_allows()
    {
        await using var h = await SessionHarness.StartAsync(services: s => s.AddSingleton(new ResumeFrameOptions { SavedPerWindow = 2 }));
        var movie = h.Movie();
        await h.UseMediaAsync(movie, media.Get("h264.mkv"));
        var jobs = h.Services.GetRequiredService<MediaJobService>();
        await EngineTestSupport.WaitUntilAsync(() => jobs.IsRunning, "the job service runs", TimeSpan.FromSeconds(20));

        var change = await h.Browse.MutateAsync(h.Browse.Adult, HttpMethod.Put, $"items/{movie}/state", new { positionSeconds = 12 });
        change["changed"]!.AsArray().Should().NotBeEmpty();
        string? frame = null;
        await EngineTestSupport.WaitUntilAsync(() =>
        {
            frame = h.Browse.JsonAsync(h.Browse.Adult, $"items/{movie}").GetAwaiter().GetResult()["userState"]!["resumeFrame"]?.GetValue<string>();
            return frame != null;
        }, "the saved position gets its resume frame", TimeSpan.FromSeconds(60));
        frame.Should().StartWith("/api/media/v1/artwork/");

        // The profile's second save in the window gets its frame; the third asks for nothing.
        await h.Browse.MutateAsync(h.Browse.Adult, HttpMethod.Put, $"items/{movie}/state", new { positionSeconds = 16 });
        await EngineTestSupport.WaitUntilAsync(() => RowsAsync(h).GetAwaiter().GetResult().Any(p => Math.Abs(p - 16) < 0.5), "the second save's job", TimeSpan.FromSeconds(30));
        await h.Browse.MutateAsync(h.Browse.Adult, HttpMethod.Put, $"items/{movie}/state", new { positionSeconds = 20 });
        await Task.Delay(1500);
        var positions = await RowsAsync(h);
        positions.Should().NotContain(p => Math.Abs(p - 20) < 0.5, "the third save in the window is dropped");

        // A completion asks for nothing.
        await h.Browse.MutateAsync(h.Browse.Adult, HttpMethod.Put, $"items/{movie}/state", new { completed = true });
        await Task.Delay(500);
        (await RowsAsync(h)).Should().HaveCount(positions.Count);

        static async Task<List<double>> RowsAsync(SessionHarness harness)
        {
            await using var db = harness.Browse.Db();
            return await db.MediaAssets.Where(a => a.Kind == MediaAssetKind.ResumeFrame).Select(a => a.PositionSeconds ?? -1).ToListAsync();
        }
    }

    /******************************************************************
     *  Helpers
     ******************************************************************/

    private static int Count(SentMessage message, string name)
        => JsonSerializer.SerializeToElement(message.Payload).TryGetProperty(name, out var value) ? value.GetInt32() : -1;

    private sealed record SentMessage(string Method, object? Payload);

    private sealed class RecordingHubContext : IHubContext<TranscodingHub>, IHubClients, IClientProxy
    {
        public ConcurrentQueue<SentMessage> Sent { get; } = new();

        IHubClients IHubContext<TranscodingHub>.Clients => this;

        IGroupManager IHubContext<TranscodingHub>.Groups => throw new NotSupportedException();

        public IClientProxy All => this;

        public IClientProxy AllExcept(IReadOnlyList<string> excludedConnectionIds) => this;

        public IClientProxy Client(string connectionId) => this;

        public IClientProxy Clients(IReadOnlyList<string> connectionIds) => this;

        public IClientProxy Group(string groupName) => this;

        public IClientProxy Groups(IReadOnlyList<string> groupNames) => this;

        public IClientProxy GroupExcept(string groupName, IReadOnlyList<string> excludedConnectionIds) => this;

        public IClientProxy User(string userId) => this;

        public IClientProxy Users(IReadOnlyList<string> userIds) => this;

        public Task SendCoreAsync(string method, object?[] args, CancellationToken cancellationToken = default)
        {
            Sent.Enqueue(new SentMessage(method, args.FirstOrDefault()));
            return Task.CompletedTask;
        }
    }
}
