namespace Snacks.MediaServer.Data;

/// <summary> A household (v1 has one implicit household; its members are the household profiles). </summary>
public sealed class Household
{
    /// <summary> Primary key. </summary>
    public int Id { get; set; }

    /// <summary> Display name. </summary>
    public string Name { get; set; } = "";
}

/// <summary> A player account (profile). Separate from the control-panel administrator. </summary>
public sealed class PlayerUser
{
    /// <summary> Primary key. </summary>
    public int Id { get; set; }

    /// <summary> Normalized (trimmed, lower-cased) sign-in name; unique. </summary>
    public string Username { get; set; } = "";

    /// <summary> Name shown in the profile picker. </summary>
    public string DisplayName { get; set; } = "";

    /// <summary> Password hash (format owned by the accounts service). </summary>
    public string PasswordHash { get; set; } = "";

    /// <summary> PIN hash; <see langword="null"/> when the profile has no PIN. </summary>
    public string? PinHash { get; set; }

    /// <summary>
    ///     The PIN's length (4–8 digits), so a player's PIN pad unlocks as the last digit is typed; <see langword="null"/> without
    ///     a PIN, or for a PIN set before the length was kept (learnt at its next unlock).
    /// </summary>
    public int? PinLength { get; set; }

    /// <summary> Avatar background color (<c>#rrggbb</c>). </summary>
    public string? AvatarColor { get; set; }

    /// <summary> Whether this user appears as a profile on household-scoped devices. </summary>
    public bool IsHouseholdProfile { get; set; }

    /// <summary> Highest allowed movie rating rank; <see langword="null"/> = unrestricted. </summary>
    public int? MaxMovieRank { get; set; }

    /// <summary> Highest allowed TV rating rank; <see langword="null"/> = unrestricted. </summary>
    public int? MaxTvRank { get; set; }

    /// <summary> Whether unrated items are visible when a rating limit applies. </summary>
    public bool AllowUnrated { get; set; } = true;

    /// <summary> Whether the user may see every library (else only <see cref="PlayerUserLibrary"/> rows). </summary>
    public bool AllLibraries { get; set; } = true;

    /// <summary> Server-side playback preferences (audio/subtitle language, subtitle mode, autoplay). </summary>
    public string? PreferencesJson { get; set; }

    /// <summary> Whether the user may sign in. </summary>
    public bool Enabled { get; set; } = true;

    /// <summary> Bumped on every security-relevant change; cached token validations compare it. </summary>
    public int Version { get; set; }

    /// <summary> UTC creation time. </summary>
    public DateTime CreatedAt { get; set; }
}

/// <summary> Library allow-list entry for a user with <see cref="PlayerUser.AllLibraries"/> = false. Cascade from both. </summary>
public sealed class PlayerUserLibrary
{
    /// <summary> The user. </summary>
    public int PlayerUserId { get; set; }

    /// <summary> The library. </summary>
    public int LibraryId { get; set; }
}

/// <summary> A signed-in device holding a refresh token. </summary>
public sealed class PlayerDevice
{
    /// <summary> Primary key. </summary>
    public int Id { get; set; }

    /// <summary> The user who signed in on this device (cascade). </summary>
    public int PlayerUserId { get; set; }

    /// <summary> Device name supplied at sign-in. </summary>
    public string Name { get; set; } = "";

    /// <summary> Client platform (<c>darwin</c>, <c>win32</c>, <c>linux</c> …). </summary>
    public string Platform { get; set; } = "";

    /// <summary> SHA-256 hex of the refresh token; unique. </summary>
    public string RefreshTokenHash { get; set; } = "";

    /// <summary> Whether the device may switch between household profiles. </summary>
    public bool HouseholdScoped { get; set; }

    /// <summary> UTC sign-in time. </summary>
    public DateTime CreatedAt { get; set; }

    /// <summary> UTC time the device was last seen. </summary>
    public DateTime LastSeenAt { get; set; }

    /// <summary> UTC expiry of the refresh token (90-day sliding). </summary>
    public DateTime ExpiresAt { get; set; }

    /// <summary> UTC revocation time; <see langword="null"/> while active. </summary>
    public DateTime? RevokedAt { get; set; }

    /// <summary> Bumped on revocation/security changes; cached validations compare it. </summary>
    public int Version { get; set; }
}

/// <summary> A short-lived access token for one profile on one device. </summary>
public sealed class PlayerAccessToken
{
    /// <summary> Primary key. </summary>
    public int Id { get; set; }

    /// <summary> SHA-256 hex of the access token; unique. </summary>
    public string TokenHash { get; set; } = "";

    /// <summary> The active profile (cascade). </summary>
    public int PlayerUserId { get; set; }

    /// <summary> The device that minted the token (cascade: revoking a device kills its tokens). </summary>
    public int PlayerDeviceId { get; set; }

    /// <summary>
    ///     UTC issue time. Of a PIN-verified token, the time its PIN was entered — a token renewed without the PIN during
    ///     playback carries the time of the one it renews (the chain's anchor), so no chain expires later than it plus
    ///     <see cref="Accounts.PlayerAccountOptions.PinRenewalHorizon"/>. Nothing else reads it.
    /// </summary>
    public DateTime CreatedAt { get; set; }

    /// <summary> UTC expiry (12 h; 30 min for a renewal, never past the chain's anchor + 24 h). </summary>
    public DateTime ExpiresAt { get; set; }

    /// <summary> Whether the profile's PIN was entered when the token was minted (or when the token it renewed was). </summary>
    public bool PinVerified { get; set; }
}

/// <summary>
///     Per-user state of one catalog item. The item FK is Restrict, so no catalog delete can
///     silently drop watch state; merges move these rows first.
/// </summary>
public sealed class UserItemState
{
    /// <summary> The user (cascade). </summary>
    public int PlayerUserId { get; set; }

    /// <summary> The item (Restrict). </summary>
    public int CatalogItemId { get; set; }

    /// <summary> Resume position in playback-timeline seconds. </summary>
    public double PositionSeconds { get; set; }

    /// <summary> Whether the item was watched to completion. </summary>
    public bool Completed { get; set; }

    /// <summary> Completed plays. </summary>
    public int PlayCount { get; set; }

    /// <summary> UTC time of the last play. </summary>
    public DateTime? LastPlayedAt { get; set; }

    /// <summary> Version last played (resume prefers it). SET NULL when the file is purged. </summary>
    public int? LastFileId { get; set; }

    /// <summary> Whether the item is on the user's My List. </summary>
    public bool InMyList { get; set; }

    /// <summary> UTC time the item was added to My List. </summary>
    public DateTime? MyListAddedAt { get; set; }

    /// <summary> UTC time the user hid the item from Continue watching (cleared by the next play). </summary>
    public DateTime? HiddenFromContinueAt { get; set; }

    /// <summary> UTC time of the last change. </summary>
    public DateTime UpdatedAt { get; set; }
}

/// <summary> One playback (session) in a user's history. </summary>
public sealed class PlaybackHistory
{
    /// <summary> Primary key. </summary>
    public int Id { get; set; }

    /// <summary> The user (cascade). </summary>
    public int PlayerUserId { get; set; }

    /// <summary> The item played (Restrict). </summary>
    public int CatalogItemId { get; set; }

    /// <summary> Title at play time, so history stays readable after renames/merges. </summary>
    public string TitleSnapshot { get; set; } = "";

    /// <summary> The version played; SET NULL when the file is purged. </summary>
    public int? LibraryFileId { get; set; }

    /// <summary> The device; SET NULL when the device is deleted. </summary>
    public int? DeviceId { get; set; }

    /// <summary> UTC start. </summary>
    public DateTime StartedAt { get; set; }

    /// <summary> UTC end; <see langword="null"/> while playing. </summary>
    public DateTime? EndedAt { get; set; }

    /// <summary> Start position in seconds. </summary>
    public double StartPosition { get; set; }

    /// <summary> Last reported position in seconds. </summary>
    public double? EndPosition { get; set; }

    /// <summary> Whether the play reached completion. </summary>
    public bool Completed { get; set; }

    /// <summary> How the playback was delivered. </summary>
    public PlayMethod PlayMethod { get; set; }

    /// <summary> Cluster node that produced transcoded video, if any. </summary>
    public string? VideoNode { get; set; }
}
