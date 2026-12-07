package com.snacks.player.tv

import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.aspectRatio
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.LazyListState
import androidx.compose.foundation.lazy.LazyRow
import androidx.compose.foundation.lazy.rememberLazyListState
import androidx.compose.runtime.getValue
import androidx.compose.runtime.setValue
import androidx.compose.ui.Modifier
import androidx.compose.ui.input.key.Key
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.focus.focusRequester
import androidx.compose.ui.focus.focusProperties
import androidx.compose.ui.test.onLast
import androidx.compose.ui.focus.onFocusChanged
import androidx.compose.ui.test.ExperimentalTestApi
import androidx.compose.ui.test.assertIsFocused
import androidx.compose.ui.test.assertIsNotFocused
import androidx.compose.ui.test.isFocused
import androidx.compose.ui.test.junit4.createComposeRule
import androidx.compose.ui.test.onNodeWithTag
import androidx.compose.ui.test.onRoot
import androidx.compose.ui.test.performKeyInput
import androidx.compose.ui.test.pressKey
import androidx.compose.ui.test.performKeyPress
import androidx.compose.ui.draw.drawWithContent
import androidx.compose.foundation.gestures.animateScrollBy
import kotlinx.coroutines.launch
import androidx.compose.ui.test.requestFocus
import androidx.compose.ui.unit.dp
import androidx.tv.material3.Text
import com.snacks.player.tv.ui.FocusSurface
import com.snacks.player.tv.ui.PageItem
import com.snacks.player.tv.ui.PageList
import com.snacks.player.tv.ui.PageScrollPolicy
import com.snacks.player.tv.ui.PillButton
import com.snacks.player.tv.ui.pressGuard
import androidx.compose.foundation.interaction.collectIsPressedAsState
import com.snacks.player.tv.ui.TopBar
import com.snacks.player.tv.ui.home.Tab
import com.snacks.player.tv.ui.rememberPageScroll
import com.snacks.player.tv.ui.fadeTopEdge
import com.snacks.player.tv.ui.SecondSlotRow
import com.snacks.player.tv.ui.rememberRowEntry
import com.snacks.player.tv.ui.rowEntry
import com.snacks.player.tv.ui.rowCard
import androidx.compose.foundation.focusable
import com.snacks.player.tv.ui.buttonRow
import com.snacks.player.tv.ui.initialFocus
import com.snacks.player.tv.ui.focusHandle
import com.snacks.player.tv.ui.requestFocusIfAttached
import com.snacks.player.tv.ui.returnFocus
import androidx.compose.ui.test.onNodeWithText
import com.snacks.player.tv.ui.restoreFocus
import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Rule
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.RobolectricTestRunner
import org.robolectric.annotation.Config

/** Up and Down move between a page's sections, and the page shows its top for its first section. */
@RunWith(RobolectricTestRunner::class)
@Config(qualifiers = "w960dp-h540dp-xhdpi")
@OptIn(ExperimentalTestApi::class)
class PageNavigationTest {
    @get:Rule
    val compose = createComposeRule()

    /** Rows of 16:9 tiles as Home lays them out: a lit tile rises; Down must still go to the row below. */
    private fun tileRows(rows: Int, columns: Int) {
        compose.setContent {
            LazyColumn(Modifier.fillMaxSize()) {
                for (r in 0 until rows) {
                    item(key = "row$r") {
                        Column {
                            Text("Row $r", modifier = Modifier.padding(start = 60.dp))
                            LazyRow(contentPadding = androidx.compose.foundation.layout.PaddingValues(horizontal = 60.dp, vertical = 12.dp)) {
                                for (c in 0 until columns) {
                                    item(key = "r${r}c$c") {
                                        FocusSurface(
                                            onClick = {},
                                            focusedScale = 1.06f,
                                            modifier = Modifier.padding(end = 12.dp).width(200.dp).aspectRatio(16f / 9f).testTag("r${r}c$c"),
                                        ) { Box(Modifier.fillMaxSize()) }
                                    }
                                }
                            }
                        }
                    }
                }
            }
        }
    }

    @Test
    fun downFromALitTileGoesToTheRowBelowInItsColumn() {
        tileRows(rows = 3, columns = 5)
        compose.onNodeWithTag("r0c1").requestFocus()
        compose.mainClock.advanceTimeBy(600)
        compose.onNodeWithTag("r0c1").performKeyInput { pressKey(Key.DirectionDown) }
        compose.mainClock.advanceTimeBy(600)
        compose.onNodeWithTag("r1c1").assertIsFocused()
        compose.onNodeWithTag("r1c1").performKeyInput { pressKey(Key.DirectionDown) }
        compose.mainClock.advanceTimeBy(600)
        compose.onNodeWithTag("r2c1").assertIsFocused()
        compose.onNodeWithTag("r2c1").performKeyInput { pressKey(Key.DirectionUp) }
        compose.mainClock.advanceTimeBy(600)
        compose.onNodeWithTag("r1c1").assertIsFocused()
    }

    /** A title page: the top bar over a header whose buttons are the first section, then sections of tiles. */
    private fun page(list: () -> LazyListState) {
        compose.setContent {
            val state = rememberLazyListState()
            val pageTop = androidx.compose.runtime.remember { androidx.compose.ui.focus.FocusRequester() }
            holder = state
            Box(Modifier.fillMaxSize()) {
                val scroll = rememberPageScroll(state)
                PageList {
                    LazyColumn(Modifier.fillMaxSize(), state = state) {
                        item(key = "header") {
                            PageItem(scroll, 0, first = true) {
                                Column(Modifier.fillMaxWidth().height(436.dp).padding(start = 60.dp, top = 78.dp)) {
                                    Spacer(Modifier.height(240.dp))
                                    Text("The logo and the overview", modifier = Modifier.testTag("logo"))
                                    Row(Modifier.focusHandle(pageTop).buttonRow()) {
                                        PillButton("Play", onClick = {}, primary = true, modifier = Modifier.testTag("play"))
                                        PillButton("Trailer", onClick = {}, modifier = Modifier.testTag("trailer"))
                                    }
                                }
                            }
                        }
                        for (s in 1..4) {
                            item(key = "section$s") {
                                PageItem(scroll, s) {
                                    Column(Modifier.padding(vertical = 10.dp)) {
                                        Text("Section $s", modifier = Modifier.padding(start = 60.dp))
                                        LazyRow(contentPadding = androidx.compose.foundation.layout.PaddingValues(horizontal = 60.dp, vertical = 12.dp)) {
                                            for (c in 0 until 4) {
                                                item {
                                                    FocusSurface(onClick = {}, focusedScale = 1.06f, modifier = Modifier.padding(end = 12.dp).size(109.dp).testTag("s${s}c$c")) { Box(Modifier.fillMaxSize()) }
                                                }
                                            }
                                        }
                                    }
                                }
                            }
                        }
                    }
                }
                TopBar(Tab.Movies, {}, null, {}, false, {}, {}, {}, down = pageTop)
            }
        }
        list()
    }

    private var holder: LazyListState? = null

    /** The focused node's tag or text, for a failure message. */
    private fun focusedName(): String = runCatching {
        val node = compose.onNode(isFocused()).fetchSemanticsNode()
        val tag = node.config.getOrElseNullable(androidx.compose.ui.semantics.SemanticsProperties.TestTag) { null }
        val text = node.config.getOrElseNullable(androidx.compose.ui.semantics.SemanticsProperties.Text) { null }?.joinToString { it.text }
        tag ?: text ?: "node ${node.id}"
    }.getOrElse { "nothing" }

    private fun assertFocused(tag: String) {
        assertEquals("focus", tag, focusedName())
    }

    @Test
    fun downAndUpWalkEverySectionAndTheFirstShowsThePageTop() {
        page { holder!! }
        compose.onNodeWithTag("play").requestFocus()
        compose.mainClock.advanceTimeBy(600)
        for (s in 1..4) {
            compose.onNode(isFocused()).performKeyInput { pressKey(Key.DirectionDown) }
            compose.mainClock.advanceTimeBy(800)
            assertFocused("s${s}c0")
        }
        assertTrue("the page scrolled down with the sections", holder!!.firstVisibleItemIndex > 0 || holder!!.firstVisibleItemScrollOffset > 0)
        for (s in 3 downTo 1) {
            compose.onNode(isFocused()).performKeyInput { pressKey(Key.DirectionUp) }
            compose.mainClock.advanceTimeBy(800)
            assertFocused("s${s}c0")
        }
        compose.onNode(isFocused()).performKeyInput { pressKey(Key.DirectionUp) }
        compose.mainClock.advanceTimeBy(800)
        assertFocused("play")
        // The first section: the page is at its very top, so the logo and the overview are whole.
        assertEquals(0, holder!!.firstVisibleItemIndex)
        assertEquals(0, holder!!.firstVisibleItemScrollOffset)
    }

    @Test
    fun movingBetweenTheHeroButtonsNeverScrollsThePage() {
        page { holder!! }
        compose.onNodeWithTag("play").requestFocus()
        compose.mainClock.advanceTimeBy(600)
        compose.onNodeWithTag("play").performKeyInput { pressKey(Key.DirectionRight) }
        compose.mainClock.advanceTimeBy(600)
        compose.onNodeWithTag("trailer").assertIsFocused()
        compose.onNodeWithTag("trailer").performKeyInput { pressKey(Key.DirectionLeft) }
        compose.mainClock.advanceTimeBy(600)
        assertFocused("play")
        assertEquals(0, holder!!.firstVisibleItemIndex)
        assertEquals(0, holder!!.firstVisibleItemScrollOffset)
    }

    @Test
    fun aTabChosenInTheTopBarKeepsFocusWhileThePageBelowChanges() {
        var tab by androidx.compose.runtime.mutableStateOf(Tab.Home)
        compose.setContent {
            com.snacks.player.tv.ui.home.HomeLayout(
                bar = { TopBar(tab, { tab = it }, null, {}, false, {}, {}, {}) },
                // Home's stage while Home is chosen, a tab's page otherwise (as HomeScreen lays them out).
                stage = if (tab != Tab.Home) null else { { Box(Modifier.fillMaxWidth().weight(1f)) { PillButton("Resume", onClick = {}) } } },
                page = { Box(Modifier.fillMaxWidth().weight(1f)) { Text("${tab.label} grid") } },
            )
        }
        compose.onNode(androidx.compose.ui.test.hasText("Movies")).requestFocus()
        compose.mainClock.advanceTimeBy(300)
        compose.onNode(androidx.compose.ui.test.hasText("Movies")).performKeyInput { pressKey(Key.DirectionCenter) }
        compose.mainClock.advanceTimeBy(600)
        assertEquals(Tab.Movies, tab)
        compose.onNode(androidx.compose.ui.test.hasText("Movies")).assertIsFocused()
        // And back: Left to Home, Select, and the bar still holds focus over the stage.
        compose.onNode(isFocused()).performKeyInput { pressKey(Key.DirectionLeft) }
        compose.mainClock.advanceTimeBy(300)
        compose.onNode(isFocused()).performKeyInput { pressKey(Key.DirectionCenter) }
        compose.mainClock.advanceTimeBy(600)
        assertEquals(Tab.Home, tab)
        compose.onNode(androidx.compose.ui.test.hasText("Home")).assertIsFocused()
    }

    @Test
    fun upFromTheFirstSectionReachesTheTopBar() {
        page { holder!! }
        compose.onNodeWithTag("play").requestFocus()
        compose.mainClock.advanceTimeBy(600)
        compose.onNodeWithTag("play").performKeyInput { pressKey(Key.DirectionUp) }
        compose.mainClock.advanceTimeBy(600)
        val focused = compose.onNode(isFocused()).fetchSemanticsNode()
        val text = focused.config.getOrElseNullable(androidx.compose.ui.semantics.SemanticsProperties.Text) { null }?.joinToString { it.text } ?: ""
        assertTrue("focus went to a top-bar tab, not '$text'", Tab.entries.any { text.contains(it.label) })
        // Down from the bar returns to the button that was current.
        compose.onNode(isFocused()).performKeyInput { pressKey(Key.DirectionDown) }
        compose.mainClock.advanceTimeBy(600)
        assertFocused("play")
    }

    @Test
    fun aRowOfAColumnComesIntoViewWithTheRowAfterIt() {
        lateinit var state: LazyListState
        compose.setContent {
            state = rememberLazyListState()
            val scroll = rememberPageScroll(state)
            PageList {
                LazyColumn(Modifier.fillMaxSize(), state = state) {
                    item(key = "header") {
                        PageItem(scroll, 0, first = true) {
                            Column(Modifier.fillMaxWidth().height(380.dp).padding(start = 60.dp, top = 300.dp)) {
                                PillButton("Play", onClick = {}, modifier = Modifier.testTag("play"))
                            }
                        }
                    }
                    for (r in 1..6) {
                        item(key = "row$r") {
                            PageItem(scroll, r, kind = PageScrollPolicy.Kind.Row) {
                                FocusSurface(onClick = {}, focusedScale = 1f, modifier = Modifier.padding(horizontal = 51.dp, vertical = 2.dp).fillMaxWidth().height(96.dp).testTag("row$r")) { Box(Modifier.fillMaxSize()) }
                            }
                        }
                    }
                }
            }
        }
        compose.onNodeWithTag("play").requestFocus()
        compose.mainClock.advanceTimeBy(600)
        compose.onNodeWithTag("play").performKeyInput { pressKey(Key.DirectionDown) }
        compose.mainClock.advanceTimeBy(1000)
        assertFocused("row1")
        // Row 1 and the row after it are both inside the screen (540 dp, less 16 dp at the foot).
        val second = compose.onNodeWithTag("row2").fetchSemanticsNode().boundsInRoot
        val height = compose.onRoot().fetchSemanticsNode().boundsInRoot.height
        assertTrue("row 2 ends at ${second.bottom} of $height", second.bottom <= height)
    }

    @Test
    fun thePagePolicyShowsTheTopForTheFirstSectionAndSettlesTheOthersUnderTheBar() {
        val bandTop = 122f
        val bandBottom = 1048f
        assertEquals(PageScrollPolicy.Move.Top, PageScrollPolicy.move(true, PageScrollPolicy.Kind.Section, 700f, 900f, bandTop, bandBottom))
        assertEquals(PageScrollPolicy.Move.Stay, PageScrollPolicy.move(false, PageScrollPolicy.Kind.Section, 300f, 700f, bandTop, bandBottom))
        // Below the band (Down into it) or above it (Up into it): its top settles at the band's top.
        assertEquals(PageScrollPolicy.Move.By(878f), PageScrollPolicy.move(false, PageScrollPolicy.Kind.Section, 1000f, 1400f, bandTop, bandBottom))
        assertEquals(PageScrollPolicy.Move.By(-222f), PageScrollPolicy.move(false, PageScrollPolicy.Kind.Section, -100f, 300f, bandTop, bandBottom))
        // A row of a long column: the least scroll that brings it inside.
        assertEquals(PageScrollPolicy.Move.By(52f), PageScrollPolicy.move(false, PageScrollPolicy.Kind.Row, 900f, 1100f, bandTop, bandBottom))
        assertEquals(PageScrollPolicy.Move.By(-22f), PageScrollPolicy.move(false, PageScrollPolicy.Kind.Row, 100f, 300f, bandTop, bandBottom))
    }

    @Test
    fun aPageMovesOnlyAsFarAsTheCurrentRowNeedsAndKeepsWhatIsAboveInView() {
        // Walk down a column of rows: the current row (and the one after it) come inside the band, and the row above
        // stays on screen where it is; nothing is pushed out whole or hidden.
        lateinit var state: LazyListState
        compose.setContent {
            state = rememberLazyListState()
            val scroll = rememberPageScroll(state)
            PageList {
                LazyColumn(Modifier.fillMaxSize().fadeTopEdge(state.canScrollBackward, 44.dp), state = state) {
                    item(key = "header") {
                        PageItem(scroll, 0, first = true) {
                            Column(Modifier.fillMaxWidth().height(380.dp).padding(start = 60.dp, top = 300.dp)) {
                                PillButton("Play", onClick = {}, modifier = Modifier.testTag("play"))
                            }
                        }
                    }
                    for (r in 1..14) {
                        item(key = "row$r") {
                            PageItem(scroll, r, kind = PageScrollPolicy.Kind.Row) {
                                FocusSurface(onClick = {}, focusedScale = 1f, modifier = Modifier.padding(horizontal = 51.dp, vertical = 2.dp).fillMaxWidth().height(96.dp).testTag("row$r")) { Box(Modifier.fillMaxSize()) }
                            }
                        }
                    }
                }
            }
        }
        compose.onNodeWithTag("play").requestFocus()
        compose.mainClock.advanceTimeBy(600)
        for (r in 1..7) {
            compose.onNode(isFocused()).performKeyInput { pressKey(Key.DirectionDown) }
            compose.mainClock.advanceTimeBy(1000)
            assertFocused("row$r")
            val info = state.layoutInfo
            val current = info.visibleItemsInfo.first { it.key == "row$r" }
            val top = current.offset - info.viewportStartOffset
            assertTrue("row $r starts inside the band ($top px)", top >= 121)
            assertTrue("row $r ends above the bottom margin", top + current.size <= info.viewportEndOffset - info.viewportStartOffset - 64 + 1)
            if (r >= 2) {
                val above = info.visibleItemsInfo.firstOrNull { it.key == "row${r - 1}" }
                assertTrue("row ${r - 1} is still on screen above row $r", above != null && above.offset - info.viewportStartOffset + above.size > 0)
            }
        }
    }

    /** A row of [count] cards 138 dp wide, 12 dp apart, from the 60 dp gutter, under the second-slot rule. */
    private fun shelf(count: Int, row: (LazyListState) -> Unit = {}) {
        compose.setContent {
            val state = rememberLazyListState()
            row(state)
            Box(Modifier.fillMaxSize()) {
                SecondSlotRow(card = 138.dp, gap = 12.dp) {
                    LazyRow(
                        state = state,
                        modifier = Modifier.testTag("row"),
                        contentPadding = androidx.compose.foundation.layout.PaddingValues(horizontal = 60.dp, vertical = 8.dp),
                        horizontalArrangement = androidx.compose.foundation.layout.Arrangement.spacedBy(12.dp),
                    ) {
                        items(count) { c ->
                            FocusSurface(onClick = {}, focusedScale = 1.06f, modifier = Modifier.width(138.dp).aspectRatio(2f / 3f).testTag("c$c")) { Box(Modifier.fillMaxSize()) }
                        }
                    }
                }
            }
        }
    }

    /** A card's centre in px (the same whether it rests at ×.94 or is current at full size). Slot k starts at 120 + 300 k. */
    private fun centre(tag: String): Float = compose.onNodeWithTag(tag).fetchSemanticsNode().boundsInRoot.center.x

    private fun slot(k: Int): Float = 120f + 300f * k + 138f

    /**
     * Where a card of a row comes to rest under the second-slot rule, worked out from what a lazy row reports of its
     * visible cards ([com.snacks.player.tv.ui.rowRoom], [com.snacks.player.tv.ui.stillToTravel]): its slot, or where the
     * row stops at its start or its end, from any scroll the row is at; in a row that fits, where it is. Checked against
     * the row's scroll itself (the rule's scroll cut to the row's ends), for its first, second, middle and last two cards.
     */
    @Test
    fun aRowsCardComesToRestInItsSlotOrWhereTheRowStops() {
        val gutter = 120
        val card = 422
        val gap = 24
        val stride = card + gap
        val viewport = 1920
        val slot = (gutter + stride).toFloat()
        // The row's content area (its viewport less its padding at both ends), as LazyListLayoutInfo measures offsets.
        val inner = viewport - gutter * 2
        for (count in listOf(60, 9, 4, 3)) {
            val most = maxOf(0, count * stride - gap - inner)
            for (scroll in listOf(0, 37, stride * 2 + 13, most / 2, most).filter { it in 0..most }.distinct()) {
                val offsets = (0 until count).map { it * stride - scroll }
                val shown = (0 until count).filter { offsets[it] + card > -gutter && offsets[it] < inner + gutter }
                val first = shown.first()
                val last = shown.last()
                val (back, forward) = com.snacks.player.tv.ui.rowRoom(first, offsets[first], last, offsets[last] + card, count, stride, inner)
                for (index in listOf(0, 1, count / 2, count - 2, count - 1).filter { it in 0 until count }.distinct()) {
                    val edge = (gutter + offsets[index]).toFloat()
                    val target = (scroll + (edge - slot)).coerceIn(0f, most.toFloat())
                    val rests = edge - (target - scroll)
                    val worked = edge + com.snacks.player.tv.ui.stillToTravel(edge, slot, back, forward)
                    assertEquals("$count cards, scrolled $scroll: card $index rests at", rests, worked, 0.01f)
                }
            }
        }
    }

    /**
     * The cards (or a grid's lines) a list keeps ready: the [com.snacks.player.tv.ui.NearPrefetch] window, the ones beyond
     * the edge it last moved towards, nearest first, never past its ends.
     */
    @Test
    fun aListKeepsReadyTheCardsBeyondTheEdgeItLastMovedTowards() {
        assertEquals(listOf(8, 9), com.snacks.player.tv.ui.nearIndices(2, 7, 60, 2, forward = true))
        assertEquals(listOf(1, 0), com.snacks.player.tv.ui.nearIndices(2, 7, 60, 2, forward = false))
        assertEquals(listOf(59), com.snacks.player.tv.ui.nearIndices(50, 58, 60, 2, forward = true))
        assertEquals(emptyList<Int>(), com.snacks.player.tv.ui.nearIndices(52, 59, 60, 2, forward = true))
        assertEquals(emptyList<Int>(), com.snacks.player.tv.ui.nearIndices(0, 5, 60, 2, forward = false))
        assertEquals(listOf(4), com.snacks.player.tv.ui.nearIndices(0, 3, 5, 1, forward = true))
    }

    @Test
    fun theCurrentCardSettlesInTheSecondSlotWithTheOneBeforePeekingAtTheLeft() {
        shelf(12)
        compose.onNodeWithTag("c0").requestFocus()
        compose.mainClock.advanceTimeBy(600)
        // At the row's start the first card sits on the gutter (60 dp = 120 px) and the second card is already in the
        // second slot: Right to it never moves the row.
        assertEquals(slot(0), centre("c0"), 2f)
        compose.onNode(isFocused()).performKeyInput { pressKey(Key.DirectionRight) }
        compose.mainClock.advanceTimeBy(800)
        assertFocused("c1")
        assertEquals(slot(0), centre("c0"), 2f)
        // Further right, the current card settles in the second slot (60 + 138 + 12 = 210 dp = 420 px): the card before it
        // on the gutter, and the one before that peeking in at the screen's left edge.
        for (step in 2..4) {
            compose.onNode(isFocused()).performKeyInput { pressKey(Key.DirectionRight) }
            compose.mainClock.advanceTimeBy(800)
        }
        assertFocused("c4")
        assertEquals(slot(1), centre("c4"), 2f)
        assertEquals(slot(0), centre("c3"), 2f)
        val peek = compose.onNodeWithTag("c2").fetchSemanticsNode().boundsInRoot
        // Its last 48 dp (96 px) show at the screen's left edge (the semantics bounds are cut at the edge).
        assertEquals("the card two before peeks in at the left (${peek.left}..${peek.right})", 96f, peek.right, 3f)
        // Back left, the row follows so the current card is in the second slot again.
        compose.onNode(isFocused()).performKeyInput { pressKey(Key.DirectionLeft) }
        compose.mainClock.advanceTimeBy(800)
        assertFocused("c3")
        assertEquals(slot(1), centre("c3"), 2f)
        // At the row's end the row stops with its last card at the end gutter (no empty room after it).
        for (step in 4..11) {
            compose.onNode(isFocused()).performKeyInput { pressKey(Key.DirectionRight) }
            compose.mainClock.advanceTimeBy(800)
        }
        assertFocused("c11")
        assertEquals(1800f, compose.onNodeWithTag("c11").fetchSemanticsNode().boundsInRoot.right, 2f)
    }

    @Test
    fun aRowThatFitsOnScreenNeverMoves() {
        shelf(5)
        compose.onNodeWithTag("c0").requestFocus()
        compose.mainClock.advanceTimeBy(600)
        for (step in 1..4) {
            compose.onNode(isFocused()).performKeyInput { pressKey(Key.DirectionRight) }
            compose.mainClock.advanceTimeBy(800)
            assertEquals("after $step moves", slot(0), centre("c0"), 2f)
        }
        assertFocused("c4")
    }

    /** Two rows of cards (each with the row-entry rule) and a wide About section below, as on a title page. */
    private fun rowsAndAbout(states: MutableList<LazyListState>) {
        compose.setContent {
            Column(Modifier.fillMaxSize()) {
                for (r in 0..1) {
                    val state = rememberLazyListState()
                    androidx.compose.runtime.SideEffect { if (states.size <= r) states.add(state) }
                    com.snacks.player.tv.ui.FocusGroup { group ->
                        SecondSlotRow(card = 138.dp, gap = 12.dp) {
                            val entry = rememberRowEntry()
                            LazyRow(
                                state = state,
                                modifier = group.then(Modifier.rowEntry(entry)),
                                contentPadding = androidx.compose.foundation.layout.PaddingValues(horizontal = 60.dp, vertical = 8.dp),
                                horizontalArrangement = androidx.compose.foundation.layout.Arrangement.spacedBy(12.dp),
                            ) {
                                items(10) { c ->
                                    FocusSurface(
                                        onClick = {}, focusedScale = 1.06f,
                                        modifier = Modifier.rowCard(entry, c).width(138.dp).height(80.dp).testTag("r${r}c$c"),
                                    ) { Box(Modifier.fillMaxSize()) }
                                }
                            }
                        }
                    }
                }
                Box(Modifier.padding(horizontal = 44.dp).fillMaxWidth().height(120.dp).testTag("about").focusable())
            }
        }
    }


    @Test
    fun upFromAboutBackIntoARowLandsOnItsLastCardAndLeavesItsScrollAlone() {
        val states = mutableListOf<LazyListState>()
        rowsAndAbout(states)
        compose.onNodeWithTag("r1c5").requestFocus()
        compose.mainClock.advanceTimeBy(800)
        val index = states[1].firstVisibleItemIndex
        val offset = states[1].firstVisibleItemScrollOffset
        compose.onNode(isFocused()).performKeyInput { pressKey(Key.DirectionDown) }
        compose.mainClock.advanceTimeBy(800)
        assertFocused("about")
        compose.onNode(isFocused()).performKeyInput { pressKey(Key.DirectionUp) }
        compose.mainClock.advanceTimeBy(800)
        assertFocused("r1c5")
        assertEquals("the row did not scroll sideways", index, states[1].firstVisibleItemIndex)
        assertEquals("the row did not scroll sideways", offset, states[1].firstVisibleItemScrollOffset)
    }

    @Test
    fun enteringARowNotYetVisitedLandsOnItsFirstCard() {
        val states = mutableListOf<LazyListState>()
        rowsAndAbout(states)
        compose.onNodeWithTag("r0c4").requestFocus()
        compose.mainClock.advanceTimeBy(800)
        compose.onNode(isFocused()).performKeyInput { pressKey(Key.DirectionDown) }
        compose.mainClock.advanceTimeBy(800)
        assertFocused("r1c0")
        assertEquals(0, states[1].firstVisibleItemIndex)
        assertEquals(0, states[1].firstVisibleItemScrollOffset)
    }

    @Test
    fun onlyOneThingReadsAsCurrentThePrimaryButtonRestsWhileFocusIsElsewhere() {
        com.snacks.player.tv.ui.FocusLook.current = "none"
        compose.setContent {
            Column(Modifier.fillMaxSize()) {
                TopBar(Tab.Home, {}, null, {}, false, {}, {}, {})
                PillButton("Resume", onClick = {}, primary = true, modifier = Modifier.testTag("resume"))
                FocusSurface(onClick = {}, focusedScale = 1.06f, modifier = Modifier.size(120.dp).testTag("tile")) { Box(Modifier.fillMaxSize()) }
            }
        }
        compose.mainClock.advanceTimeBy(300)
        // Focus in the top bar: the primary button is at rest (no light platter).
        compose.onNode(androidx.compose.ui.test.hasText("Movies")).requestFocus()
        compose.mainClock.advanceTimeBy(300)
        assertTrue("focus in the bar: the primary rests", !com.snacks.player.tv.ui.FocusLook.primaryRests)
        // Focus on a tile (a row): the same.
        compose.onNodeWithTag("tile").requestFocus()
        compose.mainClock.advanceTimeBy(300)
        assertTrue("focus on a tile: the primary rests", !com.snacks.player.tv.ui.FocusLook.primaryRests)
        // Focus on the primary itself: it is the one current control.
        compose.onNodeWithTag("resume").requestFocus()
        compose.mainClock.advanceTimeBy(300)
        compose.onNodeWithTag("resume").assertIsFocused()
        assertEquals("button", com.snacks.player.tv.ui.FocusLook.current)
    }

    @Test
    fun backOnATopLevelPageGoesUpToTheTopThenHomeThenAsksBeforeLeaving() {
        val step = com.snacks.player.tv.ui.BackLadder::step
        val up = com.snacks.player.tv.ui.BackLadder.Step.ToTop
        val home = com.snacks.player.tv.ui.BackLadder.Step.Home
        val ask = com.snacks.player.tv.ui.BackLadder.Step.AskExit
        // Movies, TV Shows, Music, My List, Search, Settings: below the top, then at the top.
        assertEquals(up, step(false, false))
        assertEquals(home, step(false, true))
        // Home: from the rows (or the stage) up to the top first, then the question.
        assertEquals(up, step(true, false))
        assertEquals(ask, step(true, true))
    }

    @Test
    fun backFromBelowTheTopPutsFocusOnThePagesTabThenGoesHome() {
        val tab = androidx.compose.ui.focus.FocusRequester()
        var barFocused = false
        var wentHome = false
        lateinit var dispatcher: androidx.activity.OnBackPressedDispatcher
        compose.setContent {
            dispatcher = androidx.activity.compose.LocalOnBackPressedDispatcherOwner.current!!.onBackPressedDispatcher
            com.snacks.player.tv.ui.PageBack(
                enabled = true, onHome = false, atTop = { barFocused },
                toTop = { tab.requestFocus() }, home = { wentHome = true }, askExit = {},
            )
            Column(Modifier.fillMaxSize()) {
                Box(Modifier.onFocusChanged { barFocused = it.hasFocus }) { TopBar(Tab.Movies, {}, null, {}, false, {}, {}, {}, topFocus = tab) }
                FocusSurface(onClick = {}, focusedScale = 1.06f, modifier = Modifier.padding(start = 60.dp, top = 40.dp).size(120.dp).testTag("card")) { Box(Modifier.fillMaxSize()) }
            }
        }
        compose.onNodeWithTag("card").requestFocus()
        compose.mainClock.advanceTimeBy(300)
        compose.runOnUiThread { dispatcher.onBackPressed() }
        compose.mainClock.advanceTimeBy(300)
        // Up to the top: the page's own tab (Movies) in the top bar.
        compose.onNode(androidx.compose.ui.test.hasText("Movies")).assertIsFocused()
        assertTrue("not home yet", !wentHome)
        compose.runOnUiThread { dispatcher.onBackPressed() }
        compose.mainClock.advanceTimeBy(300)
        assertTrue("at the top, Back goes Home", wentHome)
    }

    @Test
    fun theExitQuestionStartsOnCancelAndBackCancels() {
        var asked by androidx.compose.runtime.mutableStateOf(true)
        var exited = false
        val behind = androidx.compose.ui.focus.FocusRequester()
        lateinit var dispatcher: androidx.activity.OnBackPressedDispatcher
        compose.setContent {
            dispatcher = androidx.activity.compose.LocalOnBackPressedDispatcherOwner.current!!.onBackPressedDispatcher
            Box(Modifier.fillMaxSize()) {
                PillButton("Resume", onClick = {}, modifier = Modifier.focusRequester(behind).testTag("behind"))
                // As Home does: Cancel puts focus back where Back asked from.
                com.snacks.player.tv.ui.ExitDialog(asked, onExit = { exited = true }, onCancel = { asked = false; behind.requestFocus() })
            }
        }
        compose.mainClock.advanceTimeBy(600)
        compose.onNode(androidx.compose.ui.test.hasText("Exit Snacks?")).assertExists()
        assertFocused("exit-cancel")
        // Focus stays in the question (Up does not reach the page behind it).
        compose.onNode(isFocused()).performKeyInput { pressKey(Key.DirectionUp) }
        compose.mainClock.advanceTimeBy(300)
        assertFocused("exit-cancel")
        compose.runOnUiThread { dispatcher.onBackPressed() }
        compose.mainClock.advanceTimeBy(600)
        assertTrue("Back is Cancel", !asked && !exited)
        assertFocused("behind")
        compose.onNode(androidx.compose.ui.test.hasText("Exit Snacks?")).assertDoesNotExist()
    }

    /**
     * A title page composes its sections ahead while it is still, so walking down it builds none on the way; the walk
     * lands on each section in turn, as on a plain list.
     */
    @Test
    fun aStillPageComposesItsSectionsAheadAndAWalkDownBuildsNone() {
        val built = ArrayList<Int>()
        compose.setContent {
            val state = com.snacks.player.tv.ui.rememberPageListState()
            holder = state
            val scroll = rememberPageScroll(state)
            PageList {
                LazyColumn(Modifier.fillMaxSize(), state = state) {
                    for (s in 0 until 10) {
                        item(key = "section$s") {
                            androidx.compose.runtime.remember { built += s }
                            PageItem(scroll, s, first = s == 0) {
                                Column(Modifier.padding(vertical = 10.dp)) {
                                    Text("Section $s", modifier = Modifier.padding(start = 60.dp))
                                    PillButton("Open $s", onClick = {}, modifier = Modifier.padding(start = 60.dp).height(120.dp).testTag("s$s"))
                                }
                            }
                        }
                    }
                }
            }
        }
        compose.mainClock.advanceTimeBy(3000)
        assertEquals("every section composed while the page was still", (0 until 10).toList(), built.sorted())
        compose.onNodeWithTag("s0").requestFocus()
        compose.mainClock.advanceTimeBy(1000)
        val before = built.size
        compose.mainClock.autoAdvance = false
        for (s in 1..5) {
            compose.onNode(isFocused()).performKeyInput { keyDown(Key.DirectionDown); keyUp(Key.DirectionDown) }
            repeat(20) { compose.mainClock.advanceTimeByFrame() }
            compose.onNodeWithTag("s$s").assertIsFocused()
        }
        assertEquals("a walk down built no section", before, built.size)
        compose.mainClock.autoAdvance = true
    }

    /** A page of tall sections on rememberPageListState: the first section's button takes the first focus. */
    private fun tallPage(memory: com.snacks.player.tv.ui.FocusMemory) {
        compose.setContent {
            val state = com.snacks.player.tv.ui.rememberPageListState()
            holder = state
            val scroll = rememberPageScroll(state)
            PageList {
                LazyColumn(Modifier.fillMaxSize(), state = state) {
                    for (s in 0 until 10) {
                        item(key = "section$s") {
                            PageItem(scroll, s, first = s == 0) {
                                Column(Modifier.padding(vertical = 10.dp)) {
                                    Text("Section $s", modifier = Modifier.padding(start = 60.dp))
                                    PillButton(
                                        "Open $s", onClick = {},
                                        modifier = Modifier.padding(start = 60.dp).height(200.dp).testTag("s$s")
                                            .initialFocus(s == 0)
                                            .restoreFocus(memory, "s$s"),
                                    )
                                }
                            }
                        }
                    }
                }
            }
        }
    }

    @Test
    fun theSectionsJustBelowAPagesFirstScreenAreBuiltRightAfterItAppears() {
        val built = ArrayList<Int>()
        compose.mainClock.autoAdvance = false
        compose.setContent {
            val state = com.snacks.player.tv.ui.rememberPageListState()
            val scroll = rememberPageScroll(state)
            PageList {
                LazyColumn(Modifier.fillMaxSize(), state = state) {
                    for (s in 0 until 8) {
                        item(key = "section$s") {
                            androidx.compose.runtime.remember { built += s }
                            PageItem(scroll, s, first = s == 0) { Box(Modifier.fillMaxWidth().height(400.dp)) { Text("Section $s") } }
                        }
                    }
                }
            }
        }
        // A few frames in: far less than the half second of stillness the rest waits for.
        repeat(4) { compose.mainClock.advanceTimeByFrame() }
        assertTrue("the next two sections are built ($built)", built.containsAll(listOf(1, 2)))
        assertTrue("the rest wait for a still page ($built)", 5 !in built)
        compose.mainClock.autoAdvance = true
    }

    /** A player-style menu drawn in place: above its button, its end on the button's end, focus kept in it. */
    @Test
    @OptIn(ExperimentalTestApi::class)
    fun anInPlaceMenuOpensAboveItsButtonEasesInAndKeepsFocus() {
        lateinit var motion: com.snacks.player.tv.ui.MenuMotion
        compose.setContent {
            val scope = androidx.compose.runtime.rememberCoroutineScope()
            motion = androidx.compose.runtime.remember { com.snacks.player.tv.ui.MenuMotion(scope) }
            Box(Modifier.fillMaxSize()) {
                Row(Modifier.align(androidx.compose.ui.Alignment.BottomEnd).padding(end = 40.dp, bottom = 40.dp)) {
                    PillButton("Left", onClick = {}, modifier = Modifier.testTag("left"))
                    Box(Modifier.testTag("anchor")) {
                        PillButton("Speed", onClick = {})
                        Box(Modifier.matchParentSize()) {
                            com.snacks.player.tv.ui.MenuPanel(
                                label = "Speed",
                                entries = listOf("0.5x", "Normal", "1.5x").map { com.snacks.player.tv.ui.MenuEntry(it, checked = it == "Normal") {} },
                                motion = motion,
                            )
                        }
                    }
                }
            }
        }
        compose.mainClock.advanceTimeBy(600)
        assertEquals("eased fully in", 1f, motion.clock.value, 0.001f)
        val anchor = compose.onNodeWithTag("anchor").fetchSemanticsNode().boundsInRoot
        val panel = compose.onNode(androidx.compose.ui.test.hasText("SPEED"), useUnmergedTree = true).fetchSemanticsNode().boundsInRoot
        assertTrue("the panel is above its button (${panel.bottom} < ${anchor.top})", panel.bottom < anchor.top)
        compose.onNode(isFocused()).assertExists()
        compose.onNode(androidx.compose.ui.test.hasText("Normal"), useUnmergedTree = true).assertExists()
        // Sideways and past its last row, focus stays in the panel.
        compose.onNode(isFocused()).performKeyInput { pressKey(Key.DirectionLeft) }
        compose.mainClock.advanceTimeBy(300)
        compose.onNodeWithTag("left").assertIsNotFocused()
        compose.onNode(isFocused()).performKeyInput { pressKey(Key.DirectionDown); pressKey(Key.DirectionDown); pressKey(Key.DirectionDown) }
        compose.mainClock.advanceTimeBy(300)
        compose.onNodeWithTag("left").assertIsNotFocused()
        compose.onNode(isFocused()).assertExists()
    }

    /** The player builds its menus ahead, closed: unseen and out of focus until one opens, then as any in-place menu. */
    @Test
    fun aMenuBuiltAheadStaysUnseenAndOutOfReachUntilItOpens() {
        lateinit var motion: com.snacks.player.tv.ui.MenuMotion
        var open by androidx.compose.runtime.mutableStateOf(false)
        compose.setContent {
            val scope = androidx.compose.runtime.rememberCoroutineScope()
            motion = androidx.compose.runtime.remember { com.snacks.player.tv.ui.MenuMotion(scope) }
            Box(Modifier.fillMaxSize()) {
                Row(Modifier.align(androidx.compose.ui.Alignment.BottomEnd).padding(end = 40.dp, bottom = 40.dp)) {
                    PillButton("Left", onClick = {}, modifier = Modifier.testTag("left"))
                    Box {
                        PillButton("Speed", onClick = {}, modifier = Modifier.testTag("speed"))
                        Box(Modifier.matchParentSize()) {
                            com.snacks.player.tv.ui.MenuPanel(
                                label = "Speed",
                                entries = listOf("0.5x", "Normal", "1.5x").map { com.snacks.player.tv.ui.MenuEntry(it, checked = it == "Normal") {} },
                                motion = motion,
                                open = open,
                            )
                        }
                    }
                }
            }
        }
        compose.onNodeWithTag("speed").requestFocus()
        compose.mainClock.advanceTimeBy(600)
        // Built, closed: nothing of it on screen or in reach.
        assertTrue("unseen while closed", compose.onAllNodes(androidx.compose.ui.test.hasText("Normal")).fetchSemanticsNodes().isEmpty())
        compose.onNode(isFocused()).performKeyInput { pressKey(Key.DirectionUp) }
        compose.mainClock.advanceTimeBy(300)
        assertFocused("speed")
        assertEquals(0f, motion.clock.floatValue, 0f)
        // Opens: focus goes to the chosen row and it eases fully in.
        compose.runOnUiThread { open = true }
        compose.waitForIdle()
        compose.mainClock.advanceTimeBy(600)
        assertTrue("focus on the chosen row (${focusedName()})", focusedHas("Normal"))
        assertEquals(1f, motion.clock.floatValue, 0.001f)
        // Closes: unseen and out of reach again, ready to open.
        compose.runOnUiThread { motion.close { open = false } }
        compose.mainClock.advanceTimeBy(600)
        assertEquals(0f, motion.clock.floatValue, 0f)
        assertTrue("unseen once closed", compose.onAllNodes(androidx.compose.ui.test.hasText("Normal")).fetchSemanticsNodes().isEmpty())
        compose.onNodeWithTag("speed").requestFocus()
        compose.mainClock.advanceTimeBy(300)
        compose.onNode(isFocused()).performKeyInput { pressKey(Key.DirectionUp) }
        compose.mainClock.advanceTimeBy(300)
        assertFocused("speed")
        compose.runOnUiThread { open = true }
        compose.waitForIdle()
        compose.mainClock.advanceTimeBy(600)
        assertEquals("and it opens again", 1f, motion.clock.floatValue, 0.001f)
    }

    /** However quickly it is closed (before its first frame, or twice in a row), an in-place menu ends closed and opens again. */
    @Test
    fun anInPlaceMenuAlwaysFinishesClosingAndOpensAgain() {
        lateinit var motion: com.snacks.player.tv.ui.MenuMotion
        var open by androidx.compose.runtime.mutableStateOf(true)
        var closed = 0
        compose.mainClock.autoAdvance = false
        compose.setContent {
            val scope = androidx.compose.runtime.rememberCoroutineScope()
            motion = androidx.compose.runtime.remember { com.snacks.player.tv.ui.MenuMotion(scope) }
            Box(Modifier.fillMaxSize()) {
                Box(Modifier.align(androidx.compose.ui.Alignment.BottomEnd).padding(40.dp).size(60.dp, 30.dp)) {
                    if (open) com.snacks.player.tv.ui.MenuPanel("Speed", listOf(com.snacks.player.tv.ui.MenuEntry("Normal", checked = true) {}), motion)
                }
            }
        }
        // Closed before the panel's first frame (Back at once).
        compose.runOnUiThread { motion.close { open = false; closed++ } }
        compose.mainClock.autoAdvance = true
        compose.waitForIdle()
        compose.mainClock.advanceTimeBy(800)
        assertEquals(1, closed)
        assertEquals("the clock (and the dim on it) back at 0", 0f, motion.clock.value, 0.001f)
        assertTrue("ready again", !motion.closing)
        // Opens again, fully.
        compose.runOnUiThread { open = true }
        compose.waitForIdle()
        compose.mainClock.advanceTimeBy(800)
        assertEquals(1f, motion.clock.value, 0.001f)
        // Two closes in a row (Select twice): one close, ends closed.
        compose.runOnUiThread {
            motion.close { open = false; closed++ }
            motion.close { open = false; closed++ }
        }
        compose.waitForIdle()
        compose.mainClock.advanceTimeBy(800)
        assertEquals(2, closed)
        assertEquals(0f, motion.clock.value, 0.001f)
        compose.runOnUiThread { open = true }
        compose.waitForIdle()
        compose.mainClock.advanceTimeBy(800)
        assertEquals("and it opens again", 1f, motion.clock.value, 0.001f)
    }

    @Test
    fun aSectionComposedAheadOffScreenNeverTakesFocus() {
        // A focus memory still waiting for a section far down (as after Back), and the first section's own first focus.
        val memory = com.snacks.player.tv.ui.FocusMemory().apply { key = "s9" }
        tallPage(memory)
        compose.mainClock.advanceTimeBy(1500)
        assertFocused("s0")
        for (s in 1..4) {
            compose.onNode(isFocused()).performKeyInput { pressKey(Key.DirectionDown) }
            compose.mainClock.advanceTimeBy(600)
        }
        assertFocused("s4")
        val index = holder!!.firstVisibleItemIndex
        assertTrue("the first section has scrolled away", index > 0)
        // Still: the sections off screen (the first one again, and the remembered one) are composed ahead.
        compose.mainClock.advanceTimeBy(3000)
        assertFocused("s4")
        assertEquals("the page did not move", index, holder!!.firstVisibleItemIndex)
    }

    @Test
    @OptIn(androidx.compose.ui.test.ExperimentalTestApi::class)
    fun fourQuickDownsRightAfterATitlePageAppearsMoveFourSections() {
        tallPage(com.snacks.player.tv.ui.FocusMemory().apply { key = null })
        compose.mainClock.autoAdvance = false
        var frames = 0
        while (runCatching { compose.onNodeWithTag("s0").assertIsFocused() }.isFailure && frames++ < 30) compose.mainClock.advanceTimeByFrame()
        // Before the page has composed anything ahead: four Downs at once.
        compose.onNode(isFocused()).performKeyInput {
            repeat(4) { keyDown(Key.DirectionDown); keyUp(Key.DirectionDown) }
        }
        compose.mainClock.autoAdvance = true
        compose.mainClock.advanceTimeBy(2000)
        assertFocused("s4")
    }

    /** Home's top bar over a short row of cards (as My list: four cards, ending well before the screen's right edge). */
    private fun barOverARow(count: Int) {
        compose.setContent {
            Column(Modifier.fillMaxSize()) {
                TopBar(Tab.Home, {}, null, {}, false, {}, {}, {})
                Spacer(Modifier.height(120.dp))
                com.snacks.player.tv.ui.FocusGroup { group ->
                    SecondSlotRow(card = 116.dp, gap = 12.dp) {
                        val entry = rememberRowEntry()
                        LazyRow(
                            modifier = group.then(Modifier.rowEntry(entry)),
                            contentPadding = androidx.compose.foundation.layout.PaddingValues(horizontal = 60.dp, vertical = 8.dp),
                            horizontalArrangement = androidx.compose.foundation.layout.Arrangement.spacedBy(12.dp),
                        ) {
                            items(count) { c ->
                                FocusSurface(
                                    onClick = {}, focusedScale = 1.06f,
                                    modifier = Modifier.rowCard(entry, c).width(116.dp).aspectRatio(2f / 3f).testTag("c$c"),
                                ) { Box(Modifier.fillMaxSize()) }
                            }
                        }
                    }
                }
            }
        }
    }

    @Test
    fun rightOnARowsLastCardStaysThereAndNeverJumpsToTheTopBar() {
        barOverARow(4)
        compose.onNodeWithTag("c3").requestFocus()
        compose.mainClock.advanceTimeBy(800)
        assertFocused("c3")
        repeat(2) {
            compose.onNode(isFocused()).performKeyInput { pressKey(Key.DirectionRight) }
            compose.mainClock.advanceTimeBy(800)
            assertFocused("c3")
        }
        // Left still walks the row, and Left on its first card stays there, as before.
        repeat(3) {
            compose.onNode(isFocused()).performKeyInput { pressKey(Key.DirectionLeft) }
            compose.mainClock.advanceTimeBy(800)
        }
        assertFocused("c0")
        compose.onNode(isFocused()).performKeyInput { pressKey(Key.DirectionLeft) }
        compose.mainClock.advanceTimeBy(800)
        assertFocused("c0")
        // Up from the row still reaches the bar.
        compose.onNode(isFocused()).performKeyInput { pressKey(Key.DirectionUp) }
        compose.mainClock.advanceTimeBy(800)
        assertTrue("Up goes to the bar (focus on ${focusedName()})", focusedName() != "c0")
    }

    @Test
    fun aRowLongerThanTheScreenStillWalksToItsEndAndStopsThere() {
        // Ten cards with the row-entry rule run well past the screen's right edge: Right still brings the ones not yet
        // composed, and stops on the last.
        val states = mutableListOf<LazyListState>()
        rowsAndAbout(states)
        compose.onNodeWithTag("r0c0").requestFocus()
        compose.mainClock.advanceTimeBy(800)
        repeat(9) {
            compose.onNode(isFocused()).performKeyInput { pressKey(Key.DirectionRight) }
            compose.mainClock.advanceTimeBy(800)
        }
        assertFocused("r0c9")
        assertTrue("the row scrolled to bring its end in", states[0].firstVisibleItemIndex > 0)
        compose.onNode(isFocused()).performKeyInput { pressKey(Key.DirectionRight) }
        compose.mainClock.advanceTimeBy(800)
        assertFocused("r0c9")
    }

    /** A show's page as the TV draws it: its header, the season tabs with "Mark season watched", then the episodes. */
    private fun showPage(selected: Int) {
        val seasons = (1..2).map { com.snacks.player.tv.api.Item(id = 100 + it, type = "season", title = "Season $it", index = it) }
        val episodes = (1..3).map { com.snacks.player.tv.api.Item(id = 200 + it, type = "episode", title = "Episode title $it", index = it, parentIndex = 1, durationSeconds = 3300.0) }
        val show = com.snacks.player.tv.api.Item(id = 1, type = "show", title = "Severance", year = 2022, seasons = seasons, overview = "Employees whose memories are split.")
        val actions = object : com.snacks.player.tv.ui.detail.DetailActions {
            override val focus = com.snacks.player.tv.ui.FocusMemory().apply { key = com.snacks.player.tv.ui.detail.DetailViewModel.PRIMARY }
            override fun selectSeason(id: Int) {}
            override fun toggleMyList() {}
            override fun removeFromContinue() {}
            override fun playFirstEpisode(seasonId: Int, onPlay: (com.snacks.player.tv.ui.PlayRequest) -> Unit) {}
            override fun setWatched(id: Int, watched: Boolean) {}
        }
        val state = com.snacks.player.tv.ui.detail.DetailViewModel.State(loading = false, item = show, seasonId = selected, episodes = episodes)
        compose.setContent {
            Box(Modifier.fillMaxSize()) {
                val list = com.snacks.player.tv.ui.rememberPageListState()
                val top = androidx.compose.runtime.remember { androidx.compose.ui.focus.FocusRequester() }
                com.snacks.player.tv.ui.detail.DetailBody(null, show, state, actions, list, top, {}, {}, {})
            }
        }
        compose.mainClock.advanceTimeBy(1500)
    }

    private fun focusedHas(text: String): Boolean =
        compose.onAllNodes(isFocused() and androidx.compose.ui.test.hasAnyDescendant(androidx.compose.ui.test.hasText(text)), useUnmergedTree = true).fetchSemanticsNodes().isNotEmpty() ||
            compose.onAllNodes(isFocused() and androidx.compose.ui.test.hasText(text)).fetchSemanticsNodes().isNotEmpty()

    private fun upFromTheFirstEpisode(selected: Int, tab: String) {
        showPage(selected)
        compose.onNode(androidx.compose.ui.test.hasText("Episode title 2") and androidx.compose.ui.test.hasClickAction()).requestFocus()
        compose.mainClock.advanceTimeBy(800)
        // Up from the second episode goes to the first, and from the first to the season the episodes are from.
        compose.onNode(isFocused()).performKeyInput { pressKey(Key.DirectionUp) }
        compose.mainClock.advanceTimeBy(800)
        assertTrue("on the first episode", focusedHas("Episode title 1"))
        compose.onNode(isFocused()).performKeyInput { pressKey(Key.DirectionUp) }
        compose.mainClock.advanceTimeBy(800)
        assertTrue("Up from the first episode lands on $tab, not on Mark season watched (${focusedName()})", focusedHas(tab))
        // And Down from the tab goes back to the episodes.
        compose.onNode(isFocused()).performKeyInput { pressKey(Key.DirectionDown) }
        compose.mainClock.advanceTimeBy(800)
        assertTrue("Down from the tab to the first episode (${focusedName()})", focusedHas("Episode title 1"))
    }

    @Test
    fun upFromTheFirstEpisodeLandsOnTheSelectedSeasonsTab() = upFromTheFirstEpisode(101, "Season 1")

    @Test
    fun upFromTheFirstEpisodeLandsOnALaterSelectedSeasonsTabToo() = upFromTheFirstEpisode(102, "Season 2")

    /** Frames that come every 100 ms (a slow TV moment); each frame notes what the last one drew. */
    private class SlowFrames(private val value: androidx.compose.runtime.MutableFloatState) : androidx.compose.runtime.MonotonicFrameClock {
        var now = 0L
        val drawn = mutableListOf<Float>()
        override suspend fun <R> withFrameNanos(onFrame: (Long) -> R): R {
            drawn.add(value.floatValue)
            now += 100_000_000L
            return onFrame(now)
        }
    }

    /** Frames that the screen finishes only every third frame (a render thread behind): the ease waits for each. */
    private class BackedUpFrames(private val value: androidx.compose.runtime.MutableFloatState) : androidx.compose.runtime.MonotonicFrameClock {
        var now = 0L
        var frames = 0
        val finished = mutableListOf<Float>()
        override suspend fun <R> withFrameNanos(onFrame: (Long) -> R): R {
            frames++
            if (frames % 3 == 0) {
                // The screen finishes a frame: what it shows is the value set before it.
                finished.add(value.floatValue)
                DrawnFrames.finished()
            }
            now += 16_666_667L
            return onFrame(now)
        }
    }

    @Test
    fun aMenuEaseMovesOnOnlyWithFinishedFramesAndNeverSkipsAStep() {
        val value = androidx.compose.runtime.mutableFloatStateOf(0f)
        val clock = BackedUpFrames(value)
        DrawnFrames.live = true
        try {
            kotlinx.coroutines.runBlocking(clock) {
                val from = clock.withFrameNanos { it }
                com.snacks.player.tv.ui.easeFrames(value, 1f, 220, 7, com.snacks.player.tv.ui.Settle, from, drawn = true)
            }
        } finally {
            DrawnFrames.live = false
        }
        val shown = (clock.finished + value.floatValue).distinct()
        val between = shown.count { it >= 0.05f && it <= 0.95f }
        assertTrue("every step reaches a finished frame: 6 or more between 5 and 95 % ($shown)", between >= 6)
        shown.zipWithNext().forEach { (a, b) -> assertTrue("no step skipped ($a -> $b)", b - a <= 1f / 7f + 1e-4f) }
    }

    @Test
    fun aShowsHeroStaysLaidOutAboveTheFirstSectionOnScreenNotWhereItIsOnceFocusHasLeftIt() {
        // With focus gone below the hero, its button row keeps it composed (pinned), and the list lays it out right above
        // the first section on screen, not where it really is: its picture, which runs on below it, is drawn from there.
        val episodes = (1..3).map { com.snacks.player.tv.api.Item(id = 200 + it, type = "episode", title = "Episode title $it", index = it, parentIndex = 1, durationSeconds = 3300.0) }
        val seasons = listOf(com.snacks.player.tv.api.Item(id = 101, type = "season", title = "Season 1", index = 1))
        val cast = (1..5).map { com.snacks.player.tv.api.CastMember(personId = 300 + it, name = "Person $it", character = "Role $it") }
        val related = (1..6).map { com.snacks.player.tv.api.Item(id = 400 + it, type = "show", title = "Related $it") }
        val show = com.snacks.player.tv.api.Item(id = 1, type = "show", title = "Severance", year = 2022, seasons = seasons, overview = "Employees whose memories are split.", cast = cast, related = related)
        val actions = object : com.snacks.player.tv.ui.detail.DetailActions {
            override val focus = com.snacks.player.tv.ui.FocusMemory().apply { key = com.snacks.player.tv.ui.detail.DetailViewModel.PRIMARY }
            override fun selectSeason(id: Int) {}
            override fun toggleMyList() {}
            override fun removeFromContinue() {}
            override fun playFirstEpisode(seasonId: Int, onPlay: (com.snacks.player.tv.ui.PlayRequest) -> Unit) {}
            override fun setWatched(id: Int, watched: Boolean) {}
        }
        val state = com.snacks.player.tv.ui.detail.DetailViewModel.State(loading = false, item = show, seasonId = 101, episodes = episodes)
        lateinit var list: androidx.compose.foundation.lazy.LazyListState
        val top = androidx.compose.ui.focus.FocusRequester()
        compose.setContent {
            Box(Modifier.fillMaxSize()) {
                list = com.snacks.player.tv.ui.rememberPageListState()
                com.snacks.player.tv.ui.detail.DetailBody(null, show, state, actions, list, top, {}, {}, {})
            }
        }
        compose.mainClock.advanceTimeBy(1500)
        compose.runOnIdle { top.requestFocus() }
        compose.mainClock.advanceTimeBy(800)
        val heights = HashMap<Int, Int>()
        repeat(7) {
            list.layoutInfo.visibleItemsInfo.forEach { heights[it.index] = it.size }
            compose.onNode(isFocused()).performKeyInput { pressKey(Key.DirectionDown) }
            compose.mainClock.advanceTimeBy(900)
        }
        list.layoutInfo.visibleItemsInfo.forEach { heights[it.index] = it.size }
        val first = list.layoutInfo.visibleItemsInfo.first()
        assertTrue("the hero has left the screen (first on screen: ${first.index})", first.index >= 2)
        // The hero is still laid out: its title is on the page, at the foot of a hero placed right above that section.
        val titleBottom = compose.onNodeWithText("Severance").fetchSemanticsNode().let { it.positionInRoot.y + it.size.height }
        val between = (1 until first.index).sumOf { heights[it] ?: 0 }
        assertTrue("the hero sits right above the first section on screen (title foot $titleBottom, section top ${first.offset})", titleBottom <= first.offset)
        assertTrue(
            "not where it really is, ${between} px higher (title foot $titleBottom, its true foot at most ${first.offset - between})",
            titleBottom > first.offset - between,
        )
    }

    /** A show as Severance: two seasons, three episodes, four actors and a creator, six titles like it. */
    private class Severance {
        val overviews = listOf(
            "A sudden promotion puts Mark in charge of a Lumon team whose office memories are cut off from their lives outside.",
            "Helly's training in macrodata refinement gets off to a rocky start, while Mark spends his day off with an old colleague.",
            "A team outing fails to calm Helly, and an ailing Petey tries to warn Mark about what Lumon is hiding.",
        )
        val titles = listOf("Good News About Hell", "Half Loop", "In Perpetuity")
        val episodes = (1..3).map {
            com.snacks.player.tv.api.Item(
                id = 200 + it, type = "episode", title = titles[it - 1], index = it, parentIndex = 1, durationSeconds = 3300.0,
                overview = overviews[it - 1], releaseDate = "2022-02-17", userState = com.snacks.player.tv.api.UserState(completed = it == 1),
            )
        }
        val seasons = (1..2).map { com.snacks.player.tv.api.Item(id = 100 + it, type = "season", title = "Season $it", index = it) }
        val cast = listOf("Adam Scott" to "Mark Scout", "Britt Lower" to "Helly Riggs", "Tramell Tillman" to "Seth Milchick", "Zach Cherry" to "Dylan George")
            .mapIndexed { i, (name, role) -> com.snacks.player.tv.api.CastMember(personId = 300 + i, name = name, character = role) }
        val related = listOf("Dark", "The Expanse", "Stranger Things", "Andor", "Arcane", "Shogun")
            .mapIndexed { i, title -> com.snacks.player.tv.api.Item(id = 400 + i, type = "show", title = title, year = 2017) }
        val show = com.snacks.player.tv.api.Item(
            id = 1, type = "show", title = "Severance", year = 2022, seasons = seasons, contentRating = "TV-MA", communityRating = 8.4,
            genres = listOf("Drama", "Mystery", "Sci-Fi & Fantasy"), status = "Returning Series", studio = "Apple TV+",
            overview = "Employees whose work and personal memories are surgically separated begin questioning the corporation that controls both halves of their lives.",
            cast = cast, crew = listOf(com.snacks.player.tv.api.CrewMember(personId = 399, name = "Dan Erickson", job = "Creator")), related = related,
            artwork = com.snacks.player.tv.api.Artwork(backdrop = "/backdrop.jpg"),
        )
        /** How often the show's first button asked to play. */
        var firstEpisodePlays = 0
        val actions = object : com.snacks.player.tv.ui.detail.DetailActions {
            override val focus = com.snacks.player.tv.ui.FocusMemory().apply { key = com.snacks.player.tv.ui.detail.DetailViewModel.PRIMARY }
            override fun selectSeason(id: Int) {}
            override fun toggleMyList() {}
            override fun removeFromContinue() {}
            override fun playFirstEpisode(seasonId: Int, onPlay: (com.snacks.player.tv.ui.PlayRequest) -> Unit) { firstEpisodePlays++ }
            override fun setWatched(id: Int, watched: Boolean) {}
        }
        val state = com.snacks.player.tv.ui.detail.DetailViewModel.State(loading = false, item = show, seasonId = 101, episodes = episodes)
    }

    /** [Severance]'s page on its own, focus on its first button. */
    private fun showPage(): androidx.compose.foundation.lazy.LazyListState {
        val page = Severance()
        lateinit var list: androidx.compose.foundation.lazy.LazyListState
        val top = androidx.compose.ui.focus.FocusRequester()
        compose.setContent {
            Box(Modifier.fillMaxSize()) {
                list = com.snacks.player.tv.ui.rememberPageListState()
                com.snacks.player.tv.ui.detail.DetailBody("http://server", page.show, page.state, page.actions, list, top, {}, {}, {})
            }
        }
        compose.mainClock.advanceTimeBy(1500)
        compose.runOnIdle { top.requestFocus() }
        compose.mainClock.advanceTimeBy(800)
        return list
    }

    /** The hero's picture's top (where it is drawn) and the hero's own top (where it is laid out), in px. */
    private fun heroPicture(): Pair<Float, Float> {
        val drawn = compose.onNode(androidx.compose.ui.test.hasTestTag("hero-picture"), useUnmergedTree = true).fetchSemanticsNode().positionInRoot.y
        val laid = compose.onNodeWithText("Severance").fetchSemanticsNode().positionInRoot.y - heroTitleTop
        return drawn to laid
    }

    private var heroTitleTop = 0f

    /** Each frame of a move (its key, then [frames] frames) and the page at rest after it. */
    private fun heroFrames(key: Key, frames: Int = 45): List<Pair<Float, Float>> {
        compose.mainClock.autoAdvance = false
        compose.onNode(isFocused()).performKeyInput { pressKey(key) }
        val seen = (0 until frames).map {
            compose.mainClock.advanceTimeByFrame()
            heroPicture()
        }
        compose.mainClock.autoAdvance = true
        compose.mainClock.advanceTimeBy(800)
        return seen + heroPicture()
    }

    /**
     * A move's frames of the hero's picture ([heroFrames]): at rest it is drawn where the hero is laid out, and on the way it
     * never shows somewhere for 3 frames or fewer and then goes back (a run of frames at one place with both neighbouring
     * runs on the same side of it): it moves in steps, never in a blink.
     */
    private fun assertNoBlink(move: String, frames: List<Pair<Float, Float>>) {
        val (restDrawn, restLaid) = frames.last()
        assertEquals("$move: at rest, drawn where the hero is laid out", restLaid, restDrawn, 0.5f)
        val runs = ArrayList<Pair<Float, Int>>()
        frames.forEach { (drawn, _) -> if (runs.isNotEmpty() && kotlin.math.abs(runs.last().first - drawn) < 0.5f) runs[runs.lastIndex] = runs.last().first to runs.last().second + 1 else runs += drawn to 1 }
        for (i in 1 until runs.size - 1) {
            val (at, length) = runs[i]
            val before = runs[i - 1].first - at
            val after = runs[i + 1].first - at
            assertTrue("$move: drawn at $at for $length frames between ${runs[i - 1].first} and ${runs[i + 1].first} (${runs.map { it.first }})", length > 3 || before * after < 0f)
        }
    }

    @Test
    fun theHerosPictureNeverBlinksOnAnUpOrADownOfAShowsPage() {
        // The hero (kept composed by its buttons) is laid out right above the first section on screen, again each time the
        // list lays its items out afresh, in steps now lower, now higher; its picture, which runs on below it, is kept
        // where it is drawn when a pass lays the hero out lower (3 frames at most), and at rest is where the hero is.
        showPage()
        heroTitleTop = compose.onNodeWithText("Severance").fetchSemanticsNode().positionInRoot.y
        // Down to the seasons, the three episodes, Cast (from the last episode), More like this.
        listOf("season", "episode 1", "episode 2", "episode 3", "Cast", "More like this").forEach { to -> assertNoBlink("Down to $to", heroFrames(Key.DirectionDown)) }
        assertEquals("on More like this", "Dark", focusedName().substringBefore(','))
        repeat(3) { round ->
            val up = heroFrames(Key.DirectionUp)
            assertNoBlink("Up $round to Cast", up)
            assertTrue("Up $round: laid out lower for a frame or more on the way (the case this covers)", up.any { (drawn, laid) -> laid > drawn + 1f })
            assertNoBlink("Down $round to More like this", heroFrames(Key.DirectionDown))
        }
    }

    /**
     * The screens as `keepback` composes them ([com.snacks.player.tv.ui.KeptScreens]): [Severance]'s page (its cast opens a
     * person, its titles another page), a person's page, and a library grid of albums (as Music's) whose cards open a page.
     */
    private fun keptScreens(start: com.snacks.player.tv.ui.Screen): com.snacks.player.tv.ui.Navigator {
        val navigator = com.snacks.player.tv.ui.Navigator(start)
        val show = Severance()
        val person = com.snacks.player.tv.api.PersonPage(
            com.snacks.player.tv.api.Person(id = 301, name = "Britt Lower"),
            (1..6).map { com.snacks.player.tv.api.Item(id = 500 + it, type = "movie", title = "Film $it", year = 2010 + it, communityRating = 9.0 - it * 0.1) },
        )
        val albums = (1..12).map { com.snacks.player.tv.api.Item(id = 600 + it, type = "album", title = "Album $it", year = 2000 + it) }
        compose.setContent {
            val saved = androidx.compose.runtime.saveable.rememberSaveableStateHolder()
            com.snacks.player.tv.ui.KeptScreens(navigator, saved) { entry ->
                when (val screen = entry.screen) {
                    is com.snacks.player.tv.ui.Screen.Person -> Box(Modifier.fillMaxSize()) {
                        com.snacks.player.tv.ui.person.PersonBody(
                            person, null, androidx.compose.runtime.remember { LazyListState() }, androidx.compose.runtime.remember { androidx.compose.ui.focus.FocusRequester() },
                            open = { navigator.push(com.snacks.player.tv.ui.Screen.Detail(it.id)) }, back = { navigator.pop() },
                        )
                    }
                    is com.snacks.player.tv.ui.Screen.Detail -> if (screen.itemId == show.show.id) Box(Modifier.fillMaxSize()) {
                        val list = com.snacks.player.tv.ui.rememberPageListState()
                        com.snacks.player.tv.ui.detail.DetailBody(
                            "http://server", show.show, show.state, show.actions, list, androidx.compose.runtime.remember { androidx.compose.ui.focus.FocusRequester() },
                            play = {}, onPerson = { navigator.push(com.snacks.player.tv.ui.Screen.Person(it)) },
                            onOpen = { navigator.push(com.snacks.player.tv.ui.Screen.Detail(it.id)) },
                        )
                    } else {
                        // Any other page: one button, focused as it opens.
                        PillButton("Page ${screen.itemId}", onClick = {}, modifier = Modifier.testTag("page").initialFocus(true))
                    }
                    else -> {
                        // A library grid of albums (Home's Music tab): a card notes itself and opens the album.
                        val opener = com.snacks.player.tv.ui.LocalOpener.current
                        androidx.compose.foundation.lazy.grid.LazyVerticalGrid(
                            columns = androidx.compose.foundation.lazy.grid.GridCells.Fixed(6), modifier = Modifier.fillMaxSize(),
                            contentPadding = androidx.compose.foundation.layout.PaddingValues(48.dp),
                        ) {
                            items(albums.size, key = { albums[it].id }) { i ->
                                val album = albums[i]
                                com.snacks.player.tv.ui.PosterCard(
                                    album, null, 140.dp, onClick = { opener?.opening("album:${album.id}"); navigator.push(com.snacks.player.tv.ui.Screen.Detail(album.id)) },
                                    onFocused = {}, modifier = Modifier.returnFocus("album:${album.id}").initialFocus(i == 0 && !com.snacks.player.tv.ui.returningToOpener()),
                                )
                            }
                        }
                    }
                }
            }
        }
        compose.mainClock.advanceTimeBy(1500)
        return navigator
    }

    private fun press(key: Key, wait: Long = 1200) {
        compose.onNode(isFocused()).performKeyInput { pressKey(key) }
        compose.mainClock.advanceTimeBy(wait)
    }

    /** Back: the page on top goes, and focus must land on the card that opened it, lit, and move on from there. */
    private fun backLandsOn(navigator: com.snacks.player.tv.ui.Navigator, card: String, next: String) {
        compose.runOnIdle { navigator.pop() }
        compose.mainClock.advanceTimeBy(1500)
        assertTrue("something has focus after Back (${focusedName()})", runCatching { compose.onNode(isFocused()).fetchSemanticsNode() }.isSuccess)
        assertTrue("Back lands on $card (${focusedName()})", focusedName().contains(card))
        press(Key.DirectionRight)
        assertTrue("Right moves on to $next (${focusedName()})", focusedName().contains(next))
    }

    @Test
    fun withKeepbackBackFromAPersonLandsOnTheirCastCardAndRightMovesOn() {
        val navigator = keptScreens(com.snacks.player.tv.ui.Screen.Detail(1))
        repeat(5) { press(Key.DirectionDown) }
        assertTrue("on Cast (${focusedName()})", focusedName().contains("AS"))
        press(Key.DirectionRight)
        compose.onNode(isFocused()).performKeyInput { pressKey(Key.DirectionCenter) }
        compose.mainClock.advanceTimeBy(1500)
        assertTrue("the person's page has focus (${focusedName()})", focusedName().contains("known-501"))
        backLandsOn(navigator, "BL", "TT")
    }

    @Test
    fun withKeepbackBackFromATitleLandsOnItsCardInMoreLikeThisAndRightMovesOn() {
        val navigator = keptScreens(com.snacks.player.tv.ui.Screen.Detail(1))
        repeat(6) { press(Key.DirectionDown) }
        press(Key.DirectionRight)
        assertTrue("on The Expanse (${focusedName()})", focusedName().contains("The Expanse"))
        compose.onNode(isFocused()).performKeyInput { pressKey(Key.DirectionCenter) }
        compose.mainClock.advanceTimeBy(1500)
        assertFocused("page")
        backLandsOn(navigator, "The Expanse", "Stranger Things")
    }

    @Test
    fun withKeepbackBackFromAnAlbumLandsOnItsCardInTheGridAndRightMovesOn() {
        val navigator = keptScreens(com.snacks.player.tv.ui.Screen.Search)
        assertTrue("on the first album (${focusedName()})", focusedName().contains("Album 1"))
        press(Key.DirectionRight)
        press(Key.DirectionDown)
        assertTrue("on Album 8 (${focusedName()})", focusedName().contains("Album 8"))
        compose.onNode(isFocused()).performKeyInput { pressKey(Key.DirectionCenter) }
        compose.mainClock.advanceTimeBy(1500)
        assertFocused("page")
        backLandsOn(navigator, "Album 8", "Album 9")
    }

    /**
     * What the focus keeper costs screens built from scratch, as a Back builds them: a rail (six rows of eight posters,
     * each a row card in its second-slot row) and a grid (four lines of six posters), under a screen's ledger; the keeper
     * as it is, part 11's, and none, in turn. The frame that composes and lays the screen out. Run with
     * SNACKS_KEEPER_BENCH (a number: the rounds each way).
     */
    @Test
    fun whatTheFocusKeeperCostsARailAndAGridOfCards() {
        org.junit.Assume.assumeTrue("set SNACKS_KEEPER_BENCH to measure", System.getenv("SNACKS_KEEPER_BENCH") != null)
        val rounds = System.getenv("SNACKS_KEEPER_BENCH")?.toIntOrNull()?.coerceAtLeast(4) ?: 30
        val designs = listOf("now", "part 11", "none")
        val shown = androidx.compose.runtime.mutableIntStateOf(-1)
        var grid = false
        var design = "now"
        fun film(id: Int) = com.snacks.player.tv.api.Item(id = id, type = "movie", title = "Film $id")
        compose.mainClock.autoAdvance = false
        compose.setContent {
            val round = shown.intValue
            if (round >= 0) androidx.compose.runtime.key(round) {
                val kept = androidx.compose.runtime.remember { com.snacks.player.tv.ui.KeptFocus() }
                androidx.compose.runtime.CompositionLocalProvider(com.snacks.player.tv.ui.LocalKeptFocus provides kept.takeIf { design != "none" }) {
                    if (grid) {
                        androidx.compose.foundation.lazy.grid.LazyVerticalGrid(androidx.compose.foundation.lazy.grid.GridCells.Fixed(6), Modifier.fillMaxSize()) {
                            items(24) { i -> com.snacks.player.tv.ui.PosterCard(film(i), null, 120.dp, {}, {}) }
                        }
                    } else {
                        Column(Modifier.fillMaxSize()) {
                            repeat(6) { row ->
                                com.snacks.player.tv.ui.SecondSlotRow(card = 120.dp, gap = 12.dp) {
                                    val entry = rememberRowEntry()
                                    LazyRow(Modifier.rowEntry(entry)) {
                                        items(8) { i -> com.snacks.player.tv.ui.PosterCard(film(row * 8 + i), null, 120.dp, {}, {}, Modifier.rowCard(entry, i)) }
                                    }
                                }
                            }
                        }
                    }
                }
            }
        }
        compose.mainClock.advanceTimeByFrame()
        val lines = ArrayList<String>()
        for (kind in listOf("rail", "grid")) {
            grid = kind == "grid"
            val times = designs.associateWith { ArrayList<Long>() }
            for (n in 0 until (rounds + 2) * designs.size) {
                // The order turns each round, so no design always comes first.
                design = designs[(n + n / designs.size) % designs.size]
                com.snacks.player.tv.ui.FocusKeeper.old = design == "part 11"
                compose.runOnIdle { shown.intValue = n }
                val start = System.nanoTime()
                compose.mainClock.advanceTimeByFrame()
                val took = System.nanoTime() - start
                if (n >= 2 * designs.size) times.getValue(design) += took
                compose.runOnIdle { shown.intValue = -1 }
                compose.mainClock.advanceTimeByFrame()
            }
            com.snacks.player.tv.ui.FocusKeeper.old = false
            fun median(values: List<Long>) = values.sorted()[values.size / 2] / 1e6
            fun least(values: List<Long>) = values.minOrNull()!! / 1e6
            lines += "%s (%d rounds each): median %s; least %s".format(
                kind, rounds,
                designs.joinToString(" / ") { "%s %.2f ms".format(it, median(times.getValue(it))) },
                designs.joinToString(" / ") { "%s %.2f ms".format(it, least(times.getValue(it))) },
            )
        }
        println("Keeper bench:\n" + lines.joinToString("\n"))
    }

    @Test
    fun aScreenStillFadingOutIsReleasedWithItsStack() {
        val navigator = com.snacks.player.tv.ui.Navigator(com.snacks.player.tv.ui.Screen.Home)
        val later = ArrayList<() -> Unit>()
        navigator.deferDispose = { release -> later += release }
        // A normal Back: the page's view models go once it has faded out.
        navigator.push(com.snacks.player.tv.ui.Screen.Detail(1))
        val first = androidx.lifecycle.ViewModelProvider(navigator.top)[Tracked::class.java]
        navigator.pop()
        assertTrue("kept while it fades", !first.cleared)
        later.removeAt(0)()
        assertTrue("released after the fade", first.cleared)
        // The stack goes before the fade ends (the profile locked or switched): the fading page goes with it.
        navigator.push(com.snacks.player.tv.ui.Screen.Detail(2))
        val second = androidx.lifecycle.ViewModelProvider(navigator.top)[Tracked::class.java]
        navigator.pop()
        navigator.disposeAll()
        assertTrue("released with the stack", second.cleared)
        second.cleared = false
        later.forEach { it() }
        assertTrue("its own release, later, does nothing more", !second.cleared)
        // The player never waits.
        navigator.push(com.snacks.player.tv.ui.Screen.Player(com.snacks.player.tv.ui.PlayRequest(1, "Film")))
        val player = androidx.lifecycle.ViewModelProvider(navigator.top)[Tracked::class.java]
        navigator.pop()
        assertTrue("the player released at once", player.cleared)
    }

    class Tracked : androidx.lifecycle.ViewModel() {
        var cleared = false
        override fun onCleared() {
            cleared = true
        }
    }

    @Test
    fun withKeepbackBackShowsTheScreenUnderneathWithoutBuildingItAgainWithFocusOnItsCard() {
        // (Timing builds, `keepback`:) the screen under the top one is kept composed; Back shows it as it was.
        val navigator = com.snacks.player.tv.ui.Navigator(com.snacks.player.tv.ui.Screen.Home)
        var homeBuilt = 0
        compose.setContent {
            val saved = androidx.compose.runtime.saveable.rememberSaveableStateHolder()
            com.snacks.player.tv.ui.KeptScreens(navigator, saved) { entry ->
                if (entry.screen == com.snacks.player.tv.ui.Screen.Home) {
                    androidx.compose.runtime.DisposableEffect(Unit) {
                        homeBuilt++
                        onDispose { }
                    }
                    androidx.compose.foundation.layout.Row {
                        (1..3).forEach { i -> PillButton("Card $i", onClick = {}, modifier = Modifier.testTag("card$i").initialFocus(i == 1)) }
                    }
                } else {
                    PillButton("Page", onClick = {}, modifier = Modifier.testTag("page").initialFocus(true))
                }
            }
        }
        compose.mainClock.advanceTimeBy(500)
        compose.onNodeWithTag("card2").requestFocus()
        compose.mainClock.advanceTimeBy(300)
        compose.runOnIdle { navigator.push(com.snacks.player.tv.ui.Screen.Detail(2)) }
        compose.mainClock.advanceTimeBy(800)
        assertFocused("page")
        compose.runOnIdle { navigator.pop() }
        compose.mainClock.advanceTimeBy(800)
        assertFocused("card2")
        assertEquals("Home was built once", 1, homeBuilt)
    }

    /** Search results as the room above them sees them: under 8 dp of padding, a heading (27 dp) over each section's lines. */
    @androidx.compose.runtime.Composable
    private fun searchGrid(grid: androidx.compose.foundation.lazy.grid.LazyGridState) {
        androidx.compose.foundation.lazy.grid.LazyVerticalGrid(
            columns = androidx.compose.foundation.lazy.grid.GridCells.Fixed(4), state = grid, modifier = Modifier.fillMaxSize(),
            contentPadding = androidx.compose.foundation.layout.PaddingValues(top = 8.dp),
        ) {
            listOf("movie", "show", "episode").forEach { type ->
                item(span = { androidx.compose.foundation.lazy.grid.GridItemSpan(maxLineSpan) }, key = "head:$type") { Box(Modifier.height(27.dp)) }
                items(16, key = { "$type:$it" }) { Box(Modifier.height(100.dp)) }
            }
        }
    }

    /** The room's names (px): its top 16 (8 dp), a name 54 tall (27 dp), the cleared room down to 90 (45 dp). */
    private fun roomNames(grid: androidx.compose.foundation.lazy.grid.LazyGridState) =
        com.snacks.player.tv.ui.search.dockedNames(grid.layoutInfo, 16f, 54f, 90f)

    @Test
    fun theSearchRoomNeverHoldsTheWrongNameTheNextHeadingCarriesItsNameInAndPushesTheOldOneOut() {
        val grid = androidx.compose.foundation.lazy.grid.LazyGridState()
        compose.setContent { searchGrid(grid) }
        compose.mainClock.advanceTimeBy(100)
        fun scroll(px: Float) {
            compose.runOnIdle { grid.dispatchRawDelta(px) }
            compose.mainClock.advanceTimeByFrame()
        }
        fun lines() = grid.layoutInfo.visibleItemsInfo.filter { (it.key as String).startsWith("head:") }.map { "${it.key}@${it.offset.y}" }.toString()
        assertEquals(lines(), mapOf("movie" to 16f), roomNames(grid))
        // The shows' heading still below the room (110): the films' name alone, at the top of the room.
        scroll(760f)
        assertEquals(lines(), mapOf("movie" to 16f), roomNames(grid))
        // It has come up into the room (70): its name with it, the films' just above it.
        scroll(40f)
        assertEquals(lines(), mapOf("movie" to 16f, "show" to 70f), roomNames(grid))
        // Further up (40): it pushes the films' name up and out (its foot at the shows' top).
        scroll(30f)
        assertEquals(lines(), mapOf("movie" to -14f, "show" to 40f), roomNames(grid))
        // At the top of the room (16): the shows' name alone.
        scroll(24f)
        assertEquals(lines(), mapOf("show" to 16f), roomNames(grid))
    }

    @Test
    @org.robolectric.annotation.GraphicsMode(org.robolectric.annotation.GraphicsMode.Mode.NATIVE)
    fun theSearchRoomsNamesAreDrawnFromTheGridAsLaidOutInTheSameFrameEveryFrameOfAScroll() {
        // The room's names are worked out in the draw pass (SearchScreen): every frame of an eased scroll, what is drawn is
        // what the grid's lines give as they are laid out in that frame; the incoming name is drawn whenever its heading is
        // in the room, at the heading's own place.
        val grid = androidx.compose.foundation.lazy.grid.LazyGridState()
        val drawn = ArrayList<Map<String, Float>>()
        lateinit var scope: kotlinx.coroutines.CoroutineScope
        lateinit var view: android.view.View
        compose.setContent {
            view = androidx.compose.ui.platform.LocalView.current
            scope = androidx.compose.runtime.rememberCoroutineScope()
            Box(Modifier.fillMaxSize()) {
                searchGrid(grid)
                Box(Modifier.size(10.dp).drawWithContent { drawn += roomNames(grid) })
            }
        }
        compose.mainClock.advanceTimeBy(200)
        compose.mainClock.autoAdvance = false
        compose.runOnIdle { scope.launch { grid.animateScrollBy(900f, androidx.compose.animation.core.tween(400)) } }
        var carried = 0
        repeat(30) { frame ->
            compose.mainClock.advanceTimeByFrame()
            // The frame drawn, as the screen draws it after laying it out.
            compose.runOnUiThread { view.draw(android.graphics.Canvas(android.graphics.Bitmap.createBitmap(view.width, view.height, android.graphics.Bitmap.Config.ARGB_8888))) }
            val laid = roomNames(grid)
            assertEquals("frame $frame: drawn from the grid as laid out in that frame", laid, drawn.last())
            val showHead = grid.layoutInfo.visibleItemsInfo.firstOrNull { it.key == "head:show" }?.let { (it.offset.y - grid.layoutInfo.viewportStartOffset).toFloat() }
            if (showHead != null && showHead < 90f) {
                assertEquals("frame $frame: the shows' name is drawn with its heading", if (showHead <= 18f) 16f else showHead, laid["show"])
                if (showHead > 18f) carried++
            }
        }
        compose.mainClock.autoAdvance = true
        assertTrue("the shows' heading came in through the room during the scroll ($carried frames)", carried > 0)
    }

    /** Select held on the focused element: its key-down, repeated [repeats] times as a remote does (every 50 ms), then up. */
    private fun holdSelect(repeats: Int = 6) {
        val down = android.os.SystemClock.uptimeMillis()
        for (repeat in 0..repeats) {
            val event = android.view.KeyEvent(down, down + repeat * 50L, android.view.KeyEvent.ACTION_DOWN, android.view.KeyEvent.KEYCODE_DPAD_CENTER, repeat)
            // What the activity lets through (MainActivity: SelectRepeats); a menu's window takes every repeat itself.
            val menuInFront = compose.onAllNodes(androidx.compose.ui.test.isRoot()).fetchSemanticsNodes(atLeastOneRootRequired = false).size > 1
            if (menuInFront || SelectRepeats.passes(down = true, repeatCount = repeat)) {
                // To the window in front (a menu the press opened has its own focus).
                val focusedNow = compose.onAllNodes(isFocused())
                val now = focusedNow.fetchSemanticsNodes().size
                if (now > 0) focusedNow[now - 1].performKeyPress(androidx.compose.ui.input.key.KeyEvent(event))
            }
            compose.mainClock.advanceTimeBy(50)
        }
        val up = android.view.KeyEvent(down, down + (repeats + 1) * 50L, android.view.KeyEvent.ACTION_UP, android.view.KeyEvent.KEYCODE_DPAD_CENTER, 0)
        // The release goes to the window in front (a menu the press opened has its own).
        val focused = compose.onAllNodes(isFocused())
        val count = focused.fetchSemanticsNodes().size
        if (count > 0) focused[count - 1].performKeyPress(androidx.compose.ui.input.key.KeyEvent(up))
        compose.mainClock.advanceTimeBy(800)
    }

    /** What a Continue watching row's quick menu did. */
    private class ContinueRow {
        val cards = androidx.compose.runtime.mutableStateListOf(*(1..6).map { "Continue $it" }.toTypedArray())
        val played = ArrayList<String>()
        val details = ArrayList<String>()
        /** The card that has focus in Home's window now (null when none). */
        var focusedCard: String? = null
        lateinit var menus: Map<String, com.snacks.player.tv.ui.home.ContinueMenuState>
        lateinit var entry: com.snacks.player.tv.ui.RowEntry
    }

    /**
     * Home's Continue watching row (its cards as Home draws them, the row remembering its card) over a second row; a card's
     * long press opens its quick menu (ContinueMenu, as Home uses it).
     */
    private fun continueRow(): ContinueRow {
        val row = ContinueRow()
        val menus = HashMap<String, com.snacks.player.tv.ui.home.ContinueMenuState>()
        row.menus = menus
        compose.setContent {
            Column(Modifier.fillMaxSize()) {
                PillButton("Home", onClick = {}, modifier = Modifier.testTag("bar-home"))
                LazyColumn(Modifier.fillMaxSize()) {
                    item(key = "continue") {
                        val entry = rememberRowEntry()
                        row.entry = entry
                        LazyRow(Modifier.rowEntry(entry)) {
                            items(row.cards.size, key = { row.cards[it] }) { i ->
                                val name = row.cards[i]
                                var lit by androidx.compose.runtime.remember { androidx.compose.runtime.mutableStateOf(false) }
                                Box(Modifier.onFocusChanged {
                                    lit = it.hasFocus
                                    if (it.hasFocus) row.focusedCard = name else if (row.focusedCard == name) row.focusedCard = null
                                }) {
                                    val menu = com.snacks.player.tv.ui.home.rememberContinueMenu(entry, i) { lit }
                                    menus[name] = menu
                                    com.snacks.player.tv.ui.LandscapeCard(
                                        name, null, null, 0.5f, 200.dp, onClick = { row.played += name }, onFocused = {},
                                        modifier = Modifier.rowCard(entry, i).padding(end = 12.dp).testTag(name), onLongClick = menu::show,
                                        caption = false,
                                    )
                                    com.snacks.player.tv.ui.home.ContinueMenu(
                                        menu, name, onPlay = { row.played += name }, onDetails = { row.details += name }, onRemove = { row.cards.remove(name) },
                                    )
                                }
                            }
                        }
                    }
                    item(key = "next") {
                        val entry = rememberRowEntry()
                        LazyRow(Modifier.rowEntry(entry)) {
                            items(5) { i ->
                                FocusSurface(onClick = {}, focusedScale = 1.06f, modifier = Modifier.rowCard(entry, i).padding(end = 12.dp).width(200.dp).aspectRatio(16f / 9f).testTag("row2-$i")) {
                                    Box(Modifier.fillMaxSize())
                                }
                            }
                        }
                    }
                }
            }
        }
        compose.mainClock.advanceTimeBy(500)
        focusCard(row, 1)
        return row
    }

    private fun focusCard(row: ContinueRow, index: Int) {
        compose.runOnIdle { row.entry.cards[index]?.requestFocusIfAttached() }
        compose.mainClock.advanceTimeBy(300)
    }

    /** The quick menu's row [label] (in the menu's own window). */
    private fun menuRow(label: String) = compose.onNode(androidx.compose.ui.test.hasText(label) and androidx.compose.ui.test.hasClickAction(), useUnmergedTree = false)

    @Test
    fun aLongPressOnAContinueWatchingCardOpensItsQuickMenuOnPlayAndItsReleaseDoesNothing() {
        val row = continueRow()
        holdSelect()
        assertTrue("the menu is open", row.menus.getValue("Continue 2").open)
        listOf("Play", "Go to details", "Remove from Continue watching").forEach { label -> menuRow(label).assertExists() }
        menuRow("Play").assertIsFocused()
        assertTrue("the press that opened it played nothing (${row.played})", row.played.isEmpty())
        assertEquals("nothing hidden", 6, row.cards.size)
    }

    @Test
    fun theQuickMenusPlayAndGoToDetailsDoTheirJob() {
        val row = continueRow()
        holdSelect()
        menuRow("Play").performKeyInput { pressKey(Key.DirectionCenter) }
        compose.mainClock.advanceTimeBy(800)
        assertEquals("Play plays the card, as its Select", listOf("Continue 2"), row.played)
        focusCard(row, 1)
        holdSelect()
        menuRow("Play").performKeyInput { pressKey(Key.DirectionDown) }
        compose.mainClock.advanceTimeBy(300)
        menuRow("Go to details").assertIsFocused()
        menuRow("Go to details").performKeyInput { pressKey(Key.DirectionCenter) }
        compose.mainClock.advanceTimeBy(800)
        assertEquals("Go to details opens the title", listOf("Continue 2"), row.details)
    }

    @Test
    fun theQuickMenusRemoveHidesTheCardWithFocusOnTheCardBesideIt() {
        val row = continueRow()
        holdSelect()
        menuRow("Play").performKeyInput { pressKey(Key.DirectionDown) }
        compose.mainClock.advanceTimeBy(200)
        menuRow("Go to details").performKeyInput { pressKey(Key.DirectionDown) }
        compose.mainClock.advanceTimeBy(200)
        menuRow("Remove from Continue watching").performKeyInput { pressKey(Key.DirectionCenter) }
        compose.mainClock.advanceTimeBy(1500)
        assertEquals(listOf("Continue 1", "Continue 3", "Continue 4", "Continue 5", "Continue 6"), row.cards.toList())
        assertEquals("focus on the card beside it", "Continue 3", row.focusedCard)
    }

    @Test
    fun backFromTheQuickMenuGivesFocusBackToTheCard() {
        val row = continueRow()
        holdSelect()
        menuRow("Play").assertIsFocused()
        // Back (the menu's own window answers it by dismissing): as onDismissRequest does.
        compose.runOnIdle { row.menus.getValue("Continue 2").closed() }
        compose.mainClock.advanceTimeBy(1000)
        assertTrue("the menu is closed", !row.menus.getValue("Continue 2").open)
        assertEquals("focus on the card again", "Continue 2", row.focusedCard)
        assertTrue("nothing played or hidden", row.played.isEmpty() && row.cards.size == 6)
        // The card's next Select plays it at once (the long press's release went to the menu's window).
        compose.onNode(isFocused()).performKeyInput { pressKey(Key.DirectionCenter) }
        compose.mainClock.advanceTimeBy(300)
        assertEquals("the first Select after the menu plays the card", listOf("Continue 2"), row.played)
    }

    @Test
    fun aHeldSelectEndsItsPressSoTheTileShowsNoneAfterIt() {
        val presses = androidx.compose.foundation.interaction.MutableInteractionSource()
        val pressed = ArrayList<Boolean>()
        var clicks = 0
        var longs = 0
        compose.setContent {
            val now = presses.collectIsPressedAsState().value
            androidx.compose.runtime.SideEffect { if (pressed.lastOrNull() != now) pressed += now }
            Column(Modifier.fillMaxSize()) {
                androidx.tv.material3.Surface(
                    onClick = { clicks++ }, onLongClick = { longs++ }, interactionSource = presses,
                    modifier = Modifier.size(120.dp).pressGuard(presses, { clicks++ }, { longs++ }).testTag("tile"),
                ) {}
            }
        }
        compose.mainClock.advanceTimeBy(300)
        compose.onNodeWithTag("tile").requestFocus()
        compose.mainClock.advanceTimeBy(300)
        holdSelect()
        assertEquals("a held Select: its long press once, no click", 1 to 0, longs to clicks)
        assertEquals("the press drew and ended", listOf(false, true, false), pressed)
        compose.onNode(isFocused()).performKeyInput { pressKey(Key.DirectionCenter) }
        compose.mainClock.advanceTimeBy(300)
        assertEquals("the next Select clicks", 1, clicks)
        assertEquals("and its press ended too", false, pressed.last())
    }

    @Test
    fun aLongPressOnAGridCardOrAHeroButtonDoesNothing() {
        var opened = 0
        var played = 0
        compose.setContent {
            Column(Modifier.fillMaxSize()) {
                PillButton("Resume", onClick = { played++ }, primary = true, modifier = Modifier.testTag("resume"))
                com.snacks.player.tv.ui.PosterCard(
                    com.snacks.player.tv.api.Item(id = 9, type = "movie", title = "A film"), null, 140.dp, onClick = { opened++ }, onFocused = {},
                    modifier = Modifier.testTag("poster"),
                )
            }
        }
        compose.mainClock.advanceTimeBy(500)
        compose.onNodeWithTag("resume").requestFocus()
        compose.mainClock.advanceTimeBy(200)
        holdSelect()
        assertEquals("a held Select on the hero's button does nothing", 0, played)
        compose.onNodeWithTag("poster").requestFocus()
        compose.mainClock.advanceTimeBy(200)
        holdSelect()
        assertEquals("a held Select on a grid card does nothing", 0, opened)
        // A normal Select still works on both.
        compose.onNode(isFocused()).performKeyInput { pressKey(Key.DirectionCenter) }
        compose.mainClock.advanceTimeBy(300)
        assertEquals(1, opened)
        compose.onNodeWithTag("resume").requestFocus()
        compose.mainClock.advanceTimeBy(200)
        compose.onNode(isFocused()).performKeyInput { pressKey(Key.DirectionCenter) }
        compose.mainClock.advanceTimeBy(300)
        assertEquals(1, played)
    }

    @Test
    fun aFocusedCardLeavingItsRowInTheSamePassHandsFocusToACardStillThere() {
        // The focused card goes in the very pass that hands focus back to the screen, and its row is the first thing on
        // it: the row's entry rule must answer with a card still on the screen (the one it remembered is not), never with
        // the one leaving ("FocusRequester is not initialized", the TV's crash when a held Select hid a card).
        val cards = androidx.compose.runtime.mutableStateListOf(*(1..6).map { "Continue $it" }.toTypedArray())
        compose.setContent {
            LazyColumn(Modifier.fillMaxSize()) {
                item(key = "continue") {
                    val entry = rememberRowEntry()
                    LazyRow(Modifier.rowEntry(entry)) {
                        items(cards.size, key = { cards[it] }) { i ->
                            val name = cards[i]
                            FocusSurface(
                                onClick = {}, onLongClick = { cards.remove(name) }, focusedScale = 1.06f,
                                modifier = Modifier.rowCard(entry, i).padding(end = 12.dp).width(200.dp).aspectRatio(16f / 9f).testTag(name),
                            ) { Box(Modifier.fillMaxSize()) }
                        }
                    }
                }
            }
        }
        compose.mainClock.advanceTimeBy(500)
        compose.onNodeWithTag("Continue 2").requestFocus()
        compose.mainClock.advanceTimeBy(300)
        holdSelect()
        assertEquals(listOf("Continue 1", "Continue 3", "Continue 4", "Continue 5", "Continue 6"), cards.toList())
        assertTrue("a card of the row has focus (${focusedName()})", focusedName().startsWith("Continue"))
    }

    @Test
    fun aHeldSelectDoesNothingOnATitlesButtonsOrACastCardAndASelectStillDoes() {
        // A title page (its Play button and cast): a held Select does nothing (no long press there); a Select still acts.
        val page = Severance()
        var played = 0
        var people = 0
        compose.setContent {
            Box(Modifier.fillMaxSize()) {
                val list = com.snacks.player.tv.ui.rememberPageListState()
                com.snacks.player.tv.ui.detail.DetailBody(
                    "http://server", page.show, page.state, page.actions, list, androidx.compose.runtime.remember { androidx.compose.ui.focus.FocusRequester() },
                    play = { played++ }, onPerson = { people++ }, onOpen = {},
                )
            }
        }
        compose.mainClock.advanceTimeBy(1500)
        assertTrue("on the title's first button (${focusedName()})", runCatching { compose.onNode(isFocused()).fetchSemanticsNode() }.isSuccess)
        holdSelect()
        assertEquals("a held Select on the first button does nothing", 0, played + page.firstEpisodePlays)
        compose.onNode(isFocused()).performKeyInput { pressKey(Key.DirectionCenter) }
        compose.mainClock.advanceTimeBy(300)
        assertEquals("a Select plays", 1, played + page.firstEpisodePlays)
        repeat(5) { press(Key.DirectionDown) }
        assertTrue("on Cast (${focusedName()})", focusedName().contains("AS"))
        holdSelect()
        assertEquals("a held Select on a cast card does nothing", 0, people)
        compose.onNode(isFocused()).performKeyInput { pressKey(Key.DirectionCenter) }
        compose.mainClock.advanceTimeBy(300)
        assertEquals("a Select opens the person", 1, people)
    }

    @Test
    fun aHeldSelectOnAGridCardOpensNothingAndASelectOpensItsPageWithBackToTheCard() {
        val navigator = keptScreens(com.snacks.player.tv.ui.Screen.Search)
        assertTrue("on the first album (${focusedName()})", focusedName().contains("Album 1"))
        holdSelect()
        assertEquals("a held Select opens nothing", 1, navigator.stack.size)
        compose.onNode(isFocused()).performKeyInput { pressKey(Key.DirectionCenter) }
        compose.mainClock.advanceTimeBy(1500)
        assertEquals("a Select opens its page", 2, navigator.stack.size)
        // Back from it: the grid's card again, nothing lost on the way.
        backLandsOn(navigator, "Album 1", "Album 2")
    }

    /**
     * Movies' filter bar as Home lays it out: the bar's Home first on the screen, then the chips (FilterChip, FilterMenu and
     * FilterMenus as Home uses them) over a grid whose cards are keyed by the filters (a new filter builds it again).
     */
    private fun filterBar(): Pair<com.snacks.player.tv.ui.home.FilterMenus, androidx.activity.OnBackPressedDispatcher> {
        val menus = com.snacks.player.tv.ui.home.FilterMenus()
        val filters = androidx.compose.runtime.mutableStateOf(com.snacks.player.tv.data.LibraryFilters())
        lateinit var back: androidx.activity.OnBackPressedDispatcher
        compose.setContent {
            back = androidx.activity.compose.LocalOnBackPressedDispatcherOwner.current!!.onBackPressedDispatcher
            Box(Modifier.fillMaxSize()) {
                Column {
                    PillButton("Home", onClick = {}, modifier = Modifier.testTag("bar-home"))
                    val chips = com.snacks.player.tv.data.LibraryChips
                    Row {
                        chips.kinds("movie", emptyList()).forEach { kind ->
                            com.snacks.player.tv.ui.home.FilterChip(
                                chips.label(kind, filters.value, emptyList()), kind == com.snacks.player.tv.data.FilterKind.Sort,
                                chips.isActive(kind, filters.value), menus.chip(kind),
                            ) { menus.show(kind) }
                        }
                    }
                    androidx.compose.runtime.key(filters.value) {
                        Row { (1..4).forEach { PillButton("Card $it", onClick = {}, modifier = Modifier.testTag("card$it")) } }
                    }
                }
                menus.open?.let { kind ->
                    com.snacks.player.tv.ui.home.FilterMenu(
                        title = kind.title,
                        options = com.snacks.player.tv.data.LibraryChips.options(kind, filters.value, null, "movie", emptyList()),
                        onPick = { next -> menus.close(); filters.value = next },
                        onClose = { menus.close() },
                        modifier = Modifier.align(androidx.compose.ui.Alignment.TopEnd),
                    )
                }
            }
        }
        compose.mainClock.advanceTimeBy(500)
        return menus to back
    }

    /** The chip of [kind] (its focus requester), focused, and its menu opened with Select. */
    private fun openFilter(menus: com.snacks.player.tv.ui.home.FilterMenus, kind: com.snacks.player.tv.data.FilterKind) {
        compose.runOnIdle { menus.chip(kind).requestFocus() }
        compose.mainClock.advanceTimeBy(300)
        val chip = focusedName()
        compose.onNode(isFocused()).performKeyInput { pressKey(Key.DirectionCenter) }
        compose.mainClock.advanceTimeBy(600)
        assertTrue("$kind's menu is open with focus in it (${focusedName()}, chip $chip)", menus.open == kind && focusedName() != chip)
    }

    @Test
    fun choosingAFilterLeavesFocusOnItsChipWithTheNewValue() {
        val (menus, _) = filterBar()
        openFilter(menus, com.snacks.player.tv.data.FilterKind.Watched)
        // Down to "Unwatched" (the row under "All") and Select: the grid is built again for the new filter.
        compose.onNode(isFocused()).performKeyInput { pressKey(Key.DirectionDown) }
        compose.mainClock.advanceTimeBy(300)
        compose.onNode(isFocused()).performKeyInput { pressKey(Key.DirectionCenter) }
        compose.mainClock.advanceTimeBy(800)
        assertEquals("the menu has closed", null, menus.open)
        assertTrue("focus is on the Watched chip, showing its new value (${focusedName()})", focusedName().contains("Unwatched"))
        // It is the chip in the bar, not the bar's Home: Left goes to the chip before it, along the row.
        compose.onNode(isFocused()).performKeyInput { pressKey(Key.DirectionLeft) }
        compose.mainClock.advanceTimeBy(300)
        assertTrue("Left moves along the chips (${focusedName()})", !focusedName().contains("Unwatched") && focusedName() != "bar-home")
    }

    @Test
    fun focusStaysInAnOpenFilterMenuEveryWay() {
        val (menus, _) = filterBar()
        openFilter(menus, com.snacks.player.tv.data.FilterKind.Sort)
        val inMenu = { compose.onAllNodes(isFocused() and androidx.compose.ui.test.hasAnyAncestor(androidx.compose.ui.test.hasTestTag("filter-menu")), useUnmergedTree = true).fetchSemanticsNodes().isNotEmpty() }
        // Up from its first option, then Left and Right, then Down past its last: focus never leaves it for a chip.
        (listOf(Key.DirectionUp, Key.DirectionLeft, Key.DirectionRight) + List(12) { Key.DirectionDown }).forEach { key ->
            compose.onAllNodes(isFocused()).onLast().performKeyInput { pressKey(key) }
            compose.mainClock.advanceTimeBy(300)
            assertEquals("the menu stays open after $key", com.snacks.player.tv.data.FilterKind.Sort, menus.open)
            assertTrue("focus is still in the menu after $key (${focusedName()})", inMenu())
        }
        // Held Up, the remote repeating it: still in the menu.
        holdKey(android.view.KeyEvent.KEYCODE_DPAD_UP, 30)
        assertEquals("the menu stays open after a held Up", com.snacks.player.tv.data.FilterKind.Sort, menus.open)
        assertTrue("focus is still in the menu after a held Up (${focusedName()})", inMenu())
    }

    /** [code] held as a remote holds it: its key-down repeated [repeats] times (FLAG_LONG_PRESS on the first repeat), then up. */
    private fun holdKey(code: Int, repeats: Int) {
        val down = android.os.SystemClock.uptimeMillis()
        for (repeat in 0..repeats) {
            val flags = if (repeat == 1) android.view.KeyEvent.FLAG_LONG_PRESS else 0
            val event = android.view.KeyEvent(down, down + repeat * 50L, android.view.KeyEvent.ACTION_DOWN, code, repeat, 0, 0, 0, flags)
            compose.onAllNodes(isFocused()).onLast().performKeyPress(androidx.compose.ui.input.key.KeyEvent(event))
            compose.mainClock.advanceTimeBy(50)
        }
        val up = android.view.KeyEvent(down, down + (repeats + 1) * 50L, android.view.KeyEvent.ACTION_UP, code, 0)
        compose.onAllNodes(isFocused()).onLast().performKeyPress(androidx.compose.ui.input.key.KeyEvent(up))
        compose.mainClock.advanceTimeBy(300)
    }

    @Test
    fun everySelectKeyTheTvLibraryTookClicksHoldsAndDrawsItsPressAsBefore() {
        val presses = androidx.compose.foundation.interaction.MutableInteractionSource()
        val plain = androidx.compose.foundation.interaction.MutableInteractionSource()
        val pressed = ArrayList<String>()
        var clicks = 0
        var longs = 0
        var plainClicks = 0
        compose.setContent {
            val now = presses.collectIsPressedAsState().value
            val plainNow = plain.collectIsPressedAsState().value
            androidx.compose.runtime.SideEffect { pressed += "$now/$plainNow" }
            Column(Modifier.fillMaxSize()) {
                // One with a long press (a Continue watching card), one without (any other tile or button).
                androidx.tv.material3.Surface(onClick = {}, interactionSource = presses, modifier = Modifier.size(80.dp).pressGuard(presses, { clicks++ }, { longs++ }).testTag("long")) {}
                androidx.tv.material3.Surface(onClick = {}, interactionSource = plain, modifier = Modifier.size(80.dp).pressGuard(plain, { plainClicks++ }).testTag("plain")) {}
            }
        }
        compose.mainClock.advanceTimeBy(300)
        // tv-material's Surface took DPAD_CENTER, ENTER and NUMPAD_ENTER (its AcceptableKeys), nothing else.
        val codes = listOf(android.view.KeyEvent.KEYCODE_DPAD_CENTER, android.view.KeyEvent.KEYCODE_ENTER, android.view.KeyEvent.KEYCODE_NUMPAD_ENTER)
        codes.forEachIndexed { n, code ->
            compose.onNodeWithTag("long").requestFocus()
            compose.mainClock.advanceTimeBy(100)
            holdKey(code, 0)
            assertEquals("$code: a press clicks", n + 1, clicks)
            holdKey(code, 8)
            assertEquals("$code: a held press is the long press", n + 1, longs)
            assertEquals("$code: and does not click", n + 1, clicks)
            compose.onNodeWithTag("plain").requestFocus()
            compose.mainClock.advanceTimeBy(100)
            pressed.clear()
            holdKey(code, 8)
            assertEquals("$code: a held press without a long press does nothing", n, plainClicks)
            // Its press drawn from the key-down to the release, as tv-material drew it (no long press: it ended on release).
            assertTrue("$code: drawn while held, ended on release ($pressed)", pressed.contains("false/true") && pressed.last() == "false/false")
            holdKey(code, 0)
            assertEquals("$code: a press clicks", n + 1, plainClicks)
        }
        // BUTTON_A was never Select for it (and is not now); left unconsumed, as before, so the platform's fallback for it
        // (a gamepad's A) still comes as a Select.
        val down = android.os.SystemClock.uptimeMillis()
        val target = compose.onAllNodes(isFocused()).onLast()
        assertTrue("BUTTON_A's press is left to the platform", !target.performKeyPress(androidx.compose.ui.input.key.KeyEvent(android.view.KeyEvent(down, down, android.view.KeyEvent.ACTION_DOWN, android.view.KeyEvent.KEYCODE_BUTTON_A, 0))))
        assertTrue("and its release", !target.performKeyPress(androidx.compose.ui.input.key.KeyEvent(android.view.KeyEvent(down, down + 60, android.view.KeyEvent.ACTION_UP, android.view.KeyEvent.KEYCODE_BUTTON_A, 0))))
        compose.mainClock.advanceTimeBy(300)
        assertEquals(codes.size, plainClicks)
    }

    @Test
    fun aKeyPressedWhileFocusIsBeingRestoredWins() {
        val memory = com.snacks.player.tv.ui.FocusMemory().apply { key = "target" }
        val ready = androidx.compose.runtime.mutableStateOf(false)
        compose.setContent {
            Column(Modifier.fillMaxSize()) {
                PillButton("Other", onClick = {}, modifier = Modifier.testTag("other"))
                // The element focus is being restored to cannot take it for its first frames (as when the screen's window has
                // no focus yet): the restore keeps asking.
                PillButton(
                    "Target", onClick = {},
                    modifier = Modifier.testTag("target")
                        .focusProperties { canFocus = ready.value }
                        .restoreFocus(memory, "target"),
                )
            }
        }
        compose.mainClock.advanceTimeByFrame()
        compose.mainClock.advanceTimeByFrame()
        compose.mainClock.advanceTimeByFrame()
        // A key comes (counted as the activity counts them) and moves focus to Other; then the target could take focus.
        com.snacks.player.tv.ui.KeyActivity.count++
        compose.onNodeWithTag("other").requestFocus()
        compose.runOnIdle { ready.value = true }
        compose.mainClock.advanceTimeBy(300)
        assertFocused("other")
    }

    @Test
    fun aKeyThatTakesFocusNowhereLeavesFocusComingInToTheRestoredElement() {
        val kept = com.snacks.player.tv.ui.KeptFocus()
        val memory = com.snacks.player.tv.ui.FocusMemory().apply { key = "target" }
        val ready = androidx.compose.runtime.mutableStateOf(false)
        // Frame by frame: the key comes while the restore is still asking.
        compose.mainClock.autoAdvance = false
        compose.setContent {
            androidx.compose.runtime.CompositionLocalProvider(com.snacks.player.tv.ui.LocalKeptFocus provides kept) {
                Column(Modifier.fillMaxSize()) {
                    PillButton("Other", onClick = {}, modifier = Modifier.testTag("other"))
                    PillButton(
                        "Target", onClick = {},
                        modifier = Modifier.testTag("target").focusProperties { canFocus = ready.value }.restoreFocus(memory, "target"),
                    )
                }
            }
        }
        repeat(3) { compose.mainClock.advanceTimeByFrame() }
        // A key comes while nothing on the screen has focus (as a press during Back's change of screens): the restore
        // stops asking, and focus stays nowhere.
        com.snacks.player.tv.ui.KeyActivity.count++
        repeat(8) { compose.mainClock.advanceTimeByFrame() }
        compose.runOnIdle { ready.value = true }
        compose.mainClock.advanceTimeBy(100)
        assertTrue("nothing has focus", compose.onAllNodes(isFocused()).fetchSemanticsNodes().isEmpty())
        // Focus coming into the screen from nowhere (the TV asks again at once) comes to the element the restore was for.
        compose.runOnIdle { kept.entry(androidx.compose.ui.focus.FocusDirection.Down).requestFocus() }
        compose.mainClock.advanceTimeBy(100)
        assertFocused("target")
        // Focus in the screen: that restore no longer draws focus coming in.
        compose.onNodeWithTag("other").requestFocus()
        compose.mainClock.advanceTimeBy(100)
        compose.runOnIdle { assertTrue("no element preferred", kept.preferred == null) }
    }

    @Test
    fun aHeldUpIntoTheBarStaysOnThePagesTab() {
        val tabFocus = androidx.compose.ui.focus.FocusRequester()
        compose.setContent {
            Column(Modifier.fillMaxSize()) {
                TopBar(Tab.Movies, {}, com.snacks.player.tv.api.User(1, "adult", "Adult"), {}, false, {}, {}, {}, topFocus = tabFocus)
                // A grid page under it, three rows across the screen.
                (1..3).forEach { row ->
                    Row { (1..6).forEach { PillButton("Card $row-$it", onClick = {}, modifier = Modifier.testTag("card$row-$it")) } }
                }
            }
        }
        compose.mainClock.advanceTimeBy(500)
        compose.onNodeWithTag("card3-6").requestFocus()
        compose.mainClock.advanceTimeBy(300)
        holdKey(android.view.KeyEvent.KEYCODE_DPAD_UP, 30)
        assertEquals("a held Up ends on the page's tab", "Movies", focusedName())
    }

    @Test
    fun leftOnTheBarsFirstTabStaysThere() {
        compose.setContent {
            Column(Modifier.fillMaxSize()) {
                TopBar(Tab.Music, {}, null, {}, false, {}, {}, {})
                androidx.compose.foundation.layout.Spacer(Modifier.height(20.dp))
                // Music's Albums toggle sits below and to the left of the bar's tabs.
                PillButton("Albums", onClick = {}, modifier = Modifier.testTag("albums"))
            }
        }
        compose.mainClock.advanceTimeBy(500)
        compose.onNode(androidx.compose.ui.test.hasText("Home") and androidx.compose.ui.test.hasClickAction()).requestFocus()
        compose.mainClock.advanceTimeBy(300)
        compose.onNode(isFocused()).performKeyInput { pressKey(Key.DirectionLeft) }
        compose.mainClock.advanceTimeBy(300)
        assertEquals("Left on Home stays on Home", "Home", focusedName())
    }

    @Test
    fun upFromAPageLandsOnItsOwnTabAndDownFromTheBarOnItsFirstButton() {
        val tabFocus = androidx.compose.ui.focus.FocusRequester()
        val first = androidx.compose.ui.focus.FocusRequester()
        compose.setContent {
            Column(Modifier.fillMaxSize()) {
                // A page on the Music tab whose buttons sit under the bar's Home and Movies.
                TopBar(Tab.Music, {}, null, {}, false, {}, {}, {}, down = first, topFocus = tabFocus)
                androidx.compose.foundation.layout.Spacer(Modifier.height(30.dp))
                Row {
                    PillButton("Resume", onClick = {}, modifier = Modifier.testTag("resume").focusHandle(first))
                    PillButton("Details", onClick = {}, modifier = Modifier.testTag("details"))
                }
            }
        }
        compose.mainClock.advanceTimeBy(500)
        compose.onNodeWithTag("details").requestFocus()
        compose.mainClock.advanceTimeBy(300)
        compose.onNode(isFocused()).performKeyInput { pressKey(Key.DirectionUp) }
        compose.mainClock.advanceTimeBy(300)
        assertEquals("Up lands on the page's own tab", "Music", focusedName())
        compose.onNode(isFocused()).performKeyInput { pressKey(Key.DirectionDown) }
        compose.mainClock.advanceTimeBy(300)
        assertFocused("resume")
    }

    @Test
    fun downFromThePlayersTimelineLandsOnPlayPause() {
        val scrub = androidx.compose.ui.focus.FocusRequester()
        compose.setContent {
            val scope = androidx.compose.runtime.rememberCoroutineScope()
            val motion = androidx.compose.runtime.remember { com.snacks.player.tv.ui.MenuMotion(scope) }
            Box(Modifier.fillMaxSize()) {
                com.snacks.player.tv.ui.player.Controls(
                    null, com.snacks.player.tv.ui.PlayRequest(1, "A film"),
                    com.snacks.player.tv.ui.player.PlayerViewModel.State(
                        starting = false, playWhenReady = true, durationMs = 600_000, positionMs = 60_000,
                        audio = listOf(com.snacks.player.tv.playback.MenuOption("0", "English", true), com.snacks.player.tv.playback.MenuOption("1", "French", false)),
                        subtitles = listOf(com.snacks.player.tv.playback.MenuOption(null, "Off", true)),
                    ),
                    null, scrub, {}, { _, _ -> }, com.snacks.player.tv.ui.player.Panel.None, motion, {}, { _, _ -> }, {},
                )
            }
        }
        compose.mainClock.advanceTimeBy(500)
        compose.runOnIdle { scrub.requestFocus() }
        compose.mainClock.advanceTimeBy(300)
        compose.onNode(isFocused()).performKeyInput { pressKey(Key.DirectionDown) }
        compose.mainClock.advanceTimeBy(300)
        // The player's buttons name themselves for the debug focus file (they show only a glyph).
        val label = java.io.File(androidx.test.core.app.ApplicationProvider.getApplicationContext<android.content.Context>().filesDir, "focus.txt").readText()
        assertEquals("Down from the timeline lands on play/pause", "Play", label)
    }

    @Test
    fun theSameScreenTwiceInARowIsOneScreen() {
        val navigator = com.snacks.player.tv.ui.Navigator(com.snacks.player.tv.ui.Screen.Home)
        assertTrue(navigator.push(com.snacks.player.tv.ui.Screen.Detail(7)))
        assertTrue("a second push of the same page does nothing", !navigator.push(com.snacks.player.tv.ui.Screen.Detail(7)))
        assertTrue(navigator.push(com.snacks.player.tv.ui.Screen.Person(3)))
        assertTrue(navigator.push(com.snacks.player.tv.ui.Screen.Detail(7)))
        assertEquals(4, navigator.stack.size)
        navigator.pop()
        assertEquals(com.snacks.player.tv.ui.Screen.Person(3), navigator.top.screen)
    }

    @Test
    fun backFromAFilterMenuLeavesFocusOnItsChip() {
        val (menus, back) = filterBar()
        openFilter(menus, com.snacks.player.tv.data.FilterKind.Genre)
        compose.runOnIdle { back.onBackPressed() }
        compose.mainClock.advanceTimeBy(800)
        assertEquals("the menu has closed", null, menus.open)
        assertTrue("focus is on the Genre chip (${focusedName()})", focusedName().contains("Genre"))
        // The sort menu the same way.
        openFilter(menus, com.snacks.player.tv.data.FilterKind.Sort)
        compose.runOnIdle { back.onBackPressed() }
        compose.mainClock.advanceTimeBy(800)
        assertTrue("focus is on the sort chip (${focusedName()})", focusedName().contains("Title"))
    }

    @Test
    fun upFromAPagesTopRowLandsInTheBarExactlyWhereItDidBeforeTheSidewaysGuard() {
        // Up from every place along a page's top row (sixteen columns across the screen: the cards, buttons and keys of
        // every screen's first row sit somewhere along it), with and without the avatar and Now playing: the bar's button
        // it lands on is the same with the sideways guard as without it.
        val guard = androidx.compose.runtime.mutableStateOf(false)
        val profile = androidx.compose.runtime.mutableStateOf<com.snacks.player.tv.api.User?>(null)
        val music = androidx.compose.runtime.mutableStateOf(false)
        compose.setContent {
            androidx.compose.foundation.layout.Column(Modifier.fillMaxSize()) {
                TopBar(Tab.Movies, {}, profile.value, {}, music.value, {}, {}, {}, sidewaysGuard = guard.value)
                androidx.compose.foundation.layout.Spacer(Modifier.height(40.dp))
                androidx.compose.foundation.layout.Row(Modifier.fillMaxWidth()) {
                    (0 until 16).forEach { i -> Box(Modifier.weight(1f).height(60.dp).testTag("s$i").focusable()) }
                }
            }
        }
        val hal = com.snacks.player.tv.api.User(id = 1, displayName = "Hal", avatar = com.snacks.player.tv.api.Avatar(initials = "HA"))
        val landed = mapOf(false to ArrayList<String>(), true to ArrayList())
        for ((who, playing) in listOf(null to false, hal to false, hal to true)) {
            for (on in listOf(false, true)) {
                // The bar changes only while focus is on the page (as on the TV, where it never changes under focus).
                compose.onNodeWithTag("s0").requestFocus()
                compose.mainClock.advanceTimeBy(100)
                compose.runOnIdle {
                    profile.value = who
                    music.value = playing
                    guard.value = on
                }
                compose.mainClock.advanceTimeBy(300)
                for (i in 0 until 16) {
                    compose.onNodeWithTag("s$i").requestFocus()
                    compose.mainClock.advanceTimeBy(100)
                    compose.onNode(isFocused()).performKeyInput { pressKey(Key.DirectionUp) }
                    compose.mainClock.advanceTimeBy(300)
                    landed.getValue(on) += "${who != null}/$playing/s$i -> ${focusedName()}"
                }
            }
        }
        assertTrue("Up reaches the bar", landed.getValue(false).none { it.endsWith("-> nothing") || it.contains(Regex("-> s\\d+$")) })
        val places = landed.getValue(false).map { it.substringAfter("-> ") }.toSet()
        assertTrue("Up lands on the bar's different buttons along the row ($places)", places.size >= 4)
        assertEquals(landed.getValue(false), landed.getValue(true))
    }

    @Test
    fun rightOrLeftAtTheEndOfARowNeverJumpsUpIntoTheTopBar() {
        // A page's line narrower than the screen (a filmography line) under the bar, whose Search sits up to its right.
        compose.setContent {
            androidx.compose.foundation.layout.Column(Modifier.fillMaxSize()) {
                TopBar(Tab.Movies, {}, null, {}, false, {}, {}, {})
                FocusSurface(
                    onClick = {}, focusedScale = 1f,
                    modifier = Modifier.padding(horizontal = 48.dp).fillMaxWidth(0.6f).testTag("line"),
                ) { Text("A line") }
            }
        }
        compose.onNodeWithTag("line").requestFocus()
        compose.mainClock.advanceTimeBy(300)
        compose.onNode(isFocused()).performKeyInput { pressKey(Key.DirectionRight) }
        compose.mainClock.advanceTimeBy(300)
        assertFocused("line")
        compose.onNode(isFocused()).performKeyInput { pressKey(Key.DirectionLeft) }
        compose.mainClock.advanceTimeBy(300)
        assertFocused("line")
        // Up still goes into the bar.
        compose.onNode(isFocused()).performKeyInput { pressKey(Key.DirectionUp) }
        compose.mainClock.advanceTimeBy(300)
        assertTrue("Up reaches the bar (${focusedName()})", focusedName() != "line")
    }

    @Test
    fun aScreenShownAgainGivesFocusToTheCardThatOpenedThePageAboveNotToItsFirstFocus() {
        val memory = com.snacks.player.tv.ui.OpenerMemory().apply { opening("card:2"); arm() }
        compose.setContent {
            androidx.compose.runtime.CompositionLocalProvider(com.snacks.player.tv.ui.LocalOpener provides memory) {
                val returning = com.snacks.player.tv.ui.returningToOpener()
                androidx.compose.foundation.layout.Column {
                    PillButton("First", onClick = {}, modifier = Modifier.initialFocus(!returning))
                    PillButton("Card", onClick = {}, modifier = Modifier.returnFocus("card:2"))
                }
            }
        }
        compose.mainClock.advanceTimeBy(500)
        assertTrue("the card that opened the page has focus (${focusedName()})", focusedHas("Card"))
        assertTrue("once", !memory.returning)
    }

    @Test
    fun backFromAPageACardOpenedReturnsToThatCardOnceAndNothingElseDoes() {
        val navigator = com.snacks.player.tv.ui.Navigator(com.snacks.player.tv.ui.Screen.Home)
        val title = com.snacks.player.tv.ui.Screen.Detail(7)
        navigator.push(title)
        val page = navigator.top
        // A cast card opens a person: Back returns to that card.
        page.opener.opening("cast:12")
        navigator.push(com.snacks.player.tv.ui.Screen.Person(12))
        assertTrue(!page.opener.returning)
        navigator.pop()
        assertTrue("Back returns to the card", page.opener.returning)
        assertEquals("cast:12", page.opener.key)
        page.opener.done()
        // A page opened from anything else (a button): Back returns to nothing in particular (the page's own first focus).
        navigator.push(com.snacks.player.tv.ui.Screen.NowPlaying)
        navigator.pop()
        assertTrue("nothing to return to", !page.opener.returning)
    }

    @Test
    fun aMenuEasesThroughSeveralDrawnFramesEvenWhenFramesComeSlowly() {
        val value = androidx.compose.runtime.mutableFloatStateOf(0f)
        val clock = SlowFrames(value)
        kotlinx.coroutines.runBlocking(clock) {
            val from = clock.withFrameNanos { it }
            com.snacks.player.tv.ui.easeFrames(value, 1f, 220, 7, com.snacks.player.tv.ui.Settle, from)
        }
        val steps = clock.drawn + value.floatValue
        val between = steps.count { it > 0f && it < 1f }
        assertTrue("a 220 ms ease at 10 frames a second still shows 6 in-between steps (saw $between: $steps)", between >= 6)
        assertEquals(1f, value.floatValue, 0f)
    }
}
