using System.Globalization;
using System.Text.RegularExpressions;

namespace Snacks.Services.Ocr;

/// <summary>
///     Reads ffmpeg's stats lines (<c>frame=… size=… time=… speed=…</c>) during a subtitle extraction and says when to
///     report that the read is still moving: when the read position has changed since the last report and that report
///     is at least <see cref="Interval"/> old.
/// </summary>
/// <remarks>
///     <para>
///         ffmpeg keeps printing stats twice a second even while its read is stuck, so a stats line alone is not a
///         sign of life; only a changed position is. A position that stops changing yields no reports, which leaves
///         the per-job watchdog free to abort a stuck read.
///     </para>
///     <para>
///         With a <see cref="ReadClock"/> the position is the clock's frame count (<c>frame=</c>) over its frame rate,
///         which moves whenever the read does. Without one it is <c>time=</c>, which for a subtitle-only output moves
///         only when a cue is written, so a sparse track reads as stuck between its cues.
///     </para>
/// </remarks>
internal sealed partial class FfmpegReadProgress
{
    /// <summary> The least time between two reports. </summary>
    public TimeSpan Interval { get; }

    private readonly double? _framesPerSecond;
    private DateTime _lastReportAt;
    private TimeSpan _lastReported = TimeSpan.Zero;

    /// <param name="interval">        The least time between two reports. </param>
    /// <param name="start">           When the extraction started; the first report comes no sooner than one interval after it. </param>
    /// <param name="framesPerSecond"> The <see cref="ReadClock"/>'s frame rate when one is copied beside the subtitle
    ///                                output, so positions come from <c>frame=</c>; <see langword="null"/> to read <c>time=</c>. </param>
    public FfmpegReadProgress(TimeSpan interval, DateTime start, double? framesPerSecond = null)
    {
        Interval         = interval;
        _lastReportAt    = start;
        _framesPerSecond = framesPerSecond is > 0 ? framesPerSecond : null;
    }

    /// <summary>
    ///     Takes one line of ffmpeg's stderr. Returns the position to report, or <see langword="null"/> when the line
    ///     has no position, the position has not changed since the last report, or the last report is too recent.
    /// </summary>
    /// <param name="line"> One stderr line (ffmpeg ends stats lines with <c>\r</c>). </param>
    /// <param name="now">  The current time. </param>
    public TimeSpan? Observe(string line, DateTime now)
    {
        if (!TryParsePosition(line, out var position)) return null;
        if (position == _lastReported || now - _lastReportAt < Interval) return null;

        _lastReported = position;
        _lastReportAt = now;
        return position;
    }

    /// <summary> The read position on <paramref name="line"/>: frames over the clock's rate when there is a clock, else <c>time=</c>. </summary>
    private bool TryParsePosition(string line, out TimeSpan position)
    {
        if (_framesPerSecond is not { } fps) return TryParseTime(line, out position);

        position = TimeSpan.Zero;
        if (!TryParseFrame(line, out var frames)) return false;
        position = TimeSpan.FromSeconds(frames / fps);
        return true;
    }

    /// <summary> Reads <c>time=[-]H:MM:SS.ff</c> from a stats line; <c>time=N/A</c> and other lines have none. </summary>
    internal static bool TryParseTime(string line, out TimeSpan position)
    {
        position = TimeSpan.Zero;
        var match = TimeField().Match(line);
        if (!match.Success) return false;

        var hours   = long.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture);
        var minutes = long.Parse(match.Groups[3].Value, CultureInfo.InvariantCulture);
        var seconds = double.Parse(match.Groups[4].Value, CultureInfo.InvariantCulture);
        position = TimeSpan.FromSeconds(hours * 3600 + minutes * 60 + seconds);
        if (match.Groups[1].Success) position = position.Negate();
        return true;
    }

    /// <summary> Reads <c>frame=N</c>, the frames written to the first video output, from a stats line. </summary>
    internal static bool TryParseFrame(string line, out long frames)
    {
        frames = 0;
        var match = FrameField().Match(line);
        return match.Success && long.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out frames);
    }

    /// <summary> Whether <paramref name="line"/> is one of ffmpeg's periodic stats lines, which say nothing about why a run failed. </summary>
    internal static bool IsStatsLine(string line) => StatsLine().IsMatch(line);

    [GeneratedRegex(@"time=\s*(-)?(\d+):(\d{2}):(\d{2}(?:\.\d+)?)")]
    private static partial Regex TimeField();

    [GeneratedRegex(@"(?<![\w.])frame=\s*(\d+)")]
    private static partial Regex FrameField();

    [GeneratedRegex(@"(?<![\w.])time=\s*\S+\s+bitrate=")]
    private static partial Regex StatsLine();
}
