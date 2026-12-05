package com.snacks.player.tv.playback

import kotlin.math.pow
import kotlin.math.roundToLong

/**
 * Accelerating remote scrubbing: the desktop player's rules (renderer/js/player/scrub.js), the same steps and speeds. Pure:
 * unit-tested.
 *
 * Presses move a preview position (the timeline and its thumbnail follow it); the player seeks once, when the gesture is
 * committed: a held key on its release, taps once the remote rests.
 *
 * Speed:
 *  - each press of a run steps by the ladder ([step]: 10 s, then 20, 30, 60, 120; at most ~1/25 of the title);
 *  - a run goes on through a held key's repeats, and through a tap the same way within [STREAK_MS] of the previous press; a
 *    slower tap, or a reversal, starts again at the first step (so taps at an easy pace are 10 s each, as before);
 *  - a held key's repeats move by the ladder step or by the hold speed for the time since the previous repeat, whichever is
 *    more ([holdSpeed]: 120 s a second, rising after half a second to a quarter of the title a second, at most 30 minutes a
 *    second), and never less than the key's own [press] `leastMs` (Fast-forward's 30 s).
 */
class Scrub {
    /** Whether a gesture is on (its preview shows). */
    var active = false
        private set

    /** The preview position (ms). */
    var previewMs = 0L
        private set

    /** Whether the gesture's key has been held (it commits on its release). */
    var held = false
        private set

    private var durationMs = 0L
    private var count = 0
    private var direction = 0
    private var lastAt = -1L
    private var downAt = -1L

    /**
     * One press, [dir] −1 or +1, at [atMs] (the key's event time; [downMs], its key-down's, times a hold). [positionMs] starts
     * a gesture's preview; a gesture already on goes on from its own. Returns the new preview position.
     */
    fun press(dir: Int, positionMs: Long, durationMs: Long, repeat: Boolean, atMs: Long, leastMs: Long = 0L, downMs: Long = -1L): Long {
        // A repeat carries on the gesture it belongs to (a hold whose key-down jumped at once starts one here); a tap, a run
        // within STREAK_MS of the previous press, even one already committed.
        val carries = dir == direction && (if (repeat) active else lastAt >= 0 && atMs - lastAt <= STREAK_MS)
        if (!active) {
            active = true
            previewMs = positionMs.coerceAtLeast(0)
            held = false
        }
        if (durationMs > 0) this.durationMs = durationMs
        if (!carries) {
            // A new run: nothing of an earlier one times it.
            count = 0
            lastAt = -1
            downAt = -1
        }
        if (downMs >= 0) downAt = downMs
        direction = dir
        count += 1
        var stepMs = maxOf(step(count, this.durationMs), leastMs)
        if (repeat) {
            held = true
            if (lastAt >= 0) {
                val since = (atMs - lastAt).coerceIn(0, HOLD_STEP_MAX_MS)
                val from = if (downAt >= 0) downAt else lastAt
                stepMs = maxOf(stepMs, (holdSpeed(atMs - from, this.durationMs) * since).roundToLong())
            }
        } else if (downMs < 0) {
            downAt = atMs
        }
        lastAt = atMs
        val max = if (this.durationMs > 0) maxOf(0, this.durationMs - 1000) else Long.MAX_VALUE
        previewMs = (previewMs + dir * stepMs).coerceIn(0, max)
        return previewMs
    }

    /** Ends the gesture and returns the position to seek to (null when none is on). A quick next tap still carries on its run. */
    fun commit(): Long? {
        if (!active) return null
        active = false
        held = false
        return previewMs
    }

    /** Ends the gesture with no seek (Back), and its run. */
    fun cancel() {
        active = false
        held = false
        count = 0
        direction = 0
        lastAt = -1
        downAt = -1
    }

    companion object {
        /** A press this soon after the previous one (ms), the same way, carries on that run's acceleration. */
        const val STREAK_MS = 450L

        /** A held key's speed (film seconds per second) for its first [HOLD_RAMP_AFTER_MS]. */
        const val HOLD_START_SPEED = 120.0
        const val HOLD_RAMP_AFTER_MS = 500L

        /** From there the speed rises to [holdTopSpeed] over this long. */
        const val HOLD_RAMP_MS = 1500L

        /** One repeat moves at most this long's travel (a late or bunched key never leaps). */
        const val HOLD_STEP_MAX_MS = 150L

        /** Step (ms) for the n-th move (1-based) of a run, scaled for long titles. */
        fun step(count: Int, durationMs: Long = 0L): Long {
            val step = when {
                count <= 3 -> 10_000L
                count <= 8 -> 20_000L
                count <= 15 -> 30_000L
                count <= 25 -> 60_000L
                else -> 120_000L
            }
            // Never more than ~1/25 of the title per move (short episodes stay controllable).
            if (durationMs <= 0) return step
            val cap = maxOf(10L, Math.round(durationMs / 25_000.0)) * 1000
            return minOf(step, cap)
        }

        /** A held key's top speed (film seconds per second): a quarter of the title, 5–30 minutes a second. */
        fun holdTopSpeed(durationMs: Long): Double = (durationMs / 4000.0).coerceIn(300.0, 1800.0)

        /** A held key's speed (film seconds per second) after it has been held [heldMs]. */
        fun holdSpeed(heldMs: Long, durationMs: Long): Double {
            if (heldMs <= HOLD_RAMP_AFTER_MS) return HOLD_START_SPEED
            val ramp = ((heldMs - HOLD_RAMP_AFTER_MS).toDouble() / HOLD_RAMP_MS).coerceAtMost(1.0)
            return HOLD_START_SPEED * (holdTopSpeed(durationMs) / HOLD_START_SPEED).pow(ramp)
        }
    }
}
