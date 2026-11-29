using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Snacks.MediaServer.Accounts;
using Snacks.MediaServer.Data;
using Snacks.MediaServer.Playback.Sessions;
using Snacks.MediaServer.Realtime;
using Snacks.MediaServer.Realtime.Node;
using Snacks.Models;

namespace Snacks.MediaServer.Api;

/// <summary>
///     <c>GET /api/media/v1/server</c> — the public probe a player uses when connecting
///     Answers only while the media server is enabled (the gate returns
///     <c>404 server_disabled</c> otherwise).
/// </summary>
// Listed in /openapi/v1.json explicitly: without [ApiController] (see PlayerEndpointAttribute)
// ApiExplorer would skip it.
[PlayerEndpoint]
[Route("api/media/v1")]
[ApiExplorerSettings(IgnoreApi = false)]
public sealed class ServerController : ControllerBase
{
    /// <summary> Player API version served by this build. </summary>
    public const int ApiVersion = 1;

    private readonly MediaServerSettingsStore                _settings;
    private readonly IDbContextFactory<MediaServerDbContext> _contextFactory;
    private readonly PlayerAccountOptions?                   _accountOptions;
    private readonly IClusterPlaybackHost?                   _cluster;
    private readonly IClusterPlaybackNodeSource?             _playbackNodes;

    /// <summary> Creates the controller. </summary>
    /// <param name="settings"> Media server settings (server name, the PIN renewal rule). </param>
    /// <param name="contextFactory"> mediaserver.db (only used while enabled). </param>
    /// <param name="accountOptions"> The module's token lifetimes (the PIN renewal rule's numbers). </param>
    /// <param name="cluster"> The cluster this server belongs to (its role); null = standalone. </param>
    /// <param name="playbackNodes"> The nodes that advertise playback chunks; null = none. </param>
    public ServerController(MediaServerSettingsStore settings, IDbContextFactory<MediaServerDbContext> contextFactory,
                            PlayerAccountOptions? accountOptions = null, IClusterPlaybackHost? cluster = null,
                            ClusterPlaybackNodeDirectory? playbackNodes = null)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(contextFactory);
        _settings       = settings;
        _contextFactory = contextFactory;
        _accountOptions = accountOptions;
        _cluster        = cluster;
        _playbackNodes  = playbackNodes;
    }

    /// <summary>
    ///     Server identity and capabilities. <c>mediaServer.accountsConfigured</c> is true when at least
    ///     one enabled player account exists; <c>householdProfiles</c> when at least one enabled account
    ///     is a household profile. <c>features</c> report only what this build actually implements, and
    ///     <c>features.pinRenewal</c>, the PIN renewal rule as this server applies it now (read from the live settings on every answer).
    ///     <c>features.cluster</c> is read on every answer too (<see cref="PlacesOnClusterNodes"/>).
    /// </summary>
    [HttpGet("server")]
    [PlayerAuth(PlayerAuthClass.Anonymous)]
    public async Task<IActionResult> Get()
    {
        await using var db = await _contextFactory.CreateDbContextAsync(HttpContext.RequestAborted);
        var accountsConfigured = await db.PlayerUsers.AnyAsync(u => u.Enabled, HttpContext.RequestAborted);
        var householdProfiles  = accountsConfigured
            && await db.PlayerUsers.AnyAsync(u => u.Enabled && u.IsHouseholdProfile, HttpContext.RequestAborted);

        return Ok(new ServerInfo
        {
            Name        = _settings.Current.EffectiveServerName,
            Version     = AppVersion.Current,
            ApiVersion  = ApiVersion,
            MediaServer = new ServerInfo.MediaServerInfo
            {
                AccountsConfigured = accountsConfigured,
                HouseholdProfiles  = householdProfiles,
            },
            Features = ServerFeatures.Implemented.With(PinRenewalRule.Of(_settings.Current, _accountOptions ?? new PlayerAccountOptions()),
                                                       PlacesOnClusterNodes(_cluster, _playbackNodes)),
        });
    }

    /// <summary>
    ///     Whether this server can place playback transcodes on cluster nodes: it runs in cluster mode as the master, and at
    ///     least one other node advertises playback chunks it may be given — the node accepts them ("Accept playback chunks"),
    ///     speaks this master's chunk protocol and build, has finished its encoder self-tests (<c>ready</c>) and is not
    ///     unreachable or offline. A node's momentary state (a missed liveness probe, a cool-down) does not count, so the flag
    ///     does not flicker while the node is in the cluster.
    /// </summary>
    /// <param name="cluster"> The cluster (null = standalone). </param>
    /// <param name="playbackNodes"> The nodes that advertise playback chunks (null = none). </param>
    internal static bool PlacesOnClusterNodes(IClusterPlaybackHost? cluster, IClusterPlaybackNodeSource? playbackNodes)
    {
        if (cluster?.Config is not { Enabled: true, Role: "master" } config || playbackNodes == null) return false;
        foreach (var node in playbackNodes.Nodes)
        {
            if (!node.Compatible || node.NodeId == config.NodeId || node.Advertisement is not { AcceptsChunks: true, State: "ready" }) continue;
            if (node.Status is NodeStatus.Unreachable or NodeStatus.Offline) continue;
            return true;
        }
        return false;
    }

    /// <summary> Wire shape of <c>GET /server</c>. </summary>
    public sealed class ServerInfo
    {
        /// <summary> Display name of the server. </summary>
        public required string Name { get; init; }

        /// <summary> Snacks version. </summary>
        public required string Version { get; init; }

        /// <summary> Player API version. </summary>
        public required int ApiVersion { get; init; }

        /// <summary> Account setup state. </summary>
        public required MediaServerInfo MediaServer { get; init; }

        /// <summary> Implemented capabilities. </summary>
        public required ServerFeatures Features { get; init; }

        /// <summary> <c>mediaServer</c> member. </summary>
        public sealed class MediaServerInfo
        {
            /// <summary> Whether at least one enabled player account exists. </summary>
            public required bool AccountsConfigured { get; init; }

            /// <summary> Whether at least one enabled account is a household profile. </summary>
            public required bool HouseholdProfiles { get; init; }
        }
    }
}

/// <summary>
///     <c>features</c> of <c>GET /server</c>. Each flag is true only when this build implements it, so players never offer
///     something this build cannot do; <see cref="Cluster"/> also needs the cluster to allow it now.
/// </summary>
public sealed class ServerFeatures
{
    /// <summary> These flags with <paramref name="pinRenewal"/> and <paramref name="cluster"/>. </summary>
    /// <param name="pinRenewal"> The PIN renewal rule as the server applies it now. </param>
    /// <param name="cluster"> Whether this server can place playback transcodes on cluster nodes now. </param>
    public ServerFeatures With(PinRenewalRule pinRenewal, bool cluster) => new()
    {
        DirectPlay = DirectPlay, DirectStream = DirectStream, Transcode = Transcode, Abr = Abr, Hdr = Hdr, Subtitles = Subtitles,
        Trickplay = Trickplay, Music = Music, Cluster = cluster, AccessEndReason = AccessEndReason, AccessEndSignedOut = AccessEndSignedOut,
        PinRenewal = pinRenewal,
    };

    /// <summary>
    ///     The capabilities of this build: Direct Play, Direct Stream, transcoding, text subtitles and music, the
    ///     adaptive ladder (every permitted rung in the master, encode-ahead on the active one), and HDR (PQ/HLG
    ///     passthrough, Dolby Vision base layers, tone mapping to SDR with the best validated mapper; image subtitles burned
    ///     in), and trickplay (seek thumbnails made on demand — session create, detail open — and in the background).
    ///     <see cref="Cluster"/> depends on the cluster, not the build: <see cref="With"/> sets it on every answer.
    /// </summary>
    public static ServerFeatures Implemented { get; } = new()
    {
        DirectPlay   = true,
        DirectStream = true,
        Transcode    = true,
        Abr          = true,
        Hdr          = true,
        Subtitles    = true,
        Trickplay    = true,
        Music        = true,
        AccessEndReason = true,
        AccessEndSignedOut = true,
    };

    /// <summary> Direct Play of original files. </summary>
    public bool DirectPlay { get; init; }

    /// <summary> Remuxed (copy) HLS. </summary>
    public bool DirectStream { get; init; }

    /// <summary> Transcoded HLS. </summary>
    public bool Transcode { get; init; }

    /// <summary> Adaptive bitrate ladders. </summary>
    public bool Abr { get; init; }

    /// <summary> HDR passthrough / tone mapping. </summary>
    public bool Hdr { get; init; }

    /// <summary> Subtitle delivery. </summary>
    public bool Subtitles { get; init; }

    /// <summary> Trickplay thumbnails. </summary>
    public bool Trickplay { get; init; }

    /// <summary> Music libraries and playback. </summary>
    public bool Music { get; init; }

    /// <summary>
    ///     Cluster-distributed playback transcodes: this server is a cluster master with at least one ready node that accepts
    ///     its playback chunks (<see cref="ServerController.PlacesOnClusterNodes"/>), so transcodes may be encoded on nodes.
    /// </summary>
    public bool Cluster { get; init; }

    /// <summary>
    ///     Sessions ended by a change of the profile's or the device's access end with reason <c>access</c>
    ///     — a <c>revoked</c> end is a stop from another device or a sign-out, never an access change. Absent or false on
    ///     servers that ended such sessions <c>revoked</c>.
    /// </summary>
    public bool AccessEndReason { get; init; }

    /// <summary>
    ///     Every session end that left the device unable to mint a token for the session's profile says so —
    ///     <c>signedOut: "device"</c> (the device's sign-in ended: sign in again) or <c>"profile"</c> (the device may no longer use the profile:
    ///     the profile picker) on <c>session.ended</c> and the <c>410</c>, beside <c>tokenRevoked: true</c> — and never says <c>pinRequired</c>
    ///     there. So <c>pinRequired: true</c> is always a PIN that works on the device. Absent or false on a server that may
    ///     say <c>pinRequired</c> for a device it signed out.
    /// </summary>
    public bool AccessEndSignedOut { get; init; }

    /// <summary>
    ///     The PIN renewal rule as this server applies it now — everything a client needs to tell when a
    ///     renewal (<c>POST /auth/token {renew: true}</c>) will succeed, so it follows an administrator's settings instead of a built-in copy.
    ///     An object, not a flag: its presence is the feature (absent on servers before this round: the rule of their defaults).
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PinRenewalRule? PinRenewal { get; init; }
}

/// <summary>
///     <c>features.pinRenewal</c> of <c>GET /server</c> — the rule a PIN profile's token is renewed by during
///     playback. A renewal needs a live session of the profile on the device; with <see cref="RequiresPlaying"/>, also that the latest
///     progress report of the device's live sessions of the profile (by arrival) is not <c>paused</c> and that an advancing <c>playing</c>
///     report (state <c>playing</c>, more than <see cref="AdvanceSeconds"/> past the session's mark: its previous report of any state, a
///     PATCH's or DELETE's position, or its start) arrived within <see cref="PlayingWindowMinutes"/>. The renewed token expires at
///     <c>min(now + </c><see cref="RenewedLifetimeMinutes"/><c>, PIN entry + </c><see cref="HorizonHours"/><c>)</c> — with
///     <see cref="CapToRuntime"/>, also no later than the playing title's end watched straight through from its session's start plus
///     <see cref="RuntimeSlackMinutes"/> — and only when that is at least <see cref="MinimumExtensionSeconds"/> past the bearer's expiry.
/// </summary>
public sealed class PinRenewalRule
{
    /// <summary> <see cref="MediaServerSettings.PinRenewalRequiresPlaying"/>: only while playing (not paused); false: any live session renews. </summary>
    public required bool RequiresPlaying { get; init; }

    /// <summary> <see cref="MediaServerSettings.PinRenewalPlayingWindowMinutes"/> (1–120). </summary>
    public required int PlayingWindowMinutes { get; init; }

    /// <summary> How far past its mark a <c>playing</c> report must be to count as advancing (seconds). </summary>
    public required double AdvanceSeconds { get; init; }

    /// <summary> How long a renewed token lasts (minutes; <see cref="MediaServerSettings.PinRenewedTokenLifetimeMinutes"/>). </summary>
    public required double RenewedLifetimeMinutes { get; init; }

    /// <summary> No renewal lasts past this long after the PIN was entered (hours; <see cref="MediaServerSettings.PinRenewalHorizonHours"/>). </summary>
    public required double HorizonHours { get; init; }

    /// <summary> A renewal must move the bearer's expiry on by at least this much (seconds), or it is refused. </summary>
    public required double MinimumExtensionSeconds { get; init; }

    /// <summary> <see cref="MediaServerSettings.PinRenewalCapToRuntime"/>: renewals end with the playing title. </summary>
    public required bool CapToRuntime { get; init; }

    /// <summary> With <see cref="CapToRuntime"/>: how long past the title's end a renewal may last (minutes). </summary>
    public required double RuntimeSlackMinutes { get; init; }

    /// <summary> The rule of <paramref name="settings"/> and <paramref name="options"/> (the values <see cref="PlayerAccountService"/> applies). </summary>
    /// <param name="settings"> The effective settings. </param>
    /// <param name="options"> The module's account options. </param>
    public static PinRenewalRule Of(MediaServerSettings settings, PlayerAccountOptions options)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(options);
        return new PinRenewalRule
        {
            RequiresPlaying         = settings.PinRenewalRequiresPlaying,
            PlayingWindowMinutes    = settings.PinRenewalPlayingWindowMinutes,
            AdvanceSeconds          = PlaybackSession.AdvanceSeconds,
            RenewedLifetimeMinutes  = options.RenewedAccessTokenLifetime.TotalMinutes,
            HorizonHours            = options.PinRenewalHorizon.TotalHours,
            MinimumExtensionSeconds = options.MinimumRenewalExtension.TotalSeconds,
            CapToRuntime            = settings.PinRenewalCapToRuntime,
            RuntimeSlackMinutes     = options.RenewalRuntimeSlack.TotalMinutes,
        };
    }
}
