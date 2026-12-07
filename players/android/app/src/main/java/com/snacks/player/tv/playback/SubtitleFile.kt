package com.snacks.player.tv.playback

import androidx.annotation.OptIn
import androidx.media3.common.util.UnstableApi
import androidx.media3.extractor.text.CuesWithTiming
import androidx.media3.extractor.text.SubtitleParser
import androidx.media3.extractor.text.webvtt.WebvttParser

/**
 * A text subtitle the app draws itself, as the desktop does (subtitles.js, vtt.js): the WebVTT the server converts for
 * the chosen track, its cue times on the playback's time (the server shifts them). The player never gets a text track,
 * so a WebVTT that is slow to come (a first conversion reads the whole file) never holds or stops the video.
 */
class CueIndex private constructor(private val groups: List<CuesWithTiming>) {

    /** How many timed cue groups the file has. */
    val size: Int get() = groups.size

    /** The cue texts showing at [positionMs] on the playback's time, in the file's order. */
    fun at(positionMs: Long): List<CharSequence> {
        val us = positionMs * 1000
        return groups.filter { us >= it.startTimeUs && us < it.endTimeUs }
            .flatMap { group -> group.cues.mapNotNull { cue -> cue.text?.takeIf { text -> text.isNotBlank() } } }
    }

    companion object {
        /** A WebVTT file's cues (Media3's own WebVTT parser: the same text and italics the player's captions had). */
        @OptIn(UnstableApi::class)
        fun parse(bytes: ByteArray): CueIndex {
            val groups = ArrayList<CuesWithTiming>()
            WebvttParser().parse(bytes, 0, bytes.size, SubtitleParser.OutputOptions.allCues()) { groups += it }
            return CueIndex(groups.filter { it.durationUs > 0 }.sortedBy { it.startTimeUs })
        }
    }
}

/** A subtitle cue on screen: words (drawn in the viewer's subtitle style), or a picture from the file (a PGS bitmap). */
sealed interface ShownCue {
    data class Words(val text: CharSequence) : ShownCue

    /**
     * A bitmap cue as the file places it, in fractions of the video's picture: its left and top edges, its width, and its
     * height (null: from the bitmap's own shape).
     */
    class Picture(val bitmap: android.graphics.Bitmap, val left: Float, val top: Float, val width: Float, val height: Float?) : ShownCue

    companion object {
        /** A Media3 cue as shown: its bitmap where the file puts it, else its words; null when it has neither. */
        @OptIn(UnstableApi::class)
        fun of(cue: androidx.media3.common.text.Cue): ShownCue? {
            val bitmap = cue.bitmap
            if (bitmap == null) return cue.text?.takeIf { it.isNotBlank() }?.let(::Words)
            val unset = androidx.media3.common.text.Cue.DIMEN_UNSET
            val width = cue.size.takeIf { it != unset } ?: return null
            val position = cue.position.takeIf { it != unset } ?: 0.5f
            val left = when (cue.positionAnchor) {
                androidx.media3.common.text.Cue.ANCHOR_TYPE_MIDDLE -> position - width / 2
                androidx.media3.common.text.Cue.ANCHOR_TYPE_END -> position - width
                else -> position
            }
            val height = cue.bitmapHeight.takeIf { it != unset }
            val line = cue.line.takeIf { it != unset && cue.lineType == androidx.media3.common.text.Cue.LINE_TYPE_FRACTION } ?: (1f - (height ?: 0.1f))
            val top = when (cue.lineAnchor) {
                androidx.media3.common.text.Cue.ANCHOR_TYPE_MIDDLE -> line - (height ?: 0f) / 2
                androidx.media3.common.text.Cue.ANCHOR_TYPE_END -> line - (height ?: 0f)
                else -> line
            }
            return Picture(bitmap, left, top, width, height)
        }
    }
}

/** What follows a failed fetch of the chosen WebVTT (the desktop's #applySubtitle). */
sealed interface SubtitleFetchAfter {
    /** Ask again after [delayMs]: the server is still converting it (503), or the connection was cut. */
    data class Retry(val delayMs: Long) : SubtitleFetchAfter

    /** The server can't convert this track (404): "These subtitles can't be shown.", subtitles Off. */
    data object CantShow : SubtitleFetchAfter

    /** Anything else, or out of tries: the subtitle notice, subtitles Off. */
    data object Failed : SubtitleFetchAfter

    companion object {
        /** Tries after the first, as the desktop's (attempt < 5). */
        const val RETRIES = 5

        /**
         * After a failed fetch: [status] the HTTP status (null: no answer, a cut or refused connection), [retryAfterSeconds]
         * the server's hint, [attempt] how many retries were made before this one. A 503 waits its Retry-After clamped to
         * 1–10 s (2 s without one, or with 0), as the desktop. A cut connection is tried again the same way (2 s): the desktop shows
         * its notice at once. Pure.
         */
        fun decide(status: Int?, retryAfterSeconds: Long?, attempt: Int): SubtitleFetchAfter = when {
            status == 404 -> CantShow
            (status == 503 || status == null) && attempt < RETRIES -> Retry((retryAfterSeconds?.takeIf { it > 0 } ?: 2L).coerceIn(1L, 10L) * 1000L)
            else -> Failed
        }
    }
}
