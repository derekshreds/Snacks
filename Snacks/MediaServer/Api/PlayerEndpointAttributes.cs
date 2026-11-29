using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Snacks.MediaServer.Accounts;
using Snacks.Services;

namespace Snacks.MediaServer.Api;

/// <summary>
///     Marks a controller as part of the player API (<c>/api/media/v1</c>). Its endpoints are
///     authenticated by <see cref="PlayerRequestGate"/> (via <see cref="IPlayerEndpointMetadata"/>),
///     never by the control-panel login, and every error they produce — invalid input and unhandled
///     exceptions included — uses the contract envelope. Player controllers must not carry
///     <c>[ApiController]</c> (its automatic 400 is a ProblemDetails body); bind bodies with
///     <c>[FromBody]</c> explicitly. Each action additionally declares exactly one
///     <see cref="PlayerAuthAttribute"/>.
/// </summary>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = false, Inherited = true)]
public sealed class PlayerEndpointAttribute : Attribute, IPlayerEndpointMetadata, IAsyncActionFilter, IExceptionFilter, IAsyncAlwaysRunResultFilter
{
    /// <summary> Rejects invalid model state with <c>400 bad_request</c> before the action runs. </summary>
    /// <param name="context"> The action context. </param>
    /// <param name="next"> The rest of the action pipeline. </param>
    public Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
        => MediaApiFilters.RejectInvalidModelStateAsync(context, next);

    /// <summary>
    ///     Gives framework status-code results (e.g. MVC's bare 415) the envelope. A JSON body whose action set no
    ///     <c>Cache-Control</c> is sent <c>private, no-store</c> — one profile's <c>/me</c>, history, search or children are never
    ///     kept by any cache (a shared one, or a client's URL-keyed one across profiles). Files (artwork, trickplay sheets,
    ///     previews, segments) and responses that chose their own caching (<c>private, no-cache</c> with an ETag) keep theirs.
    /// </summary>
    /// <param name="context"> The result context. </param>
    /// <param name="next"> The rest of the result pipeline. </param>
    public Task OnResultExecutionAsync(ResultExecutingContext context, ResultExecutionDelegate next)
    {
        if (context.Result is ObjectResult or JsonResult && !context.HttpContext.Response.Headers.ContainsKey("Cache-Control"))
            context.HttpContext.Response.Headers.CacheControl = PrivateNoStore;
        return MediaApiFilters.RewriteStatusCodeResultAsync(context, next);
    }

    /// <summary> <c>Cache-Control</c> of a player JSON response that chose none. </summary>
    public const string PrivateNoStore = "private, no-store";

    /// <summary> Converts unhandled exceptions into <c>500 server_error</c>. </summary>
    /// <param name="context"> The exception context. </param>
    public void OnException(ExceptionContext context) => MediaApiFilters.HandleException(context);
}

/// <summary>
///     Declares the authentication class of a player endpoint. Exactly one must apply to every
///     action under <c>/api/media/v1</c> (put it on the action, or on the controller when every
///     action shares it — never both); a missing declaration is treated as
///     <see cref="PlayerAuthClass.Access"/> (fail closed) and fails the endpoint-metadata test.
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, AllowMultiple = false, Inherited = true)]
public sealed class PlayerAuthAttribute : Attribute
{
    /// <summary> Declares the authentication class. </summary>
    /// <param name="authClass"> Anonymous, device (refresh token) or access (access token). </param>
    public PlayerAuthAttribute(PlayerAuthClass authClass) => AuthClass = authClass;

    /// <summary> The declared authentication class. </summary>
    public PlayerAuthClass AuthClass { get; }
}

/// <summary> Filter helpers shared by the player and media-server admin controller attributes. </summary>
internal static class MediaApiFilters
{
    /// <summary> Short-circuits with <c>400 bad_request</c> when model binding/validation failed. </summary>
    public static async Task RejectInvalidModelStateAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        if (!context.ModelState.IsValid)
        {
            var problems = context.ModelState
                .Where(entry => entry.Value?.Errors.Count > 0)
                .Select(entry => string.IsNullOrEmpty(entry.Key) || entry.Key.StartsWith('$')
                    ? "The request body is not valid JSON for this endpoint."
                    : $"'{entry.Key}' is invalid.")
                .Distinct()
                .Take(5);
            context.Result = MediaApiError.BadRequest(string.Join(" ", problems));
            return;
        }
        await next();
    }

    /// <summary>
    ///     Replaces a body-less status-code result (status ≥ 400) with the envelope, keeping the status.
    ///     Such results come from MVC itself — e.g. <c>UnsupportedContentTypeFilter</c> (order -3000, ahead
    ///     of these attributes) answers a body in an unsupported <c>Content-Type</c> with a bare 415 — or
    ///     from a stray <c>NotFound()</c>/<c>BadRequest()</c>. Run as an always-run result filter so it also
    ///     sees short-circuited results.
    /// </summary>
    public static Task RewriteStatusCodeResultAsync(ResultExecutingContext context, ResultExecutionDelegate next)
    {
        if (context.Result is StatusCodeResult { StatusCode: >= 400 } plain)
            context.Result = EnvelopeFor(plain.StatusCode);
        return next();
    }

    /// <summary> The envelope for a bare status code. </summary>
    internal static IActionResult EnvelopeFor(int statusCode) => statusCode switch
    {
        StatusCodes.Status401Unauthorized => MediaApiError.Result(statusCode, MediaApiErrorCodes.Unauthorized, "Sign-in is required."),
        StatusCodes.Status403Forbidden    => MediaApiError.Result(statusCode, MediaApiErrorCodes.Forbidden, "This request is not allowed."),
        StatusCodes.Status404NotFound     => MediaApiError.NotFound(),
        StatusCodes.Status415UnsupportedMediaType => MediaApiError.Result(statusCode, MediaApiErrorCodes.UnsupportedMediaType,
                                                         "Send the request body as JSON (Content-Type: application/json)."),
        >= StatusCodes.Status500InternalServerError => MediaApiError.Result(statusCode, MediaApiErrorCodes.ServerError,
                                                         "The server could not complete the request."),
        _ => MediaApiError.Result(statusCode, MediaApiErrorCodes.BadRequest, "The request could not be processed."),
    };

    /// <summary> Logs an unhandled exception and answers <c>500 server_error</c> in the envelope. </summary>
    public static void HandleException(ExceptionContext context)
    {
        if (context.ExceptionHandled) return;
        if (context.Exception is OperationCanceledException && context.HttpContext.RequestAborted.IsCancellationRequested)
        {
            context.ExceptionHandled = true;
            context.Result           = new EmptyResult();
            return;
        }

        // A body Kestrel rejected while model binding read it is the client's fault, answered with its own status: over the route's size
        // limit (a chunked one, cut off) 413; too slow — below Kestrel's minimum body data rate past its
        // grace period, a stalled uplink — 408; any other rejection of the request's framing or body 400. Never a 500 and never an Error:
        // logged at Debug.
        for (var current = context.Exception; current != null; current = current.InnerException)
        {
            if (current is not BadHttpRequestException rejected) continue;
            var (status, message) = rejected.StatusCode switch
            {
                StatusCodes.Status413PayloadTooLarge => (StatusCodes.Status413PayloadTooLarge, "The request body is too large."),
                StatusCodes.Status408RequestTimeout  => (StatusCodes.Status408RequestTimeout, "The request body did not arrive in time."),
                _                                    => (StatusCodes.Status400BadRequest, "The request body could not be read."),
            };
            Log.Debug("Media server: {Path}: the request was rejected while its body was read ({Status}): {Reason}",
                      context.HttpContext.Request.Path.Value, status, rejected.Message);
            context.Result = MediaApiError.Result(status, MediaApiErrorCodes.BadRequest, message);
            context.ExceptionHandled = true;
            return;
        }

        Log.Error(context.Exception, "Media server: unhandled error in {Path}", context.HttpContext.Request.Path.Value);
        context.Result = MediaApiError.Result(
            StatusCodes.Status500InternalServerError, MediaApiErrorCodes.ServerError,
            "The server could not complete the request.");
        context.ExceptionHandled = true;
    }
}

/// <summary>
///     Names the <c>Server-Timing</c> metric a player endpoint's answers carry (the session create's
///     <c>create</c>). <see cref="PlayerRequestGate"/> starts the clock as the request reaches it and writes the header as the answer starts,
///     so <b>every</b> answer of the endpoint carries it — the gate's own (<c>404 server_disabled</c>, <c>403</c>, <c>413</c>,
///     <c>401</c>), a body that does not bind (<c>400</c>), and every status of the action. The value is the server's own time in
///     milliseconds; nothing else (no id, no profile).
/// </summary>
[AttributeUsage(AttributeTargets.Method, AllowMultiple = false, Inherited = true)]
public sealed class ServerTimingAttribute : Attribute
{
    /// <summary> Names the metric. </summary>
    /// <param name="metric"> The <c>Server-Timing</c> metric name (a token: <c>create</c>). </param>
    public ServerTimingAttribute(string metric) => Metric = metric;

    /// <summary> The metric name. </summary>
    public string Metric { get; }

    /// <summary> The header's name. </summary>
    public const string HeaderName = "Server-Timing";

    /// <summary> Starts timing <paramref name="context"/>'s answer: the header is written when the answer starts, whatever its status. </summary>
    /// <param name="context"> The request. </param>
    /// <param name="metric"> The metric name. </param>
    public static void Begin(HttpContext context, string metric)
    {
        ArgumentNullException.ThrowIfNull(context);
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        context.Response.OnStarting(() =>
        {
            context.Response.Headers[HeaderName] = Value(metric, System.Diagnostics.Stopwatch.GetElapsedTime(started));
            return Task.CompletedTask;
        });
    }

    /// <summary> <c>{metric};dur={milliseconds, one decimal, invariant}</c>. </summary>
    /// <param name="metric"> The metric name. </param>
    /// <param name="elapsed"> The server's time. </param>
    public static string Value(string metric, TimeSpan elapsed)
        => metric + ";dur=" + elapsed.TotalMilliseconds.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture);
}
