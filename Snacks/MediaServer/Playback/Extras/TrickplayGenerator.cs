using SkiaSharp;
using Snacks.MediaServer.Data;
using Snacks.MediaServer.Playback.Encoders;
using Snacks.MediaServer.Playback.Ffmpeg;
using Snacks.MediaServer.Playback.Keyframes;
using Snacks.MediaServer.Playback.Timeline;

namespace Snacks.MediaServer.Playback.Extras;

/// <summary> Tunables and test seams of <see cref="TrickplayGenerator"/>. </summary>
public sealed class TrickplayOptions
{
    /// <summary> JPEG quality of a sheet (SkiaSharp, 4:2:0). </summary>
    public int JpegQuality { get; set; } = 80;

    /// <summary> The quality a sheet over <see cref="MaxSheetBytes"/> is encoded at once more. </summary>
    public int FallbackJpegQuality { get; set; } = 60;

    /// <summary> Largest sheet written (the player shell refuses images over 8 MB). </summary>
    public int MaxSheetBytes { get; set; } = 7 * 1024 * 1024;

    /// <summary>
    ///     The most CPU time one sheet's ffmpeg may use (a failure past it; nothing is published). CPU time, not
    ///     wall-clock time: a decode at the lowest priority behind busy encoders is slow, not stuck.
    /// </summary>
    public TimeSpan SheetCpuLimit { get; set; } = TimeSpan.FromMinutes(15);

    /// <summary> CPU time a sheet's ffmpeg may use without a new frame before it counts as stuck (a failure). </summary>
    public TimeSpan StallCpu { get; set; } = FfmpegLimits.DefaultStall;

    /// <summary> Wall-clock time without a new frame after which the job is deferred (starved or blocked; no attempt). </summary>
    public TimeSpan IdleTimeout { get; set; } = FfmpegLimits.DefaultIdle;

    /// <summary> The limits of one sheet's ffmpeg. </summary>
    internal FfmpegLimits Limits => new(SheetCpuLimit, StallCpu, IdleTimeout);

    /// <summary> Test seam: whether a CPU tone mapper (zscale) may be used, instead of the encoder registry's validation. </summary>
    internal Func<TrickplaySource, CancellationToken, Task<bool>>? ToneMapAvailableOverride { get; set; }

    /// <summary> Test seam: the metadata path. </summary>
    internal string? MetadataPathOverride { get; set; }

    /// <summary>
    ///     Whether an MP4/MOV sheet is decoded in one pass over the file (<c>KeyframeDecoder.SingleOpenFits</c>)
    ///     instead of one concat entry per keyframe; tests compare the two.
    /// </summary>
    internal bool SingleOpen { get; set; } = true;
}

/// <summary>
///     Makes trickplay sheets for the background media-job service: one ffmpeg per sheet that
///     decodes <b>only the keyframes</b> the sheet's ticks show, through the concat demuxer — one entry per keyframe with
///     <c>inpoint</c>/<c>outpoint</c> around it and a fixed <c>duration</c>, so with <c>-copyts</c> each decoded frame's time
///     names its entry (never its order) — scaled (and tone-mapped from HDR with zscale) to the tile size as raw RGBA, laid out
///     in a SkiaSharp bitmap and written as one JPEG. It reads about one keyframe per tick, never the whole file (a 2 h
///     1080p Matroska: 721 tiles in ≈ 4 s; MP4 ≈ 16 s, its index is parsed once per entry). Files:
///     <c>metadataPath/trickplay/sheets/{k[0..2]}/{sheetKey}.jpg</c>, written through a temporary file and a rename.
/// </summary>
public sealed class TrickplayGenerator : IMediaJobHandler, IMediaJobCapped, IMediaJobVersioned
{
    /// <summary> Seconds of playback time between two concat entries' timestamps (<see cref="KeyframeDecoder.EntrySpacing"/>). </summary>
    internal const double EntrySpacing = KeyframeDecoder.EntrySpacing;

    /// <summary> How far past a keyframe an entry reads (<see cref="KeyframeDecoder.EntryTail"/>). </summary>
    internal const double EntryTail = KeyframeDecoder.EntryTail;

    private readonly MediaServerPaths? _paths;
    private readonly MediaServerSettingsStore? _settings;
    private readonly KeyframeIndexService _keyframes;
    private readonly PlaybackEncoderRegistry? _encoders;
    private readonly TrickplayOptions _options;
    private readonly ILogger<TrickplayGenerator>? _logger;

    /// <summary> Creates the generator (DI). </summary>
    /// <param name="paths"> Storage paths. </param>
    /// <param name="settings"> Settings (metadata path, cap). </param>
    /// <param name="keyframes"> Keyframe indexes. </param>
    /// <param name="options"> Tunables. </param>
    /// <param name="logger"> Logger. </param>
    /// <param name="encoders"> Tone-mapper validation (HDR sources); optional. </param>
    public TrickplayGenerator(MediaServerPaths paths, MediaServerSettingsStore settings, KeyframeIndexService keyframes, TrickplayOptions options,
                              ILogger<TrickplayGenerator>? logger = null, PlaybackEncoderRegistry? encoders = null)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(keyframes);
        ArgumentNullException.ThrowIfNull(options);
        _paths     = paths;
        _settings  = settings;
        _keyframes = keyframes;
        _options   = options;
        _logger    = logger;
        _encoders  = encoders;
    }

    /// <summary> Test constructor: sheets under <see cref="TrickplayOptions.MetadataPathOverride"/>, no settings. </summary>
    /// <param name="keyframes"> Keyframe indexes. </param>
    /// <param name="options"> Tunables (the metadata path override is required). </param>
    internal TrickplayGenerator(KeyframeIndexService keyframes, TrickplayOptions options)
    {
        ArgumentNullException.ThrowIfNull(keyframes);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrEmpty(options.MetadataPathOverride);
        _keyframes = keyframes;
        _options   = options;
    }

    /// <inheritdoc/>
    public MediaAssetKind Kind => MediaAssetKind.Trickplay;

    /// <inheritdoc/>
    public long CapBytes(MediaServerSettings settings) => (long)Math.Max(1, settings.TrickplayCacheMaxGb) << 30;

    /// <inheritdoc/>
    public int GeneratorVersion => TrickplayLayout.GeneratorVersion;

    /// <summary> Folder of every sheet. </summary>
    public string SheetRoot => Path.Combine(_options.MetadataPathOverride ?? _paths!.ResolveMetadataPath(_settings!.Current), "trickplay", "sheets");

    /// <summary> Where the sheet named <paramref name="sheetKey"/> lives (no request text ever reaches a path: the key is validated hex). </summary>
    /// <param name="sheetKey"> A sheet key (64 lower-case hex). </param>
    public string SheetPath(string sheetKey)
    {
        if (!TrickplayLayout.IsKey(sheetKey)) throw new ArgumentException("Not a sheet key.", nameof(sheetKey));
        return Path.Combine(SheetRoot, sheetKey[..2], sheetKey + ".jpg");
    }

    /// <summary> Every sheet key of <paramref name="asset"/> (empty without a URL key or layout). </summary>
    /// <param name="asset"> A trickplay asset. </param>
    public static IEnumerable<string> SheetKeys(MediaAsset asset)
    {
        if (asset.UrlKey is not { } urlKey || !TrickplayLayout.IsKey(urlKey) || TrickplayLayout.FromJson(asset.ParamsJson) is not { } layout) yield break;
        for (var i = 0; i < layout.Sheets; i++) yield return TrickplayLayout.SheetKey(urlKey, i);
    }

    /******************************************************************
     *  Run
     ******************************************************************/

    /// <inheritdoc/>
    public async Task<MediaJobResult> RunAsync(IMediaJobContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        var asset = context.Asset;
        var file  = context.File;
        if (TrickplayLayout.FromJson(asset.ParamsJson) is not { } layout) return MediaJobResult.Unavailable("The trickplay parameters are not readable.");
        if (asset.UrlKey is not { } urlKey || !TrickplayLayout.IsKey(urlKey)) return MediaJobResult.Failure("The asset has no URL key.");
        if (file.Path.IndexOfAny(['\n', '\r', '\0']) >= 0) return MediaJobResult.Unavailable("The file name cannot be read by the trickplay generator.");
        var source = TrickplaySource.Of(file);
        if (!source.HasVideo) return MediaJobResult.Unavailable("The file has no video.");
        if (source.DolbyVisionProfile == 5) return MediaJobResult.Unavailable("Dolby Vision profile 5 has no CPU tone mapper.");
        if (layout.ToneMap && !await ToneMapAvailableAsync(source, cancellationToken).ConfigureAwait(false))
            return MediaJobResult.Unavailable("No CPU tone mapper (zscale) is validated on this host.");

        await context.StepAsync(asset.Progress, asset.Bytes, cancellationToken).ConfigureAwait(false);
        // A busy index builder, or a packet scan its file cut short, defers the job (KeyframeDecoder.IndexAsync).
        var index = await KeyframeDecoder.IndexAsync(_keyframes, file, cancellationToken).ConfigureAwait(false);
        if (index is not { } built || !built.IsWellFormed()) return MediaJobResult.Failure("No keyframe index could be built.");
        var keyframes = layout.KeyframesFor(built.Keyframes);
        var searched  = PlaybackTimeline.SeeksBySearch(file.Container);

        var bytes = asset.Bytes;
        for (var sheet = asset.Progress; sheet < layout.Sheets; sheet++)
        {
            await context.StepAsync(sheet, bytes, cancellationToken).ConfigureAwait(false);
            var (encoded, error) = await RenderSheetAsync(context, source, layout, keyframes, built.Keyframes, sheet, searched, cancellationToken).ConfigureAwait(false);
            if (encoded == null) return MediaJobResult.Failure(error ?? $"No frame of sheet {sheet} could be decoded.");
            bytes += WriteSheet(TrickplayLayout.SheetKey(urlKey, sheet), encoded);
        }
        await context.StepAsync(layout.Sheets, bytes, cancellationToken).ConfigureAwait(false);
        return MediaJobResult.Done(bytes);
    }

    private async Task<bool> ToneMapAvailableAsync(TrickplaySource source, CancellationToken cancellationToken)
    {
        if (_options.ToneMapAvailableOverride is { } over) return await over(source, cancellationToken).ConfigureAwait(false);
        if (_encoders == null) return false;
        var mappers = await _encoders.ToneMappersAsync(cancellationToken).ConfigureAwait(false);
        var hlg = string.Equals(source.ColorTransfer, "arib-std-b67", StringComparison.OrdinalIgnoreCase) || source.Hdr == HdrFormat.Hlg;
        return mappers.Mappers.Any(m => m.Mapper == ToneMapper.Zscale && m.SoftwareFrames && (!hlg || m.Hlg));
    }

    /// <summary>
    ///     One sheet as JPEG bytes, or null (with why) when not a single tile of it could be decoded or its ffmpeg was stuck or over
    ///     its CPU limit. A decode cut short because it starved — or because its file could not be read part way — throws a
    ///     deferral: a sheet is never published with tiles missing because its decode did not finish. Entries that decoded nothing
    ///     are read once more by the decoder (for every container, with a longer tail).
    /// </summary>
    private async Task<(byte[]? Jpeg, string? Error)> RenderSheetAsync(IMediaJobContext context, TrickplaySource source, TrickplayLayout layout, double[] keyframes,
                                                                       double[] index, int sheet, bool searched, CancellationToken cancellationToken)
    {
        var first = sheet * layout.PerSheet;
        var last  = Math.Min(layout.Ticks, first + layout.PerSheet);
        // One concat entry per distinct keyframe; each lists the cells (tile slots of this sheet) that show it.
        var entries = new List<(double Keyframe, List<int> Cells)>();
        for (var n = first; n < last; n++)
        {
            if (entries.Count > 0 && entries[^1].Keyframe == keyframes[n]) entries[^1].Cells.Add(n - first);
            else entries.Add((keyframes[n], [n - first]));
        }

        using var bitmap = new SKBitmap(new SKImageInfo(layout.SheetWidth, layout.SheetHeight, SKColorType.Rgba8888, SKAlphaType.Opaque));
        bitmap.Erase(SKColors.Black);
        var filled = new bool[entries.Count];
        var margin = searched ? PlaybackTimeline.SearchSeekMargin : 0;
        var got = await DecodeAsync(context, source, layout, entries.Select(e => e.Keyframe).ToList(), index, margin, bitmap, entries, filled, cancellationToken).ConfigureAwait(false);
        if (KeyframeDecoder.Deferral(got, $"sheet {sheet}") is { } deferral) throw deferral;
        if (KeyframeDecoder.Failure(got.End, $"The decode of sheet {sheet}") is { } failure) return (null, failure);
        if (filled.All(f => !f)) return (null, null);

        // A tile whose keyframe decoded nothing (ffmpeg read every entry, twice: it genuinely cannot be decoded)
        // copies the adjacent entry only — a neighbour further away shows another time; the tile then stays black (counted either way).
        for (var i = 0; i < entries.Count; i++)
        {
            if (filled[i]) continue;
            var donor = i > 0 && filled[i - 1] ? i - 1 : i + 1 < entries.Count && filled[i + 1] ? i + 1 : -1;
            if (donor >= 0)
                foreach (var cell in entries[i].Cells) CopyCell(bitmap, layout, entries[donor].Cells[0], cell);
            Interlocked.Increment(ref _missingTiles);
        }
        return (Encode(bitmap), null);
    }

    private long _missingTiles;

    /// <summary> Tiles whose keyframe decoded nothing (they repeat the adjacent entry or stay black; diagnostics, tests). </summary>
    internal long MissingTiles => Interlocked.Read(ref _missingTiles);

    /// <summary> Files younger than this are never swept (a job may be writing them; its asset row may not be read yet). </summary>
    internal static readonly TimeSpan SweepGrace = TimeSpan.FromMinutes(10);

    /// <summary>
    ///     Decodes <paramref name="keyframes"/> (<see cref="KeyframeDecoder"/>: concat entries <c>inpoint = k − margin</c>,
    ///     <c>outpoint = k + 0.05</c>, <c>duration</c> <see cref="EntrySpacing"/>; the entries that decoded nothing once more
    ///     with a longer tail) and lays the frame nearest each keyframe into every cell of its entry (only a frame of
    ///     that keyframe — nearer it than any other keyframe of <paramref name="index"/>).
    /// </summary>
    private async Task<KeyframeDecodeResult> DecodeAsync(IMediaJobContext context, TrickplaySource source, TrickplayLayout layout, List<double> keyframes,
                                                      double[] index, double margin, SKBitmap bitmap, List<(double Keyframe, List<int> Cells)> entries, bool[] filled,
                                                      CancellationToken cancellationToken)
    {
        var got = await KeyframeDecoder.DecodeAsync(context, keyframes, index, margin, Chain(layout, source), "rgba", layout.TileWidth * layout.TileHeight * 4,
                                                    (entry, frame) =>
                                                    {
                                                        foreach (var cell in entries[entry].Cells) PasteCell(bitmap, layout, cell, frame);
                                                    },
                                                    _options.Limits, _logger, cancellationToken, allowSingleOpen: _options.SingleOpen).ConfigureAwait(false);
        for (var i = 0; i < got.Filled.Length && i < filled.Length; i++) filled[i] |= got.Filled[i];
        return got;
    }

    /// <summary>
    ///     The tile filter chain: deinterlace an interlaced source (bwdif, measured to work on isolated keyframes),
    ///     scale (or zscale tone map) to the tile size, square pixels, RGBA.
    /// </summary>
    private static string Chain(TrickplayLayout layout, TrickplaySource source)
        => (PreviewPlan.IsInterlaced(source.FieldOrder) ? FfmpegPlaybackArgs.Deinterlacer + "," : "")
           + (layout.ToneMap
               ? FfmpegPlaybackArgs.ScaleAndMap(ToneMapper.Zscale, layout.TileWidth, layout.TileHeight)
               : $"scale={layout.TileWidth}:{layout.TileHeight}:flags=bicubic{KeyframeDecoder.MatrixOption(source.ColorSpace, source.Width, source.Height)}")
           + ",setsar=1,format=rgba";

    /// <summary> The ffmpeg argv of one sheet (argv only, never a shell): keyframes only, one thread, raw RGBA tiles to stdout. </summary>
    internal static IReadOnlyList<string> Arguments(string concatList, TrickplayLayout layout, TrickplaySource source)
        => KeyframeDecoder.Arguments(concatList, Chain(layout, source), "rgba");

    /// <summary> The ffconcat script: one entry per keyframe (<c>file:</c> paths, single-quoted with <c>'\''</c> escapes). </summary>
    internal static string ConcatList(string path, IReadOnlyList<double> keyframes, double margin) => KeyframeDecoder.ConcatList(path, keyframes, margin);

    /******************************************************************
     *  Sheets
     ******************************************************************/

    private static void PasteCell(SKBitmap bitmap, TrickplayLayout layout, int cell, byte[] frame)
    {
        var pixels = bitmap.GetPixelSpan();
        var stride = bitmap.RowBytes;
        var x = cell % layout.Columns * layout.TileWidth * 4;
        var y = cell / layout.Columns * layout.TileHeight;
        var row = layout.TileWidth * 4;
        for (var r = 0; r < layout.TileHeight; r++)
            frame.AsSpan(r * row, row).CopyTo(pixels.Slice((y + r) * stride + x, row));
    }

    private static void CopyCell(SKBitmap bitmap, TrickplayLayout layout, int from, int to)
    {
        var pixels = bitmap.GetPixelSpan();
        var stride = bitmap.RowBytes;
        var row = layout.TileWidth * 4;
        var fromX = from % layout.Columns * row;
        var fromY = from / layout.Columns * layout.TileHeight;
        var toX = to % layout.Columns * row;
        var toY = to / layout.Columns * layout.TileHeight;
        for (var r = 0; r < layout.TileHeight; r++)
            pixels.Slice((fromY + r) * stride + fromX, row).CopyTo(pixels.Slice((toY + r) * stride + toX, row));
    }

    private byte[] Encode(SKBitmap bitmap)
    {
        var bytes = EncodeAt(bitmap, _options.JpegQuality);
        return bytes.Length <= _options.MaxSheetBytes ? bytes : EncodeAt(bitmap, _options.FallbackJpegQuality);
    }

    private static byte[] EncodeAt(SKBitmap bitmap, int quality)
    {
        using var pixmap = bitmap.PeekPixels();
        using var data = pixmap.Encode(new SKJpegEncoderOptions(Math.Clamp(quality, 1, 100), SKJpegEncoderDownsample.Downsample420, SKJpegEncoderAlphaOption.Ignore))
                         ?? throw new InvalidOperationException("The sheet could not be encoded as JPEG.");
        return data.ToArray();
    }

    /// <summary> Writes a sheet through a temporary file and a rename; returns its length. </summary>
    private long WriteSheet(string sheetKey, byte[] bytes)
    {
        var path = SheetPath(sheetKey);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temp, bytes);
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
        return bytes.Length;
    }

    /******************************************************************
     *  Housekeeping
     ******************************************************************/

    /// <inheritdoc/>
    public long Delete(MediaAsset asset)
    {
        ArgumentNullException.ThrowIfNull(asset);
        long freed = 0;
        foreach (var key in SheetKeys(asset))
        {
            try
            {
                var info = new FileInfo(SheetPath(key));
                if (!info.Exists) continue;
                freed += info.Length;
                info.Delete();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger?.LogDebug(ex, "Trickplay: a sheet could not be deleted (the next sweep retries)");
            }
        }
        return freed;
    }

    /// <inheritdoc/>
    public int Sweep(IReadOnlyCollection<MediaAsset> assets)
    {
        ArgumentNullException.ThrowIfNull(assets);
        var root = SheetRoot;
        if (!Directory.Exists(root)) return 0;
        var named = new HashSet<string>(assets.SelectMany(SheetKeys), StringComparer.Ordinal);
        var deleted = 0;
        foreach (var folder in Directory.EnumerateDirectories(root))
        {
            var name = Path.GetFileName(folder);
            if (name.Length != 2 || !name.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f')) continue;
            foreach (var file in Directory.EnumerateFiles(folder))
            {
                var fileName = Path.GetFileName(file);
                var orphan = fileName.EndsWith(".tmp", StringComparison.Ordinal)
                             || (fileName.EndsWith(".jpg", StringComparison.Ordinal) && TrickplayLayout.IsKey(fileName[..^4]) && !named.Contains(fileName[..^4]));
                if (!orphan) continue;                               // never a file this generator did not name
                try
                {
                    if (DateTime.UtcNow - File.GetLastWriteTimeUtc(file) < SweepGrace) continue;
                    File.Delete(file);
                    deleted++;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _logger?.LogDebug(ex, "Trickplay: an orphaned sheet could not be deleted");
                }
            }
        }
        return deleted;
    }
}
