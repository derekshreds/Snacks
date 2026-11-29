package com.snacks.player.tv

import com.snacks.player.tv.ui.start.PinPadModel
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

class PinPadModelTest {

    private fun typed(text: String, now: Long = 0L) = text.fold(PinPadModel()) { pad, c -> pad.press(c, now) }

    @Test
    fun submitWaitsForFourDigits() {
        assertFalse(typed("123").canSubmit(0))
        assertTrue(typed("1234").canSubmit(0))
    }

    @Test
    fun thePadHoldsAtMostEightDigits() {
        assertEquals("12345678", typed("123456789").digits)
    }

    @Test
    fun aWrongPinClearsAndSaysSo() {
        val pad = typed("1234").submitted().failed("pin_invalid", "x", null, 0)
        assertEquals("", pad.digits)
        assertEquals(PinPadModel.WRONG, pad.message)
        assertFalse(pad.busy)
    }

    @Test
    fun aLockoutCountsDownAndIgnoresDigits() {
        val pad = typed("1234").submitted().failed("pin_invalid", "x", 30, nowMs = 1_000)
        assertEquals(30, pad.lockSeconds(1_000))
        assertEquals(1, pad.lockSeconds(30_500))
        assertEquals("", pad.press('1', 5_000).digits)
        assertFalse(pad.canSubmit(5_000))
        val after = pad.tick(31_001)
        assertEquals("", after.message)
        assertEquals("1", after.press('1', 31_001).digits)
    }

    @Test
    fun otherFailuresShowTheServersSentence() {
        assertEquals("The server is busy.", typed("1234").failed("capacity", "The server is busy.", null, 0).message)
    }
}
