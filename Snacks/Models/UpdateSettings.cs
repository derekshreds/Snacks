namespace Snacks.Models;

/// <summary>
///     The release-check and automatic-update switches, saved in <c>{workdir}/config/updates.json</c>. On a cluster
///     master they are also the policy every joined worker follows; on a joined worker they are ignored while it is in
///     the cluster (the master's <see cref="MasterUpdatePolicy"/> applies instead).
/// </summary>
public sealed class UpdateSettings
{
    /// <summary>
    ///     Whether Snacks asks GitHub for its latest release (at most every 12 hours). On by default. The request carries a
    ///     generic User-Agent and nothing that identifies the user, the host or the install.
    /// </summary>
    public bool CheckEnabled { get; set; } = true;

    /// <summary>
    ///     Whether the desktop app downloads and installs updates by itself. Off by default (opt-in). Docker, Unraid and
    ///     manual installs never update themselves; for them the setting only reaches desktop workers through the policy.
    /// </summary>
    public bool AutoUpdate { get; set; }
}

/// <summary>
///     The last answer of the release check, saved in <c>{workdir}/config/update-check.json</c> so the 12-hour limit and
///     the notice survive restarts.
/// </summary>
public sealed class UpdateCheckCache
{
    /// <summary> The latest release's version without the leading <c>v</c> (e.g. <c>3.1.0</c>); null before any answer. </summary>
    public string? LatestVersion { get; set; }

    /// <summary> The latest release's tag (e.g. <c>v3.1.0</c>). </summary>
    public string? LatestTag { get; set; }

    /// <summary> The release page, always under <c>https://github.com/derekshreds/Snacks/releases/</c>. </summary>
    public string? ReleaseUrl { get; set; }

    /// <summary> When GitHub says the release was published. </summary>
    public DateTime? PublishedAtUtc { get; set; }

    /// <summary> When the last successful answer arrived. </summary>
    public DateTime? CheckedAtUtc { get; set; }

    /// <summary> When the last request was sent, answered or not. The 12-hour limit counts from here. </summary>
    public DateTime? LastAttemptUtc { get; set; }
}

/// <summary>
///     What a cluster master tells its workers about updates. Sent on the secret-authenticated cluster channel: the
///     <c>cluster-state</c> poll of a joined worker, and the reply that turns away a worker of another major version.
/// </summary>
public sealed class MasterUpdatePolicy
{
    /// <summary> Whether the master's release check is on (workers never run their own). </summary>
    public bool CheckEnabled { get; set; } = true;

    /// <summary> Whether desktop workers may download and install updates by themselves. </summary>
    public bool AutoUpdate { get; set; }

    /// <summary> The version the master runs. </summary>
    public string MasterVersion { get; set; } = "";

    /// <summary> The master's display name, for "Managed by the master (…)". </summary>
    public string MasterHostname { get; set; } = "";

    /// <summary> The latest release the master's check found, or null (check off, or not answered yet). </summary>
    public string? LatestVersion { get; set; }

    /// <summary>
    ///     The version workers may update to: the latest release when it has the master's major version (the master is
    ///     updating to it as well), otherwise the master's own version. Never a newer major than the master's, so a worker
    ///     can never update itself out of the cluster.
    /// </summary>
    public string? TargetVersion { get; set; }
}

/// <summary> A handshake this instance turned away because the peer runs another major version. </summary>
public sealed class RejectedClusterNode
{
    /// <summary> The peer's node id. </summary>
    public string NodeId { get; set; } = "";

    /// <summary> The peer's display name. </summary>
    public string Hostname { get; set; } = "";

    /// <summary> The address the handshake came from. </summary>
    public string IpAddress { get; set; } = "";

    /// <summary> The peer's port. </summary>
    public int Port { get; set; }

    /// <summary> The peer's role ("node" or "master"). </summary>
    public string Role { get; set; } = "";

    /// <summary> The version the peer reported (empty when it reported none). </summary>
    public string Version { get; set; } = "";

    /// <summary> How the peer was installed (see <see cref="ClusterNode.InstallKind"/>). </summary>
    public string InstallKind { get; set; } = "";

    /// <summary> Why it could not join, worded for the dashboard. </summary>
    public string Reason { get; set; } = "";

    /// <summary> When the peer last tried. </summary>
    public DateTime LastAttemptUtc { get; set; }
}
