using System.Security.Cryptography;
using System.Text;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Snacks.MediaServer.Data;
using Snacks.MediaServer.Library;
using Snacks.MediaServer.Library.Classification;
using Snacks.MediaServer.Library.Identity;
using Xunit;

namespace Snacks.Tests.MediaServer.MediaLibrary;

/// <summary>
///     Identity keys (exact formats, stability, re-keying) and the network-free identity
///     pre-resolution seam (file-name hints, bound-sibling adapter, ordered composition).
/// </summary>
public sealed class IdentityTests
{
    private static readonly string[] Roots = ["/movies", "/tv"];
    private static readonly ClassificationOptions Options = new(MaxYear: 2027);

    private static string Sha1(string input)
        => Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(input))).ToLowerInvariant();

    /******************************************************************
     *  Exact key formats (persisted: changing them needs a re-key)
     ******************************************************************/

    [Fact]
    public void Key_formats_match_the_design_and_hash_documented_inputs()
    {
        IdentityKeys.MovieTmdb(603).Should().Be("movie:tmdb:603");
        IdentityKeys.MovieTmdb(603, 2).Should().Be("movie:tmdb:603:part:2");
        IdentityKeys.MovieLocal("The Matrix", 1999).Should().Be("movie:local:" + Sha1("the matrix|1999"));
        IdentityKeys.MovieLocal("The Matrix", null).Should().Be("movie:local:" + Sha1("the matrix|"));
        IdentityKeys.MovieLocal("Movie", 2010, 1).Should().Be("movie:local:" + Sha1("movie|2010") + ":part:1");
        IdentityKeys.ShowTmdb(1399).Should().Be("show:tmdb:1399");
        IdentityKeys.ShowLocal("Doctor Who", 2005).Should().Be("show:local:" + Sha1("doctor who|2005"));
        IdentityKeys.ArtistName("Artist A").Should().Be("artist:name:" + Sha1("artist a"));
        IdentityKeys.ArtistMusicBrainz("33333333-3333-3333-3333-33333333333A").Should().Be("artist:mb:33333333-3333-3333-3333-33333333333a");
        IdentityKeys.AlbumMusicBrainz("11111111-1111-1111-1111-111111111111").Should().Be("album:mb:11111111-1111-1111-1111-111111111111");
        var artistKey = IdentityKeys.ArtistName("Artist A");
        IdentityKeys.AlbumLocal(artistKey, "Album One", 2019).Should().Be("album:" + Sha1(artistKey + "|album one|2019"));
    }

    [Theory]
    [InlineData("Amélie", "Amélie")]
    [InlineData("Amélie", "AMELIE")]
    [InlineData("Mr. & Mrs. Smith", "mr and mrs smith")]
    [InlineData("Dune: Part Two", "Dune - Part Two")]
    [InlineData("  The Matrix ", "the.matrix")]
    public void Local_keys_are_stable_across_case_unicode_and_punctuation(string first, string second)
    {
        IdentityKeys.MovieLocal(second, 2001).Should().Be(IdentityKeys.MovieLocal(first, 2001));
        IdentityKeys.ShowLocal(second, null).Should().Be(IdentityKeys.ShowLocal(first, null));
        IdentityKeys.ArtistName(second).Should().Be(IdentityKeys.ArtistName(first));
    }

    [Fact]
    public void Same_title_and_year_give_the_same_key_and_different_years_do_not()
    {
        IdentityKeys.MovieLocal("Dune", 2021).Should().Be(IdentityKeys.MovieLocal("Dune", 2021));
        IdentityKeys.MovieLocal("Dune", 2021).Should().NotBe(IdentityKeys.MovieLocal("Dune", 1984));
        IdentityKeys.MovieLocal("Dune", 2021).Should().NotBe(IdentityKeys.MovieLocal("Dune", null));
        IdentityKeys.ShowLocal("Dune", 2021).Should().NotBe(IdentityKeys.MovieLocal("Dune", 2021));
    }

    [Theory]
    [InlineData("Various Artists")]
    [InlineData("VA")]
    [InlineData("V.A.")]
    [InlineData("various artists")]
    [InlineData("Various")]
    public void Every_various_artists_spelling_maps_to_one_key(string name)
    {
        IdentityKeys.ArtistName(name).Should().Be(IdentityKeys.VariousArtists);
        IdentityKeys.Artist(name, "33333333-3333-3333-3333-333333333333").Should().Be(IdentityKeys.VariousArtists);
        IdentityKeys.IsVariousArtists(name).Should().BeTrue();
    }

    [Fact]
    public void The_musicbrainz_various_artists_id_maps_to_the_name_key()
    {
        IdentityKeys.ArtistMusicBrainz(IdentityKeys.VariousArtistsMusicBrainzId).Should().Be(IdentityKeys.VariousArtists);
        IdentityKeys.Artist("Some Label Sampler", IdentityKeys.VariousArtistsMusicBrainzId).Should().Be(IdentityKeys.VariousArtists);
    }

    [Theory]
    [InlineData("33333333-3333-3333-3333-333333333333", "33333333-3333-3333-3333-333333333333")]
    [InlineData(" ABCDEF01-2345-6789-ABCD-EF0123456789 ", "abcdef01-2345-6789-abcd-ef0123456789")]
    [InlineData("not-an-id", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void MusicBrainz_ids_are_validated_and_lower_cased(string? value, string? expected)
        => IdentityKeys.NormalizeMusicBrainzId(value).Should().Be(expected);

    [Fact]
    public void Artist_key_prefers_a_valid_musicbrainz_id()
    {
        IdentityKeys.Artist("Artist", "33333333-3333-3333-3333-333333333333").Should().Be("artist:mb:33333333-3333-3333-3333-333333333333");
        IdentityKeys.Artist("Artist", "garbage").Should().Be(IdentityKeys.ArtistName("Artist"));
        IdentityKeys.Artist("Artist", null).Should().Be(IdentityKeys.ArtistName("Artist"));
    }

    [Theory]
    [InlineData("movie:tmdb:603", "Movie", "Tmdb", "603", null)]
    [InlineData("movie:tmdb:603:part:2", "Movie", "Tmdb", "603", 2)]
    [InlineData("show:local:abc", "Show", "Local", "abc", null)]
    [InlineData("artist:mb:33333333-3333-3333-3333-333333333333", "Artist", "MusicBrainz", "33333333-3333-3333-3333-333333333333", null)]
    [InlineData("artist:name:abc", "Artist", "Name", "abc", null)]
    [InlineData("album:mb:x", "Album", "MusicBrainz", "x", null)]
    [InlineData("album:0123456789abcdef0123456789abcdef01234567", "Album", "Local", "0123456789abcdef0123456789abcdef01234567", null)]
    public void Keys_parse(string key, string type, string scheme, string value, int? part)
    {
        IdentityKeys.TryParse(key, out var parsed).Should().BeTrue();
        parsed.Should().Be(new ParsedIdentityKey(Enum.Parse<CatalogItemType>(type), Enum.Parse<IdentityKeyScheme>(scheme), value, part));
    }

    [Theory]
    [InlineData("")]
    [InlineData("season:1")]
    [InlineData("movie:imdb:tt1")]
    [InlineData("show:tmdb:1:part:2")]
    [InlineData("album:nothex")]
    [InlineData("movie:tmdb:")]
    public void Unknown_key_forms_do_not_parse(string key) => IdentityKeys.TryParse(key, out _).Should().BeFalse();

    [Fact]
    public void Re_keying_to_tmdb_keeps_the_part_and_the_kind()
    {
        var local = IdentityKeys.MovieLocal("Movie", 2010, 2);
        IdentityKeys.WithTmdb(local, 55).Should().Be("movie:tmdb:55:part:2");
        IdentityKeys.WithTmdb(IdentityKeys.ShowLocal("Show", null), 7).Should().Be("show:tmdb:7");
        IdentityKeys.TryParse(IdentityKeys.MovieTmdb(55), out var parsed).Should().BeTrue();
        parsed.TmdbId.Should().Be(55);
        FluentActions.Invoking(() => IdentityKeys.WithTmdb("artist:name:x", 1)).Should().Throw<ArgumentException>();
    }

    /******************************************************************
     *  Hint sources and composition
     ******************************************************************/

    private static VideoClassification Classify(string path) => VideoPathClassifier.Classify(path, Roots, Options);

    [Theory]
    [InlineData("/movies/Movie (2010) {tmdb-603}/Movie (2010).mkv", 603, null, "Exact")]
    [InlineData("/movies/Movie (2010) {imdb-tt0133093}.mkv", null, "tt0133093", "High")]
    [InlineData("/tv/Show (2005) [tmdbid-57243]/Season 1/S01E01.mkv", 57243, null, "Exact")]
    public void File_name_tags_become_hints(string path, int? tmdb, string? imdb, string confidence)
    {
        var classification = Classify(path);
        var hint = new FileNameIdentityHintSource().GetHint(classification);

        hint.Should().NotBeNull();
        hint!.TmdbId.Should().Be(tmdb);
        hint.ImdbId.Should().Be(imdb);
        hint.Confidence.Should().Be(Enum.Parse<IdentityHintConfidence>(confidence));
        hint.Kind.Should().Be(classification.Kind);
        hint.Source.Should().Be("filename");
    }

    [Fact]
    public void Untagged_names_give_no_hint()
        => new FileNameIdentityHintSource().GetHint(Classify("/movies/Movie (2010).mkv")).Should().BeNull();

    private sealed class FixedSource(int order, string name, IdentityHint? hint, Exception? failure = null) : IIdentityHintSource
    {
        public int Calls { get; private set; }

        public int Order => order;

        public string Name => name;

        public ValueTask<IdentityHint?> GetHintAsync(IdentityHintRequest request, CancellationToken cancellationToken)
        {
            Calls++;
            if (failure != null) throw failure;
            return ValueTask.FromResult(hint);
        }
    }

    private sealed class FakeSiblingLookup(BoundSibling? sibling) : IBoundSiblingLookup
    {
        public BoundSiblingQuery? LastQuery { get; private set; }

        public ValueTask<BoundSibling?> FindAsync(BoundSiblingQuery query, CancellationToken cancellationToken)
        {
            LastQuery = query;
            return ValueTask.FromResult(sibling);
        }
    }

    [Fact]
    public async Task Resolver_prefers_exact_file_name_ids_and_stops_there()
    {
        var later = new FixedSource(300, "arr", new IdentityHint(VideoItemKind.Movie, 999, null, null, IdentityHintConfidence.High, "arr"));
        var resolver = new IdentityHintResolver([later, new FileNameIdentityHintSource()]);

        var result = await resolver.ResolveAsync(new IdentityHintRequest(1, Classify("/movies/Movie (2010) {tmdb-603}.mkv")), CancellationToken.None);

        result.TmdbId.Should().Be(603);
        result.Best!.Source.Should().Be("filename");
        later.Calls.Should().Be(0);
        resolver.Sources.Select(s => s.Name).Should().Equal("filename", "arr");
    }

    [Fact]
    public async Task Resolver_takes_the_highest_confidence_tmdb_hint_and_isolates_failures()
    {
        var failing = new FixedSource(150, "broken", null, new InvalidOperationException("boom"));
        var low = new FixedSource(160, "low", new IdentityHint(VideoItemKind.Movie, 1, null, null, IdentityHintConfidence.Low, "low"));
        var imdbOnly = new FixedSource(170, "imdb", new IdentityHint(VideoItemKind.Movie, null, "tt1", null, IdentityHintConfidence.Exact, "imdb"));
        var wrongKind = new FixedSource(180, "show", new IdentityHint(VideoItemKind.Episode, 5, null, null, IdentityHintConfidence.Exact, "show"));
        var sibling = new BoundSiblingHintSource(new FakeSiblingLookup(new BoundSibling(42, 77, null, "/movies/Movie (2010)/Movie.mkv")));
        var resolver = new IdentityHintResolver([sibling, wrongKind, imdbOnly, low, failing, new FileNameIdentityHintSource()]);

        var result = await resolver.ResolveAsync(new IdentityHintRequest(1, Classify("/movies/Movie (2010)/Movie [snacks].mkv")), CancellationToken.None);

        result.TmdbId.Should().Be(77);
        result.Best!.Source.Should().Be("sibling");
        result.Best.Confidence.Should().Be(IdentityHintConfidence.High);
        result.All.Select(h => h.Source).Should().Equal("low", "imdb", "sibling");
    }

    [Fact]
    public async Task Without_any_tmdb_id_the_best_translatable_hint_is_returned()
    {
        var resolver = new IdentityHintResolver([new FileNameIdentityHintSource()]);

        var result = await resolver.ResolveAsync(new IdentityHintRequest(1, Classify("/movies/Up (2009) {imdb-tt1049413}.mkv")), CancellationToken.None);

        result.TmdbId.Should().BeNull();
        result.Best!.ImdbId.Should().Be("tt1049413");
    }

    [Fact]
    public async Task Extras_and_samples_are_never_resolved()
    {
        var source = new FixedSource(100, "any", new IdentityHint(VideoItemKind.Movie, 1, null, null, IdentityHintConfidence.Exact, "any"));
        var resolver = new IdentityHintResolver([source]);

        var result = await resolver.ResolveAsync(new IdentityHintRequest(1, Classify("/movies/Movie (2010) {tmdb-1}/Extras/Making Of.mkv")), CancellationToken.None);

        result.Should().Be(IdentityHintResult.None);
        source.Calls.Should().Be(0);
    }

    [Fact]
    public async Task Bound_sibling_query_carries_the_folder_rules_inputs()
    {
        var lookup = new FakeSiblingLookup(null);
        var source = new BoundSiblingHintSource(lookup);
        var classification = Classify("/movies/Movie (2010)/Movie (2010) - cd2.mkv");

        (await source.GetHintAsync(new IdentityHintRequest(9, classification), CancellationToken.None)).Should().BeNull();

        lookup.LastQuery.Should().Be(new BoundSiblingQuery(9, VideoItemKind.Movie, "/movies/Movie (2010)", "/movies/Movie (2010)",
                                                           classification.LocalRootKey, 2));
    }

    [Fact]
    public void A_stacked_part_hinted_by_tmdb_still_gets_its_own_root_key()
    {
        var cd1 = Classify("/movies/Movie (2010) {tmdb-55}/Movie (2010) - cd1.mkv");
        var hint = new FileNameIdentityHintSource().GetHint(cd1)!;

        cd1.RootKeyFor(hint.TmdbId).Should().Be("movie:tmdb:55:part:1");
    }

    [Fact]
    public void Library_registration_wires_the_resolver_with_the_file_name_and_bound_sibling_sources()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        // The bound-sibling lookup needs the context factory; it never opens a connection here.
        services.AddDbContextFactory<MediaServerDbContext>(options => options.UseSqlite("Data Source=unused-registration-test.db"));
        services.AddMediaLibrary();
        services.AddMediaLibrary(); // idempotent

        using var provider = services.BuildServiceProvider();
        provider.GetServices<IIdentityHintSource>().Select(s => s.GetType())
                .Should().BeEquivalentTo([typeof(FileNameIdentityHintSource), typeof(BoundSiblingHintSource)]);
        provider.GetRequiredService<IdentityHintResolver>().Sources.Select(s => s.Order).Should().Equal(100, 200);
        provider.GetRequiredService<IBoundSiblingLookup>().Should().BeOfType<Snacks.MediaServer.Library.Cataloging.BoundSiblingLookup>();
    }
}
