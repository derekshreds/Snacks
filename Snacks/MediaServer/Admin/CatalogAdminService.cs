using Microsoft.EntityFrameworkCore;
using Snacks.MediaServer.Catalog.Matching;
using Snacks.MediaServer.Catalog.Providers;
using Snacks.MediaServer.Data;
using Snacks.MediaServer.Events;
using Snacks.MediaServer.Library.Cataloging;
using Snacks.MediaServer.Library.Classification;
using Snacks.MediaServer.Library.Identity;

namespace Snacks.MediaServer.Admin;

/// <summary> Which titles the Catalog page lists. </summary>
public enum CatalogListState
{
    /// <summary> Titles that need a look: unmatched (not locked), or with a recorded problem. </summary>
    Attention,

    /// <summary> Unmatched titles. </summary>
    Unmatched,

    /// <summary> Titles with several equally good TMDB candidates. </summary>
    Ambiguous,

    /// <summary> Automatically matched titles. </summary>
    Matched,

    /// <summary> Titles an administrator matched. </summary>
    Manual,

    /// <summary> Locked titles (the matcher leaves them alone). </summary>
    Locked,

    /// <summary> Everything. </summary>
    All,
}

/// <summary>
///     The Catalog &amp; matching page's data and the administrator's catalog actions that are not matcher passes:
///     listing titles with their match state and reasons, details with files for splits, TMDB search for the fix-match
///     picker, per-file splits and lock/unlock. Fix match and refresh go through <see cref="CatalogMatcher"/>. Every
///     write runs in a short gated transaction; nothing here calls the provider while holding the gate.
/// </summary>
public sealed class CatalogAdminService
{
    private readonly IDbContextFactory<MediaServerDbContext> _contextFactory;
    private readonly LibraryMutationGate _gate;
    private readonly CatalogWriter _writer;
    private readonly LibraryChangeNotifier _notifier;
    private readonly CatalogMatcher _matcher;
    private readonly IMetadataProviderSelector _selector;
    private readonly TimeProvider _time;

    /// <summary> Creates the service. </summary>
    public CatalogAdminService(IDbContextFactory<MediaServerDbContext> contextFactory, LibraryMutationGate gate, CatalogWriter writer,
                               LibraryChangeNotifier notifier, CatalogMatcher matcher, IMetadataProviderSelector selector, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(contextFactory);
        ArgumentNullException.ThrowIfNull(gate);
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(notifier);
        ArgumentNullException.ThrowIfNull(matcher);
        ArgumentNullException.ThrowIfNull(selector);
        ArgumentNullException.ThrowIfNull(time);
        _contextFactory = contextFactory;
        _gate           = gate;
        _writer         = writer;
        _notifier       = notifier;
        _matcher        = matcher;
        _selector       = selector;
        _time           = time;
    }

    /******************************************************************
     *  Read
     ******************************************************************/

    /// <summary> Titles of <paramref name="types"/>, filtered and paged, ordered by sort title. </summary>
    public async Task<(IReadOnlyList<CatalogEntryView> Items, int Total)> ListAsync(
        IReadOnlyList<CatalogItemType> types, CatalogListState state, int? libraryId, string? search, int skip, int take,
        CancellationToken cancellationToken)
    {
        await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken);
        var query = db.CatalogItems.AsNoTracking().Where(i => i.IdentityKey != null && types.Contains(i.Type));
        if (libraryId is { } library)
            query = query.Where(i => db.CatalogItemLibraries.Any(l => l.LibraryId == library && l.CatalogItemId == i.Id));
        query = state switch
        {
            CatalogListState.Attention => query.Where(i => (i.MatchState == MatchState.Unmatched && !i.MatchLocked) || i.MatchIssue != MatchIssue.None),
            CatalogListState.Unmatched => query.Where(i => i.MatchState == MatchState.Unmatched),
            CatalogListState.Ambiguous => query.Where(i => i.MatchIssue == MatchIssue.Ambiguous),
            CatalogListState.Matched   => query.Where(i => i.MatchState == MatchState.Matched),
            CatalogListState.Manual    => query.Where(i => i.MatchState == MatchState.Manual),
            CatalogListState.Locked    => query.Where(i => i.MatchLocked),
            _                          => query,
        };
        if (!string.IsNullOrWhiteSpace(search))
        {
            var pattern = "%" + search.Trim().Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%";
            query = query.Where(i => EF.Functions.Like(i.Title, pattern, "\\") || (i.OriginalTitle != null && EF.Functions.Like(i.OriginalTitle, pattern, "\\")));
        }

        var total = await query.CountAsync(cancellationToken);
        var page = await query.OrderBy(i => i.SortTitle).ThenBy(i => i.Id).Skip(skip).Take(take).ToListAsync(cancellationToken);
        return (await ViewsAsync(db, page, cancellationToken), total);
    }

    /// <summary> The type of an item; <see langword="null"/> when unknown. </summary>
    public async Task<CatalogItemType?> TypeOfAsync(int id, CancellationToken cancellationToken)
    {
        await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken);
        return await db.CatalogItems.AsNoTracking().Where(i => i.Id == id).Select(i => (CatalogItemType?)i.Type).FirstOrDefaultAsync(cancellationToken);
    }

    /// <summary> Counts per match state of movie and show titles, and episodes still waiting for TMDB data. </summary>
    public Task<object> CountsAsync(CancellationToken cancellationToken) => CountsAsync([CatalogItemType.Movie, CatalogItemType.Show], cancellationToken);

    /// <summary>
    ///     Counts per match state of the titles of <paramref name="types"/> (the list's type filter: movies and shows, or
    ///     albums and artists), and episodes still waiting for TMDB data.
    /// </summary>
    public async Task<object> CountsAsync(IReadOnlyList<CatalogItemType> types, CancellationToken cancellationToken)
    {
        await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken);
        var groups = await db.CatalogItems.AsNoTracking()
            .Where(i => i.IdentityKey != null && types.Contains(i.Type))
            .GroupBy(i => new { i.MatchState, i.MatchLocked, i.MatchIssue })
            .Select(g => new { g.Key.MatchState, g.Key.MatchLocked, g.Key.MatchIssue, Count = g.Count() })
            .ToListAsync(cancellationToken);
        var pendingEpisodes = !types.Contains(CatalogItemType.Show) ? 0 : await (from episode in db.CatalogItems.AsNoTracking()
                                     join show in db.CatalogItems.AsNoTracking() on episode.GrandparentId equals show.Id
                                     where episode.Type == CatalogItemType.Episode && episode.MatchState == MatchState.Unmatched
                                           && (show.MatchState == MatchState.Matched || show.MatchState == MatchState.Manual)
                                     select episode.Id).CountAsync(cancellationToken);
        return new
        {
            unmatched = groups.Where(g => g.MatchState == MatchState.Unmatched && !g.MatchLocked).Sum(g => g.Count),
            ambiguous = groups.Where(g => g.MatchIssue == MatchIssue.Ambiguous).Sum(g => g.Count),
            matched   = groups.Where(g => g.MatchState == MatchState.Matched).Sum(g => g.Count),
            manual    = groups.Where(g => g.MatchState == MatchState.Manual).Sum(g => g.Count),
            locked    = groups.Where(g => g.MatchLocked).Sum(g => g.Count),
            pendingEpisodes,
        };
    }

    /// <summary> One title with its files (movie), seasons/episodes/files (show) or tracks/files (album); <see langword="null"/> when unknown. </summary>
    public async Task<CatalogItemDetailView?> GetAsync(int id, CancellationToken cancellationToken)
    {
        await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken);
        var item = await db.CatalogItems.AsNoTracking().FirstOrDefaultAsync(i => i.Id == id, cancellationToken);
        if (item == null) return null;
        var entry = (await ViewsAsync(db, [item], cancellationToken))[0];
        var detail = new CatalogItemDetailView
        {
            Item = entry, Overview = item.Overview, BackdropKey = item.BackdropKey, LogoKey = item.LogoKey, ColorsJson = item.ColorsJson,
            ContentRating = item.ContentRating,
        };
        switch (item.Type)
        {
            case CatalogItemType.Movie:
            case CatalogItemType.Episode:
            case CatalogItemType.Track:
                return detail with { Files = (await FilesAsync(db, [item.Id], cancellationToken)).GetValueOrDefault(item.Id, []) };
            case CatalogItemType.Show:
            {
                var seasons = await db.CatalogItems.AsNoTracking().Where(i => i.Type == CatalogItemType.Season && i.ParentId == id)
                                      .OrderBy(i => i.Index).ToListAsync(cancellationToken);
                var episodes = await db.CatalogItems.AsNoTracking().Where(i => i.Type == CatalogItemType.Episode && i.GrandparentId == id)
                                       .OrderBy(i => i.ParentIndex).ThenBy(i => i.Index).ThenBy(i => i.Title).ToListAsync(cancellationToken);
                var files = await FilesAsync(db, episodes.Select(e => e.Id).ToList(), cancellationToken);
                return detail with
                {
                    Seasons = seasons.Select(s => new CatalogSeasonView(s.Id, s.Index, s.Title, episodes.Where(e => e.ParentId == s.Id)
                        .Select(e => Leaf(e, files)).ToList())).ToList(),
                };
            }
            case CatalogItemType.Album:
            {
                var tracks = await db.CatalogItems.AsNoTracking().Where(i => i.Type == CatalogItemType.Track && i.ParentId == id)
                                     .OrderBy(i => i.ParentIndex).ThenBy(i => i.Index).ThenBy(i => i.Title).ToListAsync(cancellationToken);
                var files = await FilesAsync(db, tracks.Select(t => t.Id).ToList(), cancellationToken);
                return detail with { Tracks = tracks.Select(t => Leaf(t, files)).ToList() };
            }
            default:
                return detail;
        }
    }

    private static CatalogLeafView Leaf(CatalogItem item, IReadOnlyDictionary<int, List<CatalogFileView>> files)
        => new(item.Id, item.Index, item.ParentIndex, item.Title, CatalogAdminViews.Name(item.MatchState),
               item.MatchIssue == MatchIssue.None ? null : item.MatchNote, item.ThumbKey, files.GetValueOrDefault(item.Id, []));

    private static async Task<Dictionary<int, List<CatalogFileView>>> FilesAsync(MediaServerDbContext db, IReadOnlyList<int> itemIds, CancellationToken cancellationToken)
    {
        var result = new Dictionary<int, List<CatalogFileView>>();
        foreach (var chunk in itemIds.Chunk(500))
        {
            var rows = await (from link in db.CatalogItemFiles.AsNoTracking()
                              join file in db.LibraryFiles.AsNoTracking() on link.LibraryFileId equals file.Id
                              where chunk.Contains(link.CatalogItemId)
                              orderby file.Path
                              select new { link.CatalogItemId, file }).ToListAsync(cancellationToken);
            foreach (var row in rows)
            {
                if (!result.TryGetValue(row.CatalogItemId, out var list)) result[row.CatalogItemId] = list = [];
                var f = row.file;
                list.Add(new CatalogFileView(f.Id, f.Path, f.FileName, f.Size, f.Width, f.Height, f.VideoCodec, f.Edition, f.DurationSeconds, f.MissingSince == null));
            }
        }
        return result;
    }

    /// <summary> Views of <paramref name="items"/> with their libraries and child/file counts (a fixed number of queries per page). </summary>
    private static async Task<List<CatalogEntryView>> ViewsAsync(MediaServerDbContext db, IReadOnlyList<CatalogItem> items, CancellationToken cancellationToken)
    {
        var ids = items.Select(i => i.Id).ToList();
        var libraries = (await db.CatalogItemLibraries.AsNoTracking().Where(l => ids.Contains(l.CatalogItemId)).ToListAsync(cancellationToken))
            .GroupBy(l => l.CatalogItemId).ToDictionary(g => g.Key, g => g.Select(l => l.LibraryId).OrderBy(x => x).ToList());
        var children = await db.CatalogItems.AsNoTracking().Where(i => i.ParentId != null && ids.Contains(i.ParentId.Value))
            .GroupBy(i => i.ParentId!.Value).Select(g => new { Id = g.Key, Count = g.Count() }).ToDictionaryAsync(g => g.Id, g => g.Count, cancellationToken);
        var episodes = await db.CatalogItems.AsNoTracking().Where(i => i.Type == CatalogItemType.Episode && i.GrandparentId != null && ids.Contains(i.GrandparentId.Value))
            .GroupBy(i => i.GrandparentId!.Value)
            .Select(g => new { Id = g.Key, Count = g.Count(), Unmatched = g.Count(e => e.MatchState == MatchState.Unmatched) })
            .ToDictionaryAsync(g => g.Id, cancellationToken);
        var files = await db.CatalogItemFiles.AsNoTracking().Where(l => ids.Contains(l.CatalogItemId))
            .GroupBy(l => l.CatalogItemId).Select(g => new { Id = g.Key, Count = g.Count() }).ToDictionaryAsync(g => g.Id, g => g.Count, cancellationToken);
        var parentIds = items.Where(i => i.Type == CatalogItemType.Album && i.ParentId != null).Select(i => i.ParentId!.Value).Distinct().ToList();
        var artists = await db.CatalogItems.AsNoTracking().Where(i => parentIds.Contains(i.Id)).ToDictionaryAsync(i => i.Id, i => i.Title, cancellationToken);

        return items.Select(item =>
        {
            episodes.TryGetValue(item.Id, out var episodeCounts);
            return new CatalogEntryView
            {
                Id            = item.Id,
                Type          = CatalogAdminViews.Name(item.Type),
                Title         = item.Title,
                OriginalTitle = item.OriginalTitle != item.Title ? item.OriginalTitle : null,
                Year          = item.Year,
                Artist        = item.ParentId is { } parent && item.Type == CatalogItemType.Album ? artists.GetValueOrDefault(parent) : null,
                MatchState    = CatalogAdminViews.Name(item.MatchState),
                Locked        = item.MatchLocked,
                Issue         = item.MatchIssue == MatchIssue.None ? null : CatalogAdminViews.Name(item.MatchIssue),
                Note          = item.MatchIssue == MatchIssue.None ? null : item.MatchNote,
                Attempts      = item.MatchAttempts,
                NextAttemptAt = LibraryAdminViews.Utc(item.NextMatchAttemptAt),
                TmdbId        = item.TmdbId,
                ImdbId        = item.ImdbId,
                TvdbId        = item.TvdbId,
                MusicBrainzId = item.Type is CatalogItemType.Artist or CatalogItemType.Album ? item.MusicBrainzMatchId ?? (item.Type == CatalogItemType.Artist ? item.MusicBrainzId : null) : null,
                PosterKey     = item.PosterKey ?? item.ThumbKey,
                Available     = item.IsAvailable,
                AddedAt       = DateTime.SpecifyKind(item.AddedAt, DateTimeKind.Utc),
                RefreshedAt   = LibraryAdminViews.Utc(item.MetadataRefreshedAt),
                Libraries     = libraries.GetValueOrDefault(item.Id, []),
                Counts        = new CatalogEntryCounts(children.GetValueOrDefault(item.Id), episodeCounts?.Count ?? 0, episodeCounts?.Unmatched ?? 0,
                                                       files.GetValueOrDefault(item.Id)),
            };
        }).ToList();
    }

    /******************************************************************
     *  TMDB search (fix-match picker)
     ******************************************************************/

    /// <summary>
    ///     Searches the active provider for the fix-match picker (text results only; candidate posters are not fetched).
    ///     Errors: no provider → <see cref="CatalogActionError.BadRequest"/>; transient → <see cref="CatalogActionError.Unavailable"/>.
    /// </summary>
    public async Task<(IReadOnlyList<MetadataSearchResult> Results, string? Provider, CatalogActionResult? Error)> SearchAsync(
        MetadataMediaKind kind, string query, int? year, CancellationToken cancellationToken)
    {
        var selection = _selector.Select();
        if (selection.Provider == null) return ([], null, CatalogActionResult.Fail(CatalogActionError.BadRequest, selection.Message));
        try
        {
            var results = await selection.Provider.SearchAsync(kind, query, year, MetadataRequestOptions.Default, cancellationToken);
            return (results, selection.Provider.Name, null);
        }
        catch (MetadataProviderException ex)
        {
            return ([], selection.Provider.Name, ex.Kind == MetadataErrorKind.Transient
                ? CatalogActionResult.Fail(CatalogActionError.Unavailable, ex.Message, (int)Math.Ceiling(Math.Max(1, (ex.RetryAfter ?? TimeSpan.FromSeconds(30)).TotalSeconds)))
                : CatalogActionResult.Fail(CatalogActionError.BadRequest, ex.Kind == MetadataErrorKind.Configuration ? _selector.Select().Message : ex.Message));
        }
    }

    /******************************************************************
     *  Split
     ******************************************************************/

    /// <summary>
    ///     Moves one file (version) off a movie, episode or track onto the item it really is (<c>SplitFile</c>; the
    ///     user state stays on the original). Movies: a TMDB movie or a title of its own. Only a title the split
    ///     <i>creates</i> is matched and locked (a TMDB movie like a fix match; a title of its own locked as it is, so the
    ///     matcher never merges it back); when a title already holds that identity the file simply joins it and that
    ///     title's match state and lock stay as they are. Episodes: another season/episode of the same show (its metadata
    ///     follows from the matcher). Tracks: a separate, locked track at the same position with the original's performers
    ///     (the folder scan then keeps the file there).
    /// </summary>
    public async Task<CatalogActionResult> SplitAsync(int itemId, CatalogSplitRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.FileId is not > 0) return CatalogActionResult.Fail(CatalogActionError.BadRequest, "fileId is required.");
        CatalogItem? item;
        await using (var db = await _contextFactory.CreateDbContextAsync(cancellationToken))
            item = await db.CatalogItems.AsNoTracking().FirstOrDefaultAsync(i => i.Id == itemId, cancellationToken);
        if (item == null) return CatalogActionResult.Fail(CatalogActionError.NotFound, "Title not found.");

        return item.Type switch
        {
            CatalogItemType.Movie   => await SplitMovieAsync(item, request.FileId.Value, request, cancellationToken),
            CatalogItemType.Episode => await SplitEpisodeAsync(item, request.FileId.Value, request, cancellationToken),
            CatalogItemType.Track   => await SplitTrackAsync(item, request.FileId.Value, request, cancellationToken),
            _ => CatalogActionResult.Fail(CatalogActionError.BadRequest, "Only a movie, episode or track version can be split off."),
        };
    }

    private async Task<CatalogActionResult> SplitMovieAsync(CatalogItem item, int fileId, CatalogSplitRequest request, CancellationToken cancellationToken)
    {
        string key, title;
        int? year;
        var tmdbId = request.TmdbId is > 0 ? request.TmdbId : null;
        if (tmdbId != null)
        {
            // Validate the id first (outside the gate); the metadata is written by the fix match below.
            var selection = _selector.Select();
            if (selection.Provider == null) return CatalogActionResult.Fail(CatalogActionError.BadRequest, selection.Message);
            MovieMetadata? movie;
            try { movie = await selection.Provider.GetMovieAsync(tmdbId.Value, MetadataRequestOptions.Refresh, cancellationToken); }
            catch (MetadataProviderException ex) when (ex.IsTransient)
            {
                return CatalogActionResult.Fail(CatalogActionError.Unavailable, ex.Message, (int)Math.Ceiling(Math.Max(1, (ex.RetryAfter ?? TimeSpan.FromSeconds(30)).TotalSeconds)));
            }
            catch (MetadataProviderException ex)
            {
                return CatalogActionResult.Fail(CatalogActionError.BadRequest, ex.Kind == MetadataErrorKind.Configuration ? _selector.Select().Message : ex.Message);
            }
            if (movie == null) return CatalogActionResult.Fail(CatalogActionError.NotFound, $"TMDB has no movie with id {tmdbId}.");
            key   = IdentityKeys.MovieTmdb(tmdbId.Value);
            title = movie.Title;
            year  = movie.Year;
        }
        else
        {
            title = (request.Title ?? "").Trim();
            year  = request.Year;
            if (title.Length is 0 or > 512) return CatalogActionResult.Fail(CatalogActionError.BadRequest, "Give the separate movie a title (or a TMDB id).");
            if (year is < 1800 or > 2200) return CatalogActionResult.Fail(CatalogActionError.BadRequest, "year must be between 1800 and 2200.");
            key = IdentityKeys.MovieLocal(title, year);
        }
        if (key == item.IdentityKey) return CatalogActionResult.Fail(CatalogActionError.BadRequest, "The file already belongs to that title.");

        var created = false;
        string? holderTitle = null;
        var result = await RunGatedAsync(async session =>
        {
            // Only a title this split creates is matched and locked here; an existing holder of the key keeps its state.
            var holder = await session.Db.CatalogItems.AsNoTracking().Where(i => i.IdentityKey == key)
                                      .Select(i => new { i.Id, i.Title }).FirstOrDefaultAsync(cancellationToken);
            holderTitle = holder?.Title;
            var target = await _writer.EnsureRootAsync(session, new CatalogWriter.RootSpec(CatalogItemType.Movie, key, title, year, MatchState.Unmatched)
            {
                TmdbId = tmdbId,
            }, cancellationToken);
            if (target.Id == item.Id) return new IdentityOperationResult(0, IdentityOperationError.TypeMismatch);
            created = holder == null;
            var split = await CatalogIdentityService.SplitFileCoreAsync(session, fileId, item.Id, target.Id, cancellationToken);
            // A title of its own stays put: locked, the matcher never searches it (and never merges it back).
            if (split.Succeeded && tmdbId == null && created)
                await session.Db.CatalogItems.Where(i => i.Id == target.Id).ExecuteUpdateAsync(u => u
                    .SetProperty(i => i.MatchLocked, true).SetProperty(i => i.UpdatedAt, session.Now), cancellationToken);
            return split;
        }, cancellationToken);
        if (!result.Succeeded) return SplitFailure(result);

        if (!created)
        {
            // The file joined a title that already had this identity: its match state and lock are left alone (a matched
            // title keeps being refreshed automatically; an unmatched one is matched by the next pass).
            _matcher.RequestPass();
            return CatalogActionResult.Ok(result.ItemId, $"Moved to the existing title “{holderTitle}”; its match is unchanged.");
        }
        if (tmdbId != null)
        {
            var fixedUp = await _matcher.FixMatchAsync(result.ItemId, tmdbId.Value, cancellationToken);
            return CatalogActionResult.Ok(fixedUp.Succeeded ? fixedUp.ItemId : result.ItemId, fixedUp.Succeeded
                ? "Split off and matched."
                : $"Split off; its metadata could not be fetched yet ({fixedUp.Message}) and is fetched automatically later.");
        }
        return CatalogActionResult.Ok(result.ItemId, "Split off as a title of its own (locked).");
    }

    private async Task<CatalogActionResult> SplitEpisodeAsync(CatalogItem item, int fileId, CatalogSplitRequest request, CancellationToken cancellationToken)
    {
        if (request.Season is not >= 0 || request.Episode is not > 0)
            return CatalogActionResult.Fail(CatalogActionError.BadRequest, "season (0 or more) and episode (1 or more) are required.");
        if (item.GrandparentId is not { } showId) return CatalogActionResult.Fail(CatalogActionError.BadRequest, "The episode has no show.");
        var season = request.Season.Value;
        var number = request.Episode.Value;

        var result = await RunGatedAsync(async session =>
        {
            var show = await session.Db.CatalogItems.FirstOrDefaultAsync(i => i.Id == showId, cancellationToken);
            if (show == null) return new IdentityOperationResult(0, IdentityOperationError.NotFound);
            var seasonItem = await _writer.EnsureSeasonAsync(session, show, season, cancellationToken);
            var target = await _writer.EnsureEpisodeAsync(session, show, seasonItem, new EpisodeIdentity(season, number, null), $"Episode {number}", null, cancellationToken);
            if (target.Id == item.Id) return new IdentityOperationResult(0, IdentityOperationError.TypeMismatch);
            return await CatalogIdentityService.SplitFileCoreAsync(session, fileId, item.Id, target.Id, cancellationToken);
        }, cancellationToken);
        if (!result.Succeeded) return SplitFailure(result);
        _matcher.RequestPass();
        return CatalogActionResult.Ok(result.ItemId, $"Moved to season {season}, episode {number}.");
    }

    private async Task<CatalogActionResult> SplitTrackAsync(CatalogItem item, int fileId, CatalogSplitRequest request, CancellationToken cancellationToken)
    {
        var title = (request.Title ?? "").Trim();
        if (title.Length is 0 or > 512) return CatalogActionResult.Fail(CatalogActionError.BadRequest, "Give the separate track a title.");
        var normalized = TitleNormalizer.Normalize(title);
        if (normalized.Length == 0 || normalized == item.NormalizedTitle)
            return CatalogActionResult.Fail(CatalogActionError.BadRequest, "Give the separate track a different title.");

        var result = await RunGatedAsync(async session =>
        {
            var db = session.Db;
            var target = await db.CatalogItems.FirstOrDefaultAsync(i => i.Type == CatalogItemType.Track && i.ParentId == item.ParentId
                                                                         && i.ParentIndex == item.ParentIndex && i.Index == item.Index
                                                                         && i.NormalizedTitle == normalized, cancellationToken);
            var fresh = target == null;
            if (target == null)
            {
                var sort = TitleNormalizer.SortTitle(title);
                target = new CatalogItem
                {
                    Type = CatalogItemType.Track, ParentId = item.ParentId, GrandparentId = item.GrandparentId, Index = item.Index,
                    ParentIndex = item.ParentIndex, Title = title, SortTitle = sort.Length > 512 ? sort[..512] : sort,
                    NormalizedTitle = normalized.Length > 512 ? normalized[..512] : normalized, ArtistName = item.ArtistName,
                    MatchState = MatchState.Local, MatchLocked = true, RatingSystem = RatingSystem.None, AddedAt = session.Now, UpdatedAt = session.Now,
                };
                db.CatalogItems.Add(target);
                await db.SaveChangesAsync(cancellationToken);
                session.Dirty.Add(target.Id);
            }
            var split = await CatalogIdentityService.SplitFileCoreAsync(session, fileId, item.Id, target.Id, cancellationToken);
            // The folder scan moves links off unlocked tracks: locking keeps the file on the track it was split to.
            if (split.Succeeded)
                await db.CatalogItems.Where(i => i.Id == target.Id).ExecuteUpdateAsync(u => u
                    .SetProperty(i => i.MatchLocked, true).SetProperty(i => i.UpdatedAt, session.Now), cancellationToken);
            // A new track gets the original's performers: the scan's performer sync skips locked tracks, so it would
            // otherwise never appear under them ("appears on", the artist's tracks).
            if (split.Succeeded && fresh)
            {
                var targetId = target.Id;
                var performers = await db.TrackArtists.AsNoTracking().Where(l => l.TrackId == item.Id).Select(l => l.ArtistId).ToListAsync(cancellationToken);
                var present = await db.TrackArtists.AsNoTracking().Where(l => l.TrackId == targetId).Select(l => l.ArtistId).ToListAsync(cancellationToken);
                foreach (var artistId in performers.Except(present))
                    db.TrackArtists.Add(new TrackArtist { TrackId = targetId, ArtistId = artistId });
                await db.SaveChangesAsync(cancellationToken);
                session.ChangedItems.Add(targetId);
            }
            return split;
        }, cancellationToken);
        return result.Succeeded ? CatalogActionResult.Ok(result.ItemId, "Split off as a separate track (locked).") : SplitFailure(result);
    }

    private static CatalogActionResult SplitFailure(IdentityOperationResult result) => result.Error switch
    {
        IdentityOperationError.NotFound  => CatalogActionResult.Fail(CatalogActionError.NotFound, "Title or file not found."),
        IdentityOperationError.NotLinked => CatalogActionResult.Fail(CatalogActionError.BadRequest, "That file is not a version of this title."),
        _                                => CatalogActionResult.Fail(CatalogActionError.BadRequest, "The file already belongs to that title."),
    };

    /******************************************************************
     *  Lock
     ******************************************************************/

    /// <summary>
    ///     Locks (the matcher never changes the title; an unmatched title keeps its local name — the prototype's "keep
    ///     unmatched") or unlocks (an unmatched title is retried at once; a match is refreshed on its schedule).
    /// </summary>
    public async Task<CatalogActionResult> SetLockedAsync(int itemId, bool locked, CancellationToken cancellationToken)
    {
        using (await _gate.EnterAsync(cancellationToken))
        {
            await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken);
            var item = await db.CatalogItems.FirstOrDefaultAsync(i => i.Id == itemId, cancellationToken);
            if (item == null) return CatalogActionResult.Fail(CatalogActionError.NotFound, "Title not found.");
            item.MatchLocked = locked;
            if (!locked && item.MatchState == MatchState.Unmatched)
            {
                item.NextMatchAttemptAt = null;
                item.MatchAttempts      = 0;
            }
            item.UpdatedAt = _time.GetUtcNow().UtcDateTime;
            await db.SaveChangesAsync(cancellationToken);
        }
        if (!locked) _matcher.RequestPass();
        return CatalogActionResult.Ok(itemId, locked ? "Locked: automatic matching leaves this title alone." : "Unlocked: automatic matching is on again.");
    }

    /******************************************************************
     *  Helpers
     ******************************************************************/

    /// <summary> Gate → context → transaction → session → work → commit (rollups, revisions) → publish outside the gate. </summary>
    private async Task<IdentityOperationResult> RunGatedAsync(Func<CatalogWriteSession, Task<IdentityOperationResult>> work, CancellationToken cancellationToken)
    {
        IdentityOperationResult result;
        IReadOnlyDictionary<int, long> revisions;
        IReadOnlyCollection<int> changed;
        using (await _gate.EnterAsync(cancellationToken))
        {
            await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken);
            await using var tx = await db.Database.BeginTransactionAsync(cancellationToken);
            var session = new CatalogWriteSession(db, _time.GetUtcNow().UtcDateTime);
            result = await work(session);
            if (!result.Succeeded)
            {
                await tx.RollbackAsync(cancellationToken);
                return result;
            }
            revisions = await session.CommitAsync(cancellationToken);
            await tx.CommitAsync(cancellationToken);
            changed = session.ChangedItems.ToList();
        }
        _notifier.Publish(revisions, changed);
        return result;
    }
}
