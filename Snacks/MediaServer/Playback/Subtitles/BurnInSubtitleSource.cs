using System.Collections.Concurrent;
using System.Globalization;
using Snacks.MediaServer.Playback.Engine;
using Snacks.MediaServer.Playback.Ffmpeg;
using Snacks.MediaServer.Playback.Fmp4;

namespace Snacks.MediaServer.Playback.Subtitles;

/// <summary>
///     The local <see cref="IBurnInSubtitleSource"/>: the PGS track's sidecar from
///     <see cref="VttService.GetImageTrackAsync"/> (extracted once per file version and track), its display-set index (kept
///     for the last few tracks), and per chunk a small <c>.sup</c> written by <see cref="PgsDisplaySets.WriteChunk"/>.
///     A chunk that would wait for the whole-track extraction (a whole-file demux — seconds for a multi-GB file,
///     minutes on a slow share) gets its display sets from a seeked window of the track instead
///     (<see cref="VttService.ExtractImageWindowAsync"/>), while the session's prewarm finishes the whole track for later
///     chunks.
/// </summary>
/// <remarks>
///     <para><b>Windows are used only when they define the screen.</b> A window that begins
///     inside an epoch whose start it does not hold (normal-state sets before its first epoch start were dropped), or that holds
///     no epoch start at or before the chunk's first frame, cannot tell what is on screen there: a chunk made from it would be
///     cached without a caption that was showing, for every later viewer. Such a window is read again with a longer lead
///     (<see cref="VttOptions.ImageWindowRetryLeadSeconds"/>; trusted then unless it still dropped sets), and failing that the
///     chunk waits for the whole track.</para>
///     <para><b>Clocks.</b> An embedded track carries source PTS; a <c>.sup</c> sidecar is
///     authored on the 0-based clock players show, so it is read <see cref="BurnInSubtitle.SidecarShiftSeconds"/> (the
///     container start) behind source time — the rule its <c>.srt</c> siblings follow. The chunk file's times are relative to
///     a whole second at least one second before the chunk's first frame (source time, the <c>-itsoffset</c> the argv adds
///     back), so a DVR clock past 13.25 h — where 32-bit 90 kHz PGS times wrap — still works.</para>
///     <para><b>VobSub and DVB.</b> The track is extracted once per file version as Matroska with its event
///     times, and each chunk gets a trimmed copy of it from the last event at or before its first frame (see
///     <c>MatroskaChunkAsync</c>); the chunk file is a <c>.{work id}.mks.partial</c>.</para>
///     <para><b>Failures.</b> A track that cannot be burned in for good (another format, empty, malformed or over the structure bounds
///     of <see cref="PgsDisplaySets.Index"/>) raises <see cref="BurnInUnavailableException"/>: the engine answers its
///     segments <c>422 subtitle_burnin_unavailable</c> instead of retrying forever. The file is named
///     <c>.{work id}.sup.partial</c> in the scratch folder: the executor deletes it after the run, this source deletes it when
///     writing it fails, and the transcode cache's startup cleanup removes one an interrupted run left.</para>
/// </remarks>
public sealed class BurnInSubtitleSource : IBurnInSubtitleSource
{
    private const int IndexCacheSize = 8;

    /// <summary> Display sets the cached indexes may hold together (each is ≈ 56 bytes). </summary>
    private const long IndexCacheSets = 1_000_000;

    private readonly VttService _subtitles;
    private readonly object _indexGate = new();
    private long _windowChunks;
    private long _windowsRefused;
    private readonly ConcurrentDictionary<string, (long Length, DateTime Written, PgsIndex Index, long Used)> _indexes = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, (long Length, DateTime Written, double[] Times)> _events = new(StringComparer.Ordinal);
    private long _clock;
    private long _matroskaChunks;

    /// <summary> Creates the source. </summary>
    /// <param name="subtitles"> Extracts and stores the tracks. </param>
    public BurnInSubtitleSource(VttService subtitles)
    {
        ArgumentNullException.ThrowIfNull(subtitles);
        _subtitles = subtitles;
    }

    /// <summary>
    ///     How long a chunk waits for the whole-track extraction before it reads a window of the track instead (a small file's
    ///     whole track is ready well within it).
    /// </summary>
    internal TimeSpan WholeTrackGrace { get; init; } = TimeSpan.FromMilliseconds(250);

    /// <summary> Chunks whose display sets came from a window of the track (diagnostics, tests). </summary>
    internal long WindowChunks => Interlocked.Read(ref _windowChunks);

    /// <summary> Windows read but not used because they did not define the screen at the chunk's first frame (diagnostics, tests). </summary>
    internal long WindowsRefused => Interlocked.Read(ref _windowsRefused);

    /// <summary> VobSub and DVB chunk files written (trimmed Matroska copies; diagnostics, tests). </summary>
    internal long MatroskaChunks => Interlocked.Read(ref _matroskaChunks);

    /// <inheritdoc/>
    public async Task<BurnInChunk> PrepareChunkAsync(PlaybackInput input, BurnInSubtitle subtitle, double from, double to, string directory, string name,
                                                     CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(subtitle);
        ArgumentException.ThrowIfNullOrEmpty(directory);
        ArgumentException.ThrowIfNullOrEmpty(name);
        if (!(double.IsFinite(from) && double.IsFinite(to)) || to < from) throw new ArgumentOutOfRangeException(nameof(to));
        if (subtitle.Matroska) return await MatroskaChunkAsync(input, subtitle, from, to, directory, name, cancellationToken).ConfigureAwait(false);
        var offset = OffsetFor(from);
        var clock  = TrackClock.Of(subtitle, from, to, offset);
        var path = Path.Combine(directory, "." + name + ".sup" + DirectorySegmentSink.PartialSuffix);
        Directory.CreateDirectory(directory);
        try
        {
            // The chunk's own wait on the shared extraction: cancelled when the chunk takes a window, so a session that ends
            // leaves the extraction to its prewarm alone (which ends with it).
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var whole = _subtitles.GetImageTrackAsync(input, subtitle, wait.Token);
            if (subtitle.StreamIndex != null)
            {
                if (!whole.IsCompleted && WholeTrackGrace > TimeSpan.Zero)
                    await Task.WhenAny(whole, Task.Delay(WholeTrackGrace, cancellationToken)).ConfigureAwait(false);
                if (!whole.IsCompletedSuccessfully && !FailedForGood(whole)
                    && await FromWindowAsync(input, subtitle, clock, directory, name, path, cancellationToken).ConfigureAwait(false))
                {
                    wait.Cancel();
                    _ = whole.ContinueWith(static t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                    return new BurnInChunk(path, offset);
                }
            }
            string track;
            try
            {
                track = await whole.ConfigureAwait(false);
            }
            catch (SubtitleFailedException ex)
            {
                throw new BurnInUnavailableException("The subtitle track cannot be burned in: " + ex.Message, ex);
            }
            await using (var source = new FileStream(track, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 1 << 16))
            {
                PgsIndex index;
                try
                {
                    index = IndexOf(track, source, clock.ExpectedStart);
                }
                catch (PgsFormatException ex)
                {
                    throw new BurnInUnavailableException("The subtitle track cannot be burned in: " + ex.Message, ex);
                }
                await using var output = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16);
                PgsDisplaySets.WriteChunk(source, index, clock.From, clock.To, clock.Offset, output);
            }
            return new BurnInChunk(path, offset);
        }
        catch
        {
            // A failed write (disk full, a track changing under the read) leaves no scratch file behind.
            TryDelete(path);
            throw;
        }
    }

    /// <summary>
    ///     A VobSub or DVB chunk's subtitle file — a trimmed Matroska copy of the track extracted once per file
    ///     version (<see cref="VttService.GetImageTrackAsync"/>), from the last event that starts at or before the chunk's first
    ///     frame (<see cref="TrimRange"/>; an event still on screen there is drawn, one that ended is cleared by its own duration
    ///     or, DVB, its empty page), its time 0 being that event, which the chunk's <c>-itsoffset</c> puts back on the source clock
    ///     0.5–1.5 ms early, on whole milliseconds (<see cref="MatroskaClock"/>: an event or a clear at the exact time of a frame
    ///     shows on that frame). The trim reads only the
    ///     small track file (a few hundredths of a second). No window of the video is read for these formats: a chunk that comes
    ///     before the whole-track extraction is done waits for it (the session's prewarm started it at create).
    /// </summary>
    private async Task<BurnInChunk> MatroskaChunkAsync(PlaybackInput input, BurnInSubtitle subtitle, double from, double to, string directory, string name,
                                                       CancellationToken cancellationToken)
    {
        var shift = subtitle.StreamIndex == null ? subtitle.SidecarShiftSeconds : 0;   // a sidecar's clock is the source's minus its shift
        var path  = Path.Combine(directory, "." + name + ".mks" + DirectorySegmentSink.PartialSuffix);
        Directory.CreateDirectory(directory);
        try
        {
            string track;
            try
            {
                track = await _subtitles.GetImageTrackAsync(input, subtitle, cancellationToken).ConfigureAwait(false);
            }
            catch (SubtitleFailedException ex)
            {
                throw new BurnInUnavailableException("The subtitle track cannot be burned in: " + ex.Message, ex);
            }
            var events = EventsOf(track);
            if (events.Length == 0) throw new BurnInUnavailableException("The subtitle track cannot be burned in: it has no pictures.");
            var (trimFrom, trimTo, offset) = MatroskaClock(events, from - shift, to - shift, shift);
            // A track with no event past the read end gets its copy's last event once more at the copy's end.
            double? sentinel = NeedsSentinel(events, to - shift) ? events.Last(e => e >= trimFrom - 1e-6 && e < trimTo) : null;
            await _subtitles.TrimImageTrackAsync(track, trimFrom, trimTo, path, cancellationToken, sentinel).ConfigureAwait(false);
            Interlocked.Increment(ref _matroskaChunks);
            return new BurnInChunk(path, offset);
        }
        catch
        {
            TryDelete(path);
            throw;
        }
    }

    /// <summary>
    ///     The range of a VobSub or DVB track a chunk over track times <c>[<paramref name="from"/>,
    ///     <paramref name="to"/>)</c> needs: from the last event that starts before <paramref name="from"/> (it may still be on
    ///     screen there; a later one replaces it), to a second past <paramref name="to"/>. When no event starts before
    ///     <paramref name="from"/>, the copy starts a second before the first event at or after it: an event on the copy's very
    ///     first timestamp lost its first frame (measured: an event starting at 2.000 s was drawn from 2.042 s). The range always
    ///     holds at least one event (ffmpeg writes no readable Matroska file without a packet).
    /// </summary>
    /// <remarks>
    ///     And to past the first event after the read end (<see cref="SentinelMargin"/>
    ///     past it), as a PGS chunk's file holds the first display set at or after it (<see cref="PgsDisplaySets.Window"/>): the
    ///     overlay then has a subtitle frame after every video frame and never waits for the subtitle input's end. FFmpeg 7.1
    ///     (fftools <c>ffmpeg_filter.c</c> <c>sub2video_frame</c>) drops a subtitle input's end that reaches the filtergraph
    ///     before its first video frame configured it, and its scheduler starts the demuxers before it first chokes them
    ///     (<c>ffmpeg_sched.c</c> <c>sch_start</c>): the small copy could be read to its end in that window — the overlay then
    ///     waited forever for that end and the scheduler kept the video's demuxer choked (measured: 2 hangs in 300 runs of the
    ///     ten join chunks, more under load; every hung run read the copy to its end before the graph was configured). A track
    ///     with no event past the read end gets a sentinel instead (<see cref="NeedsSentinel"/>).
    /// </remarks>
    /// <param name="events"> The track's event times (ascending, at least one). </param>
    /// <param name="from"> Track time of the chunk's first output frame. </param>
    /// <param name="to"> Track time the chunk reads to. </param>
    internal static (double From, double To) TrimRange(IReadOnlyList<double> events, double from, double to)
    {
        ArgumentNullException.ThrowIfNull(events);
        if (events.Count == 0) throw new ArgumentException("A track has at least one event.", nameof(events));
        double? before = null;
        var next = events[^1];
        foreach (var at in events)
        {
            if (at < from - 1e-6) { before = at; continue; }
            next = at;
            break;
        }
        var start = before ?? Math.Max(0, Math.Min(from, next) - 1);
        var first = before ?? next;
        var end = Math.Max(to + 1, first + 0.001);
        foreach (var at in events)
        {
            if (at <= to + SentinelMargin) continue;
            end = Math.Max(end, at + 0.001);
            break;
        }
        return (start, end);
    }

    /// <summary>
    ///     How far past a chunk's read end an event must start to be the subtitle frame after its last video
    ///     frame (an event is written up to 1.5 ms before its time: <see cref="MatroskaClock"/>).
    /// </summary>
    internal const double SentinelMargin = 0.002;

    /// <summary>
    ///     Whether a chunk reading to track time <paramref name="to"/> needs a sentinel — the track has no event
    ///     past it (<see cref="TrimRange"/>), so its copy gets its last event once more at the copy's end
    ///     (<see cref="VttService.TrimImageTrackAsync"/>), after every frame the chunk reads.
    /// </summary>
    /// <param name="events"> The track's event times (ascending). </param>
    /// <param name="to"> Track time the chunk reads to. </param>
    internal static bool NeedsSentinel(IReadOnlyList<double> events, double to) => !events.Any(e => e > to + SentinelMargin);

    /// <summary>
    ///     The range of a VobSub or DVB track a chunk copies (<see cref="TrimRange"/>) and the chunk
    ///     file's <c>-itsoffset</c>, both on whole milliseconds — Matroska's time base, into which ffmpeg also rounds an
    ///     <c>-itsoffset</c>. Every packet lands 0.5–1.5 ms before its own time on the source clock, as the PGS writer's
    ///     <see cref="PgsDisplaySets.DisplayLead"/> does on the 90 kHz clock: a subtitle at the exact time of a frame shows on that
    ///     frame or the next one, varying by build. A lead below a millisecond rounds away in that time base (an offset of 1.9995 s
    ///     is applied as 2.000 s): an event that starts on a chunk's first frame would then sit on that frame's exact time, which
    ///     FFmpeg 7.1 draws one frame late and 8.1 on time. The copy starts on a whole millisecond
    ///     (rebased to it, its packets keep their exact times), and at least 1 ms into an embedded track, so the offset stays
    ///     ≥ 0 — an event in the first millisecond of an embedded track is the one case left unshifted.
    /// </summary>
    /// <param name="events"> The track's event times (ascending, at least one; whole milliseconds, as Matroska stores them). </param>
    /// <param name="from"> Track time of the chunk's first output frame. </param>
    /// <param name="to"> Track time the chunk reads to. </param>
    /// <param name="shift"> Source time of the track's time 0 (a sidecar's <see cref="BurnInSubtitle.SidecarShiftSeconds"/>; 0 embedded). </param>
    /// <returns> The copy's range on the track clock, and the source time its time 0 is put at. </returns>
    internal static (double From, double To, double Offset) MatroskaClock(IReadOnlyList<double> events, double from, double to, double shift)
    {
        var (start, end) = TrimRange(events, from, to);
        var startMs = Math.Floor(start * 1000 + 1e-6);                        // an event's own time stays itself
        var zeroMs  = Math.Max(0, Math.Ceiling(0.5 - shift * 1000));          // the first whole ms whose offset is ≥ 0
        if (startMs < zeroMs && !events.Any(e => e * 1000 >= startMs - 1e-6 && e * 1000 < zeroMs - 1e-6)) startMs = zeroMs;
        var offsetMs = Math.Max(0, Math.Floor(startMs + shift * 1000 - 0.5));  // the whole ms 0.5–1.5 ms before the copy's time 0
        return (startMs / 1000, end, offsetMs / 1000);
    }

    /// <summary> The event times of an extracted VobSub or DVB track, cached per (path, length, write time). </summary>
    private double[] EventsOf(string track)
    {
        var info = new FileInfo(track);
        if (_events.TryGetValue(track, out var cached) && cached.Length == info.Length && cached.Written == info.LastWriteTimeUtc) return cached.Times;
        var times = VttService.ReadEventList(track);
        if (_events.Count >= IndexCacheSize) _events.Clear();
        _events[track] = (info.Length, info.LastWriteTimeUtc, times);
        return times;
    }

    /// <summary> Whether the whole-track extraction already failed for good (no window can help: the track is not burnable). </summary>
    private static bool FailedForGood(Task<string> whole) => whole.IsFaulted && whole.Exception?.InnerException is SubtitleFailedException;

    /// <summary>
    ///     Writes the chunk's file from a seeked window of the track when a window defines the screen at the chunk's
    ///     first frame: with <see cref="VttOptions.ImageWindowLeadSeconds"/>, else once more with
    ///     <see cref="VttOptions.ImageWindowRetryLeadSeconds"/>. False when no window is usable (the caller waits for the whole
    ///     track).
    /// </summary>
    private async Task<bool> FromWindowAsync(PlaybackInput input, BurnInSubtitle subtitle, TrackClock clock, string directory, string name, string path,
                                             CancellationToken cancellationToken)
    {
        var leads = new[] { _subtitles.Options.ImageWindowLeadSeconds, _subtitles.Options.ImageWindowRetryLeadSeconds }.Where(l => l > 0).Distinct().ToArray();
        var longest = leads.Length == 0 ? 0 : leads.Max();
        foreach (var lead in leads)
        {
            var window = Path.Combine(directory, "." + name + ".window.sup" + DirectorySegmentSink.PartialSuffix);
            try
            {
                if (!await _subtitles.ExtractImageWindowAsync(input, subtitle, clock.From, clock.To, window, cancellationToken, lead).ConfigureAwait(false)) return false;
                await using var source = new FileStream(window, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 1 << 16);
                var all  = PgsDisplaySets.Index(source, clock.ExpectedStart);
                var kept = PgsDisplaySets.FromFirstEpoch(all);
                if (!Defines(all, kept, clock, lead, lead >= longest, subtitle.SourceStartSeconds))
                {
                    Interlocked.Increment(ref _windowsRefused);
                    continue;
                }
                await using (var output = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16))
                    PgsDisplaySets.WriteChunk(source, kept, clock.From, clock.To, clock.Offset, output);
                Interlocked.Increment(ref _windowChunks);
                return true;
            }
            catch (Exception ex) when (ex is SubtitleUnavailableException or PgsFormatException or IOException)
            {
                return false;
            }
            finally
            {
                TryDelete(window);
            }
        }
        return false;
    }

    /// <summary>
    ///     Whether a window's sets define the screen at the chunk's first frame: its first epoch start (or acquisition point) is
    ///     at or before that frame — every set it dropped came before and changes nothing — or it dropped nothing and either read
    ///     from the file's start or is the longest window (a caption on screen for longer than that lead without a single
    ///     display set is not a real track).
    /// </summary>
    internal static bool Defines(PgsIndex all, PgsIndex kept, TrackClock clock, double lead, bool longest, double sourceStart)
    {
        var from = PgsDisplaySets.Ticks(clock.From);
        if (kept.Sets.Count > 0 && kept.Sets[0].State != PgsCompositionState.Normal && kept.Sets[0].Pts <= from) return true;
        if (all.Sets.Count != kept.Sets.Count) return false;
        var fromStart = clock.SourceFrom - lead <= sourceStart + 0.001;
        return fromStart || longest;
    }

    /// <summary> The <c>-itsoffset</c> of a chunk starting at source time <paramref name="from"/>: a whole second, at least 1 s before it, ≥ 0. </summary>
    /// <param name="from"> Source time of the chunk's first output frame. </param>
    public static double OffsetFor(double from) => Math.Max(0, Math.Floor(from) - 1);

    /// <summary> The cached index of <paramref name="track"/> (rebuilt when the file changed), reading it from <paramref name="source"/> otherwise. </summary>
    private PgsIndex IndexOf(string track, FileStream source, double expectedStart)
    {
        var info = new FileInfo(track);
        var key = track + "|" + expectedStart.ToString("R", CultureInfo.InvariantCulture);
        var stamp = Interlocked.Increment(ref _clock);
        if (_indexes.TryGetValue(key, out var cached) && cached.Length == info.Length && cached.Written == info.LastWriteTimeUtc)
        {
            _indexes[key] = cached with { Used = stamp };
            return cached.Index;
        }
        // One build at a time (else concurrent chunks of a new track would build it once each).
        lock (_indexGate)
        {
            if (_indexes.TryGetValue(key, out cached) && cached.Length == info.Length && cached.Written == info.LastWriteTimeUtc) return cached.Index;
            source.Seek(0, SeekOrigin.Begin);
            var index = PgsDisplaySets.Index(source, expectedStart);
            _indexes[key] = (info.Length, info.LastWriteTimeUtc, index, stamp);
            while (_indexes.Count > 1 && (_indexes.Count > IndexCacheSize || _indexes.Values.Sum(e => (long)e.Index.Sets.Count) > IndexCacheSets))
            {
                var oldest = _indexes.Where(e => e.Key != key).OrderBy(e => e.Value.Used).First().Key;
                _indexes.TryRemove(oldest, out _);
            }
            return index;
        }
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* removed at startup */ }
    }

    /// <inheritdoc/>
    public override string ToString() => string.Create(CultureInfo.InvariantCulture, $"BurnInSubtitleSource({_indexes.Count} indexes)");
}

/// <summary>
///     A chunk's range on its track's clock: source time for an embedded track, source time minus
///     <see cref="BurnInSubtitle.SidecarShiftSeconds"/> for a sidecar.
/// </summary>
/// <param name="From"> Track time of the chunk's first output frame. </param>
/// <param name="To"> Track time the chunk reads to. </param>
/// <param name="Offset"> Track time of PTS 0 in the chunk file (the source-time <c>-itsoffset</c> minus the shift; may be negative). </param>
/// <param name="ExpectedStart"> Track time of the source's start (where its 32-bit times are unwrapped from). </param>
/// <param name="SourceFrom"> Source time of the chunk's first output frame. </param>
internal readonly record struct TrackClock(double From, double To, double Offset, double ExpectedStart, double SourceFrom)
{
    /// <summary> The clock of <paramref name="subtitle"/> for a chunk over source times <c>[from, to)</c> with <c>-itsoffset</c> <paramref name="offset"/>. </summary>
    public static TrackClock Of(BurnInSubtitle subtitle, double from, double to, double offset)
    {
        var shift = subtitle.StreamIndex == null ? subtitle.SidecarShiftSeconds : 0;
        return new TrackClock(from - shift, to - shift, offset - shift, Math.Max(0, subtitle.SourceStartSeconds - shift), from);
    }
}
