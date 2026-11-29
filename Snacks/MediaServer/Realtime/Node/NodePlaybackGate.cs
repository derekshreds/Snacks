using Snacks.Models;

namespace Snacks.MediaServer.Realtime.Node;

/// <summary>
///     The node playback gate: a cluster instance runs playback chunks — self-tests, capability
///     advertising, chunk work, node routes — only while it is in cluster mode as a <c>node</c> (or <c>master</c>, admitted
///     for symmetry), has <see cref="ClusterConfig.AcceptPlaybackChunks"/> on and a shared secret configured. Independent of
///     the media server switch, which is always off on nodes. Pure.
/// </summary>
public static class NodePlaybackGate
{
    /// <summary> Whether the gate is open for <paramref name="config"/>. </summary>
    /// <param name="config"> The cluster configuration (null = closed). </param>
    public static bool Evaluate(ClusterConfig? config) => ClosedReason(config) == null;

    /// <summary> Why the gate is closed (for one log line), or null when it is open. </summary>
    /// <param name="config"> The cluster configuration. </param>
    public static string? ClosedReason(ClusterConfig? config)
    {
        if (config == null) return "no cluster configuration";
        if (!config.Enabled) return "cluster mode is off";
        if (config.Role is not ("node" or "master")) return "this instance is not a cluster node";
        if (!config.AcceptPlaybackChunks) return "accepting playback chunks is off";
        if (string.IsNullOrEmpty(config.SharedSecret)) return "no cluster secret is configured";
        return null;
    }
}

/// <summary>
///     Playback activity of this host as a cluster node: whether the gate is open (<see cref="Accepting"/>) and how many
///     chunks run now. The node's chunk executor counts each chunk with <see cref="BeginChunk"/>; the batch-priority
///     hook lowers batch encodes while <see cref="Active"/>. Dependency-free on purpose: it is resolved on the
///     transcoder's construction path (<c>TranscodingService</c> → <c>IBatchProcessPriority</c>).
/// </summary>
public sealed class NodePlaybackActivity
{
    private readonly object _gate = new();
    private bool _accepting;
    private int _chunks;

    /// <summary> Whether the node playback gate is open (set by the node runtime). </summary>
    public bool Accepting
    {
        get { lock (_gate) return _accepting; }
    }

    /// <summary> Chunks running now. </summary>
    public int ActiveChunks
    {
        get { lock (_gate) return _chunks; }
    }

    /// <summary> Whether the gate is open and at least one chunk runs. </summary>
    public bool Active
    {
        get { lock (_gate) return _accepting && _chunks > 0; }
    }

    /// <summary>
    ///     Raised (outside the lock, synchronously) whenever <see cref="Active"/> or <see cref="Accepting"/> may have changed.
    ///     Handlers must be quick and must not throw.
    /// </summary>
    public event Action? Changed;

    /// <summary> Records the gate's state (the node runtime). </summary>
    /// <param name="accepting"> Whether the gate is open. </param>
    public void SetAccepting(bool accepting)
    {
        lock (_gate)
        {
            if (_accepting == accepting) return;
            _accepting = accepting;
        }
        Raise();
    }

    /// <summary> Counts one running chunk until the returned scope is disposed (idempotent dispose). </summary>
    public IDisposable BeginChunk()
    {
        lock (_gate) _chunks++;
        Raise();
        return new Scope(this);
    }

    private void End()
    {
        lock (_gate) _chunks = Math.Max(0, _chunks - 1);
        Raise();
    }

    private void Raise()
    {
        try { Changed?.Invoke(); }
        catch (Exception ex) { Log.Warning(ex, "Cluster playback: an activity handler failed"); }
    }

    private sealed class Scope(NodePlaybackActivity owner) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0) owner.End();
        }
    }
}
