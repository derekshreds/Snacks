using System.Globalization;
using Microsoft.AspNetCore.Mvc;
using Snacks.MediaServer.Catalog.Arr;
using Snacks.MediaServer.Catalog.Matching;
using Snacks.MediaServer.Catalog.Providers;

namespace Snacks.MediaServer.Admin;

/// <summary>
///     Catalog &amp; matching for the control panel (<c>/media-server/catalog</c>): titles with their match state and the
///     reason they are not matched, live matcher progress, TMDB search, fix match (a show-level fix re-keys and merges the
///     whole show, keeping watch history), per-file split, lock/unlock, refresh one title (bypassing caches) and refresh
///     all. Answers <c>404 server_disabled</c> while the media server is off.
/// </summary>
// Listed in /openapi/v1.json explicitly: without [ApiController] (see MediaServerAdminAttribute) ApiExplorer would skip it.
[MediaServerAdmin]
[Route("api/media-server/catalog")]
[ApiExplorerSettings(IgnoreApi = false)]
public sealed class MediaCatalogController : ControllerBase
{
    private const string NotFoundMessage = "Title not found.";
    private const int MaxTake = 200;

    private readonly CatalogAdminService _catalog;
    private readonly CatalogMatcher _matcher;
    private readonly CatalogMatchStatus _status;
    private readonly ArrIdentityCatalog _arr;
    private readonly IMetadataProviderSelector _selector;

    /// <summary> Creates the controller. </summary>
    public MediaCatalogController(CatalogAdminService catalog, CatalogMatcher matcher, CatalogMatchStatus status, ArrIdentityCatalog arr,
                                  IMetadataProviderSelector selector)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(matcher);
        ArgumentNullException.ThrowIfNull(status);
        ArgumentNullException.ThrowIfNull(arr);
        ArgumentNullException.ThrowIfNull(selector);
        _catalog  = catalog;
        _matcher  = matcher;
        _status   = status;
        _arr      = arr;
        _selector = selector;
    }

    /******************************************************************
     *  Read
     ******************************************************************/

    /// <summary>
    ///     Matcher progress, provider state, counts per match state and the Sonarr/Radarr catalogs. The provider part is
    ///     evaluated now (cheap, no network), so it is right before the worker's first pass too.
    /// </summary>
    [HttpGet("status")]
    public async Task<IActionResult> Status()
    {
        var counts = await _catalog.CountsAsync(HttpContext.RequestAborted);
        var selection = _selector.Select();
        var snapshot = _status.Current with
        {
            ProviderState = selection.State,
            Provider      = selection.Provider?.Name,
            DemoMode      = selection.DemoMode,
        };
        if (snapshot.State is CatalogMatchActivity.Idle or CatalogMatchActivity.Unavailable)
            snapshot = snapshot with
            {
                State   = selection.CanMatch ? CatalogMatchActivity.Idle : CatalogMatchActivity.Unavailable,
                Message = selection.Message,
            };
        return Ok(new
        {
            matcher = CatalogAdminViews.Matcher(snapshot),
            counts,
            arr = new { radarr = ArrView(_arr.GetStatus(ArrSource.Radarr)), sonarr = ArrView(_arr.GetStatus(ArrSource.Sonarr)) },
        });
    }

    /// <summary> Titles, filtered and paged: <c>{ items: [CatalogEntry], total }</c>. </summary>
    /// <param name="state"> <c>attention</c> (default), <c>unmatched</c>, <c>ambiguous</c>, <c>matched</c>, <c>manual</c>, <c>locked</c>, <c>all</c>. </param>
    /// <param name="type"> Comma list of <c>movie</c>, <c>show</c>, <c>album</c>, <c>artist</c> (default <c>movie,show</c>). </param>
    /// <param name="libraryId"> Only titles available in this library. </param>
    /// <param name="q"> Title contains. </param>
    /// <param name="skip"> Offset. </param>
    /// <param name="take"> Page size (1–200, default 60). </param>
    [HttpGet("items")]
    public async Task<IActionResult> Items([FromQuery] string? state, [FromQuery] string? type, [FromQuery] int? libraryId, [FromQuery] string? q,
                                           [FromQuery] int? skip, [FromQuery] int? take)
    {
        if (!Enum.TryParse<CatalogListState>(state ?? "attention", ignoreCase: true, out var listState) || int.TryParse(state, out _))
            return MediaApiError.BadRequest("state must be attention, unmatched, ambiguous, matched, manual, locked or all.");
        if (!CatalogAdminViews.TryParseTypes(type, out var types))
            return MediaApiError.BadRequest("type must be a comma list of movie, show, album and artist.");
        if (skip is < 0 || take is < 1 or > MaxTake) return MediaApiError.BadRequest($"skip must be 0 or more and take between 1 and {MaxTake}.");
        if (q?.Length > 200) return MediaApiError.BadRequest("q must be at most 200 characters.");

        var (items, total) = await _catalog.ListAsync(types, listState, libraryId, q, skip ?? 0, take ?? 60, HttpContext.RequestAborted);
        return Ok(new { items, total });
    }

    /// <summary> One title with its files (movie), seasons/episodes/files (show) or tracks/files (album). </summary>
    /// <param name="id"> Item id. </param>
    [HttpGet("items/{id}")]
    public async Task<IActionResult> Item(int id)
    {
        var detail = await _catalog.GetAsync(id, HttpContext.RequestAborted);
        return detail == null ? MediaApiError.NotFound(NotFoundMessage) : Ok(detail);
    }

    /// <summary> Searches TMDB (or the demo fixtures) for the fix-match picker: <c>{ provider, results: [...] }</c>. </summary>
    /// <param name="type"> <c>movie</c> or <c>show</c>. </param>
    /// <param name="q"> Title (1–200 characters). </param>
    /// <param name="year"> Release / first-air year. </param>
    [HttpGet("search")]
    public async Task<IActionResult> Search([FromQuery] string? type, [FromQuery] string? q, [FromQuery] int? year)
    {
        MetadataMediaKind kind;
        switch (type?.ToLowerInvariant())
        {
            case "movie": kind = MetadataMediaKind.Movie; break;
            case "show":  kind = MetadataMediaKind.Show; break;
            default: return MediaApiError.BadRequest("type must be movie or show.");
        }
        var query = q?.Trim() ?? "";
        if (query.Length is 0 or > 200) return MediaApiError.BadRequest("q must be 1 to 200 characters.");
        if (year is < 1800 or > 2200) return MediaApiError.BadRequest("year must be between 1800 and 2200.");

        var (results, provider, error) = await _catalog.SearchAsync(kind, query, year, HttpContext.RequestAborted);
        if (error != null) return Error(error);
        return Ok(new
        {
            provider,
            results = results.Select(r => new
            {
                tmdbId = r.TmdbId, type = r.Kind == MetadataMediaKind.Movie ? "movie" : "show", title = r.Title,
                originalTitle = r.OriginalTitle != r.Title ? r.OriginalTitle : null, year = r.Year,
                releaseDate = r.ReleaseDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), overview = r.Overview,
            }),
        });
    }

    /******************************************************************
     *  Actions
     ******************************************************************/

    /// <summary>
    ///     Fix match: binds a movie or show to a TMDB id as a manual, locked match. A show-level fix moves the whole show
    ///     (seasons, episodes, files); if another title already has that TMDB id the two are merged and every player's
    ///     progress, My List and history are kept. <c>200 { item, mergedInto, message }</c>.
    /// </summary>
    /// <param name="id"> The movie or show. </param>
    /// <param name="request"> <c>{ tmdbId }</c>. </param>
    [HttpPost("items/{id}/match")]
    public async Task<IActionResult> Match(int id, [FromBody] CatalogMatchRequest? request)
    {
        if (request?.TmdbId is not > 0) return MediaApiError.BadRequest("tmdbId is required.");
        var result = await _matcher.FixMatchAsync(id, request.TmdbId.Value, HttpContext.RequestAborted);
        return await ResultAsync(result, mergedFrom: id);
    }

    /// <summary>
    ///     Splits one file (version) off a movie, episode or track onto the item it really is; the original keeps its watch
    ///     state. <c>200 { item, message }</c> with the item the file now belongs to.
    /// </summary>
    /// <param name="id"> The movie, episode or track the file is linked to now. </param>
    /// <param name="request"> <c>{ fileId, tmdbId? | title?, year? | season?, episode? }</c>. </param>
    [HttpPost("items/{id}/split")]
    public async Task<IActionResult> Split(int id, [FromBody] CatalogSplitRequest? request)
    {
        if (request == null) return MediaApiError.BadRequest("A split object is required.");
        var result = await _catalog.SplitAsync(id, request, HttpContext.RequestAborted);
        return await ResultAsync(result, mergedFrom: null);
    }

    /// <summary> Locks or unlocks a title (<c>{ locked }</c>): the matcher never changes a locked title. <c>200 { item, message }</c>. </summary>
    /// <param name="id"> Item id. </param>
    /// <param name="request"> <c>{ locked }</c>. </param>
    [HttpPut("items/{id}/lock")]
    public async Task<IActionResult> Lock(int id, [FromBody] CatalogLockRequest? request)
    {
        if (request?.Locked is not { } locked) return MediaApiError.BadRequest("locked (true or false) is required.");
        var result = await _catalog.SetLockedAsync(id, locked, HttpContext.RequestAborted);
        return await ResultAsync(result, mergedFrom: null);
    }

    /// <summary>
    ///     Refreshes one movie or show from TMDB now, bypassing the response cache and re-fetching its images (an unmatched
    ///     title is searched again). <c>200 { item, message }</c>; a transient TMDB failure → <c>503 capacity</c>.
    /// </summary>
    /// <param name="id"> The movie or show. </param>
    [HttpPost("items/{id}/refresh")]
    public async Task<IActionResult> Refresh(int id)
    {
        var result = await _matcher.RefreshItemAsync(id, HttpContext.RequestAborted);
        return await ResultAsync(result, mergedFrom: null);
    }

    /// <summary>
    ///     Retries every unlocked unmatched title and refreshes every unlocked match in the background, past the provider's
    ///     cached answers (images already stored are reused): <c>202 { queued }</c>. Without a provider (TMDB off or no
    ///     key, demo fixtures missing) nothing is queued or changed: <c>400 bad_request</c> with the reason.
    /// </summary>
    [HttpPost("refresh")]
    public async Task<IActionResult> RefreshAll()
    {
        var selection = _selector.Select();
        if (selection.Provider == null) return MediaApiError.BadRequest(selection.Message);
        var queued = await _matcher.RequestRefreshAllAsync(HttpContext.RequestAborted);
        return Accepted(new { queued });
    }

    /******************************************************************
     *  Helpers
     ******************************************************************/

    private async Task<IActionResult> ResultAsync(CatalogActionResult result, int? mergedFrom)
    {
        if (!result.Succeeded) return Error(result);
        var detail = await _catalog.GetAsync(result.ItemId, HttpContext.RequestAborted);
        return Ok(new
        {
            item       = detail?.Item,
            mergedInto = mergedFrom != null && result.ItemId != mergedFrom ? result.ItemId : (int?)null,
            message    = result.Message,
        });
    }

    private static IActionResult Error(CatalogActionResult result) => result.Error switch
    {
        CatalogActionError.NotFound    => MediaApiError.NotFound(result.Message),
        CatalogActionError.Unavailable => MediaApiError.Result(StatusCodes.Status503ServiceUnavailable, MediaApiErrorCodes.Capacity, result.Message,
                                                               result.RetryAfterSeconds ?? 30),
        _                              => MediaApiError.BadRequest(result.Message),
    };

    private static object ArrView(ArrCatalogStatus status) => new
    {
        configured    = status.Configured,
        refreshedAt   = LibraryAdminViews.Utc(status.RefreshedAt),
        titles        = status.Titles,
        files         = status.Files,
        lastError     = status.LastError,
        nextAttemptAt = LibraryAdminViews.Utc(status.NextAttemptAt),
    };
}

/// <summary> The <c>/media-server/catalog</c> page (data from <see cref="MediaCatalogController"/>). </summary>
[MediaServerAdmin]
public sealed class MediaCatalogPageController : Controller
{
    /// <summary> The Catalog &amp; matching page. </summary>
    [HttpGet("/media-server/catalog")]
    public IActionResult Index() => View("~/Views/MediaServer/Catalog.cshtml");
}
