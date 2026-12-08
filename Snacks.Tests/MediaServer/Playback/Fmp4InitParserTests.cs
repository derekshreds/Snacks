using System.Text;
using FluentAssertions;
using Snacks.MediaServer.Playback.Fmp4;
using Xunit;

namespace Snacks.Tests.MediaServer.Playback;

/// <summary>
///     <see cref="Fmp4InitParser"/> on init segments built box by box: the codec string a master playlist declares for a
///     track, Dolby Vision included.
/// </summary>
public sealed class Fmp4InitParserTests
{
    private static byte[] Box(string type, params byte[][] parts)
    {
        var body = parts.SelectMany(p => p).ToArray();
        var size = 8 + body.Length;
        return [(byte)(size >> 24), (byte)(size >> 16), (byte)(size >> 8), (byte)size, .. Encoding.Latin1.GetBytes(type), .. body];
    }

    private static byte[] U32(uint value) => [(byte)(value >> 24), (byte)(value >> 16), (byte)(value >> 8), (byte)value];

    private static byte[] Zeros(int count) => new byte[count];

    /// <summary> HEVC Main 10, level 5.1 (<c>hvc1.2.4.L153.B0</c> without Dolby Vision). </summary>
    private static readonly byte[] HvcC = [0x01, 0x02, 0x20, 0x00, 0x00, 0x00, 0xB0, 0x00, 0x00, 0x00, 0x00, 0x00, 0x99, 0xF0, 0x00, 0xFC, 0xFD, 0xFA, 0xFA, 0x00, 0x00, 0x0F, 0x00];

    /// <summary> A DOVIDecoderConfigurationRecord: version 1.0, then profile (7 bits), level (6 bits), rpu/el/bl flags. </summary>
    private static byte[] DoviRecord(int profile, int level)
        => [0x01, 0x00, (byte)((profile << 1) | (level >> 5)), (byte)(((level & 0x1F) << 3) | 0b101), profile == 5 ? (byte)0x00 : (byte)0x10, .. Zeros(19)];

    /// <summary> ftyp + moov with one 3840×2160 video track whose sample entry holds <paramref name="children"/>. </summary>
    private static byte[] VideoInit(string fourCc, params byte[][] children)
    {
        var visualHeader = Zeros(78);
        visualHeader[7]  = 1;                          // data reference index
        visualHeader[24] = 0x0F; visualHeader[25] = 0x00; // width 3840
        visualHeader[26] = 0x08; visualHeader[27] = 0x70; // height 2160
        var entry = Box(fourCc, [visualHeader, .. children]);
        var stsd  = Box("stsd", Zeros(4), U32(1), entry);
        var stbl  = Box("stbl", stsd);
        var minf  = Box("minf", stbl);
        var hdlr  = Box("hdlr", Zeros(4), Zeros(4), Encoding.Latin1.GetBytes("vide"), Zeros(13));
        var mdhd  = Box("mdhd", Zeros(12), U32(90000), Zeros(8));
        var mdia  = Box("mdia", mdhd, hdlr, minf);
        var tkhd  = Box("tkhd", Zeros(12), U32(1), Zeros(68));
        var trak  = Box("trak", tkhd, mdia);
        var mvhd  = Box("mvhd", Zeros(12), U32(1000), Zeros(84));
        var moov  = Box("moov", mvhd, trak);
        var ftyp  = Box("ftyp", Encoding.Latin1.GetBytes("iso6"), Zeros(4));
        return [.. ftyp, .. moov];
    }

    [Fact]
    public void Hevc_without_dolby_vision_is_declared_from_its_hvcc()
    {
        var track = Fmp4InitParser.Parse(VideoInit("hvc1", Box("hvcC", HvcC))).Track;
        track.DolbyVision.Should().BeNull();
        track.Codec.Should().Be("hvc1.2.4.L153.B0");
        track.Width.Should().Be(3840);
    }

    [Theory]
    [InlineData("dvcC", 5, 6, "hvc1", "dvh1.05.06")]
    [InlineData("dvcC", 8, 6, "hvc1", "dvh1.08.06")]
    [InlineData("dvcC", 8, 9, "hev1", "dvhe.08.09")]
    [InlineData("dvvC", 7, 13, "hvc1", "dvh1.07.13")]
    public void A_dolby_vision_record_declares_the_track_as_dolby_vision(string recordType, int profile, int level, string fourCc, string codec)
    {
        var track = Fmp4InitParser.Parse(VideoInit(fourCc, Box("hvcC", HvcC), Box(recordType, DoviRecord(profile, level)))).Track;
        track.DolbyVision.Should().Be((profile, level));
        track.Codec.Should().Be(codec, "a player picks its Dolby Vision decoder only for a Dolby Vision codec string");
        track.SampleEntryChildren.Should().Equal("hvcC", recordType);
    }
}
