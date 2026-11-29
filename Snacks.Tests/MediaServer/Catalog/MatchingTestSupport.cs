using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using SkiaSharp;
using Snacks.MediaServer;
using Snacks.MediaServer.Admin;
using Snacks.MediaServer.Catalog;
using Snacks.MediaServer.Catalog.Arr;
using Snacks.MediaServer.Catalog.Artwork;
using Snacks.MediaServer.Catalog.Matching;
using Snacks.MediaServer.Catalog.Providers;
using Snacks.MediaServer.Data;
using Snacks.MediaServer.Library.Cataloging;
using Snacks.MediaServer.Library.Classification;
using Snacks.Tests.MediaServer.MediaLibrary;

namespace Snacks.Tests.MediaServer.Catalog;

/******************************************************************
 *  Matcher test support
 *
 *  A programmable provider (no network: images are synthesized), a
 *  gate-checking artwork store, a fake Sonarr/Radarr lookup and a
 *  harness over the library pipeline. Every title is synthetic.
 ******************************************************************/

/// <summary> A programmable <see cref="IMediaMetadataProvider"/> that records calls and can fail, block or check the gate. </summary>
internal sealed class FakeMetadataProvider : IMediaMetadataProvider
{
    private int _gateViolations;

    public string Name { get; set; } = "fake";

    public Dictionary<int, MovieMetadata> Movies { get; } = new();

    public Dictionary<int, ShowMetadata> Shows { get; } = new();

    public Dictionary<(int Show, int Season), SeasonMetadata> Seasons { get; } = new();

    public Dictionary<(ExternalIdSource Source, string Id), ExternalIdFindResult> Finds { get; } = new();

    /// <summary> Extra hits returned by searches whose title and year they match (ambiguity, namesakes). </summary>
    public List<MetadataSearchResult> ExtraResults { get; } = new();

    /// <summary> Every call (<c>search:Title</c>, <c>movie:91001</c>, <c>image:/path</c> …) with <c>+bypass</c> when caches were bypassed. </summary>
    public ConcurrentQueue<string> Calls { get; } = new();

    /// <summary> Failure injection by call name. </summary>
    public Func<string, MetadataProviderException?>? Fail { get; set; }

    /// <summary> When set, calls whose name starts with <see cref="BlockPrefix"/> wait for it. </summary>
    public TaskCompletionSource? Block { get; set; }

    public string BlockPrefix { get; set; } = "";

    public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary> When set, every call records whether the gate was held. </summary>
    public LibraryMutationGate? Gate { get; set; }

    public int GateViolations => Volatile.Read(ref _gateViolations);

    /// <summary> When set, details are returned as fetched in this language (the real provider stamps the requested one). </summary>
    public string? Language { get; set; }

    public int CallsTo(string prefix) => Calls.Count(c => c.StartsWith(prefix, StringComparison.Ordinal));

    private async Task EnterAsync(string call, MetadataRequestOptions? options, CancellationToken cancellationToken)
    {
        Calls.Enqueue(options?.BypassCache == true ? call + "+bypass" : call);
        if (Gate?.IsHeld == true) Interlocked.Increment(ref _gateViolations);
        if (Fail?.Invoke(call) is { } failure) throw failure;
        if (Block is { } block && call.StartsWith(BlockPrefix, StringComparison.Ordinal))
        {
            Entered.TrySetResult();
            await block.Task.WaitAsync(cancellationToken);
        }
    }

    public async Task<IReadOnlyList<MetadataSearchResult>> SearchAsync(MetadataMediaKind kind, string title, int? year, MetadataRequestOptions? options,
                                                                      CancellationToken cancellationToken)
    {
        await EnterAsync($"search:{title}", options, cancellationToken);
        var normalized = TitleNormalizer.Normalize(title);
        bool Hit(string name, string? original, int? candidateYear)
            => (TitleNormalizer.Normalize(name) == normalized || (original != null && TitleNormalizer.Normalize(original) == normalized))
               && (year == null || candidateYear == year);
        var results = new List<MetadataSearchResult>();
        if (kind == MetadataMediaKind.Movie)
            results.AddRange(Movies.Values.Where(m => Hit(m.Title, m.OriginalTitle, m.Year))
                                   .Select(m => new MetadataSearchResult(kind, m.TmdbId, m.Title, m.OriginalTitle, "en", m.Year, m.ReleaseDate, m.Overview, 1, null)));
        else
            results.AddRange(Shows.Values.Where(s => Hit(s.Title, s.OriginalTitle, s.Year))
                                  .Select(s => new MetadataSearchResult(kind, s.TmdbId, s.Title, s.OriginalTitle, "en", s.Year, s.FirstAirDate, s.Overview, 1, null)));
        results.AddRange(ExtraResults.Where(r => r.Kind == kind && Hit(r.Title, r.OriginalTitle, r.Year)));
        return results;
    }

    public async Task<MovieMetadata?> GetMovieAsync(int tmdbId, MetadataRequestOptions? options, CancellationToken cancellationToken)
    {
        await EnterAsync($"movie:{tmdbId}", options, cancellationToken);
        var movie = Movies.GetValueOrDefault(tmdbId);
        return movie != null && Language != null ? movie with { Language = Language } : movie;
    }

    public async Task<ShowMetadata?> GetShowAsync(int tmdbId, MetadataRequestOptions? options, CancellationToken cancellationToken)
    {
        await EnterAsync($"show:{tmdbId}", options, cancellationToken);
        var show = Shows.GetValueOrDefault(tmdbId);
        return show != null && Language != null ? show with { Language = Language } : show;
    }

    public async Task<SeasonMetadata?> GetSeasonAsync(int showTmdbId, int seasonNumber, MetadataRequestOptions? options, CancellationToken cancellationToken)
    {
        await EnterAsync($"season:{showTmdbId}:{seasonNumber}", options, cancellationToken);
        return Seasons.GetValueOrDefault((showTmdbId, seasonNumber));
    }

    public async Task<ExternalIdFindResult> FindByExternalIdAsync(ExternalIdSource source, string externalId, MetadataRequestOptions? options,
                                                                  CancellationToken cancellationToken)
    {
        await EnterAsync($"find:{source}:{externalId}", options, cancellationToken);
        return Finds.GetValueOrDefault((source, externalId), ExternalIdFindResult.Empty);
    }

    public async Task<IReadOnlyList<MetadataEpisodeRef>> FindEpisodesByAirDateAsync(int showTmdbId, DateOnly airDate, MetadataRequestOptions? options,
                                                                                   CancellationToken cancellationToken)
    {
        await EnterAsync($"airdate:{showTmdbId}:{airDate:yyyy-MM-dd}", options, cancellationToken);
        return Seasons.Where(s => s.Key.Show == showTmdbId)
                      .SelectMany(s => s.Value.Episodes.Where(e => e.AirDate == airDate)
                                                        .Select(e => new MetadataEpisodeRef(showTmdbId, e.SeasonNumber, e.EpisodeNumber, e.TmdbId, e.Title)))
                      .ToList();
    }

    public async Task<MetadataImageData?> FetchImageAsync(MetadataImageRef image, CancellationToken cancellationToken)
    {
        await EnterAsync($"image:{image.Path}", null, cancellationToken);
        var hash = (uint)StringComparer.Ordinal.GetHashCode(image.Path);
        var color = new SKColor((byte)(40 + hash % 180), (byte)(40 + (hash >> 8) % 180), (byte)(40 + (hash >> 16) % 180));
        var bytes = image.Kind == MetadataImageKind.Logo
            ? TestImages.Logo(400, 120, color)
            : TestImages.Draw(image.Kind == MetadataImageKind.Backdrop ? 640 : 300, image.Kind == MetadataImageKind.Backdrop ? 360 : 450,
                              SKEncodedImageFormat.Jpeg, canvas =>
                              {
                                  canvas.Clear(color);
                                  using var paint = new SKPaint { Color = new SKColor(240, 150, 30) };
                                  canvas.DrawRect(0, 0, 60, 60, paint);
                              });
        return new MetadataImageData(bytes, image.Kind == MetadataImageKind.Logo ? "image/png" : "image/jpeg", image);
    }

    /******************************************************************
     *  Builders
     ******************************************************************/

    public static MetadataImageRef Image(string path, MetadataImageKind kind) => new(MetadataImageOrigin.Tmdb, path, kind);

    /// <summary> Adds a movie with poster, backdrop, logo, two cast members, a director, a trailer and a certification. </summary>
    public MovieMetadata AddMovie(int id, string title, int year, string certification = "PG-13", string? originalTitle = null, bool artwork = true)
    {
        var movie = new MovieMetadata
        {
            TmdbId = id, Title = title, OriginalTitle = originalTitle ?? title, Year = year, ReleaseDate = new DateOnly(year, 5, 1),
            Overview = $"Overview of {title}.", Tagline = $"Tagline of {title}.", RuntimeMinutes = 100, CommunityRating = 7.1, Studio = "Synthetic Pictures",
            CollectionTmdbId = 8800 + id % 100, Genres = [new MetadataGenre(18, "Drama"), new MetadataGenre(9648, "Mystery")],
            Keywords = [new MetadataKeyword(500 + id % 7, "lighthouse"), new MetadataKeyword(600, "storm")],
            Cast =
            [
                new MetadataCastMember(70000 + id, "Rowan Pell", "The Keeper", 0, Image($"/p{id}-a.jpg", MetadataImageKind.Profile)),
                new MetadataCastMember(71000 + id, "Isla Venn", "The Visitor", 1, Image($"/p{id}-b.jpg", MetadataImageKind.Profile)),
            ],
            Crew = [new MetadataCrewMember(72000 + id, "Theo Marsh", "Director", 0, null)],
            Trailers = [new MetadataTrailer("Official Trailer", "YouTube", "Abc123Def45")],
            Certifications = [new MetadataCertification("US", certification)],
            Artwork = artwork
                ? new MetadataArtwork(Image($"/m{id}-poster.jpg", MetadataImageKind.Poster), Image($"/m{id}-backdrop.jpg", MetadataImageKind.Backdrop),
                                      Image($"/m{id}-logo.png", MetadataImageKind.Logo))
                : MetadataArtwork.None,
            ExternalIds = new MetadataExternalIds($"tt{id:D7}", null),
            Language = "en-US",
        };
        Movies[id] = movie;
        return movie;
    }

    /// <summary> Adds a show whose seasons have <paramref name="episodesPerSeason"/> episodes ("Title S1E1" …) with stills. </summary>
    public ShowMetadata AddShow(int id, string title, int year, int seasons = 1, int episodesPerSeason = 3, string certification = "TV-MA",
                                string status = "Returning Series", bool inProduction = true)
    {
        var summaries = new List<MetadataSeasonSummary>();
        for (var s = 1; s <= seasons; s++)
        {
            var airDate = new DateOnly(year + s - 1, 1, 10);
            var episodes = Enumerable.Range(1, episodesPerSeason).Select(e => new EpisodeMetadata(
                s, e, id * 1000 + s * 100 + e, $"{title} Chapter {s}.{e}", $"Episode {s}.{e} overview.", airDate.AddDays(7 * (e - 1)), 50, 7.5,
                Image($"/s{id}-{s}-{e}.jpg", MetadataImageKind.Still))).ToList();
            Seasons[(id, s)] = new SeasonMetadata
            {
                ShowTmdbId = id, SeasonNumber = s, TmdbId = id * 10 + s, Name = $"Book {s}", Overview = $"Season {s} overview.", AirDate = airDate,
                Poster = Image($"/s{id}-{s}-poster.jpg", MetadataImageKind.Poster), Episodes = episodes, Language = "en-US",
            };
            summaries.Add(new MetadataSeasonSummary(s, id * 10 + s, $"Book {s}", $"Season {s} overview.", airDate, episodesPerSeason,
                                                    Image($"/s{id}-{s}-poster.jpg", MetadataImageKind.Poster)));
        }
        var show = new ShowMetadata
        {
            TmdbId = id, Title = title, OriginalTitle = title, Year = year, FirstAirDate = new DateOnly(year, 1, 10), Status = status, InProduction = inProduction,
            EpisodeRuntimeMinutes = 50, CommunityRating = 8.0, Studio = "Synthetic Network", Overview = $"Overview of {title}.",
            Genres = [new MetadataGenre(18, "Drama")], Keywords = [new MetadataKeyword(700, "harbor")],
            Cast = [new MetadataCastMember(73000 + id, "Mara Quell", "Captain", 0, Image($"/p{id}-c.jpg", MetadataImageKind.Profile))],
            Crew = [new MetadataCrewMember(74000 + id, "Ada Brook", "Creator", 0, null)],
            Trailers = [new MetadataTrailer("Teaser", "YouTube", "Zyx987Wvu65")],
            Certifications = [new MetadataCertification("US", certification), new MetadataCertification("GB", "15")],
            Artwork = new MetadataArtwork(Image($"/t{id}-poster.jpg", MetadataImageKind.Poster), Image($"/t{id}-backdrop.jpg", MetadataImageKind.Backdrop),
                                          Image($"/t{id}-logo.png", MetadataImageKind.Logo)),
            ExternalIds = new MetadataExternalIds(null, 300000 + id),
            Seasons = summaries,
            Language = "en-US",
        };
        Shows[id] = show;
        return show;
    }

    public static MetadataProviderException Transient(TimeSpan? retryAfter = null)
        => new("fake", MetadataErrorKind.Transient, "The provider is busy; try again later.", 503, retryAfter);
}

/// <summary> Selector returning one provider (or none). </summary>
internal sealed class FakeSelector(IMediaMetadataProvider? provider) : IMetadataProviderSelector
{
    public IMediaMetadataProvider? Provider { get; set; } = provider;

    public MetadataProviderState State { get; set; } = MetadataProviderState.Ready;

    public MetadataProviderSelection Select()
        => Provider == null || State != MetadataProviderState.Ready
            ? new MetadataProviderSelection(Provider, State == MetadataProviderState.Ready ? MetadataProviderState.NotConfigured : State,
                                            "No metadata provider is configured.", false)
            : new MetadataProviderSelection(Provider, MetadataProviderState.Ready, "Metadata comes from the fake provider.", false);
}

/// <summary> Sonarr/Radarr lookups from a dictionary keyed by Snacks path. </summary>
internal sealed class FakeArrLookup : IArrIdentityLookup
{
    public ConcurrentDictionary<string, ArrIdentityMatch> Matches { get; } = new(StringComparer.Ordinal);

    public int Refreshes;

    /// <summary> When set, refreshes wait for it (a slow or paused Sonarr/Radarr). </summary>
    public TaskCompletionSource? RefreshBlock { get; set; }

    public ArrIdentityMatch? Find(string snacksPath, ArrSource source)
        => Matches.TryGetValue(snacksPath, out var match) && match.Title.Source == source ? match : null;

    public Task RefreshIfOlderThanAsync(TimeSpan maxAge, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref Refreshes);
        return RefreshBlock?.Task ?? Task.CompletedTask;
    }

    public void Movie(string path, int? tmdbId, string? imdbId = null)
        => Matches[path] = new ArrIdentityMatch(new ArrTitle(ArrSource.Radarr, 1, "Arr Title", 2000, Path.GetDirectoryName(path)!, tmdbId, imdbId, null),
                                                ArrMatchKind.File, []);

    /// <summary> A file Radarr does not track, inside the folder of the movie it does track (<paramref name="title"/>, <paramref name="year"/>). </summary>
    public void MovieFolder(string path, int tmdbId, string title, int year)
        => Matches[path] = new ArrIdentityMatch(new ArrTitle(ArrSource.Radarr, 2, title, year, Path.GetDirectoryName(path)!, tmdbId, null, null),
                                                ArrMatchKind.Folder, []);
}

/// <summary> <see cref="IArtworkStore"/> decorator recording whether the gate was held during an ingest; can block ingests. </summary>
internal sealed class GateCheckingArtworkStore(IArtworkStore inner, LibraryMutationGate gate) : IArtworkStore
{
    private int _violations;
    private int _ingests;

    public int Violations => Volatile.Read(ref _violations);

    public int Ingests => Volatile.Read(ref _ingests);

    public TaskCompletionSource? Block { get; set; }

    public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private async Task CheckAsync(CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _ingests);
        if (gate.IsHeld) Interlocked.Increment(ref _violations);
        if (Block is { } block)
        {
            Entered.TrySetResult();
            await block.Task.WaitAsync(cancellationToken);
        }
    }

    public async Task<ArtworkIngestResult> IngestFromBytesAsync(byte[] bytes, CancellationToken cancellationToken)
    {
        await CheckAsync(cancellationToken);
        if (WriteFailure is { } failure) throw failure();
        return await inner.IngestFromBytesAsync(bytes, cancellationToken);
    }

    public async Task<ArtworkIngestResult> IngestFromFileAsync(string path, CancellationToken cancellationToken)
    {
        await CheckAsync(cancellationToken);
        return await inner.IngestFromFileAsync(path, cancellationToken);
    }

    public async Task<ArtworkIngestResult?> IngestFromUrlAsync(Uri url, CancellationToken cancellationToken)
    {
        await CheckAsync(cancellationToken);
        return await inner.IngestFromUrlAsync(url, cancellationToken);
    }

    public async Task<ArtworkIngestResult?> IngestFromProviderAsync(IMediaMetadataProvider provider, MetadataImageRef image, CancellationToken cancellationToken)
    {
        await CheckAsync(cancellationToken);
        return await inner.IngestFromProviderAsync(provider, image, cancellationToken);
    }

    public Task<ArtworkIngestResult?> ComposeArtistImageAsync(IReadOnlyList<string> coverKeys, CancellationToken cancellationToken)
        => inner.ComposeArtistImageAsync(coverKeys, cancellationToken);

    public ArtworkInfo? GetInfo(string key) => inner.GetInfo(key);

    public int Touches => Volatile.Read(ref _touches);

    private int _touches;

    /// <summary> When set, every store write (ingest, source record) fails with this (disk full, unmounted volume). </summary>
    public Func<Exception>? WriteFailure { get; set; }

    public Task<ArtworkInfo?> TouchAsync(string key, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _touches);
        if (gate.IsHeld) Interlocked.Increment(ref _violations);
        return inner.TouchAsync(key, cancellationToken);
    }

    public Task<ArtworkIngestResult?> FindSourceAsync(string sourceId, CancellationToken cancellationToken)
    {
        if (gate.IsHeld) Interlocked.Increment(ref _violations);
        return inner.FindSourceAsync(sourceId, cancellationToken);
    }

    public Task RememberSourceAsync(string sourceId, string key, CancellationToken cancellationToken)
    {
        if (WriteFailure is { } failure) throw failure();
        return inner.RememberSourceAsync(sourceId, key, cancellationToken);
    }

    public Task<ArtworkVariant?> OpenVariantAsync(string key, int? width, CancellationToken cancellationToken) => inner.OpenVariantAsync(key, width, cancellationToken);

    public Task<ArtworkTrimResult> TrimVariantsAsync(CancellationToken cancellationToken) => inner.TrimVariantsAsync(cancellationToken);

    public Task<ArtworkCollectResult> CollectGarbageAsync(IReadOnlySet<string> referencedKeys, CancellationToken cancellationToken)
        => inner.CollectGarbageAsync(referencedKeys, cancellationToken);

    public Task<bool> DeleteOriginalAsync(string key, TimeSpan minimumAge, CancellationToken cancellationToken) => inner.DeleteOriginalAsync(key, minimumAge, cancellationToken);
}

/// <summary>
///     The library pipeline plus the Catalog area (real artwork store under the temp work dir, matcher, admin service)
///     with the network blocked and the provider/Arr seams replaced. Users join <c>[Collection("EnvConfigOverrides")]</c>.
/// </summary>
internal sealed class MatchingHarness : IDisposable
{
    public MatchingHarness(IMediaMetadataProvider? provider = null, Action<IServiceCollection>? configure = null, bool replaceSelector = true)
    {
        Provider = provider as FakeMetadataProvider ?? new FakeMetadataProvider();
        Selector = new FakeSelector(provider ?? Provider);
        Library = new LibraryHarness(configure: services =>
        {
            services.TryAddSingleton<MediaServerPaths>();
            services.AddMediaCatalog();
            services.TryAddSingleton<CatalogAdminService>();
            services.Replace(ServiceDescriptor.Singleton<IHttpClientFactory>(new HandlerFactory(Network)));
            if (replaceSelector) services.Replace(ServiceDescriptor.Singleton<IMetadataProviderSelector>(Selector));
            services.Replace(ServiceDescriptor.Singleton<IArrIdentityLookup>(Arr));
            services.Replace(ServiceDescriptor.Singleton<IArtworkStore>(sp => new GateCheckingArtworkStore(sp.GetRequiredService<ArtworkStore>(),
                                                                                                         sp.GetRequiredService<LibraryMutationGate>())));
            services.AddSingleton(new CatalogMatchingOptions { Parallelism = 2 });
            configure?.Invoke(services);
        });
        Provider.Gate = Gate;
    }

    public LibraryHarness Library { get; }

    public FakeMetadataProvider Provider { get; }

    public FakeSelector Selector { get; }

    public FakeArrLookup Arr { get; } = new();

    public NetworkBlockedHandler Network { get; } = new();

    public IServiceProvider Services => Library.Services;

    public CatalogMatcher Matcher => Services.GetRequiredService<CatalogMatcher>();

    public CatalogAdminService Admin => Services.GetRequiredService<CatalogAdminService>();

    public LibraryMutationGate Gate => Services.GetRequiredService<LibraryMutationGate>();

    public GateCheckingArtworkStore Store => (GateCheckingArtworkStore)Services.GetRequiredService<IArtworkStore>();

    public CatalogMatchingOptions Options => Services.GetRequiredService<CatalogMatchingOptions>();

    /// <summary> The matcher's in-memory progress. </summary>
    public CatalogMatchSnapshot MatchStatus => Services.GetRequiredService<CatalogMatchStatus>().Current;

    /// <summary> Runs passes until one finds nothing to do (or stops for another reason); returns every pass result. </summary>
    public async Task<List<MatchPassResult>> RunUntilIdleAsync(int maxPasses = 30)
    {
        var results = new List<MatchPassResult>();
        for (var i = 0; i < maxPasses; i++)
        {
            var result = await Matcher.RunPassAsync(CancellationToken.None);
            results.Add(result);
            if (result.Stop != MatchPassStop.Continue) break;
        }
        return results;
    }

    public async Task<CatalogItem> RootAsync(CatalogItemType type, string title)
    {
        await using var db = Library.Db();
        return await db.CatalogItems.AsNoTracking().SingleAsync(i => i.Type == type && i.IdentityKey != null && i.Title == title);
    }

    public async Task<List<CatalogItem>> ChildrenAsync(int showId)
    {
        await using var db = Library.Db();
        return await db.CatalogItems.AsNoTracking().Where(i => i.ParentId == showId || i.GrandparentId == showId)
                       .OrderBy(i => i.Type).ThenBy(i => i.ParentIndex).ThenBy(i => i.Index).ToListAsync();
    }

    /// <summary> Moves the clock forward. </summary>
    public void Advance(TimeSpan by) => Library.Time.Offset += by;

    public void Dispose() => Library.Dispose();
}
