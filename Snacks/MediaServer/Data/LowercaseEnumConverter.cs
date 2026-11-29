using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace Snacks.MediaServer.Data;

/// <summary>
///     Persists an enum as its lower-cased member name (<c>CatalogItemType.Season</c> → <c>season</c>)
///     and reads it back case-insensitively. Used for every enum column in mediaserver.db so SQL
///     filters, partial indexes and triggers can name values and member order never matters.
/// </summary>
/// <typeparam name="TEnum"> The enum type. </typeparam>
public sealed class LowercaseEnumConverter<TEnum> : ValueConverter<TEnum, string>
    where TEnum : struct, Enum
{
    /// <summary> Creates the converter. </summary>
    public LowercaseEnumConverter()
        : base(value => ToProvider(value), value => FromProvider(value))
    {
    }

    /// <summary> Lower-cased member name of <paramref name="value"/>, as stored in the database. </summary>
    /// <param name="value"> The enum value. </param>
    public static string ToProvider(TEnum value) => value.ToString().ToLowerInvariant();

    /// <summary> Parses a stored name back into the enum (case-insensitive). </summary>
    /// <param name="value"> The stored text. </param>
    public static TEnum FromProvider(string value) => Enum.Parse<TEnum>(value, ignoreCase: true);
}
