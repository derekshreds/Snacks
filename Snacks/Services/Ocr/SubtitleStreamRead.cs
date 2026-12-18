using System.Diagnostics;
using Snacks.Models;

namespace Snacks.Services.Ocr;

/// <summary>
///     The source's video stream, copied to a null output beside a subtitle extraction so ffmpeg's stats line counts
///     the frames read (<c>frame=</c>). A subtitle-only output's <c>time=</c> moves only when a cue is written, so a
///     sparse track (forced subtitles, a long stretch without dialogue) read from slow storage shows no movement for
///     many minutes while the read goes on. The frame count moves whenever the read does and stops when it stops.
/// </summary>
/// <param name="StreamIndex">     ffmpeg index of the video stream. </param>
/// <param name="FramesPerSecond"> Its frame rate, which turns a frame count into a position in the source. </param>
public sealed record ReadClock(int StreamIndex, double FramesPerSecond)
{
    /// <summary>
    ///     ffprobe format names whose demuxer reads every byte of the file even for one subtitle stream, so copying the
    ///     video as well reads nothing more: measured equal for Matroska/WebM, MPEG-TS and MPEG-PS. An MP4/MOV demuxer
    ///     reads by its sample index and skips video that is not mapped; there the copy would turn a short read into a
    ///     whole-file one, and the short read needs no clock.
    /// </summary>
    private static readonly string[] WholeFileReadFormats = ["matroska", "webm", "mpegts", "mpeg"];

    /// <summary>
    ///     The first video stream of <paramref name="probe"/> that is not cover art, when its frame rate is known and
    ///     its container is read whole anyway; otherwise <see langword="null"/>, and the extraction goes by <c>time=</c>.
    /// </summary>
    /// <param name="probe"> Probe of the source file. </param>
    public static ReadClock? For(ProbeResult? probe)
    {
        var formats = probe?.Format?.FormatName?.Split(',', StringSplitOptions.TrimEntries) ?? [];
        if (!formats.Any(f => WholeFileReadFormats.Contains(f, StringComparer.OrdinalIgnoreCase))) return null;

        var video = probe!.Streams?.FirstOrDefault(s => s.CodecType == "video" && (s.Disposition?.AttachedPic ?? 0) == 0);
        if (video == null) return null;

        var fps = VideoTransformPlanner.ParseFrameRate(video.AvgFrameRate) ?? VideoTransformPlanner.ParseFrameRate(video.RFrameRate);
        return fps is > 0 and <= 480 ? new ReadClock(video.Index, fps.Value) : null;
    }

    /// <summary> The null output's arguments, placed after the subtitle output's. Copying costs no decode. </summary>
    public IReadOnlyList<string> OutputArguments => ["-map", $"0:{StreamIndex}", "-c", "copy", "-f", "null", "-"];
}

/// <summary>
///     Runs an ffmpeg that writes one subtitle stream out of a container. ffmpeg reads the whole container to do that,
///     so on network storage a large file can take longer than the per-job watchdog's 15 minutes with nothing logged.
///     While the read moves, the caller hears how far it has got, at most once a <see cref="ProgressInterval"/>; while
///     it is stuck the caller hears nothing, so a stuck read still trips the watchdog.
/// </summary>
internal static class SubtitleStreamRead
{
    /// <summary> The least time between two progress reports: well inside the watchdog's 15 minutes, without flooding the job log. </summary>
    public static readonly TimeSpan ProgressInterval = TimeSpan.FromMinutes(1);

    /// <summary> Runs ffmpeg to the end. On any exception, cancellation included, ffmpeg is killed before it is rethrown. </summary>
    /// <param name="ffmpegPath"> The ffmpeg to run. </param>
    /// <param name="arguments">  Its arguments, ending with the subtitle output. </param>
    /// <param name="clock">      The video stream to count the read by, or <see langword="null"/> to go by <c>time=</c>. </param>
    /// <param name="onProgress"> Called with the read position when it has moved. </param>
    /// <param name="ct">         Cancels the run. </param>
    /// <param name="tailLines">  How many of ffmpeg's last stderr lines to return, stats lines left out. </param>
    /// <returns> ffmpeg's exit code and its last stderr lines, for an error message. </returns>
    public static async Task<(int ExitCode, IReadOnlyList<string> ErrorTail)> RunAsync(
        string                 ffmpegPath,
        IEnumerable<string>    arguments,
        ReadClock?             clock,
        Func<TimeSpan, Task>   onProgress,
        CancellationToken      ct,
        int                    tailLines = 10)
    {
        // ArgumentList so quotes in filenames can't split/inject arguments.
        var psi = new ProcessStartInfo(ffmpegPath)
        {
            UseShellExecute        = false,
            RedirectStandardOutput = true,
            RedirectStandardError  = true,
            CreateNoWindow         = true,
        };
        foreach (var argument in arguments.Concat(clock?.OutputArguments ?? []))
            psi.ArgumentList.Add(argument);

        using var proc = new Process { StartInfo = psi };
        proc.Start();
        _ = proc.StandardOutput.ReadToEndAsync(ct);

        var progress = new FfmpegReadProgress(ProgressInterval, DateTime.UtcNow, clock?.FramesPerSecond);
        var tail     = new Queue<string>();
        try
        {
            string? line;
            while ((line = await proc.StandardError.ReadLineAsync(ct)) != null)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                if (progress.Observe(line, DateTime.UtcNow) is TimeSpan position)
                    await onProgress(position);

                if (FfmpegReadProgress.IsStatsLine(line)) continue;
                tail.Enqueue(line);
                if (tail.Count > tailLines) tail.Dequeue();
            }
            await proc.WaitForExitAsync(ct);
        }
        catch
        {
            // Cancelling (or a failed log write) only stops our side: ffmpeg keeps reading the source and writing its
            // output, holding both open. Kill it.
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
            throw;
        }

        return (proc.ExitCode, tail.ToArray());
    }
}
