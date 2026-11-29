namespace Snacks.MediaServer.Accounts;

/// <summary>
///     What the accounts layer may ask the playback layer — whether a device plays something for a profile right now.
///     A PIN profile's access token is renewed without its PIN only while that holds (<see cref="PlayerAccountService.MintAsync"/>).
///     Implemented by <c>Playback.Sessions.PlaybackSessionManager</c>; without an implementation no renewal succeeds.
/// </summary>
public interface IPlaybackPresence
{
    /// <summary> Whether device <paramref name="deviceId"/> has a live playback session (not ended, lease not lapsed) of profile <paramref name="userId"/>. </summary>
    /// <param name="userId"> The profile. </param>
    /// <param name="deviceId"> The device. </param>
    bool HasLiveSession(int userId, int deviceId);

    /// <summary>
    ///     When a live session of profile <paramref name="userId"/> on device <paramref name="deviceId"/> last
    ///     reported a <c>playing</c> position past its previous one (the latest of them); null when none did.
    /// </summary>
    /// <param name="userId"> The profile. </param>
    /// <param name="deviceId"> The device. </param>
    DateTime? LastAdvancedPlayingAt(int userId, int deviceId) => null;

    /// <summary>
    ///     Whether the latest progress report of the live sessions of profile <paramref name="userId"/> on device
    ///     <paramref name="deviceId"/> said <c>paused</c> (false when none reported). The owner's playing rule renews nothing then: a pause goes
    ///     to the PIN pad when the token runs out ("if it is paused, it's fine to go to the pin screen"), as the player already counts.
    /// </summary>
    /// <param name="userId"> The profile. </param>
    /// <param name="deviceId"> The device. </param>
    bool LatestReportPaused(int userId, int deviceId) => false;

    /// <summary>
    ///     When what the live sessions of profile <paramref name="userId"/> on device <paramref name="deviceId"/>
    ///     play would end if each were watched straight through from where it started — its start plus the runtime that remained then (the
    ///     latest of them); null when there is none. A pause or a stall does not move it.
    /// </summary>
    /// <param name="userId"> The profile. </param>
    /// <param name="deviceId"> The device. </param>
    DateTime? PlaybackEndsAt(int userId, int deviceId) => null;
}
