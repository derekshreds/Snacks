package com.snacks.player.tv.playback

import com.snacks.player.tv.api.PlaybackSession
import com.snacks.player.tv.api.SessionVariant
import kotlin.math.floor
import kotlin.math.roundToInt

/**
 * The Player API's quality rules, ported from the desktop player (renderer/js/player/quality.js). Every picture is grouped
 * by its ladder class (480/720/1080/2160, and 4320 above that): the height of the smallest standard 16:9 box (854×480,
 * 1280×720, 1920×1080, 3840×2160) that holds its displayed size; from the 1080 box up a picture of the box's height that
 * is wider still belongs to it. Transcoded rungs never exceed the 1080 box. Pure: unit-tested.
 */
object QualityLadder {
    val LADDER = listOf(2160, 1080, 720, 480)
    private val BOXES = listOf(480 to 854, 720 to 1280, 1080 to 1920, 2160 to 3840)
    const val TOP_RUNG_CLASS = 1080
    const val ABOVE_TOP_BOX = 4320
    private const val SLACK = 1.01
    const val ORIGINAL = "orig"

    fun isOriginal(variant: SessionVariant?): Boolean = variant?.id == ORIGINAL

    private fun isHeight(value: String?): Boolean = value != null && LADDER.any { it.toString() == value }

    /** The class of a width × height picture (width unknown: 16:9), or null without a height. */
    fun classOfSize(width: Int, height: Int): Int? {
        if (height <= 0) return null
        val w = if (width > 0) width else (height * 16.0 / 9).roundToInt()
        for ((boxHeight, boxWidth) in BOXES) {
            if (height <= boxHeight + 1 && (w <= boxWidth * SLACK || boxHeight >= TOP_RUNG_CLASS)) return boxHeight
        }
        return ABOVE_TOP_BOX
    }

    /** A variant's class: a rung's server `quality` when it sends a ladder height, else the box rule on its height. */
    fun variantClass(variant: SessionVariant?, aspect: Double = 16.0 / 9): Int? {
        if (variant == null) return null
        if (!isOriginal(variant) && isHeight(variant.quality)) return variant.quality.toInt()
        if (variant.height <= 0) return null
        return classOfSize((variant.height * aspect).roundToInt(), variant.height)
    }

    /** The source's class: [sourceHeight] when known (the picture playing as it is), else the Original's, else the best listed. */
    fun sourceClass(variants: List<SessionVariant>, aspect: Double = 16.0 / 9, sourceHeight: Int? = null): Int {
        val original = variants.firstOrNull(::isOriginal)
        val height = sourceHeight?.takeIf { it > 0 } ?: original?.height?.takeIf { it > 0 } ?: 0
        if (height <= 0) return variants.maxOfOrNull { variantClass(it, aspect) ?: 0 } ?: 0
        return classOfSize((height * aspect).roundToInt(), height) ?: 0
    }

    /** Lower classes the server makes on request: below the source's, up to the 1080 box, not listed yet. Best first. */
    fun requestableRungs(variants: List<SessionVariant>, sourceClass: Int, aspect: Double = 16.0 / 9): List<Int> {
        val listed = variants.filterNot(::isOriginal).mapNotNull { variantClass(it, aspect) }.toSet()
        return LADDER.filter { it < sourceClass && it <= TOP_RUNG_CLASS && it !in listed }
    }

    /** "4K" for 2160, "8K" above it, else "1080p". */
    fun classLabel(rungClass: Int): String = when {
        rungClass >= ABOVE_TOP_BOX -> "8K"
        rungClass >= 2160 -> "4K"
        else -> "${rungClass}p"
    }

    /** "1.2 Mb/s" / "850 kb/s" for the cap row. */
    fun capLabel(bitsPerSecond: Long): String =
        if (bitsPerSecond >= 1_000_000) "${(bitsPerSecond / 100_000.0).roundToInt() / 10.0} Mb/s".replace(".0 ", " ")
        else "${maxOf(1L, (bitsPerSecond / 1000.0).roundToInt().toLong())} kb/s"
}

/** What choosing a row of the Quality menu does. */
sealed interface QualityAction {
    /** Let the player adapt (HLS) or step down by itself on a slow link (Direct Play). */
    data object Auto : QualityAction
    /** Hold the file as it is (Direct Play): no automatic step down. */
    data object KeepOriginal : QualityAction
    /** Lock the player to a listed rung (a client-side level lock). */
    data class Lock(val variantId: String) : QualityAction
    /** Ask the server for another quality: `PATCH {quality}` ("auto", "original" or a class height). */
    data class Patch(val quality: String) : QualityAction
    /** Lift the slow-link bitrate cap: `PATCH {maxBitrate: null}`. */
    data object Uncap : QualityAction
}

data class QualityRow(val key: String, val label: String, val hint: String?, val checked: Boolean, val action: QualityAction?)

/** The viewer's quality: Auto or a held choice, the quality the session was created or patched with, a slow-link cap. */
data class QualityChoice(val auto: Boolean = true, val locked: String? = null, val requested: String = "auto", val cap: Long? = null)

/** The Quality menu and its button label (the desktop's qualityMenu, plus Auto on Direct Play). Pure: unit-tested. */
object QualityMenu {
    /**
     * The rows, best first. Direct Play: Auto (the file as it is, stepping down by itself on a slow link), Original (held),
     * then the lower classes the server can make (PATCH). HLS: Auto, the Original when not listed (PATCH), the listed rungs
     * (locks), then the lower classes not listed (PATCH). A slow-link cap comes first, and choosing it lifts it.
     */
    fun rows(session: PlaybackSession?, choice: QualityChoice, playingVariant: String?, aspect: Double = 16.0 / 9, sourceHeight: Int? = null): List<QualityRow> {
        val variants = session?.variants.orEmpty()
        val sourceClass = QualityLadder.sourceClass(variants, aspect, sourceHeight)
        val requested = choice.requested.toIntOrNull()
        val capped = requested != null && requested < sourceClass
        val rows = mutableListOf<QualityRow>()
        val cap = choice.cap
        if (cap != null && cap > 0) {
            rows += QualityRow("q-cap", "Limited to ${QualityLadder.capLabel(cap)}", "For your connection · Select to remove", false, QualityAction.Uncap)
        }
        if (session?.method == "directPlay") {
            rows += QualityRow("q-auto", "Auto · Direct Play", null, choice.auto && !capped, if (capped) QualityAction.Patch("auto") else QualityAction.Auto)
            rows += QualityRow("q-orig", variants.firstOrNull(QualityLadder::isOriginal)?.label?.ifBlank { null } ?: "Original", "The file as it is", !choice.auto, QualityAction.KeepOriginal)
        } else {
            val hint = when {
                capped -> "Restarts the stream"
                variants.size <= 1 -> if (variants.any(QualityLadder::isOriginal)) "Original only" else "One quality only"
                else -> null
            }
            rows += QualityRow("q-auto", autoLabel(variants, playingVariant, aspect), hint, choice.auto && !capped, if (capped) QualityAction.Patch("auto") else QualityAction.Auto)
            if (variants.none(QualityLadder::isOriginal)) {
                rows += QualityRow("q-original", "Original", "Restarts the stream", false, QualityAction.Patch("original"))
            }
            for (variant in options(variants, aspect)) {
                val rungClass = QualityLadder.variantClass(variant, aspect)
                val label = if (QualityLadder.isOriginal(variant)) variant.label.ifBlank { "Original" } else rungClass?.let(QualityLadder::classLabel) ?: variant.label
                rows += QualityRow("q-${variant.id}", label, null, !choice.auto && choice.locked == variant.id, QualityAction.Lock(variant.id))
            }
        }
        for (height in QualityLadder.requestableRungs(variants, sourceClass, aspect)) {
            rows += QualityRow("q-get-$height", QualityLadder.classLabel(height), "Transcoded", false, QualityAction.Patch(height.toString()))
        }
        return rows
    }

    /** The listed variants, the Original first, then by class (best first). */
    fun options(variants: List<SessionVariant>, aspect: Double = 16.0 / 9): List<SessionVariant> =
        variants.sortedWith(
            compareByDescending<SessionVariant> { QualityLadder.isOriginal(it) }
                .thenByDescending { QualityLadder.variantClass(it, aspect) ?: 0 }
                .thenByDescending { it.height }
                .thenByDescending { it.bitrate },
        )

    /** "Auto · 720p" (the rung playing), else "Auto". */
    fun autoLabel(variants: List<SessionVariant>, playingVariant: String?, aspect: Double = 16.0 / 9): String {
        val playing = variants.firstOrNull { it.id == playingVariant } ?: return "Auto"
        val label = if (QualityLadder.isOriginal(playing)) "Original" else QualityLadder.variantClass(playing, aspect)?.let(QualityLadder::classLabel)
        return if (label == null) "Auto" else "Auto · $label"
    }

    /**
     * What is playing, for the Quality button: "Auto · 1080p · Direct Play", "Auto · 4K HDR10 · Direct Play", "Auto · 720p ·
     * Transcode", "1080p · Transcode" when held. The class is the picture playing ([width] × [height]; before the first
     * frame, the variant's); the Original over HLS is Direct Stream.
     */
    fun label(method: String, choice: QualityChoice, playing: SessionVariant?, width: Int, height: Int, aspect: Double = 16.0 / 9): String {
        val rungClass = (if (height > 0) QualityLadder.classOfSize(width, height) else null) ?: QualityLadder.variantClass(playing, aspect)
        val picture = listOfNotNull(rungClass?.let(QualityLadder::classLabel), playing?.hdr?.takeIf { it.isNotBlank() }?.let(::hdrLabel)).joinToString(" ").ifBlank { null }
        val how = when {
            method == "directPlay" -> "Direct Play"
            QualityLadder.isOriginal(playing) || method == "directStream" -> "Direct Stream"
            method.isBlank() -> null
            else -> "Transcode"
        }
        return listOfNotNull("Auto".takeIf { choice.auto }, picture, how).joinToString(" · ").ifBlank { "Quality" }
    }

    private fun hdrLabel(hdr: String): String = when (hdr.lowercase()) {
        "hdr10" -> "HDR10"
        "hdr10plus", "hdr10+" -> "HDR10+"
        "hlg" -> "HLG"
        "dolbyvision", "dovi", "dv" -> "Dolby Vision"
        else -> hdr.uppercase()
    }

    /** The listed variant the player's picture is ([height], then the closest [bitrate]); null when none matches. */
    fun playingVariant(variants: List<SessionVariant>, height: Int, bitrate: Int): String? {
        if (height <= 0) return null
        val same = variants.filter { it.height == height }
        return same.minByOrNull { kotlin.math.abs(it.bitrate - bitrate.toLong()) }?.id
    }
}

/** After a PATCH: whether the player must load the answer afresh (session.js needsReload). Pure. */
object SessionChange {
    fun needsReload(before: PlaybackSession?, after: PlaybackSession?): Boolean {
        if (before == null || after == null) return true
        if (before.playbackUrl != after.playbackUrl || before.method != after.method || before.sessionId != after.sessionId) return true
        if (before.variants.map { it.id } != after.variants.map { it.id }) return true
        if (before.audioTracks.firstOrNull { it.selected }?.index != after.audioTracks.firstOrNull { it.selected }?.index) return true
        // Burn-in (image subtitles) changes the video itself.
        fun burned(session: PlaybackSession) = session.subtitleTracks.firstOrNull { it.selected && it.imageBased }?.id
        return burned(before) != burned(after)
    }
}

/**
 * A link slower than a single-variant video (stall-model.js). Direct Play has no lower rung the player can step to: when
 * the picture keeps waiting for the network (waits not caused by a start, a seek or a 503: at least [WAITS] such waits of
 * a second or more, or [WAIT_MS] of waiting, within [WINDOW_MS]) and the measured throughput is below [SLOW_MARGIN] × the
 * file's bitrate, the player asks the server once per title for a bitrate cap: `PATCH {maxBitrate: cap(throughput)}`.
 */
class StallModel(private val windowMs: Long = WINDOW_MS, private val waits: Int = WAITS, private val waitMs: Long = WAIT_MS, private val minWaitMs: Long = MIN_WAIT_MS) {
    private val counted = ArrayDeque<LongArray>()
    private var start: Long? = null
    private var excused = false

    /** The picture started waiting; [isExcused] when a start, a seek or a 503 explains it. */
    fun waitStart(now: Long, isExcused: Boolean) {
        if (start != null) return
        start = now
        excused = isExcused
    }

    /** A seek or a 503 during the wait: it does not count. */
    fun excuse() {
        if (start != null) excused = true
    }

    /** The picture plays again. */
    fun waitEnd(now: Long) {
        val began = start ?: return
        if (!excused) counted.addLast(longArrayOf(began, now))
        start = null
        excused = false
    }

    /** Whether the waits within the window add up to a stall. */
    fun stalled(now: Long): Boolean {
        while (counted.isNotEmpty() && counted.first()[1] < now - windowMs) counted.removeFirst()
        val ongoing = start?.takeIf { !excused }?.let { now - it } ?: 0L
        val rebuffers = counted.count { it[1] - it[0] >= minWaitMs } + (if (ongoing >= minWaitMs) 1 else 0)
        val total = counted.sumOf { it[1] - maxOf(it[0], now - windowMs) } + ongoing
        return rebuffers >= waits || total >= waitMs
    }

    companion object {
        const val WINDOW_MS = 60_000L
        const val WAITS = 2
        const val WAIT_MS = 6_000L
        const val MIN_WAIT_MS = 1_000L
        const val SLOW_MARGIN = 1.1
        const val CAP_SHARE = 0.8
        const val MIN_CAP_BPS = 64_000L

        /** Whether [throughput] (bit/s) can't carry a picture of [bitrate] (bit/s). */
        fun slowLink(throughput: Long, bitrate: Long): Boolean = throughput > 0 && bitrate > 0 && throughput < SLOW_MARGIN * bitrate

        /** The maxBitrate to ask for: [CAP_SHARE] of the throughput. */
        fun cap(throughput: Long): Long = maxOf(MIN_CAP_BPS, floor(CAP_SHARE * throughput).toLong())
    }
}

/** Direct Play that this TV turned out not to decode: the session is made again with Direct Play off (device-profile.js). */
object DirectPlayFallback {
    /** Media3 error codes of a picture or sound this TV can't decode or a container it can't read. */
    fun isDecodeFailure(errorCode: Int): Boolean = errorCode in 4001..4005 || errorCode == 3003 || errorCode == 3004 || errorCode == 5001

    /**
     * A decode failure of the Dolby Vision decoder itself ([failedSampleMime]: the renderer's format): the title comes again
     * without Dolby Vision in the profile, so the server sends its base layer (HDR10/HLG) instead.
     */
    fun isDolbyVisionFailure(errorCode: Int, failedSampleMime: String?): Boolean =
        isDecodeFailure(errorCode) && failedSampleMime == "video/dolby-vision"
}
