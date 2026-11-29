using System.Globalization;
using System.Text.RegularExpressions;
using Snacks.Models;

namespace Snacks.Services;

/// <summary>
///     How a batch encode on a Rockchip MPP card (experimental) decodes, filters and encodes. MPP encodes 8-bit only, so
///     every shape ends in an 8-bit frame:
///     <list type="bullet">
///         <item><b>A</b> — MPP decode to <c>drm_prime</c> straight into the MPP encoder (8-bit SDR, no filter).</item>
///         <item><b>B</b> — MPP decode, RGA scaling and/or 10→8-bit conversion (<c>scale_rkrga</c>), MPP encode.</item>
///         <item><b>C</b> — HDR → SDR: MPP decode, RGA to p010, then OpenCL tone mapping when the host's libmali passed its
///               probe, else the CPU's zscale tone mapping on the downloaded (already scaled) frame.</item>
///         <item><b>D</b> — anything else (crop, frame-rate cap, fixed frame, extra filters, a codec or profile MPP doesn't
///               decode, a rotated source, a scale beyond RGA's ratio, or the software-decode retry): software decode,
///               the usual filter chain, <c>format=nv12</c>, MPP encode.</item>
///     </list>
///     A failed attempt that used MPP decode or RGA is retried as shape D (the transcoder's failure ladder).
/// </summary>
internal static partial class RockchipVideoGraph
{
    /// <summary> Decode through MPP into <c>drm_prime</c> frames the encoder and RGA take without a copy. </summary>
    internal const string HardwareDecodeFlags = "-hwaccel rkmpp -hwaccel_output_format drm_prime";

    /// <summary> Largest scale ratio one RGA pass handles (RGA3; RGA2 manages 16). </summary>
    internal const int MaxRgaRatio = 8;

    /// <summary> The chosen shape: its letter, global flags (with <c>-y</c>), the <c>-vf</c> graph (null: none). </summary>
    /// <param name="Shape"> A, B, C or D. </param>
    /// <param name="InitFlags"> Global and input options. </param>
    /// <param name="Filter"> The video filter graph, or null. </param>
    internal sealed record Plan(string Shape, string InitFlags, string? Filter)
    {
        /// <summary> Whether the attempt runs MPP decode or RGA — a failure then retries as shape D. </summary>
        public bool UsesHardwarePath => Shape != "D";
    }

    /// <summary> Source codecs MPP decodes (no VC-1). </summary>
    private static readonly HashSet<string> DecodableCodecs = new(StringComparer.OrdinalIgnoreCase)
    {
        "h264", "hevc", "vp9", "av1", "mpeg1video", "mpeg2video", "mpeg4", "vp8", "h263",
    };

    /// <summary>
    ///     Whether MPP can decode <paramref name="video"/>: a codec it has a decoder for, a profile hardware decoders
    ///     handle (<see cref="TranscodingService.IsHwDecodableVideoProfile"/>), 4:2:0, and no known rotation (ffmpeg would
    ///     add a software transpose on <c>drm_prime</c> frames).
    /// </summary>
    /// <param name="video"> The source video stream. </param>
    internal static bool CanDecode(Models.Stream? video)
    {
        if (video?.CodecName is not { } codec || !DecodableCodecs.Contains(codec)) return false;
        if (!TranscodingService.IsHwDecodableVideoProfile(video)) return false;
        var pixFmt = video.PixFmt ?? "";
        if (pixFmt.Contains("422", StringComparison.Ordinal) || pixFmt.Contains("444", StringComparison.Ordinal)) return false;
        if (video.SideDataList?.Any(side => side.Rotation is double degrees && Math.Abs(degrees % 360) > 0.5) == true) return false;
        return true;
    }

    [GeneratedRegex(@"^scale=w=-2:h=(?<h>\d+)(:flags=\w+)?$", RegexOptions.CultureInvariant)]
    private static partial Regex HeightScale();

    /// <summary>
    ///     The literal even output size of today's <c>scale=w=-2:h=H</c> for a source, as <c>scale_rkrga</c> takes it; null
    ///     for any other scale expression or an unknown source size.
    /// </summary>
    /// <param name="scaleExpr"> The transcoder's scale expression. </param>
    /// <param name="width"> Source width. </param>
    /// <param name="height"> Source height. </param>
    internal static (int Width, int Height)? OutputSize(string? scaleExpr, int width, int height)
    {
        if (scaleExpr == null || width <= 0 || height <= 0) return null;
        var match = HeightScale().Match(scaleExpr);
        if (!match.Success || !int.TryParse(match.Groups["h"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var outHeight) || outHeight <= 0)
            return null;
        // scale's -2: the width that keeps the aspect, rounded to the nearest multiple of 2.
        var outWidth = (int)Math.Round(outHeight * (double)width / height / 2, MidpointRounding.AwayFromZero) * 2;
        return outWidth > 0 ? (outWidth, outHeight) : null;
    }

    /// <summary> Whether one RGA pass can scale between the two sizes. </summary>
    internal static bool WithinRgaRatio(int fromWidth, int fromHeight, int toWidth, int toHeight) =>
        fromWidth > 0 && fromHeight > 0 && toWidth > 0 && toHeight > 0
        && Math.Max(fromWidth, toWidth) <= MaxRgaRatio * Math.Min(fromWidth, toWidth)
        && Math.Max(fromHeight, toHeight) <= MaxRgaRatio * Math.Min(fromHeight, toHeight);

    /// <summary> The OpenCL tone mapper's chain on an RGA p010 frame (the media server's mapper settings). </summary>
    internal const string OpenClToneMap =
        "hwdownload,format=p010le,hwupload,tonemap_opencl=tonemap=hable:desat=0:t=bt709:m=bt709:p=bt709:r=tv:format=nv12,hwdownload,format=nv12";

    /// <summary> Picks the shape for one attempt. </summary>
    /// <param name="video"> The source video stream. </param>
    /// <param name="card"> The Rockchip card (its decode, RGA and OpenCL probe results). </param>
    /// <param name="forceSoftwareDecode"> The failure ladder's software-decode retry. </param>
    /// <param name="cropExpr"> Crop filter, or null. </param>
    /// <param name="scaleExpr"> Scale or fixed-frame filter, or null. </param>
    /// <param name="fpsExpr"> Frame-rate cap filter, or null. </param>
    /// <param name="tonemap"> HDR → SDR is on for this (HDR) source. </param>
    /// <param name="additionalFilters"> An advanced profile adds filters. </param>
    /// <param name="is10Bit"> The source is above 8-bit. </param>
    /// <param name="softwareChain"> The usual filter chain for software frames (<c>-vf …</c> or empty). </param>
    internal static Plan Build(Models.Stream? video, HardwareDevice? card, bool forceSoftwareDecode,
                               string? cropExpr, string? scaleExpr, string? fpsExpr, bool tonemap, bool additionalFilters,
                               bool is10Bit, string? softwareChain)
    {
        var hardware = !forceSoftwareDecode && card is { RkmppDecode: true } && CanDecode(video);
        var onlyScaleOrTonemap = cropExpr == null && fpsExpr == null && !additionalFilters;
        var width = video?.Width ?? 0;
        var height = video?.Height ?? 0;
        (int Width, int Height)? size = null;
        var scaleFits = scaleExpr == null;
        if (scaleExpr != null && card is { RgaScale: true } && OutputSize(scaleExpr, width, height) is { } target
            && WithinRgaRatio(width, height, target.Width, target.Height))
        {
            size = target;
            scaleFits = true;
        }
        var rgaSize = size is { } s ? $"w={s.Width.ToString(CultureInfo.InvariantCulture)}:h={s.Height.ToString(CultureInfo.InvariantCulture)}:" : "";

        if (hardware && onlyScaleOrTonemap && scaleFits)
        {
            if (tonemap && card!.OpenClToneMap)
                return new Plan("C", $"-y -init_hw_device opencl=ocl -filter_hw_device ocl {HardwareDecodeFlags}",
                                $"scale_rkrga={rgaSize}format=p010,{OpenClToneMap}");
            if (tonemap && card!.RgaScale)
                return new Plan("C", $"-y {HardwareDecodeFlags}",
                                $"scale_rkrga={rgaSize}format=p010,hwdownload,format=p010le,{VideoFilterBuilder.TonemapSwChain}");
            if (!tonemap && size != null)
                return new Plan("B", $"-y {HardwareDecodeFlags}", $"scale_rkrga={rgaSize}format=nv12");
            if (!tonemap && is10Bit && card!.RgaScale)
                return new Plan("B", $"-y {HardwareDecodeFlags}", "scale_rkrga=format=nv12");
            if (!tonemap && !is10Bit && scaleExpr == null)
                return new Plan("A", $"-y {HardwareDecodeFlags}", null);
        }

        // D: software frames through the usual chain, made 8-bit 4:2:0 for the encoder.
        var chain = (softwareChain ?? "").Trim();
        if (chain.StartsWith("-vf ", StringComparison.Ordinal)) chain = chain[4..].Trim();
        return new Plan("D", "-y", chain.Length == 0 ? "format=nv12" : chain + ",format=nv12");
    }
}
