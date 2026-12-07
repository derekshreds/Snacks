package com.snacks.player.tv

import com.snacks.player.tv.api.AccessTokens
import com.snacks.player.tv.api.CastMember
import com.snacks.player.tv.api.CrewMember
import com.snacks.player.tv.api.HttpCore
import com.snacks.player.tv.api.Item
import com.snacks.player.tv.api.MediaApi
import com.snacks.player.tv.api.SnacksJson
import com.snacks.player.tv.api.newHttpClient
import com.snacks.player.tv.data.Credits
import com.snacks.player.tv.data.Hue
import kotlinx.coroutines.runBlocking
import okhttp3.mockwebserver.MockResponse
import okhttp3.mockwebserver.MockWebServer
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

/** Cast & crew, About and the person page as the desktop title page builds them (views/detail-model.js). */
class CreditsTest {

    private val arrival = SnacksJson.decodeFromString(
        Item.serializer(),
        """{"id":7,"type":"movie","title":"Arrival","year":2016,"genres":["Drama","Mystery"],"contentRating":"PG-13",
           "studio":"Lava Bear Films","releaseDate":"2016-11-11","overview":"A linguist…","tagline":"Why are they here?",
           "cast":[{"personId":1,"name":"Amy Adams","character":"Louise Banks","profile":"/api/media/v1/artwork/a1"},
                   {"personId":2,"name":"Jeremy Renner","character":"Ian Donnelly","profile":null},
                   {"personId":1,"name":"Amy Adams","character":"Narrator"},
                   {"personId":3,"name":"Forest Whitaker","character":"Colonel Weber"}],
           "crew":[{"personId":9,"name":"Denis Villeneuve","job":"Director"},{"personId":10,"name":"Eric Heisserer","job":"Screenplay"},
                   {"personId":2,"name":"Jeremy Renner","job":"Director"}],
           "related":[{"id":8,"type":"movie","title":"Dune"}],"trailers":[{"name":"Trailer","site":"YouTube","key":"tFMo3UJ4B4g"}]}""",
    )

    @Test
    fun theWireCarriesPortraitsCrewAndRelated() {
        assertEquals("/api/media/v1/artwork/a1", arrival.cast.first().profile)
        assertEquals("Director", arrival.crew.first().job)
        assertEquals(listOf(8), arrival.related.map { it.id })
        assertEquals("tFMo3UJ4B4g", arrival.trailers.single().key)
    }

    @Test
    fun eachPersonOnceWithEveryRoleThenDirectorsNotInTheCast() {
        val people = Credits.castAndCrew(arrival.cast, arrival.crew)
        assertEquals(listOf("Amy Adams", "Jeremy Renner", "Forest Whitaker", "Denis Villeneuve"), people.map { it.name })
        assertEquals("Louise Banks / Narrator", people[0].role)
        assertEquals("an actor who also directed reads once", "Ian Donnelly / Director", people[1].role)
        assertEquals("Director", people[3].role)
        assertEquals(9, people[3].personId)
        assertNull("crew carry no portrait", people[3].profile)
    }

    @Test
    fun aboutListsTheDesktopsFactsInOrder() {
        val rows = Credits.about(arrival)
        assertEquals(listOf("Directors", "Writer", "Studio", "Released", "Genres", "Rated"), rows.map { it.first })
        assertEquals("Denis Villeneuve, Jeremy Renner", rows[0].second)
        assertEquals("Nov 11, 2016", rows.first { it.first == "Released" }.second)
        assertEquals("Drama, Mystery", rows.first { it.first == "Genres" }.second)
    }

    @Test
    fun aCreatorWhoAlsoWroteReadsOnceAsTheCreator() {
        val groups = Credits.groups(listOf(CrewMember(5, "Dan Erickson", "Creator"), CrewMember(5, "Dan Erickson", "Writer"), CrewMember(6, "Ben Stiller", "Director")))
        assertEquals(listOf("Dan Erickson"), groups.creators.map { it.name })
        assertTrue(groups.writers.isEmpty())
    }

    @Test
    fun theHeaderPeopleLineNamesTheDirectorAndThreeLeads() {
        assertEquals("Dir. Denis Villeneuve · With Amy Adams, Jeremy Renner, and Forest Whitaker", Credits.peopleLine(arrival))
        assertEquals("With A and B", Credits.peopleLine(Item(1, cast = listOf(CastMember(1, "A"), CastMember(2, "B")))))
        assertEquals("", Credits.peopleLine(Item(1)))
    }

    @Test
    fun aPersonPageShowsTheBestRatedFirstAndCountsTheirTitles() {
        val items = listOf(
            Item(1, "movie", "Old", year = 1999, communityRating = 6.0),
            Item(2, "movie", "Best", year = 2010, communityRating = 8.5),
            Item(3, "show", "Series", year = 2020, communityRating = 7.0),
            Item(4, "track", "Song"),
        )
        val sections = Credits.personSections(items, known = 2)
        assertEquals(listOf("Best", "Series"), sections.knownFor.map { it.title })
        assertEquals(listOf(2020, 2010, 1999), sections.filmography.map { it.first })
        assertEquals("2 movies · 1 TV show in your library", sections.summary)
        assertTrue("one title: no filmography repeating it", Credits.personSections(listOf(items[0])).filmography.isEmpty())
        assertEquals("Nothing in your library yet", Credits.personSections(emptyList()).summary)
    }

    @Test
    fun theHeaderShowsFactsBadgesAndTheTimeLeft() {
        val item = Item(
            7, "movie", "Arrival", year = 2016, genres = listOf("Drama", "Mystery", "Sci-Fi"), contentRating = "PG-13",
            runtimeMinutes = 116, communityRating = 7.62, badges = listOf("HD", "5.1"), durationSeconds = 6960.0,
            userState = com.snacks.player.tv.api.UserState(positionSeconds = 6930.0, durationSeconds = 6960.0),
        )
        val facts = com.snacks.player.tv.data.Catalog.facts(item)
        assertEquals(listOf("Drama", "Mystery", "2016", "1h 56m"), facts.text)
        assertEquals("PG-13", facts.rating)
        assertEquals("7.6", facts.stars)
        assertEquals(listOf("HD", "5.1"), facts.badges)
        assertEquals("Less than a minute left · ends T+30000", com.snacks.player.tv.data.Catalog.leftLine(item, 0) { "T+$it" })
        val later = item.copy(userState = item.userState.copy(positionSeconds = 1200.0))
        assertEquals("1h 36m left · ends T+5760000", com.snacks.player.tv.data.Catalog.leftLine(later, 0) { "T+$it" })
        assertNull(com.snacks.player.tv.data.Catalog.leftLine(item.copy(userState = com.snacks.player.tv.api.UserState()), 0) { "x" })
    }

    @Test
    fun initialsAndReleaseDates() {
        assertEquals("DV", Credits.initials("Denis Villeneuve"))
        assertEquals("C", Credits.initials("Cher"))
        assertEquals("?", Credits.initials("  "))
        assertNull(Credits.releaseDate("soon"))
        assertEquals("Jan 2, 2024", Credits.releaseDate("2024-01-02T00:00:00Z"))
    }

    @Test
    fun huesMatchTheDesktopsHash() {
        // FNV-1a 32-bit of "a" is 0xE40C292C = 3826002220; mod 360 = 340 (the desktop's titleHue("a")).
        assertEquals(340, Hue.title("a"))
        assertEquals(Hue.title("Amy Adams"), Hue.title("Amy Adams"))
        assertTrue((0 until 200).map { Hue.avatar("Person $it") }.none { it in 80 until 150 })
        // oklch(0.628 0.2577 29.23) is sRGB red.
        assertEquals(0xFFFF0000L, Hue.oklch(0.62796, 0.25768, 29.2339))
        assertEquals(0xFFFFFFFFL, Hue.oklch(1.0, 0.0, 0.0))
    }

    @Test
    fun aPersonsPageComesFromTheServer() = runBlocking {
        val server = MockWebServer()
        try {
            server.enqueue(MockResponse().setBody("""{"person":{"id":1,"name":"Amy Adams","profile":"/api/media/v1/artwork/a1"},"items":[{"id":7,"type":"movie","title":"Arrival"}]}"""))
            val api = MediaApi(HttpCore(newHttpClient()), object : AccessTokens {
                override val serverBase: String get() = server.url("/").toString()
                override suspend fun accessToken(): String = "snpa_test"
                override suspend fun recover(stale: String): String? = null
            })
            val page = api.person(1)
            assertEquals("/api/media/v1/people/1", server.takeRequest().path)
            assertEquals("Amy Adams", page.person.name)
            assertEquals(listOf(7), page.items.map { it.id })
        } finally {
            server.shutdown()
        }
    }
}
