using FluentAssertions;
using Snacks.MediaServer.Library.Classification;
using Snacks.MediaServer.Library.Identity;
using Xunit;

namespace Snacks.Tests.MediaServer.MediaLibrary;

/// <summary>
///     Table tests for <see cref="VideoPathClassifier"/>: movies, editions, ids in names,
///     stacked parts, shows (SxxEyy, multi-episode, 1x03, dates, specials, absolute/anime numbering),
///     extras/samples, <c>[snacks]</c> outputs, Unicode and Windows paths. Pure — no I/O, no env.
/// </summary>
public sealed class VideoPathClassifierTests
{
    private static readonly string[] Roots =
    [
        "/movies", "/tv", "/anime", "/shows/Solo Show", @"D:\Media\Movies", @"\\nas\media\TV",
    ];

    private static readonly ClassificationOptions Options = new(MaxYear: 2027);

    private static VideoClassification Classify(string path) => VideoPathClassifier.Classify(path, Roots, Options);

    /******************************************************************
     *  Movies
     ******************************************************************/

    [Theory]
    // Plex/Jellyfin layouts
    [InlineData("/movies/Inception (2010)/Inception (2010).mkv", "Inception", 2010)]
    [InlineData("/movies/Inception (2010)/Inception.mkv", "Inception", 2010)]
    [InlineData("/movies/Inception (2010)/movie.mkv", "Inception", 2010)]
    [InlineData("/movies/Inception (2010)/01.mkv", "Inception", 2010)]
    [InlineData("/movies/Collection/Alien (1979).mkv", "Alien", 1979)]
    [InlineData("/movies/Up (2009).mp4", "Up", 2009)]
    // Release names (prototype cases ported: The Matrix, 1917, Arrival)
    [InlineData("/movies/The.Matrix.1999.1080p.BluRay.x264-GRP.mkv", "The Matrix", 1999)]
    [InlineData("/movies/1917.2019.1080p.mkv", "1917", 2019)]
    [InlineData("/movies/Arrival.2016.mkv", "Arrival", 2016)]
    [InlineData("/movies/1917 (2019)/1917 (2019).mkv", "1917", 2019)]
    [InlineData("/movies/Blade Runner 2049 (2017)/Blade Runner 2049 (2017).mkv", "Blade Runner 2049", 2017)]
    [InlineData("/movies/Blade.Runner.2049.2017.2160p.UHD.BluRay.mkv", "Blade Runner 2049", 2017)]
    [InlineData("/movies/Blade.Runner.2049.mkv", "Blade Runner 2049", 0)]
    [InlineData("/movies/Kill.Bill.Vol.1.2003.1080p.mkv", "Kill Bill Vol 1", 2003)]
    [InlineData("/movies/Dune.Part.Two.2024.2160p.WEB-DL.DDP5.1.mkv", "Dune Part Two", 2024)]
    [InlineData("/movies/Harry Potter and the Deathly Hallows Part 2 (2011)/Harry Potter and the Deathly Hallows Part 2 (2011).mkv", "Harry Potter and the Deathly Hallows Part 2", 2011)]
    [InlineData("/movies/Charlottes.Web.mkv", "Charlottes Web", 0)]
    [InlineData("/movies/Movie.Name.PROPER.mkv", "Movie Name", 0)]
    [InlineData("/movies/S.W.A.T.2003.1080p.mkv", "S.W.A.T", 2003)]
    [InlineData("/movies/Mr. & Mrs. Smith (2005)/Mr. & Mrs. Smith (2005).mkv", "Mr. & Mrs. Smith", 2005)]
    [InlineData("/movies/[REC] (2007)/[REC] (2007).mkv", "[REC]", 2007)]
    [InlineData("/movies/Movie Name 2010.mkv", "Movie Name 2010", 0)]
    [InlineData("/movies/Movie Name 2010 1080p.mkv", "Movie Name", 2010)]
    [InlineData("/movies/The.Matrix.1999.1080p.BluRay.x264-GRP/the.matrix.1999.1080p.bluray.x264-grp.mkv", "The Matrix", 1999)]
    [InlineData("/movies/Galaxy.Run.2049.mkv", "Galaxy Run 2049", 0)]
    [InlineData("/movies/2012 (2009)/2012 (2009).mkv", "2012", 2009)]
    // Unicode and Windows paths
    [InlineData("/movies/Amélie (2001)/Amélie (2001).mkv", "Amélie", 2001)]
    [InlineData("/movies/Crouching Tiger (2000)/卧虎藏龙 (2000).mkv", "卧虎藏龙", 2000)]
    [InlineData(@"D:\Media\Movies\Inception (2010)\Inception.mkv", "Inception", 2010)]
    [InlineData(@"D:\Media\Movies\The.Matrix.1999.1080p.mkv", "The Matrix", 1999)]
    // Transcoder outputs classify like their source
    [InlineData("/movies/Inception (2010)/Inception (2010) [snacks].mkv", "Inception", 2010)]
    [InlineData("/movies/The.Matrix.1999.1080p.BluRay.x264-GRP [snacks].mp4", "The Matrix", 1999)]
    [InlineData("/movies/Heat (1995)/Heat (1995) [converted].mkv", "Heat", 1995)]
    public void Movies_parse_title_and_year(string path, string title, int year)
    {
        var result = Classify(path);

        result.Kind.Should().Be(VideoItemKind.Movie, path);
        result.Role.Should().Be(VideoFileRole.Main);
        result.Title.Should().Be(title);
        result.Year.Should().Be(year == 0 ? null : year);
        result.Episode.Should().BeNull();
        result.IsStackedPart.Should().BeFalse();
    }

    [Theory]
    [InlineData("/movies/Movie (2010)/Movie (2010) {edition-Director's Cut}.mkv", "Movie", "Director's Cut")]
    [InlineData("/movies/Aliens (1986)/Aliens (1986) - Special Edition.mkv", "Aliens", "Special Edition")]
    [InlineData("/movies/Blade.Runner.1982.Final.Cut.1080p.BluRay.mkv", "Blade Runner", "Final Cut")]
    [InlineData("/movies/Apocalypse Now (1979)/Apocalypse Now (1979) - Redux.mkv", "Apocalypse Now", "Redux")]
    [InlineData("/movies/Movie - Extended Edition.mkv", "Movie", "Extended Edition")]
    [InlineData("/movies/Movie (2004) (Director's Cut).mkv", "Movie", "Director's Cut")]
    [InlineData("/movies/Se7en (1995)/Se7en.1995.REMASTERED.1080p.mkv", "Se7en", "Remastered")]
    [InlineData("/movies/Movie.2010.EXTENDED.1080p.BluRay.mkv", "Movie", "Extended")]
    [InlineData("/movies/Movie.2010.UNRATED.DC.mkv", "Movie", "Unrated")]
    [InlineData("/movies/Movie (2010) {edition-IMAX} {tmdb-1234}.mkv", "Movie", "IMAX")]
    [InlineData("/movies/The Extended Family (2015)/The Extended Family (2015).mkv", "The Extended Family", null)]
    public void Editions_are_detected_and_never_change_the_title(string path, string title, string? edition)
    {
        var result = Classify(path);

        result.Title.Should().Be(title);
        result.Edition.Should().Be(edition);
    }

    [Theory]
    [InlineData("/movies/Léon (1994) {tmdb-101}/Léon (1994).mkv", 101, null, null, "Léon (1994) {tmdb-101}")]
    [InlineData("/movies/Heat (1995) [tmdbid-949]/Heat (1995) [imdbid-tt0113277].mkv", 949, "tt0113277", null, "Heat (1995) [imdbid-tt0113277].mkv")]
    [InlineData("/movies/Up (2009) {imdb-tt1049413}.mkv", null, "tt1049413", null, "Up (2009) {imdb-tt1049413}.mkv")]
    [InlineData("/movies/Movie (2010) [tmdbid=603].mkv", 603, null, null, "Movie (2010) [tmdbid=603].mkv")]
    [InlineData("/movies/Movie (2010) {TMDB-603}.mkv", 603, null, null, "Movie (2010) {TMDB-603}.mkv")]
    [InlineData("/movies/Collection {tmdb-999}/Alien (1979).mkv", null, null, null, null)]
    public void Provider_ids_come_from_the_file_then_its_own_movie_folder(string path, int? tmdb, string? imdb, int? tvdb, string? source)
    {
        var result = Classify(path);

        result.Ids.TmdbId.Should().Be(tmdb);
        result.Ids.ImdbId.Should().Be(imdb);
        result.Ids.TvdbId.Should().Be(tvdb);
        result.IdsSource.Should().Be(source);
        result.Title.Should().NotContainAny("tmdb", "imdb", "{", "[tmdbid");
    }

    [Fact]
    public void Movie_folder_is_the_item_folder_only_when_it_names_the_movie()
    {
        Classify("/movies/Inception (2010)/Inception.mkv").ItemFolder.Should().Be("/movies/Inception (2010)");
        Classify("/movies/Collection/Alien (1979).mkv").ItemFolder.Should().BeNull();
        Classify("/movies/Up (2009).mp4").ItemFolder.Should().BeNull();
        Classify(@"D:\Media\Movies\Inception (2010)\Inception.mkv").ItemFolder.Should().Be(@"D:\Media\Movies\Inception (2010)");
        Classify("/movies/Inception (2010)/Inception.mkv").IsDirectlyUnderRoot.Should().BeFalse();
        Classify("/movies/Up (2009).mp4").IsDirectlyUnderRoot.Should().BeTrue();
    }

    /******************************************************************
     *  Stacked parts (never versions)
     ******************************************************************/

    [Theory]
    [InlineData("/movies/Movie (2010)/Movie (2010) - cd1.mkv", 1)]
    [InlineData("/movies/Movie (2010)/Movie (2010) - pt2.mkv", 2)]
    [InlineData("/movies/Movie (2010)/Movie (2010) - part3.mkv", 3)]
    [InlineData("/movies/Movie (2010)/Movie (2010) - Part 2.mkv", 2)]
    [InlineData("/movies/Movie (2010)/Movie (2010) - disc1.mkv", 1)]
    [InlineData("/movies/Movie (2010)/Movie - Part 2.mkv", 2)]
    [InlineData("/movies/Movie (2010)/CD2/movie.avi", 2)]
    [InlineData("/movies/Movie.2010.DVDRip.XviD.cd1.avi", 1)]
    [InlineData("/movies/Movie.2010.disc2.mkv", 2)]
    [InlineData("/movies/Movie - cd2.avi", 2)]
    public void Stacked_parts_are_detected(string path, int part)
    {
        var result = Classify(path);

        result.Kind.Should().Be(VideoItemKind.Movie);
        result.Title.Should().Be("Movie");
        result.IsStackedPart.Should().BeTrue();
        result.PartNumber.Should().Be(part);
    }

    [Theory]
    [InlineData("/movies/Movie Part 2.mkv")]
    [InlineData("/movies/Harry Potter and the Deathly Hallows Part 2 (2011).mkv")]
    [InlineData("/movies/Movie.2010.DVD9.mkv")]
    public void Part_words_inside_a_title_are_not_stacks(string path)
        => Classify(path).IsStackedPart.Should().BeFalse();

    [Fact]
    public void Stacked_parts_get_distinct_root_keys_even_with_the_same_tmdb_id()
    {
        var cd1 = Classify("/movies/Movie (2010) {tmdb-55}/Movie (2010) - cd1.mkv");
        var cd2 = Classify("/movies/Movie (2010) {tmdb-55}/Movie (2010) - cd2.mkv");

        cd1.LocalRootKey.Should().NotBe(cd2.LocalRootKey);
        cd1.RootKeyFor(55).Should().Be("movie:tmdb:55:part:1");
        cd2.RootKeyFor(55).Should().Be("movie:tmdb:55:part:2");
        cd1.LocalRootKey.Should().EndWith(":part:1");
    }

    /******************************************************************
     *  Shows
     ******************************************************************/

    [Theory]
    // Standard SxxEyy, Season folders, flat series folders, no folder (prototype cases ported)
    [InlineData("/tv/Breaking Bad (2008)/Season 01/Breaking Bad - S01E02 - Cat's in the Bag.mkv", "Breaking Bad", 2008, 1, "2", "Standard", "Cat's in the Bag")]
    [InlineData("/tv/Show/Season 1/S01E02.mkv", "Show", 0, 1, "2", "Standard", null)]
    [InlineData("/tv/Show/S02E03.mkv", "Show", 0, 2, "3", "Standard", null)]
    [InlineData("/tv/The.Show.S02E03.1080p.mkv", "The Show", 0, 2, "3", "Standard", null)]
    [InlineData("/tv/The Show (2020) - S01E01.mkv", "The Show", 2020, 1, "1", "Standard", null)]
    [InlineData("/tv/Show/Season 1/show.s01e05.720p.hdtv.x264-grp.mkv", "Show", 0, 1, "5", "Standard", null)]
    [InlineData("/tv/Show/Season 10/Show - S10E100 - Century.mkv", "Show", 0, 10, "100", "Standard", "Century")]
    // Multi-episode files
    [InlineData("/tv/Show/Season 1/Show - S01E01-E02 - Pilot.mkv", "Show", 0, 1, "1,2", "Standard", "Pilot")]
    [InlineData("/tv/Show/Season 1/Show.S01E01E02E03.mkv", "Show", 0, 1, "1,2,3", "Standard", null)]
    [InlineData("/tv/Show/Season 1/Show - S01E01-02.mkv", "Show", 0, 1, "1,2", "Standard", null)]
    [InlineData("/tv/Show/Season 1/Show - S01E01-E03.mkv", "Show", 0, 1, "1,2,3", "Standard", null)]
    [InlineData("/tv/Show/Season 1/Show.S01E01.S01E02.mkv", "Show", 0, 1, "1,2", "Standard", null)]
    [InlineData("/tv/Show/Season 1/Show - S01E01 E02.mkv", "Show", 0, 1, "1,2", "Standard", null)]
    [InlineData("/tv/Show/Season 1/Show - S01E01-720p.mkv", "Show", 0, 1, "1", "Standard", null)]
    // NxNN
    [InlineData("/tv/Show/Season 1/Show - 1x03 - Title.mkv", "Show", 0, 1, "3", "Standard", "Title")]
    [InlineData("/tv/Show/Season 2/Show - 2x03-2x04.mkv", "Show", 0, 2, "3,4", "Standard", null)]
    [InlineData("/tv/Show 1x05.mkv", "Show", 0, 1, "5", "Standard", null)]
    // Specials and unnumbered → season 0
    [InlineData("/tv/Show/Specials/Show - S00E05 - Special.mkv", "Show", 0, 0, "5", "Standard", "Special")]
    [InlineData("/tv/Show/Specials/Show - Behind the Magic.mkv", "Show", 0, 0, "", "Unnumbered", "Behind the Magic")]
    [InlineData("/tv/Show/Season 0/Christmas Special.mkv", "Show", 0, 0, "", "Unnumbered", "Christmas Special")]
    [InlineData("/tv/Show/Season 1/Pilot.mkv", "Show", 0, 0, "", "Unnumbered", "Pilot")]
    // Date-based: season = air year, index = month*100 + day
    [InlineData("/tv/The Daily Show/Season 2024/The Daily Show - 2024-03-01 - Guest Name.mkv", "The Daily Show", 0, 2024, "301", "Date", "Guest Name")]
    [InlineData("/tv/The Daily Show/The.Daily.Show.2024.03.01.Guest.720p.mkv", "The Daily Show", 0, 2024, "301", "Date", "Guest")]
    [InlineData("/tv/News Show/News Show 2023-12-31.mkv", "News Show", 0, 2023, "1231", "Date", null)]
    [InlineData("/tv/Daily/Season 5/Daily - 2024-03-01.mkv", "Daily", 0, 2024, "301", "Date", null)]
    [InlineData("/tv/The.Late.Show.2024.02.29.720p.mkv", "The Late Show", 0, 2024, "229", "Date", null)]
    // Absolute numbering inside a Season folder, anime release names
    [InlineData("/anime/Show Name/Season 1/Show Name - 12.mkv", "Show Name", 0, 1, "12", "Absolute", null)]
    [InlineData("/anime/Show Name/Season 2/Show Name E05.mkv", "Show Name", 0, 2, "5", "Absolute", null)]
    [InlineData("/anime/Show Name/Season 1/Episode 7.mkv", "Show Name", 0, 1, "7", "Absolute", null)]
    [InlineData("/anime/Show Name/Season 1/03 - The Third.mkv", "Show Name", 0, 1, "3", "Absolute", "The Third")]
    [InlineData("/anime/Show Name/Season 1/Show Name - EP08 - Title.mkv", "Show Name", 0, 1, "8", "Absolute", "Title")]
    [InlineData("/anime/[SubsGroup] Show Name - 112 (1080p) [ABCD1234].mkv", "Show Name", 0, 1, "112", "Absolute", null)]
    [InlineData("/anime/Show Name/[SubsGroup] Show Name - 03v2 [1080p].mkv", "Show Name", 0, 1, "3", "Absolute", null)]
    [InlineData("/anime/Long Show/Long Show - 1000.mkv", "Long Show", 0, 1, "1000", "Absolute", null)]
    // Season packs, per-episode release folders, show-rooted libraries, Windows UNC
    [InlineData("/tv/Show.Name.S01.1080p.BluRay-GRP/Show.Name.S01E01.1080p.BluRay-GRP.mkv", "Show Name", 0, 1, "1", "Standard", null)]
    [InlineData("/tv/Show Name/Show.Name.S02.720p/Show.Name.S02E04.720p.mkv", "Show Name", 0, 2, "4", "Standard", null)]
    [InlineData("/tv/Show/Show.S01E01.720p-GRP/Show.S01E01.720p-GRP.mkv", "Show", 0, 1, "1", "Standard", null)]
    [InlineData("/shows/Solo Show/Season 1/S01E01.mkv", "Solo Show", 0, 1, "1", "Standard", null)]
    [InlineData(@"\\nas\media\TV\Show (2005)\Season 02\Show - S02E10.mkv", "Show", 2005, 2, "10", "Standard", null)]
    [InlineData("/tv/Doctor Who (2005) {tmdb-57243}/Season 1/Doctor Who (2005) - S01E01 - Rose.mkv", "Doctor Who", 2005, 1, "1", "Standard", "Rose")]
    [InlineData("/tv/Show (2010)/Season 1/Show (2010) - S01E01 [snacks].mkv", "Show", 2010, 1, "1", "Standard", null)]
    [InlineData("/tv/Šógun (2024)/Season 1/Šógun - S01E01.mkv", "Šógun", 2024, 1, "1", "Standard", null)]
    // Season-prefixed numbers ("Show 101" in Season 1) vs. absolute dash numbers; DVD disc folders inside a season
    [InlineData("/tv/Show/Season 1/Show 101.mkv", "Show", 0, 1, "1", "Standard", null)]
    [InlineData("/tv/Show/Season 10/Show.1012.Title.mkv", "Show", 0, 10, "12", "Standard", "Title")]
    [InlineData("/anime/Long Show/Season 1/Long Show - 101.mkv", "Long Show", 0, 1, "101", "Absolute", null)]
    [InlineData("/tv/Show/Season 1/Disc 2/Show - S01E05.mkv", "Show", 0, 1, "5", "Standard", null)]
    public void Episodes_parse_series_season_and_numbers(
        string path, string series, int year, int season, string episodes, string numbering, string? episodeTitle)
    {
        var result = Classify(path);

        result.Kind.Should().Be(VideoItemKind.Episode, path);
        result.Role.Should().Be(VideoFileRole.Main);
        result.Title.Should().Be(series);
        result.Year.Should().Be(year == 0 ? null : year);
        result.Episode.Should().NotBeNull();
        result.Episode!.Season.Should().Be(season);
        result.Episode.Numbers.Should().Equal(episodes.Length == 0 ? [] : episodes.Split(',').Select(int.Parse));
        result.Episode.Numbering.Should().Be(Enum.Parse<EpisodeNumbering>(numbering));
        result.Episode.Title.Should().Be(episodeTitle);
    }

    [Fact]
    public void Date_based_episodes_keep_the_air_date()
    {
        var result = Classify("/tv/The Daily Show/Season 2024/The Daily Show - 2024-03-01 - Guest Name.mkv");

        result.Episode!.AirDate.Should().Be(new DateOnly(2024, 3, 1));
    }

    [Fact]
    public void Series_folder_is_the_folder_above_the_season_folder()
    {
        Classify("/tv/Show (2010)/Season 1/S01E01.mkv").ItemFolder.Should().Be("/tv/Show (2010)");
        Classify("/tv/Show/S02E03.mkv").ItemFolder.Should().Be("/tv/Show");
        Classify("/tv/Show/Show.S01E01.720p-GRP/Show.S01E01.720p-GRP.mkv").ItemFolder.Should().Be("/tv/Show");
        Classify("/tv/The.Show.S02E03.1080p.mkv").ItemFolder.Should().BeNull();
        Classify("/tv/Show/Season 1/Disc 2/Show - S01E05.mkv").ItemFolder.Should().Be("/tv/Show");
        Classify(@"\\nas\media\TV\Show (2005)\Season 02\Show - S02E10.mkv").ItemFolder.Should().Be(@"\\nas\media\TV\Show (2005)");
    }

    [Fact]
    public void Episode_ids_come_from_the_series_folder()
    {
        var result = Classify("/tv/Doctor Who (2005) {tmdb-57243}/Season 1/Doctor Who (2005) - S01E01 - Rose.mkv");

        result.Ids.TmdbId.Should().Be(57243);
        result.IdsSource.Should().Be("Doctor Who (2005) {tmdb-57243}");
    }

    [Theory]
    [InlineData("Season 01", 1)]
    [InlineData("Season 1", 1)]
    [InlineData("season 12", 12)]
    [InlineData("S2", 2)]
    [InlineData("Series 3", 3)]
    [InlineData("Staffel 4", 4)]
    [InlineData("Temporada 5", 5)]
    [InlineData("Specials", 0)]
    [InlineData("Special", 0)]
    [InlineData("Season 0", 0)]
    [InlineData("Season 2024", 2024)]
    [InlineData("Season 1 (2008)", 1)]
    public void Season_folders_are_recognized(string folder, int season)
    {
        VideoPathClassifier.TryParseSeasonFolder(folder, out var parsed).Should().BeTrue();
        parsed.Should().Be(season);
    }

    [Theory]
    [InlineData("Seasonal Movies")]
    [InlineData("Show Name")]
    [InlineData("Extras")]
    [InlineData("")]
    public void Other_folders_are_not_season_folders(string folder)
        => VideoPathClassifier.TryParseSeasonFolder(folder, out _).Should().BeFalse();

    /******************************************************************
     *  Extras, trailers, samples (skipped)
     ******************************************************************/

    [Theory]
    [InlineData("/movies/Movie (2010)/Extras/Making Of.mkv", "Extra")]
    [InlineData("/movies/Movie (2010)/Featurettes/Featurette.mkv", "Extra")]
    [InlineData("/movies/Movie (2010)/Behind The Scenes/Set Tour.mkv", "Extra")]
    [InlineData("/movies/Movie (2010)/Deleted Scenes/Scene 1.mkv", "Extra")]
    [InlineData("/movies/Movie (2010)/Interviews/Director.mkv", "Extra")]
    [InlineData("/movies/Movie (2010)/Scenes/Opening.mkv", "Extra")]
    [InlineData("/movies/Movie (2010)/Shorts/Short.mkv", "Extra")]
    [InlineData("/movies/Movie (2010)/Other/Bloopers.mkv", "Extra")]
    [InlineData("/movies/Movie (2010)/Trailers/Teaser.mkv", "Trailer")]
    [InlineData("/movies/Movie (2010)/Movie (2010)-trailer.mkv", "Trailer")]
    [InlineData("/movies/Movie (2010)/Movie (2010) - Trailer 2.mkv", "Trailer")]
    [InlineData("/movies/Movie (2010)/trailer.mp4", "Trailer")]
    [InlineData("/movies/Movie.2010.1080p-GRP/Sample/movie-sample.mkv", "Sample")]
    [InlineData("/movies/Movie.2010.1080p-GRP/sample.mkv", "Sample")]
    [InlineData("/movies/Movie (2010)/Movie (2010)-sample.mkv", "Sample")]
    [InlineData("/movies/Movie.2010.1080p-GRP/sample-movie.2010.mkv", "Sample")]
    [InlineData("/movies/Movie (2010)/Movie (2010)-featurette.mkv", "Extra")]
    [InlineData("/movies/Movie (2010)/Movie (2010)-deleted.mkv", "Extra")]
    [InlineData("/tv/Show/Season 1/Extras/Bloopers.mkv", "Extra")]
    [InlineData("/tv/Show/Featurettes/S01 Making Of.mkv", "Extra")]
    [InlineData("/movies/Extras/Something.mkv", "Extra")]
    [InlineData("/movies/Shorts/Short Film (2015).mkv", "Main")]
    [InlineData("/movies/Other/Film (2015).mkv", "Main")]
    [InlineData("/movies/The Trailer (2020)/The Trailer (2020).mkv", "Main")]
    [InlineData("/movies/The Sample.mkv", "Main")]
    public void Extras_trailers_and_samples_are_not_main_content(string path, string role)
    {
        var result = Classify(path);

        result.Role.Should().Be(Enum.Parse<VideoFileRole>(role), path);
        if (result.Role != VideoFileRole.Main) result.SkipReason.Should().NotBeNullOrEmpty();
    }

    /******************************************************************
     *  Identity: [snacks] outputs, Unicode, case, years
     ******************************************************************/

    [Theory]
    [InlineData("/movies/Inception (2010)/Inception (2010).mkv", "/movies/Inception (2010)/Inception (2010) [snacks].mkv")]
    [InlineData("/movies/Inception (2010)/Inception (2010).mkv", "/movies/Inception (2010)/Inception (2010) [snacks].mp4")]
    [InlineData("/movies/The.Matrix.1999.1080p.BluRay.x264-GRP.mkv", "/movies/The.Matrix.1999.1080p.BluRay.x264-GRP [snacks].mkv")]
    [InlineData("/tv/Show (2010)/Season 1/Show (2010) - S01E01.mkv", "/tv/Show (2010)/Season 1/Show (2010) - S01E01 [snacks].mkv")]
    [InlineData("/tv/Show/Season 1/Show - S01E01-E02.avi", "/tv/Show/Season 1/Show - S01E01-E02 [snacks].mkv")]
    [InlineData("/movies/Movie (2010)/Movie (2010) - cd1.avi", "/movies/Movie (2010)/Movie (2010) - cd1 [snacks].mkv")]
    public void A_snacks_output_resolves_to_the_same_keys_as_its_source(string source, string output)
    {
        var a = Classify(source);
        var b = Classify(output);

        b.IsSnacksOutput.Should().BeTrue();
        a.IsSnacksOutput.Should().BeFalse();
        b.LocalRootKey.Should().Be(a.LocalRootKey);
        b.EpisodeIdentities.Should().Equal(a.EpisodeIdentities);
        b.ContentBaseName.Should().Be(a.ContentBaseName);
        b.Edition.Should().Be(a.Edition);
        b.PartNumber.Should().Be(a.PartNumber);
    }

    [Theory]
    [InlineData("/movies/Amélie (2001)/Amélie (2001).mkv", "/movies/Ame\u0301lie (2001)/Ame\u0301lie (2001).mkv")]
    [InlineData("/movies/Amélie (2001)/Amélie (2001).mkv", "/movies/AMELIE (2001)/AMELIE (2001).mkv")]
    [InlineData("/movies/The Matrix (1999)/The Matrix (1999).mkv", "/movies/The.Matrix.1999.1080p.BluRay.x264-GRP.mkv")]
    [InlineData("/movies/The Matrix (1999)/The Matrix (1999).mkv", @"D:\Media\Movies\the matrix (1999)\THE MATRIX (1999).mkv")]
    [InlineData("/movies/Mr. & Mrs. Smith (2005).mkv", "/movies/Mr and Mrs Smith (2005).mkv")]
    [InlineData("/tv/Show (2010)/Season 1/S01E01.mkv", "/tv/show (2010)/Season 2/show - s02e01.mkv")]
    [InlineData("/tv/Show (2010)/Season 1/S01E01.mkv", "/tv/Show.2010.S01E05.720p.mkv")]
    public void Root_keys_are_stable_across_case_unicode_and_naming_style(string first, string second)
        => Classify(second).LocalRootKey.Should().Be(Classify(first).LocalRootKey);

    [Theory]
    [InlineData("/tv/Doctor Who (1963)/Season 1/S01E01.mkv", "/tv/Doctor Who (2005)/Season 1/S01E01.mkv")]
    [InlineData("/movies/Dune (1984).mkv", "/movies/Dune (2021).mkv")]
    [InlineData("/movies/Dune (2021).mkv", "/tv/Dune (2021)/Season 1/S01E01.mkv")]
    public void Different_years_or_kinds_never_share_a_root_key(string first, string second)
        => Classify(second).LocalRootKey.Should().NotBe(Classify(first).LocalRootKey);

    [Fact]
    public void Multi_episode_files_map_to_one_identity_per_episode()
    {
        var result = Classify("/tv/Show/Season 1/Show - S01E01-E03 - Triple.mkv");

        result.EpisodeIdentities.Should().Equal(
            new EpisodeIdentity(1, 1, null), new EpisodeIdentity(1, 2, null), new EpisodeIdentity(1, 3, null));
    }

    [Fact]
    public void Unnumbered_specials_are_keyed_by_normalized_title_in_season_zero()
    {
        var result = Classify("/tv/Show/Specials/Show - Behind the Magic!.mkv");

        result.EpisodeIdentities.Should().Equal(new EpisodeIdentity(0, null, "behind the magic"));
    }

    [Fact]
    public void Movies_have_no_episode_identities_and_show_keys_ignore_the_episode()
    {
        Classify("/movies/Inception (2010).mkv").EpisodeIdentities.Should().BeEmpty();
        Classify("/tv/Show/Season 1/S01E01.mkv").LocalRootKey.Should().Be(IdentityKeys.ShowLocal("Show", null));
        Classify("/movies/Inception (2010).mkv").LocalRootKey.Should().Be(IdentityKeys.MovieLocal("Inception", 2010));
    }

    [Fact]
    public void Root_key_for_a_resolved_tmdb_id_matches_the_item_kind()
    {
        Classify("/movies/Inception (2010).mkv").RootKeyFor(27205).Should().Be("movie:tmdb:27205");
        Classify("/tv/Show/Season 1/S01E01.mkv").RootKeyFor(1399).Should().Be("show:tmdb:1399");
        Classify("/movies/Inception (2010).mkv").RootKeyFor(null).Should().StartWith("movie:local:");
    }

    [Fact]
    public void Classification_is_deterministic_and_reports_path_facts()
    {
        const string path = "/tv/Show (2010)/Season 1/Show (2010) - S01E01 - Pilot [snacks].mkv";
        var first = Classify(path);
        var second = Classify(path);

        second.Should().BeEquivalentTo(first);
        first.Path.Should().Be(path);
        first.Directory.Should().Be("/tv/Show (2010)/Season 1");
        first.FileName.Should().Be("Show (2010) - S01E01 - Pilot [snacks].mkv");
        first.LibraryRoot.Should().Be("/tv");
        first.ContentBaseName.Should().Be("Show (2010) - S01E01 - Pilot");
        first.Episode!.Title.Should().Be("Pilot");
    }
}
