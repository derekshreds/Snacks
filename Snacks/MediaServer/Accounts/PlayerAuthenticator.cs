using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Snacks.MediaServer.Data;

namespace Snacks.MediaServer.Accounts;

/// <summary>
///     The real <see cref="IPlayerAuthenticator"/> behind the player gate.
///     <list type="bullet">
///         <item><b>Access tokens</b> (<c>snpa_</c>, every access-class route): looked up by SHA-256 in
///               <see cref="PlayerTokenCache"/>; on a miss, one database read of the token with its device, profile and
///               library allow-list. Valid while the token is unexpired, its device is not revoked or expired, the profile
///               is enabled (and still allowed on that device), and — on a hit — the cached user/device versions are
///               current. The principal carries the profile's <see cref="PlayerViewerPolicy"/>.</item>
///         <item><b>Refresh tokens</b> (<c>snpr_</c>, only <c>GET /profiles</c> and <c>POST /auth/logout</c>): a database
///               read per request (rare routes, never cached).</item>
///         <item><b>Sliding expiry</b>: a device's <c>LastSeenAt</c>/<c>ExpiresAt</c> move forward on use, written at most
///               once per <see cref="PlayerAccountOptions.DeviceTouchInterval"/> per device.</item>
///     </list>
///     The cache is cleared whenever the media server turns off.
/// </summary>
public sealed class PlayerAuthenticator : IPlayerAuthenticator
{
    private readonly IDbContextFactory<MediaServerDbContext> _contextFactory;
    private readonly PlayerTokenCache                        _cache;
    private readonly PlayerAccountOptions                    _options;
    private readonly TimeProvider                            _clock;
    private readonly ConcurrentDictionary<int, DateTime>     _lastTouched = new();

    /// <summary> Creates the authenticator. </summary>
    /// <param name="contextFactory"> mediaserver.db (only used while enabled: the gate answers <c>server_disabled</c> first). </param>
    /// <param name="cache"> The validation cache. </param>
    /// <param name="options"> Lifetimes. </param>
    /// <param name="clock"> Time source. </param>
    /// <param name="feature"> The media server switch (the cache is cleared when it turns off). </param>
    public PlayerAuthenticator(
        IDbContextFactory<MediaServerDbContext> contextFactory,
        PlayerTokenCache                        cache,
        PlayerAccountOptions                    options,
        TimeProvider                            clock,
        MediaServerFeature                      feature)
    {
        ArgumentNullException.ThrowIfNull(contextFactory);
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(feature);
        _contextFactory = contextFactory;
        _cache          = cache;
        _options        = options;
        _clock          = clock;
        feature.StateChanged += (_, args) =>
        {
            if (args.Current != MediaServerState.On)
            {
                _cache.Clear();
                _lastTouched.Clear();
            }
        };
    }

    /******************************************************************
     *  IPlayerAuthenticator
     ******************************************************************/

    /// <inheritdoc/>
    public async ValueTask<PlayerPrincipal?> AuthenticateAccessAsync(string accessToken, HttpContext context, CancellationToken cancellationToken)
        => await ValidateAccessTokenAsync(accessToken, cancellationToken);

    /// <inheritdoc/>
    public async ValueTask<PlayerPrincipal?> AuthenticateDeviceAsync(string refreshToken, HttpContext context, CancellationToken cancellationToken)
    {
        var device = await FindDeviceAsync(refreshToken, cancellationToken);
        if (device == null) return null;
        await TouchDeviceAsync(device.Id, device.LastSeenAt, cancellationToken);
        return new PlayerPrincipal
        {
            AuthClass       = PlayerAuthClass.Device,
            UserId          = device.PlayerUserId,
            DeviceId        = device.Id,
            HouseholdScoped = device.HouseholdScoped,
        };
    }

    /******************************************************************
     *  Validation
     ******************************************************************/

    /// <summary>
    ///     Validates an access token outside a request (e.g. the SSE hub re-checking an open connection after a
    ///     <see cref="Events.PlayerCredentialNotifier"/> change): the principal, or <see langword="null"/> when it is no
    ///     longer valid.
    /// </summary>
    /// <param name="accessToken"> The bearer value. </param>
    /// <param name="cancellationToken"> Cancellation. </param>
    public async Task<PlayerPrincipal?> ValidateAccessTokenAsync(string accessToken, CancellationToken cancellationToken)
    {
        if (!PlayerTokenFormat.IsAccessToken(accessToken)) return null;
        var hash = PlayerTokenFormat.Hash(accessToken);
        var now  = _clock.GetUtcNow().UtcDateTime;

        var cached = _cache.TryGet(hash, now);
        if (cached != null)
        {
            if (_lastTouched.TryGetValue(cached.DeviceId, out var touched))
                await TouchDeviceAsync(cached.DeviceId, touched, cancellationToken);
            return Principal(cached);
        }

        var generation = _cache.Generation;
        var loaded     = await LoadAccessTokenAsync(hash, now, cancellationToken);
        if (loaded == null) return null;
        _cache.Store(hash, loaded.Value.Token, generation, now);
        await TouchDeviceAsync(loaded.Value.Token.DeviceId, loaded.Value.DeviceLastSeenAt, cancellationToken);
        return Principal(loaded.Value.Token);
    }

    /// <summary>
    ///     Whether <paramref name="accessToken"/> is valid now, read from the database — never the validation
    ///     cache, which a credential change evicts only after its commit: a request that passed the gate just before the change carries a token
    ///     the database no longer holds. What the <c>410</c> of an ended session answers for the token it is asked with.
    /// </summary>
    /// <param name="accessToken"> The bearer value (anything else: false). </param>
    /// <param name="cancellationToken"> Cancellation. </param>
    public async Task<bool> IsValidNowAsync(string? accessToken, CancellationToken cancellationToken)
    {
        if (!PlayerTokenFormat.IsAccessToken(accessToken)) return false;
        return await LoadAccessTokenAsync(PlayerTokenFormat.Hash(accessToken!), _clock.GetUtcNow().UtcDateTime, cancellationToken) != null;
    }

    /// <summary> The live device holding <paramref name="refreshToken"/>, or <see langword="null"/> (unknown, revoked, expired, or its user disabled). </summary>
    /// <param name="refreshToken"> The refresh token. </param>
    /// <param name="cancellationToken"> Cancellation. </param>
    public async Task<PlayerDevice?> FindDeviceAsync(string? refreshToken, CancellationToken cancellationToken)
    {
        if (!PlayerTokenFormat.IsRefreshToken(refreshToken)) return null;
        var hash = PlayerTokenFormat.Hash(refreshToken!);
        var now  = _clock.GetUtcNow().UtcDateTime;
        await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken);
        return await (from device in db.PlayerDevices.AsNoTracking()
                      join user in db.PlayerUsers on device.PlayerUserId equals user.Id
                      where device.RefreshTokenHash == hash && device.RevokedAt == null && device.ExpiresAt > now && user.Enabled
                      select device).FirstOrDefaultAsync(cancellationToken);
    }

    /// <summary>
    ///     Moves a device's <c>LastSeenAt</c>/<c>ExpiresAt</c> forward when the last write is at least
    ///     <see cref="PlayerAccountOptions.DeviceTouchInterval"/> old (sliding 90-day expiry without a write per request).
    ///     Best effort: it never decides authentication. A failed write (a busy database) is logged, and the in-memory
    ///     touch time is put back so the next request retries instead of waiting another interval.
    /// </summary>
    /// <param name="deviceId"> The device. </param>
    /// <param name="lastSeenAt"> Its last known <c>LastSeenAt</c>. </param>
    /// <param name="cancellationToken"> Cancellation. </param>
    public async Task TouchDeviceAsync(int deviceId, DateTime lastSeenAt, CancellationToken cancellationToken)
    {
        var now     = _clock.GetUtcNow().UtcDateTime;
        var current = _lastTouched.GetOrAdd(deviceId, lastSeenAt);
        if (now - current < _options.DeviceTouchInterval || !_lastTouched.TryUpdate(deviceId, now, current)) return;

        try
        {
            var expires = now + _options.RefreshTokenLifetime;
            await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken);
            await db.PlayerDevices
                .Where(device => device.Id == deviceId && device.RevokedAt == null && device.ExpiresAt > now)
                .ExecuteUpdateAsync(set => set.SetProperty(device => device.LastSeenAt, now)
                                              .SetProperty(device => device.ExpiresAt, expires), cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            _lastTouched.TryUpdate(deviceId, current, now);
            throw;
        }
        catch (Exception ex)
        {
            _lastTouched.TryUpdate(deviceId, current, now);
            Log.Warning(ex, "Media server: could not record that player device {DeviceId} was seen; retrying on its next request", deviceId);
        }
    }

    /// <summary> Forgets the touch bookkeeping of a device (revoked or deleted). </summary>
    /// <param name="deviceId"> The device. </param>
    internal void ForgetDevice(int deviceId) => _lastTouched.TryRemove(deviceId, out _);

    /// <summary> Devices with touch bookkeeping (tests, diagnostics). </summary>
    internal int TrackedDevices => _lastTouched.Count;

    /******************************************************************
     *  Helpers
     ******************************************************************/

    private async Task<(CachedAccessToken Token, DateTime DeviceLastSeenAt)?> LoadAccessTokenAsync(string hash, DateTime now, CancellationToken cancellationToken)
    {
        await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken);
        var row = await (from t in db.PlayerAccessTokens.AsNoTracking()
                         join d in db.PlayerDevices on t.PlayerDeviceId equals d.Id
                         join u in db.PlayerUsers on t.PlayerUserId equals u.Id
                         join owner in db.PlayerUsers on d.PlayerUserId equals owner.Id
                         where t.TokenHash == hash
                         select new { Token = t, Device = d, User = u, OwnerEnabled = owner.Enabled }).FirstOrDefaultAsync(cancellationToken);
        if (row == null) return null;

        var (token, device, user) = (row.Token, row.Device, row.User);
        if (token.ExpiresAt <= now || device.RevokedAt != null || device.ExpiresAt <= now || !user.Enabled || !row.OwnerEnabled) return null;
        // Defence in depth: these changes also delete the tokens they invalidate.
        if (user.PinHash != null && !token.PinVerified) return null;
        if (token.PlayerUserId != device.PlayerUserId && !(device.HouseholdScoped && user.IsHouseholdProfile)) return null;

        var libraries = user.AllLibraries
            ? []
            : await db.PlayerUserLibraries.AsNoTracking().Where(entry => entry.PlayerUserId == user.Id).Select(entry => entry.LibraryId).ToListAsync(cancellationToken);

        var cached = new CachedAccessToken(token.Id, user.Id, device.Id, user.Version, device.Version, PlayerTime.Utc(token.ExpiresAt),
                                           token.PinVerified, device.HouseholdScoped, PlayerViewerPolicy.For(user, libraries));
        return (cached, PlayerTime.Utc(device.LastSeenAt));
    }

    private static PlayerPrincipal Principal(CachedAccessToken token) => new()
    {
        AuthClass       = PlayerAuthClass.Access,
        UserId          = token.UserId,
        DeviceId        = token.DeviceId,
        AccessTokenId   = token.TokenId,
        PinVerified     = token.PinVerified,
        HouseholdScoped = token.HouseholdScoped,
        UserVersion     = token.UserVersion,
        DeviceVersion   = token.DeviceVersion,
        ExpiresAt       = token.ExpiresAt,
        Policy          = token.Policy,
    };
}
