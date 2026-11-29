using System.Buffers.Binary;
using System.Text;

namespace Snacks.MediaServer.Playback.Fmp4;

/// <summary> One ISO-BMFF box inside a buffer: its type and byte range. </summary>
/// <param name="Type"> Four-character box type (<c>moov</c>, <c>moof</c> …). </param>
/// <param name="Start"> Offset of the box header. </param>
/// <param name="HeaderSize"> 8, or 16 for a 64-bit size. </param>
/// <param name="End"> Offset just past the box. </param>
public readonly record struct Fmp4Box(string Type, int Start, int HeaderSize, int End)
{
    /// <summary> Offset of the box body (after the header). </summary>
    public int Body => Start + HeaderSize;

    /// <summary> Total size in bytes. </summary>
    public int Size => End - Start;
}

/// <summary>
///     Minimal ISO-BMFF box walking over in-memory buffers.
///     Used for init segments, single <c>moof</c> boxes and MP4 <c>moov</c> sample tables; never for whole media files.
/// </summary>
public static class Fmp4Boxes
{
    /// <summary> Boxes laid out one after another in <c>[start, end)</c>; stops at the first truncated box. </summary>
    /// <param name="buffer"> The bytes. </param>
    /// <param name="start"> First box offset. </param>
    /// <param name="end"> End of the range (exclusive); <c>-1</c> = end of buffer. </param>
    public static List<Fmp4Box> Read(ReadOnlySpan<byte> buffer, int start = 0, int end = -1)
    {
        if (end < 0) end = buffer.Length;
        var boxes = new List<Fmp4Box>();
        var p = start;
        while (p + 8 <= end)
        {
            long size = BinaryPrimitives.ReadUInt32BigEndian(buffer[p..]);
            var header = 8;
            if (size == 1)
            {
                if (p + 16 > end) break;
                size = (long)BinaryPrimitives.ReadUInt64BigEndian(buffer[(p + 8)..]);
                header = 16;
            }
            else if (size == 0)
            {
                size = end - p;
            }
            if (size < header || p + size > end) break;   // truncated
            boxes.Add(new Fmp4Box(TypeOf(buffer, p + 4), p, header, p + (int)size));
            p += (int)size;
        }
        return boxes;
    }

    /// <summary> The first child of <paramref name="parent"/> with <paramref name="type"/>, if any. </summary>
    /// <param name="buffer"> The bytes. </param>
    /// <param name="parent"> The container box. </param>
    /// <param name="type"> Child type. </param>
    public static Fmp4Box? Child(ReadOnlySpan<byte> buffer, Fmp4Box parent, string type)
    {
        foreach (var box in Read(buffer, parent.Body, parent.End))
            if (box.Type == type) return box;
        return null;
    }

    /// <summary> Every child of <paramref name="parent"/> with <paramref name="type"/>. </summary>
    /// <param name="buffer"> The bytes. </param>
    /// <param name="parent"> The container box. </param>
    /// <param name="type"> Child type. </param>
    public static IEnumerable<Fmp4Box> Children(byte[] buffer, Fmp4Box parent, string type)
        => Read(buffer, parent.Body, parent.End).Where(box => box.Type == type);

    /// <summary>
    ///     Finds a box by a slash-separated path (<c>minf/stbl/stsd</c>) within <c>[start, end)</c>. <c>stsd</c>'s
    ///     header fields (version/flags + entry count) are skipped when descending into it.
    /// </summary>
    /// <param name="buffer"> The bytes. </param>
    /// <param name="path"> Box path. </param>
    /// <param name="start"> Range start. </param>
    /// <param name="end"> Range end. </param>
    public static Fmp4Box? Find(ReadOnlySpan<byte> buffer, string path, int start, int end)
    {
        var slash = path.IndexOf('/');
        var head  = slash < 0 ? path : path[..slash];
        var rest  = slash < 0 ? null : path[(slash + 1)..];
        foreach (var box in Read(buffer, start, end))
        {
            if (box.Type != head) continue;
            if (rest == null) return box;
            var body  = box.Type == "stsd" ? box.Body + 8 : box.Body;
            var found = Find(buffer, rest, body, box.End);
            if (found != null) return found;
        }
        return null;
    }

    /// <summary> The four-character type at <paramref name="offset"/>. </summary>
    /// <param name="buffer"> The bytes. </param>
    /// <param name="offset"> Offset of the type field. </param>
    public static string TypeOf(ReadOnlySpan<byte> buffer, int offset) => Encoding.Latin1.GetString(buffer.Slice(offset, 4));

    /// <summary> Reads a full box's version byte. </summary>
    /// <param name="buffer"> The bytes. </param>
    /// <param name="box"> The full box. </param>
    public static byte Version(ReadOnlySpan<byte> buffer, Fmp4Box box) => buffer[box.Body];

    /// <summary> Reads a full box's 24-bit flags. </summary>
    /// <param name="buffer"> The bytes. </param>
    /// <param name="box"> The full box. </param>
    public static uint Flags(ReadOnlySpan<byte> buffer, Fmp4Box box) => BinaryPrimitives.ReadUInt32BigEndian(buffer[box.Body..]) & 0xFFFFFF;

    /// <summary> Big-endian <c>uint32</c> at <paramref name="offset"/>. </summary>
    public static uint U32(ReadOnlySpan<byte> buffer, int offset) => BinaryPrimitives.ReadUInt32BigEndian(buffer[offset..]);

    /// <summary> Big-endian <c>int32</c> at <paramref name="offset"/>. </summary>
    public static int I32(ReadOnlySpan<byte> buffer, int offset) => BinaryPrimitives.ReadInt32BigEndian(buffer[offset..]);

    /// <summary> Big-endian <c>uint64</c> at <paramref name="offset"/>. </summary>
    public static ulong U64(ReadOnlySpan<byte> buffer, int offset) => BinaryPrimitives.ReadUInt64BigEndian(buffer[offset..]);

    /// <summary> Big-endian <c>uint16</c> at <paramref name="offset"/>. </summary>
    public static ushort U16(ReadOnlySpan<byte> buffer, int offset) => BinaryPrimitives.ReadUInt16BigEndian(buffer[offset..]);
}
