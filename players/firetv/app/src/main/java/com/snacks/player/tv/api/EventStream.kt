package com.snacks.player.tv.api

import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.delay
import kotlinx.coroutines.isActive
import kotlinx.coroutines.launch
import okhttp3.Call
import okhttp3.OkHttpClient
import okhttp3.Request
import java.io.IOException
import java.util.concurrent.TimeUnit
import kotlin.coroutines.coroutineContext

/** One server-sent event: its name (`auth.revoked`, `session.ended` …) and its JSON data. */
class ServerEvent(val name: String, val data: String)

/** Text/event-stream framing (the server's PlayerEventFrames): `event:` + `data:` lines, a blank line ends a frame. Pure. */
class SseParser {
    private var name: String? = null
    private val data = StringBuilder()

    /** Feeds one line (without its line end); returns the event a blank line completes. Comments (`:ok`, `:ping`) are skipped. */
    fun line(text: String): ServerEvent? {
        if (text.isEmpty()) {
            val event = name?.let { ServerEvent(it, data.toString()) }
            name = null
            data.setLength(0)
            return event
        }
        if (text.startsWith(":")) return null
        val colon = text.indexOf(':')
        val field = if (colon < 0) text else text.substring(0, colon)
        val value = if (colon < 0) "" else text.substring(colon + 1).removePrefix(" ")
        when (field) {
            "event" -> name = value
            "data" -> {
                if (data.isNotEmpty()) data.append('\n')
                data.append(value)
            }
        }
        return null
    }
}

/**
 * `GET /api/media/v1/events` for the active profile, kept open while a profile is active. The stream closes after
 * `auth.revoked` / `server.disabled` and silently when the token nears its expiry; it is then reopened with the current token.
 * A 401 asks [AccessTokens.recover] once. [onEvent] runs on an IO thread with the token the stream was opened with.
 */
class EventStream(
    client: OkHttpClient,
    private val tokens: AccessTokens,
    private val scope: CoroutineScope,
    private val onEvent: suspend (ServerEvent, String) -> Unit,
) {
    // Pings come every 25 s: a minute of silence means the connection is gone.
    private val streamClient = client.newBuilder().readTimeout(70, TimeUnit.SECONDS).build()
    private var job: Job? = null
    @Volatile private var call: Call? = null

    fun start() {
        if (job?.isActive == true) return
        job = scope.launch(Dispatchers.IO + com.snacks.player.tv.LaunchFailures.handler) { run() }
    }

    fun stop() {
        job?.cancel()
        job = null
        call?.cancel()
    }

    private suspend fun run() {
        var backoffMs = 1_000L
        while (coroutineContext.isActive) {
            val base = tokens.serverBase ?: return
            val token = try {
                tokens.accessToken()
            } catch (cancel: CancellationException) {
                throw cancel
            } catch (error: Exception) {
                // No token (signed out, a refused or broken renewal): the stream stops until it is started again.
                com.snacks.player.tv.LaunchFailures.note("event stream token", error)
                return
            }
            val request = Request.Builder()
                .url(base.trimEnd('/') + "/api/media/v1/events")
                .header("Accept", "text/event-stream")
                .header("Authorization", "Bearer $token")
                .build()
            try {
                val opened = streamClient.newCall(request)
                call = opened
                opened.execute().use { response ->
                    when {
                        response.code == 401 -> {
                            if (tokens.recover(token) == null) return
                        }
                        !response.isSuccessful -> Unit
                        else -> {
                            val openedAt = System.currentTimeMillis()
                            var delivered = false
                            val source = response.body?.source() ?: return@use
                            val parser = SseParser()
                            while (coroutineContext.isActive) {
                                val line = source.readUtf8Line() ?: break
                                val event = parser.line(line) ?: continue
                                delivered = true
                                onEvent(event, token)
                                if (event.name == "auth.revoked" || event.name == "server.disabled") break
                            }
                            // Only a stream that lived or carried something resets the backoff: one the server closes at
                            // once (a token within its expiry margin that is not renewed) is retried ever more slowly.
                            if (delivered || System.currentTimeMillis() - openedAt >= HEALTHY_MS) backoffMs = 1_000L
                        }
                    }
                }
            } catch (cancel: CancellationException) {
                throw cancel
            } catch (error: IOException) {
                // Dropped or refused: reconnect after the backoff.
            } catch (error: RuntimeException) {
                // An event it could not handle (an odd body, a renewal that failed oddly): noted, and the stream goes on
                // after the backoff, as for a dropped one.
                com.snacks.player.tv.LaunchFailures.note("event stream", error)
            } finally {
                call = null
            }
            delay(backoffMs)
            backoffMs = (backoffMs * 2).coerceAtMost(30_000L)
        }
    }

    private companion object {
        const val HEALTHY_MS = 30_000L
    }
}
