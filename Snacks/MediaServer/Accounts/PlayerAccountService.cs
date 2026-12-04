using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Snacks.MediaServer.Data;

namespace Snacks.MediaServer.Accounts;

/// <summary>
///     Player-facing account operations: sign-in, profile tokens (switch + PIN), sign-out, the
///     household profile list, <c>/me</c> and server-side preferences. Accounts are created by administrators only
///     (<see cref="PlayerAdminService"/>); nothing here can change a profile's restrictions, PIN or library access.
///     <para>Ordering rules: attempts are throttled (<see cref="AttemptThrottle"/>, reserved before verification) and every
///     hash runs in <see cref="PlayerHashGate"/> with no database context held; writes then run under
///     <see cref="PlayerAccountLock"/> and re-check that the profile/device did not change while the secret was being
///     verified. <c>POST /auth/token</c> validates the refresh token (a hash lookup) before any PIN work.</para>
///     <para>Successful operations are bounded too: each device may request access tokens at
///     <see cref="PlayerAccountOptions.TokenRequestBurst"/> / <see cref="PlayerAccountOptions.TokenRequestRefill"/>, keeps at
///     most <see cref="PlayerAccountOptions.MaxAccessTokensPerProfile"/> live tokens per profile (the oldest are retired),
///     and each username may sign in (create a device) at <see cref="PlayerAccountOptions.SignInBurst"/> /
///     <see cref="PlayerAccountOptions.SignInRefill"/> — so a looping client cannot grow the credential tables or hold the
///     account lock.</para>
/// </summary>
public sealed class PlayerAccountService
{
    /// <summary> DI key of the <see cref="AttemptThrottle"/> that counts PIN attempts (sign-in attempts use the unkeyed one). </summary>
    public const string PinThrottleKey = "player-pin";

    private const string WrongCredentialsMessage = "The username or password is incorrect.";
    private const string DeviceSignedOutMessage  = "This device was signed out. Sign in again.";

    private readonly IDbContextFactory<MediaServerDbContext> _contextFactory;
    private readonly IPlayerCredentialHasher                 _hasher;
    private readonly PlayerHashGate                          _gate;
    private readonly AttemptThrottle                         _throttle;
    private readonly AttemptThrottle                         _pinThrottle;
    private readonly PlayerAccountLock                       _lock;
    private readonly PlayerAuthenticator                     _authenticator;
    private readonly PlayerRevocations                       _revocations;
    private readonly PlayerAccountOptions                    _options;
    private readonly TimeProvider                            _clock;
    private readonly RateBuckets                             _tokenRequests;
    private readonly RateBuckets                             _signIns;
    private readonly IPlaybackPresence?                      _presence;
    private readonly MediaServerSettingsStore?               _settings;

    /// <summary> Creates the service. </summary>
    public PlayerAccountService(
        IDbContextFactory<MediaServerDbContext> contextFactory,
        IPlayerCredentialHasher                 hasher,
        PlayerHashGate                          gate,
        AttemptThrottle                         throttle,
        [FromKeyedServices(PinThrottleKey)] AttemptThrottle pinThrottle,
        PlayerAccountLock                       accountLock,
        PlayerAuthenticator                     authenticator,
        PlayerRevocations                       revocations,
        PlayerAccountOptions                    options,
        TimeProvider                            clock,
        IPlaybackPresence?                      presence = null,
        MediaServerSettingsStore?               settings = null)
    {
        ArgumentNullException.ThrowIfNull(contextFactory);
        ArgumentNullException.ThrowIfNull(hasher);
        ArgumentNullException.ThrowIfNull(gate);
        ArgumentNullException.ThrowIfNull(throttle);
        ArgumentNullException.ThrowIfNull(pinThrottle);
        ArgumentNullException.ThrowIfNull(accountLock);
        ArgumentNullException.ThrowIfNull(authenticator);
        ArgumentNullException.ThrowIfNull(revocations);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(clock);
        _contextFactory = contextFactory;
        _hasher         = hasher;
        _gate           = gate;
        _throttle       = throttle;
        _pinThrottle    = pinThrottle;
        _lock           = accountLock;
        _authenticator  = authenticator;
        _revocations    = revocations;
        _options        = options;
        _clock          = clock;
        _tokenRequests  = new RateBuckets(new RateBucketOptions(options.TokenRequestBurst, options.TokenRequestRefill), clock);
        _signIns        = new RateBuckets(new RateBucketOptions(options.SignInBurst, options.SignInRefill), clock);
        _presence       = presence;
        _settings       = settings;
    }

    /// <summary>
    ///     Test seam: runs after a renewal passed its checks outside the mint lock and before it takes the lock — a
    ///     test changes the device's tokens or sessions there to show that every condition is read again inside. Null in production.
    /// </summary>
    internal Func<Task>? RenewalChecked { get; set; }

    /******************************************************************
     *  Sign-in
     ******************************************************************/

    /// <summary>
    ///     <c>POST /auth/login</c>: verifies the password and creates a device (refresh token, 90-day sliding). Profiles
    ///     without a PIN also get an access token. Throttled per client address and per username; unknown and disabled
    ///     usernames cost the same full PBKDF2 comparison as a wrong password.
    /// </summary>
    /// <param name="body"> The request. </param>
    /// <param name="clientKey"> The client's address for throttling (<c>ClientNetwork.GetTrustedClientKey</c>: <c>X-Forwarded-For</c> only from a trusted proxy). </param>
    /// <param name="cancellationToken"> Request-aborted token. </param>
    public async Task<PlayerOutcome<PlayerLoginResponse>> LoginAsync(PlayerLoginRequest? body, string clientKey, CancellationToken cancellationToken)
    {
        var username = PlayerCredentialRules.NormalizeUsername(body?.Username);
        var password = body?.Password;
        if (username.Length is 0 or > 64 || string.IsNullOrEmpty(password) || password.Length > PlayerCredentialRules.PasswordMaxLength)
            return PlayerFailure.BadRequest("Send a username and password.");
        var deviceName = Clean(body!.DeviceName, PlayerCredentialRules.DeviceNameMaxLength) ?? "Unknown device";
        var platform   = Clean(body.Platform, PlayerCredentialRules.PlatformMaxLength) ?? "unknown";

        var ipKey   = AttemptThrottle.AddressKeyPrefix + clientKey;
        var userKey = "login-user:" + username;

        // An account that just signed in many times (a sign-in/sign-out loop) waits before any hashing.
        var signInWait = _signIns.RetryAfterSeconds(userKey);
        if (signInWait > 0) return TooManyAttempts(signInWait);

        var decision = _throttle.TryBegin(ipKey, userKey);
        if (!decision.Allowed) return TooManyAttempts(decision.RetryAfterSeconds);

        PlayerUser? user;
        await using (var db = await _contextFactory.CreateDbContextAsync(cancellationToken))
            user = await db.PlayerUsers.AsNoTracking().FirstOrDefaultAsync(row => row.Username == username, cancellationToken);

        PasswordVerification check;
        string? rehash = null;
        using (var slot = await _gate.TryEnterAsync(cancellationToken))
        {
            if (slot == null)
            {
                _throttle.Cancel(ipKey, userKey);
                return Busy();
            }
            check = _hasher.VerifyPassword(password, user is { Enabled: true } ? user.PasswordHash : null);
            if (check.Valid && check.NeedsRehash) rehash = _hasher.HashPassword(password);
        }
        if (!check.Valid || user is not { Enabled: true }) return PlayerFailure.Unauthorized(WrongCredentialsMessage);

        // A success clears the username's failures but only gives back its own reservation on the address, so signing in
        // to one account cannot reset an address that is guessing at others.
        _throttle.Succeeded(userKey);
        _throttle.Cancel(ipKey);

        using (await _lock.EnterAsync(cancellationToken))
        {
            await using var db          = await _contextFactory.CreateDbContextAsync(cancellationToken);
            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
            var current = await db.PlayerUsers.FirstOrDefaultAsync(row => row.Id == user.Id, cancellationToken);
            // Password, PIN, policy or enabled state changed while the password was verified: refuse, the client retries.
            if (current is not { Enabled: true } || current.Version != user.Version) return PlayerFailure.Unauthorized(WrongCredentialsMessage);

            var now  = Now();
            var live = await db.PlayerDevices.AsNoTracking()
                .Where(device => device.PlayerUserId == current.Id && device.RevokedAt == null && device.ExpiresAt > now)
                .OrderByDescending(device => device.LastSeenAt)
                .ToListAsync(cancellationToken);
            if (live.Count >= _options.MaxDevicesPerUser) return DeviceLimit(live);
            var signIn = _signIns.TryTake(userKey);
            if (!signIn.Allowed) return TooManyAttempts(signIn.RetryAfterSeconds);

            if (rehash != null) current.PasswordHash = rehash;
            var refreshToken = PlayerTokenFormat.NewRefreshToken();
            var device = new PlayerDevice
            {
                PlayerUserId     = current.Id,
                Name             = deviceName,
                Platform         = platform,
                RefreshTokenHash = PlayerTokenFormat.Hash(refreshToken),
                HouseholdScoped  = current.IsHouseholdProfile,
                CreatedAt        = now,
                LastSeenAt       = now,
                ExpiresAt        = now + _options.RefreshTokenLifetime,
            };
            db.PlayerDevices.Add(device);
            await db.SaveChangesAsync(cancellationToken);

            string?   accessToken = null;
            DateTime? expiresAt   = null;
            if (current.PinHash == null)
            {
                (accessToken, expiresAt) = AddAccessToken(db, current.Id, device.Id, pinVerified: false, now);
                await db.SaveChangesAsync(cancellationToken);
            }
            await transaction.CommitAsync(cancellationToken);

            return new PlayerLoginResponse
            {
                RefreshToken    = refreshToken,
                AccessToken     = accessToken,
                ExpiresAt       = expiresAt,
                User            = PlayerUserView.From(current),
                HouseholdScoped = device.HouseholdScoped,
            };
        }
    }

    /// <summary>
    ///     <c>POST /auth/token</c>: an access token for <c>profileId</c> (default: the profile that signed in on the device),
    ///     which must be that profile or — on a household-scoped device — an enabled household profile. The refresh token is
    ///     validated first (no PIN work for an unknown device). A PIN profile needs its PIN (<c>403 pin_required</c>); wrong
    ///     PINs are throttled per (device, profile) and per profile (<c>403 pin_invalid</c> + <c>retryAfterSeconds</c>).
    ///     Minting revokes the device's access tokens for every other profile.
    /// </summary>
    /// <remarks>
    ///     <c>{ renew: true }</c> without a PIN, with the profile's current access token as <paramref name="bearer"/>,
    ///     renews it while the device plays something for the profile (<see cref="RenewalAnchorAsync"/>): the new token is PIN-verified
    ///     like the one it renews, lives <see cref="PlayerAccountOptions.RenewedAccessTokenLifetime"/> and never past the chain's PIN
    ///     entry plus <see cref="PlayerAccountOptions.PinRenewalHorizon"/>; it costs one request of the device's budget, like any mint.
    ///     Any condition false — or a server without the feature — answers the same <c>403 pin_required</c> as before.
    /// </remarks>
    /// <param name="body"> The request. </param>
    /// <param name="cancellationToken"> Request-aborted token. </param>
    /// <param name="bearer"> The request's bearer token, if any (a renewal's current access token). </param>
    public async Task<PlayerOutcome<PlayerTokenResponse>> MintAsync(PlayerTokenRequest? body, CancellationToken cancellationToken, string? bearer = null)
    {
        if (body?.RefreshToken == null) return PlayerFailure.BadRequest("Send the device's refreshToken.");
        if (body.ProfileId is <= 0) return PlayerFailure.BadRequest("profileId must be a positive integer.");

        for (var attempt = 0; ; attempt++)
        {
            // 1. The refresh token: a hash lookup, before anything else. Then the device's request budget (spent once per call).
            var device = await _authenticator.FindDeviceAsync(body.RefreshToken, cancellationToken);
            if (device == null) return PlayerFailure.Unauthorized(DeviceSignedOutMessage);
            if (attempt == 0)
            {
                // The budget as the settings have it now (a no-op unless a saved value changed it).
                _tokenRequests.Reconfigure(new RateBucketOptions(_options.TokenRequestBurst, _options.TokenRequestRefill));
                var budget = _tokenRequests.TryTake("device:" + device.Id.ToString(System.Globalization.CultureInfo.InvariantCulture));
                if (!budget.Allowed)
                    return new PlayerFailure(StatusCodes.Status429TooManyRequests, MediaApiErrorCodes.TooManyAttempts,
                                             "Too many profile token requests from this device. Wait a moment and try again.", budget.RetryAfterSeconds);
            }

            // 2. The profile must be usable on this device.
            var profileId = body.ProfileId ?? device.PlayerUserId;
            PlayerUser? target;
            await using (var db = await _contextFactory.CreateDbContextAsync(cancellationToken))
                target = await db.PlayerUsers.AsNoTracking().FirstOrDefaultAsync(row => row.Id == profileId, cancellationToken);
            if (target is not { Enabled: true } || !(target.Id == device.PlayerUserId || (device.HouseholdScoped && target.IsHouseholdProfile)))
                return PlayerFailure.Forbidden("This device cannot use that profile.");

            // 3. The PIN, throttled, hashed outside any context.
            var pinVerified = false;
            DateTime? renewing = null;
            if (target.PinHash != null)
            {
                string[] keys = [$"pin:{device.Id}:{target.Id}", $"pin-profile:{target.Id}"];
                if (string.IsNullOrEmpty(body.Pin))
                {
                    // A renewal during playback needs no PIN; anything short of every condition is the usual answer.
                    if (body.Renew == true) renewing = await RenewalAnchorAsync(bearer, device, target, cancellationToken);
                    if (renewing != null && RenewalChecked is { } seam) await seam();
                    if (renewing == null)
                    {
                        // The player opens its PIN pad on pin_required; a running lock travels along so the pad can count down.
                        var wait = _pinThrottle.RetryAfterSeconds(keys);
                        return new PlayerFailure(StatusCodes.Status403Forbidden, MediaApiErrorCodes.PinRequired,
                                                 "Enter the PIN for this profile.", wait > 0 ? wait : null);
                    }
                    pinVerified = true;
                }
            }
            if (target.PinHash != null && renewing == null)
            {
                string[] keys = [$"pin:{device.Id}:{target.Id}", $"pin-profile:{target.Id}"];
                var decision = _pinThrottle.TryBegin(keys);
                if (!decision.Allowed) return PinInvalid(decision.RetryAfterSeconds);

                var matches = false;
                if (body.Pin is { } pin && PlayerCredentialRules.IsValidPin(pin))
                {
                    using var slot = await _gate.TryEnterAsync(cancellationToken);
                    if (slot == null)
                    {
                        _pinThrottle.Cancel(keys);
                        return Busy();
                    }
                    matches = _hasher.VerifyPin(pin, target.PinHash);
                }
                if (!matches) return PinInvalid(_pinThrottle.RetryAfterSeconds(keys));
                _pinThrottle.Succeeded(keys);
                pinVerified = true;
            }

            // 4. Mint, re-checking that neither the device nor the profile changed meanwhile.
            using (await _lock.EnterAsync(cancellationToken))
            {
                await using var db          = await _contextFactory.CreateDbContextAsync(cancellationToken);
                await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
                var now           = Now();
                var currentDevice = await db.PlayerDevices.FirstOrDefaultAsync(row => row.Id == device.Id, cancellationToken);
                if (currentDevice == null || currentDevice.RevokedAt != null || currentDevice.ExpiresAt <= now)
                    return PlayerFailure.Unauthorized(DeviceSignedOutMessage);
                var currentVersion = await db.PlayerUsers.Where(row => row.Id == target.Id).Select(row => (int?)row.Version).FirstOrDefaultAsync(cancellationToken);
                if (currentVersion != target.Version || currentDevice.Version != device.Version)
                {
                    if (attempt == 0) continue;
                    return PlayerFailure.Capacity("This profile changed while signing in. Try again.", 1);
                }

                // A renewal's token carries its chain's anchor; the bearer must still be there (a PIN change deletes it).
                var bearerHash = renewing != null ? PlayerTokenFormat.Hash(bearer!) : null;
                if (renewing is { } anchor
                    && (RenewedExpiry(anchor, now) == null
                        || !await db.PlayerAccessTokens.AnyAsync(token => token.TokenHash == bearerHash && token.PlayerDeviceId == currentDevice.Id
                                                                         && token.PlayerUserId == target.Id && token.PinVerified && token.ExpiresAt > now, cancellationToken)))
                {
                    var wait = _pinThrottle.RetryAfterSeconds([$"pin:{device.Id}:{target.Id}", $"pin-profile:{target.Id}"]);
                    return new PlayerFailure(StatusCodes.Status403Forbidden, MediaApiErrorCodes.PinRequired, "Enter the PIN for this profile.", wait > 0 ? wait : null);
                }
                // The rest of the renewal's conditions are read again under the lock too — the device's
                // live session of the profile (it may have ended since: a stop from another device, a profile switch), the owner's playing
                // rule, and the expiry it mints (it must extend the bearer by a minute; capped by the playing title's runtime when that is on).
                // A bearer deleted meanwhile is the check above.
                DateTime? renewedUntil = null;
                if (renewing is { } renewal)
                {
                    var bearerExpires = await db.PlayerAccessTokens.Where(token => token.TokenHash == bearerHash).Select(token => (DateTime?)token.ExpiresAt)
                                                .FirstOrDefaultAsync(cancellationToken);
                    renewedUntil = RenewalUntil(renewal, now, target.Id, currentDevice.Id, bearerExpires is { } expires ? PlayerTime.Utc(expires) : DateTime.MinValue);
                    if (renewedUntil == null || _presence?.HasLiveSession(target.Id, currentDevice.Id) != true)
                    {
                        var wait = _pinThrottle.RetryAfterSeconds([$"pin:{device.Id}:{target.Id}", $"pin-profile:{target.Id}"]);
                        return new PlayerFailure(StatusCodes.Status403Forbidden, MediaApiErrorCodes.PinRequired, "Enter the PIN for this profile.", wait > 0 ? wait : null);
                    }
                }
                // A renewal is of the device's current profile — it switches nothing.
                var switched = renewing != null ? 0 : await db.PlayerAccessTokens
                    .Where(token => token.PlayerDeviceId == currentDevice.Id && token.PlayerUserId != target.Id)
                    .ExecuteDeleteAsync(cancellationToken);
                // At most MaxAccessTokensPerProfile live tokens per (device, profile): retire the oldest to make room.
                var retired = await db.PlayerAccessTokens
                    .Where(token => token.PlayerDeviceId == currentDevice.Id && token.PlayerUserId == target.Id)
                    .OrderByDescending(token => token.Id)
                    .Skip(Math.Max(0, _options.MaxAccessTokensPerProfile - 1))
                    .Select(token => token.Id)
                    .ToListAsync(cancellationToken);
                if (retired.Count > 0)
                    await db.PlayerAccessTokens.Where(token => retired.Contains(token.Id)).ExecuteDeleteAsync(cancellationToken);
                var (accessToken, expiresAt) = renewing is { } chain
                    ? AddAccessToken(db, target.Id, currentDevice.Id, pinVerified: true, now, chain, renewedUntil!.Value)
                    : AddAccessToken(db, target.Id, currentDevice.Id, pinVerified, now);
                if (now - currentDevice.LastSeenAt >= _options.DeviceTouchInterval)
                {
                    currentDevice.LastSeenAt = now;
                    currentDevice.ExpiresAt  = now + _options.RefreshTokenLifetime;
                }
                // A PIN set before its length was kept: the PIN just typed is it, so the next pad unlocks at its last digit.
                // (Only while the hash is still the one checked; the profile's version is untouched: nothing it grants changes.)
                if (renewing == null && target.PinHash != null && target.PinLength == null && body.Pin is { } typedPin && PlayerCredentialRules.IsValidPin(typedPin))
                {
                    var learnt = await db.PlayerUsers.Where(row => row.Id == target.Id && row.PinHash == target.PinHash && row.PinLength == null)
                                         .ExecuteUpdateAsync(set => set.SetProperty(row => row.PinLength, typedPin.Length), cancellationToken);
                    if (learnt > 0) target.PinLength = typedPin.Length;
                }
                await db.SaveChangesAsync(cancellationToken);
                await transaction.CommitAsync(cancellationToken);

                if (retired.Count > 0) _revocations.TokensRetired(currentDevice.Id, retired);
                if (switched > 0) _revocations.DeviceProfileSwitched(currentDevice.Id, target.Id);
                return new PlayerTokenResponse { AccessToken = accessToken, ExpiresAt = expiresAt, User = PlayerUserView.From(target) };
            }
        }
    }

    /// <summary> <c>POST /auth/logout</c>: revokes the calling device (refresh token) and every access token minted on it. </summary>
    /// <param name="principal"> The device-class principal. </param>
    /// <param name="cancellationToken"> Request-aborted token. </param>
    public async Task LogoutAsync(PlayerPrincipal principal, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(principal);
        InvalidatedDevice revoked;
        using (await _lock.EnterAsync(cancellationToken))
        {
            await using var db          = await _contextFactory.CreateDbContextAsync(cancellationToken);
            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
            var device = await db.PlayerDevices.FirstOrDefaultAsync(row => row.Id == principal.DeviceId, cancellationToken);
            if (device == null) return;
            revoked = await PlayerRevocations.RevokeDeviceAsync(db, device, Now(), cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        _revocations.DeviceRevoked(revoked, principal.UserId);
    }

    /// <summary>
    ///     <c>GET /profiles</c>: on a household-scoped device, every enabled household profile (and the profile that signed
    ///     in); otherwise just the signed-in profile.
    /// </summary>
    /// <param name="principal"> The device-class principal. </param>
    /// <param name="cancellationToken"> Request-aborted token. </param>
    public async Task<IReadOnlyList<PlayerUserView>> ProfilesAsync(PlayerPrincipal principal, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(principal);
        await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken);
        var users = await db.PlayerUsers.AsNoTracking()
            .Where(user => user.Enabled && (user.Id == principal.UserId || (principal.HouseholdScoped && user.IsHouseholdProfile)))
            .OrderBy(user => user.DisplayName).ThenBy(user => user.Id)
            .ToListAsync(cancellationToken);
        return users.Select(PlayerUserView.From).ToList();
    }

    /******************************************************************
     *  Me
     ******************************************************************/

    /// <summary> <c>GET /me</c>: the active profile, or <see langword="null"/> if it vanished. </summary>
    /// <param name="userId"> The profile. </param>
    /// <param name="cancellationToken"> Request-aborted token. </param>
    public async Task<PlayerUserView?> GetUserAsync(int userId, CancellationToken cancellationToken)
    {
        await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken);
        var user = await db.PlayerUsers.AsNoTracking().FirstOrDefaultAsync(row => row.Id == userId, cancellationToken);
        return user == null ? null : PlayerUserView.From(user);
    }

    /// <summary> <c>GET /me/preferences</c>. </summary>
    /// <param name="userId"> The profile. </param>
    /// <param name="cancellationToken"> Request-aborted token. </param>
    public async Task<PlayerPreferences?> GetPreferencesAsync(int userId, CancellationToken cancellationToken)
    {
        await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken);
        var user = await db.PlayerUsers.AsNoTracking().Where(row => row.Id == userId)
            .Select(row => new { row.PreferencesJson }).FirstOrDefaultAsync(cancellationToken);
        return user == null ? null : PlayerPreferences.Parse(user.PreferencesJson);
    }

    /// <summary> <c>PUT /me/preferences</c>: applies the members present (validated) and returns the full preferences. </summary>
    /// <param name="userId"> The profile. </param>
    /// <param name="body"> The request body. </param>
    /// <param name="cancellationToken"> Request-aborted token. </param>
    public async Task<PlayerOutcome<PlayerPreferences>> SetPreferencesAsync(int userId, JsonElement body, CancellationToken cancellationToken)
    {
        using (await _lock.EnterAsync(cancellationToken))
        {
            await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken);
            var user = await db.PlayerUsers.FirstOrDefaultAsync(row => row.Id == userId, cancellationToken);
            if (user == null) return PlayerFailure.Unauthorized("Sign in again.");
            var updated = PlayerPreferences.Parse(user.PreferencesJson).Apply(body, out var error);
            if (updated == null) return PlayerFailure.BadRequest(error!);
            user.PreferencesJson = updated.Serialize();
            await db.SaveChangesAsync(cancellationToken);
            return updated;
        }
    }

    /******************************************************************
     *  Helpers
     ******************************************************************/

    private DateTime Now() => _clock.GetUtcNow().UtcDateTime;

    /// <summary>
    ///     When the PIN-verified chain of <paramref name="bearer"/> was anchored (its PIN entered) — when every renewal
    ///     condition holds: the bearer is an access token of <paramref name="device"/> and <paramref name="target"/> that still validates
    ///     (unexpired, device signed in, profile enabled and allowed on it), it is PIN-verified, a renewal from now would still end later than
    ///     now (<see cref="RenewedExpiry"/>), and the device has a live playback session of the profile. Otherwise null.
    /// </summary>
    private async Task<DateTime?> RenewalAnchorAsync(string? bearer, PlayerDevice device, PlayerUser target, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(bearer) || _presence == null) return null;
        var principal = await _authenticator.ValidateAccessTokenAsync(bearer, cancellationToken);
        if (principal is not { PinVerified: true } || principal.UserId != target.Id || principal.DeviceId != device.Id) return null;
        var hash = PlayerTokenFormat.Hash(bearer);
        PlayerAccessToken? row;
        await using (var db = await _contextFactory.CreateDbContextAsync(cancellationToken))
            row = await db.PlayerAccessTokens.AsNoTracking().FirstOrDefaultAsync(token => token.TokenHash == hash, cancellationToken);
        var now = Now();
        if (row is not { PinVerified: true } || row.PlayerDeviceId != device.Id || row.PlayerUserId != target.Id || PlayerTime.Utc(row.ExpiresAt) <= now) return null;
        var anchor = PlayerTime.Utc(row.CreatedAt);
        if (RenewedExpiry(anchor, now) == null) return null;
        if (RenewalUntil(anchor, now, target.Id, device.Id, PlayerTime.Utc(row.ExpiresAt)) == null) return null;   // it must still extend the bearer enough
        return _presence.HasLiveSession(target.Id, device.Id) ? anchor : null;
    }

    /// <summary>
    ///     The expiry a renewal at <paramref name="now"/> of a bearer expiring at <paramref name="bearerExpires"/> mints, in a
    ///     chain anchored at <paramref name="anchor"/> — <see cref="RenewedExpiry"/>, and when the owner turned it on
    ///     (<see cref="MediaServerSettings.PinRenewalCapToRuntime"/>) no later than the playing title's end watched straight through from
    ///     where its session started (<see cref="IPlaybackPresence.PlaybackEndsAt"/>: the runtime that remained then) plus
    ///     <see cref="PlayerAccountOptions.RenewalRuntimeSlack"/> — or null: the PIN is due, the renewal would not extend the bearer by
    ///     <see cref="PlayerAccountOptions.MinimumRenewalExtension"/> (without that minimum, in a chain's last half hour every renewal would answer 200 with
    ///     the same expiry, and a player renewing before every request in its last minute would spend the device's token budget, the PIN entry
    ///     due at the horizon included), or the owner's playing rule (<see cref="MediaServerSettings.PinRenewalRequiresPlaying"/>) does
    ///     not hold: no session of the profile on the device reported an advancing <c>playing</c> position within
    ///     <see cref="MediaServerSettings.PinRenewalPlayingWindowMinutes"/>.
    /// </summary>
    private DateTime? RenewalUntil(DateTime anchor, DateTime now, int userId, int deviceId, DateTime bearerExpires)
    {
        if (RenewedExpiry(anchor, now) is not { } until) return null;
        var settings = _settings?.Current;
        // And the latest report of the device's live sessions of the profile is not "paused" — a pause renews
        // nothing at once (not for up to the window after it; the player counts it so too).
        if ((settings?.PinRenewalRequiresPlaying ?? new MediaServerSettings().PinRenewalRequiresPlaying)
            && (_presence?.LatestReportPaused(userId, deviceId) == true
                || !(_presence?.LastAdvancedPlayingAt(userId, deviceId) is { } played && now - played <= TimeSpan.FromMinutes(settings?.PinRenewalPlayingWindowMinutes ?? 10))))
            return null;
        if (settings?.PinRenewalCapToRuntime == true && _presence?.PlaybackEndsAt(userId, deviceId) is { } ends)
        {
            var cap = ends + _options.RenewalRuntimeSlack;
            if (cap < until) until = cap;
        }
        return until - bearerExpires >= _options.MinimumRenewalExtension ? until : null;
    }

    /// <summary>
    ///     The expiry of a token renewed at <paramref name="now"/> in a chain anchored at <paramref name="anchor"/> —
    ///     <see cref="PlayerAccountOptions.RenewedAccessTokenLifetime"/> from now, never past the anchor plus
    ///     <see cref="PlayerAccountOptions.PinRenewalHorizon"/>; null when that leaves nothing (the PIN is due).
    /// </summary>
    private DateTime? RenewedExpiry(DateTime anchor, DateTime now)
    {
        var until = Min(now + _options.RenewedAccessTokenLifetime, anchor + _options.PinRenewalHorizon);
        return until > now ? until : null;
        static DateTime Min(DateTime a, DateTime b) => a <= b ? a : b;
    }

    private (string Token, DateTime ExpiresAt) AddAccessToken(MediaServerDbContext db, int userId, int deviceId, bool pinVerified, DateTime now,
                                                             DateTime? createdAt = null, DateTime? expires = null)
    {
        var token     = PlayerTokenFormat.NewAccessToken();
        var expiresAt = expires ?? now + _options.AccessTokenLifetime;
        db.PlayerAccessTokens.Add(new PlayerAccessToken
        {
            TokenHash      = PlayerTokenFormat.Hash(token),
            PlayerUserId   = userId,
            PlayerDeviceId = deviceId,
            CreatedAt      = createdAt ?? now,
            ExpiresAt      = expiresAt,
            PinVerified    = pinVerified,
        });
        return (token, expiresAt);
    }

    private PlayerFailure Busy()
        => PlayerFailure.Capacity("The server is busy signing other players in. Try again in a moment.", _gate.RetryAfterSeconds);

    private static PlayerFailure TooManyAttempts(int retryAfterSeconds)
        => new(StatusCodes.Status429TooManyRequests, MediaApiErrorCodes.TooManyAttempts,
               "Too many sign-in attempts. Wait a moment and try again.", Math.Max(1, retryAfterSeconds));

    private static PlayerFailure PinInvalid(int retryAfterSeconds)
        => new(StatusCodes.Status403Forbidden, MediaApiErrorCodes.PinInvalid,
               retryAfterSeconds > 0 ? "Too many wrong PINs. Wait a moment and try again." : "That PIN isn't right.",
               retryAfterSeconds > 0 ? retryAfterSeconds : null);

    private PlayerFailure DeviceLimit(IReadOnlyList<PlayerDevice> live)
        => new(StatusCodes.Status409Conflict, MediaApiErrorCodes.DeviceLimit,
               $"This account is already signed in on {live.Count} devices, the most allowed. Remove one in Snacks (Media Server > Players) and sign in again.",
               Extra: new Dictionary<string, object?>
               {
                   ["devices"] = live.Select(device => new PlayerDeviceSummary
                   {
                       Id         = device.Id,
                       Name       = device.Name,
                       Platform   = device.Platform,
                       CreatedAt  = PlayerTime.Utc(device.CreatedAt),
                       LastSeenAt = PlayerTime.Utc(device.LastSeenAt),
                   }).ToList(),
               });

    private static string? Clean(string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var clean = new string(value.Trim().Where(c => !char.IsControl(c)).ToArray());
        if (clean.Length == 0) return null;
        return clean.Length > maxLength ? clean[..maxLength] : clean;
    }
}
