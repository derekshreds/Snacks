package com.snacks.player.tv

import com.snacks.player.tv.auth.AccessRules
import com.snacks.player.tv.playback.PlayerFactory
import com.snacks.player.tv.playback.ProgressRules
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test
import java.util.Locale

class ProgressRulesTest {

    @Test
    fun aResumeBacksUpFiveSeconds() {
        assertEquals(1269.0, ProgressRules.startPositionFor(1274.0, requested = null), 0.0)
    }

    @Test
    fun aResumeNearTheStartNeverGoesNegative() {
        assertEquals(0.0, ProgressRules.startPositionFor(3.0, requested = null), 0.0)
        assertEquals(0.0, ProgressRules.startPositionFor(Double.NaN, requested = null), 0.0)
    }

    @Test
    fun anExplicitStartIsHonouredAsTheServerEchoedIt() {
        assertEquals(0.0, ProgressRules.startPositionFor(0.0, requested = 0.0), 0.0)
        assertEquals(600.0, ProgressRules.startPositionFor(600.0, requested = 600.0), 0.0)
    }

    @Test
    fun theHeartbeatFollowsTheSessionWithAFloor() {
        assertEquals(10, ProgressRules.heartbeatSeconds(10))
        assertEquals(10, ProgressRules.heartbeatSeconds(null))
        assertEquals(2, ProgressRules.heartbeatSeconds(1))
        assertEquals(15, ProgressRules.heartbeatSeconds(15))
    }

    @Test
    fun reportStatesFollowThePlayer() {
        assertEquals("playing", ProgressRules.stateOf(playWhenReady = true, buffering = false))
        assertEquals("buffering", ProgressRules.stateOf(playWhenReady = true, buffering = true))
        assertEquals("paused", ProgressRules.stateOf(playWhenReady = false, buffering = true))
    }

    @Test
    fun beforeTheFirstFrameReportsCarryTheIntendedStart() {
        assertEquals(1269.0, ProgressRules.reportedPosition(ready = false, playerSeconds = 0.0, intendedStart = 1269.0), 0.0)
        assertEquals(1301.5, ProgressRules.reportedPosition(ready = true, playerSeconds = 1301.5, intendedStart = 1269.0), 0.0)
    }

    @Test
    fun theEndCarriesAPositionOnlyWhenItMoved() {
        assertTrue(ProgressRules.releaseWrites(started = true, lastMark = 71.0, position = 300.0))
        assertFalse(ProgressRules.releaseWrites(started = true, lastMark = 300.0, position = 300.4))
        assertTrue(ProgressRules.releaseWrites(started = true, lastMark = null, position = 12.0))
    }

    @Test
    fun theEndNeverWritesWhenNothingPlayed() {
        assertFalse(ProgressRules.releaseWrites(started = false, lastMark = 71.0, position = 66.0))
        assertFalse(ProgressRules.releaseWrites(started = true, lastMark = 71.0, position = null))
        assertFalse(ProgressRules.releaseWrites(started = true, lastMark = 71.0, position = Double.NaN))
    }

    @Test
    fun completionIsNinetyPercentOrTheCredits() {
        assertTrue(ProgressRules.completes(9000.0, durationSeconds = 9960.0, creditsStartSeconds = null))
        assertFalse(ProgressRules.completes(8000.0, durationSeconds = 9960.0, creditsStartSeconds = null))
        assertTrue(ProgressRules.completes(8800.0, durationSeconds = 9960.0, creditsStartSeconds = 8700.0))
    }

    @Test
    fun secondsAreWrittenWithTheInvariantDecimalPoint() {
        val previous = Locale.getDefault()
        try {
            Locale.setDefault(Locale.GERMANY)
            assertEquals("1234.5", ProgressRules.formatSeconds(1234.5))
            assertEquals("120", ProgressRules.formatSeconds(120.0))
            assertEquals("0", ProgressRules.formatSeconds(-3.0))
            assertEquals("0.125", ProgressRules.formatSeconds(0.125))
        } finally {
            Locale.setDefault(previous)
        }
    }

    @Test
    fun anAccessTokenRenewsAMinuteBeforeItEnds() {
        val now = 1_000_000L
        assertFalse(AccessRules.needsRefresh(now + 120_000, now))
        assertTrue(AccessRules.needsRefresh(now + 60_000, now))
        assertTrue(AccessRules.needsRefresh(now - 1, now))
        assertFalse(AccessRules.needsRefresh(null, now))
    }

    @Test
    fun pinsAreFourToEightDigits() {
        assertTrue(AccessRules.isValidPin("1234"))
        assertTrue(AccessRules.isValidPin("12345678"))
        assertFalse(AccessRules.isValidPin("123"))
        assertFalse(AccessRules.isValidPin("123456789"))
        assertFalse(AccessRules.isValidPin("12a4"))
    }

    @Test
    fun theMediaBufferStaysWithinTheHeap() {
        assertEquals(16 * 1024 * 1024, PlayerFactory.targetBufferBytes(48L * 1024 * 1024))
        assertEquals(48 * 1024 * 1024, PlayerFactory.targetBufferBytes(192L * 1024 * 1024))
        assertEquals(64 * 1024 * 1024, PlayerFactory.targetBufferBytes(512L * 1024 * 1024))
    }

    @Test
    fun aFullByteTargetNeverStarvesTheLeastBufferedTrack() {
        // An audio switch on a 4K stream: the video fills the byte target, the new audio track has nothing yet.
        assertTrue(PlayerFactory.keepsLoading(targetSays = false, bufferedDurationUs = 0))
        assertTrue(PlayerFactory.keepsLoading(targetSays = false, bufferedDurationUs = 2_999_999))
        assertFalse("past a playback start, the byte target holds", PlayerFactory.keepsLoading(targetSays = false, bufferedDurationUs = 3_000_000))
        assertTrue(PlayerFactory.keepsLoading(targetSays = true, bufferedDurationUs = 30_000_000))
    }
}
