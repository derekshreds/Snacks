using Snacks.Models;

namespace Snacks.Services.Updates;

/// <summary> Where this instance stands for updates. </summary>
public enum UpdateRole
{
    /// <summary> No cluster: its own settings apply. </summary>
    Standalone,

    /// <summary> A cluster master: its own settings apply and become every worker's policy. </summary>
    Master,

    /// <summary> A cluster worker: the master's policy applies, its own switches are ignored. </summary>
    Worker,
}

/// <summary> The update settings in effect for one instance, after the master's policy has been applied. </summary>
public sealed class EffectiveUpdateState
{
    /// <summary> The version this instance runs. </summary>
    public string CurrentVersion { get; init; } = "";

    /// <summary> Standalone, master or worker. </summary>
    public UpdateRole Role { get; init; }

    /// <summary> On a worker, the master whose policy applies ("" while no policy has arrived yet); null otherwise. </summary>
    public string? ManagedBy { get; init; }

    /// <summary> Whether the release check is on (a worker reports its master's switch; it never checks itself). </summary>
    public bool CheckEnabled { get; init; }

    /// <summary> Whether a desktop install may download and install updates by itself. </summary>
    public bool AutoUpdate { get; init; }

    /// <summary> Whether this instance itself sends the GitHub request. Only a standalone or master with the check on. </summary>
    public bool QueriesGitHub { get; init; }

    /// <summary> The latest release known: its own check's, or on a worker its master's. </summary>
    public string? LatestVersion { get; init; }

    /// <summary> The version to move to, or null when there is none newer. Capped at the master's major on a worker. </summary>
    public string? TargetVersion { get; init; }

    /// <summary> True when <see cref="TargetVersion"/> is newer than <see cref="CurrentVersion"/>. </summary>
    public bool UpdateAvailable => TargetVersion != null;

    /// <summary> On a worker, true when it runs an older version than its master. </summary>
    public bool BehindMaster { get; init; }
}

/// <summary>
///     The update rules, kept free of I/O so they can be tested on their own: what a master tells its workers, and what
///     applies on a standalone instance, a master and a worker.
/// </summary>
public static class UpdatePolicyResolver
{
    /// <summary>
    ///     The policy a master sends its workers. The target is the version the master runs or is updating to: the latest
    ///     release when the master updates itself to it (a desktop master with automatic updates on, a build that can replace
    ///     itself) and it has the master's major version; otherwise the master's own version — so behind a Docker, Unraid or
    ///     notice-only master, desktop workers move only when the master does. Never a newer major than the master's.
    /// </summary>
    /// <param name="settings"> The master's own switches. </param>
    /// <param name="masterVersion"> The version the master runs. </param>
    /// <param name="masterHostname"> The master's display name. </param>
    /// <param name="cache"> The master's last release-check answer (null when none). </param>
    /// <param name="masterUpdatesItself"> Whether the master itself installs the latest release (see above). </param>
    public static MasterUpdatePolicy BuildPolicyForWorkers(
        UpdateSettings settings, string masterVersion, string masterHostname, UpdateCheckCache? cache, bool masterUpdatesItself)
    {
        var latest = settings.CheckEnabled ? cache?.LatestVersion : null;
        var target = masterUpdatesItself
                     && latest != null
                     && ReleaseVersion.IsNewer(latest, masterVersion)
                     && ReleaseVersion.SameMajor(latest, masterVersion)
            ? latest
            : masterVersion;

        return new MasterUpdatePolicy
        {
            CheckEnabled   = settings.CheckEnabled,
            AutoUpdate     = settings.AutoUpdate,
            MasterVersion  = masterVersion,
            MasterHostname = masterHostname,
            LatestVersion  = latest,
            TargetVersion  = target,
        };
    }

    /// <summary>
    ///     Applies the version cap a worker enforces itself, whatever the master sent: a target with a newer major version
    ///     than the master's becomes the master's version, an older or unreadable one too. Null when the master's version is
    ///     unreadable as well.
    /// </summary>
    /// <param name="target"> The target the master sent. </param>
    /// <param name="masterVersion"> The version the master runs. </param>
    public static string? CapTarget(string? target, string? masterVersion)
    {
        var master = ReleaseVersion.Parse(masterVersion);
        var wanted = ReleaseVersion.Parse(target);
        if (master == null) return null;
        if (wanted == null) return master.Value.ToString();
        if (wanted.Value.Major > master.Value.Major) return master.Value.ToString();
        if (wanted.Value < master.Value) return master.Value.ToString();
        return wanted.Value.ToString();
    }

    /// <summary> Resolves the settings in effect for one instance. </summary>
    /// <param name="role"> Standalone, master or worker. </param>
    /// <param name="localSettings"> This instance's own switches (ignored on a worker). </param>
    /// <param name="masterPolicy"> On a worker, the last policy its master sent (null before the first). </param>
    /// <param name="localCache"> This instance's own release-check answer (never used on a worker). </param>
    /// <param name="currentVersion"> The version this instance runs. </param>
    public static EffectiveUpdateState Resolve(
        UpdateRole role,
        UpdateSettings localSettings,
        MasterUpdatePolicy? masterPolicy,
        UpdateCheckCache? localCache,
        string currentVersion)
    {
        if (role == UpdateRole.Worker)
        {
            // A worker never checks GitHub and never acts on its own switches: without a policy from its master it only
            // waits, with notice-only behaviour.
            if (masterPolicy == null)
            {
                return new EffectiveUpdateState
                {
                    CurrentVersion = currentVersion,
                    Role           = role,
                    ManagedBy      = "",
                };
            }

            var capped = CapTarget(masterPolicy.TargetVersion ?? masterPolicy.MasterVersion, masterPolicy.MasterVersion);
            return new EffectiveUpdateState
            {
                CurrentVersion = currentVersion,
                Role           = role,
                ManagedBy      = masterPolicy.MasterHostname ?? "",
                CheckEnabled   = masterPolicy.CheckEnabled,
                AutoUpdate     = masterPolicy.AutoUpdate,
                QueriesGitHub  = false,
                LatestVersion  = masterPolicy.LatestVersion,
                TargetVersion  = ReleaseVersion.IsNewer(capped, currentVersion) ? capped : null,
                BehindMaster   = ReleaseVersion.IsNewer(masterPolicy.MasterVersion, currentVersion),
            };
        }

        var check  = localSettings.CheckEnabled;
        var latest = check ? localCache?.LatestVersion : null;
        return new EffectiveUpdateState
        {
            CurrentVersion = currentVersion,
            Role           = role,
            ManagedBy      = null,
            CheckEnabled   = check,
            // Installing by itself needs to know what the latest release is.
            AutoUpdate     = check && localSettings.AutoUpdate,
            QueriesGitHub  = check,
            LatestVersion  = latest,
            TargetVersion  = ReleaseVersion.IsNewer(latest, currentVersion) ? ReleaseVersion.Parse(latest)!.Value.ToString() : null,
        };
    }
}
