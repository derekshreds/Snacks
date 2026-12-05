using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Snacks.MediaServer.Accounts;
using Snacks.MediaServer.Api.Browse;
using Snacks.MediaServer.Api.Playback;
using Snacks.MediaServer.Api.State;
using Snacks.MediaServer.Data;
using Snacks.MediaServer.Playback.Sessions;

namespace Snacks.MediaServer.Api;

/// <summary>
///     The active profile: <c>GET /me</c>, its server-side playback preferences, its history, its playback
///     sessions and hiding titles from Continue watching. Restrictions, PIN and library access are not
///     editable here — they are administrator-only (<c>/api/media-server/players</c>).
/// </summary>
// Listed in /openapi/v1.json explicitly: without [ApiController] (see PlayerEndpointAttribute) ApiExplorer would skip it.
[PlayerEndpoint]
[PlayerAuth(PlayerAuthClass.Access)]
[Route("api/media/v1/me")]
[ApiExplorerSettings(IgnoreApi = false)]
public sealed class MeController : ControllerBase
{
    private readonly PlayerAccountService                    _accounts;
    private readonly UserStateService                        _states;
    private readonly IDbContextFactory<MediaServerDbContext> _contextFactory;
    private readonly PlaybackSessionService                  _playback;

    /// <summary> Creates the controller. </summary>
    /// <param name="accounts"> Account operations. </param>
    /// <param name="states"> State writes (Continue watching). </param>
    /// <param name="contextFactory"> mediaserver.db (history). </param>
    /// <param name="playback"> Playback sessions (<c>/me/sessions</c>). </param>
    public MeController(PlayerAccountService accounts, UserStateService states, IDbContextFactory<MediaServerDbContext> contextFactory,
                        PlaybackSessionService playback)
    {
        ArgumentNullException.ThrowIfNull(accounts);
        ArgumentNullException.ThrowIfNull(states);
        ArgumentNullException.ThrowIfNull(contextFactory);
        ArgumentNullException.ThrowIfNull(playback);
        _accounts       = accounts;
        _states         = states;
        _contextFactory = contextFactory;
        _playback       = playback;
    }

    /// <summary> The active profile: <c>User</c>. </summary>
    [HttpGet]
    public async Task<IActionResult> Get()
    {
        var user = await _accounts.GetUserAsync(HttpContext.GetPlayerPrincipal()!.UserId, HttpContext.RequestAborted);
        return user == null ? MediaApiError.Result(StatusCodes.Status401Unauthorized, MediaApiErrorCodes.Unauthorized, "Sign in again.") : Ok(user);
    }

    /// <summary> <c>{ audioLanguage, subtitleLanguage, subtitleMode, subtitleType, autoForcedSubtitles, autoplayNext }</c>. </summary>
    [HttpGet("preferences")]
    public async Task<IActionResult> GetPreferences()
    {
        var preferences = await _accounts.GetPreferencesAsync(HttpContext.GetPlayerPrincipal()!.UserId, HttpContext.RequestAborted);
        return preferences == null ? MediaApiError.Result(StatusCodes.Status401Unauthorized, MediaApiErrorCodes.Unauthorized, "Sign in again.") : Ok(preferences);
    }

    /// <summary>
    ///     Updates the members sent (others keep their value) and returns the full preferences. Languages: ISO 639 codes
    ///     (2–3 letters) or <c>null</c>; <c>subtitleMode</c>: <c>foreign</c>, <c>always</c>, <c>forced</c>, <c>never</c>;
    ///     <c>subtitleType</c>: <c>regular</c>, <c>sdh</c>, <c>forced</c>; <c>autoForcedSubtitles</c>, <c>autoplayNext</c>: boolean.
    ///     Anything else → <c>400 bad_request</c>.
    /// </summary>
    /// <param name="body"> The preferences (all or some members). </param>
    [HttpPut("preferences")]
    public async Task<IActionResult> PutPreferences([FromBody] JsonElement body)
    {
        var outcome = await _accounts.SetPreferencesAsync(HttpContext.GetPlayerPrincipal()!.UserId, body, HttpContext.RequestAborted);
        return outcome.Succeeded ? Ok(outcome.Value) : outcome.Failure!.ToResult();
    }

    /******************************************************************
     *  Activity
     ******************************************************************/

    /// <summary>
    ///     <c>{ items: [{item: ItemSummary, startedAt, endedAt, completed}], total }</c>, newest first; titles the profile may
    ///     no longer see are left out.
    /// </summary>
    [HttpGet("history")]
    public async Task<IActionResult> History()
    {
        var paging = Paging.Parse(Request.Query, 60);
        if (!paging.Succeeded) return paging.Failure!.ToResult();
        await using var db = await _contextFactory.CreateDbContextAsync(HttpContext.RequestAborted);
        return PlayerJson.Ok(await HistoryQuery.PageAsync(db, HttpContext.GetPlayerPrincipal()!, paging.Value.Skip, paging.Value.Take, HttpContext.RequestAborted));
    }

    /// <summary>
    ///     <c>{ items: [{ sessionId, deviceName, item: ItemSummary, startedAt, method }] }</c>: the profile's live playback
    ///     sessions on every device, oldest first.
    /// </summary>
    [HttpGet("sessions")]
    public async Task<IActionResult> Sessions()
        => PlayerJson.Ok(new ItemsView<ActiveSessionView>(await _playback.ActiveAsync(HttpContext.GetPlayerPrincipal()!, HttpContext.RequestAborted)));

    /// <summary>
    ///     Ends one of the profile's playback sessions (e.g. on another device) → <c>204</c>; that device hears
    ///     <c>session.ended {reason: "revoked"}</c>. Unknown or another profile's session → <c>404 not_found</c>.
    /// </summary>
    /// <param name="sessionId"> Session id. </param>
    [HttpDelete("sessions/{sessionId}")]
    public async Task<IActionResult> EndSession(string sessionId)
    {
        var (live, ended) = _playback.Manager.Find(sessionId, HttpContext.GetPlayerPrincipal()!.UserId);
        if (live != null) await _playback.Manager.EndAsync(live, PlaybackEndReason.Revoked, tokenRevoked: false);   // no credential changed
        return live != null || ended != null ? NoContent() : MediaApiError.NotFound("No such playback session.");
    }

    /// <summary>
    ///     Hides a movie, or a show's card (by the episode shown or the show), from Continue watching until it is played
    ///     again → <c>StateChange</c>.
    /// </summary>
    /// <param name="itemId"> The card's item. </param>
    [HttpDelete("continue/{itemId}")]
    public async Task<IActionResult> HideFromContinue(int itemId)
    {
        var principal = HttpContext.GetPlayerPrincipal()!;
        var outcome   = await _states.HideFromContinueAsync(principal, itemId, HttpContext.RequestAborted);
        if (outcome.Succeeded) return PlayerJson.Ok(outcome.Value!);
        if (outcome.Failure!.Code != MediaApiErrorCodes.NotFound) return outcome.Failure.ToResult();
        await using var db = await _contextFactory.CreateDbContextAsync(HttpContext.RequestAborted);
        return await PlayerNotFound.ItemAsync(db, principal, itemId, HttpContext.RequestAborted);
    }
}
