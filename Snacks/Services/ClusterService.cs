namespace Snacks.Services;

using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging;
using Snacks.Data;
using Snacks.Hubs;
using Snacks.Models;
using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;

/// <summary>
///     Orchestrates the distributed encoding cluster — heartbeat monitoring,
///     job dispatch, file transfer coordination, and crash recovery. Delegates
///     discovery to <see cref="ClusterDiscoveryService"/>, chunked transfers to
///     <see cref="ClusterFileTransferService"/>, and node-side job execution to
///     <see cref="ClusterNodeJobService"/>.
///
///     <para><b>Architecture:</b></para>
///     <list type="bullet">
///       <item>
///           <description>Master mode: Coordinates jobs, dispatches to worker nodes, monitors health</description>
///       </item>
///       <item>
///           <description>Node mode: Receives jobs, encodes, reports progress/completion</description>
///       </item>
///       <item><description>Standalone: No clustering, all encoding is local</description></item>
///     </list>
///
///     <para><b>Resilience Features:</b></para>
///     <list type="bullet">
///       <item><description>Chunked file transfer with SHA256 hash verification</description></item>
///       <item><description>Resume support for uploads and downloads</description></item>
///       <item><description>Crash recovery via SQLite database on startup</description></item>
///       <item><description>Persistent completion tracking on nodes</description></item>
///       <item><description>Graceful shutdown with transfer completion</description></item>
///       <item><description>Node temp file TTL cleanup</description></item>
///     </list>
/// </summary>
public sealed class ClusterService : IHostedService, IDisposable
{
    /******************************************************************
     *  Dependencies
     ******************************************************************/

    private readonly TranscodingService                        _transcodingService;
    private readonly FfprobeService                            _ffprobeService;
    private readonly FileService                               _fileService;
    private readonly IHubContext<TranscodingHub>                _hubContext;
    private readonly IHttpClientFactory                        _httpClientFactory;
    private readonly MediaFileRepository                       _mediaFileRepo;
    private readonly StateTransitionService                    _stateTransitions;
    private readonly NotificationService                       _notificationService;
    private readonly IntegrationService                        _integrationService;
    private readonly ConcurrentDictionary<string, ClusterNode> _nodes = new();
    private readonly ConcurrentDictionary<string, WorkItem>    _remoteJobs         = new();
    private readonly ConcurrentDictionary<string, bool>        _activeDownloads    = new();
    private readonly ConcurrentDictionary<string, bool>        _activeUploads      = new();

    /// <summary>
    ///     Authoritative store for every per-slot reservation in the cluster.
    ///     Replaces the historical scheme where slot truth was scattered across
    ///     <c>ClusterNode.ActiveJobs</c>, <c>_activeUploads</c>,
    ///     <c>_activeDownloads</c>, <c>_remoteJobs</c>, and worker heartbeats.
    ///     During the migration period the ledger is shadow-tracked alongside
    ///     <c>ClusterNode.ActiveJobs</c>; queries still read from the legacy
    ///     <c>ActiveJobs</c> list. See <see cref="Slots.SlotLedger"/> for the
    ///     full contract.
    /// </summary>
    internal readonly Snacks.Services.Slots.SlotLedger _slotLedger;

    /// <summary>
    ///     Optional cluster-wide throttle for upload/download concurrency and
    ///     bandwidth. Set from constructor injection; null on slave-only
    ///     deployments (the master is the only side that needs to throttle).
    ///     The Networking settings tab feeds this service.
    /// </summary>
    private readonly Snacks.Services.Cluster.TransferThrottle? _transferThrottle;
    /// <summary> This instance's playback advertisement holder (also the media server's local playback cap); null in tests. </summary>
    private readonly Snacks.Services.Cluster.ClusterPlaybackAdvertisement? _playbackAdvertisement;
    private readonly ConcurrentDictionary<string, int>         _downloadRetryCounts = new();
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _jobCts = new();
    private readonly ConcurrentDictionary<string, StateTransitionService.TransitionScope> _activeTransitions = new();

    /// <summary>
    ///     Snapshot of the encoder options each remote job was dispatched under, keyed by jobId.
    ///     Read by the completion path so the master interprets the worker's reply against the
    ///     same options the worker actually used. Without this, every read of
    ///     <c>_transcodingService.GetLastOptions()</c> picked up whatever was current on the
    ///     master at that moment — a settings save, a Re-evaluate, or any in-flight options
    ///     mutation between dispatch and completion would silently flip the keep/delete and
    ///     output-path decisions for jobs already encoding.
    /// </summary>
    private readonly ConcurrentDictionary<string, EncoderOptions> _dispatchedOptions = new();

    /// <summary>
    ///     Tracks jobs accepted under shared-storage mode keyed by jobId. Holds
    ///     the master's expected output path so <c>HandleRemoteCompletionAsync</c>
    ///     can skip the download phase and finalize from the shared file directly.
    ///     Cleared as part of normal job teardown (completion, cancel, or dispatch
    ///     failure) — never persisted, since a master crash invalidates the in-flight
    ///     job and recovery re-dispatches under whichever mode is currently
    ///     negotiated.
    /// </summary>
    private readonly ConcurrentDictionary<string, string> _sharedJobOutputPaths = new();

    /// <summary>
    ///     Tracks in-flight dispatch tasks keyed by work-item ID so the loop
    ///     can reap completed ones for hygiene. Multiple dispatches to the
    ///     same node coexist — slot capacity is gated by <see cref="HasFreeSlot"/>,
    ///     not by counting tasks here.
    /// </summary>
    private readonly ConcurrentDictionary<string, Task>          _activeDispatchTasks = new();
    private readonly ConcurrentDictionary<string, DateTime>      _nodeDispatchCooldowns = new();
    private readonly ConcurrentDictionary<string, int>           _nodeConsecutiveFailures = new();

    /// <summary>
    ///     Worker-only cache of the master's authoritative cluster view. The
    ///     worker can't piggyback on the master's hub broadcasts (each node
    ///     runs its own SignalR hub), so a background timer polls the master's
    ///     <c>/api/cluster/cluster-state</c> on each heartbeat tick, diffs the
    ///     result against this cache, and re-broadcasts deltas on the worker's
    ///     own hub. The dashboard's existing
    ///     <c>WorkerConnected</c>/<c>WorkerUpdated</c>/<c>WorkerDisconnected</c>/<c>NodeSettingsChanged</c>
    ///     handlers then patch a worker UI live without the user having to refresh.
    ///     Both fields stay <see langword="null"/> on master and standalone instances.
    /// </summary>
    private List<ClusterNode>?   _cachedMasterNodes;
    private NodeSettingsConfig?  _cachedMasterNodeSettings;
    private readonly object      _masterCacheLock = new();
    private readonly string _configPath;
    private readonly string _workDir;
    private readonly JsonSerializerOptions _jsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented               = true,
        PropertyNamingPolicy        = JsonNamingPolicy.CamelCase
    };

    /******************************************************************
     *  Sub-Services
     ******************************************************************/

    private readonly ClusterDiscoveryService     _discovery;
    private readonly ClusterFileTransferService  _fileTransfer;
    private readonly ClusterNodeJobService       _nodeJobs;

    /******************************************************************
     *  Internal State
     ******************************************************************/

    private ClusterConfig            _config = new();
    private NodeSettingsConfig       _nodeSettingsConfig = new();
    private readonly string          _nodeSettingsPath;
    private Timer?                   _heartbeatTimer;
    private Timer?                   _dispatchTimer;
    private Timer?                   _stuckWatchdogTimer;
    private CancellationTokenSource? _cts;

    /// <summary> 1 while a heartbeat callback is in flight — Timer offers no overlap protection itself. </summary>
    private int _heartbeatRunning;

    /// <summary>
    ///     Nodes whose heartbeat probe is still in flight. Each node has at most one: a node that does not answer keeps
    ///     its probe (and its own timeout) without holding back the next round, or any other node's heartbeat.
    /// </summary>
    private readonly ConcurrentDictionary<string, byte> _heartbeatProbes = new(StringComparer.Ordinal);

    /// <summary>
    ///     Serializes everything that acts on heartbeat results — a round's timeout/removal pass and each probe's
    ///     result — so node state, remote-job reconciliation and requeues never interleave, as when they ran in one loop.
    /// </summary>
    private readonly SemaphoreSlim _heartbeatApply = new(1, 1);
    private TaskCompletionSource     _recoveryComplete = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly SemaphoreSlim   _dispatchLock = new(1, 1);

    /// <summary> Completes when crash recovery of remote jobs has finished on startup. </summary>
    public Task RecoveryCompleteTask => _recoveryComplete.Task;

    /******************************************************************
     *  Constructor
     ******************************************************************/

    /// <summary>
    ///     Initialises the orchestrator and all sub-services, wiring shared state
    ///     such as the node registry and cluster configuration.
    /// </summary>
    private readonly EncodeHistoryRepository _encodeHistoryRepo;

    private readonly Snacks.Services.Routing.JobKindRouters _routers;
    private readonly Snacks.Services.Routing.ScoreContext _scoreContext;

    private readonly ILogger<ClusterService>? _log;

    public ClusterService(
        TranscodingService transcodingService,
        FfprobeService ffprobeService,
        FileService fileService,
        IHubContext<TranscodingHub> hubContext,
        IHttpClientFactory httpClientFactory,
        MediaFileRepository mediaFileRepo,
        StateTransitionService stateTransitions,
        IntegrationService integrationService,
        NotificationService notificationService,
        EncodeHistoryRepository encodeHistoryRepo,
        Snacks.Services.Routing.JobKindRouters routers,
        FfmpegCapabilityService ffmpegCapabilities,
        Snacks.Services.Cluster.TransferThrottle? transferThrottle = null,
        ILogger<ClusterService>? logger = null,
        Snacks.Services.Cluster.ClusterPlaybackAdvertisement? playbackAdvertisement = null)
    {
        _transferThrottle = transferThrottle;
        _playbackAdvertisement = playbackAdvertisement;
        _transcodingService  = transcodingService;
        _ffprobeService      = ffprobeService;
        _fileService         = fileService;
        _hubContext          = hubContext;
        _httpClientFactory   = httpClientFactory;
        _mediaFileRepo       = mediaFileRepo;
        _stateTransitions    = stateTransitions;
        _notificationService = notificationService;
        _encodeHistoryRepo   = encodeHistoryRepo;
        _integrationService  = integrationService;
        _routers             = routers;
        _log                 = logger;

        transcodingService.SetExternalDispatchGate(() => ShouldDispatchExternal);

        _workDir = _fileService.GetWorkingDirectory();
        var configDir = Path.Combine(_workDir, "config");
        Directory.CreateDirectory(configDir);
        _configPath       = Path.Combine(configDir, "cluster.json");
        _nodeSettingsPath = Path.Combine(configDir, "node-settings.json");

        // Sub-services share the node registry and are configured after config load
        _discovery = new ClusterDiscoveryService(
            _config, hubContext, httpClientFactory, transcodingService, ffmpegCapabilities, _nodes)
        {
            // The node-side playback runtime's advertisement (null holder = a host without playback support).
            PlaybackAdvertisement = playbackAdvertisement,
            // A worker's copy of its master's update policy, kept across restarts.
            PolicyStore = new Snacks.Services.Updates.MasterUpdatePolicyStore(Path.Combine(configDir, "master-update-policy.json")),
        };
        _discovery.IncompatibleNodeEvicted += OnIncompatibleNodeEvicted;

        _fileTransfer = new ClusterFileTransferService(hubContext, httpClientFactory, _transferThrottle);

        _nodeJobs = new ClusterNodeJobService(
            transcodingService, hubContext, httpClientFactory, _discovery, _nodes, integrationService, routers);

        // Score-context handed to every router; reads are live (delegates close
        // over the latest _nodes / settings state on every invocation).
        _scoreContext = new Snacks.Services.Routing.ScoreContext
        {
            IsDeviceEnabled         = IsDeviceEnabled,
            UsedDeviceSlots         = UsedDeviceSlots,
            EffectiveDeviceCapacity = EffectiveDeviceCapacity,
            GetNodeSettings         = GetNodeSettings,
        };

        // Capacity resolver translates ledger's (nodeId, deviceId) into the
        // master's effective per-device cap. Returns 0 for unknown / disabled
        // devices, which makes TryReserve refuse — matches today's HasFreeSlot
        // behaviour exactly. The playback cap and the device's session limit
        // are separate resolvers the batch path never consults while no playback
        // chunk is booked (SlotClass).
        _slotLedger = new Snacks.Services.Slots.SlotLedger((nodeId, deviceId) =>
        {
            if (!_nodes.TryGetValue(nodeId, out var node)) return 0;
            var device = node.Capabilities?.Devices?.FirstOrDefault(d => d.DeviceId == deviceId);
            if (device == null) return 0;
            if (!IsDeviceEnabled(node, deviceId)) return 0;
            return EffectiveDeviceCapacity(node, device);
        }, PlaybackDeviceCapacity, PlaybackSessionLimit, null,
           (nodeId, deviceId) => ClusterCapacityPolicy.MasterMaxEncodes(GetNodeSettings(nodeId), deviceId));
        _streamPreemption = new Snacks.Services.Slots.StreamPreemption(this, _transcodingService);
    }

    /// <summary>
    ///     The playback cap (<c>PlaybackMaxConcurrency</c>, "Streams") of (node, device) — the master's own setting for it
    ///     when set (a remote node's never above what it advertises), else this instance's own devices from its
    ///     <c>cluster.json</c> (defaults 3 hardware / 1 cpu), a remote node's from what it advertises (0 when it advertises
    ///     nothing: an older node, or its playback gate is closed); never above Max encodes. 0 for unknown nodes and devices.
    /// </summary>
    private int PlaybackDeviceCapacity(string nodeId, string deviceId)
    {
        if (!_nodes.TryGetValue(nodeId, out var node)) return 0;
        var device = node.Capabilities?.Devices?.FirstOrDefault(d => d.DeviceId == deviceId);
        if (device == null) return 0;
        var self = nodeId == _config.NodeId;
        var own = self
            ? ClusterCapacityPolicy.PlaybackDeviceCapacity(device, _config.PlaybackDevices, _playbackAdvertisement?.LocalPlaybackCapacity?.Invoke())
            : ClusterCapacityPolicy.AdvertisedPlaybackCapacity(node.Capabilities?.Playback, deviceId);
        return ClusterCapacityPolicy.MasterPlaybackCapacity(GetNodeSettings(nodeId), deviceId, own, remote: !self);
    }

    private readonly Snacks.Services.Slots.StreamPreemption _streamPreemption;

    /// <summary> Streams first: stops library jobs for streams that find every GPU full (the media server's placement). </summary>
    internal Snacks.Services.Slots.IStreamPreemption StreamPreemption => _streamPreemption;

    /// <summary> The hardware session limit of (node, device), if one is configured (own config, or the node's advert). </summary>
    private int? PlaybackSessionLimit(string nodeId, string deviceId)
    {
        if (!_nodes.TryGetValue(nodeId, out var node)) return null;
        return nodeId == _config.NodeId
            ? ClusterCapacityPolicy.PlaybackSessionLimit(_config.PlaybackDevices, deviceId)
            : ClusterCapacityPolicy.AdvertisedSessionLimit(node.Capabilities?.Playback, deviceId);
    }

    /// <summary>
    ///     Public accessor for the shared <see cref="Slots.SlotLedger"/> so DI
    ///     consumers (e.g. the upcoming Networking transfer throttle) can
    ///     reach the same instance the dispatcher uses.
    /// </summary>
    public Snacks.Services.Slots.SlotLedger SlotLedger => _slotLedger;

    /******************************************************************
     *  IHostedService
     ******************************************************************/

    /// <summary>
    ///     Loads cluster configuration, starts cluster operations if enabled,
    ///     and triggers crash recovery for master nodes.
    /// </summary>
    public Task StartAsync(CancellationToken cancellationToken)
    {
        LoadConfig();
        LoadNodeSettings();
        UpdateLocalDeviceSettingsProvider();
        // Master encode-history rows tagged with this node's identity so the
        // dashboard can attribute "what got encoded here" even after a host
        // rename / NodeId reset.
        _transcodingService.SetLocalNodeIdentity(_config.NodeId, _config.NodeName);
        // Wire the shared ledger so master-local encodes reserve via the same
        // store the cluster dispatcher uses — one source of truth for slot
        // capacity across master and workers.
        _transcodingService.SetSlotLedger(_slotLedger);
        // Register the local node in _nodes so the SlotLedger's capacity
        // resolver can find this machine's hardware devices when the local
        // scheduler issues a TryReserve. Done unconditionally for any role
        // that runs local encodes (master + standalone) — workers populate
        // _nodes through the master via handshake.
        UpdateLocalSelfNode();
        // Hardware detection runs async from the TranscodingService
        // constructor and typically finishes after StartAsync returns. In
        // master mode the heartbeat timer eventually re-snapshots the local
        // node so the resolver catches up; in standalone the heartbeat
        // never fires, so the initial Capabilities.Devices=[music] snapshot
        // taken above is the only one the resolver ever sees, and every
        // TryReserve for a real GPU/CPU device fails — encoding silently
        // never starts. Wire a one-shot refresh so detection completion
        // updates _nodes regardless of role.
        _transcodingService.SetHardwareDetectedCallback(UpdateLocalSelfNode);
        Log.Information($"Cluster: Config loaded — enabled={_config.Enabled}, role={_config.Role}, nodeId={_config.NodeId}");
        RaiseConfigApplied();

        if (_config.Enabled && _config.Role != "standalone")
        {
            if (!_config.UseHttps)
                Log.Warning("Cluster: WARNING — TLS is disabled. The shared secret is transmitted in plaintext. Set UseHttps=true in cluster.json for secure communication.");

            // Job dispatch (master only)
            if (_config.Role == "master")
                _recoveryComplete = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            else
                _recoveryComplete.TrySetResult();

            StartClusterOperations();

            if (_config.Role == "master")
                _ = Task.Run(() => RecoverRemoteJobsAsync(_cts?.Token ?? CancellationToken.None));
        }
        else
        {
            _recoveryComplete.TrySetResult();
            _transcodingService.SetLocalEncodingPaused(false);
            Log.Information("Cluster: Not starting — disabled or standalone mode");
        }

        return Task.CompletedTask;
    }

    /// <summary> Stops all cluster operations gracefully when the application shuts down. </summary>
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        Log.Information("Cluster: Shutting down...");
        await StopClusterOperationsAsync();
    }

    /******************************************************************
     *  Cluster Lifecycle
     ******************************************************************/

    /// <summary>
    ///     Initiates a graceful or immediate shutdown. In graceful mode, pauses all
    ///     nodes, waits for active transfers to complete, then stops.
    /// </summary>
    public async Task InitiateShutdownAsync(bool graceful, int timeoutSeconds)
    {
        Log.Information($"Cluster: Initiating {(graceful ? "graceful" : "immediate")} shutdown (timeout: {timeoutSeconds}s)");

        if (graceful && IsMasterMode)
        {
            foreach (var node in _nodes.Values.Where(n => n.Role == "node"))
            {
                try { await SetRemoteNodePausedAsync(node.NodeId, true); }
                catch { }
            }

            var deadline = DateTime.UtcNow.AddSeconds(timeoutSeconds);
            while (DateTime.UtcNow < deadline)
            {
                var activeTransfers = _activeUploads.Count + _activeDownloads.Count;
                if (activeTransfers == 0) break;
                Log.Information($"Cluster: Waiting for {activeTransfers} active transfer(s) to complete...");
                await Task.Delay(TimeSpan.FromSeconds(5));
            }
        }

        try { await _mediaFileRepo.CleanupOldTransitionsAsync(); } catch { }
        await StopClusterOperationsAsync();
    }

    /// <summary> Disposes timers and cancellation sources. </summary>
    public void Dispose()
    {
        _cts?.Cancel();
        _heartbeatTimer?.Dispose();
        _dispatchTimer?.Dispose();
        _stuckWatchdogTimer?.Dispose();
        _dispatchLock.Dispose();
        _cts?.Dispose();
        _cts = null;
    }

    /******************************************************************
     *  Full State Reset
     ******************************************************************/

    /// <summary>
    ///     Clears all remote job state: cancels in-flight transfers, notifies worker nodes
    ///     to stop and clean up, clears all tracking dictionaries, resets node states,
    ///     and purges the WAL table. Called by ClearHistoryAsync for a full system reset.
    /// </summary>
    public async Task ClearAllRemoteStateAsync()
    {
        Log.Information("Cluster: Clearing all remote job state...");

        // Cancel all active transfer CTS
        foreach (var kvp in _jobCts)
        {
            try { kvp.Value.Cancel(); kvp.Value.Dispose(); } catch { }
        }
        _jobCts.Clear();

        // Send cancel + cleanup to all worker nodes (best-effort)
        var client = _discovery.CreateAuthenticatedClient();
        foreach (var kvp in _remoteJobs)
        {
            var workItem = kvp.Value;
            if (!string.IsNullOrEmpty(workItem.AssignedNodeId) &&
                _nodes.TryGetValue(workItem.AssignedNodeId, out var node))
            {
                try
                {
                    var baseUrl = NodeBaseUrl(node);
                    await client.DeleteAsync($"{baseUrl}/api/cluster/jobs/{kvp.Key}");
                    await client.DeleteAsync($"{baseUrl}/api/cluster/files/{kvp.Key}");
                }
                catch { }
            }
        }

        // Complete and clear all active WAL transitions
        foreach (var kvp in _activeTransitions)
        {
            try { await kvp.Value.CompleteAsync(); } catch { }
        }
        _activeTransitions.Clear();

        // Clear all tracking dictionaries
        _remoteJobs.Clear();
        _activeUploads.Clear();
        _activeDownloads.Clear();
        _downloadRetryCounts.Clear();
        _nodeDispatchCooldowns.Clear();
        _nodeConsecutiveFailures.Clear();
        _activeDispatchTasks.Clear();

        // Drop every slot reservation too — jobs in the Encoding phase have no
        // in-flight transfer task whose cancellation would release them, so
        // without this the devices stay booked (and the heartbeat reconcile
        // resurrects phantom job chips from the stale rows) until restart.
        _slotLedger.Clear();

        // Reset all worker node states
        foreach (var node in _nodes.Values.Where(n => n.Role == "node"))
        {
            node.ActiveWorkItemId = null;
            node.ActiveFileName   = null;
            node.ActiveProgress   = 0;
            lock (node) { node.ActiveJobs.Clear(); }
            if (node.Status != NodeStatus.Unreachable && node.Status != NodeStatus.Offline)
                node.Status = NodeStatus.Online;
            _ = _hubContext.Clients.All.SendAsync("WorkerUpdated", node);
        }

        // Clear WAL table
        try { await _mediaFileRepo.ClearAllTransitionsAsync(); } catch { }

        Log.Information("Cluster: Remote state cleared");
    }

    /******************************************************************
     *  Configuration
     ******************************************************************/

    /// <summary> Returns the current cluster configuration. </summary>
    public ClusterConfig GetConfig() => _config;

    /// <summary> The last <see cref="GetPlaybackConfig"/> and what it was built from (one immutable object: read and replaced whole). </summary>
    private sealed record PlaybackConfigCache(ClusterConfig Source, NodeSettings? Master, ClusterConfig Effective);

    private PlaybackConfigCache? _playbackConfig;

    /// <summary>
    ///     The configuration playback chunks run under: on a node, its own <c>cluster.json</c> with the master's settings for
    ///     it laid over (Accept playback chunks, per-device Streams and Max encodes — from the cluster state the node polls);
    ///     elsewhere <see cref="GetConfig"/>. Read-only: never saved, so <c>cluster.json</c> keeps the node's own values.
    /// </summary>
    public ClusterConfig GetPlaybackConfig()
    {
        var config = _config;
        if (config.Role != "node") return config;
        var master = MasterSettingsForSelf();
        var cached = Volatile.Read(ref _playbackConfig);
        if (cached != null && ReferenceEquals(cached.Source, config) && ReferenceEquals(cached.Master, master)) return cached.Effective;
        var effective = ClusterCapacityPolicy.OverlayMasterPlayback(config, master);
        Volatile.Write(ref _playbackConfig, new PlaybackConfigCache(config, master, effective));
        return effective;
    }

    /// <summary> This node's entry in the master's settings (the last cluster state polled), or null. </summary>
    private NodeSettings? MasterSettingsForSelf()
    {
        lock (_masterCacheLock)
            return _cachedMasterNodeSettings?.Nodes != null && _cachedMasterNodeSettings.Nodes.TryGetValue(_config.NodeId, out var mine) ? mine : null;
    }

    /// <summary> The playback fields of the master's settings for a node, as text (whether a poll changed them). </summary>
    private string PlaybackSignature(NodeSettings? settings)
    {
        if (settings == null) return "";
        var devices = (settings.DeviceSettings ?? new()).Where(d => d.Value != null)
                                                        .OrderBy(d => d.Key, StringComparer.Ordinal)
                                                        .Select(d => $"{d.Key}={d.Value.Streams}/{d.Value.MaxEncodes}");
        return $"{settings.AcceptPlaybackChunks}|{string.Join(",", devices)}";
    }

    /// <summary>
    ///     Raised on a node when the master changed its playback settings for it (<see cref="GetPlaybackConfig"/> changed): the
    ///     node's playback runtime re-evaluates its gate and caps, as after <see cref="ConfigApplied"/>.
    /// </summary>
    public event Action? PlaybackConfigChanged;

    /// <summary>
    ///     What this node's own Cluster settings page shows while the master manages its playback chunks: who manages them, the
    ///     effective switch and per-device numbers. Null unless this instance is a node.
    /// </summary>
    public object? GetManagedPlayback()
    {
        if (_config.Role != "node") return null;
        var effective = GetPlaybackConfig();
        var master = MasterSettingsForSelf();
        string? masterName;
        lock (_masterCacheLock) masterName = _cachedMasterNodes?.FirstOrDefault(n => n.Role == "master")?.Hostname;
        var devices = _transcodingService.GetDetectedDevices()
            .Where(d => d.DeviceId != "music")
            .Select(d =>
            {
                var library  = ClusterCapacityPolicy.EffectiveDeviceCapacity(d, master, isMaster: false, null);
                var streams  = ClusterCapacityPolicy.PlaybackDeviceCapacity(d, effective.PlaybackDevices);
                var sessions = ClusterCapacityPolicy.PlaybackSessionLimit(effective.PlaybackDevices, d.DeviceId);
                return new
                {
                    deviceId    = d.DeviceId,
                    displayName = d.DisplayName,
                    maxEncodes  = Snacks.Services.Slots.SlotLedger.TotalCapacity(library, streams, sessions),
                    libraryJobs = library,
                    streams,
                };
            })
            .ToList();
        return new
        {
            managedBy            = string.IsNullOrEmpty(masterName) ? "Managed by the master" : $"Managed by the master ({masterName})",
            acceptPlaybackChunks = effective.AcceptPlaybackChunks,
            devices,
        };
    }

    /// <summary>
    ///     Raised after the cluster configuration was loaded at startup and after every
    ///     <see cref="SaveConfigAndApplyAsync"/>, so role-dependent components (for example the
    ///     optional media server, which never runs on a worker node) can re-evaluate
    ///     <see cref="IsNodeMode"/>. Handlers run synchronously on the caller's thread and must
    ///     not throw or block.
    /// </summary>
    public event Action? ConfigApplied;

    /// <summary> Invokes <see cref="ConfigApplied"/>, isolating the caller from handler failures. </summary>
    private void RaiseConfigApplied()
    {
        try { ConfigApplied?.Invoke(); }
        catch (Exception ex) { Log.Warning(ex, "Cluster: a ConfigApplied handler failed"); }
    }

    /// <summary>
    ///     Returns the master's expected shared-storage output path for a job, or
    ///     <see langword="null"/> if the job is not running in shared-storage mode.
    ///     Set by <c>DispatchToNodeAsync</c> after the node accepts shared mode and
    ///     consulted by <c>HandleRemoteCompletionAsync</c> to skip the download phase.
    /// </summary>
    public string? GetSharedOutputPathForJob(string jobId) =>
        _sharedJobOutputPaths.TryGetValue(jobId, out var p) ? p : null;

    /// <summary> Toggles local encoding on the master without affecting remote dispatch. </summary>
    public void SetLocalEncodingEnabled(bool enabled)
    {
        _config.LocalEncodingEnabled = enabled;
        SaveConfig();
        _transcodingService.SetLocalEncodingPaused(!enabled);
        Log.Information($"Cluster: Local encoding {(enabled ? "resumed" : "paused")}");
    }

    /// <summary>
    ///     Persists a new configuration and restarts cluster operations immediately.
    ///     Handles role transitions such as switching from master to node mode.
    /// </summary>
    public async Task SaveConfigAndApplyAsync(ClusterConfig newConfig)
    {
        var oldRole    = _config.Role;
        var oldNodeId  = _config.NodeId;
        _config        = newConfig;

        // ConfigApplied fires whether or not the role transition below succeeds: the role
        // (read from _config) has already changed, and listeners such as the media server's
        // node-role check must re-evaluate even when starting or stopping cluster work throws.
        try
        {
            SaveConfig();

            _discovery.Config = newConfig;
            _nodeJobs.Config  = newConfig;
            ReplaceLocalSelfNode(oldNodeId);
            // NodeId may have changed (if the user manually edited the config) —
            // re-bind the local device-settings provider so the master scheduler
            // resolves overrides against the correct NodeSettings entry, and
            // re-stamp the encode-history identity for new ledger rows.
            UpdateLocalDeviceSettingsProvider();
            _transcodingService.SetLocalNodeIdentity(newConfig.NodeId, newConfig.NodeName);

            if (newConfig.Enabled && newConfig.Role != "standalone")
            {
                if (newConfig.Role == "node" && oldRole != "node")
                    await _transcodingService.StopAndClearQueue();

                await StopClusterOperationsAsync();
                StartClusterOperations();
            }
            else
            {
                await StopClusterOperationsAsync();
                _transcodingService.SetLocalEncodingPaused(false);
            }
        }
        finally
        {
            RaiseConfigApplied();
        }

        await _hubContext.Clients.All.SendAsync("ClusterConfigChanged", new
        {
            newConfig.Enabled,
            newConfig.Role,
            newConfig.NodeName,
            newConfig.AutoDiscovery,
            newConfig.LocalEncodingEnabled
        });
    }

    /// <summary> Returns a snapshot of all currently known cluster nodes. </summary>
    public IReadOnlyList<ClusterNode> GetNodes() => _nodes.Values.ToList();

    /// <summary> Whether this instance is running as a worker node. </summary>
    public bool IsNodeMode => _config.Enabled && _config.Role == "node";

    /// <summary> Whether this instance is running as the master coordinator. </summary>
    public bool IsMasterMode => _config.Enabled && _config.Role == "master";

    /// <summary>
    ///     Resolves the connected master's base URL — explicit
    ///     <see cref="ClusterConfig.MasterUrl"/> first, then any registered
    ///     master node from the discovery registry. Returns <see langword="null"/>
    ///     when this instance has no master to talk to (standalone, master,
    ///     or a node that hasn't completed handshake).
    /// </summary>
    public string? ResolveMasterUrl()
    {
        var explicitUrl = _config.MasterUrl?.TrimEnd('/');
        if (!string.IsNullOrEmpty(explicitUrl)) return explicitUrl;

        var masterNode = _nodes.Values.FirstOrDefault(n => n.Role == "master");
        return masterNode != null
            ? ClusterPeerUrl.Base(_config.UseHttps, masterNode.IpAddress, masterNode.Port)
            : null;
    }

    /// <summary>
    ///     Creates an HTTP client authenticated with the cluster shared
    ///     secret. Convenience wrapper used by the worker dashboard proxy
    ///     so callers don't need a direct reference to the discovery service.
    /// </summary>
    public HttpClient CreateClusterClient() => _discovery.CreateAuthenticatedClient();

    /// <summary>
    ///     Local-encoding pause state — true when the master is allowed to
    ///     run encodes on its own hardware, false when the user has paused
    ///     local encoding from the dashboard. Used to compute the master's
    ///     <see cref="ClusterNode.IsPaused"/> in cluster-state responses.
    /// </summary>
    public bool IsLocalEncodingEnabled => _config.LocalEncodingEnabled;

    /// <summary> Count of jobs this instance finished encoding locally. </summary>
    public int LocalCompletedJobs => _transcodingService.LocalCompletedJobs;

    /// <summary> Count of jobs this instance failed to encode locally. </summary>
    public int LocalFailedJobs => _transcodingService.LocalFailedJobs;

    /// <summary>
    ///     The current local-encoding active-jobs list. Returned to workers
    ///     via cluster-state as the master's <see cref="ClusterNode.ActiveJobs"/>
    ///     so a worker UI's master card shows the same per-device slot fill
    ///     the master's own UI shows.
    /// </summary>
    public List<ActiveJobInfo> GetEnrichedSelfActiveJobs() => _transcodingService.GetActiveLocalJobs();

    /// <summary>
    ///     Snapshot of the most recent cluster view fetched from the master,
    ///     or <see langword="null"/> on master/standalone instances or before
    ///     the worker's first refresh has completed. Used by the admin status
    ///     endpoint to serve a fresh, periodically-refreshed cluster view to
    ///     the worker UI without doing an outbound HTTP call on every request.
    /// </summary>
    public (IReadOnlyList<ClusterNode>? Nodes, NodeSettingsConfig? NodeSettings) GetCachedMasterClusterState()
    {
        lock (_masterCacheLock)
        {
            return (_cachedMasterNodes?.ToList(), _cachedMasterNodeSettings);
        }
    }

    /// <summary>
    ///     Polls the master's cluster-state endpoint, diffs the result against
    ///     <see cref="_cachedMasterNodes"/> / <see cref="_cachedMasterNodeSettings"/>,
    ///     and re-broadcasts deltas on this worker's SignalR hub so any browser
    ///     connected to the worker's UI sees the same live updates the master's
    ///     own UI sees. No-op when the master URL can't be resolved or the
    ///     fetch fails — last-known-good cache is preserved so the UI keeps
    ///     showing the most recent state through a transient master outage.
    /// </summary>
    private async Task RefreshMasterClusterStateAsync()
    {
        var masterUrl = ResolveMasterUrl();
        if (string.IsNullOrEmpty(masterUrl)) return;

        List<ClusterNode>?  newNodes;
        NodeSettingsConfig? newSettings;
        try
        {
            using var client = _discovery.CreateAuthenticatedClient();
            client.Timeout = TimeSpan.FromSeconds(5);
            using var resp = await client.GetAsync($"{masterUrl.TrimEnd('/')}/api/cluster/cluster-state");
            if (!resp.IsSuccessStatusCode) return;
            var body = await resp.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(body);

            newNodes = doc.RootElement.TryGetProperty("nodes", out var nodesProp)
                ? JsonSerializer.Deserialize<List<ClusterNode>>(nodesProp.GetRawText(), _jsonOptions)
                : null;
            newSettings = doc.RootElement.TryGetProperty("nodeSettings", out var nsProp)
                ? JsonSerializer.Deserialize<NodeSettingsConfig>(nsProp.GetRawText(), _jsonOptions)
                : null;

            // The master's update policy (masters older than it send none: the worker keeps notice-only behaviour).
            if (doc.RootElement.TryGetProperty("updatePolicy", out var upProp) && upProp.ValueKind == JsonValueKind.Object)
            {
                var policy = JsonSerializer.Deserialize<MasterUpdatePolicy>(upProp.GetRawText(), _jsonOptions);
                if (policy != null) _discovery.PolicyStore.SetPolicy(policy);
            }
        }
        catch
        {
            return;
        }

        if (newNodes == null) return;

        List<ClusterNode>?   prevNodes;
        NodeSettingsConfig?  prevSettings;
        var playbackBefore = PlaybackSignature(MasterSettingsForSelf());
        lock (_masterCacheLock)
        {
            prevNodes    = _cachedMasterNodes;
            prevSettings = _cachedMasterNodeSettings;
            _cachedMasterNodes        = newNodes;
            _cachedMasterNodeSettings = newSettings;
        }

        // The master changed this node's playback settings: the playback runtime re-reads its gate and caps now.
        if (PlaybackSignature(MasterSettingsForSelf()) != playbackBefore)
        {
            Log.Information("Cluster: the master changed this node's playback settings");
            try { PlaybackConfigChanged?.Invoke(); }
            catch (Exception ex) { Log.Warning(ex, "Cluster: a PlaybackConfigChanged handler failed"); }
        }

        // First successful refresh after startup — populate cache silently.
        // The dashboard's initial /api/cluster-admin/status fetch already
        // pulled this same data; broadcasting now would just trigger
        // duplicate "node connected" toasts on a freshly-loaded page.
        if (prevNodes == null) return;

        // Per-node deltas. WorkerConnected fires only for genuinely new
        // peers (the dashboard toasts on it); WorkerUpdated for any state
        // change on a known peer (idempotent re-render); WorkerDisconnected
        // for peers the master has dropped.
        foreach (var node in newNodes)
        {
            var prev = prevNodes.FirstOrDefault(p => p.NodeId == node.NodeId);
            if (prev == null)
            {
                await _hubContext.Clients.All.SendAsync("WorkerConnected", node);
            }
            else if (!JsonNodeEquivalent(prev, node))
            {
                await _hubContext.Clients.All.SendAsync("WorkerUpdated", node);
            }
        }
        foreach (var prev in prevNodes)
        {
            if (!newNodes.Any(n => n.NodeId == prev.NodeId))
                await _hubContext.Clients.All.SendAsync("WorkerDisconnected", prev.NodeId);
        }

        if (newSettings != null && !JsonNodeEquivalent(prevSettings, newSettings))
            await _hubContext.Clients.All.SendAsync("NodeSettingsChanged", newSettings);
    }

    private bool JsonNodeEquivalent(object? a, object? b)
    {
        if (a == null && b == null) return true;
        if (a == null || b == null) return false;
        return JsonSerializer.Serialize(a, _jsonOptions) == JsonSerializer.Serialize(b, _jsonOptions);
    }

    /// <summary>
    ///     Whether this instance should originate external-facing side effects
    ///     (webhooks, Plex/Jellyfin rescans, etc.). True for standalone and master;
    ///     false for dedicated worker nodes so each event fires exactly once cluster-wide.
    /// </summary>
    public bool ShouldDispatchExternal => !_config.Enabled || _config.Role != "node";

    /******************************************************************
     *  Delegated Node-Side API
     ******************************************************************/

    /// <summary> Whether this node is paused and not accepting new jobs. </summary>
    public bool IsNodePaused => _nodeJobs.IsNodePaused;

    /// <summary>
    ///     Starts autonomous encoding on a worker node after a file upload completes.
    ///     Called by the ClusterController.ReceiveFileWithMetadata endpoint.
    /// </summary>
    /// <param name="jobId"> The job ID that was uploaded. </param>
    /// <param name="metadata"> The job metadata sent with the upload. </param>
    /// <param name="filePath"> The local path where the file was saved. </param>
    /// <returns> A tuple of (started, rejectReason). </returns>
    public async Task<(bool Started, string? RejectReason)> StartAutonomousEncodingAsync(string jobId, JobMetadata metadata, string filePath)
    {
        // A worker winding down for an update refuses new work the way a paused one does; its heartbeat says so too
        // (updating), so the master normally sends it nothing in the first place.
        if (_transcodingService.UpdateHold.IsActive)
            return (false, "Node is updating");
        return await _nodeJobs.StartAutonomousEncodingAsync(jobId, metadata, filePath);
    }

    /// <summary>
    ///     Copies a heartbeat's <c>update</c> member — <c>{ state, version, encodes }</c> — onto the node. A missing or
    ///     unreadable one clears it.
    /// </summary>
    internal static void ApplyUpdateReport(ClusterNode node, JsonElement update)
    {
        string? state = null, version = null;
        int? encodes = null;
        if (update.ValueKind == JsonValueKind.Object)
        {
            if (update.TryGetProperty("state", out var s) && s.ValueKind == JsonValueKind.String) state = s.GetString();
            if (update.TryGetProperty("version", out var v) && v.ValueKind == JsonValueKind.String) version = v.GetString();
            if (update.TryGetProperty("encodes", out var e) && e.ValueKind == JsonValueKind.Number && e.TryGetInt32(out var n)) encodes = n;
        }
        // Only the states this master knows; anything else is ignored rather than shown.
        if (state is not (Updates.WorkerUpdateStates.WindingDown or Updates.WorkerUpdateStates.NeedsClick
                          or Updates.WorkerUpdateStates.Installing or Updates.WorkerUpdateStates.Downloading
                          or Updates.WorkerUpdateStates.NeedsImage or Updates.WorkerUpdateStates.RolledBack))
            state = null;
        node.UpdateState   = state;
        node.UpdateVersion = state == null ? null : version;
        node.UpdateEncodes = state == null ? null : encodes;
        node.IsUpdating    = state is Updates.WorkerUpdateStates.WindingDown or Updates.WorkerUpdateStates.Installing;
    }

    /// <summary> The update wind-down of this instance (<see cref="Updates.UpdateHold"/>). </summary>
    public Updates.UpdateHold UpdateHold => _transcodingService.UpdateHold;

    /// <summary>
    ///     Whether a node may be sent new work as far as its own state goes: not paused, and not winding down for an
    ///     update (both reported by its heartbeat). Slots, schedule and warm-up are checked separately.
    /// </summary>
    internal static bool AcceptsNewWork(ClusterNode node) => !node.IsPaused && !node.IsUpdating;

    /// <summary> Whether this node is currently processing a remote job. </summary>
    public bool IsProcessingRemoteJob() => _nodeJobs.IsProcessingRemoteJob();

    /// <summary> All in-flight remote jobs on this node, one entry per occupied slot. </summary>
    public List<ActiveJobInfo> GetActiveJobs() => _nodeJobs.GetActiveJobs();

    /// <summary> All completed-but-not-downloaded remote job IDs on this node. </summary>
    public List<string> GetCompletedJobIds() => _nodeJobs.GetCompletedJobIds();

    /// <summary> All job IDs currently receiving chunks on this node. </summary>
    public List<string> GetReceivingJobIds() => _nodeJobs.GetReceivingJobIds();

    /// <summary> Pauses or resumes this node. </summary>
    public void SetNodePaused(bool paused) => _nodeJobs.SetNodePaused(paused);

    /// <summary> Sets the job ID being received during file transfer. </summary>
    public void SetReceivingJob(string? jobId) => _nodeJobs.SetReceivingJob(jobId);

    /// <summary>
    ///     Records the device the master assigned for an incoming job so the
    ///     worker's self-card chip counts the slot as occupied during the
    ///     upload phase, not only once encoding starts.
    /// </summary>
    public void RegisterReceivingDevice(string jobId, string? deviceId) => _nodeJobs.RegisterReceivingDevice(jobId, deviceId);

    /// <summary> Returns the per-job semaphore that serializes ReceiveFile requests. </summary>
    public SemaphoreSlim GetReceiveLock(string jobId) => _nodeJobs.GetReceiveLock(jobId);

    /// <summary> Cancels any in-flight receive for this job and returns a fresh cancellation token. </summary>
    public CancellationToken SwapReceiveCts(string jobId) => _nodeJobs.SwapReceiveCts(jobId);

    /// <summary> Cancels a job running locally on this node. </summary>
    public void CancelRemoteJob(string jobId) => _nodeJobs.CancelRemoteJob(jobId);

    /// <summary> Returns the temp directory for a remote job. </summary>
    public string GetNodeTempDirectory(string jobId) => _nodeJobs.GetNodeTempDirectory(jobId);

    /// <summary> Returns the output file path for a job, or <see langword="null" /> if none exists. </summary>
    public string? GetOutputFileForJob(string jobId) => _nodeJobs.GetOutputFileForJob(jobId);

    /// <summary> Cleans up temp files for a completed or cancelled job. </summary>
    public void CleanupJobFiles(string jobId) => _nodeJobs.CleanupJobFiles(jobId);

    /// <summary> Deletes remote job temp directories older than the specified hours. </summary>
    public void CleanupOldRemoteJobs(int ttlHours) => _nodeJobs.CleanupOldRemoteJobs(ttlHours);

    /// <summary> Deletes all remote job temp directories unconditionally. </summary>
    public void CleanupAllRemoteJobs() => _nodeJobs.CleanupAllRemoteJobs();

    /// <summary>
    ///     Triggers an on-demand pull of the master's integration credentials into this
    ///     worker's local <c>integrations.json</c>. Surfaces the same code path the
    ///     pre-encode hook uses.
    /// </summary>
    public Task PullIntegrationsFromMasterAsync(CancellationToken ct) =>
        _nodeJobs.PullIntegrationsFromMasterAsync(ct);

    /// <summary> UTC timestamp of this worker's last successful integration pull, or <c>null</c>. </summary>
    public DateTime? LastIntegrationSyncAt => _nodeJobs.LastIntegrationSyncAt;

    /// <summary> Human-readable status of this worker's last integration pull attempt. </summary>
    public string LastIntegrationSyncStatus => _nodeJobs.LastIntegrationSyncStatus;

    /******************************************************************
     *  Delegated Discovery API
     ******************************************************************/

    /// <summary> Builds a <see cref="ClusterNode" /> representing this instance. </summary>
    public ClusterNode BuildSelfNode() => _discovery.BuildSelfNode();

    /// <summary> Returns this node's hardware and software capabilities. </summary>
    public WorkerCapabilities GetCapabilities() => _discovery.GetCapabilities();

    /// <summary>
    ///     The playback-chunk slots this master's media server books (itself and its nodes) for the cluster dashboard;
    ///     Else, on a host whose node playback gate is open, the chunks it encodes itself; else
    ///     <see langword="null"/> — always while the media server is off and the gate closed, so the transcoder's status is
    ///     unchanged. Never throws.
    /// </summary>
    public IReadOnlyList<NodePlaybackSlotUsage>? GetPlaybackSlotUsage()
    {
        try
        {
            // The media server's view of this host and its nodes while it runs; otherwise, while this host's node
            // playback gate is open, the chunks it encodes for the master (a node's own panel). Never both: one host, one line.
            var placement = _playbackAdvertisement?.SlotUsage?.Invoke();
            if (placement != null) return placement;
            var own = _playbackAdvertisement?.NodeSlotUsage?.Invoke();
            return own == null ? null : [own];
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "Cluster: playback slot usage unavailable");
            return null;
        }
    }

    /// <summary> Registers or updates a cluster node. </summary>
    public (bool Accepted, string? RejectReason) RegisterOrUpdateNode(ClusterNode node, bool fromHandshake = false) =>
        _discovery.RegisterOrUpdateNode(node, fromHandshake);

    /// <summary>
    ///     Registers a node from an incoming handshake after the major-version rule (see
    ///     <see cref="ClusterDiscoveryService.RegisterFromHandshake"/>).
    /// </summary>
    public (bool Accepted, string? RejectReason, bool VersionMismatch) RegisterFromHandshake(ClusterNode node) =>
        _discovery.RegisterFromHandshake(node);

    /// <summary> Peers recently turned away for their major version (for the dashboard). </summary>
    public IReadOnlyList<RejectedClusterNode> GetRejectedNodes() => _discovery.GetRejectedNodes();

    /// <summary> A worker's copy of its master's update policy. </summary>
    public Snacks.Services.Updates.MasterUpdatePolicyStore MasterUpdatePolicies => _discovery.PolicyStore;

    /// <summary>
    ///     True while this instance runs any transcode: a local encode, a job a worker received or is receiving, a job the
    ///     master has out on a node (its transfers would break), or a playback chunk. The desktop app never restarts to
    ///     install an update while this is true.
    /// </summary>
    public bool IsTranscodeActive()
    {
        var (encodes, playbacks) = ActiveWork();
        return encodes != 0 || playbacks != 0;
    }

    /// <summary>
    ///     What runs here right now, for the update notice ("finishing 2 encodes"): encodes (local ones, jobs this worker
    ///     received or is receiving, jobs the master has out on nodes) and playback chunks. (-1, 0) when it cannot be told:
    ///     unknown counts as busy, a restart must never cut a transcode.
    /// </summary>
    public (int Encodes, int Playbacks) ActiveWork()
    {
        try
        {
            var encodes = _transcodingService.GetActiveLocalJobs().Count;
            if (_config.Enabled && _config.Role == "node")
                encodes += _nodeJobs.GetActiveJobs().Count + _nodeJobs.GetReceivingJobIds().Count;
            encodes += _remoteJobs.Count;
            var playback = GetPlaybackSlotUsage();
            var playbacks = playback?.Sum(u => Math.Max(0, u.Used)) ?? 0;
            return (encodes, playbacks);
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "Cluster: could not tell whether a transcode runs");
            return (-1, 0);
        }
    }

    /// <summary>
    ///     A registered node came back from a handshake with another major version (it was updated or rolled back under
    ///     this master) and was removed. Requeues the jobs the master had on it, like the removal of an unreachable node.
    /// </summary>
    private void OnIncompatibleNodeEvicted(ClusterNode node)
    {
        if (!IsMasterMode) return;
        _ = Task.Run(async () =>
        {
            await _heartbeatApply.WaitAsync();
            try
            {
                var orphaned = _remoteJobs
                    .Where(rj => rj.Value.AssignedNodeId == node.NodeId)
                    .Select(rj => rj.Key)
                    .ToList();
                foreach (var jobId in orphaned)
                {
                    Log.Information($"Cluster: Requeueing job {jobId} from {node.Hostname}, which now runs another major version");
                    await HandleNodeFailureAsync(jobId);
                }
                _nodeDispatchCooldowns.TryRemove(node.NodeId, out _);
                _nodeConsecutiveFailures.TryRemove(node.NodeId, out _);
            }
            catch (Exception ex)
            {
                Log.Warning($"Cluster: requeue after removing {node.Hostname} failed: {ex.Message}");
            }
            finally
            {
                _heartbeatApply.Release();
            }
        });
    }

    /******************************************************************
     *  Remote Job Phase Queries
     ******************************************************************/

    /// <summary> Returns the phase of a remote job, or <see langword="null" /> if not tracked. </summary>
    public string? GetRemoteJobPhase(string jobId) =>
        _remoteJobs.TryGetValue(jobId, out var w) ? w.RemoteJobPhase : null;

    /// <summary> Returns the NodeId the job was dispatched to, or <see langword="null" /> if not tracked. </summary>
    public string? GetRemoteJobAssignedNodeId(string jobId) =>
        _remoteJobs.TryGetValue(jobId, out var w) ? w.AssignedNodeId : null;

    /// <summary>
    ///     Checks if a file path is currently being handled as a remote job.
    ///     Uses the in-memory cache first, then the database as the authoritative source.
    /// </summary>
    public async Task<bool> IsRemoteJobAsync(string filePath)
    {
        var normalized = Path.GetFullPath(filePath);

        if (_remoteJobs.Values.Any(w =>
            w.NormalizedPath.Equals(normalized, StringComparison.OrdinalIgnoreCase)))
            return true;

        return await _mediaFileRepo.IsRemoteJobAsync(normalized);
    }

    /******************************************************************
     *  Node Pause (Remote)
     ******************************************************************/

    /// <summary>
    ///     Sends a pause or resume command to a remote node and updates its local
    ///     registry entry only after the node confirms the change.
    /// </summary>
    public async Task SetRemoteNodePausedAsync(string nodeId, bool paused)
    {
        if (!_nodes.TryGetValue(nodeId, out var node)) return;

        try
        {
            var client  = _discovery.CreateAuthenticatedClient();
            var baseUrl = NodeBaseUrl(node);
            var content = new StringContent(
                JsonSerializer.Serialize(new { paused }, _jsonOptions),
                Encoding.UTF8, "application/json");
            var response = await client.PostAsync($"{baseUrl}/api/cluster/pause", content);
            response.EnsureSuccessStatusCode();

            node.IsPaused = paused;
            node.Status   = paused ? NodeStatus.Paused : NodeStatus.Online;
            await _hubContext.Clients.All.SendAsync("WorkerUpdated", node);
            Log.Information($"Cluster: Node {node.Hostname} {(paused ? "paused" : "resumed")} by master");
        }
        catch (Exception ex)
        {
            Log.Warning($"Cluster: Failed to pause node {node.Hostname}: {ex.Message}");
        }
    }

    /******************************************************************
     *  Cluster Operations Start / Stop
     ******************************************************************/

    /// <summary> Starts discovery, heartbeat, dispatch, and manual node connections. </summary>
    private void StartClusterOperations()
    {
        if (string.IsNullOrEmpty(_config.SharedSecret))
        {
            Log.Information("Cluster: Cannot start — no shared secret configured");
            return;
        }

        _cts?.Cancel();
        _cts = new CancellationTokenSource();

        _discovery.Config = _config;
        _nodeJobs.Config  = _config;

        // Always start the discovery service — it gates its own sub-tasks
        // internally: UDP broadcast only when auto-discovery is enabled (or a
        // node has no master URL), master-URL registration for nodes, and
        // manual-node connections when entries exist. Gating the whole call on
        // the UDP condition here silently disabled node registration AND manual
        // nodes for every autoDiscovery=false deployment (different subnets,
        // Docker bridge networks) — the cluster looked configured but no worker
        // ever joined.
        _discovery.Start(_cts.Token);

        // Heartbeat with jitter
        var heartbeatInterval = TimeSpan.FromSeconds(_config.HeartbeatIntervalSeconds);
        var jitter = TimeSpan.FromMilliseconds(Random.Shared.Next(0, (int)heartbeatInterval.TotalMilliseconds));
        _heartbeatTimer = new Timer(async _ =>
        {
            if (_cts?.IsCancellationRequested == true) return;

            // Non-reentrant: Timer fires on schedule regardless of whether the
            // previous async callback finished. A node that black-holes TCP can
            // stall a probe for minutes — without this guard a new heartbeat
            // run piles on every interval, all mutating node state concurrently.
            if (Interlocked.CompareExchange(ref _heartbeatRunning, 1, 0) != 0) return;
            try
            {
                try { await RunHeartbeatAsync(); }
                catch (Exception ex) { Log.Warning($"Cluster: Heartbeat error: {ex.Message}"); }

                // On nodes, clear stale receiving state and retry any pending completions
                if (_config.Role == "node")
                {
                    _nodeJobs.ExpireStaleReceiving(TimeSpan.FromSeconds(_config.StaleReceiveTimeoutSeconds));
                    try { await _nodeJobs.RetryPendingCompletionsAsync(); }
                    catch (Exception ex) { Log.Warning($"Cluster: Pending completion retry error: {ex.Message}"); }

                    // Refresh the cached master cluster view and rebroadcast
                    // deltas on this worker's SignalR hub so the worker's UI
                    // tracks the master's live state instead of going stale
                    // after the initial page load.
                    try { await RefreshMasterClusterStateAsync(); }
                    catch (Exception ex) { Log.Warning($"Cluster: Master state refresh error: {ex.Message}"); }
                }
            }
            finally
            {
                Interlocked.Exchange(ref _heartbeatRunning, 0);
            }
        }, null, jitter, heartbeatInterval);

        if (_config.Role == "master")
        {
            _transcodingService.SetLocalEncodingPaused(!_config.LocalEncodingEnabled);
            _transcodingService.SetRemoteJobCanceller(CancelRemoteJobOnNodeAsync);
            _transcodingService.SetRemoteJobChecker(IsRemoteJobAsync);
            _transcodingService.SetLocalScheduleGate(() => IsNodeWithinScheduleById(_config.NodeId));
            // Race the master-local scheduler per-item via the queue lock.
            // Without this, the cluster dispatcher only fires every 2s — fast
            // jobs (music finishes in seconds) get burned through by the local
            // loop before the next cluster tick and workers stay idle. The
            // _dispatchLock inside RunDispatchAsync is non-blocking, so a
            // burst of enqueues during a running dispatch coalesces safely.
            _transcodingService.SetWorkItemQueuedCallback(() =>
            {
                _ = Task.Run(async () =>
                {
                    try { await RunDispatchAsync(); }
                    catch (Exception ex) { Log.Warning($"Cluster: enqueue-wake dispatch error: {ex.Message}"); }
                });
            });
            UpdateLocalSkipPredicate();

            _dispatchTimer = new Timer(async _ =>
            {
                if (_cts?.IsCancellationRequested == true) return;
                // Recompute schedule-window membership before dispatch so the
                // window-boundary "Off-schedule" badge updates on the same
                // 2-second cadence as the dispatch tick. Cheap (string parse +
                // day-of-week compare) so this is fine to run every loop.
                try { RefreshOffScheduleFlags(); }
                catch (Exception ex) { Log.Warning($"Cluster: schedule refresh error: {ex.Message}"); }
                try { await RunDispatchAsync(); }
                catch (Exception ex) { Log.Warning($"Cluster: Dispatch error: {ex.Message}"); }
            }, null, TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(2));

            // Stuck-item watchdog: catches work items that have been orphaned into the
            // Processing/Uploading/Downloading state with no owning processor — a permanent
            // dead state that no other code path can rescue. First tick deferred 60s to
            // give recovery time to settle.
            _stuckWatchdogTimer = new Timer(async _ =>
            {
                if (_cts?.IsCancellationRequested == true) return;
                try { await RunStuckItemWatchdogAsync(); }
                catch (Exception ex) { Log.Warning($"Cluster: Stuck-item watchdog error: {ex.Message}"); }
            }, null, TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(30));
        }
        else
        {
            _transcodingService.SetLocalEncodingPaused(false);
        }

        var localIp = ClusterDiscoveryService.GetLocalIpAddress();
        var port    = _discovery.GetListeningPort();
        Log.Information($"Cluster started: role={_config.Role}, localIp={localIp}, port={port}, autoDiscovery={_config.AutoDiscovery}");
    }

    /// <summary> Stops all timers and the discovery sub-service. </summary>
    private async Task StopClusterOperationsAsync()
    {
        _cts?.Cancel();

        await _discovery.StopAsync();

        _heartbeatTimer?.Dispose();
        _heartbeatTimer = null;
        _dispatchTimer?.Dispose();
        _dispatchTimer = null;
        _stuckWatchdogTimer?.Dispose();
        _stuckWatchdogTimer = null;

        _cts?.Dispose();
        _cts = null;

        Log.Information("Cluster: Stopped");
    }

    /******************************************************************
     *  Heartbeat
     ******************************************************************/

    /// <summary>
    ///     Pings all nodes, updates display status (LastHeartbeat / Online / Paused / Busy),
    ///     and on the master reconciles dispatch state. Workers run the polling loop too so
    ///     their own UIs show accurate cluster status, but every block that mutates dispatch
    ///     state, requeues work items, or DELETEs jobs/files on peers is gated on
    ///     <c>isMaster</c> — a worker issuing those DELETEs would tear down whatever the
    ///     master had legitimately running on the targeted peer.
    ///     <para>Nodes are probed in parallel, each with its own timeout, and a round does not
    ///     wait for them (<see cref="StartHeartbeatProbe"/>): a frozen or black-holed node used to
    ///     add its 10 s probe timeout to every other node's heartbeat age, so a few of them
    ///     pushed healthy nodes past <see cref="ClusterConfig.NodeTimeoutSeconds"/>. Results are
    ///     still applied one at a time.</para>
    /// </summary>
    private async Task RunHeartbeatAsync()
    {
        if (!_recoveryComplete.Task.IsCompleted) return;

        bool isMaster    = _config.Role == "master";
        var  now         = DateTime.UtcNow;
        var  timeout     = TimeSpan.FromSeconds(_config.NodeTimeoutSeconds);
        var  removeAfter = TimeSpan.FromMinutes(5);

        // Refresh the local self entry every heartbeat so changes to local
        // hardware probing (devices coming online late) and capabilities
        // (music toggle, etc.) propagate to the SlotLedger's capacity resolver.
        // Workers (Role=node) don't run a heartbeat at all on this codepath,
        // so this is master/standalone only.
        UpdateLocalSelfNode();

        await _heartbeatApply.WaitAsync();
        try
        {
            await CheckNodesAndStartProbesAsync(isMaster, now, timeout, removeAfter);
        }
        finally
        {
            _heartbeatApply.Release();
        }

        // Periodic master conflict detection
        if (IsMasterMode)
        {
            var otherMasters = _nodes.Values.Where(n => n.Role == "master").ToList();
            if (otherMasters.Count > 0)
            {
                // Deterministic tiebreaker: lower NodeId wins
                var selfNode = _discovery.BuildSelfNode();
                var allMasters = otherMasters.Concat(new[] { selfNode }).OrderBy(n => n.NodeId, StringComparer.Ordinal).ToList();
                var winner = allMasters.First();

                if (winner.NodeId != _config.NodeId)
                {
                    Log.Warning($"Cluster: WARNING — another master detected: {otherMasters[0].Hostname}. " +
                        $"This node lost tiebreak ({_config.NodeId} > {winner.NodeId}) — disabling dispatch");
                    _dispatchTimer?.Dispose();
                    _dispatchTimer = null;
                    await _hubContext.Clients.All.SendAsync("ClusterWarning",
                        $"Master conflict: {otherMasters[0].Hostname} has priority. Dispatch disabled on this node.");
                }
            }
        }
    }

    /// <summary>
    ///     The serial part of a heartbeat round (under <see cref="_heartbeatApply"/>): drops nodes
    ///     unreachable for <paramref name="removeAfter"/>, marks nodes silent for
    ///     <paramref name="timeout"/> unreachable (requeueing their work on the master), and starts
    ///     a probe of every other node except this instance's own entry, which
    ///     <see cref="UpdateLocalSelfNode"/> refreshes in-process (probing it only called this
    ///     instance through its own LAN address — refused, with a logged stack trace, while it
    ///     listens on loopback only).
    /// </summary>
    private async Task CheckNodesAndStartProbesAsync(bool isMaster, DateTime now, TimeSpan timeout, TimeSpan removeAfter)
    {
        foreach (var kvp in _nodes)
        {
            var node = kvp.Value;
            if (kvp.Key == _config.NodeId) continue;
            var timeSinceHeartbeat = now - node.LastHeartbeat;

            if (timeSinceHeartbeat > removeAfter && node.Status == NodeStatus.Unreachable)
            {
                if (_nodes.TryRemove(kvp.Key, out _))
                {
                    Log.Warning($"Cluster: Removed unreachable node {node.Hostname}");

                    // Requeue any remote jobs still assigned to the now-removed node.
                    // Without this, jobs whose owning node disappeared would linger in
                    // _remoteJobs forever — a permanent orphan state.
                    if (isMaster)
                    {
                        var orphanedJobIds = _remoteJobs
                            .Where(rj => rj.Value.AssignedNodeId == node.NodeId)
                            .Select(rj => rj.Key)
                            .ToList();
                        foreach (var jobId in orphanedJobIds)
                        {
                            Log.Information($"Cluster: Requeueing orphaned job {jobId} from removed node {node.Hostname}");
                            await HandleNodeFailureAsync(jobId);
                        }
                    }

                    await _hubContext.Clients.All.SendAsync("WorkerDisconnected", node.NodeId);
                    // Clean up dispatch tracking for removed node
                    _nodeDispatchCooldowns.TryRemove(kvp.Key, out _);
                    _nodeConsecutiveFailures.TryRemove(kvp.Key, out _);
                    // Don't TryRemove(_activeDispatchTasks, kvp.Key) — that key
                    // space is per-jobId now; orphaned task entries will be reaped
                    // by the next RunDispatchAsync cleanup pass.
                }
                continue;
            }

            if (timeSinceHeartbeat > timeout && node.Status != NodeStatus.Unreachable && node.Status != NodeStatus.Offline)
            {
                Log.Warning($"Cluster: Node {node.Hostname} timed out (last heartbeat {timeSinceHeartbeat.TotalSeconds:0}s ago)");
                node.Status = NodeStatus.Unreachable;
                _ = _notificationService.NotifyNodeOfflineAsync(NodeDisplayName(node));
                await _hubContext.Clients.All.SendAsync("WorkerUpdated", node);

                // Failure handling (cancel master-side transfer CTS, requeue work item)
                // is master-only — workers don't track _activeUploads / _jobCts and have no
                // queue to requeue into.
                if (isMaster && node.ActiveWorkItemId != null)
                {
                    var failJobId = node.ActiveWorkItemId;
                    bool hasActiveTransfer = _activeUploads.ContainsKey(failJobId)
                        || _activeDownloads.ContainsKey(failJobId);

                    if (hasActiveTransfer)
                    {
                        // Cancel the transfer's CTS so the upload/download fails fast
                        // instead of retrying against a dead node for hours.
                        Log.Warning($"Cluster: Node {node.Hostname} unreachable — cancelling active transfer for {failJobId}");
                        if (_jobCts.TryGetValue(failJobId, out var transferCts))
                            transferCts.Cancel();
                    }
                    else
                    {
                        await HandleNodeFailureAsync(failJobId);
                    }

                    node.ActiveWorkItemId = null;
                }
                continue;
            }

            StartHeartbeatProbe(node, isMaster);
        }
    }

    /// <summary>
    ///     Probes <paramref name="node"/> in the background unless its previous probe is still in
    ///     flight, then applies the answer under <see cref="_heartbeatApply"/>. The probe has a short
    ///     timeout of its own: the authenticated client's 30-minute timeout is sized for file
    ///     transfers, and a probe against a black-holed node must fail in seconds.
    /// </summary>
    /// <param name="node"> The node to probe (an entry of <c>_nodes</c>). </param>
    /// <param name="isMaster"> Whether this round runs on the master. </param>
    private void StartHeartbeatProbe(ClusterNode node, bool isMaster)
    {
        var nodeId = node.NodeId;
        if (!_heartbeatProbes.TryAdd(nodeId, 0)) return;
        _ = Task.Run(async () =>
        {
            try { await ProbeNodeAsync(node, isMaster); }
            finally { _heartbeatProbes.TryRemove(nodeId, out _); }
        });
    }

    /// <summary> One heartbeat probe of <paramref name="node"/> and, when it answered, its result. Never throws. </summary>
    private async Task ProbeNodeAsync(ClusterNode node, bool isMaster)
    {
        HttpClient client;
        string     baseUrl;
        string     body;
        try
        {
            client  = _discovery.CreateAuthenticatedClient();
            baseUrl = NodeBaseUrl(node);
            using var probeCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            using var response = await client.GetAsync($"{baseUrl}/api/cluster/heartbeat", probeCts.Token);
            if (!response.IsSuccessStatusCode) return;
            body = await response.Content.ReadAsStringAsync(probeCts.Token);
        }
        catch
        {
            // HTTP failed — don't update LastHeartbeat so timeout logic kicks in
            return;
        }

        await _heartbeatApply.WaitAsync();
        try
        {
            // Removed while the probe ran: nothing to apply it to. A handshake re-registers a node with a new entry (every
            // 30 s); the answer is still that node's, so it updates whichever entry is current.
            if (!_nodes.TryGetValue(node.NodeId, out var current)) return;
            await ApplyHeartbeatAsync(current, body, isMaster, client, baseUrl);
        }
        catch
        {
            // A heartbeat that cannot be applied leaves the node as it was, as when a probe fails.
        }
        finally
        {
            _heartbeatApply.Release();
        }
    }

    /// <summary> Applies one heartbeat answer of <paramref name="node"/> (status, pause flag, job reconciliation, capabilities). </summary>
    private async Task ApplyHeartbeatAsync(ClusterNode node, string body, bool isMaster, HttpClient client, string baseUrl)
    {
        var heartbeat = JsonSerializer.Deserialize<JsonElement>(body);

        // The node now runs another major version (updated or rolled back while registered): turn it away and remove it.
        // Its own answer at its registered address, so — unlike an unsigned UDP announcement — it may change cluster
        // state. Nodes older than this field send no version and are left alone.
        if (heartbeat.TryGetProperty("version", out var versionProp) && versionProp.ValueKind == JsonValueKind.String
            && versionProp.GetString() is { Length: > 0 } reported
            && !ClusterDiscoveryService.IsVersionCompatible(reported))
        {
            _discovery.RejectFromHeartbeat(node, reported);
            return;
        }

        node.LastHeartbeat = DateTime.UtcNow;
        if (node.Status == NodeStatus.Unreachable)
        {
            node.Status = NodeStatus.Online;
            Log.Information($"Cluster: Node {node.Hostname} reconnected");
            _ = _notificationService.NotifyNodeOnlineAsync(NodeDisplayName(node));
        }

        if (heartbeat.TryGetProperty("isPaused", out var pausedProp))
            node.IsPaused = pausedProp.GetBoolean();

        // The node's own update state (UpdateCheckService.GetWorkerUpdateReport): a node winding down takes no new work,
        // and the master's Updates list says what it is doing. Nodes older than this field send none.
        ApplyUpdateReport(node, heartbeat.TryGetProperty("update", out var updateProp) ? updateProp : default);
        node.SelfUpdates = heartbeat.TryGetProperty("selfUpdates", out var selfProp) && selfProp.ValueKind == JsonValueKind.True;

        // Every worker is on the multi-slot protocol — reconcile
        // each tracked job individually using the activeJobs[] /
        // completedJobIds[] / receivingJobIds[] arrays.
        await ReconcileMultiSlotHeartbeatAsync(node, heartbeat, isMaster, client, baseUrl);

        if (heartbeat.TryGetProperty("capabilities", out var caps))
        {
            try
            {
                var updated = JsonSerializer.Deserialize<WorkerCapabilities>(caps.GetRawText(), _jsonOptions);
                if (updated != null)
                {
                    var routingChanged = !string.Equals(
                        RoutingCapabilitySignature(node.Capabilities),
                        RoutingCapabilitySignature(updated),
                        StringComparison.Ordinal);
                    node.Capabilities = updated;
                    if (isMaster && routingChanged)
                    {
                        // An encoder, device, or protocol gate may just have
                        // become satisfiable. Wake dispatch immediately instead
                        // of leaving exact-profile jobs parked until the timer.
                        _ = Task.Run(async () =>
                        {
                            try { await RunDispatchAsync(); }
                            catch (Exception ex) { Log.Warning($"Cluster: capability-wake dispatch error: {ex.Message}"); }
                        });
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Could not parse capabilities from heartbeat for node {NodeId}", node.NodeId);
            }
        }

        await _hubContext.Clients.All.SendAsync("WorkerUpdated", node);
    }

    /// <summary>
    ///     Stable comparison key for fields that affect video routing. Volatile
    ///     heartbeat data such as free disk and CanAcceptJobs is intentionally
    ///     excluded so ordinary heartbeats do not trigger redundant dispatch runs.
    /// </summary>
    private static string RoutingCapabilitySignature(WorkerCapabilities? capabilities)
    {
        if (capabilities == null) return "";
        var encoders = string.Join(',', (capabilities.SupportedEncoders ?? [])
            .OrderBy(value => value, StringComparer.OrdinalIgnoreCase));
        var devices = string.Join('|', (capabilities.Devices ?? [])
            .Where(device => device != null)
            .OrderBy(device => device.DeviceId, StringComparer.OrdinalIgnoreCase)
            .Select(device => $"{device.DeviceId}:{device.DefaultConcurrency}:"
                + string.Join(',', (device.Encoders ?? []).OrderBy(value => value, StringComparer.OrdinalIgnoreCase))
                + ":" + string.Join(',', (device.SupportedCodecs ?? []).OrderBy(value => value, StringComparer.OrdinalIgnoreCase))));
        return $"{capabilities.AdvancedVideoProtocolVersion};{encoders};{devices}";
    }

    /******************************************************************
     *  Multi-Slot Heartbeat Reconciliation
     ******************************************************************/

    /// <summary>
    ///     Reconciles the master's view of a multi-slot worker against the
    ///     worker's heartbeat. Mirrors the single-slot reconciliation but
    ///     iterates per-job: progress sync, completed-job download triggers,
    ///     idle grace counters and orphan cancellation all run once per
    ///     tracked remote job assigned to this node.
    ///
    ///     <para>The optimistic <see cref="ClusterNode.ActiveJobs"/> entries
    ///     the master added at dispatch time are preserved while their
    ///     upload is still in <c>_activeUploads</c> — without that, the
    ///     heartbeat would erase the entry before the worker has accepted
    ///     the file, letting the dispatcher pick the same slot a second
    ///     time.</para>
    /// </summary>
    /// <summary>
    ///     Releases the slot a single job was holding on a node. Removes any
    ///     <see cref="ClusterNode.ActiveJobs"/> entry for the job and clears
    ///     the legacy <see cref="ClusterNode.ActiveWorkItemId"/> when it was
    ///     pointing at the same job. Idempotent; safe to call from any
    ///     failure / cancel / completion path.
    /// </summary>
    private void ReleaseActiveSlot(ClusterNode node, string jobId,
        Snacks.Services.Slots.ReleaseReason reason = Snacks.Services.Slots.ReleaseReason.NodeFailed)
    {
        // ActiveJobs is mutated from dispatch, heartbeat, and completion/failure
        // threads — RemoveAll racing an Add corrupts the list. All mutators
        // lock the node (cheap; the list is tiny).
        lock (node) { node.ActiveJobs.RemoveAll(j => j.JobId == jobId); }
        if (node.ActiveWorkItemId == jobId) node.ActiveWorkItemId = null;
        _slotLedger.Release(jobId, reason);
    }

    private async Task ReconcileMultiSlotHeartbeatAsync(
        ClusterNode node,
        JsonElement heartbeat,
        bool isMaster,
        HttpClient client,
        string baseUrl)
    {
        // Parse heartbeat arrays.
        List<ActiveJobInfo> reportedActive = new();
        if (heartbeat.TryGetProperty("activeJobs", out var ajProp) && ajProp.ValueKind == JsonValueKind.Array)
        {
            try { reportedActive = JsonSerializer.Deserialize<List<ActiveJobInfo>>(ajProp.GetRawText(), _jsonOptions) ?? new(); }
            catch { reportedActive = new(); }
        }

        var completedIds = new HashSet<string>(StringComparer.Ordinal);
        if (heartbeat.TryGetProperty("completedJobIds", out var ciProp) && ciProp.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in ciProp.EnumerateArray())
                if (item.ValueKind == JsonValueKind.String) completedIds.Add(item.GetString()!);
        }

        var receivingIds = new HashSet<string>(StringComparer.Ordinal);
        if (heartbeat.TryGetProperty("receivingJobIds", out var riProp) && riProp.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in riProp.EnumerateArray())
                if (item.ValueKind == JsonValueKind.String) receivingIds.Add(item.GetString()!);
        }

        // Reconcile is observation-only. The SlotLedger owns reservations;
        // a heartbeat may not create or delete one. We update Phase/Progress
        // on ledger rows the worker is reporting, and surface anomalies for
        // jobs the worker reports without a matching reservation. The
        // legacy preserve-rule reconciler used to wholesale-replace
        // ClusterNode.ActiveJobs every tick; that's what made it possible
        // to silently lose a slot. The dashboard chips now read from a
        // ledger projection materialised at broadcast time.
        foreach (var reported in reportedActive)
        {
            if (string.IsNullOrEmpty(reported.JobId)) continue;
            // A playback chunk is never batch work — no progress, no anomaly line (nodes keep chunks out of
            // activeJobs anyway; this is defence in depth).
            if (Snacks.Services.Slots.SlotLedger.IsPlaybackJobId(reported.JobId)) continue;
            if (_slotLedger.Contains(reported.JobId))
            {
                _slotLedger.UpdateProgress(reported.JobId, reported.Progress, reported.Phase);
            }
            else
            {
                // Worker is reporting a job the master has no reservation for.
                // Could be a stale handover from a prior master generation, a
                // node that survived a master restart with in-progress encodes,
                // or a real bug. Don't auto-reserve — log so the issue is
                // visible. Recovery (RecoverFromAsync) is the only path that
                // creates ledger rows from worker state.
                Log.Information($"Cluster: Heartbeat anomaly — node {node.Hostname} reports job {reported.JobId} ({reported.Phase}) but the ledger has no reservation. Ignoring.");
            }
        }

        // Materialise the wire-format ActiveJobs list from the ledger so the
        // dashboard chip renderer (which reads node.activeJobs[]) sees ledger
        // truth. This is the single point where the legacy field is touched.
        var snapshot = _slotLedger.Snapshot(node.NodeId);
        lock (node) { node.ActiveJobs = snapshot; }

        node.Status = node.IsPaused
            ? NodeStatus.Paused
            : (snapshot.Count > 0 ? NodeStatus.Busy : NodeStatus.Online);
        node.ActiveWorkItemId = snapshot.FirstOrDefault()?.JobId;
        node.ActiveFileName   = snapshot.FirstOrDefault()?.FileName;
        node.ActiveProgress   = snapshot.FirstOrDefault()?.Progress ?? 0;

        if (!isMaster) return;

        // For each remote job the master has assigned to this node, decide
        // whether the worker is still doing it, has finished, or has gone
        // idle on it (orphan / lost dispatch).
        var assignedJobs = _remoteJobs.Values
            .Where(rj => rj.AssignedNodeId == node.NodeId)
            .ToList();

        foreach (var job in assignedJobs)
        {
            // Master-owned transfers (upload in progress) skip the idle path
            // — the upload codepath will resolve the slot itself.
            if (_activeUploads.ContainsKey(job.Id)) continue;

            if (reportedActive.FirstOrDefault(r => r.JobId == job.Id) is { } reported)
            {
                _downloadRetryCounts.TryRemove($"_idle_grace_{job.Id}", out _);
                if (reported.Progress != job.Progress)
                {
                    job.Progress = reported.Progress;
                    await _hubContext.Clients.All.SendAsync("WorkItemUpdated", job);
                }
                continue;
            }

            if (completedIds.Contains(job.Id))
            {
                Log.Information($"Cluster: Node {node.Hostname} completed job {job.Id} — initiating download");
                _downloadRetryCounts.TryRemove($"_idle_grace_{job.Id}", out _);
                var completionBaseUrl = NodeBaseUrl(node);
                _ = Task.Run(() => HandleRemoteCompletionAsync(job.Id, completionBaseUrl));
                continue;
            }

            if (receivingIds.Contains(job.Id))
            {
                // Worker still ingesting chunks — upload is in flight from
                // somewhere (possibly retry path); leave alone.
                continue;
            }

            // Job is assigned to this node but the worker doesn't report it
            // anywhere. Apply the same idle-grace gate the legacy path uses
            // before re-queuing.
            var graceKey   = $"_idle_grace_{job.Id}";
            var graceCount = _downloadRetryCounts.AddOrUpdate(graceKey, 1, (_, c) => c + 1);
            if (graceCount >= 10)
            {
                Log.Information($"Cluster: Node {node.Hostname} idle for {graceCount} heartbeats for job {job.Id} — re-queuing");
                _downloadRetryCounts.TryRemove(graceKey, out _);

                // Tell the worker to kill any straggler encode for this job
                // before requeuing — otherwise a confused worker that's still
                // encoding silently could double-process the same job.
                _ = DeleteWorkerResourceWithRetryAsync(baseUrl, job.Id, "jobs");

                // HandleNodeFailureAsync owns the full release: it calls
                // ReleaseActiveSlot internally which clears node.ActiveJobs,
                // node.ActiveWorkItemId, and the ledger reservation in one
                // step. Don't repeat any of those here.
                await HandleNodeFailureAsync(job.Id);
            }
            else
            {
                Log.Information($"Cluster: Node {node.Hostname} appears idle for job {job.Id} (grace {graceCount}/10)");
            }
        }

        // Orphan jobs: worker is encoding something the master has no record
        // of. Tell it to cancel — same behaviour as the legacy path, just
        // applied per-active-entry.
        foreach (var reported in reportedActive)
        {
            // Never cancel (or look up) a playback chunk as an orphan batch job.
            if (Snacks.Services.Slots.SlotLedger.IsPlaybackJobId(reported.JobId)) continue;
            if (_remoteJobs.ContainsKey(reported.JobId)) continue;

            var dbFile = await _mediaFileRepo.GetByRemoteWorkItemIdAsync(reported.JobId);
            if (dbFile?.AssignedNodeId != null)
            {
                Log.Information($"Cluster: Node {node.Hostname} is working on DB-assigned job {reported.JobId} — skipping cancellation");
                continue;
            }
            Log.Information($"Cluster: Node {node.Hostname} is working on unknown job {reported.JobId} — telling it to cancel");
            _ = DeleteWorkerResourceWithRetryAsync(baseUrl, reported.JobId, "jobs");
            _ = DeleteWorkerResourceWithRetryAsync(baseUrl, reported.JobId, "files");
        }

    }

    /******************************************************************
     *  Node Status
     ******************************************************************/

    /// <summary> Updates node status and broadcasts the change to all connected clients. </summary>
    public void UpdateNodeStatus(string nodeId, NodeStatus status, string? workItemId = null,
        string? fileName = null, int progress = 0)
    {
        if (_nodes.TryGetValue(nodeId, out var node))
        {
            lock (node)
            {
                node.Status           = status;
                node.ActiveWorkItemId = workItemId;
                node.ActiveFileName   = fileName;
                node.ActiveProgress   = progress;
                node.LastHeartbeat    = DateTime.UtcNow;
            }
            _ = _hubContext.Clients.All.SendAsync("WorkerUpdated", node);
        }
    }

    /******************************************************************
     *  Job Dispatch
     ******************************************************************/

    /// <summary> Dequeues pending work items and dispatches them to the best available worker nodes. </summary>
    private async Task RunDispatchAsync()
    {
        if (!IsMasterMode) return;
        if (_transcodingService.IsPaused) return;
        // Winding down for an update: no new job goes to any worker; jobs out on workers finish and come back.
        if (_transcodingService.UpdateHold.IsActive) return;
        if (!await _dispatchLock.WaitAsync(0)) return;

        try
        {
            // Clean up completed dispatch tasks
            foreach (var kvp in _activeDispatchTasks)
            {
                if (kvp.Value.IsCompleted)
                    _activeDispatchTasks.TryRemove(kvp.Key, out _);
            }

            // Skip dispatch entirely if no worker nodes have a free slot.
            // Multi-slot nodes can be in NodeStatus.Busy with one slot occupied
            // and a second slot still free — that case still qualifies. The
            // per-node dispatch-task gate that used to live here was a holdover
            // from single-slot dispatch; it serialised every upload to a node
            // and blocked the second slot from filling until the first job's
            // upload-and-handoff finished. Per-job (_activeUploads) and
            // per-slot (HasFreeSlot via node.ActiveJobs) accounting now make
            // that lock unnecessary.
            //
            // Uploading / Downloading are also accepted: dispatch flips status
            // to Uploading right after a successful reservation, so without
            // this the very first dispatch in a tick would knock the node out
            // of the candidate pool for the rest of that tick — silently
            // serialising every multi-slot node to one upload at a time.
            bool hasAvailableNodes = _nodes.Values.Any(n =>
                n.Role == "node"
                && IsDispatchableStatus(n.Status)
                && AcceptsNewWork(n) && HasFreeSlot(n) && IsNodeWithinSchedule(n) && IsNodeWarmedUp(n));
            if (!hasAvailableNodes) return;

            var globalOptions = LoadEncoderOptions();

            // Items that failed FindBestSlot or whose chosen slot raced this
            // tick. Excluded from subsequent dequeues so the loop doesn't
            // re-pick the same blocked item every iteration — and, more
            // importantly, doesn't have to break the moment a video item
            // can't find a video slot, which would strand a music item
            // sitting behind it. Keyed by NormalizedPath, not WorkItem.Id —
            // window eviction/rehydration mints a fresh Guid for the same DB
            // row, which would defeat an id-keyed set mid-tick.
            var skipThisTick = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            while (true)
            {
                // Recompute available workers each iteration (slots fill as we dispatch)
                var availableNow = _nodes.Values
                    .Where(n => n.Role == "node"
                        && IsDispatchableStatus(n.Status)
                        && AcceptsNewWork(n) && HasFreeSlot(n) && IsNodeWithinSchedule(n) && IsNodeWarmedUp(n)
                        && (!_nodeDispatchCooldowns.TryGetValue(n.NodeId, out var cd) || DateTime.UtcNow >= cd))
                    .ToList();
                if (availableNow.Count == 0) break;

                bool any4KWorker    = availableNow.Any(n => GetNodeSettings(n.NodeId)?.Exclude4K != true);
                bool anyNon4KWorker = availableNow.Any(n => GetNodeSettings(n.NodeId)?.Only4K != true);

                // When master has local encoding with 4K routing, only dispatch items the master won't handle
                var masterNs = _config.LocalEncodingEnabled ? GetNodeSettings(_config.NodeId) : null;
                bool masterExcludes4K = masterNs?.Exclude4K == true;
                bool masterOnly4K     = masterNs?.Only4K == true;

                // Snapshot every source path that's currently in flight on a
                // remote worker (assigned + uploading + downloading). The
                // dispatcher already de-duplicates by WorkItem.Id; this closes
                // the same-path-different-Id variant where two distinct work
                // items pointing at the same source file can race through
                // FinalizeCompletionAsync and have the second one trip the
                // source-existence check after the first one replaces the
                // original.
                var inFlightPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var rj in _remoteJobs.Values)
                    inFlightPaths.Add(Path.GetFullPath(rj.Path));
                foreach (var uploadId in _activeUploads.Keys)
                {
                    var uploadItem = _transcodingService.GetWorkItem(uploadId);
                    if (uploadItem != null)
                        inFlightPaths.Add(Path.GetFullPath(uploadItem.Path));
                }

                bool clusterMusicEnabled = globalOptions.Music?.DispatchToCluster ?? true;

                // Slot availability by kind. The synthetic "music" device only
                // takes music jobs and GPU/CPU devices only take video jobs
                // (see ScoreSlot), so a node can have a free music slot while
                // every video slot is busy — or vice versa. Computed once per
                // iteration so the filter below skips an entire kind early
                // when no slot of that kind is free, instead of letting the
                // dequeue thrash on items it can't place.
                bool hasMusicSlotFree = false;
                bool hasVideoSlotFree = false;
                foreach (var n in availableNow)
                {
                    var devs = n.Capabilities?.Devices;
                    if (devs == null) continue;
                    foreach (var d in devs)
                    {
                        if (!IsDeviceEnabled(n, d.DeviceId)) continue;
                        int cap = EffectiveDeviceCapacity(n, d);
                        if (cap <= 0) continue;
                        if (UsedDeviceSlots(n, d.DeviceId) >= cap) continue;
                        if (d.DeviceId == "music") hasMusicSlotFree = true;
                        else                       hasVideoSlotFree = true;
                    }
                    if (hasMusicSlotFree && hasVideoSlotFree) break;
                }

                // The pending queue lives in the DB; the in-memory window the dequeue
                // below reads from may have run dry (master paused/off-schedule means
                // no local scheduler is refilling it). Top it up so workers keep
                // pulling work straight through a 500k-row backlog.
                await _transcodingService.EnsureQueueWindowAsync();

                // Claim, don't dequeue: the item stays Pending and in the queue
                // window while this iteration evaluates it (policy, slot search,
                // pre-dispatch gate). Bounces just release the claim — the item
                // never flashes Processing in the UI and never needs a requeue.
                var workItem = _transcodingService.ClaimForRemoteDispatch(item =>
                {
                    if (skipThisTick.Contains(item.NormalizedPath)) return false;

                    // Music items take a different routing path — the 4K worker checks
                    // are video-only. Eligible only when (a) cluster dispatch is enabled
                    // for music, and (b) some worker has a free music slot right now.
                    if (item.Kind == MediaKind.Music)
                    {
                        if (!clusterMusicEnabled || !hasMusicSlotFree) return false;
                        if (inFlightPaths.Contains(Path.GetFullPath(item.Path))) return false;
                        return true;
                    }

                    // Video items need a free non-music slot.
                    if (!hasVideoSlotFree) return false;

                    if (masterExcludes4K && !item.Is4K && !anyNon4KWorker) return false;
                    if (masterOnly4K     &&  item.Is4K && !any4KWorker)    return false;

                    if (inFlightPaths.Contains(Path.GetFullPath(item.Path))) return false;

                    return item.Is4K ? any4KWorker : anyNon4KWorker;
                });
                if (workItem == null) break;

                // Claim discipline: every exit from this iteration that did not
                // commit the dispatch must release the claim, or the item would be
                // invisible to all pickers until the TTL purge.
                bool committed = false;
                try
                {

                    // Source-vanished guard: the source can disappear between scan-time
                    // enqueue and remote dispatch (user deletes the folder, file is renamed,
                    // network share drops the path). Drop the item now rather than upload
                    // a stale path to a worker and have it fail with "source missing".
                    if (!File.Exists(workItem.Path))
                    {
                        Log.Information($"Cluster: Dropping {workItem.FileName}: source file no longer exists at dispatch time");
                        await _transcodingService.DropMissingWorkItemAsync(workItem);
                        continue;
                    }

                    VideoPolicyResolution? basePolicy = null;
                    if (workItem.Kind == MediaKind.Video)
                    {
                        basePolicy = _transcodingService.ResolveVideoPolicyForWorkItem(workItem, globalOptions);
                        if (!string.IsNullOrEmpty(basePolicy.Plan.BlockingReason))
                        {
                            skipThisTick.Add(workItem.NormalizedPath);
                            try { await _hubContext.Clients.All.SendAsync("WorkItemUpdated", workItem); } catch { }
                            continue;
                        }
                        if (basePolicy.Plan.Action == AdvancedVideoAction.Skip)
                        {
                            await _transcodingService.MarkDispatchSkippedAsync(workItem,
                                basePolicy.Plan.RuleName == null ? "advanced video policy" : $"advanced video rule '{basePolicy.Plan.RuleName}'");
                            continue;
                        }
                    }

                    // FindBestSlot picks the best (node, device) pair across the
                    // whole cluster — original behavior, preserves load-spread and
                    // codec-aware selection. If null, this item can't be placed
                    // by any current candidate; mark it skippable for the rest of
                    // this tick and continue (instead of breaking the loop, which
                    // would strand other-kind items behind it).
                    var slot = FindBestSlot(workItem, globalOptions);
                    if (slot == null)
                    {
                        if (!string.IsNullOrWhiteSpace(basePolicy?.Plan.ExplicitEncoder))
                            workItem.WaitReason = $"Waiting for exact encoder {basePolicy.Plan.ExplicitEncoder}; no compatible local or worker slot is currently available.";
                        else if (basePolicy?.Plan is { IsAdvanced: true } advancedPlan)
                        {
                            bool protocolCandidate = availableNow.Any(node =>
                                node.Capabilities?.AdvancedVideoProtocolVersion >= advancedPlan.ProtocolVersion);
                            workItem.WaitReason = protocolCandidate
                                ? $"Waiting for an available worker encoder/device slot for profile {advancedPlan.ProfileName ?? advancedPlan.Action.ToString()}."
                                : $"Waiting for worker Advanced Video protocol v{advancedPlan.ProtocolVersion}; connected workers are incompatible.";
                        }
                        skipThisTick.Add(workItem.NormalizedPath);
                        try { await _hubContext.Clients.All.SendAsync("WorkItemUpdated", workItem); } catch { }
                        continue;
                    }

                    var bestNode = slot.Value.Node;
                    var deviceId = slot.Value.DeviceId;

                    var nodeOverride = GetNodeSettings(bestNode.NodeId)?.EncodingOverrides;
                    var finalResolution = workItem.Kind == MediaKind.Video
                        ? _transcodingService.ResolveVideoPolicyForWorkItem(workItem, globalOptions, nodeOverride)
                        : null;
                    var finalOptions = finalResolution?.Options
                        ?? EncoderOptionsOverride.ApplyOverrides(globalOptions, FolderOverrideResolver?.Invoke(workItem.Path), nodeOverride);
                    if (!string.IsNullOrEmpty(finalResolution?.Plan.BlockingReason))
                    {
                        workItem.WaitReason = finalResolution.Plan.BlockingReason;
                        skipThisTick.Add(workItem.NormalizedPath);
                        continue;
                    }
                    workItem.WaitReason = null;

                    // Force-mux items ("Process Item" / "Process Directory") dispatch as Hybrid even
                    // when the global mode is Transcode. The upgraded mode survives the pre-dispatch
                    // skip gate below and is cloned into the JobMetadata sent to the worker, so the
                    // worker mux-passes an at-target file (video copy, container normalized) instead
                    // of re-encoding or skipping it.
                    if (workItem.ForceMux && (finalResolution?.Plan.Action ?? AdvancedVideoAction.UseSimpleSettings) == AdvancedVideoAction.UseSimpleSettings
                                          && finalOptions.EncodingMode == EncodingMode.Transcode)
                        finalOptions.EncodingMode = EncodingMode.Hybrid;

                    // Pre-dispatch skip gate (mirror of the local FinaliseForDispatchAsync).
                    // Resolves any missing OriginalLanguage live, persists it, merges it into
                    // finalOptions, and re-runs WouldSkipUnderOptions against those merged
                    // options. Catches the same three cases the local path does — legacy rows,
                    // settings flipped between queue add and remote dispatch, force-adds — so
                    // remote workers don't waste time on no-op encodes either.
                    //
                    // A throw here just skips the item for this tick: it is still Pending and
                    // still in the work queue (we only hold a claim), so there is nothing to
                    // roll back — the ledger reservation happens further down.
                    bool stillNeedsEncode;
                    try
                    {
                        stillNeedsEncode = await _transcodingService.FinaliseForDispatchAsync(workItem, finalOptions, CancellationToken.None);
                    }
                    catch (Exception ex)
                    {
                        Log.Warning($"Cluster: pre-dispatch finalisation failed for {workItem.FileName} — will retry next tick: {ex.Message}");
                        skipThisTick.Add(workItem.NormalizedPath);
                        continue;
                    }
                    if (!stillNeedsEncode)
                    {
                        // Marks the DB row Skipped and removes the still-queued item from
                        // the work queue; our claim is released by the finally below.
                        await _transcodingService.MarkDispatchSkippedAsync(workItem,
                            "cluster pre-dispatch check — file already meets target under current options");
                        continue;
                    }

                    // Cancel/Stop race: workItem.Status could have flipped during the awaits
                    // inside FinaliseForDispatchAsync. Without this, the dispatch task would
                    // upload + run the encode despite the user having cancelled.
                    if (workItem.Status is WorkItemStatus.Cancelled or WorkItemStatus.Stopped)
                    {
                        Log.Information($"Dropping {workItem.FileName}: cancelled/stopped during cluster dispatch finalisation");
                        continue;
                    }

                    // Optimistic slot accounting: claim the slot now so the next
                    // iteration of this dispatch loop counts it against the
                    // device's cap before the heartbeat reflects the new state.
                    // ActiveJobs is the authoritative per-slot accounting;
                    // ActiveWorkItemId is kept in sync as a "first active" hint
                    // for legacy UI fields.
                    //
                    // _activeUploads is pre-claimed synchronously with the
                    // ActiveJobs.Add so the heartbeat reconciliation that runs
                    // between this loop's awaits sees the slot as held — without
                    // this, the gap between here and DispatchToNodeAsync's body
                    // running on the thread pool lets a heartbeat strip the
                    // entry and the next dispatch tick double-books the slot.
                    // Atomic slot reservation via the ledger. Returns false if
                    // capacity raced (e.g. another dispatch tick or recovery path
                    // grabbed the same slot first). On false we requeue and let
                    // the next tick try a different slot.
                    if (!_slotLedger.TryReserve(bestNode.NodeId, deviceId, workItem.Id, workItem.FileName))
                    {
                        Log.Information($"Cluster: Slot reservation lost for {workItem.FileName} on {bestNode.Hostname}/{deviceId} — will retry next tick");
                        continue;
                    }

                    // ── DISPATCH COMMIT ──
                    // The slot is reserved: only now does the item leave the pending queue
                    // and become visibly active. Committing here (not in DispatchToNodeAsync)
                    // matters because that method's re-attach branches return before its own
                    // status write, and its resume path can rekey workItem.Id.
                    _transcodingService.CommitDispatchClaim(workItem);
                    workItem.Status = WorkItemStatus.Uploading;
                    committed = true;

                    _slotLedger.TransitionPhase(workItem.Id, Snacks.Services.Slots.SlotPhase.Uploading);

                    _activeUploads.TryAdd(workItem.Id, true);
                    bestNode.ActiveWorkItemId = workItem.Id;
                    // Legacy projection field — populated immediately so any UI
                    // broadcast between dispatch and the next heartbeat shows
                    // the new reservation. The heartbeat reconcile rebuilds this
                    // list from the ledger on every tick.
                    lock (bestNode)
                    {
                        bestNode.ActiveJobs.Add(new ActiveJobInfo
                        {
                            JobId    = workItem.Id,
                            DeviceId = deviceId,
                            FileName = workItem.FileName,
                            Progress = 0,
                            Phase    = "Uploading",
                        });
                    }
                    bestNode.Status = NodeStatus.Uploading;

                    // Stash the chosen device on the work item so the encode-history
                    // ledger can attribute the encode to the right slot family even
                    // after the slot has been released back to the pool.
                    workItem.DispatchedDeviceId = deviceId;

                    // Snapshot the dispatched options under the jobId so the completion path can
                    // read back exactly what the worker was dispatched with — even if the master's
                    // _lastOptions has shifted since (settings save, Re-evaluate, etc.).
                    _dispatchedOptions[workItem.Id] = finalOptions.Clone();

                    // Track each dispatch task per-jobId so multiple uploads to
                    // the same node can run in parallel. The dictionary is used
                    // for cleanup hygiene only — slot capacity is gated by
                    // HasFreeSlot, not by counting tasks here.
                    //
                    // Outer try/catch releases the pre-claimed slot + upload
                    // entry if Task.Run's body throws before DispatchToNodeAsync
                    // can register its own cleanup paths — otherwise a
                    // synchronous throw would leak the reservation forever.
                    var capturedNode = bestNode;
                    var capturedItem = workItem;
                    var capturedOpts = finalOptions;
                    var capturedDev  = deviceId;
                    var dispatchTask = Task.Run(async () =>
                    {
                        try
                        {
                            await DispatchToNodeAsync(capturedNode, capturedItem, capturedOpts, capturedDev, preClaimed: true);
                        }
                        catch (Exception ex)
                        {
                            Log.Information($"Cluster: Dispatch task threw for {capturedItem.FileName}: {ex.Message} — releasing pre-claim");
                            _activeUploads.TryRemove(capturedItem.Id, out _);
                            ReleaseActiveSlot(capturedNode, capturedItem.Id, Snacks.Services.Slots.ReleaseReason.DispatchThrew);
                        }
                    });
                    _activeDispatchTasks[workItem.Id] = dispatchTask;
                }
                finally
                {
                    if (!committed) _transcodingService.ReleaseDispatchClaim(workItem);
                }
            }

        }
        finally
        {
            _dispatchLock.Release();
        }
    }

    /// <summary>
    ///     Uploads source file with embedded metadata, verifies the upload.
    ///     The worker node begins encoding autonomously upon successful upload.
    ///
    ///     <para><paramref name="preClaimed"/> = <see langword="true"/> when
    ///     the caller has already inserted <paramref name="workItem"/>'s id
    ///     into <c>_activeUploads</c> as part of an atomic slot reservation
    ///     under <c>_dispatchLock</c>. The duplicate-detection block below
    ///     is then skipped — there is no concurrent dispatch to detect, and
    ///     re-running TryAdd would falsely trip it.</para>
    /// </summary>
    private async Task DispatchToNodeAsync(ClusterNode node, WorkItem workItem, EncoderOptions options, string deviceId = "", bool preClaimed = false)
    {
        if (!preClaimed && !_activeUploads.TryAdd(workItem.Id, true))
        {
            if (_remoteJobs.ContainsKey(workItem.Id))
            {
                // A real concurrent dispatch is in flight (item is registered in
                // _remoteJobs). Don't requeue — that races with the in-flight attempt
                // and zeroes TransferProgress mid-upload.
                Log.Information($"Cluster: Upload already in progress for {workItem.FileName} — skipping duplicate dispatch");
            }
            else
            {
                // Stale _activeUploads entry from a prior aborted attempt. On the
                // (legacy, non-preClaimed) path the item was committed out of the
                // queue before this call — returning silently here would orphan it
                // (no AssignedNodeId, not in _remoteJobs, not in _workQueue).
                // Clear the stale entry and requeue so the next dispatch tick can retry.
                Log.Information($"Cluster: Stale _activeUploads entry for {workItem.FileName} — clearing and requeueing");
                _activeUploads.TryRemove(workItem.Id, out _);
                _transcodingService.RequeueWorkItem(workItem, silent: true);
            }
            // Note: legacy per-node nodeLock.Release() removed when multi-slot
            // dispatch eliminated the per-node serialization gate.
            return;
        }

        // A new dispatch attempt of this job: cleanup still retrying for an earlier one (same job id) stops, so it never
        // cancels or deletes this run on the node.
        BeginDispatchAttempt(workItem.Id);

        // Pre-dispatch check: ask the node what it's doing before committing.
        // The master's in-memory state can drift from reality (e.g., node is still
        // retrying a failed encode that the master already re-queued). The node is
        // the source of truth — if it says it's busy, don't dispatch.
        var preCheckUrl = NodeBaseUrl(node);
        try
        {
            var hbResponse = await _discovery.CreateAuthenticatedClient()
                .GetAsync($"{preCheckUrl}/api/cluster/heartbeat");
            if (hbResponse.IsSuccessStatusCode)
            {
                var hbBody = await hbResponse.Content.ReadAsStringAsync();
                var hbData = JsonSerializer.Deserialize<JsonElement>(hbBody);

                static IEnumerable<string> ReadJobIdArray(JsonElement data, string field)
                {
                    if (!data.TryGetProperty(field, out var prop) || prop.ValueKind != JsonValueKind.Array)
                        yield break;
                    foreach (var item in prop.EnumerateArray())
                    {
                        if (item.ValueKind == JsonValueKind.String)
                            yield return item.GetString()!;
                        else if (item.ValueKind == JsonValueKind.Object
                            && item.TryGetProperty("jobId", out var jp)
                            && jp.ValueKind == JsonValueKind.String)
                            yield return jp.GetString()!;
                    }
                }

                var activeIds    = new HashSet<string>(ReadJobIdArray(hbData, "activeJobs"),      StringComparer.Ordinal);
                var completedIds = new HashSet<string>(ReadJobIdArray(hbData, "completedJobIds"), StringComparer.Ordinal);
                var receivingIds = new HashSet<string>(ReadJobIdArray(hbData, "receivingJobIds"), StringComparer.Ordinal);

                // Worker is already in some phase for THIS work item. Re-attach
                // instead of re-uploading; another fresh upload would race with
                // the in-flight state. Note: with multi-slot we don't care
                // what *other* jobs the worker has — it has free slots for ours.
                if (completedIds.Contains(workItem.Id))
                {
                    Log.Information($"Cluster: Node {node.Hostname} already has output for {workItem.FileName} — re-attaching for download");
                    _activeUploads.TryRemove(workItem.Id, out _);
                    workItem.AssignedNodeId   = node.NodeId;
                    workItem.AssignedNodeName = node.Hostname;
                    _remoteJobs[workItem.Id]  = workItem;
                    UpdateNodeStatus(node.NodeId, NodeStatus.Busy, workItem.Id, workItem.FileName);
                    _ = Task.Run(() => HandleRemoteCompletionAsync(workItem.Id, NodeBaseUrl(node)));
                    return;
                }

                if (activeIds.Contains(workItem.Id))
                {
                    Log.Information($"Cluster: Node {node.Hostname} is already encoding {workItem.FileName} — re-attaching, no re-dispatch");
                    _activeUploads.TryRemove(workItem.Id, out _);
                    workItem.AssignedNodeId   = node.NodeId;
                    workItem.AssignedNodeName = node.Hostname;
                    // The dispatch commit set Uploading; this item is actually past
                    // upload and encoding on the node. Progress callbacks never touch
                    // Status, so set it here or the card would show Uploading forever.
                    workItem.Status           = WorkItemStatus.Processing;
                    workItem.RemoteJobPhase   = "Encoding";
                    _remoteJobs[workItem.Id]  = workItem;
                    UpdateNodeStatus(node.NodeId, NodeStatus.Busy, workItem.Id, workItem.FileName);
                    return;
                }

                if (receivingIds.Contains(workItem.Id))
                {
                    // Worker still has a partial source file from the previous interrupted
                    // upload. Fall through to the upload path — UploadFileToNodeAsync will
                    // resume from the chunk-aligned offset via GetNodeReceivedBytesAsync.
                    Log.Information($"Cluster: Node {node.Hostname} has partial upload for {workItem.FileName} — resuming");
                }
                // Worker doing other jobs is fine — the master picked this slot
                // because HasFreeSlot said capacity exists. Heartbeat reconcile
                // handles orphan cleanup; we don't need to police it here.
            }
        }
        catch (Exception ex)
        {
            Log.Warning($"Cluster: Pre-dispatch check failed for {node.Hostname}: {ex.Message} — proceeding with dispatch");
        }

        var baseUrl  = NodeBaseUrl(node);
        var jobCts   = new CancellationTokenSource();
        var uploadId = workItem.Id; // Track the original ID for _activeUploads cleanup
        _jobCts[workItem.Id] = jobCts;

        try
        {
            // Check if we can reuse a previous work item ID for upload resume
            var dbFile = await _mediaFileRepo.GetByPathAsync(Path.GetFullPath(workItem.Path));
            if (dbFile?.RemoteWorkItemId != null)
            {
                // Verify the node still has partial data before committing to the old ID
                long partialBytes = 0;
                try
                {
                    var checkClient = _discovery.CreateAuthenticatedClient();
                    partialBytes = await _fileTransfer.GetNodeReceivedBytesAsync(checkClient, baseUrl, dbFile.RemoteWorkItemId);
                }
                catch { }

                if (partialBytes > 0)
                {
                    // Node has partial data — reuse the ID for resume.
                    // EVERYTHING keyed by the old ID must be re-keyed: the slot
                    // ledger reservation, the optimistic ActiveJobs chip, and the
                    // dispatched-options snapshot. All later release/completion
                    // paths key by the NEW ID — anything left under the old ID
                    // would leak (the ledger row would hold the slot forever).
                    var oldId = workItem.Id;
                    workItem.Id = dbFile.RemoteWorkItemId;
                    _transcodingService.ReplaceWorkItemId(oldId, workItem.Id, workItem);
                    _jobCts.TryRemove(oldId, out _);
                    _jobCts[workItem.Id] = jobCts;
                    _activeUploads.TryRemove(oldId, out _);
                    _activeUploads.TryAdd(workItem.Id, true);
                    _slotLedger.Rekey(oldId, workItem.Id);
                    if (_dispatchedOptions.TryRemove(oldId, out var dispatchedSnapshot))
                        _dispatchedOptions[workItem.Id] = dispatchedSnapshot;
                    lock (node)
                    {
                        foreach (var chip in node.ActiveJobs)
                            if (chip.JobId == oldId) chip.JobId = workItem.Id;
                    }
                    uploadId = workItem.Id;
                    Log.Information($"Cluster: Reusing previous job ID {workItem.Id} for {workItem.FileName} (node has {partialBytes} bytes)");
                }
                else
                {
                    // Node doesn't have this job anymore — clear stale ID and start fresh
                    Log.Information($"Cluster: Stale RemoteWorkItemId {dbFile.RemoteWorkItemId} for {workItem.FileName} — node has no data, starting fresh");
                    await _mediaFileRepo.ClearRemoteWorkItemIdAsync(Path.GetFullPath(workItem.Path));
                }
            }

            // WAL: Queued → Uploading
            var uploadScope = await _stateTransitions.BeginAsync(workItem.Id, "Queued", "Uploading");
            _activeTransitions[workItem.Id] = uploadScope;

            workItem.Status           = WorkItemStatus.Uploading;
            workItem.AssignedNodeId   = node.NodeId;
            workItem.AssignedNodeName = node.Hostname;
            workItem.RemoteJobPhase   = "Uploading";
            await _hubContext.Clients.All.SendAsync("WorkItemUpdated", workItem);

            await _mediaFileRepo.AssignToRemoteNodeAsync(
                Path.GetFullPath(workItem.Path), workItem.Id, node.NodeId, node.Hostname,
                node.IpAddress, node.Port, "Uploading", deviceId);
            _remoteJobs[workItem.Id] = workItem;
            UpdateNodeStatus(node.NodeId, NodeStatus.Uploading, workItem.Id, workItem.FileName);

            await uploadScope.CompleteAsync();
            _activeTransitions.TryRemove(workItem.Id, out _);

            // Lazy probe: items restored from DB on startup don't have probe data yet
            if (workItem.Probe == null)
                workItem.Probe = await _ffprobeService.ProbeAsync(workItem.Path, jobCts.Token);

            // Resolve the master's effective slot capacity for the chosen device so
            // the worker can grow its slot pool to match. Without this, a user's
            // MaxConcurrency override above the device's hardcoded DefaultConcurrency
            // would let the master dispatch N parallel jobs while the worker's
            // semaphore silently caps at 1 — handoff after upload would 503.
            int? deviceMaxConcurrency = null;
            if (!string.IsNullOrEmpty(deviceId))
            {
                var dev = node.Capabilities?.Devices?.FirstOrDefault(d => d.DeviceId == deviceId);
                if (dev != null)
                    deviceMaxConcurrency = EffectiveDeviceCapacity(node, dev);
            }

            var clonedOptions = await CloneOptionsForWorkerAsync(options, workItem.Path, workItem.Id, jobCts.Token);

            // Compute the master's view of the final output path so we can offer
            // it up front when running in shared-storage mode. Mirrors the
            // selection in HandleRemoteCompletionAsync so master and node land on
            // the same path — divergence here would mean the master polls a path
            // the node never wrote to.
            var nodeSettings  = GetNodeSettings(node.NodeId);
            var offerShared   = _config.SharedStorageEnabled && nodeSettings?.DisableSharedStorage != true;

            string? sharedInputPath = null;
            string? sharedOutputDir = null;
            string? sharedOutputPath = null;
            if (offerShared)
            {
                sharedInputPath = Path.GetFullPath(workItem.Path);

                // Per-kind output extension. The previous master assumed video
                // (.mkv/.mp4) for every job, so a music encode whose worker
                // produced "track [snacks].m4a" landed at the master as
                // "track [snacks].mkv" — playable as audio but cosmetically
                // wrong. The router knows the kind's true extension.
                var ext = _routers.For(workItem.Kind).ExpectedOutputExtension(clonedOptions);
                var baseName       = Path.GetFileNameWithoutExtension(workItem.FileName);
                var outputFileName = $"{baseName} [snacks]{ext}";
                string outputDir = !string.IsNullOrEmpty(clonedOptions.OutputDirectory)
                    ? clonedOptions.OutputDirectory!
                    : _fileService.GetDirectory(workItem.Path);
                sharedOutputDir  = Path.GetFullPath(outputDir);
                sharedOutputPath = Path.GetFullPath(Path.Combine(sharedOutputDir, outputFileName));
            }

            // Build metadata for autonomous encoding on the worker
            var metadata = new JobMetadata
            {
                JobId    = workItem.Id,
                FileName = workItem.FileName,
                FileSize = workItem.Size,
                Options  = clonedOptions,
                VideoPlan = workItem.VideoPlan?.Clone(),
                Probe    = workItem.Probe,
                Duration = workItem.Length,
                Bitrate  = workItem.Bitrate,
                IsHevc   = workItem.IsHevc,
                Is4K     = workItem.Is4K,
                Kind     = workItem.Kind,
                // Empty deviceId for legacy nodes — they auto-pick on the worker side.
                DeviceId                     = string.IsNullOrEmpty(deviceId) ? null : deviceId,
                DeviceMaxConcurrency         = deviceMaxConcurrency,
                SharedStorageInputPath       = sharedInputPath,
                SharedStorageOutputPath      = sharedOutputPath,
                SharedStorageOutputDirectory = sharedOutputDir,
            };

            var client = _discovery.CreateAuthenticatedClient();
            // Register metadata on worker before uploading. Reply tells us whether
            // the node accepted shared mode or wants the regular upload path.
            var ack = await _fileTransfer.RegisterMetadataAsync(client, baseUrl, metadata, jobCts.Token);
            var sharedMode = ack.Mode == "shared";

            if (sharedMode && sharedOutputPath != null)
            {
                _sharedJobOutputPaths[workItem.Id] = sharedOutputPath;
                workItem.TransferProgress = 100;
                Log.Information($"Cluster: Shared-storage dispatch for {workItem.FileName} — node will read source directly and place output at {sharedOutputPath}");
            }
            else if (offerShared)
            {
                Log.Information($"Cluster: Shared-storage dispatch fell back to upload for {workItem.FileName}" +
                    (ack.Reason != null ? $" — {ack.Reason}" : ""));
            }

            if (!sharedMode)
            {
                // Acquire the upload concurrency gate — gates how many uploads
                // can be in flight cluster-wide and per-node. The slot ledger
                // already reserved hardware capacity; this is the orthogonal
                // network-side concurrency limit. Held until upload completes
                // or DispatchToNodeAsync exits via dispose.
                IAsyncDisposable? throttleHandle = _transferThrottle != null
                    ? await _transferThrottle.AcquireUploadAsync(node.NodeId, jobCts.Token)
                    : null;
                try
                {
                    // Upload file as pure binary chunks
                    await _fileTransfer.UploadFileToNodeAsync(client, baseUrl, workItem, jobCts.Token);
                }
                finally
                {
                    if (throttleHandle != null) await throttleHandle.DisposeAsync();
                }

                // Verify upload
                var receivedBytes = await _fileTransfer.GetNodeReceivedBytesAsync(client, baseUrl, workItem.Id);
                if (receivedBytes != workItem.Size)
                {
                    Log.Warning($"Cluster: Upload verification failed for {workItem.FileName} — expected {workItem.Size}, node has {receivedBytes}");
                    _ = DeleteWorkerResourceWithRetryAsync(baseUrl, workItem.Id);
                    throw new Exception("Upload verification failed");
                }
            }

            // WAL: Uploading → Encoding
            var encodeScope = await _stateTransitions.BeginAsync(workItem.Id, "Uploading", "Encoding");
            _activeTransitions[workItem.Id] = encodeScope;

            workItem.Status           = WorkItemStatus.Processing;
            workItem.RemoteJobPhase   = "Encoding";
            workItem.TransferProgress = 0;
            // Stamp encode-start at the Uploading→Encoding handover so the
            // history ledger's EncodeSeconds reflects actual encode wall time,
            // not (now - CreatedAt) which would include queue-wait + upload.
            workItem.StartedAt        = DateTime.UtcNow;
            await _mediaFileRepo.UpdateRemoteJobPhaseAsync(Path.GetFullPath(workItem.Path), "Encoding");
            await _hubContext.Clients.All.SendAsync("WorkItemUpdated", workItem);

            if (ShouldDispatchExternal)
                _ = _notificationService.NotifyEncodeStartedAsync(Path.GetFileName(workItem.Path));

            await encodeScope.CompleteAsync();
            _activeTransitions.TryRemove(workItem.Id, out _);

            // Node is no longer receiving — transition from Uploading to Busy
            UpdateNodeStatus(node.NodeId, NodeStatus.Busy, workItem.Id, workItem.FileName);

            // Dispatch succeeded — clear any cooldowns for this node
            _nodeConsecutiveFailures.TryRemove(node.NodeId, out _);
            _nodeDispatchCooldowns.TryRemove(node.NodeId, out _);

            Log.Information($"Cluster: Job {workItem.FileName} dispatched to {node.Hostname} (autonomous encoding)");
        }
        catch (OperationCanceledException) when (jobCts.IsCancellationRequested)
        {
            if (node.Status == NodeStatus.Unreachable)
            {
                // Node timed out mid-upload — requeue the work item
                Log.Information($"Cluster: Upload cancelled due to node timeout for {workItem.FileName} — re-queuing");
                await CompleteActiveTransitionAsync(workItem.Id);
                _ = DeleteWorkerResourceWithRetryAsync(baseUrl, workItem.Id);
                workItem.AssignedNodeId   = null;
                workItem.AssignedNodeName = null;
                workItem.RemoteJobPhase   = null;
                workItem.TransferProgress = 0;
                _remoteJobs.TryRemove(workItem.Id, out _);
                _sharedJobOutputPaths.TryRemove(workItem.Id, out _);
                if (_jobCts.TryRemove(workItem.Id, out var timeoutCts))
                    timeoutCts.Dispose();
                await _mediaFileRepo.ClearRemoteAssignmentAsync(Path.GetFullPath(workItem.Path), MediaFileStatus.Queued);
                _transcodingService.RequeueWorkItem(workItem);
                ApplyDispatchCooldown(node.NodeId);
                ReleaseActiveSlot(node, workItem.Id, Snacks.Services.Slots.ReleaseReason.NodeFailed);
                UpdateNodeStatus(node.NodeId, NodeStatus.Unreachable);
            }
            else
            {
                // User-initiated cancellation — don't re-queue, let CancelWorkItemAsync handle status
                Log.Information($"Cluster: Upload cancelled by user for {workItem.FileName}");
                await CompleteActiveTransitionAsync(workItem.Id);
                _ = DeleteWorkerResourceWithRetryAsync(baseUrl, workItem.Id);
                _remoteJobs.TryRemove(workItem.Id, out _);
                _sharedJobOutputPaths.TryRemove(workItem.Id, out _);
                ReleaseActiveSlot(node, workItem.Id, Snacks.Services.Slots.ReleaseReason.Cancelled);
                UpdateNodeStatus(node.NodeId, node.ActiveJobs.Count > 0 ? NodeStatus.Busy : NodeStatus.Online);
            }
        }
        catch (Exception ex)
        {
            Log.Warning($"Cluster: Failed to dispatch {workItem.FileName} to {node.Hostname}: {ex.Message}");
            Log.Information($"Cluster: Dispatch stack trace: {ex}");
            workItem.ErrorMessage = $"Dispatch failed: {ex.Message}";
            await _hubContext.Clients.All.SendAsync("WorkItemUpdated", workItem);
            await CompleteActiveTransitionAsync(workItem.Id);
            _ = DeleteWorkerResourceWithRetryAsync(baseUrl, workItem.Id);

            workItem.AssignedNodeId   = null;
            workItem.AssignedNodeName = null;
            workItem.RemoteJobPhase   = null;
            workItem.TransferProgress = 0;
            _remoteJobs.TryRemove(workItem.Id, out _);
            _sharedJobOutputPaths.TryRemove(workItem.Id, out _);
            if (_jobCts.TryRemove(workItem.Id, out var failedCts))
                failedCts.Dispose();
            await _mediaFileRepo.ClearRemoteAssignmentAsync(Path.GetFullPath(workItem.Path), MediaFileStatus.Queued);
            _transcodingService.RequeueWorkItem(workItem);
            ApplyDispatchCooldown(node.NodeId);
            // Release the optimistic slot so the dispatcher can pick this device again.
            ReleaseActiveSlot(node, workItem.Id, Snacks.Services.Slots.ReleaseReason.DispatchThrew);
            UpdateNodeStatus(node.NodeId, node.ActiveJobs.Count > 0 ? NodeStatus.Busy : NodeStatus.Online);
        }
        finally
        {
            _activeUploads.TryRemove(uploadId, out _);
            // Don't remove/dispose the CTS here — the download phase still needs it.
            // It is cleaned up in HandleRemoteCompletionAsync or HandleNodeFailureAsync.
        }
    }

    /******************************************************************
     *  Remote Job Completion
     ******************************************************************/

    /// <summary> Applies an encoding progress update received from a worker node. </summary>
    public async Task HandleRemoteProgressAsync(string jobId, JobProgress progress)
    {
        if (!_remoteJobs.TryGetValue(jobId, out var workItem)) return;

        workItem.Progress       = progress.Progress;
        workItem.RemoteJobPhase = progress.Phase ?? "Encoding";
        // The worker stamps the encoder it actually chose once FFmpeg starts; a
        // report without one (pre-encode, or an older worker) must not clear a
        // value that is already known.
        if (!string.IsNullOrEmpty(progress.EncoderName))
            workItem.VideoEncoderName = progress.EncoderName;
        await _hubContext.Clients.All.SendAsync("WorkItemUpdated", workItem);

        if (!string.IsNullOrEmpty(progress.LogLine))
        {
            await _hubContext.Clients.All.SendAsync("TranscodingLog", jobId, progress.LogLine);

            // Persist remote logs to disk so they survive page refreshes and restarts
            try
            {
                var logPath = _transcodingService.BuildLogFilePath(jobId, workItem.FileName);
                Directory.CreateDirectory(Path.GetDirectoryName(logPath)!);
                await File.AppendAllTextAsync(logPath, progress.LogLine.EndsWith('\n')
                    ? progress.LogLine
                    : progress.LogLine + "\n");
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Could not persist a remote log line for cluster job {JobId}", jobId);
            }
        }
    }

    /// <summary>
    ///     Handles completion of a remote job: downloads the output, validates it,
    ///     and performs file placement. Separates download from validation so that
    ///     download failures trigger re-downloads, not re-encodes.
    /// </summary>
    public async Task HandleRemoteCompletionAsync(string jobId, string nodeBaseUrl, bool noSavings = false, bool videoCopy = false)
    {
        if (!_remoteJobs.TryGetValue(jobId, out var workItem))
        {
            // Job was cancelled/removed — release the slot on whichever node was holding it.
            var stuckNode = _nodes.Values.FirstOrDefault(n =>
                n.ActiveWorkItemId == jobId || n.ActiveJobs.Any(j => j.JobId == jobId));
            if (stuckNode != null)
            {
                ReleaseActiveSlot(stuckNode, jobId, Snacks.Services.Slots.ReleaseReason.Cancelled);
                if (stuckNode.Status == NodeStatus.Downloading && stuckNode.ActiveJobs.Count == 0)
                    stuckNode.Status = NodeStatus.Online;
            }
            return;
        }

        // Encoding produced no savings — skip download and mark as skipped. Wrapped in
        // try/finally so a DB / SignalR / ledger throw still tears down the in-memory
        // tracking; otherwise the workItem would orphan in _remoteJobs with
        // Status=Completed and the watchdog (which only sweeps active states) would
        // never recover it.
        if (noSavings)
        {
            // Worker reported noSavings=true for this job. Logged structurally so the ops log
            // shows every silent-skip event with `source=worker` — this is the channel that
            // hides the cluster mux-pass disappearance bug. After Phase 1 lands, this should
            // only fire for genuinely-no-savings remote encodes; any spike is a flag that the
            // worker placement bug regressed or another false-noSavings path opened up.
            Log.Information($"Cluster: No savings for {workItem.FileName} — skipping download");
            _log?.LogInformation(
                "RemoteEncodeNoSavings source={Source} jobId={JobId} fileName={FileName} sourceSize={SourceSize} videoCopy={VideoCopy} nodeBaseUrl={NodeBaseUrl}",
                "worker", jobId, workItem.FileName, workItem.Size, videoCopy, nodeBaseUrl);
            try
            {
                // WorkItem.NoSavings (terminal in WorkItem.IsTerminal) keeps the queue tile
                // honest. MediaFile.NoSavings is the sticky DB outcome that Re-evaluate's
                // Skipped sweep does not touch — preventing the encode → no-savings →
                // Skipped → flip-back-to-Unseen → re-encode loop the user has been hitting.
                workItem.Status         = WorkItemStatus.NoSavings;
                workItem.CompletedAt    = DateTime.UtcNow;
                workItem.Progress       = 100;
                workItem.ErrorMessage   = null;
                workItem.RemoteJobPhase = null;
                await _mediaFileRepo.ClearRemoteAssignmentAsync(Path.GetFullPath(workItem.Path), MediaFileStatus.NoSavings);
                // Ledger row even on no-savings so the dashboard's encode-time
                // and per-device utilization reflect the work the worker did.
                await RecordRemoteEncodeHistoryAsync(workItem, ResolveJobOptions(jobId), outputPath: null, noSavings: true);
                await _hubContext.Clients.All.SendAsync("WorkItemUpdated", workItem);
            }
            catch (Exception ex)
            {
                Log.Information($"Cluster: No-savings finalize threw for {jobId}: {ex.Message} — proceeding to cleanup anyway.");
            }
            finally
            {
                _remoteJobs.TryRemove(jobId, out _);
                _dispatchedOptions.TryRemove(jobId, out _);
                _sharedJobOutputPaths.TryRemove(jobId, out _);
                _activeUploads.TryRemove(jobId, out _);
                _downloadRetryCounts.TryRemove(jobId, out _);
                _downloadRetryCounts.TryRemove($"_idle_grace_{jobId}", out _);
                _downloadRetryCounts.TryRemove($"_validation_{jobId}", out _);
                if (_jobCts.TryRemove(jobId, out var skipCts)) skipCts.Dispose();

                if (workItem.AssignedNodeId != null && _nodes.TryGetValue(workItem.AssignedNodeId, out var skipNode))
                {
                    skipNode.CompletedJobs++;
                    ReleaseActiveSlot(skipNode, jobId, Snacks.Services.Slots.ReleaseReason.NoSavings);
                    if (skipNode.ActiveJobs.Count == 0 && skipNode.Status != NodeStatus.Paused)
                        skipNode.Status = NodeStatus.Online;
                }
                _ = DeleteWorkerResourceWithRetryAsync(nodeBaseUrl, jobId);
            }
            return;
        }

        if (!_activeDownloads.TryAdd(jobId, true)) return;

        try
        {
            // Top-level safety net: every fire-and-forget caller (Task.Run from the
            // controller, heartbeat re-fire, dispatch retry) would otherwise silently
            // swallow exceptions thrown anywhere in the pipeline below. Log them so
            // the failure is observable; the watchdog + worker self-heal recovers the
            // work item state on the next tick.
            try
            {
                if (!File.Exists(workItem.Path))
                {
                    Log.Information($"Cluster: Source file {workItem.Path} no longer exists — discarding remote result");
                    workItem.Status       = WorkItemStatus.Failed;
                    workItem.ErrorMessage = "Source file was removed during encoding";
                    workItem.CompletedAt  = DateTime.UtcNow;
                    // Release the slot before clearing _remoteJobs — heartbeat
                    // reconcile only walks _remoteJobs, so a leaked reservation
                    // here would silently mark the worker's device fully booked
                    // forever without anything actually running on it.
                    if (workItem.AssignedNodeId != null && _nodes.TryGetValue(workItem.AssignedNodeId, out var srcMissingNode))
                        ReleaseActiveSlot(srcMissingNode, jobId, Snacks.Services.Slots.ReleaseReason.ValidationFailed);
                    _remoteJobs.TryRemove(jobId, out _);
                    _dispatchedOptions.TryRemove(jobId, out _);
                    await _mediaFileRepo.ClearRemoteAssignmentAsync(Path.GetFullPath(workItem.Path), MediaFileStatus.Failed);
                    await _hubContext.Clients.All.SendAsync("WorkItemUpdated", workItem);
                    _ = DeleteWorkerResourceWithRetryAsync(nodeBaseUrl, jobId);
                    return;
                }

                // Phase 1: Download (skipped when the node already wrote the
                // output directly to a shared mount — the master and node both
                // agreed on the path at dispatch time, so we just verify the
                // file landed and proceed straight to validation).
                var sharedOutputPath = GetSharedOutputPathForJob(jobId);
                bool sharedMode      = sharedOutputPath != null;
                if (sharedMode)
                {
                    if (!File.Exists(sharedOutputPath!))
                    {
                        Log.Information($"Cluster: Shared-mode completion for {workItem.FileName} but output not yet at {sharedOutputPath} — node atomic-rename may still be settling, will retry");
                        await RetryDownloadAsync(jobId, nodeBaseUrl, workItem);
                        return;
                    }
                    Log.Information($"Cluster: Shared-mode completion — using node-written output at {sharedOutputPath}");
                    workItem.TransferProgress = 100;
                }
                else
                {
                    var downloadSucceeded = await DownloadOutputAsync(jobId, nodeBaseUrl, workItem);
                    if (!downloadSucceeded) return; // Will retry via pending completions
                }

                // Phase 2: Validate
                var options = ResolveJobOptions(jobId);
                string outputPath;
                if (sharedMode)
                {
                    outputPath = sharedOutputPath!;
                }
                else
                {
                    // Per-kind extension — see ExpectedOutputExtension. Music
                    // encodes produce a music container (e.g. .m4a); the
                    // historical .mkv-or-.mp4 assumption was a video-only hole.
                    var ext            = _routers.For(workItem.Kind).ExpectedOutputExtension(options);
                    var baseName       = Path.GetFileNameWithoutExtension(workItem.FileName);
                    var outputFileName = $"{baseName} [snacks]{ext}";
                    string outputDir;
                    if (!string.IsNullOrEmpty(options.EncodeDirectory))
                        outputDir = options.EncodeDirectory;
                    else if (!string.IsNullOrEmpty(options.OutputDirectory))
                        outputDir = options.OutputDirectory;
                    else
                        outputDir = _fileService.GetDirectory(workItem.Path);
                    outputPath = Path.Combine(outputDir, outputFileName);
                }

                var validation = await ValidateOutputAsync(jobId, workItem, outputPath);

                if (validation == OutputValidation.Success)
                {
                    await FinalizeCompletionAsync(jobId, workItem, outputPath, options, nodeBaseUrl, videoCopy);
                }
                else if (validation == OutputValidation.DownloadCorrupt)
                {
                    // Re-download, NOT re-encode
                    await RetryDownloadAsync(jobId, nodeBaseUrl, workItem);
                }
                else // validation == OutputValidation.EncodeCorrupt
                {
                    // Output is fundamentally broken — re-encode
                    await RequeueForEncodingAsync(jobId, workItem, nodeBaseUrl);
                }
            }
            catch (Exception ex)
            {
                Log.Information($"Cluster: HandleRemoteCompletionAsync unhandled exception for {jobId}: {ex}");
            }
        }
        finally
        {
            _activeDownloads.TryRemove(jobId, out _);

            // Only release the node if the job is fully done (removed from _remoteJobs).
            // If it's still tracked, a retry is pending and the slot stays reserved.
            if (!_remoteJobs.ContainsKey(jobId)
                && workItem.AssignedNodeId != null
                && _nodes.TryGetValue(workItem.AssignedNodeId, out var dlNode)
                && (dlNode.ActiveWorkItemId == jobId || dlNode.ActiveJobs.Any(j => j.JobId == jobId)))
            {
                ReleaseActiveSlot(dlNode, jobId, Snacks.Services.Slots.ReleaseReason.Completed);
                if (dlNode.ActiveJobs.Count == 0 && dlNode.Status != NodeStatus.Paused)
                    dlNode.Status = NodeStatus.Online;
            }
        }
    }

    /// <summary>
    ///     Returns the options the job was dispatched under, or the master's current
    ///     <c>GetLastOptions()</c> as a fallback when the snapshot is missing (e.g. crash
    ///     recovery rebuilt <c>_remoteJobs</c> without a corresponding dispatch). The
    ///     fallback preserves the old behavior; the snapshot fixes it for live jobs.
    /// </summary>
    private EncoderOptions ResolveJobOptions(string jobId) =>
        _dispatchedOptions.TryGetValue(jobId, out var snap)
            ? snap
            : (_transcodingService.GetLastOptions() ?? new EncoderOptions());

    /// <summary>
    ///     Tells a worker to drop its cached output / job state for <paramref name="jobId"/>.
    ///     Retries transient failures with bounded backoff before giving up — the prior
    ///     fire-and-forget shape would silently leave workers holding orphan jobs whenever
    ///     a network blip ate the single DELETE attempt. Idempotent: the worker's own
    ///     duplicate-job detection makes repeats safe.
    /// </summary>
    /// <param name="nodeBaseUrl">Base URL of the worker.</param>
    /// <param name="jobId">Job ID whose worker-side file/state should be dropped.</param>
    /// <param name="resource">Either <c>"files"</c> or <c>"jobs"</c> — both endpoints accept DELETE.</param>
    private async Task<bool> DeleteWorkerResourceWithRetryAsync(string nodeBaseUrl, string jobId, string resource = "files")
    {
        // 5s, 15s, 45s — total ~65s before giving up. Most transient TCP / DNS / 502
        // hiccups clear inside the first hop; the second is for a heartbeat-window
        // outage; the third is to survive a brief worker restart.
        var delays = _cleanupRetryDelays ?? DefaultCleanupRetryDelays;
        var url = $"{nodeBaseUrl}/api/cluster/{resource}/{jobId}";
        // The cleanup belongs to the dispatch it was issued for: once the job is dispatched again (same id), a retry would
        // cancel or delete the new run instead — it stops there.
        var dispatch = DispatchAttempt(jobId);

        for (int attempt = 0; attempt < delays.Length + 1; attempt++)
        {
            if (DispatchAttempt(jobId) != dispatch)
            {
                Log.Information($"Cluster: Cleanup DELETE for {jobId} on {nodeBaseUrl} dropped — the job was dispatched again since.");
                return false;
            }
            try
            {
                var response = await _discovery.CreateAuthenticatedClient().DeleteAsync(url);
                // 404 means the worker already dropped it — consider that success.
                if (response.IsSuccessStatusCode || response.StatusCode == System.Net.HttpStatusCode.NotFound)
                    return true;
                Log.Information($"Cluster: Cleanup DELETE for {jobId} on {nodeBaseUrl} returned {(int)response.StatusCode}; retrying.");
            }
            catch (Exception ex)
            {
                Log.Warning($"Cluster: Cleanup DELETE attempt {attempt + 1} failed for {jobId} on {nodeBaseUrl}: {ex.Message}");
            }

            if (attempt < delays.Length)
                await Task.Delay(delays[attempt]);
        }

        Log.Information($"Cluster: Cleanup DELETE giving up for {jobId} on {nodeBaseUrl} — worker will be auto-reset on next dispatch.");
        return false;
    }

    private static readonly TimeSpan[] DefaultCleanupRetryDelays = [TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(45)];

    /// <summary> Cleanup DELETE retry delays (tests); null = 5 s, 15 s, 45 s. </summary>
    private TimeSpan[]? _cleanupRetryDelays = null;

    /// <summary> Dispatch attempts per job id (a re-dispatch under the same id is a new attempt). </summary>
    private readonly ConcurrentDictionary<string, long> _dispatchAttempts = new(StringComparer.Ordinal);

    /// <summary> The current dispatch attempt of <paramref name="jobId"/> (0 before its first). </summary>
    private long DispatchAttempt(string jobId) => _dispatchAttempts?.GetValueOrDefault(jobId) ?? 0;

    /// <summary> Starts a new dispatch attempt of <paramref name="jobId"/>: cleanup issued for earlier ones stops retrying. </summary>
    private void BeginDispatchAttempt(string jobId)
    {
        if (_dispatchAttempts.Count >= 100_000) _dispatchAttempts.Clear();      // bounded; a cleared entry only re-allows a stale retry
        _dispatchAttempts.AddOrUpdate(jobId, 1, (_, n) => n + 1);
    }

    /// <summary>
    ///     Appends a row to the encode-history ledger for a remote-completed
    ///     job. Best-effort — never throws back to the completion pipeline.
    ///     <paramref name="outputPath"/> is null on no-savings (worker discarded
    ///     the output), in which case the encoded size is recorded as 0.
    /// </summary>
    private async Task RecordRemoteEncodeHistoryAsync(WorkItem workItem, EncoderOptions options, string? outputPath, bool noSavings)
    {
        try
        {
            long encodedSize = 0;
            if (!noSavings && !string.IsNullOrEmpty(outputPath) && File.Exists(outputPath))
            {
                try { encodedSize = new FileInfo(outputPath).Length; } catch { }
            }
            // Placement has usually moved the output by now; HandleRemoteCompletion kept its size.
            if (!noSavings && encodedSize == 0 && workItem.OutputSize is > 0)
                encodedSize = workItem.OutputSize.Value;

            var encodeStart = workItem.StartedAt ?? workItem.CreatedAt;
            var srcCodec    = workItem.Probe?.Streams?.FirstOrDefault(s => s.CodecType == "video")?.CodecName ?? "";

            var record = new EncodeHistory
            {
                JobId               = workItem.Id,
                FilePath            = workItem.Path,
                FileName            = workItem.FileName,
                OriginalSizeBytes   = workItem.Size,
                EncodedSizeBytes    = noSavings ? 0 : encodedSize,
                BytesSaved          = noSavings ? 0 : Math.Max(0, workItem.Size - encodedSize),
                OriginalCodec       = srcCodec,
                EncodedCodec        = options.Codec,
                OriginalBitrateKbps = workItem.Bitrate,
                EncodedBitrateKbps  = workItem.Length > 0 && encodedSize > 0
                    ? (long)(encodedSize * 8.0 / 1024.0 / workItem.Length)
                    : 0,
                DurationSeconds     = workItem.Length,
                EncodeSeconds       = (DateTime.UtcNow - encodeStart).TotalSeconds,
                // Stats group by vendor (a card id would split one GPU's history).
                DeviceId            = string.IsNullOrEmpty(workItem.DispatchedDeviceId) ? "unknown" : Hardware.HardwareCards.VendorOf(workItem.DispatchedDeviceId),
                NodeId              = workItem.AssignedNodeId ?? "unknown",
                NodeHostname        = workItem.AssignedNodeName ?? "",
                WasRemote           = true,
                Is4K                = workItem.Is4K,
                StartedAt           = encodeStart,
                CompletedAt         = DateTime.UtcNow,
                Outcome             = noSavings ? "NoSavings" : "Completed",
                AdvancedProfileId   = workItem.VideoPlan?.ProfileId,
                AdvancedProfileName = workItem.VideoPlan?.ProfileName,
                AdvancedRuleName    = workItem.VideoPlan?.RuleName,
            };
            await _encodeHistoryRepo.RecordAsync(record);
            Log.Information(
                "EncodeHistoryVideoPolicy jobId={JobId} rule={Rule} profile={Profile} encoder={Encoder} retention={Retention}",
                workItem.Id, workItem.VideoPlan?.RuleName, workItem.VideoPlan?.ProfileName,
                workItem.VideoEncoderName, workItem.VideoPlan?.OutputRetention.ToString() ?? "SmallerOnly");
            await _hubContext.Clients.All.SendAsync("EncodeHistoryAdded", record);
        }
        catch (Exception ex)
        {
            Log.Warning($"EncodeHistory: remote record failed for {workItem.Id}: {ex.Message}");
        }
    }

    /// <summary>Result of output validation.</summary>
    private enum OutputValidation { Success, DownloadCorrupt, EncodeCorrupt }

    /// <summary>Downloads the encoded output from the worker node. Returns true on success.</summary>
    private async Task<bool> DownloadOutputAsync(string jobId, string nodeBaseUrl, WorkItem workItem)
    {
        try
        {
            // WAL: Encoding → Downloading (only on first attempt, not retries)
            if (workItem.RemoteJobPhase != "Downloading")
            {
                var dlScope = await _stateTransitions.BeginAsync(jobId, workItem.RemoteJobPhase ?? "Encoding", "Downloading");

                workItem.Status           = WorkItemStatus.Downloading;
                workItem.RemoteJobPhase   = "Downloading";
                workItem.TransferProgress = 0;
                workItem.ErrorMessage     = null;

                // Update node status to Downloading (direct completion path bypasses heartbeat)
                if (workItem.AssignedNodeId != null && _nodes.TryGetValue(workItem.AssignedNodeId, out var dlStatusNode))
                    UpdateNodeStatus(dlStatusNode.NodeId, NodeStatus.Downloading, workItem.Id, workItem.FileName);

                await _hubContext.Clients.All.SendAsync("WorkItemUpdated", workItem);
                await _mediaFileRepo.UpdateRemoteJobPhaseAsync(Path.GetFullPath(workItem.Path), "Downloading");

                await dlScope.CompleteAsync();
            }
            else
            {
                // Retry path — DownloadFileFromNodeAsync resumes from the partial file on
                // disk, so leave TransferProgress at its current value. Only clear the
                // error so the UI shows the retry as recovered.
                workItem.ErrorMessage = null;
                await _hubContext.Clients.All.SendAsync("WorkItemUpdated", workItem);
            }

            var options  = ResolveJobOptions(jobId);
            // Per-kind extension — music encodes produce a music container
            // (e.g. .m4a). The previous video-only fallback wrote .m4a bytes
            // into a .mkv path on download, leaving "track [snacks].mkv"
            // sitting next to the source.
            var ext      = _routers.For(workItem.Kind).ExpectedOutputExtension(options);
            var baseName = Path.GetFileNameWithoutExtension(workItem.FileName);
            var outputFileName = $"{baseName} [snacks]{ext}";

            string outputDir;
            if (!string.IsNullOrEmpty(options.EncodeDirectory))
                outputDir = options.EncodeDirectory;
            else if (!string.IsNullOrEmpty(options.OutputDirectory))
                outputDir = options.OutputDirectory;
            else
                outputDir = _fileService.GetDirectory(workItem.Path);

            Directory.CreateDirectory(outputDir);
            var outputPath = Path.Combine(outputDir, outputFileName);

            _jobCts.TryGetValue(jobId, out var dlCts);
            var dlClient = _discovery.CreateAuthenticatedClient();
            // Symmetric gate for the download side. Per-node concurrency cap
            // means we don't fan out N parallel pulls from the same worker.
            var dlToken = dlCts?.Token ?? CancellationToken.None;
            IAsyncDisposable? dlThrottleHandle = (_transferThrottle != null && workItem.AssignedNodeId != null)
                ? await _transferThrottle.AcquireDownloadAsync(workItem.AssignedNodeId, dlToken)
                : null;
            try
            {
                await _fileTransfer.DownloadFileFromNodeAsync(
                    dlClient, nodeBaseUrl, jobId, outputPath, workItem, dlToken);
            }
            finally
            {
                if (dlThrottleHandle != null) await dlThrottleHandle.DisposeAsync();
            }

            // Pull subtitle sidecars (.srt/.ass/.vtt) so they ride along with the main output
            // when HandleOutputPlacement → MoveSidecarsAlongsideAsync moves/renames it. Best
            // effort: a sidecar fetch failure is logged but does not fail the job — the encode
            // itself succeeded, and the worker copy will be deleted on cleanup either way.
            try
            {
                var sidecarDir = Path.GetDirectoryName(outputPath);
                if (!string.IsNullOrEmpty(sidecarDir))
                    await DownloadSidecarsFromNodeAsync(jobId, nodeBaseUrl, sidecarDir, dlClient, dlToken);
            }
            catch (Exception ex)
            {
                Log.Warning($"Cluster: Sidecar fetch failed for {workItem.FileName} (non-fatal): {ex.Message}");
            }

            return true;
        }
        catch (Exception ex)
        {
            Log.Warning($"Cluster: Download failed for {workItem.FileName}: {ex.Message}");
            _log?.LogWarning(
                ex,
                "DownloadAttemptFailed jobId={JobId} fileName={FileName} nodeBaseUrl={NodeBaseUrl}",
                jobId, workItem.FileName, nodeBaseUrl);

            var retryCount = _downloadRetryCounts.AddOrUpdate(jobId, 1, (_, c) => c + 1);
            const int MaxDownloadRetries = 10;

            if (retryCount >= MaxDownloadRetries)
            {
                Log.Warning($"Cluster: Download failed after {MaxDownloadRetries} attempts — re-queuing for fresh encode");
                // Loud event because this is the channel where a worker→master reverse-network
                // misconfiguration silently re-encodes the same file forever. The user has no
                // visible signal otherwise; the log is the only place this surfaces.
                _log?.LogError(
                    "DownloadRetriesExhausted jobId={JobId} fileName={FileName} nodeBaseUrl={NodeBaseUrl} attempts={Attempts}",
                    jobId, workItem.FileName, nodeBaseUrl, MaxDownloadRetries);
                // Release the node before clearing the assignment
                if (workItem.AssignedNodeId != null && _nodes.TryGetValue(workItem.AssignedNodeId, out var maxRetryNode))
                {
                    ReleaseActiveSlot(maxRetryNode, jobId, Snacks.Services.Slots.ReleaseReason.DownloadRetriesExhausted);
                    if (maxRetryNode.ActiveJobs.Count == 0 && maxRetryNode.Status != NodeStatus.Paused)
                        maxRetryNode.Status = NodeStatus.Online;
                }
                _remoteJobs.TryRemove(jobId, out _);
                _dispatchedOptions.TryRemove(jobId, out _);
                _downloadRetryCounts.TryRemove(jobId, out _);
                if (_jobCts.TryRemove(jobId, out var maxRetryCts))
                    maxRetryCts.Dispose();
                await _mediaFileRepo.ClearRemoteAssignmentAsync(Path.GetFullPath(workItem.Path), MediaFileStatus.Queued);
                workItem.AssignedNodeId   = null;
                workItem.AssignedNodeName = null;
                workItem.RemoteJobPhase   = null;
                workItem.ErrorMessage     = null;
                _transcodingService.RequeueWorkItem(workItem);
            }
            else
            {
                workItem.RemoteJobPhase = "Downloading";
                workItem.ErrorMessage   = $"Download retry {retryCount}/{MaxDownloadRetries} — {ex.Message}";
                await _hubContext.Clients.All.SendAsync("WorkItemUpdated", workItem);
                await _mediaFileRepo.UpdateRemoteJobPhaseAsync(Path.GetFullPath(workItem.Path), "Downloading");

                _ = Task.Run(async () =>
                {
                    await Task.Delay(TimeSpan.FromSeconds(60));
                    if (_jobCts.TryGetValue(jobId, out var retryCts) && retryCts.IsCancellationRequested) return;
                    if (_remoteJobs.TryGetValue(jobId, out var retryItem) && retryItem.RemoteJobPhase == "Downloading")
                    {
                        Log.Information($"Cluster: Retrying download for {retryItem.FileName} (attempt {retryCount + 1})...");
                        retryItem.ErrorMessage = null;
                        await HandleRemoteCompletionAsync(jobId, nodeBaseUrl);
                    }
                });
            }
            return false;
        }
    }

    /// <summary>
    ///     Pulls subtitle sidecar files (.srt/.ass/.vtt) the worker wrote alongside the encoded
    ///     output and writes them next to <paramref name="destDir"/> using the worker's basenames
    ///     unchanged. Since those basenames are derived from the same <c>[snacks]</c> output name
    ///     that the master just downloaded, <see cref="TranscodingService.HandleOutputPlacement"/>
    ///     → <c>MoveSidecarsAlongsideAsync</c> will pick them up automatically when it moves or
    ///     renames the main output. Non-fatal: any per-file failure is logged and skipped.
    /// </summary>
    private async Task DownloadSidecarsFromNodeAsync(
        string jobId, string nodeBaseUrl, string destDir, HttpClient client, CancellationToken ct)
    {
        var listUrl = $"{nodeBaseUrl.TrimEnd('/')}/api/cluster/files/{jobId}/sidecars";
        using var listResp = await client.GetAsync(listUrl, ct);
        if (!listResp.IsSuccessStatusCode) return;

        using var doc = JsonDocument.Parse(await listResp.Content.ReadAsStringAsync(ct));
        if (!doc.RootElement.TryGetProperty("sidecars", out var arr) || arr.ValueKind != JsonValueKind.Array)
            return;

        string[] exts = { ".srt", ".ass", ".vtt" };
        foreach (var elem in arr.EnumerateArray())
        {
            var name = elem.GetString();
            if (string.IsNullOrEmpty(name)) continue;

            // Defense in depth: the worker is trusted but a bug there shouldn't let it
            // write outside destDir on the master, and only known sidecar extensions are
            // accepted to keep this endpoint from being a generic file pull.
            if (name.Contains("..") || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                continue;
            if (!exts.Contains(Path.GetExtension(name), StringComparer.OrdinalIgnoreCase))
                continue;

            try
            {
                var dlUrl = $"{nodeBaseUrl.TrimEnd('/')}/api/cluster/files/{jobId}/sidecars/{Uri.EscapeDataString(name)}";
                using var dlResp = await client.GetAsync(dlUrl, HttpCompletionOption.ResponseHeadersRead, ct);
                if (!dlResp.IsSuccessStatusCode) continue;

                var dst = Path.Combine(destDir, name);
                await using var fs = File.Create(dst);
                await dlResp.Content.CopyToAsync(fs, ct);
            }
            catch (Exception ex)
            {
                Log.Warning($"Cluster: Sidecar download failed for {name} (job {jobId}): {ex.Message}");
            }
        }
    }

    /// <summary>
    ///     Sanity-checks the downloaded output: file present, non-empty, parses as a
    ///     media container with a video stream and a non-zero duration. The worker is
    ///     responsible for validating encoding correctness; the master only confirms
    ///     the upload landed intact.
    /// </summary>
    private async Task<OutputValidation> ValidateOutputAsync(string jobId, WorkItem workItem, string outputPath)
    {
        if (!File.Exists(outputPath) || new FileInfo(outputPath).Length == 0)
            return OutputValidation.DownloadCorrupt;

        var outputProbe = await _ffprobeService.ProbeAsync(outputPath);
        // Required-stream check is per-kind: video jobs must have a video
        // stream (catches "audio-only file made it through" corruption);
        // music jobs only need audio (cover art is optional, so a
        // require-video gate would false-positive on every music encode
        // without embedded artwork).
        bool isMusic     = workItem.Kind == MediaKind.Music;
        bool hasRequired = isMusic
            ? outputProbe.Streams.Any(s => s.CodecType == "audio")
            : outputProbe.Streams.Any(s => s.CodecType == "video");
        bool hasDuration = _ffprobeService.GetVideoDuration(outputProbe) > 0;

        if (!hasRequired || !hasDuration)
        {
            var failCount = _downloadRetryCounts.AddOrUpdate($"_validation_{jobId}", 1, (_, c) => c + 1);
            try { File.Delete(outputPath); } catch { }

            if (failCount >= 3)
            {
                Log.Warning($"Cluster: Sanity probe failed {failCount} times for {workItem.FileName} — uploaded file is broken");
                return OutputValidation.EncodeCorrupt;
            }

            var missing = !hasRequired ? (isMusic ? "audio" : "video") : "duration";
            Log.Warning($"Cluster: Sanity probe failed ({failCount}) for {workItem.FileName} — file missing {missing}, retrying download");
            return OutputValidation.DownloadCorrupt;
        }

        return OutputValidation.Success;
    }

    /// <summary>Finalizes a successfully validated output.</summary>
    private async Task FinalizeCompletionAsync(string jobId, WorkItem workItem, string outputPath, EncoderOptions options, string nodeBaseUrl, bool videoCopy)
    {
        // Remove from in-flight tracking BEFORE any side effect that mutates
        // shared state observable to other completion paths. HandleRemoteCompletion
        // below deletes the source file; if jobId stayed in _remoteJobs through
        // that step, a heartbeat-driven re-fire of HandleRemoteCompletionAsync
        // (or a delayed RetryDownloadAsync, or a worker's persisted-completion
        // re-POST) could enter the source-existence check against a path the
        // master itself just deleted, marking the work item failed even though
        // encoding succeeded.
        _remoteJobs.TryRemove(jobId, out _);
        _dispatchedOptions.TryRemove(jobId, out _);
        _sharedJobOutputPaths.TryRemove(jobId, out _);
        _activeUploads.TryRemove(jobId, out _);
        _downloadRetryCounts.TryRemove(jobId, out _);
        _downloadRetryCounts.TryRemove($"_idle_grace_{jobId}", out _);
        _downloadRetryCounts.TryRemove($"_validation_{jobId}", out _);

        // Wrap the WAL transition + completion side effects so any throw still runs the
        // worker-side DELETE and slot release. Without this guard, a WAL exception (e.g.
        // a duplicate "Downloading→Completed" transition from a heartbeat re-fire) would
        // leave the worker holding the orphan job forever and the slot reserved.
        bool finalized = false;
        try
        {
            // WAL: Downloading → Completed
            var completeScope = await _stateTransitions.BeginAsync(jobId, "Downloading", "Completed");

            await _transcodingService.HandleRemoteCompletion(workItem, outputPath, options, videoCopy);

            // Record encode-history only once placement succeeded: an output the output check
            // refused (or a failed placement) throws above and is no successful encode. Placement
            // moved the output, so its size comes from workItem.OutputSize; an output the master
            // dropped as no-savings is recorded as such.
            await RecordRemoteEncodeHistoryAsync(workItem, options, outputPath,
                noSavings: workItem.Status == WorkItemStatus.NoSavings);
            await _mediaFileRepo.ClearRemoteAssignmentAsync(Path.GetFullPath(workItem.Path), MediaFileStatus.Completed);

            await completeScope.CompleteAsync();
            _activeTransitions.TryRemove(jobId, out _);
            finalized = true;
        }
        catch (Exception ex)
        {
            Log.Information($"Cluster: FinalizeCompletionAsync threw for {jobId}: {ex.Message} — running cleanup anyway so the worker is released.");

            // Mark the workItem Failed so it doesn't sit forever as Downloading-with-
            // AssignedNodeId — that shape escapes every watchdog case (a) needs a ghost
            // node, (b) needs no AssignedNodeId, (c) needs _remoteJobs membership.
            // Without this, a throw between TryRemove and HandleRemoteCompletion's
            // Status=Completed update would orphan the work item permanently.
            try
            {
                workItem.Status = WorkItemStatus.Failed;
                workItem.ErrorMessage = $"Finalize failed: {ex.Message}";
                workItem.CompletedAt = DateTime.UtcNow;
                workItem.AssignedNodeId = null;
                workItem.AssignedNodeName = null;
                workItem.RemoteJobPhase = null;
                await _mediaFileRepo.ClearRemoteAssignmentAsync(Path.GetFullPath(workItem.Path), MediaFileStatus.Failed);
                await _transcodingService.MarkWorkItemFailed(workItem.Id, workItem.ErrorMessage);
            }
            catch (Exception markEx)
            {
                Log.Warning($"Cluster: Failed to mark {jobId} Failed after finalize throw: {markEx.Message}");
            }
        }
        finally
        {
            // Always tell the worker to drop its copy + free the master-side slot, even if
            // the WAL transition or output placement threw above. The worker's idempotent
            // DELETE handler is safe to hit repeatedly.
            _ = DeleteWorkerResourceWithRetryAsync(nodeBaseUrl, jobId);

            if (workItem.AssignedNodeId != null && _nodes.TryGetValue(workItem.AssignedNodeId, out var node))
            {
                if (finalized) node.CompletedJobs++;
                ReleaseActiveSlot(node, jobId, finalized
                    ? Snacks.Services.Slots.ReleaseReason.Completed
                    : Snacks.Services.Slots.ReleaseReason.NodeFailed);
                // Other slots may still be encoding — keep status Busy in that case.
                node.Status = node.IsPaused      ? NodeStatus.Paused
                            : node.ActiveJobs.Count > 0 ? NodeStatus.Busy
                            : NodeStatus.Online;
                node.ActiveFileName = node.ActiveJobs.FirstOrDefault()?.FileName;
                node.ActiveProgress = node.ActiveJobs.FirstOrDefault()?.Progress ?? 0;
                _ = _hubContext.Clients.All.SendAsync("WorkerUpdated", node);
            }

            if (_jobCts.TryRemove(jobId, out var completedCts))
                completedCts.Dispose();
        }

        if (finalized)
            Log.Information($"Cluster: Remote job {workItem.FileName} completed successfully");
    }

    /// <summary>Schedules a re-download of a corrupt output file without deleting the node's copy.</summary>
    private async Task RetryDownloadAsync(string jobId, string nodeBaseUrl, WorkItem workItem)
    {
        workItem.RemoteJobPhase = "Downloading";
        workItem.ErrorMessage   = "Output corrupt — re-downloading";
        await _hubContext.Clients.All.SendAsync("WorkItemUpdated", workItem);

        // Schedule retry after the caller's finally block releases _activeDownloads.
        // Do NOT delete the node's output — we need it for the re-download.
        _ = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(5));
            await HandleRemoteCompletionAsync(jobId, nodeBaseUrl);
        });
    }

    /// <summary>Re-queues a job for fresh encoding due to corrupt output.</summary>
    private async Task RequeueForEncodingAsync(string jobId, WorkItem workItem, string nodeBaseUrl)
    {
        await CompleteActiveTransitionAsync(jobId);
        _ = DeleteWorkerResourceWithRetryAsync(nodeBaseUrl, jobId);
        var prevNodeId = workItem.AssignedNodeId;

        // Release the slot before clearing the assignment. ValidationFailed
        // captures both "output corrupt" and "encoder produced unusable file"
        // — the worker's encode succeeded but the master rejected the result.
        if (prevNodeId != null && _nodes.TryGetValue(prevNodeId, out var requeueNode))
            ReleaseActiveSlot(requeueNode, jobId, Snacks.Services.Slots.ReleaseReason.ValidationFailed);

        _remoteJobs.TryRemove(jobId, out _);
        // Don't clear _dispatchedOptions — RequeueWorkItem puts the item back on the queue
        // with the same id, and the next dispatch overwrites the entry with fresh options.
        // (Re-encoding under stale options would mis-match the next dispatch's choice.)
        _downloadRetryCounts.TryRemove(jobId, out _);
        _downloadRetryCounts.TryRemove($"_validation_{jobId}", out _);
        if (_jobCts.TryRemove(jobId, out var cts))
            cts.Dispose();
        await _mediaFileRepo.ClearRemoteAssignmentAsync(Path.GetFullPath(workItem.Path), MediaFileStatus.Queued);
        workItem.AssignedNodeId   = null;
        workItem.AssignedNodeName = null;
        workItem.RemoteJobPhase   = null;
        workItem.ErrorMessage     = null;
        _transcodingService.RequeueWorkItem(workItem);
        if (prevNodeId != null) UpdateNodeStatus(prevNodeId, NodeStatus.Online);
    }

    /// <summary>
    ///     Handles a failure report from a worker node. Checks for completed output
    ///     before re-queuing or marking as permanently failed.
    /// </summary>
    public async Task HandleRemoteFailureAsync(string jobId, string? errorMessage)
    {
        // A job stopped for a stream: its node reports the cancelled encode as failed. That is the confirmation the
        // master waits for before requeueing it, never a failure.
        if (_preemptingRemote.TryGetValue(jobId, out var stopped))
        {
            stopped.TrySetResult();
            return;
        }
        if (!_remoteJobs.TryGetValue(jobId, out var workItem)) return;

        Log.Warning($"Cluster: Remote job {workItem.FileName} failed: {errorMessage}");

        if (workItem.AssignedNodeId != null && _nodes.TryGetValue(workItem.AssignedNodeId, out var node))
        {
            try
            {
                var baseUrl = NodeBaseUrl(node);
                var checkResponse = await _discovery.CreateAuthenticatedClient()
                    .GetAsync($"{baseUrl}/api/cluster/files/{jobId}/output");
                if (checkResponse.IsSuccessStatusCode)
                {
                    Log.Information($"Cluster: Node still has output for {workItem.FileName} — attempting download");
                    await HandleRemoteCompletionAsync(jobId, baseUrl);
                    return;
                }
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Could not probe recoverable output for cluster job {JobId}", jobId);
            }

            node.FailedJobs++;
            UpdateNodeStatus(node.NodeId, NodeStatus.Online);
        }

        await HandleNodeFailureAsync(jobId);
    }

    /// <summary>
    ///     Cancels a remote job on a worker node — called when the user cancels a work item.
    /// </summary>
    public Task CancelRemoteJobOnNodeAsync(string jobId, string nodeId) => CancelRemoteJobCoreAsync(jobId, nodeId, null);

    /// <summary>
    ///     <see cref="CancelRemoteJobOnNodeAsync"/>, handing the node cleanup requests (DELETE job and files) to
    ///     <paramref name="cleanup"/> so a caller that runs the job again can wait for them first.
    /// </summary>
    private async Task CancelRemoteJobCoreAsync(string jobId, string nodeId, List<Task<bool>>? cleanup)
    {
        // Release the slot ledger reservation BEFORE _remoteJobs.TryRemove —
        // heartbeat reconcile only walks _remoteJobs, so a leaked reservation
        // here silently keeps the worker's device fully booked. Done up front
        // so the resolution window doesn't depend on which removal landed first.
        if (_nodes.TryGetValue(nodeId, out var cancelNode))
            ReleaseActiveSlot(cancelNode, jobId, Snacks.Services.Slots.ReleaseReason.Cancelled);

        _remoteJobs.TryRemove(jobId, out _);
        await CompleteActiveTransitionAsync(jobId);

        if (_jobCts.TryRemove(jobId, out var jobCts))
        {
            jobCts.Cancel();
            jobCts.Dispose();
        }

        // Symmetric cleanup — match HandleNodeFailureAsync
        _activeUploads.TryRemove(jobId, out _);
        _activeDownloads.TryRemove(jobId, out _);
        _dispatchedOptions.TryRemove(jobId, out _);
        _sharedJobOutputPaths.TryRemove(jobId, out _);
        _downloadRetryCounts.TryRemove(jobId, out _);
        _downloadRetryCounts.TryRemove($"_idle_grace_{jobId}", out _);
        _downloadRetryCounts.TryRemove($"_validation_{jobId}", out _);

        if (_nodes.TryGetValue(nodeId, out var node))
        {
            var baseUrl = NodeBaseUrl(node);
            var jobs  = DeleteWorkerResourceWithRetryAsync(baseUrl, jobId, "jobs");
            var files = DeleteWorkerResourceWithRetryAsync(baseUrl, jobId, "files");
            cleanup?.AddRange([jobs, files]);
            Log.Information($"Cluster: Sent cancel for job {jobId} to {node.Hostname}");

            UpdateNodeStatus(nodeId, NodeStatus.Online);
        }
    }

    /// <summary>
    ///     Remote jobs being stopped for a stream (each once), completed when their node reports the cancelled encode
    ///     (<see cref="HandleRemoteFailureAsync"/> takes that report as the confirmation, never as a failure).
    /// </summary>
    private readonly ConcurrentDictionary<string, TaskCompletionSource> _preemptingRemote = new(StringComparer.Ordinal);

    /// <summary> How long the master waits for a stopped remote job's node to confirm before requeueing it anyway. </summary>
    internal static TimeSpan PreemptedRemoteConfirmWait { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>
    ///     Whether the remote job of <paramref name="row"/> may be stopped for a stream, and its progress: a video encode the
    ///     node is encoding now — not its source upload, its output download or placement, not a mux-only pass, not already
    ///     stopping. In-memory only (called under the playback scheduler's lock).
    /// </summary>
    /// <param name="row"> Its batch reservation. </param>
    /// <param name="progress"> Its encode progress (0–100). </param>
    internal bool DescribePreemptableRemoteJob(Snacks.Services.Slots.SlotReservation row, out int progress)
    {
        progress = row.Progress;
        if (row.Phase != Snacks.Services.Slots.SlotPhase.Encoding || _preemptingRemote.ContainsKey(row.JobId)) return false;
        if (!_remoteJobs.TryGetValue(row.JobId, out var item) || item.Kind != MediaKind.Video || TranscodingService.IsVideoCopyPass(item)) return false;
        if (_activeUploads.ContainsKey(row.JobId) || _activeDownloads.ContainsKey(row.JobId)) return false;
        if (item.RemoteJobPhase is { } phase && !string.Equals(phase, "Encoding", StringComparison.OrdinalIgnoreCase)) return false;
        progress = Math.Max(row.Progress, item.Progress);
        return true;
    }

    /// <summary>
    ///     Stops a remote job for a stream: the existing cancel path (its slot released, the node told to cancel); once the node
    ///     reports the cancelled encode (or after <see cref="PreemptedRemoteConfirmWait"/>) the master requeues it as pending —
    ///     no failure, no retry count, and no late report of the old run counted against the job once it runs again under the
    ///     same id. Returns at once.
    /// </summary>
    /// <param name="jobId"> The job id. </param>
    /// <param name="nodeId"> Its node. </param>
    internal bool PreemptRemoteJob(string jobId, string nodeId)
    {
        var confirmed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_remoteJobs.TryGetValue(jobId, out var item) || !_preemptingRemote.TryAdd(jobId, confirmed)) return false;
        _ = Task.Run(async () =>
        {
            try
            {
                var cleanup = new List<Task<bool>>();
                await CancelRemoteJobCoreAsync(jobId, nodeId, cleanup);
                // Requeued once the node confirmed and its cleanup requests were answered, so none of them reaches the
                // job's next run (a DELETE retried later is dropped by its dispatch attempt; see DeleteWorkerResourceWithRetryAsync).
                await Task.WhenAny(Task.WhenAll(confirmed.Task, Task.WhenAll(cleanup)), Task.Delay(PreemptedRemoteConfirmWait));
                await _transcodingService.RequeuePreemptedRemoteAsync(item);
            }
            catch (Exception ex)
            {
                Log.Warning($"Streams first: stopping {item.FileName} on its node failed: {ex.Message}");
            }
            finally
            {
                _preemptingRemote.TryRemove(jobId, out _);
            }
        });
        return true;
    }

    /// <summary>
    ///     Handles node failure: cancels active transfers, increments failure count,
    ///     and re-queues or marks as permanently failed.
    /// </summary>
    private async Task HandleNodeFailureAsync(string jobId)
    {
        // Don't interfere with an active download that is genuinely making progress —
        // let it complete or fail on its own. But if the download has been wedged with
        // no LastUpdatedAt advancement (no chunks received) past the freshness window,
        // force-clear the leaked _activeDownloads entry so we can recover. The previous
        // unconditional early-exit deadlocked the watchdog: a hung HttpClient.SendAsync
        // never throws, the finally that clears _activeDownloads never runs, and every
        // subsequent watchdog call returned right here.
        if (_activeDownloads.ContainsKey(jobId))
        {
            var freshnessWindow = TimeSpan.FromMinutes(2);
            DateTime? lastTouch = _remoteJobs.TryGetValue(jobId, out var probe) ? probe.LastUpdatedAt : (DateTime?)null;
            if (lastTouch.HasValue && DateTime.UtcNow - lastTouch.Value < freshnessWindow)
            {
                Log.Information($"Cluster: Skipping failure handling for {jobId} — download in progress (last activity {(DateTime.UtcNow - lastTouch.Value).TotalSeconds:0}s ago)");
                return;
            }
            Log.Information($"Cluster: Forcing _activeDownloads cleanup for {jobId} — wedged download (last activity {(lastTouch.HasValue ? (DateTime.UtcNow - lastTouch.Value).TotalMinutes.ToString("0") : "unknown")}min ago)");
            _activeDownloads.TryRemove(jobId, out _);
        }

        if (!_remoteJobs.TryRemove(jobId, out var workItem)) return;

        // Free the slot on whichever node was holding this job so the
        // dispatcher can pick the slot up on the next tick.
        if (workItem.AssignedNodeId != null && _nodes.TryGetValue(workItem.AssignedNodeId, out var failNode))
        {
            ReleaseActiveSlot(failNode, jobId, Snacks.Services.Slots.ReleaseReason.NodeFailed);
            failNode.Status = failNode.IsPaused           ? NodeStatus.Paused
                            : failNode.ActiveJobs.Count > 0 ? NodeStatus.Busy
                            : NodeStatus.Online;
            _ = _hubContext.Clients.All.SendAsync("WorkerUpdated", failNode);
        }

        await CompleteActiveTransitionAsync(jobId);

        if (_jobCts.TryRemove(jobId, out var jobCts))
        {
            jobCts.Cancel();
            jobCts.Dispose();
        }

        _activeUploads.TryRemove(jobId, out _);
        _activeDownloads.TryRemove(jobId, out _);
        _downloadRetryCounts.TryRemove(jobId, out _);
        _downloadRetryCounts.TryRemove($"_idle_grace_{jobId}", out _);
        _downloadRetryCounts.TryRemove($"_validation_{jobId}", out _);

        workItem.RemoteFailureCount++;
        workItem.ErrorMessage = $"Remote: failed (attempt {workItem.RemoteFailureCount})";
        await _mediaFileRepo.IncrementRemoteFailureCountAsync(Path.GetFullPath(workItem.Path));

        if (workItem.RemoteFailureCount >= 3)
        {
            workItem.Status           = WorkItemStatus.Failed;
            workItem.CompletedAt      = DateTime.UtcNow;
            workItem.AssignedNodeId   = null;
            workItem.AssignedNodeName = null;
            workItem.RemoteJobPhase   = null;
            _dispatchedOptions.TryRemove(jobId, out _);
            _sharedJobOutputPaths.TryRemove(jobId, out _);
            await _mediaFileRepo.ClearRemoteAssignmentAsync(Path.GetFullPath(workItem.Path), MediaFileStatus.Failed);
            await _hubContext.Clients.All.SendAsync("WorkItemUpdated", workItem);
            await _transcodingService.MarkWorkItemFailed(workItem.Id, workItem.ErrorMessage);
        }
        else
        {
            workItem.AssignedNodeId   = null;
            workItem.AssignedNodeName = null;
            workItem.RemoteJobPhase   = null;
            // Don't clear _dispatchedOptions on requeue — same id will get a fresh entry
            // written on the next dispatch. Clear _sharedJobOutputPaths though, since the
            // re-dispatch may not be in shared mode (or the path may differ).
            _sharedJobOutputPaths.TryRemove(jobId, out _);
            await _mediaFileRepo.ClearRemoteAssignmentAsync(Path.GetFullPath(workItem.Path), MediaFileStatus.Queued);
            _transcodingService.RequeueWorkItem(workItem);
        }
    }

    /******************************************************************
     *  Stuck-Item Watchdog
     ******************************************************************/

    /// <summary>
    ///     Periodic safety net for items that have been orphaned into the
    ///     <see cref="WorkItemStatus.Processing"/>, <see cref="WorkItemStatus.Uploading"/>,
    ///     or <see cref="WorkItemStatus.Downloading"/> state but have no actual processor
    ///     working on them. Without this, any future leak in the dispatch path produces
    ///     a permanent dead state that no other code path rescues.
    /// </summary>
    /// <remarks>
    ///     Runs master-only on a 30s tick, after recovery completes. Items younger than
    ///     5 minutes by <see cref="WorkItem.LastUpdatedAt"/> are skipped to avoid racing
    ///     legitimate startup. Stalled-remote items defer to a 10-minute threshold so this
    ///     check cooperates with — and fires after — the existing 100-second grace counter.
    /// </remarks>
    private async Task RunStuckItemWatchdogAsync()
    {
        if (!IsMasterMode) return;
        if (!_recoveryComplete.Task.IsCompleted) return;

        var now            = DateTime.UtcNow;
        var orphanThreshold = TimeSpan.FromMinutes(5);
        var stalledThreshold = TimeSpan.FromMinutes(10);

        // Snapshot all in-flight local encodes — multi-slot can have several
        // running concurrently
        var activeLocalIds = new HashSet<string>(
            _transcodingService.GetActiveLocalJobs().Select(j => j.JobId),
            StringComparer.Ordinal);

        foreach (var item in _transcodingService.GetAllWorkItems())
        {
            if (item.Status is not (WorkItemStatus.Processing
                                    or WorkItemStatus.Uploading
                                    or WorkItemStatus.Downloading))
                continue;

            var sinceUpdate = now - item.LastUpdatedAt;
            if (sinceUpdate < orphanThreshold) continue;

            // (a) Assigned to a node that no longer exists in the cluster.
            if (item.AssignedNodeId != null && !_nodes.ContainsKey(item.AssignedNodeId))
            {
                Log.Information($"Cluster: Watchdog: {item.FileName} assigned to ghost node {item.AssignedNodeId} — requeueing");
                _log?.LogWarning(
                    "WatchdogAction case={Case} jobId={JobId} fileName={FileName} ghostNodeId={GhostNodeId}",
                    "ghost-node", item.Id, item.FileName, item.AssignedNodeId);
                await HandleNodeFailureAsync(item.Id);
                continue;
            }

            // (b) Orphaned local-side: no node assignment, not running in any
            //     of the master's active local slots, and not in _remoteJobs.
            //     Recovers items leaked into a permanent in-progress state.
            if (item.AssignedNodeId == null
                && !activeLocalIds.Contains(item.Id)
                && !_remoteJobs.ContainsKey(item.Id))
            {
                Log.Information($"Cluster: Watchdog: orphaned local-side item {item.FileName} ({sinceUpdate.TotalMinutes:F0}min silent) — requeueing");
                _log?.LogWarning(
                    "WatchdogAction case={Case} jobId={JobId} fileName={FileName} silentMinutes={SilentMinutes}",
                    "local-orphan", item.Id, item.FileName, sinceUpdate.TotalMinutes);
                _transcodingService.RequeueWorkItem(item);
                try { await _mediaFileRepo.ClearRemoteAssignmentAsync(Path.GetFullPath(item.Path), MediaFileStatus.Queued); }
                catch (Exception ex) { Log.Warning($"Cluster: Watchdog: DB clear failed for {item.FileName}: {ex.Message}"); }
                continue;
            }

            // (c) Stalled remote: tracked in _remoteJobs but no progress in 10 min.
            //     Delegate to HandleNodeFailureAsync which respects RemoteFailureCount < 3.
            if (item.AssignedNodeId != null
                && _remoteJobs.ContainsKey(item.Id)
                && sinceUpdate >= stalledThreshold)
            {
                Log.Information($"Cluster: Watchdog: {item.FileName} stalled on {item.AssignedNodeName} ({sinceUpdate.TotalMinutes:F0}min silent) — requeueing");
                _log?.LogWarning(
                    "WatchdogAction case={Case} jobId={JobId} fileName={FileName} nodeName={NodeName} silentMinutes={SilentMinutes}",
                    "stalled-remote", item.Id, item.FileName, item.AssignedNodeName, sinceUpdate.TotalMinutes);
                await HandleNodeFailureAsync(item.Id);
            }
        }
    }

    /******************************************************************
     *  Node Selection
     ******************************************************************/

    /// <summary>
    ///     Per-node device enable flag from the persisted node settings.
    ///     Devices not explicitly configured default to enabled.
    /// </summary>
    private bool IsDeviceEnabled(ClusterNode node, string deviceId)
        => ClusterCapacityPolicy.IsDeviceEnabled(GetNodeSettings(node.NodeId), deviceId);

    /// <summary>
    ///     Effective slot capacity for a (node, device) pair: the user's
    ///     <see cref="DeviceConcurrencySetting.MaxConcurrency"/> override if set,
    ///     otherwise the worker's reported <see cref="HardwareDevice.DefaultConcurrency"/>.
    ///
    ///     <para>The CPU slot is exempt from user overrides — it's hidden
    ///     from the override dialog and pinned to a single concurrent encode.
    ///     CPU exists only as a destination for explicit "Software" jobs, so
    ///     no benefit comes from running multiple software encodes in
    ///     parallel; the CPU would just thrash.</para>
    /// </summary>
    private int EffectiveDeviceCapacity(ClusterNode node, HardwareDevice device)
    {
        int? masterMusicConcurrency =
            LoadEncoderOptions().Music?.MasterMusicConcurrency;
        return ClusterCapacityPolicy.EffectiveDeviceCapacity(
            device,
            GetNodeSettings(node.NodeId),
            node.NodeId == _config.NodeId,
            masterMusicConcurrency);
    }

    /// <summary>
    ///     Number of jobs currently occupying slots on the given device of
    ///     this node, as tracked by the master's optimistic accounting.
    /// </summary>
    private int UsedDeviceSlots(ClusterNode node, string deviceId) =>
        _slotLedger.UsedDeviceSlots(node.NodeId, deviceId);

    /// <summary>
    ///     Statuses that are still candidates for new dispatches. Online and
    ///     Busy are the obvious ones; Uploading and Downloading are included
    ///     because dispatch synchronously stamps a node's status to those
    ///     values the moment a job is reserved on it, and a multi-slot node
    ///     would otherwise self-evict from the candidate pool after its
    ///     first dispatch in a tick. Capacity is enforced by HasFreeSlot.
    /// </summary>
    private static bool IsDispatchableStatus(NodeStatus s) =>
        ClusterCapacityPolicy.IsDispatchableStatus(s);

    /// <summary>
    ///     <see langword="true"/> if the node has at least one device with a
    ///     free slot under the user's enable + concurrency overrides. Returns
    ///     <see langword="false"/> when capabilities haven't been reported
    ///     yet — the master waits for the first heartbeat rather than
    ///     dispatching blindly.
    /// </summary>
    private bool HasFreeSlot(ClusterNode node)
    {
        var settings = GetNodeSettings(node.NodeId);
        int? masterMusicConcurrency =
            LoadEncoderOptions().Music?.MasterMusicConcurrency;
        return ClusterCapacityPolicy.HasFreeSlot(
            node.Capabilities?.Devices,
            settings,
            node.NodeId == _config.NodeId,
            masterMusicConcurrency,
            deviceId => UsedDeviceSlots(node, deviceId));
    }

    /// <summary>
    ///     Returns true when <paramref name="node"/> currently sits inside one
    ///     of its configured schedule windows, or has no schedule at all.
    ///     Evaluated against the master's local clock — in-flight jobs on a
    ///     now-off-schedule node still run to completion; this gate only
    ///     stops <em>new</em> dispatches.
    /// </summary>
    private bool IsNodeWithinSchedule(ClusterNode node) => IsNodeWithinScheduleById(node.NodeId);

    /// <summary>
    ///     How long after a node first appears we hold off on dispatching to
    ///     it. A freshly-registered node's HTTP endpoints can take a moment
    ///     to come up; without this, the first dispatch can hang on the
    ///     heartbeat pre-check inside <see cref="DispatchToNodeAsync"/> long
    ///     enough to leave items orphaned in <c>Processing</c> until the
    ///     stuck-item watchdog rescues them five minutes later.
    /// </summary>
    private static readonly TimeSpan NodeWarmupGrace = TimeSpan.FromSeconds(10);

    /// <summary>
    ///     <see langword="true"/> once a node has been registered for at
    ///     least <see cref="NodeWarmupGrace"/>. Excluded from the candidate
    ///     pool until then so freshly-joined workers don't get hammered
    ///     before their endpoints are ready.
    /// </summary>
    private bool IsNodeWarmedUp(ClusterNode node) =>
        DateTime.UtcNow - node.RegisteredAt >= NodeWarmupGrace;

    /// <summary>
    ///     Schedule check by NodeId. Useful for the master/self path where
    ///     we don't carry a <see cref="ClusterNode"/> in <c>_nodes</c>.
    /// </summary>
    public bool IsNodeWithinScheduleById(string nodeId)
    {
        var schedule = GetNodeSettings(nodeId)?.Schedule;
        return ScheduleEvaluator.IsWithinAny(schedule, DateTime.Now);
    }

    /// <summary>
    ///     Tracks the master's own off-schedule status across ticks so we can
    ///     detect the off→on edge and re-trigger local queue processing —
    ///     without this, items sit pending until the next add/wake event when
    ///     the master's schedule window reopens.
    /// </summary>
    private bool _masterOffSchedule;

    /// <summary>
    ///     Recomputes <see cref="ClusterNode.OffSchedule"/> for every known
    ///     worker and rebroadcasts <c>WorkerUpdated</c> for any node whose
    ///     value flipped. Also tracks the master's own schedule transition
    ///     so the local encoder can resume on off→on. Called from the
    ///     master-mode dispatch timer and from the per-node-settings mutation
    ///     hook so the dashboard reflects window boundaries without polling.
    ///     Master-only — no-op elsewhere.
    /// </summary>
    private void RefreshOffScheduleFlags()
    {
        if (!IsMasterMode) return;

        foreach (var node in _nodes.Values)
        {
            bool offNow = !IsNodeWithinSchedule(node);
            if (node.OffSchedule != offNow)
            {
                node.OffSchedule = offNow;
                _ = _hubContext.Clients.All.SendAsync("WorkerUpdated", node);
            }
        }

        bool masterOffNow = !IsNodeWithinScheduleById(_config.NodeId);
        if (_masterOffSchedule && !masterOffNow)
        {
            // Schedule window just reopened — kick the local processor so
            // pending items resume encoding without waiting for an external
            // wake (queue add, settings change, etc.).
            _transcodingService.WakeFromSchedule();
        }
        _masterOffSchedule = masterOffNow;
    }

    /// <summary>
    ///     Selects the best available <em>slot</em> — a (node, deviceId) pair —
    ///     for a job. Returns <see langword="null"/> when no slot scores
    ///     positively (every node disabled, codec-incompatible, disk-tight, etc.).
    /// </summary>
    public (ClusterNode Node, string DeviceId)? FindBestSlot(WorkItem workItem, EncoderOptions options)
    {
        var candidates = _nodes.Values
            .Where(n => n.Role == "node"
                && IsDispatchableStatus(n.Status)
                && AcceptsNewWork(n) && HasFreeSlot(n) && IsNodeWithinSchedule(n) && IsNodeWarmedUp(n)
                && (!_nodeDispatchCooldowns.TryGetValue(n.NodeId, out var cd) || DateTime.UtcNow >= cd))
            .ToList();

        if (candidates.Count == 0) return null;

        ClusterNode? bestNode = null;
        string bestDevice = "";
        int bestScore = 0;

        foreach (var node in candidates)
        {
            VideoPolicyResolution? candidatePolicy = null;
            if (workItem.Kind == MediaKind.Video)
            {
                candidatePolicy = VideoPolicyResolver.Resolve(
                    options,
                    FolderOverrideResolver?.Invoke(workItem.Path),
                    GetNodeSettings(node.NodeId)?.EncodingOverrides,
                    VideoSourceFacts.From(workItem));
                if (!string.IsNullOrEmpty(candidatePolicy.Plan.BlockingReason)
                    || candidatePolicy.Plan.Action == AdvancedVideoAction.Skip)
                    continue;
            }

            foreach (var device in node.Capabilities!.Devices)
            {
                if (!IsDeviceEnabled(node, device.DeviceId)) continue;
                int cap = EffectiveDeviceCapacity(node, device);
                if (cap <= 0) continue;
                int used = UsedDeviceSlots(node, device.DeviceId);
                if (used >= cap) continue;

                var previousPlan = workItem.VideoPlan;
                if (candidatePolicy != null) workItem.VideoPlan = candidatePolicy.Plan;
                int score = ScoreSlot(node, device, workItem, candidatePolicy?.Options ?? options);
                workItem.VideoPlan = previousPlan;
                bool freshest = bestNode != null && node.LastHeartbeat < bestNode.LastHeartbeat;
                if (score > bestScore || (score == bestScore && freshest))
                {
                    bestNode   = node;
                    bestDevice = device.DeviceId;
                    bestScore  = score;
                }
            }
        }

        if (bestScore <= 0 || bestNode == null)
        {
            foreach (var node in candidates)
            {
                var caps = node.Capabilities;
                Log.Information($"Cluster: Node {node.Hostname} produced no positive slot score — " +
                    $"disk={caps?.AvailableDiskSpaceBytes / (1024 * 1024)}MB, " +
                    $"fileSize={workItem.Size / (1024 * 1024)}MB, " +
                    $"devices=[{string.Join(",", (caps?.Devices ?? new()).Select(d => d.DeviceId))}]");
            }
            return null;
        }

        return (bestNode, bestDevice);
    }

    /// <summary>
    ///     Scores a (node, device) slot for a candidate work item by dispatching
    ///     to the per-kind <see cref="Routing.IJobKindRouter"/>. Returns ≤ 0
    ///     when the slot can't host the item; positive when it can (higher =
    ///     better fit). All kind-specific scoring (codec match, hwaccel
    ///     gating, music synthetic-device routing) lives inside the routers.
    /// </summary>
    private int ScoreSlot(ClusterNode node, HardwareDevice device, WorkItem workItem, EncoderOptions options)
        => _routers.For(workItem.Kind).ScoreSlot(node, device, workItem, options, _scoreContext);

    /******************************************************************
     *  Dispatch Cooldown & Node Reset
     ******************************************************************/

    /// <summary>
    ///     Applies exponential backoff cooldown to a node after a dispatch failure.
    ///     After reaching the failure threshold, automatically resets the node.
    /// </summary>
    private void ApplyDispatchCooldown(string nodeId)
    {
        var failures = _nodeConsecutiveFailures.AddOrUpdate(nodeId, 1, (_, c) => c + 1);
        var cooldownSeconds = Math.Min(60, 5 * Math.Pow(2, failures - 1));
        _nodeDispatchCooldowns[nodeId] = DateTime.UtcNow.AddSeconds(cooldownSeconds);

        if (failures >= 5)
        {
            Log.Warning($"Cluster: Node {nodeId} has failed {failures} consecutive dispatches — triggering auto-reset");
            _ = Task.Run(() => ResetNodeAsync(nodeId));
        }
        else
        {
            var nodeName = _nodes.TryGetValue(nodeId, out var n) ? n.Hostname : nodeId;
            Log.Warning($"Cluster: Node {nodeName} dispatch failed ({failures} consecutive) — cooling down for {cooldownSeconds:F0}s");
        }
    }

    /// <summary>
    ///     Force-resets a worker node by cancelling all active jobs, clearing all
    ///     tracking state on both master and worker, and requeuing any in-flight items.
    ///     Triggered automatically when consecutive dispatch failures exceed the threshold.
    /// </summary>
    public async Task ResetNodeAsync(string nodeId)
    {
        if (!_nodes.TryGetValue(nodeId, out var node)) return;

        Log.Information($"Cluster: Auto-resetting node {node.Hostname} ({nodeId})...");

        // Find any active job for this node
        var activeJobId = node.ActiveWorkItemId;
        WorkItem? activeWorkItem = null;

        if (activeJobId != null)
            _remoteJobs.TryGetValue(activeJobId, out activeWorkItem);

        // Also scan _remoteJobs for anything assigned to this node
        var nodeJobs = _remoteJobs.Where(kvp => kvp.Value.AssignedNodeId == nodeId).ToList();

        foreach (var (jobId, workItem) in nodeJobs)
        {
            // Cancel the CTS
            if (_jobCts.TryRemove(jobId, out var cts))
            {
                try { cts.Cancel(); cts.Dispose(); } catch { }
            }

            // Clear tracking. Release the ledger reservation before removing
            // from _remoteJobs — heartbeat reconcile only walks _remoteJobs,
            // so a leaked reservation here would persist forever, falsely
            // showing the worker's device fully booked. The 30s cooldown
            // applied below stops dispatch from racing the just-released
            // slot, but we still need an actual release.
            await CompleteActiveTransitionAsync(jobId);
            ReleaseActiveSlot(node, jobId, Snacks.Services.Slots.ReleaseReason.NodeFailed);
            _remoteJobs.TryRemove(jobId, out _);
            _activeUploads.TryRemove(jobId, out _);
            _activeDownloads.TryRemove(jobId, out _);
            _downloadRetryCounts.TryRemove(jobId, out _);
            _downloadRetryCounts.TryRemove($"_idle_grace_{jobId}", out _);
            _downloadRetryCounts.TryRemove($"_validation_{jobId}", out _);

            // Tell the worker to cancel and clean up
            var cancelBaseUrl = NodeBaseUrl(node);
            _ = DeleteWorkerResourceWithRetryAsync(cancelBaseUrl, jobId, "jobs");
            _ = DeleteWorkerResourceWithRetryAsync(cancelBaseUrl, jobId, "files");

            // Clear DB assignment and requeue
            workItem.AssignedNodeId   = null;
            workItem.AssignedNodeName = null;
            workItem.RemoteJobPhase   = null;
            workItem.TransferProgress = 0;
            workItem.ErrorMessage     = null;
            try
            {
                await _mediaFileRepo.ClearRemoteAssignmentAsync(Path.GetFullPath(workItem.Path), MediaFileStatus.Queued);
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Could not clear the persisted assignment for cluster job {JobId}", workItem.Id);
            }
            _transcodingService.RequeueWorkItem(workItem);
        }

        // Reset the node state
        node.ActiveWorkItemId = null;
        node.ActiveFileName   = null;
        node.ActiveProgress   = 0;
        node.Status           = NodeStatus.Online;
        await _hubContext.Clients.All.SendAsync("WorkerUpdated", node);

        // Clear dispatch tracking for any in-flight uploads on this node
        // (the dictionary is keyed by jobId; nuke entries belonging to this
        // node's prior dispatches) and apply a post-reset cooldown.
        foreach (var (jobId, _) in nodeJobs)
            _activeDispatchTasks.TryRemove(jobId, out _);
        _nodeConsecutiveFailures.TryRemove(nodeId, out _);
        _nodeDispatchCooldowns[nodeId] = DateTime.UtcNow.AddSeconds(30);

        Log.Information($"Cluster: Node {node.Hostname} reset complete — {nodeJobs.Count} job(s) requeued, 30s cooldown applied");
    }

    /******************************************************************
     *  WAL Cleanup
     ******************************************************************/

    /// <summary>
    ///     Completes any in-flight WAL transition for a job so that the incomplete
    ///     entry does not trigger spurious recovery on the next startup. Called from
    ///     every failure, cancellation, and re-queue path.
    /// </summary>
    private async Task CompleteActiveTransitionAsync(string jobId)
    {
        if (_activeTransitions.TryRemove(jobId, out var scope))
        {
            try { await scope.CompleteAsync(); }
            catch (Exception ex) { Log.Warning($"Cluster: WAL cleanup failed for {jobId}: {ex.Message}"); }
        }
    }

    /******************************************************************
     *  Recovery
     ******************************************************************/

    /// <summary>
    ///     Reserves a slot during master-restart recovery and transitions it to
    ///     <paramref name="phase"/>. Returns false when the reservation is refused
    ///     by the ledger — typically because the recovered node has not yet
    ///     reported capabilities (its <see cref="ClusterNode.Capabilities"/>
    ///     starts empty and is populated by the first heartbeat). Logs an error
    ///     so the failure is observable: the caller is expected to abandon the
    ///     in-flight attach and re-queue the work item from <c>Pending</c>, which
    ///     also makes the worker drop its straggler copy on next reconcile.
    /// </summary>
    private bool TryReserveRecoveredSlot(MediaFile mediaFile, WorkItem workItem, Snacks.Services.Slots.SlotPhase phase)
    {
        if (string.IsNullOrEmpty(mediaFile.DispatchedDeviceId) || string.IsNullOrEmpty(mediaFile.AssignedNodeId))
        {
            Log.Error($"Cluster: Recovery: missing DispatchedDeviceId / AssignedNodeId for {mediaFile.FileName} — cannot reserve slot, will re-queue from Pending");
            return false;
        }

        if (!_slotLedger.TryReserve(mediaFile.AssignedNodeId, mediaFile.DispatchedDeviceId, workItem.Id, mediaFile.FileName))
        {
            Log.Error($"Cluster: Recovery: SlotLedger refused reservation for {mediaFile.FileName} on {mediaFile.AssignedNodeId}/{mediaFile.DispatchedDeviceId} — node hasn't reported capabilities yet, will re-queue from Pending");
            return false;
        }

        _slotLedger.TransitionPhase(workItem.Id, phase);
        return true;
    }

    /// <summary>
    ///     Recovery fallback when a slot reservation can't be re-established at
    ///     master startup: clear the in-flight assignment and put the file back
    ///     on the queue from <c>Pending</c> so the next dispatch tick can pick
    ///     it up cleanly. The worker's straggler copy of the job is left for
    ///     heartbeat reconcile to cancel via the orphan-job DELETE path.
    /// </summary>
    private async Task RequeueRecoveredJobAsync(MediaFile mediaFile, WorkItem workItem)
    {
        try { await _mediaFileRepo.ClearRemoteAssignmentAsync(mediaFile.FilePath, MediaFileStatus.Queued); }
        catch (Exception ex) { Log.Warning($"Cluster: Recovery: ClearRemoteAssignment failed for {mediaFile.FileName}: {ex.Message}"); }
        workItem.AssignedNodeId   = null;
        workItem.AssignedNodeName = null;
        workItem.RemoteJobPhase   = null;
        workItem.TransferProgress = 0;
        workItem.Status           = WorkItemStatus.Pending;
        _transcodingService.RequeueWorkItem(workItem, silent: true);
    }

    /// <summary>
    ///     Processes incomplete WAL entries left by the previous session. Each entry
    ///     represents a phase transition that was started but never completed, meaning
    ///     the master crashed mid-operation. Corrects the DB phase so that the
    ///     subsequent node-probing recovery loop starts from the right state.
    /// </summary>
    private async Task RecoverIncompleteTransitionsAsync()
    {
        var incomplete = await _stateTransitions.GetIncompleteTransitionsAsync();
        if (incomplete.Count == 0) return;

        Log.Information($"Cluster: Found {incomplete.Count} incomplete WAL transition(s) — reconciling...");

        foreach (var transition in incomplete)
        {
            var mediaFile = await _mediaFileRepo.GetByRemoteWorkItemIdAsync(transition.WorkItemId);
            if (mediaFile == null)
            {
                Log.Information($"Cluster: WAL entry for unknown job {transition.WorkItemId} ({transition.FromPhase} → {transition.ToPhase}) — discarding");
                await _mediaFileRepo.CompleteTransitionAsync(transition.Id);
                continue;
            }

            Log.Information($"Cluster: WAL interrupted: {mediaFile.FileName} was transitioning {transition.FromPhase} → {transition.ToPhase} (DB phase: {mediaFile.RemoteJobPhase})");

            switch (transition.ToPhase)
            {
                case "Uploading":
                    // Crash during Queued → Uploading: assignment may be half-written.
                    // Reset to Queued so dispatch picks it up cleanly.
                    if (mediaFile.AssignedNodeId != null)
                    {
                        Log.Information($"Cluster: Resetting {mediaFile.FileName} to Queued (interrupted assignment)");
                        await _mediaFileRepo.ClearRemoteAssignmentAsync(mediaFile.FilePath, MediaFileStatus.Queued);
                    }
                    break;

                case "Encoding":
                    // Crash during Uploading → Encoding: upload finished but phase wasn't
                    // updated. Correct the DB phase so node-probing recovery sees "Encoding".
                    if (mediaFile.RemoteJobPhase == "Uploading" && mediaFile.AssignedNodeId != null)
                    {
                        Log.Information($"Cluster: Advancing {mediaFile.FileName} to Encoding phase (upload was complete)");
                        await _mediaFileRepo.UpdateRemoteJobPhaseAsync(mediaFile.FilePath, "Encoding");
                    }
                    break;

                case "Downloading":
                    // Crash during Encoding → Downloading: encoding done on node, master
                    // didn't start downloading. Correct DB phase so node-probing detects output.
                    if (mediaFile.RemoteJobPhase == "Encoding" && mediaFile.AssignedNodeId != null)
                    {
                        Log.Information($"Cluster: Advancing {mediaFile.FileName} to Downloading phase (encoding was complete)");
                        await _mediaFileRepo.UpdateRemoteJobPhaseAsync(mediaFile.FilePath, "Downloading");
                    }
                    break;

                case "Completed":
                    // Crash during Downloading → Completed: download finished, finalization
                    // didn't complete. Check if the output file exists locally — if so, the
                    // work is done and we just need to clear the assignment.
                    if (mediaFile.AssignedNodeId != null)
                    {
                        var options = ResolveOptionsForJob(mediaFile.FilePath, mediaFile.AssignedNodeId);
                        // Per-kind extension (music = .m4a/.flac/etc., video = .mkv/.mp4)
                        // — the recovery probe must look for the right filename or it
                        // will report "output missing" and trigger a redundant
                        // re-download/re-encode for any music job.
                        var ext = _routers.For(mediaFile.Kind).ExpectedOutputExtension(options);
                        var baseName = Path.GetFileNameWithoutExtension(mediaFile.FileName);
                        var outputFileName = $"{baseName} [snacks]{ext}";

                        string outputDir;
                        if (!string.IsNullOrEmpty(options.EncodeDirectory))
                            outputDir = options.EncodeDirectory;
                        else if (!string.IsNullOrEmpty(options.OutputDirectory))
                            outputDir = options.OutputDirectory;
                        else
                            outputDir = _fileService.GetDirectory(mediaFile.FilePath);

                        var outputPath = Path.Combine(outputDir, outputFileName);

                        if (File.Exists(outputPath))
                        {
                            Log.Information($"Cluster: Output exists for {mediaFile.FileName} — finalizing interrupted completion");
                            await _mediaFileRepo.ClearRemoteAssignmentAsync(mediaFile.FilePath, MediaFileStatus.Completed);
                        }
                        else
                        {
                            // Output didn't survive — fall back to Downloading so node-probing re-downloads
                            Log.Information($"Cluster: Output missing for {mediaFile.FileName} — reverting to Downloading for re-download");
                            await _mediaFileRepo.UpdateRemoteJobPhaseAsync(mediaFile.FilePath, "Downloading");
                        }
                    }
                    break;
            }

            // Mark the WAL entry as resolved regardless of outcome
            await _mediaFileRepo.CompleteTransitionAsync(transition.Id);
        }

        Log.Information("Cluster: WAL recovery complete");
    }

    /// <summary>
    ///     On master startup, checks for remote jobs that were in-flight when the
    ///     previous session ended. Attempts to reconnect to nodes and retrieve results,
    ///     or re-queues for fresh dispatch.
    /// </summary>
    private async Task RecoverRemoteJobsAsync(CancellationToken ct = default)
    {
        try
        {
            // Phase 0: Recover from incomplete WAL transitions (crashes mid-phase-change)
            await RecoverIncompleteTransitionsAsync();

            var activeJobs = await _mediaFileRepo.GetActiveRemoteJobsAsync();
            if (activeJobs.Count == 0) return;

            Log.Information($"Cluster: Recovering {activeJobs.Count} remote job(s) from database...");

            // Phase 0.5: Rebuild node registry from database assignments so that
            // the master's in-memory _nodes dictionary is restored after a restart.
            // Nodes are marked Unreachable until heartbeats confirm they're alive.
            var knownNodeIds = new HashSet<string>();
            foreach (var mediaFile in activeJobs)
            {
                if (string.IsNullOrEmpty(mediaFile.AssignedNodeId) || !knownNodeIds.Add(mediaFile.AssignedNodeId))
                    continue;

                var recoveredNode = new ClusterNode
                {
                    NodeId        = mediaFile.AssignedNodeId,
                    Hostname      = mediaFile.AssignedNodeName ?? "recovered",
                    IpAddress     = mediaFile.AssignedNodeIp ?? "unknown",
                    Port          = mediaFile.AssignedNodePort ?? 6767,
                    Role          = "node",
                    Status        = NodeStatus.Unreachable,
                    LastHeartbeat = DateTime.UtcNow,
                    Capabilities  = new WorkerCapabilities()
                };
                _discovery.RegisterOrUpdateNode(recoveredNode, fromHandshake: false);
                Log.Information($"Cluster: Recovered node {recoveredNode.Hostname} ({recoveredNode.IpAddress}:{recoveredNode.Port}) from database");
            }

            foreach (var mediaFile in activeJobs)
            {
                ct.ThrowIfCancellationRequested();

                if (!File.Exists(mediaFile.FilePath))
                {
                    Log.Information($"Cluster: Source file missing for {mediaFile.FileName} — clearing assignment");
                    await _mediaFileRepo.ClearRemoteAssignmentAsync(mediaFile.FilePath, MediaFileStatus.Unseen);
                    continue;
                }

                if (string.IsNullOrEmpty(mediaFile.RemoteWorkItemId))
                {
                    Log.Information($"Cluster: No RemoteWorkItemId for {mediaFile.FileName} — re-queuing");
                    await _mediaFileRepo.ClearRemoteAssignmentAsync(mediaFile.FilePath, MediaFileStatus.Queued);
                    continue;
                }

                var jobId    = mediaFile.RemoteWorkItemId;
                var workItem = await _transcodingService.CreateWorkItemWithIdAsync(jobId, mediaFile.FilePath);
                if (workItem == null)
                {
                    Log.Warning($"Cluster: Failed to reconstruct {mediaFile.FileName} — clearing assignment");
                    await _mediaFileRepo.ClearRemoteAssignmentAsync(mediaFile.FilePath, MediaFileStatus.Unseen);
                    continue;
                }
                workItem.ForceMux = mediaFile.ForceMux;

                var baseUrl = ClusterPeerUrl.Base(_config.UseHttps, mediaFile.AssignedNodeIp, mediaFile.AssignedNodePort);
                bool nodeReachable = false;

                for (int attempt = 0; attempt < 12; attempt++)
                {
                    try
                    {
                        var hbResponse = await _discovery.CreateAuthenticatedClient()
                            .GetAsync($"{baseUrl}/api/cluster/heartbeat");
                        if (hbResponse.IsSuccessStatusCode) { nodeReachable = true; break; }
                    }
                    catch { }

                    if (attempt < 11)
                    {
                        Log.Information($"Cluster: Waiting for node at {baseUrl} for {mediaFile.FileName} (attempt {attempt + 1}/12)...");
                        await Task.Delay(TimeSpan.FromSeconds(10));
                    }
                }

                if (!nodeReachable)
                {
                    Log.Warning($"Cluster: Node unreachable after 2 minutes for {mediaFile.FileName} — re-queuing");
                    await _mediaFileRepo.ClearRemoteAssignmentAsync(mediaFile.FilePath, MediaFileStatus.Queued);
                    _transcodingService.RequeueWorkItem(workItem);
                    continue;
                }

                // Check if node is actively encoding or has completed this job
                try
                {
                    var hbBody = await (await _discovery.CreateAuthenticatedClient()
                        .GetAsync($"{baseUrl}/api/cluster/heartbeat")).Content.ReadAsStringAsync();
                    var hbData = JsonSerializer.Deserialize<JsonElement>(hbBody);

                    // Read the multi-slot arrays to check whether the worker
                    // is currently in any phase for *this* job.
                    bool isCompleted = false, isReceiving = false;
                    int recoveredProgress = 0;
                    bool isActive = false;
                    if (hbData.TryGetProperty("completedJobIds", out var ciProp) && ciProp.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var it in ciProp.EnumerateArray())
                            if (it.ValueKind == JsonValueKind.String && it.GetString() == jobId) { isCompleted = true; break; }
                    }
                    if (hbData.TryGetProperty("receivingJobIds", out var riProp) && riProp.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var it in riProp.EnumerateArray())
                            if (it.ValueKind == JsonValueKind.String && it.GetString() == jobId) { isReceiving = true; break; }
                    }
                    if (hbData.TryGetProperty("activeJobs", out var ajProp) && ajProp.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var entry in ajProp.EnumerateArray())
                        {
                            if (entry.ValueKind != JsonValueKind.Object) continue;
                            if (!entry.TryGetProperty("jobId", out var jp) || jp.ValueKind != JsonValueKind.String) continue;
                            if (jp.GetString() != jobId) continue;
                            isActive = true;
                            if (entry.TryGetProperty("progress", out var pp) && pp.ValueKind == JsonValueKind.Number)
                                recoveredProgress = pp.GetInt32();
                            break;
                        }
                    }

                    if (isCompleted)
                    {
                        Log.Information($"Cluster: Node has completed encoding {mediaFile.FileName} — downloading");
                        // Reserve the slot first so we can bail cleanly before any
                        // _remoteJobs / _jobCts side-effects if the ledger refuses
                        // (e.g. recovered node hasn't reported capabilities yet).
                        if (!TryReserveRecoveredSlot(mediaFile, workItem, Snacks.Services.Slots.SlotPhase.Downloading))
                        {
                            await RequeueRecoveredJobAsync(mediaFile, workItem);
                            continue;
                        }
                        var recDlCts1 = new CancellationTokenSource();
                        _jobCts[workItem.Id]        = recDlCts1;
                        workItem.Status             = WorkItemStatus.Downloading;
                        workItem.AssignedNodeId     = mediaFile.AssignedNodeId;
                        workItem.AssignedNodeName   = mediaFile.AssignedNodeName ?? "recovered";
                        workItem.RemoteJobPhase     = "Downloading";
                        workItem.RemoteFailureCount = mediaFile.RemoteFailureCount;
                        workItem.ErrorMessage       = null;
                        workItem.DispatchedDeviceId = mediaFile.DispatchedDeviceId;
                        _remoteJobs[workItem.Id]    = workItem;
                        // Snapshot reconstructed options so the completion path uses the same
                        // folder/node-overridden options as the original dispatch (best
                        // approximation post-crash; ResolveOptionsForJob rebuilds from current
                        // settings + the job's persisted folder/node assignment).
                        _dispatchedOptions[workItem.Id] = ResolveOptionsForJob(mediaFile.FilePath, mediaFile.AssignedNodeId);
                        if (mediaFile.RemoteFailureCount > 0)
                            _downloadRetryCounts[workItem.Id] = mediaFile.RemoteFailureCount * 3;
                        await _hubContext.Clients.All.SendAsync("WorkItemUpdated", workItem);
                        if (mediaFile.AssignedNodeId != null && _nodes.TryGetValue(mediaFile.AssignedNodeId, out var dlRecNode))
                        {
                            dlRecNode.ActiveWorkItemId = workItem.Id;
                            dlRecNode.Status = NodeStatus.Downloading;
                        }
                        await HandleRemoteCompletionAsync(workItem.Id, baseUrl);
                        continue;
                    }

                    // If node is only receiving (not encoding), fall through to the
                    // partial upload resume path instead of tracking as encoding.
                    if (!isReceiving && isActive)
                    {
                        Log.Information($"Cluster: Node is actively encoding {mediaFile.FileName} at {recoveredProgress}% — tracking");
                        if (!TryReserveRecoveredSlot(mediaFile, workItem, Snacks.Services.Slots.SlotPhase.Encoding))
                        {
                            await RequeueRecoveredJobAsync(mediaFile, workItem);
                            continue;
                        }
                        _slotLedger.UpdateProgress(workItem.Id, recoveredProgress, "Encoding");
                        var recEncCts = new CancellationTokenSource();
                        _jobCts[workItem.Id]      = recEncCts;
                        workItem.Status           = WorkItemStatus.Processing;
                        workItem.Progress         = recoveredProgress;
                        workItem.AssignedNodeId   = mediaFile.AssignedNodeId;
                        workItem.AssignedNodeName = mediaFile.AssignedNodeName ?? "recovered";
                        workItem.RemoteJobPhase   = "Encoding";
                        workItem.ErrorMessage     = null;
                        workItem.DispatchedDeviceId = mediaFile.DispatchedDeviceId;
                        // Original encode start is unrecoverable here — the worker
                        // is already mid-encode but its kickoff time wasn't
                        // persisted. Stamp "now" so EncodeSeconds is at worst a
                        // lower bound rather than the (much larger) queue age.
                        workItem.StartedAt      ??= DateTime.UtcNow;
                        _remoteJobs[workItem.Id]  = workItem;
                        _dispatchedOptions[workItem.Id] = ResolveOptionsForJob(mediaFile.FilePath, mediaFile.AssignedNodeId);
                        await _hubContext.Clients.All.SendAsync("WorkItemUpdated", workItem);
                        continue;
                    }
                }
                catch (Exception ex) { Log.Warning($"Cluster: Recovery heartbeat check failed: {ex.Message}"); }

                // Check if node has completed output
                try
                {
                    var outputResponse = await _discovery.CreateAuthenticatedClient()
                        .GetAsync($"{baseUrl}/api/cluster/files/{jobId}/output");
                    if (outputResponse.IsSuccessStatusCode)
                    {
                        Log.Information($"Cluster: Node has output for {mediaFile.FileName} — downloading");
                        if (!TryReserveRecoveredSlot(mediaFile, workItem, Snacks.Services.Slots.SlotPhase.Downloading))
                        {
                            await RequeueRecoveredJobAsync(mediaFile, workItem);
                            continue;
                        }
                        var recDlCts2 = new CancellationTokenSource();
                        _jobCts[workItem.Id]        = recDlCts2;
                        workItem.Status             = WorkItemStatus.Downloading;
                        workItem.AssignedNodeId     = mediaFile.AssignedNodeId;
                        workItem.AssignedNodeName   = mediaFile.AssignedNodeName ?? "recovered";
                        workItem.RemoteJobPhase     = "Downloading";
                        workItem.RemoteFailureCount = mediaFile.RemoteFailureCount;
                        workItem.ErrorMessage       = null;
                        workItem.DispatchedDeviceId = mediaFile.DispatchedDeviceId;
                        _remoteJobs[workItem.Id]    = workItem;
                        _dispatchedOptions[workItem.Id] = ResolveOptionsForJob(mediaFile.FilePath, mediaFile.AssignedNodeId);
                        if (mediaFile.RemoteFailureCount > 0)
                            _downloadRetryCounts[workItem.Id] = mediaFile.RemoteFailureCount * 3;
                        await _hubContext.Clients.All.SendAsync("WorkItemUpdated", workItem);
                        // Set node to Downloading so heartbeat won't interfere
                        if (mediaFile.AssignedNodeId != null && _nodes.TryGetValue(mediaFile.AssignedNodeId, out var dlRecNode2))
                        {
                            dlRecNode2.ActiveWorkItemId = workItem.Id;
                            dlRecNode2.Status = NodeStatus.Downloading;
                        }
                        await HandleRemoteCompletionAsync(workItem.Id, baseUrl);
                        continue;
                    }
                }
                catch (Exception ex) { Log.Warning($"Cluster: Recovery output check failed: {ex.Message}"); }

                // Check for partial source file upload
                try
                {
                    var client = _discovery.CreateAuthenticatedClient();
                    var receivedBytes = await _fileTransfer.GetNodeReceivedBytesAsync(client, baseUrl, jobId);
                    if (receivedBytes > 0)
                    {
                        Log.Information($"Cluster: Node has {receivedBytes / 1048576}MB of {mediaFile.FileName} — resuming upload");

                        // The previous coordinator may have crashed before the
                        // worker received metadata. Re-resolve from current facts and
                        // settings before resuming so Advanced jobs carry a complete
                        // profile plan rather than silently executing the effective
                        // options through the Simple rate-control path.
                        var options = ResolveOptionsForJob(mediaFile.FilePath, mediaFile.AssignedNodeId);
                        if (workItem.Kind == MediaKind.Video)
                        {
                            var global = LoadEncoderOptions();
                            var nodeOverride = mediaFile.AssignedNodeId == null
                                ? null
                                : GetNodeSettings(mediaFile.AssignedNodeId)?.EncodingOverrides;
                            var recoveredPolicy = _transcodingService.ResolveVideoPolicyForWorkItem(workItem, global, nodeOverride);
                            if (!string.IsNullOrEmpty(recoveredPolicy.Plan.BlockingReason)
                                || recoveredPolicy.Plan.Action == AdvancedVideoAction.Skip)
                            {
                                Log.Warning($"Cluster: Recovered upload for {mediaFile.FileName} no longer has a dispatchable video policy — re-queueing for a fresh decision");
                                await RequeueRecoveredJobAsync(mediaFile, workItem);
                                continue;
                            }
                            options = recoveredPolicy.Options;
                        }

                        var nodeForDispatch = _nodes.Values.FirstOrDefault(n => n.NodeId == mediaFile.AssignedNodeId)
                            ?? new ClusterNode
                            {
                                NodeId    = mediaFile.AssignedNodeId!,
                                IpAddress = mediaFile.AssignedNodeIp!,
                                Port      = mediaFile.AssignedNodePort ?? 6767,
                                Hostname  = mediaFile.AssignedNodeName ?? "recovered"
                            };
                        if (workItem.VideoPlan is { IsAdvanced: true } recoveredPlan
                            && (nodeForDispatch.Capabilities?.AdvancedVideoProtocolVersion ?? 0) < recoveredPlan.ProtocolVersion)
                        {
                            workItem.WaitReason = $"Waiting for worker Advanced Video protocol v{recoveredPlan.ProtocolVersion}; recovered worker is incompatible.";
                            await RequeueRecoveredJobAsync(mediaFile, workItem);
                            continue;
                        }
                        if (!string.IsNullOrWhiteSpace(workItem.VideoPlan?.ExplicitEncoder)
                            && nodeForDispatch.Capabilities?.Devices.FirstOrDefault(device =>
                                device.DeviceId == mediaFile.DispatchedDeviceId)?.Encoders.Contains(
                                    workItem.VideoPlan.ExplicitEncoder, StringComparer.OrdinalIgnoreCase) != true)
                        {
                            workItem.WaitReason = $"Waiting for exact encoder {workItem.VideoPlan.ExplicitEncoder}; it is no longer available on the recovered worker device.";
                            await RequeueRecoveredJobAsync(mediaFile, workItem);
                            continue;
                        }

                        if (!TryReserveRecoveredSlot(mediaFile, workItem, Snacks.Services.Slots.SlotPhase.Uploading))
                        {
                            await RequeueRecoveredJobAsync(mediaFile, workItem);
                            continue;
                        }
                        workItem.AssignedNodeId   = mediaFile.AssignedNodeId;
                        workItem.AssignedNodeName = mediaFile.AssignedNodeName ?? "recovered";
                        workItem.RemoteJobPhase   = "Uploading";
                        workItem.DispatchedDeviceId = mediaFile.DispatchedDeviceId;
                        _remoteJobs[workItem.Id]  = workItem;
                        await _hubContext.Clients.All.SendAsync("WorkItemUpdated", workItem);

                        _dispatchedOptions[workItem.Id] = options;

                        _ = Task.Run(async () =>
                        {
                            var recoveryCts = new CancellationTokenSource();
                            _jobCts[workItem.Id] = recoveryCts;
                            try
                            {
                                if (!_activeUploads.TryAdd(workItem.Id, true))
                                {
                                    Log.Information($"Cluster: Upload already active for {workItem.FileName}");
                                    UpdateNodeStatus(nodeForDispatch.NodeId, NodeStatus.Online);
                                    return;
                                }

                                workItem.Status         = WorkItemStatus.Uploading;
                                workItem.RemoteJobPhase = "Uploading";
                                workItem.ErrorMessage   = null;
                                await _hubContext.Clients.All.SendAsync("WorkItemUpdated", workItem);
                                UpdateNodeStatus(nodeForDispatch.NodeId, NodeStatus.Uploading, workItem.Id, workItem.FileName);

                                // Build metadata for autonomous encoding on the worker
                                var metadata = new JobMetadata
                                {
                                    JobId    = workItem.Id,
                                    FileName = workItem.FileName,
                                    FileSize = workItem.Size,
                                    Options  = await CloneOptionsForWorkerAsync(options, workItem.Path, workItem.Id, recoveryCts.Token),
                                    VideoPlan = workItem.VideoPlan?.Clone(),
                                    Probe    = workItem.Probe,
                                    Duration = workItem.Length,
                                    Bitrate  = workItem.Bitrate,
                                    IsHevc   = workItem.IsHevc,
                                    Is4K     = workItem.Is4K,
                                    Kind     = workItem.Kind,
                                    DeviceId = workItem.DispatchedDeviceId,
                                    DeviceMaxConcurrency = nodeForDispatch.Capabilities?.Devices
                                        .FirstOrDefault(device => device.DeviceId == workItem.DispatchedDeviceId)?.DefaultConcurrency,
                                };

                                var uploadClient = _discovery.CreateAuthenticatedClient();
                                await _fileTransfer.RegisterMetadataAsync(uploadClient, baseUrl, metadata, recoveryCts.Token);
                                await _fileTransfer.UploadFileToNodeAsync(uploadClient, baseUrl, workItem, recoveryCts.Token);

                                var finalSize = await _fileTransfer.GetNodeReceivedBytesAsync(uploadClient, baseUrl, workItem.Id);
                                if (finalSize != workItem.Size)
                                {
                                    Log.Warning($"Cluster: Resumed upload verification failed");
                                    _remoteJobs.TryRemove(workItem.Id, out _);
                                    // Release the ledger reservation we made at line 3722.
                                    // Without this the slot stays held for a job that is no
                                    // longer in _remoteJobs, so heartbeat reconcile (which
                                    // only walks _remoteJobs) can never reclaim it — the
                                    // worker's device shows as fully booked while nothing
                                    // is actually running on it.
                                    ReleaseActiveSlot(nodeForDispatch, workItem.Id, Snacks.Services.Slots.ReleaseReason.ValidationFailed);
                                    await _mediaFileRepo.ClearRemoteAssignmentAsync(mediaFile.FilePath, MediaFileStatus.Queued);
                                    _transcodingService.RequeueWorkItem(workItem);
                                    UpdateNodeStatus(nodeForDispatch.NodeId, NodeStatus.Online);
                                    return;
                                }

                                // WAL: Uploading → Encoding (recovery path)
                                var recEncScope = await _stateTransitions.BeginAsync(workItem.Id, "Uploading", "Encoding");

                                workItem.RemoteJobPhase   = "Encoding";
                                workItem.TransferProgress = 0;
                                workItem.StartedAt        = DateTime.UtcNow;
                                await _mediaFileRepo.UpdateRemoteJobPhaseAsync(mediaFile.FilePath, "Encoding");
                                await _hubContext.Clients.All.SendAsync("WorkItemUpdated", workItem);

                                await recEncScope.CompleteAsync();

                                // Node is no longer receiving — transition from Uploading to Busy
                                UpdateNodeStatus(nodeForDispatch.NodeId, NodeStatus.Busy, workItem.Id, workItem.FileName);

                                Log.Information($"Cluster: Recovered job {workItem.FileName} dispatched to {nodeForDispatch.Hostname} (autonomous encoding)");
                            }
                            catch (Exception ex)
                            {
                                Log.Warning($"Cluster: Recovery upload failed for {workItem.FileName}: {ex.Message}");
                                await CompleteActiveTransitionAsync(workItem.Id);
                                _remoteJobs.TryRemove(workItem.Id, out _);
                                // Release the ledger reservation we made at line 3722.
                                // Without this the slot stays held for a job that is no
                                // longer in _remoteJobs, so heartbeat reconcile (which
                                // only walks _remoteJobs) can never reclaim it.
                                ReleaseActiveSlot(nodeForDispatch, workItem.Id, Snacks.Services.Slots.ReleaseReason.DispatchThrew);
                                try { await _mediaFileRepo.ClearRemoteAssignmentAsync(mediaFile.FilePath, MediaFileStatus.Queued); } catch { }
                                _transcodingService.RequeueWorkItem(workItem);
                                UpdateNodeStatus(nodeForDispatch.NodeId, NodeStatus.Online);
                            }
                            finally
                            {
                                _activeUploads.TryRemove(workItem.Id, out _);
                                if (_jobCts.TryRemove(workItem.Id, out var rCts)) rCts.Dispose();
                            }
                        });
                        continue;
                    }
                }
                catch (Exception ex) { Log.Warning($"Cluster: Recovery partial upload check failed: {ex.Message}"); }

                Log.Information($"Cluster: Could not recover {mediaFile.FileName} — re-queuing");
                await _mediaFileRepo.ClearRemoteAssignmentAsync(mediaFile.FilePath, MediaFileStatus.Queued);
                _transcodingService.RequeueWorkItem(workItem);
            }
        }
        catch (Exception ex)
        {
            Log.Warning($"Cluster: Error recovering remote jobs: {ex.Message}");
        }
        finally
        {
            _recoveryComplete.TrySetResult();
            Log.Information("Cluster: Recovery complete — heartbeat and dispatch now active");
        }
    }

    /******************************************************************
     *  Helpers
     ******************************************************************/

    /// <summary> Loads encoder options from the transcoding service or disk settings. </summary>
    private EncoderOptions LoadEncoderOptions()
    {
        var options = _transcodingService.GetLastOptions();
        if (options == null)
        {
            try
            {
                var settingsPath = Path.Combine(_workDir, "config", "settings.json");
                if (File.Exists(settingsPath))
                    options = JsonSerializer.Deserialize<EncoderOptions>(
                        File.ReadAllText(settingsPath), _jsonOptions);
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Could not load encoder settings from disk; using defaults");
            }
            options ??= new EncoderOptions();
            // Disk fallback only — GetLastOptions() already carries env-applied values.
            EnvConfigOverrides.Apply(options, EnvConfigOverrides.SettingsPrefix);
        }
        return options;
    }

    /// <summary> Builds the base URL for inter-node HTTP communication. </summary>
    private string NodeBaseUrl(ClusterNode node) =>
        ClusterPeerUrl.Base(_config.UseHttps, node.IpAddress, node.Port);

    /// <summary> Returns a human-readable node identifier for log messages and notifications. </summary>
    private static string NodeDisplayName(ClusterNode node) =>
        !string.IsNullOrWhiteSpace(node.Hostname) ? node.Hostname : node.NodeId;

    /// <summary> Creates a deep copy of encoder options via JSON round-trip serialization. </summary>
    private EncoderOptions CloneOptions(EncoderOptions options)
    {
        var json = JsonSerializer.Serialize(options, _jsonOptions);
        return JsonSerializer.Deserialize<EncoderOptions>(json, _jsonOptions) ?? new EncoderOptions();
    }

    /// <summary>
    ///     Clones <paramref name="options"/> for shipping to a worker, and — if the job has
    ///     <see cref="EncoderOptions.KeepOriginalLanguage"/> set — pre-resolves the original
    ///     language on the master and merges it into the keep-lists. Workers can't run this
    ///     lookup themselves: their workItem.Path is a temp upload path that doesn't match
    ///     any Sonarr/Radarr root and the folder-name fallback hits a UUID job dir.
    /// </summary>
    private async Task<EncoderOptions> CloneOptionsForWorkerAsync(
        EncoderOptions options, string originalPath, string workItemId, CancellationToken ct)
    {
        var clone = CloneOptions(options);
        // Rules/catalogs are coordinator configuration, not executable worker
        // input. The resolved VideoJobPlan travels separately in JobMetadata;
        // stripping the block makes it impossible for a worker path to accidentally
        // re-evaluate policies against different settings or source facts.
        clone.AdvancedVideo = new AdvancedVideoOptions();
        if (!clone.KeepOriginalLanguage) return clone;

        try
        {
            // Cache-first: if the local-side scan / re-eval already resolved this file's
            // original language, reuse the persisted value instead of re-hitting the
            // integration provider. Same contract as TranscodingService.ResolveOriginalLanguageAsync.
            var normalizedPath = Path.GetFullPath(originalPath);
            var dbFile = await _mediaFileRepo.GetByPathAsync(normalizedPath);

            string? orig = !string.IsNullOrWhiteSpace(dbFile?.OriginalLanguage)
                ? dbFile!.OriginalLanguage
                : await _integrationService.LookupOriginalLanguageAsync(
                    originalPath, clone.OriginalLanguageProvider, ct);

            if (!string.IsNullOrEmpty(orig))
            {
                if (!clone.AudioLanguagesToKeep.Contains(orig))    clone.AudioLanguagesToKeep.Add(orig);
                if (!clone.SubtitleLanguagesToKeep.Contains(orig)) clone.SubtitleLanguagesToKeep.Add(orig);
                Log.Information($"Cluster: Pre-resolved original language '{orig}' for {Path.GetFileName(originalPath)}");

                // Persist newly resolved values so subsequent scans / re-evals / local
                // dispatches are cache hits, matching what the local TranscodingService
                // paths do.
                if (dbFile != null
                    && !string.Equals(dbFile.OriginalLanguage, orig, StringComparison.OrdinalIgnoreCase))
                {
                    dbFile.OriginalLanguage = orig;
                    try { await _mediaFileRepo.UpsertAsync(dbFile); }
                    catch { /* DB blip; next scan will retry the persistence */ }
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            Log.Warning($"Cluster: Original-language pre-resolve failed for {workItemId}: {ex.Message}");
        }

        // Prevent the worker from re-attempting the lookup against its temp path.
        clone.KeepOriginalLanguage = false;
        return clone;
    }

    /******************************************************************
     *  Node Settings Persistence
     ******************************************************************/

    /// <summary>
    ///     Delegate set by <see cref="AutoScanService"/> at startup to resolve
    ///     per-folder encoding overrides without a circular dependency.
    /// </summary>
    public Func<string, EncoderOptionsOverride?>? FolderOverrideResolver { get; set; }

    /// <summary> Returns the full node settings config. </summary>
    public NodeSettingsConfig GetNodeSettingsConfig() => _nodeSettingsConfig;

    /// <summary> Returns settings for a specific node, or null if none configured. </summary>
    public NodeSettings? GetNodeSettings(string nodeId) =>
        _nodeSettingsConfig?.Nodes != null && _nodeSettingsConfig.Nodes.TryGetValue(nodeId, out var s) ? s : null;

    /// <summary> Saves settings for a single node and persists to disk. </summary>
    public void SaveNodeSettings(NodeSettings settings)
    {
        _nodeSettingsConfig.Nodes[settings.NodeId] = settings;
        PersistNodeSettings();
        UpdateLocalSkipPredicate();
        UpdateLocalDeviceSettingsProvider();
        OnNodeSettingsMutated();
    }

    /// <summary> Removes settings for a node and persists to disk. </summary>
    public void DeleteNodeSettings(string nodeId)
    {
        _nodeSettingsConfig.Nodes.Remove(nodeId);
        PersistNodeSettings();
        UpdateLocalSkipPredicate();
        UpdateLocalDeviceSettingsProvider();
        OnNodeSettingsMutated();
    }

    /// <summary>
    ///     Common post-save hook: pushes the new settings to every connected
    ///     dashboard so chip caps reflect the change live, and kicks an
    ///     immediate cluster dispatch so a freshly raised cap fills the new
    ///     slot without waiting for the next timer tick. The local scheduler
    ///     is woken from inside <see cref="TranscodingService.SetLocalDeviceSettingsProvider"/>.
    /// </summary>
    private void OnNodeSettingsMutated()
    {
        // Broadcast the full per-node config — small payload, simplifies the
        // client (no diffing required).
        _ = _hubContext.Clients.All.SendAsync("NodeSettingsChanged", _nodeSettingsConfig);

        // A schedule edit can flip a node's off-schedule status immediately —
        // don't make the user wait up to 2 seconds for the dispatch tick to
        // catch up before the dashboard badge reflects their change.
        try { RefreshOffScheduleFlags(); }
        catch (Exception ex) { Log.Warning($"Cluster: schedule refresh after settings save failed: {ex.Message}"); }

        // Kick cluster dispatch so a raised cap on a remote node fills its
        // new slot now rather than at the next timer tick. RunDispatchAsync
        // is guarded by _dispatchLock and is a no-op if already running.
        if (IsMasterMode)
        {
            _ = Task.Run(async () =>
            {
                try { await RunDispatchAsync(); }
                catch (Exception ex) { Log.Warning($"Cluster: dispatch after settings change failed: {ex.Message}"); }
            });
        }
    }

    /// <summary>
    ///     Pushes the master's own per-device concurrency overrides into the
    ///     transcoding service's multi-slot scheduler. Called whenever the
    ///     master's <see cref="NodeSettings"/> entry changes — adding,
    ///     editing, or clearing a row in the dashboard self-card's settings
    ///     dialog. Clears the cached semaphores so the next slot acquisition
    ///     uses the new sizing.
    /// </summary>
    private void UpdateLocalDeviceSettingsProvider()
    {
        var masterId = _config.NodeId;
        _transcodingService.SetLocalDeviceSettingsProvider(deviceId =>
        {
            var ns = GetNodeSettings(masterId);
            // A card falls back to its vendor's entry (settings saved before cards existed).
            if (!Hardware.HardwareCards.TryGetDeviceSetting(ns?.DeviceSettings, deviceId, out var s))
                return (true, (int?)null);
            return (s.Enabled, s.MaxConcurrency);
        });
    }

    /// <summary>
    ///     Refreshes the local node's own entry in <c>_nodes</c> so the
    ///     SlotLedger's capacity resolver can find this machine's hardware
    ///     devices when the master-local scheduler issues a TryReserve.
    ///     Called for both <c>master</c> and <c>standalone</c> roles —
    ///     standalone has no cluster but still needs ledger-backed slot
    ///     accounting on the local node. Workers (Role=node) never reach
    ///     this path; their entries are populated by the master via
    ///     handshake/heartbeat from the worker's POV.
    ///     Idempotent — overwrites the existing entry every call so live
    ///     hardware probing (devices coming online late) propagates.
    /// </summary>
    private void UpdateLocalSelfNode()
    {
        if (_config.Role == "node") return;
        try
        {
            var self = _discovery.BuildSelfNode();
            // BuildSelfNode stamps the configured Role ("master" or
            // "standalone"). The dispatch loop's "n.Role == 'node'" filter
            // naturally excludes the local entry from worker dispatch
            // candidates, while the SlotLedger's resolver indexes by NodeId
            // alone and so still finds this entry for master-local encodes.
            // The local ledger keys slots by card, so use the per-card list (what a
            // master reading this node's JSON would also do).
            self.Capabilities?.PreferCards();
            _nodes[self.NodeId] = self;
        }
        catch (Exception ex)
        {
            Log.Warning($"Cluster: UpdateLocalSelfNode failed: {ex.Message}");
        }
    }

    /// <summary>
    ///     Keeps the local self entry in step with a configuration just applied. The entry is keyed by
    ///     <see cref="ClusterConfig.NodeId"/>, so an identity change would otherwise leave the previous
    ///     entry behind as a ghost node at this machine's own address: listed on the dashboard, probed
    ///     by every heartbeat, and — once it carries the master role — counted by the master-conflict
    ///     check against this very instance. A worker keeps no self entry at all. Then refreshes the
    ///     entry under the new identity and role (standalone has no heartbeat to do it).
    /// </summary>
    /// <param name="previousNodeId"> The NodeId of the configuration that was replaced. </param>
    private void ReplaceLocalSelfNode(string? previousNodeId)
    {
        if (!string.IsNullOrEmpty(previousNodeId)
            && (previousNodeId != _config.NodeId || _config.Role == "node"))
            _nodes.TryRemove(previousNodeId, out _);
        UpdateLocalSelfNode();
    }

    /// <summary>
    ///     Updates the local skip predicate on TranscodingService based on the master's own node settings.
    ///     When the master has Exclude4K=true, 4K items are left in the queue for remote dispatch.
    ///     When the master has Only4K=true, non-4K items are left for remote dispatch.
    /// </summary>
    private void UpdateLocalSkipPredicate()
    {
        var masterSettings = GetNodeSettings(_config.NodeId);
        if (masterSettings == null)
        {
            _transcodingService.SetLocalSkipPredicate(null);
            return;
        }

        bool only4K = masterSettings.Only4K == true;
        bool exclude4K = masterSettings.Exclude4K == true;
        if (!only4K && !exclude4K)
        {
            _transcodingService.SetLocalSkipPredicate(null);
            return;
        }

        _transcodingService.SetLocalSkipPredicate(item =>
        {
            if (exclude4K && item.Is4K) return true;
            if (only4K && !item.Is4K) return true;
            return false;
        });
    }

    /// <summary>
    ///     Builds a final <see cref="EncoderOptions"/> for a specific job and target node,
    ///     merging global → folder → node overrides.
    /// </summary>
    public EncoderOptions ResolveOptionsForJob(string? filePath, string? nodeId)
    {
        var global = LoadEncoderOptions();
        var folderOverride = filePath != null ? FolderOverrideResolver?.Invoke(filePath) : null;
        var nodeOverride   = nodeId != null ? GetNodeSettings(nodeId)?.EncodingOverrides : null;
        return EncoderOptionsOverride.ApplyOverrides(global, folderOverride, nodeOverride);
    }

    private void LoadNodeSettings()
    {
        if (File.Exists(_nodeSettingsPath))
        {
            try
            {
                var json = File.ReadAllText(_nodeSettingsPath);
                _nodeSettingsConfig = JsonSerializer.Deserialize<NodeSettingsConfig>(json, _jsonOptions)
                    ?? new NodeSettingsConfig();
            }
            catch (Exception ex)
            {
                Log.Warning($"Cluster: Failed to load node settings: {ex.Message}");
                _nodeSettingsConfig = new NodeSettingsConfig();
            }
        }
    }

    private void PersistNodeSettings()
    {
        try
        {
            var json = JsonSerializer.Serialize(_nodeSettingsConfig, _jsonOptions);
            File.WriteAllText(_nodeSettingsPath, json);
        }
        catch (Exception ex)
        {
            Log.Warning($"Cluster: Failed to save node settings: {ex.Message}");
        }
    }

    /// <summary> Loads cluster configuration from disk. </summary>
    private void LoadConfig()
    {
        bool loadedFromDisk = false;
        if (File.Exists(_configPath))
        {
            try
            {
                var json = File.ReadAllText(_configPath);
                _config = JsonSerializer.Deserialize<ClusterConfig>(json, _jsonOptions) ?? new ClusterConfig();
                loadedFromDisk = true;
            }
            catch (Exception ex)
            {
                Log.Warning($"Cluster: Failed to load config: {ex.Message}");
                _config = new ClusterConfig();
            }
        }

        // Persist the NodeId so this machine keeps a stable identity across restarts.
        // ClusterConfig mints a fresh GUID by default; a standalone install never saves
        // cluster.json through the settings UI, so without persisting here it would get a
        // NEW NodeId every launch — and the dashboard's per-node throughput would show the
        // same machine as a brand-new node after each restart. Save once on first run (or
        // when an older config somehow has no NodeId) so the identity sticks.
        bool needsPersist = !loadedFromDisk;
        if (string.IsNullOrEmpty(_config.NodeId))
        {
            _config.NodeId = Guid.NewGuid().ToString();
            needsPersist = true;
        }
        if (needsPersist) SaveConfig();

        _discovery.Config = _config;
        _nodeJobs.Config  = _config;
    }

    /// <summary> Persists the current configuration to disk as JSON. </summary>
    private void SaveConfig()
    {
        try
        {
            var json = JsonSerializer.Serialize(_config, _jsonOptions);
            File.WriteAllText(_configPath, json);
        }
        catch (Exception ex)
        {
            Log.Warning($"Cluster: Failed to save config: {ex.Message}");
        }
    }
}
