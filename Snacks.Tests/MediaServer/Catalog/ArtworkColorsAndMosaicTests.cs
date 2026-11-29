using FluentAssertions;
using SkiaSharp;
using Snacks.MediaServer.Catalog.Artwork;
using Xunit;

namespace Snacks.Tests.MediaServer.Catalog;

/// <summary>
///     Ambient colors (<see cref="ArtworkColorPicker"/>) on synthetic images — deterministic, legible light text on the
///     background, an accent that stands out — and the artist image (<see cref="IArtworkStore.ComposeArtistImageAsync"/>):
///     2×2 mosaic from four covers in order, the newest cover below four, memoized per cover set.
/// </summary>
public sealed class ArtworkColorsAndMosaicTests
{
    /******************************************************************
     *  Colors
     ******************************************************************/

    [Theory]
    [InlineData(200, 30, 30)]
    [InlineData(250, 240, 230)]
    [InlineData(10, 120, 40)]
    [InlineData(30, 60, 200)]
    [InlineData(255, 255, 255)]
    [InlineData(0, 0, 0)]
    public void Background_takes_white_text_at_7_to_1_and_the_accent_stands_out_by_3_to_1(int r, int g, int b)
    {
        using var image = TestImages.Decode(TestImages.Solid(120, 80, new SKColor((byte)r, (byte)g, (byte)b), SKEncodedImageFormat.Png));

        var colors = ArtworkColorPicker.Pick(image)!;

        var background = ArtworkColorPicker.ParseHex(colors.Background);
        var accent = ArtworkColorPicker.ParseHex(colors.Accent);
        ArtworkColorPicker.Contrast((255, 255, 255), background).Should().BeGreaterThanOrEqualTo(ArtworkColorPicker.BackgroundContrast);
        ArtworkColorPicker.Contrast(accent, background).Should().BeGreaterThanOrEqualTo(ArtworkColorPicker.AccentContrast);
        colors.ToJson().Should().MatchRegex("^\\{\"background\":\"#[0-9a-f]{6}\",\"accent\":\"#[0-9a-f]{6}\"\\}$");
    }

    [Fact]
    public void Colors_are_deterministic_and_pinned()
    {
        var bytes = TestImages.Split(160, 90, new SKColor(20, 40, 110), new SKColor(240, 130, 20), 0.8);
        using var first = TestImages.Decode(bytes);
        using var second = TestImages.Decode(bytes);

        var colors = ArtworkColorPicker.Pick(first)!;

        ArtworkColorPicker.Pick(second).Should().Be(colors);
        // Pinned output of the documented algorithm: a change here changes every stored ColorsJson.
        (colors.Background, colors.Accent).Should().Be(("#1d2d65", "#f08214"));
        colors.ToJson().Should().Be("""{"background":"#1d2d65","accent":"#f08214"}""");
    }

    [Fact]
    public void The_dominant_color_tints_the_background_and_the_vivid_minority_becomes_the_accent()
    {
        using var image = TestImages.Decode(TestImages.Split(200, 100, new SKColor(25, 35, 120), new SKColor(250, 140, 20), 0.75));

        var colors = ArtworkColorPicker.Pick(image)!;

        var (br, bg, bb) = ArtworkColorPicker.ParseHex(colors.Background);
        bb.Should().BeGreaterThan(br).And.BeGreaterThan(bg, "navy covers three quarters of the image");
        var (ar, ag, ab) = ArtworkColorPicker.ParseHex(colors.Accent);
        ar.Should().BeGreaterThan(ab, "the orange quarter is the most vivid color");
        ar.Should().BeGreaterThanOrEqualTo(ag);
    }

    [Fact]
    public void A_colourless_image_gets_a_neutral_accent_and_a_mostly_transparent_logo_gets_none()
    {
        using var gray = TestImages.Decode(TestImages.Split(100, 100, new SKColor(60, 60, 60), new SKColor(180, 180, 180), 0.6));
        var colors = ArtworkColorPicker.Pick(gray)!;
        var (r, g, b) = ArtworkColorPicker.ParseHex(colors.Accent);
        (Math.Max(r, Math.Max(g, b)) - Math.Min(r, Math.Min(g, b))).Should().BeLessThan(40, "no hue is invented for a gray image");

        using var thin = TestImages.Decode(TestImages.Logo(400, 400, SKColors.Red, blockShare: 0.002f));
        ArtworkColorPicker.Pick(thin).Should().BeNull("too few opaque pixels to say anything");
        ArtworkColors.Parse("{\"background\":\"#ZZZZZZ\",\"accent\":\"#000000\"}").Should().BeNull();
        ArtworkColors.Parse(colors.ToJson()).Should().Be(colors);
    }

    /******************************************************************
     *  Artist mosaic
     ******************************************************************/

    [Fact]
    public async Task Four_covers_make_a_2x2_mosaic_in_order_that_is_reused_while_the_set_is_unchanged()
    {
        using var harness = new ArtworkStoreHarness();
        var colors = new[] { SKColors.Red, SKColors.Lime, SKColors.Blue, SKColors.Yellow, SKColors.Magenta };
        var keys = new List<string>();
        foreach (var color in colors)
            keys.Add((await harness.Store.IngestFromBytesAsync(TestImages.Solid(600, 600, color), CancellationToken.None)).Key);

        var mosaic = (await harness.Store.ComposeArtistImageAsync(keys, CancellationToken.None))!;

        mosaic.Created.Should().BeTrue();
        (mosaic.Width, mosaic.Height, mosaic.Format).Should().Be((1000, 1000, ArtworkFormat.Jpeg));
        keys.Should().NotContain(mosaic.Key);
        using (var image = TestImages.Decode(File.ReadAllBytes(harness.OriginalPath(mosaic.Key))))
        {
            Near(image.GetPixel(250, 250), SKColors.Red).Should().BeTrue("tile 1 (newest) is top-left");
            Near(image.GetPixel(750, 250), SKColors.Lime).Should().BeTrue();
            Near(image.GetPixel(250, 750), SKColors.Blue).Should().BeTrue();
            Near(image.GetPixel(750, 750), SKColors.Yellow).Should().BeTrue("only the four newest covers are used");
        }

        var originals = harness.Originals().Count();
        var again = (await harness.Store.ComposeArtistImageAsync(keys, CancellationToken.None))!;
        (again.Key, again.Created).Should().Be((mosaic.Key, false));
        harness.Originals().Should().HaveCount(originals, "an unchanged cover set is a memo hit");

        var reordered = (await harness.Store.ComposeArtistImageAsync([keys[1], keys[0], keys[2], keys[3]], CancellationToken.None))!;
        reordered.Key.Should().NotBe(mosaic.Key, "a changed set (or order) is rendered again");
    }

    [Fact]
    public async Task Fewer_than_four_covers_give_the_newest_cover_and_none_gives_nothing()
    {
        using var harness = new ArtworkStoreHarness();
        var newest = (await harness.Store.IngestFromBytesAsync(TestImages.Solid(500, 500, SKColors.Orange), CancellationToken.None)).Key;
        var older = (await harness.Store.IngestFromBytesAsync(TestImages.Solid(500, 500, SKColors.Purple), CancellationToken.None)).Key;
        var unknown = new string('e', 64);

        (await harness.Store.ComposeArtistImageAsync([unknown, newest, older, "not-a-key"], CancellationToken.None))!.Key.Should().Be(newest);
        (await harness.Store.ComposeArtistImageAsync([older], CancellationToken.None))!.Key.Should().Be(older);
        (await harness.Store.ComposeArtistImageAsync([], CancellationToken.None)).Should().BeNull();
        (await harness.Store.ComposeArtistImageAsync([unknown], CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task Portrait_and_small_covers_are_centre_cropped_and_scaled_into_their_tiles()
    {
        using var harness = new ArtworkStoreHarness();
        var keys = new List<string>();
        // A portrait cover: a red band in the middle third, black above and below (the crop keeps the middle).
        keys.Add((await harness.Store.IngestFromBytesAsync(TestImages.Draw(300, 900, SKEncodedImageFormat.Png, canvas =>
        {
            canvas.Clear(SKColors.Black);
            using var paint = new SKPaint { Color = SKColors.Red };
            canvas.DrawRect(0, 300, 300, 300, paint);
        }), CancellationToken.None)).Key);
        foreach (var color in new[] { SKColors.Lime, SKColors.Blue, SKColors.White })
            keys.Add((await harness.Store.IngestFromBytesAsync(TestImages.Solid(120, 120, color), CancellationToken.None)).Key);

        var mosaic = (await harness.Store.ComposeArtistImageAsync(keys, CancellationToken.None))!;

        using var image = TestImages.Decode(File.ReadAllBytes(harness.OriginalPath(mosaic.Key)));
        Near(image.GetPixel(250, 250), SKColors.Red).Should().BeTrue();
        Near(image.GetPixel(250, 20), SKColors.Red).Should().BeTrue("the square crop of a 300×900 cover is its middle 300×300");
        Near(image.GetPixel(990, 990), SKColors.White).Should().BeTrue("a 120 px cover is scaled up to fill its tile");
    }

    private static bool Near(SKColor actual, SKColor expected, int tolerance = 40)
        => Math.Abs(actual.Red - expected.Red) <= tolerance && Math.Abs(actual.Green - expected.Green) <= tolerance
           && Math.Abs(actual.Blue - expected.Blue) <= tolerance;
}
