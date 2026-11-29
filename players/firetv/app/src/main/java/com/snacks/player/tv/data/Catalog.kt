package com.snacks.player.tv.data

import com.snacks.player.tv.api.HomePage
import com.snacks.player.tv.api.HomeRow
import com.snacks.player.tv.api.Item
import com.snacks.player.tv.api.ServerAddress
import kotlin.math.roundToInt

/** Artwork URLs: server-relative paths plus `?w=` from the server's fixed width list (any other width is a 400). */
object Artwork {
    val WIDTHS = intArrayOf(32, 92, 185, 342, 500, 780, 1280, 1920, 2560, 3840)

    /** The smallest allowed width that covers [px], else the largest. */
    fun snap(px: Int): Int = WIDTHS.firstOrNull { it >= px } ?: WIDTHS.last()

    /** `http://host:port/api/media/v1/artwork/<token>?w=342`, or null without a path. */
    fun url(base: String?, path: String?, px: Int): String? {
        if (base == null || path.isNullOrBlank()) return null
        val sep = if (path.contains('?')) '&' else '?'
        return ServerAddress.resolve(base, path) + sep + "w=" + snap(px)
    }
}

/** What the screens show of the catalog: which Home rows the TV renders, and the small text of a card. Pure. */
object Catalog {

    /** Video kinds this prototype plays or opens. */
    private val VIDEO_TYPES = setOf("movie", "show", "season", "episode")

    /** Home rows the TV shows: video rows only (no music `squares`), with their video cards, empty rows dropped. */
    fun videoRows(page: HomePage): List<HomeRow> = page.rows
        .filter { it.kind != "squares" }
        .map { row -> row.copy(items = row.items.filter { it.type in VIDEO_TYPES }) }
        .filter { it.items.isNotEmpty() }

    /**
     * A repeated card (`evidenceFrom`) leaves out its evidence; the first card of the same id on the page has it.
     * Returns [item] with the overview and play target filled from that first card.
     */
    fun withEvidence(item: Item, page: HomePage): Item {
        if (item.evidenceFrom == null) return item
        val first = (page.featured + page.rows.flatMap { it.items }).firstOrNull { it.id == item.id && it.evidenceFrom == null } ?: return item
        return item.copy(
            overview = item.overview ?: first.overview,
            tagline = item.tagline ?: first.tagline,
            playTarget = item.playTarget ?: first.playTarget,
            nextEpisode = item.nextEpisode ?: first.nextEpisode,
            seasonCount = item.seasonCount ?: first.seasonCount,
        )
    }

    /** `S1 · E3` (specials: season 0), or null for non-episodes. */
    fun episodeCode(season: Int?, episode: Int?): String? = when {
        season != null && episode != null -> "S$season · E$episode"
        episode != null -> "E$episode"
        else -> null
    }

    /** `2h 46m`, `48m`. */
    fun runtime(minutes: Int?): String? {
        if (minutes == null || minutes <= 0) return null
        val hours = minutes / 60
        val rest = minutes % 60
        return when {
            hours == 0 -> "${rest}m"
            rest == 0 -> "${hours}h"
            else -> "${hours}h ${rest}m"
        }
    }

    /** The meta line under a title: year · rating · runtime (or seasons) · the strongest badge. Episode codes are the caller's. */
    fun metaLine(item: Item): String {
        val parts = mutableListOf<String>()
        item.year?.let { parts += it.toString() }
        item.contentRating?.takeIf { it.isNotBlank() }?.let(parts::add)
        when {
            // A show's runtimeMinutes is an episode's: it says seasons, or nothing.
            item.type == "show" -> item.seasonCount?.let { parts += if (it == 1) "1 season" else "$it seasons" }
            else -> runtime(item.runtimeMinutes ?: item.durationSeconds?.let { (it / 60).roundToInt() })?.let(parts::add)
        }
        item.badges.firstOrNull { it == "4K" || it.startsWith("HDR") || it == "DV" }?.let(parts::add)
        return parts.joinToString("  ·  ")
    }

    /** The card's progress (0–1) for an item in progress, else null. */
    /**
     * The detail header's facts (detail-model.js headerModel): up to two genres, the year, the runtime (a show: its
     * seasons), then the rating badge, the community rating and the quality badges. Pure: unit-tested.
     */
    data class Facts(val text: List<String>, val rating: String?, val stars: String?, val badges: List<String>)

    fun facts(item: Item): Facts {
        val text = mutableListOf<String>()
        text += item.genres.take(2)
        item.year?.let { text += it.toString() }
        when {
            item.type == "show" -> item.seasonCount?.let { text += if (it == 1) "1 season" else "$it seasons" }
            else -> runtime(item.runtimeMinutes ?: item.durationSeconds?.let { (it / 60).toInt() })?.let(text::add)
        }
        val stars = item.communityRating?.takeIf { it > 0 }?.let { String.format(java.util.Locale.ROOT, "%.1f", it) }
        val badges = item.badges.filter { it in setOf("4K", "HD", "SD", "DV", "HDR10+", "HDR10", "HLG", "Atmos", "7.1", "5.1") }.distinct().take(2)
        return Facts(text, item.contentRating?.takeIf { it.isNotBlank() }, stars, badges)
    }

    /**
     * "Less than a minute left · ends 9:19 PM" / "1h 12m left · ends 11:20 PM" for a title in progress (statusLine), or null.
     * [endsAt] formats the clock time the remaining runtime ends at.
     */
    fun leftLine(item: Item, nowMs: Long, endsAt: (Long) -> String): String? {
        if (progress(item) == null) return null
        val duration = item.userState.durationSeconds ?: item.durationSeconds ?: return null
        val left = (duration - item.userState.positionSeconds).coerceAtLeast(0.0)
        val minutes = (left / 60).toInt()
        val text = when {
            minutes < 1 -> "Less than a minute left"
            minutes < 60 -> "${minutes}m left"
            else -> "${minutes / 60}h ${minutes % 60}m left".replace(" 0m", "")
        }
        return "$text · ends ${endsAt(nowMs + (left * 1000).toLong())}"
    }

    /**
     * A show's status line (detail-model.js statusLine): the next episode under way "S1 E3 · 12m left · ends 10:42 PM",
     * new episodes "2 new episodes", once started "Next episode · S1 E2 · Half Loop", every episode watched "You're all
     * caught up"; else null.
     */
    fun showStatus(show: Item, nowMs: Long, endsAt: (Long) -> String): String? {
        if (show.type != "show") return null
        val next = show.nextEpisode
        val code = next?.let { episodeCode(it.parentIndex, it.index) }
        if (next != null && next.userState.positionSeconds > 0 && !next.userState.completed) {
            val duration = next.userState.durationSeconds ?: next.durationSeconds
            if (duration != null && duration > 0) {
                val left = (duration - next.userState.positionSeconds).coerceAtLeast(0.0)
                val minutes = (left / 60).toInt()
                val text = when {
                    minutes < 1 -> "Less than a minute left"
                    minutes < 60 -> "$minutes min left"
                    else -> "${minutes / 60}h ${minutes % 60}m left".replace(" 0m", "")
                }
                return listOfNotNull(code, text, "ends ${endsAt(nowMs + (left * 1000).toLong())}").joinToString(" · ")
            }
        }
        val fresh = show.userState.newLeafCount
        if (fresh != null && fresh > 0) return if (fresh == 1) "New episode" else "$fresh new episodes"
        if (next != null && (show.userState.watchedLeafCount ?: 0) > 0) return listOfNotNull("Next episode", code, next.title.ifBlank { null }).joinToString(" · ")
        // Every episode watched: said once, as the status line (the page offers to play it again from the first).
        if (next == null && (show.userState.watchedLeafCount ?: 0) > 0) return "You're all caught up"
        return null
    }

    fun progress(item: Item): Float? {
        val position = item.userState.positionSeconds
        val duration = item.userState.durationSeconds ?: item.durationSeconds ?: return null
        if (position <= 0 || duration <= 0 || item.userState.completed) return null
        return (position / duration).toFloat().coerceIn(0f, 1f)
    }

    /** The title a card shows: an episode's show (with its code), else its own title. */
    fun cardTitle(item: Item): String = when (item.type) {
        "episode" -> item.grandparent?.title ?: item.title
        else -> item.title
    }

    /** The second line of a Continue card: `S1 · E3  Title` for episodes. */
    /**
     * A card's meta line: a show's year and episode count, an album's artist and year, a season's episode count, a
     * track's artist, an episode's show and code, otherwise the year. Null when empty.
     */
    fun gridSubtitle(item: Item): String? {
        fun episodes(n: Int?) = n?.takeIf { it > 0 }?.let { "$it episode${if (it == 1) "" else "s"}" }
        val parts = when (item.type) {
            // An episode's card already shows its name: the line names its show and where it sits.
            "episode" -> listOfNotNull(item.grandparent?.title ?: item.show?.title, episodeCode(item.parentIndex, item.index))
            "season" -> listOfNotNull(episodes(item.userState.leafCount))
            "track" -> listOfNotNull(item.artistName ?: item.grandparent?.title)
            "album" -> listOfNotNull(item.parent?.title ?: item.artistName ?: item.artist?.title, item.year?.toString())
            "artist" -> emptyList()
            "show" -> listOfNotNull(item.year?.toString(), episodes(item.userState.leafCount))
            else -> listOfNotNull(item.year?.toString())
        }
        return parts.filter { it.isNotBlank() }.joinToString(" · ").ifBlank { null }
    }

    /** The time left on a Home tile (home.css:600-610): "<1m left", "32m left", "1h 5m left"; null when not started. */
    fun timeLeft(item: Item): String? {
        val duration = item.userState.durationSeconds ?: item.durationSeconds ?: return null
        val position = item.userState.positionSeconds
        if (position <= 0 || duration <= 0) return null
        val minutes = ((duration - position) / 60).toInt()
        return when {
            minutes < 1 -> "<1m left"
            minutes < 60 -> "${minutes}m left"
            else -> "${minutes / 60}h ${minutes % 60}m left"
        }
    }

    fun cardSubtitle(item: Item): String? = when (item.type) {
        "episode" -> listOfNotNull(episodeCode(item.parentIndex, item.index), item.title).joinToString(" · ")
        else -> null
    }
}
