using System.Diagnostics;
using FluentAssertions;
using Snacks.MediaServer.Playback.Encoders;
using Snacks.MediaServer.Playback.Ffmpeg;
using Snacks.MediaServer.Realtime.Node;
using Snacks.Models;
using Snacks.Services;
using Snacks.Services.Cluster;
using Snacks.Tests.MediaServer.Realtime;
using Snacks.Tests.Pipeline;
using Xunit;

namespace Snacks.Tests.MediaServer.Playback;

/// <summary>
///     With real ffmpeg (<c>FFMPEG_PATH</c>): a cluster node whose playback gate opens runs the real forced-IDR / init
///     stability self-tests, tone-mapper validation and speed seeds of its encoders in the background, advertises them, caches
///     them per build in its own file (a reopen does not test again), and leaves no ffmpeg behind when the gate closes.
/// </summary>
[Collection("EnvConfigOverrides")]
public sealed class NodeSelfTestTests
{
    private static NodePlaybackOptions RealOptions() => new()
    {
        SelfTestBudget = TimeSpan.FromSeconds(90),
        Registry       = new PlaybackEncoderOptions { BenchmarkSeconds = 1, BenchmarkBudget = TimeSpan.FromSeconds(90), RunTimeout = TimeSpan.FromSeconds(30) },
    };

    [FfmpegFact]
    public async Task A_software_node_self_tests_libx264_for_real_advertises_it_and_caches_the_result_per_build()
    {
        using var work = new TempWorkDir();
        var host = new FakeClusterPlaybackHost(work.Path);
        var advertisement = new ClusterPlaybackAdvertisement();
        var runtime = new NodePlaybackRuntime(host, advertisement, new NodePlaybackActivity(), new FfmpegCapabilityService(), RealOptions());
        await runtime.StartAsync(default);
        try
        {
            var clock = Stopwatch.StartNew();
            host.Apply(FakeClusterPlaybackHost.OpenNode(ClusterConfig.PlaybackEncoderSoftware));
            await runtime.ProbeCompletion;
            var first = clock.Elapsed;
            var advert = advertisement.Current!;
            advert.State.Should().Be(NodePlaybackStates.Ready, string.Join("; ", advert.Encoders.Select(e => e.Encoder + ":" + e.Usable)));
            advert.EncoderPreference.Should().Be("software");
            advert.FfmpegBuildHash.Should().MatchRegex("^[0-9a-f]{16}$");
            advert.FfmpegVersion.Should().StartWith("ffmpeg version");
            advert.Filters.Should().NotContain(ClusterPlaybackProtocolFilters.Gpu, "the software preference drops every GPU filter");
            var encoder = advert.Encoders.Should().ContainSingle().Subject;
            (encoder.Encoder, encoder.Codec, encoder.DeviceId).Should().Be(("libx264", "h264", "cpu"));
            encoder.Usable.Should().BeTrue();
            encoder.ForcedIdrReliable.Should().BeTrue("libx264 honours forced IDRs at irregular frame times");
            encoder.InitStable.Should().BeTrue();
            encoder.CodecString.Should().StartWith("avc1.");
            encoder.Speeds.Should().ContainKey("1080-h264").WhoseValue.Should().BePositive();
            if (advert.Filters.Contains("zscale"))
                advert.ToneMappers.Should().Contain(m => m.Mapper == "zscale" && m.SoftwareFrames, "the build's software tone mapper is validated on the node");
            advert.ToneMappers.Should().NotContain(m => m.Mapper == "videotoolbox", "no hardware mapper on a software node");
            advert.Devices.Should().Contain(d => d.DeviceId == "cpu" && d.MaxConcurrency == 1);
            advert.MaxConcurrentChunks.Should().Be(1);
            File.Exists(Path.Combine(runtime.StateDirectory, "playback", "encoders.json")).Should().BeTrue();
            Directory.EnumerateFiles(work.Path, "mediaserver.db*", SearchOption.AllDirectories).Should().BeEmpty();

            // Closing kills nothing that is still running (the run finished) and withdraws the advertisement; reopening reuses
            // this build's cached results — the forced-IDR and init runs are not repeated.
            host.Apply(new ClusterConfig { Enabled = true, Role = "node", SharedSecret = "synthetic-secret" });
            advertisement.Current.Should().BeNull();
            clock.Restart();
            host.Apply(FakeClusterPlaybackHost.OpenNode(ClusterConfig.PlaybackEncoderSoftware));
            await runtime.ProbeCompletion;
            advertisement.Current!.Encoders.Single().TestedAt.Should().Be(encoder.TestedAt, "cached per build");
            clock.Elapsed.Should().BeLessThan(first + TimeSpan.FromSeconds(1));
            runtime.Registry!.RunningProcessIds.Should().BeEmpty();
        }
        finally
        {
            await runtime.StopAsync(default);
        }
        advertisement.Current.Should().BeNull();
    }

    [FfmpegFact]
    public async Task Closing_the_gate_during_the_self_tests_kills_their_ffmpeg()
    {
        using var work = new TempWorkDir();
        var host = new FakeClusterPlaybackHost(work.Path);
        var options = RealOptions();
        options.Registry.BenchmarkSeconds = 600;                                       // a seed run far longer than the test
        options.Registry.RunTimeout = TimeSpan.FromSeconds(120);
        var advertisement = new ClusterPlaybackAdvertisement();
        var runtime = new NodePlaybackRuntime(host, advertisement, new NodePlaybackActivity(), new FfmpegCapabilityService(), options);
        await runtime.StartAsync(default);
        List<int> pids = [];
        try
        {
            host.Apply(FakeClusterPlaybackHost.OpenNode(ClusterConfig.PlaybackEncoderSoftware));
            var registry = runtime.Registry!;
            // Wait for the speed-seed phase (the self-test and tone-map runs are short and end by themselves): its ffmpeg would
            // run for minutes unless closing the gate kills it. The phases are read from their own signals — the self-test's
            // result, then the end of the shared tone-mapper validation (joined here; it ends whether or not this build has a
            // tone mapper at all, e.g. a Homebrew ffmpeg without zscale) — so the next ffmpeg the node starts is the seed's.
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(60);
            while (registry.Result("libx264") == null && DateTime.UtcNow < deadline) await Task.Delay(20);
            registry.Result("libx264").Should().NotBeNull("the libx264 self-test finishes on its own");
            await registry.ToneMappersAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(60));
            while (registry.RunningProcessIds.Count == 0 && DateTime.UtcNow < deadline + TimeSpan.FromSeconds(60)) await Task.Delay(20);
            pids = registry.RunningProcessIds.ToList();
            pids.Should().NotBeEmpty("a long speed-seed ffmpeg is running");

            host.Apply(new ClusterConfig { Enabled = true, Role = "node", SharedSecret = "synthetic-secret" });
            advertisement.Current.Should().BeNull();
            var gone = DateTime.UtcNow + TimeSpan.FromSeconds(3);
            while (pids.Any(Alive) && DateTime.UtcNow < gone) await Task.Delay(50);
            pids.Where(Alive).Should().BeEmpty("closing the gate kills the node's self-test processes at once");
            await runtime.ProbeCompletion.WaitAsync(TimeSpan.FromSeconds(20));
        }
        finally
        {
            await runtime.StopAsync(default);
            foreach (var pid in pids.Where(Alive))                                      // never leave an ffmpeg behind
                try { using var process = Process.GetProcessById(pid); process.Kill(entireProcessTree: true); } catch { /* gone */ }
        }
    }

    private static bool Alive(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (ArgumentException) { return false; }
        catch (InvalidOperationException) { return false; }
    }

    /// <summary> The GPU filters a software node must not advertise. </summary>
    private static class ClusterPlaybackProtocolFilters
    {
        public static readonly string[] Gpu = Snacks.MediaServer.Realtime.ClusterPlaybackProtocol.HardwareFilters.ToArray();
    }
}
