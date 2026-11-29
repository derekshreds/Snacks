namespace Snacks.Json;

using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

/// <summary>
///     Forces every <see cref="DateTime"/> serialised by the API and SignalR
///     pipelines to be emitted as UTC ISO-8601 with the <c>Z</c> suffix.
///
///     <para>SQLite stores <see cref="DateTime"/> as TEXT and EF Core hands
///     values back with <see cref="DateTimeKind.Unspecified"/>. The default
///     System.Text.Json output for those values has no timezone marker, so
///     <c>new Date()</c> in the browser interprets them as local time — the
///     dashboard's relative-time labels then drift by the user's timezone
///     offset (e.g. "-18000s ago" for a CDT/UTC five-hour gap).</para>
///     <para>The text is formatted with <see cref="CultureInfo.InvariantCulture"/>. In a custom format string
///     <c>:</c> stands for the culture's time separator and <c>yyyy</c> counts in the culture's calendar, so a server whose process
///     culture was fi-FI (ICU time separator <c>.</c>) wrote <c>2026-11-08T12.34.56.789Z</c> — which <c>Date.parse</c> rejects and this
///     converter's own <see cref="Read"/> throws on — and a th-TH one wrote the Buddhist year 2569.</para>
/// </summary>
public sealed class UtcDateTimeConverter : JsonConverter<DateTime>
{
    /// <summary> The wire format: UTC, milliseconds, <c>Z</c>, invariant digits, separators and calendar. </summary>
    public const string WireFormat = "yyyy'-'MM'-'dd'T'HH':'mm':'ss'.'fff'Z'";

    /// <summary> <paramref name="value"/> as the API writes it (UTC; an unspecified kind is taken as UTC). </summary>
    /// <param name="value"> The instant. </param>
    public static string Format(DateTime value)
    {
        var utc = value.Kind switch
        {
            DateTimeKind.Utc   => value,
            DateTimeKind.Local => value.ToUniversalTime(),
            _                  => DateTime.SpecifyKind(value, DateTimeKind.Utc),
        };
        return utc.ToString(WireFormat, CultureInfo.InvariantCulture);
    }

    public override DateTime Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var value = reader.GetDateTime();
        return value.Kind switch
        {
            DateTimeKind.Utc   => value,
            DateTimeKind.Local => value.ToUniversalTime(),
            _                  => DateTime.SpecifyKind(value, DateTimeKind.Utc),
        };
    }

    public override void Write(Utf8JsonWriter writer, DateTime value, JsonSerializerOptions options)
        => writer.WriteStringValue(Format(value));
}

/// <summary> Nullable-DateTime variant of <see cref="UtcDateTimeConverter"/>. </summary>
public sealed class NullableUtcDateTimeConverter : JsonConverter<DateTime?>
{
    public override DateTime? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Null) return null;
        var value = reader.GetDateTime();
        return value.Kind switch
        {
            DateTimeKind.Utc   => value,
            DateTimeKind.Local => value.ToUniversalTime(),
            _                  => DateTime.SpecifyKind(value, DateTimeKind.Utc),
        };
    }

    public override void Write(Utf8JsonWriter writer, DateTime? value, JsonSerializerOptions options)
    {
        if (value == null) { writer.WriteNullValue(); return; }
        writer.WriteStringValue(UtcDateTimeConverter.Format(value.Value));
    }
}
