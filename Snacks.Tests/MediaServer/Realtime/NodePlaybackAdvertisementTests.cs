using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Snacks.MediaServer.Playback.Decisions;
using Snacks.MediaServer.Playback.Encoders;
using Snacks.MediaServer.Playback.Ffmpeg;
using Snacks.MediaServer.Realtime;
using Snacks.MediaServer.Realtime.Node;
using Snacks.Models;
using Xunit;

namespace Snacks.Tests.MediaServer.Realtime;

/// <summary>
///     What a node advertises in <c>capabilities.playback</c> and that the capabilities and cluster.json
///     payloads stay backward compatible both ways — a closed gate sends the HEAD bytes, an older master ignores the new
///     member, a newer master reading an older node sees no playback, and an untouched cluster.json round-trips unchanged.
/// </summary>
public sealed class NodePlaybackAdvertisementTests
{
    /// <summary> MVC's/SignalR's heartbeat and handshake serialisation (camelCase, indented). </summary>
    private static readonly JsonSerializerOptions Wire = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true };

    /// <summary> ClusterService's own options (reading heartbeats, cluster.json). </summary>
    private static readonly JsonSerializerOptions Cluster = new() { PropertyNameCaseInsensitive = true, WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    /******************************************************************
     *  Builder
     ******************************************************************/

    [Fact]
    public void The_advertisement_carries_the_build_filters_encoders_tone_mappers_and_device_caps()
    {
        var env = NodePlaybackFakes.VideoToolbox with
        {
            Filters = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "overlay", "scale_vt", "hwdownload", "zscale", "tonemap", "drawtext", "libplacebo" },
        };
        var h264 = env.SignatureOf(PlaybackEncoders.VideoToolboxH264).Id;
        var hevc = env.SignatureOf(PlaybackEncoders.VideoToolboxHevc).Id;
        var at = new DateTime(2026, 10, 31, 12, 0, 0, DateTimeKind.Utc);
        var config = FakeClusterPlaybackHost.OpenNode();
        config.PlaybackDevices = new() { ["apple"] = new PlaybackDeviceSetting { MaxConcurrency = 4, MaxSessions = 6 } };
        var advert = NodePlaybackAdvertisementBuilder.Build(new NodePlaybackAdvertisementBuilder.Input(
            config, [new HardwareDevice { DeviceId = "apple" }, new HardwareDevice { DeviceId = "cpu", IsHardware = true }, new HardwareDevice { DeviceId = "music" }],
            NodePlaybackStates.Ready, env, ["videotoolbox"],
            [new EncoderSelfTest(h264, PlaybackEncoders.VideoToolboxH264, true, true, true, "avc1.64001e", null, at, 400),
             new EncoderSelfTest(hevc, PlaybackEncoders.VideoToolboxHevc, true, false, false, "hvc1.1.6.L63.B0", "late IDR", at, 410, Transient: true)],
            new Dictionary<string, SpeedEntry>
            {
                [h264 + "|synthetic|1080-h264|plain"] = new(7.25, 1, at),
                [h264 + "|synthetic|720-h264|plain"]  = new(9.5, 1, at),
                [h264 + "|1080-hevc-hdr|1080-h264|tonemap-videotoolbox"] = new(5, 3, at),     // measured, not a seed
                ["other|synthetic|1080-h264|plain"] = new(1, 1, at),
            },
            new ToneMapperCapabilities([new ToneMapperSupport(ToneMapper.VideoToolbox, true, [PlaybackEncoders.VideoToolboxH264], Hlg: false),
                                        new ToneMapperSupport(ToneMapper.Zscale, true, [], Hlg: true)], DolbyVision: false),
            at));

        advert.ProtocolVersion.Should().Be(ClusterPlaybackProtocol.Version);
        advert.CompatibilityId.Should().Be(ClusterPlaybackProtocol.CompatibilityId).And.HaveLength(22);
        advert.AcceptsChunks.Should().BeTrue();
        advert.State.Should().Be("ready");
        advert.FfmpegVersion.Should().Be("ffmpeg version synthetic-1");
        advert.FfmpegBuildHash.Should().Be(NodePlaybackFakes.BuildHash);
        advert.Filters.Should().Equal("zscale", "tonemap", "libplacebo", "scale_vt", "overlay", "hwdownload");
        advert.HwAccels.Should().Equal("videotoolbox");
        advert.Overlay.Should().BeTrue();
        advert.BurnInFormats.Should().Equal(["pgs", "vobsub", "dvb"], "this build's nodes burn in VobSub and DVB too");
        advert.Encoders.Should().HaveCount(2);
        var first = advert.Encoders[0];
        (first.SignatureId, first.Encoder, first.Codec, first.DeviceId, first.Usable, first.ForcedIdrReliable, first.InitStable, first.Transient)
            .Should().Be((h264, PlaybackEncoders.VideoToolboxH264, "h264", "apple", true, true, true, false));
        first.Speeds.Should().BeEquivalentTo(new Dictionary<string, double> { ["1080-h264"] = 7.25, ["720-h264"] = 9.5 }, "plain benchmark seeds only");
        var second = advert.Encoders[1];
        (second.Codec, second.ForcedIdrReliable, second.InitStable, second.Transient, second.CodecString).Should().Be(("hevc", false, false, true, "hvc1.1.6.L63.B0"));
        advert.ToneMappers.Select(m => (m.Mapper, m.SoftwareFrames, string.Join(",", m.HardwareEncoders), m.Hlg))
              .Should().Equal(("videotoolbox", true, "h264_videotoolbox", false), ("zscale", true, "", true));
        advert.Devices.Select(d => (d.DeviceId, d.MaxConcurrency, d.MaxSessions)).Should().Equal(("apple", 4, 6), ("cpu", 1, (int?)null));
        advert.MaxConcurrentChunks.Should().Be(4, "only devices that run an advertised encoder count");
        advert.TestedAt.Should().Be(at);
    }

    [Fact]
    public void Before_the_environment_is_probed_the_node_advertises_only_that_it_is_testing()
    {
        var advert = NodePlaybackAdvertisementBuilder.Build(new NodePlaybackAdvertisementBuilder.Input(
            FakeClusterPlaybackHost.OpenNode("SOFTWARE"), [new HardwareDevice { DeviceId = "cpu", IsHardware = true }], NodePlaybackStates.Testing));
        advert.State.Should().Be("testing");
        advert.Encoders.Should().BeEmpty();
        advert.EncoderPreference.Should().Be("software");
        advert.Devices.Should().ContainSingle(d => d.DeviceId == "cpu" && d.MaxConcurrency == 1);
        advert.MaxConcurrentChunks.Should().Be(0);
        advert.FfmpegBuildHash.Should().BeNull();
    }

    [Fact]
    public void An_encoder_without_a_result_is_advertised_unusable_and_transient()
    {
        var advert = NodePlaybackAdvertisementBuilder.Build(new NodePlaybackAdvertisementBuilder.Input(
            FakeClusterPlaybackHost.OpenNode(), [], NodePlaybackStates.Testing, NodePlaybackFakes.Software));
        advert.Encoders.Should().ContainSingle();
        (advert.Encoders[0].Usable, advert.Encoders[0].Transient, advert.Encoders[0].TestedAt).Should().Be((false, true, default(DateTime)));
        (advert.Encoders[0].ForcedIdrReliable, advert.Encoders[0].InitStable).Should().Be((false, false), "nothing is promised before it was tested");
        advert.Devices.Should().ContainSingle(d => d.DeviceId == "cpu", "an encoder's device counts even before detection reports it");
    }

    [Fact]
    public void The_software_preference_offers_libx264_and_no_gpu_filter()
    {
        var soft = NodePlaybackEnvironment.ApplyPreference(NodePlaybackFakes.VideoToolbox, ClusterConfig.PlaybackEncoderSoftware, hasLibx264: true);
        soft.Capabilities.H264Encoder.Should().Be(PlaybackEncoders.Libx264);
        soft.Capabilities.HevcEncoder.Should().BeNull();
        soft.Filters.Should().NotContain("scale_vt").And.Contain("overlay").And.Contain("hwdownload");
        soft.BuildHash.Should().Be(NodePlaybackFakes.BuildHash);
        NodePlaybackEnvironment.ApplyPreference(NodePlaybackFakes.VideoToolbox, ClusterConfig.PlaybackEncoderSoftware, hasLibx264: false).Capabilities.H264Encoder.Should().BeNull();
        NodePlaybackEnvironment.ApplyPreference(NodePlaybackFakes.VideoToolbox, ClusterConfig.PlaybackEncoderAuto, hasLibx264: true).Should().BeSameAs(NodePlaybackFakes.VideoToolbox);
        new ClusterConfig { PlaybackEncoder = " Software " }.EffectivePlaybackEncoder.Should().Be("software");
        new ClusterConfig { PlaybackEncoder = "nvenc" }.EffectivePlaybackEncoder.Should().Be("auto", "anything else is auto");
        new ClusterConfig().EffectivePlaybackEncoder.Should().Be("auto");
    }

    [Theory]
    [InlineData("Hardware acceleration methods:\nvideotoolbox\n\n", new[] { "videotoolbox" })]
    [InlineData("Hardware acceleration methods:\r\ncuda\r\nvaapi\r\nqsv\r\ndrm\r\nopencl\r\nvulkan\r\n", new[] { "cuda", "vaapi", "qsv", "drm", "opencl", "vulkan" })]
    [InlineData("", new string[0])]
    [InlineData("Hardware acceleration methods:\nnot a name!\nCUDA\ncuda\n", new[] { "cuda" })]
    public void Hwaccels_are_parsed_from_ffmpegs_listing(string output, string[] expected)
        => NodePlaybackEnvironment.ParseHwAccels(output).Should().Equal(expected);

    [Fact]
    public void Cluster_devices_and_producer_ids_are_stable_and_never_merge_two_nodes()
    {
        ClusterPlaybackProtocol.ClusterDeviceOf("h264_videotoolbox").Should().Be("apple");
        ClusterPlaybackProtocol.ClusterDeviceOf("hevc_videotoolbox").Should().Be("apple");
        ClusterPlaybackProtocol.ClusterDeviceOf("libx264").Should().Be("cpu");
        ClusterPlaybackProtocol.ClusterDeviceOf("h264_nvenc").Should().Be("nvidia");
        ClusterPlaybackProtocol.ClusterDeviceOf("hevc_qsv").Should().Be("intel");
        ClusterPlaybackProtocol.ClusterDeviceOf("h264_amf").Should().Be("amd");
        ClusterPlaybackProtocol.ClusterDeviceOf("prores_ks").Should().BeNull();
        var a = ClusterPlaybackProtocol.ProducerId("node-a", "sig");
        a.Should().HaveLength(22).And.Be(ClusterPlaybackProtocol.ProducerId("node-a", "sig"));
        a.Should().NotBe(ClusterPlaybackProtocol.ProducerId("node-b", "sig"), "the same signature on two nodes is two producers");
    }

    /******************************************************************
     *  Wire compatibility
     ******************************************************************/

    [Fact]
    public void A_closed_gate_sends_byte_identical_capabilities_to_HEAD()
    {
        var current = SampleCapabilities(playback: null);
        JsonSerializer.Serialize(current, Wire).Should().Be(JsonSerializer.Serialize(HeadWorkerCapabilities.From(current), Wire));
        JsonSerializer.Serialize(new ClusterNode { NodeId = "n", Capabilities = current, LastHeartbeat = DateTime.UnixEpoch, RegisteredAt = DateTime.UnixEpoch }, Wire)
                      .Should().NotContain("playback");
    }

    [Fact]
    public void An_older_master_reads_a_new_nodes_capabilities_and_a_newer_master_reads_an_older_node()
    {
        var advertised = SampleCapabilities(new NodePlaybackCapabilities
        {
            ProtocolVersion = 1, CompatibilityId = ClusterPlaybackProtocol.CompatibilityId, AcceptsChunks = true, State = "ready",
            Devices = [new NodePlaybackDevice { DeviceId = "apple", MaxConcurrency = 3 }],
        });
        var json = JsonSerializer.Serialize(advertised, Wire);
        JsonNode.Parse(json)!["playback"]!.AsObject().Select(p => p.Key).Should().BeEquivalentTo(
            "protocolVersion", "compatibilityId", "acceptsChunks", "state", "ffmpegVersion", "ffmpegBuildHash", "filters", "hwAccels",
            "encoderPreference", "encoders", "toneMappers", "dolbyVision", "overlay", "burnInFormats", "devices", "maxConcurrentChunks", "testedAt");

        // An older master: its WorkerCapabilities has no Playback member — the payload still reads, every other member intact.
        var old = JsonSerializer.Deserialize<HeadWorkerCapabilities>(json, Cluster)!;
        JsonSerializer.Serialize(old, Wire).Should().Be(JsonSerializer.Serialize(HeadWorkerCapabilities.From(advertised), Wire));

        // A newer master reading an older node: no playback, so no playback slots.
        var fromOldNode = JsonSerializer.Deserialize<WorkerCapabilities>(JsonSerializer.Serialize(HeadWorkerCapabilities.From(advertised), Wire), Cluster)!;
        fromOldNode.Playback.Should().BeNull();
        Snacks.Services.ClusterCapacityPolicy.AdvertisedPlaybackCapacity(fromOldNode.Playback, "apple").Should().Be(0);

        // And a newer master reading a newer node gets it back intact.
        var roundTrip = JsonSerializer.Deserialize<WorkerCapabilities>(json, Cluster)!;
        roundTrip.Playback!.Devices.Should().ContainSingle(d => d.DeviceId == "apple" && d.MaxConcurrency == 3);
        Snacks.Services.ClusterCapacityPolicy.AdvertisedPlaybackCapacity(roundTrip.Playback, "apple").Should().Be(3);
    }

    [Fact]
    public void An_untouched_cluster_json_keeps_its_bytes_and_new_settings_appear_only_when_set()
    {
        var config = new ClusterConfig { NodeId = "node-synthetic", NodeName = "synthetic-node" };
        var text = JsonSerializer.Serialize(config, Cluster);
        JsonNode.Parse(text)!.AsObject().Select(p => p.Key).Should().Equal(
            "enabled", "role", "nodeName", "sharedSecret", "autoDiscovery", "manualNodes", "heartbeatIntervalSeconds", "nodeTimeoutSeconds",
            "staleReceiveTimeoutSeconds", "localEncodingEnabled", "nodeTempDirectory", "masterUrl", "nodeId", "useHttps", "sharedStorageEnabled",
            "sharedStorageInputPaths", "sharedStorageOutputPaths", "sharedStoragePathRewriteFrom", "sharedStoragePathRewriteTo", "sharedStoragePathRewrites");
        JsonSerializer.Serialize(JsonSerializer.Deserialize<ClusterConfig>(text, Cluster), Cluster).Should().Be(text, "LoadConfig → SaveConfig writes the same file");

        config.AcceptPlaybackChunks = true;
        config.PlaybackEncoder = "software";
        config.PlaybackDevices = new() { ["cpu"] = new PlaybackDeviceSetting { MaxConcurrency = 2 } };
        var set = JsonNode.Parse(JsonSerializer.Serialize(config, Cluster))!.AsObject();
        set["acceptPlaybackChunks"]!.GetValue<bool>().Should().BeTrue();
        set["playbackEncoder"]!.GetValue<string>().Should().Be("software");
        set["playbackDevices"]!["cpu"]!["maxConcurrency"]!.GetValue<int>().Should().Be(2);
        set.ContainsKey("effectivePlaybackEncoder").Should().BeFalse();
        var back = JsonSerializer.Deserialize<ClusterConfig>(set.ToJsonString(), Cluster)!;
        (back.AcceptPlaybackChunks, back.PlaybackEncoder, back.PlaybackDevices!["cpu"].MaxConcurrency).Should().Be((true, "software", (int?)2));

        config.AcceptPlaybackChunks = false;
        config.PlaybackEncoder = null;
        config.PlaybackDevices = null;
        JsonSerializer.Serialize(config, Cluster).Should().Be(text, "switching it off again writes the original file");
    }

    private static WorkerCapabilities SampleCapabilities(NodePlaybackCapabilities? playback) => new()
    {
        AdvancedVideoProtocolVersion = 1, GpuVendor = "apple", SupportedEncoders = ["libx264", "hevc_videotoolbox"], OsPlatform = "macOS",
        AvailableDiskSpaceBytes = 123_456_789, CanAcceptJobs = true, SupportsMusic = true,
        Devices = [new HardwareDevice { DeviceId = "apple", DisplayName = "Apple VideoToolbox", SupportedCodecs = ["h264", "h265"], Encoders = ["hevc_videotoolbox"] }],
        Playback = playback,
    };

    /// <summary> <see cref="WorkerCapabilities"/> exactly as HEAD (before cluster playback) declares it — an older master or node. </summary>
    private sealed class HeadWorkerCapabilities
    {
        public int AdvancedVideoProtocolVersion { get; set; }
        public string? GpuVendor { get; set; }
        public List<string> SupportedEncoders { get; set; } = new();
        public string OsPlatform { get; set; } = "";
        public long AvailableDiskSpaceBytes { get; set; }
        public bool CanAcceptJobs { get; set; } = true;
        public List<HardwareDevice> Devices { get; set; } = new();
        public bool SupportsMusic { get; set; } = true;

        public static HeadWorkerCapabilities From(WorkerCapabilities c) => new()
        {
            AdvancedVideoProtocolVersion = c.AdvancedVideoProtocolVersion, GpuVendor = c.GpuVendor, SupportedEncoders = c.SupportedEncoders,
            OsPlatform = c.OsPlatform, AvailableDiskSpaceBytes = c.AvailableDiskSpaceBytes, CanAcceptJobs = c.CanAcceptJobs, Devices = c.Devices,
            SupportsMusic = c.SupportsMusic,
        };
    }
}
