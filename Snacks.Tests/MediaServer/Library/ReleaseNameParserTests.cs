using FluentAssertions;
using Snacks.MediaServer.Library.Classification;
using Xunit;

namespace Snacks.Tests.MediaServer.MediaLibrary;

/// <summary>
///     Table tests for <see cref="ReleaseNameParser"/> on single names (no folders). Includes the
///     prototype <c>CatalogFilenameParser</c> movie cases (ported when the prototype file was deleted).
/// </summary>
public sealed class ReleaseNameParserTests
{
    private static readonly ClassificationOptions Options = new(MaxYear: 2027);

    [Theory]
    // Ported from the prototype parser tests
    [InlineData("The.Matrix.1999.1080p.BluRay", "The Matrix", 1999)]
    [InlineData("1917.2019.1080p", "1917", 2019)]
    [InlineData("Arrival.2016", "Arrival", 2016)]
    // Explicit years
    [InlineData("Inception (2010)", "Inception", 2010)]
    [InlineData("Inception [2010]", "Inception", 2010)]
    [InlineData("Blade Runner 2049 (2017)", "Blade Runner 2049", 2017)]
    [InlineData("1917 (2019)", "1917", 2019)]
    [InlineData("(500) Days of Summer (2009)", "(500) Days of Summer", 2009)]
    // Bare years
    [InlineData("Movie.Name.2010.720p.HDTV", "Movie Name", 2010)]
    [InlineData("Movie_Name_2010", "Movie Name", 2010)]
    [InlineData("Movie Name 2010", "Movie Name 2010", null)]
    [InlineData("Movie Name 2010 1080p BluRay", "Movie Name", 2010)]
    [InlineData("Space.Saga.2099", "Space Saga 2099", null)]
    [InlineData("1984", "1984", null)]
    [InlineData("1984.1984.DVDRip", "1984", 1984)]
    // Release cruft and groups
    [InlineData("[Group] Movie Name (2015) [1080p]", "Movie Name", 2015)]
    [InlineData("[Group] 1917 (2019)", "1917", 2019)]
    [InlineData("[REC] (2007)", "[REC]", 2007)]
    [InlineData("Movie.Name.2015.1080p.WEB-DL.DDP5.1.H.264-GRP", "Movie Name", 2015)]
    [InlineData("Movie.Name.2015.2160p.UHD.BluRay.REMUX.HDR.HEVC.Atmos-GRP", "Movie Name", 2015)]
    [InlineData("Movie.Name.MULTI.AAC", "Movie Name", null)]
    [InlineData("The.Web.Of.Lies", "The Web Of Lies", null)]
    [InlineData("Movie Name (2015) [snacks]", "Movie Name", 2015)]
    [InlineData("Movie Name (2015) - 1080p", "Movie Name", 2015)]
    // Acronyms and punctuation
    [InlineData("S.H.I.E.L.D.2014", "S.H.I.E.L.D", 2014)]
    [InlineData("A.I.Artificial.Intelligence.2001", "A.I Artificial Intelligence", 2001)]
    [InlineData("Ocean's Eleven (2001)", "Ocean's Eleven", 2001)]
    [InlineData("WALL·E (2008)", "WALL·E", 2008)]
    public void Title_and_year(string name, string title, int? year)
    {
        var parsed = ReleaseNameParser.Parse(name, Options);

        parsed.Title.Should().Be(title);
        parsed.Year.Should().Be(year);
    }

    [Theory]
    [InlineData("Movie (2010) {tmdb-603}", 603, null, null)]
    [InlineData("Movie (2010) [tmdbid-603]", 603, null, null)]
    [InlineData("Movie (2010) {imdb-tt0133093}", null, "tt0133093", null)]
    [InlineData("Movie (2010) [imdbid-tt0133093]", null, "tt0133093", null)]
    [InlineData("Show (2005) {tvdb-78804}", null, null, 78804)]
    [InlineData("Movie (2010) {tmdb-603} {imdb-TT0133093}", 603, "tt0133093", null)]
    [InlineData("Movie (2010) {tmdb-0}", null, null, null)]
    [InlineData("Movie (2010) {tmdb-abc}", null, null, null)]
    [InlineData("Movie (2010)", null, null, null)]
    public void Provider_id_tags(string name, int? tmdb, string? imdb, int? tvdb)
    {
        var parsed = ReleaseNameParser.Parse(name, Options);

        parsed.Ids.Should().Be(new ExternalIds(tmdb, imdb, tvdb));
        parsed.Title.Should().Be(name.StartsWith("Show", StringComparison.Ordinal) ? "Show" : "Movie");
    }

    [Theory]
    [InlineData("directors cut", "Director's Cut")]
    [InlineData("Director's.Cut", "Director's Cut")]
    [InlineData("EXTENDED", "Extended")]
    [InlineData("Extended Edition", "Extended Edition")]
    [InlineData("theatrical", "Theatrical Cut")]
    [InlineData("25th Anniversary Edition", "Anniversary Edition")]
    [InlineData("Criterion Collection", "Criterion")]
    [InlineData("open.matte", "Open Matte")]
    public void Edition_phrases_are_canonicalized(string phrase, string canonical)
        => ReleaseNameParser.CanonicalEdition(phrase).Should().Be(canonical);

    [Theory]
    [InlineData(" - Pilot", "Pilot")]
    [InlineData(".The.Beginning.720p.HDTV.x264-GRP", "The Beginning")]
    [InlineData(" - Part 1 [snacks]", "Part 1")]
    [InlineData("", "")]
    [InlineData(".PROPER.REPACK", "")]
    public void Episode_titles_are_cleaned(string text, string expected)
        => ReleaseNameParser.CleanEpisodeTitle(text).Should().Be(expected);

    [Fact]
    public void Parts_are_not_detected_when_disabled()
        => ReleaseNameParser.Parse("Movie (2010) - cd1", Options, detectParts: false).PartNumber.Should().BeNull();
}
