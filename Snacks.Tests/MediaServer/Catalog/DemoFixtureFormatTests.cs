using FluentAssertions;
using Snacks.MediaServer.Catalog.Providers;
using Snacks.MediaServer.Catalog.Providers.Fixtures;
using Xunit;

namespace Snacks.Tests.MediaServer.Catalog;

/// <summary>
///     Every title of a demo fixture folder loads through the fixture provider: the shipped synthetic folder always,
///     plus the folder named by <c>SNACKS_TEST_DEMO_FIXTURES</c> when set (e.g. SnacksPlayer's <c>demo/</c>, read only),
///     to check the real format without hard-coding the sibling path.
/// </summary>
public sealed class DemoFixtureFormatTests
{
    public static TheoryData<string> Folders()
    {
        var folders = new TheoryData<string> { CatalogFixtures.DemoDirectory };
        if (Environment.GetEnvironmentVariable("SNACKS_TEST_DEMO_FIXTURES") is { Length: > 0 } extra && Directory.Exists(extra))
            folders.Add(extra);
        return folders;
    }

    [Theory]
    [MemberData(nameof(Folders))]
    public async Task Every_fixture_title_loads_with_artwork_inside_the_folder(string folder)
    {
        var provider = FixtureMetadataProvider.Load(folder);
        var (moviesFile, tvFile) = FixtureMetadataProvider.FixtureFiles(Path.GetFullPath(folder));
        var root = provider.Root + Path.DirectorySeparatorChar;

        (provider.MovieCount + provider.ShowCount).Should().BeGreaterThan(0);
        foreach (var id in TmdbIds(moviesFile))
        {
            var movie = (await provider.GetMovieAsync(id, null, default))!;
            movie.Title.Should().NotBeNullOrWhiteSpace();
            movie.Year.Should().NotBeNull();
            movie.Artwork.Poster.Should().NotBeNull($"{movie.Title} has a poster file");
            AllImages(movie.Artwork, movie.Cast.Select(person => person.Profile)).Should().OnlyContain(image =>
                image.Origin == MetadataImageOrigin.LocalFile && image.Path.StartsWith(root, StringComparison.Ordinal));
            (await MetadataSearch.FindConfidentAsync(provider, MetadataMediaKind.Movie, movie.Title, movie.Year, "en-US", false, default))!
                .Result.TmdbId.Should().Be(id, $"{movie.Title} must be matchable by its own title and year");
            (await provider.FetchImageAsync(movie.Artwork.Poster!, default))!.Bytes.Should().NotBeEmpty();
        }
        foreach (var id in TmdbIds(tvFile))
        {
            var show = (await provider.GetShowAsync(id, null, default))!;
            show.Title.Should().NotBeNullOrWhiteSpace();
            show.Seasons.Should().NotBeEmpty($"{show.Title} names at least one episode");
            foreach (var summary in show.Seasons)
                (await provider.GetSeasonAsync(id, summary.SeasonNumber, null, default))!.Episodes.Should().NotBeEmpty();
            AllImages(show.Artwork, show.Cast.Select(person => person.Profile)).Should().OnlyContain(image =>
                image.Origin == MetadataImageOrigin.LocalFile && image.Path.StartsWith(root, StringComparison.Ordinal));
        }
    }

    private static IEnumerable<int> TmdbIds(string file)
    {
        if (!File.Exists(file)) return [];
        using var document = System.Text.Json.JsonDocument.Parse(File.ReadAllText(file));
        return document.RootElement.EnumerateArray().Select(entry => entry.GetProperty("tmdbId").GetInt32()).ToList();
    }

    private static IEnumerable<MetadataImageRef> AllImages(MetadataArtwork artwork, IEnumerable<MetadataImageRef?> more)
        => new[] { artwork.Poster, artwork.Backdrop, artwork.Logo }.Concat(more).OfType<MetadataImageRef>();
}
