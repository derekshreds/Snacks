package com.snacks.player.tv.playback

import com.snacks.player.tv.api.CreateSessionRequest
import com.snacks.player.tv.api.MediaApi
import com.snacks.player.tv.api.PlaybackSession
import com.snacks.player.tv.api.SnacksJson
import kotlinx.coroutines.delay
import kotlinx.serialization.json.int
import kotlinx.serialization.json.intOrNull
import kotlinx.serialization.json.jsonObject
import kotlinx.serialization.json.jsonPrimitive
import kotlin.math.ceil

/** Why the picture waits (the desktop's status-model.js), from what the last failed load said. */
sealed interface WaitCause {
    data object Starting : WaitCause
    /** 503 `preparing`: the server decodes from a keyframe back; [readyInSeconds] its estimate when it sent one. */
    data class Preparing(val readyInSeconds: Int?, val sinceMs: Long) : WaitCause
    /** 503 `busy` (or no reason): every encoder that could make this part is occupied. */
    data object Busy : WaitCause
    /** 503 `no_encoder`: no encoder that can make this video is online. */
    data object Offline : WaitCause
    /** No answer at all (refused, timed out). */
    data object Unreachable : WaitCause
    /** The server is gone mid-film: waiting for it to answer, then a new session at the same point. */
    data object Restarting : WaitCause
    /** The link carries less than the video needs. */
    data object Slow : WaitCause
    /** Buffering with nothing known yet. */
    data object Waiting : WaitCause
}

data class WaitLine(val title: String, val text: String?)

/** The waiting picture's words and offers. Pure: unit-tested. */
object WaitStatus {
    /** After this long on screen a wait offers Back (and Try now where trying again can help). */
    const val ACTIONS_AFTER_MS = 10_000L
    /** A preparing wait this far past the server's own estimate says so. */
    const val PREPARING_OVERRUN_MS = 20_000L

    /**
     * The cause a failed load names: no answer → unreachable; `503 capacity` by its `reason` (`preparing` with
     * `readyInSeconds` or the `X-Snacks-Ready-In` header, `no_encoder`, `busy`); anything else → null (not a wait).
     */
    fun causeOf(status: Int?, body: String?, readyInHeader: String?, nowMs: Long): WaitCause? {
        if (status == null) return WaitCause.Unreachable
        if (status != 503) return null
        val json = runCatching { SnacksJson.parseToJsonElement(body ?: "").jsonObject }.getOrNull()
        // A field of another shape (an object, a list) reads as absent.
        return when ((json?.get("reason") as? kotlinx.serialization.json.JsonPrimitive)?.content) {
            "preparing" -> WaitCause.Preparing((json?.get("readyInSeconds") as? kotlinx.serialization.json.JsonPrimitive)?.intOrNull ?: readyInHeader?.trim()?.toIntOrNull(), nowMs)
            "no_encoder" -> WaitCause.Offline
            else -> WaitCause.Busy
        }
    }

    fun line(cause: WaitCause, nowMs: Long): WaitLine = when (cause) {
        WaitCause.Starting -> WaitLine("Starting…", null)
        is WaitCause.Preparing -> {
            val elapsed = nowMs - cause.sinceMs
            val estimate = cause.readyInSeconds
            val text = when {
                estimate == null -> if (elapsed >= ACTIONS_AFTER_MS) "Taking longer than usual…" else null
                elapsed >= estimate * 1000L + PREPARING_OVERRUN_MS -> "Taking longer than usual…"
                else -> "About ${maxOf(1, ceil(estimate - elapsed / 1000.0).toInt())} s"
            }
            WaitLine("Preparing this part of the video…", text)
        }
        WaitCause.Busy -> WaitLine("Waiting for your Snacks encoders", "Playback continues by itself when one is free")
        WaitCause.Offline -> WaitLine("Your Snacks server's encoders are offline", "Playback continues by itself when one is back")
        WaitCause.Unreachable -> WaitLine("Reconnecting to your Snacks server", "Playback continues by itself")
        WaitCause.Restarting -> WaitLine("Your Snacks server is restarting", "Playback continues by itself")
        WaitCause.Slow -> WaitLine("Your connection is slower than this video needs", "Playback continues as it arrives")
        WaitCause.Waiting -> WaitLine("Waiting for your Snacks server", "Playback continues by itself")
    }

    /** Back once a wait has been on screen [ACTIONS_AFTER_MS]; Try now too when asking again can help (not on a slow link). */
    fun offers(cause: WaitCause, visibleForMs: Long): Pair<Boolean, Boolean> {
        if (visibleForMs < ACTIONS_AFTER_MS) return false to false
        val retry = cause !is WaitCause.Slow && cause !is WaitCause.Starting
        return true to retry
    }
}

/** What to do when the server says a session is over (or forgot it). Pure: unit-tested. */
object Recovery {
    enum class Action { Recreate, Stop }

    /** Most new sessions a film gets in a row before the player gives up. */
    const val MAX_RECREATES = 3
    /** Healthy playback this long after the last new session forgets the count (recovery.js HEALTHY_RESET_MS). */
    const val HEALTHY_RESET_MS = 20_000L
    const val PROBE_EVERY_MS = 2_000L
    const val GIVE_UP_MS = 180_000L

    /**
     * A restart or a lapse (404: the server no longer knows the session; 410 `expired` / `shutdown`; 409 `source_changed`)
     * carries on at the same point on a new session. A deliberate end — stopped from another device (`revoked`), by the
     * administrator, the media server turned off, a sign-out — stops.
     */
    fun afterEnd(status: Int, code: String?, reason: String?): Action = when {
        status == 404 -> Action.Recreate
        code == "source_changed" -> Action.Recreate
        status == 410 && reason in setOf(null, "expired", "shutdown", "source_changed") -> Action.Recreate
        else -> Action.Stop
    }

    enum class ErrorAction { Recreate, Fail }

    /**
     * What a fatal player error leads to. No answer at all → a new session once the server is back. A playlist or segment
     * the server no longer knows (404) or ended as stale (410 `expired` / `shutdown`) → a new session, since a restart
     * breaks everything at once; a deliberate 410 → shown. Anything else → shown. (Subtitles are never the player's: the
     * app fetches and draws them, so no player error is a subtitle's.)
     */
    fun afterPlayerError(
        status: Int?,
        noAnswer: Boolean,
        reason: String?,
    ): ErrorAction {
        if (noAnswer) return ErrorAction.Recreate
        if (status == 404 || status == 410) {
            return if (afterEnd(status, null, reason) == Action.Recreate) ErrorAction.Recreate else ErrorAction.Fail
        }
        return ErrorAction.Fail
    }

    /**
     * Waits until the server answers again (`GET /server`, every [probeEveryMs], at most [giveUpMs]), then asks for a new
     * session of the same title at [positionSeconds]. Null when the server never came back.
     */
    suspend fun reconnectAndCreate(
        media: MediaApi,
        request: CreateSessionRequest,
        positionSeconds: Double,
        probeEveryMs: Long = PROBE_EVERY_MS,
        giveUpMs: Long = GIVE_UP_MS,
        clock: () -> Long = System::currentTimeMillis,
        wait: suspend (Long) -> Unit = { delay(it) },
        /** How a session is made (the player's: not once its screen closed, and ended if it closes meanwhile). */
        create: suspend (CreateSessionRequest) -> PlaybackSession = { media.createSession(it) },
    ): PlaybackSession? {
        val deadline = clock() + giveUpMs
        while (!media.serverAnswers()) {
            if (clock() >= deadline) return null
            wait(probeEveryMs)
        }
        val again = CreateSessionRequest(
            itemId = request.itemId,
            versionId = request.versionId,
            startPositionSeconds = ProgressRules.round(positionSeconds),
            audioIndex = request.audioIndex,
            subtitleId = request.subtitleId,
            quality = request.quality,
            maxBitrate = request.maxBitrate,
            profile = request.profile,
        )
        return CreateRetry.run({ create(again) }, wait = wait)
    }
}

/**
 * How many new sessions a film may still get: [Recovery.MAX_RECREATES] in a row, forgotten after
 * [Recovery.HEALTHY_RESET_MS] of healthy playback since the last one, so a long film survives several restarts far apart
 * while a server that keeps ending the session is given up on. Pure: unit-tested.
 */
class RecreateBudget(private val max: Int = Recovery.MAX_RECREATES) {
    private var used = 0
    private var lastAt = 0L

    /** Takes one new session; false when the budget is spent. */
    fun take(nowMs: Long): Boolean {
        if (used >= max) return false
        used++
        lastAt = nowMs
        return true
    }

    /** Called while the film plays normally. */
    fun healthy(nowMs: Long) {
        if (used > 0 && nowMs - lastAt >= Recovery.HEALTHY_RESET_MS) used = 0
    }
}
