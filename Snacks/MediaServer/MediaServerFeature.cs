using Snacks.MediaServer.Data;

namespace Snacks.MediaServer;

/// <summary> Run state of the optional media server. </summary>
public enum MediaServerState
{
    /// <summary> Not running: disabled in settings, cluster worker node, or not initialized yet. </summary>
    Off,

    /// <summary> Being enabled: storage paths are prepared and the database migrated. </summary>
    Starting,

    /// <summary> Running: routes answer, workers run, the database may be used. </summary>
    On,

    /// <summary> Enabling failed (see <see cref="MediaServerFeature.LastError"/>); behaves like <see cref="Off"/>. </summary>
    Error,
}

/// <summary> Arguments of <see cref="MediaServerFeature.StateChanged"/>. </summary>
public sealed class MediaServerStateChangedEventArgs : EventArgs
{
    /// <summary> Creates the arguments. </summary>
    /// <param name="previous"> State before the change. </param>
    /// <param name="current"> State after the change. </param>
    public MediaServerStateChangedEventArgs(MediaServerState previous, MediaServerState current)
    {
        Previous = previous;
        Current  = current;
    }

    /// <summary> State before the change. </summary>
    public MediaServerState Previous { get; }

    /// <summary> State after the change. </summary>
    public MediaServerState Current { get; }
}

/// <summary>
///     The media server's on/off switch and lifetime. <see cref="IsEnabled"/> is true only after
///     the storage paths were created and verified and <c>mediaserver.db</c> was migrated; it is
///     always false on a cluster worker node and while the setting is off. Enabling and
///     disabling happen at runtime without a restart:
///     <list type="bullet">
///         <item>Transitions are single-flighted: concurrent <see cref="ApplyAsync"/> calls run one at a time.</item>
///         <item>Enabling prepares <see cref="MediaServerSettings.MetadataPath"/> and
///               <see cref="MediaServerSettings.TranscodeCachePath"/> (created + write-probed), then
///               initializes the database (stale migration lock cleared → migrate → WAL).
///               Failures leave the feature in <see cref="MediaServerState.Error"/> with <see cref="LastError"/>.</item>
///         <item>Disabling flips <see cref="IsEnabled"/> first (routes answer <c>server_disabled</c>
///               immediately), then cancels <see cref="EnabledToken"/> so workers stop.</item>
///         <item>The idle pooled connections are released only after every worker run has ended
///               (at most <see cref="WorkerStopBound"/>); a run still going then keeps them, with a Warning naming its worker.</item>
///     </list>
///     Background work derives from <see cref="MediaServerBackgroundService"/> (or awaits
///     <see cref="WaitForEnabledAsync"/>) so nothing runs while the feature is off.
/// </summary>
public sealed class MediaServerFeature : IDisposable
{
    private readonly MediaServerSettingsStore _settings;
    private readonly IClusterRoleSource       _cluster;
    private readonly MediaServerPaths         _paths;
    private readonly MediaServerDatabase      _database;
    private readonly SemaphoreSlim            _transition = new(1, 1);
    private readonly object                   _sync       = new();

    private MediaServerState         _state = MediaServerState.Off;
    private string?                  _lastError;
    private CancellationTokenSource? _lifetime;
    private TaskCompletionSource     _enabledSignal = NewSignal();
    private (string Metadata, string TranscodeCache)? _preparedPaths;
    private volatile bool            _initialized;
    private volatile bool            _shutDown;
    private readonly List<WorkerRun> _runs = new();   // under _sync: the worker runs in progress

    /// <summary>
    ///     How long turning the media server off waits for the workers' runs to end before it gives up
    ///     releasing the database's idle connections. A run ends soon after its token is canceled: the database calls it can be inside wait at
    ///     most the connections' <c>busy_timeout</c> (5 s, <see cref="Data.MediaServerConnectionInterceptor.ConnectionPragmas"/>) for a lock,
    ///     and this is twice that.
    /// </summary>
    internal static readonly TimeSpan WorkerStopBound = TimeSpan.FromSeconds(10);

    /// <summary> Test hook: the clock <see cref="WorkerStopBound"/> is timed on (null: the system's). Null in production. </summary>
    internal TimeProvider? StopWaitClock { get; set; }

    /// <summary> Creates the feature (off until <see cref="InitializeAsync"/>). </summary>
    /// <param name="settings"> Media server settings. </param>
    /// <param name="cluster"> Cluster role (worker nodes never run the media server). </param>
    /// <param name="paths"> Storage locations. </param>
    /// <param name="database"> Database lifecycle. </param>
    public MediaServerFeature(
        MediaServerSettingsStore settings,
        IClusterRoleSource       cluster,
        MediaServerPaths         paths,
        MediaServerDatabase      database)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(cluster);
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(database);
        _settings = settings;
        _cluster  = cluster;
        _paths    = paths;
        _database = database;

        _cluster.RoleChanged += OnClusterRoleChanged;
    }

    /******************************************************************
     *  State
     ******************************************************************/

    /// <summary> Current run state. </summary>
    public MediaServerState State
    {
        get { lock (_sync) return _state; }
    }

    /// <summary> Whether the media server is running (routes, workers and database available). </summary>
    public bool IsEnabled => State == MediaServerState.On;

    /// <summary> Why the last enable failed (<see cref="MediaServerState.Error"/>), else <see langword="null"/>. </summary>
    public string? LastError
    {
        get { lock (_sync) return _lastError; }
    }

    /// <summary> Whether this instance is a cluster worker node (the media server is then forced off). </summary>
    public bool IsNodeRole => _cluster.IsNodeMode;

    /// <summary>
    ///     Token of the current enabled period: canceled the moment the media server is disabled
    ///     (or on shutdown). Already canceled while the feature is not <see cref="MediaServerState.On"/>.
    /// </summary>
    public CancellationToken EnabledToken
    {
        get { lock (_sync) return _lifetime?.Token ?? new CancellationToken(canceled: true); }
    }

    /// <summary>
    ///     Raised after every state change (synchronously, outside internal locks). Handlers must
    ///     be quick and must not throw; exceptions are logged and swallowed.
    /// </summary>
    public event EventHandler<MediaServerStateChangedEventArgs>? StateChanged;

    /******************************************************************
     *  Lifecycle
     ******************************************************************/

    /// <summary>
    ///     First evaluation at startup (called by <see cref="MediaServerStartupService"/> after the
    ///     cluster configuration was loaded). Enables the media server when the settings say so and
    ///     the instance is not a worker node.
    /// </summary>
    /// <param name="cancellationToken"> Host startup token. </param>
    public Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        _initialized = true;
        return ApplyAsync(cancellationToken);
    }

    /// <summary>
    ///     Re-evaluates the desired state (settings enabled and not a worker node) and transitions
    ///     to it. Call after saving settings; cluster role changes call it automatically. Never
    ///     throws for enable failures — those end in <see cref="MediaServerState.Error"/>.
    /// </summary>
    /// <param name="cancellationToken"> Cancels waiting for / running the transition. </param>
    public async Task ApplyAsync(CancellationToken cancellationToken = default)
    {
        if (!_initialized) return;

        await _transition.WaitAsync(cancellationToken);
        try
        {
            if (_shutDown) return;

            var settings = _settings.Current;
            if (settings.Enabled && !_cluster.IsNodeMode)
                await StartOrRefreshAsync(settings, cancellationToken);
            else
                await StopAsync(_cluster.IsNodeMode ? "cluster worker node" : "disabled in settings");
        }
        finally
        {
            _transition.Release();
        }
    }

    /// <summary>
    ///     Waits until the media server is enabled and returns that enabled period's token
    ///     (canceled when it is disabled again). Returns immediately when already enabled.
    /// </summary>
    /// <param name="cancellationToken"> Stops waiting (e.g. host shutdown). </param>
    public async Task<CancellationToken> WaitForEnabledAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            Task signal;
            lock (_sync)
            {
                if (_state == MediaServerState.On && _lifetime != null) return _lifetime.Token;
                signal = _enabledSignal.Task;
            }
            await signal.WaitAsync(cancellationToken);
        }
    }

    /// <summary> Stops the media server for host shutdown (settings are left untouched). </summary>
    /// <param name="cancellationToken"> Host stop token. </param>
    public async Task ShutdownAsync(CancellationToken cancellationToken = default)
    {
        _shutDown = true;
        try
        {
            await _transition.WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            // A transition is still running and the host is out of time; cancel workers anyway.
            CancelLifetime();
            return;
        }

        try { await StopAsync("shutting down"); }
        finally { _transition.Release(); }
    }

    /// <summary> Unsubscribes from cluster role changes and cancels the enabled period. </summary>
    public void Dispose()
    {
        _cluster.RoleChanged -= OnClusterRoleChanged;
        CancelLifetime();
    }

    /******************************************************************
     *  Transitions
     ******************************************************************/

    private async Task StartOrRefreshAsync(MediaServerSettings settings, CancellationToken cancellationToken)
    {
        var wanted = (Metadata: _paths.ResolveMetadataPath(settings), TranscodeCache: _paths.ResolveTranscodeCachePath(settings));

        if (State == MediaServerState.On)
        {
            if (_preparedPaths == wanted) return;

            // Storage moved while running: verify the new locations before anything writes there.
            var storageError = PrepareStorage(wanted.Metadata, wanted.TranscodeCache, _paths);
            if (storageError == null)
            {
                _preparedPaths = wanted;
                Log.Information("Media server: storage moved to {Metadata} / {Cache}", wanted.Metadata, wanted.TranscodeCache);
                return;
            }

            await StopAsync("storage unavailable");
            Fail(storageError);
            return;
        }

        SetState(MediaServerState.Starting, error: null);
        try
        {
            var storageError = PrepareStorage(wanted.Metadata, wanted.TranscodeCache, _paths);
            if (storageError != null)
            {
                Fail(storageError);
                return;
            }

            await _database.InitializeAsync(cancellationToken);
            _preparedPaths = wanted;

            MediaServerState previous;
            lock (_sync)
            {
                previous       = _state;
                _lifetime      = new CancellationTokenSource();
                _state         = MediaServerState.On;
                _lastError     = null;
                _enabledSignal.TrySetResult();
            }
            RaiseStateChanged(previous, MediaServerState.On);
            Log.Information("Media server: enabled (database {Database}, metadata {Metadata}, transcode cache {Cache})",
                            _database.DatabasePath, wanted.Metadata, wanted.TranscodeCache);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            SetState(MediaServerState.Off, error: null);
            _database.ReleaseConnections();
            throw;
        }
        catch (Exception ex)
        {
            _database.ReleaseConnections();
            Fail($"Could not initialize {_database.DatabasePath}: {ex.Message}", ex);
        }
    }

    // Async — the idle connections are released only after the workers' runs have ended. Every caller
    // already awaits (ApplyAsync, ShutdownAsync, StartOrRefreshAsync), all under _transition; none runs inside a worker run (a run never
    // awaits ApplyAsync or ShutdownAsync: they are called by the settings endpoint, the host's start/stop and a cluster role change, the
    // last on its own Task.Run, OnClusterRoleChanged), so a Stop never waits for its own caller.
    private async Task StopAsync(string reason)
    {
        MediaServerState previous;
        CancellationTokenSource? lifetime;
        lock (_sync)
        {
            previous   = _state;
            lifetime   = _lifetime;
            _lifetime  = null;
            _state     = MediaServerState.Off;
            _lastError = null;
            if (_enabledSignal.Task.IsCompleted) _enabledSignal = NewSignal();
        }
        _preparedPaths = null;

        // Routes already answer server_disabled (IsEnabled is false); now stop the workers.
        CancelSource(lifetime);

        if (previous == MediaServerState.Off) return;
        await ReleaseConnectionsAfterRunsAsync();
        RaiseStateChanged(previous, MediaServerState.Off);
        if (previous == MediaServerState.On)
            Log.Information("Media server: disabled ({Reason})", reason);
    }

    /// <summary>
    ///     Releases the database's idle pooled connections once no worker run is in progress — clearing the
    ///     pool while a run that began in the period just ended still opens connections raced the provider's connection activation (a handle
    ///     disposed under a live connection). Waits at most <see cref="WorkerStopBound"/>; a run still going then keeps the connections (no
    ///     release at all) and a Warning names its worker.
    /// </summary>
    private async Task ReleaseConnectionsAfterRunsAsync()
    {
        WorkerRun[] running;
        lock (_sync) running = _runs.ToArray();   // no run can start now: TryBeginRun needs the current period, and it has ended
        if (running.Length > 0)
        {
            try
            {
                await Task.WhenAll(running.Select(run => run.Ended)).WaitAsync(WorkerStopBound, StopWaitClock ?? TimeProvider.System);
            }
            catch (TimeoutException)
            {
                var workers = string.Join(", ", running.Where(run => !run.Ended.IsCompleted).Select(run => run.Worker).Distinct());
                Log.Warning("Media server: {Workers} still running {Bound} after the media server was turned off; its idle database connections are left open",
                            workers, WorkerStopBound);
                return;
            }
        }
        _database.ReleaseConnections();
    }

    /// <summary>
    ///     Registers a worker run of the enabled period <paramref name="enabledToken"/> belongs to, so turning
    ///     the media server off waits for it before releasing the database's connections. Refused (<see langword="null"/>) when that period has
    ///     already ended — checked under the same lock that ends it, so no run starts after the release began waiting.
    /// </summary>
    /// <param name="enabledToken"> The token <see cref="WaitForEnabledAsync"/> returned. </param>
    /// <param name="worker"> The worker's name (for the Warning). </param>
    /// <returns> The run (dispose it when the run ends), or <see langword="null"/>. </returns>
    internal WorkerRun? TryBeginRun(CancellationToken enabledToken, string worker)
    {
        lock (_sync)
        {
            if (_state != MediaServerState.On || _lifetime == null || _lifetime.Token != enabledToken) return null;
            var run = new WorkerRun(this, worker);
            _runs.Add(run);
            return run;
        }
    }

    /// <summary> One worker run in progress (<see cref="TryBeginRun"/>). </summary>
    internal sealed class WorkerRun : IDisposable
    {
        private readonly MediaServerFeature   _feature;
        private readonly TaskCompletionSource _ended = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal WorkerRun(MediaServerFeature feature, string worker)
        {
            _feature = feature;
            Worker   = worker;
        }

        /// <summary> The worker's name. </summary>
        internal string Worker { get; }

        /// <summary> Completes when the run has ended. </summary>
        internal Task Ended => _ended.Task;

        /// <summary> Ends the run. </summary>
        public void Dispose()
        {
            lock (_feature._sync) _feature._runs.Remove(this);
            _ended.TrySetResult();
        }
    }

    private void Fail(string message, Exception? exception = null)
    {
        SetState(MediaServerState.Error, message);
        if (exception != null) Log.Error(exception, "Media server: could not be enabled — {Error}", message);
        else                   Log.Error("Media server: could not be enabled — {Error}", message);
    }

    private void SetState(MediaServerState next, string? error)
    {
        MediaServerState previous;
        lock (_sync)
        {
            previous   = _state;
            _state     = next;
            _lastError = error;
        }
        if (previous != next) RaiseStateChanged(previous, next);
    }

    private void CancelLifetime()
    {
        CancellationTokenSource? lifetime;
        lock (_sync)
        {
            lifetime  = _lifetime;
            _lifetime = null;
            if (_state == MediaServerState.On) _state = MediaServerState.Off;
        }
        CancelSource(lifetime);
    }

    /******************************************************************
     *  Helpers
     ******************************************************************/

    /// <summary> Creates/verifies both storage directories; returns an error message or <see langword="null"/>. </summary>
    private static string? PrepareStorage(string metadataPath, string transcodeCachePath, MediaServerPaths paths)
    {
        var metadata = MediaServerStorage.Prepare(metadataPath);
        if (!metadata.IsUsable) return $"Metadata path: {metadata.Error}";

        if (MediaServerStorage.TranscodeCacheProblem(transcodeCachePath, metadataPath, paths.WorkDirectory, paths.ConfigDirectory, []) is { } problem)
            return $"Transcode cache path: {problem}";
        var cache = MediaServerStorage.Prepare(transcodeCachePath);
        if (!cache.IsUsable) return $"Transcode cache path: {cache.Error}";

        return null;
    }

    private static void CancelSource(CancellationTokenSource? source)
    {
        // Not disposed: workers may still hold (or link to) the token.
        if (source == null) return;
        try { source.Cancel(); }
        catch (AggregateException ex) { Log.Warning(ex, "Media server: a worker's cancellation callback failed"); }
    }

    private void RaiseStateChanged(MediaServerState previous, MediaServerState current)
    {
        var handlers = StateChanged;
        if (handlers == null) return;
        foreach (EventHandler<MediaServerStateChangedEventArgs> handler in handlers.GetInvocationList())
        {
            try { handler(this, new MediaServerStateChangedEventArgs(previous, current)); }
            catch (Exception ex) { Log.Warning(ex, "Media server: a StateChanged handler failed"); }
        }
    }

    private void OnClusterRoleChanged()
    {
        if (!_initialized) return;
        _ = Task.Run(async () =>
        {
            try { await ApplyAsync(); }
            catch (Exception ex) { Log.Warning(ex, "Media server: re-evaluating after a cluster role change failed"); }
        });
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}
