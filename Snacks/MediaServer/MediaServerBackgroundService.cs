using Microsoft.Extensions.Hosting;

namespace Snacks.MediaServer;

/// <summary>
///     Base class for every media-server background worker. Registered like any hosted service,
///     but does <b>nothing</b> while the media server is off: <see cref="RunWhileEnabledAsync"/>
///     starts only after <see cref="MediaServerFeature"/> is enabled, receives a token that is
///     canceled when the feature is disabled or the host stops, and is started again on the next
///     enable. A failing run is logged and retried after <see cref="RestartDelay"/> instead of
///     stopping the host.
///     <para>A run that fails is retried after <see cref="FirstRestartDelay"/> (1 s), doubling while it keeps failing at once, at most
///     <see cref="RestartDelay"/> (30 s) — waiting the whole 30 s after any failure would leave the worker down for half a minute after one
///     transient error at boot (a busy database): the event streams, the playback-session sweeper, or the media jobs (Home's previews, a
///     detail's seek thumbnails). The failure is kept (<see cref="LastFailure"/>) so a caller waiting for the worker can say why it is not
///     running.</para>
///     <para>The back-off starts over only after a healthy run — one that went on for <see cref="HealthyRun"/> (5 min) before it failed.
///     Starting it over after any run of 30 s would restart a worker that fails every ~31 s after 1 s each time (an error logged every
///     ~32 s, for ever); such a worker backs off 1, 2, 4 … 30 s like one that fails at once. The first restart after a healthy run (and
///     the very first) still comes after 1 s.</para>
///     <para>A run is timed on the clock's monotonic timestamp (<see cref="TimeProvider.GetElapsedTime(long)"/>), as its restart waits are
///     (timers) — on the wall clock (<see cref="TimeProvider.GetUtcNow"/>) a clock step during a run (an NTP correction at boot) could make a
///     short run look healthy and start the back-off over, or a healthy one look short. And a new enabled period (the media server turned
///     off and on again) starts the back-off over: the failures of the period before never put off the first restart of the next (else,
///     after a disable, a worker that had backed off to 30 s would wait 30 s after its first failure of the new period).</para>
///     <para>Each run is registered with <see cref="MediaServerFeature"/> while it is in progress, so
///     turning the media server off releases the database's pooled connections only after it has ended.</para>
/// </summary>
public abstract class MediaServerBackgroundService : BackgroundService
{
    /// <summary> Creates the worker. </summary>
    /// <param name="feature"> The media server feature switch. </param>
    protected MediaServerBackgroundService(MediaServerFeature feature)
    {
        ArgumentNullException.ThrowIfNull(feature);
        Feature = feature;
    }

    /// <summary> The media server feature switch. </summary>
    protected MediaServerFeature Feature { get; }

    /// <summary> The longest delay before restarting <see cref="RunWhileEnabledAsync"/> after it threw (the back-off's cap). </summary>
    protected virtual TimeSpan RestartDelay => TimeSpan.FromSeconds(30);

    /// <summary> The first restart's delay after a failure; doubled per failure in a row, at most <see cref="RestartDelay"/>. </summary>
    protected virtual TimeSpan FirstRestartDelay => TimeSpan.FromSeconds(1);

    /// <summary>
    ///     How long a run must go on before it fails for that failure to start the back-off over (a healthy run); a
    ///     failure after a shorter run counts as one more in a row.
    /// </summary>
    protected virtual TimeSpan HealthyRun => TimeSpan.FromMinutes(5);

    /// <summary>
    ///     Test hook: the clock the runs are timed on and the restarts wait on (default: the system's). Runs are timed on its timestamp, not
    ///     its wall time.
    /// </summary>
    internal TimeProvider Time { get; set; } = TimeProvider.System;

    private Exception? _lastFailure;
    private int _failedRuns;

    /// <summary> The last exception a run threw (null: none did). </summary>
    public Exception? LastFailure => Volatile.Read(ref _lastFailure);

    /// <summary> Runs that threw so far. </summary>
    public int FailedRuns => Volatile.Read(ref _failedRuns);

    /// <summary> The restart delay after the <paramref name="failures"/>th failure in a row. </summary>
    internal static TimeSpan RestartDelayAfter(int failures, TimeSpan first, TimeSpan longest)
    {
        if (first >= longest) return longest;
        var delay = first.Ticks << Math.Clamp(failures - 1, 0, 30);
        return delay <= 0 || delay >= longest.Ticks ? longest : TimeSpan.FromTicks(delay);
    }

    /// <summary> Name used in log messages. </summary>
    protected virtual string WorkerName => GetType().Name;

    /// <summary>
    ///     The worker's body for one enabled period. Runs only while the media server is enabled;
    ///     <paramref name="cancellationToken"/> is canceled when it is disabled or the host stops.
    ///     Returning early (before cancellation) parks the worker until the next enabled period.
    /// </summary>
    /// <param name="cancellationToken"> Canceled on disable or shutdown. </param>
    protected abstract Task RunWhileEnabledAsync(CancellationToken cancellationToken);

    /// <inheritdoc/>
    protected sealed override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Yield so host startup never waits on a worker.
        await Task.Yield();

        var failuresInRow = 0;
        CancellationToken? lastPeriod = null;
        while (!stoppingToken.IsCancellationRequested)
        {
            CancellationToken enabledToken;
            try
            {
                enabledToken = await Feature.WaitForEnabledAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            // Each enabled period has its own token; a new one (off, then on again) starts the back-off over.
            if (lastPeriod is { } last && last != enabledToken) failuresInRow = 0;
            lastPeriod = enabledToken;

            // The run is registered with the feature, which releases the database's connections on
            // disable or shutdown only after it has ended. Refused when the period ended meanwhile: wait for the next one.
            var run = Feature.TryBeginRun(enabledToken, WorkerName);
            if (run == null) continue;

            using var period = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, enabledToken);
            var started = Time.GetTimestamp();
            try
            {
                try
                {
                    await RunWhileEnabledAsync(period.Token);
                }
                finally
                {
                    run.Dispose();
                }
            }
            catch (OperationCanceledException) when (period.IsCancellationRequested)
            {
                // Disabled or shutting down — the normal way out.
            }
            catch (Exception ex)
            {
                // Only a healthy run (HealthyRun) before the failure starts the back-off over; timed on the clock's timestamp
                // (monotonic), as the restart waits are.
                failuresInRow = Time.GetElapsedTime(started) >= HealthyRun ? 1 : failuresInRow + 1;
                Volatile.Write(ref _lastFailure, ex);
                Interlocked.Increment(ref _failedRuns);
                var delay = RestartDelayAfter(failuresInRow, FirstRestartDelay, RestartDelay);
                Log.Error(ex, "Media server: {Worker} failed; restarting in {Delay}", WorkerName, delay);
                await DelayQuietly(delay, Time, period.Token);
                continue;
            }
            failuresInRow = 0;

            // Finished on its own while still enabled: wait for this period to end instead of spinning.
            if (!period.IsCancellationRequested)
                await DelayQuietly(Timeout.InfiniteTimeSpan, Time, period.Token);
        }
    }

    private static async Task DelayQuietly(TimeSpan delay, TimeProvider time, CancellationToken cancellationToken)
    {
        try { await Task.Delay(delay, time, cancellationToken); }
        catch (OperationCanceledException) { }
    }
}

/// <summary>
///     Hosted service that evaluates the media server at startup — after the cluster configuration
///     is loaded, because <c>AddSnacksMediaServer()</c> is registered after <c>ClusterService</c> —
///     and stops it on shutdown.
/// </summary>
public sealed class MediaServerStartupService : IHostedService
{
    private readonly MediaServerFeature _feature;

    /// <summary> Creates the startup service. </summary>
    /// <param name="feature"> The media server feature switch. </param>
    public MediaServerStartupService(MediaServerFeature feature)
    {
        ArgumentNullException.ThrowIfNull(feature);
        _feature = feature;
    }

    /// <inheritdoc/>
    public Task StartAsync(CancellationToken cancellationToken) => _feature.InitializeAsync(cancellationToken);

    /// <inheritdoc/>
    public Task StopAsync(CancellationToken cancellationToken) => _feature.ShutdownAsync(cancellationToken);
}
