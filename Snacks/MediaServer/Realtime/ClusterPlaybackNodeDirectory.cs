using Snacks.MediaServer.Playback.Encoders;
using Snacks.MediaServer.Realtime.Node;
using Snacks.Models;

namespace Snacks.MediaServer.Realtime;

/// <summary> Tunables of <see cref="ClusterPlaybackNodeDirectory"/>. </summary>
public sealed class ClusterPlaybackDirectoryOptions
{
    /// <summary> How often the master re-reads its node registry (a node's heartbeat brings its advertisement every 10 s). </summary>
    public TimeSpan RefreshInterval { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>
    ///     The oldest snapshot a reader (placement, admission, the session layer) is given while the media server
    ///     runs — older ones are re-read on the spot, so a node that just turned ready is used within this time, not only after the
    ///     next <see cref="RefreshInterval"/>. Zero = every read re-reads.
    /// </summary>
    public TimeSpan MaxAge { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>
    ///     A node is <b>lost</b> (its running chunks are given up at once and it gets no new chunk) when the cluster
    ///     marks it unreachable or offline, or when its last heartbeat is older than this many of the cluster's heartbeat
    ///     intervals (at least <see cref="MinLostAfter"/>). Three intervals: a healthy node's heartbeat lands about once per interval
    ///     (the transcoder probes nodes in parallel, so a frozen node does not delay the others').
    /// </summary>
    public double LostAfterHeartbeats { get; set; } = 3;

    /// <summary> Lower bound of the lost rule's heartbeat age. </summary>
    public TimeSpan MinLostAfter { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>
    ///     How often the master probes every ready node that accepts playback chunks, in parallel
    ///     (<see cref="NodeChunkClient.ProbeAsync"/>) — so playback liveness does not ride the transcoder's 10 s heartbeat and its
    ///     30 s thresholds alone. Zero turns the probe off.
    /// </summary>
    public TimeSpan ProbeInterval { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary> How long one probe waits for an answer. </summary>
    public TimeSpan ProbeTimeout { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>
    ///     Unanswered probes in a row that make a node <b>suspect</b> (a refused connection does at once): it is
    ///     lost — its running chunks are produced elsewhere, it gets no chunk and admission counts none of its slots — until one
    ///     probe is answered. Two: one slow answer on a busy node never costs it its chunks.
    /// </summary>
    public int ProbeMisses { get; set; } = 2;

    /// <summary> Test seam: the clock (UTC). </summary>
    internal Func<DateTime>? Clock { get; set; }
}

/// <summary> A cluster node that advertises playback chunks, as the master last saw it. </summary>
/// <param name="NodeId"> The node's cluster id. </param>
/// <param name="Name"> Its display name (host name). </param>
/// <param name="Advertisement"> Its <c>capabilities.playback</c>. </param>
/// <param name="Compatible"> Same chunk protocol and compatibility id as this master (otherwise never placed on). </param>
/// <param name="LastHeartbeat"> Its last successful heartbeat (UTC). </param>
/// <param name="IpAddress"> Its address as the master registered it (the handshake's source address). </param>
/// <param name="Port"> Its HTTP port. </param>
/// <param name="Status"> Its batch status (an unreachable or offline node is never placed on). </param>
/// <param name="Suspect">
///     The master's playback liveness probe got no answer from it (<see cref="ClusterPlaybackDirectoryOptions.ProbeMisses"/>
///     probes in a row, or a refused connection): placed on and admitted like a stale node — not at all — until it answers again.
/// </param>
public sealed record ClusterPlaybackNode(string NodeId, string Name, NodePlaybackCapabilities Advertisement, bool Compatible, DateTime LastHeartbeat,
                                         string? IpAddress = null, int Port = 0, NodeStatus Status = NodeStatus.Online, bool Suspect = false);

/// <summary> The nodes that advertise playback chunks (placement reads it under the scheduler's lock: in-memory only). </summary>
public interface IClusterPlaybackNodeSource
{
    /// <summary> The advertising nodes as of the last refresh (compatible or not), ordered by node id. </summary>
    IReadOnlyList<ClusterPlaybackNode> Nodes { get; }

    /// <summary>
    ///     Raised (off the reader's locks) with a node's id when it is lost — unreachable, offline or silent for
    ///     several heartbeats — once per such episode. Placement gives up the node's running chunks and cools it down.
    /// </summary>
    event Action<string>? NodeLost
    {
        add { }
        remove { }
    }

    /// <summary>
    ///     Raised (off the reader's locks) with a lost node's id when it is back — heard from again, no longer
    ///     unreachable, offline or suspect. Placement ends its cool-down at once.
    /// </summary>
    event Action<string>? NodeRecovered
    {
        add { }
        remove { }
    }
}

/// <summary>
///     The master side of node capability advertising: while the media server is enabled, re-reads the cluster's
///     node registry every heartbeat interval, keeps the nodes that advertise playback chunks, and records each node's encoder
///     self-tests in this master's <see cref="PlaybackEncoderRegistry"/> per (node, signature)
///     (<see cref="PlaybackEncoderRegistry.RecordNode"/>). Placement reads <see cref="Nodes"/>. A node that leaves or
///     stops advertising is forgotten. Nothing runs while the media server is off.
/// </summary>
public sealed class ClusterPlaybackNodeDirectory : MediaServerBackgroundService, IClusterPlaybackNodeSource
{
    private readonly IClusterPlaybackHost _host;
    private readonly PlaybackEncoderRegistry _registry;
    private readonly ClusterPlaybackDirectoryOptions _options;
    private readonly ILogger<ClusterPlaybackNodeDirectory>? _logger;
    private readonly object _gate = new();
    private readonly object _refresh = new();
    private readonly HashSet<string> _lost = new(StringComparer.Ordinal);
    private readonly ClusterPlaybackHttp? _http;
    private readonly Dictionary<string, int> _misses = new(StringComparer.Ordinal);       // under _gate
    private readonly HashSet<string> _suspect = new(StringComparer.Ordinal);              // under _gate
    private Dictionary<string, ClusterPlaybackNode> _nodes = new(StringComparer.Ordinal);
    private IReadOnlyList<ClusterPlaybackNode> _snapshot = [];
    private long _refreshedAt;                                        // Environment.TickCount64 of the last refresh; 0 = never

    /// <summary> Creates the directory (DI). </summary>
    /// <param name="feature"> The media server switch. </param>
    /// <param name="host"> The cluster. </param>
    /// <param name="registry"> This master's encoder registry. </param>
    /// <param name="options"> Tunables. </param>
    /// <param name="logger"> Logger. </param>
    /// <param name="http"> The node chunk client the liveness probe uses; null = no probe. </param>
    public ClusterPlaybackNodeDirectory(MediaServerFeature feature, IClusterPlaybackHost host, PlaybackEncoderRegistry registry,
                                        ClusterPlaybackDirectoryOptions options, ILogger<ClusterPlaybackNodeDirectory>? logger = null,
                                        ClusterPlaybackHttp? http = null)
        : base(feature)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(options);
        _host     = host;
        _registry = registry;
        _options  = options;
        _logger   = logger;
        _http     = http;
    }

    /// <summary>
    ///     Nodes advertising playback chunks (compatible or not). While the media server runs, a snapshot older than
    ///     <see cref="ClusterPlaybackDirectoryOptions.MaxAge"/> is re-read first (one reader re-reads, the others get the snapshot
    ///     they would have had), so placement and admission never wait for the next background refresh.
    /// </summary>
    public IReadOnlyList<ClusterPlaybackNode> Nodes
    {
        get
        {
            if (Feature.IsEnabled && Stale && Monitor.TryEnter(_refresh))
            {
                try { if (Stale) RefreshLocked(); }
                finally { Monitor.Exit(_refresh); }
            }
            lock (_gate) return _snapshot;
        }
    }

    /// <inheritdoc/>
    public event Action<string>? NodeLost;

    /// <inheritdoc/>
    public event Action<string>? NodeRecovered;

    private bool Stale
    {
        get
        {
            var at = Interlocked.Read(ref _refreshedAt);
            return at == 0 || Environment.TickCount64 - at >= (long)_options.MaxAge.TotalMilliseconds;
        }
    }

    private DateTime Now => _options.Clock?.Invoke() ?? DateTime.UtcNow;

    /// <inheritdoc/>
    protected override async Task RunWhileEnabledAsync(CancellationToken cancellationToken)
    {
        var probing = _http != null && _options.ProbeInterval > TimeSpan.Zero ? ProbeLoopAsync(cancellationToken) : Task.CompletedTask;
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                Refresh();
                await Task.Delay(_options.RefreshInterval, cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            try { await probing.ConfigureAwait(false); }
            catch (OperationCanceledException) { /* stopping */ }
        }
    }

    /******************************************************************
     *  Liveness probe
     ******************************************************************/

    private async Task ProbeLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try { await ProbeOnceAsync(cancellationToken).ConfigureAwait(false); }
            catch (Exception ex) when (ex is not OperationCanceledException) { _logger?.LogDebug(ex, "Cluster playback: a liveness probe round failed"); }
            await Task.Delay(_options.ProbeInterval, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    ///     One probe round (the loop; tests call it directly): every compatible, ready node that accepts chunks and that the cluster
    ///     does not already mark unreachable or offline is asked in parallel whether it answers. A node that misses
    ///     <see cref="ClusterPlaybackDirectoryOptions.ProbeMisses"/> rounds in a row, or refuses the connection, becomes suspect; one
    ///     answer clears it. A change re-reads the registry at once, which raises <see cref="NodeLost"/> or <see cref="NodeRecovered"/>.
    /// </summary>
    /// <param name="cancellationToken"> Stops the round. </param>
    internal async Task ProbeOnceAsync(CancellationToken cancellationToken)
    {
        if (_http == null) return;
        var useHttps = _host.Config.UseHttps;
        var targets = Nodes.Where(n => n.Compatible && n.Advertisement is { AcceptsChunks: true, State: NodePlaybackStates.Ready }
                                       && n.Status is not (NodeStatus.Unreachable or NodeStatus.Offline) && !string.IsNullOrEmpty(n.IpAddress) && n.Port > 0)
                           .ToList();
        var results = await Task.WhenAll(targets.Select(async node =>
        {
            var url = new UriBuilder(useHttps ? Uri.UriSchemeHttps : Uri.UriSchemeHttp, node.IpAddress, node.Port).Uri;
            try { return (node.NodeId, Result: await _http.For(url).ProbeAsync(_options.ProbeTimeout, cancellationToken).ConfigureAwait(false)); }
            catch (Exception ex) when (ex is not OperationCanceledException) { return (node.NodeId, Result: (Answered: false, Refused: false)); }
        })).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        var changed = new List<(string NodeId, bool Suspect)>();
        lock (_gate)
        {
            var probed = targets.Select(n => n.NodeId).ToHashSet(StringComparer.Ordinal);
            foreach (var id in _suspect.Where(id => !probed.Contains(id)).ToList())
            {
                // No longer probed (the cluster marks it unreachable, it stopped advertising, it left): the cluster's rule decides.
                _suspect.Remove(id);
                _misses.Remove(id);
                changed.Add((id, false));
            }
            foreach (var id in _misses.Keys.Where(id => !probed.Contains(id)).ToList()) _misses.Remove(id);
            foreach (var (id, (answered, refused)) in results)
            {
                if (answered)
                {
                    _misses.Remove(id);
                    if (_suspect.Remove(id)) changed.Add((id, false));
                    continue;
                }
                var misses = _misses[id] = _misses.GetValueOrDefault(id) + 1;
                if ((refused || misses >= Math.Max(1, _options.ProbeMisses)) && _suspect.Add(id)) changed.Add((id, true));
            }
        }
        if (changed.Count == 0) return;
        foreach (var (id, suspect) in changed)
            _logger?.LogInformation(suspect ? "Cluster playback: node {NodeId} does not answer; its chunks are produced elsewhere"
                                            : "Cluster playback: node {NodeId} answers again", id);
        Refresh();
    }

    /// <summary>
    ///     Re-reads the node registry once (the background loop, stale readers; tests call it directly). Never throws. Every
    ///     refresh runs under the same <c>_refresh</c> monitor the readers take, so two refreshes never overlap — an older read
    ///     published after a newer one would forget a lost node and raise <see cref="NodeLost"/> twice for one episode.
    /// </summary>
    public void Refresh()
    {
        lock (_refresh) RefreshLocked();
    }

    private void RefreshLocked()
    {
        try
        {
            var config = _host.Config;
            var self = config.NodeId;
            var now = Now;
            var lostAfter = TimeSpan.FromSeconds(Math.Max(_options.MinLostAfter.TotalSeconds, _options.LostAfterHeartbeats * Math.Max(1, config.HeartbeatIntervalSeconds)));
            var seen = new Dictionary<string, ClusterPlaybackNode>(StringComparer.Ordinal);
            var lost = new List<string>();
            foreach (var node in _host.Nodes)
            {
                if (node == null || string.IsNullOrEmpty(node.NodeId) || node.NodeId == self) continue;
                if (node.Capabilities?.Playback is not { AcceptsChunks: true } advert) continue;
                var compatible = advert.ProtocolVersion == ClusterPlaybackProtocol.Version
                                 && string.Equals(advert.CompatibilityId, ClusterPlaybackProtocol.CompatibilityId, StringComparison.Ordinal);
                bool suspect;
                lock (_gate) suspect = _suspect.Contains(node.NodeId);
                seen[node.NodeId] = new ClusterPlaybackNode(node.NodeId, node.Hostname, advert, compatible, node.LastHeartbeat, node.IpAddress, node.Port, node.Status,
                                                            suspect);
                if (!compatible) continue;
                if (node.Status is NodeStatus.Unreachable or NodeStatus.Offline || suspect || now - node.LastHeartbeat > lostAfter) lost.Add(node.NodeId);
                foreach (var encoder in advert.Encoders ?? [])
                {
                    if (encoder == null || string.IsNullOrEmpty(encoder.SignatureId) || encoder.TestedAt == default) continue;
                    // Only a changed verdict is news (the same result arrives with every heartbeat and handshake).
                    if (_registry.RecordNode(node.NodeId, new EncoderSelfTest(encoder.SignatureId, encoder.Encoder, encoder.Usable, encoder.ForcedIdrReliable,
                                                                             encoder.InitStable, encoder.CodecString, null, encoder.TestedAt, 0, encoder.Transient)))
                        _logger?.LogInformation("Cluster playback: node {Node} encoder {Encoder}: usable {Usable}, forced IDRs reliable {Reliable}, init stable {Stable}",
                                                node.Hostname, encoder.Encoder, encoder.Usable, encoder.ForcedIdrReliable, encoder.InitStable);
                }
            }
            List<string> gone;
            List<string> newlyLost;
            List<string> recovered;
            lock (_gate)
            {
                gone      = _nodes.Keys.Where(id => !seen.TryGetValue(id, out var current) || !current.Compatible).ToList();
                _nodes    = seen;
                _snapshot = seen.Values.OrderBy(n => n.NodeId, StringComparer.Ordinal).ToList();
                newlyLost = lost.Where(id => !_lost.Contains(id)).ToList();
                // A lost node heard from again (still advertising, compatible) is back.
                recovered = _lost.Where(id => !lost.Contains(id) && seen.TryGetValue(id, out var back) && back.Compatible).ToList();
                _lost.Clear();
                _lost.UnionWith(lost);
            }
            Interlocked.Exchange(ref _refreshedAt, Environment.TickCount64);
            foreach (var id in gone) _registry.ForgetNode(id);
            if (newlyLost.Count > 0 && NodeLost is { } handler)
            {
                // Off the reader's locks (a refresh may run inside placement or the scheduler): handlers cancel running chunks.
                _ = Task.Run(() =>
                {
                    foreach (var id in newlyLost)
                    {
                        try { handler(id); }
                        catch (Exception ex) { _logger?.LogDebug(ex, "Cluster playback: a node-lost handler failed"); }
                    }
                });
            }
            if (recovered.Count > 0 && NodeRecovered is { } back)
            {
                _ = Task.Run(() =>
                {
                    foreach (var id in recovered)
                    {
                        try { back(id); }
                        catch (Exception ex) { _logger?.LogDebug(ex, "Cluster playback: a node-recovered handler failed"); }
                    }
                });
            }
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Cluster playback: reading the node registry failed");
        }
    }
}
