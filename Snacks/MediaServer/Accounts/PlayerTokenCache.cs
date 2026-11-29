namespace Snacks.MediaServer.Accounts;

/// <summary> Bounds of <see cref="PlayerTokenCache"/>. </summary>
public sealed class PlayerTokenCacheOptions
{
    /// <summary> How long a validated token is trusted without a database read (invalidation never waits for it). </summary>
    public TimeSpan TimeToLive { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary> Entries kept at most. </summary>
    public int MaxEntries { get; init; } = 4096;
}

/// <summary> One validated access token as the cache holds it. </summary>
/// <param name="TokenId"> <see cref="Data.PlayerAccessToken.Id"/>. </param>
/// <param name="UserId"> The active profile. </param>
/// <param name="DeviceId"> The device that minted it. </param>
/// <param name="UserVersion"> The profile's <see cref="Data.PlayerUser.Version"/> when validated. </param>
/// <param name="DeviceVersion"> The device's <see cref="Data.PlayerDevice.Version"/> when validated. </param>
/// <param name="ExpiresAt"> Token expiry (UTC). </param>
/// <param name="PinVerified"> Whether the PIN was entered when it was minted. </param>
/// <param name="HouseholdScoped"> Whether the device may switch household profiles. </param>
/// <param name="Policy"> The profile's visibility policy when validated. </param>
public sealed record CachedAccessToken(int TokenId, int UserId, int DeviceId, int UserVersion, int DeviceVersion, DateTime ExpiresAt,
                                       bool PinVerified, bool HouseholdScoped, PlayerViewerPolicy Policy);

/// <summary>
///     In-memory validation cache for access tokens, keyed by token hash, so the hot path (every player request, every
///     playlist/segment request later) costs no database read. Each entry records the profile's and device's
///     <c>Version</c>; the cache also tracks the latest known version of every user/device, and a hit whose versions are
///     not current is a miss. Security changes call <see cref="UserChanged"/>/<see cref="DeviceChanged"/>/… <b>after</b>
///     their database commit: that records the new version and evicts at once, so the very next request re-reads the
///     database — nothing waits for <see cref="PlayerTokenCacheOptions.TimeToLive"/>.
///     <para>Fill race: a validation that read the database before a concurrent change committed must not cache its stale
///     result. Callers capture <see cref="Generation"/> before reading and pass it to <see cref="Store"/>, which drops the
///     entry if a newer user/device version is already known, if a user/device/delete/clear invalidation happened in
///     between, or if tokens <em>of that token's device</em> were deleted in between (a profile switch, the per-profile
///     token cap). Those device-scoped deletions bump no version and are frequent, so they only stamp their own device:
///     a switch on one device never stops other devices' tokens from being cached.</para>
///     <para>Bounded: at most <see cref="PlayerTokenCacheOptions.MaxEntries"/> entries, and the version and device-stamp
///     maps are pruned to what cached entries still reference once they grow past four times that (the prune refuses
///     every read in flight, so nothing stale is cached because an entry was forgotten).</para>
/// </summary>
public sealed class PlayerTokenCache
{
    private readonly Dictionary<string, (CachedAccessToken Token, DateTime CachedAt)> _entries = new(StringComparer.Ordinal);
    private readonly Dictionary<int, int>  _userVersions   = new();
    private readonly Dictionary<int, int>  _deviceVersions = new();
    private readonly Dictionary<int, long> _deviceStamps   = new();
    private readonly Lock                    _lock = new();
    private readonly PlayerTokenCacheOptions _options;
    private long _generation;    // moves on every invalidation; what readers capture
    private long _globalStamp;   // _generation at the last invalidation that concerns every reader

    /// <summary> Creates the cache. </summary>
    /// <param name="options"> Bounds. </param>
    public PlayerTokenCache(PlayerTokenCacheOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options;
    }

    /// <summary> Changes on every invalidation; capture before a database read, pass to <see cref="Store"/>. </summary>
    public long Generation
    {
        get { lock (_lock) return _generation; }
    }

    /// <summary> Entries held (tests, diagnostics). </summary>
    internal int Count
    {
        get { lock (_lock) return _entries.Count; }
    }

    /// <summary> Users, devices and device stamps remembered beside the entries (tests, diagnostics). </summary>
    internal int TrackedIds
    {
        get { lock (_lock) return _userVersions.Count + _deviceVersions.Count + _deviceStamps.Count; }
    }

    /// <summary> A still-valid entry for <paramref name="tokenHash"/>, or <see langword="null"/> (miss). </summary>
    /// <param name="tokenHash"> SHA-256 hex of the token. </param>
    /// <param name="now"> Current UTC time. </param>
    public CachedAccessToken? TryGet(string tokenHash, DateTime now)
    {
        lock (_lock)
        {
            if (!_entries.TryGetValue(tokenHash, out var hit)) return null;
            var token = hit.Token;
            if (now - hit.CachedAt >= _options.TimeToLive || token.ExpiresAt <= now
                || (_userVersions.TryGetValue(token.UserId, out var user) && user != token.UserVersion)
                || (_deviceVersions.TryGetValue(token.DeviceId, out var device) && device != token.DeviceVersion))
            {
                _entries.Remove(tokenHash);
                return null;
            }
            return token;
        }
    }

    /// <summary>
    ///     Caches a token validated from the database, unless an invalidation happened since <paramref name="generationAtRead"/>
    ///     or a newer user/device version is already known (then the read may predate a commit and is not cached).
    /// </summary>
    /// <param name="tokenHash"> SHA-256 hex of the token. </param>
    /// <param name="token"> The validated token. </param>
    /// <param name="generationAtRead"> <see cref="Generation"/> captured before the database read. </param>
    /// <param name="now"> Current UTC time. </param>
    /// <returns> Whether it was cached (false = treat the read as possibly stale). </returns>
    public bool Store(string tokenHash, CachedAccessToken token, long generationAtRead, DateTime now)
    {
        ArgumentNullException.ThrowIfNull(token);
        lock (_lock)
        {
            if (_globalStamp > generationAtRead) return false;
            if (_deviceStamps.TryGetValue(token.DeviceId, out var stamp) && stamp > generationAtRead) return false;
            if (_userVersions.TryGetValue(token.UserId, out var user) && user > token.UserVersion) return false;
            if (_deviceVersions.TryGetValue(token.DeviceId, out var device) && device > token.DeviceVersion) return false;

            _userVersions[token.UserId]     = token.UserVersion;
            _deviceVersions[token.DeviceId] = token.DeviceVersion;
            if (_entries.Count >= _options.MaxEntries) Trim(now);
            _entries[tokenHash] = (token, now);
            if (_userVersions.Count + _deviceVersions.Count + _deviceStamps.Count > 4 * Math.Max(1, _options.MaxEntries)) PruneMaps();
            return true;
        }
    }

    /******************************************************************
     *  Invalidation (call after the database commit)
     ******************************************************************/

    /// <summary> The profile's version is now <paramref name="newVersion"/>: every cached token of it is invalid. </summary>
    /// <param name="userId"> The profile. </param>
    /// <param name="newVersion"> Its committed <see cref="Data.PlayerUser.Version"/>. </param>
    public void UserChanged(int userId, int newVersion)
    {
        lock (_lock)
        {
            _globalStamp = ++_generation;
            _userVersions[userId] = _userVersions.TryGetValue(userId, out var known) ? Math.Max(known, newVersion) : newVersion;
            RemoveWhere(token => token.UserId == userId);
        }
    }

    /// <summary> The device's version is now <paramref name="newVersion"/>: every cached token minted on it is invalid. </summary>
    /// <param name="deviceId"> The device. </param>
    /// <param name="newVersion"> Its committed <see cref="Data.PlayerDevice.Version"/>. </param>
    public void DeviceChanged(int deviceId, int newVersion)
    {
        lock (_lock)
        {
            _globalStamp = ++_generation;
            _deviceVersions[deviceId] = _deviceVersions.TryGetValue(deviceId, out var known) ? Math.Max(known, newVersion) : newVersion;
            RemoveWhere(token => token.DeviceId == deviceId);
        }
    }

    /// <summary>
    ///     The device switched to <paramref name="keptUserId"/>: its cached tokens for every other profile are invalid.
    ///     Stamps only this device (reads in flight for other devices may still be cached).
    /// </summary>
    /// <param name="deviceId"> The device. </param>
    /// <param name="keptUserId"> The profile whose tokens stay valid. </param>
    public void DeviceProfilesRevoked(int deviceId, int keptUserId)
    {
        lock (_lock)
        {
            _deviceStamps[deviceId] = ++_generation;
            RemoveWhere(token => token.DeviceId == deviceId && token.UserId != keptUserId);
        }
    }

    /// <summary>
    ///     Access tokens <paramref name="tokenIds"/> minted on <paramref name="deviceId"/> were deleted (the per-profile cap
    ///     retired the oldest): forget them. Stamps only this device.
    /// </summary>
    /// <param name="deviceId"> The device. </param>
    /// <param name="tokenIds"> The deleted <see cref="Data.PlayerAccessToken"/> ids. </param>
    public void TokensRetired(int deviceId, IReadOnlyCollection<int> tokenIds)
    {
        ArgumentNullException.ThrowIfNull(tokenIds);
        if (tokenIds.Count == 0) return;
        lock (_lock)
        {
            _deviceStamps[deviceId] = ++_generation;
            RemoveWhere(token => token.DeviceId == deviceId && tokenIds.Contains(token.TokenId));
        }
    }

    /// <summary> The profile and its devices were deleted. </summary>
    /// <param name="userId"> The profile. </param>
    /// <param name="deviceIds"> Its devices. </param>
    public void UserDeleted(int userId, IReadOnlyCollection<int> deviceIds)
    {
        ArgumentNullException.ThrowIfNull(deviceIds);
        lock (_lock)
        {
            _globalStamp = ++_generation;
            _userVersions[userId] = int.MaxValue;
            foreach (var device in deviceIds) _deviceVersions[device] = int.MaxValue;
            RemoveWhere(token => token.UserId == userId || deviceIds.Contains(token.DeviceId));
        }
    }

    /// <summary> Forgets everything (the media server was turned off; its database may be replaced before it is on again). </summary>
    public void Clear()
    {
        lock (_lock)
        {
            _globalStamp = ++_generation;
            _entries.Clear();
            _userVersions.Clear();
            _deviceVersions.Clear();
            _deviceStamps.Clear();
        }
    }

    /******************************************************************
     *  Helpers
     ******************************************************************/

    private void RemoveWhere(Func<CachedAccessToken, bool> predicate)
    {
        foreach (var key in _entries.Where(pair => predicate(pair.Value.Token)).Select(pair => pair.Key).ToList())
            _entries.Remove(key);
    }

    /// <summary>
    ///     Forgets versions and stamps no cached entry references (deleted, idle or churned users and devices). A version
    ///     forgotten here could have refused a stale read still in flight, so every read in flight is refused instead.
    /// </summary>
    private void PruneMaps()
    {
        var users   = _entries.Values.Select(entry => entry.Token.UserId).ToHashSet();
        var devices = _entries.Values.Select(entry => entry.Token.DeviceId).ToHashSet();
        foreach (var id in _userVersions.Keys.Where(id => !users.Contains(id)).ToList()) _userVersions.Remove(id);
        foreach (var id in _deviceVersions.Keys.Where(id => !devices.Contains(id)).ToList()) _deviceVersions.Remove(id);
        _deviceStamps.Clear();
        _globalStamp = ++_generation;
    }

    private void Trim(DateTime now)
    {
        foreach (var key in _entries.Where(pair => now - pair.Value.CachedAt >= _options.TimeToLive || pair.Value.Token.ExpiresAt <= now)
                                    .Select(pair => pair.Key).ToList())
            _entries.Remove(key);
        if (_entries.Count < _options.MaxEntries) return;
        foreach (var key in _entries.OrderBy(pair => pair.Value.CachedAt).Take(Math.Max(1, _entries.Count / 4)).Select(pair => pair.Key).ToList())
            _entries.Remove(key);
    }
}
