namespace Snacks.Services;

using Microsoft.AspNetCore.SignalR;
using Snacks.Hubs;
using Snacks.Models;
using Snacks.Services.Routing;
using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;

/// <summary>
///     Encapsulates all node-side job execution logic for the distributed encoding cluster.
///     Handles receiving, encoding, completion tracking, retry, and cleanup of remote jobs
///     dispatched by the master node.
///
///     <para>This service is <b>not</b> an <see cref="IHostedService"/>; it is owned and
///     driven by <see cref="ClusterService"/>.</para>
/// </summary>
public sealed class ClusterNodeJobService
{
    /******************************************************************
     *  Dependencies
     ******************************************************************/

    private readonly TranscodingService                        _transcodingService;
    private readonly IHubContext<TranscodingHub>                _hubContext;
    private readonly IHttpClientFactory                        _httpClientFactory;
    private readonly ClusterDiscoveryService                   _discoveryService;
    private readonly ConcurrentDictionary<string, ClusterNode> _nodes;
    private readonly IntegrationService                        _integrationService;
    private readonly JobKindRouters                            _routers;

    private readonly JsonSerializerOptions _jsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented               = true,
        PropertyNamingPolicy        = JsonNamingPolicy.CamelCase
    };

    /******************************************************************
     *  Cross-Thread State
     ******************************************************************/

    /// <summary>
    ///     One entry per in-flight encode. Each job is bound to a
    ///     <see cref="HardwareDevice.DeviceId"/> slot the node consumed when
    ///     accepting the work, and carries its own cancellation source so a
    ///     master-issued cancel only kills that specific job — its peers on
    ///     other devices keep encoding.
    /// </summary>
    private sealed class ActiveRemoteJob
    {
        public WorkItem                 Item     = null!;
        /// <summary> The device id the master sent — reported back in heartbeats so its ledger reconciles against what it reserved. </summary>
        public string                   DeviceId = "";
        /// <summary> This worker's device the job runs on (a card, <c>cpu</c>, or a synthetic device). </summary>
        public string                   CardId   = "";
        public CancellationTokenSource  Cts      = null!;
        public bool SharedOutput;
    }

    /// <summary> Active encodes keyed by job ID. Replaces the prior single <c>_currentRemoteJob</c>. </summary>
    private readonly ConcurrentDictionary<string, ActiveRemoteJob> _activeJobs = new();

    /// <summary>
    ///     Job IDs whose encode has finished but whose output the master has not
    ///     yet downloaded. Multi-entry so several completed jobs can sit in the
    ///     "ready for download" state simultaneously.
    /// </summary>
    private readonly ConcurrentDictionary<string, CompletedOutput> _completedJobIds = new();
    private sealed record CompletedOutput(string? LocalPath, PendingCompletion Receipt);

    // A custom scratch mount can be an empty directory until its volume comes online.
    // Retain the receipts without advertising an output we cannot verify yet.
    private sealed record HeldOutput(PendingCompletion Receipt, long Since);
    private readonly ConcurrentDictionary<string, HeldOutput> _awaitingScratch = new(StringComparer.Ordinal);
    internal TimeProvider ScratchClock { get; set; } = TimeProvider.System;

    /// <summary>
    ///     Job IDs currently receiving chunks from the master. Value is the UTC
    ///     timestamp of the last chunk activity so <see cref="ExpireStaleReceiving"/>
    ///     can prune dead uploads independently per-job.
    /// </summary>
    private readonly ConcurrentDictionary<string, DateTime> _receivingJobIds = new();

    /// <summary>
    ///     Per-job device assignment captured from the master's <see cref="JobMetadata"/>
    ///     register call (which happens before the first chunk arrives). Lets
    ///     <see cref="GetActiveJobs"/> emit a non-empty <see cref="ActiveJobInfo.DeviceId"/>
    ///     for jobs in the receiving phase so a worker's self-card chip
    ///     correctly counts the slot as occupied while the upload is in
    ///     flight — not just once encoding starts.
    /// </summary>
    private readonly ConcurrentDictionary<string, string> _receivingDeviceIds = new();

    /// <summary>
    ///     Per-device slot pools. Tracks active slot count against a max
    ///     capacity that grows on demand to honor the master's effective
    ///     concurrency setting (<see cref="JobMetadata.DeviceMaxConcurrency"/>).
    ///     The master is the primary scheduler; this is the node's safety net,
    ///     ensuring even a misbehaving master can never push more concurrent
    ///     encodes onto a device than the worker is willing to run — but
    ///     unlike a fixed-size <see cref="SemaphoreSlim"/>, it can't silently
    ///     reject a job the master legitimately scheduled under a higher cap.
    /// </summary>
    private sealed class DeviceSlotPool
    {
        public int Used;
        public int Max;
        public readonly object Lock = new();
    }
    private readonly ConcurrentDictionary<string, DeviceSlotPool> _deviceSlotPools = new();

    private volatile bool _nodePaused;

    private readonly ConcurrentDictionary<string, SemaphoreSlim>           _receiveLocks = new();
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _receiveCts   = new();

    /******************************************************************
     *  Pending Completions Persistence
     ******************************************************************/

    private readonly string        _pendingCompletionsPath;
    private readonly SemaphoreSlim _pendingCompletionsLock = new(1, 1);

    /******************************************************************
     *  Configuration
     ******************************************************************/

    /// <summary>
    ///     The current cluster configuration. Set by <see cref="ClusterService"/> whenever
    ///     the configuration is loaded or changed.
    /// </summary>
    public ClusterConfig Config { get; set; } = new();

    /******************************************************************
     *  Constructor
     ******************************************************************/

    /// <summary>
    ///     Creates a new node-side job service with all required dependencies.
    /// </summary>
    /// <param name="transcodingService">Performs the actual video encoding.</param>
    /// <param name="hubContext">SignalR hub used to broadcast UI updates.</param>
    /// <param name="httpClientFactory">Factory for HTTP clients used to communicate with the master.</param>
    /// <param name="discoveryService">Provides local IP address and port resolution.</param>
    /// <param name="nodes">Shared node registry for locating the master when no explicit URL is configured.</param>
    public ClusterNodeJobService(
        TranscodingService                        transcodingService,
        IHubContext<TranscodingHub>                hubContext,
        IHttpClientFactory                        httpClientFactory,
        ClusterDiscoveryService                   discoveryService,
        ConcurrentDictionary<string, ClusterNode> nodes,
        IntegrationService                        integrationService,
        JobKindRouters                            routers)
    {
        _transcodingService = transcodingService;
        _hubContext         = hubContext;
        _httpClientFactory  = httpClientFactory;
        _discoveryService   = discoveryService;
        _nodes              = nodes;
        _integrationService = integrationService;
        _routers            = routers;

        var workDir = Environment.GetEnvironmentVariable("SNACKS_WORK_DIR")
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Snacks", "work");
        _pendingCompletionsPath = Path.Combine(workDir, "config", "pending-completions.json");
    }

    /******************************************************************
     *  Node Pause
     ******************************************************************/

    /// <summary> Whether this node is paused and not accepting new jobs. </summary>
    public bool IsNodePaused => _nodePaused;

    /// <summary>
    ///     Pauses or resumes this node's ability to accept new jobs and broadcasts the
    ///     state change to all connected SignalR clients.
    /// </summary>
    /// <param name="paused">When <see langword="true"/>, the node will not accept new job offers.</param>
    public void SetNodePaused(bool paused)
    {
        _nodePaused = paused;
        Log.Information($"Cluster: Node {(paused ? "paused" : "resumed")}");
        _ = _hubContext.Clients.All.SendAsync("ClusterNodePaused", paused);
    }

    /******************************************************************
     *  Job Status Queries
     ******************************************************************/

    /// <summary>
    ///     Returns <see langword="true"/> when this node has any active, receiving, or
    ///     recently-completed remote job tracked in memory.
    /// </summary>
    public bool IsProcessingRemoteJob() =>
        !_activeJobs.IsEmpty || !_receivingJobIds.IsEmpty || !_completedJobIds.IsEmpty;

    /// <summary>
    ///     Returns one <see cref="ActiveJobInfo"/> per occupied slot on this
    ///     node. Multi-slot masters consume this in heartbeats to reconcile
    ///     their optimistic per-device slot accounting against ground truth.
    /// </summary>
    public List<ActiveJobInfo> GetActiveJobs()
    {
        var list = new List<ActiveJobInfo>();
        foreach (var kv in _activeJobs)
        {
            list.Add(new ActiveJobInfo
            {
                JobId    = kv.Key,
                DeviceId = kv.Value.DeviceId,
                FileName = kv.Value.Item.FileName,
                Progress = kv.Value.Item.Progress,
                Phase    = kv.Value.Item.Status == WorkItemStatus.Downloading ? "Downloading" : "Encoding",
            });
        }
        foreach (var kv in _receivingJobIds)
        {
            // Surface the device the master pre-assigned at metadata-register
            // time. With the deviceId set, the worker's self-card chip
            // counts this slot as "in use" during the upload phase — same
            // visual the master shows for the same job.
            if (_activeJobs.ContainsKey(kv.Key)) continue;
            _receivingDeviceIds.TryGetValue(kv.Key, out var deviceId);
            list.Add(new ActiveJobInfo
            {
                JobId    = kv.Key,
                DeviceId = deviceId ?? "",
                FileName = null,
                Progress = 0,
                Phase    = "Receiving",
            });
        }
        return list;
    }

    /// <summary>
    ///     Records the device the master assigned for an incoming job. Called
    ///     by <see cref="ClusterController.RegisterMetadata"/> before the first
    ///     chunk arrives so the receiving phase reports the correct device on
    ///     the worker's self-card chips.
    /// </summary>
    public void RegisterReceivingDevice(string jobId, string? deviceId)
    {
        if (string.IsNullOrEmpty(jobId) || string.IsNullOrEmpty(deviceId)) return;
        _receivingDeviceIds[jobId] = deviceId;
    }

    /// <summary> Snapshot of all completed-but-not-downloaded job IDs. </summary>
    public List<string> GetCompletedJobIds() => _completedJobIds.Keys.ToList();

    /// <summary>Only ids go over the wire. The master determines its own shared path.</summary>
    internal string[] SharedOutputJobIds() => _activeJobs.Where(j => j.Value.SharedOutput).Select(j => j.Key)
        .Concat(_completedJobIds.Where(j => j.Value.LocalPath == null).Select(j => j.Key)).Distinct().ToArray();

    internal string[] VideoCopyJobIds() => _completedJobIds.Where(j => j.Value.Receipt.VideoCopy).Select(j => j.Key).ToArray();

    /// <summary> Snapshot of all receiving job IDs. </summary>
    public List<string> GetReceivingJobIds() => _receivingJobIds.Keys.ToList();

    /// <summary>
    ///     Returns a per-job semaphore that serializes concurrent ReceiveFile requests.
    ///     Prevents file-lock collisions when a retry arrives before the previous request's
    ///     FileStream has been disposed.
    /// </summary>
    public SemaphoreSlim GetReceiveLock(string jobId) =>
        _receiveLocks.GetOrAdd(jobId, _ => new SemaphoreSlim(1, 1));

    /// <summary>
    ///     Cancels any in-flight ReceiveFile request for this job and returns a fresh
    ///     <see cref="CancellationToken"/> for the new request. The old handler's
    ///     body-read will throw <see cref="OperationCanceledException"/>, releasing the
    ///     file handle and the per-job semaphore so the retry can proceed.
    /// </summary>
    public CancellationToken SwapReceiveCts(string jobId)
    {
        var newCts = new CancellationTokenSource();
        var oldCts = _receiveCts.AddOrUpdate(jobId, newCts, (_, old) => { old.Cancel(); return newCts; });
        return newCts.Token;
    }

    /// <summary> Removes the receive lock and cancellation source for a completed/cleaned-up job. </summary>
    public void RemoveReceiveLock(string jobId)
    {
        _receiveLocks.TryRemove(jobId, out _);
        if (_receiveCts.TryRemove(jobId, out var cts)) cts.Dispose();
        _receivingJobIds.TryRemove(jobId, out _);
        _receivingDeviceIds.TryRemove(jobId, out _);
    }

    /// <summary>
    ///     Drops any receiving state whose last chunk activity is older than
    ///     <paramref name="timeout"/>. Per-jobId so a stalled upload on one slot
    ///     can be expired without disturbing healthy receives on other slots.
    /// </summary>
    public void ExpireStaleReceiving(TimeSpan timeout)
    {
        var cutoff = DateTime.UtcNow - timeout;
        foreach (var kv in _receivingJobIds)
        {
            if (_activeJobs.ContainsKey(kv.Key)) continue;            // already encoding — not stale
            if (kv.Value > cutoff)              continue;             // recent activity
            if (_receivingJobIds.TryRemove(kv.Key, out _))
            {
                // Full per-job teardown (lock + CTS too) — a master that crashed
                // mid-upload never sends the cleanup DELETE, and each abandoned
                // job otherwise leaks a SemaphoreSlim and an undisposed CTS for
                // the worker's process lifetime.
                RemoveReceiveLock(kv.Key);
                Log.Information($"Cluster: Cleared stale receiving state for job {kv.Key} (no activity for {timeout.TotalSeconds:0}s)");
            }
            // Master owns lifecycle messaging — no synthetic completion broadcast.
        }
    }

    /// <summary>
    ///     Records that <paramref name="jobId"/> is actively receiving chunks
    ///     and stamps its last-activity time. Multi-slot safe: multiple jobs
    ///     can be in the receiving state simultaneously.
    /// </summary>
    /// <param name="jobId">The job ID being received.</param>
    public void SetReceivingJob(string? jobId)
    {
        if (jobId == null) return;
        _receivingJobIds[jobId] = DateTime.UtcNow;
    }

    /******************************************************************
     *  Job Acceptance
     ******************************************************************/

    /// <summary>
    ///     Starts autonomous encoding after a file upload completes.
    ///     Validates the file, claims a device slot, and begins encoding in a background task.
    ///     The slot to use is taken from <see cref="JobMetadata.DeviceId"/>; older masters
    ///     that don't yet send a device hint fall back to the worker's primary GPU
    ///     (or CPU if no GPU is detected).
    /// </summary>
    /// <param name="jobId">The job ID that was uploaded.</param>
    /// <param name="metadata">The job metadata sent with the upload.</param>
    /// <param name="filePath">The local path where the file was saved.</param>
    /// <returns><see langword="true"/> if encoding was started; <see langword="false"/> otherwise.</returns>
    public async Task<(bool Started, string? RejectReason)> StartAutonomousEncodingAsync(string jobId, JobMetadata metadata, string filePath)
    {
        if (_nodePaused)
            return (false, "Node is paused");

        var resolvedPlanError = VideoPolicyResolver.ValidateResolvedPlan(metadata.VideoPlan, metadata.Options);
        if (resolvedPlanError != null)
            return (false, resolvedPlanError);

        if (metadata.VideoPlan?.Profile is { } receivedProfile)
        {
            var receivedValidation = AdvancedVideoValidator.Validate(new AdvancedVideoOptions
            {
                Enabled = true,
                // Validate the wire object before Clone() normalizes nullable
                // collections. Malformed hand-crafted cluster payloads must be
                // rejected at receipt rather than repaired into executable defaults.
                Profiles = [receivedProfile],
            });
            if (!receivedValidation.IsValid)
                return (false, "Invalid advanced video profile: "
                    + string.Join(" ", receivedValidation.Errors.Select(error => $"{error.Path}: {error.Message}")));
        }

        // Resolve which device slot the master assigned. A null DeviceId means
        // the master is older than this build — fall back to whichever device
        // we'd pick by default (primary detected hardware, else CPU).
        var (deviceId, masterMax) = ResolveDeviceId(metadata);
        if (deviceId == null)
            return (false, $"Device {metadata.DeviceId} is not available on this worker");
        // Heartbeats report the id the master sent (its ledger reserved that one); with no
        // id from the master, the vendor of the device this worker picked.
        var wireDeviceId = string.IsNullOrEmpty(metadata.DeviceId) ? Hardware.HardwareCards.VendorOf(deviceId) : metadata.DeviceId;

        if (!string.IsNullOrWhiteSpace(metadata.VideoPlan?.ExplicitEncoder))
        {
            var device = _transcodingService.GetDetectedDevices()
                .FirstOrDefault(d => string.Equals(d.DeviceId, deviceId, StringComparison.OrdinalIgnoreCase));
            if (device == null || !device.Encoders.Contains(metadata.VideoPlan.ExplicitEncoder, StringComparer.OrdinalIgnoreCase))
                return (false, $"Exact encoder {metadata.VideoPlan.ExplicitEncoder} is not available on device {deviceId}");
        }

        // Re-running the same job (e.g. master crash + recovery) shouldn't
        // queue behind itself — we already hold the slot.
        if (_activeJobs.ContainsKey(jobId))
            return (false, $"Job {jobId} is already encoding on this node");

        // Try to acquire one of the device's slots. If every slot is busy,
        // reject — the master is the primary scheduler and shouldn't have
        // over-dispatched, but this guard catches drift between its optimistic
        // accounting and the node's actual state. The pool's cap grows to honor
        // the master's effective concurrency, so a legitimate higher dispatch
        // doesn't get rejected by a stale fixed-size semaphore.
        var slotPool = GetOrCreateDeviceSlotPool(deviceId, masterMax);
        if (!TryAcquireSlot(slotPool))
            return (false, $"All {wireDeviceId} slots are busy on this node");

        bool slotHandedOff = false;

        try
        {
            if (!File.Exists(filePath))
                return (false, $"File not found at {filePath}");

            // A partial from a crashed FFmpeg has exactly the same name as the final file.
            // Only a published completion can short-circuit a retried handoff.
            if (_completedJobIds.TryGetValue(jobId, out var completed) &&
                (completed.LocalPath == null || File.Exists(completed.LocalPath)))
            {
                Log.Information($"Cluster: Already completed {metadata.FileName} — skipping duplicate encode");
                _receivingJobIds.TryRemove(jobId, out _);
                return (true, null);
            }

            var actualSize = new FileInfo(filePath).Length;
            if (actualSize != metadata.FileSize)
                return (false, $"File size mismatch — expected {metadata.FileSize}, got {actualSize}");

            // Most common failure mode after an interrupted chunk write is a
            // run of null bytes at the start of the file — catch it before we
            // burn cycles on a doomed encode.
            try
            {
                var header = new byte[4];
                using var checkStream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
                var headerRead = await checkStream.ReadAsync(header);
                if (headerRead >= 4 && header[0] == 0x00 && header[1] == 0x00 && header[2] == 0x00 && header[3] == 0x00)
                    return (false, $"File corrupt — first 4 bytes are 0x00000000 (expected container header). " +
                        $"Size on disk: {actualSize}, expected: {metadata.FileSize}");
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Could not validate the uploaded header for cluster job {JobId}", jobId);
            }

            var workItem = new WorkItem
            {
                Id        = jobId,
                FileName  = metadata.FileName,
                Path      = filePath,
                Size      = metadata.FileSize,
                Bitrate   = metadata.Bitrate,
                Length    = metadata.Duration,
                IsHevc    = metadata.IsHevc,
                SourceCodec = metadata.Probe?.Streams.FirstOrDefault(s => s.CodecType == "video")?.CodecName,
                SourceWidth = metadata.Probe?.Streams.FirstOrDefault(s => s.CodecType == "video")?.Width ?? 0,
                SourceHeight = metadata.Probe?.Streams.FirstOrDefault(s => s.CodecType == "video")?.Height ?? 0,
                SourcePixelFormat = metadata.Probe?.Streams.FirstOrDefault(s => s.CodecType == "video")?.PixFmt,
                SourceIsHdr = metadata.Probe != null && FfprobeService.IsHdr(metadata.Probe),
                Is4K      = metadata.Is4K,
                Kind      = metadata.Kind,
                Probe     = metadata.Probe,
                VideoPlan = metadata.VideoPlan?.Clone(),
                VideoPolicyAction = metadata.VideoPlan?.Action ?? AdvancedVideoAction.UseSimpleSettings,
                VideoRuleName = metadata.VideoPlan?.RuleName,
                VideoProfileName = metadata.VideoPlan?.ProfileName,
                Status    = WorkItemStatus.Processing,
                StartedAt = DateTime.UtcNow,
            };

            var active = new ActiveRemoteJob
            {
                Item     = workItem,
                DeviceId = wireDeviceId,
                CardId   = deviceId,
                Cts      = new CancellationTokenSource(),
            };

            // Register before launching so the very next heartbeat sees it.
            _activeJobs[jobId] = active;
            _receivingJobIds.TryRemove(jobId, out _);
            _receivingDeviceIds.TryRemove(jobId, out _);

            // The slot stays held for the lifetime of the encode — the
            // background task releases it in a finally block.
            slotHandedOff = true;
            _ = Task.Run(() => ExecuteRemoteJobAsync(active, metadata.Options, slotPool));

            return (true, null);
        }
        finally
        {
            if (!slotHandedOff)
                ReleaseSlot(slotPool);
        }
    }

    /// <summary>
    ///     Picks the device slot to use for an incoming job, and the slot cap to hold it to.
    ///     Honors the master's <see cref="JobMetadata.DeviceId"/> when this worker has that
    ///     device. A vendor id (from a master that predates cards) or a card this worker no
    ///     longer has maps to the card of that vendor with the most free slots that can encode
    ///     the job; the master's cap for the whole vendor is then shared across its cards.
    ///     With no id, falls back to the first detected hardware device (or CPU).
    ///     Returns a null id if no device fits.
    /// </summary>
    private (string? DeviceId, int? MasterMax) ResolveDeviceId(JobMetadata metadata)
    {
        var requested = metadata.DeviceId;

        // Synthetic devices owned by an IJobKindRouter (e.g. "music") aren't
        // part of GetDetectedDevices() — they're advertised as capabilities by
        // ClusterDiscoveryService.BuildDevicesWithMusic but never come back from
        // the hardware probe. Short-circuit to the master's request before
        // probing, otherwise every music dispatch is rejected with "device not
        // available on this worker".
        if (!string.IsNullOrEmpty(requested) && _routers.IsSyntheticDevice(requested))
            return (requested, metadata.DeviceMaxConcurrency);

        var devices = _transcodingService.GetDetectedDevices();
        if (devices.Count == 0)
            return ("cpu", metadata.DeviceMaxConcurrency); // detection hasn't completed; CPU is always safe

        if (string.IsNullOrEmpty(requested))
        {
            // Older master — pick first hardware device, else CPU.
            return (devices.FirstOrDefault(d => d.IsHardware)?.DeviceId ?? devices.First().DeviceId,
                    metadata.DeviceMaxConcurrency);
        }

        var choice = Hardware.HardwareCards.ResolveWorkerCard(
            requested, devices, metadata.Options?.Codec, metadata.VideoPlan?.ExplicitEncoder,
            card => FreeSlots(card));
        if (choice == null) return (null, null);
        if (choice.Exact) return (choice.Card.DeviceId, metadata.DeviceMaxConcurrency);

        Log.Information($"Cluster: master asked for device {requested}; using card {choice.Card.DeviceId}");
        int? shared = metadata.DeviceMaxConcurrency is int vendorMax
            ? Math.Max(choice.Card.DefaultConcurrency, (vendorMax + choice.Candidates - 1) / choice.Candidates)
            : null;
        return (choice.Card.DeviceId, shared);
    }

    /// <summary> Free slots of a device's pool on this worker (its default cap when no job has used it yet). </summary>
    private int FreeSlots(HardwareDevice device)
    {
        if (!_deviceSlotPools.TryGetValue(device.DeviceId, out var pool))
            return Math.Max(1, device.DefaultConcurrency);
        lock (pool.Lock) return pool.Max - pool.Used;
    }

    /// <summary>
    ///     Lazily creates a slot pool for the given device. Initial capacity
    ///     comes from the master's <paramref name="masterMax"/> hint when
    ///     supplied, falling back to the device's reported
    ///     <see cref="HardwareDevice.DefaultConcurrency"/> for legacy masters.
    ///     If the same device is later asked to honor a larger cap, the pool
    ///     grows to match — never shrinks below the current high-water Max so
    ///     in-flight jobs never lose a reservation.
    /// </summary>
    private DeviceSlotPool GetOrCreateDeviceSlotPool(string deviceId, int? masterMax)
    {
        var pool = _deviceSlotPools.GetOrAdd(deviceId, id =>
        {
            var device = _transcodingService.GetDetectedDevices().FirstOrDefault(d => d.DeviceId == id);
            var capacity = Math.Max(1, masterMax ?? device?.DefaultConcurrency ?? 1);
            return new DeviceSlotPool { Max = capacity };
        });

        if (masterMax.HasValue)
        {
            lock (pool.Lock)
            {
                if (masterMax.Value > pool.Max) pool.Max = masterMax.Value;
            }
        }

        return pool;
    }

    /// <summary> Attempts to claim a slot from the pool. <see langword="false"/> when full. </summary>
    private static bool TryAcquireSlot(DeviceSlotPool pool)
    {
        lock (pool.Lock)
        {
            if (pool.Used >= pool.Max) return false;
            pool.Used++;
            return true;
        }
    }

    /// <summary> Returns a slot to the pool. Idempotent against double-release via the floor. </summary>
    private static void ReleaseSlot(DeviceSlotPool pool)
    {
        lock (pool.Lock)
        {
            if (pool.Used > 0) pool.Used--;
        }
    }

    /******************************************************************
     *  Job Execution
     ******************************************************************/

    /// <summary>
    ///     Runs the full encoding pipeline for a remote job. Per-job state — work
    ///     item, device assignment, cancellation source, slot semaphore — is
    ///     scoped to the supplied <see cref="ActiveRemoteJob"/>; multiple
    ///     instances of this method can run concurrently for different jobs on
    ///     the same node, each owning a different device slot.
    /// </summary>
    /// <param name="active">The active job descriptor including work item, device, and CTS.</param>
    /// <param name="options">Encoder options dictating codec, quality, and hardware settings.</param>
    /// <param name="slotPool">Device slot pool to release the claimed slot back to when the job finishes.</param>
    private async Task ExecuteRemoteJobAsync(ActiveRemoteJob active, EncoderOptions options, DeviceSlotPool slotPool)
    {
        var workItem  = active.Item;
        var masterUrl = ResolveMasterUrl();
        var router    = _routers.For(workItem.Kind);

        // Per-kind option pinning. Video pins HardwareAcceleration / Path so the
        // encode lands on the device family the master picked (resolving local
        // /dev/dri/renderDXXX along the way for VAAPI on hybrid GPUs); music
        // is CPU-only and ignores both fields — pinning either would crash ffmpeg.
        router.PinRemoteEncoderOptions(options, active.CardId, _transcodingService.GetDevicePathForDeviceId);

        var encodingSucceeded = false;
        var shared            = TryReadSharedSentinel(workItem.Id);
        active.SharedOutput   = shared?.OutputPath != null;
        string? encodedPath   = null;
        try
        {
            var tempDir = GetNodeTempDirectory(workItem.Id);
            options.OutputDirectory     = null;
            options.EncodeDirectory     = tempDir;
            options.DeleteOriginalFile  = false;

            Log.Information($"Cluster: Encoding {workItem.FileName} on {active.CardId} — " +
                $"EncodingMode={options.EncodingMode}, MuxStreams={options.MuxStreams}, " +
                $"Is4K={workItem.Is4K}, IsHevc={workItem.IsHevc}, Bitrate={workItem.Bitrate}kbps");

            // Pull the master's integration credentials before every encode so
            // KeepOriginalLanguage lookups and OCR on this worker use the master's
            // Sonarr / Radarr / TVDB / TMDb config, not whatever is cached locally.
            await PullIntegrationsFromMasterAsync(active.Cts.Token);

            // Per-job log buffer + reporter. Each concurrent encode keeps its
            // own buffer and lastLogSend timestamp so cross-job log lines never
            // mix into a single POST.
            var logBuffer   = new ConcurrentQueue<string>();
            var lastLogSend = DateTime.MinValue;

            _transcodingService.SetLogCallback(workItem.Id, async (id, message) =>
            {
                logBuffer.Enqueue(message);

                var now = DateTime.UtcNow;
                if ((now - lastLogSend).TotalSeconds < 2) return;
                lastLogSend = now;

                var lines = new List<string>();
                while (logBuffer.TryDequeue(out var line)) lines.Add(line);
                if (lines.Count == 0 || masterUrl == null) return;

                try
                {
                    var client         = CreateAuthenticatedClient();
                    var progressReport = new JobProgress
                    {
                        JobId       = id,
                        Progress    = workItem.Progress,
                        Phase       = "Encoding",
                        EncoderName = workItem.VideoEncoderName,
                        LogLine     = string.Join("\n", lines)
                    };
                    var content = new StringContent(
                        JsonSerializer.Serialize(progressReport, _jsonOptions),
                        Encoding.UTF8, "application/json");
                    await client.PostAsync($"{masterUrl}/api/cluster/jobs/{id}/progress", content);
                }
                catch { }
            });

            _transcodingService.SetProgressCallback(workItem.Id, async (id, progress) =>
            {
                if (masterUrl == null) return;
                try
                {
                    var client         = CreateAuthenticatedClient();
                    var progressReport = new JobProgress
                    {
                        JobId       = id,
                        Progress    = progress,
                        Phase       = "Encoding",
                        EncoderName = workItem.VideoEncoderName
                    };
                    var content = new StringContent(
                        JsonSerializer.Serialize(progressReport, _jsonOptions),
                        Encoding.UTF8, "application/json");
                    await client.PostAsync($"{masterUrl}/api/cluster/jobs/{id}/progress", content);
                }
                catch { }
            });

            await router.EncodeRemoteAsync(workItem, options, active.Cts.Token);
            // Resolve the main media file only after the encoder has exited. Subtitles and
            // other scratch files can also have [snacks] in their names.
            var expected = Path.Combine(tempDir, Path.GetFileNameWithoutExtension(workItem.FileName) + " [snacks]" + router.ExpectedOutputExtension(options));
            if (File.Exists(expected))
            {
                if (new FileInfo(expected).Length == 0) throw new InvalidDataException("Encoder produced an empty output");
                encodedPath = expected;
            }
            encodingSucceeded = true;
        }
        catch (Exception ex)
        {
            Log.Warning($"Cluster: Remote job encoding failed for {workItem.Id}: {ex.Message}");

            // Tear down per-job state BEFORE reporting failure to master — the
            // master reacts immediately by freeing this slot and dispatching new
            // work. If we report first and clean up after, the next upload can
            // arrive while we still hold the slot.
            ReleaseJobState(workItem.Id, slotPool);

            if (masterUrl != null)
            {
                try
                {
                    var client  = CreateAuthenticatedClient();
                    var failure = new { jobId = workItem.Id, errorMessage = ex.Message };
                    var content = new StringContent(
                        JsonSerializer.Serialize(failure, _jsonOptions),
                        Encoding.UTF8, "application/json");
                    await client.PostAsync($"{masterUrl}/api/cluster/jobs/{workItem.Id}/failed", content);
                }
                catch { }
            }
        }

        // No-savings path: ConvertAsync deletes the output when it isn't smaller
        // than the source. Detect that before reporting completion so the master
        // skips the download phase.
        var noSavings = encodingSucceeded && encodedPath == null;
        if (noSavings)
            Log.Information($"Cluster: Encoding succeeded for {workItem.FileName} but no savings — will notify master to skip download");

        // Shared-storage mode: move the encoded output from the scratch directory
        // to the master's pre-agreed shared location so the master can read it
        // without a download. Tmp-suffix + atomic rename so the master never sees
        // a partial file. A failure here downgrades the job to a failure since
        // the master will be polling an empty path.
        if (encodingSucceeded && !noSavings && shared?.OutputPath is { } sharedTarget)
        {
            try
            {
                var targetDir = Path.GetDirectoryName(sharedTarget);
                if (!string.IsNullOrEmpty(targetDir)) Directory.CreateDirectory(targetDir);

                var tmp = sharedTarget + ".snacks-tmp";
                if (File.Exists(tmp)) File.Delete(tmp);
                File.Move(encodedPath!, tmp);
                if (File.Exists(sharedTarget)) File.Delete(sharedTarget);
                File.Move(tmp, sharedTarget);
                Log.Information($"Cluster: Placed shared output at {sharedTarget}");
            }
            catch (Exception ex)
            {
                Log.Warning($"Cluster: Failed to place shared output for {workItem.FileName}: {ex.Message}");
                encodingSucceeded = false;
                if (masterUrl != null)
                {
                    try
                    {
                        var client  = CreateAuthenticatedClient();
                        var failure = new { jobId = workItem.Id, errorMessage = $"Shared output placement failed: {ex.Message}" };
                        var content = new StringContent(
                            JsonSerializer.Serialize(failure, _jsonOptions),
                            Encoding.UTF8, "application/json");
                        await client.PostAsync($"{masterUrl}/api/cluster/jobs/{workItem.Id}/failed", content);
                    }
                    catch { }
                }
                ReleaseJobState(workItem.Id, slotPool);
            }
        }

        PendingCompletion? pending = null;
        try
        {
            if (encodingSucceeded && !noSavings)
            {
                // Persist before advertising the result. A fast download and DELETE must
                // not race the first disk write and leave a phantom completion behind.
                pending = await PersistCompletedJobAsync(workItem.Id, masterUrl ?? "", selfUrl: null,
                    outputFileName: Path.GetFileName(encodedPath), videoCopy: workItem.OutputUsedVideoCopy ?? false);
                // Zero TransferProgress and set RemoteJobPhase so the UI renders
                // the download bar from 0% instead of flashing Progress=100
                // through the encode-progress field.
                workItem.Progress         = 100;
                workItem.Status           = WorkItemStatus.Downloading;
                workItem.RemoteJobPhase   = "Downloading";
                workItem.TransferProgress = 0;
                _completedJobIds[workItem.Id] = new CompletedOutput(active.SharedOutput ? null : encodedPath, pending);
                await _hubContext.Clients.All.SendAsync("WorkItemUpdated", workItem);
            }
        }
        catch (Exception ex) { Log.Warning(ex, "Cluster: Could not broadcast completion for {JobId}", workItem.Id); }
        finally { ReleaseJobState(workItem.Id, slotPool); }

        // Report completion OUTSIDE the try/catch — encoding succeeded,
        // so even if this POST fails, the output file still exists on disk
        // and the master can discover it via heartbeat or recovery
        if (encodingSucceeded && masterUrl != null)
        {
            for (int attempt = 0; attempt < 10; attempt++)
            {
                if (pending != null && !NeedsNotification(pending)) break;
                try
                {
                    using var client = CreateAuthenticatedClient();
                    var selfUrl = ClusterPeerUrl.Base(Config.UseHttps, ClusterDiscoveryService.GetLocalIpAddress(), _discoveryService.GetListeningPort());
                    var completion = new JobCompletion
                    {
                        JobId          = workItem.Id,
                        Success        = true,
                        NoSavings      = noSavings,
                        VideoCopy      = workItem.OutputUsedVideoCopy ?? false,
                        OutputFileName = workItem.FileName
                    };
                    using var content = new StringContent(
                        JsonSerializer.Serialize(new { completion, nodeBaseUrl = selfUrl, nodeId = Config.NodeId }, _jsonOptions),
                        Encoding.UTF8, "application/json");
                    using var response = await client.PostAsync($"{masterUrl}/api/cluster/jobs/{workItem.Id}/complete", content);
                    response.EnsureSuccessStatusCode();
                    Log.Information($"Cluster: Reported {(noSavings ? "no-savings" : "completion")} for {workItem.FileName} to master");

                    if (pending != null) await AcknowledgeCompletionAsync(pending);
                    break;
                }
                catch (Exception ex)
                {
                    Log.Warning($"Cluster: Failed to report completion (attempt {attempt + 1}): {ex.Message}");
                    if (attempt < 9)
                        await Task.Delay(TimeSpan.FromSeconds(10));
                }
            }

            // Clean up temp files immediately for no-savings jobs since there's nothing to download
            if (noSavings)
            {
                try { await CleanupJobFilesAsync(workItem.Id); }
                catch (Exception ex) { Log.Warning(ex, "Cluster: Cleanup failed for no-savings job {JobId}", workItem.Id); }
            }
        }
    }

    /******************************************************************
     *  Job Cancellation
     ******************************************************************/

    /// <summary>
    ///     Cancels a specific job running on this node. Looks up the per-job
    ///     cancellation source by ID — peer jobs on other slots keep encoding.
    /// </summary>
    /// <param name="jobId">The ID of the job to cancel.</param>
    public void CancelRemoteJob(string jobId)
    {
        if (_activeJobs.TryGetValue(jobId, out var active))
        {
            Log.Information($"Cluster: Cancelling remote job {jobId} on {active.DeviceId}");
            try { active.Cts.Cancel(); } catch { }
        }
    }

    /// <summary>
    ///     Releases all per-job state for a finished or failed encode: removes
    ///     the active-job entry, clears its callbacks on the transcoding
    ///     service, disposes its CTS, and returns its device slot to the pool
    ///     so the next dispatched job for that device can proceed. Idempotent.
    /// </summary>
    private void ReleaseJobState(string jobId, DeviceSlotPool slotPool)
    {
        bool wasActive = _activeJobs.TryRemove(jobId, out var active);
        if (wasActive)
        {
            try { active!.Cts.Dispose(); } catch { }
        }
        _transcodingService.SetProgressCallback(jobId, null);
        _transcodingService.SetLogCallback(jobId, null);

        // Release the device slot ONLY on the call that actually removed the
        // job. ExecuteRemoteJobAsync calls this from both the failure path and
        // the unconditional epilogue — an unconditional ReleaseSlot here would
        // decrement the pool twice per failed encode, silently freeing a slot
        // a CONCURRENT job still holds and letting the master over-dispatch.
        if (wasActive)
            ReleaseSlot(slotPool);
    }

    /******************************************************************
     *  Pending Completions Persistence
     ******************************************************************/

    /// <summary>
    ///     Appends a completed job record to the pending-completions file so the completion
    ///     can be re-reported on every heartbeat until the master acknowledges it.
    /// </summary>
    /// <param name="jobId">The completed job ID to persist.</param>
    /// <param name="masterUrl">The master's base URL, stored for retry requests.</param>
    /// <param name="selfUrl">This node's base URL, included in completion callbacks.</param>
    /// <param name="outputFileName">Output file name (defaults to the active job's source name).</param>
    /// <param name="videoCopy">Whether the encode used <c>-c:v copy</c>; persisted so worker restarts replay the same flag to the master.</param>
    public async Task<PendingCompletion> PersistCompletedJobAsync(string jobId, string masterUrl, string? selfUrl, string? outputFileName = null, bool videoCopy = false)
    {
        var entry = new PendingCompletion
        {
            JobId = jobId, MasterUrl = masterUrl, VideoCopy = videoCopy,
            OutputFileName = outputFileName ?? _activeJobs.GetValueOrDefault(jobId)?.Item.FileName ?? "",
        };
        await _pendingCompletionsLock.WaitAsync();
        try
        {
            var completions = await LoadPendingCompletionsInternalAsync();
            completions[jobId] = entry;
            _awaitingScratch.TryRemove(jobId, out _);
            await SaveCompletionsAsync(completions);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Cluster: Could not persist completed job {JobId}", jobId);
        }
        finally { _pendingCompletionsLock.Release(); }
        return entry;
    }

    // The file is shared by all slots. A restart during one write must not lose other jobs.
    private async Task SaveCompletionsAsync(Dictionary<string, PendingCompletion> completions)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_pendingCompletionsPath)!);
        var temp = _pendingCompletionsPath + ".tmp";
        await File.WriteAllTextAsync(temp, JsonSerializer.Serialize(completions.Values, _jsonOptions));
        File.Move(temp, _pendingCompletionsPath, overwrite: true);
    }

    private bool NeedsNotification(PendingCompletion entry) =>
        _completedJobIds.TryGetValue(entry.JobId, out var output) && output.Receipt is { Acknowledged: false } current
        && current.Timestamp == entry.Timestamp;

    internal async Task AcknowledgeCompletionAsync(PendingCompletion entry)
    {
        await _pendingCompletionsLock.WaitAsync();
        try
        {
            // A delayed POST may finish after cleanup or a new attempt with the same job id.
            if (!_completedJobIds.TryGetValue(entry.JobId, out var output) || output.Receipt is not { } current
                || current.Timestamp != entry.Timestamp || current.Acknowledged) return;
            var completions = await LoadPendingCompletionsInternalAsync();
            if (!completions.TryGetValue(entry.JobId, out var saved) || saved.Timestamp != entry.Timestamp) return;
            saved.Acknowledged = true;
            await SaveCompletionsAsync(completions);
            current.Acknowledged = true;
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Cluster: Could not record acknowledgement for {JobId}", entry.JobId);
        }
        finally { _pendingCompletionsLock.Release(); }
    }

    /// <summary>
    ///     Loads the pending-completions JSON file, returning an empty dictionary if the
    ///     file does not exist or is corrupt. Must be called under <see cref="_pendingCompletionsLock"/>.
    /// </summary>
    /// <returns>A dictionary keyed by job ID.</returns>
    private async Task<Dictionary<string, PendingCompletion>> LoadPendingCompletionsInternalAsync()
    {
        if (File.Exists(_pendingCompletionsPath))
        {
            try
            {
                var json = await File.ReadAllTextAsync(_pendingCompletionsPath);
                var list = JsonSerializer.Deserialize<List<PendingCompletion>>(json, _jsonOptions);
                return list?.ToDictionary(c => c.JobId, c => c) ?? new();
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Could not load persisted pending cluster completions from {Path}", _pendingCompletionsPath);
            }
        }
        return new();
    }

    /// <summary>
    ///     Republish successful encodes still held for the master, including acknowledged transfers.
    ///     Older records name the input, so match its stem and require a single tagged media file.
    ///     A scratch file without a completion record is never evidence of success.
    /// </summary>
    internal async Task RestorePendingOutputsAsync(bool deferredOnly = false)
    {
        await _pendingCompletionsLock.WaitAsync();
        try
        {
            var entries = await LoadPendingCompletionsInternalAsync();
            if (entries.Count == 0) return;
            if (!ScratchAvailable())
            {
                foreach (var entry in entries.Values) HoldForScratch(entry);
                return;
            }
            var stale = new List<string>();
            foreach (var entry in entries.Values)
            {
                if (deferredOnly && (!_awaitingScratch.TryGetValue(entry.JobId, out var held)
                    || held.Receipt.Timestamp != entry.Timestamp)) continue;
                if (_activeJobs.ContainsKey(entry.JobId) || _receivingJobIds.ContainsKey(entry.JobId)) continue;
                try
                {
                    if (FindSavedOutput(entry) is { } output) _completedJobIds[entry.JobId] = output;
                    else stale.Add(entry.JobId);
                    _awaitingScratch.TryRemove(entry.JobId, out _);
                }
                catch (DirectoryNotFoundException)
                {
                    // The mount can disappear between the initial check and the directory read.
                    if (ScratchAvailable()) stale.Add(entry.JobId);
                    else HoldForScratch(entry);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or JsonException or InvalidOperationException)
                {
                    Log.Warning(ex, "Cluster: Could not verify output for {JobId}, keeping its record", entry.JobId);
                }
            }

            if (stale.Count == 0) return;
            foreach (var jobId in stale)
            {
                entries.Remove(jobId);
                _completedJobIds.TryRemove(jobId, out _);
                _awaitingScratch.TryRemove(jobId, out _);
            }
            await SaveCompletionsAsync(entries);
            Log.Information("Cluster: Removed {Count} stale completion records", stale.Count);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warning(ex, "Cluster: Could not save cleaned completion records");
        }
        finally { _pendingCompletionsLock.Release(); }
    }

    private bool ScratchAvailable()
    {
        var root = Config.NodeTempDirectory;
        if (string.IsNullOrWhiteSpace(root)) return true;
        try { return Directory.EnumerateFileSystemEntries(root).Any(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException) { return false; }
    }

    private void HoldForScratch(PendingCompletion entry)
    {
        // Start the grace period when the mount is first found unavailable, regardless of
        // how old the encode is. A subsequent check must not restart the clock.
        if (!_completedJobIds.ContainsKey(entry.JobId))
            _awaitingScratch.TryAdd(entry.JobId, new HeldOutput(entry, ScratchClock.GetTimestamp()));
    }

    private bool WithinScratchGrace(HeldOutput held) =>
        ScratchClock.GetElapsedTime(held.Since) < ClusterFileTransferService.WorkerStorageGrace;

    // Recheck on demand too: a returning disk can beat the next worker heartbeat.
    // An offline volume can keep its receipt until the master confirms abandonment,
    // but it must not keep a downloader retrying 503s for the lifetime of the outage.
    internal async ValueTask<bool> IsAwaitingScratchAsync(string jobId)
    {
        if (!_awaitingScratch.TryGetValue(jobId, out var held)) return false;
        if (!WithinScratchGrace(held) || Directory.Exists(NodeTempPath(jobId)))
            await RestorePendingOutputsAsync(deferredOnly: true);
        return _awaitingScratch.TryGetValue(jobId, out held) && WithinScratchGrace(held);
    }

    private CompletedOutput? FindSavedOutput(PendingCompletion entry)
    {
        var files = new DirectoryInfo(NodeTempPath(entry.JobId)).GetFiles();
        // A shared result lives outside scratch. Its visibility is checked on the master.
        var sentinel = files.FirstOrDefault(f => f.Name == "_shared.json");
        if (sentinel != null && ReadSharedSentinel(sentinel.FullName)?.OutputPath != null)
            return new CompletedOutput(null, entry);

        if (string.IsNullOrWhiteSpace(entry.OutputFileName)) return null;
        var name = Path.GetFileName(entry.OutputFileName);
        var stem = Path.GetFileNameWithoutExtension(name);
        var exact = stem.EndsWith(" [snacks]", StringComparison.Ordinal);
        var matches = files.Where(f => exact ? f.Name == name : Path.GetFileNameWithoutExtension(f.Name) == stem + " [snacks]")
            .Where(f => FileService.VideoExtensions.Contains(f.Extension.TrimStart('.'))
                     || FileService.MusicExtensions.Contains(f.Extension.TrimStart('.')))
            .Take(2).ToArray();
        return matches.Length == 1 && matches[0].Length > 0 ? new CompletedOutput(matches[0].FullName, entry) : null;
    }

    /// <summary>
    ///     Keep acknowledged outputs available until DELETE. If DELETE was lost or a job was
    ///     requeued elsewhere, a positive ownership check lets this worker reclaim it. Silence,
    ///     a legacy endpoint, or a master still recovering never proves abandonment.
    /// </summary>
    public async Task RetryPendingCompletionsAsync()
    {
        // During the grace period an unrelated upload could be on the bare mount point.
        // After it, reconcile a populated disk even if none of the saved folders survived.
        if (!_awaitingScratch.IsEmpty && ScratchAvailable() &&
            _awaitingScratch.Any(pair => !WithinScratchGrace(pair.Value) || Directory.Exists(NodeTempPath(pair.Key))))
            await RestorePendingOutputsAsync(deferredOnly: true);

        // Check ownership even when the disk is missing. Only a verified result can
        // pass NeedsNotification and cause a completion POST.
        var receipts = _completedJobIds.Values.Select(output => output.Receipt)
            .Concat(_awaitingScratch.Values.Select(held => held.Receipt));
        foreach (var completion in receipts)
        {
            var masterUrl = string.IsNullOrWhiteSpace(completion.MasterUrl) ? ResolveMasterUrl() : completion.MasterUrl;
            if (string.IsNullOrEmpty(masterUrl)) continue;
            try
            {
                using var client = CreateAuthenticatedClient();
                client.Timeout = TimeSpan.FromSeconds(10);
                using var probe = await client.GetAsync($"{masterUrl}/api/cluster/jobs/{completion.JobId}");
                if (probe.IsSuccessStatusCode)
                {
                    using var doc = JsonDocument.Parse(await probe.Content.ReadAsStringAsync());
                    var info = doc.RootElement;
                    if (info.TryGetProperty("recovering", out var recovering) && recovering.ValueKind != JsonValueKind.False) continue;
                    if (!info.TryGetProperty("tracked", out var tracked) || tracked.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) continue;
                    if (!tracked.GetBoolean() || (info.TryGetProperty("assignedNodeId", out var owner)
                        && owner.ValueKind == JsonValueKind.String && owner.GetString() != Config.NodeId))
                    {
                        await CleanupJobFilesAsync(completion.JobId, completion);
                        continue;
                    }
                }
                else if (probe.StatusCode != System.Net.HttpStatusCode.NotFound) continue;

                // A 404 may be a pre-lookup master. Only unacknowledged notifications are retried.
                if (!NeedsNotification(completion)) continue;
                var selfUrl = ClusterPeerUrl.Base(Config.UseHttps, ClusterDiscoveryService.GetLocalIpAddress(), _discoveryService.GetListeningPort());
                var payload = new JobCompletion
                {
                    JobId = completion.JobId, Success = true, VideoCopy = completion.VideoCopy,
                    OutputFileName = completion.OutputFileName,
                };
                using var content = new StringContent(
                    JsonSerializer.Serialize(new { completion = payload, nodeBaseUrl = selfUrl, nodeId = Config.NodeId }, _jsonOptions),
                    Encoding.UTF8, "application/json");
                using var response = await client.PostAsync($"{masterUrl}/api/cluster/jobs/{completion.JobId}/complete", content);
                if (response.IsSuccessStatusCode) await AcknowledgeCompletionAsync(completion);
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Cluster: Checking completed job {JobId} failed", completion.JobId);
            }
        }
    }

    /******************************************************************
     *  Temp Directory and File Management
     ******************************************************************/

    /// <summary>
    ///     Information about a shared-storage dispatch read from <c>_shared.json</c>.
    ///     <see cref="OutputPath"/> is the master's chosen final filename — the
    ///     encoder writes to scratch first, then atomically moves to this location.
    /// </summary>
    private sealed record SharedJobInfo(string InputPath, string? OutputPath, string? OutputDirectory);

    /// <summary>
    ///     Reads the <c>_shared.json</c> sentinel for a job, or returns
    ///     <see langword="null"/> if it is absent or malformed. Written by
    ///     <c>ClusterController.RegisterMetadata</c> when the node accepts a
    ///     shared-mode dispatch.
    /// </summary>
    private SharedJobInfo? TryReadSharedSentinel(string jobId)
    {
        try
        {
            var sentinelPath = Path.Combine(NodeTempPath(jobId), "_shared.json");
            return File.Exists(sentinelPath) ? ReadSharedSentinel(sentinelPath) : null;
        }
        catch (Exception ex)
        {
            Log.Warning($"Cluster: Failed to read shared sentinel for {jobId}: {ex.Message}");
            return null;
        }
    }

    private static SharedJobInfo? ReadSharedSentinel(string sentinelPath)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(sentinelPath));
        var root = doc.RootElement;
        string? input  = root.TryGetProperty("inputPath", out var ip)  ? ip.GetString() : null;
        string? output = root.TryGetProperty("outputPath", out var op) ? op.GetString() : null;
        string? dir    = root.TryGetProperty("outputDirectory", out var od) ? od.GetString() : null;
        if (string.IsNullOrEmpty(input)) return null;
        return new SharedJobInfo(input, output, dir);
    }

    /// <summary>
    ///     Returns the temp directory path for a remote job, creating it if it does not
    ///     exist. The job ID is sanitized to prevent path-traversal attacks.
    /// </summary>
    /// <param name="jobId">The job ID to build the temp directory for.</param>
    /// <returns>The absolute path to the temp directory for this job.</returns>
    public string GetNodeTempDirectory(string jobId)
    {
        var dir = NodeTempPath(jobId);
        Directory.CreateDirectory(dir);
        return dir;
    }

    // An ownership check or a repeated DELETE must not recreate a cleaned job folder.
    private string NodeTempPath(string jobId)
    {
        var safeJobId = new string(jobId.Where(c => char.IsLetterOrDigit(c) || c == '-').ToArray());
        if (string.IsNullOrEmpty(safeJobId)) throw new ArgumentException("Invalid job ID");

        var workDir = Environment.GetEnvironmentVariable("SNACKS_WORK_DIR")
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Snacks", "work");
        var baseDir = string.IsNullOrWhiteSpace(Config.NodeTempDirectory)
            ? Path.Combine(workDir, "remote-jobs")
            : Config.NodeTempDirectory;
        return Path.Combine(baseDir, safeJobId);
    }

    /// <summary>
    ///     Only completed, published local media may be downloaded. Looking in the scratch
    ///     directory would expose an active encode, an interrupted encode or a sidecar.
    /// </summary>
    /// <param name="jobId">The job ID to look up the output for.</param>
    /// <returns>The absolute path to the output file, or <see langword="null"/>.</returns>
    public string? GetOutputFileForJob(string jobId) =>
        _completedJobIds.TryGetValue(jobId, out var output) && File.Exists(output.LocalPath) ? output.LocalPath : null;

    /// <summary>
    ///     Deletes all temp files for a completed or cancelled job and clears the
    ///     receiving and completed job ID references if they match.
    /// </summary>
    /// <param name="jobId">The job ID to clean up.</param>
    /// <param name="orphan">For a background ownership check, the exact completion that was checked.</param>
    public async Task CleanupJobFilesAsync(string jobId, PendingCompletion? orphan = null)
    {
        await _pendingCompletionsLock.WaitAsync();
        try
        {
            if (orphan != null && (_activeJobs.ContainsKey(jobId) || _receivingJobIds.ContainsKey(jobId)
                || (_completedJobIds.GetValueOrDefault(jobId)?.Receipt != orphan
                    && _awaitingScratch.GetValueOrDefault(jobId)?.Receipt != orphan))) return;

            var tempDir = NodeTempPath(jobId);
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
            _receivingJobIds.TryRemove(jobId, out _);
            _completedJobIds.TryRemove(jobId, out _);
            _awaitingScratch.TryRemove(jobId, out _);
            RemoveReceiveLock(jobId);
            _transcodingService.RemoveWorkItem(jobId);
            var entries = await LoadPendingCompletionsInternalAsync();
            if (entries.Remove(jobId)) await SaveCompletionsAsync(entries);
        }
        finally { _pendingCompletionsLock.Release(); }
        if (orphan != null)
        {
            Log.Information("Cluster: Reclaimed untracked output for {JobId}", jobId);
            await _hubContext.Clients.All.SendAsync("WorkItemRemoved", jobId);
        }
    }

    /// <summary>
    ///     Clears scratch directories regardless of age, preserving jobs with saved completion records.
    ///     On startup <see cref="AutoScanService"/> uses <see cref="CleanupOldRemoteJobs"/> with a 24-hour limit.
    /// </summary>
    public void CleanupAllRemoteJobs()
    {
        var workDir = Environment.GetEnvironmentVariable("SNACKS_WORK_DIR")
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Snacks", "work");
        var baseDir = string.IsNullOrWhiteSpace(Config.NodeTempDirectory)
            ? Path.Combine(workDir, "remote-jobs")
            : Config.NodeTempDirectory;

        if (!Directory.Exists(baseDir)) return;

        // Load pending completions so we can preserve their output directories
        var pendingJobIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (File.Exists(_pendingCompletionsPath))
        {
            try
            {
                var json = File.ReadAllText(_pendingCompletionsPath);
                var list = JsonSerializer.Deserialize<List<PendingCompletion>>(json, _jsonOptions);
                if (list != null)
                    foreach (var pc in list)
                        pendingJobIds.Add(pc.JobId);
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Could not inspect persisted cluster completions during remote-job cleanup");
            }
        }

        try
        {
            int cleaned = 0;
            int preserved = 0;
            foreach (var dir in Directory.GetDirectories(baseDir))
            {
                var dirName = Path.GetFileName(dir);
                if (pendingJobIds.Contains(dirName))
                {
                    preserved++;
                    continue;
                }

                try
                {
                    Directory.Delete(dir, true);
                    cleaned++;
                }
                catch (IOException ex)
                {
                    Log.Information($"Cluster: Could not delete {dir}: {ex.Message} — trying individual files");
                    foreach (var file in Directory.GetFiles(dir))
                    {
                        try { File.Delete(file); } catch { }
                    }
                }
            }
            if (cleaned > 0)
                Log.Information($"Cluster: Cleaned up {cleaned} orphaned remote job directories");
            if (preserved > 0)
                Log.Information($"Cluster: Preserved {preserved} directories with pending completions");
        }
        catch (Exception ex)
        {
            Log.Warning($"Cluster: Cleanup error: {ex.Message}");
        }
    }

    /// <summary>
    ///     Deletes remote job temp directories that are older than <paramref name="ttlHours"/>
    ///     hours based on last write time.
    /// </summary>
    /// <param name="ttlHours">Directories last written more than this many hours ago are deleted.</param>
    public void CleanupOldRemoteJobs(int ttlHours)
    {
        var workDir = Environment.GetEnvironmentVariable("SNACKS_WORK_DIR")
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Snacks", "work");
        var baseDir = string.IsNullOrWhiteSpace(Config.NodeTempDirectory)
            ? Path.Combine(workDir, "remote-jobs")
            : Config.NodeTempDirectory;

        if (!Directory.Exists(baseDir)) return;

        var cutoff  = DateTime.UtcNow.AddHours(-ttlHours);
        int cleaned = 0;

        foreach (var dir in Directory.GetDirectories(baseDir))
        {
            try
            {
                var dirInfo = new DirectoryInfo(dir);
                if (dirInfo.LastWriteTimeUtc < cutoff && !_completedJobIds.ContainsKey(dirInfo.Name) && !_awaitingScratch.ContainsKey(dirInfo.Name))
                {
                    Directory.Delete(dir, true);
                    cleaned++;
                }
            }
            catch (IOException ex)
            {
                Log.Information($"Cluster: Could not delete {dir}: {ex.Message}");
            }
        }

        if (cleaned > 0)
            Log.Information($"Cluster: Cleaned up {cleaned} remote job directories older than {ttlHours}h");
    }

    /******************************************************************
     *  Private Helpers
     ******************************************************************/

    /// <summary>
    ///     Resolves the master node's base URL from the explicit config value or by
    ///     scanning the shared nodes dictionary for a node with the master role.
    /// </summary>
    /// <returns>The master's base URL with no trailing slash, or <see langword="null"/>.</returns>
    private string? ResolveMasterUrl()
    {
        var masterUrl = Config.MasterUrl?.TrimEnd('/');
        if (!string.IsNullOrEmpty(masterUrl))
            return masterUrl;

        var masterNode = _nodes.Values.FirstOrDefault(n => n.Role == "master");
        return masterNode != null
            ? ClusterPeerUrl.Base(Config.UseHttps, masterNode.IpAddress, masterNode.Port)
            : null;
    }

    /// <summary>
    ///     Creates an <see cref="HttpClient"/> with the cluster shared secret attached as
    ///     the <c>X-Snacks-Secret</c> header and a generous 30-minute timeout.
    /// </summary>
    /// <returns>A configured <see cref="HttpClient"/>.</returns>
    private HttpClient CreateAuthenticatedClient()
    {
        var client = _httpClientFactory.CreateClient();
        client.Timeout = TimeSpan.FromMinutes(30);
        client.DefaultRequestHeaders.Add("X-Snacks-Secret", ClusterAuthFilter.EncodeSecretForHeader(Config.SharedSecret));
        return client;
    }

    /// <summary> UTC timestamp of the last successful integration pull, or <c>null</c> if never synced. </summary>
    public DateTime? LastIntegrationSyncAt { get; private set; }

    /// <summary> Human-readable status of the last pull attempt. </summary>
    public string LastIntegrationSyncStatus { get; private set; } = "Never";

    /// <summary>
    ///     Pulls the master's current integration config and writes it to the local
    ///     <c>integrations.json</c> so original-language lookups and OCR on this worker
    ///     use the master's credentials instead of whatever is cached locally. Called
    ///     immediately before every remote encode, and exposed publicly so the UI can
    ///     trigger an on-demand refresh.
    ///
    ///     <para>On any failure (master unreachable, 403, parse error) the existing
    ///     local config is preserved and the encode continues — a transient pull
    ///     failure must never abort a queued job.</para>
    /// </summary>
    public async Task PullIntegrationsFromMasterAsync(CancellationToken ct)
    {
        var masterUrl = ResolveMasterUrl();
        if (string.IsNullOrEmpty(masterUrl))
        {
            LastIntegrationSyncStatus = "Master URL unresolved";
            return;
        }

        try
        {
            var client     = CreateAuthenticatedClient();
            client.Timeout = TimeSpan.FromSeconds(10);

            using var resp = await client.GetAsync($"{masterUrl}/api/cluster/integrations", ct);
            if (!resp.IsSuccessStatusCode)
            {
                LastIntegrationSyncStatus = $"Failed: HTTP {(int)resp.StatusCode}";
                Log.Warning($"Cluster: Integration pull failed (HTTP {(int)resp.StatusCode}); using cached config.");
                return;
            }

            var json = await resp.Content.ReadAsStringAsync(ct);
            var pulled = JsonSerializer.Deserialize<IntegrationConfig>(json, _jsonOptions);
            if (pulled == null)
            {
                LastIntegrationSyncStatus = "Failed: empty payload";
                Log.Information("Cluster: Integration pull returned empty payload; using cached config.");
                return;
            }

            _integrationService.SaveConfig(pulled);
            LastIntegrationSyncAt     = DateTime.UtcNow;
            LastIntegrationSyncStatus = "OK";
            Log.Information("Cluster: Integration config synced from master.");
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            LastIntegrationSyncStatus = $"Failed: {ex.Message}";
            Log.Warning($"Cluster: Integration pull error ({ex.Message}); using cached config.");
        }
    }
}
