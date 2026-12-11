using System.Text;
using System.Text.Json;
using SkiaSharp;

namespace Snacks.MediaServer.Catalog.Artwork;

/******************************************************************
 *  Tone
 ******************************************************************/

/// <summary> Whether an image with transparency (a title logo) is drawn in light or dark ink. </summary>
[System.Text.Json.Serialization.JsonConverter(typeof(System.Text.Json.Serialization.JsonStringEnumConverter<ArtworkTone>))]
public enum ArtworkTone
{
    /// <summary> Light ink (white or pale logos): reads on dark art and scrims. </summary>
    Light,

    /// <summary> Dark ink (black or deep logos): needs a light backing to read. </summary>
    Dark,
}

/// <summary>
///     Measures <see cref="ArtworkTone"/> once at ingest: the alpha-weighted mean CIE L* of the image's pixels (sampled at
///     <see cref="ArtworkColorPicker.SampleSize"/> px on the long side, as the color picker does); at least L* 50 (mid grey)
///     is <see cref="ArtworkTone.Light"/>. An image with too little visible ink has no tone.
/// </summary>
public static class ArtworkToneMeter
{
    /// <summary> L* at and above which an image's ink counts as light. </summary>
    public const double LightThreshold = 50.0;

    /// <summary> Fully opaque pixel equivalents needed for a verdict. </summary>
    private const double MinimumInk = 16.0;

    /// <summary> The tone of a decoded image, or <see langword="null"/> when it has too little visible ink. </summary>
    /// <param name="image"> The decoded image (not disposed). </param>
    public static ArtworkTone? Measure(SKBitmap image)
    {
        ArgumentNullException.ThrowIfNull(image);
        var longSide = Math.Max(image.Width, image.Height);
        var sampleWidth = longSide <= ArtworkColorPicker.SampleSize ? image.Width
            : Math.Max(1, (int)Math.Round(image.Width * (double)ArtworkColorPicker.SampleSize / longSide));
        using var sample = ArtworkCodec.Resize(image, sampleWidth);
        using var rgba = sample.Copy(SKColorType.Rgba8888) ?? throw new ArtworkRejectedException(ArtworkRejectReason.Corrupt);
        return Measure(rgba.GetPixelSpan(), rgba.AlphaType == SKAlphaType.Premul);
    }

    /// <summary> The tone of raw RGBA8888 pixels (the pure core). </summary>
    /// <param name="rgba"> Pixels, 4 bytes each. </param>
    /// <param name="premultiplied"> Whether the color channels are premultiplied by alpha. </param>
    public static ArtworkTone? Measure(ReadOnlySpan<byte> rgba, bool premultiplied)
    {
        double weight = 0, sum = 0;
        for (var i = 0; i + 3 < rgba.Length; i += 4)
        {
            int a = rgba[i + 3];
            if (a == 0) continue;
            int r = rgba[i], g = rgba[i + 1], b = rgba[i + 2];
            if (premultiplied && a < 255)
            {
                r = Math.Min(255, (r * 255 + a / 2) / a);
                g = Math.Min(255, (g * 255 + a / 2) / a);
                b = Math.Min(255, (b * 255 + a / 2) / a);
            }
            var alpha = a / 255.0;
            weight += alpha;
            sum    += alpha * Lightness(ArtworkColorPicker.Luminance((r, g, b)));
        }
        if (weight < MinimumInk) return null;
        return sum / weight >= LightThreshold ? ArtworkTone.Light : ArtworkTone.Dark;
    }

    /// <summary> CIE L* (0–100) of a relative luminance (0–1). </summary>
    /// <param name="luminance"> Relative luminance. </param>
    public static double Lightness(double luminance)
        => luminance <= 216.0 / 24389 ? luminance * 24389 / 27 : 116 * Math.Cbrt(luminance) - 16;

    /// <summary> The wire name (<c>light</c> / <c>dark</c>). </summary>
    /// <param name="tone"> The tone. </param>
    public static string? Name(ArtworkTone? tone) => tone switch
    {
        ArtworkTone.Light => "light",
        ArtworkTone.Dark  => "dark",
        _                 => null,
    };

    /// <summary> Parses <see cref="Name"/>; <see langword="null"/> for anything else. </summary>
    /// <param name="name"> The wire name. </param>
    public static ArtworkTone? Parse(string? name) => name switch
    {
        "light" => ArtworkTone.Light,
        "dark"  => ArtworkTone.Dark,
        _       => null,
    };
}

/******************************************************************
 *  Per-item artwork facts (CatalogItem.ArtworkMetaJson)
 ******************************************************************/

/// <summary> The display size of one stored original (EXIF orientation applied). </summary>
/// <param name="Width"> Width in pixels. </param>
/// <param name="Height"> Height in pixels. </param>
public readonly record struct ArtworkSize(int Width, int Height)
{
    /// <summary> The size of an ingest result, or <see langword="null"/> for a non-positive one. </summary>
    /// <param name="width"> Width. </param>
    /// <param name="height"> Height. </param>
    public static ArtworkSize? Of(int width, int height) => width > 0 && height > 0 ? new ArtworkSize(width, height) : null;
}

/// <summary>
///     What artwork ingest measured for an item's four artwork columns, stored beside the keys in
///     <c>CatalogItem.ArtworkMetaJson</c> so browse queries never touch the artwork store:
///     <c>{"poster":[w,h],"backdrop":[w,h],"logo":[w,h],"thumb":[w,h],"logoTone":"light","posterOnline":true}</c> (absent members
///     unknown; <c>posterOnline</c> only for a music poster fetched online).
///     Writers keep it in step with the keys: a slot written gets its size, a cleared slot loses it, an unchanged slot
///     keeps it.
/// </summary>
public sealed record ArtworkMeta
{
    /// <summary> Nothing known. </summary>
    public static ArtworkMeta Empty { get; } = new();

    /// <summary> Poster original. </summary>
    public ArtworkSize? Poster { get; init; }

    /// <summary> Backdrop original. </summary>
    public ArtworkSize? Backdrop { get; init; }

    /// <summary> Logo original. </summary>
    public ArtworkSize? Logo { get; init; }

    /// <summary> Thumb original (episode still, album cover). </summary>
    public ArtworkSize? Thumb { get; init; }

    /// <summary> The logo's ink (<see cref="ArtworkToneMeter"/>). </summary>
    public ArtworkTone? LogoTone { get; init; }

    /// <summary>
    ///     Music: the poster was fetched online (an album cover from the Cover Art Archive, an artist photo) rather than taken
    ///     from the files. Local art replaces an online album cover; the artist mosaic never replaces an online photo.
    /// </summary>
    public bool PosterOnline { get; init; }

    /// <summary>
    ///     Music artists: which photo sources the last lookup asked (<c>MusicMatcher.PhotoSources</c>). An artist without a
    ///     photo whose stamp is older is looked up again once, when new sources arrive. 0: never stamped.
    /// </summary>
    public int PhotoSources { get; init; }

    /// <summary> Parses a stored value; malformed or missing input is <see cref="Empty"/> (never throws). </summary>
    /// <param name="json"> <c>CatalogItem.ArtworkMetaJson</c>. </param>
    public static ArtworkMeta Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return Empty;
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return Empty;
            return new ArtworkMeta
            {
                Poster   = Size(root, "poster"),
                Backdrop = Size(root, "backdrop"),
                Logo     = Size(root, "logo"),
                Thumb    = Size(root, "thumb"),
                LogoTone = root.TryGetProperty("logoTone", out var tone) && tone.ValueKind == JsonValueKind.String ? ArtworkToneMeter.Parse(tone.GetString()) : null,
                PosterOnline = root.TryGetProperty("posterOnline", out var online) && online.ValueKind == JsonValueKind.True,
                PhotoSources = root.TryGetProperty("photoSources", out var sources) && sources.ValueKind == JsonValueKind.Number && sources.TryGetInt32(out var version) && version > 0 ? version : 0,
            };
        }
        catch (JsonException)
        {
            return Empty;
        }
    }

    /// <summary> The stored form, or <see langword="null"/> when nothing is known. </summary>
    public string? ToJson()
    {
        if (Poster == null && Backdrop == null && Logo == null && Thumb == null && LogoTone == null && !PosterOnline && PhotoSources == 0) return null;
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            Write(writer, "poster", Poster);
            Write(writer, "backdrop", Backdrop);
            Write(writer, "logo", Logo);
            Write(writer, "thumb", Thumb);
            if (ArtworkToneMeter.Name(LogoTone) is { } name) writer.WriteString("logoTone", name);
            if (PosterOnline) writer.WriteBoolean("posterOnline", true);
            if (PhotoSources > 0) writer.WriteNumber("photoSources", PhotoSources);
            writer.WriteEndObject();
        }
        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    private static void Write(Utf8JsonWriter writer, string name, ArtworkSize? size)
    {
        if (size is not { } value) return;
        writer.WriteStartArray(name);
        writer.WriteNumberValue(value.Width);
        writer.WriteNumberValue(value.Height);
        writer.WriteEndArray();
    }

    private static ArtworkSize? Size(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.Array || value.GetArrayLength() != 2) return null;
        return value[0].TryGetInt32(out var width) && value[1].TryGetInt32(out var height) ? ArtworkSize.Of(width, height) : null;
    }
}

/******************************************************************
 *  Textless backdrops (CatalogItem.BackdropsJson)
 ******************************************************************/

/// <summary> One stored textless backdrop. </summary>
/// <param name="Key"> Artwork-store content key. </param>
/// <param name="Width"> Original width. </param>
/// <param name="Height"> Original height. </param>
public sealed record ArtworkBackdrop(string Key, int Width, int Height);

/// <summary>
///     <c>CatalogItem.BackdropsJson</c>: the item's textless backdrops (no burned-in title — TMDB images without a
///     language, or fixture files declared textless), best first, at most <see cref="Max"/>, as
///     <c>[{"key":"…","w":3840,"h":2160}]</c>. The first is the stage's <c>backdropTextless</c>; all of them feed the
///     storyboard (<c>artwork.backdrops</c>). The keys are artwork references (garbage collection reads them).
/// </summary>
public static class ArtworkBackdrops
{
    /// <summary> Most backdrops kept per item. </summary>
    public const int Max = 4;

    /// <summary> Parses a stored value: valid entries only, at most <see cref="Max"/>; never throws. </summary>
    /// <param name="json"> <c>CatalogItem.BackdropsJson</c>. </param>
    public static IReadOnlyList<ArtworkBackdrop> Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Array) return [];
            var list = new List<ArtworkBackdrop>(Max);
            foreach (var entry in document.RootElement.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.Object) continue;
                var key = entry.TryGetProperty("key", out var k) && k.ValueKind == JsonValueKind.String ? k.GetString() : null;
                if (!ArtworkKeys.IsValid(key) || list.Any(b => b.Key == key)) continue;
                var width  = entry.TryGetProperty("w", out var w) && w.TryGetInt32(out var wv) ? wv : 0;
                var height = entry.TryGetProperty("h", out var h) && h.TryGetInt32(out var hv) ? hv : 0;
                list.Add(new ArtworkBackdrop(key!, Math.Max(0, width), Math.Max(0, height)));
                if (list.Count == Max) break;
            }
            return list;
        }
        catch (JsonException)
        {
            return [];
        }
    }

    /// <summary> The stored form of <paramref name="backdrops"/> (distinct valid keys, first <see cref="Max"/>), or <see langword="null"/> when empty. </summary>
    /// <param name="backdrops"> Best first. </param>
    public static string? ToJson(IEnumerable<ArtworkBackdrop> backdrops)
    {
        var list = backdrops.Where(b => ArtworkKeys.IsValid(b.Key)).DistinctBy(b => b.Key).Take(Max).ToList();
        if (list.Count == 0) return null;
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartArray();
            foreach (var backdrop in list)
            {
                writer.WriteStartObject();
                writer.WriteString("key", backdrop.Key);
                writer.WriteNumber("w", backdrop.Width);
                writer.WriteNumber("h", backdrop.Height);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
        }
        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    /// <summary> The keys of a stored value (garbage collection). </summary>
    /// <param name="json"> <c>CatalogItem.BackdropsJson</c>. </param>
    public static IEnumerable<string> Keys(string? json) => Parse(json).Select(b => b.Key);
}
