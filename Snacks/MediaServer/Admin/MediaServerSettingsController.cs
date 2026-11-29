using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Snacks.MediaServer.Data;
using Snacks.MediaServer.Library.Scanning;
using Snacks.Services;

namespace Snacks.MediaServer.Admin;

/// <summary>
///     Media Server settings and status for the control panel (Settings → Media Server and the
///     overview page). Works while the media server is off — this is how it gets turned on.
///     Saving applies immediately: enabling prepares storage and migrates mediaserver.db,
///     disabling stops workers and switches the player API to <c>server_disabled</c>.
/// </summary>
// Listed in /openapi/v1.json explicitly: without [ApiController] (see MediaServerAdminAttribute)
// ApiExplorer would skip it.
[MediaServerAdmin(RequireEnabled = false)]
[Route("api/media-server")]
[ApiExplorerSettings(IgnoreApi = false)]
public sealed class MediaServerSettingsController : ControllerBase
{
    private readonly MediaServerSettingsStore _settings;
    private readonly MediaServerFeature       _feature;
    private readonly MediaServerPaths         _paths;
    private readonly MediaServerStatusService _status;
    private readonly IDbContextFactory<MediaServerDbContext>? _contextFactory;

    /// <summary> Creates the controller. </summary>
    public MediaServerSettingsController(
        MediaServerSettingsStore settings,
        MediaServerFeature       feature,
        MediaServerPaths         paths,
        MediaServerStatusService status,
        IDbContextFactory<MediaServerDbContext>? contextFactory = null)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(feature);
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(status);
        _settings = settings;
        _feature  = feature;
        _paths    = paths;
        _status   = status;
        _contextFactory = contextFactory;
    }

    /******************************************************************
     *  Settings
     ******************************************************************/

    /// <summary>
    ///     Returns <c>{ settings, envLocked, envWarnings, defaults: { metadataPath, transcodeCachePath }, status }</c>.
    ///     <c>envLocked</c> lists camelCase properties pinned by <c>SNACKS_MEDIA_*</c> variables.
    ///     <c>envWarnings</c> lists each <c>SNACKS_MEDIA_*</c> value the server cannot use and runs as its default
    ///     (<c>{ variable, field, value, message, using }</c>; empty when none).
    /// </summary>
    [HttpGet("settings")]
    public async Task<IActionResult> GetSettings()
        => Ok(await BuildResponseAsync());

    /// <summary>
    ///     Saves the settings and applies them at once. Values outside the supported ranges, and
    ///     storage paths that cannot be created or written while enabling, are rejected with
    ///     <c>400 bad_request</c> before anything is saved. Env-locked properties keep their values. So
    ///     is a body that is not a complete settings object — a member the settings do not have (the GET answer's envelope sent
    ///     back), or no <c>enabled</c> (<see cref="SettingsBodyAttribute"/>).
    /// </summary>
    /// <param name="incoming"> The complete settings object. </param>
    [HttpPut("settings")]
    [SettingsBody]
    public async Task<IActionResult> PutSettings([FromBody] MediaServerSettings? incoming)
    {
        if (incoming == null)
            return MediaApiError.BadRequest("A settings object is required.");

        // Validate what will actually be in effect (environment values win over the body). The 400 also names each error's
        // setting (fieldErrors: camelCase property → message, additive), so the pane shows it beside its field. Only errors a
        // submitted value takes part in refuse the save — an environment value out of range runs as its default (the store's own
        // rule at load; envWarnings names it by its variable); validating the raw value would refuse every save, enabling the media
        // server included, with the error on a field the pane locks.
        // Judged against the values the server runs now — an environment value as it runs (out of range: its
        // default), never its raw text; a submitted value it breaks a rule with is refused naming the variable, never silently replaced.
        var refused = _settings.CheckForSave(incoming);
        if (refused.Errors.Count > 0)
            return MediaApiError.Result(StatusCodes.Status400BadRequest, MediaApiErrorCodes.BadRequest, string.Join(" ", refused.Errors),
                                        extra: new Dictionary<string, object?> { ["fieldErrors"] = refused.FieldErrors });
        var effective = MediaServerSettingsStore.EffectiveOf(incoming);

        if (effective.Enabled && !_feature.IsNodeRole)
        {
            // The cache evicts its old files: it must be a dedicated folder, never one holding the user's data.
            var libraryFolders = await LibraryFoldersAsync(HttpContext.RequestAborted);
            if (MediaServerStorage.TranscodeCacheProblem(_paths.ResolveTranscodeCachePath(effective), _paths.ResolveMetadataPath(effective),
                                                         _paths.WorkDirectory, _paths.ConfigDirectory, libraryFolders) is { } problem)
                return MediaApiError.BadRequest($"Transcode cache path: {problem}");
            foreach (var (label, path) in new[]
                     {
                         ("Metadata path", _paths.ResolveMetadataPath(effective)),
                         ("Transcode cache path", _paths.ResolveTranscodeCachePath(effective)),
                     })
            {
                var check = MediaServerStorage.Prepare(path);
                if (!check.IsUsable)
                    return MediaApiError.BadRequest($"{label}: {check.Error}");
            }
        }

        try
        {
            _settings.Save(incoming);
        }
        catch (ArgumentException ex)
        {
            return MediaApiError.BadRequest(ex.Message);
        }

        // Not bound to the request: a browser that disconnects mid-enable must not leave the
        // settings saved as enabled while the feature quietly stays off.
        await _feature.ApplyAsync(CancellationToken.None);
        return Ok(await BuildResponseAsync());
    }

    /******************************************************************
     *  Status
     ******************************************************************/

    /// <summary> Current status: state, database path/size, storage writability, counts. </summary>
    [HttpGet("status")]
    public async Task<IActionResult> GetStatus()
        => Ok(await _status.GetAsync(HttpContext.RequestAborted));

    /******************************************************************
     *  Helpers
     ******************************************************************/

    /// <summary> Every library folder (only while the media server is on: mediaserver.db is never opened otherwise). </summary>
    private async Task<IReadOnlyList<string>> LibraryFoldersAsync(CancellationToken cancellationToken)
    {
        if (_contextFactory == null || !_feature.IsEnabled) return [];
        try
        {
            await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken);
            var rows = await db.Libraries.AsNoTracking().Select(l => l.FoldersJson).ToListAsync(cancellationToken);
            return rows.SelectMany(LibraryFolders.Parse).ToList();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return [];
        }
    }

    private async Task<object> BuildResponseAsync() => new
    {
        settings    = _settings.Current,
        envLocked   = _settings.EnvLockedPaths,
        envWarnings = _settings.EnvWarnings,
        defaults  = new
        {
            metadataPath       = _paths.DefaultMetadataPath,
            transcodeCachePath = _paths.DefaultTranscodeCachePath,
        },
        status = await _status.GetAsync(HttpContext.RequestAborted),
    };
}
