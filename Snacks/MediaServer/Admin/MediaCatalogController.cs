using System.Globalization;
using Microsoft.AspNetCore.Mvc;
using Snacks.MediaServer.Catalog.Arr;
using Snacks.MediaServer.Catalog.Matching;
using Snacks.MediaServer.Catalog.Music;
using Snacks.MediaServer.Catalog.Providers;
using Snacks.MediaServer.Data;

namespace Snacks.MediaServer.Admin;

/// <summary>
///     Catalog &amp; matching for the control panel (<c>/media-server/catalog</c>): titles with their match state and the
///     reason they are not matched, live matcher progress, TMDB and MusicBrainz search, fix match (a show-level fix re-keys and
///     merges the whole show, keeping watch history; artists and albums are matched with MusicBrainz), per-file split,
///     lock/unlock, refresh one title (bypassing caches), unmatch (artists and albums) and refresh all. Answers <c>404 server_disabled</c> while the media server is off.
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
    private readonly MusicMatcher _music;

    /// <summary> Creates the controller. </summary>
    public MediaCatalogController(CatalogAdminService catalog, CatalogMatcher matcher, CatalogMatchStatus status, ArrIdentityCatalog arr,
                                  IMetadataProviderSelector selector, MusicMatcher music)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(matcher);
        ArgumentNullException.ThrowIfNull(status);
        ArgumentNullException.ThrowIfNull(arr);
        ArgumentNullException.ThrowIfNull(selector);
        ArgumentNullException.ThrowIfNull(music);
        _catalog  = catalog;
        _matcher  = matcher;
        _status   = status;
        _arr      = arr;
        _selector = selector;
        _music    = music;
    }

    /******************************************************************
     *  Read
     ******************************************************************/

    /// <summary>
    ///     Matcher progress, provider state, counts per match state and the Sonarr/Radarr catalogs. The provider part is
    ///     evaluated now (cheap, no network), so it is right before the worker's first pass too. <c>music.on</c> says whether
    ///     artists and albums are matched with MusicBrainz.
    /// </summary>
    /// <param name="type"> The counts' types, as the list's <c>type</c> (default <c>movie,show</c>; <c>album,artist</c> for music). </param>
    [HttpGet("status")]
    public async Task<IActionResult> Status([FromQuery] string? type)
    {
        if (!CatalogAdminViews.TryParseTypes(type, out var types))
            return MediaApiError.BadRequest("type must be a comma list of movie, show, album and artist.");
        var counts = await _catalog.CountsAsync(types, HttpContext.RequestAborted);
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
            music = new { on = _music.IsOn },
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

    /// <summary>
    ///     Searches TMDB (or the demo fixtures) for the fix-match picker: <c>{ provider, results: [...] }</c>. For artists and
    ///     albums it searches MusicBrainz (<c>provider: "musicbrainz"</c>; results <c>{ musicBrainzId, type, title, year, kind,
    ///     disambiguation, country, artist }</c>), ahead of the background matching in MusicBrainz's one-a-second queue.
    /// </summary>
    /// <param name="type"> <c>movie</c>, <c>show</c>, <c>album</c> or <c>artist</c>. </param>
    /// <param name="q"> Title or name (1–200 characters). </param>
    /// <param name="year"> Release / first-air year (albums and artists: listed first when it matches). </param>
    /// <param name="artist"> Albums: the album artist to search under (optional, up to 200 characters). </param>
    [HttpGet("search")]
    public async Task<IActionResult> Search([FromQuery] string? type, [FromQuery] string? q, [FromQuery] int? year, [FromQuery] string? artist)
    {
        MetadataMediaKind kind;
        var query = q?.Trim() ?? "";
        if (query.Length is 0 or > 200) return MediaApiError.BadRequest("q must be 1 to 200 characters.");
        if (year is < 1800 or > 2200) return MediaApiError.BadRequest("year must be between 1800 and 2200.");
        switch (type?.ToLowerInvariant())
        {
            case "movie": kind = MetadataMediaKind.Movie; break;
            case "show":  kind = MetadataMediaKind.Show; break;
            case "album" or "artist":
            {
                if (artist?.Length > 200) return MediaApiError.BadRequest("artist must be at most 200 characters.");
                var music = type.Equals("artist", StringComparison.OrdinalIgnoreCase) ? CatalogItemType.Artist : CatalogItemType.Album;
                var (found, problem) = await _music.SearchAsync(music, query, music == CatalogItemType.Album ? artist?.Trim() : null, year, HttpContext.RequestAborted);
                if (problem != null) return MediaApiError.BadRequest(problem);
                return Ok(new
                {
                    provider = "musicbrainz",
                    results = found.Select(r => new
                    {
                        musicBrainzId = r.MusicBrainzId, type = r.Kind, title = r.Title, year = r.Year, kind = r.Type,
                        disambiguation = r.Disambiguation, country = r.Country, artist = r.Artist,
                    }),
                });
            }
            default: return MediaApiError.BadRequest("type must be movie, show, album or artist.");
        }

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
    /// <param name="id"> The movie or show; or an artist or album. </param>
    /// <param name="request"> <c>{ tmdbId }</c>; for an artist or album <c>{ musicBrainzId }</c> (an id or musicbrainz.org link: the artist, or
    /// the album's release group or a release of it) — fetched now and kept as a manual, locked match. </param>
    [HttpPost("items/{id}/match")]
    public async Task<IActionResult> Match(int id, [FromBody] CatalogMatchRequest? request)
    {
        if (!string.IsNullOrWhiteSpace(request?.MusicBrainzId))
            return await ResultAsync(await _music.FixMatchAsync(id, request.MusicBrainzId, HttpContext.RequestAborted), mergedFrom: null);
        if (request?.TmdbId is not > 0) return MediaApiError.BadRequest("tmdbId is required (musicBrainzId for artists and albums).");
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
        if (result.Succeeded && !locked) _music.Wake();
        return await ResultAsync(result, mergedFrom: null);
    }

    /// <summary>
    ///     Refreshes one movie or show from TMDB now, bypassing the response cache and re-fetching its images (an unmatched
    ///     title is searched again). <c>200 { item, message }</c>; a transient TMDB failure → <c>503 capacity</c>.
    /// </summary>
    /// <param name="id"> The movie or show; or an artist or album (MusicBrainz: a fixed match is re-read and stays fixed, anything
    /// else — also an item kept as it is or unmatched — is unlocked and matched again). </param>
    [HttpPost("items/{id}/refresh")]
    public async Task<IActionResult> Refresh(int id)
    {
        var type = await _catalog.TypeOfAsync(id, HttpContext.RequestAborted);
        var result = type is CatalogItemType.Artist or CatalogItemType.Album
            ? await _music.RefreshItemAsync(id, HttpContext.RequestAborted)
            : await _matcher.RefreshItemAsync(id, HttpContext.RequestAborted);
        return await ResultAsync(result, mergedFrom: null);
    }

    /// <summary>
    ///     Unmatch an artist or album: removes its MusicBrainz match and everything fetched online for it (genres, biography,
    ///     credits, the online photo or cover, background and logo) and keeps it as it is (locked) until it is refreshed or
    ///     its match is fixed. Local art and the tag names stay. <c>200 { item, message }</c>.
    /// </summary>
    /// <param name="id"> The artist or album. </param>
    [HttpPost("items/{id}/unmatch")]
    public async Task<IActionResult> Unmatch(int id)
        => await ResultAsync(await _music.UnmatchAsync(id, HttpContext.RequestAborted), mergedFrom: null);

    /// <summary>
    ///     Retries every unlocked unmatched title and refreshes every unlocked match in the background, past the provider's
    ///     cached answers (images already stored are reused), artists and albums too while online music info is on:
    ///     <c>202 { queued }</c>. With neither (TMDB off or no key, demo fixtures missing, and music off) nothing is queued or
    ///     changed: <c>400 bad_request</c> with the reason.
    /// </summary>
    [HttpPost("refresh")]
    public async Task<IActionResult> RefreshAll()
    {
        var selection = _selector.Select();
        if (selection.Provider == null && !_music.IsOn) return MediaApiError.BadRequest(selection.Message);
        var queued = selection.Provider == null ? 0 : await _matcher.RequestRefreshAllAsync(HttpContext.RequestAborted);
        queued += await _music.RequestRefreshAllAsync(HttpContext.RequestAborted);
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
