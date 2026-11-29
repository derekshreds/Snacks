using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Snacks.MediaServer.Data;
using Snacks.MediaServer.Library.Probing;
using Snacks.MediaServer.Playback.Encoders;
using Snacks.MediaServer.Playback.Ffmpeg;
using Snacks.MediaServer.Playback.Timeline;

namespace Snacks.MediaServer.Playback.Extras;

/// <summary>
///     One 64×36 full-range luma picture of a keyframe inside a preview candidate window (stage 1 of the window choice), with
///     the statistics the rules read.
/// </summary>
public sealed class LumaSample
{
    /// <summary> Creates a sample. </summary>
    /// <param name="time"> The keyframe (source PTS). </param>
    /// <param name="pixels"> <see cref="PreviewPlan.SampleWidth"/> × <see cref="PreviewPlan.SampleHeight"/> grey bytes (0 = black, 255 = white). </param>
    public LumaSample(double time, byte[] pixels)
    {
        ArgumentNullException.ThrowIfNull(pixels);
        if (pixels.Length != PreviewPlan.SampleWidth * PreviewPlan.SampleHeight) throw new ArgumentException("Not a sample's size.", nameof(pixels));
        Time   = time;
        Pixels = pixels;
        double sum = 0, squares = 0, detail = 0;
        foreach (var p in pixels)
        {
            sum += p;
            squares += p * (double)p;
        }
        Mean      = sum / pixels.Length;
        Deviation = Math.Sqrt(Math.Max(0, squares / pixels.Length - Mean * Mean));
        const int w = PreviewPlan.SampleWidth, h = PreviewPlan.SampleHeight;
        for (var y = 0; y < h - 1; y++)
            for (var x = 0; x < w - 1; x++)
            {
                var p = pixels[y * w + x];
                detail += Math.Abs(p - pixels[y * w + x + 1]) + Math.Abs(p - pixels[(y + 1) * w + x]);
            }
        Detail = detail / ((w - 1) * (h - 1));
    }

    /// <summary> The keyframe (source PTS). </summary>
    public double Time { get; }

    /// <summary> The grey pixels. </summary>
    public byte[] Pixels { get; }

    /// <summary> Mean luma, 0–255. </summary>
    public double Mean { get; }

    /// <summary> Standard deviation of the luma (contrast). </summary>
    public double Deviation { get; }

    /// <summary> Mean absolute difference between neighbouring pixels (texture: 0 for a flat picture). </summary>
    public double Detail { get; }

    /// <summary> Whether it is black: dark and without contrast (a fade, a black card; ≈ <c>blackdetect</c>'s 10 % pixel threshold). </summary>
    public bool IsBlack => Mean < 26 && Deviation < 12;

    /// <summary> Whether it is a flat picture (a solid colour, a blank card). </summary>
    public bool IsFlat => Deviation < 6 && Detail < 2;

    /// <summary> Mean absolute pixel difference to <paramref name="other"/> (motion between two samples). </summary>
    /// <param name="other"> Another sample. </param>
    public double DifferenceTo(LumaSample other)
    {
        ArgumentNullException.ThrowIfNull(other);
        double sum = 0;
        for (var i = 0; i < Pixels.Length; i++) sum += Math.Abs(Pixels[i] - other.Pixels[i]);
        return sum / Pixels.Length;
    }
}

/// <summary> How one candidate window fared in stage 1. </summary>
/// <param name="Start"> Its first keyframe (source PTS). </param>
/// <param name="Score"> Its rank score (higher first); <c>double.NegativeInfinity</c> when rejected. </param>
/// <param name="Rejected">
///     Why it was rejected (<c>black</c>, <c>flat</c>, <c>static</c>, <c>unsampled</c>), or <c>dark</c> (usable when no window is
///     better), or null.
/// </param>
public sealed record PreviewCandidate(double Start, double Score, string? Rejected);

/// <summary> What the stage-2 analysis branch of an encode found. </summary>
/// <param name="Rejected"> Why the window is unusable (<c>black</c>, <c>static</c>, <c>flashes</c>), or null when it passed. </param>
public sealed record PreviewVerdict(string? Rejected)
{
    /// <summary> Whether the window passed. </summary>
    public bool Passed => Rejected == null;
}

/// <summary>
///     The plan of one motion preview — pure, unit-tested:
///     <list type="bullet">
///         <item><b>Range</b> of window starts: <c>[max(introEnd, start + 8 % D), min(creditsStart, start + 66 % D) − 20 s]</c>
///               (source PTS; intro and credits from chapter titles, <see cref="ChapterMarkers"/>); empty → no preview.</item>
///         <item><b>Candidates</b>: up to <see cref="MaxCandidates"/> keyframes spread over the range; each window is sampled at
///               up to <see cref="SamplesPerWindow"/> keyframes as 64×36 luma (<see cref="LumaSample"/>); black, flat, dark or
///               static windows are rejected; the rest ranked by contrast, texture, motion and brightness, with a preference for
///               the middle of the range (<see cref="Rank"/>).</item>
///         <item><b>Output</b>: <see cref="ClipSeconds"/> s from a keyframe, the source's display size fitted into
///               <see cref="BoxWidth"/>×<see cref="BoxHeight"/> (never above it), square pixels, ≤ 30 fps, BT.709 SDR (HDR
///               tone-mapped with zscale), H.264 High yuv420p, <c>+faststart</c>, no audio, no metadata, VBV-capped so the file
///               stays under <see cref="MaxBytes"/> (the player shell refuses previews over 12 MiB).</item>
///         <item><b>Stage 2</b>: the encode carries a 320-px analysis branch (<c>blackdetect</c>, <c>freezedetect</c>, <c>scdet</c>);
///               <see cref="Verify"/> reads its log.</item>
///     </list>
/// </summary>
public sealed partial record PreviewPlan
{
    /// <summary> Version of the generator: bump when the output for the same inputs changes (part of every content key). </summary>
    public const int GeneratorVersion = 1;

    /// <summary> Length of a preview, seconds. </summary>
    public const double ClipSeconds = 20;

    /// <summary> The box the picture is fitted into (never enlarged). </summary>
    public const int BoxWidth = 1920;

    /// <summary> The box the picture is fitted into (never enlarged). </summary>
    public const int BoxHeight = 1080;

    /// <summary> Highest frame rate written (faster sources are halved, or set to this). </summary>
    public const double MaxFrameRate = 30;

    /// <summary>
    ///     Video rate cap (kb/s, <c>-maxrate</c> = <c>-bufsize</c>): at most (4.2 × 20 + 4.2) / 8 ≈ 11.0 MB for 20 s plus the
    ///     index — under <see cref="MaxBytes"/>.
    /// </summary>
    public const int RateKbps = 4200;

    /// <summary> The cap of the one re-encode of a file that came out over <see cref="MaxBytes"/>. </summary>
    public const int FallbackRateKbps = 3000;

    /// <summary> Largest preview kept (11.5 MiB; the player shell refuses more than 12 MiB). </summary>
    public const long MaxBytes = 12_058_624;

    /// <summary> Share of the runtime a window never starts in (the opening: titles, logos, cold opens). </summary>
    public const double SkipStartFraction = 0.08;

    /// <summary> Share of the runtime a window must end within (never the last third: the ending, the credits). </summary>
    public const double EndFraction = 0.66;

    /// <summary> Most candidate windows sampled in stage 1. </summary>
    public const int MaxCandidates = 24;

    /// <summary> Keyframes sampled per candidate window. </summary>
    public const int SamplesPerWindow = 4;

    /// <summary> Windows encoded (and verified) at most before the title is given up. </summary>
    public const int MaxTries = 3;

    /// <summary> Stage-1 sample width, px. </summary>
    public const int SampleWidth = 64;

    /// <summary> Stage-1 sample height, px. </summary>
    public const int SampleHeight = 36;

    /// <summary> A window whose samples average below this luma is too dark for a 4 Mb/s clip. </summary>
    public const double DarkMean = 30;

    /// <summary> Consecutive samples closer than this (mean absolute difference) show the same picture (a still, a held card). </summary>
    public const double StaticDifference = 0.75;

    /// <summary> <c>scdet</c> score (0–100) above which a change counts towards flashes. </summary>
    public const double FlashScore = 60;

    /// <summary> Output width, px. </summary>
    public required int Width { get; init; }

    /// <summary> Output height, px. </summary>
    public required int Height { get; init; }

    /// <summary> Frame rate written when the source is faster than <see cref="MaxFrameRate"/>; null keeps the source's. </summary>
    public double? FrameRate { get; init; }

    /// <summary> Whether the picture is tone-mapped from HDR (zscale). </summary>
    public bool ToneMap { get; init; }

    /// <summary> Whether the source is interlaced (deinterlaced with bwdif). </summary>
    public bool Deinterlace { get; init; }

    /// <summary> Earliest window start (source PTS). </summary>
    public required double RangeStart { get; init; }

    /// <summary> Latest window start (source PTS). </summary>
    public required double RangeEnd { get; init; }

    /// <summary> The container start (source PTS of the first packet; <c>-ss</c> counts from it). </summary>
    public double ContainerStart { get; init; }

    /******************************************************************
     *  Planning
     ******************************************************************/

    /// <summary>
    ///     The plan of <paramref name="file"/>, or null when it can have no preview: no picture or duration, Dolby Vision profile 5,
    ///     or a runtime too short for a window inside its range (about a minute).
    /// </summary>
    /// <param name="file"> A video version. </param>
    public static PreviewPlan? For(LibraryFile file)
    {
        ArgumentNullException.ThrowIfNull(file);
        if (file.Kind != LibraryFileKind.Video || string.IsNullOrEmpty(file.VideoCodec) || file.Width is not > 0 || file.Height is not > 0) return null;
        if (file.DolbyVisionProfile == 5) return null;
        if (file.DurationSeconds is not { } duration || !double.IsFinite(duration) || duration <= 0) return null;
        var start = file.StartTimeSeconds is { } s && double.IsFinite(s) ? s : 0;
        var chapters = StoredJson.DeserializeList<StoredChapter>(file.ChaptersJson);
        if (Range(start, duration, chapters) is not { } range) return null;
        var (width, height) = OutputSize(file.Width.Value, file.Height.Value, file.SarNum, file.SarDen, file.Rotation);
        return new PreviewPlan
        {
            Width = width, Height = height, FrameRate = OutputFrameRate(file.FrameRate), ToneMap = TrickplaySource.Of(file).NeedsToneMap,
            Deinterlace = IsInterlaced(file.FieldOrder), RangeStart = range.Start, RangeEnd = range.End, ContainerStart = start,
        };
    }

    /// <summary>
    ///     The window starts allowed (source PTS): after the intro and the first <see cref="SkipStartFraction"/> of the runtime, and
    ///     ending before the credits and <see cref="EndFraction"/> of it; null when no <see cref="ClipSeconds"/> window fits.
    /// </summary>
    /// <param name="containerStart"> The container start (source PTS). </param>
    /// <param name="duration"> The runtime. </param>
    /// <param name="chapters"> The version's chapters (source PTS). </param>
    public static (double Start, double End)? Range(double containerStart, double duration, IReadOnlyList<StoredChapter> chapters)
    {
        ArgumentNullException.ThrowIfNull(chapters);
        if (!double.IsFinite(duration) || duration <= 0) return null;
        var lo = containerStart + SkipStartFraction * duration;
        var end = containerStart + EndFraction * duration;
        if (chapters.FirstOrDefault(c => ChapterMarkers.IsIntro(c.Title)) is { } intro && double.IsFinite(intro.End)) lo = Math.Max(lo, intro.End);
        if (chapters.FirstOrDefault(c => ChapterMarkers.IsCredits(c.Title)) is { } credits && double.IsFinite(credits.Start)) end = Math.Min(end, credits.Start);
        var hi = end - ClipSeconds;
        return hi >= lo ? (lo, hi) : null;
    }

    /// <summary>
    ///     The output size of a picture: its displayed size (SAR and rotation applied) fitted into <see cref="BoxWidth"/> ×
    ///     <see cref="BoxHeight"/> (portrait pictures into the box turned), never larger than displayed, both even.
    /// </summary>
    /// <param name="width"> Coded width. </param>
    /// <param name="height"> Coded height. </param>
    /// <param name="sarNum"> Sample aspect numerator (null/0 = square). </param>
    /// <param name="sarDen"> Sample aspect denominator. </param>
    /// <param name="rotation"> Display rotation (a quarter turn swaps the sides). </param>
    public static (int Width, int Height) OutputSize(int width, int height, int? sarNum, int? sarDen, int? rotation)
        => FitDisplay(width, height, sarNum, sarDen, rotation, BoxWidth, BoxHeight);

    /// <summary> The displayed size of a picture fitted into <paramref name="boxWidth"/> × <paramref name="boxHeight"/> (or the box turned for portrait), never enlarged, even. </summary>
    internal static (int Width, int Height) FitDisplay(int width, int height, int? sarNum, int? sarDen, int? rotation, int boxWidth, int boxHeight)
    {
        if (width <= 0 || height <= 0) throw new ArgumentOutOfRangeException(nameof(width));
        var sar = sarNum is > 0 && sarDen is > 0 ? (double)sarNum.Value / sarDen.Value : 1.0;
        // Displayed size: an anamorphic picture keeps its height and stretches its width (as players show it).
        double w = width * sar, h = height;
        if (rotation is 90 or 270) (w, h) = (h, w);
        var (boxW, boxH) = w >= h ? (boxWidth, boxHeight) : (boxHeight, boxWidth);
        var scale = Math.Min(1.0, Math.Min(boxW / w, boxH / h));
        return (Even(w * scale), Even(h * scale));
    }

    private static int Even(double value) => Math.Max(2, (int)Math.Floor(value / 2 + 1e-9) * 2);

    /// <summary> The frame rate to write for a source rate (null: keep it): above 30 it is halved while that stays above 30, else 30. </summary>
    /// <param name="sourceRate"> The probed frame rate. </param>
    public static double? OutputFrameRate(double? sourceRate)
    {
        if (sourceRate is not { } rate || !double.IsFinite(rate) || rate <= MaxFrameRate + 0.5) return null;
        var half = rate / 2;
        while (half > MaxFrameRate + 0.5) half /= 2;
        return half >= 23 ? Math.Round(half, 3) : MaxFrameRate;
    }

    /// <summary> Whether a probed field order means interlaced. </summary>
    /// <param name="fieldOrder"> ffprobe <c>field_order</c>. </param>
    public static bool IsInterlaced(string? fieldOrder) => (fieldOrder ?? "").ToLowerInvariant() is "tt" or "bb" or "tb" or "bt";

    /******************************************************************
     *  Window choice
     ******************************************************************/

    /// <summary>
    ///     The candidate window starts: the keyframes inside the range, at most <see cref="MaxCandidates"/> spread over it (the
    ///     keyframe nearest each of <see cref="MaxCandidates"/> evenly spaced times). <paramref name="keyframes"/> are ascending.
    /// </summary>
    /// <param name="keyframes"> The file's keyframes (source PTS, ascending). </param>
    public IReadOnlyList<double> Candidates(IReadOnlyList<double> keyframes)
    {
        ArgumentNullException.ThrowIfNull(keyframes);
        var inside = keyframes.Where(k => k >= RangeStart - 1e-6 && k <= RangeEnd + 1e-6).ToList();
        if (inside.Count <= MaxCandidates) return inside;
        var picked = new SortedSet<double>();
        for (var i = 0; i < MaxCandidates; i++)
        {
            var target = RangeStart + (RangeEnd - RangeStart) * (i + 0.5) / MaxCandidates;
            var nearest = inside.MinBy(k => Math.Abs(k - target));
            picked.Add(nearest);
        }
        return [.. picked];
    }

    /// <summary> The keyframes sampled for the window starting at <paramref name="start"/>: the start and up to three more inside it, spread out. </summary>
    /// <param name="start"> The window's first keyframe. </param>
    /// <param name="keyframes"> The file's keyframes (ascending). </param>
    public static IReadOnlyList<double> SampleKeyframes(double start, IReadOnlyList<double> keyframes)
    {
        ArgumentNullException.ThrowIfNull(keyframes);
        var inside = keyframes.Where(k => k >= start - 1e-6 && k < start + ClipSeconds).ToList();
        if (inside.Count == 0) return [start];
        var picked = new SortedSet<double> { inside[0] };
        for (var j = 1; j < SamplesPerWindow; j++)
        {
            var target = start + ClipSeconds * j / SamplesPerWindow;
            picked.Add(inside.MinBy(k => Math.Abs(k - target)));
        }
        return [.. picked];
    }

    /// <summary>
    ///     Stage 1: scores every candidate window from its samples, best first; rejected windows last (with why).
    ///     <list type="bullet">
    ///         <item>rejected: a black or flat sample (<see cref="LumaSample.IsBlack"/>, <see cref="LumaSample.IsFlat"/>), every
    ///               consecutive pair closer than <see cref="StaticDifference"/> (the same picture throughout), or no sample at all;</item>
    ///         <item>dark (a mean below <see cref="DarkMean"/>): ranked after every other usable window — a title dark throughout
    ///               still gets its best one rather than none;</item>
    ///         <item>score: contrast <c>min(σ/60, 1)</c> + texture <c>min(detail/12, 1)</c> + 0.6 · motion <c>min(Δ/20, 1)</c> + 0.4 ·
    ///               brightness <c>clamp((μ − 30)/60, 0, 1)</c> + 0.5 · centre (1 at the middle of the range, 0 at its ends).</item>
    ///     </list>
    /// </summary>
    /// <param name="samples"> Window start → its samples. </param>
    public IReadOnlyList<PreviewCandidate> Rank(IReadOnlyDictionary<double, IReadOnlyList<LumaSample>> samples)
    {
        ArgumentNullException.ThrowIfNull(samples);
        var result = new List<PreviewCandidate>();
        foreach (var (start, list) in samples)
        {
            var rejected = Reject(list);
            if (rejected is not (null or "dark"))
            {
                result.Add(new PreviewCandidate(start, double.NegativeInfinity, rejected));
                continue;
            }
            var mean = list.Average(s => s.Mean);
            var contrast = Math.Min(list.Average(s => s.Deviation) / 60, 1);
            var texture = Math.Min(list.Average(s => s.Detail) / 12, 1);
            var motion = list.Count > 1 ? Math.Min(Enumerable.Range(1, list.Count - 1).Average(i => list[i].DifferenceTo(list[i - 1])) / 20, 1) : 0.5;
            var brightness = Math.Clamp((mean - 30) / 60, 0, 1);
            var span = RangeEnd - RangeStart;
            var centre = span <= 0 ? 1 : 1 - Math.Abs(2 * (start - RangeStart) / span - 1);
            result.Add(new PreviewCandidate(start, contrast + texture + 0.6 * motion + 0.4 * brightness + 0.5 * centre, rejected));
        }
        return result.OrderBy(c => c.Rejected == null ? 0 : c.Rejected == "dark" ? 1 : 2).ThenByDescending(c => c.Score).ThenBy(c => c.Start).ToList();
    }

    private static string? Reject(IReadOnlyList<LumaSample> list)
    {
        if (list.Count == 0) return "unsampled";
        if (list.Any(s => s.IsBlack)) return "black";
        if (list.Any(s => s.IsFlat)) return "flat";
        if (list.Count > 1 && Enumerable.Range(1, list.Count - 1).All(i => list[i].DifferenceTo(list[i - 1]) < StaticDifference)) return "static";
        if (list.Average(s => s.Mean) < DarkMean) return "dark";
        return null;
    }

    /******************************************************************
     *  Encode (stage 2 rides along)
     ******************************************************************/

    /// <summary> Which stage-2 detectors the host's ffmpeg has (a missing one is skipped, never fatal). </summary>
    /// <param name="Black"> <c>blackdetect</c>. </param>
    /// <param name="Freeze"> <c>freezedetect</c>. </param>
    /// <param name="Scenes"> <c>scdet</c>. </param>
    public sealed record Detectors(bool Black, bool Freeze, bool Scenes)
    {
        /// <summary> All three. </summary>
        public static Detectors All { get; } = new(true, true, true);

        /// <summary> Whether any is available. </summary>
        public bool Any => Black || Freeze || Scenes;
    }

    /// <summary> The picture chain of the clip: deinterlace, scale (or zscale tone map) to the output size in BT.709, square pixels, frame rate. </summary>
    /// <param name="file"> The source (its colour tags decide the untagged-matrix rule). </param>
    public string PictureChain(LibraryFile file)
    {
        ArgumentNullException.ThrowIfNull(file);
        var parts = new List<string>();
        if (Deinterlace) parts.Add(FfmpegPlaybackArgs.Deinterlacer);
        if (ToneMap)
        {
            parts.Add(FfmpegPlaybackArgs.ScaleAndMap(ToneMapper.Zscale, Width, Height));
            parts.Add(FfmpegPlaybackArgs.HdrSideDataDrop);
        }
        else
        {
            parts.Add(string.Create(CultureInfo.InvariantCulture,
                                    $"scale={Width}:{Height}:flags=bicubic{KeyframeDecoder.MatrixOption(file.ColorSpace, file.Width, file.Height)}:out_color_matrix=bt709:out_range=tv"));
            parts.Add("format=yuv420p");
        }
        parts.Add("setparams=range=tv:color_primaries=bt709:color_trc=bt709:colorspace=bt709,setsar=1");
        if (FrameRate is { } rate) parts.Add("fps=" + rate.ToString("0.###", CultureInfo.InvariantCulture));
        return string.Join(',', parts);
    }

    /// <summary>
    ///     The ffmpeg argv of one try (argv only, never a shell): <see cref="ClipSeconds"/> s of the first video stream from
    ///     <paramref name="start"/> (input-side <c>-ss</c>/<c>-t</c>, so the analysis branch stops with the clip), one thread
    ///     everywhere, the clip encoded with libx264 into <paramref name="output"/> and — with any <paramref name="detectors"/> —
    ///     a 320-px copy through <c>blackdetect</c>, <c>freezedetect</c> and <c>scdet</c> into a null sink (their findings are
    ///     logged; <c>-loglevel verbose</c> for <c>scdet</c>).
    /// </summary>
    /// <param name="file"> The source. </param>
    /// <param name="start"> The window's first keyframe (source PTS). </param>
    /// <param name="rateKbps"> The VBV cap. </param>
    /// <param name="output"> The MP4 to write. </param>
    /// <param name="detectors"> The stage-2 detectors to run. </param>
    public IReadOnlyList<string> EncodeArguments(LibraryFile file, double start, int rateKbps, string output, Detectors detectors)
    {
        ArgumentNullException.ThrowIfNull(file);
        ArgumentNullException.ThrowIfNull(detectors);
        var seek = Math.Max(0, start - ContainerStart);
        var picture = PictureChain(file);
        string graph;
        if (detectors.Any)
        {
            var checks = new List<string> { "scale=320:-2" };
            if (detectors.Black) checks.Add("blackdetect=d=0.5:pic_th=0.98");
            if (detectors.Freeze) checks.Add("freezedetect=n=0.003:d=3");
            if (detectors.Scenes) checks.Add("scdet=threshold=" + FlashScore.ToString("0", CultureInfo.InvariantCulture));
            checks.Add("nullsink");
            graph = "[0:v:0]" + picture + ",split=2[clip][check];[check]" + string.Join(',', checks);
        }
        else graph = "[0:v:0]" + picture + "[clip]";
        var rate = (FrameRate ?? file.FrameRate ?? 24) is var fps && double.IsFinite(fps) && fps > 0 ? fps : 24;
        var gop = Math.Max(12, (int)Math.Round(rate * 2));
        var cap = rateKbps.ToString(CultureInfo.InvariantCulture) + "k";
        return
        [
            "-hide_banner", "-nostdin", "-nostats", "-loglevel", "verbose", "-y",
            "-threads", "1", "-ss", PlaybackTimeline.Seconds(seek), "-t", PlaybackTimeline.Seconds(ClipSeconds),
            "-protocol_whitelist", "file", "-i", "file:" + file.Path,
            "-filter_threads", "1", "-filter_complex_threads", "1", "-filter_complex", graph,
            "-map", "[clip]", "-an", "-sn", "-dn", "-map_metadata", "-1", "-map_chapters", "-1",
            "-c:v", "libx264", "-preset", "slow", "-tune", "film", "-profile:v", "high", "-pix_fmt", "yuv420p",
            "-crf", "20", "-maxrate", cap, "-bufsize", cap, "-g", gop.ToString(CultureInfo.InvariantCulture),
            "-x264-params", "threads=1:lookahead-threads=1",
            "-movflags", "+faststart", "-f", "mp4", output,
        ];
    }

    /// <summary> The ffmpeg argv that decodes a finished clip's first frame as RGBA (the poster: exactly what the clip shows first). </summary>
    /// <param name="clip"> The MP4. </param>
    public IReadOnlyList<string> PosterArguments(string clip) =>
    [
        "-hide_banner", "-nostdin", "-nostats", "-loglevel", "error", "-threads", "1",
        "-protocol_whitelist", "file", "-i", "file:" + clip, "-map", "0:v:0", "-frames:v", "1",
        "-filter_threads", "1", "-vf", "scale=in_range=tv:in_color_matrix=bt709,format=rgba", "-f", "rawvideo", "-pix_fmt", "rgba", "pipe:1",
    ];

    [GeneratedRegex(@"\bblack_start:\s*-?[0-9.]", RegexOptions.CultureInvariant)]
    private static partial Regex BlackLine();

    [GeneratedRegex(@"lavfi\.freezedetect\.freeze_start:\s*-?[0-9.]", RegexOptions.CultureInvariant)]
    private static partial Regex FreezeLine();

    [GeneratedRegex(@"lavfi\.scd\.score:\s*([0-9.]+),\s*lavfi\.scd\.time:\s*(-?[0-9.]+)", RegexOptions.CultureInvariant)]
    private static partial Regex SceneLine();

    /// <summary>
    ///     Stage 2: the verdict of an encode's analysis log — black (any <c>blackdetect</c> run of ≥ 0.5 s at 98 % black pixels),
    ///     static (any <c>freezedetect</c> freeze of ≥ 3 s: an animation's held cel of a second or two is not one), or flashes (more than two <c>scdet</c> changes above
    ///     <see cref="FlashScore"/> within 2 s).
    /// </summary>
    /// <param name="log"> The ffmpeg stderr lines. </param>
    public static PreviewVerdict Verify(IEnumerable<string> log)
    {
        ArgumentNullException.ThrowIfNull(log);
        var changes = new List<double>();
        foreach (var line in log)
        {
            if (line.Length > 4096) continue;
            if (BlackLine().IsMatch(line)) return new PreviewVerdict("black");
            if (FreezeLine().IsMatch(line)) return new PreviewVerdict("static");
            var scene = SceneLine().Match(line);
            if (scene.Success && double.TryParse(scene.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var score)
                && double.TryParse(scene.Groups[2].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var time) && score > FlashScore)
                changes.Add(time);
        }
        changes.Sort();
        for (var i = 0; i + 2 < changes.Count; i++)
            if (changes[i + 2] - changes[i] < 2) return new PreviewVerdict("flashes");
        return new PreviewVerdict(null);
    }

    /******************************************************************
     *  Keys and parameters
     ******************************************************************/

    /// <summary>
    ///     The content key of this preview of <paramref name="file"/>: SHA-256 over the file version, the generator
    ///     version and the output rules, 64 lower-case hex. Never sent to players.
    /// </summary>
    /// <param name="file"> The version. </param>
    public string ContentKey(LibraryFile file)
    {
        ArgumentNullException.ThrowIfNull(file);
        var text = string.Join('|', "snacks-asset-v1", "preview", file.Id.ToString(CultureInfo.InvariantCulture), file.Size.ToString(CultureInfo.InvariantCulture),
                               file.Mtime.ToString(CultureInfo.InvariantCulture), GeneratorVersion.ToString(CultureInfo.InvariantCulture),
                               Width.ToString(CultureInfo.InvariantCulture) + "x" + Height.ToString(CultureInfo.InvariantCulture),
                               FrameRate?.ToString("R", CultureInfo.InvariantCulture) ?? "src", ToneMap ? "tonemap" : "sdr", Deinterlace ? "deint" : "prog",
                               ClipSeconds.ToString("R", CultureInfo.InvariantCulture), RateKbps.ToString(CultureInfo.InvariantCulture));
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    }

    /// <summary> JSON of the plan as stored in <see cref="MediaAsset.ParamsJson"/> at request time. </summary>
    public string ToJson() => JsonSerializer.Serialize(this, Json);

    /// <summary> The plan stored in <paramref name="json"/>, or null when it is not one. </summary>
    /// <param name="json"> <see cref="MediaAsset.ParamsJson"/>. </param>
    public static PreviewPlan? FromJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            var plan = JsonSerializer.Deserialize<PreviewPlan>(json, Json);
            return plan is { Width: > 0, Height: > 0 } && double.IsFinite(plan.RangeStart) && double.IsFinite(plan.RangeEnd) && plan.RangeEnd >= plan.RangeStart ? plan : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    /// <summary> What a finished preview records (<see cref="MediaAsset.ParamsJson"/> once ready): the plan, the window and the encode. </summary>
    /// <param name="start"> The window's first keyframe (source PTS). </param>
    /// <param name="rateKbps"> The VBV cap it was encoded with. </param>
    /// <param name="tries"> Windows encoded. </param>
    /// <param name="rejected"> Why the windows tried before it were rejected (stage 2). </param>
    public string ResultJson(double start, int rateKbps, int tries, IReadOnlyList<string>? rejected = null)
        => JsonSerializer.Serialize(new
        {
            width = Width, height = Height, frameRate = FrameRate, toneMap = ToneMap, deinterlace = Deinterlace, rangeStart = Math.Round(RangeStart, 3),
            rangeEnd = Math.Round(RangeEnd, 3), containerStart = Math.Round(ContainerStart, 3), start = Math.Round(start, 3), seconds = ClipSeconds, rateKbps,
            tries, rejected = rejected is { Count: > 0 } ? rejected : null,
        }, Json);
}
