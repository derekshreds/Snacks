namespace Snacks.Models;

/// <summary>
///     Per-node settings stored on the master, keyed by <see cref="ClusterNode.NodeId"/>.
///     Controls dispatch routing constraints and per-node encoding overrides.
///     Persisted to node-settings.json so settings survive node disconnect/reconnect.
/// </summary>
public sealed class NodeSettings
{
    /// <summary> The NodeId (GUID) this settings entry applies to. </summary>
    public string NodeId { get; set; } = "";

    /// <summary> Optional friendly display name for this node (overrides hostname in the UI). </summary>
    public string? DisplayName { get; set; }

    /// <summary>
    ///     When true, only 4K jobs are dispatched to this node.
    ///     Non-4K jobs will skip this node during worker selection.
    /// </summary>
    public bool? Only4K { get; set; }

    /// <summary>
    ///     When true, 4K jobs are never dispatched to this node.
    ///     Mutually exclusive with <see cref="Only4K"/>.
    /// </summary>
    public bool? Exclude4K { get; set; }

    /// <summary>
    ///     Encoding settings that override the global (and folder-level) defaults
    ///     when this specific node processes a job. Null fields inherit from the
    ///     resolved folder/global options.
    /// </summary>
    public EncoderOptionsOverride? EncodingOverrides { get; set; }

    /// <summary>
    ///     Per-hardware-device dispatch settings keyed by
    ///     <see cref="HardwareDevice.DeviceId"/>. Lets a user enable/disable a
    ///     device entirely or cap how many simultaneous jobs the master may
    ///     send to that device. Devices not listed inherit the worker's
    ///     reported defaults.
    /// </summary>
    public Dictionary<string, DeviceConcurrencySetting>? DeviceSettings { get; set; }

    /// <summary>
    ///     Optional weekly schedule of windows during which this node may
    ///     accept new transcode dispatches. Null or empty means the node is
    ///     always available (the original behavior). Evaluated against the
    ///     master's local clock; in-flight jobs run to completion regardless.
    /// </summary>
    public List<ScheduleWindow>? Schedule { get; set; }

    /// <summary>
    ///     Per-node opt-out for shared-storage dispatch. <see langword="true"/> forces
    ///     the master to fall back to upload/download for this node even when the
    ///     cluster-wide <c>SharedStorageEnabled</c> is on — useful for off-LAN nodes
    ///     that don't have the shared mount. Null = inherit cluster default.
    /// </summary>
    public bool? DisableSharedStorage { get; set; }

    /// <summary>
    ///     Whether the node runs playback chunks for the master's media server. Set by the master and pushed to the node
    ///     with the cluster state it polls; null = the node's own <c>acceptPlaybackChunks</c> (as before the master managed it).
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public bool? AcceptPlaybackChunks { get; set; }
}

/// <summary>
///     One allowed-to-transcode window in a node's weekly schedule. Times
///     are "HH:mm" strings in master local time; <see cref="End"/> ≤ <see cref="Start"/>
///     is treated as a window that wraps past midnight (e.g. 22:00–06:00).
///     An "00:00" → "00:00" window means the full 24 hours of each listed day.
/// </summary>
public sealed class ScheduleWindow
{
    /// <summary> Days the window is active on. An empty list means the window never fires. </summary>
    public List<DayOfWeek> Days { get; set; } = new();

    /// <summary> Start of window as "HH:mm", master local time. </summary>
    public string Start { get; set; } = "00:00";

    /// <summary> End of window as "HH:mm". If End ≤ Start the window wraps to the next day. </summary>
    public string End { get; set; } = "00:00";
}

/// <summary>
///     Per-device dispatch policy. Stored under
///     <see cref="NodeSettings.DeviceSettings"/> and applied by the master when
///     enumerating available slots on a worker.
/// </summary>
public sealed class DeviceConcurrencySetting
{
    /// <summary>
    ///     When <see langword="false"/>, the master never dispatches a job to
    ///     this device — useful to force everything onto a beefier GPU even if
    ///     the iGPU is technically available.
    /// </summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    ///     Slot capacity override ("Library jobs", <c>B</c>). When <see langword="null"/>, the master uses
    ///     the device's reported <see cref="HardwareDevice.DefaultConcurrency"/>.
    /// </summary>
    public int? MaxConcurrency { get; set; }

    /// <summary>
    ///     "Max encodes" (<c>T</c>, 1–64): library jobs and stream chunks together never exceed it. Null = the device's
    ///     hardware session limit when one is known, else one more than its library jobs (at least its streams).
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public int? MaxEncodes { get; set; }

    /// <summary> "Streams" (<c>P</c>, 0–32): playback chunks at once. Null = the node's own setting, else 3 (cpu 1). </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public int? Streams { get; set; }
}

/// <summary>
///     Container for all per-node settings. Serialized to node-settings.json.
/// </summary>
public sealed class NodeSettingsConfig
{
    /// <summary> Per-node settings keyed by NodeId. </summary>
    public Dictionary<string, NodeSettings> Nodes { get; set; } = new();
}
