package com.snacks.player.tv

import com.snacks.player.tv.playback.PlaybackFlags
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

class DebugMuteTest {

    @Test
    fun aDebugBuildMutesWhenAsked() {
        assertTrue(PlaybackFlags.muteFor(testBuild = true, extraPresent = true, extraValue = true, current = false))
    }

    @Test
    fun aBenchBuildMutesWhenAskedAsADebugBuildDoes() {
        // A bench build (PERF, not debuggable) is a test build: the TV runs it with `--ez mute true`.
        val bench = TestBuild.of(debug = false, perf = true)
        assertTrue(bench)
        assertTrue(PlaybackFlags.muteFor(testBuild = bench, extraPresent = true, extraValue = true, current = false))
        assertTrue(PlaybackFlags.muteFor(testBuild = bench, extraPresent = false, extraValue = false, current = true))
        assertFalse(PlaybackFlags.muteFor(testBuild = bench, extraPresent = true, extraValue = false, current = true))
    }

    @Test
    fun aReleaseBuildIsNoTestBuildAndIgnoresTheExtra() {
        val release = TestBuild.of(debug = false, perf = false)
        assertFalse(release)
        assertFalse(PlaybackFlags.muteFor(testBuild = release, extraPresent = true, extraValue = true, current = false))
        assertTrue(TestBuild.of(debug = true, perf = false))
    }

    @Test
    fun aReleaseBuildIgnoresTheExtra() {
        assertFalse(PlaybackFlags.muteFor(testBuild = false, extraPresent = true, extraValue = true, current = true))
    }

    @Test
    fun theMuteStaysUntilALaunchClearsIt() {
        assertTrue(PlaybackFlags.muteFor(testBuild = true, extraPresent = false, extraValue = false, current = true))
        assertFalse(PlaybackFlags.muteFor(testBuild = true, extraPresent = true, extraValue = false, current = true))
    }
}
