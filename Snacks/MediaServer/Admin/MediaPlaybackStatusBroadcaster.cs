using System.Threading.Channels;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Hosting;
using Snacks.Hubs;
using Snacks.MediaServer.Playback.Sessions;

namespace Snacks.MediaServer.Admin;

/// <summary>
///     Tells open control-panel tabs that playback sessions started or ended, over the existing SignalR hub, as
///     <c>MediaServerPlaybackStatus { sessions, created, ended }</c> (live count and the totals since start — no titles, no
///     profiles). The "Now playing" and "History" pages refetch on it; while sessions exist, "Now playing" also polls
///     <c>GET /api/media-server/sessions</c> for the figures that change every second (position, speed, buffer), and only while
///     the page is open and visible — so a tab that shows another page costs one tiny event per start/end, never a stream
///     of session snapshots. Sources: <see cref="PlaybackSessionManager.Registered"/> and
///     <see cref="PlaybackSessionManager.Finished"/> (after the history row is written). Events are coalesced: at most one
///     push per <see cref="Throttle"/>. Subscribers never block the session manager: handlers only post to a bounded channel.
///     With the media server off no session exists, so nothing is ever sent.
/// </summary>
public sealed class MediaPlaybackStatusBroadcaster : BackgroundService
{
    /// <summary> SignalR event name (listed in <c>signalr-client.js</c> <c>KNOWN_EVENTS</c>). </summary>
    public const string EventName = "MediaServerPlaybackStatus";

    /// <summary> Coalescing window per push. </summary>
    public static readonly TimeSpan Throttle = TimeSpan.FromMilliseconds(500);

    private readonly PlaybackSessionManager      _sessions;
    private readonly IHubContext<TranscodingHub> _hub;
    private readonly Playback.Music.MusicListeningTracker? _music;
    private readonly Channel<bool> _changes = Channel.CreateBounded<bool>(new BoundedChannelOptions(64)
    {
        FullMode     = BoundedChannelFullMode.DropWrite,
        SingleReader = true,
    });

    /// <summary> Creates the broadcaster. </summary>
    /// <param name="sessions"> Playback sessions. </param>
    /// <param name="hub"> The control panel's SignalR hub. </param>
    /// <param name="music"> Music streams (a track starting or ending on a device is announced too). </param>
    public MediaPlaybackStatusBroadcaster(PlaybackSessionManager sessions, IHubContext<TranscodingHub> hub, Playback.Music.MusicListeningTracker? music = null)
    {
        ArgumentNullException.ThrowIfNull(sessions);
        ArgumentNullException.ThrowIfNull(hub);
        _sessions = sessions;
        _hub      = hub;
        _music    = music;
    }

    /// <inheritdoc/>
    public override Task StartAsync(CancellationToken cancellationToken)
    {
        _sessions.Registered += OnRegistered;
        _sessions.Finished   += OnFinished;
        if (_music != null) _music.Changed += OnMusicChanged;
        return base.StartAsync(cancellationToken);
    }

    /// <inheritdoc/>
    public override Task StopAsync(CancellationToken cancellationToken)
    {
        _sessions.Registered -= OnRegistered;
        _sessions.Finished   -= OnFinished;
        if (_music != null) _music.Changed -= OnMusicChanged;
        return base.StopAsync(cancellationToken);
    }

    /// <inheritdoc/>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var reader = _changes.Reader;
        try
        {
            while (await reader.WaitToReadAsync(stoppingToken))
            {
                await Task.Delay(Throttle, stoppingToken);
                while (reader.TryRead(out _)) { }
                await SendAsync(stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Host shutdown.
        }
    }

    /// <summary> The payload: live sessions and the totals since the server started (counts only). </summary>
    /// <param name="sessions"> Playback sessions. </param>
    public static object Payload(PlaybackSessionManager sessions)
    {
        ArgumentNullException.ThrowIfNull(sessions);
        var (created, ended) = sessions.Totals;
        return new { sessions = sessions.Count, created, ended };
    }

    private async Task SendAsync(CancellationToken cancellationToken)
    {
        try
        {
            await _hub.Clients.All.SendAsync(EventName, Payload(_sessions), cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.Debug(ex, "Media server: broadcasting the playback status failed");
        }
    }

    private void OnRegistered(PlaybackSession session) => _changes.Writer.TryWrite(true);

    private void OnFinished(EndedPlaybackSession ended) => _changes.Writer.TryWrite(true);

    private void OnMusicChanged() => _changes.Writer.TryWrite(true);
}
