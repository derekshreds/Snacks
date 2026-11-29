using Microsoft.AspNetCore.Mvc;
using Snacks.MediaServer.Accounts;
using Snacks.Services;

namespace Snacks.MediaServer.Api;

/// <summary>
///     Sign-in, profile tokens and sign-out, used by the player shell — never by the renderer, which the
///     shell refuses to proxy these routes for. <c>POST /auth/login</c> and <c>POST /auth/token</c> are anonymous (the
///     latter validates the refresh token in its body); <c>GET /profiles</c> and <c>POST /auth/logout</c> take the device
///     refresh token as the bearer — the only routes that accept it.
/// </summary>
// Listed in /openapi/v1.json explicitly: without [ApiController] (see PlayerEndpointAttribute) ApiExplorer would skip it.
[PlayerEndpoint]
[Route("api/media/v1")]
[ApiExplorerSettings(IgnoreApi = false)]
public sealed class AuthController : ControllerBase
{
    private readonly PlayerAccountService _accounts;

    /// <summary> Creates the controller. </summary>
    /// <param name="accounts"> Account operations. </param>
    public AuthController(PlayerAccountService accounts)
    {
        ArgumentNullException.ThrowIfNull(accounts);
        _accounts = accounts;
    }

    /// <summary>
    ///     <c>{ username, password, deviceName, platform }</c> → <c>{ refreshToken, accessToken|null, expiresAt|null, user,
    ///     householdScoped }</c> (no access token for a profile with a PIN). <c>401 unauthorized</c> for wrong credentials,
    ///     <c>409 device_limit</c> (+ <c>devices</c>), <c>429 too_many_attempts</c> / <c>503 capacity</c> (+ <c>retryAfterSeconds</c>).
    /// </summary>
    /// <param name="body"> The sign-in request. </param>
    [HttpPost("auth/login")]
    [PlayerAuth(PlayerAuthClass.Anonymous)]
    public async Task<IActionResult> Login([FromBody] PlayerLoginRequest? body)
    {
        var outcome = await _accounts.LoginAsync(body, ClientNetwork.GetTrustedClientKey(HttpContext), HttpContext.RequestAborted);
        return outcome.Succeeded ? NoStore(Ok(outcome.Value)) : outcome.Failure!.ToResult();
    }

    /// <summary>
    ///     <c>{ refreshToken, profileId?, pin? }</c> → <c>{ accessToken, expiresAt, user }</c>. <c>401</c> for a revoked or
    ///     expired device, <c>403 forbidden</c> for a profile this device cannot use, <c>403 pin_required</c>,
    ///     <c>403 pin_invalid</c> (+ <c>retryAfterSeconds</c> once throttled).
    /// </summary>
    /// <param name="body"> The token request. </param>
    [HttpPost("auth/token")]
    [PlayerAuth(PlayerAuthClass.Anonymous)]
    public async Task<IActionResult> Token([FromBody] PlayerTokenRequest? body)
    {
        // A renewal names the token it renews as the bearer (the route stays anonymous: the refresh token is the credential).
        var header = Request.Headers.Authorization.ToString();
        var bearer = header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? header["Bearer ".Length..].Trim() : null;
        var outcome = await _accounts.MintAsync(body, HttpContext.RequestAborted, bearer);
        return outcome.Succeeded ? NoStore(Ok(outcome.Value)) : outcome.Failure!.ToResult();
    }

    /// <summary> Revokes the calling device (bearer = its refresh token) and every access token minted on it → <c>204</c>. </summary>
    [HttpPost("auth/logout")]
    [PlayerAuth(PlayerAuthClass.Device)]
    public async Task<IActionResult> Logout()
    {
        await _accounts.LogoutAsync(HttpContext.GetPlayerPrincipal()!, HttpContext.RequestAborted);
        return NoContent();
    }

    /// <summary> The profiles this device may switch to (bearer = its refresh token): <c>{ items: [User] }</c>. </summary>
    [HttpGet("profiles")]
    [PlayerAuth(PlayerAuthClass.Device)]
    public async Task<IActionResult> Profiles()
    {
        var items = await _accounts.ProfilesAsync(HttpContext.GetPlayerPrincipal()!, HttpContext.RequestAborted);
        return NoStore(Ok(new { items }));
    }

    private IActionResult NoStore(IActionResult result)
    {
        Response.Headers.CacheControl = "no-store";
        return result;
    }
}
