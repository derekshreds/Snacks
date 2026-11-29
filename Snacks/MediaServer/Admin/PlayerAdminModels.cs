using System.Text.Json;
using Snacks.MediaServer.Accounts;
using Snacks.MediaServer.Catalog.Ratings;
using Snacks.MediaServer.Data;

namespace Snacks.MediaServer.Admin;

/******************************************************************
 *  Views (never carry a password, PIN or token hash)
 ******************************************************************/

/// <summary> A player profile as the Players &amp; households page shows it. </summary>
public sealed class PlayerAdminView
{
    /// <summary> Profile id. </summary>
    public required int Id { get; init; }

    /// <summary> Sign-in name (lower-case). </summary>
    public required string Username { get; init; }

    /// <summary> Display name. </summary>
    public required string DisplayName { get; init; }

    /// <summary> Avatar as players see it (palette color when none was chosen). </summary>
    public required PlayerAvatarView Avatar { get; init; }

    /// <summary> The chosen avatar color, or <see langword="null"/> (automatic). </summary>
    public required string? AvatarColor { get; init; }

    /// <summary> Whether the profile is listed on household-scoped devices. </summary>
    public required bool IsHouseholdProfile { get; init; }

    /// <summary> Whether the profile may sign in. </summary>
    public required bool Enabled { get; init; }

    /// <summary> Whether the profile has a PIN. </summary>
    public required bool HasPin { get; init; }

    /// <summary> Whether any parental control applies. </summary>
    public required bool Restricted { get; init; }

    /// <summary> Highest allowed movie rank (age-like scale), or <see langword="null"/>. </summary>
    public required int? MaxMovieRank { get; init; }

    /// <summary> <see cref="MaxMovieRank"/> as a certification of the configured rating country (e.g. <c>PG-13</c>). </summary>
    public required string? MaxMovieRating { get; init; }

    /// <summary> Highest allowed TV rank, or <see langword="null"/>. </summary>
    public required int? MaxTvRank { get; init; }

    /// <summary> <see cref="MaxTvRank"/> as a certification of the configured rating country (e.g. <c>TV-PG</c>). </summary>
    public required string? MaxTvRating { get; init; }

    /// <summary> Whether unrated movies/TV are visible. </summary>
    public required bool AllowUnrated { get; init; }

    /// <summary> Whether every library is visible. </summary>
    public required bool AllLibraries { get; init; }

    /// <summary> Allowed libraries when <see cref="AllLibraries"/> is false. </summary>
    public required IReadOnlyList<int> LibraryIds { get; init; }

    /// <summary> Creation time (UTC). </summary>
    public required DateTime CreatedAt { get; init; }

    /// <summary> Latest activity over its devices (UTC), or <see langword="null"/>. </summary>
    public required DateTime? LastSeenAt { get; init; }

    /// <summary> Devices it is signed in on now. </summary>
    public required int ActiveDevices { get; init; }
}

/// <summary> A device as the Players page shows it. </summary>
public sealed class PlayerAdminDevice
{
    /// <summary> Device id. </summary>
    public required int Id { get; init; }

    /// <summary> Name given at sign-in. </summary>
    public required string Name { get; init; }

    /// <summary> Platform given at sign-in. </summary>
    public required string Platform { get; init; }

    /// <summary> Sign-in time (UTC). </summary>
    public required DateTime CreatedAt { get; init; }

    /// <summary> Last activity (UTC; updated at most hourly). </summary>
    public required DateTime LastSeenAt { get; init; }

    /// <summary> When the sign-in expires unless used (UTC). </summary>
    public required DateTime ExpiresAt { get; init; }

    /// <summary> When it was signed out or revoked (UTC), or <see langword="null"/>. </summary>
    public required DateTime? RevokedAt { get; init; }

    /// <summary> Whether it may switch between household profiles. </summary>
    public required bool HouseholdScoped { get; init; }

    /// <summary> Whether the sign-in still works (not revoked, not expired). </summary>
    public required bool Active { get; init; }
}

/// <summary> Row counts shown before a profile is deleted. </summary>
/// <param name="Devices"> Devices (any state). </param>
/// <param name="ActiveDevices"> Devices signed in now. </param>
/// <param name="ItemStates"> Watch progress / watched / My List rows. </param>
/// <param name="History"> Playback history rows. </param>
public sealed record PlayerAdminCounts(int Devices, int ActiveDevices, int ItemStates, int History);

/// <summary> <c>GET /api/media-server/players/{id}</c>. </summary>
/// <param name="Player"> The profile. </param>
/// <param name="Devices"> Its devices, most recently seen first. </param>
/// <param name="Counts"> What a delete would remove. </param>
public sealed record PlayerAdminDetail(PlayerAdminView Player, IReadOnlyList<PlayerAdminDevice> Devices, PlayerAdminCounts Counts);

/// <summary> One step of a "maximum rating" picker. </summary>
/// <param name="Label"> Certification (e.g. <c>PG-13</c>). </param>
/// <param name="Rank"> Its rank (the value to send as <c>maxMovieRank</c>/<c>maxTvRank</c>). </param>
public sealed record PlayerRatingOption(string Label, int Rank);

/// <summary> A library for the access checklist. </summary>
/// <param name="Id"> Library id. </param>
/// <param name="Name"> Library name. </param>
/// <param name="Kind"> <c>video</c> or <c>music</c>. </param>
public sealed record PlayerLibraryOption(int Id, string Name, string Kind);

/// <summary> <c>GET /api/media-server/players</c>: profiles plus everything the page needs to edit them. </summary>
public sealed class PlayerAdminList
{
    /// <summary> Profiles by display name. </summary>
    public required IReadOnlyList<PlayerAdminView> Items { get; init; }

    /// <summary> Whether control-panel sign-in is on (parental controls can be saved only then). </summary>
    public required bool AdminAuthEnabled { get; init; }

    /// <summary> Restrictions exist while control-panel sign-in is off ("not tamper-proof" banner). </summary>
    public required bool NotTamperProof { get; init; }

    /// <summary> The configured rating country the pickers use. </summary>
    public required string RatingCountry { get; init; }

    /// <summary> Picker steps per system: <c>{ movie: [...], tv: [...] }</c>. </summary>
    public required IReadOnlyDictionary<string, IReadOnlyList<PlayerRatingOption>> Ratings { get; init; }

    /// <summary> Libraries for the access checklist. </summary>
    public required IReadOnlyList<PlayerLibraryOption> Libraries { get; init; }

    /// <summary>
    ///     Input rules: <c>{ usernamePattern, passwordMinLength, pinPattern, maxDevicesPerUser, displayNameMaxLength,
    ///     avatarPalette }</c> (<c>avatarPalette</c>: the <c>#rrggbb</c> colors automatic avatars use).
    /// </summary>
    public required object Rules { get; init; }
}

/// <summary> Result of a delete. </summary>
/// <param name="Id"> The deleted profile. </param>
/// <param name="Deleted"> Always true. </param>
/// <param name="Removed"> What was removed with it. </param>
public sealed record PlayerDeleteResult(int Id, bool Deleted, PlayerAdminCounts Removed);

/******************************************************************
 *  Request parsing
 ******************************************************************/

/// <summary>
///     The editable fields of a profile as sent by the admin API (create and partial update). Parsed from the raw JSON so
///     an omitted member ("keep") is distinguished from an explicit <see langword="null"/> ("clear the limit").
/// </summary>
internal sealed class PlayerDraft
{
    public bool HasUsername, HasDisplayName, HasAvatarColor, HasHousehold, HasEnabled, HasMovieRank, HasTvRank, HasAllowUnrated, HasAllLibraries, HasLibraryIds;

    public string? Username, DisplayName, AvatarColor, Password, Pin;
    public bool IsHouseholdProfile, Enabled = true, AllowUnrated = true, AllLibraries = true;
    public int? MaxMovieRank, MaxTvRank;
    public int[] LibraryIds = [];

    /// <summary> Every rank on any supported ladder lies in [0, <see cref="MaxRank"/>]. </summary>
    public static readonly int MaxRank = CertificationLadder.Countries
        .SelectMany(country => CertificationLadder.LadderFor(country, RatingSystem.Movie).Concat(CertificationLadder.LadderFor(country, RatingSystem.Tv)))
        .Max(step => step.Rank);

    /// <summary> Parses <paramref name="body"/>; problems are collected in <paramref name="problems"/>. </summary>
    public static PlayerDraft Parse(JsonElement body, string ratingCountry, bool withSecrets, List<string> problems)
    {
        var draft = new PlayerDraft();
        if (body.ValueKind != JsonValueKind.Object)
        {
            problems.Add("Send the player as a JSON object.");
            return draft;
        }

        draft.HasUsername    = ReadString(body, "username", ref draft.Username, problems);
        draft.HasDisplayName = ReadString(body, "displayName", ref draft.DisplayName, problems);
        draft.HasAvatarColor = ReadString(body, "avatarColor", ref draft.AvatarColor, problems);
        draft.HasHousehold   = ReadBool(body, "isHouseholdProfile", ref draft.IsHouseholdProfile, problems);
        draft.HasEnabled     = ReadBool(body, "enabled", ref draft.Enabled, problems);
        draft.HasAllowUnrated = ReadBool(body, "allowUnrated", ref draft.AllowUnrated, problems);
        draft.HasAllLibraries = ReadBool(body, "allLibraries", ref draft.AllLibraries, problems);
        draft.HasMovieRank   = ReadRank(body, "maxMovieRank", ratingCountry, RatingSystem.Movie, ref draft.MaxMovieRank, problems);
        draft.HasTvRank      = ReadRank(body, "maxTvRank", ratingCountry, RatingSystem.Tv, ref draft.MaxTvRank, problems);

        if (body.TryGetProperty("libraryIds", out var ids))
        {
            draft.HasLibraryIds = true;
            if (ids.ValueKind == JsonValueKind.Array && ids.EnumerateArray().All(id => id.ValueKind == JsonValueKind.Number && id.TryGetInt32(out var v) && v > 0))
                draft.LibraryIds = ids.EnumerateArray().Select(id => id.GetInt32()).Distinct().Order().ToArray();
            else if (ids.ValueKind != JsonValueKind.Null)
                problems.Add("libraryIds must be a list of library ids.");
        }

        if (withSecrets)
        {
            ReadString(body, "password", ref draft.Password, problems);
            ReadString(body, "pin", ref draft.Pin, problems);
        }
        return draft;
    }

    private static bool ReadString(JsonElement body, string name, ref string? target, List<string> problems)
    {
        if (!body.TryGetProperty(name, out var value)) return false;
        if (value.ValueKind == JsonValueKind.Null) { target = null; return true; }
        if (value.ValueKind != JsonValueKind.String) { problems.Add($"{name} must be text."); return false; }
        target = value.GetString();
        return true;
    }

    private static bool ReadBool(JsonElement body, string name, ref bool target, List<string> problems)
    {
        if (!body.TryGetProperty(name, out var value)) return false;
        if (value.ValueKind is JsonValueKind.True or JsonValueKind.False) { target = value.GetBoolean(); return true; }
        problems.Add($"{name} must be true or false.");
        return false;
    }

    /// <summary> A rank (0–<see cref="MaxRank"/>), a certification label of the configured country, or null (no limit). </summary>
    private static bool ReadRank(JsonElement body, string name, string country, RatingSystem system, ref int? target, List<string> problems)
    {
        if (!body.TryGetProperty(name, out var value)) return false;
        switch (value.ValueKind)
        {
            case JsonValueKind.Null:
                target = null;
                return true;
            case JsonValueKind.Number when value.TryGetInt32(out var rank) && rank >= 0 && rank <= MaxRank:
                target = rank;
                return true;
            case JsonValueKind.String when CertificationLadder.Find(country, system, value.GetString()) is { } step:
                target = step.Rank;
                return true;
            default:
                problems.Add($"{name} must be a rank from 0 to {MaxRank}, a {country} {(system == RatingSystem.Movie ? "movie" : "TV")} rating, or null.");
                return false;
        }
    }
}
