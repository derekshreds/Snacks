using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Snacks.Controllers;
using Snacks.Models;
using Snacks.Services;
using Snacks.Services.Cluster;
using Xunit;

namespace Snacks.Tests.Cluster;

/// <summary>
///     The transcoder's cluster dashboard shows the media server's playback-chunk slots per node beside — never inside —
///     the batch numbers. <c>GET /api/cluster-admin/status</c> carries a trailing <c>playbackSlots</c> member only while the
///     master's media server books playback slots; otherwise (always on a transcoder-only install) the response object is the
///     very one it was, so its bytes are unchanged.
/// </summary>
public sealed class PlaybackSlotDashboardTests
{
    /// <summary> The response options the app configures (Program.cs: camelCase, indented, case-insensitive). </summary>
    private static readonly JsonSerializerOptions Mvc = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase, PropertyNameCaseInsensitive = true, WriteIndented = true,
    };

    /// <summary> A status shaped like the controller's (members in its order, a nested node list and capabilities). </summary>
    private static object Status() => new
    {
        enabled = true, role = "master", nodeName = "master-host", nodeId = "master-1", selfVersion = "3.0.0", localEncodingEnabled = true,
        selfCapabilities = new WorkerCapabilities { GpuVendor = "apple", OsPlatform = "macOS" },
        selfOffSchedule = false, localActiveJobs = new List<ActiveJobInfo> { new() { JobId = "job-1", DeviceId = "apple", FileName = "a.mkv", Progress = 40 } },
        localCompletedJobs = 3, localFailedJobs = 0, nodeCount = 2,
        nodes = new List<ClusterNode> { new() { NodeId = "node-1", Hostname = "node-host", Role = "node" } },
    };

    private static List<NodePlaybackSlotUsage> Usage() =>
    [
        new() { NodeId = "master-1", Used = 1, Capacity = 2, State = "ready", Devices = [new() { DeviceId = "apple", Used = 1, Capacity = 2 }] },
        new() { NodeId = "node-1", Used = 0, Capacity = 4, State = "testing", Devices = [new() { DeviceId = "apple", Used = 0, Capacity = 3 }, new() { DeviceId = "cpu", Used = 0, Capacity = 1 }] },
    ];

    [Fact]
    public void Without_playback_slots_the_status_is_the_same_object_so_its_json_is_unchanged()
    {
        var status = Status();
        var result = ClusterAdminController.WithPlaybackSlots(status, null, Mvc);
        result.Should().BeSameAs(status, "a transcoder-only install answers exactly what it always did");
        JsonSerializer.Serialize(result, result.GetType(), Mvc).Should().Be(JsonSerializer.Serialize(status, Mvc));
        JsonSerializer.Serialize(result, result.GetType(), Mvc).Should().NotContain("playback", "nothing about playback without the media server");
    }

    [Fact]
    public void With_playback_slots_every_status_member_is_byte_identical_and_the_slots_trail_it()
    {
        var status = Status();
        var plain = JsonNode.Parse(JsonSerializer.Serialize(status, Mvc))!.AsObject();
        var result = ClusterAdminController.WithPlaybackSlots(status, Usage(), Mvc);
        var json = JsonNode.Parse(JsonSerializer.Serialize(result, result.GetType(), Mvc))!.AsObject();

        json.Select(p => p.Key).Should().Equal(plain.Select(p => p.Key).Append("playbackSlots"), "the batch members keep their order; the playback member is last");
        foreach (var (key, value) in plain)
            json[key]!.ToJsonString().Should().Be(value!.ToJsonString(), $"'{key}' is unchanged (batch numbers stay batch numbers)");

        var slots = json["playbackSlots"]!.AsArray();
        slots.Should().HaveCount(2);
        slots[0]!.AsObject().Select(p => p.Key).Should().Equal("nodeId", "used", "capacity", "state", "devices");
        slots[1]!["state"]!.GetValue<string>().Should().Be("testing");
        slots[1]!["devices"]!.AsArray().Select(d => d!["deviceId"]!.GetValue<string>()).Should().Equal("apple", "cpu");
        slots[0]!["devices"]![0]!.AsObject().Select(p => p.Key).Should().Equal("deviceId", "used", "capacity");
    }

    [Fact]
    public void The_cluster_service_reads_the_slots_only_from_the_media_servers_holder_and_never_throws()
    {
        var cluster = (ClusterService)RuntimeHelpers.GetUninitializedObject(typeof(ClusterService));
        cluster.GetPlaybackSlotUsage().Should().BeNull("an instance without the playback holder (tests, older hosts)");

        var holder = new ClusterPlaybackAdvertisement();
        Set(cluster, "_playbackAdvertisement", holder);
        cluster.GetPlaybackSlotUsage().Should().BeNull("the media server never ran here: nobody set the delegate");

        var usage = Usage();
        holder.SlotUsage = () => usage;
        cluster.GetPlaybackSlotUsage().Should().BeSameAs(usage);

        holder.SlotUsage = () => null;
        cluster.GetPlaybackSlotUsage().Should().BeNull("the media server is off");

        holder.SlotUsage = () => throw new InvalidOperationException("synthetic");
        cluster.GetPlaybackSlotUsage().Should().BeNull("a failing producer never breaks the dashboard");
    }

    [Fact]
    public void The_slots_are_never_part_of_the_capabilities_a_node_or_master_sends()
    {
        var holder = new ClusterPlaybackAdvertisement { SlotUsage = Usage };
        var json = JsonSerializer.Serialize(new WorkerCapabilities { Playback = holder.Current }, Mvc);
        json.Should().NotContain("playbackSlots").And.NotContain("\"used\"", "the dashboard view is the master's own, not a heartbeat member");
    }

    private static void Set(object target, string field, object? value)
        => typeof(ClusterService).GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(target, value);
}
