namespace Snacks.Services.Updates;

/// <summary>
///     The wind-down before an update installs. While it is active no new local encode starts
///     (<see cref="TranscodingService"/>), a master dispatches no new job to any worker, and a worker refuses dispatch the
///     way a paused node does (<see cref="ClusterService"/>), so the master sends work elsewhere. Encodes, transfers and
///     playback already running finish; new playback sessions are still served (and count as busy). The queue is never
///     touched: nothing is failed, dropped or reordered, and the user's Pause is a separate switch this never changes.
///     <see cref="UpdateCheckService"/> sets it once an update is downloaded and its install is due, and lifts it the
///     moment that stops being true (automatic updates switched off, the target gone, a refused prompt).
/// </summary>
public sealed class UpdateHold
{
    private readonly object _lock = new();
    private string?   _version;
    private DateTime? _sinceUtc;

    /// <summary> Raised (outside the lock) with the new state whenever the hold starts or lifts. </summary>
    public event Action<bool>? Changed;

    /// <summary> True while winding down. </summary>
    public bool IsActive { get { lock (_lock) return _version != null; } }

    /// <summary> The version being installed, while active. </summary>
    public string? Version { get { lock (_lock) return _version; } }

    /// <summary> When the wind-down began, while active. </summary>
    public DateTime? SinceUtc { get { lock (_lock) return _sinceUtc; } }

    /// <summary> Starts (or keeps) the wind-down for <paramref name="version"/>. True when it was not active before. </summary>
    public bool Begin(string version, DateTime nowUtc)
    {
        ArgumentException.ThrowIfNullOrEmpty(version);
        bool started;
        lock (_lock)
        {
            started = _version == null;
            if (started) _sinceUtc = nowUtc;
            _version = version;
        }
        if (started)
        {
            Log.Information("Updates: winding down for Snacks v{Version} — no new encodes start until it is installed", version);
            Raise(true);
        }
        return started;
    }

    /// <summary> Lifts the wind-down: new encodes start and dispatch resumes at once. True when it was active. </summary>
    public bool Lift(string why)
    {
        string? version;
        lock (_lock)
        {
            version   = _version;
            _version  = null;
            _sinceUtc = null;
        }
        if (version == null) return false;
        Log.Information("Updates: wind-down for v{Version} lifted ({Why}) — the queue carries on", version, why);
        Raise(false);
        return true;
    }

    private void Raise(bool active)
    {
        try { Changed?.Invoke(active); }
        catch (Exception ex) { Log.Warning($"Updates: wind-down listener failed: {ex.Message}"); }
    }
}
