using Snacks.MediaServer.Playback.Encoders;
using Snacks.MediaServer.Playback.Engine;
using Snacks.MediaServer.Playback.Ffmpeg;
using Snacks.MediaServer.Playback.Keyframes;
using Snacks.MediaServer.Playback.Planning;
using Snacks.MediaServer.Realtime;
using Snacks.Models;
using Snacks.Services.Slots;

namespace Snacks.Tests.MediaServer.Realtime;

/// <summary> A node list the test edits (placement reads it like the master's node directory). </summary>
internal sealed class FakeNodeSource : IClusterPlaybackNodeSource
{
    private readonly object _gate = new();
    private readonly List<ClusterPlaybackNode> _nodes = [];

    public IReadOnlyList<ClusterPlaybackNode> Nodes
    {
        get { lock (_gate) return _nodes.ToList(); }
    }

    public void Set(ClusterPlaybackNode node)
    {
        lock (_gate)
        {
            _nodes.RemoveAll(n => n.NodeId == node.NodeId);
            _nodes.Add(node);
            _nodes.Sort((a, b) => string.CompareOrdinal(a.NodeId, b.NodeId));
        }
    }

    public void Remove(string nodeId)
    {
        lock (_gate) _nodes.RemoveAll(n => n.NodeId == nodeId);
    }

    /// <summary> The master's directory found <paramref name="nodeId"/> lost. </summary>
    public event Action<string>? NodeLost;

    public void RaiseLost(string nodeId) => NodeLost?.Invoke(nodeId);

    /// <summary> The master's directory found <paramref name="nodeId"/> back after it was lost. </summary>
    public event Action<string>? NodeRecovered;

    public void RaiseRecovered(string nodeId) => NodeRecovered?.Invoke(nodeId);
}

/// <summary>
///     A master with chunk placement for tests: a fake cluster host (master config, this host's devices), a node list, a
///     real <see cref="SlotLedger"/> whose playback caps come from the nodes' advertisements (and the master's local cap), a
///     mutable clock and settings. Synthetic names only.
/// </summary>
internal sealed class PlacementCluster
{
    public const string MasterId = "master-synthetic";

    public PlacementCluster(string workDir, int localCap = 2, PlaybackEncoderRegistry? encoders = null, ClusterChunkPlacementOptions? options = null,
                            Func<string, string, int>? libraryJobs = null, IStreamPreemption? preemption = null)
    {
        Host = new FakeClusterPlaybackHost(workDir);
        Host.Apply(new ClusterConfig { Enabled = true, Role = "master", NodeId = MasterId, NodeName = "master-host", SharedSecret = "synthetic-secret" });
        Host.Devices.Clear();
        Host.Devices.Add(new HardwareDevice { DeviceId = "cpu", IsHardware = true });
        Host.Devices.Add(new HardwareDevice { DeviceId = "apple", IsHardware = true });
        LocalCap = localCap;
        Ledger = new SlotLedger(libraryJobs ?? ((_, _) => 0), PlaybackCap, (n, d) => SessionLimit?.Invoke(n, d), _ => { }, (n, d) => MaxEncodes?.Invoke(n, d))
        {
            Clock = () => Now,
        };
        Options = options ?? new ClusterChunkPlacementOptions();
        Options.Clock = () => Now;
        Placement = new ClusterChunkPlacement(Host, Nodes, encoders, () => Ledger, () => new ClusterPlacementSettings(LocalEnabled, LocalCap, Running), Options,
                                              preemption: preemption == null ? null : () => preemption);
    }

    /// <summary> Hardware session limits of (node, device) (null = none). </summary>
    public Func<string, string, int?>? SessionLimit { get; set; }

    /// <summary> Max encodes of (node, device) the user set (null = the default). </summary>
    public Func<string, string, int?>? MaxEncodes { get; set; }

    public FakeClusterPlaybackHost Host { get; }

    public FakeNodeSource Nodes { get; } = new();

    public SlotLedger Ledger { get; }

    public ClusterChunkPlacementOptions Options { get; }

    public ClusterChunkPlacement Placement { get; }

    public DateTime Now { get; set; } = new(2026, 10, 31, 20, 0, 0, DateTimeKind.Utc);

    public bool LocalEnabled { get; set; } = true;

    /// <summary> Whether the media server runs (the dashboard's playback slots exist only then). </summary>
    public bool Running { get; set; } = true;

    public int LocalCap { get; set; }

    private int PlaybackCap(string nodeId, string deviceId)
    {
        if (nodeId == MasterId) return LocalCap;
        return Nodes.Nodes.FirstOrDefault(n => n.NodeId == nodeId)?.Advertisement.Devices.FirstOrDefault(d => d.DeviceId == deviceId)?.MaxConcurrency ?? 0;
    }

    /// <summary> Adds (or replaces) a ready, compatible node with <paramref name="encoders"/> heard from now. </summary>
    public ClusterPlaybackNode AddNode(string id, IEnumerable<NodePlaybackEncoder> encoders, int slots = 3, Action<NodePlaybackCapabilities>? tweak = null,
                                       DateTime? heartbeat = null, NodeStatus status = NodeStatus.Online, bool compatible = true)
    {
        var list = encoders.ToList();
        var advert = new NodePlaybackCapabilities
        {
            ProtocolVersion = ClusterPlaybackProtocol.Version, CompatibilityId = ClusterPlaybackProtocol.CompatibilityId, AcceptsChunks = true,
            State = "ready", Overlay = true, Filters = ["overlay", "bwdif", "zscale", "tonemap", "scale_vt", "hwdownload"],
            Encoders = list, TestedAt = new DateTime(2026, 10, 31, 19, 0, 0, DateTimeKind.Utc),
            Devices = list.Select(e => e.DeviceId).Distinct().Select(d => new NodePlaybackDevice { DeviceId = d, MaxConcurrency = slots }).ToList(),
            ToneMappers = [new NodePlaybackToneMapper { Mapper = "zscale", SoftwareFrames = true }],
        };
        tweak?.Invoke(advert);
        var node = new ClusterPlaybackNode(id, id + "-host", advert, compatible, heartbeat ?? Now, "127.0.0.1", 6990, status);
        Nodes.Set(node);
        return node;
    }

    /// <summary> A heartbeat of <paramref name="nodeId"/> now (its advertisement unchanged). </summary>
    public void Heartbeat(string nodeId)
    {
        var node = Nodes.Nodes.First(n => n.NodeId == nodeId);
        Nodes.Set(node with { LastHeartbeat = Now });
    }

    public static NodePlaybackEncoder Encoder(string encoder, string? signature = null, bool reliable = true, double speed = 6, bool usable = true) => new()
    {
        SignatureId = signature ?? ("sig-" + encoder), Encoder = encoder, Codec = PlaybackEncoders.IsHevc(encoder) ? "hevc" : "h264",
        DeviceId = ClusterPlaybackProtocol.ClusterDeviceOf(encoder)!, Usable = usable, ForcedIdrReliable = reliable, InitStable = true,
        TestedAt = new DateTime(2026, 10, 31, 19, 0, 0, DateTimeKind.Utc),
        Speeds = new Dictionary<string, double> { ["1080-h264"] = speed, ["720-h264"] = speed * 1.8, ["480-h264"] = speed * 3, ["1080-hevc"] = speed * 0.8 },
    };

    public static VideoTranscodeSpec Rung1080(string encoder = PlaybackEncoders.VideoToolboxH264) => new()
    {
        Encoder = encoder, Width = 1920, Height = 1080, Bitrate = 8_000_000, Level = PlaybackEncoders.IsHevc(encoder) ? "4.0" : "4.0",
    };

    public static SegmentPlan Plan(int segments = 60, double every = 4)
    {
        var index = new KeyframeIndex
        {
            FileId = 1, Size = 1, Mtime = 1, Source = KeyframeIndexSource.PacketScan,
            Keyframes = Enumerable.Range(0, segments).Select(i => i * every).ToArray(),
        };
        return SegmentPlanner.Copy(index, segments * every);
    }

    public static PlaybackInput Input(int fileId = 1) => new(new SourceVersion(fileId, 1000, 1), Path.Combine(Path.GetTempPath(), $"snacks-placement-{fileId}.mkv"));

    public static RenditionDescriptor Open(VideoTranscodeSpec? rung = null, int fileId = 1)
        => RenditionDescriptor.ForTranscode(Input(fileId), Plan(), rung ?? Rung1080(), "ffmpeg synthetic", open: true);

    public static RenditionDescriptor Pinned(VideoTranscodeSpec? rung = null, int fileId = 1)
        => RenditionDescriptor.ForTranscode(Input(fileId), Plan(), rung ?? Rung1080(), "ffmpeg synthetic");

    public ChunkPlacementResult Place(RenditionDescriptor rendition, int start = 0, int end = 8, bool urgent = false, string? id = null, bool mayPreempt = false)
        => Placement.TryPlace(new ChunkPlacementRequest(id ?? ChunkWork.NewId(), rendition, start, end, urgent, "1080-h264-sdr", 2, mayPreempt));
}

/// <summary>
///     Streams first, without a transcoder: library jobs (batch rows of the ledger) with the progress and guards a test gives
///     them, and the ones placement stopped.
/// </summary>
internal sealed class FakeStreamPreemption : IStreamPreemption
{
    /// <summary> Progress of each library job; a job absent here may not be stopped (finishing, uploading …). </summary>
    public Dictionary<string, int> Progress { get; } = new(StringComparer.Ordinal);

    /// <summary> Jobs stopped, in order. </summary>
    public List<string> Stopped { get; } = [];

    public bool CanPreempt(SlotReservation row, out int progress)
        => Progress.TryGetValue(row.JobId, out progress) && !Stopped.Contains(row.JobId);

    public bool Preempt(SlotReservation row)
    {
        if (Stopped.Contains(row.JobId)) return false;
        Stopped.Add(row.JobId);
        return true;
    }
}
