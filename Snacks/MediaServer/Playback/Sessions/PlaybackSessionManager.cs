using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Snacks.MediaServer.Data;
using Snacks.MediaServer.Events;
using Snacks.MediaServer.Library.FileEvents;
using Snacks.MediaServer.Playback.Engine;

namespace Snacks.MediaServer.Playback.Sessions;

/// <summary>
///     The in-memory store and lifecycle of playback sessions:
///     <list type="bullet">
///         <item><b>Store.</b> Live sessions by id, plus a bounded tombstone list of ended ones so their owner gets
///               <c>410 session_expired</c> (anyone else <c>404</c>). Lookups are dictionary reads: hot paths compare the
///               request's (cache-validated) profile with the session's owner and never touch the database.</item>
///         <item><b>Stream limit.</b> <see cref="TryReserve"/> counts a profile's live sessions plus creations in flight
///               against <see cref="MediaServerSettings.MaxSessionsPerAccount"/> atomically, so two concurrent creates can
///               never both take the last slot (pending transcode sessions count).</item>
///         <item><b>End.</b> <see cref="EndAsync"/> closes the session's engine stream sets (its ffmpeg processes are gone
///               when that returns), <b>then</b> releases its source leases, writes the <c>PlaybackHistory</c> row (when
///               anything was played) and publishes <c>session.ended</c> for <c>expired</c>, <c>revoked</c>,
///               <c>source_changed</c> and <c>admin</c>.</item>
///         <item><b>Triggers.</b> Lease expiry (the sweeper, every <see cref="PlaybackSessionOptions.SweepInterval"/>);
///               credential revocation (<see cref="PlayerCredentialNotifier"/>: the profile's or the device's sessions,
///               as the SSE hub maps them); a transcoder replace/delete of a leased source (the lease registry's
///               override after its bounded wait, and the file events themselves); the media server turned off (every
///               session, no event — streams get <c>server.disabled</c>) and host shutdown.</item>
///     </list>
///     Handlers of publisher events never block: they post the work to the thread pool.
/// </summary>
public sealed class PlaybackSessionManager : MediaServerBackgroundService, Accounts.IPlaybackPresence
{
    private readonly PlaybackSessionOptions                  _options;
    private readonly PlaybackEngine                          _engine;
    private readonly PlaybackLeaseRegistry                   _leases;
    private readonly PlayerEventHub                          _events;
    private readonly IDbContextFactory<MediaServerDbContext> _contextFactory;
    private readonly UserStateNotifier                       _userStates;
    private readonly MediaServerSettingsStore                _settings;
    private readonly TimeProvider                            _clock;
    private readonly ILogger<PlaybackSessionManager>         _logger;

    private readonly object _sync = new();
    private readonly Dictionary<string, PlaybackSession> _live = new(StringComparer.Ordinal);
    private readonly Dictionary<int, int> _pending = new();
    private readonly ConcurrentDictionary<string, EndedPlaybackSession> _ended = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<string> _endedOrder = new();
    private readonly ConcurrentDictionary<string, List<SessionPlayback>> _retired = new(StringComparer.Ordinal);
    private readonly CancellationTokenRegistration _stopping;
    private readonly Keyframes.KeyframeIndexService? _keyframes;
    private readonly ConcurrentQueue<(long Stamp, PlayerCredentialChange Change)> _recentChanges = new();
    private TaskCompletionSource _sessionAdded = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private long _credentialStamp;
    private long _created;
    private long _endedCount;
    private long _progressSaveFailures;
    // The history writes in flight (off the ending paths), and the switch that stops them at host stop.
    private readonly ConcurrentDictionary<long, Task> _historyWrites = new();
    private readonly CancellationTokenSource _historyStop = new();
    private long _historyWriteIds;

    /// <summary>
    ///     How long an ending session waits for its history row — timed on the injected clock, awaited (no thread waits). Past it
    ///     the session has ended and the row is still written once the media database frees.
    /// </summary>
    internal static readonly TimeSpan HistoryWaitBound = TimeSpan.FromSeconds(10);

    /// <summary> History writes that may wait for the media database at once; a row past it is given up (one Warning). </summary>
    internal const int HistoryPendingLimit = 256;

    /// <summary>
    ///     Attempts per history row while the media database stays locked. Each attempt waits for the lock for at most one of
    ///     SQLite's busy_timeout steps (<see cref="HistoryAttemptLockWait"/>; its commands' timeout is
    ///     <see cref="HistoryAttemptCommandTimeoutSeconds"/>), so 120 attempts keep a row for at least 10 minutes. Settable by tests.
    /// </summary>
    internal int HistoryAttempts { get; set; } = 120;

    /// <summary>
    ///     The command timeout of one history attempt's connection, in seconds. Microsoft.Data.Sqlite retries
    ///     a locked statement until its command timeout (30 s by default), each try waiting SQLite's busy_timeout (5 s, the media database's
    ///     connection pragma) on the calling thread, deaf to the token; with 1 s the first busy step (5 s) already exceeds it, so one attempt
    ///     waits for the lock about <see cref="HistoryAttemptLockWait"/> and then honours the token at its next step.
    /// </summary>
    internal const int HistoryAttemptCommandTimeoutSeconds = 1;

    /// <summary> The longest one history attempt waits for the media database's lock (one busy_timeout step). </summary>
    internal static readonly TimeSpan HistoryAttemptLockWait = TimeSpan.FromSeconds(5);

    /// <summary>
    ///     At host stop, how long the history writes get after their stop is signalled — one attempt's lock wait and a margin —
    ///     inside <see cref="StopBound"/>.
    /// </summary>
    internal static readonly TimeSpan HistoryStopSettle = HistoryAttemptLockWait + TimeSpan.FromSeconds(1);

    /// <summary> The manager's stop bound (ends, then history writes, then their stop): 15 s. </summary>
    internal static readonly TimeSpan StopBound = TimeSpan.FromSeconds(15);

    /// <summary> Test view: completes when every history write in flight now has ended. </summary>
    internal Task HistoryWritesSettled() => Task.WhenAll(_historyWrites.Values);

    /// <summary> Creates the manager and subscribes it to its triggers. </summary>
    /// <param name="feature"> The media server switch. </param>
    /// <param name="options"> Session tunables. </param>
    /// <param name="engine"> The playback engine. </param>
    /// <param name="leases"> Source leases. </param>
    /// <param name="credentials"> Credential invalidations (revocation ends sessions). </param>
    /// <param name="events"> SSE hub (<c>session.ended</c>). </param>
    /// <param name="fileEvents"> Transcoder file events (replaced / deleted sources). </param>
    /// <param name="contextFactory"> mediaserver.db (history rows). </param>
    /// <param name="userStates"> Per-user state revisions (bumped after a history row). </param>
    /// <param name="settings"> Media server settings (stream limit). </param>
    /// <param name="clock"> Time source (lease expiry). </param>
    /// <param name="logger"> Logger. </param>
    /// <param name="lifetime"> Host lifetime (sessions end when the host stops). </param>
    /// <param name="keyframes"> Keyframe indexes (dropped for a file found changed on disk or replaced). </param>
    public PlaybackSessionManager(
        MediaServerFeature                      feature,
        PlaybackSessionOptions                  options,
        PlaybackEngine                          engine,
        PlaybackLeaseRegistry                   leases,
        PlayerCredentialNotifier                credentials,
        PlayerEventHub                          events,
        MediaFileEventSink                      fileEvents,
        IDbContextFactory<MediaServerDbContext> contextFactory,
        UserStateNotifier                       userStates,
        MediaServerSettingsStore                settings,
        TimeProvider                            clock,
        ILogger<PlaybackSessionManager>         logger,
        IHostApplicationLifetime?               lifetime = null,
        Keyframes.KeyframeIndexService?         keyframes = null) : base(feature)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(engine);
        ArgumentNullException.ThrowIfNull(leases);
        ArgumentNullException.ThrowIfNull(credentials);
        ArgumentNullException.ThrowIfNull(events);
        ArgumentNullException.ThrowIfNull(fileEvents);
        ArgumentNullException.ThrowIfNull(contextFactory);
        ArgumentNullException.ThrowIfNull(userStates);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(logger);
        _options        = options;
        _engine         = engine;
        _leases         = leases;
        _events         = events;
        _contextFactory = contextFactory;
        _userStates     = userStates;
        _settings       = settings;
        _clock          = clock;
        _logger         = logger;
        _keyframes      = keyframes;
        Rates           = new PlaybackRateLimiter(clock);

        // The first phase — session.ended is posted before the event hub re-checks (and closes) the profile's streams.
        credentials.Revoking += OnCredentialChanged;
        engine.SourceChanged += OnEngineSourceChanged;
        leases.Overridden    += OnLeaseOverridden;
        fileEvents.Observed  += OnFileEvent;
        Feature.StateChanged += OnFeatureStateChanged;
        if (lifetime != null) _stopping = lifetime.ApplicationStopping.Register(() => _ = EndAllAsync(PlaybackEndReason.Shutdown));
    }

    /// <summary> Session tunables. </summary>
    public PlaybackSessionOptions Options => _options;

    /// <summary> The playback engine behind the sessions. </summary>
    public PlaybackEngine Engine => _engine;

    /// <summary> The source lease registry. </summary>
    public PlaybackLeaseRegistry Leases => _leases;

    /// <summary> Per-profile rate limits of session creates and PATCHes. </summary>
    public PlaybackRateLimiter Rates { get; }

    /// <summary>
    ///     A stamp of the credential changes seen so far: a create captures it first and passes it to
    ///     <see cref="Register"/>, which refuses the session when a change concerning it arrived meanwhile.
    /// </summary>
    public long CredentialStamp => Interlocked.Read(ref _credentialStamp);

    /// <summary> Live sessions. </summary>
    public int Count
    {
        get { lock (_sync) return _live.Count; }
    }

    /// <summary> Sessions created / ended since start (diagnostics). </summary>
    public (long Created, long Ended) Totals => (Interlocked.Read(ref _created), Interlocked.Read(ref _endedCount));

    /// <summary> The current UTC time of the session clock. </summary>
    public DateTime Now => _clock.GetUtcNow().UtcDateTime;

    /******************************************************************
     *  Store
     ******************************************************************/

    /// <summary> A slot in a profile's stream limit, held while a session is being created. </summary>
    public sealed class Reservation
    {
        internal Reservation(int userId) => UserId = userId;

        /// <summary> The profile. </summary>
        public int UserId { get; }

        internal bool Done { get; set; }
    }

    /// <summary>
    ///     Takes one of <paramref name="userId"/>'s stream slots for a session being created, or <see langword="null"/> when
    ///     its live sessions plus creations in flight already reach the limit (→ <c>429 stream_limit</c>).
    /// </summary>
    /// <param name="userId"> The profile. </param>
    public Reservation? TryReserve(int userId)
    {
        var limit = Math.Max(1, _settings.Current.MaxSessionsPerAccount);
        lock (_sync)
        {
            var live = _live.Values.Count(s => s.UserId == userId);
            var pending = _pending.GetValueOrDefault(userId);
            if (live + pending >= limit) return null;
            _pending[userId] = pending + 1;
            return new Reservation(userId);
        }
    }

    /// <summary> Gives a reservation back (the creation failed). Harmless after <see cref="Register"/>. </summary>
    /// <param name="reservation"> The reservation. </param>
    public void Release(Reservation? reservation)
    {
        if (reservation == null) return;
        lock (_sync) ReleaseLocked(reservation);
    }

    /// <summary>
    ///     Adds a created session (its reservation becomes the live session). Refused when the media server was turned off
    ///     meanwhile, or when a credential change concerning the session arrived after <paramref name="credentialStamp"/>
    ///     (<see cref="CredentialStamp"/> at the start of the create: a revocation must not miss a session still being
    ///     created). On a refusal the caller disposes what it opened (<see cref="DiscardAsync"/>).
    /// </summary>
    /// <param name="session"> The new session. </param>
    /// <param name="reservation"> Its stream slot. </param>
    /// <param name="credentialStamp"> <see cref="CredentialStamp"/> when the create started; −1 = not checked. </param>
    public PlaybackRegistration Register(PlaybackSession session, Reservation reservation, long credentialStamp = -1)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(reservation);
        lock (_sync)
        {
            ReleaseLocked(reservation);
            if (!Feature.IsEnabled) return PlaybackRegistration.Disabled;
            // Checked under the lock that OnCredentialChanged's ending also reads _live through: a change recorded after
            // this check sees the session live and ends it.
            if (credentialStamp >= 0 && _recentChanges.Any(c => c.Stamp > credentialStamp && Concerns(c.Change, session)))
                return PlaybackRegistration.Revoked;
            _live[session.Id] = session;
        }
        Interlocked.Increment(ref _created);
        Interlocked.Exchange(ref _sessionAdded, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();
        // Outside _sync, like Finished (the admin "Now playing" push); a subscriber never fails the create.
        if (Registered is { } registered)
            foreach (var handler in registered.GetInvocationList().Cast<Action<PlaybackSession>>())
            {
                try { handler(session); }
                catch (Exception ex) { _logger.LogWarning(ex, "A playback-session start subscriber threw"); }
            }
        return PlaybackRegistration.Registered;
    }

    /// <summary>
    ///     Raised once per session that became live (after <see cref="Register"/> added it, outside the store's lock) —
    ///     the admin "Now playing" push. Handlers run on the creating request's thread and must not block.
    /// </summary>
    public event Action<PlaybackSession>? Registered;

    private void ReleaseLocked(Reservation reservation)
    {
        if (reservation.Done) return;
        reservation.Done = true;
        var left = _pending.GetValueOrDefault(reservation.UserId) - 1;
        if (left > 0) _pending[reservation.UserId] = left;
        else _pending.Remove(reservation.UserId);
    }

    /// <summary>
    ///     The session <paramref name="id"/> as <paramref name="userId"/> may see it: the live session it owns, or the record
    ///     of one it owned that ended; both null when the id is unknown or someone else's.
    /// </summary>
    /// <param name="id"> Session id from the URL. </param>
    /// <param name="userId"> The request's profile. </param>
    public (PlaybackSession? Live, EndedPlaybackSession? Ended) Find(string? id, int userId)
    {
        if (!PlaybackSession.IsValidId(id)) return (null, null);
        lock (_sync)
        {
            if (_live.TryGetValue(id!, out var session))
                return session.UserId == userId && !session.IsEnded ? (session, null) : (null, null);
        }
        return _ended.TryGetValue(id!, out var ended) && ended.UserId == userId ? (null, ended) : (null, null);
    }

    /// <summary> A live session by id regardless of owner (administration). </summary>
    /// <param name="id"> Session id. </param>
    public PlaybackSession? Get(string? id)
    {
        if (!PlaybackSession.IsValidId(id)) return null;
        lock (_sync) return _live.TryGetValue(id!, out var session) && !session.IsEnded ? session : null;
    }

    /// <summary> Live sessions of a profile, oldest first. </summary>
    /// <param name="userId"> The profile. </param>
    public IReadOnlyList<PlaybackSession> SessionsOf(int userId)
    {
        lock (_sync) return _live.Values.Where(s => s.UserId == userId).OrderBy(s => s.StartedAt).ToList();
    }

    /// <summary> Every live session, oldest first. </summary>
    public IReadOnlyList<PlaybackSession> All()
    {
        lock (_sync) return _live.Values.OrderBy(s => s.StartedAt).ToList();
    }

    /******************************************************************
     *  Lifecycle
     ******************************************************************/

    /// <summary>
    ///     Whether device <paramref name="deviceId"/> has a playback session of profile <paramref name="userId"/> that is live
    ///     now — not ended, its lease not lapsed (a lapsed one is ended by the next sweep).
    /// </summary>
    /// <param name="userId"> The profile. </param>
    /// <param name="deviceId"> The device. </param>
    public bool HasLiveSession(int userId, int deviceId)
    {
        var now = Now;
        lock (_sync) return _live.Values.Any(s => s.UserId == userId && s.DeviceId == deviceId && !s.IsEnded && s.ExpiresAt > now);
    }

    /// <inheritdoc cref="Accounts.IPlaybackPresence.LastAdvancedPlayingAt"/>
    public DateTime? LastAdvancedPlayingAt(int userId, int deviceId)
    {
        var now = Now;
        lock (_sync)
            return _live.Values.Where(s => s.UserId == userId && s.DeviceId == deviceId && !s.IsEnded && s.ExpiresAt > now)
                               .Select(s => s.AdvancedPlayingAt).Where(at => at != null).Max();
    }

    /// <inheritdoc cref="Accounts.IPlaybackPresence.LatestReportPaused"/>
    public bool LatestReportPaused(int userId, int deviceId)
    {
        var now = Now;
        lock (_sync)
        {
            (PlaybackClientState? State, long Sequence) latest = (null, 0);
            foreach (var session in _live.Values)
            {
                if (session.UserId != userId || session.DeviceId != deviceId || session.IsEnded || session.ExpiresAt <= now) continue;
                var report = session.LastReport;
                if (report.Sequence > latest.Sequence) latest = report;
            }
            return latest.State == PlaybackClientState.Paused;
        }
    }

    /// <inheritdoc cref="Accounts.IPlaybackPresence.PlaybackEndsAt"/>
    public DateTime? PlaybackEndsAt(int userId, int deviceId)
    {
        var now = Now;
        lock (_sync)
            return _live.Values.Where(s => s.UserId == userId && s.DeviceId == deviceId && !s.IsEnded && s.ExpiresAt > now)
                               .Select(s => (DateTime?)(s.StartedAt + TimeSpan.FromSeconds(Math.Max(0, s.Playback.TimelineEnd - s.StartPosition)))).Max();
    }

    /// <summary> Progress saves that failed without ending their session (answered <c>stored: false</c>). </summary>
    public long ProgressSaveFailures => Interlocked.Read(ref _progressSaveFailures);

    /// <summary> Counts one <see cref="ProgressSaveFailures"/>. </summary>
    public void CountProgressSaveFailure() => Interlocked.Increment(ref _progressSaveFailures);

    /// <summary>
    ///     A progress report: records the position and renews the lease; returns the new lease end with the server time it was
    ///     renewed at — the answer's <c>serverTime</c> — so a lease saved meanwhile cannot skew it (as it could if the time were
    ///     derived as the end minus the lease read again).
    /// </summary>
    /// <param name="session"> The session. </param>
    /// <param name="positionSeconds"> Playback time t. </param>
    /// <param name="playing"> The report said <c>playing</c>. </param>
    /// <param name="state"> The state the report said. </param>
    public LeaseRenewal Renew(PlaybackSession session, double positionSeconds, PlaybackClientState? state = null, bool playing = false)
    {
        ArgumentNullException.ThrowIfNull(session);
        var now = Now;
        var expires = now + _options.Lease;
        session.Report(positionSeconds, expires, playing ? now : null, state);
        return new LeaseRenewal(expires, now);
    }

    /// <summary> A renewed lease — its end, and the server time it was renewed at (the end minus the lease used). </summary>
    /// <param name="ExpiresAt"> The new lease end (UTC). </param>
    /// <param name="ServerTime"> When it was renewed (UTC, the session clock). </param>
    public readonly record struct LeaseRenewal(DateTime ExpiresAt, DateTime ServerTime);

    /// <summary>
    ///     Replaces a session's playback (a PATCH that changes its renditions). The previous playback keeps serving for
    ///     <see cref="PlaybackSessionOptions.ReplacedRenditionGrace"/> (timed by the session clock, like its
    ///     lease), then its stream set is closed and its lease released.
    ///     <see langword="false"/> (and <paramref name="next"/> discarded) when the session ended meanwhile.
    /// </summary>
    /// <param name="session"> The session. </param>
    /// <param name="next"> Its new playback. </param>
    public async Task<bool> ReplaceAsync(PlaybackSession session, SessionPlayback next)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(next);
        var previous = session.Swap(next);
        if (previous == null)
        {
            await DiscardAsync(next).ConfigureAwait(false);
            return false;
        }
        // The replaced playback answers its in-flight requests for a grace period without encode-ahead of its own; at most
        // one is kept per session, so a burst of PATCHes cannot pile up open stream sets. It reserves no
        // admission budget from now on (the new playback took the session's share).
        if (previous.Set != null) _engine.Retire(previous.Set);
        previous.Reservation?.Dispose();
        var retired = _retired.GetOrAdd(session.Id, _ => new List<SessionPlayback>());
        List<SessionPlayback> older;
        lock (retired)
        {
            older = retired.ToList();
            retired.Clear();
            retired.Add(previous);
        }
        foreach (var old in older) await DiscardAsync(old).ConfigureAwait(false);
        _ = Task.Run(async () =>
        {
            try { await Task.Delay(_options.ReplacedRenditionGrace, _clock).ConfigureAwait(false); }
            catch (OperationCanceledException) { }
            bool mine;
            lock (retired) mine = retired.Remove(previous);
            if (mine) await DiscardAsync(previous).ConfigureAwait(false);
        });
        return true;
    }

    /// <summary> The playbacks a PATCH replaced that still answer (their grace has not passed). </summary>
    /// <param name="session"> The session. </param>
    public IReadOnlyList<SessionPlayback> RetiredOf(PlaybackSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (!_retired.TryGetValue(session.Id, out var retired)) return [];
        lock (retired) return retired.ToList();
    }

    /// <summary> Closes a playback that is not (or no longer) part of a live session: its stream set, then its lease. </summary>
    /// <param name="playback"> The playback. </param>
    public async Task DiscardAsync(SessionPlayback playback)
    {
        ArgumentNullException.ThrowIfNull(playback);
        try { playback.Lifetime.Cancel(); }
        catch (ObjectDisposedException) { /* discarded before */ }
        try
        {
            if (playback.Set != null) await _engine.CloseAsync(playback.Set).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Closing a playback stream set failed");
        }
        finally
        {
            playback.Lease.Dispose();
            playback.Reservation?.Dispose();
        }
    }

    /// <summary>
    ///     Ends a session: every ffmpeg of its stream sets is stopped (and gone) before its source leases are released;
    ///     then the history row is written (if anything was played) and <c>session.ended</c> is published for
    ///     <c>expired</c>/<c>revoked</c>/<c>source_changed</c>/<c>admin</c>. <see langword="false"/> when it had already ended.
    /// </summary>
    /// <param name="session"> The session. </param>
    /// <param name="reason"> Why. </param>
    /// <param name="tokenRevoked">
    ///     For <c>access</c> and <c>revoked</c>, whether what ended it also revoked this device's access token for the session's
    ///     profile (<c>session.ended</c> and the <c>410</c> say so as <c>tokenRevoked</c>); ignored for any other reason.
    /// </param>
    public async Task<bool> EndAsync(PlaybackSession session, PlaybackEndReason reason, bool? tokenRevoked = null)
    {
        if (!Begin(session, reason, tokenRevoked)) return false;
        await FinishAsync(session, reason).ConfigureAwait(false);
        return true;
    }

    /// <summary>
    ///     The synchronous half of <see cref="EndAsync"/>: marks the session ended (requests answer <c>410</c> from now on),
    ///     forgets it and publishes <c>session.ended</c> — before anything else, so a player hears it ahead of the
    ///     <c>auth.revoked</c> that closes its event stream on a revocation. <see langword="false"/> when it had already ended.
    /// </summary>
    private bool Begin(PlaybackSession session, PlaybackEndReason reason, bool? tokenRevoked = null, bool? pinRequired = null, string? signedOut = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        // Said for the ends a credential can cause, never guessed for the others.
        var revoked = reason is PlaybackEndReason.Access or PlaybackEndReason.Revoked ? tokenRevoked : null;
        // signedOut only beside tokenRevoked true — no token for the profile can be minted on the device.
        var gone = revoked == true ? signedOut : null;
        // pinRequired only beside tokenRevoked true (the client re-authenticates: with the PIN pad or silently); never beside
        // signedOut, where no PIN can help.
        var pin = revoked == true && gone == null ? pinRequired : null;
        if (!session.TryEnd(reason, revoked, pin, gone)) return false;
        lock (_sync) _live.Remove(session.Id);
        Remember(session.Id, new EndedPlaybackSession(session.UserId, session.Item.Id, session.Playback.File.Id, reason, Now)
        {
            StoreOffset  = session.Playback.StoreOffset,
            Saved        = session.Saved,
            SessionId    = session.Id,
            TokenRevoked = revoked,
            PinRequired  = pin,
            SignedOut    = gone,
        });
        Interlocked.Increment(ref _endedCount);
        if (reason is PlaybackEndReason.Expired or PlaybackEndReason.Revoked or PlaybackEndReason.SourceChanged or PlaybackEndReason.Admin or PlaybackEndReason.Access)
        {
            try { _events.PublishToUser(session.UserId, PlayerEventNames.SessionEnded, new SessionEndedEvent(session.Id, ReasonName(reason), revoked, pin, gone), survivesRevocation: true); }
            catch (Exception ex) { _logger.LogWarning(ex, "Publishing session.ended failed"); }
        }
        return true;
    }

    /// <summary> The asynchronous half of <see cref="EndAsync"/>: processes, then leases, then the history row. </summary>
    private async Task FinishAsync(PlaybackSession session, PlaybackEndReason reason)
    {
        var now = Now;
        var playback = session.Playback;
        var closing = new List<SessionPlayback> { playback };
        if (_retired.TryRemove(session.Id, out var retired))
            lock (retired)
            {
                closing.AddRange(retired);
                retired.Clear();
            }
        foreach (var each in closing) await DiscardAsync(each).ConfigureAwait(false);
        _logger.LogInformation("Playback session {SessionId} ended ({Reason}) after {Seconds:0} s", session.Id, reason, (now - session.StartedAt).TotalSeconds);
        if (session.Played) await WriteHistoryAsync(session, playback, now).ConfigureAwait(false);
        var finished = Finished;
        if (finished == null) return;
        var ended = new EndedPlaybackSession(session.UserId, session.Item.Id, playback.File.Id, reason, now)
        {
            StoreOffset = playback.StoreOffset, Saved = session.Saved, SessionId = session.Id, TokenRevoked = session.EndTokenRevoked,
            PinRequired = session.EndPinRequired, SignedOut = session.EndSignedOut,
        };
        foreach (var handler in finished.GetInvocationList().Cast<Action<EndedPlaybackSession>>())
        {
            try { handler(ended); }
            catch (Exception ex) { _logger.LogWarning(ex, "A playback-session end subscriber threw"); }
        }
    }

    /// <summary>
    ///     Raised once per ended session after its processes, leases and history row are done and its final position was saved
    ///     (the resume-frame trigger). Handlers run on the ending thread and must not block. While another write holds the media
    ///     database past <see cref="HistoryWaitBound"/>, it is raised with the history row still being written.
    /// </summary>
    public event Action<EndedPlaybackSession>? Finished;

    /// <summary> Ends sessions from a publisher's thread: the event now, the cleanup on the thread pool. </summary>
    /// <param name="sessions"> The sessions. </param>
    /// <param name="reason"> Why. </param>
    /// <param name="tokenRevoked"> Per session, whether its token went with it (see <see cref="EndAsync"/>). </param>
    /// <param name="pinRequired"> Per session, whether signing back in needs the PIN (null: not known). </param>
    /// <param name="signedOut"> Per session, <c>device</c> / <c>profile</c> when no token can be minted (null: one can). </param>
    private void EndFromPublisher(IEnumerable<PlaybackSession> sessions, PlaybackEndReason reason, Func<PlaybackSession, bool?>? tokenRevoked = null,
                                  Func<PlaybackSession, bool?>? pinRequired = null, Func<PlaybackSession, string?>? signedOut = null)
    {
        var begun = sessions.Where(s => Begin(s, reason, tokenRevoked?.Invoke(s), pinRequired?.Invoke(s), signedOut?.Invoke(s))).ToList();
        if (begun.Count == 0) return;
        _ = Task.Run(async () =>
        {
            foreach (var session in begun)
            {
                try { await FinishAsync(session, reason).ConfigureAwait(false); }
                catch (Exception ex) { _logger.LogWarning(ex, "Ending playback session {SessionId} failed", session.Id); }
            }
        });
    }

    /// <summary> Ends every live session with <paramref name="reason"/>. </summary>
    /// <param name="reason"> Why. </param>
    public async Task EndAllAsync(PlaybackEndReason reason)
    {
        foreach (var session in All())
        {
            try { await EndAsync(session, reason).ConfigureAwait(false); }
            catch (Exception ex) { _logger.LogWarning(ex, "Ending playback session {SessionId} failed", session.Id); }
        }
    }

    /// <summary> The contract name of an end reason (<c>session.ended.reason</c>). </summary>
    /// <param name="reason"> The reason. </param>
    public static string ReasonName(PlaybackEndReason reason) => reason switch
    {
        PlaybackEndReason.Expired       => "expired",
        PlaybackEndReason.Revoked       => "revoked",
        PlaybackEndReason.SourceChanged => "source_changed",
        PlaybackEndReason.Admin         => "admin",
        PlaybackEndReason.Disabled      => "disabled",
        PlaybackEndReason.Shutdown      => "shutdown",
        PlaybackEndReason.Access        => "access",
        _                               => "deleted",
    };

    /// <summary> Wire shape of <c>session.ended</c>. </summary>
    /// <param name="SessionId"> The session. </param>
    /// <param name="Reason"> <c>expired</c> | <c>revoked</c> | <c>source_changed</c> | <c>admin</c> | <c>access</c>. </param>
    /// <param name="TokenRevoked">
    ///     On <c>access</c> and <c>revoked</c> only (additive): whether the change that ended the session also
    ///     revoked this device's access token for its profile — then a recreate with that token answers <c>401</c>, and the client
    ///     re-authenticates first (a PIN profile's PIN pad, a silent refresh for any other); false: recreate with the token it has.
    /// </param>
    /// <param name="PinRequired">
    ///     Only beside <c>tokenRevoked: true</c>, for a change to the session's own profile (additive): whether
    ///     signing back in needs the PIN — true: the PIN pad at once; false: a silent re-authentication. Absent: the client's own knowledge.
    ///     Never beside <paramref name="SignedOut"/>.
    /// </param>
    /// <param name="SignedOut">
    ///     Only beside <c>tokenRevoked: true</c> (additive): no token for the session's profile can be minted on
    ///     its device — <c>device</c>: the device's sign-in ended (sign in again); <c>profile</c>: the device is signed in but may no longer use
    ///     the profile (the profile picker). Absent: one can (see <see cref="PinRequiredBy"/>), or an older server.
    /// </param>
    public sealed record SessionEndedEvent(string SessionId, string Reason,
                                           [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
                                           bool? TokenRevoked = null,
                                           [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
                                           bool? PinRequired = null,
                                           [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
                                           string? SignedOut = null);

    private void Remember(string id, EndedPlaybackSession ended)
    {
        _ended[id] = ended;
        _endedOrder.Enqueue(id);
        while (_endedOrder.Count > Math.Max(1, _options.MaxTombstones) && _endedOrder.TryDequeue(out var oldest))
            _ended.TryRemove(oldest, out _);
    }

    /// <summary> The history row's <c>VideoNode</c>: the main producer once a node took part, else null. </summary>
    internal static string? VideoNodeOf(Snacks.MediaServer.Playback.Engine.PlaybackStreamSet? set)
    {
        if (set == null || !set.ProducerSegments.Keys.Any(p => p != Snacks.MediaServer.Playback.Engine.ChunkPlacement.LocalProducer) || set.MainProducer is not { } producer) return null;
        return producer.Length <= 128 ? producer : producer[..128];
    }

    /// <summary>
    ///     One <c>PlaybackHistory</c> row per played session, then a state-revision bump.
    ///     <para>Written OFF the ending path. Microsoft.Data.Sqlite runs its async methods synchronously and waits for SQLite's
    ///     write lock (busy_timeout 5 s per step, retried up to its 30 s command timeout) on the calling thread, ignoring the token;
    ///     WAL lets readers and the one writer proceed together, but a second writer still waits. Written on the ending thread (a
    ///     player's DELETE, an admin or access end, the sweeper, shutdown), the row would block it for as long as another write held
    ///     the database, and would be LOST past 10 s (the expired token cancelling the write after the lock came) or 30 s ("database
    ///     is locked"). So the row's values are taken at the end, the write runs on its own thread, and the ending path awaits it for
    ///     at most <see cref="HistoryWaitBound"/> on the injected clock. A write that fails on the lock is tried again
    ///     (<see cref="HistoryAttempts"/>); a row is given up only after those attempts, past <see cref="HistoryPendingLimit"/>, on a
    ///     permanent failure, or at host stop — each with one Warning.</para>
    /// </summary>
    private async Task WriteHistoryAsync(PlaybackSession session, SessionPlayback playback, DateTime endedAt)
    {
        var write = StartHistoryWrite(session, playback, endedAt);
        try
        {
            await write.WaitAsync(HistoryWaitBound, _clock).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            _logger.LogInformation("The playback history of session {SessionId} is waiting for the media database (another write holds it); the session ended after {Bound} without it",
                                   session.Id, HistoryWaitBound);
        }
    }

    /// <summary> A history row's values, taken when its session ended. </summary>
    private sealed record HistoryRow(string SessionId, int UserId, int DeviceId, int CatalogItemId, string Title, int LibraryFileId, DateTime StartedAt,
                                     DateTime EndedAt, double StartPosition, double EndPosition, bool Completed, PlayMethod Method, string? VideoNode);

    /// <summary> Starts the history write of an ended session on its own thread; the task never faults. </summary>
    private Task StartHistoryWrite(PlaybackSession session, SessionPlayback playback, DateTime endedAt)
    {
        HistoryRow row;
        try
        {
            // History positions are stored positions (from the container start), like resume points.
            var position = Math.Max(0, playback.ToStored(session.Position));
            var credits  = playback.CreditsStartSeconds is { } c ? playback.ToStored(c) : (double?)null;
            row = new HistoryRow(
                session.Id, session.UserId, session.DeviceId, session.Item.Id,
                session.Item.Title.Length <= 1024 ? session.Item.Title : session.Item.Title[..1024],
                playback.File.Id, session.StartedAt, endedAt, Math.Max(0, playback.ToStored(session.StartPosition)), position,
                // Judged against the version played, as the progress saves are.
                session.CountedPlay || Api.State.PlaybackRules.IsComplete(position, playback.File.DurationSeconds ?? session.Item.DurationSeconds, credits),
                playback.Method switch
                {
                    Decisions.PlaybackMethod.DirectPlay   => PlayMethod.DirectPlay,
                    Decisions.PlaybackMethod.DirectStream => PlayMethod.DirectStream,
                    _                                     => PlayMethod.Transcode,
                },
                // Once a cluster node produced some of its transcoded segments, the producer that wrote most of them
                // (a node's host name, or "local"); null for playback this host produced alone.
                VideoNodeOf(playback.Set));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not write the playback history of session {SessionId}", session.Id);
            return Task.CompletedTask;
        }
        if (_historyWrites.Count >= HistoryPendingLimit)
        {
            _logger.LogWarning("Could not write the playback history of session {SessionId}: {Pending} history writes are already waiting for the media database",
                               session.Id, _historyWrites.Count);
            return Task.CompletedTask;
        }
        var id = Interlocked.Increment(ref _historyWriteIds);
        // Its own thread (LongRunning): the synchronous wait for the lock never holds a thread-pool thread, a request's or the sweeper's.
        var write = Task.Factory.StartNew(() => WriteHistoryWithRetriesAsync(row), CancellationToken.None,
                                          TaskCreationOptions.LongRunning | TaskCreationOptions.DenyChildAttach, TaskScheduler.Default).Unwrap();
        _historyWrites[id] = write;
        _ = write.ContinueWith(_ => _historyWrites.TryRemove(id, out var _), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        return write;
    }

    /// <summary> Writes one history row, again while the database stays locked; never throws. </summary>
    private async Task WriteHistoryWithRetriesAsync(HistoryRow row)
    {
        var stop     = _historyStop.Token;
        var attempts = Math.Max(1, HistoryAttempts);
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                stop.ThrowIfCancellationRequested();
                await WriteHistoryOnceAsync(row, stop).ConfigureAwait(false);
                return;
            }
            catch (Exception ex) when (attempt < attempts && !stop.IsCancellationRequested && IsDatabaseLocked(ex))
            {
                // Microsoft.Data.Sqlite gave up on the lock after one busy_timeout step: try again at once.
                _logger.LogDebug(ex, "The playback history of session {SessionId} waits for the media database (attempt {Attempt} of {Attempts})", row.SessionId, attempt, attempts);
            }
            catch (Exception ex)
            {
                // A purged item (FK), a closed database while turning off … never fails the end of a session; it is said once.
                var reason = stop.IsCancellationRequested ? "the server stopped before the media database was free"
                           : IsDatabaseLocked(ex)         ? $"the media database stayed locked through {attempt} attempts"
                           :                                "the write failed";
                _logger.LogWarning(ex, "Could not write the playback history of session {SessionId} ({Reason})", row.SessionId, reason);
                return;
            }
        }
    }

    /// <summary> SQLITE_BUSY (5) or SQLITE_LOCKED (6), anywhere in the exception chain. </summary>
    private static bool IsDatabaseLocked(Exception ex)
    {
        for (var e = ex; e != null; e = e.InnerException)
            if (e is Microsoft.Data.Sqlite.SqliteException { SqliteErrorCode: 5 or 6 }) return true;
        return false;
    }

    /// <summary> One attempt at a history row: one immediate transaction, then a state-revision bump. </summary>
    private async Task WriteHistoryOnceAsync(HistoryRow row, CancellationToken cancellationToken)
    {
        await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        // This attempt's statements give up on the lock after one busy_timeout step (the connection object is this context's own;
        // the pooled handle is not changed), so a stop or a turn-off is honoured within HistoryAttemptLockWait.
        if (db.Database.GetDbConnection() is Microsoft.Data.Sqlite.SqliteConnection sqlite) sqlite.DefaultTimeout = HistoryAttemptCommandTimeoutSeconds;
        db.Database.SetCommandTimeout(HistoryAttemptCommandTimeoutSeconds);
        // A profile removed while it played. PlayerAdminService.DeleteAsync deletes the profile, its history and its devices,
        // commits, and only then ends the sessions (PlayerRevocations.UserDeleted): its own sessions, and every profile's session on
        // one of its devices (SignedOutBy, Concerns). The row of such a session would be a foreign-key failure (EF Core would log two
        // Errors, then the Warning below). So, inside ONE immediate transaction (SQLite's BEGIN IMMEDIATE: a removal's transaction
        // cannot land between the check and the insert), a removed profile gets no row (the removal deleted its history; a row now
        // would be its only one), and a row whose device was removed keeps the row with the device cleared — as the removal does to
        // the history rows other profiles already had on its devices. Each attempt checks again.
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        if (!await db.PlayerUsers.AnyAsync(user => user.Id == row.UserId, cancellationToken).ConfigureAwait(false))
        {
            _logger.LogDebug("Playback session {SessionId} ended after its profile was removed: no history row", row.SessionId);
            return;
        }
        var deviceId = row.DeviceId > 0 && await db.PlayerDevices.AnyAsync(device => device.Id == row.DeviceId, cancellationToken).ConfigureAwait(false)
            ? row.DeviceId
            : (int?)null;
        db.PlaybackHistory.Add(new PlaybackHistory
        {
            PlayerUserId  = row.UserId,
            CatalogItemId = row.CatalogItemId,
            TitleSnapshot = row.Title,
            LibraryFileId = row.LibraryFileId,
            DeviceId      = deviceId,
            StartedAt     = row.StartedAt,
            EndedAt       = row.EndedAt,
            StartPosition = row.StartPosition,
            EndPosition   = row.EndPosition,
            Completed     = row.Completed,
            PlayMethod    = row.Method,
            VideoNode     = row.VideoNode,
        });
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        _userStates.Bump(row.UserId);
    }

    /******************************************************************
     *  Triggers
     ******************************************************************/

    /// <summary> Ends every session whose lease ran out (the sweeper runs this; tests call it directly). </summary>
    internal async Task<int> SweepAsync()
    {
        var now = Now;
        var expired = All().Where(s => s.ExpiresAt <= now).ToList();
        foreach (var session in expired) await EndAsync(session, PlaybackEndReason.Expired).ConfigureAwait(false);
        return expired.Count;
    }

    /// <inheritdoc/>
    protected override async Task RunWhileEnabledAsync(CancellationToken cancellationToken)
    {
        var interval = _options.SweepInterval > TimeSpan.Zero ? _options.SweepInterval : TimeSpan.FromSeconds(2);
        while (!cancellationToken.IsCancellationRequested)
        {
            // Only while sessions live does the sweeper wake every interval; otherwise it sleeps until one registers
            // (tombstones are pruned then, and at least every 10 minutes) — no timer spins on an idle server.
            var added = Volatile.Read(ref _sessionAdded).Task;
            try
            {
                // Real time paces the sweeper (as the PeriodicTimer did); expiry itself is judged on the session clock.
                if (Count > 0) await Task.Delay(interval, cancellationToken).ConfigureAwait(false);
                else await added.WaitAsync(TimeSpan.FromMinutes(10), cancellationToken).ConfigureAwait(false);
            }
            catch (TimeoutException) { }
            catch (OperationCanceledException) { break; }
            try
            {
                await SweepAsync().ConfigureAwait(false);
                PruneTombstones();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "The playback session sweep failed");
            }
        }
    }

    private void PruneTombstones()
    {
        var cutoff = Now - _options.TombstoneLifetime;
        foreach (var (id, ended) in _ended)
            if (ended.EndedAt < cutoff) _ended.TryRemove(id, out _);
    }

    /// <inheritdoc/>
    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        // The history writes still waiting for the media database (the ends' own, and those of ends before the stop) get the rest
        // of the same bound; then they stop — no row is written after this returns, and each unwritten row says so.
        async Task EndAllAndWriteAsync()
        {
            await EndAllAsync(PlaybackEndReason.Shutdown).ConfigureAwait(false);
            await HistoryWritesSettled().ConfigureAwait(false);
        }
        // Inside the same 15 s — the ends and their writes get the bound less HistoryStopSettle; then the writes are told to stop,
        // and an attempt waiting for the lock gives up within one busy_timeout step (HistoryAttemptLockWait), so no history work outlives
        // this method (an attempt left alone could sit in Microsoft.Data.Sqlite's 30 s busy loop after it returned).
        await EndAllAndWriteAsync().WaitAsync(StopBound - HistoryStopSettle, CancellationToken.None)
                                   .ContinueWith(_ => { }, TaskScheduler.Default).ConfigureAwait(false);
        _historyStop.Cancel();
        await HistoryWritesSettled().WaitAsync(HistoryStopSettle, CancellationToken.None)
                                    .ContinueWith(_ => { }, TaskScheduler.Default).ConfigureAwait(false);
        await base.StopAsync(cancellationToken).ConfigureAwait(false);
    }

    private void OnCredentialChanged(PlayerCredentialChange change)
    {
        // Recorded before the live sessions are read, so a create that registers after this read is refused (Register).
        lock (_sync)
        {
            _recentChanges.Enqueue((Interlocked.Increment(ref _credentialStamp), change));
            while (_recentChanges.Count > 1024 && _recentChanges.TryDequeue(out _)) { }
        }
        // An access change ends the sessions it concerns "access" (their players recreate them; the create checks access again),
        // a sign-out "revoked" — and so does another profile's session on a device the change signed out.
        foreach (var group in All().Where(s => Concerns(change, s)).GroupBy(s => ReasonFor(change, s)))
            EndFromPublisher(group, group.Key, s => TokenRevokedBy(change, s), s => PinRequiredBy(change, s), s => SignedOutBy(change, s));
    }

    /// <summary>
    ///     Whether signing back in to <paramref name="session"/>'s profile needs its PIN after
    ///     <paramref name="change"/> — known only for a change to that profile itself (<see cref="PlayerCredentialChange.HasPin"/>: a PIN set on
    ///     a profile that had none is the case a client's own knowledge misses); null for every other change, which cannot have changed the
    ///     profile's PIN.
    /// </summary>
    /// <remarks>
    ///     And null whenever <see cref="SignedOutBy"/> says no token can be minted on the session's device — a password change,
    ///     "sign out everywhere" or a disable of the profile on its own device, where <c>pinRequired: true</c> would send the
    ///     player's PIN pad into a <c>401</c>.
    /// </remarks>
    internal static bool? PinRequiredBy(PlayerCredentialChange change, PlaybackSession session)
        => change.Kind == PlayerCredentialChangeKind.UserChanged && session.UserId == change.UserId && SignedOutBy(change, session) == null
            ? change.HasPin : null;

    /// <summary> <c>signedOut: "device"</c> — the session's device was signed out. </summary>
    public const string SignedOutDevice = "device";

    /// <summary> <c>signedOut: "profile"</c> — the device is signed in, but may no longer use the session's profile. </summary>
    public const string SignedOutProfile = "profile";

    /// <summary>
    ///     Whether <paramref name="change"/> left <paramref name="session"/>'s device unable to mint any
    ///     token for the session's profile, so a client goes straight to sign-in (<see cref="SignedOutDevice"/>: the device's refresh token
    ///     is revoked — <c>POST /auth/token</c> answers <c>401</c>) or to the profile picker (<see cref="SignedOutProfile"/>: the device is
    ///     signed in, but the profile may no longer be used on it — <c>403 forbidden</c>, <c>PlayerAccountService.MintAsync</c> step 2);
    ///     null when a token can still be minted (with the PIN or silently). Judged from the change alone (a publisher's thread: no database):
    ///     <see cref="PlayerCredentialChange.DeviceIds"/> lists the devices the change signed out or reset — for a profile's sign-out, disable,
    ///     household change or deletion, every live device it signed in on itself.
    /// </summary>
    internal static string? SignedOutBy(PlayerCredentialChange change, PlaybackSession session)
    {
        switch (change.Kind)
        {
            case PlayerCredentialChangeKind.DeviceRevoked:
                return session.DeviceId == change.DeviceId ? SignedOutDevice : null;
            case PlayerCredentialChangeKind.UserDeleted:
                // Its devices are deleted (every profile's session on one is signed out); its session on another account's household
                // device leaves that device signed in, without the profile.
                if (change.DeviceIds.Contains(session.DeviceId)) return SignedOutDevice;
                return session.UserId == change.UserId ? SignedOutProfile : null;
            case PlayerCredentialChangeKind.UserChanged:
                if (change.DeviceIds.Contains(session.DeviceId))
                {
                    if (change.DevicesSignedOut) return SignedOutDevice;
                    // Reset, not signed out (its household flag changed): the profile itself still mints on its own device; another
                    // profile only while the device is still a household device.
                    return session.UserId != change.UserId && change.HouseholdUseEnded ? SignedOutProfile : null;
                }
                // The profile on a device it did not sign in on (another account's household device): signed in still, but no longer for
                // a disabled profile or one that left the household. A password change or "sign out everywhere" leaves it usable there.
                return session.UserId == change.UserId && change.HouseholdUseEnded ? SignedOutProfile : null;
            default:
                return null;
        }
    }

    /// <summary>
    ///     Whether <paramref name="change"/> revoked the access token <paramref name="session"/>'s device holds for
    ///     its profile — so a recreate with it is a certain <c>401</c>. Every credential change that ends a session does: a security change
    ///     of the profile (PIN set, changed or removed; rating or library limits; household flag; disabled; password) bumps its version, and
    ///     every token of it stops working; the devices it resets or signs out lose every token minted on them (another profile's session on
    ///     such a device); a revoked device loses its tokens; a profile switch on a device deletes its tokens for every other profile.
    /// </summary>
    internal static bool TokenRevokedBy(PlayerCredentialChange change, PlaybackSession session) => change.Kind switch
    {
        PlayerCredentialChangeKind.UserChanged or PlayerCredentialChangeKind.UserDeleted
            => session.UserId == change.UserId || change.DeviceIds.Contains(session.DeviceId),
        PlayerCredentialChangeKind.DeviceRevoked
            => session.DeviceId == change.DeviceId,
        PlayerCredentialChangeKind.DeviceProfileSwitched
            => session.DeviceId == change.DeviceId && session.UserId != change.UserId,
        _ => false,
    };

    /// <summary> How a session that <paramref name="change"/> concerns ends. </summary>
    internal static PlaybackEndReason ReasonFor(PlayerCredentialChange change, PlaybackSession session)
    {
        if (change.Cause != PlayerCredentialCause.Access) return PlaybackEndReason.Revoked;
        if (change.Kind is PlayerCredentialChangeKind.UserChanged or PlayerCredentialChangeKind.UserDeleted
            && session.UserId != change.UserId && change.DevicesSignedOut) return PlaybackEndReason.Revoked;
        return PlaybackEndReason.Access;
    }

    /// <summary> Which sessions a credential change ends (the SSE hub's mapping). </summary>
    internal static bool Concerns(PlayerCredentialChange change, PlaybackSession session) => change.Kind switch
    {
        PlayerCredentialChangeKind.UserChanged or PlayerCredentialChangeKind.UserDeleted
            => session.UserId == change.UserId || change.DeviceIds.Contains(session.DeviceId),
        PlayerCredentialChangeKind.DeviceRevoked
            => session.DeviceId == change.DeviceId,
        PlayerCredentialChangeKind.DeviceProfileSwitched
            => session.DeviceId == change.DeviceId && session.UserId != change.UserId,
        _ => false,
    };

    private void OnLeaseOverridden(string pathKey) => EndReading(pathKey);

    private void OnFileEvent(MediaFileEvent change)
    {
        if (change.Kind is not (MediaFileEventKind.Replaced or MediaFileEventKind.Deleted)) return;
        var key = PlaybackLeaseRegistry.KeyOf(change.Path);
        if (_keyframes != null)
            foreach (var fileId in All().Where(s => Reads(s, key)).Select(s => s.Playback.File.Id).Distinct().ToList()) _keyframes.Invalidate(fileId);
        EndReading(key);
    }

    /// <summary> A producer found a source changed on disk: its sessions end (<c>source_changed</c>) and its index goes. </summary>
    private void OnEngineSourceChanged(Ffmpeg.PlaybackInput input)
    {
        _keyframes?.Invalidate(input.Version.FileId);
        EndReading(PlaybackLeaseRegistry.KeyOf(input.Path));
    }

    /// <summary> Ends (off the caller's thread) every session reading the file whose path key is <paramref name="pathKey"/>. </summary>
    private void EndReading(string pathKey) => EndFromPublisher(All().Where(s => Reads(s, pathKey)), PlaybackEndReason.SourceChanged);

    private bool Reads(PlaybackSession session, string pathKey)
    {
        if (PlaybackLeaseRegistry.KeyOf(session.Playback.File.Path) == pathKey) return true;
        return RetiredOf(session).Any(p => PlaybackLeaseRegistry.KeyOf(p.File.Path) == pathKey);
    }

    private void OnFeatureStateChanged(object? sender, MediaServerStateChangedEventArgs args)
    {
        if (args.Current == MediaServerState.On) return;
        _ = Task.Run(() => EndAllAsync(PlaybackEndReason.Disabled));
    }

    /// <inheritdoc/>
    public override void Dispose()
    {
        _engine.SourceChanged -= OnEngineSourceChanged;
        _stopping.Dispose();
        _historyStop.Cancel();   // a history write still waiting stops at its next step
        base.Dispose();
    }
}
