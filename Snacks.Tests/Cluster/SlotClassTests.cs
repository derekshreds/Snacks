using FluentAssertions;
using Snacks.Models;
using Snacks.Services;
using Snacks.Services.Slots;
using Xunit;

namespace Snacks.Tests.Cluster;

/// <summary>
///     Slot classes in the <see cref="SlotLedger"/>. The batch side must be
///     exactly the ledger without playback slots while no playback chunk is booked — same accept/refuse decisions, counts, snapshots, phase
///     counts and teardown — and every class-aware consumer must keep playback rows out of batch logic.
/// </summary>
public sealed class SlotClassTests
{
    private const string Node = "node-A";
    private const string Apple = "apple";
    private const string Cpu = "cpu";

    private static string Chunk(int n) => "mc_" + n.ToString("D22", System.Globalization.CultureInfo.InvariantCulture);

    private static SlotLedger Ledger(int batch, int playback, int? limit = null, List<string>? log = null)
        => new((_, _) => batch, (_, _) => playback, (_, _) => limit, log == null ? _ => { } : log.Add);

    /******************************************************************
     *  Batch-only = the ledger without playback slots
     ******************************************************************/

    /// <summary>
    ///     A randomized sequence of every batch operation gives identical results on the one-resolver ledger (the batch-only
    ///     constructor, playback cap 0) and on a ledger that books playback with any caps and a session limit below the batch
    ///     cap — while no playback row exists, the playback side changes nothing.
    /// </summary>
    [Theory]
    [InlineData(1, 0, null)]
    [InlineData(2, 3, null)]
    [InlineData(3, 3, 1)]
    [InlineData(4, 1, 2)]
    public void Batch_only_sequences_behave_exactly_as_the_ledger_before_playback_slots(int batchCap, int playbackCap, int? sessionLimit)
    {
        var reference = new SlotLedger((_, d) => d == Cpu ? 1 : batchCap, _ => { });
        var classed   = new SlotLedger((_, d) => d == Cpu ? 1 : batchCap, (_, _) => playbackCap, (_, _) => sessionLimit, _ => { });
        var random    = new Random(4242 + batchCap * 31 + playbackCap);
        var ids       = Enumerable.Range(0, 12).Select(i => Guid.NewGuid().ToString()).ToArray();
        string[] nodes = ["n1", "n2"], devices = [Apple, Cpu];
        for (var step = 0; step < 600; step++)
        {
            var id = ids[random.Next(ids.Length)];
            var node = nodes[random.Next(nodes.Length)];
            var device = devices[random.Next(devices.Length)];
            switch (random.Next(7))
            {
                case 0:
                case 1:
                    classed.TryReserve(node, device, id, "f").Should().Be(reference.TryReserve(node, device, id, "f"), $"step {step}");
                    break;
                case 2:
                    reference.Release(id, ReleaseReason.Completed);
                    classed.Release(id, ReleaseReason.Completed);
                    break;
                case 3:
                    reference.TransitionPhase(id, SlotPhase.Encoding);
                    classed.TransitionPhase(id, SlotPhase.Encoding);
                    break;
                case 4:
                    reference.UpdateProgress(id, step % 100, "Downloading");
                    classed.UpdateProgress(id, step % 100, "Downloading");
                    break;
                case 5:
                    var to = ids[random.Next(ids.Length)];
                    reference.Rekey(id, to);
                    classed.Rekey(id, to);
                    break;
                default:
                    if (random.Next(20) == 0) { reference.Clear(); classed.Clear(); }
                    break;
            }
            foreach (var n in nodes)
            {
                foreach (var d in devices)
                    classed.UsedDeviceSlots(n, d).Should().Be(reference.UsedDeviceSlots(n, d), $"step {step} {n}/{d}");
                Wire(classed.Snapshot(n)).Should().Equal(Wire(reference.Snapshot(n)), $"step {step} {n}");
            }
            foreach (var phase in Enum.GetValues<SlotPhase>())
                classed.CountByPhase(phase).Should().Be(reference.CountByPhase(phase));
            classed.EnumerateAll().Should().OnlyContain(r => r.Class == SlotClass.Batch);
        }
    }

    private static IEnumerable<string> Wire(IEnumerable<ActiveJobInfo> jobs)
        => jobs.Select(j => $"{j.JobId}|{j.DeviceId}|{j.FileName}|{j.Progress}|{j.Phase}").OrderBy(s => s, StringComparer.Ordinal);

    [Fact]
    public void Batch_work_never_consults_the_playback_cap_or_session_limit_while_no_chunk_is_booked()
    {
        var consulted = 0;
        var ledger = new SlotLedger((_, _) => 2, (_, _) => { consulted++; return 3; }, (_, _) => { consulted++; return 1; }, _ => { });
        ledger.TryReserve(Node, Apple, "b1", null).Should().BeTrue();
        ledger.TryReserve(Node, Apple, "b2", null).Should().BeTrue();
        ledger.TryReserve(Node, Apple, "b3", null).Should().BeFalse();
        ledger.UsedDeviceSlots(Node, Apple).Should().Be(2);
        ledger.Snapshot(Node).Should().HaveCount(2);
        ledger.CountByPhase(SlotPhase.Reserved).Should().Be(2);
        ledger.Release("b1", ReleaseReason.Completed);
        ledger.TryReserve(Node, Apple, "b3", null).Should().BeTrue();
        consulted.Should().Be(0, "the batch path is the batch-only arithmetic until a playback chunk exists on the device");
    }

    [Fact]
    public void A_session_limit_below_the_batch_cap_never_lowers_batch_concurrency()
    {
        var ledger = Ledger(batch: 4, playback: 3, limit: 2);
        for (var i = 0; i < 4; i++) ledger.TryReserve(Node, Apple, "b" + i, null).Should().BeTrue($"batch {i}: T = max(B, limit) keeps B");
        ledger.TryReserve(Node, Apple, "b4", null).Should().BeFalse();
        ledger.TryReserve(Node, Apple, Chunk(1), null, SlotClass.Playback).Should().BeFalse("the device is full (T = 4)");
        SlotLedger.TotalCapacity(4, 3, 2).Should().Be(4);
        SlotLedger.TotalCapacity(1, 3, null).Should().Be(3, "one more than the library jobs, and room for the streams");
        SlotLedger.TotalCapacity(2, 3, null).Should().Be(3, "a 2-job GPU runs one stream beside them, not five encodes");
        SlotLedger.TotalCapacity(4, 3, null).Should().Be(5);
        SlotLedger.TotalCapacity(1, 3, 8).Should().Be(8);
        SlotLedger.TotalCapacity(0, 3, null).Should().Be(3, "a device disabled for batch still runs playback up to its own cap");
        SlotLedger.TotalCapacity(2, 3, 5, maxEncodes: 4).Should().Be(4, "Max encodes set by the user wins over the session limit");
        SlotLedger.TotalCapacity(3, 3, null, maxEncodes: 2).Should().Be(3, "never below the library jobs");
    }

    [Fact]
    public void Max_encodes_caps_library_jobs_and_streams_together()
    {
        var ledger = new SlotLedger((_, _) => 2, (_, _) => 3, (_, _) => null, _ => { }, (_, d) => d == Apple ? 4 : null);
        ledger.TotalDeviceCapacity(Node, Apple).Should().Be(4);
        ledger.TotalDeviceCapacity(Node, Cpu).Should().Be(3, "the default where none is set");
        ledger.TryReserve(Node, Apple, "b1", null).Should().BeTrue();
        ledger.TryReserve(Node, Apple, "b2", null).Should().BeTrue();
        ledger.TryReserve(Node, Apple, Chunk(1), null, SlotClass.Playback).Should().BeTrue();
        ledger.TryReserve(Node, Apple, Chunk(2), null, SlotClass.Playback).Should().BeTrue();
        ledger.TryReserve(Node, Apple, Chunk(3), null, SlotClass.Playback).Should().BeFalse("2 library jobs + 2 streams = Max encodes 4");
        ledger.Release("b1", ReleaseReason.Preempted);
        ledger.TryReserve(Node, Apple, Chunk(3), null, SlotClass.Playback).Should().BeTrue("a stopped library job's slot");
        ledger.TryReserve(Node, Apple, "b1", null).Should().BeFalse("library jobs never take a stream's slot");
    }

    [Fact]
    public void A_device_held_for_streams_keeps_their_peak_from_library_jobs_until_they_leave()
    {
        var now = new DateTime(2026, 11, 28, 20, 0, 0, DateTimeKind.Utc);
        var ledger = new SlotLedger((_, _) => 2, (_, _) => 3, (_, _) => null, _ => { }) { Clock = () => now };
        ledger.TryReserve(Node, Apple, "b1", null).Should().BeTrue();
        ledger.TryReserve(Node, Apple, "b2", null).Should().BeTrue();
        ledger.TryReserve(Node, Apple, Chunk(1), null, SlotClass.Playback).Should().BeTrue("Max encodes 3: two library jobs and one stream");
        // A second stream stops b2 and takes its slot.
        ledger.Release("b2", ReleaseReason.Preempted);
        ledger.TryReserve(Node, Apple, Chunk(2), null, SlotClass.Playback).Should().BeTrue();
        ledger.HoldForPlayback(Node, Apple, 2, TimeSpan.FromMinutes(2));
        ledger.IsHeldForPlayback(Node, Apple).Should().BeTrue();

        ledger.Release(Chunk(1), ReleaseReason.Completed);                     // between two chunks of each stream
        ledger.Release(Chunk(2), ReleaseReason.Completed);
        ledger.TryReserve(Node, Apple, "b2", null).Should().BeFalse("the stopped job does not restart while the streams play");
        ledger.UsedDeviceSlots(Node, Apple).Should().Be(2, "batch dispatch sees no headroom");
        ledger.TryReserve(Node, Apple, Chunk(3), null, SlotClass.Playback).Should().BeTrue("the streams take their slots back");
        ledger.TryReserve(Node, Apple, Chunk(4), null, SlotClass.Playback).Should().BeTrue();
        ledger.TryReserve(Node, Apple, Chunk(5), null, SlotClass.Playback).Should().BeFalse("Max encodes 3 is reached");

        ledger.Release(Chunk(3), ReleaseReason.Completed);
        ledger.Release(Chunk(4), ReleaseReason.Completed);
        now += TimeSpan.FromMinutes(1);
        ledger.TryReserve(Node, Apple, "b2", null).Should().BeFalse("a minute without a chunk: still held");
        now += TimeSpan.FromMinutes(1);
        ledger.IsHeldForPlayback(Node, Apple).Should().BeFalse("two quiet minutes: the streams left");
        ledger.TryReserve(Node, Apple, "b2", null).Should().BeTrue();
        ledger.TryReserve(Node, Cpu, "c1", null).Should().BeTrue("a hold covers its own device only");
    }

    /******************************************************************
     *  Playback only
     ******************************************************************/

    [Fact]
    public void Playback_reservations_need_a_chunk_id_a_playback_cap_and_a_free_total_slot()
    {
        var ledger = Ledger(batch: 1, playback: 3, limit: 4);
        ledger.TryReserve(Node, Apple, Guid.NewGuid().ToString(), null, SlotClass.Playback).Should().BeFalse("only mc_ chunk ids are playback work");
        for (var i = 0; i < 3; i++) ledger.TryReserve(Node, Apple, Chunk(i), "chunk", SlotClass.Playback).Should().BeTrue();
        ledger.TryReserve(Node, Apple, Chunk(9), null, SlotClass.Playback).Should().BeFalse("P = 3");
        ledger.UsedDeviceSlots(Node, Apple, SlotClass.Playback).Should().Be(3);
        ledger.UsedDeviceSlots(Node, Apple, SlotClass.Batch).Should().Be(0);
        ledger.UsedDeviceSlots(Node, Apple).Should().Be(0, "playback fits beside batch: batch sees its whole cap");
        ledger.TryReserve(Node, Apple, "batch-1", null).Should().BeTrue("T = 4");
        ledger.GetReservation(Chunk(0))!.Class.Should().Be(SlotClass.Playback);

        var none = Ledger(batch: 2, playback: 0);
        none.TryReserve(Node, Apple, Chunk(1), null, SlotClass.Playback).Should().BeFalse("P = 0: a closed gate or an old node");
        var ledgerWithoutPlaybackSlots = new SlotLedger((_, _) => 5, _ => { });
        ledgerWithoutPlaybackSlots.TryReserve(Node, Apple, Chunk(1), null, SlotClass.Playback).Should().BeFalse("the batch-only constructor books no playback");
    }

    [Theory]
    [InlineData("mc_0123456789ABCDEFabcdef", true)]
    [InlineData("mc_0123456789ABCDEFabcde", false)]
    [InlineData("mc_0123456789ABCDEFabcdef0", false)]
    [InlineData("mc-0123456789ABCDEFabcdef", false)]
    [InlineData("mc_0123456789ABCDEF-bcdef", false)]
    [InlineData("3f2b0c1e-8d57-4d2a-9b0e-6a8f3c2d1e00", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void Playback_job_ids_are_recognised_by_their_shape(string? id, bool playback)
        => SlotLedger.IsPlaybackJobId(id).Should().Be(playback);

    /******************************************************************
     *  Mixed
     ******************************************************************/

    [Fact]
    public void Batch_and_playback_share_a_session_limit_and_batch_sees_exactly_its_headroom()
    {
        // B = 2, P = 3, hardware limit 4.
        var ledger = Ledger(batch: 2, playback: 3, limit: 4);
        ledger.TryReserve(Node, Apple, Chunk(1), null, SlotClass.Playback).Should().BeTrue();
        ledger.TryReserve(Node, Apple, Chunk(2), null, SlotClass.Playback).Should().BeTrue();
        ledger.UsedDeviceSlots(Node, Apple).Should().Be(0, "2 playback + 2 batch fit under the limit");
        ledger.TryReserve(Node, Apple, Chunk(3), null, SlotClass.Playback).Should().BeTrue();
        ledger.UsedDeviceSlots(Node, Apple).Should().Be(1, "3 playback leave one slot of the 4: batch headroom 1");
        ClusterCapacityPolicy.HasFreeSlot([new HardwareDevice { DeviceId = Apple }], new NodeSettings
        {
            DeviceSettings = new() { [Apple] = new DeviceConcurrencySetting { MaxConcurrency = 2 } },
        }, isMaster: false, masterMusicConcurrency: null, d => ledger.UsedDeviceSlots(Node, d)).Should().BeTrue();
        ledger.TryReserve(Node, Apple, "batch-1", null).Should().BeTrue();
        ledger.UsedDeviceSlots(Node, Apple).Should().Be(2, "the device is full: batch sees no headroom");
        ClusterCapacityPolicy.HasFreeSlot([new HardwareDevice { DeviceId = Apple }], new NodeSettings
        {
            DeviceSettings = new() { [Apple] = new DeviceConcurrencySetting { MaxConcurrency = 2 } },
        }, isMaster: false, masterMusicConcurrency: null, d => ledger.UsedDeviceSlots(Node, d)).Should().BeFalse("dispatch must not even claim an item");
        ledger.TryReserve(Node, Apple, "batch-2", null).Should().BeFalse("the session limit binds batch too");
        ledger.TryReserve(Node, Apple, Chunk(4), null, SlotClass.Playback).Should().BeFalse("and playback");

        ledger.Release(Chunk(1), ReleaseReason.Completed);
        ledger.TryReserve(Node, Apple, "batch-2", null).Should().BeTrue("a finished chunk frees the shared slot");
        ledger.UsedDeviceSlots(Node, Apple).Should().Be(2);
        ledger.UsedDeviceSlots(Node, Apple, SlotClass.Batch).Should().Be(2);
        ledger.UsedDeviceSlots(Node, Apple, SlotClass.Playback).Should().Be(2);
    }

    [Fact]
    public void Without_a_session_limit_a_device_runs_one_more_than_its_library_jobs_and_at_least_its_streams()
    {
        var ledger = Ledger(batch: 1, playback: 3);
        ledger.TotalDeviceCapacity(Node, Cpu).Should().Be(3, "max(B + 1, P)");
        ledger.PlaybackDeviceCapacity(Node, Cpu).Should().Be(3);
        for (var i = 0; i < 3; i++) ledger.TryReserve(Node, Cpu, Chunk(i), null, SlotClass.Playback).Should().BeTrue();
        ledger.UsedDeviceSlots(Node, Cpu).Should().Be(1, "three streams fill the device: batch sees no headroom");
        ledger.TryReserve(Node, Cpu, "batch", null).Should().BeFalse("never overcommitted");

        var gpu = Ledger(batch: 2, playback: 3);
        gpu.TryReserve(Node, Apple, "b1", null).Should().BeTrue();
        gpu.TryReserve(Node, Apple, "b2", null).Should().BeTrue();
        gpu.TryReserve(Node, Apple, Chunk(1), null, SlotClass.Playback).Should().BeTrue("one stream beside two library jobs");
        gpu.TryReserve(Node, Apple, Chunk(2), null, SlotClass.Playback).Should().BeFalse("a second one needs a library job stopped");
    }

    [Fact]
    public void Batch_projections_phase_counts_progress_and_teardown_ignore_playback_rows()
    {
        var log = new List<string>();
        var ledger = Ledger(batch: 2, playback: 2, log: log);
        ledger.TryReserve(Node, Apple, "batch-1", "movie.mkv").Should().BeTrue();
        ledger.TryReserve(Node, Apple, Chunk(1), "chunk", SlotClass.Playback).Should().BeTrue();
        ledger.TransitionPhase(Chunk(1), SlotPhase.Encoding);
        ledger.TransitionPhase("batch-1", SlotPhase.Encoding);

        ledger.Snapshot(Node).Select(j => j.JobId).Should().Equal("batch-1");
        ledger.Snapshot(Node, SlotClass.Playback).Select(j => j.JobId).Should().Equal(Chunk(1));
        ledger.CountByPhase(SlotPhase.Encoding).Should().Be(1);
        ledger.CountByPhase(SlotPhase.Encoding, SlotClass.Playback).Should().Be(1);

        ledger.UpdateProgress(Chunk(1), 77, "Downloading");
        ledger.GetReservation(Chunk(1))!.Progress.Should().Be(0, "a heartbeat never edits a playback chunk");
        ledger.GetPhase(Chunk(1)).Should().Be(SlotPhase.Encoding);
        ledger.UpdateProgress("batch-1", 40, "Encoding");
        ledger.GetReservation("batch-1")!.Progress.Should().Be(40);

        ledger.Rekey(Chunk(1), Chunk(2));
        ledger.GetReservation(Chunk(2))!.Class.Should().Be(SlotClass.Playback, "a rekeyed row keeps its class");

        ledger.Clear();
        ledger.Contains("batch-1").Should().BeFalse("batch teardown clears batch rows");
        ledger.Contains(Chunk(2)).Should().BeTrue("and never cancels playback work, which its executor releases");
        ledger.Release(Chunk(2), ReleaseReason.Completed);
        ledger.Contains(Chunk(2)).Should().BeFalse();
        log.Should().ContainSingle(l => l.Contains(Chunk(2), StringComparison.Ordinal));
    }

    /******************************************************************
     *  Playback caps (ClusterCapacityPolicy)
     ******************************************************************/

    [Fact]
    public void Playback_caps_default_to_three_per_hardware_device_and_one_cpu_and_never_use_the_batch_cpu_rule()
    {
        var cpu = new HardwareDevice { DeviceId = Cpu, IsHardware = true };              // the transcoder's cpu device says "hardware"
        ClusterCapacityPolicy.PlaybackDeviceCapacity(cpu, null).Should().Be(1);
        ClusterCapacityPolicy.PlaybackDeviceCapacity(new HardwareDevice { DeviceId = Apple }, null).Should().Be(3);
        ClusterCapacityPolicy.PlaybackDeviceCapacity(new HardwareDevice { DeviceId = "nvidia" }, null).Should().Be(3);
        ClusterCapacityPolicy.PlaybackDeviceCapacity(new HardwareDevice { DeviceId = "music", IsHardware = false }, null).Should().Be(0);
        var settings = new Dictionary<string, PlaybackDeviceSetting>
        {
            [Cpu]      = new() { MaxConcurrency = 2 },
            [Apple]    = new() { MaxConcurrency = 99, MaxSessions = 0 },
            ["nvidia"] = new() { MaxSessions = 8 },
        };
        ClusterCapacityPolicy.PlaybackDeviceCapacity(cpu, settings).Should().Be(2, "the batch cpu cap of 1 is a batch rule");
        ClusterCapacityPolicy.EffectiveDeviceCapacity(cpu, null, isMaster: false, null).Should().Be(1, "batch keeps its own cpu rule");
        ClusterCapacityPolicy.PlaybackDeviceCapacity(new HardwareDevice { DeviceId = Apple }, settings).Should().Be(32, "clamped");
        ClusterCapacityPolicy.PlaybackDeviceCapacity(new HardwareDevice { DeviceId = "nvidia" }, settings).Should().Be(3, "only a session limit set");
        ClusterCapacityPolicy.PlaybackSessionLimit(settings, "nvidia").Should().Be(8);
        ClusterCapacityPolicy.PlaybackSessionLimit(settings, Apple).Should().Be(1, "clamped to ≥ 1");
        ClusterCapacityPolicy.PlaybackSessionLimit(settings, Cpu).Should().BeNull();
        ClusterCapacityPolicy.PlaybackSessionLimit(null, Cpu).Should().BeNull();
    }

    [Fact]
    public void A_remote_nodes_playback_cap_is_what_it_advertises_and_zero_without_an_advertisement()
    {
        var advert = new NodePlaybackCapabilities
        {
            AcceptsChunks = true,
            Devices       = [new NodePlaybackDevice { DeviceId = Apple, MaxConcurrency = 4, MaxSessions = 6 }, new NodePlaybackDevice { DeviceId = Cpu, MaxConcurrency = 1 }],
        };
        ClusterCapacityPolicy.AdvertisedPlaybackCapacity(advert, Apple).Should().Be(4);
        ClusterCapacityPolicy.AdvertisedPlaybackCapacity(advert, "nvidia").Should().Be(0);
        ClusterCapacityPolicy.AdvertisedSessionLimit(advert, Apple).Should().Be(6);
        ClusterCapacityPolicy.AdvertisedSessionLimit(advert, Cpu).Should().BeNull();
        ClusterCapacityPolicy.AdvertisedPlaybackCapacity(null, Apple).Should().Be(0, "an older node or a closed gate advertises nothing");
        advert.AcceptsChunks = false;
        ClusterCapacityPolicy.AdvertisedPlaybackCapacity(advert, Apple).Should().Be(0);
    }
}
