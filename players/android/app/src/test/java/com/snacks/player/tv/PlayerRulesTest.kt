package com.snacks.player.tv

import com.snacks.player.tv.api.ApiException
import com.snacks.player.tv.api.Markers
import com.snacks.player.tv.api.SessionSubtitleTrack
import com.snacks.player.tv.api.SessionVariant
import com.snacks.player.tv.api.SseParser
import com.snacks.player.tv.api.TrickplayManifest
import com.snacks.player.tv.playback.CreateRetry
import com.snacks.player.tv.playback.EndOfTitle
import com.snacks.player.tv.playback.LoadRetry
import com.snacks.player.tv.playback.Trickplay
import com.snacks.player.tv.playback.TrackMenus
import com.snacks.player.tv.playback.QualityAction
import com.snacks.player.tv.playback.QualityChoice
import com.snacks.player.tv.playback.QualityMenu
import com.snacks.player.tv.playback.SessionChange
import com.snacks.player.tv.playback.StallModel
import org.junit.Assert.assertFalse
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

class PlayerRulesTest {

    @Test
    fun backDismissesAnEndCardOnlyWhileItShows() {
        val layers = com.snacks.player.tv.playback.PlayerLayers
        // Where the swallowed first Back was seen: Up Next armed (30 s before the end, no credits marker) at 0:48 of 1:15 and
        // at 1:03 of 1:09 for episodes with a next one; nothing armed at 0:59 of 1:00 for a film (one Back left).
        assertEquals(EndOfTitle.Overlay.UpNext, EndOfTitle.overlay(48.0, 75.0, Markers(), hasNext = true, dismissed = false))
        assertEquals(EndOfTitle.Overlay.UpNext, EndOfTitle.overlay(63.0, 69.0, Markers(), hasNext = true, dismissed = false))
        assertEquals(EndOfTitle.Overlay.None, EndOfTitle.overlay(59.0, 60.0, Markers(), hasNext = false, dismissed = false))
        // Up Next armed near the end of an episode, behind the paused controls: Back leaves the player.
        assertFalse(layers.backDismissesEnd(EndOfTitle.Overlay.UpNext, upNextShown = false, creditsOffered = false))
        assertTrue(layers.backDismissesEnd(EndOfTitle.Overlay.UpNext, upNextShown = true, creditsOffered = false))
        // Skip credits: dismissed while offered (controls hidden), not behind the controls.
        assertTrue(layers.backDismissesEnd(EndOfTitle.Overlay.SkipCredits, upNextShown = false, creditsOffered = true))
        assertFalse(layers.backDismissesEnd(EndOfTitle.Overlay.SkipCredits, upNextShown = false, creditsOffered = false))
        assertFalse(layers.backDismissesEnd(EndOfTitle.Overlay.None, upNextShown = true, creditsOffered = true))
    }

    /* ---------- Skip Intro, Skip Credits, Up Next (up-next.js) ---------- */

    private val markers = Markers(introStartSeconds = 60.0, introEndSeconds = 150.0, creditsStartSeconds = 2_700.0)

    @Test
    fun skipIntroIsOfferedInsideTheIntroUntilItsLastSecond() {
        assertNull(EndOfTitle.skipIntroTarget(markers, 59.0))
        assertEquals(150.0, EndOfTitle.skipIntroTarget(markers, 60.0)!!, 0.0)
        assertEquals(150.0, EndOfTitle.skipIntroTarget(markers, 148.9)!!, 0.0)
        assertNull(EndOfTitle.skipIntroTarget(markers, 149.0))
    }

    @Test
    fun aShortIntroIsNotWorthSkipping() {
        assertNull(EndOfTitle.skipIntroTarget(Markers(introStartSeconds = 10.0, introEndSeconds = 14.0), 11.0))
    }

    @Test
    fun upNextStartsAtTheCreditsElseThirtySecondsBeforeTheEnd() {
        assertEquals(2_700.0, EndOfTitle.upNextStart(markers, 2_900.0)!!, 0.0)
        assertEquals(2_870.0, EndOfTitle.upNextStart(Markers(), 2_900.0)!!, 0.0)
        assertNull(EndOfTitle.upNextStart(Markers(), 0.0))
    }

    @Test
    fun theEndOfTitleShowsUpNextOrSkipCredits() {
        assertEquals(EndOfTitle.Overlay.None, EndOfTitle.overlay(2_000.0, 2_900.0, markers, hasNext = true, dismissed = false))
        assertEquals(EndOfTitle.Overlay.UpNext, EndOfTitle.overlay(2_710.0, 2_900.0, markers, hasNext = true, dismissed = false))
        assertEquals(EndOfTitle.Overlay.SkipCredits, EndOfTitle.overlay(2_710.0, 2_900.0, markers, hasNext = false, dismissed = false))
        assertEquals(EndOfTitle.Overlay.None, EndOfTitle.overlay(2_710.0, 2_900.0, markers, hasNext = true, dismissed = true))
        assertEquals("no credits marker: nothing to skip", EndOfTitle.Overlay.None, EndOfTitle.overlay(2_880.0, 2_900.0, Markers(), hasNext = false, dismissed = false))
    }

    /* ---------- Trickplay ---------- */

    private val manifest = TrickplayManifest(intervalSeconds = 10.0, tileWidth = 320, tileHeight = 180, columns = 5, rows = 4, sheets = listOf("/s/0.jpg", "/s/1.jpg"))

    @Test
    fun aPositionMapsToItsSheetAndTile() {
        assertEquals(TrickplayTileOf("/s/0.jpg", 0, 0), Trickplay.tileAt(manifest, 0.0)?.let(::TrickplayTileOf))
        assertEquals(TrickplayTileOf("/s/0.jpg", 2, 1), Trickplay.tileAt(manifest, 75.0)?.let(::TrickplayTileOf))
        assertEquals(TrickplayTileOf("/s/1.jpg", 0, 0), Trickplay.tileAt(manifest, 200.0)?.let(::TrickplayTileOf))
    }

    @Test
    fun aPositionPastTheLastTileShowsTheLastTile() {
        assertEquals(TrickplayTileOf("/s/1.jpg", 4, 3), Trickplay.tileAt(manifest, 99_999.0)?.let(::TrickplayTileOf))
        assertNull(Trickplay.tileAt(manifest.copy(sheets = emptyList()), 10.0))
    }

    @Test
    fun aContinueCardOffsetShiftsTheTile() {
        assertEquals(TrickplayTileOf("/s/0.jpg", 1, 0), Trickplay.tileAt(manifest.copy(timeOffsetSeconds = 5.0), 7.0)?.let(::TrickplayTileOf))
    }

    private data class TrickplayTileOf(val sheet: String, val column: Int, val row: Int) {
        constructor(tile: com.snacks.player.tv.playback.TrickplayTile) : this(tile.sheet, tile.column, tile.row)
    }

    /* ---------- Audio, Subtitles, Quality ---------- */

    @Test
    fun subtitlesListOffThenTheServersTracksAsTheDesktopDoes() {
        val tracks = listOf(
            SessionSubtitleTrack("e3", "English", "eng", forced = false, imageBased = false, url = "/a.vtt"),
            SessionSubtitleTrack("e4", "English (PGS)", "eng", imageBased = true, url = null),
            SessionSubtitleTrack("e5", "French", "fre", forced = true, url = "/b.vtt"),
            // Two of the same name (a VobSub and a text track, both "English"): the image one says it is burned in.
            SessionSubtitleTrack("e6", "English", "eng", imageBased = true, url = null),
            // A text track the player can't fetch (no url) is not offered; an unnamed one takes its language's name.
            SessionSubtitleTrack("e7", "Spanish", "spa", url = null),
            SessionSubtitleTrack("e8", "", "ger", url = "/c.vtt"),
        )
        val options = TrackMenus.subtitleOptions(tracks, "e5") { code -> if (code == "ger") "German" else code }
        assertEquals(listOf(null, "e3", "e4", "e5", "e6", "e8"), options.map { it.id })
        assertEquals(listOf("Off", "English", "English (PGS)", "French (Forced)", "English", "German"), options.map { it.label })
        assertEquals(listOf(null, null, "Burned in", null, "Burned in", null), options.map { it.hint })
        assertEquals(listOf(false, false, false, true, false, false), options.map { it.selected })
        assertTrue(TrackMenus.subtitleOptions(tracks, null).first().selected)
        assertTrue("a burned-in track chosen", TrackMenus.subtitleOptions(tracks, "e4").first { it.id == "e4" }.selected)
    }

    @Test
    fun audioTracksUseTheServersNameElseLanguageAndLayout() {
        val names = mapOf("eng" to "English")
        assertEquals("English · 5.1", TrackMenus.audioLabel("English · 5.1", "eng", 6, 1) { names[it] ?: it })
        assertEquals("English · Stereo", TrackMenus.audioLabel(null, "eng", 2, 1) { names[it] ?: it })
        assertEquals("Track 3", TrackMenus.audioLabel("", "und", 4, 3) { names[it] ?: it })
    }

    private val ladder = listOf(
        SessionVariant("orig", "Original · 4K HDR10", height = 2160, bitrate = 25_000_000),
        SessionVariant("1080", "1080p", height = 1080, bitrate = 8_000_000),
        SessionVariant("720", "720p", height = 720, bitrate = 4_000_000),
    )

    private fun session(method: String, variants: List<SessionVariant>, id: String = "session-0001", url: String = "/play/master.m3u8") =
        com.snacks.player.tv.api.PlaybackSession(sessionId = id, method = method, playbackUrl = url, variants = variants)

    @Test
    fun aDirectPlayMenuOffersAutoTheFileAsItIsAndTheLowerClassesTheServerMakes() {
        val file = listOf(SessionVariant("orig", "Original", height = 1080, bitrate = 9_000_000))
        val rows = QualityMenu.rows(session("directPlay", file), QualityChoice(), playingVariant = "orig")
        assertEquals(listOf("Auto · Direct Play", "Original", "720p", "480p"), rows.map { it.label })
        assertEquals(listOf(QualityAction.Auto, QualityAction.KeepOriginal, QualityAction.Patch("720"), QualityAction.Patch("480")), rows.map { it.action })
        assertEquals(listOf(true, false, false, false), rows.map { it.checked })
        // A 4K file: every class up to the 1080 box can be asked for.
        val uhd = listOf(SessionVariant("orig", "Original · 4K HDR10", height = 2160, bitrate = 25_000_000, hdr = "hdr10"))
        assertEquals(listOf("Auto · Direct Play", "Original · 4K HDR10", "1080p", "720p", "480p"), QualityMenu.rows(session("directPlay", uhd), QualityChoice(), "orig").map { it.label })
        // Held as it is: Original is the checked row.
        assertEquals(listOf(false, true), QualityMenu.rows(session("directPlay", file), QualityChoice(auto = false, locked = "orig"), "orig").take(2).map { it.checked })
    }

    @Test
    fun anHlsMenuOffersAutoTheListedRungsThenTheLowerClassesNotListed() {
        val rows = QualityMenu.rows(session("transcode", ladder), QualityChoice(auto = false, locked = "720"), playingVariant = "720")
        assertEquals(listOf("Auto · 720p", "Original · 4K HDR10", "1080p", "720p", "480p"), rows.map { it.label })
        assertEquals(listOf(QualityAction.Auto, QualityAction.Lock("orig"), QualityAction.Lock("1080"), QualityAction.Lock("720"), QualityAction.Patch("480")), rows.map { it.action })
        assertTrue(rows[3].checked)
        // Without the Original in the master: it is asked of the server.
        val rungs = listOf(SessionVariant("1080", height = 1080, bitrate = 8_000_000, quality = "1080"), SessionVariant("720", height = 720, bitrate = 4_000_000, quality = "720"))
        val plain = QualityMenu.rows(session("transcode", rungs), QualityChoice(), playingVariant = "1080")
        assertEquals(listOf("Auto · 1080p", "Original", "1080p", "720p", "480p"), plain.map { it.label })
        assertEquals(QualityAction.Patch("original"), plain[1].action)
        assertTrue(plain[0].checked)
        // A session the viewer capped at 720 (of a 1080 title): Auto goes back to the server.
        val capped = QualityMenu.rows(session("transcode", rungs.drop(1)), QualityChoice(auto = false, locked = "720", requested = "720"), "720", sourceHeight = 1080)
        assertEquals(QualityAction.Patch("auto"), capped.first().action)
        assertEquals("Restarts the stream", capped.first().hint)
    }

    @Test
    fun aSlowLinkCapComesFirstAndChoosingItLiftsIt() {
        val file = listOf(SessionVariant("orig", height = 1080, bitrate = 9_000_000))
        val rows = QualityMenu.rows(session("transcode", file), QualityChoice(cap = 1_200_000), playingVariant = "orig")
        assertEquals("Limited to 1.2 Mb/s", rows.first().label)
        assertEquals(QualityAction.Uncap, rows.first().action)
        assertEquals("850 kb/s", com.snacks.player.tv.playback.QualityLadder.capLabel(850_000))
    }

    @Test
    fun theQualityButtonSaysWhatIsPlaying() {
        val uhd = SessionVariant("orig", height = 2160, bitrate = 25_000_000, hdr = "hdr10")
        assertEquals("Auto · 4K HDR10 · Direct Play", QualityMenu.label("directPlay", QualityChoice(), uhd, 3840, 2160))
        assertEquals("Auto · 1080p · Direct Play", QualityMenu.label("directPlay", QualityChoice(), SessionVariant("orig", height = 1080), 1920, 1080))
        assertEquals("Auto · 720p · Transcode", QualityMenu.label("transcode", QualityChoice(), ladder[2], 1280, 720))
        assertEquals("1080p · Transcode", QualityMenu.label("transcode", QualityChoice(auto = false, locked = "1080"), ladder[1], 1920, 1080))
        // The Original over HLS is Direct Stream; a scope picture 1920×804 is still 1080p.
        assertEquals("Auto · 4K HDR10 · Direct Stream", QualityMenu.label("transcode", QualityChoice(), uhd, 3840, 1608))
        assertEquals("Auto · 1080p · Transcode", QualityMenu.label("transcode", QualityChoice(), SessionVariant("804", height = 804), 1920, 804))
    }

    @Test
    fun aPatchAnswerReloadsOnlyWhenTheStreamChanged() {
        val before = session("transcode", ladder)
        assertFalse(SessionChange.needsReload(before, session("transcode", ladder)))
        assertTrue(SessionChange.needsReload(before, session("transcode", ladder, url = "/play/other.m3u8")))
        assertTrue(SessionChange.needsReload(before, session("directPlay", ladder)))
        assertTrue(SessionChange.needsReload(before, session("transcode", ladder, id = "session-0002")))
        assertTrue(SessionChange.needsReload(before, session("transcode", ladder.take(2))))
        val audio = before.copy(audioTracks = listOf(com.snacks.player.tv.api.SessionAudioTrack(index = 1, selected = true)))
        assertTrue(SessionChange.needsReload(before, audio))
        assertTrue(SessionChange.needsReload(null, before))
    }

    @Test
    fun aSlowLinkOnDirectPlayCountsOnlyRealRebuffers() {
        // A start, a seek or a 503 excuses a wait.
        val excused = StallModel()
        excused.waitStart(0, isExcused = true); excused.waitEnd(3_000)
        excused.waitStart(10_000, isExcused = false); excused.excuse(); excused.waitEnd(13_000)
        assertFalse(excused.stalled(14_000))
        // Two real rebuffers of a second or more within a minute: a stall.
        val two = StallModel()
        two.waitStart(0, false); two.waitEnd(1_500)
        assertFalse(two.stalled(2_000))
        two.waitStart(20_000, false); two.waitEnd(21_200)
        assertTrue(two.stalled(22_000))
        // Older than the minute: forgotten.
        assertFalse(two.stalled(90_000))
        // One long wait of 6 s (still going) is a stall too.
        val long = StallModel()
        long.waitStart(0, false)
        assertFalse(long.stalled(5_000))
        assertTrue(long.stalled(6_500))
        // The link is slow under 1.1 × the file's bitrate; the cap asked for is 0.8 × the throughput.
        assertTrue(StallModel.slowLink(throughput = 8_000_000, bitrate = 9_000_000))
        assertFalse(StallModel.slowLink(throughput = 12_000_000, bitrate = 9_000_000))
        assertFalse(StallModel.slowLink(throughput = 0, bitrate = 9_000_000))
        assertEquals(6_400_000L, StallModel.cap(8_000_000))
        assertEquals(64_000L, StallModel.cap(10_000))
    }

    @Test
    fun aFileThisTvCantDecodeFallsBackFromDirectPlay() {
        assertTrue(com.snacks.player.tv.playback.DirectPlayFallback.isDecodeFailure(androidx.media3.common.PlaybackException.ERROR_CODE_DECODING_FAILED))
        assertTrue(com.snacks.player.tv.playback.DirectPlayFallback.isDecodeFailure(androidx.media3.common.PlaybackException.ERROR_CODE_DECODER_INIT_FAILED))
        assertTrue(com.snacks.player.tv.playback.DirectPlayFallback.isDecodeFailure(androidx.media3.common.PlaybackException.ERROR_CODE_DECODING_FORMAT_UNSUPPORTED))
        assertFalse(com.snacks.player.tv.playback.DirectPlayFallback.isDecodeFailure(androidx.media3.common.PlaybackException.ERROR_CODE_IO_BAD_HTTP_STATUS))
        assertFalse(com.snacks.player.tv.playback.DirectPlayFallback.isDecodeFailure(androidx.media3.common.PlaybackException.ERROR_CODE_IO_NETWORK_CONNECTION_FAILED))
    }

    @Test
    fun aDolbyVisionDecoderFailureComesAgainWithoutDolbyVision() {
        val fallback = com.snacks.player.tv.playback.DirectPlayFallback
        val initFailed = androidx.media3.common.PlaybackException.ERROR_CODE_DECODER_INIT_FAILED
        assertTrue(fallback.isDolbyVisionFailure(initFailed, androidx.media3.common.MimeTypes.VIDEO_DOLBY_VISION))
        assertFalse("another decoder keeps Dolby Vision", fallback.isDolbyVisionFailure(initFailed, androidx.media3.common.MimeTypes.AUDIO_E_AC3))
        assertFalse(fallback.isDolbyVisionFailure(initFailed, null))
        assertFalse("not a decode failure", fallback.isDolbyVisionFailure(androidx.media3.common.PlaybackException.ERROR_CODE_IO_BAD_HTTP_STATUS, androidx.media3.common.MimeTypes.VIDEO_DOLBY_VISION))
    }

    @Test
    fun aRungMapsToThePlayersTrackOfTheSameHeight() {
        val formats = listOf(2160 to 25_400_000, 1080 to 8_200_000, 1080 to 5_000_000, 720 to 4_100_000)
        assertEquals(1, TrackMenus.matchVariant(ladder[1], formats))
        assertEquals(3, TrackMenus.matchVariant(ladder[2], formats))
        assertNull(TrackMenus.matchVariant(SessionVariant("480", height = 480), formats))
    }

    /* ---------- Retries ---------- */

    @Test
    fun aSegmentBeingMadeIsRetriedAfterTheServersHint() {
        assertEquals(LoadRetry.After(4_000), LoadRetry.decide(503, mapOf(null to listOf("HTTP/1.1 503"), "Retry-After" to listOf("4"))))
        assertEquals(LoadRetry.After(10_000), LoadRetry.decide(503, mapOf("retry-after" to listOf("120"))))
        assertEquals(LoadRetry.After(1_000), LoadRetry.decide(503, emptyMap()))
    }

    @Test
    fun anEndedOrMissingSessionIsNotRetried() {
        listOf(401, 403, 404, 410, 422).forEach { assertEquals(LoadRetry.Fail, LoadRetry.decide(it, emptyMap())) }
        assertEquals(LoadRetry.Default, LoadRetry.decide(500, emptyMap()))
    }

    @Test
    fun aSubtitleStillConvertingIsAskedAgainAsTheDesktopDoes() {
        val after = com.snacks.player.tv.playback.SubtitleFetchAfter
        // 503: its Retry-After clamped to 1–10 s (2 s without one, or with 0), 5 more times.
        assertEquals(com.snacks.player.tv.playback.SubtitleFetchAfter.Retry(4_000), after.decide(503, 4, 0))
        assertEquals(com.snacks.player.tv.playback.SubtitleFetchAfter.Retry(10_000), after.decide(503, 120, 1))
        assertEquals(com.snacks.player.tv.playback.SubtitleFetchAfter.Retry(2_000), after.decide(503, null, 2))
        assertEquals(com.snacks.player.tv.playback.SubtitleFetchAfter.Retry(2_000), after.decide(503, 0, 3))
        assertEquals(com.snacks.player.tv.playback.SubtitleFetchAfter.Retry(10_000), after.decide(503, 10, 4))
        assertEquals("out of tries", com.snacks.player.tv.playback.SubtitleFetchAfter.Failed, after.decide(503, 10, 5))
        // A cut connection: the same, 2 s apart.
        assertEquals(com.snacks.player.tv.playback.SubtitleFetchAfter.Retry(2_000), after.decide(null, null, 0))
        assertEquals(com.snacks.player.tv.playback.SubtitleFetchAfter.Failed, after.decide(null, null, 5))
        // 404: this track can't be converted. Anything else: the notice.
        assertEquals(com.snacks.player.tv.playback.SubtitleFetchAfter.CantShow, after.decide(404, null, 0))
        assertEquals(com.snacks.player.tv.playback.SubtitleFetchAfter.Failed, after.decide(500, null, 0))
        assertEquals(com.snacks.player.tv.playback.SubtitleFetchAfter.Failed, after.decide(403, null, 0))
    }

    @Test
    fun aBusyServerIsAskedAgainAFewTimes() {
        val busy = ApiException(503, "capacity", "Every playback encoder is busy right now.", retryAfterSeconds = 5)
        assertEquals(5_000L, CreateRetry.delayMs(busy, 1))
        assertNull(CreateRetry.delayMs(busy, CreateRetry.MAX_ATTEMPTS))
        assertNull(CreateRetry.delayMs(ApiException(429, "stream_limit", "Too many streams."), 1))
    }

    /* ---------- Event stream framing ---------- */

    @Test
    fun theEventStreamFramingYieldsNamedEvents() {
        val parser = SseParser()
        val lines = listOf(":ok", "", ":ping", "", "event: session.ended", "data: {\"sessionId\":\"ps_1\",", "data: \"reason\":\"revoked\"}", "", "event: auth.revoked", "data: {\"reason\":\"device\"}", "")
        val events = lines.mapNotNull { parser.line(it) }
        assertEquals(listOf("session.ended", "auth.revoked"), events.map { it.name })
        assertEquals("{\"sessionId\":\"ps_1\",\n\"reason\":\"revoked\"}", events[0].data)
        assertEquals("{\"reason\":\"device\"}", events[1].data)
    }

    @Test
    fun theSpeedMenuOffersTheDesktopsSpeedsAndMarksTheCurrentOne() {
        val options = com.snacks.player.tv.playback.SpeedMenu.options(1.5f)
        assertEquals(listOf("0.5\u00D7", "0.75\u00D7", "Normal", "1.25\u00D7", "1.5\u00D7", "2\u00D7"), options.map { it.label })
        assertEquals("1.5", options.single { it.selected }.id)
        assertEquals(1.25f, com.snacks.player.tv.playback.SpeedMenu.parse("1.25"), 0f)
        assertEquals("anything else plays at normal speed", 1f, com.snacks.player.tv.playback.SpeedMenu.parse("3.0"), 0f)
    }

    @Test
    fun beforeTheFirstFrameOnlyTheLoaderShowsAndNeverTheControlsOrThePausedGlyph() {
        val layers = com.snacks.player.tv.playback.PlayerLayers
        val starting = layers.layer(firstFrame = false, waiting = true, controlsWanted = true, error = false)
        assertEquals(com.snacks.player.tv.playback.PlayerLayers.Layer.Starting, starting)
        assertEquals(false, layers.pausedGlyph(starting, playWhenReady = false, buffering = false))
        assertEquals(false, layers.ringWithControls(starting, waiting = true))
        // The first frame: the controls the viewer wanted; a wait then shows as the bare ring, never with the paused glyph.
        val playing = layers.layer(firstFrame = true, waiting = false, controlsWanted = true, error = false)
        assertEquals(com.snacks.player.tv.playback.PlayerLayers.Layer.Controls, playing)
        assertEquals(true, layers.pausedGlyph(playing, playWhenReady = false, buffering = false))
        assertEquals(false, layers.pausedGlyph(playing, playWhenReady = false, buffering = true))
        assertEquals(true, layers.ringWithControls(playing, waiting = true))
        // Controls hidden while it waits: the waiting ring with its lines; an error: nothing of these.
        assertEquals(com.snacks.player.tv.playback.PlayerLayers.Layer.Waiting, layers.layer(firstFrame = true, waiting = true, controlsWanted = false, error = false))
        assertEquals(com.snacks.player.tv.playback.PlayerLayers.Layer.None, layers.layer(firstFrame = false, waiting = true, controlsWanted = true, error = true))
    }

    @Test
    fun upNextsButtonsTakeSelectAndTheArrowsOnlyWhileTheControlsAreHidden() {
        val layers = com.snacks.player.tv.playback.PlayerLayers
        assertEquals(true, layers.cardTakesKeys(upNextShown = true, controlsShown = false))
        assertEquals(false, layers.cardTakesKeys(upNextShown = true, controlsShown = true))
        assertEquals(false, layers.cardTakesKeys(upNextShown = false, controlsShown = false))
    }

    @Test
    fun backStillLeavesThePlayerWhileItIsStarting() {
        val layers = com.snacks.player.tv.playback.PlayerLayers
        assertEquals(false, layers.startingTakes(androidx.compose.ui.input.key.Key.Back))
        assertEquals(true, layers.startingTakes(androidx.compose.ui.input.key.Key.DirectionCenter))
        assertEquals(true, layers.startingTakes(androidx.compose.ui.input.key.Key.DirectionDown))
        assertEquals(false, layers.startingTakes(androidx.compose.ui.input.key.Key.MediaPlayPause))
    }

    @Test
    fun aStallAtTheEndOwnsTheScreenAndUpNextReturnsWhenPlaybackRuns() {
        val layers = com.snacks.player.tv.playback.PlayerLayers
        // Near the end, playing: the card shows.
        val playing = layers.layer(firstFrame = true, waiting = false, controlsWanted = false, error = false)
        assertEquals(true, layers.upNextShown(upNext = true, layer = playing, offers = false))
        // The server stalls: the wait line takes the screen, and with its offers too; the card is not drawn over it.
        val stalled = layers.layer(firstFrame = true, waiting = true, controlsWanted = false, error = false)
        assertEquals(com.snacks.player.tv.playback.PlayerLayers.Layer.Waiting, stalled)
        assertEquals(false, layers.upNextShown(upNext = true, layer = stalled, offers = false))
        assertEquals(false, layers.upNextShown(upNext = true, layer = stalled, offers = true))
        // The controls take it as well; playback runs again: the card is back.
        assertEquals(false, layers.upNextShown(upNext = true, layer = com.snacks.player.tv.playback.PlayerLayers.Layer.Controls, offers = false))
        assertEquals(true, layers.upNextShown(upNext = true, layer = layers.layer(firstFrame = true, waiting = false, controlsWanted = false, error = false), offers = false))
        // No end of title, no card.
        assertEquals(false, layers.upNextShown(upNext = false, layer = playing, offers = false))
    }

    // ---- Scrub (the desktop player's scrub.js rules) -------------------------------------------------------------------------

    private val scrub = com.snacks.player.tv.playback.Scrub

    @Test
    fun scrubStepsAccelerateAndAreCappedForShortTitles() {
        assertEquals(listOf(10, 10, 20, 20, 30, 30, 60, 60, 120).map { it * 1000L }, listOf(1, 3, 4, 8, 9, 15, 16, 25, 26).map { scrub.step(it, 7_200_000) })
        assertEquals("a 3-minute short never jumps more than ~1/25", 10_000L, scrub.step(30, 180_000))
        assertEquals(72_000L, scrub.step(30, 1_800_000))
        assertEquals(120_000L, scrub.step(30, 0))
    }

    @Test
    fun scrubOneGestureMovesAPreviewAndCommitsOnce() {
        val s = com.snacks.player.tv.playback.Scrub()
        assertNull(s.commit())
        assertEquals(110_000L, s.press(1, 100_000, 3_600_000, repeat = false, atMs = 0))
        // (Repeats 10 ms apart: the ladder's steps, the hold speed's being less.)
        assertEquals("the position is read only at the gesture's start", 120_000L, s.press(1, 999_000, 3_600_000, repeat = true, atMs = 10))
        s.press(1, 0, 3_600_000, repeat = true, atMs = 20)
        assertEquals("the 4th move steps 20 s", 150_000L, s.press(1, 0, 3_600_000, repeat = true, atMs = 30))
        assertEquals("a reversal starts again at 10 s", 140_000L, s.press(-1, 0, 3_600_000, repeat = false, atMs = 40))
        assertTrue("held: it commits on release", s.held)
        assertEquals(140_000L, s.commit())
        assertFalse(s.active)
        s.press(1, 3_595_000, 3_600_000, repeat = false, atMs = 5_000)
        assertEquals("never past the last second", 3_599_000L, s.previewMs)
        s.cancel()
        assertNull(s.commit())
    }

    /** Taps [count] times, [every] ms apart from [from], each committed before the next (the remote rested): each tap's step. */
    private fun tapSteps(s: com.snacks.player.tv.playback.Scrub, count: Int, every: Long, dir: Int = 1, from: Long = 0): List<Long> {
        var position = 3_000_000L
        return (0 until count).map { i ->
            val step = kotlin.math.abs(s.press(dir, position, 7_200_000, repeat = false, atMs = from + i * every) - position)
            position = s.commit()!!
            step
        }
    }

    @Test
    fun scrubQuickTapsCarryOnTheRunAndEasyTapsAreTenSecondsAsBefore() {
        assertEquals(listOf(10, 10, 10, 20, 20, 20, 20, 20, 30, 30).map { it * 1000L }, tapSteps(com.snacks.player.tv.playback.Scrub(), 10, 200))
        assertEquals(List(6) { 10_000L }, tapSteps(com.snacks.player.tv.playback.Scrub(), 6, com.snacks.player.tv.playback.Scrub.STREAK_MS + 1))
        // Taps into one open preview (the remote's 900 ms rest not over): a tap 700 ms after the last starts again at 10 s.
        val open = com.snacks.player.tv.playback.Scrub()
        assertEquals(listOf(10, 20, 30, 40, 50).map { it * 1000L }, listOf(0L, 300, 1000, 1300, 1600).map { open.press(1, 0, 7_200_000, repeat = false, atMs = it) })
        val s = com.snacks.player.tv.playback.Scrub()
        tapSteps(s, 5, 200)
        assertEquals("reversing starts again", listOf(10_000L, 10_000L), tapSteps(s, 2, 200, dir = -1, from = 1000))
        tapSteps(s, 5, 200, from = 2000)
        s.press(1, 0, 7_200_000, repeat = false, atMs = 3000)
        s.cancel()
        assertEquals("Back (cancel) ends the run", listOf(10_000L), tapSteps(s, 1, 200, from = 3100))
    }

    /** A hold: key-down at 0, the first repeat after [delay] ms, then every [every] ms; the preview after each press. */
    private fun hold(presses: Int, every: Long, delay: Long = 500, durationMs: Long = 7_200_000, leastMs: Long = 0): List<Long> {
        val s = com.snacks.player.tv.playback.Scrub()
        return (0 until presses).map { i -> s.press(1, 0, durationMs, repeat = i > 0, atMs = if (i == 0) 0 else delay + (i - 1) * every, leastMs = leastMs) }
    }

    @Test
    fun scrubAHeldKeyIsNeverSlowerThanTheLadderAndFasterOnASlowRepeat() {
        for (every in listOf(30L, 50L, 90L)) {
            var ladder = 0L
            hold(120, every).forEachIndexed { i, preview ->
                ladder = minOf(7_199_000L, ladder + scrub.step(i + 1, 7_200_000))
                assertTrue("$every ms repeat, press ${i + 1}: $preview < $ladder", preview >= ladder)
            }
        }
        // This remote (~50 ms repeats after 500 ms): an hour ahead in a 2-hour film within 3 s of holding (10 s a press took 18 s).
        val remote = hold(200, 50)
        val press = remote.indexOfFirst { it >= 3_600_000 }
        assertTrue("an hour ahead at press ${press + 1}", press > 0 && 500 + (press - 1) * 50 <= 3000)
        // A slow repeat (90 ms): an hour ahead within 3.5 s (the ladder alone took 4.5 s).
        val slow = hold(200, 90, delay = 375)
        val at = slow.indexOfFirst { it >= 3_600_000 }
        assertTrue("an hour ahead at press ${at + 1}", at > 0 && 375 + (at - 1) * 90 <= 3500)
        assertEquals(1800.0, scrub.holdSpeed(10_000, 7_200_000), 0.0)
        assertEquals(330.0, scrub.holdSpeed(10_000, 1_320_000), 0.0)
        assertEquals(300.0, scrub.holdSpeed(10_000, 0), 0.0)
        assertEquals(scrub.HOLD_START_SPEED, scrub.holdSpeed(0, 7_200_000), 0.0)
    }

    @Test
    fun scrubAHoldWhoseKeyDownJumpedAtOnceStartsAtTheFirstStepWhateverRanBefore() {
        val s = com.snacks.player.tv.playback.Scrub()
        // An earlier long hold, played from.
        s.press(1, 0, 7_200_000, repeat = false, atMs = 0, downMs = 0)
        var t = 500L
        while (t <= 4000) { s.press(1, 0, 7_200_000, repeat = true, atMs = t, downMs = 0); t += 50 }
        s.commit()
        // 20 s on, controls hidden: the key-down jumped 10 s at once, so the scrub sees the hold from its first repeat.
        val first = s.press(1, 1_000_000, 7_200_000, repeat = true, atMs = 24_500, downMs = 24_000)
        assertEquals("the first step, not the earlier run's", 1_010_000L, first)
        val next = s.press(1, 0, 7_200_000, repeat = true, atMs = 24_550, downMs = 24_000)
        assertTrue("no leap after it (${next - first} ms)", next - first <= 20_000)
        // Fast-forward held the same way: its own 30 s first, then faster, timed from its key-down.
        s.commit()
        assertEquals(2_030_000L, s.press(1, 2_000_000, 7_200_000, repeat = true, atMs = 60_500, leastMs = 30_000, downMs = 60_000))
        var ff = 2_030_000L
        for (i in 1..60) ff = s.press(1, 0, 7_200_000, repeat = true, atMs = 60_500 + i * 50L, leastMs = 30_000, downMs = 60_000)
        assertTrue("faster the longer it is held (${ff - 2_030_000} ms in 3 s)", ff - 2_030_000 >= 60 * 30_000)
    }

    @Test
    fun scrubAHeldFastForwardNeverStepsLessThanItsThirtySecondsAndALateRepeatNeverLeaps() {
        hold(40, 50, leastMs = 30_000).zipWithNext().forEach { (a, b) -> assertTrue("${b - a} ms step", b - a >= 30_000 || b == 7_199_000L) }
        val s = com.snacks.player.tv.playback.Scrub()
        s.press(1, 0, 7_200_000, repeat = false, atMs = 0)
        var t = 400L
        while (t <= 3000) { s.press(1, 0, 7_200_000, repeat = true, atMs = t); t += 90 }
        val before = s.previewMs
        val after = s.press(1, 0, 7_200_000, repeat = true, atMs = 8000)
        assertTrue("${after - before} ms in one late repeat", after - before <= maxOf(scrub.step(99, 7_200_000), (1800 * scrub.HOLD_STEP_MAX_MS)))
    }
}
