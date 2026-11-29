using System.Net;
using System.Net.Http.Headers;
using FluentAssertions;
using Snacks.MediaServer.Catalog.Providers;
using Snacks.MediaServer.Catalog.Providers.Tmdb;
using Snacks.Models;
using Xunit;

namespace Snacks.Tests.MediaServer.Catalog;

/// <summary>
///     TMDB client against recorded-shape responses (synthetic titles): parsing of every appended part, language
///     fallbacks, logo/artwork selection, error classification, caching and credentials. No network.
/// </summary>
[Collection("EnvConfigOverrides")]
public sealed class TmdbMetadataProviderTests
{
    /******************************************************************
     *  Movies
     ******************************************************************/

    [Fact]
    public async Task Movie_details_parse_text_ids_collection_genres_keywords_and_certifications()
    {
        using var tmdb = new TmdbHarness(TmdbRoutes.Standard);

        var movie = (await tmdb.Provider.GetMovieAsync(9001, null, default))!;

        movie.TmdbId.Should().Be(9001);
        movie.Title.Should().Be("Harbor Lights");
        movie.OriginalTitle.Should().Be("Harbor Lights");
        movie.OriginalLanguage.Should().Be("en");
        movie.Tagline.Should().Be("Some lights should stay dark.");
        movie.Overview.Should().StartWith("A lighthouse keeper");
        movie.ReleaseDate.Should().Be(new DateOnly(1984, 9, 14));
        movie.Year.Should().Be(1984);
        movie.RuntimeMinutes.Should().Be(118);
        movie.CommunityRating.Should().Be(7.4);
        movie.Studio.Should().Be("Synthetic Pictures");
        movie.CollectionTmdbId.Should().Be(77001);
        movie.ExternalIds.ImdbId.Should().Be("tt0009001");
        movie.Genres.Select(genre => genre.Name).Should().Equal("Drama", "Mystery");
        movie.Keywords.Should().Equal(new MetadataKeyword(3001, "lighthouse"), new MetadataKeyword(3002, "ledger"));
        movie.Certifications.Should().BeEquivalentTo([
            new MetadataCertification("US", "PG-13"), new MetadataCertification("GB", "12A"), new MetadataCertification("DE", "12")],
            "empty certifications and unsupported countries (JP) are dropped");
        movie.Language.Should().Be("en-US");
    }

    [Fact]
    public async Task Movie_cast_is_the_top_30_by_billing_order_and_crew_keeps_only_directors_and_writers()
    {
        using var tmdb = new TmdbHarness(TmdbRoutes.Standard);

        var movie = (await tmdb.Provider.GetMovieAsync(9001, null, default))!;

        movie.Cast.Should().HaveCount(MetadataLimits.MaxCast);
        movie.Cast.Select(person => person.Order).Should().BeInAscendingOrder().And.StartWith(0);
        movie.Cast[0].Should().Be(new MetadataCastMember(500000, "Ada Vance", "Character 0", 0,
            new MetadataImageRef(MetadataImageOrigin.Tmdb, "/castprofile00.jpg", MetadataImageKind.Profile)));
        movie.Cast[3].Profile.Should().BeNull("a cast member without a profile path has none");
        movie.Cast.Should().NotContain(person => person.PersonTmdbId == 0 || person.Name.Trim().Length == 0);

        movie.Crew.Select(person => (person.Name, person.Job)).Should().Equal(
            ("Opal Draycott", "Director"), ("Lev Harrow", "Screenplay"), ("Mae Sutter", "Writer"), ("Opal Draycott", "Writer"));
        movie.Crew.Select(person => person.Order).Should().Equal(0, 1, 2, 3);
    }

    [Fact]
    public async Task Movie_trailers_are_valid_YouTube_trailers_and_teasers_official_trailers_first()
    {
        using var tmdb = new TmdbHarness(TmdbRoutes.Standard);

        var movie = (await tmdb.Provider.GetMovieAsync(9001, null, default))!;

        movie.Trailers.Select(trailer => trailer.Key).Should().Equal("Trai1234567", "DeTr1234567", "Teas1234567", "FanT1234567");
        movie.Trailers.Should().OnlyContain(trailer => trailer.Site == "YouTube");
        movie.Trailers[0].Name.Should().Be("Official Trailer");
    }

    [Fact]
    public async Task Movie_request_appends_every_part_with_language_image_and_video_fallbacks_and_a_v3_key_in_the_query()
    {
        using var tmdb = new TmdbHarness(TmdbRoutes.Standard);

        await tmdb.Provider.GetMovieAsync(9001, null, default);

        var request = tmdb.Handler.Requests.Single();
        request.Url.Should().StartWith("https://api.themoviedb.org/3/movie/9001?");
        request.Url.Should().Contain("append_to_response=credits,videos,release_dates,images,keywords,external_ids")
                   .And.Contain("language=en-US")
                   .And.Contain("include_image_language=en,null")
                   .And.Contain("include_video_language=en,null")
                   .And.Contain("api_key=" + TmdbHarness.V3Key);
        request.Authorization.Should().BeNull();
    }

    [Fact]
    public async Task A_v4_token_goes_in_the_bearer_header_and_never_in_the_url()
    {
        using var tmdb = new TmdbHarness(TmdbRoutes.Standard, key: "Bearer " + TmdbHarness.V4Token);

        await tmdb.Provider.GetMovieAsync(9001, null, default);

        var request = tmdb.Handler.Requests.Single();
        request.Authorization.Should().Be("Bearer " + TmdbHarness.V4Token);
        request.Url.Should().NotContain("api_key").And.NotContain("synthetic-read-access-token");
    }

    [Fact]
    public async Task Without_a_key_of_your_own_the_built_in_token_goes_in_the_bearer_header()
    {
        using var tmdb = new TmdbHarness(TmdbRoutes.Standard, key: "");
        tmdb.Provider.BuiltInToken = TmdbHarness.BuiltInToken;
        tmdb.Integrations.Tmdb = new TmdbIntegration { Enabled = false, ApiKey = "" };

        tmdb.Provider.Availability.Should().Be(TmdbAvailability.Ready, "the media server works out of the box");
        (await tmdb.Provider.GetMovieAsync(9001, null, default))!.Title.Should().Be("Harbor Lights");

        var request = tmdb.Handler.Requests.Single();
        request.Authorization.Should().Be("Bearer " + TmdbHarness.BuiltInToken);
        request.Url.Should().NotContain("api_key").And.NotContain("synthetic-built-in-token");
        tmdb.Provider.UsesBuiltInCredential.Should().BeTrue();

        // A key of your own takes over.
        tmdb.Integrations.Tmdb = new TmdbIntegration { Enabled = false, ApiKey = TmdbHarness.V3Key };
        tmdb.Provider.UsesBuiltInCredential.Should().BeFalse();
        await tmdb.Provider.GetMovieAsync(9001, MetadataRequestOptions.Refresh, default);
        tmdb.Handler.Requests.Last().Authorization.Should().BeNull();
        tmdb.Handler.Requests.Last().Url.Should().Contain("api_key=" + TmdbHarness.V3Key);
    }

    /******************************************************************
     *  Artwork selection
     ******************************************************************/

    [Fact]
    public async Task Artwork_prefers_textless_backdrops_and_PNG_logos_never_SVG()
    {
        using var tmdb = new TmdbHarness(TmdbRoutes.Standard);

        var artwork = (await tmdb.Provider.GetMovieAsync(9001, null, default))!.Artwork;

        artwork.Poster!.Path.Should().Be("/detailposter.jpg");
        artwork.Backdrop!.Path.Should().Be("/backdrop-textless-best.jpg", "the best textless backdrop wins over a better-voted English one");
        artwork.Backdrop.Width.Should().Be(3840);
        artwork.Logo!.Path.Should().Be("/logo-en.png", "the better-voted English logo is an SVG and SVG is never accepted");
        artwork.Logo.Language.Should().Be("en");
        artwork.Logo.Kind.Should().Be(MetadataImageKind.Logo);
    }

    [Theory]
    [InlineData("de-DE", "/logo-de.png")]
    [InlineData("fr-FR", "/logo-fr.png")]
    [InlineData("ja-JP", "/logo-textless.png")]
    [InlineData("en-GB", "/logo-en.png")]
    public void Logo_language_order_is_metadata_language_then_textless_then_English(string language, string expected)
    {
        var images = new TmdbImagesWire
        {
            Logos =
            [
                new TmdbImageWire { FilePath = "/logo-en.png", Language = "en", VoteAverage = 9 },
                new TmdbImageWire { FilePath = "/logo-en-best.svg", Language = "en", VoteAverage = 10 },
                new TmdbImageWire { FilePath = "/logo-textless.png", Language = null, VoteAverage = 1 },
                new TmdbImageWire { FilePath = "/logo-de.svg", Language = "de", VoteAverage = 10 },
                new TmdbImageWire { FilePath = "/logo-de.png", Language = "de", VoteAverage = 2 },
                new TmdbImageWire { FilePath = "/logo-fr.png", Language = "fr", VoteAverage = 3 },
            ],
        };

        TmdbMapper.Artwork(null, null, images, language).Logo!.Path.Should().Be(expected);
    }

    [Fact]
    public void Only_SVG_logos_mean_no_logo_and_unsafe_paths_are_dropped()
    {
        var images = new TmdbImagesWire
        {
            Logos     = [new TmdbImageWire { FilePath = "/only.svg", Language = "en" }, new TmdbImageWire { FilePath = "https://evil.example/x.png", Language = "en" }],
            Backdrops = [new TmdbImageWire { FilePath = "/../escape.jpg" }],
        };

        var artwork = TmdbMapper.Artwork("/poster.svg", "/b.jpg?x=1", images, "en-US");

        artwork.Should().Be(MetadataArtwork.None);
    }

    [Theory]
    [InlineData("/abc_DEF-123.jpg", true)]
    [InlineData("/abc.png", true)]
    [InlineData("/abc.webp", true)]
    [InlineData("/abc.svg", false)]
    [InlineData("/abc.SVG", false)]
    [InlineData("/../abc.jpg", false)]
    [InlineData("//evil.example/abc.jpg", false)]
    [InlineData("https://evil.example/abc.jpg", false)]
    [InlineData("/abc.jpg?size=1", false)]
    [InlineData("abc.jpg", false)]
    [InlineData(null, false)]
    public void Image_paths_are_single_raster_file_names(string? path, bool valid)
        => TmdbImages.IsValidPath(path).Should().Be(valid);

    [Fact]
    public void Image_urls_are_https_image_tmdb_org_with_a_known_size_only()
    {
        TmdbImages.Url("/abc.jpg", "w780").ToString().Should().Be("https://image.tmdb.org/t/p/w780/abc.jpg");
        FluentActions.Invoking(() => TmdbImages.Url("/abc.svg", "original")).Should().Throw<ArgumentException>();
        FluentActions.Invoking(() => TmdbImages.Url("@evil.example/abc.jpg", "original")).Should().Throw<ArgumentException>();
        FluentActions.Invoking(() => TmdbImages.Url("/abc.jpg", "w9999")).Should().Throw<ArgumentException>();
        TmdbImages.IsValidLogoPath("/logo.png").Should().BeTrue();
        TmdbImages.IsValidLogoPath("/logo.jpg").Should().BeFalse("title logos must be transparent PNGs");
    }

    /******************************************************************
     *  Shows, seasons, find
     ******************************************************************/

    [Fact]
    public async Task Show_details_parse_aggregate_credits_creators_ratings_seasons_and_external_ids()
    {
        using var tmdb = new TmdbHarness(TmdbRoutes.Standard);

        var show = (await tmdb.Provider.GetShowAsync(7001, null, default))!;

        show.Title.Should().Be("Quiet Meridian");
        show.Year.Should().Be(2019, "a show's year is its first-air year");
        show.FirstAirDate.Should().Be(new DateOnly(2019, 3, 4));
        show.Status.Should().Be("Returning Series");
        show.InProduction.Should().BeTrue();
        show.EpisodeRuntimeMinutes.Should().Be(52);
        show.Studio.Should().Be("Synthetic Network");
        show.ExternalIds.Should().Be(new MetadataExternalIds("tt0007001", 371001));
        show.Seasons.Select(season => (season.SeasonNumber, season.EpisodeCount)).Should().Equal((0, 2), (1, 12), (2, 12));
        show.Seasons[1].Poster!.Path.Should().Be("/s1.jpg");
        show.Keywords.Select(keyword => keyword.Name).Should().Equal("radio", "ghost town");
        show.Certifications.Should().BeEquivalentTo([
            new MetadataCertification("US", "TV-14"), new MetadataCertification("GB", "15"), new MetadataCertification("DE", "12")]);
        show.Cast.Select(person => (person.Name, person.Character)).Should().Equal(
            ("Tamsin Ardley", "Captain Rhys"), ("Oskar Feld", null), ("Liesl Moran", "Dr. Kade"));
        show.Crew.Select(person => (person.Name, person.Job)).Should().Equal(
            ("Ilse Marrow", "Creator"), ("Wendell Price", "Director"), ("Hollis Grey", "Director"), ("Wendell Price", "Writer"));
        show.Artwork.Logo!.Path.Should().Be("/show-logo.png");
        show.Artwork.Backdrop!.Path.Should().Be("/show-backdrop-textless.jpg");
        show.Trailers.Should().Equal(new MetadataTrailer("Season 1 Trailer", "YouTube", "Show1234567"));

        var request = tmdb.Handler.Requests.Single();
        request.Url.Should().StartWith("https://api.themoviedb.org/3/tv/7001?")
                   .And.Contain("append_to_response=aggregate_credits,content_ratings,images,videos,keywords,external_ids");
    }

    [Fact]
    public async Task Season_details_parse_episode_titles_overviews_stills_air_dates_and_runtimes()
    {
        using var tmdb = new TmdbHarness(TmdbRoutes.Standard);

        var season = (await tmdb.Provider.GetSeasonAsync(7001, 1, null, default))!;

        season.ShowTmdbId.Should().Be(7001);
        season.SeasonNumber.Should().Be(1);
        season.TmdbId.Should().Be(80001);
        season.Poster!.Path.Should().Be("/s1.jpg");
        season.Episodes.Should().HaveCount(3);
        season.Episodes[0].Should().Be(new EpisodeMetadata(1, 1, 81001, "Dead Air", "The crew hears the first signal.", new DateOnly(2019, 3, 4), 52, 7.5,
            new MetadataImageRef(MetadataImageOrigin.Tmdb, "/s1e1.jpg", MetadataImageKind.Still)));
        season.Episodes[2].Overview.Should().BeNull();
        season.Episodes[2].RuntimeMinutes.Should().BeNull();
        season.Episodes[2].Still.Should().BeNull();
        tmdb.Handler.Requests.Single().PathAndQuery.Should().StartWith("/3/tv/7001/season/1?language=en-US");
    }

    [Fact]
    public async Task A_missing_season_is_null_not_an_error()
    {
        using var tmdb = new TmdbHarness(TmdbRoutes.Standard);

        (await tmdb.Provider.GetSeasonAsync(7001, 9, null, default)).Should().BeNull();
        (await tmdb.Provider.GetMovieAsync(424242, null, default)).Should().BeNull();
    }

    [Fact]
    public async Task Find_translates_IMDb_and_TVDB_title_and_episode_ids()
    {
        using var tmdb = new TmdbHarness(TmdbRoutes.Standard);

        var movie = await tmdb.Provider.FindByExternalIdAsync(ExternalIdSource.Imdb, "tt0009001", null, default);
        var show = await tmdb.Provider.FindByExternalIdAsync(ExternalIdSource.Tvdb, "371001", null, default);
        var episode = await tmdb.Provider.FindByExternalIdAsync(ExternalIdSource.Tvdb, "9100002", null, default);

        movie.SingleMovie.Should().Be(9001);
        movie.ShowTmdbIds.Should().BeEmpty();
        show.SingleShow.Should().Be(7001);
        episode.Episodes.Should().Equal(new MetadataEpisodeRef(7001, 1, 2, 81002, "Carrier Wave"));
        tmdb.Handler.Requests.Select(request => request.PathAndQuery).Should().Contain(path => path.StartsWith("/3/find/tt0009001?external_source=imdb_id"))
            .And.Contain(path => path.StartsWith("/3/find/371001?external_source=tvdb_id"));

        await FluentActions.Awaiting(() => tmdb.Provider.FindByExternalIdAsync(ExternalIdSource.Imdb, "../movie/1", null, default))
                           .Should().ThrowAsync<MetadataProviderException>().Where(ex => ex.Kind == MetadataErrorKind.Permanent);
    }

    [Fact]
    public async Task Episodes_are_found_by_air_date_through_the_season_air_windows()
    {
        using var tmdb = new TmdbHarness(TmdbRoutes.Standard);

        var single = await tmdb.Provider.FindEpisodesByAirDateAsync(7001, new DateOnly(2019, 3, 11), null, default);
        var twoSameDay = await tmdb.Provider.FindEpisodesByAirDateAsync(7001, new DateOnly(2021, 9, 17), null, default);
        var none = await tmdb.Provider.FindEpisodesByAirDateAsync(7001, new DateOnly(2030, 1, 1), null, default);

        single.Should().Equal(new MetadataEpisodeRef(7001, 1, 2, 81002, "Carrier Wave"));
        twoSameDay.Select(episode => episode.EpisodeNumber).Should().Equal(2, 3);
        none.Should().BeEmpty();
        tmdb.Handler.Requests.Count(request => request.PathAndQuery.StartsWith("/3/tv/7001?")).Should().Be(1, "show details are fetched once and cached");
    }

    [Fact]
    public void Air_date_candidates_are_the_started_season_the_next_one_and_specials()
    {
        IReadOnlyList<MetadataSeasonSummary> seasons =
        [
            new(0, null, null, null, new DateOnly(2018, 1, 1), 2, null),
            new(1, null, null, null, new DateOnly(2019, 1, 1), 10, null),
            new(2, null, null, null, new DateOnly(2020, 1, 1), 10, null),
            new(3, null, null, null, null, 10, null),
        ];

        TmdbMetadataProvider.AirDateCandidateSeasons(seasons, new DateOnly(2019, 6, 1)).Should().Equal(1, 2, 0);
        TmdbMetadataProvider.AirDateCandidateSeasons(seasons, new DateOnly(2017, 6, 1)).Should().Equal(1, 0);
    }

    /******************************************************************
     *  Language fallbacks
     ******************************************************************/

    [Fact]
    public async Task A_missing_translation_falls_back_to_English_text_but_keeps_the_localized_title_and_logo()
    {
        using var tmdb = new TmdbHarness(TmdbRoutes.Standard, language: "de-DE");

        var movie = (await tmdb.Provider.GetMovieAsync(9001, null, default))!;

        movie.Title.Should().Be("Hafenlichter");
        movie.Overview.Should().Be("A lighthouse keeper finds a ledger that should not exist.");
        movie.Tagline.Should().Be("Some lights should stay dark.");
        movie.Language.Should().Be("de-DE");
        movie.Artwork.Logo!.Path.Should().Be("/logo-de.png");
        movie.Trailers[0].Key.Should().Be("DeTr1234567", "official trailers in the metadata language come first");

        var requests = tmdb.Handler.Requests.Select(request => request.PathAndQuery).ToList();
        requests.Should().HaveCount(2);
        requests[0].Should().Contain("language=de-DE").And.Contain("include_image_language=de,null,en").And.Contain("include_video_language=de,en,null");
        requests[1].Should().StartWith("/3/movie/9001?language=en-US").And.NotContain("append_to_response");
    }

    [Fact]
    public async Task Season_episodes_without_a_translation_get_English_titles_and_overviews()
    {
        using var tmdb = new TmdbHarness(TmdbRoutes.Standard, language: "de-DE");

        var season = (await tmdb.Provider.GetSeasonAsync(7001, 1, null, default))!;

        season.Name.Should().Be("Staffel 1");
        season.Overview.Should().Be("The first broadcast.");
        season.Episodes.Select(episode => episode.Title).Should().Equal("Funkstille", "Carrier Wave", "Rauschen");
        season.Episodes.Select(episode => episode.Overview).Should().Equal(
            "The crew hears the first signal.", "Eine zweite Stimme antwortet.", "Nur Rauschen.");
    }

    [Theory]
    [InlineData("Episode 5", true)]
    [InlineData("Folge 12", true)]
    [InlineData("Épisode 3", true)]
    [InlineData("Episode Five", false)]
    [InlineData("The Episode 5 Problem", false)]
    public void Placeholder_episode_titles_are_recognized(string title, bool placeholder)
        => TmdbMetadataProvider.IsPlaceholderEpisodeTitle(title).Should().Be(placeholder);

    /******************************************************************
     *  Errors
     ******************************************************************/

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError, MetadataErrorKind.Transient)]
    [InlineData(HttpStatusCode.BadGateway, MetadataErrorKind.Transient)]
    [InlineData(HttpStatusCode.RequestTimeout, MetadataErrorKind.Transient)]
    [InlineData(HttpStatusCode.BadRequest, MetadataErrorKind.Permanent)]
    [InlineData(HttpStatusCode.UnprocessableEntity, MetadataErrorKind.Permanent)]
    [InlineData(HttpStatusCode.Unauthorized, MetadataErrorKind.Configuration)]
    [InlineData(HttpStatusCode.Forbidden, MetadataErrorKind.Configuration)]
    public async Task Http_failures_are_classified(HttpStatusCode status, MetadataErrorKind kind)
    {
        using var tmdb = new TmdbHarness(_ => Responses.Status(status));

        var failure = await FluentActions.Awaiting(() => tmdb.Provider.GetMovieAsync(9001, null, default))
                                         .Should().ThrowAsync<MetadataProviderException>();

        failure.Which.Kind.Should().Be(kind);
        failure.Which.StatusCode.Should().Be((int)status);
        failure.Which.Provider.Should().Be("tmdb");
        failure.Which.InnerException.Should().BeNull();
    }

    [Fact]
    public async Task A_429_with_retry_after_is_transient_and_carries_the_delay()
    {
        using var tmdb = new TmdbHarness(_ =>
        {
            var response = Responses.Status(HttpStatusCode.TooManyRequests);
            response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(120));
            return response;
        });

        var failure = await FluentActions.Awaiting(() => tmdb.Provider.SearchAsync(MetadataMediaKind.Movie, "Harbor Lights", 1984, null, default))
                                         .Should().ThrowAsync<MetadataProviderException>();
        failure.Which.Kind.Should().Be(MetadataErrorKind.Transient);
        failure.Which.RetryAfter.Should().BeGreaterThan(TimeSpan.FromSeconds(100));

        // The shared cooldown now refuses further requests without sending them.
        var cooling = await FluentActions.Awaiting(() => tmdb.Provider.SearchAsync(MetadataMediaKind.Movie, "Other", null, null, default))
                                         .Should().ThrowAsync<MetadataProviderException>();
        cooling.Which.Kind.Should().Be(MetadataErrorKind.Transient);
        cooling.Which.RetryAfter.Should().BeGreaterThan(TimeSpan.FromSeconds(100));
        tmdb.Handler.Count.Should().Be(1);
        tmdb.Limiter.CooldownRemaining(TmdbMetadataProvider.ApiProviderKey).Should().BeGreaterThan(TimeSpan.Zero);
    }

    [Fact]
    public async Task Timeouts_network_errors_and_unreadable_or_oversized_bodies_are_classified()
    {
        using (var timeout = new TmdbHarness(new RecordingHandler((_, _) => throw new TaskCanceledException("timed out", new TimeoutException()))))
        {
            (await FluentActions.Awaiting(() => timeout.Provider.GetMovieAsync(9001, null, default)).Should().ThrowAsync<MetadataProviderException>())
                .Which.Kind.Should().Be(MetadataErrorKind.Transient);
        }
        using (var network = new TmdbHarness(new RecordingHandler((_, _) => throw new HttpRequestException("connection refused"))))
        {
            (await FluentActions.Awaiting(() => network.Provider.GetMovieAsync(9001, null, default)).Should().ThrowAsync<MetadataProviderException>())
                .Which.Kind.Should().Be(MetadataErrorKind.Transient);
            network.Handler.Count.Should().Be(3, "the limiter retries network errors twice");
        }
        using (var malformed = new TmdbHarness(_ => Responses.Json("{\"id\": 9001, \"title\": ")))
        {
            (await FluentActions.Awaiting(() => malformed.Provider.GetMovieAsync(9001, null, default)).Should().ThrowAsync<MetadataProviderException>())
                .Which.Kind.Should().Be(MetadataErrorKind.Permanent);
        }
        using (var wrongTitle = new TmdbHarness(_ => Responses.Json("{\"id\": 1}")))
        {
            (await FluentActions.Awaiting(() => wrongTitle.Provider.GetMovieAsync(9001, null, default)).Should().ThrowAsync<MetadataProviderException>())
                .Which.Kind.Should().Be(MetadataErrorKind.Permanent);
        }
        using (var oversized = new TmdbHarness(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new HugeContent(MetadataLimits.MaxJsonBytes + 1L) }))
        {
            (await FluentActions.Awaiting(() => oversized.Provider.GetMovieAsync(9001, null, default)).Should().ThrowAsync<MetadataProviderException>())
                .Which.Kind.Should().Be(MetadataErrorKind.Permanent);
        }
    }

    [Fact]
    public async Task A_rejected_key_pauses_TMDB_until_the_key_changes_and_is_not_hammered()
    {
        var reject = true;
        using var tmdb = new TmdbHarness(request => reject ? Responses.Status(HttpStatusCode.Unauthorized) : TmdbRoutes.Standard(request));

        await FluentActions.Awaiting(() => tmdb.Provider.GetMovieAsync(9001, null, default)).Should().ThrowAsync<MetadataProviderException>();
        tmdb.Provider.Availability.Should().Be(TmdbAvailability.CredentialsRejected);

        await FluentActions.Awaiting(() => tmdb.Provider.GetMovieAsync(9001, null, default)).Should().ThrowAsync<MetadataProviderException>()
                           .Where(ex => ex.Kind == MetadataErrorKind.Configuration);
        tmdb.Handler.Count.Should().Be(1, "a rejected key's answer is remembered briefly instead of being retried at once");

        reject = false;
        tmdb.Integrations.Tmdb = new TmdbIntegration { Enabled = true, ApiKey = "fedcba9876543210fedcba9876543210" };
        tmdb.Provider.Availability.Should().Be(TmdbAvailability.Ready);
        (await tmdb.Provider.GetMovieAsync(9001, null, default))!.Title.Should().Be("Harbor Lights");
    }

    [Fact]
    public async Task A_rejected_built_in_token_asks_for_a_key_of_your_own()
    {
        using var tmdb = new TmdbHarness(_ => Responses.Status(HttpStatusCode.Unauthorized), key: "");
        tmdb.Provider.BuiltInToken = TmdbHarness.BuiltInToken;

        (await FluentActions.Awaiting(() => tmdb.Provider.GetMovieAsync(9001, null, default)).Should().ThrowAsync<MetadataProviderException>())
            .Which.Message.Should().Be("Snacks' built-in TMDB key was rejected. Enter your own key under Settings → Connections → TMDb.");
        tmdb.Provider.Availability.Should().Be(TmdbAvailability.CredentialsRejected);
        var selection = new MetadataProviderSelector(tmdb.Provider, tmdb.Settings).Select();
        selection.State.Should().Be(MetadataProviderState.CredentialsRejected);
        selection.Message.Should().Be("Snacks' built-in TMDB key was rejected. Enter your own key under Settings → Connections → TMDb.");

        // A rejected key of your own keeps its own message.
        tmdb.Integrations.Tmdb = new TmdbIntegration { Enabled = true, ApiKey = TmdbHarness.V3Key };
        (await FluentActions.Awaiting(() => tmdb.Provider.GetMovieAsync(9001, null, default)).Should().ThrowAsync<MetadataProviderException>())
            .Which.Message.Should().Be("TMDB rejected the configured API key. Check it under Settings → Integrations.");
        new MetadataProviderSelector(tmdb.Provider, tmdb.Settings).Select().Message
            .Should().Be("TMDB rejected the API key under Settings → Integrations; matching is paused until it is fixed.");
    }

    [Fact]
    public async Task An_unusable_key_of_your_own_sends_nothing_and_is_never_swapped_for_the_built_in_token()
    {
        using var tmdb = new TmdbHarness(TmdbRoutes.Standard, key: "two words");
        tmdb.Provider.BuiltInToken = TmdbHarness.BuiltInToken;

        tmdb.Provider.Availability.Should().Be(TmdbAvailability.NotConfigured);
        (await FluentActions.Awaiting(() => tmdb.Provider.GetShowAsync(7001, null, default)).Should().ThrowAsync<MetadataProviderException>())
            .Which.Kind.Should().Be(MetadataErrorKind.Configuration);
        tmdb.Handler.Count.Should().Be(0);
    }

    [Fact]
    public async Task Turned_off_in_the_media_server_settings_nothing_is_sent_not_even_images()
    {
        using var tmdb = new TmdbHarness(TmdbRoutes.Standard);
        tmdb.Provider.BuiltInToken = TmdbHarness.BuiltInToken;
        var settings = tmdb.Settings.Current.Clone();
        settings.FetchTmdbMetadata = false;
        tmdb.Settings.Save(settings);

        tmdb.Provider.Availability.Should().Be(TmdbAvailability.Disabled);
        var calls = new Func<Task>[]
        {
            () => tmdb.Provider.SearchAsync(MetadataMediaKind.Movie, "Harbor Lights", 1984, null, default),
            () => tmdb.Provider.GetMovieAsync(9001, null, default),
            () => tmdb.Provider.GetShowAsync(7001, null, default),
            () => tmdb.Provider.GetSeasonAsync(7001, 1, null, default),
            () => tmdb.Provider.FetchImageAsync(TmdbImages.Ref("/poster.jpg", MetadataImageKind.Poster)!, default),
        };
        foreach (var call in calls)
            (await FluentActions.Awaiting(call).Should().ThrowAsync<MetadataProviderException>())
                .Which.Message.Should().Be("TMDB is turned off in the media server settings.");
        tmdb.Handler.Count.Should().Be(0);
    }

    [Fact]
    public async Task A_canceled_caller_gets_OperationCanceledException()
    {
        using var tmdb = new TmdbHarness(TmdbRoutes.Standard);
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();

        await FluentActions.Awaiting(() => tmdb.Provider.GetMovieAsync(9001, null, canceled.Token)).Should().ThrowAsync<OperationCanceledException>();
        await FluentActions.Awaiting(() => tmdb.Provider.FetchImageAsync(TmdbImages.Ref("/a.jpg", MetadataImageKind.Poster)!, canceled.Token))
                           .Should().ThrowAsync<OperationCanceledException>();
        tmdb.Handler.Count.Should().Be(0);
    }

    [Fact]
    public async Task A_caller_that_stops_waiting_does_not_cancel_the_shared_fetch()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var tmdb = new TmdbHarness(new RecordingHandler(async (request, _) => { await release.Task; return TmdbRoutes.Standard(request); }));
        using var impatient = new CancellationTokenSource();

        var first = tmdb.Provider.GetMovieAsync(9001, null, impatient.Token);
        var second = tmdb.Provider.GetMovieAsync(9001, null, default);
        impatient.Cancel();
        await FluentActions.Awaiting(() => first).Should().ThrowAsync<OperationCanceledException>();
        release.SetResult();

        (await second)!.TmdbId.Should().Be(9001);
        tmdb.Handler.Count.Should().Be(1);
    }

    /******************************************************************
     *  Cache
     ******************************************************************/

    [Fact]
    public async Task Responses_are_cached_and_concurrent_reads_share_one_request()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var tmdb = new TmdbHarness(new RecordingHandler(async (request, _) => { await release.Task; return TmdbRoutes.Standard(request); }));

        var reads = Enumerable.Range(0, 5).Select(_ => tmdb.Provider.GetShowAsync(7001, null, default)).ToList();
        release.SetResult();
        await Task.WhenAll(reads);
        await tmdb.Provider.GetShowAsync(7001, null, default);

        tmdb.Handler.Count.Should().Be(1);
        reads.Should().OnlyContain(read => read.Result!.TmdbId == 7001);
    }

    [Fact]
    public async Task Refresh_bypasses_the_cache_and_its_answer_replaces_the_cached_one()
    {
        var overview = "First overview.";
        using var tmdb = new TmdbHarness(_ => Responses.Json($"{{\"id\":7001,\"name\":\"Quiet Meridian\",\"overview\":\"{overview}\"}}"));

        (await tmdb.Provider.GetShowAsync(7001, null, default))!.Overview.Should().Be("First overview.");
        overview = "Corrected overview.";
        (await tmdb.Provider.GetShowAsync(7001, null, default))!.Overview.Should().Be("First overview.", "a normal read is served from the cache");
        (await tmdb.Provider.GetShowAsync(7001, MetadataRequestOptions.Refresh, default))!.Overview.Should().Be("Corrected overview.");
        (await tmdb.Provider.GetShowAsync(7001, null, default))!.Overview.Should().Be("Corrected overview.");

        tmdb.Handler.Count.Should().Be(2);
    }

    [Fact]
    public async Task Different_languages_are_cached_separately()
    {
        using var tmdb = new TmdbHarness(TmdbRoutes.Standard);

        await tmdb.Provider.GetSeasonAsync(7001, 1, new MetadataRequestOptions { Language = "en-US" }, default);
        await tmdb.Provider.GetSeasonAsync(7001, 1, new MetadataRequestOptions { Language = "de-de" }, default);
        await tmdb.Provider.GetSeasonAsync(7001, 1, new MetadataRequestOptions { Language = "de-DE" }, default);

        tmdb.Handler.Requests.Select(request => Responses.Query(new HttpRequestMessage(HttpMethod.Get, request.Url), "language"))
            .Should().Equal("en-US", "de-DE");
    }

    /******************************************************************
     *  Images
     ******************************************************************/

    [Fact]
    public async Task Images_are_fetched_only_from_image_tmdb_org_at_the_size_for_their_kind()
    {
        byte[] png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3];
        using var tmdb = new TmdbHarness(_ => Responses.Image(png, "image/png"));

        var poster = await tmdb.Provider.FetchImageAsync(TmdbImages.Ref("/poster.jpg", MetadataImageKind.Poster)!, default);
        await tmdb.Provider.FetchImageAsync(TmdbImages.Ref("/logo.png", MetadataImageKind.Logo)!, default);
        await tmdb.Provider.FetchImageAsync(TmdbImages.Ref("/face.jpg", MetadataImageKind.Profile)!, default);
        await tmdb.Provider.FetchImageAsync(TmdbImages.Ref("/wide.jpg", MetadataImageKind.Backdrop)!, default);

        poster!.Bytes.Should().Equal(png);
        poster.ContentType.Should().Be("image/png");
        tmdb.Handler.Requests.Select(request => request.Url).Should().Equal(
            "https://image.tmdb.org/t/p/w780/poster.jpg", "https://image.tmdb.org/t/p/original/logo.png",
            "https://image.tmdb.org/t/p/h632/face.jpg", "https://image.tmdb.org/t/p/original/wide.jpg");
        tmdb.Handler.Requests.Should().OnlyContain(request => request.Authorization == null && !request.Url.Contains("api_key"));
    }

    [Fact]
    public async Task Image_fetch_refuses_foreign_refs_SVG_non_images_and_oversized_bodies()
    {
        using var tmdb = new TmdbHarness(request => request.RequestUri!.AbsolutePath switch
        {
            "/t/p/w780/gone.jpg"  => Responses.Status(HttpStatusCode.NotFound),
            "/t/p/w780/html.jpg"  => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("<html/>", null, "text/html") },
            "/t/p/w780/huge.jpg"  => new HttpResponseMessage(HttpStatusCode.OK) { Content = new HugeContent(MetadataLimits.MaxImageBytes + 1L, "image/jpeg") },
            _                     => Responses.Image([0xFF, 0xD8, 0xFF], "image/jpeg"),
        });

        (await tmdb.Provider.FetchImageAsync(TmdbImages.Ref("/gone.jpg", MetadataImageKind.Poster)!, default)).Should().BeNull();
        foreach (var bad in new[]
                 {
                     new MetadataImageRef(MetadataImageOrigin.LocalFile, "/etc/passwd", MetadataImageKind.Poster),
                     new MetadataImageRef(MetadataImageOrigin.Tmdb, "/logo.svg", MetadataImageKind.Logo),
                     new MetadataImageRef(MetadataImageOrigin.Tmdb, "/logo.jpg", MetadataImageKind.Logo),
                     new MetadataImageRef(MetadataImageOrigin.Tmdb, "/../x.jpg", MetadataImageKind.Poster),
                     new MetadataImageRef(MetadataImageOrigin.Tmdb, "/html.jpg", MetadataImageKind.Poster),
                     new MetadataImageRef(MetadataImageOrigin.Tmdb, "/huge.jpg", MetadataImageKind.Poster),
                 })
        {
            (await FluentActions.Awaiting(() => tmdb.Provider.FetchImageAsync(bad, default)).Should().ThrowAsync<MetadataProviderException>())
                .Which.Kind.Should().Be(MetadataErrorKind.Permanent, bad.Path);
        }
        tmdb.Handler.Requests.Select(request => request.Url).Should().Equal(
            "https://image.tmdb.org/t/p/w780/gone.jpg", "https://image.tmdb.org/t/p/w780/html.jpg", "https://image.tmdb.org/t/p/w780/huge.jpg");
    }

    /// <summary> A body that claims a huge Content-Length (never actually produced). </summary>
    private sealed class HugeContent : HttpContent
    {
        private readonly long _length;

        public HugeContent(long length, string mediaType = "application/json")
        {
            _length = length;
            Headers.ContentType = new MediaTypeHeaderValue(mediaType);
        }

        protected override Task SerializeToStreamAsync(System.IO.Stream stream, System.Net.TransportContext? context) => Task.CompletedTask;

        protected override bool TryComputeLength(out long length)
        {
            length = _length;
            return true;
        }
    }
}
