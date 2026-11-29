using System.Globalization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Snacks.MediaServer.Accounts;
using Snacks.MediaServer.Api.Browse;
using Snacks.MediaServer.Data;
using Snacks.MediaServer.Library;

namespace Snacks.MediaServer.Api;

/// <summary>
///     Browse routes of the player API: <c>/home</c>, <c>/items</c> (+ facets), <c>/items/index</c>,
///     <c>/items/{id}</c>, its children and related titles, <c>/people/{id}</c>, <c>/search</c> and <c>/libraries</c>.
///     Every response is built from <see cref="PlayerPolicy"/>; content the profile may not see is reported as
///     <c>404 not_found</c> (with <c>mergedInto</c> only for an alias whose target is visible). <c>/home</c>,
///     <c>/items</c>, <c>/items/index</c> and <c>/items/{id}</c> carry weak ETags computed before any query
///     (<see cref="BrowseETags"/>): a matching <c>If-None-Match</c> answers <c>304</c> without touching the database.
/// </summary>
// Listed in /openapi/v1.json explicitly: without [ApiController] (see PlayerEndpointAttribute) ApiExplorer would skip it.
[PlayerEndpoint]
[PlayerAuth(PlayerAuthClass.Access)]
[Route("api/media/v1")]
[ApiExplorerSettings(IgnoreApi = false)]
public sealed class BrowseController : ControllerBase
{
    private const string ItemNotFound = "Item not found.";

    private readonly IDbContextFactory<MediaServerDbContext> _contextFactory;
    private readonly BrowseETags                             _etags;
    private readonly LibraryStatusService                    _status;
    private readonly TimeProvider                            _clock;
    private readonly MediaServerSettingsStore                _settings;
    private readonly Snacks.MediaServer.Playback.Extras.TrickplayService? _trickplay;
    private readonly Snacks.MediaServer.Playback.Extras.PreviewService? _previews;

    /// <summary> Creates the controller. </summary>
    /// <param name="contextFactory"> mediaserver.db (the gate answers <c>server_disabled</c> while off). </param>
    /// <param name="etags"> ETag computation. </param>
    /// <param name="status"> In-memory library scan status. </param>
    /// <param name="clock"> Time source. </param>
    /// <param name="settings"> Media server settings (the Home genre-row floor). </param>
    /// <param name="trickplay">
    ///     Trickplay sets — the Continue cards' session-free reference on <c>/home</c> and the detail-open trigger of
    ///     <c>/items/{id}</c>; optional (none).
    /// </param>
    /// <param name="previews"> Motion previews on <c>/home</c>'s featured and row cards; optional (none). </param>
    public BrowseController(IDbContextFactory<MediaServerDbContext> contextFactory, BrowseETags etags, LibraryStatusService status, TimeProvider clock,
                            MediaServerSettingsStore settings, Snacks.MediaServer.Playback.Extras.TrickplayService? trickplay = null,
                            Snacks.MediaServer.Playback.Extras.PreviewService? previews = null)
    {
        ArgumentNullException.ThrowIfNull(contextFactory);
        ArgumentNullException.ThrowIfNull(etags);
        ArgumentNullException.ThrowIfNull(status);
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(settings);
        _contextFactory = contextFactory;
        _etags          = etags;
        _status         = status;
        _clock          = clock;
        _settings       = settings;
        _trickplay      = trickplay;
        _previews       = previews;
    }

    private PlayerPrincipal Principal => HttpContext.GetPlayerPrincipal()!;

    /******************************************************************
     *  Home and lists
     ******************************************************************/

    /// <summary>
    ///     <c>{ featured: [FeaturedItem], rows: [{id, title, kind, items: [HomeItem], reason, layout, priority, landing, tags}] }</c>
    ///     (ETag). Optional <c>tz</c>: the viewer's IANA time zone, for reason texts that name a day (<c>400</c> when malformed;
    ///     a well-formed zone this server does not know is ignored — the page is built as without <c>tz</c>).
    /// </summary>
    [HttpGet("home")]
    public async Task<IActionResult> Home()
    {
        TimeZoneInfo? zone = null;
        if (Request.Query.TryGetValue("tz", out var tz) && !string.IsNullOrEmpty(tz.ToString()) && !HomeOptions.TryParseZone(tz.ToString(), out zone))
            return MediaApiError.BadRequest("tz must be a time zone name such as Europe/Berlin (at most 64 letters, digits and _ + - /).");
        var principal = Principal;
        var now       = _clock.GetUtcNow().UtcDateTime;
        var options   = new HomeOptions { MinGenreRowItems = _settings.Current.HomeMinGenreRowItems, TimeZone = zone, Trickplay = _trickplay, Previews = _previews };
        // The cards carry asset URLs (Continue trickplay references, previews): an asset that became ready or went moves
        // the tag, and so does turning previews on or off.
        var jobs      = _trickplay?.Jobs;
        var etag      = _etags.For(principal, "home", options.Key(now) + (jobs == null ? "" : "|a" + jobs.Revision.ToString(CultureInfo.InvariantCulture))
                                                      + (_previews is { Enabled: true } ? "|p" : ""));
        if (PlayerJson.Matches(Request, etag)) return PlayerJson.NotModified(Response, etag);

        await using var db = await _contextFactory.CreateDbContextAsync(HttpContext.RequestAborted);
        return PlayerJson.Ok(Response, await HomeQuery.BuildAsync(db, principal, now, options, HttpContext.RequestAborted), etag);
    }

    /// <summary>
    ///     <c>{ items: [ItemSummary], total, facets? }</c> filtered by <c>type, libraryId, genre, decade, contentRating,
    ///     resolution, hdr, watched, inMyList</c>, sorted by <c>sort</c> (+ <c>order</c>, <c>seed</c>), paged by
    ///     <c>skip</c>/<c>take</c> (≤ 200); <c>facets</c> on the first page (ETag).
    /// </summary>
    [HttpGet("items")]
    public async Task<IActionResult> Items()
    {
        var parsed = ItemsFilter.Parse(Request.Query, forIndex: false);
        if (!parsed.Succeeded) return parsed.Failure!.ToResult();
        var filter    = parsed.Value!;
        var principal = Principal;
        var etag      = _etags.For(principal, "items", filter.Key);
        if (PlayerJson.Matches(Request, etag)) return PlayerJson.NotModified(Response, etag);

        await using var db = await _contextFactory.CreateDbContextAsync(HttpContext.RequestAborted);
        if (filter.LibraryId is { } libraryId && !await LibrariesQuery.IsAccessibleAsync(db, principal, libraryId, HttpContext.RequestAborted))
            return MediaApiError.NotFound("Library not found.");
        return PlayerJson.Ok(Response, await ItemsQuery.PageAsync(db, principal, filter, HttpContext.RequestAborted), etag);
    }

    /// <summary> <c>{ letters: [{letter: "#"|"A".."Z", offset, count}] }</c> for the same filters, <c>sort=title</c> (ETag). </summary>
    [HttpGet("items/index")]
    public async Task<IActionResult> Index()
    {
        var parsed = ItemsFilter.Parse(Request.Query, forIndex: true);
        if (!parsed.Succeeded) return parsed.Failure!.ToResult();
        var filter    = parsed.Value!;
        var principal = Principal;
        var etag      = _etags.For(principal, "items/index", filter.Key);
        if (PlayerJson.Matches(Request, etag)) return PlayerJson.NotModified(Response, etag);

        await using var db = await _contextFactory.CreateDbContextAsync(HttpContext.RequestAborted);
        if (filter.LibraryId is { } libraryId && !await LibrariesQuery.IsAccessibleAsync(db, principal, libraryId, HttpContext.RequestAborted))
            return MediaApiError.NotFound("Library not found.");
        return PlayerJson.Ok(Response, await ItemsQuery.IndexAsync(db, principal, filter, HttpContext.RequestAborted), etag);
    }

    /******************************************************************
     *  Items
     ******************************************************************/

    /// <summary> <c>ItemSummary</c> + the per-type detail members (ETag). </summary>
    /// <param name="id"> Item id. </param>
    [HttpGet("items/{id}")]
    public async Task<IActionResult> Item(int id)
    {
        var principal = Principal;
        var etag      = _etags.For(principal, "items/" + id.ToString(CultureInfo.InvariantCulture), "");
        if (PlayerJson.Matches(Request, etag)) return PlayerJson.NotModified(Response, etag);

        await using var db = await _contextFactory.CreateDbContextAsync(HttpContext.RequestAborted);
        var detail = await DetailQuery.ItemAsync(db, principal, id, HttpContext.RequestAborted);
        if (detail == null) return await NotFoundAsync(db, principal, id);
        // Someone is looking at a movie or an episode — make its seek thumbnails before Play (throttled, off the request).
        if (_trickplay != null && DefaultVideoVersion(detail) is { } fileId) _trickplay.RequestForDetail(principal.UserId, fileId);
        return PlayerJson.Ok(Response, detail, etag);
    }

    /// <summary> <c>{ items: [ItemSummary], total }</c>: seasons, episodes, albums or tracks in order. </summary>
    /// <param name="id"> Item id. </param>
    [HttpGet("items/{id}/children")]
    public async Task<IActionResult> Children(int id)
    {
        var paging = Paging.Parse(Request.Query, 60);
        if (!paging.Succeeded) return paging.Failure!.ToResult();
        var principal = Principal;
        await using var db = await _contextFactory.CreateDbContextAsync(HttpContext.RequestAborted);
        var page = await DetailQuery.ChildrenAsync(db, principal, id, paging.Value.Skip, paging.Value.Take, HttpContext.RequestAborted);
        return page == null ? await NotFoundAsync(db, principal, id) : PlayerJson.Ok(page);
    }

    /// <summary> <c>{ items: [ItemSummary] }</c>: more like this (≤ 12; movies and shows). </summary>
    /// <param name="id"> Item id. </param>
    [HttpGet("items/{id}/related")]
    public async Task<IActionResult> Related(int id)
    {
        var principal = Principal;
        await using var db = await _contextFactory.CreateDbContextAsync(HttpContext.RequestAborted);
        var related = await DetailQuery.RelatedAsync(db, principal, id, HttpContext.RequestAborted);
        return related == null ? await NotFoundAsync(db, principal, id) : PlayerJson.Ok(new ItemsView<ItemSummaryView>(related));
    }

    /// <summary> <c>{ person: {id, name, profile}, items: [ItemSummary] }</c>: the person's titles the profile may see. </summary>
    /// <param name="id"> Person id. </param>
    [HttpGet("people/{id}")]
    public async Task<IActionResult> Person(int id)
    {
        await using var db = await _contextFactory.CreateDbContextAsync(HttpContext.RequestAborted);
        var page = await DetailQuery.PersonAsync(db, Principal, id, HttpContext.RequestAborted);
        return page == null ? MediaApiError.NotFound("Person not found.") : PlayerJson.Ok(page);
    }

    /// <summary> <c>{ query, groups: [{type, items}] }</c>: full-text search, groups in the requested order (empty ones included). </summary>
    [HttpGet("search")]
    public async Task<IActionResult> Search()
    {
        var problems = new List<string>();
        var query    = Request.Query["q"].ToString().Trim();
        if (query.Length > 200) query = query[..200];
        var types    = ItemsFilter.ParseTypes(Request.Query.TryGetValue("types", out var t) && !string.IsNullOrEmpty(t.ToString()) ? t.ToString() : null, problems)
                       ?? SearchQuery.DefaultTypes;
        var take     = SearchQuery.DefaultTake;
        if (Request.Query.TryGetValue("take", out var takeText) && !string.IsNullOrEmpty(takeText.ToString()))
        {
            if (int.TryParse(takeText.ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out var value)) take = Math.Min(value, SearchQuery.MaxTake);
            else problems.Add("take must be an integer from 0 to 50.");
        }
        if (problems.Count > 0) return MediaApiError.BadRequest(string.Join(" ", problems));

        await using var db = await _contextFactory.CreateDbContextAsync(HttpContext.RequestAborted);
        return PlayerJson.Ok(await SearchQuery.RunAsync(db, Principal, query, types, take, HttpContext.RequestAborted));
    }

    /// <summary> <c>{ items: [{id, name, kind, itemCounts, scan}] }</c>: the libraries the profile may access. </summary>
    [HttpGet("libraries")]
    public async Task<IActionResult> Libraries()
    {
        await using var db = await _contextFactory.CreateDbContextAsync(HttpContext.RequestAborted);
        return PlayerJson.Ok(await LibrariesQuery.ListAsync(db, Principal, _status, HttpContext.RequestAborted));
    }

    /******************************************************************
     *  Helpers
     ******************************************************************/

    /// <summary> The default version of a playable movie or episode detail (versions are default first), or null. </summary>
    private static int? DefaultVideoVersion(object detail)
    {
        var versions = detail switch
        {
            MovieDetailView movie     => movie.Versions,
            EpisodeDetailView episode => episode.Versions,
            _                         => null,
        };
        return versions is [{ Playable: true, Video: not null } first, ..] ? first.Id : null;
    }

    private async Task<IActionResult> NotFoundAsync(MediaServerDbContext db, PlayerPrincipal principal, int id)
        => await PlayerNotFound.ItemAsync(db, principal, id, HttpContext.RequestAborted);
}

/// <summary> <c>404 not_found</c> for an item id, with <c>mergedInto</c> when the id is an alias of an item the profile may see. </summary>
internal static class PlayerNotFound
{
    /// <summary> The envelope for <paramref name="id"/>. </summary>
    public static async Task<IActionResult> ItemAsync(MediaServerDbContext db, PlayerPrincipal principal, int id, CancellationToken cancellationToken)
    {
        var merged = id > 0 ? await DetailQuery.MergedIntoAsync(db, principal, id, cancellationToken) : null;
        return merged is { } target
            ? MediaApiError.Result(StatusCodes.Status404NotFound, MediaApiErrorCodes.NotFound, "This title was merged into another one.",
                                   extra: new Dictionary<string, object?> { ["mergedInto"] = target })
            : MediaApiError.NotFound("Item not found.");
    }
}

/// <summary> <c>skip</c>/<c>take</c> of the paged player routes (take clamped to 200). </summary>
/// <param name="Skip"> Offset. </param>
/// <param name="Take"> Page size. </param>
internal readonly record struct Paging(int Skip, int Take)
{
    /// <summary> Parses the query (<c>400 bad_request</c> for anything but non-negative integers). </summary>
    public static PlayerOutcome<Paging> Parse(IQueryCollection query, int defaultTake)
    {
        var problems = new List<string>();
        int Read(string name, int fallback, int max)
        {
            if (!query.TryGetValue(name, out var values) || string.IsNullOrEmpty(values.ToString())) return fallback;
            if (int.TryParse(values.ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out var value)) return Math.Min(value, max);
            problems.Add($"{name} must be a non-negative integer.");
            return fallback;
        }
        var skip = Read("skip", 0, 10_000_000);
        var take = Read("take", defaultTake, 200);
        return problems.Count > 0 ? PlayerFailure.BadRequest(string.Join(" ", problems)) : new Paging(skip, take);
    }
}
