using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Filters;

namespace Snacks.Models.Requests;

/// <summary>
///     Turns the <c>options</c> member of a queue or analyze request into the options the job runs with.
///     <list type="bullet">
///         <item>Omitted, <c>null</c>, or <c>{}</c>: the server's saved settings (what <c>GET /api/settings</c> returns).</item>
///         <item>Any other object: used as given; members it leaves out take their defaults, as before.</item>
///         <item>
///             Legacy audio members (<c>twoChannelAudio</c>, <c>audioCodec</c>, <c>audioBitrateKbps</c>) with no
///             <c>audioOutputs</c>: translated into <c>audioOutputs</c> by the settings-file migration, so a
///             2.x-style request still downmixes or re-encodes. <c>twoChannelAudio: true</c> with the codec left at
///             <c>copy</c> means stereo AAC, as it did in 2.x (copy cannot downmix). An explicit
///             <c>preserveOriginalAudio</c> is kept.
///         </item>
///         <item>When <c>audioOutputs</c> is present, even <c>[]</c>, it wins and the legacy members are ignored.</item>
///     </list>
///     Presence is read from the raw JSON: the bound object cannot tell <c>"audioOutputs": []</c> from a missing member.
/// </summary>
public static class RequestEncoderOptions
{
    /// <summary> The legacy single-output audio members, by their JSON names. </summary>
    private static readonly string[] LegacyAudioMembers = ["twoChannelAudio", "audioCodec", "audioBitrateKbps"];

    /// <summary> Where <see cref="RequestEncoderOptionsAttribute"/> leaves the request's raw <c>options</c> member. </summary>
    internal const string ItemKey = "Snacks.RequestEncoderOptions";

    /// <summary> The options a request runs with. </summary>
    /// <param name="bound"> The bound <c>options</c> member (null when omitted or null). </param>
    /// <param name="raw"> The raw <c>options</c> member, when the body was read; null when it was not. </param>
    /// <param name="saved"> Loads the saved settings. Only called when the request carries none. </param>
    public static EncoderOptions Resolve(EncoderOptions? bound, JsonElement? raw, Func<EncoderOptions> saved)
    {
        ArgumentNullException.ThrowIfNull(saved);
        if (bound == null) return saved();
        if (raw is { ValueKind: JsonValueKind.Object } empty && !empty.EnumerateObject().Any()) return saved();

        // "audioOutputs": null binds to null; it means the same as leaving the member out.
        bound.AudioOutputs ??= new();
        if (raw is not { ValueKind: JsonValueKind.Object } options) return bound;

        bool hasOutputs = Member(options, "audioOutputs") is { ValueKind: not JsonValueKind.Null };
        bool hasLegacy  = LegacyAudioMembers.Any(name => Member(options, name) is { ValueKind: not JsonValueKind.Null });
        if (!hasLegacy || hasOutputs) return bound;

        bool? preserve = Member(options, "preserveOriginalAudio") is { ValueKind: JsonValueKind.True or JsonValueKind.False }
            ? bound.PreserveOriginalAudio
            : null;
        var codec = (bound.AudioCodec ?? "").Trim();
        if (bound.TwoChannelAudio && (codec.Length == 0 || codec.Equals("copy", StringComparison.OrdinalIgnoreCase)))
            bound.AudioCodec = "aac";

        bound.AudioOutputs = new();
        bound.ApplyLegacyAudioMigration();
        if (preserve.HasValue) bound.PreserveOriginalAudio = preserve.Value;
        return bound;
    }

    /// <summary> The raw <c>options</c> member the attribute saved for this request, if any. </summary>
    /// <param name="context"> The request, or null outside a request. </param>
    public static JsonElement? RawOptions(HttpContext? context)
        => context?.Items.TryGetValue(ItemKey, out var value) == true && value is JsonElement element ? element : null;

    /// <summary> A member of <paramref name="obj"/> by name, compared case-insensitively as the binder does. </summary>
    internal static JsonElement? Member(JsonElement obj, string name)
    {
        foreach (var property in obj.EnumerateObject())
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
                return property.Value;
        return null;
    }
}

/// <summary>
///     Reads the JSON body before model binding, keeps a copy of its <c>options</c> member for
///     <see cref="RequestEncoderOptions.Resolve"/>, and rewinds the body for the binder. A body that
///     is not a JSON object goes on to the binder untouched, which answers it as before.
/// </summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class RequestEncoderOptionsAttribute : Attribute, IAsyncResourceFilter
{
    /// <summary> Saves the raw <c>options</c> member, then runs the rest of the pipeline. </summary>
    /// <param name="context"> The resource context. </param>
    /// <param name="next"> The rest of the pipeline. </param>
    public async Task OnResourceExecutionAsync(ResourceExecutingContext context, ResourceExecutionDelegate next)
    {
        var request = context.HttpContext.Request;
        if (request.HasJsonContentType())
        {
            request.EnableBuffering();
            try
            {
                using var body = await JsonDocument.ParseAsync(request.Body, default, context.HttpContext.RequestAborted);
                if (body.RootElement.ValueKind == JsonValueKind.Object
                    && RequestEncoderOptions.Member(body.RootElement, "options") is { } options)
                    context.HttpContext.Items[RequestEncoderOptions.ItemKey] = options.Clone();
            }
            catch (JsonException)
            {
                // Not JSON: the binder answers it as before.
            }
            finally
            {
                request.Body.Position = 0;
            }
        }
        await next();
    }
}
