using System.Net;
using System.Security.Cryptography;
using FluentAssertions;
using Serilog.Core;
using Serilog.Events;
using SkiaSharp;
using Snacks.MediaServer.Catalog.Artwork;
using Snacks.MediaServer.Catalog.Providers;
using Snacks.Tests.MediaServer.Playback;
using Xunit;

namespace Snacks.Tests.MediaServer.Catalog;

/// <summary>
///     The artwork store: validation gates (size, magic bytes, header dimensions before decode, complete
///     decode), content keys, the image.tmdb.org-only URL ingest with a streaming cut-off, key validation on every read
///     path, enumerated never-upscaled variants, single-flight renders, the LRU variant budget and the garbage collector's
///     grace period. An original that cannot be decoded is decoded once per signature (its info and length) and later asks
///     answer "no image" at once — never hiding a width already made — and a changed original is decoded again; an original
///     that cannot be read is no image for that ask, not an error, and is served once it can be read. All images are
///     synthetic; no test uses the network.
/// </summary>
public sealed class ArtworkStoreTests
{
    /******************************************************************
     *  Ingest and validation
     ******************************************************************/

    [Theory]
    [InlineData(SKEncodedImageFormat.Jpeg, ArtworkFormat.Jpeg)]
    [InlineData(SKEncodedImageFormat.Png, ArtworkFormat.Png)]
    [InlineData(SKEncodedImageFormat.Webp, ArtworkFormat.Webp)]
    public async Task A_raster_image_is_stored_under_the_full_sha256_of_its_bytes(SKEncodedImageFormat encoding, ArtworkFormat format)
    {
        using var harness = new ArtworkStoreHarness();
        var bytes = TestImages.Solid(300, 200, new SKColor(40, 90, 160), encoding);

        var first = await harness.Store.IngestFromBytesAsync(bytes, CancellationToken.None);

        first.Key.Should().Be(Convert.ToHexStringLower(SHA256.HashData(bytes))).And.HaveLength(64);
        (first.Width, first.Height, first.Format, first.Created).Should().Be((300, 200, format, true));
        first.ColorsJson.Should().MatchRegex("^\\{\"background\":\"#[0-9a-f]{6}\",\"accent\":\"#[0-9a-f]{6}\"\\}$");
        File.ReadAllBytes(harness.OriginalPath(first.Key)).Should().Equal(bytes, "the original is kept byte for byte");

        var again = await harness.Store.IngestFromBytesAsync(bytes, CancellationToken.None);
        again.Should().Be(first with { Created = false }, "identical bytes are recognized without a second decode");
        harness.Originals().Should().ContainSingle();
    }

    [Theory]
    [InlineData("svg")]
    [InlineData("svg-script")]
    [InlineData("svg-dtd")]
    [InlineData("gif")]
    [InlineData("bmp")]
    [InlineData("html")]
    [InlineData("text")]
    public async Task Svg_and_every_non_jpeg_png_webp_payload_is_refused_by_magic_bytes(string kind)
    {
        using var harness = new ArtworkStoreHarness();
        var bytes = kind switch
        {
            "svg"        => TestImages.Svg("<defs><linearGradient id='g'/></defs><rect fill='url(#g)' width='5' height='5'/>"),
            "svg-script" => TestImages.Svg("<script>alert(1)</script>"),
            "svg-dtd"    => "<?xml version='1.0'?><!DOCTYPE svg [<!ENTITY x SYSTEM 'file:///etc/passwd'>]><svg xmlns='http://www.w3.org/2000/svg'>&x;</svg>"u8.ToArray(),
            "gif"        => [(byte)'G', (byte)'I', (byte)'F', (byte)'8', (byte)'9', (byte)'a', 1, 0, 1, 0, 0, 0, 0, (byte)';'],
            "bmp"        => [(byte)'B', (byte)'M', 0x3A, 0, 0, 0, 0, 0, 0, 0, 0x36, 0, 0, 0],
            "html"       => "<!doctype html><img src=x onerror=alert(1)>"u8.ToArray(),
            _            => "not an image"u8.ToArray(),
        };

        var act = () => harness.Store.IngestFromBytesAsync(bytes, CancellationToken.None);

        (await act.Should().ThrowAsync<ArtworkRejectedException>()).Which.Reason.Should().Be(ArtworkRejectReason.UnsupportedFormat);
        Directory.Exists(Path.Combine(harness.Root, "originals")).Should().BeFalse("nothing is written for a refused image");
    }

    [Fact]
    public async Task A_header_claiming_more_than_40_megapixels_is_refused_before_any_decode()
    {
        using var harness = new ArtworkStoreHarness();
        foreach (var bytes in new[] { TestImages.PngClaiming(10_000, 5_000), TestImages.JpegClaiming(8_000, 6_000), TestImages.PngClaiming(40_001, 1_000) })
        {
            bytes.Length.Should().BeLessThan(1024, "the claim has no body behind it");
            var act = () => harness.Store.IngestFromBytesAsync(bytes, CancellationToken.None);
            (await act.Should().ThrowAsync<ArtworkRejectedException>()).Which.Reason.Should().Be(ArtworkRejectReason.TooManyPixels);
        }
        // Just under the limit the header passes, and the missing body is caught by the full-decode rule.
        var underLimit = () => harness.Store.IngestFromBytesAsync(TestImages.PngClaiming(2_000, 2_000), CancellationToken.None);
        (await underLimit.Should().ThrowAsync<ArtworkRejectedException>()).Which.Reason.Should().Be(ArtworkRejectReason.Corrupt);
        harness.Originals().Should().BeEmpty();
    }

    [Fact]
    public async Task More_than_20_MB_is_refused_for_bytes_and_files_and_a_truncated_body_is_refused()
    {
        using var harness = new ArtworkStoreHarness();
        var huge = new byte[ArtworkLimits.MaxBytes + 1];
        huge[0] = 0xFF; huge[1] = 0xD8; huge[2] = 0xFF;
        var bytes = () => harness.Store.IngestFromBytesAsync(huge, CancellationToken.None);
        (await bytes.Should().ThrowAsync<ArtworkRejectedException>()).Which.Reason.Should().Be(ArtworkRejectReason.TooLarge);

        var file = Path.Combine(harness.Root, "huge.jpg");
        await File.WriteAllBytesAsync(file, huge);
        var fromFile = () => harness.Store.IngestFromFileAsync(file, CancellationToken.None);
        (await fromFile.Should().ThrowAsync<ArtworkRejectedException>()).Which.Reason.Should().Be(ArtworkRejectReason.TooLarge);

        var png = TestImages.Split(200, 200, SKColors.Red, SKColors.Blue, 0.5);
        var truncated = () => harness.Store.IngestFromBytesAsync(png[..(png.Length / 2)], CancellationToken.None);
        (await truncated.Should().ThrowAsync<ArtworkRejectedException>()).Which.Reason.Should().Be(ArtworkRejectReason.Corrupt);

        var relative = () => harness.Store.IngestFromFileAsync("cover.jpg", CancellationToken.None);
        (await relative.Should().ThrowAsync<ArtworkRejectedException>()).Which.Reason.Should().Be(ArtworkRejectReason.RefusedSource);
        harness.Originals().Should().BeEmpty();
    }

    /******************************************************************
     *  URL ingest
     ******************************************************************/

    [Theory]
    [InlineData("http://image.tmdb.org/t/p/w500/poster.jpg")]
    [InlineData("https://image.tmdb.org.evil.test/t/p/w500/poster.jpg")]
    [InlineData("https://evil.test/t/p/w500/poster.jpg")]
    [InlineData("https://image.tmdb.org:8443/t/p/w500/poster.jpg")]
    [InlineData("https://user:secret@image.tmdb.org/t/p/w500/poster.jpg")]
    [InlineData("https://image.tmdb.org/t/p/w500/poster.jpg?redirect=https://evil.test")]
    [InlineData("https://image.tmdb.org/t/p/w500/poster.jpg#x")]
    [InlineData("https://image.tmdb.org/t/p/w500/../../../etc/passwd.jpg")]
    [InlineData("https://image.tmdb.org/t/p/w500/%2e%2e/poster.jpg")]
    [InlineData("https://image.tmdb.org/t/p/w500/logo.svg")]
    [InlineData("https://image.tmdb.org/other/poster.jpg")]
    [InlineData("file:///etc/passwd")]
    public async Task Url_ingest_refuses_everything_but_https_image_tmdb_org_before_any_request(string url)
    {
        var network = new NetworkBlockedHandler();
        using var harness = new ArtworkStoreHarness(network);

        var act = () => harness.Store.IngestFromUrlAsync(new Uri(url), CancellationToken.None);

        (await act.Should().ThrowAsync<ArtworkRejectedException>()).Which.Reason.Should().Be(ArtworkRejectReason.RefusedSource);
        network.Attempts.Should().Be(0);
    }

    [Fact]
    public async Task Url_ingest_downloads_without_credentials_and_classifies_failures()
    {
        var image = TestImages.Solid(64, 96, SKColors.DarkOliveGreen);
        var handler = new RecordingHandler(request => request.RequestUri!.AbsolutePath switch
        {
            "/t/p/w780/poster.jpg"  => Responses.Image(image, "application/octet-stream"),   // the declared type is ignored; magic bytes decide
            "/t/p/w780/missing.jpg" => Responses.Status(HttpStatusCode.NotFound),
            "/t/p/w780/busy.jpg"    => Responses.Status(HttpStatusCode.BadGateway),
            _                       => Responses.Status(HttpStatusCode.Forbidden),
        });
        using var harness = new ArtworkStoreHarness(handler);

        var stored = await harness.Store.IngestFromUrlAsync(new Uri("https://image.tmdb.org/t/p/w780/poster.jpg"), CancellationToken.None);
        stored!.Key.Should().Be(ArtworkKeys.Compute(image));
        handler.Requests.Single().Authorization.Should().BeNull();

        (await harness.Store.IngestFromUrlAsync(new Uri("https://image.tmdb.org/t/p/w780/missing.jpg"), CancellationToken.None)).Should().BeNull();
        var busy = () => harness.Store.IngestFromUrlAsync(new Uri("https://image.tmdb.org/t/p/w780/busy.jpg"), CancellationToken.None);
        (await busy.Should().ThrowAsync<MetadataProviderException>()).Which.Kind.Should().Be(MetadataErrorKind.Transient);
        var refused = () => harness.Store.IngestFromUrlAsync(new Uri("https://image.tmdb.org/t/p/w780/forbidden.jpg"), CancellationToken.None);
        (await refused.Should().ThrowAsync<MetadataProviderException>()).Which.Kind.Should().Be(MetadataErrorKind.Permanent);
    }

    [Fact]
    public async Task Url_ingest_stops_reading_an_oversized_body_without_a_length()
    {
        var stream = new EndlessJpegStream();
        var handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(stream) });
        using var harness = new ArtworkStoreHarness(handler);

        var act = () => harness.Store.IngestFromUrlAsync(new Uri("https://image.tmdb.org/t/p/original/backdrop.jpg"), CancellationToken.None);

        (await act.Should().ThrowAsync<ArtworkRejectedException>()).Which.Reason.Should().Be(ArtworkRejectReason.TooLarge);
        stream.Served.Should().BeLessThan(ArtworkLimits.MaxBytes + 1024 * 1024, "the download is cut off at the limit, not read to the end");
    }

    [Fact]
    public async Task A_declared_length_over_the_limit_is_refused_without_reading_the_body()
    {
        var stream = new EndlessJpegStream();
        var handler = new RecordingHandler(_ =>
        {
            var content = new StreamContent(stream);
            content.Headers.ContentLength = ArtworkLimits.MaxBytes + 1L;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        });
        using var harness = new ArtworkStoreHarness(handler);

        var act = () => harness.Store.IngestFromUrlAsync(new Uri("https://image.tmdb.org/t/p/original/backdrop.jpg"), CancellationToken.None);

        (await act.Should().ThrowAsync<ArtworkRejectedException>()).Which.Reason.Should().Be(ArtworkRejectReason.TooLarge);
        stream.Served.Should().Be(0);
    }

    /******************************************************************
     *  Keys and variants
     ******************************************************************/

    [Theory]
    [InlineData("../../../../etc/passwd")]
    [InlineData("..%2F..%2Foriginals")]
    [InlineData("ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789")]
    [InlineData("abcdef0123456789abcdef0123456789abcdef0123456789abcdef012345678")]
    [InlineData("abcdef0123456789abcdef0123456789abcdef0123456789abcdef01234567890")]
    [InlineData("ab/def0123456789abcdef0123456789abcdef0123456789abcdef0123456789")]
    [InlineData("abcdef0123456789abcdef0123456789abcdef0123456789abcdef012345678\n")]
    [InlineData("gbcdef0123456789abcdef0123456789abcdef0123456789abcdef0123456789")]
    [InlineData("")]
    public async Task Invalid_keys_never_reach_the_file_system(string key)
    {
        using var harness = new ArtworkStoreHarness();
        var real = await harness.Store.IngestFromBytesAsync(TestImages.Solid(40, 40, SKColors.Teal), CancellationToken.None);

        ArtworkKeys.IsValid(key).Should().BeFalse();
        harness.Store.GetInfo(key).Should().BeNull();
        (await harness.Store.OpenVariantAsync(key, 32, CancellationToken.None)).Should().BeNull();
        ArtworkKeys.IsValid(real.Key).Should().BeTrue();
    }

    [Fact]
    public async Task Variants_render_enumerated_widths_or_the_originals_own_width_and_never_upscale()
    {
        using var harness = new ArtworkStoreHarness();
        var key = (await harness.Store.IngestFromBytesAsync(TestImages.Split(1000, 500, SKColors.Red, SKColors.Navy, 0.5), CancellationToken.None)).Key;

        var notEnumerated = () => harness.Store.OpenVariantAsync(key, 100, CancellationToken.None);
        await notEnumerated.Should().ThrowAsync<ArgumentOutOfRangeException>();

        var half = (await harness.Store.OpenVariantAsync(key, 500, CancellationToken.None))!;
        half.ContentType.Should().Be("image/webp");
        half.ETag.Should().Be($"\"{key}-500\"");
        var (_, image) = await VariantReader.ReadAsync(half);
        (image.Width, image.Height).Should().Be((500, 250));

        foreach (var requested in new int?[] { 1280, 3840, null })
        {
            var variant = (await harness.Store.OpenVariantAsync(key, requested, CancellationToken.None))!;
            variant.Width.Should().Be(1000, "a request above the original is served at the original's own width — never a smaller enumerated width");
            variant.ETag.Should().Be($"\"{key}-1000\"");
            var (_, decoded) = await VariantReader.ReadAsync(variant);
            (decoded.Width, decoded.Height).Should().Be((1000, 500));
        }
        (await harness.Store.OpenVariantAsync(key, 780, CancellationToken.None))!.Width.Should().Be(780, "enumerated widths at or below the original stay exact");
        harness.Variants().Select(v => v.Name).Should().BeEquivalentTo(["500.webp", "780.webp", "1000.webp"], "one native-width variant at most");
        ArtworkKeys.EffectiveWidth(20, 32).Should().BeNull();
        ArtworkKeys.EffectiveWidth(3840, null).Should().Be(3840);
        ArtworkKeys.EffectiveWidth(5000, null).Should().Be(3840, "the largest variant is bounded at 3840");
        ArtworkKeys.EffectiveWidth(2000, 92).Should().Be(92);
        ArtworkKeys.EffectiveWidth(499, 500).Should().Be(499, "a 499 px logo asked for at 500 is not sent at 342");
        ArtworkKeys.EffectiveWidth(499, 342).Should().Be(342);
        ArtworkKeys.EffectiveWidth(31, null).Should().BeNull();
        ArtworkStore.IsVariantFileName("1000.webp").Should().BeTrue("native-width variants are indexed and trimmed like the others");
        ArtworkStore.IsVariantFileName("3841.webp").Should().BeFalse();
        ArtworkStore.IsVariantFileName("31.png").Should().BeFalse();
        ArtworkStore.IsVariantFileName("0499.png").Should().BeFalse("only canonical names");
    }

    [Fact]
    public async Task An_original_narrower_than_32_px_is_served_as_is()
    {
        using var harness = new ArtworkStoreHarness();
        var bytes = TestImages.Solid(20, 30, SKColors.Gold, SKEncodedImageFormat.Png);
        var key = (await harness.Store.IngestFromBytesAsync(bytes, CancellationToken.None)).Key;

        var variant = (await harness.Store.OpenVariantAsync(key, 3840, CancellationToken.None))!;

        (variant.ContentType, variant.Width).Should().Be(("image/png", 20));
        var (served, _) = await VariantReader.ReadAsync(variant);
        served.Should().Equal(bytes);
        harness.Store.RendersStarted.Should().Be(0);
    }

    [Fact]
    public async Task Transparent_images_keep_their_alpha_and_opaque_ones_become_webp()
    {
        using var harness = new ArtworkStoreHarness();
        var logo = await harness.Store.IngestFromBytesAsync(TestImages.Logo(800, 200, SKColors.White), CancellationToken.None);
        var opaquePng = await harness.Store.IngestFromBytesAsync(TestImages.Solid(800, 200, SKColors.White, SKEncodedImageFormat.Png), CancellationToken.None);

        harness.Store.GetInfo(logo.Key)!.HasAlpha.Should().BeTrue();
        harness.Store.GetInfo(opaquePng.Key)!.HasAlpha.Should().BeFalse();

        var logoVariant = (await harness.Store.OpenVariantAsync(logo.Key, 342, CancellationToken.None))!;
        logoVariant.ContentType.Should().Be("image/png");
        var (_, decoded) = await VariantReader.ReadAsync(logoVariant);
        decoded.GetPixel(300, 40).Alpha.Should().Be(0, "the transparent half stays transparent");
        decoded.GetPixel(20, 40).Alpha.Should().Be(255);

        (await harness.Store.OpenVariantAsync(opaquePng.Key, 342, CancellationToken.None))!.ContentType.Should().Be("image/webp");
    }

    [Fact]
    public async Task Concurrent_requests_for_one_variant_share_one_render_and_a_restart_serves_it_from_disk()
    {
        using var harness = new ArtworkStoreHarness();
        var key = (await harness.Store.IngestFromBytesAsync(TestImages.Split(2000, 1200, SKColors.Orange, SKColors.Black, 0.3), CancellationToken.None)).Key;

        var variants = await Task.WhenAll(Enumerable.Range(0, 24).Select(_ => Task.Run(() => harness.Store.OpenVariantAsync(key, 1280, CancellationToken.None))));

        harness.Store.RendersStarted.Should().Be(1);
        var lengths = new List<long>();
        foreach (var variant in variants)
        {
            lengths.Add(variant!.Length);
            await variant.Stream.DisposeAsync();
        }
        lengths.Distinct().Should().ContainSingle();

        var restarted = harness.NewStore();
        var again = (await restarted.OpenVariantAsync(key, 1280, CancellationToken.None))!;
        await again.Stream.DisposeAsync();
        restarted.RendersStarted.Should().Be(0, "the variant cache survives a restart");
    }

    [Fact]
    public async Task The_variant_budget_evicts_least_recently_used_variants_and_never_an_original()
    {
        using var harness = new ArtworkStoreHarness();
        var keys = new List<string>();
        for (var i = 0; i < 4; i++)
            keys.Add((await harness.Store.IngestFromBytesAsync(Noise(1400, 900, seed: i), CancellationToken.None)).Key);
        foreach (var key in keys)
            foreach (var width in new[] { 185, 342, 500 })
                await (await harness.Store.OpenVariantAsync(key, width, CancellationToken.None))!.Stream.DisposeAsync();
        var total = harness.Variants().Sum(v => v.Length);
        harness.Variants().Should().HaveCount(12);

        // The first title's variants were rendered first, but are the most recently used now.
        foreach (var width in new[] { 185, 342, 500 })
            await (await harness.Store.OpenVariantAsync(keys[0], width, CancellationToken.None))!.Stream.DisposeAsync();
        harness.Options.VariantBudgetOverride = total / 2;
        var trim = await harness.Store.TrimVariantsAsync(CancellationToken.None);

        trim.Deleted.Should().BeGreaterThan(0);
        harness.Variants().Sum(v => v.Length).Should().BeLessThanOrEqualTo(total / 2);
        harness.Variants().Select(v => v.Directory!.Name).Should().Contain(keys[0], "recently used variants survive")
               .And.NotContain(keys[1], "the least recently used go first");
        harness.Originals().Should().HaveCount(4, "eviction only ever touches the variant tree");
        foreach (var key in keys)
        {
            File.Exists(harness.OriginalPath(key)).Should().BeTrue();
            var regenerated = (await harness.Store.OpenVariantAsync(key, 342, CancellationToken.None))!;
            regenerated.Length.Should().BeGreaterThan(0, "an evicted variant renders again on demand");
            await regenerated.Stream.DisposeAsync();
        }
    }

    /******************************************************************
     *  Garbage collection
     ******************************************************************/

    [Fact]
    public async Task Collection_removes_only_unreferenced_originals_past_their_grace_and_never_foreign_files()
    {
        using var harness = new ArtworkStoreHarness();
        var kept = (await harness.Store.IngestFromBytesAsync(TestImages.Solid(400, 300, SKColors.Red), CancellationToken.None)).Key;
        var dropped = (await harness.Store.IngestFromBytesAsync(TestImages.Solid(400, 300, SKColors.Blue), CancellationToken.None)).Key;
        await (await harness.Store.OpenVariantAsync(dropped, 342, CancellationToken.None))!.Stream.DisposeAsync();
        var foreign = Path.Combine(harness.Root, "originals", "family.jpg");
        await File.WriteAllTextAsync(foreign, "keep");
        var misplaced = Path.Combine(harness.Root, "originals", new string('a', 64));
        await File.WriteAllTextAsync(misplaced, "not where the store puts keys");
        File.SetLastWriteTimeUtc(misplaced, DateTime.UtcNow.AddDays(-30));
        var referenced = new HashSet<string> { kept };

        var early = await harness.Store.CollectGarbageAsync(referenced, CancellationToken.None);
        early.OriginalsDeleted.Should().Be(0, "an unreferenced original is kept through its grace period (the catalog write may still be coming)");

        harness.Time.Offset = harness.Options.OriginalGrace + TimeSpan.FromMinutes(1);
        var late = await harness.Store.CollectGarbageAsync(referenced, CancellationToken.None);

        late.OriginalsDeleted.Should().Be(1);
        File.Exists(harness.OriginalPath(kept)).Should().BeTrue();
        File.Exists(harness.OriginalPath(dropped)).Should().BeFalse();
        File.Exists(harness.OriginalPath(dropped) + ".json").Should().BeFalse();
        Directory.Exists(ArtworkStore.VariantDirectory(harness.Root, dropped)).Should().BeFalse("its variants go with it");
        harness.Store.GetInfo(dropped).Should().BeNull();
        (await harness.Store.OpenVariantAsync(dropped, 342, CancellationToken.None)).Should().BeNull();
        File.ReadAllText(foreign).Should().Be("keep");
        File.Exists(misplaced).Should().BeTrue();
    }

    [Fact]
    public async Task Re_ingesting_an_unreferenced_original_restarts_its_grace_so_a_concurrent_collection_keeps_it()
    {
        using var harness = new ArtworkStoreHarness();
        var bytes = TestImages.Solid(300, 300, SKColors.Purple);
        var key = (await harness.Store.IngestFromBytesAsync(bytes, CancellationToken.None)).Key;

        harness.Time.Offset = harness.Options.OriginalGrace + TimeSpan.FromHours(1);
        (await harness.Store.IngestFromBytesAsync(bytes, CancellationToken.None)).Created.Should().BeFalse();
        var collected = await harness.Store.CollectGarbageAsync(new HashSet<string>(), CancellationToken.None);

        collected.OriginalsDeleted.Should().Be(0);
        File.Exists(harness.OriginalPath(key)).Should().BeTrue();
    }

    [Fact]
    public async Task A_missing_info_file_is_rebuilt_from_the_original()
    {
        using var harness = new ArtworkStoreHarness();
        var key = (await harness.Store.IngestFromBytesAsync(TestImages.Solid(600, 400, SKColors.SeaGreen), CancellationToken.None)).Key;
        File.Delete(harness.OriginalPath(key) + ".json");

        var restarted = harness.NewStore();
        var variant = (await restarted.OpenVariantAsync(key, 342, CancellationToken.None))!;
        await variant.Stream.DisposeAsync();

        variant.Width.Should().Be(342);
        restarted.GetInfo(key)!.Width.Should().Be(600);
    }

    /******************************************************************
     *  Helpers
     ******************************************************************/

    /// <summary> A deterministic noisy JPEG (compresses poorly, so variants are a realistic size). </summary>
    private static byte[] Noise(int width, int height, int seed)
    {
        var random = new Random(seed);
        return TestImages.Draw(width, height, SKEncodedImageFormat.Jpeg, canvas =>
        {
            using var paint = new SKPaint();
            for (var y = 0; y < height; y += 6)
                for (var x = 0; x < width; x += 6)
                {
                    paint.Color = new SKColor((byte)random.Next(256), (byte)random.Next(256), (byte)random.Next(256));
                    canvas.DrawRect(x, y, 6, 6, paint);
                }
        });
    }

    /// <summary> JPEG magic followed by endless bytes; counts what was served. </summary>
    private sealed class EndlessJpegStream : Stream
    {
        private long _position;

        public long Served => Interlocked.Read(ref _position);

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => _position; set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count)
        {
            for (var i = 0; i < count; i++)
                buffer[offset + i] = (_position + i) switch { 0 => 0xFF, 1 => 0xD8, 2 => 0xFF, _ => 0x00 };
            Interlocked.Add(ref _position, count);
            return count;
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private static readonly byte[] Corrupt = [0x00, 0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07];

    /******************************************************************
     *  A NEGATIVE memo re-verifies the original's content once it is older than NegativeMemoRecheck
     ******************************************************************/

    /// <summary> Writes <paramref name="bytes"/> over <paramref name="path"/> IN PLACE (the same file), then puts both file times back. </summary>
    private static void RewriteInPlace(string path, byte[] bytes, DateTime write, DateTime birth)
    {
        using (var stream = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.None))
        {
            stream.Write(bytes);
            stream.SetLength(bytes.Length);
        }
        File.SetCreationTimeUtc(path, birth);
        File.SetLastWriteTimeUtc(path, write);
    }

    [Fact]
    public async Task A_request_for_an_original_that_cannot_be_decoded_decodes_it_once_and_answers_later_asks_at_once()
    {
        using var harness = new ArtworkStoreHarness();                   // no pre-render widths: the requests alone
        var store = harness.NewStore();
        var key = (await store.IngestFromBytesAsync(TestImages.Split(1000, 1500, SKColors.Teal, SKColors.Black, 0.3), CancellationToken.None)).Key;
        File.WriteAllBytes(harness.OriginalPath(key), Corrupt);          // the original on disk is no image any more (its info stays)

        (await store.OpenVariantAsync(key, 500, CancellationToken.None)).Should().BeNull("an image that cannot be decoded: no image");
        store.RendersStarted.Should().Be(1, "the first ask decodes it");
        store.KeyRejected(key).Should().BeTrue();
        foreach (var width in new[] { 500, 500, 780, 342, 500 })
            (await store.OpenVariantAsync(key, width, CancellationToken.None)).Should().BeNull();
        store.RendersStarted.Should().Be(1, "later asks (any width) answer at once: no decode, no Warning — not a decode on every ask");
        harness.Variants().Should().BeEmpty();
    }

    [Fact]
    public async Task An_undecodable_original_that_changes_is_decoded_again_and_served()
    {
        using var harness = new ArtworkStoreHarness();
        var store = harness.NewStore();
        var image = TestImages.Split(1000, 1500, SKColors.Navy, SKColors.Black, 0.3);
        var key = (await store.IngestFromBytesAsync(image, CancellationToken.None)).Key;
        File.WriteAllBytes(harness.OriginalPath(key), Corrupt);
        (await store.OpenVariantAsync(key, 500, CancellationToken.None)).Should().BeNull();
        store.KeyRejected(key).Should().BeTrue();

        // The original is repaired (another length: its signature changed) — the next ask decodes it again and makes the image.
        File.WriteAllBytes(harness.OriginalPath(key), image);
        store.KeyRejected(key).Should().BeFalse("a changed original is forgotten");
        var answer = await store.OpenVariantAsync(key, 500, CancellationToken.None);
        answer.Should().NotBeNull("the repaired original is decoded and served");
        await answer!.Stream.DisposeAsync();
        answer.Width.Should().Be(500);
        store.RendersStarted.Should().Be(2);
    }

    [Fact]
    public async Task A_too_many_pixels_refusal_that_may_be_memory_pressure_is_not_remembered_and_the_next_ask_decodes_again()
    {
        // "Too many pixels" is also what a failed pixel allocation says (ArtworkCodec: TryAllocPixels, a halving that returned nothing) — a
        // moment of memory pressure, not the image: such a refusal is not remembered, and the next ask decodes again.
        using var harness = new ArtworkStoreHarness();
        var store = harness.NewStore();
        var key = (await store.IngestFromBytesAsync(TestImages.Split(1000, 1500, SKColors.Maroon, SKColors.Black, 0.3), CancellationToken.None)).Key;
        File.WriteAllBytes(harness.OriginalPath(key), TestImages.PngClaiming(10_000, 5_000));   // refused as too many pixels
        (await store.OpenVariantAsync(key, 500, CancellationToken.None)).Should().BeNull();
        store.KeyRejected(key).Should().BeFalse("not remembered");
        (await store.OpenVariantAsync(key, 500, CancellationToken.None)).Should().BeNull();
        store.RendersStarted.Should().Be(2, "decoded again on the next ask");
    }

    [Fact]
    public async Task The_same_undecodable_bytes_written_again_stay_rejected_and_a_fresh_store_decodes_them_once_more()
    {
        // The signature is the original's content as the store knows it (info and length), as the worker's give-up has it: the
        // same bytes written again are no change. The memory is the process's: a restarted server decodes the original once more.
        using var harness = new ArtworkStoreHarness();
        var store = harness.NewStore();
        var key = (await store.IngestFromBytesAsync(TestImages.Split(1000, 1500, SKColors.Olive, SKColors.Black, 0.3), CancellationToken.None)).Key;
        File.WriteAllBytes(harness.OriginalPath(key), Corrupt);
        (await store.OpenVariantAsync(key, 500, CancellationToken.None)).Should().BeNull();
        File.WriteAllBytes(harness.OriginalPath(key), Corrupt);
        (await store.OpenVariantAsync(key, 500, CancellationToken.None)).Should().BeNull();
        store.RendersStarted.Should().Be(1, "unchanged: not decoded again");

        var restarted = harness.NewStore();
        (await restarted.OpenVariantAsync(key, 500, CancellationToken.None)).Should().BeNull();
        restarted.RendersStarted.Should().Be(1);
    }

    [Fact]
    public async Task A_resize_or_encode_refusal_is_not_remembered_and_a_variant_made_after_a_refused_decode_clears_it()
    {
        // Only a refused DECODE says the original cannot be decoded. A refusal of the resize or the encoder (one that returned nothing —
        // e.g. out of memory) may pass: the next ask renders again.
        using var harness = new ArtworkStoreHarness();                   // no pre-render widths: the requests alone
        var store = harness.NewStore();
        var key = (await store.IngestFromBytesAsync(TestImages.Split(1000, 1500, SKColors.Sienna, SKColors.Black, 0.3), CancellationToken.None)).Key;
        store.RenderStepHook = (k, step) => { if (k == key && step == "encode") throw new ArtworkRejectedException(ArtworkRejectReason.Corrupt); };
        (await store.OpenVariantAsync(key, 500, CancellationToken.None)).Should().BeNull("the encoder refused");
        store.KeyRejected(key).Should().BeFalse("an encode refusal is not the image's: not remembered");
        store.RenderStepHook = null;
        var answer = await store.OpenVariantAsync(key, 500, CancellationToken.None);
        answer.Should().NotBeNull("the next ask renders it again and serves it");
        await answer!.Stream.DisposeAsync();
        store.RendersStarted.Should().Be(2);

        // A refused decode is remembered; a variant of the key made later (the original decodes after all: the worker's retry) forgets it.
        var (worker, time) = PrerenderClock.OneWidth();
        using var cleanup = worker;
        var background = worker.NewStore();
        var once = 0;
        background.RenderStepHook = (_, step) =>
        {
            if (step == "decode" && Interlocked.Exchange(ref once, 1) == 0) throw new ArtworkRejectedException(ArtworkRejectReason.Corrupt);
        };
        var other = (await background.IngestFromBytesAsync(TestImages.Split(1000, 1500, SKColors.Sienna, SKColors.White, 0.3), CancellationToken.None)).Key;
        await PrerenderClock.StepUntilAsync(time, background, () => background.KeyFailureCount(other) == 1, 0.25, 5);
        background.KeyRejected(other).Should().BeTrue("the worker's first decode was refused");
        await PrerenderClock.StepUntilAsync(time, background, () => worker.Variants().Any(), 0.25, 15);
        worker.Variants().Should().NotBeEmpty("the worker's retry decoded it and made the variant");
        background.KeyRejected(other).Should().BeFalse("a made variant proves the original decodes: forgotten");
        var served = await background.OpenVariantAsync(other, 500, CancellationToken.None);
        served.Should().NotBeNull("a request renders it again");
        await served!.Stream.DisposeAsync();
    }

    [Fact]
    public async Task An_original_that_cannot_be_read_is_no_image_for_the_ask_not_an_error_and_is_served_once_it_can_be_read()
    {
        // An unreadable original must not answer 500 "unhandled error" (the read's IOException / UnauthorizedAccessException leaving the
        // request; seen live). It is no image for the ask, like a missing original —
        // and not remembered (an I/O error can pass): once it can be read, the very next ask is served.
        using var harness = new ArtworkStoreHarness();                   // no pre-render widths: the requests alone
        var store = harness.NewStore();
        var key = (await store.IngestFromBytesAsync(TestImages.Split(1000, 1500, SKColors.Gold, SKColors.Indigo, 0.4), CancellationToken.None)).Key;
        // An original narrower than 32 px is served as is (ArtworkKeys.EffectiveWidth: null) — the request's other read of an original.
        var tiny = (await store.IngestFromBytesAsync(TestImages.Solid(20, 30, SKColors.Indigo, SKEncodedImageFormat.Png), CancellationToken.None)).Key;
        using (UnreadableOriginal.Hold(harness.OriginalPath(key)))
        using (UnreadableOriginal.Hold(harness.OriginalPath(tiny)))
        {
            foreach (var width in new int?[] { 500, 500, 780, null })    // a width to make, again, another one, and none (its own 1000: a render too)
                (await store.OpenVariantAsync(key, width, CancellationToken.None))
                    .Should().BeNull($"an original that cannot be read is no image for the ask (w={width?.ToString() ?? "none"}), not an unhandled error");
            (await store.OpenVariantAsync(tiny, 500, CancellationToken.None)).Should().BeNull("the small original's own open: no image, not an unhandled error");
            store.KeyRejected(key).Should().BeFalse("an I/O error is not remembered as no image");
            store.KeyRejected(tiny).Should().BeFalse();
            store.RendersStarted.Should().Be(0, "nothing was decoded");
            harness.Variants().Should().BeEmpty();
        }

        var answer = await store.OpenVariantAsync(key, 500, CancellationToken.None);
        answer.Should().NotBeNull("readable again: the very next ask renders it — no negative cache");
        await answer!.Stream.DisposeAsync();
        answer.Width.Should().Be(500);
        var small = await store.OpenVariantAsync(tiny, 500, CancellationToken.None);
        small.Should().NotBeNull("and the small original is served as is");
        await small!.Stream.DisposeAsync();
        small.Width.Should().Be(20);
        store.RendersStarted.Should().Be(1);
    }

    [Fact]
    public async Task An_original_that_cannot_be_read_while_its_missing_info_is_rebuilt_is_no_image_and_is_served_once_it_can_be_read()
    {
        // The other read of the original on a request's way: its info file is missing (an interrupted ingest), so the request re-analyzes it.
        using var harness = new ArtworkStoreHarness();
        var key = (await harness.NewStore().IngestFromBytesAsync(TestImages.Split(1000, 1500, SKColors.Gold, SKColors.Indigo, 0.6), CancellationToken.None)).Key;
        File.Delete(ArtworkStore.InfoPath(harness.Root, key));
        var store = harness.NewStore();                                  // a fresh store: no info in memory either
        using (UnreadableOriginal.Hold(harness.OriginalPath(key)))
            (await store.OpenVariantAsync(key, 500, CancellationToken.None)).Should().BeNull("the info cannot be rebuilt from an unreadable original: no image, not an error");
        File.Exists(ArtworkStore.InfoPath(harness.Root, key)).Should().BeFalse();

        var answer = await store.OpenVariantAsync(key, 500, CancellationToken.None);
        answer.Should().NotBeNull("readable again: the info is rebuilt and the width served");
        await answer!.Stream.DisposeAsync();
        File.Exists(ArtworkStore.InfoPath(harness.Root, key)).Should().BeTrue();
    }

    [Fact]
    public async Task An_original_without_read_permission_is_no_image_for_the_ask_and_is_served_once_it_can_be_read()
    {
        // The live case: the original's mode is 000, so its read throws UnauthorizedAccessException (it must not answer 500).
        // As PlaybackSchedulerTests' unreadable-segment test: Unix only; the CI replica runs as a non-root user (root would read it anyway).
        if (OperatingSystem.IsWindows()) return;
        using var harness = new ArtworkStoreHarness();                   // no pre-render widths: the requests alone
        var store = harness.NewStore();
        var key = (await store.IngestFromBytesAsync(TestImages.Split(1000, 1500, SKColors.Gold, SKColors.Indigo, 0.8), CancellationToken.None)).Key;
        var tiny = (await store.IngestFromBytesAsync(TestImages.Solid(20, 30, SKColors.Indigo, SKEncodedImageFormat.Png), CancellationToken.None)).Key;
        var path = harness.OriginalPath(key);
        var small = harness.OriginalPath(tiny);
        File.SetUnixFileMode(path, UnixFileMode.None);
        File.SetUnixFileMode(small, UnixFileMode.None);
        try
        {
            FluentActions.Invoking(() => File.ReadAllBytes(path)).Should().Throw<UnauthorizedAccessException>("the injection: no read permission (not root)");
            foreach (var width in new int?[] { 500, 500, null })
                (await store.OpenVariantAsync(key, width, CancellationToken.None))
                    .Should().BeNull($"an original without read permission is no image for the ask (w={width?.ToString() ?? "none"}), not an unhandled error");
            (await store.OpenVariantAsync(tiny, 500, CancellationToken.None)).Should().BeNull("the small original's own open, too");
            store.KeyRejected(key).Should().BeFalse("an I/O error is not remembered as no image");
        }
        finally
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            File.SetUnixFileMode(small, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        var answer = await store.OpenVariantAsync(key, 500, CancellationToken.None);
        answer.Should().NotBeNull("readable again: the very next ask renders it");
        await answer!.Stream.DisposeAsync();
        var served = await store.OpenVariantAsync(tiny, 500, CancellationToken.None);
        served.Should().NotBeNull("and the small original is served as is");
        await served!.Stream.DisposeAsync();
    }

    [Fact]
    public async Task An_undecodable_original_never_hides_a_width_already_made()
    {
        using var harness = new ArtworkStoreHarness();                   // no pre-render widths: the requests alone
        var store = harness.NewStore();
        var key = (await store.IngestFromBytesAsync(TestImages.Split(1000, 1500, SKColors.Olive, SKColors.Black, 0.3), CancellationToken.None)).Key;
        var made = await store.OpenVariantAsync(key, 342, CancellationToken.None);
        made.Should().NotBeNull("width 342 is made from the healthy original");
        await made!.Stream.DisposeAsync();
        made.Width.Should().Be(342);

        // The original is overwritten in place with a corrupt body of the SAME length (its info untouched): width 500, not made yet, cannot be
        // decoded — "no image", remembered.
        var original = harness.OriginalPath(key);
        File.WriteAllBytes(original, new byte[new FileInfo(original).Length]);
        (await store.OpenVariantAsync(key, 500, CancellationToken.None)).Should().BeNull("width 500 is not made and the original cannot be decoded");
        store.KeyRejected(key).Should().BeTrue("the rejected decode is remembered");

        var served = await store.OpenVariantAsync(key, 342, CancellationToken.None);
        served.Should().NotBeNull("the width already made is served: the memo is consulted only when no variant is on disk");
        await served!.Stream.DisposeAsync();
        served.Width.Should().Be(342);
    }

    [Fact]
    public async Task An_undecodable_original_rewritten_in_place_with_its_length_and_times_kept_is_served_after_the_bound_and_not_rehashed_before_it()
    {
        // The identity reads the content only when the length or a file time moved; bytes rewritten IN PLACE with the length, the write
        // time, the creation time and the file all kept would go unseen until a restart. The memo is negative, so it is
        // re-verified once it is older than the bound: the repaired original is served at the first ask after it — and not re-hashed before.
        using var harness = new ArtworkStoreHarness();                   // no pre-render widths: the requests alone
        var store = harness.NewStore();
        var key = (await store.IngestFromBytesAsync(TestImages.Split(1000, 1500, SKColors.Navy, SKColors.Black, 0.3), CancellationToken.None)).Key;
        var original = harness.OriginalPath(key);
        var healthy = File.ReadAllBytes(original);
        var write = File.GetLastWriteTimeUtc(original);
        var birth = File.GetCreationTimeUtc(original);
        RewriteInPlace(original, new byte[healthy.Length], write, birth);                  // garbled in place
        (await store.OpenVariantAsync(key, 500, CancellationToken.None)).Should().BeNull("its decode is rejected");
        store.KeyRejected(key).Should().BeTrue();
        var reads = store.IdentityReads;

        RewriteInPlace(original, healthy, write, birth);                                    // repaired in place: length, times and file kept
        new FileInfo(original).Length.Should().Be(healthy.Length);
        File.GetLastWriteTimeUtc(original).Should().Be(write, "the premise: the write time is kept");
        File.GetCreationTimeUtc(original).Should().Be(birth, "the premise: the creation time is kept");

        harness.Time.Offset += ArtworkStore.NegativeMemoRecheck - TimeSpan.FromSeconds(1);
        (await store.OpenVariantAsync(key, 500, CancellationToken.None)).Should().BeNull("before the bound the memo stands (the bounded residual)");
        store.IdentityReads.Should().Be(reads, "the original is not re-hashed before the bound");

        harness.Time.Offset += TimeSpan.FromSeconds(1);
        var served = await store.OpenVariantAsync(key, 500, CancellationToken.None);
        served.Should().NotBeNull("at the first ask after the bound its content is read again: the repaired original is served");
        await served!.Stream.DisposeAsync();
        store.IdentityReads.Should().Be(reads + 1, "one read at the bound");
        store.KeyRejected(key).Should().BeFalse();
    }

    [Fact]
    public async Task A_creation_time_that_moves_alone_costs_one_read_and_never_serves_an_undecodable_original()
    {
        // The creation-time condition: the no-read answer needs every field equal, so a creation time that moves (or a platform that
        // reports none, or one that cannot set it) can only add a read — never turn a rejected original into a served one.
        using var harness = new ArtworkStoreHarness();
        var store = harness.NewStore();
        var key = (await store.IngestFromBytesAsync(TestImages.Split(1000, 1500, SKColors.Purple, SKColors.Black, 0.3), CancellationToken.None)).Key;
        var original = harness.OriginalPath(key);
        File.WriteAllBytes(original, new byte[new FileInfo(original).Length]);
        (await store.OpenVariantAsync(key, 500, CancellationToken.None)).Should().BeNull("its decode is rejected");
        var reads = store.IdentityReads;
        var before = File.GetCreationTimeUtc(original);
        File.SetCreationTimeUtc(original, before.AddDays(-3));
        var moved = File.GetCreationTimeUtc(original) != before;                          // false where the platform cannot set it
        (await store.OpenVariantAsync(key, 500, CancellationToken.None)).Should().BeNull("a creation time alone is no change of content");
        store.IdentityReads.Should().Be(reads + (moved ? 1 : 0), "a moved creation time costs one read; an unmoved one none");
        store.RendersStarted.Should().Be(1, "never decoded again");
        store.KeyRejected(key).Should().BeTrue();
    }
}
