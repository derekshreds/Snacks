namespace Snacks.MediaServer.Playback.Fmp4;

/// <summary> What the first coded picture of an H.264/HEVC sample is (the segment-0 anchor decides by it). </summary>
public enum FirstPictureKind
{
    /// <summary> Not an H.264/HEVC track, or no picture found in the bytes read. </summary>
    Unknown,

    /// <summary> An IDR picture (H.264 <c>nal_unit_type</c> 5; HEVC <c>IDR_W_RADL</c> 19 / <c>IDR_N_LP</c> 20): decoding restarts here. </summary>
    Idr,

    /// <summary>
    ///     Any other picture: an HEVC CRA/BLA (open GOP, with RASL leading pictures), an H.264 recovery-point I picture, or
    ///     a non-random-access picture.
    /// </summary>
    Other,
}

/// <summary>
///     Reads the NAL unit headers of a length-prefixed H.264 (<c>avc1</c>/<c>avc3</c>) or HEVC (<c>hvc1</c>/<c>hev1</c>)
///     sample (ISO/IEC 14496-15) up to its first coded slice. Pure; bounded by the bytes it is given.
/// </summary>
public static class NalUnits
{
    /// <summary>
    ///     The kind of the first coded picture in <paramref name="sample"/> (a prefix of one sample is enough: parameter
    ///     sets, AUD and SEI come first). <see cref="FirstPictureKind.Unknown"/> for other codecs, a missing or short
    ///     decoder configuration, or when no slice starts within the bytes given.
    /// </summary>
    /// <param name="sample"> The sample's first bytes. </param>
    /// <param name="track"> The track (sample entry type and <c>avcC</c>/<c>hvcC</c>). </param>
    public static FirstPictureKind FirstPicture(ReadOnlySpan<byte> sample, Fmp4Track track)
    {
        ArgumentNullException.ThrowIfNull(track);
        var config = track.Config;
        bool hevc;
        int lengthSize;
        if (track.FourCc is "avc1" or "avc3" && track.ConfigType == "avcC" && config.Length >= 5)
        {
            hevc       = false;
            lengthSize = (config[4] & 3) + 1;                      // avcC lengthSizeMinusOne
        }
        else if (track.FourCc is "hvc1" or "hev1" && track.ConfigType == "hvcC" && config.Length >= 22)
        {
            hevc       = true;
            lengthSize = (config[21] & 3) + 1;                     // hvcC lengthSizeMinusOne
        }
        else
        {
            return FirstPictureKind.Unknown;
        }
        if (lengthSize == 3) return FirstPictureKind.Unknown;       // not a valid NAL length size

        var position = 0;
        while (position + lengthSize < sample.Length)
        {
            long length = 0;
            for (var i = 0; i < lengthSize; i++) length = (length << 8) | sample[position + i];
            var header = position + lengthSize;
            if (length <= 0) return FirstPictureKind.Unknown;
            if (hevc)
            {
                var type = (sample[header] >> 1) & 0x3F;
                if (type <= 31) return type is 19 or 20 ? FirstPictureKind.Idr : FirstPictureKind.Other;   // VCL: 0–31
            }
            else
            {
                var type = sample[header] & 0x1F;
                if (type is >= 1 and <= 5) return type == 5 ? FirstPictureKind.Idr : FirstPictureKind.Other; // coded slices
            }
            var next = (long)header + length;
            if (next > int.MaxValue) return FirstPictureKind.Unknown;
            position = (int)next;
        }
        return FirstPictureKind.Unknown;
    }
}
