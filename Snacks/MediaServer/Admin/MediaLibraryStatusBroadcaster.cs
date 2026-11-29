using System.Threading.Channels;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Hosting;
using Snacks.Hubs;
using Snacks.MediaServer.Events;
using Snacks.MediaServer.Library;

namespace Snacks.MediaServer.Admin;

/// <summary>
///     Pushes live library activity to open control-panel tabs over the existing SignalR hub as
///     <c>MediaServerLibraryStatus { libraryId, state, startedAt, completedAt, folder, counts }</c> — the in-memory
///     part of the status (no database work). Sources: <see cref="LibraryStatusService.Changed"/> (scan start,
///     per-batch progress, probing, finish) and <see cref="LibraryChangeNotifier.Changed"/> (committed catalog
///     changes, so item counts refresh). Both fire per batch, so events are coalesced per library and sent at
///     most once per <see cref="Throttle"/>; the Libraries page refetches the library's counts after an event.
///     Subscribers never block the publishers: handlers only post the library id to a bounded channel.
/// </summary>
public sealed class MediaLibraryStatusBroadcaster : BackgroundService
{
    /// <summary> SignalR event name (listed in <c>signalr-client.js</c> <c>KNOWN_EVENTS</c>). </summary>
    public const string EventName = "MediaServerLibraryStatus";

    /// <summary> Coalescing window per push. </summary>
    public static readonly TimeSpan Throttle = TimeSpan.FromMilliseconds(500);

    private readonly LibraryStatusService        _status;
    private readonly LibraryChangeNotifier       _notifier;
    private readonly IHubContext<TranscodingHub> _hub;
    private readonly Channel<int> _changes = Channel.CreateBounded<int>(new BoundedChannelOptions(4096)
    {
        FullMode     = BoundedChannelFullMode.DropWrite,
        SingleReader = true,
    });

    /// <summary> Creates the broadcaster. </summary>
    public MediaLibraryStatusBroadcaster(LibraryStatusService status, LibraryChangeNotifier notifier, IHubContext<TranscodingHub> hub)
    {
        ArgumentNullException.ThrowIfNull(status);
        ArgumentNullException.ThrowIfNull(notifier);
        ArgumentNullException.ThrowIfNull(hub);
        _status   = status;
        _notifier = notifier;
        _hub      = hub;
    }

    /// <inheritdoc/>
    public override Task StartAsync(CancellationToken cancellationToken)
    {
        _status.Changed   += OnStatusChanged;
        _notifier.Changed += OnLibraryChanged;
        return base.StartAsync(cancellationToken);
    }

    /// <inheritdoc/>
    public override Task StopAsync(CancellationToken cancellationToken)
    {
        _status.Changed   -= OnStatusChanged;
        _notifier.Changed -= OnLibraryChanged;
        return base.StopAsync(cancellationToken);
    }

    /// <inheritdoc/>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var reader  = _changes.Reader;
        var pending = new HashSet<int>();
        try
        {
            while (await reader.WaitToReadAsync(stoppingToken))
            {
                await Task.Delay(Throttle, stoppingToken);
                while (reader.TryRead(out var libraryId)) pending.Add(libraryId);
                foreach (var libraryId in pending) await SendAsync(libraryId, stoppingToken);
                pending.Clear();
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Host shutdown.
        }
    }

    /// <summary> The payload pushed for a library (in-memory status only). </summary>
    /// <param name="status"> The library's status. </param>
    public static object Payload(LibraryStatus status)
    {
        ArgumentNullException.ThrowIfNull(status);
        return new
        {
            libraryId   = status.LibraryId,
            state       = LibraryAdminViews.StateName(status.State),
            startedAt   = LibraryAdminViews.Utc(status.StartedAt),
            completedAt = LibraryAdminViews.Utc(status.CompletedAt),
            folder      = status.Folder,
            counts      = status.Counts,
        };
    }

    private async Task SendAsync(int libraryId, CancellationToken cancellationToken)
    {
        try
        {
            await _hub.Clients.All.SendAsync(EventName, Payload(_status.Get(libraryId)), cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.Debug(ex, "Media server: broadcasting the status of library {LibraryId} failed", libraryId);
        }
    }

    private void OnStatusChanged(int libraryId) => _changes.Writer.TryWrite(libraryId);

    private void OnLibraryChanged(LibraryChange change) => _changes.Writer.TryWrite(change.LibraryId);
}
