using System.Reflection;
using System.Text.RegularExpressions;
using FluentAssertions;
using Snacks.Models;
using Snacks.Services;
using Snacks.Services.Hardware;
using Xunit;

namespace Snacks.Tests.Video;

/// <summary>
///     Tests for the encoder probe-attempt builder
///     (<see cref="TranscodingService.BuildEncoderProbeAttempts"/>) behind hardware
///     detection and the pre-encode capability check. The VAAPI attempt matrix is the
///     load-bearing part: AMD (Mesa) only exposes the normal entrypoint and fails
///     <c>-low_power</c>, while LP-only Intel parts (Jasper Lake, Elkhart Lake,
///     ADL-N/Twin Lake N-series) only expose the low-power entrypoint and fail plain
///     CQP. Each side of that matrix has already regressed once — these rows pin both.
///     The card-detection tests run <see cref="HardwareCardScanner"/> against fake
///     <c>/dev</c>, <c>/sys</c> and <c>/proc</c> trees with scripted FFmpeg and vainfo results.
/// </summary>
public sealed class EncoderProbeTests
{
    private const string HwFlags = "-init_hw_device vaapi=hw:/dev/dri/renderD128 -filter_hw_device hw";

    /// <summary>
    ///     VAAPI encoders must be probed twice — plain first (AMD, full-featured
    ///     Intel), then with <c>-low_power 1</c> (LP-only Intel N-series). One passing
    ///     attempt marks the encoder usable. Rows: (encoder, expected fixed CQP).
    /// </summary>
    [Theory]
    [InlineData("hevc_vaapi", 25)]
    [InlineData("h264_vaapi", 25)]
    [InlineData("av1_vaapi", 125)]
    public void Vaapi_probe_tries_plain_then_low_power(string encoder, int expectedCqp)
    {
        var attempts = TranscodingService.BuildEncoderProbeAttempts(HwFlags, encoder);

        attempts.Should().HaveCount(2);

        var (plainArgs, plainVariant) = attempts[0];
        var (lpArgs, lpVariant)       = attempts[1];

        // Plain goes first so healthy AMD / full-featured Intel never pay a second probe.
        plainVariant.Should().BeEmpty();
        plainArgs.Should().NotContain("-low_power");

        // The retry is what keeps LP-only Intel (N100/N305/N355, Jasper/Elkhart Lake)
        // from silently falling back to CPU — the regression behind the N355 report.
        lpVariant.Should().Be("low_power");
        lpArgs.Should().Contain("-low_power 1");

        foreach (var (args, _) in attempts)
        {
            args.Should().Contain(HwFlags);
            args.Should().Contain("-vf format=nv12|vaapi,hwupload");
            args.Should().Contain($"-rc_mode CQP -global_quality:v {expectedCqp}");
            args.Should().Contain($"-c:v {encoder}");
            args.Should().Contain("-frames:v 1");
        }
    }

    /// <summary>
    ///     AMF encoders are probed twice: bare defaults, then an explicitly configured
    ///     session. RDNA4 + recent Adrenalin drivers have failed per-codec AMF init
    ///     under default parameters while an explicit usage/quality/QP session encoded
    ///     fine (RX 9070 XT field report; same defect class as
    ///     LizardByte/Sunshine#5385), so a bare-defaults failure alone must not erase
    ///     the encoder. <c>-qp_i/-qp_p</c> are H.264/HEVC-only options and must stay
    ///     off the AV1 attempt.
    /// </summary>
    [Theory]
    [InlineData("hevc_amf", true)]
    [InlineData("h264_amf", true)]
    [InlineData("av1_amf", false)]
    public void Amf_probe_tries_bare_then_explicit_session(string encoder, bool expectQpFlags)
    {
        var attempts = TranscodingService.BuildEncoderProbeAttempts("-hwaccel auto", encoder);

        attempts.Should().HaveCount(2);

        var (bareArgs, bareVariant)         = attempts[0];
        var (explicitArgs, explicitVariant) = attempts[1];

        // Bare goes first — it's the historical probe, and a pass skips the second run.
        bareVariant.Should().BeEmpty();
        bareArgs.Should().NotContain("-usage").And.NotContain("-quality").And.NotContain("-qp_i");

        explicitVariant.Should().Be("explicit_session");
        explicitArgs.Should().Contain("-usage transcoding -quality quality");
        if (expectQpFlags)
            explicitArgs.Should().Contain("-qp_i 24 -qp_p 24");
        else
            explicitArgs.Should().NotContain("-qp_i").And.NotContain("-qp_p");

        foreach (var (args, _) in attempts)
        {
            args.Should().Contain("-hwaccel auto");
            // RDNA4 reports AMF_OUT_OF_RANGE when HEVC/AV1 are initialized with
            // the old 256x256 toy source. Probe a representative media size so
            // codec detection reflects real encodes instead of that size limit.
            args.Should().Contain("color=c=black:s=1920x1080:r=30:d=0.1");
            args.Should().NotContain("s=256x256");
            args.Should().Contain($"-c:v {encoder}");
            args.Should().Contain("-frames:v 1");
            args.Should().NotContain("-low_power");
            args.Should().NotContain("hwupload");
        }
    }

    /// <summary>
    ///     Other non-VAAPI encoders keep the single bare attempt: no CQP flags, no
    ///     hwupload filter, and never <c>-low_power</c> (QSV's own low_power option
    ///     defaults to auto — the runtime negotiates it, unlike VAAPI).
    /// </summary>
    [Theory]
    [InlineData("hevc_qsv",  "-hwaccel qsv -qsv_device /dev/dri/renderD128")]
    [InlineData("hevc_nvenc", "-hwaccel cuda")]
    [InlineData("hevc_videotoolbox", "-hwaccel videotoolbox")]
    public void Non_vaapi_probe_is_a_single_bare_attempt(string encoder, string hwFlags)
    {
        var attempts = TranscodingService.BuildEncoderProbeAttempts(hwFlags, encoder);

        attempts.Should().HaveCount(1);
        var (args, variant) = attempts[0];

        variant.Should().BeEmpty();
        args.Should().Contain(hwFlags);
        args.Should().Contain("color=c=black:s=256x256:d=0.1");
        args.Should().Contain($"-c:v {encoder}");
        args.Should().Contain("-frames:v 1");
        args.Should().NotContain("-low_power");
        args.Should().NotContain("-rc_mode");
        args.Should().NotContain("hwupload");
    }

    /// <summary>
    ///     Card-picking encoder options (NVENC's <c>-gpu N</c>) follow <c>-c:v</c> in every attempt, and Rockchip MPP is
    ///     probed with an ordinary 720p frame because its minimum frame size isn't documented.
    /// </summary>
    [Fact]
    public void Probe_attempts_carry_card_options_and_size_rkmpp_frames()
    {
        var (nvenc, _) = TranscodingService.BuildEncoderProbeAttempts("-hwaccel cuda -hwaccel_device 1", "hevc_nvenc", "-gpu 1").Single();
        nvenc.Should().Contain("-hwaccel cuda -hwaccel_device 1").And.Contain("-c:v hevc_nvenc -gpu 1");

        var (rkmpp, _) = TranscodingService.BuildEncoderProbeAttempts("", "hevc_rkmpp").Single();
        rkmpp.Should().Contain("color=c=black:s=1280x720").And.Contain("-c:v hevc_rkmpp").And.NotContain("-hwaccel");
    }

    /******************************************************************
     *  Card detection against fake /dev, /sys and /proc trees
     ******************************************************************/

    private static readonly string[] X64Encoders =
    [
        "libx264", "libx265", "libsvtav1",
        "h264_nvenc", "hevc_nvenc", "av1_nvenc",
        "h264_qsv", "hevc_qsv", "av1_qsv",
        "h264_vaapi", "hevc_vaapi", "av1_vaapi",
        "h264_amf", "hevc_amf", "av1_amf",
    ];

    private const string NoCuda = "[h264_nvenc @ 0x1] Cannot load libcuda.so.1\nError while opening encoder";

    /// <summary> The iGPU on renderD128 and the dedicated card on renderD129 are two cards, each probed on its own node. </summary>
    [Fact]
    public async Task Integrated_and_dedicated_intel_gpus_are_separate_cards()
    {
        using var fake = new FakeHardware();
        fake.AddRenderNode("renderD128", "0x8086", "0000:00:02.0", "8086:4680", "i915");
        fake.AddRenderNode("renderD129", "0x8086", "0000:03:00.0", "8086:56A0", "i915");
        fake.Passes = (args, _) => args.Contains("_qsv");
        fake.RunResult = _ => (1, NoCuda);

        var cards = await fake.ScanAsync();

        cards.Select(c => c.DeviceId).Should().Equal("intel:00:02.0", "intel:03:00.0");
        cards[0].DevicePath.Should().EndWith("/dri/renderD128");
        cards[1].DevicePath.Should().EndWith("/dri/renderD129");
        cards.Should().AllSatisfy(c =>
        {
            c.Vendor.Should().Be("intel");
            c.Api.Should().Be("qsv");
            c.VaapiDriver.Should().Be("iHD");
        });
        cards[1].Model.Should().Be("Intel GPU 8086:56a0");
        cards[1].BusId.Should().Be("0000:03:00.0");
        fake.ProbesOn("renderD129").Should().NotBeEmpty("the second node must be probed, not skipped after the first match");
    }

    /// <summary> Intel and AMD each get their own VAAPI driver in the probe's own environment; NVIDIA uses NVENC. </summary>
    [Fact]
    public async Task Intel_amd_and_nvidia_are_all_detected_with_their_own_drivers()
    {
        using var fake = new FakeHardware();
        fake.AddRenderNode("renderD128", "0x10de", "0000:01:00.0");
        fake.AddRenderNode("renderD129", "0x8086", "0000:00:02.0");
        fake.AddRenderNode("renderD130", "0x1002", "0000:03:00.0");
        fake.Passes = (args, env) =>
            (args.Contains("/dri/renderD129 ") && args.Contains("_qsv") && Driver(env) == "iHD")
            || (args.Contains("/dri/renderD130 ") && args.Contains("_vaapi") && Driver(env) == "radeonsi")
            || args.Contains("_nvenc");
        fake.RunResult = args => args.Contains("-gpu list")
            ? (1, "[h264_nvenc @ 0x1] [ GPU #0 - < NVIDIA GeForce RTX 3080 > has Compute SM 8.6 ]\n")
            : (1, "");
        fake.VainfoOutput = (node, _) => node.EndsWith("renderD130", StringComparison.Ordinal)
            ? "vainfo: Driver version: Mesa Gallium driver 24.0.5 for AMD Radeon RX 6600 (radeonsi, navi23, LLVM 17.0.6, DRM 3.57)\n"
              + "      VAProfileHEVCMain               :\tVAEntrypointVLD\n      VAProfileAV1Profile0            :\tVAEntrypointVLD\n"
            : "vainfo: Driver version: Intel iHD driver for Intel(R) Gen Graphics - 24.1.0 ()\n      VAProfileH264Main               :\tVAEntrypointVLD\n";

        var cards = await fake.ScanAsync();

        cards.Select(c => c.DeviceId).Should().Equal("intel:00:02.0", "amd:03:00.0", "nvidia:0");
        var amd = cards[1];
        amd.Api.Should().Be("vaapi");
        amd.VaapiDriver.Should().Be("radeonsi");
        amd.Model.Should().Be("AMD Radeon RX 6600");
        amd.DecodeCodecs.Should().BeEquivalentTo("hevc", "av1");
        cards[0].DecodeCodecs.Should().BeEquivalentTo("h264");
        cards[2].Model.Should().Be("NVIDIA GeForce RTX 3080");
        cards[2].ExplicitIndex.Should().BeFalse("a single NVIDIA GPU keeps the unindexed commands");
        fake.ProbesOn("renderD128").Should().BeEmpty("NVIDIA render nodes are left to the NVENC probe");
        fake.Probes.Where(p => p.Args.Contains("_nvenc")).Should().AllSatisfy(p =>
        {
            p.Args.Should().Contain("-hwaccel cuda").And.NotContain("-hwaccel_device").And.NotContain("-gpu");
        });
    }

    /// <summary> Two AMD cards are two VAAPI cards on their own nodes. </summary>
    [Fact]
    public async Task Two_amd_cards_are_two_vaapi_cards()
    {
        using var fake = new FakeHardware();
        fake.AddRenderNode("renderD128", "0x1002", "0000:0a:00.0");
        fake.AddRenderNode("renderD129", "0x1002", "0000:0b:00.0");
        fake.Passes = (args, env) => args.Contains("_vaapi") && Driver(env) == "radeonsi";
        fake.RunResult = _ => (1, NoCuda);

        var cards = await fake.ScanAsync();

        cards.Select(c => c.DeviceId).Should().Equal("amd:0a:00.0", "amd:0b:00.0");
        cards.Select(c => c.DevicePath).Should().Equal(fake.Node("renderD128"), fake.Node("renderD129"));
    }

    /// <summary> Every GPU NVENC lists is probed by index; several GPUs make every command name its index. </summary>
    [Fact]
    public async Task Each_listed_nvidia_gpu_is_a_card_with_its_index()
    {
        using var fake = new FakeHardware();
        fake.RunResult = args => args.Contains("-gpu list")
            ? (1, "[ GPU #0 - < NVIDIA GeForce RTX 3080 > has Compute SM 8.6 ]\n[ GPU #1 - < NVIDIA GeForce GTX 1650 > has Compute SM 7.5 ]\n")
            : (1, "");
        // GPU 1 (Turing TU117) has no AV1 encoder; GPU 0 is Ampere (no AV1 encode either).
        fake.Passes = (args, _) => args.Contains("_nvenc") && !args.Contains("av1_nvenc");

        var cards = await fake.ScanAsync();

        cards.Select(c => c.DeviceId).Should().Equal("nvidia:0", "nvidia:1");
        cards.Should().AllSatisfy(c => c.ExplicitIndex.Should().BeTrue());
        cards[1].Index.Should().Be(1);
        cards[1].Model.Should().Be("NVIDIA GeForce GTX 1650");
        cards[1].SupportedCodecs.Should().Equal("h264", "h265");
        fake.Probes.Where(p => p.Args.Contains("_nvenc") && p.Args.Contains("-hwaccel_device 1"))
            .Should().NotBeEmpty().And.AllSatisfy(p => p.Args.Should().Contain("-gpu 1"));
    }

    /// <summary> A GPU is admitted when any NVENC codec works — an h264-only card is still a card. </summary>
    [Fact]
    public async Task Nvidia_gpu_with_only_h264_is_admitted()
    {
        using var fake = new FakeHardware();
        fake.RunResult = _ => (1, "[ GPU #0 - < Quadro K2200 > has Compute SM 5.0 ]\n");
        fake.Passes = (args, _) => args.Contains("h264_nvenc");

        var cards = await fake.ScanAsync();

        cards.Should().ContainSingle().Which.SupportedCodecs.Should().Equal("h264");
    }

    /// <summary> Without a readable GPU list, indices are probed upwards; with the driver absent, nothing is probed. </summary>
    [Fact]
    public async Task Nvidia_indices_are_probed_when_the_list_is_unreadable()
    {
        using var fake = new FakeHardware();
        fake.RunResult = _ => (1, "something unexpected");
        fake.Passes = (args, _) => args.Contains("_nvenc") && (args.Contains("-gpu 0") || args.Contains("-gpu 1"));

        var cards = await fake.ScanAsync();

        cards.Select(c => c.DeviceId).Should().Equal("nvidia:0", "nvidia:1");
        fake.Probes.Should().NotContain(p => p.Args.Contains("-gpu 3"), "probing stops at the first index that fails after one passed");

        using var none = new FakeHardware();
        none.RunResult = _ => (1, NoCuda);
        (await none.ScanAsync()).Should().BeEmpty();
        none.Probes.Should().BeEmpty();
    }

    /// <summary> An arm64 build has no Quick Sync or VAAPI encoders: render nodes cost no probe at all. </summary>
    [Fact]
    public async Task Builds_without_qsv_or_vaapi_encoders_spawn_no_render_node_probes()
    {
        using var fake = new FakeHardware(["libx264", "libx265", "h264_nvenc", "hevc_nvenc", "h264_rkmpp", "hevc_rkmpp", "h264_v4l2m2m"]);
        fake.AddRenderNode("renderD128", vendorId: null, driver: "panthor");
        fake.AddRenderNode("renderD129", vendorId: null, driver: "rknpu");
        fake.RunResult = _ => (1, NoCuda);
        fake.Passes = (_, _) => true;

        (await fake.ScanAsync()).Should().BeEmpty();
        fake.Probes.Should().BeEmpty();
        fake.VainfoCalls.Should().Be(0);
    }

    /// <summary> No sysfs: the historical Intel probe, keyed by the node; a PCI vendor that has no VAAPI path is skipped. </summary>
    [Fact]
    public async Task Undescribed_node_takes_the_intel_path_and_foreign_vendors_are_skipped()
    {
        using var fake = new FakeHardware();
        fake.AddRenderNode("renderD128", vendorId: null);
        fake.AddRenderNode("renderD129", "0x1af4", "0000:00:05.0");
        fake.Passes = (args, env) => args.Contains("_vaapi") && Driver(env) == "i965";
        fake.RunResult = _ => (1, NoCuda);

        var cards = await fake.ScanAsync();

        cards.Should().ContainSingle();
        cards[0].DeviceId.Should().Be("intel:renderD128");
        cards[0].Api.Should().Be("vaapi");
        cards[0].VaapiDriver.Should().Be("i965");
        fake.ProbesOn("renderD129").Should().BeEmpty();
    }

    /// <summary> A LIBVA_DRIVER_NAME set on the host is tried first on every VAAPI card. </summary>
    [Fact]
    public async Task Host_libva_driver_is_tried_first()
    {
        using var fake = new FakeHardware(["h264_vaapi", "hevc_vaapi"]) { HostDriver = "i965" };
        fake.AddRenderNode("renderD128", "0x8086", "0000:00:02.0");
        fake.Passes = (args, env) => args.Contains("_vaapi");
        fake.RunResult = _ => (1, NoCuda);

        var cards = await fake.ScanAsync();

        cards.Single().VaapiDriver.Should().Be("i965");
        Driver(fake.Probes.First().Env).Should().Be("i965");
    }

    /// <summary> Rockchip needs /dev/mpp_service and the full MPP decode → RGA scale → encode pipeline; the probe sample is deleted. </summary>
    [Fact]
    public async Task Rockchip_is_admitted_only_when_its_pipeline_passes()
    {
        using var missing = new FakeHardware(["h264_rkmpp", "hevc_rkmpp"]) { Rockchip = true };
        missing.Passes = (_, _) => true;
        (await missing.ScanAsync()).Should().BeEmpty();
        missing.Probes.Should().BeEmpty();

        using var noRga = new FakeHardware(["h264_rkmpp", "hevc_rkmpp"]) { Rockchip = true };
        noRga.AddDevice("mpp_service");
        noRga.Passes = (args, _) => !args.Contains("-hwaccel rkmpp");
        (await noRga.ScanAsync()).Should().BeEmpty();

        using var full = new FakeHardware(["h264_rkmpp", "hevc_rkmpp"]) { Rockchip = true };
        full.AddDevice("mpp_service");
        full.AddDevice("rga");
        full.AddProcFile("device-tree/compatible", "radxa,rock-5b\0rockchip,rk3588\0");
        string? sample = null;
        full.Passes = (args, _) =>
        {
            var match = Regex.Match(args, "-f matroska \"(?<path>[^\"]+)\"");
            if (match.Success)
            {
                sample = match.Groups["path"].Value;
                File.WriteAllText(sample, "sample");
            }
            return !args.Contains("tonemap_opencl");
        };

        var card = (await full.ScanAsync()).Should().ContainSingle().Subject;

        card.DeviceId.Should().Be("rockchip:0");
        card.Api.Should().Be("rkmpp");
        card.Model.Should().Be("Rockchip RK3588");
        card.SupportedCodecs.Should().Equal("h264", "h265");
        card.RkmppDecode.Should().BeTrue();
        card.RgaScale.Should().BeTrue();
        card.OpenClToneMap.Should().BeFalse();
        full.Probes.Should().Contain(p => p.Args.Contains("-hwaccel rkmpp -hwaccel_output_format drm_prime")
                                          && p.Args.Contains("scale_rkrga=w=640:h=360:format=nv12"));
        sample.Should().NotBeNull();
        File.Exists(sample).Should().BeFalse("the pipeline probe's sample is removed");
    }

    /// <summary> Windows splits Quick Sync into cards only for adapters confirmed Intel by index; otherwise one card keeps the old flags. </summary>
    [Fact]
    public async Task Windows_quick_sync_splits_only_confirmed_intel_adapters()
    {
        using var two = new FakeHardware { Windows = true };
        two.Passes = (args, _) => args.Contains("_qsv");
        two.RunResult = args =>
            args.Contains("-qsv_device 0 ") ? (0, "[AVHWDeviceContext @ 0x1] Using device 8086:56a0 (Intel(R) Arc(TM) A380 Graphics).")
          : args.Contains("-qsv_device 1 ") ? (0, "[AVHWDeviceContext @ 0x1] Using device 8086:4680 (Intel(R) UHD Graphics 770).")
          : args.Contains("-gpu list") ? (1, "Cannot load nvcuda.dll")
          : (1, "");

        var cards = await two.ScanAsync();

        cards.Select(c => c.DeviceId).Should().Equal("intel:0", "intel:1");
        cards.Should().AllSatisfy(c => c.ExplicitIndex.Should().BeTrue());
        cards[0].Model.Should().Be("Intel(R) Arc(TM) A380 Graphics");
        two.Probes.Should().Contain(p => p.Args.Contains("-qsv_device 1 ") && p.Args.Contains("hevc_qsv"));

        using var unconfirmed = new FakeHardware { Windows = true };
        unconfirmed.Passes = (args, _) => args.Contains("_qsv");
        unconfirmed.RunResult = args =>
            args.Contains("-qsv_device 1 ") ? (0, "no adapter line") : args.Contains("-gpu list") ? (1, "Cannot load nvcuda.dll") : (1, "");

        var one = (await unconfirmed.ScanAsync()).Should().ContainSingle().Subject;
        one.DeviceId.Should().Be("intel:1");
        one.ExplicitIndex.Should().BeFalse("unconfirmed adapters keep today's -qsv_device auto commands");
    }

    /// <summary>
    ///     A card id is its vendor plus a card key; a bare vendor (what older peers send) is a valid id too, and a vendor
    ///     preference selects every card of that vendor while a card id selects only that card.
    /// </summary>
    [Fact]
    public void Card_ids_name_their_vendor()
    {
        HardwareCards.VendorOf("intel:00:02.0").Should().Be("intel");
        HardwareCards.VendorOf("nvidia").Should().Be("nvidia");
        HardwareCards.VendorOf(new HardwareDevice { DeviceId = "amd:03:00.0" }).Should().Be("amd");
        HardwareCards.VendorOf(new HardwareDevice { DeviceId = "x:1", Vendor = "rockchip" }).Should().Be("rockchip");
        HardwareCards.IsCardId("nvidia:1").Should().BeTrue();
        HardwareCards.IsCardId("cpu").Should().BeFalse();
        HardwareCards.MatchesPreference("intel:03:00.0", "intel").Should().BeTrue();
        HardwareCards.MatchesPreference("intel:03:00.0", "intel:03:00.0").Should().BeTrue();
        HardwareCards.MatchesPreference("intel:00:02.0", "intel:03:00.0").Should().BeFalse();
        HardwareCards.MatchesPreference("nvidia:0", "auto").Should().BeFalse();
        HardwareCards.ShortPciSlot("0000:03:00.0").Should().Be("03:00.0");
        HardwareCards.ShortPciSlot("0001:c1:00.0").Should().Be("0001:c1:00.0");
    }

    /// <summary> Detected devices are handed out as copies; a copy must keep every field, the local-only ones included. </summary>
    [Fact]
    public void Device_copies_keep_every_property()
    {
        var source = new HardwareDevice
        {
            DeviceId = "nvidia:1", DisplayName = "NVIDIA NVENC", SupportedCodecs = ["h264"], Encoders = ["h264_nvenc"],
            DefaultConcurrency = 3, IsHardware = true, DevicePath = "/dev/dri/renderD129", Vendor = "nvidia",
            Model = "NVIDIA GeForce RTX 3080", Api = "nvenc", Index = 1, BusId = "0000:01:00.0", VaapiDriver = "iHD",
            ExplicitIndex = true, DecodeCodecs = ["hevc"], RkmppDecode = true, RgaScale = true, OpenClToneMap = true,
        };

        var copy = source.Clone();

        foreach (var property in typeof(HardwareDevice).GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            var expected = property.GetValue(source);
            var actual = property.GetValue(copy);
            if (expected is System.Collections.IEnumerable list and not string)
                string.Join("|", ((System.Collections.IEnumerable)actual!).Cast<object>())
                    .Should().Be(string.Join("|", list.Cast<object>()), property.Name);
            else
                actual.Should().Be(expected, property.Name);
        }
        copy.SupportedCodecs.Should().NotBeSameAs(source.SupportedCodecs);
    }

    [Fact]
    public void Detection_output_parsers_read_their_lines()
    {
        HardwareCardScanner.ParseNvencGpuList("[h264_nvenc @ 0x5] [ GPU #0 - < NVIDIA RTX A4000 > has Compute SM 8.6 ]")
            .Should().Equal((0, "NVIDIA RTX A4000"));
        HardwareCardScanner.ParseNvencGpuList("").Should().BeEmpty();
        HardwareCardScanner.ReportsNoNvidiaDevice("[h264_nvenc @ 0x1] Cannot load libnvidia-encode.so.1").Should().BeTrue();
        HardwareCardScanner.ReportsNoNvidiaDevice("[ GPU #0 - < x > has Compute SM 8.6 ]").Should().BeFalse();
        HardwareCardScanner.ParseD3d11Adapter("Using device 10de:2206 (NVIDIA GeForce RTX 3080).")
            .Should().Be(("10de", "2206", "NVIDIA GeForce RTX 3080"));
        HardwareCardScanner.ParseRadeonModel("Driver version: Intel iHD driver for Intel(R) Gen Graphics - 24.1.0 ()").Should().BeNull();
    }

    private static string? Driver(IReadOnlyDictionary<string, string?>? env) =>
        env != null && env.TryGetValue("LIBVA_DRIVER_NAME", out var value) ? value : "(inherited)";

    /// <summary> A throwaway /dev, /sys and /proc tree plus scripted FFmpeg and vainfo results. </summary>
    private sealed class FakeHardware : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "snacks-hw-" + Guid.NewGuid().ToString("N"));
        private readonly HashSet<string> _encoders;

        public FakeHardware(string[]? encoders = null)
        {
            _encoders = new HashSet<string>(encoders ?? X64Encoders, StringComparer.OrdinalIgnoreCase);
            Directory.CreateDirectory(Path.Combine(_root, "dev", "dri"));
            Directory.CreateDirectory(Path.Combine(_root, "sys"));
            Directory.CreateDirectory(Path.Combine(_root, "proc"));
            Directory.CreateDirectory(Path.Combine(_root, "tmp"));
        }

        public bool Windows { get; init; }
        public bool Rockchip { get; init; }
        public string? HostDriver { get; init; }
        public Func<string, IReadOnlyDictionary<string, string?>?, bool> Passes { get; set; } = (_, _) => false;
        public Func<string, (int ExitCode, string Stderr)> RunResult { get; set; } = _ => (1, "");
        public Func<string, string, string> VainfoOutput { get; set; } = (_, _) => "";
        public List<(string Args, IReadOnlyDictionary<string, string?>? Env)> Probes { get; } = new();
        public int VainfoCalls { get; private set; }

        public string Node(string name) => Path.Combine(_root, "dev", "dri", name);

        public IEnumerable<(string Args, IReadOnlyDictionary<string, string?>? Env)> ProbesOn(string node) =>
            Probes.Where(p => p.Args.Contains("/dri/" + node + " ", StringComparison.Ordinal));

        public void AddRenderNode(string name, string? vendorId, string? slot = null, string? pciId = null, string? driver = null)
        {
            File.WriteAllText(Node(name), "");
            var device = Path.Combine(_root, "sys", "class", "drm", name, "device");
            Directory.CreateDirectory(device);
            if (vendorId != null) File.WriteAllText(Path.Combine(device, "vendor"), vendorId + "\n");
            var uevent = new List<string>();
            if (driver != null) uevent.Add("DRIVER=" + driver);
            if (pciId != null) uevent.Add("PCI_ID=" + pciId);
            if (slot != null) uevent.Add("PCI_SLOT_NAME=" + slot);
            if (uevent.Count > 0) File.WriteAllLines(Path.Combine(device, "uevent"), uevent);
        }

        public void AddDevice(string name) => File.WriteAllText(Path.Combine(_root, "dev", name), "");

        public void AddProcFile(string relative, string content)
        {
            var path = Path.Combine(_root, "proc", relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, content);
        }

        public Task<List<HardwareDevice>> ScanAsync() => new HardwareCardScanner(new HardwareScanHost
        {
            IsWindows       = Windows,
            DevRoot         = Path.Combine(_root, "dev"),
            SysRoot         = Path.Combine(_root, "sys"),
            ProcRoot        = Path.Combine(_root, "proc"),
            TempDirectory   = Path.Combine(_root, "tmp"),
            Encoders        = _encoders,
            HostLibvaDriver = HostDriver,
            IncludeRockchip = Rockchip,
            Probe = (args, _, env) =>
            {
                Probes.Add((args, env));
                return Task.FromResult(Passes(args, env));
            },
            Run = (args, _) => Task.FromResult(RunResult(args)),
            Vainfo = (node, driver) =>
            {
                VainfoCalls++;
                return Task.FromResult(VainfoOutput(node, driver));
            },
        }).ScanAsync();

        public void Dispose()
        {
            try { Directory.Delete(_root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }
}
