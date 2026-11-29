using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using Snacks.MediaServer.Playback.Timeline;

namespace Snacks.MediaServer.Playback.Fmp4;

/******************************************************************
 *  Options and results
 ******************************************************************/

/// <summary> The kind of single-track stream a <see cref="BoxSplitter"/> re-packs. </summary>
public enum SplitterTrackKind
{
    /// <summary> Video: GOPs are assigned by keyframe PTS and get per-GOP DTS normalization. </summary>
    Video,

    /// <summary> Audio: frames are assigned by their midpoint (and snapped to the AAC grid when asked). </summary>
    Audio,
}

/// <summary> What one splitter run re-packs: a plan's timeline and the segment range of this run. </summary>
public sealed record BoxSplitterOptions
{
    /// <summary> Video or audio. </summary>
    public required SplitterTrackKind Kind { get; init; }

    /// <summary> Playlist start time (<c>t</c>) of every plan segment; <c>Boundaries[0] = 0</c>. </summary>
    public required IReadOnlyList<double> Boundaries { get; init; }

    /// <summary> Plan duration (end of the last segment). </summary>
    public required double Duration { get; init; }

    /// <summary>
    ///     Where the first kept sample of a run starting at segment <c>n</c> must lie:
    ///     copy runs and keyframe-aligned transcodes pass the plan's keyframe PTS; open-GOP and fixed plans pass the
    ///     boundaries. <see langword="null"/> = <see cref="Boundaries"/>; a <see langword="null"/> entry is not checked.
    /// </summary>
    public IReadOnlyList<double?>? RunStartTimes { get; init; }

    /// <summary> First plan segment this run writes (earlier samples are dropped: runs may start early on purpose). </summary>
    public required int First { get; init; }

    /// <summary> Segment index the run stops at (exclusive). </summary>
    public required int End { get; init; }

    /// <summary> Media-time offset of the stream (10 s). </summary>
    public double TimestampOffset { get; init; } = PlaybackTimeline.MediaTimeOffsetSeconds;

    /// <summary> Per-GOP DTS normalization (video). Always on in production. </summary>
    public bool NormalizeDts { get; init; } = true;

    /// <summary> Audio: snap every frame to this many samples on the global grid (1024 for AAC); 0 = no snapping. </summary>
    public int AudioFrameSamples { get; init; }

    /// <summary> Segment-0 anchor (video): segment 0's <c>tfdt</c> = offset + <c>Boundaries[0]</c>. </summary>
    public bool AnchorSegmentZero { get; init; } = true;

    /// <summary> Allowed distance between a run's first kept sample and its expected start; default 2 ms video / 50 ms audio. </summary>
    public double? StartTolerance { get; init; }

    /// <summary>
    ///     Allowed distance of the run's <i>first</i> kept sample only (later segments keep <see cref="StartTolerance"/>):
    ///     an accurate chunk start (keyframe seek + trim) keeps the first frame at or after its boundary, so anything more
    ///     than a frame late means decoding began at a keyframe past the boundary — a missed seek to retry with more
    ///     preroll. <see langword="null"/> = <see cref="StartTolerance"/>.
    /// </summary>
    public double? RunStartTolerance { get; init; }

    /// <summary>
    ///     Video: a segment's last sample ends at the next segment's sync sample when that comes after the plan boundary
    ///     (a transcode whose forced IDR landed on the first frame after a boundary that is not on a source frame), so no
    ///     gap opens between the two segments. Off for copy runs (their boundaries are the source keyframes).
    /// </summary>
    public bool EndAtNextSyncSample { get; init; }

    /// <summary> Segment payload kept in memory before spilling to <see cref="SpillDirectory"/>. </summary>
    public long MemoryLimitBytes { get; init; } = 16L << 20;

    /// <summary> Directory for spill files; <see langword="null"/> = the system temp directory. </summary>
    public string? SpillDirectory { get; init; }
}

/// <summary> Facts about one segment a splitter wrote. </summary>
/// <param name="Index"> Plan segment index. </param>
/// <param name="Bytes"> Size of the <c>moof</c> + <c>mdat</c>. </param>
/// <param name="Samples"> Sample count. </param>
/// <param name="FirstPts"> Playback time of the first sample in decode order (the sync sample for video). </param>
/// <param name="Duration"> Sum of sample durations in seconds. </param>
/// <param name="PlanStart"> The plan's start time for this segment. </param>
/// <param name="SyncFirst"> Whether the first sample is a sync sample. </param>
/// <param name="ElapsedMilliseconds"> Time from the start of the run until the segment was written. </param>
/// <param name="BaseMediaDecodeTime"> The segment's <c>tfdt</c> in track timescale ticks. </param>
public sealed record SplitSegmentInfo(int Index, long Bytes, int Samples, double FirstPts, double Duration, double PlanStart,
                                     bool SyncFirst, long ElapsedMilliseconds, long BaseMediaDecodeTime);

/// <summary> Kinds of problems a splitter run reports. </summary>
public enum SplitterIssueKind
{
    /// <summary> The run's first kept sample is not where the plan says segment <c>n</c> starts (the seek missed). </summary>
    StartMismatch,

    /// <summary> A plan boundary had no sync sample: the segments in between (and the one overrunning it) were not written. </summary>
    MissingSyncSample,

    /// <summary> The producer exited non-zero or was stopped before the run completed. </summary>
    ProducerFailed,

    /// <summary> The init differs incompatibly from the one already stored: the run was stopped. </summary>
    InitIncompatible,

    /// <summary> The input is not a single-track fragmented MP4 the splitter understands. </summary>
    MalformedInput,

    /// <summary>
    ///     Writing the init or a segment failed (disk full, permissions): the run was stopped at once so the producer
    ///     does not keep reading the source into a sink that cannot take it.
    /// </summary>
    SinkFailed,
}

/// <summary> One problem of a splitter run. </summary>
/// <param name="Kind"> What went wrong. </param>
/// <param name="Message"> Human-readable detail. </param>
/// <param name="Segment"> The plan segment concerned, when there is one. </param>
/// <param name="Actual"> <see cref="SplitterIssueKind.StartMismatch"/>: playback time of the run's first kept sample. </param>
/// <param name="Expected"> <see cref="SplitterIssueKind.StartMismatch"/>: where the plan says the segment starts. </param>
public sealed record SplitterIssue(SplitterIssueKind Kind, string Message, int? Segment = null, double? Actual = null, double? Expected = null)
{
    /// <summary> A start mismatch whose first sample came after the planned start (the seek landed late). </summary>
    public bool LateStart => Kind == SplitterIssueKind.StartMismatch && Actual is { } a && Expected is { } e && a > e;
}

/// <summary> Outcome of one splitter run. </summary>
public sealed class SplitterResult
{
    /// <summary> Segments written, in order. </summary>
    public List<SplitSegmentInfo> Segments { get; } = [];

    /// <summary> Problems; empty for a clean run. </summary>
    public List<SplitterIssue> Issues { get; } = [];

    /// <summary> What happened to the init segment; <see langword="null"/> when none arrived. </summary>
    public InitWriteOutcome? Init { get; internal set; }

    /// <summary> The stream's track (codec string, timescale, size …); <see langword="null"/> when no init arrived. </summary>
    public Fmp4Track? Track { get; internal set; }

    /// <summary> Samples dropped before the first segment (runs start early on purpose). </summary>
    public int DroppedBefore { get; internal set; }

    /// <summary>
    ///     Audio: silent frames written into holes between source frames (a copied AAC track with a signal-loss gap).
    ///     0 for a continuous track.
    /// </summary>
    public int AudioFramesFilled { get; internal set; }

    /// <summary> Playback time of the very first sample the producer emitted. </summary>
    public double? FirstSamplePts { get; internal set; }

    /// <summary> Whether the run reached <see cref="BoxSplitterOptions.End"/> and stopped the producer itself. </summary>
    public bool ReachedEnd { get; internal set; }

    /// <summary> Whether every segment in <c>[First, End)</c> (or up to the end of the input) was written without issues. </summary>
    public bool Succeeded => Issues.Count == 0 && Segments.Count > 0;

    /// <summary> Total run time in milliseconds. </summary>
    public long ElapsedMilliseconds { get; internal set; }
}

/******************************************************************
 *  Splitter
 ******************************************************************/

/// <summary>
///     The fMP4 box splitter: consumes ONE single-track
///     fragmented-MP4 byte stream (an ffmpeg run's stdout) and re-packs it into <c>init.mp4</c> plus one
///     <c>moof</c>+<c>mdat</c> per plan segment, with DTS normalized per GOP and <c>tfdt</c> on the original timeline,
///     so segments from runs started at different keyframes are interchangeable (byte-identical for copy).
/// </summary>
/// <remarks>
///     <para><b>Streaming:</b> boxes are read as they arrive; a <c>moof</c> is parsed alone and its <c>mdat</c>'s
///     sample bytes go straight into the current segment's payload buffer (bounded memory, spilled to disk beyond
///     <see cref="BoxSplitterOptions.MemoryLimitBytes"/>). A segment is written when the first GOP (or audio frame) of
///     the next segment arrives, or at a clean end of input.</para>
///     <para><b>Use:</b> <see cref="ConsumeAsync"/> until it returns (end of input, or <see cref="ReachedEnd"/> — then
///     stop the producer at once), wait for the producer to exit, then <see cref="CompleteAsync"/> with whether it
///     succeeded: only a clean exit writes the final partial segment.</para>
/// </remarks>
public sealed class BoxSplitter : IDisposable
{
    private readonly BoxSplitterOptions   _options;
    private readonly ISegmentSink         _sink;
    private readonly SplitterResult       _result = new();
    private readonly Stopwatch            _clock  = Stopwatch.StartNew();
    private readonly SegmentPayloadBuffer _payload;
    private readonly List<Fmp4Sample>     _segmentSamples = [];
    private readonly double[]             _bounds;
    private readonly double               _startTolerance;
    private readonly double               _runStartTolerance;

    private byte[]?  _ftyp;
    private int      _timescale;
    private uint     _trackId = 1;
    private Fmp4TrackDefaults _defaults;
    private int      _current;
    private bool     _started;
    private bool     _done;
    private bool     _truncated;
    private bool     _completed;

    // Video GOP state.
    private Gop?     _open;
    private Gop?     _held;
    private long     _lastInterval;
    private int      _tainted = -1;     // a segment whose first GOP started late: its samples are not written

    // Audio gap state: where the next frame on the grid is due (track ticks), and the silent frame that fills a hole.
    private long     _audioNextDts = long.MinValue;
    private byte[]?  _silentFrame;
    private bool     _silentResolved;

    /// <summary> Creates a splitter for one run. </summary>
    /// <param name="options"> The plan view and segment range. </param>
    /// <param name="sink"> Where the init and segments go. </param>
    public BoxSplitter(BoxSplitterOptions options, ISegmentSink sink)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(sink);
        if (options.Boundaries.Count == 0) throw new ArgumentException("The plan has no segments.", nameof(options));
        if (options.First < 0 || options.First >= options.Boundaries.Count) throw new ArgumentOutOfRangeException(nameof(options), "First is outside the plan.");
        if (options.End <= options.First || options.End > options.Boundaries.Count) throw new ArgumentOutOfRangeException(nameof(options), "End must be in (First, count].");
        _options        = options;
        _sink           = sink;
        _bounds         = options.Boundaries.ToArray();
        _current        = options.First;
        _startTolerance = options.StartTolerance ?? (options.Kind == SplitterTrackKind.Video ? 0.002 : 0.05);
        _runStartTolerance = options.RunStartTolerance ?? _startTolerance;
        _payload        = new SegmentPayloadBuffer(options.MemoryLimitBytes, options.SpillDirectory ?? Path.GetTempPath());
    }

    /// <summary> Whether the run reached its end segment: stop the producer now and do not feed more input. </summary>
    public bool ReachedEnd => _result.ReachedEnd;

    /// <summary> The result so far (complete after <see cref="CompleteAsync"/>). </summary>
    public SplitterResult Result => _result;

    /// <summary>
    ///     Reads <paramref name="input"/> until its end, until the run reached its end segment, or until a fatal input
    ///     problem. Never throws for bad input (it becomes an issue); throws only on cancellation or sink failures.
    /// </summary>
    /// <param name="input"> The producer's output stream. </param>
    /// <param name="cancellationToken"> Cancels reading. </param>
    public async Task ConsumeAsync(Stream input, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        var reader  = new BoxStreamReader(input);
        var header  = new byte[16];
        byte[]? moof = null;
        List<Fmp4Sample>? moofSamples = null;
        try
        {
            while (!_done)
            {
                var got = await reader.ReadAsync(header.AsMemory(0, 8), cancellationToken).ConfigureAwait(false);
                if (got == 0) return;                                   // clean end of input
                if (got < 8) { _truncated = true; return; }
                long size = BinaryPrimitives.ReadUInt32BigEndian(header);
                var type  = Fmp4Boxes.TypeOf(header, 4);
                var headerSize = 8;
                if (size == 1)
                {
                    if (await reader.ReadAsync(header.AsMemory(8, 8), cancellationToken).ConfigureAwait(false) < 8) { _truncated = true; return; }
                    size = (long)BinaryPrimitives.ReadUInt64BigEndian(header.AsSpan(8));
                    headerSize = 16;
                }
                if (size < headerSize) { Fail(SplitterIssueKind.MalformedInput, $"box '{type}' has an invalid size {size}"); return; }
                var bodySize = size - headerSize;

                switch (type)
                {
                    case "ftyp":
                    case "moov":
                    case "moof":
                    {
                        if (size > 64L << 20) { Fail(SplitterIssueKind.MalformedInput, $"box '{type}' is too large ({size} bytes)"); return; }
                        var box = new byte[size];
                        header.AsSpan(0, headerSize).CopyTo(box);
                        if (await reader.ReadAsync(box.AsMemory(headerSize), cancellationToken).ConfigureAwait(false) < bodySize) { _truncated = true; return; }
                        if (type == "ftyp") _ftyp = box;
                        else if (type == "moov") await OnInitAsync(box, cancellationToken).ConfigureAwait(false);
                        else
                        {
                            if (_timescale == 0) { Fail(SplitterIssueKind.MalformedInput, "moof before moov"); return; }
                            try { moofSamples = Fmp4Fragments.ParseMoof(box, _defaults, out _); }
                            catch (Exception ex) when (ex is InvalidDataException or ArgumentOutOfRangeException or OverflowException)
                            {
                                Fail(SplitterIssueKind.MalformedInput, "unreadable moof: " + ex.Message);
                                return;
                            }
                            moof = box;
                        }
                        break;
                    }
                    case "mdat" when moof != null && moofSamples != null:
                        if (!await OnMdatAsync(reader, moof.Length + headerSize, bodySize, moofSamples, cancellationToken).ConfigureAwait(false)) return;
                        moof = null;
                        moofSamples = null;
                        break;
                    default:
                        if (!await reader.SkipAsync(bodySize, cancellationToken).ConfigureAwait(false)) { _truncated = true; return; }
                        break;
                }
            }
        }
        catch (EndOfStreamException)
        {
            _truncated = true;
        }
    }

    /// <summary>
    ///     Finishes the run once the producer has exited: at a clean end (<paramref name="producerSucceeded"/>, the run
    ///     not stopped early and the input not truncated) the open GOP / last audio frames become the final segment;
    ///     otherwise nothing more is written and a <see cref="SplitterIssueKind.ProducerFailed"/> issue is recorded.
    /// </summary>
    /// <param name="producerSucceeded"> Whether the producer exited with code 0 on its own. </param>
    /// <param name="producerError"> Its diagnostic output (stderr tail), recorded with a failure. </param>
    /// <param name="cancellationToken"> Cancels the final write. </param>
    public async Task<SplitterResult> CompleteAsync(bool producerSucceeded, string? producerError, CancellationToken cancellationToken)
    {
        if (_completed) return _result;
        _completed = true;
        if (!_done)
        {
            if (producerSucceeded && !_truncated && _result.Track == null)
            {
                _result.Issues.Add(new SplitterIssue(SplitterIssueKind.MalformedInput, "the producer exited without writing an fMP4 init segment"));
            }
            else if (producerSucceeded && !_truncated)
            {
                if (_options.Kind == SplitterTrackKind.Video)
                {
                    if (_open != null)
                    {
                        var gop = _open;
                        _open = null;
                        await CompleteGopAsync(gop, null, cancellationToken).ConfigureAwait(false);
                    }
                }
                else
                {
                    await FlushAsync(cancellationToken).ConfigureAwait(false);
                }
            }
            else if (producerSucceeded && _truncated)
            {
                _result.Issues.Add(new SplitterIssue(SplitterIssueKind.MalformedInput, "the input ended inside a box"));
            }
            else
            {
                var detail = string.IsNullOrWhiteSpace(producerError) ? "" : ": " + producerError.Trim();
                _result.Issues.Add(new SplitterIssue(SplitterIssueKind.ProducerFailed, "the producer did not complete the run" + detail));
            }
        }
        _payload.Reset();
        _result.ElapsedMilliseconds = _clock.ElapsedMilliseconds;
        return _result;
    }

    /// <summary> Releases the payload buffer (and any spill file). </summary>
    public void Dispose() => _payload.Dispose();

    /******************************************************************
     *  Boxes
     ******************************************************************/

    private async Task OnInitAsync(byte[] moov, CancellationToken cancellationToken)
    {
        var init = _ftyp == null ? moov : [.. _ftyp, .. moov];
        Fmp4InitInfo info;
        try
        {
            info = Fmp4InitParser.Parse(init);
            _ = info.Track;
        }
        catch (InvalidDataException ex)
        {
            Fail(SplitterIssueKind.MalformedInput, "unreadable init: " + ex.Message);
            return;
        }
        var track = info.Track;
        _timescale = track.Timescale;
        _trackId   = track.TrackId;
        _defaults  = track.Defaults;
        _result.Track = track;
        if (_timescale <= 0) { Fail(SplitterIssueKind.MalformedInput, "the track has no timescale"); return; }
        InitWriteOutcome outcome;
        try
        {
            outcome = await _sink.WriteInitAsync(init, info, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Fail(SplitterIssueKind.SinkFailed, "writing the init failed: " + ex.Message);
            return;
        }
        _result.Init = outcome;
        if (outcome == InitWriteOutcome.Incompatible)
            Fail(SplitterIssueKind.InitIncompatible, $"the run's init ({track.Codec}, timescale {track.Timescale}) does not match the stored init");
    }

    /// <summary> Streams one <c>mdat</c>: every sample's metadata is handled first, then its bytes are kept or skipped. </summary>
    private async Task<bool> OnMdatAsync(BoxStreamReader reader, long payloadStart, long payloadSize, List<Fmp4Sample> samples, CancellationToken cancellationToken)
    {
        var position = payloadStart;               // relative to the moof's first byte
        var end      = payloadStart + payloadSize;
        foreach (var sample in samples)
        {
            if (sample.Offset < position || sample.Offset + sample.Size > end)
            {
                Fail(SplitterIssueKind.MalformedInput, "sample data outside its mdat or out of order");
                return false;
            }
            if (!await reader.SkipAsync(sample.Offset - position, cancellationToken).ConfigureAwait(false)) { _truncated = true; return false; }
            position = sample.Offset;

            var keep = _options.Kind == SplitterTrackKind.Video
                ? await OnVideoSampleAsync(sample, cancellationToken).ConfigureAwait(false)
                : await OnAudioSampleAsync(sample, cancellationToken).ConfigureAwait(false);
            if (_done) return false;

            var ok = keep
                ? await reader.CopyToAsync(_payload, sample.Size, cancellationToken).ConfigureAwait(false)
                : await reader.SkipAsync(sample.Size, cancellationToken).ConfigureAwait(false);
            if (!ok) { _truncated = true; return false; }
            position += sample.Size;
        }
        if (!await reader.SkipAsync(end - position, cancellationToken).ConfigureAwait(false)) { _truncated = true; return false; }
        return true;
    }

    /******************************************************************
     *  Video: GOPs
     ******************************************************************/

    private sealed class Gop
    {
        public List<Fmp4Sample> Samples { get; } = [];
        public double KeyPts { get; init; }
        public bool   Dropped { get; init; }
        public bool   Tainted { get; init; }
        public int    Segment { get; set; }
    }

    /// <summary> Handles one video sample's metadata; returns whether its bytes belong to the current segment. </summary>
    private async ValueTask<bool> OnVideoSampleAsync(Fmp4Sample sample, CancellationToken cancellationToken)
    {
        _result.FirstSamplePts ??= Seconds(sample.Pts);
        if (sample.IsSync && _open is { Samples.Count: > 0 })
        {
            var gop = _open;
            _open = null;
            await CompleteGopAsync(gop, sample.Pts, cancellationToken).ConfigureAwait(false);
            if (_done) return false;
        }
        if (_open == null)
        {
            // A GOP starts (or, before the first sync sample, a run of leading non-sync samples).
            var keyPts  = Seconds(sample.Pts);
            var dropped = false;
            if (!_started)
            {
                // A run from the start keeps its first GOP whatever its time: an edit-list-trimmed MP4 (ffmpeg -ss … -c copy,
                // LosslessCut) starts with a keyframe presented before t = 0 that the following frames decode from.
                if (!sample.IsSync || (_options.First > 0 && keyPts < _bounds[_options.First] - PlaybackTimeline.BoundaryTolerance))
                {
                    dropped = true;
                }
                else
                {
                    CheckStart(keyPts, SegmentOf(keyPts, _current));
                    if (_current >= _options.End) { Stop(); return false; }
                }
            }
            var segment = dropped ? -1 : SegmentOf(keyPts, _current);
            _open = new Gop { KeyPts = keyPts, Dropped = dropped, Segment = segment, Tainted = !dropped && segment == _tainted };
        }
        _open.Samples.Add(sample);
        if (_open.Dropped || _open.Tainted) return false;
        _segmentSamples.Add(sample);
        return true;
    }

    /// <summary>
    ///     At the end of a GOP: normalize its DTS, close the exact junction with a held GOP of the
    ///     same segment, and write the segment when the next GOP starts another one (or at the end of input).
    /// </summary>
    private async Task CompleteGopAsync(Gop gop, long? nextKeyTicks, CancellationToken cancellationToken)
    {
        double? nextKeyPts = nextKeyTicks is { } ticks ? Seconds(ticks) : null;
        Normalize(gop);
        if (gop.Dropped)
        {
            _result.DroppedBefore += gop.Samples.Count;
            return;
        }
        if (_held != null)
        {
            if (_options.NormalizeDts)
            {
                var last = _held.Samples[^1];
                last.Duration = gop.Samples[0].Dts - last.Dts;
            }
            _held = null;
        }
        if (gop.Segment != _current && !await AdvanceAsync(gop.Segment, cancellationToken).ConfigureAwait(false)) return;

        int? next = nextKeyPts is { } k ? SegmentOf(k, gop.Segment) : null;
        if (next == null || next != gop.Segment)
        {
            EndAtBoundary(gop, nextKeyTicks);
            if (next == null) await FlushAsync(cancellationToken).ConfigureAwait(false);
            else await AdvanceAsync(next.Value, cancellationToken, nextKeyPts).ConfigureAwait(false);
        }
        else
        {
            _held = gop;
        }
    }

    /// <summary>
    ///     Per-GOP DTS normalization: <c>dts_i</c> = the i-th smallest PTS of the GOP, <c>cts_i = pts_i − dts_i</c>,
    ///     <c>dur_i = dts_{i+1} − dts_i</c> (the last one provisional: the GOP's last interval). Depends only on the GOP's
    ///     own PTS, so it is independent of where the producer started and of its DTS guesses.
    /// </summary>
    private void Normalize(Gop gop)
    {
        if (!_options.NormalizeDts) return;
        var samples = gop.Samples;
        var pts = new long[samples.Count];
        for (var i = 0; i < pts.Length; i++) pts[i] = samples[i].Pts;
        Array.Sort(pts);
        for (var i = 1; i < pts.Length; i++) _lastInterval = pts[i] - pts[i - 1];
        for (var i = 0; i < samples.Count; i++)
        {
            var s = samples[i];
            var p = s.Pts;
            s.Dts      = pts[i];
            s.Cts      = p - pts[i];
            s.Duration = i + 1 < pts.Length ? pts[i + 1] - pts[i] : (_lastInterval != 0 ? _lastInterval : s.Duration);
        }
    }

    /// <summary>
    ///     The last sample of a segment ends at the next plan boundary when that is at most 1.5 frame intervals away
    ///     (closed GOP: exact); otherwise it keeps one frame interval (open GOP: the next CRA's leading frames precede
    ///     the boundary). With <see cref="BoxSplitterOptions.EndAtNextSyncSample"/> (transcoded output: closed GOPs) a
    ///     known next sync sample is the end instead, however far it is — a sparse variable-frame-rate source's last frame
    ///     lasts until the next one, and the next segment starts exactly there.
    /// </summary>
    private void EndAtBoundary(Gop gop, long? nextKeyTicks = null)
    {
        if (!_options.NormalizeDts) return;
        var last = gop.Samples[^1];
        if (_options.EndAtNextSyncSample && nextKeyTicks is { } nextKey)
        {
            if (nextKey > last.Dts) last.Duration = nextKey - last.Dts;
            return;
        }
        var boundary = gop.Segment + 1 < _bounds.Length ? _bounds[gop.Segment + 1] : _options.Duration;
        var d        = PlaybackTimeline.RoundHalfUp((boundary + _options.TimestampOffset) * _timescale) - last.Dts;
        var interval = _lastInterval != 0 ? _lastInterval : last.Duration;
        if (d > 0 && d <= 1.5 * interval) last.Duration = d;
    }

    /******************************************************************
     *  Audio: frames by midpoint
     ******************************************************************/

    private async ValueTask<bool> OnAudioSampleAsync(Fmp4Sample sample, CancellationToken cancellationToken)
    {
        if (_options.AudioFrameSamples > 0)
        {
            // Snap onto the global grid of AudioFrameSamples from playlist time 0 (MKV stores ms-rounded audio times).
            var frame = _options.AudioFrameSamples;
            var baseTicks = PlaybackTimeline.RoundHalfUp(_options.TimestampOffset * _timescale);
            sample.Dts      = baseTicks + PlaybackTimeline.RoundHalfUp((double)(sample.Dts + sample.Cts - baseTicks) / frame) * frame;
            sample.Cts      = 0;
            sample.Duration = frame;
        }
        var t   = Seconds(sample.Pts);
        var mid = t + (double)sample.Duration / _timescale / 2;
        _result.FirstSamplePts ??= t;
        if (!_started && mid < _bounds[_options.First] - PlaybackTimeline.BoundaryTolerance)
        {
            _result.DroppedBefore++;
            return false;
        }
        var n = SegmentOf(mid, _current);
        if (!_started)
        {
            CheckStart(t, n);
            if (n >= _options.End) { Stop(); return false; }
        }
        else
        {
            if (!await FillAudioGapAsync(sample, cancellationToken).ConfigureAwait(false)) return false;
            if (!await AdvanceAsync(n, cancellationToken).ConfigureAwait(false)) return false;
        }
        _audioNextDts = sample.Dts + sample.Duration;
        if (n == _tainted) return false;                          // a first segment that did not start on its boundary
        _segmentSamples.Add(sample);
        return true;
    }

    /// <summary> Longest hole between two audio frames that is filled with silence (longer ones stay a reported gap). </summary>
    private const double MaxAudioGapFillSeconds = 600;

    /// <summary>
    ///     A hole between the previous audio frame and <paramref name="next"/> (a copied AAC track whose source lost signal
    ///     for a while): silent frames on the 1024-sample grid fill it, assigned to their segments by midpoint like any
    ///     frame. A fragment stores only durations, so without them every frame after the hole would play early within its
    ///     segment and a hole of a whole segment left that segment unproducible (hls.js fills such holes the same way for
    ///     MPEG-TS). Only AAC-LC with a known silent frame is filled; returns false when the run reached its end.
    /// </summary>
    private async ValueTask<bool> FillAudioGapAsync(Fmp4Sample next, CancellationToken cancellationToken)
    {
        var frame = _options.AudioFrameSamples;
        if (frame <= 0 || _audioNextDts == long.MinValue || next.Dts - _audioNextDts < frame) return true;
        if (next.Dts - _audioNextDts > MaxAudioGapFillSeconds * _timescale) return true;
        if (!_silentResolved)
        {
            _silentResolved = true;
            _silentFrame = AacSilence.Frame(_result.Track?.Codec, _result.Track?.Channels ?? 0);
        }
        if (_silentFrame is not { } silent) return true;
        for (var dts = _audioNextDts; dts + frame <= next.Dts; dts += frame)
        {
            var n = SegmentOf(Seconds(dts) + (double)frame / _timescale / 2, _current);
            if (!await AdvanceAsync(n, cancellationToken).ConfigureAwait(false)) return false;
            if (n == _tainted) continue;
            _segmentSamples.Add(new Fmp4Sample { Dts = dts, Duration = frame, Size = silent.Length, Flags = next.Flags, Cts = 0 });
            await _payload.AppendAsync(silent, cancellationToken).ConfigureAwait(false);
            _result.AudioFramesFilled++;
        }
        return true;
    }

    /******************************************************************
     *  Segments
     ******************************************************************/

    /// <summary> The plan segment containing <paramref name="t"/>, searching forward from <paramref name="from"/>. </summary>
    private int SegmentOf(double t, int from)
    {
        var n = from;
        while (n + 1 < _bounds.Length && t >= _bounds[n + 1] - PlaybackTimeline.BoundaryTolerance) n++;
        return n;
    }

    private void CheckStart(double t, int n)
    {
        if (_started) return;
        _started = true;
        _current = n;
        // Audio segment 0 starts wherever the file's first audio frame is (an MP4 with an edit list, a Matroska file
        // whose first frame is at 2.5 s, the grid snap): only later segments have a boundary to land on.
        var check = _options.Kind == SplitterTrackKind.Video || n > 0;
        if (check && ExpectedStart(n) is { } e && Math.Abs(t - e) > _runStartTolerance)
        {
            _result.Issues.Add(new SplitterIssue(SplitterIssueKind.StartMismatch,
                string.Create(CultureInfo.InvariantCulture, $"run starts at {t:0.0000} but segment {n} starts at {e}"), n, t, e));
            // The seek missed: this segment would start late (a hole) or early. It is never written (its frames would play
            // after a hole); the later segments of the run start where the plan says and are written.
            _tainted = n;
        }
        if (n != _options.First)
        {
            // The first frame landed past the run's first segment altogether — a timestamp-searched preroll seek whose GOP is
            // longer than preroll + segment decodes from a keyframe at or after the next boundary. That is a late start of the
            // run's first segment too, whatever segment the frame is in, so it is reported as one (the engine then grows the
            // preroll); reporting only segment n's mismatch would never escalate it.
            if (_options.Kind == SplitterTrackKind.Video && ExpectedStart(_options.First) is { } planned && t > planned + _runStartTolerance)
                _result.Issues.Add(new SplitterIssue(SplitterIssueKind.StartMismatch,
                    string.Create(CultureInfo.InvariantCulture, $"run starts at {t:0.0000}, past segment {_options.First} at {planned}"), _options.First, t, planned));
            _result.Issues.Add(new SplitterIssue(SplitterIssueKind.MissingSyncSample,
                string.Create(CultureInfo.InvariantCulture, $"the run's first sync sample ({t:0.0000}) is in segment {n}, not {_options.First}"), _options.First));
        }
    }

    /// <summary>
    ///     Moves to segment <paramref name="n"/>, writing the current one; false when the run is finished. For video,
    ///     <paramref name="keyPts"/> is the sync sample that starts segment <paramref name="n"/>: when it is not on the
    ///     boundary (a boundary has no sync sample) the current segment ran past its end and is discarded,
    ///     and segment <paramref name="n"/> (which starts late) is not written either.
    /// </summary>
    private async Task<bool> AdvanceAsync(int n, CancellationToken cancellationToken, double? keyPts = null)
    {
        if (n == _current) return true;
        var misaligned = keyPts is { } k && _options.Kind == SplitterTrackKind.Video && ExpectedStart(n) is { } e && Misaligned(k, e);
        if (n != _current + 1 && _options.Kind == SplitterTrackKind.Audio)
        {
            // An audio gap of a whole segment or more: the current segment is complete (the next frame belongs to a later
            // one), so it is written; the segments in between have no audio and are reported.
            await FlushAsync(cancellationToken).ConfigureAwait(false);
            _result.Issues.Add(new SplitterIssue(SplitterIssueKind.MissingSyncSample,
                string.Create(CultureInfo.InvariantCulture, $"no audio in segment(s) {_current + 1}..{n - 1}"), _current + 1));
        }
        else if (n != _current + 1 || misaligned)
        {
            // Each text is formatted invariantly where its numbers are (the culture applies when a number is formatted, not to
            // the finished text).
            var message = n != _current + 1
                ? string.Create(CultureInfo.InvariantCulture, $"skipped segment(s) {_current}..{n - 1}: no sync sample at boundary {_current + 1}")
                : string.Create(CultureInfo.InvariantCulture, $"no sync sample at boundary {n} ({_bounds[n]}): the next one is at {keyPts:0.0000}; segments {_current} and {n} not written");
            _result.Issues.Add(new SplitterIssue(SplitterIssueKind.MissingSyncSample, message, _current + 1));
            DiscardSegment();
            if (misaligned) _tainted = n;
        }
        else
        {
            await FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        _current = n;
        if (_current >= _options.End)
        {
            Stop();
            return false;
        }
        return true;
    }

    /// <summary> Where a video GOP that starts segment <paramref name="n"/> must lie (null = not checked). </summary>
    private double? ExpectedStart(int n) => _options.RunStartTimes is { } starts ? (n < starts.Count ? starts[n] : null) : _bounds[n];

    /// <summary>
    ///     Whether a sync sample at <paramref name="keyPts"/> that starts a later segment of the run is not where that
    ///     segment may start. With <see cref="BoxSplitterOptions.EndAtNextSyncSample"/> (transcoded two-level and fixed
    ///     plans) any IDR inside the segment is accepted — the previous segment ends at it, so no gap opens — which covers
    ///     sparse variable-frame-rate sources whose frame gaps are longer than any fixed tolerance; it may only not be early.
    /// </summary>
    private bool Misaligned(double keyPts, double expected)
        => _options.EndAtNextSyncSample ? keyPts < expected - _startTolerance : Math.Abs(keyPts - expected) > _startTolerance;

    /// <summary> Writes the current segment and starts an empty one. </summary>
    private async Task FlushAsync(CancellationToken cancellationToken)
    {
        if (_segmentSamples.Count == 0) return;
        var n = _current;
        var samples = _segmentSamples.ToArray();
        _segmentSamples.Clear();

        var fillers = 0;
        if (_options.AnchorSegmentZero && _options.Kind == SplitterTrackKind.Video && n == 0)
            samples = AnchorFirstSegment(samples, await FirstPictureAsync(samples[0], cancellationToken).ConfigureAwait(false), out fillers);

        // Filler samples are copies of the first real sample: its bytes are written again ahead of the payload.
        var fillerSize    = fillers == 0 ? 0 : samples[fillers].Size;
        var payloadLength = _payload.Length + (long)fillers * fillerSize;
        var mdatHeader    = Fmp4Fragments.MdatHeaderSize(payloadLength);
        var moof          = new byte[Fmp4Fragments.MoofSize(samples.Length)];
        Fmp4Fragments.WriteMoof(moof, (uint)(n + 1), _trackId, samples, mdatHeader);
        var header = new byte[mdatHeader];
        Fmp4Fragments.WriteMdatHeader(header, payloadLength);

        long totalTicks = 0;
        foreach (var s in samples) totalTicks += s.Duration;
        var info = new SplitSegmentInfo(
            Index:               n,
            Bytes:               moof.Length + header.Length + payloadLength,
            Samples:             samples.Length,
            FirstPts:            Math.Round(Seconds(samples[fillers].Pts), 6),
            Duration:            Math.Round((double)totalTicks / _timescale, 6),
            PlanStart:           _bounds[n],
            SyncFirst:           samples[0].IsSync,
            ElapsedMilliseconds: _clock.ElapsedMilliseconds,
            BaseMediaDecodeTime: samples[0].Dts);

        var payload = _payload;
        var write = new SegmentWrite(n, info.Bytes, info, async (stream, ct) =>
        {
            await stream.WriteAsync(moof, ct).ConfigureAwait(false);
            await stream.WriteAsync(header, ct).ConfigureAwait(false);
            for (var i = 0; i < fillers; i++) await payload.CopyPrefixToAsync(stream, fillerSize, ct).ConfigureAwait(false);
            await payload.CopyToAsync(stream, ct).ConfigureAwait(false);
        });
        try
        {
            await _sink.WriteSegmentAsync(write, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Disk full, permissions …: stop the run now (the producer is killed) instead of draining its input.
            Fail(SplitterIssueKind.SinkFailed, $"writing segment {n.ToString(CultureInfo.InvariantCulture)} failed: {ex.Message}");
            return;
        }
        finally
        {
            _payload.Reset();
        }
        _result.Segments.Add(info);
    }

    /// <summary> Longest duration of one filler sample (a <c>trun</c> duration is 32-bit). </summary>
    private const long MaxFillerTicks = int.MaxValue;

    /// <summary> Bytes of the first sample read to find its first coded slice (parameter sets and SEI come before it). </summary>
    private const int FirstPicturePrefix = 64 * 1024;

    /// <summary> The kind of the segment's first picture (its bytes start the payload). </summary>
    private async Task<FirstPictureKind> FirstPictureAsync(Fmp4Sample first, CancellationToken cancellationToken)
    {
        if (_result.Track is not { } track) return FirstPictureKind.Unknown;
        var prefix = new byte[Math.Min(first.Size, FirstPicturePrefix)];
        var read = await _payload.ReadPrefixAsync(prefix, cancellationToken).ConfigureAwait(false);
        return NalUnits.FirstPicture(prefix.AsSpan(0, read), track);
    }

    /// <summary>
    ///     Segment-0 anchor: segment 0's <c>tfdt</c> is exactly the offset (playlist time 0), so hls.js derives
    ///     <c>initPTS</c> = offset whichever fragment it loads first.
    ///     <list type="bullet">
    ///         <item><b>Lead (the first frame is after t = 0, e.g. a file starting at 1.4 s) on an IDR:</b> filler copies
    ///               of the first sync sample are put in front of it — DTS = PTS = offset, durations covering the lead (split
    ///               into 32-bit pieces). The real first frame keeps its DTS, PTS and one-frame duration. Stretching the
    ///               first frame over the lead instead makes Chromium show frame 0 for any seek target in
    ///               [start, start + lead + one frame) and hide frames when playing from 0.</item>
    ///         <item><b>Lead on any other first picture</b> (an HEVC CRA with RASL leading pictures — a file cut at an
    ///               open-GOP keyframe —, an H.264 recovery-point I picture, another codec): the first frame is stretched
    ///               over the lead. A copy of a CRA in front of it makes the real CRA a mid-stream one whose RASL pictures
    ///               must then be decoded from references that do not exist (VideoToolbox: <c>-17694</c>, 0 frames), and
    ///               duplicate non-IDR reference pictures break H.264's <c>frame_num</c> rule. Only an IDR restarts decoding
    ///               cleanly. Transcoded rungs always start on an IDR.</item>
    ///         <item>A lead under a millisecond (timestamp rounding) still moves into the first frame.</item>
    ///         <item><b>Early start (an edit-list-trimmed MP4 whose first keyframe is presented before t = 0):</b> the
    ///               segment's decode times are compressed linearly into [offset, its end); every PTS is kept (the
    ///               composition offsets change; trun v1 carries negative ones).</item>
    ///     </list>
    /// </summary>
    private Fmp4Sample[] AnchorFirstSegment(Fmp4Sample[] samples, FirstPictureKind picture, out int fillers)
    {
        fillers = 0;
        var target = PlaybackTimeline.RoundHalfUp((_options.TimestampOffset + _bounds[0]) * _timescale);
        var first  = samples[0];
        var lead   = first.Dts - target;
        if (lead > 0 && (lead < _timescale / 1000 || !first.IsSync || picture != FirstPictureKind.Idr))
        {
            // Rounding noise (under a millisecond), or a first picture that is not an IDR: the first frame starts at the
            // anchor (its PTS kept, its duration covering the lead).
            first.Dts       = target;
            first.Cts      += lead;
            first.Duration += lead;
            return samples;
        }
        if (lead > 0)
        {
            var anchored = new List<Fmp4Sample>(samples.Length + 1);
            var dts = target;
            while (lead > 0)
            {
                var piece = Math.Min(lead, MaxFillerTicks);
                anchored.Add(new Fmp4Sample { Dts = dts, Duration = piece, Size = first.Size, Flags = first.Flags, Cts = 0, Offset = first.Offset });
                dts  += piece;
                lead -= piece;
            }
            fillers = anchored.Count;
            anchored.AddRange(samples);
            return anchored.ToArray();
        }
        if (lead < 0)
        {
            var end  = samples[^1].Dts + samples[^1].Duration;
            var span = end - first.Dts;
            var room = end - target;
            if (room < samples.Length) return samples;                   // nothing sensible to compress into
            var dts  = new long[samples.Length];
            for (var i = 0; i < samples.Length; i++)
            {
                dts[i] = target + (long)Math.Round((double)(samples[i].Dts - first.Dts) * room / span);
                if (i > 0 && dts[i] <= dts[i - 1]) dts[i] = dts[i - 1] + 1;
            }
            for (var i = 0; i < samples.Length; i++)
            {
                var pts = samples[i].Pts;
                samples[i].Dts      = dts[i];
                samples[i].Cts      = pts - dts[i];
                samples[i].Duration = (i + 1 < samples.Length ? dts[i + 1] : end) - dts[i];
            }
        }
        return samples;
    }

    private void DiscardSegment()
    {
        _held = null;
        _segmentSamples.Clear();
        _payload.Reset();
    }

    private void Stop()
    {
        _done = true;
        _result.ReachedEnd = true;
        DiscardSegment();
    }

    private void Fail(SplitterIssueKind kind, string message)
    {
        _result.Issues.Add(new SplitterIssue(kind, message));
        _done = true;
        DiscardSegment();
    }

    private double Seconds(long ticks) => (double)ticks / _timescale - _options.TimestampOffset;
}

/******************************************************************
 *  Input reader
 ******************************************************************/

/// <summary> Buffered sequential reads over the producer's stream (header reads, skips, payload copies). </summary>
internal sealed class BoxStreamReader
{
    private readonly Stream _input;
    private readonly byte[] _buffer = new byte[1 << 16];
    private int _position;
    private int _length;

    public BoxStreamReader(Stream input) => _input = input;

    /// <summary> Reads up to <paramref name="destination"/>'s length; returns fewer only at the end of input. </summary>
    public async ValueTask<int> ReadAsync(Memory<byte> destination, CancellationToken cancellationToken)
    {
        var total = 0;
        while (total < destination.Length)
        {
            if (_position == _length && !await FillAsync(cancellationToken).ConfigureAwait(false)) break;
            var take = Math.Min(destination.Length - total, _length - _position);
            _buffer.AsMemory(_position, take).CopyTo(destination[total..]);
            _position += take;
            total     += take;
        }
        return total;
    }

    /// <summary> Skips <paramref name="count"/> bytes; false when the input ends first. </summary>
    public async ValueTask<bool> SkipAsync(long count, CancellationToken cancellationToken)
    {
        while (count > 0)
        {
            if (_position == _length && !await FillAsync(cancellationToken).ConfigureAwait(false)) return false;
            var take = (int)Math.Min(count, _length - _position);
            _position += take;
            count     -= take;
        }
        return true;
    }

    /// <summary> Copies <paramref name="count"/> bytes into <paramref name="target"/>; false when the input ends first. </summary>
    public async ValueTask<bool> CopyToAsync(SegmentPayloadBuffer target, long count, CancellationToken cancellationToken)
    {
        while (count > 0)
        {
            if (_position == _length && !await FillAsync(cancellationToken).ConfigureAwait(false)) return false;
            var take = (int)Math.Min(count, _length - _position);
            await target.AppendAsync(_buffer.AsMemory(_position, take), cancellationToken).ConfigureAwait(false);
            _position += take;
            count     -= take;
        }
        return true;
    }

    private async ValueTask<bool> FillAsync(CancellationToken cancellationToken)
    {
        _position = 0;
        _length   = await _input.ReadAsync(_buffer, cancellationToken).ConfigureAwait(false);
        return _length > 0;
    }
}
