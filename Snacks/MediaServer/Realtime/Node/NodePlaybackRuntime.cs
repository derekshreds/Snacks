using Snacks.MediaServer.Playback.Encoders;
using Snacks.MediaServer.Playback.Ffmpeg;
using Snacks.Models;
using Snacks.Services;
using Snacks.Services.Cluster;

namespace Snacks.MediaServer.Realtime.Node;

/// <summary> Tunables of <see cref="NodePlaybackRuntime"/>. </summary>
public sealed class NodePlaybackOptions
{
    /// <summary> Longest the self-tests may take after the gate opens, in total (bounded). </summary>
    public TimeSpan SelfTestBudget { get; set; } = TimeSpan.FromSeconds(20);

    /// <summary>
    ///     The node's encoder registry options (its results live in <c>{work}/config/cluster-playback/playback/encoders.json</c>).
    ///     <see cref="PlaybackEncoderOptions.BenchmarkWhenEnabled"/> is irrelevant here: the runtime runs the self-tests itself.
    /// </summary>
    public PlaybackEncoderOptions Registry { get; set; } = new() { BenchmarkBudget = TimeSpan.FromSeconds(20) };

    /// <summary> Folder (under the work directory) of the node's playback state. </summary>
    public string StateFolder { get; set; } = Path.Combine("config", "cluster-playback");

    /// <summary> Test hook: replaces the environment probe (encoder preference already applied by the hook). </summary>
    internal Func<ClusterConfig, CancellationToken, Task<PlaybackEnvironment>>? EnvironmentOverride { get; set; }

    /// <summary> Test hook: replaces <c>ffmpeg -hwaccels</c>. </summary>
    internal Func<CancellationToken, Task<IReadOnlyList<string>>>? HwAccelsOverride { get; set; }

    /// <summary> Test hook: replaces the self-tests (default: <see cref="PlaybackEncoderRegistry.BenchmarkAsync"/>). </summary>
    internal Func<PlaybackEncoderRegistry, CancellationToken, Task>? SelfTestOverride { get; set; }
}

/// <summary>
///     The node side of cluster playback: watches the node playback gate
///     (<see cref="NodePlaybackGate"/>) and, only while it is open, runs this node's encoder self-tests and tone-mapper
///     validation in the background and advertises the results through <see cref="ClusterPlaybackAdvertisement"/> (the
///     heartbeat's optional <c>capabilities.playback</c>). While the gate is closed nothing runs, nothing is probed, nothing is
///     written and nothing is advertised. Registered by <see cref="ClusterPlaybackNodeRegistration.AddClusterPlaybackNode"/>,
///     independent of the media server switch (which is always off on nodes); never touches <c>mediaserver.db</c>.
/// </summary>
/// <remarks>
///     The self-tests run once per gate opening (results are cached per ffmpeg build in the node's own
///     <c>encoders.json</c>, so a reopen re-uses passes and retries only transient failures), sequentially, one ffmpeg at a
///     time, within <see cref="NodePlaybackOptions.SelfTestBudget"/>, off every request and heartbeat thread. Closing the gate
///     cancels them and kills their processes. The chunk executor reads <see cref="Environment"/> and
///     <see cref="Slots"/> and counts its chunks on <see cref="NodePlaybackActivity"/>.
/// </remarks>
public sealed class NodePlaybackRuntime : IHostedService, IAsyncDisposable
{
    private readonly IClusterPlaybackHost _host;
    private readonly ClusterPlaybackAdvertisement _advertisement;
    private readonly NodePlaybackActivity _activity;
    private readonly FfmpegCapabilityService _ffmpeg;
    private readonly IPlaybackBinaries _binaries;
    private readonly NodePlaybackOptions _options;
    private readonly ILogger<NodePlaybackRuntime>? _logger;
    private readonly object _sync = new();

    private bool _open;
    private bool _started;
    private string _preference = ClusterConfig.PlaybackEncoderAuto;
    private CancellationTokenSource? _period;
    private Task _probe = Task.CompletedTask;
    private Task[] _drains = [];                                     // drains of closed periods still running (under _sync)
    private PlaybackEncoderRegistry? _registry;
    private PlaybackEnvironment? _environment;
    private IReadOnlyList<string> _hwaccels = [];
    private ToneMapperCapabilities? _toneMappers;
    private string _state = NodePlaybackStates.Testing;
    private DateTime? _testedAt;
    private int _probeRuns;

    /// <summary> Creates the runtime (DI). </summary>
    /// <param name="host"> The cluster (configuration, devices, work directory). </param>
    /// <param name="advertisement"> Where the advertisement is published. </param>
    /// <param name="activity"> Playback activity (the batch-priority hook reads it). </param>
    /// <param name="ffmpeg"> The transcoder's ffmpeg inventory. </param>
    /// <param name="options"> Tunables. </param>
    /// <param name="logger"> Logger. </param>
    /// <param name="binaries"> The ffmpeg the node's probes and self-tests run (default <see cref="PlaybackBinaries.Default"/>). </param>
    public NodePlaybackRuntime(IClusterPlaybackHost host, ClusterPlaybackAdvertisement advertisement, NodePlaybackActivity activity,
                               FfmpegCapabilityService ffmpeg, NodePlaybackOptions options, ILogger<NodePlaybackRuntime>? logger = null,
                               IPlaybackBinaries? binaries = null)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(advertisement);
        ArgumentNullException.ThrowIfNull(activity);
        ArgumentNullException.ThrowIfNull(ffmpeg);
        ArgumentNullException.ThrowIfNull(options);
        _host          = host;
        _advertisement = advertisement;
        _activity      = activity;
        _ffmpeg        = ffmpeg;
        _options       = options;
        _logger        = logger;
        _binaries      = binaries ?? PlaybackBinaries.Default;
        Slots          = new NodePlaybackSlots(() => _host.Config, () => _host.LocalDevices);
    }

    /******************************************************************
     *  State
     ******************************************************************/

    /// <summary> Whether the node playback gate is open now. </summary>
    public bool IsOpen
    {
        get { lock (_sync) return _open; }
    }

    /// <summary> The node's playback environment (preference applied), once probed in this gate period; else null. </summary>
    public PlaybackEnvironment? Environment
    {
        get { lock (_sync) return _open ? _environment : null; }
    }

    /// <summary> The node's encoder registry of this gate period (traits of its encoders), else null. </summary>
    public PlaybackEncoderRegistry? Registry
    {
        get { lock (_sync) return _open ? _registry : null; }
    }

    /// <summary> The node's own playback slot enforcement. </summary>
    public NodePlaybackSlots Slots { get; }

    /// <summary> The tone mappers this gate period validated (a chunk may use only these), else null. </summary>
    public ToneMapperCapabilities? ToneMappers
    {
        get { lock (_sync) return _open ? _toneMappers : null; }
    }

    /// <summary> <see cref="NodePlaybackStates"/> of this gate period (<c>testing</c> while closed or not yet tested). </summary>
    public string State
    {
        get { lock (_sync) return _open ? _state : NodePlaybackStates.Testing; }
    }

    /// <summary> Chunks this node runs at once at most (the advertised <c>maxConcurrentChunks</c>; 0 while closed). </summary>
    public int MaxConcurrentChunks => IsOpen ? _advertisement.Current?.MaxConcurrentChunks ?? 0 : 0;

    /// <summary>
    ///     This node's own playback-chunk slots for its own dashboard
    ///     (<c>GET /api/cluster-admin/status</c> → <c>playbackSlots</c>, through
    ///     <see cref="ClusterPlaybackAdvertisement.NodeSlotUsage"/>): the chunks it encodes now per device against the caps it
    ///     advertises — the devices of its usable encoders, as the master lists them, plus any device still running a chunk —
    ///     and the state of its self-tests. Null while the gate is closed.
    /// </summary>
    internal NodePlaybackSlotUsage? OwnSlotUsage()
    {
        string state;
        lock (_sync)
        {
            if (!_open) return null;
            state = _state;
        }
        var advert  = _advertisement.Current;
        var running = Slots.RunningByDevice();
        var devices = (advert == null ? [] : ClusterChunkPlacement.EncoderDevices(advert))
                      .Concat(running.Keys.Order(StringComparer.Ordinal))
                      .Distinct(StringComparer.Ordinal)
                      .Select(device => new DevicePlaybackSlotUsage
                      {
                          DeviceId = device,
                          Used     = running.GetValueOrDefault(device),
                          Capacity = advert?.Devices?.FirstOrDefault(d => d != null && d.DeviceId == device)?.MaxConcurrency ?? 0,
                      })
                      .ToList();
        return new NodePlaybackSlotUsage
        {
            NodeId   = _host.Config?.NodeId ?? "",
            Used     = devices.Sum(d => d.Used),
            Capacity = devices.Sum(d => d.Capacity),
            State    = state,
            Devices  = devices,
        };
    }

    /// <summary>
    ///     Raised (synchronously, outside the runtime's lock) after the gate opened (<see langword="true"/>) or closed
    ///     (<see langword="false"/>) — a preference change is a close then an open. The chunk service cancels its running
    ///     chunks and clears its folder on it. Handlers must be quick and must not throw.
    /// </summary>
    public event Action<bool>? OpenChanged;

    /// <summary> The self-test run of the current gate period (tests wait for it). </summary>
    internal Task ProbeCompletion
    {
        get { lock (_sync) return _probe; }
    }

    /// <summary> How many times the environment was probed since start (tests: a closed gate never probes). </summary>
    internal int ProbeRuns => Volatile.Read(ref _probeRuns);

    /// <summary> Folder of the node's playback state (created only when the gate opens). </summary>
    public string StateDirectory => Path.Combine(_host.WorkDirectory, _options.StateFolder);

    /******************************************************************
     *  IHostedService
     ******************************************************************/

    /// <summary> Evaluates the gate (the cluster configuration is loaded by now: ClusterService starts first) and follows it. </summary>
    /// <param name="cancellationToken"> Unused. </param>
    public Task StartAsync(CancellationToken cancellationToken)
    {
        lock (_sync)
        {
            if (_started) return Task.CompletedTask;
            _started = true;
        }
        _host.ConfigApplied += Apply;
        Apply();
        return Task.CompletedTask;
    }

    /// <summary> Closes the gate period (cancels self-tests, kills their processes, clears the advertisement). </summary>
    /// <param name="cancellationToken"> Bounds the wait. </param>
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _host.ConfigApplied -= Apply;
        Task probe;
        PlaybackEncoderRegistry? registry;
        bool closed;
        lock (_sync)
        {
            _started = false;
            probe    = _probe;
            closed   = _open;
            registry = CloseLocked("the host is stopping");
        }
        if (closed) RaiseOpenChanged(false);
        await DrainAsync(probe, registry, cancellationToken).ConfigureAwait(false);
        // And the drains of periods closed earlier (each bounded: 15 s for its probe, 10 s for its registry).
        Task[] drains;
        lock (_sync) drains = _drains;
        try { await Task.WhenAll(drains).WaitAsync(cancellationToken).ConfigureAwait(false); }
        catch (Exception) { /* stopping: their outcome no longer matters */ }
    }

    /// <inheritdoc/>
    public async ValueTask DisposeAsync() => await StopAsync(CancellationToken.None).ConfigureAwait(false);

    /******************************************************************
     *  Gate
     ******************************************************************/

    /// <summary> Re-evaluates the gate after a configuration change (ClusterService.ConfigApplied). Never throws. </summary>
    internal void Apply()
    {
        try
        {
            var config     = _host.Config;
            var reason     = NodePlaybackGate.ClosedReason(config);
            var preference = config?.EffectivePlaybackEncoder ?? ClusterConfig.PlaybackEncoderAuto;
            Task? drainProbe = null;
            PlaybackEncoderRegistry? drainRegistry = null;
            bool closed = false, opened = false;
            lock (_sync)
            {
                if (!_started) return;
                if (reason != null)
                {
                    if (!_open) return;
                    drainProbe    = _probe;
                    drainRegistry = CloseLocked(reason);
                    closed        = true;
                }
                else if (_open && preference == _preference)
                {
                    // Same period: only the device caps may have changed — republish (cheap, no probe).
                    PublishLocked();
                    return;
                }
                else
                {
                    if (_open)
                    {
                        drainProbe    = _probe;
                        drainRegistry = CloseLocked("the playback encoder preference changed");
                        closed        = true;
                    }
                    OpenLocked(config!, preference);
                    opened = true;
                }
            }
            // Chunks of a closed period are cancelled (also on a preference change: close, then open).
            if (closed) RaiseOpenChanged(false);
            if (opened) RaiseOpenChanged(true);
            if (drainProbe != null || drainRegistry != null)
            {
                // Remembered, so StopAsync waits for it (fire-and-forget, a closed period's registry could save after the host stopped).
                var drain = DrainAsync(drainProbe ?? Task.CompletedTask, drainRegistry, CancellationToken.None);
                lock (_sync) _drains = [.. _drains.Where(d => !d.IsCompleted), drain];
            }
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Cluster playback: applying the cluster configuration failed");
        }
    }

    private void OpenLocked(ClusterConfig config, string preference)
    {
        _open        = true;
        _preference  = preference;
        _environment = null;
        _toneMappers = null;
        _hwaccels    = [];
        _state       = NodePlaybackStates.Testing;
        _testedAt    = null;
        _period      = new CancellationTokenSource();
        _registry    = new PlaybackEncoderRegistry(_options.Registry, () => StateDirectory, EnvironmentFor, _logger, _binaries);
        _advertisement.NodeSlotUsage = OwnSlotUsage;
        _activity.SetAccepting(true);
        PublishLocked();
        var token = _period.Token;
        _probe = Task.Run(() => ProbeAsync(config, token), CancellationToken.None);
        _logger?.LogInformation("Cluster playback: this node accepts playback chunks (encoders: {Preference}); self-testing its encoders", preference);
    }

    /// <summary> Ends the gate period; returns the registry to dispose (outside the lock). </summary>
    private PlaybackEncoderRegistry? CloseLocked(string reason)
    {
        if (!_open)
        {
            _advertisement.Publish(null);
            return null;
        }
        _open = false;
        try { _period?.Cancel(); } catch (ObjectDisposedException) { /* gone */ }
        _period = null;
        var registry = _registry;
        _registry    = null;
        _environment = null;
        _toneMappers = null;
        _advertisement.Publish(null);
        _advertisement.NodeSlotUsage = null;
        _activity.SetAccepting(false);
        _logger?.LogInformation("Cluster playback: this node no longer accepts playback chunks ({Reason})", reason);
        return registry;
    }

    private void RaiseOpenChanged(bool open)
    {
        try { OpenChanged?.Invoke(open); }
        catch (Exception ex) { _logger?.LogWarning(ex, "Cluster playback: a gate handler failed"); }
    }

    private static async Task DrainAsync(Task probe, PlaybackEncoderRegistry? registry, CancellationToken cancellationToken)
    {
        registry?.Stop();                                                      // kills running self-test processes now
        try { await probe.WaitAsync(TimeSpan.FromSeconds(15), cancellationToken).ConfigureAwait(false); }
        catch (Exception) { /* cancelled, timed out or failed: its outcome no longer matters */ }
        if (registry != null) await registry.DisposeAsync().ConfigureAwait(false);
    }

    /******************************************************************
     *  Self-tests
     ******************************************************************/

    private Task<PlaybackEnvironment> EnvironmentFor(CancellationToken cancellationToken)
    {
        PlaybackEnvironment? known;
        lock (_sync) known = _environment;
        return known != null ? Task.FromResult(known) : ProbeEnvironmentAsync(_host.Config, cancellationToken);
    }

    private async Task<PlaybackEnvironment> ProbeEnvironmentAsync(ClusterConfig config, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _probeRuns);
        if (_options.EnvironmentOverride is { } stub) return await stub(config, cancellationToken).ConfigureAwait(false);
        // With this node's detected devices (its GPU vendor encoders); a gate that opens while the transcoder's
        // detection still runs waits for it (bounded), or the node would offer its CPU only until the gate opens again.
        if (!OperatingSystem.IsMacOS()) await WaitForDetectionAsync(cancellationToken).ConfigureAwait(false);
        var probed   = await new PlaybackCapabilityProbe(_ffmpeg, () => _host.LocalDevices, _binaries).GetAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
        var encoders = await _ffmpeg.GetVideoEncodersAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
        var libx264  = encoders.Any(e => string.Equals(e.Encoder, PlaybackEncoders.Libx264, StringComparison.OrdinalIgnoreCase));
        return NodePlaybackEnvironment.ApplyPreference(probed, config.EffectivePlaybackEncoder, libx264);
    }

    /// <summary> Waits (at most <see cref="DetectionWait"/>) until the transcoder's hardware detection has listed a device. </summary>
    private async Task WaitForDetectionAsync(CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow + DetectionWait;
        while (DateTime.UtcNow < deadline)
        {
            IReadOnlyList<HardwareDevice> devices;
            try { devices = _host.LocalDevices; }
            catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException) { return; }
            if (devices.Count > 0) return;
            await Task.Delay(TimeSpan.FromMilliseconds(250), cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary> The longest a node's first probe waits for the transcoder's hardware detection. </summary>
    internal static readonly TimeSpan DetectionWait = TimeSpan.FromSeconds(20);

    private async Task ProbeAsync(ClusterConfig config, CancellationToken period)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(period);
        budget.CancelAfter(_options.SelfTestBudget);
        PlaybackEncoderRegistry? registry;
        lock (_sync) registry = _registry;
        if (registry == null) return;
        try
        {
            var environment = await ProbeEnvironmentAsync(config, budget.Token).ConfigureAwait(false);
            var hwaccels    = _options.HwAccelsOverride is { } hw
                ? await hw(budget.Token).ConfigureAwait(false)
                : await NodePlaybackEnvironment.HwAccelsAsync(_binaries.Ffmpeg, budget.Token).ConfigureAwait(false);
            lock (_sync)
            {
                if (period.IsCancellationRequested) return;
                _environment = environment;
                _hwaccels    = hwaccels;
                PublishLocked();
            }
            registry.UseEnvironment(environment);
            registry.ForgetResults(all: false);                              // transient failures run again at every opening
            if (_options.SelfTestOverride is { } selfTest) await selfTest(registry, budget.Token).ConfigureAwait(false);
            else await registry.BenchmarkAsync(budget.Token).ConfigureAwait(false);
            ToneMapperCapabilities? mappers = null;
            try { mappers = await registry.ToneMappersAsync(budget.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (!period.IsCancellationRequested) { /* out of budget: none advertised */ }
            lock (_sync)
            {
                if (period.IsCancellationRequested) return;
                _toneMappers = mappers;
                _testedAt    = DateTime.UtcNow;
                // A GPU vendor's encoder counts only once it passed (libx264 beside it keeps the node ready).
                var usable   = NodePlaybackAdvertisementBuilder.OfferedEncoders(environment).Any(e => NodePlaybackAdvertisementBuilder.Offers(e, registry.Result(e)));
                _state       = usable ? NodePlaybackStates.Ready : NodePlaybackStates.Failed;
                PublishLocked();
                _logger?.LogInformation("Cluster playback: self-tests finished — {State}: {Encoders}", _state,
                                        string.Join(", ", _advertisement.Current?.Encoders.Select(e => $"{e.Encoder} (usable {e.Usable}, forced IDRs {e.ForcedIdrReliable}, init stable {e.InitStable})") ?? []));
            }
        }
        catch (OperationCanceledException) when (period.IsCancellationRequested)
        {
            // The gate closed meanwhile.
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Cluster playback: the self-tests failed");
            lock (_sync)
            {
                if (period.IsCancellationRequested) return;
                _state    = NodePlaybackStates.Failed;
                _testedAt = DateTime.UtcNow;
                PublishLocked();
            }
        }
    }

    /// <summary> Publishes a fresh advertisement snapshot of the current period (never mutates a published one). </summary>
    private void PublishLocked()
    {
        if (!_open)
        {
            _advertisement.Publish(null);
            return;
        }
        var registry = _registry;
        var environment = _environment;
        IReadOnlyCollection<EncoderSelfTest>? tests = null;
        IReadOnlyDictionary<string, SpeedEntry>? speeds = null;
        if (registry != null && environment != null)
        {
            // With the HEVC encoder's HDR self-test (advertised as hdr10).
            tests  = NodePlaybackAdvertisementBuilder.OfferedEncoders(environment).Select(registry.Result)
                         .Concat(NodePlaybackAdvertisementBuilder.OfferedEncoders(environment).Where(PlaybackEncoders.IsHevc).Select(registry.HdrResult))
                         .Where(r => r != null).Select(r => r!).ToList();
            speeds = registry.Speeds;
        }
        IReadOnlyList<HardwareDevice> devices;
        try { devices = _host.LocalDevices; }
        catch (Exception) { devices = []; }
        _advertisement.Publish(NodePlaybackAdvertisementBuilder.Build(new NodePlaybackAdvertisementBuilder.Input(
            _host.Config, devices, _state, environment, _hwaccels, tests, speeds, _toneMappers, _testedAt)));
    }
}
