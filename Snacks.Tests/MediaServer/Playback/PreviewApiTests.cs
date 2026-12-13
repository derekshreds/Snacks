using System.Diagnostics;
using System.Net;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Snacks.MediaServer;
using Snacks.MediaServer.Data;
using Snacks.MediaServer.Library.Classification;
using Snacks.MediaServer.Playback.Extras;
using Snacks.Models;
using Snacks.Services;
using Snacks.Tests.Fixtures;
using Snacks.Tests.MediaServer.Browse;
using Snacks.Tests.Pipeline;
using Xunit;

namespace Snacks.Tests.MediaServer.Playback;

/// <summary>
///     Motion previews through the player API with the real (bundled) ffmpeg: a title on
///     <c>/home</c> gets its preview made in the background (queued by the page, never waited for), then carries
///     <c>previewUrl</c> (the player's regex) and <c>previewPoster</c> on its featured and row cards — repeated cards included,
///     never Continue cards; <c>/home</c>'s ETag moves when it becomes ready; the route is immutable, one range at most, files
///     only (no database), with one canonical key; a profile limited to some libraries never gets the preview of a version outside
///     them, a rating-restricted one never sees a hidden title's key; the setting turns it all off. Synthetic catalog and clips.
/// </summary>
[Collection("EnvConfigOverrides")]
public sealed partial class PreviewApiTests(PlaybackTestMedia media) : IClassFixture<PlaybackTestMedia>
{
    [GeneratedRegex(@"^/api/media/v1/previews/[A-Za-z0-9_-]{16,128}\.mp4$")]
    private static partial Regex PlayerPreviewUrl();

    private static IEnumerable<JsonObject> Cards(JsonObject home)
        => home["featured"]!.AsArray().Select(c => c!.AsObject())
               .Concat(home["rows"]!.AsArray().SelectMany(r => r!["items"]!.AsArray().Select(c => c!.AsObject())));

    private static IEnumerable<(string Row, JsonObject Card)> RowCards(JsonObject home)
        => home["rows"]!.AsArray().SelectMany(r => r!["items"]!.AsArray().Select(c => (r["id"]!.GetValue<string>(), c!.AsObject())));

    private static Task<SessionHarness> StartAsync(MediaJobOptions? jobs = null)
        => SessionHarness.StartAsync(services: collection =>
        {
            collection.AddSingleton(new PreviewOptions());
            if (jobs != null) collection.AddSingleton(jobs);
        });

    private static async Task WaitReadyAsync(SessionHarness h, int fileId)
        => await EngineTestSupport.WaitUntilAsync(() =>
        {
            using var db = h.Browse.Db();
            return db.MediaAssets.Any(a => a.Kind == MediaAssetKind.Preview && a.LibraryFileId == fileId && a.State == MediaAssetState.Ready);
        }, "the title's preview is made in the background", TimeSpan.FromSeconds(90));

    [FfmpegFact]
    public async Task A_home_title_gets_its_preview_in_the_background_on_every_card_but_continue_and_the_route_serves_it_immutable_from_files()
    {
        await using var h = await StartAsync();
        var movie = h.Movie();
        var file = await h.UseMediaAsync(movie, media.Get("engine.mkv"));          // 60 s: a window fits in [4.8, 19.6]
        // In progress (a Continue card) and on My List (a second row card of the same title).
        (await h.SendAsync(h.Browse.Adult, HttpMethod.Put, $"items/{movie}/state", new { positionSeconds = 12.0, inMyList = true })).StatusCode.Should().Be(HttpStatusCode.OK);

        var first = await h.Browse.GetAsync(h.Browse.Adult, "home");
        first.StatusCode.Should().Be(HttpStatusCode.OK);
        var tag = first.Headers.ETag!.Tag;
        Cards(JsonNode.Parse(await first.Content.ReadAsStringAsync())!.AsObject()).Where(c => c["id"]!.GetValue<int>() == movie)
            .Should().OnlyContain(c => c["previewUrl"] == null, "nothing is made while the page waits");
        await WaitReadyAsync(h, file);

        // The row is Ready a moment before /home's revision moves (after the ready hook) — wait for the move itself.
        // The movie is in progress, so /home also queued its Continue card's trickplay set (and the saved
        // position its resume frame): either may move the revision first, and the page of that move has no preview yet. Follow the
        // ETag until a page carries the preview — a 304 to the ETag of a page without it still fails: the preview must move it.
        var home = await h.Browse.WaitForPageAsync(h.Browse.Adult, "home", tag,
                                                   page => RowCards(page).Any(c => c.Row == "recent-movies" && c.Card["id"]!.GetValue<int>() == movie && c.Card["previewUrl"] != null),
                                                   "a preview that became ready moves /home's ETag");
        var cards = RowCards(home).Where(c => c.Card["id"]!.GetValue<int>() == movie).ToList();
        cards.Select(c => c.Row).Should().Contain(["continue", "recent-movies", "mylist"]);
        var url = cards.First(c => c.Row == "recent-movies").Card["previewUrl"]!.GetValue<string>();
        PlayerPreviewUrl().IsMatch(url).Should().BeTrue(url);
        foreach (var (row, card) in cards)
        {
            if (row == "continue")
            {
                card.ContainsKey("previewUrl").Should().BeFalse("the player never plays a preview on a Continue card");
                card.ContainsKey("previewPoster").Should().BeFalse();
            }
            else
            {
                card["previewUrl"]!.GetValue<string>().Should().Be(url, $"every {row} card of the title, repeated ones included");
                card["previewPoster"]!.GetValue<string>().Should().StartWith("/api/media/v1/artwork/");
            }
        }
        home["featured"]!.AsArray().Should().OnlyContain(c => c!.AsObject().ContainsKey("previewUrl"), "FeaturedItem.previewUrl is always written");
        RowCards(home).Where(c => c.Card["id"]!.GetValue<int>() != movie).Should().OnlyContain(c => !c.Card.ContainsKey("previewUrl"), "row cards without one leave it out");

        // The poster is an image; the clip is a silent ≤ 12 MiB MP4 served like the sheets.
        var poster = await h.SendAsync(h.Browse.Adult, HttpMethod.Get, cards.First(c => c.Row == "recent-movies").Card["previewPoster"]!.GetValue<string>() + "?w=342");
        poster.StatusCode.Should().Be(HttpStatusCode.OK);
        poster.Content.Headers.ContentType!.MediaType.Should().StartWith("image/");
        var clip = await h.SendAsync(h.Browse.Adult, HttpMethod.Get, url);
        clip.StatusCode.Should().Be(HttpStatusCode.OK);
        clip.Content.Headers.ContentType!.MediaType.Should().Be("video/mp4");
        clip.Headers.CacheControl!.Private.Should().BeTrue("player pictures are cached privately");
        clip.Headers.CacheControl!.MaxAge.Should().Be(TimeSpan.FromDays(365));
        clip.Headers.CacheControl!.ToString().Should().Contain("immutable");
        var token = url[PreviewGenerator.UrlPrefix.Length..^4];
        clip.Headers.ETag!.Tag.Should().Be("\"" + token + "\"");
        var bytes = await clip.Content.ReadAsByteArrayAsync();
        bytes.Length.Should().BeGreaterThan(10_000).And.BeLessThan(12 * 1024 * 1024);
        (await h.SendAsync(h.Browse.Adult, HttpMethod.Head, url)).StatusCode.Should().Be(HttpStatusCode.OK);
        var partial = await h.SendAsync(h.Browse.Adult, HttpMethod.Get, url, range: "bytes=0-99");
        partial.StatusCode.Should().Be(HttpStatusCode.PartialContent);
        (await partial.Content.ReadAsByteArrayAsync()).Should().Equal(bytes[..100]);
        (await h.SendAsync(h.Browse.Adult, HttpMethod.Get, url, range: $"bytes={bytes.Length + 5}-")).StatusCode.Should().Be(HttpStatusCode.RequestedRangeNotSatisfiable);
        (await h.SendAsync(h.Browse.Adult, HttpMethod.Get, url, range: "bytes=0-1,5-6")).StatusCode.Should().Be(HttpStatusCode.OK, "several ranges: the whole file");
        var flipped = string.Concat(token.Select(c => char.IsLower(c) ? char.ToUpperInvariant(c) : char.ToLowerInvariant(c)));
        foreach (var bad in new[] { url.Replace(token, flipped), url.Replace(token, token[..42]), url.Replace(token, token + "A"),
                                   url.Replace(token, PreviewGenerator.Token(TrickplayLayout.NewUrlKey())), PreviewGenerator.UrlPrefix + "..%2F" + token[3..] + ".mp4" })
            if (bad != url) (await h.SendAsync(h.Browse.Adult, HttpMethod.Get, bad)).StatusCode.Should().Be(HttpStatusCode.NotFound, bad);
        (await h.SendAsync(null, HttpMethod.Get, url)).StatusCode.Should().Be(HttpStatusCode.Unauthorized, "an access token is still required");
        h.Commands.Reset();
        (await h.SendAsync(h.Browse.Adult, HttpMethod.Get, url, range: "bytes=0-99")).StatusCode.Should().Be(HttpStatusCode.PartialContent);
        h.Commands.Count.Should().Be(0, "the route reads files only: {0}", string.Join(" | ", h.Commands.Commands));

        // The asset is recorded: its window, its poster, its bytes.
        await using var db = h.Browse.Db();
        var asset = await db.MediaAssets.AsNoTracking().SingleAsync(a => a.Kind == MediaAssetKind.Preview && a.LibraryFileId == file);
        (asset.Bytes, asset.ArtworkKey != null, asset.CatalogItemId).Should().Be((bytes.Length, true, movie));
        JsonNode.Parse(asset.ParamsJson)!["start"]!.GetValue<double>().Should().BeInRange(4.8, 19.6);

        // Dropped (eviction, a changed file): /home stops handing out its URL at once (the in-memory index follows), the route 404s.
        (await h.Services.GetRequiredService<MediaJobService>().DropAsync([asset.Id], CancellationToken.None)).Should().Be(1);
        Cards(await h.Browse.JsonAsync(h.Browse.Adult, "home")).Where(c => c["id"]!.GetValue<int>() == movie).Should().OnlyContain(c => c["previewUrl"] == null);
        (await h.SendAsync(h.Browse.Adult, HttpMethod.Get, url)).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [FfmpegFact]
    public async Task Replacing_a_home_movie_keeps_its_original_preview_and_poster_through_maintenance_and_a_fresh_plan()
    {
        await using var h = await StartAsync();
        var directory = Directory.CreateDirectory(Path.Combine(Environment.GetEnvironmentVariable("SNACKS_WORK_DIR")!, "uploads", "Rebound (2021)")).FullName;
        var source = Path.Combine(directory, "Rebound (2021).mkv");
        var output = Path.Combine(directory, "Rebound (2021) [snacks].mp4");
        var final = Path.ChangeExtension(source, ".mp4");
        File.Copy(media.Get("engine.mkv"), source);
        var movie = h.Movie();
        var id = await h.UseMediaAsync(movie, source, f => f.PathKey = PathKeys.Create(source));
        var first = await h.Browse.GetAsync(h.Browse.Adult, "home");
        await WaitReadyAsync(h, id);
        JsonObject Card(JsonObject page) => RowCards(page).First(c => c.Row == "recent-movies" && c.Card["id"]!.GetValue<int>() == movie).Card;
        var home = await h.Browse.WaitForPageAsync(h.Browse.Adult, "home", first.Headers.ETag!.Tag,
                                                  page => Card(page)["previewUrl"] != null, "the original preview is available");
        var url = Card(home)["previewUrl"]!.GetValue<string>();
        var poster = Card(home)["previewPoster"]!.GetValue<string>();
        var clip = await (await h.SendAsync(h.Browse.Adult, HttpMethod.Get, url)).Content.ReadAsByteArrayAsync();
        await using var db = h.Browse.Db();
        var before = await db.LibraryFiles.AsNoTracking().SingleAsync(f => f.Id == id);
        var asset = await db.MediaAssets.AsNoTracking().SingleAsync(a => a.LibraryFileId == id && a.Kind == MediaAssetKind.Preview);

        // A real smaller MP4, with a new resolution and only the first audio track. Exercise the
        // master's placement, asynchronous file event processor, probe worker and player API together.
        FfmpegTestSupport.Run("-v", "error", "-i", source, "-map", "0:v", "-map", "0:a:0", "-vf", "scale=256:144",
                              "-c:v", "libx264", "-crf", "31", "-c:a", "copy", output);
        using var queue = new InMemoryDb();
        using var transcoder = new TranscodingService(new FileService(), new FfprobeService(), new NullHubContext(), queue.CreateRepository(),
                                                       mediaFileEvents: h.Services.GetRequiredService<IMediaFileEvents>());
        var work = new WorkItem { Path = source, FileName = before.FileName, Size = before.Size, Kind = MediaKind.Video, Status = WorkItemStatus.Processing };
        await transcoder.HandleRemoteCompletion(work, output, new EncoderOptions { DeleteOriginalFile = true, CheckOutputSize = false });
        await EngineTestSupport.WaitUntilAsync(() => db.LibraryFiles.Any(f => f.Id == id && f.Path == final && f.Width == 256 && f.NextProbeAt == null),
                                               "the replacement was rebound and re-probed", TimeSpan.FromSeconds(15));
        var after = await db.LibraryFiles.AsNoTracking().SingleAsync(f => f.Id == id);
        after.AddedAt.Should().Be(before.AddedAt);
        var jobs = h.Services.GetRequiredService<MediaJobService>();
        await jobs.MaintainAsync(CancellationToken.None);
        var previews = h.Services.GetRequiredService<PreviewService>();
        var fresh = previews.RequestFor(after, movie)!;
        fresh.ContentKey.Should().NotBe(asset.ContentKey);
        (await jobs.RequestAsync(fresh, CancellationToken.None)).Should().Be(MediaJobRequestOutcome.Ready);
        (await previews.NextAsync(db, 32, CancellationToken.None)).Should().NotContain(r => r.LibraryFileId == id);
        var kept = await db.MediaAssets.AsNoTracking().SingleAsync(a => a.LibraryFileId == id && a.Kind == MediaAssetKind.Preview);
        (kept.Id, kept.ReadyAt, kept.FileSize, kept.FileMtime).Should().Be((asset.Id, asset.ReadyAt, after.Size, after.Mtime));
        var updated = Card(await h.Browse.JsonAsync(h.Browse.Adult, "home"));
        updated["previewUrl"]!.GetValue<string>().Should().Be(url);
        updated["previewPoster"]!.GetValue<string>().Should().Be(poster);
        (await (await h.SendAsync(h.Browse.Adult, HttpMethod.Get, url)).Content.ReadAsByteArrayAsync()).Should().Equal(clip);
    }

    /// <summary> A ready preview row for <paramref name="fileId"/> (a synthetic file path; the lookup reads the database only). </summary>
    private static async Task<string> ReadyPreviewAsync(SessionHarness h, int itemId, int fileId)
    {
        await using var db = h.Browse.Db();
        var file = await db.LibraryFiles.AsNoTracking().SingleAsync(f => f.Id == fileId);
        var urlKey = TrickplayLayout.NewUrlKey();
        db.MediaAssets.Add(new MediaAsset
        {
            Kind = MediaAssetKind.Preview, LibraryFileId = fileId, CatalogItemId = itemId, ContentKey = TrickplayLayout.NewUrlKey(), FileSize = file.Size,
            FileMtime = file.Mtime, GeneratorVersion = PreviewPlan.GeneratorVersion, State = MediaAssetState.Ready, ParamsJson = "{}", UrlKey = urlKey, Bytes = 1,
            RequestedAt = DateTime.UtcNow, ReadyAt = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();
        return PreviewGenerator.Token(urlKey);
    }

    [FfmpegFact]
    public async Task A_profile_never_gets_the_preview_of_a_version_outside_its_libraries_or_of_a_title_it_cannot_see()
    {
        await using var h = await StartAsync();
        // A Kids-library movie whose default version is only in the main library (the other version is in Kids): its ready preview.
        var kidsMovie = h.Browse.Catalog.OfType(CatalogItemType.Movie).First(m => m.Available && m.Libraries.Contains(h.Browse.Catalog.KidsLibraryId) && m.RatingRank is 0).Id;
        var excluded = h.Browse.Catalog.FileOf[kidsMovie];
        await using (var db = h.Browse.Db())
        {
            var other = new LibraryFile
            {
                Path = "/media/movies/kids-version.mkv", PathKey = "/media/movies/kids-version.mkv", Directory = "/media/movies", FileName = "kids-version.mkv",
                Kind = LibraryFileKind.Video, VideoCodec = "h264", Width = 1280, Height = 720, DurationSeconds = 5400, Size = 10, Mtime = 1, AddedAt = DateTime.UtcNow,
            };
            db.LibraryFiles.Add(other);
            await db.SaveChangesAsync();
            db.CatalogItemFiles.Add(new CatalogItemFile { CatalogItemId = kidsMovie, LibraryFileId = other.Id });
            db.LibraryFileMembers.Add(new LibraryFileMember { LibraryId = h.Browse.Catalog.KidsLibraryId, LibraryFileId = other.Id });
            await db.LibraryFileMembers.Where(m => m.LibraryFileId == excluded && m.LibraryId == h.Browse.Catalog.KidsLibraryId).ExecuteDeleteAsync();
            await db.SaveChangesAsync();
        }
        var kidsToken = await ReadyPreviewAsync(h, kidsMovie, excluded);
        // A movie the kid profile may not see (rated above its limit), with a ready preview.
        var adultOnly = h.Browse.Catalog.OfType(CatalogItemType.Movie).First(m => m.Available && m.RatingRank is > 8).Id;
        var adultToken = await ReadyPreviewAsync(h, adultOnly, h.Browse.Catalog.FileOf[adultOnly]);

        var adult = await h.Browse.JsonAsync(h.Browse.Adult, "home");
        Cards(adult).Where(c => c["id"]!.GetValue<int>() == kidsMovie).Should().Contain(c => c["previewUrl"] != null && c["previewUrl"]!.GetValue<string>().Contains(kidsToken));
        Cards(adult).Where(c => c["id"]!.GetValue<int>() == adultOnly).Should().Contain(c => c["previewUrl"] != null && c["previewUrl"]!.GetValue<string>().Contains(adultToken));

        var library = await h.Browse.JsonAsync(h.Browse.Library, "home");
        Cards(library).Should().Contain(c => c["id"]!.GetValue<int>() == kidsMovie, "the title is visible through its Kids version");
        Cards(library).Where(c => c["id"]!.GetValue<int>() == kidsMovie).Should().OnlyContain(c => c["previewUrl"] == null);
        library.ToJsonString().Should().NotContain(kidsToken, "the preview's version is outside this profile's libraries").And.NotContain(adultToken);

        var kid = await h.Browse.JsonAsync(h.Browse.Kid, "home");
        Cards(kid).Should().NotContain(c => c["id"]!.GetValue<int>() == adultOnly);
        kid.ToJsonString().Should().NotContain(adultToken, "a title the profile cannot see never hands out its key");
    }

    [Fact]
    public async Task A_show_card_shows_the_preview_of_its_season_of_the_profiles_next_episode_and_season_one_before_that()
    {
        await using var browse = await BrowseHarness.StartAsync(new SyntheticCatalogSpec(Movies: 4, Shows: 2, SeasonsPerShow: 2, EpisodesPerSeason: 3, Albums: 1),
                                                                services => services.AddSingleton(new PreviewOptions()));
        var show = browse.Catalog.OfType(CatalogItemType.Show).First(s => s.RatingRank is not null).Id;
        List<(int Id, int Season, int Index, int File)> episodes;
        await using (var db = browse.Db())
            episodes = (await db.CatalogItems.AsNoTracking().Where(e => e.GrandparentId == show && e.Type == CatalogItemType.Episode)
                                .Select(e => new { e.Id, Season = e.ParentIndex!.Value, Index = e.Index!.Value, File = e.DefaultFileId!.Value }).ToListAsync())
                       .Select(e => (e.Id, e.Season, e.Index, e.File)).ToList();
        int Episode(int season, int index) => episodes.Single(e => e.Season == season && e.Index == index).Id;
        int FileOf(int season, int index) => episodes.Single(e => e.Season == season && e.Index == index).File;
        async Task<string> Ready(int season, int index)
        {
            await using var db = browse.Db();
            var fileId = FileOf(season, index);
            var file = await db.LibraryFiles.AsNoTracking().SingleAsync(f => f.Id == fileId);
            var urlKey = TrickplayLayout.NewUrlKey();
            db.MediaAssets.Add(new MediaAsset
            {
                Kind = MediaAssetKind.Preview, LibraryFileId = file.Id, CatalogItemId = Episode(season, index), ContentKey = TrickplayLayout.NewUrlKey(), FileSize = file.Size,
                FileMtime = file.Mtime, GeneratorVersion = PreviewPlan.GeneratorVersion, State = MediaAssetState.Ready, ParamsJson = "{}", UrlKey = urlKey, Bytes = 1,
                RequestedAt = DateTime.UtcNow, ReadyAt = DateTime.UtcNow,
            });
            await db.SaveChangesAsync();
            return PreviewGenerator.Url(urlKey);
        }
        var s1e1 = await Ready(1, 1);
        var s2e2 = await Ready(2, 2);
        var s2e1 = await Ready(2, 1);
        string? ShowPreview(JsonObject home) => Cards(home).Where(c => c["id"]!.GetValue<int>() == show).Select(c => c["previewUrl"]?.GetValue<string>()).First();

        ShowPreview(await browse.JsonAsync(browse.Adult, "home")).Should().Be(s1e1, "not started: the first season's first episode (never a later one: no spoiler)");
        // Season 1 watched: the next episode is S2 E1, so the show is previewed from season 2 — its lowest-numbered ready episode.
        (await browse.SendAsync(browse.Adult, HttpMethod.Post, $"items/{Episode(1, 1)}/watched")).IsSuccessStatusCode.Should().BeTrue();
        foreach (var index in new[] { 2, 3 }) (await browse.SendAsync(browse.Adult, HttpMethod.Post, $"items/{Episode(1, index)}/watched")).IsSuccessStatusCode.Should().BeTrue();
        ShowPreview(await browse.JsonAsync(browse.Adult, "home")).Should().Be(s2e1);
        s2e2.Should().NotBe(s2e1, "S2 E2 also has one; the season's first wins");
    }

    [FfmpegFact]
    public async Task Idle_backfill_offers_the_versions_of_titles_on_home_lists_at_backfill_and_never_one_with_a_preview_row()
    {
        await using var h = await StartAsync();
        var movie = h.Movie();
        var file = await h.UseMediaAsync(movie, media.Get("engine.mkv"));            // the one movie whose file is on disk
        var previews = h.Services.GetRequiredService<PreviewService>();
        async Task<IReadOnlyList<MediaJobRequest>> NextAsync()
        {
            await using var db = h.Browse.Db();
            return await previews.NextAsync(db, 16, CancellationToken.None);
        }

        // A show (on New episodes) whose first regular episode has its file on disk too (its preview is cut from S1 E1).
        var show = h.Browse.Catalog.OfType(CatalogItemType.Show).First().Id;
        int episode;
        await using (var db = h.Browse.Db())
            episode = await db.CatalogItems.Where(e => e.GrandparentId == show && e.Type == CatalogItemType.Episode)
                              .OrderBy(e => e.ParentIndex).ThenBy(e => e.Index).Select(e => e.Id).FirstAsync();
        var episodeFile = await h.UseMediaAsync(episode, media.Get("engine.mkv"));

        // Both are on a Home list (a dozen movies all fit Recently added; two shows, New episodes): both are offered, at
        // Backfill whatever their age; every synthetic title without a file on disk is not.
        var first = await NextAsync();
        first.Should().HaveCount(2).And.OnlyContain(r => r.Priority == MediaJobPriority.Backfill && r.Kind == MediaAssetKind.Preview);
        first.Should().Contain(r => r.LibraryFileId == file && r.CatalogItemId == movie);
        first.Should().Contain(r => r.LibraryFileId == episodeFile && r.CatalogItemId == episode, "a show's preview is its first regular episode's");
        (await NextAsync()).Should().HaveCount(2, "titles without a window or a file are skipped from then on; these two are still not made");

        // A version that has a preview row (any state) is never offered again.
        var jobs = h.Services.GetRequiredService<MediaJobService>();
        (await jobs.RequestAsync(first.Single(r => r.CatalogItemId == episode), CancellationToken.None)).Should().Be(MediaJobRequestOutcome.Queued);
        var request = (await NextAsync()).Should().ContainSingle().Which;
        request.CatalogItemId.Should().Be(movie);
        (await jobs.RequestAsync(request, CancellationToken.None)).Should().Be(MediaJobRequestOutcome.Queued);
        (await NextAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task Idle_previews_are_for_the_titles_home_lists_hold_every_poster_row_title_included_and_never_one_on_no_list()
    {
        await using var browse = await BrowseHarness.StartAsync();               // 30 movies: more than a row holds
        int offList, listedOnly;
        await using (var db = browse.Db())
        {
            // Two available movies taken off every list: the oldest, in no genre, without a backdrop and a logo.
            var two = await db.CatalogItems.Where(i => i.Type == CatalogItemType.Movie && i.IsAvailable).OrderBy(i => i.Id).Select(i => i.Id).Take(2).ToListAsync();
            (offList, listedOnly) = (two[0], two[1]);
            await db.CatalogItems.Where(i => two.Contains(i.Id))
                    .ExecuteUpdateAsync(set => set.SetProperty(i => i.AddedAt, DateTime.UtcNow.AddYears(-30))
                                                  .SetProperty(i => i.LastLeafAddedAt, (DateTime?)null)
                                                  .SetProperty(i => i.BackdropKey, (string?)null).SetProperty(i => i.LogoKey, (string?)null));
            await db.ItemGenres.Where(l => two.Contains(l.CatalogItemId)).ExecuteDeleteAsync();
        }
        // One of them on a profile's My List: a list holds it again.
        (await browse.SendAsync(browse.Adult, HttpMethod.Put, $"items/{listedOnly}/state", new { inMyList = true })).IsSuccessStatusCode.Should().BeTrue();

        var home = await browse.JsonAsync(browse.Adult, "home");
        var posterRows = home["rows"]!.AsArray().Select(r => r!.AsObject())
                             .Where(r => r["id"]!.GetValue<string>() is "recent-movies" or "recent-shows" or "mylist" || r["id"]!.GetValue<string>().StartsWith("genre:"))
                             .ToList();
        posterRows.Select(r => r["id"]!.GetValue<string>()).Should().Contain(["recent-movies", "recent-shows", "mylist"]).And.Contain(id => id.StartsWith("genre:"));
        var rowTitles = posterRows.SelectMany(r => r["items"]!.AsArray().Select(c => c!["id"]!.GetValue<int>())).ToHashSet();
        rowTitles.Should().NotContain(offList, "the movie really is on no row");

        await using var read = browse.Db();
        var floor = browse.Services.GetRequiredService<MediaServerSettingsStore>().Current.HomeMinGenreRowItems;
        var candidates = await PreviewService.HomeCandidatesAsync(read, floor, CancellationToken.None);
        candidates.Should().OnlyHaveUniqueItems();
        candidates.Should().Contain(rowTitles, "every title of an unrestricted profile's poster rows is offered (Home's rules and sizes, shared)");
        candidates.Should().Contain(listedOnly, "a title on someone's My List");
        candidates.Should().NotContain(offList, "a title on no list never gets a preview made while idle");
        (await read.CatalogItems.CountAsync(i => (i.Type == CatalogItemType.Movie || i.Type == CatalogItemType.Show) && i.IsAvailable))
            .Should().BeGreaterThan(candidates.Count, "not the whole library");

        // Previews an earlier idle path queued for every title: those of titles on no list are dropped (they have not run);
        // one /home asked for (HomeCandidate: featured's never-watched picks can be any title) and those of list titles are kept.
        var onList = rowTitles.First(id => read.CatalogItems.Any(i => i.Id == id && i.Type == CatalogItemType.Movie && i.DefaultFileId != null));
        var listedShow = rowTitles.First(id => read.CatalogItems.Any(i => i.Id == id && i.Type == CatalogItemType.Show));
        var episode = await read.CatalogItems.Where(e => e.GrandparentId == listedShow && e.Type == CatalogItemType.Episode && e.DefaultFileId != null)
                                .Select(e => new { e.Id, File = e.DefaultFileId!.Value }).FirstAsync();
        async Task<int> Queued(int itemId, int fileId, MediaJobPriority priority)
        {
            await using var db = browse.Db();
            var file = await db.LibraryFiles.AsNoTracking().SingleAsync(f => f.Id == fileId);
            var asset = new MediaAsset
            {
                Kind = MediaAssetKind.Preview, LibraryFileId = fileId, CatalogItemId = itemId, ContentKey = TrickplayLayout.NewUrlKey(), FileSize = file.Size, FileMtime = file.Mtime,
                GeneratorVersion = PreviewPlan.GeneratorVersion, State = MediaAssetState.Queued, Priority = (int)priority, ParamsJson = "{}", Units = 1,
                RequestedAt = DateTime.UtcNow,
            };
            db.MediaAssets.Add(asset);
            await db.SaveChangesAsync();
            return asset.Id;
        }
        int FileOf(int itemId) => read.CatalogItems.Where(i => i.Id == itemId).Select(i => i.DefaultFileId!.Value).First();
        var offListBackfill = await Queued(offList, FileOf(offList), MediaJobPriority.Backfill);
        var offListRecent   = await Queued(offList, FileOf(offList), MediaJobPriority.Recent);
        var offListAsked    = await Queued(offList, FileOf(offList), MediaJobPriority.HomeCandidate);
        var onListBackfill  = await Queued(onList, FileOf(onList), MediaJobPriority.Backfill);
        var episodeBackfill = await Queued(episode.Id, episode.File, MediaJobPriority.Backfill);
        await using var maintenanceDb = browse.Db();
        var stale = await browse.Services.GetRequiredService<PreviewGenerator>().StaleAsync(maintenanceDb, CancellationToken.None);
        stale.Should().BeEquivalentTo([offListBackfill, offListRecent], "the idle path's previews of a title on no list");
        stale.Should().NotContain([offListAsked, onListBackfill, episodeBackfill]);
    }

    [FfmpegFact]
    public async Task Home_never_waits_for_or_starts_an_encode_and_the_setting_turns_previews_off()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var h = await StartAsync(new MediaJobOptions
        {
            BeforeRun = async _ =>
            {
                held.TrySetResult();
                await release.Task;
            },
        });
        var movie = h.Movie();
        var file = await h.UseMediaAsync(movie, media.Get("engine.mkv"));
        string tag;
        try
        {
            (await h.Browse.GetAsync(h.Browse.Adult, "home")).StatusCode.Should().Be(HttpStatusCode.OK);
            await held.Task.WaitAsync(TimeSpan.FromSeconds(30));                 // the job was claimed, and is held before it starts
            var clock = Stopwatch.StartNew();
            var response = await h.Browse.GetAsync(h.Browse.Adult, "home");
            clock.Stop();
            response.StatusCode.Should().Be(HttpStatusCode.OK);
            tag = response.Headers.ETag!.Tag;
            clock.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(3), "the page never waits for the job it queued");
            Cards(JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsObject()).Where(c => c["id"]!.GetValue<int>() == movie)
                .Should().OnlyContain(c => c["previewUrl"] == null);
            await using (var db = h.Browse.Db())
                (await db.MediaAssets.AsNoTracking().Where(a => a.Kind == MediaAssetKind.Preview && a.LibraryFileId == file).Select(a => a.State).ToListAsync())
                    .Should().Equal([MediaAssetState.Queued], "queued once (the second page added nothing), not started");
            Directory.Exists(Path.Combine(h.Services.GetRequiredService<PreviewGenerator>().PreviewRoot)).Should().BeFalse("no encode ran on the request");
        }
        finally
        {
            release.TrySetResult();
        }
        await WaitReadyAsync(h, file);
        // Followed until a page carries it (another job's move may come first; see the first test).
        var ready = await h.Browse.WaitForPageAsync(h.Browse.Adult, "home", tag,
                                                    page => Cards(page).Any(c => c["id"]!.GetValue<int>() == movie && c["previewUrl"] != null),
                                                    "the preview that became ready moves /home's ETag");
        Cards(ready).Where(c => c["id"]!.GetValue<int>() == movie).Should().Contain(c => c["previewUrl"] != null);

        // PreviewsEnabled off: no previewUrl (FeaturedItem keeps null), and nothing more is queued.
        var store = h.Services.GetRequiredService<MediaServerSettingsStore>();
        var settings = store.Current.Clone();
        settings.PreviewsEnabled = false;
        store.Save(settings);
        var off = await h.Browse.JsonAsync(h.Browse.Adult, "home");
        Cards(off).Should().OnlyContain(c => c["previewUrl"] == null);
        off.ToJsonString().Should().NotContain(PreviewGenerator.UrlPrefix);
    }
}
