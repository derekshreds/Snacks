package com.snacks.player.tv

import com.snacks.player.tv.playback.AudioTrackMatch
import com.snacks.player.tv.playback.AudioTrackMatch.Candidate
import com.snacks.player.tv.playback.AudioTrackMatch.Listed
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Test

class AudioTrackMatchTest {

    // A film: English 5.1 (stream 1), English 5.1 commentary (stream 2), Spanish 2.0 (stream 3).
    private val listed = listOf(Listed(1, "en", 6), Listed(2, "en", 6), Listed(3, "es", 2))
    private val file = listOf(Candidate("en", 6), Candidate("en", 6), Candidate("es", 2))

    @Test
    fun directPlayTakesTheFilesTrackAtTheSamePlace() {
        assertEquals("the commentary, not the first English 5.1", 1, AudioTrackMatch.pick(listed, 2, file, directPlay = true))
        assertEquals(0, AudioTrackMatch.pick(listed, 1, file, directPlay = true))
        assertEquals(2, AudioTrackMatch.pick(listed, 3, file, directPlay = true))
    }

    @Test
    fun theServersListIsReadInStreamOrder() {
        assertEquals(1, AudioTrackMatch.pick(listed.reversed(), 2, file, directPlay = true))
    }

    @Test
    fun aPlaceWhoseLanguageDisagreesFallsBackToLanguageAndChannels() {
        val other = listOf(Candidate("es", 2), Candidate("en", 6), Candidate("en", 2))
        assertEquals("not the Spanish track at its place", 1, AudioTrackMatch.pick(listed, 1, other, directPlay = true))
    }

    @Test
    fun hlsRenditionsAndUnequalCountsMatchByLanguageNearestInChannels() {
        val renditions = listOf(Candidate("es", 2), Candidate("en", 2), Candidate("en", 6))
        assertEquals(2, AudioTrackMatch.pick(listed, 1, renditions, directPlay = false))
        // Direct Play, but the player reads fewer tracks than the server lists: places cannot be trusted, languages can.
        assertEquals(0, AudioTrackMatch.pick(listed, 3, listOf(Candidate("es", 2), Candidate("en", 6)), directPlay = true))
        assertEquals(1, AudioTrackMatch.pick(listed, 1, listOf(Candidate("es", 2), Candidate("en", 6)), directPlay = true))
    }

    @Test
    fun anUnknownTrackOrLanguageMatchesNothing() {
        assertNull(AudioTrackMatch.pick(listed, 9, file, directPlay = true))
        assertNull(AudioTrackMatch.pick(listOf(Listed(1, "fr", 2)), 1, listOf(Candidate("en", 2), Candidate("de", 2)), directPlay = false))
    }

    @Test
    fun theViewersChoiceInDirectPlayIsTheServersTrackAtItsPlace() {
        // AC-3 then E-AC-3, both English 5.1: picking the second in the player's menu carries the E-AC-3 track, not the first.
        val dolby = listOf(Listed(1, "en", 6, "ac3"), Listed(2, "en", 6, "eac3"))
        val inFile = listOf(Candidate("en", 6, "ac3"), Candidate("en", 6, "eac3"))
        assertEquals(2, AudioTrackMatch.listedFor(dolby, inFile, 1, directPlay = true)?.index)
        assertEquals(1, AudioTrackMatch.listedFor(dolby, inFile, 0, directPlay = true)?.index)
        // Without places to trust (HLS renditions), the codec breaks the tie.
        assertEquals(2, AudioTrackMatch.listedFor(dolby, listOf(Candidate("en", 6, "eac3")), 0, directPlay = false)?.index)
        assertNull(AudioTrackMatch.listedFor(dolby, inFile, 5, directPlay = true))
    }

    @Test
    fun theTrackPlayingIsTheSessionsOwnWhenRenditionsLookTheSame() {
        // Two English 5.1 tracks, both sent as AAC renditions: the one playing is the one the session sends, whichever it is.
        val twins = listOf(Listed(1, "en", 6, "ac3"), Listed(2, "en", 6, "eac3"))
        val renditions = listOf(Candidate("en", 6, "aac"), Candidate("en", 6, "aac"))
        assertEquals(2, AudioTrackMatch.listedFor(twins, renditions, 0, directPlay = false, current = 2)?.index)
        assertEquals(1, AudioTrackMatch.listedFor(twins, renditions, 1, directPlay = false, current = 1)?.index)
        // A closer match still wins over the session's own (stereo playing, the session's track 5.1).
        val mixed = listOf(Listed(1, "en", 2, "aac"), Listed(2, "en", 6, "aac"))
        assertEquals(1, AudioTrackMatch.listedFor(mixed, listOf(Candidate("en", 2, "aac")), 0, directPlay = false, current = 2)?.index)
    }

    @Test
    fun theCodecBreaksATieBetweenRenditionsOfOneLanguage() {
        val dolby = listOf(Listed(1, "en", 6, "aac"), Listed(2, "en", 6, "eac3"))
        val renditions = listOf(Candidate("en", 6, "aac"), Candidate("en", 6, "eac3"))
        assertEquals(1, AudioTrackMatch.pick(dolby, 2, renditions, directPlay = false))
        assertEquals(0, AudioTrackMatch.pick(dolby, 1, renditions, directPlay = false))
    }

    @Test
    fun playerMimeTypesNameTheServersCodecs() {
        assertEquals("eac3", AudioTrackMatch.codecOf("audio/eac3-joc"))
        assertEquals("ac3", AudioTrackMatch.codecOf("audio/ac3"))
        assertEquals("aac", AudioTrackMatch.codecOf("audio/mp4a-latm"))
        assertNull(AudioTrackMatch.codecOf(null))
    }

    @Test
    fun anUnlabelledTrackKeepsItsPlace() {
        val bare = listOf(Listed(1, null, 2), Listed(2, null, 6))
        assertEquals(1, AudioTrackMatch.pick(bare, 2, listOf(Candidate(null, 2), Candidate(null, 6)), directPlay = true))
    }
}
