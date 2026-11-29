using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Snacks.MediaServer.Accounts;

namespace Snacks.MediaServer.Admin;

/// <summary>
///     Players &amp; households for the control panel (<c>/media-server/players</c>): player profiles, their parental
///     controls (maximum movie/TV rating, unrated titles, library access, PIN — saving a new restriction needs control-panel
///     sign-in: <c>400 admin_auth_required</c>), the household flag, devices, "sign out everywhere" and deletion (confirmed by
///     the username). Responses never contain password, PIN or token hashes. Answers <c>404 server_disabled</c> while the
///     media server is off.
/// </summary>
// Listed in /openapi/v1.json explicitly: without [ApiController] (see MediaServerAdminAttribute) ApiExplorer would skip it.
[MediaServerAdmin]
[Route("api/media-server/players")]
[ApiExplorerSettings(IgnoreApi = false)]
public sealed class MediaPlayersController : ControllerBase
{
    private const string NotFoundMessage = "Player not found.";

    private readonly PlayerAdminService _players;

    /// <summary> Creates the controller. </summary>
    /// <param name="players"> Profile administration. </param>
    public MediaPlayersController(PlayerAdminService players)
    {
        ArgumentNullException.ThrowIfNull(players);
        _players = players;
    }

    /******************************************************************
     *  Profiles
     ******************************************************************/

    /// <summary> Every profile plus the page's options: <see cref="PlayerAdminList"/>. </summary>
    [HttpGet]
    public async Task<IActionResult> List() => Ok(await _players.ListAsync(HttpContext.RequestAborted));

    /// <summary> Creates a profile → <c>201 PlayerAdminDetail</c>. </summary>
    /// <param name="body"> <c>{ username, password, displayName?, pin?, avatarColor?, isHouseholdProfile?, enabled?, maxMovieRank?, maxTvRank?, allowUnrated?, allLibraries?, libraryIds? }</c>. </param>
    [HttpPost]
    public async Task<IActionResult> Create([FromBody] JsonElement body)
    {
        var outcome = await _players.CreateAsync(body, HttpContext.RequestAborted);
        return outcome.Succeeded
            ? Created($"/api/media-server/players/{outcome.Value!.Player.Id}", outcome.Value)
            : outcome.Failure!.ToResult();
    }

    /// <summary> One profile with its devices and what deleting it would remove. </summary>
    /// <param name="id"> Profile id. </param>
    [HttpGet("{id}")]
    public async Task<IActionResult> Get(int id)
    {
        var detail = await _players.GetAsync(id, HttpContext.RequestAborted);
        return detail == null ? MediaApiError.NotFound(NotFoundMessage) : Ok(detail);
    }

    /// <summary> Partial update (profile fields, household flag, enabled, parental controls, library access). </summary>
    /// <param name="id"> Profile id. </param>
    /// <param name="body"> <c>{ username?, displayName?, avatarColor?, isHouseholdProfile?, enabled?, maxMovieRank?, maxTvRank?, allowUnrated?, allLibraries?, libraryIds? }</c>. </param>
    [HttpPut("{id}")]
    public async Task<IActionResult> Update(int id, [FromBody] JsonElement body)
        => Result(await _players.UpdateAsync(id, body, HttpContext.RequestAborted));

    /// <summary> Deletes a profile and everything it owns; <c>confirm</c> must be its username. </summary>
    /// <param name="id"> Profile id. </param>
    /// <param name="confirm"> The profile's username. </param>
    [HttpDelete("{id}")]
    public async Task<IActionResult> Delete(int id, [FromQuery] string? confirm)
        => Result(await _players.DeleteAsync(id, confirm, HttpContext.RequestAborted));

    /******************************************************************
     *  Secrets
     ******************************************************************/

    /// <summary> Resets the password (signs every device out). </summary>
    /// <param name="id"> Profile id. </param>
    /// <param name="body"> <c>{ password }</c>. </param>
    [HttpPut("{id}/password")]
    public async Task<IActionResult> SetPassword(int id, [FromBody] SecretBody? body)
        => Result(await _players.SetPasswordAsync(id, body?.Password, HttpContext.RequestAborted));

    /// <summary> Sets or changes the PIN. </summary>
    /// <param name="id"> Profile id. </param>
    /// <param name="body"> <c>{ pin }</c>. </param>
    [HttpPut("{id}/pin")]
    public async Task<IActionResult> SetPin(int id, [FromBody] SecretBody? body)
        => Result(await _players.SetPinAsync(id, body?.Pin, HttpContext.RequestAborted));

    /// <summary> Removes the PIN. </summary>
    /// <param name="id"> Profile id. </param>
    [HttpDelete("{id}/pin")]
    public async Task<IActionResult> ClearPin(int id)
        => Result(await _players.ClearPinAsync(id, HttpContext.RequestAborted));

    /******************************************************************
     *  Devices
     ******************************************************************/

    /// <summary> The profile's devices: <c>{ items: [PlayerAdminDevice] }</c>. </summary>
    /// <param name="id"> Profile id. </param>
    [HttpGet("{id}/devices")]
    public async Task<IActionResult> Devices(int id)
    {
        var devices = await _players.DevicesAsync(id, HttpContext.RequestAborted);
        return devices == null ? MediaApiError.NotFound(NotFoundMessage) : Ok(new { items = devices });
    }

    /// <summary> Signs one device out. </summary>
    /// <param name="id"> Profile id. </param>
    /// <param name="deviceId"> Device id. </param>
    [HttpDelete("{id}/devices/{deviceId}")]
    public async Task<IActionResult> RevokeDevice(int id, int deviceId)
        => Result(await _players.RevokeDeviceAsync(id, deviceId, HttpContext.RequestAborted));

    /// <summary> Signs every device of the profile out and invalidates all of its tokens. </summary>
    /// <param name="id"> Profile id. </param>
    [HttpPost("{id}/sign-out")]
    public async Task<IActionResult> SignOutEverywhere(int id)
        => Result(await _players.SignOutEverywhereAsync(id, HttpContext.RequestAborted));

    /******************************************************************
     *  Helpers
     ******************************************************************/

    private IActionResult Result<T>(PlayerOutcome<T> outcome) => outcome.Succeeded ? Ok(outcome.Value) : outcome.Failure!.ToResult();

    /// <summary> Body of the password and PIN routes. </summary>
    public sealed class SecretBody
    {
        /// <summary> New password. </summary>
        public string? Password { get; init; }

        /// <summary> New PIN. </summary>
        public string? Pin { get; init; }
    }
}

/// <summary> The <c>/media-server/players</c> page (data from <see cref="MediaPlayersController"/>). </summary>
[MediaServerAdmin]
public sealed class MediaPlayersPageController : Controller
{
    /// <summary> The Players &amp; households page. </summary>
    [HttpGet("/media-server/players")]
    public IActionResult Index() => View("~/Views/MediaServer/Players.cshtml");
}
