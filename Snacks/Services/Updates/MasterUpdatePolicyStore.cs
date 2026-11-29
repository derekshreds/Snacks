using System.Text.Json;
using Snacks.Models;

namespace Snacks.Services.Updates;

/// <summary>
///     A worker's copy of its master's update policy and, when the master turned it away for its version, the reason.
///     Filled from the secret-authenticated cluster channel (the <c>cluster-state</c> poll and the handshake reply) and
///     kept in <c>{workdir}/config/master-update-policy.json</c>, so a worker that restarts keeps following its master
///     before the first poll answers. Without a file path it lives in memory only (tests).
/// </summary>
public sealed class MasterUpdatePolicyStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented               = true,
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy        = JsonNamingPolicy.CamelCase,
    };

    private readonly string? _path;
    private readonly object  _lock = new();
    private Snapshot _current = new();

    /// <summary> Creates the store; <paramref name="path"/> null keeps it in memory. </summary>
    public MasterUpdatePolicyStore(string? path)
    {
        _path = path;
        if (path == null || !File.Exists(path)) return;
        try
        {
            _current = JsonSerializer.Deserialize<Snapshot>(File.ReadAllText(path), JsonOptions) ?? new Snapshot();
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "Updates: could not read the saved master update policy");
        }
    }

    /// <summary> The master's last policy, or null before the first one arrived. </summary>
    public MasterUpdatePolicy? Policy { get { lock (_lock) return _current.Policy; } }

    /// <summary> When <see cref="Policy"/> arrived. </summary>
    public DateTime? ReceivedAtUtc { get { lock (_lock) return _current.ReceivedAtUtc; } }

    /// <summary> Why the master last turned this worker away for its version, or null once it accepts it. </summary>
    public string? VersionRejection { get { lock (_lock) return _current.VersionRejection; } }

    /// <summary>
    ///     The master's base URL from the last handshake this worker completed with it: an address it trusts for a later
    ///     probe (ClusterDiscoveryService.IsTrustedMasterAddress). Null before the first.
    /// </summary>
    public string? MasterAddress { get { lock (_lock) return _current.MasterAddress; } }

    /// <summary> Records the master address of a completed handshake. </summary>
    public void SetMasterAddress(string baseUrl)
    {
        lock (_lock)
        {
            if (_current.MasterAddress == baseUrl) return;
            _current = new Snapshot { Policy = _current.Policy, ReceivedAtUtc = _current.ReceivedAtUtc, VersionRejection = _current.VersionRejection, MasterAddress = baseUrl };
            Save();
        }
    }

    /// <summary> Records a policy received from the master. </summary>
    public void SetPolicy(MasterUpdatePolicy policy)
    {
        ArgumentNullException.ThrowIfNull(policy);
        lock (_lock)
        {
            if (Same(_current.Policy, policy)) { _current.ReceivedAtUtc = DateTime.UtcNow; return; }
            _current = new Snapshot { Policy = policy, ReceivedAtUtc = DateTime.UtcNow, VersionRejection = _current.VersionRejection, MasterAddress = _current.MasterAddress };
            Save();
        }
    }

    /// <summary> Records (or, with null, clears) the master's version rejection of this worker. </summary>
    public void SetVersionRejection(string? reason)
    {
        lock (_lock)
        {
            if (_current.VersionRejection == reason) return;
            _current = new Snapshot { Policy = _current.Policy, ReceivedAtUtc = _current.ReceivedAtUtc, VersionRejection = reason, MasterAddress = _current.MasterAddress };
            Save();
        }
    }

    /// <summary> Forgets everything (the instance left the cluster). </summary>
    public void Clear()
    {
        lock (_lock)
        {
            if (_current.Policy == null && _current.VersionRejection == null && _current.MasterAddress == null) return;
            _current = new Snapshot();
            Save();
        }
    }

    private static bool Same(MasterUpdatePolicy? a, MasterUpdatePolicy b) =>
        a != null && JsonSerializer.Serialize(a, JsonOptions) == JsonSerializer.Serialize(b, JsonOptions);

    private void Save()
    {
        if (_path == null) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            var tmp = _path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(_current, JsonOptions));
            File.Move(tmp, _path, overwrite: true);
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "Updates: could not save the master update policy");
        }
    }

    private sealed class Snapshot
    {
        public MasterUpdatePolicy? Policy           { get; set; }
        public DateTime?           ReceivedAtUtc    { get; set; }
        public string?             VersionRejection { get; set; }
        public string?             MasterAddress    { get; set; }
    }
}
