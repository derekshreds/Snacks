using System.Globalization;
using System.Text;

namespace Snacks.MediaServer.Playback.Fmp4;

/// <summary> Defaults a <c>trex</c> box gives every fragment of one track. </summary>
/// <param name="Duration"> Default sample duration. </param>
/// <param name="Size"> Default sample size. </param>
/// <param name="Flags"> Default sample flags. </param>
public readonly record struct Fmp4TrackDefaults(uint Duration, uint Size, uint Flags);

/// <summary> One track of an init segment (<c>ftyp</c> + <c>moov</c>). </summary>
public sealed record Fmp4Track
{
    /// <summary> <c>tkhd</c> track id. </summary>
    public uint TrackId { get; init; }

    /// <summary> <c>mdhd</c> timescale. </summary>
    public int Timescale { get; init; }

    /// <summary> <c>hdlr</c> handler: <c>vide</c> or <c>soun</c>. </summary>
    public string Handler { get; init; } = "";

    /// <summary> Sample entry type (<c>avc1</c>, <c>hvc1</c>, <c>mp4a</c> …). </summary>
    public string FourCc { get; init; } = "";

    /// <summary> RFC 6381 codec string for HLS <c>CODECS</c> (e.g. <c>avc1.640028</c>, <c>hvc1.2.4.L150.90</c>, <c>mp4a.40.2</c>). </summary>
    public string Codec { get; init; } = "";

    /// <summary> Decoder configuration box type (<c>avcC</c>, <c>hvcC</c>, <c>esds</c>), if any. </summary>
    public string? ConfigType { get; init; }

    /// <summary> Decoder configuration box body. </summary>
    public byte[] Config { get; init; } = [];

    /// <summary> Visual width (video). </summary>
    public int Width { get; init; }

    /// <summary> Visual height (video). </summary>
    public int Height { get; init; }

    /// <summary> Channel count (audio). </summary>
    public int Channels { get; init; }

    /// <summary> Sample rate (audio). </summary>
    public int SampleRate { get; init; }

    /// <summary> Whether the track has an edit list. </summary>
    public bool HasEditList { get; init; }

    /// <summary> <c>colr</c> nclx values (primaries, transfer, matrix), when present. </summary>
    public (int Primaries, int Transfer, int Matrix)? Color { get; init; }

    /// <summary> Child box types of the sample entry, in order (diagnostics: <c>colr</c>, <c>mdcv</c>, <c>clli</c> …). </summary>
    public IReadOnlyList<string> SampleEntryChildren { get; init; } = [];

    /// <summary> Dolby Vision profile and level from a <c>dvcC</c>/<c>dvvC</c>/<c>dvwC</c> record, when the sample entry has one. </summary>
    public (int Profile, int Level)? DolbyVision { get; init; }

    /// <summary> <c>trex</c> defaults for fragments. </summary>
    public Fmp4TrackDefaults Defaults { get; init; }
}

/// <summary> A parsed init segment. </summary>
/// <param name="MajorBrand"> <c>ftyp</c> major brand. </param>
/// <param name="MovieTimescale"> <c>mvhd</c> timescale. </param>
/// <param name="Tracks"> Tracks in file order. </param>
public sealed record Fmp4InitInfo(string? MajorBrand, int MovieTimescale, IReadOnlyList<Fmp4Track> Tracks)
{
    /// <summary> The only track (playback runs always produce single-track fMP4). </summary>
    public Fmp4Track Track => Tracks.Count == 1 ? Tracks[0] : throw new InvalidDataException($"Expected one track, found {Tracks.Count}.");

    /// <summary>
    ///     Whether segments produced against <paramref name="other"/> decode with this init: same sample entry type,
    ///     timescale and decoder configuration bytes.
    /// </summary>
    /// <param name="other"> The other init. </param>
    public bool IsCompatibleWith(Fmp4InitInfo other)
    {
        ArgumentNullException.ThrowIfNull(other);
        if (Tracks.Count != 1 || other.Tracks.Count != 1) return false;
        var a = Tracks[0];
        var b = other.Tracks[0];
        return a.FourCc == b.FourCc && a.Timescale == b.Timescale && a.Config.AsSpan().SequenceEqual(b.Config);
    }
}

/// <summary> Parses init segments and derives a track's codec string. </summary>
public static class Fmp4InitParser
{
    /// <summary> Parses <c>ftyp</c> + <c>moov</c>. </summary>
    /// <param name="init"> The init segment bytes. </param>
    /// <exception cref="InvalidDataException"> When there is no <c>moov</c> or a required box is missing. </exception>
    public static Fmp4InitInfo Parse(byte[] init)
    {
        ArgumentNullException.ThrowIfNull(init);
        var top  = Fmp4Boxes.Read(init);
        var ftyp = top.FirstOrDefault(b => b.Type == "ftyp");
        var moov = top.FirstOrDefault(b => b.Type == "moov");
        if (moov.Type != "moov") throw new InvalidDataException("The init segment has no moov box.");
        string? brand = ftyp.Type == "ftyp" ? Encoding.Latin1.GetString(init, ftyp.Body, 4) : null;

        var mvhd = Require(Fmp4Boxes.Child(init, moov, "mvhd"), "mvhd");
        var movieTimescale = (int)Fmp4Boxes.U32(init, mvhd.Body + (init[mvhd.Body] == 1 ? 20 : 12));
        var mvex = Fmp4Boxes.Child(init, moov, "mvex");

        var tracks = new List<Fmp4Track>();
        foreach (var trak in Fmp4Boxes.Children(init, moov, "trak"))
        {
            var tkhd    = Require(Fmp4Boxes.Child(init, trak, "tkhd"), "tkhd");
            var trackId = Fmp4Boxes.U32(init, tkhd.Body + (init[tkhd.Body] == 1 ? 20 : 12));
            var mdia    = Require(Fmp4Boxes.Child(init, trak, "mdia"), "mdia");
            var mdhd    = Require(Fmp4Boxes.Child(init, mdia, "mdhd"), "mdhd");
            var timescale = (int)Fmp4Boxes.U32(init, mdhd.Body + (init[mdhd.Body] == 1 ? 20 : 12));
            var hdlr    = Require(Fmp4Boxes.Child(init, mdia, "hdlr"), "hdlr");
            var handler = Encoding.Latin1.GetString(init, hdlr.Body + 8, 4);
            var stsd    = Require(Fmp4Boxes.Find(init, "minf/stbl/stsd", mdia.Body, mdia.End), "stsd");
            var entry   = Fmp4Boxes.Read(init, stsd.Body + 8, stsd.End).FirstOrDefault();
            if (entry.Type == null) throw new InvalidDataException("The init segment's stsd has no sample entry.");

            // Visual sample entry header = 8 (reserved + data reference index) + 70; audio = 8 + 20.
            var childStart = entry.Body + (handler == "vide" ? 78 : handler == "soun" ? 28 : 8);
            int width = 0, height = 0, channels = 0, sampleRate = 0;
            if (handler == "vide")
            {
                width  = Fmp4Boxes.U16(init, entry.Body + 24);
                height = Fmp4Boxes.U16(init, entry.Body + 26);
            }
            if (handler == "soun")
            {
                channels   = Fmp4Boxes.U16(init, entry.Body + 16);
                sampleRate = (int)(Fmp4Boxes.U32(init, entry.Body + 24) >> 16);
            }

            string? configType = null;
            byte[] config = [];
            (int, int, int)? color = null;
            (int, int)? dolbyVision = null;
            var children = new List<string>();
            if (childStart <= entry.End)
            {
                foreach (var child in Fmp4Boxes.Read(init, childStart, entry.End))
                {
                    children.Add(child.Type);
                    if (child.Type is "avcC" or "hvcC" or "esds")
                    {
                        configType = child.Type;
                        config     = init[child.Body..child.End];
                    }
                    // DOVIDecoderConfigurationRecord: version major, minor, then dv_profile (7 bits) and dv_level (6 bits).
                    if (child.Type is "dvcC" or "dvvC" or "dvwC" && child.End - child.Body >= 4)
                        dolbyVision = (init[child.Body + 2] >> 1, ((init[child.Body + 2] & 1) << 5) | (init[child.Body + 3] >> 3));
                    if (child.Type == "colr" && child.End - child.Body >= 10 && Encoding.Latin1.GetString(init, child.Body, 4) == "nclx")
                        color = (Fmp4Boxes.U16(init, child.Body + 4), Fmp4Boxes.U16(init, child.Body + 6), Fmp4Boxes.U16(init, child.Body + 8));
                }
            }

            var defaults = new Fmp4TrackDefaults(0, 0, 0);
            if (mvex is { } mv)
            {
                foreach (var trex in Fmp4Boxes.Children(init, mv, "trex"))
                {
                    if (Fmp4Boxes.U32(init, trex.Body + 4) != trackId) continue;
                    defaults = new Fmp4TrackDefaults(Fmp4Boxes.U32(init, trex.Body + 12), Fmp4Boxes.U32(init, trex.Body + 16), Fmp4Boxes.U32(init, trex.Body + 20));
                }
            }

            var track = new Fmp4Track
            {
                TrackId             = trackId,
                Timescale           = timescale,
                Handler             = handler,
                FourCc              = entry.Type,
                ConfigType          = configType,
                Config              = config,
                Width               = width,
                Height              = height,
                Channels            = channels,
                SampleRate          = sampleRate,
                HasEditList         = Fmp4Boxes.Child(init, trak, "edts") != null,
                Color               = color,
                SampleEntryChildren = children,
                DolbyVision         = dolbyVision,
                Defaults            = defaults,
            };
            tracks.Add(track with { Codec = CodecString(track) });
        }
        return new Fmp4InitInfo(brand, movieTimescale, tracks);
    }

    /// <summary>
    ///     RFC 6381 codec string of a track: <c>avc1.PPCCLL</c> from <c>avcC</c> bytes 1–3; <c>hvc1.[space]profile.compat
    ///     (bit-reversed).tierlevel.constraints</c> from <c>hvcC</c> (ISO/IEC 14496-15 Annex E, trailing zero constraint
    ///     bytes stripped); <c>mp4a.OTI.AOT</c> from <c>esds</c>; else the fourcc. A track with a Dolby Vision record is
    ///     declared as Dolby Vision (<c>dvh1.05.06</c>; <c>dvhe</c> under <c>hev1</c>, <c>dva1</c>/<c>dvav</c> over H.264), so a
    ///     player picks its Dolby Vision decoder rather than the base layer's.
    /// </summary>
    /// <param name="track"> The track. </param>
    public static string CodecString(Fmp4Track track)
    {
        ArgumentNullException.ThrowIfNull(track);
        if (track.DolbyVision is { } dv && DolbyVisionFourCc(track) is { } dvFourCc)
            return string.Create(CultureInfo.InvariantCulture, $"{dvFourCc}.{dv.Profile:D2}.{dv.Level:D2}");
        var b = track.Config;
        switch (track.ConfigType)
        {
            case "avcC" when b.Length >= 4:
                return $"{track.FourCc}.{b[1]:X2}{b[2]:X2}{b[3]:X2}";
            case "hvcC" when b.Length >= 13:
            {
                var space   = new[] { "", "A", "B", "C" }[b[1] >> 6];
                var tier    = ((b[1] >> 5) & 1) == 1 ? "H" : "L";
                var profile = b[1] & 0x1F;
                uint compat = Fmp4Boxes.U32(b, 2), reversed = 0;
                for (var i = 0; i < 32; i++)
                {
                    reversed = (reversed << 1) | (compat & 1);
                    compat >>= 1;
                }
                var constraints = b[6..12].ToList();
                while (constraints.Count > 0 && constraints[^1] == 0) constraints.RemoveAt(constraints.Count - 1);
                var text = string.Create(CultureInfo.InvariantCulture, $"{track.FourCc}.{space}{profile}.{reversed:X}.{tier}{b[12]}");
                if (constraints.Count > 0) text += "." + string.Join('.', constraints.Select(c => c.ToString("X", CultureInfo.InvariantCulture)));
                return text;
            }
            case "esds":
                return EsdsCodec(b) ?? track.FourCc;
            default:
                return track.FourCc;
        }
    }

    /// <summary> The Dolby Vision codec name of a track's base layer sample entry, or null for one Dolby Vision has none for. </summary>
    private static string? DolbyVisionFourCc(Fmp4Track track) => (track.ConfigType, track.FourCc) switch
    {
        ("hvcC", "hev1") => "dvhe",
        ("hvcC", _)      => "dvh1",
        ("avcC", "avc3") => "dvav",
        ("avcC", _)      => "dva1",
        _                => null,
    };

    /// <summary> <c>mp4a.&lt;objectTypeIndication&gt;.&lt;audioObjectType&gt;</c> from an <c>esds</c> body. </summary>
    private static string? EsdsCodec(byte[] b)
    {
        try
        {
            var p = 4;   // full box version/flags
            (int Tag, int Length) Descriptor()
            {
                int tag = b[p++], length = 0, c;
                do { c = b[p++]; length = (length << 7) | (c & 0x7F); } while ((c & 0x80) != 0);
                return (tag, length);
            }
            var d = Descriptor();
            if (d.Tag == 3) { p += 3; d = Descriptor(); }
            if (d.Tag != 4) return null;
            var oti = b[p];
            p += 13;
            var specific = Descriptor();
            var aot = specific.Tag == 5 ? b[p] >> 3 : 2;
            return string.Create(CultureInfo.InvariantCulture, $"mp4a.{oti:x}.{aot}");
        }
        catch (IndexOutOfRangeException)
        {
            return null;
        }
    }

    private static Fmp4Box Require(Fmp4Box? box, string type)
        => box ?? throw new InvalidDataException($"The init segment has no {type} box.");
}
