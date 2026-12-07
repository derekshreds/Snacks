package com.snacks.player.tv

import com.snacks.player.tv.api.AccessTokens
import com.snacks.player.tv.api.DecadeFacet
import com.snacks.player.tv.api.Facets
import com.snacks.player.tv.api.GenreFacet
import com.snacks.player.tv.api.HttpCore
import com.snacks.player.tv.api.LibraryCounts
import com.snacks.player.tv.api.LibrarySummary
import com.snacks.player.tv.api.MediaApi
import com.snacks.player.tv.api.RatingFacet
import com.snacks.player.tv.api.ResolutionFacet
import com.snacks.player.tv.api.newHttpClient
import com.snacks.player.tv.data.FilterKind
import com.snacks.player.tv.data.LibraryChips
import com.snacks.player.tv.data.LibraryFilters
import kotlinx.coroutines.runBlocking
import okhttp3.mockwebserver.MockResponse
import okhttp3.mockwebserver.MockWebServer
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

/** The grids' filter menus (the desktop's filter bar) and the My List page, as the requests the server sees. */
class LibraryFiltersTest {
    private val facets = Facets(
        genres = listOf(GenreFacet("Drama", 9), GenreFacet("Comedy", 4)),
        decades = listOf(DecadeFacet(2010, 5), DecadeFacet(2020, 7)),
        contentRatings = listOf(RatingFacet("PG-13", 6)),
        resolutions = listOf(ResolutionFacet("4K", 3), ResolutionFacet("HD", 20)),
        hdr = 2,
    )
    private val libraries = listOf(
        LibrarySummary(1, "Movies & Shows", "video", LibraryCounts(movie = 20, show = 12)),
        LibrarySummary(2, "Playback Matrix", "video", LibraryCounts(movie = 18)),
        LibrarySummary(3, "Music", "music", LibraryCounts(album = 9)),
    )

    @Test
    fun aMenuListsAllThenTheChoicesWithCountsAndChecksTheCurrentOne() {
        val genre = LibraryChips.options(FilterKind.Genre, LibraryFilters(), facets, "movie", libraries)
        assertEquals(listOf("All genres", "Drama", "Comedy"), genre.map { it.label })
        assertEquals(listOf(null, 9, 4), genre.map { it.count })
        assertTrue(genre.first().checked)
        val picked = genre[1].next
        assertEquals("Drama", picked.genre)
        assertEquals("Drama", LibraryChips.label(FilterKind.Genre, picked, libraries))
        assertTrue(LibraryChips.options(FilterKind.Genre, picked, facets, "movie", libraries)[1].checked)
        assertEquals("decades newest first", listOf("Any decade", "2020s", "2010s"), LibraryChips.options(FilterKind.Decade, picked, facets, "movie", libraries).map { it.label })
    }

    @Test
    fun qualityOffersTheResolutionsTheLibraryHasAndHdrOnly() {
        val quality = LibraryChips.options(FilterKind.Quality, LibraryFilters(), facets, "movie", libraries)
        assertEquals(listOf("Any quality", "4K", "HD", "HDR only"), quality.map { it.label })
        val hdr = quality.last().next
        assertTrue(hdr.hdr)
        assertEquals("HDR", LibraryChips.label(FilterKind.Quality, hdr, libraries))
        assertFalse("HDR only toggles off again", LibraryChips.options(FilterKind.Quality, hdr, facets, "movie", libraries).last().next.hdr)
    }

    @Test
    fun theLibraryControlShowsOnlyWhenMoreThanOneLibraryHoldsTheType() {
        assertTrue(FilterKind.Library in LibraryChips.kinds("movie", libraries))
        assertFalse("one library holds shows", FilterKind.Library in LibraryChips.kinds("show", libraries))
        assertEquals(listOf("All libraries", "Movies & Shows", "Playback Matrix"), LibraryChips.options(FilterKind.Library, LibraryFilters(), facets, "movie", libraries).map { it.label })
    }

    @Test
    fun everyFilterReachesTheQueryAndClearKeepsTheSort() {
        val f = LibraryFilters(sort = "year", genre = "Drama", decade = 2010, contentRating = "PG-13", resolution = "4K", hdr = true, watched = "false", libraryId = 2)
        assertEquals(
            listOf("genre" to "Drama", "decade" to "2010", "contentRating" to "PG-13", "resolution" to "4K", "hdr" to "true", "watched" to "false", "libraryId" to "2"),
            f.query(),
        )
        assertTrue(f.active)
        assertEquals(LibraryFilters(sort = "year"), f.cleared())
        assertEquals("Newest", LibraryChips.label(FilterKind.Sort, f, libraries))
    }

    @Test
    fun filtersAndMyListReachTheServerAsItemsFilters() = runBlocking {
        val server = MockWebServer()
        try {
            server.enqueue(MockResponse().setBody("""{"items":[],"total":0,"facets":{"genres":[{"name":"Drama","count":9}],"decades":[],"contentRatings":[],"resolutions":[{"name":"4K","count":3}],"hdr":2}}"""))
            server.enqueue(MockResponse().setBody("""{"items":[],"total":0}"""))
            server.enqueue(MockResponse().setBody("""{"items":[{"id":1,"name":"Movies & Shows","kind":"video","itemCounts":{"movie":20,"show":12,"album":0,"artist":0}}]}"""))
            val api = MediaApi(HttpCore(newHttpClient()), object : AccessTokens {
                override val serverBase: String get() = server.url("/").toString()
                override suspend fun accessToken(): String = "snpa_test"
                override suspend fun recover(stale: String): String? = null
            })
            val page = api.items("movie", "year", 0, 60, LibraryFilters(sort = "year", genre = "Drama").query())
            assertEquals(2, page.facets?.hdr)
            assertEquals("/api/media/v1/items?type=movie&sort=year&skip=0&take=60&genre=Drama", server.takeRequest().path)
            api.items(LibraryChips.MY_LIST_TYPE, LibraryChips.MY_LIST_SORT, 0, 60, LibraryChips.MY_LIST_FILTERS)
            assertEquals("/api/media/v1/items?type=movie%2Cshow&sort=listAdded&skip=0&take=60&inMyList=true", server.takeRequest().path)
            assertEquals(20, api.libraries().items.single().itemCounts.movie)
            assertEquals("/api/media/v1/libraries", server.takeRequest().path)
        } finally {
            server.shutdown()
        }
    }
}
