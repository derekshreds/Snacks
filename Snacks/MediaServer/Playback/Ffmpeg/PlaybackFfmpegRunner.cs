using System.Diagnostics;
using System.Runtime.InteropServices;
using Snacks.MediaServer.Playback.Fmp4;
using Snacks.Services;

namespace Snacks.MediaServer.Playback.Ffmpeg;

/// <summary> Outcome of one ffmpeg + splitter run. </summary>
/// <param name="Primary"> The splitter result of the primary output (<c>pipe:1</c>). </param>
/// <param name="Secondary"> The splitter result of the second output, when there was one. </param>
/// <param name="ExitCode"> ffmpeg's exit code (meaningless when <paramref name="Killed"/>). </param>
/// <param name="Killed"> Whether the runner stopped ffmpeg (run complete, cancelled or failed). </param>
/// <param name="StandardError"> The tail of ffmpeg's stderr (bounded). </param>
public sealed record PlaybackRunResult(SplitterResult Primary, SplitterResult? Secondary, int ExitCode, bool Killed, string StandardError);

/// <summary>
///     Runs one playback ffmpeg process (argv only, never a shell) and pipes its fragmented-MP4 output through
///     <see cref="BoxSplitter"/>s. The process is always gone when <see cref="RunAsync"/> returns or throws: it is killed
///     as soon as the splitter reached its end segment, on cancellation, and on any failure.
/// </summary>
public static class PlaybackFfmpegRunner
{
    private const int StderrLimit = 16 * 1024;

    /// <summary>
    ///     Runs <paramref name="run"/> with <paramref name="ffmpegPath"/>, writing through <paramref name="sink"/>
    ///     (and <paramref name="secondarySink"/> for a two-output run, whose second output must be the FIFO
    ///     <paramref name="secondaryFifo"/> the caller named in the arguments — POSIX only).
    /// </summary>
    /// <param name="ffmpegPath"> The transcoder's ffmpeg (<see cref="PlaybackBinaries.FfmpegPath"/>). </param>
    /// <param name="run"> Arguments and splitter options. </param>
    /// <param name="sink"> Where the primary output goes. </param>
    /// <param name="cancellationToken"> Kills ffmpeg and stops the run. </param>
    /// <param name="secondarySink"> Where the second output goes (two-output runs). </param>
    /// <param name="secondaryFifo"> Path of the FIFO the second output writes to (created here, deleted afterwards). </param>
    /// <param name="priority"> Optional process priority (best effort; raising it may need privileges the OS refuses). </param>
    /// <param name="onStarted"> Called with the process id right after ffmpeg started (process tracking and diagnostics). </param>
    /// <param name="onDecoded">
    ///     Called with the source time of each decode-progress line of a run that carries the tap
    ///     (<see cref="PlaybackRun.ReportsDecodeProgress"/>); those lines are left out of <see cref="PlaybackRunResult.StandardError"/>.
    /// </param>
    public static async Task<PlaybackRunResult> RunAsync(string ffmpegPath, PlaybackRun run, ISegmentSink sink, CancellationToken cancellationToken,
                                                         ISegmentSink? secondarySink = null, string? secondaryFifo = null,
                                                         ProcessPriorityClass? priority = null, Action<int>? onStarted = null,
                                                         Action<double>? onDecoded = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(ffmpegPath);
        ArgumentNullException.ThrowIfNull(run);
        ArgumentNullException.ThrowIfNull(sink);
        if ((run.Secondary == null) != (secondarySink == null) || (secondarySink == null) != (secondaryFifo == null))
            throw new ArgumentException("A two-output run needs its secondary splitter options, sink and FIFO together.");
        if (secondaryFifo != null) CreateFifo(secondaryFifo);

        using var primary   = new BoxSplitter(run.Splitter, sink);
        using var secondary = run.Secondary == null ? null : new BoxSplitter(run.Secondary, secondarySink!);
        Process? process = null;
        var killed = false;
        FileStream? fifo = null;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        try
        {
            // Started, prioritised and stopped through MediaProcess; the splitters below read its output.
            process = MediaProcess.Start(new ProcessSpec
            {
                FileName = ffmpegPath, Arguments = run.Arguments.Arguments, Priority = priority,
                Started = onStarted == null ? null : started => onStarted(started.Id),
            });
            var running = process;
            var stderrTask = run.ReportsDecodeProgress
                ? PlaybackProcess.ReadTailAsync(running.StandardError, line =>
                  {
                      if (!FfmpegPlaybackArgs.TryParseDecodePosition(line, out var seconds)) return false;
                      if (double.IsFinite(seconds)) onDecoded?.Invoke(seconds);
                      return true;
                  }, StderrLimit)
                : PlaybackProcess.ReadTailAsync(running.StandardError, StderrLimit);
            void Kill()
            {
                killed = true;
                MediaProcess.TryKill(running);
            }
            using var registration = stop.Token.Register(Kill);

            var primaryTask = ConsumeAsync(primary, running.StandardOutput.BaseStream, Kill, stop.Token);
            Task? secondaryTask = null;
            if (secondary != null)
            {
                secondaryTask = Task.Run(async () =>
                {
                    // Opening a FIFO for reading blocks until ffmpeg opens it for writing (or until it exits: see below).
                    fifo = new FileStream(secondaryFifo!, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1);
                    await ConsumeAsync(secondary, fifo, Kill, stop.Token).ConfigureAwait(false);
                }, CancellationToken.None);
            }

            await primaryTask.ConfigureAwait(false);
            await running.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            if (secondaryTask != null)
            {
                // If ffmpeg died before opening its second output, the reader is still blocked in open(): unblock it.
                if (!secondaryTask.IsCompleted) await UnblockFifoReaderAsync(secondaryFifo!, secondaryTask).ConfigureAwait(false);
                try { await secondaryTask.ConfigureAwait(false); } catch (IOException) { /* the pipe closed */ }
            }
            var tail = Tail(await stderrTask.ConfigureAwait(false));
            fifo?.Dispose();

            var succeeded = !killed && running.ExitCode == 0;
            var primaryResult   = await primary.CompleteAsync(succeeded, tail, CancellationToken.None).ConfigureAwait(false);
            var secondaryResult = secondary == null ? null : await secondary.CompleteAsync(succeeded, tail, CancellationToken.None).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            return new PlaybackRunResult(primaryResult, secondaryResult, killed ? -1 : running.ExitCode, killed, tail);
        }
        finally
        {
            if (process != null)
            {
                MediaProcess.Stop(process, MediaProcess.DefaultKillWait);
                PlaybackProcess.DisposeStreams(process);
                process.Dispose();
            }
            try { fifo?.Dispose(); } catch { /* closed */ }
            if (secondaryFifo != null) try { File.Delete(secondaryFifo); } catch { /* best effort */ }
        }
    }

    /// <summary> Feeds one splitter; stops ffmpeg once the splitter reached its end or failed on the input. </summary>
    private static async Task ConsumeAsync(BoxSplitter splitter, Stream input, Action kill, CancellationToken cancellationToken)
    {
        try
        {
            await splitter.ConsumeAsync(input, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            kill();
            return;
        }
        catch (IOException)
        {
            // Either the pipe broke (the process died or was killed) or a write on our side failed (a spill file on a full
            // disk): stop ffmpeg either way — draining would read the rest of the source for nothing. CompleteAsync then
            // reports the run as failed.
            kill();
            return;
        }
        if (splitter.ReachedEnd || splitter.Result.Issues.Count > 0) kill();
        else
        {
            // Drain anything left so ffmpeg can exit normally.
            try { await input.CopyToAsync(Stream.Null, cancellationToken).ConfigureAwait(false); } catch { /* closed */ }
        }
    }

    private static string Tail(string text)
    {
        // "No meaningful edit list will be written when using empty_moov" is expected with empty_moov.
        var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                        .Where(line => !line.Contains("No meaningful edit list", StringComparison.Ordinal));
        var joined = string.Join('\n', lines);
        return joined.Length <= 2000 ? joined : joined[^2000..];
    }

    /******************************************************************
     *  FIFO (second output of a single-demux run, POSIX)
     ******************************************************************/

    [DllImport("libc", SetLastError = true, EntryPoint = "mkfifo")]
    private static extern int MkFifo([MarshalAs(UnmanagedType.LPUTF8Str)] string path, uint mode);

    /// <summary> Creates a FIFO at <paramref name="path"/> (mode 0600). POSIX only. </summary>
    /// <param name="path"> Absolute path. </param>
    /// <exception cref="PlatformNotSupportedException"> On Windows (use a named pipe there; not implemented). </exception>
    public static void CreateFifo(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        if (OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Two-output playback runs use a FIFO, which needs a POSIX system.");
        if (File.Exists(path)) File.Delete(path);
        if (MkFifo(path, Convert.ToUInt32("600", 8)) != 0)
            throw new IOException($"mkfifo failed (errno {Marshal.GetLastPInvokeError()}).");
    }

    [DllImport("libc", SetLastError = true, EntryPoint = "open")]
    private static extern int Open([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);

    [DllImport("libc", SetLastError = true, EntryPoint = "close")]
    private static extern int Close(int fd);

    /// <summary>
    ///     Unblocks a reader still waiting in <c>open()</c> on the FIFO (ffmpeg exited before opening its second output):
    ///     a non-blocking write-side open succeeds once the reader waits (then closing it gives the reader EOF), and fails
    ///     with ENXIO while no reader is there yet — retried until <paramref name="readerDone"/> completes.
    /// </summary>
    private static async Task UnblockFifoReaderAsync(string path, Task readerDone)
    {
        var flags = 1 /* O_WRONLY */ | (OperatingSystem.IsMacOS() || OperatingSystem.IsFreeBSD() ? 0x0004 : 0x0800) /* O_NONBLOCK */;
        for (var attempt = 0; attempt < 500 && !readerDone.IsCompleted; attempt++)
        {
            var fd = Open(path, flags);
            if (fd >= 0)
            {
                Close(fd);
                return;
            }
            await Task.Delay(10).ConfigureAwait(false);
        }
    }
}
