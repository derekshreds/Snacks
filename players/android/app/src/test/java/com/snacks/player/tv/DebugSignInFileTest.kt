package com.snacks.player.tv

import com.snacks.player.tv.api.Item
import com.snacks.player.tv.api.User
import com.snacks.player.tv.auth.DebugSignIn
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Test

class DebugSignInFileTest {

    @Test
    fun threeLinesGiveServerUserAndPassword() {
        val credentials = DebugSignIn.parse("http://10.0.0.2:6767\r\nviewer\r\n s3cret with spaces\n")!!
        assertEquals("http://10.0.0.2:6767", credentials.server)
        assertEquals("viewer", credentials.username)
        assertEquals(" s3cret with spaces", credentials.password)
    }

    @Test
    fun thePasswordAloneTakesServerAndUserFromTheExtras() {
        val credentials = DebugSignIn.parse("hunter2\n", server = "http://10.0.0.2:6767", user = "household-adult")!!
        assertEquals("http://10.0.0.2:6767", credentials.server)
        assertEquals("household-adult", credentials.username)
        assertEquals("hunter2", credentials.password)
    }

    @Test
    fun anExtraWinsOverTheFile() {
        val credentials = DebugSignIn.parse("http://old:6767\nviewer\nhunter2", server = "http://new:6767")!!
        assertEquals("http://new:6767", credentials.server)
        assertEquals("viewer", credentials.username)
    }

    @Test
    fun anIncompleteFileIsIgnored() {
        assertNull(DebugSignIn.parse("http://10.0.0.2:6767\nviewer"))
        assertNull(DebugSignIn.parse("http://10.0.0.2:6767\nviewer\n"))
        assertNull(DebugSignIn.parse("hunter2"))
    }

    @Test
    fun thePasswordNeverAppearsInText() {
        val credentials = DebugSignIn.parse("http://10.0.0.2:6767\nviewer\nhunter2")!!
        assertFalse(credentials.toString().contains("hunter2"))
    }

    private val profiles = listOf(
        User(1, "household-adult", "Household Adult"),
        User(2, "household-kid", "Household Kid", hasPin = true),
    )

    @Test
    fun aProfileIsNamedByUsernameDisplayNameOrId() {
        assertEquals(1, DebugSignIn.matchProfile("Household-Adult", profiles)?.id)
        assertEquals(2, DebugSignIn.matchProfile("household kid", profiles)?.id)
        assertEquals(2, DebugSignIn.matchProfile("2", profiles)?.id)
        assertNull(DebugSignIn.matchProfile("solo-viewer", profiles))
    }

    @Test
    fun aTitlePrefersTheExactMovieOrShow() {
        val found = listOf(
            Item(10, "episode", "Arrival"),
            Item(11, "movie", "Arrival 2"),
            Item(12, "movie", "Arrival"),
        )
        assertEquals(12, DebugSignIn.matchTitle("arrival", found)?.id)
        assertEquals(11, DebugSignIn.matchTitle("Arrival 2", found)?.id)
        assertNull(DebugSignIn.matchTitle("Dune", emptyList()))
    }
}
