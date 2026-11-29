using System.Text.Json;
using Microsoft.AspNetCore.Mvc;

namespace Snacks.MediaServer;

/// <summary>
///     Error codes of the player API contract, also used by the media-server
///     admin API. Every non-2xx response under <c>/api/media/v1</c> carries one of them in the
///     <see cref="MediaApiError"/> envelope.
/// </summary>
public static class MediaApiErrorCodes
{
    /// <summary> 400 — malformed or invalid request. </summary>
    public const string BadRequest = "bad_request";

    /// <summary> 400 — admin APIs only: the change needs control-panel sign-in to be enabled first. </summary>
    public const string AdminAuthRequired = "admin_auth_required";

    /// <summary> 401 — missing, invalid, expired or revoked player token. </summary>
    public const string Unauthorized = "unauthorized";

    /// <summary> 403 — the profile needs its PIN. </summary>
    public const string PinRequired = "pin_required";

    /// <summary> 403 — wrong PIN (+ <c>retryAfterSeconds</c>). </summary>
    public const string PinInvalid = "pin_invalid";

    /// <summary> 403 — non-content authorization failure (e.g. remote player not allowed). </summary>
    public const string Forbidden = "forbidden";

    /// <summary> 404 — unknown route or item (restricted content is always reported as not found). </summary>
    public const string NotFound = "not_found";

    /// <summary> 404 — the media server is turned off (or this is a cluster worker node). </summary>
    public const string ServerDisabled = "server_disabled";

    /// <summary> 409 — the account already has the maximum number of devices. </summary>
    public const string DeviceLimit = "device_limit";

    /// <summary> 409 — the file is missing or offline. </summary>
    public const string MediaUnavailable = "media_unavailable";

    /// <summary> 409 — the file changed underneath the session. </summary>
    public const string SourceChanged = "source_changed";

    /// <summary> 429 — too many concurrent streams for the account. </summary>
    public const string StreamLimit = "stream_limit";

    /// <summary>
    ///     429 — too many failed sign-in attempts from this address or for this username (+ <c>retryAfterSeconds</c>).
    ///     Failed PIN attempts use <see cref="PinInvalid"/> instead.
    /// </summary>
    public const string TooManyAttempts = "too_many_attempts";

    /// <summary> 503 — no transcode capacity right now (+ <c>retryAfterSeconds</c>). </summary>
    public const string Capacity = "capacity";

    /// <summary> 410 — the playback session expired. </summary>
    public const string SessionExpired = "session_expired";

    /// <summary> 422 — Dolby Vision profile 5 cannot be played on this server/client. </summary>
    public const string DolbyVisionP5Unsupported = "dolby_vision_p5_unsupported";

    /// <summary> 422 — HDR source, SDR display and no tone mapper on this server. </summary>
    public const string HdrToneMapUnavailable = "hdr_tonemap_unavailable";

    /// <summary> 422 — a transcode is needed and this server has no H.264 encoder. </summary>
    public const string TranscodeUnavailable = "transcode_unavailable";

    /// <summary> 422 — the version has no playable video stream. </summary>
    public const string NoVideo = "no_video";

    /// <summary>
    ///     422 — the selected image subtitle cannot be burned in (VobSub/DVB, or no <c>overlay</c> filter); the session plays
    ///     with a text track or none instead.
    /// </summary>
    public const string SubtitleBurnInUnavailable = "subtitle_burnin_unavailable";

    /// <summary> 500 — unexpected server failure. </summary>
    public const string ServerError = "server_error";

    /// <summary>
    ///     415 — the request body's <c>Content-Type</c> or <c>Content-Encoding</c> is not accepted.
    ///     Equal to the transcoder's <see cref="Services.PlayerApiErrorResponse.UnsupportedMediaTypeCode"/>,
    ///     which the pre-routing encoding guard writes.
    /// </summary>
    public const string UnsupportedMediaType = Services.PlayerApiErrorResponse.UnsupportedMediaTypeCode;
}

/// <summary>
///     The contract error envelope: <c>{ "error": "&lt;code&gt;", "message": "&lt;sentence&gt;",
///     "retryAfterSeconds"?: n, … }</c>. Use <see cref="Result"/> from controllers and
///     <see cref="WriteAsync"/> from middleware so both produce identical JSON.
/// </summary>
public static class MediaApiError
{
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    /// <summary> Builds the envelope body. </summary>
    /// <param name="code"> One of <see cref="MediaApiErrorCodes"/>. </param>
    /// <param name="message"> A human-readable sentence. </param>
    /// <param name="retryAfterSeconds"> Optional retry hint. </param>
    /// <param name="extra"> Optional additional members (camelCase keys), e.g. <c>mergedInto</c>. </param>
    public static Dictionary<string, object?> Body(
        string code, string message, int? retryAfterSeconds = null, IReadOnlyDictionary<string, object?>? extra = null)
    {
        var body = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["error"]   = code,
            ["message"] = message,
        };
        if (retryAfterSeconds is { } retry) body["retryAfterSeconds"] = retry;
        if (extra != null)
            foreach (var (key, value) in extra)
                body.TryAdd(key, value);
        return body;
    }

    /// <summary> MVC result carrying the envelope with <paramref name="statusCode"/>. </summary>
    /// <param name="statusCode"> HTTP status. </param>
    /// <param name="code"> One of <see cref="MediaApiErrorCodes"/>. </param>
    /// <param name="message"> A human-readable sentence. </param>
    /// <param name="retryAfterSeconds"> Optional retry hint (also sent as <c>Retry-After</c>). </param>
    /// <param name="extra"> Optional additional members. </param>
    public static IActionResult Result(
        int statusCode, string code, string message, int? retryAfterSeconds = null, IReadOnlyDictionary<string, object?>? extra = null)
        => new MediaApiErrorResult(statusCode, Body(code, message, retryAfterSeconds, extra), retryAfterSeconds);

    /// <summary> Writes the envelope directly to the response (middleware use). </summary>
    /// <param name="context"> The HTTP context. </param>
    /// <param name="statusCode"> HTTP status. </param>
    /// <param name="code"> One of <see cref="MediaApiErrorCodes"/>. </param>
    /// <param name="message"> A human-readable sentence. </param>
    /// <param name="retryAfterSeconds"> Optional retry hint (also sent as <c>Retry-After</c>). </param>
    public static Task WriteAsync(HttpContext context, int statusCode, string code, string message, int? retryAfterSeconds = null)
    {
        ArgumentNullException.ThrowIfNull(context);
        context.Response.StatusCode = statusCode;
        context.Response.Headers.CacheControl = "no-store";
        if (retryAfterSeconds is { } retry) context.Response.Headers.RetryAfter = retry.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (statusCode == StatusCodes.Status401Unauthorized) context.Response.Headers.WWWAuthenticate = "Bearer";
        return context.Response.WriteAsJsonAsync(Body(code, message, retryAfterSeconds), JsonOptions);
    }

    /******************************************************************
     *  Common Errors
     ******************************************************************/

    /// <summary> 404 <c>server_disabled</c>. </summary>
    public const string ServerDisabledMessage = "The media server is turned off on this Snacks server.";

    /// <summary> 404 <c>not_found</c> result. </summary>
    /// <param name="message"> Optional message. </param>
    public static IActionResult NotFound(string message = "Not found.")
        => Result(StatusCodes.Status404NotFound, MediaApiErrorCodes.NotFound, message);

    /// <summary> 400 <c>bad_request</c> result. </summary>
    /// <param name="message"> What is wrong with the request. </param>
    public static IActionResult BadRequest(string message)
        => Result(StatusCodes.Status400BadRequest, MediaApiErrorCodes.BadRequest, message);

    /// <summary> 404 <c>server_disabled</c> result. </summary>
    public static IActionResult ServerDisabled()
        => Result(StatusCodes.Status404NotFound, MediaApiErrorCodes.ServerDisabled, ServerDisabledMessage);

    /// <summary> MVC result type behind <see cref="Result"/>: JSON envelope plus contract headers. </summary>
    private sealed class MediaApiErrorResult : ObjectResult
    {
        private readonly int? _retryAfterSeconds;

        public MediaApiErrorResult(int statusCode, object body, int? retryAfterSeconds) : base(body)
        {
            StatusCode          = statusCode;
            _retryAfterSeconds  = retryAfterSeconds;
            ContentTypes.Add("application/json");
        }

        public override Task ExecuteResultAsync(ActionContext context)
        {
            var headers = context.HttpContext.Response.Headers;
            headers.CacheControl = "no-store";
            if (_retryAfterSeconds is { } retry) headers.RetryAfter = retry.ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (StatusCode == StatusCodes.Status401Unauthorized) headers.WWWAuthenticate = "Bearer";
            return base.ExecuteResultAsync(context);
        }
    }
}
