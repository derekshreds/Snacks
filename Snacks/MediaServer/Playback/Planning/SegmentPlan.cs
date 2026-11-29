using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Snacks.MediaServer.Playback.Timeline;

namespace Snacks.MediaServer.Playback.Planning;

/// <summary> The two plan modes (+ the no-index fallback). </summary>
public enum SegmentPlanMode
{
    /// <summary>
    ///     (a) Direct Stream sessions: a single-level plan on source keyframes (copy boundaries) shared by Original and
    ///     every transcoded rung, so auto-ABR may switch between them at any boundary.
    /// </summary>
    Copy,

    /// <summary>
    ///     (b) Transcode-only sessions: the copy plan subdivided into ≤ ~4 s segments; transcode chunks only start at
    ///     copy boundaries (clean source keyframes). Never mixed with an Original variant.
    /// </summary>
    TwoLevel,

    /// <summary> No keyframe index yet: fixed ~4 s boundaries, transcode only, chunks start with an accurate seek. </summary>
    Fixed,
}

/// <summary>
///     A segment plan: playlist-time boundaries of every segment of one file version. Identical for
///     every video and audio rendition of a session, so all media playlists of a session list the same EXTINFs.
/// </summary>
public sealed record SegmentPlan
{
    /// <summary>
    ///     Planner algorithm version: bump whenever any rule that moves a boundary changes. 2: every
    ///     keyframe is a boundary candidate (a close successor makes the chunk start an accurate seek instead), the fixed
    ///     plan's first boundary follows the container start, and plans carry their timeline origin.
    /// </summary>
    public const int AlgorithmVersion = 2;

    /// <summary> Mode. </summary>
    public required SegmentPlanMode Mode { get; init; }

    /// <summary> Total duration (end of the last segment). </summary>
    public required double Duration { get; init; }

    /// <summary> Playlist start time of each segment; <c>Boundaries[0] = 0</c>. </summary>
    public required double[] Boundaries { get; init; }

    /// <summary>
    ///     The source keyframe PTS a run starting at segment <c>n</c> lands on (copy runs cut on it, keyframe-aligned
    ///     transcode chunks seek to it). Equals <see cref="Boundaries"/> except at 0 (the first keyframe), for open-GOP
    ///     adjusted boundaries (the CRA, while the boundary is the start of its leading frames) and for sub-segments
    ///     and fixed plans (the boundary itself).
    /// </summary>
    public required double[] KeyframeAt { get; init; }

    /// <summary> Whether a transcode chunk may start at segment <c>n</c> with a no-preroll seek (a copy boundary). </summary>
    public required bool[] ChunkStart { get; init; }

    /// <summary> Two-level plans: the copy segment each sub-segment belongs to; otherwise the identity. </summary>
    public required int[] CopyIndex { get; init; }

    /// <summary> Whether <see cref="Boundaries"/> were moved to the start of open-GOP leading frames. </summary>
    public bool OpenGopAdjusted { get; init; }

    /// <summary> Whether the source is known to use open GOPs but the plan could not be adjusted (leads unknown). </summary>
    public bool OpenGopUnadjusted { get; init; }

    /// <summary>
    ///     Per segment: another source keyframe follows the boundary keyframe within the seek margin (dense or all-intra
    ///     streams), so a no-preroll <c>-ss keyframe + 0.135</c> could land on it — a transcode chunk starting there seeks
    ///     accurately to the boundary instead (decoding from that very keyframe). <see langword="null"/> = none.
    /// </summary>
    public bool[]? CloseKeyframe { get; init; }

    /// <summary>
    ///     Fixed plans built from a keyframe index (sources whose keyframes are too far apart to copy): the last keyframe
    ///     at or before each boundary, where an accurate chunk start begins decoding. <see langword="null"/> = unknown (no
    ///     index: the chunk seeks a fixed preroll earlier). Not in the hash: the trimmed output is the same either way.
    /// </summary>
    public double[]? SeekFrom { get; init; }

    /// <summary>
    ///     Source PTS of playback time 0 (<see cref="PlaybackTimeline.Origin"/>): <c>t = source PTS − Origin</c>. 0 for the
    ///     files Chromium plays directly (t = source PTS); the container start (on the AAC grid) for MPEG-TS,
    ///     AVI … and for any file starting more than 10 s in, so a DVR recording that starts at 15 h plays from 0.
    ///     Boundaries, keyframes and the duration of a plan are in <c>t</c>; ffmpeg arguments add the origin back.
    /// </summary>
    public double Origin { get; init; }

    /// <summary>
    ///     Whether ffmpeg seeks the source container by searching timestamps (MPEG-TS, MPEG-PS …;
    ///     <see cref="PlaybackTimeline.SeeksBySearch"/>): such a seek lands on any packet before its target, so every
    ///     transcode chunk after the first seeks a margin before a keyframe at or before its boundary and trims to the
    ///     boundary (<see cref="NeedsAccurateSeek"/>). In the hash: a chunk of such a plan produced with the keyframe seek
    ///     starts late and must never be served.
    /// </summary>
    public bool SeekBySearch { get; init; }

    /// <summary>
    ///     The source's average frame rate, when known (informational, not in the hash: it moves no boundary that the
    ///     boundaries themselves do not already record). An accurate chunk start may land at most about one frame after its
    ///     boundary; the splitter treats more as a missed seek.
    /// </summary>
    public double? FrameRate { get; init; }

    /// <summary> Number of segments. </summary>
    public int Count => Boundaries.Length;

    /// <summary> EXTINF of segment <paramref name="n"/>: up to the next boundary, the last one up to the duration. </summary>
    /// <param name="n"> Segment index. </param>
    public double DurationOf(int n) => (n + 1 < Boundaries.Length ? Boundaries[n + 1] : Duration) - Boundaries[n];

    /// <summary> <c>EXT-X-TARGETDURATION</c>: the longest EXTINF rounded up. </summary>
    public int TargetDuration
    {
        get
        {
            var max = 0.0;
            for (var n = 0; n < Count; n++) max = Math.Max(max, DurationOf(n));
            return (int)Math.Ceiling(max - 1e-6);
        }
    }

    /// <summary> The segment containing playback time <paramref name="t"/> (clamped to the plan). </summary>
    /// <param name="t"> Playback time. </param>
    public int SegmentAt(double t)
    {
        if (t <= 0) return 0;
        var index = Array.BinarySearch(Boundaries, t + PlaybackTimeline.BoundaryTolerance);
        if (index < 0) index = ~index - 1;
        return Math.Clamp(index, 0, Count - 1);
    }

    /// <summary>
    ///     Whether a transcode chunk starting at <paramref name="n"/> must use an accurate seek to
    ///     <c>Boundaries[n]</c> (decoding from the previous keyframe) instead of a no-preroll seek to the keyframe: open-GOP
    ///     adjusted and fixed plans, boundaries followed by a close keyframe and every chunk of a
    ///     timestamp-searched container (<see cref="SeekBySearch"/>).
    /// </summary>
    /// <param name="n"> Chunk start segment. </param>
    public bool NeedsAccurateSeek(int n) => n > 0 && (SeekBySearch || OpenGopAdjusted || Mode == SegmentPlanMode.Fixed || (CloseKeyframe is { } close && close[n]));

    /// <summary>
    ///     The plan's identity: a URL-safe 22-character hash of the algorithm version, mode, timeline offset, duration
    ///     and every boundary, keyframe and chunk-start flag. Equal plans hash equally; any change that moves bytes of a
    ///     segment (a boundary, a keyframe a run lands on, the mode) changes it.
    /// </summary>
    /// <remarks> Computed on every access (records copy fields on <c>with</c>, so nothing is cached here); a session computes it once. </remarks>
    public string Hash => ComputeHash();

    private string ComputeHash()
    {
        var text = new StringBuilder(64 + Count * 40);
        text.Append("snacks-plan/").Append(AlgorithmVersion.ToString(CultureInfo.InvariantCulture))
            .Append('|').Append(Mode.ToString())
            .Append("|offset=").Append(PlaybackTimeline.MediaTimeOffsetSeconds.ToString("R", CultureInfo.InvariantCulture))
            .Append("|duration=").Append(Duration.ToString("R", CultureInfo.InvariantCulture))
            .Append("|ogop=").Append(OpenGopAdjusted ? '1' : '0');
        if (Origin != 0) text.Append("|origin=").Append(Origin.ToString("R", CultureInfo.InvariantCulture));
        if (SeekBySearch) text.Append("|search=1");
        for (var n = 0; n < Count; n++)
        {
            text.Append('|').Append(Boundaries[n].ToString("R", CultureInfo.InvariantCulture))
                .Append(':').Append(KeyframeAt[n].ToString("R", CultureInfo.InvariantCulture))
                .Append(':').Append(ChunkStart[n] ? '1' : '0')
                .Append(':').Append(CopyIndex[n].ToString(CultureInfo.InvariantCulture));
            if (CloseKeyframe is { } close && close[n]) text.Append(":a");
        }
        return UrlHash(text.ToString());
    }

    /// <summary> SHA-256 of <paramref name="text"/>, first 16 bytes, base64url without padding (22 characters, 128 bits). </summary>
    /// <param name="text"> Canonical text. </param>
    public static string UrlHash(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        Span<byte> digest = stackalloc byte[32];
        SHA256.HashData(Encoding.UTF8.GetBytes(text), digest);
        return Convert.ToBase64String(digest[..16]).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }
}
