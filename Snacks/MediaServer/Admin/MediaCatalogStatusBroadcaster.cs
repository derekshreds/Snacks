using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Hosting;
using Snacks.Hubs;
using Snacks.MediaServer.Catalog.Matching;

namespace Snacks.MediaServer.Admin;

/// <summary>
///     Pushes the matcher's live progress to open control-panel tabs over the existing SignalR hub as
///     <c>MediaServerCatalogStatus</c> (<see cref="CatalogAdminViews.Matcher"/>: state, provider, current title, counters,
///     retry time) — the in-memory snapshot only, no database work. <see cref="CatalogMatchStatus.Changed"/> fires per
///     item, so pushes are coalesced to at most one per <see cref="Throttle"/>. The Catalog page refetches its list after
///     a library change (<c>MediaServerLibraryStatus</c>).
/// </summary>
public sealed class MediaCatalogStatusBroadcaster : BackgroundService
{
    /// <summary> SignalR event name (listed in <c>signalr-client.js</c> <c>KNOWN_EVENTS</c>). </summary>
    public const string EventName = "MediaServerCatalogStatus";

    /// <summary> Coalescing window per push. </summary>
    public static readonly TimeSpan Throttle = TimeSpan.FromMilliseconds(500);

    private readonly CatalogMatchStatus _status;
    private readonly IHubContext<TranscodingHub> _hub;
    private readonly SemaphoreSlim _changed = new(0, 1);

    /// <summary> Creates the broadcaster. </summary>
    public MediaCatalogStatusBroadcaster(CatalogMatchStatus status, IHubContext<TranscodingHub> hub)
    {
        ArgumentNullException.ThrowIfNull(status);
        ArgumentNullException.ThrowIfNull(hub);
        _status = status;
        _hub    = hub;
    }

    /// <inheritdoc/>
    public override Task StartAsync(CancellationToken cancellationToken)
    {
        _status.Changed += OnChanged;
        return base.StartAsync(cancellationToken);
    }

    /// <inheritdoc/>
    public override Task StopAsync(CancellationToken cancellationToken)
    {
        _status.Changed -= OnChanged;
        return base.StopAsync(cancellationToken);
    }

    /// <inheritdoc/>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                await _changed.WaitAsync(stoppingToken);
                await Task.Delay(Throttle, stoppingToken);
                try
                {
                    await _hub.Clients.All.SendAsync(EventName, CatalogAdminViews.Matcher(_status.Current), stoppingToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    Log.Debug(ex, "Media server: broadcasting the matcher status failed");
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Host shutdown.
        }
    }

    private void OnChanged()
    {
        try { _changed.Release(); } catch (SemaphoreFullException) { /* a push is already pending */ }
    }
}
