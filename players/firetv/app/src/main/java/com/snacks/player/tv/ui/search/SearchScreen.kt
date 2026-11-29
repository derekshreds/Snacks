package com.snacks.player.tv.ui.search

import com.snacks.player.tv.ui.CutText
import androidx.compose.ui.draw.clipToBounds
import androidx.compose.ui.layout.layout
import com.snacks.player.tv.ui.surfaceFocus
import com.snacks.player.tv.ui.pressGuard
import com.snacks.player.tv.ui.requestFocusIfAttached
import com.snacks.player.tv.ui.focusHandle
import com.snacks.player.tv.ui.gridCard
import com.snacks.player.tv.ui.isAttached
import com.snacks.player.tv.ui.keptFocus
import com.snacks.player.tv.ui.fadeBottomEdge
import com.snacks.player.tv.ui.fadeTopEdge
import com.snacks.player.tv.ui.debugFocus
import com.snacks.player.tv.ui.returnFocus
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.ui.unit.sp
import androidx.compose.runtime.setValue
import androidx.compose.runtime.remember
import androidx.compose.runtime.mutableStateOf
import androidx.compose.ui.focus.onFocusChanged
import androidx.compose.ui.input.key.onPreviewKeyEvent
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.fillMaxHeight
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.border
import androidx.compose.foundation.background
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.PaddingValues
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.lazy.grid.GridCells
import androidx.compose.foundation.lazy.grid.GridItemSpan
import androidx.compose.foundation.lazy.grid.LazyVerticalGrid
import androidx.compose.foundation.lazy.grid.items
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.runtime.Composable
import androidx.compose.runtime.collectAsState
import androidx.compose.runtime.getValue
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.snapshotFlow
import androidx.compose.ui.graphics.graphicsLayer
import androidx.compose.ui.draw.drawWithContent
import androidx.compose.ui.graphics.drawscope.clipRect
import androidx.compose.ui.graphics.drawscope.translate
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.unit.dp
import androidx.lifecycle.ViewModel
import androidx.lifecycle.viewModelScope
import androidx.lifecycle.viewmodel.compose.viewModel
import androidx.tv.material3.MaterialTheme
import androidx.tv.material3.Text
import com.snacks.player.tv.AppGraph
import com.snacks.player.tv.api.ApiException
import com.snacks.player.tv.api.Item
import com.snacks.player.tv.auth.DebugSignIn
import com.snacks.player.tv.data.SearchModel
import com.snacks.player.tv.ui.ErrorText
import com.snacks.player.tv.ui.FocusSurface
import com.snacks.player.tv.ui.Navigator
import com.snacks.player.tv.ui.Palette
import com.snacks.player.tv.ui.PillButton
import com.snacks.player.tv.ui.PosterCard
import com.snacks.player.tv.ui.Screen
import com.snacks.player.tv.ui.Spinner
import com.snacks.player.tv.ui.TvTextField
import com.snacks.player.tv.ui.initialFocus
import kotlinx.coroutines.Job
import kotlinx.coroutines.delay
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.flow.update
import kotlinx.coroutines.launch
import com.snacks.player.tv.ui.withText

class SearchViewModel(private val graph: AppGraph) : ViewModel() {
    data class State(
        val query: String = "",
        val groups: List<SearchModel.Group> = emptyList(),
        val searching: Boolean = false,
        val searched: Boolean = false,
        val recent: List<String> = emptyList(),
        val error: String? = null,
        /** A recent search was picked: its chips stay (with focus) until its results replace them. */
        val picked: Boolean = false,
    )

    private val recents = graph.recentSearches()
    private val _state = MutableStateFlow(State(recent = recents.list()))
    val state: StateFlow<State> = _state.asStateFlow()
    private var job: Job? = null

    /** Search as it was when its profile was left (the picker's Cancel or Back brought it back), until its results are scrolled there. */
    var placeBack: com.snacks.player.tv.ui.SearchPlace? = graph.leftScreens.searchBack()?.takeIf { it.query.isNotBlank() }
        private set

    init {
        // Debug builds: a launch's `debugQuery` arrives as if typed (no text is ever typed on the TV by a check).
        DebugSignIn.pendingQuery.value?.let { query ->
            DebugSignIn.pendingQuery.value = null
            type(query)
        }
        placeBack?.let { type(it.query) }
        // Search's place noted for the picker to come back to (its query; how far its results are scrolled: SearchScreen).
        viewModelScope.launch(com.snacks.player.tv.LaunchFailures.handler) {
            _state.collect { now ->
                if (graph.leftScreens.searchNow?.query != now.query) graph.leftScreens.searchNow = com.snacks.player.tv.ui.SearchPlace(now.query)
            }
        }
    }

    /** The results are scrolled back to where they were ([placeBack]), or there were none: nothing more to come back to. */
    fun placeReached() {
        placeBack = null
    }

    /** New text: an empty field clears at once; anything else waits for typing to settle (only the newest query lands). */
    fun type(text: String) {
        _state.update { it.copy(query = text, error = null, picked = false) }
        job?.cancel()
        val query = SearchModel.normalize(text)
        if (query.isEmpty()) {
            _state.update { it.copy(groups = emptyList(), searching = false, searched = false) }
            return
        }
        job = viewModelScope.launch(com.snacks.player.tv.LaunchFailures.handler) {
            delay(SearchModel.DEBOUNCE_MS)
            _state.update { it.copy(searching = true) }
            try {
                val page = graph.media.search(query, SearchModel.TYPES.joinToString(","), 20)
                _state.update { it.copy(groups = SearchModel.visibleGroups(page), searching = false, searched = true) }
            } catch (error: ApiException) {
                _state.update { it.copy(searching = false, error = error.message) }
            }
        }
    }

    /** A result was opened: the query joins the recent searches. */
    fun opened() {
        _state.update { it.copy(recent = recents.add(it.query)) }
    }

    fun clearRecent() = _state.update { it.copy(recent = recents.clear()) }

    /** A recent search picked: searched as typed text is; its chips stay until its results are in ([State.picked]). */
    fun pick(text: String) {
        type(text)
        _state.update { it.copy(picked = true, groups = emptyList(), searched = false) }
    }

    /** The picked search's results have taken focus (or the keypad has). */
    fun pickedDone() = _state.update { it.copy(picked = false) }
}

@OptIn(androidx.compose.foundation.ExperimentalFoundationApi::class)
@Composable
fun SearchScreen(graph: AppGraph, navigator: Navigator) {
    val vm = viewModel { SearchViewModel(graph) }
    val state by vm.state.collectAsState()
    val base = graph.auth.serverBase
    // Back (BackLadder): up to the top bar first (the results back at their start), then Home.
    val pageResults = com.snacks.player.tv.ui.rememberNearGridState()
    // How far the results are scrolled, noted for the picker's Cancel (or Back) to come back to (SearchViewModel.placeBack).
    LaunchedEffect(pageResults) {
        androidx.compose.runtime.snapshotFlow { pageResults.firstVisibleItemIndex to pageResults.firstVisibleItemScrollOffset }.collect { (index, offset) ->
            val noted = graph.leftScreens.searchNow
            if (noted != null && vm.placeBack == null && noted.query == vm.state.value.query) graph.leftScreens.searchNow = noted.copy(firstIndex = index, firstOffset = offset)
        }
    }
    val topFocus = remember { androidx.compose.ui.focus.FocusRequester() }
    // The keypad's first key.
    val firstKey = remember { androidx.compose.ui.focus.FocusRequester() }
    // The first result, which a picked recent search gives focus to once its results are in (the keypad when there are none).
    val firstResult = remember { androidx.compose.ui.focus.FocusRequester() }
    val keptHere = com.snacks.player.tv.ui.LocalKeptFocus.current
    LaunchedEffect(state.picked, state.searched) {
        if (!state.picked || !state.searched) return@LaunchedEffect
        if (state.groups.isNotEmpty()) {
            repeat(30) { if (!firstResult.isAttached) androidx.compose.runtime.withFrameNanos { } }
        }
        keptHere?.hold = false
        if (!firstResult.requestFocusIfAttached()) firstKey.requestFocusIfAttached()
        vm.pickedDone()
    }
    var barFocused by remember { mutableStateOf(false) }
    val backScope = androidx.compose.runtime.rememberCoroutineScope()
    com.snacks.player.tv.ui.PageBack(
        enabled = navigator.top.screen == Screen.Search,
        onHome = false,
        atTop = { barFocused },
        toTop = {
            topFocus.requestFocusIfAttached()
            backScope.launch { pageResults.animateScrollToItem(0) }
        },
        home = {
            com.snacks.player.tv.ui.TabRequests.atTop = true
            com.snacks.player.tv.ui.TabRequests.pending.value = com.snacks.player.tv.ui.home.Tab.Home
            while (navigator.canPop) navigator.pop()
        },
        askExit = {},
    )

    // Back from a result this page opened: focus goes back to its card (the keypad's first key stands aside).
    val opener = com.snacks.player.tv.ui.LocalOpener.current
    val returning = com.snacks.player.tv.ui.returningToOpener()
    val open: (Item) -> Unit = { item ->
        vm.opened()
        when (item.type) {
            "track" -> {
                // A song plays from its album, starting with it.
                val albumId = item.parent?.id ?: item.album?.id
                if (albumId != null) navigator.push(Screen.Detail(albumId)) else Unit
            }
            // (An episode: its show's page, landed on it.)
            else -> navigator.push(com.snacks.player.tv.ui.detailsOf(item))
        }
    }

    // The desktop's TV search (search.js:82-85, search.css:125-154): the query on a field with its magnifier, an on-screen
    // A–Z / 0–9 keypad under it (no system keyboard), and the results as poster grids beside it.
    androidx.compose.foundation.layout.Box(Modifier.fillMaxSize()) {
    // The top bar with Search selected; the pad starts under it (search.css: the pad at 132 px).
    Row(Modifier.fillMaxSize().padding(start = 48.dp, top = 66.dp)) {
        Column(Modifier.width(194.dp)) {
            Row(
                // The field: platter-rest with a hairline; the query in title-sm semibold; "Search" as its placeholder.
                Modifier.fillMaxWidth().height(34.dp.withText())
                    .background(Palette.PlatterRest, RoundedCornerShape(6.dp))
                    .border(0.5.dp, Palette.Hairline, RoundedCornerShape(6.dp))
                    .padding(horizontal = 10.dp),
                verticalAlignment = Alignment.CenterVertically,
            ) {
                MagnifierGlyph(Palette.Text2)
                Spacer(Modifier.width(8.dp))
                // A query longer than the field keeps its end (where the next letter goes) in view; one that fits sits as ever.
                Text(
                    state.query.ifEmpty { "Search" },
                    style = MaterialTheme.typography.bodyLarge.copy(fontSize = 13.65.sp, fontWeight = androidx.compose.ui.text.font.FontWeight.SemiBold),
                    color = if (state.query.isEmpty()) Palette.Text3 else Palette.Text,
                    maxLines = 1,
                    softWrap = false,
                    modifier = Modifier.weight(1f).clipToBounds().layout { measurable, constraints ->
                        val placeable = measurable.measure(constraints.copy(minWidth = 0, maxWidth = androidx.compose.ui.unit.Constraints.Infinity))
                        val width = constraints.maxWidth
                        layout(width, placeable.height) { placeable.place(if (placeable.width > width) width - placeable.width else 0, 0) }
                    },
                )
                if (state.searching) Spinner(size = 14.dp)
            }
            Spacer(Modifier.height(9.dp))
            Row(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                KeypadKey("Space", Modifier.weight(1f)) { vm.type(state.query + " ") }
                // Delete held deletes on, as a keyboard's does (the other keys act once).
                KeypadKey("⌫  Delete", Modifier.weight(1f), repeats = true) { vm.type(vm.state.value.query.dropLast(1)) }
            }
            Spacer(Modifier.height(6.dp))
            val keys = ('A'..'Z').map { it.toString() } + (1..9).map { it.toString() } + "0"
            keys.chunked(6).forEachIndexed { row, chunk ->
                Row(horizontalArrangement = Arrangement.spacedBy(4.dp), modifier = Modifier.padding(vertical = 2.dp)) {
                    chunk.forEachIndexed { column, key ->
                        KeypadKey(
                            key,
                            Modifier.size(29.dp).initialFocus(row == 0 && column == 0 && !returning).then(if (row == 0 && column == 0) Modifier.focusHandle(firstKey) else Modifier),
                        ) { vm.type(state.query + key.lowercase()) }
                    }
                }
            }
            Spacer(Modifier.height(6.dp))
            KeypadKey("✕  Clear", Modifier.fillMaxWidth()) { vm.type("") }
            ErrorText(state.error, Modifier.padding(top = 10.dp))
        }
        Spacer(Modifier.width(24.dp))
        val results = pageResults
        // New results show from their top in the same frame they arrive (the list keeps its place by a section both sets
        // share, so a shorter query came in scrolled past its first sections). Asked for every time: in this frame the
        // list still reads as at its top (the old first section), and its own anchoring moves it only as it lays out.
        val shownGroups = remember { arrayOf<Any?>(state.groups) }
        // New results replacing those focus was in (a query typed, then Down into the old results before it was searched):
        // if the result with focus went with them, focus goes to the first new result, or the keypad when nothing was
        // found (as for a picked search), never on to the top bar; meanwhile focus coming in waits (hold).
        val resultsFocused = remember { booleanArrayOf(false) }
        val reseat = remember { androidx.compose.runtime.mutableIntStateOf(0) }
        LaunchedEffect(reseat.intValue) {
            if (reseat.intValue == 0) return@LaunchedEffect
            try {
                repeat(2) { androidx.compose.runtime.withFrameNanos { } }
                if (!resultsFocused[0]) {
                    if (state.groups.isNotEmpty()) repeat(30) { if (!firstResult.isAttached) androidx.compose.runtime.withFrameNanos { } }
                    if (!firstResult.requestFocusIfAttached()) firstKey.requestFocusIfAttached()
                }
            } finally {
                keptHere?.hold = false
            }
        }
        // (Read as the new results are composed, before the result with focus may leave with the old ones.)
        val focusWasIn = shownGroups[0] !== state.groups && resultsFocused[0]
        androidx.compose.runtime.SideEffect {
            if (shownGroups[0] !== state.groups) {
                shownGroups[0] = state.groups
                // (Search come back to from the picker: its results as far down as they were.)
                val place = vm.placeBack
                if (place != null && state.groups.isNotEmpty()) results.requestScrollToItem(place.firstIndex, place.firstOffset) else results.requestScrollToItem(0)
                if (place != null && (state.searched || state.error != null)) vm.placeReached()
                if (focusWasIn) {
                    keptHere?.hold = true
                    reseat.intValue++
                }
            }
        }
        // Up and Down along the results: one line a press, in the same column (a shorter line's last), however fast they
        // come (GridMoves). The lines: each section's results four to a line, after the items above the sections.
        val moveScope = androidx.compose.runtime.rememberCoroutineScope()
        val moves = remember(results) { com.snacks.player.tv.ui.GridMoves(results, moveScope) }
        val showsAbove = state.query.isBlank() || (state.picked && !state.searched)
        val above = when {
            showsAbove -> 1
            state.searched && state.groups.isEmpty() -> 1
            else -> 0
        }
        val resultIndex = remember(state.groups, above) {
            val indices = HashMap<String, Int>()
            val lines = ArrayList<IntRange>()
            var at = above
            for (group in state.groups) {
                at++
                group.items.forEachIndexed { n, item -> indices["${group.type}:${item.id}"] = at + n }
                for (start in group.items.indices step SEARCH_COLUMNS) lines += (at + start) until (at + minOf(group.items.size, start + SEARCH_COLUMNS))
                at += group.items.size
            }
            indices to com.snacks.player.tv.ui.GridLines(lines)
        }
        androidx.compose.runtime.SideEffect {
            moves.lines = resultIndex.second
            moves.indexOf = { key, _ -> resultIndex.first[key] }
        }
        // Whole lines, with the heading of the section you are in: the current line settles under a heading's room (the
        // top padding, the heading, the gap), so the first line of a section never moves when entered and its heading stays.
        // Once scrolled, that room is cleared and holds the current section's name, so a later line keeps its heading too.
        val headingRoom = SEARCH_TOP + SEARCH_HEADING + SEARCH_GAP
        // The names in the room follow the scroll, not the focus ([dockedNames]): the next section's heading, as it comes up
        // into the cleared room, carries its name on (drawn there where the list is cleared) and pushes the name above it
        // out, so the room never holds the wrong name. Worked out as the frame is drawn, from the grid as laid out in that
        // very frame. At rest: the current section's name at the top of the room, as before.
        val density = androidx.compose.ui.platform.LocalDensity.current
        val dockTopPx = with(density) { SEARCH_TOP.toPx() }
        val dockHeadingPx = with(density) { SEARCH_HEADING.toPx() }
        val roomPx = with(density) { (headingRoom - SEARCH_CLEAR_INSET).toPx() }
        Box(Modifier.weight(1f).fillMaxHeight()) {
        androidx.compose.runtime.CompositionLocalProvider(androidx.compose.foundation.gestures.LocalBringIntoViewSpec provides com.snacks.player.tv.ui.rememberPivotSpec(headingRoom)) {
        LazyVerticalGrid(
            columns = GridCells.Fixed(SEARCH_COLUMNS),
            state = results,
            contentPadding = PaddingValues(top = SEARCH_TOP, end = SEARCH_END, bottom = 300.dp),
            horizontalArrangement = Arrangement.spacedBy(SEARCH_COLUMN_GAP),
            verticalArrangement = Arrangement.spacedBy(SEARCH_GAP),
            // (Its name for the tests, whose walks hold its far edge: nothing drawn changes.)
            modifier = Modifier.fillMaxSize().fadeTopEdge(results.canScrollBackward, height = 2.dp, clear = headingRoom - SEARCH_CLEAR_INSET).fadeBottomEdge(results.canScrollForward)
                .testTag("search-results")
                .onFocusChanged {
                    resultsFocused[0] = it.hasFocus
                    moves.inGrid = it.hasFocus
                }
                .onPreviewKeyEvent { moves.key(it) },
        ) {
            // A picked recent search keeps its chips (and focus on its chip) until its results replace them.
            if (state.query.isBlank() || (state.picked && !state.searched)) {
                if (state.recent.isEmpty()) {
                    // The empty state (search.js:175): the magnifier, "Find something to watch" and what can be found.
                    item(span = { GridItemSpan(maxLineSpan) }, key = "empty") {
                        Column(Modifier.fillMaxWidth().padding(top = 110.dp, end = 48.dp), horizontalAlignment = Alignment.CenterHorizontally) {
                            com.snacks.player.tv.ui.SnacksIcon("search", Palette.Text3, 24.dp)
                            Spacer(Modifier.height(12.dp))
                            Text("Find something to watch", style = MaterialTheme.typography.titleMedium, color = Palette.Text)
                            Spacer(Modifier.height(4.dp))
                            Text("Search movies, shows, episodes, artists, albums and songs.", style = MaterialTheme.typography.bodyMedium, color = Palette.Text2)
                        }
                    }
                }
                if (state.recent.isNotEmpty()) {
                    item(span = { GridItemSpan(maxLineSpan) }, key = "recent") {
                        Column {
                            Row(verticalAlignment = Alignment.CenterVertically) {
                                Text("Recent searches", style = MaterialTheme.typography.titleMedium, color = Palette.Text)
                                Spacer(Modifier.width(16.dp))
                                // Clearing takes this row away: focus goes to the keypad first (it fell to the top bar).
                                PillButton("Clear history", onClick = { firstKey.requestFocusIfAttached(); vm.clearRecent() })
                            }
                            Spacer(Modifier.height(12.dp))
                            // Recent searches too long for the line slide along it (SlidingRow): each keeps its size, the one with
                            // focus always on (the line squeezed the last ones out of reach).
                            // (Its name for the tests, which check the chip with focus against its edges: nothing drawn changes.)
                            com.snacks.player.tv.ui.SlidingRow(
                                Modifier.testTag("search-recents"), horizontalArrangement = Arrangement.spacedBy(8.dp), backOnLeave = true, feather = Palette.Canvas,
                            ) {
                                // A recent search picked: focus stays on its chip until its results take this row's place, then goes to the
                                // first result (the keypad when there is none); meanwhile focus coming back into the screen waits (hold).
                                state.recent.forEach { recent -> PillButton(recent, onClick = { keptHere?.hold = true; vm.pick(recent) }, shape = RoundedCornerShape(50)) }
                            }
                        }
                    }
                }
            } else if (state.searched && state.groups.isEmpty()) {
                item(span = { GridItemSpan(maxLineSpan) }, key = "none") {
                    Text("No results for “${state.query.trim()}”.", style = MaterialTheme.typography.bodyLarge, color = Palette.Text2)
                }
            }
            state.groups.forEach { group ->
                item(span = { GridItemSpan(maxLineSpan) }, key = "head:${group.type}") {
                    SearchHeading(group.label)
                }
                items(group.items, key = { "${group.type}:${it.id}" }) { item ->
                    // (The live results may have changed under this item before the grid has dropped it: never first() on them.)
                    val first = group === state.groups.firstOrNull() && item === group.items.firstOrNull()
                    val resultKey = "${group.type}:${item.id}"
                    val index = resultIndex.first[resultKey] ?: -1
                    // (Timing builds, `gridrequesters`: a requester, an effect and a focus callback per result again, to compare.)
                    val requester = if (com.snacks.player.tv.PerfSwitches.gridRequesters) remember { androidx.compose.ui.focus.FocusRequester() } else null
                    if (requester != null) androidx.compose.runtime.DisposableEffect(index, requester) {
                        val ask = { requester.requestFocusIfAttached() }
                        moves.attach(index, ask)
                        onDispose { moves.detach(index, ask) }
                    }
                    Column(
                        (if (first) Modifier.focusHandle(firstResult) else Modifier)
                            .then(if (requester != null) Modifier.onFocusChanged { moves.focus(index, resultKey, it.hasFocus) } else Modifier.gridCard(moves, index, resultKey)),
                    ) {
                        if (item.type == "episode") {
                            // An episode keeps its widescreen still.
                            val still = item.artwork.thumb ?: item.artwork.backdrop ?: item.grandparent?.artwork?.backdrop
                            // The caption below names it; the still carries only its progress.
                            com.snacks.player.tv.ui.LandscapeCard(
                                item.title, null, com.snacks.player.tv.data.Artwork.url(base, still, 400), com.snacks.player.tv.data.Catalog.progress(item),
                                146.dp, { opener?.opening("result:${group.type}:${item.id}"); open(item) }, {}, Modifier.fillMaxWidth().then(if (requester != null) Modifier.focusHandle(requester) else Modifier).returnFocus("result:${group.type}:${item.id}").debugFocus { "card ${item.title}" }, caption = false, nameOnArt = false,
                            )
                        } else {
                            PosterCard(item = item, base = base, width = SEARCH_CARD, onClick = { opener?.opening("result:${group.type}:${item.id}"); open(item) }, onFocused = {}, modifier = Modifier.fillMaxWidth().then(if (requester != null) Modifier.focusHandle(requester) else Modifier).returnFocus("result:${group.type}:${item.id}").debugFocus { "card ${item.title}" })
                        }
                        Spacer(Modifier.height(12.dp))
                        com.snacks.player.tv.ui.home.CardCaption(item.title, com.snacks.player.tv.data.Catalog.gridSubtitle(item))
                    }
                }
            }
        }
        }
        // The current section's name, in the cleared room above the current line (only once the results have scrolled):
        // every section's name is laid out there, and only the current one is drawn.
        state.groups.forEach { group ->
            androidx.compose.runtime.key(group.type) {
                SearchHeading(
                    group.label,
                    Modifier.padding(top = SEARCH_TOP).drawWithContent {
                        if (!results.canScrollBackward) return@drawWithContent
                        val y = dockedNames(results.layoutInfo, dockTopPx, dockHeadingPx, roomPx)[group.type] ?: return@drawWithContent
                        // Laid out at the top of the room; drawn at [y], within the room (above it pushed out, below it the list).
                        clipRect(left = -size.width, top = 0f, right = size.width * 2, bottom = roomPx - dockTopPx) {
                            translate(top = y - dockTopPx) { this@drawWithContent.drawContent() }
                        }
                    },
                )
            }
        }
        }
    }
    com.snacks.player.tv.ui.PageTopBar(graph, navigator, null, solid = true, searchSelected = true, topFocus = topFocus, onBarFocus = { barFocused = it })
    }
}

/** A keypad key (search.css:125): a platter at rest, the white platter under a dark label when current. */
@Composable
private fun KeypadKey(label: String, modifier: Modifier = Modifier, repeats: Boolean = false, onClick: () -> Unit) {
    var focused by remember { mutableStateOf(false) }
    val context = androidx.compose.ui.platform.LocalContext.current
    val presses = androidx.compose.runtime.remember { androidx.compose.foundation.interaction.MutableInteractionSource() }
    androidx.tv.material3.Surface(
        onClick = onClick,
        interactionSource = presses,
        modifier = modifier.height(29.dp.withText()).surfaceFocus(presses, onClick, onRepeat = if (repeats) onClick else null) {
            if (it.isFocused != focused) com.snacks.player.tv.ui.DebugFocus.mark(context, "key $label", it.isFocused)
            focused = it.isFocused
        },
        shape = androidx.tv.material3.ClickableSurfaceDefaults.shape(shape = RoundedCornerShape(6.dp)),
        colors = androidx.tv.material3.ClickableSurfaceDefaults.colors(
            containerColor = Palette.PlatterRest,
            contentColor = Palette.Text,
            focusedContainerColor = Palette.Platter,
            focusedContentColor = Palette.OnPlatter,
            pressedContainerColor = Palette.Platter,
            pressedContentColor = Palette.OnPlatter,
        ),
        // Keys rest at ×.92 (search.css:166-195); the wide keys' labels are body-sm in text-2.
        scale = androidx.tv.material3.ClickableSurfaceDefaults.scale(scale = if (label.length > 1) 0.96f else 0.92f, focusedScale = 1f),
    ) {
        Box(Modifier.fillMaxSize(), contentAlignment = Alignment.Center) {
            val wide = label.length > 1
            Text(
                label,
                style = if (wide) MaterialTheme.typography.bodyMedium.copy(fontSize = 10.sp) else MaterialTheme.typography.labelLarge.copy(fontSize = 12.sp),
                color = when { focused -> Palette.OnPlatter; wide -> Palette.Text2; else -> Palette.Text },
            )
        }
    }
}

@Composable
private fun MagnifierGlyph(color: androidx.compose.ui.graphics.Color) {
    androidx.compose.foundation.Canvas(Modifier.size(12.dp)) {
        val stroke = 1.4.dp.toPx()
        val r = size.minDimension * 0.36f
        drawCircle(color, r, center = androidx.compose.ui.geometry.Offset(r + stroke, r + stroke), style = androidx.compose.ui.graphics.drawscope.Stroke(stroke))
        drawLine(color, androidx.compose.ui.geometry.Offset(r * 1.75f + stroke, r * 1.75f + stroke), androidx.compose.ui.geometry.Offset(size.width, size.height), stroke)
    }
}

private val SEARCH_TOP = 8.dp
private val SEARCH_HEADING = 27.dp
private val SEARCH_GAP = 14.dp
/**
 * Where the room above the results draws section names, by section, in px from the grid's top. The section on top (that
 * of the last line or heading at the top of the room, [topPx], or above it) has its name there; the next section's
 * heading, once it has come up into the cleared room (above [roomPx]), has its name drawn where it is and pushes the
 * name above it up ([headingPx] tall) and out of the room; once that heading reaches the top of the room its section is
 * the one on top. A heading within 2 px of the top counts as there.
 */
internal fun dockedNames(info: androidx.compose.foundation.lazy.grid.LazyGridLayoutInfo, topPx: Float, headingPx: Float, roomPx: Float): Map<String, Float> {
    val visible = info.visibleItemsInfo
    if (visible.isEmpty()) return emptyMap()
    fun top(item: androidx.compose.foundation.lazy.grid.LazyGridItemInfo) = (item.offset.y - info.viewportStartOffset).toFloat()
    fun sectionOf(key: Any): String? = (key as? String)?.let { if (it.startsWith("head:")) it.substringAfter(':') else it.substringBefore(':') }
    val docked = topPx + 2f
    val current = sectionOf((visible.lastOrNull { top(it) <= docked } ?: visible.first()).key) ?: return emptyMap()
    val next = visible.firstOrNull { (it.key as? String)?.startsWith("head:") == true && top(it) > docked && sectionOf(it.key) != current }
    val nextTop = next?.let { top(it) }
    val names = HashMap<String, Float>(2)
    names[current] = if (nextTop != null) minOf(topPx, nextTop - headingPx) else topPx
    if (next != null && nextTop != null && nextTop < roomPx) sectionOf(next.key)?.let { names[it] = nextTop }
    return names
}

/** How far above the current line the cleared room ends (the list fades back in over the last 2 dp). */
private val SEARCH_CLEAR_INSET = 4.dp

/** The results grid: four columns 12 dp apart, a 48 dp margin at the right; a card fills its column. */
private const val SEARCH_COLUMNS = 4
private val SEARCH_COLUMN_GAP = 12.dp
private val SEARCH_END = 48.dp
private val SEARCH_CARD = 146.dp

/** A results section's heading, at a fixed height so the current line's place under it is known. */
@Composable
private fun SearchHeading(label: String, modifier: Modifier = Modifier) {
    Box(modifier.height(SEARCH_HEADING), contentAlignment = Alignment.BottomStart) {
        CutText(label, style = MaterialTheme.typography.titleMedium.copy(fontSize = 17.sp), color = Palette.Text, maxLines = 1)
    }
}
