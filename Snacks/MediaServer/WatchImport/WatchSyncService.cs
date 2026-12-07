namespace Snacks.MediaServer.WatchImport;

/// <summary> Tunables and test seams of <see cref="WatchSyncService"/>. </summary>
public sealed class WatchSyncOptions
{
    /// <summary> How often the schedule is looked at. </summary>
    public TimeSpan Tick { get; set; } = TimeSpan.FromMinutes(1);
}

/// <summary>
///     The opt-in scheduled watch-history sync (off by default; Media Server → Import watch history): every
///     <see cref="WatchSourceConfig.IntervalHours"/> hours after its last run, a source whose schedule is on re-imports the accounts
///     mapped before into their profiles (<see cref="WatchImportService.SyncAsync"/>) — additive as an import from the page, never
///     creating a profile. Inert, like every module worker, while the media server is off.
/// </summary>
public sealed class WatchSyncService : MediaServerBackgroundService
{
    private readonly WatchImportService _imports;
    private readonly WatchImportStore _store;
    private readonly WatchSyncOptions _options;
    private readonly TimeProvider _clock;
    private readonly ILogger<WatchSyncService>? _logger;

    /// <summary> Creates the service (DI). </summary>
    /// <param name="feature"> The media server switch. </param>
    /// <param name="imports"> The import. </param>
    /// <param name="store"> Schedules and last runs. </param>
    /// <param name="options"> Tunables. </param>
    /// <param name="clock"> Time source. </param>
    /// <param name="logger"> Logger. </param>
    public WatchSyncService(MediaServerFeature feature, WatchImportService imports, WatchImportStore store, WatchSyncOptions options, TimeProvider clock,
                            ILogger<WatchSyncService>? logger = null)
        : base(feature)
    {
        _imports = imports ?? throw new ArgumentNullException(nameof(imports));
        _store   = store ?? throw new ArgumentNullException(nameof(store));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _clock   = clock ?? throw new ArgumentNullException(nameof(clock));
        _logger  = logger;
    }

    /// <inheritdoc/>
    protected override string WorkerName => "watch-history sync";

    /// <inheritdoc/>
    protected override async Task RunWhileEnabledAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try { await Task.Delay(_options.Tick, _clock, cancellationToken).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
            foreach (var kind in Enum.GetValues<WatchSourceKind>())
            {
                var config = _store.Get(kind);
                if (!config.ScheduleEnabled || config.Mappings.Count == 0) continue;
                if (config.LastRun is { } last && _clock.GetUtcNow().UtcDateTime < last.At + TimeSpan.FromHours(config.IntervalHours)) continue;
                try
                {
                    await _imports.SyncAsync(kind, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    _logger?.LogWarning(ex, "Watch sync: {Source} failed", WatchSources.Wire(kind));
                }
            }
        }
    }
}
