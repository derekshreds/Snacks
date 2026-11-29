using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Snacks.Services;
using Snacks.Services.Cluster;

namespace Snacks.MediaServer.Realtime.Node;

/// <summary>
///     Registration of the node side of cluster playback. <c>Program.cs</c> calls
///     <see cref="AddClusterPlaybackNode"/> on its own line — <b>not</b> through <c>AddSnacksMediaServer()</c> — and after
///     <c>ClusterService</c>'s hosted-service registration, so the node runtime starts once the cluster configuration is
///     loaded. Everything here is inert until the node playback gate opens (<see cref="NodePlaybackGate"/>); none of it needs
///     the media server switch, <c>mediaserver.db</c> or <c>MediaServerDbContext</c>.
/// </summary>
public static class ClusterPlaybackNodeRegistration
{
    /// <summary> Registers the node side of cluster playback. </summary>
    /// <param name="services"> The service collection. </param>
    public static IServiceCollection AddClusterPlaybackNode(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        // Idempotent: the hosted services are registered once however often this is called.
        if (services.Any(d => d.ServiceType == typeof(NodePlaybackRuntime))) return services;
        services.TryAddSingleton<ClusterPlaybackAdvertisement>();
        services.TryAddSingleton<NodePlaybackActivity>();
        services.TryAddSingleton<NodePlaybackOptions>();
        services.TryAddSingleton<TranscoderServices>();
        services.TryAddSingleton<IClusterPlaybackHost, ClusterServicePlaybackHost>();
        services.TryAddSingleton<FfmpegCapabilityService>();
        // The ffmpeg/ffprobe every module spawner runs (the transcoder's resolution).
        services.TryAddSingleton<Playback.Ffmpeg.IPlaybackBinaries>(Playback.Ffmpeg.PlaybackBinaries.Default);
        services.TryAddSingleton<NodePlaybackRuntime>();
        services.AddHostedService(sp => sp.GetRequiredService<NodePlaybackRuntime>());
        // The chunk executor behind api/cluster/media-chunks; started after the runtime so it sees the gate open.
        services.TryAddSingleton<NodeChunkOptions>();
        services.TryAddSingleton<NodeChunkService>();
        services.AddHostedService(sp => sp.GetRequiredService<NodeChunkService>());
        return services;
    }
}

/// <summary>
///     Marks a cluster-playback endpoint: node routes (<c>api/cluster/media-chunks/…</c>, <see cref="NodePlaybackEndpointAttribute"/>)
///     and the master's media-source route. The media server's endpoint-metadata test accepts such a controller in
///     <c>Snacks.MediaServer</c> in place of <c>[PlayerEndpoint]</c>/<c>[MediaServerAdmin]</c>; it must also be behind
///     <c>ClusterAuthFilter</c> (node routes) or authorize by capability token (media source).
/// </summary>
public interface IClusterPlaybackEndpointMetadata
{
}

/// <summary>
///     The node playback gate on a node route (the <c>api/cluster/media-chunks</c> controller): while the gate is closed
///     every request answers a plain <c>404</c> — like the media server's disabled gate, and before the cluster secret is even
///     checked (it runs ahead of <c>ClusterAuthFilter</c>), so a closed node does not reveal the routes. Combine with
///     <c>[ServiceFilter(typeof(ClusterAuthFilter))]</c>.
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, AllowMultiple = false, Inherited = true)]
public sealed class NodePlaybackEndpointAttribute : Attribute, IAuthorizationFilter, IOrderedFilter, IClusterPlaybackEndpointMetadata
{
    /// <summary> Runs before the other authorization filters (<c>ClusterAuthFilter</c>'s <c>ServiceFilter</c> has order 0). </summary>
    public int Order => -1000;

    /// <summary> Answers 404 while the node playback gate is closed. </summary>
    /// <param name="context"> The authorization context. </param>
    public void OnAuthorization(AuthorizationFilterContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var runtime = context.HttpContext.RequestServices.GetService<NodePlaybackRuntime>();
        if (runtime is not { IsOpen: true }) context.Result = new NotFoundResult();
    }
}
