using Snacks.Models;
using Snacks.Services;

namespace Snacks.MediaServer.Realtime.Node;

/// <summary>
///     What cluster playback needs from the transcoder's cluster: the cluster configuration (role, secret, the node's
///     playback settings), when it changes, this host's detected devices, the master's node registry and the work directory.
///     Abstracted so the node runtime and its tests never construct the full <see cref="ClusterService"/> graph.
/// </summary>
public interface IClusterPlaybackHost
{
    /// <summary> The current cluster configuration (never null). </summary>
    ClusterConfig Config { get; }

    /// <summary> Raised after the cluster configuration was loaded at startup and after every save. Handlers must not throw. </summary>
    event Action? ConfigApplied;

    /// <summary> This host's detected encode devices (the transcoder's hardware detection; may be empty early on). </summary>
    IReadOnlyList<HardwareDevice> LocalDevices { get; }

    /// <summary> The cluster nodes this instance tracks (on the master: every worker). </summary>
    IReadOnlyCollection<ClusterNode> Nodes { get; }

    /// <summary> The work directory (<c>SNACKS_WORK_DIR</c>). </summary>
    string WorkDirectory { get; }

    /// <summary>
    ///     On a node: the base URL of the master it talks to (<c>ClusterService.ResolveMasterUrl</c> — the configured master
    ///     URL, else the discovered master), or null. The media-source URL of a chunk is built from it, so the master never
    ///     names a host for the node's ffmpeg to fetch.
    /// </summary>
    string? MasterUrl { get; }

    /// <summary>
    ///     On the master: whether chunks sent to <paramref name="nodeId"/> may name the source on shared storage — the
    ///     batch dispatcher's rule: shared storage on for the cluster and not disabled for that node (<c>DisableSharedStorage</c>).
    ///     The node still validates the path against its own allowlist.
    /// </summary>
    /// <param name="nodeId"> The node's cluster id. </param>
    bool OffersSharedStorageTo(string nodeId) => Config.SharedStorageEnabled;
}

/// <summary>
///     <see cref="IClusterPlaybackHost"/> over the transcoder's <see cref="ClusterService"/>, <see cref="TranscodingService"/>
///     and <see cref="FileService"/>, resolved <b>lazily</b> (like <see cref="ClusterServiceRoleSource"/>): resolving
///     <see cref="ClusterService"/> while the transcoder graph is being built would close the cycle ClusterService →
///     TranscodingService → IBatchProcessPriority → … that once hung startup.
/// </summary>
public sealed class ClusterServicePlaybackHost : IClusterPlaybackHost, IDisposable
{
    private static readonly ClusterConfig Standalone = new();
    private readonly TranscoderServices _transcoder;
    private int _subscribed;

    /// <summary> Creates the host view; resolves the transcoder services only on first use. </summary>
    /// <param name="transcoder"> The transcoder's services, resolved on first use (<see cref="TranscoderServices"/>). </param>
    /// <remarks>
    ///     A host that composes the module without the cluster (tests) has no <see cref="ClusterService"/>: it then reads as a
    ///     standalone instance with no nodes and no devices, so nothing cluster-related runs.
    /// </remarks>
    public ClusterServicePlaybackHost(TranscoderServices transcoder)
    {
        ArgumentNullException.ThrowIfNull(transcoder);
        _transcoder = transcoder;
    }

    /// <inheritdoc/>
    /// <remarks> On a node, with the master's playback settings for it laid over (<see cref="ClusterService.GetPlaybackConfig"/>). </remarks>
    public ClusterConfig Config => Cluster?.GetPlaybackConfig() ?? Standalone;

    /// <inheritdoc/>
    public event Action? ConfigApplied
    {
        add
        {
            _ = Cluster;                                               // subscribe to the cluster service on first use
            _configApplied += value;
        }
        remove => _configApplied -= value;
    }

    private Action? _configApplied;

    /// <inheritdoc/>
    public IReadOnlyList<HardwareDevice> LocalDevices => _transcoder.Transcoding?.GetDetectedDevices() ?? [];

    /// <inheritdoc/>
    public IReadOnlyCollection<ClusterNode> Nodes => Cluster?.GetNodes() ?? [];

    /// <inheritdoc/>
    public string WorkDirectory => _transcoder.Files.GetWorkingDirectory();

    /// <inheritdoc/>
    public string? MasterUrl => Cluster?.ResolveMasterUrl();

    /// <inheritdoc/>
    public bool OffersSharedStorageTo(string nodeId)
        => Config.SharedStorageEnabled && Cluster?.GetNodeSettings(nodeId)?.DisableSharedStorage != true;

    private ClusterService? Cluster
    {
        get
        {
            var cluster = _transcoder.Cluster;
            if (cluster != null && Interlocked.Exchange(ref _subscribed, 1) == 0)
            {
                cluster.ConfigApplied += OnConfigApplied;
                cluster.PlaybackConfigChanged += OnConfigApplied;      // the master changed this node's playback settings
            }
            return cluster;
        }
    }

    private void OnConfigApplied() => _configApplied?.Invoke();

    /// <summary> Unsubscribes from the cluster service. </summary>
    public void Dispose()
    {
        if (Volatile.Read(ref _subscribed) == 1 && _transcoder.Cluster is { } cluster)
        {
            cluster.ConfigApplied -= OnConfigApplied;
            cluster.PlaybackConfigChanged -= OnConfigApplied;
        }
    }
}
