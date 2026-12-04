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
    fun aPinOfKnownLengthIsCompleteAtItsLastDigit() {
        val six = "123456".fold(PinPadModel(length = 6)) { pad, c -> pad.press(c, 0) }
        assertTrue(six.complete)
        assertTrue(six.canSubmit(0))
        assertEquals("no digit past its length", "123456", six.press('7', 0).digits)
        val five = "12345".fold(PinPadModel(length = 6)) { pad, c -> pad.press(c, 0) }
        assertFalse(five.complete)
        assertFalse("never submitted short of its length", five.canSubmit(0))
        assertEquals("a miss keeps the length", 6, six.submitted().failed("pin_invalid", "x", null, 0).length)
    }

    @Test
    fun anUnknownOrUntrustedLengthKeepsTheExplicitSubmit() {
        for (length in listOf(null, 3, 9)) {
            val pad = "1234".fold(PinPadModel(length = length)) { p, c -> p.press(c, 0) }
            assertFalse("length $length", pad.complete)
            assertTrue("length $length", pad.canSubmit(0))
        }
    }

    @Test
    fun twoMissesInARowAtAKnownLengthGiveTheArrowBack() {
        val once = "1234".fold(PinPadModel(length = 4)) { p, c -> p.press(c, 0) }.submitted().failed("pin_invalid", "x", null, 0)
        assertEquals("one typo: still unlocks at the last digit", 4, once.knownLength)
        val twice = "1234".fold(once) { p, c -> p.press(c, 0) }.submitted().failed("pin_invalid", "x", null, 0)
        assertEquals(null, twice.knownLength)
        val six = "123456".fold(twice) { p, c -> p.press(c, 0) }
        assertEquals("any 4–8 digits again", "123456", six.digits)
        assertFalse(six.complete)
        assertTrue("→ sends them", six.canSubmit(0))
    }

    @Test
    fun otherFailuresShowTheServersSentence() {
        assertEquals("The server is busy.", typed("1234").failed("capacity", "The server is busy.", null, 0).message)
    }
}
