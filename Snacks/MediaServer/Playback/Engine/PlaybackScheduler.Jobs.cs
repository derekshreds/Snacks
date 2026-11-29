using System.Diagnostics;
using Snacks.MediaServer.Playback.Ffmpeg;
using Snacks.MediaServer.Playback.Fmp4;
using Snacks.MediaServer.Playback.Planning;

namespace Snacks.MediaServer.Playback.Engine;

// Part of PlaybackScheduler: running jobs — their lifecycle and outcomes, and the sinks their outputs write through.
internal sealed partial class PlaybackScheduler
{
    /******************************************************************
     *  Job lifecycle
     ******************************************************************/

    private double DeviceIntegralLocked(string device, double now, int delta)
    {
        _deviceLoad.TryGetValue(device, out var load);
        var integral = load.Integral + load.Running * Math.Max(0, now - load.Since);
        _deviceLoad[device] = (Math.Max(0, load.Running + delta), now, integral);
        return integral;
    }

    /// <summary>
    ///     The device a transcode job shares (its load integral): the placement's (<c>{node}/{device}</c> for a node, so local and
    ///     remote chunks never pollute each other's sharing), else this host's encode device.
    /// </summary>
    private static string DeviceKeyOf(PlaybackJob job, VideoTranscodeSpec encoding)
        => job.Work.Placement?.DeviceKey ?? Encoders.PlaybackEncoderRegistry.DeviceOf(encoding.Encoder);

    private void StartLocked(PlaybackJob job, double now)
    {
        job.Status         = JobStatus.Running;
        job.StartedAt      = now;
        job.LastProgressAt = now;
        job.PreemptionVictim = null;                       // its preemption is over
        if (job.Primary.Descriptor.Transcode is { } encoding)
            job.DeviceLoadAtStart = DeviceIntegralLocked(DeviceKeyOf(job, encoding), now, +1);
        var primary   = new JobSink(this, job, job.Primary);
        var secondary = job.Secondary == null ? null : new JobSink(this, job, job.Secondary);
        _counters.JobStarted(job.IsTranscode);
        // Counted when it starts as one (a start placed on a node, or cut to one segment, is an ordinary chunk).
        if (job.Sequential) _counters.SequentialRuns++;
        RestartLeadSpeedsLocked(job);                             // another lead now shares this host's CPU
        job.Execution = Task.Run(() => RunJobAsync(job, primary, secondary));
    }

    /// <summary>
    ///     <paramref name="changed"/>, a long-lead decode on this host, starts or ends its lead — the speed every other lead decoding
    ///     here measures (<see cref="PlaybackJob.DecodeSamples"/>) restarts from its latest report, so its estimate follows its new
    ///     share of the CPU within a report or two (with a plain 10 s window, the other's estimate measured 8.6 s long after one of
    ///     two leads of a 4K source ended). The restarted window is measured before it is used — until it spans half a second the
    ///     lead has no speed (its requests are answered "preparing" without a number): an estimate from the old share's speed
    ///     measured 12 s long right after the other lead ended.
    /// </summary>
    private void RestartLeadSpeedsLocked(PlaybackJob changed)
    {
        if (!changed.IsTranscode || changed.Work.Placement is { Remote: true } || !LongLeadLocked(changed)) return;
        foreach (var job in _jobs)
        {
            if (ReferenceEquals(job, changed) || job.Status != JobStatus.Running || job.FirstSegmentAt != null || job.Work.Placement is { Remote: true }) continue;
            var samples = job.DecodeSamples;
            while (samples.Count > 1) samples.Dequeue();
            if (job.DecodedTo == null) continue;                    // nothing measured yet: its first window is its own
            job.DecodeRestarted = true;                             // no estimate from the old share (a split still weighs it)
        }
    }

    private async Task RunJobAsync(PlaybackJob job, JobSink primary, JobSink? secondary)
    {
        ChunkOutcome outcome;
        try
        {
            outcome = await _executor.ExecuteAsync(job.Work, primary, secondary, job.Cancellation.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            outcome = ChunkOutcome.Failure(ex.GetType().Name + ": " + ex.Message, 0);
        }
        FinishJob(job, outcome);
    }

    private void FinishJob(PlaybackJob job, ChunkOutcome outcome)
    {
        PlaybackInput? changed = null;
        string? suspectEncoder = null;
        var cancel = new List<PlaybackJob>();
        (VideoTranscodeSpec Rung, string? Source, double Speed, double Sharing, string? Producer)? sample = null;
        (RenditionState State, Func<CancellationToken, Task<Keyframes.KeyframeIndex?>> Scan)? indexScan = null;
        var placement = job.Work.Placement;
        lock (_gate)
        {
            var now = Now;
            // The slot is free again before the next tick looks (its ledger row goes now, under the lock).
            if (placement != null)
            {
                try { Placement?.Release(placement); }
                catch (Exception ex) { _logger?.LogWarning(ex, "Releasing playback chunk {Job}'s slot failed", job.Id); }
            }
            // The device's mean sharing over this job's life (itself included).
            double? sharedBy = null;
            if (job.StartedAt > 0 && job.Status == JobStatus.Running && job.Primary.Descriptor.Transcode is { } encoding)
            {
                var integral = DeviceIntegralLocked(DeviceKeyOf(job, encoding), now, -1);
                if (now > job.StartedAt) sharedBy = Math.Max(1, (integral - job.DeviceLoadAtStart) / (now - job.StartedAt));
            }
            var leadEnded = job.StartedAt > 0 && job.Status == JobStatus.Running && job.FirstSegmentAt == null;
            job.Status = JobStatus.Finished;
            _jobs.Remove(job);
            if (leadEnded) RestartLeadSpeedsLocked(job);           // its lead no longer shares this host's CPU
            if (job.PendingInit is { } unconfirmed && !job.Primary.InitReady)
            {
                // An init no segment of this chunk was written against (it found no frame) is not kept.
                try { File.Delete(unconfirmed.Path); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* produced again over it */ }
                Cache.Forget(unconfirmed.Path);
                job.PendingInit = null;
            }
            var releasedPrimary   = ReleaseAllLocked(job, job.Primary);
            var releasedSecondary = job.Secondary == null ? [] : ReleaseAllLocked(job, job.Secondary);
            job.Primary.Jobs.Remove(job);
            job.Secondary?.Jobs.Remove(job);

            if (outcome.Kind == ChunkOutcomeKind.Unavailable)
            {
                // The rendition's burn-in subtitle cannot be burned in — retrying cannot help, so nothing of it is produced
                // any more and its requests answer Unavailable (422) instead of 503 forever.
                foreach (var state in new[] { job.Primary, job.Secondary })
                {
                    if (state == null) continue;
                    state.LastError   = outcome.Error ?? "the burn-in subtitle cannot be burned in";
                    state.BrokenUntil = double.MaxValue;
                    state.Unavailable = true;
                    foreach (var key in state.Waiters.Keys.ToList()) state.Complete(key, SegmentWaitOutcome.Failed, state.LastError);
                    if (!state.InitReady) state.CompleteInit(SegmentWaitOutcome.Failed, state.LastError);
                }
                // The rendition's other jobs go with it — else a queued encode-ahead chunk (it waited for the first chunk's first
                // segment) would start on the next tick and run once more for a rendition that cannot be produced.
                foreach (var other in _jobs.Where(j => ReferenceEquals(j.Primary, job.Primary) || (job.Secondary != null && ReferenceEquals(j.Secondary, job.Secondary))).ToList())
                {
                    if (other.Status == JobStatus.Queued) DropQueuedLocked(other);
                    else if (other.StopReason == null) StopLocked(other, "unavailable", failure: false, cancel);
                }
                _counters.JobsFailed++;
                _logger?.LogWarning("Playback rendition {Key} cannot be produced: {Error}", job.Primary.Key, outcome.Error);
                _registry.RemoveIfUnused(job.Primary);
                if (job.Secondary != null) _registry.RemoveIfUnused(job.Secondary);
            }
            else if (outcome.Kind == ChunkOutcomeKind.SourceChanged)
            {
                // The file on disk is not this rendition's version: nothing of it can be produced any more. Its requests
                // fail now; the session layer ends the sessions reading the file (source_changed).
                changed = job.Work.Primary.Input;
                foreach (var state in new[] { job.Primary, job.Secondary })
                {
                    if (state == null) continue;
                    state.LastError   = outcome.Error ?? "the source changed";
                    state.BrokenUntil = double.MaxValue;
                    foreach (var key in state.Waiters.Keys.ToList()) state.Complete(key, SegmentWaitOutcome.Failed, state.LastError);
                    if (!state.InitReady) state.CompleteInit(SegmentWaitOutcome.Failed, state.LastError);
                }
                _counters.JobsFailed++;
                _logger?.LogWarning("Playback job {Job} ({Kind} {Key}) did not start: {Error}", job.Id, job.Primary.Descriptor.Kind, job.Primary.Key, outcome.Error);
                _registry.RemoveIfUnused(job.Primary);
                if (job.Secondary != null) _registry.RemoveIfUnused(job.Secondary);
            }
            else
            {
                var purposeful = job.StopReason != null && !job.StopIsFailure;
                var shortRun   = outcome.Kind == ChunkOutcomeKind.Completed && (releasedPrimary.Count > 0 || releasedSecondary.Count > 0);
                var failed     = !purposeful && (job.StopIsFailure || outcome.Kind == ChunkOutcomeKind.Failed || shortRun);
                // A fixed-plan preroll seek that started past its first segment is a preroll lesson (escalated below), never a
                // sign that forced IDRs miss — the rung keeps its chunk length and its encoder is not re-tested, also when the
                // preroll can grow no more.
                var prerollMiss = job.IsTranscode && FfmpegPlaybackArgs.PrerollSeek(job.Work.Plan, job.Work.Start)
                                  && outcome.Issues.Any(i => i.LateStart && i.Segment == job.Work.Start);
                if (failed && !prerollMiss && job.IsTranscode && job.Work.End - job.Work.Start > 1 && job.StopReason == null
                    && outcome.Issues.Any(i => i.Kind == SplitterIssueKind.MissingSyncSample))
                {
                    if (placement is { Remote: true })
                    {
                        // A node's producer missed a forced IDR — that (node, signature) gets 1-segment chunks on this master; the
                        // rung, this host's encoder and the node's own self-test are not touched.
                        try { Placement?.Downgrade(placement); }
                        catch (Exception ex) { _logger?.LogDebug(ex, "Downgrading a playback producer failed"); }
                    }
                    else
                    {
                        // A forced IDR did not land on its boundary: this rung's chunks cover one segment from now on, and its
                        // encoder is self-tested (forcedIdrReliable).
                        job.Primary.SingleSegmentChunks = true;
                        if (job.Primary.Descriptor.Transcode is { } suspect) suspectEncoder = suspect.Encoder;
                    }
                }
                if (failed && !prerollMiss && placement is { Remote: true } && (outcome.RetryElsewhere || job.StopIsFailure)
                    && RetryElsewhereLocked(job, releasedPrimary))
                {
                    // The node failed, not the segments (it stopped answering, stalled, stopped the chunk or
                    // refused it). Its unfinished segments are Missing again and produced elsewhere at once — preferring this host
                    // — with no failure counted against them; the segments it delivered stay Ready, and the session goes on.
                    failed = false;
                    _counters.JobsStopped++;
                    _counters.ChunksRequeued++;
                    // Stopped by this scheduler's stall check, the executor reports "stopped" and learned nothing —
                    // the node is the one that went silent.
                    if (job.StopIsFailure && !outcome.RetryElsewhere)
                    {
                        try { Placement?.Failed(placement); }
                        catch (Exception ex) { _logger?.LogDebug(ex, "Reporting a stalled playback node failed"); }
                    }
                    // Stopped by the stall check, the line says which allowance it applied.
                    _logger?.LogInformation("Playback chunk {Job} ({Key}, segments {Start}-{End}) on node {Node} failed ({Error}); its missing segments are produced elsewhere",
                                            job.Id, job.Primary.Key, job.Work.Start, job.Work.End, placement.Producer, outcome.Error ?? job.StallMessage ?? job.StopReason);
                }
                else if (failed && HealIncompatibleInitLocked(job, outcome))
                {
                    // A cached init no producer matches any more, of a rendition nobody was served from, was dropped: the
                    // chunk runs again at once and writes the init anew (once per rendition).
                    failed = false;
                    _counters.JobsStopped++;
                }
                else if (failed && EscalatePrerollLocked(job, outcome))
                {
                    // A late start is a lesson, not a failure: the chunk runs again at once with a longer preroll (different
                    // arguments), and no failure is counted against the segment.
                    failed = false;
                    _counters.JobsStopped++;
                }
                else if (failed && AwaitIndexLocked(job, now, cancel) is { } scan)
                {
                    // A fixed plan without an index found no frame to start from (keyframes farther apart
                    // than any preroll: a one-keyframe recording before its packet scan). Not a failure either: the rendition waits for
                    // the file's index (its requests answer "preparing"), then seeks by it.
                    failed = false;
                    _counters.JobsStopped++;
                    indexScan = (job.Primary, scan);
                }
                else if (failed)
                {
                    var error = job.StopIsFailure
                        ? job.StallMessage ?? FormattableString.Invariant($"stalled: no output for {_options.StallTimeout.TotalSeconds:0} s")
                        : outcome.Error ?? "the producer ended before writing its segments";
                    var at = releasedPrimary.Count > 0 ? releasedPrimary.Min() : Math.Min(job.PrimaryNext, job.Primary.Count - 1);
                    RecordFailureLocked(job.Primary, at, error, now);
                    if (job.Secondary != null && releasedSecondary.Count > 0) RecordFailureLocked(job.Secondary, releasedSecondary.Min(), error, now);
                    _counters.JobsFailed++;
                    _logger?.LogWarning("Playback job {Job} ({Kind} {Key}, segments {Start}-{End}) failed: {Error} {Stderr}",
                        job.Id, job.Primary.Descriptor.Kind, job.Primary.Key, job.Work.Start, job.Work.End, error,
                        outcome.StandardError.Length > 400 ? outcome.StandardError[^400..] : outcome.StandardError);
                }
                else if (outcome.Kind == ChunkOutcomeKind.Stopped || job.StopReason != null) _counters.JobsStopped++;
                else _counters.JobsCompleted++;
                // A sequential run's wall time is mostly paced waiting, and a long lead's mostly decoding frames it drops:
                // neither measures the encoder, so neither feeds the speed tables admission reads.
                if (job.IsTranscode && job.Status == JobStatus.Finished && job.StartedAt > 0 && !job.Sequential && !LongLeadLocked(job))
                {
                    _counters.RecordTranscodeJob(now - job.StartedAt);
                    var media = job.Primary.Descriptor.StartOf(Math.Min(job.PrimaryNext, job.Primary.Count - 1)) - job.Primary.Descriptor.StartOf(job.Work.Start);
                    if (job.Written > 0 && now > job.StartedAt && media > 0)
                    {
                        _counters.RecordTranscodeRate(media / (now - job.StartedAt));
                        // Admission's speed table learns from chunks that wrote at least two segments, normalized by the mean
                        // number of chunks that shared its device over its life. Urgent chunks — the first after an open or seek,
                        // mostly process start and a trim preroll — are left out of the table, and the sharing is time-weighted
                        // (a count taken at the finish would record a chunk that ran alone as shared).
                        if (job.Written >= 2 && job.Primary.Descriptor.Transcode is { } rung)
                        {
                            job.Origin?.RecordTranscodeSpeed(media / (now - job.StartedAt));
                            if (!job.Urgent && sharedBy is { } mean)
                                sample = (placement?.Remote == true ? rung with { Encoder = placement.Encoder } : rung, job.Origin?.SourceClass,
                                          media / (now - job.StartedAt), mean, placement?.ProducerId);
                        }
                    }
                }
                _registry.RemoveIfUnused(job.Primary);
                if (job.Secondary != null) _registry.RemoveIfUnused(job.Secondary);
            }
        }
        job.Cancellation.Dispose();
        CancelAll(cancel);
        if (indexScan is { } wanted) _ = ScanIndexAsync(wanted.State, wanted.Scan);
        if (changed != null)
        {
            try { SourceChanged?.Invoke(changed); }
            catch (Exception ex) { _logger?.LogWarning(ex, "A playback source-change subscriber threw"); }
        }
        try
        {
            if (suspectEncoder != null) EncoderSuspect?.Invoke(suspectEncoder);
            if (sample is { } s) ChunkSpeed?.Invoke(s.Rung, s.Source, s.Speed, s.Sharing, s.Producer);
        }
        catch (Exception ex) { _logger?.LogDebug(ex, "A playback encoder hook threw"); }
        Wake();
    }

    /// <summary>
    ///     Whether <paramref name="job"/>'s start decoded a lead long enough to make it a sequential run
    ///     (<see cref="PlaybackEngineOptions.SequentialLeadSeconds"/>, also when it ran as a bounded chunk on a node).
    /// </summary>
    private bool LongLeadLocked(PlaybackJob job)
    {
        if (!job.IsTranscode) return false;
        var threshold = _options.SequentialLeadSeconds > 0 ? _options.SequentialLeadSeconds : FfmpegPlaybackArgs.MaxSeekPreroll;
        return FfmpegPlaybackArgs.DecodeLead(job.Work.Plan, job.Work.Start) > threshold;
    }

    /// <summary>
    ///     A transcode chunk of a fixed plan without seek points (no keyframe index yet) that wrote nothing
    ///     and could not be helped by a longer preroll: its rendition asks for the file's index once (the session layer's packet scan)
    ///     and waits for it — at most <see cref="PlaybackEngineOptions.IndexWaitTimeout"/> — instead of starting producer after producer
    ///     (81 in 394 s measured) that can never find a keyframe. Returns the scan to start (off the lock), or null.
    /// </summary>
    private Func<CancellationToken, Task<Keyframes.KeyframeIndex?>>? AwaitIndexLocked(PlaybackJob job, double now, List<PlaybackJob> cancel)
    {
        var state = job.Primary;
        if (!job.IsTranscode || job.StopReason != null || job.Written > 0 || state.IndexAsked || state.IndexScan is not { } scan) return null;
        if (!FfmpegPlaybackArgs.PrerollSeek(job.Work.Plan, job.Work.Start) || state.SeekPlan.SeekFrom != null) return null;
        state.IndexAsked = true;
        state.AwaitingIndexUntil = now + _options.IndexWaitTimeout.TotalSeconds;
        _retryHorizon = Math.Max(_retryHorizon, state.AwaitingIndexUntil + _options.TickInterval.TotalSeconds);
        _counters.IndexScans++;
        // Its waiting requests — the init's too — go on waiting, not answered at once (that would slow the start): a scan that ends
        // within their hold has them answered 200 as soon as their producer writes; one still reading at a request's early mark
        // answers it "preparing" with the index wait's Retry-After (PreparingLocked: the index wait prepares).
        // Its other chunks seek the same way: a queued one (encode-ahead behind the first chunk) is dropped, a running one stopped.
        foreach (var other in _jobs.Where(j => !ReferenceEquals(j, job) && ReferenceEquals(j.Primary, state)).ToList())
        {
            if (other.Status == JobStatus.Queued) DropQueuedLocked(other);
            else if (other.StopReason == null) StopLocked(other, "awaiting index", failure: false, cancel);
        }
        _logger?.LogInformation("Playback rendition {Key}: no frame found from a {Preroll} s preroll at segment {Segment}; reading the file's keyframe index first",
                                state.Key, job.Work.SeekPreroll ?? FfmpegPlaybackArgs.FixedSeekPreroll, job.Work.Start);
        return scan;
    }


    /// <summary>
    ///     Runs <paramref name="state"/>'s index scan (off the lock) and gives its seek points to the
    ///     rendition — same boundaries, so the same key, playlist and cached segments — or, when there is none, lets it produce without.
    /// </summary>
    private async Task ScanIndexAsync(RenditionState state, Func<CancellationToken, Task<Keyframes.KeyframeIndex?>> scan)
    {
        Keyframes.KeyframeIndex? index = null;
        try
        {
            index = await scan(_stopping.Token).WaitAsync(_options.IndexWaitTimeout, _stopping.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger?.LogInformation("Playback rendition {Key}: its keyframe index could not be read ({Error}); producing without it", state.Key, ex.GetType().Name);
        }
        lock (_gate)
        {
            state.AwaitingIndexUntil = 0;
            if (index != null && SegmentPlanner.WithIndex(state.SeekPlan, index) is { SeekFrom: not null } indexed)
            {
                state.SeekPlan = indexed;
                _logger?.LogInformation("Playback rendition {Key}: seeking by the file's keyframe index from now on", state.Key);
            }
        }
        Wake();
    }

    private static List<int> ReleaseAllLocked(PlaybackJob job, RenditionState state)
    {
        var released = new List<int>();
        for (var n = 0; n < state.Count; n++)
            if (state.Release(n, job)) released.Add(n);
        return released;
    }

    /// <summary>
    ///     A queued encode-ahead chunk whose segments a playing session needs within
    ///     <see cref="PlaybackEngineOptions.ImminentPreemptSeconds"/> (right after a start, a seek or a switch, or behind a failed
    ///     node) may stop another chunk whose segments are needed much later, like an urgent one — so a busy cluster's far-ahead
    ///     work never makes a viewer stall (without it a 100-stream ramp hits this priority inversion).
    /// </summary>
    private bool ImminentLocked(PlaybackJob job, double now)
        => _options.ImminentPreemptSeconds > 0 && !job.LowPriority && JobDeadlineLocked(job, now) - now <= _options.ImminentPreemptSeconds;

    /// <summary>
    ///     Whether a remote chunk whose producer failed may have its unfinished segments produced again at once without a
    ///     failure counted against them — at most <see cref="RemoteRetriesPerSegment"/> times per segment (a segment no node ever
    ///     delivers falls back to the ordinary failure bookkeeping, so no request waits for ever).
    /// </summary>
    private static bool RetryElsewhereLocked(PlaybackJob job, List<int> released)
    {
        var state = job.Primary;
        var at = released.Count > 0 ? released.Min() : Math.Min(job.PrimaryNext, state.Count - 1);
        if (at < 0 || at >= state.Count) return false;
        return ++state.RemoteRetries[at] <= RemoteRetriesPerSegment;
    }

    /// <summary>
    ///     A fixed-plan transcode chunk without a keyframe index whose first segment started past its boundary: its preroll
    ///     seek landed in the GOP before the boundary's (a timestamp-searched source with GOPs longer than the preroll), so
    ///     decoding began at the keyframe after the boundary and the segment was not written. The source's preroll doubles
    ///     (up to <see cref="FfmpegPlaybackArgs.MaxSeekPreroll"/>) for this and every later chunk; returns whether it did.
    /// </summary>
    private bool EscalatePrerollLocked(PlaybackJob job, ChunkOutcome outcome)
    {
        if (!job.IsTranscode || job.StopReason != null) return false;
        var plan = job.Work.Plan;
        if (!FfmpegPlaybackArgs.PrerollSeek(plan, job.Work.Start)) return false;
        if (!outcome.Issues.Any(i => i.LateStart && i.Segment == job.Work.Start)) return false;
        var used = job.Work.SeekPreroll ?? FfmpegPlaybackArgs.FixedSeekPreroll;
        if (FfmpegPlaybackArgs.NextSeekPreroll(used) is not { } next) return false;
        var version = job.Work.Primary.Input.Version;
        if (_seekPrerolls.Count >= 1024 && !_seekPrerolls.ContainsKey(version)) _seekPrerolls.Clear();
        if (!_seekPrerolls.TryGetValue(version, out var known) || known < next) _seekPrerolls[version] = next;
        _counters.SeekPrerollEscalations++;
        _logger?.LogInformation("Playback chunk {Job} ({Key}) started past segment {Segment}: seeking {Preroll} s ahead of fixed boundaries of this file from now on",
                                job.Id, job.Primary.Key, job.Work.Start, _seekPrerolls[version]);
        return true;
    }

    /// <summary>
    ///     A transcode chunk refused for an incompatible init (<see cref="SplitterIssueKind.InitIncompatible"/>) on a rendition
    ///     no client was served from: its cached init and segments came from a producer that no longer exists under this key
    ///     (an option or graph change the key did not name, an encoder whose init moved). They are deleted once and the
    ///     rendition is produced again — else every chunk would fail for good and the pinned rendition never evict.
    ///     Returns whether it healed. A per-segment-init rendition is never incompatible.
    /// </summary>
    private bool HealIncompatibleInitLocked(PlaybackJob job, ChunkOutcome outcome)
    {
        var state = job.Primary;
        if (!job.IsTranscode || job.StopReason != null || state.Served || state.InitHealed || state.Descriptor.PerSegmentInit) return false;
        if (!outcome.Issues.Any(i => i.Kind == SplitterIssueKind.InitIncompatible)) return false;
        state.InitHealed = true;
        foreach (var n in Cache.SegmentsOf(state.Key))
        {
            if (n < 0 || n >= state.Count || state.States[n] != SegmentState.Ready) continue;
            var path = Cache.SegmentPath(state.Key, n);
            try { File.Delete(path); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
            Cache.Forget(path);
            state.MarkMissing(n);
        }
        var init = Path.Combine(state.Directory, "init.mp4");
        try { File.Delete(init); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
        Cache.Forget(init);
        state.InitReady = false;
        state.InitTrack = null;
        _logger?.LogWarning("Playback rendition {Key}: its cached init matches no producer; dropped and produced again", state.Key);
        return true;
    }

    private void RecordFailureLocked(RenditionState state, int n, string error, double now)
    {
        if (n < 0 || n >= state.Count) return;
        state.LastError = error;
        // A rendition failing on several segments in a row has a broken source or encoder: stop trying all of it for a
        // cooldown instead of failing segment by segment.
        if (++state.ConsecutiveFailures >= 2 * Math.Max(1, _options.FailureLimit))
        {
            state.ConsecutiveFailures = 0;
            // Each consecutive pause without a produced segment doubles (to MaxFailureCooldown), so a
            // rendition that can never be made starts a bounded number of producers per hour, not 2 × FailureLimit per cooldown.
            var pause = Math.Min(_options.MaxFailureCooldown.TotalSeconds,
                                 _options.FailureCooldown.TotalSeconds * Math.Pow(2, Math.Min(16, state.BrokenEpisodes)));
            pause = Math.Max(pause, _options.FailureCooldown.TotalSeconds);
            state.BrokenEpisodes++;
            state.BrokenUntil = now + pause;
            state.NoEncoderUntil = 0;                              // a production failure, not a missing encoder
            _retryHorizon = Math.Max(_retryHorizon, state.BrokenUntil + _options.TickInterval.TotalSeconds);
            foreach (var key in state.Waiters.Keys.ToList()) state.Complete(key, SegmentWaitOutcome.Failed, error);
            if (!state.InitReady) state.CompleteInit(SegmentWaitOutcome.Failed, error);
            _logger?.LogWarning("Playback rendition {Key} keeps failing; paused for {Seconds} s: {Error}", state.Key, Math.Round(pause), error);
        }
        state.Failures[n]++;
        if (state.Failures[n] >= Math.Max(1, _options.FailureLimit))
        {
            state.Failures[n]    = 0;
            state.FailedUntil[n] = now + _options.FailureCooldown.TotalSeconds;
            state.Complete(n, SegmentWaitOutcome.Failed, error);
            if (!state.InitReady) state.CompleteInit(SegmentWaitOutcome.Failed, error);
            _retryHorizon = Math.Max(_retryHorizon, state.FailedUntil[n] + _options.TickInterval.TotalSeconds);
        }
        else
        {
            state.RetryNotBefore[n] = now + _options.RetryDelay.TotalSeconds * state.Failures[n];
            _retryHorizon = Math.Max(_retryHorizon, state.RetryNotBefore[n] + _options.TickInterval.TotalSeconds);
        }
    }

    private void DropQueuedLocked(PlaybackJob job)
    {
        job.Status = JobStatus.Finished;
        _jobs.Remove(job);
        ReleaseAllLocked(job, job.Primary);
        if (job.Secondary != null) ReleaseAllLocked(job, job.Secondary);
        job.Primary.Jobs.Remove(job);
        job.Secondary?.Jobs.Remove(job);
        _registry.RemoveIfUnused(job.Primary);
        if (job.Secondary != null) _registry.RemoveIfUnused(job.Secondary);
        _counters.JobsDropped++;
        job.Cancellation.Dispose();
    }

    private static void StopLocked(PlaybackJob job, string reason, bool failure, List<PlaybackJob> cancel)
    {
        job.StopReason    = reason;
        job.StopIsFailure = failure;
        cancel.Add(job);
    }

    private static void CancelAll(List<PlaybackJob> jobs)
    {
        foreach (var job in jobs)
        {
            try { job.Cancellation.Cancel(); }
            catch (ObjectDisposedException) { /* finished meanwhile */ }
        }
    }

    private static async Task WaitQuietlyAsync(List<Task> tasks, TimeSpan timeout)
    {
        if (tasks.Count == 0) return;
        try { await Task.WhenAll(tasks).WaitAsync(timeout).ConfigureAwait(false); }
        catch (TimeoutException) { /* the runner kills synchronously; it will finish */ }
        catch (Exception) { /* outcomes are recorded by FinishJob */ }
    }

    /******************************************************************
     *  Sink callbacks (one JobSink per job output)
     ******************************************************************/

    /// <summary> Records a written (or verified) init; returns whether the job should stop now (init-only work). </summary>
    internal bool OnInit(PlaybackJob job, RenditionState state, InitWriteOutcome outcome, Fmp4InitInfo info, string path, long bytes)
    {
        lock (_gate)
        {
            job.LastProgressAt = Now;
            if (outcome == InitWriteOutcome.Written && job.IsTranscode && !job.InitOnly && ReferenceEquals(state, job.Primary) && !state.Descriptor.PerSegmentInit
                && FfmpegPlaybackArgs.PrerollSeek(job.Work.Plan, job.Work.Start))
            {
                // A chunk that seeks a preroll without an index may find no frame at all — ffmpeg then writes its output header
                // anyway, an init of an encoder that never saw a frame ("No filtered frames … trying to initialize anyway"), which
                // no later chunk matches (every chunk would then fail "InitIncompatible"). It counts once the chunk has written a
                // segment against it, and is deleted when the chunk ends without one.
                job.PendingInit = (info.Track, path, bytes);
                return false;
            }
            if (outcome != InitWriteOutcome.Incompatible)
            {
                state.InitReady = true;
                state.InitTrack ??= info.Track;
                state.CompleteInit(SegmentWaitOutcome.Ready, null);
                if (outcome == InitWriteOutcome.Written) Cache.Record(path, bytes);
            }
            if (!job.InitOnly || job.StopReason != null) return false;
            job.StopReason = "init";
            return true;
        }
    }

    /// <summary>
    ///     A per-segment-init rendition's producer wrote <paramref name="init"/> (content hash <paramref name="hash"/>): the
    ///     first producer's init is the rendition's <c>init.mp4</c>; any other is kept as <c>init-{hash}.mp4</c> and the
    ///     job's segments are mapped to it. Never "incompatible": every producer may write segments.
    /// </summary>
    internal async ValueTask<InitWriteOutcome> WriteProducerInitAsync(PlaybackJob job, RenditionState state, DirectorySegmentSink files, byte[] init,
                                                                      Fmp4InitInfo info, string hash, CancellationToken cancellationToken)
    {
        string? primary;
        lock (_gate) primary = state.PrimaryInit;
        if (primary == null && File.Exists(files.InitPath))
        {
            // Known only from disk (the registry was reseeded): hash the stored init once.
            try { primary = ContentHash(await File.ReadAllBytesAsync(files.InitPath, cancellationToken).ConfigureAwait(false)); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { primary = null; }
            lock (_gate) state.PrimaryInit ??= primary;
        }
        // The primary is claimed under the lock before anything is written: else two producers that start together would both
        // see no primary and both rename init.mp4 (the last rename wins), and both map their segments to it — the loser's
        // segments served with the winner's init (a silent decode failure). Exactly one claims it; the other's init goes aside
        // under its hash. The sink's publish is compare-and-swap as well.
        bool claimed;
        lock (_gate)
        {
            state.PrimaryInit ??= hash;
            claimed = state.PrimaryInit == hash;
        }
        if (claimed)
        {
            var outcome = await files.WriteInitAsync(init, info, cancellationToken).ConfigureAwait(false);
            if (outcome != InitWriteOutcome.Incompatible)
            {
                lock (_gate) job.ProducerInit = null;
                if (OnInit(job, state, outcome, info, files.InitPath, init.Length)) StopFromSink(job);
                return outcome;
            }
            // init.mp4 is another producer's: learn its identity, and keep this one aside below.
            try
            {
                var disk = ContentHash(await File.ReadAllBytesAsync(files.InitPath, cancellationToken).ConfigureAwait(false));
                lock (_gate) state.PrimaryInit = disk;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* the segment mapping below still names ours */ }
        }
        var path = Cache.ProducerInitPath(state.Key, hash);
        if (!File.Exists(path))
        {
            await DirectorySegmentSink.WriteAtomicallyAsync(path, (stream, ct) => stream.WriteAsync(init, ct).AsTask(), cancellationToken).ConfigureAwait(false);
            Cache.Record(path, init.Length);
        }
        lock (_gate) job.ProducerInit = hash;
        if (OnInit(job, state, InitWriteOutcome.Identical, info, files.InitPath, 0)) StopFromSink(job);
        return InitWriteOutcome.Written;
    }

    /// <summary> The content hash of the init <paramref name="job"/>'s segments of <paramref name="state"/> need (its own, else <c>init.mp4</c>'s). </summary>
    internal string? ProducerHashOf(PlaybackJob job, RenditionState state)
    {
        lock (_gate) return job.ProducerInit ?? state.PrimaryInit;
    }

    /// <summary>
    ///     Whether an init declares <paramref name="rung"/> (an open rung): the codec family's sample entry, the declared
    ///     size, and the profile and level the rung's <c>CODECS</c> string pins (constraint flags may differ between encoders).
    /// </summary>
    internal static bool DeclaresRung(Fmp4InitInfo info, VideoTranscodeSpec rung)
    {
        if (info.Tracks.Count != 1) return false;
        var track = info.Tracks[0];
        if (track.Width != rung.Width || track.Height != rung.Height) return false;
        var declared = rung.Codec.Split('.');
        var actual = (track.Codec ?? "").Split('.');
        if (rung.VideoCodec == "hevc")
            return actual.Length >= 4 && actual[0] is "hvc1" or "hev1" && actual[1] == declared[1] && actual[3] == declared[3];
        return actual.Length >= 2 && actual[0] is "avc1" or "avc3" && actual[1].Length == 6 && declared[1].Length == 6
               && string.Equals(actual[1][..2], declared[1][..2], StringComparison.OrdinalIgnoreCase)
               && string.Equals(actual[1][4..], declared[1][4..], StringComparison.OrdinalIgnoreCase);
    }

    /// <summary> 16 lower-case hex characters of the SHA-256 of <paramref name="bytes"/> (a producer init's identity). </summary>
    internal static string ContentHash(byte[] bytes) => Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes))[..16];

    /// <summary>
    ///     The init of whichever producer wrote segment <paramref name="n"/> (<c>…/init/{n}.mp4</c>): waits for
    ///     the segment, then opens its producer's init (the rendition's <c>init.mp4</c> unless a per-segment-init rendition
    ///     recorded another).
    /// </summary>
    /// <remarks>
    ///     <para>The answer names segment <paramref name="n"/>'s producer (<see cref="PlaybackFileResult.Producer"/>) when known.</para>
    ///     <para>Until the segment is there, the init is answered exactly as the segment is — the same outcome,
    ///     <c>Retry-After</c>, reason and estimate (<see cref="PlaybackFileResult.AnsweredAs"/>): <c>preparing</c> at the early mark and at the
    ///     hold's end while its producer decodes a long lead, <c>busy</c> only while it is queued — the init of every open rung, which a
    ///     cluster lists before each segment, waits this way.</para>
    /// </remarks>
    public async Task<PlaybackFileResult> WaitForSegmentInitAsync(PlaybackStreamSet set, RenditionHandle handle, int n, CancellationToken cancellationToken)
    {
        string? label;
        using (var segment = await WaitForAsync(set, handle, n, cancellationToken).ConfigureAwait(false))
        {
            label = segment.Producer;
            if (segment.Outcome != SegmentWaitOutcome.Ready) return PlaybackFileResult.AnsweredAs(segment);
        }
        string? producer = null;
        lock (_gate)
        {
            if (set.States.TryGetValue(handle.Key, out var state) && state.Descriptor.PerSegmentInit) producer = state.SegmentInit[n];
        }
        if (producer == null)
        {
            var init = await WaitForAsync(set, handle, -1, cancellationToken).ConfigureAwait(false);
            return init.Outcome == SegmentWaitOutcome.Ready && init.Stream != null ? PlaybackFileResult.Ready(init.Stream, init.Track, label) : init;
        }
        var path = Cache.ProducerInitPath(handle.Key, producer);
        try
        {
            if (TryOpen(path) is { } stream)
            {
                Cache.Touch(path);
                return PlaybackFileResult.Ready(stream, null, label);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Every capacity answer opens its client's poll window — these two included.
            lock (_gate) return AnsweredLocked(set, handle.Key, handle.Descriptor.IsVideo, n,
                                               PlaybackFileResult.Failed("the producer init cannot be opened: " + ex.Message, _options.RetryAfter), Now);
        }
        // Evicted with its segment still Ready (an unexpected order): produce the segment again.
        lock (_gate)
        {
            if (set.States.TryGetValue(handle.Key, out var state)) state.MarkMissing(n);
            return AnsweredLocked(set, handle.Key, handle.Descriptor.IsVideo, n, PlaybackFileResult.Timeout(_options.RetryAfter), Now);
        }
    }

    /// <summary> Whether the job writes segment <paramref name="n"/> (its claim), or discards it (Ready, someone else's). </summary>
    internal bool BeginSegment(PlaybackJob job, RenditionState state, int n)
    {
        lock (_gate)
        {
            var now = Now;
            job.LastProgressAt = now;
            if (job.StopReason != null || job.DetachedOf(state)) return false;
            if (state.States[n] == SegmentState.Claimed && ReferenceEquals(state.Claims[n], job)) return job.Ingesting = true;
            // A sequential run makes a Missing segment it passes (released by a failure, evicted, or behind a
            // gap of cached ones) — it decodes it anyway — unless it was split off there.
            var passes = job.Continuous || (job.Sequential && n < job.Work.End && !(job.SplitAt is { } split && n >= split));
            return job.Ingesting = passes && !job.InitOnly && state.States[n] == SegmentState.Missing && !(state.FailedUntil[n] > now) && state.TryClaim(n, job);
        }
    }

    /// <summary> Undoes <see cref="BeginSegment"/> after a failed write. </summary>
    internal void AbortSegment(PlaybackJob job, RenditionState state, int n)
    {
        lock (_gate)
        {
            state.Release(n, job);
            job.Ingesting = false;
            job.DeliveredAt = Now;
        }
    }

    /// <summary> <paramref name="job"/>'s executor sent the work to its producer now (<see cref="ISegmentSink.Dispatched"/>). </summary>
    internal void OnDispatched(PlaybackJob job)
    {
        lock (_gate)
        {
            if (job.Status == JobStatus.Running && job.DispatchedAt == null) job.DispatchedAt = Now;
        }
    }

    /// <summary> Marks a written segment Ready; returns whether the job should stop (it reached someone else's segment). </summary>
    internal bool EndSegment(PlaybackJob job, RenditionState state, int n, string path, long bytes)
    {
        lock (_gate)
        {
            var now = Now;
            job.Ingesting = false;
            job.DeliveredAt = now;
            state.MarkReady(n);
            state.RemoteRetries[n] = 0;
            state.SegmentProducer[n] = job.Work.Placement?.Label ?? ChunkPlacement.LocalProducer;   // this engine wrote it
            if (state.Descriptor.PerSegmentInit) state.SegmentInit[n] = job.ProducerInit;
            if (job.IsTranscode)
            {
                var producer = PlaybackProducerKey.Of(job.Work.Placement, job.Work.Primary.Transcode?.Encoder);
                job.Origin?.CountProducer(producer);
                CountProducerLocked(producer);
            }
            if (job.PendingInit is { } pending && ReferenceEquals(state, job.Primary))
            {
                // Its first segment confirms the init it wrote.
                job.PendingInit = null;
                state.InitReady = true;
                state.InitTrack ??= pending.Track;
                state.CompleteInit(SegmentWaitOutcome.Ready, null);
                Cache.Record(pending.Path, pending.Bytes);
            }
            Cache.Record(path, bytes);
            if (Cache.IsOverLimit) _trimRequested = true;
            job.Written++;
            if (job.FirstSegmentAt == null)
            {
                job.FirstSegmentAt = now;
                // A start that first decoded a long lead measures the source, not this server: left out of
                // the first-segment average that admission's "can a new session start in time" estimate reads.
                if (!LongLeadLocked(job)) _counters.RecordFirstSegment(job.IsTranscode, now - job.StartedAt);
                if (job.IsTranscode && !job.Sequential && !LongLeadLocked(job)) RecordFirstSegmentLocked(job, now - job.StartedAt);
                RestartLeadSpeedsLocked(job);                     // its lead is over
            }
            _counters.SegmentsProduced++;
            return AdvanceLocked(job, state, n, now);
        }
    }

    /// <summary> Records a discarded segment; returns whether the job should stop. </summary>
    internal bool SkipSegment(PlaybackJob job, RenditionState state, int n)
    {
        lock (_gate)
        {
            job.Discarded++;
            if (job.IsTranscode && state.States[n] == SegmentState.Ready) _counters.TranscodeSegmentsDiscarded++;
            job.LastProgressAt = Now;
            job.DeliveredAt = job.LastProgressAt;
            return AdvanceLocked(job, state, n, Now);
        }
    }

    /// <summary> Moves an output past <paramref name="n"/>; a continuous output claims its next segment or detaches. </summary>
    private bool AdvanceLocked(PlaybackJob job, RenditionState state, int n, double now)
    {
        var primary = ReferenceEquals(state, job.Primary);
        if (primary) job.PrimaryNext = n + 1;
        else job.SecondaryNext = n + 1;
        if (!job.Continuous && job.SplitAt is { } splitAt && n + 1 >= splitAt && job.StopReason == null)
        {
            job.StopReason = "split";
            return true;
        }
        if (!job.Continuous || job.StopReason != null || job.DetachedOf(state)) return false;
        var next = n + 1;
        if (next >= job.Work.End || next >= state.Count) return false;
        if (state.States[next] == SegmentState.Claimed && ReferenceEquals(state.Claims[next], job)) return false;
        if (state.States[next] == SegmentState.Missing && !(state.FailedUntil[next] > now) && state.TryClaim(next, job)) return false;
        // The next segment is Ready or someone else's: this output is done (a run never overwrites another producer).
        if (primary) job.PrimaryDetached = true;
        else job.SecondaryDetached = true;
        if (!job.PrimaryDetached || (job.Secondary != null && !job.SecondaryDetached)) return false;
        job.StopReason = "joined";
        return true;
    }

    /// <summary>
    ///     Paces a continuous run: blocks (backpressure through the pipe pauses ffmpeg) while no session needs its next
    ///     segment yet. Returns when it is needed, or when the job is being stopped.
    /// </summary>
    internal async Task PaceAsync(PlaybackJob job, CancellationToken cancellationToken)
    {
        while (true)
        {
            Task wake;
            lock (_gate)
            {
                var now = Now;
                if (job.StopReason != null || NeedsNowLocked(job, now))
                {
                    if (job.BlockedInSink)
                    {
                        job.BlockedInSink  = false;
                        job.LastProgressAt = now;
                        IdleLocked(job, false);
                    }
                    return;
                }
                if (!job.BlockedInSink)
                {
                    job.BlockedInSink = true;
                    job.BlockedSince  = now;
                    IdleLocked(job, true);
                }
                wake = _wake.Task;
            }
            // No TimeoutException per 500 ms per paced run; a stop still ends the wait (and the run) at once.
            await wake.WaitAsync(TimeSpan.FromMilliseconds(500), cancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            cancellationToken.ThrowIfCancellationRequested();
        }
    }

    /// <summary>
    ///     A sequential transcode run paced in its sink is resident, not producing — as a paced copy run: it
    ///     takes no transcode slot (<see cref="PlaybackJob.Idle"/>; its local placement gives its slot back, <see cref="IChunkPlacement.Idle"/>)
    ///     until it produces again.
    /// </summary>
    private void IdleLocked(PlaybackJob job, bool idle)
    {
        if (!job.IsTranscode || !job.Sequential || job.Idle == idle) return;
        job.Idle = idle;
        if (job.Work.Placement is { Remote: false } placement)
        {
            try { Placement?.Idle(placement, idle); }
            catch (Exception ex) { _logger?.LogDebug(ex, "Marking playback chunk {Job}'s slot idle failed", job.Id); }
        }
        if (!idle) Wake();
    }

    /// <summary>
    ///     The producer of <paramref name="job"/> decoded its source to <paramref name="sourceSeconds"/>. Before
    ///     its first segment that is progress (the stall check reads <see cref="PlaybackJob.LastProgressAt"/>) and the speed its lead
    ///     decodes at (restart costs, a request's "ready in" estimate); after it, output is the progress.
    /// </summary>
    internal void OnDecodeProgress(PlaybackJob job, double sourceSeconds)
    {
        lock (_gate)
        {
            if (job.FirstSegmentAt != null || job.StopReason != null || job.Status != JobStatus.Running || !double.IsFinite(sourceSeconds)) return;
            var now = Now;
            var at = sourceSeconds - job.Work.Plan.Origin;
            if (job.DecodedTo is not { } before)
            {
                job.DecodeFirstAt       = now;
                job.DecodeFirstPosition = at;
            }
            else if (at <= before) return;                         // a repeated (or earlier) position is not progress
            job.DecodedTo      = at;
            job.LastProgressAt = now;
            job.DecodeReportAt = now;
            // The speed of its recent reports (DecodeRateWindowSeconds), not of the whole lead — a lead that
            // shared the CPU with another and now has it alone (or the reverse) is estimated at the speed it decodes at now.
            var samples = job.DecodeSamples;
            samples.Enqueue((now, at));
            while (samples.Count > 2 && (now - samples.Peek().At > DecodeRateWindowSeconds || samples.Count > MaxDecodeSamples)) samples.Dequeue();
            var (since, from) = samples.Peek();
            if (now - since >= 0.5 && at > from)
            {
                job.DecodeRate      = (at - from) / (now - since);
                job.DecodeRestarted = false;
            }
            // The whole lead's average only until a speed was measured, and never for a window another lead's start or end
            // restarted (RestartLeadSpeedsLocked) — it is measured first.
            else if (job.DecodeRate == null && !job.DecodeRestarted && now - job.DecodeFirstAt >= 0.5 && at > job.DecodeFirstPosition)
                job.DecodeRate = (at - job.DecodeFirstPosition) / (now - job.DecodeFirstAt);
        }
    }

    /// <summary> The wall seconds of decode reports a run's decode speed is measured over. </summary>
    internal const double DecodeRateWindowSeconds = 10;

    /// <summary> The most decode reports kept per run (a fast decode reports many per second). </summary>
    private const int MaxDecodeSamples = 256;

    /// <summary> Requests a stop from inside a sink (the token kills the producer). </summary>
    internal static void StopFromSink(PlaybackJob job)
    {
        try { job.Cancellation.Cancel(); }
        catch (ObjectDisposedException) { /* finished */ }
    }

    /******************************************************************
     *  Sink
     ******************************************************************/

    /// <summary>
    ///     The <see cref="ISegmentSink"/> of one job output: atomic files in the rendition's cache directory
    ///     (<see cref="DirectorySegmentSink"/>), registry updates, and pacing of continuous runs.
    /// </summary>
    private sealed class JobSink : ISegmentSink
    {
        private readonly PlaybackScheduler _scheduler;
        private readonly PlaybackJob _job;
        private readonly RenditionState _state;
        private readonly DirectorySegmentSink _files;

        public JobSink(PlaybackScheduler scheduler, PlaybackJob job, RenditionState state)
        {
            _scheduler = scheduler;
            _job       = job;
            _state     = state;
            _files     = new DirectorySegmentSink(state.Directory);
        }

        public void DecodeProgress(double sourceSeconds)
        {
            if (ReferenceEquals(_state, _job.Primary)) _scheduler.OnDecodeProgress(_job, sourceSeconds);
        }

        public void Dispatched()
        {
            if (ReferenceEquals(_state, _job.Primary)) _scheduler.OnDispatched(_job);
        }

        public async ValueTask<InitWriteOutcome> WriteInitAsync(byte[] init, Fmp4InitInfo info, CancellationToken cancellationToken)
        {
            // A node's init must declare what the open rung's key promises — the codec family, profile, level
            // and size — or its segments would be served under a key they are not valid for. Refused (the chunk fails with
            // InitIncompatible and placement keeps that producer off the rung).
            if (_state.Descriptor.IsOpen && _job.Work.Placement is { Remote: true } && !DeclaresRung(info, _state.Descriptor.Transcode!))
                return InitWriteOutcome.Incompatible;
            if (_state.Descriptor.PerSegmentInit)
                return await _scheduler.WriteProducerInitAsync(_job, _state, _files, init, info, ContentHash(init), cancellationToken).ConfigureAwait(false);
            var outcome = await _files.WriteInitAsync(init, info, cancellationToken).ConfigureAwait(false);
            if (_scheduler.OnInit(_job, _state, outcome, info, _files.InitPath, init.Length)) StopFromSink(_job);
            return outcome;
        }

        public async ValueTask WriteSegmentAsync(SegmentWrite segment, CancellationToken cancellationToken)
        {
            bool stop;
            if (_scheduler.BeginSegment(_job, _state, segment.Index))
            {
                try
                {
                    // A segment produced before (then evicted or deleted) still has its old producer's
                    // line; a durable tombstone goes first, so the new file is never paired with that init after a restart.
                    if (_state.Descriptor.PerSegmentInit && _state.NeedsProducerTombstone(segment.Index))
                    {
                        ProducerInitLog.WriteTombstone(_state.Directory, segment.Index);
                        _state.ProducerLogged(segment.Index, line: false);
                    }
                    await _files.WriteSegmentAsync(segment, cancellationToken).ConfigureAwait(false);
                }
                catch
                {
                    _scheduler.AbortSegment(_job, _state, segment.Index);
                    throw;
                }
                // Which init this segment needs, persisted after its rename (off the scheduler's lock) and before it counts as
                // Ready; a crash in between costs a re-production after a restart, never a wrong init. A failed append leaves no
                // line or a tombstone last, so the segment is Missing after a restart: safe.
                if (_state.Descriptor.PerSegmentInit && _scheduler.ProducerHashOf(_job, _state) is { } hash)
                {
                    try
                    {
                        ProducerInitLog.Append(_state.Directory, segment.Index, hash);
                        _state.ProducerLogged(segment.Index, line: true);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* produced again after a restart */ }
                }
                stop = _scheduler.EndSegment(_job, _state, segment.Index, _files.SegmentPath(segment.Index), segment.Length);
            }
            else
            {
                stop = _scheduler.SkipSegment(_job, _state, segment.Index);
            }
            if (stop)
            {
                StopFromSink(_job);
                return;
            }
            // A sequential transcode run is paced like a copy run (its lead is decoded once), but not after its last segment
            // (nothing left to wait for).
            if (_job.Continuous || (_job.Sequential && segment.Index + 1 < _job.Work.End)) await _scheduler.PaceAsync(_job, cancellationToken).ConfigureAwait(false);
        }
    }
}
