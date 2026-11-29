using System.Security.Cryptography;
using System.Text;

namespace Snacks.MediaServer.Accounts;

/// <summary>
///     The three authentication classes of player endpoints. Every action under
///     <c>/api/media/v1</c> declares exactly one with <see cref="Api.PlayerAuthAttribute"/>.
/// </summary>
public enum PlayerAuthClass
{
    /// <summary> No credential (<c>GET /server</c>, <c>POST /auth/login</c>, <c>POST /auth/token</c>). </summary>
    Anonymous,

    /// <summary> A device refresh token (<c>GET /profiles</c>, <c>POST /auth/logout</c>) — the only place refresh tokens are accepted. </summary>
    Device,

    /// <summary> A player access token (everything else). </summary>
    Access,
}

/// <summary>
///     The authenticated player behind a request to a device- or access-class endpoint. Set by the
///     player gate; read with <see cref="PlayerHttpContextExtensions.GetPlayerPrincipal"/>.
///     Never present on admin endpoints, and its absence never means "administrator".
/// </summary>
public sealed class PlayerPrincipal
{
    /// <summary> Which credential authenticated the request. </summary>
    public required PlayerAuthClass AuthClass { get; init; }

    /// <summary> The active profile (access tokens) or the signed-in user (device tokens). </summary>
    public required int UserId { get; init; }

    /// <summary> The device the credential belongs to. </summary>
    public required int DeviceId { get; init; }

    /// <summary> The access token row, for access-class requests. </summary>
    public int? AccessTokenId { get; init; }

    /// <summary> Whether the profile's PIN was verified when the access token was minted. </summary>
    public bool PinVerified { get; init; }

    /// <summary> Whether the device may switch between household profiles. </summary>
    public bool HouseholdScoped { get; init; }

    /// <summary>
    ///     The active profile's <c>PlayerUser.Version</c> when the access token was validated (access-class requests; 0
    ///     otherwise). Part of the player API's weak ETags; any bump also invalidates the token itself.
    /// </summary>
    public int UserVersion { get; init; }

    /// <summary>
    ///     The device's <c>PlayerDevice.Version</c> when the access token was validated (access-class requests; 0
    ///     otherwise). An event stream compares it to tell a revoked device from a token that was merely replaced.
    /// </summary>
    public int DeviceVersion { get; init; }

    /// <summary>
    ///     When the access token expires (UTC; access-class requests, else <see langword="null"/>). An event stream that
    ///     outlives it closes itself silently just before, so the client reconnects with the token its shell refreshed.
    /// </summary>
    public DateTime? ExpiresAt { get; init; }

    /// <summary>
    ///     What the active profile may see (access-class requests), captured when the token was validated.
    ///     Every change to it bumps the profile's <c>Version</c>, which invalidates the token, so it is never
    ///     stale. <see langword="null"/> on device-class requests; <see cref="PlayerPolicy"/> then shows
    ///     nothing (fail closed).
    /// </summary>
    public PlayerViewerPolicy? Policy { get; init; }
}

/// <summary>
///     Validates player credentials for the gate. The module registers <see cref="PlayerAuthenticator"/>
///     (database lookup by token hash + an in-memory validation cache keyed by user/device <c>Version</c>);
///     <see cref="RejectingPlayerAuthenticator"/> remains for hosts that compose the gate without accounts.
/// </summary>
public interface IPlayerAuthenticator
{
    /// <summary> Validates a device refresh token (device-class endpoints only). </summary>
    /// <param name="refreshToken"> The bearer value; already checked to have the refresh-token shape. </param>
    /// <param name="context"> The request (peer address for throttling, etc.). </param>
    /// <param name="cancellationToken"> Request-aborted token. </param>
    /// <returns> The principal, or <see langword="null"/> for an unknown/expired/revoked token (→ 401). </returns>
    ValueTask<PlayerPrincipal?> AuthenticateDeviceAsync(string refreshToken, HttpContext context, CancellationToken cancellationToken);

    /// <summary> Validates a player access token (access-class endpoints). </summary>
    /// <param name="accessToken"> The bearer value; already checked to have the access-token shape. </param>
    /// <param name="context"> The request. </param>
    /// <param name="cancellationToken"> Request-aborted token. </param>
    /// <returns> The principal, or <see langword="null"/> for an unknown/expired/revoked token (→ 401). </returns>
    ValueTask<PlayerPrincipal?> AuthenticateAccessAsync(string accessToken, HttpContext context, CancellationToken cancellationToken);
}

/// <summary> Fail-closed <see cref="IPlayerAuthenticator"/>: every credential is rejected (401). </summary>
public sealed class RejectingPlayerAuthenticator : IPlayerAuthenticator
{
    /// <inheritdoc/>
    public ValueTask<PlayerPrincipal?> AuthenticateDeviceAsync(string refreshToken, HttpContext context, CancellationToken cancellationToken)
        => ValueTask.FromResult<PlayerPrincipal?>(null);

    /// <inheritdoc/>
    public ValueTask<PlayerPrincipal?> AuthenticateAccessAsync(string accessToken, HttpContext context, CancellationToken cancellationToken)
        => ValueTask.FromResult<PlayerPrincipal?>(null);
}

/// <summary>
///     Shape of player credentials. The prefixes make a player token recognisable without a
///     database lookup — the transcoder's auth middleware refuses them (403) on every non-player
///     endpoint — and keep refresh and access tokens from ever being confused. Tokens are the
///     prefix plus 32 random bytes in base64url; only their SHA-256 (<see cref="Hash"/>) is stored.
/// </summary>
public static class PlayerTokenFormat
{
    /// <summary> Prefix of access tokens. </summary>
    public const string AccessTokenPrefix = "snpa_";

    /// <summary> Prefix of device refresh tokens. </summary>
    public const string RefreshTokenPrefix = "snpr_";

    /// <summary> Longest bearer value considered at all (longer values are rejected unhashed). </summary>
    public const int MaxLength = 128;

    /// <summary> Mints a new access token. </summary>
    public static string NewAccessToken() => AccessTokenPrefix + RandomPart();

    /// <summary> Mints a new device refresh token. </summary>
    public static string NewRefreshToken() => RefreshTokenPrefix + RandomPart();

    /// <summary> Whether <paramref name="token"/> has the access-token shape. </summary>
    /// <param name="token"> The bearer value. </param>
    public static bool IsAccessToken(string? token) => HasShape(token, AccessTokenPrefix);

    /// <summary> Whether <paramref name="token"/> has the refresh-token shape. </summary>
    /// <param name="token"> The bearer value. </param>
    public static bool IsRefreshToken(string? token) => HasShape(token, RefreshTokenPrefix);

    /// <summary> Whether <paramref name="token"/> is any kind of player credential. </summary>
    /// <param name="token"> The bearer value. </param>
    public static bool IsPlayerToken(string? token) => IsAccessToken(token) || IsRefreshToken(token);

    /// <summary> Lower-case SHA-256 hex of a token, as stored in <c>TokenHash</c>/<c>RefreshTokenHash</c>. </summary>
    /// <param name="token"> The token. </param>
    public static string Hash(string token)
        => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    /// <summary> The <c>Authorization: Bearer</c> value of the request, or <see langword="null"/>. Never reads cookies or query strings. </summary>
    /// <param name="context"> The request. </param>
    public static string? ReadBearer(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var header = context.Request.Headers.Authorization.ToString();
        const string scheme = "Bearer ";
        if (!header.StartsWith(scheme, StringComparison.OrdinalIgnoreCase)) return null;
        var value = header[scheme.Length..].Trim();
        return value.Length == 0 ? null : value;
    }

    private static bool HasShape(string? token, string prefix)
        => token != null
           && token.Length > prefix.Length
           && token.Length <= MaxLength
           && token.StartsWith(prefix, StringComparison.Ordinal);

    private static string RandomPart()
        => Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}

/// <summary> Access to the <see cref="PlayerPrincipal"/> of the current request. </summary>
public static class PlayerHttpContextExtensions
{
    private static readonly object PrincipalKey = new();

    /// <summary> The authenticated player, or <see langword="null"/> (anonymous player endpoint or not a player endpoint). </summary>
    /// <param name="context"> The request. </param>
    public static PlayerPrincipal? GetPlayerPrincipal(this HttpContext context)
        => context.Items.TryGetValue(PrincipalKey, out var value) ? value as PlayerPrincipal : null;

    /// <summary> Sets (or clears) the authenticated player. Only the player gate calls this. </summary>
    /// <param name="context"> The request. </param>
    /// <param name="principal"> The principal, or <see langword="null"/> to clear. </param>
    public static void SetPlayerPrincipal(this HttpContext context, PlayerPrincipal? principal)
    {
        if (principal == null) context.Items.Remove(PrincipalKey);
        else                   context.Items[PrincipalKey] = principal;
    }
}
