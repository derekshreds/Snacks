namespace Snacks.Services;

/// <summary>
///     Refuses request bodies that carry a <c>Content-Encoding</c> (anything but <c>identity</c>) with
///     <c>415 Unsupported Media Type</c>. Snacks never decompresses request bodies, so no current or
///     future middleware can hand client data to a decoder (Brotli: CVE-2026-111497).
///     <para>
///         The guard runs before routing. Requests under the player API (<c>/api/media/v1</c>) get the
///         player error envelope (<see cref="PlayerApiErrorResponse"/>), because every response there must
///         use it; every other path keeps the bare 415 the transcoder has always sent.
///     </para>
/// </summary>
public static class RequestEncodingGuard
{
    /// <summary> Sentence returned to player clients that sent an encoded body. </summary>
    public const string EncodedBodyMessage = "Request bodies must not be compressed; send them without a Content-Encoding.";

    /// <summary> Adds the guard to the pipeline (call before static files and routing). </summary>
    /// <param name="app"> The application builder. </param>
    public static IApplicationBuilder UseRequestEncodingGuard(this IApplicationBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        return app.Use((context, next) => InvokeAsync(context, next));
    }

    /// <summary> Runs the guard for one request. </summary>
    /// <param name="context"> The request. </param>
    /// <param name="next"> The rest of the pipeline, invoked only when the body is not encoded. </param>
    public static Task InvokeAsync(HttpContext context, Func<Task> next)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(next);

        var encoding = context.Request.Headers.ContentEncoding.ToString();
        if (encoding.Length == 0 || encoding.Equals("identity", StringComparison.OrdinalIgnoreCase))
            return next();

        if (PlayerApiErrorResponse.IsPlayerApiPath(context.Request.Path))
        {
            return PlayerApiErrorResponse.WriteAsync(
                context, StatusCodes.Status415UnsupportedMediaType,
                PlayerApiErrorResponse.UnsupportedMediaTypeCode, EncodedBodyMessage);
        }

        context.Response.StatusCode = StatusCodes.Status415UnsupportedMediaType;
        return Task.CompletedTask;
    }
}
