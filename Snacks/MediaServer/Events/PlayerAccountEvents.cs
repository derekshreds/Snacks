namespace Snacks.MediaServer.Events;

/******************************************************************
 *  Credential Changes (auth.revoked)
 ******************************************************************/

/// <summary> What a <see cref="PlayerCredentialChange"/> invalidated. </summary>
public enum PlayerCredentialChangeKind
{
    /// <summary> Every access token of <see cref="PlayerCredentialChange.UserId"/> (a security change to the profile: password, PIN, policy, household flag, enable/disable, sign out everywhere). </summary>
    UserChanged,

    /// <summary> The profile was deleted: its tokens and devices are gone. </summary>
    UserDeleted,

    /// <summary> Device <see cref="PlayerCredentialChange.DeviceId"/> was revoked (logout, admin revoke): its refresh token and every access token minted on it. </summary>
    DeviceRevoked,

    /// <summary> Device <see cref="PlayerCredentialChange.DeviceId"/> switched to profile <see cref="PlayerCredentialChange.UserId"/>: its access tokens for every <em>other</em> profile. </summary>
    DeviceProfileSwitched,
}

/// <summary> Why credentials were invalidated — it names how the playback sessions it ends end. </summary>
public enum PlayerCredentialCause
{
    /// <summary> A sign-out: a device's own or an administrator's, a password change, "sign out everywhere", a deleted profile → <c>revoked</c>. </summary>
    Revocation,

    /// <summary>
    ///     An access change: the profile's PIN set, changed or removed, its rating or library limits or household flag changed, it was
    ///     disabled, or a device's tokens were minted for another profile → <c>access</c>.
    /// </summary>
    Access,
}

/// <summary> One committed credential invalidation. </summary>
/// <param name="Kind"> What was invalidated. </param>
/// <param name="UserId"> The profile concerned (for <see cref="PlayerCredentialChangeKind.DeviceProfileSwitched"/>: the profile kept). </param>
/// <param name="DeviceId"> The device concerned, if any. </param>
/// <param name="DeviceIds"> For <see cref="PlayerCredentialChangeKind.UserDeleted"/> and user-wide revocations: devices revoked with it. </param>
public sealed record PlayerCredentialChange(PlayerCredentialChangeKind Kind, int? UserId, int? DeviceId, IReadOnlyList<int> DeviceIds)
{
    /// <summary> Why (default: a revocation). </summary>
    public PlayerCredentialCause Cause { get; init; } = PlayerCredentialCause.Revocation;

    /// <summary>
    ///     For <see cref="PlayerCredentialChangeKind.UserChanged"/>, whether <see cref="UserId"/> has a PIN after
    ///     the change (so a session of it the change ends says whether signing back in needs the PIN: <c>pinRequired</c>); null when not known
    ///     or not this kind.
    /// </summary>
    public bool? HasPin { get; init; }

    /// <summary>
    ///     Whether the devices of <see cref="DeviceIds"/> were signed out (their refresh tokens revoked: a disabled profile, a
    ///     password change) rather than only their access tokens reset (a household flag change): another profile's session on a signed-out
    ///     device ends <c>revoked</c> whatever <see cref="Cause"/>.
    /// </summary>
    public bool DevicesSignedOut { get; init; } = true;

    /// <summary>
    ///     For <see cref="PlayerCredentialChangeKind.UserChanged"/>, whether the change ended
    ///     <see cref="UserId"/>'s use on devices it did not sign in on itself (another account's household devices): it was disabled, or its
    ///     household flag was removed. Then <see cref="DeviceIds"/> lists every live device it signed in on (signed out when disabled; reset,
    ///     and no longer household devices, when its flag was removed), so its session on a device outside that list is on a borrowed
    ///     household device — where no token for it can be minted any more (<c>signedOut: "profile"</c>), and so is another profile's session
    ///     on one of its reset devices.
    /// </summary>
    public bool HouseholdUseEnded { get; init; }
}

/// <summary>
///     In-process publisher of committed credential invalidations, raised by the accounts layer <b>after</b> the database
///     commit and the validation-cache eviction, in two phases:
///     <list type="number">
///         <item><see cref="Revoking"/>: subscribers end what the change revokes (playback sessions) and post their last frames
///               (<c>session.ended</c>, which survives the revocation) to the profile's event streams;</item>
///         <item><see cref="Changed"/>: the SSE hub re-checks the affected connections, which write those frames, then
///               <c>auth.revoked</c>, and close (re-validating a connection's token with
///               <see cref="Accounts.PlayerAuthenticator.ValidateAccessTokenAsync"/> — it misses the cache after a change and reads
///               the database).</item>
///     </list>
///     With one event, the hub's re-check (on its writer's thread) could close a stream before the session layer —
///     subscribed later, with cold code on the first revocation after a start — had posted <c>session.ended</c>, which was then
///     lost. The phases make the order part of the publish. Subscribers run synchronously on the publishing thread and must not
///     block; exceptions are logged.
/// </summary>
public sealed class PlayerCredentialNotifier
{
    /// <summary> Raised first, once per committed invalidation: end what it revokes and post the frames that must reach the client. </summary>
    public event Action<PlayerCredentialChange>? Revoking;

    /// <summary> Raised once per committed invalidation, after every <see cref="Revoking"/> handler returned. </summary>
    public event Action<PlayerCredentialChange>? Changed;

    /// <summary> Publishes a change: <see cref="Revoking"/>, then <see cref="Changed"/>. </summary>
    /// <param name="change"> The change. </param>
    public void Publish(PlayerCredentialChange change)
    {
        ArgumentNullException.ThrowIfNull(change);
        Raise(Revoking, change);
        Raise(Changed, change);
    }

    private static void Raise(Action<PlayerCredentialChange>? handlers, PlayerCredentialChange change)
    {
        if (handlers == null) return;
        foreach (var handler in handlers.GetInvocationList().Cast<Action<PlayerCredentialChange>>())
        {
            try { handler(change); }
            catch (Exception ex) { Log.Warning(ex, "Media server: a credential-change subscriber threw"); }
        }
    }
}

/******************************************************************
 *  User State Changes (userState.changed)
 ******************************************************************/

/// <summary> One committed change to a user's item state (progress, watched, My List, Continue watching). </summary>
/// <param name="UserId"> The profile whose state changed. </param>
/// <param name="Revision"> The profile's new state revision (<see cref="UserStateNotifier.RevisionOf"/>). </param>
/// <param name="Payload"> The contract <c>StateChange</c> body to send as <c>userState.changed</c> (serialized as-is). </param>
public sealed record UserStateChange(int UserId, long Revision, object Payload);

/// <summary>
///     Per-user state revisions and the <c>userState.changed</c> publisher. Every user-state mutation calls
///     <see cref="Publish"/> after its commit: that bumps the user's revision (part of the weak ETags of <c>/home</c> and
///     <c>/items</c>, so cached views revalidate) and notifies the SSE hub, which forwards the payload to that user's
///     connections only. Revisions are in-memory and monotonic within a process; combine them with <see cref="Epoch"/> in
///     an ETag so a restart can never reproduce an earlier tag.
/// </summary>
public sealed class UserStateNotifier
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<int, long> _revisions = new();
    private long _sequence;

    /// <summary> Identifies this process's revision sequence (UTC ticks at construction). </summary>
    public long Epoch { get; } = DateTime.UtcNow.Ticks;

    /// <summary> Raised once per published change. </summary>
    public event Action<UserStateChange>? Changed;

    /// <summary> The user's current state revision (0 until the first change in this process). </summary>
    /// <param name="userId"> The profile. </param>
    public long RevisionOf(int userId) => _revisions.TryGetValue(userId, out var revision) ? revision : 0;

    /// <summary> Bumps the user's revision without an event (e.g. a background write the client need not hear about). </summary>
    /// <param name="userId"> The profile. </param>
    public long Bump(int userId)
    {
        var revision = Interlocked.Increment(ref _sequence);
        _revisions.AddOrUpdate(userId, revision, (_, current) => Math.Max(current, revision));
        return revision;
    }

    /// <summary> Bumps the user's revision and raises <see cref="Changed"/> with <paramref name="payload"/>. </summary>
    /// <param name="userId"> The profile. </param>
    /// <param name="payload"> The contract <c>StateChange</c>. </param>
    public long Publish(int userId, object payload)
    {
        ArgumentNullException.ThrowIfNull(payload);
        var revision = Bump(userId);
        var handlers = Changed;
        if (handlers == null) return revision;
        var change = new UserStateChange(userId, revision, payload);
        foreach (var handler in handlers.GetInvocationList().Cast<Action<UserStateChange>>())
        {
            try { handler(change); }
            catch (Exception ex) { Log.Warning(ex, "Media server: a user-state subscriber threw"); }
        }
        return revision;
    }
}
