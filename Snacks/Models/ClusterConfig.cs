namespace Snacks.Models;

/// <summary>
///     Configuration for the distributed encoding cluster.
///     Persisted to disk as cluster.json and loaded on startup.
///     Controls whether this instance acts as a master coordinator,
///     a worker node, or runs standalone without clustering.
/// </summary>
public sealed class ClusterConfig
{
    /// <summary> Whether clustering is enabled. When false, all encoding is done locally. </summary>
    public bool Enabled { get; set; } = false;

    /// <summary>
    ///     Role of this instance: "standalone", "master", or "node".
    ///     <list type="bullet">
    ///       <item><description>standalone: No clustering, all encoding is local</description></item>
    ///       <item><description>master: Coordinates jobs, dispatches to worker nodes</description></item>
    ///       <item><description>node: Receives and processes jobs from a master</description></item>
    ///     </list>
    /// </summary>
    public string Role { get; set; } = "standalone";

    /// <summary>
    ///     Display name for this node in the cluster UI.
    ///     Defaults to the machine name.
    /// </summary>
    public string NodeName { get; set; } = Environment.MachineName;

    /// <summary>
    ///     Shared secret used for inter-node authentication.
    ///     All nodes in the cluster must have the same secret.
    ///     Transmitted as a SHA256 hash in discovery, plaintext in HTTP headers.
    /// </summary>
    public string SharedSecret { get; set; } = "";

    /// <summary>
    ///     Whether UDP broadcast discovery is enabled.
    ///     When true, nodes announce themselves on the local network
    ///     via UDP broadcast on port 6768 every 15 seconds.
    /// </summary>
    public bool AutoDiscovery { get; set; } = true;

    /// <summary>
    ///     Manually configured nodes — used when discovery is disabled
    ///     or nodes are on different subnets.
    /// </summary>
    public List<ManualNodeEntry> ManualNodes { get; set; } = new();

    /// <summary> Interval in seconds between heartbeat checks. Default: 10 seconds. </summary>
    public int HeartbeatIntervalSeconds { get; set; } = 10;

    /// <summary>
    ///     Seconds without a successful heartbeat before a node is marked unreachable.
    ///     Default: 30 seconds.
    /// </summary>
    public int NodeTimeoutSeconds { get; set; } = 30;

    /// <summary>
    ///     Seconds without a chunk arriving before the worker clears its receivingJobId.
    ///     Kept short (and independent of <see cref="NodeTimeoutSeconds"/>) so the worker
    ///     self-clears stale receive state between dispatch ticks if the master's cleanup
    ///     DELETE was lost. Default: 8 seconds.
    /// </summary>
    public int StaleReceiveTimeoutSeconds { get; set; } = 8;

    /// <summary>
    ///     Whether the master should also encode files locally.
    ///     When false, the master only dispatches jobs to worker nodes.
    /// </summary>
    public bool LocalEncodingEnabled { get; set; } = true;

    /// <summary>
    ///     Custom directory for storing temp files on worker nodes.
    ///     If null, defaults to %LOCALAPPDATA%/Snacks/work/remote-jobs.
    /// </summary>
    public string? NodeTempDirectory { get; set; }

    /// <summary>
    ///     URL of the master node (for worker nodes).
    ///     Example: "http://192.168.1.100:6767"
    /// </summary>
    public string? MasterUrl { get; set; }

    /// <summary>
    ///     Unique identifier for this node (GUID format).
    ///     Used to distinguish nodes during discovery and heartbeat.
    /// </summary>
    public string NodeId
    {
        get => _nodeId;
        set
        {
            _nodeId        = value;
            NodeIdAssigned = true;
        }
    }

    private string _nodeId = Guid.NewGuid().ToString();

    /// <summary>
    ///     Whether <see cref="NodeId"/> was assigned after construction — by code, or by the JSON deserializer because the
    ///     document carried a <c>nodeId</c> member. <see langword="false"/> means the value is the fresh GUID every new
    ///     instance mints, so <c>POST /api/cluster-admin/config</c> can tell a body that omits <c>nodeId</c> (keep the stored
    ///     identity) from one that names it. Never serialized.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    internal bool NodeIdAssigned { get; private set; }

    /// <summary>
    ///     Whether inter-node communication should use HTTPS.
    ///     When <see langword="false" />, the shared secret is transmitted in plaintext
    ///     over HTTP and a security warning is logged on startup.
    /// </summary>
    public bool UseHttps { get; set; } = false;

    /// <summary>
    ///     When true, master and node skip uploading/downloading the source and output
    ///     and instead read/write directly from a path both sides can see (e.g. an NFS
    ///     or SMB share). Symmetric flag — both sides must enable it. The master only
    ///     offers shared mode when its own flag is on; the node only honors a shared
    ///     dispatch when its own flag is on. If either side is off (or the node rejects
    ///     the path) the regular upload/download flow runs, so this is safe to flip on
    ///     without coordination.
    /// </summary>
    public bool SharedStorageEnabled { get; set; } = false;

    /// <summary>
    ///     Node-side allowlist of base directories the master may ask this node to read
    ///     source files from in shared mode. Empty list rejects all shared-mode dispatches
    ///     (fail closed). The check uses canonicalized prefix matching after symlink
    ///     resolution to defend against traversal and symlink-escape.
    ///     <para>Master ignores this field — it only applies on the receiving side.</para>
    /// </summary>
    public List<string> SharedStorageInputPaths { get; set; } = new();

    /// <summary>
    ///     Node-side allowlist of base directories the master may ask this node to write
    ///     final output into in shared mode. Separated from
    ///     <see cref="SharedStorageInputPaths"/> so a read-only NAS export can serve as
    ///     the source while output goes to a different writable location. Empty list
    ///     rejects all shared-mode dispatches.
    /// </summary>
    public List<string> SharedStorageOutputPaths { get; set; } = new();

    /// <summary>
    ///     Legacy single-pair path translation. Superseded by
    ///     <see cref="SharedStoragePathRewrites"/> — kept (and still honored) so
    ///     existing configs keep working; <see cref="EffectiveRewrites"/> folds it in.
    /// </summary>
    public string? SharedStoragePathRewriteFrom { get; set; }

    /// <summary> Companion to <see cref="SharedStoragePathRewriteFrom"/>. </summary>
    public string? SharedStoragePathRewriteTo { get; set; }

    /// <summary>
    ///     Path translations applied on the node before the shared-storage allowlist
    ///     checks. Lets the master see shares at one set of mount points while this
    ///     node sees them at others (e.g. master <c>/shared/movies</c> → node
    ///     <c>/mnt/nas/movies</c>, master <c>/shared/tv</c> → node <c>/mnt/nas2/tv</c>).
    ///     A node mounting MULTIPLE shares needs one entry per prefix — the old single
    ///     pair silently forced every second share back to upload mode.
    /// </summary>
    public List<SharedStorageRewrite> SharedStoragePathRewrites { get; set; } = new();

    /// <summary>
    ///     Whether this node runs playback transcode chunks for the master's optional media server:
    ///     together with cluster mode (role <c>node</c>; <c>master</c> is admitted for symmetry), a configured
    ///     <see cref="SharedSecret"/> and this switch, the node self-tests its playback encoders, advertises them in its
    ///     heartbeat and accepts chunk work. Off by default — then nothing playback-related runs, probes or is advertised,
    ///     and the property is not even written to <c>cluster.json</c>.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool AcceptPlaybackChunks { get; set; }

    /// <summary>
    ///     Per-device playback settings keyed by <see cref="HardwareDevice.DeviceId"/>: how many playback chunks may
    ///     run at once on the device (<c>PlaybackMaxConcurrency</c>; default 3 on a hardware device, 1 on <c>cpu</c>) and the
    ///     device's hardware session limit (default none). Read by this instance for its own devices — the master's local
    ///     playback encodes and, on a node, what the node advertises and enforces. Null (the default) = defaults everywhere;
    ///     not written to <c>cluster.json</c> while null.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, PlaybackDeviceSetting>? PlaybackDevices { get; set; }

    /// <summary>
    ///     Which encoders this node offers for playback chunks: <c>auto</c> (null, the default — the validated hardware
    ///     encoder where there is one, else libx264) or <c>software</c> (libx264 and software tone mappers only, keeping the
    ///     GPU for batch work). Not written to <c>cluster.json</c> while null.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? PlaybackEncoder { get; set; }

    /// <summary>
    ///     <see cref="PlaybackEncoder"/> normalised: <c>software</c> when it says so (any casing), else <c>auto</c>.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string EffectivePlaybackEncoder =>
        string.Equals(PlaybackEncoder?.Trim(), PlaybackEncoderSoftware, StringComparison.OrdinalIgnoreCase) ? PlaybackEncoderSoftware : PlaybackEncoderAuto;

    /// <summary>
    ///     A shallow copy with other playback-chunk settings — the master's settings for this node laid over its own
    ///     (<c>ClusterCapacityPolicy.OverlayMasterPlayback</c>). Never saved: <c>cluster.json</c> keeps the node's own values.
    /// </summary>
    /// <param name="acceptPlaybackChunks"> <see cref="AcceptPlaybackChunks"/> of the copy. </param>
    /// <param name="playbackDevices"> <see cref="PlaybackDevices"/> of the copy. </param>
    internal ClusterConfig WithPlayback(bool acceptPlaybackChunks, Dictionary<string, PlaybackDeviceSetting>? playbackDevices)
    {
        var copy = (ClusterConfig)MemberwiseClone();
        copy.AcceptPlaybackChunks = acceptPlaybackChunks;
        copy.PlaybackDevices      = playbackDevices;
        return copy;
    }

    /// <summary> <see cref="PlaybackEncoder"/> value: the validated hardware encoder where there is one. </summary>
    public const string PlaybackEncoderAuto = "auto";

    /// <summary> <see cref="PlaybackEncoder"/> value: software encoders and tone mappers only. </summary>
    public const string PlaybackEncoderSoftware = "software";

    /// <summary>
    ///     The rewrite list with the legacy single pair folded in (legacy last, so an
    ///     explicit list entry for the same prefix wins). Longest prefix first so
    ///     nested mounts resolve to the deepest match.
    /// </summary>
    public IReadOnlyList<SharedStorageRewrite> EffectiveRewrites()
    {
        var all = new List<SharedStorageRewrite>(SharedStoragePathRewrites);
        if (!string.IsNullOrEmpty(SharedStoragePathRewriteFrom) && SharedStoragePathRewriteTo != null)
            all.Add(new SharedStorageRewrite { From = SharedStoragePathRewriteFrom, To = SharedStoragePathRewriteTo });
        return all
            .Where(r => !string.IsNullOrEmpty(r.From) && r.To != null)
            .OrderByDescending(r => r.From.Length)
            .ToList();
    }
}

/// <summary>
///     Playback settings of one hardware device of this instance (<see cref="ClusterConfig.PlaybackDevices"/>). Both
///     values are optional; a missing one takes its default.
/// </summary>
public sealed class PlaybackDeviceSetting
{
    /// <summary>
    ///     Playback chunks this device runs at once (<c>PlaybackMaxConcurrency</c>, 0–32; 0 = none). Null = 3 on a hardware
    ///     device, 1 on <c>cpu</c>. Counted separately from the batch encodes' <c>MaxConcurrency</c>.
    /// </summary>
    public int? MaxConcurrency { get; set; }

    /// <summary>
    ///     The device's hardware session limit (1–64): batch encodes and playback chunks together never exceed it (e.g. the
    ///     encode-session limit of a consumer NVIDIA driver). Null = no limit beyond the two caps' sum. Never lowers the batch
    ///     cap itself: a batch-only device keeps its batch concurrency.
    /// </summary>
    public int? MaxSessions { get; set; }
}

/// <summary> One master-prefix → node-prefix translation for shared-storage dispatch. </summary>
public sealed class SharedStorageRewrite
{
    /// <summary> Path prefix as the master sees it. </summary>
    public string From { get; set; } = "";

    /// <summary> Equivalent path prefix on this node. </summary>
    public string To { get; set; } = "";
}

/// <summary>
///     Entry for a manually configured cluster node.
///     Used when UDP discovery is unavailable or nodes are on different subnets.
/// </summary>
public sealed class ManualNodeEntry
{
    /// <summary> Display name for this node in the UI. </summary>
    public string Name { get; set; } = "";

    /// <summary> Full HTTP URL of the node (e.g., "http://192.168.1.50:6767"). </summary>
    public string Url { get; set; } = "";
}
