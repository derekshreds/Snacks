using System.Text.Json;
using System.Threading.Channels;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Snacks.MediaServer.Accounts;
using Snacks.MediaServer.Api;
using Snacks.MediaServer.Api.Browse;
using Snacks.MediaServer.Data;
using Snacks.MediaServer.Library;

namespace Snacks.MediaServer.Events;

/// <summary> Tuning of the player event streams (<c>GET /api/media/v1/events</c>). </summary>
public sealed class PlayerEventOptions
{
    /// <summary> Time between <c>:ping</c> comments; the credential is re-validated with every ping (25 s). </summary>
    public TimeSpan PingInterval { get; init; } = TimeSpan.FromSeconds(25);

    /// <summary> Open streams per profile; opening one more closes the oldest. </summary>
    public int MaxConnectionsPerUser { get; init; } = 8;

    /// <summary> Pending events per stream before they collapse into <c>items.changed { all: true }</c>. </summary>
    public int QueueCapacity { get; init; } = 64;

    /// <summary> Longest a single write may wait for a client that stopped reading before the stream is dropped. </summary>
    public TimeSpan WriteTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary> Library changes waiting for the dispatcher before they collapse into <c>items.changed { all: true }</c> for everyone. </summary>
    public int DispatchCapacity { get; init; } = 1024;

    /// <summary>
    ///     A stream closes itself silently once its access token expires within this margin (checked with every ping), so
    ///     the client reconnects with the token its shell refreshed. Keep it below the shell's 60 s refresh skew: with a
    ///     wider margin the reconnect would carry the same, not yet refreshed token and close again at once.
    /// </summary>
    public TimeSpan ExpiryMargin { get; init; } = TimeSpan.FromSeconds(30);
}

/// <summary>
///     The SSE hub behind <c>GET /api/media/v1/events</c>. It keeps the open streams (at most
///     <see cref="PlayerEventOptions.MaxConnectionsPerUser"/> per profile — opening another closes the oldest) and turns the
///     module's in-process publishers into events:
///     <list type="bullet">
///         <item><c>library.changed</c> / <c>items.changed</c> from <see cref="LibraryChangeNotifier"/> and
///               <see cref="LibraryStatusService.LibraryRemoved"/>: only for libraries the stream's profile may use, and
///               <c>items.changed</c> ids filtered by <see cref="PlayerPolicy.VisibleIdsAsync"/> — one query per distinct
///               <see cref="PlayerViewerPolicy.Key"/> per dispatched batch, and only while streams are open. A change to
///               offline titles only (<see cref="LibraryChangeNotifier.CatalogChanged"/>, no library) reaches profiles that
///               may use every library: the visible ids, plus <c>{ all: true }</c> for a rating-restricted profile when some
///               changed id is (now) hidden from it — the signal <c>library.changed</c> gives for library changes;</item>
///         <item><c>userState.changed</c> from <see cref="UserStateNotifier"/>: the <c>StateChange</c>, to that profile's
///               streams only;</item>
///         <item><c>auth.revoked</c> then close: a <see cref="PlayerCredentialNotifier"/> change concerning the stream makes
///               it re-validate its bearer (as does every ping) — only for a real revocation or a user/device
///               <c>Version</c> change. A token that merely runs out (12 h) or was replaced by a newer one of the same
///               profile ends the stream <em>silently</em> (shortly before expiry), so the client reconnects with its
///               refreshed token instead of being signed out; so does a remote stream once remote players are no
///               longer allowed (the reconnect then gets the gate's <c>403</c>);</item>
///         <item><c>server.disabled</c> then close when the media server turns off; on host shutdown streams close
///               silently.</item>
///     </list>
///     Publishers are never blocked: their handlers only post pre-rendered frames into bounded per-stream mailboxes (see
///     <see cref="PlayerEventConnection"/>) or hand library changes to the dispatcher (this service's enabled-period loop).
///     No database context is held while idle — the dispatcher opens one per batch that needs a policy query.
/// </summary>
public sealed class PlayerEventHub : MediaServerBackgroundService
{
    private const int MaxBatch = 256;

    private readonly PlayerEventOptions                       _options;
    private readonly LibraryChangeNotifier                    _libraryChanges;
    private readonly LibraryStatusService                     _libraryStatus;
    private readonly UserStateNotifier                        _userStates;
    private readonly PlayerCredentialNotifier                 _credentials;
    private readonly PlayerAuthenticator                      _authenticator;
    private readonly IDbContextFactory<MediaServerDbContext>  _contextFactory;
    private readonly CatalogRevision                          _catalogRevision;
    private readonly PlayerRequestGate                        _gate;
    private readonly MediaServerSettingsStore                 _settings;
    private readonly TimeProvider                             _clock;
    private readonly CancellationTokenRegistration            _stoppingRegistration;
    private readonly Channel<LibraryWork>                     _work;

    private readonly object                                   _registry = new();
    private readonly Dictionary<long, PlayerEventConnection>  _connections = new();
    private readonly Dictionary<int, List<PlayerEventConnection>> _byUser = new();
    private volatile PlayerEventConnection[]                  _snapshot = [];
    private long _nextId;
    private long _policyQueries;
    private int  _workOverflow;
    private volatile bool _stopping;

    /// <summary> Creates the hub and subscribes it to the module's publishers. </summary>
    /// <param name="feature"> The media server switch (<c>server.disabled</c>; the dispatcher runs only while on). </param>
    /// <param name="options"> Ping interval, caps, capacities. </param>
    /// <param name="libraryChanges"> Committed library changes. </param>
    /// <param name="libraryStatus"> Library status (deleted libraries). </param>
    /// <param name="userStates"> Committed user-state changes. </param>
    /// <param name="credentials"> Committed credential invalidations. </param>
    /// <param name="authenticator"> Re-validates a stream's bearer. </param>
    /// <param name="contextFactory"> mediaserver.db (policy queries and device checks, per batch / per re-check). </param>
    /// <param name="catalogRevision"> The <c>revision</c> reported for a deleted library. </param>
    /// <param name="gate"> The player gate (whether remote players are allowed right now). </param>
    /// <param name="settings"> Media server settings (a save re-checks remote streams at once). </param>
    /// <param name="clock"> Time source (ping timers, token expiry). </param>
    /// <param name="lifetime"> Host lifetime: streams close silently when the host stops (absent outside a host). </param>
    public PlayerEventHub(
        MediaServerFeature                      feature,
        PlayerEventOptions                      options,
        LibraryChangeNotifier                   libraryChanges,
        LibraryStatusService                    libraryStatus,
        UserStateNotifier                       userStates,
        PlayerCredentialNotifier                credentials,
        PlayerAuthenticator                     authenticator,
        IDbContextFactory<MediaServerDbContext> contextFactory,
        CatalogRevision                         catalogRevision,
        PlayerRequestGate                       gate,
        MediaServerSettingsStore                settings,
        TimeProvider                            clock,
        IHostApplicationLifetime?               lifetime = null) : base(feature)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(libraryChanges);
        ArgumentNullException.ThrowIfNull(libraryStatus);
        ArgumentNullException.ThrowIfNull(userStates);
        ArgumentNullException.ThrowIfNull(credentials);
        ArgumentNullException.ThrowIfNull(authenticator);
        ArgumentNullException.ThrowIfNull(contextFactory);
        ArgumentNullException.ThrowIfNull(catalogRevision);
        ArgumentNullException.ThrowIfNull(gate);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(clock);
        _options         = options;
        _libraryChanges  = libraryChanges;
        _libraryStatus   = libraryStatus;
        _userStates      = userStates;
        _credentials     = credentials;
        _authenticator   = authenticator;
        _contextFactory  = contextFactory;
        _catalogRevision = catalogRevision;
        _gate            = gate;
        _settings        = settings;
        _clock           = clock;
        _work = Channel.CreateBounded<LibraryWork>(new BoundedChannelOptions(Math.Max(1, options.DispatchCapacity))
        {
            FullMode     = BoundedChannelFullMode.Wait,   // TryWrite answers false when full; it never waits
            SingleReader = true,
        });

        _libraryChanges.Changed        += OnLibraryChanged;
        _libraryChanges.CatalogChanged += OnCatalogChanged;
        _libraryStatus.LibraryRemoved  += OnLibraryRemoved;
        _userStates.Changed           += OnUserStateChanged;
        _credentials.Changed          += OnCredentialChanged;
        _settings.Saved               += OnSettingsSaved;
        Feature.StateChanged          += OnFeatureStateChanged;
        if (lifetime != null) _stoppingRegistration = lifetime.ApplicationStopping.Register(OnHostStopping);
    }

    /// <summary> Open streams. </summary>
    public int ActiveConnections => _snapshot.Length;

    /// <summary> Policy queries run for <c>items.changed</c> since start (one per distinct restricted policy per batch). </summary>
    internal long PolicyQueries => Interlocked.Read(ref _policyQueries);

    /// <summary> Library changes waiting for the dispatcher. </summary>
    internal int PendingLibraryWork => _work.Reader.Count;

    /// <summary> Open streams of one profile. </summary>
    /// <param name="userId"> The profile. </param>
    public int ConnectionsOf(int userId)
    {
        lock (_registry) return _byUser.TryGetValue(userId, out var list) ? list.Count : 0;
    }

    /******************************************************************
     *  Streams
     ******************************************************************/

    /// <summary>
    ///     Registers a stream for <paramref name="principal"/> (an access principal with a policy). When the profile then has
    ///     more than <see cref="PlayerEventOptions.MaxConnectionsPerUser"/> streams, the oldest are closed (silently).
    /// </summary>
    /// <param name="principal"> The request's access principal. </param>
    /// <param name="accessToken"> The request's bearer (re-validated with every ping). </param>
    /// <param name="remote">
    ///     Whether the client is outside the local network (it passed the gate only because remote players are allowed);
    ///     such a stream ends as soon as they no longer are.
    /// </param>
    public PlayerEventConnection Open(PlayerPrincipal principal, string accessToken, bool remote = false)
    {
        ArgumentNullException.ThrowIfNull(principal);
        var connection = new PlayerEventConnection(Interlocked.Increment(ref _nextId), principal, accessToken,
                                                   _options.QueueCapacity, _clock.GetUtcNow().UtcDateTime, remote);
        var evicted = new List<PlayerEventConnection>();
        lock (_registry)
        {
            if (!_byUser.TryGetValue(connection.UserId, out var list)) _byUser[connection.UserId] = list = new List<PlayerEventConnection>();
            list.Add(connection);
            _connections[connection.Id] = connection;
            while (list.Count > Math.Max(1, _options.MaxConnectionsPerUser))
            {
                var oldest = list[0];
                list.RemoveAt(0);
                _connections.Remove(oldest.Id);
                evicted.Add(oldest);
            }
            _snapshot = _connections.Values.ToArray();
        }
        foreach (var old in evicted) old.Close(finalFrame: null);

        // Turned off (or stopping) between the gate and here: end at once.
        if (_stopping) connection.Close(finalFrame: null);
        else if (!Feature.IsEnabled) connection.Close(PlayerEventFrames.ServerDisabled);
        return connection;
    }

    /// <summary> Writes <paramref name="connection"/>'s stream until it ends, then forgets it. </summary>
    /// <param name="connection"> A stream from <see cref="Open"/>. </param>
    /// <param name="body"> The response body. </param>
    /// <param name="cancellationToken"> Request aborted or host stopping. </param>
    /// <returns> Why it ended (<see cref="PlayerEventEnd.WriteFailed"/>: the caller aborts the connection). </returns>
    public async Task<PlayerEventEnd> RunAsync(PlayerEventConnection connection, Stream body, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connection);
        try
        {
            return await connection.RunAsync(body, _options.PingInterval, _clock, RecheckAsync, _options.WriteTimeout, cancellationToken);
        }
        finally
        {
            Forget(connection);
        }
    }

    /// <summary>
    ///     Sends <paramref name="eventName"/> with <paramref name="payload"/> (serialized like every player response) to every
    ///     open stream of <paramref name="userId"/> — e.g. a playback session's <c>session.ended</c>. Never blocks.
    /// </summary>
    /// <param name="userId"> The profile. </param>
    /// <param name="eventName"> An event name (<see cref="PlayerEventNames"/>). </param>
    /// <param name="payload"> The event's JSON object. </param>
    /// <param name="survivesRevocation">
    ///     Deliver it even when the stream's credential turns out revoked before the next write (it is written just ahead of
    ///     <c>auth.revoked</c>) — only for payloads a narrowed policy would not hide, such as <c>session.ended</c>.
    /// </param>
    /// <returns> Streams the event was posted to. </returns>
    public int PublishToUser(int userId, string eventName, object payload, bool survivesRevocation = false)
    {
        ArgumentException.ThrowIfNullOrEmpty(eventName);
        ArgumentNullException.ThrowIfNull(payload);
        string? frame = null;
        var posted = 0;
        foreach (var connection in _snapshot)
        {
            if (connection.UserId != userId) continue;
            frame ??= PlayerEventFrames.Event(eventName, JsonSerializer.Serialize(payload, payload.GetType(), PlayerJson.Options));
            if (connection.Post(frame, survivesRevocation)) posted++;
        }
        return posted;
    }

    private void Forget(PlayerEventConnection connection)
    {
        lock (_registry)
        {
            if (!_connections.Remove(connection.Id)) return;
            if (_byUser.TryGetValue(connection.UserId, out var list))
            {
                list.Remove(connection);
                if (list.Count == 0) _byUser.Remove(connection.UserId);
            }
            _snapshot = _connections.Values.ToArray();
        }
    }

    private void CloseAll(string? finalFrame)
    {
        foreach (var connection in _snapshot) connection.Close(finalFrame);
    }

    /******************************************************************
     *  Credential Re-checks
     ******************************************************************/

    /// <summary>
    ///     <see langword="null"/> while the stream may go on; else what ends it:
    ///     <list type="bullet">
    ///         <item><c>server.disabled</c> when the media server is off;</item>
    ///         <item><see cref="PlayerEventFrames.SilentClose"/> — no event — when a remote client may no longer connect
    ///               (its reconnect gets the gate's <c>403</c>), when the access token expires within
    ///               <see cref="PlayerEventOptions.ExpiryMargin"/> (the client reconnects with its refreshed token), or when the
    ///               token was replaced by a newer one of the same profile on the same device with no version change;</item>
    ///         <item><c>auth.revoked</c> for a real revocation or version change: <c>reason: "device"</c> when the device is
    ///               no longer signed in (signed out, revoked, its owner disabled, deleted or reset), else <c>"profile"</c>
    ///               (restrictions, PIN or household changed, or another profile was activated on the device — a new access
    ///               token from the device's refresh token works).</item>
    ///     </list>
    /// </summary>
    private async Task<string?> RecheckAsync(PlayerEventConnection connection, CancellationToken cancellationToken)
    {
        // Turning the server off (or stopping the host) closes every stream with its own frame; a re-check racing it must
        // not report a sign-out instead.
        if (_stopping) return null;
        if (!Feature.IsEnabled) return PlayerEventFrames.ServerDisabled;
        if (connection.IsRemote && !_gate.AllowsRemotePlayers) return PlayerEventFrames.SilentClose;

        var now = _clock.GetUtcNow().UtcDateTime;
        if (connection.ExpiresAt is { } expiresAt && now >= expiresAt - _options.ExpiryMargin) return PlayerEventFrames.SilentClose;
        try
        {
            var principal = await _authenticator.ValidateAccessTokenAsync(connection.AccessToken, cancellationToken);
            if (principal is { Policy: not null }
                && principal.UserId == connection.UserId
                && principal.DeviceId == connection.DeviceId
                && principal.Policy.Key == connection.Policy.Key)
                return null;

            return await EndingAsync(connection, now, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // A transient database problem must not sign anyone out; the next ping checks again.
            Log.Warning(ex, "Media server: could not re-check the credential of an event stream");
            return null;
        }
    }

    /// <summary> Why a stream whose (unexpired) bearer no longer validates ends — one query over device, profile and tokens. </summary>
    private async Task<string> EndingAsync(PlayerEventConnection connection, DateTime now, CancellationToken cancellationToken)
    {
        int deviceId = connection.DeviceId, userId = connection.UserId;
        await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken);
        var state = await (from device in db.PlayerDevices.AsNoTracking()
                           join owner in db.PlayerUsers on device.PlayerUserId equals owner.Id
                           where device.Id == deviceId
                           select new
                           {
                               SignedIn      = device.RevokedAt == null && device.ExpiresAt > now && owner.Enabled,
                               DeviceVersion = device.Version,
                               UserVersion   = db.PlayerUsers.Where(user => user.Id == userId).Select(user => (int?)user.Version).FirstOrDefault(),
                               Replaced      = db.PlayerAccessTokens.Any(token => token.PlayerDeviceId == deviceId && token.PlayerUserId == userId && token.ExpiresAt > now),
                           }).FirstOrDefaultAsync(cancellationToken);
        if (state is not { SignedIn: true }) return RevokedFrame("device");

        // Same profile, same versions, and a newer live token of that profile on this device: the stream's token was only
        // replaced (the per-profile token cap retired it) — reconnecting with the current token works.
        if (state.Replaced && state.UserVersion == connection.UserVersion && state.DeviceVersion == connection.DeviceVersion)
            return PlayerEventFrames.SilentClose;
        return RevokedFrame("profile");
    }

    private static string RevokedFrame(string reason) => PlayerEventFrames.Event(PlayerEventNames.AuthRevoked, $"{{\"reason\":\"{reason}\"}}");

    /******************************************************************
     *  Publisher Handlers (publisher threads: post only, never block)
     ******************************************************************/

    private void OnUserStateChanged(UserStateChange change) => PublishToUser(change.UserId, PlayerEventNames.UserStateChanged, change.Payload);

    private void OnCredentialChanged(PlayerCredentialChange change)
    {
        foreach (var connection in _snapshot)
        {
            if (Concerns(change, connection)) connection.RequestRecheck();
        }
    }

    private static bool Concerns(PlayerCredentialChange change, PlayerEventConnection connection) => change.Kind switch
    {
        PlayerCredentialChangeKind.UserChanged or PlayerCredentialChangeKind.UserDeleted
            => connection.UserId == change.UserId || change.DeviceIds.Contains(connection.DeviceId),
        PlayerCredentialChangeKind.DeviceRevoked
            => connection.DeviceId == change.DeviceId,
        PlayerCredentialChangeKind.DeviceProfileSwitched
            => connection.DeviceId == change.DeviceId && connection.UserId != change.UserId,
        _ => true,
    };

    private void OnSettingsSaved()
    {
        // "Allow players outside my local network" may have been turned off: re-check remote streams now, not at the next ping.
        foreach (var connection in _snapshot)
        {
            if (connection.IsRemote) connection.RequestRecheck();
        }
    }

    private void OnLibraryChanged(LibraryChange change) => Enqueue(new LibraryWork(change, 0, null));

    private void OnCatalogChanged(CatalogChange change) => Enqueue(new LibraryWork(null, 0, change));

    private void OnLibraryRemoved(int libraryId) => Enqueue(new LibraryWork(null, libraryId, null));

    private void Enqueue(LibraryWork work)
    {
        if (_snapshot.Length == 0) return;   // nobody listens: no work, no query
        if (!_work.Writer.TryWrite(work)) Interlocked.Exchange(ref _workOverflow, 1);
    }

    private void OnFeatureStateChanged(object? sender, MediaServerStateChangedEventArgs args)
    {
        if (args.Current == MediaServerState.On || _stopping) return;
        CloseAll(PlayerEventFrames.ServerDisabled);
        while (_work.Reader.TryRead(out _)) { }
    }

    private void OnHostStopping()
    {
        _stopping = true;
        CloseAll(finalFrame: null);
    }

    /******************************************************************
     *  Library Dispatcher (runs while the media server is on)
     ******************************************************************/

    /// <inheritdoc/>
    protected override async Task RunWhileEnabledAsync(CancellationToken cancellationToken)
    {
        var reader = _work.Reader;
        var batch  = new List<LibraryWork>();
        while (await reader.WaitToReadAsync(cancellationToken))
        {
            batch.Clear();
            while (batch.Count < MaxBatch && reader.TryRead(out var work)) batch.Add(work);
            var overflow = Interlocked.Exchange(ref _workOverflow, 0) == 1;
            try
            {
                await DispatchAsync(batch, overflow, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                // Without the policy query nothing can be filtered: tell every stream to revalidate everything.
                Log.Warning(ex, "Media server: could not dispatch a library change to event streams");
                foreach (var connection in _snapshot) connection.Post(PlayerEventFrames.ItemsChangedAll);
            }
        }
    }

    /// <summary>
    ///     Fans one batch of library changes out: per stream, <c>library.changed</c> for each library its profile may use,
    ///     then <c>items.changed</c> — <c>{ all: true }</c> when a usable library changed too much (or the batch has more than
    ///     200 ids, or the dispatcher overflowed), else the visible ids (if any).
    /// </summary>
    internal async Task DispatchAsync(IReadOnlyList<LibraryWork> batch, bool overflow, CancellationToken cancellationToken)
    {
        var connections = _snapshot;
        if (connections.Length == 0) return;

        var libraries   = new SortedDictionary<int, (long Revision, bool Removed)>();
        var allChanged  = new HashSet<int>();
        var ids         = new HashSet<int>();
        var catalogIds  = new HashSet<int>();   // of changes that reached no library (offline titles)
        var catalogAll  = false;
        foreach (var work in batch)
        {
            if (work.Change is { } change)
            {
                var revision = libraries.TryGetValue(change.LibraryId, out var known) ? Math.Max(known.Revision, change.Revision) : change.Revision;
                libraries[change.LibraryId] = (revision, known.Removed);
                if (change.AllItems) allChanged.Add(change.LibraryId);
                else ids.UnionWith(change.ItemIds);
            }
            else if (work.Catalog is { } catalog)
            {
                if (catalog.AllItems) catalogAll = true;
                else catalogIds.UnionWith(catalog.ItemIds);
            }
            else
            {
                libraries[work.RemovedLibraryId] = (_catalogRevision.Value, true);
                allChanged.Add(work.RemovedLibraryId);
            }
        }
        ids.UnionWith(catalogIds);
        if (ids.Count > LibraryChangeNotifier.MaxItemIds)
        {
            allChanged.UnionWith(libraries.Keys);
            catalogAll |= catalogIds.Count > 0;
            ids.Clear();
            catalogIds.Clear();
        }

        // One policy query per distinct restricted policy; unrestricted profiles see every id as is.
        var visibleByKey = new Dictionary<string, int[]>(StringComparer.Ordinal);
        if (ids.Count > 0)
        {
            var policies = connections.Where(c => !c.Policy.IsUnrestricted)
                                      .GroupBy(c => c.Policy.Key, StringComparer.Ordinal)
                                      .Select(group => group.First().Policy)
                                      .ToList();
            if (policies.Count > 0)
            {
                await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken);
                foreach (var policy in policies)
                {
                    Interlocked.Increment(ref _policyQueries);
                    var visible = await PlayerPolicy.VisibleIdsAsync(db, policy, ids, cancellationToken);
                    visibleByKey[policy.Key] = visible.Order().ToArray();
                }
            }
        }
        var everyId = ids.Order().ToArray();

        foreach (var connection in connections)
        {
            var policy = connection.Policy;
            var text   = new System.Text.StringBuilder();
            if (overflow) text.Append(PlayerEventFrames.ItemsChangedAll);
            foreach (var (libraryId, (revision, removed)) in libraries)
            {
                if (!CanUse(policy, libraryId)) continue;
                text.Append(PlayerEventFrames.Event(PlayerEventNames.LibraryChanged, removed
                    ? $"{{\"libraryId\":{libraryId},\"revision\":{revision},\"removed\":true}}"
                    : $"{{\"libraryId\":{libraryId},\"revision\":{revision}}}"));
            }

            if (!overflow)
            {
                var visible = policy.IsUnrestricted ? everyId : visibleByKey.GetValueOrDefault(policy.Key, []);
                // Offline titles are visible only to profiles that may use every library. A rating-restricted one also
                // learns that something it cannot see (any more) changed — what library.changed tells it for libraries.
                var catalogWide = policy.AllLibraries
                                  && (catalogAll || (!policy.IsUnrestricted && catalogIds.Any(id => Array.BinarySearch(visible, id) < 0)));
                if (catalogWide || allChanged.Any(libraryId => CanUse(policy, libraryId)))
                {
                    text.Append(PlayerEventFrames.ItemsChangedAll);
                }
                else if (visible.Length > 0)
                {
                    text.Append(PlayerEventFrames.Event(PlayerEventNames.ItemsChanged, $"{{\"ids\":[{string.Join(',', visible)}]}}"));
                }
            }

            if (text.Length > 0) connection.Post(text.ToString());
        }
    }

    private static bool CanUse(PlayerViewerPolicy policy, int libraryId) => policy.AllLibraries || policy.LibraryIds.Contains(libraryId);

    /******************************************************************
     *  Disposal
     ******************************************************************/

    /// <inheritdoc/>
    public override void Dispose()
    {
        _libraryChanges.Changed        -= OnLibraryChanged;
        _libraryChanges.CatalogChanged -= OnCatalogChanged;
        _libraryStatus.LibraryRemoved  -= OnLibraryRemoved;
        _userStates.Changed           -= OnUserStateChanged;
        _credentials.Changed          -= OnCredentialChanged;
        _settings.Saved               -= OnSettingsSaved;
        Feature.StateChanged          -= OnFeatureStateChanged;
        _stoppingRegistration.Dispose();
        CloseAll(finalFrame: null);
        base.Dispose();
    }

    /// <summary> A library change, a change to offline titles only, or a deleted library, waiting for the dispatcher. </summary>
    /// <param name="Change"> The library change, if this is one. </param>
    /// <param name="RemovedLibraryId"> The deleted library (when neither <paramref name="Change"/> nor <paramref name="Catalog"/> is set). </param>
    /// <param name="Catalog"> The change to offline titles only, if this is one. </param>
    internal readonly record struct LibraryWork(LibraryChange? Change, int RemovedLibraryId, CatalogChange? Catalog);
}
