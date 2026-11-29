using System.Diagnostics;
using System.Text;

namespace Snacks.MediaServer.Playback.Ffmpeg;

/******************************************************************
 *  Spec and result
 ******************************************************************/

/// <summary>
///     One ffmpeg or ffprobe process of the module, as <see cref="MediaProcess"/> starts and runs it. Arguments go through
///     <see cref="ProcessStartInfo.ArgumentList"/> only (never a shell or a command line); stdout and stderr are always redirected.
/// </summary>
internal sealed record ProcessSpec
{
    /// <summary> The executable (an <see cref="IPlaybackBinaries"/> path). </summary>
    public required string FileName { get; init; }

    /// <summary> The arguments, one per entry. </summary>
    public required IReadOnlyList<string> Arguments { get; init; }

    /// <summary> Whether stdin is redirected (then closed right after the start: the tool reads no input). </summary>
    public bool RedirectStandardInput { get; init; } = true;

    /// <summary> Best-effort priority class set after the start (null = the server's own). </summary>
    public ProcessPriorityClass? Priority { get; init; }

    /// <summary> Called with the process right after it started (process tracking, a job's lowest priority). </summary>
    public Action<Process>? Started { get; init; }

    /// <summary> Called with the process once it is gone, before its pipes are released (tracking). </summary>
    public Action<Process>? Ended { get; init; }

    /// <summary> <see cref="MediaProcess.RunAsync"/>: the longest the run may take (killed after it); null = no bound of its own. </summary>
    public TimeSpan? Timeout { get; init; }

    /// <summary> Characters of stderr kept (the tail; the rest is read and dropped so the tool never blocks on a full pipe). </summary>
    public int StandardErrorLimit { get; init; } = PlaybackProcess.StderrTailLimit;

    /// <summary> The longest a killed process is waited for (it is reaped by the runtime afterwards). </summary>
    public TimeSpan KillWait { get; init; } = MediaProcess.DefaultKillWait;

    /// <summary>
    ///     <see cref="MediaProcess.RunAsync"/>: reads stdout while the process runs (to its end, or until it calls
    ///     <see cref="MediaProcessOutput.Stop"/>); null = stdout is drained and dropped.
    /// </summary>
    public Func<MediaProcessOutput, CancellationToken, Task>? ReadOutput { get; init; }
}

/// <summary> How a <see cref="MediaProcess.RunAsync"/> run ended. </summary>
internal enum MediaProcessEnd
{
    /// <summary> The process exited on its own (<see cref="MediaProcessResult.ExitCode"/> is its code). </summary>
    Exited,

    /// <summary> <see cref="ProcessSpec.Timeout"/> passed: the process was killed. </summary>
    TimedOut,

    /// <summary> The caller's token was cancelled: the process was killed. </summary>
    Cancelled,

    /// <summary> The stdout reader stopped it (<see cref="MediaProcessOutput.Stop"/>): the process was killed. </summary>
    Stopped,
}

/// <summary> The outcome of one run. </summary>
/// <param name="End"> How it ended. </param>
/// <param name="ExitCode"> The exit code when the process exited (or exited before it could be killed), else −1. </param>
/// <param name="StandardError"> The stderr tail (at most <see cref="ProcessSpec.StandardErrorLimit"/> characters). </param>
internal sealed record MediaProcessResult(MediaProcessEnd End, int ExitCode, string StandardError)
{
    /// <summary> Exited on its own with code 0. </summary>
    public bool Succeeded => End == MediaProcessEnd.Exited && ExitCode == 0;
}

/// <summary> What a stdout reader of <see cref="MediaProcess.RunAsync"/> gets: the pipe, its text encoding and a way to stop the run. </summary>
internal sealed class MediaProcessOutput
{
    private readonly Process _process;
    private int _stopped;

    /// <summary> Creates the handle over a started process. </summary>
    /// <param name="process"> The running process. </param>
    internal MediaProcessOutput(Process process) => _process = process;

    /// <summary> stdout. </summary>
    public Stream Stream => _process.StandardOutput.BaseStream;

    /// <summary> The encoding the runtime decodes this process's stdout with (what <see cref="StreamReader"/> reads gave before). </summary>
    public Encoding Encoding => _process.StandardOutput.CurrentEncoding;

    /// <summary> Whether <see cref="Stop"/> was called. </summary>
    public bool Stopped => Volatile.Read(ref _stopped) != 0;

    /// <summary> Kills the process (the run ends <see cref="MediaProcessEnd.Stopped"/>). </summary>
    public void Stop()
    {
        Interlocked.Exchange(ref _stopped, 1);
        MediaProcess.TryKill(_process);
    }
}

/// <summary> A stdout reader that keeps everything (bounded): <see cref="ReadAsync"/> is a <see cref="ProcessSpec.ReadOutput"/>. </summary>
/// <param name="limit"> Bytes kept at most; more stops the run (<see cref="Overflowed"/>). </param>
internal sealed class CapturedOutput(long limit = long.MaxValue)
{
    private readonly MemoryStream _bytes = new();
    private Encoding _encoding = Encoding.UTF8;

    /// <summary> Whether the output passed the limit (the run was stopped there). </summary>
    public bool Overflowed { get; private set; }

    /// <summary> The bytes read. </summary>
    public byte[] Bytes => _bytes.ToArray();

    /// <summary> Bytes read so far. </summary>
    public long Length => _bytes.Length;

    /// <summary> The bytes read as text (the process's stdout encoding). </summary>
    public string Text => _encoding.GetString(_bytes.GetBuffer(), 0, (int)_bytes.Length);

    /// <summary> Reads stdout to its end, or stops the run once more than the limit came. </summary>
    /// <param name="output"> The run's stdout. </param>
    /// <param name="cancellationToken"> The run's bound. </param>
    public async Task ReadAsync(MediaProcessOutput output, CancellationToken cancellationToken)
    {
        _encoding = output.Encoding;
        var buffer = new byte[64 * 1024];
        int read;
        while ((read = await output.Stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
        {
            if (_bytes.Length + read > limit)
            {
                Overflowed = true;
                output.Stop();
                return;
            }
            _bytes.Write(buffer, 0, read);
        }
    }
}

/******************************************************************
 *  Runner
 ******************************************************************/

/// <summary>
///     Starts and runs the module's ffmpeg and ffprobe processes, so every spawner shares one way to start (argv only,
///     redirected pipes, stdin closed, best-effort priority), bound (timeout, cancellation), read stderr (a bounded tail), stop
///     (<see cref="PlaybackBinaries.Kill"/>, then a bounded wait) and classify the end (<see cref="MediaProcessEnd"/>). Short runs use
///     <see cref="RunAsync"/>; the streaming runs (engine chunks, packet scans, job encodes and decodes) keep their own readers over
///     <see cref="Start"/> and <see cref="Stop"/>.
/// </summary>
internal static class MediaProcess
{
    /// <summary> How long a killed process is waited for by default. </summary>
    public static readonly TimeSpan DefaultKillWait = TimeSpan.FromSeconds(5);

    /// <summary>
    ///     Starts <paramref name="spec"/>: stdout and stderr redirected, stdin redirected and closed when asked, then
    ///     <see cref="ProcessSpec.Started"/> and the priority. Throws what <see cref="Process.Start()"/> throws (a missing binary:
    ///     <see cref="System.ComponentModel.Win32Exception"/>); the caller owns the process from then on.
    /// </summary>
    /// <param name="spec"> What to run. </param>
    public static Process Start(ProcessSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        var start = new ProcessStartInfo(spec.FileName)
        {
            UseShellExecute        = false,
            CreateNoWindow         = true,
            RedirectStandardInput  = spec.RedirectStandardInput,
            RedirectStandardOutput = true,
            RedirectStandardError  = true,
        };
        foreach (var argument in spec.Arguments) start.ArgumentList.Add(argument);
        var process = new Process { StartInfo = start };
        try
        {
            process.Start();
        }
        catch
        {
            process.Dispose();
            throw;
        }
        try
        {
            spec.Started?.Invoke(process);
        }
        catch
        {
            Stop(process, spec.KillWait);
            PlaybackProcess.DisposeStreams(process);
            process.Dispose();
            throw;
        }
        if (spec.RedirectStandardInput)
        {
            try { process.StandardInput.Close(); } catch (Exception ex) when (ex is IOException or InvalidOperationException) { /* no stdin */ }
        }
        if (spec.Priority is { } priority) TrySetPriority(process, priority);
        return process;
    }

    /// <summary>
    ///     Runs <paramref name="spec"/> to its end: stdout through <see cref="ProcessSpec.ReadOutput"/> (or drained), the stderr tail
    ///     kept, killed on <see cref="ProcessSpec.Timeout"/>, on <paramref name="cancellationToken"/> or when the reader stops it, and
    ///     always gone (or waited for <see cref="ProcessSpec.KillWait"/>) when this returns. A timeout, a cancellation or a stop is
    ///     an outcome, never an exception; a start failure and a reader's own failure are thrown.
    /// </summary>
    /// <param name="spec"> What to run. </param>
    /// <param name="cancellationToken"> Kills the process (the run ends <see cref="MediaProcessEnd.Cancelled"/>). </param>
    public static async Task<MediaProcessResult> RunAsync(ProcessSpec spec, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(spec);
        var process = Start(spec);
        try
        {
            using var bound = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            if (spec.Timeout is { } timeout) bound.CancelAfter(timeout);
            var stderr = PlaybackProcess.ReadTailAsync(process.StandardError, spec.StandardErrorLimit);
            var output = new MediaProcessOutput(process);
            var killed = 0;
            // The bound kills the process: its pipes close, so a reader that ignores the token ends too.
            using (bound.Token.Register(() =>
                   {
                       if (TryKill(process)) Interlocked.Exchange(ref killed, 1);
                   }))
            {
                try
                {
                    if (spec.ReadOutput is { } read) await read(output, bound.Token).ConfigureAwait(false);
                    else await DrainAsync(output.Stream).ConfigureAwait(false);
                    await process.WaitForExitAsync(bound.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (bound.IsCancellationRequested)
                {
                    if (TryKill(process)) Volatile.Write(ref killed, 1);
                }
            }
            MediaProcessEnd end;
            if (output.Stopped) end = MediaProcessEnd.Stopped;
            else if (Volatile.Read(ref killed) != 0 || (bound.IsCancellationRequested && !HasExited(process)))
                end = cancellationToken.IsCancellationRequested ? MediaProcessEnd.Cancelled : MediaProcessEnd.TimedOut;
            else end = MediaProcessEnd.Exited;
            if (end != MediaProcessEnd.Exited) Stop(process, spec.KillWait);
            var error = await stderr.ConfigureAwait(false);
            return new MediaProcessResult(end, end == MediaProcessEnd.Exited ? process.ExitCode : -1, error);
        }
        finally
        {
            Stop(process, spec.KillWait);
            spec.Ended?.Invoke(process);
            PlaybackProcess.DisposeStreams(process);
            process.Dispose();
        }
    }

    /// <summary> Kills <paramref name="process"/> if it still runs, then waits for it at most <paramref name="wait"/>. Never throws. </summary>
    /// <param name="process"> A process this module started. </param>
    /// <param name="wait"> The longest wait for its exit. </param>
    public static void Stop(Process process, TimeSpan wait)
    {
        ArgumentNullException.ThrowIfNull(process);
        TryKill(process);
        try { process.WaitForExit(wait); }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { /* never started, or gone */ }
    }

    /// <summary>
    ///     Kills <paramref name="process"/> if it still runs, then waits for it at most <paramref name="wait"/> without blocking a thread
    ///     (a process still there afterwards is reaped by the runtime). Never throws.
    /// </summary>
    /// <param name="process"> A process this module started. </param>
    /// <param name="wait"> The longest wait for its exit. </param>
    public static async Task StopAsync(Process process, TimeSpan wait)
    {
        ArgumentNullException.ThrowIfNull(process);
        TryKill(process);
        try { await process.WaitForExitAsync(CancellationToken.None).WaitAsync(wait, CancellationToken.None).ConfigureAwait(false); }
        catch (Exception ex) when (ex is TimeoutException or InvalidOperationException or System.ComponentModel.Win32Exception) { /* killed; reaped later */ }
    }

    /// <summary> Kills <paramref name="process"/> (<see cref="PlaybackBinaries.Kill"/>) if it still runs; whether a kill was sent. Never throws. </summary>
    /// <param name="process"> A process this module started. </param>
    public static bool TryKill(Process process)
    {
        try
        {
            if (process.HasExited) return false;
            PlaybackBinaries.Kill(process);
            return true;
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
            return false;                                              // exited meanwhile, or never started
        }
    }

    /// <summary> Sets <paramref name="priority"/> on <paramref name="process"/>, best effort (raising one may need a privilege the OS refuses). </summary>
    /// <param name="process"> A started process. </param>
    /// <param name="priority"> The priority class. </param>
    public static void TrySetPriority(Process process, ProcessPriorityClass priority)
    {
        try { process.PriorityClass = priority; }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or PlatformNotSupportedException) { /* not permitted */ }
    }

    private static bool HasExited(Process process)
    {
        try { return process.HasExited; }
        catch (InvalidOperationException) { return true; }
    }

    private static async Task DrainAsync(Stream stream)
    {
        var buffer = new byte[16 * 1024];
        try
        {
            while (await stream.ReadAsync(buffer, CancellationToken.None).ConfigureAwait(false) > 0) { /* dropped */ }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException) { /* the pipe closed */ }
    }
}
