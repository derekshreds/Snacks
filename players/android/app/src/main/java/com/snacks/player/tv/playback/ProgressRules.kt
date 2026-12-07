package com.snacks.player.tv.playback

import java.util.Locale
import kotlin.math.abs
import kotlin.math.max

/**
 * Resume and progress rules of a playback session, ported from the desktop player (renderer/js/player/session.js) and the
 * server's save rules (PlaybackSession.cs). Pure: unit-tested.
 */
object ProgressRules {

    /** A resume backs up this far so the viewer gets a little context (session.js RESUME_PREROLL_SECONDS). */
    const val RESUME_PREROLL_SECONDS = 5.0

    /** The server's unchanged rule: a position this close to its last mark writes nothing (session.js MOVED_SECONDS). */
    const val MOVED_SECONDS = 1.0

    /** Positions under this are not stored unless they complete the title (PlaybackSessionOptions.MinimumResumeSeconds). */
    const val MIN_RESUME_SECONDS = 10.0

    /** Ends at or past 90 % count as watched (PlaybackRules.CompletionFraction). */
    const val COMPLETION_FRACTION = 0.9

    /**
     * Where playback starts once the session is created: an explicit start (`requested`: 0 for "from the beginning") is
     * honoured as the server echoed it; a resume (`requested` null) starts [RESUME_PREROLL_SECONDS] early.
     */
    fun startPositionFor(sessionStart: Double, requested: Double?): Double {
        val start = max(0.0, if (sessionStart.isFinite()) sessionStart else 0.0)
        if (requested != null) return start
        return max(0.0, start - RESUME_PREROLL_SECONDS)
    }

    /** Seconds between heartbeats: the session's `heartbeatSeconds`, at least 2 (default 10). */
    fun heartbeatSeconds(fromSession: Int?): Int = max(2, fromSession?.takeIf { it > 0 } ?: 10)

    /** `playing`, `paused` or `buffering`, the contract's report states. */
    fun stateOf(playWhenReady: Boolean, buffering: Boolean): String = when {
        buffering && playWhenReady -> "buffering"
        playWhenReady -> "playing"
        else -> "paused"
    }

    /**
     * The position a report carries. Until the player has its first frame it reports the intended start (never 0: a report
     * moves the server's encode window, and 0 would start encoding at the beginning of a resumed film).
     */
    fun reportedPosition(ready: Boolean, playerSeconds: Double, intendedStart: Double): Double =
        if (!ready || !playerSeconds.isFinite() || playerSeconds < 0) max(0.0, intendedStart) else playerSeconds

    /** Whether ending at [position] completes the title (≥ 90 % or at / past the credits marker). */
    fun completes(position: Double, durationSeconds: Double, creditsStartSeconds: Double?): Boolean =
        (durationSeconds > 0 && position >= COMPLETION_FRACTION * durationSeconds) ||
            (creditsStartSeconds != null && creditsStartSeconds > 0 && position >= creditsStartSeconds)

    /**
     * Whether the DELETE that ends a session carries the final position: only once playback really started, and only when
     * the playhead moved at least [MOVED_SECONDS] from the last position the server stored ([lastMark]: the last stored
     * report, else the session's start). A stale playhead never overwrites a newer resume point from another device.
     */
    fun releaseWrites(started: Boolean, lastMark: Double?, position: Double?): Boolean {
        if (!started || position == null || !position.isFinite() || position < 0) return false
        if (lastMark == null) return true
        return abs(position - lastMark) >= MOVED_SECONDS
    }

    /** A query/body number the server parses with the invariant culture: `1234.5`, never `1234,5`. */
    fun formatSeconds(seconds: Double): String {
        val clean = if (seconds.isFinite()) max(0.0, seconds) else 0.0
        val text = String.format(Locale.US, "%.3f", clean)
        return text.trimEnd('0').trimEnd('.').ifEmpty { "0" }
    }

    /** Rounds to milliseconds for the JSON body. */
    fun round(seconds: Double): Double = if (seconds.isFinite()) max(0.0, Math.round(seconds * 1000.0) / 1000.0) else 0.0
}
