using Snacks.Services;

namespace Snacks.MediaServer;

/// <summary>
///     The cluster role as far as the media server cares: worker nodes never run it. Abstracted
///     so the feature (and its tests) does not depend on the full <see cref="ClusterService"/> graph.
/// </summary>
public interface IClusterRoleSource
{
    /// <summary> Whether this instance currently runs as a cluster worker node. </summary>
    bool IsNodeMode { get; }

    /// <summary> Raised after the cluster configuration was loaded or changed (role may differ). </summary>
    event Action? RoleChanged;
}

/// <summary>
///     <see cref="IClusterRoleSource"/> backed by the transcoder's <see cref="ClusterService"/>.
///     <para>
///         <see cref="ClusterService"/> is resolved <b>lazily</b>, on the first <see cref="IsNodeMode"/> read
///         (<see cref="MediaServerFeature.InitializeAsync"/> at startup, after the cluster configuration is
///         loaded), and <see cref="ClusterService.ConfigApplied"/> is subscribed then. Resolving it in the
///         constructor would close a dependency cycle: <see cref="ClusterService"/> → <see cref="TranscodingService"/>
///         → <see cref="IMediaFileEvents"/> and <see cref="IPlaybackLeaseRegistry"/>, which the module
///         implements on top of <see cref="MediaServerFeature"/> → this role source → <see cref="ClusterService"/>.
///         That cycle hung the real app at startup. The lazy resolution is <see cref="TranscoderServices"/>'s.
///     </para>
/// </summary>
public sealed class ClusterServiceRoleSource : IClusterRoleSource, IDisposable
{
    private readonly TranscoderServices _transcoder;
    private int _subscribed;

    /// <summary> Creates the role source; resolves <see cref="ClusterService"/> only on first use. </summary>
    /// <param name="transcoder"> The transcoder's services, resolved on first use. </param>
    public ClusterServiceRoleSource(TranscoderServices transcoder)
    {
        ArgumentNullException.ThrowIfNull(transcoder);
        _transcoder = transcoder;
    }

    /// <inheritdoc/>
    public bool IsNodeMode => Cluster.IsNodeMode;

    /// <inheritdoc/>
    public event Action? RoleChanged;

    /// <summary> The cluster service, subscribed to <see cref="ClusterService.ConfigApplied"/> on first access. </summary>
    private ClusterService Cluster
    {
        get
        {
            var cluster = _transcoder.Cluster ?? throw new InvalidOperationException("No service for type 'Snacks.Services.ClusterService' has been registered.");
            if (Interlocked.Exchange(ref _subscribed, 1) == 0)
                cluster.ConfigApplied += OnConfigApplied;
            return cluster;
        }
    }

    private void OnConfigApplied() => RoleChanged?.Invoke();

    /// <summary> Unsubscribes from the cluster service. </summary>
    public void Dispose()
    {
        if (Volatile.Read(ref _subscribed) == 1 && _transcoder.Cluster is { } cluster) cluster.ConfigApplied -= OnConfigApplied;
    }
}
