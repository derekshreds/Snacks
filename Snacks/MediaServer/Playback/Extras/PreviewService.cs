using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Snacks.MediaServer.Accounts;
using Snacks.MediaServer.Api.Browse;
using Snacks.MediaServer.Data;
using Snacks.MediaServer.Playback.Encoders;
using Snacks.MediaServer.Playback.Ffmpeg;

namespace Snacks.MediaServer.Playback.Extras;

/// <summary>
///     A card <c>/home</c> may show a preview on: a movie with its default version, or a show with the season
///     whose first regular episode the preview is cut from (the season of the profile's NextUp episode; 1 when unstarted or caught up).
/// </summary>
/// <param name="CardId"> The card's item (a movie or a show). </param>
/// <param name="FileId"> A movie's default version. </param>
/// <param name="Season"> A show's season. </param>
public sealed record PreviewCard(int CardId, int? FileId, int? Season);

/// <summary>
///     The ready motion previews in memory: what <c>/home</c> reads without a statement — loaded once per enabled period
///     from the database, then kept by the preview handler's ready and drop hooks. Each entry knows its version and, for an
///     episode's preview, the episode's show, season and number (a show card's preview is its season's first ready one).
/// </summary>
public sealed class PreviewIndex
{
    /// <summary> One ready preview. </summary>
    /// <param name="AssetId"> <c>MediaAsset.Id</c>. </param>
    /// <param name="FileId"> The version it was cut from. </param>
    /// <param name="UrlKey"> The asset's hex URL key. </param>
    /// <param name="PosterKey"> Its poster's artwork key. </param>
    /// <param name="ShowId"> An episode's show. </param>
    /// <param name="Season"> An episode's season number. </param>
    /// <param name="Episode"> An episode's number. </param>
    public sealed record Entry(int AssetId, int FileId, string UrlKey, string? PosterKey, int? ShowId, int? Season, int? Episode);

    private readonly object _gate = new();
    private readonly Dictionary<int, Entry> _byAsset = new();
    private readonly Dictionary<int, List<Entry>> _byFile = new();
    private readonly Dictionary<(int Show, int Season), List<Entry>> _bySeason = new();
    private readonly HashSet<int> _removed = new();
    private int _period = -1;
    private bool _loading;

    /// <summary> Whether the index holds <paramref name="period"/>'s previews. </summary>
    /// <param name="period"> <see cref="MediaJobService.Period"/>. </param>
    public bool IsLoaded(int period)
    {
        lock (_gate) return _period == period && !_loading;
    }

    /// <summary> Starts loading <paramref name="period"/> (hooks meanwhile still apply: a removal is remembered, an addition kept). </summary>
    /// <param name="period"> <see cref="MediaJobService.Period"/>. </param>
    public void BeginLoad(int period)
    {
        lock (_gate)
        {
            if (_period != period)
            {
                _byAsset.Clear();
                _byFile.Clear();
                _bySeason.Clear();
                _removed.Clear();
            }
            _period  = period;
            _loading = true;
        }
    }

    /// <summary> Ends a load with the database's ready previews (merged: never one removed meanwhile). </summary>
    /// <param name="entries"> Every ready preview of the current generator. </param>
    public void EndLoad(IEnumerable<Entry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        lock (_gate)
        {
            foreach (var entry in entries)
                if (!_removed.Contains(entry.AssetId) && !_byAsset.ContainsKey(entry.AssetId)) AddLocked(entry);
            _loading = false;
        }
    }

    /// <summary> Gives up a load (it is tried again on the next request). </summary>
    public void FailLoad()
    {
        lock (_gate)
        {
            _loading = false;
            _period  = -1;
        }
    }

    /// <summary> A preview became ready. </summary>
    /// <param name="entry"> It. </param>
    public void Add(Entry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        lock (_gate)
        {
            _removed.Remove(entry.AssetId);
            RemoveLocked(entry.AssetId);
            AddLocked(entry);
        }
    }

    /// <summary> A preview was dropped (eviction, a changed version, a purge). </summary>
    /// <param name="assetId"> <c>MediaAsset.Id</c>. </param>
    public void Remove(int assetId)
    {
        lock (_gate)
        {
            RemoveLocked(assetId);
            if (_removed.Count > 100_000) _removed.Clear();
            _removed.Add(assetId);
        }
    }

    private void AddLocked(Entry entry)
    {
        _byAsset[entry.AssetId] = entry;
        if (!_byFile.TryGetValue(entry.FileId, out var files)) _byFile[entry.FileId] = files = [];
        files.Add(entry);
        if (entry is { ShowId: { } show, Season: { } season, Episode: >= 1 and <= 3 })
        {
            if (!_bySeason.TryGetValue((show, season), out var episodes)) _bySeason[(show, season)] = episodes = [];
            episodes.Add(entry);
        }
    }

    private void RemoveLocked(int assetId)
    {
        if (!_byAsset.Remove(assetId, out var entry)) return;
        if (_byFile.TryGetValue(entry.FileId, out var files) && files.RemoveAll(e => e.AssetId == assetId) > 0 && files.Count == 0) _byFile.Remove(entry.FileId);
        if (entry is { ShowId: { } show, Season: { } season } && _bySeason.TryGetValue((show, season), out var episodes)
            && episodes.RemoveAll(e => e.AssetId == assetId) > 0 && episodes.Count == 0)
            _bySeason.Remove((show, season));
    }

    /// <summary> The newest ready preview of a version. </summary>
    /// <param name="fileId"> <c>LibraryFile.Id</c>. </param>
    public Entry? ByFile(int fileId)
    {
        lock (_gate) return _byFile.TryGetValue(fileId, out var files) ? files.MaxBy(e => e.AssetId) : null;
    }

    /// <summary> A show's season's preview: its lowest-numbered regular episode (1–3) that has one. </summary>
    /// <param name="showId"> The show. </param>
    /// <param name="season"> The season number. </param>
    public Entry? ByShowSeason(int showId, int season)
    {
        lock (_gate)
            return _bySeason.TryGetValue((showId, season), out var episodes)
                ? episodes.OrderBy(e => e.Episode).ThenByDescending(e => e.AssetId).First()
                : null;
    }

    /// <summary> Ready previews held. </summary>
    public int Count
    {
        get { lock (_gate) return _byAsset.Count; }
    }
}

/// <summary> A ready preview handed to a card. </summary>
/// <param name="Url"> <c>/api/media/v1/previews/{token}.mp4</c>. </param>
/// <param name="PosterKey"> The artwork-store key of its first frame (the caller makes the artwork token URL), or null. </param>
public sealed record PreviewRef(string Url, string? PosterKey);

/// <summary>
///     Motion previews for <c>/home</c> and the idle path:
///     <list type="bullet">
///         <item><see cref="ReadyAsync"/> — the ready previews of a page's cards from memory (<see cref="PreviewIndex"/>), only of
///               versions in a library the profile may use; the cards without one are queued as
///               <see cref="MediaJobPriority.HomeCandidate"/> — at most <see cref="HomeBudget"/> per page, each title at most once
///               per <see cref="PreviewOptions.RequestWindow"/>, off the request (a page never waits for or starts an encode), and
///               only for a file on disk long enough to have a window.</item>
///         <item><see cref="NextAsync"/> (idle backfill, <see cref="MediaJobPriority.Backfill"/>) — only the titles a Home list can show
///               (<see cref="HomeCandidatesAsync"/>), in Home's order, so the first look at a list finds them ready; never a title
///               on no list, and never once ready previews use 80 % of <c>PreviewCacheMaxGb</c> (no make–evict churn). Previews run
///               after every other kind's work of their priority, and after all intro and credits detection
///               (<see cref="MediaJobQueue.Compare"/>).</item>
///     </list>
///     Nothing happens while <c>PreviewsEnabled</c> is off (or the media server is off).
/// </summary>
public sealed class PreviewService : IMediaJobBackfill
{
    /// <summary> Cards of one <c>/home</c> response whose missing preview may be queued. </summary>
    public const int HomeBudget = 12;

    /// <summary> Share of the cap above which the idle path asks for no more previews. </summary>
    public const double BackfillCapShare = 0.8;

    private readonly MediaJobService _jobs;
    private readonly IDbContextFactory<MediaServerDbContext> _contexts;
    private readonly MediaServerSettingsStore _settings;
    private readonly PreviewOptions _options;
    private readonly PlaybackEncoderRegistry? _encoders;
    private readonly ILogger<PreviewService>? _logger;
    private readonly PreviewIndex _index;
    private readonly ConcurrentDictionary<int, DateTime> _asked = new();
    private readonly ConcurrentDictionary<(int Show, int Season), DateTime> _askedSeasons = new();
    private readonly SemaphoreSlim _resolver = new(1, 1);
    private readonly SemaphoreSlim _loader = new(1, 1);
    private readonly Func<DateTime> _clock;

    /// <summary> Creates the service (DI). </summary>
    /// <param name="jobs"> The background media-job service. </param>
    /// <param name="contexts"> mediaserver.db. </param>
    /// <param name="settings"> Settings (<c>PreviewsEnabled</c>, <c>PreviewCacheMaxGb</c>, <c>HomeMinGenreRowItems</c>). </param>
    /// <param name="options"> Tunables. </param>
    /// <param name="index"> The ready previews in memory (kept by the preview handler's hooks). </param>
    /// <param name="logger"> Logger. </param>
    /// <param name="encoders"> Tone-mapper validation (whether an HDR source can have a preview); optional. </param>
    public PreviewService(MediaJobService jobs, IDbContextFactory<MediaServerDbContext> contexts, MediaServerSettingsStore settings, PreviewOptions options,
                          PreviewIndex index, ILogger<PreviewService>? logger = null, PlaybackEncoderRegistry? encoders = null)
        : this(jobs, contexts, settings, options, index, logger, encoders, null) { }

    internal PreviewService(MediaJobService jobs, IDbContextFactory<MediaServerDbContext> contexts, MediaServerSettingsStore settings, PreviewOptions options,
                            PreviewIndex index, ILogger<PreviewService>? logger, PlaybackEncoderRegistry? encoders, Func<DateTime>? clock)
    {
        ArgumentNullException.ThrowIfNull(index);
        _index    = index;
        ArgumentNullException.ThrowIfNull(jobs);
        ArgumentNullException.ThrowIfNull(contexts);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(options);
        _jobs     = jobs;
        _contexts = contexts;
        _settings = settings;
        _options  = options;
        _logger   = logger;
        _encoders = encoders;
        _clock    = clock ?? (() => DateTime.UtcNow);
    }

    /// <inheritdoc/>
    public MediaAssetKind Kind => MediaAssetKind.Preview;

    /// <summary> Whether previews are listed and made now (the setting, and the media-job service running). </summary>
    public bool Enabled => !_options.Disabled && _settings.Current.PreviewsEnabled && _jobs.IsRunning;

    /******************************************************************
     *  /home
     ******************************************************************/

    /// <summary>
    ///     The ready previews of a page's <paramref name="cards"/> (card id → preview), from memory (<see cref="PreviewIndex"/>: no
    ///     statement; the index is loaded once per enabled period): a movie's of its default version, a show's of its season's first
    ///     regular episode — and, for a profile limited to some libraries, only of a version in one it may use (one statement, only
    ///     then). Cards without one are queued (<see cref="HomeBudget"/>, in page order; never waited for). Each preview handed out is
    ///     touched (eviction is least recently used).
    /// </summary>
    /// <param name="db"> The request's context. </param>
    /// <param name="principal"> The profile. </param>
    /// <param name="cards"> The page's cards, in page order (featured first). </param>
    /// <param name="cancellationToken"> Cancellation. </param>
    public async Task<IReadOnlyDictionary<int, PreviewRef>> ReadyAsync(MediaServerDbContext db, PlayerPrincipal principal, IReadOnlyList<PreviewCard> cards,
                                                                       CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(principal);
        ArgumentNullException.ThrowIfNull(cards);
        var result = new Dictionary<int, PreviewRef>();
        if (cards.Count == 0 || !Enabled || principal.Policy is not { } policy) return result;         // no policy: fail closed, as PlayerPolicy does
        if (!_index.IsLoaded(_jobs.Period)) await LoadAsync(db, cancellationToken).ConfigureAwait(false);

        var found = new List<(PreviewCard Card, PreviewIndex.Entry Entry)>();
        var missing = new List<PreviewCard>();
        foreach (var card in cards)
        {
            var entry = card.FileId is { } file ? _index.ByFile(file) : card.Season is { } season ? _index.ByShowSeason(card.CardId, season) : null;
            if (entry != null && TrickplayLayout.IsKey(entry.UrlKey)) found.Add((card, entry));
            else missing.Add(card);
        }
        if (found.Count > 0 && !policy.AllLibraries)
        {
            // Library access applies to files: only a version in a library this profile may use.
            var ids = found.Select(f => f.Entry.FileId).Distinct().ToArray();
            var allowed = policy.LibraryIds.ToArray();
            var usable = (await db.LibraryFileMembers.AsNoTracking().Where(m => ids.Contains(m.LibraryFileId) && allowed.Contains(m.LibraryId))
                                  .Select(m => m.LibraryFileId).Distinct().ToListAsync(cancellationToken).ConfigureAwait(false)).ToHashSet();
            found = found.Where(f => usable.Contains(f.Entry.FileId)).ToList();
        }
        foreach (var (card, entry) in found)
        {
            result[card.CardId] = new PreviewRef(PreviewGenerator.Url(entry.UrlKey), entry.PosterKey);
            _jobs.Touch(entry.AssetId);
        }
        if (missing.Count > 0) Queue(missing);
        return result;
    }

    /// <summary> Loads the index for this enabled period: every ready preview of the current generator with its episode's place (one statement). </summary>
    private async Task LoadAsync(MediaServerDbContext db, CancellationToken cancellationToken)
    {
        await _loader.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var period = _jobs.Period;
            if (_index.IsLoaded(period)) return;
            _index.BeginLoad(period);
            try
            {
                _index.EndLoad(await QueryAsync(db, null, cancellationToken).ConfigureAwait(false));
            }
            catch
            {
                _index.FailLoad();
                throw;
            }
        }
        finally
        {
            _loader.Release();
        }
    }

    /// <summary> Ready previews of the current generator (all, or the one <paramref name="assetId"/>), each with its episode's show, season and number. </summary>
    internal static async Task<List<PreviewIndex.Entry>> QueryAsync(MediaServerDbContext db, int? assetId, CancellationToken cancellationToken)
    {
        var generator = PreviewPlan.GeneratorVersion;
        var assets = db.MediaAssets.AsNoTracking()
                       .Where(a => a.Kind == MediaAssetKind.Preview && a.State == MediaAssetState.Ready && a.UrlKey != null && a.GeneratorVersion == generator);
        if (assetId is { } id) assets = assets.Where(a => a.Id == id);
        var rows = await (from a in assets
                          join item in db.CatalogItems.AsNoTracking() on a.CatalogItemId equals (int?)item.Id into joined
                          from e in joined.DefaultIfEmpty()
                          select new
                          {
                              a.Id, a.LibraryFileId, a.UrlKey, a.ArtworkKey,
                              Episode = e != null && e.Type == CatalogItemType.Episode, Show = e != null ? e.GrandparentId : null,
                              Season = e != null ? e.ParentIndex : null, Number = e != null ? e.Index : null,
                          })
                         .ToListAsync(cancellationToken).ConfigureAwait(false);
        return rows.Select(r => new PreviewIndex.Entry(r.Id, r.LibraryFileId, r.UrlKey!, r.ArtworkKey, r.Episode ? r.Show : null, r.Episode ? r.Season : null,
                                                       r.Episode ? r.Number : null)).ToList();
    }

    /// <summary>
    ///     Queues the first <see cref="HomeBudget"/> cards not asked for within the window, on one background resolver (a page while
    ///     it runs adds nothing): a movie's default version, a show's season's first available regular episode's.
    /// </summary>
    private void Queue(List<PreviewCard> missing)
    {
        var now = _clock();
        var batch = new List<PreviewCard>();
        foreach (var card in missing)
        {
            if (batch.Count >= HomeBudget) break;
            var at = card.FileId is { } file ? _asked.GetValueOrDefault(file) : _askedSeasons.GetValueOrDefault((card.CardId, card.Season ?? 1));
            if (now - at < _options.RequestWindow) continue;
            batch.Add(card);
        }
        if (batch.Count == 0 || !_resolver.Wait(0)) return;
        if (_asked.Count > 50_000) _asked.Clear();
        if (_askedSeasons.Count > 50_000) _askedSeasons.Clear();
        foreach (var card in batch)
            if (card.FileId is { } file) _asked[file] = now;
            else _askedSeasons[(card.CardId, card.Season ?? 1)] = now;
        _ = Task.Run(async () =>
        {
            try
            {
                await using var db = await _contexts.CreateDbContextAsync(CancellationToken.None).ConfigureAwait(false);
                foreach (var card in batch)
                {
                    int itemId, fileId;
                    if (card.FileId is { } file) (itemId, fileId) = (card.CardId, file);
                    else
                    {
                        var season = card.Season ?? 1;
                        var first = await db.CatalogItems.AsNoTracking()
                                            .Where(e => e.Type == CatalogItemType.Episode && e.GrandparentId == card.CardId && e.ParentIndex == season && e.Index >= 1
                                                        && e.IsAvailable && e.DefaultFileId != null)
                                            .OrderBy(e => e.Index).ThenBy(e => e.Id).Select(e => new { e.Id, File = e.DefaultFileId!.Value })
                                            .FirstOrDefaultAsync().ConfigureAwait(false);
                        if (first == null) continue;
                        (itemId, fileId) = (first.Id, first.File);
                    }
                    var row = await db.LibraryFiles.AsNoTracking().FirstOrDefaultAsync(f => f.Id == fileId && f.MissingSince == null).ConfigureAwait(false);
                    if (row != null && !WaitingForSource(row) && RequestFor(row, itemId) is { } request)
                        await _jobs.RequestAsync(request with { Priority = MediaJobPriority.HomeCandidate }, CancellationToken.None).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or IOException or Microsoft.Data.Sqlite.SqliteException)
            {
                _logger?.LogDebug(ex, "Previews: queueing a page's previews failed");
            }
            finally
            {
                _resolver.Release();
            }
        });
    }

    // A temporarily parked file and a replacement awaiting new stream facts remain eligible later.
    private bool WaitingForSource(LibraryFile file) => file.NextProbeAt != null || _jobs.TranscoderBusy(file.Path);

    /// <summary>
    ///     The job request of <paramref name="file"/>'s preview, or null when it can have none: not on disk, or no window (too short,
    ///     no picture, Dolby Vision profile 5) — and, when <paramref name="strict"/> (<c>/home</c>), HDR while this host's validation
    ///     found no CPU tone mapper (the idle path asks anyway, so the job records the version as unavailable once).
    /// </summary>
    /// <param name="file"> The version. </param>
    /// <param name="itemId"> The item it belongs to (the movie or the episode). </param>
    /// <param name="strict"> Whether a request that would only end unavailable is left out. </param>
    internal MediaJobRequest? RequestFor(LibraryFile file, int itemId, bool strict = true)
    {
        if (PreviewPlan.For(file) is not { } plan || !File.Exists(file.Path) || (strict && plan.ToneMap && !ToneMapPossible(file))) return null;
        return new MediaJobRequest
        {
            Kind = MediaAssetKind.Preview, ContentKey = plan.ContentKey(file), LibraryFileId = file.Id, FileSize = file.Size, FileMtime = file.Mtime,
            GeneratorVersion = PreviewPlan.GeneratorVersion, ParamsJson = plan.ToJson(), Units = PreviewGenerator.Units, Priority = MediaJobPriority.Backfill,
            CatalogItemId = itemId,
        };
    }

    /// <summary> Whether an HDR file can be tone-mapped on the CPU here (before the host's validation: the job decides). </summary>
    private bool ToneMapPossible(LibraryFile file)
    {
        var results = _encoders?.ToneMapperResults;
        if (results is not { Count: > 0 }) return true;
        var hlg = file.HdrFormat == HdrFormat.Hlg || string.Equals(file.ColorTransfer, "arib-std-b67", StringComparison.OrdinalIgnoreCase);
        var zscale = results.Where(r => r.Mapper == ToneMappers.Name(ToneMapper.Zscale) && r.Passed).ToList();
        return zscale.Any(r => !r.Consumer.EndsWith("+hlg", StringComparison.Ordinal)) && (!hlg || zscale.Any(r => r.Consumer.EndsWith("+hlg", StringComparison.Ordinal)));
    }

    /******************************************************************
     *  Idle backfill
     ******************************************************************/

    /// <summary> Shortest runtime that can hold a window without chapters (0.58 · D ≥ 20 s), for the idle path's statement. </summary>
    internal const double MinimumSeconds = PreviewPlan.ClipSeconds / (PreviewPlan.EndFraction - PreviewPlan.SkipStartFraction);

    /// <inheritdoc/>
    public async Task<IReadOnlyList<MediaJobRequest>> NextAsync(MediaServerDbContext db, int max, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(db);
        if (!Enabled) return [];
        var settings = _settings.Current;
        var cap = (long)Math.Max(1, settings.PreviewCacheMaxGb) << 30;
        var used = await db.MediaAssets.Where(a => a.Kind == MediaAssetKind.Preview && a.State == MediaAssetState.Ready).SumAsync(a => a.Bytes, cancellationToken)
                           .ConfigureAwait(false);
        if (used >= cap * BackfillCapShare) return [];
        var candidates = await HomeCandidatesAsync(db, settings.HomeMinGenreRowItems, cancellationToken).ConfigureAwait(false);
        if (candidates.Count == 0) return [];
        var generator = PreviewPlan.GeneratorVersion;
        var minimum = MinimumSeconds;
        var take = Math.Max(1, max);

        // A movie's default version; a show's S1 E1 (its first regular episode) — what a new or caught-up viewer's card shows.
        var movies = await db.CatalogItems.AsNoTracking()
                             .Where(i => candidates.Contains(i.Id) && i.Type == CatalogItemType.Movie && i.DefaultFileId != null)
                             .Select(i => new CardFile(i.Id, i.Id, i.DefaultFileId!.Value)).ToListAsync(cancellationToken).ConfigureAwait(false);
        var shows = await (from show in db.CatalogItems.AsNoTracking()
                           where candidates.Contains(show.Id) && show.Type == CatalogItemType.Show
                           // (Scalar subqueries: an IQueryable held in a range variable cannot be projected.)
                           let episodeId = db.CatalogItems.Where(e => e.Type == CatalogItemType.Episode && e.GrandparentId == show.Id && e.ParentIndex > 0
                                                                      && e.IsAvailable && e.DefaultFileId != null)
                                             .OrderBy(e => e.ParentIndex).ThenBy(e => e.Index).ThenBy(e => e.Id).Select(e => (int?)e.Id).FirstOrDefault()
                           where episodeId != null
                           let fileId = db.CatalogItems.Where(e => e.Id == episodeId).Select(e => e.DefaultFileId).FirstOrDefault()
                           where fileId != null
                           select new CardFile(show.Id, episodeId!.Value, fileId!.Value)).ToListAsync(cancellationToken).ConfigureAwait(false);
        var byCard = movies.Concat(shows).ToDictionary(c => c.CardId);

        // Versions on disk, long enough for a window, and without a preview of this generator (any state: queued, failed, made).
        var fileIds = byCard.Values.Select(c => c.FileId).Where(id => !_ineligible.ContainsKey(id)).Distinct().ToArray();
        var files = await db.LibraryFiles.AsNoTracking()
                            .Where(f => fileIds.Contains(f.Id) && f.MissingSince == null && f.DurationSeconds >= minimum
                                        && !db.MediaAssets.Any(a => a.Kind == MediaAssetKind.Preview && a.LibraryFileId == f.Id && a.GeneratorVersion == generator))
                            .ToDictionaryAsync(f => f.Id, cancellationToken).ConfigureAwait(false);
        var requests = new List<MediaJobRequest>();
        foreach (var cardId in candidates)
        {
            if (requests.Count >= take) break;
            if (!byCard.TryGetValue(cardId, out var card) || !files.Remove(card.FileId, out var file)) continue;
            if (WaitingForSource(file)) continue;
            // A version that cannot have a window (its chapters leave none) or is not on disk is skipped from now on (no row is made).
            if (RequestFor(file, card.ItemId, strict: false) is not { } request)
            {
                if (_ineligible.Count < 10_000) _ineligible[card.FileId] = 0;
                continue;
            }
            requests.Add(request with { Priority = MediaJobPriority.Backfill });
        }
        return requests;
    }

    /// <summary>
    ///     The titles a Home list can show, in Home's order, each once: featured's recent and My List picks, Recently added movies,
    ///     New episodes, every profile's My List, and the rows of the largest movie genres that reach the floor — as a profile that may
    ///     see every library sees them (<see cref="HomeQuery"/>'s rules and sizes). Featured's seeded never-watched picks are left
    ///     out: they could be any title, and <c>/home</c> queues them as it shows them (<see cref="ReadyAsync"/>).
    /// </summary>
    /// <param name="db"> A context. </param>
    /// <param name="minGenreRowItems"> Fewest titles a genre row needs to be shown (<c>HomeMinGenreRowItems</c>). </param>
    /// <param name="cancellationToken"> Cancellation. </param>
    internal static async Task<List<int>> HomeCandidatesAsync(MediaServerDbContext db, int minGenreRowItems, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(db);
        var available = db.CatalogItems.AsNoTracking().Where(i => i.IsAvailable);
        var titles = available.Where(i => i.Type == CatalogItemType.Movie || i.Type == CatalogItemType.Show);
        var ids = new List<int>();

        // Featured's recent picks: titles with a backdrop and a logo, by their newest episode (an unrestricted profile's date).
        ids.AddRange(await titles.Where(i => i.BackdropKey != null && i.LogoKey != null)
                                 .OrderByDescending(i => i.LastLeafAddedAt ?? i.AddedAt).ThenByDescending(i => i.Id).Select(i => i.Id)
                                 .Take(HomeQuery.FeaturedRecentPool).ToListAsync(cancellationToken).ConfigureAwait(false));
        // Recently added movies; New episodes (shows by their newest episode).
        ids.AddRange(await available.Where(i => i.Type == CatalogItemType.Movie).OrderByDescending(i => i.AddedAt).ThenByDescending(i => i.Id)
                                    .Select(i => i.Id).Take(HomeQuery.RowSize).ToListAsync(cancellationToken).ConfigureAwait(false));
        ids.AddRange(await available.Where(i => i.Type == CatalogItemType.Show).OrderByDescending(i => i.LastLeafAddedAt ?? i.AddedAt)
                                    .ThenByDescending(i => i.Id).Select(i => i.Id).Take(HomeQuery.RowSize).ToListAsync(cancellationToken).ConfigureAwait(false));

        // Every profile's My List row (it lists unavailable titles too, so they count for its length) and featured's My List picks.
        var listed = await (from s in db.UserItemStates.AsNoTracking()
                            where s.InMyList
                            join i in db.CatalogItems.AsNoTracking() on s.CatalogItemId equals i.Id
                            where i.Type == CatalogItemType.Movie || i.Type == CatalogItemType.Show
                            select new { s.PlayerUserId, i.Id, s.MyListAddedAt, Stage = i.IsAvailable && i.BackdropKey != null && i.LogoKey != null })
                           .ToListAsync(cancellationToken).ConfigureAwait(false);
        foreach (var profile in listed.GroupBy(l => l.PlayerUserId))
        {
            var ordered = profile.OrderByDescending(l => l.MyListAddedAt).ThenBy(l => l.Id).ToList();
            ids.AddRange(ordered.Where(l => l.Stage).Take(HomeQuery.FeaturedListedPool).Select(l => l.Id));
            ids.AddRange(ordered.Take(HomeQuery.RowSize).Select(l => l.Id));
        }

        // The genre rows: Home picks three of the largest movie genres a few hours at a time, so every one of them counts.
        var genres = await (from i in available
                            where i.Type == CatalogItemType.Movie
                            join link in db.ItemGenres on i.Id equals link.CatalogItemId
                            group link by link.GenreId into g
                            orderby g.Count() descending, g.Key
                            select g.Key).Take(HomeQuery.GenrePool).ToListAsync(cancellationToken).ConfigureAwait(false);
        var floor = Math.Clamp(minGenreRowItems, 1, HomeQuery.RowSize);
        foreach (var genreId in genres)
        {
            var row = await (from i in titles
                             where i.PosterKey != null && db.ItemGenres.Any(link => link.CatalogItemId == i.Id && link.GenreId == genreId)
                             orderby i.CommunityRating == null, i.CommunityRating descending, i.Id
                             select i.Id).Take(HomeQuery.RowSize).ToListAsync(cancellationToken).ConfigureAwait(false);
            if (row.Count >= floor) ids.AddRange(row);                 // a thinner genre is never a row
        }
        return ids.Distinct().ToList();
    }

    private readonly ConcurrentDictionary<int, byte> _ineligible = new();

    /// <summary> A card (a movie or a show), the item its preview belongs to (the movie or the episode) and that item's version. </summary>
    private sealed record CardFile(int CardId, int ItemId, int FileId);
}
