using System.Buffers.Binary;
using System.Text;
using Snacks.MediaServer.Playback.Fmp4;

namespace Snacks.MediaServer.Playback.Keyframes;

/// <summary>
///     Reads video keyframe presentation times from an MP4/MOV file's sample tables without demuxing: <c>stss</c> sync
///     samples, <c>stts</c> decode times, <c>ctts</c>
///     composition offsets and the <c>elst</c> edit list (media time and leading empty edits), so the times equal the
///     PTS ffmpeg demuxes. Only the top-level box headers and the <c>moov</c> are read.
/// </summary>
public static class Mp4KeyframeReader
{
    private const long MaxMoovSize = 512L << 20;

    /// <summary> Most samples a video track may have (46 h at 60 fps). </summary>
    private const long MaxSamples = 10_000_000;

    /// <summary> Most samples of a track without a sync-sample table (every sample is a keyframe: all-intra). </summary>
    private const long MaxAllSyncSamples = 2_000_000;

    /// <summary> Sample entries of still-picture codecs (cover art when the track has one sample). </summary>
    private static bool IsPicture(string type) => type is "jpeg" or "png " or "mjpa" or "mjpb";

    /// <summary> Reads the keyframes of <paramref name="path"/>. </summary>
    /// <param name="path"> Absolute path of an MP4/MOV file. </param>
    /// <exception cref="KeyframeIndexUnavailableException">
    ///     No <c>moov</c>, a fragmented file without sample tables, no video track, or an edit list ffmpeg would apply
    ///     differently (several non-empty edits): fall back to the packet scan.
    /// </exception>
    public static ContainerKeyframes Read(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.RandomAccess);
        long bytesRead = 0;
        var size = file.Length;
        byte[]? moov = null;
        long position = 0;
        var header = new byte[16];
        while (position + 8 <= size)
        {
            file.Position = position;
            var n = file.ReadAtLeast(header, (int)Math.Min(16, size - position), throwOnEndOfStream: false);
            bytesRead += n;
            if (n < 8) break;
            long boxSize = BinaryPrimitives.ReadUInt32BigEndian(header);
            var type = Encoding.Latin1.GetString(header, 4, 4);
            if (boxSize == 1)
            {
                if (n < 16) break;
                boxSize = (long)BinaryPrimitives.ReadUInt64BigEndian(header.AsSpan(8));
            }
            else if (boxSize == 0)
            {
                boxSize = size - position;
            }
            if (boxSize < 8) break;
            if (type == "moov")
            {
                if (boxSize > MaxMoovSize) throw new KeyframeIndexUnavailableException("moov too large");
                moov = new byte[boxSize];
                file.Position = position;
                file.ReadExactly(moov);
                bytesRead += boxSize;
                break;
            }
            position += boxSize;
        }
        if (moov == null) throw new KeyframeIndexUnavailableException("no moov (fragmented or streaming MP4)");

        var root = Fmp4Boxes.Read(moov)[0];
        var mvhd = Fmp4Boxes.Child(moov, root, "mvhd") ?? throw new KeyframeIndexUnavailableException("no mvhd");
        var movieTimescale = Fmp4Boxes.U32(moov, mvhd.Body + (moov[mvhd.Body] == 1 ? 20 : 12));

        foreach (var trak in Fmp4Boxes.Children(moov, root, "trak"))
        {
            var mdia = Fmp4Boxes.Child(moov, trak, "mdia");
            if (mdia == null) continue;
            var hdlr = Fmp4Boxes.Child(moov, mdia.Value, "hdlr");
            if (hdlr == null || Encoding.Latin1.GetString(moov, hdlr.Value.Body + 8, 4) != "vide") continue;
            var stbl = Fmp4Boxes.Find(moov, "minf/stbl", mdia.Value.Body, mdia.Value.End);
            if (stbl == null) continue;
            var stsd = Fmp4Boxes.Child(moov, stbl.Value, "stsd");
            var entry = stsd == null ? default : Fmp4Boxes.Read(moov, stsd.Value.Body + 8, stsd.Value.End).FirstOrDefault();
            if (entry.Type is null) continue;
            var stts = Fmp4Boxes.Child(moov, stbl.Value, "stts");
            if (stts == null || Fmp4Boxes.U32(moov, stts.Value.Body + 4) == 0)
            {
                if (IsPicture(entry.Type)) continue;
                throw new KeyframeIndexUnavailableException("no sample table (fragmented MP4)");
            }
            var mdhd = Fmp4Boxes.Child(moov, mdia.Value, "mdhd") ?? throw new KeyframeIndexUnavailableException("no mdhd");
            var timescale = (double)Fmp4Boxes.U32(moov, mdhd.Body + (moov[mdhd.Body] == 1 ? 20 : 12));
            if (timescale <= 0) throw new KeyframeIndexUnavailableException("invalid media timescale");

            // Edit list: leading empty edits shift presentation; the first non-empty edit's media_time is subtracted.
            long mediaTime = 0;
            double emptyOffset = 0;
            var edts = Fmp4Boxes.Child(moov, trak, "edts");
            if (edts != null && Fmp4Boxes.Child(moov, edts.Value, "elst") is { } elst)
            {
                var version = moov[elst.Body];
                var count = Fmp4Boxes.U32(moov, elst.Body + 4);
                var entrySize = version == 1 ? 20 : 12;
                if ((long)count * entrySize > elst.End - elst.Body - 8) throw new KeyframeIndexUnavailableException("elst larger than its box");
                var q = elst.Body + 8;
                var nonEmpty = 0;
                for (var i = 0; i < count; i++)
                {
                    long segmentDuration = version == 1 ? (long)Fmp4Boxes.U64(moov, q) : Fmp4Boxes.U32(moov, q);
                    long entryMediaTime  = version == 1 ? BinaryPrimitives.ReadInt64BigEndian(moov.AsSpan(q + 8)) : Fmp4Boxes.I32(moov, q + 4);
                    q += entrySize;
                    if (entryMediaTime == -1)
                    {
                        if (nonEmpty == 0) emptyOffset += movieTimescale > 0 ? segmentDuration / (double)movieTimescale : 0;
                        continue;
                    }
                    if (nonEmpty++ == 0) mediaTime = entryMediaTime;
                }
                if (nonEmpty > 1) throw new KeyframeIndexUnavailableException("multiple non-empty edits");
            }

            // Every table is bounded by its own box (a crafted count cannot drive allocations or reads past the moov), and
            // only the sync samples' times and byte offsets are kept: memory is O(keyframes), never O(samples).
            var sttsEntries = Fmp4Boxes.U32(moov, stts.Value.Body + 4);
            if ((long)sttsEntries * 8 > stts.Value.End - stts.Value.Body - 8) throw new KeyframeIndexUnavailableException("stts larger than its box");
            var sampleCount = 0L;
            for (int i = 0, q = stts.Value.Body + 8; i < sttsEntries; i++, q += 8) sampleCount += Fmp4Boxes.U32(moov, q);
            if (sampleCount <= 0 || sampleCount > MaxSamples) throw new KeyframeIndexUnavailableException("implausible sample count");
            // A still-picture track (cover art: one sample) is not the feature; a motion-JPEG/PNG movie is.
            if (IsPicture(entry.Type) && sampleCount <= 1) continue;

            List<long> sync;
            if (Fmp4Boxes.Child(moov, stbl.Value, "stss") is { } stss)
            {
                var entries = Fmp4Boxes.U32(moov, stss.Body + 4);
                if ((long)entries * 4 > stss.End - stss.Body - 8) throw new KeyframeIndexUnavailableException("stss larger than its box");
                sync = new List<long>((int)entries);
                for (int i = 0, q = stss.Body + 8; i < entries; i++, q += 4)
                {
                    var index = (long)Fmp4Boxes.U32(moov, q) - 1;
                    if (index >= 0 && index < sampleCount) sync.Add(index);
                }
                sync.Sort();
            }
            else
            {
                if (sampleCount > MaxAllSyncSamples) throw new KeyframeIndexUnavailableException("too many samples without a sync table");
                sync = new List<long>((int)sampleCount);
                for (long i = 0; i < sampleCount; i++) sync.Add(i);   // no stss: every sample is a sync sample
            }
            if (sync.Count == 0) throw new KeyframeIndexUnavailableException("no sync samples");

            // Decode times (stts runs) and composition offsets (ctts runs, signed as ffmpeg reads them) at the sync samples.
            var dts = new long[sync.Count];
            {
                long d = 0, at = 0;
                var s = 0;
                for (int i = 0, q = stts.Value.Body + 8; i < sttsEntries && s < sync.Count; i++, q += 8)
                {
                    long c = Fmp4Boxes.U32(moov, q);
                    long delta = Fmp4Boxes.U32(moov, q + 4);
                    while (s < sync.Count && sync[s] < at + c) { dts[s] = d + (sync[s] - at) * delta; s++; }
                    d += c * delta;
                    at += c;
                }
            }
            var cts = new long[sync.Count];
            if (Fmp4Boxes.Child(moov, stbl.Value, "ctts") is { } ctts)
            {
                var entries = Fmp4Boxes.U32(moov, ctts.Body + 4);
                if ((long)entries * 8 > ctts.End - ctts.Body - 8) throw new KeyframeIndexUnavailableException("ctts larger than its box");
                long at = 0;
                var s = 0;
                for (int i = 0, q = ctts.Body + 8; i < entries && s < sync.Count; i++, q += 8)
                {
                    long c = Fmp4Boxes.U32(moov, q);
                    var offset = Fmp4Boxes.I32(moov, q + 4);
                    while (s < sync.Count && sync[s] < at + c) { cts[s] = offset; s++; }
                    at += c;
                }
            }

            // Cumulative video bytes at each sync sample (per-segment bitrate estimates), and each sync sample's own size.
            long[]? cumulative = null;
            long[]? syncSizes = null;
            long? total = null;
            if (Fmp4Boxes.Child(moov, stbl.Value, "stsz") is { } stsz && Fmp4Boxes.U32(moov, stsz.Body + 8) == sampleCount)
            {
                var constant = Fmp4Boxes.U32(moov, stsz.Body + 4);
                if (constant != 0)
                {
                    cumulative = sync.Select(i => i * constant).ToArray();
                    syncSizes  = sync.Select(_ => (long)constant).ToArray();
                    total = sampleCount * constant;
                }
                else if (sampleCount * 4 <= stsz.End - stsz.Body - 12)
                {
                    cumulative = new long[sync.Count];
                    syncSizes  = new long[sync.Count];
                    long bytes = 0;
                    var s = 0;
                    for (long i = 0; i < sampleCount; i++)
                    {
                        var sampleSize = Fmp4Boxes.U32(moov, stsz.Body + 12 + (int)(i * 4));
                        while (s < sync.Count && sync[s] == i) { syncSizes[s] = sampleSize; cumulative[s++] = bytes; }
                        bytes += sampleSize;
                    }
                    total = bytes;
                }
            }

            var points = new SortedDictionary<double, long>();
            var firstSeconds = double.MaxValue;
            long? firstSize = null;
            for (var i = 0; i < sync.Count; i++)
            {
                var seconds = KeyframeIndex.RoundMicroseconds((dts[i] + cts[i] - mediaTime) / timescale + emptyOffset);
                if (!points.ContainsKey(seconds)) points[seconds] = cumulative?[i] ?? -1;
                if (seconds < firstSeconds) { firstSeconds = seconds; firstSize = syncSizes?[i]; }
            }
            var times = points.Keys.ToArray();
            long[]? offsets = cumulative == null ? null : points.Values.ToArray();
            if (offsets != null)
                for (var i = 1; i < offsets.Length; i++)
                    if (offsets[i] < offsets[i - 1]) { offsets = null; break; }
            return new ContainerKeyframes(times, offsets, offsets == null ? null : total, offsets == null ? null : KeyframeByteSpan.Video, bytesRead)
            {
                FirstKeyframeBytes = offsets == null ? null : firstSize,
            };
        }
        throw new KeyframeIndexUnavailableException("no video track");
    }
}
