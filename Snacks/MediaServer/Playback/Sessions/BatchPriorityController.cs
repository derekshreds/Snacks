using System.Diagnostics;
using System.Runtime.InteropServices;
using Snacks.MediaServer.Playback.Engine;
using Snacks.Services;

namespace Snacks.MediaServer.Playback.Sessions;

/******************************************************************
 *  Appliers (one per operating system family)
 ******************************************************************/

/// <summary> Changes the scheduling priority of one process. Never throws. </summary>
public interface IProcessPriorityApplier
{
    /// <summary>
    ///     Whether a process lowered here can be put back where it was: Windows always; Unix only with the privilege that
    ///     lowers a nice value again. Where it cannot, nothing is lowered at all — a batch encode lowered during two minutes of
    ///     playback would run at nice +10 for the rest of its hours-long run.
    /// </summary>
    bool CanRestore { get; }

    /// <summary> Lowers <paramref name="process"/>; returns the priority to restore later, or null when it was not lowered. </summary>
    /// <param name="process"> A running batch process (one that has exited is never touched: its id may be reused). </param>
    int? Lower(Process process);

    /// <summary> Restores <paramref name="process"/> to <paramref name="original"/>; false when the system refused (no privilege). </summary>
    /// <param name="process"> The process. </param>
    /// <param name="original"> What <see cref="Lower"/> returned. </param>
    bool Restore(Process process, int original);
}

/// <summary>
///     Unix: the nice value. Lowering (nice +10) never needs a privilege; restoring a lower nice value does — macOS refuses it
///     to non-root users and Linux without <c>CAP_SYS_NICE</c> or a sufficient <c>RLIMIT_NICE</c> (measured on macOS:
///     <c>setpriority</c> → EACCES; Docker's default capabilities do not include <c>SYS_NICE</c>). On Linux a nice value
///     belongs to each thread, so every thread of the process is changed (threads created later inherit it).
/// </summary>
/// <remarks>
///     <see cref="CanRestore"/> is probed once (root on macOS; on Linux <c>CAP_SYS_NICE</c> in the effective
///     set, or <c>RLIMIT_NICE</c> reaching this server's own nice value). macOS's reversible background policy
///     (<c>PRIO_DARWIN_BG</c>) was measured and rejected: it made a libx264 batch encode 6.9× slower with nothing else running
///     (2.98 s → 20.67 s), far from the minimal effect the decision allows.
/// </remarks>
public sealed class UnixPriorityApplier : IProcessPriorityApplier
{
    /// <summary> How much lower batch encodes run while playback is active (nice +10). </summary>
    public const int NiceIncrement = 10;

    private const int PrioProcess = 0;
    private const int RlimitNice = 13;                          // Linux RLIMIT_NICE
    private const int CapSysNice = 23;                          // Linux CAP_SYS_NICE
    private readonly Lazy<bool> _canRestore;

    [DllImport("libc", SetLastError = true)]
    private static extern int setpriority(int which, int who, int prio);

    [DllImport("libc", SetLastError = true)]
    private static extern int getpriority(int which, int who);

    [DllImport("libc")]
    private static extern uint geteuid();

    [DllImport("libc", SetLastError = true)]
    private static extern int getrlimit(int resource, out RLimit limit);

    [StructLayout(LayoutKind.Sequential)]
    private struct RLimit
    {
        public ulong Current;
        public ulong Maximum;
    }

    /// <summary> Creates the applier; whether it can restore is probed on first use. </summary>
    public UnixPriorityApplier() : this(null) { }

    /// <summary> Test constructor. </summary>
    /// <param name="canRestore"> Overrides the probe (null = probe the system). </param>
    internal UnixPriorityApplier(bool? canRestore) => _canRestore = new Lazy<bool>(() => canRestore ?? ProbeCanRestore());

    /// <inheritdoc/>
    public bool CanRestore => _canRestore.Value;

    /// <summary> Whether this process may lower a nice value again (see the remarks). Never throws. </summary>
    internal static bool ProbeCanRestore()
    {
        try
        {
            if (OperatingSystem.IsLinux())
            {
                if (getrlimit(RlimitNice, out var limit) == 0)
                {
                    Marshal.SetLastPInvokeError(0);
                    var own = getpriority(PrioProcess, 0);
                    if (!(own == -1 && Marshal.GetLastPInvokeError() != 0) && limit.Current >= (ulong)Math.Max(0, 20 - own)) return true;
                }
                if (File.Exists("/proc/self/status"))
                {
                    foreach (var line in File.ReadLines("/proc/self/status"))
                    {
                        if (!line.StartsWith("CapEff:", StringComparison.Ordinal)) continue;
                        return ulong.TryParse(line["CapEff:".Length..].Trim(), System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out var caps)
                               && (caps & (1UL << CapSysNice)) != 0;
                    }
                }
                return false;
            }
            return geteuid() == 0;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or IOException or UnauthorizedAccessException) { return false; }
    }

    /// <inheritdoc/>
    public int? Lower(Process process)
    {
        try
        {
            if (process.HasExited) return null;
            var pid = process.Id;
            Marshal.SetLastPInvokeError(0);
            var original = getpriority(PrioProcess, pid);
            if (original == -1 && Marshal.GetLastPInvokeError() != 0) return null;
            var target = Math.Min(19, original + NiceIncrement);
            if (target == original) return null;                // already at the bottom (libx265 lowers itself to 19 on macOS)
            return Apply(pid, target) ? original : null;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or InvalidOperationException) { return null; }
    }

    /// <inheritdoc/>
    public bool Restore(Process process, int original)
    {
        try { return !process.HasExited && Apply(process.Id, original); }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or InvalidOperationException) { return false; }
    }

    private static bool Apply(int pid, int nice)
    {
        if (OperatingSystem.IsLinux() && Directory.Exists($"/proc/{pid}/task"))
        {
            var all = true;
            foreach (var task in Directory.EnumerateDirectories($"/proc/{pid}/task"))
                if (int.TryParse(Path.GetFileName(task), out var tid) && setpriority(PrioProcess, tid, nice) != 0) all = false;
            return all;
        }
        return setpriority(PrioProcess, pid, nice) == 0;
    }
}

/// <summary>
///     Windows: the priority class — <c>BelowNormal</c> while playback is active, back to the class it had after (no privilege
///     needed). The class is read first and restored exactly (assuming <c>Normal</c> would raise a batch encode that
///     inherited <c>BelowNormal</c> from Task Scheduler), and a process already at
///     <c>BelowNormal</c> or <c>Idle</c> is left alone. The transcoder's own <see cref="Process"/> handle is used, which also
///     pins its id.
/// </summary>
public sealed class WindowsPriorityApplier : IProcessPriorityApplier
{
    private readonly Func<Process, ProcessPriorityClass> _get;
    private readonly Action<Process, ProcessPriorityClass> _set;

    /// <summary> Creates the applier. </summary>
    /// <param name="get"> Reads a process's priority class (default: <see cref="Process.PriorityClass"/>; tests stub it). </param>
    /// <param name="set"> Sets it (default: <see cref="Process.PriorityClass"/>; tests record it). </param>
    public WindowsPriorityApplier(Func<Process, ProcessPriorityClass>? get = null, Action<Process, ProcessPriorityClass>? set = null)
    {
        _get = get ?? (process => process.PriorityClass);
        _set = set ?? ((process, value) => process.PriorityClass = value);
    }

    /// <inheritdoc/>
    public bool CanRestore => true;

    /// <inheritdoc/>
    public int? Lower(Process process)
    {
        try
        {
            if (process.HasExited) return null;
            var current = _get(process);
            if (current is ProcessPriorityClass.BelowNormal or ProcessPriorityClass.Idle) return null;
            _set(process, ProcessPriorityClass.BelowNormal);
            return (int)current;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException) { return null; }
    }

    /// <inheritdoc/>
    public bool Restore(Process process, int original)
    {
        try
        {
            if (process.HasExited) return true;
            _set(process, (ProcessPriorityClass)original);
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException) { return false; }
    }
}

/******************************************************************
 *  Controller
 ******************************************************************/

/// <summary>
///     The media server's <see cref="IBatchProcessPriority"/> (playback ffmpeg above normal, batch ffmpeg below normal on the
///     same host): while playback is active — at least one stream set open — every batch ffmpeg the
///     transcoder runs is lowered (Unix nice +10, Windows <c>BelowNormal</c>), and restored when playback ends or the media
///     server is turned off. Only while the media server is on; batch output is never affected (priority changes scheduling,
///     not bytes).
///     <para>Node role: on a cluster node — where the media server is always off — the same applies while
///     the node playback gate is open: batch encodes are tracked, and lowered while at least one playback chunk runs on the
///     node (<see cref="Realtime.Node.NodePlaybackActivity"/>). A transcoder-only install (module off, gate closed) still gets
///     the null scope: no tracking, no system call, no log line.</para>
/// </summary>
/// <remarks>
///     Only where a lowered encode can be restored (<see cref="IProcessPriorityApplier.CanRestore"/>:
///     Windows; Unix with the privilege to raise a priority again — root with <c>CAP_SYS_NICE</c>, or <c>RLIMIT_NICE</c>; a
///     container needs <c>cap_add: [SYS_NICE]</c>). Elsewhere — the macOS app, Docker with <c>PUID</c> or default capabilities —
///     batch priorities are left unchanged (logged once): lowering what cannot be restored would leave multi-hour encodes at
///     nice +10 after a short playback.
/// </remarks>
public sealed class BatchPriorityController : IBatchProcessPriority, IDisposable
{
    private readonly object _gate = new();
    private readonly Dictionary<int, Tracked> _tracked = [];
    private readonly IProcessPriorityApplier _applier;
    private readonly MediaServerFeature? _feature;
    private readonly Func<bool> _enabled;
    private readonly PlaybackEngine? _engine;
    private readonly Realtime.Node.NodePlaybackActivity? _node;
    private readonly Microsoft.Extensions.Logging.ILogger? _logger;
    private bool _active;
    private bool _engineActive;
    private bool _nodeActive;
    private bool _toldUnrestorable;

    /// <summary> Creates the controller (DI). </summary>
    /// <param name="engine"> The playback engine (whether playback is active). </param>
    /// <param name="feature"> The media server switch. </param>
    /// <param name="logger"> Logger. </param>
    /// <param name="nodeActivity">
    ///     Playback chunks of this host as a cluster node (registered by the node side of cluster playback; null in hosts
    ///     composed without it). Dependency-free, so resolving it on the transcoder's construction path closes no cycle.
    /// </param>
    public BatchPriorityController(PlaybackEngine engine, MediaServerFeature feature, ILogger<BatchPriorityController> logger,
                                   Realtime.Node.NodePlaybackActivity? nodeActivity = null)
        : this(OperatingSystem.IsWindows() ? new WindowsPriorityApplier() : new UnixPriorityApplier(),
               () => feature.IsEnabled || nodeActivity is { Accepting: true }, logger)
    {
        _feature = feature;
        _engine  = engine;
        _node    = nodeActivity;
        engine.ActiveChanged += SetActive;
        feature.StateChanged += OnFeatureStateChanged;
        if (nodeActivity != null) nodeActivity.Changed += OnNodeActivityChanged;
    }

    /// <summary> Test constructor. </summary>
    /// <param name="applier"> Changes priorities. </param>
    /// <param name="enabled"> Whether the media server is on or the node playback gate is open (null = always). </param>
    /// <param name="logger"> Optional logger. </param>
    /// <param name="nodeActivity"> Playback chunks of this host as a cluster node (tests). </param>
    internal BatchPriorityController(IProcessPriorityApplier applier, Func<bool>? enabled = null, Microsoft.Extensions.Logging.ILogger? logger = null,
                                     Realtime.Node.NodePlaybackActivity? nodeActivity = null)
    {
        _applier = applier;
        _enabled = enabled ?? (() => true);
        _logger  = logger;
        if (nodeActivity != null && _node == null)
        {
            _node = nodeActivity;
            nodeActivity.Changed += OnNodeActivityChanged;
        }
    }

    private bool Enabled => _enabled();

    /// <summary> Whether playback is active now as this controller last heard it (tests, diagnostics). </summary>
    internal bool PlaybackActive
    {
        get { lock (_gate) return _active; }
    }

    /// <summary> Batch processes running lowered now (tests, diagnostics). </summary>
    internal IReadOnlyCollection<int> Lowered
    {
        get { lock (_gate) return _tracked.Where(t => t.Value.Original != null).Select(t => t.Key).ToArray(); }
    }

    /// <summary> Batch processes whose restore the system refused (they finish lowered). </summary>
    internal IReadOnlyCollection<int> RestoreRefused
    {
        get { lock (_gate) return _tracked.Where(t => t.Value.Refused).Select(t => t.Key).ToArray(); }
    }

    /// <inheritdoc/>
    public IDisposable Track(Process process)
    {
        ArgumentNullException.ThrowIfNull(process);
        if (!Enabled) return NullBatchProcessPriority.Instance.Track(process);
        int pid;
        try { pid = process.Id; }
        catch (InvalidOperationException) { return NullBatchProcessPriority.Instance.Track(process); }
        var tracked = new Tracked(this, pid, process);
        lock (_gate)
        {
            _tracked[pid] = tracked;
            if (_active) LowerLocked(tracked);
        }
        return tracked;
    }

    /// <summary> Playback became active (lower every batch encode) or idle (restore them). </summary>
    /// <param name="active"> Whether a stream set is open. </param>
    internal void SetActive(bool active)
    {
        lock (_gate)
        {
            _engineActive = active;
            UpdateLocked();
        }
    }

    /// <summary> Node playback chunks started or ended, or the node gate opened or closed. </summary>
    private void OnNodeActivityChanged()
    {
        lock (_gate)
        {
            // Read under this lock (the activity raises outside its own lock): of two racing events the later one applies the
            // current state, never a stale one.
            _nodeActive = _node is { Active: true };
            UpdateLocked();
        }
    }

    /// <summary> Lowers or restores every tracked batch encode when the combined activity changes. </summary>
    private void UpdateLocked()
    {
        var active = (_engineActive || _nodeActive) && Enabled;
        if (_active == active) return;
        _active = active;
        foreach (var tracked in _tracked.Values)
        {
            if (_active) LowerLocked(tracked);
            else RestoreLocked(tracked);
        }
    }

    private void LowerLocked(Tracked tracked)
    {
        if (tracked.Original != null || tracked.Refused) return;
        if (!_applier.CanRestore)
        {
            if (!_toldUnrestorable)
                _logger?.LogInformation("Playback active: batch encodes keep their priority (this system does not let Snacks raise a priority again; on Linux grant CAP_SYS_NICE to lower them during playback)");
            _toldUnrestorable = true;
            return;
        }
        tracked.Original = _applier.Lower(tracked.Process);
        if (tracked.Original != null) _logger?.LogInformation("Playback active: batch encode process {Pid} runs at a lower priority until playback ends", tracked.Pid);
    }

    private void RestoreLocked(Tracked tracked)
    {
        if (tracked.Original is not { } original) return;
        if (_applier.Restore(tracked.Process, original))
        {
            tracked.Original = null;
            _logger?.LogInformation("Playback ended: batch encode process {Pid} is back at its normal priority", tracked.Pid);
            return;
        }
        tracked.Refused = true;
        _logger?.LogInformation("Playback ended: batch encode process {Pid} stays at the lower priority until it finishes (restoring a priority needs a privilege on this system)", tracked.Pid);
    }

    private void OnFeatureStateChanged(object? sender, MediaServerStateChangedEventArgs e)
    {
        if (e.Current != MediaServerState.On) SetActive(false);
    }

    private void Untrack(Tracked tracked)
    {
        lock (_gate)
        {
            if (_tracked.TryGetValue(tracked.Pid, out var current) && ReferenceEquals(current, tracked)) _tracked.Remove(tracked.Pid);
        }
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        if (_engine != null) _engine.ActiveChanged -= SetActive;
        if (_feature != null) _feature.StateChanged -= OnFeatureStateChanged;
        if (_node != null) _node.Changed -= OnNodeActivityChanged;
    }

    /// <summary>
    ///     One tracked batch process (the scope the transcoder disposes when it exits). It keeps the transcoder's
    ///     <see cref="Process"/> — not only the id — so an exited process is never touched (a bare id acted on after the child
    ///     was reaped could name another process).
    /// </summary>
    private sealed class Tracked(BatchPriorityController owner, int pid, Process process) : IDisposable
    {
        public int Pid { get; } = pid;
        public Process Process { get; } = process;
        public int? Original { get; set; }
        public bool Refused { get; set; }

        public void Dispose() => owner.Untrack(this);
    }
}
