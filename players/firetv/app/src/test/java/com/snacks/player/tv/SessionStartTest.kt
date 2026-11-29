package com.snacks.player.tv

import com.snacks.player.tv.api.AccessTokens
import com.snacks.player.tv.api.ApiException
import com.snacks.player.tv.api.CreateSessionRequest
import com.snacks.player.tv.api.DeviceProfileWire
import com.snacks.player.tv.api.DirectPlayWire
import com.snacks.player.tv.api.HttpCore
import com.snacks.player.tv.api.MediaApi
import com.snacks.player.tv.api.MseWire
import com.snacks.player.tv.api.newHttpClient
import com.snacks.player.tv.playback.CreateRetry
import kotlinx.coroutines.runBlocking
import okhttp3.mockwebserver.MockResponse
import okhttp3.mockwebserver.MockWebServer
import org.junit.After
import org.junit.Assert.assertEquals
import org.junit.Assert.fail
import org.junit.Test

/** Creating a playback session when the server is busy: `503 capacity` + Retry-After is waited out, other errors are not. */
class SessionStartTest {

    private val server = MockWebServer()
    private val tokens = object : AccessTokens {
        override val serverBase: String get() = server.url("/").toString()
        override suspend fun accessToken(): String = "snpa_test"
        override suspend fun recover(stale: String): String? = null
    }
    private val api = MediaApi(HttpCore(newHttpClient()), tokens)
    private val body = CreateSessionRequest(
        itemId = 7,
        profile = DeviceProfileWire(DirectPlayWire(listOf("mp4"), listOf("h264"), listOf("aac")), MseWire(emptyList(), listOf("aac")), emptyList(), 1920, 1080, 2, false),
    )
    private val busy = MockResponse().setResponseCode(503).setHeader("Retry-After", "3")
        .setBody("""{"error":"capacity","message":"Every playback encoder is busy right now.","retryAfterSeconds":3,"reason":"busy"}""")
    private val created = MockResponse().setResponseCode(200)
        .setBody("""{"sessionId":"ps_session01","itemId":7,"versionId":1,"method":"transcode","playbackUrl":"/api/media/v1/playback/sessions/ps_session01/master.m3u8","durationSeconds":60,"startPositionSeconds":0}""")

    @After
    fun tearDown() = server.shutdown()

    @Test
    fun aBusyServerIsAskedAgainAfterItsHint() = runBlocking {
        server.enqueue(busy)
        server.enqueue(created)
        val waits = mutableListOf<Long>()
        var waiting = 0
        val session = CreateRetry.run({ api.createSession(body) }, onWaiting = { waiting++ }, wait = { waits += it })
        assertEquals("ps_session01", session.sessionId)
        assertEquals(2, server.requestCount)
        assertEquals(listOf(3_000L), waits)
        assertEquals(1, waiting)
    }

    @Test
    fun aStreamLimitIsShownAtOnce() = runBlocking {
        server.enqueue(MockResponse().setResponseCode(429).setBody("""{"error":"stream_limit","message":"This profile is already playing on 3 devices."}"""))
        try {
            CreateRetry.run({ api.createSession(body) }, wait = { fail("no wait for a stream limit") })
            fail("expected the stream limit")
        } catch (error: ApiException) {
            assertEquals("stream_limit", error.code)
        }
        assertEquals(1, server.requestCount)
    }
}
