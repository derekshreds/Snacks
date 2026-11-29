using System.Buffers.Binary;
using Snacks.MediaServer.Playback.Subtitles;

namespace Snacks.Tests.MediaServer.Playback;

/// <summary>
///     Synthetic PGS (<c>.sup</c>) streams for tests (one bitmap object per event: a
///     white box with a black border and <c>n</c> black bars, then a clearing display set), plus raw display sets of any
///     composition state for the index and re-timing rules.
/// </summary>
internal static class PgsTestFiles
{
    /// <summary> The box events of <c>pgs.mjs</c> on a <paramref name="width"/>×<paramref name="height"/> canvas. </summary>
    /// <param name="width"> Canvas width. </param>
    /// <param name="height"> Canvas height. </param>
    /// <param name="box"> The object's rectangle. </param>
    /// <param name="events"> Start/end seconds of each event (event i shows i + 1 bars). </param>
    public static byte[] BoxEvents(int width, int height, (int X, int Y, int W, int H) box, params (double Start, double End)[] events)
        => Events(width, height, box, PgsCompositionState.Normal, events);

    /// <summary>
    ///     The same events, each cleared by an <i>epoch start</i> with no objects (as some authoring tools
    ///     write clears) — a window read from after a caption's start holds only that clear and drops nothing.
    /// </summary>
    public static byte[] BoxEventsWithEpochStartClears(int width, int height, (int X, int Y, int W, int H) box, params (double Start, double End)[] events)
        => Events(width, height, box, PgsCompositionState.EpochStart, events);

    private static byte[] Events(int width, int height, (int X, int Y, int W, int H) box, PgsCompositionState clearState, (double Start, double End)[] events)
    {
        using var output = new MemoryStream();
        for (var i = 0; i < events.Length; i++)
        {
            var (start, end) = events[i];
            var data = Rle(Bitmap(box.W, box.H, i + 1));
            output.Write(Segment(start, PgsDisplaySets.CompositionSegment, Pcs(width, height, i * 2, PgsCompositionState.EpochStart, false, 1, box.X, box.Y)));
            output.Write(Segment(start, PgsDisplaySets.WindowSegment, Wds(box)));
            output.Write(Segment(start, PgsDisplaySets.PaletteSegment, Pds()));
            output.Write(Segment(start, PgsDisplaySets.ObjectSegment, Ods(box.W, box.H, data)));
            output.Write(Segment(start, PgsDisplaySets.EndSegment, []));
            output.Write(ClearSet(width, height, end, i * 2 + 1, box, clearState));
        }
        return output.ToArray();
    }

    /// <summary> A clearing display set (normal state unless <paramref name="state"/> says otherwise, no objects, its window), as <c>pgs.mjs</c> writes it. </summary>
    public static byte[] ClearSet(int width, int height, double pts, int number, (int X, int Y, int W, int H) box, PgsCompositionState state = PgsCompositionState.Normal)
    {
        using var output = new MemoryStream();
        output.Write(Segment(pts, PgsDisplaySets.CompositionSegment, Pcs(width, height, number, state, false, 0)));
        output.Write(Segment(pts, PgsDisplaySets.WindowSegment, Wds(box)));
        output.Write(Segment(pts, PgsDisplaySets.EndSegment, []));
        return output.ToArray();
    }

    /// <summary> A display set of any state (PCS, a palette when <paramref name="palette"/>, END); payloads are minimal. </summary>
    public static byte[] RawSet(long ticks, PgsCompositionState state, int objects, bool palette = false, int width = 1920, int height = 1080)
    {
        using var output = new MemoryStream();
        output.Write(SegmentTicks(ticks, PgsDisplaySets.CompositionSegment, Pcs(width, height, 0, state, palette, objects, 10, 10)));
        if (palette) output.Write(SegmentTicks(ticks, PgsDisplaySets.PaletteSegment, Pds()));
        output.Write(SegmentTicks(ticks, PgsDisplaySets.EndSegment, []));
        return output.ToArray();
    }

    /// <summary>
    ///     An epoch built up by normal-state updates, as real Blu-ray tracks do — an epoch start at
    ///     <paramref name="start"/> showing object 0 (a box) in palette 0; at +1 s a palette-only update recolouring index 1;
    ///     at +2 s a composition adding object 1 (a second box whose ODS comes in two fragments); a clear at <paramref name="end"/>.
    /// </summary>
    public static byte[] UpdatedEpoch(int width, int height, double start, double end)
    {
        using var output = new MemoryStream();
        (int X, int Y, int W, int H) first = (40, height - 120, 300, 60), second = (width - 340, 40, 300, 60);
        var data0 = Rle(Bitmap(first.W, first.H, 1));
        var data1 = Rle(Bitmap(second.W, second.H, 3));
        // Epoch start: object 0.
        output.Write(Segment(start, PgsDisplaySets.CompositionSegment, PcsObjects(width, height, 0, PgsCompositionState.EpochStart, false, (0, first.X, first.Y))));
        output.Write(Segment(start, PgsDisplaySets.WindowSegment, Wds2(first, second)));
        output.Write(Segment(start, PgsDisplaySets.PaletteSegment, Pds()));
        output.Write(Segment(start, PgsDisplaySets.ObjectSegment, Ods(first.W, first.H, data0)));
        output.Write(Segment(start, PgsDisplaySets.EndSegment, []));
        // Palette-only update: index 1 becomes mid grey (Y 128), index 2 stays black.
        output.Write(Segment(start + 1, PgsDisplaySets.CompositionSegment, PcsObjects(width, height, 1, PgsCompositionState.Normal, true, (0, first.X, first.Y))));
        output.Write(Segment(start + 1, PgsDisplaySets.PaletteSegment, [0, 1, 1, 128, 128, 128, 255]));
        output.Write(Segment(start + 1, PgsDisplaySets.EndSegment, []));
        // A second object, its ODS in two fragments.
        output.Write(Segment(start + 2, PgsDisplaySets.CompositionSegment, PcsObjects(width, height, 2, PgsCompositionState.Normal, false, (0, first.X, first.Y), (1, second.X, second.Y))));
        var half = data1.Length / 2;
        var fragment1 = new byte[11 + half];
        fragment1[1] = 1; fragment1[3] = 0x80;
        var length = data1.Length + 4;
        fragment1[4] = (byte)(length >> 16); fragment1[5] = (byte)(length >> 8); fragment1[6] = (byte)length;
        BinaryPrimitives.WriteUInt16BigEndian(fragment1.AsSpan(7), (ushort)second.W);
        BinaryPrimitives.WriteUInt16BigEndian(fragment1.AsSpan(9), (ushort)second.H);
        data1.AsSpan(0, half).CopyTo(fragment1.AsSpan(11));
        var fragment2 = new byte[4 + data1.Length - half];
        fragment2[1] = 1; fragment2[3] = 0x40;
        data1.AsSpan(half).CopyTo(fragment2.AsSpan(4));
        output.Write(Segment(start + 2, PgsDisplaySets.ObjectSegment, fragment1));
        output.Write(Segment(start + 2, PgsDisplaySets.ObjectSegment, fragment2));
        output.Write(Segment(start + 2, PgsDisplaySets.EndSegment, []));
        // Clear.
        output.Write(Segment(end, PgsDisplaySets.CompositionSegment, PcsObjects(width, height, 3, PgsCompositionState.Normal, false)));
        output.Write(Segment(end, PgsDisplaySets.EndSegment, []));
        return output.ToArray();
    }

    /// <summary> A PCS showing the given objects (id, x, y), each in window 0, not cropped. </summary>
    public static byte[] PcsObjects(int width, int height, int number, PgsCompositionState state, bool paletteUpdate, params (int Id, int X, int Y)[] objects)
    {
        var bytes = new byte[11 + 8 * objects.Length];
        BinaryPrimitives.WriteUInt16BigEndian(bytes, (ushort)width);
        BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(2), (ushort)height);
        bytes[4] = 0x10;
        BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(5), (ushort)number);
        bytes[7] = (byte)state;
        bytes[8] = (byte)(paletteUpdate ? 0x80 : 0);
        bytes[10] = (byte)objects.Length;
        for (var i = 0; i < objects.Length; i++)
        {
            var at = 11 + 8 * i;
            BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(at), (ushort)objects[i].Id);
            bytes[at + 2] = 0;
            bytes[at + 3] = 0;
            BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(at + 4), (ushort)objects[i].X);
            BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(at + 6), (ushort)objects[i].Y);
        }
        return bytes;
    }

    private static byte[] Wds2((int X, int Y, int W, int H) a, (int X, int Y, int W, int H) b)
    {
        var bytes = new byte[19];
        bytes[0] = 2;
        foreach (var (box, at, id) in new[] { (a, 1, 0), (b, 10, 1) })
        {
            bytes[at] = (byte)id;
            BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(at + 1), (ushort)box.X);
            BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(at + 3), (ushort)box.Y);
            BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(at + 5), (ushort)box.W);
            BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(at + 7), (ushort)box.H);
        }
        return bytes;
    }

    public static byte[] Segment(double seconds, byte type, byte[] payload) => SegmentTicks(PgsDisplaySets.Ticks(seconds), type, payload);

    public static byte[] SegmentTicks(long ticks, byte type, byte[] payload)
    {
        var bytes = new byte[PgsDisplaySets.HeaderSize + payload.Length];
        bytes[0] = (byte)'P';
        bytes[1] = (byte)'G';
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(2), (uint)(ticks & 0xFFFFFFFF));
        bytes[10] = type;
        BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(11), (ushort)payload.Length);
        payload.CopyTo(bytes, PgsDisplaySets.HeaderSize);
        return bytes;
    }

    private static byte[] Pcs(int width, int height, int number, PgsCompositionState state, bool paletteUpdate, int objects, int x = 0, int y = 0)
    {
        var bytes = new byte[11 + (objects > 0 ? 8 : 0)];
        BinaryPrimitives.WriteUInt16BigEndian(bytes, (ushort)width);
        BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(2), (ushort)height);
        bytes[4] = 0x10;
        BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(5), (ushort)number);
        bytes[7] = (byte)state;
        bytes[8] = (byte)(paletteUpdate ? 0x80 : 0);
        bytes[9] = 0;
        bytes[10] = (byte)objects;
        if (objects > 0)
        {
            // object id 0, window id 0, not cropped, at (x, y).
            BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(15), (ushort)x);
            BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(17), (ushort)y);
        }
        return bytes;
    }

    private static byte[] Wds((int X, int Y, int W, int H) box)
    {
        var bytes = new byte[10];
        bytes[0] = 1;
        BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(2), (ushort)box.X);
        BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(4), (ushort)box.Y);
        BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(6), (ushort)box.W);
        BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(8), (ushort)box.H);
        return bytes;
    }

    /// <summary> Palette 0: index 0 transparent, 1 white (Y 235), 2 black (Y 16) — <c>pgs.mjs</c>'s. </summary>
    private static byte[] Pds() => [0, 0, 0, 16, 128, 128, 0, 1, 235, 128, 128, 255, 2, 16, 128, 128, 255];

    private static byte[] Ods(int width, int height, byte[] data)
    {
        var length = data.Length + 4;
        var bytes = new byte[11 + data.Length];
        bytes[2] = 0;                 // version
        bytes[3] = 0xC0;              // first and last fragment
        bytes[4] = (byte)(length >> 16);
        bytes[5] = (byte)(length >> 8);
        bytes[6] = (byte)length;
        BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(7), (ushort)width);
        BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(9), (ushort)height);
        data.CopyTo(bytes, 11);
        return bytes;
    }

    private static int[][] Bitmap(int width, int height, int bars)
    {
        var rows = new int[height][];
        for (var y = 0; y < height; y++)
        {
            var row = new int[width];
            for (var x = 0; x < width; x++)
            {
                row[x] = y < 6 || y >= height - 6 || x < 6 || x >= width - 6 ? 2 : 1;
                for (var b = 0; b < bars; b++)
                    if (x >= 40 + b * 40 && x < 60 + b * 40 && y > height / 5 && y < height * 4 / 5) row[x] = 2;
            }
            rows[y] = row;
        }
        return rows;
    }

    /// <summary> PGS run-length encoding of palette-index rows (<c>pgs.mjs</c>'s <c>rle</c>). </summary>
    private static byte[] Rle(int[][] rows)
    {
        var output = new List<byte>();
        foreach (var row in rows)
        {
            var i = 0;
            while (i < row.Length)
            {
                var c = row[i];
                var length = 1;
                while (i + length < row.Length && row[i + length] == c && length < 16383) length++;
                if (c != 0 && length <= 2)
                {
                    for (var k = 0; k < length; k++) output.Add((byte)c);
                }
                else if (c == 0)
                {
                    output.Add(0);
                    if (length < 64) output.Add((byte)length);
                    else { output.Add((byte)(0x40 | (length >> 8))); output.Add((byte)length); }
                }
                else
                {
                    output.Add(0);
                    if (length < 64) output.Add((byte)(0x80 | length));
                    else { output.Add((byte)(0xC0 | (length >> 8))); output.Add((byte)length); }
                    output.Add((byte)c);
                }
                i += length;
            }
            output.Add(0);
            output.Add(0);
        }
        return output.ToArray();
    }
}
