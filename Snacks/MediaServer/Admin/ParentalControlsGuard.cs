using Microsoft.AspNetCore.Mvc;
using Snacks.MediaServer.Data;
using Snacks.Services;

namespace Snacks.MediaServer.Admin;

/// <summary>
///     Parental controls require control-panel authentication. Without a login, anyone on the local
///     network can open the admin pages and undo a restriction, so the server refuses to <b>add or
///     change</b> a rating limit, <c>AllowUnrated=false</c>, a library restriction or a PIN while
///     <see cref="AuthService.IsAuthRequired"/> is false (<c>400 admin_auth_required</c>). Removing a
///     restriction and saving a user whose existing restrictions are unchanged stay allowed.
///     Restrictions created while sign-in was on keep being enforced if it is later turned off;
///     <see cref="IsNotTamperProof"/> drives the admin warning banner for that case.
/// </summary>
/// <remarks> Used by the Players &amp; households admin API. </remarks>
public sealed class ParentalControlsGuard
{
    /// <summary> Message of the <c>admin_auth_required</c> error. </summary>
    public const string Message =
        "Parental controls need control-panel sign-in. Turn on authentication under Settings > System > " +
        "Security first; otherwise anyone on your network could change or remove them.";

    private readonly AuthService _adminAuth;

    /// <summary> Creates the guard. </summary>
    /// <param name="adminAuth"> Control-panel authentication. </param>
    public ParentalControlsGuard(AuthService adminAuth)
    {
        ArgumentNullException.ThrowIfNull(adminAuth);
        _adminAuth = adminAuth;
    }

    /// <summary> Whether control-panel sign-in is enabled (restriction controls are usable). </summary>
    public bool AdminAuthEnabled => _adminAuth.IsAuthRequired();

    /// <summary>
    ///     Whether saving <paramref name="after"/> over <paramref name="before"/> (null = new user)
    ///     adds or changes a restriction.
    /// </summary>
    /// <param name="before"> The stored user, or <see langword="null"/> when creating one. </param>
    /// <param name="after"> The user as it would be saved. </param>
    /// <param name="pinSetOrChanged"> Whether the request sets a new PIN. </param>
    /// <param name="libraryAllowListChanged"> Whether the request changes the library allow-list rows. </param>
    public static bool IntroducesRestriction(PlayerUser? before, PlayerUser after, bool pinSetOrChanged, bool libraryAllowListChanged)
    {
        ArgumentNullException.ThrowIfNull(after);

        if (pinSetOrChanged) return true;
        if (after.MaxMovieRank != null && after.MaxMovieRank != before?.MaxMovieRank) return true;
        if (after.MaxTvRank    != null && after.MaxTvRank    != before?.MaxTvRank)    return true;
        if (!after.AllowUnrated && (before == null || before.AllowUnrated))            return true;
        if (!after.AllLibraries && (before == null || before.AllLibraries || libraryAllowListChanged)) return true;
        return false;
    }

    /// <summary>
    ///     Returns <see langword="null"/> when the change may be saved, otherwise the
    ///     <c>400 admin_auth_required</c> result to return.
    /// </summary>
    /// <param name="introducesRestriction"> Result of <see cref="IntroducesRestriction"/>. </param>
    public IActionResult? EnsureAllowed(bool introducesRestriction)
        => introducesRestriction && !AdminAuthEnabled
            ? MediaApiError.Result(StatusCodes.Status400BadRequest, MediaApiErrorCodes.AdminAuthRequired, Message)
            : null;

    /// <summary> Whether to show the "not tamper-proof while control-panel login is off" banner. </summary>
    /// <param name="anyRestrictionExists"> Whether any player currently has a restriction or PIN. </param>
    public bool IsNotTamperProof(bool anyRestrictionExists) => anyRestrictionExists && !AdminAuthEnabled;
}
