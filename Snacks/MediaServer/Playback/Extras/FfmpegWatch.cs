using System.Diagnostics;

namespace Snacks.MediaServer.Playback.Extras;

/// <summary>
///     The limits of one background ffmpeg, judged by the CPU time the process actually got. At the lowest priority beside busy
///     encoders a healthy ffmpeg may get about 1.5 % of a core, so wall-clock time without output means "starved", never "broken".
/// </summary>
/// <param name="Cpu"> The most CPU time the process may use in all; more is a failure (no healthy run of its kind needs it). </param>
/// <param name="Stall"> The most CPU time it may use without progress; more means it is stuck (a failure). </param>
/// <param name="Idle"> The longest wall-clock time without progress; more means it is starved or blocked on I/O (a deferral). </param>
public sealed record FfmpegLimits(TimeSpan Cpu, TimeSpan Stall, TimeSpan Idle)
{
    /// <summary> The default stall limit: two minutes of CPU time without a frame (or a moving frame count, or output). </summary>
    public static readonly TimeSpan DefaultStall = TimeSpan.FromMinutes(2);

    /// <summary>
    ///     The default starvation limit: fifteen minutes of wall-clock time without progress — 2.4 × the slowest first frame measured
    ///     under starvation (a 4K HDR10 preview encode, 379 s), i.e. down to ≈ 0.46 % of a core.
    /// </summary>
    public static readonly TimeSpan DefaultIdle = TimeSpan.FromMinutes(15);

    /// <summary> How often the watchdog looks: a quarter of the shortest limit, between 50 ms and 5 s. </summary>
    internal TimeSpan WatchdogPeriod
        => TimeSpan.FromMilliseconds(Math.Clamp(Math.Min(Cpu.TotalMilliseconds, Math.Min(Stall.TotalMilliseconds, Idle.TotalMilliseconds)) / 4, 50, 5000));
}

/// <summary>
///     The watchdog of one background ffmpeg (<see cref="KeyframeDecoder"/>, the preview encodes and poster grabs).
///     The caller reports progress (<see cref="Progress"/>); a timer reads the process's CPU time (<see cref="Process.TotalProcessorTime"/>,
///     every thread) and stops the process — by cancelling the caller's token source — when it used more CPU than
///     <see cref="FfmpegLimits.Cpu"/> (<see cref="KeyframeDecodeEnd.OverBudget"/>), used <see cref="FfmpegLimits.Stall"/> of CPU
///     since its last progress (<see cref="KeyframeDecodeEnd.Stalled"/>), or made no progress for <see cref="FfmpegLimits.Idle"/>
///     of wall-clock time (<see cref="KeyframeDecodeEnd.Starved"/>). A CPU time that cannot be read skips the two CPU rules (never
///     a wall-clock failure).
/// </summary>
internal sealed class FfmpegWatch : IAsyncDisposable
{
    private readonly Process _process;
    private readonly FfmpegLimits _limits;
    private readonly CancellationTokenSource _stop;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly Timer _timer;
    private readonly object _lock = new();
    private long _progress;                 // progress reports so far
    private long _seen;                     // the report count the watchdog last saw (under _lock)
    private double _cpuMark;                // CPU seconds when the watchdog first saw that count (under _lock)
    private long _wallMark;                 // wall-clock ms when it first saw it (under _lock)
    private int _end;                       // KeyframeDecodeEnd

    /// <summary> Starts watching <paramref name="process"/> (already started). </summary>
    /// <param name="process"> The ffmpeg. </param>
    /// <param name="limits"> Its limits. </param>
    /// <param name="stop"> Cancelled when a limit is reached (the caller kills the process on it). </param>
    public FfmpegWatch(Process process, FfmpegLimits limits, CancellationTokenSource stop)
    {
        ArgumentNullException.ThrowIfNull(process);
        ArgumentNullException.ThrowIfNull(limits);
        ArgumentNullException.ThrowIfNull(stop);
        _process = process;
        _limits  = limits;
        _stop    = stop;
        _timer   = new Timer(_ => Check(), null, limits.WatchdogPeriod, limits.WatchdogPeriod);
    }

    /// <summary> How the run ended so far (<see cref="KeyframeDecodeEnd.Finished"/> while no limit was reached). </summary>
    public KeyframeDecodeEnd End => (KeyframeDecodeEnd)Volatile.Read(ref _end);

    /// <summary> Whether the process made any progress (a deferral after progress does not count toward the in-a-row limit). </summary>
    public bool Advanced => Interlocked.Read(ref _progress) > 0;

    /// <summary> Records progress (a frame, a moving frame count, output bytes). </summary>
    public void Progress() => Interlocked.Increment(ref _progress);

    /// <summary>
    ///     Checks the CPU limit now (per decoded frame: the timer's callback may run late on a busy thread pool); true — and the run is
    ///     stopped as <see cref="KeyframeDecodeEnd.OverBudget"/> — when it was reached.
    /// </summary>
    public bool OverBudget()
    {
        if (CpuSeconds() is not { } cpu || cpu < _limits.Cpu.TotalSeconds) return false;
        Stop(KeyframeDecodeEnd.OverBudget);
        return true;
    }

    private void Check()
    {
        if (_stop.IsCancellationRequested) return;
        KeyframeDecodeEnd? end = null;
        lock (_lock)
        {
            var now = _clock.ElapsedMilliseconds;
            var cpu = CpuSeconds();
            var progress = Interlocked.Read(ref _progress);
            if (progress != _seen)
            {
                _seen     = progress;
                _wallMark = now;
                if (cpu is { } at) _cpuMark = at;
            }
            if (cpu is { } used)
            {
                if (used >= _limits.Cpu.TotalSeconds) end = KeyframeDecodeEnd.OverBudget;
                else if (used - _cpuMark >= _limits.Stall.TotalSeconds) end = KeyframeDecodeEnd.Stalled;
            }
            if (end == null && now - _wallMark >= _limits.Idle.TotalMilliseconds) end = KeyframeDecodeEnd.Starved;
        }
        if (end is { } reached) Stop(reached);
    }

    /// <summary> The process's CPU time in seconds (every thread), or null when it exited or cannot be read. </summary>
    private double? CpuSeconds()
    {
        try
        {
            return _process.HasExited ? null : _process.TotalProcessorTime.TotalSeconds;
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
            return null;
        }
    }

    private void Stop(KeyframeDecodeEnd end)
    {
        if (Interlocked.CompareExchange(ref _end, (int)end, (int)KeyframeDecodeEnd.Finished) != (int)KeyframeDecodeEnd.Finished) return;
        try { _stop.Cancel(); } catch (ObjectDisposedException) { /* finished */ }
    }

    /// <inheritdoc/>
    public ValueTask DisposeAsync() => _timer.DisposeAsync();
}
