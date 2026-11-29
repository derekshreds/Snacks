using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using Snacks.MediaServer.Playback.Ffmpeg;

namespace Snacks.MediaServer.Playback.Keyframes;

/// <summary> Result of an ffprobe packet scan of the primary video stream. </summary>
/// <param name="Keyframes"> Keyframe PTS in seconds, ascending and distinct. </param>
/// <param name="Leads"> Per keyframe: earliest-presented frame of its GOP before it (0 = clean RAP). </param>
/// <param name="ByteOffsets"> Cumulative video bytes at each keyframe. </param>
/// <param name="EndByteOffset"> Total video bytes. </param>
/// <param name="Packets"> Packets read. </param>
/// <param name="Complete"> Whether the whole stream was scanned (false when a read interval limited it). </param>
public sealed record PacketScanResult(double[] Keyframes, double[] Leads, long[] ByteOffsets, long EndByteOffset, long Packets, bool Complete)
{
    /// <summary> Bytes of the first keyframe's packet (presentation order), or null when unknown. </summary>
    public long? FirstKeyframeBytes { get; init; }

    /// <summary>
    ///     Where the furthest packet read ends in the file (its byte position plus its size; over every stream a
    ///     full scan reads out), or null when no packet carried a position. ffprobe ends a scan that a read error cut short as it
    ///     ends a whole one (exit 0, nothing on stderr), so how far into the file the read got is how a caller tells a scan that
    ///     reached the end of its file (<see cref="KeyframeIndexService"/>) — a video that ends before its audio does not move it.
    /// </summary>
    public long? EndPosition { get; init; }

    /// <summary> Packets read out of every stream (the video stream's are <see cref="Packets"/>). </summary>
    public long AllPackets { get; init; }

    /// <summary> Per tallied audio stream (ffprobe index): its packets' bytes, count and time span. </summary>
    public IReadOnlyDictionary<int, AudioStreamTally> Audio { get; init; } = new Dictionary<int, AudioStreamTally>();
}

/// <summary> One audio stream's packets in a <see cref="PacketScanner"/> pass. </summary>
/// <param name="Bytes"> Packet bytes. </param>
/// <param name="Packets"> Packets. </param>
/// <param name="Seconds"> Time they span (first to last packet, plus one packet's average duration). </param>
public sealed record AudioStreamTally(long Bytes, long Packets, double Seconds);

/// <summary>
///     The ffprobe packet scan (the ground truth for keyframes, with clean-RAP detection): demux-only, every video packet's PTS,
///     size and flags in decode order. A keyframe is <b>clean</b> when no packet after it (until the next keyframe) presents
///     earlier; its <b>lead</b> is how much earlier the earliest one does (open GOP: CRA + RASL). I/O-bound: it reads the
///     whole file, so callers give it a time budget. ffprobe runs below normal priority (on Linux the default I/O
///     scheduler classes follow the nice value, so a scan also yields the disk to playback's own reads), and the same pass
///     can tally audio streams (a copied AAC track in Matroska has no stream bitrate; its real rate is its packet bytes).
///     A full scan reads out every stream's packets with their byte positions
///     (<see cref="PacketScanResult.EndPosition"/>); a scan limited by a read interval reads the video stream alone.
/// </summary>
public static class PacketScanner
{
    /// <summary> Scans <paramref name="path"/> (optionally only <paramref name="readIntervals"/>, an ffprobe <c>-read_intervals</c> spec). </summary>
    /// <param name="ffprobePath"> The transcoder's ffprobe. </param>
    /// <param name="path"> Absolute media path (passed as <c>file:</c> URL, never through a shell). </param>
    /// <param name="budget"> Time budget; the process is killed and <see cref="TimeoutException"/> thrown when exceeded. </param>
    /// <param name="readIntervals"> Limit the scan (e.g. <c>%+30</c> = the first 30 s); <see langword="null"/> = the whole file. </param>
    /// <param name="cancellationToken"> Cancels the scan (the process is killed). </param>
    /// <param name="audioStreams">
    ///     Audio streams (ffprobe indexes) to tally in the same pass (<see cref="PacketScanResult.Audio"/>); none = no tally.
    /// </param>
    /// <exception cref="KeyframeIndexUnavailableException"> ffprobe failed or found no keyframe. </exception>
    public static async Task<PacketScanResult> ScanAsync(string ffprobePath, string path, TimeSpan budget, string? readIntervals, CancellationToken cancellationToken,
                                                         IReadOnlyCollection<int>? audioStreams = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(ffprobePath);
        ArgumentException.ThrowIfNullOrEmpty(path);
        cancellationToken.ThrowIfCancellationRequested();         // e.g. a reader lease revoked before the scan started
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(budget);
        // A full scan, or one with audio to tally, reads out every packet tagged with its stream (the
        // positions of all of them tell how far into the file the read got); the video stream is ffprobe's V:0 (first video
        // stream that is no attached picture), found from the headers first (milliseconds). A scan limited by a read
        // interval (the open-GOP head probe) reads the video stream alone.
        var tally = audioStreams is { Count: > 0 } ? audioStreams.ToHashSet() : [];
        int? videoIndex = null;
        if (readIntervals == null || tally.Count > 0)
        {
            try
            {
                videoIndex = await VideoStreamIndexAsync(ffprobePath, path, timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException($"The packet scan exceeded its {budget.TotalSeconds:0} s budget.");
            }
        }
        var everyStream = videoIndex != null;
        if (!everyStream) tally.Clear();
        var arguments = new List<string> { "-v", "error" };
        if (!everyStream) arguments.AddRange(["-select_streams", "V:0"]);
        if (readIntervals != null) arguments.AddRange(["-read_intervals", readIntervals]);
        arguments.AddRange(["-show_entries", everyStream ? "packet=codec_type,stream_index,pts_time,size,pos,flags" : "packet=pts_time,size,pos,flags",
                            "-of", "csv=p=0", PlaybackBinaries.FileUrl(path)]);

        // Started below normal priority (nice 10 on Unix, best effort: a scan never competes with playback for the CPU
        // or, on Linux, the disk) and stopped through MediaProcess; the dedicated reader below parses its output.
        using var process = MediaProcess.Start(new ProcessSpec { FileName = ffprobePath, Arguments = arguments, Priority = ProcessPriorityClass.BelowNormal });
        var stderr = PlaybackProcess.ReadTailAsync(process.StandardError, 4096);

        // ffprobe writes its packet CSV one line per write (a 10-min TrueHD MKV: 734 400 lines in 682 684 pipe reads of
        // 38 bytes on average), so an asynchronous read per line would cost the server ≈ 7 CPU-s on several thread-pool threads during the
        // first Direct Stream play — the parse itself is ≈ 0.1 s. The output is read on a thread of its own with blocking reads, and a
        // read that brought little waits a millisecond so the next one takes what ffprobe wrote meanwhile (a pipe holds 64 KiB, ffprobe
        // writes ≈ 20 KB/ms; not on Windows, see ReadOutput); the lines are parsed as UTF-8 bytes from a pooled buffer, field by field
        // (PacketCsvAccumulator).
        var packets = new PacketCsvAccumulator(videoIndex, tally);
        try
        {
            // Cancellation (or the budget) kills ffprobe, which ends the blocking reads.
            using (timeout.Token.Register(static state => MediaProcess.TryKill((Process)state!), process))
                await Task.Factory.StartNew(() => ReadOutput(process.StandardOutput.BaseStream, packets), CancellationToken.None,
                                            TaskCreationOptions.LongRunning, TaskScheduler.Default).ConfigureAwait(false);
            timeout.Token.ThrowIfCancellationRequested();
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            Kill(process);
            PlaybackProcess.DisposeStreams(process);
            if (cancellationToken.IsCancellationRequested) throw;
            throw new TimeoutException($"The packet scan exceeded its {budget.TotalSeconds:0} s budget.");
        }
        catch
        {
            Kill(process);
            PlaybackProcess.DisposeStreams(process);
            throw;
        }
        Kill(process);
        var errorText = await stderr.ConfigureAwait(false);
        PlaybackProcess.DisposeStreams(process);
        if (process.ExitCode != 0 && packets.KeyframeCount == 0)
            throw new KeyframeIndexUnavailableException("ffprobe failed: " + Tail(errorText));
        if (packets.KeyframeCount == 0) throw new KeyframeIndexUnavailableException("the packet scan found no keyframe");
        return packets.Result(readIntervals == null);
    }

    /// <summary>
    ///     Bytes a read must bring for the next read to follow at once (on Unix a smaller one waits a millisecond for ffprobe to write
    ///     more; not on Windows, whose small pipe and ≈ 15 ms sleep granularity would hold ffprobe back).
    /// </summary>
    private const int SmallRead = 16 * 1024;

    /// <summary>
    ///     Reads <paramref name="output"/> to its end on the calling (dedicated) thread into <paramref name="packets"/> —
    ///     blocking reads into a pooled 64 KiB buffer, complete lines parsed as they arrive. Killing the process ends it.
    /// </summary>
    private static void ReadOutput(Stream output, PacketCsvAccumulator packets)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        try
        {
            var filled = 0;
            while (true)
            {
                if (filled == buffer.Length)
                {
                    // One line longer than the buffer (never from ffprobe's packet CSV): grow it.
                    var larger = ArrayPool<byte>.Shared.Rent(buffer.Length * 2);
                    buffer.AsSpan(0, filled).CopyTo(larger);
                    ArrayPool<byte>.Shared.Return(buffer);
                    buffer = larger;
                }
                int read;
                try { read = output.Read(buffer, filled, buffer.Length - filled); }
                catch (Exception ex) when (ex is IOException or ObjectDisposedException) { break; }
                if (read == 0) break;
                filled += read;
                var used = packets.Consume(buffer.AsSpan(0, filled));
                buffer.AsSpan(used, filled - used).CopyTo(buffer);
                filled -= used;
                // Not on Windows: its redirected-output pipe is small and a 1 ms sleep lasts a timer tick (≈ 15 ms), which would hold
                // ffprobe on a full pipe; blocking reads alone already avoid the per-line asynchronous cost there (not measured on Windows).
                if (read < SmallRead && !OperatingSystem.IsWindows()) Thread.Sleep(1);
            }
            if (filled > 0) packets.Line(buffer.AsSpan(0, filled));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary> ffprobe's <c>V:0</c> of <paramref name="path"/> (headers only), or <see langword="null"/> when there is none. </summary>
    private static async Task<int?> VideoStreamIndexAsync(string ffprobePath, string path, CancellationToken cancellationToken)
    {
        // One MediaProcess run (the caller's token is the scan's budget).
        var output = new CapturedOutput();
        var run = await MediaProcess.RunAsync(new ProcessSpec
        {
            FileName = ffprobePath, Arguments = ["-v", "error", "-select_streams", "V:0", "-show_entries", "stream=index", "-of", "csv=p=0", PlaybackBinaries.FileUrl(path)],
            StandardErrorLimit = 1024, ReadOutput = output.ReadAsync,
        }, cancellationToken).ConfigureAwait(false);
        if (run.End != MediaProcessEnd.Exited) cancellationToken.ThrowIfCancellationRequested();
        var first = output.Text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault();
        return int.TryParse(first?.TrimEnd(','), NumberStyles.Integer, CultureInfo.InvariantCulture, out var index) ? index : null;
    }

    private static void Kill(Process process) => MediaProcess.Stop(process, MediaProcess.DefaultKillWait);

    private static string Tail(string text) => text.Length <= 400 ? text.Trim() : text[^400..].Trim();
}

/// <summary>
///     The packet CSV of a <see cref="PacketScanner"/> pass, parsed from UTF-8 bytes with no allocation per line. Every
///     stream's packets count (<see cref="PacketScanResult.AllPackets"/>) and move <see cref="PacketScanResult.EndPosition"/> (a
///     long low-bitrate AVI's <c>idx1</c> and a trailing-data check depend on it); only the video stream's give keyframes
///     and bytes, and only the tallied audio streams' times are parsed. Lines: <c>codec_type,stream_index,pts_time,size,pos,flags</c>
///     when every stream is read, else <c>pts_time,size,pos,flags</c> (ffprobe's own field order). Not thread-safe.
/// </summary>
internal sealed class PacketCsvAccumulator
{
    private readonly int? _video;
    private readonly HashSet<int> _tally;
    private readonly List<(double Pts, double MinPts, long Offset, long Size)> _keyframes = [];
    private readonly Dictionary<int, (long Bytes, long Packets, double First, double Last)> _audio = new();
    private (double Pts, double MinPts, long Offset, long Size)? _current;
    private long _bytes, _packets, _allPackets;
    private long? _endPosition;

    /// <summary> Creates an accumulator. </summary>
    /// <param name="videoIndex"> The video stream's index when every stream is read (lines name their stream), else null. </param>
    /// <param name="tally"> Audio streams (ffprobe indexes) whose packets are tallied. </param>
    public PacketCsvAccumulator(int? videoIndex, IReadOnlyCollection<int>? tally)
    {
        _video = videoIndex;
        _tally = videoIndex != null && tally is { Count: > 0 } ? tally.ToHashSet() : [];
    }

    /// <summary> Keyframes found so far (the open GOP included). </summary>
    public int KeyframeCount => _keyframes.Count + (_current != null ? 1 : 0);

    /// <summary> Packets of every stream read so far. </summary>
    public long AllPackets => _allPackets;

    /// <summary> Parses every complete line (<c>\n</c>-terminated) of <paramref name="data"/>; returns the bytes consumed. </summary>
    /// <param name="data"> Buffered output. </param>
    public int Consume(ReadOnlySpan<byte> data)
    {
        var used = 0;
        while (true)
        {
            var end = data[used..].IndexOf((byte)'\n');
            if (end < 0) return used;
            Line(data.Slice(used, end));
            used += end + 1;
        }
    }

    /// <summary> Parses one line (without its line feed; a trailing <c>\r</c> is ignored). </summary>
    /// <param name="line"> The line's bytes. </param>
    public void Line(ReadOnlySpan<byte> line)
    {
        if (line.Length > 0 && line[^1] == (byte)'\r') line = line[..^1];
        var other = false;
        var audio = false;
        var stream = 0;
        if (_video != null)
        {
            // codec_type,stream_index,…: a packet of another stream than the video counts its position (and its bytes when tallied).
            if (!Field(ref line, out var type) || !Field(ref line, out var index)) return;
            var parsed = int.TryParse(index, NumberStyles.Integer, CultureInfo.InvariantCulture, out stream);
            if (!type.SequenceEqual("video"u8) || !parsed || stream != _video)
            {
                other = true;
                audio = type.SequenceEqual("audio"u8);
            }
        }
        // pts_time,size,pos,flags[,…]
        var rest = line;
        if (!Field(ref rest, out var pts) || !Field(ref rest, out var sizeText) || !Field(ref rest, out var posText)) return;
        var flags = rest;
        var comma = flags.IndexOf((byte)',');
        if (comma >= 0) flags = flags[..comma];
        _allPackets++;
        var sized = long.TryParse(sizeText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var size);
        if (long.TryParse(posText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var pos) && pos >= 0)
            _endPosition = Math.Max(_endPosition ?? 0, pos + Math.Max(0, size));
        if (other)
        {
            if (audio && sized && _tally.Contains(stream)) Tally(stream, pts, size);
            return;
        }
        _packets++;
        if (!double.TryParse(pts, NumberStyles.Float, CultureInfo.InvariantCulture, out var time))
        {
            _bytes += size;
            return;
        }
        if (flags.Length > 0 && flags[0] == (byte)'K')
        {
            if (_current is { } done) _keyframes.Add(done);
            _current = (time, time, _bytes, size);
        }
        else if (_current is { } open && time < open.MinPts)
        {
            _current = open with { MinPts = time };
        }
        _bytes += size;
    }

    /// <summary> The scan's result (keyframes sorted by time, the first of equal times kept). </summary>
    /// <param name="complete"> Whether the whole file was read (no read interval). </param>
    public PacketScanResult Result(bool complete)
    {
        var keyframes = new List<(double Pts, double MinPts, long Offset, long Size)>(_keyframes);
        if (_current is { } last) keyframes.Add(last);
        // Sort by PTS (decode order differs with B-frames / open GOP); keep the first of duplicate times.
        var ordered = keyframes.Select(k => (Pts: KeyframeIndex.RoundMicroseconds(k.Pts), Lead: KeyframeIndex.RoundMicroseconds(Math.Max(0, k.Pts - k.MinPts)), k.Offset, k.Size))
                               .GroupBy(k => k.Pts).Select(g => g.First()).OrderBy(k => k.Pts).ToList();
        var offsets = ordered.Select(k => k.Offset).ToArray();
        for (var i = 1; i < offsets.Length; i++)
            if (offsets[i] < offsets[i - 1]) offsets[i] = offsets[i - 1];
        return new PacketScanResult(ordered.Select(k => k.Pts).ToArray(), ordered.Select(k => k.Lead < 1e-6 ? 0 : k.Lead).ToArray(),
                                    offsets, _bytes, _packets, complete)
        {
            FirstKeyframeBytes = ordered.Count > 0 && ordered[0].Size > 0 ? ordered[0].Size : null,
            EndPosition = _endPosition,
            AllPackets  = _allPackets,
            Audio = _audio.Where(a => a.Value.Packets >= 2 && a.Value.Last > a.Value.First)
                          .ToDictionary(a => a.Key, a => new AudioStreamTally(a.Value.Bytes, a.Value.Packets,
                                                                              (a.Value.Last - a.Value.First) * a.Value.Packets / (a.Value.Packets - 1))),
        };
    }

    /// <summary> Adds one audio packet (its <c>pts_time</c> field and size) to its stream's tally. </summary>
    private void Tally(int stream, ReadOnlySpan<byte> ptsText, long size)
    {
        var known = _audio.TryGetValue(stream, out var sum) ? sum : (0L, 0L, double.MaxValue, double.MinValue);
        var (first, last) = (known.Item3, known.Item4);
        if (double.TryParse(ptsText, NumberStyles.Float, CultureInfo.InvariantCulture, out var pts)) (first, last) = (Math.Min(first, pts), Math.Max(last, pts));
        _audio[stream] = (known.Item1 + size, known.Item2 + 1, first, last);
    }

    /// <summary> Takes the field up to the next comma off <paramref name="line"/>; false when there is no comma left. </summary>
    private static bool Field(ref ReadOnlySpan<byte> line, out ReadOnlySpan<byte> field)
    {
        var comma = line.IndexOf((byte)',');
        if (comma < 0)
        {
            field = default;
            return false;
        }
        field = line[..comma];
        line  = line[(comma + 1)..];
        return true;
    }

}
