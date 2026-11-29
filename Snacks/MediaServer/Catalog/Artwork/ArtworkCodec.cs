using SkiaSharp;

namespace Snacks.MediaServer.Catalog.Artwork;

/// <summary> What an image's header says, read before any pixel is decoded. </summary>
/// <param name="Format"> Format (magic bytes and decoder agree). </param>
/// <param name="EncodedWidth"> Width as stored. </param>
/// <param name="EncodedHeight"> Height as stored. </param>
/// <param name="Origin"> EXIF orientation. </param>
internal readonly record struct ArtworkHeader(ArtworkFormat Format, int EncodedWidth, int EncodedHeight, SKEncodedOrigin Origin)
{
    /// <summary> Whether the orientation swaps width and height (90°/270° rotations and transpositions). </summary>
    public bool SwapsAxes => Origin is SKEncodedOrigin.LeftTop or SKEncodedOrigin.RightTop or SKEncodedOrigin.RightBottom or SKEncodedOrigin.LeftBottom;

    /// <summary> Width as displayed. </summary>
    public int Width => SwapsAxes ? EncodedHeight : EncodedWidth;

    /// <summary> Height as displayed. </summary>
    public int Height => SwapsAxes ? EncodedWidth : EncodedHeight;
}

/// <summary>
///     The store's only image pipeline (SkiaSharp). Every byte array goes through the same gates, in this order:
///     <list type="number">
///         <item>size: non-empty and at most <see cref="ArtworkLimits.MaxBytes"/>;</item>
///         <item>magic bytes: JPEG, PNG or WebP — SVG, GIF, BMP, HEIC, HTML and everything else are refused before a
///         decoder sees them;</item>
///         <item>header: <see cref="SKCodec"/> parses only the header; the decoder must agree with the magic bytes and the
///         dimensions must be positive and at most <see cref="ArtworkLimits.MaxPixels"/> — a 40 MP image is refused
///         without allocating its pixels;</item>
///         <item>decode: into sRGB RGBA, EXIF orientation applied; anything but <see cref="SKCodecResult.Success"/> (a
///         truncated or damaged body) is refused.</item>
///     </list>
///     JPEG and WebP decode directly at a reduced scale when a small result is wanted, so a thumbnail never costs a
///     full-size decode.
/// </summary>
internal static class ArtworkCodec
{
    private static readonly SKSamplingOptions HalvingSampling = new(SKFilterMode.Linear, SKMipmapMode.None);
    private static readonly SKSamplingOptions FinalSampling = new(SKCubicResampler.Mitchell);

    /******************************************************************
     *  Validation
     ******************************************************************/

    /// <summary> The format announced by the first bytes, or <see langword="null"/>. </summary>
    /// <param name="bytes"> Image bytes. </param>
    public static ArtworkFormat? Sniff(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length >= 3 && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF) return ArtworkFormat.Jpeg;
        if (bytes.Length >= 8 && bytes[..8].SequenceEqual((ReadOnlySpan<byte>)[0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]))
            return ArtworkFormat.Png;
        if (bytes.Length >= 12 && bytes[..4].SequenceEqual("RIFF"u8) && bytes[8..12].SequenceEqual("WEBP"u8)) return ArtworkFormat.Webp;
        return null;
    }

    /// <summary> Runs the size, magic-byte and header gates; never decodes pixels. </summary>
    /// <param name="bytes"> Image bytes. </param>
    /// <exception cref="ArtworkRejectedException"> A gate refused the image. </exception>
    public static ArtworkHeader Inspect(byte[] bytes)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        using var data  = SKData.CreateCopy(CheckSizeAndMagic(bytes, out var format));
        using var codec = OpenCodec(data, format);
        return ReadHeader(codec, format);
    }

    private static byte[] CheckSizeAndMagic(byte[] bytes, out ArtworkFormat format)
    {
        if (bytes.Length == 0) throw new ArtworkRejectedException(ArtworkRejectReason.Empty);
        if (bytes.Length > ArtworkLimits.MaxBytes) throw new ArtworkRejectedException(ArtworkRejectReason.TooLarge);
        format = Sniff(bytes) ?? throw new ArtworkRejectedException(ArtworkRejectReason.UnsupportedFormat);
        return bytes;
    }

    private static SKCodec OpenCodec(SKData data, ArtworkFormat format)
    {
        var codec = SKCodec.Create(data) ?? throw new ArtworkRejectedException(ArtworkRejectReason.Corrupt);
        var decoded = codec.EncodedFormat switch
        {
            SKEncodedImageFormat.Jpeg => ArtworkFormat.Jpeg,
            SKEncodedImageFormat.Png  => ArtworkFormat.Png,
            SKEncodedImageFormat.Webp => ArtworkFormat.Webp,
            _                         => (ArtworkFormat?)null,
        };
        if (decoded != format)
        {
            codec.Dispose();
            throw new ArtworkRejectedException(ArtworkRejectReason.Corrupt);
        }
        return codec;
    }

    private static ArtworkHeader ReadHeader(SKCodec codec, ArtworkFormat format)
    {
        var info = codec.Info;
        if (info.Width <= 0 || info.Height <= 0) throw new ArtworkRejectedException(ArtworkRejectReason.Corrupt);
        if ((long)info.Width * info.Height > ArtworkLimits.MaxPixels) throw new ArtworkRejectedException(ArtworkRejectReason.TooManyPixels);
        return new ArtworkHeader(format, info.Width, info.Height, codec.EncodedOrigin);
    }

    /******************************************************************
     *  Decoding
     ******************************************************************/

    /// <summary>
    ///     Validates and decodes <paramref name="bytes"/> into an sRGB RGBA bitmap with EXIF orientation applied. With
    ///     <paramref name="minWidth"/>, JPEG/WebP decode at the smallest supported scale whose display width is still
    ///     at least that wide (PNG always decodes at full size). The caller disposes the bitmap.
    /// </summary>
    /// <param name="bytes"> Image bytes. </param>
    /// <param name="minWidth"> Smallest display width the caller needs, or <see langword="null"/> for full size. </param>
    /// <param name="header"> The validated header. </param>
    /// <exception cref="ArtworkRejectedException"> A gate refused the image or the body is incomplete. </exception>
    public static SKBitmap Decode(byte[] bytes, int? minWidth, out ArtworkHeader header)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        using var data  = SKData.CreateCopy(CheckSizeAndMagic(bytes, out var format));
        using var codec = OpenCodec(data, format);
        header = ReadHeader(codec, format);

        var size = new SKSizeI(header.EncodedWidth, header.EncodedHeight);
        if (minWidth is { } wanted && wanted < header.Width)
        {
            for (var eighths = 1; eighths < 8; eighths++)
            {
                var scaled = codec.GetScaledDimensions(eighths / 8f);
                var displayWidth = header.SwapsAxes ? scaled.Height : scaled.Width;
                if (displayWidth >= wanted && scaled.Width > 0 && scaled.Height > 0)
                {
                    size = scaled;
                    break;
                }
            }
        }

        var alpha = codec.Info.AlphaType == SKAlphaType.Opaque ? SKAlphaType.Opaque : SKAlphaType.Premul;
        var bitmap = DecodeAt(codec, size, alpha)
                     ?? (size.Width != header.EncodedWidth ? DecodeAt(codec, new SKSizeI(header.EncodedWidth, header.EncodedHeight), alpha) : null)
                     ?? throw new ArtworkRejectedException(ArtworkRejectReason.Corrupt);
        if (header.Origin == SKEncodedOrigin.TopLeft) return bitmap;
        // A turned image needs a second buffer: halve it first (2×2 box, as Resize would afterwards) while it stays at
        // least minWidth wide, so a large PNG never costs two full-size buffers.
        if (minWidth is { } needed) bitmap = HalveWhileWider(bitmap, needed, header.SwapsAxes);
        return Orient(bitmap, header.Origin);
    }

    /// <summary> Halves <paramref name="bitmap"/> while its display width stays at least <paramref name="minWidth"/>; disposes what it replaces. </summary>
    private static SKBitmap HalveWhileWider(SKBitmap bitmap, int minWidth, bool swapsAxes)
    {
        while ((swapsAxes ? bitmap.Height : bitmap.Width) / 2 >= minWidth && bitmap.Width >= 2 && bitmap.Height >= 2)
        {
            var half = bitmap.Resize(new SKImageInfo(bitmap.Width / 2, bitmap.Height / 2, bitmap.ColorType, bitmap.AlphaType, bitmap.ColorSpace), HalvingSampling);
            bitmap.Dispose();
            bitmap = half ?? throw new ArtworkRejectedException(ArtworkRejectReason.TooManyPixels);
        }
        return bitmap;
    }

    private static SKBitmap? DecodeAt(SKCodec codec, SKSizeI size, SKAlphaType alpha)
    {
        var info = new SKImageInfo(size.Width, size.Height, SKColorType.Rgba8888, alpha, SKColorSpace.CreateSrgb());
        var bitmap = new SKBitmap();
        if (!bitmap.TryAllocPixels(info))
        {
            bitmap.Dispose();
            throw new ArtworkRejectedException(ArtworkRejectReason.TooManyPixels);
        }
        var result = codec.GetPixels(info, bitmap.GetPixels());
        if (result == SKCodecResult.Success) return bitmap;
        bitmap.Dispose();
        if (result == SKCodecResult.InvalidScale) return null;
        // IncompleteInput, ErrorInInput, … — a damaged body is never stored or served half-decoded.
        throw new ArtworkRejectedException(ArtworkRejectReason.Corrupt);
    }

    /// <summary> Applies an EXIF orientation (Skia's <c>SkEncodedOriginToMatrix</c>); disposes the input when it rotates. </summary>
    private static SKBitmap Orient(SKBitmap source, SKEncodedOrigin origin)
    {
        if (origin == SKEncodedOrigin.TopLeft) return source;
        float w = source.Width, h = source.Height;
        var matrix = origin switch
        {
            SKEncodedOrigin.TopRight    => new SKMatrix(-1, 0, w, 0, 1, 0, 0, 0, 1),
            SKEncodedOrigin.BottomRight => new SKMatrix(-1, 0, w, 0, -1, h, 0, 0, 1),
            SKEncodedOrigin.BottomLeft  => new SKMatrix(1, 0, 0, 0, -1, h, 0, 0, 1),
            SKEncodedOrigin.LeftTop     => new SKMatrix(0, 1, 0, 1, 0, 0, 0, 0, 1),
            SKEncodedOrigin.RightTop    => new SKMatrix(0, -1, h, 1, 0, 0, 0, 0, 1),
            SKEncodedOrigin.RightBottom => new SKMatrix(0, -1, h, -1, 0, w, 0, 0, 1),
            SKEncodedOrigin.LeftBottom  => new SKMatrix(0, 1, 0, -1, 0, w, 0, 0, 1),
            _                           => SKMatrix.Identity,
        };
        var swaps = origin is SKEncodedOrigin.LeftTop or SKEncodedOrigin.RightTop or SKEncodedOrigin.RightBottom or SKEncodedOrigin.LeftBottom;
        var info = new SKImageInfo(swaps ? source.Height : source.Width, swaps ? source.Width : source.Height,
                                   source.ColorType, source.AlphaType, source.ColorSpace);
        // Never `new SKBitmap(info)`: it throws a plain exception when memory is short. A refusal is a rejection.
        var oriented = new SKBitmap();
        if (!oriented.TryAllocPixels(info))
        {
            oriented.Dispose();
            source.Dispose();
            throw new ArtworkRejectedException(ArtworkRejectReason.TooManyPixels);
        }
        using (var canvas = new SKCanvas(oriented))
        {
            canvas.Clear(SKColors.Transparent);
            canvas.SetMatrix(matrix);
            canvas.DrawBitmap(source, 0, 0, new SKSamplingOptions(SKFilterMode.Nearest), null);   // exact 90° turns and flips
        }
        source.Dispose();
        return oriented;
    }

    /******************************************************************
     *  Resizing and encoding
     ******************************************************************/

    /// <summary>
    ///     A copy of <paramref name="source"/> scaled to <paramref name="width"/> (aspect kept, never wider than the
    ///     source): halving with a 2×2 box first while the source is at least twice as wide, then one Mitchell cubic
    ///     step — sharp without the aliasing a single large cubic reduction gives. The caller disposes the result.
    /// </summary>
    /// <param name="source"> The decoded image (not disposed). </param>
    /// <param name="width"> Target width (≤ source width). </param>
    public static SKBitmap Resize(SKBitmap source, int width)
    {
        width = Math.Clamp(width, 1, source.Width);
        var height = Math.Max(1, (int)Math.Round(source.Height * (double)width / source.Width, MidpointRounding.AwayFromZero));
        SKBitmap? owned = null;
        var current = source;
        try
        {
            while (current.Width / 2 >= width)
            {
                var half = current.Resize(new SKImageInfo(current.Width / 2, Math.Max(1, current.Height / 2), current.ColorType, current.AlphaType, current.ColorSpace),
                                          HalvingSampling) ?? throw new ArtworkRejectedException(ArtworkRejectReason.Corrupt);
                owned?.Dispose();
                owned = current = half;
            }
            if (current.Width == width && current.Height == height)
            {
                if (owned == null) return source.Copy();
                var result = owned;
                owned = null;
                return result;
            }
            return current.Resize(new SKImageInfo(width, height, current.ColorType, current.AlphaType, current.ColorSpace), FinalSampling)
                   ?? throw new ArtworkRejectedException(ArtworkRejectReason.Corrupt);
        }
        finally
        {
            owned?.Dispose();
        }
    }

    /// <summary> Whether every pixel is fully opaque. </summary>
    /// <param name="bitmap"> A decoded image. </param>
    public static bool IsOpaque(SKBitmap bitmap)
    {
        if (bitmap.AlphaType == SKAlphaType.Opaque) return true;
        using var pixmap = bitmap.PeekPixels();
        return pixmap.ComputeIsOpaque();
    }

    /// <summary>
    ///     Encodes a variant: opaque images as lossy WebP (quality <see cref="ArtworkLimits.WebpQuality"/> — about a
    ///     third smaller than JPEG at equal quality, decoded by every Chromium/Electron and current browser); images with
    ///     transparency (title logos) as PNG so their edges stay exact over any backdrop, or as WebP with alpha when
    ///     the PNG would exceed <see cref="ArtworkLimits.MaxServedBytes"/>. Both encoders are deterministic.
    /// </summary>
    /// <param name="bitmap"> The resized image. </param>
    /// <param name="keepAlpha"> Whether the original has transparency. </param>
    public static (byte[] Bytes, ArtworkFormat Format) EncodeVariant(SKBitmap bitmap, bool keepAlpha)
    {
        using var pixmap = bitmap.PeekPixels();
        if (keepAlpha)
        {
            using var png = pixmap.Encode(SKEncodedImageFormat.Png, 100);
            if (png != null && png.Size <= ArtworkLimits.MaxServedBytes) return (png.ToArray(), ArtworkFormat.Png);
            using var webpAlpha = pixmap.Encode(new SKWebpEncoderOptions(SKWebpEncoderCompression.Lossy, 90))
                                  ?? throw new ArtworkRejectedException(ArtworkRejectReason.Corrupt);
            return (webpAlpha.ToArray(), ArtworkFormat.Webp);
        }
        using var opaque = pixmap.WithAlphaType(SKAlphaType.Opaque);
        using var webp = opaque.Encode(new SKWebpEncoderOptions(SKWebpEncoderCompression.Lossy, ArtworkLimits.WebpQuality))
                         ?? throw new ArtworkRejectedException(ArtworkRejectReason.Corrupt);
        return (webp.ToArray(), ArtworkFormat.Webp);
    }

    /// <summary> Encodes an opaque generated original (artist mosaic) as JPEG (deterministic). </summary>
    /// <param name="bitmap"> The image. </param>
    public static byte[] EncodeJpeg(SKBitmap bitmap)
    {
        using var pixmap = bitmap.PeekPixels();
        using var data = pixmap.Encode(new SKJpegEncoderOptions(ArtworkLimits.JpegQuality, SKJpegEncoderDownsample.Downsample420, SKJpegEncoderAlphaOption.Ignore))
                         ?? throw new ArtworkRejectedException(ArtworkRejectReason.Corrupt);
        return data.ToArray();
    }
}
