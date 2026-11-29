using Microsoft.AspNetCore.Http.Features;
using Snacks.MediaServer.Accounts;
using Snacks.Services;

namespace Snacks.MediaServer.Api;

/// <summary>
///     The media server's <see cref="IPlayerRequestGate"/>: authenticates every request to a
///     <see cref="PlayerEndpointAttribute"/> endpoint, in this order —
///     <list type="number">
///         <item>media server off (or worker node) → <c>404 server_disabled</c>, before any auth;</item>
///         <item>remote gate: players must be on the local network (<c>ClientNetwork.IsLocalClient</c>) unless
///               control-panel sign-in is on <b>and</b> <see cref="MediaServerSettings.AllowRemotePlayers"/> is set
///               (<c>SNACKS_ALLOW_REMOTE_WITHOUT_AUTH</c> deliberately does not apply here) → <c>403 forbidden</c>;</item>
///         <item>request body size: player bodies are a few hundred bytes, so anonymous routes (sign-in, tokens) accept at
///               most <see cref="MaxAnonymousBodyBytes"/> and the others <see cref="MaxBodyBytes"/> instead of the app-wide
///               100 MB — a declared larger body answers <c>413</c> at once, a chunked one stops being read at the
///               limit;</item>
///         <item>the endpoint's <see cref="PlayerAuthClass"/>: anonymous passes with no principal; device requires a
///               refresh token, access requires an access token (shapes checked here, so a refresh token can
///               never validate as an access token), validated by <see cref="IPlayerAuthenticator"/> → <c>401 unauthorized</c>.</item>
///     </list>
///     Cookies, <c>X-Api-Key</c> and admin bearer keys are ignored; nothing falls through to the
///     control-panel branches of <see cref="AuthMiddleware"/>.
/// </summary>
public sealed class PlayerRequestGate : IPlayerRequestGate
{
    private const string RemoteNotAllowedMessage =
        "Players can only connect from the local network. To allow remote players, turn on control-panel " +
        "sign-in (Settings > System > Security) and \"Allow players outside my local network\" (Settings > Media Server).";

    private const string PlayerCredentialOnAdminMessage =
        "Player credentials cannot be used to manage this Snacks server.";

    /// <summary> Largest request body of an anonymous player route (<c>POST /auth/login</c>, <c>POST /auth/token</c>). </summary>
    public const int MaxAnonymousBodyBytes = 16 * 1024;

    /// <summary> Largest request body of any other player route. </summary>
    public const int MaxBodyBytes = 64 * 1024;

    private readonly MediaServerFeature       _feature;
    private readonly MediaServerSettingsStore _settings;
    private readonly AuthService              _adminAuth;
    private readonly IPlayerAuthenticator     _authenticator;

    /// <summary> Creates the gate. </summary>
    /// <param name="feature"> The media server switch. </param>
    /// <param name="settings"> Media server settings (remote players). </param>
    /// <param name="adminAuth"> Control-panel auth (remote players require it to be on). </param>
    /// <param name="authenticator"> Validates player tokens. </param>
    public PlayerRequestGate(
        MediaServerFeature       feature,
        MediaServerSettingsStore settings,
        AuthService              adminAuth,
        IPlayerAuthenticator     authenticator)
    {
        ArgumentNullException.ThrowIfNull(feature);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(adminAuth);
        ArgumentNullException.ThrowIfNull(authenticator);
        _feature       = feature;
        _settings      = settings;
        _adminAuth     = adminAuth;
        _authenticator = authenticator;
    }

    /// <summary>
    ///     Whether players outside the local network may connect right now: control-panel sign-in is on <b>and</b>
    ///     <see cref="MediaServerSettings.AllowRemotePlayers"/> is set. Open event streams of remote clients re-check it.
    /// </summary>
    public bool AllowsRemotePlayers => _adminAuth.IsAuthRequired() && _settings.Current.AllowRemotePlayers;

    /// <summary> Whether a player request from this client may proceed past the remote gate. </summary>
    /// <param name="context"> The request. </param>
    public bool IsClientAllowed(HttpContext context) => ClientNetwork.IsLocalClient(context) || AllowsRemotePlayers;

    /// <inheritdoc/>
    public async Task HandleAsync(HttpContext context, RequestDelegate next)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(next);

        // An endpoint naming a Server-Timing metric (the session create) carries it on every answer, this
        // gate's own included — timed from here to the answer's start.
        if (context.GetEndpoint()?.Metadata.GetMetadata<ServerTimingAttribute>() is { } timing) ServerTimingAttribute.Begin(context, timing.Metric);

        // Whatever an earlier component may have set, this request starts unauthenticated.
        context.SetPlayerPrincipal(null);

        if (!_feature.IsEnabled)
        {
            await MediaApiError.WriteAsync(context, StatusCodes.Status404NotFound,
                MediaApiErrorCodes.ServerDisabled, MediaApiError.ServerDisabledMessage);
            return;
        }

        if (!IsClientAllowed(context))
        {
            await MediaApiError.WriteAsync(context, StatusCodes.Status403Forbidden,
                MediaApiErrorCodes.Forbidden, RemoteNotAllowedMessage);
            return;
        }

        var authClass = context.GetEndpoint()?.Metadata.GetMetadata<PlayerAuthAttribute>()?.AuthClass
                        ?? PlayerAuthClass.Access;

        // Before anything reads the body (model binding runs after every filter that could check it).
        var maxBody = authClass == PlayerAuthClass.Anonymous ? MaxAnonymousBodyBytes : MaxBodyBytes;
        if (context.Request.ContentLength > maxBody)
        {
            await MediaApiError.WriteAsync(context, StatusCodes.Status413PayloadTooLarge,
                MediaApiErrorCodes.BadRequest, "The request body is too large.");
            return;
        }
        if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } bodySize) bodySize.MaxRequestBodySize = maxBody;

        if (authClass == PlayerAuthClass.Anonymous)
        {
            await next(context);
            return;
        }

        var bearer = PlayerTokenFormat.ReadBearer(context);
        PlayerPrincipal? principal;
        try
        {
            principal = authClass switch
            {
                PlayerAuthClass.Device when PlayerTokenFormat.IsRefreshToken(bearer)
                    => await _authenticator.AuthenticateDeviceAsync(bearer!, context, context.RequestAborted),
                PlayerAuthClass.Access when PlayerTokenFormat.IsAccessToken(bearer)
                    => await _authenticator.AuthenticateAccessAsync(bearer!, context, context.RequestAborted),
                _ => null,
            };
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            // Keep the contract envelope: an escaping exception would reach the app's HTML error page.
            Log.Error(ex, "Media server: player authentication failed for {Path}", context.Request.Path.Value);
            await MediaApiError.WriteAsync(context, StatusCodes.Status500InternalServerError,
                MediaApiErrorCodes.ServerError, "The server could not complete the request.");
            return;
        }

        if (principal == null || principal.AuthClass != authClass)
        {
            await MediaApiError.WriteAsync(context, StatusCodes.Status401Unauthorized,
                MediaApiErrorCodes.Unauthorized,
                bearer == null ? "Sign in to continue." : "Your sign-in has expired or was revoked. Sign in again.");
            return;
        }

        context.SetPlayerPrincipal(principal);
        await next(context);
    }

    /// <inheritdoc/>
    public async Task<bool> RejectPlayerCredentialAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (!PlayerTokenFormat.IsPlayerToken(PlayerTokenFormat.ReadBearer(context))) return false;

        await MediaApiError.WriteAsync(context, StatusCodes.Status403Forbidden,
            MediaApiErrorCodes.Forbidden, PlayerCredentialOnAdminMessage);
        return true;
    }
}
