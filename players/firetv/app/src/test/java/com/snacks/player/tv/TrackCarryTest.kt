package com.snacks.player.tv

import com.snacks.player.tv.playback.TrackCarry
import com.snacks.player.tv.playback.TrackCarry.AudioTrack
import com.snacks.player.tv.playback.TrackCarry.Choice
import com.snacks.player.tv.playback.TrackCarry.Ids
import com.snacks.player.tv.playback.TrackCarry.SubtitleTrack
import org.junit.Assert.assertEquals
import org.junit.Test

/**
 * The viewer's audio and subtitle choice carried to the next title: the desktop's own cases
 * (tests/renderer/player-track-carry.test.mjs), on the port.
 */
class TrackCarryTest {

    // Two titles with the same layout as the desktop harness's, but other stream ids.
    private val audio = listOf(
        AudioTrack(1, "eng", 2, "aac", default = true),
        AudioTrack(2, "spa", 6, "ac3"),
        AudioTrack(3, "spa", 2, "aac"),
    )
    private val subtitles = listOf(
        SubtitleTrack("s7", "eng", title = "English"),
        SubtitleTrack("s8", "eng", title = "English SDH"),
        SubtitleTrack("s9", "spa", title = "Spanish (Forced)", forced = true),
        SubtitleTrack("e5", "eng", title = "English", imageBased = true),
    )

    @Test
    fun audioByLanguageThenTheNearestChannelCount() {
        val spanish51 = TrackCarry.describeAudio("spa", 6, "ac3")
        assertEquals(TrackCarry.Audio("spa", 6, "ac3"), spanish51)
        assertEquals(2, TrackCarry.matchAudio(spanish51, audio)?.index)
        assertEquals(3, TrackCarry.matchAudio(TrackCarry.Audio("spa", 2, "aac"), audio)?.index)
        assertEquals("channels decide before list order when no codec matches", 2, TrackCarry.matchAudio(TrackCarry.Audio("spa", 6, "eac3"), audio.reversed())?.index)
        assertEquals("no French: the server decides", null, TrackCarry.matchAudio(TrackCarry.Audio("fra", 2, null), audio))
        assertEquals(null, TrackCarry.matchAudio(null, audio))
    }

    @Test
    fun subtitlesByLanguageForcedAndSdhAsChosenTextOverImage() {
        fun chosen(language: String?, label: String? = null, forced: Boolean = false, image: Boolean = false) =
            TrackCarry.describeSubtitle(SubtitleTrack("x", language, label = label, forced = forced, imageBased = image))
        assertEquals("s7", TrackCarry.matchSubtitle(chosen("eng", "English"), false, subtitles))
        assertEquals("SDH", "s8", TrackCarry.matchSubtitle(chosen("eng", "English SDH · SRT"), false, subtitles))
        assertEquals("an image track for an image choice", "e5", TrackCarry.matchSubtitle(chosen("eng", "English (PGS)", image = true), false, subtitles))
        assertEquals("s9", TrackCarry.matchSubtitle(chosen("spa", forced = true), false, subtitles))
        assertEquals(null, TrackCarry.matchSubtitle(chosen("jpn"), false, subtitles))
        assertEquals(true, TrackCarry.describeSubtitle(SubtitleTrack("x", null, label = "English CC")).sdh)
        assertEquals(null, TrackCarry.languageKey("und"))
    }

    @Test
    fun offKeepsAForcedTrackOnlyInTheLanguageTheViewerReads() {
        assertEquals("reads Spanish: its forced track", "s9", TrackCarry.matchSubtitle(null, true, subtitles, audioLanguage = "spa", readLanguage = "spa"))
        assertEquals("reads English: no Spanish forced track", "off", TrackCarry.matchSubtitle(null, true, subtitles, audioLanguage = "spa", readLanguage = "eng"))
        assertEquals(Ids(2, "off"), TrackCarry.carryTracks(Choice(TrackCarry.Audio("spa", 6, "ac3"), null, off = true), audio, subtitles, readLanguage = "eng"))
    }

    @Test
    fun offKeepsForcedSubtitlesInTheLanguageOfTheAudioTheNextTitlePlays() {
        assertEquals("s9", TrackCarry.matchSubtitle(null, true, subtitles, audioLanguage = "spa"))
        assertEquals("off", TrackCarry.matchSubtitle(null, true, subtitles, audioLanguage = "eng"))
        assertEquals("off", TrackCarry.matchSubtitle(null, true, subtitles))
    }

    @Test
    fun carryTracksGivesTheCreatesIdsForTheNextTitlesOneVersion() {
        val english = TrackCarry.describeSubtitle(SubtitleTrack("x", "eng", label = "English"))
        val spanish51 = TrackCarry.Audio("spa", 6, "ac3")
        assertEquals(Ids(2, "s7"), TrackCarry.carryTracks(Choice(spanish51, english), audio, subtitles))
        assertEquals("Spanish audio, subtitles off: its forced Spanish track", Ids(2, "s9"), TrackCarry.carryTracks(Choice(spanish51, null, off = true), audio, subtitles))
        assertEquals(Ids(null, "off"), TrackCarry.carryTracks(Choice(null, null, off = true), audio, subtitles, playingLanguage = "eng"))
        assertEquals("nothing chosen: the profile's preferences", Ids(null, null), TrackCarry.carryTracks(Choice(null, null), audio, subtitles))
    }

    @Test
    fun matchOnSessionGivesOnlyWhatDiffersFromTheServersSelection() {
        val sessionAudio = listOf(AudioTrack(1, "eng", 2, "aac", selected = true), AudioTrack(2, "spa", 6, "ac3"))
        val sessionSubtitles = listOf(SubtitleTrack("s7", "eng", label = "English"))
        val carry = Choice(TrackCarry.Audio("spa", 6, "ac3"), TrackCarry.describeSubtitle(SubtitleTrack("x", "eng", label = "English")))
        assertEquals(Ids(2, "s7"), TrackCarry.matchOnSession(carry, sessionAudio, sessionSubtitles))
        val alreadyAudio = sessionAudio.map { it.copy(selected = it.index == 2) }
        val alreadySubtitles = sessionSubtitles.map { it.copy(selected = true) }
        assertEquals(Ids(null, null), TrackCarry.matchOnSession(carry, alreadyAudio, alreadySubtitles))
        assertEquals("a carried off turns the server's pick off", Ids(null, "off"), TrackCarry.matchOnSession(Choice(null, null, off = true), alreadyAudio, alreadySubtitles))
    }

    @Test
    fun forcedTracksKeptOutOfAutomaticPicksOffStaysOffAndAFullChoiceNeverLandsOnOne() {
        assertEquals("no forced Spanish track under Spanish audio", TrackCarry.OFF, TrackCarry.matchSubtitle(null, true, subtitles, "spa", "spa", autoForced = false))
        assertEquals("allowed: as before", "s9", TrackCarry.matchSubtitle(null, true, subtitles, "spa", "spa"))
        assertEquals("Spanish has only a forced track: none (the server, too, keeps forced out)", null,
            TrackCarry.matchSubtitle(TrackCarry.Subtitle("spa", forced = false, sdh = false, imageBased = false), false, subtitles, autoForced = false))
        assertEquals("the viewer's own forced pick still carries", "s9",
            TrackCarry.matchSubtitle(TrackCarry.Subtitle("spa", forced = true, sdh = false, imageBased = false), false, subtitles, autoForced = false))
        val off = TrackCarry.Choice(audio = TrackCarry.Audio("spa", 2, "aac"), subtitle = null, off = true)
        assertEquals(TrackCarry.OFF, TrackCarry.carryTracks(off, audio, subtitles, autoForced = false).subtitleId)
        assertEquals("s9", TrackCarry.carryTracks(off, audio, subtitles).subtitleId)
    }
}
