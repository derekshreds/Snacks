using System.Text.Json;
using FluentAssertions;
using Xunit;
using Xunit.Abstractions;

namespace Snacks.Tests.MediaServer.Realtime;

/// <summary>
///     The 100-stream goal as a seeded simulation — the real scheduler, placement, slot ledger and admission over modeled
///     Apple Silicon nodes (at measured speeds) and hls.js-like viewers.
///     It shows that 100 concurrent transcoded sessions over 24 nodes (the default 70 % throughput share) start, play, seek,
///     switch down and survive a node killed mid-run without a stall — over 20 nodes at 70 %, 12 sessions are admitted at a
///     lower quality and one 0.3 s stall occurs; that admission refuses honestly (only once the cluster is full) on a smaller
///     cluster; and that nothing leaks. Seeded, not fully deterministic: the viewers' timing is, but the scheduler's ticks
///     run on the thread pool, so chunk counts vary by a few percent between runs (6,338 vs 6,490 chunks for the same
///     20-node / 90 % sweep). It models placement, admission and failover — not throughput of real hardware. Set
///     <c>SNACKS_SIM_REPORT</c> to a folder to keep the results as JSON.
/// </summary>
public sealed class ScaleSimulationTests(ITestOutputHelper output) : IDisposable
{
    private readonly string _work = Directory.CreateTempSubdirectory("snacks-scale-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_work, recursive: true); } catch { /* best effort */ }
    }

    private void Keep(string name, ScaleScenario scenario, ScaleResult result)
    {
        output.WriteLine(name + ": " + result.Summary());
        foreach (var stall in result.StallEvents) output.WriteLine("  stall " + stall);
        if (Environment.GetEnvironmentVariable("SNACKS_SIM_REPORT") is { Length: > 0 } folder)
        {
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, name + ".json"),
                              JsonSerializer.Serialize(new { scenario, result, summary = result.Summary() }, new JsonSerializerOptions { WriteIndented = true }));
        }
    }

    [Fact]
    public async Task A_hundred_sessions_over_twenty_four_nodes_play_through_seeks_switches_and_a_killed_node_without_a_stall()
    {
        // The default TranscodeThroughputPercent (70 %): the mix needs ≈ 14.2 engines of share, i.e. 24 nodes at 0.7 each.
        var scenario = new ScaleScenario { Nodes = 24, ThroughputShare = 0.7 };
        var result = await ScaleSimulation.RunAsync(scenario, Path.Combine(_work, "hundred"), output.WriteLine);
        Keep("scale-100-sessions-24-nodes", scenario, result);

        result.Admitted.Should().Be(100, "24 nodes × 0.7 of a 7× engine hold the mix");
        result.AdmittedAtTop.Should().Be(100, "every session at its top rung");
        result.Stalls.Should().Be(0, "every admitted session's segments arrived before its playhead needed them");
        result.StartupSeconds.Should().HaveCount(100);
        ScaleResult.Percentile(result.StartupSeconds, 0.5).Should().BeLessThan(4, "a first chunk on the fastest free slot, a node's overhead included");
        ScaleResult.Percentile(result.StartupSeconds, 0.95).Should().BeLessThan(8, "even while 100 arrivals within 50 s fill their windows");
        result.StartupSeconds.Max().Should().BeLessThan(10);
        result.Seeks.Should().BeGreaterThan(10);
        result.SeekSeconds.Max().Should().BeLessThan(10, "a far seek is a fresh first chunk on the fastest free slot");
        result.Switches.Should().BeGreaterThan(5);
        result.ChunksOnDeadNodeLost.Should().BeGreaterThan(0, "the killed node was running chunks");
        result.ChunksRequeued.Should().Be(result.ChunksOnDeadNodeLost, "each one went elsewhere at once …");
        result.JobsFailed.Should().Be(0, "… and no segment was charged a failure for it");
        result.MaxPlaybackRows.Should().BeLessThanOrEqualTo(24 * 3, "never more chunks than the nodes' playback slots");
        result.RowsLeft.Should().Be(0, "every ledger row was released");
        result.ReservationsLeft.Should().Be(0, "every admission reservation was released");
        result.ActiveChunksLeft.Should().Be(0, "no chunk is left running");
    }

    /// <summary>
    ///     The scale sweep (opt-in, <c>SNACKS_SIM_SWEEP=1</c>; otherwise it returns at once):
    ///     100 arrivals over 17, 20 and 24 nodes at the default 70 % and a dedicated-node 90 % share, arrivals 0.5 s apart. It
    ///     records stalls (an over-booked share shows them) and asserts only that nothing leaks.
    /// </summary>
    [Fact]
    public async Task The_scale_sweep_runs_when_asked()
    {
        if (Environment.GetEnvironmentVariable("SNACKS_SIM_SWEEP") != "1") return;
        foreach (var share in new[] { 0.7, 0.9 })
            foreach (var nodes in new[] { 17, 20, 24 })
            {
                var scenario = new ScaleScenario { Nodes = nodes, ThroughputShare = share, FailNode = nodes / 3 };
                var result = await ScaleSimulation.RunAsync(scenario, Path.Combine(_work, $"sweep-{nodes}-{share:0.0}"));
                Keep($"sweep-{nodes}-nodes-share-{share * 100:0}", scenario, result);
                result.RowsLeft.Should().Be(0);
                result.ReservationsLeft.Should().Be(0);
            }
    }

    [Fact]
    public async Task On_a_smaller_cluster_admission_refuses_only_once_it_is_full_and_every_admitted_session_still_plays()
    {
        var scenario = new ScaleScenario { Nodes = 10, Sessions = 100, FailNode = null, SeekShare = 0.1, SwitchShare = 0.1, WatchSeconds = 300, ThroughputShare = 0.7, ArrivalSpacing = 1 };
        var result = await ScaleSimulation.RunAsync(scenario, Path.Combine(_work, "small"), output.WriteLine);
        Keep("scale-100-arrivals-10-nodes", scenario, result);

        result.Refused.Should().BeGreaterThan(0, "100 sessions do not fit 10 nodes");
        result.Admitted.Should().BeGreaterThan(result.AdmittedAtTop, "lower rungs are offered before a refusal");
        result.ReservedShare.Should().BeLessThanOrEqualTo(result.ModeledCapacity + 1e-6, "never more than the cluster's budget");
        result.ReservedShare.Should().BeGreaterThan(result.ModeledCapacity - 10 * (1 / 5.6), "refusals come only once every device is nearly full");
        result.Stalls.Should().Be(0, "what was admitted plays");
        result.RowsLeft.Should().Be(0);
        result.ReservationsLeft.Should().Be(0);
        result.ActiveChunksLeft.Should().Be(0);
    }
}
