using System.Collections.Concurrent;
using System.Net;
using System.Text;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using SkiaSharp;
using Snacks.MediaServer;
using Snacks.MediaServer.Admin;
using Snacks.MediaServer.Api.Browse;
using Snacks.MediaServer.Catalog;
using Snacks.MediaServer.Catalog.Artwork;
using Snacks.MediaServer.Catalog.Music;
using Snacks.MediaServer.Data;
using Snacks.MediaServer.Library.Classification;
using Snacks.MediaServer.Library.Identity;
using Snacks.Models;
using Snacks.Tests.MediaServer.Browse;
using Snacks.Tests.MediaServer.MediaLibrary;
using Xunit;

namespace Snacks.Tests.MediaServer.Catalog;

/// <summary>
///     Online music metadata: albums and then artists are matched with MusicBrainz (by tagged ids, else an exact and
///     unambiguous search) and get genres, a Cover Art Archive cover only when they have no art of their own, a Wikipedia
///     biography with its credit, an artist photo (fanart.tv with the project key in a header and the personal key beside
///     it, else a Commons photo whose licence needs no credit) that the cover mosaic never replaces. Local art always wins,
///     nothing is renamed or re-keyed, the switch off sends nothing, and every request carries only the Snacks User-Agent.
///     The network is a fake answering synthetic MusicBrainz, Wikimedia and fanart.tv documents.
/// </summary>
[Collection("EnvConfigOverrides")]
public sealed class MusicMetadataTests
{
    private const string ArtistId = "11111111-1111-4111-8111-111111111111";
    private const string GroupId  = "22222222-2222-4222-8222-222222222222";
    private const string Qid      = "Q4242424";

    private static readonly byte[] OnlineCover = TestImages.Solid(600, 600, new SKColor(200, 30, 60));
    private static readonly byte[] CommonsPhoto = TestImages.Solid(800, 700, new SKColor(20, 120, 200));
    private static readonly byte[] FanartThumb = TestImages.Solid(1000, 1000, new SKColor(240, 200, 20));
    private static readonly byte[] FanartBackground = TestImages.Solid(1280, 720, new SKColor(30, 30, 30));
    private static readonly byte[] AudioDbThumb = TestImages.Solid(700, 700, new SKColor(90, 200, 120));
    private static readonly byte[] AudioDbFanart = TestImages.Solid(1280, 720, new SKColor(60, 20, 90));

    [Fact]
    public async Task Tagged_music_gets_genres_an_online_cover_a_photo_and_a_credited_biography_with_only_the_Snacks_user_agent()
    {
        using var h = new MusicHarness();
        h.Web.TaggedBand();
        var library = await h.Library.CreateLibraryAsync(LibraryKind.Music, "music");
        h.Library.Write("music/Test Band/2019 - First Light/01 - Dawn.flac", Track("Dawn", 1, tagged: true));
        h.Library.Write("music/Test Band/2019 - First Light/02 - Noon.flac", Track("Noon", 2, tagged: true));
        await h.Library.ScanAndProbeAsync(library);

        await h.RunUntilIdleAsync();

        var album = (await h.Library.ItemsAsync(CatalogItemType.Album)).Single();
        album.PosterKey.Should().Be(ArtworkKeys.Compute(OnlineCover), "the album had no art of its own");
        ArtworkMeta.Parse(album.ArtworkMetaJson).PosterOnline.Should().BeTrue();
        album.MusicBrainzMatchId.Should().Be(GroupId);
        album.MatchState.Should().Be(MatchState.Matched, "matched online, while its names keep following the tags");
        album.Title.Should().Be("First Light");
        (await h.GenresAsync(album.Id)).Should().Equal("Alternative Rock", "Art Rock", "Rock and Roll");

        var artist = (await h.Library.ItemsAsync(CatalogItemType.Artist)).Single();
        artist.PosterKey.Should().Be(ArtworkKeys.Compute(CommonsPhoto), "a public-domain Commons photo replaces the cover mosaic");
        artist.Overview.Should().Be("Test Band are a synthetic band; they tour.");
        artist.SortTitle.Should().Be("test band", "artists sort by the name as shown, not MusicBrainz's sort name (\"Band, Test\")");
        artist.IdentityKey.Should().Be(IdentityKeys.Artist("Test Band", ArtistId));
        (await h.GenresAsync(artist.Id)).Should().Equal("Shoegaze", "Dream Pop");
        var credits = MusicCredits.Parse(artist.CreditsJson);
        credits["overview"].Should().Be(new MusicCredit("Wikipedia", "https://en.wikipedia.org/wiki/Test_Band", "CC BY-SA 4.0"));
        credits["poster"].Should().Be(new MusicCredit("Wikimedia Commons", "https://commons.wikimedia.org/wiki/File:Test_Band_live.jpg", "CC0", "A. Photographer"));

        h.Web.Seen.Should().NotBeEmpty().And.OnlyContain(r => r.UserAgent == MusicWeb.UserAgent && r.Cookie == null && r.TraceParent == null);
        MusicWeb.UserAgent.Should().MatchRegex(@"^Snacks/[0-9A-Za-z.\-]+ \( https://github\.com/derekshreds/Snacks \)$");
        h.Web.Seen.Should().NotContain(r => r.Host.Contains("fanart", StringComparison.Ordinal), "no fanart.tv key is in effect in tests");

        // The mosaic never replaces the photo, and the archive.org redirect chain was followed within its hosts.
        await h.Covers.SweepAsync(CancellationToken.None);
        (await h.Library.ItemAsync(artist.Id)).PosterKey.Should().Be(ArtworkKeys.Compute(CommonsPhoto));
        h.Web.Seen.Select(r => r.Host).Should().Contain(new[] { "coverartarchive.org", "archive.org", "ia800100.us.archive.org" });

        // The players' artist and album details carry the biography, its credits and the genres.
        await using var db = h.Library.Db();
        var principal = TestPolicies.Principal(1, TestPolicies.Adult);
        var artistView = (ArtistDetailView)(await DetailQuery.ItemAsync(db, principal, artist.Id, CancellationToken.None))!;
        artistView.Overview.Should().Be("Test Band are a synthetic band; they tour.");
        artistView.Credits["overview"].License.Should().Be("CC BY-SA 4.0");
        artistView.Genres.Should().Contain("Shoegaze");
        var albumView = (AlbumDetailView)(await DetailQuery.ItemAsync(db, principal, album.Id, CancellationToken.None))!;
        albumView.Genres.Should().Contain("Alternative Rock");
    }

    [Fact]
    public async Task Refreshes_reuse_stored_photos_a_new_language_refetches_biographies_and_a_tagged_id_beats_a_found_one()
    {
        using var h = new MusicHarness();
        h.Web.TaggedBand();
        var library = await h.Library.CreateLibraryAsync(LibraryKind.Music, "music");
        h.Library.Write("music/Test Band/2019 - First Light/01 - Dawn.flac", Track("Dawn", 1, tagged: true));
        await h.Library.ScanAndProbeAsync(library);
        // An id found earlier (search, an album's credit) that the tags now contradict.
        const string found = "33333333-3333-4333-8333-333333333333";
        await using (var db = h.Library.Db())
            await db.CatalogItems.Where(i => i.Type == CatalogItemType.Artist).ExecuteUpdateAsync(u => u.SetProperty(i => i.MusicBrainzMatchId, found));

        await h.RunUntilIdleAsync();
        var artist = (await h.Library.ItemsAsync(CatalogItemType.Artist)).Single();
        artist.MusicBrainzMatchId.Should().Be(ArtistId, "the tagged id wins");
        h.Web.Seen.Should().NotContain(r => r.Url.Contains(found, StringComparison.Ordinal));
        h.Web.Seen.Count(r => r.Host == "upload.wikimedia.org").Should().Be(1);

        // The 90-day refresh finds the stored photo by its source and downloads nothing again.
        h.Library.Time.Offset += TimeSpan.FromDays(120);
        await h.RunUntilIdleAsync();
        h.Web.Seen.Count(r => r.Host == "upload.wikimedia.org").Should().Be(1);
        (await h.Library.ItemAsync(artist.Id)).PosterKey.Should().Be(ArtworkKeys.Compute(CommonsPhoto));

        // A new metadata language fetches the biography again in it.
        h.Web.Json["https://www.wikidata.org/w/api.php?action=wbgetentities"] = """
            {"entities":{"@QID":{"sitelinks":{"dewiki":{"site":"dewiki","title":"Test Band"},"enwiki":{"site":"enwiki","title":"Test Band"}}}}}
            """.Replace("@QID", Qid);
        h.Web.Json["https://de.wikipedia.org/api/rest_v1/page/summary/Test_Band"] = """
            {"type":"standard","title":"Test Band","extract":"Test Band ist eine synthetische Band.","content_urls":{"desktop":{"page":"https://de.wikipedia.org/wiki/Test_Band"}}}
            """;
        h.SaveSettings(s => s.MetadataLanguage = "de-DE");
        await h.RunUntilIdleAsync();
        artist = await h.Library.ItemAsync(artist.Id);
        artist.Overview.Should().Be("Test Band ist eine synthetische Band.");
        artist.MetadataLanguage.Should().Be("de");
        MusicCredits.Parse(artist.CreditsJson)["overview"].Url.Should().Be("https://de.wikipedia.org/wiki/Test_Band");
    }

    [Fact]
    public async Task A_matched_album_keeps_following_its_tags()
    {
        using var h = new MusicHarness();
        h.Web.TaggedBand();
        var library = await h.Library.CreateLibraryAsync(LibraryKind.Music, "music");
        var path = h.Library.Write("music/Test Band/2019 - First Light/01 - Dawn.flac", Track("Dawn", 1, tagged: true));
        await h.Library.ScanAndProbeAsync(library);
        await h.RunUntilIdleAsync();
        var album = (await h.Library.ItemsAsync(CatalogItemType.Album)).Single();
        album.MatchState.Should().Be(MatchState.Matched);

        var retagged = Track("Dawn", 1, tagged: true);
        h.Library.Write("music/Test Band/2019 - First Light/01 - Dawn.flac", retagged with { Tags = retagged.Tags! with { Album = "First Light (Remastered)" } },
                        age: TimeSpan.FromMinutes(30));
        await h.Library.ScanAndProbeAsync(library);

        album = await h.Library.ItemAsync(album.Id);
        album.Title.Should().Be("First Light (Remastered)", "names come from the tags, matched or not");
        album.MatchState.Should().Be(MatchState.Matched);
        path.Should().NotBeNull();
    }

    [Fact]
    public async Task Local_art_always_wins_over_an_online_cover()
    {
        using var h = new MusicHarness();
        h.Web.TaggedBand();
        var library = await h.Library.CreateLibraryAsync(LibraryKind.Music, "music");
        h.Library.Write("music/Test Band/2019 - First Light/01 - Dawn.flac", Track("Dawn", 1, tagged: true));
        await h.Library.ScanAndProbeAsync(library);

        await h.RunUntilIdleAsync();
        var album = (await h.Library.ItemsAsync(CatalogItemType.Album)).Single();
        album.PosterKey.Should().Be(ArtworkKeys.Compute(OnlineCover));

        // A folder image added later replaces the online cover at the next sweep, and the album is never fetched over it again.
        var folder = TestImages.Solid(500, 500, new SKColor(10, 160, 90));
        await File.WriteAllBytesAsync(h.Library.PathOf("music/Test Band/2019 - First Light/folder.jpg"), folder);
        await h.Covers.SweepAsync(CancellationToken.None);
        album = await h.Library.ItemAsync(album.Id);
        album.PosterKey.Should().Be(ArtworkKeys.Compute(folder));
        ArtworkMeta.Parse(album.ArtworkMetaJson).PosterOnline.Should().BeFalse();

        h.Library.Time.Offset += TimeSpan.FromDays(120);
        var before = h.Web.Seen.Count(r => r.Host == "coverartarchive.org");
        await h.RunUntilIdleAsync();
        h.Web.Seen.Count(r => r.Host == "coverartarchive.org").Should().Be(before, "an album with its own art is never given an online cover");
        (await h.Library.ItemAsync(album.Id)).PosterKey.Should().Be(ArtworkKeys.Compute(folder));
    }

    [Fact]
    public async Task An_untagged_album_is_matched_by_an_exact_search_and_names_its_artist_without_an_artist_search()
    {
        using var h = new MusicHarness();
        h.Web.TaggedBand();
        h.Web.Json["https://musicbrainz.org/ws/2/release-group?query="] = ReleaseGroupSearch(
            ("99999999-9999-4999-8999-999999999999", "First Light (Live)", "2020-01-01", "Test Band"),
            (GroupId, "First Light", "2019-03-01", "Test Band"),
            ("88888888-8888-4888-8888-888888888888", "First Light", "2019-05-01", "Other Band"));
        var library = await h.Library.CreateLibraryAsync(LibraryKind.Music, "music");
        h.Library.Write("music/Test Band/2019 - First Light/01 - Dawn.flac", Track("Dawn", 1, tagged: false));
        await h.Library.ScanAndProbeAsync(library);

        await h.RunUntilIdleAsync();

        var album = (await h.Library.ItemsAsync(CatalogItemType.Album)).Single();
        album.MusicBrainzMatchId.Should().Be(GroupId);
        var artist = (await h.Library.ItemsAsync(CatalogItemType.Artist)).Single();
        artist.MusicBrainzMatchId.Should().Be(ArtistId, "the matched album's credit names its artist");
        artist.MusicBrainzId.Should().BeNull("a found id is never part of the identity");
        artist.IdentityKey.Should().Be(IdentityKeys.ArtistName("Test Band"));
        artist.Overview.Should().NotBeNull();
        h.Web.Seen.Should().NotContain(r => r.Url.StartsWith("https://musicbrainz.org/ws/2/artist?query=", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Ambiguous_names_are_never_guessed_and_wait_with_the_candidates_named()
    {
        using var h = new MusicHarness();
        h.Web.Json["https://musicbrainz.org/ws/2/release-group?query="] = ReleaseGroupSearch();
        h.Web.Json["https://musicbrainz.org/ws/2/artist?query="] = $$"""
            {"artists":[
              {"id":"{{ArtistId}}","name":"Test Band","disambiguation":"synthetic shoegaze band","score":100},
              {"id":"77777777-7777-4777-8777-777777777777","name":"Test Band","disambiguation":"synthetic jazz trio","score":100}]}
            """;
        var library = await h.Library.CreateLibraryAsync(LibraryKind.Music, "music");
        h.Library.Write("music/Test Band/2019 - First Light/01 - Dawn.flac", Track("Dawn", 1, tagged: false));
        await h.Library.ScanAndProbeAsync(library);

        await h.RunUntilIdleAsync();

        var album = (await h.Library.ItemsAsync(CatalogItemType.Album)).Single();
        album.MatchIssue.Should().Be(MatchIssue.NotFound);
        album.MatchAttempts.Should().Be(1);
        var artist = (await h.Library.ItemsAsync(CatalogItemType.Artist)).Single();
        artist.MatchIssue.Should().Be(MatchIssue.Ambiguous);
        artist.MatchNote.Should().Contain("synthetic shoegaze band").And.Contain("synthetic jazz trio");
        artist.MusicBrainzMatchId.Should().BeNull();
        artist.Overview.Should().BeNull();
        artist.MetadataRefreshedAt.Should().BeNull();
        artist.NextMatchAttemptAt.Should().BeCloseTo(h.Now + TimeSpan.FromHours(1), TimeSpan.FromMinutes(1), "misses retry on the usual backoff");
    }

    [Fact]
    public async Task With_the_switch_off_nothing_is_sent_and_turning_it_on_fetches_the_music()
    {
        using var h = new MusicHarness();
        h.Web.TaggedBand();
        h.SaveSettings(s => s.FetchMusicMetadata = false);
        var library = await h.Library.CreateLibraryAsync(LibraryKind.Music, "music");
        h.Library.Write("music/Test Band/2019 - First Light/01 - Dawn.flac", Track("Dawn", 1, tagged: true));
        await h.Library.ScanAndProbeAsync(library);

        (await h.Matcher.RunPassAsync(CancellationToken.None)).Stop.Should().Be(MusicPassStop.Off);
        h.Web.Seen.Should().BeEmpty();

        h.SaveSettings(s => s.FetchMusicMetadata = true);
        await h.RunUntilIdleAsync();
        (await h.Library.ItemsAsync(CatalogItemType.Album)).Single().MusicBrainzMatchId.Should().Be(GroupId);
    }

    [Fact]
    public async Task A_Commons_photo_that_needs_a_credit_is_not_used_until_players_show_credits()
    {
        using var h = new MusicHarness();
        h.Web.TaggedBand(commonsLicense: "CC BY-SA 4.0", attributionRequired: true);
        var library = await h.Library.CreateLibraryAsync(LibraryKind.Music, "music");
        h.Library.Write("music/Test Band/2019 - First Light/01 - Dawn.flac", Track("Dawn", 1, tagged: true));
        await h.Library.ScanAndProbeAsync(library);

        await h.RunUntilIdleAsync();

        var artist = (await h.Library.ItemsAsync(CatalogItemType.Artist)).Single();
        artist.PosterKey.Should().Be(ArtworkKeys.Compute(OnlineCover), "the artist keeps the image made from its album cover");
        ArtworkMeta.Parse(artist.ArtworkMetaJson).PosterOnline.Should().BeFalse();
        MusicCredits.Parse(artist.CreditsJson).Should().NotContainKey("poster");
        h.Web.Seen.Should().NotContain(r => r.Host == "upload.wikimedia.org" || r.Host == "thumb.wikimedia.org");
    }

    [Fact]
    public async Task Fanart_sends_the_project_key_and_the_personal_key_in_headers_and_gives_the_photo_background_and_logo()
    {
        using var h = new MusicHarness();
        h.Web.TaggedBand();
        h.Sources.FanartProjectKey = "projectstandin0000";
        h.Integrations.FanartTv = new FanartTvIntegration { PersonalKey = "personalstandin1111" };
        h.Web.Json[$"https://webservice.fanart.tv/v3.2/music/{ArtistId}"] = $$"""
            {"name":"Test Band","mbid_id":"{{ArtistId}}",
             "artistthumb":[{"id":"1","url":"https://assets.fanart.tv/fanart/test-band-thumb.jpg","likes":"2"}],
             "artistbackground":[{"id":"2","url":"http://assets.fanart.tv/fanart/test-band-bg.jpg","likes":"1"}],
             "hdmusiclogo":[{"id":"3","url":"https://assets.fanart.tv/fanart/test-band-logo.png","likes":"1","lang":"en"}],
             "albums":[{"release_group_id":"{{GroupId}}","albumcover":[{"id":"4","url":"https://evil.example/cover.jpg","likes":"9"}]}]}
            """;
        h.Web.Images["https://assets.fanart.tv/fanart/test-band-thumb.jpg"] = FanartThumb;
        h.Web.Images["https://assets.fanart.tv/fanart/test-band-bg.jpg"] = FanartBackground;
        h.Web.Images["https://assets.fanart.tv/fanart/test-band-logo.png"] = TestImages.Logo(800, 310, SKColors.White);
        var library = await h.Library.CreateLibraryAsync(LibraryKind.Music, "music");
        h.Library.Write("music/Test Band/2019 - First Light/01 - Dawn.flac", Track("Dawn", 1, tagged: true));
        await h.Library.ScanAndProbeAsync(library);

        await h.RunUntilIdleAsync();

        var artist = (await h.Library.ItemsAsync(CatalogItemType.Artist)).Single();
        artist.PosterKey.Should().Be(ArtworkKeys.Compute(FanartThumb), "fanart.tv's artist photo comes before Commons");
        artist.BackdropKey.Should().Be(ArtworkKeys.Compute(FanartBackground));
        artist.LogoKey.Should().NotBeNull();
        MusicCredits.Parse(artist.CreditsJson)["poster"].Source.Should().Be("fanart.tv");

        var fanart = h.Web.Seen.Where(r => r.Host == "webservice.fanart.tv").ToList();
        fanart.Should().NotBeEmpty().And.OnlyContain(r => r.ApiKey == "projectstandin0000" && r.ClientKey == "personalstandin1111");
        h.Web.Seen.Should().OnlyContain(r => !r.Url.Contains("standin", StringComparison.Ordinal), "keys never travel in a URL");
        h.Web.Seen.Where(r => r.Host == "assets.fanart.tv").Should().OnlyContain(r => r.ApiKey == null, "image downloads carry no key");
        h.Web.Seen.Should().NotContain(r => r.Host == "evil.example", "image URLs are only followed to fanart.tv's own host");
    }

    /// <summary> TheAudioDB's answer for Test Band (listed under <paramref name="list"/>): a photo and a background on its image host, a logo off it. </summary>
    private static string AudioDbAnswer(string list = "artists") => $$"""
        {"{{list}}":[{"idArtist":"555","strArtist":"Test Band","strMusicBrainzID":"{{ArtistId}}",
          "strArtistThumb":"https://r2.theaudiodb.com/images/media/artist/thumb/test-band.jpg",
          "strArtistFanart":"https://r2.theaudiodb.com/images/media/artist/fanart/test-band.jpg","strArtistFanart2":null,
          "strArtistLogo":"https://evil.example/images/media/artist/logo/test-band.png"}]}
        """;

    private static void AudioDbImages(FakeMusicWeb web)
    {
        web.Images["https://r2.theaudiodb.com/images/media/artist/thumb/test-band.jpg"] = AudioDbThumb;
        web.Images["https://r2.theaudiodb.com/images/media/artist/fanart/test-band.jpg"] = AudioDbFanart;
    }

    [Fact]
    public async Task TheAudioDB_gives_the_photo_and_background_fanart_tv_lacks_and_the_users_own_key_goes_to_its_v2_API_in_a_header_at_its_pace()
    {
        using var h = new MusicHarness();
        h.Web.TaggedBand();
        h.Sources.AudioDbBuiltInKey = "builtinstandin";
        h.Integrations.TheAudioDb = new TheAudioDbIntegration { ApiKey = "ownstandin2222" };
        h.Web.Json[$"https://www.theaudiodb.com/api/v2/json/lookup/artist_mb/{ArtistId}"] = AudioDbAnswer("lookup");
        AudioDbImages(h.Web);
        var library = await h.Library.CreateLibraryAsync(LibraryKind.Music, "music");
        h.Library.Write("music/Test Band/2019 - First Light/01 - Dawn.flac", Track("Dawn", 1, tagged: true));
        await h.Library.ScanAndProbeAsync(library);

        await h.RunUntilIdleAsync();

        var artist = (await h.Library.ItemsAsync(CatalogItemType.Artist)).Single();
        artist.PosterKey.Should().Be(ArtworkKeys.Compute(AudioDbThumb), "with no fanart.tv photo, TheAudioDB's comes before Commons");
        ArtworkMeta.Parse(artist.ArtworkMetaJson).PosterOnline.Should().BeTrue();
        artist.BackdropKey.Should().Be(ArtworkKeys.Compute(AudioDbFanart));
        artist.LogoKey.Should().BeNull("an image off TheAudioDB's own hosts is never followed");
        var credits = MusicCredits.Parse(artist.CreditsJson);
        credits["poster"].Should().Be(new MusicCredit("TheAudioDB", "https://www.theaudiodb.com/artist/555"));
        credits["backdrop"].Should().Be(new MusicCredit("TheAudioDB", "https://www.theaudiodb.com/artist/555"));

        var asked = h.Web.Seen.Where(r => r.Host == "www.theaudiodb.com").Should().ContainSingle().Subject;
        asked.Url.Should().Be($"https://www.theaudiodb.com/api/v2/json/lookup/artist_mb/{ArtistId}", "a premium key is asked through the v2 API");
        asked.AudioDbKey.Should().Be("ownstandin2222", "in the X-API-KEY header, replacing the built-in key");
        h.Web.Seen.Should().NotContain(r => r.Url.Contains("standin", StringComparison.Ordinal), "neither key travels in a URL here");
        h.Web.Seen.Should().NotContain(r => r.Host == "evil.example");
        h.Web.Seen.Should().NotContain(r => r.Host == "upload.wikimedia.org", "the Commons photo is not needed");
        // TheAudioDB allows 30 requests a minute with its free key and 100 with a premium one: one request at a time, at most one
        // every 2.1 s (v1, the free key) or 0.65 s (v2, the user's key).
        MusicBucket.AudioDb.Interval.Should().BeGreaterThanOrEqualTo(TimeSpan.FromSeconds(2.1));
        MusicBucket.AudioDbPremium.Interval.Should().BeGreaterThanOrEqualTo(TimeSpan.FromSeconds(0.6));
        (MusicBucket.AudioDb.Concurrency, MusicBucket.AudioDbPremium.Concurrency).Should().Be((1, 1));
    }

    [Fact]
    public async Task An_artist_MusicBrainz_cannot_tell_apart_by_name_takes_the_MusicBrainz_id_TheAudioDB_names_and_gets_its_photo()
    {
        using var h = new MusicHarness();
        h.Web.TaggedBand();
        h.Sources.AudioDbBuiltInKey = "builtinstandin";
        h.Web.Json["https://musicbrainz.org/ws/2/release-group?query="] = ReleaseGroupSearch();
        h.Web.Json["https://musicbrainz.org/ws/2/artist?query="] = $$"""
            {"artists":[
              {"id":"{{ArtistId}}","name":"Test Band","disambiguation":"synthetic shoegaze band","score":100},
              {"id":"77777777-7777-4777-8777-777777777777","name":"Test Band","disambiguation":"synthetic jazz trio","score":100}]}
            """;
        h.Web.Json["https://www.theaudiodb.com/api/v1/json/builtinstandin/search.php?s="] = AudioDbAnswer();
        h.Web.Json[$"https://www.theaudiodb.com/api/v1/json/builtinstandin/artist-mb.php?i={ArtistId}"] = AudioDbAnswer();
        AudioDbImages(h.Web);
        var library = await h.Library.CreateLibraryAsync(LibraryKind.Music, "music");
        h.Library.Write("music/Test Band/2019 - First Light/01 - Dawn.flac", Track("Dawn", 1, tagged: false));
        await h.Library.ScanAndProbeAsync(library);

        await h.RunUntilIdleAsync();

        var artist = (await h.Library.ItemsAsync(CatalogItemType.Artist)).Single();
        artist.MusicBrainzMatchId.Should().Be(ArtistId, "TheAudioDB's one Test Band names its MusicBrainz artist");
        artist.MatchIssue.Should().Be(MatchIssue.None);
        artist.PosterKey.Should().Be(ArtworkKeys.Compute(AudioDbThumb));
        h.Web.Seen.Should().Contain(r => r.Url.StartsWith("https://www.theaudiodb.com/api/v1/json/builtinstandin/search.php?s=Test%20Band", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Artists_looked_up_before_TheAudioDB_without_a_photo_are_looked_up_again_once_and_get_its_photo()
    {
        using var h = new MusicHarness();
        h.Web.TaggedBand(commonsLicense: "CC BY-SA 4.0", attributionRequired: true);   // the Commons photo needs a credit: not taken
        var library = await h.Library.CreateLibraryAsync(LibraryKind.Music, "music");
        h.Library.Write("music/Test Band/2019 - First Light/01 - Dawn.flac", Track("Dawn", 1, tagged: true));
        await h.Library.ScanAndProbeAsync(library);
        await h.RunUntilIdleAsync();
        var before = (await h.Library.ItemsAsync(CatalogItemType.Artist)).Single();
        ArtworkMeta.Parse(before.ArtworkMetaJson).PosterOnline.Should().BeFalse("no source had a photo (the precondition)");
        ArtworkMeta.Parse(before.ArtworkMetaJson).PhotoSources.Should().Be(MusicMatcher.PhotoSources, "every lookup is stamped with its sources");
        before.NextMatchAttemptAt.Should().BeAfter(h.Now + TimeSpan.FromDays(1), "a matched artist waits for its next refresh");

        // As stored by a server before TheAudioDB: no stamp. TheAudioDB now answers; the server restarts.
        var unstamped = (ArtworkMeta.Parse(before.ArtworkMetaJson) with { PhotoSources = 0 }).ToJson();
        await using (var db = h.Library.Db())
            await db.CatalogItems.Where(i => i.Id == before.Id).ExecuteUpdateAsync(u => u.SetProperty(i => i.ArtworkMetaJson, unstamped));
        h.Sources.AudioDbBuiltInKey = "builtinstandin";
        h.Web.Json[$"https://www.theaudiodb.com/api/v1/json/builtinstandin/artist-mb.php?i={ArtistId}"] = AudioDbAnswer();
        AudioDbImages(h.Web);
        h.Matcher.RestartedForTests();
        await h.RunUntilIdleAsync();

        var after = await h.Library.ItemAsync(before.Id);
        after.PosterKey.Should().Be(ArtworkKeys.Compute(AudioDbThumb), "looked up again at once, not at its next refresh");
        ArtworkMeta.Parse(after.ArtworkMetaJson).PhotoSources.Should().Be(MusicMatcher.PhotoSources);
        MusicCredits.Parse(after.CreditsJson)["poster"].Source.Should().Be("TheAudioDB");

        // Once only: another restart asks nothing again.
        var asked = h.Web.Seen.Count(r => r.Host == "www.theaudiodb.com");
        h.Matcher.RestartedForTests();
        await h.RunUntilIdleAsync();
        h.Web.Seen.Count(r => r.Host == "www.theaudiodb.com").Should().Be(asked);
    }

    [Fact]
    public async Task A_busy_MusicBrainz_pauses_music_matching_without_marking_anything_failed_and_redirects_leave_no_allowed_host()
    {
        using var h = new MusicHarness();
        h.Web.TaggedBand();
        h.Web.Statuses[$"https://musicbrainz.org/ws/2/release-group/{GroupId}"] = (HttpStatusCode.ServiceUnavailable, TimeSpan.FromSeconds(120));
        var library = await h.Library.CreateLibraryAsync(LibraryKind.Music, "music");
        h.Library.Write("music/Test Band/2019 - First Light/01 - Dawn.flac", Track("Dawn", 1, tagged: true));
        await h.Library.ScanAndProbeAsync(library);

        var result = await h.Matcher.RunPassAsync(CancellationToken.None);

        result.Stop.Should().Be(MusicPassStop.Transient);
        result.RetryAfter.Should().BeGreaterThanOrEqualTo(TimeSpan.FromSeconds(120));
        var album = (await h.Library.ItemsAsync(CatalogItemType.Album)).Single();
        album.MatchAttempts.Should().Be(0);
        album.MatchIssue.Should().Be(MatchIssue.None);
        album.NextMatchAttemptAt.Should().NotBeNull();

        // A cover redirect that leaves coverartarchive.org / archive.org is not followed.
        h.Web.Redirects[$"https://coverartarchive.org/release-group/{GroupId}/front-1200"] = "https://evil.example/cover.jpg";
        var cover = await h.Sources.GetFrontCoverAsync(GroupId, releaseGroup: true, CancellationToken.None);
        cover.Should().BeNull();
        h.Web.Seen.Should().NotContain(r => r.Host == "evil.example");
    }

    [Fact]
    public async Task Locked_music_is_never_touched()
    {
        using var h = new MusicHarness();
        h.Web.TaggedBand();
        var library = await h.Library.CreateLibraryAsync(LibraryKind.Music, "music");
        h.Library.Write("music/Test Band/2019 - First Light/01 - Dawn.flac", Track("Dawn", 1, tagged: true));
        await h.Library.ScanAndProbeAsync(library);
        await using (var db = h.Library.Db())
            await db.CatalogItems.Where(i => i.Type == CatalogItemType.Album || i.Type == CatalogItemType.Artist)
                    .ExecuteUpdateAsync(u => u.SetProperty(i => i.MatchLocked, true));

        await h.RunUntilIdleAsync();

        h.Web.Seen.Should().BeEmpty();
        (await h.Library.ItemsAsync(CatalogItemType.Album)).Single().PosterKey.Should().BeNull();
    }

    [Fact]
    public async Task Fix_match_searches_MusicBrainz_and_keeps_the_choice_manual_and_locked_through_refreshes()
    {
        using var h = new MusicHarness();
        h.Web.TaggedBand();
        const string other = "44444444-4444-4444-8444-444444444444";
        const string otherGroup = "55555555-5555-4555-8555-555555555555";
        const string otherRelease = "66666666-6666-4666-8666-666666666666";
        string Ids(string json) => json.Replace("@ARTIST", ArtistId).Replace("@OTHERGROUP", otherGroup).Replace("@OTHERRELEASE", otherRelease).Replace("@OTHER", other);
        h.Web.Json["https://musicbrainz.org/ws/2/artist?query="] = Ids("""
            {"artists":[
              {"id":"@ARTIST","name":"Test Band","type":"Group","country":"GB","disambiguation":"synthetic shoegaze band","life-span":{"begin":"1991"}},
              {"id":"@OTHER","name":"Test Band","type":"Group","country":"US","disambiguation":"synthetic jazz trio","life-span":{"begin":"2008-02"}}]}
            """);
        h.Web.Json[$"https://musicbrainz.org/ws/2/artist/{other}"] = Ids("""{"id":"@OTHER","name":"Test Band","sort-name":"Test Band","genres":[{"name":"jazz","count":3}],"relations":[]}""");
        h.Web.Json["https://musicbrainz.org/ws/2/release-group?query="] = ReleaseGroupSearch((otherGroup, "First Light", "2020-06-01", "Test Band"));
        h.Web.Json[$"https://musicbrainz.org/ws/2/release/{otherRelease}"] = Ids("""{"id":"@OTHERRELEASE","release-group":{"id":"@OTHERGROUP"}}""");
        h.Web.Json[$"https://musicbrainz.org/ws/2/release-group/{otherGroup}"] = Ids("""
            {"id":"@OTHERGROUP","title":"First Light (Deluxe)","primary-type":"Album","secondary-types":["Compilation"],"first-release-date":"2020-06-01",
             "genres":[{"name":"jazz","count":2}],"artist-credit":[{"name":"Test Band","artist":{"id":"@OTHER","name":"Test Band"}}]}
            """);
        var library = await h.Library.CreateLibraryAsync(LibraryKind.Music, "music");
        h.Library.Write("music/Test Band/2019 - First Light/01 - Dawn.flac", Track("Dawn", 1, tagged: true));
        await h.Library.ScanAndProbeAsync(library);
        await h.RunUntilIdleAsync();
        var artist = (await h.Library.ItemsAsync(CatalogItemType.Artist)).Single();
        var album = (await h.Library.ItemsAsync(CatalogItemType.Album)).Single();
        artist.MatchState.Should().Be(MatchState.Matched, "music matched online counts as matched, like video");

        // The picker: candidates with type, country, year and disambiguation; the year asked for comes first.
        var (artists, error) = await h.Matcher.SearchAsync(CatalogItemType.Artist, "Test Band", null, 2008, CancellationToken.None);
        error.Should().BeNull();
        artists.Select(c => (c.MusicBrainzId, c.Type, c.Country, c.Year, c.Disambiguation))
               .Should().Equal((other, "Group", "US", 2008, "synthetic jazz trio"), (ArtistId, "Group", "GB", 1991, "synthetic shoegaze band"));
        var (albums, _) = await h.Matcher.SearchAsync(CatalogItemType.Album, "First Light", "Test Band", null, CancellationToken.None);
        albums.Single().Should().Be(new MusicMatcher.Candidate(otherGroup, "album", "First Light", 2020, "Album", null, null, "Test Band"));
        h.Web.Seen.Should().Contain(r => Uri.UnescapeDataString(r.Url).Contains("releasegroup:(+First +Light) AND artist:(+Test +Band)", StringComparison.Ordinal));

        // Fix the artist and the album (by a release of the chosen release group): manual, locked, the earlier match's data gone.
        (await h.Matcher.FixMatchAsync(artist.Id, $"https://musicbrainz.org/artist/{other}", CancellationToken.None)).Succeeded.Should().BeTrue();
        (await h.Matcher.FixMatchAsync(album.Id, otherRelease, CancellationToken.None)).Message.Should().Contain("First Light (Deluxe)");
        artist = await h.Library.ItemAsync(artist.Id);
        artist.MusicBrainzMatchId.Should().Be(other);
        artist.MatchState.Should().Be(MatchState.Manual);
        artist.MatchLocked.Should().BeTrue();
        artist.Overview.Should().BeNull("the earlier artist's biography is not the chosen artist's");
        artist.PosterKey.Should().NotBe(ArtworkKeys.Compute(CommonsPhoto), "nor is its photo: the cover mosaic is back");
        (await h.GenresAsync(artist.Id)).Should().Equal("Jazz");
        album = await h.Library.ItemAsync(album.Id);
        album.MusicBrainzMatchId.Should().Be(otherGroup);
        album.MatchState.Should().Be(MatchState.Manual);
        album.Title.Should().Be("First Light", "names stay with the tags");
        (await h.GenresAsync(album.Id)).Should().Equal("Jazz");

        // The worker leaves fixed items alone; Refresh re-reads the chosen ids and keeps them fixed.
        var seen = h.Web.Seen.Count;
        h.Library.Time.Offset += TimeSpan.FromDays(120);
        await h.RunUntilIdleAsync();
        h.Web.Seen.Count.Should().Be(seen);
        (await h.Matcher.RefreshItemAsync(artist.Id, CancellationToken.None)).Message.Should().Be("Refreshed from MusicBrainz.");
        artist = await h.Library.ItemAsync(artist.Id);
        (artist.MusicBrainzMatchId, artist.MatchState, artist.MatchLocked).Should().Be((other, MatchState.Manual, true));
        h.Web.Seen.Skip(seen).Should().Contain(r => r.Url.StartsWith($"https://musicbrainz.org/ws/2/artist/{other}", StringComparison.Ordinal));

        // The catalog page counts and lists music like video.
        var counts = System.Text.Json.JsonSerializer.SerializeToElement(await h.Admin.CountsAsync([CatalogItemType.Album, CatalogItemType.Artist], CancellationToken.None));
        counts.GetProperty("manual").GetInt32().Should().Be(2);
        counts.GetProperty("locked").GetInt32().Should().Be(2);
        var (manual, _) = await h.Admin.ListAsync([CatalogItemType.Album, CatalogItemType.Artist], CatalogListState.Manual, null, null, 0, 10, CancellationToken.None);
        manual.Select(e => e.MusicBrainzId).Should().BeEquivalentTo([other, otherGroup]);
    }

    [Fact]
    public async Task Unmatch_removes_what_was_fetched_online_and_keeps_the_item_until_it_is_refreshed()
    {
        using var h = new MusicHarness();
        h.Web.TaggedBand();
        var library = await h.Library.CreateLibraryAsync(LibraryKind.Music, "music");
        h.Library.Write("music/Test Band/2019 - First Light/01 - Dawn.flac", Track("Dawn", 1, tagged: true));
        await h.Library.ScanAndProbeAsync(library);
        await h.RunUntilIdleAsync();
        var artist = (await h.Library.ItemsAsync(CatalogItemType.Artist)).Single();
        var album = (await h.Library.ItemsAsync(CatalogItemType.Album)).Single();

        (await h.Matcher.UnmatchAsync(artist.Id, CancellationToken.None)).Succeeded.Should().BeTrue();
        (await h.Matcher.UnmatchAsync(album.Id, CancellationToken.None)).Succeeded.Should().BeTrue();
        artist = await h.Library.ItemAsync(artist.Id);
        artist.MusicBrainzMatchId.Should().BeNull();
        artist.Overview.Should().BeNull();
        artist.CreditsJson.Should().BeNull();
        (artist.MatchState, artist.MatchLocked).Should().Be((MatchState.Local, true));
        ArtworkMeta.Parse(artist.ArtworkMetaJson).PosterOnline.Should().BeFalse();
        (await h.GenresAsync(artist.Id)).Should().BeEmpty();
        artist.Title.Should().Be("Test Band");
        album = await h.Library.ItemAsync(album.Id);
        album.PosterKey.Should().BeNull("the online cover is gone and the album has no art of its own");
        (await h.GenresAsync(album.Id)).Should().BeEmpty("MusicBrainz's genres went with the match");
        (album.MatchState, album.MatchLocked).Should().Be((MatchState.Local, true));

        // Not looked up again by the worker …
        var seen = h.Web.Seen.Count;
        h.Library.Time.Offset += TimeSpan.FromDays(120);
        await h.RunUntilIdleAsync();
        h.Web.Seen.Count.Should().Be(seen);

        // … until refreshed: unlocked and matched again.
        (await h.Matcher.RefreshItemAsync(artist.Id, CancellationToken.None)).Succeeded.Should().BeTrue();
        artist = await h.Library.ItemAsync(artist.Id);
        (artist.MatchState, artist.MatchLocked, artist.MusicBrainzMatchId).Should().Be((MatchState.Matched, false, ArtistId));
        artist.Overview.Should().NotBeNull();

        // Lock and unlock work for music as for video; an unlocked album is matched again by the worker.
        (await h.Admin.SetLockedAsync(album.Id, false, CancellationToken.None)).Succeeded.Should().BeTrue();
        await h.RunUntilIdleAsync();
        album = await h.Library.ItemAsync(album.Id);
        (album.MatchState, album.MusicBrainzMatchId).Should().Be((MatchState.Matched, GroupId));
        album.PosterKey.Should().Be(ArtworkKeys.Compute(OnlineCover));
    }

    [Fact]
    public void Genre_names_are_title_cased_and_search_phrases_are_escaped()
    {
        MusicMatcher.GenreName("rock and roll").Should().Be("Rock and Roll");
        MusicMatcher.GenreName("hip hop").Should().Be("Hip Hop");
        MusicSources.Phrase("AC/DC \"Live\" \\o/").Should().Be("\"AC/DC \\\"Live\\\" \\\\o/\"");
        MusicSources.Words("  OK Computer! (1997) ").Should().Be(@"+OK +Computer\! +\(1997\)");
        MusicMatcher.ParseMbid($"https://musicbrainz.org/release-group/{GroupId}/").Should().Be(GroupId);
        MusicMatcher.ParseMbid(ArtistId.ToUpperInvariant()).Should().Be(ArtistId);
        MusicMatcher.ParseMbid("https://evil.example/artist/x").Should().BeNull();
        MusicSources.WikipediaLanguage("de-DE").Should().Be("de");
        MusicSources.WikipediaLanguage("x").Should().Be("en");
        MusicSources.IsCoverArtHost(new Uri("https://ia601506.us.archive.org/9/items/x/y.jpg")).Should().BeTrue();
        MusicSources.IsCoverArtHost(new Uri("https://archive.org.evil.example/y.jpg")).Should().BeFalse();
        MusicSources.IsCommonsImage(new Uri("https://upload.wikimedia.org/wikipedia/commons/a/a1/X.jpg")).Should().BeTrue();
        MusicSources.IsCommonsImage(new Uri("https://upload.wikimedia.org/wikipedia/en/a/a1/X.jpg")).Should().BeFalse("only Commons media");
        MusicSources.IsFanartImage(new Uri("http://assets.fanart.tv/fanart/x.jpg")).Should().BeFalse("https only");
        MusicSources.IsAudioDbImage(new Uri("https://r2.theaudiodb.com/images/media/artist/thumb/x.jpg")).Should().BeTrue();
        MusicSources.IsAudioDbImage(new Uri("https://www.theaudiodb.com/images/media/artist/thumb/x.jpg")).Should().BeTrue();
        MusicSources.IsAudioDbImage(new Uri("https://r2.theaudiodb.com.evil.example/images/media/x.jpg")).Should().BeFalse();
        MusicSources.IsAudioDbImage(new Uri("https://r2.theaudiodb.com/api/v1/json/123/x.jpg")).Should().BeFalse("only its media images");
        MusicSources.IsAudioDbImage(new Uri("http://r2.theaudiodb.com/images/media/artist/thumb/x.jpg")).Should().BeFalse("https only");
    }

    /******************************************************************
     *  Helpers
     ******************************************************************/

    private static FakeMedia Track(string title, int number, bool tagged)
        => new()
        {
            Duration = 200,
            Tags = new MusicTrackTags
            {
                Title = title, Track = number, Album = "First Light", Artists = ["Test Band"], AlbumArtists = ["Test Band"], Year = 2019,
                MusicBrainzReleaseGroupId = tagged ? GroupId : null,
                MusicBrainzArtistIds = tagged ? [ArtistId] : [], MusicBrainzAlbumArtistIds = tagged ? [ArtistId] : [],
            },
        };

    private static string ReleaseGroupSearch(params (string Id, string Title, string Date, string Artist)[] hits)
        => "{\"release-groups\":[" + string.Join(",", hits.Select(h =>
               """{"id":"@ID","title":"@TITLE","primary-type":"Album","first-release-date":"@DATE","artist-credit":[{"name":"@ARTIST","artist":{"id":"@ARTISTID","name":"@ARTIST"}}]}"""
                   .Replace("@ID", h.Id).Replace("@TITLE", h.Title).Replace("@DATE", h.Date).Replace("@ARTISTID", ArtistId).Replace("@ARTIST", h.Artist))) + "]}";

    /// <summary> One request the fake network saw. </summary>
    internal sealed record SeenMusicRequest(string Url, string Host, string? UserAgent, string? Cookie, string? TraceParent, string? ApiKey, string? ClientKey,
                                            string? AudioDbKey = null);

    /// <summary> The fake network: JSON by URL prefix, images and redirects by exact URL, injected statuses. </summary>
    internal sealed class FakeMusicWeb : HttpMessageHandler
    {
        public ConcurrentDictionary<string, string> Json { get; } = new(StringComparer.Ordinal);
        public ConcurrentDictionary<string, byte[]> Images { get; } = new(StringComparer.Ordinal);
        public ConcurrentDictionary<string, string> Redirects { get; } = new(StringComparer.Ordinal);
        public ConcurrentDictionary<string, (HttpStatusCode Status, TimeSpan RetryAfter)> Statuses { get; } = new(StringComparer.Ordinal);
        public ConcurrentQueue<SeenMusicRequest> Seen { get; } = new();

        /// <summary> A tagged band with one album: MusicBrainz, Cover Art Archive (two redirects), Wikidata, Wikipedia and Commons. </summary>
        public void TaggedBand(string commonsLicense = "CC0", bool attributionRequired = false)
        {
            Json[$"https://musicbrainz.org/ws/2/release-group/{GroupId}"] = Fill("""
                {"id":"@GROUP","title":"First Light","primary-type":"Album","first-release-date":"2019-03-01",
                 "genres":[{"name":"art rock","count":3},{"name":"alternative rock","count":5},{"name":"rock and roll","count":2},{"name":"noise","count":1}],
                 "artist-credit":[{"name":"Test Band","joinphrase":"","artist":{"id":"@ARTIST","name":"Test Band"}}]}
                """);
            Json[$"https://musicbrainz.org/ws/2/artist/{ArtistId}"] = Fill("""
                {"id":"@ARTIST","name":"Test Band","sort-name":"Band, Test","type":"Group",
                 "genres":[{"name":"shoegaze","count":4},{"name":"dream pop","count":2}],
                 "relations":[{"type":"official homepage","url":{"resource":"https://example.com/"}},
                              {"type":"wikidata","url":{"resource":"https://www.wikidata.org/wiki/@QID"}}]}
                """);
            Redirects[$"https://coverartarchive.org/release-group/{GroupId}/front-1200"] = "https://archive.org/download/mbid-x/mbid-x-1_thumb1200.jpg";
            Redirects["https://archive.org/download/mbid-x/mbid-x-1_thumb1200.jpg"] = "https://ia800100.us.archive.org/1/items/mbid-x/mbid-x-1_thumb1200.jpg";
            Images["https://ia800100.us.archive.org/1/items/mbid-x/mbid-x-1_thumb1200.jpg"] = OnlineCover;
            Json["https://www.wikidata.org/w/api.php?action=wbgetentities"] = Fill("""
                {"entities":{"@QID":{"sitelinks":{"enwiki":{"site":"enwiki","title":"Test Band"}}}}}
                """);
            Json["https://www.wikidata.org/w/api.php?action=wbgetclaims"] = """
                {"claims":{"P18":[{"mainsnak":{"datavalue":{"value":"Test Band live.jpg","type":"string"}}}]}}
                """;
            Json["https://en.wikipedia.org/api/rest_v1/page/summary/Test_Band"] = """
                {"type":"standard","title":"Test Band","extract":"Test Band are a  synthetic band ; they tour .",
                 "content_urls":{"desktop":{"page":"https://en.wikipedia.org/wiki/Test_Band"}}}
                """;
            Json["https://commons.wikimedia.org/w/api.php?action=query"] = """
                {"query":{"pages":{"-1":{"imageinfo":[{
                  "thumburl":"https://upload.wikimedia.org/wikipedia/commons/thumb/a/a1/Test_Band_live.jpg/1200px-Test_Band_live.jpg?utm_source=commons",
                  "thumbwidth":1200,"thumbheight":1050,"width":2400,"height":2100,"sha1":"abc",
                  "descriptionurl":"https://commons.wikimedia.org/wiki/File:Test_Band_live.jpg",
                  "extmetadata":{"LicenseShortName":{"value":"@LICENSE"},"Artist":{"value":"<a href=\"https://example.com\">A. Photographer</a>"},
                                 "AttributionRequired":{"value":"@ATTRIBUTION"}}}]}}}}
                """.Replace("@LICENSE", commonsLicense).Replace("@ATTRIBUTION", attributionRequired ? "true" : "false");
            Images["https://upload.wikimedia.org/wikipedia/commons/thumb/a/a1/Test_Band_live.jpg/1200px-Test_Band_live.jpg"] = CommonsPhoto;
        }

        private static string Fill(string json) => json.Replace("@GROUP", GroupId).Replace("@ARTIST", ArtistId).Replace("@QID", Qid);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!.AbsoluteUri;
            string? Header(string name) => request.Headers.TryGetValues(name, out var values) ? string.Join(",", values) : null;
            // As sent on the wire: the product and its comment separated by a space.
            var userAgent = request.Headers.UserAgent.Count == 0 ? null : request.Headers.UserAgent.ToString();
            Seen.Enqueue(new SeenMusicRequest(url, request.RequestUri.Host, userAgent, Header("Cookie"), Header("traceparent"),
                                              Header("api-key"), Header("client-key"), Header("X-API-KEY")));

            if (Statuses.FirstOrDefault(s => url.StartsWith(s.Key, StringComparison.Ordinal)) is { Key: not null } failure)
            {
                var response = new HttpResponseMessage(failure.Value.Status) { Content = new StringContent("{}") };
                response.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(failure.Value.RetryAfter);
                return Task.FromResult(response);
            }
            if (Redirects.TryGetValue(url, out var location))
            {
                var redirect = new HttpResponseMessage(HttpStatusCode.TemporaryRedirect) { Content = new StringContent("") };
                redirect.Headers.Location = new Uri(location);
                return Task.FromResult(redirect);
            }
            if (Images.TryGetValue(url, out var bytes))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) { Headers = { ContentType = new("image/jpeg") } } });
            var json = Json.Where(j => url.StartsWith(j.Key, StringComparison.Ordinal)).OrderByDescending(j => j.Key.Length).Select(j => j.Value).FirstOrDefault();
            return Task.FromResult(json != null
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") }
                : new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("{}") });
        }
    }

    /// <summary> Integration settings with a settable fanart.tv personal key. </summary>
    internal sealed class MusicIntegrations : ICatalogIntegrations
    {
        public TmdbIntegration Tmdb { get; set; } = new();
        public ArrIntegration Radarr { get; set; } = new();
        public ArrIntegration Sonarr { get; set; } = new();
        public FanartTvIntegration FanartTv { get; set; } = new();
        public TheAudioDbIntegration TheAudioDb { get; set; } = new();
    }

    /// <summary> The library pipeline plus the Catalog area with the fake network. </summary>
    private sealed class MusicHarness : IDisposable
    {
        public MusicHarness()
        {
            Library = new LibraryHarness(configure: services =>
            {
                services.TryAddSingleton<MediaServerPaths>();
                services.AddMediaCatalog();
                services.TryAddSingleton<CatalogAdminService>();
                services.Replace(ServiceDescriptor.Singleton<IHttpClientFactory>(new HandlerFactory(Web)));
                services.Replace(ServiceDescriptor.Singleton<ICatalogIntegrations>(Integrations));
            });
            var web = Services.GetRequiredService<MusicWeb>();
            web.PacingForTests = TimeSpan.FromMilliseconds(50);
            web.SendForTests   = true;   // to the fake network only (the IHttpClientFactory above)
        }

        public LibraryHarness Library { get; }

        public FakeMusicWeb Web { get; } = new();

        public MusicIntegrations Integrations { get; } = new();

        public IServiceProvider Services => Library.Services;

        public MusicMatcher Matcher => Services.GetRequiredService<MusicMatcher>();

        public MusicSources Sources => Services.GetRequiredService<MusicSources>();

        public MusicCoverService Covers => Services.GetRequiredService<MusicCoverService>();

        public CatalogAdminService Admin => Services.GetRequiredService<CatalogAdminService>();

        public DateTime Now => Library.Time.GetUtcNow().UtcDateTime;

        public async Task RunUntilIdleAsync(int maxPasses = 20)
        {
            for (var i = 0; i < maxPasses; i++)
            {
                var result = await Matcher.RunPassAsync(CancellationToken.None);
                if (result.Stop != MusicPassStop.Continue) return;
            }
            throw new InvalidOperationException("The music matcher did not go idle.");
        }

        public void SaveSettings(Action<MediaServerSettings> change)
        {
            var store = Services.GetRequiredService<MediaServerSettingsStore>();
            var settings = store.Current.Clone();
            change(settings);
            store.Save(settings);
        }

        public async Task<List<string>> GenresAsync(int itemId)
        {
            await using var db = Library.Db();
            return await (from link in db.ItemGenres join genre in db.Genres on link.GenreId equals genre.Id
                          where link.CatalogItemId == itemId orderby link.GenreId select genre.Name).ToListAsync();
        }

        public void Dispose() => Library.Dispose();
    }
}
