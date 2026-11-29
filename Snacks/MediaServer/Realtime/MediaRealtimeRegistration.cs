using Microsoft.Extensions.DependencyInjection.Extensions;
using Snacks.MediaServer.Playback.Engine;
using Snacks.MediaServer.Playback.Sessions;
using Snacks.MediaServer.Realtime.Node;

namespace Snacks.MediaServer.Realtime;

/// <summary>
///     Registration of the Realtime area: the <b>master</b> side of cluster chunk dispatch. It runs only while the
///     media server is enabled. The node side — gate, self-tests, advertising, chunk executor — has its own registration
///     (<see cref="ClusterPlaybackNodeRegistration.AddClusterPlaybackNode"/>, called by <c>Program.cs</c> independently of
///     the module) and its own gate (cluster role + node setting + cluster secret), because the media server is always off
///     on nodes.
/// </summary>
public static class MediaRealtimeRegistration
{
    /// <summary> The service a removed singleton descriptor describes (its instance, factory or type). </summary>
    private static IChunkExecutor Resolve(IServiceProvider services, ServiceDescriptor descriptor)
        => (IChunkExecutor)(descriptor.ImplementationInstance
                            ?? descriptor.ImplementationFactory?.Invoke(services)
                            ?? ActivatorUtilities.CreateInstance(services, descriptor.ImplementationType!));

    /// <summary> Registers the Realtime area (the node directory; media-source tokens and the node client; placement and the remote executor). </summary>
    /// <param name="services"> The service collection. </param>
    public static IServiceCollection AddMediaRealtime(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton<IClusterPlaybackHost, ClusterServicePlaybackHost>();
        services.TryAddSingleton<ClusterPlaybackDirectoryOptions>();
        services.TryAddSingleton<ClusterPlaybackNodeDirectory>();
        services.AddHostedService(sp => sp.GetRequiredService<ClusterPlaybackNodeDirectory>());
        // Media-source capability tokens (GET|HEAD api/cluster/media-source/{token}) and the node chunk client.
        services.TryAddSingleton<MediaSourceTokenOptions>();
        services.TryAddSingleton<IMediaSourceCatalog, MediaServerSourceCatalog>();
        services.TryAddSingleton<ClusterMediaSourceTokens>();
        services.TryAddSingleton<ClusterPlaybackHttp>();
        // Placement (this host or a node, per chunk), the remote executor, cross-node admission and open rungs. The
        // engine's executor dispatches on each chunk's placement; this host's chunks still run on the LocalChunkExecutor.
        services.TryAddSingleton<ClusterChunkPlacementOptions>();
        services.TryAddSingleton<ClusterChunkPlacement>();
        services.TryAddSingleton<IChunkPlacement>(sp => sp.GetRequiredService<ClusterChunkPlacement>());
        services.TryAddSingleton<IRenditionProducers>(sp => sp.GetRequiredService<ClusterChunkPlacement>());
        services.TryAddSingleton<IPlaybackCapacitySource>(sp => sp.GetRequiredService<ClusterChunkPlacement>());
        // The node segment wait follows MediaServerSettings.ClusterNodeSegmentTimeoutSeconds (a host's own instance is kept).
        services.TryAddSingleton(sp => MediaServerTuning.Bind(new RemoteChunkExecutorOptions(), sp.GetService<MediaServerSettingsStore>()));
        services.TryAddSingleton<RemoteChunkExecutor>();
        // Decorates whatever executor is registered (the module's LocalChunkExecutor, or a host's own): chunks placed on a node go
        // to the remote executor, everything else to it, unchanged.
        var inner = services.LastOrDefault(d => d.ServiceType == typeof(IChunkExecutor));
        if (inner != null && inner.ImplementationType != typeof(PlacedChunkExecutor))
        {
            services.Remove(inner);
            services.AddSingleton<IChunkExecutor>(sp => new PlacedChunkExecutor(Resolve(sp, inner), sp.GetRequiredService<RemoteChunkExecutor>()));
        }
        return services;
    }
}
