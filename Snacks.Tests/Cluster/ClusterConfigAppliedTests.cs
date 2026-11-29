using System.Reflection;
using System.Runtime.CompilerServices;
using FluentAssertions;
using Snacks.Models;
using Snacks.Services;
using Xunit;

namespace Snacks.Tests.Cluster;

/// <summary>
///     <see cref="ClusterService.ConfigApplied"/> must fire once per <see cref="ClusterService.SaveConfigAndApplyAsync"/>
///     even when the role transition throws, so listeners (the media server's node-role check) re-evaluate
///     the role that is already in effect. The service's full dependency graph is irrelevant to that
///     guarantee, so the test uses an uninitialized instance whose cluster plumbing is missing: the
///     transition fails right after the new configuration is assigned.
/// </summary>
public sealed class ClusterConfigAppliedTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("snacks-cluster-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    [Fact]
    public async Task ConfigApplied_fires_once_with_the_new_role_even_when_the_role_transition_throws()
    {
        var cluster = (ClusterService)RuntimeHelpers.GetUninitializedObject(typeof(ClusterService));
        SetField(cluster, "_config", new ClusterConfig { Enabled = false, Role = "standalone" });
        SetField(cluster, "_configPath", Path.Combine(_dir, "cluster.json"));

        var observed = new List<bool>();
        cluster.ConfigApplied += () => observed.Add(cluster.IsNodeMode);

        var apply = () => cluster.SaveConfigAndApplyAsync(new ClusterConfig { Enabled = true, Role = "node" });

        await apply.Should().ThrowAsync<NullReferenceException>("the uninitialized instance has no discovery service");
        observed.Should().Equal([true], "the role re-check must run once and see the new role");
        File.Exists(Path.Combine(_dir, "cluster.json")).Should().BeTrue("the configuration is saved before the transition");
    }

    [Fact]
    public void A_node_runs_playback_chunks_under_the_settings_its_master_pushed_and_saves_only_its_own()
    {
        var own = new ClusterConfig
        {
            Enabled = true, Role = "node", NodeId = "node-self", SharedSecret = "synthetic-secret", AcceptPlaybackChunks = true,
            PlaybackDevices = new() { ["apple"] = new() { MaxConcurrency = 3, MaxSessions = 6 } },
        };
        using var shell = new ClusterServiceShell(own);
        shell.Service.GetPlaybackConfig().Should().BeSameAs(own, "no master state yet: the node's own settings");

        // The cluster state the node polls from its master (nodeSettings) carries its entry.
        shell.Set("_cachedMasterNodeSettings", new NodeSettingsConfig
        {
            Nodes =
            {
                ["node-self"]  = new NodeSettings { NodeId = "node-self", AcceptPlaybackChunks = false, DeviceSettings = new() { ["apple"] = new() { Streams = 1 } } },
                ["node-other"] = new NodeSettings { NodeId = "node-other", AcceptPlaybackChunks = true },
            },
        });
        var effective = shell.Service.GetPlaybackConfig();

        effective.AcceptPlaybackChunks.Should().BeFalse("the master switched this node off");
        effective.PlaybackDevices!["apple"].MaxConcurrency.Should().Be(1);
        effective.PlaybackDevices["apple"].MaxSessions.Should().Be(6, "unset by the master: the node's own");
        shell.Service.GetPlaybackConfig().Should().BeSameAs(effective, "cached until the config or the master state changes");
        shell.Service.GetConfig().Should().BeSameAs(own, "what the settings page loads and saves stays the node's own");
        own.AcceptPlaybackChunks.Should().BeTrue();

        var master = new ClusterConfig { Enabled = true, Role = "master", NodeId = "node-self", AcceptPlaybackChunks = true };
        shell.Set("_config", master);
        shell.Service.GetPlaybackConfig().Should().BeSameAs(master, "only a node takes playback settings from a master");
    }

    [Fact]
    public void The_master_books_a_nodes_streams_by_its_own_setting_and_never_beyond_what_the_node_runs()
    {
        using var shell = new ClusterServiceShell(new ClusterConfig { Enabled = true, Role = "master", NodeId = "master-self" });
        shell.Nodes["node-n"] = new ClusterNode
        {
            NodeId = "node-n", Role = "node",
            Capabilities = new WorkerCapabilities
            {
                Devices = [new HardwareDevice { DeviceId = "nvidia:0", DefaultConcurrency = 2 }],
                Playback = new NodePlaybackCapabilities { AcceptsChunks = true, Devices = [new NodePlaybackDevice { DeviceId = "nvidia:0", MaxConcurrency = 3 }] },
            },
        };
        int Streams() => (int)shell.Invoke("PlaybackDeviceCapacity", "node-n", "nvidia:0")!;

        Streams().Should().Be(3, "nothing set: what the node advertises");
        var settings = (NodeSettingsConfig)shell.Get("_nodeSettingsConfig")!;
        settings.Nodes["node-n"] = new NodeSettings { NodeId = "node-n", DeviceSettings = new() { ["nvidia:0"] = new() { Streams = 1 } } };
        Streams().Should().Be(1, "the master's Streams, before the node has even applied it");
        settings.Nodes["node-n"].DeviceSettings!["nvidia:0"].Streams = 5;
        Streams().Should().Be(3, "never above what the node runs now");
        settings.Nodes["node-n"].AcceptPlaybackChunks = false;
        Streams().Should().Be(0, "switched off by the master: no chunk is booked there");
    }

    private static void SetField(object target, string name, object value)
        => typeof(ClusterService).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(target, value);
}
