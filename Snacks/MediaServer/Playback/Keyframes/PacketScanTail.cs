using System.Buffers.Binary;

namespace Snacks.MediaServer.Playback.Keyframes;

/// <summary> What lies between the end of a packet scan's last packet and the end of its file. </summary>
public enum TrailingData
{
    /// <summary> Nothing a demuxer would read as packets: the scan read every packet of the file. </summary>
    NoPackets,

    /// <summary> Packets (the scan was cut short), or a container whose trailing data is not inspected. </summary>
    Packets,
}

/// <summary>
///     Inspects the data after a packet scan's last packet (<see cref="KeyframeIndexService.CutShort(KeyframeSource, PacketScanResult, KeyframeIndexOptions)"/>),
///     so a file with a long tail that holds no packet data — zeros or junk after an MPEG-TS recording, only <c>idx1</c>/<c>JUNK</c>
///     chunks after an AVI's last chunk, fonts <c>mkvpropedit</c> appended to a Matroska — gets its index, while a read that a read
///     error cut short (ffprobe ends it with exit code 0 and nothing on stderr) is still refused. Bounded reads only: at most
///     <see cref="Window"/> (Matroska) or <see cref="TsWindow"/> (MPEG-TS) bytes after the last packet, or the AVI chunk headers.
/// </summary>
public static class PacketScanTail
{
    /// <summary> Most bytes read after a Matroska's last packet (a Cluster after a read cut short follows at once). </summary>
    public const int Window = 32 << 20;

    /// <summary> Most bytes read after an MPEG-TS's last packet (beyond the slack). </summary>
    public const int TsWindow = 4 << 20;

    /// <summary> MPEG-TS packet sizes: 188 (TS), 192 (M2TS: a 4-byte timecode before each). </summary>
    private static readonly int[] TsStrides = [188, 192];

    /// <summary> Consecutive sync bytes at one stride that are packets, not chance (1 in 2^40 per offset of random data). </summary>
    private const int SyncRun = 5;

    /// <summary> The Matroska Cluster element id. </summary>
    private static ReadOnlySpan<byte> ClusterId => [0x1F, 0x43, 0xB6, 0x75];

    /// <summary> What follows byte <paramref name="end"/> of the <paramref name="size"/>-byte file at <paramref name="path"/>. </summary>
    /// <param name="path"> The file. </param>
    /// <param name="container"> The probed container short name (the extension decides when absent). </param>
    /// <param name="end"> Where the scan's last packet ends. </param>
    /// <param name="size"> The file's size. </param>
    /// <param name="slack"> Bytes after the last packet that may still be its own container framing (the rest of a TS PES). </param>
    /// <exception cref="IOException"> The file could not be read. </exception>
    public static TrailingData Inspect(string path, string? container, long end, long size, long slack)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        if (end < 0 || end >= size) return TrailingData.NoPackets;
        var name = (container ?? "").ToLowerInvariant();
        var extension = Path.GetExtension(path).ToLowerInvariant();
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 64 * 1024, FileOptions.SequentialScan);
        if (name is "mpegts" or "mpegtsraw" || (name.Length == 0 && extension is ".ts" or ".m2ts" or ".mts")) return TransportStream(stream, end, size, slack);
        if (name is "avi" || (name.Length == 0 && extension == ".avi")) return Avi(stream, end, size);
        if (name is "matroska" or "webm" || (name.Length == 0 && extension is ".mkv" or ".webm" or ".mka")) return Matroska(stream, end, size);
        return TrailingData.Packets;
    }

    /// <summary>
    ///     MPEG-TS: the packets right after the last PES (its own remainder, tables) are skipped; when they run on past
    ///     <paramref name="slack"/> the read was cut short, else what follows them must hold no run of <see cref="SyncRun"/> sync bytes.
    /// </summary>
    private static TrailingData TransportStream(Stream stream, long end, long size, long slack)
    {
        var buffer = Read(stream, end, (int)Math.Min(size - end, TsWindow + slack));
        var data = buffer.AsSpan();
        var q = 0;
        foreach (var stride in TsStrides)
        {
            var first = -1;
            for (var p = 0; p < Math.Min(stride, data.Length - stride); p++)
                if (data[p] == 0x47 && data[p + stride] == 0x47) { first = p; break; }
            if (first < 0) continue;
            q = first;
            while (q < data.Length && data[q] == 0x47) q += stride;
            break;
        }
        // Packets on past the slack (or to the end of what was read, the file going on): a read cut short.
        if (q > slack || (q >= data.Length && end + data.Length < size)) return TrailingData.Packets;
        foreach (var stride in TsStrides)
        {
            for (var o = Math.Min(q, data.Length); o + (SyncRun - 1) * stride < data.Length; o++)
            {
                if (data[o] != 0x47) continue;
                var run = 1;
                while (run < SyncRun && data[o + run * stride] == 0x47) run++;
                if (run == SyncRun) return TrailingData.Packets;
            }
        }
        return TrailingData.NoPackets;
    }

    /// <summary>
    ///     AVI: the RIFF chunks after the last packet's chunk are walked by their headers — a stream chunk (<c>##dc</c>, <c>##db</c>,
    ///     <c>##wb</c>, <c>##tx</c>, <c>##pc</c>) or another <c>LIST</c>/<c>RIFF</c> (an OpenDML <c>movi</c>) holds packets; <c>idx1</c>,
    ///     <c>JUNK</c> and any other chunk are skipped; bytes that are no chunk header (zeros, junk) end the walk.
    /// </summary>
    private static TrailingData Avi(Stream stream, long end, long size)
    {
        Span<byte> header = stackalloc byte[8];
        var position = end + (end & 1);                        // chunks start on even offsets (an odd chunk is padded)
        for (var chunks = 0; chunks < 100_000 && position + 8 <= size; chunks++)
        {
            stream.Position = position;
            stream.ReadExactly(header);
            var id = header[..4];
            foreach (var b in id)
                if (b is < 0x20 or > 0x7E) return TrailingData.NoPackets;
            if (id.SequenceEqual("LIST"u8) || id.SequenceEqual("RIFF"u8)) return TrailingData.Packets;
            if (IsDigit(id[0]) && IsDigit(id[1])
                && (id[2..].SequenceEqual("dc"u8) || id[2..].SequenceEqual("db"u8) || id[2..].SequenceEqual("wb"u8) || id[2..].SequenceEqual("tx"u8) || id[2..].SequenceEqual("pc"u8)))
                return TrailingData.Packets;
            var length = BinaryPrimitives.ReadUInt32LittleEndian(header[4..]);
            position += 8 + length + (length & 1);
        }
        return TrailingData.NoPackets;

        static bool IsDigit(byte b) => b is >= (byte)'0' and <= (byte)'9';
    }

    /// <summary> Matroska: no Cluster element after the last packet (Cues, Tags, Attachments may follow). </summary>
    private static TrailingData Matroska(Stream stream, long end, long size)
    {
        var length = (int)Math.Min(size - end, Window);
        stream.Position = end;
        var buffer = new byte[Math.Min(length, 1 << 20) + 3];
        var carried = 0;
        var left = length;
        while (left > 0)
        {
            var read = stream.Read(buffer, carried, Math.Min(buffer.Length - carried, left));
            if (read <= 0) break;
            left -= read;
            var span = buffer.AsSpan(0, carried + read);
            if (span.IndexOf(ClusterId) >= 0) return TrailingData.Packets;
            carried = Math.Min(3, span.Length);
            span[^carried..].CopyTo(buffer);
        }
        return TrailingData.NoPackets;
    }

    private static byte[] Read(Stream stream, long from, int count)
    {
        var buffer = new byte[count];
        stream.Position = from;
        var total = 0;
        while (total < count)
        {
            var read = stream.Read(buffer, total, count - total);
            if (read <= 0) break;
            total += read;
        }
        return total == count ? buffer : buffer[..total];
    }
}
