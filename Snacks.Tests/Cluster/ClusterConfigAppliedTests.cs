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

    private static void SetField(object target, string name, object value)
        => typeof(ClusterService).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(target, value);
}
