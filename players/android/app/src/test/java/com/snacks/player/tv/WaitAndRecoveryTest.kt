package com.snacks.player.tv

import com.snacks.player.tv.api.AccessTokens
import com.snacks.player.tv.api.CreateSessionRequest
import com.snacks.player.tv.api.DeviceProfileWire
import com.snacks.player.tv.api.DirectPlayWire
import com.snacks.player.tv.api.HttpCore
import com.snacks.player.tv.api.MediaApi
import com.snacks.player.tv.api.MseWire
import com.snacks.player.tv.api.newHttpClient
import com.snacks.player.tv.playback.RecreateBudget
import com.snacks.player.tv.playback.Recovery
import com.snacks.player.tv.playback.WaitCause
import com.snacks.player.tv.playback.WaitLine
import com.snacks.player.tv.playback.WaitStatus
import kotlinx.coroutines.runBlocking
import okhttp3.mockwebserver.Dispatcher
import okhttp3.mockwebserver.MockResponse
import okhttp3.mockwebserver.MockWebServer
import okhttp3.mockwebserver.RecordedRequest
import org.junit.After
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test
import java.util.concurrent.atomic.AtomicInteger

/** The waiting picture's words (status-model.js) and carrying on through a server restart (recovery.js). */
class WaitAndRecoveryTest {

    /* ---------- Why the picture waits ---------- */

    @Test
    fun aSegmentBeingPreparedSaysSoWithTheServersEstimate() {
        val cause = WaitStatus.causeOf(503, """{"error":"capacity","reason":"preparing","readyInSeconds":12}""", null, 1_000)
        assertEquals(WaitCause.Preparing(12, 1_000), cause)
        assertEquals(WaitLine("Preparing this part of the video…", "About 12 s"), WaitStatus.line(cause!!, 1_000))
        assertEquals("About 7 s", WaitStatus.line(cause, 6_000).text)
        assertEquals("About 1 s", WaitStatus.line(cause, 20_000).text)
        assertEquals("Taking longer than usual…", WaitStatus.line(cause, 1_000 + 12_000 + 20_000).text)
    }

    @Test
    fun theEstimateMayComeInTheHeader() {
        assertEquals(WaitCause.Preparing(30, 0), WaitStatus.causeOf(503, """{"error":"capacity","reason":"preparing"}""", "30", 0))
    }

    @Test
    fun withoutAnEstimateALongWaitSaysItIsTakingLonger() {
        val cause = WaitCause.Preparing(null, 0)
        assertNull(WaitStatus.line(cause, 5_000).text)
        assertEquals("Taking longer than usual…", WaitStatus.line(cause, 10_000).text)
    }

    @Test
    fun busyOfflineAndUnreachableAreToldApart() {
        assertEquals(WaitCause.Busy, WaitStatus.causeOf(503, """{"error":"capacity","reason":"busy"}""", null, 0))
        assertEquals(WaitCause.Busy, WaitStatus.causeOf(503, "", null, 0))
        assertEquals(WaitCause.Offline, WaitStatus.causeOf(503, """{"error":"capacity","reason":"no_encoder"}""", null, 0))
        assertEquals(WaitCause.Unreachable, WaitStatus.causeOf(null, null, null, 0))
        assertNull("a 404 is not a wait", WaitStatus.causeOf(404, "", null, 0))
        assertEquals("Waiting for your Snacks encoders", WaitStatus.line(WaitCause.Busy, 0).title)
        assertEquals("Your Snacks server's encoders are offline", WaitStatus.line(WaitCause.Offline, 0).title)
        assertEquals("Reconnecting to your Snacks server", WaitStatus.line(WaitCause.Unreachable, 0).title)
        assertEquals("Your connection is slower than this video needs", WaitStatus.line(WaitCause.Slow, 0).title)
    }

    @Test
    fun aLongWaitOffersBackAndTryNowWhereTryingHelps() {
        assertEquals(false to false, WaitStatus.offers(WaitCause.Busy, 9_999))
        assertEquals(true to true, WaitStatus.offers(WaitCause.Busy, 10_000))
        assertEquals(true to true, WaitStatus.offers(WaitCause.Restarting, 12_000))
        assertEquals("a slow link: retrying does not help", true to false, WaitStatus.offers(WaitCause.Slow, 15_000))
    }

    /* ---------- A session the server ended or forgot ---------- */

    @Test
    fun aRestartOrALapseCarriesOnButADeliberateEndStops() {
        assertEquals(Recovery.Action.Recreate, Recovery.afterEnd(404, "not_found", null))
        assertEquals(Recovery.Action.Recreate, Recovery.afterEnd(410, "session_expired", "shutdown"))
        assertEquals(Recovery.Action.Recreate, Recovery.afterEnd(410, "session_expired", "expired"))
        assertEquals(Recovery.Action.Recreate, Recovery.afterEnd(409, "source_changed", null))
        assertEquals(Recovery.Action.Stop, Recovery.afterEnd(410, "session_expired", "revoked"))
        assertEquals(Recovery.Action.Stop, Recovery.afterEnd(410, "session_expired", "admin"))
        assertEquals(Recovery.Action.Stop, Recovery.afterEnd(410, "session_expired", "disabled"))
    }

    @Test
    fun aPlayerErrorGoesTheUsualWayWhateverTheSubtitles() {
        fun decide(status: Int?, noAnswer: Boolean = false, reason: String? = null) = Recovery.afterPlayerError(status, noAnswer, reason)
        assertEquals(Recovery.ErrorAction.Recreate, decide(410, reason = "shutdown"))
        assertEquals(Recovery.ErrorAction.Recreate, decide(404))
        assertEquals(Recovery.ErrorAction.Recreate, decide(null, noAnswer = true))
        assertEquals("a deliberate end is shown", Recovery.ErrorAction.Fail, decide(410, reason = "revoked"))
        assertEquals("a broken segment is shown", Recovery.ErrorAction.Fail, decide(500))
        assertEquals("an error that names no request is shown, never taken for a subtitle's", Recovery.ErrorAction.Fail, decide(null))
    }

    @Test
    fun threeNewSessionsInARowThenStopUnlessPlaybackRecovered() {
        val budget = RecreateBudget()
        assertTrue(budget.take(0)); assertTrue(budget.take(1_000)); assertTrue(budget.take(2_000))
        assertFalse("a server that keeps ending the session is given up on", budget.take(3_000))
        budget.healthy(2_000 + 19_999)
        assertFalse("not yet: under 20 s of healthy playback", budget.take(22_000))
        budget.healthy(2_000 + 20_000)
        assertTrue("restarts far apart in a long film each carry on", budget.take(23_000))
    }

    private val server = MockWebServer()

    @After
    fun tearDown() = server.shutdown()

    private fun media() = MediaApi(HttpCore(newHttpClient()), object : AccessTokens {
        override val serverBase: String get() = server.url("/").toString()
        override suspend fun accessToken(): String = "snpa_test"
        override suspend fun recover(stale: String): String? = null
    })

    private val request = CreateSessionRequest(
        itemId = 7, quality = "720", audioIndex = 2,
        profile = DeviceProfileWire(DirectPlayWire(listOf("mp4"), listOf("h264"), listOf("aac")), MseWire(emptyList(), listOf("aac")), emptyList(), 1920, 1080, 2, false),
    )

    @Test
    fun afterARestartANewSessionStartsWhereTheFilmWas() = runBlocking {
        val probes = AtomicInteger()
        server.dispatcher = object : Dispatcher() {
            override fun dispatch(request: RecordedRequest): MockResponse = when (request.path) {
                "/api/media/v1/server" -> if (probes.incrementAndGet() < 3) MockResponse().setResponseCode(503) else
                    MockResponse().setBody("""{"name":"Snacks","version":"3.0.0","apiVersion":1}""")
                "/api/media/v1/playback/sessions" -> MockResponse().setBody(
                    """{"sessionId":"ps_session02","itemId":7,"versionId":1,"method":"transcode","playbackUrl":"/api/media/v1/playback/sessions/ps_session02/master.m3u8","durationSeconds":5000,"startPositionSeconds":1234.5}""",
                )
                else -> MockResponse().setResponseCode(404)
            }
        }
        val waits = mutableListOf<Long>()
        val session = Recovery.reconnectAndCreate(media(), request, 1234.5, wait = { waits += it })
        assertEquals("ps_session02", session?.sessionId)
        assertEquals(listOf(2_000L, 2_000L), waits)
        server.takeRequest(); server.takeRequest(); server.takeRequest()
        val create = server.takeRequest().body.readUtf8()
        assertTrue(create, create.contains("\"startPositionSeconds\":1234.5") && create.contains("\"quality\":\"720\"") && create.contains("\"audioIndex\":2"))
    }

    @Test
    fun aServerThatNeverComesBackGivesUp() = runBlocking {
        server.dispatcher = object : Dispatcher() {
            override fun dispatch(request: RecordedRequest): MockResponse = MockResponse().setResponseCode(503)
        }
        var clock = 0L
        val session = Recovery.reconnectAndCreate(media(), request, 10.0, giveUpMs = 10_000, clock = { clock }, wait = { clock += it })
        assertNull(session)
        assertTrue(server.requestCount in 5..7)
    }
}
