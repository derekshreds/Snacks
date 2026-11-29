using System.Text.Json;
using System.Text.Json.Serialization;

namespace Snacks.MediaServer.Catalog.Music;

/// <summary> Where one fetched text or picture came from, and the credit its licence asks for. </summary>
/// <param name="Source"> <c>Wikipedia</c>, <c>Wikimedia Commons</c>, <c>fanart.tv</c>, … </param>
/// <param name="Url"> The page to link (article, file page). </param>
/// <param name="License"> Licence short name (<c>CC BY-SA 4.0</c>). </param>
/// <param name="Author"> Creator to credit (Commons photos). </param>
public sealed record MusicCredit(string Source, string? Url = null, string? License = null, string? Author = null);

/// <summary>
///     <c>CatalogItem.CreditsJson</c>: credits per slot (<c>overview</c>, <c>poster</c>, <c>backdrop</c>, <c>logo</c>), written
///     with the fetched data so players can show the credit next to it. Parsing never throws.
/// </summary>
public static class MusicCredits
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary> The stored credits; empty for missing or malformed input. </summary>
    public static IReadOnlyDictionary<string, MusicCredit> Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new Dictionary<string, MusicCredit>();
        try
        {
            return JsonSerializer.Deserialize<Dictionary<string, MusicCredit>>(json, Options)?
                       .Where(c => c.Value != null && !string.IsNullOrWhiteSpace(c.Value.Source))
                       .ToDictionary(c => c.Key, c => c.Value, StringComparer.Ordinal)
                   ?? new Dictionary<string, MusicCredit>();
        }
        catch (JsonException)
        {
            return new Dictionary<string, MusicCredit>();
        }
    }

    /// <summary> The stored form, or <see langword="null"/> when there is nothing to credit. </summary>
    public static string? ToJson(IReadOnlyDictionary<string, MusicCredit> credits)
        => credits.Count == 0 ? null : JsonSerializer.Serialize(credits.OrderBy(c => c.Key, StringComparer.Ordinal).ToDictionary(c => c.Key, c => c.Value), Options);
}
