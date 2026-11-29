using System.Text.Json.Serialization;

namespace Snacks.MediaServer.Playback.Keyframes;

/// <summary> Where a <see cref="KeyframeIndex"/> came from. </summary>
[JsonConverter(typeof(JsonStringEnumConverter<KeyframeIndexSource>))]
public enum KeyframeIndexSource
{
    /// <summary> The Matroska <c>Cues</c> element of the video track (read in milliseconds even for 3 GB files). </summary>
    MatroskaCues,

    /// <summary> MP4 <c>stss</c>/<c>stts</c>/<c>ctts</c> with the <c>elst</c> edit list applied (incl. empty edits). </summary>
    Mp4SampleTable,

    /// <summary> An ffprobe packet scan (ground truth; reads the whole file; also yields clean/lead per keyframe). </summary>
    PacketScan,
}

/// <summary> What <see cref="KeyframeIndex.ByteOffsets"/> count. </summary>
[JsonConverter(typeof(JsonStringEnumConverter<KeyframeByteSpan>))]
public enum KeyframeByteSpan
{
    /// <summary> Video sample bytes only (MP4 sample sizes, packet-scan sizes). </summary>
    Video,

    /// <summary> Container bytes of every track (Matroska cluster positions): an over-estimate of the video bytes. </summary>
    Container,
}

/// <summary> Identity of one version of a library file: a replaced or re-encoded file never matches an older one. </summary>
/// <param name="FileId"> <c>LibraryFile.Id</c>. </param>
/// <param name="Size"> Size in bytes. </param>
/// <param name="Mtime"> Last-write time in UTC ticks (<c>LibraryFile.Mtime</c>). </param>
public readonly record struct SourceVersion(int FileId, long Size, long Mtime)
{
    /// <summary> Canonical text form used in cache keys (<c>fileId-size-mtime</c>). </summary>
    public override string ToString() => FormattableString.Invariant($"{FileId}-{Size}-{Mtime}");
}

/// <summary>
///     The video keyframes of one file version on the playback timeline (<c>t</c> = source PTS as demuxed, seconds,
///     rounded to the microsecond). Persisted under the metadata path, keyed by <see cref="SourceVersion"/>.
/// </summary>
public sealed record KeyframeIndex
{
    /// <summary> Format version of the persisted JSON; a different version is rebuilt. </summary>
    public const int CurrentFormat = 1;

    /// <summary> Format version. </summary>
    public int Format { get; init; } = CurrentFormat;

    /// <summary> <c>LibraryFile.Id</c>. </summary>
    public int FileId { get; init; }

    /// <summary> File size the index was built from. </summary>
    public long Size { get; init; }

    /// <summary> File mtime (UTC ticks) the index was built from. </summary>
    public long Mtime { get; init; }

    /// <summary> How the keyframes were found. </summary>
    public KeyframeIndexSource Source { get; init; }

    /// <summary> Keyframe presentation times in seconds, ascending and distinct. </summary>
    public double[] Keyframes { get; init; } = [];

    /// <summary>
    ///     Byte position of each keyframe (cumulative from the first keyframe's data), for estimating per-segment
    ///     bitrates before any remux (copy <c>BANDWIDTH</c> = peak segment bitrate); <see langword="null"/> when unknown.
    /// </summary>
    public long[]? ByteOffsets { get; init; }

    /// <summary> Byte position at the end of the stream (same origin as <see cref="ByteOffsets"/>). </summary>
    public long? EndByteOffset { get; init; }

    /// <summary> What <see cref="ByteOffsets"/> count. </summary>
    public KeyframeByteSpan? ByteSpan { get; init; }

    /// <summary>
    ///     Bytes of the first keyframe's sample in a video-only index (<see cref="KeyframeByteSpan.Video"/>: MP4 sample
    ///     tables, packet scans), or <see langword="null"/> when unknown. A copy whose video starts after t = 0 repeats that
    ///     sample as segment 0's filler (<c>BoxSplitter</c>), so the copy's bandwidth estimate counts it once more.
    /// </summary>
    public long? FirstKeyframeBytes { get; init; }

    /// <summary>
    ///     Per keyframe: seconds by which the earliest-presented frame of its GOP precedes it (open GOP: CRA + RASL
    ///     leading frames); 0 = a clean random-access point. <see langword="null"/> = unknown (only a
    ///     packet scan measures it).
    /// </summary>
    public double[]? Leads { get; init; }

    /// <summary>
    ///     Whether the stream uses open GOPs: <see langword="true"/> when any keyframe has a lead, <see langword="false"/>
    ///     when a scan saw none, <see langword="null"/> when unknown.
    /// </summary>
    public bool? OpenGop { get; init; }

    /// <summary>
    ///     The audio streams a packet scan tallied in the same pass (ffprobe index → packet bytes, count and
    ///     span) — the real rate of a copied AAC track a Matroska file gives no bitrate for. <see langword="null"/> when none
    ///     was tallied (container indexes, scans of files without such a track, indexes made before).
    /// </summary>
    public Dictionary<int, AudioStreamTally>? AudioStreams { get; init; }

    /// <summary> UTC time the index was built. </summary>
    public DateTime CreatedAt { get; init; }

    /// <summary> The file version this index belongs to. </summary>
    [JsonIgnore]
    public SourceVersion Version => new(FileId, Size, Mtime);

    /// <summary> Whether every keyframe's lead is known. </summary>
    [JsonIgnore]
    public bool HasLeads => Leads is { } leads && leads.Length == Keyframes.Length;

    /// <summary> Validates the shape; false for anything a planner must not use. </summary>
    public bool IsWellFormed()
    {
        if (Format != CurrentFormat || Keyframes.Length == 0) return false;
        for (var i = 0; i < Keyframes.Length; i++)
        {
            if (!double.IsFinite(Keyframes[i])) return false;
            if (i > 0 && Keyframes[i] <= Keyframes[i - 1]) return false;
        }
        if (ByteOffsets != null && ByteOffsets.Length != Keyframes.Length) return false;
        if (Leads != null && Leads.Length != Keyframes.Length) return false;
        return true;
    }

    /// <summary> Rounds to the microsecond, halves up (like JavaScript's <c>Math.round(x · 1e6) / 1e6</c>). </summary>
    /// <param name="seconds"> A time in seconds. </param>
    public static double RoundMicroseconds(double seconds) => Math.Floor(seconds * 1e6 + 0.5) / 1e6;
}

/// <summary> A container index was missing or unusable; the caller falls back to the packet scan. </summary>
public sealed class KeyframeIndexUnavailableException : Exception
{
    /// <summary> Creates the exception. </summary>
    /// <param name="message"> Why the container index cannot be used. </param>
    public KeyframeIndexUnavailableException(string message) : base(message) { }
}

/// <summary>
///     A packet scan ended before the end of its file — the file went out of reach or changed while it was read, or its packets
///     end well before the file does (ffprobe ends a scan a read error cut short with exit code 0 and nothing on stderr).
///     Nothing was kept; a background job defers and tries again later.
/// </summary>
public sealed class KeyframeScanCutShortException : Exception
{
    /// <summary> Creates the exception. </summary>
    /// <param name="message"> Why the scan cannot be the file's index. </param>
    /// <param name="kind"> Which of the reasons it is. </param>
    /// <param name="remembered"> Whether no scan ran: an earlier one of this version ended early within the retry time. </param>
    public KeyframeScanCutShortException(string message, KeyframeScanCut kind = KeyframeScanCut.EndsEarly, bool remembered = false) : base(message)
    {
        Kind       = kind;
        Remembered = remembered;
    }

    /// <summary> Which of the reasons it is. </summary>
    public KeyframeScanCut Kind { get; }

    /// <summary>
    ///     No scan ran — this version's packets ended early in a scan less than
    ///     <see cref="KeyframeIndexOptions.ScanRetryAfter"/> ago (a background job fails instead of deferring into another whole-file read).
    /// </summary>
    public bool Remembered { get; }
}

/// <summary> Why a packet scan could not be its file's index. </summary>
public enum KeyframeScanCut
{
    /// <summary> The file was out of reach when the scan ended. </summary>
    OutOfReach,

    /// <summary> The file changed while it was scanned (another version now). </summary>
    Changed,

    /// <summary> The packets end well before the file does, and what follows them holds packet data (a read cut short). </summary>
    EndsEarly,
}
