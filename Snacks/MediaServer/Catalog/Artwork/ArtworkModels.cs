using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Snacks.MediaServer.Catalog.Artwork;

/******************************************************************
 *  Keys, widths and limits
 ******************************************************************/

/// <summary>
///     Artwork-store keys and the enumerated variant widths. A key is the lower-case hex SHA-256 of an original's
///     bytes (64 characters) — content only, never path material — so it is unguessable for anyone who has not been
///     handed it and identical images share one file. Every read path validates keys with <see cref="IsValid"/> before
///     any file-system use.
/// </summary>
public static class ArtworkKeys
{
    /// <summary> Variant widths the store renders (the player API's <c>?w=</c>), ascending. </summary>
    public static IReadOnlyList<int> Widths { get; } = [32, 92, 185, 342, 500, 780, 1280, 1920, 2560, 3840];

    /// <summary> <see langword="true"/> for exactly 64 lower-case hex characters. </summary>
    /// <param name="key"> The candidate key. </param>
    public static bool IsValid(string? key)
    {
        if (key is not { Length: 64 }) return false;
        foreach (var c in key)
            if (c is not (>= '0' and <= '9' or >= 'a' and <= 'f')) return false;
        return true;
    }

    /// <summary> The key of <paramref name="bytes"/>: lower-case hex SHA-256. </summary>
    /// <param name="bytes"> Original image bytes. </param>
    public static string Compute(ReadOnlySpan<byte> bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    /// <summary> <see langword="true"/> when <paramref name="width"/> is one of <see cref="Widths"/>. </summary>
    /// <param name="width"> Requested width. </param>
    public static bool IsAllowedWidth(int width) => Widths.Contains(width);

    /// <summary>
    ///     The width actually rendered for a request: the requested enumerated width (<paramref name="requested"/>
    ///     <see langword="null"/> = the largest, 3840) when the original is at least that wide, else the original's own
    ///     width — never upscaled and never snapped down to a smaller enumerated width (a 499 px logo asked for at 500 is
    ///     served at 499, not 342). So each original has at most one variant outside <see cref="Widths"/>: its own width,
    ///     when that is below 3840. <see langword="null"/> when the original is narrower than the smallest enumerated
    ///     width (the original itself is served).
    /// </summary>
    /// <param name="originalWidth"> Width of the (oriented) original. </param>
    /// <param name="requested"> An enumerated width, or <see langword="null"/>. </param>
    public static int? EffectiveWidth(int originalWidth, int? requested)
    {
        if (originalWidth < Widths[0]) return null;
        return Math.Min(requested ?? Widths[^1], originalWidth);
    }

    /// <summary>
    ///     <see langword="true"/> for a width a variant may have: an enumerated width, or an original's own width between
    ///     the smallest and the largest enumerated width (<see cref="EffectiveWidth"/>).
    /// </summary>
    /// <param name="width"> The variant's width. </param>
    public static bool IsVariantWidth(int width) => width >= Widths[0] && width <= Widths[^1];
}

/// <summary> Hard limits of the artwork store. </summary>
public static class ArtworkLimits
{
    /// <summary> Largest original accepted, in bytes (20 MB). </summary>
    public const int MaxBytes = 20 * 1024 * 1024;

    /// <summary> Largest original accepted, in pixels (40 MP), read from the header before any decode. </summary>
    public const long MaxPixels = 40_000_000;

    /// <summary>
    ///     Largest variant the store serves (8 MB, the SnacksPlayer proxy's image cap). An alpha variant that would be
    ///     larger as PNG is written as WebP instead.
    /// </summary>
    public const int MaxServedBytes = 8 * 1024 * 1024;

    /// <summary> WebP quality of opaque variants. </summary>
    public const int WebpQuality = 82;

    /// <summary> JPEG quality of generated originals (artist mosaics). </summary>
    public const int JpegQuality = 90;
}

/******************************************************************
 *  Formats and results
 ******************************************************************/

/// <summary> Raster formats the store accepts (identified by magic bytes, never by extension or declared type). </summary>
[JsonConverter(typeof(JsonStringEnumConverter<ArtworkFormat>))]
public enum ArtworkFormat
{
    /// <summary> JPEG (<c>FF D8 FF</c>). </summary>
    Jpeg,

    /// <summary> PNG (<c>89 50 4E 47 0D 0A 1A 0A</c>). </summary>
    Png,

    /// <summary> WebP (<c>RIFF····WEBP</c>). </summary>
    Webp,
}

/// <summary> Content types of <see cref="ArtworkFormat"/>. </summary>
public static class ArtworkFormats
{
    /// <summary> The media type of <paramref name="format"/>. </summary>
    /// <param name="format"> The format. </param>
    public static string ContentType(ArtworkFormat format) => format switch
    {
        ArtworkFormat.Jpeg => "image/jpeg",
        ArtworkFormat.Png  => "image/png",
        _                  => "image/webp",
    };

    /// <summary> File extension (without dot) of <paramref name="format"/>. </summary>
    /// <param name="format"> The format. </param>
    public static string Extension(ArtworkFormat format) => format switch
    {
        ArtworkFormat.Jpeg => "jpg",
        ArtworkFormat.Png  => "png",
        _                  => "webp",
    };
}

/// <summary>
///     Ambient colors of an image (the player API's <c>Artwork.colors</c>): a dark <see cref="Background"/> that light
///     text stays legible on, and a brighter <see cref="Accent"/> that stands out against it. Both are <c>#rrggbb</c>
///     (lower case). See <see cref="ArtworkColorPicker"/> for the algorithm.
/// </summary>
/// <param name="Background"> Background tint, <c>#rrggbb</c>. </param>
/// <param name="Accent"> Accent, <c>#rrggbb</c>. </param>
public sealed record ArtworkColors(
    [property: JsonPropertyName("background")] string Background,
    [property: JsonPropertyName("accent")] string Accent)
{
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = false };

    /// <summary>
    ///     The exact <c>CatalogItem.ColorsJson</c> value: <c>{"background":"#rrggbb","accent":"#rrggbb"}</c> (browse serializes
    ///     it verbatim).
    /// </summary>
    public string ToJson() => JsonSerializer.Serialize(this, Options);

    /// <summary> Parses a <see cref="ToJson"/> value; <see langword="null"/> when absent or malformed. </summary>
    /// <param name="json"> A <c>ColorsJson</c> value. </param>
    public static ArtworkColors? Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            var colors = JsonSerializer.Deserialize<ArtworkColors>(json, Options);
            return colors != null && IsHex(colors.Background) && IsHex(colors.Accent) ? colors : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary> <see langword="true"/> for <c>#rrggbb</c> in lower case. </summary>
    /// <param name="value"> The candidate. </param>
    public static bool IsHex(string? value)
        => value is { Length: 7 } && value[0] == '#' && value.Skip(1).All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    /// <summary> Formats a color as <c>#rrggbb</c>. </summary>
    internal static string Hex(byte r, byte g, byte b)
        => string.Create(CultureInfo.InvariantCulture, $"#{r:x2}{g:x2}{b:x2}");
}

/// <summary> What the store knows about one original (kept in a small JSON file next to it). </summary>
public sealed record ArtworkInfo
{
    /// <summary> The content key. </summary>
    public required string Key { get; init; }

    /// <summary> Format of the original. </summary>
    public required ArtworkFormat Format { get; init; }

    /// <summary> Display width (EXIF orientation applied). </summary>
    public required int Width { get; init; }

    /// <summary> Display height (EXIF orientation applied). </summary>
    public required int Height { get; init; }

    /// <summary> Whether any pixel is not fully opaque (variants then keep alpha). </summary>
    public bool HasAlpha { get; init; }

    /// <summary> Ambient colors; <see langword="null"/> when the image has too few opaque pixels (e.g. a thin logo). </summary>
    public ArtworkColors? Colors { get; init; }

    /// <summary> Size of the original in bytes. </summary>
    public long Bytes { get; init; }

    /// <summary>
    ///     The ink of an image with transparency (<see cref="ArtworkToneMeter"/>; title logos); <see langword="null"/> for
    ///     opaque images and for images with too little visible ink.
    /// </summary>
    public ArtworkTone? Tone { get; init; }

    /// <summary>
    ///     The analysis this info was written by: <see cref="CurrentVersion"/>, or 0 for files written before tones were
    ///     measured (an image with transparency is analyzed once more the next time it is ingested or touched).
    /// </summary>
    public int Version { get; init; }

    /// <summary> The analysis version <see cref="ArtworkStore"/> writes now (2: tones). </summary>
    public const int CurrentVersion = 2;
}

/// <summary> Outcome of an ingest: the content key plus what callers write to the catalog. </summary>
/// <param name="Key"> Full SHA-256 content key (store it in <c>PosterKey</c>/<c>BackdropKey</c>/…). </param>
/// <param name="Width"> Display width of the original. </param>
/// <param name="Height"> Display height of the original. </param>
/// <param name="Format"> Format of the original. </param>
/// <param name="Colors"> Ambient colors, or <see langword="null"/>. </param>
/// <param name="Created"> <see langword="false"/> when the store already held these bytes (nothing was decoded). </param>
public sealed record ArtworkIngestResult(string Key, int Width, int Height, ArtworkFormat Format, ArtworkColors? Colors, bool Created)
{
    /// <summary> <see cref="ArtworkColors.ToJson"/> of <see cref="Colors"/>, or <see langword="null"/>. </summary>
    public string? ColorsJson => Colors?.ToJson();

    /// <summary> The ink of an image with transparency (title logos), or <see langword="null"/>. </summary>
    public ArtworkTone? Tone { get; init; }

    internal static ArtworkIngestResult From(ArtworkInfo info, bool created)
        => new(info.Key, info.Width, info.Height, info.Format, info.Colors, created) { Tone = info.Tone };
}

/// <summary>
///     An opened variant (or tiny original) ready to stream. The caller owns <see cref="Stream"/>. Responses are
///     immutable: the same key and width always yield the same bytes.
/// </summary>
/// <param name="Stream"> Read-only file stream (shared delete, so cache eviction never blocks on a reader). </param>
/// <param name="ContentType"> <c>image/webp</c>, <c>image/png</c> or, for an original narrower than 32 px, its own type. </param>
/// <param name="Length"> Byte length. </param>
/// <param name="Width"> Width actually served (≤ the requested one, never above the original). </param>
/// <param name="ETag"> Strong entity tag (<c>"&lt;key&gt;-&lt;width&gt;"</c>). </param>
/// <param name="Substitute">
///     The nearest larger width already made, served at once while the width asked for is rendered in the background
///     — its <see cref="Width"/> and <see cref="ETag"/> are its own, and a cache keeps it only briefly (the exact width replaces it).
/// </param>
public sealed record ArtworkVariant(Stream Stream, string ContentType, long Length, int Width, string ETag, bool Substitute = false);

/******************************************************************
 *  Failures
 ******************************************************************/

/// <summary> Why the store refused an image. </summary>
public enum ArtworkRejectReason
{
    /// <summary> No bytes. </summary>
    Empty,

    /// <summary> More than <see cref="ArtworkLimits.MaxBytes"/>. </summary>
    TooLarge,

    /// <summary> Not JPEG, PNG or WebP by magic bytes (SVG, GIF, HTML, …). </summary>
    UnsupportedFormat,

    /// <summary> The header claims more than <see cref="ArtworkLimits.MaxPixels"/> (checked before decoding). </summary>
    TooManyPixels,

    /// <summary> The header or body could not be decoded completely. </summary>
    Corrupt,

    /// <summary> A URL or path the store must not read (only https://image.tmdb.org and local files). </summary>
    RefusedSource,
}

/// <summary>
///     The store refused an image. Permanent for those bytes: retrying the same source is pointless until it changes.
///     The message is a fixed sentence (no URL, path or bytes).
/// </summary>
public sealed class ArtworkRejectedException : Exception
{
    /// <summary> Creates the exception. </summary>
    /// <param name="reason"> Why the image was refused. </param>
    public ArtworkRejectedException(ArtworkRejectReason reason) : base(MessageFor(reason)) => Reason = reason;

    /// <summary> Why the image was refused. </summary>
    public ArtworkRejectReason Reason { get; }

    private static string MessageFor(ArtworkRejectReason reason) => reason switch
    {
        ArtworkRejectReason.Empty             => "The image is empty.",
        ArtworkRejectReason.TooLarge          => "The image is larger than 20 MB.",
        ArtworkRejectReason.UnsupportedFormat => "Only JPEG, PNG and WebP images are accepted.",
        ArtworkRejectReason.TooManyPixels     => "The image has more than 40 megapixels.",
        ArtworkRejectReason.Corrupt           => "The image could not be decoded.",
        _                                     => "The image source is not allowed.",
    };
}
