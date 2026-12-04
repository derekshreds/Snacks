using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Net.Http.Headers;
using Snacks.MediaServer.Accounts;
using Snacks.MediaServer.Api.Browse;
using Snacks.MediaServer.Catalog.Artwork;
using Snacks.MediaServer.Data;
using Snacks.MediaServer.Playback.Music;
using Snacks.MediaServer.Playback.Sessions;

namespace Snacks.MediaServer.Api;

/// <summary>
///     Direct media of the player API that needs no playback session:
///     <list type="bullet">
///         <item><c>GET|HEAD /items/{id}/stream</c> — a track's audio with Range support, authorized by the access token
///               (not counted against stream limits). The file is <b>only</b> ever the <c>LibraryFile</c> of a version of
///               that visible track the profile may use (<see cref="PlayerPolicy.VersionsOf"/> applies library access to
///               files): the default version, else the best available permitted one; nothing in the request names a path.
///               When <c>?codecs=</c> lists the probed codec (or is absent) the original is served byte for byte, with a
///               playback lease on the file for the response's duration; otherwise a cached whole-file FLAC (lossless
///               sources) or AAC-in-MP4 (lossy) made by <see cref="MusicTranscodeService"/>. A missing or unreadable file
///               answers <c>409 media_unavailable</c>; other types <c>400 bad_request</c>.</item>
///         <item><c>GET /artwork/{key}?w=</c> (<c>key</c> = a URL token) — an artwork-store variant (the store's read path): no database and no policy query.
///               The token (<see cref="PlayerArtworkTokens"/>) is the capability: it only ever appears in policy-filtered
///               responses and, unlike a content key, cannot be computed from a public image.
///               <c>Cache-Control: private, max-age=31536000, immutable</c> + ETag (of the token, not the key).</item>
///         <item><c>GET|HEAD /trickplay/{key}.jpg</c> — a trickplay sheet: files only, the same caching; the key is derived
///               from a random per-asset key (never from a public id) and only appears in session manifests and Continue cards.</item>
///         <item><c>GET|HEAD /previews/{key}.mp4</c> — a motion preview: files only, the same caching; the key is the
///               base64url form of a random per-asset key and only appears in policy-filtered <c>/home</c> cards.</item>
///     </list>
/// </summary>
// Listed in /openapi/v1.json explicitly: without [ApiController] (see PlayerEndpointAttribute) ApiExplorer would skip it.
[PlayerEndpoint]
[PlayerAuth(PlayerAuthClass.Access)]
[Route("api/media/v1")]
[ApiExplorerSettings(IgnoreApi = false)]
public sealed partial class MediaStreamController : ControllerBase
{
    /// <summary>
    ///     <c>Cache-Control</c> of artwork, trickplay-sheet and preview responses: <c>private</c> (not
    ///     <c>public</c>) — a resume frame is one profile's picture and this route cannot tell it from a poster without a database
    ///     read, so no shared cache (a reverse proxy in front of a remote setup) may keep one; the player's own cache still does.
    /// </summary>
    public const string ArtworkCacheControl = "private, max-age=31536000, immutable";

    /// <summary>
    ///     <c>Cache-Control</c> of a private-family artwork URL (a resume frame: one profile's picture). Not kept by
    ///     any cache, so a shared device's disk cache does not hold it after a profile switch or a sign-out.
    /// </summary>
    public const string PrivateArtworkCacheControl = "private, no-store";

    /// <summary>
    ///     <c>Cache-Control</c> of a substitute (the nearest larger width already made, served while the width asked for is
    ///     rendered): kept a minute, then the exact width is fetched — never the immutable year of an exact variant.
    /// </summary>
    public const string SubstituteArtworkCacheControl = "private, max-age=60";

    private readonly IDbContextFactory<MediaServerDbContext> _contextFactory;
    private readonly IArtworkStore                           _artwork;
    private readonly MusicTranscodeService                   _music;
    private readonly PlaybackLeaseRegistry                   _leases;
    private readonly Snacks.MediaServer.Playback.Extras.TrickplayGenerator? _trickplay;
    private readonly Snacks.MediaServer.Playback.Extras.PreviewGenerator? _previews;

    /// <summary> Creates the controller. </summary>
    /// <param name="contextFactory"> mediaserver.db. </param>
    /// <param name="artwork"> The artwork store. </param>
    /// <param name="music"> Whole-file music transcodes. </param>
    /// <param name="leases"> Source leases (held while a track is served). </param>
    /// <param name="trickplay"> Where trickplay sheets live; optional (none). </param>
    /// <param name="previews"> Where motion previews live; optional (none). </param>
    public MediaStreamController(IDbContextFactory<MediaServerDbContext> contextFactory, IArtworkStore artwork, MusicTranscodeService music,
                                 PlaybackLeaseRegistry leases, Snacks.MediaServer.Playback.Extras.TrickplayGenerator? trickplay = null,
                                 Snacks.MediaServer.Playback.Extras.PreviewGenerator? previews = null, MusicListeningTracker? listening = null)
    {
        ArgumentNullException.ThrowIfNull(contextFactory);
        ArgumentNullException.ThrowIfNull(artwork);
        ArgumentNullException.ThrowIfNull(music);
        ArgumentNullException.ThrowIfNull(leases);
        _contextFactory = contextFactory;
        _artwork        = artwork;
        _music          = music;
        _leases         = leases;
        _trickplay      = trickplay;
        _previews       = previews;
        _listening      = listening;
    }

    private readonly MusicListeningTracker? _listening;

    [GeneratedRegex("^[a-z0-9]{1,16}$")]
    private static partial Regex CodecName();

    /******************************************************************
     *  Track audio
     ******************************************************************/

    /// <summary> A track's audio file (Range requests honoured; <c>?codecs=aac,mp3,…</c> lists what the client plays). </summary>
    /// <param name="id"> Track id. </param>
    /// <param name="codecs"> Comma list of codec names the client can play (≤ 16). </param>
    [HttpGet("items/{id}/stream")]
    [HttpHead("items/{id}/stream")]
    public async Task<IActionResult> Stream(int id, [FromQuery] string? codecs)
    {
        string[]? clientCodecs = null;
        if (codecs != null)
        {
            clientCodecs = codecs.Split(',');
            if (clientCodecs.Length > 16 || clientCodecs.Any(name => !CodecName().IsMatch(name)))
                return MediaApiError.BadRequest("codecs must be a comma list of up to 16 codec names (a–z, 0–9).");
        }

        var principal = HttpContext.GetPlayerPrincipal()!;
        await using var db = await _contextFactory.CreateDbContextAsync(HttpContext.RequestAborted);
        var item = await PlayerPolicy.Items(db, principal).Where(i => i.Id == id).Select(i => new { i.Type, i.DefaultFileId, i.DurationSeconds })
                                     .FirstOrDefaultAsync(HttpContext.RequestAborted);
        if (item == null) return await PlayerNotFound.ItemAsync(db, principal, id, HttpContext.RequestAborted);
        if (item.Type != CatalogItemType.Track)
            return MediaApiError.BadRequest("Only tracks stream here; video plays through playback sessions.");

        // Only a version the profile may use (library access applies to files): the default, else the best permitted one.
        var file = await VersionViews.PlayableFileAsync(db, principal, id, item.DefaultFileId, HttpContext.RequestAborted);
        if (file == null) return Unavailable();

        // The probed codec (never the extension) against what the client plays: the original, or a cached FLAC/AAC.
        var delivery = MusicTranscodeService.Decide(MusicTranscodeService.ProbedCodec(file), clientCodecs);
        if (HttpMethods.IsGet(Request.Method)) NoteListening(principal, id, item.DurationSeconds, file, delivery, clientCodecs);
        if (delivery != MusicDelivery.Original) return await TranscodedAsync(file, delivery);

        FileStream stream;
        try
        {
            stream = new FileStream(file.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 64 * 1024,
                                    FileOptions.Asynchronous | FileOptions.SequentialScan);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Unavailable();
        }
        // Lease the source for as long as the response reads it.
        Response.RegisterForDispose(_leases.Acquire(file.Path, file.Size, file.Mtime));

        var length = stream.Length;
        if (!RangeSatisfiable(Request.Headers.Range.ToString(), length))
        {
            await stream.DisposeAsync();
            Response.Headers.ContentRange = "bytes */" + length.ToString(CultureInfo.InvariantCulture);
            return MediaApiError.Result(StatusCodes.Status416RangeNotSatisfiable, MediaApiErrorCodes.BadRequest, "The requested range is outside the file.");
        }

        Response.Headers.CacheControl = "no-store";
        var modified = new DateTimeOffset(new DateTime(file.Mtime, DateTimeKind.Utc));
        var etag     = new EntityTagHeaderValue("\"f" + file.Id.ToString(CultureInfo.InvariantCulture) + "-" + file.Size.ToString(CultureInfo.InvariantCulture)
                                                + "-" + file.Mtime.ToString(CultureInfo.InvariantCulture) + "\"");
        return File(stream, AudioContentType(file.Container, file.Path), modified, etag, enableRangeProcessing: true);
    }

    /// <summary>
    ///     Tells the control panel's "Now playing" what this device streams and how (its names are the control panel's to read:
    ///     nothing more is read here).
    /// </summary>
    private void NoteListening(PlayerPrincipal principal, int trackId, double? durationSeconds, LibraryFile file, MusicDelivery delivery, string[]? clientCodecs)
    {
        if (_listening == null || principal.DeviceId <= 0) return;
        _listening.Streamed(principal.UserId, principal.DeviceId, new MusicTrackNames(trackId, "", null, null, durationSeconds), file, delivery, clientCodecs,
                            delivery == MusicDelivery.Aac ? _music.AacBitrate : null);
    }

    /// <summary>
    ///     Serves the cached FLAC/AAC transcode of a track (made on first request; concurrent requests share one run). The
    ///     output is pinned in the cache while the response reads it.
    /// </summary>
    private async Task<IActionResult> TranscodedAsync(LibraryFile file, MusicDelivery delivery)
    {
        if (!System.IO.File.Exists(file.Path)) return Unavailable();
        string path;
        try
        {
            path = await _music.GetAsync(file, delivery, HttpContext.RequestAborted);
        }
        catch (OperationCanceledException) when (HttpContext.RequestAborted.IsCancellationRequested)
        {
            return new EmptyResult();
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or OperationCanceledException or MusicTranscodeBusyException)
        {
            return MediaApiError.Result(StatusCodes.Status503ServiceUnavailable, MediaApiErrorCodes.Capacity,
                                        "This track could not be converted for this device right now.", 10);
        }

        var pin = _music.Pin(path);
        FileStream stream;
        try
        {
            stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 64 * 1024,
                                    FileOptions.Asynchronous | FileOptions.SequentialScan);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            pin.Dispose();
            return MediaApiError.Result(StatusCodes.Status503ServiceUnavailable, MediaApiErrorCodes.Capacity, "Try again in a moment.", 2);
        }
        Response.RegisterForDispose(pin);
        var length = stream.Length;
        if (!RangeSatisfiable(Request.Headers.Range.ToString(), length))
        {
            await stream.DisposeAsync();
            Response.Headers.ContentRange = "bytes */" + length.ToString(CultureInfo.InvariantCulture);
            return MediaApiError.Result(StatusCodes.Status416RangeNotSatisfiable, MediaApiErrorCodes.BadRequest, "The requested range is outside the file.");
        }
        Response.Headers.CacheControl = "no-store";
        var suffix = delivery == MusicDelivery.Flac ? "flac" : "aac";
        var etag   = new EntityTagHeaderValue("\"t" + file.Id.ToString(CultureInfo.InvariantCulture) + "-" + file.Size.ToString(CultureInfo.InvariantCulture)
                                              + "-" + file.Mtime.ToString(CultureInfo.InvariantCulture) + "-" + suffix + "\"");
        return File(stream, MusicTranscodeService.ContentType(delivery), new DateTimeOffset(new DateTime(file.Mtime, DateTimeKind.Utc)), etag,
                    enableRangeProcessing: true);
    }

    /******************************************************************
     *  Artwork
     ******************************************************************/

    /// <summary>
    ///     The image for <paramref name="key"/> at width <paramref name="w"/> (32, 92, 185, 342, 500, 780, 1280, 1920, 2560,
    ///     3840; omitted = the largest the original covers; never enlarged). WebP, or PNG for transparency.
    /// </summary>
    /// <param name="key"> The URL token from a response (64 lower-case hex; the contract's <c>{key}</c>, not a content key). </param>
    /// <param name="w"> Requested width. </param>
    [HttpGet("artwork/{key}")]
    public async Task<IActionResult> Artwork(string key, [FromQuery] string? w)
    {
        // Creating a context opens no connection: it only names the database whose secret the tokens use.
        var token = key;
        string contentKey;
        await using (var db = await _contextFactory.CreateDbContextAsync(HttpContext.RequestAborted))
            if (!PlayerArtworkTokens.For(db).TryResolve(token, out contentKey)) return MediaApiError.NotFound("Artwork not found.");
        int? width = null;
        if (w != null)
        {
            if (!int.TryParse(w, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) || !ArtworkKeys.IsAllowedWidth(parsed))
                return MediaApiError.BadRequest($"w must be one of {string.Join(", ", ArtworkKeys.Widths)}.");
            width = parsed;
        }

        var variant = await _artwork.OpenVariantAsync(contentKey, width, HttpContext.RequestAborted);
        var cacheControl = ArtworkCacheControl;
        if (variant == null)
        {
            // Not a shared-family token of a stored picture — a private-family one (a resume frame: one profile's
            // picture) is served, but never kept by a cache.
            await using (var db = await _contextFactory.CreateDbContextAsync(HttpContext.RequestAborted))
                if (!PlayerArtworkTokens.For(db).TryResolvePrivate(token, out contentKey)) return MediaApiError.NotFound("Artwork not found.");
            variant = await _artwork.OpenVariantAsync(contentKey, width, HttpContext.RequestAborted);
            if (variant == null) return MediaApiError.NotFound("Artwork not found.");
            cacheControl = PrivateArtworkCacheControl;
        }
        Response.Headers.CacheControl = variant.Substitute && cacheControl == ArtworkCacheControl ? SubstituteArtworkCacheControl : cacheControl;
        return File(variant.Stream, variant.ContentType, lastModified: null,
                    entityTag: new EntityTagHeaderValue(variant.ETag.Replace(contentKey, token, StringComparison.Ordinal)));
    }

    /******************************************************************
     *  Trickplay sheets
     ******************************************************************/

    /// <summary>
    ///     A trickplay sheet (JPEG) by its key from a session manifest or a Continue reference: no database and no policy query —
    ///     the key is unguessable and only ever appears in responses the profile may see. Immutable
    ///     (<c>Cache-Control: private, max-age=31536000, immutable</c>, <c>ETag "&lt;key&gt;"</c>); one byte range at most
    ///     (unsatisfiable → <c>416</c>; malformed or several → the whole sheet). An unknown, malformed or upper-case key → <c>404</c>.
    /// </summary>
    /// <param name="key"> The sheet key (64 lower-case hex). </param>
    [HttpGet("trickplay/{key}.jpg")]
    [HttpHead("trickplay/{key}.jpg")]
    public IActionResult TrickplaySheet(string key)
    {
        if (_trickplay == null || !Snacks.MediaServer.Playback.Extras.TrickplayLayout.IsKey(key)) return MediaApiError.NotFound("Thumbnails not found.");
        FileStream stream;
        try
        {
            stream = new FileStream(_trickplay.SheetPath(key), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 64 * 1024,
                                    FileOptions.Asynchronous);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return MediaApiError.NotFound("Thumbnails not found.");
        }
        if (!RangeSatisfiable(Request.Headers.Range.ToString(), stream.Length))
        {
            var length = stream.Length;
            stream.Dispose();
            Response.Headers.ContentRange = "bytes */" + length.ToString(CultureInfo.InvariantCulture);
            return MediaApiError.Result(StatusCodes.Status416RangeNotSatisfiable, MediaApiErrorCodes.BadRequest, "The requested range is outside the image.");
        }
        Response.Headers.CacheControl = ArtworkCacheControl;
        return File(stream, "image/jpeg", lastModified: null, entityTag: new EntityTagHeaderValue("\"" + key + "\""), enableRangeProcessing: true);
    }

    /******************************************************************
     *  Motion previews
     ******************************************************************/

    /// <summary>
    ///     A motion preview (silent H.264 MP4) by its key from a <c>/home</c> card: no database and no policy query — the key is
    ///     the base64url form of a random per-asset key and only ever appears in responses the profile may see.
    ///     Immutable (<c>Cache-Control: private, max-age=31536000, immutable</c>, <c>ETag "&lt;key&gt;"</c>); one byte range at most
    ///     (unsatisfiable → <c>416</c>; malformed or several → the whole file). A key that is not exactly 43 characters of
    ///     base64url in canonical form, or names no file → <c>404</c>.
    /// </summary>
    /// <param name="key"> The preview key (43 base64url characters). </param>
    [HttpGet("previews/{key}.mp4")]
    [HttpHead("previews/{key}.mp4")]
    public IActionResult Preview(string key)
    {
        if (_previews == null || !Snacks.MediaServer.Playback.Extras.PreviewGenerator.TryResolve(key, out var urlKey)) return MediaApiError.NotFound("Preview not found.");
        FileStream stream;
        try
        {
            stream = new FileStream(_previews.PreviewPath(urlKey), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 64 * 1024,
                                    FileOptions.Asynchronous);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return MediaApiError.NotFound("Preview not found.");
        }
        if (!RangeSatisfiable(Request.Headers.Range.ToString(), stream.Length))
        {
            var length = stream.Length;
            stream.Dispose();
            Response.Headers.ContentRange = "bytes */" + length.ToString(CultureInfo.InvariantCulture);
            return MediaApiError.Result(StatusCodes.Status416RangeNotSatisfiable, MediaApiErrorCodes.BadRequest, "The requested range is outside the preview.");
        }
        Response.Headers.CacheControl = ArtworkCacheControl;
        return File(stream, "video/mp4", lastModified: null, entityTag: new EntityTagHeaderValue("\"" + key + "\""), enableRangeProcessing: true);
    }

    /******************************************************************
     *  Helpers
     ******************************************************************/

    private static IActionResult Unavailable()
        => MediaApiError.Result(StatusCodes.Status409Conflict, MediaApiErrorCodes.MediaUnavailable, "The file for this track is missing or offline.");

    /// <summary>
    ///     <see langword="false"/> only for a single, well-formed byte range that cannot be served from a file of
    ///     <paramref name="length"/> bytes (answered as <c>416</c> in the envelope); anything else is left to the framework
    ///     (malformed or multi-range headers are ignored and the whole file is sent).
    /// </summary>
    internal static bool RangeSatisfiable(string header, long length)
    {
        if (string.IsNullOrWhiteSpace(header) || !header.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase)) return true;
        var spec = header[6..].Trim();
        if (spec.Contains(',')) return true;
        var dash = spec.IndexOf('-');
        if (dash < 0) return true;
        var startText = spec[..dash].Trim();
        var endText   = spec[(dash + 1)..].Trim();
        if (startText.Length == 0)
            return !long.TryParse(endText, NumberStyles.None, CultureInfo.InvariantCulture, out var suffix) || (suffix > 0 && length > 0);
        if (!long.TryParse(startText, NumberStyles.None, CultureInfo.InvariantCulture, out var start)) return true;
        if (endText.Length > 0 && long.TryParse(endText, NumberStyles.None, CultureInfo.InvariantCulture, out var end) && end < start) return true;
        return start < length;
    }

    /// <summary> The audio MIME type of a file from its probed container (else its extension); never a guess at video. </summary>
    internal static string AudioContentType(string? container, string path)
    {
        var name = (container ?? "").ToLowerInvariant();
        var extension = Path.GetExtension(path).ToLowerInvariant();
        if (name.Contains("flac") || extension == ".flac") return "audio/flac";
        if (name == "mp3" || extension == ".mp3") return "audio/mpeg";
        if (name is "mov" or "mp4" or "m4a" or "3gp" or "3g2" or "mj2" || name.StartsWith("mov,", StringComparison.Ordinal)
            || extension is ".m4a" or ".m4b" or ".mp4" or ".aac" && name != "aac") return "audio/mp4";
        if (name == "aac" || extension == ".aac") return "audio/aac";
        if (name == "ogg" || extension is ".ogg" or ".oga" or ".opus") return "audio/ogg";
        if (name is "webm" or "matroska" || extension is ".webm" or ".mka") return name == "webm" || extension == ".webm" ? "audio/webm" : "audio/x-matroska";
        if (name == "wav" || extension == ".wav") return "audio/wav";
        if (name == "aiff" || extension is ".aif" or ".aiff") return "audio/aiff";
        return "application/octet-stream";
    }
}
