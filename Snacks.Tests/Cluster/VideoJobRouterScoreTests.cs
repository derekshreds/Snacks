using FluentAssertions;
using Snacks.Models;
using Snacks.Services.Routing;
using Xunit;

namespace Snacks.Tests.Cluster;

/// <summary>
///     Tests for <see cref="VideoJobRouter.ScoreSlot"/>'s hardware-acceleration gating —
///     the cluster-path mirror of <c>TranscodingService.IsDeviceEligibleUnderHwPref</c>.
///
///     <para>The regression these guard against: an explicit vendor preference (e.g. "amd")
///     for a codec that vendor can't encode (AV1 on a pre-RDNA3 Radeon, whose device advertises
///     only h264/h265) used to score every slot ≤ 0 — the GPU slot failed the codec match and
///     CPU was excluded outright — so the job never placed anywhere. CPU must now score positive
///     as a software fallback in exactly that case, while staying excluded when the chosen vendor
///     <em>can</em> do the codec (so a capable-but-busy GPU isn't downgraded to software).</para>
/// </summary>
public sealed class VideoJobRouterScoreTests
{
    // ScoreSlot never dereferences the injected TranscodingService (it's only used by
    // EncodeRemoteAsync / ExpectedOutputExtension), so null is safe for scoring tests.
    private static readonly VideoJobRouter Router = new(null!);

    private static ScoreContext Ctx() => new()
    {
        IsDeviceEnabled         = (_, _) => true,
        UsedDeviceSlots         = (_, _) => 0,
        EffectiveDeviceCapacity = (_, _) => 1,
        GetNodeSettings         = _ => null,
    };

    private static HardwareDevice AmdNoAv1() => new()
    {
        DeviceId = "amd",
        DisplayName = "AMD VAAPI",
        SupportedCodecs = new List<string> { "h264", "h265" },
        DefaultConcurrency = 1,
        IsHardware = true,
    };

    private static HardwareDevice Cpu() => new()
    {
        DeviceId = "cpu",
        SupportedCodecs = new List<string> { "h264", "h265", "av1" },
        Encoders = new List<string> { "libx264", "libx265", "libsvtav1", "libaom-av1" },
        DefaultConcurrency = 1,
        IsHardware = true,
    };

    private static ClusterNode NodeWith(params HardwareDevice[] devices) => new()
    {
        NodeId = "n1",
        Capabilities = new WorkerCapabilities
        {
            AvailableDiskSpaceBytes = long.MaxValue,
            Devices = devices.ToList(),
        },
    };

    private static int Score(ClusterNode node, HardwareDevice device, string hw, string codec)
    {
        var item = new WorkItem { Size = 0, Is4K = false };
        var options = new EncoderOptions { Codec = codec, HardwareAcceleration = hw };
        return Router.ScoreSlot(node, device, item, options, Ctx());
    }

    /// <summary>
    ///     Reporter's case: AMD selected explicitly, AV1 output, AMD can't do AV1. The AMD slot
    ///     is rejected (codec mismatch) and CPU becomes the positive-scoring software fallback.
    /// </summary>
    [Fact]
    public void Amd_av1_when_amd_lacks_av1_scores_cpu_fallback_positive()
    {
        var amd = AmdNoAv1();
        var cpu = Cpu();
        var node = NodeWith(amd, cpu);

        Score(node, amd, "amd", "av1").Should().BeLessThanOrEqualTo(0);
        Score(node, cpu, "amd", "av1").Should().BeGreaterThan(0);
    }

    /// <summary>
    ///     AMD can do HEVC, so an explicit AMD pick lands on the GPU and CPU stays excluded —
    ///     a capable vendor must not be downgraded to software just because it might be busy.
    /// </summary>
    [Fact]
    public void Amd_hevc_when_amd_capable_scores_gpu_and_excludes_cpu()
    {
        var amd = AmdNoAv1();
        var cpu = Cpu();
        var node = NodeWith(amd, cpu);

        Score(node, amd, "amd", "hevc").Should().BeGreaterThan(0);
        Score(node, cpu, "amd", "hevc").Should().BeLessThanOrEqualTo(0);
    }

    /// <summary>
    ///     Explicit AMD on a node with no AMD device at all (only CPU) falls back to software
    ///     rather than scoring nothing.
    /// </summary>
    [Fact]
    public void Amd_av1_with_no_amd_device_scores_cpu_fallback_positive()
    {
        var cpu = Cpu();
        var node = NodeWith(cpu);

        Score(node, cpu, "amd", "av1").Should().BeGreaterThan(0);
    }

    [Fact]
    public void Advanced_job_rejects_legacy_worker_but_simple_job_remains_eligible()
    {
        var cpu = Cpu();
        var node = NodeWith(cpu); // Missing protocol field deserializes/defaults to 0.
        var options = new EncoderOptions { Codec = "av1", HardwareAcceleration = "none" };
        var advanced = new WorkItem
        {
            VideoPlan = new VideoJobPlan
            {
                Action = AdvancedVideoAction.TranscodeWithProfile,
                Profile = new VideoEncodingProfile { Codec = "av1" },
            },
        };

        Router.ScoreSlot(node, cpu, advanced, options, Ctx()).Should().BeLessThanOrEqualTo(0);
        Router.ScoreSlot(node, cpu, new WorkItem(), options, Ctx()).Should().BeGreaterThan(0);
    }

    [Fact]
    public void Rule_provenance_does_not_make_a_resolved_simple_job_require_protocol_v1()
    {
        var cpu = Cpu();
        var node = NodeWith(cpu);
        var options = new EncoderOptions { Codec = "av1", HardwareAcceleration = "none" };
        var item = new WorkItem
        {
            VideoPlan = new VideoJobPlan
            {
                Action = AdvancedVideoAction.UseSimpleSettings,
                RuleId = Guid.NewGuid(),
                RuleName = "Keep legacy path",
            },
        };

        item.VideoPlan.IsAdvanced.Should().BeFalse();
        Router.ScoreSlot(node, cpu, item, options, Ctx()).Should().BeGreaterThan(0);
    }

    [Fact]
    public void Exact_encoder_requires_the_advertised_name_and_never_substitutes()
    {
        var cpu = Cpu();
        var node = NodeWith(cpu);
        node.Capabilities!.AdvancedVideoProtocolVersion = VideoJobPlan.CurrentProtocolVersion;
        var item = new WorkItem
        {
            VideoPlan = new VideoJobPlan
            {
                Action = AdvancedVideoAction.TranscodeWithProfile,
                ExplicitEncoder = "libaom-av1",
                Profile = new VideoEncodingProfile { Codec = "av1", Encoder = "libaom-av1", EncoderSelection = VideoEncoderSelectionMode.Explicit },
            },
        };
        var options = new EncoderOptions { Codec = "av1", HardwareAcceleration = "none" };

        Router.ScoreSlot(node, cpu, item, options, Ctx()).Should().BeGreaterThan(0);
        cpu.Encoders.Remove("libaom-av1");
        Router.ScoreSlot(node, cpu, item, options, Ctx()).Should().BeLessThanOrEqualTo(0);
    }

    private static HardwareDevice Card(string id, params string[] codecs) => new()
    {
        DeviceId = id,
        Vendor = Snacks.Services.Hardware.HardwareCards.VendorOf(id),
        SupportedCodecs = codecs.ToList(),
        DefaultConcurrency = 1,
        IsHardware = true,
    };

    /// <summary>
    ///     Cards score as their vendor: an explicit "intel" selects every Intel card, a card id pins one card, and an
    ///     NVIDIA card is the wrong family for an Intel preference.
    /// </summary>
    [Fact]
    public void Vendor_preference_selects_each_card_of_the_vendor()
    {
        var igpu = Card("intel:00:02.0", "h264", "h265");
        var arc  = Card("intel:03:00.0", "h264", "h265", "av1");
        var gpu  = Card("nvidia:0", "h264", "h265");
        var node = NodeWith(igpu, arc, gpu, Cpu());

        Score(node, igpu, "intel", "h265").Should().BeGreaterThan(0);
        Score(node, arc, "intel", "h265").Should().BeGreaterThan(0);
        Score(node, gpu, "intel", "h265").Should().BeLessThanOrEqualTo(0);
        Score(node, Cpu(), "intel", "h265").Should().BeLessThanOrEqualTo(0, "a usable Intel card keeps the job off the CPU");
        Score(node, arc, "intel:03:00.0", "h265").Should().BeGreaterThan(0);
        Score(node, igpu, "intel:03:00.0", "h265").Should().BeLessThanOrEqualTo(0);
    }

    /// <summary> With two cards of one vendor, the one with more free slots scores higher, so jobs spread. </summary>
    [Fact]
    public void Free_slots_spread_jobs_across_cards()
    {
        var first  = Card("nvidia:0", "h265");
        var second = Card("nvidia:1", "h265");
        var node = NodeWith(first, second, Cpu());
        var ctx = new ScoreContext
        {
            IsDeviceEnabled         = (_, _) => true,
            UsedDeviceSlots         = (_, id) => id == "nvidia:0" ? 1 : 0,
            EffectiveDeviceCapacity = (_, _) => 2,
            GetNodeSettings         = _ => null,
        };
        var item = new WorkItem();
        var options = new EncoderOptions { Codec = "h265", HardwareAcceleration = "auto" };

        Router.ScoreSlot(node, second, item, options, ctx).Should().BeGreaterThan(Router.ScoreSlot(node, first, item, options, ctx));
    }

    /// <summary>
    ///     Rockchip MPP is 8-bit only: an HDR source with tone mapping off never goes there, and CPU (libx265, which keeps
    ///     HDR10) takes it instead. With tone mapping on, or an SDR source, the card is used.
    /// </summary>
    [Fact]
    public void Hdr_without_tone_mapping_skips_rockchip_for_the_cpu()
    {
        var rk = Card("rockchip:0", "h264", "h265");
        var node = NodeWith(rk, Cpu());
        int ScoreFor(HardwareDevice device, bool hdr, bool tonemap) => Router.ScoreSlot(node, device,
            new WorkItem { SourceIsHdr = hdr },
            new EncoderOptions { Codec = "h265", HardwareAcceleration = "auto", TonemapHdrToSdr = tonemap }, Ctx());

        ScoreFor(rk, hdr: true, tonemap: false).Should().BeLessThanOrEqualTo(0);
        ScoreFor(Cpu(), hdr: true, tonemap: false).Should().BeGreaterThan(0);
        ScoreFor(rk, hdr: true, tonemap: true).Should().BeGreaterThan(0);
        ScoreFor(rk, hdr: false, tonemap: false).Should().BeGreaterThan(0);
        ScoreFor(Cpu(), hdr: false, tonemap: false).Should().BeLessThanOrEqualTo(0);

        // A pinned rkmpp encoder stays on the card: the CPU can never offer it, so the job would otherwise wait forever.
        rk.Encoders = ["h264_rkmpp", "hevc_rkmpp"];
        node.Capabilities!.AdvancedVideoProtocolVersion = VideoJobPlan.CurrentProtocolVersion;
        var pinned = new WorkItem
        {
            SourceIsHdr = true,
            VideoPlan = new VideoJobPlan
            {
                Action = AdvancedVideoAction.TranscodeWithProfile,
                ExplicitEncoder = "hevc_rkmpp",
                Profile = new VideoEncodingProfile { Codec = "h265", Encoder = "hevc_rkmpp", EncoderSelection = VideoEncoderSelectionMode.Explicit },
            },
        };
        Router.ScoreSlot(node, rk, pinned, new EncoderOptions { Codec = "h265", HardwareAcceleration = "rockchip", TonemapHdrToSdr = false }, Ctx())
            .Should().BeGreaterThan(0);
    }
}
