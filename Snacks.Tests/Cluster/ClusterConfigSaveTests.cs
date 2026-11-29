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

    private static ClusterAdminController Controller(ClusterServiceShell shell)
        => new(shell.Service, shell.Transcoding, (AutoScanService)RuntimeHelpers.GetUninitializedObject(typeof(AutoScanService)));

    private static bool Succeeded(IActionResult result)
        => JsonNode.Parse(JsonSerializer.Serialize(((JsonResult)result).Value))!["success"]!.GetValue<bool>();
}
