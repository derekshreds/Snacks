using FluentAssertions;
using Snacks.Models;
using Snacks.Services.Ocr;
using Xunit;
using Stream = Snacks.Models.Stream;

namespace Snacks.Tests.Subtitles;

/// <summary>
///     The "still extracting" reports of a subtitle extraction (text sidecar or OCR), read from ffmpeg's stats
///     lines: a report only when the read position has moved and the last report is an interval old, so a stuck
///     read (stats still printing, position frozen) goes quiet and the per-job watchdog can abort it. With a
///     <see cref="ReadClock"/> the position is the copied video's frame count, which moves with the read even
///     while a sparse subtitle track's <c>time=</c> waits for its next cue.
/// </summary>
public sealed class FfmpegReadProgressTests
{
    private static readonly DateTime Start    = new(2026, 12, 7, 18, 0, 0, DateTimeKind.Utc);
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(1);

    private static string Stats(string time) =>
        $"size=       6KiB time={time} bitrate=   9.1kbits/s speed=1.42x elapsed=0:00:03.52    ";

    /// <summary> A stats line of a subtitle extraction with a <see cref="ReadClock"/> beside it, as jellyfin-ffmpeg 7.1 prints it. </summary>
    private static string ClockStats(long frame, string time) =>
        $"frame={frame,5} fps=136 q=-1.0 size=       1KiB time={time} bitrate=   0.1kbits/s speed=6.51x    ";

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

    [Fact]
    public void With_a_clock_the_frame_count_moves_the_position_while_a_sparse_track_waits_for_its_next_cue()
    {
        var progress = new FfmpegReadProgress(Interval, Start, framesPerSecond: 24);

        progress.Observe(ClockStats(1_440, "00:00:07.00"), Start.AddMinutes(1)).Should().Be(TimeSpan.FromMinutes(1));
        progress.Observe(ClockStats(2_880, "00:00:07.00"), Start.AddMinutes(2)).Should().Be(TimeSpan.FromMinutes(2),
            "the read went on although no cue was written");
        progress.Observe(ClockStats(4_320, "00:00:07.00"), Start.AddMinutes(3)).Should().Be(TimeSpan.FromMinutes(3));
    }

    [Fact]
    public void With_a_clock_a_stuck_read_reports_nothing()
    {
        var progress = new FfmpegReadProgress(Interval, Start, framesPerSecond: 24000.0 / 1001);
        progress.Observe(ClockStats(1_250, "00:00:07.00"), Start.AddMinutes(1)).Should().NotBeNull();

        for (var minute = 2; minute <= 20; minute++)
            progress.Observe(ClockStats(1_250, "00:00:07.00"), Start.AddMinutes(minute)).Should().BeNull();
    }

    [Fact]
    public void With_a_clock_nothing_is_reported_before_the_first_frame_is_read()
    {
        var progress = new FfmpegReadProgress(Interval, Start, framesPerSecond: 24);

        progress.Observe(ClockStats(0, "N/A"), Start.AddMinutes(5)).Should().BeNull();
        progress.Observe(Stats("00:01:00.00"), Start.AddMinutes(6)).Should().BeNull("a line without frame= has no position");
    }

    [Theory]
    [InlineData("frame=    0 fps=0.0 q=-1.0 size=       0KiB time=N/A bitrate=N/A speed=N/A", 0L)]
    [InlineData("frame= 2880 fps=136 q=-1.0 size=       1KiB time=00:01:32.00 bitrate=   0.1kbits/s speed=4.33x", 2880L)]
    [InlineData("frame=123456 fps= 95 q=-1.0 Lsize=N/A time=01:25:47.11 bitrate=N/A speed=3.9x", 123456L)]
    public void Reads_the_frame_field_of_a_stats_line(string line, long frames)
    {
        FfmpegReadProgress.TryParseFrame(line, out var parsed).Should().BeTrue();
        parsed.Should().Be(frames);
    }

    [Theory]
    [InlineData("size=       6KiB time=00:05:00.00 bitrate=   9.1kbits/s speed=1.42x", true)]
    [InlineData("frame= 2880 fps=136 q=-1.0 size=       1KiB time=00:01:32.00 bitrate=   0.1kbits/s speed=4.33x", true)]
    [InlineData("size=N/A time=N/A bitrate=N/A speed=N/A", true)]
    [InlineData("[matroska,webm @ 0x7f8] Read error at pos. 4294967296 (0x100000000)", false)]
    [InlineData("Error opening output file /out/Movie [snacks].eng.ass.", false)]
    [InlineData("  Duration: 01:58:12.04, start: 0.000000, bitrate: 31650 kb/s", false)]
    public void Stats_lines_are_told_from_the_lines_that_explain_a_failure(string line, bool isStats)
    {
        FfmpegReadProgress.IsStatsLine(line).Should().Be(isStats);
    }

    // =====================================================================
    //  ReadClock: the video stream copied beside the extraction to count the read by
    // =====================================================================

    private static Stream Video(int index, string? avg, string? r = null, bool coverArt = false) => new()
    {
        Index        = index,
        CodecType    = "video",
        CodecName    = coverArt ? "mjpeg" : "hevc",
        AvgFrameRate = avg,
        RFrameRate   = r,
        Disposition  = new Disposition { AttachedPic = coverArt ? 1 : 0 },
    };

    private static Stream Subtitle(int index) => new() { Index = index, CodecType = "subtitle", CodecName = "subrip" };

    private static ProbeResult Probe(string formatName, params Stream[] streams) =>
        new() { Format = new Format { FormatName = formatName }, Streams = streams };

    private static ProbeResult Mkv(params Stream[] streams) => Probe("matroska,webm", streams);

    [Fact]
    public void The_clock_is_the_first_video_stream_that_is_not_cover_art()
    {
        var clock = ReadClock.For(Mkv(Video(0, "90000/1", coverArt: true), Video(1, "24000/1001"), Subtitle(5)));

        clock.Should().NotBeNull();
        clock!.StreamIndex.Should().Be(1);
        clock.FramesPerSecond.Should().BeApproximately(23.976, 0.001);
        clock.OutputArguments.Should().Equal("-map", "0:1", "-c", "copy", "-f", "null", "-");
    }

    [Fact]
    public void The_clock_falls_back_to_the_real_frame_rate_when_the_average_is_unknown()
    {
        ReadClock.For(Mkv(Video(0, "0/0", r: "25/1"), Subtitle(2)))!.FramesPerSecond.Should().Be(25);
    }

    [Fact]
    public void There_is_no_clock_without_a_video_stream_with_a_usable_frame_rate()
    {
        ReadClock.For(null).Should().BeNull();
        ReadClock.For(Mkv(Subtitle(0))).Should().BeNull("there is no video to count");
        ReadClock.For(Mkv(Video(0, "1/1", coverArt: true), Subtitle(1))).Should().BeNull("cover art is one picture");
        ReadClock.For(Mkv(Video(0, "0/0", r: "0/0"), Subtitle(1))).Should().BeNull("the frame rate is unknown");
        ReadClock.For(Mkv(Video(0, "1000/1", r: "1000/1"), Subtitle(1))).Should().BeNull("a time base, not a frame rate");
    }

    [Theory]
    [InlineData("matroska,webm", true)]
    [InlineData("mpegts", true)]
    [InlineData("mpeg", true)]
    [InlineData("mov,mp4,m4a,3gp,3g2,mj2", false)]
    [InlineData("avi", false)]
    [InlineData(null, false)]
    public void Only_a_container_read_whole_for_one_subtitle_stream_gets_a_clock(string? formatName, bool hasClock)
    {
        // An MP4 demuxer reads one subtitle stream by its sample index and skips the video:
        // copying the video there would read the whole file for a read that is short anyway.
        var probe = new ProbeResult { Format = formatName == null ? null! : new Format { FormatName = formatName }, Streams = [Video(0, "24/1"), Subtitle(1)] };

        (ReadClock.For(probe) != null).Should().Be(hasClock);
    }
}
