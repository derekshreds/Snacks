using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.DependencyInjection;

namespace Snacks.MediaServer.Api.Playback;

/// <summary>
///     Stamps when a progress report's request began — on the session clock
///     (<see cref="Snacks.MediaServer.Playback.Sessions.PlaybackSessionManager.Now"/>, the clock a session's end is stamped on), as the
///     request reaches its resource filters: after its headers and its authentication, before model binding reads its body. The action
///     tells by it a report that was already sent when its session ended (its body arrived just after) from one sent after the end
///     (<see cref="PlaybackSessionService.ProgressOfEndedAsync"/>).
/// </summary>
/// <remarks> A resource filter: it runs before model binding (as <c>SettingsBodyAttribute</c>). No session service: no stamp. </remarks>
[AttributeUsage(AttributeTargets.Method)]
public sealed class ProgressStartAttribute : Attribute, IAsyncResourceFilter
{
    /// <summary> The <c>HttpContext.Items</c> key of the stamp (a <see cref="DateTime"/>, UTC, session clock). </summary>
    internal static readonly object Key = new();

    /// <summary> Stamps the request, then runs the rest of the pipeline. </summary>
    /// <param name="context"> The resource context. </param>
    /// <param name="next"> The rest of the pipeline. </param>
    public Task OnResourceExecutionAsync(ResourceExecutingContext context, ResourceExecutionDelegate next)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(next);
        if (context.HttpContext.RequestServices.GetService<PlaybackSessionService>() is { } service)
        {
            context.HttpContext.Items[Key] = service.Manager.Now;
            service.ProgressStarted?.Invoke();
        }
        return next();
    }

    /// <summary> The stamp of <paramref name="context"/>'s request, or null. </summary>
    /// <param name="context"> The request. </param>
    internal static DateTime? Of(HttpContext context) => context.Items.TryGetValue(Key, out var value) && value is DateTime began ? began : null;
}
