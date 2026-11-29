using Microsoft.AspNetCore.Mvc;
using Snacks.Data;
using Snacks.Models;
using Snacks.Models.Requests;
using Snacks.Services;

namespace Snacks.Controllers;

/// <summary>
///     Directory/file browsing and queue-addition endpoints backing the library modal.
/// </summary>
[Route("api/library")]
[ApiController]
public sealed class LibraryController : ControllerBase
{
    private readonly FileService               _fileService;
    private readonly TranscodingService        _transcodingService;
    private readonly AutoScanService           _autoScanService;
    private readonly LibraryAnalysisJobService _analysisJobs;
    private readonly MediaFileRepository       _mediaFileRepo;
    private readonly FileHealthService         _fileHealth;
    private readonly IMediaFileEvents          _mediaFileEvents;
    private readonly IPlaybackLeaseRegistry    _playbackLeases;

    public LibraryController(
        FileService fileService,
        TranscodingService transcodingService,
        AutoScanService autoScanService,
        LibraryAnalysisJobService analysisJobs,
        MediaFileRepository mediaFileRepo,
        FileHealthService fileHealth,
        IMediaFileEvents? mediaFileEvents = null,
        IPlaybackLeaseRegistry? playbackLeases = null)
    {
        ArgumentNullException.ThrowIfNull(fileService);
        ArgumentNullException.ThrowIfNull(transcodingService);
        ArgumentNullException.ThrowIfNull(autoScanService);
        ArgumentNullException.ThrowIfNull(analysisJobs);
        ArgumentNullException.ThrowIfNull(mediaFileRepo);
        ArgumentNullException.ThrowIfNull(fileHealth);
        _fileService        = fileService;
        _transcodingService = transcodingService;
        _autoScanService    = autoScanService;
        _analysisJobs       = analysisJobs;
        _mediaFileRepo      = mediaFileRepo;
        _fileHealth         = fileHealth;
        _mediaFileEvents    = mediaFileEvents ?? new NullMediaFileEvents();
        _playbackLeases     = playbackLeases ?? new NullPlaybackLeaseRegistry();
    }

    /******************************************************************
     *  Directory Browsing
     ******************************************************************/

    /// <summary>
    ///     Returns the top-level library directories available for browsing. In desktop mode
    ///     all ready drives are returned; in container mode only subdirectories of the
    ///     configured uploads root are returned.
    /// </summary>
    [HttpGet("directories")]
    public IActionResult GetAvailableDirectories()
    {
        try
        {
            if (_fileService.AllowAllPaths())
            {
                var directories = DriveInfo.GetDrives()
                    .Where(d => d.IsReady && d.DriveType is DriveType.Fixed or DriveType.Removable or DriveType.Network)
                    .Select(d => new
                    {
                        path       = d.RootDirectory.FullName,
                        name       = d.RootDirectory.FullName,
                        videoCount = 0
                    })
                    .OrderBy(d => d.name)
                    .ToList<object>();
                return new JsonResult(new { directories, rootPath = "" });
            }

            var inputDir     = _fileService.GetUploadsDirectory();
            var directories2 = new List<object>();

            if (Directory.Exists(inputDir))
            {
                var topLevelDirs = Directory.GetDirectories(inputDir)
                    .Select(dir => new
                    {
                        path       = dir,
                        name       = Path.GetFileName(dir),
                        videoCount = 0
                    })
                    .OrderBy(d => d.name)
                    .ToList();
                directories2.AddRange(topLevelDirs);
            }

            return new JsonResult(new { directories = directories2, rootPath = inputDir });
        }
        catch (Exception ex)
        {
            Log.Warning($"Error getting directories: {ex}");
            return BadRequest(ex.Message);
        }
    }

    /// <summary>
    ///     Returns the immediate subdirectories of the given path, along with the parent path
    ///     for up-navigation (clamped to the library root in container mode).
    /// </summary>
    /// <param name="directoryPath"> The directory to list subdirectories for. </param>
    [HttpGet("subdirectories")]
    public IActionResult GetSubdirectories([FromQuery] string directoryPath)
    {
        try
        {
            if (!Directory.Exists(directoryPath)) return BadRequest("Directory does not exist");
            if (!_fileService.IsPathAllowed(directoryPath))
                return BadRequest("Directory is not within allowed library path");

            var dirs = Directory.GetDirectories(directoryPath)
                .Select(d => new { path = d, name = Path.GetFileName(d) })
                .OrderBy(d => d.name)
                .ToArray();

            string? parentPath = _fileService.GetParentPathForBrowsing(directoryPath);
            return new JsonResult(new { directories = dirs, parentPath });
        }
        catch (UnauthorizedAccessException)
        {
            return new JsonResult(new { directories = Array.Empty<object>(), parentPath = (string?)null });
        }
        catch (Exception ex)
        {
            return BadRequest(ex.Message);
        }
    }

    /// <summary>
    ///     Returns all media files (video + music) found under the given directory,
    ///     optionally recursing into subdirectories. Each entry carries a <c>kind</c>
    ///     field (<c>"Video"</c> or <c>"Music"</c>) so the browser can show distinct
    ///     icons and counts.
    /// </summary>
    /// <param name="directoryPath"> The root directory to search. </param>
    /// <param name="recursive"> Whether to recurse into subdirectories. Defaults to <see langword="true"/>. </param>
    /// <param name="skip"> Entries to skip (lazy paging). </param>
    /// <param name="limit"> Maximum entries to return; clamped to 5000. </param>
    [HttpGet("files")]
    public IActionResult GetDirectoryFiles(
        [FromQuery] string directoryPath,
        [FromQuery] bool recursive = true,
        [FromQuery] int skip = 0,
        [FromQuery] int limit = 1000)
    {
        try
        {
            if (!Directory.Exists(directoryPath)) return BadRequest("Directory does not exist");
            if (!_fileService.IsPathAllowed(directoryPath))
                return BadRequest("Directory is not within allowed library path");

            limit = Math.Clamp(limit, 1, 5000);

            var allDirs = new List<string> { directoryPath };
            if (recursive)
                allDirs.AddRange(Directory.GetDirectories(directoryPath, "*", SearchOption.AllDirectories));

            var relativeRoot = _fileService.AllowAllPaths() ? directoryPath : _fileService.GetUploadsDirectory();

            // Enumerate + sort PATHS only (cheap even at 500k entries), then stat
            // just the requested page — per-file FileInfo against NAS storage is
            // the expensive part, and an unpaged flat folder of tens of thousands
            // of files used to stat every one of them in a single response.
            var entries = _fileService.GetAllMediaFiles(allDirs)
                .Select(t => new { t.Path, t.Kind, Rel = Path.GetRelativePath(relativeRoot, t.Path) })
                .OrderBy(e => e.Rel, StringComparer.OrdinalIgnoreCase)
                .ToList();

            int total      = entries.Count;
            int videoTotal = entries.Count(e => e.Kind != MediaKind.Music);

            var page = entries.Skip(skip).Take(limit)
                .Select(e =>
                {
                    // Skip entries deleted between enumeration and projection
                    // instead of failing the whole listing.
                    var fi = new FileInfo(e.Path);
                    if (!fi.Exists) return null;
                    return new
                    {
                        path         = e.Path,
                        name         = fi.Name,
                        size         = fi.Length,
                        modified     = fi.LastWriteTime,
                        relativePath = e.Rel,
                        kind         = e.Kind.ToString(),
                    };
                })
                .Where(f => f != null)
                .ToArray();

            return new JsonResult(new
            {
                files      = page,
                total,
                videoTotal,
                musicTotal = total - videoTotal,
                truncated  = skip + page.Length < total,
            });
        }
        catch (Exception ex)
        {
            Log.Warning($"Get directory files error: {ex}");
            return BadRequest(ex.Message);
        }
    }

    /******************************************************************
     *  Queue Addition
     ******************************************************************/

    /// <summary>
    ///     How the queue and analyze endpoints read <c>options</c>; shown in their OpenAPI descriptions.
    ///     See <see cref="RequestEncoderOptions"/>.
    /// </summary>
    private const string RequestOptionsNote =
        "options is optional; when omitted, the server's saved settings are used (what GET /api/settings returns), "
        + "and null or {} mean the same. That includes where the output goes: outputDirectory, encodeDirectory and "
        + "deleteOriginalFile come from the saved settings. Supplied options are used as given; members they leave out "
        + "take their defaults. Folder overrides apply either way. Legacy audio fields (twoChannelAudio, audioCodec, "
        + "audioBitrateKbps) are translated into audioOutputs when audioOutputs is absent; twoChannelAudio: true with "
        + "audioCodec copy means stereo AAC. When audioOutputs is present, even [], it wins and the legacy fields are ignored.";

    /// <summary>
    ///     Enqueues all video files in the given directory (optionally recursive). <c>options</c>
    ///     is optional; when omitted, the server's saved settings are used.
    /// </summary>
    /// <param name="request"> Directory path, optional encoder options, and recursion flag. </param>
    [HttpPost("process-directory")]
    [RequestEncoderOptions]
    [EndpointDescription("Queues the allowed media under a directory as explicit jobs. " + RequestOptionsNote
        + " With tagHevcAsHvc1 on and an MP4 format, HEVC files tagged hev1 are queued for a retag-only remux to hvc1 "
        + "(video copied, never re-encoded); this is how an existing library gets retagged, since the tag is read only when a file is probed.")]
    public async Task<IActionResult> ProcessDirectory([FromBody] ProcessDirectoryRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrEmpty(request.DirectoryPath)) return BadRequest("Directory path is required");
        if (!Directory.Exists(request.DirectoryPath)) return BadRequest($"Directory does not exist: {request.DirectoryPath}");
        if (!_fileService.IsPathAllowed(request.DirectoryPath))
            return BadRequest("Directory is not within allowed library path");

        // Manual "Process Directory" is an explicit user action: force past DB status
        // checks and treat every file as a Hybrid mux pass, so already-at-target files
        // get remuxed (audio/subs re-applied, container normalized) instead of skipped.
        var result = await _transcodingService.AddDirectoryAsync(
            request.DirectoryPath, ResolveRequestOptions(request.Options), request.Recursive, force: true, forceMux: true);
        return new JsonResult(new { success = true, message = result });
    }

    /// <summary> The options a queue or analyze request runs with: the caller's, or the saved settings when it sent none. </summary>
    /// <param name="bound"> The request's bound <c>options</c> member. </param>
    private EncoderOptions ResolveRequestOptions(EncoderOptions? bound)
        => RequestEncoderOptions.Resolve(bound, RequestEncoderOptions.RawOptions(ControllerContext.HttpContext),
                                         () => SettingsController.LoadSavedOptions(_fileService));

    /// <summary>
    ///     Starts a dry-run preview as a background job: per-file Queue/Mux/Skip predictions
    ///     for a directory under the supplied options, without writing to the DB or queueing
    ///     any work. Returns a job ID immediately — whole-library analyses used to run inside
    ///     this request and time out on large libraries. The UI polls
    ///     <c>analyze-status</c> and fetches <c>analyze-results</c> when the job completes.
    /// </summary>
    /// <param name="request"> Directory path, optional encoder options (saved settings when omitted), and recursion flag. </param>
    [HttpPost("analyze-directory")]
    [RequestEncoderOptions]
    [EndpointDescription("Starts a dry-run analysis of a directory; returns {success, jobId}. " + RequestOptionsNote)]
    public IActionResult AnalyzeDirectory([FromBody] ProcessDirectoryRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrEmpty(request.DirectoryPath)) return BadRequest("Directory path is required");
        if (!Directory.Exists(request.DirectoryPath)) return BadRequest($"Directory does not exist: {request.DirectoryPath}");
        if (!_fileService.IsPathAllowed(request.DirectoryPath))
            return BadRequest("Directory is not within allowed library path");

        try
        {
            var job = _analysisJobs.Start(request.DirectoryPath, ResolveRequestOptions(request.Options), request.Recursive);
            return new JsonResult(new { success = true, jobId = job.Id });
        }
        catch (InvalidOperationException ex)
        {
            return Conflict(ex.Message);
        }
    }

    /// <summary> Progress of a running (or finished) analysis job. </summary>
    /// <param name="jobId"> Job ID returned by <c>analyze-directory</c>. </param>
    [HttpGet("analyze-status/{jobId}")]
    public IActionResult AnalyzeStatus(string jobId)
    {
        var job = _analysisJobs.Get(jobId);
        if (job == null) return NotFound("Unknown or expired analysis job");
        return new JsonResult(new
        {
            state     = job.State,
            processed = job.Processed,
            total     = job.Total,
            error     = job.Error,
        });
    }

    /// <summary>
    ///     Result set of a completed analysis job. 409 while the job is still running.
    ///     For very large runs (&gt;20k files) <c>results</c> is a preview subset,
    ///     <c>truncated</c> is true, and <c>summary</c> carries the authoritative
    ///     per-decision totals.
    /// </summary>
    /// <param name="jobId"> Job ID returned by <c>analyze-directory</c>. </param>
    [HttpGet("analyze-results/{jobId}")]
    public IActionResult AnalyzeResults(string jobId)
    {
        var job = _analysisJobs.Get(jobId);
        if (job == null) return NotFound("Unknown or expired analysis job");
        if (job.State == LibraryAnalysisJobService.JobState.Running)
            return Conflict("Analysis still running");
        return new JsonResult(new
        {
            state        = job.State,
            error        = job.Error,
            results      = job.Results,
            truncated    = job.Truncated,
            totalResults = job.TotalResults,
            summary      = job.Summary,
        });
    }

    /// <summary> Cancels a running analysis job. No-op (success: false) when already finished. </summary>
    /// <param name="jobId"> Job ID returned by <c>analyze-directory</c>. </param>
    [HttpPost("analyze-cancel/{jobId}")]
    public IActionResult AnalyzeCancel(string jobId)
        => new JsonResult(new { success = _analysisJobs.Cancel(jobId) });

    /// <summary>
    ///     Enqueues a single video file. <c>options</c> is optional; when omitted, the server's
    ///     saved settings are used, including the output location.
    /// </summary>
    /// <param name="request"> File path and optional encoder options. </param>
    [HttpPost("process-file")]
    [RequestEncoderOptions]
    [EndpointDescription("Queues one file as an explicit job. " + RequestOptionsNote)]
    public async Task<IActionResult> ProcessFile([FromBody] ProcessFileRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrEmpty(request.FilePath)) return BadRequest("File path is required");
        if (!System.IO.File.Exists(request.FilePath)) return BadRequest($"File does not exist: {request.FilePath}");
        if (!_fileService.IsFilePathAllowed(request.FilePath))
            return BadRequest("File is not within allowed library path");

        // Apply per-folder overrides (same path the auto-scanner uses) so a manually queued
        // file under a folder with a Codec / language / target override actually honors that
        // override. Without this, the file is queued under the global options and the local
        // dispatcher's override application can't help — the request.Options it'd see is
        // already the globals.
        // Manual "Process Item" is an explicit user action: force past DB status checks
        // and treat it as a Hybrid mux pass so an at-target file gets remuxed (audio/subs
        // re-applied, container normalized) instead of being skipped.
        var workItemId = await _transcodingService.AddFileAsync(request.FilePath, ResolveRequestOptions(request.Options), force: true, forceMux: true);
        return new JsonResult(new { success = true, workItemId });
    }

    /******************************************************************
     *  Library Health
     ******************************************************************/

    /// <summary>
    ///     Library health report: scanned files with file-level problems — no audio
    ///     track, no decodable video, zero duration, a failed encode, or a failed
    ///     deep verification. Category counts are whole-library SQL COUNTs (never
    ///     derived from the returned page), and the item list is server-paginated
    ///     with optional category + search narrowing — honest at 500k rows.
    /// </summary>
    /// <param name="filter"> Optional category: no-audio | no-video | no-duration | failed | verify-failed. </param>
    /// <param name="q"> Optional name/path substring filter. </param>
    [HttpGet("health")]
    public async Task<IActionResult> GetHealthReport(
        [FromQuery] string? filter = null,
        [FromQuery] string? q = null,
        [FromQuery] int skip = 0,
        [FromQuery] int limit = 100)
    {
        limit = Math.Clamp(limit, 1, 500);
        var summaryTask = _mediaFileRepo.GetHealthSummaryAsync();
        var verifyTask  = _mediaFileRepo.GetVerificationStatsAsync();
        var (rows, total) = await _mediaFileRepo.GetHealthPageAsync(filter, q, skip, limit);
        var (noAudio, noVideo, noDuration, failed, verifyFailed, allIssues) = await summaryTask;
        var (verifiedCount, _, totalScanned) = await verifyTask;

        var items = rows.Select(f =>
        {
            var issues = new List<string>();
            if (f.Kind == MediaKind.Video && f.AudioStreams == "[]")                           issues.Add("no-audio");
            if (f.Kind == MediaKind.Video && f.Codec != "" && (f.Width <= 0 || f.Height <= 0)) issues.Add("no-video");
            if (f.Codec != "" && f.Duration <= 0)                                              issues.Add("no-duration");
            if (f.Status == MediaFileStatus.Failed)                                            issues.Add("failed");
            if (f.LastVerifyResult is { } vr && vr != "ok")                                    issues.Add("verify-failed");
            return new
            {
                filePath       = f.FilePath,
                fileName       = f.FileName,
                directory      = f.Directory,
                sizeBytes      = f.FileSize,
                codec          = f.Codec,
                width          = f.Width,
                height         = f.Height,
                duration       = f.Duration,
                kind           = f.Kind.ToString(),
                status         = f.Status.ToString(),
                failureReason  = f.FailureReason,
                lastScannedAt  = f.LastScannedAt,
                lastVerifiedAt = f.LastVerifiedAt,
                verifyResult   = f.LastVerifyResult,
                issues,
            };
        }).ToList();

        return new JsonResult(new
        {
            items,
            total,
            summary = new
            {
                noAudio,
                noVideo,
                noDuration,
                failed,
                verifyFailed,
                total = allIssues,
                verifiedCount,
                totalScanned,
            },
        });
    }

    /// <summary>
    ///     Aggregate library composition (codec / resolution / status distributions
    ///     plus totals) for the insights panel on the Library Health page.
    /// </summary>
    [HttpGet("insights")]
    public async Task<IActionResult> GetInsights()
        => new JsonResult(await _mediaFileRepo.GetLibraryInsightsAsync());

    /// <summary>
    ///     Deep verification of a single file: ffmpeg decode samples at the start,
    ///     middle, and end. Returns <c>{ ok, issues }</c> where issues are the
    ///     decoder error lines. Bounded (~30s of decoding) — not a full-file pass.
    /// </summary>
    /// <param name="request"> The file to verify. </param>
    [HttpPost("health/verify")]
    public async Task<IActionResult> VerifyFile([FromBody] ProcessFileRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrEmpty(request.FilePath)) return BadRequest("File path is required");
        if (!_fileService.IsFilePathAllowed(request.FilePath))
            return BadRequest("File is not within allowed library path");

        var result = await _fileHealth.VerifyAsync(request.FilePath, HttpContext.RequestAborted);

        // Persist the fresh outcome (same format the rolling verifier stores) so a manual
        // re-verify actually updates the health list: a pass clears the file from the failed
        // queue, a fail refreshes its summary. Without this the button showed a result but
        // never wrote it back, so files that now decode cleanly stayed stuck as "failed".
        var summary = result.Ok ? "ok" : string.Join(" | ", result.Issues.Take(5));
        if (summary.Length > 2000) summary = summary[..2000];
        await _mediaFileRepo.SetVerifyResultAsync(request.FilePath, summary);

        return new JsonResult(new { ok = result.Ok, issues = result.Issues });
    }

    /// <summary>
    ///     Deletes a single flagged file from disk and removes its database row. Lets users
    ///     clean broken/unwanted files straight off the Library Health page. The DB row is
    ///     dropped only after the file is confirmed gone, so a re-download is re-discovered as
    ///     a fresh file on the next scan (and a failed delete leaves the row + flag intact).
    /// </summary>
    /// <param name="request"> The file to delete. </param>
    [HttpPost("health/delete")]
    public async Task<IActionResult> DeleteFlaggedFile([FromBody] ProcessFileRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrEmpty(request.FilePath)) return BadRequest("File path is required");
        if (!_fileService.IsFilePathAllowed(request.FilePath))
            return BadRequest("File is not within allowed library path");
        // Only files the health page lists — this endpoint must not double as "delete any media file".
        if (!await _mediaFileRepo.IsHealthFlaggedAsync(request.FilePath))
            return BadRequest("File is not flagged in Library Health");

        return await TryDeleteFlaggedAsync(request.FilePath)
            ? new JsonResult(new { success = true })
            : StatusCode(500, new { success = false, error = "Could not delete the file (it may be in use or permission was denied)." });
    }

    /// <summary>
    ///     Deletes every flagged file matching the given health category + search — the whole
    ///     set the health table is showing, across all pages — from disk, and removes their DB
    ///     rows. Capped per request so a runaway library can't hang the call; the response
    ///     reports how many were deleted, how many failed, and whether the cap was hit.
    /// </summary>
    /// <param name="request"> The active health category + search to act on. </param>
    [HttpPost("health/delete-all")]
    public async Task<IActionResult> DeleteAllFlagged([FromBody] HealthDeleteAllRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        const int cap = 5000;
        var paths  = await _mediaFileRepo.GetHealthPathsAsync(request.Filter, request.Q, cap + 1);
        bool capped = paths.Count > cap;
        if (capped) paths = paths.Take(cap).ToList();

        int deleted = 0, failed = 0;
        foreach (var path in paths)
        {
            if (await TryDeleteFlaggedAsync(path)) deleted++;
            else failed++;
        }

        return new JsonResult(new { success = true, deleted, failed, capped });
    }

    /// <summary>
    ///     Clears the deep-verification flag on every file matching the given health category +
    ///     search, dropping them off the failed-verification list without deleting anything.
    ///     Their verify timestamp is nulled too, so rolling verification re-checks them first
    ///     (front of the rotation) and any genuinely broken file re-surfaces. This is the safe
    ///     "these flags are stale/false — re-adjudicate them" cleanup, as opposed to delete-all.
    /// </summary>
    /// <param name="request"> The active health category + search to act on. </param>
    [HttpPost("health/reset-verify")]
    public async Task<IActionResult> ResetVerifyFlagged([FromBody] HealthDeleteAllRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var reset = await _mediaFileRepo.ResetVerifyForHealthAsync(request.Filter, request.Q);
        return new JsonResult(new { success = true, reset });
    }

    /// <summary>
    ///     Clears the failed-verification flag on a single file (no deletion) — the per-row
    ///     "reset" action on the health page. DB-only (it just nulls the stored verify state),
    ///     so unlike delete it needs no on-disk path check.
    /// </summary>
    /// <param name="request"> The file to reset. </param>
    [HttpPost("health/reset-verify-file")]
    public async Task<IActionResult> ResetVerifyFile([FromBody] ProcessFileRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrEmpty(request.FilePath)) return BadRequest("File path is required");
        var reset = await _mediaFileRepo.ResetVerifyForPathAsync(request.FilePath);
        return new JsonResult(new { success = reset });
    }

    /// <summary>
    ///     Deletes one file from disk and drops its DB row, but only if the path is inside the
    ///     allowed library root and the file is actually gone afterwards. Returns
    ///     <see langword="false"/> (without touching the DB) when the path is disallowed or the
    ///     delete didn't take, so the row — and its health flag — survive a failed attempt.
    /// </summary>
    private async Task<bool> TryDeleteFlaggedAsync(string filePath)
    {
        if (string.IsNullOrEmpty(filePath) || !_fileService.IsFilePathAllowed(filePath))
            return false;
        try
        {
            // A playback reading the file defers the delete (bounded, then it proceeds and the player's session
            // ends). A file nobody plays never waits.
            if (_playbackLeases.IsLeased(filePath))
            {
                try { await _playbackLeases.WaitForReleaseAsync(filePath, PlaybackLeaseWait.Ceiling); }
                catch (Exception ex) { Log.Warning(ex, "The playback lease registry failed; deleting without waiting"); }
            }
            await _fileService.FileDeleteAsync(filePath);
            if (System.IO.File.Exists(filePath)) return false;   // delete didn't take — keep the row
            // Tell an optional consumer (the media server's library index) the file is gone.
            // Guarded: a faulty consumer must never turn a successful delete into a failure.
            try { _mediaFileEvents.FileDeleted(filePath); }
            catch (Exception ex) { Log.Warning(ex, "A media file event consumer threw; the event was dropped"); }
            await _mediaFileRepo.RemoveByPathAsync(Path.GetFullPath(filePath));
            return true;
        }
        catch
        {
            return false;
        }
    }
}
