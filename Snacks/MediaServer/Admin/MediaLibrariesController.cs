using Microsoft.AspNetCore.Mvc;
using Snacks.MediaServer.Library;
using Snacks.MediaServer.Library.Scanning;
using Snacks.Services;

namespace Snacks.MediaServer.Admin;

/// <summary>
///     Library administration for the control panel (<c>/media-server/libraries</c>): list with live scan state,
///     contents and warnings; create, edit and delete; full scans and targeted folder rescans; retry of failed
///     probes. Folders are validated with the transcoder's path rules (exist, readable, inside the allowed paths);
///     folders shared with another library are allowed and reported as warnings. Deleting a library never deletes
///     catalog items or user state: its files become unavailable and are purged after the grace period unless
///     another library still holds them. Answers <c>404 server_disabled</c> while the media server is off.
/// </summary>
// Listed in /openapi/v1.json explicitly: without [ApiController] (see MediaServerAdminAttribute)
// ApiExplorer would skip it.
[MediaServerAdmin]
[Route("api/media-server/libraries")]
[ApiExplorerSettings(IgnoreApi = false)]
public sealed class MediaLibrariesController : ControllerBase
{
    private const string NotFoundMessage = "Library not found.";

    private readonly MediaLibraryService      _libraries;
    private readonly LibraryScanService       _scans;
    private readonly MediaServerSettingsStore _settings;
    private readonly FileService              _files;

    /// <summary> Creates the controller. </summary>
    public MediaLibrariesController(
        MediaLibraryService      libraries,
        LibraryScanService       scans,
        MediaServerSettingsStore settings,
        FileService              files)
    {
        ArgumentNullException.ThrowIfNull(libraries);
        ArgumentNullException.ThrowIfNull(scans);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(files);
        _libraries = libraries;
        _scans     = scans;
        _settings  = settings;
        _files     = files;
    }

    /******************************************************************
     *  Read
     ******************************************************************/

    /// <summary> Every library with its scan state, contents and warnings: <c>{ items: [LibraryView], defaultScanIntervalMinutes }</c>. </summary>
    [HttpGet]
    public async Task<IActionResult> List()
    {
        var ct       = HttpContext.RequestAborted;
        var ids      = (await _libraries.ListAsync(ct)).Select(l => l.Id).ToList();
        var counts   = await _libraries.GetCountsAsync(ct);
        var statuses = new Dictionary<int, LibraryStatus>(ids.Count);
        foreach (var id in ids)
            if (await _libraries.GetStatusAsync(id, ct) is { } status) statuses[id] = status;
        var all   = await _libraries.ListAsync(ct);                // the rows after the live states, as in ViewAsync
        var items = new List<LibraryView>(all.Count);
        foreach (var info in all)
            if (statuses.TryGetValue(info.Id, out var status)) items.Add(BuildView(info, all, counts, status, await ProbeErrorsAsync(info.Id, counts, ct)));
        return Ok(new { items, defaultScanIntervalMinutes = _settings.Current.DefaultScanIntervalMinutes });
    }

    /// <summary> One library (<see cref="LibraryView"/>). </summary>
    /// <param name="id"> Library id. </param>
    [HttpGet("{id}")]
    public async Task<IActionResult> Get(int id)
    {
        var view = await ViewAsync(id, HttpContext.RequestAborted);
        return view == null ? MediaApiError.NotFound(NotFoundMessage) : Ok(view);
    }

    /// <summary> Live scan state of one library: <c>{ libraryId, scan, warnings, missingGuardTripped, error }</c>. </summary>
    /// <param name="id"> Library id. </param>
    [HttpGet("{id}/status")]
    public async Task<IActionResult> Status(int id)
    {
        var ct     = HttpContext.RequestAborted;
        var info   = await _libraries.GetAsync(id, ct);
        var status = info == null ? null : await _libraries.GetStatusAsync(id, ct);
        if (info == null || status == null) return MediaApiError.NotFound(NotFoundMessage);
        var warnings = LibraryAdminViews.Warnings(info.LastScanWarning, status);
        return Ok(new
        {
            libraryId           = id,
            scan                = LibraryAdminViews.ToScanView(status, _scans.IsFullScanQueued(id)),
            warnings,
            missingGuardTripped = LibraryAdminViews.IsMissingGuard(warnings),
            error               = status.CompletedAt != null ? status.LastError : info.LastScanError,
        });
    }

    /******************************************************************
     *  Create / update / delete
     ******************************************************************/

    /// <summary>
    ///     Creates a library and queues its first scan. <c>201 { library, warnings }</c>; invalid input →
    ///     <c>400 bad_request</c> listing every problem.
    /// </summary>
    /// <param name="request"> Name, kind, folders, scan interval. </param>
    [HttpPost]
    public async Task<IActionResult> Create([FromBody] LibraryRequest? request)
    {
        if (request == null) return MediaApiError.BadRequest("A library object is required.");
        var kindValid = LibraryAdminViews.TryParseKind(request.Kind, out var kind);

        var ct     = HttpContext.RequestAborted;
        var draft  = new LibraryDraft(request.Name ?? "", kind, request.Folders ?? [], request.ScanIntervalMinutes, request.TrickplayEnabled ?? false);
        if (!kindValid) return InvalidKind(draft);
        var result = await _libraries.CreateAsync(draft, ct);
        if (!result.Succeeded) return MediaApiError.BadRequest(string.Join(" ", result.Errors));

        var view = await ViewAsync(result.Library!.Id, ct);
        return Created($"/api/media-server/libraries/{result.Library.Id}", new { library = view, warnings = result.Warnings });
    }

    /// <summary>
    ///     Updates a library's name, folders, interval (its kind cannot change). A folder change queues a scan;
    ///     files under removed folders leave the library. <c>200 { library, warnings }</c>.
    /// </summary>
    /// <param name="id"> Library id. </param>
    /// <param name="request"> The new values; omitted interval/trickplay keep theirs. </param>
    [HttpPut("{id}")]
    public async Task<IActionResult> Update(int id, [FromBody] LibraryRequest? request)
    {
        if (request == null) return MediaApiError.BadRequest("A library object is required.");
        var ct      = HttpContext.RequestAborted;
        var current = await _libraries.GetAsync(id, ct);
        if (current == null) return MediaApiError.NotFound(NotFoundMessage);

        var kind = current.Kind;
        var kindValid = request.Kind == null || LibraryAdminViews.TryParseKind(request.Kind, out kind);

        var draft = new LibraryDraft(request.Name ?? current.Name, kindValid ? kind : current.Kind, request.Folders ?? current.Folders.ToList(),
                                     request.ScanIntervalMinutes ?? current.ScanIntervalMinutes,
                                     request.TrickplayEnabled ?? current.TrickplayEnabled);
        if (!kindValid) return InvalidKind(draft);
        var result = await _libraries.UpdateAsync(id, draft, ct);
        if (!result.Succeeded)
        {
            return result.Errors.Contains(NotFoundMessage)
                ? MediaApiError.NotFound(NotFoundMessage)
                : MediaApiError.BadRequest(string.Join(" ", result.Errors));
        }
        return Ok(new { library = await ViewAsync(id, ct), warnings = result.Warnings });
    }

    /// <summary> <c>400 bad_request</c> for an unknown kind that still names every other problem of the request. </summary>
    private IActionResult InvalidKind(LibraryDraft draft)
    {
        const string message = "Kind must be video or music.";
        var (_, errors) = _libraries.Validate(draft);
        errors.Remove(message);
        errors.Insert(0, message);
        return MediaApiError.BadRequest(string.Join(" ", errors));
    }

    /// <summary>
    ///     Deletes a library. Catalog items, watch progress and history are kept; files no other library holds
    ///     become unavailable and are purged after the grace period. <c>200 { id, deleted: true }</c>.
    /// </summary>
    /// <param name="id"> Library id. </param>
    [HttpDelete("{id}")]
    public async Task<IActionResult> Delete(int id)
    {
        if (!await _libraries.DeleteAsync(id, HttpContext.RequestAborted))
            return MediaApiError.NotFound(NotFoundMessage);
        return Ok(new { id, deleted = true });
    }

    /******************************************************************
     *  Scans
     ******************************************************************/

    /// <summary>
    ///     Queues a full scan, or with <c>folder</c> a targeted rescan of that folder. <c>ignoreMissingGuard</c>
    ///     applies changes the missing-file guard refused. <c>202 { libraryId, folder, ignoreMissingGuard }</c>.
    /// </summary>
    /// <param name="id"> Library id. </param>
    /// <param name="request"> Optional <c>{ folder, ignoreMissingGuard }</c>. </param>
    [HttpPost("{id}/scan")]
    public async Task<IActionResult> Scan(int id, [FromBody] LibraryScanRequest? request)
    {
        var info = await _libraries.GetAsync(id, HttpContext.RequestAborted);
        if (info == null) return MediaApiError.NotFound(NotFoundMessage);

        var ignoreGuard = request?.IgnoreMissingGuard ?? false;
        if (string.IsNullOrWhiteSpace(request?.Folder))
        {
            _scans.RequestScan(id, ignoreGuard);
            return Accepted(new { libraryId = id, folder = (string?)null, ignoreMissingGuard = ignoreGuard });
        }

        var (folder, error) = NormalizeFolder(request.Folder, info.Folders);
        if (error != null) return MediaApiError.BadRequest(error);
        _scans.RequestFolderRescan(id, folder!, TimeSpan.Zero, ignoreGuard);
        return Accepted(new { libraryId = id, folder, ignoreMissingGuard = ignoreGuard });
    }

    /// <summary> Retries every failed probe of the library now: <c>200 { libraryId, files }</c>. </summary>
    /// <param name="id"> Library id. </param>
    [HttpPost("{id}/retry-probes")]
    public async Task<IActionResult> RetryProbes(int id)
    {
        var ct = HttpContext.RequestAborted;
        if (await _libraries.GetAsync(id, ct) == null) return MediaApiError.NotFound(NotFoundMessage);
        return Ok(new { libraryId = id, files = await _scans.RetryFailedProbesAsync(id, ct) });
    }

    /******************************************************************
     *  Helpers
     ******************************************************************/

    /// <summary>
    ///     One library's view, read in this order (so a scan finishing in between is never half seen): the contents, then the live scan state, then
    ///     the library row. A full scan writes the row (<c>LastScanCompletedAt</c>) before its state turns idle, so a view whose
    ///     state is idle after a scan always carries that scan's row; read the other way round, a scan finishing between the
    ///     two reads showed an idle library that was never scanned.
    /// </summary>
    private async Task<LibraryView?> ViewAsync(int id, CancellationToken cancellationToken)
    {
        var counts = await _libraries.GetCountsAsync(cancellationToken);
        var status = await _libraries.GetStatusAsync(id, cancellationToken);
        if (status == null) return null;                           // no such library (or deleted meanwhile)
        var all  = await _libraries.ListAsync(cancellationToken);
        var info = all.FirstOrDefault(l => l.Id == id);
        return info == null ? null : BuildView(info, all, counts, status, await ProbeErrorsAsync(id, counts, cancellationToken));
    }

    /// <summary> The latest probe errors of a library that has some (the view lists five). </summary>
    private async Task<IReadOnlyList<LibraryProbeError>> ProbeErrorsAsync(int id, IReadOnlyDictionary<int, LibraryCounts> counts, CancellationToken cancellationToken)
        => counts.TryGetValue(id, out var mine) && mine is { ProbeErrors: > 0 } ? await _libraries.GetProbeErrorsAsync(id, 5, cancellationToken) : [];

    private LibraryView BuildView(LibraryInfo info, IReadOnlyList<LibraryInfo> all, IReadOnlyDictionary<int, LibraryCounts> counts, LibraryStatus status,
                                  IReadOnlyList<LibraryProbeError> probeErrors)
    {
        counts.TryGetValue(info.Id, out var mine);
        var overlaps = MediaLibraryService.OverlapWarnings(all.Where(l => l.Id != info.Id).Select(l => (l.Name, l.Folders)), info.Folders);
        return LibraryAdminViews.ToView(info, status, mine, _scans.IsFullScanQueued(info.Id), overlaps, probeErrors, _scans.GuardRetryDelay);
    }

    /// <summary> A targeted-rescan folder: absolute, allowed, inside one of the library's folders (it may no longer exist). </summary>
    private (string? Folder, string? Error) NormalizeFolder(string raw, IReadOnlyList<string> roots)
    {
        var value = raw.Trim();
        if (value.Length > 1024 || value.Any(char.IsControl) || !Path.IsPathFullyQualified(value))
            return (null, "The folder must be an absolute path.");
        string full;
        try { full = Path.GetFullPath(value); }
        catch (Exception) { return (null, "The folder is not a valid path."); }
        if (full.Length > Path.GetPathRoot(full)!.Length) full = full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (!_files.IsPathAllowed(full))
            return (null, "The folder is outside the folders this server may read.");
        if (LibraryFolders.RootOf(roots, full) == null)
            return (null, "The folder is not inside this library's folders.");
        return (full, null);
    }
}

/// <summary> The <c>/media-server/libraries</c> page (data from <see cref="MediaLibrariesController"/>). </summary>
[MediaServerAdmin]
public sealed class MediaLibrariesPageController : Controller
{
    /// <summary> The Libraries page. </summary>
    [HttpGet("/media-server/libraries")]
    public IActionResult Index() => View("~/Views/MediaServer/Libraries.cshtml");
}
