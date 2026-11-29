using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc;
using Snacks.Controllers;
using Snacks.Models;
using Snacks.Services;
using Xunit;

namespace Snacks.Tests.Cluster;

/// <summary>
///     <c>POST /api/cluster-admin/config</c> keeps this instance's identity unless the body names a new
///     one. Every new <see cref="ClusterConfig"/> mints a GUID, so a body without <c>nodeId</c> (the documented API recipe, any
///     script) used to give the instance a fresh identity on every save — and the self entry under the old identity stayed in
///     the node list as a ghost at this machine's own address, listed on the dashboard and probed by every heartbeat. The
///     self entry now follows the identity and the role.
/// </summary>
[Collection("EnvConfigOverrides")]
public sealed class ClusterConfigSaveTests
{
    /// <summary> The request options the app configures (Program.cs): camelCase, case-insensitive. </summary>
    private static readonly JsonSerializerOptions Mvc = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, PropertyNameCaseInsensitive = true };

    [Theory]
    [InlineData("""{ "enabled": false, "role": "standalone", "nodeName": "synthetic-host", "useHttps": true }""")]
    [InlineData("""{ "enabled": false, "role": "standalone", "nodeId": "" }""")]
    [InlineData("""{ "enabled": false, "role": "standalone", "nodeId": "   " }""")]
    [InlineData("""{ "enabled": false, "role": "standalone", "nodeId": null }""")]
    public async Task A_save_without_a_nodeId_or_with_a_blank_one_keeps_this_instances_identity_and_its_one_self_entry(string body)
    {
        using var shell = new ClusterServiceShell(new ClusterConfig { Role = "standalone", NodeId = "boot-id", NodeName = "synthetic-host" });
        shell.Invoke("UpdateLocalSelfNode");
        shell.Nodes.Keys.Should().Equal("boot-id");

        var result = await Controller(shell).SaveConfig(JsonSerializer.Deserialize<ClusterConfig>(body, Mvc)!);

        Succeeded(result).Should().BeTrue();
        shell.Service.GetConfig().NodeId.Should().Be("boot-id", "the body did not name an identity");
        JsonNode.Parse(File.ReadAllText(shell.ConfigPath))!["nodeId"]!.GetValue<string>().Should().Be("boot-id");
        shell.Nodes.Keys.Should().Equal(["boot-id"], "no ghost self entry under a minted identity");
    }

    [Fact]
    public async Task A_save_that_names_a_new_nodeId_takes_it_and_drops_the_self_entry_of_the_old_one()
    {
        using var shell = new ClusterServiceShell(new ClusterConfig { Role = "standalone", NodeId = "boot-id", NodeName = "synthetic-host" });
        shell.Invoke("UpdateLocalSelfNode");
        shell.Nodes["remote-node"] = new ClusterNode { NodeId = "remote-node", Hostname = "synthetic-node", Role = "node" };

        var result = await Controller(shell).SaveConfig(JsonSerializer.Deserialize<ClusterConfig>("""{ "role": "standalone", "nodeId": "renamed-id" }""", Mvc)!);

        Succeeded(result).Should().BeTrue();
        shell.Service.GetConfig().NodeId.Should().Be("renamed-id");
        shell.Nodes.Keys.Should().BeEquivalentTo(["renamed-id", "remote-node"], "the old identity's self entry is gone; other nodes stay");
    }

    [Fact]
    public void A_worker_keeps_no_self_entry_and_other_nodes_stay()
    {
        using var shell = new ClusterServiceShell(new ClusterConfig { Role = "master", Enabled = true, NodeId = "boot-id", NodeName = "synthetic-host" });
        shell.Invoke("UpdateLocalSelfNode");
        shell.Nodes["master-node"] = new ClusterNode { NodeId = "master-node", Hostname = "synthetic-master", Role = "master" };

        shell.Set("_config", new ClusterConfig { Role = "node", Enabled = true, NodeId = "boot-id", NodeName = "synthetic-host" });
        shell.Invoke("ReplaceLocalSelfNode", "boot-id");

        shell.Nodes.Keys.Should().Equal(["master-node"], "a node never lists itself; its former master-role entry would be counted as a second master");
    }

    /******************************************************************
     *  Node settings: the Hardware Devices dialog and the Scheduling panel
     ******************************************************************/

    /// <summary> What the Hardware Devices dialog posts for a node (only the members it shows). </summary>
    private const string HardwareSave = """
        { "nodeId": "node-n", "only4K": null, "exclude4K": null, "encodingOverrides": null,
          "deviceSettings": { "nvidia:0": { "enabled": true, "maxConcurrency": 3, "maxEncodes": 4, "streams": 1 } },
          "acceptPlaybackChunks": true }
        """;

    /// <summary> What the Scheduling panel posts (the schedule only). </summary>
    private const string ScheduleSave = """{ "nodeId": "node-n", "schedule": [ { "Days": [1, 2], "Start": "22:00", "End": "06:00" } ] }""";

    private static IActionResult PostNodeSettings(ClusterAdminController controller, string body)
    {
        using var document = JsonDocument.Parse(body);
        return controller.SaveNodeSettings(JsonSerializer.Deserialize<NodeSettings>(body, Mvc)!, ClusterAdminController.SentMembers(document.RootElement));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void The_hardware_dialog_and_the_schedule_panel_never_undo_each_others_node_settings(bool hardwareFirst)
    {
        using var shell = new ClusterServiceShell(new ClusterConfig { Role = "standalone", NodeId = "master-1" });
        shell.Service.SaveNodeSettings(new NodeSettings { NodeId = "node-n", DisplayName = "Big box", DisableSharedStorage = true });
        var controller = Controller(shell);

        foreach (var body in hardwareFirst ? new[] { HardwareSave, ScheduleSave } : [ScheduleSave, HardwareSave])
            PostNodeSettings(controller, body).Should().BeOfType<JsonResult>();

        var stored = shell.Service.GetNodeSettings("node-n")!;
        stored.DisplayName.Should().Be("Big box");
        stored.DisableSharedStorage.Should().BeTrue();
        stored.AcceptPlaybackChunks.Should().BeTrue();
        var device = stored.DeviceSettings!["nvidia:0"];
        (device.MaxConcurrency, device.MaxEncodes, device.Streams).Should().Be((3, 4, 1), "Library jobs, Max encodes and Streams survive a schedule save");
        stored.Schedule.Should().ContainSingle().Which.Start.Should().Be("22:00", "and the schedule survives a hardware save");
    }

    /// <summary> What the Hardware Devices dialog's Reset to Defaults posts for a node (override-dialog.js resetPayload). </summary>
    private const string HardwareReset = """
        { "nodeId": "node-n", "deviceSettings": null, "only4K": null, "exclude4K": null, "encodingOverrides": null, "acceptPlaybackChunks": null }
        """;

    [Fact]
    public void Reset_to_defaults_in_the_hardware_dialog_clears_only_what_the_dialog_shows()
    {
        using var shell = new ClusterServiceShell(new ClusterConfig { Role = "standalone", NodeId = "master-1" });
        shell.Service.SaveNodeSettings(new NodeSettings { NodeId = "node-n", DisplayName = "Big box", DisableSharedStorage = true });
        var controller = Controller(shell);
        PostNodeSettings(controller, ScheduleSave).Should().BeOfType<JsonResult>();
        PostNodeSettings(controller, HardwareSave).Should().BeOfType<JsonResult>();
        PostNodeSettings(controller, """{ "nodeId": "node-n", "only4K": true, "encodingOverrides": { "videoCodec": "hevc" } }""").Should().BeOfType<JsonResult>();

        PostNodeSettings(controller, HardwareReset).Should().BeOfType<JsonResult>();

        var stored = shell.Service.GetNodeSettings("node-n")!;
        stored.DeviceSettings.Should().BeNull("every device's Max encodes, Library jobs, Streams and switch are back to their defaults");
        stored.AcceptPlaybackChunks.Should().BeNull("the node's own setting applies again");
        stored.Only4K.Should().BeNull();
        stored.EncodingOverrides.Should().BeNull();
        stored.Schedule.Should().ContainSingle("the schedule is not the dialog's to reset");
        stored.DisplayName.Should().Be("Big box");
        stored.DisableSharedStorage.Should().BeTrue();
    }

    [Fact]
    public async Task The_endpoint_reads_which_members_the_body_named_after_binding_and_refuses_a_body_it_cannot_read()
    {
        using var shell = new ClusterServiceShell(new ClusterConfig { Role = "standalone", NodeId = "master-1" });
        shell.Service.SaveNodeSettings(new NodeSettings
        {
            NodeId = "node-n", AcceptPlaybackChunks = true,
            DeviceSettings = new() { ["nvidia:0"] = new DeviceConcurrencySetting { MaxConcurrency = 3, MaxEncodes = 4, Streams = 1 } },
        });

        // As MVC leaves it: the [BufferBody] filter made the body seekable and model binding read it to the end.
        static Microsoft.AspNetCore.Http.DefaultHttpContext Request(string body, bool seekable = true)
        {
            var bytes = System.Text.Encoding.UTF8.GetBytes(body);
            System.IO.Stream stream = seekable ? new MemoryStream(bytes) : new NonSeekableStream(bytes);
            if (seekable) stream.Position = stream.Length;
            var context = new Microsoft.AspNetCore.Http.DefaultHttpContext();
            context.Request.Body = stream;
            return context;
        }
        var controller = Controller(shell);

        controller.ControllerContext = new ControllerContext { HttpContext = Request(ScheduleSave) };
        (await controller.SaveNodeSettings(JsonSerializer.Deserialize<NodeSettings>(ScheduleSave, Mvc)!)).Should().BeOfType<JsonResult>();
        var stored = shell.Service.GetNodeSettings("node-n")!;
        stored.Schedule.Should().ContainSingle();
        stored.AcceptPlaybackChunks.Should().BeTrue();
        stored.DeviceSettings!["nvidia:0"].Streams.Should().Be(1, "the schedule-only body changed only the schedule");

        controller.ControllerContext = new ControllerContext { HttpContext = Request("""{ "nodeId": "node-n" }""", seekable: false) };
        (await controller.SaveNodeSettings(new NodeSettings { NodeId = "node-n" })).Should().BeOfType<BadRequestObjectResult>(
            "without the member list a save would replace the whole entry");
        shell.Service.GetNodeSettings("node-n")!.DeviceSettings.Should().NotBeNull();
    }

    private sealed class NonSeekableStream(byte[] bytes) : MemoryStream(bytes)
    {
        public override bool CanSeek => false;
    }

    [Fact]
    public void A_node_settings_save_clears_a_member_it_sends_as_null_and_checks_the_merged_4k_rules()
    {
        using var shell = new ClusterServiceShell(new ClusterConfig { Role = "standalone", NodeId = "master-1" });
        shell.Service.SaveNodeSettings(new NodeSettings { NodeId = "node-n", Only4K = true, AcceptPlaybackChunks = false, DisplayName = "Big box" });
        var controller = Controller(shell);

        PostNodeSettings(controller, """{ "nodeId": "node-n", "exclude4K": true }""").Should().BeOfType<BadRequestObjectResult>("Only4K is still stored");
        PostNodeSettings(controller, """{ "nodeId": "node-n", "only4K": null, "acceptPlaybackChunks": null }""").Should().BeOfType<JsonResult>();
        var stored = shell.Service.GetNodeSettings("node-n")!;
        stored.Only4K.Should().BeNull();
        stored.AcceptPlaybackChunks.Should().BeNull("null hands the switch back to the node's own setting");
        stored.DisplayName.Should().Be("Big box");

        PostNodeSettings(controller, """{ "nodeId": "node-n", "deviceSettings": { "cpu": { "maxConcurrency": 1, "maxEncodes": 2, "streams": 3 } } }""")
            .Should().BeOfType<BadRequestObjectResult>("Streams can't be more than Max encodes");
    }

    private static ClusterAdminController Controller(ClusterServiceShell shell)
        => new(shell.Service, shell.Transcoding, (AutoScanService)RuntimeHelpers.GetUninitializedObject(typeof(AutoScanService)));

    private static bool Succeeded(IActionResult result)
        => JsonNode.Parse(JsonSerializer.Serialize(((JsonResult)result).Value))!["success"]!.GetValue<bool>();
}
