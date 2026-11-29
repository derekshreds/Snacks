using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Snacks.MediaServer.Catalog.Arr;
using Snacks.MediaServer.Catalog.Artwork;
using Snacks.MediaServer.Catalog.Providers;
using Snacks.MediaServer.Catalog.Providers.Tmdb;
using Snacks.MediaServer.Catalog.Ratings;
using Snacks.MediaServer.Data;
using Snacks.MediaServer.Events;
using Snacks.MediaServer.Library;
using Snacks.MediaServer.Library.Cataloging;
using Snacks.MediaServer.Library.Classification;
using Snacks.MediaServer.Library.Identity;

namespace Snacks.MediaServer.Catalog.Matching;

/// <summary>
///     Matches unmatched movie and show roots to TMDB (or the demo fixtures) and keeps matched ones fresh.
///     <list type="number">
///         <item><b>Select</b> (read-only, no gate): unmatched roots whose backoff expired, matched shows with new
///         episodes, matched roots whose refresh is due (continuing shows weekly, the rest monthly). Locked items are never
///         selected — except that new episodes of a locked show still get their own titles (the show's row is not written).</item>
///         <item><b>Resolve and fetch</b> (no gate; bounded parallelism, throughput bounded by the provider's limiter): the
///         TMDB id from the item's own ids (tag/hint), Sonarr/Radarr, IMDb/TVDB via <c>find</c>, else a confident search
///         (exact normalized title and year, original title as fallback; ambiguity never guessed). Then details, the seasons
///         that exist locally, and every image through the artwork store.</item>
///         <item><b>Write</b> (one short gated transaction per batch, a savepoint per item): re-validate, re-key
///         <c>local → tmdb</c> (a collision merges into the current holder and keeps every user's state), write the
///         metadata, commit (rollups refresh incrementally) and publish the change.</item>
///     </list>
///     <b>Never</b> calls a provider, the limiter or the artwork store while holding <see cref="LibraryMutationGate"/>.
///     Transient provider failures change nothing but the item's next attempt time; a rejected key pauses matching.
/// </summary>
public sealed class CatalogMatcher
{
    private static readonly HashSet<string> ContinuingStatuses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Returning Series", "In Production", "Planned", "Pilot",
    };

    private readonly IDbContextFactory<MediaServerDbContext> _contextFactory;
    private readonly LibraryMutationGate _gate;
    private readonly CatalogIdentityService _identity;
    private readonly LibraryChangeNotifier _notifier;
    private readonly LibraryStatusService _libraryStatus;
    private readonly IMetadataProviderSelector _selector;
    private readonly IArtworkStore _store;
    private readonly IArrIdentityLookup _arr;
    private readonly ProviderRequestLimiter _limiter;
    private readonly MediaServerSettingsStore _settings;
    private readonly CatalogMatchStatus _status;
    private readonly CatalogMatchingOptions _options;
    private readonly TimeProvider _time;
    private readonly SemaphoreSlim _passLock = new(1, 1);
    /// <summary> Roots queued by Refresh all that still have to be fetched past the response cache (cleared by the next Refresh all). </summary>
    private readonly ConcurrentDictionary<int, byte> _refreshAllPending = new();
    /// <summary> Rating country the stored ratings were last re-resolved for in this process (null: not yet). </summary>
    private string? _ratedCountry;
    /// <summary> Metadata language whose refresh was last scheduled in this process (null: not yet). </summary>
    private string? _scheduledLanguage;
    private readonly SemaphoreSlim _wake = new(0, 1);
    private readonly SemaphoreSlim _adminWake = new(0, 1);
    private int _consecutiveTransient;

    /// <summary> Creates the matcher. </summary>
    public CatalogMatcher(
        IDbContextFactory<MediaServerDbContext> contextFactory, LibraryMutationGate gate, CatalogIdentityService identity,
        LibraryChangeNotifier notifier, LibraryStatusService libraryStatus, IMetadataProviderSelector selector, IArtworkStore store,
        IArrIdentityLookup arr, ProviderRequestLimiter limiter, MediaServerSettingsStore settings, CatalogMatchStatus status,
        CatalogMatchingOptions options, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(contextFactory);
        ArgumentNullException.ThrowIfNull(gate);
        ArgumentNullException.ThrowIfNull(identity);
        ArgumentNullException.ThrowIfNull(notifier);
        ArgumentNullException.ThrowIfNull(libraryStatus);
        ArgumentNullException.ThrowIfNull(selector);
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(arr);
        ArgumentNullException.ThrowIfNull(limiter);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(status);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(time);
        _contextFactory = contextFactory;
        _gate           = gate;
        _identity       = identity;
        _notifier       = notifier;
        _libraryStatus  = libraryStatus;
        _selector       = selector;
        _store          = store;
        _arr            = arr;
        _limiter        = limiter;
        _settings       = settings;
        _status         = status;
        _options        = options;
        _time           = time;
        // A saved setting (rating country, metadata language) is applied by the next pass: wake it.
        _settings.Saved += Wake;
    }

    private DateTime Now => _time.GetUtcNow().UtcDateTime;

    /******************************************************************
     *  Worker signalling
     ******************************************************************/

    /// <summary> Asks the worker to look for work soon (a library changed). </summary>
    public void Wake()
    {
        try { _wake.Release(); } catch (SemaphoreFullException) { /* already signalled */ }
    }

    /// <summary> An administrator asked for work (also ends a credentials pause). </summary>
    private void WakeForAdmin()
    {
        Wake();
        try { _adminWake.Release(); } catch (SemaphoreFullException) { /* already signalled */ }
    }

    /// <summary> Waits up to <paramref name="timeout"/> for <see cref="Wake"/>; <see langword="true"/> when woken. </summary>
    internal Task<bool> WaitForWakeAsync(TimeSpan timeout, CancellationToken cancellationToken) => _wake.WaitAsync(timeout, cancellationToken);

    /// <summary> Waits up to <paramref name="timeout"/> for an administrator's request. </summary>
    internal Task<bool> WaitForAdminAsync(TimeSpan timeout, CancellationToken cancellationToken) => _adminWake.WaitAsync(timeout, cancellationToken);

    /******************************************************************
     *  Passes
     ******************************************************************/

    /// <summary>
    ///     One pass: select up to <see cref="CatalogMatchingOptions.BatchSize"/> due items, resolve and fetch them (no
    ///     gate), write them in one gated transaction, publish. Passes are serialized.
    /// </summary>
    /// <param name="cancellationToken"> Canceled when the media server is disabled or the host stops. </param>
    public async Task<MatchPassResult> RunPassAsync(CancellationToken cancellationToken)
    {
        await _passLock.WaitAsync(cancellationToken);
        try
        {
            // Network-free, so even without a provider: ratings follow the rating country, text the metadata language.
            await ApplySettingChangesAsync(cancellationToken);

            var selection = _selector.Select();
            if (!selection.CanMatch)
            {
                var paused = selection.State == MetadataProviderState.CredentialsRejected;
                SetStatus(s => s with
                {
                    State = paused ? CatalogMatchActivity.Paused : CatalogMatchActivity.Unavailable, ProviderState = selection.State,
                    Provider = selection.Provider?.Name, DemoMode = selection.DemoMode, Message = selection.Message, Current = null,
                    RetryAt = null, StartedAt = null,
                });
                return new MatchPassResult(paused ? MatchPassStop.CredentialsRejected : MatchPassStop.ProviderUnavailable, 0, 0, 0, null, selection.Message);
            }

            var provider = selection.Provider!;
            var work = await SelectWorkAsync(Now, cancellationToken);
            if (work.Count == 0)
            {
                SetStatus(s => s with
                {
                    State = CatalogMatchActivity.Idle, ProviderState = selection.State, Provider = provider.Name, DemoMode = selection.DemoMode,
                    Message = selection.Message, Current = null, RetryAt = null, StartedAt = null, LastPassAt = Now,
                });
                return MatchPassResult.Idle;
            }

            SetStatus(s => s with
            {
                State = CatalogMatchActivity.Matching, ProviderState = selection.State, Provider = provider.Name, DemoMode = selection.DemoMode,
                Message = selection.Message, RetryAt = null,
                StartedAt = s.StartedAt ?? Now, Processed = s.StartedAt == null ? 0 : s.Processed,
                Written = s.StartedAt == null ? 0 : s.Written, NotMatched = s.StartedAt == null ? 0 : s.NotMatched,
            });

            var libraries = await LibrariesOfAsync(work.Select(w => w.ItemId).ToList(), cancellationToken);
            foreach (var libraryId in libraries) _libraryStatus.SetMatching(libraryId, true, Now);
            try
            {
                // Only an unmatched title without a TMDB id, or new episodes (Sonarr numbering), consult Sonarr/Radarr.
                if (!selection.DemoMode && work.Any(NeedsArr)) await RefreshArrAsync(cancellationToken);
                var outcomes = await ResolveAllAsync(provider, work, cancellationToken);
                return await FinishPassAsync(outcomes, work.Count, cancellationToken);
            }
            finally
            {
                foreach (var libraryId in libraries) _libraryStatus.SetMatching(libraryId, false, Now);
            }
        }
        finally
        {
            _passLock.Release();
        }
    }

    private async Task<MatchPassResult> FinishPassAsync(IReadOnlyList<MatchOutcome> outcomes, int selected, CancellationToken cancellationToken)
    {
        var transient   = outcomes.OfType<MatchOutcome.Transient>().FirstOrDefault();
        var credentials = outcomes.OfType<MatchOutcome.CredentialsRejected>().FirstOrDefault();
        // TMDB turned off in the media server settings while the pass ran is no rejected key: no pause, and the save
        // that turns it back on wakes the matcher at once.
        var unavailable = credentials != null && _selector.Select() is { CanMatch: false, State: not MetadataProviderState.CredentialsRejected } current
            ? current : null;
        if (unavailable != null) credentials = null;
        var delay       = transient != null ? NextTransientDelay(transient.RetryAfter) : (TimeSpan?)null;
        if (transient == null) _consecutiveTransient = 0;

        var applied = await ApplyAsync(outcomes, delay ?? _options.TransientBase, cancellationToken);
        foreach (var outcome in outcomes.Where(o => o is MatchOutcome.Planned or MatchOutcome.NotMatched))
            _refreshAllPending.TryRemove(outcome.Work.ItemId, out _);
        var now = Now;
        if (unavailable != null)
        {
            SetStatus(s => s with
            {
                Processed  = s.Processed + outcomes.Count(o => o is MatchOutcome.Planned or MatchOutcome.NotMatched),
                Written    = s.Written + applied.Written,
                NotMatched = s.NotMatched + applied.NotMatched,
                Current    = null,
                LastPassAt = now,
                State      = CatalogMatchActivity.Unavailable, ProviderState = unavailable.State, Provider = unavailable.Provider?.Name,
                Message    = unavailable.Message, RetryAt = null, StartedAt = null,
            });
            return new MatchPassResult(MatchPassStop.ProviderUnavailable, selected, applied.Written, applied.NotMatched, null, unavailable.Message);
        }
        SetStatus(s => s with
        {
            Processed  = s.Processed + outcomes.Count(o => o is MatchOutcome.Planned or MatchOutcome.NotMatched),
            Written    = s.Written + applied.Written,
            NotMatched = s.NotMatched + applied.NotMatched,
            Current    = null,
            LastPassAt = now,
            State      = credentials != null ? CatalogMatchActivity.Paused : transient != null ? CatalogMatchActivity.Waiting : CatalogMatchActivity.Matching,
            Message    = credentials?.Message ?? transient?.Message ?? s.Message,
            RetryAt    = credentials != null ? now + _options.CredentialsPause : transient != null ? now + delay : null,
        });

        if (credentials != null)
            return new MatchPassResult(MatchPassStop.CredentialsRejected, selected, applied.Written, applied.NotMatched, _options.CredentialsPause, credentials.Message);
        if (transient != null)
            return new MatchPassResult(MatchPassStop.Transient, selected, applied.Written, applied.NotMatched, delay, transient.Message);
        return new MatchPassResult(MatchPassStop.Continue, selected, applied.Written, applied.NotMatched, null, null);
    }

    /// <summary> Delay after a transient failure: the provider's Retry-After / cooldown, at least the doubling backoff, at most the cap. </summary>
    private TimeSpan NextTransientDelay(TimeSpan? retryAfter)
    {
        var count = Interlocked.Increment(ref _consecutiveTransient);
        var backoff = TimeSpan.FromTicks(_options.TransientBase.Ticks * (1L << Math.Clamp(count - 1, 0, 5)));
        var cooldown = _limiter.CooldownRemaining(TmdbMetadataProvider.ApiProviderKey);
        var delay = new[] { backoff, retryAfter ?? TimeSpan.Zero, cooldown }.Max();
        return delay > _options.TransientMax ? _options.TransientMax : delay;
    }

    /// <summary> Whether resolving <paramref name="work"/> may read Sonarr/Radarr's catalogs. </summary>
    private static bool NeedsArr(MatchWork work)
        => work.Kind == MatchWorkKind.Episodes || (work.Kind == MatchWorkKind.Match && work.TmdbId is not > 0);

    /// <summary>
    ///     Refreshes Sonarr/Radarr's catalogs when older than <see cref="CatalogMatchingOptions.ArrMaxAge"/>, waiting at most
    ///     <see cref="CatalogMatchingOptions.ArrRefreshWait"/>: a slow Arr finishes in the background (on its own request
    ///     deadline) and this pass uses the cached catalogs.
    /// </summary>
    private async Task RefreshArrAsync(CancellationToken cancellationToken)
    {
        Task refresh;
        try
        {
            refresh = _arr.RefreshIfOlderThanAsync(_options.ArrMaxAge, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.Debug(ex, "Media server: refreshing the Sonarr/Radarr catalogs before matching failed; using the cached ones");
            return;
        }
        try
        {
            await refresh.WaitAsync(_options.ArrRefreshWait, cancellationToken);
        }
        catch (TimeoutException)
        {
            Log.Debug("Media server: Sonarr/Radarr are slow to answer; matching with the cached catalogs");
            _ = refresh.ContinueWith(t => _ = t.Exception, CancellationToken.None,
                                     TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.Debug(ex, "Media server: refreshing the Sonarr/Radarr catalogs before matching failed; using the cached ones");
        }
    }

    /******************************************************************
     *  Settings changes (network-free)
     ******************************************************************/

    /// <summary>
    ///     Applies a changed rating country or metadata language (checked once per process start and after every save):
    ///     <list type="bullet">
    ///         <item><b>Rating country</b> → every rated movie/show root is re-rated locally from its stored certifications
    ///         (<see cref="CatalogRatings.ReRateAsync"/>), locked titles included, children following their show.</item>
    ///         <item><b>Metadata language</b> → every unlocked match whose text is in another language becomes due now
    ///         (refreshed in the new language by the following passes). Locked titles keep their text until an
    ///         administrator refreshes them (the worker never touches a locked title).</item>
    ///     </list>
    /// </summary>
    private async Task ApplySettingChangesAsync(CancellationToken cancellationToken)
    {
        var settings = _settings.Current;
        var country = settings.EffectiveRatingCountry;
        if (!string.Equals(_ratedCountry, country, StringComparison.Ordinal))
        {
            await CatalogRatings.ReRateAsync(_contextFactory, _gate, _notifier, country, Now, cancellationToken);
            _ratedCountry = country;
        }

        var language = settings.EffectiveMetadataLanguage;
        if (!string.Equals(_scheduledLanguage, language, StringComparison.Ordinal))
        {
            await ScheduleLanguageRefreshAsync(language, cancellationToken);
            _scheduledLanguage = language;
        }
    }

    private async Task ScheduleLanguageRefreshAsync(string language, CancellationToken cancellationToken)
    {
        var now = Now;
        IQueryable<CatalogItem> Stale(MediaServerDbContext db)
            => db.CatalogItems.Where(i => i.IdentityKey != null && (i.Type == CatalogItemType.Movie || i.Type == CatalogItemType.Show)
                                          && (i.MatchState == MatchState.Matched || i.MatchState == MatchState.Manual) && !i.MatchLocked
                                          && i.TmdbId != null && (i.MetadataLanguage == null || i.MetadataLanguage != language)
                                          && (i.NextMatchAttemptAt == null || i.NextMatchAttemptAt > now));
        await using (var read = await _contextFactory.CreateDbContextAsync(cancellationToken))
            if (!await Stale(read).AnyAsync(cancellationToken)) return;

        int scheduled;
        using (await _gate.EnterAsync(cancellationToken))
        {
            await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken);
            scheduled = await Stale(db).ExecuteUpdateAsync(u => u.SetProperty(i => i.NextMatchAttemptAt, (DateTime?)now), cancellationToken);
        }
        if (scheduled > 0)
            Log.Information("Media server: {Count} titles are refreshed in the metadata language {Language}", scheduled, language);
    }

    /******************************************************************
     *  Selection (read-only, no gate)
     ******************************************************************/

    private async Task<List<MatchWork>> SelectWorkAsync(DateTime now, CancellationToken cancellationToken)
    {
        await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken);
        var batch = Math.Max(1, _options.BatchSize);
        var work = new List<MatchWork>();

        // 1. Unmatched roots whose backoff expired (fewest attempts first: new titles before stubborn ones).
        var unmatched = await db.CatalogItems.AsNoTracking()
            .Where(i => i.IdentityKey != null && (i.Type == CatalogItemType.Movie || i.Type == CatalogItemType.Show)
                        && i.MatchState == MatchState.Unmatched && !i.MatchLocked && i.IsAvailable
                        && (i.NextMatchAttemptAt == null || i.NextMatchAttemptAt <= now))
            .OrderBy(i => i.MatchAttempts).ThenBy(i => i.Id)
            .Take(batch).ToListAsync(cancellationToken);
        work.AddRange(unmatched.Select(i => WorkFor(i, MatchWorkKind.Match) with { BypassCache = _refreshAllPending.ContainsKey(i.Id) }));

        // 2. New episodes of matched shows (locked shows included: only their seasons and episodes are written).
        if (work.Count < batch)
        {
            var taken = work.Select(w => w.ItemId).ToList();
            var showIds = await (from episode in db.CatalogItems.AsNoTracking()
                                 join show in db.CatalogItems.AsNoTracking() on episode.GrandparentId equals show.Id
                                 where episode.Type == CatalogItemType.Episode && episode.MatchState == MatchState.Unmatched && !episode.MatchLocked
                                       && episode.IsAvailable && (episode.NextMatchAttemptAt == null || episode.NextMatchAttemptAt <= now)
                                       && show.TmdbId != null && (show.MatchState == MatchState.Matched || show.MatchState == MatchState.Manual)
                                       && !taken.Contains(show.Id)
                                 select show.Id).Distinct().OrderBy(id => id).Take(batch - work.Count).ToListAsync(cancellationToken);
            foreach (var showId in showIds)
            {
                var show = await db.CatalogItems.AsNoTracking().FirstAsync(i => i.Id == showId, cancellationToken);
                var seasons = await db.CatalogItems.AsNoTracking()
                    .Where(e => e.Type == CatalogItemType.Episode && e.GrandparentId == showId && e.MatchState == MatchState.Unmatched && !e.MatchLocked
                                && e.IsAvailable && (e.NextMatchAttemptAt == null || e.NextMatchAttemptAt <= now))
                    .Select(e => e.ParentIndex ?? 0).Distinct().ToListAsync(cancellationToken);
                work.Add(WorkFor(show, MatchWorkKind.Episodes) with { Seasons = seasons.ToHashSet() });
            }
        }

        // 3. Matched roots whose refresh is due.
        if (work.Count < batch)
        {
            var taken = work.Select(w => w.ItemId).ToList();
            var due = await db.CatalogItems.AsNoTracking()
                .Where(i => i.IdentityKey != null && (i.Type == CatalogItemType.Movie || i.Type == CatalogItemType.Show)
                            && (i.MatchState == MatchState.Matched || i.MatchState == MatchState.Manual) && !i.MatchLocked && i.TmdbId != null
                            && i.IsAvailable && i.NextMatchAttemptAt != null && i.NextMatchAttemptAt <= now && !taken.Contains(i.Id))
                .OrderBy(i => i.NextMatchAttemptAt).ThenBy(i => i.Id)
                .Take(batch - work.Count).ToListAsync(cancellationToken);
            work.AddRange(due.Select(i => WorkFor(i, MatchWorkKind.Refresh) with { BypassCache = _refreshAllPending.ContainsKey(i.Id) }));
        }
        return work;
    }

    /// <summary>
    ///     The work for <paramref name="item"/>. Its TMDB id comes from a <c>…:tmdb:N</c> identity key when it has one —
    ///     the key is what identifies the title, so a <c>TmdbId</c> column that disagrees (e.g. left by an interrupted
    ///     write) can never re-key the title back.
    /// </summary>
    private static MatchWork WorkFor(CatalogItem item, MatchWorkKind kind)
        => new(item.Id, item.Type, item.IdentityKey!, item.Title, item.Year, KeyTmdbId(item.IdentityKey) ?? item.TmdbId, item.ImdbId, item.TvdbId,
               item.MatchState, item.MatchLocked, item.MatchAttempts, kind)
        {
            StoredLanguage = item.MetadataLanguage,
        };

    /// <summary> The TMDB id in a <c>movie:tmdb:N[:part:n]</c> / <c>show:tmdb:N</c> key. </summary>
    private static int? KeyTmdbId(string? identityKey)
        => IdentityKeys.TryParse(identityKey, out var parsed) && parsed.TmdbId is > 0 ? parsed.TmdbId : null;

    private async Task<List<int>> LibrariesOfAsync(IReadOnlyList<int> itemIds, CancellationToken cancellationToken)
    {
        await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken);
        return await db.CatalogItemLibraries.AsNoTracking().Where(l => itemIds.Contains(l.CatalogItemId))
                       .Select(l => l.LibraryId).Distinct().ToListAsync(cancellationToken);
    }

    /******************************************************************
     *  Resolve & fetch (no gate)
     ******************************************************************/

    private async Task<IReadOnlyList<MatchOutcome>> ResolveAllAsync(IMediaMetadataProvider provider, IReadOnlyList<MatchWork> work,
                                                                    CancellationToken cancellationToken)
    {
        var outcomes = new ConcurrentBag<(int Order, MatchOutcome Outcome)>();
        using var slots = new SemaphoreSlim(Math.Max(1, _options.Parallelism));
        var stop = 0;
        var tasks = work.Select(async (item, order) =>
        {
            await slots.WaitAsync(cancellationToken);
            try
            {
                // After a transient or credentials failure, items not yet started stay untouched for the next pass.
                if (Volatile.Read(ref stop) != 0) return;
                SetStatus(s => s with { Current = item.Title });
                var outcome = await ResolveAsync(provider, item, cancellationToken);
                if (outcome is MatchOutcome.Transient or MatchOutcome.CredentialsRejected) Interlocked.Exchange(ref stop, 1);
                outcomes.Add((order, outcome));
            }
            finally
            {
                slots.Release();
            }
        }).ToList();
        await Task.WhenAll(tasks);
        return outcomes.OrderBy(o => o.Order).Select(o => o.Outcome).ToList();
    }

    /// <summary>
    ///     Resolves and fetches one item, classifying every provider failure (never throws one). Every request for the
    ///     item names the configured metadata language explicitly, so all of its text is fetched in one language and the
    ///     stored <c>MetadataLanguage</c> is the one the setting compares against, whatever the provider's default.
    /// </summary>
    private async Task<MatchOutcome> ResolveAsync(IMediaMetadataProvider provider, MatchWork work, CancellationToken cancellationToken)
    {
        try
        {
            var options = new MetadataRequestOptions { Language = _settings.Current.EffectiveMetadataLanguage, BypassCache = work.BypassCache };
            var tmdbId = work.ForcedTmdbId ?? (work.Kind == MatchWorkKind.Match ? null : work.TmdbId);
            if (tmdbId == null)
            {
                var (resolved, issue, note) = await ResolveIdAsync(provider, work, options, cancellationToken);
                if (resolved == null) return new MatchOutcome.NotMatched(work, issue, note);
                tmdbId = resolved;
            }
            return work.Type == CatalogItemType.Movie
                ? await PlanMovieAsync(provider, work, tmdbId.Value, options, cancellationToken)
                : await PlanShowAsync(provider, work, tmdbId.Value, options, cancellationToken);
        }
        catch (MetadataProviderException ex)
        {
            return ex.Kind switch
            {
                MetadataErrorKind.Transient     => new MatchOutcome.Transient(work, ex.RetryAfter, ex.Message),
                MetadataErrorKind.Configuration => new MatchOutcome.CredentialsRejected(work, _selector.Select().Message),
                MetadataErrorKind.NotFound      => new MatchOutcome.NotMatched(work, MatchIssue.Gone, ex.Message),
                _                               => new MatchOutcome.NotMatched(work, MatchIssue.ProviderError, ex.Message),
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.Warning(ex, "Media server: matching catalog item {ItemId} failed unexpectedly; it is retried later", work.ItemId);
            return new MatchOutcome.NotMatched(work, MatchIssue.ProviderError, "Matching failed unexpectedly; it is retried later.");
        }
    }

    /// <summary>
    ///     The TMDB id of an unmatched root, in order: its own TMDB id (tag / identity hint), Sonarr/Radarr's id for its
    ///     files, its (or the Arr's) IMDb / TVDB id translated with <c>find</c>, then a confident search.
    /// </summary>
    private async Task<(int? TmdbId, MatchIssue Issue, string Note)> ResolveIdAsync(
        IMediaMetadataProvider provider, MatchWork work, MetadataRequestOptions options, CancellationToken cancellationToken)
    {
        if (work.TmdbId is > 0) return (work.TmdbId, MatchIssue.None, "");

        var imdb = work.ImdbId;
        var tvdb = work.TvdbId;
        var arr = await ArrIdsAsync(work, cancellationToken);
        if (arr.TmdbId != null) return (arr.TmdbId, MatchIssue.None, "");
        imdb ??= arr.ImdbId;
        tvdb ??= arr.TvdbId;

        var kind = work.MediaKind;
        if (imdb != null)
        {
            var found = await provider.FindByExternalIdAsync(ExternalIdSource.Imdb, imdb, options, cancellationToken);
            var ids = kind == MetadataMediaKind.Movie ? found.MovieTmdbIds : found.ShowTmdbIds;
            if (ids.Count == 1) return (ids[0], MatchIssue.None, "");
            if (ids.Count > 1) return (null, MatchIssue.Ambiguous, $"The IMDb id {imdb} matches several TMDB titles.");
        }
        if (tvdb != null && kind == MetadataMediaKind.Show)
        {
            var found = await provider.FindByExternalIdAsync(ExternalIdSource.Tvdb, tvdb.Value.ToString(System.Globalization.CultureInfo.InvariantCulture),
                                                             options, cancellationToken);
            if (found.ShowTmdbIds.Count == 1) return (found.ShowTmdbIds[0], MatchIssue.None, "");
            if (found.ShowTmdbIds.Count > 1) return (null, MatchIssue.Ambiguous, $"The TVDB id {tvdb} matches several TMDB shows.");
        }

        var language = options.Language ?? _settings.Current.EffectiveMetadataLanguage;
        var outcome = await MetadataSearch.SearchAsync(provider, kind, work.Title, work.Year, language, work.BypassCache, cancellationToken);
        var what = kind == MetadataMediaKind.Movie ? "movie" : "show";
        var source = SourceName(provider);
        var yearText = work.Year is { } year ? $" ({year})" : "";
        return outcome.Verdict switch
        {
            MetadataSearchVerdict.Matched   => (outcome.Match!.Result.TmdbId, MatchIssue.None, ""),
            MetadataSearchVerdict.Ambiguous => (null, MatchIssue.Ambiguous,
                $"Several titles in {source} match “{work.Title}”{yearText}: " +
                string.Join(", ", outcome.Candidates.Select(c => c.Year is { } y ? $"{c.Title} ({y}, id {c.TmdbId})" : $"{c.Title} (id {c.TmdbId})")) + "."),
            MetadataSearchVerdict.NeedsYear => (null, MatchIssue.NeedsYear,
                "Movies are matched automatically only with a year in the folder or file name, e.g. “Title (2019)”."),
            _ => (null, MatchIssue.NotFound, $"No {what} named “{work.Title}”{yearText} was found in {source}."),
        };
    }

    /// <summary> How the admin page names the provider in a reason (<c>TMDB</c>, <c>the demo fixtures</c>). </summary>
    private static string SourceName(IMediaMetadataProvider provider) => provider.Name switch
    {
        "tmdb"     => "TMDB",
        "fixtures" => "the demo fixtures",
        var name   => name,
    };

    /// <summary>
    ///     The TMDB / IMDb / TVDB ids Sonarr or Radarr has for the item's files: an exactly tracked file beats a folder;
    ///     disagreement = none. A file only <i>inside</i> a tracked folder counts only when the item's own title (and
    ///     year, within one) agrees with the Arr's — a movie folder can hold an untracked second film, and adopting the
    ///     tracked film's id would merge the two (files, watch state and history).
    /// </summary>
    private async Task<(int? TmdbId, string? ImdbId, int? TvdbId)> ArrIdsAsync(MatchWork work, CancellationToken cancellationToken)
    {
        var paths = await FilePathsAsync(work.ItemId, work.Type, 8, cancellationToken);
        var source = work.Type == CatalogItemType.Movie ? ArrSource.Radarr : ArrSource.Sonarr;
        var matches = paths.Select(path => _arr.Find(path, source)).Where(m => m != null).Select(m => m!).ToList();
        if (matches.Count == 0) return (null, null, null);
        var best = matches.Any(m => m.Kind == ArrMatchKind.File)
            ? matches.Where(m => m.Kind == ArrMatchKind.File).ToList()
            : matches.Where(m => ArrIdentityHintSource.TitleAgrees(work.Title, work.Year, m.Title)).ToList();
        var titles = best.Select(m => m.Title).DistinctBy(t => (t.ArrId, t.Source)).ToList();
        if (titles.Count != 1) return (null, null, null);
        var title = titles[0];
        return (title.TmdbId is > 0 ? title.TmdbId : null, title.ImdbId, title.TvdbId);
    }

    /// <summary> Paths of a movie's files, or of a show's episode files (at most <paramref name="take"/>). </summary>
    private async Task<List<string>> FilePathsAsync(int itemId, CatalogItemType type, int take, CancellationToken cancellationToken)
    {
        await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken);
        var leaves = type == CatalogItemType.Show
            ? db.CatalogItems.AsNoTracking().Where(i => i.GrandparentId == itemId && i.Type == CatalogItemType.Episode).Select(i => i.Id)
            : db.CatalogItems.AsNoTracking().Where(i => i.Id == itemId).Select(i => i.Id);
        return await (from link in db.CatalogItemFiles.AsNoTracking()
                      join file in db.LibraryFiles.AsNoTracking() on link.LibraryFileId equals file.Id
                      where leaves.Contains(link.CatalogItemId) && file.MissingSince == null
                      orderby file.Id
                      select file.Path).Take(take).ToListAsync(cancellationToken);
    }

    /******************************************************************
     *  Plans (no gate)
     ******************************************************************/

    private async Task<MatchOutcome> PlanMovieAsync(IMediaMetadataProvider provider, MatchWork work, int tmdbId, MetadataRequestOptions options,
                                                    CancellationToken cancellationToken)
    {
        var movie = await provider.GetMovieAsync(tmdbId, options, cancellationToken);
        if (movie == null) return new MatchOutcome.NotMatched(work, MatchIssue.Gone, $"TMDB has no movie with id {tmdbId}.");

        var poster   = await IngestAsync(provider, movie.Artwork.Poster, work.RefetchImages, cancellationToken);
        var backdrop = await IngestAsync(provider, movie.Artwork.Backdrop, work.RefetchImages, cancellationToken);
        var logo     = await IngestAsync(provider, movie.Artwork.Logo, work.RefetchImages, cancellationToken);
        var textless = await IngestBackdropsAsync(provider, movie.Artwork, backdrop, work.RefetchImages, cancellationToken);
        var profiles = await IngestProfilesAsync(provider, movie.Cast, work.RefetchImages, cancellationToken);
        return new MatchOutcome.Planned(work, new ItemPlan
        {
            Work = work, TmdbId = tmdbId, NewKey = IdentityKeys.WithTmdb(work.IdentityKey, tmdbId),
            Movie = movie, Certifications = movie.Certifications, Language = movie.Language,
            Poster = poster, Backdrop = backdrop, Logo = logo, Backdrops = textless, Profiles = profiles,
        });
    }

    private async Task<MatchOutcome> PlanShowAsync(IMediaMetadataProvider provider, MatchWork work, int tmdbId, MetadataRequestOptions options,
                                                   CancellationToken cancellationToken)
    {
        var show = await provider.GetShowAsync(tmdbId, options, cancellationToken);
        if (show == null) return new MatchOutcome.NotMatched(work, MatchIssue.Gone, $"TMDB has no show with id {tmdbId}.");

        var local = await LocalChildrenAsync(work, cancellationToken);
        var wanted = work.Kind == MatchWorkKind.Episodes && work.Seasons != null
            ? local.Seasons.Where(work.Seasons.Contains).ToHashSet()
            : IsRoutineRefresh(work, show)
                ? RoutineRefreshSeasons(local, Now - _options.SettledRefresh)
                : local.Seasons;

        // Season details are fetched only for seasons that exist locally (and that TMDB lists); a remapped episode may
        // pull in one more season. Each is fetched once (and cached by the provider).
        var seasonDetails = new Dictionary<int, SeasonMetadata?>();
        async Task<SeasonMetadata?> SeasonAsync(int number, bool listedOnly)
        {
            if (seasonDetails.TryGetValue(number, out var known)) return known;
            var listed = show.Seasons.Any(s => s.SeasonNumber == number);
            var details = listed || !listedOnly ? await provider.GetSeasonAsync(tmdbId, number, options, cancellationToken) : null;
            seasonDetails[number] = details;
            return details;
        }

        async Task<EpisodeMetadata?> AiredOnAsync(DateOnly airDate)
        {
            var refs = await provider.FindEpisodesByAirDateAsync(tmdbId, airDate, options, cancellationToken);
            return refs.Count == 1
                ? (await SeasonAsync(refs[0].SeasonNumber, listedOnly: false))?.Episodes.FirstOrDefault(e => e.EpisodeNumber == refs[0].EpisodeNumber)
                : null;
        }

        var found = new Dictionary<LocalEpisodeKey, EpisodeMetadata>();
        var attempted = new HashSet<LocalEpisodeKey>();
        foreach (var episode in local.Episodes.Where(e => wanted.Contains(e.Season)))
        {
            var key = new LocalEpisodeKey(episode.Season, episode.Number, episode.Number == null ? episode.NormalizedTitle : null);
            if (!attempted.Add(key)) continue;
            EpisodeMetadata? metadata;
            if (CatalogMetadataWriter.IsDateNumbered(episode.Season, episode.Number, episode.ReleaseDate))
            {
                // A date-named file (season = year, number = MMDD) is the episode that aired that day — never looked up
                // by its number: a show listed by year has an unrelated "episode 105" in that season.
                metadata = await AiredOnAsync(episode.ReleaseDate!.Value);
            }
            else
            {
                var details = await SeasonAsync(episode.Season, listedOnly: true);
                metadata = episode.Number is { } number
                    ? details?.Episodes.FirstOrDefault(e => e.EpisodeNumber == number)
                    : UniqueByTitle(details, episode.NormalizedTitle);
                if (metadata == null && episode.ReleaseDate is { } airDate) metadata = await AiredOnAsync(airDate);
            }
            // Sonarr numbers the episode differently: its TVDB episode id (or air date) leads to TMDB's numbering.
            if (metadata == null && episode.Number != null)
                metadata = await RemapThroughArrAsync(provider, tmdbId, episode, options, n => SeasonAsync(n, listedOnly: false), cancellationToken);
            if (metadata != null) found[key] = metadata;
        }

        var stills = new Dictionary<(int, int), ImageSlot>();
        var episodes = new Dictionary<LocalEpisodeKey, EpisodePlan>();
        foreach (var (key, metadata) in found)
        {
            if (!stills.TryGetValue((metadata.SeasonNumber, metadata.EpisodeNumber), out var still))
            {
                still = await IngestAsync(provider, metadata.Still, work.RefetchImages, cancellationToken);
                stills[(metadata.SeasonNumber, metadata.EpisodeNumber)] = still;
            }
            episodes[key] = new EpisodePlan(metadata, still);
        }

        var seasons = new Dictionary<int, SeasonPlan>();
        foreach (var number in wanted)
        {
            var summary = show.Seasons.FirstOrDefault(s => s.SeasonNumber == number);
            seasonDetails.TryGetValue(number, out var details);
            if (summary == null && details == null) continue;
            var poster = await IngestAsync(provider, details?.Poster ?? summary?.Poster, work.RefetchImages, cancellationToken);
            seasons[number] = new SeasonPlan(summary, details, poster);
        }

        var writeRoot    = work.Kind != MatchWorkKind.Episodes;
        var showPoster   = writeRoot ? await IngestAsync(provider, show.Artwork.Poster, work.RefetchImages, cancellationToken) : ImageSlot.Unchanged;
        var showBackdrop = writeRoot ? await IngestAsync(provider, show.Artwork.Backdrop, work.RefetchImages, cancellationToken) : ImageSlot.Unchanged;
        return new MatchOutcome.Planned(work, new ItemPlan
        {
            Work              = work,
            TmdbId            = tmdbId,
            NewKey            = IdentityKeys.WithTmdb(work.IdentityKey, tmdbId),
            WriteRoot         = writeRoot,
            Show              = show,
            Certifications    = show.Certifications,
            Language          = show.Language,
            Poster            = showPoster,
            Backdrop          = showBackdrop,
            Logo              = writeRoot ? await IngestAsync(provider, show.Artwork.Logo, work.RefetchImages, cancellationToken) : ImageSlot.Unchanged,
            Backdrops         = writeRoot ? await IngestBackdropsAsync(provider, show.Artwork, showBackdrop, work.RefetchImages, cancellationToken) : null,
            Profiles          = writeRoot ? await IngestProfilesAsync(provider, show.Cast, work.RefetchImages, cancellationToken) : new Dictionary<int, ImageSlot>(),
            Seasons           = seasons,
            Episodes          = episodes,
            AttemptedEpisodes = attempted,
        });
    }

    /// <summary>
    ///     A scheduled refresh of a continuing show in the language it was fetched in: only some seasons are re-read
    ///     (<see cref="RoutineRefreshSeasons"/>). Match, fix match, admin Refresh, Refresh all and a language change re-read all.
    /// </summary>
    private static bool IsRoutineRefresh(MatchWork work, ShowMetadata show)
        => work.Kind == MatchWorkKind.Refresh && !work.BypassCache && !work.Manual && IsContinuing(show)
           && string.Equals(work.StoredLanguage, show.Language, StringComparison.Ordinal);

    /// <summary>
    ///     Seasons a weekly refresh of a continuing show re-reads: the latest two, any with episodes still waiting for
    ///     details, and any not read for <see cref="CatalogMatchingOptions.SettledRefresh"/> (so every season is still
    ///     re-read about monthly, while a long show costs a few requests a week instead of one per season).
    /// </summary>
    /// <param name="local"> The show's local seasons and episodes. </param>
    /// <param name="staleBefore"> Seasons last refreshed before this are re-read. </param>
    private static HashSet<int> RoutineRefreshSeasons(LocalChildren local, DateTime staleBefore)
    {
        var wanted = local.Seasons.Where(s => s > 0).OrderByDescending(s => s).Take(2).ToHashSet();
        if (wanted.Count == 0) wanted.UnionWith(local.Seasons);
        wanted.UnionWith(local.Episodes.Where(e => e.Pending).Select(e => e.Season));
        wanted.UnionWith(local.Seasons.Where(s => local.SeasonRefreshedAt.GetValueOrDefault(s) is not { } at || at < staleBefore));
        return wanted;
    }

    private static EpisodeMetadata? UniqueByTitle(SeasonMetadata? season, string normalizedTitle)
    {
        if (season == null || normalizedTitle.Length == 0) return null;
        var hits = season.Episodes.Where(e => e.Title != null && TitleNormalizer.Normalize(e.Title) == normalizedTitle).Take(2).ToList();
        return hits.Count == 1 ? hits[0] : null;
    }

    private async Task<EpisodeMetadata?> RemapThroughArrAsync(IMediaMetadataProvider provider, int showTmdbId, LocalEpisode episode, MetadataRequestOptions options,
                                                              Func<int, Task<SeasonMetadata?>> seasonAsync, CancellationToken cancellationToken)
    {
        foreach (var path in await FilePathsAsync(episode.Id, CatalogItemType.Episode, 3, cancellationToken))
        {
            var match = _arr.Find(path, ArrSource.Sonarr);
            var arrEpisode = match?.Episodes.FirstOrDefault(e => e.SeasonNumber == episode.Season && e.EpisodeNumber == episode.Number)
                             ?? (match?.Episodes.Count == 1 ? match.Episodes[0] : null);
            if (arrEpisode == null) continue;

            MetadataEpisodeRef? target = null;
            if (arrEpisode.TvdbEpisodeId is { } tvdbEpisode)
            {
                var found = await provider.FindByExternalIdAsync(ExternalIdSource.Tvdb, tvdbEpisode.ToString(System.Globalization.CultureInfo.InvariantCulture),
                                                                 options, cancellationToken);
                var refs = found.Episodes.Where(e => e.ShowTmdbId == showTmdbId).ToList();
                if (refs.Count == 1) target = refs[0];
            }
            if (target == null && arrEpisode.AirDate is { } airDate)
            {
                var refs = await provider.FindEpisodesByAirDateAsync(showTmdbId, airDate, options, cancellationToken);
                if (refs.Count == 1) target = refs[0];
            }
            if (target != null)
                return (await seasonAsync(target.SeasonNumber))?.Episodes.FirstOrDefault(e => e.EpisodeNumber == target.EpisodeNumber);
        }
        return null;
    }

    /// <summary> A local episode as read before fetching (<paramref name="Pending"/>: still unmatched). </summary>
    private sealed record LocalEpisode(int Id, int Season, int? Number, string NormalizedTitle, DateOnly? ReleaseDate, bool Pending);

    /// <summary>
    ///     A show's local season numbers, when each season's details were last written, and its episodes (plus the merge
    ///     target's, for a fix match).
    /// </summary>
    private sealed record LocalChildren(HashSet<int> Seasons, IReadOnlyDictionary<int, DateTime?> SeasonRefreshedAt, IReadOnlyList<LocalEpisode> Episodes);

    private async Task<LocalChildren> LocalChildrenAsync(MatchWork work, CancellationToken cancellationToken)
    {
        await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken);
        var shows = work.MergeTargetId is { } target ? new[] { work.ItemId, target } : [work.ItemId];
        var seasons = await db.CatalogItems.AsNoTracking()
            .Where(i => i.Type == CatalogItemType.Season && i.ParentId != null && shows.Contains(i.ParentId.Value) && i.Index != null)
            .Select(i => new { Index = i.Index!.Value, i.MetadataRefreshedAt }).ToListAsync(cancellationToken);
        var episodes = await db.CatalogItems.AsNoTracking()
            .Where(i => i.Type == CatalogItemType.Episode && i.GrandparentId != null && shows.Contains(i.GrandparentId.Value))
            .OrderBy(i => i.ParentIndex).ThenBy(i => i.Index).ThenBy(i => i.Id)
            .Select(i => new LocalEpisode(i.Id, i.ParentIndex ?? 0, i.Index, i.NormalizedTitle, i.ReleaseDate, i.MatchState == MatchState.Unmatched))
            .ToListAsync(cancellationToken);
        var all = seasons.Select(s => s.Index).ToHashSet();
        all.UnionWith(episodes.Select(e => e.Season));
        // Two shows (fix match onto a holder) may both have a season: the older refresh time counts.
        var refreshed = seasons.GroupBy(s => s.Index)
                               .ToDictionary(g => g.Key, g => g.Any(s => s.MetadataRefreshedAt == null) ? null : g.Min(s => s.MetadataRefreshedAt));
        return new LocalChildren(all, refreshed, episodes);
    }

    /******************************************************************
     *  Artwork (no gate)
     ******************************************************************/

    /// <summary>
    ///     Ingests one provider image. A ref the artwork store already turned into an original (same provider, kind and
    ///     path — TMDB paths never change content; a fixture file also by size and time) is reused without a download —
    ///     the record is kept on disk beside the store, survives restarts and restarts the original's grace period —
    ///     unless <paramref name="refetch"/> (admin Refresh / Fix match). A rejected image or a refused download leaves the
    ///     column unchanged; transient and credential failures propagate, and so does a store that cannot be written
    ///     (as a transient failure: a full or missing metadata volume is never the title's fault).
    /// </summary>
    private async Task<ImageSlot> IngestAsync(IMediaMetadataProvider provider, MetadataImageRef? image, bool refetch, CancellationToken cancellationToken)
    {
        if (image == null) return ImageSlot.Clear;
        var source = ArtworkSourceMemo.SourceOf(provider.Name, image);
        try
        {
            if (!refetch && source != null && await _store.FindSourceAsync(source, cancellationToken) is { } known)
                return ImageSlot.Set(known);

            MetadataImageData? data;
            try
            {
                data = await provider.FetchImageAsync(image, cancellationToken);
            }
            catch (MetadataProviderException ex) when (ex.Kind is MetadataErrorKind.Permanent or MetadataErrorKind.NotFound)
            {
                Log.Debug("Media server: a {Kind} image from {Provider} could not be fetched ({Reason})", image.Kind, provider.Name, ex.Message);
                return ImageSlot.Unchanged;
            }
            if (data == null) return ImageSlot.Unchanged;

            var result = await _store.IngestFromBytesAsync(data.Bytes, cancellationToken);
            if (source != null) await _store.RememberSourceAsync(source, result.Key, cancellationToken);
            return ImageSlot.Set(result);
        }
        catch (ArtworkRejectedException ex)
        {
            Log.Debug("Media server: a {Kind} image from {Provider} was refused ({Reason})", image.Kind, provider.Name, ex.Reason);
            return ImageSlot.Unchanged;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warning("Media server: the artwork folder could not be written ({Error}); matching waits and retries", ex.GetType().Name);
            throw new MetadataProviderException(provider.Name, MetadataErrorKind.Transient,
                                                "The artwork folder could not be written (is the metadata volume full or missing?); matching retries shortly.");
        }
    }

    /// <summary>
    ///     The title's textless backdrops (<see cref="MetadataArtwork.Backdrops"/>, ≤ <see cref="ArtworkBackdrops.Max"/>),
    ///     ingested like the main backdrop (which is reused when it is one of them, so it is never fetched twice). An empty
    ///     provider list clears <c>BackdropsJson</c>; when the provider lists some but none could be stored this time, the
    ///     plan leaves it unchanged (<see langword="null"/>).
    /// </summary>
    private async Task<IReadOnlyList<ArtworkBackdrop>?> IngestBackdropsAsync(IMediaMetadataProvider provider, MetadataArtwork artwork, ImageSlot main,
                                                                             bool refetch, CancellationToken cancellationToken)
    {
        if (artwork.Backdrops.Count == 0) return [];
        var stored = new List<ArtworkBackdrop>(ArtworkBackdrops.Max);
        foreach (var image in artwork.Backdrops.Take(ArtworkBackdrops.Max))
        {
            var slot = artwork.Backdrop != null && image.Origin == artwork.Backdrop.Origin && image.Path == artwork.Backdrop.Path && main.Kind == ImageSlotKind.Set
                ? main
                : await IngestAsync(provider, image, refetch, cancellationToken);
            if (slot is { Kind: ImageSlotKind.Set, Key: { } key }) stored.Add(new ArtworkBackdrop(key, slot.Size?.Width ?? 0, slot.Size?.Height ?? 0));
        }
        return stored.Count == 0 ? null : stored.DistinctBy(b => b.Key).ToList();
    }

    /// <summary>
    ///     Profile pictures for the first <see cref="MetadataLimits.ProfilePrefetchCount"/> cast members (by billing order);
    ///     a person whose stored picture is still in the store keeps it (its grace period restarted, and the key carried
    ///     in the plan, so it survives the person row being pruned and re-created meanwhile) unless
    ///     <paramref name="bypass"/>. Later cast members keep <c>ProfileKey = null</c> (no lazy fetch in v1).
    /// </summary>
    private async Task<IReadOnlyDictionary<int, ImageSlot>> IngestProfilesAsync(IMediaMetadataProvider provider, IReadOnlyList<MetadataCastMember> cast,
                                                                                bool bypass, CancellationToken cancellationToken)
    {
        var wanted = cast.OrderBy(c => c.Order).Take(MetadataLimits.ProfilePrefetchCount).Where(c => c.Profile != null).ToList();
        var slots = new Dictionary<int, ImageSlot>();
        if (wanted.Count == 0) return slots;

        Dictionary<int, string?> stored = new();
        if (!bypass)
        {
            var ids = wanted.Select(c => c.PersonTmdbId).ToList();
            await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken);
            stored = await db.People.AsNoTracking().Where(p => p.TmdbId != null && ids.Contains(p.TmdbId.Value))
                             .ToDictionaryAsync(p => p.TmdbId!.Value, p => p.ProfileKey, cancellationToken);
        }
        foreach (var member in wanted)
        {
            if (slots.ContainsKey(member.PersonTmdbId)) continue;
            if (!bypass && stored.TryGetValue(member.PersonTmdbId, out var key) && key != null && await TouchAsync(key, cancellationToken) is { } info)
            {
                slots[member.PersonTmdbId] = ImageSlot.Set(key, info.Colors?.ToJson());
                continue;
            }
            var slot = await IngestAsync(provider, member.Profile, bypass, cancellationToken);
            if (slot.Kind == ImageSlotKind.Set) slots[member.PersonTmdbId] = slot;
        }
        return slots;
    }

    /// <summary> Restarts a stored original's grace period; <see langword="null"/> when it is gone (or the store cannot be read: fetched again). </summary>
    private async Task<ArtworkInfo?> TouchAsync(string key, CancellationToken cancellationToken)
    {
        try
        {
            return await _store.TouchAsync(key, cancellationToken);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /******************************************************************
     *  Write (one short gated transaction per batch)
     ******************************************************************/

    /// <summary> What a write did. </summary>
    private readonly record struct ApplySummary(int Written, int NotMatched, IReadOnlyDictionary<int, int> Survivors);

    /// <summary>
    ///     Writes <paramref name="outcomes"/> in one transaction under the gate — a savepoint per item, so one failing
    ///     item never undoes the others — then publishes the change outside the gate.
    /// </summary>
    private async Task<ApplySummary> ApplyAsync(IReadOnlyList<MatchOutcome> outcomes, TimeSpan transientDelay, CancellationToken cancellationToken)
    {
        var survivors = new Dictionary<int, int>();
        if (outcomes.Count == 0) return new ApplySummary(0, 0, survivors);

        int written = 0, notMatched = 0;
        IReadOnlyDictionary<int, long> revisions;
        IReadOnlyCollection<int> changed;
        using (await _gate.EnterAsync(cancellationToken))
        {
            await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken);
            await using var tx = await db.Database.BeginTransactionAsync(cancellationToken);
            var session = new CatalogWriteSession(db, Now);
            var ratingCountry = _settings.Current.EffectiveRatingCountry;
            var index = 0;
            foreach (var outcome in outcomes)
            {
                var savepoint = "match" + index++;
                await tx.CreateSavepointAsync(savepoint, cancellationToken);
                var dirty = session.Dirty.ToList();
                var changedBefore = session.ChangedItems.ToList();
                try
                {
                    switch (outcome)
                    {
                        case MatchOutcome.Planned planned:
                            if (await CatalogMetadataWriter.ApplyAsync(session, _identity, planned.Plan, _options, ratingCountry, cancellationToken) is { } survivor)
                            {
                                survivors[planned.Work.ItemId] = survivor;
                                written++;
                            }
                            break;
                        case MatchOutcome.NotMatched missed:
                            if (await CatalogMetadataWriter.RecordNotMatchedAsync(session, missed.Work, missed.Issue, missed.Note, cancellationToken)) notMatched++;
                            break;
                        case MatchOutcome.Transient transient:
                            await CatalogMetadataWriter.RecordTransientAsync(session, transient.Work, transientDelay, cancellationToken);
                            break;
                    }
                    await db.SaveChangesAsync(cancellationToken);
                    await tx.ReleaseSavepointAsync(savepoint, cancellationToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    await tx.RollbackToSavepointAsync(savepoint, cancellationToken);
                    session.InvalidateCaches();
                    session.Dirty.Clear();
                    session.Dirty.UnionWith(dirty);
                    session.ChangedItems.Clear();
                    session.ChangedItems.UnionWith(changedBefore);
                    Log.Warning(ex, "Media server: writing the metadata of catalog item {ItemId} failed; it is retried later", outcome.Work.ItemId);
                    await CatalogMetadataWriter.RecordNotMatchedAsync(session, outcome.Work, MatchIssue.ProviderError,
                                                                      "Saving the metadata failed; it is retried later.", cancellationToken);
                    notMatched++;
                }
            }
            revisions = await session.CommitAsync(cancellationToken);
            await tx.CommitAsync(cancellationToken);
            changed = session.ChangedItems.ToList();
        }
        _notifier.Publish(revisions, changed);
        return new ApplySummary(written, notMatched, survivors);
    }

    /******************************************************************
     *  Administrator actions
     ******************************************************************/

    /// <summary>
    ///     Fix match: binds a movie or show root to <paramref name="tmdbId"/> as a manual, locked match. Fetches and
    ///     ingests first (no gate), then — as <b>one</b> transaction through the public
    ///     <see cref="CatalogIdentityService.ReKeyAsync(int, string, bool, Func{CatalogWriteSession, int, Task{IdentityOperationResult}}, CancellationToken)"/> —
    ///     re-keys it (a collision merges the item into the current holder — the whole show for a show — keeping every
    ///     user's state) and writes the metadata, <c>TmdbId</c>, <c>Manual</c> and <c>MatchLocked</c> on the survivor.
    ///     Either all of it is committed or nothing is; once the provider work is done the write is not cancelled.
    /// </summary>
    /// <param name="itemId"> The movie or show root. </param>
    /// <param name="tmdbId"> The TMDB id the administrator chose. </param>
    /// <param name="cancellationToken"> Cancels the work. </param>
    public async Task<CatalogActionResult> FixMatchAsync(int itemId, int tmdbId, CancellationToken cancellationToken)
    {
        if (tmdbId <= 0) return CatalogActionResult.Fail(CatalogActionError.BadRequest, "tmdbId must be a positive TMDB id.");
        var item = await ReadItemAsync(itemId, cancellationToken);
        if (item == null) return CatalogActionResult.Fail(CatalogActionError.NotFound, "Title not found.");
        if (item.IdentityKey == null || item.Type is not (CatalogItemType.Movie or CatalogItemType.Show))
            return CatalogActionResult.Fail(CatalogActionError.BadRequest, "Only movies and shows can be matched.");
        var selection = _selector.Select();
        if (selection.Provider == null) return CatalogActionResult.Fail(CatalogActionError.BadRequest, selection.Message);

        var newKey = IdentityKeys.WithTmdb(item.IdentityKey, tmdbId);
        int? holder;
        await using (var db = await _contextFactory.CreateDbContextAsync(cancellationToken))
            holder = await db.CatalogItems.AsNoTracking().Where(i => i.IdentityKey == newKey && i.Id != itemId).Select(i => (int?)i.Id).FirstOrDefaultAsync(cancellationToken);

        var work = WorkFor(item, MatchWorkKind.Refresh) with
        {
            ForcedTmdbId = tmdbId, Manual = true, BypassCache = true, RefetchImages = true, MergeTargetId = holder,
        };
        var outcome = await ResolveAsync(selection.Provider, work, cancellationToken);
        if (Failure(outcome, tmdbId, item.Type) is { } failure) return failure;
        var plan = ((MatchOutcome.Planned)outcome).Plan;

        // One unit: the re-key (or merge into the holder) and the manual match on the survivor. Not cancelled once the
        // fetch is done — an interrupted unit commits nothing, so a half-applied fix (new key, old TMDB id) cannot exist.
        IdentityOperationResult result;
        try
        {
            result = await _identity.ReKeyAsync(itemId, newKey, allowLocked: true, async (session, survivorId) =>
            {
                var survivor = await session.Db.CatalogItems.AsNoTracking().FirstOrDefaultAsync(i => i.Id == survivorId, CancellationToken.None);
                if (survivor == null) return new IdentityOperationResult(0, IdentityOperationError.NotFound);
                var final = plan.Work with
                {
                    ItemId = survivor.Id, IdentityKey = newKey, State = survivor.MatchState, Locked = survivor.MatchLocked, MergeTargetId = null,
                };
                var applied = await CatalogMetadataWriter.ApplyAsync(session, _identity, plan with { Work = final, NewKey = newKey }, _options,
                                                                     _settings.Current.EffectiveRatingCountry, CancellationToken.None);
                return applied is { } id
                    ? new IdentityOperationResult(id, IdentityOperationError.None)
                    : new IdentityOperationResult(0, IdentityOperationError.NotFound);
            }, CancellationToken.None);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.Warning(ex, "Media server: the fix match of catalog item {ItemId} could not be saved; nothing was changed", itemId);
            return CatalogActionResult.Fail(CatalogActionError.BadRequest, "Saving the match failed and nothing was changed; try again.");
        }
        if (!result.Succeeded)
            return CatalogActionResult.Fail(result.Error == IdentityOperationError.NotFound ? CatalogActionError.NotFound : CatalogActionError.BadRequest,
                                            result.Error == IdentityOperationError.TypeMismatch
                                                ? "That TMDB id already belongs to a title of another type."
                                                : "The title changed meanwhile; reload and try again.");
        _refreshAllPending.TryRemove(itemId, out _);
        var written = result.ItemId;
        return CatalogActionResult.Ok(written, written == itemId
            ? $"Matched to TMDB {(item.Type == CatalogItemType.Movie ? "movie" : "show")} {tmdbId}."
            : $"Matched to TMDB {(item.Type == CatalogItemType.Movie ? "movie" : "show")} {tmdbId} and merged into the title that already had it.");
    }

    /// <summary>
    ///     Refresh: re-reads a matched root by its TMDB id (or retries matching an unmatched one) right now, bypassing the
    ///     provider's response cache and the image memo. A locked manual match is refreshed and stays locked.
    /// </summary>
    /// <param name="itemId"> The movie or show root. </param>
    /// <param name="cancellationToken"> Cancels the work. </param>
    public async Task<CatalogActionResult> RefreshItemAsync(int itemId, CancellationToken cancellationToken)
    {
        var item = await ReadItemAsync(itemId, cancellationToken);
        if (item == null) return CatalogActionResult.Fail(CatalogActionError.NotFound, "Title not found.");
        if (item.IdentityKey == null || item.Type is not (CatalogItemType.Movie or CatalogItemType.Show))
            return CatalogActionResult.Fail(CatalogActionError.BadRequest, "Only movies and shows have TMDB metadata to refresh.");
        var selection = _selector.Select();
        if (selection.Provider == null) return CatalogActionResult.Fail(CatalogActionError.BadRequest, selection.Message);

        MatchWork work;
        if (item.MatchState is MatchState.Matched or MatchState.Manual && item.TmdbId is > 0)
            work = WorkFor(item, MatchWorkKind.Refresh) with { BypassCache = true, RefetchImages = true, Manual = true };
        else if (item.MatchLocked)
            return CatalogActionResult.Fail(CatalogActionError.BadRequest, "This title is locked as it is; unlock it, or use Fix match to choose its TMDB title.");
        else
            work = WorkFor(item, MatchWorkKind.Match) with { BypassCache = true, RefetchImages = true, Attempts = 0 };

        var outcome = await ResolveAsync(selection.Provider, work, cancellationToken);
        if (outcome is MatchOutcome.Transient transient)
            return CatalogActionResult.Fail(CatalogActionError.Unavailable, transient.Message,
                                            (int)Math.Ceiling(Math.Max(1, (transient.RetryAfter ?? TimeSpan.FromSeconds(30)).TotalSeconds)));
        if (outcome is MatchOutcome.CredentialsRejected rejected) return CatalogActionResult.Fail(CatalogActionError.BadRequest, rejected.Message);

        var applied = await ApplyAsync([outcome], _options.TransientBase, cancellationToken);
        if (outcome is MatchOutcome.NotMatched missed) return CatalogActionResult.Ok(itemId, missed.Note);
        return applied.Survivors.TryGetValue(itemId, out var survivor)
            ? CatalogActionResult.Ok(survivor, "Refreshed from " + (selection.DemoMode ? "the demo fixtures." : "TMDB."))
            : CatalogActionResult.Fail(CatalogActionError.BadRequest, "The title changed meanwhile; reload and try again.");
    }

    /// <summary>
    ///     Refresh all: retries every unlocked unmatched title now (backoff reset) and makes every unlocked match due,
    ///     then wakes the worker. Those titles are fetched past the provider's response cache (Refresh bypasses
    ///     caches); images already in the store are not downloaded again (a TMDB image path never changes content — a new
    ///     image gets a new path, which the fresh details carry). The caller checks that a provider exists first.
    ///     Returns how many titles were queued.
    /// </summary>
    /// <param name="cancellationToken"> Cancels the work. </param>
    public async Task<int> RequestRefreshAllAsync(CancellationToken cancellationToken)
    {
        var now = Now;
        int queued;
        using (await _gate.EnterAsync(cancellationToken))
        {
            await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken);
            await using var tx = await db.Database.BeginTransactionAsync(cancellationToken);
            var roots = db.CatalogItems.Where(i => i.IdentityKey != null && (i.Type == CatalogItemType.Movie || i.Type == CatalogItemType.Show) && !i.MatchLocked);
            var ids = await roots.Where(i => i.MatchState == MatchState.Unmatched
                                             || ((i.MatchState == MatchState.Matched || i.MatchState == MatchState.Manual) && i.TmdbId != null))
                                 .Select(i => i.Id).ToListAsync(cancellationToken);
            _refreshAllPending.Clear();
            foreach (var id in ids) _refreshAllPending.TryAdd(id, 0);
            queued = await roots.Where(i => i.MatchState == MatchState.Unmatched).ExecuteUpdateAsync(u => u
                .SetProperty(i => i.NextMatchAttemptAt, (DateTime?)null)
                .SetProperty(i => i.MatchAttempts, 0), cancellationToken);
            queued += await roots.Where(i => (i.MatchState == MatchState.Matched || i.MatchState == MatchState.Manual) && i.TmdbId != null)
                                 .ExecuteUpdateAsync(u => u.SetProperty(i => i.NextMatchAttemptAt, (DateTime?)now), cancellationToken);
            await db.CatalogItems.Where(i => i.Type == CatalogItemType.Episode && i.MatchState == MatchState.Unmatched && !i.MatchLocked)
                    .ExecuteUpdateAsync(u => u.SetProperty(i => i.NextMatchAttemptAt, (DateTime?)null).SetProperty(i => i.MatchAttempts, 0), cancellationToken);
            await tx.CommitAsync(cancellationToken);
        }
        _consecutiveTransient = 0;
        WakeForAdmin();
        return queued;
    }

    /// <summary> Wakes the worker for an administrator (e.g. after a lock change). </summary>
    public void RequestPass() => WakeForAdmin();

    private CatalogActionResult? Failure(MatchOutcome outcome, int tmdbId, CatalogItemType type) => outcome switch
    {
        MatchOutcome.Transient transient => CatalogActionResult.Fail(CatalogActionError.Unavailable, transient.Message,
            (int)Math.Ceiling(Math.Max(1, (transient.RetryAfter ?? TimeSpan.FromSeconds(30)).TotalSeconds))),
        MatchOutcome.CredentialsRejected rejected => CatalogActionResult.Fail(CatalogActionError.BadRequest, rejected.Message),
        MatchOutcome.NotMatched { Issue: MatchIssue.Gone } => CatalogActionResult.Fail(CatalogActionError.NotFound,
            $"TMDB has no {(type == CatalogItemType.Movie ? "movie" : "show")} with id {tmdbId}."),
        MatchOutcome.NotMatched missed => CatalogActionResult.Fail(CatalogActionError.BadRequest, missed.Note),
        _ => null,
    };

    private async Task<CatalogItem?> ReadItemAsync(int itemId, CancellationToken cancellationToken)
    {
        await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken);
        return await db.CatalogItems.AsNoTracking().FirstOrDefaultAsync(i => i.Id == itemId, cancellationToken);
    }

    /// <summary> Whether <paramref name="show"/> is still being made (weekly refresh) rather than ended (monthly). </summary>
    /// <param name="show"> The show's details. </param>
    internal static bool IsContinuing(ShowMetadata show) => show.InProduction || (show.Status != null && ContinuingStatuses.Contains(show.Status));

    private void SetStatus(Func<CatalogMatchSnapshot, CatalogMatchSnapshot> change) => _status.Update(change);
}
