using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Snacks.MediaServer.Data;

namespace Snacks.MediaServer.Playback.Extras;

/// <summary>
///     The source facts trickplay depends on (a <see cref="LibraryFile"/> snapshot): its version, its timeline and its picture.
///     Everything that changes a tile's content or time is in here, so it is what the content key hashes.
/// </summary>
/// <param name="FileId"> <c>LibraryFile.Id</c>. </param>
/// <param name="Size"> File size. </param>
/// <param name="Mtime"> File mtime (UTC ticks). </param>
/// <param name="Container"> Probed container short name. </param>
/// <param name="StartTimeSeconds"> Container start time (source PTS of the first packet). </param>
/// <param name="DurationSeconds"> Container duration. </param>
/// <param name="Width"> Coded width. </param>
/// <param name="Height"> Coded height. </param>
/// <param name="SarNum"> Sample aspect numerator. </param>
/// <param name="SarDen"> Sample aspect denominator. </param>
/// <param name="Rotation"> Display rotation (90/180/270; ffmpeg rotates decoded frames by it). </param>
/// <param name="Hdr"> HDR format. </param>
/// <param name="ColorTransfer"> Probed transfer (smpte2084, arib-std-b67 …). </param>
/// <param name="ColorSpace"> Probed matrix (bt709, bt2020nc, smpte170m …). </param>
/// <param name="DolbyVisionProfile"> Dolby Vision profile, when any. </param>
/// <param name="HasVideo"> Whether the file has a video stream. </param>
/// <param name="FieldOrder"> Probed field order (<c>tt</c>, <c>bb</c> … mean interlaced: tiles are deinterlaced). </param>
public sealed record TrickplaySource(int FileId, long Size, long Mtime, string? Container, double? StartTimeSeconds, double? DurationSeconds,
                                     int? Width, int? Height, int? SarNum, int? SarDen, int? Rotation, HdrFormat Hdr, string? ColorTransfer,
                                     string? ColorSpace, int? DolbyVisionProfile, bool HasVideo, string? FieldOrder = null)
{
    /// <summary> The facts of <paramref name="file"/>. </summary>
    /// <param name="file"> A library file. </param>
    public static TrickplaySource Of(LibraryFile file)
    {
        ArgumentNullException.ThrowIfNull(file);
        return new TrickplaySource(file.Id, file.Size, file.Mtime, file.Container, file.StartTimeSeconds, file.DurationSeconds, file.Width, file.Height,
                                   file.SarNum, file.SarDen, file.Rotation, file.HdrFormat, file.ColorTransfer, file.ColorSpace, file.DolbyVisionProfile,
                                   file.Kind == LibraryFileKind.Video && !string.IsNullOrEmpty(file.VideoCodec) && file.Width > 0 && file.Height > 0, file.FieldOrder);
    }

    /// <summary> Whether the picture needs tone mapping to SDR (PQ or HLG, HDR10+, a Dolby Vision base layer). </summary>
    public bool NeedsToneMap
        => Hdr != HdrFormat.None
           || string.Equals(ColorTransfer, "smpte2084", StringComparison.OrdinalIgnoreCase)
           || string.Equals(ColorTransfer, "arib-std-b67", StringComparison.OrdinalIgnoreCase);

    /// <summary> The HLS timeline shift of this file (<see cref="Timeline.PlaybackTimeline.Origin"/>): what sessions and Continue use. </summary>
    public double HlsShift => Timeline.PlaybackTimeline.Origin(Container, StartTimeSeconds);
}

/// <summary>
///     The geometry and tick plan of one trickplay set — pure, unit-tested:
///     <list type="bullet">
///         <item><b>Interval</b> 10 s (5 s for titles under 20 minutes); tick n targets playback time n·interval, i.e. source
///               PTS <c>shift + n·interval</c> (<c>shift</c> = the session's timeline shift), shown by the nearest keyframe.</item>
///         <item><b>Tiles</b> 640 px wide (the player's thumbnail box is ≈ 614–640 device px on a 4K screen at DPR 2), height
///               from the display aspect (SAR and rotation applied), even; square or portrait pictures are 640 high.</item>
///         <item><b>Sheets</b> 5 columns × <c>clamp(⌊1800 / tileHeight⌋, 1, 8)</c> rows (16:9 → 5×5 = 3200×1800).</item>
///     </list>
/// </summary>
public sealed record TrickplayLayout
{
    /// <summary>
    ///     Version of the generator: bump when the output for the same inputs changes (it is part of every content key). 2:
    ///     interlaced sources are deinterlaced; a tile never copies a picture more than one entry away.
    /// </summary>
    public const int GeneratorVersion = 2;

    /// <summary> Tile width (and the longest side of a portrait tile), device px. </summary>
    public const int TileLongSide = 640;

    /// <summary> Columns per sheet. </summary>
    public const int SheetColumns = 5;

    /// <summary> Target sheet height (px) that sets the rows per sheet. </summary>
    public const int SheetHeightTarget = 1800;

    /// <summary> Most rows per sheet. </summary>
    public const int MaxSheetRows = 8;

    /// <summary> The default tick interval, seconds. </summary>
    public const double DefaultInterval = 10;

    /// <summary> The interval of short titles (<see cref="ShortTitleSeconds"/>), seconds. </summary>
    public const double ShortInterval = 5;

    /// <summary> Titles shorter than this use <see cref="ShortInterval"/>. </summary>
    public const double ShortTitleSeconds = 20 * 60;

    /// <summary> Most ticks of one set (a 33 h recording at 10 s); longer files are cut there. </summary>
    public const int MaxTicks = 12_000;

    /// <summary> Seconds between two ticks. </summary>
    public required double IntervalSeconds { get; init; }

    /// <summary> Tile width, px. </summary>
    public required int TileWidth { get; init; }

    /// <summary> Tile height, px. </summary>
    public required int TileHeight { get; init; }

    /// <summary> Columns per sheet. </summary>
    public required int Columns { get; init; }

    /// <summary> Rows per sheet. </summary>
    public required int Rows { get; init; }

    /// <summary> Tiles in all (tick n = playback time n·interval). </summary>
    public required int Ticks { get; init; }

    /// <summary> Source PTS of playback time 0 the ticks are on. </summary>
    public required double Shift { get; init; }

    /// <summary> Whether the tiles are tone-mapped from HDR. </summary>
    public bool ToneMap { get; init; }

    /// <summary> Tiles per sheet. </summary>
    [JsonIgnore]
    public int PerSheet => Columns * Rows;

    /// <summary> Sheets in all. </summary>
    [JsonIgnore]
    public int Sheets => (Ticks + PerSheet - 1) / PerSheet;

    /// <summary> Sheet width, px. </summary>
    [JsonIgnore]
    public int SheetWidth => Columns * TileWidth;

    /// <summary> Sheet height, px. </summary>
    [JsonIgnore]
    public int SheetHeight => Rows * TileHeight;

    /// <summary>
    ///     The layout of <paramref name="source"/> on the timeline whose time 0 is source PTS <paramref name="shift"/>, or null when
    ///     the file has no picture or no duration.
    /// </summary>
    /// <param name="source"> The file's facts. </param>
    /// <param name="shift"> The playback timeline's shift (a session's <c>TimelineShift</c>). </param>
    public static TrickplayLayout? For(TrickplaySource source, double shift)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (!source.HasVideo || source.DurationSeconds is not { } duration || !double.IsFinite(duration) || duration <= 0) return null;
        if (!double.IsFinite(shift)) return null;
        var (width, height) = TileSize(source.Width!.Value, source.Height!.Value, source.SarNum, source.SarDen, source.Rotation);
        var interval = duration < ShortTitleSeconds ? ShortInterval : DefaultInterval;
        // The session timeline runs from 0 to the end of the content: start − shift + duration.
        var start = source.StartTimeSeconds is { } s && double.IsFinite(s) ? s : 0;
        var end   = Math.Max(duration, start - shift + duration);
        var ticks = (int)Math.Clamp(Math.Ceiling(end / interval - 1e-9), 1, MaxTicks);
        return new TrickplayLayout
        {
            IntervalSeconds = interval, TileWidth = width, TileHeight = height, Columns = SheetColumns,
            Rows = Math.Clamp(SheetHeightTarget / height, 1, MaxSheetRows), Ticks = ticks, Shift = shift, ToneMap = source.NeedsToneMap,
        };
    }

    /// <summary> Tile size of a picture: 640 on its longer displayed side, the other side from its display aspect, both even. </summary>
    /// <param name="width"> Coded width. </param>
    /// <param name="height"> Coded height. </param>
    /// <param name="sarNum"> Sample aspect numerator (null/0 = square). </param>
    /// <param name="sarDen"> Sample aspect denominator. </param>
    /// <param name="rotation"> Display rotation (a quarter turn swaps the sides). </param>
    public static (int Width, int Height) TileSize(int width, int height, int? sarNum, int? sarDen, int? rotation)
    {
        if (width <= 0 || height <= 0) throw new ArgumentOutOfRangeException(nameof(width));
        var sar = sarNum is > 0 && sarDen is > 0 ? (double)sarNum.Value / sarDen.Value : 1.0;
        var aspect = width * sar / height;
        if (rotation is 90 or 270) aspect = 1 / aspect;
        aspect = Math.Clamp(aspect, 0.2, 5.0);
        return aspect >= 1
            ? (TileLongSide, Even(TileLongSide / aspect))
            : (Even(TileLongSide * aspect), TileLongSide);
    }

    private static int Even(double value) => Math.Max(2, (int)Math.Round(value / 2, MidpointRounding.AwayFromZero) * 2);

    /// <summary> Source PTS tick <paramref name="n"/> targets. </summary>
    /// <param name="n"> Tick index. </param>
    public double TargetOf(int n) => Shift + n * IntervalSeconds;

    /// <summary>
    ///     The keyframe each tick shows: the one nearest its target (a tie goes to the earlier; a target before the first
    ///     keyframe gets the first). <paramref name="keyframes"/> are ascending source PTS.
    /// </summary>
    /// <param name="keyframes"> The file's keyframes (source PTS, ascending). </param>
    public double[] KeyframesFor(IReadOnlyList<double> keyframes)
    {
        ArgumentNullException.ThrowIfNull(keyframes);
        if (keyframes.Count == 0) throw new ArgumentException("No keyframes.", nameof(keyframes));
        var result = new double[Ticks];
        var j = 0;
        for (var n = 0; n < Ticks; n++)
        {
            var target = TargetOf(n);
            while (j + 1 < keyframes.Count && keyframes[j + 1] <= target) j++;
            var chosen = keyframes[j];
            if (j + 1 < keyframes.Count && keyframes[j] <= target && keyframes[j + 1] - target < target - keyframes[j]) chosen = keyframes[j + 1];
            result[n] = chosen;
        }
        return result;
    }

    /******************************************************************
     *  Keys
     ******************************************************************/

    /// <summary>
    ///     The content key of this set for <paramref name="source"/>: SHA-256 over the file version, the timeline
    ///     shift, the generator version and the geometry, 64 lower-case hex. Never sent to players.
    /// </summary>
    /// <param name="source"> The file's facts. </param>
    public string ContentKey(TrickplaySource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        var text = string.Join('|', "snacks-asset-v1", "trickplay", source.FileId.ToString(CultureInfo.InvariantCulture),
                               source.Size.ToString(CultureInfo.InvariantCulture), source.Mtime.ToString(CultureInfo.InvariantCulture),
                               Microseconds(Shift), GeneratorVersion.ToString(CultureInfo.InvariantCulture),
                               IntervalSeconds.ToString("R", CultureInfo.InvariantCulture), TileWidth.ToString(CultureInfo.InvariantCulture),
                               TileHeight.ToString(CultureInfo.InvariantCulture), Columns.ToString(CultureInfo.InvariantCulture),
                               Rows.ToString(CultureInfo.InvariantCulture), Ticks.ToString(CultureInfo.InvariantCulture), ToneMap ? "sdr-tonemap" : "sdr");
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    }

    private static string Microseconds(double seconds) => ((long)Math.Round(seconds * 1e6)).ToString(CultureInfo.InvariantCulture);

    /// <summary>
    ///     The URL key of sheet <paramref name="index"/> of the set whose random key is <paramref name="urlKey"/>:
    ///     <c>HMAC-SHA256(urlKey, "sheet:" + index)</c> as 64 lower-case hex. Unguessable without the asset's random key, which
    ///     never leaves the server.
    /// </summary>
    /// <param name="urlKey"> The asset's random key (64 lower-case hex). </param>
    /// <param name="index"> Sheet index. </param>
    public static string SheetKey(string urlKey, int index)
    {
        if (!IsKey(urlKey)) throw new ArgumentException("Not a URL key.", nameof(urlKey));
        ArgumentOutOfRangeException.ThrowIfNegative(index);
        var mac = HMACSHA256.HashData(Convert.FromHexString(urlKey), Encoding.ASCII.GetBytes("sheet:" + index.ToString(CultureInfo.InvariantCulture)));
        return Convert.ToHexStringLower(mac);
    }

    /// <summary> A fresh random URL key (32 bytes, 64 lower-case hex). </summary>
    public static string NewUrlKey() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));

    /// <summary> Whether <paramref name="key"/> has the shape of a URL or sheet key (64 lower-case hex). </summary>
    /// <param name="key"> Candidate. </param>
    public static bool IsKey(string? key)
    {
        if (key is not { Length: 64 }) return false;
        foreach (var c in key)
            if (c is not (>= '0' and <= '9' or >= 'a' and <= 'f')) return false;
        return true;
    }

    /******************************************************************
     *  Wire
     ******************************************************************/

    /// <summary> JSON of the layout as stored in <see cref="MediaAsset.ParamsJson"/>. </summary>
    public string ToJson() => JsonSerializer.Serialize(this, Json);

    /// <summary> The layout stored in <paramref name="json"/>, or null when it is not one. </summary>
    /// <param name="json"> <see cref="MediaAsset.ParamsJson"/>. </param>
    public static TrickplayLayout? FromJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            var layout = JsonSerializer.Deserialize<TrickplayLayout>(json, Json);
            return layout is { IntervalSeconds: > 0, TileWidth: > 0, TileHeight: > 0, Columns: > 0, Rows: > 0, Ticks: > 0 } ? layout : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary> The manifest players read for the set whose random key is <paramref name="urlKey"/>. </summary>
    /// <param name="urlKey"> The asset's random key. </param>
    /// <param name="timeOffsetSeconds"> Continue references only: <c>start − shift</c> (stored positions → tile time). </param>
    public TrickplayManifest Manifest(string urlKey, double? timeOffsetSeconds = null)
        => new(IntervalSeconds, TileWidth, TileHeight, Columns, Rows,
               Enumerable.Range(0, Sheets).Select(i => SheetUrlPrefix + SheetKey(urlKey, i) + ".jpg").ToList(),
               timeOffsetSeconds is { } offset ? Math.Round(offset, 3) : null);

    /// <summary> Path prefix of every sheet URL. </summary>
    public const string SheetUrlPrefix = "/api/media/v1/trickplay/";
}

/// <summary>
///     Trickplay manifest: thumbnail n shows playback time n·<see cref="IntervalSeconds"/>; sheet i
///     covers thumbnails [i·columns·rows, (i+1)·columns·rows), laid out row by row.
/// </summary>
/// <param name="IntervalSeconds"> Seconds between thumbnails. </param>
/// <param name="TileWidth"> Thumbnail width, px. </param>
/// <param name="TileHeight"> Thumbnail height, px. </param>
/// <param name="Columns"> Thumbnails per sheet row. </param>
/// <param name="Rows"> Rows per sheet. </param>
/// <param name="Sheets"> Sheet URLs (<c>/api/media/v1/trickplay/{64-hex}.jpg</c>). </param>
/// <param name="TimeOffsetSeconds"> Continue references only: add to a stored <c>positionSeconds</c> to get the tile time. </param>
public sealed record TrickplayManifest(double IntervalSeconds, int TileWidth, int TileHeight, int Columns, int Rows, IReadOnlyList<string> Sheets,
                                       [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? TimeOffsetSeconds = null);
