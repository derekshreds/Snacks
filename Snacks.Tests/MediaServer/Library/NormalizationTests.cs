using FluentAssertions;
using Snacks.MediaServer.Data;
using Snacks.MediaServer.Library.Classification;
using Snacks.Services;
using Xunit;

namespace Snacks.Tests.MediaServer.MediaLibrary;

/// <summary>
///     Normalization helpers: <see cref="TitleNormalizer"/>, <see cref="PathKeys"/>, <see cref="LibraryPaths"/>,
///     media-kind detection (<see cref="MediaFileKinds"/>), transcoder-tag stripping and scan ignore rules.
/// </summary>
public sealed class NormalizationTests
{
    /******************************************************************
     *  NormalizedTitle / SortTitle
     ******************************************************************/

    [Theory]
    [InlineData("The Matrix", "the matrix")]
    [InlineData("Amélie", "amelie")]
    [InlineData("Ame\u0301lie", "amelie")]
    [InlineData("AMÉLIE", "amelie")]
    [InlineData("Mr. & Mrs. Smith", "mr and mrs smith")]
    [InlineData("Marvel's Agents of S.H.I.E.L.D.", "marvels agents of shield")]
    [InlineData("A.I. Artificial Intelligence", "ai artificial intelligence")]
    [InlineData("Dune: Part Two", "dune part two")]
    [InlineData("  Spaced   Out  ", "spaced out")]
    [InlineData("WALL·E", "wall e")]
    [InlineData("Se7en", "se7en")]
    [InlineData("2001: A Space Odyssey", "2001 a space odyssey")]
    [InlineData("Ølstykke Æble Straße", "olstykke aeble strasse")]
    [InlineData("Ｆｕｌｌｗｉｄｔｈ", "fullwidth")]
    [InlineData("Šógun", "sogun")]
    [InlineData("卧虎藏龙", "卧虎藏龙")]
    [InlineData("Ocean’s Eleven", "oceans eleven")]
    [InlineData("!!!", "!!!")]
    [InlineData("", "")]
    [InlineData(null, "")]
    public void Normalized_titles(string? title, string expected)
        => TitleNormalizer.Normalize(title).Should().Be(expected);

    [Theory]
    [InlineData("The Matrix", "matrix")]
    [InlineData("A Quiet Place", "quiet place")]
    [InlineData("An American Werewolf", "american werewolf")]
    [InlineData("The", "the")]
    [InlineData("Theory of Everything", "theory of everything")]
    [InlineData("Dune: Part Two", "dune part two")]
    [InlineData("La La Land", "la la land")]
    [InlineData("Die Hard", "die hard")]
    public void Sort_titles_drop_one_leading_english_article(string title, string expected)
        => TitleNormalizer.SortTitle(title).Should().Be(expected);

    /******************************************************************
     *  PathKey
     ******************************************************************/

    [Theory]
    [InlineData("/Media/Movies/Amélie.mkv", true, "/media/movies/amélie.mkv")]
    [InlineData("/Media/Movies/Ame\u0301lie.mkv", true, "/media/movies/amélie.mkv")]
    [InlineData("/Media/Movies/Ame\u0301lie.mkv", false, "/Media/Movies/Amélie.mkv")]
    [InlineData(@"C:\Media\Movie.MKV", true, @"c:\media\movie.mkv")]
    [InlineData(@"C:/Media\Movie.mkv", true, @"c:\media\movie.mkv")]
    [InlineData(@"\\NAS\Share\Movie.mkv", true, @"\\nas\share\movie.mkv")]
    public void Path_keys_are_nfc_and_case_folded_on_request(string path, bool caseInsensitive, string expected)
        => PathKeys.Create(path, caseInsensitive).Should().Be(expected);

    [Fact]
    public void Path_key_default_case_rule_follows_the_host()
    {
        PathKeys.DefaultCaseInsensitive.Should().Be(OperatingSystem.IsWindows() || OperatingSystem.IsMacOS());
        PathKeys.Create("/A/B.mkv").Should().Be(PathKeys.Create("/A/B.mkv", PathKeys.DefaultCaseInsensitive));
    }

    /******************************************************************
     *  Path splitting and roots
     ******************************************************************/

    [Theory]
    [InlineData("/media/movies/x.mkv", "/media/movies")]
    [InlineData("/x.mkv", "/")]
    [InlineData(@"C:\Movies\x.mkv", @"C:\Movies")]
    [InlineData(@"C:\x.mkv", @"C:\")]
    [InlineData(@"\\nas\share\x.mkv", @"\\nas\share")]
    [InlineData("x.mkv", "")]
    public void Directory_of_a_path(string path, string expected)
        => LibraryPaths.GetDirectory(path).Should().Be(expected);

    [Fact]
    public void Relativize_picks_the_deepest_containing_root_by_whole_segments()
    {
        var roots = new[] { "/media", "/media/movies", "/media/movies2" };

        var nested = LibraryPaths.Relativize("/media/movies/Film (2010)/Film.mkv", roots);
        nested.Root.Should().Be("/media/movies");
        nested.Folders.Should().Equal("Film (2010)");

        LibraryPaths.Relativize("/media/movies2/Film.mkv", roots).Root.Should().Be("/media/movies2");
        LibraryPaths.Relativize("/media/moviesX/Film.mkv", roots).Folders.Should().Equal("moviesX");
        LibraryPaths.Relativize("/other/Film.mkv", roots).Root.Should().BeNull();
        LibraryPaths.Relativize("/MEDIA/Movies/Film.mkv", roots).IsDirectlyUnderRoot.Should().BeTrue();
        LibraryPaths.Relativize(@"D:\Media\Film.mkv", [@"d:\media"]).IsDirectlyUnderRoot.Should().BeTrue();
    }

    /******************************************************************
     *  Media kinds, transcoder tags, ignore rules
     ******************************************************************/

    [Theory]
    [InlineData("/m/Movie.mkv", "Video")]
    [InlineData("/m/Movie.MP4", "Video")]
    [InlineData("/m/Movie [snacks].mkv", "Video")]
    [InlineData(@"C:\m\Clip.webm", "Video")]
    [InlineData("/m/Song.flac", "Audio")]
    [InlineData("/m/Song [snacks].m4a", "Audio")]
    [InlineData("/m/Song.opus", "Audio")]
    [InlineData("/m/cover.jpg", null)]
    [InlineData("/m/Movie.en.srt", null)]
    [InlineData("/m/playlist.m3u", null)]
    [InlineData("/m/noextension", null)]
    [InlineData("/m/.mkv", null)]
    public void Media_kind_by_extension_includes_snacks_outputs(string path, string? kind)
        => MediaFileKinds.Detect(path).Should().Be(kind == null ? null : Enum.Parse<LibraryFileKind>(kind));

    [Fact]
    public void Media_kinds_reuse_the_transcoder_extension_lists()
    {
        foreach (var extension in FileService.VideoExtensions)
            MediaFileKinds.Detect("x." + extension).Should().Be(LibraryFileKind.Video);
        foreach (var extension in FileService.MusicExtensions)
            MediaFileKinds.Detect("x." + extension).Should().Be(LibraryFileKind.Audio);
        MediaFileKinds.IsAcceptedBy(LibraryKind.Video, LibraryFileKind.Video).Should().BeTrue();
        MediaFileKinds.IsAcceptedBy(LibraryKind.Video, LibraryFileKind.Audio).Should().BeFalse();
        MediaFileKinds.IsAcceptedBy(LibraryKind.Music, LibraryFileKind.Audio).Should().BeTrue();
    }

    [Theory]
    [InlineData("Movie (2010) [snacks]", "Movie (2010)")]
    [InlineData("Movie (2010) [SNACKS]", "Movie (2010)")]
    [InlineData("Movie [snacks] (2010)", "Movie (2010)")]
    [InlineData("Movie (2010) [converted]", "Movie (2010)")]
    [InlineData("Movie (2010)-converted", "Movie (2010)")]
    [InlineData("The.Converted", "The.Converted")]
    [InlineData("Movie", "Movie")]
    public void Transcoder_tags_are_stripped(string baseName, string expected)
        => TranscoderTags.Strip(baseName).Should().Be(expected);

    [Theory]
    [InlineData("@eaDir", true)]
    [InlineData("#recycle", true)]
    [InlineData("$RECYCLE.BIN", true)]
    [InlineData(".hidden", true)]
    [InlineData(".Trash-1000", true)]
    [InlineData("Season 1", false)]
    [InlineData("Movies", false)]
    public void Ignored_directories(string name, bool ignored)
        => LibraryIgnoreRules.IsIgnoredDirectoryName(name).Should().Be(ignored);

    [Theory]
    [InlineData("._Movie.mkv", true)]
    [InlineData("Movie.mkv.snacks.bak", true)]
    [InlineData("Movie.mkv", false)]
    public void Ignored_files(string name, bool ignored)
        => LibraryIgnoreRules.IsIgnoredFileName(name).Should().Be(ignored);
}
