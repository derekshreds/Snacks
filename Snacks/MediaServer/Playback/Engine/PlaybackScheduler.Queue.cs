using System.Diagnostics;
using Snacks.MediaServer.Playback.Ffmpeg;
using Snacks.MediaServer.Playback.Fmp4;
using Snacks.MediaServer.Playback.Planning;

namespace Snacks.MediaServer.Playback.Engine;

// Part of PlaybackScheduler: the queue — the loop, admission of jobs to slots and placement, preemption, and demand.
internal sealed partial class PlaybackScheduler
{
    /******************************************************************
     *  Loop
     ******************************************************************/

    private async Task LoopAsync()
    {
        var token = _stopping.Token;
        while (!token.IsCancellationRequested)
        {
            Task wake;
            bool busy;
            lock (_gate) wake = _wake.Task;
            try
            {
                // Test hook: a test holds the loop's next tick, and can tell when the loop is parked at the gate (no tick in flight).
                if (LoopGate is { } held)
                {
                    Interlocked.Increment(ref _loopParks);
                    held.Wait(token);
                }
            }
            catch (OperationCanceledException) { break; }
            Interlocked.Increment(ref _loopTicks);                     // every tick of the loop (a test hook)
            try
            {
                Tick();
            }
            catch (Exception ex)
            {
                _logger?.LogError(ex, "Playback scheduler tick failed");
            }
            lock (_gate) busy = NeedsTicksLocked();
            // A wait that ends by its timeout or the stop token completes without throwing (a first-chance TimeoutException
            // every tick per engine, and every 500 ms per paced run, would be exception traffic for nothing).
            if (busy) await wake.WaitAsync(_options.TickInterval, token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            else await wake.WaitAsync(token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    /// <summary>
    ///     Whether time alone can change a decision, so the loop must tick: running or queued jobs (stalls, idle paced
    ///     runs), waiting requests (implicit seeks, timeouts), playing sets (their window moves) or a pending trim. Otherwise
    ///     it sleeps until a request, report or job wakes it — nothing spins while every session is paused.
    /// </summary>
    private bool NeedsTicksLocked()
    {
        if (_jobs.Count > 0 || _trimRequested) return true;
        if (Now <= _retryHorizon) return true;                     // a failed segment becomes producible again then
        foreach (var set in _sets.Values)
            if (set.Waiting > 0 || set.ClientState == PlaybackClientState.Playing) return true;
        return false;
    }

    /// <summary> Whether <paramref name="job"/> runs on a cluster node (its CPU is the node's, not this host's). </summary>
    private static bool OnNode(PlaybackJob job) => job.Work.Placement?.Remote == true;

    /// <summary>
    ///     Whether <paramref name="state"/> is made only on cluster nodes now — it has producers and every one is placed on a
    ///     node. A rendition with none yet, or one not placed, may be made here: it counts.
    /// </summary>
    private static bool OnlyNodesMakeLocked(RenditionState state) => state.Jobs.Count > 0 && state.Jobs.All(OnNode);

    /// <summary> Whether one of <paramref name="set"/>'s held requests waits on this host (see <see cref="OnlyNodesMakeLocked"/>). </summary>
    private static bool WaitsHereLocked(PlaybackStreamSet set)
    {
        foreach (var state in set.States.Values)
            if ((state.InitWaiters.Count > 0 || state.Waiters.Count > 0) && !OnlyNodesMakeLocked(state)) return true;
        return false;
    }

    /// <summary> One scheduling pass: stop what nobody needs, create jobs for demand, start queued jobs on free slots. </summary>
    internal void Tick()
    {
        var cancel = new List<PlaybackJob>();
        var giveUps = new List<(PlaybackJob Job, double Silent)>();
        bool trim;
        lock (_gate)
        {
            var now = Now;
            if (_closing) return;                                  // StopAllAsync owns the remaining jobs
            _counters.Ticks++;
            foreach (var set in _sets.Values) PrunePollsLocked(set, now);   // windows that ran out go
            // Playback is starting or decoding a lead — a transcode producer before its first segment, a held request — so background
            // work yields. Only what costs this host CPU counts: a producer placed on a cluster node decodes its lead there, and a request
            // held for a rendition only nodes make waits on them; counting both would, with many encodes running on nodes, leave this
            // host's pre-render running only at its 30 s floor while its own CPU idled.
            // A local lead is told apart (LeadActive, which marks busy too) — the starvation floor's render, which runs however busy
            // playback is, still waits for a moment between local leads.
            if (Activity != null)
            {
                if (_jobs.Any(j => j is { Status: JobStatus.Running, IsTranscode: true, FirstSegmentAt: null, StopReason: null } && !OnNode(j)))
                    Activity.LeadActive();
                else if (_sets.Values.Any(s => s.Waiting > 0 && WaitsHereLocked(s)))
                    Activity.Active();
            }

            // 1. Stop or drop jobs without demand; stop idle paced runs and stalled producers.
            foreach (var job in _jobs.ToList())
            {
                if (job.StopReason != null) continue;
                if (job.Status == JobStatus.Queued)
                {
                    if (!HasInterestLocked(job, now)) DropQueuedLocked(job);
                    continue;
                }
                if (!HasInterestLocked(job, now)) StopLocked(job, "unneeded", failure: false, cancel);
                else if (job.BlockedInSink && now - job.BlockedSince > _options.IdleRunTimeout.TotalSeconds) StopLocked(job, "idle", failure: false, cancel);
                else if (!job.BlockedInSink && now - job.LastProgressAt > StallAllowanceLocked(job, out var why))
                {
                    job.StallMessage = "stalled: " + why;                // the allowance it applied
                    StopLocked(job, "stalled", failure: true, cancel);
                }
            }

            // 1a. A chunk on a cluster node that a viewer needs now and that has delivered nothing for its short wait is given up (after
            //     the lock), and its work made elsewhere at once.
            NeedNowNodeGiveUpsLocked(now, giveUps);

            // 1b. A request waiting outside its session's window while nothing moved the playhead lately is the viewer's
            //     seek: the window moves there, so the request gets urgent priority.
            if (_options.ImplicitSeekAfterSeconds > 0)
                foreach (var set in _sets.Values) ImplicitSeekLocked(set, now);

            // 2. Create jobs for demand, most urgent first.
            foreach (var candidate in CollectCandidatesLocked(now).OrderBy(c => c.Deadline).ThenByDescending(c => c.Urgent))
                TryCreateJobLocked(candidate, now);

            // 3. Start queued jobs by deadline while slots are free. A continuous run counts against CopyRuns only while it
            //    produces (a paced run waits at its window end for its viewer, ≈ 0 CPU); the processes alive at once are
            //    bounded by ResidentRuns, where a queued run stops the run paced longest (it restarts at any segment when needed)
            //    instead of waiting, with no deadline, for a session to end. Runs being stopped count for neither.
            //    A run a viewer waits for that the copy cap (or a resident cap with no paced run to stop) holds back sets the
            //    contention flag, and every producing run more than CopyContentionAheadSeconds past its playheads pauses at its
            //    next segment (NeedsNowLocked), so the cap counts first segments, not read-ahead.
            var limits = _limits();
            // A sequential run paced in its sink is resident, not producing (as a paced copy run): no slot.
            var transcodes = _jobs.Count(j => j.Status == JobStatus.Running && j.IsTranscode && !j.Idle);
            var producing  = _jobs.Count(j => j.Status == JobStatus.Running && !j.IsTranscode && !j.BlockedInSink && j.StopReason == null);
            var resident   = _jobs.Count(j => j.Status == JobStatus.Running && !j.IsTranscode && j.StopReason == null);
            var contention = false;
            _placementMemo.Clear();                                    // per tick
            foreach (var job in _jobs.Where(j => j.Status == JobStatus.Queued).OrderBy(j => JobDeadlineLocked(j, now)).ToList())
            {
                if (job.IsTranscode && Placement != null)
                {
                    // The slot is chosen (and reserved) only now — a queued job never holds a ledger row.
                    if (!TryStartPlacedLocked(job, now, limits, cancel)) continue;
                    transcodes++;
                    continue;
                }
                if (job.IsTranscode)
                {
                    if (transcodes >= Math.Max(1, limits.TranscodeJobs))
                    {
                        // Lower-rung encode-ahead gives its slot to any other transcode at once.
                        if (!job.LowPriority && _jobs.FirstOrDefault(j => j.Status == JobStatus.Running && j.LowPriority && j.StopReason == null) is { } spare)
                            StopLocked(spare, "lower rung yields", failure: false, cancel);
                        else if (job.Urgent && !job.PreemptionRequested) TryPreemptLocked(job, now, cancel);
                        continue;
                    }
                    if (job.LowPriority && _jobs.Any(j => j.Status == JobStatus.Queued && j.IsTranscode && !j.LowPriority)) continue;
                    // A first chunk (after open/seek, or for a waiting request) starts fastest alone on the CPU/encoder — the
                    // same session's encode-ahead waits until it has written its first segment. Other sessions' encode-ahead
                    // does not (one session seeking repeatedly must not starve the others). A run kept only by the lead grace
                    // is nobody's first chunk any more (FirstChunkLocked).
                    if (!job.Urgent && _jobs.Any(j => j.Status == JobStatus.Running && FirstChunkLocked(j) && SameSession(j, job))) continue;
                    transcodes++;
                }
                else
                {
                    if (producing >= Math.Max(1, limits.CopyRuns))
                    {
                        contention |= WaitedForLocked(job);
                        continue;
                    }
                    if (resident >= Math.Max(1, limits.ResidentRuns))
                    {
                        if (LongestPacedLocked() is not { } idle)
                        {
                            contention |= WaitedForLocked(job);              // every live run is producing: one paces within seconds
                            continue;
                        }
                        StopLocked(idle, "evicted", failure: false, cancel);
                        _counters.RunsEvicted++;
                        resident--;
                    }
                    producing++;
                    resident++;
                }
                StartLocked(job, now);
            }

            // 4. A run kept only by the lead grace never decodes beside a producer a viewer waits for.
            YieldGraceLeadsLocked(cancel);

            if (_copyContention != contention)
            {
                _copyContention = contention;
                if (contention) _counters.CopyContentions++;
                else Wake();                                          // the runs it paused re-check at once
            }
            trim = _trimRequested && now - _lastTrim >= _trimRetryAfter && Volatile.Read(ref _trimming) == 0;
        }
        CancelAll(cancel);
        foreach (var (job, silent) in giveUps)
        {
            // The executor ends the chunk without waiting for its node and reports it to be made elsewhere (FinishJob re-queues it).
            try { _executor.GiveUp(job.Work, TimeSpan.FromSeconds(silent)); }
            catch (Exception ex) { _logger?.LogWarning(ex, "Giving up playback chunk {Job} on its node failed", job.Id); }
        }
        // Eviction sorts every entry and deletes files: never on the scheduling loop.
        if (trim && Interlocked.CompareExchange(ref _trimming, 1, 0) == 0)
        {
            _ = Task.Run(() =>
            {
                try { TrimCache(); }
                catch (Exception ex) { _logger?.LogWarning(ex, "Playback cache trim failed"); }
                finally { Volatile.Write(ref _trimming, 0); }
            });
        }
    }

    /// <summary>
    ///     Whether <paramref name="job"/> is a first chunk (or run) that has not written its first segment: a transcode started urgent — after
    ///     an open or a seek, or for a waiting request. Not one kept only by the lead grace — nobody fetches it, so its session's
    ///     encode-ahead (a quality stepped down to that was found in the cache) does not wait for its lead decode.
    /// </summary>
    private static bool FirstChunkLocked(PlaybackJob job) => job is { IsTranscode: true, Urgent: true, FirstSegmentAt: null, GraceOnly: false };

    /// <summary> Whether two jobs serve the same session (its current stream set or one a PATCH replaced). </summary>
    private static bool SameSession(PlaybackJob a, PlaybackJob b)
        => a.Origin != null && b.Origin != null && string.Equals(a.Origin.OwnerId, b.Origin.OwnerId, StringComparison.Ordinal);

    /// <summary>
    ///     The live continuous run that has waited in its sink longest (a paused viewer's first, as its window does not move), or
    ///     null when every live run is producing. Stopping it frees a resident slot; it restarts at k when needed.
    /// </summary>
    private PlaybackJob? LongestPacedLocked()
    {
        PlaybackJob? oldest = null;
        foreach (var job in _jobs)
        {
            if (job.Status != JobStatus.Running || job.IsTranscode || !job.BlockedInSink || job.StopReason != null) continue;
            if (oldest == null || job.BlockedSince < oldest.BlockedSince) oldest = job;
        }
        return oldest;
    }

    /// <summary>
    ///     The live copy and audio processes the open sessions need — one per distinct active continuous rendition of every
    ///     stream set a PATCH has not replaced, a copied video and its audio counted once where one single-demux run makes
    ///     both (<see cref="SingleDemuxes"/>). Counted from the sessions, not the jobs: a paused session's runs stop after
    ///     <see cref="PlaybackEngineOptions.IdleRunTimeout"/> but come back when it resumes.
    ///     <para>Per rendition, once per cluster of playheads — sessions of one file version and profile share a run only while
    ///     their playheads lie within one run's reach (<see cref="ResidentReachSeconds"/>); two viewers of a title an hour apart
    ///     need two processes. Counted once per rendition, the second would be admitted onto a full resident cap, and its run and
    ///     the playing viewers' runs would evict each other in turn (47 evictions in 2 minutes at cap 2).</para>
    /// </summary>
    private int ResidentDemandLocked()
    {
        var now = Now;
        var groups = new Dictionary<string, List<double>>(StringComparer.Ordinal);
        void Add(string group, double playhead)
        {
            if (!groups.TryGetValue(group, out var heads)) groups[group] = heads = [];
            heads.Add(playhead);
        }
        foreach (var set in _sets.Values)
        {
            if (set.Retired) continue;
            var video = set.ActiveVideo is { Descriptor.IsContinuous: true } v ? v : null;
            var audio = set.ActiveAudio is { Descriptor.IsContinuous: true } a ? a : null;
            var playhead = PredictedPlayheadLocked(set, now);
            if (video != null && audio != null && SingleDemuxes(video.Descriptor, audio.Descriptor)) Add(video.Key + "|" + audio.Key, playhead);
            else
            {
                if (video != null) Add(video.Key, playhead);
                if (audio != null) Add(audio.Key, playhead);
            }
        }
        var demand = 0;
        foreach (var heads in groups.Values)
        {
            heads.Sort();
            var last = double.NegativeInfinity;
            foreach (var head in heads)
            {
                if (head - last <= ResidentReachSeconds) continue;
                demand++;
                last = head;
            }
        }
        return demand;
    }

    /// <summary>
    ///     How far apart (media seconds) two playheads of one rendition may be and still share one run: a run serves a viewer
    ///     from where it fills to (its window, <see cref="PlaybackEngineOptions.WindowAheadSeconds"/>, past the first) and
    ///     reaches a wanted segment up to <see cref="PlaybackEngineOptions.RunReachSeconds"/> past its position.
    /// </summary>
    private double ResidentReachSeconds => _options.WindowAheadSeconds + _options.RunReachSeconds;

    /// <summary>
    ///     Whether one demuxing ffmpeg may produce <paramref name="video"/> (a copy) and <paramref name="audio"/> together: POSIX
    ///     only (the second output is a FIFO), the same plan. A copied AAC track too, not only an encoded one — a Direct Stream
    ///     session of an AAC source is one process, not two.
    /// </summary>
    private bool SingleDemuxes(RenditionDescriptor video, RenditionDescriptor audio)
        => _options.SingleDemuxDirectStream && !OperatingSystem.IsWindows() && video.Kind == RenditionKind.VideoCopy
           && audio.Audio?.Mode is AudioRenditionMode.Aac or AudioRenditionMode.Copy && audio.PlanHash == video.PlanHash;

    /// <summary>
    ///     Transcode chunks that may run at once: this host's limit (≥ 1) without placement, else what placement says the
    ///     cluster has now (0 when local encoding is off and no node is ready).
    /// </summary>
    private int TranscodeSlotsLocked(SchedulerLimits limits)
        => Placement == null ? Math.Max(1, limits.TranscodeJobs) : Math.Max(0, Placement.TranscodeSlots(Math.Max(1, limits.TranscodeJobs)));

    /// <summary>
    ///     Starts a queued transcode chunk on the slot placement chooses (the same rules as without placement: lower-rung
    ///     encode-ahead yields, an urgent job may preempt encode-ahead, a session's encode-ahead waits for its own first chunk).
    ///     The producer's chunk length is applied here: an encoder whose forced IDRs are unreliable gets one segment, a node at
    ///     most what one node chunk may cover (placement says how many); the claims past the new end are released.
    /// </summary>
    /// <remarks>
    ///     <para>The session's encode-ahead also waits (and preempts nothing) while that first chunk is queued behind its own
    ///     preemption whose victim is still stopping. Without this, an imminent follow-up preempting another session meanwhile
    ///     could not start once the slots freed — the first chunk takes one and the rule holds the follow-up back from the other —
    ///     so its one preemption would go to a restart of other work, and it would have none left once its first segment was due.
    ///     Once that victim has stopped, a first chunk still queued (another job took the slot) no longer holds the follow-up back,
    ///     whose preemption then frees a slot the first chunk takes (by deadline).</para>
    ///     <para>Placement is asked for every queued chunk — its per-device caps (the slot ledger) are the gate; a cluster-wide
    ///     count would leave a cooling node's slots out while its chunks still ran, so an idle ready node would get nothing.
    ///     "Full" is placement's answer (a capable producer exists, all its slots are taken), and only victims whose
    ///     slot this rung could use are stopped (<see cref="IChunkPlacement.CanFree"/>). A chunk no producer can take for
    ///     <see cref="NoProducerGraceSeconds"/>, while no node self-tests an encoder of its family, answers its requests at once
    ///     (<see cref="NoProducerLocked"/>).</para>
    /// </remarks>
    private bool TryStartPlacedLocked(PlaybackJob job, double now, SchedulerLimits limits, List<PlaybackJob> cancel)
    {
        if (job.LowPriority && _jobs.Any(j => j.Status == JobStatus.Queued && j.IsTranscode && !j.LowPriority)) return false;
        if (!job.Urgent && _jobs.Any(j => (j.Status == JobStatus.Running || (j.Status == JobStatus.Queued && j.PreemptionVictim is { Status: JobStatus.Running })) && FirstChunkLocked(j)
                                          && SameSession(j, job))) return false;
        var request = new ChunkPlacementRequest(job.Id, job.Primary.Descriptor, job.Work.Start, job.Work.End, job.Urgent, job.Origin?.SourceClass,
                                                Math.Max(1, limits.TranscodeJobs), MayPreempt: job.Urgent);
        // A request placement could not place stands for every queued chunk of its class this tick (no slot frees within one);
        // the yields, preemptions and fast answers below still run per chunk.
        var memo = Placement!.PlacementClass(request);
        if (memo == null || !_placementMemo.TryGetValue(memo, out var result))
        {
            result = Placement.TryPlace(request);
            if (memo != null && result.Placement == null) _placementMemo[memo] = result;
        }
        if (result.Placement is not { } placement)
        {
            if (!result.Full)
            {
                NoProducerLocked(job, now);                        // nothing can run it now: preempting would not help
                return false;
            }
            job.UnplaceableSince = null;
            var rendition = job.Primary.Descriptor;
            if (!job.LowPriority && _jobs.FirstOrDefault(j => j.Status == JobStatus.Running && j.LowPriority && j.StopReason == null && FreesLocked(rendition, j)) is { } spare)
                StopLocked(spare, "lower rung yields", failure: false, cancel);
            else if (job.Urgent && !job.PreemptionRequested) TryPreemptLocked(job, now, cancel);
            else if (!job.Urgent && !job.PreemptionRequested && ImminentLocked(job, now)) TryPreemptLocked(job, now, cancel, imminent: true);
            return false;
        }
        job.UnplaceableSince = null;
        if (job.Primary.NoEncoderUntil > now)
        {
            // A producer came back: the rendition's requests wait for it again.
            job.Primary.BrokenUntil    = 0;
            job.Primary.NoEncoderUntil = 0;
        }
        if (placement.MaxSegments is { } most && job.Work.End - job.Work.Start > Math.Max(1, most))
        {
            var end = job.Work.Start + Math.Max(1, most);
            for (var n = end; n < job.Work.End; n++) job.Primary.Release(n, job);
            job.Work = job.Work with { End = end };
        }
        // A sequential run is paced through its sink (pipe backpressure), which a node's chunk cannot honour — placed on a node
        // (or cut to one segment) it is an ordinary bounded chunk, decoding its lead each time.
        if (job.Sequential && (placement.Remote || job.Work.End - job.Work.Start <= 1)) job.Sequential = false;
        job.Work = job.Work with { Placement = placement, Sequential = job.Sequential };
        StartLocked(job, now);
        return true;
    }

    /// <summary> How long a queued chunk may find no producer at all before its requests are answered at once. </summary>
    internal const double NoProducerGraceSeconds = 1.0;

    /// <summary> Whether stopping <paramref name="victim"/> frees a slot a chunk of <paramref name="rendition"/> could take. </summary>
    private bool FreesLocked(RenditionDescriptor rendition, PlaybackJob victim)
        => Placement == null || victim.Work.Placement is not { } placed || Placement.CanFree(rendition, placed);

    /// <summary>
    ///     Placement found no producer at all for <paramref name="job"/>'s rung (every capable node is
    ///     offline, cooling or excluded, and this host does not encode it). After <see cref="NoProducerGraceSeconds"/>, unless a node
    ///     self-tests an encoder of its family (<see cref="IChunkPlacement.ProducerPending"/>), the rendition's requests are
    ///     answered at once for <see cref="PlaybackEngineOptions.RetryAfter"/> — <c>503 capacity</c> <c>reason: "no_encoder"</c> —
    ///     instead of each being held for the whole segment wait; the chunk stays queued and starts the moment a producer is back.
    /// </summary>
    private void NoProducerLocked(PlaybackJob job, double now)
    {
        job.UnplaceableSince ??= now;
        var state = job.Primary;
        if (now - job.UnplaceableSince.Value < NoProducerGraceSeconds || state.BrokenUntil > now) return;
        if (Placement!.ProducerPending(state.Descriptor)) return;
        state.BrokenUntil    = now + _options.RetryAfter.TotalSeconds;
        state.NoEncoderUntil = state.BrokenUntil;
        state.LastError      = "no encoder that can make this quality is online";
        _retryHorizon = Math.Max(_retryHorizon, state.BrokenUntil + _options.TickInterval.TotalSeconds);
        _counters.NoEncoderFastFails++;
        foreach (var key in state.Waiters.Keys.ToList()) state.Complete(key, SegmentWaitOutcome.Failed, state.LastError);
        if (!state.InitReady) state.CompleteInit(SegmentWaitOutcome.Failed, state.LastError);
    }

    /// <summary> How long a running job may write nothing before it counts as stalled (transcodes: scaled to their segments). </summary>
    private double StallAllowanceLocked(PlaybackJob job) => StallAllowanceLocked(job, out _);

    /// <summary>
    ///     How long a running job may show no progress before it counts as stalled, and what that means (the stop's message).
    ///     Until its first segment a chunk also decodes its lead (the source from the keyframe it seeks to: up to the whole film
    ///     before a far boundary of a one-keyframe file). A chunk that reports its decode position (a sequential run:
    ///     <see cref="OnDecodeProgress"/> moves <see cref="PlaybackJob.LastProgressAt"/>) is stalled when neither its output nor its
    ///     decoding advanced for the ordinary allowance — however long its lead; one that cannot report it gets its lead at real
    ///     time on top, up to <see cref="PlaybackEngineOptions.MaxStallTimeout"/>. The lead is not divided by the engine's measured
    ///     average <i>encode</i> speed: once small fast chunks raised it, a 4K HEVC far start would be killed mid-lead, cut into
    ///     pieces that each decode the lead again, and answered 503 for ever.
    ///     <para>A chunk on a cluster node whose executor has its own bound (the node segment wait,
    ///     <see cref="IChunkExecutor.StallBoundFor"/> — the very bound the node transport applies) gets that bound plus
    ///     <see cref="PlaybackEngineOptions.NodeStallSlack"/> when it is longer than the ordinary allowance: the transport ends a
    ///     stalled node chunk (and tells placement), this check only when the transport never does. Stopped after the ordinary
    ///     allowance (30 s), a <c>ClusterNodeSegmentTimeoutSeconds</c> above ~30 s would never take effect.</para>
    /// </summary>
    private double StallAllowanceLocked(PlaybackJob job, out string why)
    {
        var allowance = OrdinaryStallAllowanceLocked(job, out why);
        if (!OnNode(job) || _executor.StallBoundFor(job.Work) is not { } bound) return allowance;
        var backstop = bound.TotalSeconds + _options.NodeStallSlack.TotalSeconds;
        if (backstop <= allowance) return allowance;
        why = FormattableString.Invariant($"no segment from its node for {backstop:0.#} s (the node segment wait {bound.TotalSeconds:0.#} s + {_options.NodeStallSlack.TotalSeconds:0.#} s)");
        return backstop;
    }

    /// <summary> The allowance of <see cref="StallAllowanceLocked(PlaybackJob, out string)"/> before a node's own bound (every local job's). </summary>
    private double OrdinaryStallAllowanceLocked(PlaybackJob job, out string why)
    {
        if (!job.IsTranscode)
        {
            why = FormattableString.Invariant($"no output for {_options.StallTimeout.TotalSeconds:0.#} s");
            return _options.StallTimeout.TotalSeconds;
        }
        var plan = job.Work.Plan;
        var longest = 0.0;
        for (var n = job.Work.Start; n < Math.Min(job.Work.End, plan.Count); n++) longest = Math.Max(longest, plan.DurationOf(n));
        var allowance = _options.StallTimeoutFor(longest, _counters.AverageTranscodeRate);
        var lead = job.FirstSegmentAt == null ? FfmpegPlaybackArgs.DecodeLead(plan, job.Work.Start) : 0;
        if (lead > 0 && job.DecodedTo is { } decoded)
        {
            why = FormattableString.Invariant($"no output and no decode progress for {allowance:0.#} s (decoded to {decoded:0} s of a lead ending at {plan.Boundaries[job.Work.Start]:0} s)");
            return allowance;
        }
        if (lead > 0)
        {
            allowance = Math.Min(_options.MaxStallTimeout.TotalSeconds, allowance + lead);
            why = FormattableString.Invariant($"no output for {allowance:0.#} s (a {lead:0} s lead allowed at real time)");
            return allowance;
        }
        why = FormattableString.Invariant($"no output for {allowance:0.#} s");
        return allowance;
    }

    /// <summary>
    ///     A running chunk on a cluster node is given up at once, and its work made elsewhere, when a viewer needs its next file now
    ///     (<see cref="NeedNowWaiterLocked"/>), the node has delivered nothing for <see cref="NodeNeedNowStallLocked"/> since the work was
    ///     sent or since its last file, and something else can take the work now (<see cref="CanReplaceNowLocked"/>). The node's own bounds
    ///     are sized for a node nobody waits on and are checked between its long-polls: alone, they would hold a waiting viewer on a frozen
    ///     or stuck node for about 16 s at the default node segment wait, and minutes at a raised one. A segment body being read is
    ///     delivery, never silence; a segment is made elsewhere this way at most <see cref="RemoteRetriesPerSegment"/> times. The chunk
    ///     is given up through its executor after the lock (<see cref="IChunkExecutor.GiveUp"/>); an executor that ignores it leaves the
    ///     chunk to the stall check.
    /// </summary>
    private void NeedNowNodeGiveUpsLocked(double now, List<(PlaybackJob Job, double Silent)> giveUps)
    {
        if (_options.NodeNeedNowStallFactor <= 0 || Placement == null) return;
        foreach (var job in _jobs)
        {
            if (job is not { Status: JobStatus.Running, IsTranscode: true, StopReason: null, GiveUpRequested: false, Ingesting: false, DispatchedAt: { } dispatched }
                || !OnNode(job)) continue;
            // Silence: since the work was sent, a write began (LastProgressAt), or the last delivery ended — a body's read is never silence.
            var silent = now - Math.Max(dispatched, Math.Max(job.LastProgressAt, job.DeliveredAt));
            if (silent <= NodeNeedNowStallLocked(job)) continue;
            var at = NextClaimLocked(job);
            if (at < 0 || at >= job.Primary.Count || job.Primary.RemoteRetries[at] >= RemoteRetriesPerSegment) continue;
            if (NeedNowWaiterLocked(job, now) is not { } viewer || !CanReplaceNowLocked(job, viewer, now)) continue;
            job.GiveUpRequested = true;
            giveUps.Add((job, silent));
        }
    }

    /// <summary>
    ///     How long <paramref name="job"/>, a chunk on a cluster node, may deliver nothing while a viewer needs its next file now:
    ///     <see cref="PlaybackEngineOptions.NodeNeedNowStallFactor"/> times that file's expected time plus
    ///     <see cref="PlaybackEngineOptions.NodeNeedNowStallSlack"/>, at least <see cref="PlaybackEngineOptions.NodeNeedNowStallMin"/>, at most
    ///     the node's own bound (the transport's stall bound; without one, the stall check's allowance). Before its first segment the
    ///     expected time is the longer of what its producer's recent first segments took and the first segment from its seek point at the
    ///     expected speed plus a node's overhead — and a long decode lead on top at real time (the node decodes it before any output); after
    ///     it, the next segment at the expected speed.
    /// </summary>
    private double NodeNeedNowStallLocked(PlaybackJob job)
    {
        var plan = job.Work.Plan;
        double expected;
        if (job.FirstSegmentAt == null)
        {
            var start = Math.Min(job.Work.Start, plan.Count - 1);
            var lead = FfmpegPlaybackArgs.DecodeLead(plan, start);
            var longLead = lead > FfmpegPlaybackArgs.MaxSeekPreroll;
            var span = plan.DurationOf(start) + (longLead ? 0 : lead);
            expected = Math.Max(FirstSegmentSecondsLocked(job), span / EncodeSpeedLocked(job) + NodeOverheadSeconds) + (longLead ? lead : 0);
        }
        else
        {
            var next = Math.Min(Math.Max(job.PrimaryNext, job.Work.Start), plan.Count - 1);
            expected = plan.DurationOf(next) / EncodeSpeedLocked(job);
        }
        var floor = _options.NodeNeedNowStallMin.TotalSeconds;
        var wait = Math.Max(floor, _options.NodeNeedNowStallFactor * expected + _options.NodeNeedNowStallSlack.TotalSeconds);
        var bound = _executor.StallBoundFor(job.Work)?.TotalSeconds ?? OrdinaryStallAllowanceLocked(job, out _);
        return Math.Min(wait, Math.Max(floor, bound));
    }

    /// <summary> A node's overhead per chunk (its POST to its first segment, beyond the encode) before placement measured one. </summary>
    private const double NodeOverheadSeconds = 0.8;

    /// <summary>
    ///     The segment a failure of <paramref name="job"/> is counted against when its producer is given up (as <see cref="FinishJob"/>
    ///     counts it): its first claim, else where it is.
    /// </summary>
    private static int NextClaimLocked(PlaybackJob job)
    {
        var state = job.Primary;
        for (var n = Math.Max(0, job.Work.Start); n < Math.Min(job.Work.End, state.Count); n++)
            if (ReferenceEquals(state.Claims[n], job)) return n;
        return Math.Min(job.PrimaryNext, state.Count - 1);
    }

    /// <summary>
    ///     The session of a viewer that needs <paramref name="job"/>'s next file now, or null: a request held for a segment it is to make (its
    ///     claim, at or past where it is) that its session needs now (<see cref="NeedsNowLocked(PlaybackStreamSet, RenditionState, int, double)"/>),
    ///     or — before its first segment — a request held for its rendition's init while that is not written.
    /// </summary>
    private PlaybackStreamSet? NeedNowWaiterLocked(PlaybackJob job, double now)
    {
        var state = job.Primary;
        foreach (var (n, list) in state.Waiters)
        {
            if (list.Count == 0 || n < job.PrimaryNext || n >= job.Work.End || !ReferenceEquals(state.Claims[n], job)) continue;
            foreach (var waiter in list)
                if (NeedsNowLocked(waiter.Set, state, n, now)) return waiter.Set;
        }
        if (state.InitReady || job.FirstSegmentAt != null) return null;
        foreach (var waiter in state.InitWaiters)
            if (NeedsNowLocked(waiter.Set, state, -1, now)) return waiter.Set;
        return null;
    }

    /// <summary>
    ///     Whether something can take <paramref name="job"/>'s work as soon as it is given up: a free slot of a producer on another node or
    ///     this host (placement's own test, without reserving it), or a running encode-ahead chunk that the replacement — made for
    ///     <paramref name="viewer"/>'s request — would preempt (<see cref="PreemptVictimLocked"/>), not on the same node. A free slot alone
    ///     would turn the rule off where this host's slots are busy with encode-ahead; with nothing to take it, the chunk is kept (its requests
    ///     stay "preparing") and the node's own bounds apply.
    /// </summary>
    private bool CanReplaceNowLocked(PlaybackJob job, PlaybackStreamSet viewer, double now)
    {
        var node = job.Work.Placement?.NodeId;
        var start = Math.Min(Math.Max(job.PrimaryNext, job.Work.Start), job.Primary.Count - 1);
        var request = new ChunkPlacementRequest(job.Id, job.Primary.Descriptor, start, Math.Max(start + 1, job.Work.End), Urgent: true, job.Origin?.SourceClass,
                                                Math.Max(1, _limits().TranscodeJobs));
        try
        {
            if (Placement!.HasFreeProducer(request, node)) return true;
        }
        catch (Exception ex)
        {
            _logger?.LogDebug(ex, "Asking placement for a free playback producer failed");
            return false;
        }
        return PreemptVictimLocked(job, now, imminent: false, excludeNode: node, origin: viewer) != null;
    }

    /// <summary>
    ///     Moves <paramref name="set"/>'s playhead to its oldest out-of-window waiter when it has no waiter inside the window
    ///     and its playhead was not set for <see cref="PlaybackEngineOptions.ImplicitSeekAfterSeconds"/>.
    /// </summary>
    private void ImplicitSeekLocked(PlaybackStreamSet set, double now)
    {
        if (now - set.PlayheadAt < _options.ImplicitSeekAfterSeconds) return;
        if (now - set.LastImplicitSeekAt < _options.ImplicitSeekMinIntervalSeconds && StillWaiting(set.ImplicitSeekWaiter)) return;
        SegmentWaiter? oldest = null;
        foreach (var state in set.States.Values)
        {
            foreach (var list in state.Waiters.Values)
            {
                foreach (var waiter in list)
                {
                    if (!ReferenceEquals(waiter.Set, set)) continue;
                    if (waiter.InWindow) return;                 // ordinary buffering: nothing to infer
                    if (waiter.Sequential) continue;             // buffer-ahead past the window: not a seek
                    if (oldest == null || waiter.RequestedAt < oldest.RequestedAt) oldest = waiter;
                }
            }
        }
        if (oldest == null) return;
        set.Playhead           = oldest.Rendition.Descriptor.StartOf(oldest.Index);
        set.PlayheadAt         = now;
        set.FreshStart         = true;
        set.LastImplicitSeekAt = now;
        set.ImplicitSeekWaiter = oldest;
        _counters.ImplicitSeeks++;
        ForgetPollsLocked(set);                                  // a seek — no answer before it is expected back (its waiters are its demand)
        foreach (var state in set.States.Values)
            foreach (var (n, list) in state.Waiters)
                foreach (var waiter in list)
                    if (ReferenceEquals(waiter.Set, set)) waiter.InWindow = CoversLocked(set, state, n, now);
    }

    private readonly record struct Candidate(PlaybackStreamSet Set, RenditionState Rendition, int Index, double Deadline, bool Urgent, bool InitOnly = false, bool LowPriority = false);

    /// <summary> Deadline of lower-rung encode-ahead: after everything else (it is the first preemption victim). </summary>
    private const double LowPriorityDeadline = double.MaxValue / 3;

    private List<Candidate> CollectCandidatesLocked(double now)
    {
        var candidates = new List<Candidate>();

        // Encode/remux ahead: the first Missing segment of each active rendition from the playhead to the window end.
        foreach (var set in _sets.Values)
        {
            if (set.Retired) continue;                             // a PATCH replaced it: it only answers requests
            var playhead = PredictedPlayheadLocked(set, now);
            var (_, high) = WindowLocked(set, now);
            foreach (var state in new[] { set.ActiveVideo, set.ActiveAudio })
            {
                if (state == null || state.AwaitingIndexUntil > now) continue;     // its index first
                var plan = state.Descriptor.Plan;
                // From the client's last request of this kind when it is past the playhead — after an ABR switch the client
                // asks for the new rung from its buffer's end, so encoding the new rung from the playhead would re-encode up
                // to its whole buffer (60–120 s) nobody fetched, at a deadline that cannot be preempted.
                var first = plan.SegmentAt(playhead);
                var requested = state.Descriptor.IsVideo ? set.LastVideoIndex : set.LastAudioIndex;
                if (requested > first) first = Math.Min(requested, plan.SegmentAt(high));
                for (var n = first; n <= plan.SegmentAt(high); n++)
                {
                    if (state.States[n] != SegmentState.Missing) continue;
                    if (state.IsBlocked(n, now) || (state.Descriptor.IsContinuous && CoveredByRunLocked(state, n)) || CoveredBySequentialLocked(state, n, now, set)) break;
                    candidates.Add(new Candidate(set, state, n, now + Math.Max(0, state.Descriptor.StartOf(n) - playhead), Urgent: false));
                    break;
                }
            }
        }

        // Optionally the rung just below each session's active one, at low priority, only while no transcode job waits for a
        // slot and a slot is free.
        var limits = _limits();
        if (limits.LowerRungAhead
            && !_jobs.Any(j => j.Status == JobStatus.Queued && j.IsTranscode)
            && _jobs.Count(j => j.Status == JobStatus.Running && j.IsTranscode && !j.Idle) < TranscodeSlotsLocked(limits))
        {
            foreach (var set in _sets.Values)
            {
                if (set.Retired || LowerRungLocked(set) is not { } lower || lower.AwaitingIndexUntil > now) continue;
                var playhead = PredictedPlayheadLocked(set, now);
                var (_, high) = WindowLocked(set, now);
                var plan = lower.Descriptor.Plan;
                for (var n = plan.SegmentAt(playhead); n <= plan.SegmentAt(high); n++)
                {
                    if (lower.States[n] != SegmentState.Missing) continue;
                    if (lower.IsBlocked(n, now)) break;
                    candidates.Add(new Candidate(set, lower, n, LowPriorityDeadline, Urgent: false, LowPriority: true));
                    break;
                }
            }
        }

        // Requests: every Missing segment someone waits for; an init nobody is producing.
        foreach (var state in _registry.All)
        {
            if (state.AwaitingIndexUntil > now) continue;                         // answered "preparing"
            foreach (var (n, waiters) in state.Waiters)
            {
                if (waiters.Count == 0) continue;
                if (state.States[n] == SegmentState.Claimed && state.Claims[n] is { IsTranscode: true } owner) TrySplitLocked(owner, n, now);
                if (state.States[n] != SegmentState.Missing || state.IsBlocked(n, now)) continue;
                if (state.Descriptor.IsContinuous && CoveredByRunLocked(state, n)) continue;
                if (CoveredBySequentialLocked(state, n, now, waiters.MinBy(w => w.Deadline)!.Set)) continue;   // a run reaches it first
                var first = waiters.MinBy(w => w.Deadline)!;
                // Only a request inside its session's window is urgent (a first chunk that may preempt); one outside
                // every window (buffer-ahead past it, a stale or storming request) waits at the lowest priority.
                candidates.Add(new Candidate(first.Set, state, n, first.Deadline, Urgent: first.InWindow));
            }
            if (state.InitWaiters.Count > 0 && !state.InitReady && state.Jobs.Count == 0)
            {
                var waiter = state.InitWaiters[0];
                var plan   = state.Descriptor.Plan;
                var at     = plan.SegmentAt(PredictedPlayheadLocked(waiter.Set, now));
                var n      = at;
                while (n < plan.Count && state.States[n] != SegmentState.Missing) n++;
                if (n >= plan.Count) n = at;
                if (state.IsBlocked(n, now)) continue;
                candidates.Add(new Candidate(waiter.Set, state, n, waiter.RequestedAt, Urgent: true, InitOnly: state.States[n] != SegmentState.Missing));
            }
        }
        return candidates;
    }

    /// <summary> Whether a continuous run of <paramref name="state"/> will reach segment <paramref name="n"/> soon. </summary>
    private bool CoveredByRunLocked(RenditionState state, int n)
    {
        foreach (var job in state.Jobs)
        {
            if (!job.Continuous || job.StopReason != null || job.DetachedOf(state)) continue;
            var next = job.NextOf(state);
            if (next <= n && state.Descriptor.StartOf(n) - state.Descriptor.StartOf(Math.Min(next, state.Count - 1)) <= _options.RunReachSeconds) return true;
        }
        return false;
    }

    /// <summary>
    ///     Whether a live sequential run of <paramref name="state"/> will produce Missing segment
    ///     <paramref name="n"/> (it lies in the run's range, at or past where it is, and a chunk started at <paramref name="n"/> would not
    ///     reach it sooner: <see cref="SplitBeatsRunLocked"/>) — a run claims such a segment as it passes it, so no chunk decodes the
    ///     lead a second time for it (a segment released by a failure, evicted, or behind a Ready gap the run passes through).
    /// </summary>
    private bool CoveredBySequentialLocked(RenditionState state, int n, double now, PlaybackStreamSet? asking)
    {
        if (state.Descriptor.IsContinuous) return false;
        foreach (var job in state.Jobs)
        {
            if (!job.Sequential || job.StopReason != null || job.Status == JobStatus.Finished || job.SplitAt is { } split && split <= n) continue;
            if (n < Math.Max(job.Work.Start, job.PrimaryNext) || n >= job.Work.End) continue;
            if (!SplitBeatsRunLocked(job, n, now, OwnSession(job, asking))) return true;
        }
        return false;
    }

    /// <summary> Whether <paramref name="asking"/> is <paramref name="run"/>'s own session (or unknown). </summary>
    private static bool OwnSession(PlaybackJob run, PlaybackStreamSet? asking)
        => asking == null || run.Origin == null || string.Equals(run.Origin.OwnerId, asking.OwnerId, StringComparison.Ordinal);

    /// <summary>
    ///     Whether a chunk started now at <paramref name="n"/> would reach it sooner than sequential run <paramref name="run"/>: the
    ///     chunk decodes from <paramref name="n"/>'s own seek point (a one-keyframe film: from the start again), the run finishes the
    ///     rest of its lead and encodes up to <paramref name="n"/>. Speeds: the run's measured decode speed (its progress reports), else
    ///     the lead it already decoded over its time; the encode speed its session measured, else the engine's average. Within
    ///     <see cref="PlaybackEngineOptions.RunReachSeconds"/> of the run, never; for another session's request beyond it, always: the
    ///     run stays with its own viewer instead of being drawn away to another one's position.
    /// </summary>
    private bool SplitBeatsRunLocked(PlaybackJob run, int n, double now, bool ownSession = true)
    {
        var plan = run.Work.Plan;
        var next = run.FirstSegmentAt == null ? run.Work.Start : Math.Min(run.PrimaryNext, plan.Count - 1);
        var ahead = plan.Boundaries[n] - plan.Boundaries[next];
        if (ahead <= _options.RunReachSeconds) return false;
        if (!ownSession) return true;
        if (DecodeSpeedLocked(run) is not { } decode) return true;            // unknown: a far waiter splits
        var encode = EncodeSpeedLocked(run);
        var leadLeft = run.FirstSegmentAt == null ? Math.Max(0, plan.Boundaries[run.Work.Start] - (run.DecodedTo ?? SeekPointOf(plan, run.Work.Start))) : 0;
        var byRun   = leadLeft / decode + ahead / encode;
        var byChunk = Math.Max(0, plan.Boundaries[n] - SeekPointOf(plan, n)) / decode;
        return byChunk + _options.ChunkSplitSeconds < byRun;
    }

    /// <summary>
    ///     How fast <paramref name="run"/>'s rung encodes (media seconds per wall second): its placement's expected speed
    ///     (the speed table of this rung on its device), else what its session measured, else the engine's average, else 2.
    /// </summary>
    private double EncodeSpeedLocked(PlaybackJob run)
        => Math.Max(0.1, run.Work.Placement is { ExpectedSpeed: > 0 } placed ? placed.ExpectedSpeed : run.Origin?.TranscodeSpeed ?? _counters.AverageTranscodeRate ?? 2.0);

    /// <summary> Where a chunk starting at <paramref name="k"/> begins decoding (playback time): its seek point, else its boundary. </summary>
    private static double SeekPointOf(SegmentPlan plan, int k) => plan.Boundaries[k] - FfmpegPlaybackArgs.DecodeLead(plan, k);

    /// <summary>
    ///     How fast <paramref name="job"/> decodes its source (media seconds per wall second): from its decode-progress
    ///     reports, else from the lead it decoded before its first segment; null when neither is known.
    /// </summary>
    private static double? DecodeSpeedLocked(PlaybackJob job)
    {
        if (job.DecodeRate is { } rate && rate > 0) return rate;
        if (job.FirstSegmentAt is { } first && first > job.StartedAt)
        {
            var lead = FfmpegPlaybackArgs.DecodeLead(job.Work.Plan, job.Work.Start);
            if (lead > FfmpegPlaybackArgs.MaxSeekPreroll) return lead / (first - job.StartedAt);
        }
        return null;
    }

    /// <summary>
    ///     Whether <paramref name="job"/> is still decoding a long lead before its first segment
    ///     (<see cref="PlaybackEngineOptions.SequentialLeadSeconds"/>): it is never preempted then — its decoded lead would be thrown away.
    /// </summary>
    private bool InLeadLocked(PlaybackJob job) => job.IsTranscode && job.FirstSegmentAt == null && LongLeadLocked(job);

    /// <summary>
    ///     Whether stopping producing sequential run <paramref name="job"/> costs no more than stopping an ordinary chunk — the lead
    ///     its restart decodes (from where it stands) is at most <see cref="PlaybackEngineOptions.SequentialLeadSeconds"/>.
    ///     A run further from its keyframe keeps its slot until it waits paced again (then it holds none: at most one window away):
    ///     every restart decodes its whole lead again — ≈ 100 CPU-s each for a 720p run 900 s into a one-keyframe film, and a rule
    ///     that only protected its viewer's buffer would let another session's chunks preempt it seven times in 200 s.
    /// </summary>
    private bool CheapRestartLocked(PlaybackJob job)
    {
        var plan = job.Work.Plan;
        var at = Math.Min(Math.Max(job.PrimaryNext, job.Work.Start), plan.Count - 1);
        return FfmpegPlaybackArgs.DecodeLead(plan, at) <= _options.SequentialLeadSeconds;
    }

    private void TryCreateJobLocked(Candidate candidate, double now)
    {
        var set   = candidate.Set;
        var state = candidate.Rendition;
        var n0    = candidate.Index;
        if (set.IsClosed || state.AwaitingIndexUntil > now) return;
        if (!candidate.InitOnly && (state.States[n0] != SegmentState.Missing || state.IsBlocked(n0, now))) return;
        if (candidate.InitOnly && state.Jobs.Count > 0) return;
        if (state.Descriptor.IsContinuous && !candidate.InitOnly && CoveredByRunLocked(state, n0)) return;
        if (!candidate.InitOnly && CoveredBySequentialLocked(state, n0, now, set)) return;
        if (_jobs.Count(j => j.Origin != null && j.Origin.OwnerId == set.OwnerId && j.Status != JobStatus.Finished) >= _options.MaxInFlightPerSession)
        {
            // The session's budget (over all its stream sets: PATCHes cannot multiply it) is full: an urgent request in its
            // window takes the place of its least urgent queued job (never a running one); anything else waits.
            var bumped = candidate.Urgent && candidate.Deadline < double.MaxValue / 8
                ? _jobs.Where(j => j.Origin != null && j.Origin.OwnerId == set.OwnerId && j.Status == JobStatus.Queued)
                       .Select(j => (Job: j, Deadline: JobDeadlineLocked(j, now)))
                       .Where(x => x.Deadline > candidate.Deadline)
                       .OrderByDescending(x => x.Deadline)
                       .Select(x => x.Job).FirstOrDefault()
                : null;
            if (bumped == null) return;
            DropQueuedLocked(bumped);
            if (state.States[n0] != SegmentState.Missing && !candidate.InitOnly) return;
        }

        var descriptor = state.Descriptor;
        var plan       = descriptor.Plan;
        var id         = ChunkWork.NewId();
        PlaybackJob job;
        if (descriptor.IsContinuous)
        {
            var work = new ChunkWork { Id = id, Primary = descriptor, Start = n0, End = plan.Count, ScratchDirectory = ScratchDirectory };
            job = new PlaybackJob { Id = id, Work = work, Primary = state, Origin = set, Urgent = candidate.Urgent, CreatedAt = now, PrimaryNext = n0 };
            if (!candidate.InitOnly)
            {
                state.TryClaim(n0, job);
                // One demux for the copied video and the session's audio — encoded to AAC or a copied AAC track — when both start here.
                if (set.ActiveAudio is { } audio && SingleDemuxes(descriptor, audio.Descriptor)
                    && audio.States[n0] == SegmentState.Missing && !audio.IsBlocked(n0, now) && !CoveredByRunLocked(audio, n0))
                {
                    audio.TryClaim(n0, job);
                    job.Secondary     = audio;
                    job.SecondaryNext = n0;
                    job.Work          = work with { Secondary = audio.Descriptor };
                    audio.Jobs.Add(job);
                }
            }
        }
        else
        {
            // A chunk starts at the first segment it must produce: on a copy boundary (a clean source keyframe) with a
            // no-preroll seek, inside a two-level copy segment with a keyframe seek plus a trim — so it never
            // re-encodes segments that are already Ready (encode-ahead resuming after a stop, a seek into a copy segment).
            // It ends on a copy boundary when it can, where the next chunk needs no decode preroll.
            var k     = n0;
            var first = !candidate.LowPriority && (candidate.Urgent || set.FreshStart);
            var cap   = first ? FirstChunkEnd(plan, n0) : LaterChunkEnd(plan, n0);
            // The plan producers seek by — with the index's seek points once a scan found them.
            var seekPlan = state.SeekPlan;
            // A start that decodes a long lead before its first frame (a one-keyframe film, GOPs of minutes) is a sequential run,
            // paced at the window end: the lead is decoded once, not once per chunk. It runs to the first boundary whose own lead
            // is short again (the one after the next keyframe), else the plan's end.
            // Lower-rung encode-ahead never is one (it yields its slot to anything; a run would hold a process to the end).
            var sequential = !candidate.LowPriority && !candidate.InitOnly && _options.SequentialLeadSeconds > 0
                             && FfmpegPlaybackArgs.DecodeLead(seekPlan, n0) > _options.SequentialLeadSeconds;
            // A request already waits for an earlier segment that decodes from the same keyframe (its run failed and waits for its
            // retry, or comes this tick): a run from there passes this one too — a second run here would decode the same lead again
            // (a waiter's retry and a run where the extrapolated playhead had moved: two 4K leads at a time).
            if (sequential && !candidate.InitOnly && EarlierWaitedLocked(state, seekPlan, n0)) return;
            if (sequential) cap = SequentialEndLocked(seekPlan, n0);
            // An encoder whose forced IDRs are not reliable (self-test), or a rung that already missed one, gets one segment
            // per chunk: a segment's first frame is always an IDR.
            if (state.SingleSegmentChunks || (descriptor.Transcode is { } rungSpec && EncoderTraits?.Invoke(rungSpec.Encoder) is { ForcedIdrReliable: false }))
            {
                cap = n0 + 1;
                sequential = false;
            }
            var end   = n0 + 1;
            if (!candidate.InitOnly && sequential)
            {
                // A run decodes through segments someone already has (it discards them) to the last Missing one
                // before another producer's claim — two runs each decoding the whole lead around a few cached segments cost one too many.
                for (var n = n0 + 1; n < cap && state.States[n] != SegmentState.Claimed; n++)
                    if (state.States[n] == SegmentState.Missing) end = n + 1;
            }
            else if (!candidate.InitOnly)
                while (end < cap && state.States[end] == SegmentState.Missing && !state.IsBlocked(end, now)) end++;
            if (first) set.FreshStart = false;
            double? preroll = FfmpegPlaybackArgs.PrerollSeek(seekPlan, k) && _seekPrerolls.TryGetValue(descriptor.Input.Version, out var learned) ? learned : null;
            // A run that would make one segment is a plain chunk (it would only wait paced after its last segment).
            var isRun = sequential && end - n0 > 1;
            var work = new ChunkWork { Id = id, Primary = descriptor, Start = k, End = end, ScratchDirectory = ScratchDirectory, SeekPreroll = preroll,
                                       SeekPlan = ReferenceEquals(seekPlan, descriptor.Plan) ? null : seekPlan, Sequential = isRun };
            job = new PlaybackJob { Id = id, Work = work, Primary = state, Origin = set, Urgent = !candidate.LowPriority && (candidate.Urgent || first), CreatedAt = now, PrimaryNext = k,
                                    LowPriority = candidate.LowPriority, Sequential = isRun, LastDemandAt = now };
            if (!candidate.InitOnly)
                for (var n = n0; n < end; n++) state.TryClaim(n, job);
        }
        job.InitOnly = candidate.InitOnly;
        state.Jobs.Add(job);
        _jobs.Add(job);
        _counters.JobsCreated++;
        // A job made for a request that waits on it is a quality the player asked for from its creation — MarkRequestLocked marks
        // only the jobs that exist when a request comes, so otherwise this one would be marked only at the next pass's interest check.
        // A client answered at the early mark that switched to another quality before that pass (a loaded host's starved tick) would
        // leave the run of the quality it had asked for unmarked: stopped as unneeded instead of kept by the lead grace and yielding.
        if (WaitedOnLocked(job) || (state.InitWaiters.Count > 0 && !state.InitReady)) job.Requested = true;
    }

    /// <summary>
    ///     A request waits for segment <paramref name="n"/>, claimed by a transcode chunk that is still far from it (a seek
    ///     inside the window while encode-ahead works on earlier segments): the chunk gives up its claims from
    ///     <paramref name="n"/> on and stops when it gets there, so a first chunk can start at <paramref name="n"/> now.
    /// </summary>
    private void TrySplitLocked(PlaybackJob owner, int n, double now)
    {
        if (owner.StopReason != null || owner.Status == JobStatus.Finished) return;
        var state = owner.Primary;
        if (owner.Status == JobStatus.Queued)
        {
            // Not started: shrink it when n is at least two segments past where it starts producing what it claimed.
            var firstClaim = Array.FindIndex(state.Claims, c => ReferenceEquals(c, owner));
            if (firstClaim < 0 || n < firstClaim + 2) return;
            for (var i = n; i < owner.Work.End; i++) state.Release(i, owner);
            owner.Work = owner.Work with { End = n };
            return;
        }
        if (n <= owner.PrimaryNext + 1) return;
        var ahead = state.Descriptor.StartOf(n) - state.Descriptor.StartOf(Math.Min(owner.PrimaryNext, state.Count - 1));
        // A sequential run produces for a waiter within its reach at once (it was only paced), where a chunk split off there
        // would decode the whole lead again. Further away it is split only when a chunk started there would reach the segment
        // sooner (SplitBeatsRunLocked: a chunk of a one-keyframe film decodes from the start again, while the run is at most one
        // encode away); otherwise it produces on to it (SequentialNeedsNowLocked).
        if (owner.Sequential)
        {
            var own = state.Waiters.TryGetValue(n, out var askers) && askers.All(w => OwnSession(owner, w.Set));
            if (!SplitBeatsRunLocked(owner, n, now, own)) return;
            for (var i = n; i < owner.Work.End; i++) state.Release(i, owner);
            owner.SplitAt = n;
            _counters.ChunksSplit++;
            return;
        }
        var produced = state.Descriptor.StartOf(Math.Min(owner.PrimaryNext, state.Count - 1)) - state.Descriptor.StartOf(owner.Work.Start);
        var rate = owner.Written + owner.Discarded > 0 && now > owner.StartedAt
            ? produced / (now - owner.StartedAt)
            : _counters.AverageTranscodeRate ?? 2.0;
        if (ahead / Math.Max(0.1, rate) <= _options.ChunkSplitSeconds) return;
        for (var i = n; i < owner.Work.End; i++) state.Release(i, owner);
        owner.SplitAt = n;
        _counters.ChunksSplit++;
    }

    /// <summary>
    ///     No transcode slot is free for an urgent job: stop the running encode-ahead chunk (never a first chunk or a
    ///     requested one) whose next deadline is latest, when it is at least <see cref="PlaybackEngineOptions.PreemptMarginSeconds"/>
    ///     later. Its finished segments stay; the rest is produced again later.
    /// </summary>
    private void TryPreemptLocked(PlaybackJob urgent, double now, List<PlaybackJob> cancel, bool imminent = false)
    {
        var victim = PreemptVictimLocked(urgent, now, imminent);
        if (victim == null) return;
        StopLocked(victim, "preempted", failure: false, cancel);
        if (OnNode(victim))
            _logger?.LogInformation("Playback chunk {Job} ({Key}, segments {Start}-{End}) on node {Node} is stopped: a chunk a viewer needs sooner takes its slot",
                                    victim.Id, victim.Primary.Key, victim.Work.Start, victim.Work.End, victim.Work.Placement!.Producer);
        urgent.PreemptionVictim = victim;
        if (!SameSession(victim, urgent) && urgent.Origin != null)
        {
            if (imminent) urgent.Origin.LastImminentPreemptionAt = now;
            else urgent.Origin.LastPreemptionAt = now;
        }
        urgent.PreemptionRequested = true;
        _counters.Preempted++;
    }

    /// <summary>
    ///     The running encode-ahead chunk <see cref="TryPreemptLocked"/> stops for <paramref name="urgent"/>, or null (a query: nothing
    ///     changes). Never one on node <paramref name="excludeNode"/> (when set): a chunk given up there is made elsewhere; never one being
    ///     given up (it is going anyway). <paramref name="origin"/>: the session the urgent chunk is made for, when not its own origin (the
    ///     replacement of a chunk given up is made for the viewer waiting on it).
    /// </summary>
    private PlaybackJob? PreemptVictimLocked(PlaybackJob urgent, double now, bool imminent, string? excludeNode = null, PlaybackStreamSet? origin = null)
    {
        var due = JobDeadlineLocked(urgent, now);
        var from = origin ?? urgent.Origin;
        // Another session's encode-ahead is stopped at most once per cooldown per stream set (a seeking client cannot
        // keep every other session's encode-ahead from running); its own encode-ahead always may be. An imminent
        // chunk (the one right after a first chunk) has its own budget, so a start's follow-up is not blocked by its first chunk.
        var last = from == null ? double.MinValue : imminent ? from.LastImminentPreemptionAt : from.LastPreemptionAt;
        var mayHitOthers = from == null || now - last >= PreemptCooldownSeconds;
        // Only a chunk whose slot this rung could use (a device of a capable producer) is worth stopping.
        var rendition = urgent.Primary.Descriptor;
        // A sequential run is a first chunk only until its first segment; then it is encode-ahead. No chunk is stopped while it
        // decodes a long lead (urgent or not: the restart decodes it all again), and a sequential run after it only when its restart
        // is as cheap as an ordinary chunk's (CheapRestartLocked) — a second viewer far into the same film, or another session's
        // buffering, never throws away a one-keyframe run. A run kept only by the lead grace (nobody fetches it) uses spare capacity
        // only: it is always a victim.
        return _jobs.Where(j => j.Status == JobStatus.Running && j.IsTranscode && (!j.Urgent || (j.Sequential && j.FirstSegmentAt != null) || j.GraceOnly) && j.StopReason == null
                                && (j.GraceOnly || (!InLeadLocked(j) && (!j.Sequential || CheapRestartLocked(j))))
                                && (mayHitOthers || (j.Origin != null && from != null && string.Equals(j.Origin.OwnerId, from.OwnerId, StringComparison.Ordinal)))
                                && FreesLocked(rendition, j) && !j.GiveUpRequested
                                && !ReferenceEquals(j, urgent) && (excludeNode == null || j.Work.Placement?.NodeId != excludeNode))
                    .Select(j => (Job: j, Deadline: JobDeadlineLocked(j, now)))
                    .Where(x => x.Deadline > due + _options.PreemptMarginSeconds)
                    .OrderByDescending(x => x.Deadline)
                    // Of the qualities a player left (no demand: equal deadlines), the cheapest goes first — it climbs back up.
                    .ThenBy(x => x.Job.GraceOnly ? x.Job.Primary.Descriptor.Transcode?.Bitrate ?? 0 : long.MaxValue)
                    .Select(x => x.Job).FirstOrDefault();
    }

    /// <summary>
    ///     Whether a request waits for a Missing segment before <paramref name="n0"/> that decodes from
    ///     the same seek point — its own run (now or after its retry delay) will pass <paramref name="n0"/>.
    /// </summary>
    private static bool EarlierWaitedLocked(RenditionState state, SegmentPlan plan, int n0)
    {
        var from = SeekPointOf(plan, n0);
        foreach (var (n, list) in state.Waiters)
            if (list.Count > 0 && n < n0 && state.States[n] == SegmentState.Missing && Math.Abs(SeekPointOf(plan, n) - from) < 1e-6) return true;
        return false;
    }

    /// <summary>
    ///     Where a sequential run from <paramref name="n0"/> ends — at the first boundary after it whose own lead
    ///     is at most <see cref="PlaybackEngineOptions.SequentialLeadSeconds"/> (just after the next index keyframe: from there 30 s chunks
    ///     decode little again), else at the plan's end (a one-keyframe film, the last GOP of a file).
    /// </summary>
    private int SequentialEndLocked(SegmentPlan plan, int n0)
    {
        for (var n = n0 + 1; n < plan.Count; n++)
            if (FfmpegPlaybackArgs.DecodeLead(plan, n) <= _options.SequentialLeadSeconds) return n;
        return plan.Count;
    }

    /// <summary>
    ///     First chunk after open/seek: one segment, or two when both fit in <see cref="PlaybackEngineOptions.FirstChunkMaxSeconds"/>.
    ///     It does not run on to the next copy boundary: a chunk may start anywhere (a keyframe seek plus a trim), and the first
    ///     segment arrives sooner.
    /// </summary>
    private int FirstChunkEnd(SegmentPlan plan, int n0)
    {
        var end = n0 + 1;
        if (end < plan.Count && plan.DurationOf(n0) + plan.DurationOf(end) <= _options.FirstChunkMaxSeconds) end++;
        return end;
    }

    /// <summary> Later chunks: about <see cref="PlaybackEngineOptions.LaterChunkSeconds"/>, ending on a chunk start. </summary>
    private int LaterChunkEnd(SegmentPlan plan, int n0)
    {
        var target = plan.Boundaries[n0] + _options.LaterChunkSeconds;
        var end    = n0 + 1;
        while (end < plan.Count && plan.Boundaries[end] < target - 1e-6) end++;
        while (end < plan.Count && !plan.ChunkStart[end]) end++;
        return end;
    }

    /******************************************************************
     *  Demand
     ******************************************************************/

    private double PredictedPlayheadLocked(PlaybackStreamSet set, double now)
    {
        if (set.ClientState != PlaybackClientState.Playing) return set.Playhead;
        var advanced = Math.Min(Math.Max(0, now - set.PlayheadAt), _options.MaxPlayheadExtrapolationSeconds);
        return Math.Min(set.Playhead + advanced, set.Plan.Duration);
    }

    private (double Low, double High) WindowLocked(PlaybackStreamSet set, double now)
    {
        var playhead = PredictedPlayheadLocked(set, now);
        return (playhead - _options.WindowBehindSeconds, playhead + _options.WindowAheadSeconds);
    }

    /// <summary> Whether segment <paramref name="n"/> of <paramref name="state"/> lies in <paramref name="set"/>'s window. </summary>
    private bool CoversLocked(PlaybackStreamSet set, RenditionState state, int n, double now, double extraAhead = 0)
    {
        var (low, high) = WindowLocked(set, now);
        return state.Descriptor.StartOf(n) <= high + extraAhead && state.Descriptor.EndOf(n) > low;
    }

    /// <summary> Whether <paramref name="set"/>'s window demands <paramref name="state"/> (a retired set's window demands nothing). </summary>
    private bool IsActive(PlaybackStreamSet set, RenditionState state)
        => !set.Retired && (ReferenceEquals(set.ActiveVideo, state) || ReferenceEquals(set.ActiveAudio, state));

    /// <summary>
    ///     The transcoded rung just below <paramref name="set"/>'s active video (the highest-bitrate rung cheaper than it; the
    ///     top rung when the Original copy is active), or null.
    /// </summary>
    private static RenditionState? LowerRungLocked(PlaybackStreamSet set)
    {
        if (set.ActiveVideo is not { } active) return null;
        var ceiling = active.Descriptor.Transcode?.Bitrate ?? long.MaxValue;
        RenditionState? best = null;
        foreach (var state in set.States.Values)
        {
            if (state.Descriptor.Transcode is not { } rung || ReferenceEquals(state, active) || rung.Bitrate >= ceiling) continue;
            if (best == null || rung.Bitrate > best.Descriptor.Transcode!.Bitrate) best = state;
        }
        return best;
    }

    /// <summary> Refcount of a segment: waiters plus the windows of sessions fetching that rendition. </summary>
    internal int DemandLocked(RenditionState state, int n, double now)
    {
        var count = state.Waiters.TryGetValue(n, out var list) ? list.Count : 0;
        foreach (var set in _sets.Values)
            if (IsActive(set, state) && CoversLocked(set, state, n, now)) count++;
        return count;
    }

    /// <summary> Deadline of a segment: the earliest waiter (in window) or the moment a session reaches it. </summary>
    private double SegmentDeadlineLocked(RenditionState state, int n, double now)
    {
        var deadline = double.MaxValue / 2;
        if (state.Waiters.TryGetValue(n, out var list))
            foreach (var waiter in list) deadline = Math.Min(deadline, waiter.Deadline);
        foreach (var set in _sets.Values)
        {
            if (!IsActive(set, state) || !CoversLocked(set, state, n, now)) continue;
            var playhead = PredictedPlayheadLocked(set, now);
            // Behind the playhead (kept for short rewinds): after everything ahead of it in the window.
            var due = state.Descriptor.EndOf(n) <= playhead
                ? now + _options.WindowAheadSeconds + (playhead - state.Descriptor.EndOf(n))
                : now + Math.Max(0, state.Descriptor.StartOf(n) - playhead);
            deadline = Math.Min(deadline, due);
        }
        return deadline;
    }

    private double JobDeadlineLocked(PlaybackJob job, double now)
    {
        if (job.LowPriority && job.Primary.InitWaiters.Count == 0 && !job.Primary.Waiters.Keys.Any(n => n >= job.PrimaryNext && n < job.Work.End)) return LowPriorityDeadline;
        var deadline = double.MaxValue / 2;
        if (job.Primary.InitWaiters.Count > 0) deadline = Math.Min(deadline, job.Primary.InitWaiters.Min(w => w.RequestedAt));
        if (job.Continuous)
        {
            if (job.PrimaryNext < job.Primary.Count) deadline = Math.Min(deadline, SegmentDeadlineLocked(job.Primary, job.PrimaryNext, now));
            if (job.Secondary != null && job.SecondaryNext < job.Secondary.Count) deadline = Math.Min(deadline, SegmentDeadlineLocked(job.Secondary, job.SecondaryNext, now));
            return deadline;
        }
        for (var n = job.PrimaryNext; n < job.Work.End; n++)
            if (ReferenceEquals(job.Primary.Claims[n], job)) deadline = Math.Min(deadline, SegmentDeadlineLocked(job.Primary, n, now));
        return deadline;
    }

    /// <summary>
    ///     A job is kept while any of its remaining segments has demand. A transcode chunk also while the
    ///     segment it produces next lies within <see cref="PlaybackEngineOptions.ChunkAheadSlackSeconds"/> past the window
    ///     of a session fetching its rung: encode-ahead started it at the window edge, so it finishes instead of churning.
    /// </summary>
    private bool HasInterestLocked(PlaybackJob job, double now)
    {
        // A rendition its client polls (answered 503, expected back within that answer's Retry-After) is demanded — never left,
        // never kept only by the grace.
        if (job.Continuous)
            return OutputInterestLocked(job, job.Primary, now, _options.RunAheadSlackSeconds)
                || (job.Secondary != null && OutputInterestLocked(job, job.Secondary, now, _options.RunAheadSlackSeconds)) || PolledLocked(job, now);
        if (!job.Sequential) return ChunkInterestLocked(job, now) || PolledLocked(job, now);
        var polled = PolledLocked(job, now);
        if (!job.Requested && (polled || WaitedOnLocked(job))) job.Requested = true;
        if (polled || ChunkInterestLocked(job, now))
        {
            job.LastDemandAt = now;
            job.GraceOnly    = false;
            return true;
        }
        if (!LeadGraceLocked(job, now)) return false;
        job.GraceOnly = true;
        if (!job.GraceCounted)
        {
            job.GraceCounted = true;
            _counters.LeadGraceKept++;
        }
        return true;
    }

    /// <summary>
    ///     Whether a sequential run nobody fetches any more is kept for <see cref="PlaybackEngineOptions.LeadGraceSeconds"/>
    ///     — its session is open, its playhead still near the run (from a window behind where it stands to a window and a run's reach
    ///     ahead of it: a seek elsewhere still stops it), and it was needed that recently. A player's quality step-down during the lead
    ///     decode would otherwise stop it, and coming back to the quality decode the whole lead again. Paced after its lead it holds no
    ///     producing slot (<see cref="PlaybackJob.Idle"/>).
    /// </summary>
    /// <remarks>
    ///     The range is measured from where the viewer is — its playhead lies between a window behind where the run started (a short
    ///     rewind) and a window and a run's reach past where the run stands (the run reaches the viewer's next request sooner than a new
    ///     lead would). Measured with both ends from where the run stands, the playing quality's run, which produces up to its viewer's
    ///     window end (a player's buffer and more: 60–130 s ahead of the playhead), would be "unneeded" the moment the player tried a
    ///     higher quality, and its lead decoded again when the player stepped back (a 4K one-keyframe film: 315–351 CPU-s per climb
    ///     attempt, the climb never completing). A run that started more than a window behind ahead of the playhead — a climb's own
    ///     run, started at the buffer's end — is still not kept when the player steps back: kept, its lead would decode on (≈ 240 CPU-s on
    ///     that film) for a climb the player has just given up. A seek more than a window behind the run's start, or past its reach, still
    ///     stops it.
    /// </remarks>
    private bool LeadGraceLocked(PlaybackJob job, double now)
    {
        // Only a quality the player asked for: a primed one it never fetched (it chose another at once) is not kept.
        if (!job.Requested || _options.LeadGraceSeconds <= 0 || now - job.LastDemandAt > _options.LeadGraceSeconds) return false;
        if (job.Origin is not { IsClosed: false, Retired: false } set || !_sets.ContainsKey(set.Id)) return false;
        var plan = job.Work.Plan;
        var started = plan.Boundaries[Math.Min(job.Work.Start, plan.Count - 1)];
        var at = plan.Boundaries[Math.Min(Math.Max(job.PrimaryNext, job.Work.Start), plan.Count - 1)];
        var playhead = PredictedPlayheadLocked(set, now);
        return playhead >= started - _options.WindowBehindSeconds && playhead <= at + _options.WindowAheadSeconds + _options.RunReachSeconds;
    }

    /// <summary>
    ///     A run kept only by the lead grace (<see cref="PlaybackJob.GraceOnly"/>: nobody fetches it) that is still decoding its lead is
    ///     stopped while a producer a viewer waits for runs on this host — speculative work never takes CPU from a first picture. Spare
    ///     capacity counted in transcode slots, not CPU, is not enough: a player's step-down during a far start into a one-keyframe
    ///     4K HEVC film would keep the left quality's lead decoding the same source beside the quality it then waited for, each at
    ///     about half speed — first picture 75 → 111 s, 426 → 667 CPU-s. Process suspension is not portable (SIGSTOP has no
    ///     Windows equivalent the runtime offers) and a lowered priority cannot be raised again without a privilege on macOS and Linux
    ///     (<see cref="Sessions.BatchPriorityController"/>), so the run is stopped; coming back to its quality decodes its lead again,
    ///     after the viewer has a picture. A grace run past its lead waits paced (no CPU) and is kept.
    /// </summary>
    private void YieldGraceLeadsLocked(List<PlaybackJob> cancel)
    {
        var now = Now;
        if (!_jobs.Any(j => WaitedProducerLocked(j, now))) return;
        foreach (var job in _jobs)
        {
            if (job is not { Status: JobStatus.Running, GraceOnly: true, StopReason: null } || !InLeadLocked(job) || job.Work.Placement is { Remote: true }) continue;
            StopLocked(job, "yields to a waited lead", failure: false, cancel);
            _counters.LeadGraceYielded++;
            _logger?.LogDebug("Playback run {Job} ({Key}), kept only by the lead grace, yields to a producer a viewer waits for", job.Id, job.Primary.Key);
        }
    }

    /// <summary>
    ///     Whether <paramref name="job"/> is a transcode producer on this host that a viewer waits for: it runs, has not written its
    ///     first segment, is not kept only by the grace, and is urgent (a first chunk or run after an open, a seek or a request) or a
    ///     request waits on one of its segments (or its client polls one, <see cref="PolledLocked"/>) — and it faces a long lead itself
    ///     (<see cref="InLeadLocked"/>). A chunk that writes its first segment within moments (another viewer's start of a title with
    ///     ordinary keyframes: 0.3 s) takes no lead's CPU long enough to be worth a lead someone will come back to (such a start
    ///     stopping a kept 4K lead made its viewer's climb take 43.3 s instead of 20.1 s).
    /// </summary>
    private bool WaitedProducerLocked(PlaybackJob job, double now)
        => job is { Status: JobStatus.Running, IsTranscode: true, StopReason: null, GraceOnly: false, FirstSegmentAt: null }
           && job.Work.Placement is not { Remote: true } && InLeadLocked(job) && (job.Urgent || WaitedOnLocked(job) || PolledLocked(job, now));

    /// <summary> Whether a request waits for a segment <paramref name="job"/> claimed. </summary>
    private static bool WaitedOnLocked(PlaybackJob job)
    {
        foreach (var (n, list) in job.Primary.Waiters)
            if (list.Count > 0 && n >= job.PrimaryNext && n < job.Work.End && ReferenceEquals(job.Primary.Claims[n], job)) return true;
        return false;
    }

    /// <summary>
    ///     Whether a client polls a segment <paramref name="job"/> is to make — it was answered <c>503</c> for it (or
    ///     for the rendition's init while that is not written) and is expected back within that answer's <c>Retry-After</c> and a slack, and
    ///     has not since asked for another rendition of the kind or seeked (<see cref="PlaybackStreamSet.Polls"/>). Such a rendition is not
    ///     one the viewer left: its producer is demanded, not kept only by the grace (nor its first victim).
    /// </summary>
    private bool PolledLocked(PlaybackJob job, double now)
    {
        var state = job.Primary;
        foreach (var set in _sets.Values)
        {
            if (set.Retired || set.Polls.Count == 0) continue;
            foreach (var ((key, n), window) in set.Polls)
            {
                if (!window.Expected || window.Until < now || !string.Equals(key, state.Key, StringComparison.Ordinal)) continue;
                if (n < 0 ? !state.InitReady : n < state.Count && ProducesLocked(job, n)) return true;
            }
        }
        return false;
    }

    /// <summary>
    ///     Whether <paramref name="job"/> is to make segment <paramref name="n"/> of its primary rendition: its claim,
    ///     or (a sequential run) a Missing one in its range at or past where it is, short of a split.
    /// </summary>
    private static bool ProducesLocked(PlaybackJob job, int n)
    {
        var state = job.Primary;
        if (n < Math.Max(job.Work.Start, job.PrimaryNext) || n >= job.Work.End || job.SplitAt is { } split && n >= split) return false;
        return state.States[n] switch
        {
            SegmentState.Claimed => ReferenceEquals(state.Claims[n], job),
            SegmentState.Missing => job.Sequential,
            _                    => false,
        };
    }

    /// <summary> A bounded chunk's interest (see <see cref="HasInterestLocked"/>). </summary>
    private bool ChunkInterestLocked(PlaybackJob job, double now)
    {
        if (!job.Primary.InitReady && job.Primary.InitWaiters.Count > 0) return true;
        if (job.LowPriority && LowerRungInterestLocked(job, now)) return true;
        var next = -1;
        for (var n = Math.Max(0, job.PrimaryNext); n < job.Work.End; n++)
        {
            if (!ReferenceEquals(job.Primary.Claims[n], job)) continue;
            if (DemandLocked(job.Primary, n, now) > 0) return true;
            if (next < 0) next = n;
        }
        if (next < 0 || _options.ChunkAheadSlackSeconds <= 0) return false;
        foreach (var set in _sets.Values)
            if (IsActive(set, job.Primary) && CoversLocked(set, job.Primary, next, now, _options.ChunkAheadSlackSeconds)) return true;
        return false;
    }

    /// <summary>
    ///     Whether lower-rung encode-ahead is still wanted: the option is on, its rendition is still the rung below some
    ///     session's active one, and its next segment lies in that session's window.
    /// </summary>
    private bool LowerRungInterestLocked(PlaybackJob job, double now)
    {
        if (!_limits().LowerRungAhead) return false;
        var next = Math.Max(job.PrimaryNext, job.Work.Start);
        if (next >= job.Primary.Count) return false;
        foreach (var set in _sets.Values)
            if (!set.Retired && ReferenceEquals(LowerRungLocked(set), job.Primary) && CoversLocked(set, job.Primary, next, now)) return true;
        return false;
    }

    /// <summary> Whether a continuous output's next segment is wanted (within <paramref name="slack"/> past a window end). </summary>
    private bool OutputInterestLocked(PlaybackJob job, RenditionState state, double now, double slack)
    {
        if (job.DetachedOf(state)) return false;
        if (!state.InitReady && state.InitWaiters.Count > 0) return true;
        var next = job.NextOf(state);
        if (next >= state.Count) return true;                     // finishing its last segment
        var start = state.Descriptor.StartOf(next);
        foreach (var (n, list) in state.Waiters)
            if (list.Count > 0 && n >= next && state.Descriptor.StartOf(n) - start <= _options.RunReachSeconds) return true;
        foreach (var set in _sets.Values)
            if (IsActive(set, state) && CoversLocked(set, state, next, now, slack)) return true;
        return false;
    }

    /// <summary>
    ///     Whether a paced run must produce its next segment now (no slack: it waits at the window end). While a waited-for
    ///     run is queued at the copy cap (<see cref="_copyContention"/>), only within
    ///     <see cref="PlaybackEngineOptions.CopyContentionAheadSeconds"/> of the playheads — a run whose own viewer waits always
    ///     produces (<see cref="OutputInterestLocked"/> answers waiters first).
    /// </summary>
    private bool NeedsNowLocked(PlaybackJob job, double now)
    {
        var slack = _copyContention && !job.IsTranscode ? Math.Min(0, _options.CopyContentionAheadSeconds - _options.WindowAheadSeconds) : 0;
        if (job.Sequential && SequentialWaitedForLocked(job, now)) return true;
        return OutputInterestLocked(job, job.Primary, now, slack) || (job.Secondary != null && OutputInterestLocked(job, job.Secondary, now, slack));
    }

    /// <summary>
    ///     Whether a request waits for a segment sequential run <paramref name="job"/> is to make — one it
    ///     claimed (a far request it was not split for: it is the faster producer), or a Missing one in its range it covers — however
    ///     far past its position: the paced run produces on to it.
    /// </summary>
    /// <remarks>
    ///     A segment its client polls (answered, expected back) counts like one a request waits for — the run
    ///     produces on to it between the client's retries instead of pausing in each gap.
    /// </remarks>
    private bool SequentialWaitedForLocked(PlaybackJob job, double now)
    {
        var state = job.Primary;
        foreach (var (n, list) in state.Waiters)
        {
            if (list.Count == 0 || n < job.PrimaryNext || n >= job.Work.End) continue;
            if (state.States[n] == SegmentState.Claimed && ReferenceEquals(state.Claims[n], job)) return true;
            if (state.States[n] == SegmentState.Missing && !SplitBeatsRunLocked(job, n, now, list.All(w => OwnSession(job, w.Set)))) return true;
        }
        return PolledLocked(job, now);
    }

    /// <summary> Whether a request waits for a segment this job is to produce (within its reach). </summary>
    private bool WaitedForLocked(PlaybackJob job)
        => WaitedForLocked(job, job.Primary) || (job.Secondary != null && WaitedForLocked(job, job.Secondary));

    private bool WaitedForLocked(PlaybackJob job, RenditionState state)
    {
        if (job.DetachedOf(state)) return false;
        if (!state.InitReady && state.InitWaiters.Count > 0) return true;
        var next = job.NextOf(state);
        if (next >= state.Count) return false;
        var start = state.Descriptor.StartOf(next);
        foreach (var (n, list) in state.Waiters)
            if (list.Count > 0 && n >= next && state.Descriptor.StartOf(n) - start <= _options.RunReachSeconds) return true;
        return false;
    }
}
