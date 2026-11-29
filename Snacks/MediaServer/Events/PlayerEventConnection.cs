using System.Text;
using System.Threading.Channels;
using Snacks.MediaServer.Accounts;

namespace Snacks.MediaServer.Events;

/******************************************************************
 *  Wire Format
 ******************************************************************/

/// <summary> Event names of <c>GET /api/media/v1/events</c>. </summary>
public static class PlayerEventNames
{
    /// <summary> <c>{ libraryId, revision }</c> (+ <c>removed: true</c> when the library was deleted). </summary>
    public const string LibraryChanged = "library.changed";

    /// <summary> <c>{ ids: [≤200] }</c> or <c>{ all: true }</c>. </summary>
    public const string ItemsChanged = "items.changed";

    /// <summary> A <c>StateChange</c> of the connection's own profile. </summary>
    public const string UserStateChanged = "userState.changed";

    /// <summary> <c>{ sessionId, reason }</c> (playback sessions). </summary>
    public const string SessionEnded = "session.ended";

    /// <summary> <c>{ reason }</c>: the stream's access token stopped working; the stream closes after it. </summary>
    public const string AuthRevoked = "auth.revoked";

    /// <summary> <c>{}</c>: the media server was turned off; the stream closes after it. </summary>
    public const string ServerDisabled = "server.disabled";
}

/// <summary> Text frames of the event stream (UTF-8, <c>\n</c> line ends, one JSON line per <c>data:</c>). </summary>
public static class PlayerEventFrames
{
    /// <summary> First frame of every stream: makes the response headers and the stream visible to the client at once. </summary>
    public const string Open = ":ok\n\n";

    /// <summary> Keep-alive comment (every 25 s). </summary>
    public const string Ping = ":ping\n\n";

    /// <summary> <c>items.changed { all: true }</c> — also what an overflowing connection's pending events collapse into. </summary>
    public static string ItemsChangedAll { get; } = Event(PlayerEventNames.ItemsChanged, "{\"all\":true}");

    /// <summary> <c>server.disabled {}</c>. </summary>
    public static string ServerDisabled { get; } = Event(PlayerEventNames.ServerDisabled, "{}");

    /// <summary>
    ///     A re-check verdict meaning "end the stream without a frame" (the access token is about to expire or was replaced
    ///     by a newer one of the same profile, or the client lost the right to connect from where it is): the client
    ///     reconnects with its current token and gets a fresh stream or the gate's answer. Never written to the wire.
    /// </summary>
    public const string SilentClose = "";

    /// <summary> One named event. </summary>
    /// <param name="name"> Event name (<see cref="PlayerEventNames"/>). </param>
    /// <param name="json"> Compact JSON (no raw line breaks — JSON escapes them). </param>
    public static string Event(string name, string json) => $"event: {name}\ndata: {json}\n\n";
}

/******************************************************************
 *  Connection
 ******************************************************************/

/// <summary>
///     One open <c>GET /api/media/v1/events</c> stream: the profile, device, viewing policy and bearer it was opened with,
///     and a bounded mailbox the hub posts pre-rendered frames into. Posting never blocks: when the client stops reading
///     and the mailbox is full, everything pending (and everything posted until the writer catches up) collapses into one
///     <c>items.changed { all: true }</c> — the client then revalidates every cached view, user state included. A terminal
///     frame (<c>auth.revoked</c>, <c>server.disabled</c>) bypasses the mailbox, discards what is pending and ends the
///     stream after it is written. The writer loop (<see cref="RunAsync"/>) also writes a <c>:ping</c> on a timer and
///     re-checks the credential with every ping and whenever the hub asks (a credential change).
/// </summary>
public sealed class PlayerEventConnection
{
    private readonly object        _sync = new();
    private readonly Queue<string> _frames = new();
    private readonly Queue<string> _survivors = new();
    private readonly Channel<bool> _wake = Channel.CreateBounded<bool>(
        new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite, SingleReader = true });

    private bool    _coalesced;
    private bool    _pingDue;
    private bool    _recheckDue;
    private bool    _closing;
    private bool    _finished;
    private string? _finalFrame;

    /// <summary> Creates a connection (the hub registers it). </summary>
    /// <param name="id"> Hub-unique id (increasing: a lower id is an older connection). </param>
    /// <param name="principal"> The access principal of the request that opened it. </param>
    /// <param name="accessToken"> The bearer it was opened with (re-validated on every ping; never logged). </param>
    /// <param name="capacity"> Pending frames before the mailbox coalesces. </param>
    /// <param name="openedAt"> Open time (UTC). </param>
    /// <param name="remote"> Whether the client connected from outside the local network (allowed by the remote-players setting). </param>
    internal PlayerEventConnection(long id, PlayerPrincipal principal, string accessToken, int capacity, DateTime openedAt, bool remote = false)
    {
        ArgumentNullException.ThrowIfNull(principal);
        ArgumentException.ThrowIfNullOrEmpty(accessToken);
        Id            = id;
        UserId        = principal.UserId;
        DeviceId      = principal.DeviceId;
        UserVersion   = principal.UserVersion;
        DeviceVersion = principal.DeviceVersion;
        ExpiresAt     = principal.ExpiresAt;
        Policy        = principal.Policy ?? throw new ArgumentException("An event stream needs an access principal with a policy.", nameof(principal));
        AccessToken   = accessToken;
        Capacity      = Math.Max(1, capacity);
        OpenedAt      = openedAt;
        IsRemote      = remote;
    }

    /// <summary> Hub-unique id (a lower id is an older connection). </summary>
    public long Id { get; }

    /// <summary> The active profile. </summary>
    public int UserId { get; }

    /// <summary> The device. </summary>
    public int DeviceId { get; }

    /// <summary> The profile's <c>Version</c> when the stream opened. </summary>
    public int UserVersion { get; }

    /// <summary> The device's <c>Version</c> when the stream opened. </summary>
    public int DeviceVersion { get; }

    /// <summary> When the stream's access token expires (UTC), if known; the stream closes itself silently just before. </summary>
    public DateTime? ExpiresAt { get; }

    /// <summary> Whether the client connected from outside the local network (re-checked against the remote-players setting). </summary>
    public bool IsRemote { get; }

    /// <summary> What the profile may see (filters <c>library.changed</c> and <c>items.changed</c>). </summary>
    public PlayerViewerPolicy Policy { get; }

    /// <summary> When the stream opened (UTC). </summary>
    public DateTime OpenedAt { get; }

    /// <summary> Pending frames before the mailbox coalesces into <c>items.changed { all: true }</c>. </summary>
    public int Capacity { get; }

    /// <summary> The bearer the stream was opened with. </summary>
    internal string AccessToken { get; }

    /// <summary> Whether a terminal frame was posted or the writer finished. </summary>
    public bool IsClosed
    {
        get { lock (_sync) return _closing || _finished; }
    }

    /// <summary> Frames waiting for the writer (for tests and diagnostics). </summary>
    internal int Pending
    {
        get { lock (_sync) return _frames.Count; }
    }

    /// <summary> Whether pending events were collapsed into <c>items.changed { all: true }</c> and not yet written. </summary>
    public bool IsCoalesced
    {
        get { lock (_sync) return _coalesced; }
    }

    /******************************************************************
     *  Posting (any thread; never blocks)
     ******************************************************************/

    /// <summary>
    ///     Queues a frame. When the mailbox is full, the pending frames are dropped and replaced by one
    ///     <c>items.changed { all: true }</c>; frames posted while that is pending are covered by it.
    /// </summary>
    /// <param name="frame"> A complete frame (<see cref="PlayerEventFrames.Event"/>). </param>
    /// <param name="survivesRevocation">
    ///     Whether the frame still reaches the client when the credential re-check that precedes the next write fails: it
    ///     is written just before <c>auth.revoked</c> instead of being discarded with the rest. Only for frames that reveal
    ///     nothing a narrowed policy would hide (<c>session.ended</c>: a session id and a reason).
    /// </param>
    /// <returns> <see langword="false"/> when the connection is closing (nothing queued). </returns>
    public bool Post(string frame, bool survivesRevocation = false)
    {
        ArgumentException.ThrowIfNullOrEmpty(frame);
        lock (_sync)
        {
            if (_closing || _finished) return false;
            if (survivesRevocation && _survivors.Count < Capacity) _survivors.Enqueue(frame);
            if (!_coalesced)
            {
                if (_frames.Count < Capacity)
                {
                    _frames.Enqueue(frame);
                }
                else
                {
                    _frames.Clear();
                    _coalesced = true;
                }
            }
        }
        Wake();
        return true;
    }

    /// <summary> Ends the stream: discards pending frames, writes <paramref name="finalFrame"/> (if any), then closes. </summary>
    /// <param name="finalFrame"> <c>auth.revoked</c> / <c>server.disabled</c>, or <see langword="null"/> to close silently. </param>
    public void Close(string? finalFrame)
    {
        lock (_sync)
        {
            if (_closing || _finished) return;
            _closing    = true;
            _finalFrame = finalFrame;
            _frames.Clear();
            _coalesced = false;
        }
        Wake();
    }

    /// <summary> Asks the writer to re-validate the credential now (after a credential change concerning this stream). </summary>
    public void RequestRecheck()
    {
        lock (_sync)
        {
            if (_closing || _finished) return;
            _recheckDue = true;
        }
        Wake();
    }

    private void SignalPing()
    {
        lock (_sync)
        {
            if (_closing || _finished) return;
            _pingDue = true;
        }
        Wake();
    }

    /// <summary> Stops accepting frames; returns the survivor frames posted since the last take (written before the verdict). </summary>
    private string MarkClosing()
    {
        lock (_sync)
        {
            _closing    = true;
            _finalFrame = null;
            _coalesced  = false;
            _frames.Clear();
            var survivors = _survivors.Count == 0 ? string.Empty : string.Concat(_survivors);
            _survivors.Clear();
            return survivors;
        }
    }

    private void Wake() => _wake.Writer.TryWrite(true);

    /******************************************************************
     *  Writer
     ******************************************************************/

    /// <summary>
    ///     Writes the stream until it is closed, the credential stops working or <paramref name="cancellationToken"/> fires.
    ///     Never throws for a client that went away; a write that does not complete within
    ///     <paramref name="writeTimeout"/> ends the stream (the caller aborts the connection).
    /// </summary>
    /// <param name="body"> The response body. </param>
    /// <param name="pingInterval"> Time between <c>:ping</c> comments. </param>
    /// <param name="clock"> Timer source for the pings. </param>
    /// <param name="recheck">
    ///     Re-validates the credential: <see langword="null"/> while it still works, else the frame to write before closing
    ///     (<see cref="PlayerEventFrames.SilentClose"/>: close without one).
    /// </param>
    /// <param name="writeTimeout"> Longest a single write may block on a client that stopped reading. </param>
    /// <param name="cancellationToken"> Request aborted or host stopping. </param>
    /// <returns> Why the stream ended. </returns>
    internal async Task<PlayerEventEnd> RunAsync(Stream body, TimeSpan pingInterval, TimeProvider clock,
                                                Func<PlayerEventConnection, CancellationToken, Task<string?>> recheck,
                                                TimeSpan writeTimeout, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(recheck);

        using var timer = clock.CreateTimer(static state => ((PlayerEventConnection)state!).SignalPing(), this, pingInterval, pingInterval);
        try
        {
            if (!await WriteAsync(body, PlayerEventFrames.Open, writeTimeout, cancellationToken)) return PlayerEventEnd.WriteFailed;

            while (true)
            {
                await _wake.Reader.ReadAsync(cancellationToken);
                var work = Take();
                if (work.Closing)
                {
                    if (work.Final != null) await WriteAsync(body, work.Final, writeTimeout, cancellationToken);
                    return PlayerEventEnd.Closed;
                }

                // The credential is checked before anything pending is written: frames rendered for a policy that has
                // just been narrowed must not reach a stream whose token no longer works.
                if (work.Recheck || work.Ping)
                {
                    var verdict = await recheck(this, cancellationToken);
                    if (verdict != null)
                    {
                        // Frames that reveal nothing a narrowed policy would hide (session.ended) still go out first —
                        // those taken with this work and those posted while the re-check ran.
                        var survivors = work.Survivors + MarkClosing();
                        if (survivors.Length > 0) await WriteAsync(body, survivors, writeTimeout, cancellationToken);
                        if (verdict.Length == 0) return PlayerEventEnd.Closed;
                        await WriteAsync(body, verdict, writeTimeout, cancellationToken);
                        return PlayerEventEnd.Revoked;
                    }
                }

                // A coalesced mailbox dropped its frames: the survivors are written ahead of items.changed { all: true }.
                var text = work.Coalesced && work.Survivors.Length > 0 ? work.Survivors + work.Text : work.Text;
                if (text.Length > 0 && !await WriteAsync(body, text, writeTimeout, cancellationToken)) return PlayerEventEnd.WriteFailed;
                if (work.Ping && !await WriteAsync(body, PlayerEventFrames.Ping, writeTimeout, cancellationToken)) return PlayerEventEnd.WriteFailed;
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return PlayerEventEnd.Aborted;
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            // The client went away mid-write (Kestrel reports a reset connection as an IOException).
            return PlayerEventEnd.WriteFailed;
        }
        finally
        {
            lock (_sync)
            {
                _finished = true;
                _frames.Clear();
                _survivors.Clear();
            }
        }
    }

    /// <summary> Takes everything pending, rendered as one write. </summary>
    private Work Take()
    {
        lock (_sync)
        {
            if (_closing)
            {
                var final = _finalFrame;
                _finalFrame = null;
                return new Work(true, final, string.Empty, false, false, string.Empty, false);
            }

            var survivors = _survivors.Count == 0 ? string.Empty : string.Concat(_survivors);
            _survivors.Clear();
            var coalesced = _coalesced;
            string text;
            if (_coalesced)
            {
                text       = PlayerEventFrames.ItemsChangedAll;
                _coalesced = false;
            }
            else if (_frames.Count == 0)
            {
                text = string.Empty;
            }
            else
            {
                var builder = new StringBuilder();
                while (_frames.TryDequeue(out var frame)) builder.Append(frame);
                text = builder.ToString();
            }

            var work = new Work(false, null, text, _pingDue, _recheckDue, survivors, coalesced);
            _pingDue    = false;
            _recheckDue = false;
            return work;
        }
    }

    /// <summary> Writes and flushes; <see langword="false"/> when the write timed out (a client that stopped reading). </summary>
    private static async Task<bool> WriteAsync(Stream body, string text, TimeSpan timeout, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        try
        {
            await body.WriteAsync(Encoding.UTF8.GetBytes(text), deadline.Token);
            await body.FlushAsync(deadline.Token);
            return true;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return false;
        }
    }

    private readonly record struct Work(bool Closing, string? Final, string Text, bool Ping, bool Recheck, string Survivors, bool Coalesced);
}

/// <summary> Why an event stream ended. </summary>
public enum PlayerEventEnd
{
    /// <summary>
    ///     Closed by the hub (connection cap, server off, host stopping) after its final frame if any, or silently by a
    ///     re-check (the access token is about to expire or was replaced, or a remote client may no longer connect).
    /// </summary>
    Closed,

    /// <summary> The credential stopped working: <c>auth.revoked</c> was written. </summary>
    Revoked,

    /// <summary> The client disconnected or the host is stopping. </summary>
    Aborted,

    /// <summary> A write failed or timed out (a client that stopped reading); the caller aborts the connection. </summary>
    WriteFailed,
}
