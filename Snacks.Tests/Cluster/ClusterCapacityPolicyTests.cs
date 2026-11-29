using FluentAssertions;
using Snacks.Models;
using Snacks.Services;
using Snacks.Services.Hardware;
using Xunit;

namespace Snacks.Tests.Cluster;

public sealed class ClusterCapacityPolicyTests
{
    [Fact]
    public void CpuCapacity_IsAlwaysOne()
    {
        var cpu = new HardwareDevice { DeviceId = "cpu", DefaultConcurrency = 12 };
        var settings = Settings("cpu", enabled: true, maxConcurrency: 8);

        ClusterCapacityPolicy.EffectiveDeviceCapacity(cpu, settings, false, null)
            .Should().Be(1);
    }

    [Fact]
    public void DeviceOverride_CanDisableOrCapADevice()
    {
        var gpu = new HardwareDevice { DeviceId = "nvidia", DefaultConcurrency = 4 };
        var settings = Settings("nvidia", enabled: false, maxConcurrency: 2);

        ClusterCapacityPolicy.IsDeviceEnabled(settings, gpu.DeviceId).Should().BeFalse();
        ClusterCapacityPolicy.EffectiveDeviceCapacity(gpu, settings, false, null)
            .Should().Be(2);
    }

    [Fact]
    public void MasterMusicLimit_DoesNotLeakToWorkers()
    {
        var music = new HardwareDevice { DeviceId = "music", DefaultConcurrency = 3 };

        ClusterCapacityPolicy.EffectiveDeviceCapacity(music, null, true, 0)
            .Should().Be(0);
        ClusterCapacityPolicy.EffectiveDeviceCapacity(music, null, false, 0)
            .Should().Be(3);
    }

    [Fact]
    public void HasFreeSlot_UsesCapacityAndCurrentUsage()
    {
        var devices = new[]
        {
            new HardwareDevice { DeviceId = "nvidia", DefaultConcurrency = 2 },
            new HardwareDevice { DeviceId = "intel", DefaultConcurrency = 1 },
        };
        var used = new Dictionary<string, int> { ["nvidia"] = 2, ["intel"] = 0 };

        ClusterCapacityPolicy.HasFreeSlot(
                devices,
                settings: null,
                isMaster: false,
                masterMusicConcurrency: null,
                deviceId => used[deviceId])
            .Should().BeTrue();
    }

    [Theory]
    [InlineData(NodeStatus.Online, true)]
    [InlineData(NodeStatus.Busy, true)]
    [InlineData(NodeStatus.Uploading, true)]
    [InlineData(NodeStatus.Downloading, true)]
    [InlineData(NodeStatus.Offline, false)]
    public void DispatchableStates_AreExplicit(NodeStatus status, bool expected)
    {
        ClusterCapacityPolicy.IsDispatchableStatus(status).Should().Be(expected);
    }

    /// <summary>
    ///     A setting saved before cards existed (keyed by vendor) applies to every card of that vendor; a card's own entry
    ///     wins over it; the NVIDIA session default follows the vendor.
    /// </summary>
    [Fact]
    public void Vendor_settings_cover_cards_until_a_card_has_its_own()
    {
        var settings = Settings("nvidia", enabled: true, maxConcurrency: 3);
        settings.DeviceSettings!["nvidia:1"] = new DeviceConcurrencySetting { Enabled = false };

        ClusterCapacityPolicy.EffectiveDeviceCapacity(new HardwareDevice { DeviceId = "nvidia:0", DefaultConcurrency = 1 }, settings, false, null)
            .Should().Be(3);
        ClusterCapacityPolicy.IsDeviceEnabled(settings, "nvidia:0").Should().BeTrue();
        ClusterCapacityPolicy.IsDeviceEnabled(settings, "nvidia:1").Should().BeFalse();
        ClusterCapacityPolicy.IsDeviceEnabled(settings, "intel:00:02.0").Should().BeTrue();

        var playback = new Dictionary<string, PlaybackDeviceSetting> { ["intel"] = new() { MaxConcurrency = 2, MaxSessions = 4 } };
        ClusterCapacityPolicy.PlaybackDeviceCapacity(new HardwareDevice { DeviceId = "intel:00:02.0" }, playback).Should().Be(2);
        ClusterCapacityPolicy.PlaybackSessionLimit(playback, "intel:03:00.0").Should().Be(4);
        ClusterCapacityPolicy.PlaybackSessionLimit(null, "nvidia:1").Should().Be(ClusterCapacityPolicy.DefaultNvidiaSessionLimit);
        ClusterCapacityPolicy.PlaybackSessionLimit(null, "intel:00:02.0").Should().BeNull();
    }

    private static HardwareDevice Card(string id, int concurrency = 1, params string[] codecs) => new()
    {
        DeviceId = id,
        Vendor = HardwareCards.VendorOf(id),
        DisplayName = HardwareCards.VendorOf(id).ToUpperInvariant(),
        SupportedCodecs = codecs.Length > 0 ? codecs.ToList() : ["h264", "h265"],
        Encoders = (codecs.Length > 0 ? codecs : ["h264", "h265"]).Select(c => (c == "h265" ? "hevc" : c) + "_x").ToList(),
        DefaultConcurrency = concurrency,
        IsHardware = true,
    };

    /// <summary>
    ///     A worker maps the device a master named: its own card when it has it; a vendor id (an older master) or a card it
    ///     no longer has to the card of that vendor with the most free slots that can encode the job; nothing otherwise.
    /// </summary>
    [Fact]
    public void Worker_maps_vendor_ids_to_a_free_capable_card()
    {
        var igpu = Card("intel:00:02.0");
        var arc  = Card("intel:03:00.0", 1, "h264", "h265", "av1");
        var cpu  = new HardwareDevice { DeviceId = "cpu", SupportedCodecs = ["h264", "h265", "av1"], IsHardware = true };
        var devices = new List<HardwareDevice> { igpu, arc, cpu };
        var free = new Dictionary<string, int> { ["intel:00:02.0"] = 0, ["intel:03:00.0"] = 1 };

        var exact = HardwareCards.ResolveWorkerCard("intel:00:02.0", devices, "h265", null, d => free[d.DeviceId])!;
        exact.Card.Should().BeSameAs(igpu);
        exact.Exact.Should().BeTrue();

        var mapped = HardwareCards.ResolveWorkerCard("intel", devices, "h265", null, d => free[d.DeviceId])!;
        mapped.Card.Should().BeSameAs(arc, "the card with a free slot takes it");
        mapped.Exact.Should().BeFalse();
        mapped.Candidates.Should().Be(2);

        HardwareCards.ResolveWorkerCard("intel", devices, "av1", null, _ => 5)!.Card.Should().BeSameAs(arc, "only that card encodes AV1");
        HardwareCards.ResolveWorkerCard("intel:04:00.0", devices, "h264", null, _ => 0)!.Card.Should().BeSameAs(igpu, "ties go to detection order");
        HardwareCards.ResolveWorkerCard("cpu", devices, "h264", null, _ => 0)!.Card.Should().BeSameAs(cpu);
        HardwareCards.ResolveWorkerCard("nvidia", devices, "h264", null, _ => 1).Should().BeNull();
        HardwareCards.ResolveWorkerCard("intel", devices, "h264", "h264_qsv", _ => 1).Should().BeNull("no card lists the pinned encoder");
        HardwareCards.ResolveWorkerCard("intel", devices, "h264", null, _ => throw new InvalidOperationException()).Should().NotBeNull();
    }

    /// <summary>
    ///     Older masters get one device per vendor: the cards folded together (codec and encoder union, summed slots), and
    ///     a single-card host's entry carries exactly the fields it always did.
    /// </summary>
    [Fact]
    public void Legacy_device_list_folds_cards_per_vendor()
    {
        var a = Card("intel:00:02.0");
        a.DevicePath = "/dev/dri/renderD128";
        a.Model = "Intel GPU 8086:4680";
        var b = Card("intel:03:00.0", 2, "h264", "h265", "av1");
        var gpu = Card("nvidia:0");
        var cpu = new HardwareDevice { DeviceId = "cpu", DisplayName = "CPU", SupportedCodecs = ["h264"], Encoders = ["libx264"], IsHardware = true };

        var legacy = HardwareCards.LegacyVendorDevices([a, b, gpu, cpu]);

        legacy.Select(d => d.DeviceId).Should().Equal("intel", "nvidia", "cpu");
        legacy[0].DefaultConcurrency.Should().Be(3);
        legacy[0].SupportedCodecs.Should().Equal("h264", "h265", "av1");
        legacy[0].DevicePath.Should().Be("/dev/dri/renderD128");
        legacy.Should().AllSatisfy(d =>
        {
            d.Vendor.Should().BeNull();
            d.Model.Should().BeNull();
            d.Api.Should().BeNull();
        });
    }

    /// <summary>
    ///     On the wire a worker sends both lists; a master of this build reads the cards as its device list, a payload
    ///     without cards (an older worker) reads as before, and the per-vendor entries carry only the members older builds
    ///     know.
    /// </summary>
    [Fact]
    public void Masters_read_cards_when_sent_and_vendor_devices_otherwise()
    {
        var options = new System.Text.Json.JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            PropertyNamingPolicy        = System.Text.Json.JsonNamingPolicy.CamelCase,
        };
        var cpu = new HardwareDevice { DeviceId = "cpu", DisplayName = "CPU", SupportedCodecs = ["h264"], Encoders = ["libx264"], IsHardware = true };
        var cards = new List<HardwareDevice> { Card("nvidia:0"), Card("nvidia:1"), cpu };
        cards[0].Model = "NVIDIA GeForce RTX 3080";
        var sent = new WorkerCapabilities { Devices = HardwareCards.LegacyVendorDevices(cards), Cards = cards };

        var read = System.Text.Json.JsonSerializer.Deserialize<WorkerCapabilities>(System.Text.Json.JsonSerializer.Serialize(sent, options), options)!;
        read.Devices.Select(d => d.DeviceId).Should().Equal("nvidia:0", "nvidia:1", "cpu");
        read.Devices[0].Model.Should().Be("NVIDIA GeForce RTX 3080");

        var older = System.Text.Json.JsonSerializer.Deserialize<WorkerCapabilities>(
            """{"devices":[{"deviceId":"nvidia","supportedCodecs":["h265"],"defaultConcurrency":1,"isHardware":true}]}""", options)!;
        older.Devices.Single().DeviceId.Should().Be("nvidia");
        older.Cards.Should().BeNull();

        using var legacy = System.Text.Json.JsonDocument.Parse(System.Text.Json.JsonSerializer.Serialize(sent.Devices[0], options));
        legacy.RootElement.EnumerateObject().Select(p => p.Name).Should().BeEquivalentTo(
            "deviceId", "displayName", "supportedCodecs", "encoders", "defaultConcurrency", "isHardware", "devicePath");
        System.Text.Json.JsonSerializer.Serialize(new WorkerCapabilities(), options).Should().NotContain("\"cards\"");
    }

    /******************************************************************
     *  Master-set playback limits (Hardware Devices dialog)
     ******************************************************************/

    [Fact]
    public void The_masters_streams_bound_what_it_books_and_never_exceed_a_nodes_advertisement_or_max_encodes()
    {
        var master = new NodeSettings
        {
            DeviceSettings = new()
            {
                ["nvidia:0"] = new() { Streams = 5 },
                ["apple"]    = new() { Streams = 1, MaxEncodes = 4 },
                ["intel"]    = new() { MaxEncodes = 2 },
            },
        };
        ClusterCapacityPolicy.MasterPlaybackCapacity(master, "nvidia:0", fallback: 3, remote: true).Should().Be(3, "a node that has not applied 5 yet still runs 3");
        ClusterCapacityPolicy.MasterPlaybackCapacity(master, "nvidia:0", fallback: 6, remote: true).Should().Be(5);
        ClusterCapacityPolicy.MasterPlaybackCapacity(master, "nvidia:0", fallback: 3, remote: false).Should().Be(5, "this host takes its own setting");
        ClusterCapacityPolicy.MasterPlaybackCapacity(master, "apple", fallback: 3, remote: false).Should().Be(1);
        ClusterCapacityPolicy.MasterPlaybackCapacity(master, "intel:00:02.0", fallback: 3, remote: true).Should().Be(2, "a card inherits its vendor's Max encodes");
        ClusterCapacityPolicy.MasterPlaybackCapacity(null, "cpu", fallback: 1, remote: true).Should().Be(1, "nothing set: the node's own");
        ClusterCapacityPolicy.MasterPlaybackCapacity(new NodeSettings { AcceptPlaybackChunks = false }, "cpu", fallback: 1, remote: true)
            .Should().Be(0, "the master switched the node's playback chunks off");
        ClusterCapacityPolicy.MasterMaxEncodes(master, "apple").Should().Be(4);
        ClusterCapacityPolicy.MasterMaxEncodes(master, "cpu").Should().BeNull();
    }

    [Fact]
    public void A_nodes_own_playback_settings_are_kept_until_the_master_sets_its_own()
    {
        var local = new ClusterConfig
        {
            Role = "node", AcceptPlaybackChunks = true,
            PlaybackDevices = new() { ["nvidia"] = new() { MaxConcurrency = 4, MaxSessions = 8 }, ["cpu"] = new() { MaxConcurrency = 2 } },
        };
        ClusterCapacityPolicy.OverlayMasterPlayback(local, null).Should().BeSameAs(local, "an older master, or one that set nothing");
        ClusterCapacityPolicy.OverlayMasterPlayback(local, new NodeSettings { DeviceSettings = new() { ["nvidia"] = new() { MaxConcurrency = 3 } } })
            .Should().BeSameAs(local, "library jobs alone change nothing on the node");

        var master = new NodeSettings
        {
            AcceptPlaybackChunks = false,
            DeviceSettings = new() { ["nvidia:0"] = new() { Streams = 2 }, ["cpu"] = new() { MaxEncodes = 2 } },
        };
        var effective = ClusterCapacityPolicy.OverlayMasterPlayback(local, master);

        effective.Should().NotBeSameAs(local);
        effective.AcceptPlaybackChunks.Should().BeFalse("the master's switch wins");
        effective.PlaybackDevices!["nvidia:0"].MaxConcurrency.Should().Be(2);
        effective.PlaybackDevices["nvidia:0"].MaxSessions.Should().Be(8, "a field the master left unset keeps the node's own (its vendor entry)");
        effective.PlaybackDevices["nvidia"].MaxConcurrency.Should().Be(4, "other cards keep the node's own");
        effective.PlaybackDevices["cpu"].MaxConcurrency.Should().Be(2);
        effective.PlaybackDevices["cpu"].MaxSessions.Should().Be(2);
        local.AcceptPlaybackChunks.Should().BeTrue("cluster.json keeps the node's own values");
        local.PlaybackDevices["cpu"].MaxSessions.Should().BeNull();
        effective.Role.Should().Be("node");

        ClusterCapacityPolicy.OverlayMasterPlayback(new ClusterConfig { Role = "node" }, new NodeSettings { AcceptPlaybackChunks = true })
            .AcceptPlaybackChunks.Should().BeTrue("the master can switch a node on");
    }

    [Theory]
    [InlineData(2, 3, 3, null)]
    [InlineData(3, 3, 3, null)]
    [InlineData(4, 3, 3, "Library jobs can't be more than Max encodes")]
    [InlineData(2, 4, 3, "Streams can't be more than Max encodes")]
    [InlineData(2, 3, 0, "Max encodes must be 1–64")]
    [InlineData(2, 3, 65, "Max encodes must be 1–64")]
    [InlineData(2, 33, 64, "Streams must be 0–32")]
    [InlineData(17, 3, 64, "Library jobs must be 0–16")]
    [InlineData(5, 7, null, null)]
    public void Library_jobs_and_streams_must_fit_in_max_encodes(int library, int streams, int? maxEncodes, string? error)
    {
        var settings = new Dictionary<string, DeviceConcurrencySetting>
        {
            ["nvidia:0"] = new() { MaxConcurrency = library, Streams = streams, MaxEncodes = maxEncodes },
        };
        var result = ClusterCapacityPolicy.ValidateDeviceSettings(settings);
        if (error == null) result.Should().BeNull();
        else result.Should().Contain(error).And.StartWith("nvidia:0");
    }

    [Fact]
    public void Master_playback_settings_are_optional_on_the_wire_and_older_nodes_read_them_safely()
    {
        var options = new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web);
        var unset = System.Text.Json.JsonSerializer.Serialize(new NodeSettingsConfig
        {
            Nodes = { ["n1"] = new NodeSettings { NodeId = "n1", DeviceSettings = new() { ["apple"] = new() { MaxConcurrency = 2 } } } },
        }, options);
        unset.Should().NotContain("acceptPlaybackChunks").And.NotContain("maxEncodes").And.NotContain("streams",
            "a master that sets nothing sends exactly what it sent before");

        var json = "{\"nodes\":{\"n1\":{\"nodeId\":\"n1\",\"acceptPlaybackChunks\":true,\"futureSwitch\":1,"
                 + "\"deviceSettings\":{\"apple\":{\"enabled\":true,\"maxConcurrency\":2,\"maxEncodes\":3,\"streams\":1,\"futureNumber\":9}}}}}";
        var read = System.Text.Json.JsonSerializer.Deserialize<NodeSettingsConfig>(json, options)!;
        read.Nodes["n1"].AcceptPlaybackChunks.Should().BeTrue();
        read.Nodes["n1"].DeviceSettings!["apple"].MaxEncodes.Should().Be(3);
        read.Nodes["n1"].DeviceSettings!["apple"].Streams.Should().Be(1, "and fields newer than this build are ignored, never thrown on");
    }

    private static NodeSettings Settings(string id, bool enabled, int? maxConcurrency) =>
        new()
        {
            DeviceSettings = new Dictionary<string, DeviceConcurrencySetting>
            {
                [id] = new() { Enabled = enabled, MaxConcurrency = maxConcurrency },
            },
        };
}
