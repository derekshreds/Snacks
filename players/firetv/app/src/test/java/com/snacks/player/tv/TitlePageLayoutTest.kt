package com.snacks.player.tv

import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.runtime.remember
import androidx.compose.ui.Modifier
import androidx.compose.ui.focus.FocusRequester
import androidx.compose.ui.test.hasText
import androidx.compose.ui.test.junit4.createComposeRule
import androidx.compose.ui.unit.dp
import com.snacks.player.tv.api.Artwork
import com.snacks.player.tv.api.CastMember
import com.snacks.player.tv.api.CrewMember
import com.snacks.player.tv.api.Item
import com.snacks.player.tv.api.UserState
import com.snacks.player.tv.ui.FocusMemory
import com.snacks.player.tv.ui.PlayRequest
import com.snacks.player.tv.ui.detail.DetailActions
import com.snacks.player.tv.ui.detail.DetailBody
import com.snacks.player.tv.ui.detail.DetailViewModel
import org.junit.Assert.assertTrue
import org.junit.Rule
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.RobolectricTestRunner
import org.robolectric.annotation.Config

/**
 * A title page at 1920 × 1080 (960 × 540 dp), at rest at its top: a show's first episode shows under its season tabs; a
 * film's hero still fills the first screen.
 */
@RunWith(RobolectricTestRunner::class)
@Config(qualifiers = "w960dp-h540dp-xhdpi")
class TitlePageLayoutTest {
    @get:Rule
    val compose = createComposeRule()

    private val screen = 540.dp

    private class Actions : DetailActions {
        override val focus = FocusMemory().apply { key = DetailViewModel.PRIMARY }
        override fun selectSeason(id: Int) {}
        override fun toggleMyList() {}
        override fun removeFromContinue() {}
        override fun playFirstEpisode(seasonId: Int, onPlay: (PlayRequest) -> Unit) {}
        override fun setWatched(id: Int, watched: Boolean) {}
    }

    private val overview = "Employees whose work and personal memories are surgically separated begin questioning the corporation that controls both halves of their lives."

    private fun page(item: Item, state: DetailViewModel.State) {
        compose.setContent {
            Box(Modifier.fillMaxSize()) {
                val list = com.snacks.player.tv.ui.rememberPageListState()
                val top = remember { FocusRequester() }
                DetailBody(null, item, state, Actions(), list, top, {}, {}, {})
            }
        }
        compose.mainClock.advanceTimeBy(1500)
    }

    private fun top(text: String) = compose.onNode(hasText(text), useUnmergedTree = true).fetchSemanticsNode().boundsInRoot.top / 2f

    @Test
    fun aShowAtRestShowsItsFirstEpisodeUnderTheSeasonTabs() {
        val seasons = (1..2).map { Item(id = 100 + it, type = "season", title = "Season $it", index = it) }
        val episodes = (1..3).map { Item(id = 200 + it, type = "episode", title = "Episode title $it", index = it, parentIndex = 1, overview = overview, durationSeconds = 3300.0) }
        val show = Item(
            id = 1, type = "show", title = "Severance", year = 2022, contentRating = "TV-MA", genres = listOf("Drama", "Mystery"), overview = overview,
            seasons = seasons, cast = (1..3).map { CastMember(it, "Actor $it", "Role $it") }, crew = listOf(CrewMember(50, "Dan Erickson", "Creator")),
            artwork = Artwork(backdrop = "/b.jpg"), userState = UserState(positionSeconds = 100.0, durationSeconds = 3300.0),
        )
        page(show, DetailViewModel.State(loading = false, item = show, seasonId = 101, episodes = episodes))
        val tabs = top("Season 1")
        val first = top("Episode title 1")
        // The title of the first episode row (its still beside it) is on screen with room: the row's top 60 dp at least.
        assertTrue("the first episode's title is at $first dp, below the tabs at $tabs dp", first > tabs)
        assertTrue("the first episode's title is at $first dp: on screen, clearly (screen $screen)", first <= screen.value - 60f)
        assertTrue("the hero starts under the bar's room (title at ${top("Severance")} dp)", top("Severance") >= 70f)
    }

    @Test
    fun aFilmsHeroStillFillsTheFirstScreen() {
        val movie = Item(
            id = 2, type = "movie", title = "Arrival", year = 2016, contentRating = "PG-13", runtimeMinutes = 116, genres = listOf("Drama"), overview = overview,
            cast = (1..3).map { CastMember(it, "Actor $it", "Role $it") }, crew = listOf(CrewMember(51, "Denis Villeneuve", "Director")),
            artwork = Artwork(backdrop = "/b.jpg"),
        )
        page(movie, DetailViewModel.State(loading = false, item = movie))
        // The section after the hero (Cast & crew) peeks only near the screen's foot, as before.
        assertTrue("a film's first section starts at ${top("Cast & crew")} dp", top("Cast & crew") >= 436f)
    }
}
