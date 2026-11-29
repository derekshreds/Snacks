using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Hosting;
using Snacks.MediaServer.Accounts;
using Snacks.MediaServer.Events;
using Snacks.Services;

namespace Snacks.MediaServer.Api;

/// <summary>
///     <c>GET /api/media/v1/events</c>: a <c>text/event-stream</c> of <c>library.changed</c>,
///     <c>items.changed</c>, <c>userState.changed</c>, <c>auth.revoked</c> and <c>server.disabled</c> for the access token's
///     profile, with a <c>:ping</c> comment every 25 s. The stream starts with a <c>:ok</c> comment, ends after
///     <c>auth.revoked</c> / <c>server.disabled</c>, and carries no event ids (clients revalidate after a reconnect). See
///     <see cref="PlayerEventHub"/> for filtering, caps and back-pressure.
/// </summary>
// Listed in /openapi/v1.json explicitly: without [ApiController] (see PlayerEndpointAttribute) ApiExplorer would skip it.
[PlayerEndpoint]
[PlayerAuth(PlayerAuthClass.Access)]
[Route("api/media/v1/events")]
[ApiExplorerSettings(IgnoreApi = false)]
public sealed class EventsController : ControllerBase
{
    private readonly PlayerEventHub           _hub;
    private readonly IHostApplicationLifetime _lifetime;

    /// <summary> Creates the controller. </summary>
    /// <param name="hub"> The event hub. </param>
    /// <param name="lifetime"> Host lifetime (streams end when the host stops). </param>
    public EventsController(PlayerEventHub hub, IHostApplicationLifetime lifetime)
    {
        ArgumentNullException.ThrowIfNull(hub);
        ArgumentNullException.ThrowIfNull(lifetime);
        _hub      = hub;
        _lifetime = lifetime;
    }

    /// <summary> Opens the event stream; it lasts until the client disconnects or the server ends it. </summary>
    [HttpGet]
    public async Task<IActionResult> Stream()
    {
        var principal = HttpContext.GetPlayerPrincipal()!;
        var bearer    = PlayerTokenFormat.ReadBearer(HttpContext);
        if (bearer == null || principal.Policy == null)
            return MediaApiError.Result(StatusCodes.Status401Unauthorized, MediaApiErrorCodes.Unauthorized, "Sign-in is required.");

        // A client outside the local network passed the gate only because remote players are allowed; its stream ends
        // as soon as they no longer are.
        var connection = _hub.Open(principal, bearer, remote: !ClientNetwork.IsLocalClient(HttpContext));
        Response.StatusCode              = StatusCodes.Status200OK;
        Response.ContentType             = "text/event-stream; charset=utf-8";
        Response.Headers.CacheControl    = "no-store";
        Response.Headers["X-Accel-Buffering"] = "no";
        HttpContext.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();

        // The stream's first frame (":ok", flushed) sends the headers; the hub forgets the stream however it ends.
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(HttpContext.RequestAborted, _lifetime.ApplicationStopping);
        var end = await _hub.RunAsync(connection, Response.Body, lifetime.Token);

        // A client that stopped reading: drop the connection rather than leave a half-written stream open.
        if (end == PlayerEventEnd.WriteFailed) HttpContext.Abort();
        return new EmptyResult();
    }
}
