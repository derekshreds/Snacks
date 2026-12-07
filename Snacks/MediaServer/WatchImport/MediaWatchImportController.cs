using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Snacks.MediaServer.Accounts;
using Snacks.MediaServer.Admin;

namespace Snacks.MediaServer.WatchImport;

/// <summary>
///     Media Server → Import watch history (<c>/api/media-server/watch-import</c>): Plex and Jellyfin accounts, a preview or an import
///     into Snacks profiles (an account can get a new profile, with the password typed for it), the run's progress, and the opt-in
///     scheduled sync per source. It reads and writes every profile's viewing, so like History it answers
///     <c>400 admin_auth_required</c> while control-panel sign-in is off. Source errors are <c>400 bad_request</c> with what went wrong
///     (never a token); a run already going on is <c>409 busy</c>.
/// </summary>
// Listed in /openapi/v1.json explicitly: without [ApiController] (see MediaServerAdminAttribute) ApiExplorer would skip it.
[MediaServerAdmin]
[Route("api/media-server/watch-import")]
[ApiExplorerSettings(IgnoreApi = false)]
public sealed class MediaWatchImportController : ControllerBase
{
    /// <summary> Message of the <c>admin_auth_required</c> answer. </summary>
    public const string SignInRequiredMessage =
        "Importing watch history needs control-panel sign-in. Turn on authentication under Settings > System > Security first; it reads and " +
        "writes every profile's viewing.";

    private readonly WatchImportService _imports;
    private readonly WatchImportStore _store;
    private readonly ParentalControlsGuard _guard;

    /// <summary> Creates the controller. </summary>
    /// <param name="imports"> The import. </param>
    /// <param name="store"> Schedules, mappings, last runs. </param>
    /// <param name="guard"> Whether control-panel sign-in is on. </param>
    public MediaWatchImportController(WatchImportService imports, WatchImportStore store, ParentalControlsGuard guard)
    {
        _imports = imports ?? throw new ArgumentNullException(nameof(imports));
        _store   = store ?? throw new ArgumentNullException(nameof(store));
        _guard   = guard ?? throw new ArgumentNullException(nameof(guard));
    }

    /// <summary>
    ///     <c>{sources:[{source, name, configured, mappedAccounts, schedule:{enabled, intervalHours, choices}, lastRun}], run}</c>
    ///     (<c>run</c>: the current or last run, <see cref="WatchRunStatus"/>).
    /// </summary>
    [HttpGet]
    public IActionResult Overview()
    {
        if (SignInOff() is { } off) return off;
        var sources = Enum.GetValues<WatchSourceKind>().Select(kind =>
        {
            var config = _store.Get(kind);
            return new
            {
                source = WatchSources.Wire(kind), name = WatchSources.Name(kind), configured = _imports.Source(kind)?.Configured == true,
                mappedAccounts = config.Mappings.Count,
                schedule = new { enabled = config.ScheduleEnabled, intervalHours = config.IntervalHours, choices = WatchImportStore.IntervalChoices },
                lastRun = config.LastRun,
            };
        });
        return Ok(new { sources, run = _imports.Status });
    }

    /// <summary>
    ///     <c>{serverId, users:[{id, name, email, owner, importable, note, mappedTo, suggestion, suggestedUsername}], profiles:[{id, name, username}]}</c>
    ///     — asks the source (a few seconds at most). <c>mappedTo</c> is the profile the account was imported into before (this server);
    ///     <c>suggestion</c> a profile of the same name, only a hint.
    /// </summary>
    /// <param name="source"> <c>plex</c> or <c>jellyfin</c>. </param>
    [HttpGet("{source}/users")]
    public async Task<IActionResult> Users(string source)
    {
        if (SignInOff() is { } off) return off;
        if (WatchSources.Parse(source) is not { } kind) return MediaApiError.NotFound("No such source.");
        try
        {
            var (serverId, users, profiles) = await _imports.UsersAsync(kind, HttpContext.RequestAborted);
            return Ok(new { serverId, users, profiles });
        }
        catch (WatchSourceException ex)
        {
            return MediaApiError.BadRequest(ex.Message);
        }
    }

    /// <summary>
    ///     Starts a preview (nothing written): <c>{users:[{sourceUserId, playerUserId} | {sourceUserId, create:{username, displayName?, household?}}]}</c>
    ///     → <c>202</c> with the run.
    /// </summary>
    /// <param name="source"> <c>plex</c> or <c>jellyfin</c>. </param>
    /// <param name="body"> The accounts to preview and where. </param>
    [HttpPost("{source}/preview")]
    public Task<IActionResult> Preview(string source, [FromBody] JsonElement body) => StartAsync(source, body, write: false);

    /// <summary>
    ///     Starts an import: <c>{users:[{sourceUserId, playerUserId} | {sourceUserId, create:{username, displayName?, password, household?}}]}</c>.
    ///     Profiles to create are created first (the password is used once and never kept; <c>household</c>: a household profile,
    ///     default false) and the mappings are saved; then <c>202</c> with the run.
    /// </summary>
    /// <param name="source"> <c>plex</c> or <c>jellyfin</c>. </param>
    /// <param name="body"> The accounts to import and where. </param>
    [HttpPost("{source}/import")]
    public Task<IActionResult> Import(string source, [FromBody] JsonElement body) => StartAsync(source, body, write: true);

    /// <summary> The current or last run (<see cref="WatchRunStatus"/>). </summary>
    [HttpGet("run")]
    public IActionResult Run()
    {
        if (SignInOff() is { } off) return off;
        return Ok(_imports.Status);
    }

    /// <summary> Saves a source's schedule: <c>{enabled, intervalHours}</c> (1, 3, 6, 12 or 24) → the overview's source entry. </summary>
    /// <param name="source"> <c>plex</c> or <c>jellyfin</c>. </param>
    /// <param name="body"> The schedule. </param>
    [HttpPut("{source}/schedule")]
    public IActionResult Schedule(string source, [FromBody] JsonElement body)
    {
        if (SignInOff() is { } off) return off;
        if (WatchSources.Parse(source) is not { } kind) return MediaApiError.NotFound("No such source.");
        if (body.ValueKind != JsonValueKind.Object) return MediaApiError.BadRequest("Send {enabled, intervalHours}.");
        bool? enabled = body.TryGetProperty("enabled", out var e) && e.ValueKind is JsonValueKind.True or JsonValueKind.False ? e.GetBoolean() : null;
        int? hours = body.TryGetProperty("intervalHours", out var h) && h.ValueKind == JsonValueKind.Number && h.TryGetInt32(out var value) ? value : null;
        if (enabled == null) return MediaApiError.BadRequest("enabled must be true or false.");
        if (hours != null && !WatchImportStore.IntervalChoices.Contains(hours.Value))
            return MediaApiError.BadRequest($"intervalHours must be one of {string.Join(", ", WatchImportStore.IntervalChoices)}.");
        var config = _store.Update(kind, c =>
        {
            c.ScheduleEnabled = enabled.Value;
            if (hours != null) c.IntervalHours = hours.Value;
        });
        return Ok(new { source = WatchSources.Wire(kind), schedule = new { enabled = config.ScheduleEnabled, intervalHours = config.IntervalHours, choices = WatchImportStore.IntervalChoices } });
    }

    private async Task<IActionResult> StartAsync(string source, JsonElement body, bool write)
    {
        if (SignInOff() is { } off) return off;
        if (WatchSources.Parse(source) is not { } kind) return MediaApiError.NotFound("No such source.");
        if (Parse(body) is not { } assignments) return MediaApiError.BadRequest("Send {users:[{sourceUserId, playerUserId} or {sourceUserId, create:{username, displayName, password}}]}.");
        var outcome = await _imports.StartAsync(kind, assignments, write, HttpContext.RequestAborted);
        return outcome.Succeeded ? StatusCode(StatusCodes.Status202Accepted, outcome.Value) : outcome.Failure!.ToResult();
    }

    /// <summary> The assignments of a preview or import body, or <see langword="null"/> when malformed. </summary>
    internal static List<WatchImportAssignment>? Parse(JsonElement body)
    {
        if (body.ValueKind != JsonValueKind.Object || !body.TryGetProperty("users", out var users) || users.ValueKind != JsonValueKind.Array) return null;
        var list = new List<WatchImportAssignment>();
        foreach (var user in users.EnumerateArray())
        {
            if (user.ValueKind != JsonValueKind.Object || !user.TryGetProperty("sourceUserId", out var id) || id.ValueKind != JsonValueKind.String) return null;
            int? profile = user.TryGetProperty("playerUserId", out var p) && p.ValueKind == JsonValueKind.Number && p.TryGetInt32(out var pid) ? pid : null;
            WatchImportNewProfile? create = null;
            if (user.TryGetProperty("create", out var c) && c.ValueKind == JsonValueKind.Object)
            {
                string? Text(string name) => c.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
                create = new WatchImportNewProfile(Text("username") ?? "", Text("displayName"), Text("password"),
                                                   Household: c.TryGetProperty("household", out var household) && household.ValueKind == JsonValueKind.True);
            }
            if (profile == null && create == null) return null;
            list.Add(new WatchImportAssignment(id.GetString()!, create == null ? profile : null, create));
        }
        return list;
    }

    private IActionResult? SignInOff()
        => _guard.AdminAuthEnabled ? null : MediaApiError.Result(StatusCodes.Status400BadRequest, MediaApiErrorCodes.AdminAuthRequired, SignInRequiredMessage);
}

/// <summary> The Import watch history page (<c>/media-server/import</c>; data from <see cref="MediaWatchImportController"/>). Plain 404 while the media server is off. </summary>
[MediaServerAdmin]
public sealed class WatchImportPageController : Controller
{
    /// <summary> The page. </summary>
    [HttpGet("/media-server/import")]
    public IActionResult Import() => View("~/Views/MediaServer/Import.cshtml");
}
