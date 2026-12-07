package com.snacks.player.tv

import com.snacks.player.tv.api.AccessTokens
import com.snacks.player.tv.api.ApiException
import com.snacks.player.tv.api.HttpCore
import com.snacks.player.tv.api.MediaApi
import com.snacks.player.tv.api.PlaybackSession
import com.snacks.player.tv.api.newHttpClient
import com.snacks.player.tv.playback.SessionReporter
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.asCoroutineDispatcher
import kotlinx.coroutines.runBlocking
import okhttp3.mockwebserver.Dispatcher
import okhttp3.mockwebserver.MockResponse
import okhttp3.mockwebserver.MockWebServer
import okhttp3.mockwebserver.RecordedRequest
import org.junit.After
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test
import java.util.concurrent.Executors
import java.util.concurrent.TimeUnit

/** Progress reports and the end of a playback session (session.js rules) against MockWebServer. */
class SessionReportingTest {

    private val server = MockWebServer()
    private val main = Executors.newSingleThreadExecutor().asCoroutineDispatcher()
    private val scope = CoroutineScope(SupervisorJob() + main)
    private var progressAnswer = MockResponse().setResponseCode(200).setBody("""{"expiresAt":"2025-11-20T19:16:00.000Z","stored":true}""")

    init {
        server.dispatcher = object : Dispatcher() {
            override fun dispatch(request: RecordedRequest): MockResponse = when {
                request.method == "POST" && request.path!!.endsWith("/progress") -> progressAnswer
                request.method == "DELETE" -> MockResponse().setResponseCode(204)
                else -> MockResponse().setResponseCode(404)
            }
        }
    }

    private val tokens = object : AccessTokens {
        override val serverBase: String get() = server.url("/").toString()
        override suspend fun accessToken(): String = "snpa_test"
        override suspend fun recover(stale: String): String? = null
    }

    private val api = MediaApi(HttpCore(newHttpClient()), tokens)
    private val session = PlaybackSession(sessionId = "ps_session01", playbackUrl = "/x/master.m3u8", startPositionSeconds = 71.0, heartbeatSeconds = 60)

    @After
    fun tearDown() {
        server.shutdown()
        main.close()
    }

    private fun reporter(snapshot: SessionReporter.Snapshot, onGone: (ApiException) -> Unit = {}) =
        SessionReporter(api, session, scope, scope, { snapshot }, onGone)

    private fun next(): RecordedRequest? = server.takeRequest(5, TimeUnit.SECONDS)

    @Test
    fun aReportCarriesThePositionAndState() {
        val reporter = reporter(SessionReporter.Snapshot(312.25, "paused", started = true))
        runBlocking(main) { reporter.report() }
        val report = next()!!
        assertEquals("/api/media/v1/playback/sessions/ps_session01/progress", report.path)
        assertEquals("Bearer snpa_test", report.getHeader("Authorization"))
        val body = report.body.readUtf8()
        assertTrue(body, body.contains("\"positionSeconds\":312.25") && body.contains("\"state\":\"paused\""))
    }

    @Test
    fun endingSendsOneDeleteWithTheFinalPositionWhenItMoved() {
        val reporter = reporter(SessionReporter.Snapshot(300.0, "paused", started = true))
        val final = SessionReporter.Snapshot(300.0, "paused", started = true)
        runBlocking(main) {
            reporter.end(final)
            reporter.end(final)
        }
        val delete = next()!!
        assertEquals("DELETE", delete.method)
        assertEquals("/api/media/v1/playback/sessions/ps_session01?positionSeconds=300", delete.path)
        assertNull("a second end sends nothing", server.takeRequest(700, TimeUnit.MILLISECONDS))
    }

    @Test
    fun endingBeforePlaybackStartedLeavesTheResumePointAlone() {
        val reporter = reporter(SessionReporter.Snapshot(66.0, "buffering", started = false))
        runBlocking(main) { reporter.end(SessionReporter.Snapshot(66.0, "buffering", started = false)) }
        assertEquals("/api/media/v1/playback/sessions/ps_session01", next()!!.path)
    }

    @Test
    fun endingAtTheStoredPositionSendsNoPosition() {
        val reporter = reporter(SessionReporter.Snapshot(71.4, "paused", started = true))
        runBlocking(main) { reporter.end(SessionReporter.Snapshot(71.4, "paused", started = true)) }
        assertEquals("/api/media/v1/playback/sessions/ps_session01", next()!!.path)
    }

    @Test
    fun anEndedSessionStopsReporting() {
        progressAnswer = MockResponse().setResponseCode(410).setBody("""{"error":"session_expired","message":"This playback session ended.","reason":"revoked"}""")
        val gone = java.util.concurrent.atomic.AtomicReference<ApiException?>(null)
        val reporter = reporter(SessionReporter.Snapshot(100.0, "playing", started = true)) { gone.set(it) }
        runBlocking(main) { reporter.report() }
        assertTrue(next()!!.path!!.endsWith("/progress"))
        Thread.sleep(300)
        assertEquals("session_expired", gone.get()?.code)
        runBlocking(main) {
            reporter.report()
            reporter.end(SessionReporter.Snapshot(120.0, "playing", started = true))
        }
        assertNull("nothing after the server ended it", server.takeRequest(700, TimeUnit.MILLISECONDS))
    }
}
