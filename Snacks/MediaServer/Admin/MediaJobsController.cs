using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Snacks.MediaServer.Data;
using Snacks.MediaServer.Playback.Extras;

namespace Snacks.MediaServer.Admin;

/// <summary>
///     The background media jobs for the control panel's "Background jobs" page (<c>/api/media-server/jobs</c>):
///     trickplay thumbnails, motion previews and resume frames — what runs, what waits (per kind and priority), disk per kind
///     against its cap, counters since the media server started and recent failures, plus pause/resume. Answers
///     <c>404 server_disabled</c> while the media server is off.
///     <para>
///         Pause/resume saves the lasting <c>MediaJobsPaused</c> setting and applies it at once. Pausing stops at the next step
///         boundary of a running job (one sheet, one encode); thumbnails for a title someone is playing are still made, so the
///         player's seek previews keep working. When <c>SNACKS_MEDIA_MediaJobsPaused</c> pins the setting, the switch applies
///         until the media server restarts and the response says <c>pausedPinned</c>.
///     </para>
///     <para>
///         <c>POST …/retry-failed</c> queues every failed asset again (attempts reset). Like every unsafe module
///         route these POSTs need <c>X-Requested-With: XMLHttpRequest</c>, a JSON body or the API key (cross-site guard).
///     </para>
/// </summary>
// Listed in /openapi/v1.json explicitly: without [ApiController] (see MediaServerAdminAttribute) ApiExplorer would skip it.
[MediaServerAdmin]
[Route("api/media-server/jobs")]
[ApiExplorerSettings(IgnoreApi = false)]
public sealed class MediaJobsController : ControllerBase
{
    /// <summary> Failures and running jobs whose titles one response looks up at most. </summary>
    private const int TitleLookups = 64;

    private readonly MediaJobService _jobs;
    private readonly MediaServerSettingsStore _settings;
    private readonly IDbContextFactory<MediaServerDbContext> _contexts;

    /// <summary> Creates the controller. </summary>
    /// <param name="jobs"> The background media-job service. </param>
    /// <param name="settings"> Settings (caps, the pause switch). </param>
    /// <param name="contexts"> mediaserver.db (titles of running and failed jobs, libraries). </param>
    public MediaJobsController(MediaJobService jobs, MediaServerSettingsStore settings, IDbContextFactory<MediaServerDbContext> contexts)
    {
        ArgumentNullException.ThrowIfNull(jobs);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(contexts);
        _jobs     = jobs;
        _settings = settings;
        _contexts = contexts;
    }

    /// <summary>
    ///     <c>{running, paused, pausedSetting, pausedPinned, yieldingToPlayback, concurrency, active, queued, queuedTotal, disk,
    ///     completed, failed, preempted, deferred, failedAssets, evicted, recentFailures, lastMaintenanceAt, settings, libraries}</c> — the job service's
    ///     snapshot with each running job's and failure's title, the extras settings and which video libraries make thumbnails
    ///     for every title.
    /// </summary>
    [HttpGet]
    public async Task<IActionResult> Get() => Ok(await ViewAsync(HttpContext.RequestAborted));

    /// <summary> Pauses background extras (saves <c>MediaJobsPaused = true</c>); <c>200</c> with the same view as GET. </summary>
    [HttpPost("pause")]
    public Task<IActionResult> Pause() => SetPausedAsync(true);

    /// <summary> Resumes background extras (saves <c>MediaJobsPaused = false</c>); <c>200</c> with the same view as GET. </summary>
    [HttpPost("resume")]
    public Task<IActionResult> Resume() => SetPausedAsync(false);

    /// <summary>
    ///     Queues every failed thumbnail set, preview and resume frame again with its attempts reset (a version that
    ///     changed meanwhile is dropped when its turn comes); <c>200</c> with the same view as GET plus <c>retried</c>.
    /// </summary>
    [HttpPost("retry-failed")]
    public async Task<IActionResult> RetryFailed()
    {
        var retried = await _jobs.RetryFailedAsync(HttpContext.RequestAborted);
        return Ok(new { retried, jobs = await ViewAsync(HttpContext.RequestAborted) });
    }

    private async Task<IActionResult> SetPausedAsync(bool paused)
    {
        var current = _settings.Current;
        if (current.MediaJobsPaused != paused && !Pinned)
        {
            var next = current.Clone();
            next.MediaJobsPaused = paused;
            try
            {
                _settings.Save(next);
            }
            catch (ArgumentException ex)
            {
                // The stored settings no longer validate (an edited file): say so instead of saving half of them.
                return MediaApiError.BadRequest(ex.Message);
            }
        }
        if (paused) _jobs.Pause();
        else _jobs.Resume();
        return Ok(await ViewAsync(HttpContext.RequestAborted));
    }

    private bool Pinned => _settings.EnvLockedPaths.Contains("mediaJobsPaused", StringComparer.OrdinalIgnoreCase);

    /// <summary> The response of every action. </summary>
    private async Task<object> ViewAsync(CancellationToken cancellationToken)
    {
        var snapshot = await _jobs.SnapshotAsync(cancellationToken);
        var settings = _settings.Current;
        await using var db = await _contexts.CreateDbContextAsync(cancellationToken);
        var fileIds = snapshot.Active.Select(a => a.LibraryFileId).Concat(snapshot.RecentFailures.Select(f => f.LibraryFileId))
                              .Distinct().Take(TitleLookups).ToArray();
        var titles = await TitlesAsync(db, fileIds, cancellationToken);
        var libraries = await db.Libraries.AsNoTracking().Where(l => l.Kind == LibraryKind.Video).OrderBy(l => l.Name)
                                .Select(l => new { l.Id, l.Name, l.TrickplayEnabled }).ToListAsync(cancellationToken);
        return new
        {
            running            = snapshot.Running,
            paused             = snapshot.Paused,
            pausedSetting      = settings.MediaJobsPaused,
            pausedPinned       = Pinned,
            yieldingToPlayback = snapshot.YieldingToPlayback,
            concurrency        = Math.Clamp(settings.MediaJobConcurrency, 1, 4),
            active = snapshot.Active.Select(a => new
            {
                a.AssetId, a.Kind, a.Priority, a.LibraryFileId, a.FileName, title = titles.GetValueOrDefault(a.LibraryFileId),
                a.Progress, a.Units, startedAt = Utc(a.StartedAt), a.Waiting,
            }),
            queued      = snapshot.Queued,
            queuedTotal = snapshot.Queued.Values.Sum(byPriority => byPriority.Values.Sum()),
            disk        = snapshot.Disk,
            completed   = snapshot.Completed,
            failed      = snapshot.Failed,
            preempted   = snapshot.Preempted,
            deferred    = snapshot.Deferred,
            failedAssets = snapshot.FailedAssets,
            evicted     = snapshot.Evicted,
            recentFailures = snapshot.RecentFailures.Select(f => new
            {
                f.AssetId, f.Kind, f.LibraryFileId, title = titles.GetValueOrDefault(f.LibraryFileId), f.Error, at = Utc(f.At),
            }),
            lastMaintenanceAt = snapshot.LastMaintenanceAt is { } at ? Utc(at) : (DateTime?)null,
            settings = new
            {
                settings.TrickplayCacheMaxGb, settings.PreviewsEnabled, settings.PreviewsBackfill, settings.PreviewCacheMaxGb,
                settings.MediaJobConcurrency, settings.MediaJobsPaused,
            },
            libraries,
        };
    }

    /// <summary>
    ///     The title each file stands for (an episode as "Show · S1 E2 · Episode"), one statement; files no title links are
    ///     left out.
    /// </summary>
    private static async Task<IReadOnlyDictionary<int, string>> TitlesAsync(MediaServerDbContext db, int[] fileIds, CancellationToken cancellationToken)
    {
        if (fileIds.Length == 0) return new Dictionary<int, string>();
        var rows = await (from link in db.CatalogItemFiles.AsNoTracking()
                          where fileIds.Contains(link.LibraryFileId)
                          join item in db.CatalogItems.AsNoTracking() on link.CatalogItemId equals item.Id
                          join show in db.CatalogItems.AsNoTracking() on item.GrandparentId equals show.Id into shows
                          from show in shows.DefaultIfEmpty()
                          orderby link.LibraryFileId, item.Id
                          select new { link.LibraryFileId, item.Type, item.Title, item.ParentIndex, item.Index, Show = show == null ? null : show.Title })
                         .ToListAsync(cancellationToken);
        return rows.GroupBy(r => r.LibraryFileId).ToDictionary(g => g.Key, g =>
        {
            var r = g.First();
            return r.Type == CatalogItemType.Episode && r.Show != null
                ? $"{r.Show} · S{r.ParentIndex ?? 0} E{r.Index ?? 0} · {r.Title}"
                : r.Title;
        });
    }

    private static DateTime Utc(DateTime value) => value.Kind == DateTimeKind.Utc ? value : DateTime.SpecifyKind(value, DateTimeKind.Utc);
}
