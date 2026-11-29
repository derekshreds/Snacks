using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;
using Snacks.MediaServer;
using Snacks.MediaServer.Catalog;
using Snacks.MediaServer.Catalog.Providers;
using Snacks.MediaServer.Catalog.Providers.Fixtures;
using Snacks.MediaServer.Catalog.Providers.Tmdb;
using Snacks.Models;
using Xunit;

namespace Snacks.Tests.MediaServer.Catalog;

/// <summary>
///     The demo/e2e provider (<c>SNACKS_DEMO_MODE=1</c>): wins over a configured TMDB key, never touches the network
///     (every HTTP client is wired to a handler that throws), reads SnacksPlayer's fixture format including today's
///     season-less <c>tv.json</c>, and only ever serves raster files inside its folder.
/// </summary>
[Collection("EnvConfigOverrides")]
public sealed class FixtureMetadataProviderTests : IDisposable
{
    private readonly string? _priorMode = Environment.GetEnvironmentVariable(DemoMode.ModeVariable);
    private readonly string? _priorFixtures = Environment.GetEnvironmentVariable(DemoMode.FixturesVariable);
    private readonly List<string> _cleanup = [];

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(DemoMode.ModeVariable, _priorMode);
        Environment.SetEnvironmentVariable(DemoMode.FixturesVariable, _priorFixtures);
        foreach (var path in _cleanup)
        {
            try
            {
                if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
                else if (File.Exists(path)) File.Delete(path);
            }
            catch { /* best effort */ }
        }
    }

    private string Demo()
    {
        var copy = CatalogFixtures.CopyDemo();
        _cleanup.Add(copy);
        return copy;
    }

    private static void DemoOn(string? fixtures)
    {
        Environment.SetEnvironmentVariable(DemoMode.ModeVariable, "1");
        Environment.SetEnvironmentVariable(DemoMode.FixturesVariable, fixtures);
    }

    /// <summary> The module with a TMDB key configured and every named HTTP client wired to a throwing handler. </summary>
    private static MediaServerTestContext BlockedModule(NetworkBlockedHandler blocked)
        => new(services =>
        {
            services.AddSingleton<ICatalogIntegrations>(new FakeIntegrations
            {
                Tmdb   = new TmdbIntegration { Enabled = true, ApiKey = TmdbHarness.V3Key },
                Radarr = new ArrIntegration { Enabled = true, BaseUrl = "http://radarr.test", ApiKey = "radarr-key" },
            });
            services.PostConfigureAll<HttpClientFactoryOptions>(options =>
                options.HttpMessageHandlerBuilderActions.Add(builder => builder.PrimaryHandler = blocked));
        });

    /******************************************************************
     *  Selection and network isolation
     ******************************************************************/

    [Fact]
    public async Task Demo_mode_wins_over_a_TMDB_key_and_the_whole_provider_surface_stays_off_the_network()
    {
        var blocked = new NetworkBlockedHandler();
        using var module = BlockedModule(blocked);
        DemoOn(Demo());

        var selection = module.Services.GetRequiredService<MetadataProviderSelector>().Select();
        var provider = selection.Provider!;

        selection.State.Should().Be(MetadataProviderState.Ready);
        selection.DemoMode.Should().BeTrue();
        selection.CanMatch.Should().BeTrue();
        provider.Should().BeOfType<FixtureMetadataProvider>();
        provider.Name.Should().Be("fixtures");

        var match = await MetadataSearch.FindConfidentAsync(provider, MetadataMediaKind.Movie, "Lantern Row", 2003, "de-DE", false, default);
        var movie = await provider.GetMovieAsync(match!.Result.TmdbId, null, default);
        var show = await provider.GetShowAsync(93001, null, default);
        var season = await provider.GetSeasonAsync(93001, 1, null, default);
        var found = await provider.FindByExternalIdAsync(ExternalIdSource.Imdb, "tt0091001", null, default);
        var aired = await provider.FindEpisodesByAirDateAsync(93002, new DateOnly(2018, 2, 8), null, default);
        var poster = await provider.FetchImageAsync(movie!.Artwork.Poster!, default);

        movie.Title.Should().Be("Lantern Row");
        show!.Title.Should().Be("Saltmarsh");
        season!.Episodes.Should().ContainSingle();
        found.SingleMovie.Should().Be(91001);
        aired.Should().Equal(new MetadataEpisodeRef(93002, 1, 2, null, "Glue"));
        poster!.Bytes.Take(4).Should().Equal(0x89, 0x50, 0x4E, 0x47);
        blocked.Attempts.Should().Be(0, "demo mode never touches the network");
    }

    [Fact]
    public async Task Demo_results_carry_the_configured_metadata_language_when_none_is_requested()
    {
        var blocked = new NetworkBlockedHandler();
        using var module = BlockedModule(blocked);
        DemoOn(Demo());
        var settings = module.Settings.Current.Clone();
        settings.MetadataLanguage = "de-DE";
        module.Settings.Save(settings);
        var selector = module.Services.GetRequiredService<MetadataProviderSelector>();
        var provider = selector.Select().Provider!;

        (await provider.GetMovieAsync(91001, null, default))!.Language.Should().Be("de-DE", "no language requested = the configured one");
        (await provider.GetMovieAsync(91001, MetadataRequestOptions.Default, default))!.Language.Should().Be("de-DE");
        (await provider.GetMovieAsync(91001, MetadataRequestOptions.Refresh, default))!.Language.Should().Be("de-DE");
        (await provider.GetShowAsync(93001, null, default))!.Language.Should().Be("de-DE");
        (await provider.GetSeasonAsync(93001, 1, null, default))!.Language.Should().Be("de-DE");
        (await provider.GetMovieAsync(91001, new MetadataRequestOptions { Language = "fr-fr" }, default))!.Language
            .Should().Be("fr-FR", "a requested language wins, in canonical casing (as TMDB stamps it)");

        // The selector keeps its provider across setting changes; a change applies at once.
        settings = module.Settings.Current.Clone();
        settings.MetadataLanguage = "nl-NL";
        module.Settings.Save(settings);
        selector.Select().Provider.Should().BeSameAs(provider);
        (await provider.GetMovieAsync(91001, null, default))!.Language.Should().Be("nl-NL");

        (await FixtureMetadataProvider.Load(Demo()).GetMovieAsync(91001, null, default))!.Language
            .Should().Be(MediaServerSettings.DefaultMetadataLanguage, "without a settings store: the default language");
        blocked.Attempts.Should().Be(0);
    }

    [Fact]
    public void Demo_mode_without_usable_fixtures_selects_no_provider_and_never_falls_back_to_TMDB()
    {
        var blocked = new NetworkBlockedHandler();
        using var module = BlockedModule(blocked);
        var selector = module.Services.GetRequiredService<MetadataProviderSelector>();

        DemoOn(null);
        var unset = selector.Select();
        DemoOn(Path.Combine(Path.GetTempPath(), "snacks-no-such-fixtures-" + Guid.NewGuid()));
        var missing = selector.Select();

        unset.State.Should().Be(MetadataProviderState.DemoFixturesMissing);
        unset.Provider.Should().BeNull();
        unset.Message.Should().Contain(DemoMode.FixturesVariable);
        missing.State.Should().Be(MetadataProviderState.DemoFixturesMissing);
        missing.Provider.Should().BeNull();
        missing.CanMatch.Should().BeFalse();
        blocked.Attempts.Should().Be(0);
    }

    [Theory]
    [InlineData(true, "", true, TmdbAvailability.Ready, MetadataProviderState.Ready)]
    [InlineData(true, TmdbHarness.V3Key, true, TmdbAvailability.Ready, MetadataProviderState.Ready)]
    [InlineData(true, TmdbHarness.V3Key, false, TmdbAvailability.Ready, MetadataProviderState.Ready)]
    [InlineData(true, "two words", true, TmdbAvailability.NotConfigured, MetadataProviderState.NotConfigured)]
    [InlineData(false, "", true, TmdbAvailability.Disabled, MetadataProviderState.Disabled)]
    [InlineData(false, TmdbHarness.V3Key, true, TmdbAvailability.Disabled, MetadataProviderState.Disabled)]
    public void Without_demo_mode_TMDB_is_selected_unless_turned_off_or_the_entered_key_is_unusable(
        bool fetch, string key, bool lookupSwitch, TmdbAvailability availability, MetadataProviderState state)
    {
        Environment.SetEnvironmentVariable(DemoMode.ModeVariable, null);
        using var tmdb = new TmdbHarness(TmdbRoutes.Standard);
        tmdb.Provider.BuiltInToken = TmdbHarness.BuiltInToken;
        // The transcoder's original-language lookup switch does not gate the media server.
        tmdb.Integrations.Tmdb = new TmdbIntegration { Enabled = lookupSwitch, ApiKey = key };
        var settings = tmdb.Settings.Current.Clone();
        settings.FetchTmdbMetadata = fetch;
        tmdb.Settings.Save(settings);

        var selection = new MetadataProviderSelector(tmdb.Provider, tmdb.Settings).Select();

        tmdb.Provider.Availability.Should().Be(availability);
        selection.State.Should().Be(state);
        selection.DemoMode.Should().BeFalse();
        selection.CanMatch.Should().Be(state == MetadataProviderState.Ready);
        (selection.Provider == null).Should().Be(state != MetadataProviderState.Ready);
        selection.Message.Should().NotContain(TmdbHarness.V3Key).And.NotContain(TmdbHarness.BuiltInToken);
        if (state == MetadataProviderState.Disabled)
            selection.Message.Should().Be("TMDB is turned off in the media server settings.");
        selection.Message.Should().NotContainEquivalentOf("not configured");
        tmdb.Handler.Count.Should().Be(0);
    }

    /******************************************************************
     *  Mapping
     ******************************************************************/

    [Fact]
    public async Task Movies_map_text_rating_genres_cast_trailers_and_local_artwork()
    {
        var root = Demo();
        var provider = FixtureMetadataProvider.Load(root);

        var movie = (await provider.GetMovieAsync(91001, null, default))!;

        movie.Year.Should().Be(2003);
        movie.Overview.Should().StartWith("Two neighbours");
        movie.RuntimeMinutes.Should().Be(104);
        movie.ExternalIds.ImdbId.Should().Be("tt0091001");
        movie.Certifications.Should().Equal(new MetadataCertification("US", "PG-13"));
        movie.Genres.Select(genre => genre.Name).Should().Equal("Drama", "Romance");
        movie.Cast.Select(person => (person.PersonTmdbId, person.Name, person.Character, person.Order)).Should().Equal(
            (95001, "Mira Holt", "June", 0), (95002, "Bram Quill", "Ezra", 1));
        movie.Cast[0].Profile!.Path.Should().Be(Path.Combine(root, "artwork", "person-95001-profile.png"));
        movie.Cast[1].Profile.Should().BeNull("the referenced file does not exist");
        movie.Trailers.Should().Equal(new MetadataTrailer("Trailer", "YouTube", "LantRow1234"));
        movie.Artwork.Poster.Should().Be(new MetadataImageRef(MetadataImageOrigin.LocalFile, Path.Combine(root, "artwork", "movie-91001-poster.png"), MetadataImageKind.Poster));
        movie.Artwork.Backdrop!.Kind.Should().Be(MetadataImageKind.Backdrop);
        movie.Artwork.Logo!.Path.Should().EndWith("movie-91001-logo.png");
        (await provider.GetMovieAsync(424242, null, default)).Should().BeNull();
    }

    [Fact]
    public async Task SVG_logos_and_files_outside_the_fixture_folder_are_never_referenced()
    {
        var root = Demo();
        await File.WriteAllTextAsync(Path.Combine(root, "artwork", "movie-91002-logo.svg"), "<svg xmlns=\"http://www.w3.org/2000/svg\"/>");
        var outside = Path.Combine(Path.GetDirectoryName(root)!, "outside.png");
        await File.WriteAllBytesAsync(outside, [0x89, 0x50, 0x4E, 0x47]);
        _cleanup.Add(outside);
        var provider = FixtureMetadataProvider.Load(root);

        var movie = (await provider.GetMovieAsync(91002, null, default))!;

        movie.Artwork.Logo.Should().BeNull("an SVG logo is never accepted");
        movie.Artwork.Backdrop.Should().BeNull("'../outside.png' leaves the fixture folder");
        movie.Artwork.Poster.Should().NotBeNull();
        movie.Certifications.Should().Equal(new MetadataCertification("GB", "15"));
    }

    [Fact]
    public async Task Todays_tv_fixtures_give_a_show_with_its_single_known_season_and_episode()
    {
        var provider = FixtureMetadataProvider.Load(Demo());

        var show = (await provider.GetShowAsync(93001, null, default))!;
        var season = (await provider.GetSeasonAsync(93001, 1, null, default))!;

        show.Year.Should().Be(2020);
        show.EpisodeRuntimeMinutes.Should().Be(55);
        show.Certifications.Should().Equal(new MetadataCertification("US", "TV-MA"));
        show.Seasons.Select(entry => (entry.SeasonNumber, entry.EpisodeCount)).Should().Equal((1, 1));
        show.Artwork.Logo.Should().NotBeNull();
        season.Episodes.Should().Equal(new EpisodeMetadata(1, 1, null, "High Water", null, null, 55, null, null));
        (await provider.GetSeasonAsync(93001, 2, null, default)).Should().BeNull("partial show data: other seasons are simply unknown");
        (await provider.FindEpisodesByAirDateAsync(93001, new DateOnly(2020, 1, 1), null, default)).Should().BeEmpty();
    }

    [Fact]
    public async Task Extended_tv_fixtures_with_seasons_give_episodes_stills_air_dates_and_TVDB_lookups()
    {
        var root = Demo();
        var provider = FixtureMetadataProvider.Load(root);

        var show = (await provider.GetShowAsync(93002, null, default))!;
        var season = (await provider.GetSeasonAsync(93002, 1, null, default))!;
        var byTvdbShow = await provider.FindByExternalIdAsync(ExternalIdSource.Tvdb, "393002", null, default);
        var byTvdbEpisode = await provider.FindByExternalIdAsync(ExternalIdSource.Tvdb, "7930011", null, default);

        show.Status.Should().Be("Ended");
        show.ExternalIds.TvdbId.Should().Be(393002);
        show.Seasons.Select(entry => (entry.SeasonNumber, entry.EpisodeCount, entry.AirDate)).Should().Equal(
            (1, 2, new DateOnly(2018, 2, 1)), (2, 1, new DateOnly(2019, 2, 1)));
        season.Episodes[0].Should().Be(new EpisodeMetadata(1, 1, null, "Crease", "The first fold.", new DateOnly(2018, 2, 1), 24, null,
            new MetadataImageRef(MetadataImageOrigin.LocalFile, Path.Combine(root, "artwork", "tv-93002-s1e1.png"), MetadataImageKind.Still)));
        byTvdbShow.SingleShow.Should().Be(93002);
        byTvdbEpisode.Episodes.Should().Equal(new MetadataEpisodeRef(93002, 1, 1, null, "Crease"));
    }

    [Fact]
    public async Task Search_matches_normalized_titles_and_filters_by_exact_year()
    {
        var provider = FixtureMetadataProvider.Load(Demo());

        (await provider.SearchAsync(MetadataMediaKind.Movie, "the copper hour", 2015, null, default)).Select(result => result.TmdbId).Should().Equal(91002);
        (await provider.SearchAsync(MetadataMediaKind.Movie, "Copper Hour", 2016, null, default)).Should().BeEmpty();
        (await provider.SearchAsync(MetadataMediaKind.Show, "Saltmarsh", null, null, default)).Select(result => result.TmdbId).Should().Equal(93001);
        (await provider.SearchAsync(MetadataMediaKind.Movie, "Saltmarsh", null, null, default)).Should().BeEmpty("shows and movies are separate");
        (await MetadataSearch.FindConfidentAsync(provider, MetadataMediaKind.Movie, "The Copper Hour", 2014, "en-US", false, default))!
            .YearRelaxed.Should().BeTrue();
    }

    /******************************************************************
     *  Image reads
     ******************************************************************/

    [Fact]
    public async Task Only_existing_raster_files_inside_the_folder_are_served()
    {
        var root = Demo();
        var provider = FixtureMetadataProvider.Load(root);

        var poster = await provider.FetchImageAsync(new MetadataImageRef(MetadataImageOrigin.LocalFile, Path.Combine(root, "artwork", "tv-93001-poster.png"), MetadataImageKind.Poster), default);
        var gone = await provider.FetchImageAsync(new MetadataImageRef(MetadataImageOrigin.LocalFile, Path.Combine(root, "artwork", "gone.png"), MetadataImageKind.Poster), default);

        poster!.ContentType.Should().Be("image/png");
        gone.Should().BeNull();
        foreach (var bad in new[]
                 {
                     new MetadataImageRef(MetadataImageOrigin.Tmdb, "/remote.jpg", MetadataImageKind.Poster),
                     new MetadataImageRef(MetadataImageOrigin.LocalFile, Path.Combine(root, "..", "elsewhere.png"), MetadataImageKind.Poster),
                     new MetadataImageRef(MetadataImageOrigin.LocalFile, "/etc/hosts", MetadataImageKind.Poster),
                 })
        {
            (await FluentActions.Awaiting(() => provider.FetchImageAsync(bad, default)).Should().ThrowAsync<MetadataProviderException>())
                .Which.Kind.Should().Be(MetadataErrorKind.Permanent);
        }
    }

    [Fact]
    public async Task A_link_inside_the_folder_that_points_outside_it_is_refused()
    {
        if (OperatingSystem.IsWindows()) return; // creating symlinks needs privileges there
        var root = Demo();
        var outside = Path.Combine(Path.GetTempPath(), "snacks-secret-" + Guid.NewGuid() + ".png");
        await File.WriteAllBytesAsync(outside, [0x89, 0x50, 0x4E, 0x47]);
        _cleanup.Add(outside);
        var link = Path.Combine(root, "artwork", "link.png");
        File.CreateSymbolicLink(link, outside);
        var provider = FixtureMetadataProvider.Load(root);

        await FluentActions.Awaiting(() => provider.FetchImageAsync(new MetadataImageRef(MetadataImageOrigin.LocalFile, link, MetadataImageKind.Poster), default))
                           .Should().ThrowAsync<MetadataProviderException>();
    }

    [Fact]
    public async Task A_linked_artwork_folder_pointing_outside_the_fixture_folder_is_refused_while_a_linked_fixture_folder_itself_works()
    {
        if (OperatingSystem.IsWindows()) return; // creating symlinks needs privileges there
        var root = Demo();
        var elsewhere = Directory.CreateTempSubdirectory("snacks-private-").FullName;
        _cleanup.Add(elsewhere);
        foreach (var file in Directory.EnumerateFiles(Path.Combine(root, "artwork")))
            File.Move(file, Path.Combine(elsewhere, Path.GetFileName(file)));
        Directory.Delete(Path.Combine(root, "artwork"));
        Directory.CreateSymbolicLink(Path.Combine(root, "artwork"), elsewhere);
        var provider = FixtureMetadataProvider.Load(root);

        var movie = await provider.GetMovieAsync(91001, MetadataRequestOptions.Default, default);
        movie!.Artwork.Poster.Should().BeNull("artwork/ is a link to a folder outside the fixture folder");
        movie.Artwork.Backdrop.Should().BeNull();
        var linked = new MetadataImageRef(MetadataImageOrigin.LocalFile, Path.Combine(root, "artwork", "movie-91001-poster.png"), MetadataImageKind.Poster);
        (await FluentActions.Awaiting(() => provider.FetchImageAsync(linked, default)).Should().ThrowAsync<MetadataProviderException>())
            .Which.Kind.Should().Be(MetadataErrorKind.Permanent);

        // The fixture folder itself may be reached through a link (SNACKS_DEMO_FIXTURES pointing at a linked checkout).
        var intact = Demo();
        var alias = Path.Combine(Path.GetTempPath(), "snacks-linked-fixtures-" + Guid.NewGuid().ToString("N"));
        Directory.CreateSymbolicLink(alias, intact);
        _cleanup.Add(alias);
        var throughLink = FixtureMetadataProvider.Load(alias);
        var poster = (await throughLink.GetMovieAsync(91001, MetadataRequestOptions.Default, default))!.Artwork.Poster;
        poster.Should().NotBeNull();
        (await throughLink.FetchImageAsync(poster!, default))!.Bytes.Should().NotBeEmpty();
    }

    [Fact]
    public void Fixture_files_may_sit_directly_in_the_folder_and_bad_json_is_reported()
    {
        var flat = Directory.CreateTempSubdirectory("snacks-flat-fixtures-").FullName;
        _cleanup.Add(flat);
        File.WriteAllText(Path.Combine(flat, "movies.json"), """[{"tmdbId":1,"type":"movie","title":"Only One","year":2001}]""");

        FixtureMetadataProvider.Load(flat).MovieCount.Should().Be(1);

        File.WriteAllText(Path.Combine(flat, "tv.json"), "{ not json");
        FluentActions.Invoking(() => FixtureMetadataProvider.Load(flat)).Should().Throw<InvalidDataException>().WithMessage("*tv.json*");

        var empty = Directory.CreateTempSubdirectory("snacks-empty-fixtures-").FullName;
        _cleanup.Add(empty);
        FluentActions.Invoking(() => FixtureMetadataProvider.Load(empty)).Should().Throw<InvalidDataException>();
    }

    [Fact]
    public void The_selector_reloads_fixtures_when_a_file_changes()
    {
        var root = Demo();
        DemoOn(root);
        using var tmdb = new TmdbHarness(TmdbRoutes.Standard);
        var selector = new MetadataProviderSelector(tmdb.Provider, tmdb.Settings);

        var first = (FixtureMetadataProvider)selector.Select().Provider!;
        selector.Select().Provider.Should().BeSameAs(first);

        var movies = Path.Combine(root, "fixtures", "movies.json");
        File.WriteAllText(movies, """[{"tmdbId":5,"type":"movie","title":"Replaced","year":2020}]""");
        File.SetLastWriteTimeUtc(movies, DateTime.UtcNow.AddMinutes(1));

        var second = (FixtureMetadataProvider)selector.Select().Provider!;
        second.Should().NotBeSameAs(first);
        second.MovieCount.Should().Be(1);
        tmdb.Handler.Count.Should().Be(0);
    }
}
