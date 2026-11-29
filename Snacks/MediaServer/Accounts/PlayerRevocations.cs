using Microsoft.EntityFrameworkCore;
using Snacks.MediaServer.Data;
using Snacks.MediaServer.Events;

namespace Snacks.MediaServer.Accounts;

/// <summary>
///     Serializes account writes (sign-in device creation, token minting, revocations, admin edits) so read-check-write
///     sequences — the device cap, "the user did not change while the password was being verified" — cannot interleave.
///     Never held while hashing (hashing runs in <see cref="PlayerHashGate"/> before the write).
/// </summary>
public sealed class PlayerAccountLock
{
    private readonly SemaphoreSlim _lock = new(1, 1);

    /// <summary> Enters the lock; dispose the result to leave it. </summary>
    /// <param name="cancellationToken"> Cancellation. </param>
    public async Task<IDisposable> EnterAsync(CancellationToken cancellationToken)
    {
        await _lock.WaitAsync(cancellationToken);
        return new Releaser(_lock);
    }

    private sealed class Releaser(SemaphoreSlim semaphore) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0) semaphore.Release();
        }
    }
}

/// <summary> A device whose access tokens were invalidated inside a transaction (revoked, or its household scope changed), with its new version. </summary>
/// <param name="DeviceId"> The device. </param>
/// <param name="Version"> Its committed <see cref="PlayerDevice.Version"/>. </param>
public readonly record struct InvalidatedDevice(int DeviceId, int Version);

/// <summary>
///     The two halves of every credential invalidation: database statements to run <b>inside</b> the caller's transaction,
///     and the in-memory follow-up to run <b>after</b> it commits (validation-cache eviction + version, then
///     <see cref="PlayerCredentialNotifier"/>). Evicting before the commit would let a concurrent request refill the cache
///     from the pre-commit rows; <see cref="PlayerTokenCache.Store"/>'s generation check covers the reverse order.
/// </summary>
public sealed class PlayerRevocations
{
    private readonly PlayerTokenCache         _cache;
    private readonly PlayerCredentialNotifier _notifier;
    private readonly PlayerAuthenticator      _authenticator;

    /// <summary> Creates the helper. </summary>
    /// <param name="cache"> The validation cache. </param>
    /// <param name="notifier"> Credential-change publisher (SSE <c>auth.revoked</c>). </param>
    /// <param name="authenticator"> The authenticator (device touch bookkeeping). </param>
    public PlayerRevocations(PlayerTokenCache cache, PlayerCredentialNotifier notifier, PlayerAuthenticator authenticator)
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(notifier);
        ArgumentNullException.ThrowIfNull(authenticator);
        _cache         = cache;
        _notifier      = notifier;
        _authenticator = authenticator;
    }

    /******************************************************************
     *  Inside the transaction
     ******************************************************************/

    /// <summary>
    ///     A security-relevant change to <paramref name="user"/> (tracked): bumps its <see cref="PlayerUser.Version"/> and
    ///     deletes every access token of the profile, on every device (household devices of other users included).
    ///     Its devices (refresh tokens) survive. Call <see cref="UserChanged"/> after the commit.
    /// </summary>
    /// <param name="db"> The context (inside a transaction). </param>
    /// <param name="user"> The tracked profile. </param>
    /// <param name="cancellationToken"> Cancellation. </param>
    public static async Task BumpUserAsync(MediaServerDbContext db, PlayerUser user, CancellationToken cancellationToken)
    {
        user.Version++;
        await db.PlayerAccessTokens.Where(token => token.PlayerUserId == user.Id).ExecuteDeleteAsync(cancellationToken);
    }

    /// <summary>
    ///     Revokes every live device the profile signed in on (sets <c>RevokedAt</c>, bumps each device's version) and
    ///     deletes every access token minted on them. Used by password change, disable and "sign out everywhere".
    /// </summary>
    /// <param name="db"> The context (inside a transaction). </param>
    /// <param name="userId"> The profile. </param>
    /// <param name="now"> Revocation time. </param>
    /// <param name="cancellationToken"> Cancellation. </param>
    public static async Task<IReadOnlyList<InvalidatedDevice>> RevokeUserDevicesAsync(MediaServerDbContext db, int userId, DateTime now, CancellationToken cancellationToken)
    {
        var devices = await db.PlayerDevices.Where(device => device.PlayerUserId == userId && device.RevokedAt == null).ToListAsync(cancellationToken);
        foreach (var device in devices)
        {
            device.RevokedAt = now;
            device.Version++;
        }
        var ids = devices.Select(device => device.Id).ToArray();
        if (ids.Length > 0)
            await db.PlayerAccessTokens.Where(token => ids.Contains(token.PlayerDeviceId)).ExecuteDeleteAsync(cancellationToken);
        return devices.Select(device => new InvalidatedDevice(device.Id, device.Version)).ToList();
    }

    /// <summary> Revokes one tracked device and deletes every access token minted on it. </summary>
    /// <param name="db"> The context (inside a transaction). </param>
    /// <param name="device"> The tracked device. </param>
    /// <param name="now"> Revocation time. </param>
    /// <param name="cancellationToken"> Cancellation. </param>
    public static async Task<InvalidatedDevice> RevokeDeviceAsync(MediaServerDbContext db, PlayerDevice device, DateTime now, CancellationToken cancellationToken)
    {
        device.RevokedAt ??= now;
        device.Version++;
        await db.PlayerAccessTokens.Where(token => token.PlayerDeviceId == device.Id).ExecuteDeleteAsync(cancellationToken);
        return new InvalidatedDevice(device.Id, device.Version);
    }

    /// <summary>
    ///     Keeps the device signed in but invalidates every access token minted on it (bumps its version) — used when the
    ///     household scope of the device changes, so tokens for profiles it may no longer use stop working.
    /// </summary>
    /// <param name="db"> The context (inside a transaction). </param>
    /// <param name="device"> The tracked device. </param>
    /// <param name="cancellationToken"> Cancellation. </param>
    public static async Task<InvalidatedDevice> ResetDeviceTokensAsync(MediaServerDbContext db, PlayerDevice device, CancellationToken cancellationToken)
    {
        device.Version++;
        await db.PlayerAccessTokens.Where(token => token.PlayerDeviceId == device.Id).ExecuteDeleteAsync(cancellationToken);
        return new InvalidatedDevice(device.Id, device.Version);
    }

    /******************************************************************
     *  After the commit
     ******************************************************************/

    /// <summary>
    ///     After <see cref="BumpUserAsync"/> committed (with any <see cref="RevokeUserDevicesAsync"/> /
    ///     <see cref="ResetDeviceTokensAsync"/> of the same transaction).
    /// </summary>
    /// <param name="userId"> The profile. </param>
    /// <param name="newVersion"> Its committed version. </param>
    /// <param name="revokedDevices"> Devices whose tokens were invalidated in the same transaction. </param>
    /// <param name="cause"> A revocation (a sign-out) or an access change. </param>
    /// <param name="devicesSignedOut"> Whether <paramref name="revokedDevices"/> were signed out, not only their tokens reset. </param>
    /// <param name="hasPin"> Whether the profile has a PIN after the change (null: not known). </param>
    /// <param name="householdUseEnded">
    ///     Whether the change ended the profile's use on devices it did not sign in on itself (disabled, or its
    ///     household flag removed; see <see cref="PlayerCredentialChange.HouseholdUseEnded"/>).
    /// </param>
    public void UserChanged(int userId, int newVersion, IReadOnlyList<InvalidatedDevice>? revokedDevices = null,
                            PlayerCredentialCause cause = PlayerCredentialCause.Revocation, bool devicesSignedOut = true, bool? hasPin = null,
                            bool householdUseEnded = false)
    {
        _cache.UserChanged(userId, newVersion);
        foreach (var device in revokedDevices ?? [])
        {
            _cache.DeviceChanged(device.DeviceId, device.Version);
            _authenticator.ForgetDevice(device.DeviceId);
        }
        _notifier.Publish(new PlayerCredentialChange(PlayerCredentialChangeKind.UserChanged, userId, null,
            (revokedDevices ?? []).Select(device => device.DeviceId).ToArray())
        {
            Cause = cause, DevicesSignedOut = devicesSignedOut, HasPin = hasPin, HouseholdUseEnded = householdUseEnded,
        });
    }

    /// <summary> After <see cref="RevokeDeviceAsync"/> committed. </summary>
    /// <param name="device"> The revoked device. </param>
    /// <param name="userId"> The user who signed in on it. </param>
    public void DeviceRevoked(InvalidatedDevice device, int userId)
    {
        _cache.DeviceChanged(device.DeviceId, device.Version);
        _authenticator.ForgetDevice(device.DeviceId);
        _notifier.Publish(new PlayerCredentialChange(PlayerCredentialChangeKind.DeviceRevoked, userId, device.DeviceId, [device.DeviceId]));
    }

    /// <summary> After a profile switch on <paramref name="deviceId"/> deleted its tokens for other profiles and committed. </summary>
    /// <param name="deviceId"> The device. </param>
    /// <param name="keptUserId"> The profile now active on it. </param>
    public void DeviceProfileSwitched(int deviceId, int keptUserId)
    {
        _cache.DeviceProfilesRevoked(deviceId, keptUserId);
        // The other profiles' sessions on the device end "access" (the device is still signed in).
        _notifier.Publish(new PlayerCredentialChange(PlayerCredentialChangeKind.DeviceProfileSwitched, keptUserId, deviceId, [deviceId])
        {
            Cause = PlayerCredentialCause.Access, DevicesSignedOut = false,
        });
    }

    /// <summary>
    ///     After the per-profile token cap deleted <paramref name="tokenIds"/> on <paramref name="deviceId"/> and committed.
    ///     No event: an event stream still holding one closes silently at its next re-check and reconnects.
    /// </summary>
    /// <param name="deviceId"> The device. </param>
    /// <param name="tokenIds"> The retired access tokens. </param>
    public void TokensRetired(int deviceId, IReadOnlyCollection<int> tokenIds) => _cache.TokensRetired(deviceId, tokenIds);

    /// <summary> After a profile and its devices were deleted and the deletion committed. </summary>
    /// <param name="userId"> The deleted profile. </param>
    /// <param name="deviceIds"> Its deleted devices. </param>
    public void UserDeleted(int userId, IReadOnlyList<int> deviceIds)
    {
        _cache.UserDeleted(userId, deviceIds);
        foreach (var device in deviceIds) _authenticator.ForgetDevice(device);
        _notifier.Publish(new PlayerCredentialChange(PlayerCredentialChangeKind.UserDeleted, userId, null, deviceIds));
    }
}
