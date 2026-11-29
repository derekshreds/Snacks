namespace Snacks.Models;

/// <summary>
///     Represents a node in the distributed encoding cluster.
///     Tracks identity, status, capabilities, and current workload.
///     Nodes can be discovered via UDP broadcast or configured manually.
/// </summary>
public sealed class ClusterNode
{
    /// <summary> Unique identifier for this node (GUID format). </summary>
    public string NodeId { get; set; } = Guid.NewGuid().ToString();

    /// <summary> Display name for this node (usually the machine name). </summary>
    public string Hostname { get; set; } = "";

    /// <summary> IP address for HTTP communication with this node. </summary>
    public string IpAddress { get; set; } = "";

    /// <summary> HTTP port this node is listening on (default: 6767). </summary>
    public int Port { get; set; } = 6767;

    /// <summary> Role of this node: "master" or "node". </summary>
    public string Role { get; set; } = "standalone";

    /// <summary> Current operational status of this node. </summary>
    public NodeStatus Status { get; set; } = NodeStatus.Online;

    /// <summary> Software version running on this node. </summary>
    public string Version { get; set; } = "";

    /// <summary>
    ///     How the node was installed — <c>desktop</c>, <c>docker</c>, <c>unraid</c> or <c>manual</c> — which decides how
    ///     it is updated (see <see cref="Snacks.Services.Updates.InstallKind"/>). Empty from nodes older than this field.
    /// </summary>
    public string InstallKind { get; set; } = "";

    /// <summary> UTC timestamp of the last successful heartbeat. </summary>
    public DateTime LastHeartbeat { get; set; } = DateTime.UtcNow;

    /// <summary> UTC timestamp when this node first joined the cluster. </summary>
    public DateTime RegisteredAt { get; set; } = DateTime.UtcNow;

    /// <summary>
    ///     Hardware and software capabilities of this node.
    ///     Used by the master for intelligent job dispatch.
    /// </summary>
    public WorkerCapabilities? Capabilities { get; set; }

    /// <summary>
    ///     ID of the first occupied slot's job. Convenience accessor kept in
    ///     sync with the head of <see cref="ActiveJobs"/> for UI bindings
    ///     that want a single value; the authoritative per-slot list is
    ///     <see cref="ActiveJobs"/>.
    /// </summary>
    public string? ActiveWorkItemId { get; set; }

    /// <summary> Display name of the file in the first occupied slot. </summary>
    public string? ActiveFileName { get; set; }

    /// <summary> Encoding progress percentage (0–100) for the first active job. </summary>
    public int ActiveProgress { get; set; }

    /// <summary>
    ///     All in-flight remote jobs on this node, one entry per occupied
    ///     slot. Maintained by the master from heartbeat reports plus
    ///     optimistic book-keeping on dispatch.
    /// </summary>
    public List<ActiveJobInfo> ActiveJobs { get; set; } = new();

    /// <summary> Total number of jobs successfully completed by this node. </summary>
    public int CompletedJobs { get; set; }

    /// <summary> Total number of jobs that failed on this node. </summary>
    public int FailedJobs { get; set; }

    /// <summary> Whether this node is paused and not accepting new jobs. </summary>
    public bool IsPaused { get; set; }

    /// <summary>
    ///     Whether this node is winding down for an update (or installing it): it takes no new jobs until it restarts. From
    ///     its heartbeat; never the user's pause.
    /// </summary>
    public bool IsUpdating { get; set; }

    /// <summary>
    ///     The node's own update state from its heartbeat — <c>downloading</c>, <c>needs-click</c> (Windows: a person has to
    ///     click Restart on that machine), <c>winding-down</c> or <c>installing</c> — or null when there is none to report.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? UpdateState { get; set; }

    /// <summary> The version <see cref="UpdateState"/> is about. </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? UpdateVersion { get; set; }

    /// <summary> Whether the node installs updates itself (from its heartbeat): the desktop app or a self-updating container. </summary>
    public bool SelfUpdates { get; set; }

    /// <summary> While winding down: how many encodes it is still finishing. </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public int? UpdateEncodes { get; set; }

    /// <summary>
    ///     Transient (master-computed) flag indicating that the current
    ///     wall-clock time falls outside this node's configured schedule
    ///     windows. Set on every dispatch tick and on settings save, and
    ///     ridden along with each <c>WorkerUpdated</c> broadcast so the
    ///     dashboard can render an "Off-schedule" badge without needing
    ///     its own clock or schedule logic. Always <see langword="false"/>
    ///     when no schedule is configured.
    /// </summary>
    public bool OffSchedule { get; set; }
}

/// <summary>
///     Describes the hardware and software capabilities of a cluster node.
///     Used by the master for intelligent job dispatch — matching jobs to
///     nodes with the right GPU, encoders, and disk space.
/// </summary>
public sealed class WorkerCapabilities : System.Text.Json.Serialization.IJsonOnDeserialized
{
    /// <summary>
    ///     Advanced-video wire protocol understood by this worker. Missing on older
    ///     workers and therefore deserializes as zero; current workers advertise 1.
    /// </summary>
    // Deliberately defaults to 0: payloads from pre-advanced workers omit this
    // property and must not be mistaken for protocol-v1 peers.
    public int AdvancedVideoProtocolVersion { get; set; }

    /// <summary> Detected GPU vendor: "nvidia", "intel", "amd", or "none". </summary>
    public string? GpuVendor { get; set; }

    /// <summary>
    ///     List of FFmpeg encoder names supported by this node.
    ///     Includes both software (libx265, libx264, libsvtav1)
    ///     and hardware encoders (hevc_nvenc, hevc_vaapi, etc.).
    /// </summary>
    public List<string> SupportedEncoders { get; set; } = new();

    /// <summary> Operating system platform: "Windows", "macOS", or "Linux". </summary>
    public string OsPlatform { get; set; } = "";

    /// <summary>
    ///     Available disk space in bytes on the partition used for temp files.
    ///     Used to reject jobs that would exceed available space.
    /// </summary>
    public long AvailableDiskSpaceBytes { get; set; }

    /// <summary>
    ///     Whether this node can accept new jobs.
    ///     False when busy, paused, or processing a remote job.
    /// </summary>
    public bool CanAcceptJobs { get; set; } = true;

    /// <summary>
    ///     Hardware devices this node can drive concurrently. Each device contributes its
    ///     <see cref="HardwareDevice.DefaultConcurrency"/> slots to the master's
    ///     dispatch pool, optionally overridden by
    ///     <see cref="NodeSettings.DeviceSettings"/>.
    ///
    ///     <para>On the wire this is one entry per vendor — what masters that predate
    ///     cards understand. A reader of this build replaces it with <see cref="Cards"/>
    ///     when the sender included them, so in memory it holds one entry per card.</para>
    /// </summary>
    public List<HardwareDevice> Devices { get; set; } = new();

    /// <summary>
    ///     One entry per card (<c>intel:00:02.0</c>, <c>nvidia:1</c>, …) plus the
    ///     <c>cpu</c> and <c>music</c> devices. Null — and then not serialised — from
    ///     nodes that predate cards; a master only sends card ids to nodes that send these.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public List<HardwareDevice>? Cards { get; set; }

    /// <summary> Makes <see cref="Devices"/> the per-card list when <see cref="Cards"/> carries one. </summary>
    public void PreferCards()
    {
        if (Cards is { Count: > 0 }) Devices = Cards;
    }

    /// <inheritdoc />
    void System.Text.Json.Serialization.IJsonOnDeserialized.OnDeserialized()
    {
        Devices ??= new();
        PreferCards();
    }

    /// <summary>
    ///     Whether this node implements the music transcoding pipeline. Defaults
    ///     to <see langword="true"/> for any node running this version or later.
    ///     Pre-pivot worker builds deserialize this from a missing JSON field as
    ///     <see langword="false"/>, so the master automatically routes music jobs
    ///     only to nodes that can actually run them.
    /// </summary>
    public bool SupportsMusic { get; set; } = true;

    /// <summary>
    ///     What the node offers for playback transcode chunks (<see cref="NodePlaybackCapabilities"/>). Null — and then
    ///     not serialised at all — unless the node's playback gate is open, so a transcoder-only cluster exchanges exactly the
    ///     payload it always did. Not part of the batch routing signature: playback results never wake batch dispatch.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public NodePlaybackCapabilities? Playback { get; set; }
}

/// <summary> Operational status of a cluster node. </summary>
public enum NodeStatus
{
    /// <summary> Node is online and available for work. </summary>
    Online,

    /// <summary> Node is actively processing a job. </summary>
    Busy,

    /// <summary> Master is uploading a job to this node. </summary>
    Uploading,

    /// <summary> Master is downloading a completed job from this node. </summary>
    Downloading,

    /// <summary> Node has been gracefully taken offline. </summary>
    Offline,

    /// <summary>
    ///     Node has not responded to heartbeats within the timeout period.
    ///     Will be removed from the cluster after 5 minutes.
    /// </summary>
    Unreachable,

    /// <summary> Node is paused by user request and not accepting new jobs. </summary>
    Paused
}
