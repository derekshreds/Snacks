using System.Buffers.Binary;
using System.IO.Hashing;
using System.Text;
using FluentAssertions;
using Serilog.Core;
using Serilog.Events;
using SkiaSharp;
using Snacks.MediaServer.Catalog.Artwork;
using Snacks.MediaServer.Catalog.Providers;
using Snacks.Tests.MediaServer.Playback;
using Xunit;

namespace Snacks.Tests.MediaServer.Catalog;

/******************************************************************
 *  Artwork test support
 *
 *  Every image is synthesized here with SkiaSharp (no fixtures, no
 *  network); "claiming" headers are hand-built so a test can present a
 *  huge image without allocating its pixels.
 ******************************************************************/

/// <summary> Synthetic images. </summary>
internal static class TestImages
{
    /// <summary> An opaque image of one color. </summary>
    public static byte[] Solid(int width, int height, SKColor color, SKEncodedImageFormat format = SKEncodedImageFormat.Jpeg)
        => Draw(width, height, format, canvas => canvas.Clear(color));

    /// <summary> Left part <paramref name="first"/>, the rest <paramref name="second"/>. </summary>
    public static byte[] Split(int width, int height, SKColor first, SKColor second, double firstShare, SKEncodedImageFormat format = SKEncodedImageFormat.Png)
        => Draw(width, height, format, canvas =>
        {
            canvas.Clear(second);
            using var paint = new SKPaint { Color = first };
            canvas.DrawRect(0, 0, (float)Math.Round(width * firstShare), height, paint);
        });

    /// <summary> A transparent PNG with an opaque block (a title logo). </summary>
    public static byte[] Logo(int width, int height, SKColor color, float blockShare = 0.5f)
        => Draw(width, height, SKEncodedImageFormat.Png, canvas =>
        {
            canvas.Clear(SKColors.Transparent);
            using var paint = new SKPaint { Color = color };
            canvas.DrawRect(0, 0, width * blockShare, height, paint);
        }, SKAlphaType.Unpremul);

    /// <summary> Renders and encodes an image. </summary>
    public static byte[] Draw(int width, int height, SKEncodedImageFormat format, Action<SKCanvas> paint, SKAlphaType alpha = SKAlphaType.Premul)
    {
        using var bitmap = new SKBitmap(new SKImageInfo(width, height, SKColorType.Rgba8888, alpha));
        using (var canvas = new SKCanvas(bitmap)) paint(canvas);
        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(format, 92);
        return data.ToArray();
    }

    /// <summary> Decodes an encoded image. </summary>
    public static SKBitmap Decode(byte[] bytes) => SKBitmap.Decode(bytes) ?? throw new InvalidOperationException("not decodable");

    /// <summary> A PNG whose IHDR claims <paramref name="width"/>×<paramref name="height"/> with a 1-byte body (valid CRCs). </summary>
    public static byte[] PngClaiming(int width, int height)
    {
        var header = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(header, width);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4), height);
        header[8] = 8;   // bit depth
        header[9] = 6;   // RGBA
        return [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, .. Chunk("IHDR", header), .. Chunk("IDAT", [0x78, 0x9C, 0x03, 0x00, 0x00, 0x00, 0x00, 0x01]), .. Chunk("IEND", [])];
    }

    /// <summary> A real tiny JPEG whose SOF0 marker was patched to claim <paramref name="width"/>×<paramref name="height"/>. </summary>
    public static byte[] JpegClaiming(int width, int height)
    {
        var bytes = Solid(16, 16, SKColors.Gray);
        for (var i = 2; i + 8 < bytes.Length; i++)
        {
            if (bytes[i] != 0xFF || bytes[i + 1] is not (0xC0 or 0xC2)) continue;
            BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(i + 5), (ushort)height);
            BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(i + 7), (ushort)width);
            return bytes;
        }
        throw new InvalidOperationException("No SOF marker.");
    }

    /// <summary> An SVG document (never accepted). </summary>
    public static byte[] Svg(string body = "<rect width='10' height='10' fill='red'/>")
        => Encoding.UTF8.GetBytes($"<svg xmlns='http://www.w3.org/2000/svg' width='10' height='10'>{body}</svg>");

    private static byte[] Chunk(string type, byte[] data)
    {
        var chunk = new byte[12 + data.Length];
        BinaryPrimitives.WriteInt32BigEndian(chunk, data.Length);
        Encoding.ASCII.GetBytes(type).CopyTo(chunk, 4);
        data.CopyTo(chunk, 8);
        BinaryPrimitives.WriteUInt32BigEndian(chunk.AsSpan(8 + data.Length), Crc32.HashToUInt32(chunk.AsSpan(4, 4 + data.Length)));
        return chunk;
    }
}

/// <summary> An <see cref="ArtworkStore"/> over a temp root with a small variant budget, an offset clock and a fake HTTP handler. </summary>
internal sealed class ArtworkStoreHarness : IDisposable
{
    public ArtworkStoreHarness(HttpMessageHandler? handler = null, long variantBudget = 64 * 1024 * 1024)
    {
        Root = Directory.CreateTempSubdirectory("snacks-artwork-").FullName;
        Options = new ArtworkStoreOptions { RootOverride = Root, VariantBudgetOverride = variantBudget };
        Handler = handler ?? new NetworkBlockedHandler();
        Store = NewStore();
    }

    public string Root { get; }

    public ArtworkStoreOptions Options { get; }

    public HttpMessageHandler Handler { get; }

    public Snacks.Tests.MediaServer.MediaLibrary.OffsetTimeProvider Time { get; } = new();

    public ProviderRequestLimiter Limiter { get; } = new();

    public ArtworkStore Store { get; private set; }

    /// <summary> The playback activity a store made after it is set yields to (null: none). </summary>
    public Snacks.MediaServer.PlaybackActivity? Activity { get; set; }

    /// <summary> The settings a store made after it is set reads (the pre-render switch; null: none). </summary>
    public Snacks.MediaServer.MediaServerSettingsStore? Settings { get; set; }

    /// <summary> A second store instance over the same root (a restart). </summary>
    public ArtworkStore NewStore() => new(Options, Limiter, new HandlerFactory(Handler), Time, Activity, Settings);

    public string OriginalPath(string key) => ArtworkStore.OriginalPath(Root, key);

    public IEnumerable<string> Originals()
        => Directory.Exists(Path.Combine(Root, "originals"))
            ? Directory.EnumerateFiles(Path.Combine(Root, "originals"), "*", SearchOption.AllDirectories).Where(f => ArtworkKeys.IsValid(Path.GetFileName(f)))
            : [];

    public IEnumerable<FileInfo> Variants()
        => Directory.Exists(Path.Combine(Root, "variants"))
            ? new DirectoryInfo(Path.Combine(Root, "variants")).EnumerateFiles("*", SearchOption.AllDirectories)
            : [];

    public void Dispose()
    {
        if (!Directory.Exists(Root)) return;                          // disposed already (tests may dispose twice)
        try { Directory.Delete(Root, recursive: true); } catch { /* best effort */ }
    }
}

/// <summary> Reads a variant fully and decodes it. </summary>
internal static class VariantReader
{
    public static async Task<(byte[] Bytes, SKBitmap Image)> ReadAsync(ArtworkVariant variant)
    {
        await using (variant.Stream)
        {
            using var copy = new MemoryStream();
            await variant.Stream.CopyToAsync(copy);
            var bytes = copy.ToArray();
            return (bytes, TestImages.Decode(bytes));
        }
    }
}

/// <summary> <see cref="IArtworkStore"/> decorator counting ingests (cover tests). </summary>
internal sealed class CountingArtworkStore(IArtworkStore inner) : IArtworkStore
{
    private int _ingests;

    public int Ingests => Volatile.Read(ref _ingests);

    public Task<ArtworkIngestResult> IngestFromBytesAsync(byte[] bytes, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _ingests);
        return inner.IngestFromBytesAsync(bytes, cancellationToken);
    }

    public Task<ArtworkIngestResult> IngestFromFileAsync(string path, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _ingests);
        return inner.IngestFromFileAsync(path, cancellationToken);
    }

    public Task<ArtworkIngestResult?> IngestFromUrlAsync(Uri url, CancellationToken cancellationToken) => inner.IngestFromUrlAsync(url, cancellationToken);

    public Task<ArtworkIngestResult?> IngestFromProviderAsync(IMediaMetadataProvider provider, MetadataImageRef image, CancellationToken cancellationToken)
        => inner.IngestFromProviderAsync(provider, image, cancellationToken);

    public Task<ArtworkIngestResult?> ComposeArtistImageAsync(IReadOnlyList<string> coverKeys, CancellationToken cancellationToken)
        => inner.ComposeArtistImageAsync(coverKeys, cancellationToken);

    public ArtworkInfo? GetInfo(string key) => inner.GetInfo(key);

    public Task<ArtworkInfo?> TouchAsync(string key, CancellationToken cancellationToken) => inner.TouchAsync(key, cancellationToken);

    public Task<ArtworkIngestResult?> FindSourceAsync(string sourceId, CancellationToken cancellationToken) => inner.FindSourceAsync(sourceId, cancellationToken);

    public Task RememberSourceAsync(string sourceId, string key, CancellationToken cancellationToken) => inner.RememberSourceAsync(sourceId, key, cancellationToken);

    public Task<ArtworkVariant?> OpenVariantAsync(string key, int? width, CancellationToken cancellationToken) => inner.OpenVariantAsync(key, width, cancellationToken);

    public Task<ArtworkTrimResult> TrimVariantsAsync(CancellationToken cancellationToken) => inner.TrimVariantsAsync(cancellationToken);

    public Task<ArtworkCollectResult> CollectGarbageAsync(IReadOnlySet<string> referencedKeys, CancellationToken cancellationToken)
        => inner.CollectGarbageAsync(referencedKeys, cancellationToken);

    public Task<bool> DeleteOriginalAsync(string key, TimeSpan minimumAge, CancellationToken cancellationToken) => inner.DeleteOriginalAsync(key, minimumAge, cancellationToken);
}

/// <summary> An artwork original that cannot be read for a while. </summary>
internal static class UnreadableOriginal
{
    /// <summary>
    ///     Holds <paramref name="path"/> open with FileShare.None until disposed: every other open of it is refused with an IOException — on Unix
    ///     .NET takes an exclusive flock, which the store's opens (FileShare.Read, a shared flock) cannot get, also as root; on Windows a sharing
    ///     violation. A file another process holds locked is one of the I/O errors an unreadable original covers (chmod 000 behaves the same live).
    /// </summary>
    public static FileStream Hold(string path)
    {
        var hold = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);
        try
        {
            FluentActions.Invoking(() => File.ReadAllBytes(path)).Should().Throw<IOException>("the injection: the original cannot be read while it is held");
        }
        catch
        {
            hold.Dispose();
            throw;
        }
        return hold;
    }
}

/// <summary> The one-width background pre-render worker on a manual clock. </summary>
internal static class PrerenderClock
{
    public static (ArtworkStoreHarness Harness, ManualHoldTime Time) OneWidth()
    {
        var harness = new ArtworkStoreHarness();
        harness.Options.PrerenderWidths = [342];
        var time = new ManualHoldTime();
        harness.Options.PrerenderTime = time;
        return (harness, time);
    }

    /// <summary> Steps <paramref name="time"/> by <paramref name="seconds"/> at a time until <paramref name="done"/> holds, at most <paramref name="limit"/> seconds of it. </summary>
    public static async Task<double> StepUntilAsync(ManualHoldTime time, ArtworkStore store, Func<bool> done, double seconds, double limit)
    {
        var stepped = 0.0;
        while (!done())
        {
            if (stepped >= limit - 1e-9) return stepped;
            await EngineTestSupport.WaitUntilAsync(() => time.Armed >= 1 || store.PrerendersPending == 0 || done(), "the worker waits on its clock", TimeSpan.FromSeconds(30));
            if (done()) break;
            time.Advance(seconds);
            stepped += seconds;
        }
        return stepped;
    }
}
