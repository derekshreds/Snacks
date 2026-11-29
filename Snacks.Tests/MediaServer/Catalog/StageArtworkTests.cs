using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using SkiaSharp;
using Snacks.MediaServer.Catalog.Artwork;
using Snacks.MediaServer.Catalog.Providers;
using Snacks.MediaServer.Catalog.Providers.Fixtures;
using Snacks.MediaServer.Catalog.Providers.Tmdb;
using Snacks.MediaServer.Data;
using Snacks.MediaServer.Library.Cataloging;
using Xunit;

namespace Snacks.Tests.MediaServer.Catalog;

/// <summary>
///     Stage artwork and decision facts on the catalog side: the artwork facts stored beside the keys
///     (<see cref="ArtworkMeta"/>: original sizes, logo tone), textless backdrops (<see cref="ArtworkBackdrops"/>), the tone
///     measured once at ingest (and once more for logos stored before tones existed), TMDB / demo-fixture mapping of
///     textless backdrops, vote counts and last air dates, the matcher writing all of them, and garbage collection keeping
///     every referenced textless backdrop. Every name is synthetic.
///     Joins <c>[Collection("EnvConfigOverrides")]</c>: the matcher case uses <see cref="MatchingHarness"/> (it sets
///     <c>SNACKS_WORK_DIR</c>).
/// </summary>
[Collection("EnvConfigOverrides")]
public sealed class StageArtworkTests
{
    private static string Key(string seed) => Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(seed)));

    /******************************************************************
     *  Stored facts
     ******************************************************************/

    [Fact]
    public void Artwork_meta_round_trips_and_tolerates_anything_malformed()
    {
        var meta = new ArtworkMeta { Poster = new ArtworkSize(780, 1170), Logo = new ArtworkSize(499, 180), LogoTone = ArtworkTone.Dark };
        var json = meta.ToJson();
        json.Should().Be("""{"poster":[780,1170],"logo":[499,180],"logoTone":"dark"}""");
        ArtworkMeta.Parse(json).Should().Be(meta);
        ArtworkMeta.Empty.ToJson().Should().BeNull("nothing known is stored as null");

        foreach (var bad in new[] { null, "", "{", "[]", """{"poster":[1]}""", """{"poster":[0,10]}""", """{"logoTone":"grey"}""", """{"poster":"x"}""" })
        {
            var parsed = ArtworkMeta.Parse(bad);
            parsed.Poster.Should().BeNull(bad);
            parsed.LogoTone.Should().BeNull(bad);
        }
        (ArtworkMeta.Parse(json) with { Logo = null, LogoTone = null }).ToJson().Should().Be("""{"poster":[780,1170]}""");
    }

    [Fact]
    public void Textless_backdrops_keep_valid_distinct_keys_and_at_most_four()
    {
        var keys = Enumerable.Range(0, 6).Select(i => Key("backdrop-" + i)).ToList();
        var json = ArtworkBackdrops.ToJson(keys.Select((k, i) => new ArtworkBackdrop(k, 1920 + i, 1080)).Prepend(new ArtworkBackdrop(keys[0], 1, 1)));
        var parsed = ArtworkBackdrops.Parse(json);
        parsed.Select(b => b.Key).Should().Equal(keys.Take(4), "distinct, best first, four at most");
        parsed[0].Should().Be(new ArtworkBackdrop(keys[0], 1, 1), "the first of duplicates wins");
        ArtworkBackdrops.ToJson([]).Should().BeNull();
        ArtworkBackdrops.Parse("""[{"key":"not-a-key","w":1,"h":1},{"key":"%s"}]""".Replace("%s", keys[5])).Select(b => b.Key).Should().Equal(keys[5]);
        ArtworkBackdrops.Parse("{bad").Should().BeEmpty();
        ArtworkBackdrops.Keys(json).Should().Equal(keys.Take(4));
    }

    /******************************************************************
     *  Tone
     ******************************************************************/

    [Fact]
    public void Logo_tone_is_the_alpha_weighted_lightness_of_the_ink()
    {
        ArtworkToneMeter.Measure(TestImages.Decode(TestImages.Logo(400, 120, SKColors.White))).Should().Be(ArtworkTone.Light);
        ArtworkToneMeter.Measure(TestImages.Decode(TestImages.Logo(400, 120, new SKColor(20, 20, 30)))).Should().Be(ArtworkTone.Dark);
        ArtworkToneMeter.Measure(TestImages.Decode(TestImages.Logo(400, 120, new SKColor(229, 9, 20)))).Should().Be(ArtworkTone.Dark, "a deep red reads as dark ink (L* ≈ 48)");
        ArtworkToneMeter.Measure(TestImages.Decode(TestImages.Logo(400, 120, new SKColor(255, 210, 60)))).Should().Be(ArtworkTone.Light, "a gold logo is light ink");

        // Pure core: transparent pixels never count; a faint half-transparent white still reads light; too little ink → none.
        byte[] Pixels(params (byte R, byte G, byte B, byte A)[] pixels) => pixels.SelectMany(p => new[] { p.R, p.G, p.B, p.A }).ToArray();
        var ink = Enumerable.Repeat(((byte)250, (byte)250, (byte)250, (byte)128), 40).Concat(Enumerable.Repeat(((byte)0, (byte)0, (byte)0, (byte)0), 400)).ToArray();
        ArtworkToneMeter.Measure(Pixels(ink), premultiplied: false).Should().Be(ArtworkTone.Light);
        ArtworkToneMeter.Measure(Pixels(Enumerable.Repeat(((byte)255, (byte)255, (byte)255, (byte)255), 10).ToArray()), premultiplied: false).Should().BeNull();
        // Premultiplied channels are un-premultiplied first: (64,64,64,128) premultiplied is mid-grey-ish (128) ink, not black.
        ArtworkToneMeter.Measure(Pixels(Enumerable.Repeat(((byte)100, (byte)100, (byte)100, (byte)128), 40).ToArray()), premultiplied: true)
            .Should().Be(ArtworkTone.Light, "100/128 un-premultiplied is ≈ 199 (L* ≈ 80)");
        ArtworkToneMeter.Name(ArtworkTone.Light).Should().Be("light");
        ArtworkToneMeter.Parse("dark").Should().Be(ArtworkTone.Dark);
    }

    [Fact]
    public async Task Ingest_measures_a_logo_tone_once_and_an_old_info_is_measured_again_when_touched()
    {
        using var harness = new ArtworkStoreHarness();
        var logo   = await harness.Store.IngestFromBytesAsync(TestImages.Logo(400, 120, SKColors.White), CancellationToken.None);
        var poster = await harness.Store.IngestFromBytesAsync(TestImages.Solid(300, 450, SKColors.Black), CancellationToken.None);
        logo.Tone.Should().Be(ArtworkTone.Light);
        poster.Tone.Should().BeNull("opaque images have no tone");
        harness.Store.GetInfo(logo.Key)!.Version.Should().Be(ArtworkInfo.CurrentVersion);

        // Info files written before tones existed (no version, no tone): a logo is analyzed once more from the stored
        // original on its next touch (no download), an opaque image is left alone.
        foreach (var key in new[] { logo.Key, poster.Key })
        {
            var path = harness.OriginalPath(key) + ".json";
            var old = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(await File.ReadAllTextAsync(path))!;
            old.Remove("tone");
            old.Remove("version");
            await File.WriteAllTextAsync(path, JsonSerializer.Serialize(old));
        }
        var restarted = harness.NewStore();
        restarted.GetInfo(logo.Key)!.Tone.Should().BeNull("reads never decode");
        (await restarted.TouchAsync(logo.Key, CancellationToken.None))!.Tone.Should().Be(ArtworkTone.Light);
        restarted.GetInfo(logo.Key)!.Version.Should().Be(ArtworkInfo.CurrentVersion);
        harness.NewStore().GetInfo(logo.Key)!.Tone.Should().Be(ArtworkTone.Light, "the measured tone is written back");
        (await restarted.TouchAsync(poster.Key, CancellationToken.None))!.Version.Should().Be(0, "an opaque image is not analyzed again");
        (await harness.NewStore().FindSourceAsync("never-recorded", CancellationToken.None)).Should().BeNull();
    }

    /// <summary>
    ///     A TMDB image's source record names the size it is fetched
    ///     at, so a record made at another size (stills at <c>w780</c>, as an older build fetched them) does not satisfy a request at the size
    ///     asked for now (<c>original</c>), and the next match downloads it again; a record of the same size is reused.
    /// </summary>
    [Fact]
    public async Task A_tmdb_source_record_of_another_size_is_not_reused()
    {
        using var harness = new ArtworkStoreHarness();
        var still = TmdbImages.Ref("/syntheticStill1.jpg", MetadataImageKind.Still)!;
        var source = Snacks.MediaServer.Catalog.Matching.ArtworkSourceMemo.SourceOf("tmdb", still)!;
        source.Should().Be("v1|tmdb|tmdb|Still|original|/syntheticStill1.jpg");
        Snacks.MediaServer.Catalog.Matching.ArtworkSourceMemo.SourceOf("tmdb", TmdbImages.Ref("/syntheticPoster1.jpg", MetadataImageKind.Poster)!)
            .Should().Be("v1|tmdb|tmdb|Poster|w780|/syntheticPoster1.jpg");

        // The record a still ingested at w780 left (an older record name had no size).
        var old = await harness.Store.IngestFromBytesAsync(TestImages.Solid(780, 439, SKColors.Gray), CancellationToken.None);
        await harness.Store.RememberSourceAsync("v1|tmdb|tmdb|Still|/syntheticStill1.jpg", old.Key, CancellationToken.None);
        (await harness.NewStore().FindSourceAsync(source, CancellationToken.None)).Should().BeNull("a w780 record does not stand for an original");

        var fresh = await harness.Store.IngestFromBytesAsync(TestImages.Solid(3840, 2160, SKColors.Gray), CancellationToken.None);
        await harness.Store.RememberSourceAsync(source, fresh.Key, CancellationToken.None);
        (await harness.NewStore().FindSourceAsync(source, CancellationToken.None))!.Key.Should().Be(fresh.Key, "the same size is reused");
    }

    /******************************************************************
     *  Providers
     ******************************************************************/

    [Fact]
    public void Tmdb_lists_the_best_four_textless_backdrops_its_votes_and_last_air_date()
    {
        TmdbImageWire Image(string path, string? language, double vote, int width = 3840)
            => new() { FilePath = path, Language = language, VoteAverage = vote, VoteCount = 10, Width = width, Height = width * 9 / 16 };
        var images = new TmdbImagesWire
        {
            Backdrops =
            [
                Image("/en-best.jpg", "en", 9.9), Image("/t3.jpg", null, 5.3), Image("/t1.jpg", null, 5.6), Image("/t5.jpg", null, 4.0),
                Image("/t2.jpg", null, 5.5), Image("/t4.jpg", null, 5.1), Image("/t1.jpg", null, 5.6), Image("/bad.svg", null, 9.0),
            ],
            Logos = [new TmdbImageWire { FilePath = "/logo.png", Language = "en", VoteAverage = 5, VoteCount = 1, Width = 500, Height = 200 }],
        };
        var artwork = TmdbMapper.Artwork(null, "/fallback.jpg", images, "en-US");
        artwork.Backdrops.Select(b => b.Path).Should().Equal("/t1.jpg", "/t2.jpg", "/t3.jpg", "/t4.jpg");
        artwork.Backdrop!.Path.Should().Be("/t1.jpg", "the main backdrop is still the best textless one");
        artwork.Backdrops[0].Width.Should().Be(3840);

        var none = TmdbMapper.Artwork(null, "/fallback.jpg", new TmdbImagesWire { Backdrops = [Image("/en.jpg", "en", 9)] }, "en-US");
        none.Backdrops.Should().BeEmpty("a titled backdrop is never listed as textless");
        none.Backdrop!.Path.Should().Be("/fallback.jpg");

        var show = TmdbMapper.Show(new TmdbShowWire { Id = 7, Name = "Synthetic Tide", Status = "Ended", LastAirDate = "2022-05-01", VoteAverage = 8.04, VoteCount = 321 }, "en-US");
        (show.LastAirDate, show.CommunityRating, show.CommunityRatingVotes).Should().Be((new DateOnly(2022, 5, 1), 8.0, 321));
        var unrated = TmdbMapper.Movie(new TmdbMovieWire { Id = 8, Title = "Synthetic Calm", VoteAverage = 7, VoteCount = 0 }, "en-US");
        (unrated.CommunityRating, unrated.CommunityRatingVotes).Should().Be(((double?)null, (int?)null), "no votes, no rating and no count");
        TmdbImages.SizeFor(MetadataImageKind.Still).Should().Be("original", "stills at their full size (TMDB stops at w300 below it)");
    }

    [Fact]
    public async Task Demo_fixtures_carry_ratings_last_air_dates_and_textless_backdrops()
    {
        var root = Directory.CreateTempSubdirectory("snacks-fixtures-").FullName;
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "fixtures"));
            Directory.CreateDirectory(Path.Combine(root, "artwork"));
            foreach (var name in new[] { "b1.jpg", "b2.jpg", "b3.jpg", "b4.jpg", "b5.jpg" })
                await File.WriteAllBytesAsync(Path.Combine(root, "artwork", name), TestImages.Solid(64, 36, SKColors.Teal));
            await File.WriteAllTextAsync(Path.Combine(root, "fixtures", "movies.json"), """
                [{"tmdbId": 501, "type": "movie", "title": "Synthetic Harbor", "year": 2020, "voteAverage": 7.46, "voteCount": 900,
                  "backdropFile": "artwork/b1.jpg", "textlessBackdropFiles": ["artwork/b2.jpg", "artwork/b1.jpg", "artwork/missing.jpg", "artwork/b3.jpg", "artwork/b4.jpg", "artwork/b5.jpg"]},
                 {"tmdbId": 502, "type": "movie", "title": "Synthetic Reef", "year": 2021, "voteAverage": 6.0, "voteCount": 0},
                 {"tmdbId": 503, "type": "movie", "title": "Synthetic Dune", "year": 2022, "voteAverage": 11},
                 {"tmdbId": 504, "type": "movie", "title": "Synthetic Gale", "year": 2022, "textlessBackdropFiles": ["artwork/b5.jpg"]}]
                """);
            await File.WriteAllTextAsync(Path.Combine(root, "fixtures", "tv.json"), """
                [{"tmdbId": 601, "type": "tv", "title": "Synthetic Tides", "year": 2016, "status": "Ended", "lastAirDate": "2022-03-04",
                  "voteAverage": 8.2, "seasonNumber": 1, "episodeNumber": 1}]
                """);
            var provider = FixtureMetadataProvider.Load(root);
            var harbor = (await provider.GetMovieAsync(501, null, CancellationToken.None))!;
            (harbor.CommunityRating, harbor.CommunityRatingVotes).Should().Be((7.5, 900));
            harbor.Artwork.Backdrops.Select(b => Path.GetFileName(b.Path)).Should().Equal("b2.jpg", "b1.jpg", "b3.jpg", "b4.jpg");
            harbor.Artwork.Backdrop!.Path.Should().EndWith("b1.jpg", "the declared backdrop stays the main one");
            var reef = (await provider.GetMovieAsync(502, null, CancellationToken.None))!;
            (reef.CommunityRating, reef.CommunityRatingVotes).Should().Be(((double?)null, (int?)null), "zero votes is no rating");
            (await provider.GetMovieAsync(503, null, CancellationToken.None))!.CommunityRating.Should().BeNull("outside 0–10");
            (await provider.GetMovieAsync(504, null, CancellationToken.None))!.Artwork.Backdrop!.Path.Should().EndWith("b5.jpg",
                "without a declared backdrop the first textless one is the backdrop");
            var tides = (await provider.GetShowAsync(601, null, CancellationToken.None))!;
            (tides.LastAirDate, tides.CommunityRating, tides.CommunityRatingVotes).Should().Be((new DateOnly(2022, 3, 4), 8.2, (int?)null));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    /******************************************************************
     *  Matcher writes and garbage collection
     ******************************************************************/

    [Fact]
    public async Task Matching_writes_sizes_tone_textless_backdrops_votes_and_end_date_and_collection_keeps_the_backdrops()
    {
        using var h = new MatchingHarness();
        var movie = h.Provider.AddMovie(93001, "Synthetic Quay", 2019);
        h.Provider.Movies[93001] = movie with
        {
            CommunityRatingVotes = 4321,
            Artwork = movie.Artwork with
            {
                Backdrops =
                [
                    movie.Artwork.Backdrop!,
                    FakeMetadataProvider.Image("/m93001-textless-2.jpg", MetadataImageKind.Backdrop),
                    FakeMetadataProvider.Image("/m93001-textless-3.jpg", MetadataImageKind.Backdrop),
                ],
            },
        };
        var show = h.Provider.AddShow(93101, "Synthetic Breakwater", 2015, seasons: 1, episodesPerSeason: 2, status: "Ended", inProduction: false);
        h.Provider.Shows[93101] = show with { LastAirDate = new DateOnly(2021, 11, 30), CommunityRatingVotes = 77 };

        var library = await h.Library.CreateLibraryAsync(LibraryKind.Video);
        h.Library.Write("Movies/Synthetic Quay (2019)/Synthetic Quay (2019).mkv");
        h.Library.Write("TV/Synthetic Breakwater (2015)/Season 01/Synthetic Breakwater - S01E01.mkv");
        h.Library.Write("TV/Synthetic Breakwater (2015)/Season 01/Synthetic Breakwater - S01E02.mkv");
        await h.Library.ScanAndProbeAsync(library);
        await h.RunUntilIdleAsync();

        var quay = await h.RootAsync(CatalogItemType.Movie, "Synthetic Quay");
        var meta = ArtworkMeta.Parse(quay.ArtworkMetaJson);
        meta.Poster.Should().Be(new ArtworkSize(300, 450), "the fake provider's poster");
        meta.Backdrop.Should().Be(new ArtworkSize(640, 360));
        meta.Logo.Should().Be(new ArtworkSize(400, 120));
        meta.LogoTone.Should().NotBeNull("logos get a tone at ingest");
        var backdrops = ArtworkBackdrops.Parse(quay.BackdropsJson);
        backdrops.Should().HaveCount(3);
        backdrops[0].Key.Should().Be(quay.BackdropKey, "the main backdrop is reused, not fetched twice");
        backdrops.Should().OnlyContain(b => b.Width == 640 && b.Height == 360);
        h.Provider.CallsTo("image:/m93001-backdrop.jpg").Should().Be(1);
        quay.CommunityRatingVotes.Should().Be(4321);

        var breakwater = await h.RootAsync(CatalogItemType.Show, "Synthetic Breakwater");
        (breakwater.LastAirDate, breakwater.CommunityRatingVotes, breakwater.Status).Should().Be((new DateOnly(2021, 11, 30), 77, "Ended"));
        breakwater.BackdropsJson.Should().BeNull("the provider lists no textless backdrop");
        var episodes = await h.ChildrenAsync(breakwater.Id);
        foreach (var episode in episodes.Where(e => e.Type == CatalogItemType.Episode))
            ArtworkMeta.Parse(episode.ArtworkMetaJson).Thumb.Should().Be(new ArtworkSize(300, 450), "stills record their size");
        foreach (var season in episodes.Where(e => e.Type == CatalogItemType.Season))
            ArtworkMeta.Parse(season.ArtworkMetaJson).Poster.Should().Be(new ArtworkSize(300, 450));

        await using (var db = h.Library.Db())
        {
            var referenced = await ArtworkReferences.LoadAsync(db, CancellationToken.None);
            referenced.Should().Contain(backdrops.Select(b => b.Key), "textless backdrops are artwork references");
        }

        // A refresh that lists none clears them; one whose images all fail keeps what is stored.
        h.Provider.Movies[93001] = h.Provider.Movies[93001] with { Artwork = h.Provider.Movies[93001].Artwork with { Backdrops = [] } };
        (await h.Matcher.RefreshItemAsync(quay.Id, CancellationToken.None)).Succeeded.Should().BeTrue();
        await h.RunUntilIdleAsync();
        (await h.RootAsync(CatalogItemType.Movie, "Synthetic Quay")).BackdropsJson.Should().BeNull();
    }
}
