package com.snacks.player.tv

import com.snacks.player.tv.api.AccessTokens
import com.snacks.player.tv.api.HttpCore
import com.snacks.player.tv.api.Item
import com.snacks.player.tv.api.MediaApi
import com.snacks.player.tv.api.newHttpClient
import com.snacks.player.tv.playback.MusicRules
import kotlinx.coroutines.runBlocking
import kotlinx.serialization.json.JsonNull
import kotlinx.serialization.json.buildJsonObject
import kotlinx.serialization.json.put
import okhttp3.mockwebserver.MockResponse
import okhttp3.mockwebserver.MockWebServer
import org.junit.After
import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Test

/** My List, Continue watching, server preferences and music, as requests the server sees, and the music rules. */
class LibraryAndMusicTest {

    private val server = MockWebServer()
    private val api = MediaApi(HttpCore(newHttpClient()), object : AccessTokens {
        override val serverBase: String get() = server.url("/").toString()
        override suspend fun accessToken(): String = "snpa_test"
        override suspend fun recover(stale: String): String? = null
    })

    @After
    fun tearDown() = server.shutdown()

    private fun answer(body: String = """{"changed":[{"id":7,"userState":{"inMyList":true}}],"truncated":false,"nextEpisode":null}""") =
        server.enqueue(MockResponse().setBody(body))

    @Test
    fun myListIsStoredOnTheServer() = runBlocking {
        answer()
        val change = api.setInMyList(7, true)
        val request = server.takeRequest()
        assertEquals("PUT", request.method)
        assertEquals("/api/media/v1/items/7/state", request.path)
        assertEquals("""{"inMyList":true}""", request.body.readUtf8())
        assertEquals(true, change.changed.single().userState.inMyList)
    }

    @Test
    fun aTitleLeavesContinueWatchingOnTheServer() = runBlocking {
        answer()
        api.hideFromContinue(7)
        val request = server.takeRequest()
        assertEquals("DELETE", request.method)
        assertEquals("/api/media/v1/me/continue/7", request.path)
    }

    @Test
    fun aPreferenceChangeSendsOnlyThatMemberAndClearsWithNull() = runBlocking {
        server.enqueue(MockResponse().setBody("""{"audioLanguage":null,"subtitleLanguage":null,"subtitleMode":"foreign","autoplayNext":false}"""))
        val prefs = api.updatePreferences(buildJsonObject { put("subtitleLanguage", JsonNull) })
        val request = server.takeRequest()
        assertEquals("PUT", request.method)
        assertEquals("/api/media/v1/me/preferences", request.path)
        assertEquals("""{"subtitleLanguage":null}""", request.body.readUtf8())
        assertEquals(false, prefs.autoplayNext)
    }

    @Test
    fun aTrackHeardLongEnoughCountsAsAPlay() = runBlocking {
        answer()
        api.trackPlayed(42, 121)
        val request = server.takeRequest()
        assertEquals("/api/media/v1/items/42/played", request.path)
        assertEquals("""{"secondsPlayed":121}""", request.body.readUtf8())
    }

    @Test
    fun aPlayCountsAfterHalfTheTrackAtMostFourMinutes() {
        assertEquals(90.0, MusicRules.playedThreshold(180.0), 0.0)
        assertEquals(240.0, MusicRules.playedThreshold(900.0), 0.0)
        assertEquals(240.0, MusicRules.playedThreshold(null), 0.0)
    }

    @Test
    fun aTrackStreamsWithTheCodecsThisTvDecodes() {
        assertEquals("/api/media/v1/items/42/stream?codecs=aac,mp3,flac", MusicRules.streamPath(42, listOf("aac", "mp3", "flac", "aac", "pcm_s16le", "")))
        assertEquals("/api/media/v1/items/42/stream", MusicRules.streamPath(42, emptyList()))
        assertTrue(MusicRules.streamPath(1, (1..30).map { "c$it" }).substringAfter("codecs=").split(',').size == 16)
    }

    @Test
    fun anAlbumQueuesItsPlayableTracksFromTheChosenOne() {
        val tracks = listOf(Item(1, "track", "One"), Item(2, "track", "Two", available = false), Item(3, "track", "Three"))
        val (queue, start) = MusicRules.queue(tracks, 3)
        assertEquals(listOf(1, 3), queue.map { it.id })
        assertEquals(1, start)
        assertEquals(0, MusicRules.queue(tracks, null).second)
    }

    @Test
    fun playNextAndAppendPreserveTheRemainingShuffleOrder() {
        val shuffled = listOf(2, 1, 3, 0)
        assertEquals(listOf(4, 1, 2, 3, 5, 0), MusicRules.insertOrder(shuffled, current = 1, count = 2, next = true))
        assertEquals(listOf(2, 1, 3, 0, 4, 5), MusicRules.insertOrder(shuffled, current = 1, count = 2, next = false))
        assertEquals(listOf(3, 0, 1, 2, 4), MusicRules.insertOrder(listOf(1, 0, 2), current = 0, count = 2, next = true))
    }

    @Test
    fun repeatCyclesOffAllOneAndBack() {
        val p = androidx.media3.common.Player.REPEAT_MODE_OFF
        val all = MusicRules.nextRepeat(p)
        val one = MusicRules.nextRepeat(all)
        assertEquals(androidx.media3.common.Player.REPEAT_MODE_ALL, all)
        assertEquals(androidx.media3.common.Player.REPEAT_MODE_ONE, one)
        assertEquals(p, MusicRules.nextRepeat(one))
    }

    @Test
    fun watchedIsMarkedAndClearedOnTheServer() = runBlocking {
        answer(); answer()
        api.setWatched(12, true)
        val mark = server.takeRequest()
        assertEquals("POST", mark.method)
        assertEquals("/api/media/v1/items/12/watched", mark.path)
        api.setWatched(12, false)
        assertEquals("DELETE", server.takeRequest().method)
    }
}
