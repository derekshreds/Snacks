using FluentAssertions;
using Snacks.MediaServer.Library.Probing;
using Snacks.MediaServer.Playback.Decisions;
using Snacks.MediaServer.Playback.Ffmpeg;
using Snacks.MediaServer.Playback.Sessions;
using Xunit;

namespace Snacks.Tests.MediaServer.Realtime;

/// <summary>
///     Cross-node admission: devices are (node, device) — a session's top rung is
///     homed on the device with the most headroom, each within its share of throughput; the master's NIC carries client egress,
///     the source reads of token nodes and (with a limit) node → master ingest; beyond capacity a lower rung or
///     <c>503 capacity</c>, as before; a released reservation frees its home. Synthetic devices and speeds.
/// </summary>
public sealed class ClusterAdmissionTests
{
    private static DeviceProfile Profile() => DeviceProfile.Normalize(new DeviceProfileRequest
    {
        DirectPlay = new DirectPlayProfileRequest { Containers = ["mp4"], VideoCodecs = ["h264"], AudioCodecs = ["aac"] },
        Mse = new MseProfileRequest { VideoCodecs = [new() { Codec = "h264", MaxLevel = 52 }], AudioCodecs = ["aac"] },
        Hdr = [], MaxWidth = 1920, MaxHeight = 1080, MaxAudioChannels = 2, AudioTrackSwitching = true,
    }, out _)!;

    /// <summary> A 1080p MPEG-2 file at 20 Mb/s (always transcoded: 1080/720/480). </summary>
    private static PlaybackSource Mpeg2() => new()
    {
        FileId = 1, Container = "matroska", DurationSeconds = 600, Bitrate = 20_000_000, VideoCodec = "mpeg2video", Width = 1920, Height = 1080,
        BitDepth = 8, PixelFormat = "yuv420p", FrameRate = 24, Audio = [new StoredAudioStream { Index = 1, Codec = "aac", Channels = 2, Default = true, Profile = "LC" }],
    };

    private static PlaybackDecision Decide() => PlaybackDecider.Decide(Mpeg2(), Profile(), new PlaybackOptions(), new PlaybackCapabilities { H264Encoder = PlaybackEncoders.VideoToolboxH264 });

    private static string Ids(PlaybackDecision decision) => string.Join(",", decision.Variants.Select(v => v.Id));

    /// <summary> Admission over <paramref name="devices"/> (each speed applies to the 1080 rung; lower rungs are twice and five times as fast). </summary>
    private static PlaybackAdmissionController Controller(IReadOnlyList<AdmissionDevice> devices, int percent = 70, long limitMbps = 0)
        => new(() => new AdmissionBudget(percent / 100.0, limitMbps * 1_000_000, 1L << 40, 160),
               (rung, _) => devices.Select(d => d with { Speed = rung.Height >= 1080 ? d.Speed : rung.Height >= 720 ? d.Speed * 2 : d.Speed * 5 }).ToList());

    [Fact]
    public void Sessions_spread_over_every_device_of_the_cluster_and_beyond_it_get_a_lower_rung_then_capacity()
    {
        var admission = Controller([new AdmissionDevice("videotoolbox", 7), new AdmissionDevice("node-a/apple", 7, Remote: true),
                                    new AdmissionDevice("node-b/apple", 3.5, Remote: true)]);
        var decision = Decide();
        var homes = new List<string?>();
        var admitted = new List<AdmissionResult>();
        for (var i = 0; i < 20; i++)
        {
            var result = admission.Admit(decision, Mpeg2());
            if (!result.Admitted) break;
            admitted.Add(result);
            homes.Add(admission.Describe(result.Reservation)!.Device);
        }
        // 0.7 / (1/7) = 4.9 → 4 sessions on each 7× device, 0.7 / (1/3.5) = 2.45 → 2 on the 3.5× one: 10 at 1080p, then lower rungs.
        admitted.Take(10).Should().OnlyContain(r => Ids(r.Decision) == "1080,720,480" && r.LimitedBy == null);
        homes.Take(10).GroupBy(h => h).ToDictionary(g => g.Key!, g => g.Count())
             .Should().BeEquivalentTo(new Dictionary<string, int> { ["videotoolbox"] = 4, ["node-a/apple"] = 4, ["node-b/apple"] = 2 },
                                      "each session goes where most headroom is left");
        admitted.Skip(10).Should().OnlyContain(r => r.LimitedBy == "encode" && r.Decision.Variants[0].Height < 1080, "then the ladder shrinks from the top");
        var refused = admission.Admit(decision, Mpeg2());
        refused.Admitted.Should().BeFalse("every device's share is spent");
        refused.LimitedBy.Should().Be("encode");

        // The most headroom, not the first device listed: a slower device first in the list still loses the first session.
        var reordered = Controller([new AdmissionDevice("node-b/apple", 3.5, Remote: true), new AdmissionDevice("node-a/apple", 7, Remote: true)]);
        reordered.Describe(reordered.Admit(decision, Mpeg2()).Reservation)!.Device.Should().Be("node-a/apple");

        admitted[0].Reservation!.Dispose();
        var again = admission.Admit(decision, Mpeg2());
        Ids(again.Decision).Should().Be("1080,720,480", "a released reservation frees its home device at once");
        admission.Describe(again.Reservation)!.Device.Should().Be(homes[0]);
    }

    [Fact]
    public void A_token_node_costs_the_masters_upload_its_source_rate_and_a_shared_one_does_not()
    {
        // 1080p 8 Mb/s rung + 160 kb/s audio: the client's 8.16 Mb/s; a token node also pulls the 20 Mb/s source while it encodes.
        var admission = Controller([new AdmissionDevice("node-token/apple", 7, Remote: true, SourceEgress: true),
                                    new AdmissionDevice("node-shared/apple", 3.5, Remote: true)], limitMbps: 40);
        var first = admission.Admit(Decide(), Mpeg2());
        var share = admission.Describe(first.Reservation)!;
        share.Device.Should().Be("node-token/apple", "the most headroom");
        share.EgressBitsPerSecond.Should().Be(first.Decision.Variants[0].Transcode!.Bitrate + 160_000 + 20_000_000, "client egress + the source's rate");
        share.IngressBitsPerSecond.Should().Be(first.Decision.Variants[0].Transcode!.Bitrate, "its segments come back over the master's NIC");

        var second = admission.Admit(Decide(), Mpeg2());
        var next = admission.Describe(second.Reservation)!;
        next.Device.Should().Be("node-shared/apple", "another 28 Mb/s through the token node no longer fits 40 Mb/s; the shared node needs none");
        next.EgressBitsPerSecond.Should().Be(second.Decision.Variants[0].Transcode!.Bitrate + 160_000);
        admission.Snapshot().IngressBitsPerSecond.Should().Be(share.IngressBitsPerSecond + next.IngressBitsPerSecond);
    }

    [Fact]
    public void Node_ingest_is_reported_and_the_masters_NIC_limit_lowers_rungs_whatever_device_encodes()
    {
        var admission = Controller([new AdmissionDevice("node-a/apple", 50, Remote: true)], limitMbps: 20);
        var results = Enumerable.Range(0, 4).Select(_ => admission.Admit(Decide(), Mpeg2())).ToList();
        results.Should().Contain(r => r.LimitedBy == "bandwidth", "the NIC, not the encoders, limits here");
        admission.Snapshot().IngressBitsPerSecond.Should().Be(results.Where(r => r.Admitted).Sum(r => r.Decision.Variants[0].Transcode!.Bitrate),
                                                              "each node-encoded session's top rung comes back over the NIC");
        var unlimited = Controller([new AdmissionDevice("node-a/apple", 50, Remote: true)]);
        Enumerable.Range(0, 4).Select(_ => unlimited.Admit(Decide(), Mpeg2())).Should().OnlyContain(r => r.Admitted && r.LimitedBy == null,
                                                                                                     "without a limit ingest is reported, never budgeted");
    }

    [Fact]
    public void Without_any_device_a_transcode_is_refused_for_encode()
    {
        var admission = Controller([]);
        var refused = admission.Admit(Decide(), Mpeg2());
        refused.Admitted.Should().BeFalse("local encoding is off and no node can make the rung");
        refused.LimitedBy.Should().Be("encode");
    }
}
