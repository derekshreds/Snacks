namespace Snacks.MediaServer.Playback.Keyframes;

/// <summary> Keyframes a container index yielded. </summary>
/// <param name="Keyframes"> Presentation times in seconds, ascending, distinct, microsecond-rounded. </param>
/// <param name="ByteOffsets"> Byte position per keyframe (or <see langword="null"/>). </param>
/// <param name="EndByteOffset"> Byte position at the end of the stream. </param>
/// <param name="ByteSpan"> What the positions count. </param>
/// <param name="BytesRead"> Bytes read from the file (diagnostics). </param>
public sealed record ContainerKeyframes(double[] Keyframes, long[]? ByteOffsets, long? EndByteOffset, KeyframeByteSpan? ByteSpan, long BytesRead)
{
    /// <summary> Bytes of the first keyframe's sample (video-only indexes: MP4 sample tables), or null when unknown. </summary>
    public long? FirstKeyframeBytes { get; init; }
}

/// <summary>
///     Reads video keyframe times from a Matroska/WebM file's <c>Cues</c> element without demuxing: only the EBML header,
///     <c>SeekHead</c>, <c>Info</c>, <c>Tracks</c> and <c>Cues</c>
///     are read (a few hundred KB for a two-hour film). Cue times are trusted only for the video <c>CueTrack</c>.
/// </summary>
public static class MatroskaCueReader
{
    private const uint Segment = 0x18538067, SeekHead = 0x114D9B74, Seek = 0x4DBB, SeekId = 0x53AB, SeekPosition = 0x53AC,
                       Info = 0x1549A966, TimestampScale = 0x2AD7B1, Tracks = 0x1654AE6B, TrackEntry = 0xAE, TrackNumber = 0xD7,
                       TrackType = 0x83, Cues = 0x1C53BB6B, CuePoint = 0xBB, CueTime = 0xB3, CueTrackPositions = 0xB7,
                       CueTrack = 0xF7, CueClusterPosition = 0xF1, Cluster = 0x1F43B675;

    private const long MaxElementRead = 64L << 20;

    /// <summary> Level-1 elements walked before the first Cluster at most (a file padded with tiny Void elements). </summary>
    private const int MaxHeadElements = 4096;

    /// <summary> Level-1 elements (clusters) hopped looking for Cues at most; beyond it the packet scan takes over. </summary>
    private const int MaxClusterHops = 65_536;

    /// <summary> Reads the keyframes of <paramref name="path"/>. </summary>
    /// <param name="path"> Absolute path of a Matroska/WebM file. </param>
    /// <exception cref="KeyframeIndexUnavailableException"> No usable Cues (fall back to the packet scan). </exception>
    public static ContainerKeyframes Read(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.RandomAccess);
        long bytesRead = 0;
        byte[] ReadAt(long position, int length)
        {
            var buffer = new byte[length];
            file.Position = position;
            var total = 0;
            while (total < length)
            {
                var n = file.Read(buffer, total, length - total);
                if (n == 0) break;
                total += n;
            }
            bytesRead += total;
            return total == length ? buffer : buffer[..total];
        }

        var size = file.Length;
        // EBML header, then the Segment.
        var head = ReadAt(0, (int)Math.Min(size, 4096));
        var p = 0;
        long segmentStart = -1, segmentEnd = size;
        while (p < head.Length)
        {
            if (!TryHeader(head, p, out var id, out var dataSize, out var headerLength)) break;
            if (id == Segment)
            {
                segmentStart = p + headerLength;
                if (dataSize >= 0) segmentEnd = Math.Min(size, segmentStart + dataSize);
                break;
            }
            if (dataSize < 0) break;
            p += headerLength + (int)Math.Min(dataSize, int.MaxValue - p - headerLength);
        }
        if (segmentStart < 0) throw new KeyframeIndexUnavailableException("no Matroska Segment element");

        long? cuesPosition = null;
        long scale = 1_000_000;
        long? videoTrack = null;
        var seekHeads = new Queue<long>();
        var visitedSeekHeads = new HashSet<long>();
        long? tracksPosition = null, infoPosition = null;

        // Walk level-1 elements from the segment start up to the first Cluster (SeekHead, Info, Tracks usually live there).
        var position = segmentStart;
        var walked = 0;
        while (position + 2 < segmentEnd)
        {
            if (++walked > MaxHeadElements) throw new KeyframeIndexUnavailableException("too many level-1 elements before the first cluster");
            var header = ReadAt(position, (int)Math.Min(16, segmentEnd - position));
            if (!TryHeader(header, 0, out var id, out var dataSize, out var headerLength)) break;
            if (id == Cluster) break;
            if (dataSize < 0) throw new KeyframeIndexUnavailableException("unknown-size level-1 element before the first cluster");
            var body = position + headerLength;
            if (id == SeekHead) seekHeads.Enqueue(position);
            else if (id == Info) infoPosition ??= position;
            else if (id == Tracks) tracksPosition ??= position;
            else if (id == Cues) { cuesPosition ??= position; }
            position = body + dataSize;
        }
        var firstCluster = position;

        // Follow SeekHeads (including a SeekHead that points at another SeekHead) for Cues, Info and Tracks.
        while (seekHeads.Count > 0)
        {
            var at = seekHeads.Dequeue();
            if (!visitedSeekHeads.Add(at)) continue;
            var element = ReadElement(at, out var seekId);
            if (seekId != SeekHead) continue;
            foreach (var seek in Children(element, 0, element.Length))
            {
                if (seek.Id != Seek) continue;
                uint target = 0;
                long targetPosition = -1;
                foreach (var child in Children(element, seek.Body, seek.End))
                {
                    if (child.Id == SeekId) target = (uint)UInt(element, child);
                    if (child.Id == SeekPosition) targetPosition = UInt(element, child);
                }
                if (targetPosition < 0) continue;
                var absolute = segmentStart + targetPosition;
                if (absolute >= segmentEnd) continue;
                switch (target)
                {
                    case Cues:     cuesPosition   ??= absolute; break;
                    case Info:     infoPosition   ??= absolute; break;
                    case Tracks:   tracksPosition ??= absolute; break;
                    case SeekHead: seekHeads.Enqueue(absolute); break;
                }
            }
        }

        if (infoPosition is { } infoAt)
        {
            var info = ReadElement(infoAt, out var infoId);
            if (infoId == Info)
                foreach (var child in Children(info, 0, info.Length))
                    if (child.Id == TimestampScale) scale = UInt(info, child);
        }
        if (tracksPosition is { } tracksAt)
        {
            var tracks = ReadElement(tracksAt, out var tracksId);
            if (tracksId == Tracks)
            {
                foreach (var entry in Children(tracks, 0, tracks.Length))
                {
                    if (entry.Id != TrackEntry) continue;
                    long number = 0, type = 0;
                    foreach (var child in Children(tracks, entry.Body, entry.End))
                    {
                        if (child.Id == TrackNumber) number = UInt(tracks, child);
                        if (child.Id == TrackType) type = UInt(tracks, child);
                    }
                    if (type == 1) { videoTrack = number; break; }
                }
            }
        }
        if (videoTrack == null) throw new KeyframeIndexUnavailableException("no video track entry");
        if (scale <= 0) throw new KeyframeIndexUnavailableException("invalid TimestampScale");

        // No Cues found through SeekHeads: hop level-1 element headers from the first cluster (one 16-byte read each).
        if (cuesPosition == null)
        {
            position = firstCluster;
            var hops = 0;
            while (position + 2 < segmentEnd)
            {
                if (++hops > MaxClusterHops) throw new KeyframeIndexUnavailableException("no Cues within the first clusters");
                var header = ReadAt(position, (int)Math.Min(16, segmentEnd - position));
                if (!TryHeader(header, 0, out var id, out var dataSize, out var headerLength)) break;
                if (id == Cues) { cuesPosition = position; break; }
                if (dataSize < 0) throw new KeyframeIndexUnavailableException("unknown-size cluster without cues");
                position += headerLength + dataSize;
            }
        }
        if (cuesPosition == null) throw new KeyframeIndexUnavailableException("no Cues element");

        var cues = ReadElement(cuesPosition.Value, out var cuesId);
        if (cuesId != Cues) throw new KeyframeIndexUnavailableException("the Cues position does not hold a Cues element");
        var points = new SortedDictionary<double, long>();
        foreach (var point in Children(cues, 0, cues.Length))
        {
            if (point.Id != CuePoint) continue;
            long? time = null, cluster = null;
            var onVideo = false;
            foreach (var child in Children(cues, point.Body, point.End))
            {
                if (child.Id == CueTime) time = UInt(cues, child);
                if (child.Id != CueTrackPositions) continue;
                long track = -1, clusterPosition = -1;
                foreach (var position2 in Children(cues, child.Body, child.End))
                {
                    if (position2.Id == CueTrack) track = UInt(cues, position2);
                    if (position2.Id == CueClusterPosition) clusterPosition = UInt(cues, position2);
                }
                if (track == videoTrack) { onVideo = true; if (clusterPosition >= 0) cluster = clusterPosition; }
            }
            if (!onVideo || time == null) continue;
            var seconds = KeyframeIndex.RoundMicroseconds(Math.Floor(time.Value * (double)scale / 1e3 + 0.5) / 1e6);
            if (!points.ContainsKey(seconds)) points[seconds] = cluster ?? -1;
        }
        if (points.Count == 0) throw new KeyframeIndexUnavailableException("the Cues have no video cue points");

        var keyframes = points.Keys.ToArray();
        long[]? offsets = points.Values.All(v => v >= 0) ? points.Values.ToArray() : null;
        if (offsets != null)
            for (var i = 1; i < offsets.Length; i++)
                if (offsets[i] < offsets[i - 1]) { offsets = null; break; }
        long? end = offsets == null ? null : Math.Max(offsets[^1], cuesPosition.Value > segmentStart + offsets[^1] ? cuesPosition.Value - segmentStart : segmentEnd - segmentStart);
        return new ContainerKeyframes(keyframes, offsets, end, offsets == null ? null : KeyframeByteSpan.Container, bytesRead);

        // Reads one whole element (bounded) and returns its body.
        byte[] ReadElement(long at, out uint id)
        {
            var header = ReadAt(at, (int)Math.Min(16, segmentEnd - at));
            if (!TryHeader(header, 0, out id, out var dataSize, out var headerLength) || dataSize < 0)
                throw new KeyframeIndexUnavailableException("unreadable element header");
            if (dataSize > MaxElementRead) throw new KeyframeIndexUnavailableException("element too large");
            return ReadAt(at + headerLength, (int)dataSize);
        }
    }

    /******************************************************************
     *  EBML
     ******************************************************************/

    private readonly record struct Element(uint Id, int Body, int End);

    private static IEnumerable<Element> Children(byte[] buffer, int start, int end)
    {
        var p = start;
        while (p < end)
        {
            if (!TryHeader(buffer, p, out var id, out var size, out var headerLength)) yield break;
            var body = p + headerLength;
            var stop = size < 0 ? end : body + size;
            if (stop > end) yield break;
            yield return new Element(id, body, (int)stop);
            p = (int)stop;
        }
    }

    /// <summary> Reads an element ID (marker kept) and data size (marker stripped; -1 = unknown). </summary>
    private static bool TryHeader(byte[] buffer, int p, out uint id, out long size, out int headerLength)
    {
        id = 0; size = 0; headerLength = 0;
        if (!TryVint(buffer, p, keepMarker: true, out var rawId, out var idLength, out _)) return false;
        if (!TryVint(buffer, p + idLength, keepMarker: false, out var rawSize, out var sizeLength, out var unknown)) return false;
        id = (uint)rawId;
        size = unknown ? -1 : rawSize;
        headerLength = idLength + sizeLength;
        return true;
    }

    private static bool TryVint(byte[] buffer, int p, bool keepMarker, out long value, out int length, out bool unknown)
    {
        value = 0; length = 0; unknown = false;
        if (p >= buffer.Length) return false;
        var first = buffer[p];
        int mask = 0x80;
        length = 1;
        while (length <= 8 && (first & mask) == 0) { length++; mask >>= 1; }
        if (length > 8 || p + length > buffer.Length) return false;
        value = keepMarker ? first : first & (mask - 1);
        var allOnes = (first & (mask - 1)) == mask - 1;
        for (var i = 1; i < length; i++)
        {
            value = (value << 8) | buffer[p + i];
            if (buffer[p + i] != 0xFF) allOnes = false;
        }
        unknown = !keepMarker && allOnes;
        return true;
    }

    private static long UInt(byte[] buffer, Element element)
    {
        long value = 0;
        for (var i = element.Body; i < element.End && i - element.Body < 8; i++) value = (value << 8) | buffer[i];
        return value;
    }
}
