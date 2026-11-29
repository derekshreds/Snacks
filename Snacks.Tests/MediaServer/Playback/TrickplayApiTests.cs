using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Snacks.MediaServer.Data;
using Snacks.MediaServer.Playback.Extras;
using Snacks.Tests.Pipeline;
using Xunit;

namespace Snacks.Tests.MediaServer.Playback;

/// <summary>
///     Trickplay through the player API with the real (bundled) ffmpeg: a session's
///     <c>trickplayUrl</c>, its manifest (made on demand at session create; session-authorized in memory), the sheet route
///     (immutable, one range, unguessable keys, no database), <c>features.trickplay</c>, the Continue cards' session-free
///     reference — only of the version the profile's Resume would play, only on Continue cards — and the detail-open trigger's
///     bounds. Synthetic catalog and lavfi clips.
/// </summary>
[Collection("EnvConfigOverrides")]
public sealed partial class TrickplayApiTests(PlaybackTestMedia media) : IClassFixture<PlaybackTestMedia>
{
    [GeneratedRegex(@"^/api/media/v1/trickplay/[A-Fa-f0-9]{64}\.jpg$")]
    private static partial Regex PlayerSheetUrl();

    private static string Base(JsonObject session) => "/api/media/v1/playback/sessions/" + session["sessionId"]!.GetValue<string>() + "/";

    [FfmpegFact]
    public async Task A_session_gets_a_manifest_made_on_demand_and_immutable_sheets_served_from_memory_and_files_only()
    {
        await using var h = await SessionHarness.StartAsync();
        var server = JsonNode.Parse(await (await h.SendAsync(null, HttpMethod.Get, "server")).Content.ReadAsStringAsync())!;
        server["features"]!["trickplay"]!.GetValue<bool>().Should().BeTrue();

        var movie = h.Movie();
        await h.UseMediaAsync(movie, media.Get("h264.mkv"));
        var session = await h.CreateAsync(h.Browse.Adult, new { itemId = movie, profile = Profiles.Electron });
        session["trickplayUrl"]!.GetValue<string>().Should().Be(Base(session) + "trickplay.json", "no query — the player shell's route declares none and refuses any");

        var response = await h.SendAsync(h.Browse.Adult, HttpMethod.Get, session["trickplayUrl"]!.GetValue<string>());
        var text = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, "made at session create; the route waits for it: " + text);
        response.Headers.CacheControl!.NoStore.Should().BeTrue();
        var manifest = JsonNode.Parse(text)!.AsObject();
        manifest["intervalSeconds"]!.GetValue<double>().Should().Be(5, "a 24 s clip");
        (manifest["tileWidth"]!.GetValue<int>(), manifest["tileHeight"]!.GetValue<int>()).Should().Be((640, 360));
        (manifest["columns"]!.GetValue<int>(), manifest["rows"]!.GetValue<int>()).Should().Be((5, 5));
        var sheets = manifest["sheets"]!.AsArray().Select(s => s!.GetValue<string>()).ToList();
        sheets.Should().ContainSingle().And.OnlyContain(url => PlayerSheetUrl().IsMatch(url));
        manifest.ContainsKey("timeOffsetSeconds").Should().BeFalse();

        // The sheet: JPEG, immutable, ETag of its key; HEAD; one range; never more than one; malformed and unknown keys are 404.
        var sheet = await h.SendAsync(h.Browse.Adult, HttpMethod.Get, sheets[0]);
        sheet.StatusCode.Should().Be(HttpStatusCode.OK);
        sheet.Content.Headers.ContentType!.MediaType.Should().Be("image/jpeg");
        sheet.Headers.CacheControl!.Private.Should().BeTrue("player pictures are cached privately");
        sheet.Headers.CacheControl!.MaxAge.Should().Be(TimeSpan.FromDays(365));
        sheet.Headers.CacheControl!.ToString().Should().Contain("immutable");
        var key = sheets[0][(sheets[0].LastIndexOf('/') + 1)..^4];
        sheet.Headers.ETag!.Tag.Should().Be("\"" + key + "\"");
        var bytes = await sheet.Content.ReadAsByteArrayAsync();
        bytes.Length.Should().BeGreaterThan(1000);
        (await h.SendAsync(h.Browse.Adult, HttpMethod.Head, sheets[0])).StatusCode.Should().Be(HttpStatusCode.OK);
        var partial = await h.SendAsync(h.Browse.Adult, HttpMethod.Get, sheets[0], range: "bytes=0-99");
        partial.StatusCode.Should().Be(HttpStatusCode.PartialContent);
        (await partial.Content.ReadAsByteArrayAsync()).Should().Equal(bytes[..100]);
        (await h.SendAsync(h.Browse.Adult, HttpMethod.Get, sheets[0], range: $"bytes={bytes.Length + 10}-")).StatusCode.Should().Be(HttpStatusCode.RequestedRangeNotSatisfiable);
        var multi = await h.SendAsync(h.Browse.Adult, HttpMethod.Get, sheets[0], range: "bytes=0-1,5-6");
        multi.StatusCode.Should().Be(HttpStatusCode.OK, "several ranges: the whole sheet");
        foreach (var bad in new[] { sheets[0].Replace(key, key.ToUpperInvariant()), sheets[0].Replace(key, new string('a', 64)), sheets[0].Replace(key, key[..63]),
                                   "/api/media/v1/trickplay/..%2F" + key[3..] + ".jpg" })
            (await h.SendAsync(h.Browse.Adult, HttpMethod.Get, bad)).StatusCode.Should().Be(HttpStatusCode.NotFound, bad);
        (await h.SendAsync(null, HttpMethod.Get, sheets[0])).StatusCode.Should().Be(HttpStatusCode.Unauthorized, "an access token is still required");

        // Someone else's session's manifest is 404; the manifest and the sheets run no database command.
        (await h.SendAsync(h.Browse.Kid, HttpMethod.Get, session["trickplayUrl"]!.GetValue<string>())).StatusCode.Should().Be(HttpStatusCode.NotFound);
        h.Commands.Reset();
        (await h.SendAsync(h.Browse.Adult, HttpMethod.Get, session["trickplayUrl"]!.GetValue<string>())).StatusCode.Should().Be(HttpStatusCode.OK);
        (await h.SendAsync(h.Browse.Adult, HttpMethod.Get, sheets[0])).StatusCode.Should().Be(HttpStatusCode.OK);
        h.Commands.Count.Should().Be(0, "the manifest and its sheets read memory and files only: {0}", string.Join(" | ", h.Commands.Commands));

        // A session ended: its manifest is 410 like every hot path.
        (await h.SendAsync(h.Browse.Adult, HttpMethod.Delete, Base(session).TrimEnd('/'))).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await h.SendAsync(h.Browse.Adult, HttpMethod.Get, session["trickplayUrl"]!.GetValue<string>())).StatusCode.Should().Be(HttpStatusCode.Gone);
        (await h.SendAsync(h.Browse.Adult, HttpMethod.Get, sheets[0])).StatusCode.Should().Be(HttpStatusCode.OK, "a sheet URL is a capability of its own");

        // An MPEG-TS DVR recording whose clock starts 10 minutes in: its HLS session is zero-based, and so is its set.
        var recording = h.Movie(1);
        var recordingFile = await h.UseMediaAsync(recording, media.Get("late-600.ts"));
        var tsSession = await h.CreateAsync(h.Browse.Adult, new { itemId = recording, profile = Profiles.Electron });
        tsSession["method"]!.GetValue<string>().Should().NotBe("directPlay");
        (await h.SendAsync(h.Browse.Adult, HttpMethod.Get, tsSession["trickplayUrl"]!.GetValue<string>())).StatusCode.Should().Be(HttpStatusCode.OK);
        await using var db = h.Browse.Db();
        var tsAsset = await db.MediaAssets.AsNoTracking().SingleAsync(a => a.LibraryFileId == recordingFile);
        var live = h.Sessions.All().Single(x => x.Id == tsSession["sessionId"]!.GetValue<string>());
        tsAsset.TimelineShift.Should().BeApproximately(live.Playback.TimelineShift, 1e-6, "the set is on the session's own timeline");
        live.Playback.TimelineShift.Should().BeGreaterThan(599, "the session starts at the file (t = PTS − origin)");
    }

    /// <summary>
    ///     A Kids-library movie with two versions: its default <c>excluded</c> only in the main library, with ready sheets; and
    ///     <c>allowed</c> (also in Kids) without any. Returns (movie, excluded file, allowed file, the ready asset's URL key).
    /// </summary>
    private async Task<(int Movie, int Excluded, int Allowed, string UrlKey)> TwoVersionKidsMovieAsync(SessionHarness h)
    {
        var movie = h.Browse.Catalog.OfType(CatalogItemType.Movie)
                     .First(m => m.Available && m.Libraries.Contains(h.Browse.Catalog.KidsLibraryId) && m.RatingRank is 0).Id;
        var allowedPath = media.Get("h264.mkv");
        var allowed = await h.UseMediaAsync(movie, allowedPath);
        var excludedPath = Path.Combine(media.NewDirectory("trickplay-excluded"), "excluded.mkv");
        File.Copy(allowedPath, excludedPath);
        var excluded = await h.AddVersionAsync(movie, excludedPath);
        await using var db = h.Browse.Db();
        await db.LibraryFileMembers.Where(m => m.LibraryFileId == excluded && m.LibraryId == h.Browse.Catalog.KidsLibraryId).ExecuteDeleteAsync();
        await db.CatalogItems.Where(i => i.Id == movie).ExecuteUpdateAsync(s => s.SetProperty(i => i.DefaultFileId, excluded));
        var file = await db.LibraryFiles.AsNoTracking().SingleAsync(f => f.Id == excluded);
        var source = TrickplaySource.Of(file);
        var layout = TrickplayLayout.For(source, source.HlsShift)!;
        var urlKey = TrickplayLayout.NewUrlKey();
        db.MediaAssets.Add(new MediaAsset
        {
            Kind = MediaAssetKind.Trickplay, LibraryFileId = excluded, ContentKey = layout.ContentKey(source), FileSize = file.Size, FileMtime = file.Mtime,
            TimelineShift = source.HlsShift, GeneratorVersion = TrickplayLayout.GeneratorVersion, State = MediaAssetState.Ready, ParamsJson = layout.ToJson(),
            UrlKey = urlKey, Units = layout.Sheets, Progress = layout.Sheets, Bytes = 1, RequestedAt = DateTime.UtcNow, ReadyAt = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();
        return (movie, excluded, allowed, urlKey);
    }

    private static IEnumerable<JsonObject> Cards(JsonObject home, string rowId)
        => (home["rows"]!.AsArray().FirstOrDefault(r => r!["id"]!.GetValue<string>() == rowId)?["items"]?.AsArray() ?? []).Select(c => c!.AsObject());

    [FfmpegFact]
    public async Task A_continue_card_carries_the_reference_of_the_version_its_profile_resumes_and_no_other_card_does()
    {
        await using var h = await SessionHarness.StartAsync();
        var (movie, _, _, urlKey) = await TwoVersionKidsMovieAsync(h);
        foreach (var profile in new[] { h.Browse.Adult, h.Browse.Library })
            (await h.SendAsync(profile, HttpMethod.Put, $"items/{movie}/state", new { positionSeconds = 12.0 })).StatusCode.Should().Be(HttpStatusCode.OK);
        // The adult also lists it, so the same title is on Home twice (Continue and My List).
        (await h.SendAsync(h.Browse.Adult, HttpMethod.Put, $"items/{movie}/state", new { inMyList = true })).StatusCode.Should().Be(HttpStatusCode.OK);

        // The adult resumes the default version: its ready sheets ride on the Continue card, in the session manifest's shape.
        var adult = await h.Browse.JsonAsync(h.Browse.Adult, "home");
        var card = Cards(adult, "continue").Single(c => c["id"]!.GetValue<int>() == movie);
        var reference = card["trickplay"]!.AsObject();
        var sheets = reference["sheets"]!.AsArray().Select(s => s!.GetValue<string>()).ToList();
        sheets.Should().Equal(Enumerable.Range(0, sheets.Count).Select(i => TrickplayLayout.SheetUrlPrefix + TrickplayLayout.SheetKey(urlKey, i) + ".jpg"));
        sheets.Should().OnlyContain(url => PlayerSheetUrl().IsMatch(url));
        (reference["columns"]!.GetValue<int>(), reference["rows"]!.GetValue<int>(), reference["intervalSeconds"]!.GetValue<double>()).Should().Be((5, 5, 5));
        reference["timeOffsetSeconds"]!.GetValue<double>().Should().BeApproximately(0, 0.1, "a Matroska file at 0: stored positions are tile times");
        Cards(adult, "mylist").Should().Contain(c => c["id"]!.GetValue<int>() == movie, "the same title in another row");
        foreach (var row in adult["rows"]!.AsArray().Where(r => r!["id"]!.GetValue<string>() != "continue"))
            row!["items"]!.AsArray().Should().OnlyContain(c => !c!.AsObject().ContainsKey("trickplay"), "only Continue cards carry a reference");
        adult["featured"]!.AsArray().Should().OnlyContain(c => !c!.AsObject().ContainsKey("trickplay"));

        // The library-restricted profile resumes the version kept in its library: never the other version's sheets.
        var restrictedResponse = await h.Browse.GetAsync(h.Browse.Library, "home");
        var restrictedTag = restrictedResponse.Headers.ETag!.Tag;
        var restricted = JsonNode.Parse(await restrictedResponse.Content.ReadAsStringAsync())!.AsObject();
        var restrictedCard = Cards(restricted, "continue").Single(c => c["id"]!.GetValue<int>() == movie);
        restrictedCard.ContainsKey("trickplay").Should().BeFalse("the only ready set is of a version in a library this profile may not use");
        restricted.ToJsonString().Should().NotContain(urlKey).And.NotContain(TrickplayLayout.SheetKey(urlKey, 0));

        // Its own version's set is queued (as a home candidate) and made in the background; the next /home carries it.
        await EngineTestSupport.WaitUntilAsync(() =>
        {
            using var db = h.Browse.Db();
            return db.MediaAssets.Any(a => a.LibraryFileId != 0 && a.State == MediaAssetState.Ready && a.UrlKey != urlKey);
        }, "the allowed version's set is made", TimeSpan.FromSeconds(30));
        // The row is Ready a moment before /home's revision moves (after the ready hook) — wait for the move itself.
        var revalidated = await h.Browse.WaitForChangeAsync(h.Browse.Library, "home", restrictedTag,
                                                            "a set that became ready moves /home's ETag (never hidden behind a 304)");
        revalidated.StatusCode.Should().Be(HttpStatusCode.OK);
        var again = JsonNode.Parse(await revalidated.Content.ReadAsStringAsync())!.AsObject();
        var later = Cards(again, "continue").Single(c => c["id"]!.GetValue<int>() == movie)["trickplay"]!.AsObject();
        later["sheets"]!.AsArray().Select(s => s!.GetValue<string>()).Should().NotIntersectWith(sheets);
    }

    [FfmpegFact]
    public async Task A_detail_open_queues_the_default_versions_set_within_bounds_per_profile_and_version()
    {
        await using var h = await SessionHarness.StartAsync();
        var movie = h.Movie();
        var file = await h.UseMediaAsync(movie, media.Get("h264.mkv"));
        var homeTag = (await h.Browse.GetAsync(h.Browse.Adult, "home")).Headers.ETag!.Tag;
        (await h.SendAsync(h.Browse.Adult, HttpMethod.Get, $"items/{movie}")).StatusCode.Should().Be(HttpStatusCode.OK);
        await EngineTestSupport.WaitUntilAsync(() =>
        {
            using var db = h.Browse.Db();
            return db.MediaAssets.Any(a => a.LibraryFileId == file && a.State == MediaAssetState.Ready);
        }, "the detail page's movie gets its sheets before Play", TimeSpan.FromSeconds(30));
        // Nobody is watching it, so no /home shows the set — every profile's /home stays a 304.
        await Task.Delay(300);
        (await h.Browse.GetAsync(h.Browse.Adult, "home", homeTag)).StatusCode.Should().Be(HttpStatusCode.NotModified,
            "a set of a title on no one's Continue row does not move /home's ETag");

        var trickplay = h.Services.GetRequiredService<TrickplayService>();
        trickplay.RequestForDetail(h.Browse.Adult.UserId, file).Should().BeFalse("the same version again within the window");
        var accepted = Enumerable.Range(0, TrickplayService.DetailBudget + 5).Count(i => trickplay.RequestForDetail(h.Browse.Kid.UserId, 900_000 + i));
        accepted.Should().Be(TrickplayService.DetailBudget, "one profile opening many titles queues at most the budget per window");
        trickplay.RequestForDetail(h.Browse.Library.UserId, 950_000).Should().BeTrue("another profile has its own budget");
    }

    /******************************************************************
     *  The strip's time offset and the /home Continue budget
     ******************************************************************/

    [FfmpegFact]
    public async Task A_continue_reference_of_a_matroska_starting_late_carries_its_lead_so_the_stored_position_finds_the_session_time()
    {
        // timeOffsetSeconds counts: for a Matroska starting 2.5 s in, a strip without it would show tiles 2.5 s early.
        await using var h = await SessionHarness.StartAsync();
        var movie = h.Movie();
        await h.UseMediaAsync(movie, media.Get("late-2500.mkv"));
        var session = await h.CreateAsync(h.Browse.Adult, new { itemId = movie, startPositionSeconds = 0, profile = Profiles.Electron });
        var manifest = await h.SendAsync(h.Browse.Adult, HttpMethod.Get, session["trickplayUrl"]!.GetValue<string>());
        manifest.StatusCode.Should().Be(HttpStatusCode.OK, "the session's set is made at create");
        var sessionSheets = JsonNode.Parse(await manifest.Content.ReadAsStringAsync())!["sheets"]!.AsArray().Select(s => s!.GetValue<string>()).ToList();
        (await h.SendAsync(h.Browse.Adult, HttpMethod.Post, Base(session) + "progress", new { positionSeconds = 3.0, state = "playing" })).StatusCode.Should().Be(HttpStatusCode.OK);
        (await h.SendAsync(h.Browse.Adult, HttpMethod.Delete, Base(session).TrimEnd('/') + "?positionSeconds=20.4")).StatusCode.Should().Be(HttpStatusCode.NoContent);

        var home = await h.Browse.JsonAsync(h.Browse.Adult, "home");
        var card = Cards(home, "continue").Single(c => c["id"]!.GetValue<int>() == movie);
        var reference = card["trickplay"]!.AsObject();
        reference["sheets"]!.AsArray().Select(s => s!.GetValue<string>()).Should().Equal(sessionSheets, "Matroska within 10 s: the session's timeline is the HLS one");
        var offset = reference["timeOffsetSeconds"]!.GetValue<double>();
        offset.Should().BeApproximately(2.5, 0.05, "container start − timeline shift (0: t is source PTS)");
        var stored = card["userState"]!["positionSeconds"]!.GetValue<double>();
        stored.Should().BeApproximately(17.9, 0.05, "stored positions count from the container start");
        (stored + offset).Should().BeApproximately(20.4, 0.05, "stored + offset is the session time the tile shows");
    }

    [FfmpegFact]
    public async Task One_home_response_queues_at_most_twelve_missing_continue_sets()
    {
        // The per-response budget: /home's Continue path must never be a flooding surface.
        await using var h = await SessionHarness.StartAsync();
        var jobs = h.Services.GetRequiredService<MediaJobService>();
        await EngineTestSupport.WaitUntilAsync(() => jobs.IsRunning, "the job service runs", TimeSpan.FromSeconds(20));
        jobs.Pause();                                                       // queued, never run: the rows are the requests
        await using var db = h.Browse.Db();
        var fileIds = await db.LibraryFiles.AsNoTracking().OrderBy(f => f.Id).Select(f => f.Id).Take(20).ToListAsync();
        fileIds.Should().HaveCount(20);
        var cards = fileIds.Select((id, i) => (Item: 900_000 + i,
                                               Source: new TrickplaySource(id, 10_000 + i, 1, "matroska", 0, 3600, 1920, 1080, 1, 1, null, HdrFormat.None, null, "bt709", null, true)))
                           .ToDictionary(c => c.Item, c => c.Source);
        var references = await h.Services.GetRequiredService<TrickplayService>().ContinueReferencesAsync(db, cards, default);
        references.Should().BeEmpty("none is ready");
        await EngineTestSupport.WaitUntilAsync(() =>
        {
            using var check = h.Browse.Db();
            return check.MediaAssets.Count(a => a.Kind == MediaAssetKind.Trickplay) >= TrickplayService.HomeBudget;
        }, "the page's budget is queued off the request", TimeSpan.FromSeconds(10));
        await Task.Delay(500);
        await using var after = h.Browse.Db();
        (await after.MediaAssets.CountAsync(a => a.Kind == MediaAssetKind.Trickplay)).Should().Be(TrickplayService.HomeBudget, "20 cards without a set, 12 queued");
    }

    /******************************************************************
     *  The /home revision of an episode's set follows its show
     ******************************************************************/

    [FfmpegFact]
    public async Task A_next_up_episodes_set_moves_home_when_it_becomes_ready_though_only_its_show_was_played()
    {
        // The next-up episode of a show is on Continue watching
        // although nobody played that episode, so its set's revision rule must look at the show.
        await using var h = await SessionHarness.StartAsync();
        var show = h.Browse.Catalog.OfType(Snacks.MediaServer.Data.CatalogItemType.Show).First().Id;
        List<(int Id, int Index)> episodes;
        await using (var db = h.Browse.Db())
            episodes = (await db.CatalogItems.AsNoTracking().Where(e => e.GrandparentId == show && e.Type == Snacks.MediaServer.Data.CatalogItemType.Episode)
                                .OrderBy(e => e.Index).Select(e => new { e.Id, Index = e.Index!.Value }).ToListAsync())
                       .Select(e => (e.Id, e.Index)).ToList();
        var (first, next) = (episodes[0].Id, episodes[1].Id);
        var file = await h.UseMediaAsync(next, media.Get("h264.mkv"));
        (await h.SendAsync(h.Browse.Adult, HttpMethod.Post, $"items/{first}/watched")).StatusCode.Should().Be(HttpStatusCode.OK);

        var before = await h.Browse.GetAsync(h.Browse.Adult, "home");
        var tag = before.Headers.ETag!.Tag;
        var home = JsonNode.Parse(await before.Content.ReadAsStringAsync())!.AsObject();
        var card = Cards(home, "continue").Single(c => c["id"]!.GetValue<int>() == next);
        card.ContainsKey("trickplay").Should().BeFalse("the next-up episode has no set yet");
        await using (var db = h.Browse.Db())
            (await db.UserItemStates.AnyAsync(s => s.CatalogItemId == next)).Should().BeFalse("nobody played the next-up episode itself");

        // Its set is made (a detail open): /home must not answer 304 with the old body.
        h.Services.GetRequiredService<TrickplayService>().RequestForDetail(h.Browse.Adult.UserId, file).Should().BeTrue();
        await EngineTestSupport.WaitUntilAsync(() =>
        {
            using var db = h.Browse.Db();
            return db.MediaAssets.Any(a => a.LibraryFileId == file && a.Kind == MediaAssetKind.Trickplay && a.State == MediaAssetState.Ready);
        }, "the next-up episode's set is made", TimeSpan.FromSeconds(30));
        var after = await h.Browse.WaitForChangeAsync(h.Browse.Adult, "home", tag, "a set of a Continue card's next-up episode moves /home's ETag");
        after.StatusCode.Should().Be(HttpStatusCode.OK);
        var again = JsonNode.Parse(await after.Content.ReadAsStringAsync())!.AsObject();
        Cards(again, "continue").Single(c => c["id"]!.GetValue<int>() == next)["trickplay"]!["sheets"]!.AsArray().Should().NotBeEmpty();
    }
}
