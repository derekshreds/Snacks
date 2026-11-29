using Snacks.MediaServer.Playback.Ffmpeg;
using Snacks.MediaServer.Playback.Fmp4;
using Snacks.MediaServer.Playback.Planning;

namespace Snacks.MediaServer.Playback.Engine;

// Part of PlaybackScheduler: segment and init requests (WaitForAsync and its helpers).
internal sealed partial class PlaybackScheduler
{
    /******************************************************************
     *  Requests
     ******************************************************************/

    /// <summary>
    ///     Waits (up to <see cref="PlaybackEngineOptions.SegmentWaitTimeout"/>) until segment <paramref name="index"/>
    ///     (or the init when −1) of <paramref name="handle"/> is in the cache and opens it for reading. Ready segments are
    ///     served whatever the window; a missing one becomes demand.
    /// </summary>
    public async Task<PlaybackFileResult> WaitForAsync(PlaybackStreamSet set, RenditionHandle handle, int index, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(set);
        ArgumentNullException.ThrowIfNull(handle);
        if (index < -1 || index >= handle.Descriptor.Count) throw new ArgumentOutOfRangeException(nameof(index));
        var started = Now;
        // The hold runs on real time (a test's scheduler clock may stand still); every decision in it reads the scheduler's clock. It is
        // measured and waited on through HoldTime (real time in production), so a test steps a hold exactly.
        var holdTime = _options.HoldTime ?? TimeProvider.System;
        var holdFrom = holdTime.GetTimestamp();
        var waited  = false;
        for (var attempt = 0; attempt < 8; attempt++)
        {
            SegmentWaiter? waiter = null;
            string? path = null;
            string? producer = null;
            var waitsHere = true;
            RenditionState? state;
            lock (_gate)
            {
                if (set.IsClosed || !_sets.ContainsKey(set.Id)) return PlaybackFileResult.Closed();
                if (!set.States.TryGetValue(handle.Key, out state)) throw new ArgumentException("The rendition is not part of this stream set.", nameof(handle));
                var now = Now;
                var sequential = MarkRequestLocked(set, state, index, now, out var seeked);
                if (index < 0 ? state.InitReady : state.States[index] == SegmentState.Ready)
                {
                    path = index < 0 ? Path.Combine(state.Directory, "init.mp4") : Cache.SegmentPath(state.Key, index);
                    producer = index < 0 ? null : state.SegmentProducer[index];
                    state.Served = true;
                }
                // For the start target, a request made while the file's keyframe index is read is held like any other — nothing of the
                // rendition starts until the scan ends, and a scan of a second answers it 200 within its hold; one still reading at the
                // early mark is answered "preparing" with the index wait's Retry-After (answering it at once would cost 5 s of Retry-After
                // for a scan that takes one on fast hardware).
                else if ((index >= 0 && state.FailedUntil[index] > now) || state.BrokenUntil > now)
                {
                    _counters.WaitFailures++;
                    return state.Unavailable ? PlaybackFileResult.Unavailable(state.LastError)
                                             : AnsweredLocked(set, state, index, PlaybackFileResult.Failed(state.LastError, _options.RetryAfter, ReasonLocked(state, now)), now);
                }
                else if (set.Waiting >= Math.Max(1, _options.MaxWaitersPerSet))
                {
                    // One client cannot hold an unbounded number of waits (each walks the waiter lists under this lock).
                    _counters.WaitTimeouts++;
                    return AnsweredLocked(set, state, index, PlaybackFileResult.Timeout(_options.RetryAfter), now);
                }
                else
                {
                    waiter = new SegmentWaiter(set, state, index, now, index < 0 || CoversLocked(set, state, index, now), sequential);
                    state.AddWaiter(waiter);
                    set.Waiting++;
                    waitsHere = !OnlyNodesMakeLocked(state);
                    if (seeked) set.ImplicitSeekWaiter = waiter;
                }
            }

            if (path != null)
            {
                FileStream? stream;
                try
                {
                    stream = TryOpen(path);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Not "missing" (permissions, a sharing violation during a rename on Windows): try again shortly.
                    lock (_gate)
                    {
                        _counters.WaitFailures++;
                        return AnsweredLocked(set, state, index, PlaybackFileResult.Failed("the cached file cannot be opened: " + ex.Message, _options.RetryAfter), Now);
                    }
                }
                if (stream != null)
                {
                    Cache.Touch(path);
                    Fmp4Track? track = null;
                    if (index < 0)
                    {
                        try
                        {
                            track = await InitTrackAsync(state, stream, cancellationToken).ConfigureAwait(false);
                        }
                        catch
                        {
                            await stream.DisposeAsync().ConfigureAwait(false);    // a client abort mid-read: no handle left behind
                            throw;
                        }
                    }
                    lock (_gate)
                    {
                        if (waited) { _counters.SegmentsWaited++; _counters.RecordWait(Now - started); }
                        else _counters.SegmentsImmediate++;
                    }
                    return PlaybackFileResult.Ready(stream, track, producer);
                }
                // Evicted or deleted between the registry and the open: produce it again.
                lock (_gate)
                {
                    if (index < 0) { state.InitReady = false; state.InitTrack = null; }
                    else state.MarkMissing(index);
                }
                Cache.Forget(path);
                continue;
            }

            Wake();
            waited = true;
            if (waitsHere) Activity?.Active();                       // a held request — background work yields (when it waits on this host)
            SegmentWaitOutcome outcome;
            try
            {
                // After PreparingAnswerAfter (5 s) a request whose producer decodes a long lead is answered "preparing" with an estimate
                // — unless that estimate says the segment comes within the rest of its hold; the init's request too. The hold of a request
                // the session needs now (NeedsNowLocked) ends at NeedNowHoldBound (6 s, below a player's own 8 s first-byte rule) — so its
                // early answer is due unless the estimate fits that bound, and at the bound it is answered whatever it waits for; a
                // buffer-ahead request keeps the 20 s hold. Whether a request is needed now is read at every check (the early mark, the
                // bound, then every second): a seek reported while it waits brings its bound in. A running producer with no estimate
                // (unknown or stale) is answered at the early mark with the shortest Retry-After (1 s, UnknownEstimateRetryAfterSeconds),
                // not 5 s: its retry is held again, so a segment that comes 5–6 s after the ask is served at ~6 s, where Retry-After 5
                // would serve it at ~10 s.
                var earlyAt  = _options.PreparingAnswerAfter.TotalSeconds;
                var boundAt  = _options.NeedNowHoldBound.TotalSeconds;
                var longAt   = _options.SegmentWaitTimeout.TotalSeconds;
                var earlyDue = true;
                SegmentWaitOutcome? done = null;
                PlaybackFileResult? answer = null;
                while (done == null && answer == null)
                {
                    double elapsed, deadline;
                    lock (_gate)
                    {
                        var at = Now;
                        if (waiter!.Completion.Task.IsCompleted)
                        {
                            done = waiter.Completion.Task.Result;              // answered meanwhile: its outcome wins over a timeout
                            break;
                        }
                        elapsed  = holdTime.GetElapsedTime(holdFrom).TotalSeconds;
                        deadline = NeedsNowLocked(set, state, index, at) ? Math.Min(boundAt, longAt) : longAt;
                        if (earlyDue && earlyAt < deadline && elapsed >= earlyAt)
                        {
                            earlyDue = false;
                            if (PreparingLocked(set, state, index, at, out var readyIn) && (readyIn is not { } eta || eta > deadline - elapsed))
                            {
                                state.RemoveWaiter(waiter);
                                _counters.PreparingAnswers++;
                                _counters.EarlyPreparingAnswers++;
                                // Under the same lock as the waiter's removal — no tick sees the rendition unasked.
                                answer = AnsweredLocked(set, state, index, PlaybackFileResult.Preparing(PreparingRetryAfterLocked(state, readyIn, at), readyIn), at);
                                break;
                            }
                        }
                        if (elapsed >= deadline)
                        {
                            state.RemoveWaiter(waiter);
                            _counters.WaitTimeouts++;
                            if (deadline < longAt) _counters.NeedNowBoundAnswers++;
                            PlaybackFileResult end;
                            if (PreparingLocked(set, state, index, at, out var readyIn))
                            {
                                _counters.PreparingAnswers++;
                                end = PlaybackFileResult.Preparing(PreparingRetryAfterLocked(state, readyIn, at), readyIn);
                            }
                            else end = PlaybackFileResult.Timeout(_options.RetryAfter);
                            answer = AnsweredLocked(set, state, index, end, at);
                            break;
                        }
                    }
                    var next = Math.Min(deadline, earlyDue && earlyAt < deadline ? Math.Min(earlyAt, elapsed + HoldRecheckSeconds) : elapsed + HoldRecheckSeconds);
                    try
                    {
                        done = await waiter.Completion.Task.WaitAsync(TimeSpan.FromSeconds(Math.Max(0, next - elapsed)), holdTime, cancellationToken).ConfigureAwait(false);
                    }
                    catch (TimeoutException)
                    {
                        // the next check
                    }
                }
                if (answer != null)
                {
                    Wake();
                    return answer;
                }
                outcome = done!.Value;
            }
            catch (OperationCanceledException)
            {
                // The client gave up (hls.js aborts loads on seek): its demand goes with it.
                lock (_gate) state.RemoveWaiter(waiter!);
                Wake();
                throw;
            }
            finally
            {
                lock (_gate) set.Waiting--;
            }
            if (outcome == SegmentWaitOutcome.Ready) continue;
            if (outcome == SegmentWaitOutcome.Failed)
            {
                lock (_gate)
                {
                    var at = Now;
                    _counters.WaitFailures++;
                    if (state.Unavailable) return PlaybackFileResult.Unavailable(waiter!.Error);
                    var reason = waiter!.Reason ?? ReasonLocked(state, at);
                    if (reason == CapacityReasons.Preparing) _counters.PreparingAnswers++;   // counted like every "preparing" answer
                    // Answered because the file's index is being read — that wait's Retry-After (5 s), as every later request gets, not
                    // the ordinary 2 s.
                    return AnsweredLocked(set, state, index,
                                          PlaybackFileResult.Failed(waiter.Error, reason == CapacityReasons.Preparing ? IndexRetryAfter : _options.RetryAfter, reason), at);
                }
            }
            return PlaybackFileResult.Closed();
        }
        lock (_gate) return AnsweredLocked(set, handle.Key, handle.Descriptor.IsVideo, index, PlaybackFileResult.Timeout(_options.RetryAfter), Now);
    }

    /******************************************************************
     *  The renditions a client polls
     ******************************************************************/

    /// <summary>
    ///     Seconds past a capacity answer's <c>Retry-After</c> within which the client's next request for the same segment (or init)
    ///     still counts as its retry — one scheduler tick (the next decision) plus <see cref="PollLatencySeconds"/> for the client's
    ///     timer and the network. "Retry-After plus a tick" alone would leave a real client under load no margin.
    /// </summary>
    private double PollSlackSeconds => _options.TickInterval.TotalSeconds + PollLatencySeconds;

    /// <summary> The client's own share of <see cref="PollSlackSeconds"/> (its timer, the network). </summary>
    internal const double PollLatencySeconds = 1.0;

    /// <summary> The most poll windows one stream set keeps (the one answered longest ago gives way). </summary>
    internal const int MaxPollsPerSet = 64;

    /// <summary>
    ///     Records that <paramref name="set"/>'s client got <paramref name="answer"/> — a <c>503</c> it retries after
    ///     <c>Retry-After</c> — for segment <paramref name="index"/> (−1: the init) of <paramref name="state"/>: until then plus
    ///     <see cref="PollSlackSeconds"/> the client is expected back, and the rendition counts as demanded (<see cref="PolledLocked"/>) — it is
    ///     polled, not left. Returns <paramref name="answer"/>.
    /// </summary>
    /// <remarks>
    ///     A yield stops a run kept only by the lead grace while another lead is waited for. Read from the waiters and the set's active
    ///     rendition (the one asked last) alone, "nobody fetches it" would be wrong for a client polling two or more renditions during
    ///     their leads (each retried after its <c>Retry-After</c>): each is left without a waiter between its answer and its retry, so
    ///     each would yield to the other's run in turn and nothing would be delivered.
    /// </remarks>
    private PlaybackFileResult AnsweredLocked(PlaybackStreamSet set, RenditionState state, int index, PlaybackFileResult answer, double now)
        => AnsweredLocked(set, state.Key, state.Descriptor.IsVideo, index, answer, now);

    private PlaybackFileResult AnsweredLocked(PlaybackStreamSet set, string key, bool video, int index, PlaybackFileResult answer, double now)
    {
        if (answer.Outcome is not (SegmentWaitOutcome.Timeout or SegmentWaitOutcome.Failed) || answer.RetryAfter <= TimeSpan.Zero || set.IsClosed) return answer;
        var until = now + answer.RetryAfter.TotalSeconds + PollSlackSeconds;
        if (set.Polls.TryGetValue((key, index), out var window))
        {
            window.Until      = until;
            window.Expected   = true;
            window.AnsweredAt = now;
            return answer;
        }
        PrunePollsLocked(set, now);
        // At the cap the window answered longest ago goes (the expired ones went first) — the newest answer is the one its client
        // retries next; dropping the new window would leave a client past 64 answers polling renditions the scheduler counts as left.
        if (set.Polls.Count >= MaxPollsPerSet)
        {
            var oldest = set.Polls.MinBy(p => p.Value.AnsweredAt).Key;
            set.Polls.Remove(oldest);
            _counters.PollWindowsEvicted++;
        }
        set.Polls[(key, index)] = new PollWindow { Until = until, Expected = true, Video = video, AnsweredAt = now };
        _counters.PollWindowsOpened++;
        return answer;
    }

    /// <summary> Drops <paramref name="set"/>'s poll windows that have run out. </summary>
    private static void PrunePollsLocked(PlaybackStreamSet set, double now)
    {
        if (set.Polls.Count == 0) return;
        foreach (var key in set.Polls.Where(p => p.Value.Until < now).Select(p => p.Key).ToList()) set.Polls.Remove(key);
    }

    /// <summary>
    ///     A request of <paramref name="set"/> for segment <paramref name="index"/> (−1: the init) of
    ///     <paramref name="state"/>. Within its last answer's window it is that answer's retry: the rendition is polled, and the request's own
    ///     waiter is its demand now. Otherwise it is a fresh request — of another rendition of the same kind, a switch: the client is no
    ///     longer expected back for the others (the player that steps down after a <c>503</c> asks the lower quality at once; that step-down
    ///     still makes the quality it left yield at once).
    /// </summary>
    private static void PollRequestLocked(PlaybackStreamSet set, RenditionState state, int index, double now)
    {
        if (set.Polls.Count == 0) return;
        var retry = false;
        if (set.Polls.TryGetValue((state.Key, index), out var own))
        {
            retry = now <= own.Until;
            own.Expected = false;
        }
        if (retry) return;
        foreach (var (key, window) in set.Polls)
            if (window.Expected && window.Video == state.Descriptor.IsVideo && !string.Equals(key.Key, state.Key, StringComparison.Ordinal)) window.Expected = false;
    }

    /// <summary> A seek — the client is expected back for none of what it was answered before. </summary>
    private static void ForgetPollsLocked(PlaybackStreamSet set)
    {
        foreach (var window in set.Polls.Values) window.Expected = false;
    }

    /// <summary>
    ///     The <c>503 capacity</c> reason of a failed wait on <paramref name="state"/> (null = a production failure).
    ///     <see cref="CapacityReasons.Preparing"/> while it waits for its file's keyframe index.
    /// </summary>
    private static string? ReasonLocked(RenditionState state, double now)
        => state.NoEncoderUntil > now ? CapacityReasons.NoEncoder : state.AwaitingIndexUntil > now ? CapacityReasons.Preparing : null;

    /// <summary> <c>Retry-After</c> while a rendition waits for its file's keyframe index. </summary>
    private static readonly TimeSpan IndexRetryAfter = TimeSpan.FromSeconds(5);

    /// <summary>
    ///     How far ahead of the estimate a "preparing" answer asks its retry — the retry is held (at least
    ///     <see cref="PlaybackEngineOptions.PreparingAnswerAfter"/> before its own early mark) and answered 200 the moment the segment is
    ///     there, so asking a little early loses nothing, while a retry after the estimate loses whatever the estimate overshot.
    /// </summary>
    internal const double RetryLeadSeconds = 2;

    /// <summary> How often a held request re-reads whether the session needs it now (a seek reported meanwhile). </summary>
    private const double HoldRecheckSeconds = 1;

    /// <summary>
    ///     <c>Retry-After</c> of a "preparing" answer — the estimate less <see cref="RetryLeadSeconds"/>, 2 to 10 s (the index wait's
    ///     5 s while the file's index is read); <see cref="UnknownEstimateRetryAfterSeconds"/> when unknown (a longer fixed wait would
    ///     be one the retry's own hold makes needless).
    /// </summary>
    private static TimeSpan PreparingRetryAfter(double? readyIn)
        => TimeSpan.FromSeconds(readyIn is { } eta ? Math.Clamp(Math.Ceiling(eta) - RetryLeadSeconds, 2, 10) : UnknownEstimateRetryAfterSeconds);

    /// <summary>
    ///     <c>Retry-After</c> of a "preparing" answer without an estimate — the shortest a <c>503</c> carries.
    ///     Its retry is held again (served the moment the file is there, answered again at its own early mark), so asking soon loses
    ///     nothing; a 5 s wait would add up to 5 s to a start on a slow producer, whose estimate is mostly stale (the early answers
    ///     of a weak node and a weak master mostly have none).
    /// </summary>
    internal const double UnknownEstimateRetryAfterSeconds = 1;

    /// <summary> <see cref="PreparingRetryAfter"/>, or the index wait's while <paramref name="state"/> waits for its file's index. </summary>
    private static TimeSpan PreparingRetryAfterLocked(RenditionState state, double? readyIn, double now)
        => state.AwaitingIndexUntil > now ? IndexRetryAfter : PreparingRetryAfter(readyIn);

    /// <summary>
    ///     Whether <paramref name="set"/> needs segment <paramref name="index"/> (−1: the init) of <paramref name="state"/>
    ///     now (<see cref="PlaybackEngineOptions.NeedNowSeconds"/>): its hold ends at <see cref="PlaybackEngineOptions.NeedNowHoldBound"/>.
    ///     A segment that starts less than that far past the predicted playhead; an init while the set's last request of the kind is that
    ///     close (or it has made none since the open or a seek) — hls.js loads a quality's init right before its first fragment, so the
    ///     last fragment it asked for is where its buffer ends.
    /// </summary>
    private bool NeedsNowLocked(PlaybackStreamSet set, RenditionState state, int index, double now)
    {
        var playhead = NeedNowPlayheadLocked(set, now);
        var descriptor = state.Descriptor;
        if (index >= 0) return descriptor.StartOf(index) - playhead < _options.NeedNowSeconds;
        var last = descriptor.IsVideo ? set.LastVideoIndex : set.LastAudioIndex;
        return last < 0 || last >= descriptor.Count || descriptor.StartOf(last) - playhead < _options.NeedNowSeconds;
    }

    /// <summary>
    ///     The playhead <see cref="NeedsNowLocked"/> measures from — <see cref="PredictedPlayheadLocked"/>, and while the
    ///     client last reported <see cref="PlaybackClientState.Buffering"/> also extrapolated from that report (at most
    ///     <see cref="PlaybackEngineOptions.MaxPlayheadExtrapolationSeconds"/>). A player reports <c>buffering</c> when it seeks and while it
    ///     stalls, and sends nothing when it plays on: its next report is the heartbeat, up to 10 s later. A prediction frozen meanwhile
    ///     would stand up to 10 s behind the viewer, so a fragment 10–20 s past it would be held as buffer-ahead (20 s) while the
    ///     player's buffer runs out and its own 8 s first-byte rule could fire first. The extrapolated playhead is never behind the real
    ///     one (the player resumes at the report or later), so its error goes the safe way only: a stalled player's request looks
    ///     nearer, never further. The demand window and the deadlines keep the reported position (a stall moves nothing there).
    /// </summary>
    private double NeedNowPlayheadLocked(PlaybackStreamSet set, double now)
    {
        if (set.ClientState != PlaybackClientState.Buffering) return PredictedPlayheadLocked(set, now);
        var advanced = Math.Min(Math.Max(0, now - set.PlayheadAt), _options.MaxPlayheadExtrapolationSeconds);
        return Math.Min(set.Playhead + advanced, set.Plan.Duration);
    }

    /// <summary>
    ///     Whether segment <paramref name="n"/> of <paramref name="state"/> is being prepared — its
    ///     rendition waits for the file's keyframe index, or the producer that makes it (its claim, or a sequential run covering it) runs
    ///     and is still decoding its lead or is a sequential run on its way to it — and, when the producer's progress tells, in how many
    ///     seconds it should be ready (<paramref name="readyIn"/>). A segment queued for a slot is "busy", not this.
    /// </summary>
    /// <remarks>
    ///     <para><paramref name="n"/> −1 is the rendition's init: it is written with the first output of whichever
    ///     of its producers gets there first, so it is being prepared while every running producer of the rendition is still in its lead
    ///     (a producer past or without one writes it within moments), with the soonest of their estimates.</para>
    ///     <para>An estimate counts down between the producer's progress reports and is dropped (null: "preparing" without a number)
    ///     once the producer is overdue — no advancing decode report, or no output while it produces, for longer than three of its own
    ///     intervals (at least <see cref="EstimateStaleSeconds"/>), so a hung producer is not answered "ready in 19 s" until the stall
    ///     watchdog stops it 30 s later.</para>
    ///     <para>Only a producer that runs counts: a queued one (no slot yet) is "busy", and a stopped, failed or finished one prepares
    ///     nothing — a request waiting for it is answered by what replaces it.</para>
    ///     <para><b>Every</b> running producer of the segment prepares it — an ordinary chunk past (or without) a lead, here or on a
    ///     node (<see cref="ChunkReadyInLocked"/>), a sequential run on its way (<see cref="EncodeReadyInLocked"/>), a copy or audio run
    ///     (<see cref="RunPreparingLocked"/>) — not only a long lead. With the 6 s need-now bound, a running producer whose first
    ///     segment takes longer (libx264 on a slow host, a busy node, a loaded cluster) would otherwise be answered <c>busy</c>, which
    ///     a player steps down on at once. <c>busy</c> is left for a producer that waits for a slot, or none.</para>
    /// </remarks>
    private bool PreparingLocked(PlaybackStreamSet? asking, RenditionState state, int n, double now, out double? readyIn)
    {
        readyIn = null;
        if (state.AwaitingIndexUntil > now) return true;
        if (n < -1 || n >= state.Count) return false;
        if (state.Descriptor.IsContinuous) return RunPreparingLocked(state, n, now, out readyIn);
        if (n < 0) return InitPreparingLocked(state, now, out readyIn);
        PlaybackJob? owner = state.States[n] == SegmentState.Claimed ? state.Claims[n] : null;
        // A sequential run makes a Missing segment of its range only for a request it will produce
        // on to — of another session beyond its reach it is split off (CoveredBySequentialLocked), so it is not that request's producer:
        // when that session's in-flight budget is full no chunk is created for it, and the run's encode estimate (paced, it does not resume
        // for it) named a time nothing would meet. Such a request is busy (queued), not preparing.
        if (owner == null && state.States[n] == SegmentState.Missing)
            foreach (var job in state.Jobs)
                if (job.Sequential && job.StopReason == null && n >= Math.Max(job.Work.Start, job.PrimaryNext) && n < job.Work.End
                    && !(job.SplitAt is { } split && n >= split) && !SplitBeatsRunLocked(job, n, now, OwnSession(job, asking))) { owner = job; break; }
        if (!ProducingLocked(owner)) return false;
        readyIn = InLeadLocked(owner!) ? LeadReadyInLocked(owner!, n, now)
                : owner!.Sequential ? EncodeReadyInLocked(owner!, n, now)
                : ChunkReadyInLocked(owner!, n, now);
        return true;
    }

    /// <summary>
    ///     Whether the rendition's init is being prepared (see <see cref="PreparingLocked"/>), and its estimate — the soonest of its
    ///     running producers'. A producer past (or without) a long lead prepares it too: its init is not "moments away" (to be answered
    ///     <c>busy</c>), as on a slow host its start (ffmpeg, the input, the preroll, the encoder) outlasts the bound. A producer
    ///     without an estimate leaves the soonest unknown.
    /// </summary>
    private bool InitPreparingLocked(RenditionState state, double now, out double? readyIn)
    {
        readyIn = null;
        var preparing = false;
        var unknown = false;
        foreach (var job in state.Jobs)
        {
            if (!ProducingLocked(job)) continue;
            preparing = true;
            if (InLeadLocked(job))
            {
                if (LeadReadyInLocked(job, -1, now) is { } lead && (readyIn is not { } soonest || lead < soonest)) readyIn = lead;
            }
            else if (ChunkReadyInLocked(job, -1, now) is { } eta)
            {
                if (readyIn is not { } soonest || eta < soonest) readyIn = eta;
            }
            else unknown = true;
        }
        if (unknown) readyIn = null;
        return preparing;
    }

    /// <summary>
    ///     Whether a copy or audio run (a continuous rendition) is on its way to segment <paramref name="n"/> (−1: the
    ///     init, written with its first output) — it runs, is not being stopped, and <paramref name="n"/> lies at or past where it is, within
    ///     its reach (<see cref="PlaybackEngineOptions.RunReachSeconds"/>) — and when it should be there (<see cref="RunReadyInLocked"/>).
    /// </summary>
    private bool RunPreparingLocked(RenditionState state, int n, double now, out double? readyIn)
    {
        readyIn = null;
        PlaybackJob? nearest = null;
        foreach (var job in state.Jobs)
        {
            if (!job.Continuous || job.Status != JobStatus.Running || job.StopReason != null || job.DetachedOf(state)) continue;
            var next = Math.Min(job.NextOf(state), state.Count - 1);
            if (n >= 0 && (n < job.NextOf(state) || state.Descriptor.StartOf(n) - state.Descriptor.StartOf(next) > _options.RunReachSeconds)) continue;
            if (nearest == null || job.NextOf(state) > nearest.NextOf(state)) nearest = job;
        }
        if (nearest == null) return false;
        readyIn = RunReadyInLocked(nearest, state, n, now);
        return true;
    }

    /// <summary>
    ///     Test hook: what a request for segment <paramref name="index"/> (−1: the init) of
    ///     <paramref name="handle"/> arriving now would be told at its early mark — whether it is being prepared, and the estimate — without a
    ///     waiter (which would wake a paced run).
    /// </summary>
    internal (bool Preparing, double? ReadyIn) PreparingNow(PlaybackStreamSet set, RenditionHandle handle, int index)
    {
        lock (_gate)
        {
            if (!set.States.TryGetValue(handle.Key, out var state)) return (false, null);
            var preparing = PreparingLocked(set, state, index, Now, out var readyIn);
            return (preparing, readyIn);
        }
    }

    /// <summary> Test hook: the per-producer first-segment times measured so far. </summary>
    internal IReadOnlyDictionary<PlaybackProducerKey, double> FirstSegmentByProducer
    {
        get { lock (_gate) return new Dictionary<PlaybackProducerKey, double>(_firstSegmentByProducer); }
    }

    /// <summary> Whether <paramref name="job"/> is a transcode producer that runs and is not being stopped. </summary>
    private static bool ProducingLocked(PlaybackJob? job) => job is { Status: JobStatus.Running, IsTranscode: true, StopReason: null };

    /// <summary> An estimate older than this (and than three of its producer's report intervals) is dropped. </summary>
    internal const double EstimateStaleSeconds = 2;

    /// <summary>
    ///     When segment <paramref name="n"/> (−1: the init) of a producer still in its lead should be ready: the rest of its lead at its
    ///     current decode speed, less the time since its last report, plus the encode up to the segment; null without a measured speed or
    ///     once its decode report is overdue (<see cref="PreparingLocked"/>).
    /// </summary>
    private double? LeadReadyInLocked(PlaybackJob job, int n, double now)
    {
        if (job.DecodeRestarted) return null;                       // its restarted speed window is measured first
        if (DecodeSpeedLocked(job) is not { } speed || job.DecodedTo is not { } decoded || job.DecodeReportAt is not { } reported) return null;
        var since = Math.Max(0, now - reported);
        if (since > Math.Max(EstimateStaleSeconds, 3 * FfmpegPlaybackArgs.DecodeProgressStepSeconds / speed)) return null;
        var plan = job.Work.Plan;
        var leadEnd = plan.Boundaries[job.Work.Start];
        var encoding = n < 0 ? 0 : Math.Max(0, plan.Boundaries[n] + plan.DurationOf(n) - leadEnd) / EncodeSpeedLocked(job);
        return Math.Round(Math.Max(0, (leadEnd - decoded) / speed - since) + encoding, 1);
    }

    /// <summary>
    ///     When segment <paramref name="n"/> of a sequential run past its lead should be ready: the encode from where it is (a paced run
    ///     resumes for the request); null while it produces but has written nothing for longer than three of its segments' encode times
    ///     (at least <see cref="EstimateStaleSeconds"/>). It counts down from its last output (a run that produces
    ///     is that far into the next segment); a paced one counts from now, as it resumes.
    /// </summary>
    private double? EncodeReadyInLocked(PlaybackJob job, int n, double now)
    {
        var plan = job.Work.Plan;
        var encode = EncodeSpeedLocked(job);
        var next = Math.Min(Math.Max(job.PrimaryNext, job.Work.Start), plan.Count - 1);
        var since = job.BlockedInSink ? 0 : Math.Max(0, now - job.LastProgressAt);
        if (since > Math.Max(EstimateStaleSeconds, 3 * plan.DurationOf(next) / encode)) return null;
        return Math.Round(Math.Max(0, Math.Max(0, plan.Boundaries[n] + plan.DurationOf(n) - plan.Boundaries[next]) / encode - since), 1);
    }

    /// <summary>
    ///     When segment <paramref name="n"/> (−1: the init) of an ordinary chunk that runs — here or on a node, past or
    ///     without a long lead — should be ready. Before its first segment: the first-segment time its producer measured (its recent chunks:
    ///     the start, the input, the preroll, the encode, and a node's dispatch and transfer), else the engine's, else the first segment's
    ///     encode from its seek point at the expected speed; its init comes about one segment's encode earlier; a later segment the encode
    ///     on from there. After it: the encode from the next segment on. Counted down from its start or its last output; null (no
    ///     number) once it is overdue — nothing written for longer than three of those times (at least <see cref="EstimateStaleSeconds"/>):
    ///     it runs, so it is still "preparing", but no number is honest any more.
    /// </summary>
    private double? ChunkReadyInLocked(PlaybackJob job, int n, double now)
    {
        var plan = job.Work.Plan;
        var encode = EncodeSpeedLocked(job);
        var start = job.Work.Start;
        double due, from, interval;
        if (job.FirstSegmentAt == null)
        {
            var first = FirstSegmentSecondsLocked(job);
            var firstEncode = plan.DurationOf(start) / encode;
            due = n < 0 ? Math.Max(0, first - firstEncode) : first + Math.Max(0, plan.Boundaries[n] + plan.DurationOf(n) - plan.Boundaries[start] - plan.DurationOf(start)) / encode;
            from = job.StartedAt;
            interval = first;
        }
        else
        {
            if (n < 0) return 0;                                                  // its init came with its first segment
            var next = Math.Min(Math.Max(job.PrimaryNext, start), plan.Count - 1);
            due = Math.Max(0, plan.Boundaries[n] + plan.DurationOf(n) - plan.Boundaries[next]) / encode;
            from = job.LastProgressAt;
            interval = plan.DurationOf(next) / encode;
        }
        var since = Math.Max(0, now - Math.Max(from, job.LastProgressAt));
        var elapsed = Math.Max(0, now - from);
        if (since > Math.Max(EstimateStaleSeconds, 3 * interval)) return null;
        return Math.Round(Math.Max(0, due - elapsed), 1);
    }

    /// <summary>
    ///     How long <paramref name="job"/>'s first segment should take — what its producer's recent ordinary chunks
    ///     took (<see cref="RecordFirstSegmentLocked"/>), else the engine's average, else its first segment's span from its seek point
    ///     encoded at the expected speed.
    /// </summary>
    private double FirstSegmentSecondsLocked(PlaybackJob job)
    {
        if (_firstSegmentByProducer.TryGetValue(ProducerOf(job), out var measured)) return measured;
        if (_counters.AverageFirstSegment(true) is { } average) return average;
        var plan = job.Work.Plan;
        return Math.Max(0, plan.Boundaries[job.Work.Start] + plan.DurationOf(job.Work.Start) - SeekPointOf(plan, job.Work.Start)) / EncodeSpeedLocked(job);
    }

    /// <summary> The producer key of <paramref name="job"/>'s chunk (its placement, else this host and its encoder). </summary>
    private static PlaybackProducerKey ProducerOf(PlaybackJob job) => PlaybackProducerKey.Of(job.Work.Placement, job.Work.Primary.Transcode?.Encoder);

    /// <summary>
    ///     When segment <paramref name="n"/> (−1: the init) of continuous run <paramref name="job"/> should be ready:
    ///     before its first output, the engine's average first copy segment counted down from its start (null when none was measured); after
    ///     it, the span to <paramref name="n"/>'s end at the speed the run has kept since it started, counted down from its last output (a
    ///     paced run from now: it resumes for the request); null once it has written nothing for three of its segment times (at least
    ///     <see cref="EstimateStaleSeconds"/>).
    /// </summary>
    private double? RunReadyInLocked(PlaybackJob job, RenditionState state, int n, double now)
    {
        var descriptor = state.Descriptor;
        var next = job.NextOf(state);
        var started = Math.Min(job.Work.Start, descriptor.Count - 1);
        var produced = next <= started ? 0 : descriptor.StartOf(Math.Min(next, descriptor.Count - 1)) - descriptor.StartOf(started);
        if (next >= descriptor.Count) produced = descriptor.EndOf(descriptor.Count - 1) - descriptor.StartOf(started);
        if (produced <= 0)
        {
            if (_counters.AverageFirstSegment(false) is not { } first) return null;
            var waited = Math.Max(0, now - job.StartedAt);
            if (waited > Math.Max(EstimateStaleSeconds, 3 * first)) return null;
            return Math.Round(Math.Max(0, first - waited), 1);
        }
        var rate = produced / Math.Max(0.05, job.LastProgressAt - job.StartedAt);
        if (n < 0) return 0;                                                       // its first output carried the init
        var span = Math.Max(0, descriptor.EndOf(n) - descriptor.StartOf(Math.Min(next, descriptor.Count - 1)));
        var since = job.BlockedInSink ? 0 : Math.Max(0, now - job.LastProgressAt);
        if (since > Math.Max(EstimateStaleSeconds, 3 * descriptor.Plan.DurationOf(Math.Min(next, descriptor.Count - 1)) / rate)) return null;
        return Math.Round(Math.Max(0, span / rate - since), 1);
    }

    /// <summary> Opens a cached file for reading; <see langword="null"/> when it is gone (other I/O errors throw). </summary>
    private static FileStream? TryOpen(string path)
    {
        try
        {
            // Delete sharing: eviction may remove the file while it is being served (the open handle keeps the data).
            return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 1, FileOptions.Asynchronous | FileOptions.SequentialScan);
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    /// <summary> The init's track (codec string for the master playlist); <see langword="null"/> when it does not parse. </summary>
    private async Task<Fmp4Track?> InitTrackAsync(RenditionState state, FileStream stream, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            if (state.InitTrack != null) return state.InitTrack;
        }
        try
        {
            var bytes = new byte[stream.Length];
            await stream.ReadExactlyAsync(bytes, cancellationToken).ConfigureAwait(false);
            stream.Position = 0;
            var track = Fmp4InitParser.Parse(bytes).Track;
            lock (_gate) state.InitTrack ??= track;
            return track;
        }
        catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException or ArgumentException or IndexOutOfRangeException or OverflowException)
        {
            // A corrupt init (the parser's bounds checks throw these): no codec string, never a 500.
            stream.Position = 0;
            return null;
        }
    }

    /// <summary>
    ///     A request makes its rendition the active one of its kind; the first request after open/seek sets the playhead;
    ///     a far request after a quiet playhead is an implicit seek. Returns whether the request was sequential (at most
    ///     two segments past the previous request of its kind: the client buffering ahead, never a seek).
    /// </summary>
    private bool MarkRequestLocked(PlaybackStreamSet set, RenditionState state, int index, double now, out bool seeked)
    {
        seeked = false;
        PollRequestLocked(set, state, index, now);                 // a retry of a polled rendition, or a switch
        // A quality the player asks for — also one it plays from without ever waiting (its segments were ready
        // before it asked) — is one the lead grace keeps through a climb attempt; only a quality primed at open and never asked for is not.
        foreach (var job in state.Jobs) job.Requested = true;
        var last = state.Descriptor.IsVideo ? set.LastVideoIndex : set.LastAudioIndex;
        var sequential = index >= 0 && last >= 0 && index >= last && index <= last + 2;
        if (state.Descriptor.IsVideo)
        {
            set.ActiveVideo      = state;
            set.VideoRequestedAt = now;
            if (index >= 0) set.LastVideoIndex = index;
        }
        else
        {
            set.ActiveAudio      = state;
            set.AudioRequestedAt = now;
            if (index >= 0) set.LastAudioIndex = index;
        }
        if (index >= 0 && set.ResetPending)
        {
            set.ResetPending = false;
            set.Playhead     = state.Descriptor.StartOf(index);
            set.PlayheadAt   = now;
        }
        else if (index >= 0 && !sequential && _options.ImplicitSeekAfterSeconds > 0 && now - set.PlayheadAt >= _options.ImplicitSeekAfterSeconds
                 && (now - set.LastImplicitSeekAt >= _options.ImplicitSeekMinIntervalSeconds || !StillWaiting(set.ImplicitSeekWaiter)))
        {
            // A request outside the window when nothing moved the playhead lately: the viewer seeked there (hls.js asks
            // for far segments only after a seek; a player may report the seek only once this segment has arrived).
            // Sequential requests are buffer-ahead (hls.js buffers up to 120 s); a storm of far requests seeks at most
            // once per ImplicitSeekMinIntervalSeconds — unless the previous seek's request was abandoned (hls.js aborts
            // its load when the viewer seeks again), so scrubbing stays fast.
            var (low, high) = WindowLocked(set, now);
            var start = state.Descriptor.StartOf(index);
            if (start > high || state.Descriptor.EndOf(index) < low)
            {
                set.Playhead           = start;
                set.PlayheadAt         = now;
                set.FreshStart         = true;
                set.LastImplicitSeekAt = now;
                seeked = true;
                _counters.ImplicitSeeks++;
                // An implicit seek is a seek — the client is expected back for none of what it was answered before (only this
                // request's own window, a retry of it, stands: it was consumed above).
                ForgetPollsLocked(set);
            }
        }
        return sequential;
    }

    /// <summary> Whether <paramref name="waiter"/> still waits (not answered, not abandoned). </summary>
    private static bool StillWaiting(SegmentWaiter? waiter)
        => waiter != null && !waiter.Completion.Task.IsCompleted
           && (waiter.Index < 0 ? waiter.Rendition.InitWaiters.Contains(waiter)
                                : waiter.Rendition.Waiters.TryGetValue(waiter.Index, out var list) && list.Contains(waiter));
}
