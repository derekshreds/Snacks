using System.Globalization;
using Snacks.MediaServer.Catalog.Providers;
using Snacks.Models;

namespace Snacks.MediaServer.Catalog.Arr;

/// <summary> Admin-facing state of one Arr catalog. </summary>
/// <param name="Source"> Radarr or Sonarr. </param>
/// <param name="Configured"> The integration is enabled with a usable URL and key. </param>
/// <param name="RefreshedAt"> UTC time of the last successful refresh. </param>
/// <param name="Titles"> Movies/series indexed. </param>
/// <param name="Files"> Files indexed. </param>
/// <param name="LastError"> Credential-free reason the last refresh failed, or <see langword="null"/>. </param>
/// <param name="NextAttemptAt"> UTC time of the next refresh attempt after a failure. </param>
public sealed record ArrCatalogStatus(ArrSource Source, bool Configured, DateTime? RefreshedAt, int Titles, int Files, string? LastError, DateTime? NextAttemptAt);

/// <summary>
///     Network-free Sonarr/Radarr identity lookups for the matcher (<see cref="ArrIdentityCatalog"/>; tests substitute a fake).
/// </summary>
public interface IArrIdentityLookup
{
    /// <summary> The Arr title/file <paramref name="snacksPath"/> belongs to, or <see langword="null"/> (never throws, never uses the network). </summary>
    /// <param name="snacksPath"> A file path as Snacks sees it. </param>
    /// <param name="source"> Radarr (movies) or Sonarr (episodes). </param>
    ArrIdentityMatch? Find(string snacksPath, ArrSource source);

    /// <summary>
    ///     Refreshes each configured catalog older than <paramref name="maxAge"/> (call outside any gate). Callers queued
    ///     behind a running refresh share its result instead of downloading the lists again.
    /// </summary>
    /// <param name="maxAge"> Maximum acceptable age. </param>
    /// <param name="cancellationToken"> Cancels the refresh. </param>
    Task RefreshIfOlderThanAsync(TimeSpan maxAge, CancellationToken cancellationToken);
}

/// <summary>
///     The cached Sonarr/Radarr catalogs behind <see cref="ArrIdentityHintSource"/>.
///     <list type="bullet">
///         <item><b>Network-free reads.</b> <see cref="Find"/> only reads an immutable snapshot (swapped atomically by a
///         refresh), so it is safe inside the scanner's gated batch and never throws. A snapshot is ignored when the
///         integration was disabled or its URL/key changed since it was built.</item>
///         <item><b>Refreshes</b> run in <see cref="ArrCatalogRefreshWorker"/> (only while the media server is on, a video
///         library exists and demo mode is off) every <see cref="RefreshInterval"/>, at once after a connection change,
///         and on <see cref="RequestRefresh"/>; the matcher refreshes a stale catalog through
///         <see cref="RefreshIfOlderThanAsync"/> (one download per stale catalog, however many passes ask). Radarr: one
///         <c>/movie</c> call (files are embedded). Sonarr: one <c>/series</c> call, then <c>episodefile</c> +
///         <c>episode</c> calls only for series whose file count, size on disk, folder or ids changed since the last
///         refresh (and for all of them once a day) — so a steady library costs one request per Arr per interval.</item>
///         <item><b>Failures</b> keep the previous snapshot (same connection), back off 1 → 30 minutes (or the
///         <c>Retry-After</c>), and are reported in <see cref="GetStatus"/>; a rejected key is a configuration error.</item>
///     </list>
/// </summary>
public sealed class ArrIdentityCatalog : IArrIdentityLookup
{
    /// <summary> Regular refresh interval. </summary>
    public static readonly TimeSpan RefreshInterval = TimeSpan.FromMinutes(60);

    /// <summary> Every series' files are re-read at least this often (catches renumbering without file changes). </summary>
    public static readonly TimeSpan FullRefreshInterval = TimeSpan.FromHours(24);

    private static readonly TimeSpan MinBackoff = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan MaxBackoff = TimeSpan.FromMinutes(30);

    private readonly ICatalogIntegrations _integrations;
    private readonly ArrCatalogClient     _client;
    private readonly TimeProvider         _time;
    private readonly SemaphoreSlim        _refreshLock = new(1, 1);
    private readonly SemaphoreSlim        _wake = new(0, 1);
    private volatile SourceState          _radarr = SourceState.Empty(ArrSource.Radarr);
    private volatile SourceState          _sonarr = SourceState.Empty(ArrSource.Sonarr);
    private volatile bool                 _refreshRequested;

    /// <summary> Per-series cache: the series' change stamp and its files. </summary>
    private sealed record SeriesEntry(string Stamp, IReadOnlyList<ArrFile> Files);

    private sealed record SourceState(
        ArrSource Source, string? Fingerprint, ArrIdentityIndex Index, DateTime? RefreshedAt, DateTime? FullRefreshedAt,
        string? LastError, DateTime? NextAttemptAt, int Failures, IReadOnlyDictionary<int, SeriesEntry> Series)
    {
        public static SourceState Empty(ArrSource source)
            => new(source, null, ArrIdentityIndex.Empty, null, null, null, null, 0, new Dictionary<int, SeriesEntry>());
    }

    /// <summary> Creates the catalog. </summary>
    /// <param name="integrations"> Sonarr/Radarr settings. </param>
    /// <param name="clients"> HTTP client factory (<c>MediaServer.Arr</c>). </param>
    /// <param name="limiter"> Shared request limiter. </param>
    /// <param name="time"> Clock. </param>
    public ArrIdentityCatalog(ICatalogIntegrations integrations, IHttpClientFactory clients, ProviderRequestLimiter limiter, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(integrations);
        ArgumentNullException.ThrowIfNull(clients);
        ArgumentNullException.ThrowIfNull(limiter);
        ArgumentNullException.ThrowIfNull(time);
        _integrations = integrations;
        _client       = new ArrCatalogClient(clients, limiter);
        _time         = time;
    }

    /// <summary> Deadline of one Sonarr/Radarr request, body included (tests shorten it). </summary>
    internal TimeSpan RequestTimeout
    {
        get => _client.RequestTimeout;
        set => _client.RequestTimeout = value;
    }

    /******************************************************************
     *  Network-free reads
     ******************************************************************/

    /// <summary>
    ///     The Arr title/file <paramref name="snacksPath"/> belongs to in <paramref name="source"/>'s cached catalog, or
    ///     <see langword="null"/> (unknown, ambiguous, integration off or changed, nothing cached yet). Never touches the
    ///     network and never throws.
    /// </summary>
    /// <param name="snacksPath"> A file path as Snacks sees it. </param>
    /// <param name="source"> Radarr (movies) or Sonarr (episodes). </param>
    public ArrIdentityMatch? Find(string snacksPath, ArrSource source)
    {
        try
        {
            var state = source == ArrSource.Radarr ? _radarr : _sonarr;
            if (state.Fingerprint == null || state.Index.FileCount + state.Index.TitleCount == 0) return null;
            var connection = ArrConnection.From(source, ConfigOf(source));
            if (connection == null || connection.Fingerprint != state.Fingerprint) return null;
            return state.Index.Find(snacksPath);
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "Media server: {Source} identity lookup failed", source);
            return null;
        }
    }

    /// <summary> State of one catalog for the admin UI. </summary>
    /// <param name="source"> Radarr or Sonarr. </param>
    public ArrCatalogStatus GetStatus(ArrSource source)
    {
        var state = source == ArrSource.Radarr ? _radarr : _sonarr;
        var connection = ArrConnection.From(source, ConfigOf(source));
        var current = connection != null && connection.Fingerprint == state.Fingerprint;
        return new ArrCatalogStatus(source, connection != null, current ? state.RefreshedAt : null, current ? state.Index.TitleCount : 0,
                                    current ? state.Index.FileCount : 0, current ? state.LastError : null, current ? state.NextAttemptAt : null);
    }

    /******************************************************************
     *  Refresh
     ******************************************************************/

    /// <summary> Asks the worker to refresh both catalogs soon (e.g. before a matching pass). </summary>
    public void RequestRefresh()
    {
        _refreshRequested = true;
        try { _wake.Release(); } catch (SemaphoreFullException) { /* already signalled */ }
    }

    /// <summary> Waits up to <paramref name="timeout"/> for <see cref="RequestRefresh"/> (the worker's sleep). </summary>
    /// <param name="timeout"> Maximum wait. </param>
    /// <param name="cancellationToken"> Cancels the wait. </param>
    internal async Task WaitForWorkAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        await _wake.WaitAsync(timeout, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    ///     Refreshes each configured catalog that is due (connection changed, never built, older than
    ///     <see cref="RefreshInterval"/>, or a refresh was requested) and not backing off; clears the snapshot of an
    ///     integration that was switched off. Serialized; network I/O happens here only.
    /// </summary>
    /// <param name="force"> Refresh even when not due (still honours a failure backoff). </param>
    /// <param name="cancellationToken"> Cancels the refresh. </param>
    public Task RefreshDueAsync(bool force, CancellationToken cancellationToken)
        => RefreshLockedAsync((_, _) => force, cancellationToken);

    /// <summary>
    ///     Refreshes each configured catalog older than <paramref name="maxAge"/> (for the matcher, outside any gate). The
    ///     age is checked again, per catalog, once the refresh lock is held: a caller that queued behind a running
    ///     refresh — a matcher pass that stopped waiting for a slow list — finds the catalog fresh when that refresh ends
    ///     and downloads nothing, and a catalog that is fresh is never downloaded because the other one is stale (e.g.
    ///     while that one backs off). A pending <see cref="RequestRefresh"/> still refreshes both.
    /// </summary>
    /// <param name="maxAge"> Maximum acceptable age. </param>
    /// <param name="cancellationToken"> Cancels the refresh. </param>
    public Task RefreshIfOlderThanAsync(TimeSpan maxAge, CancellationToken cancellationToken)
    {
        // Lock-free fast path: nothing to do while both catalogs are fresh.
        var now = _time.GetUtcNow().UtcDateTime;
        return IsOlderThan(_radarr, maxAge, now) || IsOlderThan(_sonarr, maxAge, now)
            ? RefreshLockedAsync((state, lockedAt) => IsOlderThan(state, maxAge, lockedAt), cancellationToken)
            : Task.CompletedTask;
    }

    /// <summary>
    ///     Takes the refresh lock, then refreshes each catalog <paramref name="requested"/> asks for (judged on the state
    ///     and the time once the lock is held) or that is due anyway. Consumes a pending <see cref="RequestRefresh"/>.
    /// </summary>
    /// <param name="requested"> Whether a catalog must be refreshed now, given its state and the current time. </param>
    /// <param name="cancellationToken"> Cancels the wait and the refresh. </param>
    private async Task RefreshLockedAsync(Func<SourceState, DateTime, bool> requested, CancellationToken cancellationToken)
    {
        await _refreshLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var explicitRequest = _refreshRequested;
            _refreshRequested = false;
            var radarr = explicitRequest || requested(_radarr, _time.GetUtcNow().UtcDateTime);
            _radarr = await RefreshSourceAsync(_radarr, radarr, cancellationToken).ConfigureAwait(false);
            var sonarr = explicitRequest || requested(_sonarr, _time.GetUtcNow().UtcDateTime);
            _sonarr = await RefreshSourceAsync(_sonarr, sonarr, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _refreshLock.Release();
        }
    }

    /// <summary>
    ///     <see langword="true"/> when <paramref name="state"/>'s integration is configured and its catalog belongs to
    ///     another connection, was never built, or is older than <paramref name="maxAge"/> at <paramref name="now"/>.
    /// </summary>
    private bool IsOlderThan(SourceState state, TimeSpan maxAge, DateTime now)
        => ArrConnection.From(state.Source, ConfigOf(state.Source)) is { } connection
           && (connection.Fingerprint != state.Fingerprint || state.RefreshedAt == null || now - state.RefreshedAt > maxAge);

    private async Task<SourceState> RefreshSourceAsync(SourceState state, bool requested, CancellationToken cancellationToken)
    {
        var source = state.Source;
        var connection = ArrConnection.From(source, ConfigOf(source));
        if (connection == null) return SourceState.Empty(source);

        var now = _time.GetUtcNow().UtcDateTime;
        if (connection.Fingerprint != state.Fingerprint) state = SourceState.Empty(source) with { Fingerprint = connection.Fingerprint };
        if (state.NextAttemptAt > now) return state;
        var due = requested || state.RefreshedAt == null || now - state.RefreshedAt >= RefreshInterval;
        if (!due) return state;

        try
        {
            var refreshed = source == ArrSource.Radarr
                ? await BuildRadarrAsync(connection, state, cancellationToken).ConfigureAwait(false)
                : await BuildSonarrAsync(connection, state, now, cancellationToken).ConfigureAwait(false);
            Log.Information("Media server: {Source} catalog refreshed for identity hints ({Titles} titles, {Files} files)",
                            source, refreshed.Index.TitleCount, refreshed.Index.FileCount);
            return refreshed with { RefreshedAt = now, LastError = null, NextAttemptAt = null, Failures = 0 };
        }
        catch (MetadataProviderException ex)
        {
            var failures = state.Failures + 1;
            var backoff = TimeSpan.FromTicks(Math.Min(MaxBackoff.Ticks, MinBackoff.Ticks * (1L << Math.Min(failures - 1, 5))));
            if (ex.RetryAfter is { } retryAfter && retryAfter > backoff) backoff = retryAfter;
            Log.Warning("Media server: {Source} catalog refresh failed ({Reason}); keeping the previous catalog, next try in {Delay}",
                        source, ex.Message, backoff);
            return state with { LastError = ex.Message, Failures = failures, NextAttemptAt = now + backoff };
        }
    }

    /******************************************************************
     *  Builders
     ******************************************************************/

    private async Task<SourceState> BuildRadarrAsync(ArrConnection connection, SourceState state, CancellationToken cancellationToken)
    {
        var movies = await _client.GetMoviesAsync(connection, cancellationToken).ConfigureAwait(false);
        var titles = new List<ArrTitle>();
        var files  = new List<ArrFile>();
        foreach (var movie in movies)
        {
            if (movie.Id <= 0 || string.IsNullOrWhiteSpace(movie.Path)) continue;
            var title = new ArrTitle(ArrSource.Radarr, movie.Id, movie.Title?.Trim() ?? "", Year(movie.Year), movie.Path.Trim(),
                                     Positive(movie.TmdbId), ImdbId(movie.ImdbId), null);
            titles.Add(title);
            if (movie.MovieFile is { } file && FilePath(title.RootPath, file.Path, file.RelativePath) is { } path)
                files.Add(new ArrFile(title, path, []));
        }
        return state with { Index = ArrIdentityIndex.Build(titles, files), Series = new Dictionary<int, SeriesEntry>() };
    }

    private async Task<SourceState> BuildSonarrAsync(ArrConnection connection, SourceState state, DateTime now, CancellationToken cancellationToken)
    {
        var series = await _client.GetSeriesAsync(connection, cancellationToken).ConfigureAwait(false);
        var fullRefresh = state.FullRefreshedAt == null || now - state.FullRefreshedAt >= FullRefreshInterval;
        var titles = new List<ArrTitle>();
        var files  = new List<ArrFile>();
        var cache  = new Dictionary<int, SeriesEntry>();
        var incomplete = false;
        var coolingDown = false;

        foreach (var show in series)
        {
            if (show.Id <= 0 || string.IsNullOrWhiteSpace(show.Path)) continue;
            var title = new ArrTitle(ArrSource.Sonarr, show.Id, show.Title?.Trim() ?? "", Year(show.Year), show.Path.Trim(),
                                     Positive(show.TmdbId), ImdbId(show.ImdbId), Positive(show.TvdbId));
            titles.Add(title);

            var stamp = string.Join('|', show.Statistics?.EpisodeFileCount?.ToString(CultureInfo.InvariantCulture) ?? "?",
                                    show.Statistics?.SizeOnDisk?.ToString(CultureInfo.InvariantCulture) ?? "?",
                                    title.RootPath, title.TmdbId, title.TvdbId, title.ImdbId);
            var known = state.Series.GetValueOrDefault(show.Id);
            if (!fullRefresh && known != null && known.Stamp == stamp && show.Statistics?.EpisodeFileCount != null)
            {
                // Unchanged since the last refresh: reuse its files (re-pointed at the current title record).
                var reused = known.Files.Select(file => file with { Title = title }).ToList();
                cache[show.Id] = known with { Files = reused };
                files.AddRange(reused);
                continue;
            }
            if (show.Statistics?.EpisodeFileCount == 0)
            {
                cache[show.Id] = new SeriesEntry(stamp, []);
                continue;
            }

            if (!coolingDown)
            {
                try
                {
                    var seriesFiles = await SeriesFilesAsync(connection, title, show.Id, cancellationToken).ConfigureAwait(false);
                    cache[show.Id] = new SeriesEntry(stamp, seriesFiles);
                    files.AddRange(seriesFiles);
                    continue;
                }
                catch (MetadataProviderException ex) when (ex.Kind is MetadataErrorKind.Transient or MetadataErrorKind.NotFound)
                {
                    // A long cooldown: stop asking for the remaining series this round (they keep what we knew).
                    coolingDown = ex.Kind == MetadataErrorKind.Transient && ex.RetryAfter > TimeSpan.FromSeconds(5);
                }
            }

            // Not re-read this round: keep what we knew about this series and retry it next time (empty stamp → refetch).
            incomplete = true;
            if (known != null)
            {
                var stale = known.Files.Select(file => file with { Title = title }).ToList();
                cache[show.Id] = new SeriesEntry("", stale);
                files.AddRange(stale);
            }
        }

        return state with
        {
            Index           = ArrIdentityIndex.Build(titles, files),
            Series          = cache,
            FullRefreshedAt = fullRefresh && !incomplete ? now : state.FullRefreshedAt,
        };
    }

    private async Task<IReadOnlyList<ArrFile>> SeriesFilesAsync(ArrConnection connection, ArrTitle title, int seriesId, CancellationToken cancellationToken)
    {
        var episodeFiles = await _client.GetEpisodeFilesAsync(connection, seriesId, cancellationToken).ConfigureAwait(false);
        if (episodeFiles.Count == 0) return [];
        var episodes = await _client.GetEpisodesAsync(connection, seriesId, cancellationToken).ConfigureAwait(false);
        var byFile = episodes
            .Where(episode => episode.EpisodeFileId is > 0 && episode.SeasonNumber >= 0 && episode.EpisodeNumber >= 0)
            .GroupBy(episode => episode.EpisodeFileId!.Value)
            .ToDictionary(group => group.Key, group => (IReadOnlyList<ArrEpisode>)group
                .OrderBy(episode => episode.SeasonNumber).ThenBy(episode => episode.EpisodeNumber)
                .Select(episode => new ArrEpisode(episode.SeasonNumber, episode.EpisodeNumber, Positive(episode.AbsoluteEpisodeNumber),
                                                  DateOnly.TryParseExact(episode.AirDate, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ? date : null,
                                                  Positive(episode.TvdbId)))
                .DistinctBy(episode => (episode.SeasonNumber, episode.EpisodeNumber))
                .ToList());
        return episodeFiles
            .Where(file => file.Id > 0)
            .Select(file => FilePath(title.RootPath, file.Path, file.RelativePath) is { } path
                ? new ArrFile(title, path, byFile.GetValueOrDefault(file.Id) ?? [])
                : null)
            .OfType<ArrFile>()
            .ToList();
    }

    /******************************************************************
     *  Helpers
     ******************************************************************/

    private ArrIntegration ConfigOf(ArrSource source) => source == ArrSource.Radarr ? _integrations.Radarr : _integrations.Sonarr;

    /// <summary> The file's full Arr path: its <c>path</c>, else root + a relative path without traversal. </summary>
    internal static string? FilePath(string root, string? path, string? relativePath)
    {
        if (!string.IsNullOrWhiteSpace(path)) return path.Trim();
        if (string.IsNullOrWhiteSpace(relativePath)) return null;
        var parts = relativePath.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0 || parts.Any(part => part is ".." or ".")) return null;
        return root.TrimEnd('/', '\\') + "/" + string.Join('/', parts);
    }

    private static int? Positive(int? value) => value is > 0 ? value : null;

    private static int? Year(int? value) => value is >= 1850 and <= 2200 ? value : null;

    private static string? ImdbId(string? value)
    {
        var text = value?.Trim();
        return text is { Length: > 2 } && text.StartsWith("tt", StringComparison.Ordinal) && text[2..].All(char.IsAsciiDigit) ? text : null;
    }
}
