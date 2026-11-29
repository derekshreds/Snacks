using FluentAssertions;
using Snacks.MediaServer.Catalog.Providers;
using Xunit;

namespace Snacks.Tests.MediaServer.Catalog;

/// <summary>
///     The automatic-match rule over searches: exact normalized title or original title, the year (±1 only in the
///     relaxed pass), movies need a year, ambiguity never resolved by popularity, English fallback pass.
/// </summary>
[Collection("EnvConfigOverrides")]
public sealed class MetadataSearchTests
{
    [Fact]
    public async Task An_exact_title_and_year_picks_the_one_film_among_a_remake_and_a_sequel()
    {
        using var tmdb = new TmdbHarness(TmdbRoutes.Standard);

        var match = await MetadataSearch.FindConfidentAsync(tmdb.Provider, MetadataMediaKind.Movie, "Harbor Lights", 1984, "en-US", false, default);

        match!.Result.TmdbId.Should().Be(9001);
        match.YearRelaxed.Should().BeFalse();
        tmdb.Handler.Requests.Single().Url.Should().Contain("primary_release_year=1984").And.Contain("include_adult=false");
    }

    [Fact]
    public async Task A_year_off_by_one_matches_in_the_relaxed_pass()
    {
        using var tmdb = new TmdbHarness(TmdbRoutes.Standard);

        var match = await MetadataSearch.FindConfidentAsync(tmdb.Provider, MetadataMediaKind.Movie, "Harbor Lights", 1985, "en-US", false, default);

        match!.Result.TmdbId.Should().Be(9001);
        match.YearRelaxed.Should().BeTrue();
        tmdb.Handler.Requests.Select(request => request.Url.Contains("primary_release_year")).Should().Equal(true, false);
    }

    [Fact]
    public async Task Two_titles_within_a_year_are_ambiguous_and_stay_unmatched()
    {
        using var tmdb = new TmdbHarness(TmdbRoutes.Standard);

        (await MetadataSearch.FindConfidentAsync(tmdb.Provider, MetadataMediaKind.Movie, "Twin Harbors", 2011, "en-US", false, default))
            .Should().BeNull();
    }

    [Fact]
    public async Task A_movie_without_a_year_is_never_auto_matched()
    {
        using var tmdb = new TmdbHarness(TmdbRoutes.Standard);

        (await MetadataSearch.FindConfidentAsync(tmdb.Provider, MetadataMediaKind.Movie, "Harbor Lights", null, "en-US", false, default))
            .Should().BeNull();
        tmdb.Handler.Count.Should().Be(0);
    }

    [Fact]
    public async Task Same_named_shows_need_the_first_air_year_and_popularity_never_breaks_the_tie()
    {
        using var tmdb = new TmdbHarness(TmdbRoutes.Standard);

        var withYear = await MetadataSearch.FindConfidentAsync(tmdb.Provider, MetadataMediaKind.Show, "Northwind Station", 2011, "en-US", false, default);
        var withoutYear = await MetadataSearch.FindConfidentAsync(tmdb.Provider, MetadataMediaKind.Show, "Northwind Station", null, "en-US", false, default);

        withYear!.Result.TmdbId.Should().Be(7102, "the 2011 series, not the more popular 2005 one");
        withoutYear.Should().BeNull("two shows share the title");
        tmdb.Handler.Requests.First().Url.Should().Contain("first_air_date_year=2011");
    }

    [Fact]
    public async Task A_file_named_by_its_original_title_matches_through_original_title()
    {
        using var tmdb = new TmdbHarness(TmdbRoutes.Standard);

        var match = await MetadataSearch.FindConfidentAsync(tmdb.Provider, MetadataMediaKind.Movie, "Le Ciel Errant", 1999, "en-US", false, default);

        match!.Result.Title.Should().Be("Wandering Sky");
        match.Result.OriginalTitle.Should().Be("Le Ciel Errant");
    }

    [Fact]
    public async Task A_localized_metadata_language_falls_back_to_an_English_search()
    {
        using var tmdb = new TmdbHarness(request =>
            Responses.Query(request, "language") == "en-US" ? TmdbRoutes.Standard(request) : Responses.Json(CatalogFixtures.Tmdb("search-empty.json")));

        var match = await MetadataSearch.FindConfidentAsync(tmdb.Provider, MetadataMediaKind.Movie, "Harbor Lights", 1984, "de-DE", false, default);

        match!.Result.TmdbId.Should().Be(9001);
        match.Language.Should().Be("en-US");
        tmdb.Handler.Requests.Select(request => Responses.Query(new HttpRequestMessage(HttpMethod.Get, request.Url), "language"))
            .Should().Equal("de-DE", "de-DE", "en-US");
    }

    [Fact]
    public void PickConfident_never_chooses_between_equal_titles_and_prefers_a_title_over_an_original_title()
    {
        IReadOnlyList<MetadataSearchResult> twins =
        [
            new(MetadataMediaKind.Movie, 9101, "Twin Harbors", null, "en", 2011, null, null, 1, null),
            new(MetadataMediaKind.Movie, 9102, "Twin Harbors", null, "en", 2011, null, null, 99, null),
        ];
        MetadataSearch.PickConfident(twins, MetadataMediaKind.Movie, "Twin Harbors", 2011).Should().BeNull("popularity never breaks a tie");

        IReadOnlyList<MetadataSearchResult> titleAndOriginal =
        [
            new(MetadataMediaKind.Movie, 9201, "Glass Orchard", "Glass Orchard", "en", 2011, null, null, 1, null),
            new(MetadataMediaKind.Movie, 9202, "Le Verger", "Glass Orchard", "fr", 2011, null, null, 99, null),
        ];
        MetadataSearch.PickConfident(titleAndOriginal, MetadataMediaKind.Movie, "Glass Orchard", 2011)!.TmdbId.Should().Be(9201);
        MetadataSearch.PickConfident([titleAndOriginal[1]], MetadataMediaKind.Movie, "Glass Orchard", 2011)!.TmdbId.Should().Be(9202, "the original title is the fallback");
    }

    [Theory]
    [InlineData("Harbor Lights", 1984, 0, 9001)]
    [InlineData("harbor   lights!", 1984, 0, 9001)]
    [InlineData("Harbor Lights", 1985, 0, null)]
    [InlineData("Harbor Lights", 1985, 1, 9001)]
    [InlineData("Harbor Light", 1984, 1, null)]
    public void PickConfident_compares_normalized_titles_and_years(string title, int year, int tolerance, int? expected)
    {
        IReadOnlyList<MetadataSearchResult> candidates =
        [
            new(MetadataMediaKind.Movie, 9001, "Harbor Lights", "Harbor Lights", "en", 1984, null, null, 1, null),
            new(MetadataMediaKind.Movie, 9002, "Harbor Lights", "Harbor Lights", "en", 2021, null, null, 99, null),
            new(MetadataMediaKind.Show, 7999, "Harbor Lights", null, "en", 1984, null, null, 99, null),
        ];

        (MetadataSearch.PickConfident(candidates, MetadataMediaKind.Movie, title, year, tolerance)?.TmdbId).Should().Be(expected);
    }
}
