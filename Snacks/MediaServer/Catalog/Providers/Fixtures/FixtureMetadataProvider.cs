using System.Text.Json;
using Snacks.MediaServer.Catalog.Providers.Tmdb;
using Snacks.MediaServer.Library.Classification;

namespace Snacks.MediaServer.Catalog.Providers.Fixtures;

/// <summary>
///     Demo/e2e mode: <c>SNACKS_DEMO_MODE=1</c> replaces TMDB with <see cref="FixtureMetadataProvider"/>
///     over <c>SNACKS_DEMO_FIXTURES=&lt;dir&gt;</c>, even when a TMDB key is configured, so a demo exercises the real
///     matching pipeline without any network access.
/// </summary>
public static class DemoMode
{
    /// <summary> Switch variable (<c>1</c>/<c>true</c>/<c>yes</c>/<c>on</c>). </summary>
    public const string ModeVariable = "SNACKS_DEMO_MODE";

    /// <summary>
    ///     Fixture folder variable: the folder holding <c>fixtures/movies.json</c> and <c>fixtures/tv.json</c> (or the
    ///     two files directly), e.g. SnacksPlayer's <c>demo/</c>. Image file references resolve against it.
    /// </summary>
    public const string FixturesVariable = "SNACKS_DEMO_FIXTURES";

    /// <summary> <see langword="true"/> when <see cref="ModeVariable"/> is set to a true value. </summary>
    public static bool IsEnabled
        => (Environment.GetEnvironmentVariable(ModeVariable) ?? "").Trim().ToLowerInvariant() is "1" or "true" or "yes" or "on";

    /// <summary> The configured fixture folder (full path), or <see langword="null"/> when unset. </summary>
    public static string? FixturesDirectory
    {
        get
        {
            var value = Environment.GetEnvironmentVariable(FixturesVariable);
            if (string.IsNullOrWhiteSpace(value)) return null;
            try { return Path.GetFullPath(value.Trim()); }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return null; }
        }
    }
}

/// <summary>
///     <see cref="IMediaMetadataProvider"/> over local fixture files (SnacksPlayer's <c>demo/fixtures/{movies,tv}.json</c>
///     format). It has no HTTP client at all. Image refs are <see cref="MetadataImageOrigin.LocalFile"/> paths
///     inside the fixture folder; <see cref="FetchImageAsync"/> reads them (≤ 20 MB) for the artwork store's normal
///     safety pipeline.
///     <para><b>Format.</b> Each entry: <c>tmdbId, type ("movie"|"tv"), title, seriesTitle?, originalTitle?, year,
///     releaseDate?, overview, tagline?, runtimeMinutes, contentRating, ratingCountry, genres[], keywords[]?,
///     posterFile, backdropFile, logoFile, textlessBackdropFiles[]? (≤ 4 backdrops with no burned-in title, best first;
///     list <c>backdropFile</c> too when it is textless), voteAverage? (0–10, TMDB <c>vote_average</c>), voteCount?,
///     lastAirDate? (shows), cast[{id, name, character, profileFile, order?}], crew[{id, name, job,
///     profileFile}]?, trailers[{name, site, videoId|key}], imdbId?, tvdbId?, collectionTmdbId?, status?, studio?</c>.
///     Shows may carry <c>seasons[{seasonNumber, name?, overview?, airDate?, posterFile?, episodes[{episodeNumber,
///     title, overview?, airDate?, runtimeMinutes?, stillFile?, tvdbId?}]}]</c>; without it (today's <c>tv.json</c>)
///     the show has the single season/episode given by <c>seasonNumber, episodeNumber, episodeTitle</c>. Unknown
///     members (provenance, TMDB paths) are ignored.</para>
/// </summary>
public sealed class FixtureMetadataProvider : IMediaMetadataProvider
{
    private const string ProviderName = "fixtures";
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        NumberHandling              = System.Text.Json.Serialization.JsonNumberHandling.AllowReadingFromString,
        ReadCommentHandling         = JsonCommentHandling.Skip,
        AllowTrailingCommas         = true,
    };
    private static readonly string[] RasterExtensions = [".jpg", ".jpeg", ".png", ".webp"];

    private readonly string _root;
    private readonly string _realRoot;
    private readonly IReadOnlyDictionary<int, FixtureTitle> _movies;
    private readonly IReadOnlyDictionary<int, FixtureTitle> _shows;
    private readonly MediaServerSettingsStore? _settings;

    private FixtureMetadataProvider(string root, IReadOnlyDictionary<int, FixtureTitle> movies, IReadOnlyDictionary<int, FixtureTitle> shows,
                                    MediaServerSettingsStore? settings)
    {
        _root     = root;
        _realRoot = RealPath(root) ?? root;
        _movies   = movies;
        _shows    = shows;
        _settings = settings;
    }

    /// <inheritdoc/>
    public string Name => ProviderName;

    /// <summary> The fixture folder (full path). </summary>
    public string Root => _root;

    /// <summary> Movies loaded. </summary>
    public int MovieCount => _movies.Count;

    /// <summary> Shows loaded. </summary>
    public int ShowCount => _shows.Count;

    /******************************************************************
     *  Loading
     ******************************************************************/

    /// <summary>
    ///     Loads fixtures from <paramref name="directory"/> (<c>fixtures/movies.json</c> + <c>fixtures/tv.json</c>, or both
    ///     files directly in it). Either file may be missing; at least one must exist.
    /// </summary>
    /// <param name="directory"> The fixture folder. </param>
    /// <param name="settings">
    ///     The media server settings: a request without a language is answered in the configured metadata language (read
    ///     per request, as TMDB does), so stored titles carry that language. Without it: <see cref="MediaServerSettings.DefaultMetadataLanguage"/>.
    /// </param>
    /// <exception cref="InvalidDataException"> Neither file exists, or a file is not valid fixture JSON. </exception>
    public static FixtureMetadataProvider Load(string directory, MediaServerSettingsStore? settings = null)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        var (moviesFile, tvFile) = FixtureFiles(root);
        if (!File.Exists(moviesFile) && !File.Exists(tvFile))
            throw new InvalidDataException("The demo fixture folder has no fixtures/movies.json or fixtures/tv.json.");

        var movies = new Dictionary<int, FixtureTitle>();
        var shows  = new Dictionary<int, FixtureTitle>();
        foreach (var file in new[] { moviesFile, tvFile }.Where(File.Exists))
        {
            List<FixtureTitle>? entries;
            try
            {
                using var stream = File.OpenRead(file);
                entries = JsonSerializer.Deserialize<List<FixtureTitle>>(stream, JsonOptions);
            }
            catch (JsonException)
            {
                throw new InvalidDataException($"{Path.GetFileName(file)} is not valid fixture JSON.");
            }
            foreach (var entry in entries ?? [])
            {
                if (entry is not { TmdbId: > 0 }) continue;
                var isShow = string.Equals(entry.Type, "tv", StringComparison.OrdinalIgnoreCase) || string.Equals(entry.Type, "show", StringComparison.OrdinalIgnoreCase);
                (isShow ? shows : movies).TryAdd(entry.TmdbId, entry);
            }
        }
        return new FixtureMetadataProvider(root, movies, shows, settings);
    }

    /// <summary> The two fixture files for <paramref name="root"/> (<c>fixtures/</c> sub-folder preferred). </summary>
    /// <param name="root"> The fixture folder. </param>
    internal static (string Movies, string Tv) FixtureFiles(string root)
    {
        var nested = Path.Combine(root, "fixtures");
        return Directory.Exists(nested)
            ? (Path.Combine(nested, "movies.json"), Path.Combine(nested, "tv.json"))
            : (Path.Combine(root, "movies.json"), Path.Combine(root, "tv.json"));
    }

    /******************************************************************
     *  IMediaMetadataProvider
     ******************************************************************/

    /// <inheritdoc/>
    public Task<IReadOnlyList<MetadataSearchResult>> SearchAsync(
        MetadataMediaKind kind, string title, int? year, MetadataRequestOptions? options, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var query = TitleNormalizer.Normalize(title);
        if (query.Length == 0) return Task.FromResult<IReadOnlyList<MetadataSearchResult>>([]);
        var source = kind == MetadataMediaKind.Movie ? _movies : _shows;
        IReadOnlyList<MetadataSearchResult> results = source.Values
            .Where(entry => Matches(TitleOf(entry), query) || Matches(entry.OriginalTitle, query))
            .Where(entry => year == null || entry.Year == year)
            .OrderBy(entry => TitleNormalizer.Normalize(TitleOf(entry)) == query ? 0 : 1)
            .ThenBy(entry => entry.TmdbId)
            .Take(MetadataLimits.MaxSearchResults)
            .Select(entry => new MetadataSearchResult(kind, entry.TmdbId, TitleOf(entry), entry.OriginalTitle, null, entry.Year,
                                                      DateOf(entry), entry.Overview, 0, Image(entry.PosterFile, MetadataImageKind.Poster)))
            .ToList();
        return Task.FromResult(results);
    }

    /// <inheritdoc/>
    public Task<MovieMetadata?> GetMovieAsync(int tmdbId, MetadataRequestOptions? options, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!_movies.TryGetValue(tmdbId, out var entry)) return Task.FromResult<MovieMetadata?>(null);
        var date = DateOf(entry);
        return Task.FromResult<MovieMetadata?>(new MovieMetadata
        {
            TmdbId           = entry.TmdbId,
            Title            = TitleOf(entry),
            OriginalTitle    = entry.OriginalTitle,
            Tagline          = TmdbMapper.Text(entry.Tagline, 500),
            Overview         = TmdbMapper.Text(entry.Overview, 10_000),
            ReleaseDate      = date,
            Year             = entry.Year ?? date?.Year,
            RuntimeMinutes   = entry.RuntimeMinutes is > 0 ? entry.RuntimeMinutes : null,
            CommunityRating  = RatingOf(entry),
            CommunityRatingVotes = RatingOf(entry) != null && entry.VoteCount is > 0 ? entry.VoteCount : null,
            Studio           = TmdbMapper.Text(entry.Studio, 200),
            CollectionTmdbId = entry.CollectionTmdbId is > 0 ? entry.CollectionTmdbId : null,
            ExternalIds      = new MetadataExternalIds(entry.ImdbId, null),
            Genres           = Genres(entry),
            Keywords         = Keywords(entry),
            Cast             = Cast(entry),
            Crew             = Crew(entry),
            Trailers         = Trailers(entry),
            Certifications   = Certifications(entry),
            Artwork          = Artwork(entry),
            Language         = LanguageOf(options),
        });
    }

    /// <inheritdoc/>
    public Task<ShowMetadata?> GetShowAsync(int tmdbId, MetadataRequestOptions? options, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!_shows.TryGetValue(tmdbId, out var entry)) return Task.FromResult<ShowMetadata?>(null);
        var date = DateOf(entry);
        return Task.FromResult<ShowMetadata?>(new ShowMetadata
        {
            TmdbId                = entry.TmdbId,
            Title                 = TitleOf(entry),
            OriginalTitle         = entry.OriginalTitle,
            Tagline               = TmdbMapper.Text(entry.Tagline, 500),
            Overview              = TmdbMapper.Text(entry.Overview, 10_000),
            FirstAirDate          = date,
            Year                  = entry.Year ?? date?.Year,
            Status                = TmdbMapper.Text(entry.Status, 100),
            InProduction          = string.Equals(entry.Status, "Returning Series", StringComparison.OrdinalIgnoreCase),
            EpisodeRuntimeMinutes = entry.RuntimeMinutes is > 0 ? entry.RuntimeMinutes : null,
            CommunityRating       = RatingOf(entry),
            CommunityRatingVotes  = RatingOf(entry) != null && entry.VoteCount is > 0 ? entry.VoteCount : null,
            LastAirDate           = TmdbMapper.Date(entry.LastAirDate),
            Studio                = TmdbMapper.Text(entry.Studio, 200),
            ExternalIds           = new MetadataExternalIds(entry.ImdbId, entry.TvdbId is > 0 ? entry.TvdbId : null),
            Seasons               = Seasons(entry)
                                    .Select(season => new MetadataSeasonSummary(season.SeasonNumber, null, season.Name, season.Overview,
                                                                                TmdbMapper.Date(season.AirDate), season.Episodes?.Count ?? 0,
                                                                                Image(season.PosterFile, MetadataImageKind.Poster)))
                                    .ToList(),
            Genres                = Genres(entry),
            Keywords              = Keywords(entry),
            Cast                  = Cast(entry),
            Crew                  = Crew(entry),
            Trailers              = Trailers(entry),
            Certifications        = Certifications(entry),
            Artwork               = Artwork(entry),
            Language              = LanguageOf(options),
        });
    }

    /// <inheritdoc/>
    public Task<SeasonMetadata?> GetSeasonAsync(int showTmdbId, int seasonNumber, MetadataRequestOptions? options, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!_shows.TryGetValue(showTmdbId, out var entry)) return Task.FromResult<SeasonMetadata?>(null);
        var season = Seasons(entry).FirstOrDefault(candidate => candidate.SeasonNumber == seasonNumber);
        if (season == null) return Task.FromResult<SeasonMetadata?>(null);
        return Task.FromResult<SeasonMetadata?>(new SeasonMetadata
        {
            ShowTmdbId   = showTmdbId,
            SeasonNumber = seasonNumber,
            Name         = season.Name,
            Overview     = season.Overview,
            AirDate      = TmdbMapper.Date(season.AirDate),
            Poster       = Image(season.PosterFile, MetadataImageKind.Poster),
            Episodes     = (season.Episodes ?? [])
                           .Where(episode => episode.EpisodeNumber >= 0)
                           .DistinctBy(episode => episode.EpisodeNumber)
                           .OrderBy(episode => episode.EpisodeNumber)
                           .Select(episode => new EpisodeMetadata(seasonNumber, episode.EpisodeNumber, episode.TmdbId is > 0 ? episode.TmdbId : null,
                                                                  TmdbMapper.Text(episode.Title, 500), TmdbMapper.Text(episode.Overview, 10_000),
                                                                  TmdbMapper.Date(episode.AirDate), episode.RuntimeMinutes is > 0 ? episode.RuntimeMinutes : null,
                                                                  null, Image(episode.StillFile, MetadataImageKind.Still)))
                           .ToList(),
            Language     = LanguageOf(options),
        });
    }

    /// <inheritdoc/>
    public Task<ExternalIdFindResult> FindByExternalIdAsync(
        ExternalIdSource source, string externalId, MetadataRequestOptions? options, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var id = (externalId ?? "").Trim();
        if (id.Length == 0) return Task.FromResult(ExternalIdFindResult.Empty);
        if (source == ExternalIdSource.Imdb)
        {
            return Task.FromResult(new ExternalIdFindResult(
                _movies.Values.Where(entry => string.Equals(entry.ImdbId, id, StringComparison.OrdinalIgnoreCase)).Select(entry => entry.TmdbId).ToList(),
                _shows.Values.Where(entry => string.Equals(entry.ImdbId, id, StringComparison.OrdinalIgnoreCase)).Select(entry => entry.TmdbId).ToList(),
                []));
        }
        if (!int.TryParse(id, out var tvdbId) || tvdbId <= 0) return Task.FromResult(ExternalIdFindResult.Empty);
        var episodes = _shows.Values
            .SelectMany(entry => Seasons(entry).SelectMany(season => (season.Episodes ?? [])
                .Where(episode => episode.TvdbId == tvdbId)
                .Select(episode => new MetadataEpisodeRef(entry.TmdbId, season.SeasonNumber, episode.EpisodeNumber, episode.TmdbId, episode.Title))))
            .ToList();
        return Task.FromResult(new ExternalIdFindResult([], _shows.Values.Where(entry => entry.TvdbId == tvdbId).Select(entry => entry.TmdbId).ToList(), episodes));
    }

    /// <inheritdoc/>
    public Task<IReadOnlyList<MetadataEpisodeRef>> FindEpisodesByAirDateAsync(
        int showTmdbId, DateOnly airDate, MetadataRequestOptions? options, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!_shows.TryGetValue(showTmdbId, out var entry)) return Task.FromResult<IReadOnlyList<MetadataEpisodeRef>>([]);
        IReadOnlyList<MetadataEpisodeRef> found = Seasons(entry)
            .SelectMany(season => (season.Episodes ?? [])
                .Where(episode => TmdbMapper.Date(episode.AirDate) == airDate)
                .Select(episode => new MetadataEpisodeRef(showTmdbId, season.SeasonNumber, episode.EpisodeNumber, episode.TmdbId, episode.Title)))
            .ToList();
        return Task.FromResult(found);
    }

    /// <inheritdoc/>
    public async Task<MetadataImageData?> FetchImageAsync(MetadataImageRef image, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(image);
        if (image.Origin != MetadataImageOrigin.LocalFile || ResolveInside(image.Path) is not { } path)
            throw new MetadataProviderException(ProviderName, MetadataErrorKind.Permanent, "The image is not a demo fixture file.");
        var file = new FileInfo(path);
        if (!file.Exists) return null;
        if (file.Length > MetadataLimits.MaxImageBytes)
            throw new MetadataProviderException(ProviderName, MetadataErrorKind.Permanent, "The image is larger than 20 MB.");
        try
        {
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, useAsync: true);
            var bytes = await BoundedReads.ReadAsync(stream, MetadataLimits.MaxImageBytes, cancellationToken).ConfigureAwait(false);
            return new MetadataImageData(bytes, ContentTypeOf(path), image);
        }
        catch (ResponseTooLargeException)
        {
            throw new MetadataProviderException(ProviderName, MetadataErrorKind.Permanent, "The image is larger than 20 MB.");
        }
        catch (IOException)
        {
            throw new MetadataProviderException(ProviderName, MetadataErrorKind.Transient, "The demo fixture image could not be read.");
        }
    }

    /******************************************************************
     *  Mapping
     ******************************************************************/

    /// <summary>
    ///     The language a result is stamped with: the requested one (canonical casing), else the configured metadata
    ///     language — the same rule as TMDB, so a stored title's <c>MetadataLanguage</c> equals the setting and a
    ///     restart never finds it "in another language".
    /// </summary>
    private string LanguageOf(MetadataRequestOptions? options)
    {
        var requested = options?.Language;
        if (string.IsNullOrWhiteSpace(requested)) return _settings?.Current.EffectiveMetadataLanguage ?? MediaServerSettings.DefaultMetadataLanguage;
        return new MediaServerSettings { MetadataLanguage = requested }.EffectiveMetadataLanguage;
    }

    private static string TitleOf(FixtureTitle entry) => (entry.SeriesTitle ?? entry.Title ?? "").Trim();

    private static bool Matches(string? candidate, string query)
    {
        var normalized = TitleNormalizer.Normalize(candidate);
        return normalized.Length > 0 && (normalized == query || normalized.Contains(query, StringComparison.Ordinal));
    }

    private static DateOnly? DateOf(FixtureTitle entry) => TmdbMapper.Date(entry.ReleaseDate ?? entry.FirstAirDate);

    private static IReadOnlyList<MetadataGenre> Genres(FixtureTitle entry)
        => (entry.Genres ?? []).Select(name => TmdbMapper.Text(name, 80)).OfType<string>()
                               .Distinct(StringComparer.OrdinalIgnoreCase).Take(MetadataLimits.MaxGenres)
                               .Select(name => new MetadataGenre(null, name)).ToList();

    private static IReadOnlyList<MetadataKeyword> Keywords(FixtureTitle entry)
        => (entry.Keywords ?? []).Where(keyword => keyword.Id > 0 && TmdbMapper.Text(keyword.Name, 100) != null)
                                 .DistinctBy(keyword => keyword.Id).Take(MetadataLimits.MaxKeywords)
                                 .Select(keyword => new MetadataKeyword(keyword.Id, TmdbMapper.Text(keyword.Name, 100)!)).ToList();

    private IReadOnlyList<MetadataCastMember> Cast(FixtureTitle entry)
        => (entry.Cast ?? []).Where(person => person.Id > 0 && TmdbMapper.Text(person.Name, 200) != null)
                             .Select((person, index) => (person, order: person.Order ?? index))
                             .OrderBy(pair => pair.order).DistinctBy(pair => pair.person.Id).Take(MetadataLimits.MaxCast)
                             .Select(pair => new MetadataCastMember(pair.person.Id, TmdbMapper.Text(pair.person.Name, 200)!,
                                                                    TmdbMapper.Text(pair.person.Character, 300), pair.order,
                                                                    Image(pair.person.ProfileFile, MetadataImageKind.Profile)))
                             .ToList();

    private IReadOnlyList<MetadataCrewMember> Crew(FixtureTitle entry)
        => (entry.Crew ?? []).Select(person => (person, job: MetadataLimits.CrewJobs.FirstOrDefault(job => string.Equals(job, person.Job?.Trim(), StringComparison.OrdinalIgnoreCase))))
                             .Where(pair => pair.person.Id > 0 && pair.job != null && TmdbMapper.Text(pair.person.Name, 200) != null)
                             .DistinctBy(pair => (pair.person.Id, pair.job)).Take(MetadataLimits.MaxCrew)
                             .Select((pair, order) => new MetadataCrewMember(pair.person.Id, TmdbMapper.Text(pair.person.Name, 200)!, pair.job!, order,
                                                                             Image(pair.person.ProfileFile, MetadataImageKind.Profile)))
                             .ToList();

    private static IReadOnlyList<MetadataTrailer> Trailers(FixtureTitle entry)
        => (entry.Trailers ?? []).Select(trailer => (trailer, key: trailer.Key ?? trailer.VideoId))
                                 .Where(pair => string.Equals(pair.trailer.Site ?? "YouTube", "YouTube", StringComparison.Ordinal)
                                                && TmdbImages.IsValidYouTubeKey(pair.key))
                                 .DistinctBy(pair => pair.key).Take(MetadataLimits.MaxTrailers)
                                 .Select(pair => new MetadataTrailer(TmdbMapper.Text(pair.trailer.Name, 200) ?? "Trailer", "YouTube", pair.key!))
                                 .ToList();

    private static IReadOnlyList<MetadataCertification> Certifications(FixtureTitle entry)
        => string.IsNullOrWhiteSpace(entry.ContentRating)
            ? []
            : [new MetadataCertification((entry.RatingCountry ?? "US").Trim().ToUpperInvariant(), entry.ContentRating.Trim())];

    private MetadataArtwork Artwork(FixtureTitle entry)
    {
        var textless = (entry.TextlessBackdropFiles ?? []).Select(file => Image(file, MetadataImageKind.Backdrop)).OfType<MetadataImageRef>()
                                                          .DistinctBy(image => image.Path, StringComparer.Ordinal).Take(4).ToList();
        return new MetadataArtwork(Image(entry.PosterFile, MetadataImageKind.Poster),
                                   Image(entry.BackdropFile, MetadataImageKind.Backdrop) ?? textless.FirstOrDefault(),
                                   Image(entry.LogoFile, MetadataImageKind.Logo))
        {
            Backdrops = textless.Count == 0 ? [] : textless,
        };
    }

    /// <summary> <c>voteAverage</c> as TMDB's community rating: within (0, 10], one decimal; none when <c>voteCount</c> is 0. </summary>
    private static double? RatingOf(FixtureTitle entry)
        => entry.VoteAverage is { } value && double.IsFinite(value) && value is > 0 and <= 10 && entry.VoteCount is not <= 0 ? Math.Round(value, 1) : null;

    /// <summary> The show's seasons: its <c>seasons</c> array, else the single season/episode the entry names. </summary>
    private static IReadOnlyList<FixtureSeason> Seasons(FixtureTitle entry)
    {
        if (entry.Seasons is { Count: > 0 } seasons)
            return seasons.Where(season => season.SeasonNumber >= 0).DistinctBy(season => season.SeasonNumber).OrderBy(season => season.SeasonNumber).ToList();
        if (entry.SeasonNumber is not >= 0 || entry.EpisodeNumber is not >= 0) return [];
        return
        [
            new FixtureSeason
            {
                SeasonNumber = entry.SeasonNumber.Value,
                Episodes =
                [
                    new FixtureEpisode
                    {
                        EpisodeNumber  = entry.EpisodeNumber.Value,
                        Title          = entry.EpisodeTitle,
                        RuntimeMinutes = entry.RuntimeMinutes,
                    },
                ],
            },
        ];
    }

    /// <summary> A local image ref for a fixture-relative file that exists inside the folder; raster only, logos PNG only. </summary>
    private MetadataImageRef? Image(string? relative, MetadataImageKind kind)
    {
        if (string.IsNullOrWhiteSpace(relative) || ResolveInside(relative) is not { } path || !File.Exists(path)) return null;
        var extension = Path.GetExtension(path).ToLowerInvariant();
        if (!RasterExtensions.Contains(extension) || (kind == MetadataImageKind.Logo && extension != ".png")) return null;
        return new MetadataImageRef(MetadataImageOrigin.LocalFile, path, kind);
    }

    /// <summary>
    ///     Resolves a fixture-relative or absolute path; <see langword="null"/> when it leaves the fixture folder — lexically,
    ///     or through a symbolic link in <i>any</i> of its components (a linked <c>artwork/</c> folder pointing elsewhere
    ///     included): the real path must lie inside the folder's real path.
    /// </summary>
    private string? ResolveInside(string path)
    {
        try
        {
            var full = Path.GetFullPath(Path.IsPathRooted(path) ? path : Path.Combine(_root, path));
            if (!IsInside(full, _root)) return null;
            var real = RealPath(full);
            return real != null && IsInside(real, _realRoot) ? full : null;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static bool IsInside(string full, string root)
        => full.StartsWith(root + Path.DirectorySeparatorChar, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    /// <summary>
    ///     <paramref name="fullPath"/> with every symbolic link among its existing components resolved, like
    ///     <c>realpath</c> (a missing tail is kept as written); <see langword="null"/> after 40 links (a loop).
    /// </summary>
    /// <param name="fullPath"> An absolute, normalized path. </param>
    internal static string? RealPath(string fullPath)
    {
        var current = Path.GetPathRoot(fullPath);
        if (string.IsNullOrEmpty(current)) return null;
        var pending = new List<string>(Split(fullPath[current.Length..]));
        var links = 0;
        while (pending.Count > 0)
        {
            var part = pending[0];
            pending.RemoveAt(0);
            if (part == ".") continue;
            if (part == "..")
            {
                current = Path.GetDirectoryName(current) ?? current;
                continue;
            }
            var next = Path.Combine(current, part);
            var target = new FileInfo(next).LinkTarget;
            if (target == null)
            {
                current = next;
                continue;
            }
            if (++links > 40) return null;
            // Continue from the link's target (relative to the link's folder), then with what was left.
            var resolved = Path.GetFullPath(Path.IsPathRooted(target) ? target : Path.Combine(current, target));
            current = Path.GetPathRoot(resolved) ?? current;
            pending.InsertRange(0, Split(resolved[current.Length..]));
        }
        return current;

        static string[] Split(string relative)
            => relative.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
    }

    private static string? ContentTypeOf(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".jpg" or ".jpeg" => "image/jpeg",
        ".png"            => "image/png",
        ".webp"           => "image/webp",
        _                 => null,
    };

    /******************************************************************
     *  Fixture shapes
     ******************************************************************/

    private sealed class FixtureTitle
    {
        public int TmdbId { get; set; }
        public string? Type { get; set; }
        public string? Title { get; set; }
        public string? SeriesTitle { get; set; }
        public string? OriginalTitle { get; set; }
        public int? Year { get; set; }
        public string? ReleaseDate { get; set; }
        public string? FirstAirDate { get; set; }
        public string? Overview { get; set; }
        public string? Tagline { get; set; }
        public int? RuntimeMinutes { get; set; }
        public string? ContentRating { get; set; }
        public string? RatingCountry { get; set; }
        public List<string>? Genres { get; set; }
        public List<FixtureKeyword>? Keywords { get; set; }
        public string? PosterFile { get; set; }
        public string? BackdropFile { get; set; }
        public string? LogoFile { get; set; }
        public List<string>? TextlessBackdropFiles { get; set; }
        public double? VoteAverage { get; set; }
        public int? VoteCount { get; set; }
        public string? LastAirDate { get; set; }
        public List<FixturePerson>? Cast { get; set; }
        public List<FixturePerson>? Crew { get; set; }
        public List<FixtureTrailer>? Trailers { get; set; }
        public string? ImdbId { get; set; }
        public int? TvdbId { get; set; }
        public int? CollectionTmdbId { get; set; }
        public string? Status { get; set; }
        public string? Studio { get; set; }
        public int? SeasonNumber { get; set; }
        public int? EpisodeNumber { get; set; }
        public string? EpisodeTitle { get; set; }
        public List<FixtureSeason>? Seasons { get; set; }
    }

    private sealed class FixtureKeyword
    {
        public int Id { get; set; }
        public string? Name { get; set; }
    }

    private sealed class FixturePerson
    {
        public int Id { get; set; }
        public string? Name { get; set; }
        public string? Character { get; set; }
        public string? Job { get; set; }
        public int? Order { get; set; }
        public string? ProfileFile { get; set; }
    }

    private sealed class FixtureTrailer
    {
        public string? Name { get; set; }
        public string? Site { get; set; }
        public string? VideoId { get; set; }
        public string? Key { get; set; }
    }

    private sealed class FixtureSeason
    {
        public int SeasonNumber { get; set; }
        public string? Name { get; set; }
        public string? Overview { get; set; }
        public string? AirDate { get; set; }
        public string? PosterFile { get; set; }
        public List<FixtureEpisode>? Episodes { get; set; }
    }

    private sealed class FixtureEpisode
    {
        public int EpisodeNumber { get; set; }
        public int? TmdbId { get; set; }
        public int? TvdbId { get; set; }
        public string? Title { get; set; }
        public string? Overview { get; set; }
        public string? AirDate { get; set; }
        public int? RuntimeMinutes { get; set; }
        public string? StillFile { get; set; }
    }
}
