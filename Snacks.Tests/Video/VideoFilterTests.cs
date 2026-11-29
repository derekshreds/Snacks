using FluentAssertions;
using Snacks.Services;
using Snacks.Tests.Fixtures;
using Xunit;

namespace Snacks.Tests.Video;

/// <summary>
///     Tests for <see cref="VideoFilterBuilder.Emit"/> and the static HDR detector. Both are pure
///     functions over a small input space, so the suite is mostly driven by data rows.
/// </summary>
public sealed class VideoFilterTests
{
    /// <summary>
    ///     Rows: (cropExpr, tonemap, scaleExpr, useVaapi, canHwDecode, vaapiFormat, expected substring assertions).
    ///     <c>expectedFragments</c> are checked with <c>Contain</c> so the test is robust against
    ///     argument-order or whitespace shuffles inside the filter chain.
    /// </summary>
    public static IEnumerable<object?[]> EmitRows() => new[]
    {
        // No filters, no VAAPI → empty string.
        new object?[]
        {
            null, false, null, false, false, "nv12",
            new string[0], true /* expectEmpty */
        },

        // No filters, VAAPI without HW decode → just the upload terminator.
        new object?[]
        {
            null, false, null, true, false, "nv12",
            new[] { "-vf format=nv12|vaapi,hwupload" }, false
        },

        // No filters, VAAPI WITH HW decode → no -vf at all (frames already on GPU).
        new object?[]
        {
            null, false, null, true, true, "nv12",
            new string[0], true
        },

        // Crop only, software encode.
        new object?[]
        {
            "crop=1920:800:0:140", false, null, false, false, "nv12",
            new[] { "-vf crop=1920:800:0:140" }, false
        },

        // Crop + scale, software encode.
        new object?[]
        {
            "crop=1920:800:0:140", false, "scale=w=-2:h=720", false, false, "nv12",
            new[] { "crop=1920:800:0:140", "scale=w=-2:h=720" }, false
        },

        // Tonemap, software encode.
        new object?[]
        {
            null, true, null, false, false, "nv12",
            new[] { VideoFilterBuilder.TonemapSwChain }, false
        },

        // Crop + tonemap + scale + VAAPI hwupload terminator.
        new object?[]
        {
            "crop=1920:800:0:140", true, "scale=w=-2:h=720", true, false, "p010",
            new[] { "crop=1920:800:0:140", "scale=w=-2:h=720", "format=p010|vaapi,hwupload" }, false
        },
    };

    [Theory]
    [MemberData(nameof(EmitRows))]
    public void Emit_renders_expected_chain(
        string?  cropExpr,
        bool     tonemap,
        string?  scaleExpr,
        bool     useVaapi,
        bool     canHwDecode,
        string   vaapiFormat,
        string[] expectedFragments,
        bool     expectEmpty)
    {
        var result = VideoFilterBuilder.Emit(cropExpr, tonemap, scaleExpr, useVaapi, canHwDecode, vaapiFormat);

        if (expectEmpty)
        {
            result.Should().BeEmpty();
        }
        else
        {
            result.Should().StartWith("-vf ");
            foreach (var fragment in expectedFragments)
                result.Should().Contain(fragment);
        }
    }


    [Fact]
    public void Emit_places_fps_after_crop_and_before_scale()
    {
        var result = VideoFilterBuilder.Emit(
            cropExpr: "crop=1920:800:0:140",
            tonemap:  false,
            scaleExpr: "scale=min(iw\\,640):min(ih\\,480):force_original_aspect_ratio=decrease",
            useVaapi:  false,
            canHwDecode: false,
            vaapiFormat: "nv12",
            fpsExpr:   "fps=30");

        result.Should().Contain("fps=30");
        // Order: crop → fps → scale.
        result.IndexOf("crop=", StringComparison.Ordinal)
            .Should().BeLessThan(result.IndexOf("fps=30", StringComparison.Ordinal));
        result.IndexOf("fps=30", StringComparison.Ordinal)
            .Should().BeLessThan(result.IndexOf("scale=", StringComparison.Ordinal));
    }

    [Fact]
    public void Emit_with_only_fps_cap_emits_vf_chain()
    {
        var result = VideoFilterBuilder.Emit(
            cropExpr: null, tonemap: false, scaleExpr: null,
            useVaapi: false, canHwDecode: false, vaapiFormat: "nv12",
            fpsExpr: "fps=30");

        result.Should().Be("-vf fps=30 ");
    }

    [Fact]
    public void Additional_filters_are_ordered_after_typed_transforms_before_hardware_upload()
    {
        var result = VideoFilterBuilder.Emit(
            cropExpr: "crop=1920:800:0:140", tonemap: false, scaleExpr: "scale=w=-2:h=1080",
            useVaapi: true, canHwDecode: false, vaapiFormat: "p010", fpsExpr: "fps=30",
            additionalFilters: ["hqdn3d=1.5:1.5:6:6", "unsharp=5:5:0.5"]);

        result.Should().Be("-vf crop=1920:800:0:140,fps=30,scale=w=-2:h=1080,hqdn3d=1.5:1.5:6:6,unsharp=5:5:0.5,format=p010|vaapi,hwupload ");
    }

    [Fact]
    public void Additional_filters_precede_tonemap_final_format_conversion()
    {
        var result = VideoFilterBuilder.Emit(
            cropExpr: null, tonemap: true, scaleExpr: null,
            useVaapi: false, canHwDecode: false, vaapiFormat: "nv12",
            additionalFilters: ["hqdn3d=1.5:1.5:6:6"]);

        result.IndexOf("hqdn3d", StringComparison.Ordinal)
            .Should().BeLessThan(result.LastIndexOf("format=yuv420p", StringComparison.Ordinal));
    }


    /// <summary>Rows: (color_transfer string, expected IsHdr).</summary>
    public static IEnumerable<object?[]> HdrTransferRows() => new[]
    {
        new object?[] { "smpte2084",    true  },   // PQ — HDR10/HDR10+/Dolby Vision
        new object?[] { "arib-std-b67", true  },  // HLG
        new object?[] { "bt709",        false },
        new object?[] { null,           false },
        new object?[] { "",             false },
        new object?[] { "SMPTE2084",    true  },   // case-insensitive
    };

    [Theory]
    [MemberData(nameof(HdrTransferRows))]
    public void IsHdr_detects_pq_and_hlg(string? colorTransfer, bool expected)
    {
        var probe = new ProbeBuilder()
            .Video(colorTransfer: colorTransfer)
            .Build();

        FfprobeService.IsHdr(probe).Should().Be(expected);
    }


    [Fact]
    public void IsHdr_returns_false_when_no_video_stream()
    {
        var probe = new ProbeBuilder()
            .Audio(codec: "aac", channels: 2, lang: "eng")
            .Build();

        FfprobeService.IsHdr(probe).Should().BeFalse();
    }

    /******************************************************************
     *  Rockchip MPP shapes (RockchipVideoGraph)
     ******************************************************************/

    private static Snacks.Models.HardwareDevice Rockchip(bool openCl = false) => new()
    {
        DeviceId = "rockchip:0", Vendor = "rockchip", Api = "rkmpp", RkmppDecode = true, RgaScale = true, OpenClToneMap = openCl,
    };

    private static Snacks.Models.Stream Video(string codec = "hevc", string pixFmt = "yuv420p", int width = 3840, int height = 2160) => new()
    {
        CodecType = "video", CodecName = codec, PixFmt = pixFmt, Width = width, Height = height,
    };

    private const string Downscale1080 = "scale=w=-2:h=1080:flags=lanczos";

    /// <summary> An 8-bit SDR source with no filter decodes through MPP straight into the encoder. </summary>
    [Fact]
    public void Rockchip_plain_8bit_source_is_zero_copy()
    {
        var plan = RockchipVideoGraph.Build(Video(), Rockchip(), false, null, null, null, false, false, false, "");
        plan.Shape.Should().Be("A");
        plan.InitFlags.Should().Be("-y -hwaccel rkmpp -hwaccel_output_format drm_prime");
        plan.Filter.Should().BeNull();
        plan.UsesHardwarePath.Should().BeTrue();
    }

    /// <summary> A downscale runs on RGA with a literal even size; a 10-bit SDR source is made 8-bit on RGA too. </summary>
    [Fact]
    public void Rockchip_scale_and_bit_depth_run_on_rga()
    {
        RockchipVideoGraph.Build(Video(), Rockchip(), false, null, Downscale1080, null, false, false, false, "-vf scale=w=-2:h=1080:flags=lanczos")
            .Should().Be(new RockchipVideoGraph.Plan("B", "-y -hwaccel rkmpp -hwaccel_output_format drm_prime", "scale_rkrga=w=1920:h=1080:format=nv12"));
        RockchipVideoGraph.Build(Video(pixFmt: "yuv420p10le"), Rockchip(), false, null, null, null, false, false, true, "")
            .Filter.Should().Be("scale_rkrga=format=nv12");
        RockchipVideoGraph.OutputSize(Downscale1080, 1440, 1080).Should().Be((1440, 1080));
        RockchipVideoGraph.OutputSize("scale=w=-2:h=720:flags=lanczos", 1998, 1080).Should().Be((1332, 720));
        RockchipVideoGraph.OutputSize("pad=1920:1080", 3840, 2160).Should().BeNull();
    }

    /// <summary> HDR → SDR: OpenCL tone mapping after RGA when its probe passed, else the CPU chain on the downloaded, already-scaled frame. </summary>
    [Fact]
    public void Rockchip_hdr_tone_maps_after_rga()
    {
        var hdr = Video(pixFmt: "yuv420p10le");
        var cpu = RockchipVideoGraph.Build(hdr, Rockchip(), false, null, Downscale1080, null, true, false, true, "");
        cpu.Shape.Should().Be("C");
        cpu.Filter.Should().Be($"scale_rkrga=w=1920:h=1080:format=p010,hwdownload,format=p010le,{VideoFilterBuilder.TonemapSwChain}");

        var openCl = RockchipVideoGraph.Build(hdr, Rockchip(openCl: true), false, null, null, null, true, false, true, "");
        openCl.InitFlags.Should().Be("-y -init_hw_device opencl=ocl -filter_hw_device ocl -hwaccel rkmpp -hwaccel_output_format drm_prime");
        openCl.Filter.Should().StartWith("scale_rkrga=format=p010,hwdownload,format=p010le,hwupload,tonemap_opencl=tonemap=hable");
    }

    /// <summary>
    ///     Anything MPP or RGA can't do — a crop, VC-1, 4:2:2, a rotated source, a scale beyond RGA's ratio, or the
    ///     software-decode retry — decodes in software through the usual chain, ending 8-bit 4:2:0.
    /// </summary>
    [Fact]
    public void Rockchip_falls_back_to_software_decode_with_an_8bit_ending()
    {
        const string chain = "-vf crop=1920:800:0:140,scale=w=-2:h=1080:flags=lanczos";
        RockchipVideoGraph.Build(Video(), Rockchip(), false, "crop=1920:800:0:140", Downscale1080, null, false, false, false, chain)
            .Should().Be(new RockchipVideoGraph.Plan("D", "-y", "crop=1920:800:0:140,scale=w=-2:h=1080:flags=lanczos,format=nv12"));
        RockchipVideoGraph.Build(Video(codec: "vc1"), Rockchip(), false, null, null, null, false, false, false, "").Filter.Should().Be("format=nv12");
        RockchipVideoGraph.Build(Video(pixFmt: "yuv422p10le"), Rockchip(), false, null, null, null, false, false, true, "").Shape.Should().Be("D");
        RockchipVideoGraph.Build(Video(), Rockchip(), forceSoftwareDecode: true, null, null, null, false, false, false, "").Shape.Should().Be("D");
        RockchipVideoGraph.Build(Video(width: 7680, height: 4320), Rockchip(), false, null, "scale=w=-2:h=480:flags=lanczos", null, false, false, false, "-vf scale=w=-2:h=480:flags=lanczos")
            .Shape.Should().Be("D", "a 9× downscale is beyond one RGA pass");

        var rotated = Video();
        rotated.SideDataList = [new Snacks.Models.StreamSideData { Rotation = -90 }];
        RockchipVideoGraph.CanDecode(rotated).Should().BeFalse();
        RockchipVideoGraph.CanDecode(Video(codec: "h264", pixFmt: "yuv420p10le")).Should().BeFalse("High 10 has no hardware decoder");
    }
}
