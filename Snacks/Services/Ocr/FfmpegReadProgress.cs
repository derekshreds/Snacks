using System.Globalization;
using System.Text.RegularExpressions;

namespace Snacks.Services.Ocr;

/// <summary>
///     Reads ffmpeg's stats lines (<c>size=… time=… speed=…</c>) during a subtitle extraction and says when to
///     report that the read is still moving: when the <c>time=</c> position has changed since the last report and
///     that report is at least <see cref="Interval"/> old.
/// </summary>
/// <remarks>
///     ffmpeg keeps printing stats twice a second even while its read is stuck, so a stats line alone is not a
///     sign of life; only a changed position is. A position that stops changing yields no reports, which leaves
///     the per-job watchdog free to abort a stuck read.
/// </remarks>
internal sealed partial class FfmpegReadProgress
{
    /// <summary> The least time between two reports. </summary>
    public TimeSpan Interval { get; }

    private DateTime _lastReportAt;
    private TimeSpan _lastReported = TimeSpan.Zero;

    /// <param name="interval"> The least time between two reports. </param>
    /// <param name="start">    When the extraction started; the first report comes no sooner than one interval after it. </param>
    public FfmpegReadProgress(TimeSpan interval, DateTime start)
    {
        Interval      = interval;
        _lastReportAt = start;
    }

    /// <summary>
    ///     Takes one line of ffmpeg's stderr. Returns the position to report, or <see langword="null"/> when the line
    ///     has no position, the position has not changed since the last report, or the last report is too recent.
    /// </summary>
    /// <param name="line"> One stderr line (ffmpeg ends stats lines with <c>\r</c>). </param>
    /// <param name="now">  The current time. </param>
    public TimeSpan? Observe(string line, DateTime now)
    {
        if (!TryParseTime(line, out var position)) return null;
        if (position == _lastReported || now - _lastReportAt < Interval) return null;

        _lastReported = position;
        _lastReportAt = now;
        return position;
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

    [GeneratedRegex(@"time=\s*(-)?(\d+):(\d{2}):(\d{2}(?:\.\d+)?)")]
    private static partial Regex TimeField();
}
