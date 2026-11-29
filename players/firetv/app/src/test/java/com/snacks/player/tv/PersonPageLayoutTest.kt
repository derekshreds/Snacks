package com.snacks.player.tv

import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.lazy.rememberLazyListState
import androidx.compose.runtime.remember
import androidx.compose.ui.Modifier
import androidx.compose.ui.focus.FocusRequester
import androidx.compose.ui.test.getBoundsInRoot
import androidx.compose.ui.test.junit4.createComposeRule
import androidx.compose.ui.test.onNodeWithTag
import androidx.compose.ui.unit.DpRect
import com.snacks.player.tv.api.Item
import com.snacks.player.tv.api.Person
import com.snacks.player.tv.api.PersonPage
import com.snacks.player.tv.ui.person.PersonBody
import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Rule
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.RobolectricTestRunner
import org.robolectric.annotation.Config

/**
 * The person page at 1920 × 1080: Known for keeps one poster size whatever the count, wholly above the bottom margin with
 * its caption.
 */
@RunWith(RobolectricTestRunner::class)
@Config(qualifiers = "w960dp-h540dp-xhdpi")
class PersonPageLayoutTest {
    @get:Rule
    val compose = createComposeRule()

    private fun page(count: Int) = PersonPage(
        Person(id = 1, name = "Amy Adams"),
        (1..count).map { Item(id = 100 + it, type = "movie", title = "Title $it", year = 2000 + it, communityRating = 9.0 - it * 0.1) },
    )

    private fun show(count: Int): DpRect {
        compose.setContent {
            Box(Modifier.fillMaxSize()) {
                PersonBody(page(count), null, rememberLazyListState(), remember { FocusRequester() }, open = {}, back = {})
            }
        }
        compose.mainClock.advanceTimeBy(800)
        return compose.onNodeWithTag("known-101", useUnmergedTree = true).getBoundsInRoot()
    }

    /** The first title with its caption (name and year), in px at 1080p. */
    private fun captionFoot(): Float = compose.onNodeWithTag("known-title-101", useUnmergedTree = true).getBoundsInRoot().bottom.value * 2

    @Test
    fun oneKnownForTitleIsAStandardPosterAboveTheBottomMargin() {
        val one = show(1)
        assertTrue("its foot ${one.bottom.value * 2} px is above 1026", one.bottom.value * 2 <= 1026f)
        assertTrue("its caption ends at ${captionFoot()} px, above 1026", captionFoot() <= 1026f)
        assertEquals(138f, (one.right - one.left).value, 1f)
    }

    @Test
    fun manyKnownForTitlesAreTheSameSizeAsOne() {
        val many = show(9)
        assertEquals(138f, (many.right - many.left).value, 1f)
        assertTrue("its foot ${many.bottom.value * 2} px is above 1026", many.bottom.value * 2 <= 1026f)
        assertTrue("its caption ends at ${captionFoot()} px, above 1026", captionFoot() <= 1026f)
    }

    @Test
    fun aPictureInMemoryAtAnotherSizeStandsInAndIsThenReplacedOutrightNeverLeftUnderIt() {
        val context = org.robolectric.RuntimeEnvironment.getApplication()
        val url = "http://server/api/media/v1/artwork/p.jpg?w=264"
        // Nothing in memory: the card asks by its address alone, as before (the loader's own fade in from nothing).
        assertEquals(url, com.snacks.player.tv.ui.artRequest(context, url, inMemory = false))
        assertEquals(null, com.snacks.player.tv.ui.artRequest(context, null, inMemory = true))
        // In memory at another size: it stands in while the card's own size loads, which then takes its place with no
        // cross-fade (whose last frame would still draw the stand-in under it).
        val request = com.snacks.player.tv.ui.artRequest(context, url, inMemory = true) as coil.request.ImageRequest
        assertEquals(coil.memory.MemoryCache.Key(url), request.placeholderMemoryCacheKey)
        assertTrue("no cross-fade", request.transitionFactory === coil.transition.Transition.Factory.NONE)
        assertEquals(url, request.data)
    }
}
