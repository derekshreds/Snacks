package com.snacks.player.tv.playback

import com.snacks.player.tv.api.ApiException
import com.snacks.player.tv.api.Markers
import com.snacks.player.tv.api.SessionSubtitleTrack
import com.snacks.player.tv.api.SessionVariant
import com.snacks.player.tv.api.TrickplayManifest
import kotlinx.coroutines.delay
import kotlin.math.abs
import kotlin.math.floor

/**
 * Skip Intro, Skip Credits and Up Next from the session's chapter markers — the desktop player's rules
 * (renderer/js/player/up-next.js). Pure: unit-tested.
 */
object EndOfTitle {

    const val COUNTDOWN_SECONDS = 10

    enum class Overlay { None, UpNext, SkipCredits }

    /** When the end-of-title overlay starts: the credits marker, else 30 s before the end. */
    fun upNextStart(markers: Markers, durationSeconds: Double): Double? {
        val credits = markers.creditsStartSeconds
        if (credits != null && credits > 0 && (durationSeconds <= 0 || credits < durationSeconds)) return credits
        if (durationSeconds <= 0) return null
        return maxOf(0.0, durationSeconds - 30)
    }

    /** Skip Intro is offered inside [introStart, introEnd − 1) for an intro of at least 5 s; returns where it skips to. */
    fun skipIntroTarget(markers: Markers, t: Double): Double? {
        val start = markers.introStartSeconds ?: return null
        val end = markers.introEndSeconds ?: return null
        if (end - start < 5) return null
        return if (t >= start && t < end - 1) end else null
    }

    /** Up Next (an episode with a next one), Skip Credits (credits marked, nothing next) or nothing. */
    fun overlay(t: Double, durationSeconds: Double, markers: Markers, hasNext: Boolean, dismissed: Boolean): Overlay {
        val start = upNextStart(markers, durationSeconds) ?: return Overlay.None
        if (!t.isFinite() || t < start || dismissed) return Overlay.None
        if (hasNext) return Overlay.UpNext
        val credits = markers.creditsStartSeconds
        return if (credits != null && credits > 0) Overlay.SkipCredits else Overlay.None
    }
}

/** Which trickplay thumbnail shows a playback time: the sheet, and the tile's column and row in it. */
data class TrickplayTile(val sheet: String, val column: Int, val row: Int)

object Trickplay {
    /** Thumbnail n shows time n · intervalSeconds (shifted by timeOffsetSeconds when the manifest has one). Pure. */
    fun tileAt(manifest: TrickplayManifest, positionSeconds: Double): TrickplayTile? {
        if (manifest.sheets.isEmpty() || manifest.intervalSeconds <= 0 || manifest.columns <= 0 || manifest.rows <= 0) return null
        val perSheet = manifest.columns * manifest.rows
        val last = manifest.sheets.size * perSheet - 1
        val raw = floor((maxOf(0.0, positionSeconds) + (manifest.timeOffsetSeconds ?: 0.0)) / manifest.intervalSeconds).toLong()
        val n = raw.coerceIn(0, last.toLong()).toInt()
        val within = n % perSheet
        return TrickplayTile(manifest.sheets[n / perSheet], within % manifest.columns, within / manifest.columns)
    }
}

/** One choice of a track menu; `id` null means Off (subtitles) or Auto (quality). */
data class MenuOption(val id: String?, val label: String, val selected: Boolean, val hint: String? = null)

/** The player's Speed menu (the desktop's player speed list). Pure: unit-tested. */
object SpeedMenu {
    val SPEEDS = listOf(0.5f, 0.75f, 1f, 1.25f, 1.5f, 2f)

    fun label(speed: Float): String = if (speed == 1f) "Normal" else (if (speed % 1f == 0f) "${speed.toInt()}" else "$speed") + "\u00D7"

    /** The options, the current one selected (an unknown speed selects nothing). */
    fun options(current: Float): List<MenuOption> = SPEEDS.map { MenuOption(it.toString(), label(it), it == current) }

    /** The speed an option stands for (Normal for anything unreadable). */
    fun parse(id: String?): Float = id?.toFloatOrNull()?.takeIf { it in SPEEDS } ?: 1f
}

/** The player's Audio, Subtitles and Quality menus. Pure: unit-tested. */
object TrackMenus {

    /**
     * Off, then the session's subtitles as the desktop lists them (ui/panels.js): its text tracks (each a WebVTT, or read
     * from the file itself on Direct Play) and its image tracks (PGS …). "Burned in" beside an image track only where the
     * server burns it into the video when chosen ([burnsIn]: a repackaged stream; on Direct Play a track inside the file
     * is the player's own). [fromFile]: a track the player reads from the file, listed even without a WebVTT. A track's
     * name is its label, else its language's name; a forced one says so.
     */
    fun subtitleOptions(
        tracks: List<SessionSubtitleTrack>,
        selectedId: String?,
        burnsIn: (SessionSubtitleTrack) -> Boolean = { it.imageBased },
        fromFile: (SessionSubtitleTrack) -> Boolean = { false },
        languageName: (String) -> String = { it },
    ): List<MenuOption> {
        val listed = tracks.filter { it.imageBased || it.url != null || fromFile(it) }
        return listOf(MenuOption(null, "Off", selectedId == null)) +
            listed.map { track ->
                val name = track.label.ifBlank { track.language?.takeIf { it.isNotBlank() }?.let(languageName)?.takeIf { it.isNotBlank() } ?: "Subtitles" }
                MenuOption(
                    track.id,
                    if (track.forced && !name.contains("forced", ignoreCase = true)) "$name (Forced)" else name,
                    track.id == selectedId,
                    hint = if (burnsIn(track)) "Burned in" else null,
                )
            }
    }

    /** An audio track's label: the server's rendition name, else language and layout, else "Track n". */
    fun audioLabel(label: String?, language: String?, channels: Int, ordinal: Int, languageName: (String) -> String): String {
        label?.takeIf { it.isNotBlank() }?.let { return it }
        val lang = language?.takeIf { it.isNotBlank() && it != "und" }?.let(languageName)?.takeIf { it.isNotBlank() }
        val layout = when (channels) {
            1 -> "Mono"
            2 -> "Stereo"
            6 -> "5.1"
            8 -> "7.1"
            else -> null
        }
        return listOfNotNull(lang, layout).joinToString(" · ").ifBlank { "Track $ordinal" }
    }


    /**
     * The player's video track for a server variant: the same height, then the closest bitrate. [formats] are the HLS
     * variants as the player lists them (height, bitrate); null when none matches.
     */
    fun matchVariant(variant: SessionVariant, formats: List<Pair<Int, Int>>): Int? {
        if (formats.isEmpty()) return null
        val sameHeight = formats.indices.filter { formats[it].first == variant.height }
        val pool = sameHeight.ifEmpty { return null }
        return pool.minByOrNull { abs(formats[it].second.toLong() - variant.bitrate) }
    }
}

/** What a failed media load does: retry after a delay, fail at once, or follow ExoPlayer's default. */
sealed interface LoadRetry {
    data class After(val delayMs: Long) : LoadRetry
    data object Fail : LoadRetry
    data object Default : LoadRetry

    companion object {
        /**
         * The server answers `503 capacity` + Retry-After while a segment is being made (never 404/410 while the session
         * lives): retry on the same variant after its hint, 1–10 s. 401/403/404/410/422 are final. Pure.
         */
        fun decide(responseCode: Int, headers: Map<String?, List<String>?>): LoadRetry = when (responseCode) {
            503 -> After(retryAfterSeconds(headers).coerceIn(1, 10) * 1000L)
            401, 403, 404, 410, 422 -> Fail
            else -> Default
        }

        private fun retryAfterSeconds(headers: Map<String?, List<String>?>): Long {
            for ((name, values) in headers) {
                if (name != null && name.equals("Retry-After", ignoreCase = true)) return values?.firstOrNull()?.trim()?.toLongOrNull() ?: 1L
            }
            return 1L
        }
    }
}

/** Retrying a session create the server answered `503 capacity` (encoders busy, a file being read): its hint, a few times. */
object CreateRetry {
    const val MAX_ATTEMPTS = 6

    /** The wait before attempt [attempt] + 1, or null to give up and show the error. Pure. */
    fun delayMs(error: ApiException, attempt: Int): Long? {
        if (error.status != 503 || error.code != "capacity" || attempt >= MAX_ATTEMPTS) return null
        return (error.retryAfterSeconds ?: 2).coerceIn(1, 15) * 1000L
    }

    /** Runs [create], waiting out `503 capacity` answers by the server's hint; anything else is thrown as is. */
    suspend fun <T> run(create: suspend () -> T, onWaiting: () -> Unit = {}, wait: suspend (Long) -> Unit = { delay(it) }): T {
        var attempt = 0
        while (true) {
            try {
                return create()
            } catch (error: ApiException) {
                attempt++
                val ms = delayMs(error, attempt) ?: throw error
                onWaiting()
                wait(ms)
            }
        }
    }
}

/**
 * The one layer the player shows over the picture (the desktop's chrome.js): before the first frame only the start-up
 * loader (no controls, no paused glyph: the desktop draws its bottom bar and paused glyph only after the first frame);
 * while the picture waits after that, the waiting ring and its lines (and their offers); otherwise the controls when
 * they are wanted, or nothing. Two layers never render together.
 */
object PlayerLayers {
    enum class Layer { Starting, Waiting, Controls, None }

    fun layer(firstFrame: Boolean, waiting: Boolean, controlsWanted: Boolean, error: Boolean): Layer = when {
        error -> Layer.None
        !firstFrame -> Layer.Starting
        controlsWanted -> Layer.Controls
        waiting -> Layer.Waiting
        else -> Layer.None
    }

    /** The paused glyph in the middle: with the controls, after the first frame, never over a buffering ring. */
    fun pausedGlyph(layer: Layer, playWhenReady: Boolean, buffering: Boolean): Boolean = layer == Layer.Controls && !playWhenReady && !buffering

    /**
     * Before the first frame a key only asks for the controls to come with it: Select and the arrows are taken; Back is
     * never taken (it leaves the player), nor is anything else.
     */
    fun startingTakes(key: androidx.compose.ui.input.key.Key): Boolean = key in STARTING_KEYS

    private val STARTING_KEYS = setOf(
        androidx.compose.ui.input.key.Key.DirectionCenter, androidx.compose.ui.input.key.Key.Enter, androidx.compose.ui.input.key.Key.NumPadEnter,
        androidx.compose.ui.input.key.Key.DirectionLeft, androidx.compose.ui.input.key.Key.DirectionRight,
        androidx.compose.ui.input.key.Key.DirectionUp, androidx.compose.ui.input.key.Key.DirectionDown,
    )

    /**
     * One overlay owns the screen. The Up Next card shows only over plain playback: a stall (the wait line, its offers)
     * or the controls take the screen from it, and it comes back when playback runs again.
     */
    fun upNextShown(upNext: Boolean, layer: Layer, offers: Boolean): Boolean = upNext && layer == Layer.None && !offers

    /**
     * Whether Back dismisses the end of the title's card ([EndOfTitle.Overlay]): only one that shows, Up Next as
     * [upNextShown] or Skip credits offered with the controls hidden ([creditsOffered]). Armed behind the paused controls
     * it is not on screen, and Back leaves the player.
     */
    fun backDismissesEnd(overlay: EndOfTitle.Overlay, upNextShown: Boolean, creditsOffered: Boolean): Boolean = when (overlay) {
        EndOfTitle.Overlay.UpNext -> upNextShown
        EndOfTitle.Overlay.SkipCredits -> creditsOffered
        EndOfTitle.Overlay.None -> false
    }

    /** With the controls hidden, the Up Next card's buttons take Select and Left/Right (Up/Down still bring the controls). */
    fun cardTakesKeys(upNextShown: Boolean, controlsShown: Boolean): Boolean = upNextShown && !controlsShown

    /** With the controls up, a wait shows as the bare ring in the middle (player.css .player-ring--lg), no lines. */
    fun ringWithControls(layer: Layer, waiting: Boolean): Boolean = layer == Layer.Controls && waiting
}
