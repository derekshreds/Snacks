package com.snacks.player.tv

import android.content.ActivityNotFoundException
import android.content.Context
import android.content.Intent
import android.widget.Toast

/**
 * The ONE way this app starts anything outside itself (today: the Trailer deep link into the YouTube app). Every
 * `startActivity` for another package goes through [start]; a source scan in the tests fails the build if one bypasses it.
 *
 * In any test run it refuses: once a test build ([TestBuild]: debug or bench) has seen the `mute` launch extra (true or
 * false) or a debug launch extra in this process,
 * nothing may leave the app, so an automated check on a TV someone is watching can never open another app or play its
 * sound. A refusal shows a toast and nothing else.
 */
/**
 * Builds that take the test extras (`mute`, the leave-app guard, keep-awake and the debug launch extras): debug builds and
 * the bench builds timed on the TV (BuildConfig.PERF). A release build is neither, and ignores them all (R8 folds it away).
 */
object TestBuild {
    fun of(debug: Boolean, perf: Boolean): Boolean = debug || perf

    val current: Boolean get() = of(BuildConfig.DEBUG, BuildConfig.PERF)
}

/**
 * A held Select: the remote repeats its key-down (repeat 1, 2, 3 ...) until it is let go. Only the first repeat goes on
 * to the screen (it is a card's long press, where the card has one: tv-material acts on repeat 1 only); the rest stop at
 * the activity, so a held Select acts once (a click as it is let go, or that long press).
 */
object SelectRepeats {
    /** A repeating key has focus (a keypad's Delete): a held Select's repeats go on to it, each one acting. */
    @Volatile var through = false

    fun passes(down: Boolean, repeatCount: Int): Boolean = !down || repeatCount <= 1 || through
}

/**
 * The times the app has gone away (paused, or its window lost focus: Home, the screensaver, standby, a system overlay),
 * counted. A Select's release acts only on the count its press began at, so a press the app went away in the middle of
 * does nothing when its release comes, cancelled or delivered once the app is back.
 */
object PressEpoch {
    @Volatile var value = 0
        private set

    fun away() {
        value++
    }
}

/**
 * A key that went down before the screen changed (a Right held as the player closed by itself) goes no further: its
 * repeats and its release are swallowed, so the screen that came never sees it. [screen] counts the screen changes
 * (ScreenChanges.count); the screen of a key's press is the one it began on. Pure: unit-tested.
 */
class KeysAcrossScreens {
    private val began = HashMap<Int, Int>()

    /** Whether this key event goes on to the screen. */
    fun passes(down: Boolean, keyCode: Int, repeatCount: Int, screen: Int): Boolean {
        if (down) {
            if (repeatCount == 0) {
                began[keyCode] = screen
                return true
            }
            val at = began[keyCode] ?: return true
            return at == screen
        }
        val at = began.remove(keyCode) ?: return true
        return at == screen
    }
}

object LeaveApp {

    /**
     * Leaving needs a genuine Select: a key-down that started after the activity last resumed, then its key-up, within
     * [WINDOW_MS]; it is consumed (one-shot) before anything starts. tv-material's Surface calls onClick on ANY Select
     * key-up, even one whose key-down it never saw (a stray key-up after the TV comes back to the app relaunched the
     * trailer); with this gate a resume, a recomposition, a configuration change or a stray key-up can never launch.
     * Pure (time and keys come in): unit-tested.
     */
    class SelectGate {
        private var resumedAt = Long.MIN_VALUE
        private var downAt: Long? = null
        private var completedAt: Long? = null

        fun onResume(nowMs: Long) {
            resumedAt = nowMs
            downAt = null
            completedAt = null
        }

        /** Select / Enter key events as the activity receives them ([downTimeMs] is the event's own down time). */
        fun onSelectKey(down: Boolean, repeatCount: Int, downTimeMs: Long, eventTimeMs: Long) {
            if (down) {
                if (repeatCount == 0 && downTimeMs > resumedAt) downAt = downTimeMs
                return
            }
            val start = downAt
            downAt = null
            completedAt = if (start != null && start == downTimeMs) eventTimeMs else null
        }

        /** True once for a Select completed in the last [WINDOW_MS]; consumed. */
        fun consume(nowMs: Long): Boolean {
            val done = completedAt ?: return false
            completedAt = null
            return nowMs - done in 0..WINDOW_MS
        }

        companion object {
            const val WINDOW_MS = 1_500L
        }
    }

    val gate = SelectGate()

    /** Set (for the life of the process) when a test build sees a test extra; never cleared. */
    @Volatile var testRunSeen: Boolean = false
        private set

    /** The decision (pure): a test build that sees a test extra makes the process a test run, for good; release never. */
    fun testRunFor(testBuild: Boolean, testExtraPresent: Boolean, current: Boolean): Boolean = current || (testBuild && testExtraPresent)

    /** Called from the launch intent: a test build that sees a test extra marks the process as a test run. */
    fun noteLaunch(testBuild: Boolean, testExtraPresent: Boolean) {
        testRunSeen = testRunFor(testBuild, testExtraPresent, testRunSeen)
    }

    /** The decision (pure): leaving is allowed only outside a test run and only to a named other package. */
    fun allowed(testRun: Boolean, targetPackage: String?, ownPackage: String): Boolean =
        !testRun && !targetPackage.isNullOrBlank() && targetPackage != ownPackage

    /** Starts [intent] in another app, or refuses with a toast in a test run (or without an explicit target package). */
    /** How many times something asked to leave the app ([start] called), for the tests. */
    @Volatile var asked = 0
        private set

    fun start(context: Context, intent: Intent, refusal: String = "Not opened: this is a test run"): Boolean {
        asked++
        // The Select that asked for this is consumed first: whatever happens next, it cannot open anything again.
        val fresh = gate.consume(android.os.SystemClock.uptimeMillis())
        if (!fresh) return false
        if (!allowed(testRunSeen, intent.`package`, context.packageName)) {
            Toast.makeText(context, refusal, Toast.LENGTH_SHORT).show()
            return false
        }
        return try {
            context.startActivity(intent)
            true
        } catch (error: ActivityNotFoundException) {
            false
        }
    }
}
