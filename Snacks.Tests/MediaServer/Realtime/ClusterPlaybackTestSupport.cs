using Snacks.MediaServer.Playback.Decisions;
using Snacks.MediaServer.Playback.Encoders;
using Snacks.MediaServer.Playback.Ffmpeg;
using Snacks.MediaServer.Realtime.Node;
using Snacks.Models;
using Snacks.Services;
using Snacks.Services.Cluster;

namespace Snacks.Tests.MediaServer.Realtime;

/// <summary> A cluster stand-in for the node playback runtime and the master's node directory. Synthetic names only. </summary>
internal sealed class FakeClusterPlaybackHost : IClusterPlaybackHost
{
    public FakeClusterPlaybackHost(string workDirectory) => WorkDirectory = workDirectory;

    public ClusterConfig Config { get; private set; } = new();

    public event Action? ConfigApplied;

    public List<HardwareDevice> Devices { get; } = [new HardwareDevice { DeviceId = "cpu", IsHardware = true }];

    public IReadOnlyList<HardwareDevice> LocalDevices => Devices;

    public List<ClusterNode> NodeList { get; } = [];

    public IReadOnlyCollection<ClusterNode> Nodes => NodeList;

    public string WorkDirectory { get; }

    /// <summary> The master URL a node would heartbeat to (media-source URLs are built from it). </summary>
    public string? MasterUrl { get; set; }

    /// <summary> Nodes the master offers no shared storage to (the per-node <c>DisableSharedStorage</c>). </summary>
    public HashSet<string> NoSharedStorage { get; } = new(StringComparer.Ordinal);

    public bool OffersSharedStorageTo(string nodeId) => Config.SharedStorageEnabled && !NoSharedStorage.Contains(nodeId);

    /// <summary> Installs <paramref name="config"/> and raises ConfigApplied, as ClusterService does after a save. </summary>
    public void Apply(ClusterConfig config)
    {
        Config = config;
        ConfigApplied?.Invoke();
    }

    /// <summary> A node configuration whose playback gate is open. </summary>
    public static ClusterConfig OpenNode(string? encoder = null) => new()
    {
        Enabled = true, Role = "node", NodeId = "node-synthetic", NodeName = "synthetic-node", SharedSecret = "synthetic-secret",
        AcceptPlaybackChunks = true, PlaybackEncoder = encoder,
    };
}

/// <summary> Fixed environments and self-test stubs for the node runtime (no ffmpeg runs). </summary>
internal static class NodePlaybackFakes
{
    public const string BuildHash = "0123456789abcdef";

    public static PlaybackEnvironment Software { get; } = new(
        new PlaybackCapabilities { H264Encoder = PlaybackEncoders.Libx264, Overlay = true },
        "ffmpeg version synthetic-1", new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "overlay", "trim", "setparams", "zscale", "tonemap", "drawtext" }, BuildHash);

    public static PlaybackEnvironment VideoToolbox { get; } = new(
        new PlaybackCapabilities { H264Encoder = PlaybackEncoders.VideoToolboxH264, HevcEncoder = PlaybackEncoders.VideoToolboxHevc, Overlay = true },
        "ffmpeg version synthetic-1", new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "overlay", "scale_vt", "hwdownload", "trim" }, BuildHash);

    /// <summary> Options whose environment probe is <paramref name="environment"/> (counted) and whose self-tests record passes. </summary>
    public static NodePlaybackOptions Options(PlaybackEnvironment environment, Action? probed = null, bool pass = true) => new()
    {
        EnvironmentOverride = (_, _) => { probed?.Invoke(); return Task.FromResult(environment); },
        HwAccelsOverride    = _ => Task.FromResult<IReadOnlyList<string>>(["videotoolbox"]),
        SelfTestOverride    = (registry, _) =>
        {
            foreach (var encoder in NodePlaybackAdvertisementBuilder.OfferedEncoders(environment))
            {
                var id = environment.SignatureOf(encoder).Id;
                registry.Record(new EncoderSelfTest(id, encoder, pass, pass, pass && encoder != PlaybackEncoders.VideoToolboxHevc,
                                                    pass ? "avc1.64001e" : null, pass ? null : "synthetic failure", DateTime.UtcNow, 7));
                registry.RecordSpeed(new SpeedKey(id, "synthetic", PlaybackEncoders.IsHevc(encoder) ? "1080-hevc" : "1080-h264", "plain"), 4.5);
            }
            return Task.CompletedTask;
        },
    };

    public static NodePlaybackRuntime Runtime(FakeClusterPlaybackHost host, NodePlaybackOptions options, out ClusterPlaybackAdvertisement advertisement,
                                              out NodePlaybackActivity activity, IPlaybackBinaries? binaries = null)
    {
        advertisement = new ClusterPlaybackAdvertisement();
        activity      = new NodePlaybackActivity();
        return new NodePlaybackRuntime(host, advertisement, activity, new FfmpegCapabilityService(), options, binaries: binaries);
    }
}
