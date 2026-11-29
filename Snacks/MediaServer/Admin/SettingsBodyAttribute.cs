using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Mvc.Filters;

namespace Snacks.MediaServer.Admin;

/// <summary>
///     <c>PUT /api/media-server/settings</c> takes the complete settings object, so a body that is not
///     one is refused with <c>400 bad_request</c> before anything is saved: a member <see cref="MediaServerSettings"/> does not
///     have (the GET answer's envelope <c>{settings, envLocked, defaults, status}</c> sent back as is, or a misspelt name), or no
///     <c>enabled</c>. Before, the binder ignored unknown members, so such a body was saved as a settings object of defaults —
///     <c>enabled: false</c> and every limit and path reset — and the media server turned off with a <c>200</c>.
/// </summary>
/// <remarks>
///     A resource filter (it runs before model binding): it reads the buffered body once and rewinds it for the binder. A body
///     that is no JSON object goes on to the binder, which answers it as before (malformed JSON, another content type). Member
///     names compare case-insensitively, as the binder reads them. <see cref="MediaServerSettings"/> itself is unchanged: the
///     same type is read from <c>mediaserver.json</c>, where a member a later version removed must not stop the server.
/// </remarks>
[AttributeUsage(AttributeTargets.Method)]
public sealed class SettingsBodyAttribute : Attribute, IAsyncResourceFilter
{
    /// <summary> The JSON names of the settings' members (camelCase, as the API reads and writes them). </summary>
    internal static readonly HashSet<string> Members = typeof(MediaServerSettings)
        .GetProperties(BindingFlags.Public | BindingFlags.Instance)
        .Where(p => p.CanRead && p.CanWrite && p.GetCustomAttribute<JsonIgnoreAttribute>() == null)
        .Select(p => p.GetCustomAttribute<JsonPropertyNameAttribute>()?.Name ?? JsonNamingPolicy.CamelCase.ConvertName(p.Name))
        .ToHashSet(StringComparer.OrdinalIgnoreCase);

    /// <summary> The most unknown names one refusal lists. </summary>
    private const int NamesShown = 5;

    /// <summary> Refuses a JSON object body that is not a complete settings object. </summary>
    /// <param name="context"> The resource context. </param>
    /// <param name="next"> The rest of the pipeline. </param>
    public async Task OnResourceExecutionAsync(ResourceExecutingContext context, ResourceExecutionDelegate next)
    {
        var request = context.HttpContext.Request;
        if (request.HasJsonContentType())
        {
            request.EnableBuffering();
            string? problem = null;
            try
            {
                using var body = await JsonDocument.ParseAsync(request.Body, default, context.HttpContext.RequestAborted);
                problem = Problem(body.RootElement);
            }
            catch (JsonException)
            {
                // Not JSON: the binder answers it as before.
            }
            finally
            {
                request.Body.Position = 0;
            }
            if (problem != null)
            {
                context.Result = MediaApiError.BadRequest(problem);
                return;
            }
        }
        await next();
    }

    /// <summary> Why <paramref name="body"/> is not a complete settings object, or null when it is one (or no object at all). </summary>
    /// <param name="body"> The request body. </param>
    internal static string? Problem(JsonElement body)
    {
        if (body.ValueKind != JsonValueKind.Object) return null;
        var unknown = body.EnumerateObject().Select(p => p.Name).Where(n => !Members.Contains(n)).Distinct(StringComparer.Ordinal).ToList();
        if (unknown.Count > 0)
        {
            var shown = string.Join(", ", unknown.Take(NamesShown).Select(n => "\"" + (n.Length > 64 ? n[..64] + "…" : n) + "\""));
            return $"Unknown setting{(unknown.Count == 1 ? "" : "s")}: {shown}{(unknown.Count > NamesShown ? ", …" : "")}. "
                   + "Send the settings object itself (the \"settings\" member of the GET answer), complete.";
        }
        if (!body.EnumerateObject().Any(p => string.Equals(p.Name, "enabled", StringComparison.OrdinalIgnoreCase)))
            return "A complete settings object is required: \"enabled\" is missing.";
        return null;
    }
}
