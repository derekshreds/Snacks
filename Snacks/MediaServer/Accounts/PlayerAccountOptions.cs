namespace Snacks.MediaServer.Accounts;

/// <summary>
///     Lifetimes and limits of player credentials. Tests may register different values. The module's
///     own instance follows <see cref="MediaServerSettings"/> (<see cref="MediaServerTuning"/>) for the members it names — set, not init, so a
///     saved setting applies at once.
/// </summary>
public sealed class PlayerAccountOptions
{
    /// <summary> Access token lifetime (<see cref="MediaServerSettings.AccessTokenLifetimeMinutes"/>). </summary>
    public TimeSpan AccessTokenLifetime { get; set; } = TimeSpan.FromHours(12);

    /// <summary>
    ///     The lifetime of a PIN profile's access token renewed without its PIN while a playback session of it is live on the
    ///     device (<c>POST /auth/token { renew: true }</c>): the profile locks again at most this long after its last session ended.
    /// </summary>
    public TimeSpan RenewedAccessTokenLifetime { get; set; } = TimeSpan.FromMinutes(30);

    /// <summary>
    ///     No renewal chain mints a token that expires later than this after the PIN was last entered — a film that started
    ///     before is never interrupted within this time of the unlock, and the PIN is asked again after it whatever plays.
    /// </summary>
    public TimeSpan PinRenewalHorizon { get; set; } = TimeSpan.FromHours(24);

    /// <summary>
    ///     The least a renewal must extend the token it renews; a renewal that would not (the chain is within this of
    ///     its <see cref="PinRenewalHorizon"/>) answers <c>403 pin_required</c> like any refused renewal.
    /// </summary>
    public TimeSpan MinimumRenewalExtension { get; init; } = TimeSpan.FromMinutes(1);

    /// <summary>
    ///     Off unless <c>MediaServerSettings.PinRenewalCapToRuntime</c>: what a renewal may last past the
    ///     playing title's remaining runtime.
    /// </summary>
    public TimeSpan RenewalRuntimeSlack { get; init; } = TimeSpan.FromMinutes(30);

    /// <summary> Device refresh token lifetime, sliding: extended on use. </summary>
    public TimeSpan RefreshTokenLifetime { get; init; } = TimeSpan.FromDays(90);

    /// <summary> A device's <c>LastSeenAt</c>/<c>ExpiresAt</c> are written at most this often (no write per request). </summary>
    public TimeSpan DeviceTouchInterval { get; init; } = TimeSpan.FromHours(1);

    /// <summary> Signed-in (live) devices per user; one more sign-in answers <c>409 device_limit</c>. </summary>
    public int MaxDevicesPerUser { get; init; } = 20;

    /// <summary> Revoked or expired devices are deleted this long after they stopped working. </summary>
    public TimeSpan DeviceRetention { get; init; } = TimeSpan.FromDays(30);

    /// <summary> How often expired tokens and old devices are swept. </summary>
    public TimeSpan MaintenanceInterval { get; init; } = TimeSpan.FromHours(1);

    /// <summary>
    ///     <c>POST /auth/token</c> calls one device may make in a burst (profile switches, PIN prompts, refreshes); past it,
    ///     <c>429 too_many_attempts</c> until the bucket refills (<see cref="TokenRequestRefill"/>).
    /// </summary>
    public int TokenRequestBurst { get; set; } = 10;

    /// <summary> One more <c>POST /auth/token</c> per device becomes available this often (10 a minute). </summary>
    public TimeSpan TokenRequestRefill { get; set; } = TimeSpan.FromSeconds(6);

    /// <summary>
    ///     Live access tokens kept per (device, profile); minting one more deletes the oldest. Loose on purpose: a stream
    ///     still holding a retired token closes silently and reconnects, but a client restarted a few times must not lose
    ///     the token its event stream uses.
    /// </summary>
    public int MaxAccessTokensPerProfile { get; init; } = 10;

    /// <summary>
    ///     Successful sign-ins (each creates a device) one username may make in a burst; past it, <c>429 too_many_attempts</c>
    ///     until <see cref="SignInRefill"/> gives one back — a sign-in/sign-out loop cannot pile up device rows.
    /// </summary>
    public int SignInBurst { get; init; } = 30;

    /// <summary> One more successful sign-in per username becomes available this often (30 an hour). </summary>
    public TimeSpan SignInRefill { get; init; } = TimeSpan.FromMinutes(2);
}
