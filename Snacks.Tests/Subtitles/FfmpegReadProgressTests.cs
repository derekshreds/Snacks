using FluentAssertions;
using Snacks.Services.Ocr;
using Xunit;

namespace Snacks.Tests.Subtitles;

/// <summary>
///     The "still extracting" reports of an OCR subtitle extraction, read from ffmpeg's stats lines: a report
///     only when the position has moved and the last report is an interval old, so a stuck read (stats still
///     printing, position frozen) goes quiet and the per-job watchdog can abort it.
/// </summary>
public sealed class FfmpegReadProgressTests
{
    private static readonly DateTime Start    = new(2026, 12, 7, 18, 0, 0, DateTimeKind.Utc);
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(1);

    private static string Stats(string time) =>
        $"size=       6KiB time={time} bitrate=   9.1kbits/s speed=1.42x elapsed=0:00:03.52    ";

    [Fact]
    public void Moved_position_is_reported_once_the_interval_has_passed()
    {
        var progress = new FfmpegReadProgress(Interval, Start);

        progress.Observe(Stats("00:05:00.00"), Start.AddSeconds(30)).Should().BeNull("the interval has not passed yet");
        progress.Observe(Stats("00:09:00.00"), Start.AddSeconds(61)).Should().Be(TimeSpan.FromMinutes(9));
        progress.Observe(Stats("00:12:00.00"), Start.AddSeconds(90)).Should().BeNull("the last report is only 29 s old");
        progress.Observe(Stats("00:16:30.50"), Start.AddSeconds(122)).Should().Be(TimeSpan.FromSeconds(16 * 60 + 30.5));
    }

    [Fact]
    public void Frozen_position_reports_nothing_while_stats_keep_printing()
    {
        var progress = new FfmpegReadProgress(Interval, Start);
        progress.Observe(Stats("00:40:00.00"), Start.AddMinutes(1)).Should().NotBeNull();

        for (var minute = 2; minute <= 20; minute++)
            progress.Observe(Stats("00:40:00.00"), Start.AddMinutes(minute)).Should().BeNull();
    }

    [Fact]
    public void Nothing_is_reported_before_the_position_first_moves()
    {
        var progress = new FfmpegReadProgress(Interval, Start);

        progress.Observe(Stats("00:00:00.00"), Start.AddMinutes(5)).Should().BeNull();
        progress.Observe(Stats("N/A"),         Start.AddMinutes(6)).Should().BeNull();
    }

    [Fact]
    public void Any_change_counts_as_movement_even_backwards()
    {
        var progress = new FfmpegReadProgress(Interval, Start);
        progress.Observe(Stats("00:30:00.00"), Start.AddMinutes(1)).Should().Be(TimeSpan.FromMinutes(30));

        progress.Observe(Stats("00:00:02.00"), Start.AddMinutes(2)).Should().Be(TimeSpan.FromSeconds(2),
            "a timestamp reset must not silence a read that is still going");
    }

    [Theory]
    [InlineData("size=       0KiB time=00:00:00.00 bitrate=N/A speed=   0x", 0.0)]
    [InlineData("size=   10240KiB time=01:59:59.96 bitrate=  11.6kbits/s speed=7.1x", 7199.96)]
    [InlineData("size=       0KiB time=-00:00:00.04 bitrate=N/A speed=N/A", -0.04)]
    [InlineData("size=  100KiB time=26:00:00.00 bitrate=1kbits/s", 93600.0)]
    public void Reads_the_time_field_of_a_stats_line(string line, double seconds)
    {
        FfmpegReadProgress.TryParseTime(line, out var position).Should().BeTrue();
        position.TotalSeconds.Should().BeApproximately(seconds, 0.001);
    }

    [Theory]
    [InlineData("size=N/A time=N/A bitrate=N/A speed=N/A")]
    [InlineData("Input #0, matroska,webm, from 'movie.mkv':")]
    [InlineData("  Duration: 01:58:12.04, start: 0.000000, bitrate: 31650 kb/s")]
    public void Lines_without_a_position_have_none(string line)
    {
        FfmpegReadProgress.TryParseTime(line, out _).Should().BeFalse();
    }
}
