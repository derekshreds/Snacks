using Microsoft.AspNetCore.Mvc;
using Snacks.MediaServer.Accounts;

namespace Snacks.MediaServer.Api;

/// <summary>
///     Catch-all for <c>/api/media/v1/**</c> paths no other player endpoint matches (unknown route or
///     unsupported method). Because it is a player endpoint too, such requests still go through the
///     gate (disabled → <c>server_disabled</c>, remote gate) and get the contract envelope
///     (<c>404 not_found</c>) instead of an empty 404 or the transcoder's login handling.
/// </summary>
[PlayerEndpoint]
[PlayerAuth(PlayerAuthClass.Anonymous)]
public sealed class PlayerApiFallbackController : ControllerBase
{
    /// <summary> Lowest-priority route: every concrete player route wins over it. </summary>
    [Route("api/media/v1/{**path}", Order = int.MaxValue)]
    [ApiExplorerSettings(IgnoreApi = true)]
    public IActionResult Unmatched() => MediaApiError.NotFound("No such player API endpoint.");
}
