using System.Globalization;

namespace Snacks.MediaServer.Playback.Timeline;

/// <summary>
///     The playback timeline convention, in one place.
/// </summary>
/// <remarks>
///     <list type="bullet">
///         <item><b>Playback time <c>t</c> = source PTS as demuxed</b>: the container start_time is not subtracted.
///               Plan boundaries, EXTINF, WebVTT cues, chapters, markers, trickplay and progress positions are all in
///               <c>t</c>; the player treats <c>currentTime</c> as <c>t</c>.</item>
///         <item><b>Media time = <c>t</c> + <see cref="MediaTimeOffsetSeconds"/></b> in every track of every variant
///               and every run (<c>-copyts -output_ts_offset 10</c>, <c>-seek_timestamp 1</c> so <c>-ss</c> is absolute
///               PTS too). The offset keeps <c>tfdt</c> non-negative for B-frame/open-GOP DTS and AAC priming.</item>
///         <item><b>Segment-0 anchor</b>: the box splitter sets segment 0's <c>tfdt</c> to exactly the offset, so
///               hls.js derives <c>initPTS = 10</c> whichever fragment it loads first.</item>
///         <item><b>Playlist time = <c>t</c></b>: <c>boundaries[0] = 0</c>, <c>boundaries[i]</c> = keyframe PTS.</item>
///     </list>
/// </remarks>
public static class PlaybackTimeline
{
    /// <summary> The global offset added to every media timestamp (<c>-output_ts_offset 10</c>). </summary>
    public const double MediaTimeOffsetSeconds = 10.0;

    /// <summary>
    ///     With <c>-noaccurate_seek</c>, <c>-ss keyframe + 0.135</c> lands exactly on that keyframe for
    ///     MKV (the ffmpeg CLI subtracts a fixed 3/23 s when the input lacks seek-to-PTS and a stream has a video delay)
    ///     and for MP4 (no subtraction).
    /// </summary>
    public const double KeyframeSeekMargin = 0.135;

    /// <summary>
    ///     Subtracted from every <c>-force_key_frames</c> time so a millisecond-rounded boundary never lands
    ///     one frame late.
    /// </summary>
    public const double ForcedKeyframeLead = 0.0005;

    /// <summary>
    ///     A transcode chunk reads this far past its end (input <c>-t</c>) so open-GOP leading frames
    ///     (presented before the next boundary, decoded after it) are encoded into the chunk's last segment.
    /// </summary>
    public const double ChunkReadPastEnd = 0.5;

    /// <summary> Tolerance when assigning a GOP (keyframe PTS) or audio frame (midpoint) to a plan segment. </summary>
    public const double BoundaryTolerance = 0.0005;

    /// <summary> Fixed video track timescale of every variant (<c>-video_track_timescale 90000</c>). </summary>
    public const int VideoTimescale = 90_000;

    /// <summary> Sample rate of transcoded AAC renditions (<c>aresample=48000</c>). </summary>
    public const int AudioSampleRate = 48_000;

    /// <summary> AAC frame length in samples; audio frames are snapped to this grid. </summary>
    public const int AacFrameSamples = 1024;

    /// <summary> AAC warm-up frames before the first boundary of a transcoded audio run. </summary>
    public const int AacWarmupFrames = 2;

    /// <summary>
    ///     The longest container start (seconds) for which a file Chromium plays directly keeps <c>t</c> = source PTS.
    ///     Beyond it — and for containers Chromium never plays directly — playback time starts at the file.
    /// </summary>
    public const double MaxSourceTimeLead = 10;

    /// <summary>
    ///     Source PTS of playback time 0 for a file: 0 for an
    ///     MP4/MOV/Matroska/WebM file that starts within <see cref="MaxSourceTimeLead"/> (t = source PTS, as Chromium's
    ///     Direct Play shows it); otherwise the container start rounded down to the AAC frame grid (1024/48000 s), so
    ///     <c>t = source PTS − origin</c> starts at 0 for an MPEG-TS DVR recording whose clock starts at 15 h, the AAC grid
    ///     and the 90 kHz video timescale stay exact (origin × 48000 and origin × 90000 are whole numbers), and the
    ///     segment-0 anchor never spans hours.
    /// </summary>
    /// <param name="container"> Probed container short name. </param>
    /// <param name="startTime"> Probed container start time in seconds. </param>
    public static double Origin(string? container, double? startTime)
    {
        var start = startTime is { } s && double.IsFinite(s) && s > 0 ? s : 0;
        if (start == 0) return 0;
        if (start <= MaxSourceTimeLead && KeepsSourceTime(container)) return 0;
        return Math.Floor(start * AudioSampleRate / AacFrameSamples) * AacFrameSamples / AudioSampleRate;
    }

    /// <summary>
    ///     The longest lead (playback time before the first frame) left as a hole for hls.js to jump: hls.js 1.7 jumps a
    ///     start gap of at most 2 s, so beyond this the audio is padded from t = 0 (with the video's anchor filler there is
    ///     then no hole at all) — otherwise a seek back into the lead would stall (measured in Electron).
    /// </summary>
    public const double MaxJumpableLead = 1.5;

    /// <summary> Containers Chromium plays with <c>&lt;video src&gt;</c>, whose Direct Play timeline is source PTS. </summary>
    private static bool KeepsSourceTime(string? container) => (container ?? "").ToLowerInvariant() is "mp4" or "m4v" or "mov" or "matroska" or "webm";

    /// <summary>
    ///     How far before a keyframe a seek into a timestamp-searched container (<see cref="SeeksBySearch"/>) aims so that
    ///     it lands before that keyframe's packet: more than the 3/23 s the ffmpeg CLI already subtracts plus any B-frame
    ///     reorder delay.
    /// </summary>
    public const double SearchSeekMargin = 0.5;

    /// <summary>
    ///     Whether ffmpeg seeks inside <paramref name="container"/> by searching timestamps (MPEG-TS, MPEG-PS, …) instead
    ///     of through an index of keyframes (MP4/MOV sample tables, Matroska Cues). Such a seek lands on the last packet
    ///     before its target — any packet, after the ffmpeg CLI moved the target 3/23 s earlier for streams with a video
    ///     delay — so <c>-noaccurate_seek -ss keyframe + 0.135</c> lands just past the keyframe and decoding
    ///     starts at the next one, seconds late. Unknown containers count as searched.
    /// </summary>
    /// <param name="container"> Probed container short name (<c>LibraryFile.Container</c>). </param>
    public static bool SeeksBySearch(string? container)
        => (container ?? "").ToLowerInvariant() is not ("mp4" or "m4v" or "m4a" or "mov" or "3gp" or "matroska" or "webm");

    /// <summary> <paramref name="seconds"/> (a multiple of the AAC frame) in 48 kHz samples. </summary>
    /// <param name="seconds"> An origin. </param>
    public static long ToAudioSamples(double seconds) => RoundHalfUp(seconds * AudioSampleRate);

    /// <summary>
    ///     A seconds value as ffmpeg argument text with six decimals (<c>-ss</c>, <c>-t</c>), always with the invariant
    ///     culture.
    /// </summary>
    /// <param name="seconds"> The value. </param>
    public static string Seconds(double seconds) => seconds.ToString("0.000000", CultureInfo.InvariantCulture);

    /// <summary> A <c>-force_key_frames</c> time with four decimals. </summary>
    /// <param name="seconds"> The value. </param>
    public static string KeyframeTime(double seconds) => seconds.ToString("0.0000", CultureInfo.InvariantCulture);

    /// <summary> Converts media-time ticks of a track with <paramref name="timescale"/> to playback seconds (<c>t</c>). </summary>
    /// <param name="ticks"> Media timestamp. </param>
    /// <param name="timescale"> Track timescale. </param>
    public static double ToPlaybackSeconds(long ticks, int timescale) => (double)ticks / timescale - MediaTimeOffsetSeconds;

    /// <summary> Converts playback seconds (<c>t</c>) to media-time ticks of a track with <paramref name="timescale"/>. </summary>
    /// <param name="seconds"> Playback time. </param>
    /// <param name="timescale"> Track timescale. </param>
    public static long ToMediaTicks(double seconds, int timescale) => RoundHalfUp((seconds + MediaTimeOffsetSeconds) * timescale);

    /// <summary>
    ///     Rounds half up (towards +∞), exactly like JavaScript's <c>Math.round</c>; .NET's default banker's rounding would
    ///     move ties and so change the validated timestamps.
    /// </summary>
    /// <param name="value"> The value. </param>
    public static long RoundHalfUp(double value) => (long)Math.Floor(value + 0.5);
}
