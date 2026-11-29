using Snacks.MediaServer.Playback.Keyframes;
using Snacks.MediaServer.Playback.Timeline;

namespace Snacks.MediaServer.Playback.Planning;

/// <summary> Planner targets (target 5 s, min 4, max 6; ≤ 4 s sub-segments). </summary>
public sealed record SegmentPlannerOptions
{
    /// <summary> Preferred segment length. </summary>
    public double Target { get; init; } = 5;

    /// <summary> Shortest regular segment. </summary>
    public double Min { get; init; } = 4;

    /// <summary> Longest regular segment (a long GOP forces longer ones). </summary>
    public double Max { get; init; } = 6;

    /// <summary> Shortest segment accepted when no keyframe falls in [min, max]. </summary>
    public double Floor { get; init; } = 1.5;

    /// <summary> A final segment shorter than this is merged into the previous one. </summary>
    public double MinTail { get; init; } = 1.0;

    /// <summary> Longest sub-segment of a two-level plan. </summary>
    public double MaxSubSegment { get; init; } = 4;

    /// <summary> Segment length of the fixed (no index) plan. </summary>
    public double FixedSegment { get; init; } = 4;

    /// <summary>
    ///     A boundary keyframe followed by another one within this many seconds is marked
    ///     <see cref="SegmentPlan.CloseKeyframe"/>: a <c>-noaccurate_seek -ss keyframe + 0.135</c> could land on the second
    ///     one, so a transcode chunk starting there seeks accurately. Such keyframes stay candidates (excluding them would
    ///     collapse all-intra streams into one segment).
    /// </summary>
    public double CloseKeyframeGap { get; init; } = 0.15;
}

/// <summary>
///     Builds segment plans from keyframe indexes. Pure.
/// </summary>
public static class SegmentPlanner
{
    /// <summary>
    ///     The longest timeline a session is planned over — 100,000 segments of the fixed
    ///     plan's 4 s (about 4.6 days). A longer one is a duration nothing could check (no video or audio stream end in the probe
    ///     and no keyframe index to bound it): a muxer's wrong Segment Duration can give a 60 s film a million segments, 31 MB
    ///     playlists and up to 0.8 GB per session. Such a timeline is refused (<see cref="TooLong"/>), never allocated.
    /// </summary>
    public const double MaxPlanSeconds = 100_000 * 4.0;

    /// <summary> Whether a timeline ending at source time <paramref name="duration"/> is longer than <see cref="MaxPlanSeconds"/>. </summary>
    /// <param name="duration"> Source time of the file's end (<c>PlaybackSource.TimelineEnd</c>). </param>
    /// <param name="origin"> Source PTS of playback time 0. </param>
    public static bool TooLong(double duration, double origin = 0) => !(duration - origin <= MaxPlanSeconds);

    /// <summary>
    ///     The plan for one session: <paramref name="mode"/> on <paramref name="index"/>, or the fixed plan when there is
    ///     no usable index. Inputs are source times; the plan is on the playback timeline <c>t = source PTS − origin</c>.
    /// </summary>
    /// <param name="index"> The keyframe index (source PTS), or <see langword="null"/>. </param>
    /// <param name="duration"> Source time of the file's end (<c>PlaybackSource.TimelineEnd</c>). </param>
    /// <param name="mode"> <see cref="SegmentPlanMode.Copy"/> (Direct Stream) or <see cref="SegmentPlanMode.TwoLevel"/> (transcode-only). </param>
    /// <param name="frameRate"> Source frame rate (frame-snapping of sub-segments and fixed boundaries); null/0 = unknown. </param>
    /// <param name="startTime"> Source time of the first frame when there is no index (fixed plans); null = 0. </param>
    /// <param name="options"> Targets. </param>
    /// <param name="origin"> Source PTS of playback time 0 (<see cref="PlaybackTimeline.Origin"/>). </param>
    /// <param name="seekBySearch">
    ///     Whether ffmpeg seeks the container by searching timestamps (<see cref="PlaybackTimeline.SeeksBySearch"/>):
    ///     every later transcode chunk then starts with a margin-early seek and a trim (<see cref="SegmentPlan.SeekBySearch"/>).
    /// </param>
    public static SegmentPlan Plan(KeyframeIndex? index, double duration, SegmentPlanMode mode, double? frameRate = null, double? startTime = null,
                                   SegmentPlannerOptions? options = null, double origin = 0, bool seekBySearch = false)
    {
        options ??= new SegmentPlannerOptions();
        if (!double.IsFinite(origin) || origin < 0) throw new ArgumentOutOfRangeException(nameof(origin));
        duration -= origin;
        if (!(duration > 0) || !double.IsFinite(duration)) throw new ArgumentOutOfRangeException(nameof(duration), "The duration must be positive.");
        if (duration > MaxPlanSeconds) throw new ArgumentOutOfRangeException(nameof(duration), "The duration is longer than any plan (SegmentPlanner.MaxPlanSeconds).");
        if (origin != 0 && index != null)
            index = index with { Keyframes = index.Keyframes.Select(k => KeyframeIndex.RoundMicroseconds(k - origin)).ToArray() };
        SegmentPlan plan;
        var usable = index != null && index.IsWellFormed() && index.Keyframes.Any(k => k < duration);
        if (!usable || mode == SegmentPlanMode.Fixed)
        {
            plan = Fixed(duration, frameRate, (startTime ?? 0) - origin, options);
            // Long GOPs: an accurate chunk start decodes from the keyframe at or before its boundary.
            if (usable) plan = plan with { SeekFrom = SeekPoints(plan.Boundaries, index!.Keyframes) };
        }
        else
        {
            var copy = Copy(index!, duration, options);
            plan = mode switch
            {
                SegmentPlanMode.Copy     => AdjustOpenGop(copy, index!),
                SegmentPlanMode.TwoLevel => TwoLevel(copy, frameRate, options),
                _                        => throw new ArgumentOutOfRangeException(nameof(mode)),
            };
        }
        if (origin != 0) plan = plan with { Origin = origin };
        if (frameRate is > 1 and < 1000) plan = plan with { FrameRate = frameRate };
        return seekBySearch ? plan with { SeekBySearch = true } : plan;
    }

    /// <summary> Per boundary, the keyframe at or before it (playback time; 0 before the first keyframe). </summary>
    private static double[] SeekPoints(double[] boundaries, double[] keyframes)
        => boundaries.Select(b =>
        {
            var at = Array.BinarySearch(keyframes, b + 1e-6);
            at = at >= 0 ? at : ~at - 1;
            return at >= 0 ? keyframes[at] : 0;
        }).ToArray();

    /// <summary>
    ///     <paramref name="plan"/> — a fixed plan made before its file had a keyframe index — with the seek
    ///     points <paramref name="index"/> gives it, exactly as <see cref="Plan"/> would have made them (the same boundaries: the hash, key
    ///     and segments do not change, <see cref="SegmentPlan.SeekFrom"/> is not in the hash). The plan itself when it is not a fixed plan
    ///     without seek points, or when the index is not usable.
    /// </summary>
    /// <param name="plan"> A plan. </param>
    /// <param name="index"> The file's keyframe index (source PTS). </param>
    public static SegmentPlan WithIndex(SegmentPlan plan, KeyframeIndex index)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(index);
        if (plan.Mode != SegmentPlanMode.Fixed || plan.SeekFrom != null || !index.IsWellFormed()) return plan;
        var keyframes = plan.Origin != 0 ? index.Keyframes.Select(k => KeyframeIndex.RoundMicroseconds(k - plan.Origin)).ToArray() : index.Keyframes;
        if (!keyframes.Any(k => k < plan.Duration)) return plan;
        return plan with { SeekFrom = SeekPoints(plan.Boundaries, keyframes) };
    }

    /// <summary> The longest segment of <paramref name="plan"/> in seconds. </summary>
    /// <param name="plan"> A plan. </param>
    public static double LongestSegment(SegmentPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        var longest = 0.0;
        for (var n = 0; n < plan.Count; n++) longest = Math.Max(longest, plan.DurationOf(n));
        return longest;
    }

    /******************************************************************
     *  (a) Copy plan — greedy
     ******************************************************************/

    /// <summary>
    ///     Greedy over sorted keyframe PTS: the next boundary is the keyframe in [last + min, last + max] closest to the
    ///     target; with none there, whichever of "the last keyframe in [last + floor, last + min)" and "the first keyframe
    ///     after last + max" deviates less from the target as a ratio (2.6 s beats 13 s). No final segment shorter than
    ///     <see cref="SegmentPlannerOptions.MinTail"/>. <c>Boundaries[0] = 0</c>, <c>KeyframeAt[0]</c> = the first keyframe.
    /// </summary>
    /// <param name="index"> The keyframe index. </param>
    /// <param name="duration"> File duration. </param>
    /// <param name="options"> Targets. </param>
    public static SegmentPlan Copy(KeyframeIndex index, double duration, SegmentPlannerOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(index);
        options ??= new SegmentPlannerOptions();
        var kf = index.Keyframes.Where(k => k < duration).ToArray();
        if (kf.Length == 0) throw new ArgumentException("No keyframe inside the duration.", nameof(index));

        // Every keyframe is a boundary candidate (an all-intra stream still gets ~5 s segments); a boundary whose next
        // keyframe follows within the seek margin is marked so its transcode chunks seek accurately (below).
        var starts = new List<double> { kf[0] };
        var picked = new List<int> { 0 };
        var at = 0;
        while (true)
        {
            var last = starts[^1];
            int best = -1, lo = -1, hi = -1;
            for (var j = at + 1; j < kf.Length; j++)
            {
                var d = kf[j] - last;
                if (d < options.Min) { if (d >= options.Floor) lo = j; continue; }
                if (d > options.Max) { hi = j; break; }
                if (best < 0 || Math.Abs(d - options.Target) < Math.Abs(kf[best] - last - options.Target)) best = j;
            }
            if (best < 0)
                best = lo >= 0 && (hi < 0 || options.Target / (kf[lo] - last) < (kf[hi] - last) / options.Target) ? lo : hi;
            if (best < 0) break;
            if (duration - kf[best] < options.MinTail) break;
            starts.Add(kf[best]);
            picked.Add(best);
            at = best;
        }

        var count = starts.Count;
        var boundaries = new double[count];
        for (var n = 0; n < count; n++) boundaries[n] = n == 0 ? 0 : starts[n];
        var close = new bool[count];
        for (var n = 1; n < count; n++)
            close[n] = picked[n] + 1 < kf.Length && kf[picked[n] + 1] - kf[picked[n]] <= options.CloseKeyframeGap;
        return new SegmentPlan
        {
            Mode          = SegmentPlanMode.Copy,
            Duration      = duration,
            Boundaries    = boundaries,
            KeyframeAt    = starts.ToArray(),
            ChunkStart    = Enumerable.Repeat(true, count).ToArray(),
            CopyIndex     = Enumerable.Range(0, count).ToArray(),
            CloseKeyframe = close.Any(c => c) ? close : null,
        };
    }

    /// <summary>
    ///     Open-GOP adjustment: when the index knows each boundary keyframe's lead (CRA + RASL leading frames
    ///     presented before it), <c>Boundaries[n] := KeyframeAt[n] − lead</c> for n ≥ 1, so copy segments and transcoded
    ///     segments cover identical intervals; transcode chunks then force their IDR at the adjusted boundary with an
    ///     accurate seek. Without leads the plan stays on the CRAs (non-fatal 125 ms hole on copy↔transcode switches).
    /// </summary>
    /// <param name="plan"> A copy plan. </param>
    /// <param name="index"> Its keyframe index. </param>
    public static SegmentPlan AdjustOpenGop(SegmentPlan plan, KeyframeIndex index)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(index);
        if (index.OpenGop != true) return plan;
        if (!index.HasLeads) return plan with { OpenGopUnadjusted = true };
        var boundaries = (double[])plan.Boundaries.Clone();
        var adjusted = false;
        for (var n = 1; n < plan.Count; n++)
        {
            var at = Array.BinarySearch(index.Keyframes, plan.KeyframeAt[n]);
            if (at < 0) continue;
            var lead = index.Leads![at];
            if (lead <= 0) continue;
            var moved = KeyframeIndex.RoundMicroseconds(plan.KeyframeAt[n] - lead);
            if (moved <= boundaries[n - 1]) continue;
            boundaries[n] = moved;
            adjusted = true;
        }
        return adjusted ? plan with { Boundaries = boundaries, OpenGopAdjusted = true } : plan;
    }

    /******************************************************************
     *  (b) Two-level plan
     ******************************************************************/

    /// <summary>
    ///     Subdivides every copy segment into ⌈length / maxSub⌉ equal, frame-snapped pieces. Chunks may only start at
    ///     the first piece of a copy segment (a source keyframe, no decode preroll); copy boundaries stay a subset of the
    ///     sub-boundaries.
    /// </summary>
    /// <param name="copy"> An unadjusted copy plan. </param>
    /// <param name="frameRate"> Source frame rate (snapping grid); null/0 = 24000/1001. </param>
    /// <param name="options"> Targets. </param>
    public static SegmentPlan TwoLevel(SegmentPlan copy, double? frameRate, SegmentPlannerOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(copy);
        options ??= new SegmentPlannerOptions();
        var frame = FrameDuration(frameRate);
        var t0 = copy.KeyframeAt[0];
        double Snap(double t) => Ms(t0 + Math.Floor((t - t0) / frame + 0.5) * frame);

        var boundaries = new List<double>();
        var keyframes  = new List<double>();
        var chunk      = new List<bool>();
        var parent     = new List<int>();
        var close      = new List<bool>();
        for (var i = 0; i < copy.Count; i++)
        {
            var s = i == 0 ? copy.KeyframeAt[0] : copy.Boundaries[i];
            var e = i + 1 < copy.Count ? copy.Boundaries[i + 1] : copy.Duration;
            var parts = Math.Max(1, (int)Math.Ceiling((e - s) / options.MaxSubSegment - 1e-9));
            for (var j = 0; j < parts; j++)
            {
                var b = j == 0 ? copy.Boundaries[i] : Snap(s + (e - s) * j / parts);
                if (j > 0 && b <= boundaries[^1]) continue;          // a very short copy segment on a coarse grid
                boundaries.Add(b);
                keyframes.Add(j == 0 ? copy.KeyframeAt[i] : b);
                chunk.Add(j == 0);
                parent.Add(i);
                close.Add(j == 0 && copy.CloseKeyframe is { } c && c[i]);
            }
        }
        return new SegmentPlan
        {
            Mode       = SegmentPlanMode.TwoLevel,
            Duration   = copy.Duration,
            Boundaries = boundaries.ToArray(),
            KeyframeAt = keyframes.ToArray(),
            ChunkStart = chunk.ToArray(),
            CopyIndex  = parent.ToArray(),
            CloseKeyframe = close.Contains(true) ? close.ToArray() : null,
        };
    }

    /******************************************************************
     *  No index — fixed boundaries
     ******************************************************************/

    /// <summary>
    ///     Fixed ~4 s boundaries counted from the first frame (frame-snapped from <paramref name="startTime"/> when the
    ///     frame rate is known), transcode only; every boundary may start a chunk (accurate seek). Segment 0 is
    ///     <c>[0, start + 4)</c>, so a file whose first frame is late never has empty leading segments. No final segment
    ///     shorter than the minimum tail.
    /// </summary>
    /// <param name="duration"> File duration. </param>
    /// <param name="frameRate"> Source frame rate; null/0 = no snapping. </param>
    /// <param name="startTime"> Playback time of the first frame. </param>
    /// <param name="options"> Targets. </param>
    public static SegmentPlan Fixed(double duration, double? frameRate, double startTime, SegmentPlannerOptions? options = null)
    {
        options ??= new SegmentPlannerOptions();
        var frame = frameRate is > 0 and < 1000 ? 1 / frameRate.Value : 0;
        var boundaries = new List<double> { 0 };
        var first = double.IsFinite(startTime) ? Math.Max(0, startTime) : 0;
        for (var t = first + options.FixedSegment; duration - t >= options.MinTail; t += options.FixedSegment)
        {
            var b = frame > 0 ? Ms(startTime + Math.Ceiling((t - startTime) / frame - 1e-6) * frame) : t;
            if (b <= boundaries[^1] || duration - b < options.MinTail) continue;
            boundaries.Add(b);
        }
        var keyframes = boundaries.ToArray();
        keyframes[0] = first;
        return new SegmentPlan
        {
            Mode       = SegmentPlanMode.Fixed,
            Duration   = duration,
            Boundaries = boundaries.ToArray(),
            KeyframeAt = keyframes,
            ChunkStart = Enumerable.Repeat(true, boundaries.Count).ToArray(),
            CopyIndex  = Enumerable.Range(0, boundaries.Count).ToArray(),
        };
    }

    private static double FrameDuration(double? frameRate) => frameRate is > 1 and < 1000 ? 1 / frameRate.Value : 1001.0 / 24000;

    private static double Ms(double t) => Math.Floor(t * 1000 + 0.5) / 1000;
}
