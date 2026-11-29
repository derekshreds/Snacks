using FluentAssertions;
using SkiaSharp;
using Snacks.MediaServer.Catalog.Artwork;
using Xunit;

namespace Snacks.Tests.MediaServer.Catalog;

/// <summary>
///     EXIF orientation in the artwork pipeline: a turned image is shown the right way up at
///     its display size, and when a smaller result is wanted it is halved <i>before</i> it is turned, so turning never
///     needs a second buffer of the full decoded size. Images are synthesized; nothing is written.
/// </summary>
public sealed class ArtworkCodecTests
{
    /// <summary> A 400×200 JPEG, red on the left half and blue on the right, tagged EXIF orientation 6 (shown turned 90° clockwise). </summary>
    private static byte[] TurnedJpeg()
    {
        var jpeg = TestImages.Draw(400, 200, SKEncodedImageFormat.Jpeg, canvas =>
        {
            canvas.Clear(new SKColor(20, 40, 220));
            using var red = new SKPaint { Color = new SKColor(220, 30, 30) };
            canvas.DrawRect(0, 0, 200, 200, red);
        });
        // APP1 "Exif": little-endian TIFF header, one IFD entry Orientation (0x0112, SHORT, 1) = 6, no next IFD.
        byte[] app1 =
        [
            0xFF, 0xE1, 0x00, 0x22,
            (byte)'E', (byte)'x', (byte)'i', (byte)'f', 0x00, 0x00,
            0x49, 0x49, 0x2A, 0x00, 0x08, 0x00, 0x00, 0x00,
            0x01, 0x00,
            0x12, 0x01, 0x03, 0x00, 0x01, 0x00, 0x00, 0x00, 0x06, 0x00, 0x00, 0x00,
            0x00, 0x00, 0x00, 0x00,
        ];
        return [.. jpeg[..2], .. app1, .. jpeg[2..]];
    }

    private static void ShouldBeRedAboveBlue(SKBitmap bitmap)
    {
        var top = bitmap.GetPixel(bitmap.Width / 2, bitmap.Height / 8);
        var bottom = bitmap.GetPixel(bitmap.Width / 2, bitmap.Height * 7 / 8);
        top.Red.Should().BeGreaterThan(150, "the left half of the stored image is the top of the turned one");
        top.Blue.Should().BeLessThan(100);
        bottom.Blue.Should().BeGreaterThan(150);
        bottom.Red.Should().BeLessThan(100);
    }

    [Fact]
    public void A_turned_image_is_shown_upright_at_its_display_size()
    {
        var jpeg = TurnedJpeg();
        var header = ArtworkCodec.Inspect(jpeg);
        header.Origin.Should().Be(SKEncodedOrigin.RightTop);
        (header.Width, header.Height).Should().Be((200, 400));

        using var full = ArtworkCodec.Decode(jpeg, null, out _);
        (full.Width, full.Height).Should().Be((200, 400));
        ShouldBeRedAboveBlue(full);
    }

    [Fact]
    public void A_turned_image_is_halved_before_it_is_turned_when_a_small_result_is_wanted()
    {
        var jpeg = TurnedJpeg();

        // The decoder's smallest scale (1/8) gives a 25 px wide display; the halving step then goes to 12 px — still at
        // least the 10 px wanted — before the turn, so the turn only ever copies the small image.
        using var small = ArtworkCodec.Decode(jpeg, 10, out var header);

        header.Origin.Should().Be(SKEncodedOrigin.RightTop);
        small.Width.Should().BeInRange(10, 19, "halved while the display width stays at least the 10 px wanted");
        small.Height.Should().BeInRange(small.Width * 2 - 1, small.Width * 2 + 1, "still portrait: halved, then turned");
        ShouldBeRedAboveBlue(small);
    }
}
