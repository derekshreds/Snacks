using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging;
using Snacks.Data;
using Snacks.Hubs;
using Snacks.Models;
using Snacks.Services.Hardware;
using Snacks.Services.Slots;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace Snacks.Services;

/// <summary>
///     Core transcoding service that manages the in-memory work queue, drives FFmpeg encoding,
///     handles hardware acceleration detection and calibration, and supports cluster integration
///     for distributed encoding across master and worker nodes.
/// </summary>
public class TranscodingService : IDisposable
{
    /// <summary>
    ///     Cancelled when the service is disposed (the host's shutdown, or a test's end). Every scheduler loop honours it,
    ///     including the fire-and-forget ones started by resume, settings and enqueue paths, so no loop outlives the
    ///     service or the database it reads.
    /// </summary>
    private readonly CancellationTokenSource _lifetime = new();

    /// <summary> Stops every scheduler loop at its next check. Running encodes are not killed here. </summary>
    public void Dispose()
    {
        if (_lifetime.IsCancellationRequested) return;
        _lifetime.Cancel();
        WakeScheduler();
        GC.SuppressFinalize(this);
    }

    /// <summary>
    ///     In-memory work items keyed by ID: active jobs, the hydrated pending
    ///     window, and recently finished items. NOT the full queue — pending work
    ///     beyond the window lives only as <see cref="MediaFileStatus.Queued"/> rows
    ///     in the database (see <see cref="SyncQueueWindowAsync"/>).
    /// </summary>
    private readonly ConcurrentDictionary<string, WorkItem> _workItems = new();

    /// <summary>
    ///     Normalized-path → work-item-id index over <see cref="_workItems"/>.
    ///     Duplicate detection used to scan every in-memory item per add — O(n²)
    ///     across a sweep. Maintained exclusively by <see cref="RegisterWorkItem"/> /
    ///     <see cref="UnregisterWorkItem"/>; never mutate <see cref="_workItems"/> directly.
    /// </summary>
    private readonly ConcurrentDictionary<string, string> _pathIndex = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    ///     The scheduler's working window: the hydrated top of the DB pending queue
    ///     (at most <see cref="QueueWindowSize"/> items), sorted by <see cref="CompareQueueOrder"/>.
    /// </summary>
    private readonly List<WorkItem> _workQueue = new();

    /// <summary>
    ///     How many pending rows the scheduler keeps hydrated. Large enough that the
    ///     local scheduler and the cluster dispatcher never starve between syncs,
    ///     small enough that a 500k-row backlog costs no meaningful memory.
    /// </summary>
    internal const int QueueWindowSize = 50;

    /// <summary>1 when the window may be stale relative to the DB (item added/cancelled/prioritized/dispatched).</summary>
    private int _queueWindowDirty = 1;

    /// <summary>Serializes window syncs; concurrent callers coalesce on the dirty flag.</summary>
    private readonly SemaphoreSlim _windowSyncLock = new(1, 1);

    /// <summary>
    ///     Row offset for window rotation. Normally 0 (window = top of the queue).
    ///     When every hydrated item is locally unservable (e.g. 50 consecutive 4K
    ///     items with master-excludes-4K) but the DB holds more pending rows, the
    ///     scheduler advances this by <see cref="QueueWindowSize"/> per pass so deeper
    ///     servable items rotate in instead of starving behind the unservable head.
    /// </summary>
    private int _windowRotationOffset;

    /// <summary>
    ///     When true, the pending order tiebreaker is recency (newest first) instead
    ///     of bitrate. Mirrors <c>EncoderOptions.QueueOrderNewestFirst</c>.
    /// </summary>
    private volatile bool _queueNewestFirst;

    /// <summary>Lock protecting access to <see cref="_workQueue"/>.</summary>
    private readonly object _queueLock = new();

    /// <summary>Fires <see cref="SweepTerminalWorkItems"/> every 5 minutes.</summary>
    private readonly Timer _workItemSweepTimer;

    /// <summary>
    ///     Maximum number of terminal (Completed/Failed/Cancelled/Stopped/NoSavings)
    ///     work items kept in <see cref="_workItems"/>. The queue UI only pages
    ///     through recent history — the permanent record lives in the database
    ///     (<see cref="MediaFile.Status"/> and the encode-history ledger) — so
    ///     anything beyond this is pure memory cost. A 30k-file sweep used to pin
    ///     every finished item (plus its probe) forever, which is how the app
    ///     reached 6+ GB and got OOM-killed on NAS hardware.
    /// </summary>
    private const int TerminalWorkItemCap = 1000;

    private readonly FileService _fileService;
    private readonly FfprobeService _ffprobeService;
    private readonly IHubContext<TranscodingHub> _hubContext;
    private readonly MediaFileRepository _mediaFileRepo;
    private readonly ILogger<TranscodingService>? _log;
    private readonly FfmpegCapabilityService _ffmpegCapabilities;

    /// <summary>Path to the FFmpeg binary, resolved from the <c>FFMPEG_PATH</c> environment variable.</summary>
    private readonly string _ffmpegPath;

    /// <summary>Ensures only one local encoding job runs at a time.</summary>
    private readonly SemaphoreSlim _processingLock = new(1, 1);

    /// <summary>
    ///     Per-job state for an in-flight local encode. Each entry pins a
    ///     work item to the device slot it consumed when scheduling started,
    ///     plus the running ffmpeg <see cref="System.Diagnostics.Process"/>
    ///     and a cancellation source that aborts not just ffmpeg but every
    ///     auxiliary child process the encode has spawned (OCR, sidecar
    ///     extraction, tessdata download).
    /// </summary>
    private sealed class ActiveLocalJob
    {
        public WorkItem                Item     = null!;
        public CancellationTokenSource Cts      = null!;
        public string                  DeviceId = "";
        public Process?                Process;
    }

    /// <summary>
    ///     All in-flight local encodes keyed by work-item ID. Replaces the
    ///     prior single <c>_activeProcess</c>/<c>_activeWorkItem</c> pair so
    ///     the master can run several encodes simultaneously, one per device
    ///     slot.
    /// </summary>
    private readonly ConcurrentDictionary<string, ActiveLocalJob> _activeLocalJobs = new();

    /// <summary>
    ///     Sentinel <see cref="ActiveLocalJob.DeviceId"/> for music encodes. They
    ///     occupy <see cref="_activeLocalJobs"/> so cancel/kill plumbing works
    ///     uniformly, but slot accounting goes through the shared
    ///     <see cref="_slotLedger"/> on the synthetic <c>"music"</c> device id —
    ///     identical to the path workers use, so a queue full of music can't
    ///     starve GPU video and vice versa. Capacity for the master's music
    ///     slot comes from <c>EncoderOptions.Music.MasterMusicConcurrency</c>
    ///     via <c>ClusterService.EffectiveDeviceCapacity</c> (where 0 means
    ///     "never encode music on master"; the ledger refuses every reserve).
    /// </summary>
    private const string MusicDeviceId = "music";

    /// <summary> HEVC MP4 sample entry Apple players require; ffmpeg defaults to hev1. </summary>
    private const string AppleHevcSampleEntry = "hvc1";

    /// <summary> Dolby Vision profile 5 HEVC sample entry (no compatible base layer). </summary>
    private const string DolbyVisionHevcSampleEntry = "dvh1";

    /// <summary> MP4 sample entries that carry a Dolby Vision HEVC stream. </summary>
    private static readonly string[] DolbyVisionSampleEntries =
        [DolbyVisionHevcSampleEntry, "dvhe"];

    /// <summary>
    ///     ffmpeg's MP4 muxer writes the Dolby Vision <c>dvcC</c> / <c>dvvC</c> box only at this
    ///     compliance level; without it a copy silently drops to the base layer. At this level
    ///     the muxer also emits the HEVC config extension and 3D / spherical boxes when a source
    ///     carries them, and none of the audio encoders Snacks emits change behaviour.
    /// </summary>
    private static readonly string[] DolbyVisionMuxerArguments =
        [Mp4SampleEntryOptions.ComplianceOption, Mp4SampleEntryOptions.DolbyVisionComplianceLevel];

    /// <summary>
    ///     Authoritative slot ledger, shared with <see cref="ClusterService"/>.
    ///     Master-local encodes reserve <c>(_localNodeId, deviceId)</c> entries
    ///     here exactly the same way worker dispatches do — one ledger, one
    ///     source of truth, no parallel semaphore that can drift out of sync.
    ///     Set by <see cref="SetSlotLedger"/> from cluster wiring; null only
    ///     in unit tests that don't exercise scheduling.
    /// </summary>
    private SlotLedger? _slotLedger;

    /// <summary>
    ///     The master's NodeId, stamped onto every local ledger reservation
    ///     so heartbeat reconcile and the dispatch loop see master-local jobs
    ///     under the master's row in <c>_nodes</c>. Defaults to a stable
    ///     fallback so non-cluster runs (tests, standalone with cluster off)
    ///     still produce identifiable reservations.
    /// </summary>
    private string _localNodeId = "master-local";

    /// <summary>
    ///     Codecs we've already logged an "auto → CPU software fallback" message
    ///     for in this process. Deduped per codec so a queue full of AV1 files on
    ///     a machine without AV1 hardware doesn't spam one line per job — the user
    ///     gets a single explanation when the first job dispatches to CPU. Resets
    ///     on process restart. Accessed under the scheduler semaphore, so no lock.
    /// </summary>
    private readonly HashSet<string> _loggedAutoCpuFallback = new();

    /// <summary>Lock protecting per-job <see cref="ActiveLocalJob.Process"/> publication.</summary>
    private readonly object _activeLock = new();

    /// <summary>
    ///     Wake signal raced against in-flight task completions inside the
    ///     scheduler's <c>WhenAny</c> waits. Settings changes (per-device cap
    ///     adjustments, enable toggles) trigger a wake so the scheduler
    ///     re-evaluates its dispatch decision immediately instead of
    ///     blocking on the currently running encode to finish first.
    /// </summary>
    private TaskCompletionSource _schedulerWake = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    ///     Signals the scheduler to re-evaluate slot availability now.
    ///     Idempotent — repeated calls before the scheduler observes the
    ///     wake collapse into a single re-check.
    /// </summary>
    private void WakeScheduler()
    {
        var prev = Interlocked.Exchange(
            ref _schedulerWake,
            new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        prev.TrySetResult();
    }

    /// <summary>
    ///     Awaits the next interesting event for the scheduler — either an
    ///     in-flight encode finishing or an explicit wake (settings change).
    ///     Falls back to a short poll when there are no in-flight tasks.
    /// </summary>
    private async Task WaitForSchedulerProgressAsync(List<Task> inflight)
    {
        var wake = _schedulerWake.Task;
        if (inflight.Count == 0)
        {
            await Task.WhenAny(wake, Task.Delay(200));
            return;
        }
        await Task.WhenAny(Task.WhenAny(inflight), wake);
    }

    /// <summary>Whether the local processing loop is paused by user request.</summary>
    private volatile bool _isPaused = false;

    /// <summary>Whether local encoding is suspended so the cluster dispatch loop can handle items instead.</summary>
    private volatile bool _localEncodingPaused = false;

    /// <summary>The encoder options from the most recently started queue run. Used when resuming after unpause.</summary>
    private EncoderOptions? _lastOptions;

    /// <summary>
    ///     Per-job callbacks to forward encoding progress to the master node.
    ///     Keyed by work-item ID so concurrent encodes on a multi-slot worker
    ///     route their progress back to their own job's reporter without
    ///     racing on a shared field.
    /// </summary>
    private readonly ConcurrentDictionary<string, Func<string, int, Task>> _progressCallbacks = new();

    /// <summary>
    ///     Per-job callbacks to forward FFmpeg log lines to the master node.
    ///     Same per-jobId isolation rationale as <see cref="_progressCallbacks"/>.
    /// </summary>
    private readonly ConcurrentDictionary<string, Func<string, string, Task>> _logCallbacks = new();

    /// <summary>Optional callback to cancel a remote job on a cluster node.</summary>
    private Func<string, string, Task>? _remoteJobCanceller;

    /// <summary>Optional async callback for the cluster to check whether a file is already assigned remotely.</summary>
    private Func<string, Task<bool>>? _isRemoteJobChecker;

    /// <summary>Optional predicate to skip items for local processing (e.g. master excludes 4K).</summary>
    private Func<WorkItem, bool>? _shouldSkipLocal;

    /// <summary>
    ///     Optional gate that returns <see langword="true"/> when local encoding is
    ///     allowed by the master's configured schedule window. Wired by
    ///     <see cref="ClusterService"/>; null in standalone/tests means "always allowed".
    /// </summary>
    private Func<bool>? _localScheduleGate;

    /// <summary>
    ///     Optional callback fired immediately after a work item is added to
    ///     the queue. <see cref="ClusterService"/> wires this to its dispatch
    ///     entry point so the cluster dispatcher races the master-local
    ///     scheduler per-item via the queue lock — without it the cluster
    ///     only fires every 2 seconds via its timer, and master-local (which
    ///     wakes synchronously on enqueue) consumes fast jobs (music) before
    ///     the cluster ever sees them.
    /// </summary>
    private Action? _onWorkItemQueued;

    /// <summary>
    ///     Resolves per-device settings for <em>this</em> machine when the
    ///     master is encoding locally. Set by <see cref="ClusterService"/>
    ///     based on <see cref="NodeSettings.DeviceSettings"/> stored under
    ///     the master's own NodeId. <see langword="null"/> ⇒ no overrides;
    ///     every device runs at its detected default concurrency.
    /// </summary>
    private Func<string, (bool Enabled, int? MaxOverride)>? _localDeviceSettingsProvider;

    /// <summary>
    ///     Registers (or clears) the per-device settings provider used by
    ///     the multi-slot scheduler. The scheduler reads the provider on
    ///     <em>every</em> dispatch decision — there's no cached slot pool —
    ///     so a cap raised from 1 to 2 takes effect on the very next
    ///     iteration without leaking phantom tokens. After updating the
    ///     provider, we kick the queue runner so a previously-blocked
    ///     scheduler picks up the new headroom immediately rather than
    ///     waiting for the next event.
    /// </summary>
    public void SetLocalDeviceSettingsProvider(Func<string, (bool Enabled, int? MaxOverride)>? provider)
    {
        _localDeviceSettingsProvider = provider;

        // Wake the running scheduler so it re-evaluates dispatch immediately
        // — without this, raising a cap from 1 → 2 mid-run only takes effect
        // after the currently running encode completes, because the
        // scheduler is parked in WhenAny(inflight).
        WakeScheduler();

        // Also kick off ProcessQueueAsync in case no scheduler is running
        // (queue was idle waiting for an enable). Idempotent — the lock
        // bails early if a scheduler is already alive.
        if (_lastOptions != null && !_isPaused && !_localEncodingPaused)
        {
            _ = Task.Run(async () =>
            {
                try { await ProcessQueueAsync(_lastOptions); }
                catch (Exception ex) { Log.Warning($"ProcessQueueAsync after settings change failed: {ex.Message}"); }
            });
        }
    }

    /// <summary>Local encoding job counters.</summary>
    private int _localCompletedJobs;
    private int _localFailedJobs;

    /// <summary>Number of jobs completed by local encoding.</summary>
    public int LocalCompletedJobs => _localCompletedJobs;

    /// <summary>Number of jobs failed during local encoding.</summary>
    public int LocalFailedJobs => _localFailedJobs;

    /// <summary>Whether the encoding queue is paused by user request.</summary>
    public bool IsPaused => _isPaused;

    /// <summary>
    ///     The update wind-down (<see cref="Updates.UpdateHold"/>): while active the scheduler starts no new encode and
    ///     leaves the queue exactly as it is. Separate from <see cref="IsPaused"/>, which it never changes.
    /// </summary>
    private readonly Updates.UpdateHold _updateHold = new();

    /// <inheritdoc cref="_updateHold"/>
    public Updates.UpdateHold UpdateHold => _updateHold;

    /// <summary> Restarts the scheduler after a lifted wind-down (it idles while the hold lasts; this wakes or starts it). </summary>
    private void ResumeAfterUpdateHold()
    {
        WakeScheduler();
        if (_lastOptions == null || _isPaused || _localEncodingPaused) return;
        _ = Task.Run(async () =>
        {
            try { await ProcessQueueAsync(_lastOptions); }
            catch (Exception ex) { Log.Warning($"Error in ProcessQueueAsync after the update wind-down lifted: {ex.Message}"); }
        });
    }

    /// <summary>
    ///     Pauses or resumes the encoding queue. When resuming, restarts the processing loop
    ///     if <see cref="_lastOptions"/> is available.
    /// </summary>
    /// <param name="paused"> Whether to pause processing. </param>
    public void SetPaused(bool paused)
    {
        _isPaused = paused;
        Log.Information($"Queue {(paused ? "paused" : "resumed")}");

        if (!paused && _lastOptions != null)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await ProcessQueueAsync(_lastOptions);
                }
                catch (Exception ex)
                {
                    Log.Warning($"Error in ProcessQueueAsync: {ex.Message}");
                }
            });
        }
    }

    private readonly NotificationService?        _notificationService;
    private readonly IntegrationService?         _integrationService;
    private readonly SubtitleExtractionService?  _subtitleExtractionService;
    private Func<bool>?                          _externalDispatchGate;
    private Func<ExclusionRules?>?               _exclusionRulesProvider;

    /// <summary>
    ///     Resolves the per-folder <see cref="EncoderOptionsOverride"/> for a given file
    ///     path so the local dispatcher applies the same overrides the auto-scanner used
    ///     when queueing. Wired by <see cref="AutoScanService"/> (avoids the
    ///     TranscodingService ↔ AutoScanService DI cycle). When unset (tests / node mode)
    ///     the global options are used as-is.
    /// </summary>
    private Func<string, EncoderOptionsOverride?>? _folderOverrideResolver;

    /// <summary>
    ///     Installs a predicate that returns <c>true</c> when this instance
    ///     should originate external-facing side effects (webhooks, library rescans).
    ///     Wired by <see cref="ClusterService"/> during its own construction to
    ///     avoid the TranscodingService ↔ ClusterService DI cycle. When unset
    ///     (standalone / tests), external dispatch defaults to enabled.
    /// </summary>
    public void SetExternalDispatchGate(Func<bool> gate) => _externalDispatchGate = gate;

    private bool ShouldDispatchExternal => _externalDispatchGate?.Invoke() ?? true;

    /// <summary>
    ///     Installs a provider for the current library <see cref="ExclusionRules"/> so manual
    ///     adds honor the same filename/size/resolution filters the auto-scanner applies.
    ///     Wired from <see cref="AutoScanService"/> (avoids the TranscodingService ↔ AutoScanService
    ///     DI cycle). When unset (tests / node mode) no exclusions are applied.
    /// </summary>
    public void SetExclusionRulesProvider(Func<ExclusionRules?> provider) =>
        _exclusionRulesProvider = provider;

    private ExclusionRules? GetExclusionRules() => _exclusionRulesProvider?.Invoke();

    /// <summary>
    ///     Installs the folder-override resolver. The local dispatcher uses this in
    ///     <see cref="ProcessQueueAsync"/> to apply per-folder overrides to the per-job
    ///     options clone — without it, a folder configured to encode at a different
    ///     codec / target / language would be queued correctly but encoded under the
    ///     global settings.
    /// </summary>
    public void SetFolderOverrideResolver(Func<string, EncoderOptionsOverride?> resolver) =>
        _folderOverrideResolver = resolver;

    private EncoderOptionsOverride? ResolveFolderOverride(string filePath) =>
        _folderOverrideResolver?.Invoke(filePath);

    /// <summary>
    ///     Resolves the current video policy for a hydrated work item. Both local and
    ///     cluster schedulers call this before slot selection so profile codec/encoder
    ///     requirements participate in routing rather than being applied afterwards.
    /// </summary>
    public VideoPolicyResolution ResolveVideoPolicyForWorkItem(
        WorkItem workItem,
        EncoderOptions globalOptions,
        EncoderOptionsOverride? nodeOverride = null)
    {
        var resolution = VideoPolicyResolver.Resolve(
            globalOptions,
            ResolveFolderOverride(workItem.Path),
            nodeOverride,
            VideoSourceFacts.From(workItem));
        ApplyVideoPlan(workItem, resolution.Plan);
        return resolution;
    }

    private static void ApplyVideoPlan(WorkItem workItem, VideoJobPlan plan)
    {
        workItem.VideoPlan         = plan.Clone();
        workItem.VideoPolicyAction = plan.Action;
        workItem.VideoRuleName     = plan.RuleName;
        workItem.VideoProfileName  = plan.ProfileName;
        workItem.VideoEncoderName  = plan.ExplicitEncoder;
        // A job stopped for a stream keeps saying so until it is dispatched again (dispatch clears it).
        workItem.WaitReason        = plan.BlockingReason
                                     ?? (workItem.WaitReason == StreamPreemption.Reason ? workItem.WaitReason : null);
    }

    /// <summary>
    ///     Initializes the service and eagerly starts hardware acceleration detection in the
    ///     background so that the first queue item does not pay the detection cost.
    /// </summary>
    private readonly EncodeHistoryRepository? _encodeHistoryRepo;

    /// <summary>
    ///     Receiver of on-disk file changes (replace, keep-both output, see <see cref="IMediaFileEvents"/>).
    ///     The no-op <see cref="NullMediaFileEvents"/> unless an optional consumer (the media server)
    ///     registered one. Every raise goes through <see cref="RaiseFileEvent"/>, so a faulty
    ///     consumer can never fail a transcode.
    /// </summary>
    private readonly IMediaFileEvents _mediaFileEvents;

    /// <summary>
    ///     Files a playback currently reads (see <see cref="IPlaybackLeaseRegistry"/>). The no-op
    ///     <see cref="NullPlaybackLeaseRegistry"/> unless the optional media server registered its lease table.
    ///     <see cref="ReplaceOriginalAsync"/> consults it before parking the original; a path that is not leased
    ///     never waits and logs nothing extra.
    /// </summary>
    private readonly IPlaybackLeaseRegistry _playbackLeases;

    /// <summary>
    ///     Priority of batch encodes while playback is active (see <see cref="IBatchProcessPriority"/>). The no-op default does
    ///     nothing; the optional media server lowers batch ffmpeg while it plays. Never changes what is written.
    /// </summary>
    private readonly IBatchProcessPriority _batchPriority;

    /// <summary>
    ///     The master's own (NodeId, Hostname) for stamping local encode-history
    ///     rows. Set by <see cref="ClusterService"/> at startup so the dashboard
    ///     can attribute "encoded on this machine" without depending on
    ///     cluster-mode specifics.
    /// </summary>
    private (string NodeId, string Hostname) _localNodeIdentity = ("local", Environment.MachineName);

    /// <summary> Updates the local-node identity used when stamping encode-history rows. </summary>
    public void SetLocalNodeIdentity(string nodeId, string hostname)
    {
        _localNodeIdentity = (
            string.IsNullOrEmpty(nodeId) ? "local" : nodeId,
            string.IsNullOrEmpty(hostname) ? Environment.MachineName : hostname);
        _localNodeId = _localNodeIdentity.NodeId;
    }

    /// <summary>
    ///     Wires the shared <see cref="SlotLedger"/> so master-local encodes
    ///     reserve through the same store the cluster dispatcher uses. Without
    ///     a ledger (unit tests, early startup), local scheduling falls back
    ///     to the legacy in-process counting via <see cref="_activeLocalJobs"/>.
    /// </summary>
    public void SetSlotLedger(SlotLedger ledger) => _slotLedger = ledger;

    /// <summary>
    ///     Test seam: registers a bare active-job entry so the orphan-reservation
    ///     reaper tests can simulate a running encode without spawning one.
    /// </summary>
    internal void RegisterActiveLocalJobForTest(WorkItem item, string deviceId, Process? process = null)
        => _activeLocalJobs[item.Id] = new ActiveLocalJob
        {
            Item     = item,
            Cts      = new CancellationTokenSource(),
            DeviceId = deviceId,
            Process  = process,
        };

    /// <summary> Test seam: the token of a registered active job (whether a stop cancelled it). </summary>
    internal CancellationToken ActiveLocalJobTokenForTest(string jobId)
        => _activeLocalJobs.TryGetValue(jobId, out var active) ? active.Cts.Token : CancellationToken.None;

    /// <summary>
    ///     Test seam: injects the detected-device list, which production code only
    ///     populates via async hardware detection. Lets scheduler tests reach real
    ///     dispatch decisions (device eligibility, capacity deferral) deterministically.
    ///     Pins the list so the constructor's background detection can't overwrite it.
    /// </summary>
    internal void SetDetectedDevicesForTest(List<HardwareDevice> devices)
    {
        _devicesPinnedForTest = true;
        _detectedDevices = devices;
    }

    /// <summary> See <see cref="SetDetectedDevicesForTest"/>. </summary>
    private volatile bool _devicesPinnedForTest;

    /// <summary> Test seam: current queue-window rotation offset. </summary>
    internal int WindowRotationOffsetForTest => _windowRotationOffset;

    /// <summary>
    ///     Test seam: runs the (private, otherwise fire-and-forget) scheduler loop
    ///     until the token cancels or the loop exits on its own. The token is checked
    ///     at the top of each iteration; the idle wait polls at 200ms when nothing is
    ///     inflight, so cancellation is observed promptly.
    /// </summary>
    internal Task RunSchedulerForTestAsync(EncoderOptions options, CancellationToken cancellationToken)
        => ProcessQueueAsync(options, cancellationToken);

    /// <summary> Live-read accessor for callers that need to reach the ledger via TranscodingService. </summary>
    public SlotLedger? GetSlotLedger() => _slotLedger;

    /// <summary> True if local encoding is suspended (master delegating to workers). </summary>
    public bool IsLocalEncodingPaused => _localEncodingPaused;

    public TranscodingService(
        FileService fileService,
        FfprobeService ffprobeService,
        IHubContext<TranscodingHub> hubContext,
        MediaFileRepository mediaFileRepo,
        NotificationService? notificationService = null,
        IntegrationService? integrationService = null,
        SubtitleExtractionService? subtitleExtractionService = null,
        EncodeHistoryRepository? encodeHistoryRepo = null,
        ILogger<TranscodingService>? logger = null,
        FfmpegCapabilityService? ffmpegCapabilities = null,
        IMediaFileEvents? mediaFileEvents = null,
        IPlaybackLeaseRegistry? playbackLeases = null,
        IBatchProcessPriority? batchPriority = null)
    {
        _fileService               = fileService;
        _ffprobeService            = ffprobeService;
        _hubContext                = hubContext;
        _mediaFileRepo             = mediaFileRepo;
        _notificationService       = notificationService;
        _integrationService        = integrationService;
        if (integrationService != null)
        {
            integrationService.BeginRename = BeginFileWrite;
            integrationService.FileRenamed = MoveRenamedFileRecordAsync;
        }
        _subtitleExtractionService = subtitleExtractionService;
        _encodeHistoryRepo         = encodeHistoryRepo;
        _log                       = logger;
        _ffmpegCapabilities        = ffmpegCapabilities ?? new FfmpegCapabilityService();
        _mediaFileEvents           = mediaFileEvents ?? new NullMediaFileEvents();
        _playbackLeases            = playbackLeases ?? new NullPlaybackLeaseRegistry();
        _batchPriority             = batchPriority ?? NullBatchProcessPriority.Instance;
        _ffmpegPath          = Environment.GetEnvironmentVariable("FFMPEG_PATH") ?? "ffmpeg";

        // The update wind-down: a lifted hold (the update was cancelled) lets the queue carry on at once.
        _updateHold.Changed += active =>
        {
            if (active) WakeScheduler();
            else ResumeAfterUpdateHold();
        };

        // Periodic memory sweep — releases probe data on finished items and caps
        // how many terminal items stay resident. The service is an app-lifetime
        // singleton, so the timer is never disposed.
        _workItemSweepTimer = new Timer(_ => SweepTerminalWorkItems(), null,
            TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(5));

        _ = Task.Run(async () =>
        {
            try
            {
                await DetectHardwareAccelerationAsync();
                // Notify the cluster service so the local node's cached
                // Capabilities.Devices in _nodes catches up with the just-
                // populated _detectedDevices. The capacity resolver reads
                // from _nodes, and without this refresh standalone mode's
                // first encode permanently fails to reserve a slot.
                try { _hardwareDetectedCallback?.Invoke(); }
                catch (Exception ex) { Log.Warning($"HardwareDetected callback error: {ex.Message}"); }
                // Encoder/device capability changes can make an exact profile
                // schedulable. Re-evaluate the queue immediately instead of waiting
                // for an unrelated enqueue or an active job to finish.
                MarkQueueWindowDirty();
                try { _onWorkItemQueued?.Invoke(); } catch { }
                await _hubContext.Clients.All.SendAsync("HardwareDetected", _detectedHardware);
            }
            catch
            {
                // Detection is best-effort; failure here does not block encoding.
            }
        });
    }

    /// <summary>
    ///     Sends a log line to all SignalR clients, forwards it to the master node if this is
    ///     a remote job, and appends it to the per-item log file on disk.
    /// </summary>
    private async Task LogAsync(string workItemId, string message)
    {
        // Any log line is a sign of life — refresh LastUpdatedAt so the watchdog
        // doesn't kill jobs that are emitting output but no formal progress ticks
        // (e.g. crop-detect, OCR pre-pass, hardware-accel probing).
        if (_workItems.TryGetValue(workItemId, out var logItem))
            logItem.Touch();

        await _hubContext.Clients.All.SendAsync("TranscodingLog", workItemId, message);

        if (_logCallbacks.TryGetValue(workItemId, out var logCb))
            _ = logCb(workItemId, message);

        // Log files are named after the source video so they can be matched by eye when browsing the logs directory.
        try
        {
            var logPath = GetLogFilePath(workItemId);
            if (logPath != null)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(logPath)!);
                await File.AppendAllTextAsync(logPath, $"[{DateTime.Now:HH:mm:ss}] {message}\n");
            }
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Could not append the operation log for work item {WorkItemId}", workItemId);
        }
    }

    /// <summary>Returns all persisted log lines for a work item, or an empty list if none exist.</summary>
    /// <param name="workItemId">The work item ID to retrieve logs for.</param>
    public List<string> GetWorkItemLogs(string workItemId)
    {
        var logPath = GetLogFilePath(workItemId);
        if (logPath != null && File.Exists(logPath))
        {
            try { return File.ReadAllLines(logPath).ToList(); }
            catch (Exception ex)
            {
                Log.Warning(ex, "Could not read the operation log for work item {WorkItemId}", workItemId);
            }
        }

        // Fallback: search logs directory by short ID — picks up remote job logs
        // written by ClusterService that aren't in the local _workItems dictionary.
        var shortId = workItemId.Length > 8 ? workItemId[..8] : workItemId;
        var logsDir = Path.Combine(_fileService.GetWorkingDirectory(), "logs");
        if (Directory.Exists(logsDir))
        {
            try
            {
                var match = Directory.GetFiles(logsDir, $"*_{shortId}.log").FirstOrDefault();
                if (match != null)
                    return File.ReadAllLines(match).ToList();
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Could not search persisted operation logs for work item {WorkItemId}", workItemId);
            }
        }

        return new List<string>();
    }

    /// <summary>
    ///     Returns the log file path for a work item, named after the video file for easy browsing.
    ///     Returns <c>null</c> if the work item ID is not found in the dictionary.
    /// </summary>
    private string? GetLogFilePath(string workItemId)
    {
        if (_workItems.TryGetValue(workItemId, out var workItem))
            return BuildLogFilePath(workItemId, workItem.FileName);
        return null;
    }

    /// <summary>
    ///     Builds the log file path from a work item ID and file name. Public so that
    ///     ClusterService can write remote job logs to the same location.
    /// </summary>
    public string BuildLogFilePath(string workItemId, string fileName)
    {
        var logsDir = Path.Combine(_fileService.GetWorkingDirectory(), "logs");
        var safeName = string.Join("_", _fileService.RemoveExtension(fileName).Split(Path.GetInvalidFileNameChars()));
        var shortId = workItemId.Length > 8 ? workItemId[..8] : workItemId;
        return Path.Combine(logsDir, $"{safeName}_{shortId}.log");
    }

    /// <summary>
    ///     Probes a file, checks skip conditions (already target codec, 4K skip, VAAPI limits),
    ///     performs DB change detection, and enqueues the file for encoding if eligible.
    ///     Starts the processing loop in the background.
    /// </summary>
    /// <param name="filePath">Absolute path to the video file.</param>
    /// <param name="options">Encoder options for this job.</param>
    /// <param name="force">When <c>true</c>, bypasses DB status checks — used for explicit user selection.</param>
    /// <param name="forceMux">
    ///     When <c>true</c>, the file was queued by an explicit user action and is treated as
    ///     <see cref="EncodingMode.Hybrid"/> regardless of the global mode: an at-target file
    ///     gets a video-copy mux pass (audio/subs re-applied, container normalized to
    ///     <see cref="EncoderOptions.Format"/>) instead of being skipped; above-target/wrong-codec
    ///     files still re-encode. Only a file with genuinely nothing to do (at target, target codec,
    ///     matching streams, matching container, no filters) is still skipped.
    /// </param>
    /// <returns>The work item ID (may be a previously existing ID if the file was already tracked).</returns>
    public async Task<string> AddFileAsync(string filePath, EncoderOptions options, bool force = false, bool forceMux = false, CancellationToken cancellationToken = default)
    {
        // Don't queue something the encoder will only fail on. Scan-time callers
        // pass files they just enumerated so they exist by definition, but the
        // retry button and other ad-hoc entry points can be called minutes or
        // hours after a file was last seen on disk.
        if (!File.Exists(filePath))
        {
            Log.Information($"AddFile: Skipping {Path.GetFileName(filePath)} — source file no longer exists");
            try { await _mediaFileRepo.RemoveByPathAsync(Path.GetFullPath(filePath)); } catch { }
            return string.Empty;
        }

        // Music files take a much leaner code path — no HDR/4K/HW-accel logic, no
        // per-track audio profiles, no subtitle handling. Dispatch on extension here
        // so the video path below stays unchanged.
        if (_fileService.GetMediaKind(filePath) == MediaKind.Music)
            return await AddMusicFileAsync(filePath, options, force, cancellationToken);

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var fileInfo = new FileInfo(filePath);
            var earlyNormalizedPath = Path.GetFullPath(filePath);

            // Cheap early-outs BEFORE the expensive ffprobe + 15s bitrate sampling.
            // Re-adding an already-processed library used to re-probe every file just
            // to print "already completed" — thousands of sequential ffprobe/ffmpeg
            // spawns against NAS storage for nothing.
            if (FindWorkItemByPath(earlyNormalizedPath) is { Status: WorkItemStatus.Pending
                    or WorkItemStatus.Processing or WorkItemStatus.Uploading
                    or WorkItemStatus.Downloading })
            {
                return string.Empty;
            }

            if (_isRemoteJobChecker != null && await _isRemoteJobChecker(earlyNormalizedPath))
            {
                Log.Information($"Skipping {Path.GetFileName(filePath)}: already active as a remote job");
                return string.Empty;
            }

            // Settled-status early-out, but only when the file is provably unchanged
            // (mtime + size match) — otherwise fall through to the full change-detection
            // logic below, which needs probe data (duration delta). Queued counts as
            // settled here: the queue is the DB now, and an unchanged already-queued
            // row needs no re-probe and no re-add (the in-memory check above only
            // covers rows hydrated into the working window).
            var earlyDbFile = await _mediaFileRepo.GetByPathAsync(earlyNormalizedPath);
            if (!force && earlyDbFile != null
                && earlyDbFile.FileMtime == fileInfo.LastWriteTimeUtc.Ticks
                && earlyDbFile.FileSize == fileInfo.Length
                && earlyDbFile.Status is MediaFileStatus.Failed or MediaFileStatus.Cancelled
                    or MediaFileStatus.Completed or MediaFileStatus.Queued)
            {
                Log.Information($"Skipping {Path.GetFileName(filePath)}: previously {earlyDbFile.Status} (unchanged on disk)");
                return string.Empty;
            }

            var probe = await _ffprobeService.ProbeAsync(filePath, cancellationToken);

            var length = _ffprobeService.GetVideoDuration(probe);
            var isHevc = false;
            string sourceCodec = "unknown";

            foreach (var stream in probe.Streams)
            {
                if (stream.CodecType == "video")
                {
                    isHevc = stream.CodecName == "hevc";
                    sourceCodec = stream.CodecName ?? "unknown";
                    break;
                }
            }

            long totalBitrate = length > 0 ? (long)(fileInfo.Length * 8 / length / 1000) : 0;
            long bitrate = totalBitrate;

            // For files near the target bitrate, measure the actual video-only bitrate
            // with a quick 15s copy pass. Total bitrate includes audio/subs which can
            // inflate the number by 1000-4000kbps and cause bad skip/encode decisions.
            // Only bother for files where audio could tip the decision — within 2x target.
            int effectiveTarget = probe.Streams.Any(s => s.CodecType == "video" && s.Width > 1920)
                ? options.TargetBitrate * Math.Clamp(options.FourKBitrateMultiplier, 2, 8)
                : options.TargetBitrate;
            if (bitrate > 0 && bitrate <= effectiveTarget * 2 && length > 5)
            {
                long videoBitrate = await MeasureVideoBitrateAsync(new WorkItem { Path = filePath, Length = length });
                if (videoBitrate > 0 && videoBitrate <= totalBitrate)
                {
                    Log.Information($"Video bitrate for {_fileService.GetFileName(filePath)}: {videoBitrate}kbps (total was {totalBitrate}kbps)");
                    bitrate = videoBitrate;
                }
                else if (videoBitrate > totalBitrate)
                {
                    Log.Information($"Video bitrate measurement for {_fileService.GetFileName(filePath)} was {videoBitrate}kbps but total is only {totalBitrate}kbps — using total");
                }
            }

            var workItem = new WorkItem
            {
                FileName = _fileService.GetFileName(filePath),
                Path = filePath,
                Size = fileInfo.Length,
                Bitrate = bitrate,
                Length = length,
                IsHevc = isHevc,
                SourceCodec = sourceCodec,
                SourceWidth = probe.Streams.FirstOrDefault(s => s.CodecType == "video")?.Width ?? 0,
                SourceHeight = probe.Streams.FirstOrDefault(s => s.CodecType == "video")?.Height ?? 0,
                SourcePixelFormat = probe.Streams.FirstOrDefault(s => s.CodecType == "video")?.PixFmt,
                SourceIsHdr = FfprobeService.IsHdr(probe),
                Probe = probe,
                Kind = MediaKind.Video,
                ForceMux = forceMux,
            };

            // Don't add items that already meet the requirements.
            var (targetIsHevc, targetIsAv1) = TargetCodecFlags(options);
            bool isAv1 = sourceCodec == "av1";
            // H.264 targets must match the actual source codec — "not HEVC" would
            // misclassify MPEG-2/VC-1/XviD/VP9 sources as already-H.264 and skip them.
            bool isH264 = sourceCodec is "h264" or "avc";
            // A source already in a codec at least as efficient as the target counts as
            // "already at target" — so an AV1 source isn't shrunk into an HEVC target.
            bool alreadyTargetCodec = SourceCodecMeetsTarget(isAv1, isHevc, isH264, targetIsHevc, targetIsAv1);
            bool isHighDef = probe.Streams.Any(s => s.CodecType == "video" && s.Width > 1920);
            workItem.Is4K = isHighDef;

            var videoStream = probe.Streams.FirstOrDefault(s => s.CodecType == "video");
            var normalizedPath = earlyNormalizedPath;

            // Library exclusion rules — shared with the auto-scanner via a provider that
            // AutoScanService wires in StartAsync. Respect `force` so manually re-added
            // files aren't silently dropped when the user asks explicitly.
            if (!force)
            {
                var exclusions = GetExclusionRules();
                if (exclusions != null)
                {
                    string? resolutionLabel = ExclusionRules.ClassifyResolution(
                        videoStream?.Width ?? 0, videoStream?.Height ?? 0);
                    if (exclusions.IsExcluded(
                            Path.GetFileName(normalizedPath),
                            fileInfo.Length,
                            resolutionLabel))
                    {
                        Log.Information($"Excluded by library rules: {workItem.FileName}");
                        return workItem.Id;
                    }
                }
            }

            // Resolve original language eagerly so every skip-ladder predicate sees the same
            // effective keep lists that ConvertVideoAsync would build at encode time. Cached
            // on MediaFile.OriginalLanguage so re-scans avoid re-querying the integration
            // provider, and so WouldSkipUnderOptions / AnalyzeFileAsync can stay in sync.
            // Reuses the row fetched before the probe — nothing else mutates it mid-add.
            var dbFile = earlyDbFile;
            var folderOverride = ResolveFolderOverride(filePath);
            var policy = VideoPolicyResolver.Resolve(
                options,
                folderOverride,
                null,
                VideoSourceFacts.From(probe, fileInfo.Length, bitrate, length));
            workItem.VideoPlan         = policy.Plan.Clone();
            workItem.VideoPolicyAction = policy.Plan.Action;
            workItem.VideoRuleName     = policy.Plan.RuleName;
            workItem.VideoProfileName  = policy.Plan.ProfileName;
            workItem.WaitReason        = policy.Plan.BlockingReason;

            string? originalLanguage = await ResolveOriginalLanguageAsync(filePath, policy.Options, dbFile, cancellationToken);
            var effectiveOptions = WithOriginalLanguageMerged(policy.Options, originalLanguage);
            bool isHdr = FfprobeService.IsHdr(probe);

            // Target codec is profile-dependent. Recompute the legacy ladder inputs after
            // policy resolution so its Simple arm remains unchanged while Advanced profiles
            // do not accidentally inherit the caller's global codec.
            (targetIsHevc, targetIsAv1) = TargetCodecFlags(effectiveOptions);
            alreadyTargetCodec = SourceCodecMeetsTarget(isAv1, isHevc, isH264, targetIsHevc, targetIsAv1);

            async Task MarkSkippedInDb()
            {
                await _mediaFileRepo.UpsertAsync(new MediaFile
                {
                    FilePath = normalizedPath,
                    Directory = Path.GetDirectoryName(normalizedPath) ?? "",
                    FileName = Path.GetFileName(normalizedPath),
                    BaseName = Path.GetFileNameWithoutExtension(normalizedPath),
                    FileSize = fileInfo.Length,
                    Bitrate = bitrate,
                    Codec = sourceCodec,
                    Width = videoStream?.Width ?? 0,
                    Height = videoStream?.Height ?? 0,
                    PixelFormat = videoStream?.PixFmt,
                    Duration = length,
                    IsHevc = isHevc,
                    IsHdr = isHdr,
                    Is4K = isHighDef,
                    Status = MediaFileStatus.Skipped,
                    LastScannedAt = DateTime.UtcNow,
                    FileMtime = fileInfo.LastWriteTimeUtc.Ticks,
                    // Per-track summaries so the Mux re-evaluation on settings save can decide
                    // whether to flip this file back to Unseen without a re-probe.
                    AudioStreams    = MuxStreamSummary.Serialize(ProjectAudioSummaries(probe)),
                    SubtitleStreams = MuxStreamSummary.Serialize(ProjectSubtitleSummaries(probe)),
                    OriginalLanguage = originalLanguage,
                });
            }

            bool advancedBlocked = !string.IsNullOrEmpty(policy.Plan.BlockingReason);
            if (!advancedBlocked && policy.Plan.Action == AdvancedVideoAction.Skip)
            {
                Log.Information($"Skipping {workItem.FileName}: advanced video policy{(policy.Plan.RuleName == null ? "" : $" rule '{policy.Plan.RuleName}'")}");
                await MarkSkippedInDb();
                return workItem.Id;
            }

            bool forceProfileTranscode = advancedBlocked
                                         || policy.Plan.Action == AdvancedVideoAction.TranscodeWithProfile;

            // "Process Item" / "Process Directory" force-mux: evaluate this file as Hybrid
            // even when the global mode is Transcode, so an at-target file gets a video-copy
            // mux pass (audio/subs re-applied, container normalized) instead of being skipped.
            // Above-target / wrong-codec files still re-encode through the normal ladder below.
            // Cloned so the caller's options object isn't mutated.
            // "Tag HEVC as hvc1": an hev1-tagged HEVC source bound for MP4 is queued like a
            // force-mux item, so dispatch runs it as a video-copy mux pass (the copy writes hvc1)
            // instead of skipping it — or, above the target, re-encodes it as usual.
            bool retag = WantsHvc1Retag(effectiveOptions, probe, policy.Plan.Action);
            if (retag && !forceMux && policy.Plan.Action == AdvancedVideoAction.UseSimpleSettings)
            {
                forceMux = true;
                workItem.ForceMux = true;
            }

            if (forceMux && policy.Plan.Action == AdvancedVideoAction.UseSimpleSettings
                         && effectiveOptions.EncodingMode == EncodingMode.Transcode)
            {
                effectiveOptions = effectiveOptions.Clone();
                effectiveOptions.EncodingMode = EncodingMode.Hybrid;
            }

            // Bypass the skip gate only when a non-Transcode mode has actual work to do on
            // this file. A pointless remux of a file that already matches every audio/subtitle
            // setting is never what the user wants. For a force-mux item, a container change
            // (source extension != the configured output Format) or an hev1 → hvc1 retag also
            // counts as work.
            bool hasMuxableWork       = HasMuxableWork(effectiveOptions, probe, filePath);
            bool needsContainerChange = (forceMux || policy.Plan.Action == AdvancedVideoAction.MuxOnly)
                                        && (NeedsContainerChange(effectiveOptions, filePath) || retag);
            bool bypassSkip = (effectiveOptions.EncodingMode != EncodingMode.Transcode && hasMuxableWork)
                              || needsContainerChange;

            // MuxOnly: video is never re-encoded, so a file with no muxable audio/sub work
            // (and, for a force-mux item, no container change) has nothing to do — skip it
            // unconditionally, even if it's above the bitrate target.
            if (effectiveOptions.EncodingMode == EncodingMode.MuxOnly && !hasMuxableWork && !needsContainerChange)
            {
                Log.Information($"Skipping {workItem.FileName}: MuxOnly mode, no audio/subtitle work");
                await MarkSkippedInDb();
                return workItem.Id;
            }

            if (!forceProfileTranscode && effectiveOptions.Skip4K && isHighDef)
            {
                Log.Information($"Skipping {workItem.FileName}: 4K video (Skip 4K enabled)");
                await MarkSkippedInDb();
                return workItem.Id;
            }

            // Label the SOURCE codec (not the target) — a skip can fire because the source is
            // already as efficient as the target (e.g. an AV1 source under an HEVC target).
            string sourceCodecLabel = isAv1 ? "AV1" : isHevc ? "HEVC" : isH264 ? "H.264" : sourceCodec.ToUpperInvariant();
            double skipMultiplier = 1.0 + (Math.Clamp(effectiveOptions.SkipPercentAboveTarget, 0, 100) / 100.0);
            if (!forceProfileTranscode && alreadyTargetCodec && bitrate > 0 && bitrate <= effectiveOptions.TargetBitrate * skipMultiplier && !isHighDef && !bypassSkip)
            {
                Log.Information($"Skipping {workItem.FileName}: already {sourceCodecLabel} at {bitrate}kbps (target {effectiveOptions.TargetBitrate}kbps, skip threshold {skipMultiplier:P0})");
                await MarkSkippedInDb();
                return workItem.Id;
            }

            int fourKMultiplier = Math.Clamp(effectiveOptions.FourKBitrateMultiplier, 2, 8);
            int fourKTarget = effectiveOptions.TargetBitrate * fourKMultiplier;
            if (!forceProfileTranscode && alreadyTargetCodec && isHighDef && bitrate > 0 && bitrate <= fourKTarget * skipMultiplier && !bypassSkip)
            {
                Log.Information($"Skipping {workItem.FileName}: already {sourceCodecLabel} 4K at {bitrate}kbps (4K target {fourKTarget}kbps)");
                await MarkSkippedInDb();
                return workItem.Id;
            }

            // Skip low-bitrate non-HEVC files when using VAAPI CQP — it can't target specific bitrates.
            // Check both explicit VAAPI selection and "auto" (which resolves to VAAPI on Linux NAS).
            bool isVaapiMode = IsVaapiAcceleration(effectiveOptions.HardwareAcceleration) ||
                (effectiveOptions.HardwareAcceleration.Equals("auto", StringComparison.OrdinalIgnoreCase) &&
                    _detectedHardware != null && IsVaapiAcceleration(_detectedHardware));
            if (!forceProfileTranscode && isVaapiMode && ((targetIsHevc && !isHevc) || (targetIsAv1 && !isAv1))
                && bitrate > 0 && bitrate <= effectiveOptions.TargetBitrate && !isHighDef && !bypassSkip)
            {
                Log.Information($"Skipping {workItem.FileName}: VAAPI can't compress {bitrate}kbps {sourceCodecLabel} below target");
                await MarkSkippedInDb();
                return workItem.Id;
            }

            // No-op gate: an HEVC file just above the bitrate ceiling would otherwise fall through
            // to a videoCopy=true encode, and if the audio/sub pipeline has nothing to change either,
            // running ffmpeg just produces a near-identical output. Skip it instead.
            if (!forceProfileTranscode && !bypassSkip && WouldEncodeBeNoOp(
                    effectiveOptions, bitrate, isHevc, videoStream?.Height ?? 0, FfprobeService.IsHdr(probe),
                    ProjectAudioSummaries(probe), ProjectSubtitleSummaries(probe), filePath))
            {
                Log.Information($"Skipping {workItem.FileName}: no work to do (video would copy, no audio/sub changes, no filters)");
                await MarkSkippedInDb();
                return workItem.Id;
            }

            Log.Information($"Queuing {workItem.FileName}: {sourceCodec} {bitrate}kbps {(isHighDef ? "4K" : "HD")}" +
                            (policy.Plan.ProfileName == null ? "" : $" → profile {policy.Plan.ProfileName}"));

            if (FindWorkItemByPath(normalizedPath) is { Status: WorkItemStatus.Pending
                    or WorkItemStatus.Processing or WorkItemStatus.Uploading
                    or WorkItemStatus.Downloading })
            {
                return workItem.Id;
            }

            if (_isRemoteJobChecker != null && await _isRemoteJobChecker(normalizedPath))
            {
                Log.Information($"Skipping {workItem.FileName}: already active as a remote job");
                return workItem.Id;
            }

            if (dbFile != null)
            {
                // Change detection: if the file's size changed significantly or duration differs,
                // it's been replaced with a different file — treat as new.
                // Small changes (metadata edits, remux) are ignored to avoid false positives.
                double sizeDelta = dbFile.FileSize > 0 ? Math.Abs(1.0 - (double)fileInfo.Length / dbFile.FileSize) : 0;
                double durationDelta = dbFile.Duration > 0 && length > 0 ? Math.Abs(dbFile.Duration - length) : 0;
                bool fileChanged = sizeDelta > 0.10 || durationDelta > 30; // >10% size change or >30s duration change

                if (fileChanged)
                {
                    Log.Information($"File changed on disk: {workItem.FileName} (size: {dbFile.FileSize}→{fileInfo.Length}) — resetting");
                    await _mediaFileRepo.ResetFileAsync(normalizedPath);
                }
                else if (!force && dbFile.Status is MediaFileStatus.Failed or MediaFileStatus.Cancelled)
                {
                    Log.Information($"Skipping {workItem.FileName}: previously {dbFile.Status} ({dbFile.FailureCount} failures)");
                    return workItem.Id;
                }
                else if (!force && dbFile.Status is MediaFileStatus.Completed)
                {
                    Log.Information($"Skipping {workItem.FileName}: already completed");
                    return workItem.Id;
                }
            }

            // Force-add must clear any stale in-memory entry so AddFileAsync won't skip it on the duplicate path check.
            if (force)
            {
                var existing = FindWorkItemByPath(normalizedPath);
                if (existing != null)
                    UnregisterWorkItem(existing.Id);
            }

            await _mediaFileRepo.UpsertAsync(new MediaFile
            {
                FilePath = normalizedPath,
                Directory = Path.GetDirectoryName(normalizedPath) ?? "",
                FileName = Path.GetFileName(normalizedPath),
                BaseName = Path.GetFileNameWithoutExtension(normalizedPath),
                FileSize = fileInfo.Length,
                Bitrate = bitrate,
                Codec = sourceCodec,
                Width = videoStream?.Width ?? 0,
                Height = videoStream?.Height ?? 0,
                PixelFormat = videoStream?.PixFmt,
                Duration = length,
                IsHevc = isHevc,
                IsHdr = isHdr,
                Is4K = isHighDef,
                Status = MediaFileStatus.Queued,
                Priority = ResolveFolderOverride(filePath)?.QueuePriority ?? 0,
                ForceMux = forceMux,
                LastScannedAt = DateTime.UtcNow,
                FileMtime = fileInfo.LastWriteTimeUtc.Ticks,
                AudioStreams    = MuxStreamSummary.Serialize(ProjectAudioSummaries(probe)),
                SubtitleStreams = MuxStreamSummary.Serialize(ProjectSubtitleSummaries(probe)),
                OriginalLanguage = originalLanguage,
            });

            // The Queued row IS the queue entry — no WorkItem is parked in memory.
            // The scheduler hydrates the row when it reaches the top of the queue
            // order, so pending items beyond the working window cost nothing.
            MarkQueueWindowDirty();
            await NotifyQueueChangedAsync();

            // Wake the cluster dispatcher in parallel with the local scheduler
            // so workers compete for fast jobs (music) instead of losing every
            // item to the event-driven local loop.
            try { _onWorkItemQueued?.Invoke(); } catch { }

            // Always try to start queue processing — the semaphore ensures only one runs at a time
            _ = Task.Run(async () =>
            {
                try { await ProcessQueueAsync(options); }
                catch (Exception ex) { Log.Warning($"Error in ProcessQueueAsync: {ex.Message}"); }
            });

            return workItem.Id;
        }
        catch (Exception ex)
        {
            throw new Exception($"Failed to add file: {ex.Message}", ex);
        }
    }

    /// <summary>
    ///     Music-aware counterpart to <see cref="AddFileAsync"/>. Probes the file,
    ///     applies the music-specific skip ladder (codec+bitrate match, lossy-to-lossless
    ///     guard), then creates a <see cref="MediaFile"/> row and a <see cref="WorkItem"/>
    ///     tagged with <see cref="MediaKind.Music"/> and queues it. Music jobs reserve the
    ///     synthetic <c>"music"</c> device through the shared <see cref="SlotLedger"/>,
    ///     keeping them off the per-device video pool so a queue of music files can't
    ///     starve a 4K HEVC encode (and vice versa).
    /// </summary>
    private async Task<string> AddMusicFileAsync(
        string filePath, EncoderOptions options, bool force, CancellationToken cancellationToken)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var fileInfo = new FileInfo(filePath);

            // Library exclusion rules — same provider used by the video path (:755).
            // Checked before the probe since music only needs filename + size
            // (resolutionLabel: null skips the video-only resolution rung). Respect
            // `force` so manual re-adds aren't silently dropped.
            if (!force)
            {
                var exclusions = GetExclusionRules();
                if (exclusions != null && exclusions.IsExcluded(
                        Path.GetFileName(filePath), fileInfo.Length, resolutionLabel: null))
                {
                    Log.Information($"Excluded by library rules: {Path.GetFileName(filePath)}");
                    return string.Empty;
                }
            }

            var probe    = await _ffprobeService.ProbeAsync(filePath, cancellationToken);

            double length = 0;
            if (double.TryParse(probe.Format?.Duration, NumberStyles.Float, CultureInfo.InvariantCulture, out var d)) length = d;

            var sourceCodec  = MusicEncoderArgs.GetSourceCodec(probe);
            var sourceKbps   = MusicEncoderArgs.GetSourceBitrateKbps(probe);
            var sourceChans  = MusicEncoderArgs.GetSourceChannels(probe);

            var workItem = new WorkItem
            {
                FileName = _fileService.GetFileName(filePath),
                Path     = filePath,
                Size     = fileInfo.Length,
                Bitrate  = sourceKbps,
                Length   = length,
                Probe    = probe,
                Kind     = MediaKind.Music,
            };

            var music = options.Music;
            var targetEncoder = MusicEncoderArgs.ResolveEncoder(music.Codec);
            bool targetLossless = MusicEncoderArgs.IsLossless(targetEncoder);
            bool sourceLossy    = MusicEncoderArgs.IsLossy(sourceCodec);
            var normalizedPath  = Path.GetFullPath(filePath);

            async Task MarkSkippedInDb(string reason)
            {
                Log.Information($"Skipping {workItem.FileName}: {reason}");
                await _mediaFileRepo.UpsertAsync(new MediaFile
                {
                    FilePath      = normalizedPath,
                    Directory     = Path.GetDirectoryName(normalizedPath) ?? "",
                    FileName      = Path.GetFileName(normalizedPath),
                    BaseName      = Path.GetFileNameWithoutExtension(normalizedPath),
                    FileSize      = fileInfo.Length,
                    Bitrate       = sourceKbps,
                    Codec         = sourceCodec,
                    Duration      = length,
                    Kind          = MediaKind.Music,
                    Status        = MediaFileStatus.Skipped,
                    LastScannedAt = DateTime.UtcNow,
                    FileMtime     = fileInfo.LastWriteTimeUtc.Ticks,
                });
            }

            // Lossy → lossless: re-encoding can't recover quality, so it just bloats files.
            // Always skip with a clear reason; user can force via per-folder override.
            if (sourceLossy && targetLossless && !force)
            {
                await MarkSkippedInDb("lossy-to-lossless avoided (no quality recovery possible)");
                return workItem.Id;
            }

            // Codec + bitrate match — re-encoding lossy → lossy at near-target loses quality
            // without saving meaningful space. Lossless source + lossless target is also a noop.
            if (music.SkipIfAlreadyTargetCodec && !force)
            {
                bool codecMatch = string.Equals(sourceCodec, targetEncoder, StringComparison.OrdinalIgnoreCase)
                    || (sourceCodec.Equals("aac", StringComparison.OrdinalIgnoreCase) && targetEncoder.Equals("aac", StringComparison.OrdinalIgnoreCase))
                    || (sourceCodec.Equals("flac", StringComparison.OrdinalIgnoreCase) && targetEncoder.Equals("flac", StringComparison.OrdinalIgnoreCase));

                if (codecMatch && sourceKbps > 0 && !targetLossless)
                {
                    int tolerance = Math.Max(0, music.BitrateMatchTolerancePct);
                    long lower = music.BitrateKbps * (100L - tolerance) / 100;
                    long upper = music.BitrateKbps * (100L + tolerance) / 100;
                    if (sourceKbps >= lower && sourceKbps <= upper)
                    {
                        await MarkSkippedInDb($"already {sourceCodec} at {sourceKbps}kbps (target {music.BitrateKbps}kbps ±{tolerance}%)");
                        return workItem.Id;
                    }
                }
                else if (codecMatch && targetLossless && string.Equals(sourceCodec, "flac", StringComparison.OrdinalIgnoreCase))
                {
                    await MarkSkippedInDb("already flac (lossless target matches source)");
                    return workItem.Id;
                }
            }

            var dbFile = await _mediaFileRepo.GetByPathAsync(normalizedPath);

            if (FindWorkItemByPath(normalizedPath) is { Status: WorkItemStatus.Pending
                    or WorkItemStatus.Processing or WorkItemStatus.Uploading
                    or WorkItemStatus.Downloading })
            {
                return workItem.Id;
            }

            if (dbFile != null)
            {
                // Change detection mirrors the video path — a >10% size change or
                // >30s duration change means the file was replaced, so reset and
                // start fresh. Without this a corrected re-rip would be skipped
                // because the prior row still says Completed/Failed.
                double sizeDelta     = dbFile.FileSize > 0 ? Math.Abs(1.0 - (double)fileInfo.Length / dbFile.FileSize) : 0;
                double durationDelta = dbFile.Duration > 0 && length > 0 ? Math.Abs(dbFile.Duration - length) : 0;
                bool fileChanged     = sizeDelta > 0.10 || durationDelta > 30;

                if (fileChanged)
                {
                    Log.Information($"Music file changed on disk: {workItem.FileName} (size: {dbFile.FileSize}→{fileInfo.Length}) — resetting");
                    await _mediaFileRepo.ResetFileAsync(normalizedPath);
                }
                else if (!force && dbFile.Status is MediaFileStatus.Cancelled)
                {
                    Log.Information($"Skipping {workItem.FileName}: previously cancelled by user");
                    return workItem.Id;
                }
                else if (!force && dbFile.Status is MediaFileStatus.Failed && dbFile.FailureCount >= 3)
                {
                    // Music encodes are fast and the pipeline is new — give a few retry
                    // attempts before giving up so a transient bug or one-off ffmpeg
                    // hiccup doesn't permanently bench a track. After 3 strikes the user
                    // has to fix something or explicitly force-retry.
                    Log.Warning($"Skipping {workItem.FileName}: failed {dbFile.FailureCount} times — permanent fail");
                    return workItem.Id;
                }
                else if (!force && dbFile.Status is MediaFileStatus.Completed)
                {
                    Log.Information($"Skipping {workItem.FileName}: already completed");
                    return workItem.Id;
                }
                else if (!force && dbFile.Status is MediaFileStatus.Queued)
                {
                    // Already in the DB queue and unchanged on disk — nothing to do.
                    return workItem.Id;
                }
            }

            if (force)
            {
                var existing = FindWorkItemByPath(normalizedPath);
                if (existing != null)
                    UnregisterWorkItem(existing.Id);
            }

            await _mediaFileRepo.UpsertAsync(new MediaFile
            {
                FilePath      = normalizedPath,
                Directory     = Path.GetDirectoryName(normalizedPath) ?? "",
                FileName      = Path.GetFileName(normalizedPath),
                BaseName      = Path.GetFileNameWithoutExtension(normalizedPath),
                FileSize      = fileInfo.Length,
                Bitrate       = sourceKbps,
                Codec         = sourceCodec,
                Duration      = length,
                Kind          = MediaKind.Music,
                Status        = MediaFileStatus.Queued,
                Priority      = ResolveFolderOverride(filePath)?.QueuePriority ?? 0,
                LastScannedAt = DateTime.UtcNow,
                FileMtime     = fileInfo.LastWriteTimeUtc.Ticks,
            });

            Log.Information($"Queuing music {workItem.FileName}: {sourceCodec} {sourceKbps}kbps {sourceChans}ch → {music.Codec} {music.BitrateKbps}kbps");

            // The Queued row IS the queue entry — no WorkItem is parked in memory.
            // The scheduler hydrates the row when it reaches the top of the queue order.
            MarkQueueWindowDirty();
            await NotifyQueueChangedAsync();

            // Wake the cluster dispatcher in parallel with the local scheduler
            // so workers compete for music items instead of losing every one to
            // the event-driven local loop. Music encodes finish in seconds, so
            // master local would otherwise burn through every queued item
            // between the cluster's 2-second timer ticks.
            try { _onWorkItemQueued?.Invoke(); } catch { }

            _ = Task.Run(async () =>
            {
                try { await ProcessQueueAsync(options); }
                catch (Exception ex) { Log.Warning($"Error in ProcessQueueAsync: {ex.Message}"); }
            });

            return workItem.Id;
        }
        catch (Exception ex)
        {
            throw new Exception($"Failed to add music file: {ex.Message}", ex);
        }
    }

    /// <summary>
    ///     Adds all media files (video + music) in a directory to the encoding queue.
    ///     Files are probed sequentially to avoid overwhelming NAS storage.
    ///     Encoding starts as soon as the first file is scanned — no waiting for the full batch.
    /// </summary>
    /// <param name="directoryPath">The directory to scan for media files.</param>
    /// <param name="options">Encoder options to apply to all files.</param>
    /// <param name="recursive">When <c>true</c>, subdirectories are also scanned.</param>
    /// <param name="force">When <c>true</c>, bypasses DB status checks — used for explicit user selection.</param>
    /// <param name="forceMux">When <c>true</c>, files are queued as Hybrid mux passes (see <see cref="AddFileAsync"/>).</param>
    /// <returns>A summary message with the count of files added.</returns>
    public async Task<string> AddDirectoryAsync(string directoryPath, EncoderOptions options, bool recursive = true, bool force = false, bool forceMux = false)
    {
        List<string> directories;
        if (recursive)
        {
            directories = _fileService.RecursivelyFindDirectories(directoryPath);
        }
        else
        {
            directories = new List<string> { directoryPath };
        }
        var mediaFiles = _fileService.GetAllMediaFiles(directories);

        // Probe files sequentially to avoid overwhelming NAS storage.
        // Each file triggers queue processing via AddFileAsync, so encoding
        // starts as soon as the first file is scanned — no waiting for the full scan.
        int addedCount = 0;
        foreach (var (file, _) in mediaFiles)
        {
            try
            {
                await AddFileAsync(file, options, force, forceMux);
                addedCount++;
            }
            catch (Exception ex) { Log.Warning($"Failed to add {file}: {ex.Message}"); }
        }

        return $"Added {addedCount} files from directory";
    }

    /// <summary>
    ///     Dry-run analysis of a directory: probes each video file and predicts whether it would
    ///     be queued, mux-passed, copied, or skipped under the given options, without touching
    ///     the database or queue. Decision logic mirrors <see cref="AddFileAsync"/>; keep in sync
    ///     when skip rules change. Skips the 15s video-only bitrate remeasurement, so files just
    ///     above the skip ceiling are flagged <see cref="FileAnalysisResult.Borderline"/> — the
    ///     real run may decide differently once the accurate video-only bitrate is known.
    /// </summary>
    /// <param name="directoryPath">Directory to scan.</param>
    /// <param name="options">Encoder options used for the prediction.</param>
    /// <param name="recursive">When <see langword="true"/>, subdirectories are included.</param>
    /// <param name="cancellationToken">Token to abort a long-running analysis.</param>
    /// <param name="progress">
    ///     Optional per-file progress callback <c>(processed, total)</c>. Invoked from
    ///     worker threads; total is reported once up front as <c>(0, total)</c>.
    /// </param>
    public async Task<List<FileAnalysisResult>> AnalyzeDirectoryAsync(
        string directoryPath, EncoderOptions options, bool recursive = true,
        CancellationToken cancellationToken = default, Action<int, int>? progress = null)
    {
        var directories = recursive
            ? _fileService.RecursivelyFindDirectories(directoryPath)
            : new List<string> { directoryPath };
        var mediaFiles = _fileService.GetAllMediaFiles(directories);
        progress?.Invoke(0, mediaFiles.Count);

        // Bounded parallelism: DB-cached files resolve in microseconds, but stale
        // ones cost an ffprobe each. A whole-library dry run used to walk them one
        // at a time inside a single HTTP request, which is why it timed out on
        // 30k-file libraries. Kept modest so a NAS isn't saturated with probes.
        var parallelism = Math.Clamp(Environment.ProcessorCount / 2, 2, 8);
        var results = new FileAnalysisResult[mediaFiles.Count];
        int processed = 0;
        await Parallel.ForEachAsync(
            Enumerable.Range(0, mediaFiles.Count),
            new ParallelOptions { MaxDegreeOfParallelism = parallelism, CancellationToken = cancellationToken },
            async (i, token) =>
            {
                var (file, kind) = mediaFiles[i];
                results[i] = kind == MediaKind.Music
                    ? await AnalyzeMusicFileAsync(file, options, token)
                    : await AnalyzeFileAsync(file, options, token);
                progress?.Invoke(Interlocked.Increment(ref processed), mediaFiles.Count);
            });
        return results.ToList();
    }

    /// <summary>
    ///     Music dry-run prediction. Mirrors the skip ladder in
    ///     <c>AddMusicFileAsync</c> so the analyze modal sees the same outcome the
    ///     real run would produce. Lossy → lossless and codec+bitrate matches are
    ///     surfaced as <c>Skip</c>; everything else is <c>Queue</c>.
    /// </summary>
    private async Task<FileAnalysisResult> AnalyzeMusicFileAsync(string filePath, EncoderOptions options, CancellationToken cancellationToken)
    {
        var result = new FileAnalysisResult
        {
            FilePath = filePath,
            FileName = _fileService.GetFileName(filePath),
        };

        try
        {
            var fileInfo = new FileInfo(filePath);
            result.SizeBytes = fileInfo.Length;

            // Library exclusion rules — mirrors the rung in AddMusicFileAsync so the
            // analyze modal sees the same outcome the real run would produce.
            var exclusions = GetExclusionRules();
            if (exclusions != null && exclusions.IsExcluded(
                    Path.GetFileName(filePath), fileInfo.Length, resolutionLabel: null))
            {
                result.Decision = "Excluded";
                result.Reason   = "Excluded by library rules.";
                return result;
            }

            var probe = await _ffprobeService.ProbeAsync(filePath, cancellationToken);
            double length = 0;
            if (double.TryParse(probe.Format?.Duration, NumberStyles.Float, CultureInfo.InvariantCulture, out var d)) length = d;

            result.Duration    = length;
            result.Codec       = MusicEncoderArgs.GetSourceCodec(probe);
            result.BitrateKbps = MusicEncoderArgs.GetSourceBitrateKbps(probe);

            var music         = options.Music;
            var targetEncoder = MusicEncoderArgs.ResolveEncoder(music.Codec);
            bool targetLossless = MusicEncoderArgs.IsLossless(targetEncoder);
            bool sourceLossy    = MusicEncoderArgs.IsLossy(result.Codec);

            if (sourceLossy && targetLossless)
            {
                result.Decision = "Skip";
                result.Reason   = "lossy → lossless avoided (no quality recovery)";
                return result;
            }

            bool codecMatch = string.Equals(result.Codec, targetEncoder, StringComparison.OrdinalIgnoreCase);
            if (music.SkipIfAlreadyTargetCodec && codecMatch)
            {
                if (targetLossless)
                {
                    result.Decision = "Skip";
                    result.Reason   = "already in target lossless codec";
                    return result;
                }
                if (result.BitrateKbps > 0)
                {
                    int tolerance = Math.Max(0, music.BitrateMatchTolerancePct);
                    long lower = music.BitrateKbps * (100L - tolerance) / 100;
                    long upper = music.BitrateKbps * (100L + tolerance) / 100;
                    if (result.BitrateKbps >= lower && result.BitrateKbps <= upper)
                    {
                        result.Decision = "Skip";
                        result.Reason   = $"already {result.Codec} at {result.BitrateKbps}kbps (target {music.BitrateKbps}±{tolerance}%)";
                        return result;
                    }
                }
            }

            result.Decision         = "Queue";
            result.Reason           = $"transcode → {music.Codec} {music.BitrateKbps}kbps";
            result.EncodeTargetKbps = music.BitrateKbps;
            return result;
        }
        catch (Exception ex)
        {
            result.Decision = "Error";
            result.Reason   = ex.Message;
            return result;
        }
    }

    /// <summary>
    ///     Predicts what would happen to a single file under <paramref name="options"/>. Never
    ///     writes to the DB, never queues work. Returns a result with <c>Decision = "Error"</c>
    ///     when probing fails rather than throwing.
    /// </summary>
    private async Task<FileAnalysisResult> AnalyzeFileAsync(string filePath, EncoderOptions options, CancellationToken cancellationToken)
    {
        var result = new FileAnalysisResult
        {
            FilePath = filePath,
            FileName = _fileService.GetFileName(filePath),
        };

        try
        {
            var fileInfo = new FileInfo(filePath);
            result.SizeBytes = fileInfo.Length;

            var normalizedPath = Path.GetFullPath(filePath);
            var dbFile = await _mediaFileRepo.GetByPathAsync(normalizedPath);

            // Reuse cached probe data when the file on disk hasn't moved much since the DB
            // record was written. Same change-detection thresholds AddFileAsync uses (>10%
            // size delta or >30s duration delta = treat as a different file). Avoids an
            // expensive ffprobe on every file in large libraries.
            bool dbFresh = false;
            if (dbFile != null && dbFile.FileSize > 0 && !string.IsNullOrEmpty(dbFile.Codec))
            {
                double sizeDelta = Math.Abs(1.0 - (double)fileInfo.Length / dbFile.FileSize);
                bool mtimeMatches = dbFile.FileMtime == fileInfo.LastWriteTimeUtc.Ticks;
                dbFresh = mtimeMatches && sizeDelta <= 0.10;
            }

            string sourceCodec;
            long bitrate;
            int width, height;
            double length;
            bool isHevc, isAv1;
            ProbeResult? probe = null;
            string? pixelFormat = null;

            if (dbFresh)
            {
                sourceCodec = dbFile!.Codec;
                bitrate = dbFile.Bitrate;
                width = dbFile.Width;
                height = dbFile.Height;
                length = dbFile.Duration;
                isHevc = dbFile.IsHevc;
                isAv1 = string.Equals(sourceCodec, "av1", StringComparison.OrdinalIgnoreCase);
                pixelFormat = dbFile.PixelFormat;
            }
            else
            {
                probe = await _ffprobeService.ProbeAsync(filePath, cancellationToken);
                length = _ffprobeService.GetVideoDuration(probe);
                var videoStream = probe.Streams.FirstOrDefault(s => s.CodecType == "video");
                sourceCodec = videoStream?.CodecName ?? "unknown";
                isHevc = sourceCodec == "hevc";
                isAv1 = sourceCodec == "av1";
                width = videoStream?.Width ?? 0;
                height = videoStream?.Height ?? 0;
                pixelFormat = videoStream?.PixFmt;

                // Match AddFileAsync: start with file-size÷duration (total bitrate including
                // audio/subs), then re-measure video-only via the same 15s copy pass when the
                // total is within 2× the effective target. Without this, a file with chunky
                // audio inflates the analyze bitrate, predicting Queue when AddFileAsync would
                // re-measure to a lower video-only number and Skip.
                long totalBitrate = length > 0 ? (long)(fileInfo.Length * 8 / length / 1000) : 0;
                bitrate = totalBitrate;
                int analyzeFourK = options.TargetBitrate * Math.Clamp(options.FourKBitrateMultiplier, 2, 8);
                int analyzeEffectiveTarget = (videoStream?.Width ?? 0) > 1920
                    ? analyzeFourK
                    : options.TargetBitrate;
                if (bitrate > 0 && bitrate <= analyzeEffectiveTarget * 2 && length > 5)
                {
                    long videoBitrate = await MeasureVideoBitrateAsync(
                        new WorkItem { Path = filePath, Length = length });
                    if (videoBitrate > 0 && videoBitrate <= totalBitrate)
                        bitrate = videoBitrate;
                }
            }

            result.Codec = sourceCodec;
            result.BitrateKbps = bitrate;
            result.Width = width;
            result.Height = height;
            result.Duration = length;

            bool sourceHdr = probe != null ? FfprobeService.IsHdr(probe) : dbFile?.IsHdr ?? false;
            // Use the same projection as scan/re-evaluation/dispatch so derived
            // bit depth, codec aliases, resolution classes, HDR, and unknown-value
            // semantics cannot drift in Analyze mode.
            var sourceFacts = probe != null
                ? VideoSourceFacts.From(probe, fileInfo.Length, bitrate, length)
                : VideoSourceFacts.From(dbFile!);
            var policy = VideoPolicyResolver.Resolve(
                options,
                ResolveFolderOverride(filePath),
                null,
                sourceFacts);
            options = policy.Options;
            result.VideoPolicyAction = policy.Plan.Action;
            result.MatchedRule        = policy.Plan.RuleName;
            result.SelectedProfile    = policy.Plan.ProfileName;
            result.VideoPlanWarnings  = new List<string>(policy.Plan.Warnings);
            result.VideoPlanSummary   = DescribeVideoPlan(policy.Plan, options);

            // Resolve original language up front so the skip ladder predicts using the same
            // effective keep lists ConvertVideoAsync would use. Reads the cached value when
            // the row already has one (eg. AddFileAsync ran earlier), otherwise hits the
            // configured integration provider live. Falls back to no-merge on failure.
            string? originalLanguage = await ResolveOriginalLanguageAsync(filePath, options, dbFile, cancellationToken);
            // Persist any newly resolved value so subsequent re-evals / scans / dispatches are
            // cache hits — every place that resolves the language should update the row, so the
            // value ends up consistent across analyze, scan, and dispatch.
            if (!string.IsNullOrEmpty(originalLanguage)
                && dbFile != null
                && !string.Equals(dbFile.OriginalLanguage, originalLanguage, StringComparison.OrdinalIgnoreCase))
            {
                dbFile.OriginalLanguage = originalLanguage;
                try { await _mediaFileRepo.UpsertAsync(dbFile); }
                catch { /* analyze is a dry-run; a DB blip here doesn't change the verdict */ }
            }
            options = WithOriginalLanguageMerged(options, originalLanguage);

            var (targetIsHevc, targetIsAv1) = TargetCodecFlags(options);
            // Match the actual source codec for H.264 targets — see AddFileAsync.
            bool isH264 = sourceCodec.Equals("h264", StringComparison.OrdinalIgnoreCase)
                       || sourceCodec.Equals("avc", StringComparison.OrdinalIgnoreCase);
            // A source already in a codec at least as efficient as the target counts as
            // "already at target" — so an AV1 source isn't shrunk into an HEVC target.
            bool alreadyTargetCodec = SourceCodecMeetsTarget(isAv1, isHevc, isH264, targetIsHevc, targetIsAv1);
            bool isHighDef = width > 1920;
            result.Is4K = isHighDef;

            string targetCodecLabel = targetIsAv1 ? "AV1" : (targetIsHevc ? "HEVC" : "H.264");
            // Label the SOURCE codec in skip reasons — a skip can fire because the source is
            // already as efficient as the target (e.g. "Already AV1" under an HEVC target).
            string sourceCodecLabel = isAv1 ? "AV1" : isHevc ? "HEVC" : isH264 ? "H.264" : sourceCodec.ToUpperInvariant();

            // Borderline = real run's remeasured video-only bitrate could flip Queue/Skip.
            // Window: 30% above the applicable ceiling — wider flagged nearly every file.
            double skipMultiplier = 1.0 + (Math.Clamp(options.SkipPercentAboveTarget, 0, 100) / 100.0);
            int fourKMultiplier = Math.Clamp(options.FourKBitrateMultiplier, 2, 8);
            int fourKTarget = options.TargetBitrate * fourKMultiplier;
            int borderlineCeiling = isHighDef ? fourKTarget : options.TargetBitrate;
            borderlineCeiling = (int)(borderlineCeiling * skipMultiplier);
            result.Borderline = alreadyTargetCodec && bitrate > borderlineCeiling
                && bitrate <= borderlineCeiling * 1.3 && length > 5;

            // Library exclusion rules — same provider used by AddFileAsync. Mirrors the
            // non-forced path; analyze never has `force` because it's a preview.
            var exclusions = GetExclusionRules();
            if (exclusions != null)
            {
                string? resolutionLabel = ExclusionRules.ClassifyResolution(width, height);
                if (exclusions.IsExcluded(Path.GetFileName(normalizedPath), fileInfo.Length, resolutionLabel))
                {
                    result.Decision = "Excluded";
                    result.Reason  = "Excluded by library rules.";
                    return result;
                }
            }

            // DB status: split the AddFileAsync "previously failed/cancelled/completed" lump
            // into distinct decisions so the UI can group them on separate filter tabs.
            // Skipped status is not terminal — it gets re-evaluated under current options below.
            if (dbFile != null && dbFresh)
            {
                if (dbFile.Status == MediaFileStatus.Completed)
                {
                    result.Decision = "AlreadyCompleted";
                    result.Reason   = "Already encoded in a previous run.";
                    return result;
                }
                if (dbFile.Status == MediaFileStatus.Failed)
                {
                    result.Decision = "AlreadyFailed";
                    result.Reason   = $"Previous run failed ({dbFile.FailureCount} attempt{(dbFile.FailureCount == 1 ? "" : "s")}).";
                    return result;
                }
                if (dbFile.Status == MediaFileStatus.Cancelled)
                {
                    result.Decision = "AlreadyCancelled";
                    result.Reason   = "Cancelled in a previous run.";
                    return result;
                }
            }

            if (!string.IsNullOrEmpty(policy.Plan.BlockingReason))
            {
                result.Decision = "Queue";
                result.Reason = $"Waiting for valid advanced video settings: {policy.Plan.BlockingReason}";
                return result;
            }
            if (policy.Plan.Action == AdvancedVideoAction.Skip)
            {
                result.Decision = "Skip";
                result.Reason = policy.Plan.RuleName == null
                    ? "Skipped by the advanced video default action."
                    : $"Skipped by advanced video rule '{policy.Plan.RuleName}'.";
                return result;
            }

            bool forceProfileTranscode = policy.Plan.Action == AdvancedVideoAction.TranscodeWithProfile;

            // EncodingMode/MuxStreams gates — must precede the bitrate/codec ladder so a
            // Hybrid+muxable file shows as Mux instead of Skip. We need stream summaries to
            // answer HasMuxableWork; build them from probe (or from the cached DB blob when
            // we skipped the probe).
            IReadOnlyList<AudioStreamSummary> audioStreams;
            IReadOnlyList<SubtitleStreamSummary> subtitleStreams;
            if (probe != null)
            {
                audioStreams    = ProjectAudioSummaries(probe);
                subtitleStreams = ProjectSubtitleSummaries(probe);
            }
            else
            {
                audioStreams    = MuxStreamSummary.DeserializeAudio(dbFile?.AudioStreams);
                subtitleStreams = MuxStreamSummary.DeserializeSubtitle(dbFile?.SubtitleStreams);
            }
            bool hasMuxableWork = HasMuxableWork(options, audioStreams, subtitleStreams, filePath);
            // An hev1 → hvc1 retag is queued like a force-mux item (see AddFileAsync); it needs the
            // probe, so a DB-only analysis cannot see it.
            bool retag = WantsHvc1Retag(options, probe, policy.Plan.Action);
            bool advancedMuxContainerWork = (policy.Plan.Action == AdvancedVideoAction.MuxOnly
                                             && NeedsContainerChange(options, filePath))
                                            || retag;
            bool bypassSkip = (options.EncodingMode != EncodingMode.Transcode || retag)
                              && (hasMuxableWork || advancedMuxContainerWork);

            if (options.EncodingMode == EncodingMode.MuxOnly && !hasMuxableWork && !advancedMuxContainerWork)
            {
                result.Decision = "Skip";
                result.Reason   = "MuxOnly mode and no container, audio, or subtitle work to do.";
                return result;
            }

            if (!forceProfileTranscode && options.Skip4K && isHighDef)
            {
                result.Decision = "Skip";
                result.Reason   = $"4K video ({width}×{height}) — Skip 4K enabled.";
                return result;
            }

            string tolLabel = options.SkipPercentAboveTarget > 0
                ? $" (target {options.TargetBitrate} + {options.SkipPercentAboveTarget}% tolerance)"
                : $" (target {options.TargetBitrate}kbps)";
            int skipCeilingHd = (int)(options.TargetBitrate * skipMultiplier);
            int skipCeiling4K = (int)(fourKTarget * skipMultiplier);

            if (!forceProfileTranscode && alreadyTargetCodec && bitrate > 0 && bitrate <= skipCeilingHd && !isHighDef && !bypassSkip)
            {
                result.Decision = "Skip";
                result.Reason   = $"Already {sourceCodecLabel} · {bitrate}kbps ≤ {skipCeilingHd}kbps{tolLabel}.";
                return result;
            }

            if (!forceProfileTranscode && alreadyTargetCodec && isHighDef && bitrate > 0 && bitrate <= skipCeiling4K && !bypassSkip)
            {
                result.Decision = "Skip";
                result.Reason   = $"Already {sourceCodecLabel} 4K · {bitrate}kbps ≤ {skipCeiling4K}kbps (4K target {fourKTarget}kbps).";
                return result;
            }

            bool isVaapiMode = IsVaapiAcceleration(options.HardwareAcceleration) ||
                (options.HardwareAcceleration.Equals("auto", StringComparison.OrdinalIgnoreCase) &&
                 _detectedHardware != null && IsVaapiAcceleration(_detectedHardware));
            if (!forceProfileTranscode && isVaapiMode && ((targetIsHevc && !isHevc) || (targetIsAv1 && !isAv1))
                && bitrate > 0 && bitrate <= options.TargetBitrate && !isHighDef && !bypassSkip)
            {
                result.Decision = "Skip";
                result.Reason   = $"VAAPI can't compress {bitrate}kbps {sourceCodecLabel} below {options.TargetBitrate}kbps target.";
                return result;
            }

            // No-op gate (mirrors AddFileAsync). Prefer the live probe's HDR signal when we
            // have one; fall back to the cached MediaFile.IsHdr that AddFileAsync persisted on
            // its last full probe. Without the cached read, the dbFresh branch would silently
            // treat HDR sources as SDR — a tonemap-on user would see analyze report Skip while
            // AddFileAsync would queue for transcode (active filter forces re-encode).
            int sourceHeight = height;
            bool isHdr = sourceHdr;
            if (!forceProfileTranscode && !bypassSkip && WouldEncodeBeNoOp(options, bitrate, isHevc, sourceHeight, isHdr, audioStreams, subtitleStreams, filePath))
            {
                result.Decision = "Skip";
                result.Reason   = $"Already {sourceCodecLabel} at {bitrate}kbps · no audio/subtitle changes · no filters — nothing to do.";
                return result;
            }

            if (forceProfileTranscode)
            {
                result.Decision = "Queue";
                result.EncodeTargetKbps = policy.Plan.Profile?.RateControl.Mode == VideoRateControlMode.Bitrate
                    ? policy.Plan.Profile.RateControl.TargetKbps
                    : 0;
                result.Reason = $"Advanced profile '{policy.Plan.ProfileName}' forces video re-encoding. {result.VideoPlanSummary}";
                return result;
            }

            // The skip ladder cleared — predict what the encode pass actually does. When the
            // mode is Hybrid/MuxOnly and the file qualifies for a mux pass (already-target or
            // MuxOnly), the encoder runs with -c:v copy. Otherwise replicate CalculateBitrates.
            bool meetsBitrateTarget = alreadyTargetCodec && bitrate > 0
                && bitrate <= (isHighDef ? skipCeiling4K : skipCeilingHd);
            bool isMuxPass = (options.EncodingMode != EncodingMode.Transcode || retag)
                && (hasMuxableWork || advancedMuxContainerWork)
                && (options.EncodingMode == EncodingMode.MuxOnly || meetsBitrateTarget);
            if (isMuxPass)
            {
                result.EncodeTargetKbps = 0;
                result.Decision = "Mux";
                result.Reason   = retag && !hasMuxableWork
                    ? $"Retag · HEVC {bitrate}kbps tagged hev1 → hvc1 for Apple devices — copy video and audio."
                    : options.EncodingMode == EncodingMode.MuxOnly
                    ? $"MuxOnly · {targetCodecLabel} {bitrate}kbps — copy video, apply container/audio/subtitle work."
                    : $"Hybrid mux pass · already {targetCodecLabel} at {bitrate}kbps — copy video, mux audio/subs.";
                return result;
            }

            // CalculateBitrates path — keep aligned with TranscodingService.CalculateBitrates.
            bool willDownscaleBelow4K = WillDownscaleBelow4K(options);
            bool useFourKBudget = isHighDef && !willDownscaleBelow4K;
            int hdReference = useFourKBudget ? fourKTarget : options.TargetBitrate;
            int encodeTarget;

            if (options.StrictBitrate)
            {
                encodeTarget    = options.TargetBitrate;
                result.Decision = "Queue";
                result.Reason   = $"{sourceCodec} {bitrate}kbps {(isHighDef ? "4K" : "HD")} → {targetCodecLabel} @ {encodeTarget}kbps (strict).";
            }
            else if (useFourKBudget && bitrate > 0 && bitrate < hdReference + 700 && !isHevc)
            {
                encodeTarget    = (int)(bitrate * 0.7);
                result.Decision = "Shrink";
                result.Reason   = $"{sourceCodec} 4K {bitrate}kbps below {hdReference + 700}kbps threshold → {targetCodecLabel} @ {encodeTarget}kbps (source × 0.7).";
            }
            else if (!useFourKBudget && bitrate > 0 && bitrate < options.TargetBitrate + 700 && !isHevc)
            {
                encodeTarget    = (int)(bitrate * 0.7);
                result.Decision = "Shrink";
                result.Reason   = $"{sourceCodec} {bitrate}kbps below {options.TargetBitrate + 700}kbps threshold → {targetCodecLabel} @ {encodeTarget}kbps (source × 0.7).";
            }
            else if (isHevc && bitrate > 0 && bitrate < options.TargetBitrate + 700
                     && !HasActiveFilter(options, sourceHeight, isHdr))
            {
                // CalculateBitrates' final video-copy override: HEVC source below target+700
                // with no active filter ⇒ -c:v copy (independent of the 4K branch). Filters
                // would flip videoCopy back to false at encode time, so we exclude that case
                // here and let it fall through to the Queue branch below.
                encodeTarget    = 0;
                result.Decision = "Copy";
                result.Reason   = $"Already HEVC at {bitrate}kbps · audio/sub work to apply → -c:v copy with stream re-mapping.";
            }
            else
            {
                encodeTarget    = bitrate > 0 ? (int)Math.Min(hdReference, bitrate) : hdReference;
                result.Decision = "Queue";
                result.Reason   = $"{sourceCodec} {bitrate}kbps {(isHighDef ? "4K" : "HD")} → {targetCodecLabel} @ {encodeTarget}kbps.";
            }
            result.EncodeTargetKbps = encodeTarget;
            return result;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            result.Decision = "Error";
            result.Reason   = $"Probe failed: {ex.Message}";
            return result;
        }
    }

    private static string DescribeVideoPlan(VideoJobPlan plan, EncoderOptions options)
    {
        if (plan.Action == AdvancedVideoAction.UseSimpleSettings) return "Simple video settings";
        if (plan.Action == AdvancedVideoAction.Skip) return "Skip";
        if (plan.Action == AdvancedVideoAction.MuxOnly) return "Mux only (copy video)";
        var profile = plan.Profile;
        if (profile == null) return "Invalid advanced profile";
        var encoder = plan.ExplicitEncoder ?? $"Automatic {options.Codec}";
        var rate = profile.RateControl.Mode switch
        {
            VideoRateControlMode.Quality => $"{VideoEncoderRegistry.Describe(plan.ExplicitEncoder ?? options.Encoder, profile.Codec).QualityLabel} {profile.RateControl.Quality:0.###}",
            VideoRateControlMode.Bitrate => $"{profile.RateControl.TargetKbps} kb/s",
            _ => "custom rate control",
        };
        return $"{encoder} · {rate} · {profile.OutputRetention}";
    }

    /// <summary>Returns the work item with the specified ID, or <c>null</c> if not found.</summary>
    /// <param name="id">The work item ID.</param>
    public WorkItem? GetWorkItem(string id)
    {
        _workItems.TryGetValue(id, out var workItem);
        return workItem;
    }

    /// <summary>
    ///     Replaces a work item's key in the tracking dictionary, used during crash recovery
    ///     to reassign a persisted job ID from a previous run.
    /// </summary>
    /// <param name="oldId"> The existing key to remove. </param>
    /// <param name="newId"> The replacement key to insert under. </param>
    /// <param name="workItem"> The work item whose <c>Id</c> property will also be updated. </param>
    public void ReplaceWorkItemId(string oldId, string newId, WorkItem workItem)
    {
        // Register-then-unregister: the reverse order leaves a window where the
        // item is in neither the dictionary nor the path index, and a concurrent
        // window sync would hydrate a duplicate Pending item for a job that is
        // mid-dispatch. UnregisterWorkItem only clears the path-index entry when
        // it still points at the removed id, so the new registration survives.
        workItem.Id = newId;
        RegisterWorkItem(workItem);
        UnregisterWorkItem(oldId);
    }

    /// <summary>Returns <c>true</c> if the specified file path is currently Pending or Processing in the queue.</summary>
    /// <param name="filePath">The file path to check.</param>
    public bool IsFileQueued(string filePath)
    {
        var normalizedPath = Path.GetFullPath(filePath);
        return _workItems.Values.Any(w =>
            w.NormalizedPath.Equals(normalizedPath, StringComparison.OrdinalIgnoreCase) &&
            w.Status is WorkItemStatus.Pending or WorkItemStatus.Processing
                or WorkItemStatus.Uploading or WorkItemStatus.Downloading);
    }

    /// <summary>Whether a local or remote encoder is working on this source now. Pending items may wait for days.</summary>
    internal bool IsEncoding(string path)
        => FindWorkItemByPath(Path.GetFullPath(path))?.Status is WorkItemStatus.Processing or WorkItemStatus.Uploading or WorkItemStatus.Downloading;

    /// <summary>Returns all known work items ordered by creation time descending.</summary>
    public List<WorkItem> GetAllWorkItems()
    {
        return _workItems.Values.OrderByDescending(x => x.CreatedAt).ToList();
    }

    /// <summary>
    ///     Status counts for the stats endpoint. Pending comes from the DB — the
    ///     authoritative queue — via one indexed COUNT (hydrated window items are
    ///     Queued rows too, so memory must not add to it). Processing and the
    ///     recent completed/failed counts come from the in-memory registry, which
    ///     matches what the queue page can actually list.
    /// </summary>
    public async Task<(int Pending, int Processing, int Completed, int Failed, int Total)> GetWorkItemCountsAsync()
    {
        int processing = 0, completed = 0, failed = 0;
        foreach (var item in _workItems.Values)
        {
            switch (item.Status)
            {
                case WorkItemStatus.Completed:  completed++;  break;
                case WorkItemStatus.Failed:     failed++;     break;
                case WorkItemStatus.Processing:
                case WorkItemStatus.Uploading:
                case WorkItemStatus.Downloading: processing++; break;
            }
        }
        int pending = await _mediaFileRepo.CountQueuedLocalAsync();
        return (pending, processing, completed, failed, pending + processing + completed + failed);
    }

    /// <summary>
    ///     Total media-file rows this install has ever recorded. The queue UI uses this to
    ///     tell a genuine first run (nothing ever scanned) apart from an established library
    ///     that just has an empty queue right now, so the onboarding hero only shows once.
    /// </summary>
    public Task<int> GetKnownFileCountAsync() => _mediaFileRepo.CountAllAsync();

    /// <summary>Removes a work item from the in-memory tracking dictionary (e.g. after remote job cleanup).</summary>
    public void RemoveWorkItem(string id) => UnregisterWorkItem(id);

    /******************************************************************
     *  Work-item registration (keeps the path index coherent)
     ******************************************************************/

    /// <summary>
    ///     Inserts (or re-inserts) a work item into <see cref="_workItems"/> and the
    ///     path index. The sole write path into the dictionary — direct mutation
    ///     would silently desynchronize duplicate detection.
    /// </summary>
    private void RegisterWorkItem(WorkItem item)
    {
        _workItems[item.Id] = item;
        if (item.NormalizedPath.Length > 0)
            _pathIndex[item.NormalizedPath] = item.Id;
    }

    /// <summary> Removes a work item and its path-index entry (only when the entry still points at this id). </summary>
    private void UnregisterWorkItem(string id)
    {
        if (!_workItems.TryRemove(id, out var item)) return;
        if (item.NormalizedPath.Length > 0)
            _pathIndex.TryRemove(new KeyValuePair<string, string>(item.NormalizedPath, id));
    }

    /// <summary> Clears the dictionary and index together. </summary>
    private void ClearWorkItems()
    {
        _workItems.Clear();
        _pathIndex.Clear();
    }

    /// <summary>
    ///     O(1) lookup of the in-memory work item (any status) registered for a
    ///     normalized path, or null. Replaces the full-dictionary scans the add
    ///     paths used for duplicate detection.
    /// </summary>
    private WorkItem? FindWorkItemByPath(string normalizedPath)
        => _pathIndex.TryGetValue(normalizedPath, out var id) && _workItems.TryGetValue(id, out var item)
            ? item
            : null;

    /// <summary>
    ///     Canonical pending-queue ordering: user priority first ("move to front"),
    ///     then bitrate descending (big files first maximizes perceived throughput).
    ///     Every <c>_workQueue.Sort</c> call uses this comparison; the API's queue
    ///     listing mirrors it so the on-screen order matches dispatch order.
    /// </summary>
    internal static int CompareQueueOrder(WorkItem a, WorkItem b)
        => CompareQueueOrder(a, b, newestFirst: false);

    /// <summary>
    ///     Policy-aware variant: with newest-first enabled the tiebreaker is queue
    ///     recency instead of bitrate, matching the DB ordering so the window's
    ///     internal dispatch order agrees with what the queue page shows.
    /// </summary>
    internal static int CompareQueueOrder(WorkItem a, WorkItem b, bool newestFirst)
    {
        int byPriority = b.Priority.CompareTo(a.Priority);
        if (byPriority != 0) return byPriority;
        return newestFirst
            ? b.QueuedAt.CompareTo(a.QueuedAt)
            : b.Bitrate.CompareTo(a.Bitrate);
    }

    /******************************************************************
     *  DB-first queue window
     ******************************************************************/

    /// <summary>
    ///     Flags the working window as stale relative to the DB queue and nudges
    ///     the scheduler. Cheap and idempotent — call after anything that changes
    ///     which rows belong at the head of the queue (add, cancel, prioritize,
    ///     policy change, remote requeue).
    /// </summary>
    public void MarkQueueWindowDirty()
    {
        // External queue changes (add/cancel/prioritize/policy) may have changed
        // the head of the order — abandon any in-progress rotation so the window
        // snaps back to the true top.
        _windowRotationOffset = 0;
        Interlocked.Exchange(ref _queueWindowDirty, 1);
        WakeScheduler();
    }

    /// <summary> Applies the queue-order policy from saved options (item-8 wiring). </summary>
    public void SetQueueOrderNewestFirst(bool newestFirst)
    {
        if (_queueNewestFirst == newestFirst) return;
        _queueNewestFirst = newestFirst;
        MarkQueueWindowDirty();
    }

    /// <summary>
    ///     Reconciles the in-memory working window with the top of the DB pending
    ///     queue: hydrates rows that should be in the window, evicts pending items
    ///     that fell out of the top-N (their rows remain Queued — nothing is lost),
    ///     and lazily quarantines rows whose source file vanished. No-op unless the
    ///     window has been marked dirty, so calling per scheduler tick is free.
    /// </summary>
    /// <remarks>
    ///     Reads <see cref="_windowRotationOffset"/> directly (non-zero only while the
    ///     scheduler is rotating past a locally-unservable head). The offset used to be
    ///     a caller parameter, which raced: the cluster loop's parameterless sync could
    ///     consume a dirty flag the scheduler had set for a rotated sync, snapping the
    ///     window back to offset 0 while the scheduler believed it was N rows deep.
    /// </remarks>
    internal async Task SyncQueueWindowAsync()
    {
        if (Volatile.Read(ref _queueWindowDirty) == 0) return;

        await _windowSyncLock.WaitAsync();
        try
        {
            if (Interlocked.Exchange(ref _queueWindowDirty, 0) == 0) return;

            int rotationOffset = _windowRotationOffset;
            var topRows = await _mediaFileRepo.GetQueueWindowAsync(
                QueueWindowSize, _queueNewestFirst, rotationOffset);

            // Kind representation: the global order is bitrate-weighted, so 50+
            // pending videos would keep every music row out of the window forever —
            // and the dedicated music slots (master + workers) dispatch only from
            // the window. Reserve a few slots for whichever kind got shut out.
            const int KindFloor = 8;
            if (topRows.Count > 0)
            {
                if (!topRows.Any(r => r.Kind == MediaKind.Music))
                {
                    var music = await _mediaFileRepo.GetQueueWindowAsync(KindFloor, _queueNewestFirst, kind: MediaKind.Music);
                    if (music.Count > 0) topRows = topRows.Take(QueueWindowSize - music.Count).Concat(music).ToList();
                }
                else if (!topRows.Any(r => r.Kind == MediaKind.Video))
                {
                    var video = await _mediaFileRepo.GetQueueWindowAsync(KindFloor, _queueNewestFirst, kind: MediaKind.Video);
                    if (video.Count > 0) topRows = topRows.Take(QueueWindowSize - video.Count).Concat(video).ToList();
                }
            }

            // Storage-outage guard: if EVERY window row's source is unreachable,
            // the library mount is down — bail without evicting or quarantining.
            // Quarantining here would convert the whole backlog to Unseen at full
            // sync speed during a transient NAS outage, destroying queue state
            // (and every move-to-front priority) that would otherwise survive it.
            if (topRows.Count >= 5 && topRows.All(r => !File.Exists(r.FilePath)))
            {
                Log.Information("QueueWindow: library storage appears offline — leaving the queue untouched until it returns");
                return;
            }

            var topPaths = new HashSet<string>(topRows.Select(r => r.FilePath), StringComparer.OrdinalIgnoreCase);

            // Evict pending window items no longer in the target set. Safe: a
            // pending hydrated item carries no state beyond its DB row.
            lock (_queueLock)
            {
                foreach (var stale in _workQueue.Where(w =>
                             w.Status == WorkItemStatus.Pending &&
                             !topPaths.Contains(w.NormalizedPath) &&
                             // Never evict an item the cluster dispatcher is mid-
                             // evaluation on: eviction unregisters it, and a later
                             // sync would rehydrate the same row as a duplicate
                             // Pending item under a fresh id.
                             !_dispatchClaims.ContainsKey(w.NormalizedPath)).ToList())
                {
                    _workQueue.Remove(stale);
                    UnregisterWorkItem(stale.Id);
                }
            }

            foreach (var row in topRows)
            {
                // Skip rows already represented in memory in any live state —
                // hydrated pending, actively encoding, or mid-transfer.
                var existing = FindWorkItemByPath(row.FilePath);
                if (existing != null && existing.Status is WorkItemStatus.Pending
                        or WorkItemStatus.Processing or WorkItemStatus.Uploading
                        or WorkItemStatus.Downloading)
                    continue;

                if (!File.Exists(row.FilePath))
                {
                    // Source vanished while queued — back to Unseen so the next
                    // scan re-evaluates (and the row stops occupying the window).
                    try { await _mediaFileRepo.SetStatusAsync(row.FilePath, MediaFileStatus.Unseen); }
                    catch (Exception ex) { Log.Warning($"QueueWindow: failed to quarantine missing {row.FileName}: {ex.Message}"); }
                    continue;
                }

                var item = new WorkItem
                {
                    FileName = row.FileName,
                    Path     = row.FilePath,
                    Size     = row.FileSize,
                    Bitrate  = row.Bitrate,
                    Length   = row.Duration,
                    IsHevc   = row.IsHevc,
                    SourceCodec = row.Codec,
                    SourceWidth = row.Width,
                    SourceHeight = row.Height,
                    SourcePixelFormat = row.PixelFormat,
                    SourceIsHdr = row.IsHdr,
                    Is4K     = row.Is4K,
                    Kind     = row.Kind,
                    Priority = row.Priority,
                    ForceMux = row.ForceMux,
                    QueuedAt = row.CreatedAt,
                    Probe    = null, // lazily probed when processing starts
                };

                RegisterWorkItem(item);
                lock (_queueLock)
                {
                    _workQueue.Add(item);
                    _workQueue.Sort((a, b) => CompareQueueOrder(a, b, _queueNewestFirst));
                }
            }
        }
        finally
        {
            _windowSyncLock.Release();
        }
    }

    /// <summary> Test accessor: a copy of the hydrated working window. </summary>
    internal List<WorkItem> GetQueueWindowSnapshot()
    {
        lock (_queueLock) return _workQueue.ToList();
    }

    /// <summary>
    ///     Cluster-dispatcher entry point: tops up the window when it has run dry
    ///     but the DB still holds pending rows, so worker nodes keep pulling work
    ///     even when the master's local scheduler loop has exited (paused local
    ///     encoding, off-schedule master, every device disabled).
    /// </summary>
    public async Task EnsureQueueWindowAsync()
    {
        bool windowHasPending;
        lock (_queueLock)
        {
            windowHasPending = _workQueue.Any(w => w.Status == WorkItemStatus.Pending);
        }
        if (!windowHasPending)
            MarkQueueWindowDirty();
        await SyncQueueWindowAsync();
    }

    /// <summary>
    ///     Moves a pending work item to the front of the queue. Accepts either a
    ///     hydrated work-item GUID or a DB-row id of the form <c>mf-{rowId}</c>
    ///     (how the queue UI addresses pending rows beyond the window). The
    ///     authoritative write is the row's Priority column; the hydrated copy
    ///     (when one exists) is updated in place so dispatch order changes now.
    /// </summary>
    public async Task<bool> PrioritizeWorkItemAsync(string id)
    {
        // DB-row addressing (queue UI tiles).
        if (TryParseRowId(id, out var rowId))
        {
            var newPriority = await _mediaFileRepo.BumpPriorityToFrontAsync(rowId);
            if (newPriority == null) return false;

            var row = await _mediaFileRepo.GetByIdAsync(rowId);
            if (row != null && FindWorkItemByPath(row.FilePath) is { Status: WorkItemStatus.Pending } hydrated)
            {
                hydrated.Priority = newPriority.Value;
                lock (_queueLock) { _workQueue.Sort((a, b) => CompareQueueOrder(a, b, _queueNewestFirst)); }
            }

            MarkQueueWindowDirty();
            await SyncQueueWindowAsync();
            await NotifyQueueChangedAsync();
            Log.Information($"Queue: moved row {rowId} to the front (priority {newPriority})");
            return true;
        }

        // Hydrated-item addressing (legacy path; still used by anything holding a GUID).
        if (!_workItems.TryGetValue(id, out var item) || item.Status != WorkItemStatus.Pending)
            return false;

        var bumped = await _mediaFileRepo.BumpPriorityToFrontAsync(
            await ResolveRowIdByPathAsync(item.NormalizedPath) ?? -1);
        item.Priority = bumped ?? item.Priority + 1;
        lock (_queueLock) { _workQueue.Sort((a, b) => CompareQueueOrder(a, b, _queueNewestFirst)); }
        MarkQueueWindowDirty();
        await NotifyQueueChangedAsync();
        Log.Information($"Queue: moved {item.FileName} to the front");
        return true;
    }

    /// <summary> Parses the queue UI's <c>mf-{rowId}</c> addressing form. </summary>
    internal static bool TryParseRowId(string id, out int rowId)
    {
        rowId = 0;
        return id.StartsWith("mf-", StringComparison.Ordinal)
            && int.TryParse(id.AsSpan(3), out rowId);
    }

    /// <summary> Looks up the DB row id for a normalized path, or null. </summary>
    private async Task<int?> ResolveRowIdByPathAsync(string normalizedPath)
        => (await _mediaFileRepo.GetByPathAsync(normalizedPath))?.Id;

    /// <summary>UTC ticks of the last QueueChanged broadcast (Interlocked access).</summary>
    private long _lastQueueChangedTicks;

    /// <summary>1 while a trailing-edge QueueChanged send is scheduled.</summary>
    private int _queueChangedPending;

    /// <summary>
    ///     Broadcasts a lightweight "the pending queue changed" signal. The queue UI
    ///     fetches a fresh page in response — pending tiles are DB-sourced, so there
    ///     is no per-item payload to push. Throttled to one broadcast per second with
    ///     a guaranteed trailing send, so a parallel sweep adding hundreds of files a
    ///     minute produces a steady tick instead of an event flood — and the burst's
    ///     final add is never silently dropped.
    /// </summary>
    private async Task NotifyQueueChangedAsync()
    {
        var now  = DateTime.UtcNow.Ticks;
        var last = Interlocked.Read(ref _lastQueueChangedTicks);
        if (now - last >= TimeSpan.TicksPerSecond
            && Interlocked.CompareExchange(ref _lastQueueChangedTicks, now, last) == last)
        {
            try { await _hubContext.Clients.All.SendAsync("QueueChanged"); }
            catch { /* SignalR failures are non-fatal — UI reconciles on next poll */ }
            return;
        }

        // Inside the throttle window — schedule exactly one trailing send.
        if (Interlocked.CompareExchange(ref _queueChangedPending, 1, 0) == 0)
        {
            _ = Task.Run(async () =>
            {
                await Task.Delay(1100);
                Interlocked.Exchange(ref _queueChangedPending, 0);
                Interlocked.Exchange(ref _lastQueueChangedTicks, DateTime.UtcNow.Ticks);
                try { await _hubContext.Clients.All.SendAsync("QueueChanged"); }
                catch { /* non-fatal */ }
            });
        }
    }

    /// <summary>
    ///     Drops a work item whose source file is no longer on disk. Removes it from
    ///     <c>_workItems</c> and <c>_workQueue</c>, deletes the matching DB row immediately
    ///     so the next scan doesn't have to do it, and pushes a <c>WorkItemRemoved</c>
    ///     event so the UI clears the stale row without waiting for a page refresh.
    ///     Callers must already have verified the item is not actively encoding.
    /// </summary>
    public async Task DropMissingWorkItemAsync(WorkItem item)
    {
        UnregisterWorkItem(item.Id);
        lock (_queueLock)
        {
            _workQueue.Remove(item);
        }

        try { await _mediaFileRepo.RemoveByPathAsync(Path.GetFullPath(item.Path)); }
        catch (Exception ex) { Log.Warning($"DropMissingWorkItem: DB cleanup failed for {item.FileName}: {ex.Message}"); }

        try { await _hubContext.Clients.All.SendAsync("WorkItemRemoved", item.Id); }
        catch { /* SignalR failures are non-fatal — UI will reconcile on next refresh */ }
    }

    /// <summary>
    ///     Memory sweep over finished work items. Two passes:
    ///     <list type="number">
    ///       <item>Releases <see cref="WorkItem.Probe"/> on any terminal item that has
    ///         been quiet for a couple of minutes — completion bookkeeping (encode
    ///         history, cluster keep/delete recompute) reads the probe immediately
    ///         after the status flip, so a settle window avoids racing it.</item>
    ///       <item>Evicts the oldest terminal items beyond <see cref="TerminalWorkItemCap"/>.
    ///         The DB keeps the authoritative outcome; the queue UI reconciles
    ///         dropped IDs on its next full refresh.</item>
    ///     </list>
    /// </summary>
    internal void SweepTerminalWorkItems()
    {
        static bool IsTerminal(WorkItemStatus s) => s is WorkItemStatus.Completed
            or WorkItemStatus.Failed or WorkItemStatus.Cancelled
            or WorkItemStatus.Stopped or WorkItemStatus.NoSavings;

        var now = DateTime.UtcNow;
        var terminal = new List<WorkItem>();
        foreach (var item in _workItems.Values)
        {
            if (!IsTerminal(item.Status)) continue;
            terminal.Add(item);
            if (item.Probe != null && now - item.LastUpdatedAt > TimeSpan.FromMinutes(2))
                item.Probe = null;
        }

        if (terminal.Count <= TerminalWorkItemCap) return;

        int evicted = 0;
        foreach (var victim in terminal.OrderBy(w => w.CompletedAt ?? w.CreatedAt)
                                       .Take(terminal.Count - TerminalWorkItemCap))
        {
            // Re-check right before removal — a Stopped item can be requeued to
            // Pending at any time, and restore it if the flip lands mid-removal.
            if (!IsTerminal(victim.Status)) continue;
            UnregisterWorkItem(victim.Id);
            if (!IsTerminal(victim.Status)) RegisterWorkItem(victim);
            else evicted++;
        }
        if (evicted > 0)
            Log.Information($"Queue sweep: evicted {evicted} finished items from memory (cap {TerminalWorkItemCap}; full history remains in the database)");
    }

    /// <summary>
    ///     Sweeps every non-active work item and drops any whose source file has
    ///     disappeared since it was queued. Active encodes (Processing / Uploading /
    ///     Downloading) are left alone — yanking them mid-stream would race with
    ///     ffmpeg / the cluster transfer, and their own completion paths already
    ///     surface a "source missing" failure if it really has gone.
    /// </summary>
    /// <returns> The number of items dropped. </returns>
    public async Task<int> PruneMissingWorkItemsAsync()
    {
        var snapshot = _workItems.Values
            .Where(w => w.Status is not (WorkItemStatus.Processing
                                          or WorkItemStatus.Uploading
                                          or WorkItemStatus.Downloading))
            .ToList();

        int dropped = 0;
        foreach (var item in snapshot)
        {
            try
            {
                if (File.Exists(item.Path)) continue;
            }
            catch { continue; }

            Log.Information($"PruneMissingWorkItems: dropping {item.FileName} — source no longer exists");
            await DropMissingWorkItemAsync(item);
            dropped++;
        }
        return dropped;
    }


    /// <summary>
    ///     Permanently cancels a work item. The file will not be reprocessed unless explicitly reset.
    ///     For remote items, the cancellation is forwarded to the assigned cluster node.
    /// </summary>
    /// <param name="id"> The ID of the work item to cancel. </param>
    public async Task CancelWorkItemAsync(string id)
    {
        // DB-row addressing ("mf-{rowId}") — how the queue UI refers to pending
        // rows. When the row is hydrated into the working window, fall through to
        // the normal in-memory path so the window copy is cancelled too.
        if (TryParseRowId(id, out var cancelRowId))
        {
            var row = await _mediaFileRepo.GetByIdAsync(cancelRowId);
            if (row == null) return;

            // Redirect only to a LIVE in-memory copy. A stale terminal item (recent
            // history for a file that was since re-queued) would swallow the cancel —
            // none of the status branches below match it — leaving the row Queued.
            if (FindWorkItemByPath(row.FilePath) is { Status: WorkItemStatus.Pending
                    or WorkItemStatus.Processing or WorkItemStatus.Uploading
                    or WorkItemStatus.Downloading } hydrated)
            {
                await CancelWorkItemAsync(hydrated.Id);
                return;
            }

            if (await _mediaFileRepo.SetQueuedRowStatusAsync(cancelRowId, MediaFileStatus.Cancelled))
            {
                MarkQueueWindowDirty();
                await NotifyQueueChangedAsync();
                Log.Information($"Cancel: queued row {cancelRowId} ({row.FileName}) cancelled");
            }
            return;
        }

        if (!_workItems.TryGetValue(id, out var workItem))
            return;

        // Diagnostic log — if cancel ever seems to "not work", this line tells us exactly
        // which branch fired and what the item's state was going in.
        Log.Information($"Cancel: id={id} status={workItem.Status} assignedNode={workItem.AssignedNodeId ?? "<none>"} isActiveLocal={_activeLocalJobs.ContainsKey(id)}");

        if (workItem.Status == WorkItemStatus.Pending)
        {
            workItem.Status = WorkItemStatus.Cancelled;
            await _hubContext.Clients.All.SendAsync("WorkItemUpdated", workItem);
            await _mediaFileRepo.SetStatusAsync(Path.GetFullPath(workItem.Path), MediaFileStatus.Cancelled);
        }
        else if (workItem.Status is WorkItemStatus.Processing or WorkItemStatus.Uploading or WorkItemStatus.Downloading
                    && workItem.IsRemote)
        {
            if (_remoteJobCanceller != null && workItem.AssignedNodeId != null)
                await _remoteJobCanceller.Invoke(id, workItem.AssignedNodeId);
            workItem.Status = WorkItemStatus.Cancelled;
            workItem.CompletedAt = DateTime.UtcNow;
            workItem.AssignedNodeId = null;
            workItem.AssignedNodeName = null;
            workItem.RemoteJobPhase = null;
            await _hubContext.Clients.All.SendAsync("WorkItemUpdated", workItem);
            await _mediaFileRepo.ClearRemoteAssignmentAsync(Path.GetFullPath(workItem.Path), MediaFileStatus.Cancelled);
        }
        else if (workItem.Status == WorkItemStatus.Processing && _activeLocalJobs.ContainsKey(id))
        {
            // Cancel the per-job token first so phases that aren't backed by
            // ffmpeg (OCR pre-pass, sidecar extraction, tessdata downloads)
            // stop too — peer encodes on other slots aren't affected.
            CancelLocalJobCts(id);
            await KillJobProcess(id, "Encoding cancelled by user.");
            workItem.Status = WorkItemStatus.Cancelled;
            workItem.CompletedAt = DateTime.UtcNow;
            await _hubContext.Clients.All.SendAsync("WorkItemUpdated", workItem);
            await _mediaFileRepo.SetStatusAsync(Path.GetFullPath(workItem.Path), MediaFileStatus.Cancelled);
        }
        else if (workItem.Status is WorkItemStatus.Processing or WorkItemStatus.Uploading or WorkItemStatus.Downloading)
        {
            // Orphaned: processing/transferring but not assigned to a remote node or local encoder
            workItem.Status = WorkItemStatus.Cancelled;
            workItem.CompletedAt = DateTime.UtcNow;
            workItem.AssignedNodeId = null;
            workItem.AssignedNodeName = null;
            workItem.RemoteJobPhase = null;
            await _hubContext.Clients.All.SendAsync("WorkItemUpdated", workItem);
            await _mediaFileRepo.ClearRemoteAssignmentAsync(Path.GetFullPath(workItem.Path), MediaFileStatus.Cancelled);
        }
    }

    /// <summary>
    ///     Whether the per-job watchdog may abort a job: <see cref="EncoderOptions.JobWatchdog"/> from the live
    ///     settings, so turning it off also spares a job already running, or from the job's own options before
    ///     any settings are loaded.
    /// </summary>
    /// <param name="jobOptions"> The options the job runs with. </param>
    private bool JobWatchdogOn(EncoderOptions jobOptions) => (_lastOptions ?? jobOptions).JobWatchdog;

    /// <summary>
    ///     Records a Failed outcome for a job aborted by the per-job watchdog.
    ///     A watchdog cancel raises the same OperationCanceledException as a
    ///     user cancel, but nobody has set a terminal status — without this the
    ///     item stays in Processing forever in standalone mode. No-op when a
    ///     terminal status was already set (user cancel won the race).
    /// </summary>
    private async Task RecordWatchdogFailureAsync(WorkItem workItem)
    {
        if (workItem.Status != WorkItemStatus.Processing) return;

        Interlocked.Increment(ref _localFailedJobs);
        workItem.Status = WorkItemStatus.Failed;
        workItem.ErrorMessage = "Watchdog: no progress for 15 minutes — job aborted.";
        workItem.CompletedAt = DateTime.UtcNow;
        try { await _mediaFileRepo.IncrementFailureCountAsync(Path.GetFullPath(workItem.Path), workItem.ErrorMessage); } catch { }

        if (_notificationService != null && ShouldDispatchExternal)
            _ = _notificationService.NotifyEncodeFailedAsync(Path.GetFileName(workItem.Path), workItem.ErrorMessage);
    }

    /// <summary> Cancels a single local job's CTS without touching its peers. </summary>
    private void CancelLocalJobCts(string jobId)
    {
        if (_activeLocalJobs.TryGetValue(jobId, out var active))
        {
            try { active.Cts.Cancel(); } catch { /* already disposed */ }
        }
    }

    /// <summary>
    ///     Builds and persists an <see cref="EncodeHistory"/> row for a
    ///     completed local encode. Caller has already verified the encode
    ///     succeeded (didn't fail / cancel). Outcome is auto-classified by
    ///     comparing the encoded output size against the source.
    /// </summary>
    private async Task RecordLocalEncodeHistoryAsync(WorkItem workItem, EncoderOptions options, string deviceId)
    {
        if (_encodeHistoryRepo == null) return;
        try
        {
            var encodedSize = workItem.OutputSize ?? 0;
            var alwaysKeep  = workItem.VideoPlan?.OutputRetention == VideoOutputRetention.AlwaysKeep;
            var noSavings   = encodedSize == 0 || (!alwaysKeep && encodedSize >= workItem.Size);
            var encodeStart = workItem.StartedAt ?? workItem.CreatedAt;
            bool isMusic    = workItem.Kind == MediaKind.Music;
            var srcStream   = workItem.Probe?.Streams?.FirstOrDefault(s =>
                s.CodecType == (isMusic ? "audio" : "video"));
            var srcCodec    = srcStream?.CodecName ?? "";
            var encodedCodec = isMusic ? options.Music.Codec : options.Codec;

            var record = new EncodeHistory
            {
                JobId               = workItem.Id,
                FilePath            = workItem.Path,
                FileName            = workItem.FileName,
                OriginalSizeBytes   = workItem.Size,
                EncodedSizeBytes    = noSavings ? 0 : encodedSize,
                BytesSaved          = noSavings ? 0 : Math.Max(0, workItem.Size - encodedSize),
                OriginalCodec       = srcCodec,
                EncodedCodec        = encodedCodec,
                OriginalBitrateKbps = workItem.Bitrate,
                // ÷1000, not ÷1024 — every other bitrate in the app (scan-time
                // OriginalBitrateKbps included) uses decimal kilobits.
                EncodedBitrateKbps  = workItem.Length > 0 && encodedSize > 0
                    ? (long)(encodedSize * 8.0 / 1000.0 / workItem.Length)
                    : 0,
                DurationSeconds     = workItem.Length,
                EncodeSeconds       = (DateTime.UtcNow - encodeStart).TotalSeconds,
                // Stats group by vendor, as they always have (a card id would split one
                // GPU's history at the upgrade and per card).
                DeviceId            = string.IsNullOrEmpty(deviceId) ? "cpu" : HardwareCards.VendorOf(deviceId),
                NodeId              = _localNodeIdentity.NodeId,
                NodeHostname        = _localNodeIdentity.Hostname,
                WasRemote           = false,
                Is4K                = workItem.Is4K,
                Kind                = workItem.Kind,
                StartedAt           = encodeStart,
                CompletedAt         = DateTime.UtcNow,
                Outcome             = noSavings ? "NoSavings" : "Completed",
                AdvancedProfileId   = workItem.VideoPlan?.ProfileId,
                AdvancedProfileName = workItem.VideoPlan?.ProfileName,
                AdvancedRuleName    = workItem.VideoPlan?.RuleName,
            };
            await _encodeHistoryRepo.RecordAsync(record);
            _log?.LogInformation(
                "EncodeHistoryVideoPolicy jobId={JobId} rule={Rule} profile={Profile} encoder={Encoder} retention={Retention}",
                workItem.Id, workItem.VideoPlan?.RuleName, workItem.VideoPlan?.ProfileName,
                workItem.VideoEncoderName, workItem.VideoPlan?.OutputRetention.ToString() ?? "SmallerOnly");
            await _hubContext.Clients.All.SendAsync("EncodeHistoryAdded", record);
        }
        catch (Exception ex)
        {
            Log.Warning($"EncodeHistory: local record failed for {workItem.Id}: {ex.Message}");
        }
    }

    /// <summary>
    ///     Stops a work item and returns it to an unprocessed state so it can be requeued on the
    ///     next scan or manual add. Unlike cancellation, stopped items are not permanently excluded.
    /// </summary>
    /// <param name="id"> The ID of the work item to stop. </param>
    public async Task StopWorkItemAsync(string id)
    {
        // DB-row addressing — mirrors CancelWorkItemAsync. Stop on a pending row
        // maps to Unseen (re-discoverable on the next scan), same as the in-memory
        // pending path below.
        if (TryParseRowId(id, out var stopRowId))
        {
            var row = await _mediaFileRepo.GetByIdAsync(stopRowId);
            if (row == null) return;

            // Live-status filter mirrors CancelWorkItemAsync — a stale terminal
            // history item must not swallow the stop.
            if (FindWorkItemByPath(row.FilePath) is { Status: WorkItemStatus.Pending
                    or WorkItemStatus.Processing or WorkItemStatus.Uploading
                    or WorkItemStatus.Downloading } hydrated)
            {
                await StopWorkItemAsync(hydrated.Id);
                return;
            }

            if (await _mediaFileRepo.SetQueuedRowStatusAsync(stopRowId, MediaFileStatus.Unseen))
            {
                MarkQueueWindowDirty();
                await NotifyQueueChangedAsync();
                Log.Information($"Stop: queued row {stopRowId} ({row.FileName}) returned to Unseen");
            }
            return;
        }

        if (!_workItems.TryGetValue(id, out var workItem))
            return;

        if (workItem.Status == WorkItemStatus.Pending)
        {
            workItem.Status = WorkItemStatus.Stopped;
            await _hubContext.Clients.All.SendAsync("WorkItemUpdated", workItem);
            await _mediaFileRepo.SetStatusAsync(Path.GetFullPath(workItem.Path), MediaFileStatus.Unseen);
        }
        else if (workItem.Status is WorkItemStatus.Processing or WorkItemStatus.Uploading or WorkItemStatus.Downloading
                    && workItem.IsRemote)
        {
            if (_remoteJobCanceller != null && workItem.AssignedNodeId != null)
                await _remoteJobCanceller.Invoke(id, workItem.AssignedNodeId);
            workItem.Status = WorkItemStatus.Stopped;
            workItem.CompletedAt = DateTime.UtcNow;
            workItem.AssignedNodeId = null;
            workItem.AssignedNodeName = null;
            workItem.RemoteJobPhase = null;
            await _hubContext.Clients.All.SendAsync("WorkItemUpdated", workItem);
            await _mediaFileRepo.ClearRemoteAssignmentAsync(Path.GetFullPath(workItem.Path), MediaFileStatus.Unseen);
        }
        else if (workItem.Status == WorkItemStatus.Processing && _activeLocalJobs.ContainsKey(id))
        {
            CancelLocalJobCts(id);
            await KillJobProcess(id, "Encoding stopped by user — will retry later.");
            workItem.Status = WorkItemStatus.Stopped;
            workItem.CompletedAt = DateTime.UtcNow;
            await _hubContext.Clients.All.SendAsync("WorkItemUpdated", workItem);
            await _mediaFileRepo.SetStatusAsync(Path.GetFullPath(workItem.Path), MediaFileStatus.Unseen);
        }
        else if (workItem.Status is WorkItemStatus.Processing or WorkItemStatus.Uploading or WorkItemStatus.Downloading)
        {
            // Orphaned: processing/transferring but not assigned to a remote node or local encoder
            workItem.Status = WorkItemStatus.Stopped;
            workItem.CompletedAt = DateTime.UtcNow;
            workItem.AssignedNodeId = null;
            workItem.AssignedNodeName = null;
            workItem.RemoteJobPhase = null;
            await _hubContext.Clients.All.SendAsync("WorkItemUpdated", workItem);
            await _mediaFileRepo.ClearRemoteAssignmentAsync(Path.GetFullPath(workItem.Path), MediaFileStatus.Unseen);
        }
    }

    /// <summary>
    ///     Resets a previously failed or cancelled file in both the database and the in-memory
    ///     tracking dictionary so it will be accepted by <see cref="AddFileAsync"/> on the next attempt.
    ///     Emits <c>WorkItemRemoved</c> so the UI drops the failed card immediately — the file
    ///     will reappear in the queue on the next AutoScan pass (or via an immediate "Scan Now").
    /// </summary>
    /// <param name="filePath"> Absolute path to the file to reset. </param>
    public async Task RetryFileAsync(string filePath)
    {
        var normalizedPath = Path.GetFullPath(filePath);
        await _mediaFileRepo.ResetFileAsync(normalizedPath);

        var existing = _workItems.Values.FirstOrDefault(w =>
            w.NormalizedPath.Equals(normalizedPath, StringComparison.OrdinalIgnoreCase));
        if (existing != null)
        {
            UnregisterWorkItem(existing.Id);
            try { await _hubContext.Clients.All.SendAsync("WorkItemRemoved", existing.Id); }
            catch { /* SignalR errors are non-fatal */ }
        }
    }

    /// <summary>
    ///     Kills the FFmpeg process for a specific local job and logs the
    ///     reason. Safe to call when no process is running for that job (e.g.
    ///     ffmpeg has already exited or hasn't spawned yet for this slot).
    ///     Other in-flight jobs on different slots are untouched.
    /// </summary>
    private async Task KillJobProcess(string jobId, string logMessage)
    {
        try
        {
            Process? proc;
            lock (_activeLock)
            {
                proc = _activeLocalJobs.TryGetValue(jobId, out var active) ? active.Process : null;
            }
            if (proc != null && !proc.HasExited)
            {
                proc.Kill(entireProcessTree: true);
                await LogAsync(jobId, logMessage);
            }
        }
        catch (Exception ex)
        {
            await LogAsync(jobId, $"Error killing process: {ex.Message}");
        }
    }

    /// <summary>
    ///     Multi-slot queue scheduler. Loops over the pending queue acquiring
    ///     per-device slots, spawns each eligible item as its own encode task,
    ///     and exits only when the queue is empty <em>and</em> all in-flight
    ///     encodes have completed. <see cref="_processingLock"/> still gates
    ///     re-entry so multiple callers (settings save, retry, unpause) don't
    ///     race a second scheduler.
    ///
    ///     <para>Each item is encoded with a <em>cloned</em>
    ///     <see cref="EncoderOptions"/> whose <see cref="EncoderOptions.HardwareAcceleration"/>
    ///     is pinned to the chosen slot's device family — the user's "auto"
    ///     stays a hint for slot selection, but the actual ffmpeg invocation
    ///     gets a concrete device so two simultaneous encodes don't both
    ///     auto-resolve to the same NVENC card and starve.</para>
    /// </summary>
    private async Task ProcessQueueAsync(EncoderOptions options, CancellationToken cancellationToken = default)
    {
        if (!await _processingLock.WaitAsync(100))
        {
            // A scheduler is already running. Nudge it so it re-checks the
            // queue + per-device caps right now instead of staying parked
            // in WhenAny(inflight) until the currently running encode
            // finishes. Without this, adding new items (or raising a cap)
            // mid-run only takes effect after the running encode completes
            // — which surfaces as "I have 2 slots, only 1 fills".
            WakeScheduler();
            return;
        }

        // The service's lifetime bounds every loop, whoever started it (see _lifetime).
        using var lifetimeLink = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        cancellationToken = lifetimeLink.Token;

        _lastOptions = options;

        // Free any slot a previous scheduler pass leaked before we start picking
        // work — a leaked reservation on a capacity-1 device would otherwise make
        // every candidate unservable.
        ReapOrphanedLocalReservationsIfDue();

        var inflight = new List<Task>();

        // Items that this local scheduler could not serve during the current pass.
        // Keeping them out of subsequent picks lets a later item target another
        // free device instead of the first exact-encoder/capacity mismatch pinning the
        // head of the queue. The set is cleared whenever running work frees capacity.
        // Keyed by NormalizedPath, NOT WorkItem.Id — window eviction/rehydration mints
        // a fresh Guid per hydration of the same DB row, which would silently defeat
        // an id-keyed set.
        var deferredVideoPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // True when at least one deferral in the current pass was a CAPACITY failure
        // (an eligible device exists but is full). While set, the queueEmpty branch
        // must wait for capacity instead of rotating the window deeper — rotating on
        // a busy device is what walked the window away from the head of the queue
        // and dispatched low-bitrate items from deep in the backlog once a slot
        // freed. Cleared together with deferredVideoPaths.
        bool anyCapacityDeferral = false;

        // True when a servable item has been seen since the last rotation wrap —
        // a full backlog walk without one means nothing here is locally servable.
        bool servedSinceRotationWrap = false;

        try
        {
            while (true)
            {
                // Test seam: bounded scheduler runs (production callers pass none —
                // the loop is exited via pause/schedule gates or an empty queue).
                if (cancellationToken.IsCancellationRequested) break;

                // Keep-alive: no single-iteration failure (a DB blip in the window
                // sync, a transient IO error) may kill the scheduler — once this loop
                // exits, nothing restarts it until an external kick. Log, pace, retry.
                try
                {
                    if (_isPaused)
                    {
                        Log.Information("Queue is paused — stopping processing loop");
                        break;
                    }

                    // When local encoding is paused (master delegating to nodes),
                    // leave items in the queue for the cluster dispatch loop. Wait
                    // for any in-flight encodes that are still finishing before we
                    // exit so the scheduler cleans up cleanly.
                    if (_localEncodingPaused)
                        break;

                    // Off-schedule on this machine: leave items in the queue for
                    // the cluster dispatch loop (workers in their own windows can
                    // still pick them up) and exit the local loop. The dispatch
                    // timer's RefreshOffScheduleFlags re-triggers ProcessQueueAsync
                    // when the master's schedule reopens.
                    if (_localScheduleGate != null && !_localScheduleGate())
                        break;

                    // Winding down for an update (Updates.UpdateHold): start nothing new and leave the queue as it is
                    // while running encodes finish. The loop idles here rather than exiting, so a lifted hold (the
                    // update cancelled) carries on at once; after an install the restarted app resumes the queue.
                    if (_updateHold?.IsActive == true)
                    {
                        inflight.RemoveAll(t => t.IsCompleted);
                        var holdWake = _schedulerWake.Task;
                        if (inflight.Count > 0) await Task.WhenAny(Task.WhenAny(inflight), holdWake, Task.Delay(2000));
                        else await Task.WhenAny(holdWake, Task.Delay(2000));
                        continue;
                    }

                    // Reap completed inflight tasks before checking for queue-empty exit.
                    inflight.RemoveAll(t => t.IsCompleted);

                    var current = _lastOptions ?? options;

                    // Top up the working window from the DB queue (no-op unless dirty).
                    await SyncQueueWindowAsync();

                    bool anyVideoPending, anyMusicPending;
                    int windowPending;
                    lock (_queueLock)
                    {
                        _workQueue.RemoveAll(w => w.Status is WorkItemStatus.Cancelled or WorkItemStatus.Stopped);
                        anyVideoPending = _workQueue.Any(w =>
                            w.Kind == MediaKind.Video &&
                            w.Status == WorkItemStatus.Pending &&
                            !deferredVideoPaths.Contains(w.NormalizedPath) &&
                            !_dispatchClaims.ContainsKey(w.NormalizedPath) &&
                            (_shouldSkipLocal == null || !_shouldSkipLocal(w)));
                        anyMusicPending = _workQueue.Any(w =>
                            w.Kind == MediaKind.Music &&
                            w.Status == WorkItemStatus.Pending &&
                            !_dispatchClaims.ContainsKey(w.NormalizedPath) &&
                            (_shouldSkipLocal == null || !_shouldSkipLocal(w)));
                        windowPending = _workQueue.Count(w => w.Status == WorkItemStatus.Pending);
                    }

                    bool queueEmpty = !anyVideoPending && !anyMusicPending;

                    if (queueEmpty)
                    {
                        // Capacity deferrals mean the window is NOT unservable — an
                        // eligible device exists and is merely full right now. Park on
                        // the head until an encode finishes (or a wake fires), then
                        // re-try the deferred items from the top of the queue order.
                        // Rotating here instead would walk the window away from the
                        // head for the whole duration of the running encode.
                        if (anyCapacityDeferral)
                        {
                            await WaitForSchedulerProgressAsync(inflight);
                            deferredVideoPaths.Clear();
                            anyCapacityDeferral = false;
                            continue;
                        }

                        // The window says empty, but the real queue is the DB — there
                        // may be more rows than the window holds, or the whole window
                        // may be locally-unservable (skip-local exclusions) with
                        // servable rows sitting deeper in the order.
                        int dbPending = await _mediaFileRepo.CountQueuedLocalAsync();
                        if (dbPending > windowPending)
                        {
                            if (windowPending == 0)
                            {
                                // Window drained — refill from the head of the queue.
                                _windowRotationOffset = 0;
                                Interlocked.Exchange(ref _queueWindowDirty, 1);
                                await SyncQueueWindowAsync();

                                // If nothing hydrated (e.g. rows mid-transition to
                                // Processing, or missing files being quarantined),
                                // pace the retry instead of hot-looping on the DB.
                                bool hydratedAny;
                                lock (_queueLock) hydratedAny = _workQueue.Any(w => w.Status == WorkItemStatus.Pending);
                                if (!hydratedAny) await WaitForSchedulerProgressAsync(inflight);
                                continue;
                            }

                            // Window full of items this machine can't serve — rotate
                            // deeper so servable rows get a turn. Cluster nodes keep
                            // consuming the head regardless. The dirty flag is set
                            // directly (NOT via MarkQueueWindowDirty, which resets the
                            // offset) so the rotation position survives the sync.
                            _windowRotationOffset += QueueWindowSize;
                            if (_windowRotationOffset >= dbPending)
                            {
                                _windowRotationOffset = 0;

                                // A full walk of the backlog produced nothing servable —
                                // stop churning (each pass costs a window rebuild plus
                                // File.Exists per row against the NAS). The items belong
                                // to the cluster loop; any add/cancel/settings change
                                // re-kicks this scheduler via MarkQueueWindowDirty.
                                if (!servedSinceRotationWrap)
                                {
                                    if (inflight.Count == 0) break;
                                    await WaitForSchedulerProgressAsync(inflight);
                                    continue;
                                }
                                servedSinceRotationWrap = false;
                            }
                            Interlocked.Exchange(ref _queueWindowDirty, 1);
                            await SyncQueueWindowAsync();
                            await WaitForSchedulerProgressAsync(inflight);
                            continue;
                        }

                        if (inflight.Count == 0) break;

                        // Queue is empty but encodes are still finishing — wait for
                        // one to drain or for an explicit wake (settings change)
                        // before re-checking.
                        await WaitForSchedulerProgressAsync(inflight);
                        deferredVideoPaths.Clear();
                        anyCapacityDeferral = false;
                        continue;
                    }

                    // A servable item is visible. Deliberately do NOT reset the rotation
                    // offset here — resetting on every dispatch snapped the window back
                    // to the unservable head and re-walked the whole backlog per item.
                    // External queue changes reset it via MarkQueueWindowDirty.
                    servedSinceRotationWrap = true;

                    bool dispatched = false;

                    // ───── MUSIC DISPATCH ─────
                    // Music targets the synthetic "music" device, reserved through
                    // the same SlotLedger workers use. EffectiveDeviceCapacity returns
                    // 0 when MasterMusicConcurrency is 0 (or unset and the default-
                    // concurrency fallback is 0) — TryReserve refuses, the master
                    // skips, and the cluster dispatcher routes the item to a worker.
                    if (anyMusicPending && _slotLedger != null)
                    {
                        WorkItem? musicItem;
                        lock (_queueLock)
                        {
                            musicItem = _workQueue.FirstOrDefault(w =>
                                w.Kind == MediaKind.Music &&
                                w.Status == WorkItemStatus.Pending &&
                                !_dispatchClaims.ContainsKey(w.NormalizedPath) &&
                                (_shouldSkipLocal == null || !_shouldSkipLocal(w)));
                            if (musicItem != null) _workQueue.Remove(musicItem);
                        }

                        if (musicItem == null)
                        {
                            // Race: another path consumed it. Nothing to do.
                        }
                        else if (musicItem.Status is WorkItemStatus.Cancelled or WorkItemStatus.Stopped)
                        {
                            UnregisterWorkItem(musicItem.Id);
                        }
                        else if (!File.Exists(musicItem.Path))
                        {
                            Log.Information($"Dropping {musicItem.FileName}: source file no longer exists at dispatch time");
                            await DropMissingWorkItemAsync(musicItem);
                        }
                        else if (!_slotLedger.TryReserve(_localNodeId, MusicDeviceId, musicItem.Id, musicItem.FileName))
                        {
                            // Master at music capacity (or master music encoding is
                            // disabled by MasterMusicConcurrency=0). Put the item
                            // back so the cluster dispatcher can route it to a
                            // worker, or so a future tick retries once a master
                            // music slot frees up.
                            lock (_queueLock)
                            {
                                _workQueue.Add(musicItem);
                                _workQueue.Sort((a, b) => CompareQueueOrder(a, b, _queueNewestFirst));
                            }
                        }
                        else
                        {
                            // Same exception-safety contract as the video dispatch below:
                            // the item is out of _workQueue and holds a music slot, so a
                            // throw before the job task spawns must recover, not unwind.
                            try
                            {
                                _slotLedger.TransitionPhase(musicItem.Id, SlotPhase.Encoding);
                                // Item left the window — flag it so refill tops up from the DB.
                                Interlocked.Exchange(ref _queueWindowDirty, 1);

                                var musicFolderOverride = ResolveFolderOverride(musicItem.Path);
                                var musicPerJobOptions = EncoderOptionsOverride.ApplyOverrides(current, musicFolderOverride, null);

                                var musicActive = new ActiveLocalJob
                                {
                                    Item     = musicItem,
                                    Cts      = new CancellationTokenSource(),
                                    DeviceId = MusicDeviceId,
                                };
                                _activeLocalJobs[musicItem.Id] = musicActive;
                                musicItem.DispatchedDeviceId = MusicDeviceId;

                                var capturedItem = musicItem;
                                var capturedLedger = _slotLedger;
                                var musicTask = Task.Run(async () =>
                                {
                                    try { await ProcessMusicWorkItemAsync(capturedItem, musicPerJobOptions, musicActive); }
                                    finally
                                    {
                                        capturedLedger.Release(capturedItem.Id, ReleaseReason.Completed);
                                        WakeScheduler();
                                    }
                                });
                                inflight.Add(musicTask);
                                dispatched = true;
                            }
                            catch (Exception ex) when (!dispatched)
                            {
                                RecoverFailedLocalDispatch(musicItem, ex);
                            }
                        }
                    }

                    // ───── VIDEO DISPATCH ─────
                    if (!anyVideoPending)
                    {
                        if (!dispatched)
                        {
                            await WaitForSchedulerProgressAsync(inflight);
                            deferredVideoPaths.Clear();
                            anyCapacityDeferral = false;
                        }
                        continue;
                    }

                    // Pick the next pending video item, then try to reserve a
                    // device slot for it via the ledger. Picking-then-reserving
                    // (vs. the prior reserve-then-pick) matches the cluster
                    // dispatcher's order so the two schedulers see the same
                    // head-of-queue when they race, and avoids the "reserved a
                    // slot then no item fit it — release" round-trip.
                    WorkItem? workItem;
                    lock (_queueLock)
                    {
                        workItem = SelectNextLocalVideoCandidate(
                            _workQueue,
                            deferredVideoPaths,
                            _shouldSkipLocal,
                            IsPathClaimedForDispatch);
                        if (workItem != null) _workQueue.Remove(workItem);
                    }

                    if (workItem == null)
                    {
                        if (!dispatched)
                        {
                            await WaitForSchedulerProgressAsync(inflight);
                            deferredVideoPaths.Clear();
                            anyCapacityDeferral = false;
                        }
                        continue;
                    }

                    // From here to the job-task spawn the item is out of _workQueue and
                    // (after TryReserveLocalDeviceSlot) holds a ledger slot, so the whole
                    // stretch must be exception-safe. A throw here previously unwound the
                    // entire scheduler, leaking the slot reservation (capacity is 1 per
                    // device — the queue wedged until restart) and orphaning the item as
                    // in-memory Pending, which blocked its own DB re-hydration.
                    var handedToJobTask = false;
                    try
                    {
                        // Source-vanished guard: the source can disappear between scan-time
                        // enqueue and dispatch (user deletes the folder, file is renamed,
                        // network share drops the path). Drop the item now rather than burn a
                        // device slot and have ConvertVideoAsync throw "Source file not found"
                        // mid-encode.
                        if (!File.Exists(workItem.Path))
                        {
                            Log.Information($"Dropping {workItem.FileName}: source file no longer exists at dispatch time");
                            await DropMissingWorkItemAsync(workItem);
                            continue;
                        }

                        // Resolve Advanced rules/profile before reserving a slot. The old order
                        // routed using global codec/HW values and only applied the folder override
                        // afterwards, which made exact encoders and folder profiles unschedulable.
                        var policy = ResolveVideoPolicyForWorkItem(workItem, current);
                        if (!string.IsNullOrEmpty(policy.Plan.BlockingReason))
                        {
                            lock (_queueLock)
                            {
                                _workQueue.Add(workItem);
                                _workQueue.Sort((a, b) => CompareQueueOrder(a, b, _queueNewestFirst));
                            }
                            try { await _hubContext.Clients.All.SendAsync("WorkItemUpdated", workItem); } catch { }
                            deferredVideoPaths.Add(workItem.NormalizedPath);
                            continue;
                        }
                        if (policy.Plan.Action == AdvancedVideoAction.Skip)
                        {
                            await MarkDispatchSkippedAsync(workItem,
                                policy.Plan.RuleName == null ? "advanced video policy" : $"advanced video rule '{policy.Plan.RuleName}'");
                            continue;
                        }

                        var perJobOptions = policy.Options;
                        if (workItem.ForceMux && policy.Plan.Action == AdvancedVideoAction.UseSimpleSettings
                                              && perJobOptions.EncodingMode == EncodingMode.Transcode)
                            perJobOptions.EncodingMode = EncodingMode.Hybrid;

                        var deviceId = TryReserveLocalDeviceSlot(workItem, perJobOptions, out var sawEligibleDevice);
                        if (deviceId == null)
                        {
                            // No master slot fits this item (capacity full, codec
                            // mismatch, or every device disabled). Re-queue so the
                            // cluster dispatcher can route to a worker, or a future
                            // master tick retries once a slot frees up.
                            lock (_queueLock)
                            {
                                _workQueue.Add(workItem);
                                _workQueue.Sort((a, b) => CompareQueueOrder(a, b, _queueNewestFirst));
                            }
                            deferredVideoPaths.Add(workItem.NormalizedPath);
                            // Capacity deferral (an eligible device exists but is full)
                            // must keep the scheduler parked on the head of the queue —
                            // see the anyCapacityDeferral gate in the queueEmpty branch.
                            if (sawEligibleDevice) anyCapacityDeferral = true;
                            ReapOrphanedLocalReservationsIfDue();
                            continue;
                        }
                        _slotLedger?.TransitionPhase(workItem.Id, SlotPhase.Encoding);
                        // Item left the window — flag it so refill tops up from the DB.
                        Interlocked.Exchange(ref _queueWindowDirty, 1);

                        // The slot is a card: the job runs on that card's vendor, and the card
                        // id carries the node, index and driver its commands need.
                        perJobOptions.HardwareAcceleration = deviceId == "cpu" ? "none" : HardwareCards.VendorOf(deviceId);
                        perJobOptions.HardwareDevicePath   = deviceId == "cpu" ? null : GetDevicePathForDeviceId(deviceId);
                        perJobOptions.HardwareCardId       = HardwareCards.IsCardId(deviceId) ? deviceId : null;

                        // Force-mux items ("Process Item" / "Process Directory") dispatch as Hybrid even
                        // when the global mode is Transcode, so an at-target file is mux-passed instead of
                        // being dropped by the pre-dispatch skip gate below. The upgraded mode flows into
                        // the encode (ConvertVideoAsync), giving a video-copy remux to the target container.
                        if (workItem.ForceMux && policy.Plan.Action == AdvancedVideoAction.UseSimpleSettings
                                              && perJobOptions.EncodingMode == EncodingMode.Transcode)
                            perJobOptions.EncodingMode = EncodingMode.Hybrid;

                        // Pre-dispatch finalisation: resolve any missing OriginalLanguage live,
                        // merge it into the per-job keep lists, and re-run the skip ladder under
                        // the merged options. Keeps every "should this still encode?" decision in
                        // the dispatcher — workers are only ever handed items that genuinely need
                        // to encode. Catches three cases the queue couldn't pre-vet:
                        //   • Legacy DB rows queued before the OriginalLanguage cache existed.
                        //   • Settings toggled between AddFileAsync and dispatch (eg. user flipped
                        //     KeepOriginalLanguage on after the file was already queued).
                        //   • Force-adds that bypass parts of AddFileAsync's skip ladder.
                        if (!await FinaliseForDispatchAsync(workItem, perJobOptions, CancellationToken.None))
                        {
                            await MarkDispatchSkippedAsync(workItem, "pre-dispatch check — file already meets target under current options");
                            // Release the ledger reservation we made above for this item —
                            // the encode is being skipped, so the slot must go back to the pool.
                            _slotLedger?.Release(workItem.Id, ReleaseReason.NoSavings);
                            continue;
                        }

                        // Cancel/Stop race: a Pending → Cancelled transition could have landed during
                        // FinaliseForDispatchAsync's awaits. Re-check the workItem.Status before
                        // committing to dispatch — without this, ProcessWorkItemAsync's unconditional
                        // Status = Processing assignment would clobber the user's cancel.
                        if (workItem.Status is WorkItemStatus.Cancelled or WorkItemStatus.Stopped)
                        {
                            Log.Information($"Dropping {workItem.FileName}: cancelled/stopped during dispatch finalisation");
                            UnregisterWorkItem(workItem.Id);
                            _slotLedger?.Release(workItem.Id, ReleaseReason.Cancelled);
                            try { await _hubContext.Clients.All.SendAsync("WorkItemRemoved", workItem.Id); } catch { /* SignalR errors are non-fatal */ }
                            continue;
                        }

                        // Pre-register the active job synchronously before spawning so
                        // cancellation can find the running ffmpeg process (slot accounting
                        // itself is now in the ledger; _activeLocalJobs is purely for
                        // process-kill plumbing).
                        var active = new ActiveLocalJob
                        {
                            Item     = workItem,
                            Cts      = new CancellationTokenSource(),
                            DeviceId = deviceId,
                        };
                        _activeLocalJobs[workItem.Id] = active;
                        workItem.DispatchedDeviceId = deviceId;

                        // Wrap the local encode so the ledger is released exactly once
                        // when it finishes, regardless of success / failure / cancel.
                        // ProcessWorkItemAsync owns _activeLocalJobs cleanup in its
                        // own finally — the ledger release is layered above.
                        var capturedVideoItem   = workItem;
                        var capturedVideoLedger = _slotLedger;
                        var jobTask = Task.Run(async () =>
                        {
                            try { await ProcessWorkItemAsync(capturedVideoItem, perJobOptions, active); }
                            finally
                            {
                                capturedVideoLedger?.Release(capturedVideoItem.Id, ReleaseReason.Completed);
                                // Stopped for a stream: requeued only now, after its own release — the same id
                                // re-dispatched earlier would have had its new slot released here.
                                if (_preemptedLocal.TryRemove(capturedVideoItem.Id, out _))
                                    await RequeuePreemptedLocalAsync(capturedVideoItem);
                                WakeScheduler();
                            }
                        });
                        inflight.Add(jobTask);
                        handedToJobTask = true;
                    }
                    catch (Exception ex) when (!handedToJobTask)
                    {
                        // Recover in place instead of unwinding the scheduler: release the
                        // slot reservation (idempotent no-op if none was made yet), requeue
                        // the item, and move on. Deferring the item paces any repeat throw
                        // to one retry per scheduler-progress event.
                        RecoverFailedLocalDispatch(workItem, ex);
                        deferredVideoPaths.Add(workItem.NormalizedPath);
                    }
                }
                catch (Exception ex)
                {
                    Log.Error($"Scheduler iteration failed — recovering: {ex}");
                    await Task.Delay(1000);
                }
            }

            // Drain remaining inflight before releasing the scheduler lock so
            // a follow-up ProcessQueueAsync call can't reschedule items that
            // are still finishing on disk.
            if (inflight.Count > 0)
                await Task.WhenAll(inflight.Select(t => t.ContinueWith(_ => { }, TaskScheduler.Default)));
        }
        finally
        {
            _processingLock.Release();
        }
    }

    /// <summary>
    ///     Recovery path for a local dispatch that threw after its work item left
    ///     <see cref="_workQueue"/> (and possibly after a ledger slot was reserved).
    ///     Releases the reservation (idempotent — no-op when nothing was reserved yet),
    ///     drops any pre-registered active-job entry, and puts the item back in the
    ///     queue so it stays dispatchable — or unregisters it if it went terminal
    ///     mid-dispatch. Never throws: this runs inside the scheduler's recovery catch.
    /// </summary>
    internal void RecoverFailedLocalDispatch(WorkItem workItem, Exception ex)
    {
        Log.Warning($"Dispatch failed for {workItem.FileName} — releasing slot and requeueing: {ex.Message}");

        try
        {
            _slotLedger?.Release(workItem.Id, ReleaseReason.DispatchThrew);
            _activeLocalJobs.TryRemove(workItem.Id, out _);

            if (workItem.Status == WorkItemStatus.Pending)
            {
                lock (_queueLock)
                {
                    if (!_workQueue.Contains(workItem))
                    {
                        _workQueue.Add(workItem);
                        _workQueue.Sort((a, b) => CompareQueueOrder(a, b, _queueNewestFirst));
                    }
                }
            }
            else
            {
                UnregisterWorkItem(workItem.Id);
            }
        }
        catch (Exception cleanupEx)
        {
            Log.Warning($"Dispatch recovery for {workItem.FileName} failed: {cleanupEx.Message}");
        }
    }

    /// <summary>
    ///     Minimum age before a local reservation with no backing active job counts as
    ///     orphaned. Must comfortably exceed the reserve→register window in the dispatch
    ///     path (normally milliseconds; up to ~15s when the pre-dispatch original-language
    ///     lookup is slow).
    /// </summary>
    private static readonly TimeSpan OrphanReservationGrace = TimeSpan.FromMinutes(2);

    private DateTime _lastOrphanReapUtc = DateTime.MinValue;

    /// <summary>
    ///     Rate-limited (60s) wrapper around <see cref="ReapOrphanedLocalReservations"/>.
    ///     Called at scheduler entry and whenever a video slot reservation fails — the
    ///     exact moments a leaked reservation would manifest as "device full forever".
    /// </summary>
    private void ReapOrphanedLocalReservationsIfDue()
    {
        var now = DateTime.UtcNow;
        if (now - _lastOrphanReapUtc < TimeSpan.FromSeconds(60)) return;
        _lastOrphanReapUtc = now;
        ReapOrphanedLocalReservations(OrphanReservationGrace);
    }

    /// <summary>
    ///     Safety net beneath the dispatch-path exception recovery: releases any LOCAL
    ///     ledger reservation that has no backing entry in <see cref="_activeLocalJobs"/>
    ///     and is older than <paramref name="grace"/>. Live local encodes always have such
    ///     an entry (registered before their job task spawns, removed after the job's
    ///     finally releases the ledger), so an unbacked reservation past the grace window
    ///     is a leak that would otherwise hold its device slot until app restart. Remote
    ///     reservations are owned by ClusterService's reconciliation and are never touched.
    /// </summary>
    /// <returns>The number of reservations released.</returns>
    internal int ReapOrphanedLocalReservations(TimeSpan grace)
    {
        if (_slotLedger == null) return 0;

        int reaped = 0;
        var cutoff = DateTime.UtcNow - grace;
        foreach (var r in _slotLedger.EnumerateAll())
        {
            // Playback chunk reservations belong to the media server's chunk executor, which always releases them;
            // they never have an _activeLocalJobs entry and must never be reaped as leaked batch slots.
            if (r.Class != SlotClass.Batch) continue;
            if (!string.Equals(r.NodeId, _localNodeId, StringComparison.Ordinal)) continue;
            if (_activeLocalJobs.ContainsKey(r.JobId)) continue;
            if (r.ReservedAt > cutoff || r.PhaseEnteredAt > cutoff) continue;

            Log.Warning($"SlotLedger: Reaping orphaned local reservation {r.JobId} ({r.FileName ?? "?"}) on " +
                        $"{r.DeviceId} — reserved {(DateTime.UtcNow - r.ReservedAt).TotalMinutes:F1} min ago with no active job");
            _slotLedger.Release(r.JobId, ReleaseReason.StaleReservation);
            reaped++;
        }
        return reaped;
    }

    /// <summary>
    ///     Selects the first locally eligible video that has not already failed local
    ///     routing during this scheduler pass. Queue ordering is preserved by the caller.
    ///     Both exclusion sets are keyed by <see cref="WorkItem.NormalizedPath"/> —
    ///     stable across window rehydration, unlike <see cref="WorkItem.Id"/>.
    /// </summary>
    internal static WorkItem? SelectNextLocalVideoCandidate(
        IEnumerable<WorkItem> queue,
        IReadOnlySet<string> deferredPaths,
        Func<WorkItem, bool>? shouldSkipLocal = null,
        Func<string, bool>? isPathClaimed = null) =>
        queue.FirstOrDefault(item =>
            item.Kind == MediaKind.Video
            && item.Status == WorkItemStatus.Pending
            && !deferredPaths.Contains(item.NormalizedPath)
            && (isPathClaimed == null || !isPathClaimed(item.NormalizedPath))
            && (shouldSkipLocal == null || !shouldSkipLocal(item)));

    /// <summary>
    ///     Picks the first hwaccel-eligible device for <paramref name="workItem"/>
    ///     and atomically reserves a slot on it via the shared
    ///     <see cref="SlotLedger"/>. Returns the chosen device id on success,
    ///     <see langword="null"/> when every eligible device is disabled, full,
    ///     or codec-mismatched — in which case the caller is expected to
    ///     re-queue and let either the cluster dispatcher (workers) or a
    ///     future tick (master slot freed) try again.
    ///
    ///     <para>Capacity is owned by the ledger's resolver, which honours
    ///     the user's per-device <c>MaxConcurrency</c> overrides and falls
    ///     back to <see cref="HardwareDevice.DefaultConcurrency"/>; CPU is
    ///     hard-capped at 1 inside <c>EffectiveDeviceCapacity</c>.</para>
    ///
    ///     <para>CPU rules:
    ///     <list type="bullet">
    ///         <item><c>none</c> (Software): CPU is the only acceptable slot.</item>
    ///         <item><c>auto</c> on a machine where no hardware encoder supports the requested codec:
    ///               CPU is the auto-fallback. Mirrors <c>VideoJobRouter</c>'s
    ///               <c>nodeHasUsableHardware</c> predicate for the cluster path, so a node with
    ///               hardware that can't do the chosen codec (e.g. UHD 630 + AV1) falls back to
    ///               software instead of deadlocking the queue.</item>
    ///         <item>Anything else: CPU is excluded so jobs queue rather than spilling onto a slow software encode.</item>
    ///     </list></para>
    /// </summary>
    /// <param name="sawEligibleDevice">
    ///     Set when at least one device passed the eligibility + codec gates and a
    ///     reserve was actually attempted. Lets the caller distinguish a CAPACITY
    ///     failure (device fits but is full right now — retry when a slot frees;
    ///     must NOT rotate the queue window away from the head) from a PERMANENT
    ///     one (no device can ever serve this item — rotation/deferral to the
    ///     cluster is appropriate).
    /// </param>
    private string? TryReserveLocalDeviceSlot(WorkItem workItem, EncoderOptions options, out bool sawEligibleDevice)
    {
        sawEligibleDevice = false;
        if (_slotLedger == null) return null;

        var devices = GetDetectedDevices();
        if (devices.Count == 0) return null;

        var exactEncoder = workItem.VideoPlan?.ExplicitEncoder;
        var hwPref = (options.HardwareAcceleration ?? "auto").ToLowerInvariant();
        bool hasHardwareThatCanEncode = devices.Any(d =>
            d.DeviceId != "cpu" && DeviceCanEncode(d.DeviceId, workItem, options));
        // For an explicit vendor pick, can *that* vendor's device actually encode this
        // codec? False when the vendor isn't detected (e.g. AMD on Linux that failed to
        // register) or is present but lacks the codec (e.g. AV1 on a pre-RDNA3 Radeon) —
        // either way CPU becomes an eligible software fallback below.
        bool selectedVendorCanEncode = devices.Any(d =>
            d.DeviceId != "cpu"
            && HardwareCards.MatchesPreference(d.DeviceId, hwPref)
            && DeviceCanEncode(d.DeviceId, workItem, options));

        // Most free slots first (ties in detection order) — the cluster router's headroom
        // rule — so jobs spread across cards instead of filling the first one.
        foreach (var device in OrderByFreeLocalSlots(devices))
        {
            if (!string.IsNullOrWhiteSpace(exactEncoder))
            {
                if (!device.Encoders.Contains(exactEncoder, StringComparer.OrdinalIgnoreCase)) continue;
            }
            else if (!IsDeviceEligibleUnderHwPref(device.DeviceId, hwPref, hasHardwareThatCanEncode, selectedVendorCanEncode)) continue;

            // Skip devices that can't encode this item's target codec —
            // the ledger only cares about capacity, not codec compatibility.
            if (!DeviceCanEncode(device.DeviceId, workItem, options)) continue;

            // Atomic capacity check + reserve. Returns false when the device
            // is at capacity (MaxConcurrency / DefaultConcurrency / cpu=1)
            // or disabled (resolver returns 0).
            sawEligibleDevice = true;
            if (_slotLedger.TryReserve(_localNodeId, device.DeviceId, workItem.Id, workItem.FileName))
            {
                workItem.WaitReason = null;
                // Surface a warning when a job lands on CPU because the selected (or
                // auto) hardware can't encode the codec — under "auto" no detected device
                // does the codec, under an explicit vendor that vendor can't (absent, or
                // present-but-incapable, e.g. AV1 on a pre-RDNA3 Radeon). Without this the
                // user just sees jobs run slowly (or, before the broader fix, not at all
                // under an explicit vendor) with no signal — the GitHub issue that
                // motivated the original auto-fallback called out "no errors reported to
                // help track down the cause", and that report came in via stdout only,
                // which Serilog never captured. Route it through the structured logger so
                // it lands in the log file the user actually reads, and emit a per-item
                // TranscodingLog line so the reason shows on that item in the UI.
                if (string.IsNullOrWhiteSpace(exactEncoder) && device.DeviceId == "cpu" && hwPref != "none")
                {
                    var codec = (options.Codec ?? "").ToLowerInvariant();
                    var fallbackEncoder = GetSoftwareFallbackEncoder(options);
                    var message = hwPref == "auto"
                        ? $"No hardware encoder for '{codec}' on any detected device — " +
                          $"using software fallback ({fallbackEncoder}). Encodes will be significantly slower."
                        : $"Hardware acceleration '{hwPref}' can't encode '{codec}' on this machine " +
                          $"(device not detected, or no hardware {codec} encoder) — using software fallback " +
                          $"({fallbackEncoder}). Encodes will be significantly slower.";

                    // Dedupe the global log line per (vendor, codec) so a long queue of
                    // identical fallbacks doesn't spam the log file every dispatch.
                    if (_loggedAutoCpuFallback.Add($"{hwPref}:{codec}"))
                    {
                        Log.Information(message);
                        _log?.LogWarning("{Message}", message);
                    }
                    // Per-item line (not deduped) so each affected item explains itself.
                    _ = LogAsync(workItem.Id, message);
                }
                return device.DeviceId;
            }
        }
        if (!string.IsNullOrWhiteSpace(exactEncoder)
            && !devices.Any(d => d.Encoders.Contains(exactEncoder, StringComparer.OrdinalIgnoreCase)))
            workItem.WaitReason = $"Waiting for exact encoder {exactEncoder}; it is not available on any local device.";
        else if (workItem.VideoPlan is { IsAdvanced: true })
            workItem.WaitReason = $"Waiting for an available local encoder/device slot supporting {VideoSourceFacts.NormalizeCodec(options.Codec)}.";
        return null;
    }

    /// <summary>
    ///     Pure hw-vs-CPU gating predicate, extracted from
    ///     <see cref="TryReserveLocalDeviceSlot"/> so it can be exercised by unit
    ///     tests without standing up a slot ledger or detected-device list. Encodes
    ///     the eligibility ladder used by both the local-master dispatcher and
    ///     (in spirit) <c>VideoJobRouter.ScoreSlot</c> for cluster routing.
    ///
    ///     <para><paramref name="selectedVendorCanEncode"/> only matters for an explicit
    ///     vendor preference: it is <see langword="true"/> when the chosen vendor's device
    ///     is present, enabled, and able to encode the requested codec. When it is
    ///     <see langword="false"/> — the vendor isn't detected at all (e.g. an AMD GPU on
    ///     Linux that didn't register), or is present but can't do the codec (e.g. AV1 on
    ///     a pre-RDNA3 Radeon) — CPU becomes an eligible software fallback so the queue
    ///     keeps moving instead of stalling forever. The caller surfaces a warning when
    ///     this happens. A vendor device that <em>can</em> do the codec but is merely busy
    ///     keeps <paramref name="selectedVendorCanEncode"/> <see langword="true"/>, so the
    ///     job still queues for the GPU rather than silently spilling onto a slow software
    ///     encode.</para>
    /// </summary>
    internal static bool IsDeviceEligibleUnderHwPref(
        string deviceId,
        string hwPref,
        bool hasHardwareThatCanEncode,
        bool selectedVendorCanEncode)
    {
        bool isCpu = deviceId == "cpu";
        bool specificVendor = hwPref != "none" && hwPref != "auto";

        if (hwPref == "none" && !isCpu) return false;                              // Software ⇒ CPU only
        if (specificVendor && isCpu) return !selectedVendorCanEncode;              // Specific vendor ⇒ CPU only as a fallback when that vendor can't serve the codec
        if (hwPref == "auto" && isCpu && hasHardwareThatCanEncode) return false;   // Auto with usable HW ⇒ never CPU
        if (specificVendor && !isCpu
            && !HardwareCards.MatchesPreference(deviceId, hwPref)) return false;     // Specific vendor (or card) must match
        return true;
    }

    /// <summary>
    ///     <see langword="true"/> if a local device can encode the work item under
    ///     the current options. Validates codec support: hardware devices may
    ///     not advertise every codec, but CPU always does. Wraps the codec
    ///     name aliasing the rest of the codebase uses (h265/hevc, h264/avc).
    ///     Also keeps an HDR source off a device that would lose its HDR (Rockchip
    ///     MPP is 8-bit only) while tone mapping is off.
    /// </summary>
    private bool DeviceCanEncode(string deviceId, WorkItem workItem, EncoderOptions options)
    {
        var device = GetDetectedDevices().FirstOrDefault(d => d.DeviceId == deviceId);
        return CanDeviceServeItem(device, deviceId, options.Codec, workItem.SourceIsHdr, options.TonemapHdrToSdr,
                                  exactEncoderPinned: !string.IsNullOrWhiteSpace(workItem.VideoPlan?.ExplicitEncoder));
    }

    /// <summary>
    ///     Pure form of <see cref="DeviceCanEncode"/>: the codec match, and — unless the user
    ///     pinned an exact encoder, which is never second-guessed — no HDR source with tone
    ///     mapping off on an 8-bit-only device.
    /// </summary>
    internal static bool CanDeviceServeItem(HardwareDevice? device, string deviceId, string? codec,
                                            bool sourceIsHdr, bool tonemapHdrToSdr, bool exactEncoderPinned) =>
        CanDeviceEncodeCodec(device, deviceId, codec)
        && (device == null || exactEncoderPinned || HardwareCards.KeepsSourceDynamicRange(device, sourceIsHdr, tonemapHdrToSdr));

    /// <summary>
    ///     <paramref name="devices"/> ordered by free local batch slots, most first, ties in
    ///     detection order. Capacity is the configured cap (card setting, else its vendor's,
    ///     else the device default; 0 when disabled; CPU 1) — what the ledger enforces.
    /// </summary>
    internal IEnumerable<HardwareDevice> OrderByFreeLocalSlots(List<HardwareDevice> devices)
    {
        int Free(HardwareDevice device)
        {
            int capacity;
            if (device.DeviceId == "cpu") capacity = 1;
            else
            {
                var (enabled, maxOverride) = _localDeviceSettingsProvider?.Invoke(device.DeviceId) ?? (true, (int?)null);
                capacity = !enabled ? 0 : Math.Max(0, maxOverride ?? device.DefaultConcurrency);
            }
            return capacity - (_slotLedger?.UsedDeviceSlots(_localNodeId, device.DeviceId) ?? 0);
        }
        return devices.Select((device, order) => (device, order, free: Free(device)))
                      .OrderByDescending(entry => entry.free)
                      .ThenBy(entry => entry.order)
                      .Select(entry => entry.device)
                      .ToList();
    }

    /// <summary>
    ///     Pure codec-vs-device match, extracted from <see cref="DeviceCanEncode"/>
    ///     so it can be unit-tested without standing up the detected-device list.
    ///     CPU (no detected device row) is treated as always-capable. Unknown codecs
    ///     return <see langword="true"/> so the value is handed to ffmpeg untouched
    ///     rather than synthesising a refusal.
    /// </summary>
    internal static bool CanDeviceEncodeCodec(HardwareDevice? device, string deviceId, string? codec)
    {
        if (device == null) return deviceId == "cpu";

        var codecLc = (codec ?? "").ToLowerInvariant();
        var key = codecLc switch
        {
            "hevc" or "h265" => "h265",
            "avc"  or "h264" => "h264",
            "av1"            => "av1",
            _                => codecLc,
        };
        if (string.IsNullOrEmpty(key)) return true; // unknown codec — let ffmpeg decide
        return device.SupportedCodecs.Any(c => c.Equals(key, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    ///     Transitions a work item to Processing, runs the conversion bound to
    ///     the supplied <see cref="ActiveLocalJob"/>, and handles success /
    ///     failure outcomes. The active-jobs registry entry is removed in the
    ///     finally block so the next iteration of <see cref="ProcessQueueAsync"/>
    ///     sees the slot as free.
    ///     On cancellation, cleans up the partial output file. On failure,
    ///     increments the DB failure count.
    /// </summary>
    private async Task ProcessWorkItemAsync(WorkItem workItem, EncoderOptions options, ActiveLocalJob active)
    {
        // Set when the per-job watchdog (not the user) cancels the CTS, so the
        // cancellation catch below can record a Failed outcome. Without this the
        // item stays in Processing forever in standalone mode — only the cluster
        // master's stuck-item watchdog would ever rescue it.
        bool watchdogFired = false;

        try
        {
            workItem.Status = WorkItemStatus.Processing;
            workItem.StartedAt = DateTime.UtcNow;
            workItem.Progress = 0;
            await _hubContext.Clients.All.SendAsync("WorkItemUpdated", workItem);
            await _mediaFileRepo.SetStatusAsync(Path.GetFullPath(workItem.Path), MediaFileStatus.Processing);

            if (_notificationService != null && ShouldDispatchExternal)
                _ = _notificationService.NotifyEncodeStartedAsync(Path.GetFileName(workItem.Path));

            // Lazy probe: items restored from DB on startup don't have probe data yet
            if (workItem.Probe == null)
            {
                workItem.Probe = await _ffprobeService.ProbeAsync(workItem.Path);
                if (workItem.Length <= 0 && workItem.Probe?.Format?.Duration != null)
                    workItem.Length = _ffprobeService.DurationStringToSeconds(workItem.Probe.Format.Duration);
            }

            // Per-job watchdog: aborts the job if no log line, status change, or progress
            // tick has refreshed LastUpdatedAt for 15 minutes. Defends against hangs in
            // pre-encode stages (hardware-accel detection, FFprobe, crop-detect) that
            // wouldn't be caught by FFmpeg's own no-output stall detection. Holds off while
            // JobWatchdog is off, for hardware so slow a step can outlast it.
            using var watchdogCts = new CancellationTokenSource();
            var watchdogTask = Task.Run(async () =>
            {
                try
                {
                    while (!watchdogCts.IsCancellationRequested)
                    {
                        await Task.Delay(TimeSpan.FromSeconds(30), watchdogCts.Token);
                        if (!JobWatchdogOn(options)) continue;
                        if ((DateTime.UtcNow - workItem.LastUpdatedAt) > TimeSpan.FromMinutes(15))
                        {
                            await LogAsync(workItem.Id, "Watchdog: no progress for 15 min — aborting job");
                            watchdogFired = true;
                            active.Cts.Cancel();
                            return;
                        }
                    }
                }
                catch (OperationCanceledException) { }
            });

            try
            {
                await ConvertVideoAsync(workItem, options, cancellationToken: active.Cts.Token);
            }
            finally
            {
                watchdogCts.Cancel();
                try { await watchdogTask; } catch { }
            }

            // Stopped for a stream just as it finished: its result stands and it is not requeued.
            _preemptedLocal.TryRemove(workItem.Id, out _);

            // ConvertVideoAsync's internal fail paths (e.g. truncation detection) call
            // MarkWorkItemFailed and return without throwing. Don't overwrite Failed status
            // with Completed in that case.
            if (workItem.Status != WorkItemStatus.Failed)
            {
                // Distinguish a kept encode from a discarded "no savings" outcome. The flag
                // is set by ConvertVideoAsync's no-keep branch; without this, a discarded
                // local encode would land in Completed and feed the same Re-evaluate
                // flip-back loop the cluster path used to.
                bool noSavings = workItem.LastEncodeProducedNoSavings;
                workItem.Status = noSavings ? WorkItemStatus.NoSavings : WorkItemStatus.Completed;
                workItem.CompletedAt = DateTime.UtcNow;
                workItem.Progress = 100;
                Interlocked.Increment(ref _localCompletedJobs);
                await _mediaFileRepo.SetStatusAndLastEncodedAtAsync(
                    Path.GetFullPath(workItem.Path),
                    noSavings ? MediaFileStatus.NoSavings : MediaFileStatus.Completed,
                    DateTime.UtcNow);

                if (!noSavings && ShouldDispatchExternal)
                {
                    if (_notificationService != null)
                        _ = _notificationService.NotifyEncodeCompletedAsync(Path.GetFileName(workItem.Path), workItem.OutputSize);
                    if (_integrationService != null)
                    {
                        _ = _integrationService.TriggerRescansAsync(workItem.Path, workItem.Kind);
                        if (ReplacesOriginal(workItem, options))
                            _integrationService.QueueArrRescan(workItem.Path, workItem.Kind);
                    }
                }

                // Append to the analytics ledger. Failure is non-fatal — the
                // dashboard is best-effort. We classify by encoded vs original
                // size: if encoded >= original, ConvertVideoAsync discarded
                // the output and the row records "NoSavings" so the dashboard
                // still attributes the encode time/device-utilization but
                // doesn't credit savings.
                _ = RecordLocalEncodeHistoryAsync(workItem, options, active.DeviceId);
            }
        }
        catch (OperationCanceledException)
        {
            // Cancelled — clean up partial output. For a user cancel/stop the status was
            // already set by CancelWorkItemAsync/StopWorkItemAsync; for a watchdog abort
            // nobody set a terminal status, so record the failure here or the item is a
            // Processing zombie until restart.
            var outputPath = GetOutputPath(workItem, options);
            try { await _fileService.FileDeleteAsync(outputPath); } catch { }

            if (watchdogFired && !_preemptedLocal.ContainsKey(workItem.Id))
                await RecordWatchdogFailureAsync(workItem);
        }
        catch (Exception ex) when (_preemptedLocal.ContainsKey(workItem.Id))
        {
            // Stopped for a stream: whatever the stop broke is not a failure (the dispatcher requeues it).
            Log.Information($"Streams first: {workItem.FileName} ended while stopping for a stream ({ex.Message})");
        }
        catch (Exception ex)
        {
            Interlocked.Increment(ref _localFailedJobs);
            workItem.Status = WorkItemStatus.Failed;
            workItem.ErrorMessage = ex.Message;
            workItem.CompletedAt = DateTime.UtcNow;
            await _mediaFileRepo.IncrementFailureCountAsync(Path.GetFullPath(workItem.Path), ex.Message);

            if (_notificationService != null && ShouldDispatchExternal)
                _ = _notificationService.NotifyEncodeFailedAsync(Path.GetFileName(workItem.Path), ex.Message);
        }
        finally
        {
            _activeLocalJobs.TryRemove(workItem.Id, out _);
            try { active.Cts.Dispose(); } catch { }
        }

        await _hubContext.Clients.All.SendAsync("WorkItemUpdated", workItem);
    }

    /******************************************************************
     *  Streams first
     ******************************************************************/

    /// <summary>
    ///     Local video jobs stopped to free their encoder for a stream: the dispatcher requeues each once its job task has
    ///     unwound (<see cref="RequeuePreemptedLocalAsync"/>); none counts as failed.
    /// </summary>
    private readonly ConcurrentDictionary<string, byte> _preemptedLocal = new(StringComparer.Ordinal);

    /// <summary>
    ///     Whether the local job <paramref name="jobId"/> may be stopped for a stream, and its progress: a video encode whose
    ///     ffmpeg is running (not probing, extracting or placing its output), not a mux-only pass, not already stopping.
    ///     The caller adds the progress bound. In-memory only (called under the playback scheduler's lock).
    /// </summary>
    /// <param name="jobId"> The work item id (its slot-ledger row). </param>
    /// <param name="progress"> Its encode progress (0–100). </param>
    internal bool DescribePreemptableLocalJob(string jobId, out int progress)
    {
        progress = 0;
        if (!_activeLocalJobs.TryGetValue(jobId, out var active) || _preemptedLocal.ContainsKey(jobId)) return false;
        var item = active.Item;
        if (item == null || item.Kind != MediaKind.Video || item.Status != WorkItemStatus.Processing || IsVideoCopyPass(item)) return false;
        try
        {
            if (active.Process is not { } process || process.HasExited) return false;
        }
        catch (InvalidOperationException)
        {
            return false;                                           // not started yet
        }
        progress = item.Progress;
        return true;
    }

    /// <summary>
    ///     Whether <paramref name="item"/>'s encode copies the video (a mux pass: its encoder is <c>copy</c>, set before ffmpeg
    ///     starts) — no encoder session to free for a stream, and quick to finish. <see cref="WorkItem.ForceMux"/> is not this:
    ///     it only marks a user-queued item, which may well re-encode.
    /// </summary>
    /// <param name="item"> The work item. </param>
    internal static bool IsVideoCopyPass(WorkItem item) => string.Equals(item.VideoEncoderName, "copy", StringComparison.OrdinalIgnoreCase);

    /// <summary> Why <see cref="DescribePreemptableLocalJob"/> refuses <paramref name="jobId"/> (the "stream could stop nothing" log line). </summary>
    /// <param name="jobId"> The work item id. </param>
    internal string WhyNotPreemptableLocalJob(string jobId)
    {
        if (!_activeLocalJobs.TryGetValue(jobId, out var active)) return "it has no running local job";
        if (_preemptedLocal.ContainsKey(jobId)) return "it is already stopping";
        var item = active.Item;
        if (item == null) return "it has no work item";
        if (item.Kind != MediaKind.Video) return "it is not a video";
        if (item.Status != WorkItemStatus.Processing) return $"it is {item.Status}";
        if (IsVideoCopyPass(item)) return "it is a mux-only pass (video copied)";
        try
        {
            if (active.Process is not { } process) return "no ffmpeg runs for it now";
            if (process.HasExited) return "its ffmpeg has exited (placing its output)";
        }
        catch (InvalidOperationException)
        {
            return "its ffmpeg has not started";
        }
        return "it may be stopped";
    }

    /// <summary>
    ///     Stops the local job <paramref name="jobId"/> for a stream: its token is cancelled (the ffmpeg runner kills ffmpeg and
    ///     throws), and once its job task unwinds the dispatcher requeues it as pending — no failure, no retry count.
    ///     Returns at once (called under the playback scheduler's lock).
    /// </summary>
    /// <param name="jobId"> The work item id. </param>
    internal bool PreemptLocalJob(string jobId)
    {
        if (!_activeLocalJobs.TryGetValue(jobId, out var active) || !_preemptedLocal.TryAdd(jobId, 0)) return false;
        _ = Task.Run(() =>
        {
            try { active.Cts.Cancel(); }
            catch (ObjectDisposedException) { /* it already ended */ }
        });
        return true;
    }

    /// <summary>
    ///     Puts a local job stopped for a stream back in the queue as pending — status Queued in the database, no failure
    ///     count — with the reason on its card and in its log. A job the user cancelled or stopped meanwhile stays so.
    /// </summary>
    /// <param name="item"> The work item. </param>
    internal async Task RequeuePreemptedLocalAsync(WorkItem item)
    {
        try
        {
            if (item.Status is not WorkItemStatus.Processing and not WorkItemStatus.Pending) return;
            item.Progress     = 0;
            item.ErrorMessage = null;
            item.WaitReason   = StreamPreemption.Reason;            // until it is dispatched again
            await _mediaFileRepo.SetStatusAsync(Path.GetFullPath(item.Path), MediaFileStatus.Queued);
            RequeueWorkItem(item, silent: true);
            await NotifyQueueChangedAsync();                         // the pending list (DB-sourced) shows it again
            await LogAsync(item.Id, StreamPreemption.Reason);
            Log.Information($"Streams first: {item.FileName} — {StreamPreemption.Reason}");
            await _hubContext.Clients.All.SendAsync("WorkItemUpdated", item);
        }
        catch (Exception ex)
        {
            Log.Warning($"Streams first: requeueing {item.FileName} failed: {ex.Message}");
        }
    }

    /// <summary>
    ///     Puts a remote job the master stopped for a stream back in the queue (after <c>ClusterService</c> cancelled it on its
    ///     node and released its slot): pending, status Queued, no failure, the reason on its card and in its log.
    /// </summary>
    /// <param name="item"> The work item. </param>
    internal async Task RequeuePreemptedRemoteAsync(WorkItem item)
    {
        item.Progress     = 0;
        item.ErrorMessage = null;
        item.WaitReason   = StreamPreemption.Reason;                // until it is dispatched again
        await _mediaFileRepo.ClearRemoteAssignmentAsync(Path.GetFullPath(item.Path), MediaFileStatus.Queued);
        RequeueWorkItem(item, silent: true);
        await NotifyQueueChangedAsync();
        await LogAsync(item.Id, StreamPreemption.Reason);
        Log.Information($"Streams first: {item.FileName} — {StreamPreemption.Reason}");
        await _hubContext.Clients.All.SendAsync("WorkItemUpdated", item);
    }

    /// <summary>
    ///     Music-only counterpart to <see cref="ProcessWorkItemAsync"/>. Drives the
    ///     status/hub/watchdog plumbing around <see cref="ConvertMusicAsync"/> and
    ///     records analytics on completion. The dedicated music slot semaphore is
    ///     released by the dispatcher's wrapping continuation, not this method.
    /// </summary>
    private async Task ProcessMusicWorkItemAsync(WorkItem workItem, EncoderOptions options, ActiveLocalJob active)
    {
        // See ProcessWorkItemAsync — distinguishes a watchdog abort (must be
        // recorded as Failed) from a user cancel (status already set).
        bool watchdogFired = false;

        try
        {
            workItem.Status    = WorkItemStatus.Processing;
            workItem.StartedAt = DateTime.UtcNow;
            workItem.Progress  = 0;
            await _hubContext.Clients.All.SendAsync("WorkItemUpdated", workItem);
            await _mediaFileRepo.SetStatusAsync(Path.GetFullPath(workItem.Path), MediaFileStatus.Processing);

            if (_notificationService != null && ShouldDispatchExternal)
                _ = _notificationService.NotifyEncodeStartedAsync(Path.GetFileName(workItem.Path));

            if (workItem.Probe == null)
            {
                workItem.Probe = await _ffprobeService.ProbeAsync(workItem.Path);
                if (workItem.Length <= 0 && workItem.Probe?.Format?.Duration != null)
                    workItem.Length = _ffprobeService.DurationStringToSeconds(workItem.Probe.Format.Duration);
            }

            // Same per-job watchdog as ProcessWorkItemAsync, held off by JobWatchdog.
            using var watchdogCts = new CancellationTokenSource();
            var watchdogTask = Task.Run(async () =>
            {
                try
                {
                    while (!watchdogCts.IsCancellationRequested)
                    {
                        await Task.Delay(TimeSpan.FromSeconds(30), watchdogCts.Token);
                        if (!JobWatchdogOn(options)) continue;
                        if ((DateTime.UtcNow - workItem.LastUpdatedAt) > TimeSpan.FromMinutes(15))
                        {
                            await LogAsync(workItem.Id, "Watchdog: no music progress for 15 min — aborting job");
                            watchdogFired = true;
                            active.Cts.Cancel();
                            return;
                        }
                    }
                }
                catch (OperationCanceledException) { }
            });

            try
            {
                await ConvertMusicAsync(workItem, options, active.Cts.Token);
            }
            finally
            {
                watchdogCts.Cancel();
                try { await watchdogTask; } catch { }
            }

            if (workItem.Status != WorkItemStatus.Failed)
            {
                bool noSavings = workItem.LastEncodeProducedNoSavings;
                workItem.Status = noSavings ? WorkItemStatus.NoSavings : WorkItemStatus.Completed;
                workItem.CompletedAt = DateTime.UtcNow;
                workItem.Progress = 100;
                Interlocked.Increment(ref _localCompletedJobs);
                await _mediaFileRepo.SetStatusAndLastEncodedAtAsync(
                    Path.GetFullPath(workItem.Path),
                    noSavings ? MediaFileStatus.NoSavings : MediaFileStatus.Completed,
                    DateTime.UtcNow);

                if (!noSavings && ShouldDispatchExternal)
                {
                    if (_notificationService != null)
                        _ = _notificationService.NotifyEncodeCompletedAsync(Path.GetFileName(workItem.Path), workItem.OutputSize);
                    if (_integrationService != null)
                    {
                        _ = _integrationService.TriggerRescansAsync(workItem.Path, workItem.Kind);
                        if (ReplacesOriginal(workItem, options))
                            _integrationService.QueueArrRescan(workItem.Path, workItem.Kind);
                    }
                }

                _ = RecordLocalEncodeHistoryAsync(workItem, options, active.DeviceId);
            }
        }
        catch (OperationCanceledException)
        {
            // Cancelled — clean up partial output if it exists.
            try
            {
                var outputPath = GetMusicOutputPath(workItem, options);
                await _fileService.FileDeleteAsync(outputPath);
            }
            catch { }

            if (watchdogFired)
                await RecordWatchdogFailureAsync(workItem);
        }
        catch (Exception ex)
        {
            Interlocked.Increment(ref _localFailedJobs);
            workItem.Status = WorkItemStatus.Failed;
            workItem.ErrorMessage = ex.Message;
            workItem.CompletedAt = DateTime.UtcNow;
            await _mediaFileRepo.IncrementFailureCountAsync(Path.GetFullPath(workItem.Path), ex.Message);

            if (_notificationService != null && ShouldDispatchExternal)
                _ = _notificationService.NotifyEncodeFailedAsync(Path.GetFileName(workItem.Path), ex.Message);
        }
        finally
        {
            _activeLocalJobs.TryRemove(workItem.Id, out _);
            try { active.Cts.Dispose(); } catch { }
        }

        await _hubContext.Clients.All.SendAsync("WorkItemUpdated", workItem);
    }

    /// <summary>
    ///     Resolves the destination path for a music encode. Mirrors
    ///     <see cref="GetOutputPath"/> for video but uses the music-specific
    ///     extension and <see cref="MusicEncoderOptions.OutputDirectory"/>.
    /// </summary>
    private string GetMusicOutputPath(WorkItem workItem, EncoderOptions options)
    {
        var music = options.Music;
        var fileName = _fileService.RemoveExtension(workItem.FileName);
        var extension = "." + MusicEncoderArgs.ExtensionForFormat(music.Format);
        var snacksName = $"{fileName} [snacks]{extension}";

        if (!string.IsNullOrEmpty(music.OutputDirectory))
            return Path.Combine(music.OutputDirectory, snacksName);

        var originalDir = _fileService.GetDirectory(workItem.Path);
        return Path.Combine(originalDir, snacksName);
    }

    /// <summary>
    ///     Encodes a music file via ffmpeg. Significantly leaner than
    ///     <c>ConvertVideoAsync</c>: no HDR detection, no hardware acceleration,
    ///     no per-track audio profiles, no subtitle handling, no retry chain.
    ///     On output ≥ source the encode is classified as no-savings and the
    ///     output is discarded — same semantics as the video path.
    /// </summary>
    /// <param name="skipPlacement">
    ///     A cluster worker leaves the tagged output at the job's expected path so
    ///     <see cref="ClusterNodeJobService"/> can publish it after FFmpeg exits.
    /// </param>
    private async Task ConvertMusicAsync(WorkItem workItem, EncoderOptions options, CancellationToken cancellationToken, bool skipPlacement = false)
    {
        if (workItem.Probe == null)
            workItem.Probe = await _ffprobeService.ProbeAsync(workItem.Path, cancellationToken);

        var outputPath = GetMusicOutputPath(workItem, options);
        using var writing = BeginFileWrite(outputPath);
        var outputDir  = Path.GetDirectoryName(outputPath);
        if (!string.IsNullOrEmpty(outputDir) && !Directory.Exists(outputDir))
            Directory.CreateDirectory(outputDir);

        // Pre-clean any stale [snacks] output from a prior run; ffmpeg's -y also
        // overwrites, but an explicit delete avoids ambiguity if the prior file
        // was corrupt and ffmpeg's overwrite-in-place behavior on the user's NAS
        // is finicky.
        try { await _fileService.FileDeleteAsync(outputPath); } catch { }

        var command = MusicEncoderArgs.Build(workItem.Path, outputPath, options.Music, workItem.Probe);
        await LogAsync(workItem.Id, $"Music encode: ffmpeg {command}");
        await RunFfmpegAsync(command, workItem, cancellationToken);

        if (!File.Exists(outputPath))
            throw new Exception("Music encode failed: output file not produced");

        var outFileInfo = new FileInfo(outputPath);
        if (outFileInfo.Length == 0)
        {
            try { await _fileService.FileDeleteAsync(outputPath); } catch { }
            throw new Exception("Music encode failed: output file is empty");
        }

        // Validate output duration vs source (within 1s tolerance) — catches
        // partial encodes where ffmpeg returned 0 but the file is truncated.
        try
        {
            var outProbe = await _ffprobeService.ProbeAsync(outputPath, cancellationToken);
            if (double.TryParse(outProbe.Format?.Duration, NumberStyles.Float, CultureInfo.InvariantCulture, out var outDur)
                && workItem.Length > 0
                && Math.Abs(outDur - workItem.Length) > 1.0)
            {
                try { await _fileService.FileDeleteAsync(outputPath); } catch { }
                throw new Exception($"Music encode failed: output duration {outDur:F1}s differs from source {workItem.Length:F1}s");
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception)
        {
            // Probe failure on output — treat as encode failure.
            try { await _fileService.FileDeleteAsync(outputPath); } catch { }
            throw;
        }

        workItem.OutputSize = outFileInfo.Length;

        // No-savings classification: discard output if encoded >= source unless
        // the user is doing a lossy → lossless intentional re-encode. A lossless
        // FLAC output of an MP3 will always be larger; that's by design and
        // shouldn't count as no-savings — but the AddMusicFileAsync skip ladder
        // already prevents that case from running, so here we treat "encoded
        // >= source" as discardable across the board.
        if (outFileInfo.Length >= workItem.Size)
        {
            workItem.LastEncodeProducedNoSavings = true;
            try { await _fileService.FileDeleteAsync(outputPath); } catch { }
            await LogAsync(workItem.Id, $"Music encode produced no savings: {outFileInfo.Length} ≥ {workItem.Size} bytes — discarded");
            return;
        }

        if (!skipPlacement)
            await HandleOutputPlacement(outputPath, workItem, options);
    }

    /// <summary>
    ///     Builds and executes an FFmpeg command for the given work item.
    ///     Handles hardware acceleration setup, VAAPI quality calibration, bitrate calculation,
    ///     stream mapping, and post-conversion validation and file placement.
    ///     On failure, invokes the retry chain (no subs → sw decode → sw encode).
    /// </summary>
    /// <param name="workItem">The item to encode.</param>
    /// <param name="options">Encoding options (may be mutated by retry logic).</param>
    /// <param name="stripSubtitles">When <c>true</c>, forces <c>-sn</c> to drop all subtitle streams.</param>
    /// <param name="forceSwDecode">When <c>true</c>, disables hardware decoding while keeping HW encoding. VAAPI: drops <c>-hwaccel vaapi</c> and routes SW frames in via hwupload. NVIDIA: drops the explicit <c>-c:v src_cuvid</c> decoder so the file falls back to <c>-hwaccel cuda</c>'s auto-attach (which can in turn fall back to a SW decoder).</param>
    /// <param name="useConservativeHwFlags">When <c>true</c>, drops optional hw-encoder flags that older GPUs reject (NVENC temporal AQ, QSV lookahead/extbrc). Set by the retry chain after an encoder-feature failure.</param>
    /// <param name="cachedOcrSrts">OCR'd SRT results from an earlier attempt. When non-null, the OCR pass is skipped and these files are muxed as-is.</param>
    /// <param name="cachedOcrMuxTmpDir">Temp dir that owns the files in <paramref name="cachedOcrSrts"/>. Paired with the cache so cleanup still fires on success / exhaustion.</param>
    /// <param name="dropImageSubtitlesOnly">When <c>true</c>, suppresses MKV bitmap-subtitle pass-through for this attempt (OCR'd and text subs still pass through). Set by the retry chain when the previous attempt may have failed because of the image-based streams.</param>
    /// <param name="cancellationToken">Token to abort the encode mid-stream.</param>
    private async Task ConvertVideoAsync(
        WorkItem workItem,
        EncoderOptions options,
        bool stripSubtitles = false,
        bool forceSwDecode = false,
        bool useConservativeHwFlags = false,
        IReadOnlyList<SubtitleExtractionService.OcrMuxResult>? cachedOcrSrts = null,
        string? cachedOcrMuxTmpDir = null,
        bool dropImageSubtitlesOnly = false,
        bool skipPlacement = false,
        CancellationToken cancellationToken = default)
    {
        if (workItem.Probe == null)
            throw new Exception("No probe data available");

        var advancedProfile = workItem.VideoPlan?.Action == AdvancedVideoAction.TranscodeWithProfile
            ? workItem.VideoPlan.Profile
            : null;
        var exactEncoder = workItem.VideoPlan?.ExplicitEncoder;
        if (!string.IsNullOrEmpty(workItem.VideoPlan?.BlockingReason))
            throw new InvalidOperationException(workItem.VideoPlan.BlockingReason);
        if (workItem.VideoPlan is { IsAdvanced: true } resolvedPlan)
        {
            await LogAsync(workItem.Id,
                $"Advanced video plan: action={resolvedPlan.Action}, " +
                $"rule={resolvedPlan.RuleName ?? "(default)"}, profile={resolvedPlan.ProfileName ?? "(none)"}, " +
                $"retention={resolvedPlan.OutputRetention}, protocol={resolvedPlan.ProtocolVersion}");
            foreach (var warning in resolvedPlan.Warnings ?? [])
                await LogAsync(workItem.Id, $"Advanced video warning: {warning}");
        }

        // WebM only allows AV1/VP8/VP9 video and Opus/Vorbis audio. If the user picked
        // a non-AV1 codec alongside Format=webm, coerce the per-job clone to AV1 here so
        // the rest of the pipeline (encoder resolution, MapAudio, BuildFfmpegCommand) sees
        // a self-consistent options block. Audio is coerced inside MapAudio via
        // ResolveAudioCodec. The user's settings.json is not modified — only this job's
        // options object, which is already a per-job clone.
        await CoerceForWebmAsync(workItem, options);

        // Resolve "auto" to a concrete hardware type before building the command
        if (string.IsNullOrWhiteSpace(exactEncoder))
            await ResolveHardwareAccelerationAsync(options);
        else if (VideoEncoderRegistry.InferDevice(exactEncoder) == "cpu")
            options.HardwareAcceleration = "none";
        await LogAsync(workItem.Id, $"Hardware acceleration: {options.HardwareAcceleration}");
        await LogAsync(workItem.Id, $"Video Bitrate: {workItem.Bitrate}kbps");

        var (targetBitrate, minBitrate, maxBitrate, videoCopy) = CalculateBitrates(workItem, options);
        if (advancedProfile != null) videoCopy = false;

        // Mux pass: copy the video stream and only touch the stream types selected by
        // MuxStreams. Requires actual muxable work — otherwise re-encode normally (or, for
        // at-target files, the skip gate would have already skipped). EncodingMode decides
        // when a mux pass is chosen over a full re-encode:
        //   Hybrid  — mux pass only for files at the bitrate target; above-target re-encodes.
        //   MuxOnly — mux pass for every file with muxable work (files without work were
        //             already force-skipped upstream; video is never re-encoded).
        bool isMuxPass = options.EncodingMode != EncodingMode.Transcode &&
            (HasMuxableWork(options, workItem.Probe!, workItem.Path)
                || ((workItem.ForceMux || workItem.VideoPlan?.Action == AdvancedVideoAction.MuxOnly)
                    && NeedsContainerChange(options, workItem.Path))
                // Not gated on ForceMux: a cluster worker's item does not carry it, and the
                // master already sent the retag job as Hybrid.
                || WantsHvc1Retag(options, workItem.Probe, workItem.VideoPlan?.Action)) &&
            (options.EncodingMode == EncodingMode.MuxOnly || MeetsBitrateTarget(workItem, options));
        bool doAudioWork    = !isMuxPass || options.MuxStreams is MuxStreams.Audio     or MuxStreams.Both;
        bool doSubtitleWork = !isMuxPass || options.MuxStreams is MuxStreams.Subtitles or MuxStreams.Both;
        if (isMuxPass)
        {
            videoCopy = true;
            await LogAsync(workItem.Id, $"Mux pass ({options.EncodingMode}, streams {options.MuxStreams}): copying video stream.");
        }

        // Resolve the actual encoder — verify it works, fall back to software if not
        string encoder = videoCopy ? "copy" : RequirePlainEncoder(exactEncoder ?? CardEncoder(options));
        string hwAccel = options.HardwareAcceleration;
        if (!videoCopy && VideoEncoderRegistry.Describe(encoder, options.Codec).DeviceId != "cpu" && encoder != "copy")
        {
            if (!await TestEncoderOnCardAsync(hwAccel, options, encoder))
            {
                if (!string.IsNullOrWhiteSpace(exactEncoder))
                    throw new InvalidOperationException($"Exact encoder {exactEncoder} is not available on the assigned device; no fallback is permitted.");
                string swEncoder = GetSoftwareFallbackEncoder(options);
                await LogAsync(workItem.Id,
                    $"{encoder} not available — falling back to {swEncoder}");
                encoder = swEncoder;
                hwAccel = "none"; // Don't use hardware init flags with software encoder
            }
        }
        (encoder, hwAccel) = await KeepHdrOffEightBitEncoderAsync(workItem, options, exactEncoder, encoder, hwAccel);
        bool useVaapi = !videoCopy && encoder.Contains("vaapi");

        // VAAPI on Elkhart Lake (J6412) only supports CQP reliably.
        // CQP is content-dependent — same QP gives wildly different bitrates per content.
        // Do a 30-second test encode to measure actual output, then adjust QP to hit target.
        string compressionFlags;
        IReadOnlyList<string>? advancedVideoArguments = null;
        bool useLowPower = true;
        int gop = ComputeGop(workItem);
        if (videoCopy)
            compressionFlags = "";
        else if (advancedProfile != null)
        {
            var commandProfile = advancedProfile.Clone();
            if (commandProfile.GopSize <= 0) commandProfile.GopSize = gop;
            advancedVideoArguments = VideoEncoderRegistry.BuildProfileArguments(commandProfile, encoder);
            compressionFlags = "";
            useLowPower = false;
        }
        else if (useVaapi)
        {
            long targetKbps = long.Parse(targetBitrate.TrimEnd('k'));
            (var quality, useLowPower) = await CalibrateVaapiQualityAsync(workItem, options, workItem.Path, targetKbps);

            if (quality < 0)
            {
                // VAAPI truly can't encode this file even with correct pixel format — skip it
                await LogAsync(workItem.Id,
                    "VAAPI cannot encode this file — skipping. Use the desktop app for this file.");
                throw new Exception("VAAPI incompatible with this file");
            }
            else
            {
                compressionFlags = $"-g {gop} -rc_mode CQP -global_quality:v {quality} ";
            }
        }
        else if (encoder == "libsvtav1")
        {
            // SVT-AV1 v4.1+ VBR (rc=1) undershoots -b:v by ~5% on full encodes.
            // -maxrate is only supported in CRF mode, not VBR. Inflate the target
            // by 5% to compensate for the systematic undershoot.
            long targetKbps = long.Parse(targetBitrate.TrimEnd('k'));
            long adjustedBv = (long)(targetKbps * 1.05);
            compressionFlags = $"-svtav1-params rc=1 -b:v {adjustedBv}k ";
        }
        else if (encoder.Contains("nvenc"))
        {
            // NVENC VBR doesn't strictly enforce -maxrate, but lookahead + adaptive QP
            // gets it within ~2-4%. This is the best VBR can do on NVENC — CBR would be
            // exact but wastes bits on simple scenes.
            // Conservative mode drops -temporal_aq 1, which older NVENC silicon rejects
            // ("Temporal AQ not supported" → encoder fails to open on Pascal and earlier).
            int maxBitrateVal = int.Parse(maxBitrate.TrimEnd('k'));
            string aqFlags = useConservativeHwFlags ? "-spatial_aq 1" : "-spatial_aq 1 -temporal_aq 1";
            compressionFlags = $"-g {gop} -rc vbr -rc-lookahead 32 {aqFlags} -b:v {targetBitrate} -maxrate {maxBitrate} -bufsize {maxBitrateVal * 2}k ";
        }
        else if (encoder.Contains("amf"))
        {
            // AMF ignores -maxrate in generic VBR mode (confirmed bug in FFmpeg >= 7.1).
            // Use vbr_peak (peak-constrained VBR) with enforce_hrd to enforce the ceiling.
            int maxBitrateVal = int.Parse(maxBitrate.TrimEnd('k'));
            compressionFlags = $"-g {gop} -rc vbr_peak -enforce_hrd 1 -b:v {targetBitrate} -maxrate {maxBitrate} -bufsize {maxBitrateVal * 2}k ";
        }
        else if (encoder.Contains("qsv"))
        {
            // QSV needs lookahead and extbrc for reliable maxrate enforcement.
            // Conservative mode drops both — iGPUs that don't implement oneVPL lookahead
            // fail surface handoff at frame 0 ("Invalid FrameType:0" on Tiger Lake).
            // (-look_ahead is h264_qsv-only and ignored elsewhere; extbrc and
            // look_ahead_depth are valid on h264/hevc/av1 QSV.)
            int maxBitrateVal = int.Parse(maxBitrate.TrimEnd('k'));
            string laFlags = useConservativeHwFlags ? "" : "-extbrc 1 -look_ahead 1 -look_ahead_depth 40 ";
            compressionFlags = $"-g {gop} {laFlags}-b:v {targetBitrate} -maxrate {maxBitrate} -bufsize {maxBitrateVal * 2}k ";
        }
        else if (encoder.Contains("videotoolbox"))
        {
            // VideoToolbox honors -b:v/-maxrate but not -minrate; keep the GOP in
            // line with the rest of the library.
            int maxBitrateVal = int.Parse(maxBitrate.TrimEnd('k'));
            compressionFlags = $"-g {gop} -b:v {targetBitrate} -maxrate {maxBitrate} -bufsize {maxBitrateVal * 2}k ";
        }
        else if (encoder.Contains("rkmpp"))
        {
            compressionFlags = RkmppCompressionFlags(gop, targetBitrate, maxBitrate);
        }
        else
        {
            // Software encoders (libx264, libx265) — standard VBR with maxrate enforcement.
            int maxBitrateVal = int.Parse(maxBitrate.TrimEnd('k'));
            compressionFlags = $"-g {gop} -b:v {targetBitrate} -minrate {minBitrate} -maxrate {maxBitrate} -bufsize {maxBitrateVal * 2}k ";
        }

        // Detect 10-bit content — VAAPI needs p010 format instead of nv12 for 10-bit
        bool is10Bit = workItem.Probe?.Streams?.Any(s =>
            s.CodecType == "video" && (s.PixFmt?.Contains("10") == true || s.Profile?.Contains("10") == true)) == true;

        // Filter decisions: crop / downscale / tonemap. All three produce SW filter expressions
        // that feed VideoFilterBuilder. A mux pass disables every video filter.
        string? cropExpr = null;
        if (options.RemoveBlackBorders && !isMuxPass)
        {
            var detected = await GetCropParametersAsync(workItem, options, workItem.Path);
            if (!string.IsNullOrEmpty(detected)) cropExpr = detected;
        }
        string? scaleExpr = isMuxPass ? null
            : ComputeFixedFrameFilter(options) ?? ComputeScaleExpr(workItem, options);
        string? fpsExpr = isMuxPass ? null : ComputeFpsCapExpr(workItem, options);
        bool tonemap = options.TonemapHdrToSdr && !isMuxPass && FfprobeService.IsHdr(workItem.Probe!);
        bool hasFilter = cropExpr != null || scaleExpr != null || fpsExpr != null || tonemap
                         || advancedProfile?.AdditionalVideoFilters is { Count: > 0 };

        // Any active filter forces a re-encode even if bitrate logic chose videoCopy.
        if (videoCopy && hasFilter)
        {
            await LogAsync(workItem.Id,
                "Active filter (crop/downscale/tonemap) — re-encoding despite videoCopy eligibility.");
            videoCopy = false;
            encoder = RequirePlainEncoder(exactEncoder ?? CardEncoder(options));
            if (VideoEncoderRegistry.Describe(encoder, options.Codec).DeviceId != "cpu" && encoder != "copy")
            {
                if (!await TestEncoderOnCardAsync(hwAccel, options, encoder))
                {
                    if (!string.IsNullOrWhiteSpace(exactEncoder))
                        throw new InvalidOperationException($"Exact encoder {exactEncoder} is not available on the assigned device; no fallback is permitted.");
                    string swEncoder = GetSoftwareFallbackEncoder(options);
                    await LogAsync(workItem.Id, $"{encoder} not available — falling back to {swEncoder}");
                    encoder = swEncoder;
                    hwAccel = "none";
                }
            }
            (encoder, hwAccel) = await KeepHdrOffEightBitEncoderAsync(workItem, options, exactEncoder, encoder, hwAccel);
            useVaapi = encoder.Contains("vaapi");
            // Calibration didn't run on this path (videoCopy skipped it), so useLowPower
            // still holds its initial value. LP entrypoints are Intel-only
            // (VAEntrypointEncSliceLP); AMD Mesa exposes only VAEntrypointEncSlice and
            // the encoder fails to open with -low_power 1.
            useLowPower = useVaapi && hwAccel.Equals("intel", StringComparison.OrdinalIgnoreCase);
            if (advancedProfile != null)
            {
                var commandProfile = advancedProfile.Clone();
                if (commandProfile.GopSize <= 0) commandProfile.GopSize = gop;
                advancedVideoArguments = VideoEncoderRegistry.BuildProfileArguments(commandProfile, encoder);
                compressionFlags = "";
            }
            else
            {
                compressionFlags = GetForcedReencodeCompressionFlags(
                    encoder, useVaapi, encoder == "libsvtav1",
                    targetBitrate, minBitrate, maxBitrate, useConservativeHwFlags, gop);
            }
        }

        workItem.VideoEncoderName = videoCopy ? "copy" : encoder;

        // forceSwDecode: external retry path when VAAPI/QSV hwaccel fails mid-stream.
        // User's chosen strategy is "SW filters + hwupload", so any active filter on a
        // VAAPI/QSV path also forces SW decode — SW filter ops can't run on GPU frames.
        // QSV must thread hwDecode through like VAAPI does: otherwise the sw-decode
        // init arm in GetInitFlags is unreachable and the forceSwDecode retry re-runs
        // the exact command that just failed.
        bool useQsv = !videoCopy && encoder.Contains("qsv");
        bool canHwDecode = !forceSwDecode && CanVaapiDecode(workItem.Probe, CardDecodeCodecs(options));
        if ((useVaapi || useQsv) && hasFilter) canHwDecode = false;
        bool profileBlocksHwDecode = !IsHwDecodableVideoProfile(
            workItem.Probe?.Streams?.FirstOrDefault(s => s.CodecType == "video"));
        if ((useVaapi || useQsv) && !canHwDecode && (forceSwDecode || hasFilter || profileBlocksHwDecode))
        {
            string why = profileBlocksHwDecode && !forceSwDecode && !hasFilter
                ? "source profile has no hardware decoder"
                : "hwaccel decode disabled";
            await LogAsync(workItem.Id,
                $"Using software decode + {(useQsv ? "QSV" : "VAAPI")} encode ({why})");
        }

        string initFlags = useVaapi || useQsv
            ? CardInitFlags(hwAccel, options, canHwDecode)
            : CardInitFlags(hwAccel, options);

        // Explicitly select the NVDEC (cuvid) decoder on the nvidia path. `-hwaccel cuda` alone
        // is just a hint — on some driver/setup combinations (datacenter Windows drivers, vGPU
        // profiles, etc.) ffmpeg silently falls back to the software decoder while NVENC keeps
        // working, which pegs the CPU. Forcing the cuvid decoder makes NVDEC engagement
        // deterministic. Skip on mux pass (no decode), software fallback, or when forceSwDecode
        // disabled HW decode for retry. If the source codec has no cuvid mapping or NVDEC
        // refuses the profile, the retry path drops the explicit decoder.
        bool isNvidia = hwAccel.Equals("nvidia", StringComparison.OrdinalIgnoreCase);
        // hasFilter: crop/downscale/tonemap run as software -vf chains with no
        // hwdownload, so NVDEC surfaces can't feed them ("Impossible to convert
        // between the formats") — decode in software when a filter is active,
        // mirroring the VAAPI/QSV gate above.
        // Same profile gate as the VAAPI/QSV path: h264_cuvid has no High 10 / 4:2:2 /
        // 4:4:4 support, so leave the decoder unset and let -hwaccel cuda's auto-attach
        // fall back to the software h264 decoder.
        if (isNvidia && !videoCopy && !forceSwDecode && !hasFilter && !encoder.StartsWith("lib"))
        {
            var srcStream = workItem.Probe?.Streams?.FirstOrDefault(s => s.CodecType == "video");
            string cuvid = IsHwDecodableVideoProfile(srcStream)
                ? GetNvidiaInputDecoder(srcStream?.CodecName)
                : "";
            if (!string.IsNullOrEmpty(cuvid))
                initFlags = $"{initFlags} {cuvid}";
        }
        // After tonemap the frame is 8-bit SDR; p010 would waste bandwidth on the hwupload.
        string vaapiFormat = (is10Bit && !tonemap) ? "p010" : "nv12";
        string vfFlag = VideoFilterBuilder.Emit(
            cropExpr: cropExpr, fpsExpr: fpsExpr, tonemap: tonemap, scaleExpr: scaleExpr,
            useVaapi: useVaapi, canHwDecode: canHwDecode, vaapiFormat: vaapiFormat,
            additionalFilters: advancedProfile?.AdditionalVideoFilters);
        bool isSvtAv1 = encoder == "libsvtav1";
        bool isAmf    = encoder.Contains("amf");
        bool isVideoToolbox = encoder.Contains("videotoolbox");
        bool isNvenc  = encoder.Contains("nvenc");
        bool isRkmpp  = !videoCopy && encoder.EndsWith("_rkmpp", StringComparison.Ordinal);

        // Rockchip MPP (experimental): MPP decode and RGA scaling where the source allows,
        // software decode plus the usual chain otherwise; every shape hands the encoder 8-bit
        // frames (RockchipVideoGraph).
        if (isRkmpp)
        {
            var rockchip = RockchipVideoGraph.Build(
                workItem.Probe?.Streams?.FirstOrDefault(s => s.CodecType == "video"), CardFor(options, hwAccel), forceSwDecode,
                cropExpr, scaleExpr, fpsExpr, tonemap, advancedProfile?.AdditionalVideoFilters is { Count: > 0 }, is10Bit, vfFlag);
            initFlags = rockchip.InitFlags;
            vfFlag = rockchip.Filter == null ? "" : "-vf " + rockchip.Filter;
            await LogAsync(workItem.Id,
                $"Rockchip MPP (experimental): shape {rockchip.Shape} — {(rockchip.UsesHardwarePath ? "MPP decode" : "software decode")} + MPP encode");
        }

        // The preset reaches the string fragments below from settings, imported presets,
        // per-request options, and cluster job metadata. A value that isn't one plain token
        // would be split into extra FFmpeg options, so fall back to the default instead.
        var qualityPreset = options.FfmpegQualityPreset?.Trim();
        if (!FfmpegArgumentList.IsPlainValue(qualityPreset))
        {
            if (!string.IsNullOrEmpty(qualityPreset))
                await LogAsync(workItem.Id, $"Ignoring quality preset '{qualityPreset}' — not a plain FFmpeg value; using medium.");
            qualityPreset = "medium";
        }

        string presetFlag = advancedProfile != null ? ""
            : useVaapi
            ? (useLowPower ? "-low_power 1 " : "")
            // VideoToolbox has no -preset option at all — passing one fails the encode
            // before the encoder opens (masked by TestEncoderAsync, which never sends
            // a preset, so detection reports VT as working).
            : isVideoToolbox ? ""
            // Neither rkmpp encoder has a preset option either.
            : isRkmpp ? ""
            : isSvtAv1 ? $"-preset {MapSvtAv1Preset(qualityPreset)} "
            : isAmf    ? $"-quality {MapAmfPreset(qualityPreset)} "
            : isNvenc  ? $"-preset {MapNvencPreset(qualityPreset)} "
                        : $"-preset {qualityPreset} ";
        // H.264/H.265 profile + level — only for software encoders (libx264/libx265).
        // Hardware encoders (NVENC/VAAPI/QSV/AMF) accept different profile value sets,
        // so we gate to the lib* path to avoid passing incompatible values.
        string profileLevel = "";
        if (advancedProfile == null && !videoCopy && encoder.StartsWith("lib"))
        {
            if (!string.IsNullOrWhiteSpace(options.VideoProfile))
            {
                // Profile names differ by codec — H.264 has baseline/main/high, HEVC has
                // main/main10/…. Passing an H.264 profile to libx265 makes it hard-fail, so
                // drop an incompatible pairing (encoder default) instead of emitting a
                // command that can't run.
                if (!IsVideoProfileValidForEncoder(encoder, options.VideoProfile))
                    await LogAsync(workItem.Id,
                        $"Ignoring video profile '{options.VideoProfile}' — not valid for {encoder}.");
                // An 8-bit-only profile (H.264 baseline/main/high, HEVC main) makes libx264 and
                // libx265 hard-fail on a 10/12-bit source. Tonemapping already ends in 8-bit
                // yuv420p, so only untonemapped high-bit-depth sources drop it — the encoder then
                // picks High 10 / Main 10, exactly as it does when no profile is configured.
                else if (!tonemap && IsEightBitOnlyProfile(options.VideoProfile) && IsHighBitDepthSource(workItem.Probe))
                    await LogAsync(workItem.Id,
                        $"Ignoring video profile '{options.VideoProfile}' — it allows only 8-bit video and this source is higher bit depth; {encoder} picks a matching profile.");
                else
                    profileLevel += $"-profile:v {options.VideoProfile} ";
            }
            if (FfmpegArgumentList.IsPlainValue(options.VideoLevel?.Trim()))
                profileLevel += $"-level {options.VideoLevel!.Trim()} ";
            else if (!string.IsNullOrWhiteSpace(options.VideoLevel))
                await LogAsync(workItem.Id,
                    $"Ignoring video level '{options.VideoLevel}' — not a plain FFmpeg value.");
        }
        string videoFlags = videoCopy ?
            $"{_ffprobeService.MapVideo(workItem.Probe!)} -c:v copy " :
            $"{_ffprobeService.MapVideo(workItem.Probe!)} -c:v {encoder} {presetFlag}{GetEncoderDeviceArgs(encoder, CardFor(options, hwAccel))}{profileLevel}";

        // Keep the complete filter graph as one literal ArgumentList token. In
        // particular, drawtext expressions and Unicode labels may contain spaces;
        // feeding the generated -vf fragment back through a command-line tokenizer
        // would split those into positional arguments even though no shell is used.
        var literalVideoArguments = new List<string>();
        if (!string.IsNullOrWhiteSpace(vfFlag))
        {
            const string filterPrefix = "-vf ";
            if (!vfFlag.StartsWith(filterPrefix, StringComparison.Ordinal))
                throw new InvalidOperationException("Generated video filter did not use the expected -vf form.");
            literalVideoArguments.Add("-vf");
            literalVideoArguments.Add(vfFlag[filterPrefix.Length..].TrimEnd());
        }
        if (advancedVideoArguments != null)
            literalVideoArguments.AddRange(advancedVideoArguments);
        if (AdvancedProfileOwnsVideoTag(advancedVideoArguments))
        {
            await LogAsync(workItem.Id,
                "Advanced profile owns the MP4 sample entry; not adding a video tag.");
        }
        else
        {
            var tagArguments = GetVideoTagArguments(
                options.Format, videoCopy, encoder, workItem.Probe);
            if (RaisesMuxerComplianceLevel(tagArguments))
            {
                await LogAsync(workItem.Id,
                    "Dolby Vision source: keeping its configuration record in the MP4 copy.");
            }
            literalVideoArguments.AddRange(tagArguments);
        }

        // On a mux pass that excludes audio (MuxStreams.Subtitles), keep every audio track as-is:
        // empty language list = keep all, preserve-only profile = no re-encode.
        string audioFlags = _ffprobeService.MapAudio(
            workItem.Probe!,
            doAudioWork ? options.AudioLanguagesToKeep : new List<string>(),
            doAudioWork ? options.PreserveOriginalAudio : true,
            doAudioWork ? options.AudioOutputs : null,
            options.Format,
            out var audioWarnings,
            autoSetDefault: doAudioWork && options.AutoSetDefaultTrack,
            reencodeAboveBitrate: options.ReencodeMatchingAudioAboveBitrate,
            copyAacProfiles: options.CopyAacProfiles) + " ";

        foreach (var w in audioWarnings)
            await LogAsync(workItem.Id, w);

        string outputPath = GetOutputPath(workItem, options);
        string inputPath = workItem.Path;
        using var writing = BeginFileWrite(outputPath);

        if (!File.Exists(inputPath))
        {
            throw new Exception($"Source file not found: {inputPath}");
        }

        // Clean up any existing partial output from a previous interrupted encode
        if (File.Exists(outputPath))
        {
            await LogAsync(workItem.Id,
                "Deleting existing partial output from prior run...");
            try { await _fileService.FileDeleteAsync(outputPath); }
            catch (Exception ex)
            {
                await LogAsync(workItem.Id,
                    $"Warning: Could not delete existing output: {ex.Message}");
            }
        }

        await LogAsync(workItem.Id,
            $"Encoding from: {inputPath}");
        await LogAsync(workItem.Id,
            $"Output to: {outputPath}");

        // Pre-pass sidecar subtitle extraction — runs BEFORE the main encode so the
        // encoded output never carries tracks that are being extracted. The main encode
        // then strips all subs via stripSubtitles=true.
        var ocrMuxSrts  = new List<SubtitleExtractionService.OcrMuxResult>();
        string? ocrMuxTmpDir = null;

        if (cachedOcrSrts != null)
        {
            // Retry path: an earlier attempt already produced the SRTs. Reuse them
            // instead of re-OCR'ing thousands of PGS cues — OCR is the single most
            // expensive step in the pipeline.
            ocrMuxSrts.AddRange(cachedOcrSrts);
            ocrMuxTmpDir = cachedOcrMuxTmpDir;
        }
        else if (doSubtitleWork && options.ExtractSubtitlesToSidecar && !stripSubtitles && _subtitleExtractionService != null)
        {
            string sidecarBase = Path.Combine(
                Path.GetDirectoryName(outputPath)!,
                Path.GetFileNameWithoutExtension(outputPath));
            await _subtitleExtractionService.ExtractAsync(
                workItem, inputPath, sidecarBase,
                options.SubtitleLanguagesToKeep,
                options.SidecarSubtitleFormat,
                options.ConvertImageSubtitlesToSrt,
                options.ExcludeSdhSubtitles,
                msg => LogAsync(workItem.Id, msg),
                cancellationToken,
                twoLetterTags:   string.Equals(options.SidecarLanguageTag, "TwoLetter", StringComparison.OrdinalIgnoreCase),
                bestPerLanguage: options.SidecarBestTrackPerLanguage,
                skipLanguages:   options.SkipExistingSidecars ? ExistingSidecars.ForSource(workItem.Path, options.OutputDirectory) : null);
            stripSubtitles = true;
        }
        else if (doSubtitleWork && options.ConvertImageSubtitlesToSrt && !stripSubtitles && _subtitleExtractionService != null)
        {
            // OCR-without-sidecar: run OCR and mux the resulting SRTs back into the main output
            // as text subtitle tracks, so the user gets a single file with searchable subtitles.
            ocrMuxTmpDir = Path.Combine(
                Environment.GetEnvironmentVariable("SNACKS_WORK_DIR")
                    ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Snacks", "work"),
                "tmp", "ocrmux-" + Guid.NewGuid().ToString("N"));

            try
            {
                var results = await _subtitleExtractionService.OcrBitmapsForMuxAsync(
                    workItem, inputPath, ocrMuxTmpDir,
                    options.SubtitleLanguagesToKeep,
                    options.ExcludeSdhSubtitles,
                    msg => LogAsync(workItem.Id, msg),
                    cancellationToken);
                ocrMuxSrts.AddRange(results);
            }
            catch (OperationCanceledException)
            {
                // Cancellation fires during OCR, before the main encode's try/catch. Clean
                // up the temp dir ourselves since the encode path never runs.
                TryCleanupOcrMuxDir(ocrMuxTmpDir);
                throw;
            }
        }

        string subtitleFlags;
        var literalExtraInputPaths = new List<string>();

        if (stripSubtitles)
        {
            subtitleFlags = "-sn ";
        }
        else if (ocrMuxSrts.Count > 0)
        {
            // Mux mode — build the subtitle args ourselves so we can interleave source text
            // subs with the OCR'd SRTs (encoded to the container's native text codec).
            // When MKV pass-through is on, bitmap streams are also kept here so the
            // output has both PGS + OCR'd SRT.
            string ocrCodec = FfprobeService.IsMatroska(options.Format) ? "srt"
                : options.Format.Equals("webm", StringComparison.OrdinalIgnoreCase) ? "webvtt"
                : "mov_text";

            bool passBitmaps = FfprobeService.IsMatroska(options.Format)
                            && options.PassThroughImageSubtitlesMkv
                            && !dropImageSubtitlesOnly;

            var sourceSubs = _ffprobeService
                .SelectSidecarStreams(
                    workItem.Probe!,
                    options.SubtitleLanguagesToKeep,
                    includeBitmaps: passBitmaps,
                    excludeSdh:     options.ExcludeSdhSubtitles)
                .ToList();

            // Reorder source subs by user preference so the default flag below lands on
            // the top-priority language. OCR'd SRTs follow in their original order — they
            // already came back from OcrBitmapsForMuxAsync in source-stream order, and the
            // user-facing priority comes from the source subs first.
            if (options.SubtitleLanguagesToKeep is { Count: > 0 } subPref)
            {
                sourceSubs = sourceSubs
                    .Select((s, srcIdx) => new { s, srcIdx, prefIdx = SidecarPreferenceIndex(s.Lang, subPref) })
                    .OrderBy(x => x.prefIdx)
                    .ThenBy(x => x.srcIdx)
                    .Select(x => x.s)
                    .ToList();
            }

            string maps   = "";
            string codecs = "";
            string meta   = "";
            int    outSubIndex = 0;

            foreach (var s in sourceSubs)
            {
                maps   += $"-map 0:{s.StreamIndex} ";
                // -c:s copy is only valid into Matroska. MP4/WebM can't stream-copy
                // subrip/ass — ffmpeg aborts with "could not find tag" — so source text
                // subs are transcoded to the container's native text codec instead.
                // (Bitmap subs only reach this loop on the Matroska pass-through path.)
                // Matroska can copy every kept codec except MP4's mov_text, which becomes SubRip.
                codecs += !FfprobeService.IsMatroska(options.Format) ? $"-c:s:{outSubIndex} {ocrCodec} "
                    : FfprobeService.NeedsSrtForMatroska(s.CodecName) ? $"-c:s:{outSubIndex} srt "
                    : $"-c:s:{outSubIndex} copy ";
                // Matroska's language element and Plex/Jellyfin auto-select both key on
                // ISO 639-2/B. Map the 2-letter tag if we can, otherwise pass through.
                var tag = LanguageMatcher.ToThreeLetterB(s.Lang) ?? s.Lang;
                if (!string.Equals(tag, "und", StringComparison.OrdinalIgnoreCase))
                    meta += $"-metadata:s:s:{outSubIndex} language={tag} ";
                outSubIndex++;
            }

            for (int i = 0; i < ocrMuxSrts.Count; i++)
            {
                literalExtraInputPaths.Add(ocrMuxSrts[i].SrtPath);
                maps        += $"-map {i + 1}:0 ";
                codecs      += $"-c:s:{outSubIndex} {ocrCodec} ";
                var tag = LanguageMatcher.ToThreeLetterB(ocrMuxSrts[i].Lang) ?? ocrMuxSrts[i].Lang;
                if (!string.Equals(tag, "und", StringComparison.OrdinalIgnoreCase))
                    meta += $"-metadata:s:s:{outSubIndex} language={tag} ";

                // Preserve the original track's title when present so "English" and
                // "English [SDH]" remain distinguishable after OCR (was collapsing
                // both to "OCR (eng)"). Fall back to "{Language} (OCR)" for tracks
                // that were untitled in the source.
                string title;
                if (!string.IsNullOrWhiteSpace(ocrMuxSrts[i].Title))
                {
                    title = $"{ocrMuxSrts[i].Title} (OCR)";
                }
                else
                {
                    var name = LanguageMatcher.ToEnglishName(ocrMuxSrts[i].Lang) ?? ocrMuxSrts[i].Lang;
                    title = $"{name} (OCR)";
                }
                // Quotes need escaping for FFmpeg's metadata arg — replace " with a single quote.
                meta += $"-metadata:s:s:{outSubIndex} title=\"{title.Replace("\"", "'")}\" ";
                outSubIndex++;
            }

            // Default-flag the first kept sub when the user opts in. -disposition resets
            // all flags on the targeted stream, so this also clears any stale default=1
            // carried through from the source via -c:s copy.
            string disposition = "";
            if (doSubtitleWork && options.AutoSetDefaultTrack && outSubIndex > 0)
            {
                disposition = "-disposition:s:0 default ";
                for (int i = 1; i < outSubIndex; i++) disposition += $"-disposition:s:{i} 0 ";
            }

            subtitleFlags = maps + codecs + meta + disposition;
        }
        else
        {
            // On a mux pass that excludes subs (MuxStreams.Audio), keep every subtitle track by
            // passing an empty language list — MapSub treats that as "keep all".
            var subLangs = doSubtitleWork ? options.SubtitleLanguagesToKeep : new List<string>();
            bool passBitmaps = FfprobeService.IsMatroska(options.Format)
                            && options.PassThroughImageSubtitlesMkv
                            && !dropImageSubtitlesOnly;
            subtitleFlags = _ffprobeService.MapSub(
                workItem.Probe!,
                subLangs,
                options.Format,
                passBitmaps,
                excludeSdh:     doSubtitleWork && options.ExcludeSdhSubtitles,
                autoSetDefault: doSubtitleWork && options.AutoSetDefaultTrack) + " ";
        }

        // -analyzeduration and -probesize handle files with many streams (e.g. 30+ PGS subtitle tracks)
        string analyzeFlags = "-analyzeduration 10M -probesize 50M ";
        var command = BuildFfmpegArguments(
            options.Format, initFlags, analyzeFlags, inputPath, "",
            videoFlags, compressionFlags, audioFlags, subtitleFlags, outputPath,
            literalVideoArguments, literalExtraInputPaths);

        await LogAsync(workItem.Id, $"Converting {workItem.FileName}");
        await LogAsync(workItem.Id, $"Command: ffmpeg {command}");

        var startTime = DateTime.Now;

        // Run FFmpeg — catch failures so we can retry and clean up
        try
        {
            await RunFfmpegAsync(command, workItem, cancellationToken, CardEnvironment(CardFor(options, hwAccel)));
        }
        catch (OperationCanceledException)
        {
            TryCleanupOcrMuxDir(ocrMuxTmpDir);
            throw; // Don't retry on cancellation
        }
        catch (Exception ex)
        {
            // Don't clean up the OCR tmp dir here — retries reuse the cached SRTs.
            // HandleConversionFailure is responsible for cleanup on final exhaustion.
            await HandleConversionFailure(workItem, options, outputPath, ex.Message, stripSubtitles, forceSwDecode, useConservativeHwFlags, ocrMuxSrts, ocrMuxTmpDir, dropImageSubtitlesOnly, skipPlacement, cancellationToken: cancellationToken);
            return;
        }

        await Task.Delay(5000); // Wait for the filesystem to finish flushing the output before probing it.

        if (!File.Exists(outputPath))
        {
            await HandleConversionFailure(workItem, options, outputPath, "Output file not found", stripSubtitles, forceSwDecode, useConservativeHwFlags, ocrMuxSrts, ocrMuxTmpDir, dropImageSubtitlesOnly, skipPlacement, cancellationToken: cancellationToken);
            return;
        }

        var outputProbe = await _ffprobeService.ProbeAsync(outputPath);

        // Container header metadata (Format.Duration / stream.Duration) can lie on broken
        // sources and on freshly-muxed outputs. Read the real end-of-content from the last
        // packets of each file so the comparison reflects what the streams actually contain.
        double srcDur = await _ffprobeService.GetAccurateVideoDurationAsync(workItem.Path, workItem.Probe, cancellationToken);
        double outDur = await _ffprobeService.GetAccurateVideoDurationAsync(outputPath,    outputProbe,     cancellationToken);

        if (!_ffprobeService.ConvertedSuccessfully(srcDur, outDur))
        {
            // Duration mismatch: if the source's tail past the encoded end is just blank/black
            // padding, the output captured all real content and we accept it. If the tail has
            // real content, the encoder genuinely truncated something — retries would produce
            // the same truncation, so fail permanently.
            if (await _ffprobeService.IsTailMostlyBlackAsync(workItem.Path, outDur, srcDur, cancellationToken))
            {
                await LogAsync(workItem.Id,
                    $"Duration mismatch detected (source={srcDur:0.##}s output={outDur:0.##}s), but the source tail is blank/black — accepting output.");
            }
            else
            {
                await LogAsync(workItem.Id,
                    $"Duration mismatch detected (source={srcDur:0.##}s output={outDur:0.##}s) and source tail contains real content — output is truncated. Failing without retries.");
                try { await _fileService.FileDeleteAsync(outputPath); }
                catch (Exception ex) { await LogAsync(workItem.Id, $"Warning: Could not clean up output file: {ex.Message}"); }
                TryCleanupOcrMuxDir(ocrMuxTmpDir);
                await MarkWorkItemFailed(workItem.Id, "Output truncated — source tail has real content past the encoded end");
                return;
            }
        }

        var outputSize = new FileInfo(outputPath).Length;
        float savings = (workItem.Size - outputSize) / 1048576f;
        float percent = 1 - ((float)outputSize / workItem.Size);
        workItem.OutputSize = outputSize;

        await LogAsync(workItem.Id,
            $"Converted successfully in {DateTime.Now.Subtract(startTime).TotalMinutes:0.00} minutes.");

        var (keep, reason) = ShouldKeepEncodedOutput(options, workItem, workItem.Size, outputSize, videoCopy);

        // Stash the actual videoCopy outcome so the cluster completion path can forward it
        // to the master verbatim — without this, the master's recompute can only see the
        // mux-pass branch and would miss the HEVC-at-target-bitrate copy that
        // CalculateBitrates enables independently.
        workItem.OutputUsedVideoCopy = keep ? videoCopy : null;

        if (keep)
        {
            // Show both sizes explicitly so users don't misread the savings number
            // as the output size.
            if (reason == "savings")
            {
                await LogAsync(workItem.Id,
                    $"Size: {FormatSize(workItem.Size)} → {FormatSize(outputSize)}  (saved {FormatSize((long)(savings * 1048576))}, {percent:P0})");
            }
            else
            {
                long delta = outputSize - workItem.Size;
                await LogAsync(workItem.Id,
                    $"Size: {FormatSize(workItem.Size)} → {FormatSize(outputSize)}  (+{FormatSize(delta)}, kept due to {reason})");
            }

            // Workers publish the tagged file under its exact name. The master handles
            // library placement after validating the downloaded or shared output.
            if (!skipPlacement)
                await HandleOutputPlacement(outputPath, workItem, options);
        }
        else
        {
            await LogAsync(workItem.Id,
                "No savings realized. Deleting conversion.");

            // Signals the local-completion path (ProcessQueueAsync) to write NoSavings rather
            // than Completed. The cluster path doesn't read this — workers report noSavings
            // directly via the JobCompletion payload — but local encodes flow back through
            // the same caller that needs to distinguish a kept encode from a discarded one.
            workItem.LastEncodeProducedNoSavings = true;

            try { await _fileService.FileDeleteAsync(outputPath); }
            catch (Exception ex)
            {
                await LogAsync(workItem.Id, $"Error cleaning up output: {ex.Message}");
            }
        }

        TryCleanupOcrMuxDir(ocrMuxTmpDir);
    }

    private static string FormatSize(long bytes)
    {
        // Matches formatFileSize() in wwwroot/js/site.js so log output is consistent
        // with the queue UI's labels (KB/MB/GB using base-1024).
        if (bytes <= 0) return "0 Bytes";
        string[] units = { "Bytes", "KB", "MB", "GB", "TB" };
        double value = bytes;
        int i = 0;
        while (value >= 1024 && i < units.Length - 1) { value /= 1024; i++; }
        return $"{value:0.##} {units[i]}";
    }

    private static void TryCleanupOcrMuxDir(string? dir)
    {
        if (dir == null) return;
        try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); }
        catch { /* best-effort — dir is under SNACKS_WORK_DIR/tmp, not user-facing */ }
    }

    /// <summary> Plans audio for the predicates; <see cref="FfprobeService.MapAudio"/> reads no instance state. </summary>
    private static readonly FfprobeService _audioPlanner = new();

    /// <summary>
    ///     Whether the audio planner, run on these source tracks under <paramref name="options"/>,
    ///     reproduces them exactly: every track copied (<c>-c:a copy</c>), none added or dropped, in
    ///     source order, with no metadata rewritten. Runs <see cref="FfprobeService.MapAudio"/> itself
    ///     on a probe rebuilt from the summaries, so the predicate and the planner cannot disagree.
    ///     Dispositions are not compared: the summaries do not store them.
    /// </summary>
    internal static bool AudioPlanCopiesSourceUnchanged(EncoderOptions options, IReadOnlyList<AudioStreamSummary> audioStreams)
    {
        var probe = new ProbeResult
        {
            Streams = audioStreams.Select((s, i) => new Models.Stream
            {
                Index     = i,
                CodecType = "audio",
                CodecName = s.CodecName ?? "",
                Channels  = s.Channels,
                Profile   = s.Profile,
                BitRate   = s.BitrateKbps is > 0 ? (s.BitrateKbps.Value * 1000).ToString(CultureInfo.InvariantCulture) : null,
                Tags      = new Tags { Language = s.Language, Title = s.Title },
            }).ToArray(),
        };

        var plan = _audioPlanner.MapAudio(
            probe,
            options.AudioLanguagesToKeep,
            options.PreserveOriginalAudio,
            options.AudioOutputs,
            options.Format,
            out _,
            autoSetDefault: false,
            reencodeAboveBitrate: options.ReencodeMatchingAudioAboveBitrate,
            copyAacProfiles: options.CopyAacProfiles);

        var unchanged = string.Concat(Enumerable.Range(0, audioStreams.Count).Select(i => $"-map 0:{i} "))
                      + string.Concat(Enumerable.Range(0, audioStreams.Count).Select(i => $"-c:a:{i} copy "));
        return string.Equals(plan, unchanged.TrimEnd(), StringComparison.Ordinal);
    }

    /// <summary>
    ///     Returns <see langword="true"/> when audio settings would change the output
    ///     (language drop, commentary drop, dropped source on Preserve=off, or any output
    ///     profile that would emit a re-encode) versus a straight stream copy. Used to
    ///     decide mux-pass eligibility — must agree with <see cref="FfprobeService.MapAudio"/>
    ///     about which source tracks survive, otherwise files with droppable tracks slip
    ///     through the no-op skip gate without being processed.
    /// </summary>
    internal static bool HasAudioWork(EncoderOptions options, IReadOnlyList<AudioStreamSummary> audioStreams)
    {
        if (audioStreams.Count == 0) return false;

        // Language filter would drop at least one track?
        IReadOnlyList<AudioStreamSummary> kept = audioStreams;
        if (options.AudioLanguagesToKeep is { Count: > 0 } audLangs)
        {
            var filtered = audioStreams
                .Where(s => LanguageMatcher.Matches(s.Language, s.Title, audLangs))
                .ToList();
            if (filtered.Count < audioStreams.Count) return true;
            kept = filtered;

            // Preference order changed? Re-mux so the top-priority language ends up
            // on track 0. Without this, a MuxOnly user toggling the order would see
            // nothing happen on already-fine files.
            if (WouldReorder(audLangs, kept.Select(s => (s.Language, s.Title)))) return true;
        }

        // Commentary tracks are unconditionally dropped by the planner (see
        // FfprobeService.IsCommentaryTitle). If any survived the language filter,
        // running the planner would change the output — that's audio work.
        foreach (var s in kept)
            if (FfprobeService.IsCommentaryTitle(s.Title)) return true;

        // Preserve=off + AudioOutputs profiles: the planner emits the outputs (encodes, or
        // copies of sources that already match) and drops every other source. That is work
        // only when the plan differs from the source's audio — a track encoded, dropped,
        // added or reordered. A plan that copies every source track in order (each track
        // already matches an output) changes nothing, so it must not queue a remux.
        if (!options.PreserveOriginalAudio
            && options.AudioOutputs is { Count: > 0 })
        {
            return !AudioPlanCopiesSourceUnchanged(options, audioStreams);
        }

        // Preserve=off + empty AudioOutputs: the empty-language safeguard in
        // FfprobeService.MapAudio copies the highest-channel kept track per language.
        // That's a no-op when each language bucket has a single track, but it drops
        // sibling tracks when a language has multiple (eg. 5.1 + stereo English) — that
        // is real work. Without this distinction, the common single-track-per-language
        // case would burn an encode that ConvertVideoAsync's savings check would just
        // discard, while the multi-track case would slip through the no-op gate.
        if (!options.PreserveOriginalAudio)
        {
            if (options.AudioLanguagesToKeep is { Count: > 0 } keepLangs)
            {
                // Group by the same claim the planner's bucketing uses: tracks the
                // undetermined sentinel claims (missing tag, "mul", exotic) form ONE
                // bucket, matching MapAudio — raw-tag grouping would split them into
                // singletons and this gate would disagree with the planner's
                // sibling-drop.
                foreach (var bucket in kept.GroupBy(s => LanguageMatcher.KeepEntryIndex(s.Language, s.Title, keepLangs)))
                {
                    if (bucket.Count() > 1) return true;
                }
            }
            else
            {
                foreach (var bucket in kept.GroupBy(s => (s.Language ?? "und").ToLowerInvariant()))
                {
                    if (bucket.Count() > 1) return true;
                }
            }
            return false;
        }

        // With Preserve=on, any output profile that wouldn't dedupe-to-copy against an
        // existing source is a re-encode and therefore audio work. Codec name + channel
        // count are enough since dedup uses exactly those two fields.
        if (options.AudioOutputs is { Count: > 0 } profiles)
        {
            foreach (var p in profiles)
            {
                int? targetCh = p.Layout?.Trim().ToLowerInvariant() switch
                {
                    "mono"   => 1,
                    "stereo" => 2,
                    "5.1"    => 6,
                    "7.1"    => 8,
                    _        => null,
                };

                bool deduped = kept.Any(s =>
                    string.Equals(s.CodecName, p.Codec, StringComparison.OrdinalIgnoreCase)
                    && (targetCh == null || s.Channels == targetCh.Value)
                    && FfprobeService.CopiesMatchingTrack(s.CodecName, s.Profile, s.BitrateKbps, p,
                           options.ReencodeMatchingAudioAboveBitrate, options.CopyAacProfiles));

                if (!deduped) return true;
            }
        }

        return false;
    }

    /// <summary>
    ///     Returns <see langword="true"/> when subtitle settings would change the output
    ///     (language drop, sidecar extraction, OCR of bitmap subs, or the default bitmap
    ///     drop that fires when <c>PassThroughImageSubtitlesMkv</c> is off and the format
    ///     is Matroska) versus a straight copy.
    /// </summary>
    /// <param name="sourcePath">
    ///     The source file, when known: with <see cref="EncoderOptions.SkipExistingSidecars"/> on, sidecar
    ///     extraction counts as work only for a language that has no sidecar on disk yet.
    /// </param>
    internal static bool HasSubtitleWork(EncoderOptions options, IReadOnlyList<SubtitleStreamSummary> subStreams, string? sourcePath = null)
    {
        if (subStreams.Count == 0) return false;

        // SDH drop would remove at least one track?
        if (options.ExcludeSdhSubtitles && subStreams.Any(s => s.Sdh)) return true;

        // Language filter would drop at least one track?
        if (options.SubtitleLanguagesToKeep is { Count: > 0 } subLangs)
        {
            var kept = subStreams
                .Where(s => LanguageMatcher.Matches(s.Language, s.Title, subLangs))
                .ToList();
            if (kept.Count < subStreams.Count) return true;
            subStreams = kept;

            // Reordering would change the output stream order — that's work even when
            // no streams are added or removed.
            if (WouldReorder(subLangs, subStreams.Select(s => (s.Language, s.Title)))) return true;
        }

        // Sidecar extraction with any text (or OCR-able bitmap) track present? With
        // SkipExistingSidecars, only a language that has no sidecar yet is work.
        if (options.ExtractSubtitlesToSidecar && subStreams.Count > 0
            && (!options.SkipExistingSidecars || sourcePath == null || SidecarStillMissing(options, subStreams, sourcePath)))
            return true;

        // OCR requested and a bitmap track is actually present to OCR?
        if (options.ConvertImageSubtitlesToSrt)
        {
            foreach (var s in subStreams)
                if (FfprobeService._bitmapSubCodecs.Contains(s.CodecName ?? ""))
                    return true;
        }

        // Bitmap-drop. MapSub silently strips PGS / VobSub / DVB streams whenever
        // PassThroughImageSubtitlesMkv is off — including from the no-op gate path. Without
        // counting that as work, a kept-language bitmap-only file would be reported as
        // "Mux pass would copy audio/subs" or "no work to do" when in reality those subs
        // would disappear from the output. MP4 always strips bitmap subs (MapSub returns
        // -sn for non-Matroska anyway), so the format check is "are we keeping the MKV
        // copy path AND has the user opted out of pass-through?"
        bool isMatroskaOutput = FfprobeService.IsMatroska(options.Format);
        if (isMatroskaOutput && !options.PassThroughImageSubtitlesMkv)
        {
            foreach (var s in subStreams)
                if (FfprobeService._bitmapSubCodecs.Contains(s.CodecName ?? ""))
                    return true;
        }

        return false;
    }

    /// <summary>
    ///     Projects a probe into the minimal audio summary shape used by <see cref="HasAudioWork" />.
    /// </summary>
    internal static List<AudioStreamSummary> ProjectAudioSummaries(ProbeResult probe) =>
        probe.Streams.Where(s => s.CodecType == "audio")
            .Select(s => new AudioStreamSummary
            {
                Language    = s.Tags?.Language,
                CodecName   = s.CodecName,
                Channels    = s.Channels,
                Title       = s.Tags?.Title,
                BitrateKbps = FfprobeService.StreamKbps(s),
                Profile     = s.Profile,
            })
            .ToList();

    /// <summary>
    ///     Projects a probe into the minimal subtitle summary shape used by <see cref="HasSubtitleWork" />.
    /// </summary>
    internal static List<SubtitleStreamSummary> ProjectSubtitleSummaries(ProbeResult probe) =>
        probe.Streams.Where(s => s.CodecType == "subtitle")
            .Select(s => new SubtitleStreamSummary
            {
                Language  = s.Tags?.Language,
                CodecName = s.CodecName,
                Title     = s.Tags?.Title,
                Sdh       = FfprobeService.IsHearingImpaired(s),
            })
            .ToList();

    /// <summary>
    ///     Returns <see langword="true"/> when the kept-language order in
    ///     <paramref name="streamLangs"/> would change after sorting by
    ///     <paramref name="keepList"/>. Used by <see cref="HasAudioWork"/> /
    ///     <see cref="HasSubtitleWork"/> so changing the priority order in settings
    ///     triggers a re-mux on files that already contain all the kept languages.
    ///     A null/empty keep-list means "no preference" — never re-orders.
    /// </summary>
    internal static bool WouldReorder(IReadOnlyList<string>? keepList, IEnumerable<(string? Lang, string? Title)> streams)
    {
        if (keepList == null || keepList.Count == 0) return false;

        // Source-order sequence of claimed keep-entry indices (the same claim the
        // planner's bucketing and PreferenceIndex use, so title-inferred and
        // undetermined tracks order consistently), deduped — only the first
        // occurrence per entry matters, equal-entry tracks stay grouped because
        // their preference index is identical.
        var seen = new HashSet<int>();
        var sourceOrder = new List<int>();
        foreach (var (lang, title) in streams)
        {
            var idx = LanguageMatcher.KeepEntryIndex(lang, title, keepList);
            if (idx == null) continue;
            if (seen.Add(idx.Value)) sourceOrder.Add(idx.Value);
        }

        // Reordering is needed iff the claimed indices are not already non-decreasing.
        for (int i = 1; i < sourceOrder.Count; i++)
            if (sourceOrder[i] < sourceOrder[i - 1]) return true;
        return false;
    }

    /// <summary>
    ///     Index of <paramref name="lang"/> within <paramref name="preferences"/>, or
    ///     <see cref="int.MaxValue"/> when it doesn't match any preference. Used to sort
    ///     <see cref="FfprobeService.SidecarSpec"/> lists in the OCR-mux path.
    /// </summary>
    private static int SidecarPreferenceIndex(string lang, IReadOnlyList<string> preferences)
    {
        var two = LanguageMatcher.ToTwoLetter(lang) ?? lang;
        for (int i = 0; i < preferences.Count; i++)
        {
            var wantedTwo = LanguageMatcher.ToTwoLetter(preferences[i]) ?? preferences[i];
            if (string.Equals(wantedTwo, two, StringComparison.OrdinalIgnoreCase)) return i;
        }
        return int.MaxValue;
    }

    /// <summary>
    ///     Whether some subtitle language sidecar extraction would write has no sidecar on disk yet
    ///     (<see cref="ExistingSidecars.ForSource"/>). Mirrors <see cref="FfprobeService.SelectSidecarStreams"/>:
    ///     SDH tracks drop out with <see cref="EncoderOptions.ExcludeSdhSubtitles"/>, image tracks count only with OCR on.
    /// </summary>
    private static bool SidecarStillMissing(EncoderOptions options, IReadOnlyList<SubtitleStreamSummary> keptStreams, string sourcePath)
    {
        var existing = ExistingSidecars.ForSource(sourcePath, options.OutputDirectory);
        foreach (var s in keptStreams)
        {
            if (options.ExcludeSdhSubtitles && s.Sdh) continue;
            if (!options.ConvertImageSubtitlesToSrt && FfprobeService._bitmapSubCodecs.Contains(s.CodecName ?? "")) continue;
            var lang = LanguageMatcher.ToTwoLetter(s.Language) ?? LanguageMatcher.InferFromTitle(s.Title) ?? "und";
            if (!existing.Contains(lang)) return true;
        }
        return false;
    }

    /// <summary>
    ///     Returns <see langword="true"/> when <see cref="EncoderOptions.MuxStreams"/> selects a
    ///     non-video branch that has work to do on this file. Drives the skip-gate bypass so
    ///     at-target files still get a video-copy mux pass when their audio or subs need attention.
    ///     Always <see langword="false"/> in <see cref="EncodingMode.Transcode"/>.
    /// </summary>
    private static bool HasMuxableWork(EncoderOptions options, ProbeResult probe, string? sourcePath = null) =>
        HasMuxableWork(options, ProjectAudioSummaries(probe), ProjectSubtitleSummaries(probe), sourcePath);

    /// <summary>
    ///     Returns <see langword="true"/> when the source file's container differs from the
    ///     configured output <see cref="EncoderOptions.Format"/> — i.e. a remux would change
    ///     the container even if no stream re-encode is needed. Only consulted on the force-mux
    ///     ("Process Item" / "Process Directory") path, where the user explicitly asked the file
    ///     to be normalized to current settings. <c>mp4</c> and <c>m4v</c> are treated as the
    ///     same container so an existing <c>.m4v</c> isn't needlessly rewritten under Format=mp4.
    /// </summary>
    /// <summary>
    ///     Whether a video copy into the configured output would rewrite the source's HEVC sample entry
    ///     from <c>hev1</c> to <c>hvc1</c>: an MP4 output of an HEVC stream the probe tags <c>hev1</c>
    ///     (the MP4 copy path writes <c>-tag:v hvc1</c>, see <see cref="GetVideoTagArguments"/>).
    /// </summary>
    internal static bool NeedsHvc1Retag(EncoderOptions options, ProbeResult? probe)
    {
        if (!FfprobeService.IsMp4(options.Format)) return false;
        var video = probe?.Streams?.FirstOrDefault(s => s.CodecType == "video");
        return video != null
            && string.Equals(video.CodecName, "hevc", StringComparison.OrdinalIgnoreCase)
            && string.Equals(video.CodecTagString, "hev1", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    ///     Whether an <c>hev1</c> → <c>hvc1</c> retag counts as work for this file: it is needed
    ///     (<see cref="NeedsHvc1Retag"/>) and asked for, by <see cref="EncoderOptions.TagHevcAsHvc1"/> or by an
    ///     Advanced Video rule whose action is <see cref="AdvancedVideoAction.MuxOnly"/>. Like a container change,
    ///     it is remux work: the video is copied, never re-encoded for it.
    /// </summary>
    internal static bool WantsHvc1Retag(EncoderOptions options, ProbeResult? probe, AdvancedVideoAction? action) =>
        (options.TagHevcAsHvc1 || action == AdvancedVideoAction.MuxOnly) && NeedsHvc1Retag(options, probe);

    internal static bool NeedsContainerChange(EncoderOptions options, string sourcePath)
    {
        var ext    = System.IO.Path.GetExtension(sourcePath).TrimStart('.').ToLowerInvariant();
        var target = (options.Format ?? "").Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(ext) || string.IsNullOrEmpty(target)) return false;
        if (target == "mp4" && ext is "mp4" or "m4v") return false;
        return ext != target;
    }

    /// <summary>
    ///     Overload that takes the compact summary shape directly — used by the settings-save
    ///     re-evaluation path to decide whether a previously-skipped file should be re-queued.
    /// </summary>
    public static bool HasMuxableWork(
        EncoderOptions options,
        IReadOnlyList<AudioStreamSummary> audioStreams,
        IReadOnlyList<SubtitleStreamSummary> subtitleStreams,
        string? sourcePath = null)
    {
        if (options.EncodingMode == EncodingMode.Transcode) return false;
        return (options.MuxStreams is MuxStreams.Audio     or MuxStreams.Both && HasAudioWork(options, audioStreams))
            || (options.MuxStreams is MuxStreams.Subtitles or MuxStreams.Both && HasSubtitleWork(options, subtitleStreams, sourcePath));
    }

    /// <summary>
    ///     Returns <see langword="true"/> when an encode would do nothing meaningful: the video
    ///     stream would be copied (HEVC under <c>TargetBitrate + 700</c> with no filter-forced
    ///     re-encode) and neither the audio nor subtitle pipeline would change anything. Used as
    ///     a skip-ladder rung in <see cref="AddFileAsync"/> so we don't run ffmpeg just to produce
    ///     a near-identical output.
    /// </summary>
    internal static bool WouldEncodeBeNoOp(
        EncoderOptions options,
        long bitrate,
        bool isHevc,
        int sourceHeight,
        bool isHdr,
        IReadOnlyList<AudioStreamSummary> audioStreams,
        IReadOnlyList<SubtitleStreamSummary> subtitleStreams,
        string? sourcePath = null)
    {
        // Video would only stream-copy when CalculateBitrates' override fires AND no filter
        // forces a re-encode (matches the videoCopy=false flip-back in ConvertVideoAsync).
        bool videoCopyEligible = isHevc && bitrate > 0 && bitrate < options.TargetBitrate + 700;
        if (!videoCopyEligible)                              return false;
        if (HasActiveFilter(options, sourceHeight, isHdr))   return false;

        // Audio/sub work checks are intentionally EncodingMode-agnostic — the encoder pipeline
        // applies these in any mode, so they're the right test for "would the audio/sub mapping
        // actually change anything?"
        if (HasAudioWork(options, audioStreams))             return false;
        if (HasSubtitleWork(options, subtitleStreams, sourcePath)) return false;

        return true;
    }

    /// <summary>
    ///     Returns <see langword="true"/> when any video-stream filter (crop, downscale, HDR
    ///     tonemap) would be active for this source. Used by both the no-op skip gate and the
    ///     analyze preview's Copy-vs-Queue prediction, since an active filter forces a re-encode
    ///     even when bitrate logic would otherwise have chosen <c>videoCopy</c>.
    /// </summary>
    internal static bool HasActiveFilter(EncoderOptions options, int sourceHeight, bool isHdr)
    {
        if (options.RemoveBlackBorders)                       return true;
        if (WouldDownscale(options, sourceHeight))            return true;
        if (options.TonemapHdrToSdr && isHdr)                 return true;
        return false;
    }

    /// <summary>
    ///     Returns <see langword="true"/> when the active downscale policy would actually fire
    ///     for a source of the given height. Mirrors <see cref="ComputeScaleExpr"/>'s decision
    ///     without producing an FFmpeg expression.
    /// </summary>
    internal static bool WouldDownscale(EncoderOptions options, int sourceHeight)
    {
        if (!IsDownscalePolicyActive(options.DownscalePolicy)) return false;
        if (sourceHeight <= 0)                                 return false;

        int targetH = ResolveDownscaleHeight(options.DownscaleTarget);
        bool always = string.Equals(options.DownscalePolicy, "Always", StringComparison.OrdinalIgnoreCase);
        return always || sourceHeight > targetH;
    }

    /// <summary>
    ///     Returns a clone of <paramref name="options"/> with <paramref name="originalLanguage"/>
    ///     merged into the audio + subtitle keep lists when <c>KeepOriginalLanguage</c> is on.
    ///     Mirrors the merge that <see cref="ConvertVideoAsync"/> performs at encode time so
    ///     the scan-phase skip predicates and the analyze dry-run see the same effective lists.
    ///     Returns <paramref name="options"/> unchanged when the merge is a no-op.
    /// </summary>
    /// <param name="options"> Base options to merge into. Not mutated. </param>
    /// <param name="originalLanguage"> ISO 639-1 code, or <see langword="null"/> when unknown. </param>
    internal static EncoderOptions WithOriginalLanguageMerged(EncoderOptions options, string? originalLanguage)
    {
        if (!options.KeepOriginalLanguage) return options;
        if (string.IsNullOrWhiteSpace(originalLanguage)) return options;

        bool inAudio = options.AudioLanguagesToKeep.Contains(originalLanguage);
        bool inSubs  = options.SubtitleLanguagesToKeep.Contains(originalLanguage);
        if (inAudio && inSubs) return options;

        var merged = options.Clone();
        if (!inAudio) merged.AudioLanguagesToKeep.Add(originalLanguage);
        if (!inSubs)  merged.SubtitleLanguagesToKeep.Add(originalLanguage);
        return merged;
    }

    /// <summary>
    ///     Resolves the original language for a file, preferring the cached value on
    ///     <paramref name="dbFile"/> over a live integration-provider lookup. Returns
    ///     <see langword="null"/> when <c>KeepOriginalLanguage</c> is off, no provider is
    ///     wired, or the lookup fails — callers fall back to the user-configured keep
    ///     lists in that case (matches <see cref="ConvertVideoAsync"/>'s historical behavior).
    /// </summary>
    private async Task<string?> ResolveOriginalLanguageAsync(
        string filePath,
        EncoderOptions options,
        MediaFile? dbFile,
        CancellationToken cancellationToken)
    {
        if (!options.KeepOriginalLanguage) return null;
        if (!string.IsNullOrWhiteSpace(dbFile?.OriginalLanguage)) return dbFile!.OriginalLanguage;
        if (_integrationService == null) return null;

        try
        {
            return await _integrationService.LookupOriginalLanguageAsync(
                filePath, options.OriginalLanguageProvider, cancellationToken);
        }
        // Only genuine caller cancellation propagates — an HttpClient timeout inside
        // the lookup is also an OCE and must fall through to the null degrade below
        // (the dispatcher calls this with CancellationToken.None).
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch { return null; }
    }

    /// <summary>
    ///     Builds a transient <see cref="MediaFile"/> view over an in-flight <see cref="WorkItem"/>
    ///     so the late skip-bail in <see cref="ProcessWorkItemAsync"/> can run the full
    ///     <see cref="WouldSkipUnderOptions"/> ladder without touching the DB. Stream summaries
    ///     are projected from the work item's probe; <paramref name="originalLanguage"/> is
    ///     plugged in so the inner merge inside <see cref="WouldSkipUnderOptions"/> sees the
    ///     same value <see cref="ApplyOriginalLanguageMergeAsync"/> already merged into options.
    /// </summary>
    private static MediaFile SyntheticMediaFile(WorkItem workItem, string? originalLanguage)
    {
        var videoStream = workItem.Probe?.Streams.FirstOrDefault(s => s.CodecType == "video");
        return new MediaFile
        {
            FilePath        = workItem.Path,
            // Kind must propagate from the work item — without it the synthetic
            // row defaults to MediaKind.Video and the music early-return at the
            // top of WouldSkipUnderOptions never fires, causing a music dispatch
            // through the synthetic-fallback path (e.g. force-add or path-mismatch
            // DB lookup) to be evaluated against the video skip ladder and
            // silently marked Skipped.
            Kind            = workItem.Kind,
            Bitrate         = workItem.Bitrate,
            Codec           = videoStream?.CodecName ?? workItem.SourceCodec ?? (workItem.IsHevc ? "hevc" : "unknown"),
            Width           = videoStream?.Width  ?? workItem.SourceWidth,
            Height          = videoStream?.Height ?? workItem.SourceHeight,
            PixelFormat     = videoStream?.PixFmt ?? workItem.SourcePixelFormat,
            IsHevc          = workItem.IsHevc,
            IsHdr           = workItem.Probe != null ? FfprobeService.IsHdr(workItem.Probe) : workItem.SourceIsHdr,
            Is4K            = workItem.Is4K,
            AudioStreams    = workItem.Probe != null
                                ? MuxStreamSummary.Serialize(ProjectAudioSummaries(workItem.Probe))
                                : null,
            SubtitleStreams = workItem.Probe != null
                                ? MuxStreamSummary.Serialize(ProjectSubtitleSummaries(workItem.Probe))
                                : null,
            OriginalLanguage = originalLanguage,
        };
    }

    /// <summary>
    ///     Bookkeeping companion to <see cref="FinaliseForDispatchAsync"/>. When the
    ///     dispatch gate decides a queued item shouldn't encode, the caller pairs the
    ///     `false` return with this method: persist Skipped to the DB, drop the item
    ///     from the in-memory work-item registry, mark the in-flight WorkItem terminal,
    ///     and notify the UI. Used by both local (<see cref="ProcessQueueAsync"/>) and
    ///     cluster dispatch paths so the cleanup is identical.
    /// </summary>
    public async Task MarkDispatchSkippedAsync(WorkItem workItem, string reason)
    {
        ArgumentNullException.ThrowIfNull(workItem);
        // Logged structurally so the ops log captures the silent-skip channel — items
        // dropped here vanish from the active queue without a Failed/Completed UI signal,
        // so we want every occurrence in the persistent log.
        Log.Information($"Skipping {workItem.FileName}: {reason}");
        _log?.LogInformation(
            "DispatchSkipped jobId={JobId} fileName={FileName} reason={Reason}",
            workItem.Id, workItem.FileName, reason);
        try
        {
            await _mediaFileRepo.SetStatusAsync(Path.GetFullPath(workItem.Path), MediaFileStatus.Skipped);
        }
        catch { /* DB blip — next scan re-evaluates */ }
        // The cluster claim path no longer dequeues before evaluating, so the item
        // may still sit in the queue window; remove it here (no-op for the local
        // dispatcher, which dequeues before calling). Without this, a skipped item
        // would linger as a Cancelled queue entry when master-local encoding is
        // paused and the local sweep never runs.
        lock (_queueLock) { _workQueue.Remove(workItem); }
        UnregisterWorkItem(workItem.Id);
        workItem.Status = WorkItemStatus.Cancelled;
        try { await _hubContext.Clients.All.SendAsync("WorkItemRemoved", workItem.Id); }
        catch { /* SignalR errors are non-fatal */ }
    }

    /// <summary>
    ///     The dispatcher's last gate before a <see cref="WorkItem"/> goes to a worker:
    ///     resolves and persists any missing <see cref="MediaFile.OriginalLanguage"/>,
    ///     merges it into <paramref name="perJobOptions"/>'s keep lists, and re-runs the
    ///     full <see cref="WouldSkipUnderOptions"/> ladder under those merged options.
    ///
    ///     Returns <see langword="true"/> when the file should still encode; the caller
    ///     dispatches it. Returns <see langword="false"/> when the merged state reveals
    ///     there's no real work — the caller pairs that with
    ///     <see cref="MarkDispatchSkippedAsync"/> to mark the row Skipped and drop it
    ///     from the queue without ever invoking the worker. This keeps every
    ///     "should this encode?" decision in the dispatcher and lets the worker path
    ///     trust the items it receives.
    ///
    ///     <paramref name="perJobOptions"/> must already be a per-job clone — its keep
    ///     lists are mutated in place. Both the local <see cref="ProcessQueueAsync"/>
    ///     and the cluster <c>DispatchPendingItemsAsync</c> path call this so the two
    ///     dispatch paths agree on the skip decision.
    /// </summary>
    public async Task<bool> FinaliseForDispatchAsync(
        WorkItem workItem, EncoderOptions perJobOptions, CancellationToken cancellationToken)
    {
        var normalizedPath = Path.GetFullPath(workItem.Path);
        var dbFile = await _mediaFileRepo.GetByPathAsync(normalizedPath);
        string? originalLanguage = await ResolveOriginalLanguageAsync(
            workItem.Path, perJobOptions, dbFile, cancellationToken);

        // Cache newly resolved values so re-evaluations and re-scans are cache hits.
        if (!string.IsNullOrEmpty(originalLanguage)
            && dbFile != null
            && !string.Equals(dbFile.OriginalLanguage, originalLanguage, StringComparison.OrdinalIgnoreCase))
        {
            dbFile.OriginalLanguage = originalLanguage;
            try { await _mediaFileRepo.UpsertAsync(dbFile); }
            catch { /* a DB blip here doesn't change the encode decision; next scan persists it */ }
        }

        // Merge into perJobOptions so HasMuxableWork at encode time + the audio/sub
        // planner inside ConvertVideoAsync both see the same effective keep lists.
        if (!string.IsNullOrEmpty(originalLanguage) && perJobOptions.KeepOriginalLanguage)
        {
            if (!perJobOptions.AudioLanguagesToKeep.Contains(originalLanguage))
                perJobOptions.AudioLanguagesToKeep.Add(originalLanguage);
            if (!perJobOptions.SubtitleLanguagesToKeep.Contains(originalLanguage))
                perJobOptions.SubtitleLanguagesToKeep.Add(originalLanguage);
        }

        // Final skip check under the merged options. Prefer the persisted DB
        // row when available — items restored from DB on startup are queued
        // lazily with no probe, so a synthetic built from workItem alone
        // would have null AudioStreams / SubtitleStreams. HasMuxableWork
        // would then see no work, the ladder would fall through to the
        // bitrate gate, and an at-target HEVC file with a non-English audio
        // track that needs muxing would be silently marked Skipped here —
        // diverging from Re-evaluate, which examines the same DB row and
        // correctly says "still needs to encode". Use the DB row directly
        // so both paths agree. Fall back to synthetic only when there's
        // no DB row at all (force-add path).
        MediaFile skipMf;
        if (dbFile != null)
        {
            skipMf = dbFile;
            if (!string.IsNullOrEmpty(originalLanguage))
                skipMf.OriginalLanguage = originalLanguage;
        }
        else
        {
            skipMf = SyntheticMediaFile(workItem, originalLanguage);
        }

        if (workItem.VideoPlan != null)
        {
            if (!string.IsNullOrEmpty(workItem.VideoPlan.BlockingReason)) return false;
            if (workItem.VideoPlan.Action == AdvancedVideoAction.Skip) return false;
            if (workItem.VideoPlan.Action == AdvancedVideoAction.TranscodeWithProfile) return true;
            if (workItem.VideoPlan.Action == AdvancedVideoAction.MuxOnly
                && NeedsContainerChange(perJobOptions, workItem.Path)) return true;
            // MuxOnly intentionally falls through to the legacy mux-work predicate under
            // the resolver's EncodingMode.MuxOnly effective options.
        }

        // An hev1 → hvc1 retag is decided from the probe: the DB row has no codec tag. Probe an
        // HEVC row bound for MP4 now (it would be probed at encode time anyway).
        var action = workItem.VideoPlan?.Action;
        var skipOptions = perJobOptions;
        if ((workItem.ForceMux || action == AdvancedVideoAction.MuxOnly)
            && (perJobOptions.TagHevcAsHvc1 || action == AdvancedVideoAction.MuxOnly)
            && FfprobeService.IsMp4(perJobOptions.Format)
            && (dbFile?.IsHevc ?? workItem.IsHevc))
        {
            if (workItem.Probe == null)
            {
                workItem.Probe = await _ffprobeService.ProbeAsync(workItem.Path, cancellationToken);
                if (workItem.Length <= 0 && workItem.Probe?.Format?.Duration != null)
                    workItem.Length = _ffprobeService.DurationStringToSeconds(workItem.Probe.Format.Duration);
            }
            if (WantsHvc1Retag(perJobOptions, workItem.Probe, action)) return true;

            // The probe settled it (no retag): judge the rest without the unknown-tag allowance.
            skipOptions = perJobOptions.Clone();
            skipOptions.TagHevcAsHvc1 = false;
        }
        return !WouldSkipUnderOptions(skipMf, skipOptions, workItem.ForceMux);
    }

    /// <summary>
    ///     Pure function that mirrors the scan-phase skip gate using only <see cref="MediaFile"/>
    ///     fields (no probe required). Returns <see langword="true"/> when the file would still be
    ///     skipped under the given options — used on settings-save to decide whether to reset
    ///     <see cref="MediaFileStatus.Skipped"/> rows back to <see cref="MediaFileStatus.Unseen"/>.
    ///     Reads <see cref="MediaFile.OriginalLanguage"/> so files that would have their original
    ///     language preserved at encode time are evaluated against the same effective keep lists
    ///     instead of predicting drops that won't actually happen.
    /// </summary>
    public static bool WouldSkipUnderOptions(MediaFile mf, EncoderOptions options, bool forceMux = false)
    {
        // Music has its own skip ladder at enqueue time (AddMusicFileAsync) keyed
        // off the audio codec / bitrate against MusicEncoderOptions. Running it
        // through the video skip gate is meaningless — and dangerous: a non-HEVC
        // video encoder (libx264, h264_*) makes the codec-match branch evaluate
        // !mf.IsHevc as "already at target", and a typical music bitrate
        // (192 kbps) sits well under any video TargetBitrate, which then trips
        // the bitrate ceiling and silently marks the dispatch as "already meets
        // target." Music that's reached the dispatch path is by definition past
        // its own skip checks and should always proceed.
        if (mf.Kind == MediaKind.Music) return false;

        options = WithOriginalLanguageMerged(options, mf.OriginalLanguage);

        // Skip4K overrides everything else.
        if (options.Skip4K && mf.Is4K) return true;

        // If the user's current Mux settings would turn this file into a mux pass, it's
        // no longer a skip candidate. We need the per-track summaries to answer that.
        bool muxable = HasMuxableWork(
            options,
            MuxStreamSummary.DeserializeAudio(mf.AudioStreams),
            MuxStreamSummary.DeserializeSubtitle(mf.SubtitleStreams),
            mf.FilePath);
        if (muxable) return false;

        // Force-mux items ("Process Item" / "Process Directory") additionally treat a container
        // change (source extension != configured output Format) as work, so an at-target file
        // with matching streams but the wrong container is still remuxed rather than skipped.
        if (forceMux && NeedsContainerChange(options, mf.FilePath)) return false;

        // A force-mux HEVC row bound for MP4 may need an hev1 → hvc1 retag, which only the probe can
        // tell (the row stores no codec tag): leave it to the dispatch check, which probes.
        if (forceMux && options.TagHevcAsHvc1 && FfprobeService.IsMp4(options.Format) && mf.IsHevc) return false;

        // MuxOnly guarantees video is never re-encoded, so a file with no muxable work
        // is skipped regardless of its bitrate / codec.
        if (options.EncodingMode == EncodingMode.MuxOnly) return true;

        // Codec match — mirrors the scan-phase `alreadyTargetCodec` computation.
        var (targetIsHevc, targetIsAv1) = TargetCodecFlags(options);
        bool sourceIsAv1  = string.Equals(mf.Codec, "av1", StringComparison.OrdinalIgnoreCase);
        bool sourceIsH264 = string.Equals(mf.Codec, "h264", StringComparison.OrdinalIgnoreCase)
                         || string.Equals(mf.Codec, "avc", StringComparison.OrdinalIgnoreCase);
        // Source already at least as efficient as the target → no downgrade re-encode.
        bool alreadyTargetCodec = SourceCodecMeetsTarget(sourceIsAv1, mf.IsHevc, sourceIsH264, targetIsHevc, targetIsAv1);
        if (!alreadyTargetCodec || mf.Bitrate <= 0) return false;

        double skipMultiplier = 1.0 + (Math.Clamp(options.SkipPercentAboveTarget, 0, 100) / 100.0);
        int fourKMultiplier = Math.Clamp(options.FourKBitrateMultiplier, 2, 8);
        long ceilingKbps = mf.Is4K
            ? options.TargetBitrate * fourKMultiplier
            : options.TargetBitrate;

        if (mf.Bitrate <= ceilingKbps * skipMultiplier) return true;

        // No-op gate — mirrors AddFileAsync's WouldEncodeBeNoOp rung. An HEVC file just above
        // the ceiling but under target+700 would get a videoCopy=true encode at run-time, and
        // if there's no audio/sub work or filters either, the encode is a near-no-op. MediaFile
        // now carries cached IsHdr (set by AddFileAsync during the live probe), so the tonemap
        // arm of HasActiveFilter is evaluated correctly even on the predicate path that has no
        // probe in hand.
        if (mf.IsHevc && mf.Bitrate < options.TargetBitrate + 700)
        {
            var audioStreams = MuxStreamSummary.DeserializeAudio(mf.AudioStreams);
            var subStreams   = MuxStreamSummary.DeserializeSubtitle(mf.SubtitleStreams);
            if (!HasActiveFilter(options, mf.Height, mf.IsHdr)
                && !HasAudioWork(options, audioStreams)
                && !HasSubtitleWork(options, subStreams, mf.FilePath))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Advanced-aware counterpart used by re-evaluation and queue cleanup.</summary>
    public bool WouldSkipUnderPolicy(MediaFile mediaFile, EncoderOptions globalOptions, bool forceMux = false,
        EncoderOptionsOverride? nodeOverride = null)
    {
        if (mediaFile.Kind == MediaKind.Music) return WouldSkipUnderOptions(mediaFile, globalOptions, forceMux);
        var resolution = VideoPolicyResolver.Resolve(
            globalOptions,
            ResolveFolderOverride(mediaFile.FilePath),
            nodeOverride,
            VideoSourceFacts.From(mediaFile));
        if (!string.IsNullOrEmpty(resolution.Plan.BlockingReason)) return false;
        return resolution.Plan.Action switch
        {
            AdvancedVideoAction.Skip                 => true,
            AdvancedVideoAction.TranscodeWithProfile => false,
            AdvancedVideoAction.MuxOnly               => WouldSkipUnderOptions(mediaFile, resolution.Options, forceMux: true),
            _ => WouldSkipUnderOptions(mediaFile, resolution.Options, forceMux),
        };
    }

    /// <summary>
    ///     Decides whether an encoded output should be kept (placed at the destination) or
    ///     discarded as a no-savings encode. Shared by the local <see cref="ConvertVideoAsync"/>
    ///     and the cluster <see cref="HandleRemoteCompletion"/> paths so they don't diverge.
    ///
    ///     <para>An output is kept when any of: (a) it's smaller than the source, (b) it was
    ///     a mux pass (video stream copied — output is the user's intended remux even if size
    ///     is similar), or (c) the user configured audio fan-out (opt-in growth).</para>
    ///
    ///     <paramref name="videoCopyHint"/> is set by the local path which knows directly
    ///     whether ffmpeg was invoked with <c>-c:v copy</c>; the cluster path passes
    ///     <see langword="null"/> and the helper recomputes mux-pass eligibility from options
    ///     plus the work item's probe.
    /// </summary>
    internal static (bool Keep, string Reason) ShouldKeepEncodedOutput(
        EncoderOptions options, WorkItem workItem, long sourceSize, long outputSize, bool? videoCopyHint = null)
    {
        if (workItem.VideoPlan?.OutputRetention == VideoOutputRetention.AlwaysKeep)
            return (true, "profile retention policy");

        if (outputSize < sourceSize) return (true, "savings");

        bool userConfiguredGrowth = options.AudioOutputs is { Count: > 0 };
        if (userConfiguredGrowth) return (true, "configured audio outputs");

        bool videoCopy = videoCopyHint ?? IsMuxPass(options, workItem);
        if (videoCopy) return (true, "remux");

        return (false, "no savings");
    }

    /// <summary>
    ///     Companion to <see cref="ShouldKeepEncodedOutput"/>. Mirrors the local
    ///     <c>isMuxPass</c> computation in <see cref="ConvertVideoAsync"/> so the cluster
    ///     completion path can decide keep-vs-delete without the worker's <c>videoCopy</c>
    ///     flag in hand.
    /// </summary>
    internal static bool IsMuxPass(EncoderOptions options, WorkItem workItem) =>
        options.EncodingMode != EncodingMode.Transcode
        && workItem.Probe != null
        && (HasMuxableWork(options, workItem.Probe, workItem.Path)
            || ((workItem.ForceMux || workItem.VideoPlan?.Action == AdvancedVideoAction.MuxOnly)
                && NeedsContainerChange(options, workItem.Path))
            || WantsHvc1Retag(options, workItem.Probe, workItem.VideoPlan?.Action))
        && (options.EncodingMode == EncodingMode.MuxOnly || MeetsBitrateTarget(workItem, options));

    /// <summary>
    ///     Relative space-efficiency of a video codec at equal quality: AV1 (3) beats HEVC
    ///     (2) beats H.264 (1); everything older — MPEG-2, VC-1, VP9, XviD, … — is 0.
    /// </summary>
    private static int CodecRank(bool isAv1, bool isHevc, bool isH264) =>
        isAv1 ? 3 : isHevc ? 2 : isH264 ? 1 : 0;

    /// <summary>
    ///     <see langword="true"/> when a source already in a codec at least as space-efficient
    ///     as the configured target encoder. Re-encoding a more-efficient source down to a
    ///     less-efficient target loses quality without saving meaningful space, so such a file
    ///     is treated as "already at the target codec" — an AV1 source is never re-encoded to
    ///     an HEVC target, and an HEVC source is never re-encoded to an H.264 target. This
    ///     replaces the old exact-codec-match test (which treated AV1 as "not HEVC" and ran it
    ///     through the H.264 shrink path). Legacy codecs (rank 0) sit below any modern target,
    ///     so they still convert; an H.264 target still rejects MPEG-2/VC-1/VP9 sources because
    ///     those are rank 0, not rank 1.
    /// </summary>
    internal static bool SourceCodecMeetsTarget(
        bool sourceIsAv1, bool sourceIsHevc, bool sourceIsH264, bool targetIsHevc, bool targetIsAv1)
    {
        int targetRank = targetIsAv1 ? 3 : targetIsHevc ? 2 : 1;
        return CodecRank(sourceIsAv1, sourceIsHevc, sourceIsH264) >= targetRank;
    }

    /// <summary>
    ///     The (HEVC, AV1) target flags the skip ladder and the Hybrid copy decision take,
    ///     from <see cref="VideoEncoderRegistry.TargetCodec"/>: the encoder name decides, so
    ///     hardware HEVC encoders (<c>hevc_videotoolbox</c>, <c>hevc_nvenc</c>, …) count as
    ///     HEVC, and <see cref="EncoderOptions.Codec"/> only answers when the name names no
    ///     codec. Neither flag set means an H.264 target.
    /// </summary>
    internal static (bool IsHevc, bool IsAv1) TargetCodecFlags(EncoderOptions options)
    {
        var codec = VideoEncoderRegistry.TargetCodec(options.Encoder, options.Codec);
        return (codec == "h265", codec == "av1");
    }

    /// <summary>
    ///     Mirrors the scan-phase skip-gate check: <see langword="true"/> when the source is
    ///     already at the target codec and below the configured bitrate tolerance (with the
    ///     4K multiplier when applicable). Used at encode time to decide whether a configured
    ///     <see cref="EncodingMode.Hybrid"/> should trigger a video-copy mux pass.
    /// </summary>
    internal static bool MeetsBitrateTarget(WorkItem workItem, EncoderOptions options)
    {
        if (workItem.Bitrate <= 0 || workItem.Probe == null) return false;

        var videoStream = workItem.Probe.Streams.FirstOrDefault(s => s.CodecType == "video");
        var (targetIsHevc, targetIsAv1) = TargetCodecFlags(options);
        bool sourceIsAv1  = string.Equals(videoStream?.CodecName, "av1", StringComparison.OrdinalIgnoreCase);
        bool sourceIsH264 = string.Equals(videoStream?.CodecName, "h264", StringComparison.OrdinalIgnoreCase)
                         || string.Equals(videoStream?.CodecName, "avc", StringComparison.OrdinalIgnoreCase);
        // Source already at least as efficient as the target → eligible for a video-copy pass.
        bool alreadyTargetCodec = SourceCodecMeetsTarget(sourceIsAv1, workItem.IsHevc, sourceIsH264, targetIsHevc, targetIsAv1);
        if (!alreadyTargetCodec) return false;

        double skipMultiplier = 1.0 + (Math.Clamp(options.SkipPercentAboveTarget, 0, 100) / 100.0);
        int fourKMultiplier = Math.Clamp(options.FourKBitrateMultiplier, 2, 8);
        int ceilingKbps = workItem.Is4K
            ? options.TargetBitrate * fourKMultiplier
            : options.TargetBitrate;

        return workItem.Bitrate <= ceilingKbps * skipMultiplier;
    }

    /// <summary>
    ///     Calculates target, min, and max bitrate strings for FFmpeg's VBR mode, and determines
    ///     whether to copy the video stream instead of re-encoding (when source is already HEVC at low bitrate).
    ///     4K content uses the configured multiplier; source bitrate is always respected as an upper cap.
    /// </summary>
    /// <returns>A tuple of (targetBitrate, minBitrate, maxBitrate, videoCopy).</returns>
    /// <summary>
    ///     Assembles the final ffmpeg command string from the per-section flag fragments
    ///     produced upstream. The format toggles two things: the container muxer
    ///     (<c>matroska</c> / <c>mp4</c> / <c>webm</c>) and the variable flags
    ///     (MP4 needs <c>-movflags +faststart</c>; MKV/WebM don't). Extracted from
    ///     <c>ConvertVideoAsync</c> so the wire format can be unit-tested without
    ///     spinning up the encode pipeline.
    /// </summary>
    /// <param name="format">"mkv", "mp4", or "webm". Anything else is treated as MP4.</param>
    /// <param name="initFlags">Hardware init flags (from <see cref="GetInitFlags"/>).</param>
    /// <param name="analyzeFlags">Probe-size / analyze-duration flags.</param>
    /// <param name="inputPath">Source file path. Quoted into the command.</param>
    /// <param name="extraInputs">Additional <c>-i</c> arguments for OCR-mux SRT inputs, or <c>""</c>.</param>
    /// <param name="videoFlags">Video map + codec args.</param>
    /// <param name="compressionFlags">Rate-control / preset / quality flags.</param>
    /// <param name="audioFlags">Audio map + per-output-stream codec args.</param>
    /// <param name="subtitleFlags">Subtitle map + codec args (or <c>-sn</c>).</param>
    /// <param name="outputPath">Destination file path. Quoted into the command.</param>
    /// <returns>The full ffmpeg argument string (without the leading <c>ffmpeg</c> binary name).</returns>
    internal static string BuildFfmpegCommand(
        string format,
        string initFlags,
        string analyzeFlags,
        string inputPath,
        string extraInputs,
        string videoFlags,
        string compressionFlags,
        string audioFlags,
        string subtitleFlags,
        string outputPath)
    {
        // Keep the long-standing diagnostic/snapshot representation stable for
        // Simple mode. Execution does not consume this string; it uses the literal
        // argument vector built by BuildFfmpegArguments below.
        bool isMp4 = FfprobeService.IsMp4(format);
        string varFlags = isMp4
            ? "-movflags +faststart -max_muxing_queue_size 9999 "
            : "-max_muxing_queue_size 9999 ";
        string muxer = FormatMuxer(format);
        return $"{initFlags} {analyzeFlags}-i \"{inputPath}\" {extraInputs}{videoFlags}{compressionFlags}{audioFlags}{subtitleFlags}{varFlags}-f {muxer} \"{outputPath}\"";
    }

    /// <summary>
    ///     Builds the executable argument vector. Paths and advanced profile options are
    ///     inserted as literal tokens; legacy internally-generated fragments are tokenized
    ///     during the gradual migration away from string flag builders.
    /// </summary>
    internal static FfmpegArgumentList BuildFfmpegArguments(
        string format,
        string initFlags,
        string analyzeFlags,
        string inputPath,
        string extraInputs,
        string videoFlags,
        string compressionFlags,
        string audioFlags,
        string subtitleFlags,
        string outputPath,
        IEnumerable<string>? literalVideoArguments = null,
        IEnumerable<string>? literalExtraInputPaths = null)
    {
        bool isMp4 = FfprobeService.IsMp4(format);
        // MP4 alone needs +faststart for progressive playback; MKV and WebM don't.
        string varFlags = isMp4
            ? "-movflags +faststart -max_muxing_queue_size 9999 "
            : "-max_muxing_queue_size 9999 ";
        string muxer = FormatMuxer(format);

        var arguments = new FfmpegArgumentList()
            .AddLegacyFragment(initFlags)
            .AddLegacyFragment(analyzeFlags)
            .Add("-i", inputPath);

        if (literalExtraInputPaths != null)
        {
            foreach (var path in literalExtraInputPaths) arguments.Add("-i", path);
        }
        else
        {
            arguments.AddLegacyFragment(extraInputs);
        }

        arguments
            .AddLegacyFragment(videoFlags)
            .AddLegacyFragment(compressionFlags);

        if (literalVideoArguments != null) arguments.AddRange(literalVideoArguments);

        return arguments
            .AddLegacyFragment(audioFlags)
            .AddLegacyFragment(subtitleFlags)
            .AddLegacyFragment(varFlags)
            .Add("-f", muxer)
            .Add(outputPath);
    }

    /// <summary> Maps an output container token to its ffmpeg <c>-f</c> muxer name. </summary>
    internal static string FormatMuxer(string format) =>
        FfprobeService.IsMatroska(format) ? "matroska"
      : FfprobeService.IsWebm(format)     ? "webm"
      : "mp4";

    /// <summary>
    ///     Returns the output arguments that fix an HEVC container's codec tag, or nothing
    ///     when no adjustment is needed. ffmpeg's MP4 muxer defaults HEVC to <c>hev1</c>,
    ///     which Apple's AVFoundation / VideoToolbox players refuse (black video, audio only); <c>hvc1</c>
    ///     plays everywhere. A stream copy of a Dolby Vision source is tagged by its profile
    ///     and keeps its configuration record, so the copy stays Dolby Vision. When copying
    ///     a Dolby Vision MP4 into Matroska, replace the incompatible inherited codec tag.
    /// </summary>
    /// <param name="format"> Output container token. </param>
    /// <param name="isVideoCopy"> Whether the video stream is stream-copied. </param>
    /// <param name="encoder"> The ffmpeg video encoder name (ignored on a copy). </param>
    /// <param name="probe"> Source probe; its first video stream is the one being mapped. </param>
    /// <returns> The literal argument tokens to append after the video codec flags. </returns>
    internal static IReadOnlyList<string> GetVideoTagArguments(
        string format, bool isVideoCopy, string encoder, ProbeResult? probe)
    {
        if (!FfprobeService.IsMp4(format)
            && !(isVideoCopy && FfprobeService.IsMatroska(format))) return [];

        if (!isVideoCopy)
        {
            bool isHevcEncode = VideoEncoderRegistry.EncoderCodec(encoder) == "h265";
            return isHevcEncode ? ["-tag:v", AppleHevcSampleEntry] : [];
        }

        return GetHevcCopyArguments(format, probe);
    }

    /// <summary>
    ///     Whether an advanced profile's own arguments already decide the MP4 sample entry,
    ///     either by passing a codec tag option outright or by driving a Dolby Vision encode
    ///     (x265 <c>dolby-vision-*</c> params or ffmpeg <c>-dolbyvision</c>) whose tag and
    ///     <c>-strict unofficial</c> the profile author must supply. Explicitly disabling
    ///     Dolby Vision leaves automatic tagging enabled.
    /// </summary>
    /// <param name="advancedVideoArguments"> Literal tokens the advanced profile emitted. </param>
    internal static bool AdvancedProfileOwnsVideoTag(IEnumerable<string>? advancedVideoArguments)
    {
        if (advancedVideoArguments == null) return false;

        var arguments = advancedVideoArguments.ToArray();
        return arguments.Any(Mp4SampleEntryOptions.IsVideoTagOption)
            || Mp4SampleEntryOptions.EnablesDolbyVision(arguments);
    }

    /// <summary> Whether the sample entry arguments raise the muxer compliance level. </summary>
    /// <param name="tagArguments"> Tokens returned by <see cref="GetVideoTagArguments" />. </param>
    private static bool RaisesMuxerComplianceLevel(IReadOnlyList<string> tagArguments) =>
        tagArguments.Any(Mp4SampleEntryOptions.IsComplianceOption);

    /// <summary>
    ///     The sample entry arguments for a stream-copied source, or nothing when the source is
    ///     not HEVC or the muxer's own choice should stand. A Dolby Vision source also gets
    ///     <see cref="DolbyVisionMuxerArguments" /> so its configuration record is written:
    ///     profile 5 has no compatible base layer and must be <c>dvh1</c>; profile 8 is HDR10 /
    ///     HLG-compatible and Apple wants <c>hvc1</c>. For MP4, dual-layer profile 7 (whose
    ///     enhancement layer is not carried into MP4), legacy profiles, and sources whose only Dolby Vision
    ///     signal is a <c>dvh1</c> / <c>dvhe</c> tag are left untouched.
    /// </summary>
    /// <param name="format"> Output container token. </param>
    /// <param name="probe"> Source probe; its first video stream is the one being mapped. </param>
    private static IReadOnlyList<string> GetHevcCopyArguments(string format, ProbeResult? probe)
    {
        var sourceVideoStream = probe?.Streams?
            .FirstOrDefault(stream => stream.CodecType == "video");
        if (sourceVideoStream == null) return [];

        bool isHevcSource = string.Equals(
            sourceVideoStream.CodecName, "hevc", StringComparison.OrdinalIgnoreCase);
        if (!isHevcSource) return [];

        bool hasDolbyVisionTag = DolbyVisionSampleEntries.Contains(
            sourceVideoStream.CodecTagString ?? "", StringComparer.OrdinalIgnoreCase);

        // Matroska rejects an inherited dvh1/dvhe tag. hvc1 selects its normal HEVC
        // codec mapping without changing the video or Dolby Vision metadata; -tag:v 0
        // does not work because FFmpeg then inherits the incompatible source tag again.
        if (FfprobeService.IsMatroska(format))
            return hasDolbyVisionTag ? ["-tag:v", AppleHevcSampleEntry] : [];

        int? dolbyVisionProfile = GetDolbyVisionProfile(sourceVideoStream);
        if (dolbyVisionProfile == null)
            return hasDolbyVisionTag ? [] : ["-tag:v", AppleHevcSampleEntry];

        string? dolbyVisionSampleEntry = dolbyVisionProfile switch
        {
            5 => DolbyVisionHevcSampleEntry,
            8 => AppleHevcSampleEntry,
            _ => null,
        };
        if (dolbyVisionSampleEntry == null) return [];

        return [.. DolbyVisionMuxerArguments, "-tag:v", dolbyVisionSampleEntry];
    }

    /// <summary>
    ///     The Dolby Vision profile from the stream's ffprobe side data, or <see langword="null" />
    ///     when no configuration record is present. MKV sources carry Dolby Vision only here;
    ///     their codec tag is always <c>[0][0][0][0]</c>.
    /// </summary>
    /// <param name="stream"> Source video stream. </param>
    private static int? GetDolbyVisionProfile(Models.Stream stream)
    {
        var record = stream.SideDataList?.FirstOrDefault(sideData => string.Equals(
            sideData.SideDataType,
            Mp4SampleEntryOptions.DolbyVisionSideDataType,
            StringComparison.OrdinalIgnoreCase));
        return record?.DvProfile;
    }

    /// <summary> Maps an output container token to its on-disk file extension. </summary>
    internal static string FormatExtension(string format) =>
        FfprobeService.IsMatroska(format) ? ".mkv"
      : FfprobeService.IsWebm(format)     ? ".webm"
      : ".mp4";

    /// <summary>
    ///     Coerces the per-job options clone so the encode is internally consistent when
    ///     <see cref="EncoderOptions.Format"/> is <c>"webm"</c>. WebM's official codec list is
    ///     AV1/VP9/VP8 + Opus/Vorbis; ffmpeg's <c>webm</c> muxer rejects everything else. This
    ///     forces <c>Codec=av1</c> + <c>Encoder=libsvtav1</c> when the user picked H.264/H.265,
    ///     so the rest of the pipeline doesn't have to think about it. Audio coercion happens
    ///     inside <see cref="FfprobeService.MapAudio"/>.
    /// </summary>
    private async Task CoerceForWebmAsync(WorkItem workItem, EncoderOptions options)
    {
        if (!FfprobeService.IsWebm(options.Format)) return;

        if (!string.Equals(options.Codec, "av1", StringComparison.OrdinalIgnoreCase))
        {
            await LogAsync(workItem.Id,
                $"WebM output requires AV1 video — coercing codec from '{options.Codec}' to 'av1'.");
            options.Codec   = "av1";
            options.Encoder = "libsvtav1";
        }
    }

    internal static (string target, string min, string max, bool copy) CalculateBitrates(WorkItem workItem, EncoderOptions options)
    {
        bool videoCopy = false;
        string targetBitrate, minBitrate, maxBitrate;

        if (options.StrictBitrate)
        {
            targetBitrate = $"{options.TargetBitrate}k";
            minBitrate = targetBitrate;
            maxBitrate = targetBitrate;
        }
        else if (workItem.Probe!.Streams.Any(x => x.Width > 1920) && !WillDownscaleBelow4K(options)) // 4k
        {
            int multiplier = Math.Clamp(options.FourKBitrateMultiplier, 2, 8);
            int hdBitrate = options.TargetBitrate * multiplier;

            // Bitrate>0 gates the compression branch: a probe that returned no source
            // bitrate would otherwise produce 0k targets, which ffmpeg refuses.
            if (workItem.Bitrate > 0 && workItem.Bitrate < hdBitrate + 700 && !workItem.IsHevc)
            {
                // Low-bitrate 4K H.264 — compress to 70% like non-4K
                targetBitrate = $"{(int)(workItem.Bitrate * 0.7)}k";
                minBitrate = $"{(int)(workItem.Bitrate * 0.6)}k";
                maxBitrate = $"{(int)(workItem.Bitrate * 0.8)}k";
            }
            else
            {
                targetBitrate = $"{hdBitrate}k";
                minBitrate = $"{Math.Max(hdBitrate - 200, 0)}k";
                maxBitrate = $"{hdBitrate + 500}k";
            }
        }
        else if (workItem.Bitrate > 0 && workItem.Bitrate < options.TargetBitrate + 700 && !workItem.IsHevc)
        {
            targetBitrate = $"{(int)(workItem.Bitrate * 0.7)}k";
            minBitrate = $"{(int)(workItem.Bitrate * 0.6)}k";
            maxBitrate = $"{(int)(workItem.Bitrate * 0.8)}k";
        }
        else
        {
            // Never encode higher than the source bitrate — cap to whichever is lower
            int effectiveTarget = workItem.Bitrate > 0
                ? (int)Math.Min(options.TargetBitrate, workItem.Bitrate)
                : options.TargetBitrate;
            targetBitrate = $"{effectiveTarget}k";
            minBitrate = $"{Math.Max(effectiveTarget - 200, 0)}k";
            maxBitrate = $"{effectiveTarget + 500}k";
        }

        // If bitrate is already below target and using HEVC, copy instead. Bitrate 0
        // means ffprobe couldn't measure it — don't copy a possibly-huge file on an
        // unknown bitrate (mirrors the > 0 guards above).
        if (workItem.Bitrate > 0 && workItem.Bitrate < options.TargetBitrate + 700 && workItem.IsHevc && !options.RemoveBlackBorders)
        {
            videoCopy = true;
        }

        return (targetBitrate, minBitrate, maxBitrate, videoCopy);
    }

    /// <summary>
    ///     Returns <c>true</c> when downscale is configured to a target height that
    ///     no longer qualifies as 4K (≤ 1440p). Used to skip the 4K bitrate multiplier
    ///     so a 4K→1080p downscale doesn't get allocated a 4K-sized bitrate budget.
    /// </summary>
    internal static bool WillDownscaleBelow4K(EncoderOptions options)
        => VideoTransformPlanner.WillDownscaleBelow4K(options);

    internal static bool IsDownscalePolicyActive(string policy) =>
        VideoTransformPlanner.IsDownscalePolicyActive(policy);

    internal static int ResolveDownscaleHeight(string target) =>
        VideoTransformPlanner.ResolveDownscaleHeight(target);

    /// <summary>
    ///     Resolves the downscale target height for an active policy, or <c>null</c>
    ///     when no scaling should occur. Returns the SW <c>scale=</c> expression;
    ///     <see cref="VideoFilterBuilder"/> keeps this form verbatim for the SW
    ///     hwupload path the user has chosen for all HW encoders.
    /// </summary>
    internal static string? ComputeScaleExpr(WorkItem workItem, EncoderOptions options)
        => VideoTransformPlanner.ComputeScaleExpr(workItem, options);

    /// <summary>
    ///     When <see cref="EncoderOptions.FixedFrameSize"/> is set (e.g. "640x480"),
    ///     builds a scale+pad+format filter chain that fits the video inside the
    ///     target frame with letterboxing and forces <c>yuv420p</c>. This is required
    ///     by device-specific presets like iPod Classic, which demand an exact frame
    ///     size. Returns <c>null</c> when <see cref="EncoderOptions.FixedFrameSize"/>
    ///     is unset or unparseable, so the caller falls back to <see cref="ComputeScaleExpr"/>.
    /// </summary>
    internal static string? ComputeFixedFrameFilter(EncoderOptions options)
        => VideoTransformPlanner.ComputeFixedFrameFilter(options);

    /// <summary>
    ///     When <see cref="EncoderOptions.MaxFrameRate"/> is set (&gt; 0) and the source is
    ///     KNOWN to run faster than the cap, returns an <c>fps=</c> filter that drops frames
    ///     to the cap; otherwise returns <c>null</c>. Sources at/below the cap — or whose
    ///     rate can't be determined — are left untouched so a 24/25/30 fps source is never
    ///     resampled (and never upsampled). Required by device presets like iPod Classic,
    ///     whose H.264 Level 3.0 tops out near 33 fps at 640×480 — a 50/60 fps source must
    ///     be capped to stay level-conformant.
    /// </summary>
    internal static string? ComputeFpsCapExpr(WorkItem workItem, EncoderOptions options)
        => VideoTransformPlanner.ComputeFpsCapExpr(workItem, options);

    /// <summary>
    ///     Parses an ffprobe frame-rate string ("num/den", e.g. "24000/1001" or "30/1")
    ///     into fps. Returns <c>null</c> for null/empty/unparseable input or a zero
    ///     denominator/numerator ("0/0" is ffprobe's "unknown").
    /// </summary>
    internal static double? ParseFrameRate(string? rate)
        => VideoTransformPlanner.ParseFrameRate(rate);

    /// <summary>
    ///     Keyframe interval: ~2 seconds of frames (the streaming-standard GOP),
    ///     from the probed source rate. The old fixed <c>-g 25</c> was ~1s at film
    ///     rates and only ~0.4s at 60fps — short GOPs cost real compression
    ///     efficiency, most acutely for AV1 where keyframes are disproportionately
    ///     expensive. Falls back to 48 (2s at 24fps) when the rate is unknown.
    /// </summary>
    internal static int ComputeGop(WorkItem workItem)
    {
        var v = workItem.Probe?.Streams?.FirstOrDefault(s => s.CodecType == "video");
        return ComputeGop(ParseFrameRate(v?.AvgFrameRate) ?? ParseFrameRate(v?.RFrameRate));
    }

    internal static int ComputeGop(double? fps) =>
        fps is > 0 and <= 480 ? Math.Max(24, (int)Math.Round(fps.Value * 2)) : 48;

    private static readonly HashSet<string> _h264Profiles =
        new(StringComparer.OrdinalIgnoreCase) { "baseline", "main", "high", "high10", "high422", "high444" };
    private static readonly HashSet<string> _h265Profiles =
        new(StringComparer.OrdinalIgnoreCase) { "main", "main10", "main12", "mainstillpicture", "msp" };

    /// <summary>
    ///     True when <paramref name="profile"/> is a valid <c>-profile:v</c> value for the
    ///     given software encoder. H.264 (libx264) and HEVC (libx265) accept disjoint sets
    ///     — e.g. "baseline"/"high" are H.264-only and make libx265 error out — and other
    ///     encoders (libsvtav1) take no H.26x profile at all. An empty profile is "valid"
    ///     (nothing is emitted). Used to drop an incompatible codec+profile pairing rather
    ///     than assemble a command ffmpeg refuses to run.
    /// </summary>
    private static readonly HashSet<string> _eightBitOnlyProfiles =
        new(StringComparer.OrdinalIgnoreCase) { "baseline", "main", "high", "mainstillpicture", "msp" };

    // FFmpeg pixel formats with more than 8 bits per sample end in their depth plus an
    // endianness suffix: yuv420p10le, yuv444p12le, p010le, gray16le.
    private static readonly Regex _highBitDepthPixFmt = new(@"(?:9|1[0-6])(?:le|be)$", RegexOptions.Compiled);

    /// <summary> True for the H.264 / HEVC profiles that only allow 8-bit samples. </summary>
    internal static bool IsEightBitOnlyProfile(string? profile) =>
        profile != null && _eightBitOnlyProfiles.Contains(profile.Trim());

    /// <summary>
    ///     True when the source video carries more than 8 bits per sample — by pixel format
    ///     (<c>yuv420p10le</c>, <c>p010le</c>, 12-bit, …) or by a "10" / "12" profile name.
    /// </summary>
    internal static bool IsHighBitDepthSource(ProbeResult? probe) =>
        probe?.Streams?.Any(s => s.CodecType == "video"
            && (_highBitDepthPixFmt.IsMatch(s.PixFmt ?? "")
                || s.Profile?.Contains("10") == true
                || s.Profile?.Contains("12") == true)) == true;

    internal static bool IsVideoProfileValidForEncoder(string encoder, string? profile)
    {
        if (string.IsNullOrWhiteSpace(profile)) return true;
        if (encoder.Contains("264")) return _h264Profiles.Contains(profile);
        if (encoder.Contains("265") || encoder.Contains("hevc")) return _h265Profiles.Contains(profile);
        return false;
    }

    /// <summary>
    ///     Returns compression flags for filter-triggered re-encodes (crop, downscale,
    ///     tonemap). Matches the per-encoder rate-control logic of the main path but
    ///     skips VAAPI calibration — uses a fixed CQP since filter activation typically
    ///     already implies bitrate guesswork is acceptable for an exceptional case.
    /// </summary>
    internal static string GetForcedReencodeCompressionFlags(string encoder, bool useVaapi, bool isSvtAv1,
        string targetBitrate, string minBitrate, string maxBitrate, bool useConservativeHwFlags, int gop = 48)
    {
        int maxBitrateVal = int.Parse(maxBitrate.TrimEnd('k'));
        if (useVaapi)
            return $"-g {gop} -rc_mode CQP -global_quality:v {VaapiQualityScale.For(encoder).FixedCqp} ";
        if (isSvtAv1)
        {
            long tbr = long.Parse(targetBitrate.TrimEnd('k'));
            return $"-svtav1-params rc=1 -b:v {(long)(tbr * 1.05)}k ";
        }
        if (encoder.Contains("nvenc"))
        {
            string aqFlags = useConservativeHwFlags ? "-spatial_aq 1" : "-spatial_aq 1 -temporal_aq 1";
            return $"-g {gop} -rc vbr -rc-lookahead 32 {aqFlags} -b:v {targetBitrate} -maxrate {maxBitrate} -bufsize {maxBitrateVal * 2}k ";
        }
        if (encoder.Contains("amf"))
            return $"-g {gop} -rc vbr_peak -enforce_hrd 1 -b:v {targetBitrate} -maxrate {maxBitrate} -bufsize {maxBitrateVal * 2}k ";
        if (encoder.Contains("qsv"))
        {
            string laFlags = useConservativeHwFlags ? "" : "-extbrc 1 -look_ahead 1 -look_ahead_depth 40 ";
            return $"-g {gop} {laFlags}-b:v {targetBitrate} -maxrate {maxBitrate} -bufsize {maxBitrateVal * 2}k ";
        }
        if (encoder.Contains("videotoolbox"))
            return $"-g {gop} -b:v {targetBitrate} -maxrate {maxBitrate} -bufsize {maxBitrateVal * 2}k ";
        if (encoder.Contains("rkmpp"))
            return RkmppCompressionFlags(gop, targetBitrate, maxBitrate);
        return $"-g {gop} -b:v {targetBitrate} -minrate {minBitrate} -maxrate {maxBitrate} -bufsize {maxBitrateVal * 2}k ";
    }

    /// <summary>
    ///     Rockchip MPP rate control: VBR through <c>-rc_mode</c> under the usual target, ceiling and
    ///     2× buffer. No <c>-minrate</c>, no preset, no profile/level — the rkmpp encoders have no
    ///     preset option and accept only their own level constants.
    /// </summary>
    internal static string RkmppCompressionFlags(int gop, string targetBitrate, string maxBitrate)
    {
        int maxBitrateVal = int.Parse(maxBitrate.TrimEnd('k'), CultureInfo.InvariantCulture);
        return $"-g {gop} -rc_mode VBR -b:v {targetBitrate} -maxrate {maxBitrate} -bufsize {maxBitrateVal * 2}k ";
    }

    private string? _detectedHardware = null;
    private List<HardwareDevice>? _detectedDevices = null;

    /// <summary>
    ///     Serializes hardware detection. The constructor kicks off a background
    ///     detection, and any encode that starts with "auto" before it finishes
    ///     would otherwise launch a SECOND concurrent detection, doubling every probe
    ///     and racing the two over the published device list.
    /// </summary>
    private readonly SemaphoreSlim _detectionGate = new(1, 1);

    /// <summary>
    ///     Set to <c>true</c> during Linux detection when the QSV probe on an Intel
    ///     render node succeeds. The static helpers <see cref="GetEncoder"/> and
    ///     <see cref="GetInitFlags"/> read this to pick QSV variants over the VAAPI
    ///     defaults on Linux without plumbing a new field through <c>EncoderOptions</c>.
    ///     Static because detection is a one-shot at startup and the static helpers
    ///     don't have an instance handle.
    /// </summary>
    internal static bool LinuxIntelUsesQsv { get; set; }

    /// <summary>
    ///     All devices default to a single concurrent encode. Users opt in to
    ///     parallelism per-device via the dashboard's hardware-concurrency
    ///     editor — the safe default avoids surprising a fresh install with a
    ///     burst of simultaneous encodes that thrashes the GPU.
    /// </summary>
    private static int DefaultConcurrencyFor(string deviceId) => 1;

    /// <summary>
    ///     Builds the CPU encode device entry. CPU is exposed alongside the
    ///     hardware encoders as a peer option (not labelled "software") — it
    ///     has its own concurrency knob, its own slot pool, and its own row
    ///     on the dashboard. Auto-fallback when an HW encoder fails is a
    ///     separate path inside ffmpeg invocation; no UI surface needed.
    /// </summary>
    private async Task<HardwareDevice> MakeCpuDeviceAsync()
    {
        var inventory = await _ffmpegCapabilities.GetVideoEncodersAsync();
        var software = inventory.Where(e => e.DeviceId == "cpu").ToList();
        var encoders = software.Select(e => e.Encoder).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var codecs = software.Select(e => e.Codec).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return new HardwareDevice
        {
            DeviceId           = "cpu",
            DisplayName        = "CPU",
            SupportedCodecs    = codecs,
            Encoders           = encoders,
            DefaultConcurrency = DefaultConcurrencyFor("cpu"),
            IsHardware         = true,
        };
    }

    /// <summary>
    ///     Detects available hardware acceleration by testing encoders.
    ///     Populates both the legacy primary <see cref="_detectedHardware"/> string
    ///     and the full <see cref="_detectedDevices"/> list. Result is cached after
    ///     first detection — subsequent calls short-circuit.
    /// </summary>
    private async Task<string> DetectHardwareAccelerationAsync()
    {
        if (_detectedHardware != null)
            return _detectedHardware;

        await _detectionGate.WaitAsync();
        try
        {
            // Double-check after acquiring the gate — a concurrent caller may have
            // just finished the full detection while we waited.
            if (_detectedHardware != null)
                return _detectedHardware;
            return await DetectHardwareAccelerationCoreAsync();
        }
        finally
        {
            _detectionGate.Release();
        }
    }

    private async Task<string> DetectHardwareAccelerationCoreAsync()
    {
        bool windows = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
        bool macOs   = RuntimeInformation.IsOSPlatform(OSPlatform.OSX);
        // One device per card: every Intel/AMD render node, every NVIDIA GPU, each confirmed
        // Windows Quick Sync adapter. Jobs carry the card they run on (HardwareCardId).
        var devices = await new HardwareCardScanner(await CreateHardwareScanHostAsync(windows, macOs)).ScanAsync();

        if (!windows && !macOs)
        {
            // Fallbacks for callers that hold no card: the first VAAPI/Quick Sync card's vainfo
            // decode profiles (instead of the static Elkhart Lake baseline) and whether the
            // first Intel card uses Quick Sync. Card-aware paths read the card itself.
            var renderNodeDevice = devices.FirstOrDefault(d => d.Api is "vaapi" or "qsv");
            if (renderNodeDevice?.DecodeCodecs is { Count: > 0 } decode)
                _vaapiDecodeCodecs = new HashSet<string>(decode);
            if (devices.FirstOrDefault(d => d.Vendor == "intel")?.Api == "qsv")
                LinuxIntelUsesQsv = true;
        }

        // Always add a CPU device so the master has a fallback slot pool — every
        // worker can software-encode regardless of GPU presence.
        devices.Add(await MakeCpuDeviceAsync());

        // Tests pin an injected device list; the constructor's background detection
        // must not clobber it mid-test.
        if (!_devicesPinnedForTest)
            _detectedDevices = devices;

        // Legacy primary: the vendor of the first hardware device, else "none". Preserves the
        // original auto-resolution semantics for callers that haven't yet
        // moved to the per-device API.
        var primary = devices.FirstOrDefault(d => d.IsHardware);
        _detectedHardware = primary == null ? "none" : HardwareCards.VendorOf(primary);

        if (primary == null)
            Log.Information("Auto-detect: No hardware acceleration available, using software");

        return _detectedHardware;
    }

    /// <summary>
    ///     The real environment for <see cref="HardwareCardScanner"/>: this FFmpeg's encoder
    ///     inventory (probes are skipped for encoders the build lacks), the probe runner, vainfo,
    ///     and the host's <c>LIBVA_DRIVER_NAME</c>.
    /// </summary>
    private async Task<HardwareScanHost> CreateHardwareScanHostAsync(bool windows, bool macOs)
    {
        HashSet<string> encoders;
        try
        {
            encoders = (await _ffmpegCapabilities.GetVideoEncodersAsync())
                .Select(e => e.Encoder)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception ex)
        {
            Log.Warning($"Auto-detect: FFmpeg encoder inventory unavailable — probing every encoder: {ex.Message}");
            encoders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }

        var hostDriver = Environment.GetEnvironmentVariable("LIBVA_DRIVER_NAME");
        return new HardwareScanHost
        {
            IsWindows       = windows,
            IsMacOS         = macOs,
            Encoders        = encoders,
            Probe           = RunEncoderProbeAsync,
            Run             = RunFfmpegForStderrAsync,
            Vainfo          = RunVainfoAsync,
            HostLibvaDriver = string.IsNullOrWhiteSpace(hostDriver) ? null : hostDriver.Trim(),
            // Rockchip MPP (experimental, Linux): used once its decode → RGA scale → encode probe passes.
            IncludeRockchip = !windows && !macOs,
            TempDirectory   = Path.GetTempPath(),
            Info            = message => Log.Information(message),
        };
    }

    /// <summary>
    ///     Applies per-process environment overrides to a child process: a value sets the
    ///     variable, null removes it. Keeps per-card state such as <c>LIBVA_DRIVER_NAME</c> out of
    ///     this process's own environment, which every concurrent child would otherwise share.
    /// </summary>
    internal static void ApplyProcessEnvironment(ProcessStartInfo psi, IReadOnlyDictionary<string, string?>? environment)
    {
        if (environment == null) return;
        foreach (var (name, value) in environment)
        {
            if (value == null) psi.Environment.Remove(name);
            else psi.Environment[name] = value;
        }
    }

    /// <summary>
    ///     Runs FFmpeg once and returns its exit code and stderr (10 s limit; a timeout or a
    ///     failure to start returns -1). Detection reads NVENC's GPU list and d3d11va's adapter
    ///     line from it.
    /// </summary>
    private async Task<(int ExitCode, string Stderr)> RunFfmpegForStderrAsync(string args, IReadOnlyDictionary<string, string?>? environment)
    {
        try
        {
            var psi = new ProcessStartInfo(_ffmpegPath)
            {
                Arguments = args,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            ApplyProcessEnvironment(psi, environment);

            using var process = new Process { StartInfo = psi };
            process.Start();
            // Start both reads before waiting — see RunEncoderProbeAsync.
            var stderrTask = process.StandardError.ReadToEndAsync();
            _ = process.StandardOutput.ReadToEndAsync();
            await Task.WhenAny(process.WaitForExitAsync(), Task.Delay(10000));
            if (!process.HasExited)
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                return (-1, "");
            }
            return (process.ExitCode, await stderrTask);
        }
        catch (Exception ex)
        {
            Log.Information($"Auto-detect: ffmpeg failed to start: {ex.Message}");
            return (-1, "");
        }
    }

    /// <summary>
    ///     Runs vainfo against one render node with the given VAAPI driver (empty: libva's own
    ///     choice) and returns its output (stdout, else stderr). 5 s limit. Throws when vainfo
    ///     can't start; detection logs that and carries on.
    /// </summary>
    private static async Task<string> RunVainfoAsync(string nodePath, string driver)
    {
        var psi = new ProcessStartInfo("vainfo")
        {
            Arguments = $"--display drm --device {nodePath}",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        ApplyProcessEnvironment(psi, HardwareCardScanner.DriverEnvironment(driver));

        using var process = new Process { StartInfo = psi };
        process.Start();

        // Start both reads BEFORE waiting — awaiting ReadToEndAsync first would
        // only complete when the process exits, making the timeout unreachable
        // (and risking a pipe-buffer deadlock between stdout and stderr).
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        await Task.WhenAny(process.WaitForExitAsync(), Task.Delay(5000));
        if (!process.HasExited)
        {
            try { process.Kill(entireProcessTree: true); } catch { }
        }
        var stdout = await stdoutTask;
        var stderr = await stderrTask;
        return !string.IsNullOrEmpty(stdout) ? stdout : stderr;
    }

    /// <summary>
    ///     Returns every <c>/dev/dri/renderD*</c> node sorted by the trailing index so
    ///     iteration is deterministic. Returns an empty array when the <c>/dev/dri</c>
    ///     directory is missing (Windows, macOS, container without GPU passthrough).
    /// </summary>
    internal static string[] EnumerateRenderNodes() => HardwareCardScanner.EnumerateRenderNodes("/dev/dri");

    /// <summary>
    ///     Maps a <c>/dev/dri/renderD*</c> node to a Snacks device family by reading its
    ///     PCI vendor id from sysfs (<c>/sys/class/drm/{node}/device/vendor</c>):
    ///     <c>0x1002</c>→<c>"amd"</c>, <c>0x8086</c>→<c>"intel"</c>, <c>0x10de</c>→<c>"nvidia"</c>.
    ///     Returns <see langword="null"/> when the file is missing or the id is unrecognised.
    /// </summary>
    internal static string? ReadRenderNodeVendor(string nodePath) => HardwareCardScanner.ReadRenderNode("/sys", nodePath).Vendor;

    /// <summary>
    ///     Tests whether a hardware encoder is functional by running a minimal encode.
    ///     Tries each probe variant from <see cref="BuildEncoderProbeAttempts"/> in order;
    ///     a pass on any variant means the encoder is usable (the real encode negotiates
    ///     its own mode — see <see cref="CalibrateVaapiQualityAsync"/>).
    /// </summary>
    private async Task<bool> TestEncoderAsync(string hwFlags, string encoder, string encoderArgs = "",
                                              IReadOnlyDictionary<string, string?>? environment = null)
    {
        foreach (var (args, variant) in BuildEncoderProbeAttempts(hwFlags, encoder, encoderArgs))
        {
            if (await RunEncoderProbeAsync(args, variant.Length == 0 ? encoder : $"{encoder} ({variant})", environment))
                return true;
        }
        return false;
    }

    /// <summary>
    ///     Builds the ordered ffmpeg argument sets used to probe an encoder; a pass on
    ///     any attempt marks the encoder usable. The <c>variant</c> element names the
    ///     non-default attempt for log output ("" for the plain attempt).
    ///
    ///     <para>VAAPI encoders are probed with the CQP flags real encodes use — twice:
    ///     plain first, then with <c>-low_power 1</c>. Neither attempt alone covers the
    ///     hardware matrix. AMD (Mesa radeonsi) only exposes the normal entrypoint
    ///     (VAEntrypointEncSlice) and rejects <c>-low_power</c> with EINVAL; LP-only
    ///     Intel parts (Jasper Lake, Elkhart Lake, and the ADL-N/Twin Lake N-series —
    ///     N95/N100/N305/N355) only expose VAEntrypointEncSliceLP and reject plain CQP.
    ///     Probing only one mode has shipped a regression in each direction already —
    ///     LP-only dropped every AMD encode to software, plain-only dropped LP-only
    ///     Intel to software. Plain goes first so healthy AMD and full-featured Intel
    ///     never pay a second probe.</para>
    ///
    ///     <para>AMF encoders also get two attempts: bare defaults first, then with an
    ///     explicit usage/quality/CQP session. A 9070 XT (RDNA4, Adrenalin 26.7.1)
    ///     reported AMF undetected while an explicitly configured <c>hevc_amf</c>
    ///     session (<c>-usage transcoding -quality quality -qp_i 24 -qp_p 24</c>)
    ///     encoded fine, and HEVC/AV1-init-only AMF failures on RDNA4 are a known
    ///     driver defect class (LizardByte/Sunshine#5385) — so default-parameter init
    ///     alone can't be trusted to prove absence. <c>-qp_i/-qp_p</c> are H.264/HEVC
    ///     options; the AV1 attempt carries only the session flags.</para>
    ///
    ///     <para><paramref name="encoderArgs"/> are encoder options that pick the card
    ///     (NVENC's <c>-gpu N</c>); they follow <c>-c:v</c> in every attempt.</para>
    /// </summary>
    internal static (string args, string variant)[] BuildEncoderProbeAttempts(string hwFlags, string encoder, string encoderArgs = "")
    {
        // Keep the generic probe tiny, but use a normal media resolution for AMF.
        // RDNA4 (RX 9070 XT / Adrenalin 26.7.1) accepts H.264 at 256x256 while
        // HEVC and AV1 reject that frame size from encoder->Init() with
        // AMF_OUT_OF_RANGE. That false negative registered the AMD device as
        // H.264-only even though a real 1080p hevc_amf encode worked. One 1080p
        // frame is still cheap while exercising a resolution every AMF codec is
        // expected to support. Rockchip MPP's minimum frame size isn't documented,
        // so its probe uses an ordinary 720p frame.
        string source = encoder.Contains("amf", StringComparison.OrdinalIgnoreCase)
            ? "color=c=black:s=1920x1080:r=30:d=0.1"
            : encoder.Contains("rkmpp", StringComparison.OrdinalIgnoreCase)
            ? "color=c=black:s=1280x720:r=30:d=0.1"
            : "color=c=black:s=256x256:d=0.1";
        string cardArgs = string.IsNullOrWhiteSpace(encoderArgs) ? "" : encoderArgs.Trim() + " ";
        string Args(string vf, string extra) =>
            $"-y {hwFlags} -f lavfi -i {source} {vf} -c:v {encoder} {cardArgs}{extra} -frames:v 1 -f null -";

        if (encoder.Contains("vaapi"))
        {
            const string vf = "-vf format=nv12|vaapi,hwupload";
            string cqp = $"-rc_mode CQP -global_quality:v {VaapiQualityScale.For(encoder).FixedCqp}";
            return
            [
                (Args(vf, cqp), ""),
                (Args(vf, $"-low_power 1 {cqp}"), "low_power"),
            ];
        }

        if (encoder.Contains("amf"))
        {
            string explicitFlags = encoder.Contains("av1")
                ? "-usage transcoding -quality quality -pix_fmt yuv420p"
                : "-usage transcoding -quality quality -qp_i 24 -qp_p 24 -pix_fmt yuv420p";
            return
            [
                (Args("", ""), ""),
                (Args("", explicitFlags), "explicit_session"),
            ];
        }

        return [(Args("", ""), "")];
    }

    /// <summary>
    ///     Runs a single encoder probe attempt. <paramref name="label"/> is the encoder
    ///     name plus the probe variant, used only for log output. <paramref name="environment"/>
    ///     overrides variables for this process only (detection's per-card <c>LIBVA_DRIVER_NAME</c>).
    /// </summary>
    private async Task<bool> RunEncoderProbeAsync(string args, string label, IReadOnlyDictionary<string, string?>? environment = null)
    {
        try
        {
            var psi = new ProcessStartInfo(_ffmpegPath)
            {
                Arguments = args,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            ApplyProcessEnvironment(psi, environment);

            using var process = new Process { StartInfo = psi };
            process.Start();

            // Start the reads but DON'T await them before the timeout wait —
            // ReadToEndAsync only completes when ffmpeg exits, so awaiting it
            // first made the 10s hang-protection unreachable. A hung driver
            // probe would wedge hardware detection forever. Drain stdout too:
            // a redirected-but-unread pipe can fill and deadlock the process.
            var stderrTask = process.StandardError.ReadToEndAsync();
            _ = process.StandardOutput.ReadToEndAsync();

            await Task.WhenAny(process.WaitForExitAsync(), Task.Delay(10000));
            if (!process.HasExited)
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                Log.Warning($"Auto-detect: {label} test timed out");
                return false;
            }
            var stderr = await stderrTask;

            Log.Information($"Auto-detect: {label} test exit={process.ExitCode}");
            if (process.ExitCode != 0)
            {
                // Get last 500 chars of stderr (actual error is at the end, not the build config at the start)
                var errTail = stderr.Length > 500 ? stderr.Substring(stderr.Length - 500) : stderr;
                Log.Information($"Auto-detect: {label} stderr (tail): {errTail}");
            }

            return process.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    ///     Resolves "auto" to a concrete hardware acceleration type.
    ///     For explicit selections, returns as-is.
    ///
    ///     <para>Once a concrete device family is in hand, also fills in
    ///     <see cref="EncoderOptions.HardwareDevicePath"/> from the locally detected
    ///     <see cref="HardwareDevice.DevicePath"/> so VAAPI jobs target the render
    ///     node detection picked instead of falling back to the legacy renderD128
    ///     default. Skips the path lookup when the caller pre-set a path (e.g. a
    ///     test fixture exercising a specific node) or when the family doesn't
    ///     map to a node path (NVIDIA, Windows QSV/AMF, Apple, CPU).</para>
    /// </summary>
    private async Task ResolveHardwareAccelerationAsync(EncoderOptions options)
    {
        if (options.HardwareAcceleration.Equals("auto", StringComparison.OrdinalIgnoreCase))
        {
            options.HardwareAcceleration = await DetectHardwareAccelerationAsync();
        }

        if (!string.Equals(options.HardwareAcceleration, "none", StringComparison.OrdinalIgnoreCase))
        {
            // An unpinned job runs on the first card of the resolved vendor.
            var card = string.IsNullOrEmpty(options.HardwareCardId) ? GetDetectedDevice(options.HardwareAcceleration) : null;
            if (card != null && HardwareCards.IsCardId(card.DeviceId)) options.HardwareCardId = card.DeviceId;
            options.HardwareDevicePath ??= GetDevicePathForDeviceId(options.HardwareCardId ?? options.HardwareAcceleration);
        }
    }

    /// <summary>
    ///     Returns <c>true</c> if the specified hardware acceleration mode maps to VAAPI (Intel/AMD on Linux).
    ///     Always returns <c>false</c> on Windows since VAAPI is Linux-only.
    /// </summary>
    private bool IsVaapiAcceleration(string hardwareAcceleration)
    {
        // VAAPI only exists on Linux — never use VAAPI paths on Windows
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            return false;

        return hardwareAcceleration.ToLower() is "intel" or "amd";
    }

    /// <summary>
    ///     VAAPI decode profiles parsed from vainfo during hardware detection.
    ///     Null until (and unless) detection has run — e.g. vainfo missing or an
    ///     explicitly configured vendor that skipped auto-detect.
    /// </summary>
    private static volatile HashSet<string>? _vaapiDecodeCodecs;

    /// <summary>
    ///     Returns <c>true</c> if the source video codec is supported by VAAPI hardware
    ///     decoding. Uses the decode profiles parsed from vainfo when detection captured
    ///     them; otherwise falls back to the Elkhart Lake (J6412) baseline
    ///     (h264, hevc, mpeg2, vp8, vp9, mjpeg).
    /// </summary>
    internal static bool CanVaapiDecode(ProbeResult? probe) => CanVaapiDecode(probe, _vaapiDecodeCodecs);

    internal static bool CanVaapiDecode(ProbeResult? probe, HashSet<string>? detectedDecodeCodecs)
    {
        var stream = probe?.Streams?.FirstOrDefault(s => s.CodecType == "video");
        var codec = stream?.CodecName;
        if (codec is null) return false;
        // Codec support alone isn't enough — the codec's profile has to be one the
        // decode engine handles (see IsHwDecodableVideoProfile). vainfo lists
        // codec-level profiles, so the detected set can't answer this either.
        if (!IsHwDecodableVideoProfile(stream)) return false;
        if (detectedDecodeCodecs != null) return detectedDecodeCodecs.Contains(codec);
        // J6412 (Elkhart Lake) VAAPI decode: h264, hevc, mpeg2, vp8, vp9, jpeg
        return codec is "h264" or "hevc" or "mpeg2video" or "vp8" or "vp9" or "mjpeg";
    }

    /// <summary>
    ///     Returns <c>false</c> when the video stream's codec profile is one no consumer
    ///     GPU decodes in hardware, regardless of vendor. Today that's H.264 outside
    ///     8-bit 4:2:0: High 10 (yuv420p10le), High 4:2:2 and High 4:4:4 have no
    ///     fixed-function decoder on Intel, AMD, or NVIDIA. Forcing the hwaccel path on
    ///     such a source fails every packet (QSV: "Error querying IO surface:
    ///     unsupported"; VAAPI: "Failed to get HW config"; cuvid: "Codec not
    ///     supported") — the job never produces a frame, so route it to software
    ///     decode up front instead. Unknown profile / pix_fmt is treated as decodable.
    /// </summary>
    internal static bool IsHwDecodableVideoProfile(Models.Stream? stream)
    {
        if (stream is null) return true;
        if (!string.Equals(stream.CodecName, "h264", StringComparison.OrdinalIgnoreCase)) return true;

        var profile = stream.Profile ?? "";
        if (profile.Contains("10", StringComparison.Ordinal)
            || profile.Contains("4:2:2", StringComparison.Ordinal)
            || profile.Contains("4:4:4", StringComparison.Ordinal))
            return false;

        var pixFmt = stream.PixFmt ?? "";
        // yuv420p is 8-bit 4:2:0; anything carrying a bit-depth suffix or a non-4:2:0
        // sampling (yuv420p10le, yuv422p, yuv444p10le, ...) needs the High 10 / 4:2:2 /
        // 4:4:4 profile even when ffprobe leaves the profile string blank.
        if (pixFmt.Contains("10", StringComparison.Ordinal)
            || pixFmt.Contains("12", StringComparison.Ordinal)
            || pixFmt.Contains("14", StringComparison.Ordinal)
            || pixFmt.Contains("16", StringComparison.Ordinal)
            || pixFmt.Contains("422", StringComparison.Ordinal)
            || pixFmt.Contains("444", StringComparison.Ordinal))
            return false;

        return true;
    }

    /// <summary>
    ///     Extracts ffmpeg codec names with a decode (VLD) entrypoint from vainfo output.
    ///     Profile lines look like <c>"VAProfileHEVCMain10 : VAEntrypointVLD"</c>; encode
    ///     entrypoints (EncSlice/EncSliceLP) on the same profile are ignored here.
    /// </summary>
    internal static HashSet<string> ParseVaapiDecodeCodecs(string vainfoOutput)
    {
        (string prefix, string codec)[] profileMap =
        [
            ("VAProfileH264", "h264"),
            ("VAProfileHEVC", "hevc"),
            ("VAProfileAV1", "av1"),
            ("VAProfileVP9", "vp9"),
            ("VAProfileVP8", "vp8"),
            ("VAProfileMPEG2", "mpeg2video"),
            ("VAProfileJPEG", "mjpeg"),
            ("VAProfileVC1", "vc1"),
        ];
        var result = new HashSet<string>();
        foreach (var raw in vainfoOutput.Split('\n'))
        {
            var line = raw.Trim();
            if (!line.Contains("VAEntrypointVLD")) continue;
            foreach (var (prefix, codec) in profileMap)
            {
                if (line.StartsWith(prefix, StringComparison.Ordinal))
                {
                    result.Add(codec);
                    break;
                }
            }
        }
        return result;
    }

    /// <summary>
    ///     Returns the FFmpeg initialization flags for the specified hardware acceleration mode.
    ///     On Windows, maps Intel → QSV and AMD → AMF. On Linux, maps Intel/AMD → VAAPI.
    ///     When <paramref name="hwDecode"/> is <c>false</c>, initializes the VAAPI device but skips
    ///     forcing hardware decode (software decode + VAAPI encode mode).
    /// </summary>
    internal static string GetInitFlags(string hardwareAcceleration, bool hwDecode = true)
        => GetInitFlags(hardwareAcceleration, devicePath: null, RuntimeInformation.IsOSPlatform(OSPlatform.Windows), LinuxIntelUsesQsv, hwDecode);

    /// <summary>
    ///     Path-aware overload. <paramref name="devicePath"/> selects the VAAPI render
    ///     node (e.g. <c>/dev/dri/renderD129</c>); <see langword="null"/> falls back to
    ///     <c>/dev/dri/renderD128</c> for compatibility with the legacy single-node
    ///     assumption. Use this overload from the dispatch path so jobs land on the
    ///     same node detection picked.
    /// </summary>
    internal static string GetInitFlags(string hardwareAcceleration, string? devicePath, bool hwDecode = true)
        => GetInitFlags(hardwareAcceleration, devicePath, RuntimeInformation.IsOSPlatform(OSPlatform.Windows), LinuxIntelUsesQsv, hwDecode);

    /// <summary>
    ///     Pure overload that takes <paramref name="isWindows"/> explicitly so unit tests can
    ///     exercise the VAAPI / QSV / AMF branches independently of the test host OS.
    /// </summary>
    internal static string GetInitFlags(string hardwareAcceleration, bool isWindows, bool hwDecode)
        => GetInitFlags(hardwareAcceleration, devicePath: null, isWindows, linuxIntelQsv: false, hwDecode);

    /// <summary>
    ///     Pure overload with explicit OS gate AND device-path injection. The four VAAPI
    ///     branches use <paramref name="devicePath"/> when set, falling back to renderD128
    ///     so single-GPU machines get the same flag string they always have.
    /// </summary>
    internal static string GetInitFlags(string hardwareAcceleration, string? devicePath, bool isWindows, bool hwDecode)
        => GetInitFlags(hardwareAcceleration, devicePath, isWindows, linuxIntelQsv: false, hwDecode);

    /// <summary>
    ///     Pure overload with explicit OS gate, device path, and Linux-QSV preference. When
    ///     <paramref name="linuxIntelQsv"/> is <c>true</c> and we're on Linux, Intel jobs
    ///     use the QSV pipeline (<c>-hwaccel qsv -qsv_device {path}</c>) instead of VAAPI.
    ///     <paramref name="linuxIntelQsv"/> is ignored on Windows, where QSV is always the
    ///     Intel path, and for non-Intel hwaccel values.
    /// </summary>
    internal static string GetInitFlags(string hardwareAcceleration, string? devicePath, bool isWindows, bool linuxIntelQsv, bool hwDecode)
    {
        var node = string.IsNullOrEmpty(devicePath) ? "/dev/dri/renderD128" : devicePath;
        return hardwareAcceleration.ToLower() switch
        {
            // Software decode + QSV encode: init the device but don't force hwaccel decode
            "intel" when isWindows && !hwDecode => "-y -init_hw_device qsv=hw -filter_hw_device hw",
            "intel" when isWindows => "-y -hwaccel qsv -hwaccel_output_format qsv -qsv_device auto",
            "amd" when isWindows => "-y -hwaccel auto",
            // Linux Intel QSV: derive a QSV device from VAAPI on the same render node
            // when input is software-decoded, so the encoder can still find a QSV
            // context. Full pipeline when input is hw-decodable.
            "intel" when linuxIntelQsv && !hwDecode => $"-y -init_hw_device vaapi=va:{node} -init_hw_device qsv=hw@va -filter_hw_device hw",
            "intel" when linuxIntelQsv => $"-y -hwaccel qsv -hwaccel_output_format qsv -qsv_device {node}",
            // Software decode + VAAPI encode: init the device but don't force hwaccel decode
            "intel" when !hwDecode => $"-y -init_hw_device vaapi=hw:{node} -filter_hw_device hw",
            "amd" when !hwDecode => $"-y -init_hw_device vaapi=hw:{node} -filter_hw_device hw",
            "intel" => $"-y -init_hw_device vaapi=hw:{node} -hwaccel vaapi -hwaccel_output_format vaapi -filter_hw_device hw",
            "amd" => $"-y -init_hw_device vaapi=hw:{node} -hwaccel vaapi -hwaccel_output_format vaapi -filter_hw_device hw",
            "nvidia" => "-y -hwaccel cuda",
            "apple" => "-y -hwaccel videotoolbox",
            _ => "-y"
        };
    }

    /// <summary>
    ///     Card-aware pure overload: the job's card decides the render node, Linux Quick Sync
    ///     versus VAAPI (<see cref="HardwareDevice.Api"/>), and — when several cards of a vendor
    ///     exist — the index: <c>-hwaccel_device N</c> for NVIDIA, <c>-qsv_device N</c> (or a
    ///     <c>child_device=N</c> Quick Sync device for software decode) for a Windows Intel
    ///     adapter. A card of another vendor than <paramref name="hardwareAcceleration"/> is
    ///     ignored; without a card the flags are the single-device ones above, using
    ///     <paramref name="devicePath"/> and <see cref="LinuxIntelUsesQsv"/>.
    /// </summary>
    internal static string GetInitFlags(string hardwareAcceleration, HardwareDevice? card, bool isWindows, bool hwDecode, string? devicePath = null)
    {
        var vendor = (hardwareAcceleration ?? "").ToLowerInvariant();
        if (card != null && !string.Equals(HardwareCards.VendorOf(card), vendor, StringComparison.Ordinal)) card = null;

        if (card is { ExplicitIndex: true, Index: int index })
        {
            if (vendor == "nvidia")
                return $"-y -hwaccel cuda -hwaccel_device {index}";
            if (vendor == "intel" && isWindows)
                return hwDecode
                    ? $"-y -hwaccel qsv -hwaccel_output_format qsv -qsv_device {index}"
                    : $"-y -init_hw_device qsv=hw:hw_any,child_device={index} -filter_hw_device hw";
        }

        bool linuxIntelQsv = card != null ? card.Api == "qsv" : LinuxIntelUsesQsv;
        return GetInitFlags(hardwareAcceleration ?? "", card?.DevicePath ?? devicePath, isWindows, linuxIntelQsv, hwDecode);
    }

    /// <summary>
    ///     Encoder options that put <paramref name="encoder"/> on the job's card, emitted right
    ///     after <c>-c:v</c>: NVENC's <c>-gpu N</c> when several NVIDIA GPUs exist (or the card
    ///     isn't GPU 0). Empty otherwise — a single card keeps its exact old command line.
    /// </summary>
    internal static string GetEncoderDeviceArgs(string encoder, HardwareDevice? card) =>
        card is { ExplicitIndex: true, Index: int index }
        && encoder.EndsWith("_nvenc", StringComparison.OrdinalIgnoreCase)
        && string.Equals(HardwareCards.VendorOf(card), "nvidia", StringComparison.Ordinal)
            ? $"-gpu {index} "
            : "";

    /// <summary>
    ///     Returns the explicit NVDEC (cuvid) input decoder flag for the given source codec, or
    ///     <see cref="string.Empty"/> when none applies. Forces NVDEC instead of relying on
    ///     <c>-hwaccel cuda</c>'s auto-attach, which silently falls back to a software decoder
    ///     on some driver/setup combinations (datacenter Windows drivers, vGPU profiles, etc.).
    /// </summary>
    internal static string GetNvidiaInputDecoder(string? sourceCodec) =>
        (sourceCodec?.ToLowerInvariant()) switch
        {
            "h264"       => "-c:v h264_cuvid",
            "hevc"       => "-c:v hevc_cuvid",
            "av1"        => "-c:v av1_cuvid",
            "vp9"        => "-c:v vp9_cuvid",
            "vp8"        => "-c:v vp8_cuvid",
            "vc1"        => "-c:v vc1_cuvid",
            "mpeg2video" => "-c:v mpeg2_cuvid",
            "mpeg4"      => "-c:v mpeg4_cuvid",
            "mjpeg"      => "-c:v mjpeg_cuvid",
            _ => ""
        };

    /// <summary>
    ///     Maps the user's encoder preference and hardware acceleration setting to the
    ///     concrete FFmpeg encoder name (e.g., <c>"hevc_vaapi"</c>, <c>"hevc_nvenc"</c>, <c>"libx265"</c>).
    /// </summary>
    internal static string GetEncoder(EncoderOptions options)
        => GetEncoder(options, RuntimeInformation.IsOSPlatform(OSPlatform.Windows), LinuxIntelUsesQsv);

    /// <summary>
    ///     The encoder name comes from settings, imported presets, per-request options, and
    ///     cluster job metadata, then rides string fragments (encoder probes, <c>-c:v</c>).
    ///     Refuse anything that isn't one plain token instead of letting it become extra
    ///     FFmpeg options.
    /// </summary>
    internal static string RequirePlainEncoder(string encoder)
    {
        // Trimmed: surrounding whitespace was always harmless (the fragment tokenizer drops it).
        var trimmed = encoder.Trim();
        return FfmpegArgumentList.IsPlainValue(trimmed)
            ? trimmed
            : throw new InvalidOperationException($"'{encoder}' is not a valid FFmpeg encoder name.");
    }

    /// <summary>
    ///     Pure overload that takes the OS gate and Linux-QSV preference explicitly so unit
    ///     tests can exercise every branch (QSV / VAAPI / AMF / NVENC / VideoToolbox)
    ///     independently of the test host. <paramref name="linuxIntelQsv"/> only matters
    ///     when <paramref name="isWindows"/> is <c>false</c> and the hwaccel is "intel".
    /// </summary>
    internal static string GetEncoder(EncoderOptions options, bool isWindows, bool linuxIntelQsv)
    {
        // Case-insensitive: Encoder can come from settings.json or per-folder overrides
        // where casing isn't enforced; the UI's ENCODER_MAP is lowercase but external
        // entry points aren't, and a non-matching codec string silently falls through
        // to passing the raw value to ffmpeg.
        var encoder = options.Encoder ?? "";
        // Named families only (hevc_* included): a name that names no codec stays as given.
        var family  = VideoEncoderRegistry.EncoderCodec(encoder);
        bool isAv1  = family == "av1";
        bool isH265 = family == "h265";
        bool isH264 = family == "h264";
        bool intelUsesQsv = isWindows || linuxIntelQsv;

        return options.HardwareAcceleration.ToLower() switch
        {
            // AV1 encoders
            "intel" when intelUsesQsv && isAv1 => "av1_qsv",
            "amd" when isWindows && isAv1 => "av1_amf",
            "intel" when isAv1 => "av1_vaapi",
            "amd" when isAv1 => "av1_vaapi",
            "nvidia" when isAv1 => "av1_nvenc",
            // H.264 encoders
            "intel" when intelUsesQsv && isH264 => "h264_qsv",
            "amd" when isWindows && isH264 => "h264_amf",
            "intel" when isH264 => "h264_vaapi",
            "amd" when isH264 => "h264_vaapi",
            "nvidia" when isH264 => "h264_nvenc",
            // H.265 encoders
            "intel" when intelUsesQsv && isH265 => "hevc_qsv",
            "amd" when isWindows && isH265 => "hevc_amf",
            "intel" when isH265 => "hevc_vaapi",
            "amd" when isH265 => "hevc_vaapi",
            "nvidia" when isH265 => "hevc_nvenc",
            // VideoToolbox (macOS). H.264 + HEVC encode in hardware. AV1 has no
            // av1_videotoolbox encoder in ffmpeg yet, so we use libsvtav1 software encode —
            // input is still hw-decoded via "-hwaccel videotoolbox" (see GetInitFlags),
            // ffmpeg auto-downloads frames to system memory before the software encoder.
            "apple" when isAv1 => "libsvtav1",
            "apple" when isH265 => "hevc_videotoolbox",
            "apple" when isH264 => "h264_videotoolbox",
            // Rockchip MPP (experimental): H.264 + HEVC, 8-bit. No Rockchip SoC encodes
            // AV1, so AV1 stays on SVT-AV1 (the scheduler never sends AV1 to the card).
            "rockchip" when isAv1 => "libsvtav1",
            "rockchip" when isH265 => "hevc_rkmpp",
            "rockchip" when isH264 => "h264_rkmpp",
            _ => encoder
        };
    }

    /// <summary>
    ///     Returns the software fallback encoder for the user's codec preference.
    ///     Used when the requested hardware encoder isn't available on the system.
    /// </summary>
    internal static string GetSoftwareFallbackEncoder(EncoderOptions options)
    {
        // Case-insensitive — same reason as GetEncoder above.
        var encoder = options.Encoder ?? "";
        bool isAv1  = encoder.Contains("av1", StringComparison.OrdinalIgnoreCase)
                   || encoder.Contains("svt", StringComparison.OrdinalIgnoreCase);
        bool isH264 = !isAv1 && encoder.Contains("264", StringComparison.OrdinalIgnoreCase);
        if (isAv1) return "libsvtav1";
        if (isH264) return "libx264";
        return "libx265";
    }

    /// <summary>
    ///     Quality bounds for VAAPI CQP encoding. <c>-global_quality</c> is codec-scale
    ///     dependent: h264_vaapi/hevc_vaapi take a 0–51 QP, but av1_vaapi maps it to the
    ///     AV1 quantizer index (1–255, ~5x coarser). Using the H.264 scale for AV1 pins
    ///     the encoder at near-lossless quality, so calibration can never reach the
    ///     bitrate target and every conversion ends in "no savings".
    /// </summary>
    internal readonly record struct VaapiQualityScale(int Start, int Min, int Max, int MaxStep, int FixedCqp)
    {
        /// <summary>Log-bitrate slope per quality unit assumed before two passes exist (0.72x per +2 units on the 51 scale).</summary>
        internal double DefaultLogSlope => Math.Log(0.72) / 2.0 * 51.0 / Max;

        /// <summary>Fitted slopes shallower than this are treated as measurement noise.</summary>
        internal double MinUsableLogSlope => -0.05 * 51.0 / Max;

        internal static VaapiQualityScale For(string encoder) => encoder.Contains("av1")
            ? new VaapiQualityScale(Start: 120, Min: 90, Max: 255, MaxStep: 20, FixedCqp: 125)
            : new VaapiQualityScale(Start: 24, Min: 18, Max: 51, MaxStep: 4, FixedCqp: 25);
    }

    /// <summary>
    ///     SVT-AV1 takes a numeric preset (0 = slowest/best, 13 = fastest/worst) instead
    ///     of the libx264/libx265 preset names. Maps the shared UI preset string into
    ///     SVT-AV1's range so a user who picks "slow" in the UI actually gets slower
    ///     encodes on AV1 too. Unknown values fall back to 6 (matches the prior hardcode).
    /// </summary>
    internal static int MapSvtAv1Preset(string preset) => (preset ?? "").ToLowerInvariant() switch
    {
        "veryslow" => 2,
        "slow"     => 4,
        "medium"   => 6,
        "fast"     => 8,
        "veryfast" => 10,
        _          => 6,
    };

    /// <summary>
    ///     NVENC accepts slow/medium/fast (plus p1–p7 and legacy hp/hq) but NOT the
    ///     libx264-style "veryslow"/"veryfast" the UI offers — those fail with
    ///     "Error setting option preset" before the encoder opens. Map the two
    ///     unsupported extremes onto NVENC's nearest named preset.
    /// </summary>
    internal static string MapNvencPreset(string preset) => (preset ?? "").ToLowerInvariant() switch
    {
        "veryslow" => "slow",
        "veryfast" => "fast",
        ""         => "medium",
        var p      => p,
    };

    /// <summary>
    ///     AMD AMF encoders (h264_amf, hevc_amf, av1_amf) only accept three quality
    ///     presets: "speed", "balanced", "quality". Passing the libx265-style names
    ///     ("veryslow" etc.) makes FFmpeg fail with "Unable to parse preset option
    ///     value". Maps the shared UI preset onto AMF's three-step ladder.
    /// </summary>
    internal static string MapAmfPreset(string preset) => (preset ?? "").ToLowerInvariant() switch
    {
        "veryslow" => "quality",
        "slow"     => "quality",
        "medium"   => "balanced",
        "fast"     => "speed",
        "veryfast" => "speed",
        _          => "balanced",
    };

    /// <summary>
    ///     Computes the output file path for a work item.
    ///     Prefers <c>EncodeDirectory</c>, then <c>OutputDirectory</c>, then the source file's directory.
    ///     Output file is named <c>"{basename} [snacks].{ext}"</c>.
    /// </summary>
    private string GetOutputPath(WorkItem workItem, EncoderOptions options)
    {
        string fileName = _fileService.RemoveExtension(workItem.FileName);
        string extension = FormatExtension(options.Format);
        string snacksName = $"{fileName} [snacks]{extension}";

        if (!string.IsNullOrEmpty(options.EncodeDirectory))
        {
            return Path.Combine(options.EncodeDirectory, snacksName);
        }
        else if (!string.IsNullOrEmpty(options.OutputDirectory))
        {
            return Path.Combine(options.OutputDirectory, snacksName);
        }
        else
        {
            string originalDir = _fileService.GetDirectory(workItem.Path);
            return Path.Combine(originalDir, snacksName);
        }
    }

    /// <summary>
    ///     Removes the staging tag from the filename for in-place replacement.
    ///     Preserves the containing directory and the encoded file's extension.
    /// </summary>
    internal static string GetCleanOutputName(string snacksPath)
    {
        string dir = Path.GetDirectoryName(snacksPath) ?? "";
        string fileName = Path.GetFileNameWithoutExtension(snacksPath).Replace(" [snacks]", "");
        string extension = Path.GetExtension(snacksPath);
        return Path.Combine(dir, fileName + extension);
    }

    /// <summary>
    ///     Does iterative test encodes at two file locations to find the right QP for the
    ///     target bitrate. Samples at ~25% and ~60% of the file (30s each) and averages the
    ///     results. For short files (<90s) falls back to a single sample. Starts at QP 24,
    ///     adjusts per iteration, and stops when within 15% of target or after 6 iterations.
    /// </summary>
    private async Task<(int qp, bool useLowPower)> CalibrateVaapiQualityAsync(WorkItem workItem, EncoderOptions options, string inputPath, long targetKbps)
    {
        int maxIterations = 6;
        double tolerance = 0.15; // within 15% of target

        // Build sample points: two 30s samples at 25% and 60%, or one shorter sample for short files
        var samples = new List<(string seekTime, int duration)>();
        if (workItem.Length >= 90)
        {
            samples.Add((FormatSeekTime((int)(workItem.Length * 0.25)), 30));
            samples.Add((FormatSeekTime((int)(workItem.Length * 0.60)), 30));
        }
        else
        {
            // Short file — single sample, capped to avoid overrunning the file
            int sampleDuration = Math.Max(5, (int)(workItem.Length * 0.4));
            int seekSeconds = Math.Max(0, (int)(workItem.Length * 0.30));
            // Don't seek + duration past the end of the file
            if (seekSeconds + sampleDuration > (int)workItem.Length)
                seekSeconds = Math.Max(0, (int)workItem.Length - sampleDuration);
            samples.Add((FormatSeekTime(seekSeconds), sampleDuration));
        }

        bool canHwDecode = CanVaapiDecode(workItem.Probe, CardDecodeCodecs(options));
        string initFlags = CardInitFlags(options.HardwareAcceleration, options, canHwDecode);
        string encoder = CardEncoder(options);
        var cardEnvironment = CardEnvironment(CardFor(options));
        var scale = VaapiQualityScale.For(encoder);
        int gop = ComputeGop(workItem);
        // Use p010 for 10-bit content, nv12 for 8-bit
        bool is10Bit = workItem.Probe?.Streams?.Any(s =>
            s.CodecType == "video" && (s.PixFmt?.Contains("10") == true || s.Profile?.Contains("10") == true)) == true;
        string vaapiFormat = is10Bit ? "p010" : "nv12";
        // hwupload only needed for sw decode → hw encode; hw-decoded frames are already on the GPU
        string hwFilter = canHwDecode ? "" : $"-vf format={vaapiFormat}|vaapi,hwupload";

        // LP mode is Intel-specific (VAEntrypointEncSliceLP); AMD only supports VAEntrypointEncSlice
        bool isIntel = options.HardwareAcceleration.Equals("intel", StringComparison.OrdinalIgnoreCase);
        bool[] lowPowerModes = isIntel ? [true, false] : [false];
        foreach (bool lowPower in lowPowerModes)
        {
            string lpFlag = lowPower ? "-low_power 1 " : "";
            string modeLabel = lowPower ? "LP mode" : "normal mode";
            int currentQp = scale.Start;
            // QP -> peak kbps from prior passes in this mode; used to detect oscillation
            // and bisect between a bracketing pair rather than re-testing the same QP.
            var tested = new Dictionary<int, long>();

            for (int iteration = 1; iteration <= maxIterations; iteration++)
            {
                await LogAsync(workItem.Id,
                    $"Calibration pass {iteration}/{maxIterations} ({modeLabel}) — testing QP {currentQp} at {samples.Count} location(s)...");

                // Run test encodes at each sample point, track per-sample bitrates
                var sampleResults = new List<long>();
                bool sampleFailed = false;
                foreach (var (seekTime, duration) in samples)
                {
                    long kbps = await RunTestEncodeAsync(inputPath, initFlags, encoder, hwFilter, lpFlag, currentQp, seekTime, duration, gop, cardEnvironment);
                    if (kbps <= 0)
                    {
                        sampleFailed = true;
                        break;
                    }
                    if (workItem.Bitrate > 0 && kbps > workItem.Bitrate * 5)
                    {
                        sampleFailed = true;
                        if (lowPower)
                            await LogAsync(workItem.Id,
                                $"LP mode output ({kbps}kbps at {seekTime}) is absurdly high — retrying without low_power...");
                        else
                            await LogAsync(workItem.Id,
                                $"VAAPI output ({kbps}kbps at {seekTime}) is absurdly high — encoder broken for this file");
                        break;
                    }
                    sampleResults.Add(kbps);
                }

                if (sampleFailed)
                {
                    if (lowPower) break; // try normal mode
                    return (-1, false);
                }

                // Use the peak (highest bitrate) sample for calibration — complex scenes
                // are what overshoot the target, so we tune QP to the worst case
                long peakKbps = sampleResults.Max();
                long avgKbps = sampleResults.Sum() / sampleResults.Count;
                tested[currentQp] = peakKbps;

                double ratio = (double)peakKbps / targetKbps;
                await LogAsync(workItem.Id,
                    $"Pass {iteration}: QP {currentQp} → peak {peakKbps}kbps, avg {avgKbps}kbps (target {targetKbps}kbps, ratio {ratio:F2}x)");

                if (ratio >= (1 - tolerance) && ratio <= (1 + tolerance))
                {
                    await LogAsync(workItem.Id,
                        $"QP {currentQp} is within {tolerance:P0} of target. Using QP {currentQp} ({modeLabel}).");
                    return (currentQp, lowPower);
                }

                // Already below target and at minimum QP — can't increase quality further
                if (peakKbps <= targetKbps && currentQp <= scale.Min)
                {
                    await LogAsync(workItem.Id,
                        $"QP {currentQp} already at minimum and below target. Using QP {currentQp} ({modeLabel}).");
                    return (currentQp, lowPower);
                }

                var (nextQp, convergedReason) = PlanNextCalibrationQp(tested, currentQp, peakKbps, targetKbps, scale);
                if (nextQp is null)
                {
                    await LogAsync(workItem.Id,
                        $"Calibration converged on {modeLabel} — {convergedReason}. Selecting best observed.");
                    break;
                }

                currentQp = nextQp.Value;
            }

            // Pick the best tested QP: prefer highest-quality (lowest QP) whose peak
            // is at or under the upper tolerance bound; otherwise fall back to the QP
            // whose peak is closest to target so we don't return an untested last guess.
            if (tested.Count > 0)
            {
                long upperBound = (long)(targetKbps * (1 + tolerance));
                var underBound  = tested.Where(kv => kv.Value <= upperBound).ToList();
                int chosenQp = underBound.Count > 0
                    ? underBound.OrderBy(kv => kv.Key).First().Key
                    : tested.OrderBy(kv => Math.Abs(kv.Value - targetKbps)).First().Key;

                await LogAsync(workItem.Id,
                    $"Calibration complete after {tested.Count} pass(es). Using QP {chosenQp} " +
                    $"(peak {tested[chosenQp]}kbps vs target {targetKbps}kbps) ({modeLabel}).");
                return (chosenQp, lowPower);
            }

            // Every pass in this mode failed before producing a measurable bitrate
            // (e.g. iGPUs with no HEVC LP entrypoint — common on pre-Tiger Lake Intel
            // and on Proxmox LXC where GuC firmware isn't loaded). Fall through to
            // normal mode; in normal mode, signal incompatibility so the retry chain
            // skips conservative-HW (a no-op for VAAPI) and goes straight to software.
            if (lowPower)
            {
                await LogAsync(workItem.Id,
                    $"{modeLabel}: encoder rejected every sample — falling back to normal mode.");
                continue;
            }
            await LogAsync(workItem.Id,
                $"{modeLabel}: encoder rejected every sample — VAAPI cannot encode this file.");
            return (-1, false);
        }

        // Both LP and normal mode failed
        return (-1, false);
    }

    /// <summary>
    ///     Picks the next QP for a calibration pass, or null when the search has
    ///     converged and the best tested QP should be selected. If prior passes
    ///     bracket the target, bisect within the bracket — converges in ~log2(range)
    ///     passes and is immune to the encoder's nonlinear QP→bitrate curve. Only
    ///     extrapolates along the measured (or default) log-linear slope when no
    ///     bracket exists yet. All bounds and steps come from <paramref name="scale"/>
    ///     so AV1's 1–255 qindex and H.264/HEVC's 0–51 QP both search their full range.
    /// </summary>
    internal static (int? nextQp, string? convergedReason) PlanNextCalibrationQp(
        IReadOnlyDictionary<int, long> tested, int currentQp, long peakKbps, long targetKbps, VaapiQualityScale scale)
    {
        int? lowQp  = tested.Where(kv => kv.Value >  targetKbps).Select(kv => (int?)kv.Key).DefaultIfEmpty(null).Max(); // higher bitrate = lower QP
        int? highQp = tested.Where(kv => kv.Value <= targetKbps).Select(kv => (int?)kv.Key).DefaultIfEmpty(null).Min(); // lower bitrate = higher QP

        if (lowQp.HasValue && highQp.HasValue)
        {
            if (highQp.Value - lowQp.Value <= 1)
                return (null, $"adjacent QPs {lowQp}/{highQp} bracket target");

            int nextQp = (lowQp.Value + highQp.Value) / 2;
            if (tested.ContainsKey(nextQp))
                nextQp = (lowQp.Value + highQp.Value + 1) / 2;
            if (tested.ContainsKey(nextQp))
                return (null, $"bracket {lowQp}–{highQp} exhausted");
            return (nextQp, null);
        }

        // No bracket — extrapolate. Fit the slope from prior samples when we
        // have ≥2; the default heuristic is wrong for many VAAPI encoders
        // (real slope is often steeper), so a fixed model overshoots and
        // skips past the bracket on each pass.
        double logSlopePerQp;
        if (tested.Count >= 2)
        {
            var sorted = tested.OrderBy(kv => kv.Key).ToList();
            var firstSample = sorted.First();
            var lastSample  = sorted.Last();
            double s = Math.Log((double)lastSample.Value / firstSample.Value) / (lastSample.Key - firstSample.Key);
            // Reject positive/near-zero slopes (measurement noise) — fall back to default
            logSlopePerQp = s < scale.MinUsableLogSlope ? s : scale.DefaultLogSlope;
        }
        else
        {
            logSlopePerQp = scale.DefaultLogSlope;
        }

        double qpDelta = Math.Log((double)targetKbps / peakKbps) / logSlopePerQp;
        int adjustment = (int)Math.Round(qpDelta);
        if (adjustment == 0) adjustment = peakKbps > targetKbps ? 1 : -1;
        // Cap step to keep extrapolation sane — the QP→bitrate curve gets
        // steeper at higher QP, so a long extrapolation often overshoots.
        adjustment = Math.Clamp(adjustment, -scale.MaxStep, scale.MaxStep);

        int planned = Math.Clamp(currentQp + adjustment, scale.Min, scale.Max);
        if (tested.ContainsKey(planned))
        {
            // Predictor wants a duplicate — step further in the same direction
            // to find a novel QP and establish the bracket.
            int direction = peakKbps > targetKbps ? 1 : -1;
            int candidate = planned + direction;
            while (candidate >= scale.Min && candidate <= scale.Max && tested.ContainsKey(candidate))
                candidate += direction;
            if (candidate < scale.Min || candidate > scale.Max)
                return (null, "no novel QP available");
            planned = candidate;
        }

        return (planned, null);
    }

    /// <summary>
    ///     Measures the true video-only bitrate by remuxing 30 seconds of video
    ///     (no audio, no subs) with -c:v copy to null. This is near-instant since
    ///     it's just a copy, and gives us the actual video bitrate without audio
    ///     inflating the number. Returns 0 if measurement fails.
    /// </summary>
    private async Task<long> MeasureVideoBitrateAsync(WorkItem workItem)
    {
        const int sampleDuration = 15;

        // Seek to ~30% into the file for a representative sample
        int seekSeconds = Math.Max(0, (int)(workItem.Length * 0.30));
        // Don't seek past the end
        if (seekSeconds + sampleDuration > (int)workItem.Length)
            seekSeconds = Math.Max(0, (int)workItem.Length - sampleDuration);

        int actualDuration = Math.Min(sampleDuration, Math.Max(5, (int)workItem.Length));
        string seekTime = FormatSeekTime(seekSeconds);

        // The path is a discrete argument: a quote in a media file name must not be able
        // to end the token and append options of its own.
        var command = new FfmpegArgumentList()
            .AddLegacyFragment($"-y -ss {seekTime}")
            .Add("-i", workItem.Path)
            .AddLegacyFragment($"-t {actualDuration} -c:v copy -an -sn -f null -");

        try
        {
            var psi = new ProcessStartInfo(_ffmpegPath)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            command.ApplyTo(psi);

            using var process = new Process { StartInfo = psi };
            process.Start();

            var stderrTask = process.StandardError.ReadToEndAsync();
            var stdoutTask = process.StandardOutput.ReadToEndAsync();

            // Async wait — the old synchronous WaitForExit pinned a threadpool
            // thread for up to 30s per measured file during library scans.
            await Task.WhenAny(process.WaitForExitAsync(), Task.Delay(30000));
            if (!process.HasExited)
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                return 0;
            }

            var outputText = await stderrTask;
            var sizeMatch = Regex.Match(outputText, @"video:\s*(\d+)\s*(?:kB|KiB)");
            var timeMatch = Regex.Match(outputText, @"time=\s*(\d+):(\d+):(\d+)\.(\d+)");
            if (sizeMatch.Success && timeMatch.Success)
            {
                long videoKb = long.Parse(sizeMatch.Groups[1].Value);
                double measuredSeconds = int.Parse(timeMatch.Groups[1].Value) * 3600
                                        + int.Parse(timeMatch.Groups[2].Value) * 60
                                        + int.Parse(timeMatch.Groups[3].Value)
                                        + double.Parse("0." + timeMatch.Groups[4].Value, NumberStyles.Float, CultureInfo.InvariantCulture);
                if (measuredSeconds < 1) return 0;
                return (long)(videoKb * 8 / measuredSeconds);
            }
        }
        catch { }

        return 0;
    }

    /// <summary> Formats a duration in seconds as an HH:MM:SS seek time string for FFmpeg. </summary>
    private static string FormatSeekTime(int seconds)
    {
        return $"{seconds / 3600:D2}:{(seconds % 3600) / 60:D2}:{seconds % 60:D2}";
    }

    /// <summary>
    ///     Runs a short test encode to measure the actual output bitrate for a given VAAPI QP value.
    ///     Returns the measured bitrate in kbps, or 0 if the encode produced no output.
    /// </summary>
    private async Task<long> RunTestEncodeAsync(string inputPath, string initFlags, string encoder, string hwFilter, string lpFlag, int qp, string seekTime, int duration, int gop,
                                                IReadOnlyDictionary<string, string?>? environment = null)
    {
        // Same -g as the real encode — GOP length changes the measured bitrate.
        var command = new FfmpegArgumentList()
            .AddLegacyFragment($"{initFlags} -ss {seekTime}")
            .Add("-i", inputPath)
            .AddLegacyFragment(
                $"-t {duration} -c:v {encoder} {lpFlag}{hwFilter} -g {gop} -rc_mode CQP -global_quality:v {qp} " +
                $"-an -sn -f null -");

        Log.Information($"Calibration command: ffmpeg {command}");

        try
        {
            var psi = new ProcessStartInfo(_ffmpegPath)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            command.ApplyTo(psi);
            ApplyProcessEnvironment(psi, environment);

            using var process = new Process { StartInfo = psi };
            process.Start();

            // Read all stderr (contains FFmpeg output including summary line)
            var stderrTask = process.StandardError.ReadToEndAsync();
            // Drain stdout to prevent deadlock
            var stdoutTask = process.StandardOutput.ReadToEndAsync();

            // Async wait — VAAPI calibration can run up to 6 iterations × 2 samples
            // and used to pin a threadpool thread for the whole time.
            await Task.WhenAny(process.WaitForExitAsync(), Task.Delay(120000));
            if (!process.HasExited)
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                return -1;
            }

            var outputText = await stderrTask;
            var sizeMatch = Regex.Match(outputText, @"video:\s*(\d+)\s*(?:kB|KiB)");
            if (sizeMatch.Success)
            {
                long outputKb = long.Parse(sizeMatch.Groups[1].Value);
                return outputKb * 8 / duration; // kbps
            }

            // Log stderr to help diagnose failures — grab error lines and tail
            var lines = outputText.Split('\n', StringSplitOptions.RemoveEmptyEntries);
            var errorLines = lines.Where(l => l.Contains("Error", StringComparison.OrdinalIgnoreCase)
                || l.Contains("failed", StringComparison.OrdinalIgnoreCase)
                || l.Contains("Invalid", StringComparison.OrdinalIgnoreCase)
                || l.Contains("Impossible", StringComparison.OrdinalIgnoreCase)
                || l.Contains("not support", StringComparison.OrdinalIgnoreCase));
            var tail = string.Join("\n", lines.TakeLast(15));
            var errors = string.Join("\n", errorLines);
            Log.Warning($"Calibration test produced no measurable output.\nErrors: {errors}\nLast lines:\n{tail}");
        }
        catch (Exception ex) { Log.Information($"Calibration test exception: {ex.Message}"); }

        return -1;
    }

    private async Task<string> GetCropParametersAsync(WorkItem workItem, EncoderOptions options, string inputPath)
    {
        await LogAsync(workItem.Id, "Getting crop values.");

        int lengthInMinutes = (int)workItem.Length / 60;
        string startTime = lengthInMinutes > 20 ? "00:10:00" : "00:00:00";
        // Seconds-granular so files under a minute don't end up with -t 00:00:00
        // (which decodes zero frames and silently disables cropping).
        int sampleSeconds = lengthInMinutes > 20
            ? 600
            : (int)Math.Clamp(workItem.Length, 1, 600);
        string duration = TimeSpan.FromSeconds(sampleSeconds).ToString(@"hh\:mm\:ss");

        // cropdetect is a software-only filter, so the sample must decode into
        // system memory. VAAPI/QSV init flags include -hwaccel_output_format
        // (frames stay on the GPU → the filter graph fails and crop detection
        // silently no-ops), so those decode in software. NVIDIA/Apple emit a
        // plain -hwaccel whose frames land in system memory — keep the
        // hardware-assisted decode there; a 10-minute 4K sample is expensive
        // on CPU.
        bool hwDecodeSafeForCropdetect =
            options.HardwareAcceleration.Equals("nvidia", StringComparison.OrdinalIgnoreCase) ||
            options.HardwareAcceleration.Equals("apple", StringComparison.OrdinalIgnoreCase);
        string initFlags = hwDecodeSafeForCropdetect
            ? CardInitFlags(options.HardwareAcceleration, options) + " "
            : "";
        var command = new FfmpegArgumentList()
            .AddLegacyFragment($"{initFlags}-ss {startTime}")
            .Add("-i", inputPath)
            .AddLegacyFragment($"-t {duration} -vf cropdetect=24:2:8 -f null -");

        var cropValues = new ConcurrentDictionary<string, int>();

        var processStartInfo = new ProcessStartInfo(_ffmpegPath)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        command.ApplyTo(processStartInfo);

        using var process = new Process { StartInfo = processStartInfo };

        process.ErrorDataReceived += (s, e) =>
        {
            if (e.Data != null && e.Data.Contains("crop="))
            {
                var match = Regex.Match(e.Data, @"crop=([^\s]+)");
                if (match.Success)
                {
                    string crop = match.Groups[1].Value;
                    cropValues.AddOrUpdate(crop, 1, (_, count) => count + 1);
                }
            }
        };

        process.Start();
        process.BeginErrorReadLine();
        process.BeginOutputReadLine();

        // Timeout cropdetect at 3 minutes to prevent hangs (async wait — the
        // synchronous WaitForExit pinned a threadpool thread for the duration).
        await Task.WhenAny(process.WaitForExitAsync(), Task.Delay(180000));
        if (!process.HasExited)
        {
            try { process.Kill(entireProcessTree: true); } catch { }
            await LogAsync(workItem.Id, "Crop detection timed out, skipping.");
            return "";
        }
        // Let the async event readers flush their final lines.
        process.WaitForExit();

        if (cropValues.Count == 0)
            return "";

        string mostCommonCrop = cropValues.Aggregate((x, y) => x.Value > y.Value ? x : y).Key;
        await LogAsync(workItem.Id, $"Detected crop: {mostCommonCrop}");
        return $"crop={mostCommonCrop}";
    }

    private Task RunFfmpegAsync(string command, WorkItem workItem, CancellationToken cancellationToken = default,
                                IReadOnlyDictionary<string, string?>? environment = null) =>
        RunFfmpegAsync(new FfmpegArgumentList().AddLegacyFragment(command), workItem, cancellationToken, environment);

    /// <param name="environment"> Variables for this ffmpeg only (the card's <c>LIBVA_DRIVER_NAME</c>); null value removes one. </param>
    internal async Task RunFfmpegAsync(FfmpegArgumentList command, WorkItem workItem, CancellationToken cancellationToken = default,
                                       IReadOnlyDictionary<string, string?>? environment = null)
    {
        // On Linux, FFmpeg's stderr switches to block-buffered when piped, which delays
        // progress reporting for minutes. Wrap with stdbuf to force line buffering.
        var usesStdbuf = !RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
            && File.Exists("/usr/bin/stdbuf");
        var processStartInfo = new ProcessStartInfo(usesStdbuf ? "/usr/bin/stdbuf" : _ffmpegPath)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        if (usesStdbuf)
        {
            processStartInfo.ArgumentList.Add("-eL");
            processStartInfo.ArgumentList.Add(_ffmpegPath);
        }
        command.ApplyTo(processStartInfo);
        ApplyProcessEnvironment(processStartInfo, environment);

        var process = new Process { StartInfo = processStartInfo };
        // Publish the process under the work item's ID so cancel/stop can
        // find this specific encode without affecting peers running on other
        // device slots. The earlier _activeProcess singleton is gone.
        lock (_activeLock)
        {
            if (_activeLocalJobs.TryGetValue(workItem.Id, out var slot))
                slot.Process = process;
        }
        var errorOutput = new ConcurrentQueue<string>();
        var lastProgressUpdate = DateTime.MinValue;
        var lastActivity = DateTime.UtcNow;
        // Final muxing phase produces no output — slow NAS drives need extra time
        const int stallTimeoutSeconds = 300;

        process.Start();
        IDisposable? priorityScope = null;
        try { priorityScope = _batchPriority.Track(process); } catch { /* scheduling only: never fails an encode */ }

        // Read stderr manually — FFmpeg uses \r for progress lines which
        // BeginErrorReadLine() doesn't split on Linux .NET
        var stderrTask = Task.Run(async () =>
        {
            try
            {
                var buffer = new char[4096];
                var lineBuilder = new System.Text.StringBuilder();
                var stream = process.StandardError;

                int read;
                while ((read = await stream.ReadAsync(buffer, 0, buffer.Length)) > 0)
                {

                    for (int i = 0; i < read; i++)
                    {
                        if (buffer[i] == '\r' || buffer[i] == '\n')
                        {
                            if (lineBuilder.Length > 0)
                            {
                                var line = lineBuilder.ToString();
                                lineBuilder.Clear();

                                errorOutput.Enqueue(line);
                                // Only the tail is ever read (TakeLast on failure); without a
                                // cap a multi-hour encode accumulates every progress line.
                                while (errorOutput.Count > 100) errorOutput.TryDequeue(out _);
                                lastActivity = DateTime.UtcNow;

                                try
                                {
                                    if (line.Contains("time=") && workItem.Length > 0)
                                    {
                                        var match = Regex.Match(line, @"time=(\d{2}:\d{2}:\d{2}\.\d{2,})");
                                        if (match.Success)
                                        {
                                            var timeStr = match.Groups[1].Value;
                                            var seconds = _ffprobeService.DurationStringToSeconds(timeStr);
                                            var progress = (int)Math.Clamp(Math.Round(seconds / workItem.Length * 100), 0, 99);

                                            workItem.Progress = progress;

                                            var now = DateTime.UtcNow;
                                            if ((now - lastProgressUpdate).TotalSeconds >= 2)
                                            {
                                                lastProgressUpdate = now;
                                                await _hubContext.Clients.All.SendAsync("WorkItemUpdated", workItem);
                                                await LogAsync(workItem.Id, $"FFmpeg: {line}");

                                                if (_progressCallbacks.TryGetValue(workItem.Id, out var progressCb))
                                                    _ = progressCb(workItem.Id, progress);
                                            }
                                        }
                                    }
                                    else if (!string.IsNullOrWhiteSpace(line))
                                    {
                                        // Forward non-progress lines (errors, warnings, info)
                                        await LogAsync(workItem.Id, $"FFmpeg: {line}");
                                    }
                                }
                                catch { }
                            }
                        }
                        else
                        {
                            lineBuilder.Append(buffer[i]);
                        }
                    }
                }
            }
            catch { }
        });

        // Drain stdout to prevent the process from blocking on a full pipe buffer.
        var stdoutTask = Task.Run(async () =>
        {
            try { await process.StandardOutput.ReadToEndAsync(); } catch { }
        });

        // Wait for exit but kill the process if it stalls (no output for stallTimeoutSeconds).
        // The finally block guarantees the reader tasks are drained and the Process handle
        // is disposed on EVERY exit path — the cancel/stop throws used to leak both.
        int exitCode;
        try
        {
            var exitTask = process.WaitForExitAsync();
            while (!exitTask.IsCompleted)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    await LogAsync(workItem.Id, "Cancellation requested — killing FFmpeg process.");
                    try { process.Kill(entireProcessTree: true); } catch { }
                    await exitTask; // Wait for kill to complete
                    throw new OperationCanceledException("Encoding was cancelled.");
                }

                Task delayTask;
                try { delayTask = Task.Delay(30000, cancellationToken); }
                catch (OperationCanceledException)
                {
                    await LogAsync(workItem.Id, "Cancellation requested — killing FFmpeg process.");
                    try { process.Kill(entireProcessTree: true); } catch { }
                    await exitTask;
                    throw new OperationCanceledException("Encoding was cancelled.");
                }
                var winner = await Task.WhenAny(exitTask, delayTask);
                if (winner != exitTask && !process.HasExited)
                {
                    if ((DateTime.UtcNow - lastActivity).TotalSeconds >= stallTimeoutSeconds)
                    {
                        await LogAsync(workItem.Id,
                            $"FFmpeg stalled (no output for {stallTimeoutSeconds} seconds). Killing process.");
                        try { process.Kill(entireProcessTree: true); } catch { }
                        await exitTask; // Wait for kill to complete
                        break;
                    }
                }
            }

            if (workItem.Status is WorkItemStatus.Cancelled or WorkItemStatus.Stopped)
                throw new OperationCanceledException("Encoding was cancelled.");

            exitCode = process.ExitCode;
        }
        finally
        {
            // Ensure ffmpeg is dead before awaiting the readers so they can't hang
            // on an open pipe, then drain them and release the process handle.
            try
            {
                if (!process.HasExited)
                    process.Kill(entireProcessTree: true);
            }
            catch { }
            try { await stderrTask; } catch { }
            try { await stdoutTask; } catch { }

            lock (_activeLock)
            {
                if (_activeLocalJobs.TryGetValue(workItem.Id, out var slot)) slot.Process = null;
            }
            try { priorityScope?.Dispose(); } catch { }
            process.Dispose();
        }

        if (exitCode != 0)
        {
            var errorText = string.Join("\n", errorOutput.ToArray().TakeLast(10));
            await LogAsync(workItem.Id, $"FFmpeg failed with exit code {exitCode}");
            await LogAsync(workItem.Id, $"Last error lines:\n{errorText}");
            throw new Exception($"FFmpeg exited with code {exitCode}. Error: {errorText}");
        }
    }

    private async Task HandleConversionFailure(
        WorkItem workItem,
        EncoderOptions options,
        string outputPath,
        string reason,
        bool subtitlesWereStripped,
        bool swDecodeWasForced = false,
        bool conservativeHwFlagsTried = false,
        IReadOnlyList<SubtitleExtractionService.OcrMuxResult>? cachedOcrSrts = null,
        string? cachedOcrMuxTmpDir = null,
        bool imageSubtitlesAlreadyDropped = false,
        bool skipPlacement = false,
        CancellationToken cancellationToken = default)
    {
        await LogAsync(workItem.Id, $"Conversion failed: {reason}");

        try
        {
            await _fileService.FileDeleteAsync(outputPath);
            await LogAsync(workItem.Id, "Cleaned up failed output file.");
        }
        catch (Exception ex)
        {
            await LogAsync(workItem.Id, $"Warning: Could not clean up output file: {ex.Message}");
        }

        // Classify the failure once — order of the retry tiers below is driven by this.
        // Decoder-side failures (hwaccel decoder rejected the stream: QSV "Error querying
        // IO surface", the per-packet "Error submitting packet to decoder", cuvid "Codec
        // not supported") must not be mistaken for encoder feature errors — the tail of
        // that stderr also says "Function not implemented" / "not supported", and
        // re-running with conservative *encoder* flags would replay the same decode.
        bool isDecoderError =
            reason.Contains("Error querying IO surface", StringComparison.OrdinalIgnoreCase) ||
            reason.Contains("Error submitting packet to decoder", StringComparison.OrdinalIgnoreCase) ||
            reason.Contains("Error while decoding", StringComparison.OrdinalIgnoreCase) ||
            reason.Contains("[dec:", StringComparison.OrdinalIgnoreCase);

        bool isEncoderFeatureError = !isDecoderError && (
            reason.Contains("not supported", StringComparison.OrdinalIgnoreCase) ||
            reason.Contains("Provided device doesn't support", StringComparison.OrdinalIgnoreCase) ||
            reason.Contains("Error while opening encoder", StringComparison.OrdinalIgnoreCase) ||
            reason.Contains("Invalid FrameType", StringComparison.OrdinalIgnoreCase) ||
            reason.Contains("Function not implemented", StringComparison.OrdinalIgnoreCase));

        bool isHwEncoder = !options.HardwareAcceleration.Equals("none", StringComparison.OrdinalIgnoreCase);
        // Rockchip MPP has no optional encoder flags (conservative mode would replay the same
        // command), and its decode/RGA errors aren't known text: any failure of an attempt
        // that still decoded through MPP retries in software below.
        bool isRkmpp = workItem.VideoEncoderName?.EndsWith("_rkmpp", StringComparison.Ordinal) == true;

        // Retry 1: Hardware encoder rejected a feature flag (older NVENC silicon missing
        // Temporal AQ, QSV iGPUs missing oneVPL lookahead). Try this BEFORE stripping
        // subtitles — the failure has nothing to do with the sub streams, and stripping
        // them would drop the cached OCR tracks from the final output for no reason.
        if (isEncoderFeatureError && isHwEncoder && !isRkmpp && !conservativeHwFlagsTried)
        {
            await LogAsync(workItem.Id, "Retrying with conservative hardware encoder flags...");
            workItem.Progress = 0;
            await _hubContext.Clients.All.SendAsync("WorkItemUpdated", workItem);
            await ConvertVideoAsync(workItem, options,
                stripSubtitles: subtitlesWereStripped,
                forceSwDecode: swDecodeWasForced,
                useConservativeHwFlags: true,
                cachedOcrSrts: cachedOcrSrts,
                cachedOcrMuxTmpDir: cachedOcrMuxTmpDir,
                dropImageSubtitlesOnly: imageSubtitlesAlreadyDropped,
                skipPlacement: skipPlacement,
                cancellationToken: cancellationToken);
            return;
        }

        // Retry 2: Software decode + HW encode for hwaccel filter graph / decoder errors.
        // VAAPI/QSV: drops -hwaccel and routes SW frames into the encoder.
        // NVIDIA: drops the explicit -c:v <src>_cuvid (cuvid decoder rejected the profile,
        // or nvcuvid isn't loaded on this driver/setup); -hwaccel cuda's auto-attach + native
        // decoder still runs, so NVENC keeps the GPU encode path.
        // This tier runs BEFORE the subtitle tiers: a decode/filter format error has
        // nothing to do with sub streams, and stripping subs first meant the eventual
        // sw-decode success shipped without subtitles for no reason.
        bool isHwaccelError = isDecoderError
            || reason.Contains("hwaccel", StringComparison.OrdinalIgnoreCase)
            || reason.Contains("filter graph", StringComparison.OrdinalIgnoreCase)
            || reason.Contains("Impossible to convert", StringComparison.OrdinalIgnoreCase)
            || reason.Contains("hwupload", StringComparison.OrdinalIgnoreCase)
            || reason.Contains("Reconfiguring filter", StringComparison.OrdinalIgnoreCase)
            || reason.Contains("cuvid", StringComparison.OrdinalIgnoreCase)
            || reason.Contains("nvcuvid", StringComparison.OrdinalIgnoreCase)
            || reason.Contains("ffnvcodec", StringComparison.OrdinalIgnoreCase)
            || reason.Contains("Failed to get HW config", StringComparison.OrdinalIgnoreCase);

        bool isVaapi = IsVaapiAcceleration(options.HardwareAcceleration);
        bool isNvidia = options.HardwareAcceleration.Equals("nvidia", StringComparison.OrdinalIgnoreCase);
        // Windows QSV isn't a VAAPI mode but has its own sw-decode init arm.
        bool isWindowsQsv = RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
            && options.HardwareAcceleration.Equals("intel", StringComparison.OrdinalIgnoreCase);

        if (((isHwaccelError && (isVaapi || isNvidia || isWindowsQsv)) || isRkmpp) && !swDecodeWasForced)
        {
            await LogAsync(workItem.Id,
                isNvidia
                    ? "Retrying without explicit NVDEC decoder (falling back to -hwaccel cuda auto-attach)..."
                    : isRkmpp
                    ? "Retrying with software decode + Rockchip MPP encode..."
                    : "Retrying with software decode + hardware encode...");
            workItem.Progress = 0;
            await _hubContext.Clients.All.SendAsync("WorkItemUpdated", workItem);
            await ConvertVideoAsync(workItem, options,
                stripSubtitles: subtitlesWereStripped,
                forceSwDecode: true,
                useConservativeHwFlags: conservativeHwFlagsTried,
                cachedOcrSrts: cachedOcrSrts,
                cachedOcrMuxTmpDir: cachedOcrMuxTmpDir,
                dropImageSubtitlesOnly: imageSubtitlesAlreadyDropped,
                skipPlacement: skipPlacement,
                cancellationToken: cancellationToken);
            return;
        }

        // Retry 3a: Drop image-based subs only — keeps OCR'd SRTs and text-based (srt/ass)
        // streams. Bitmap streams (PGS/VOBSUB/DVB) are the most common cause of subtitle
        // failures; many failures clear once they're removed without sacrificing the rest
        // of the user's subtitles. Only relevant when the user opted into MKV pass-through.
        bool wasPassingBitmaps = FfprobeService.IsMatroska(options.Format) && options.PassThroughImageSubtitlesMkv;
        if (!subtitlesWereStripped && !imageSubtitlesAlreadyDropped && wasPassingBitmaps)
        {
            await LogAsync(workItem.Id, "Retrying without image-based subtitles...");
            workItem.Progress = 0;
            await _hubContext.Clients.All.SendAsync("WorkItemUpdated", workItem);
            await ConvertVideoAsync(workItem, options,
                stripSubtitles: false,
                useConservativeHwFlags: conservativeHwFlagsTried,
                cachedOcrSrts: cachedOcrSrts,
                cachedOcrMuxTmpDir: cachedOcrMuxTmpDir,
                dropImageSubtitlesOnly: true,
                skipPlacement: skipPlacement,
                cancellationToken: cancellationToken);
            return;
        }

        // Retry 3b: Strip all subtitles (covers broken streams that survived 3a).
        if (!subtitlesWereStripped)
        {
            await LogAsync(workItem.Id, "Retrying without subtitles...");
            workItem.Progress = 0;
            await _hubContext.Clients.All.SendAsync("WorkItemUpdated", workItem);
            await ConvertVideoAsync(workItem, options,
                stripSubtitles: true,
                useConservativeHwFlags: conservativeHwFlagsTried,
                cachedOcrSrts: cachedOcrSrts,
                cachedOcrMuxTmpDir: cachedOcrMuxTmpDir,
                skipPlacement: skipPlacement,
                cancellationToken: cancellationToken);
            return;
        }

        // Retry 4: Fall back to software encoding (resets subtitle stripping to try subs first on software)
        // Check the actual resolved encoder, not options.Encoder (which is the user's base preference
        // like "libsvtav1" that GetEncoder() maps to hardware variants like "av1_nvenc")
        bool isAlreadySoftware = options.HardwareAcceleration.Equals("none", StringComparison.OrdinalIgnoreCase);
        bool exactEncoderPinned = !string.IsNullOrWhiteSpace(workItem.VideoPlan?.ExplicitEncoder);
        if (options.RetryOnFail && !isAlreadySoftware && !exactEncoderPinned)
        {
            await LogAsync(workItem.Id, "Retrying with software encoding...");
            workItem.Progress = 0;
            await _hubContext.Clients.All.SendAsync("WorkItemUpdated", workItem);
            // Use the correct software encoder for the target codec — an H.264 target
            // must fall back to libx264, not libx265, or the retry silently changes
            // the output codec the user asked for.
            bool isAv1Target = string.Equals(options.Codec, "av1", StringComparison.OrdinalIgnoreCase);
            options.Encoder = isAv1Target ? "libsvtav1" : GetSoftwareFallbackEncoder(options);
            options.HardwareAcceleration = "none";
            options.HardwareCardId = null;
            await ConvertVideoAsync(workItem, options,
                stripSubtitles: false,
                cachedOcrSrts: cachedOcrSrts,
                cachedOcrMuxTmpDir: cachedOcrMuxTmpDir,
                skipPlacement: skipPlacement,
                cancellationToken: cancellationToken);
            return;
        }

        // All retries exhausted — original file is untouched. Clean up the OCR tmp dir
        // now that no retry will reuse it.
        TryCleanupOcrMuxDir(cachedOcrMuxTmpDir);
        await LogAsync(workItem.Id, "All retries exhausted. Original file is unchanged.");
        throw new Exception($"Conversion failed after retries: {reason}");
    }

    /// <summary>Returns the work item currently being encoded locally, or <c>null</c> when idle.</summary>
    /// <summary>
    ///     Legacy first-active accessor. Returns any one in-flight local
    ///     encode for callers that pre-date multi-slot scheduling. Multi-slot
    ///     callers should use <see cref="GetActiveLocalJobs"/>.
    /// </summary>
    public WorkItem? GetActiveWorkItem()
    {
        foreach (var kv in _activeLocalJobs) return kv.Value.Item;
        return null;
    }

    /// <summary>
    ///     Returns one <see cref="ActiveJobInfo"/> per in-flight local encode,
    ///     mirroring the shape of <see cref="ClusterNodeJobService.GetActiveJobs"/>
    ///     so the dashboard can render the master's self-card with the same
    ///     per-device chips and per-job progress bars used for remote nodes.
    /// </summary>
    public List<ActiveJobInfo> GetActiveLocalJobs()
    {
        var list = new List<ActiveJobInfo>();
        foreach (var kv in _activeLocalJobs)
        {
            list.Add(new ActiveJobInfo
            {
                JobId    = kv.Key,
                DeviceId = kv.Value.DeviceId,
                FileName = kv.Value.Item.FileName,
                Progress = kv.Value.Item.Progress,
                Phase    = "Encoding",
            });
        }
        return list;
    }

    /// <summary>Returns the encoder options from the most recently started queue run.</summary>
    public EncoderOptions? GetLastOptions() => _lastOptions;

    /// <summary>
    ///     Updates the cached encoder options so that queued items pick up
    ///     settings changes without needing a new scan, and wakes the
    ///     scheduler so a raised <c>MasterMusicConcurrency</c> takes effect on
    ///     the very next iteration. Capacity for music (and every other
    ///     master-local device) lives in the SlotLedger's resolver, which
    ///     reads <c>MasterMusicConcurrency</c> live from the options on every
    ///     reservation — no semaphore to resize.
    /// </summary>
    public void UpdateOptions(EncoderOptions options)
    {
        _lastOptions = options;
        SetQueueOrderNewestFirst(options.QueueNewestFirst);
        // A settings change (e.g. flipping hardware acceleration) can make rows the
        // scheduler had rotated past as "locally unservable" servable again. Mark the
        // window dirty rather than just waking the loop so the rotation offset resets and
        // the window snaps back to the head — otherwise newly-servable items can keep
        // getting skipped until some other queue mutation clears the offset.
        MarkQueueWindowDirty();
    }

    /// <summary> Current queue-order policy, exposed so the queue API pages the DB in the same order the scheduler dispatches. </summary>
    public bool QueueNewestFirst => _queueNewestFirst;

    /// <summary>
    ///     Resolves and persists <see cref="MediaFile.OriginalLanguage"/> for every row in
    ///     <paramref name="files"/> whose value is currently null. No-op when
    ///     <c>KeepOriginalLanguage</c> is off or no integration provider is wired.
    ///     The integration service caches per-show / per-movie, so a library with N files
    ///     across M titles makes ~M API calls, not N.
    /// </summary>
    /// <returns>The number of rows whose <c>OriginalLanguage</c> was newly populated.</returns>
    public async Task<int> BackfillOriginalLanguageAsync(
        IReadOnlyList<MediaFile> files,
        EncoderOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(files);
        ArgumentNullException.ThrowIfNull(options);
        if (!options.KeepOriginalLanguage || _integrationService == null) return 0;

        int filled = 0;
        foreach (var mf in files)
        {
            if (cancellationToken.IsCancellationRequested) break;
            if (!string.IsNullOrWhiteSpace(mf.OriginalLanguage)) continue;

            try
            {
                var resolved = await _integrationService.LookupOriginalLanguageAsync(
                    mf.FilePath, options.OriginalLanguageProvider, cancellationToken);
                if (string.IsNullOrEmpty(resolved)) continue;
                mf.OriginalLanguage = resolved;
                await _mediaFileRepo.UpsertAsync(mf);
                filled++;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch { /* lookup failures (incl. HTTP timeouts) fall back to the configured keep lists, matching ConvertVideoAsync */ }
        }
        return filled;
    }

    /// <summary>
    ///     Removes <see cref="WorkItemStatus.Pending"/> items from the local queue that no
    ///     longer need encoding under <paramref name="newOptions"/> — the inverse of the
    ///     scan-time skip ladder. Used by the settings-save flow when the user changes a
    ///     setting in the "no longer needs encoding" direction (e.g., adds an audio output
    ///     that re-queues a batch, then removes it). Without this, those items keep running
    ///     even though the setting that made them eligible has been reverted.
    ///
    ///     Active jobs (<see cref="WorkItemStatus.Processing"/>, etc.) are left alone — they
    ///     either finish or get cancelled explicitly. Remote-assigned items are also left
    ///     alone since they're not in <c>_workQueue</c> anymore (they're in worker hands).
    /// </summary>
    /// <param name="newOptions">The just-saved encoder options to evaluate against.</param>
    /// <returns>The number of pending items removed from the queue.</returns>
    public async Task<int> RemoveSettingsObsoletedQueueItemsAsync(EncoderOptions newOptions)
    {
        ArgumentNullException.ThrowIfNull(newOptions);

        // Step 1: snapshot the candidate (id, path) pairs under the queue lock. We don't
        // remove yet — the DB lookup that decides "is this still needed?" is async and
        // can't run under a lock. Holding the snapshot's ids lets us re-find the items
        // in step 3 and verify they're still Pending before removal.
        List<(string Id, string Path)> candidates;
        lock (_queueLock)
        {
            candidates = _workQueue
                .Where(w => w.Status == WorkItemStatus.Pending)
                .Select(w => (w.Id, w.Path))
                .ToList();
        }
        if (candidates.Count == 0) return 0;

        // Step 2: re-evaluate each candidate against the new options using its cached
        // MediaFile row. Items missing the row or the per-track summaries are left alone
        // (conservative: the next scan re-probes them).
        //
        // When KeepOriginalLanguage is on we resolve and cache the original language for
        // any row that doesn't have one yet — without it, WouldSkipUnderOptions can't see
        // the merged keep lists and would mis-predict drops on rows queued before the
        // OriginalLanguage cache existed. Live lookups go through the integration provider
        // and may be slow; the resolved value is persisted so subsequent re-evaluations are
        // cache hits.
        var idsToRemove = new HashSet<string>();
        foreach (var (id, path) in candidates)
        {
            var normalizedPath = Path.GetFullPath(path);
            var mf = await _mediaFileRepo.GetByPathAsync(normalizedPath);
            if (mf == null) continue;
            if (mf.AudioStreams == null && mf.SubtitleStreams == null) continue;

            if (newOptions.KeepOriginalLanguage
                && string.IsNullOrWhiteSpace(mf.OriginalLanguage)
                && _integrationService != null)
            {
                try
                {
                    var resolved = await _integrationService.LookupOriginalLanguageAsync(
                        mf.FilePath, newOptions.OriginalLanguageProvider, CancellationToken.None);
                    if (!string.IsNullOrEmpty(resolved))
                    {
                        mf.OriginalLanguage = resolved;
                        await _mediaFileRepo.UpsertAsync(mf);
                    }
                }
                catch { /* lookup failures fall back to the configured keep lists, matching ConvertVideoAsync */ }
            }

            if (WouldSkipUnderPolicy(mf, newOptions)) idsToRemove.Add(id);
        }
        if (idsToRemove.Count == 0) return 0;

        // Step 3: remove the matching items from the queue under the lock. Re-check status
        // because a concurrent picker may have dequeued an item between steps 1 and 3.
        var removed = new List<WorkItem>();
        lock (_queueLock)
        {
            for (int i = _workQueue.Count - 1; i >= 0; i--)
            {
                var item = _workQueue[i];
                if (!idsToRemove.Contains(item.Id))           continue;
                if (item.Status != WorkItemStatus.Pending)    continue;

                _workQueue.RemoveAt(i);
                removed.Add(item);
            }
        }
        // Step 4: drop from the work-item registry, notify the UI, and persist the
        // MediaFile transition to Skipped so the next scan respects the reverted setting.
        foreach (var item in removed)
        {
            UnregisterWorkItem(item.Id);
            item.Status = WorkItemStatus.Cancelled;
            try
            {
                await _hubContext.Clients.All.SendAsync("WorkItemRemoved", item.Id);
            }
            catch { /* SignalR failures are non-fatal — the next page refresh corrects state */ }
            try
            {
                await _mediaFileRepo.SetStatusAsync(Path.GetFullPath(item.Path), MediaFileStatus.Skipped);
            }
            catch { /* DB failures don't block queue cleanup; next scan corrects via WouldSkipUnderOptions */ }
        }

        // Step 5: the window only holds the top ~50 — the rest of the pending queue
        // lives in the DB. Walk it in pages and flip the now-obsolete rows too.
        // (The Reevaluate endpoint backfilled OriginalLanguage on queued rows before
        // calling us, so the predicate sees merged keep lists without live lookups.)
        int backlogFlipped = 0;
        try
        {
            backlogFlipped = await _mediaFileRepo.ReevaluateQueuedAsync(mf =>
                WouldSkipUnderPolicy(mf, newOptions));
        }
        catch (Exception ex)
        {
            Log.Warning($"Settings change: backlog re-evaluation failed: {ex.Message}");
        }

        if (removed.Count + backlogFlipped > 0)
        {
            MarkQueueWindowDirty();
            await NotifyQueueChangedAsync();
            Log.Information($"Settings change: dropped {removed.Count} hydrated + {backlogFlipped} backlog now-obsolete queue item(s).");
        }
        return removed.Count + backlogFlipped;
    }

    /// <summary>
    ///     Suspends or resumes the local processing loop. When suspended, pending items remain
    ///     in the queue for the cluster dispatch loop to assign to remote nodes instead.
    /// </summary>
    /// <param name="paused"> <see langword="true"/> to suspend local encoding; <see langword="false"/> to resume it. </param>
    public void SetLocalEncodingPaused(bool paused)
    {
        _localEncodingPaused = paused;
        Log.Information($"Cluster: Local encoding {(paused ? "paused" : "resumed")}");

        // When unpausing, kick off queue processing for any items already waiting
        if (!paused && _lastOptions != null)
        {
            _ = Task.Run(async () =>
            {
                try { await ProcessQueueAsync(_lastOptions); }
                catch (Exception ex) { Log.Warning($"Error in ProcessQueueAsync after unpause: {ex.Message}"); }
            });
        }
    }

    /// <summary>Returns the detected hardware acceleration type (e.g., <c>"nvidia"</c>, <c>"intel"</c>, <c>"none"</c>), or <c>null</c> if detection hasn't completed.</summary>
    public string? GetDetectedHardware() => _detectedHardware;

    /// <summary>
    ///     Returns every hardware encode device this worker can drive,
    ///     including a CPU fallback. Empty until <see cref="DetectHardwareAccelerationAsync"/>
    ///     has finished its initial probe.
    /// </summary>
    public List<HardwareDevice> GetDetectedDevices() =>
        _detectedDevices?.Select(d => d.Clone()).ToList() ?? new();

    /// <summary>
    ///     Returns the locally detected <see cref="HardwareDevice.DevicePath"/> for the
    ///     given device id, or <see langword="null"/> if the device has no node path
    ///     (NVIDIA, Windows QSV/AMF, Apple, CPU) or hasn't been detected yet. Dispatch
    ///     sites stamp the result onto <see cref="EncoderOptions.HardwareDevicePath"/>
    ///     so per-job ffmpeg invocations target the same render node detection picked.
    /// </summary>
    public string? GetDevicePathForDeviceId(string deviceId) => GetDetectedDevice(deviceId)?.DevicePath;

    /// <summary>
    ///     A copy of the detected device <paramref name="deviceId"/> names: that device, else —
    ///     for a bare vendor id such as <c>intel</c> — the first card of that vendor. Null when
    ///     detection hasn't finished or nothing matches.
    /// </summary>
    public HardwareDevice? GetDetectedDevice(string? deviceId)
    {
        var devices = _detectedDevices;
        if (devices == null || string.IsNullOrEmpty(deviceId)) return null;
        var match = devices.FirstOrDefault(d => string.Equals(d.DeviceId, deviceId, StringComparison.OrdinalIgnoreCase))
                 ?? devices.FirstOrDefault(d => HardwareCards.IsCardId(d.DeviceId)
                                                && string.Equals(HardwareCards.VendorOf(d), deviceId, StringComparison.OrdinalIgnoreCase));
        return match?.Clone();
    }

    /// <summary>
    ///     The card this job runs on when it still runs on that card's vendor
    ///     (<paramref name="hardwareAcceleration"/>, default the job's own); null after a
    ///     software fallback or when the job holds no card.
    /// </summary>
    private HardwareDevice? CardFor(EncoderOptions options, string? hardwareAcceleration = null)
    {
        if (string.IsNullOrEmpty(options.HardwareCardId)) return null;
        var card = GetDetectedDevice(options.HardwareCardId);
        var vendor = hardwareAcceleration ?? options.HardwareAcceleration;
        return card != null && string.Equals(HardwareCards.VendorOf(card), vendor, StringComparison.OrdinalIgnoreCase) ? card : null;
    }

    /// <summary> Init flags for this job's card (see the card-aware <see cref="GetInitFlags(string, HardwareDevice?, bool, bool, string?)"/>). </summary>
    private string CardInitFlags(string hardwareAcceleration, EncoderOptions options, bool hwDecode = true) =>
        GetInitFlags(hardwareAcceleration, CardFor(options, hardwareAcceleration),
                     RuntimeInformation.IsOSPlatform(OSPlatform.Windows), hwDecode, options.HardwareDevicePath);

    /// <summary> The encoder for this job's card: per-card Quick Sync/VAAPI on Linux. </summary>
    private string CardEncoder(EncoderOptions options) =>
        GetEncoder(options, RuntimeInformation.IsOSPlatform(OSPlatform.Windows),
                   CardFor(options) is { } card ? card.Api == "qsv" : LinuxIntelUsesQsv);

    /// <summary> Source codecs this job's card decodes (vainfo), else the first VAAPI card's. </summary>
    private HashSet<string>? CardDecodeCodecs(EncoderOptions options) =>
        CardFor(options)?.DecodeCodecs is { Count: > 0 } decode ? new HashSet<string>(decode) : _vaapiDecodeCodecs;

    /// <summary>
    ///     Child-process environment for a card: <c>LIBVA_DRIVER_NAME</c> = the driver its
    ///     VAAPI/Quick Sync probe passed with (removed when it passed with libva's own choice), so
    ///     concurrent Intel and AMD jobs each load their own driver and a host-wide value can't
    ///     break the other card. Null for every other card.
    /// </summary>
    internal static IReadOnlyDictionary<string, string?>? CardEnvironment(HardwareDevice? card) =>
        card is { Api: "vaapi" or "qsv", VaapiDriver: { } driver } ? HardwareCardScanner.DriverEnvironment(driver) : null;

    /// <summary>
    ///     Probes <paramref name="encoder"/> on this job's card: its init flags, its encoder options and its environment.
    ///     Rockchip MPP is probed without hardware decode — the probe's input is a lavfi frame.
    /// </summary>
    private Task<bool> TestEncoderOnCardAsync(string hardwareAcceleration, EncoderOptions options, string encoder)
    {
        var card = CardFor(options, hardwareAcceleration);
        bool hwDecode = !encoder.EndsWith("_rkmpp", StringComparison.OrdinalIgnoreCase);
        return TestEncoderAsync(CardInitFlags(hardwareAcceleration, options, hwDecode), encoder,
                                GetEncoderDeviceArgs(encoder, card), CardEnvironment(card));
    }

    /// <summary>
    ///     Rockchip MPP encodes 8-bit only: an HDR source with tone mapping off goes to the CPU's
    ///     encoder (libx265 keeps HDR10) instead of losing its HDR. The scheduler already keeps such
    ///     jobs off Rockchip cards; this covers a master that predates that rule. An exact encoder the
    ///     user pinned is left alone.
    /// </summary>
    private async Task<(string Encoder, string HardwareAcceleration)> KeepHdrOffEightBitEncoderAsync(
        WorkItem workItem, EncoderOptions options, string? exactEncoder, string encoder, string hardwareAcceleration)
    {
        if (!encoder.EndsWith("_rkmpp", StringComparison.OrdinalIgnoreCase) || !string.IsNullOrWhiteSpace(exactEncoder)
            || options.TonemapHdrToSdr || workItem.Probe == null || !FfprobeService.IsHdr(workItem.Probe))
            return (encoder, hardwareAcceleration);
        var software = GetSoftwareFallbackEncoder(options);
        await LogAsync(workItem.Id, $"HDR source with tone mapping off: {software} keeps its HDR10 ({encoder} encodes 8-bit only).");
        return (software, "none");
    }

    /// <summary>
    ///     Registers a per-job progress callback for forwarding progress to the master.
    ///     Pass <see langword="null"/> to clear the callback for that specific job.
    ///     Per-jobId so concurrent encodes don't clobber each other's reporters.
    /// </summary>
    /// <param name="jobId">The work item ID this callback applies to.</param>
    /// <param name="callback">Delegate receiving (workItemId, progressPercent), or null to remove.</param>
    public void SetProgressCallback(string jobId, Func<string, int, Task>? callback)
    {
        if (callback == null) _progressCallbacks.TryRemove(jobId, out _);
        else                  _progressCallbacks[jobId] = callback;
    }

    /// <summary>
    ///     Registers a per-job log callback for forwarding FFmpeg lines to the master.
    ///     Pass <see langword="null"/> to clear the callback for that specific job.
    ///     Per-jobId so concurrent encodes don't clobber each other's log streams.
    /// </summary>
    /// <param name="jobId">The work item ID this callback applies to.</param>
    /// <param name="callback">Delegate receiving (workItemId, logLine), or null to remove.</param>
    public void SetLogCallback(string jobId, Func<string, string, Task>? callback)
    {
        if (callback == null) _logCallbacks.TryRemove(jobId, out _);
        else                  _logCallbacks[jobId] = callback;
    }

    /// <summary>Sets the callback used by the cluster service to cancel a remote job on a specific node.</summary>
    /// <param name="canceller">Delegate receiving (jobId, nodeId).</param>
    public void SetRemoteJobCanceller(Func<string, string, Task>? canceller)
    {
        _remoteJobCanceller = canceller;
    }

    /// <summary>Sets the async callback the cluster service uses to check whether a file is already assigned to a remote node.</summary>
    /// <param name="checker">Async delegate receiving (filePath), returning <c>true</c> if currently remote.</param>
    public void SetRemoteJobChecker(Func<string, Task<bool>>? checker)
    {
        _isRemoteJobChecker = checker;
    }

    /// <summary>Sets a predicate that decides whether a work item should be skipped for local processing (left for remote dispatch).</summary>
    public void SetLocalSkipPredicate(Func<WorkItem, bool>? predicate)
    {
        _shouldSkipLocal = predicate;

        // Re-trigger the processing loop so previously-skipped items get re-evaluated
        if (_lastOptions != null && !_isPaused && !_localEncodingPaused)
        {
            _ = Task.Run(async () =>
            {
                try { await ProcessQueueAsync(_lastOptions); }
                catch { }
            });
        }
    }

    /// <summary>
    ///     Installs the gate that decides whether local encoding is currently
    ///     allowed by the master's schedule window. <see cref="ClusterService"/>
    ///     wires this; without it (standalone / tests) local encoding is
    ///     always allowed.
    /// </summary>
    public void SetLocalScheduleGate(Func<bool>? gate) => _localScheduleGate = gate;

    /// <summary>
    ///     Registers a callback to fire whenever a work item is added to the
    ///     queue. Used by <see cref="ClusterService"/> to wake its dispatcher
    ///     immediately on enqueue so it competes with the master-local
    ///     scheduler for new items instead of waiting up to 2 seconds for the
    ///     next timer tick.
    /// </summary>
    public void SetWorkItemQueuedCallback(Action? callback) => _onWorkItemQueued = callback;

    /// <summary>
    ///     Fires once after <see cref="DetectHardwareAccelerationAsync"/>
    ///     populates <see cref="_detectedDevices"/>. <see cref="ClusterService"/>
    ///     wires this to refresh the local node's <c>Capabilities.Devices</c>
    ///     snapshot in its <c>_nodes</c> registry — without that refresh, the
    ///     SlotLedger's capacity resolver only sees the pre-detection snapshot
    ///     (music device only) and refuses every TryReserve for the real GPU/CPU
    ///     devices, which silently prevents standalone-mode encoding from
    ///     starting on macOS and Windows. In master mode the heartbeat timer
    ///     hides the race by re-snapshotting every few seconds; standalone has
    ///     no such timer.
    /// </summary>
    private Action? _hardwareDetectedCallback;

    /// <summary>
    ///     Registers the one-shot post-detection callback. If detection has
    ///     already completed by the time the callback is registered (the cluster
    ///     service may bind after the async probe finishes on fast machines),
    ///     fire it immediately so we don't leak the missed-edge race.
    /// </summary>
    public void SetHardwareDetectedCallback(Action callback)
    {
        _hardwareDetectedCallback = callback;
        if (_detectedDevices != null)
        {
            try { callback(); }
            catch (Exception ex) { Log.Warning($"HardwareDetected callback error: {ex.Message}"); }
            MarkQueueWindowDirty();
            try { _onWorkItemQueued?.Invoke(); } catch { }
        }
    }

    /// <summary>
    ///     Restarts <see cref="ProcessQueueAsync"/> if it had previously
    ///     exited because the schedule gate was closed. Idempotent — bails
    ///     early when the queue is paused or already running.
    /// </summary>
    public void WakeFromSchedule()
    {
        if (_lastOptions == null || _isPaused || _localEncodingPaused) return;
        _ = Task.Run(async () =>
        {
            try { await ProcessQueueAsync(_lastOptions); }
            catch (Exception ex) { Log.Warning($"Error in ProcessQueueAsync after schedule resume: {ex.Message}"); }
        });
    }

    /// <summary>
    ///     Kills any active FFmpeg process, clears the pending queue, and resets all in-memory
    ///     state. Called when the master switches to node mode and must hand off processing.
    /// </summary>
    public async Task StopAndClearQueue()
    {
        Log.Information("Cluster: Stopping all processing and clearing queue...");

        // Snapshot every active local job, kill its ffmpeg, mark Stopped,
        // and unregister so a follow-up ProcessQueueAsync starts clean.
        var snapshot = _activeLocalJobs.Values.ToList();
        foreach (var active in snapshot)
        {
            try { active.Cts.Cancel(); } catch { }

            Process? proc;
            lock (_activeLock) { proc = active.Process; }
            if (proc != null)
            {
                try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
            }

            if (_lastOptions != null)
            {
                var outputPath = GetOutputPath(active.Item, _lastOptions);
                try { if (File.Exists(outputPath)) await _fileService.FileDeleteAsync(outputPath); } catch { }
            }

            active.Item.Status      = WorkItemStatus.Stopped;
            active.Item.CompletedAt = DateTime.UtcNow;
            await _hubContext.Clients.All.SendAsync("WorkItemUpdated", active.Item);
            try { await _mediaFileRepo.SetStatusAsync(Path.GetFullPath(active.Item.Path), MediaFileStatus.Unseen); } catch { }

            _activeLocalJobs.TryRemove(active.Item.Id, out _);
        }

        List<WorkItem> pendingItems;
        lock (_queueLock)
        {
            pendingItems = _workQueue.ToList();
            _workQueue.Clear();
        }

        // Reset hydrated pending items to Unseen so the node doesn't inherit master-mode queue state.
        foreach (var item in pendingItems)
        {
            item.Status = WorkItemStatus.Stopped;
            await _hubContext.Clients.All.SendAsync("WorkItemUpdated", item);
            try
            {
                await _mediaFileRepo.SetStatusAsync(Path.GetFullPath(item.Path), MediaFileStatus.Unseen);
            }
            catch { }
        }

        ClearWorkItems();

        // The window above is only the hydrated top of the queue — bulk-reset the
        // rest of the DB backlog or it re-hydrates straight back into the window.
        int resetRows = 0;
        try { resetRows = await _mediaFileRepo.ResetAllQueuedAsync(); }
        catch (Exception ex) { Log.Warning($"StopAndClearQueue: bulk queue reset failed: {ex.Message}"); }
        MarkQueueWindowDirty();
        await NotifyQueueChangedAsync();

        Log.Information($"Cluster: Queue cleared ({pendingItems.Count} hydrated + {resetRows} backlog rows stopped)");
    }

    /// <summary>
    ///     Starts (or wakes) the queue scheduler under the given options. The DB-first
    ///     replacement for the old per-row restore: startup just marks the window
    ///     dirty and calls this once — Queued rows hydrate on demand. Also wakes the
    ///     cluster dispatcher so workers can pull straight from the refilled window.
    /// </summary>
    public Task KickQueueAsync(EncoderOptions options)
    {
        _lastOptions ??= options;
        SetQueueOrderNewestFirst(options.QueueNewestFirst);
        try { _onWorkItemQueued?.Invoke(); } catch { }
        _ = Task.Run(async () =>
        {
            try { await ProcessQueueAsync(options); }
            catch (Exception ex) { Log.Warning($"Error in ProcessQueueAsync after kick: {ex.Message}"); }
        });
        return Task.CompletedTask;
    }

    /// <summary>
    ///     Clears all in-memory state: kills any active FFmpeg process, clears the queue
    ///     and work items dictionary. Used by ClearHistoryAsync for a full reset. Does not
    ///     touch the database — the caller is responsible for DB reset.
    /// </summary>
    public async Task ClearAllInMemoryState()
    {
        Log.Information("TranscodingService: Clearing all in-memory state...");

        // Snapshot then clear so reentrancy from ProcessWorkItemAsync's
        // finally block is harmless (TryRemove on an empty dict is a no-op).
        var snapshot = _activeLocalJobs.Values.ToList();
        _activeLocalJobs.Clear();

        foreach (var active in snapshot)
        {
            try { active.Cts.Cancel(); } catch { }
            Process? proc;
            lock (_activeLock) { proc = active.Process; }
            if (proc != null)
            {
                try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
            }

            active.Item.Status      = WorkItemStatus.Stopped;
            active.Item.CompletedAt = DateTime.UtcNow;
            await _hubContext.Clients.All.SendAsync("WorkItemUpdated", active.Item);
        }

        // Clear queue and work items
        lock (_queueLock)
        {
            _workQueue.Clear();
        }
        ClearWorkItems();

        Log.Information("TranscodingService: In-memory state cleared");
    }

    /******************************************************************
     *  Dispatch claims (cluster pre-dispatch evaluation)
     ******************************************************************/

    /// <summary>
    ///     Paths currently held by the cluster dispatcher between
    ///     <see cref="ClaimForRemoteDispatch"/> and either
    ///     <see cref="CommitDispatchClaim"/> or <see cref="ReleaseDispatchClaim"/>.
    ///     A claimed item stays <see cref="WorkItemStatus.Pending"/> and stays in
    ///     <see cref="_workQueue"/> — the claim only makes it invisible to other
    ///     pickers (local scheduler, second cluster claim, window eviction). This
    ///     replaces the old dequeue-and-mark-Processing scheme, whose bounce paths
    ///     flashed ghost "Now Processing" cards in the UI and whose removed-but-
    ///     Pending items could strand outside the queue window.
    ///     Keyed by <see cref="WorkItem.NormalizedPath"/> (WorkItem ids churn across
    ///     window rehydration and the remote-resume rekey). Value = claim time, for
    ///     the TTL purge below.
    /// </summary>
    private readonly ConcurrentDictionary<string, DateTime> _dispatchClaims = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    ///     Safety net for a claim whose holder died without releasing (the dispatch
    ///     loop releases in a finally, so this should never fire in practice). A
    ///     legitimate claim lives at most one dispatch-loop iteration (~15-30s worst
    ///     case with a slow arr lookup). Mirrors <see cref="OrphanReservationGrace"/>.
    /// </summary>
    private static readonly TimeSpan DispatchClaimTtl = TimeSpan.FromMinutes(2);

    /// <summary> Whether the cluster dispatcher currently holds a claim on this path. </summary>
    internal bool IsPathClaimedForDispatch(string normalizedPath)
        => _dispatchClaims.ContainsKey(normalizedPath);

    /// <summary>
    ///     Claims the next pending work item for cluster dispatch evaluation. The
    ///     item is NOT dequeued and NOT status-flipped — it stays Pending and in the
    ///     queue window, merely excluded from other pickers, so a bounced evaluation
    ///     (no slot, blocking reason, pre-dispatch skip gate throw) is invisible to
    ///     the UI and needs no requeue. The caller MUST pair every claim with
    ///     <see cref="CommitDispatchClaim"/> (dispatch goes ahead) or
    ///     <see cref="ReleaseDispatchClaim"/> (bounce), typically via try/finally.
    /// </summary>
    /// <returns> The next claimable pending <see cref="WorkItem"/>, or <see langword="null"/>. </returns>
    public WorkItem? ClaimForRemoteDispatch(Func<WorkItem, bool>? filter = null)
    {
        // Winding down for an update: nothing is handed to a worker (the queue keeps every item for after the restart).
        if (_updateHold?.IsActive == true) return null;

        // Purge claims whose holder died without releasing.
        var cutoff = DateTime.UtcNow - DispatchClaimTtl;
        foreach (var stale in _dispatchClaims.Where(kv => kv.Value < cutoff).Select(kv => kv.Key).ToList())
        {
            if (_dispatchClaims.TryRemove(stale, out _))
                Log.Warning($"DispatchClaim: purged stale claim on {stale} (holder never released)");
        }

        lock (_queueLock)
        {
            var item = _workQueue.FirstOrDefault(w =>
                w.Status == WorkItemStatus.Pending
                && !_dispatchClaims.ContainsKey(w.NormalizedPath)
                && (filter == null || filter(w)));
            if (item != null)
                _dispatchClaims[item.NormalizedPath] = DateTime.UtcNow;
            return item;
        }
    }

    /// <summary>
    ///     Releases a claim after a bounced dispatch evaluation. The item was never
    ///     dequeued or status-flipped, so there is nothing else to undo. Safe to call
    ///     for an item that went terminal mid-evaluation (drop/skip/cancel paths).
    /// </summary>
    public void ReleaseDispatchClaim(WorkItem item)
        => _dispatchClaims.TryRemove(item.NormalizedPath, out _);

    /// <summary>
    ///     Commits a claim at the moment dispatch actually goes ahead (the ledger
    ///     slot is reserved): removes the item — and any duplicate Pending entry for
    ///     the same path that slipped in via window rehydration — from the queue, and
    ///     drops the claim. The caller flips the status (Uploading) right after, so
    ///     there is no window in which the item is neither queued nor active.
    /// </summary>
    public void CommitDispatchClaim(WorkItem item)
    {
        lock (_queueLock)
        {
            foreach (var dup in _workQueue
                         .Where(w => w.NormalizedPath.Equals(item.NormalizedPath, StringComparison.OrdinalIgnoreCase))
                         .ToList())
            {
                _workQueue.Remove(dup);
                if (!ReferenceEquals(dup, item)) UnregisterWorkItem(dup.Id);
            }
            // Item left the window — flag it so the next sync refills from the DB.
            Interlocked.Exchange(ref _queueWindowDirty, 1);
        }
        _dispatchClaims.TryRemove(item.NormalizedPath, out _);
    }

    /// <summary>
    ///     Returns a work item to the pending queue after a remote node failure,
    ///     clearing node assignment metadata so it can be dispatched again.
    /// </summary>
    /// <param name="item"> The work item to requeue. </param>
    public void RequeueWorkItem(WorkItem item, bool silent = false)
    {
        // Copy is a property of one encode. Only retries of that same download may reuse it.
        item.OutputUsedVideoCopy = null;
        item.Status = WorkItemStatus.Pending;
        item.AssignedNodeId = null;
        item.AssignedNodeName = null;
        item.RemoteJobPhase = null;
        item.TransferProgress = 0;

        // Re-register unconditionally: the terminal-item memory sweep may have
        // evicted this item from _workItems while a cluster failure path was
        // deciding to revive it. A queue entry without a dictionary entry is
        // invisible to cancel/logs/duplicate-detection — heal it here rather
        // than trying to make sweep-vs-requeue atomic.
        RegisterWorkItem(item);

        lock (_queueLock)
        {
            _workQueue.Add(item);
            _workQueue.Sort((a, b) => CompareQueueOrder(a, b, _queueNewestFirst));
        }

        if (!silent)
        {
            _ = _hubContext.Clients.All.SendAsync("WorkItemUpdated", item);
            Log.Information($"Cluster: Re-queued {item.FileName} for processing");
        }
    }

    /// <summary>
    ///     Finalizes a job completed on a remote cluster node by calculating space savings,
    ///     performing file placement, and updating the work item status to Completed.
    /// </summary>
    /// <param name="workItem"> The work item that was encoded remotely. </param>
    /// <param name="outputPath"> Local path to the encoded output file transferred from the node. </param>
    /// <param name="options"> The encoder options that were used for the job. </param>
    public async Task HandleRemoteCompletion(WorkItem workItem, string outputPath, EncoderOptions options, bool videoCopy = false)
    {
        var outputSize = new FileInfo(outputPath).Length;
        float savings = (workItem.Size - outputSize) / 1048576f;
        float percent = 1 - ((float)outputSize / workItem.Size);
        workItem.OutputSize = outputSize;

        Log.Information($"Cluster: Remote encode of {workItem.FileName}: {FormatSize(workItem.Size)} → {FormatSize(outputSize)} (saved {FormatSize((long)(savings * 1048576))}, {percent:P0})");

        // Shared keep/delete decision with the local path. videoCopy is the worker's actual
        // ffmpeg-copy outcome propagated through JobCompletion; passing it (rather than letting
        // the helper recompute IsMuxPass) catches the HEVC-at-target-bitrate copy case that
        // CalculateBitrates enables independently of EncodingMode.
        var (keep, reason) = ShouldKeepEncodedOutput(options, workItem, workItem.Size, outputSize, videoCopy);

        if (keep)
        {
            await HandleOutputPlacement(outputPath, workItem, options);
            workItem.Status = WorkItemStatus.Completed;
            workItem.CompletedAt = DateTime.UtcNow;
            workItem.Progress = 100;
            workItem.ErrorMessage = null;
            workItem.RemoteJobPhase = null;
            await _mediaFileRepo.SetStatusAndLastEncodedAtAsync(Path.GetFullPath(workItem.Path), MediaFileStatus.Completed, DateTime.UtcNow);
            _log?.LogInformation(
                "RemoteEncodeKept jobId={JobId} fileName={FileName} sourceSize={SourceSize} outputSize={OutputSize} reason={Reason} videoCopy={VideoCopy}",
                workItem.Id, workItem.FileName, workItem.Size, outputSize, reason, videoCopy);
            if (reason != "savings")
                Log.Information($"Cluster: Kept {workItem.FileName} despite no savings — {reason}");
        }
        else
        {
            Log.Information($"Cluster: No savings for {workItem.FileName}, deleting output");
            // Master-side no-savings decision (worker reported the output, master recomputed
            // and chose to drop). Logged structurally so the ops log captures the empirical
            // outcome that drives the NoSavings status — the same row Re-evaluate now respects
            // unless the user opts into "Retry no-savings encodes."
            _log?.LogInformation(
                "RemoteEncodeNoSavings source={Source} jobId={JobId} fileName={FileName} sourceSize={SourceSize} outputSize={OutputSize} videoCopy={VideoCopy}",
                "master", workItem.Id, workItem.FileName, workItem.Size, outputSize, videoCopy);
            try { await _fileService.FileDeleteAsync(outputPath); } catch { }
            // WorkItem.Status = NoSavings keeps the queue tile honest (was Completed before,
            // which lied to the user when the DB row said Skipped). MediaFile.NoSavings is the
            // sticky empirical outcome that re-evaluate skips by default.
            workItem.Status = WorkItemStatus.NoSavings;
            workItem.CompletedAt = DateTime.UtcNow;
            workItem.OutputSize = outputSize;
            workItem.Progress = 100;
            workItem.ErrorMessage = null;
            workItem.RemoteJobPhase = null;
            await _mediaFileRepo.SetStatusAndLastEncodedAtAsync(Path.GetFullPath(workItem.Path), MediaFileStatus.NoSavings, DateTime.UtcNow);
        }

        await _hubContext.Clients.All.SendAsync("WorkItemUpdated", workItem);

        if (ShouldDispatchExternal)
        {
            if (_notificationService != null)
                // workItem.Path may have been deleted by HandleOutputPlacement when
                // DeleteOriginalFile=true and the source/output extensions differ
                // (e.g. .mp4 → .mkv) — reading FileInfo.Length here would throw
                // FileNotFoundException and surface as "Finalize failed: Could not find file …".
                _ = _notificationService.NotifyEncodeCompletedAsync(Path.GetFileName(workItem.Path), workItem.OutputSize);
            if (_integrationService != null && keep)
            {
                _ = _integrationService.TriggerRescansAsync(workItem.Path, workItem.Kind);
                if (ReplacesOriginal(workItem, options))
                    _integrationService.QueueArrRescan(workItem.Path, workItem.Kind);
            }
        }
    }

    /// <summary>
    ///     Whether placing a kept output replaces its source, per the settings for the item's
    ///     kind — music has its own delete-original toggle, separate from video's.
    /// </summary>
    private static bool ReplacesOriginal(WorkItem workItem, EncoderOptions options) =>
        workItem.Kind == MediaKind.Music ? options.Music.DeleteOriginalFile : options.DeleteOriginalFile;

    /// <summary>
    ///     Sonarr or Radarr renamed a file this server replaced (<see cref="IntegrationService.FileRenamed"/>): its record
    ///     moves to the new path with the renamed file's size and modification time, so a scan finds it completed and
    ///     unchanged and skips it without probing. Without that, the checks that go by path would take it for a new file,
    ///     and an output above the skip threshold would be encoded again.
    /// </summary>
    /// <param name="originalPath"> The replaced original's path, as the encode knew it. </param>
    /// <param name="placedPath">   The replacement's path before the rename. </param>
    /// <param name="renamedPath">  Where the Arr renamed the replacement to, as this server sees it. </param>
    private async Task MoveRenamedFileRecordAsync(string originalPath, string placedPath, string renamedPath)
    {
        try
        {
            var renamed = Path.GetFullPath(renamedPath);
            var file    = new FileInfo(renamed);
            if (!file.Exists)
            {
                Log.Warning($"Renamed file not found at '{renamed}'; its record stays at '{placedPath}'");
                return;
            }
            RaiseFileEvent(e => e.ReplacementRenamed(originalPath, placedPath, renamed));
            // The record is at the placed path since the replacement; at the original's when that could not be recorded.
            var mtime = file.LastWriteTimeUtc.Ticks;
            if (!await _mediaFileRepo.MovePathAsync(Path.GetFullPath(placedPath), renamed, file.Length, mtime)
                && !await _mediaFileRepo.MovePathAsync(Path.GetFullPath(originalPath), renamed, file.Length, mtime))
                Log.Information($"No record of '{originalPath}' was moved to the renamed '{renamed}'");
        }
        catch (Exception ex)
        {
            Log.Warning($"Could not move the record of '{originalPath}' to its renamed file: {ex.Message}");
        }
    }

    /// <summary>
    ///     Marks a work item as failed and records the error in the database.
    ///     Used by the cluster service to propagate remote node failures back to the master.
    /// </summary>
    /// <param name="workItemId"> The ID of the work item that failed. </param>
    /// <param name="errorMessage"> The error message to record. </param>
    public async Task MarkWorkItemFailed(string workItemId, string errorMessage)
    {
        if (_workItems.TryGetValue(workItemId, out var workItem))
        {
            workItem.Status = WorkItemStatus.Failed;
            workItem.ErrorMessage = errorMessage;
            workItem.CompletedAt = DateTime.UtcNow;
            await _mediaFileRepo.IncrementFailureCountAsync(Path.GetFullPath(workItem.Path), errorMessage);
            await _hubContext.Clients.All.SendAsync("WorkItemUpdated", workItem);

            if (_notificationService != null && ShouldDispatchExternal)
                _ = _notificationService.NotifyEncodeFailedAsync(Path.GetFileName(workItem.Path), errorMessage);
        }
    }

    /// <summary>
    ///     Probes a file on disk and constructs a <see cref="WorkItem"/> with a predetermined ID.
    ///     Used during crash recovery so that a restarted master can hand the original job ID
    ///     back to the cluster node that was already encoding it.
    /// </summary>
    /// <param name="id"> The job ID to assign to the reconstructed work item. </param>
    /// <param name="filePath"> Absolute path to the source video file. </param>
    /// <returns> The reconstructed <see cref="WorkItem"/>, or <see langword="null"/> if the file does not exist or probing fails. </returns>
    public async Task<WorkItem?> CreateWorkItemWithIdAsync(string id, string filePath)
    {
        try
        {
            if (!File.Exists(filePath)) return null;

            var fileInfo = new FileInfo(filePath);
            var probe = await _ffprobeService.ProbeAsync(filePath);
            var length = _ffprobeService.GetVideoDuration(probe);

            var isHevc = false;
            long bitrate = 0;
            foreach (var stream in probe.Streams)
            {
                if (stream.CodecType == "video")
                {
                    isHevc = stream.CodecName == "hevc";
                    break;
                }
            }

            if (length > 0)
                bitrate = (long)(fileInfo.Length * 8 / length / 1000);

            var workItem = new WorkItem
            {
                Id = id,
                FileName = Path.GetFileName(filePath),
                Path = filePath,
                Size = fileInfo.Length,
                Bitrate = bitrate,
                Length = length,
                IsHevc = isHevc,
                Is4K = probe.Streams.Any(s => s.CodecType == "video" && s.Width > 1920),
                Kind = _fileService.GetMediaKind(filePath) ?? MediaKind.Video,
                Probe = probe,
                Status = WorkItemStatus.Processing,
                StartedAt = DateTime.UtcNow
            };

            RegisterWorkItem(workItem);
            return workItem;
        }
        catch (Exception ex)
        {
            Log.Warning($"Cluster: Failed to reconstruct work item {id}: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    ///     Registers the worker's video job for logging and progress until cleanup.
    ///     <see cref="ClusterNodeJobService"/> checks the expected tagged filename after
    ///     encoding and publishes the result. The master controls library placement.
    /// </summary>
    /// <param name="workItem">The work item to encode.</param>
    /// <param name="options">Encoding options from the master's job assignment.</param>
    /// <param name="cancellationToken">Token to abort encoding if the job is cancelled.</param>
    public async Task ConvertVideoForRemoteAsync(WorkItem workItem, EncoderOptions options, CancellationToken cancellationToken = default)
    {
        RegisterWorkItem(workItem);

        await ConvertVideoAsync(workItem, options, skipPlacement: true, cancellationToken: cancellationToken);
    }

    /// <summary>
    ///     Stages the tagged music file in the worker's job directory for publication
    ///     by <see cref="ClusterNodeJobService"/>. Only the master may replace the source.
    /// </summary>
    /// <param name="workItem">The music work item to encode.</param>
    /// <param name="options">Encoding options from the master's job assignment. Mutated: Music.OutputDirectory and Music.DeleteOriginalFile are overridden.</param>
    /// <param name="cancellationToken">Token to abort encoding if the job is cancelled.</param>
    public async Task ConvertMusicForRemoteAsync(WorkItem workItem, EncoderOptions options, CancellationToken cancellationToken = default)
    {
        RegisterWorkItem(workItem);

        if (!string.IsNullOrEmpty(options.EncodeDirectory))
            options.Music.OutputDirectory = options.EncodeDirectory;
        options.Music.DeleteOriginalFile = false;

        await ConvertMusicAsync(workItem, options, cancellationToken, skipPlacement: true);
    }

    /// <summary>
    ///     Moves the encoded output to its final destination, optionally deletes the original,
    ///     and renames the file from the <c>[snacks]</c> staging name to the clean final name.
    ///     No-op if the output file produced no size savings (already handled by the caller).
    /// </summary>
    private async Task HandleOutputPlacement(string outputPath, WorkItem workItem, EncoderOptions options)
    {
        // The tagged output may move through a second library folder before placement.
        var destination = workItem.Kind == MediaKind.Music ? options.Music.OutputDirectory : options.OutputDirectory;
        var taggedPath = Path.Combine(string.IsNullOrEmpty(destination) ? _fileService.GetDirectory(workItem.Path) : destination, Path.GetFileName(outputPath));
        using var placing = BeginFileWrite(outputPath, taggedPath);

        // Every placement (local, cluster, music) meets here, before the original is touched.
        await EnsureOutputIsSaneAsync(outputPath, workItem, options);

        // Music has its own output-directory and delete-original settings; the video ones
        // below must never decide where an audio file lands or whether its source survives.
        if (workItem.Kind == MediaKind.Music)
        {
            await HandleMusicOutputPlacement(outputPath, workItem, options.Music);
            return;
        }

        // Route FileService retry messages into the work-item log so a multi-minute
        // backoff against an external lock (AV, indexer) is visible to the user instead
        // of looking like a silent hang followed by a generic failure.
        Func<string, Task> log = msg => LogAsync(workItem.Id, msg);

        try
        {
            if (!string.IsNullOrEmpty(options.OutputDirectory))
            {
                // Output already in the right directory (GetOutputPath used OutputDirectory)
                // If EncodeDirectory was used, move from there to OutputDirectory
                if (!string.IsNullOrEmpty(options.EncodeDirectory))
                {
                    string finalSnacksPath = Path.Combine(options.OutputDirectory, Path.GetFileName(outputPath));
                    await LogAsync(workItem.Id, $"Moving to output directory: {outputPath} -> {finalSnacksPath}");
                    await _fileService.FileMoveAsync(outputPath, finalSnacksPath, log);
                    await MoveSidecarsAlongsideAsync(outputPath, finalSnacksPath, workItem, options.SkipExistingSidecars);
                    outputPath = finalSnacksPath;
                }

                if (options.DeleteOriginalFile)
                {
                    // Replace original: move the encode into place first, delete after
                    await LogAsync(workItem.Id, "Replacing original file");
                    string originalDir = _fileService.GetDirectory(workItem.Path);
                    string cleanName = Path.GetFileNameWithoutExtension(outputPath).Replace(" [snacks]", "") + Path.GetExtension(outputPath);
                    string finalPath = Path.Combine(originalDir, cleanName);
                    await ReplaceOriginalAsync(outputPath, finalPath, workItem, log, options.SkipExistingSidecars);
                }
                else
                {
                    await LogAsync(workItem.Id,
                        $"Original kept at: {workItem.Path}");
                    await LogAsync(workItem.Id,
                        $"Transcoded file at: {outputPath}");
                    string producedPath = outputPath;
                    RaiseFileEvent(e => e.OutputProduced(workItem.Path, producedPath));
                    NotifyFilePlaced(workItem, producedPath, FileReplacedNotice.Written);
                }
            }
            else
            {
                // No OutputDirectory configured — final destination is the original's directory.
                // The staged file may be alongside the original, or in EncodeDirectory if scratch
                // was used; either way, route the move target through workItem.Path's directory so
                // we don't strand the encode on the scratch volume.
                string originalDir = _fileService.GetDirectory(workItem.Path);

                if (options.DeleteOriginalFile)
                {
                    // Replace original: move the encode into place first, delete after
                    await LogAsync(workItem.Id, "Replacing original with transcoded version");
                    string cleanName = Path.GetFileNameWithoutExtension(outputPath).Replace(" [snacks]", "") + Path.GetExtension(outputPath);
                    string finalPath = Path.Combine(originalDir, cleanName);
                    await ReplaceOriginalAsync(outputPath, finalPath, workItem, log, options.SkipExistingSidecars);
                }
                else
                {
                    // Keep both — original untouched, transcoded file keeps [snacks] tag.
                    // If staged in EncodeDirectory, move it next to the original so the user
                    // isn't surprised to find their encode on the scratch drive.
                    if (!string.IsNullOrEmpty(options.EncodeDirectory))
                    {
                        string finalPath = Path.Combine(originalDir, Path.GetFileName(outputPath));
                        await LogAsync(workItem.Id, $"Moving encoded output: {outputPath} -> {finalPath}");
                        await _fileService.FileMoveAsync(outputPath, finalPath, log);
                        await MoveSidecarsAlongsideAsync(outputPath, finalPath, workItem, options.SkipExistingSidecars);
                        outputPath = finalPath;
                    }

                    await LogAsync(workItem.Id,
                        $"Original kept at: {workItem.Path}");
                    await LogAsync(workItem.Id,
                        $"Transcoded file at: {outputPath}");
                    string producedPath = outputPath;
                    RaiseFileEvent(e => e.OutputProduced(workItem.Path, producedPath));
                    NotifyFilePlaced(workItem, producedPath, FileReplacedNotice.Written);
                }
            }
        }
        catch (Exception ex)
        {
            // Include the exception type and inner exception (if any) so future failure reports
            // distinguish e.g. IOException sharing-violation from access-denied or disk-full,
            // and the preceding "Deleting original: ..." / "Moving encoded output: ..." log line
            // identifies which file operation was in flight.
            string suffix = ex.InnerException != null ? $" -> {ex.InnerException.Message}" : "";
            await LogAsync(workItem.Id, $"Error handling output placement [{ex.GetType().Name}]: {ex.Message}{suffix}");
            throw;
        }
    }

    /// <summary> An output the sanity guard refused; the job fails with this message and the original is untouched. </summary>
    internal sealed class OutputRejectedException(string message) : Exception(message);

    /// <summary>
    ///     The output sanity guard (<see cref="EncoderOptions.CheckOutputDuration"/>,
    ///     <see cref="EncoderOptions.CheckOutputSize"/>), run on the master before an output replaces
    ///     or joins its source. On failure the output and its sidecars are deleted, the original is
    ///     left as it is, and <see cref="OutputRejectedException"/> fails the job with the reason.
    /// </summary>
    private async Task EnsureOutputIsSaneAsync(string outputPath, WorkItem workItem, EncoderOptions options)
    {
        if (!options.CheckOutputDuration && !options.CheckOutputSize) return;

        long outputBytes = new FileInfo(outputPath).Length;
        double? sourceSeconds = null, outputSeconds = null;
        bool blackTail = false;
        if (options.CheckOutputDuration)
        {
            ProbeResult outputProbe;
            try { outputProbe = await _ffprobeService.ProbeAsync(outputPath); }
            catch (Exception ex) when (ex is not OperationCanceledException) { outputProbe = new ProbeResult(); }
            if (workItem.Kind == MediaKind.Music)
            {
                sourceSeconds = workItem.Length > 0 ? workItem.Length : null;
                outputSeconds = FormatSeconds(outputProbe);
            }
            else
            {
                // A job recovered after a restart may have no probe; the start time it supplies matters
                // for sources whose timestamps do not start at 0 (MPEG-TS).
                var sourceProbe = workItem.Probe;
                if (sourceProbe == null)
                {
                    try { sourceProbe = await _ffprobeService.ProbeAsync(workItem.Path); }
                    catch (Exception ex) when (ex is not OperationCanceledException) { sourceProbe = null; }
                }
                sourceSeconds = await VideoPlayLengthAsync(_ffprobeService, workItem.Path, sourceProbe);
                outputSeconds = await VideoPlayLengthAsync(_ffprobeService, outputPath, outputProbe);
            }

            // Same allowance as the encode-time truncation check: a shorter output whose missing
            // stretch is black/blank in the source captured all the real content.
            if (workItem.Kind != MediaKind.Music
                && sourceSeconds is { } src && outputSeconds is { } outLen && outLen < src
                && OutputDurationProblem(src, outLen) != null)
                blackTail = await _ffprobeService.IsTailMostlyBlackAsync(workItem.Path, outLen, src);
        }

        var problem = OutputSanityProblem(options, sourceSeconds, outputSeconds, workItem.Size, outputBytes, blackTail);
        if (problem == null)
        {
            if (options.CheckOutputDuration && sourceSeconds is not > 0)
                await LogAsync(workItem.Id, "Output check: the source's duration could not be read, so the output's duration was not compared.");
            if (blackTail)
                await LogAsync(workItem.Id, "Output check: shorter than the source, but the missing tail is black/blank — accepted.");
            return;
        }

        await LogAsync(workItem.Id, $"Output rejected: {problem}. The original is kept and the output is deleted.");
        try { await _fileService.FileDeleteAsync(outputPath); }
        catch (Exception ex) { await LogAsync(workItem.Id, $"Could not delete the rejected output: {ex.Message}"); }
        DeleteSidecarsOf(outputPath);
        throw new OutputRejectedException($"Output rejected: {problem}");
    }

    /// <summary>
    ///     Why an output fails the sanity guard, or <see langword="null"/> when it passes. Duration
    ///     (when <see cref="EncoderOptions.CheckOutputDuration"/>): within 0.5% of the source, at least
    ///     ±2 s; an unknown source duration is not checked, an unreadable output duration fails, and a
    ///     shorter output with a black source tail passes. Size (when <see cref="EncoderOptions.CheckOutputSize"/>):
    ///     between <see cref="EncoderOptions.MinOutputSizePercent"/> and <see cref="EncoderOptions.MaxOutputSizePercent"/>
    ///     of the source.
    /// </summary>
    internal static string? OutputSanityProblem(
        EncoderOptions options, double? sourceSeconds, double? outputSeconds, long sourceBytes, long outputBytes, bool blackTail = false)
    {
        if (options.CheckOutputDuration && sourceSeconds is > 0)
        {
            if (outputSeconds is not > 0)
                return "the output's duration could not be read";
            var durationProblem = OutputDurationProblem(sourceSeconds.Value, outputSeconds.Value);
            if (durationProblem != null && !(blackTail && outputSeconds < sourceSeconds))
                return durationProblem;
        }

        if (options.CheckOutputSize && sourceBytes > 0)
        {
            double percent = outputBytes * 100.0 / sourceBytes;
            if (options.MinOutputSizePercent > 0 && percent < options.MinOutputSizePercent)
                return $"the output is {percent.ToString("0.#", CultureInfo.InvariantCulture)}% of the source's size, below the {options.MinOutputSizePercent}% minimum";
            if (options.MaxOutputSizePercent > 0 && percent > options.MaxOutputSizePercent)
                return $"the output is {percent.ToString("0.#", CultureInfo.InvariantCulture)}% of the source's size, above the {options.MaxOutputSizePercent}% maximum";
        }
        return null;
    }

    /// <summary> The duration rule alone: a difference above max(2 s, 0.5% of the source) is a problem. </summary>
    internal static string? OutputDurationProblem(double sourceSeconds, double outputSeconds)
    {
        double tolerance = Math.Max(2.0, sourceSeconds * 0.005);
        double difference = outputSeconds - sourceSeconds;
        if (Math.Abs(difference) <= tolerance) return null;
        return string.Create(CultureInfo.InvariantCulture,
            $"its duration is {outputSeconds:0.##} s against the source's {sourceSeconds:0.##} s ({(difference < 0 ? "" : "+")}{difference:0.##} s; allowed ±{tolerance:0.##} s)");
    }

    /// <summary>
    ///     How long the first video stream plays: the end of its last packets minus its start time,
    ///     so a source that starts at a non-zero timestamp (MPEG-TS) compares with an output that starts at 0.
    /// </summary>
    internal static async Task<double?> VideoPlayLengthAsync(FfprobeService ffprobe, string path, ProbeResult? probe)
    {
        double end = await ffprobe.GetAccurateVideoDurationAsync(path, probe);
        if (end <= 0) return null;
        var start = probe?.Streams?.FirstOrDefault(s => s.CodecType == "video")?.StartTime;
        double startSeconds = double.TryParse(start, NumberStyles.Float, CultureInfo.InvariantCulture, out var s0) && s0 > 0 ? s0 : 0;
        return end - startSeconds > 0 ? end - startSeconds : end;
    }

    /// <summary> The container duration in seconds, or <see langword="null"/> when it is missing. </summary>
    private static double? FormatSeconds(ProbeResult probe) =>
        double.TryParse(probe.Format?.Duration, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds) && seconds > 0
            ? seconds
            : null;

    /// <summary> Deletes the sidecar subtitles written beside <paramref name="mainPath"/> (<c>{base}.*.srt|ass|vtt</c>). </summary>
    private static void DeleteSidecarsOf(string mainPath)
    {
        try
        {
            var dir = Path.GetDirectoryName(mainPath);
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return;
            var baseName = Path.GetFileNameWithoutExtension(mainPath);
            foreach (var file in Directory.EnumerateFiles(dir, baseName + ".*"))
                if (Path.GetExtension(file).ToLowerInvariant() is ".srt" or ".ass" or ".vtt")
                    File.Delete(file);
        }
        catch
        {
            // Best effort: an orphaned sidecar is harmless next to a failed job.
        }
    }

    /// <summary>
    ///     Music counterpart to <see cref="HandleOutputPlacement"/>, driven by
    ///     <see cref="MusicEncoderOptions"/> rather than the video settings, with the same
    ///     semantics. With <see cref="MusicEncoderOptions.DeleteOriginalFile"/> on, the output
    ///     drops its <c>[snacks]</c> tag and replaces the source in the source's directory via
    ///     <see cref="ReplaceOriginalAsync"/> (the clean name may be the source's own path, e.g.
    ///     mp3 → mp3); <see cref="MusicEncoderOptions.OutputDirectory"/> is only where it was
    ///     staged. Otherwise it keeps the tag in the music output directory, or beside the
    ///     untouched source when none is set. Either way an output staged elsewhere — a cluster
    ///     download lands in the master's encode or video output directory — is moved into place.
    /// </summary>
    private async Task HandleMusicOutputPlacement(string outputPath, WorkItem workItem, MusicEncoderOptions music)
    {
        Func<string, Task> log = msg => LogAsync(workItem.Id, msg);

        try
        {
            string originalDir = _fileService.GetDirectory(workItem.Path);

            if (music.DeleteOriginalFile)
            {
                // Replace in place, as video does: the track stays where the library (and
                // Lidarr/Plex/Jellyfin) expects it, under the original's name.
                await LogAsync(workItem.Id, "Replacing original with transcoded version");
                string finalPath = Path.Combine(originalDir, Path.GetFileName(GetCleanOutputName(outputPath)));
                await ReplaceOriginalAsync(outputPath, finalPath, workItem, log);
                return;
            }

            // Keep both — original untouched, transcoded file keeps [snacks] tag.
            string finalDir = !string.IsNullOrEmpty(music.OutputDirectory) ? music.OutputDirectory : originalDir;
            string keptPath = Path.Combine(finalDir, Path.GetFileName(outputPath));
            if (!string.Equals(Path.GetFullPath(outputPath), Path.GetFullPath(keptPath), StringComparison.OrdinalIgnoreCase))
            {
                await LogAsync(workItem.Id, $"Moving encoded output: {outputPath} -> {keptPath}");
                await _fileService.FileMoveAsync(outputPath, keptPath, log);
            }
            await LogAsync(workItem.Id, $"Original kept at: {workItem.Path}");
            await LogAsync(workItem.Id, $"Transcoded file at: {keptPath}");
            RaiseFileEvent(e => e.OutputProduced(workItem.Path, keptPath));
            NotifyFilePlaced(workItem, keptPath, FileReplacedNotice.Written);
        }
        catch (Exception ex)
        {
            string suffix = ex.InnerException != null ? $" -> {ex.InnerException.Message}" : "";
            await LogAsync(workItem.Id, $"Error handling output placement [{ex.GetType().Name}]: {ex.Message}{suffix}");
            throw;
        }
    }

    /// <summary>
    ///     Replaces the original file with the staged encode, ordered so the original
    ///     survives any failure: rename the original to a .bak name in the same
    ///     directory (cheap), move the encode into place, then delete the .bak.
    ///     The old delete-then-move order had a data-loss window — a failed move
    ///     (disk full, cross-volume copy, AV lock) after the delete left no original
    ///     and no correctly-placed encode.
    /// </summary>
    private async Task ReplaceOriginalAsync(string outputPath, string finalPath, WorkItem workItem, Func<string, Task> log,
                                            bool keepExistingSidecars = false)
    {
        string backupPath = workItem.Path + ".snacks.bak";
        // A stale .bak from a previous crashed run would block the park rename.
        if (File.Exists(backupPath))
            await _fileService.FileDeleteAsync(backupPath, log);

        // A playback reading the original defers the swap (bounded); a path nobody plays never waits.
        if (_playbackLeases.IsLeased(workItem.Path))
            await WaitForPlaybackReleaseAsync(workItem.Path, workItem.Id);

        using var replacing = BeginFileWrite(workItem.Path, finalPath);
        await LogAsync(workItem.Id, $"Parking original: {workItem.Path} -> {backupPath}");
        await _fileService.FileMoveAsync(workItem.Path, backupPath, log);
        try
        {
            await LogAsync(workItem.Id, $"Moving encoded output: {outputPath} -> {finalPath}");
            await _fileService.FileMoveAsync(outputPath, finalPath, log);
        }
        catch
        {
            await LogAsync(workItem.Id, $"Move failed — restoring original from {backupPath}");
            try { await _fileService.FileMoveAsync(backupPath, workItem.Path, log); }
            catch (Exception restoreEx) { await LogAsync(workItem.Id, $"Restore failed: {restoreEx.Message}"); }
            throw;
        }
        await RecordReplacementAsync(workItem, finalPath);
        // The encode is in place from here on: even if the cleanup below throws (and the job is
        // reported as failed), the file on disk was replaced, so the event is still raised.
        ReplacementVersions versions = default;
        try
        {
            // The parked file is the exact input that left the library, even in a same-path swap.
            if (replacing != null)
                versions = new ReplacementVersions(FileService.TryStat(backupPath), FileService.TryStat(finalPath));
            await LogAsync(workItem.Id, $"Deleting original: {backupPath}");
            await _fileService.FileDeleteAsync(backupPath, log);
            await MoveSidecarsAlongsideAsync(outputPath, finalPath, workItem, keepExistingSidecars);
            await LogAsync(workItem.Id, $"Final output: {finalPath}");
        }
        finally
        {
            // Raised once, last: after the swap, the .bak delete and the sidecar move. Covers local
            // and remote completions (every replace goes through here). A playback-lease defer
            // belongs before the "Parking original" move above, not here.
            RaiseFileEvent(e => e.FileReplaced(workItem.Path, finalPath, versions));
            NotifyFilePlaced(workItem, finalPath, FileReplacedNotice.Replaced);
        }
    }

    /// <summary>
    ///     Makes the original's record describe the output that just replaced it, so the next scan finds the file known,
    ///     unchanged and completed (see <see cref="MediaFileRepository.RecordReplacementAsync"/>). Done right after the swap,
    ///     before the cleanup, to leave a crash little time to requeue our own output. Never throws: the file is already in place.
    /// </summary>
    private async Task RecordReplacementAsync(WorkItem workItem, string finalPath)
    {
        try
        {
            var output = await DescribeOutputAsync(Path.GetFullPath(finalPath), workItem.Kind);
            await _mediaFileRepo.RecordReplacementAsync(Path.GetFullPath(workItem.Path), output, DateTime.UtcNow);
        }
        catch (Exception ex)
        {
            Log.Warning($"Could not record that '{finalPath}' replaced '{workItem.Path}'; the next scan may take it for a changed file: {ex.Message}");
        }
    }

    /// <summary>
    ///     A record of the output at <paramref name="path"/> with the facts a scan stores (<see cref="AddFileAsync"/>,
    ///     <see cref="AddMusicFileAsync"/>). <see cref="MediaFile.Codec"/> stays empty when it could not be probed.
    /// </summary>
    private async Task<MediaFile> DescribeOutputAsync(string path, MediaKind kind)
    {
        var file   = new FileInfo(path);
        var record = new MediaFile
        {
            FilePath  = path,
            Directory = Path.GetDirectoryName(path) ?? "",
            FileName  = Path.GetFileName(path),
            BaseName  = Path.GetFileNameWithoutExtension(path),
            Kind      = kind,
            FileSize  = file.Length,
            FileMtime = file.LastWriteTimeUtc.Ticks,
        };

        ProbeResult probe;
        try { probe = await _ffprobeService.ProbeAsync(path); }
        catch (Exception ex)
        {
            Log.Warning($"Could not probe the output '{path}' for its record: {ex.Message}");
            return record;
        }

        if (kind == MediaKind.Music)
        {
            if (probe.Streams.All(s => s.CodecType != "audio")) return record;
            record.Codec    = MusicEncoderArgs.GetSourceCodec(probe);
            record.Bitrate  = MusicEncoderArgs.GetSourceBitrateKbps(probe);
            record.Duration = FormatSeconds(probe) ?? 0;
            return record;
        }

        if (probe.Streams.FirstOrDefault(s => s.CodecType == "video") is not { } video) return record;
        record.Codec           = video.CodecName ?? "unknown";
        record.Duration        = _ffprobeService.GetVideoDuration(probe);
        record.Width           = video.Width;
        record.Height          = video.Height;
        record.PixelFormat     = video.PixFmt;
        record.IsHevc          = video.CodecName == "hevc";
        record.IsHdr           = FfprobeService.IsHdr(probe);
        record.Is4K            = probe.Streams.Any(s => s.CodecType == "video" && s.Width > 1920);
        record.AudioStreams    = MuxStreamSummary.Serialize(ProjectAudioSummaries(probe));
        record.SubtitleStreams = MuxStreamSummary.Serialize(ProjectSubtitleSummaries(probe));
        if (record.Duration > 0)
        {
            // The video's own bitrate where it can be sampled, as a scan records it near the target; else the whole file's.
            record.Bitrate = (long)(file.Length * 8 / record.Duration / 1000);
            var sampled = record.Duration > 5 ? await MeasureVideoBitrateAsync(new WorkItem { Path = path, Length = record.Duration }) : 0;
            if (sampled > 0 && sampled <= record.Bitrate) record.Bitrate = sampled;
        }
        return record;
    }

    /// <summary>
    ///     Defers a replace while a playback lease holds <paramref name="path"/>: waits until the playback releases it
    ///     or the bound passes (<see cref="PlaybackLeaseWait.Ceiling"/>, shortened by the registry's own setting), then
    ///     proceeds either way — the lease holder ends its sessions when the file changes. Holds no queue or slot lock
    ///     while waiting, and never throws: a failing registry only means no wait.
    /// </summary>
    private async Task WaitForPlaybackReleaseAsync(string path, string workItemId)
    {
        await LogAsync(workItemId, $"Waiting for playback of {path} to stop before replacing it");
        bool released;
        try
        {
            released = await _playbackLeases.WaitForReleaseAsync(path, PlaybackLeaseWait.Ceiling);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "The playback lease registry failed; replacing without waiting");
            released = false;
        }
        await LogAsync(workItemId, released
            ? "Playback released the original"
            : "Playback still holds the original; replacing it now (the player's session ends)");
    }

    /// <summary>Protect the write from concurrent scans, including a cluster download on the master.</summary>
    internal IDisposable? BeginFileWrite(params string[] paths)
    {
        IDisposable? scope = null;
        RaiseFileEvent(events => scope = events.BeginFileWrite(paths));
        return scope == null ? null : new FileWriteScope(scope);
    }

    private sealed class FileWriteScope(IDisposable scope) : IDisposable
    {
        public void Dispose()
        {
            try { scope.Dispose(); }
            catch (Exception ex) { Log.Warning(ex, "A media file event consumer failed to end a write"); }
        }
    }

    /// <summary>
    ///     Delivers a file event to <see cref="_mediaFileEvents"/>. Consumers must not throw or
    ///     block, but this guard makes sure a faulty one can never fail or stall a transcode.
    /// </summary>
    private void RaiseFileEvent(Action<IMediaFileEvents> raise)
    {
        try
        {
            raise(_mediaFileEvents);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "A media file event consumer threw; the event was dropped");
        }
    }

    /// <summary>
    ///     Sends the <c>FileReplaced</c> notification for an output that was just put in place, in the
    ///     background: never awaited and never thrown into placement. The output is probed for its
    ///     duration and codec only when some destination wants the event.
    /// </summary>
    /// <param name="workItem"> The job whose output was placed. </param>
    /// <param name="outputPath"> Where the output now is. </param>
    /// <param name="action"> <see cref="FileReplacedNotice.Replaced"/> or <see cref="FileReplacedNotice.Written"/>. </param>
    private void NotifyFilePlaced(WorkItem workItem, string outputPath, string action)
    {
        var notifications = _notificationService;
        if (notifications == null || !ShouldDispatchExternal || !notifications.WantsFileReplaced()) return;

        string  jobId          = workItem.Id;
        string  sourcePath     = workItem.Path;
        long    sourceSize     = workItem.Size;
        long    knownOutput    = workItem.OutputSize ?? 0;
        double? sourceDuration = workItem.Length > 0 ? workItem.Length : null;
        string  streamType     = workItem.Kind == MediaKind.Music ? "audio" : "video";
        _ = Task.Run(async () =>
        {
            try
            {
                long    outputSize     = File.Exists(outputPath) ? new FileInfo(outputPath).Length : knownOutput;
                double? outputDuration = null;
                string? codec          = null;
                try
                {
                    var probe = await _ffprobeService.ProbeAsync(outputPath);
                    codec = probe.Streams?.FirstOrDefault(s => s.CodecType == streamType)?.CodecName;
                    if (double.TryParse(probe.Format?.Duration, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds) && seconds > 0)
                        outputDuration = seconds;
                }
                catch (Exception ex)
                {
                    Log.Debug(ex, "Could not probe {Output} for the file-replaced notification", outputPath);
                }

                await notifications.NotifyFileReplacedAsync(new FileReplacedNotice(
                    jobId, sourcePath, outputPath, action, sourceSize, outputSize, sourceDuration, outputDuration, codec));
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "The file-replaced notification for {Output} failed", outputPath);
            }
        });
    }

    /// <summary>
    ///     Moves any sidecar subtitle files that were written next to <paramref name="oldMainPath"/>
    ///     so they stay colocated with the main output when it's renamed/relocated. Matches
    ///     <c>{oldBasename}.*.{srt|ass|vtt}</c>; each matched file is relocated to the same
    ///     directory as <paramref name="newMainPath"/> with its language suffix preserved and
    ///     the base name updated to the new basename.
    /// </summary>
    /// <param name="keepExisting">
    ///     <see cref="EncoderOptions.SkipExistingSidecars"/>: a language that already has a sidecar at the
    ///     destination keeps it, and the new one is deleted. Matters for cluster jobs, whose worker cannot see
    ///     the library and extracts every language.
    /// </param>
    private async Task MoveSidecarsAlongsideAsync(string oldMainPath, string newMainPath, WorkItem workItem, bool keepExisting = false)
    {
        try
        {
            string? oldDir = Path.GetDirectoryName(oldMainPath);
            if (string.IsNullOrEmpty(oldDir)) return;
            string oldBase = Path.GetFileNameWithoutExtension(oldMainPath);
            string newDir  = Path.GetDirectoryName(newMainPath) ?? oldDir;
            string newBase = Path.GetFileNameWithoutExtension(newMainPath);

            string[] exts  = { ".srt", ".ass", ".vtt" };
            var matches = Directory
                .EnumerateFiles(oldDir, oldBase + ".*")
                .Where(p => exts.Contains(Path.GetExtension(p), StringComparer.OrdinalIgnoreCase))
                .ToList();
            bool samePlace = string.Equals(Path.Combine(oldDir, oldBase), Path.Combine(newDir, newBase), StringComparison.OrdinalIgnoreCase);
            var existing = keepExisting && !samePlace ? ExistingSidecars.Languages(newDir, newBase) : null;

            foreach (var src in matches)
            {
                if (existing != null && ExistingSidecars.LanguageOf(Path.GetFileName(src), oldBase) is { } lang && existing.Contains(lang))
                {
                    await LogAsync(workItem.Id, $"Keeping the existing {lang} sidecar; discarding {Path.GetFileName(src)}.");
                    await _fileService.FileDeleteAsync(src);
                    continue;
                }
                // Preserve everything after the base name (e.g. ".en.srt", ".en.2.srt").
                string tail = Path.GetFileName(src).Substring(oldBase.Length);
                string dst  = Path.Combine(newDir, newBase + tail);
                await _fileService.FileMoveAsync(src, dst);
            }
            if (matches.Count > 0)
                await LogAsync(workItem.Id, $"Moved {matches.Count} sidecar file(s) alongside main output.");
        }
        catch (Exception ex)
        {
            // Sidecar move is best-effort — never fail the job over it.
            await LogAsync(workItem.Id, $"Sidecar relocation error (non-fatal): {ex.Message}");
        }
    }
}
