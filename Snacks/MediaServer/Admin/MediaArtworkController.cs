using System.Globalization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Net.Http.Headers;
using Snacks.MediaServer.Catalog.Artwork;

namespace Snacks.MediaServer.Admin;

/// <summary>
///     Artwork for the control panel's catalog pages (<c>/api/media-server/artwork/{key}?w=</c>): the same content-keyed
///     store and variants the player API serves, behind control-panel authentication. Files only — no database query
///     per request; the response for a key and width never changes, so it is cached as immutable (privately: the route
///     sits behind control-panel sign-in). Unknown or malformed keys answer <c>404 not_found</c>; a width outside the
///     enumerated list answers <c>400 bad_request</c>. Answers <c>404 server_disabled</c> while the media server is off.
/// </summary>
// Listed in /openapi/v1.json explicitly: without [ApiController] (see MediaServerAdminAttribute) ApiExplorer would skip it.
[MediaServerAdmin]
[Route("api/media-server/artwork")]
[ApiExplorerSettings(IgnoreApi = false)]
public sealed class MediaArtworkController : ControllerBase
{
    private const string NotFoundMessage = "Artwork not found.";

    /// <summary> <c>Cache-Control</c> of artwork responses. </summary>
    public const string CacheControl = "private, max-age=31536000, immutable";

    private readonly IArtworkStore _store;

    /// <summary> Creates the controller. </summary>
    /// <param name="store"> The artwork store. </param>
    public MediaArtworkController(IArtworkStore store)
    {
        ArgumentNullException.ThrowIfNull(store);
        _store = store;
    }

    /// <summary>
    ///     The image for <paramref name="key"/> at width <paramref name="w"/> (one of 32, 92, 185, 342, 500, 780, 1280,
    ///     1920, 2560, 3840; omitted = the largest). The width served never exceeds the original's: a larger request gets
    ///     the largest enumerated width the original covers. WebP for opaque images, PNG for images with transparency.
    /// </summary>
    /// <param name="key"> Content key: 64 lower-case hex characters. </param>
    /// <param name="w"> Requested width. </param>
    [HttpGet("{key}")]
    public async Task<IActionResult> Get(string key, [FromQuery] string? w)
    {
        if (!ArtworkKeys.IsValid(key)) return MediaApiError.NotFound(NotFoundMessage);
        int? width = null;
        if (w != null)
        {
            if (!int.TryParse(w, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) || !ArtworkKeys.IsAllowedWidth(parsed))
                return MediaApiError.BadRequest($"w must be one of {string.Join(", ", ArtworkKeys.Widths)}.");
            width = parsed;
        }

        var variant = await _store.OpenVariantAsync(key, width, HttpContext.RequestAborted);
        if (variant == null) return MediaApiError.NotFound(NotFoundMessage);

        Response.Headers.CacheControl = variant.Substitute ? Snacks.MediaServer.Api.MediaStreamController.SubstituteArtworkCacheControl : CacheControl;   // a substitute width is kept a minute, an exact one for a year
        return File(variant.Stream, variant.ContentType, lastModified: null, entityTag: new EntityTagHeaderValue(variant.ETag));
    }
}
