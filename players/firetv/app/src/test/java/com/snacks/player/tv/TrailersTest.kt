package com.snacks.player.tv

import com.snacks.player.tv.api.Trailer
import com.snacks.player.tv.data.Trailers
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Test

/** The Trailer button's choices: which trailer (as the desktop picks it) and which YouTube app opens it. */
class TrailersTest {

    @Test
    fun theFirstYoutubeTrailerWithAValidIdIsChosen() {
        val trailers = listOf(
            Trailer("Teaser", "Vimeo", "12345678901"),
            Trailer("Bad id", "YouTube", "short"),
            Trailer("Official Trailer", "youtube", "tFMo3UJ4B4g"),
            Trailer("Second", "YouTube", "AAAAAAAAAAA"),
        )
        assertEquals("tFMo3UJ4B4g", Trailers.youtubeKey(trailers))
        assertNull(Trailers.youtubeKey(listOf(Trailer("x", "Vimeo", "tFMo3UJ4B4g"))))
        assertNull(Trailers.youtubeKey(emptyList()))
    }

    @Test
    fun theLinkIsAPlainYoutubeWatchUrl() {
        assertEquals("https://www.youtube.com/watch?v=tFMo3UJ4B4g", Trailers.watchUrl("tFMo3UJ4B4g"))
        assertNull(Trailers.watchUrl("tFMo3UJ4B4g&list=x"))
    }

    @Test
    fun fireTvYoutubeIsTriedFirstThenGoogleTvThenThePhoneApp() {
        val asked = mutableListOf<String>()
        val pick = Trailers.pickPackage { asked += it; it == "com.google.android.youtube" }
        assertEquals("com.google.android.youtube", pick)
        assertEquals(listOf("com.amazon.firetv.youtube", "com.google.android.youtube.tv", "com.google.android.youtube"), asked)
        assertEquals("com.amazon.firetv.youtube", Trailers.pickPackage { true })
        assertEquals("com.google.android.youtube.tv", Trailers.pickPackage { it.endsWith(".tv") })
        assertNull("no YouTube app: no button (never a chooser or a browser)", Trailers.pickPackage { false })
    }
}
