namespace Snacks.MediaServer.Api.State;

/// <summary>
///     The play-accounting thresholds, in one place so the state routes and
///     playback sessions apply the same rules.
/// </summary>
public static class PlaybackRules
{
    /// <summary> A movie or episode is complete at this fraction of its duration, or at its credits marker when one is known. </summary>
    public const double CompletionFraction = 0.9;

    /// <summary> A track play counts at this fraction of its duration … </summary>
    public const double TrackPlayFraction = 0.5;

    /// <summary> … or after this many seconds, whichever comes first. </summary>
    public const double TrackPlaySeconds = 240;

    /// <summary> Continue watching shows titles played within this window. </summary>
    public static readonly TimeSpan ContinueWindow = TimeSpan.FromDays(90);

    /// <summary> <c>StateChange.changed</c> lists at most this many items (then <c>truncated</c>). </summary>
    public const int MaxChanged = 200;

    /// <summary> Whether <paramref name="positionSeconds"/> completes a leaf of <paramref name="durationSeconds"/> (or reached the credits). </summary>
    /// <param name="positionSeconds"> Position on the playback timeline. </param>
    /// <param name="durationSeconds"> The leaf's duration (unknown → never complete by position). </param>
    /// <param name="creditsStartSeconds"> Start of the end credits, when known (credits markers). </param>
    public static bool IsComplete(double positionSeconds, double? durationSeconds, double? creditsStartSeconds = null)
        => (durationSeconds is > 0 && positionSeconds >= CompletionFraction * durationSeconds.Value)
           || (creditsStartSeconds is > 0 && positionSeconds >= creditsStartSeconds.Value);

    /// <summary> Whether listening for <paramref name="secondsPlayed"/> counts as a play of a track of <paramref name="durationSeconds"/>. </summary>
    /// <param name="secondsPlayed"> Seconds actually listened to (seeks excluded by the client). </param>
    /// <param name="durationSeconds"> The track's duration, when known. </param>
    public static bool CountsAsPlay(double secondsPlayed, double? durationSeconds)
        => secondsPlayed >= TrackPlaySeconds || (durationSeconds is > 0 && secondsPlayed >= TrackPlayFraction * durationSeconds.Value);
}
