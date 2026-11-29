package com.snacks.player.tv.playback

import com.snacks.player.tv.api.ApiException
import com.snacks.player.tv.api.MediaApi
import com.snacks.player.tv.api.PlaybackSession
import com.snacks.player.tv.api.ProgressRequest
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Job
import kotlinx.coroutines.delay
import kotlinx.coroutines.isActive
import kotlinx.coroutines.launch

/**
 * Progress reports of one playback session (the desktop's session.js reporter, simplified):
 * - every `heartbeatSeconds` (playing *and* paused: only reports renew the 60 s lease), and at once on play, pause and seek;
 * - never more than one report on the wire; a report asked for meanwhile goes once the one in flight lands;
 * - [end] sends the DELETE from the app scope (it must outlive the player screen), with the final position only when it
 *   moved since the last position the server stored.
 * All calls happen on the main thread.
 */
class SessionReporter(
    private val api: MediaApi,
    private val session: PlaybackSession,
    private val scope: CoroutineScope,
    private val appScope: CoroutineScope,
    private val snapshot: () -> Snapshot,
    private val onGone: (ApiException) -> Unit,
    /** After the session has ended on the server (its last position stored): the screens below show it. */
    private val onEnded: () -> Unit = {},
) {
    data class Snapshot(val positionSeconds: Double, val state: String, val started: Boolean)

    private var heartbeat: Job? = null
    private var inFlight: Job? = null
    private var pending = false
    private var ended = false

    /** The last position the server stored from this session; its start until then. */
    private var lastMark: Double? = session.startPositionSeconds

    fun start() {
        if (ended || heartbeat != null) return
        val interval = ProgressRules.heartbeatSeconds(session.heartbeatSeconds) * 1000L
        heartbeat = scope.launch(com.snacks.player.tv.LaunchFailures.handler) {
            while (isActive) {
                delay(interval)
                report()
            }
        }
    }

    fun report() {
        if (ended) return
        if (inFlight?.isActive == true) {
            pending = true
            return
        }
        val snap = snapshot()
        val position = ProgressRules.round(snap.positionSeconds)
        inFlight = scope.launch(com.snacks.player.tv.LaunchFailures.handler) {
            try {
                val answer = api.progress(session.sessionId, ProgressRequest(position, snap.state))
                if (answer?.stored == true) lastMark = position
            } catch (cancel: CancellationException) {
                throw cancel
            } catch (error: ApiException) {
                if (error.code in GONE) {
                    ended = true
                    heartbeat?.cancel()
                    onGone(error)
                }
                // Anything else is transient: the next heartbeat retries.
            } catch (error: Exception) {
                // Network hiccup: the next heartbeat retries.
            } finally {
                inFlight = null
                if (pending && !ended) {
                    pending = false
                    report()
                }
            }
        }
    }

    /** The session already ended on the server (`session.ended`): stop reporting without a DELETE. */
    fun stopReporting() {
        ended = true
        heartbeat?.cancel()
        inFlight?.cancel()
    }

    /** Ends the session on the server (once). */
    fun end(final: Snapshot) {
        if (ended) return
        ended = true
        heartbeat?.cancel()
        inFlight?.cancel()
        val position = if (ProgressRules.releaseWrites(final.started, lastMark, final.positionSeconds)) ProgressRules.round(final.positionSeconds) else null
        val id = session.sessionId
        appScope.launch {
            runCatching { api.endSession(id, position) }
            onEnded()
        }
    }

    private companion object {
        val GONE = setOf("session_expired", "source_changed", "not_found")
    }
}
