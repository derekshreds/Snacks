using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Snacks.MediaServer;
using Snacks.MediaServer.Playback.Engine;
using Snacks.MediaServer.Realtime.Node;
using Snacks.Models;
using Snacks.Services.Cluster;
using Snacks.Services.Slots;
using Xunit;

namespace Snacks.Tests.MediaServer.Realtime;

/// <summary>
///     The node playback gate (role × "accept playback chunks" × cluster secret, independent of the media server switch)
///     and what a closed gate guarantees — no probe, no self-test, no file, no advertisement, routes 404, no <c>mediaserver.db</c>
///     on a node — while an open one self-tests in the background and advertises. Synthetic names only.
/// </summary>
[Collection("EnvConfigOverrides")]
public sealed class NodePlaybackGateTests
{
    /******************************************************************
     *  Gate table
     ******************************************************************/

    public static IEnumerable<object[]> Matrix()
    {
        foreach (var enabled in new[] { true, false })
        foreach (var role in new[] { "standalone", "master", "node", "Node" })
        foreach (var accept in new[] { true, false })
        foreach (var secret in new[] { "", "synthetic-secret" })
            yield return [enabled, role, accept, secret];
    }

    [Theory]
    [MemberData(nameof(Matrix))]
    public void The_gate_opens_only_for_a_cluster_node_or_master_that_accepts_chunks_and_has_a_secret(bool enabled, string role, bool accept, string secret)
    {
        var config = new ClusterConfig { Enabled = enabled, Role = role, AcceptPlaybackChunks = accept, SharedSecret = secret };
        var open = enabled && role is "node" or "master" && accept && secret.Length > 0;
        NodePlaybackGate.Evaluate(config).Should().Be(open);
        (NodePlaybackGate.ClosedReason(config) == null).Should().Be(open);
        NodePlaybackGate.Evaluate(null).Should().BeFalse();
    }

    /******************************************************************
     *  Runtime: closed = nothing at all
     ******************************************************************/

    [Theory]
    [InlineData(false, "node", true, "s")]
    [InlineData(true, "standalone", true, "s")]
    [InlineData(true, "node", false, "s")]
    [InlineData(true, "node", true, "")]
    public async Task A_closed_gate_probes_nothing_writes_nothing_and_advertises_nothing(bool enabled, string role, bool accept, string secret)
    {
        using var work = new TempWorkDir();
        var host = new FakeClusterPlaybackHost(work.Path);
        host.Apply(new ClusterConfig { Enabled = enabled, Role = role, AcceptPlaybackChunks = accept, SharedSecret = secret });
        var probes = 0;
        var runtime = NodePlaybackFakes.Runtime(host, NodePlaybackFakes.Options(NodePlaybackFakes.Software, () => probes++), out var advertisement, out var activity);
        await runtime.StartAsync(default);
        host.Apply(host.Config);                                                     // a save that changes nothing relevant
        await runtime.ProbeCompletion;

        runtime.IsOpen.Should().BeFalse();
        runtime.ProbeRuns.Should().Be(0);
        probes.Should().Be(0, "no ffmpeg probe or self-test while the gate is closed");
        advertisement.Current.Should().BeNull();
        activity.Accepting.Should().BeFalse();
        runtime.Environment.Should().BeNull();
        Directory.Exists(runtime.StateDirectory).Should().BeFalse("nothing is written while the gate is closed");
        Directory.EnumerateFileSystemEntries(work.Path, "*", SearchOption.AllDirectories).Should().BeEmpty();
        await runtime.StopAsync(default);
    }

    [Fact]
    public async Task An_open_gate_self_tests_in_the_background_advertises_and_closing_it_withdraws_everything()
    {
        using var work = new TempWorkDir();
        var host = new FakeClusterPlaybackHost(work.Path);
        var probes = 0;
        var runtime = NodePlaybackFakes.Runtime(host, NodePlaybackFakes.Options(NodePlaybackFakes.Software, () => Interlocked.Increment(ref probes)), out var advertisement, out var activity);
        await runtime.StartAsync(default);
        advertisement.Current.Should().BeNull("standalone at start");

        host.Apply(FakeClusterPlaybackHost.OpenNode());
        runtime.IsOpen.Should().BeTrue();
        activity.Accepting.Should().BeTrue();
        advertisement.Current.Should().NotBeNull("the node advertises at once (testing) …");
        await runtime.ProbeCompletion;
        var advert = advertisement.Current!;
        advert.State.Should().Be(NodePlaybackStates.Ready, "… and its results once the self-tests finished");
        advert.AcceptsChunks.Should().BeTrue();
        advert.Encoders.Should().ContainSingle(e => e.Encoder == "libx264" && e.Usable && e.ForcedIdrReliable && e.InitStable && e.DeviceId == "cpu");
        advert.HwAccels.Should().Equal("videotoolbox");
        runtime.Environment.Should().BeSameAs(NodePlaybackFakes.Software);
        File.Exists(Path.Combine(runtime.StateDirectory, "playback", "encoders.json")).Should().BeTrue("results are cached per build in the node's own file");
        File.Exists(Path.Combine(work.Path, "config", "mediaserver.db")).Should().BeFalse();

        // A save that only changes a device cap republishes without probing again.
        var withCaps = FakeClusterPlaybackHost.OpenNode();
        withCaps.PlaybackDevices = new() { ["cpu"] = new PlaybackDeviceSetting { MaxConcurrency = 2 } };
        host.Apply(withCaps);
        await runtime.ProbeCompletion;
        probes.Should().Be(1);
        advertisement.Current!.Devices.Single(d => d.DeviceId == "cpu").MaxConcurrency.Should().Be(2);
        advertisement.Current.Should().NotBeSameAs(advert, "a published snapshot is never mutated");

        // Turning "accept" off closes the gate: nothing advertised, nothing accepted.
        host.Apply(new ClusterConfig { Enabled = true, Role = "node", SharedSecret = "synthetic-secret", AcceptPlaybackChunks = false });
        runtime.IsOpen.Should().BeFalse();
        advertisement.Current.Should().BeNull();
        activity.Accepting.Should().BeFalse();
        runtime.Environment.Should().BeNull();

        // Reopening reuses the cached results of this build (self-tests are per build) but probes the environment again.
        host.Apply(FakeClusterPlaybackHost.OpenNode());
        await runtime.ProbeCompletion;
        probes.Should().Be(2);
        advertisement.Current!.State.Should().Be(NodePlaybackStates.Ready);
        await runtime.StopAsync(default);
        advertisement.Current.Should().BeNull("stopping the host withdraws the advertisement");
    }

    [Fact]
    public async Task A_nodes_own_status_lists_the_chunks_it_encodes_while_its_gate_is_open_and_nothing_once_it_closes()
    {
        // The node's own panel must not show it idle while it encodes chunks for the master.
        using var work = new TempWorkDir();
        var host = new FakeClusterPlaybackHost(work.Path);
        var runtime = NodePlaybackFakes.Runtime(host, NodePlaybackFakes.Options(NodePlaybackFakes.Software, () => { }), out var advertisement, out _);
        using var shell = new Snacks.Tests.Cluster.ClusterServiceShell(FakeClusterPlaybackHost.OpenNode());
        shell.Set("_playbackAdvertisement", advertisement);
        await runtime.StartAsync(default);
        shell.Service.GetPlaybackSlotUsage().Should().BeNull("gate closed: the status carries no playback member");

        host.Apply(FakeClusterPlaybackHost.OpenNode());
        await runtime.ProbeCompletion;
        var idle = shell.Service.GetPlaybackSlotUsage().Should().ContainSingle().Subject;
        idle.NodeId.Should().Be("node-synthetic");
        idle.State.Should().Be(NodePlaybackStates.Ready);
        idle.Used.Should().Be(0);
        idle.Devices.Should().ContainSingle(d => d.DeviceId == "cpu" && d.Used == 0 && d.Capacity == 1);

        using (runtime.Slots.TryAcquire("cpu", "mc_0123456789ABCDEFabcdef"))
        {
            var busy = shell.Service.GetPlaybackSlotUsage().Should().ContainSingle().Subject;
            busy.Used.Should().Be(1);
            busy.Capacity.Should().Be(1);
            busy.Devices.Should().ContainSingle(d => d.DeviceId == "cpu" && d.Used == 1);

            // A host whose media server runs reports the placement's view (itself included), never its node line beside it.
            var placement = new List<NodePlaybackSlotUsage> { new() { NodeId = "node-synthetic", Used = 4, Capacity = 4 } };
            advertisement.SlotUsage = () => placement;
            shell.Service.GetPlaybackSlotUsage().Should().BeSameAs(placement);
            advertisement.SlotUsage = () => null;
            shell.Service.GetPlaybackSlotUsage().Should().ContainSingle().Which.Used.Should().Be(1);
        }

        host.Apply(new ClusterConfig { Enabled = true, Role = "node", SharedSecret = "synthetic-secret", AcceptPlaybackChunks = false });
        shell.Service.GetPlaybackSlotUsage().Should().BeNull("gate closed again");
        advertisement.NodeSlotUsage.Should().BeNull();
        await runtime.StopAsync(default);
    }

    [Fact]
    public async Task Changing_the_encoder_preference_re_probes_and_a_node_whose_encoders_fail_says_so()
    {
        using var work = new TempWorkDir();
        var host = new FakeClusterPlaybackHost(work.Path);
        var environments = new Queue<Snacks.MediaServer.Playback.Ffmpeg.PlaybackEnvironment>([NodePlaybackFakes.VideoToolbox, NodePlaybackFakes.Software]);
        var options = NodePlaybackFakes.Options(NodePlaybackFakes.VideoToolbox, pass: false);
        options.EnvironmentOverride = (_, _) => Task.FromResult(environments.Dequeue());
        var runtime = NodePlaybackFakes.Runtime(host, options, out var advertisement, out _);
        await runtime.StartAsync(default);
        host.Apply(FakeClusterPlaybackHost.OpenNode());
        await runtime.ProbeCompletion;
        advertisement.Current!.State.Should().Be(NodePlaybackStates.Failed, "no advertised encoder is usable");
        advertisement.Current.Encoders.Select(e => (e.Encoder, e.DeviceId, e.Usable)).Should().Equal(
            ("h264_videotoolbox", "apple", false), ("hevc_videotoolbox", "apple", false));

        host.Apply(FakeClusterPlaybackHost.OpenNode("software"));
        await runtime.ProbeCompletion;
        environments.Should().BeEmpty("the preference change probed again");
        advertisement.Current!.EncoderPreference.Should().Be("software");
        advertisement.Current.Encoders.Select(e => e.Encoder).Should().Equal("libx264");
        await runtime.StopAsync(default);
    }

    [Fact]
    public async Task Closing_the_gate_kills_a_hung_self_test_at_once()
    {
        if (OperatingSystem.IsWindows()) return;
        using var work = new TempWorkDir();
        // A "hung encoder": an ffmpeg stand-in that never exits on its own (the self-test's own timeout is a minute).
        var hung = Path.Combine(work.Path, "hung-ffmpeg.sh");
        File.WriteAllText(hung, "#!/bin/sh\nexec /bin/sleep 120\n");
        File.SetUnixFileMode(hung, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var options = NodePlaybackFakes.Options(NodePlaybackFakes.Software);
        options.SelfTestOverride = null;                                              // the registry's real self-test path
        options.SelfTestBudget   = TimeSpan.FromSeconds(60);
        options.Registry         = new Snacks.MediaServer.Playback.Encoders.PlaybackEncoderOptions
        {
            RunTimeout = TimeSpan.FromSeconds(60), BenchmarkBudget = TimeSpan.FromSeconds(60),
        };
        var host = new FakeClusterPlaybackHost(work.Path);
        var runtime = NodePlaybackFakes.Runtime(host, options, out var advertisement, out _, new Snacks.Tests.MediaServer.Playback.TestPlaybackBinaries { Ffmpeg = hung });
        await runtime.StartAsync(default);
        List<int> pids = [];
        try
        {
            host.Apply(FakeClusterPlaybackHost.OpenNode());
            var registry = runtime.Registry!;
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(20);
            while (registry.RunningProcessIds.Count == 0 && DateTime.UtcNow < deadline) await Task.Delay(20);
            pids = registry.RunningProcessIds.ToList();
            pids.Should().NotBeEmpty("the self-test started");

            host.Apply(new ClusterConfig { Enabled = true, Role = "node", SharedSecret = "synthetic-secret" });
            advertisement.Current.Should().BeNull();
            var gone = DateTime.UtcNow + TimeSpan.FromSeconds(3);
            while (pids.Any(Alive) && DateTime.UtcNow < gone) await Task.Delay(50);
            pids.Where(Alive).Should().BeEmpty("closing the gate kills the node's self-test processes at once, not at their timeout");
        }
        finally
        {
            await runtime.StopAsync(default);
            foreach (var pid in pids.Where(Alive))                                      // never leave a stand-in behind
                try { using var process = System.Diagnostics.Process.GetProcessById(pid); process.Kill(entireProcessTree: true); } catch { /* gone */ }
        }
    }

    private static bool Alive(int pid)
    {
        try
        {
            using var process = System.Diagnostics.Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (ArgumentException) { return false; }
        catch (InvalidOperationException) { return false; }
    }

    [Fact]
    public async Task Stopping_waits_for_the_drain_of_a_gate_period_closed_earlier()
    {
        // Closing the gate drains its period (stop the self-tests, wait for the probe, dispose the registry) and a host stopped
        // meanwhile waits for it: drained in a fire-and-forget task, the registry could still save into a folder its owner had
        // deleted. Here the period's tone-mapper validation outlives the gate until it is released.
        using var work = new TempWorkDir();
        var validating = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var options = NodePlaybackFakes.Options(NodePlaybackFakes.Software);
        options.SelfTestOverride = (registry, period) =>
        {
            registry.ToneMapperRunOverride = async (mapper, consumer, lifetime) =>
            {
                validating.TrySetResult();
                await release.Task;                                            // deaf to the registry's stop
                return new Snacks.MediaServer.Playback.Encoders.ToneMapperValidation(Snacks.MediaServer.Playback.Ffmpeg.ToneMappers.Name(mapper), consumer, true, 64, 192,
                                                                                     null, DateTime.UtcNow, 1);
            };
            _ = registry.ToneMappersAsync(CancellationToken.None);
            return Task.CompletedTask;
        };
        var host = new FakeClusterPlaybackHost(work.Path);
        var runtime = NodePlaybackFakes.Runtime(host, options, out _, out _);
        await runtime.StartAsync(default);
        Task stop = Task.CompletedTask;
        try
        {
            host.Apply(FakeClusterPlaybackHost.OpenNode());
            await validating.Task.WaitAsync(TimeSpan.FromSeconds(30));             // the period's validation runs
            var registry = runtime.Registry!;
            host.Apply(new ClusterConfig { Enabled = true, Role = "node", SharedSecret = "synthetic-secret" });   // closed: drained in the background

            stop = runtime.StopAsync(default);
            (await Task.WhenAny(stop, Task.Delay(TimeSpan.FromSeconds(1)))).Should().NotBeSameAs(stop, "the closed period's registry is still being disposed");
            release.TrySetResult();
            await stop.WaitAsync(TimeSpan.FromSeconds(30));
            registry.IsDisposed.Should().BeTrue("stopping returned only after the earlier period's drain");
        }
        finally
        {
            release.TrySetResult();
            await stop;
        }
    }

    /******************************************************************
     *  Node routes: 404 while closed
     ******************************************************************/

    [Fact]
    public async Task Node_routes_answer_404_while_the_gate_is_closed_ahead_of_the_cluster_secret_check()
    {
        using var work = new TempWorkDir();
        var host = new FakeClusterPlaybackHost(work.Path);
        var runtime = NodePlaybackFakes.Runtime(host, NodePlaybackFakes.Options(NodePlaybackFakes.Software), out _, out _);
        await runtime.StartAsync(default);
        var services = new ServiceCollection().AddSingleton(runtime).BuildServiceProvider();
        var attribute = new NodePlaybackEndpointAttribute();
        attribute.Order.Should().BeLessThan(0, "it runs before ClusterAuthFilter's ServiceFilter (order 0)");

        AuthorizationFilterContext Context()
        {
            var http = new DefaultHttpContext { RequestServices = services };
            return new AuthorizationFilterContext(new ActionContext(http, new RouteData(), new ActionDescriptor()), new List<IFilterMetadata>());
        }

        var closed = Context();
        attribute.OnAuthorization(closed);
        closed.Result.Should().BeOfType<NotFoundResult>();

        host.Apply(FakeClusterPlaybackHost.OpenNode());
        var open = Context();
        attribute.OnAuthorization(open);
        open.Result.Should().BeNull("an open gate hands the request on to the cluster secret check");

        var none = new AuthorizationFilterContext(new ActionContext(new DefaultHttpContext { RequestServices = new ServiceCollection().BuildServiceProvider() },
                                                                    new RouteData(), new ActionDescriptor()), new List<IFilterMetadata>());
        attribute.OnAuthorization(none);
        none.Result.Should().BeOfType<NotFoundResult>("a host without the node runtime has no node routes");
        await runtime.StopAsync(default);
    }

    /******************************************************************
     *  Independent of the media server switch
     ******************************************************************/

    [Fact]
    public async Task On_a_node_an_open_gate_never_starts_the_media_server_or_creates_mediaserver_db()
    {
        using var ctx = new MediaServerTestContext(services =>
        {
            services.AddSingleton<IClusterPlaybackHost>(sp => new FakeClusterPlaybackHost(Environment.GetEnvironmentVariable("SNACKS_WORK_DIR")!));
            services.AddSingleton(NodePlaybackFakes.Options(NodePlaybackFakes.Software));
            services.AddClusterPlaybackNode();
        });
        ctx.Role.SetNodeMode(true);
        await ctx.SetEnabledAsync(true);                                             // a stale "enabled" setting: still off on a node
        var host = (FakeClusterPlaybackHost)ctx.Services.GetRequiredService<IClusterPlaybackHost>();
        var runtime = ctx.Services.GetRequiredService<NodePlaybackRuntime>();
        await runtime.StartAsync(default);
        host.Apply(FakeClusterPlaybackHost.OpenNode());
        await runtime.ProbeCompletion;

        ctx.Feature.IsEnabled.Should().BeFalse("the media server never runs on a node");
        ctx.Services.GetRequiredService<ClusterPlaybackAdvertisement>().Current!.State.Should().Be(NodePlaybackStates.Ready);
        ctx.AnyDatabaseFileExists().Should().BeFalse("the node path never touches mediaserver.db");
        Directory.Exists(ctx.DefaultMetadataPath).Should().BeFalse("nor the media server's metadata folder");
        Directory.Exists(ctx.DefaultTranscodeCachePath).Should().BeFalse("nor its transcode cache");
        await runtime.StopAsync(default);
    }

    [Fact]
    public async Task On_a_master_running_the_media_server_a_closed_gate_still_runs_nothing_node_side()
    {
        using var ctx = new MediaServerTestContext(services =>
        {
            services.AddSingleton<IClusterPlaybackHost>(sp => new FakeClusterPlaybackHost(Environment.GetEnvironmentVariable("SNACKS_WORK_DIR")!));
            services.AddSingleton(NodePlaybackFakes.Options(NodePlaybackFakes.Software));
            services.AddClusterPlaybackNode();
        });
        await ctx.SetEnabledAsync(true);
        ctx.Feature.IsEnabled.Should().BeTrue();
        var host = (FakeClusterPlaybackHost)ctx.Services.GetRequiredService<IClusterPlaybackHost>();
        var runtime = ctx.Services.GetRequiredService<NodePlaybackRuntime>();
        await runtime.StartAsync(default);
        host.Apply(new ClusterConfig { Enabled = true, Role = "master", SharedSecret = "synthetic-secret" });
        await runtime.ProbeCompletion;
        runtime.IsOpen.Should().BeFalse();
        runtime.ProbeRuns.Should().Be(0);
        ctx.Services.GetRequiredService<ClusterPlaybackAdvertisement>().Current.Should().BeNull();
        Directory.Exists(runtime.StateDirectory).Should().BeFalse();
        await runtime.StopAsync(default);
    }

    /******************************************************************
     *  Activity, local slots, ids
     ******************************************************************/

    [Fact]
    public void Activity_is_active_only_while_accepting_with_a_running_chunk()
    {
        var activity = new NodePlaybackActivity();
        var changes = 0;
        activity.Changed += () => changes++;
        using (activity.BeginChunk()) activity.Active.Should().BeFalse("the gate is closed");
        activity.SetAccepting(true);
        var chunk = activity.BeginChunk();
        activity.Active.Should().BeTrue();
        activity.ActiveChunks.Should().Be(1);
        chunk.Dispose();
        chunk.Dispose();                                                            // idempotent
        activity.ActiveChunks.Should().Be(0);
        activity.Active.Should().BeFalse();
        changes.Should().Be(5);
    }

    [Fact]
    public void A_node_enforces_its_own_playback_caps_and_session_limits()
    {
        var config = FakeClusterPlaybackHost.OpenNode();
        config.PlaybackDevices = new() { ["apple"] = new PlaybackDeviceSetting { MaxConcurrency = 2 }, ["cpu"] = new PlaybackDeviceSetting { MaxConcurrency = 3, MaxSessions = 1 } };
        var slots = new NodePlaybackSlots(() => config, () => [new HardwareDevice { DeviceId = "apple" }, new HardwareDevice { DeviceId = "cpu", IsHardware = true }]);
        var a = slots.TryAcquire("apple", ChunkWork.NewId());
        var b = slots.TryAcquire("apple", ChunkWork.NewId());
        a.Should().NotBeNull();
        b.Should().NotBeNull();
        slots.TryAcquire("apple", ChunkWork.NewId()).Should().BeNull("PlaybackMaxConcurrency 2");
        slots.TryAcquire("apple", "not-a-chunk-id").Should().BeNull();
        slots.TryAcquire("cpu", ChunkWork.NewId()).Should().NotBeNull();
        slots.TryAcquire("cpu", ChunkWork.NewId()).Should().BeNull("the cpu session limit of 1 binds below its cap of 3");
        slots.Running("apple").Should().Be(2);
        a!.Dispose();
        a.Dispose();
        slots.Running("apple").Should().Be(1);
        slots.TryAcquire("apple", ChunkWork.NewId()).Should().NotBeNull();
        slots.RunningTotal.Should().Be(3);
        b!.Dispose();
    }

    [Fact]
    public void A_node_enforces_the_playback_settings_its_master_pushed()
    {
        var local = FakeClusterPlaybackHost.OpenNode();
        local.PlaybackDevices = new() { ["apple"] = new PlaybackDeviceSetting { MaxConcurrency = 3 } };
        var master = new NodeSettings { DeviceSettings = new() { ["apple"] = new DeviceConcurrencySetting { Streams = 1 } } };
        var config = Snacks.Services.ClusterCapacityPolicy.OverlayMasterPlayback(local, master);   // what ClusterService.GetPlaybackConfig returns
        var slots = new NodePlaybackSlots(() => config, () => [new HardwareDevice { DeviceId = "apple" }]);

        slots.TryAcquire("apple", ChunkWork.NewId()).Should().NotBeNull();
        slots.TryAcquire("apple", ChunkWork.NewId()).Should().BeNull("the master set Streams 1 over the node's own 3");
        NodePlaybackGate.Evaluate(config).Should().BeTrue();

        master.AcceptPlaybackChunks = false;
        config = Snacks.Services.ClusterCapacityPolicy.OverlayMasterPlayback(local, master);
        NodePlaybackGate.ClosedReason(config).Should().Be("accepting playback chunks is off", "the master switched it off");
        local.AcceptPlaybackChunks.Should().BeTrue("the node's own cluster.json is untouched");

        master.AcceptPlaybackChunks = true;
        NodePlaybackGate.Evaluate(Snacks.Services.ClusterCapacityPolicy.OverlayMasterPlayback(local.WithPlayback(false, null), master))
            .Should().BeTrue("the master can turn a node's chunks on");
    }

    [Fact]
    public void The_media_servers_chunk_ids_are_what_the_ledger_books_as_playback()
    {
        for (var i = 0; i < 200; i++) SlotLedger.IsPlaybackJobId(ChunkWork.NewId()).Should().BeTrue();
        SlotLedger.IsPlaybackJobId(Guid.NewGuid().ToString()).Should().BeFalse("batch work item ids never look like chunks");
    }

    /******************************************************************
     *  Composition
     ******************************************************************/

    [Fact]
    public void The_node_registration_composes_with_the_module_and_resolves_batch_priority_without_a_cycle()
    {
        using var ctx = new MediaServerTestContext(services => services.AddClusterPlaybackNode());
        var priority = ctx.Services.GetRequiredService<Snacks.Services.IBatchProcessPriority>();
        var adapter = priority.Should().BeOfType<Snacks.MediaServer.Playback.Sessions.LazyBatchPriority>().Subject;
        ctx.Services.GetRequiredService<IClusterPlaybackHost>().Should().BeOfType<ClusterServicePlaybackHost>();
        var host = ctx.Services.GetRequiredService<IClusterPlaybackHost>();
        host.Config.Role.Should().Be("standalone", "a host composed without the cluster reads as standalone");
        host.Nodes.Should().BeEmpty();
        ctx.Services.GetRequiredService<NodePlaybackRuntime>().IsOpen.Should().BeFalse();

        // The DI-built batch-priority hook follows the node: playback is "active" while a chunk runs with the gate open, even
        // though the media server itself is off (here: this composed host has no cluster, so it reads as standalone).
        // With the media server off and the gate closed the controller is not even built; opening the gate
        // builds it, before any chunk can run.
        var activity = ctx.Services.GetRequiredService<NodePlaybackActivity>();
        ctx.Feature.IsEnabled.Should().BeFalse();
        using (activity.BeginChunk()) adapter.Controller.Should().BeNull("the node gate is closed");
        activity.SetAccepting(true);
        var controller = adapter.Controller!;
        controller.Should().NotBeNull("the gate opened");
        controller.PlaybackActive.Should().BeFalse();
        var chunk = activity.BeginChunk();
        controller.PlaybackActive.Should().BeTrue("a node chunk runs with the gate open");
        chunk.Dispose();
        controller.PlaybackActive.Should().BeFalse();
        activity.SetAccepting(false);

        // The runtime and the chunk executor are the node side's two hosted services, registered once however often
        // the registration runs (the runtime first, so the executor sees the gate open).
        var collection = new ServiceCollection().AddClusterPlaybackNode().AddClusterPlaybackNode();
        collection.Count(d => d.ServiceType == typeof(Microsoft.Extensions.Hosting.IHostedService)).Should().Be(2, "registered once each, as hosted services");
        collection.Count(d => d.ServiceType == typeof(NodePlaybackRuntime)).Should().Be(1);
        collection.Count(d => d.ServiceType == typeof(NodeChunkService)).Should().Be(1);
        var hosted = collection.Where(d => d.ServiceType == typeof(Microsoft.Extensions.Hosting.IHostedService)).ToList();
        collection.IndexOf(hosted[0]).Should().BeLessThan(collection.IndexOf(hosted[1]));
    }
}
