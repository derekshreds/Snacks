using System.Buffers.Binary;

namespace Snacks.MediaServer.Playback.Subtitles;

/******************************************************************
 *  Model
 ******************************************************************/

/// <summary> <c>composition_state</c> of a PGS presentation composition segment. </summary>
public enum PgsCompositionState : byte
{
    /// <summary> An update of the current epoch (palette-only changes, objects defined earlier in the epoch). </summary>
    Normal = 0x00,

    /// <summary> A refresh point: the display set carries everything it shows (a decoder may start here). </summary>
    AcquisitionPoint = 0x40,

    /// <summary> A new epoch: every object, window and palette is defined anew. </summary>
    EpochStart = 0x80,
}

/// <summary>
///     One PGS display set of a <c>.sup</c> file: the segments from a presentation composition segment (PCS) through its
///     END segment. Times are in 90 kHz ticks on the source clock, unwrapped past the format's 32 bits.
/// </summary>
/// <param name="Pts"> PTS of the PCS (90 kHz, unwrapped). </param>
/// <param name="State"> Composition state. </param>
/// <param name="Objects"> Composition objects shown (0 = the screen is cleared). </param>
/// <param name="Offset"> Byte offset of the first segment in the file. </param>
/// <param name="Length"> Bytes of the whole display set. </param>
public sealed record PgsDisplaySet(long Pts, PgsCompositionState State, int Objects, long Offset, int Length);

/// <summary> The display sets of one <c>.sup</c> file, in file order, and its video (canvas) size. </summary>
/// <param name="Sets"> Display sets. </param>
/// <param name="VideoWidth"> Canvas width from the first PCS (1920 when the file has none). </param>
/// <param name="VideoHeight"> Canvas height from the first PCS (1080 when the file has none). </param>
public sealed record PgsIndex(IReadOnlyList<PgsDisplaySet> Sets, int VideoWidth, int VideoHeight);

/// <summary> A <c>.sup</c> file that is not a well-formed sequence of PGS segments. </summary>
public sealed class PgsFormatException : Exception
{
    /// <summary> Creates the exception. </summary>
    /// <param name="message"> What is wrong. </param>
    public PgsFormatException(string message) : base(message) { }
}

/******************************************************************
 *  Index and per-chunk writer
 ******************************************************************/

/// <summary>
///     PGS (<c>.sup</c>, Blu-ray presentation graphics) display sets: an index of a sidecar extracted once per (file version,
///     track), and the small re-timed <c>.sup</c> every burn-in chunk gets from it.
/// </summary>
/// <remarks>
///     <para><b>Format.</b> A flat list of segments: <c>"PG"</c>, PTS (u32, 90 kHz), DTS (u32), type (u8: 0x14 PDS palette, 0x15
///     ODS object, 0x16 PCS composition, 0x17 WDS window, 0x80 END), size (u16), payload. A display set runs from a PCS to its
///     END; the PCS payload starts with the video size (u16 × 2), the frame rate (u8), the composition number (u16), the
///     composition state (u8), the palette-update flag (u8), the palette id (u8) and the object count (u8).</para>
///     <para><b>Per chunk.</b> ffmpeg's sub2video renders an event only from the display sets it reads, so a chunk's file
///     starts with everything that defines the screen at the chunk's first frame — every display set from the last epoch start
///     (or acquisition point) at or before it, re-timed just before that frame — then every display set until past the chunk's
///     end at its own time. Real Blu-ray tracks update palettes and compositions within an epoch (normal-state display sets),
///     so the state is carried from the epoch start, not only the last display set. A chunk that starts with nothing on screen
///     still begins with a display set there (the one that cleared it, or a synthesized empty epoch start).</para>
///     <para><b>Times.</b> Written relative to an offset the chunk passes to ffmpeg with <c>-itsoffset</c> (PGS times are
///     32-bit: a late DVR clock would wrap), and <see cref="DisplayLead"/> early: a display set at the exact time of a frame
///     otherwise first shows on the frame after it (measured).</para>
/// </remarks>
public static class PgsDisplaySets
{
    /// <summary> PGS clock rate. </summary>
    public const int Clock = 90_000;

    /// <summary> Segment header size. </summary>
    public const int HeaderSize = 13;

    /// <summary> Segment types. </summary>
    public const byte PaletteSegment = 0x14, ObjectSegment = 0x15, CompositionSegment = 0x16, WindowSegment = 0x17, EndSegment = 0x80;

    /// <summary> Ticks a display set is written before its own time, so it shows on the frame at that time (0.5 ms). </summary>
    public const long DisplayLead = Clock / 2000;

    /// <summary> How far before a chunk's first frame the state that defines its screen is re-timed (0.1 s). </summary>
    public const long StateLead = Clock / 10;

    /// <summary>
    ///     How far past a chunk's read end its last display set must show to be the subtitle frame after its last
    ///     video frame (2 ms; <see cref="WriteChunk"/> otherwise ends the file with an empty one).
    /// </summary>
    public const long SentinelMarginTicks = Clock / 500;

    /// <summary> Largest <c>.sup</c> the index accepts (a feature's track is tens of MB). </summary>
    public const long MaxFileBytes = 1L << 30;

    /******************************************************************
     *  Structure bounds
     ******************************************************************/

    /// <summary>
    ///     Largest canvas (PCS video size) accepted: ffmpeg's sub2video allocates an RGBA canvas of this size per burn-in process
    ///     and scales it on every update (a 16000×16000 canvas cost 1.24 GB per ffmpeg and 6× the wall time). Blu-ray and UHD
    ///     tracks are 1920×1080; 4096×2304 leaves room for any real one.
    /// </summary>
    public const int MaxCanvasWidth = 4096, MaxCanvasHeight = 2304;

    /// <summary> Most segments in one display set (a set defines at most two objects, each in a few fragments). </summary>
    public const int MaxSegmentsPerSet = 512;

    /// <summary> Most bytes in one display set (two full-canvas 4096×2304 objects RLE-coded fit with room to spare). </summary>
    public const int MaxSetBytes = 16 << 20;

    /// <summary> Most display sets in a track (a three-hour feature with an update every frame has ≈ 260 k; real tracks have a few thousand). </summary>
    public const int MaxSets = 400_000;

    /// <summary>
    ///     Most display sets in one epoch (from an epoch start or acquisition point to the next): a chunk's leading state is
    ///     rebuilt from them (<see cref="WriteChunk"/>), so its cost is bounded by this. Real tracks start an epoch per caption.
    /// </summary>
    public const int MaxSetsPerEpoch = 4096;

    /// <summary> Most bytes in one epoch (the state a chunk's leading set is rebuilt from is read whole). </summary>
    public const long MaxEpochBytes = 64L << 20;

    /// <summary>
    ///     Most display sets in any one second (one per frame at 60 fps): bounds the sets a chunk carries — ffmpeg composites and
    ///     scales each (≈ 12 ms here), so 100 a second made a 4 s chunk take 4.6 s; 60 keeps a burn-in chunk near realtime.
    /// </summary>
    public const int MaxSetsPerSecond = 60;

    /// <summary>
    ///     A display set earlier than the one before it by up to this much (90 kHz) is moved to that one's time (a muxer's
    ///     rounding); a larger step back is refused — it would put every later set into every chunk.
    /// </summary>
    public const long MaxBackwardStep = Clock / 2;

    /// <summary> Reads the display sets of a <c>.sup</c> stream (headers and composition segments only; payloads are skipped). </summary>
    /// <remarks>
    ///     <para><b>Bounds.</b> A structurally valid but hostile track is refused: a canvas over
    ///     <see cref="MaxCanvasWidth"/>×<see cref="MaxCanvasHeight"/> (every PCS), a display set over
    ///     <see cref="MaxSegmentsPerSet"/> segments or <see cref="MaxSetBytes"/>, more than <see cref="MaxSets"/> sets, an epoch
    ///     over <see cref="MaxSetsPerEpoch"/> sets or <see cref="MaxEpochBytes"/>, more than <see cref="MaxSetsPerSecond"/> sets in
    ///     a second, or a set more than <see cref="MaxBackwardStep"/> before the previous one (smaller steps are moved up), so
    ///     the sets are in time order and <see cref="Window"/> can search them.</para>
    ///     <para><b>32-bit times.</b> PTS are unwrapped past 32 bits from the first one, which is placed nearest
    ///     <paramref name="expectedStartSeconds"/> (the track's clock at the source's start): otherwise a TS whose clock is
    ///     already past 13.25 h when the track starts would be indexed 13.25 h early.</para>
    /// </remarks>
    /// <param name="stream"> A readable, seekable stream positioned at the file's start. </param>
    /// <param name="expectedStartSeconds"> Where the track's clock is expected to begin (0 for 0-based sidecars). </param>
    /// <exception cref="PgsFormatException"> The stream is not a well-formed, bounded sequence of PGS segments. </exception>
    public static PgsIndex Index(Stream stream, double expectedStartSeconds = 0)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (!stream.CanSeek) throw new ArgumentException("The stream must be seekable.", nameof(stream));
        if (stream.Length > MaxFileBytes) throw new PgsFormatException("The subtitle track is too large.");
        var sets = new List<PgsDisplaySet>();
        Span<byte> header = stackalloc byte[HeaderSize];
        Span<byte> pcs = stackalloc byte[11];
        int width = 0, height = 0;
        long wrap = 0, previous = -1;
        long setOffset = -1, setPts = 0, lastSetPts = long.MinValue;
        var setSegments = 0;
        var state = PgsCompositionState.Normal;
        var objects = 0;
        int epochSets = 0;
        long epochBytes = 0;
        var recent = new Queue<long>();
        var expected = double.IsFinite(expectedStartSeconds) && expectedStartSeconds > 0 ? Ticks(expectedStartSeconds) : 0;
        while (true)
        {
            var at = stream.Position;
            var read = ReadUpTo(stream, header);
            if (read == 0) break;
            if (read < HeaderSize || header[0] != (byte)'P' || header[1] != (byte)'G')
                throw new PgsFormatException($"No PGS segment at byte {at}.");
            var raw = BinaryPrimitives.ReadUInt32BigEndian(header[2..]);
            var type = header[10];
            var size = BinaryPrimitives.ReadUInt16BigEndian(header[11..]);
            if (stream.Length - stream.Position < size) throw new PgsFormatException($"The segment at byte {at} runs past the end of the file.");
            // The first time is placed nearest the expected start (whole wraps of 2^32 ticks); then a large step backwards is a
            // wrap (sets are in presentation order).
            if (previous < 0 && expected > (1L << 31)) wrap = Math.Max(0, (long)Math.Round((expected - (double)raw) / (1L << 32))) << 32;
            else if (previous >= 0 && raw + wrap < previous - (1L << 31)) wrap += 1L << 32;
            var pts = raw + wrap;
            previous = pts;
            if (setOffset >= 0 && ++setSegments > MaxSegmentsPerSet) throw new PgsFormatException($"The display set at byte {setOffset} has too many segments.");
            switch (type)
            {
                case CompositionSegment:
                    if (size < 11) throw new PgsFormatException($"A composition segment at byte {at} is too short.");
                    if (ReadUpTo(stream, pcs) < 11) throw new PgsFormatException("Truncated composition segment.");
                    stream.Seek(size - 11, SeekOrigin.Current);
                    if (setOffset >= 0) throw new PgsFormatException($"A display set at byte {setOffset} has no END segment.");
                    var canvasWidth  = BinaryPrimitives.ReadUInt16BigEndian(pcs);
                    var canvasHeight = BinaryPrimitives.ReadUInt16BigEndian(pcs[2..]);
                    if (canvasWidth is < 1 or > MaxCanvasWidth || canvasHeight is < 1 or > MaxCanvasHeight)
                        throw new PgsFormatException($"The composition at byte {at} has an unsupported canvas ({canvasWidth}x{canvasHeight}).");
                    setOffset = at;
                    setSegments = 1;
                    setPts = pts;
                    if (width == 0)
                    {
                        width  = canvasWidth;
                        height = canvasHeight;
                    }
                    state = (PgsCompositionState)(pcs[7] & 0xC0);
                    objects = pcs[10];
                    break;
                case EndSegment:
                    stream.Seek(size, SeekOrigin.Current);
                    if (setOffset < 0) throw new PgsFormatException($"An END segment at byte {at} has no composition segment.");
                    var length = stream.Position - setOffset;
                    if (length > MaxSetBytes) throw new PgsFormatException($"The display set at byte {setOffset} is too large.");
                    if (sets.Count >= MaxSets) throw new PgsFormatException("The subtitle track has too many display sets.");
                    if (setPts < lastSetPts)
                    {
                        if (lastSetPts - setPts > MaxBackwardStep) throw new PgsFormatException($"The display set at byte {setOffset} is out of time order.");
                        setPts = lastSetPts;
                    }
                    lastSetPts = setPts;
                    if (state != PgsCompositionState.Normal) { epochSets = 0; epochBytes = 0; }
                    if (++epochSets > MaxSetsPerEpoch || (epochBytes += length) > MaxEpochBytes)
                        throw new PgsFormatException($"The subtitle epoch ending at byte {stream.Position} is too long.");
                    recent.Enqueue(setPts);
                    while (recent.Peek() <= setPts - Clock) recent.Dequeue();
                    if (recent.Count > MaxSetsPerSecond) throw new PgsFormatException("The subtitle track has too many display sets in one second.");
                    sets.Add(new PgsDisplaySet(setPts, state, objects, setOffset, (int)length));
                    setOffset = -1;
                    break;
                case PaletteSegment or ObjectSegment or WindowSegment:
                    if (setOffset < 0) throw new PgsFormatException($"A segment at byte {at} is outside a display set.");
                    stream.Seek(size, SeekOrigin.Current);
                    break;
                default:
                    throw new PgsFormatException($"Unknown PGS segment type 0x{type:x2} at byte {at}.");
            }
        }
        if (setOffset >= 0) throw new PgsFormatException("The last display set has no END segment.");
        return new PgsIndex(sets, width > 0 ? width : 1920, height > 0 ? height : 1080);
    }

    /// <summary>
    ///     The display sets a chunk whose first output frame is at source time <paramref name="from"/> and which reads up to
    ///     <paramref name="to"/> needs: (leading) every set from the last epoch start or acquisition point at or before
    ///     <paramref name="from"/> through the last set at or before it — empty when the track has none there — and (following)
    ///     every set after <paramref name="from"/> and before <paramref name="to"/>, plus the first one at or after it.
    /// </summary>
    /// <param name="index"> The track. </param>
    /// <param name="from"> Source time (seconds) of the chunk's first output frame. </param>
    /// <param name="to"> Source time (seconds) the chunk reads to. </param>
    public static (IReadOnlyList<PgsDisplaySet> Leading, IReadOnlyList<PgsDisplaySet> Following) Window(PgsIndex index, double from, double to)
    {
        ArgumentNullException.ThrowIfNull(index);
        var start = Ticks(from);
        var end   = Ticks(to);
        var sets  = index.Sets;
        // The last set at or before the first frame (the sets are in time order: Index), and the epoch it belongs to (at most
        // MaxSetsPerEpoch sets back).
        int lo = 0, hi = sets.Count - 1, last = -1;
        while (lo <= hi)
        {
            var mid = lo + (hi - lo) / 2;
            if (sets[mid].Pts <= start) { last = mid; lo = mid + 1; }
            else hi = mid - 1;
        }
        var leading = new List<PgsDisplaySet>();
        if (last >= 0)
        {
            var first = last;
            while (first > 0 && sets[first].State == PgsCompositionState.Normal) first--;
            for (var i = first; i <= last; i++) leading.Add(sets[i]);
        }
        var following = new List<PgsDisplaySet>();
        for (var i = last + 1; i < sets.Count; i++)
        {
            following.Add(sets[i]);
            if (sets[i].Pts >= end) break;
        }
        return (leading, following);
    }

    /// <summary>
    ///     <paramref name="index"/> without the normal-state display sets before its first epoch start or acquisition
    ///     point. A seeked window of a track (<see cref="VttService.ExtractImageWindowAsync"/>) can begin inside an epoch whose
    ///     start it does not hold; those updates reference objects and palettes the window never defines. A
    ///     window that had to drop any is not used for a chunk (<see cref="BurnInSubtitleSource"/> reads a longer one or waits
    ///     for the whole track) — its chunk would have been cached without a caption that was on screen.
    /// </summary>
    /// <param name="index"> A window's index. </param>
    public static PgsIndex FromFirstEpoch(PgsIndex index)
    {
        ArgumentNullException.ThrowIfNull(index);
        var first = 0;
        while (first < index.Sets.Count && index.Sets[first].State == PgsCompositionState.Normal) first++;
        return first == 0 ? index : index with { Sets = index.Sets.Skip(first).ToList() };
    }

    /// <summary>
    ///     Writes the <c>.sup</c> of one burn-in chunk: the screen at <paramref name="from"/> as one display set
    ///     <see cref="StateLead"/> before it — <see cref="Window"/>'s leading set as is when it is the only one, else the state
    ///     its epoch built up to the last of them rebuilt as one epoch start (<see cref="WriteState"/>), or an empty epoch start
    ///     when there is none — then the following sets at their own times, every time <see cref="DisplayLead"/> early and
    ///     relative to <paramref name="offset"/>.
    /// </summary>
    /// <remarks>
    ///     The leading sets are rebuilt into one, not replayed one tick apart: ffmpeg decodes, composites and scales each
    ///     replayed set — 500 normal-state updates since the epoch start would make a 4 s chunk take 6.3 s, 10 000 about 170 s.
    ///     One rebuilt set renders the same screen (ffmpeg's <c>pgssubdec</c> flushes its objects and palettes at an epoch start, then
    ///     takes the definitions it carries).
    /// </remarks>
    /// <param name="source"> The track's <c>.sup</c> (readable, seekable). </param>
    /// <param name="index"> Its index. </param>
    /// <param name="from"> Track time of the chunk's first output frame. </param>
    /// <param name="to"> Track time the chunk reads to. </param>
    /// <param name="offset">
    ///     Track time of PTS 0 in the output (≤ <paramref name="from"/> − <see cref="StateLead"/>); negative for a sidecar whose
    ///     clock is behind the source's (its <c>-itsoffset</c> stays the source time, ≥ 0).
    /// </param>
    /// <param name="output"> Where the chunk's file goes. </param>
    /// <returns> The number of display sets written. </returns>
    public static int WriteChunk(Stream source, PgsIndex index, double from, double to, double offset, Stream output)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(index);
        ArgumentNullException.ThrowIfNull(output);
        if (!(double.IsFinite(from) && double.IsFinite(to) && double.IsFinite(offset)) || to < from)
            throw new ArgumentOutOfRangeException(nameof(offset));
        var (leading, following) = Window(index, from, to);
        var origin = Ticks(offset);
        var lead = Math.Max(0, Ticks(from) - StateLead - origin);
        var written = 0;
        if (leading.Count == 0) output.Write(Clear(index.VideoWidth, index.VideoHeight, lead));
        else if (leading.Count == 1) CopySet(source, leading[0], lead, output);
        else WriteState(source, leading, lead, output);
        written++;
        var floor = lead + 1;
        foreach (var set in following)
        {
            CopySet(source, set, Math.Max(floor, set.Pts - DisplayLead - origin), output);
            written++;
        }
        // A chunk past the track's last display set ends with an empty one a second past its read end, so the
        // overlay has a subtitle frame after every video frame and never waits for the file's end — which FFmpeg 7.1 can drop
        // when it reaches the filtergraph before the first video frame (BurnInSubtitleSource.TrimRange).
        if (following.Count == 0 || following[^1].Pts - DisplayLead <= Ticks(to) + SentinelMarginTicks)
        {
            output.Write(Clear(index.VideoWidth, index.VideoHeight, Math.Max(floor, Ticks(to + 1) - origin)));
            written++;
        }
        return written;
    }

    /// <summary>
    ///     The screen after <paramref name="epoch"/> (an epoch's sets, from its epoch start or acquisition point — or the track's
    ///     first set — through the last one at or before a chunk's first frame) as one display set at <paramref name="pts"/>:
    ///     the last composition with state epoch start and no palette-only flag, the last window definition, the palette it
    ///     names with every entry the epoch set (palette segments update entries in place), and the latest complete definition
    ///     (every fragment) of each object it shows.
    /// </summary>
    /// <param name="source"> The track. </param>
    /// <param name="epoch"> The sets, in order (bounded by <see cref="MaxSetsPerEpoch"/>). </param>
    /// <param name="pts"> Time to write (90 kHz, relative). </param>
    /// <param name="output"> Where it goes. </param>
    internal static void WriteState(Stream source, IReadOnlyList<PgsDisplaySet> epoch, long pts, Stream output)
    {
        byte[]? composition = null, window = null;
        var palettes = new Dictionary<byte, (byte Version, SortedDictionary<byte, (byte Y, byte Cr, byte Cb, byte A)> Entries)>();
        var objects  = new Dictionary<ushort, List<byte[]>>();
        foreach (var set in epoch)
        {
            var bytes = ReadSet(source, set);
            for (var at = 0; at + HeaderSize <= bytes.Length;)
            {
                var type = bytes[at + 10];
                var size = BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(at + 11));
                if (at + HeaderSize + size > bytes.Length) throw new PgsFormatException("The subtitle track changed while it was read.");
                var payload = bytes.AsSpan(at + HeaderSize, size);
                switch (type)
                {
                    case CompositionSegment:
                        composition = payload.ToArray();
                        break;
                    case WindowSegment:
                        window = payload.ToArray();
                        break;
                    case PaletteSegment when size >= 2:
                        if (!palettes.TryGetValue(payload[0], out var palette)) palettes[payload[0]] = palette = (payload[1], new SortedDictionary<byte, (byte, byte, byte, byte)>());
                        palettes[payload[0]] = palette with { Version = payload[1] };
                        for (var e = 2; e + 5 <= size; e += 5) palette.Entries[payload[e]] = (payload[e + 1], payload[e + 2], payload[e + 3], payload[e + 4]);
                        break;
                    case ObjectSegment when size >= 4:
                        var id = BinaryPrimitives.ReadUInt16BigEndian(payload);
                        if ((payload[3] & 0x80) != 0) objects[id] = [payload.ToArray()];   // the first fragment starts a new definition
                        else if (objects.TryGetValue(id, out var fragments)) fragments.Add(payload.ToArray());
                        break;
                }
                at += HeaderSize + size;
            }
        }
        if (composition == null || composition.Length < 11) throw new PgsFormatException("The subtitle epoch has no composition.");
        composition[7] = (byte)((composition[7] & 0x3F) | (byte)PgsCompositionState.EpochStart);
        composition[8] = 0;                                                    // not a palette-only update: everything follows
        output.Write(SegmentBytes(pts, CompositionSegment, composition));
        if (window != null) output.Write(SegmentBytes(pts, WindowSegment, window));
        if (palettes.TryGetValue(composition[9], out var shown))
        {
            var pds = new byte[2 + 5 * shown.Entries.Count];
            pds[0] = composition[9];
            pds[1] = shown.Version;
            var e = 2;
            foreach (var (entry, (y, cr, cb, a)) in shown.Entries)
            {
                pds[e] = entry; pds[e + 1] = y; pds[e + 2] = cr; pds[e + 3] = cb; pds[e + 4] = a;
                e += 5;
            }
            output.Write(SegmentBytes(pts, PaletteSegment, pds));
        }
        var written = new HashSet<ushort>();
        for (int i = 0, at = 11; i < composition[10] && at + 8 <= composition.Length; i++)
        {
            var id = BinaryPrimitives.ReadUInt16BigEndian(composition.AsSpan(at));
            if (written.Add(id) && objects.TryGetValue(id, out var fragments))
                foreach (var fragment in fragments) output.Write(SegmentBytes(pts, ObjectSegment, fragment));
            at += (composition[at + 3] & 0x80) != 0 ? 16 : 8;                   // a cropped object carries its crop rectangle
        }
        output.Write(SegmentBytes(pts, EndSegment, []));
    }

    /// <summary> An empty epoch start (a PCS showing nothing, then END): clears the screen at <paramref name="pts"/>. </summary>
    /// <param name="width"> Canvas width. </param>
    /// <param name="height"> Canvas height. </param>
    /// <param name="pts"> Time (90 kHz, 0 … 2³² − 1). </param>
    public static byte[] Clear(int width, int height, long pts)
    {
        var bytes = new byte[HeaderSize + 11 + HeaderSize];
        WriteHeader(bytes, pts, CompositionSegment, 11);
        var pcs = bytes.AsSpan(HeaderSize, 11);
        BinaryPrimitives.WriteUInt16BigEndian(pcs, (ushort)Math.Clamp(width, 1, ushort.MaxValue));
        BinaryPrimitives.WriteUInt16BigEndian(pcs[2..], (ushort)Math.Clamp(height, 1, ushort.MaxValue));
        pcs[4] = 0x10;                                   // frame rate code (ignored by decoders)
        pcs[7] = (byte)PgsCompositionState.EpochStart;   // composition number 0, state, no palette update, palette 0, 0 objects
        WriteHeader(bytes.AsSpan(HeaderSize + 11), pts, EndSegment, 0);
        return bytes;
    }

    /// <summary> Seconds → 90 kHz ticks (rounded). </summary>
    /// <param name="seconds"> Seconds. </param>
    public static long Ticks(double seconds) => (long)Math.Round(seconds * Clock, MidpointRounding.AwayFromZero);

    private static void CopySet(Stream source, PgsDisplaySet set, long pts, Stream output)
    {
        // A pooled buffer (sets are bounded by MaxSetBytes): no allocation per copied set.
        var bytes = System.Buffers.ArrayPool<byte>.Shared.Rent(set.Length);
        try
        {
            var span = bytes.AsSpan(0, set.Length);
            source.Seek(set.Offset, SeekOrigin.Begin);
            if (ReadUpTo(source, span) < span.Length) throw new PgsFormatException("The subtitle track changed while it was read.");
            for (var at = 0; at + HeaderSize <= span.Length;)
            {
                if (span[at] != (byte)'P' || span[at + 1] != (byte)'G') throw new PgsFormatException("The subtitle track changed while it was read.");
                var size = BinaryPrimitives.ReadUInt16BigEndian(span[(at + 11)..]);
                BinaryPrimitives.WriteUInt32BigEndian(span[(at + 2)..], (uint)Math.Clamp(pts, 0, uint.MaxValue));
                BinaryPrimitives.WriteUInt32BigEndian(span[(at + 6)..], 0);   // DTS: unused by decoders (as pgs.mjs wrote it)
                at += HeaderSize + size;
            }
            output.Write(span);
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(bytes);
        }
    }

    /// <summary> The bytes of one display set (checked to start with a segment header). </summary>
    private static byte[] ReadSet(Stream source, PgsDisplaySet set)
    {
        var bytes = new byte[set.Length];
        source.Seek(set.Offset, SeekOrigin.Begin);
        if (ReadUpTo(source, bytes) < bytes.Length || bytes.Length < HeaderSize || bytes[0] != (byte)'P' || bytes[1] != (byte)'G')
            throw new PgsFormatException("The subtitle track changed while it was read.");
        return bytes;
    }

    /// <summary> One segment: header (PTS <paramref name="pts"/>, DTS 0, <paramref name="type"/>) and <paramref name="payload"/>. </summary>
    private static byte[] SegmentBytes(long pts, byte type, ReadOnlySpan<byte> payload)
    {
        var bytes = new byte[HeaderSize + payload.Length];
        WriteHeader(bytes, pts, type, payload.Length);
        payload.CopyTo(bytes.AsSpan(HeaderSize));
        return bytes;
    }

    private static void WriteHeader(Span<byte> target, long pts, byte type, int size)
    {
        target[0] = (byte)'P';
        target[1] = (byte)'G';
        BinaryPrimitives.WriteUInt32BigEndian(target[2..], (uint)Math.Clamp(pts, 0, uint.MaxValue));
        BinaryPrimitives.WriteUInt32BigEndian(target[6..], 0);
        target[10] = type;
        BinaryPrimitives.WriteUInt16BigEndian(target[11..], (ushort)size);
    }

    private static int ReadUpTo(Stream stream, Span<byte> buffer)
    {
        var total = 0;
        while (total < buffer.Length)
        {
            var n = stream.Read(buffer[total..]);
            if (n == 0) break;
            total += n;
        }
        return total;
    }
}
