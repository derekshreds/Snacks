using Snacks.Models;

namespace Snacks.Services.Updates;

/// <summary> One node's line in the master's update overview. </summary>
public sealed class NodeVersionStatus
{
    public string  NodeId            { get; init; } = "";
    public string  Hostname          { get; init; } = "";
    public string  Role              { get; init; } = "";
    public string  Version           { get; init; } = "";
    public string  InstallKind       { get; init; } = "";

    /// <summary> Runs another version than the master (the dashboard's "version differs" badge). </summary>
    public bool    DiffersFromMaster { get; init; }

    /// <summary> Runs an older version than the master. </summary>
    public bool    BehindMaster      { get; init; }

    /// <summary> Runs an older version than the latest release the master's check found. </summary>
    public bool    BehindLatest      { get; init; }

    /// <summary> Was turned away at its handshake (another major version); <see cref="Reason"/> says why. </summary>
    public bool    Rejected          { get; init; }
    public string? Reason            { get; init; }

    /// <summary> What to do about it, in one sentence. </summary>
    public string  HowToUpdate       { get; init; } = "";

    /// <summary> The command to run (Docker installs only). </summary>
    public string? UpdateCommand     { get; init; }

    /// <summary> True when the node will update itself (a desktop worker under a master that allows it). </summary>
    public bool    UpdatesItself     { get; init; }

    /// <summary> What the node reports it is doing about its update (<see cref="WorkerUpdateStates"/>), or null. </summary>
    public string? UpdateState       { get; init; }
}

/// <summary> The master's update overview: which nodes differ from it, which are behind, which could not join. </summary>
public sealed class ClusterVersionReport
{
    public string  MasterVersion        { get; init; } = "";
    public string? LatestVersion        { get; init; }

    /// <summary> The version workers are sent to (see <see cref="MasterUpdatePolicy.TargetVersion"/>). </summary>
    public string? TargetVersion        { get; init; }

    /// <summary> The master itself runs an older version than the latest release. </summary>
    public bool    MasterBehindLatest   { get; init; }

    /// <summary> Every node that differs from the master, is behind, or was turned away — in that order of urgency. </summary>
    public List<NodeVersionStatus> Nodes { get; init; } = new();

    /// <summary>
    ///     Builds the overview. Pure: the master's version, the latest release (null when unknown or the check is off), the
    ///     registered nodes, the turned-away handshakes and whether desktop workers may update themselves.
    /// </summary>
    public static ClusterVersionReport Build(
        string masterVersion,
        string? latestVersion,
        string? targetVersion,
        IEnumerable<ClusterNode> nodes,
        IEnumerable<RejectedClusterNode> rejected,
        bool workersAutoUpdate,
        string? masterNodeId = null)
    {
        var lines = new List<NodeVersionStatus>();

        foreach (var node in nodes)
        {
            if (masterNodeId != null && node.NodeId == masterNodeId) continue;
            if (node.Role == "master") continue;

            // Recovered entries carry no version until their next handshake: nothing to say about them yet.
            if (string.IsNullOrEmpty(node.Version)) continue;

            var differs      = ReleaseVersion.Differs(node.Version, masterVersion);
            var behindMaster = ReleaseVersion.IsNewer(masterVersion, node.Version);
            var behindLatest = latestVersion != null && ReleaseVersion.IsNewer(latestVersion, node.Version);
            if (!differs && !behindMaster && !behindLatest) continue;

            lines.Add(Line(node.NodeId, node.Hostname, node.Role, node.Version, node.InstallKind,
                           differs, behindMaster, behindLatest, rejected: false, reason: null, workersAutoUpdate, targetVersion,
                           node.UpdateState, node.UpdateVersion, node.UpdateEncodes, node.SelfUpdates));
        }

        foreach (var r in rejected)
        {
            lines.Add(Line(r.NodeId, r.Hostname, r.Role, r.Version, r.InstallKind,
                           differs: true,
                           behindMaster: ReleaseVersion.IsNewer(masterVersion, r.Version),
                           behindLatest: latestVersion != null && ReleaseVersion.IsNewer(latestVersion, r.Version),
                           rejected: true, reason: r.Reason, workersAutoUpdate, targetVersion));
        }

        return new ClusterVersionReport
        {
            MasterVersion      = masterVersion,
            LatestVersion      = latestVersion,
            TargetVersion      = targetVersion,
            MasterBehindLatest = latestVersion != null && ReleaseVersion.IsNewer(latestVersion, masterVersion),
            Nodes              = lines
                .OrderByDescending(l => l.Rejected)
                .ThenByDescending(l => l.BehindMaster)
                .ThenBy(l => l.Hostname, StringComparer.OrdinalIgnoreCase)
                .ToList(),
        };
    }

    private static NodeVersionStatus Line(
        string nodeId, string hostname, string role, string version, string? installKind,
        bool differs, bool behindMaster, bool behindLatest, bool rejected, string? reason,
        bool workersAutoUpdate, string? targetVersion,
        string? updateState = null, string? updateVersion = null, int? updateEncodes = null, bool selfUpdates = false)
    {
        var kind    = InstallKind.Normalize(installKind) ?? "";
        // A worker that installs updates itself (the desktop app, a container with the in-container updater) moves only to
        // the master's target: when that is newer than what it runs.
        var self    = kind == InstallKind.Desktop || selfUpdates;
        var updates = self && workersAutoUpdate && ReleaseVersion.IsNewer(targetVersion, version);
        var name    = string.IsNullOrWhiteSpace(hostname) ? nodeId : hostname;
        var to      = updateVersion ?? targetVersion;
        string how;
        if (!rejected && updateState == WorkerUpdateStates.WindingDown)
        {
            var n = updateEncodes ?? 0;
            how = n > 0
                ? $"Updating to v{to}: finishing {n} encode{(n == 1 ? "" : "s")}, then restarting. It takes no new work meanwhile."
                : $"Updating to v{to}: restarting now.";
        }
        else if (!rejected && updateState == WorkerUpdateStates.Installing)
        {
            how = $"Installing v{to}…";
        }
        else if (!rejected && updateState == WorkerUpdateStates.NeedsClick)
        {
            how = $"v{to} is downloaded and needs a click on {name}: open Snacks there and click Restart (Windows asks for an administrator's OK).";
        }
        else if (!rejected && updateState == WorkerUpdateStates.Downloading)
        {
            how = $"Downloading v{to}…";
        }
        else if (!rejected && updateState == WorkerUpdateStates.NeedsImage)
        {
            how = $"v{to} needs a new image. {InstallKind.HowToUpdate(kind)}";
        }
        else if (!rejected && updateState == WorkerUpdateStates.RolledBack)
        {
            how = $"The update to v{to} did not start; it went back to v{version}.";
        }
        else if (self)
        {
            if (updates)
                how = $"Updates itself to v{targetVersion} when no transcode is running.";
            else if (workersAutoUpdate)
                how = "Follows the master: it updates itself when the master moves to a newer version.";
            else
                how = "Automatic updates are off: turn them on in Settings → System → Updates, or update it on that machine.";
        }
        else if (kind.Length == 0)
        {
            how = "Update it the way it was installed.";
        }
        else
        {
            how = InstallKind.HowToUpdate(kind);
        }

        return new NodeVersionStatus
        {
            NodeId            = nodeId,
            Hostname          = hostname,
            Role              = role,
            Version           = version,
            InstallKind       = kind,
            DiffersFromMaster = differs,
            BehindMaster      = behindMaster,
            BehindLatest      = behindLatest,
            Rejected          = rejected,
            Reason            = reason,
            HowToUpdate       = how,
            // A node that updates itself, or is already updating, needs no command; one that needs a new image does.
            UpdateCommand     = rejected || updateState == WorkerUpdateStates.NeedsImage || (updateState == null && !self) ? InstallKind.UpdateCommand(kind) : null,
            UpdatesItself     = updates,
            UpdateState       = rejected ? null : updateState,
        };
    }
}
