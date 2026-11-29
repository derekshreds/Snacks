package com.snacks.player.tv

import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.aspectRatio
import androidx.compose.ui.layout.onSizeChanged
import androidx.compose.foundation.layout.padding
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.test.getBoundsInRoot
import androidx.compose.ui.test.junit4.createComposeRule
import androidx.compose.ui.test.onNodeWithTag
import androidx.compose.ui.test.onRoot
import androidx.compose.ui.test.assertIsNotFocused
import androidx.compose.foundation.focusable
import androidx.compose.ui.test.performKeyInput
import androidx.compose.ui.test.pressKey
import androidx.compose.foundation.layout.height
import androidx.compose.ui.unit.Dp
import androidx.compose.ui.unit.DpRect
import androidx.compose.ui.unit.dp
import com.snacks.player.tv.api.Artwork
import com.snacks.player.tv.api.Item
import com.snacks.player.tv.api.UserState
import com.snacks.player.tv.ui.TopBar
import com.snacks.player.tv.ui.home.Hero
import androidx.compose.ui.graphics.asImageBitmap
import com.snacks.player.tv.ui.home.HomeFit
import com.snacks.player.tv.ui.home.HomeLayout
import com.snacks.player.tv.ui.home.StageActions
import com.snacks.player.tv.ui.home.Tab
import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Rule
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.RobolectricTestRunner
import org.robolectric.annotation.Config

/**
 * Home at 1920 × 1080 (960 × 540 dp at density 320): the hero keeps one fixed box under the top bar whatever the title
 * and the row; the current row's tiles end at least 27 dp (54 px) above the screen's foot for every kind of row; the next
 * row's heading always shows below the current row, and below a Continue row the tops of its tiles too.
 */
@RunWith(RobolectricTestRunner::class)
@Config(qualifiers = "w960dp-h540dp-xhdpi")
class HomeStageLayoutTest {
    @get:Rule
    val compose = createComposeRule()

    private val screen = 540.dp

    private val long = "A linguist works with the military to communicate with alien lifeforms after twelve mysterious spacecraft " +
        "appear around the world, while frightened nations argue about what their arrival means for peace or for war."

    private fun hero(logo: Boolean) = Item(
        id = 1, type = "movie", title = "Arrival", year = 2016, contentRating = "PG-13", runtimeMinutes = 116, communityRating = 7.6,
        genres = listOf("Drama", "Mystery"), overview = long, badges = listOf("HD"),
        artwork = Artwork(logo = if (logo) "/logo.png" else null, backdrop = "/b.png"),
        userState = UserState(positionSeconds = 2400.0, durationSeconds = 7000.0),
    )

    /** The stage as HomeScreen lays it out: the bar, the hero's box, then the rail with the buttons over its top. */
    private fun stage(logo: Boolean, actions: Boolean = false) {
        val item = hero(logo)
        compose.setContent {
            HomeLayout(
                bar = { Box(Modifier.testTag("bar")) { TopBar(Tab.Home, {}, null, {}, false, {}, {}, {}) } },
                page = {},
                stage = {
                    Box(Modifier.testTag("home-hero")) { Hero(null, item, compact = false) }
                    Box(Modifier.fillMaxWidth().weight(1f).testTag("rail")) {
                        if (actions) {
                            Box(Modifier.testTag("home-actions").padding(top = HomeFit.ACTIONS_GAP)) {
                                StageActions(item, shown = true, onPlay = {}, onDetails = {}, onMyList = {})
                            }
                        }
                    }
                },
            )
        }
        compose.mainClock.advanceTimeBy(500)
    }

    private fun bounds(tag: String): DpRect = compose.onNodeWithTag(tag, useUnmergedTree = true).getBoundsInRoot()

    private fun near(expected: Dp, actual: Dp, what: String) = assertEquals(what, expected.value, actual.value, 0.6f)

    @Test
    fun theHeroKeepsOneFixedBoxUnderTheBarWithALogo() = heroBox(logo = true)

    @Test
    fun theHeroKeepsTheSameBoxWithoutALogo() = heroBox(logo = false)

    private fun heroBox(logo: Boolean) {
        stage(logo)
        val bar = bounds("bar")
        val box = bounds("home-hero")
        // Raised into the bar's place (the bar slides away while focus is in the rows), the rail with it.
        near(bar.bottom - HomeFit.RAISE, box.top, "logo=$logo: the hero starts ${HomeFit.RAISE} above the bar's foot")
        near(HomeFit.HERO, box.bottom - box.top, "logo=$logo: the hero's box")
        near(box.bottom, bounds("rail").top, "logo=$logo: the rail starts at the hero's foot")
        val title = bounds("home-logo")
        assertTrue("logo=$logo: the title (${title.top}..${title.bottom}) sits inside the hero", title.top >= box.top - 0.5.dp && title.bottom <= box.bottom + 0.5.dp)
        // A full hero (logo, facts, time left, progress, two lines of overview) still starts below a title-safe 32 dp.
        assertTrue("logo=$logo: the hero's content starts at ${title.top}, below the 32 dp title-safe top", title.top >= 32.dp)
    }

    @Test
    fun homeSitsRaisedSoTheNextRowsCardTopsShowBelowAPosterRow() {
        stage(logo = true)
        val railTop = bounds("rail").top
        // 24 dp (48 px) higher than the rail at the bar's foot plus the hero's box.
        near(bounds("bar").bottom - HomeFit.RAISE + HomeFit.HERO, railTop, "the rail starts at the raised hero's foot")
        val poster = HomeFit.placement(railTop, HomeFit.Kind.Poster)
        val tops = screen - poster.nextTileTop
        assertTrue("below a poster row, $tops of the next row's cards show (about 48 px)", tops >= 20.dp && tops <= 28.dp)
        assertTrue("the focused poster ends at ${poster.tileBottom}, with clear room below", poster.tileBottom <= screen - 60.dp)
        val landscape = HomeFit.placement(railTop, HomeFit.Kind.Landscape)
        val more = screen - landscape.nextTileTop
        assertTrue("below a Continue row, $more of the next row shows (about 168 px)", more >= 80.dp && more <= 90.dp)
    }

    /** With the bar showing (focus on a tab, Search, the avatar or the stage buttons), the hero clears its pills. */
    @Test
    fun theTallestHeroStartsWellBelowTheTopBarsPills() {
        stage(logo = true, actions = true)
        // The pills' foot: the tab's own bounds, and never less than the bar's foot less its 11 dp bottom padding.
        val tab = compose.onNode(androidx.compose.ui.test.hasText("Movies")).getBoundsInRoot()
        val pills = androidx.compose.ui.unit.DpRect(tab.left, tab.top, tab.right, maxOf(tab.bottom, bounds("bar").bottom - 11.dp))
        val box = bounds("home-hero")
        // The tallest hero the TV shows (HeroModel at its fullest, measured there), set at the box's foot.
        val tallest = box.top + (HomeFit.HERO - HomeFit.HERO_FULL)
        assertTrue("the tallest hero starts at $tallest, ${HomeFit.BAR_CLEARANCE}+ below the pills' foot at ${pills.bottom}", tallest >= pills.bottom + HomeFit.BAR_CLEARANCE)
        // And this hero, as laid out here.
        assertTrue("the hero's title starts at ${bounds("home-logo").top}", bounds("home-logo").top >= pills.bottom + HomeFit.BAR_CLEARANCE)
    }

    @Test
    fun everyKindOfCurrentRowEndsWellAboveTheScreensFoot() {
        stage(logo = true)
        val railTop = bounds("rail").top
        for (kind in HomeFit.Kind.entries) {
            val at = HomeFit.placement(railTop, kind)
            assertTrue("$kind: the current tile ends at ${at.tileBottom}, 27 dp above $screen", at.tileBottom <= screen - HomeFit.SAFE_BOTTOM)
            assertTrue("$kind: its heading (${at.heading}) sits below the hero's foot ($railTop)", at.heading >= railTop)
        }
    }

    @Test
    fun theNextRowsHeadingAlwaysShowsBelowTheCurrentRow() {
        stage(logo = true)
        val railTop = bounds("rail").top
        for (kind in HomeFit.Kind.entries) {
            val at = HomeFit.placement(railTop, kind)
            // The heading's line (20 dp of text in its 22 dp box) ends above the screen's foot, clear of the soft edge.
            assertTrue("$kind: the next heading's text ends at ${at.nextHeading + 20.dp}", at.nextHeading + 20.dp <= screen - HomeFit.RAIL_FOOT_FADE / 2)
        }
        // Below a Continue row, the tops of the next row's tiles show as well.
        val landscape = HomeFit.placement(railTop, HomeFit.Kind.Landscape)
        assertTrue("the next row's tiles start at ${landscape.nextTileTop}", landscape.nextTileTop <= screen - 40.dp)
    }

    @Test
    fun theStageButtonsTakeTheirRoomUnderTheHeroAndTheContinueRowStillClearsTheFoot() {
        stage(logo = true, actions = true)
        val box = bounds("home-hero")
        val actions = bounds("home-actions")
        near(box.bottom, actions.top, "the buttons' room starts at the hero's foot")
        near(HomeFit.ACTIONS_ROOM, actions.bottom - actions.top, "the room the buttons take (the rail moves down by it)")
        val at = HomeFit.placement(bounds("rail").top + HomeFit.ACTIONS_ROOM, HomeFit.Kind.Landscape)
        assertTrue("with the buttons up, the Continue row ends at ${at.tileBottom}", at.tileBottom <= screen - HomeFit.SAFE_BOTTOM)
        assertTrue("with the buttons up, the heading (${at.heading}) sits below them (${actions.bottom})", at.heading >= actions.bottom)
    }

    private class Host : com.snacks.player.tv.ui.home.RailHost {
        override val focus = com.snacks.player.tv.ui.FocusMemory()
        /** The card that has focus now (the focus memory also holds the card to return to). */
        var current: String? = null
        override fun focused(item: Item, key: String) { focus.key = key; current = key }
        override fun hideFromContinue(item: Item) {}
    }

    private fun railRows() = (0 until 7).map { r ->
        com.snacks.player.tv.api.HomeRow("r$r", "Row $r", if (r == 0) "continue" else "posters", (0 until 9).map { i -> Item(id = r * 100 + i, type = "movie", title = "T$r$i") })
    }

    /** The rail as HomeScreen places it: under the bar and the hero's box, to the screen's foot. */
    private fun rail(host: Host, rows: List<com.snacks.player.tv.api.HomeRow>) {
        compose.setContent {
            androidx.compose.foundation.layout.Column(androidx.compose.ui.Modifier.fillMaxWidth().height(screen)) {
                androidx.compose.foundation.layout.Spacer(Modifier.height(282.dp))
                Box(Modifier.fillMaxWidth().weight(1f).testTag("rail")) {
                    com.snacks.player.tv.ui.home.Rows(null, rows, host, {}, {})
                }
            }
        }
        compose.mainClock.advanceTimeBy(5000)
    }

    @Test
    @OptIn(androidx.compose.ui.test.ExperimentalTestApi::class)
    fun everyRowStaysComposedAndADownMoveSettlesTheNextRowsTilesAtThePivot() {
        val host = Host()
        val rows = railRows()
        host.focus.key = com.snacks.player.tv.ui.home.HomeViewModel.cardKey("r0", 0, rows[0].items[0])
        rail(host, rows)
        // The rows far below the screen are there too, so a move never has to compose one.
        rows.forEach { compose.onNode(androidx.compose.ui.test.hasText(it.title), useUnmergedTree = true).assertExists() }
        val railTop = bounds("rail").top
        val first = compose.onNode(androidx.compose.ui.test.isFocused()).getBoundsInRoot()
        near(railTop + HomeFit.PIVOT, first.top, "the first row's tiles at the pivot")
        compose.onRoot().performKeyInput { pressKey(androidx.compose.ui.input.key.Key.DirectionDown) }
        compose.mainClock.advanceTimeBy(1500)
        assertEquals(com.snacks.player.tv.ui.home.HomeViewModel.cardKey("r1", 0, rows[1].items[0]), host.focus.key)
        val next = compose.onNode(androidx.compose.ui.test.isFocused()).getBoundsInRoot()
        near(railTop + HomeFit.PIVOT, next.top, "after Down, the next row's tiles settle at the same pivot")
        compose.onRoot().performKeyInput { pressKey(androidx.compose.ui.input.key.Key.DirectionDown) }
        compose.mainClock.advanceTimeBy(1500)
        near(railTop + HomeFit.PIVOT, compose.onNode(androidx.compose.ui.test.isFocused()).getBoundsInRoot().top, "and the row after it")
        compose.onRoot().performKeyInput { pressKey(androidx.compose.ui.input.key.Key.DirectionUp) }
        compose.mainClock.advanceTimeBy(1500)
        assertEquals(com.snacks.player.tv.ui.home.HomeViewModel.cardKey("r1", 0, rows[1].items[0]), host.focus.key)
        near(railTop + HomeFit.PIVOT, compose.onNode(androidx.compose.ui.test.isFocused()).getBoundsInRoot().top, "Up settles the row above at the pivot")
    }

    @Test
    @OptIn(androidx.compose.ui.test.ExperimentalTestApi::class)
    fun quickUpsRightAfterReturningToALateRowMoveOneRowEachAndStayInTheRail() {
        val host = Host()
        val rows = railRows()
        // Back from a title opened from row 5: the rows around it are composed first, the ones far above come later.
        host.focus.key = com.snacks.player.tv.ui.home.HomeViewModel.cardKey("r5", 0, rows[5].items[0])
        compose.mainClock.autoAdvance = false
        compose.setContent {
            androidx.compose.foundation.layout.Column(Modifier.fillMaxWidth().height(screen)) {
                // Something focusable above the rail (the top bar's place).
                Box(Modifier.fillMaxWidth().height(40.dp).testTag("above").focusable())
                androidx.compose.foundation.layout.Spacer(Modifier.height(242.dp))
                Box(Modifier.fillMaxWidth().weight(1f)) { com.snacks.player.tv.ui.home.Rows(null, rows, host, {}, {}) }
            }
        }
        repeat(12) { compose.mainClock.advanceTimeByFrame() }
        assertEquals(com.snacks.player.tv.ui.home.HomeViewModel.cardKey("r5", 0, rows[5].items[0]), host.current)
        // Two Ups with no frame between them, before the rows above have been composed.
        compose.onRoot().performKeyInput {
            keyDown(androidx.compose.ui.input.key.Key.DirectionUp); keyUp(androidx.compose.ui.input.key.Key.DirectionUp)
            keyDown(androidx.compose.ui.input.key.Key.DirectionUp); keyUp(androidx.compose.ui.input.key.Key.DirectionUp)
        }
        compose.onNodeWithTag("above").assertIsNotFocused()
        compose.mainClock.autoAdvance = true
        compose.mainClock.advanceTimeBy(3000)
        compose.onNodeWithTag("above").assertIsNotFocused()
        assertEquals("two Ups move exactly two rows", com.snacks.player.tv.ui.home.HomeViewModel.cardKey("r3", 0, rows[3].items[0]), host.current)
        // Once still, every row is there.
        rows.forEach { compose.onNode(androidx.compose.ui.test.hasText(it.title), useUnmergedTree = true).assertExists() }
    }

    @Test
    @OptIn(androidx.compose.ui.test.ExperimentalTestApi::class)
    fun fourQuickDownsRightAfterHomeAppearsMoveFourRows() {
        val host = Host()
        val rows = railRows()
        host.focus.key = com.snacks.player.tv.ui.home.HomeViewModel.cardKey("r0", 0, rows[0].items[0])
        compose.mainClock.autoAdvance = false
        compose.setContent {
            androidx.compose.foundation.layout.Column(Modifier.fillMaxWidth().height(screen)) {
                androidx.compose.foundation.layout.Spacer(Modifier.height(282.dp))
                Box(Modifier.fillMaxWidth().weight(1f).testTag("rail")) { com.snacks.player.tv.ui.home.Rows(null, rows, host, {}, {}) }
            }
        }
        // Home has just appeared: its first row is composed and current, the rows further down are not composed yet.
        var frames = 0
        while (host.current == null && frames++ < 30) compose.mainClock.advanceTimeByFrame()
        assertEquals(com.snacks.player.tv.ui.home.HomeViewModel.cardKey("r0", 0, rows[0].items[0]), host.current)
        // Four Downs at once, no frame between them.
        compose.onRoot().performKeyInput {
            repeat(4) { keyDown(androidx.compose.ui.input.key.Key.DirectionDown); keyUp(androidx.compose.ui.input.key.Key.DirectionDown) }
        }
        compose.mainClock.autoAdvance = true
        compose.mainClock.advanceTimeBy(3000)
        assertEquals("four Downs move exactly four rows", com.snacks.player.tv.ui.home.HomeViewModel.cardKey("r4", 0, rows[4].items[0]), host.current)
        near(bounds("rail").top + HomeFit.PIVOT, compose.onNode(androidx.compose.ui.test.isFocused()).getBoundsInRoot().top, "the fourth row settles at the pivot")
    }

    @Test
    fun aNewTitlesTextCrossesTheOldOnlyBrieflyAndTheBoxIsNeverEmpty() {
        val first = hero(logo = false)
        val second = first.copy(id = 2, title = "Dune")
        val state = androidx.compose.runtime.mutableStateOf<com.snacks.player.tv.ui.home.HeroModel?>(com.snacks.player.tv.ui.home.HeroModel.of(first, 0L))
        compose.setContent { Box(Modifier.testTag("home-hero")) { com.snacks.player.tv.ui.home.HeroStack(null, state) } }
        compose.mainClock.advanceTimeBy(500)
        compose.onNode(androidx.compose.ui.test.hasText("Arrival"), useUnmergedTree = true).assertExists()
        compose.mainClock.autoAdvance = false
        compose.runOnUiThread { state.value = com.snacks.player.tv.ui.home.HeroModel.of(second, 0L) }
        var sawOld = false
        var sawNew = false
        var both = 0
        repeat(40) {
            compose.mainClock.advanceTimeByFrame()
            val old = compose.onAllNodes(androidx.compose.ui.test.hasText("Arrival")).fetchSemanticsNodes().isNotEmpty()
            val new = compose.onAllNodes(androidx.compose.ui.test.hasText("Dune")).fetchSemanticsNodes().isNotEmpty()
            assertTrue("a title is always in the box (frame $it)", old || new)
            if (old && new) both++
            sawOld = sawOld || old
            sawNew = sawNew || new
        }
        assertTrue("the two cross only briefly ($both frames of 16 ms)", both in 1..4)
        assertTrue("the old title was there first", sawOld)
        assertTrue("then the new one came in", sawNew)
        compose.mainClock.autoAdvance = true
        compose.mainClock.advanceTimeBy(500)
        compose.onNode(androidx.compose.ui.test.hasText("Dune"), useUnmergedTree = true).assertExists()
        // Its box is the hero's, title or not.
        near(HomeFit.HERO, bounds("home-hero").bottom - bounds("home-hero").top, "the hero's box")
    }

    @Test
    fun aTitleChangeCrossesOverWithNeitherAboveAThirdAndTheBoxNeverNearEmpty() {
        var lastOld = 1f
        var lastNew = 0f
        var startedAt = -1f
        for (step in 0..(com.snacks.player.tv.ui.home.HERO_CHANGE_MS * 4)) {
            val t = step / 4f
            val (old, new) = com.snacks.player.tv.ui.home.heroChangeAlphas(t)
            assertTrue("the old only fades ($t ms)", old <= lastOld + 1e-4f)
            assertTrue("the new only rises ($t ms)", new >= lastNew - 1e-4f)
            if (old > 0.03f && new > 0.03f) assertTrue("while they cross, neither above a third ($t ms: $old, $new)", old <= 0.35f && new <= 0.35f)
            assertTrue("never near empty ($t ms: $old, $new)", maxOf(old, new) >= 0.18f)
            if (startedAt < 0f && new > 0f) {
                startedAt = t
                assertTrue("the new starts as the old is at about a third ($old)", old in 0.30f..0.35f)
            }
            lastOld = old
            lastNew = new
        }
        assertEquals(1f, com.snacks.player.tv.ui.home.heroChangeAlphas(0f).first, 0f)
        assertEquals(1f, com.snacks.player.tv.ui.home.heroChangeAlphas(com.snacks.player.tv.ui.home.HERO_CHANGE_MS.toFloat()).second, 0f)
        assertTrue("the whole change takes 280-320 ms", com.snacks.player.tv.ui.home.HERO_CHANGE_MS in 280..320)
        // The overlap is short: both above 3 % for a moment (about 20 ms).
        val overlap = (0..(com.snacks.player.tv.ui.home.HERO_CHANGE_MS * 4)).count { val (o, n) = com.snacks.player.tv.ui.home.heroChangeAlphas(it / 4f); o > 0.03f && n > 0.03f } / 4f
        assertTrue("they cross for $overlap ms", overlap in 10f..50f)
    }

    /** Hero art whose logos arrive only when let go (as a slow decode); [fail] makes a logo that will not load. */
    private class SlowArt : com.snacks.player.tv.ui.home.HeroArt {
        val logos = HashMap<String, androidx.compose.ui.graphics.ImageBitmap>()
        val waiting = kotlinx.coroutines.CompletableDeferred<Unit>()
        var fail = false
        override fun ready(url: String) = logos[url]
        override fun failed(url: String) = false
        var calls = 0
        override suspend fun logo(url: String, ahead: Boolean): androidx.compose.ui.graphics.ImageBitmap? {
            calls++
            waiting.await()
            if (fail) return null
            return android.graphics.Bitmap.createBitmap(640, 160, android.graphics.Bitmap.Config.ARGB_8888).asImageBitmap().also { logos[url] = it }
        }
        override suspend fun picture(request: coil.request.ImageRequest, ahead: Boolean) {}
        override suspend fun pictureAhead(url: String) {}
        override suspend fun text(model: com.snacks.player.tv.ui.home.HeroModel, ahead: Boolean) {}
    }

    private fun heroChange(art: SlowArt, shown: androidx.compose.runtime.MutableState<com.snacks.player.tv.ui.home.HeroModel?>) {
        val first = hero(logo = false)
        val second = first.copy(id = 2, title = "Dune", artwork = Artwork(logo = "/dune-logo.png", backdrop = "/dune.png"))
        val state = androidx.compose.runtime.mutableStateOf<com.snacks.player.tv.ui.home.HeroModel?>(com.snacks.player.tv.ui.home.HeroModel.of(first, 0L))
        compose.setContent { Box(Modifier.testTag("home-hero")) { com.snacks.player.tv.ui.home.HeroStack("http://snacks.test", state, shown, art) } }
        compose.mainClock.advanceTimeBy(500)
        compose.runOnUiThread { state.value = com.snacks.player.tv.ui.home.HeroModel.of(second, 0L) }
    }

    private fun shows(text: String) = compose.onAllNodes(androidx.compose.ui.test.hasText(text)).fetchSemanticsNodes().isNotEmpty()
    private fun showsLogo(name: String) = compose.onAllNodes(androidx.compose.ui.test.hasContentDescription(name)).fetchSemanticsNodes().isNotEmpty()

    @Test
    fun theOldTitleStaysUntilTheNewOnesLogoIsReadyThenTheLogoComesNeverItsName() {
        val art = SlowArt()
        val shown = androidx.compose.runtime.mutableStateOf<com.snacks.player.tv.ui.home.HeroModel?>(null)
        heroChange(art, shown)
        // The logo is slow: for a whole second the old title stays (fully: nothing fades yet), the stage still shows it.
        repeat(60) {
            compose.mainClock.advanceTimeByFrame()
            assertTrue("the old title stays while the new one's logo is decoded (frame $it)", shows("Arrival"))
            assertTrue("never the new title's name in text", !shows("Dune"))
        }
        assertEquals("the stage picture still the old title's", 1, shown.value?.item?.id)
        // The logo is ready: the change plays. Every frame shows exactly one block; the new one comes as its logo.
        art.waiting.complete(Unit)
        compose.mainClock.autoAdvance = false
        var sawLogo = false
        var pictureWithText = false
        var both = 0
        repeat(40) {
            compose.mainClock.advanceTimeByFrame()
            val old = shows("Arrival")
            val new = showsLogo("Dune")
            assertTrue("never an empty box (frame $it)", old || new)
            if (old && new) both++
            assertTrue("the blocks cross only briefly (frame $it)", both <= 4)
            assertTrue("never the new title's name in text (frame $it)", !shows("Dune"))
            // The stage picture's cross-fade starts with the text's change: while the old text is going.
            pictureWithText = pictureWithText || (old && shown.value?.item?.id == 2)
            sawLogo = sawLogo || new
        }
        assertTrue("the logo came in", sawLogo)
        assertTrue("the stage picture moved on as the old text faded, not after", pictureWithText)
        assertEquals("the stage shows the new title", 2, shown.value?.item?.id)
        compose.mainClock.autoAdvance = true
    }

    @Test
    fun theFirstTitleShowsAtOnceAndItsLogoFadesInNeverItsName() {
        val art = SlowArt()
        val dune = hero(logo = false).copy(id = 2, title = "Dune", artwork = Artwork(logo = "/dune-logo.png", backdrop = "/dune.png"))
        val state = androidx.compose.runtime.mutableStateOf<com.snacks.player.tv.ui.home.HeroModel?>(com.snacks.player.tv.ui.home.HeroModel.of(dune, 0L))
        compose.setContent { Box(Modifier.testTag("home-hero")) { com.snacks.player.tv.ui.home.HeroStack("http://snacks.test", state, null, art) } }
        compose.mainClock.advanceTimeBy(300)
        // The stage has just appeared, the logo is still decoding: the block is there (its facts), its logo's box empty.
        assertTrue("the block shows at once", shows("PG-13"))
        assertTrue("never the name while it has a logo", !shows("Dune"))
        // The same title again (focus lands on its card): nothing starts over.
        compose.runOnUiThread { state.value = com.snacks.player.tv.ui.home.HeroModel.of(dune, 0L) }
        compose.mainClock.advanceTimeBy(300)
        assertEquals("one request for its logo", 1, art.calls)
        art.waiting.complete(Unit)
        compose.mainClock.advanceTimeBy(500)
        assertTrue("its logo came in", showsLogo("Dune"))
        assertTrue("still never the name", !shows("Dune"))
        assertEquals(1, art.calls)
    }

    @Test
    fun aLogoThatWillNotLoadShowsTheNameInstead() {
        val art = SlowArt().apply { fail = true }
        heroChange(art, androidx.compose.runtime.mutableStateOf(null))
        art.waiting.complete(Unit)
        compose.mainClock.advanceTimeBy(800)
        assertTrue("the name, as the logo will not load", shows("Dune"))
        assertTrue("and the old title has gone", !shows("Arrival"))
    }

    @Test
    fun theRowsAppearAroundTheRowFocusReturnsToFirst() {
        val ids = listOf("continue", "movies", "shows", "mine", "scifi")
        assertEquals(0, com.snacks.player.tv.ui.home.anchorRow(ids, null))
        assertEquals(2, com.snacks.player.tv.ui.home.anchorRow(ids, "row:shows:3:812"))
        assertEquals(0, com.snacks.player.tv.ui.home.anchorRow(ids, "grid:812"))
        assertEquals(listOf(0, 1, 2, 3, 4), com.snacks.player.tv.ui.home.revealOrder(5, 0))
        assertEquals(listOf(2, 3, 1, 4, 0), com.snacks.player.tv.ui.home.revealOrder(5, 2))
        assertEquals(listOf(4, 3, 0, 1, 2), com.snacks.player.tv.ui.home.revealOrder(5, 4))
    }

    @Test
    fun homeComingBackShowsAtOnceOnlyTheRowsOnTheScreen() {
        val Landscape = com.snacks.player.tv.ui.home.HomeFit.Kind.Landscape
        val Poster = com.snacks.player.tv.ui.home.HomeFit.Kind.Poster
        val kinds = listOf(Landscape, Poster, Poster, Poster, Poster)
        // The rail under the stage (its buttons hidden): 282 dp of the 540 dp screen.
        val rail = 282.dp
        fun onScreen(settles: Int?, scroll: androidx.compose.ui.unit.Dp = 0.dp) = com.snacks.player.tv.ui.home.onScreenRows(kinds, settles, scroll, rail)
        // At the top (focus coming back to the bar, or to the first row): the first row and the one peeking below it.
        assertEquals(setOf(0, 1), onScreen(null))
        assertEquals(setOf(0, 1), onScreen(0))
        // Focus coming back to the third row: it settles at the pivot, the fourth peeks below; the second has rolled up out.
        assertEquals(setOf(2, 3), onScreen(2))
        // The last row: nothing below it to peek.
        assertEquals(setOf(4), onScreen(4))
        // The rail kept where it was (a tab and back): the rows at that scroll.
        assertEquals(setOf(1, 2), onScreen(null, 160.dp))
    }

    /** Hero art that only notes which stage pictures were asked for ahead, and when. */
    private class AheadArt : com.snacks.player.tv.ui.home.HeroArt {
        val pictures: MutableList<Pair<String, Long>> = java.util.Collections.synchronizedList(mutableListOf())
        override fun ready(url: String): androidx.compose.ui.graphics.ImageBitmap? = null
        override fun failed(url: String) = true
        override suspend fun logo(url: String, ahead: Boolean): androidx.compose.ui.graphics.ImageBitmap? = null
        override suspend fun picture(request: coil.request.ImageRequest, ahead: Boolean) {
            pictures += request.data.toString() to System.nanoTime()
        }
        override suspend fun pictureAhead(url: String) {}
        override suspend fun text(model: com.snacks.player.tv.ui.home.HeroModel, ahead: Boolean) {}
    }

    @Test
    fun withAheadvertTheFourPicturesGoToTheNearestTitlesThatHaveOneAllInOneStillMoment() {
        val context = org.robolectric.RuntimeEnvironment.getApplication()
        // The title on screen, then (publishAhead's order) the cards Down, Up, Right and Left land on, the card after Down's
        // and after Up's, the second card right and left: some test titles have no stage picture at all.
        val hasPicture = listOf(true, false, true, false, true, true, false, true, true)
        val items = hasPicture.mapIndexed { i, has ->
            hero(logo = false).copy(id = 100 + i, artwork = Artwork(backdrop = if (has) "/b${100 + i}.png" else null))
        }
        val art = AheadArt()
        PerfSwitches.apply(true, "aheadvert")
        try {
            kotlinx.coroutines.runBlocking {
                com.snacks.player.tv.ui.home.keepHeroArtAhead(
                    art, "http://snacks.test", items, busy = { false },
                    picture = { model -> model.backdrop?.let { coil.request.ImageRequest.Builder(context).data(it).build() } },
                    pictures = com.snacks.player.tv.ui.home.StagePictures.COUNT, pictureFrom = 1,
                    nearest = com.snacks.player.tv.ui.home.AHEAD_VERT_NEAREST, disk = 0,
                )
            }
        } finally {
            PerfSwitches.apply(true, "")
        }
        // Not the title on screen (its picture is shown), none for a title without one: Up, Left, Down's next, Right 2.
        assertEquals(listOf("/b102.png", "/b104.png", "/b105.png", "/b107.png"), art.pictures.map { it.first })
        // One wait for a still Home, then back to back (a wait per piece would put 700 ms between pictures).
        val apart = (art.pictures.last().second - art.pictures.first().second) / 1_000_000
        assertTrue("the four pictures were asked for $apart ms apart", apart < 300)
    }

    @Test
    fun aRoundTilesLiftShadowFollowsItsCircle() {
        // The avatar (20 dp), the profile circles (96 dp) and the cast circles (116 dp) cast from a 64-sided outline.
        assertTrue(com.snacks.player.tv.ui.shadowShapeFor(androidx.compose.foundation.shape.CircleShape) === com.snacks.player.tv.ui.RoundShadowShape)
        val card = androidx.compose.foundation.shape.RoundedCornerShape(10.dp)
        assertTrue("other tiles cast their own shape", com.snacks.player.tv.ui.shadowShapeFor(card) === card)
        for (px in listOf(40f, 192f, 232f)) {
            val corners = com.snacks.player.tv.ui.RoundShadowShape.corners(androidx.compose.ui.geometry.Size(px, px))
            assertEquals(64, corners.size)
            val centre = androidx.compose.ui.geometry.Offset(px / 2, px / 2)
            corners.forEach { assertEquals("on the circle", px / 2, (it - centre).getDistance(), 0.01f) }
            // Convex (every corner turns the same way), and each side within half a pixel of the arc it stands for.
            corners.indices.forEach { i ->
                val a = corners[i]
                val b = corners[(i + 1) % corners.size]
                val c = corners[(i + 2) % corners.size]
                assertTrue("turns one way at corner $i", (b.x - a.x) * (c.y - b.y) - (b.y - a.y) * (c.x - b.x) > 0f)
            }
            assertTrue("the polygon stays within half a pixel of the circle", px / 2 * (1 - kotlin.math.cos(Math.PI / 64)) < 0.5)
        }
        val outline = com.snacks.player.tv.ui.RoundShadowShape.createOutline(
            androidx.compose.ui.geometry.Size(40f, 40f), androidx.compose.ui.unit.LayoutDirection.Ltr, androidx.compose.ui.unit.Density(2f),
        )
        assertTrue("cast from the polygon itself", outline is androidx.compose.ui.graphics.Outline.Generic)
    }

    @Test
    fun aGridComposedAheadKeepsItsCardsWhenItMovesOnScreen() {
        // (Timing builds, `tabahead`:) a grid composed and measured where it is never placed, then moved onto the screen:
        // its cards are not composed again.
        var cards = 0
        val onScreen = androidx.compose.runtime.mutableStateOf(false)
        compose.setContent {
            val grid = androidx.compose.runtime.remember {
                androidx.compose.runtime.movableContentOf {
                    androidx.compose.foundation.lazy.grid.LazyVerticalGrid(columns = androidx.compose.foundation.lazy.grid.GridCells.Fixed(6)) {
                        items(24) {
                            androidx.compose.runtime.DisposableEffect(Unit) {
                                cards++
                                onDispose { }
                            }
                            Box(Modifier.fillMaxWidth().aspectRatio(2f / 3f))
                        }
                    }
                }
            }
            androidx.compose.ui.layout.Layout(
                content = {
                    // As Home lays it out: the page (a tab's grid, or the stage while Home shows) and then, always there,
                    // the place where the tabs' grids are composed ahead.
                    if (onScreen.value) Box(Modifier.fillMaxWidth().height(540.dp)) { grid() } else Box(Modifier.fillMaxWidth().height(540.dp))
                    Box { if (!onScreen.value) grid() }
                },
            ) { measurables, constraints ->
                val shown = measurables[0].measure(constraints)
                measurables[1].measure(constraints)
                layout(constraints.maxWidth, constraints.maxHeight) { shown.place(0, 0) }
            }
        }
        compose.waitForIdle()
        val ahead = cards
        assertTrue("composed ahead ($ahead cards)", ahead > 0)
        compose.runOnIdle { onScreen.value = true }
        compose.waitForIdle()
        assertEquals("no card composed again", ahead, cards)
        // And back off the screen (the tab left): kept, still not built again.
        compose.runOnIdle { onScreen.value = false }
        compose.waitForIdle()
        assertEquals("kept as it leaves the screen", ahead, cards)
    }

    @Test
    fun aGridsPostersAreMadeAheadAtTheSizesItsColumnsLayThemOut() {
        // A tab's grid (six columns over 48 dp gutters, 10 dp apart) across the screen: each poster's box, as the grid lays
        // it out, is the size its picture is decoded at ahead of time (gridCells, and the card's 2:3 height).
        val sizes = java.util.concurrent.ConcurrentHashMap<Int, androidx.compose.ui.unit.IntSize>()
        var width = 0
        compose.setContent {
            androidx.compose.foundation.lazy.grid.LazyVerticalGrid(
                columns = androidx.compose.foundation.lazy.grid.GridCells.Fixed(6),
                contentPadding = androidx.compose.foundation.layout.PaddingValues(start = 48.dp, end = 48.dp),
                horizontalArrangement = androidx.compose.foundation.layout.Arrangement.spacedBy(10.dp),
                modifier = Modifier.fillMaxWidth().onSizeChanged { width = it.width },
            ) {
                items(12) { index ->
                    Box(Modifier.fillMaxWidth().aspectRatio(2f / 3f).onSizeChanged { sizes[index] = it })
                }
            }
        }
        compose.waitForIdle()
        val (gutter, gap) = with(compose.density) { 48.dp.roundToPx() to 10.dp.roundToPx() }
        val columns = com.snacks.player.tv.ui.gridCells(width - 2 * gutter, 6, gap)
        (0 until 12).forEach { index ->
            val w = columns[index % 6]
            assertEquals("poster $index", androidx.compose.ui.unit.IntSize(w, Math.round(w / (2f / 3f))), sizes[index])
        }
    }
}
