namespace Snacks.Services;

/// <summary>
///     Endpoint metadata marking a route whose authentication is owned by the player gate
///     (<see cref="IPlayerRequestGate"/>) instead of the control-panel login. Applied by the
///     optional media server to its <c>/api/media/v1</c> controllers. <see cref="AuthMiddleware"/>
///     reads it from the routed endpoint (routing runs before the middleware), never from the path.
/// </summary>
public interface IPlayerEndpointMetadata
{
}

/// <summary>
///     Authenticates requests to player endpoints. Owned by the transcoder so
///     <see cref="AuthMiddleware"/> has no dependency on the media server, which implements it.
/// </summary>
public interface IPlayerRequestGate
{
    /// <summary>
    ///     Handles a request to an endpoint carrying <see cref="IPlayerEndpointMetadata"/> completely:
    ///     either writes an error response or authenticates the player and invokes <paramref name="next"/>.
    ///     Must never fall back to cookie, API-key or local-network admin access.
    /// </summary>
    /// <param name="context"> The request. </param>
    /// <param name="next"> The rest of the pipeline (the endpoint). </param>
    Task HandleAsync(HttpContext context, RequestDelegate next);

    /// <summary>
    ///     Called for every request to a non-player endpoint. When the request presents a player
    ///     credential, writes a 403 response and returns <see langword="true"/>: player tokens never
    ///     act as administrator credentials, not even on an install where the local network needs
    ///     no login.
    /// </summary>
    /// <param name="context"> The request. </param>
    /// <returns> <see langword="true"/> when the request was rejected and the response written. </returns>
    Task<bool> RejectPlayerCredentialAsync(HttpContext context);
}

/// <summary>
///     Writes the player API error envelope (<c>{ "error": "&lt;code&gt;", "message": "&lt;sentence&gt;" }</c>,
///     <c>Cache-Control: no-store</c>) from transcoder middleware that runs before routing, such as
///     <see cref="RequestEncodingGuard"/>. Every response under <c>/api/media/v1</c> must use that
///     envelope; the media server writes the same shape for its own errors. Kept here so transcoder
///     code never references the optional module.
/// </summary>
public static class PlayerApiErrorResponse
{
    /// <summary> Path prefix of the player API. </summary>
    public const string PlayerApiPath = "/api/media/v1";

    /// <summary> Envelope code for a request body in a type or encoding the server does not accept (415). </summary>
    public const string UnsupportedMediaTypeCode = "unsupported_media_type";

    /// <summary> Whether <paramref name="path"/> is under the player API. </summary>
    /// <param name="path"> Request path. </param>
    public static bool IsPlayerApiPath(PathString path)
        => path.StartsWithSegments(PlayerApiPath, StringComparison.OrdinalIgnoreCase);

    /// <summary> Writes the envelope with <paramref name="statusCode"/>. </summary>
    /// <param name="context"> The request. </param>
    /// <param name="statusCode"> HTTP status. </param>
    /// <param name="code"> Envelope error code. </param>
    /// <param name="message"> A human-readable sentence. </param>
    public static Task WriteAsync(HttpContext context, int statusCode, string code, string message)
    {
        ArgumentNullException.ThrowIfNull(context);
        context.Response.StatusCode           = statusCode;
        context.Response.Headers.CacheControl = "no-store";
        return context.Response.WriteAsJsonAsync(new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["error"]   = code,
            ["message"] = message,
        });
    }
}
