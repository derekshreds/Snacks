using System.Collections.Concurrent;
using Snacks.Models;

namespace Snacks.Services.Slots;

/// <summary>
///     Single authoritative store for every per-slot reservation in the
///     cluster. Replaces the historical scheme where slot truth was scattered
///     across <c>ClusterNode.ActiveJobs</c>, <c>_activeUploads</c>,
///     <c>_activeDownloads</c>, <c>_remoteJobs</c>, and worker heartbeats —
///     any one of which could silently lose an entry and cause double-dispatch.
///
///     <para>Contract:</para>
///     <list type="bullet">
///         <item><description>A reservation is created exactly once via <see cref="TryReserve(string, string, string, string?)"/>.</description></item>
///         <item><description>It is removed exactly once via <see cref="Release"/>.</description></item>
///         <item><description>Heartbeat reconcile mutates only Phase / Progress through <see cref="UpdateProgress"/>; it never deletes.</description></item>
///         <item><description><see cref="Snapshot(string)"/> returns a wire-compatible <see cref="ActiveJobInfo"/> list for serialisation.</description></item>
///     </list>
///
///     <para><b>Slot classes.</b> Every reservation is a <see cref="SlotClass.Batch"/> encode or a
///     <see cref="SlotClass.Playback"/> chunk. Per (node, device) there are three capacities: <c>B</c>, the batch cap (the
///     injected resolver — exactly the batch-only one); <c>P</c>, the playback cap (<c>PlaybackMaxConcurrency</c>; 0 unless a
///     playback resolver is injected); and <c>T</c>, the device's total cap (<see cref="TotalCapacity"/>: its hardware session
///     limit, else <c>B + P</c>; never below <c>B</c>). A batch reservation needs a free batch slot and a free total slot,
///     a playback one a free playback slot and a free total slot. Every batch-only API means
///     <see cref="SlotClass.Batch"/>: its callers (dispatch, heartbeat projections, the dashboard, orphan loops) never see a
///     playback row, and while the ledger holds no playback row every count, cap and snapshot is the batch-only one.</para>
///
///     <para>Thread safety: all public mutators are protected by an internal
///     write-lock so the read-then-write atomicity of <see cref="TryReserve(string, string, string, string?, SlotClass)"/>
///     (capacity check + insert) is preserved under contention.</para>
/// </summary>
public sealed class SlotLedger
{
    private readonly ConcurrentDictionary<string, SlotReservation> _reservations = new(StringComparer.Ordinal);
    private readonly object _writeLock = new();

    /// <summary>
    ///     Resolves the maximum concurrent jobs allowed on a (nodeId, deviceId)
    ///     slot. Injected by <c>ClusterService</c> so the ledger doesn't have
    ///     to know about NodeSettings or HardwareDevice; the resolver consults
    ///     the user's per-device override and the worker's reported default.
    ///     This is the batch cap <c>B</c>.
    /// </summary>
    private readonly Func<string, string, int> _capacityResolver;

    /// <summary> <c>(nodeId, deviceId) =&gt; P</c>, the playback cap; 0 for every slot when none was injected. </summary>
    private readonly Func<string, string, int> _playbackCapacityResolver;

    /// <summary> <c>(nodeId, deviceId) =&gt; hardware session limit</c>, or null when the device has none. </summary>
    private readonly Func<string, string, int?> _sessionLimitResolver;

    private readonly Action<string>? _logger;

    /// <param name="capacityResolver">
    ///     <c>(nodeId, deviceId) =&gt; capacity</c>. Should return 0 for
    ///     unknown / disabled / not-yet-reported devices — <see cref="TryReserve(string, string, string, string?)"/>
    ///     will refuse to reserve in that case.
    /// </param>
    /// <param name="logger">Optional sink for release-reason logging. Defaults to the persistent Serilog operations log.</param>
    public SlotLedger(Func<string, string, int> capacityResolver, Action<string>? logger = null)
        : this(capacityResolver, null, null, logger)
    {
    }

    /// <summary> Creates a ledger that also books playback chunks. </summary>
    /// <param name="capacityResolver"> The batch cap <c>B</c>, as for the other constructor. </param>
    /// <param name="playbackCapacityResolver">
    ///     <c>(nodeId, deviceId) =&gt; P</c>, the playback cap; null = 0 everywhere (no playback reservation is ever accepted).
    /// </param>
    /// <param name="sessionLimitResolver">
    ///     <c>(nodeId, deviceId) =&gt; hardware session limit</c> (e.g. a consumer NVENC driver's), null when the device has
    ///     none; null resolver = no device has one.
    /// </param>
    /// <param name="logger"> Optional sink for release-reason logging. </param>
    public SlotLedger(Func<string, string, int> capacityResolver,
                      Func<string, string, int>? playbackCapacityResolver,
                      Func<string, string, int?>? sessionLimitResolver,
                      Action<string>? logger = null)
    {
        _capacityResolver         = capacityResolver ?? throw new ArgumentNullException(nameof(capacityResolver));
        _playbackCapacityResolver = playbackCapacityResolver ?? ((_, _) => 0);
        _sessionLimitResolver     = sessionLimitResolver ?? ((_, _) => null);
        _logger                   = logger;
    }

    /******************************************************************
     *  Classes and capacities
     ******************************************************************/

    /// <summary>
    ///     Whether <paramref name="jobId"/> has the shape of a playback chunk id (<c>mc_</c> + 22 base62 characters, the
    ///     media server's <c>ChunkWork.Id</c>). Batch work ids are GUIDs and never match. Heartbeat reconcile uses it to leave
    ///     a reported playback chunk alone (no progress, no anomaly, never cancelled as an orphan).
    /// </summary>
    /// <param name="jobId"> A job id. </param>
    public static bool IsPlaybackJobId(string? jobId)
    {
        if (jobId is not { Length: 25 } || !jobId.StartsWith("mc_", StringComparison.Ordinal)) return false;
        for (var i = 3; i < jobId.Length; i++)
            if (!char.IsAsciiLetterOrDigit(jobId[i])) return false;
        return true;
    }

    /// <summary>
    ///     The total cap <c>T</c> of a device: its hardware session limit when it has one, else batch + playback — and never
    ///     below the batch cap, so a batch-only device keeps exactly its batch cap whatever the playback settings say.
    /// </summary>
    /// <param name="batchCapacity"> <c>B</c>. </param>
    /// <param name="playbackCapacity"> <c>P</c>. </param>
    /// <param name="sessionLimit"> The device's hardware session limit, if any. </param>
    public static int TotalCapacity(int batchCapacity, int playbackCapacity, int? sessionLimit)
    {
        var batch    = Math.Max(0, batchCapacity);
        var playback = Math.Max(0, playbackCapacity);
        return Math.Max(batch, sessionLimit ?? batch + playback);
    }

    /// <summary> <c>T</c> of (node, device) from the injected resolvers (diagnostics and the admin node mix). </summary>
    /// <param name="nodeId"> Node id. </param>
    /// <param name="deviceId"> Device id. </param>
    public int TotalDeviceCapacity(string nodeId, string deviceId)
        => string.IsNullOrEmpty(nodeId) || string.IsNullOrEmpty(deviceId)
            ? 0
            : TotalCapacity(_capacityResolver(nodeId, deviceId), _playbackCapacityResolver(nodeId, deviceId), _sessionLimitResolver(nodeId, deviceId));

    /// <summary>
    ///     The hardware session limit of (node, device) from the injected resolver, or null when the
    ///     device has none — a playback chunk paced in its sink keeps its encoder session open, so only such a device's row is kept.
    /// </summary>
    /// <param name="nodeId"> Node id. </param>
    /// <param name="deviceId"> Device id. </param>
    public int? SessionLimit(string nodeId, string deviceId)
        => string.IsNullOrEmpty(nodeId) || string.IsNullOrEmpty(deviceId) ? null : _sessionLimitResolver(nodeId, deviceId);

    /// <summary> <c>P</c> of (node, device) from the injected resolver. </summary>
    /// <param name="nodeId"> Node id. </param>
    /// <param name="deviceId"> Device id. </param>
    public int PlaybackDeviceCapacity(string nodeId, string deviceId)
        => string.IsNullOrEmpty(nodeId) || string.IsNullOrEmpty(deviceId) ? 0 : Math.Max(0, _playbackCapacityResolver(nodeId, deviceId));

    /******************************************************************
     *  Reserve / release
     ******************************************************************/

    /// <summary>
    ///     Atomically check capacity and create a <see cref="SlotClass.Batch"/> reservation. Returns
    ///     <see langword="false"/> when the device is at capacity, when the
    ///     resolver returns 0 (device disabled or unknown), or when a
    ///     reservation for this <paramref name="jobId"/> already exists.
    ///
    ///     <para>Phase starts at <see cref="SlotPhase.Reserved"/>. The dispatch
    ///     path normally calls <see cref="TransitionPhase"/> to move to
    ///     <see cref="SlotPhase.Uploading"/> when bytes start flowing.</para>
    /// </summary>
    public bool TryReserve(string nodeId, string deviceId, string jobId, string? fileName)
        => TryReserve(nodeId, deviceId, jobId, fileName, SlotClass.Batch);

    /// <summary>
    ///     Atomically check the capacities of <paramref name="slotClass"/> and create the reservation.
    ///     <list type="bullet">
    ///         <item><see cref="SlotClass.Batch"/>: batch reservations &lt; <c>B</c> and, while playback rows exist on the
    ///               device, all reservations &lt; <c>T</c> (with none, exactly the batch-only check — the playback and limit
    ///               resolvers are not even consulted).</item>
    ///         <item><see cref="SlotClass.Playback"/>: <paramref name="jobId"/> must be a playback chunk id
    ///               (<see cref="IsPlaybackJobId"/>); playback reservations &lt; <c>P</c> and all reservations &lt; <c>T</c>.</item>
    ///     </list>
    /// </summary>
    /// <param name="nodeId"> Node id. </param>
    /// <param name="deviceId"> Device id. </param>
    /// <param name="jobId"> Work item id (batch) or chunk id (playback). </param>
    /// <param name="fileName"> Display name. </param>
    /// <param name="slotClass"> Batch or playback. </param>
    public bool TryReserve(string nodeId, string deviceId, string jobId, string? fileName, SlotClass slotClass)
    {
        if (string.IsNullOrEmpty(nodeId) || string.IsNullOrEmpty(deviceId) || string.IsNullOrEmpty(jobId))
            return false;
        if (slotClass == SlotClass.Playback && !IsPlaybackJobId(jobId))
            return false;

        lock (_writeLock)
        {
            if (_reservations.ContainsKey(jobId)) return false;

            var (usedBatch, usedPlayback) = CountUsedUnlocked(nodeId, deviceId);
            if (slotClass == SlotClass.Batch)
            {
                int capacity = _capacityResolver(nodeId, deviceId);
                if (capacity <= 0) return false;
                if (usedBatch >= capacity) return false;
                if (usedPlayback > 0)
                {
                    int total = TotalCapacity(capacity, _playbackCapacityResolver(nodeId, deviceId), _sessionLimitResolver(nodeId, deviceId));
                    if (usedBatch + usedPlayback >= total) return false;
                }
            }
            else
            {
                int playback = _playbackCapacityResolver(nodeId, deviceId);
                if (playback <= 0) return false;
                if (usedPlayback >= playback) return false;
                int total = TotalCapacity(_capacityResolver(nodeId, deviceId), playback, _sessionLimitResolver(nodeId, deviceId));
                if (usedBatch + usedPlayback >= total) return false;
            }

            var now = DateTime.UtcNow;
            var reservation = new SlotReservation
            {
                JobId          = jobId,
                NodeId         = nodeId,
                DeviceId       = deviceId,
                Class          = slotClass,
                FileName       = fileName,
                Phase          = SlotPhase.Reserved,
                Progress       = 0,
                ReservedAt     = now,
                PhaseEnteredAt = now,
            };
            _reservations[jobId] = reservation;
            return true;
        }
    }

    /// <summary>
    ///     Idempotent. Removes the reservation and emits a single log line
    ///     attributing the release. Calling for an unknown <paramref name="jobId"/>
    ///     is a no-op — failure / completion paths often fire from multiple
    ///     handlers and this lets them stay simple. Playback chunk releases (every few seconds per stream) are logged at
    ///     Debug, batch releases at Information as before.
    /// </summary>
    public void Release(string jobId, ReleaseReason reason)
    {
        if (string.IsNullOrEmpty(jobId)) return;

        SlotReservation? removed;
        lock (_writeLock)
        {
            _reservations.TryRemove(jobId, out removed);
        }

        if (removed == null) return;

        var msg = $"SlotLedger: Released {jobId} on {removed.NodeId}/{removed.DeviceId} (phase={removed.Phase}, reason={reason})";
        if (_logger != null) _logger(msg);
        else if (removed.Class == SlotClass.Playback) Log.Debug(msg);
        else Log.Information(msg);
    }

    /// <summary>
    ///     Move an existing reservation to <paramref name="next"/>. No-op when
    ///     the reservation doesn't exist (already released) or is already in
    ///     the requested phase (avoids resetting <see cref="SlotReservation.PhaseEnteredAt"/>
    ///     on duplicate transitions).
    /// </summary>
    public void TransitionPhase(string jobId, SlotPhase next)
    {
        if (string.IsNullOrEmpty(jobId)) return;

        lock (_writeLock)
        {
            if (!_reservations.TryGetValue(jobId, out var r)) return;
            if (r.Phase == next) return;
            r.Phase = next;
            r.PhaseEnteredAt = DateTime.UtcNow;
        }
    }

    /// <summary>
    ///     Heartbeat hook: stamp the worker-reported progress / phase onto the
    ///     existing reservation. Never creates or deletes; if the worker is
    ///     reporting a job the master doesn't know about, that's an anomaly
    ///     handled separately by the caller. Batch rows only: a heartbeat never
    ///     edits a playback chunk's reservation.
    /// </summary>
    public void UpdateProgress(string jobId, int progress, string? phaseHint)
    {
        if (string.IsNullOrEmpty(jobId)) return;

        lock (_writeLock)
        {
            if (!_reservations.TryGetValue(jobId, out var r)) return;
            if (r.Class != SlotClass.Batch) return;
            r.Progress = progress;
            if (!string.IsNullOrEmpty(phaseHint))
            {
                var inferred = SlotPhaseExtensions.FromWireString(phaseHint);
                if (inferred != r.Phase)
                {
                    r.Phase = inferred;
                    r.PhaseEnteredAt = DateTime.UtcNow;
                }
            }
        }
    }

    /******************************************************************
     *  Occupancy
     ******************************************************************/

    /// <summary>
    ///     Counts the batch slots in use on the given (node, device) slot, as batch dispatch must see them. Used by the
    ///     dispatch path (<c>HasFreeSlot</c>, <c>FindBestSlot</c>, the routers' headroom) to decide if another job will fit:
    ///     the batch reservations, plus the playback reservations that take batch room through the device's total cap
    ///     (<c>max(batch, batch + playback − (T − B))</c>), so <c>B − UsedDeviceSlots</c> is exactly the batch headroom.
    ///     Equal to the batch count whenever no playback reservation exists on the device (or playback fits beside batch).
    /// </summary>
    public int UsedDeviceSlots(string nodeId, string deviceId)
    {
        if (string.IsNullOrEmpty(nodeId) || string.IsNullOrEmpty(deviceId)) return 0;
        var (usedBatch, usedPlayback) = CountUsedUnlocked(nodeId, deviceId);
        if (usedPlayback == 0) return usedBatch;
        int batch = Math.Max(0, _capacityResolver(nodeId, deviceId));
        int total = TotalCapacity(batch, _playbackCapacityResolver(nodeId, deviceId), _sessionLimitResolver(nodeId, deviceId));
        return Math.Max(usedBatch, usedBatch + usedPlayback - (total - batch));
    }

    /// <summary> Raw count of <paramref name="slotClass"/> reservations on (node, device) (playback placement, admin). </summary>
    /// <param name="nodeId"> Node id. </param>
    /// <param name="deviceId"> Device id. </param>
    /// <param name="slotClass"> Batch or playback. </param>
    public int UsedDeviceSlots(string nodeId, string deviceId, SlotClass slotClass)
    {
        if (string.IsNullOrEmpty(nodeId) || string.IsNullOrEmpty(deviceId)) return 0;
        var (usedBatch, usedPlayback) = CountUsedUnlocked(nodeId, deviceId);
        return slotClass == SlotClass.Batch ? usedBatch : usedPlayback;
    }

    private (int Batch, int Playback) CountUsedUnlocked(string nodeId, string deviceId)
    {
        int batch = 0, playback = 0;
        foreach (var r in _reservations.Values)
        {
            if (r.NodeId != nodeId || r.DeviceId != deviceId) continue;
            if (r.Class == SlotClass.Batch) batch++;
            else playback++;
        }
        return (batch, playback);
    }

    /// <summary>
    ///     Materialises a wire-compatible <see cref="ActiveJobInfo"/> list of the given node's <b>batch</b> reservations.
    ///     Called immediately before SignalR broadcasts so the dashboard chips see the current ledger state without the
    ///     heartbeat reconcile having to mutate <c>ClusterNode.ActiveJobs</c> — and it drives the node's
    ///     <c>Status</c>/<c>ActiveWorkItemId</c>, which are batch notions: playback chunks never appear here.
    /// </summary>
    public List<ActiveJobInfo> Snapshot(string nodeId) => Snapshot(nodeId, SlotClass.Batch);

    /// <summary> <see cref="Snapshot(string)"/> of <paramref name="slotClass"/> (the admin node mix). </summary>
    /// <param name="nodeId"> Node id. </param>
    /// <param name="slotClass"> Batch or playback. </param>
    public List<ActiveJobInfo> Snapshot(string nodeId, SlotClass slotClass)
    {
        var list = new List<ActiveJobInfo>();
        if (string.IsNullOrEmpty(nodeId)) return list;
        foreach (var r in _reservations.Values)
        {
            if (r.NodeId != nodeId || r.Class != slotClass) continue;
            list.Add(new ActiveJobInfo
            {
                JobId    = r.JobId,
                DeviceId = r.DeviceId,
                FileName = r.FileName,
                Progress = r.Progress,
                Phase    = r.Phase.ToWireString(),
            });
        }
        return list;
    }

    /// <summary> True if a reservation for <paramref name="jobId"/> currently exists. </summary>
    public bool Contains(string jobId) =>
        !string.IsNullOrEmpty(jobId) && _reservations.ContainsKey(jobId);

    /// <summary> Returns the current phase of the reservation, or null if not reserved. </summary>
    public SlotPhase? GetPhase(string jobId) =>
        _reservations.TryGetValue(jobId, out var r) ? r.Phase : null;

    /// <summary> Returns the live reservation row, or null if not reserved. </summary>
    public SlotReservation? GetReservation(string jobId) =>
        _reservations.TryGetValue(jobId, out var r) ? r : null;

    /// <summary>
    ///     Snapshot of all reservations of every class, safe to enumerate without locking. Callers that act on batch work
    ///     filter on <see cref="SlotReservation.Class"/>.
    /// </summary>
    public IReadOnlyList<SlotReservation> EnumerateAll() =>
        _reservations.Values.ToList();

    /// <summary>
    ///     Counts batch reservations cluster-wide in the given phase. Used for
    ///     graceful-shutdown drain checks ("are any uploads still going?").
    /// </summary>
    public int CountByPhase(SlotPhase phase) => CountByPhase(phase, SlotClass.Batch);

    /// <summary> <see cref="CountByPhase(SlotPhase)"/> of <paramref name="slotClass"/>. </summary>
    /// <param name="phase"> The phase. </param>
    /// <param name="slotClass"> Batch or playback. </param>
    public int CountByPhase(SlotPhase phase, SlotClass slotClass)
    {
        int count = 0;
        foreach (var r in _reservations.Values)
            if (r.Phase == phase && r.Class == slotClass) count++;
        return count;
    }

    /// <summary>
    ///     Removes every batch reservation. Used by <c>ClearAllRemoteStateAsync</c>
    ///     during cluster reset / role-change. No release-reason logging —
    ///     this is bulk teardown, not lifecycle. Playback reservations are left alone: they belong to the media server's
    ///     chunk executor, which releases each one when its chunk ends (batch teardown never cancels playback work).
    /// </summary>
    public void Clear()
    {
        lock (_writeLock)
        {
            foreach (var r in _reservations.Values)
                if (r.Class == SlotClass.Batch) _reservations.TryRemove(r.JobId, out _);
        }
    }

    /// <summary>
    ///     Atomically moves a reservation from <paramref name="oldJobId"/> to
    ///     <paramref name="newJobId"/>. Used when dispatch reuses a previous
    ///     job ID (upload resume) — every release path keys by the NEW ID, so
    ///     without rekeying the old-ID reservation would occupy the slot until
    ///     master restart. No-op if the old ID has no reservation; if the new
    ///     ID is already reserved, the old row is dropped instead of duplicated.
    ///     The reservation keeps its class.
    /// </summary>
    public void Rekey(string oldJobId, string newJobId)
    {
        if (string.IsNullOrEmpty(oldJobId) || string.IsNullOrEmpty(newJobId) || oldJobId == newJobId)
            return;

        lock (_writeLock)
        {
            if (!_reservations.TryRemove(oldJobId, out var r)) return;
            if (_reservations.ContainsKey(newJobId)) return;
            _reservations[newJobId] = new SlotReservation
            {
                JobId          = newJobId,
                NodeId         = r.NodeId,
                DeviceId       = r.DeviceId,
                Class          = r.Class,
                FileName       = r.FileName,
                Phase          = r.Phase,
                Progress       = r.Progress,
                ReservedAt     = r.ReservedAt,
                PhaseEnteredAt = r.PhaseEnteredAt,
            };
        }
    }
}
