using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Snacks.MediaServer.Accounts;
using Snacks.MediaServer.Api.Browse;
using Snacks.MediaServer.Api.State;
using Snacks.MediaServer.Data;

namespace Snacks.MediaServer.Api;

/// <summary>
///     User-state mutations of the player API: <c>PUT /items/{id}/state</c>,
///     <c>POST|DELETE /items/{id}/watched</c> and <c>POST /items/{id}/played</c>. Each answers the contract
///     <c>StateChange</c> and publishes it as <c>userState.changed</c> to the profile's own event connections
///     (<see cref="UserStateService"/>). Items the profile may not see answer <c>404 not_found</c>.
/// </summary>
// Listed in /openapi/v1.json explicitly: without [ApiController] (see PlayerEndpointAttribute) ApiExplorer would skip it.
[PlayerEndpoint]
[PlayerAuth(PlayerAuthClass.Access)]
[Route("api/media/v1/items")]
[ApiExplorerSettings(IgnoreApi = false)]
public sealed class ItemStateController : ControllerBase
{
    private readonly UserStateService                        _states;
    private readonly IDbContextFactory<MediaServerDbContext> _contextFactory;
    private readonly Snacks.MediaServer.Playback.Extras.ResumeFrameService?     _resumeFrames;

    /// <summary> Creates the controller. </summary>
    /// <param name="states"> State writes. </param>
    /// <param name="contextFactory"> mediaserver.db (alias lookups for <c>404</c>s). </param>
    /// <param name="resumeFrames"> Resume frames (a position saved here gets its picture); absent in hosts without the extras. </param>
    public ItemStateController(UserStateService states, IDbContextFactory<MediaServerDbContext> contextFactory,
                               Snacks.MediaServer.Playback.Extras.ResumeFrameService? resumeFrames = null)
    {
        ArgumentNullException.ThrowIfNull(states);
        ArgumentNullException.ThrowIfNull(contextFactory);
        _states         = states;
        _contextFactory = contextFactory;
        _resumeFrames   = resumeFrames;
    }

    /// <summary>
    ///     <c>{ positionSeconds?, completed?, inMyList? }</c> → <c>StateChange</c>. Position and completion apply to movies and
    ///     episodes only (<c>400</c> otherwise); a position at ≥ 90 % of the duration completes the title.
    /// </summary>
    /// <param name="id"> Item id. </param>
    /// <param name="body"> The members to change. </param>
    [HttpPut("{id}/state")]
    public async Task<IActionResult> PutState(int id, [FromBody] JsonElement body)
    {
        var edit = ParseEdit(body, out var problem);
        if (edit == null) return MediaApiError.BadRequest(problem!);
        var principal = HttpContext.GetPlayerPrincipal()!;
        var outcome = await _states.SetStateAsync(principal, id, edit, HttpContext.RequestAborted);
        // A resume position saved without a session (sessions trigger their own at their end) gets its resume frame,
        // off the request; the service drops it unless the title is still in progress.
        if (outcome.Succeeded && edit is { PositionSeconds: > 0, Completed: not true }) _resumeFrames?.TriggerSaved(principal, id);
        return await Respond(id, outcome);
    }

    /// <summary> Marks a movie, episode, season or show (its visible episodes) watched → <c>StateChange</c>. </summary>
    /// <param name="id"> Item id. </param>
    [HttpPost("{id}/watched")]
    public async Task<IActionResult> MarkWatched(int id)
        => await Respond(id, await _states.SetWatchedAsync(HttpContext.GetPlayerPrincipal()!, id, true, HttpContext.RequestAborted));

    /// <summary> Marks a movie, episode, season or show (its visible episodes) unwatched → <c>StateChange</c>. </summary>
    /// <param name="id"> Item id. </param>
    [HttpDelete("{id}/watched")]
    public async Task<IActionResult> MarkUnwatched(int id)
        => await Respond(id, await _states.SetWatchedAsync(HttpContext.GetPlayerPrincipal()!, id, false, HttpContext.RequestAborted));

    /// <summary>
    ///     <c>{ secondsPlayed }</c> for a track → <c>StateChange</c>. Counts a play (play count, last played, history) only
    ///     at ≥ 50 % of the track or ≥ 240 s; otherwise answers an empty <c>StateChange</c>.
    /// </summary>
    /// <param name="id"> Track id. </param>
    /// <param name="body"> <c>{ secondsPlayed }</c>. </param>
    [HttpPost("{id}/played")]
    public async Task<IActionResult> Played(int id, [FromBody] JsonElement body)
    {
        if (body.ValueKind != JsonValueKind.Object || !body.TryGetProperty("secondsPlayed", out var seconds)
            || seconds.ValueKind != JsonValueKind.Number || !seconds.TryGetDouble(out var value) || !double.IsFinite(value) || value < 0)
            return MediaApiError.BadRequest("secondsPlayed (a non-negative number) is required.");
        return await Respond(id, await _states.RecordPlayedAsync(HttpContext.GetPlayerPrincipal()!, id, value, HttpContext.RequestAborted));
    }

    /******************************************************************
     *  Helpers
     ******************************************************************/

    private async Task<IActionResult> Respond(int id, PlayerOutcome<StateChangeView> outcome)
    {
        if (outcome.Succeeded) return PlayerJson.Ok(outcome.Value!);
        if (outcome.Failure!.Code != MediaApiErrorCodes.NotFound) return outcome.Failure.ToResult();
        await using var db = await _contextFactory.CreateDbContextAsync(HttpContext.RequestAborted);
        return await PlayerNotFound.ItemAsync(db, HttpContext.GetPlayerPrincipal()!, id, HttpContext.RequestAborted);
    }

    /// <summary> Validates a state body: an object with at least one of the three members, each of the right type. </summary>
    internal static StateEdit? ParseEdit(JsonElement body, out string? problem)
    {
        problem = null;
        if (body.ValueKind != JsonValueKind.Object)
        {
            problem = "The body must be a JSON object.";
            return null;
        }
        double? position  = null;
        bool?   completed = null, listed = null;
        var problems = new List<string>();
        if (body.TryGetProperty("positionSeconds", out var p))
        {
            if (p.ValueKind == JsonValueKind.Number && p.TryGetDouble(out var value) && double.IsFinite(value) && value >= 0) position = value;
            else problems.Add("positionSeconds must be a non-negative number.");
        }
        if (body.TryGetProperty("completed", out var c))
        {
            if (c.ValueKind is JsonValueKind.True or JsonValueKind.False) completed = c.GetBoolean();
            else problems.Add("completed must be true or false.");
        }
        if (body.TryGetProperty("inMyList", out var m))
        {
            if (m.ValueKind is JsonValueKind.True or JsonValueKind.False) listed = m.GetBoolean();
            else problems.Add("inMyList must be true or false.");
        }
        if (problems.Count == 0 && position == null && completed == null && listed == null)
            problems.Add("Send at least one of positionSeconds, completed, inMyList.");
        if (problems.Count > 0)
        {
            problem = string.Join(" ", problems);
            return null;
        }
        return new StateEdit(position, completed, listed);
    }
}
