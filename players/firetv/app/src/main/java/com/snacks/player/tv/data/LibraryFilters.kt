package com.snacks.player.tv.data

import com.snacks.player.tv.api.Facets
import com.snacks.player.tv.api.LibrarySummary

/**
 * A grid's filters, as the desktop's filter bar sets them (components/filter-bar.js): Sort, Genre, Decade, Rating,
 * Quality (4K / HD / SD and HDR only), Watched, Library (only when more than one library holds the type), Clear; and the
 * My List page's own query. Pure: unit-tested.
 */
data class LibraryFilters(
    val sort: String = "title",
    val genre: String? = null,
    val decade: Int? = null,
    val contentRating: String? = null,
    val resolution: String? = null,
    val hdr: Boolean = false,
    val watched: String? = null,
    val libraryId: Int? = null,
) {
    /** The `GET items` filters. */
    fun query(): List<Pair<String, String>> = listOfNotNull(
        genre?.let { "genre" to it },
        decade?.let { "decade" to it.toString() },
        contentRating?.let { "contentRating" to it },
        resolution?.let { "resolution" to it },
        if (hdr) "hdr" to "true" else null,
        watched?.let { "watched" to it },
        libraryId?.let { "libraryId" to it.toString() },
    )

    val active: Boolean
        get() = genre != null || decade != null || contentRating != null || resolution != null || hdr || watched != null || libraryId != null

    /** Clear: every filter off, the sort kept (the desktop's clearFilters). */
    fun cleared(): LibraryFilters = LibraryFilters(sort = sort)
}

/** One filter control on the bar. */
enum class FilterKind(val title: String) {
    Sort("Sort by"), Genre("Genre"), Decade("Decade"), Rating("Content rating"), Quality("Quality"), Watched("Watched"), Library("Library"),
}

/** One menu row: its label, the server's count when known, whether it is the current choice, the filters it sets. */
data class FilterOption(val label: String, val count: Int?, val checked: Boolean, val next: LibraryFilters)

object LibraryChips {
    val SORTS = listOf("title" to "Title A to Z", "added" to "Recently added", "year" to "Newest", "rating" to "Top rated")
    private val WATCHED = listOf("false" to "Unwatched", "inProgress" to "In progress", "true" to "Watched")
    private val RESOLUTIONS = listOf("4K", "HD", "SD")

    fun sortLabel(sort: String): String = SORTS.firstOrNull { it.first == sort }?.second ?: SORTS.first().second

    /** The libraries the Library filter offers for a grid of [type]: those holding it; none unless more than one. */
    fun librariesFor(type: String?, libraries: List<LibrarySummary>): List<LibrarySummary> {
        val holding = libraries.filter { lib ->
            when (type) {
                "movie" -> lib.itemCounts.movie > 0
                "show" -> lib.itemCounts.show > 0
                "album" -> lib.itemCounts.album > 0
                else -> false
            }
        }
        return if (holding.size > 1) holding else emptyList()
    }

    /** The controls shown on the bar for a grid (Library only when it has a choice). */
    fun kinds(type: String?, libraries: List<LibrarySummary>): List<FilterKind> =
        FilterKind.entries.filter { it != FilterKind.Library || librariesFor(type, libraries).isNotEmpty() }

    /** A control's label: its name, or the current choice. */
    fun label(kind: FilterKind, f: LibraryFilters, libraries: List<LibrarySummary>): String = when (kind) {
        FilterKind.Sort -> sortLabel(f.sort)
        FilterKind.Genre -> f.genre ?: "Genre"
        FilterKind.Decade -> f.decade?.let { "${it}s" } ?: "Decade"
        FilterKind.Rating -> f.contentRating ?: "Rating"
        FilterKind.Quality -> listOfNotNull(f.resolution, if (f.hdr) "HDR" else null).joinToString(" · ").ifEmpty { "Quality" }
        FilterKind.Watched -> WATCHED.firstOrNull { it.first == f.watched }?.second ?: "Watched"
        FilterKind.Library -> libraries.firstOrNull { it.id == f.libraryId }?.name ?: "Library"
    }

    fun isActive(kind: FilterKind, f: LibraryFilters): Boolean = when (kind) {
        FilterKind.Sort -> false
        FilterKind.Genre -> f.genre != null
        FilterKind.Decade -> f.decade != null
        FilterKind.Rating -> f.contentRating != null
        FilterKind.Quality -> f.resolution != null || f.hdr
        FilterKind.Watched -> f.watched != null
        FilterKind.Library -> f.libraryId != null
    }

    /** A control's menu: "All …" first (except Sort), then the choices with their counts; Quality ends with HDR only. */
    fun options(kind: FilterKind, f: LibraryFilters, facets: Facets?, type: String?, libraries: List<LibrarySummary>): List<FilterOption> = when (kind) {
        FilterKind.Sort -> SORTS.map { (value, label) -> FilterOption(label, null, f.sort == value, f.copy(sort = value)) }
        FilterKind.Genre -> listOf(FilterOption("All genres", null, f.genre == null, f.copy(genre = null))) +
            facets?.genres.orEmpty().map { FilterOption(it.name, it.count, f.genre == it.name, f.copy(genre = it.name)) }
        FilterKind.Decade -> listOf(FilterOption("Any decade", null, f.decade == null, f.copy(decade = null))) +
            facets?.decades.orEmpty().sortedByDescending { it.decade }.map { FilterOption("${it.decade}s", it.count, f.decade == it.decade, f.copy(decade = it.decade)) }
        FilterKind.Rating -> listOf(FilterOption("Any rating", null, f.contentRating == null, f.copy(contentRating = null))) +
            facets?.contentRatings.orEmpty().map { FilterOption(it.rating, it.count, f.contentRating == it.rating, f.copy(contentRating = it.rating)) }
        FilterKind.Quality -> {
            val counts = facets?.resolutions.orEmpty().associate { it.name to it.count }
            listOf(FilterOption("Any quality", null, f.resolution == null, f.copy(resolution = null))) +
                RESOLUTIONS.filter { (counts[it] ?: 0) > 0 || f.resolution == it }.map { FilterOption(it, counts[it], f.resolution == it, f.copy(resolution = it)) } +
                FilterOption("HDR only", facets?.hdr, f.hdr, f.copy(hdr = !f.hdr))
        }
        FilterKind.Watched -> listOf(FilterOption("All", null, f.watched == null, f.copy(watched = null))) +
            WATCHED.map { (value, label) -> FilterOption(label, null, f.watched == value, f.copy(watched = value)) }
        FilterKind.Library -> listOf(FilterOption("All libraries", null, f.libraryId == null, f.copy(libraryId = null))) +
            librariesFor(type, libraries).map { lib ->
                val count = when (type) { "movie" -> lib.itemCounts.movie; "show" -> lib.itemCounts.show; else -> lib.itemCounts.album }
                FilterOption(lib.name, count, f.libraryId == lib.id, f.copy(libraryId = lib.id))
            }
    }

    /** My List: movies and shows on the profile's list, the latest added first (the desktop's My List page). */
    val MY_LIST_TYPE = "movie,show"
    val MY_LIST_SORT = "listAdded"
    val MY_LIST_FILTERS = listOf("inMyList" to "true")
}
