using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Snacks.MediaServer.Accounts;
using Snacks.MediaServer.Catalog.Ratings;
using Snacks.MediaServer.Data;
using Snacks.MediaServer.Events;

namespace Snacks.MediaServer.Admin;

/// <summary>
///     Administration of player profiles for the Players &amp; households page (<c>/api/media-server/players…</c>): create,
///     edit, enable/disable and delete profiles, reset passwords, set or clear PINs, parental controls (maximum movie/TV
///     rating, unrated titles, library access), the household flag, devices and "sign out everywhere". Profiles exist only
///     through this service (no self-registration), and players cannot change any of this themselves.
///     <para>Every security-relevant change bumps the profile's <c>Version</c> and deletes its access tokens in the same
///     transaction, then evicts the validation cache (<see cref="PlayerRevocations"/>), so the next player request with an
///     old token fails at once. Password changes, disabling and "sign out everywhere" also revoke every device (refresh
///     token). Adding or tightening a parental control needs control-panel sign-in (<see cref="ParentalControlsGuard"/>,
///     <c>400 admin_auth_required</c>). Views never contain password, PIN or token hashes.</para>
/// </summary>
public sealed class PlayerAdminService
{
    private const string NotFoundMessage = "Player not found.";

    private readonly IDbContextFactory<MediaServerDbContext> _contextFactory;
    private readonly IPlayerCredentialHasher                 _hasher;
    private readonly PlayerHashGate                          _gate;
    private readonly PlayerAccountLock                       _lock;
    private readonly PlayerRevocations                       _revocations;
    private readonly ParentalControlsGuard                   _guard;
    private readonly MediaServerSettingsStore                _settings;
    private readonly PlayerAccountOptions                    _options;
    private readonly TimeProvider                            _clock;

    /// <summary> Creates the service. </summary>
    public PlayerAdminService(
        IDbContextFactory<MediaServerDbContext> contextFactory,
        IPlayerCredentialHasher                 hasher,
        PlayerHashGate                          gate,
        PlayerAccountLock                       accountLock,
        PlayerRevocations                       revocations,
        ParentalControlsGuard                   guard,
        MediaServerSettingsStore                settings,
        PlayerAccountOptions                    options,
        TimeProvider                            clock)
    {
        ArgumentNullException.ThrowIfNull(contextFactory);
        ArgumentNullException.ThrowIfNull(hasher);
        ArgumentNullException.ThrowIfNull(gate);
        ArgumentNullException.ThrowIfNull(accountLock);
        ArgumentNullException.ThrowIfNull(revocations);
        ArgumentNullException.ThrowIfNull(guard);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(clock);
        _contextFactory = contextFactory;
        _hasher         = hasher;
        _gate           = gate;
        _lock           = accountLock;
        _revocations    = revocations;
        _guard          = guard;
        _settings       = settings;
        _options        = options;
        _clock          = clock;
    }

    /******************************************************************
     *  Read
     ******************************************************************/

    /// <summary> Every profile plus the page's options (rating pickers, libraries, rules, auth state). </summary>
    /// <param name="cancellationToken"> Cancellation. </param>
    public async Task<PlayerAdminList> ListAsync(CancellationToken cancellationToken)
    {
        await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken);
        var users = await db.PlayerUsers.AsNoTracking().OrderBy(user => user.DisplayName).ThenBy(user => user.Id).ToListAsync(cancellationToken);
        var views = await ViewsAsync(db, users, cancellationToken);
        var country = _settings.Current.EffectiveRatingCountry;
        var libraries = await db.Libraries.AsNoTracking().OrderBy(library => library.Name)
            .Select(library => new { library.Id, library.Name, library.Kind }).ToListAsync(cancellationToken);

        return new PlayerAdminList
        {
            Items            = views,
            AdminAuthEnabled = _guard.AdminAuthEnabled,
            NotTamperProof   = _guard.IsNotTamperProof(users.Any(user => PlayerUserView.IsRestricted(user) || user.PinHash != null)),
            RatingCountry    = country,
            Ratings          = new Dictionary<string, IReadOnlyList<PlayerRatingOption>>
            {
                ["movie"] = Ladder(country, RatingSystem.Movie),
                ["tv"]    = Ladder(country, RatingSystem.Tv),
            },
            Libraries = libraries.Select(library => new PlayerLibraryOption(library.Id, library.Name, library.Kind == LibraryKind.Music ? "music" : "video")).ToList(),
            Rules     = new
            {
                usernamePattern   = PlayerCredentialRules.UsernamePattern,
                passwordMinLength = PlayerCredentialRules.PasswordMinLength,
                pinPattern        = PlayerCredentialRules.PinPattern,
                maxDevicesPerUser = _options.MaxDevicesPerUser,
                displayNameMaxLength = PlayerCredentialRules.DisplayNameMaxLength,
                avatarPalette     = PlayerCredentialRules.AvatarPalette,
            },
        };
    }

    /// <summary> One profile with its devices and what deleting it would remove, or <see langword="null"/>. </summary>
    /// <param name="id"> Profile id. </param>
    /// <param name="cancellationToken"> Cancellation. </param>
    public async Task<PlayerAdminDetail?> GetAsync(int id, CancellationToken cancellationToken)
    {
        await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken);
        return await DetailAsync(db, id, cancellationToken);
    }

    /// <summary> The profile's devices, most recently seen first. </summary>
    /// <param name="id"> Profile id. </param>
    /// <param name="cancellationToken"> Cancellation. </param>
    public async Task<IReadOnlyList<PlayerAdminDevice>?> DevicesAsync(int id, CancellationToken cancellationToken)
    {
        await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken);
        if (!await db.PlayerUsers.AnyAsync(user => user.Id == id, cancellationToken)) return null;
        return await DeviceViewsAsync(db, id, cancellationToken);
    }

    /******************************************************************
     *  Create / update
     ******************************************************************/

    /// <summary>
    ///     Creates a profile: <c>{ username, password, displayName?, pin?, avatarColor?, isHouseholdProfile?, enabled?,
    ///     maxMovieRank?, maxTvRank?, allowUnrated?, allLibraries?, libraryIds? }</c>.
    /// </summary>
    /// <param name="body"> The request body. </param>
    /// <param name="cancellationToken"> Cancellation. </param>
    public async Task<PlayerOutcome<PlayerAdminDetail>> CreateAsync(JsonElement body, CancellationToken cancellationToken)
    {
        var problems = new List<string>();
        var draft    = PlayerDraft.Parse(body, _settings.Current.EffectiveRatingCountry, withSecrets: true, problems);
        var username = PlayerCredentialRules.NormalizeUsername(draft.Username);
        if (!PlayerCredentialRules.IsValidUsername(username))
            problems.Add("Username must be 3–64 letters, digits, dots, dashes or underscores, starting with a letter or digit.");
        if (!PlayerCredentialRules.IsValidPassword(draft.Password))
            problems.Add($"Password must be {PlayerCredentialRules.PasswordMinLength}–{PlayerCredentialRules.PasswordMaxLength} characters.");
        if (draft.Pin != null && !PlayerCredentialRules.IsValidPin(draft.Pin)) problems.Add("PIN must be 4–8 digits.");
        var displayName = ValidateDisplayName(draft.HasDisplayName ? draft.DisplayName : username, problems);
        var avatarColor = ValidateAvatarColor(draft, problems);
        var user = new PlayerUser
        {
            Username           = username,
            DisplayName        = displayName ?? username,
            AvatarColor        = avatarColor,
            IsHouseholdProfile = draft.IsHouseholdProfile,
            Enabled            = draft.Enabled,
            MaxMovieRank       = draft.MaxMovieRank,
            MaxTvRank          = draft.MaxTvRank,
            AllowUnrated       = draft.AllowUnrated,
            AllLibraries       = draft.AllLibraries,
        };
        if (!user.AllLibraries && draft.LibraryIds.Length == 0) problems.Add("Choose at least one library, or allow every library.");
        if (problems.Count > 0) return PlayerFailure.BadRequest(string.Join(" ", problems));

        if (_guard.EnsureAllowed(ParentalControlsGuard.IntroducesRestriction(null, user, draft.Pin != null, !user.AllLibraries)) != null)
            return AdminAuthRequired();

        using (var slot = await _gate.TryEnterAsync(cancellationToken))
        {
            if (slot == null) return Busy();
            user.PasswordHash = _hasher.HashPassword(draft.Password!);
            if (draft.Pin != null)
            {
                user.PinHash   = _hasher.HashPin(draft.Pin);
                user.PinLength = draft.Pin.Length;
            }
        }

        using (await _lock.EnterAsync(cancellationToken))
        {
            await using var db          = await _contextFactory.CreateDbContextAsync(cancellationToken);
            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
            if (await db.PlayerUsers.AnyAsync(other => other.Username == username, cancellationToken))
                return PlayerFailure.BadRequest("That username is already in use.");
            if (!user.AllLibraries)
            {
                var missing = await MissingLibrariesAsync(db, draft.LibraryIds, cancellationToken);
                if (missing != null) return missing;
            }
            user.CreatedAt = Now();
            db.PlayerUsers.Add(user);
            await db.SaveChangesAsync(cancellationToken);
            if (!user.AllLibraries)
            {
                db.PlayerUserLibraries.AddRange(draft.LibraryIds.Select(libraryId => new PlayerUserLibrary { PlayerUserId = user.Id, LibraryId = libraryId }));
                await db.SaveChangesAsync(cancellationToken);
            }
            await transaction.CommitAsync(cancellationToken);
            return (await DetailAsync(db, user.Id, cancellationToken))!;
        }
    }

    /// <summary>
    ///     Partially updates a profile: <c>{ username?, displayName?, avatarColor?, isHouseholdProfile?, enabled?,
    ///     maxMovieRank?, maxTvRank?, allowUnrated?, allLibraries?, libraryIds? }</c>. Omitted members keep their value;
    ///     <c>null</c> ranks remove the limit. A change to the household flag, enabled state, ratings, unrated or library
    ///     access invalidates the profile's tokens; disabling also revokes its devices; a household-flag change re-scopes its
    ///     devices (and invalidates the other profiles' tokens on them).
    /// </summary>
    /// <param name="id"> Profile id. </param>
    /// <param name="body"> The request body. </param>
    /// <param name="cancellationToken"> Cancellation. </param>
    public async Task<PlayerOutcome<PlayerAdminDetail>> UpdateAsync(int id, JsonElement body, CancellationToken cancellationToken)
    {
        var problems = new List<string>();
        var draft    = PlayerDraft.Parse(body, _settings.Current.EffectiveRatingCountry, withSecrets: false, problems);
        if (problems.Count > 0) return PlayerFailure.BadRequest(string.Join(" ", problems));

        int version;
        var invalidated = new List<InvalidatedDevice>();
        bool securityChange;
        var disabled = false;
        var householdUseEnded = false;
        bool hasPin;
        using (await _lock.EnterAsync(cancellationToken))
        {
            await using var db          = await _contextFactory.CreateDbContextAsync(cancellationToken);
            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
            var user = await db.PlayerUsers.FirstOrDefaultAsync(row => row.Id == id, cancellationToken);
            if (user == null) return PlayerFailure.NotFound(NotFoundMessage);
            var before          = Snapshot(user);
            var libraryIdsBefore = await db.PlayerUserLibraries.Where(row => row.PlayerUserId == id).Select(row => row.LibraryId)
                .OrderBy(libraryId => libraryId).ToArrayAsync(cancellationToken);

            if (draft.HasUsername)
            {
                var username = PlayerCredentialRules.NormalizeUsername(draft.Username);
                if (!PlayerCredentialRules.IsValidUsername(username))
                    problems.Add("Username must be 3–64 letters, digits, dots, dashes or underscores, starting with a letter or digit.");
                else if (username != user.Username && await db.PlayerUsers.AnyAsync(other => other.Username == username && other.Id != id, cancellationToken))
                    problems.Add("That username is already in use.");
                else user.Username = username;
            }
            if (draft.HasDisplayName && ValidateDisplayName(draft.DisplayName, problems) is { } displayName) user.DisplayName = displayName;
            if (draft.HasAvatarColor) user.AvatarColor = ValidateAvatarColor(draft, problems);
            if (draft.HasHousehold)    user.IsHouseholdProfile = draft.IsHouseholdProfile;
            if (draft.HasEnabled)      user.Enabled            = draft.Enabled;
            if (draft.HasMovieRank)    user.MaxMovieRank       = draft.MaxMovieRank;
            if (draft.HasTvRank)       user.MaxTvRank          = draft.MaxTvRank;
            if (draft.HasAllowUnrated) user.AllowUnrated       = draft.AllowUnrated;
            if (draft.HasAllLibraries) user.AllLibraries       = draft.AllLibraries;
            var libraryIdsAfter = user.AllLibraries ? Array.Empty<int>() : draft.HasLibraryIds ? draft.LibraryIds : libraryIdsBefore;
            if (!user.AllLibraries && libraryIdsAfter.Length == 0) problems.Add("Choose at least one library, or allow every library.");
            if (problems.Count > 0) return PlayerFailure.BadRequest(string.Join(" ", problems));

            var librariesChanged = !libraryIdsBefore.SequenceEqual(libraryIdsAfter);
            if (_guard.EnsureAllowed(ParentalControlsGuard.IntroducesRestriction(before, user, pinSetOrChanged: false, librariesChanged)) != null)
                return AdminAuthRequired();
            if (librariesChanged && libraryIdsAfter.Length > 0)
            {
                var missing = await MissingLibrariesAsync(db, libraryIdsAfter, cancellationToken);
                if (missing != null) return missing;
            }

            var householdChanged = before.IsHouseholdProfile != user.IsHouseholdProfile;
            securityChange = householdChanged || librariesChanged
                             || before.Enabled != user.Enabled || before.MaxMovieRank != user.MaxMovieRank || before.MaxTvRank != user.MaxTvRank
                             || before.AllowUnrated != user.AllowUnrated || before.AllLibraries != user.AllLibraries;

            if (librariesChanged)
            {
                await db.PlayerUserLibraries.Where(row => row.PlayerUserId == id).ExecuteDeleteAsync(cancellationToken);
                db.PlayerUserLibraries.AddRange(libraryIdsAfter.Select(libraryId => new PlayerUserLibrary { PlayerUserId = id, LibraryId = libraryId }));
            }
            if (securityChange) await PlayerRevocations.BumpUserAsync(db, user, cancellationToken);
            if (before.Enabled && !user.Enabled)
            {
                invalidated.AddRange(await PlayerRevocations.RevokeUserDevicesAsync(db, id, Now(), cancellationToken));
                disabled = true;
            }
            else if (householdChanged)
            {
                var devices = await db.PlayerDevices.Where(device => device.PlayerUserId == id && device.RevokedAt == null).ToListAsync(cancellationToken);
                foreach (var device in devices)
                {
                    device.HouseholdScoped = user.IsHouseholdProfile;
                    invalidated.Add(await PlayerRevocations.ResetDeviceTokensAsync(db, device, cancellationToken));
                }
            }
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            version = user.Version;
            hasPin  = user.PinHash != null;
            // No longer usable on a device it did not sign in on itself — disabled, or no longer a household
            // profile; its own live devices are then all in `invalidated` (signed out, or reset and no longer household devices).
            householdUseEnded = (before.Enabled && !user.Enabled) || (before.IsHouseholdProfile && !user.IsHouseholdProfile);
        }

        // Limits, the household flag and enable/disable are access changes; a disable signs the profile's devices out.
        // With whether the profile has a PIN (its sessions' pinRequired).
        // And whether it ended the profile's use on other accounts' household devices (signedOut: "profile").
        if (securityChange)
            _revocations.UserChanged(id, version, invalidated, PlayerCredentialCause.Access, devicesSignedOut: disabled, hasPin: hasPin,
                                     householdUseEnded: householdUseEnded);
        return (await GetAsync(id, cancellationToken))!;
    }

    /******************************************************************
     *  Secrets
     ******************************************************************/

    /// <summary> Sets a new password: every device of the profile is signed out and every token stops working. </summary>
    /// <param name="id"> Profile id. </param>
    /// <param name="password"> The new password. </param>
    /// <param name="cancellationToken"> Cancellation. </param>
    public async Task<PlayerOutcome<PlayerAdminDetail>> SetPasswordAsync(int id, string? password, CancellationToken cancellationToken)
    {
        if (!PlayerCredentialRules.IsValidPassword(password))
            return PlayerFailure.BadRequest($"Password must be {PlayerCredentialRules.PasswordMinLength}–{PlayerCredentialRules.PasswordMaxLength} characters.");
        if (!await ExistsAsync(id, cancellationToken)) return PlayerFailure.NotFound(NotFoundMessage);

        string hash;
        using (var slot = await _gate.TryEnterAsync(cancellationToken))
        {
            if (slot == null) return Busy();
            hash = _hasher.HashPassword(password!);
        }
        return await MutateAsync(id, revokeDevices: true, (user, _) => { user.PasswordHash = hash; return Task.CompletedTask; }, cancellationToken,
                                 PlayerCredentialCause.Revocation);
    }

    /// <summary> Sets or changes the PIN (needs control-panel sign-in): every token of the profile stops working; devices stay signed in. </summary>
    /// <param name="id"> Profile id. </param>
    /// <param name="pin"> 4–8 digits. </param>
    /// <param name="cancellationToken"> Cancellation. </param>
    public async Task<PlayerOutcome<PlayerAdminDetail>> SetPinAsync(int id, string? pin, CancellationToken cancellationToken)
    {
        if (!PlayerCredentialRules.IsValidPin(pin)) return PlayerFailure.BadRequest("PIN must be 4–8 digits.");
        if (!await ExistsAsync(id, cancellationToken)) return PlayerFailure.NotFound(NotFoundMessage);
        if (_guard.EnsureAllowed(introducesRestriction: true) != null) return AdminAuthRequired();

        string hash;
        using (var slot = await _gate.TryEnterAsync(cancellationToken))
        {
            if (slot == null) return Busy();
            hash = _hasher.HashPin(pin!);
        }
        return await MutateAsync(id, revokeDevices: false, (user, _) => { user.PinHash = hash; user.PinLength = pin!.Length; return Task.CompletedTask; }, cancellationToken,
                                 PlayerCredentialCause.Access);
    }

    /// <summary> Removes the PIN: every token of the profile stops working (players re-activate it without a PIN). </summary>
    /// <param name="id"> Profile id. </param>
    /// <param name="cancellationToken"> Cancellation. </param>
    public Task<PlayerOutcome<PlayerAdminDetail>> ClearPinAsync(int id, CancellationToken cancellationToken)
        => MutateAsync(id, revokeDevices: false, (user, _) => { user.PinHash = null; user.PinLength = null; return Task.CompletedTask; }, cancellationToken,
                       PlayerCredentialCause.Access);

    /******************************************************************
     *  Devices
     ******************************************************************/

    /// <summary> Signs one device of the profile out (its refresh token and every access token minted on it). </summary>
    /// <param name="id"> Profile id. </param>
    /// <param name="deviceId"> Device id (must belong to the profile). </param>
    /// <param name="cancellationToken"> Cancellation. </param>
    public async Task<PlayerOutcome<PlayerAdminDetail>> RevokeDeviceAsync(int id, int deviceId, CancellationToken cancellationToken)
    {
        InvalidatedDevice revoked;
        using (await _lock.EnterAsync(cancellationToken))
        {
            await using var db          = await _contextFactory.CreateDbContextAsync(cancellationToken);
            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
            var device = await db.PlayerDevices.FirstOrDefaultAsync(row => row.Id == deviceId && row.PlayerUserId == id, cancellationToken);
            if (device == null) return PlayerFailure.NotFound("Device not found.");
            revoked = await PlayerRevocations.RevokeDeviceAsync(db, device, Now(), cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        _revocations.DeviceRevoked(revoked, id);
        return (await GetAsync(id, cancellationToken))!;
    }

    /// <summary> "Sign out everywhere": revokes every device of the profile and every token of it (household devices included). </summary>
    /// <param name="id"> Profile id. </param>
    /// <param name="cancellationToken"> Cancellation. </param>
    public Task<PlayerOutcome<PlayerAdminDetail>> SignOutEverywhereAsync(int id, CancellationToken cancellationToken)
        => MutateAsync(id, revokeDevices: true, (_, _) => Task.CompletedTask, cancellationToken, PlayerCredentialCause.Revocation);

    /******************************************************************
     *  Delete
     ******************************************************************/

    /// <summary>
    ///     Deletes a profile after the administrator typed its username (<paramref name="confirm"/>). Removes, bottom-up and
    ///     explicitly in one transaction: its access tokens (and every token minted on its devices), its playback history,
    ///     watch progress / watched / My List rows, library allow-list, devices, then the profile. History of other profiles
    ///     that played on its devices keeps the rows (device reference cleared).
    /// </summary>
    /// <param name="id"> Profile id. </param>
    /// <param name="confirm"> Must equal the profile's username (case-insensitive). </param>
    /// <param name="cancellationToken"> Cancellation. </param>
    public async Task<PlayerOutcome<PlayerDeleteResult>> DeleteAsync(int id, string? confirm, CancellationToken cancellationToken)
    {
        int[] deviceIds;
        PlayerAdminCounts removed;
        using (await _lock.EnterAsync(cancellationToken))
        {
            await using var db          = await _contextFactory.CreateDbContextAsync(cancellationToken);
            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
            var user = await db.PlayerUsers.AsNoTracking().FirstOrDefaultAsync(row => row.Id == id, cancellationToken);
            if (user == null) return PlayerFailure.NotFound(NotFoundMessage);
            if (PlayerCredentialRules.NormalizeUsername(confirm) != user.Username)
                return PlayerFailure.BadRequest($"To delete this player, confirm with its username (confirm={user.Username}).");

            var now = Now();
            deviceIds = await db.PlayerDevices.Where(device => device.PlayerUserId == id).Select(device => device.Id).ToArrayAsync(cancellationToken);
            var activeDevices = await db.PlayerDevices.CountAsync(device => device.PlayerUserId == id && device.RevokedAt == null && device.ExpiresAt > now, cancellationToken);

            await db.PlayerAccessTokens.Where(token => token.PlayerUserId == id || deviceIds.Contains(token.PlayerDeviceId)).ExecuteDeleteAsync(cancellationToken);
            await db.PlaybackHistory.Where(row => row.PlayerUserId != id && row.DeviceId != null && deviceIds.Contains(row.DeviceId.Value))
                .ExecuteUpdateAsync(set => set.SetProperty(row => row.DeviceId, (int?)null), cancellationToken);
            var history = await db.PlaybackHistory.Where(row => row.PlayerUserId == id).ExecuteDeleteAsync(cancellationToken);
            var states  = await db.UserItemStates.Where(row => row.PlayerUserId == id).ExecuteDeleteAsync(cancellationToken);
            await db.PlayerUserLibraries.Where(row => row.PlayerUserId == id).ExecuteDeleteAsync(cancellationToken);
            var devices = await db.PlayerDevices.Where(device => device.PlayerUserId == id).ExecuteDeleteAsync(cancellationToken);
            await db.PlayerUsers.Where(row => row.Id == id).ExecuteDeleteAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            removed = new PlayerAdminCounts(devices, activeDevices, states, history);
        }
        _revocations.UserDeleted(id, deviceIds);
        return new PlayerDeleteResult(id, true, removed);
    }

    /******************************************************************
     *  Helpers
     ******************************************************************/

    private DateTime Now() => _clock.GetUtcNow().UtcDateTime;

    /// <summary> Applies a security change under the lock: <paramref name="apply"/>, version bump + token deletion, optional device revocation. </summary>
    private async Task<PlayerOutcome<PlayerAdminDetail>> MutateAsync(int id, bool revokeDevices, Func<PlayerUser, MediaServerDbContext, Task> apply,
                                                                    CancellationToken cancellationToken, PlayerCredentialCause cause)
    {
        int version;
        bool hasPin;
        IReadOnlyList<InvalidatedDevice> revoked = [];
        using (await _lock.EnterAsync(cancellationToken))
        {
            await using var db          = await _contextFactory.CreateDbContextAsync(cancellationToken);
            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
            var user = await db.PlayerUsers.FirstOrDefaultAsync(row => row.Id == id, cancellationToken);
            if (user == null) return PlayerFailure.NotFound(NotFoundMessage);
            await apply(user, db);
            await PlayerRevocations.BumpUserAsync(db, user, cancellationToken);
            if (revokeDevices) revoked = await PlayerRevocations.RevokeUserDevicesAsync(db, id, Now(), cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            version = user.Version;
            hasPin  = user.PinHash != null;
        }
        _revocations.UserChanged(id, version, revoked, cause, devicesSignedOut: revokeDevices, hasPin: hasPin);
        return (await GetAsync(id, cancellationToken))!;
    }

    private async Task<bool> ExistsAsync(int id, CancellationToken cancellationToken)
    {
        await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken);
        return await db.PlayerUsers.AnyAsync(user => user.Id == id, cancellationToken);
    }

    private async Task<PlayerAdminDetail?> DetailAsync(MediaServerDbContext db, int id, CancellationToken cancellationToken)
    {
        var user = await db.PlayerUsers.AsNoTracking().FirstOrDefaultAsync(row => row.Id == id, cancellationToken);
        if (user == null) return null;
        var view    = (await ViewsAsync(db, [user], cancellationToken))[0];
        var devices = await DeviceViewsAsync(db, id, cancellationToken);
        var states  = await db.UserItemStates.CountAsync(row => row.PlayerUserId == id, cancellationToken);
        var history = await db.PlaybackHistory.CountAsync(row => row.PlayerUserId == id, cancellationToken);
        return new PlayerAdminDetail(view, devices, new PlayerAdminCounts(devices.Count, devices.Count(device => device.Active), states, history));
    }

    private async Task<IReadOnlyList<PlayerAdminView>> ViewsAsync(MediaServerDbContext db, IReadOnlyList<PlayerUser> users, CancellationToken cancellationToken)
    {
        var ids = users.Select(user => user.Id).ToArray();
        var now = Now();
        var libraries = (await db.PlayerUserLibraries.AsNoTracking().Where(row => ids.Contains(row.PlayerUserId)).ToListAsync(cancellationToken))
            .GroupBy(row => row.PlayerUserId).ToDictionary(group => group.Key, group => group.Select(row => row.LibraryId).Order().ToArray());
        var devices = (await db.PlayerDevices.AsNoTracking().Where(device => ids.Contains(device.PlayerUserId))
                .Select(device => new { device.PlayerUserId, device.LastSeenAt, Active = device.RevokedAt == null && device.ExpiresAt > now })
                .ToListAsync(cancellationToken))
            .GroupBy(device => device.PlayerUserId)
            .ToDictionary(group => group.Key, group => (LastSeen: group.Max(device => device.LastSeenAt), Active: group.Count(device => device.Active)));
        var country = _settings.Current.EffectiveRatingCountry;

        return users.Select(user =>
        {
            var deviceInfo = devices.GetValueOrDefault(user.Id);
            return new PlayerAdminView
            {
                Id                 = user.Id,
                Username           = user.Username,
                DisplayName        = user.DisplayName,
                Avatar             = PlayerAvatarView.From(user),
                AvatarColor        = user.AvatarColor,
                IsHouseholdProfile = user.IsHouseholdProfile,
                Enabled            = user.Enabled,
                HasPin             = user.PinHash != null,
                Restricted         = PlayerUserView.IsRestricted(user),
                MaxMovieRank       = user.MaxMovieRank,
                MaxMovieRating     = RatingLabel(country, RatingSystem.Movie, user.MaxMovieRank),
                MaxTvRank          = user.MaxTvRank,
                MaxTvRating        = RatingLabel(country, RatingSystem.Tv, user.MaxTvRank),
                AllowUnrated       = user.AllowUnrated,
                AllLibraries       = user.AllLibraries,
                LibraryIds         = user.AllLibraries ? [] : libraries.GetValueOrDefault(user.Id) ?? [],
                CreatedAt          = PlayerTime.Utc(user.CreatedAt),
                LastSeenAt         = devices.ContainsKey(user.Id) ? PlayerTime.Utc(deviceInfo.LastSeen) : null,
                ActiveDevices      = deviceInfo.Active,
            };
        }).ToList();
    }

    private async Task<IReadOnlyList<PlayerAdminDevice>> DeviceViewsAsync(MediaServerDbContext db, int id, CancellationToken cancellationToken)
    {
        var now = Now();
        var devices = await db.PlayerDevices.AsNoTracking().Where(device => device.PlayerUserId == id)
            .OrderByDescending(device => device.LastSeenAt).ThenByDescending(device => device.Id).ToListAsync(cancellationToken);
        return devices.Select(device => new PlayerAdminDevice
        {
            Id              = device.Id,
            Name            = device.Name,
            Platform        = device.Platform,
            CreatedAt       = PlayerTime.Utc(device.CreatedAt),
            LastSeenAt      = PlayerTime.Utc(device.LastSeenAt),
            ExpiresAt       = PlayerTime.Utc(device.ExpiresAt),
            RevokedAt       = PlayerTime.Utc(device.RevokedAt),
            HouseholdScoped = device.HouseholdScoped,
            Active          = device.RevokedAt == null && device.ExpiresAt > now,
        }).ToList();
    }

    private static async Task<PlayerFailure?> MissingLibrariesAsync(MediaServerDbContext db, int[] libraryIds, CancellationToken cancellationToken)
    {
        var known = await db.Libraries.Where(library => libraryIds.Contains(library.Id)).Select(library => library.Id).ToListAsync(cancellationToken);
        var missing = libraryIds.Except(known).ToArray();
        return missing.Length == 0 ? null : PlayerFailure.BadRequest($"Unknown library id(s): {string.Join(", ", missing)}.");
    }

    private static string? ValidateDisplayName(string? value, List<string> problems)
    {
        var name = new string((value ?? "").Trim().Where(c => !char.IsControl(c)).ToArray());
        if (name.Length is >= 1 and <= PlayerCredentialRules.DisplayNameMaxLength) return name;
        problems.Add($"Display name must be 1–{PlayerCredentialRules.DisplayNameMaxLength} characters.");
        return null;
    }

    private static string? ValidateAvatarColor(PlayerDraft draft, List<string> problems)
    {
        if (string.IsNullOrWhiteSpace(draft.AvatarColor)) return null;
        if (PlayerCredentialRules.IsValidAvatarColor(draft.AvatarColor.Trim())) return draft.AvatarColor.Trim().ToLowerInvariant();
        problems.Add("avatarColor must be a #rrggbb color.");
        return null;
    }

    private static PlayerUser Snapshot(PlayerUser user) => new()
    {
        Id                 = user.Id,
        Enabled            = user.Enabled,
        IsHouseholdProfile = user.IsHouseholdProfile,
        MaxMovieRank       = user.MaxMovieRank,
        MaxTvRank          = user.MaxTvRank,
        AllowUnrated       = user.AllowUnrated,
        AllLibraries       = user.AllLibraries,
        PinHash            = user.PinHash,
        PinLength          = user.PinLength,
    };

    private static IReadOnlyList<PlayerRatingOption> Ladder(string country, RatingSystem system)
        => CertificationLadder.LadderFor(country, system).Select(step => new PlayerRatingOption(step.Certification, step.Rank)).ToList();

    /// <summary> The highest certification of the configured country's ladder at or below <paramref name="rank"/>. </summary>
    private static string? RatingLabel(string country, RatingSystem system, int? rank)
        => rank == null ? null : CertificationLadder.LadderFor(country, system).LastOrDefault(step => step.Rank <= rank)?.Certification;

    private PlayerFailure Busy()
        => PlayerFailure.Capacity("The server is busy hashing other passwords. Try again in a moment.", _gate.RetryAfterSeconds);

    private static PlayerFailure AdminAuthRequired()
        => new(StatusCodes.Status400BadRequest, MediaApiErrorCodes.AdminAuthRequired, ParentalControlsGuard.Message);
}
