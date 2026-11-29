package com.snacks.player.tv

import android.view.KeyEvent
import com.snacks.player.tv.ui.HeldKeys
import com.snacks.player.tv.ui.Transits
import org.junit.After
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Before
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.RobolectricTestRunner

/**
 * Keys held back for a moment (HeldKeys, as Home holds them while focus follows a card a reload moved): kept in order,
 * never dropped, let through a press at a time once the hold ends, each a couple of frames after the one before and once
 * the screen is at rest. Back is held only while a menu closes (each press once, once the close is over, its release
 * come or not); the media keys never.
 */
@RunWith(RobolectricTestRunner::class)
class HeldKeysTest {
    private val sent = ArrayList<String>()
    private val frames = ArrayDeque<Runnable>()
    private val go: (KeyEvent) -> Unit = { event -> sent += name(event) }

    @Before
    fun attach() = HeldKeys.attach(go) { step -> frames.addLast(step) }

    @After
    fun detach() = HeldKeys.detach(go)

    private fun name(event: KeyEvent) = NAMES.getValue(event.keyCode) + if (event.action == KeyEvent.ACTION_DOWN) " down" else " up"

    private companion object {
        val NAMES = mapOf(
            KeyEvent.KEYCODE_DPAD_UP to "DPAD_UP", KeyEvent.KEYCODE_DPAD_DOWN to "DPAD_DOWN", KeyEvent.KEYCODE_DPAD_LEFT to "DPAD_LEFT",
            KeyEvent.KEYCODE_DPAD_RIGHT to "DPAD_RIGHT", KeyEvent.KEYCODE_DPAD_CENTER to "DPAD_CENTER", KeyEvent.KEYCODE_BACK to "BACK",
            KeyEvent.KEYCODE_MEDIA_PLAY_PAUSE to "MEDIA_PLAY_PAUSE",
        )
    }

    /** Each press's own key-down time, as a remote sends them. */
    private var lastDown = 0L

    /** A press as the remote sends it, offered to HeldKeys; what was not kept goes on at once. */
    private fun press(code: Int) {
        val down = ++lastDown
        for (action in listOf(KeyEvent.ACTION_DOWN, KeyEvent.ACTION_UP)) {
            val key = KeyEvent(down, down, action, code, 0)
            if (!HeldKeys.take(key)) sent += "${name(key)} at once"
        }
    }

    /** The next frame: what HeldKeys asked to be run then. */
    private fun frame() {
        frames.removeFirstOrNull()?.run()
    }

    @Test
    fun keysPressedWhileHeldGoOutInOrderAPressAtATimeOnceLetThrough() {
        press(KeyEvent.KEYCODE_DPAD_DOWN)
        assertEquals("not held: at once", listOf("DPAD_DOWN down at once", "DPAD_DOWN up at once"), sent)
        sent.clear()
        HeldKeys.hold()
        press(KeyEvent.KEYCODE_DPAD_DOWN)
        press(KeyEvent.KEYCODE_BACK)
        press(KeyEvent.KEYCODE_DPAD_UP)
        press(KeyEvent.KEYCODE_MEDIA_PLAY_PAUSE)
        press(KeyEvent.KEYCODE_DPAD_CENTER)
        assertEquals("held: only Back and the media key went", listOf("BACK down at once", "BACK up at once", "MEDIA_PLAY_PAUSE down at once", "MEDIA_PLAY_PAUSE up at once"), sent)
        sent.clear()
        repeat(5) { frame() }
        assertTrue("nothing goes while held", sent.isEmpty())
        HeldKeys.release()
        assertTrue("let through from the next frame on, not at once", sent.isEmpty())
        frame()
        assertEquals("the first press, down and up", listOf("DPAD_DOWN down", "DPAD_DOWN up"), sent)
        frame()
        frame()
        assertEquals("a couple of frames between presses", 2, sent.size)
        frame()
        assertEquals("then the next", listOf("DPAD_DOWN down", "DPAD_DOWN up", "DPAD_UP down", "DPAD_UP up"), sent)
        // A key pressed while kept ones still go out waits its turn behind them.
        press(KeyEvent.KEYCODE_DPAD_LEFT)
        repeat(10) { frame() }
        assertEquals(
            "in the order pressed, none dropped",
            listOf("DPAD_DOWN down", "DPAD_DOWN up", "DPAD_UP down", "DPAD_UP up", "DPAD_CENTER down", "DPAD_CENTER up", "DPAD_LEFT down", "DPAD_LEFT up"),
            sent,
        )
        assertFalse("all out", HeldKeys.busy)
        press(KeyEvent.KEYCODE_DPAD_RIGHT)
        assertEquals("then at once again", "DPAD_RIGHT down at once", sent[sent.size - 2])
    }

    @Test
    fun aBackWhileAMenuClosesIsKeptAsOnePressAndGoesOnceTheCloseIsOver() {
        // Another moment (a grid asked again): Back goes at once, as ever.
        var loaded = false
        Transits.begin(800) { loaded }
        press(KeyEvent.KEYCODE_BACK)
        assertEquals("another moment: at once", listOf("BACK down at once", "BACK up at once"), sent)
        sent.clear()
        loaded = true
        repeat(4) { frame() }
        assertFalse("that moment over", Transits.busy)
        // A menu closing: a whole press, a release whose key-down went to the menu's window, a held one's repeat.
        var closed = false
        Transits.begin(800, keepsBack = true) { closed }
        press(KeyEvent.KEYCODE_BACK)
        assertTrue("a whole press: kept", sent.isEmpty())
        assertTrue("a release alone: kept", HeldKeys.take(KeyEvent(++lastDown, lastDown, KeyEvent.ACTION_UP, KeyEvent.KEYCODE_BACK, 0)))
        assertFalse("a held Back's repeat: as ever", HeldKeys.take(KeyEvent(0L, 0L, KeyEvent.ACTION_DOWN, KeyEvent.KEYCODE_BACK, 1)))
        repeat(6) { frame() }
        assertTrue("nothing goes while it closes", sent.isEmpty())
        closed = true
        repeat(12) { frame() }
        assertEquals("once it is over: a press for each, in turn", listOf("BACK down", "BACK up", "BACK down", "BACK up"), sent)
        assertFalse("all out", HeldKeys.busy)
        sent.clear()
        press(KeyEvent.KEYCODE_BACK)
        assertEquals("then at once again", listOf("BACK down at once", "BACK up at once"), sent)
    }

    @Test
    fun aBackKeyDownAtAClosingMenuIsOnePressItsReleaseComeOrNot() {
        fun back(downTime: Long, action: Int, repeat: Int = 0) = KeyEvent(downTime, downTime + repeat * 50L, action, KeyEvent.KEYCODE_BACK, repeat)
        var closed = false
        Transits.begin(800, keepsBack = true) { closed }
        val down = android.os.SystemClock.uptimeMillis()
        assertTrue("its key-down at the closing menu: taken", HeldKeys.closingBack(back(down, KeyEvent.ACTION_DOWN)))
        assertTrue("a held one's repeat there: taken, nothing more", HeldKeys.closingBack(back(down, KeyEvent.ACTION_DOWN, repeat = 1)))
        repeat(6) { frame() }
        assertTrue("nothing goes while it closes", sent.isEmpty())
        closed = true
        repeat(12) { frame() }
        assertEquals("once the close is over: one press, its release never come", listOf("BACK down", "BACK up"), sent)
        sent.clear()
        assertTrue("its release at the page after the close: taken, nothing", HeldKeys.take(back(down, KeyEvent.ACTION_UP)))
        repeat(6) { frame() }
        assertTrue("nothing more", sent.isEmpty())
        assertFalse("all out", HeldKeys.busy)
        // Its key-down at the menu, its release at the page as the menu closes: one press too.
        var closedAgain = false
        Transits.begin(800, keepsBack = true) { closedAgain }
        val next = android.os.SystemClock.uptimeMillis() + 1
        HeldKeys.closingBack(back(next, KeyEvent.ACTION_DOWN))
        assertTrue("its release at the page: taken", HeldKeys.take(back(next, KeyEvent.ACTION_UP)))
        closedAgain = true
        repeat(12) { frame() }
        assertEquals("one press", listOf("BACK down", "BACK up"), sent)
    }

    @Test
    fun aCanceledReleaseWhileAMenuClosesIsThePressOnlyWhenItBeganAsTheMenuClosed() {
        fun canceledUp(downTime: Long) = KeyEvent(downTime, downTime + 80, KeyEvent.ACTION_UP, KeyEvent.KEYCODE_BACK, 0, 0, -1, 0, KeyEvent.FLAG_CANCELED)
        val before = android.os.SystemClock.uptimeMillis()
        org.robolectric.Shadows.shadowOf(android.os.Looper.getMainLooper()).idleFor(java.time.Duration.ofMillis(20))
        // Not while a menu closes: a canceled release is nothing, as ever.
        assertFalse("no menu closing: nothing", HeldKeys.take(canceledUp(android.os.SystemClock.uptimeMillis())))
        var closed = false
        Transits.begin(800, keepsBack = true) { closed }
        val began = android.os.SystemClock.uptimeMillis()
        assertFalse("a press begun before the close (the Back that began it): nothing", HeldKeys.take(canceledUp(before)))
        assertTrue("a press begun as the menu closed: kept", HeldKeys.take(canceledUp(began)))
        assertTrue("the same release again: taken, not kept again", HeldKeys.take(canceledUp(began)))
        closed = true
        repeat(12) { frame() }
        assertEquals("once it is over: one press", listOf("BACK down", "BACK up"), sent)
        assertFalse("all out", HeldKeys.busy)
    }

    @Test
    fun aHoldAgainWhileKeptKeysGoOutWaitsAndAScreenNotAtRestIsWaitedForAWhile() {
        HeldKeys.hold()
        press(KeyEvent.KEYCODE_DPAD_DOWN)
        press(KeyEvent.KEYCODE_DPAD_UP)
        HeldKeys.release()
        frame()
        assertEquals(listOf("DPAD_DOWN down", "DPAD_DOWN up"), sent)
        // Held again before the next press's turn: it waits for that hold's end.
        HeldKeys.hold()
        repeat(6) { frame() }
        assertEquals("nothing more while held again", 2, sent.size)
        // The screen not at rest: the press waits for it, a while at most.
        var still = false
        HeldKeys.ready = { still }
        HeldKeys.release()
        repeat(10) { frame() }
        assertEquals("waits while the screen moves", 2, sent.size)
        still = true
        repeat(3) { frame() }
        assertEquals("goes once it is at rest", listOf("DPAD_DOWN down", "DPAD_DOWN up", "DPAD_UP down", "DPAD_UP up"), sent)
        // Never at rest: it goes all the same, a few dozen frames on.
        HeldKeys.hold()
        press(KeyEvent.KEYCODE_DPAD_LEFT)
        HeldKeys.ready = { false }
        HeldKeys.release()
        repeat(40) { frame() }
        assertEquals("not lost to a screen that never rests", "DPAD_LEFT up", sent.last())
    }
}
