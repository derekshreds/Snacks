using SkiaSharp;

namespace Snacks.MediaServer.Catalog.Artwork;

/// <summary>
///     Picks an image's ambient colors (the player API's <c>Artwork.colors</c>) once, at ingest. Pure and deterministic:
///     the same pixels always give the same two colors, on every platform (integer histogram, fixed step searches,
///     no randomness, ties broken by bin index).
///     <list type="number">
///         <item><b>Sample.</b> The image is reduced to at most 64 px on its long side (box + cubic, as variants are);
///         pixels with alpha below 128 are ignored. Fewer than 16 remaining pixels (a thin title logo, a blank image) →
///         no colors.</item>
///         <item><b>Histogram.</b> 4 bits per channel (4,096 bins); each bin keeps its pixel count and the sum of its
///         colors, so a bin stands for the mean of its pixels.</item>
///         <item><b>Background</b> = the most populated bin's mean, saturation capped at 55 % (no neon walls), then made
///         darker in 1 % lightness steps until white text on it reaches a WCAG contrast of at least 7:1 (AAA) — light
///         body text and dimmed secondary text stay legible on it.</item>
///         <item><b>Accent</b> = among bins holding at least 1 % of the pixels with at least 25 % (HSV) saturation, the
///         one with the highest saturation × brightness × √share (vivid, bright <i>and</i> present) — preferring bins whose
///         hue is at least 30° away from the background's, so the accent stands out from it; saturation clamped to
///         35–90 %, lightness raised to at least 50 % and then in 1 % steps until it contrasts at least 3:1 with the
///         background. A colourless image gets a muted light tone of the background's hue instead.</item>
///     </list>
/// </summary>
public static class ArtworkColorPicker
{
    /// <summary> Long side of the sample, in pixels. </summary>
    public const int SampleSize = 64;

    /// <summary> Minimum contrast of white text on the background (WCAG AAA). </summary>
    public const double BackgroundContrast = 7.0;

    /// <summary> Minimum contrast of the accent against the background (WCAG non-text). </summary>
    public const double AccentContrast = 3.0;

    private const int MinimumPixels = 16;
    private const double MaxBackgroundSaturation = 0.55;

    /// <summary> Colors of a decoded image, or <see langword="null"/> when it has too few opaque pixels. </summary>
    /// <param name="image"> The decoded image (not disposed). </param>
    public static ArtworkColors? Pick(SKBitmap image)
    {
        ArgumentNullException.ThrowIfNull(image);
        var longSide = Math.Max(image.Width, image.Height);
        var sampleWidth = longSide <= SampleSize ? image.Width : Math.Max(1, (int)Math.Round(image.Width * (double)SampleSize / longSide));
        using var sample = ArtworkCodec.Resize(image, sampleWidth);
        using var rgba = sample.Copy(SKColorType.Rgba8888) ?? throw new ArtworkRejectedException(ArtworkRejectReason.Corrupt);
        return Pick(rgba.GetPixelSpan(), rgba.AlphaType == SKAlphaType.Premul);
    }

    /// <summary> Colors of raw RGBA8888 pixels (the pure core; see the type remarks). </summary>
    /// <param name="rgba"> Pixels, 4 bytes each. </param>
    /// <param name="premultiplied"> Whether the color channels are premultiplied by alpha. </param>
    public static ArtworkColors? Pick(ReadOnlySpan<byte> rgba, bool premultiplied)
    {
        var counts = new int[4096];
        var sums = new long[4096 * 3];
        var considered = 0;
        for (var i = 0; i + 3 < rgba.Length; i += 4)
        {
            int a = rgba[i + 3];
            if (a < 128) continue;
            int r = rgba[i], g = rgba[i + 1], b = rgba[i + 2];
            if (premultiplied && a < 255)
            {
                r = Math.Min(255, (r * 255 + a / 2) / a);
                g = Math.Min(255, (g * 255 + a / 2) / a);
                b = Math.Min(255, (b * 255 + a / 2) / a);
            }
            var bin = (r >> 4) << 8 | (g >> 4) << 4 | (b >> 4);
            counts[bin]++;
            sums[bin * 3] += r;
            sums[bin * 3 + 1] += g;
            sums[bin * 3 + 2] += b;
            considered++;
        }
        if (considered < MinimumPixels) return null;

        var dominant = 0;
        for (var bin = 1; bin < counts.Length; bin++)
            if (counts[bin] > counts[dominant]) dominant = bin;
        var seed = Mean(dominant);
        var (seedHue, seedSaturation, _) = ToHsl(seed);

        // Best vivid bin overall, and best whose hue differs from the background's (preferred: it stands out).
        int accentBin = -1, contrastingBin = -1;
        double bestScore = 0, bestContrasting = 0;
        for (var bin = 0; bin < counts.Length; bin++)
        {
            if (counts[bin] == 0 || counts[bin] * 100L < considered) continue;
            var mean = Mean(bin);
            var max = Math.Max(mean.R, Math.Max(mean.G, mean.B));
            var min = Math.Min(mean.R, Math.Min(mean.G, mean.B));
            if (max < 40) continue;
            var saturation = (max - min) / (double)max;
            if (saturation < 0.25) continue;
            var score = saturation * (max / 255.0) * Math.Sqrt(counts[bin] / (double)considered);
            if (score > bestScore)
            {
                bestScore = score;
                accentBin = bin;
            }
            if (score > bestContrasting && (seedSaturation < 0.15 || HueDistance(ToHsl(mean).H, seedHue) >= 30.0 / 360))
            {
                bestContrasting = score;
                contrastingBin = bin;
            }
        }
        if (contrastingBin >= 0) accentBin = contrastingBin;

        var background = BackgroundFrom(seed);
        var accent = accentBin >= 0 ? AccentFrom(Mean(accentBin), background) : NeutralAccent(seed, background);
        return new ArtworkColors(Hex(background), Hex(accent));

        (int R, int G, int B) Mean(int bin)
        {
            var count = counts[bin];
            return ((int)((sums[bin * 3] + count / 2) / count), (int)((sums[bin * 3 + 1] + count / 2) / count), (int)((sums[bin * 3 + 2] + count / 2) / count));
        }
    }

    /******************************************************************
     *  Steps
     ******************************************************************/

    private static (int R, int G, int B) BackgroundFrom((int R, int G, int B) seed)
    {
        var (h, s, l) = ToHsl(seed);
        s = Math.Min(s, MaxBackgroundSaturation);
        var color = FromHsl(h, s, l);
        for (var step = 0; step <= 100 && Contrast((255, 255, 255), color) < BackgroundContrast; step++)
        {
            l = Math.Max(0, l - 0.01);
            color = FromHsl(h, s, l);
        }
        return color;
    }

    private static (int R, int G, int B) AccentFrom((int R, int G, int B) seed, (int R, int G, int B) background)
    {
        var (h, s, l) = ToHsl(seed);
        s = Math.Clamp(s, 0.35, 0.9);
        l = Math.Max(l, 0.5);
        var color = FromHsl(h, s, l);
        for (var step = 0; step <= 100 && Contrast(color, background) < AccentContrast && l < 0.95; step++)
        {
            l = Math.Min(0.95, l + 0.01);
            color = FromHsl(h, s, l);
        }
        return color;
    }

    private static (int R, int G, int B) NeutralAccent((int R, int G, int B) seed, (int R, int G, int B) background)
    {
        var (h, s, _) = ToHsl(seed);
        s = Math.Min(s, 0.12);
        var l = 0.72;
        var color = FromHsl(h, s, l);
        for (var step = 0; step <= 100 && Contrast(color, background) < AccentContrast && l < 0.95; step++)
        {
            l = Math.Min(0.95, l + 0.01);
            color = FromHsl(h, s, l);
        }
        return color;
    }

    /******************************************************************
     *  Color math
     ******************************************************************/

    /// <summary> WCAG 2 contrast ratio of two sRGB colors (1–21). </summary>
    /// <param name="a"> First color. </param>
    /// <param name="b"> Second color. </param>
    public static double Contrast((int R, int G, int B) a, (int R, int G, int B) b)
    {
        var la = Luminance(a);
        var lb = Luminance(b);
        return (Math.Max(la, lb) + 0.05) / (Math.Min(la, lb) + 0.05);
    }

    /// <summary> WCAG relative luminance of an sRGB color (0–1). </summary>
    /// <param name="color"> The color. </param>
    public static double Luminance((int R, int G, int B) color)
        => 0.2126 * Linear(color.R) + 0.7152 * Linear(color.G) + 0.0722 * Linear(color.B);

    /// <summary> Parses <c>#rrggbb</c>. </summary>
    /// <param name="hex"> The color. </param>
    public static (int R, int G, int B) ParseHex(string hex)
        => (Convert.ToInt32(hex.Substring(1, 2), 16), Convert.ToInt32(hex.Substring(3, 2), 16), Convert.ToInt32(hex.Substring(5, 2), 16));

    /// <summary> Distance of two hues on the colour wheel (0–0.5, as a fraction of a turn). </summary>
    private static double HueDistance(double a, double b)
    {
        var d = Math.Abs(a - b);
        return Math.Min(d, 1 - d);
    }

    private static double Linear(int channel)
    {
        var c = channel / 255.0;
        return c <= 0.04045 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
    }

    private static string Hex((int R, int G, int B) color) => ArtworkColors.Hex((byte)color.R, (byte)color.G, (byte)color.B);

    private static (double H, double S, double L) ToHsl((int R, int G, int B) color)
    {
        double r = color.R / 255.0, g = color.G / 255.0, b = color.B / 255.0;
        var max = Math.Max(r, Math.Max(g, b));
        var min = Math.Min(r, Math.Min(g, b));
        var l = (max + min) / 2;
        if (max == min) return (0, 0, l);
        var d = max - min;
        var s = l > 0.5 ? d / (2 - max - min) : d / (max + min);
        double h;
        if (max == r) h = (g - b) / d + (g < b ? 6 : 0);
        else if (max == g) h = (b - r) / d + 2;
        else h = (r - g) / d + 4;
        return (h / 6, s, l);
    }

    private static (int R, int G, int B) FromHsl(double h, double s, double l)
    {
        if (s <= 0) return (Byte(l), Byte(l), Byte(l));
        var q = l < 0.5 ? l * (1 + s) : l + s - l * s;
        var p = 2 * l - q;
        return (Byte(Hue(p, q, h + 1.0 / 3)), Byte(Hue(p, q, h)), Byte(Hue(p, q, h - 1.0 / 3)));

        static double Hue(double p, double q, double t)
        {
            if (t < 0) t += 1;
            if (t > 1) t -= 1;
            if (t < 1.0 / 6) return p + (q - p) * 6 * t;
            if (t < 1.0 / 2) return q;
            if (t < 2.0 / 3) return p + (q - p) * (2.0 / 3 - t) * 6;
            return p;
        }
    }

    private static int Byte(double value) => (int)Math.Round(Math.Clamp(value, 0, 1) * 255, MidpointRounding.AwayFromZero);
}
