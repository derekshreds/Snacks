using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Snacks.MediaServer.Api;

namespace Snacks.MediaServer.Admin;

/// <summary>
///     Marks a media-server administration controller or action (<c>/api/media-server/…</c> APIs and
///     the <c>/media-server…</c> pages). These are ordinary control-panel endpoints: the transcoder's
///     <see cref="Services.AuthMiddleware"/> authenticates them (session cookie, API key, or local
///     network when no login is configured) and player tokens are refused there. The attribute adds:
///     <list type="bullet">
///         <item>a feature gate — while the media server is off, endpoints answer <c>404 server_disabled</c>
///               (pages: plain 404) unless <see cref="RequireEnabled"/> is <see langword="false"/>
///               (the settings/status endpoints and the overview page, which must work while off);</item>
///         <item>the contract error envelope for invalid input, unhandled exceptions and body-less
///               framework results such as MVC's 415 for an unsupported <c>Content-Type</c>
///               (do not add <c>[ApiController]</c>; bind bodies with <c>[FromBody]</c>).</item>
///         <item>A cross-site request guard: an API request with an unsafe method (anything but GET, HEAD,
///               OPTIONS, TRACE) must carry <c>X-Requested-With: XMLHttpRequest</c>, a JSON <c>Content-Type</c>, an
///               <c>X-Api-Key</c> or an <c>Authorization</c> header, else <c>403 forbidden</c>. A web page on another origin cannot
///               send any of them without a CORS preflight this server never grants, so while control-panel sign-in is off (the
///               local network is trusted) a page in a LAN user's browser still cannot post to these routes. The control panel's
///               script sends <c>X-Requested-With</c>; automation sends its API key. Checked as an action filter: after the
///               feature gate (module-off answers are unchanged) and after MVC's 415 for a body in another content type (a
///               JSON-bound action already refuses what a form could send).</item>
///     </list>
///     The endpoint-metadata test requires it on every <c>/api/media-server</c> endpoint and every
///     controller in <c>Snacks.MediaServer</c> that is not a <see cref="PlayerEndpointAttribute"/> controller.
///     When applied to both a controller and an action, the action's instance decides.
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, AllowMultiple = false, Inherited = true)]
public sealed class MediaServerAdminAttribute : Attribute, IAsyncResourceFilter, IAsyncActionFilter, IExceptionFilter, IAsyncAlwaysRunResultFilter
{
    /// <summary> Whether the endpoint answers only while the media server is enabled (default <see langword="true"/>). </summary>
    public bool RequireEnabled { get; set; } = true;

    /// <summary> Message of the cross-site request guard's <c>403</c>. </summary>
    public const string CrossSiteMessage =
        "This request must come from the control panel (X-Requested-With: XMLHttpRequest), carry a JSON body, or use the API key.";

    /// <summary> Applies the feature gate. </summary>
    /// <param name="context"> The resource context. </param>
    /// <param name="next"> The rest of the pipeline. </param>
    public async Task OnResourceExecutionAsync(ResourceExecutingContext context, ResourceExecutionDelegate next)
    {
        if (IsEffective(context.ActionDescriptor.EndpointMetadata) && RequireEnabled)
        {
            var feature = context.HttpContext.RequestServices.GetRequiredService<MediaServerFeature>();
            if (!feature.IsEnabled)
            {
                context.Result = IsApiRequest(context.HttpContext)
                    ? MediaApiError.ServerDisabled()
                    : new NotFoundResult();
                return;
            }
        }
        await next();
    }

    /// <summary>
    ///     Whether <paramref name="request"/> could not have been sent by a cross-site page without a preflight: a safe method, or
    ///     a header such a page cannot set on a simple request (<c>X-Requested-With</c>, a JSON <c>Content-Type</c>,
    ///     <c>X-Api-Key</c>, <c>Authorization</c>).
    /// </summary>
    /// <param name="request"> The request. </param>
    internal static bool IsSameOriginCapable(HttpRequest request)
    {
        if (HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method) || HttpMethods.IsOptions(request.Method) || HttpMethods.IsTrace(request.Method))
            return true;
        var headers = request.Headers;
        foreach (var value in headers["X-Requested-With"])
            if (value != null && value.Split(',').Any(v => string.Equals(v.Trim(), "XMLHttpRequest", StringComparison.OrdinalIgnoreCase))) return true;
        if (headers.ContainsKey("X-Api-Key") || headers.ContainsKey("Authorization")) return true;
        var contentType = request.ContentType;
        if (string.IsNullOrEmpty(contentType)) return false;
        var mediaType = contentType.Split(';', 2)[0].Trim();
        return mediaType.Equals("application/json", StringComparison.OrdinalIgnoreCase)
               || (mediaType.StartsWith("application/", StringComparison.OrdinalIgnoreCase) && mediaType.EndsWith("+json", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary> Applies the cross-site request guard, then rejects invalid model state with <c>400 bad_request</c>. </summary>
    /// <param name="context"> The action context. </param>
    /// <param name="next"> The rest of the action pipeline. </param>
    public Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        if (!IsEffective(context.ActionDescriptor.EndpointMetadata) || !IsApiRequest(context.HttpContext)) return next();
        if (!IsSameOriginCapable(context.HttpContext.Request))
        {
            context.Result = MediaApiError.Result(StatusCodes.Status403Forbidden, MediaApiErrorCodes.Forbidden, CrossSiteMessage);
            return Task.CompletedTask;
        }
        return MediaApiFilters.RejectInvalidModelStateAsync(context, next);
    }

    /// <summary> Converts unhandled exceptions in admin APIs into <c>500 server_error</c>. </summary>
    /// <param name="context"> The exception context. </param>
    public void OnException(ExceptionContext context)
    {
        if (IsEffective(context.ActionDescriptor.EndpointMetadata) && IsApiRequest(context.HttpContext))
            MediaApiFilters.HandleException(context);
    }

    /// <summary>
    ///     Gives body-less framework results in admin APIs (MVC's bare 415 for an unsupported
    ///     <c>Content-Type</c>, a stray <c>NotFound()</c>) the envelope. Pages keep plain status codes.
    /// </summary>
    /// <param name="context"> The result context. </param>
    /// <param name="next"> The rest of the result pipeline. </param>
    public Task OnResultExecutionAsync(ResultExecutingContext context, ResultExecutionDelegate next)
        => IsEffective(context.ActionDescriptor.EndpointMetadata) && IsApiRequest(context.HttpContext)
            ? MediaApiFilters.RewriteStatusCodeResultAsync(context, next)
            : next();

    /// <summary> Only the most specific instance (action over controller) acts. </summary>
    private bool IsEffective(IList<object> metadata)
        => ReferenceEquals(metadata.OfType<MediaServerAdminAttribute>().LastOrDefault(), this);

    private static bool IsApiRequest(HttpContext context)
        => context.Request.Path.StartsWithSegments("/api", StringComparison.OrdinalIgnoreCase);
}
