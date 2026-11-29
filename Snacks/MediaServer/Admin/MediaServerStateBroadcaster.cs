using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Hosting;
using Snacks.Hubs;

namespace Snacks.MediaServer.Admin;

/// <summary>
///     Pushes media-server state changes to open control-panel tabs over the existing SignalR hub
///     (<c>MediaServerStateChanged { state, enabled }</c>), so the Media Server nav menu and the
///     Settings tab follow a toggle made elsewhere (another tab, a cluster role change, a failed
///     enable) without a reload.
/// </summary>
public sealed class MediaServerStateBroadcaster : IHostedService
{
    private readonly MediaServerFeature           _feature;
    private readonly IHubContext<TranscodingHub>  _hub;

    /// <summary> Creates the broadcaster. </summary>
    public MediaServerStateBroadcaster(MediaServerFeature feature, IHubContext<TranscodingHub> hub)
    {
        ArgumentNullException.ThrowIfNull(feature);
        ArgumentNullException.ThrowIfNull(hub);
        _feature = feature;
        _hub     = hub;
    }

    /// <inheritdoc/>
    public Task StartAsync(CancellationToken cancellationToken)
    {
        _feature.StateChanged += OnStateChanged;
        return Task.CompletedTask;
    }

    /// <inheritdoc/>
    public Task StopAsync(CancellationToken cancellationToken)
    {
        _feature.StateChanged -= OnStateChanged;
        return Task.CompletedTask;
    }

    private void OnStateChanged(object? sender, MediaServerStateChangedEventArgs e)
    {
        var payload = new { state = e.Current.ToString().ToLowerInvariant(), enabled = e.Current == MediaServerState.On };
        _ = _hub.Clients.All.SendAsync("MediaServerStateChanged", payload).ContinueWith(
            t => Log.Debug(t.Exception, "Media server: broadcasting the state change failed"),
            TaskContinuationOptions.OnlyOnFaulted);
    }
}
