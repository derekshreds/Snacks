using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Mvc;
using Snacks.MediaServer.Data;

namespace Snacks.MediaServer.Accounts;

/******************************************************************
 *  Wire Shapes
 ******************************************************************/

/// <summary> The contract <c>User</c>: <c>{ id, username, displayName, hasPin, pinLength?, restricted, avatar: { color, initials } }</c>. </summary>
public sealed class PlayerUserView
{
    /// <summary> Profile id. </summary>
    public required int Id { get; init; }

    /// <summary> Sign-in name (normalized, lower-case). </summary>
    public required string Username { get; init; }

    /// <summary> Name shown in the profile picker. </summary>
    public required string DisplayName { get; init; }

    /// <summary> Whether switching to this profile needs its PIN. </summary>
    public required bool HasPin { get; init; }

    /// <summary> The PIN's length when known, so the player's pad unlocks as its last digit is typed; omitted without a PIN or while unknown. </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? PinLength { get; init; }

    /// <summary> Whether any parental control applies (rating limit, unrated hidden, library restriction). </summary>
    public required bool Restricted { get; init; }

    /// <summary> Avatar. </summary>
    public required PlayerAvatarView Avatar { get; init; }

    /// <summary> The view of <paramref name="user"/>. </summary>
    /// <param name="user"> The profile. </param>
    public static PlayerUserView From(PlayerUser user)
    {
        ArgumentNullException.ThrowIfNull(user);
        return new PlayerUserView
        {
            Id          = user.Id,
            Username    = user.Username,
            DisplayName = user.DisplayName,
            HasPin      = user.PinHash != null,
            PinLength   = user.PinHash != null && user.PinLength is >= PlayerCredentialRules.MinPinLength and <= PlayerCredentialRules.MaxPinLength ? user.PinLength : null,
            Restricted  = IsRestricted(user),
            Avatar      = PlayerAvatarView.From(user),
        };
    }

    /// <summary> Whether <paramref name="user"/> has any restriction (library rows are not needed: <c>AllLibraries=false</c> restricts by itself). </summary>
    /// <param name="user"> The profile. </param>
    public static bool IsRestricted(PlayerUser user)
        => user.MaxMovieRank != null || user.MaxTvRank != null || !user.AllowUnrated || !user.AllLibraries;
}

/// <summary> <c>avatar: { color, initials }</c>. </summary>
public sealed class PlayerAvatarView
{
    /// <summary> Background color <c>#rrggbb</c>. </summary>
    public required string Color { get; init; }

    /// <summary> Up to two initials. </summary>
    public required string Initials { get; init; }

    /// <summary> The avatar of <paramref name="user"/> (a palette color when none is stored). </summary>
    /// <param name="user"> The profile. </param>
    public static PlayerAvatarView From(PlayerUser user) => new()
    {
        Color    = PlayerCredentialRules.IsValidAvatarColor(user.AvatarColor) ? user.AvatarColor!.ToLowerInvariant()
                                                                               : PlayerCredentialRules.DefaultAvatarColor(user.Username),
        Initials = PlayerCredentialRules.Initials(user.DisplayName),
    };
}

/// <summary> <c>POST /auth/login</c> body. </summary>
public sealed class PlayerLoginRequest
{
    /// <summary> Username (case-insensitive). </summary>
    public string? Username { get; init; }

    /// <summary> Password. </summary>
    public string? Password { get; init; }

    /// <summary> Name of the signing-in device (shown to the administrator). </summary>
    public string? DeviceName { get; init; }

    /// <summary> Platform of the signing-in device (<c>darwin</c>, <c>win32</c>, <c>linux</c> …). </summary>
    public string? Platform { get; init; }
}

/// <summary> <c>POST /auth/login</c> response. </summary>
public sealed class PlayerLoginResponse
{
    /// <summary> The device refresh token (<c>snpr_…</c>). </summary>
    public required string RefreshToken { get; init; }

    /// <summary> An access token for the signed-in profile, or <see langword="null"/> when it has a PIN. </summary>
    public required string? AccessToken { get; init; }

    /// <summary> Access token expiry (UTC), or <see langword="null"/>. </summary>
    public required DateTime? ExpiresAt { get; init; }

    /// <summary> The signed-in profile. </summary>
    public required PlayerUserView User { get; init; }

    /// <summary> Whether this device may switch between household profiles (<c>GET /profiles</c>). </summary>
    public required bool HouseholdScoped { get; init; }
}

/// <summary> <c>POST /auth/token</c> body. </summary>
public sealed class PlayerTokenRequest
{
    /// <summary> The device refresh token. </summary>
    public string? RefreshToken { get; init; }

    /// <summary> The profile to activate (default: the profile that signed in on the device). </summary>
    public int? ProfileId { get; init; }

    /// <summary> The profile's PIN, when it has one. </summary>
    public string? Pin { get; init; }

    /// <summary>
    ///     Renew the PIN profile's current access token (the request's bearer) without its PIN — granted only while that
    ///     token is this device's and this profile's, unexpired and PIN-verified, and this device plays something for the profile; else the
    ///     usual <c>403 pin_required</c>.
    /// </summary>
    public bool? Renew { get; init; }
}

/// <summary> <c>POST /auth/token</c> response. </summary>
public sealed class PlayerTokenResponse
{
    /// <summary> The access token (<c>snpa_…</c>). </summary>
    public required string AccessToken { get; init; }

    /// <summary> Expiry (UTC). </summary>
    public required DateTime ExpiresAt { get; init; }

    /// <summary> The active profile. </summary>
    public required PlayerUserView User { get; init; }
}

/// <summary> A signed-in device as listed in a <c>device_limit</c> error and to administrators. </summary>
public sealed class PlayerDeviceSummary
{
    /// <summary> Device id. </summary>
    public required int Id { get; init; }

    /// <summary> Device name. </summary>
    public required string Name { get; init; }

    /// <summary> Platform. </summary>
    public required string Platform { get; init; }

    /// <summary> Sign-in time (UTC). </summary>
    public required DateTime CreatedAt { get; init; }

    /// <summary> Last activity (UTC; updated at most hourly). </summary>
    public required DateTime LastSeenAt { get; init; }
}

/// <summary> Server-side playback preferences (<c>GET/PUT /me/preferences</c>). </summary>
public sealed partial class PlayerPreferences
{
    /// <summary> Accepted <c>subtitleMode</c> values. </summary>
    public static IReadOnlyList<string> SubtitleModes { get; } = ["foreign", "always", "forced", "never"];

    /// <summary> Preferred audio language (ISO 639 code, e.g. <c>eng</c>), or <see langword="null"/> = the original language. </summary>
    public string? AudioLanguage { get; init; }

    /// <summary> Preferred subtitle language, or <see langword="null"/> = same as audio. </summary>
    public string? SubtitleLanguage { get; init; }

    /// <summary> When subtitles are shown: <c>foreign</c> (default), <c>always</c>, <c>forced</c>, <c>never</c>. </summary>
    public string SubtitleMode { get; init; } = "foreign";

    /// <summary> Accepted <c>subtitleType</c> values. </summary>
    public static IReadOnlyList<string> SubtitleTypes { get; } = ["regular", "sdh", "forced"];

    /// <summary>
    ///     Which kind of track to pick when subtitles show: <c>regular</c> (default), <c>sdh</c> (for the deaf and hard of
    ///     hearing) or <c>forced</c>; the other kinds in the same language are the fallbacks (SubtitleDefaults).
    /// </summary>
    public string SubtitleType { get; init; } = "regular";

    /// <summary>
    ///     Whether a forced track (translations of foreign-language parts) may be picked on its own: in a title's default
    ///     subtitles and in the player's carry to the next title. Off: forced tracks show only when the viewer picks one, so an
    ///     image-based one is never burned in (a transcode) unasked.
    /// </summary>
    public bool AutoForcedSubtitles { get; init; } = true;

    /// <summary> Whether the next episode starts automatically. </summary>
    public bool AutoplayNext { get; init; } = true;

    /// <summary> Defaults (no stored preferences). </summary>
    public static PlayerPreferences Default { get; } = new();

    [GeneratedRegex("^[a-z]{2,3}$", RegexOptions.CultureInvariant)]
    private static partial Regex LanguageRegex();

    /// <summary> Reads the stored JSON; malformed or missing values fall back to the defaults. </summary>
    /// <param name="json"> <see cref="PlayerUser.PreferencesJson"/>. </param>
    public static PlayerPreferences Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return Default;
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return Default;
            return new PlayerPreferences
            {
                AudioLanguage    = StoredLanguage(root, "audioLanguage"),
                SubtitleLanguage = StoredLanguage(root, "subtitleLanguage"),
                SubtitleMode     = root.TryGetProperty("subtitleMode", out var mode) && mode.ValueKind == JsonValueKind.String
                                   && SubtitleModes.Contains(mode.GetString()) ? mode.GetString()! : Default.SubtitleMode,
                SubtitleType     = root.TryGetProperty("subtitleType", out var type) && type.ValueKind == JsonValueKind.String
                                   && SubtitleTypes.Contains(type.GetString()) ? type.GetString()! : Default.SubtitleType,
                AutoForcedSubtitles = root.TryGetProperty("autoForcedSubtitles", out var forced) && forced.ValueKind is JsonValueKind.True or JsonValueKind.False
                                   ? forced.GetBoolean() : Default.AutoForcedSubtitles,
                AutoplayNext     = root.TryGetProperty("autoplayNext", out var autoplay) && autoplay.ValueKind is JsonValueKind.True or JsonValueKind.False
                                   ? autoplay.GetBoolean() : Default.AutoplayNext,
            };
        }
        catch (JsonException)
        {
            return Default;
        }
    }

    /// <summary> The JSON stored in <see cref="PlayerUser.PreferencesJson"/>. </summary>
    public string Serialize() => JsonSerializer.Serialize(this, JsonOptions);

    /// <summary>
    ///     Applies a <c>PUT</c> body: members present replace the current value (<see langword="null"/> clears a language),
    ///     members absent keep it, unknown members are ignored. Languages are ISO 639 codes (2–3 letters, any case; stored
    ///     lower-case — the player sends ISO 639-2/B such as <c>fre</c>, <c>ger</c>).
    /// </summary>
    /// <param name="body"> The request body. </param>
    /// <param name="error"> What is wrong, when the result is <see langword="null"/>. </param>
    public PlayerPreferences? Apply(JsonElement body, out string? error)
    {
        error = null;
        if (body.ValueKind != JsonValueKind.Object)
        {
            error = "Send the preferences as a JSON object.";
            return null;
        }

        var problems = new List<string>();
        var audio    = ReadLanguage(body, "audioLanguage", AudioLanguage, problems);
        var subtitle = ReadLanguage(body, "subtitleLanguage", SubtitleLanguage, problems);

        var mode = SubtitleMode;
        if (body.TryGetProperty("subtitleMode", out var modeValue))
        {
            var text = modeValue.ValueKind == JsonValueKind.String ? modeValue.GetString()?.Trim().ToLowerInvariant() : null;
            if (text != null && SubtitleModes.Contains(text)) mode = text;
            else problems.Add("subtitleMode must be foreign, always, forced or never.");
        }

        var type = SubtitleType;
        if (body.TryGetProperty("subtitleType", out var typeValue))
        {
            var text = typeValue.ValueKind == JsonValueKind.String ? typeValue.GetString()?.Trim().ToLowerInvariant() : null;
            if (text != null && SubtitleTypes.Contains(text)) type = text;
            else problems.Add("subtitleType must be regular, sdh or forced.");
        }
        var autoForced = AutoForcedSubtitles;
        if (body.TryGetProperty("autoForcedSubtitles", out var forcedValue))
        {
            if (forcedValue.ValueKind is JsonValueKind.True or JsonValueKind.False) autoForced = forcedValue.GetBoolean();
            else problems.Add("autoForcedSubtitles must be true or false.");
        }
        var autoplay = AutoplayNext;
        if (body.TryGetProperty("autoplayNext", out var autoplayValue))
        {
            if (autoplayValue.ValueKind is JsonValueKind.True or JsonValueKind.False) autoplay = autoplayValue.GetBoolean();
            else problems.Add("autoplayNext must be true or false.");
        }

        if (problems.Count > 0)
        {
            error = string.Join(" ", problems);
            return null;
        }
        return new PlayerPreferences
        {
            AudioLanguage = audio, SubtitleLanguage = subtitle, SubtitleMode = mode, SubtitleType = type, AutoForcedSubtitles = autoForced, AutoplayNext = autoplay,
        };
    }

    private static string? ReadLanguage(JsonElement body, string name, string? current, List<string> problems)
    {
        if (!body.TryGetProperty(name, out var value)) return current;
        if (value.ValueKind == JsonValueKind.Null) return null;
        var text = value.ValueKind == JsonValueKind.String ? value.GetString()?.Trim().ToLowerInvariant() : null;
        if (text == "") return null;
        if (text != null && LanguageRegex().IsMatch(text)) return text;
        problems.Add($"{name} must be an ISO 639 language code (2–3 letters) or null.");
        return current;
    }

    private static string? StoredLanguage(JsonElement root, string name)
        => root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String && LanguageRegex().IsMatch(value.GetString() ?? "")
            ? value.GetString() : null;

    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
}

/******************************************************************
 *  Outcomes
 ******************************************************************/

/// <summary> A contract error a service returns instead of throwing (rendered with <see cref="MediaApiError"/>). </summary>
/// <param name="Status"> HTTP status. </param>
/// <param name="Code"> One of <see cref="MediaApiErrorCodes"/>. </param>
/// <param name="Message"> A human-readable sentence (never a credential). </param>
/// <param name="RetryAfterSeconds"> Optional retry hint. </param>
/// <param name="Extra"> Optional extra members (e.g. <c>devices</c>). </param>
public sealed record PlayerFailure(int Status, string Code, string Message, int? RetryAfterSeconds = null,
                                   IReadOnlyDictionary<string, object?>? Extra = null)
{
    /// <summary> The MVC result carrying the envelope. </summary>
    public IActionResult ToResult() => MediaApiError.Result(Status, Code, Message, RetryAfterSeconds, Extra);

    /// <summary> <c>400 bad_request</c>. </summary>
    /// <param name="message"> What is wrong. </param>
    public static PlayerFailure BadRequest(string message) => new(StatusCodes.Status400BadRequest, MediaApiErrorCodes.BadRequest, message);

    /// <summary> <c>401 unauthorized</c>. </summary>
    /// <param name="message"> What to do. </param>
    public static PlayerFailure Unauthorized(string message) => new(StatusCodes.Status401Unauthorized, MediaApiErrorCodes.Unauthorized, message);

    /// <summary> <c>403 forbidden</c>. </summary>
    /// <param name="message"> Why. </param>
    public static PlayerFailure Forbidden(string message) => new(StatusCodes.Status403Forbidden, MediaApiErrorCodes.Forbidden, message);

    /// <summary> <c>404 not_found</c>. </summary>
    /// <param name="message"> What was not found. </param>
    public static PlayerFailure NotFound(string message) => new(StatusCodes.Status404NotFound, MediaApiErrorCodes.NotFound, message);

    /// <summary> <c>503 capacity</c> + <c>retryAfterSeconds</c>. </summary>
    /// <param name="message"> Why. </param>
    /// <param name="retryAfterSeconds"> When to retry. </param>
    public static PlayerFailure Capacity(string message, int retryAfterSeconds)
        => new(StatusCodes.Status503ServiceUnavailable, MediaApiErrorCodes.Capacity, message, retryAfterSeconds);
}

/// <summary> A service result: a value or a <see cref="PlayerFailure"/>. </summary>
/// <typeparam name="T"> The value type. </typeparam>
/// <param name="Value"> The value on success. </param>
/// <param name="Failure"> The error otherwise. </param>
public readonly record struct PlayerOutcome<T>(T? Value, PlayerFailure? Failure)
{
    /// <summary> Whether the call succeeded. </summary>
    public bool Succeeded => Failure == null;

    /// <summary> Success. </summary>
    /// <param name="value"> The value. </param>
    public static implicit operator PlayerOutcome<T>(T value) => new(value, null);

    /// <summary> Failure. </summary>
    /// <param name="failure"> The error. </param>
    public static implicit operator PlayerOutcome<T>(PlayerFailure failure) => new(default, failure);
}

/// <summary> Small conversions shared by the account services. </summary>
internal static class PlayerTime
{
    /// <summary> Marks a database time as UTC (SQLite returns <see cref="DateTimeKind.Unspecified"/>). </summary>
    public static DateTime Utc(DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Utc);

    /// <summary> Marks a nullable database time as UTC. </summary>
    public static DateTime? Utc(DateTime? value) => value is { } time ? Utc(time) : null;
}
