package com.snacks.player.tv

import com.snacks.player.tv.api.Item
import com.snacks.player.tv.api.ItemRef
import com.snacks.player.tv.api.UserState
import com.snacks.player.tv.data.Artwork
import com.snacks.player.tv.data.Catalog
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Test

class CatalogTest {

    @Test
    fun artworkWidthsSnapToTheServersList() {
        assertEquals(342, Artwork.snap(224))
        assertEquals(500, Artwork.snap(342 + 1))
        assertEquals(3840, Artwork.snap(10_000))
        assertEquals(
            "http://10.0.0.2:6767/api/media/v1/artwork/abc?w=1280",
            Artwork.url("http://10.0.0.2:6767/", "/api/media/v1/artwork/abc", 1100),
        )
        assertNull(Artwork.url("http://10.0.0.2:6767/", null, 500))
    }

    @Test
    fun runtimesReadLikeATv() {
        assertEquals("2h 46m", Catalog.runtime(166))
        assertEquals("48m", Catalog.runtime(48))
        assertEquals("2h", Catalog.runtime(120))
        assertNull(Catalog.runtime(0))
    }

    @Test
    fun episodeCardsShowTheirShowAndCode() {
        val episode = Item(id = 31, type = "episode", title = "Infected", index = 3, parentIndex = 1, grandparent = ItemRef(30, "show", "The Last of Us"))
        assertEquals("The Last of Us", Catalog.cardTitle(episode))
        assertEquals("S1 · E3 · Infected", Catalog.cardSubtitle(episode))
    }

    @Test
    fun aShowsMetaLineSaysSeasonsNeverAnEpisodesRuntime() {
        val show = Item(id = 30, type = "show", year = 2023, contentRating = "TV-MA", runtimeMinutes = 44)
        assertEquals("2023  ·  TV-MA", Catalog.metaLine(show))
        assertEquals("2023  ·  TV-MA  ·  2 seasons", Catalog.metaLine(show.copy(seasonCount = 2)))
    }

    @Test
    fun aTitleWithoutArtKeepsTheSameTint() {
        assertEquals(com.snacks.player.tv.ui.Ambient.tint("Charlie Direct"), com.snacks.player.tv.ui.Ambient.tint("charlie direct"))
    }

    @Test
    fun theMetaLineNeverRepeatsTheEpisodeCode() {
        val episode = Item(id = 31, type = "episode", title = "Half Loop", index = 2, parentIndex = 1, year = 2022, contentRating = "TV-MA", runtimeMinutes = 57)
        assertEquals("2022  ·  TV-MA  ·  57m", Catalog.metaLine(episode))
    }

    @Test
    fun progressUsesTheVersionPlayedAndHidesFinishedTitles() {
        val inProgress = Item(id = 1, type = "movie", durationSeconds = 6000.0, userState = UserState(positionSeconds = 3000.0, durationSeconds = 4000.0))
        assertEquals(0.75f, Catalog.progress(inProgress)!!, 0.0001f)
        assertNull(Catalog.progress(inProgress.copy(userState = inProgress.userState.copy(completed = true))))
        assertNull(Catalog.progress(Item(id = 2, type = "movie", durationSeconds = 6000.0)))
    }


    @Test
    fun posterCardsCarryTheDesktopsMetaLine() {
        val show = com.snacks.player.tv.api.Item(id = 1, type = "show", title = "Severance", year = 2022, userState = com.snacks.player.tv.api.UserState(leafCount = 1))
        assertEquals("2022 · 1 episode", com.snacks.player.tv.data.Catalog.gridSubtitle(show))
        val album = com.snacks.player.tv.api.Item(id = 2, type = "album", title = "After Hours", year = 2020, parent = com.snacks.player.tv.api.ItemRef(id = 3, title = "The Weeknd"))
        assertEquals("The Weeknd · 2020", com.snacks.player.tv.data.Catalog.gridSubtitle(album))
        assertEquals("2016", com.snacks.player.tv.data.Catalog.gridSubtitle(com.snacks.player.tv.api.Item(id = 4, type = "movie", year = 2016)))
        assertEquals(null, com.snacks.player.tv.data.Catalog.gridSubtitle(com.snacks.player.tv.api.Item(id = 5, type = "artist")))
    }

    @Test
    fun aShowsStatusLineNamesItsNextEpisode() {
        val next = com.snacks.player.tv.api.EpisodeRef(id = 9, title = "Half Loop", parentIndex = 1, index = 2)
        val started = Item(id = 1, type = "show", nextEpisode = next, userState = UserState(leafCount = 3, watchedLeafCount = 1))
        assertEquals("Next episode · S1 · E2 · Half Loop", Catalog.showStatus(started, 0) { "x" })
        val midway = started.copy(nextEpisode = next.copy(userState = UserState(positionSeconds = 600.0, durationSeconds = 1320.0)))
        assertEquals("S1 · E2 · 12 min left · ends 9:00 PM", Catalog.showStatus(midway, 0) { "9:00 PM" })
        assertEquals("2 new episodes", Catalog.showStatus(started.copy(userState = UserState(newLeafCount = 2)), 0) { "x" })
        assertNull(Catalog.showStatus(started.copy(userState = UserState()), 0) { "x" })
        // Every episode watched: the status line says so (the page then offers the first episode again).
        assertEquals("You're all caught up", Catalog.showStatus(started.copy(nextEpisode = null, userState = UserState(leafCount = 3, watchedLeafCount = 3)), 0) { "x" })
    }

    @Test
    fun anEpisodeCardNamesItsShowNotItsOwnTitleAgain() {
        val episode = Item(id = 7, type = "episode", title = "Half Loop", parentIndex = 1, index = 2, grandparent = ItemRef(id = 3, title = "Severance"))
        assertEquals("Severance · S1 · E2", Catalog.gridSubtitle(episode))
    }

    @Test
    fun aLitTileWithNoWidthOnScreenLightsNoFootlight() {
        org.junit.Assert.assertNull(com.snacks.player.tv.ui.home.footlightRadius(0f))
        org.junit.Assert.assertEquals(360f, com.snacks.player.tv.ui.home.footlightRadius(400f)!!, 0.01f)
    }

    @Test
    fun theFootlightFallsOffSmoothlyToNothing() {
        val stops = com.snacks.player.tv.ui.home.FOOTLIGHT_STOPS
        val alpha = com.snacks.player.tv.ui.home.FOOTLIGHT_ALPHA
        assertEquals(stops.size, alpha.size)
        assertEquals(0f, stops.first(), 0f)
        assertEquals(1f, stops.last(), 0f)
        // From the tile's colour at .62 to nothing at the edge, never brightening on the way out.
        assertEquals(0.62f, alpha.first(), 0.001f)
        assertEquals(0f, alpha.last(), 0f)
        for (i in 1 until alpha.size) org.junit.Assert.assertTrue("stop $i", alpha[i] <= alpha[i - 1] && stops[i] > stops[i - 1])
    }
}
