using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using SkiaSharp;
using Snacks.MediaServer.Data;
using Snacks.MediaServer.Playback.Ffmpeg;
using Snacks.MediaServer.Playback.Keyframes;
using Snacks.MediaServer.Playback.Timeline;

namespace Snacks.MediaServer.Playback.Extras;

/// <summary> How a background ffmpeg ended (judged by the CPU time it got, <see cref="FfmpegWatch"/>). </summary>
internal enum KeyframeDecodeEnd
{
    /// <summary> ffmpeg ran to its end (entries without a frame decoded nothing). </summary>
    Finished,

    /// <summary> It used more CPU time in all than its limit (no healthy run needs that much): a failure, never published. </summary>
    OverBudget,

    /// <summary> It used the stall limit's CPU time without progress: ffmpeg is stuck (a failure). </summary>
    Stalled,

    /// <summary> No progress for the idle limit of wall-clock time (too little CPU, or blocked on I/O): defer, never publish. </summary>
    Starved,

    /// <summary>
    ///     ffmpeg ran to its end, but entries are left without a frame because it could not read the file part way — an entry
    ///     could not be opened or demuxing failed (the concat demuxer reopens the file per entry and exits 0 when it is gone), or the
    ///     job found the file out of reach meanwhile (a rename, a share reconnecting): defer, never publish.
    /// </summary>
    Unreadable,
}

/// <summary> What <see cref="KeyframeDecoder.DecodeAsync"/> got. </summary>
/// <param name="Filled"> Which entries got a frame. </param>
/// <param name="End"> How the decode ended. </param>
/// <param name="Advanced">
///     Whether any frame came out (a deferral after progress does not count in a row). An
///     <see cref="KeyframeDecodeEnd.Unreadable"/> decode's frames are not progress (<see cref="KeyframeDecoder.Deferral(KeyframeDecodeEnd, bool, string)"/>).
/// </param>
internal sealed record KeyframeDecodeResult(bool[] Filled, KeyframeDecodeEnd End, bool Advanced = false);

/// <summary>
///     Decodes chosen keyframes of a file — and only those — for the background media jobs (trickplay tiles, a preview's
///     luma samples, a resume frame): one ffmpeg over a concat script with one entry per keyframe (<c>inpoint = k − margin</c>,
///     <c>outpoint = k + 0.05</c>, <c>duration</c> <see cref="EntrySpacing"/>), <c>-copyts -skip_frame nokey</c>, so each decoded
///     frame's time names its entry (never its order; <c>showinfo</c> reports it) and the frame nearest the entry's own keyframe
///     wins. Raw frames of a fixed size come out on stdout. Measured: a 2 h 1080p Matroska's 721 keyframes in ≈ 4 s; an
///     MP4 re-parses its index once per entry (≈ 16 s for the same). Entries that decoded nothing are read once more with
///     a longer tail (<see cref="RetryTail"/>), and a decode its file cut short ends <see cref="KeyframeDecodeEnd.Unreadable"/>.
///     A frame is an entry's only when it is nearer that entry's keyframe than any other keyframe of the file's
///     index (<see cref="OwnWindows"/>), so an entry whose keyframe decodes nothing is never filled from a neighbour either pass reached.
/// </summary>
internal static partial class KeyframeDecoder
{
    /// <summary> Seconds of playback time between two concat entries' timestamps (far apart, so every frame names its entry). </summary>
    public const double EntrySpacing = 1000;

    /// <summary> How far past a keyframe an entry reads. </summary>
    public const double EntryTail = 0.05;

    /// <summary>
    ///     How far past its keyframe an entry that decoded nothing is read again. An entry ends at the first packet of any
    ///     stream whose DTS reaches its <c>outpoint</c>, and MPEG-TS hands out a keyframe's PES only when the next video PES starts:
    ///     audio packets placed before that end a 0.05 s entry first (12 fps / 2 s GOP TS: 17 of 60 keyframes with AAC, all with
    ///     AC-3 + MP2). 0.2 s fixed every AAC file measured and 0.5 s every file tried; the nearest frame still wins, so reaching
    ///     the next keyframe stays correct.
    /// </summary>
    public const double RetryTail = 1.0;

    /// <summary>
    ///     Runs one ffmpeg over <paramref name="keyframes"/> (source PTS) of <paramref name="context"/>'s file through
    ///     <paramref name="chain"/> (a filter chain ending in frames of <paramref name="frameBytes"/> bytes in
    ///     <paramref name="pixelFormat"/>) and calls <paramref name="onFrame"/> with the entry index and the frame each time a frame
    ///     nearer that entry's keyframe arrives (the buffer is reused: copy what you keep). Returns which entries got a frame and how
    ///     the decode ended. The process is adopted by the job (lowest priority, killed with it) and watched by an
    ///     <see cref="FfmpegWatch"/> under <paramref name="limits"/> (CPU time, not wall-clock time, decides that it
    ///     is stuck or over budget — a failure; no frame for the idle limit is <see cref="KeyframeDecodeEnd.Starved"/> — the caller
    ///     defers and publishes nothing). Entries left without a frame by a decode that ran to its end are decoded once more
    ///     in a second ffmpeg (the searched-seek margin and <see cref="RetryTail"/>); a decode the file cut short —
    ///     <see cref="KeyframeDecodeEnd.Unreadable"/> — is never retried (the caller defers). In both passes an entry
    ///     takes only a frame within half the gap to the nearest other keyframe of <paramref name="index"/> (its own keyframe, never a
    ///     neighbour the entry or its longer retry reached).
    /// </summary>
    /// <param name="context"> The job (scratch folder, ffmpeg, process adoption). </param>
    /// <param name="keyframes"> The keyframes to decode, in entry order. </param>
    /// <param name="index"> The file's keyframes (ascending; the keyframe index the entries were chosen from). </param>
    /// <param name="margin"> How far before each keyframe an entry starts (the searched-seek margin for MPEG-TS and the like). </param>
    /// <param name="chain"> The filter chain (scale, tone map …) after decoding; <c>showinfo</c> is appended. </param>
    /// <param name="pixelFormat"> The raw output pixel format (<c>rgba</c>, <c>gray</c>). </param>
    /// <param name="frameBytes"> Bytes of one output frame. </param>
    /// <param name="onFrame"> Called with (entry, frame) for each better frame of an entry. </param>
    /// <param name="limits"> The ffmpeg's CPU, stall and idle limits (each ffmpeg's own). </param>
    /// <param name="logger"> Logger (a stop is logged at debug). </param>
    /// <param name="cancellationToken"> The job's token. </param>
    /// <param name="allowSingleOpen">
    ///     Whether an MP4/MOV may be read in one pass (<see cref="SingleOpenFits"/>); false = always the concat entries.
    /// </param>
    public static async Task<KeyframeDecodeResult> DecodeAsync(IMediaJobContext context, IReadOnlyList<double> keyframes, IReadOnlyList<double> index, double margin,
                                                               string chain, string pixelFormat, int frameBytes, Action<int, byte[]> onFrame, FfmpegLimits limits,
                                                               Microsoft.Extensions.Logging.ILogger? logger, CancellationToken cancellationToken, bool allowSingleOpen = true)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(keyframes);
        ArgumentNullException.ThrowIfNull(index);
        ArgumentNullException.ThrowIfNull(onFrame);
        ArgumentNullException.ThrowIfNull(limits);
        var own = OwnWindows(keyframes, index);
        // An MP4/MOV whose keyframes are about as sparse as the entries is read in one pass — its sample tables parsed once, not
        // once per entry (read per entry, a 2 h MP4's first trickplay takes ≈ 13–16 s against ≈ 4 s for the same Matroska).
        var first = allowSingleOpen && SingleOpenFits(context.File.Container, keyframes, index)
            ? await RunSingleOpenAsync(context, keyframes, own, chain, pixelFormat, frameBytes, onFrame, limits, logger, cancellationToken).ConfigureAwait(false)
            : await RunAsync(context, keyframes, own, margin, EntryTail, chain, pixelFormat, frameBytes, onFrame, limits, logger, cancellationToken).ConfigureAwait(false);
        if (first.End != KeyframeDecodeEnd.Finished || first.Filled.All(f => f)) return first;

        // The entries that decoded nothing, once more from the searched-seek margin to RetryTail past their keyframe.
        var missing = Enumerable.Range(0, keyframes.Count).Where(i => !first.Filled[i]).ToList();
        var again = await RunAsync(context, missing.Select(i => keyframes[i]).ToList(), missing.Select(i => own[i]).ToArray(),
                                   Math.Max(margin, PlaybackTimeline.SearchSeekMargin), RetryTail, chain, pixelFormat,
                                   frameBytes, (entry, frame) => onFrame(missing[entry], frame), limits, logger, cancellationToken).ConfigureAwait(false);
        var filled = first.Filled.ToArray();
        for (var i = 0; i < missing.Count; i++) filled[missing[i]] = again.Filled[i];
        return new KeyframeDecodeResult(filled, again.End, first.Advanced || again.Advanced);
    }

    /// <summary>
    ///     One ffmpeg of <see cref="DecodeAsync"/>: entries from <paramref name="margin"/> before to <paramref name="tail"/> past each
    ///     keyframe; an entry takes a frame only nearer its keyframe than <paramref name="own"/> (<see cref="OwnWindows"/>).
    /// </summary>
    private static async Task<KeyframeDecodeResult> RunAsync(IMediaJobContext context, IReadOnlyList<double> keyframes, double[] own, double margin, double tail,
                                                             string chain, string pixelFormat, int frameBytes, Action<int, byte[]> onFrame, FfmpegLimits limits,
                                                             Microsoft.Extensions.Logging.ILogger? logger, CancellationToken cancellationToken)
    {
        if (keyframes.Count == 0) return new KeyframeDecodeResult([], KeyframeDecodeEnd.Finished);
        var list = Path.Combine(context.ScratchDirectory, "keyframes-" + Guid.NewGuid().ToString("N")[..8] + ".ffconcat");
        await File.WriteAllTextAsync(list, ConcatList(context.File.Path, keyframes, margin, tail), new UTF8Encoding(false), cancellationToken).ConfigureAwait(false);
        // Each entry's own keyframe is presented this long after its inpoint (the margin, less near the start of the file).
        var expected = keyframes.Select(k => k - Math.Max(0, k - margin)).ToArray();
        try
        {
            return await RunFfmpegAsync(context, Arguments(list, chain, pixelFormat), keyframes.Count, own, frameBytes, onFrame, limits, logger, cancellationToken,
                                        pts =>
                                        {
                                            var entry = (int)Math.Floor((pts + EntrySpacing / 2) / EntrySpacing);
                                            return entry < 0 || entry >= keyframes.Count ? null : (entry, Math.Abs(pts - entry * EntrySpacing - expected[entry]));
                                        }).ConfigureAwait(false);
        }
        finally
        {
            try { File.Delete(list); } catch (IOException) { /* the scratch folder goes with the job */ }
        }
    }

    /******************************************************************
     *  One pass over an MP4/MOV
     ******************************************************************/

    /// <summary> Indexed keyframes per entry at most for a one-pass read: every keyframe in the range is decoded (and filtered). </summary>
    public const int SingleOpenKeyframesPerEntry = 3;

    /// <summary>
    ///     Whether the entries of <paramref name="keyframes"/> are read in one pass — an MP4/MOV (the concat demuxer
    ///     reopens such a file and parses its sample tables once per entry), two entries or more, and at most
    ///     <see cref="SingleOpenKeyframesPerEntry"/> indexed keyframes per entry between the first and the last (the pass decodes them
    ///     all: keyframes about as far apart as the thumbnails, as most encodes are).
    /// </summary>
    /// <param name="container"> The probed container. </param>
    /// <param name="keyframes"> The entries' keyframes. </param>
    /// <param name="index"> The file's keyframes (ascending). </param>
    internal static bool SingleOpenFits(string? container, IReadOnlyList<double> keyframes, IReadOnlyList<double> index)
    {
        if (keyframes.Count < 2 || (container ?? "").ToLowerInvariant() is not ("mp4" or "mov" or "m4v" or "3gp")) return false;
        double low = double.MaxValue, high = double.MinValue;
        foreach (var keyframe in keyframes) (low, high) = (Math.Min(low, keyframe), Math.Max(high, keyframe));
        var inRange = 0;
        foreach (var keyframe in index)
            if (keyframe >= low - SameKeyframe && keyframe <= high + SameKeyframe) inRange++;
        return inRange <= SingleOpenKeyframesPerEntry * keyframes.Count;
    }

    /// <summary>
    ///     The ffmpeg argv of a one-pass read (argv only, never a shell): keyframes only at the demuxer (<c>-discard nokey</c>: the
    ///     other samples are never read) and the decoder, from just before <paramref name="from"/> to just after <paramref name="to"/>,
    ///     one thread, raw frames of <paramref name="pixelFormat"/> to stdout. The frames keep their source PTS (<c>-copyts</c>);
    ///     <c>-ss</c>/<c>-to</c> count from the container's start (<paramref name="start"/>), as ffmpeg reads them.
    /// </summary>
    /// <param name="path"> The source file. </param>
    /// <param name="start"> The container start (source PTS of the first packet). </param>
    /// <param name="from"> The first entry's keyframe (source PTS). </param>
    /// <param name="to"> The last entry's keyframe (source PTS). </param>
    /// <param name="chain"> The filter chain; <c>showinfo</c> is appended. </param>
    /// <param name="pixelFormat"> The raw output pixel format. </param>
    public static IReadOnlyList<string> SingleOpenArguments(string path, double start, double from, double to, string chain, string pixelFormat) =>
    [
        "-hide_banner", "-nostdin", "-nostats", "-loglevel", "info",
        "-copyts", "-threads", "1", "-skip_frame", "nokey", "-discard", "nokey",
        "-ss", PlaybackTimeline.Seconds(Math.Max(0, from - start - 0.5)), "-to", PlaybackTimeline.Seconds(Math.Max(0, to - start) + 0.5),
        "-i", PlaybackBinaries.FileUrl(path),
        "-map", "0:v:0", "-an", "-sn", "-dn",
        "-filter_threads", "1", "-vf", chain + ",showinfo",
        "-fps_mode", "passthrough", "-f", "rawvideo", "-pix_fmt", pixelFormat, "pipe:1",
    ];

    /// <summary> One pass over the file: each frame is the entry whose keyframe it is nearest (frames of other keyframes are dropped). </summary>
    private static Task<KeyframeDecodeResult> RunSingleOpenAsync(IMediaJobContext context, IReadOnlyList<double> keyframes, double[] own, string chain, string pixelFormat,
                                                                 int frameBytes, Action<int, byte[]> onFrame, FfmpegLimits limits,
                                                                 Microsoft.Extensions.Logging.ILogger? logger, CancellationToken cancellationToken)
    {
        var sorted = keyframes.Select((keyframe, entry) => (Keyframe: keyframe, Entry: entry)).OrderBy(k => k.Keyframe).ToArray();
        var times  = sorted.Select(k => k.Keyframe).ToArray();
        var start  = context.File.StartTimeSeconds is { } s && double.IsFinite(s) ? s : 0;
        return RunFfmpegAsync(context, SingleOpenArguments(context.File.Path, start, times[0], times[^1], chain, pixelFormat), keyframes.Count, own, frameBytes, onFrame,
                              limits, logger, cancellationToken,
                              pts =>
                              {
                                  var at = Array.BinarySearch(times, pts);
                                  if (at < 0)
                                  {
                                      at = ~at;
                                      if (at == times.Length || (at > 0 && pts - times[at - 1] < times[at] - pts)) at--;
                                  }
                                  return (sorted[at].Entry, Math.Abs(pts - times[at]));
                              });
    }

    /// <summary>
    ///     Runs one keyframe-decoding ffmpeg (<paramref name="arguments"/>): each raw frame on stdout is paired with its <c>showinfo</c>
    ///     time, <paramref name="locate"/> names its entry and how far it lies from that entry's keyframe, and an entry takes a frame
    ///     only nearer its keyframe than <paramref name="own"/> and than any frame before (<see cref="OwnWindows"/>).
    /// </summary>
    private static async Task<KeyframeDecodeResult> RunFfmpegAsync(IMediaJobContext context, IReadOnlyList<string> arguments, int entries, double[] own, int frameBytes,
                                                                   Action<int, byte[]> onFrame, FfmpegLimits limits, Microsoft.Extensions.Logging.ILogger? logger,
                                                                   CancellationToken cancellationToken, Func<double, (int Entry, double Distance)?> locate)
    {
        var filled = new bool[entries];
        if (entries == 0) return new KeyframeDecodeResult(filled, KeyframeDecodeEnd.Finished);
        // The looks at the file that found it out of reach so far (a blip earlier in the job never taints this decode).
        var sightings = context.FileUnreachableSightings();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        // Started (adopted by the job: lowest priority, killed with it) and stopped through MediaProcess; the loop below
        // pairs its frames with their times.
        using var process = MediaProcess.Start(new ProcessSpec { FileName = context.FfmpegPath, Arguments = arguments, Started = context.Adopt });
        using var kill = limit.Token.Register(() => MediaProcess.TryKill(process));
        // CPU time decides "stuck" and "over budget" (failures); only no frame for the idle limit of wall-clock
        // time — starved or blocked — defers (an idle-priority decode behind busy encoders is slow, not broken).
        var watch = new FfmpegWatch(process, limits, limit);

        var times = Channel.CreateUnbounded<double>();
        var stderr = Task.Run(() => ReadTimesAsync(process.StandardError, times.Writer), CancellationToken.None);
        var readFailed = false;
        var best = new double[entries];
        Array.Fill(best, double.MaxValue);
        var frame = new byte[frameBytes];
        var stdout = process.StandardOutput.BaseStream;
        try
        {
            while (await ReadFrameAsync(stdout, frame, limit.Token).ConfigureAwait(false))
            {
                watch.Progress();
                // Also checked per frame, not only by the watchdog (whose callback a busy thread pool may run late).
                if (watch.OverBudget()) break;
                if (!await times.Reader.WaitToReadAsync(limit.Token).ConfigureAwait(false) || !times.Reader.TryRead(out var pts)) break;
                if (locate(pts) is not { } found) continue;
                // A frame farther off than its entry's own keyframe is another keyframe (read before the inpoint, or after it). One
                // nearer another indexed keyframe is that one — never the entry's (it stays unfilled, and is counted so).
                var (entry, distance) = found;
                if (distance >= best[entry] || distance >= own[entry]) continue;
                best[entry]   = distance;
                filled[entry] = true;
                onFrame(entry, frame);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            logger?.LogDebug("Media jobs: decoding keyframes of file {FileId} stopped: {End}", context.File.Id, watch.End);
        }
        finally
        {
            await watch.DisposeAsync().ConfigureAwait(false);
            await MediaProcess.StopAsync(process, TimeSpan.FromSeconds(10)).ConfigureAwait(false);   // killed; reaped by the job after it
            try { readFailed = await stderr.ConfigureAwait(false); } catch (IOException) { /* closed */ }
            PlaybackProcess.DisposeStreams(process);
        }
        var end = watch.End;
        // ffmpeg exits 0 when the concat demuxer cannot reopen the file for an entry, so "finished" with entries left over is
        // only an answer when it read the whole file: an availability error on stderr, or a look at the file (one made now
        // included) that found it out of reach during the decode, means it was cut short — never neighbour-filled or published.
        if (end == KeyframeDecodeEnd.Finished && filled.Any(f => !f) && (readFailed || context.FileUnreachableSightings(lookNow: true) != sightings))
        {
            end = KeyframeDecodeEnd.Unreadable;
            logger?.LogDebug("Media jobs: decoding keyframes of file {FileId} was cut short: the file could not be read", context.File.Id);
        }
        cancellationToken.ThrowIfCancellationRequested();
        return new KeyframeDecodeResult(filled, end, watch.Advanced);
    }

    /// <summary>
    ///     The interruption a starved ffmpeg — or a decode its file cut short — turns into: the job is
    ///     deferred — nothing is published, no attempt is counted, and a starved run that produced output first does not count
    ///     toward the in-a-row limit; null for any other end. A run its file cut short never counts as progress,
    ///     whatever came out first (nothing of the unit is kept, and it is queued again at once: a read error that persists ends in a
    ///     failure after <see cref="MediaJobOptions.MaxDeferrals"/> in a row instead of re-reading the unit up to
    ///     <see cref="MediaJobOptions.MaxDeferralsInAll"/> times).
    /// </summary>
    /// <param name="end"> How it ended. </param>
    /// <param name="advanced"> Whether it produced output first. </param>
    /// <param name="what"> What was being made (diagnostics). </param>
    public static MediaJobInterruptedException? Deferral(KeyframeDecodeEnd end, bool advanced, string what) => end switch
    {
        KeyframeDecodeEnd.Starved    => new MediaJobInterruptedException(MediaJobInterruption.Deferred, what + " made no progress for too long (starved of CPU or blocked on its file)")
                                        { Advanced = advanced },
        KeyframeDecodeEnd.Unreadable => new MediaJobInterruptedException(MediaJobInterruption.Deferred, what + " could not read its file part way (moved or out of reach)"),
        _                            => null,
    };

    /// <summary> <see cref="Deferral(KeyframeDecodeEnd, bool, string)"/> of a decode's result. </summary>
    /// <param name="result"> The decode's result. </param>
    /// <param name="what"> What was being decoded. </param>
    public static MediaJobInterruptedException? Deferral(KeyframeDecodeResult result, string what) => Deferral(result.End, result.Advanced, what);

    /// <summary> The failure text of a stuck or over-budget ffmpeg, or null for any other end. </summary>
    /// <param name="end"> How it ended. </param>
    /// <param name="what"> What was being made, as the start of a sentence ("The decode of sheet 3"). </param>
    public static string? Failure(KeyframeDecodeEnd end, string what) => end switch
    {
        KeyframeDecodeEnd.Stalled    => what + " stalled (it used CPU time without producing anything).",
        KeyframeDecodeEnd.OverBudget => what + " used more CPU time than such a job ever needs.",
        _                            => null,
    };

    /// <summary>
    ///     Per keyframe of <paramref name="keyframes"/>, how near its keyframe a decoded frame must be to be that
    ///     keyframe's — half the gap to the nearest other keyframe of <paramref name="index"/> (a frame nearer that one is that one);
    ///     <see cref="MaxFrameDistance"/> when the index has no other keyframe. A frame of the entry's own keyframe lies microseconds
    ///     from its index time (both read the same timestamps).
    /// </summary>
    /// <param name="keyframes"> The keyframes of the entries. </param>
    /// <param name="index"> The file's keyframes, ascending. </param>
    internal static double[] OwnWindows(IReadOnlyList<double> keyframes, IReadOnlyList<double> index)
    {
        var own = new double[keyframes.Count];
        for (var i = 0; i < keyframes.Count; i++)
        {
            var k = keyframes[i];
            // The first indexed keyframe not before k (within a microsecond: k itself when it is in the index).
            int lo = 0, hi = index.Count;
            while (lo < hi)
            {
                var mid = (lo + hi) / 2;
                if (index[mid] < k - SameKeyframe) lo = mid + 1;
                else hi = mid;
            }
            var gap = double.PositiveInfinity;
            if (lo > 0) gap = Math.Min(gap, k - index[lo - 1]);
            var next = lo;
            while (next < index.Count && index[next] <= k + SameKeyframe) next++;
            if (next < index.Count) gap = Math.Min(gap, index[next] - k);
            own[i] = Math.Min(MaxFrameDistance, gap / 2);
        }
        return own;
    }

    /// <summary> Index times this close to a keyframe are that keyframe (the index rounds to the microsecond). </summary>
    private const double SameKeyframe = 1e-6;

    /// <summary> The farthest a frame may lie from its entry's keyframe at all (seconds; a file with a single indexed keyframe). </summary>
    public const double MaxFrameDistance = 30;

    /// <summary> The ffmpeg argv (argv only, never a shell): keyframes only, one thread, raw frames of <paramref name="pixelFormat"/> to stdout. </summary>
    /// <param name="concatList"> The ffconcat script. </param>
    /// <param name="chain"> The filter chain; <c>showinfo</c> is appended. </param>
    /// <param name="pixelFormat"> The raw output pixel format. </param>
    public static IReadOnlyList<string> Arguments(string concatList, string chain, string pixelFormat) =>
    [
        "-hide_banner", "-nostdin", "-nostats", "-loglevel", "info",
        "-copyts", "-threads", "1", "-skip_frame", "nokey",
        "-protocol_whitelist", "file", "-f", "concat", "-safe", "0", "-i", concatList,
        "-map", "0:v:0", "-an", "-sn", "-dn",
        "-filter_threads", "1", "-vf", chain + ",showinfo",
        "-fps_mode", "passthrough", "-f", "rawvideo", "-pix_fmt", pixelFormat, "pipe:1",
    ];

    /// <summary> The ffconcat script: one entry per keyframe (<c>file:</c> paths, single-quoted with <c>'\''</c> escapes). </summary>
    /// <param name="path"> The source file. </param>
    /// <param name="keyframes"> Keyframes (source PTS). </param>
    /// <param name="margin"> Seconds each entry starts before its keyframe. </param>
    /// <param name="tail"> Seconds each entry reads past its keyframe (<see cref="EntryTail"/>; <see cref="RetryTail"/> on a retry). </param>
    public static string ConcatList(string path, IReadOnlyList<double> keyframes, double margin, double tail = EntryTail)
    {
        var quoted = "'" + ("file:" + path).Replace("'", "'\\''", StringComparison.Ordinal) + "'";
        var text = new StringBuilder("ffconcat version 1.0\n");
        foreach (var keyframe in keyframes)
        {
            text.Append("file ").Append(quoted).Append('\n')
                .Append("inpoint ").Append(PlaybackTimeline.Seconds(Math.Max(0, keyframe - margin))).Append('\n')
                .Append("outpoint ").Append(PlaybackTimeline.Seconds(keyframe + tail)).Append('\n')
                .Append("duration ").Append(EntrySpacing.ToString("0", CultureInfo.InvariantCulture)).Append('\n');
        }
        return text.ToString();
    }

    /// <summary> The seek margin of <paramref name="file"/>'s container: the searched-seek margin for containers ffmpeg seeks by timestamp search. </summary>
    /// <param name="file"> The file. </param>
    public static double MarginOf(LibraryFile file) => PlaybackTimeline.SeeksBySearch(file.Container) ? PlaybackTimeline.SearchSeekMargin : 0;

    /// <summary> An untagged HD picture is BT.709 (as Chromium shows it); swscale would read it as BT.601. Empty when the file is tagged. </summary>
    /// <param name="colorSpace"> The probed matrix. </param>
    /// <param name="width"> Coded width. </param>
    /// <param name="height"> Coded height. </param>
    public static string MatrixOption(string? colorSpace, int? width, int? height)
    {
        var tagged = !string.IsNullOrEmpty(colorSpace) && !string.Equals(colorSpace, "unknown", StringComparison.OrdinalIgnoreCase);
        if (tagged) return "";
        return (height ?? 0) >= 720 || (width ?? 0) >= 1280 ? ":in_color_matrix=bt709" : ":in_color_matrix=bt601";
    }

    /// <summary> An RGBA frame of <paramref name="width"/> × <paramref name="height"/> as a JPEG (SkiaSharp, 4:2:0). </summary>
    /// <param name="rgba"> The pixels (width × height × 4 bytes). </param>
    /// <param name="width"> Width. </param>
    /// <param name="height"> Height. </param>
    /// <param name="quality"> JPEG quality, 1–100. </param>
    public static byte[] EncodeJpeg(byte[] rgba, int width, int height, int quality)
    {
        ArgumentNullException.ThrowIfNull(rgba);
        if (rgba.Length != width * height * 4) throw new ArgumentException("Not a frame of that size.", nameof(rgba));
        using var bitmap = new SKBitmap(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Opaque));
        rgba.AsSpan().CopyTo(bitmap.GetPixelSpan());
        using var pixmap = bitmap.PeekPixels();
        using var data = pixmap.Encode(new SKJpegEncoderOptions(Math.Clamp(quality, 1, 100), SKJpegEncoderDownsample.Downsample420, SKJpegEncoderAlphaOption.Ignore))
                         ?? throw new InvalidOperationException("The frame could not be encoded as JPEG.");
        return data.ToArray();
    }

    /******************************************************************
     *  The file's keyframe index (shared by the three keyframe jobs)
     ******************************************************************/

    /// <summary>
    ///     The keyframe index of <paramref name="file"/> for a background job: the container's, or the packet scan run now.
    ///     Too many index builds at once is not the file's fault — deferred after <see cref="MediaJobService.BusyPause"/>.
    ///     A scan its file cut short (it went out of reach or changed, or its packets end well before the file does) kept
    ///     nothing and is deferred without progress, like a decode its file cut short. Null when no index could be built —
    ///     also when a scan of this version ended early within the retry time (no scan runs).
    /// </summary>
    /// <param name="keyframes"> The keyframe index service. </param>
    /// <param name="file"> The job's file. </param>
    /// <param name="cancellationToken"> The job's token. </param>
    /// <exception cref="MediaJobInterruptedException"> Deferred (busy builder, or a scan cut short). </exception>
    public static async Task<KeyframeIndex?> IndexAsync(KeyframeIndexService keyframes, LibraryFile file, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(keyframes);
        ArgumentNullException.ThrowIfNull(file);
        var source = new KeyframeSource(new SourceVersion(file.Id, file.Size, file.Mtime), file.Path, file.Container, file.VideoCodec);
        try
        {
            return await keyframes.GetAsync(source, cancellationToken).ConfigureAwait(false) ?? await keyframes.ScanAsync(source, cancellationToken).ConfigureAwait(false);
        }
        catch (KeyframeIndexBusyException)
        {
            await Task.Delay(MediaJobService.BusyPause, cancellationToken).ConfigureAwait(false);
            throw new MediaJobInterruptedException(MediaJobInterruption.Deferred, "too many keyframe indexes were being built");
        }
        catch (KeyframeScanCutShortException ex) when (ex.Remembered)
        {
            // This version's packets ended early in a scan within the retry time — a failure (retried after the job's
            // own backoff), not a deferral into another whole-file read.
            return null;
        }
        catch (KeyframeScanCutShortException ex)
        {
            throw new MediaJobInterruptedException(MediaJobInterruption.Deferred, "its keyframe index could not be built: " + ex.Message);
        }
    }

    [GeneratedRegex(@"Parsed_showinfo_\d+ @ [^\]]*\]\s+n:\s*\d+\s+pts:\s*-?\d+\s+pts_time:(-?[0-9.]+(?:e[-+]?\d+)?)", RegexOptions.CultureInvariant)]
    private static partial Regex ShowInfo();

    /// <summary> ffmpeg's message for a damaged file (<c>AVERROR_INVALIDDATA</c>): not an outage. </summary>
    private const string InvalidData = "Invalid data found when processing input";

    /// <summary>
    ///     Whether an ffmpeg stderr line says the file could not be read — the concat demuxer's <c>Impossible to open</c>, or
    ///     <c>Error during demuxing: …</c> for any reason but a damaged file (<see cref="InvalidData"/>, which stays a failure:
    ///     a deferral loop would end in a failure on every try). Every other reason is the OS's error text (which may be translated),
    ///     so only that one ffmpeg string is told apart.
    /// </summary>
    /// <param name="line"> One stderr line. </param>
    internal static bool IsReadFailure(string line)
    {
        if (line.Contains("Impossible to open", StringComparison.Ordinal)) return true;
        var at = line.IndexOf("Error during demuxing:", StringComparison.Ordinal);
        return at >= 0 && !line.AsSpan(at).Contains(InvalidData, StringComparison.Ordinal);
    }

    /// <summary>
    ///     Reads ffmpeg's stderr, writing each frame's <c>pts_time</c> (showinfo) in order. Bounded per line. Returns whether a line
    ///     said the file could not be read (<see cref="IsReadFailure"/>).
    /// </summary>
    private static async Task<bool> ReadTimesAsync(StreamReader reader, ChannelWriter<double> times)
    {
        var readFailed = false;
        try
        {
            string? line;
            while ((line = await reader.ReadLineAsync().ConfigureAwait(false)) != null)
            {
                if (line.Length > 4096) continue;
                var match = ShowInfo().Match(line);
                if (match.Success && double.TryParse(match.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var pts)) times.TryWrite(pts);
                else if (!readFailed && IsReadFailure(line)) readFailed = true;
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
            // the process went away
        }
        finally
        {
            times.TryComplete();
        }
        return readFailed;
    }

    /// <summary> Fills <paramref name="frame"/> from <paramref name="stream"/>; false at the end of the stream. </summary>
    private static async Task<bool> ReadFrameAsync(Stream stream, byte[] frame, CancellationToken cancellationToken)
    {
        var read = 0;
        while (read < frame.Length)
        {
            var n = await stream.ReadAsync(frame.AsMemory(read), cancellationToken).ConfigureAwait(false);
            if (n == 0) return false;
            read += n;
        }
        return true;
    }
}
