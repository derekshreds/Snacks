using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.EntityFrameworkCore;
using Snacks.MediaServer.Catalog;
using Snacks.MediaServer.Catalog.Arr;
using Snacks.MediaServer.Catalog.Providers;
using Snacks.MediaServer.Data;
using Snacks.MediaServer.Library;
using Snacks.MediaServer.Library.Classification;
using Snacks.MediaServer.Library.Identity;
using Snacks.Models;
using Snacks.Services;
using Xunit;

namespace Snacks.Tests.MediaServer.Catalog;

/// <summary>
///     Sonarr/Radarr identity hints: cached, indexed catalogs (no per-file scans), Docker path mapping, exact files vs
///     folders, multi-episode files, TVDB/IMDb-only hints, change detection, failures, and a hint path that never
///     touches the network. Names are synthetic.
/// </summary>
[Collection("EnvConfigOverrides")]
public sealed class ArrIdentityTests
{
    private const string RadarrUrl = "http://radarr.test:7878";
    private const string SonarrUrl = "http://sonarr.test:8989";
    private const string RadarrKey = "radarr-synthetic-key";
    private const string SonarrKey = "sonarr-synthetic-key";

    /******************************************************************
     *  Fakes
     ******************************************************************/

    private sealed class ManualTime(DateTimeOffset start) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = start;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    /// <summary>
    ///     Answers Arr paths from a mutable map; unknown paths → <c>[]</c>; can be switched to fail (every path, or only
    ///     the paths under <see cref="FailOnly"/>), to hold every answer (a slow Arr) or to block the network.
    /// </summary>
    private sealed class FakeArr : HttpMessageHandler
    {
        public ConcurrentDictionary<string, string> Bodies { get; } = new(StringComparer.Ordinal);
        public ConcurrentQueue<SeenRequest> Requests { get; } = new();
        public HttpStatusCode? FailWith { get; set; }
        public string? FailOnly { get; set; }
        public TimeSpan? RetryAfter { get; set; }
        public bool Blocked { get; set; }

        /// <summary> When set, every answer waits for it (a list that takes a long time to download). </summary>
        public TaskCompletionSource? Hold { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (Blocked) throw new InvalidOperationException("Network access is blocked at hint time.");
            Requests.Enqueue(new SeenRequest(request.RequestUri!.AbsoluteUri, request.RequestUri.PathAndQuery, request.Headers.Authorization?.ToString(),
                                             request.Headers.TryGetValues("X-Api-Key", out var keys) ? keys.Single() : null));
            if (Hold is { } hold) await hold.Task.WaitAsync(cancellationToken);
            if (FailWith is { } status && (FailOnly == null || request.RequestUri.AbsoluteUri.StartsWith(FailOnly, StringComparison.Ordinal)))
            {
                var failure = Responses.Status(status);
                if (RetryAfter is { } delay) failure.Headers.RetryAfter = new RetryConditionHeaderValue(delay);
                return failure;
            }
            return Responses.Json(Bodies.GetValueOrDefault(request.RequestUri.PathAndQuery, "[]"));
        }
    }

    private sealed record Harness(ArrIdentityCatalog Catalog, FakeArr Arr, FakeIntegrations Integrations, ManualTime Time)
    {
        public ArrIdentityHintSource Hints => new(Catalog);
    }

    private static Harness Create(bool radarr = true, bool sonarr = true)
    {
        var arr = new FakeArr();
        var integrations = new FakeIntegrations
        {
            Radarr = new ArrIntegration { Enabled = radarr, BaseUrl = RadarrUrl, ApiKey = RadarrKey },
            Sonarr = new ArrIntegration { Enabled = sonarr, BaseUrl = SonarrUrl, ApiKey = SonarrKey },
        };
        var time = new ManualTime(DateTimeOffset.Parse("2026-10-28T12:00:00Z"));
        return new Harness(new ArrIdentityCatalog(integrations, new HandlerFactory(arr), new ProviderRequestLimiter(), time), arr, integrations, time);
    }

    private static readonly string[] Roots = ["/mnt/media/Movies", "/mnt/media/TV", @"D:\Media\TV"];

    private static VideoClassification Classify(string path) => VideoPathClassifier.Classify(path, Roots);

    private const string RadarrMovies = """
        [
          {"id":4,"title":"The Long Field","year":2020,"path":"/movies/The Long Field (2020)","tmdbId":1234,"imdbId":"tt0001234",
           "hasFile":true,"movieFile":{"id":44,"relativePath":"The Long Field (2020).mkv","mediaInfo":{"videoCodec":"x265","audioChannels":6}}},
          {"id":5,"title":"Glass Orchard","year":2011,"path":"/movies/Glass Orchard (2011)","tmdbId":5678,
           "movieFile":{"id":55,"path":"/movies/Glass Orchard (2011)/Glass Orchard (2011) - 1080p.mp4"}},
          {"id":6,"title":"No File Yet","year":2024,"path":"/movies/No File Yet (2024)","tmdbId":9999,"hasFile":false}
        ]
        """;

    private const string SonarrSeries = """
        [
          {"id":7,"title":"Some Show","year":2019,"path":"/tv/Some Show","tvdbId":555,"tmdbId":777,"imdbId":"tt0000777",
           "statistics":{"episodeFileCount":3,"sizeOnDisk":3000}},
          {"id":8,"title":"Older Show","year":2004,"path":"/tv/Older Show","tvdbId":888,"imdbId":"tt0000888",
           "statistics":{"episodeFileCount":1,"sizeOnDisk":1000}},
          {"id":9,"title":"Empty Show","year":2022,"path":"/tv/Empty Show","tvdbId":999,"statistics":{"episodeFileCount":0,"sizeOnDisk":0}}
        ]
        """;

    private static void SeedSonarr(FakeArr arr, string? series = null)
    {
        arr.Bodies["/api/v3/series"] = series ?? SonarrSeries;
        arr.Bodies["/api/v3/episodefile?seriesId=7"] = """
            [{"id":70,"seriesId":7,"relativePath":"Season 01/Some Show S01E02.mkv"},
             {"id":71,"seriesId":7,"path":"/tv/Some Show/Season 01/Some Show S01E03-E04.mkv"},
             {"id":72,"seriesId":7,"relativePath":"../../etc/passwd"}]
            """;
        arr.Bodies["/api/v3/episode?seriesId=7"] = """
            [{"id":1,"episodeFileId":70,"seasonNumber":1,"episodeNumber":2,"airDate":"2019-03-11","tvdbId":9100002},
             {"id":2,"episodeFileId":71,"seasonNumber":1,"episodeNumber":4,"airDate":"2019-03-25"},
             {"id":3,"episodeFileId":71,"seasonNumber":1,"episodeNumber":3,"airDate":"2019-03-18","absoluteEpisodeNumber":3},
             {"id":4,"episodeFileId":0,"seasonNumber":1,"episodeNumber":5}]
            """;
        arr.Bodies["/api/v3/episodefile?seriesId=8"] = """[{"id":80,"seriesId":8,"relativePath":"Season 2/Older Show - 2x01.avi"}]""";
        arr.Bodies["/api/v3/episode?seriesId=8"] = """[{"id":5,"episodeFileId":80,"seasonNumber":2,"episodeNumber":1}]""";
    }

    private static async Task<Harness> RefreshedAsync(bool radarr = true, bool sonarr = true)
    {
        var harness = Create(radarr, sonarr);
        harness.Arr.Bodies["/api/v3/movie"] = RadarrMovies;
        SeedSonarr(harness.Arr);
        await harness.Catalog.RefreshDueAsync(force: true, default);
        return harness;
    }

    /******************************************************************
     *  Movies (Radarr)
     ******************************************************************/

    [Fact]
    public async Task Radarr_resolves_exactly_tracked_files_through_a_docker_mapping()
    {
        var harness = await RefreshedAsync();

        var hint = harness.Hints.GetHint(Classify("/mnt/media/Movies/The Long Field (2020)/The Long Field (2020).mkv"))!;

        hint.Should().BeEquivalentTo(new IdentityHint(VideoItemKind.Movie, 1234, "tt0001234", null, IdentityHintConfidence.High, "arr",
                                                      "radarr file: The Long Field (2020)"));
        harness.Hints.GetHint(Classify("/mnt/media/Movies/Glass Orchard (2011)/Glass Orchard (2011) - 1080p.mp4"))!.TmdbId.Should().Be(5678,
            "a movieFile with an absolute path matches too");
        harness.Arr.Requests.Should().ContainSingle(request => request.PathAndQuery == "/api/v3/movie");
        harness.Arr.Requests.Should().OnlyContain(request => request.ApiKeyHeader != null && !request.Url.Contains("synthetic-key"));
    }

    [Fact]
    public async Task A_file_only_inside_a_tracked_movie_folder_is_a_weaker_hint_and_only_when_its_title_agrees()
    {
        var harness = await RefreshedAsync();

        var renamed = harness.Hints.GetHint(Classify("/mnt/media/Movies/The Long Field (2020)/The Long Field (2020) [snacks].mp4"));
        var otherFilm = harness.Hints.GetHint(Classify("/mnt/media/Movies/The Long Field (2020)/A Different Film (1999).mkv"));
        var trailer = harness.Hints.GetHint(Classify("/mnt/media/Movies/The Long Field (2020)/The Long Field (2020)-trailer.mkv"));
        var outside = harness.Hints.GetHint(Classify("/mnt/media/Movies/The Long Field (2020).mkv"));

        renamed!.Confidence.Should().Be(IdentityHintConfidence.Medium);
        renamed.TmdbId.Should().Be(1234);
        renamed.Evidence.Should().Be("radarr folder: The Long Field (2020)");
        otherFilm.Should().BeNull("a second, untracked film in the folder must not inherit Radarr's title");
        trailer.Should().BeNull("extras never get hints");
        outside.Should().BeNull("a file beside the folder is not inside it");
    }

    [Fact]
    public void Identical_mapped_files_of_different_titles_are_ambiguous_unless_a_deeper_folder_decides()
    {
        var first = new ArrTitle(ArrSource.Radarr, 1, "Movie", 2001, "/data/Movies/Movie", 100, null, null);
        var second = new ArrTitle(ArrSource.Radarr, 2, "Movie", 2001, "/data/Other/Movie", 200, null, null);
        var index = ArrIdentityIndex.Build([first, second],
            [new ArrFile(first, "/data/Movies/Movie/movie.mkv", []), new ArrFile(second, "/data/Other/Movie/movie.mkv", [])]);

        index.Find("/media/Movie/movie.mkv").Should().BeNull("both Radarr entries map onto this path");
        index.Find("/mnt/Movies/Movie/movie.mkv")!.Title.TmdbId.Should().Be(100, "the 'Movies/Movie' anchor is deeper than 'Movie' alone");
        index.Find("/mnt/Other/Movie/movie.mkv")!.Title.TmdbId.Should().Be(200);
    }

    [Theory]
    [InlineData("/media/Movies/Movie/movie.mkv", ArrMatchKind.File)]
    [InlineData(@"D:\Media\Movies\Movie\movie.mkv", ArrMatchKind.File)]
    [InlineData("/MEDIA/movies/MOVIE/Movie.MKV", ArrMatchKind.File)]
    [InlineData("/media/Movies/Movie2/movie.mkv", null)]
    [InlineData("/media/Movies/Movie/extra.mkv", ArrMatchKind.Folder)]
    [InlineData("/media/Movie.mkv", null)]
    [InlineData("movie.mkv", null)]
    public void Path_matching_keeps_segment_boundaries_and_full_file_identity(string path, ArrMatchKind? expected)
    {
        var title = new ArrTitle(ArrSource.Radarr, 1, "Movie", 2001, "/data/Movies/Movie", 100, null, null);
        var index = ArrIdentityIndex.Build([title], [new ArrFile(title, "/data/Movies/Movie/movie.mkv", [])]);

        (index.Find(path)?.Kind).Should().Be(expected);
    }

    [Fact]
    public void Unicode_normalization_differences_still_match()
    {
        var title = new ArrTitle(ArrSource.Radarr, 1, "Café", 2001, "/data/Movies/Café (2001)", 100, null, null);
        var index = ArrIdentityIndex.Build([title], [new ArrFile(title, "/data/Movies/Café (2001)/Café (2001).mkv", [])]);

        var decomposed = "/Volumes/share/Movies/Cafe\u0301 (2001)/Cafe\u0301 (2001).mkv";
        index.Find(decomposed)!.Kind.Should().Be(ArrMatchKind.File);
    }

    /******************************************************************
     *  Shows (Sonarr)
     ******************************************************************/

    [Fact]
    public async Task Sonarr_exact_episode_files_give_the_series_tmdb_id_and_their_episodes()
    {
        var harness = await RefreshedAsync();

        var hint = harness.Hints.GetHint(Classify(@"D:\Media\TV\Some Show\Season 01\Some Show S01E02.mkv"))!;
        var match = harness.Catalog.Find(@"D:\Media\TV\Some Show\Season 01\Some Show S01E02.mkv", ArrSource.Sonarr)!;

        hint.Should().BeEquivalentTo(new IdentityHint(VideoItemKind.Episode, 777, "tt0000777", 555, IdentityHintConfidence.High, "arr",
                                                      "sonarr file: Some Show (2019) S01E02"));
        match.Kind.Should().Be(ArrMatchKind.File);
        match.Episodes.Should().Equal(new ArrEpisode(1, 2, null, new DateOnly(2019, 3, 11), 9100002));
    }

    [Fact]
    public async Task A_multi_episode_file_keeps_every_episode_in_order()
    {
        var harness = await RefreshedAsync();

        var path = "/mnt/media/TV/Some Show/Season 01/Some Show S01E03-E04.mkv";
        var match = harness.Catalog.Find(path, ArrSource.Sonarr)!;
        var hint = harness.Hints.GetHint(Classify(path))!;

        match.IsMultiEpisode.Should().BeTrue();
        match.Episodes.Select(episode => (episode.SeasonNumber, episode.EpisodeNumber)).Should().Equal((1, 3), (1, 4));
        match.Episodes[0].AbsoluteNumber.Should().Be(3);
        hint.TmdbId.Should().Be(777, "a multi-episode file still proves its series");
        hint.Evidence.Should().EndWith("S01E03-E04");
    }

    [Fact]
    public async Task A_Sonarr_v3_series_without_a_tmdb_id_hints_TVDB_and_IMDb_ids_for_the_matcher_to_translate()
    {
        var harness = await RefreshedAsync();

        var hint = harness.Hints.GetHint(Classify("/mnt/media/TV/Older Show/Season 2/Older Show - 2x01.avi"))!;

        hint.TmdbId.Should().BeNull();
        hint.TvdbId.Should().Be(888);
        hint.ImdbId.Should().Be("tt0000888");
        hint.HasAnyId.Should().BeTrue();
        IdentityHintResolver.Choose([hint]).Should().Be(hint, "the resolver keeps an IMDb/TVDB-only hint when nobody knows a TMDB id");
    }

    [Fact]
    public async Task A_new_episode_not_yet_tracked_gets_a_folder_hint_and_traversal_paths_are_ignored()
    {
        var harness = await RefreshedAsync();

        var hint = harness.Hints.GetHint(Classify("/mnt/media/TV/Some Show/Season 02/Some Show S02E01.mkv"))!;

        hint.Confidence.Should().Be(IdentityHintConfidence.Medium);
        hint.TmdbId.Should().Be(777);
        harness.Catalog.GetStatus(ArrSource.Sonarr).Files.Should().Be(3, "the ../ relative path is skipped");
    }

    [Fact]
    public async Task A_file_tracked_by_both_Radarr_and_Sonarr_gets_no_hint()
    {
        var harness = Create();
        harness.Arr.Bodies["/api/v3/movie"] = """[{"id":1,"title":"Crossover","year":2015,"path":"/media/Crossover","tmdbId":11,"movieFile":{"id":1,"relativePath":"Crossover S01E01.mkv"}}]""";
        harness.Arr.Bodies["/api/v3/series"] = """[{"id":2,"title":"Crossover","path":"/media/Crossover","tmdbId":22,"tvdbId":33,"statistics":{"episodeFileCount":1,"sizeOnDisk":1}}]""";
        harness.Arr.Bodies["/api/v3/episodefile?seriesId=2"] = """[{"id":5,"relativePath":"Crossover S01E01.mkv"}]""";
        harness.Arr.Bodies["/api/v3/episode?seriesId=2"] = """[{"id":6,"episodeFileId":5,"seasonNumber":1,"episodeNumber":1}]""";
        await harness.Catalog.RefreshDueAsync(true, default);

        harness.Hints.GetHint(Classify("/mnt/media/TV/Crossover/Crossover S01E01.mkv")).Should().BeNull();
    }

    /******************************************************************
     *  Caching, refresh, failures
     ******************************************************************/

    [Fact]
    public async Task Hints_read_the_cache_only_and_never_touch_the_network()
    {
        var harness = await RefreshedAsync();
        var requests = harness.Arr.Requests.Count;
        harness.Arr.Blocked = true;

        for (var i = 0; i < 200; i++)
        {
            harness.Hints.GetHint(Classify($"/mnt/media/TV/Some Show/Season 01/Unknown {i}.mkv"));
            (await harness.Hints.GetHintAsync(new IdentityHintRequest(1, Classify("/mnt/media/Movies/The Long Field (2020)/The Long Field (2020).mkv")), default))!
                .TmdbId.Should().Be(1234);
        }

        harness.Arr.Requests.Count.Should().Be(requests);
    }

    [Fact]
    public async Task Nothing_is_hinted_before_the_first_refresh_or_after_an_integration_is_switched_off_or_repointed()
    {
        var fresh = Create();
        fresh.Hints.GetHint(Classify("/mnt/media/Movies/The Long Field (2020)/The Long Field (2020).mkv")).Should().BeNull();
        fresh.Arr.Requests.Should().BeEmpty();

        var harness = await RefreshedAsync();
        var path = Classify("/mnt/media/Movies/The Long Field (2020)/The Long Field (2020).mkv");
        harness.Hints.GetHint(path).Should().NotBeNull();

        harness.Integrations.Radarr = new ArrIntegration { Enabled = false, BaseUrl = RadarrUrl, ApiKey = RadarrKey };
        harness.Hints.GetHint(path).Should().BeNull("Radarr is switched off");
        harness.Catalog.GetStatus(ArrSource.Radarr).Configured.Should().BeFalse();

        harness.Integrations.Radarr = new ArrIntegration { Enabled = true, BaseUrl = "http://another-radarr.test", ApiKey = RadarrKey };
        harness.Hints.GetHint(path).Should().BeNull("the cached catalog belongs to a different Radarr");
    }

    [Fact]
    public async Task Unchanged_series_are_not_refetched_and_changed_ones_are()
    {
        var harness = await RefreshedAsync();
        harness.Arr.Requests.Count(request => request.PathAndQuery.StartsWith("/api/v3/episode")).Should().Be(4, "two series with files, two calls each");

        harness.Time.Now += ArrIdentityCatalog.RefreshInterval;
        var before = harness.Arr.Requests.Count;
        await harness.Catalog.RefreshDueAsync(force: false, default);
        harness.Arr.Requests.Skip(before).Select(request => request.PathAndQuery).Should().BeEquivalentTo(["/api/v3/movie", "/api/v3/series"]);
        harness.Catalog.Find("/mnt/media/TV/Some Show/Season 01/Some Show S01E02.mkv", ArrSource.Sonarr)!.Kind.Should().Be(ArrMatchKind.File,
            "an unchanged series keeps its files");

        harness.Arr.Bodies["/api/v3/series"] = SonarrSeries.Replace("\"episodeFileCount\":3,\"sizeOnDisk\":3000", "\"episodeFileCount\":4,\"sizeOnDisk\":4000");
        harness.Arr.Bodies["/api/v3/episodefile?seriesId=7"] = """[{"id":73,"relativePath":"Season 02/Some Show S02E01.mkv"}]""";
        harness.Arr.Bodies["/api/v3/episode?seriesId=7"] = """[{"id":9,"episodeFileId":73,"seasonNumber":2,"episodeNumber":1}]""";
        harness.Time.Now += ArrIdentityCatalog.RefreshInterval;
        before = harness.Arr.Requests.Count;
        await harness.Catalog.RefreshDueAsync(force: false, default);

        harness.Arr.Requests.Skip(before).Select(request => request.PathAndQuery).Should().BeEquivalentTo(
            ["/api/v3/movie", "/api/v3/series", "/api/v3/episodefile?seriesId=7", "/api/v3/episode?seriesId=7"]);
        harness.Catalog.Find("/mnt/media/TV/Some Show/Season 02/Some Show S02E01.mkv", ArrSource.Sonarr)!.Kind.Should().Be(ArrMatchKind.File);
    }

    [Fact]
    public async Task Refreshes_wait_for_their_interval_unless_requested()
    {
        var harness = await RefreshedAsync();
        var before = harness.Arr.Requests.Count;

        await harness.Catalog.RefreshDueAsync(force: false, default);
        harness.Arr.Requests.Count.Should().Be(before, "nothing is due yet");

        harness.Catalog.RequestRefresh();
        await harness.Catalog.RefreshDueAsync(force: false, default);
        harness.Arr.Requests.Count.Should().BeGreaterThan(before);

        before = harness.Arr.Requests.Count;
        await harness.Catalog.RefreshIfOlderThanAsync(TimeSpan.FromMinutes(5), default);
        harness.Arr.Requests.Count.Should().Be(before, "the catalogs are fresh");
        harness.Time.Now += TimeSpan.FromMinutes(6);
        await harness.Catalog.RefreshIfOlderThanAsync(TimeSpan.FromMinutes(5), default);
        harness.Arr.Requests.Count.Should().BeGreaterThan(before);
    }

    [Fact]
    public async Task Callers_queued_behind_a_running_refresh_reuse_it_instead_of_downloading_the_lists_again()
    {
        var harness = Create();
        harness.Arr.Bodies["/api/v3/movie"] = RadarrMovies;
        SeedSonarr(harness.Arr);
        harness.Arr.Hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        // Five matching passes find the catalogs stale while the first download is still running.
        var callers = Enumerable.Range(0, 5).Select(_ => harness.Catalog.RefreshIfOlderThanAsync(TimeSpan.FromMinutes(60), default)).ToList();
        harness.Arr.Hold.SetResult();
        await Task.WhenAll(callers).WaitAsync(TimeSpan.FromSeconds(20));

        harness.Arr.Requests.Count(request => request.PathAndQuery == "/api/v3/movie").Should().Be(1,
            "callers that queued behind the running refresh find the catalog fresh once it ends");
        harness.Arr.Requests.Count(request => request.PathAndQuery == "/api/v3/series").Should().Be(1);
        harness.Catalog.GetStatus(ArrSource.Radarr).Titles.Should().Be(3);
        harness.Catalog.GetStatus(ArrSource.Sonarr).Titles.Should().Be(3);
    }

    [Fact]
    public async Task A_Sonarr_that_is_backing_off_never_makes_a_matcher_refresh_download_the_fresh_Radarr_list_again()
    {
        var harness = Create();
        harness.Arr.Bodies["/api/v3/movie"] = RadarrMovies;
        SeedSonarr(harness.Arr);
        harness.Arr.FailWith = HttpStatusCode.ServiceUnavailable;
        harness.Arr.FailOnly = SonarrUrl;
        await harness.Catalog.RefreshDueAsync(force: false, default);
        harness.Catalog.GetStatus(ArrSource.Radarr).Titles.Should().Be(3);
        harness.Catalog.GetStatus(ArrSource.Sonarr).LastError.Should().NotBeNull();
        int Pulls(string path) => harness.Arr.Requests.Count(request => request.PathAndQuery == path);
        var failedSeries = Pulls("/api/v3/series");   // the failed attempt (the limiter retries a 503 itself)

        for (var pass = 0; pass < 3; pass++) await harness.Catalog.RefreshIfOlderThanAsync(TimeSpan.FromMinutes(60), default);

        Pulls("/api/v3/movie").Should().Be(1, "Radarr's catalog is fresh; only Sonarr's is stale, and Sonarr is backing off");
        Pulls("/api/v3/series").Should().Be(failedSeries, "the backoff holds");

        // After the backoff only the stale Sonarr catalog is downloaded.
        harness.Arr.FailWith = null;
        harness.Time.Now += TimeSpan.FromMinutes(2);
        await harness.Catalog.RefreshIfOlderThanAsync(TimeSpan.FromMinutes(60), default);

        Pulls("/api/v3/series").Should().Be(failedSeries + 1);
        Pulls("/api/v3/movie").Should().Be(1);
        harness.Catalog.GetStatus(ArrSource.Sonarr).Titles.Should().Be(3);
    }

    [Fact]
    public async Task A_failed_refresh_keeps_the_previous_catalog_backs_off_and_honours_retry_after()
    {
        var harness = await RefreshedAsync(sonarr: false);
        harness.Arr.FailWith = HttpStatusCode.TooManyRequests;
        harness.Arr.RetryAfter = TimeSpan.FromMinutes(10);
        harness.Time.Now += ArrIdentityCatalog.RefreshInterval;

        await harness.Catalog.RefreshDueAsync(force: false, default);

        var status = harness.Catalog.GetStatus(ArrSource.Radarr);
        status.LastError.Should().Contain("temporarily unavailable").And.NotContain(RadarrKey);
        status.NextAttemptAt.Should().BeOnOrAfter(harness.Time.Now.UtcDateTime.AddMinutes(9));
        status.Titles.Should().Be(3);
        harness.Hints.GetHint(Classify("/mnt/media/Movies/The Long Field (2020)/The Long Field (2020).mkv"))!.TmdbId.Should().Be(1234,
            "the previous catalog stays in use");

        var before = harness.Arr.Requests.Count;
        harness.Catalog.RequestRefresh();
        await harness.Catalog.RefreshDueAsync(force: false, default);
        harness.Arr.Requests.Count.Should().Be(before, "the backoff holds even when a refresh is requested");
    }

    [Fact]
    public async Task A_rejected_api_key_is_reported_without_the_key()
    {
        var harness = Create(sonarr: false);
        harness.Arr.FailWith = HttpStatusCode.Unauthorized;

        await harness.Catalog.RefreshDueAsync(true, default);

        var status = harness.Catalog.GetStatus(ArrSource.Radarr);
        status.Configured.Should().BeTrue();
        status.LastError.Should().Contain("rejected the API key").And.NotContain(RadarrKey);
        status.RefreshedAt.Should().BeNull();
    }

    [Fact]
    public async Task Disabled_integrations_are_never_contacted()
    {
        var harness = Create(radarr: false, sonarr: false);

        await harness.Catalog.RefreshDueAsync(true, default);

        harness.Arr.Requests.Should().BeEmpty();
        harness.Catalog.GetStatus(ArrSource.Sonarr).Configured.Should().BeFalse();
    }

    [Theory]
    [InlineData("ftp://radarr.test", "key")]
    [InlineData("http://user:pass@radarr.test", "key")]
    [InlineData("http://radarr.test/?apikey=x", "key")]
    [InlineData("http://radarr.test", "key with space")]
    [InlineData("http://radarr.test", "")]
    public async Task Unsafe_connections_are_treated_as_not_configured(string baseUrl, string key)
    {
        var harness = Create(sonarr: false);
        harness.Integrations.Radarr = new ArrIntegration { Enabled = true, BaseUrl = baseUrl, ApiKey = key };

        await harness.Catalog.RefreshDueAsync(true, default);

        harness.Arr.Requests.Should().BeEmpty();
        harness.Catalog.GetStatus(ArrSource.Radarr).Configured.Should().BeFalse();
    }

    /******************************************************************
     *  Registration and the refresh worker
     ******************************************************************/

    [Fact]
    public void The_catalog_registers_the_Arr_source_as_hint_source_300()
    {
        using var work = new TempWorkDir();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<FileService>();
        services.AddSingleton<ConfigFileService>();
        services.AddDbContextFactory<MediaServerDbContext>(options => options.UseSqlite("Data Source=unused-a3-registration-test.db"));
        services.AddMediaLibrary();
        services.AddMediaCatalog();
        services.AddMediaCatalog(); // idempotent

        using var provider = services.BuildServiceProvider();

        provider.GetRequiredService<IdentityHintResolver>().Sources.Select(source => (source.Order, source.Name))
                .Should().Equal((100, "filename"), (200, "sibling"), (300, "arr"));
        provider.GetRequiredService<ICatalogIntegrations>().Should().BeOfType<TranscoderCatalogIntegrations>();
        services.Should().ContainSingle(descriptor => descriptor.ServiceType == typeof(Microsoft.Extensions.Hosting.IHostedService)
                                                      && descriptor.ImplementationType == typeof(ArrCatalogRefreshWorker));
    }

    [Fact]
    public async Task The_refresher_contacts_Arr_only_with_an_enabled_integration_a_video_library_and_demo_mode_off()
    {
        var integrations = new FakeIntegrations();
        using var module = new MediaServerTestContext(services => services.AddSingleton<ICatalogIntegrations>(integrations));
        await module.SetEnabledAsync(true);
        var factory = module.Services.GetRequiredService<IDbContextFactory<MediaServerDbContext>>();
        var worker = new ArrCatalogRefreshWorker(module.Feature, module.Services.GetRequiredService<ArrIdentityCatalog>(), integrations, factory);
        var priorDemo = Environment.GetEnvironmentVariable(Snacks.MediaServer.Catalog.Providers.Fixtures.DemoMode.ModeVariable);
        try
        {
            integrations.Radarr = new ArrIntegration { Enabled = true, BaseUrl = RadarrUrl, ApiKey = RadarrKey };
            (await worker.ShouldContactArrAsync(default)).Should().BeFalse("there is no video library yet");

            await using (var db = await factory.CreateDbContextAsync())
            {
                db.Libraries.Add(new global::Snacks.MediaServer.Data.Library { Name = "Music", Kind = LibraryKind.Music, CreatedAt = DateTime.UtcNow });
                await db.SaveChangesAsync();
            }
            (await worker.ShouldContactArrAsync(default)).Should().BeFalse("a music library does not need Sonarr/Radarr");

            await using (var db = await factory.CreateDbContextAsync())
            {
                db.Libraries.Add(new global::Snacks.MediaServer.Data.Library { Name = "Films", Kind = LibraryKind.Video, CreatedAt = DateTime.UtcNow });
                await db.SaveChangesAsync();
            }
            (await worker.ShouldContactArrAsync(default)).Should().BeTrue();

            Environment.SetEnvironmentVariable(Snacks.MediaServer.Catalog.Providers.Fixtures.DemoMode.ModeVariable, "1");
            (await worker.ShouldContactArrAsync(default)).Should().BeFalse("demo mode never uses the network");
            Environment.SetEnvironmentVariable(Snacks.MediaServer.Catalog.Providers.Fixtures.DemoMode.ModeVariable, priorDemo);

            integrations.Radarr = new ArrIntegration { Enabled = false, BaseUrl = RadarrUrl, ApiKey = RadarrKey };
            (await worker.ShouldContactArrAsync(default)).Should().BeFalse("no Arr integration is enabled");
        }
        finally
        {
            Environment.SetEnvironmentVariable(Snacks.MediaServer.Catalog.Providers.Fixtures.DemoMode.ModeVariable, priorDemo);
        }
    }

    [Fact]
    public void A_throwing_catalog_lookup_never_escapes_the_hint_source()
    {
        var integrations = new ThrowingIntegrations();
        var catalog = new ArrIdentityCatalog(integrations, new HandlerFactory(new NetworkBlockedHandler()), new ProviderRequestLimiter(), TimeProvider.System);

        new ArrIdentityHintSource(catalog).GetHint(Classify("/mnt/media/Movies/X (2001)/X (2001).mkv")).Should().BeNull();
    }

    private sealed class ThrowingIntegrations : ICatalogIntegrations
    {
        public TmdbIntegration Tmdb => throw new InvalidOperationException("broken");
        public ArrIntegration Radarr => throw new InvalidOperationException("broken");
        public ArrIntegration Sonarr => throw new InvalidOperationException("broken");
    }
}
