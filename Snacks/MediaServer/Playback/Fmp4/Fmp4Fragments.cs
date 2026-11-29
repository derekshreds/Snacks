using System.Buffers.Binary;

namespace Snacks.MediaServer.Playback.Fmp4;

/// <summary>
///     One media sample of a fragment. Times are in track timescale ticks of the media timeline (playback time
///     + 10 s); <see cref="Offset"/> is relative to the start of the <c>moof</c> the sample was parsed from.
/// </summary>
public sealed class Fmp4Sample
{
    /// <summary> Decode timestamp. </summary>
    public long Dts { get; set; }

    /// <summary> Duration. </summary>
    public long Duration { get; set; }

    /// <summary> Size in bytes. </summary>
    public int Size { get; set; }

    /// <summary> ISO-BMFF sample flags (bit 16 = <c>sample_is_non_sync_sample</c>). </summary>
    public uint Flags { get; set; }

    /// <summary> Composition offset (PTS − DTS); may be negative (<c>trun</c> v1). </summary>
    public long Cts { get; set; }

    /// <summary> Data offset relative to the parsed <c>moof</c>'s first byte. </summary>
    public long Offset { get; set; }

    /// <summary> Presentation timestamp (<see cref="Dts"/> + <see cref="Cts"/>). </summary>
    public long Pts => Dts + Cts;

    /// <summary> Whether this is a sync sample (keyframe / random access point). </summary>
    public bool IsSync => Fmp4Fragments.IsSync(Flags);
}

/// <summary>
///     Reads and writes the media fragments of single-track fMP4 streams.
/// </summary>
public static class Fmp4Fragments
{
    /// <summary> <c>sample_is_non_sync_sample</c> flag bit. </summary>
    public const uint NonSyncFlag = 0x0001_0000;

    /// <summary> Whether <paramref name="flags"/> describe a sync sample. </summary>
    /// <param name="flags"> ISO-BMFF sample flags. </param>
    public static bool IsSync(uint flags) => (flags & NonSyncFlag) == 0;

    /// <summary>
    ///     Parses every sample described by one <c>moof</c> box held alone in <paramref name="moof"/> (offset 0 =
    ///     the box header). Supports <c>tfhd</c> defaults with <c>trex</c> fallbacks, <c>tfdt</c> v0/v1 and any
    ///     number of <c>trun</c> v0/v1 boxes with data offsets and first-sample flags.
    /// </summary>
    /// <param name="moof"> The <c>moof</c> box bytes. </param>
    /// <param name="defaults"> The track's <c>trex</c> defaults. </param>
    /// <param name="sequence"> The <c>mfhd</c> sequence number. </param>
    /// <exception cref="InvalidDataException"> When the box is not a well-formed <c>moof</c>. </exception>
    public static List<Fmp4Sample> ParseMoof(ReadOnlySpan<byte> moof, Fmp4TrackDefaults defaults, out uint sequence)
    {
        var top = Fmp4Boxes.Read(moof);
        if (top.Count == 0 || top[0].Type != "moof") throw new InvalidDataException("Expected a moof box.");
        var box  = top[0];
        var mfhd = Fmp4Boxes.Child(moof, box, "mfhd") ?? throw new InvalidDataException("moof without mfhd.");
        sequence = Fmp4Boxes.U32(moof, mfhd.Body + 4);

        var samples = new List<Fmp4Sample>();
        foreach (var traf in Fmp4Boxes.Read(moof, box.Body, box.End))
        {
            if (traf.Type != "traf") continue;
            var tfhd  = Fmp4Boxes.Child(moof, traf, "tfhd") ?? throw new InvalidDataException("traf without tfhd.");
            var flags = Fmp4Boxes.Flags(moof, tfhd);
            var p     = tfhd.Body + 4 + 4;   // version/flags + track id
            long dataBase = box.Start;
            if ((flags & 0x1) != 0) { dataBase = (long)Fmp4Boxes.U64(moof, p); p += 8; }
            if ((flags & 0x2) != 0) p += 4;
            uint defaultDuration = defaults.Duration, defaultSize = defaults.Size, defaultFlags = defaults.Flags;
            if ((flags & 0x8) != 0)  { defaultDuration = Fmp4Boxes.U32(moof, p); p += 4; }
            if ((flags & 0x10) != 0) { defaultSize     = Fmp4Boxes.U32(moof, p); p += 4; }
            if ((flags & 0x20) != 0) { defaultFlags    = Fmp4Boxes.U32(moof, p); }

            var tfdt = Fmp4Boxes.Child(moof, traf, "tfdt") ?? throw new InvalidDataException("traf without tfdt.");
            long dts = moof[tfdt.Body] == 1 ? (long)Fmp4Boxes.U64(moof, tfdt.Body + 4) : Fmp4Boxes.U32(moof, tfdt.Body + 4);
            var dataPos = dataBase;
            foreach (var trun in Fmp4Boxes.Read(moof, traf.Body, traf.End))
            {
                if (trun.Type != "trun") continue;
                var version   = moof[trun.Body];
                var trunFlags = Fmp4Boxes.Flags(moof, trun);
                var q         = trun.Body + 4;
                var count     = Fmp4Boxes.U32(moof, q); q += 4;
                if ((trunFlags & 0x1) != 0) { dataPos = dataBase + Fmp4Boxes.I32(moof, q); q += 4; }
                uint? firstFlags = null;
                if ((trunFlags & 0x4) != 0) { firstFlags = Fmp4Boxes.U32(moof, q); q += 4; }
                for (var i = 0; i < count; i++)
                {
                    var duration    = defaultDuration;
                    var size        = defaultSize;
                    var sampleFlags = defaultFlags;
                    long cts = 0;
                    if ((trunFlags & 0x100) != 0) { duration    = Fmp4Boxes.U32(moof, q); q += 4; }
                    if ((trunFlags & 0x200) != 0) { size        = Fmp4Boxes.U32(moof, q); q += 4; }
                    if ((trunFlags & 0x400) != 0) { sampleFlags = Fmp4Boxes.U32(moof, q); q += 4; }
                    if (i == 0 && firstFlags is { } first) sampleFlags = first;
                    if ((trunFlags & 0x800) != 0) { cts = version == 1 ? Fmp4Boxes.I32(moof, q) : Fmp4Boxes.U32(moof, q); q += 4; }
                    samples.Add(new Fmp4Sample { Dts = dts, Duration = duration, Size = checked((int)size), Flags = sampleFlags, Cts = cts, Offset = dataPos });
                    dts     += duration;
                    dataPos += size;
                }
            }
        }
        return samples;
    }

    /// <summary> Size of the <c>moof</c> <see cref="WriteMoof"/> produces for <paramref name="sampleCount"/> samples. </summary>
    /// <param name="sampleCount"> Number of samples. </param>
    public static int MoofSize(int sampleCount) => 8 + 16 + (8 + 16 + 20 + (12 + 4 + 4 + sampleCount * 16));

    /// <summary>
    ///     Writes one <c>moof</c>: <c>mfhd.seq = sequence</c>, one <c>traf</c> with <c>tfhd</c>
    ///     flags <c>0x020000</c> (default-base-is-moof), <c>tfdt</c> v1 = the first sample's DTS, and one <c>trun</c>
    ///     (flags <c>0xF01</c>: data offset + per-sample duration, size, flags and composition offset; version 1 when
    ///     any offset is negative) whose data offset points just past the <c>mdat</c> header that follows.
    /// </summary>
    /// <param name="destination"> Receives exactly <see cref="MoofSize"/> bytes. </param>
    /// <param name="sequence"> <c>mfhd</c> sequence number (segment index + 1). </param>
    /// <param name="trackId"> Track id from the init segment. </param>
    /// <param name="samples"> The segment's samples in decode order. </param>
    /// <param name="mdatHeaderSize"> Size of the <c>mdat</c> header written after the <c>moof</c> (8 or 16). </param>
    public static void WriteMoof(byte[] destination, uint sequence, uint trackId, IReadOnlyList<Fmp4Sample> samples, int mdatHeaderSize = 8)
    {
        ArgumentNullException.ThrowIfNull(samples);
        if (samples.Count == 0) throw new ArgumentException("A fragment needs at least one sample.", nameof(samples));
        var n        = samples.Count;
        var anyNeg   = samples.Any(s => s.Cts < 0);
        var trunSize = 12 + 4 + 4 + n * 16;
        const int tfhdSize = 16, tfdtSize = 20, mfhdSize = 16;
        var trafSize = 8 + tfhdSize + tfdtSize + trunSize;
        var moofSize = 8 + mfhdSize + trafSize;
        if (destination.Length < moofSize) throw new ArgumentException("Destination too small.", nameof(destination));

        ArgumentNullException.ThrowIfNull(destination);
        var p = 0;
        void U32(uint v) { BinaryPrimitives.WriteUInt32BigEndian(destination.AsSpan(p), v); p += 4; }
        void I32(int v)  { BinaryPrimitives.WriteInt32BigEndian(destination.AsSpan(p), v); p += 4; }
        void Type(string t) { for (var i = 0; i < 4; i++) destination[p + i] = (byte)t[i]; p += 4; }

        U32((uint)moofSize); Type("moof");
        U32(mfhdSize); Type("mfhd"); U32(0); U32(sequence);
        U32((uint)trafSize); Type("traf");
        U32(tfhdSize); Type("tfhd"); U32(0x020000); U32(trackId);
        U32(tfdtSize); Type("tfdt"); U32(0x0100_0000);
        BinaryPrimitives.WriteUInt64BigEndian(destination.AsSpan(p), checked((ulong)samples[0].Dts)); p += 8;
        U32((uint)trunSize); Type("trun"); U32(((anyNeg ? 1u : 0u) << 24) | 0x000F01); U32((uint)n); I32(moofSize + mdatHeaderSize);
        foreach (var s in samples)
        {
            U32(checked((uint)s.Duration));
            U32((uint)s.Size);
            U32(s.Flags);
            if (anyNeg) I32(checked((int)s.Cts));
            else U32(checked((uint)s.Cts));
        }
    }

    /// <summary> Writes an <c>mdat</c> header for <paramref name="payloadLength"/> bytes (64-bit size above 4 GiB). </summary>
    /// <param name="destination"> Receives 8 or 16 bytes. </param>
    /// <param name="payloadLength"> Payload size. </param>
    /// <returns> The header size written. </returns>
    public static int WriteMdatHeader(Span<byte> destination, long payloadLength)
    {
        if (payloadLength + 8 <= uint.MaxValue)
        {
            BinaryPrimitives.WriteUInt32BigEndian(destination, (uint)(payloadLength + 8));
            "mdat"u8.CopyTo(destination[4..]);
            return 8;
        }
        BinaryPrimitives.WriteUInt32BigEndian(destination, 1);
        "mdat"u8.CopyTo(destination[4..]);
        BinaryPrimitives.WriteUInt64BigEndian(destination[8..], (ulong)(payloadLength + 16));
        return 16;
    }

    /// <summary> Size of the <c>mdat</c> header for <paramref name="payloadLength"/> bytes. </summary>
    /// <param name="payloadLength"> Payload size. </param>
    public static int MdatHeaderSize(long payloadLength) => payloadLength + 8 <= uint.MaxValue ? 8 : 16;
}
