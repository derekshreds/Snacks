package com.snacks.player.tv.ui.home

import com.snacks.player.tv.ui.CutText
import com.snacks.player.tv.ui.surfaceFocus
import com.snacks.player.tv.ui.pressGuard
import com.snacks.player.tv.ui.focusHandle
import com.snacks.player.tv.ui.gridCard
import com.snacks.player.tv.ui.requestFocusIfAttached
import com.snacks.player.tv.ui.keptFocus
import com.snacks.player.tv.ui.fadeEdges
import com.snacks.player.tv.ui.hangFrom
import com.snacks.player.tv.ui.menuPanel
import androidx.compose.animation.togetherWith
import androidx.compose.ui.graphics.nativeCanvas
import androidx.compose.ui.graphics.drawscope.clipRect
import androidx.compose.ui.input.key.key
import androidx.compose.ui.input.key.type
import androidx.compose.ui.input.key.onPreviewKeyEvent
import androidx.compose.ui.focus.focusRequester
import androidx.compose.ui.platform.testTag
import com.snacks.player.tv.ui.fadeTopEdge
import com.snacks.player.tv.ui.SecondSlotRow
import com.snacks.player.tv.ui.rowEntry
import com.snacks.player.tv.ui.rowCard
import androidx.compose.foundation.border
import com.snacks.player.tv.ui.TabPill
import androidx.compose.ui.draw.clip
import androidx.compose.foundation.layout.aspectRatio
import androidx.compose.foundation.verticalScroll
import androidx.compose.ui.draw.drawWithContent
import androidx.compose.ui.graphics.toArgb
import com.snacks.player.tv.ui.debugFocus
import androidx.activity.compose.BackHandler
import androidx.compose.foundation.Image
import androidx.compose.foundation.background
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.PaddingValues
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxHeight
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.layout.wrapContentSize
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.LazyRow
import androidx.compose.foundation.lazy.grid.GridCells
import androidx.compose.foundation.lazy.grid.LazyVerticalGrid
import androidx.compose.foundation.lazy.grid.itemsIndexed
import androidx.compose.foundation.lazy.grid.rememberLazyGridState
import androidx.compose.foundation.lazy.itemsIndexed
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.animation.core.animateFloat
import androidx.compose.runtime.Composable
import androidx.compose.runtime.DisposableEffect
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.collectAsState
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.CompositionLocalProvider
import androidx.compose.foundation.ExperimentalFoundationApi
import androidx.compose.foundation.gestures.BringIntoViewSpec
import androidx.compose.foundation.gestures.LocalBringIntoViewSpec
import androidx.compose.ui.platform.LocalDensity
import androidx.compose.runtime.setValue
import com.snacks.player.tv.ui.snapshotChanges
import androidx.compose.ui.layout.onSizeChanged
import androidx.compose.ui.layout.layout
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.focus.onFocusChanged
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.graphicsLayer
import androidx.compose.ui.layout.ContentScale
import androidx.compose.ui.res.painterResource
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import com.snacks.player.tv.ui.PlayGlyph
import androidx.compose.ui.layout.boundsInRoot
import androidx.compose.ui.layout.onGloballyPositioned
import androidx.compose.ui.layout.boundsInWindow
import androidx.compose.ui.layout.onPlaced
import androidx.compose.ui.layout.positionInRoot
import androidx.compose.foundation.layout.heightIn
import com.snacks.player.tv.ui.initialFocus
import com.snacks.player.tv.ui.LocalReduceMotion
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.unit.sp
import androidx.compose.ui.unit.em
import androidx.lifecycle.ViewModel
import androidx.lifecycle.viewModelScope
import androidx.lifecycle.viewmodel.compose.viewModel
import androidx.tv.material3.Border
import androidx.tv.material3.ClickableSurfaceDefaults
import androidx.tv.material3.MaterialTheme
import androidx.tv.material3.Surface
import androidx.tv.material3.Text
import coil.compose.AsyncImage
import com.snacks.player.tv.AppGraph
import com.snacks.player.tv.R
import com.snacks.player.tv.api.ApiException
import com.snacks.player.tv.api.HomePage
import com.snacks.player.tv.api.HomeRow
import com.snacks.player.tv.api.Item
import com.snacks.player.tv.data.Artwork
import com.snacks.player.tv.data.Catalog
import com.snacks.player.tv.ui.Ambient
import com.snacks.player.tv.ui.Avatar
import com.snacks.player.tv.ui.parseColor
import com.snacks.player.tv.ui.rememberPivotSpec
import androidx.compose.ui.draw.drawBehind
import androidx.compose.ui.geometry.Offset
import androidx.compose.ui.graphics.Brush
import com.snacks.player.tv.ui.ErrorText
import com.snacks.player.tv.ui.FocusMemory
import com.snacks.player.tv.ui.FocusSurface
import com.snacks.player.tv.ui.LandscapeCard
import com.snacks.player.tv.ui.Navigator
import com.snacks.player.tv.ui.Palette
import com.snacks.player.tv.ui.PillButton
import com.snacks.player.tv.ui.PlayRequest
import com.snacks.player.tv.ui.PosterCard
import com.snacks.player.tv.ui.Screen
import com.snacks.player.tv.ui.Spinner
import com.snacks.player.tv.ui.restoreFocus
import com.snacks.player.tv.ui.returnFocus
import kotlinx.coroutines.Job
import kotlinx.coroutines.async
import kotlinx.coroutines.awaitAll
import kotlinx.coroutines.delay
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.flow.distinctUntilChanged
import kotlinx.coroutines.flow.collectLatest
import kotlinx.coroutines.flow.first
import kotlinx.coroutines.flow.onEach
import kotlinx.coroutines.flow.distinctUntilChangedBy
import androidx.compose.ui.semantics.clearAndSetSemantics
import kotlinx.coroutines.flow.update
import kotlinx.coroutines.launch
import androidx.compose.runtime.rememberCoroutineScope
import androidx.compose.ui.focus.focusProperties
import androidx.compose.foundation.focusGroup
import androidx.compose.foundation.relocation.bringIntoViewRequester
import com.snacks.player.tv.ui.withText
import com.snacks.player.tv.ui.growsUpWithin
import com.snacks.player.tv.ui.footWithin

enum class Tab(val label: String, val type: String?) {
    Home("Home", null), Movies("Movies", "movie"), Shows("TV Shows", "show"), Music("Music", "album"),
    MyList("My List", com.snacks.player.tv.data.LibraryChips.MY_LIST_TYPE),
}

class HomeViewModel(private val graph: AppGraph) : ViewModel(), RailHost {

    data class State(
        val tab: Tab = Tab.Home,
        val loading: Boolean = true,
        val page: HomePage? = null,
        val rows: List<HomeRow> = emptyList(),
        val library: List<Item> = emptyList(),
        val libraryTotal: Int = 0,
        val libraryLoading: Boolean = false,
        val error: String? = null,
        /** The grid's filter chips and the choices the server counted for them. */
        val filters: com.snacks.player.tv.data.LibraryFilters = com.snacks.player.tv.data.LibraryFilters(),
        val facets: com.snacks.player.tv.api.Facets? = null,
        val libraries: List<com.snacks.player.tv.api.LibrarySummary> = emptyList(),
        /** Music: albums or artists (the desktop's Albums / Artists sections). */
        val musicType: String = "album",
        /** The grid's titles by first letter (a title-sorted Movies or TV Shows grid), for its A-Z jump. */
        val letters: List<com.snacks.player.tv.api.LetterEntry> = emptyList(),
        /** The grid ([gridIdentity]) whose letters [letters] are, once its index has answered (or failed: none). */
        val lettersOf: Any? = null,
        /** The letter a jump is filling the grid to now, if any (the chip's spinner). */
        val jumping: String? = null,
    )

    /** The item type the grid shows: Music's chosen section, else the tab's own. */
    private fun gridType(state: State): String? = if (state.tab == Tab.Music) state.musicType else state.tab.type

    /** Music → Albums or Artists. */
    fun selectMusic(type: String) {
        if (_state.value.musicType == type) return
        // (A section chosen: a card of the grid is followed no more.)
        followEnded()
        // (Timing builds, `tabahead`:) the section's page fetched ahead shows at once (its grid composed ahead too).
        val ahead = aheadPage(type)
        if (ahead != null) {
            beforeTabShows?.invoke(type)
            _state.update {
                it.copy(musicType = type, library = ahead.items, libraryTotal = ahead.total, libraryLoading = false, filters = com.snacks.player.tv.data.LibraryFilters(), facets = ahead.facets)
            }
            focus.key = null
            refreshLibrary(type)
            return
        }
        _state.update { it.copy(musicType = type, library = emptyList(), libraryTotal = 0, filters = com.snacks.player.tv.data.LibraryFilters()) }
        focus.key = null
        loadLibrary(reset = true)
        keysWaitForTheGrid()
    }

    private val _state = MutableStateFlow(State())
    val state: StateFlow<State> = _state.asStateFlow()

    /**
     * The title the stage describes, with everything it shows worked out off the main thread ([HeroModel]). Its own flow,
     * so a new title recomposes the stage's text and picture only, never the page around them.
     */
    private val _hero = MutableStateFlow<HeroModel?>(null)
    internal val hero: StateFlow<HeroModel?> = _hero.asStateFlow()

    /**
     * The shows of the episodes the stage has shown, and whether each is on My List (an episode's own row data does not
     * say: its show is asked for once, when the stage first shows one of its episodes).
     */
    private val _showLists = MutableStateFlow<Map<Int, Boolean>>(emptyMap())
    internal val showLists: StateFlow<Map<Int, Boolean>> = _showLists.asStateFlow()
    private val showsAsked = HashSet<Int>()
    override val focus = FocusMemory()

    /** Whether Home has shown before (this showing is a return), and the key count as it came back then (else null). */
    var shownBefore = false
    var returnKeys: Int? = null

    /** Each row's last current card (as the rail's row entry keeps it), for the titles a vertical move lands on. */
    private val lastIndex = HashMap<String, Int>()
    private val _ahead = MutableStateFlow<List<Item>>(emptyList())

    /**
     * The titles whose hero art is kept ready, most wanted first: the ones a move brings next (the cards beside the current
     * one, the cards a move up or down lands on), then the cards of the rows on screen.
     */
    val ahead: StateFlow<List<Item>> = _ahead.asStateFlow()

    private fun publishAhead(rows: List<HomeRow>, at: Int, index: Int) {
        val row = rows.getOrNull(at) ?: return
        fun entryOf(other: HomeRow?): List<Item> = other?.let { r -> (lastIndex[r.id] ?: 0).let { i -> listOfNotNull(r.items.getOrNull(i), r.items.getOrNull(i + 1)) } }.orEmpty()
        val sides = listOfNotNull(row.items.getOrNull(index + 1), row.items.getOrNull(index - 1)) +
            entryOf(rows.getOrNull(at + 1)) + entryOf(rows.getOrNull(at - 1)) +
            listOfNotNull(row.items.getOrNull(index + 2), row.items.getOrNull(index - 2), row.items.getOrNull(index + 3), row.items.getOrNull(index - 3))
        // (Timing builds, `aheadvert`:) first the cards a Down and an Up land on, then Right and Left, then the rest.
        val near = if (!com.snacks.player.tv.PerfSwitches.aheadVert) sides else listOfNotNull(
            entryOf(rows.getOrNull(at + 1)).firstOrNull(), entryOf(rows.getOrNull(at - 1)).firstOrNull(),
            row.items.getOrNull(index + 1), row.items.getOrNull(index - 1),
        ) + sides
        // The rows on screen (this one, the one above, the two below) as far as a screen shows of them.
        val onScreen = listOf(at, at + 1, at - 1, at + 2).mapNotNull { rows.getOrNull(it) }.flatMap { r ->
            val first = ((if (r === row) index else lastIndex[r.id] ?: 0) - 1).coerceAtLeast(0)
            r.items.drop(first).take(7)
        }
        _ahead.value = (listOfNotNull(row.items.getOrNull(index)) + near + onScreen).distinctBy { it.id }
    }
    private var heroJob: Job? = null
    private var libraryJob: Job? = null
    private var loadedAt = 0L

    /** Home's place as it was when its profile was left (the picker's Cancel or Back brought it back), until its grid is scrolled there. */
    var placeBack: com.snacks.player.tv.ui.HomePlace? = graph.leftScreens.homeBack()
        private set

    init {
        load()
        placeBack?.let(::comeBackTo)
        // Whatever changed the cards (a tab's page, a filter, a grid asked again): the stage follows its title's card. (The
        // changes that come with a reload or a page above are followed where they are made, in the same frame.) And Home's
        // place is noted for the picker to come back to (its tab, Music's section, the filters; the scroll: LibraryGrid).
        viewModelScope.launch(com.snacks.player.tv.LaunchFailures.handler) {
            _state.collect { now ->
                followStage()
                val noted = graph.leftScreens.homeNow
                val same = noted != null && noted.tab == now.tab.name && noted.musicType == now.musicType && noted.filters == now.filters
                if (!same) graph.leftScreens.homeNow = com.snacks.player.tv.ui.HomePlace(now.tab.name, now.musicType, now.filters)
            }
        }
        // The stage on an episode: its show's My List, asked for once.
        viewModelScope.launch(com.snacks.player.tv.LaunchFailures.handler) {
            _hero.collect { shown -> shown?.item?.let(::knowShowOf) }
        }
        // A page above changed a title (My List, watched, a playback): this screen follows at once, then reloads.
        viewModelScope.launch(com.snacks.player.tv.LaunchFailures.handler) {
            var seen = graph.stateChanges.version.value
            graph.stateChanges.version.collect { version ->
                if (version != seen) {
                    seen = version
                    followChanges()
                }
            }
        }
    }

    /** Applies the changed titles to the rows, the grid and the stage at once (My List drops a title taken off it), then asks again. */
    private fun followChanges() {
        val changes = graph.stateChanges
        fun fix(item: Item) = changes.stateOf(item.id)?.let { item.copy(userState = it) } ?: item
        val was = focus.key
        val before = _state.value.library
        _state.update { current ->
            val library = current.library.map(::fix).filter { current.tab != Tab.MyList || it.userState.inMyList }
            focus.key = keptInGrid(focus.key, current.library, library)
            current.copy(
                rows = current.rows.map { row -> row.copy(items = row.items.map(::fix)) },
                library = library,
                libraryTotal = (current.libraryTotal - (current.library.size - library.size)).coerceAtLeast(library.size),
            )
        }
        followInGrid(was, before)
        // The shows of the stage's episodes (a show's page put one on or off My List).
        _showLists.update { known -> known.mapValues { (show, listed) -> changes.stateOf(show)?.inMyList ?: listed } }
        // The stage with the cards, in the same frame (a title only the stage shows: as noted).
        followStage(_hero.value?.let { changes.stateOf(it.item.id) })
        if (_state.value.page != null) load()
        if (_state.value.tab != Tab.Home) refreshShownLibrary()
    }

    /** The grid on screen asked again with its own filters (as far as it has been loaded); focus stays where it is. */
    private fun refreshShownLibrary() {
        val type = gridType(_state.value) ?: return
        // (A page on its way is given up with its job: this answer ends the loading, so a next page can be asked for again.
        // Left "loading", the grid never asked for more.)
        libraryJob?.cancel()
        libraryJob = viewModelScope.launch(com.snacks.player.tv.LaunchFailures.handler) {
            val noted = graph.stateChanges.version.value
            try {
                val asked = _state.value
                val take = asked.library.size.coerceAtLeast(PAGE)
                val page = if (asked.tab == Tab.MyList) {
                    graph.media.items(type, com.snacks.player.tv.data.LibraryChips.MY_LIST_SORT, 0, take, com.snacks.player.tv.data.LibraryChips.MY_LIST_FILTERS)
                } else {
                    graph.media.items(type, asked.filters.sort, 0, take, asked.filters.query())
                }
                val was = focus.key
                val before = _state.value.library
                _state.update { current ->
                    if (current.tab != asked.tab || current.filters != asked.filters || gridType(current) != type) current
                    else {
                        focus.key = keptInGrid(focus.key, current.library, page.items)
                        current.copy(library = page.items, libraryTotal = page.total, facets = page.facets ?: current.facets, libraryLoading = false)
                    }
                }
                followInGrid(was, before)
                // A grid's title on the stage, as the grid now has it (its progress, its watched state), in the same frame.
                followStage()
                graph.stateChanges.settled(noted)
            } catch (error: ApiException) {
                // The grid as it is stays (nothing loading for it now).
                if (_state.value.libraryLoading) _state.update { it.copy(libraryLoading = false) }
            }
        }
    }

    private suspend fun heroFor(item: Item): HeroModel =
        kotlinx.coroutines.withContext(kotlinx.coroutines.Dispatchers.Default) { HeroModel.of(item, HeroClock.now()) }

    /**
     * The entry the stage's title [id] has on screen now, as its card shows it: the card focus is on (or comes back to)
     * when it is that title, else the first card of it in the tab shown (Home's rows, or the grid), else in the other.
     */
    private fun liveEntry(id: Int): Item? {
        val now = _state.value
        val key = focus.key
        val focused = if (key?.startsWith("grid:") == true) now.library.firstOrNull { gridKey(it) == key } else cardOf(key, now.rows)
        if (focused?.id == id) return focused
        val inRows = now.rows.firstNotNullOfOrNull { row -> row.items.firstOrNull { it.id == id } }
        val inGrid = now.library.firstOrNull { it.id == id }
        return if (now.tab == Tab.Home) inRows ?: inGrid else inGrid ?: inRows
    }

    /**
     * The stage reads the same entry as the card: its title's progress, watched state and My List as the card has them
     * now ([noted]: a title no card shows, as a page above changed it). Done where the cards change, in the same frame, so
     * the stage never shows a title otherwise than its card does (nor keeps an older state after a reload).
     */
    private fun followStage(noted: com.snacks.player.tv.api.UserState? = null) {
        val shown = _hero.value ?: return
        val state = liveEntry(shown.item.id)?.userState ?: noted ?: return
        if (state != shown.item.userState) _hero.value = shown.withState(state, HeroClock.now())
    }

    /** The Home answer being asked for: a newer ask replaces it (an older answer arriving last put an old row back). */
    private var loadJob: Job? = null

    fun load() {
        loadJob?.cancel()
        loadJob = viewModelScope.launch(com.snacks.player.tv.LaunchFailures.handler) {
            val asked = graph.stateChanges.version.value
            _state.update { it.copy(loading = it.page == null, error = null) }
            try {
                val page = graph.media.home()
                val rows = Catalog.videoRows(page)
                loadedAt = System.currentTimeMillis()
                // The first title is ready before the rows show, so the stage never appears without it.
                if (_hero.value == null) rows.firstOrNull()?.items?.firstOrNull()?.let { _hero.value = heroFor(Catalog.withEvidence(it, page)) }
                val before = _state.value.rows
                val was = focus.key
                // The card focus comes back to, where the reload moved it (Continue watching after a playback: the title
                // played comes first; its title gone, the card that took its place).
                val next = if (was == null) rows.firstOrNull()?.let { row -> row.items.firstOrNull()?.let { cardKey(row.id, 0, it) } } else moved(was, before, rows)
                // The stage's title as the page now has it (its progress after a playback, its My List). A title the page no
                // longer has (it left Continue watching, or its show moved on to another episode) never stays on the stage:
                // the stage takes the card focus comes back to, with the rows, in the same frame.
                // (Only a title Home listed: a grid's title on the stage stays.)
                _hero.value?.item?.let { shown ->
                    // As the rows have it first (the card below the stage: its progress after a playback), then the featured
                    // titles: the stage and the rows read the same title.
                    val fresh = (rows.flatMap { it.items } + page.featured).firstOrNull { it.id == shown.id }?.let { Catalog.withEvidence(it, page) }
                    val listed = (_state.value.page?.featured.orEmpty() + before.flatMap { it.items }).any { it.id == shown.id }
                    // Focus in the rows, or coming back to them: the stage takes the card focus lands on, never the one it leaves.
                    val landing = cardOf(next, rows)?.takeIf { (railHasFocus || focus.pending) && it.id != shown.id && listed }
                    val card = landing ?: fresh ?: (if (listed) cardOf(next, rows) ?: rows.firstOrNull()?.items?.firstOrNull() else null)
                    if (card != null && card != shown) _hero.value = heroFor(if (card === fresh) card else Catalog.withEvidence(card, page))
                }
                _state.update { current -> current.copy(loading = false, page = page, rows = rows) }
                // The page answers every change noted before it was asked for: those are the server's to tell from now on.
                graph.stateChanges.settled(asked)
                // A move made while the stage was made ready (a key as Home came back) wins: its card, where the reload put it.
                val now = focus.key
                val landing = if (now == was) next else if (now == null) next else moved(now, before, rows)
                focus.key = landing
                // The card with focus lost its title (an episode ended: its show's next episode took a card of its own), or its
                // title moved along the row (perhaps off screen, where the row lets its card go and focus with it): focus goes
                // to that card, brought fully on, as on a Back.
                if (now != null && railHasFocus && (titleLeft(now, rows) || landing != now)) focus.arm()
                // The stage as the card focus is on (or comes back to) has its title, in the frame the rows change in.
                followStage()
                // The logos of the rows on screen are made ready as soon as Home is still.
                if (_ahead.value.isEmpty()) publishAhead(rows, anchorRow(rows.map { it.id }, focus.key), 0)
            } catch (error: ApiException) {
                _state.update { it.copy(loading = false, error = error.message) }
            }
        }
    }

    /** Back on Home after a title: Continue watching may have moved. */
    fun refreshIfStale() {
        if (_state.value.page != null && System.currentTimeMillis() - loadedAt > 15_000) load()
    }

    fun select(tab: Tab) {
        if (tab == _state.value.tab) return
        // (Another tab: a card of this grid is followed no more.)
        followEnded()
        val type = if (tab == Tab.Music) _state.value.musicType else tab.type
        // (Timing builds, `tabahead`:) a tab whose first page was fetched while Home was still opens with it at once, on its
        // grid composed ahead (then refreshes quietly). Otherwise the tab opens as before and asks for its page; the posters
        // made ready while Home was still are in the image cache by the time the page comes.
        val ahead = type?.let { t -> aheadPage(t)?.takeIf { tab != Tab.MyList } }
        if (type != null && tab != Tab.MyList) beforeTabShows?.invoke(type)
        if (type != null && ahead != null) {
            _state.update {
                it.copy(
                    tab = tab, library = ahead.items, libraryTotal = ahead.total, libraryLoading = false,
                    filters = com.snacks.player.tv.data.LibraryFilters(), facets = ahead.facets,
                )
            }
            focus.key = ahead.items.firstOrNull()?.let { gridKey(it) }
            if (tab == Tab.Movies || tab == Tab.Shows) loadLibraries()
            refreshLibrary(type)
            return
        }
        _state.update { it.copy(tab = tab, library = emptyList(), libraryTotal = 0, filters = com.snacks.player.tv.data.LibraryFilters(), facets = null) }
        focus.key = null
        if (tab.type != null) {
            loadLibrary(reset = true)
            keysWaitForTheGrid()
        }
        if (tab == Tab.Movies || tab == Tab.Shows) loadLibraries()
    }

    /**
     * Back to Home as it was when its profile was left ([placeBack]): the tab, Music's section and the filters, the grid
     * asked for again (its scroll: LibraryGrid, once its cards are in). Focus goes where the picker's Cancel says (the
     * avatar its account menu hangs from).
     */
    private fun comeBackTo(place: com.snacks.player.tv.ui.HomePlace) {
        val tab = Tab.entries.firstOrNull { it.name == place.tab }
        if (tab == null || tab == Tab.Home) {
            placeBack = null
            return
        }
        _state.update { it.copy(tab = tab, musicType = place.musicType, filters = place.filters, library = emptyList(), libraryTotal = 0, libraryLoading = true, facets = null) }
        focus.key = null
        loadLibrary(reset = true)
        if (tab == Tab.Movies || tab == Tab.Shows) loadLibraries()
        // The grid's titles down to the line it was scrolled to, in one go (fillTo), once its first page is in.
        viewModelScope.launch(com.snacks.player.tv.LaunchFailures.handler) {
            libraryJob?.join()
            val now = _state.value
            // (Not once a tab, section, filter or sort was chosen meanwhile: the grid is another's then.)
            if (placeBack !== place || now.error != null || now.filters != place.filters || now.tab != tab || now.musicType != place.musicType || now.library.size > place.firstIndex || now.library.size >= now.libraryTotal) return@launch
            fillTo(place.firstIndex)
        }
    }

    /** The grid is scrolled back to where it was ([placeBack]): nothing more to come back to. */
    fun placeReached() {
        placeBack = null
    }

    /** A grid's first page as fetched ahead (Movies, TV Shows, Music's albums), and when. */
    private class TabPage(val items: List<Item>, val total: Int, val facets: com.snacks.player.tv.api.Facets?, val at: Long)

    private val tabPages = HashMap<String, TabPage>()

    /** (Timing builds, `tabahead`:) the page of [type] fetched ahead that a tab may open on (under 10 min old). */
    private fun aheadPage(type: String): TabPage? = tabPages[type]?.takeIf {
        com.snacks.player.tv.PerfSwitches.tabAhead && !com.snacks.player.tv.PerfSwitches.noPrefetch &&
            System.currentTimeMillis() - it.at <= TAB_PAGE_KEEP_MS
    }

    /** Called with a grid's type as its tab opens (the screen puts the posters made ready for it in the image cache). */
    var beforeTabShows: ((String) -> Unit)? = null

    /**
     * The Movies, TV Shows and Music grids' first pages (default sort, no filter) and the library list for their filter
     * bars, fetched while Home is still: the grids' first posters are made ready from them (and, `tabahead`, a tab opens on
     * its grid at once). Returns the types fetched now.
     */
    suspend fun fetchTabsAhead(): List<String> {
        val fetched = ArrayList<String>()
        // (Timing builds, `tabahead`: Music's artists too, for its section switch.)
        for (type in TAB_AHEAD_TYPES + (if (com.snacks.player.tv.PerfSwitches.tabAhead) listOf("artist") else emptyList())) {
            val kept = tabPages[type]
            if (kept != null && System.currentTimeMillis() - kept.at <= TAB_PAGE_REFRESH_MS) continue
            val filters = com.snacks.player.tv.data.LibraryFilters()
            val page = try { graph.media.items(type, filters.sort, 0, PAGE, filters.query()) } catch (error: ApiException) { continue }
            tabPages[type] = TabPage(page.items, page.total, page.facets, System.currentTimeMillis())
            fetched += type
        }
        if (_state.value.libraries.isEmpty()) {
            runCatching { graph.media.libraries().items }.getOrNull()?.let { list -> _state.update { it.copy(libraries = list) } }
        }
        return fetched
    }

    /** The first items of a grid fetched ahead (for its posters). */
    fun tabAheadItems(type: String): List<Item> = tabPages[type]?.items.orEmpty()

    /** The grid opened on its page fetched ahead: the same page asked again; it replaces the shown one only if it changed. */
    private fun refreshLibrary(type: String) {
        libraryJob?.cancel()
        libraryJob = viewModelScope.launch(com.snacks.player.tv.LaunchFailures.handler) {
            try {
                val filters = com.snacks.player.tv.data.LibraryFilters()
                val page = graph.media.items(type, filters.sort, 0, PAGE, filters.query())
                tabPages[type] = TabPage(page.items, page.total, page.facets, System.currentTimeMillis())
                _state.update { current ->
                    if (gridType(current) != type || current.filters != filters || current.library.size > PAGE) current
                    else if (current.library == page.items && current.libraryTotal == page.total) current
                    else current.copy(library = page.items, libraryTotal = page.total, facets = page.facets ?: current.facets)
                }
            } catch (error: ApiException) {
                // The page fetched ahead stays.
            }
        }
    }

    /**
     * The grid's titles from those loaded down to [index] at least, in one go: pages of [FILL_PAGE], [FILL_AT_ONCE] asked at
     * a time, put in the grid in one change once all are in (never a hundred appends, each laid out again). A newer fill
     * and any load of the grid (a tab, a section, a filter or sort chosen: libraryJob) cancel it; the grid then has what it
     * had. A page that fails ends it as a page's failure does (the grid's error).
     */
    private fun fillTo(index: Int, jumping: String? = null, then: () -> Unit = {}) {
        val type = gridType(_state.value) ?: return
        val from = _state.value
        if (index < from.library.size || from.library.size >= from.libraryTotal) {
            then()
            return
        }
        libraryJob?.cancel()
        libraryJob = viewModelScope.launch(com.snacks.player.tv.LaunchFailures.handler) {
            _state.update { it.copy(libraryLoading = true, error = null, jumping = jumping) }
            try {
                val start = from.library.size
                val end = minOf(from.libraryTotal, index + 1)
                val filters = from.filters
                val myList = from.tab == Tab.MyList
                val gate = kotlinx.coroutines.sync.Semaphore(FILL_AT_ONCE)
                val pages = kotlinx.coroutines.coroutineScope {
                    (start until end step FILL_PAGE).map { skip ->
                        async {
                            gate.acquire()
                            try {
                                if (myList) {
                                    graph.media.items(type, com.snacks.player.tv.data.LibraryChips.MY_LIST_SORT, skip, FILL_PAGE, com.snacks.player.tv.data.LibraryChips.MY_LIST_FILTERS)
                                } else {
                                    graph.media.items(type, filters.sort, skip, FILL_PAGE, filters.query())
                                }
                            } finally {
                                gate.release()
                            }
                        }
                    }.awaitAll()
                }
                val items = pages.flatMap { it.items }
                var committed = false
                _state.update { current ->
                    // (The grid as the fill began, else it is the grid's own now.)
                    committed = current.library.size == start && current.filters == filters && gridType(current) == type
                    if (!committed) current.copy(libraryLoading = false, jumping = null)
                    else current.copy(library = current.library + items, libraryTotal = pages.last().total, libraryLoading = false)
                }
                followStage()
                if (committed) then()
            } catch (error: ApiException) {
                // (A jump under way ends with it: its spinner goes at once.)
                jumpTimer?.cancel()
                _state.update { it.copy(libraryLoading = false, error = error.message, jumping = null) }
            }
        }
    }

    /**
     * The grid's letters, asked once its first page is in: a title-sorted Movies or TV Shows grid of [JUMP_MIN_TOTAL] or
     * more. Until the index answers, the letters the grid had stay (the chip keeps its place, as the desktop's rail).
     */
    private fun loadLetters() {
        val now = _state.value
        val type = gridType(now)
        val grid = gridIdentity(now)
        if ((now.tab != Tab.Movies && now.tab != Tab.Shows) || type == null || now.filters.sort != "title" || now.libraryTotal < JUMP_MIN_TOTAL) {
            _state.update { it.copy(letters = emptyList(), lettersOf = grid) }
            return
        }
        val filters = now.filters
        viewModelScope.launch(com.snacks.player.tv.LaunchFailures.handler) {
            val index = try { graph.media.itemsIndex(type, filters.query()) } catch (error: ApiException) { null }
            _state.update { if (gridIdentity(it) == grid) it.copy(letters = index?.letters.orEmpty(), lettersOf = grid) else it }
        }
    }

    /** The last card that had focus in the grid: the grid it was in ([gridIdentity]) and its place. */
    private var gridFocus: Pair<Any, Int>? = null

    /** A card of the grid has focus (LibraryGrid): its place, for the A-Z jump's letter. */
    fun gridFocused(index: Int) {
        gridFocus = gridIdentity(_state.value) to index
    }

    /** The place of the last card that had focus in this grid (the same tab, section and filters), if any. */
    fun lastGridFocus(): Int? = gridFocus?.takeIf { it.first == gridIdentity(_state.value) }?.second

    private var jumpTimer: Job? = null

    /**
     * A count of the jumps landed: the grid brings the card on and the cards look again whether focus is theirs (a jump's
     * card already loaded, or already on the screen, is not built again, so nothing else would ask).
     */
    val jumps = androidx.compose.runtime.mutableIntStateOf(0)

    /**
     * The A-Z jump: the grid filled down to [letter]'s first title (fillTo), then focus on that card, as focus follows a
     * card a reload moved. A far letter's titles take a moment (the chip's spinner, [State.jumping], at most
     * [JUMP_MOST_MS]); a key pressed meanwhile keeps focus where the viewer put it, and the titles still come.
     */
    fun jumpTo(letter: String) {
        val now = _state.value
        if (now.lettersOf != gridIdentity(now)) return
        val entry = now.letters.firstOrNull { it.letter == letter && it.count > 0 } ?: return
        followEnded()
        val land = {
            _state.value.library.getOrNull(entry.offset)?.let { card ->
                focus.key = gridKey(card)
                focus.arm()
                gridFollowing = true
                followKeys = com.snacks.player.tv.ui.KeyActivity.count
                jumps.intValue++
            }
        }
        if (entry.offset < now.library.size) {
            land()
            return
        }
        val keys = com.snacks.player.tv.ui.KeyActivity.count
        jumpTimer?.cancel()
        jumpTimer = viewModelScope.launch(com.snacks.player.tv.LaunchFailures.handler) {
            delay(JUMP_MOST_MS)
            if (_state.value.jumping == letter) {
                libraryJob?.cancel()
                _state.update { it.copy(jumping = null, libraryLoading = false) }
            }
        }
        fillTo(entry.offset, jumping = letter) {
            jumpTimer?.cancel()
            _state.update { it.copy(jumping = null) }
            // (A key pressed while the titles came: the viewer has gone on.)
            if (com.snacks.player.tv.ui.KeyActivity.count == keys) land()
        }
    }

    fun loadMore() {
        val current = _state.value
        if (current.tab.type == null || current.libraryLoading || current.library.size >= current.libraryTotal) return
        loadLibrary(reset = false)
    }

    private fun loadLibrary(reset: Boolean) {
        val type = gridType(_state.value) ?: return
        libraryJob?.cancel()
        libraryJob = viewModelScope.launch(com.snacks.player.tv.LaunchFailures.handler) {
            _state.update { it.copy(libraryLoading = true, error = null, jumping = null) }
            try {
                val skip = if (reset) 0 else _state.value.library.size
                val filters = _state.value.filters
                val myList = _state.value.tab == Tab.MyList
                val page = if (myList) {
                    graph.media.items(type, com.snacks.player.tv.data.LibraryChips.MY_LIST_SORT, skip, PAGE, com.snacks.player.tv.data.LibraryChips.MY_LIST_FILTERS)
                } else {
                    graph.media.items(type, filters.sort, skip, PAGE, filters.query())
                }
                _state.update { current ->
                    val items = if (reset) page.items else current.library + page.items
                    current.copy(library = items, libraryTotal = page.total, libraryLoading = false, facets = page.facets ?: current.facets)
                }
                if (reset) _state.value.library.firstOrNull()?.let { focus.key = gridKey(it) }
                if (reset) loadLetters()
                followStage()
            } catch (error: ApiException) {
                _state.update { it.copy(libraryLoading = false, error = error.message) }
            }
        }
    }

    /** A filter menu's choice (or Clear): the grid again from the top. */
    fun applyFilters(filters: com.snacks.player.tv.data.LibraryFilters) {
        if (filters == _state.value.filters) return
        // (A filter or sort chosen: a card of the grid is followed no more.)
        followEnded()
        _state.update { it.copy(filters = filters, library = emptyList(), libraryTotal = 0) }
        loadLibrary(reset = true)
        keysWaitForTheGrid()
    }

    /**
     * The grid asked for again from its start (a tab, a section, a filter or sort chosen): until its first page is in (or
     * has failed) there is no card under the chips, and a Down went nowhere. Keys pressed meanwhile wait for it, then act
     * as slow presses would (Transits; at most [GRID_KEYS_MOST_MS]).
     */
    private fun keysWaitForTheGrid() {
        if (_state.value.library.isNotEmpty() || libraryJob?.isActive != true) return
        val job = libraryJob
        com.snacks.player.tv.ui.Transits.begin(GRID_KEYS_MOST_MS) { job?.isActive != true || _state.value.library.isNotEmpty() }
    }

    private fun loadLibraries() {
        if (_state.value.libraries.isNotEmpty()) return
        viewModelScope.launch(com.snacks.player.tv.LaunchFailures.handler) {
            runCatching { graph.media.libraries().items }.getOrNull()?.let { list -> _state.update { it.copy(libraries = list) } }
        }
    }

    override fun focused(item: Item, key: String) {
        // (A card taking focus while a reload's move is followed: the follow goes on, to this card if it moved too.)
        if (gridFollowing) followKeys = com.snacks.player.tv.ui.KeyActivity.count
        focus.key = key
        val rows = _state.value.rows
        val row = rows.firstOrNull { key.startsWith("row:${it.id}:") }
        wanted = row?.let { Wanted(it.id, item.id, showOf(item)) }
        row?.let { lastTitle[it.id] = item.id }
        val index = row?.let { key.removePrefix("row:${it.id}:").substringBefore(':').toIntOrNull() }
        if (row != null && index != null) {
            lastIndex[row.id] = index
            // What a move can bring next (made ready only while Home is still, never during a move).
            publishAhead(rows, rows.indexOf(row), index)
        }
        // Home's stage shows Home's titles only: a card of a tab's grid leaves it as Home showed it (no stage shows over a
        // grid; back on Home, the stage has the title it had before the tab).
        if (!key.startsWith("row:")) return
        heroJob?.cancel()
        heroJob = viewModelScope.launch(com.snacks.player.tv.LaunchFailures.handler) {
            // A short settle: a quick run of keys changes the stage once, at its end (a held key repeats faster).
            delay(if (com.snacks.player.tv.PerfSwitches.settle140) 140L else HERO_SETTLE_MS)
            // The card's entry as it is now, not as it was when focus came: the rows may have been asked again meanwhile
            // (Back on Home after a playback: focus comes back to the card, then its row comes back with the new progress).
            val page = _state.value.page
            val entry = liveEntry(item.id) ?: item
            val made = heroFor(if (page != null) Catalog.withEvidence(entry, page) else entry)
            // (And as it is once the stage's title is made ready: a reload that came meanwhile.)
            val state = liveEntry(item.id)?.userState ?: made.item.userState
            _hero.value = if (state == made.item.userState) made else made.withState(state, HeroClock.now())
        }
    }

    /**
     * The stage's Play or Details opened a page or a player: Back comes to a card (the one with the stage's title, else
     * the first), not to nothing. After a tab, the memory held no card (focus stays on the tab then), and focus fell to the
     * top bar.
     */
    fun stageOpened(item: Item) {
        val rows = _state.value.rows
        val key = focus.key
        if (key != null && rows.any { row -> key.startsWith("row:${row.id}:") }) return
        val row = rows.firstOrNull { r -> r.items.any { it.id == item.id } } ?: rows.firstOrNull() ?: return
        val index = row.items.indexOfFirst { it.id == item.id }.coerceAtLeast(0)
        row.items.getOrNull(index)?.let { focus.key = cardKey(row.id, index, it) }
    }

    fun switchProfile() = graph.auth.leaveProfile()

    /** Long-press on a Continue card: hidden until played again (`DELETE /me/continue/{id}`), as on the desktop. */
    /** The stage shows [item]: an episode's show's My List is asked for, once per show. */
    private fun knowShowOf(item: Item) {
        val show = showOf(item) ?: return
        if (!showsAsked.add(show)) return
        viewModelScope.launch(com.snacks.player.tv.LaunchFailures.handler) {
            try {
                val listed = graph.media.item(show).userState.inMyList
                _showLists.update { it + (show to listed) }
            } catch (error: ApiException) {
                showsAsked.remove(show)
            }
        }
    }

    /** The show of [item] (an episode) and whether it is on My List, once known. */
    internal fun showListed(item: Item, lists: Map<Int, Boolean>): Pair<Int, Boolean>? {
        val show = showOf(item) ?: return null
        return lists[show]?.let { show to it }
    }

    /**
     * The stage's My List on an episode: its show goes on or off My List (the same queue as a show's own My List, so
     * fast presses end as their count says). The server's answer updates the stage and every card of that show.
     */
    fun toggleShowMyList(show: Int) {
        val listed = _showLists.value[show] ?: return
        graph.stateWrites.toggle("mylist:$show", listed, { wanted ->
            val change = graph.media.setInMyList(show, wanted)
            val stored = change.changed.firstOrNull { it.id == show }?.userState?.inMyList ?: wanted
            _showLists.update { it + (show to stored) }
            fun fix(it: Item) = if (it.id == show) it.copy(userState = it.userState.copy(inMyList = stored)) else it
            _state.update { current -> current.copy(rows = current.rows.map { row -> row.copy(items = row.items.map(::fix)) }) }
        }) { error ->
            _state.update { it.copy(error = error.message) }
            load()
        }
    }

    /**
     * The stage's My List button: the server's answer updates the stage and every card of that title (a show's: its
     * episodes' stage too).
     */
    fun toggleMyList(item: Item) {
        // In turn with the other presses (StateWrites): fast presses end as their count says. A failed one: Home asks again.
        graph.stateWrites.toggle("mylist:${item.id}", item.userState.inMyList, { wanted ->
            val change = graph.media.setInMyList(item.id, wanted)
            val state = change.changed.firstOrNull { it.id == item.id }?.userState ?: item.userState.copy(inMyList = wanted)
            fun fix(it: Item) = if (it.id == item.id) it.copy(userState = state) else it
            _state.update { current -> current.copy(rows = current.rows.map { row -> row.copy(items = row.items.map(::fix)) }) }
            // A show's: its episodes' stage reads it (their My List is the show's).
            if (item.type == "show") _showLists.update { it + (item.id to state.inMyList) }
            followStage(state.takeIf { _hero.value?.item?.id == item.id })
        }) { error ->
            _state.update { it.copy(error = error.message) }
            load()
        }
    }

    /**
     * A Continue watching card's Mark as watched or unwatched (`POST|DELETE /items/{id}/watched`), in turn with the other
     * presses of its title's ✓ (StateWrites, as a title page's Watched). The answer goes to every screen as a page's does:
     * Home follows it and asks again (a card marked watched leaves Continue watching as the server says).
     */
    override val markWatched: ((Item) -> Unit) = { item ->
        graph.stateWrites.toggle("watched:${item.id}", item.userState.completed, { wanted ->
            graph.stateChanges.note(graph.media.setWatched(item.id, wanted).changed)
        }) { error ->
            _state.update { it.copy(error = error.message) }
            load()
        }
    }

    override fun hideFromContinue(item: Item) {
        viewModelScope.launch(com.snacks.player.tv.LaunchFailures.handler) {
            try {
                graph.media.hideFromContinue(item.id)
                val before = _state.value.rows
                _state.update { current -> current.copy(rows = current.rows.map { row -> if (row.kind == "continue") row.copy(items = row.items.filter { it.id != item.id }) else row }.filter { it.items.isNotEmpty() }) }
                // The cards after it moved up a place: the focus memory follows its card.
                focus.key = moved(focus.key, before, _state.value.rows)
            } catch (error: ApiException) {
                _state.update { it.copy(error = error.message) }
            }
        }
    }

    /**
     * [key] (a grid card's) for the grid as it is now ([after]; [before] as it was): the same title where it still is,
     * else the card now in its place, else (it was last) the one before it; null when the grid is empty.
     */
    private fun keptInGrid(key: String?, before: List<Item>, after: List<Item>): String? {
        if (key == null || !key.startsWith("grid:")) return key
        val id = key.removePrefix("grid:").toIntOrNull() ?: return key
        if (after.any { it.id == id }) return key
        val was = before.indexOfFirst { it.id == id }
        if (was < 0) return key
        return after.getOrNull(minOf(was, after.lastIndex))?.let { gridKey(it) }
    }

    /**
     * [key] (a row card's) for [rows] as reloaded ([before]: as they were): the same title in the same row, at its new
     * place. A title that left the row: its show's card there (an episode ended and the show's next one took a card of
     * its own), else the card now in its place, else (it was last) the one before it. Its row gone: the first card.
     */
    /** The title focus was last on in a row (its show, for an episode): followed through reloads while away, so a title that
     * leaves the row for a moment (between the episodes of an autoplay chain) is found again when it is back. */
    private data class Wanted(val rowId: String, val id: Int, val show: Int?)
    private var wanted: Wanted? = null

    /** Each row's title last current (Up or Down into the row comes back to it, also once Home is built again). */
    private val lastTitle = HashMap<String, Int>()
    override fun lastTitleIn(rowId: String): Int? = lastTitle[rowId]
    override val shownRows = HashSet<String>()
    override val railViewport = IntArray(1)
    override val quickMenuOpen = mutableStateOf(false)

    private fun moved(key: String?, before: List<HomeRow>, rows: List<HomeRow>): String? {
        if (key == null || !key.startsWith("row:")) return key
        // The title focus was last on, wherever it now is in its row (its show's card for an episode).
        val title = wanted?.takeIf { key.startsWith("row:${it.rowId}:") }
        val wantedRow = title?.let { t -> rows.firstOrNull { it.id == t.rowId } }
        if (title != null && wantedRow != null) {
            val at = wantedRow.items.indexOfFirst { it.id == title.id }.takeIf { it >= 0 }
                ?: title.show?.let { show -> wantedRow.items.indexOfFirst { showOf(it) == show } }?.takeIf { it >= 0 }
            if (at != null) {
                wanted = title.copy(id = wantedRow.items[at].id)
                return cardKey(wantedRow.id, at, wantedRow.items[at])
            }
        }
        val gone = before.firstOrNull { key.startsWith("row:${it.id}:") }
        val row = rows.firstOrNull { key.startsWith("row:${it.id}:") }
            ?: return if (gone != null) rows.firstOrNull()?.let { first -> first.items.firstOrNull()?.let { cardKey(first.id, 0, it) } } ?: key else key
        val parts = key.removePrefix("row:${row.id}:").split(':')
        val index = parts.getOrNull(0)?.toIntOrNull() ?: return key
        val id = parts.getOrNull(1)?.toIntOrNull() ?: return key
        if (row.items.getOrNull(index)?.id == id) return key
        val now = row.items.indexOfFirst { it.id == id }
        if (now >= 0) return cardKey(row.id, now, row.items[now])
        if (row.items.isEmpty()) return key
        val show = before.firstOrNull { it.id == row.id }?.items?.firstOrNull { it.id == id }?.let(::showOf)
        val same = show?.let { wanted -> row.items.indexOfFirst { showOf(it) == wanted } }?.takeIf { it >= 0 }
        val at = same ?: minOf(index, row.items.lastIndex)
        return cardKey(row.id, at, row.items[at])
    }

    /** The title of the card [key] names (a row card's), in [rows]. */
    private fun cardOf(key: String?, rows: List<HomeRow>): Item? {
        if (key == null || !key.startsWith("row:")) return null
        val row = rows.firstOrNull { key.startsWith("row:${it.id}:") } ?: return null
        val index = key.removePrefix("row:${row.id}:").substringBefore(':').toIntOrNull() ?: return null
        return row.items.getOrNull(index)
    }

    /** Whether [key]'s title (a row card's) is no longer in its row in [rows]. */
    private fun titleLeft(key: String?, rows: List<HomeRow>): Boolean {
        if (key == null || !key.startsWith("row:")) return false
        val row = rows.firstOrNull { key.startsWith("row:${it.id}:") } ?: return true
        val id = key.removePrefix("row:${row.id}:").substringAfter(':').toIntOrNull() ?: return false
        return row.items.none { it.id == id }
    }

    /** The show an episode belongs to (null for anything else). */
    private fun showOf(item: Item): Int? = if (item.type == "episode") item.show?.id ?: item.grandparent?.id else null

    /** Whether focus is in Home's rows right now (a card of a row has it). */
    @Volatile
    var railHasFocus = false

    /** Whether focus is in a tab's grid right now (a card of it has it). */
    var gridHasFocus = false

    /** Focus on its way to a grid card a reload moved ([followInGrid]), for a moment ([followEnded]; or until Home leaves). */
    var gridFollowing = false

    /**
     * The moment for focus to follow a card a reload moved is over: a follow a key cut short (focus went elsewhere first)
     * is asked for no more, so nothing pulls focus into a grid later (a tab chosen in the bar keeps focus on its tab).
     */
    fun followEnded() {
        if (!gridFollowing) return
        gridFollowing = false
        if (focus.pending && focus.key?.startsWith("grid:") == true) focus.used()
    }

    /**
     * Keys held while focus follows a card a reload moved (HeldKeys): from the moment the follow is armed (a key that
     * comes before the grid is drawn again is held too), let through once focus is on the card and the grid is at rest
     * ([releaseKeys], LibraryGrid), never later than a moment after the follow's own.
     */
    internal var keysHeld = false
        private set
    private var keysTimer: Job? = null

    private fun holdKeys() {
        if (!keysHeld) {
            keysHeld = true
            com.snacks.player.tv.ui.HeldKeys.hold()
        }
        keysTimer?.cancel()
        keysTimer = viewModelScope.launch(com.snacks.player.tv.LaunchFailures.handler) {
            delay(GRID_FOLLOW_MS + KEYS_HELD_AFTER_MS)
            releaseKeys()
        }
    }

    fun releaseKeys() {
        keysTimer?.cancel()
        keysTimer = null
        if (!keysHeld) return
        keysHeld = false
        com.snacks.player.tv.ui.HeldKeys.release()
    }

    override fun onCleared() {
        releaseKeys()
        super.onCleared()
    }

    /**
     * The grid as reloaded ([before]: as it was, [was]: the memory then) with focus in it: the card with focus moved (titles
     * came or went ahead of it, and the grid builds its card again) or lost its title. Focus goes to the card the memory
     * names now, brought fully on, as in the rows.
     */
    private fun followInGrid(was: String?, before: List<Item>) {
        val now = focus.key ?: return
        if (!gridHasFocus || !now.startsWith("grid:")) return
        if (now != was || before.indexOfFirst { gridKey(it) == was } != _state.value.library.indexOfFirst { gridKey(it) == now }) {
            focus.arm()
            gridFollowing = true
            followKeys = com.snacks.player.tv.ui.KeyActivity.count
            holdKeys()
        }
    }

    /** The keys pressed (KeyActivity) when the follow began, or when a key took focus to another card of the grid since. */
    private var followKeys = 0

    /**
     * Focus left the grid (LibraryGrid). Taken out of it by a key (to the chips, the bar, a menu) it ends the follow, as a
     * choice of the viewer's; its card built again in its new place (no key) does not.
     */
    fun gridLeft() {
        if (gridFollowing && com.snacks.player.tv.ui.KeyActivity.count != followKeys) followEnded()
    }

    companion object {
        const val PAGE = 120

        /** A fill's pages ([fillTo]): the most the server gives in one answer. */
        const val FILL_PAGE = 200

        /** A fill's pages asked at a time. */
        const val FILL_AT_ONCE = 4

        /** The A-Z jump only on a grid of this many titles or more (the desktop's RAIL_MIN_TOTAL). */
        const val JUMP_MIN_TOTAL = 40

        /** At most how long a jump waits for its titles. */
        const val JUMP_MOST_MS = 15_000L

        /** Which grid [state] shows (its tab, section and filters): letters and a focused card's place are this grid's. */
        fun gridIdentity(state: State): Any = listOf(state.tab, state.musicType, state.filters)

        /** At most how long keys wait for focus to come back to a card its quick menu closed over (returnToCard: 12 x 40 ms). */
        const val CARD_RETURN_MOST_MS = 600L

        /** At most how long keys wait for a grid asked again from its start (as Down at the end waits for a page). */
        const val GRID_KEYS_MOST_MS = 2_500L
        /** The grids whose first page (and first screenful of posters) is made ready while Home is still. */
        val TAB_AHEAD_TYPES = listOf("movie", "show", "album")
        /** A page fetched ahead opens its tab for this long; older, the tab loads as before. */
        const val TAB_PAGE_KEEP_MS = 10 * 60_000L
        /** Fetched ahead again (when Home is still) once older than this, so a tab always opens on a page under 10 min old. */
        const val TAB_PAGE_REFRESH_MS = 8 * 60_000L
        fun cardKey(rowId: String, index: Int, item: Item) = "row:$rowId:$index:${item.id}"
        fun gridKey(item: Item) = "grid:${item.id}"
    }
}

@Composable
fun HomeScreen(graph: AppGraph, navigator: Navigator) {
    val vm = viewModel { HomeViewModel(graph) }
    val state by vm.state.collectAsState()
    // The stage's title: read by the hero, the picture and the buttons only (never here), so a new title does not
    // recompose the page.
    val hero = vm.hero.collectAsState()
    val auth by graph.auth.state.collectAsState()
    val music by graph.music.state.collectAsState()
    val base = auth.serverUrl
    // The hero's art (logos, stage pictures), kept ready ahead of focus while Home is still, and the title the stage shows:
    // it changes only once that title's art is ready, and the picture behind cross-fades as its text does.
    val artContext = androidx.compose.ui.platform.LocalContext.current
    val artDensity = LocalDensity.current
    val artFonts = androidx.compose.ui.platform.LocalFontFamilyResolver.current
    val artTitle = MaterialTheme.typography.displaySmall
    val art = remember { CoilHeroArt(artContext, artDensity, artFonts, artTitle) }
    val heroWork = remember { HeroWork() }
    val stageTitle = remember { mutableStateOf<HeroModel?>(null) }
    val stageModel = remember { androidx.compose.runtime.derivedStateOf { stageTitle.value ?: hero.value } }
    val artSize = rememberStageArtSize()
    // The tabs' grids made ready while Home is still: their first page, then the first screenful of posters at the grid's
    // own sizes (kept, one screenful per tab), put in the image cache as the tab opens: it draws its posters at once.
    val screenWidth = remember { androidx.compose.runtime.mutableIntStateOf(0) }
    val homeOnTop: () -> Boolean = { navigator.top.screen == Screen.Home }
    LaunchedEffect(vm, base) {
        // (Timing builds, `noprefetch`: nothing made ready; every tab opens the slow way, its spinner included.)
        if (base == null || com.snacks.player.tv.PerfSwitches.noPrefetch) return@LaunchedEffect
        vm.beforeTabShows = { type -> TabPosters.show(artContext, type) }
        snapshotChanges { state.rows.isNotEmpty() && screenWidth.intValue > 0 }.first { it }
        while (true) {
            awaitHomeStill(vm, heroWork, TAB_AHEAD_STILL_MS, homeOnTop)
            for (type in vm.fetchTabsAhead()) {
                TabPosters.prepare(artContext, base, type, vm.tabAheadItems(type), screenWidth.intValue, artDensity) {
                    awaitHomeStill(vm, heroWork, TAB_POSTER_STILL_MS, homeOnTop)
                }
            }
            kotlinx.coroutines.delay(HomeViewModel.TAB_PAGE_REFRESH_MS)
        }
    }
    LaunchedEffect(vm, base, artSize) {
        if (com.snacks.player.tv.PerfSwitches.noAhead) return@LaunchedEffect
        vm.ahead.collectLatest { items ->
            val pictures = !com.snacks.player.tv.PerfSwitches.art5 && !com.snacks.player.tv.PerfSwitches.diagPicStatic
            keepHeroArtAhead(
                art, base, items, heroWork::busy,
                picture = { model -> if (pictures) stagePictureRequest(artContext, base, model, artSize) else null },
                pictures = when {
                    com.snacks.player.tv.PerfSwitches.aheadOne -> 1
                    com.snacks.player.tv.PerfSwitches.aheadVert -> StagePictures.COUNT
                    else -> Int.MAX_VALUE
                },
                // (Timing builds, `aheadvert`:) the title on screen (first) takes no picture: its picture is shown. The four
                // pictures go to the nearest titles that have one: Down, Up, Right, Left, then the next card each way.
                nearest = if (com.snacks.player.tv.PerfSwitches.aheadVert) AHEAD_VERT_NEAREST else 4,
                pictureFrom = if (com.snacks.player.tv.PerfSwitches.aheadVert) 1 else 0,
                disk = if (pictures) 4 else 0,
            )
            // (Timing builds, `perflog`:) the process's memory once a round of work ahead is done.
            com.snacks.player.tv.HeroLog.memory(artContext, "after-ahead")
        }
    }

    // Back from a page the stage's Play or Details opened: focus goes back to that button (returnFocus), the stage's
    // buttons shown for it; when the stage is gone (no title), to the card with its title (stageOpened), as for a card.
    val openerHere = com.snacks.player.tv.ui.LocalOpener.current
    val toStage = remember { openerHere?.returning == true && (openerHere.key == STAGE_PLAY || openerHere.key == STAGE_DETAILS) && vm.hero.value != null }
    // Back to a control of the bar that opened what was above (the "Now playing" pill; the avatar, for Cancel on the
    // profile picker its menu opened): focus goes back to it (returnFocus), not to a card.
    val toBar = remember { com.snacks.player.tv.ui.returningToBar(openerHere, graph) }
    DisposableEffect(Unit) {
        // Home shown again (a page above it closed; not its first showing): until a key is pressed, a grid may bring the
        // card focus comes back to on (LibraryGrid).
        vm.returnKeys = if (vm.shownBefore) com.snacks.player.tv.ui.KeyActivity.count else null
        vm.shownBefore = true
        if (toBar) {
            vm.focus.used()
        } else if (!toStage) {
            vm.focus.arm()
            openerHere?.let { if (it.key == STAGE_PLAY || it.key == STAGE_DETAILS) it.done() }
        }
        vm.refreshIfStale()
        onDispose {
            vm.railHasFocus = false
            vm.gridHasFocus = false
            vm.gridFollowing = false
            vm.releaseKeys()
        }
    }
    // (Timing builds, `keepback`:) Home kept composed under a page: each time it shows again, Continue watching may
    // have moved (its focus comes back by itself).
    val shows = com.snacks.player.tv.ui.LocalShowCount.current.value
    LaunchedEffect(shows) { if (shows > 0) vm.refreshIfStale() }
    // (Timing builds' `keyprof`: Home is up, for the trace that starts on its first D-pad key.)
    if (com.snacks.player.tv.PerfSwitches.keyProf) DisposableEffect(Unit) {
        com.snacks.player.tv.KeyProf.onHome = true
        onDispose { com.snacks.player.tv.KeyProf.onHome = false }
    }


    // A card opening a page or player: Back returns to the card, not to a stage button that opened an earlier page.
    val forgetStage = { openerHere?.let { if (it.key == STAGE_PLAY || it.key == STAGE_DETAILS) it.done() } }
    val open: (Item) -> Unit = { item ->
        forgetStage()
        when (item.type) {
            // (An episode: its show's page, landed on it.)
            "movie", "show", "episode", "season", "album", "artist" -> navigator.push(com.snacks.player.tv.ui.detailsOf(item))
        }
    }
    val play: (Item) -> Unit = { item ->
        forgetStage()
        navigator.push(Screen.Player(PlayRequest(item.id, Catalog.cardTitle(item), Catalog.cardSubtitle(item), startSeconds = null)))
    }

    // A tab chosen in the top bar of a page above Home. From a page's last Back (Settings, Search), Home shows its top:
    // focus goes to the Home tab with the rail at its start, never back to the card that was current before. The rail is
    // built from its first row then (the focus memory points there before the rail reads it), with the first row current.
    if (com.snacks.player.tv.ui.TabRequests.atTop) {
        vm.state.value.rows.firstOrNull()?.let { row -> row.items.firstOrNull()?.let { vm.focus.key = HomeViewModel.cardKey(row.id, 0, it) } }
    }
    var landAtTop by remember { mutableStateOf(false) }
    LaunchedEffect(Unit) {
        com.snacks.player.tv.ui.TabRequests.pending.collect { chosen ->
            if (chosen != null) {
                com.snacks.player.tv.ui.TabRequests.pending.value = null
                if (com.snacks.player.tv.ui.TabRequests.atTop) {
                    com.snacks.player.tv.ui.TabRequests.atTop = false
                    vm.focus.used()
                    landAtTop = true
                }
                vm.select(chosen)
            }
        }
    }
    var railFocused by remember { mutableStateOf(false) }
    var accountMenu by remember { mutableStateOf(false) }
    // While the account menu is open, a tab page's chips under it fade out, so none shows cut off at its edge (the stage's
    // words under the quick menu fade the same), and fade back as it closes. Read in the chips' layers only.
    val underAccount = remember { androidx.compose.animation.core.Animatable(1f) }
    LaunchedEffect(underAccount) {
        snapshotChanges { accountMenu }.collectLatest { open ->
            underAccount.animateTo(if (open) 0f else 1f, androidx.compose.animation.core.tween(STAGE_WORDS_FADE_MS, easing = com.snacks.player.tv.ui.Settle))
        }
    }
    val avatarFocus = remember { androidx.compose.ui.focus.FocusRequester() }
    // The filter bar's menus, and the chip each one gives focus back to as it closes.
    val filterMenus = remember { FilterMenus() }
    val filterMenu = filterMenus.open
    // A menu opened (a filter's, the account menu, a card's quick menu): a card a grid's reload moved is followed no more.
    LaunchedEffect(filterMenus) {
        snapshotChanges { filterMenus.open != null || accountMenu || vm.quickMenuOpen.value }.collect { open -> if (open) vm.followEnded() }
    }
    var stageFocused by remember { mutableStateOf(false) }
    // Up from the first row asks for the stage's buttons: they open, then take focus.
    var stageAsked by remember { mutableStateOf(false) }
    var stageBack by remember { mutableStateOf(toStage) }
    val stagePlay = remember { androidx.compose.ui.focus.FocusRequester() }
    var barFocused by remember { mutableStateOf(false) }
    // "Exit Snacks?" asked by a Back at once while focus was still on its way to Home's top (the Home tab): the stage under
    // it shows as it does with focus there (its buttons out), however fast the Backs came.
    var exitFromTop by remember { mutableStateOf(false) }
    // The Home footlight (home.css:652-689): a pool of the lit tile's colour rising from it into the stage, drawn in a
    // layer behind the rail (the lazy rows clip their own content). The lit tile reports where it is; only the light
    // itself reads it, so a moving row never recomposes the page.
    val spot = remember { Spot() }
    // Back on Home's pages (BackLadder): up to the top first (the page back at its start, focus on its tab in the bar),
    // then from another tab's top to Home, then from Home's top "Exit Snacks?".
    val tabFocus = remember { androidx.compose.ui.focus.FocusRequester() }
    // Back to a grid with no card left to come back to (My List emptied on a title page): focus to the grid's tab.
    LaunchedEffect(Unit) {
        val shown = vm.state.value
        if (shown.tab == Tab.Home || !vm.focus.pending || shown.library.isNotEmpty() || shown.libraryLoading) return@LaunchedEffect
        androidx.compose.runtime.withFrameNanos { }
        tabFocus.requestFocusIfAttached()
        vm.focus.used()
    }
    val railState = androidx.compose.foundation.rememberScrollState()
    val gridState = com.snacks.player.tv.ui.rememberNearGridState()
    // Home's place for the picker's Cancel (or Back) to come back to: how far a tab's grid is scrolled, noted as it moves.
    // And, come back to, the grid is scrolled there again once its cards down to that line are in (HomeViewModel.comeBackTo).
    LaunchedEffect(gridState) {
        snapshotChanges { gridState.firstVisibleItemIndex to gridState.firstVisibleItemScrollOffset }.collect { (index, offset) ->
            val noted = graph.leftScreens.homeNow
            if (noted != null && vm.placeBack == null && vm.state.value.tab != Tab.Home && vm.state.value.library.isNotEmpty()) {
                graph.leftScreens.homeNow = noted.copy(firstIndex = index, firstOffset = offset)
            }
        }
    }
    LaunchedEffect(gridState) {
        val place = vm.placeBack ?: return@LaunchedEffect
        val now = vm.state.first { !it.libraryLoading && (it.library.size > place.firstIndex || it.library.size >= it.libraryTotal || it.error != null) }
        if (vm.placeBack === place && now.library.isNotEmpty()) gridState.requestScrollToItem(place.firstIndex.coerceAtMost(now.library.size - 1), place.firstOffset)
        vm.placeReached()
    }
    // (Timing builds, `tabahead`:) the tabs' grids composed ahead, one movable composition per grid type, one grid per
    // still moment once its page and its first posters are ready (the posters go into the image cache as it is built).
    val aheadGrids = remember {
        AheadGrids { _, grid ->
            androidx.compose.runtime.movableContentOf { items: List<Item>, visible: Boolean ->
                val current by vm.state.collectAsState()
                LibraryGrid(base, current, vm, open, grid, items, visible)
            }
        }
    }
    LaunchedEffect(aheadGrids) {
        if (!com.snacks.player.tv.PerfSwitches.tabAhead) return@LaunchedEffect
        while (true) {
            val next = aheadGrids.types().firstOrNull { it !in aheadGrids.allowed && vm.tabAheadItems(it).isNotEmpty() && TabPosters.has(it) }
            if (next == null) {
                kotlinx.coroutines.delay(TAB_AHEAD_STILL_MS)
                continue
            }
            awaitHomeStill(vm, heroWork, TAB_AHEAD_STILL_MS, homeOnTop)
            TabPosters.show(artContext, next)
            aheadGrids.allowed += next
        }
    }
    var exitAsked by remember { mutableStateOf(false) }
    LaunchedEffect(landAtTop) {
        if (!landAtTop) return@LaunchedEffect
        railState.scrollTo(0)
        androidx.compose.runtime.withFrameNanos { }
        // (Not over "Exit Snacks?": a Back at once as Home came asked it, and its Cancel has focus.)
        if (!exitAsked) tabFocus.requestFocusIfAttached()
        landAtTop = false
    }
    // From another tab's top to Home (Back): focus on its way to the Home tab until the frame after.
    val goingHome = remember { booleanArrayOf(false) }
    val backScope = rememberCoroutineScope()
    val activity = androidx.compose.ui.platform.LocalContext.current as? android.app.Activity
    com.snacks.player.tv.ui.PageBack(
        enabled = navigator.top.screen == Screen.Home && !exitAsked && !accountMenu && filterMenu == null,
        onHome = state.tab == Tab.Home,
        // At the top too while focus is on its way there (Home shown at its top from a page's last Back, or from another
        // tab's top): a Back at once then is the top's Back, as it is once focus is there.
        atTop = { barFocused || landAtTop || com.snacks.player.tv.ui.TabRequests.atTop || goingHome[0] },
        toTop = {
            // Back to the top wins over focus still coming back to a card (Back again at once after Back from its page; the
            // screen's other asks end in PageBack): that card is asked for no more (the page scrolls away from it).
            vm.focus.used()
            tabFocus.requestFocusIfAttached()
            backScope.launch { if (state.tab == Tab.Home) railState.animateScrollTo(0) else (shownGridType(state)?.let { aheadGrids.ready(it)?.let { _ -> aheadGrids.stateOf(it) } } ?: gridState).animateScrollToItem(0) }
        },
        home = {
            // (Home's tab chosen already, by a Back a moment ago that the page has not shown yet: this Back is Home's own.)
            if (vm.state.value.tab == Tab.Home) {
                exitFromTop = true
                exitAsked = true
            } else {
                vm.select(Tab.Home)
                goingHome[0] = true
                backScope.launch {
                    try {
                        androidx.compose.runtime.withFrameNanos { }
                        if (!exitAsked) tabFocus.requestFocusIfAttached()
                    } finally {
                        goingHome[0] = false
                    }
                }
            }
        },
        askExit = {
            exitFromTop = landAtTop || com.snacks.player.tv.ui.TabRequests.atTop || goingHome[0]
            exitAsked = true
        },
    )
    // Previews on Home (opt-in): a new visit may play every title again; any key on Home stops a clip.
    androidx.compose.runtime.DisposableEffect(Unit) {
        StagePreviews.newVisit()
        onDispose { }
    }
    Box(
        Modifier.fillMaxSize().onSizeChanged { screenWidth.intValue = it.width }
            .onPreviewKeyEvent { event -> if (event.type == androidx.compose.ui.input.key.KeyEventType.KeyDown) StagePreviews.keys.tryEmit(Unit); false },
    ) {
        // (Timing builds, `keephome`:) the stage's picture and footlight stay composed (not placed) while a tab shows.
        val homeShown = state.tab == Tab.Home
        val keepBehind = com.snacks.player.tv.PerfSwitches.keepHome
        // (Timing builds, `diag-nostage`, measurement only: no stage backdrop at all.)
        val stageDrawn = !com.snacks.player.tv.PerfSwitches.diagNoStage
        if (keepBehind) {
            if (stageDrawn) Box(Modifier.placedOnlyIf(homeShown)) { Backdrop(base, if (com.snacks.player.tv.PerfSwitches.art5) hero else stageModel) }
            if (homeShown && stageDrawn) StagePreview(graph, stageModel)
            if (!com.snacks.player.tv.PerfSwitches.noFoot && !com.snacks.player.tv.PerfSwitches.diagNoSpot) {
                Box(Modifier.placedOnlyIf(homeShown)) { Footlight(spot, shown = railFocused && homeShown) }
            }
        } else {
            if (homeShown && stageDrawn) Backdrop(base, if (com.snacks.player.tv.PerfSwitches.art5) hero else stageModel)
            if (homeShown && stageDrawn) StagePreview(graph, stageModel)
            if (homeShown && !com.snacks.player.tv.PerfSwitches.noFoot && !com.snacks.player.tv.PerfSwitches.diagNoSpot) Footlight(spot, shown = railFocused)
        }
        // (Timing builds, `nounderlay`:) the stage covers the screen while Home's own tab shows and no screen fade runs.
        if (com.snacks.player.tv.PerfSwitches.noUnderlay) StageCoverMark(home = state.tab == Tab.Home)
        // The top bar (Home: it slides up out of view while focus is in the rail; it keeps its place and its focus, so Up
        // from the stage still reaches it).
        val bar: @Composable () -> Unit = {
            val barShift by androidx.compose.animation.core.animateFloatAsState(
                if (state.tab == Tab.Home && railFocused && !LocalReduceMotion.current) 1f else 0f,
                androidx.compose.animation.core.tween(240, easing = com.snacks.player.tv.ui.EaseOut), label = "bar",
            )
            Box(Modifier.graphicsLayer { alpha = 1f - barShift; translationY = -size.height * barShift }) {
                Box(Modifier.onFocusChanged { barFocused = it.hasFocus }) {
                    com.snacks.player.tv.ui.TopBar(state.tab, vm::select, auth.active, { accountMenu = true }, music.active, { vm.followEnded(); navigator.push(Screen.Search) }, { vm.followEnded(); navigator.push(Screen.Settings) }, { vm.followEnded(); navigator.push(Screen.NowPlaying) }, solid = state.tab != Tab.Home, down = if (state.tab == Tab.Home) stagePlay else null, topFocus = tabFocus, profileFocus = avatarFocus)
                }
            }
        }
        // The bar is composed first and in one place whatever the page below (HomeLayout): a tab chosen in it keeps focus
        // while the page changes.
        val stageShown = state.tab == Tab.Home && !state.loading && state.rows.isNotEmpty()
        // Home leaving (a quick menu's Play or Go to details): its stage's words come back with it.
        androidx.compose.runtime.DisposableEffect(vm) { onDispose { vm.quickMenuOpen.value = false } }
        val stageContent: @Composable androidx.compose.foundation.layout.ColumnScope.() -> Unit = {
                    // The stage from the top down: the hero in its fixed box under the bar's place (it never shrinks or
                    // moves; a new title cross-fades in), then the rail of rows from the hero's foot. The stage's buttons
                    // open under the hero only while they show: they fade in and the rail glides down to make room (a
                    // layer offset, no relayout), and back.
                    val hasHero by remember { androidx.compose.runtime.derivedStateOf { hero.value != null } }
                    val liveActions = hasHero && (stageFocused || barFocused || stageAsked || stageBack)
                    // Behind the account menu or "Exit Snacks?" the stage holds still: its buttons stay as they were when the
                    // overlay opened (focus going into the overlay hid them, and the rows rose under it).
                    val overlay = accountMenu || exitAsked
                    val beforeOverlay = remember { booleanArrayOf(false) }
                    androidx.compose.runtime.SideEffect { if (!overlay) beforeOverlay[0] = liveActions }
                    val actionsShown = if (overlay) beforeOverlay[0] || (exitFromTop && hasHero) else liveActions
                    // While a Continue card's quick menu is open the stage's words (the title, its facts, progress and
                    // overview, its buttons) fade out, so none shows cut off behind the menu (its label names the title),
                    // and fade back with the card focus returns to; the picture, the rows and the menu stay as they are.
                    // Followed and read in the layers only: opening or closing the menu recomposes nothing here.
                    val words = remember { androidx.compose.animation.core.Animatable(1f) }
                    LaunchedEffect(words) {
                        snapshotChanges { vm.quickMenuOpen.value }.collectLatest { open ->
                            words.animateTo(if (open) 0f else 1f, androidx.compose.animation.core.tween(STAGE_WORDS_FADE_MS, easing = com.snacks.player.tv.ui.Settle))
                        }
                    }
                    Box(Modifier.testTag("home-hero").graphicsLayer { alpha = words.value }) { HeroStack(base, hero, stageTitle, art, heroWork) }
                    Box(Modifier.fillMaxWidth().weight(1f)) {
                        val drop by androidx.compose.animation.core.animateFloatAsState(
                            if (actionsShown) 1f else 0f, androidx.compose.animation.core.tween(240, easing = com.snacks.player.tv.ui.EaseOut), label = "drop",
                        )
                        // (The buttons grow with the text size: their room with them.)
                        val room = with(LocalDensity.current) { (HomeFit.ACTIONS_GAP + HomeFit.ACTIONS_BUTTONS.withText()).toPx() }
                        Box(Modifier.fillMaxSize().graphicsLayer { translationY = room * drop }.testTag("home-rows").onFocusChanged {
                            railFocused = it.hasFocus
                            vm.railHasFocus = it.hasFocus
                            if (it.hasFocus) stageAsked = false
                        }) {
                            Rows(
                                base, state.rows, vm, open, play,
                                onUpFromFirst = { stageAsked = true },
                                onLit = { lit, item -> spot.light(lit, item) },
                                rowsState = railState,
                            )
                        }
                        androidx.compose.animation.AnimatedVisibility(
                            visible = actionsShown,
                            enter = androidx.compose.animation.fadeIn(androidx.compose.animation.core.tween(220, easing = com.snacks.player.tv.ui.EaseOut)),
                            exit = androidx.compose.animation.fadeOut(androidx.compose.animation.core.tween(160, easing = com.snacks.player.tv.ui.EaseOut)),
                        ) {
                            val shown = stageModel.value?.item ?: return@AnimatedVisibility
                            // (An episode: its show's My List, once the show's is known.)
                            val showLists by vm.showLists.collectAsState()
                            val showListed = vm.showListed(shown, showLists)
                            Box(Modifier.testTag("home-actions").graphicsLayer { alpha = words.value }.padding(top = HomeFit.ACTIONS_GAP)) {
                                StageActions(
                                    shown,
                                    shown = true,
                                    onPlay = { vm.stageOpened(shown); if (shown.type == "movie" || shown.type == "episode") play(shown) else open(shown); openerHere?.opening(STAGE_PLAY) },
                                    onDetails = { vm.stageOpened(shown); open(shown); openerHere?.opening(STAGE_DETAILS) },
                                    onMyList = { if (showListed != null) vm.toggleShowMyList(showListed.first) else vm.toggleMyList(shown) },
                                    showListed = showListed?.second,
                                    playRequester = stagePlay,
                                    modifier = Modifier.onFocusChanged {
                                        stageFocused = it.hasFocus
                                        if (it.hasFocus) stageAsked = false
                                        if (it.hasFocus) stageBack = false
                                    },
                                )
                                LaunchedEffect(stageAsked) { if (stageAsked) { androidx.compose.runtime.withFrameNanos { }; stagePlay.requestFocusIfAttached() } }
                            }
                        }
                    }
        }
        // (Timing builds, `keephome`:) the stage is one movable composition: while a tab shows it stays composed (measured,
        // never placed), and Back to Home moves it into place instead of building it again.
        val keepHome = com.snacks.player.tv.PerfSwitches.keepHome
        val stageKept = remember { androidx.compose.runtime.movableContentWithReceiverOf<androidx.compose.foundation.layout.ColumnScope> { stageContent() } }
        val stageKeptAway = keepHome && state.tab != Tab.Home && !state.loading && state.rows.isNotEmpty()
        HomeLayout(
            bar = bar,
            stage = if (!stageShown) null else if (keepHome) { { stageKept() } } else stageContent,
            page = {
                    if (state.tab != Tab.Home) {
                        // A grid page's header (browse.css): the page title (title-lg, bold) and its count in text-2.
                        // The page header and filter bar sit on the canvas with a hairline under them (browse.css:9-18).
                        Row(
                            Modifier.fillMaxWidth()
                                .drawBehind { drawRect(Palette.Hairline, topLeft = Offset(0f, size.height - 1f), size = androidx.compose.ui.geometry.Size(size.width, 1f)) }
                                .padding(start = 48.dp, top = 14.dp, bottom = 10.dp),
                            verticalAlignment = Alignment.Bottom,
                        ) {
                            Text(state.tab.label, style = MaterialTheme.typography.displaySmall, color = Palette.Text)
                            if (state.tab == Tab.Music) {
                                // Music's sections beside its title (music.css:275-296): a segmented control.
                                Spacer(Modifier.width(16.dp))
                                val track = RoundedCornerShape(50)
                                Row(
                                    Modifier.padding(bottom = 2.dp).background(Color(0x0BFFFFFF), track).border(0.5.dp, Palette.Hairline, track).padding(2.dp),
                                    horizontalArrangement = Arrangement.spacedBy(2.dp),
                                ) {
                                    listOf("album" to "Albums", "artist" to "Artists").forEach { (type, label) ->
                                        TabPill(label, selected = state.musicType == type, onClick = { vm.selectMusic(type) })
                                    }
                                }
                            }
                            if (state.libraryTotal > 0) {
                                Spacer(Modifier.width(10.dp))
                                val noun = when (state.tab) { Tab.Movies -> "movie"; Tab.Shows -> "show"; Tab.Music -> state.musicType; else -> "title" }
                                Text("${state.libraryTotal} $noun${if (state.libraryTotal == 1) "" else "s"}", modifier = Modifier.padding(bottom = 3.dp), style = MaterialTheme.typography.bodyMedium.copy(fontSize = 9.35.sp, fontWeight = FontWeight.Medium), color = Palette.Text3)
                            }
                            if (state.tab == Tab.Music) {
                                // The sort control at the right (music.css:270-297), in the chips' own region (below).
                                Spacer(Modifier.width(CHIPS_GAP))
                                Box(Modifier.weight(1f), contentAlignment = Alignment.BottomEnd) {
                                    Box(Modifier.testTag("page-chips").graphicsLayer { alpha = underAccount.value }.padding(end = 48.dp)) {
                                        FilterChip(com.snacks.player.tv.data.LibraryChips.label(com.snacks.player.tv.data.FilterKind.Sort, state.filters, state.libraries), true, false, filterMenus.chip(com.snacks.player.tv.data.FilterKind.Sort), filterMenus.place(com.snacks.player.tv.data.FilterKind.Sort)) { filterMenus.show(com.snacks.player.tv.data.FilterKind.Sort) }
                                    }
                                }
                            }
                            if (state.tab == Tab.Movies || state.tab == Tab.Shows) {
                                // The desktop's filter bar (components/filter-bar.js): each control opens its menu; Clear when active.
                                // The chips have a region of their own, from a gap after the count to the page's right padding, and
                                // never draw under the title or the count; a row that fits rests at its right as before. One too
                                // wide for it (a long genre chosen, at a larger text size) slides within it, the chip with focus
                                // always whole, its cut edges feathered into the canvas as Search's recent searches are
                                // (SlidingRow).
                                Spacer(Modifier.width(CHIPS_GAP))
                                val chips = com.snacks.player.tv.data.LibraryChips
                                androidx.compose.foundation.layout.BoxWithConstraints(Modifier.weight(1f), contentAlignment = Alignment.BottomEnd) {
                                // (The A-Z chip only where the bar has room for it: the bar never slides for it.)
                                val jumpFits = jumpChipFits(state, maxWidth - 48.dp)
                                com.snacks.player.tv.ui.SlidingRow(
                                    Modifier.testTag("page-chips").graphicsLayer { alpha = underAccount.value }.padding(end = 48.dp),
                                    horizontalArrangement = Arrangement.spacedBy(6.dp),
                                    feather = Palette.Canvas,
                                ) {
                                    val kinds = chips.kinds(state.tab.type, state.libraries)
                                    kinds.forEach { kind ->
                                        val label = chips.label(kind, state.filters, state.libraries)
                                        FilterChip(label, kind == com.snacks.player.tv.data.FilterKind.Sort, chips.isActive(kind, state.filters), filterMenus.chip(kind), filterMenus.place(kind)) { filterMenus.show(kind) }
                                        if (kind == com.snacks.player.tv.data.FilterKind.Sort) {
                                            JumpChip(state, vm, shownGridType(state)?.let { aheadGrids.ready(it)?.let { _ -> aheadGrids.stateOf(it) } } ?: gridState, jumpFits)
                                            // The divider after the sort control (filter-bar.js:91-110).
                                            Box(Modifier.align(Alignment.CenterVertically).width(0.5.dp).height(14.dp).background(Palette.Hairline))
                                        }
                                    }
                                    if (state.filters.active) {
                                        // Clear is one of the chips: their height, text and line (it stood taller and lower as a button).
                                        val clearFocus = remember { androidx.compose.ui.focus.FocusRequester() }
                                        FilterChip("Clear", sort = false, active = false, focus = clearFocus, chevron = false, leading = "close") {
                                            // Clear goes with the filters it clears: focus first to the chip beside it.
                                            kinds.lastOrNull()?.let { filterMenus.focusChip(it) }
                                            vm.applyFilters(state.filters.cleared())
                                        }
                                    }
                                }
                                }
                            }
                        }
                                }
                    Box(Modifier.fillMaxWidth().weight(1f)) {
                        when {
                            state.loading -> Spinner(Modifier.align(Alignment.Center))
                            state.error != null && state.rows.isEmpty() && state.library.isEmpty() -> Column(Modifier.align(Alignment.Center), horizontalAlignment = Alignment.CenterHorizontally) {
                                ErrorText(state.error)
                                Spacer(Modifier.height(12.dp))
                                PillButton("Try again", onClick = vm::load, primary = true)
                            }
                            state.tab == Tab.Home -> Box(Modifier.testTag("home-rows").onFocusChanged {
                                railFocused = it.hasFocus
                                vm.railHasFocus = it.hasFocus
                                if (it.hasFocus) stageAsked = false
                            }) {
                                Rows(
                                    base, state.rows, vm, open, play,
                                    onUpFromFirst = { stageAsked = true },
                                    onLit = { lit, item -> spot.light(lit, item) },
                                rowsState = railState,
                                )
                            }
                            else -> {
                                // (Timing builds, `tabahead`:) a grid composed ahead moves here, already built.
                                val type = shownGridType(state)
                                val moved = type?.let { aheadGrids.ready(it) }
                                if (moved != null) moved(state.library, true) else LibraryGrid(base, state, vm, open, gridState)
                            }
                        }
                                }
            },
            ahead = if (!com.snacks.player.tv.PerfSwitches.tabAhead && !keepHome) null else { {
                // (`keephome`:) Home's stage while a tab shows.
                // (Its Column is always there: the stage leaves it for the page, never with it, or Compose cannot move it.)
                if (keepHome) androidx.compose.foundation.layout.Column(Modifier.fillMaxSize()) { if (stageKeptAway) stageKept() }
                if (com.snacks.player.tv.PerfSwitches.tabAhead) {
                    // (`tabahead`:) the grids of the tabs not on screen, on their pages fetched ahead.
                    val shown = if (state.tab == Tab.Home) null else shownGridType(state)
                    aheadGrids.allowed.toList().forEach { type ->
                        if (type != shown) {
                            val items = vm.tabAheadItems(type)
                            if (items.isNotEmpty()) androidx.compose.runtime.key(type) { aheadGrids.of(type)(items, false) }
                        }
                    }
                }
            } },
        )
        filterMenu?.let { kind ->
            FilterMenu(
                title = kind.title,
                options = com.snacks.player.tv.data.LibraryChips.options(kind, state.filters, state.facets, state.tab.type, state.libraries),
                onPick = { next -> filterMenus.close(); vm.applyFilters(next) },
                onClose = { filterMenus.close() },
                anchor = { filterMenus.anchor(kind) },
                modifier = Modifier.align(Alignment.TopEnd),
            )
        }
        com.snacks.player.tv.ui.ExitDialog(
            exitAsked,
            onExit = { activity?.finish() },
            // Cancel: back where Back asked from, the top of Home (its tab in the bar).
            onCancel = {
                exitAsked = false
                exitFromTop = false
                tabFocus.requestFocusIfAttached()
            },
        )
        if (accountMenu) {
            com.snacks.player.tv.ui.AccountMenu(
                profile = auth.active,
                // Back: focus to the avatar first (the menu's row leaves with it), then the menu goes.
                onClose = { avatarFocus.requestFocusIfAttached(); accountMenu = false },
                onSwitch = { accountMenu = false; graph.leftScreens.fromAccountMenu = true; vm.switchProfile() },
                onSettings = { accountMenu = false; navigator.push(Screen.Settings) },
                onSignOut = { accountMenu = false; graph.auth.signOut() },
                modifier = Modifier.align(Alignment.TopEnd),
            )
        }
    }
}

/**
 * (Timing builds, `nounderlay`:) tells the app's canvas when Home's stage covers the whole screen with opaque paint (its
 * picture or its colour field, on Home's own tab) and no screen-to-screen fade is running, so the canvas is not drawn
 * under it; and lets the window's own background go the first time (the app's canvas covers every screen after that).
 * Set as the frame applies (before it draws), so no frame ever shows without one or the other.
 */
@Composable
private fun StageCoverMark(home: Boolean) {
    val settled = com.snacks.player.tv.ui.LocalScreenSettled.current.value
    val covers = home && settled
    val activity = androidx.compose.ui.platform.LocalContext.current as? android.app.Activity
    androidx.compose.runtime.SideEffect {
        com.snacks.player.tv.ui.StageCover.covers = covers
        if (covers) activity?.window?.let { window -> if (window.decorView.background != null) window.setBackgroundDrawable(null) }
    }
    DisposableEffect(Unit) { onDispose { com.snacks.player.tv.ui.StageCover.covers = false } }
}

/**
 * A Continue watching card's quick menu ([ContinueMenu]): whether it is open, and where focus goes when it closes. Back:
 * to the card again. Remove: to the card beside it first (the row keeps it: [com.snacks.player.tv.ui.RowEntry.focusNeighbour]), then the card goes.
 * A menu is a window of its own: focus is asked again (40 ms apart, half a second at most) until it has landed.
 */
@androidx.compose.runtime.Stable
internal class ContinueMenuState(private val entry: com.snacks.player.tv.ui.RowEntry, private val index: Int, private val cardFocused: () -> Boolean) {
    var open by mutableStateOf(false)
        private set
    internal var removing by mutableStateOf(false)

    /** What a choice that takes the card off the row does, once focus is on the card beside it (Remove, Mark as watched). */
    internal var leaveWith: (() -> Unit)? = null

    fun show() {
        open = true
    }

    internal fun closed() {
        // (Keys pressed as it closes wait for focus to be back on the card, or wherever the choice takes it: Transits.)
        com.snacks.player.tv.ui.Transits.focusGoingBack(HomeViewModel.CARD_RETURN_MOST_MS)
        open = false
    }

    /** Back (or a choice that leaves Home): focus on the card again. */
    internal suspend fun returnToCard() {
        for (attempt in 0 until 12) {
            kotlinx.coroutines.delay(40)
            if (cardFocused()) return
            entry.cards[index]?.requestFocusIfAttached()
        }
    }

    /** Remove: focus on the card beside it (another card of the row), then [remove]. */
    internal suspend fun removeWith(remove: () -> Unit) {
        for (attempt in 0 until 12) {
            kotlinx.coroutines.delay(40)
            if (entry.last != index && !cardFocused()) break
            entry.focusNeighbour(index)
        }
        removing = false
        remove()
    }
}

@Composable
internal fun rememberContinueMenu(entry: com.snacks.player.tv.ui.RowEntry, index: Int, cardFocused: () -> Boolean): ContinueMenuState =
    remember(entry, index) { ContinueMenuState(entry, index, cardFocused) }

/**
 * The quick menu itself, anchored to the card (declare it in the card's box), in the menus' own style (the title page's
 * More): Play (as the card's Select), Go to details, Mark as watched (or unwatched, as the card's title is now: [watched]),
 * Remove from Continue watching; focus starts on Play. Marked watched, the card leaves the row as the server says: focus
 * goes to the card beside it first, as for Remove.
 */
@Composable
internal fun ContinueMenu(
    menu: ContinueMenuState,
    title: String,
    onPlay: () -> Unit,
    onDetails: () -> Unit,
    onRemove: () -> Unit,
    open: androidx.compose.runtime.MutableState<Boolean>? = null,
    watched: Boolean = false,
    onWatched: (() -> Unit)? = null,
) {
    val leaving = remember { booleanArrayOf(false) }
    val wasOpen = remember { booleanArrayOf(false) }
    // [open]: Home's stage hides its words while a quick menu is open, and shows them again once focus is back on a card
    // (Back: this one; Remove: the one beside it). A choice that leaves Home keeps them hidden while Home fades out.
    LaunchedEffect(menu.open) {
        if (menu.open) {
            leaving[0] = false
            open?.value = true
        }
        val backToCard = wasOpen[0] && !menu.open && !leaving[0] && !menu.removing
        wasOpen[0] = menu.open
        if (backToCard) {
            try {
                menu.returnToCard()
            } finally {
                com.snacks.player.tv.ui.Transits.focusBack()
            }
            open?.value = false
        } else if (!menu.open) {
            com.snacks.player.tv.ui.Transits.focusBack()
        }
    }
    LaunchedEffect(menu.removing) {
        if (menu.removing) {
            val leave = menu.leaveWith ?: onRemove
            menu.leaveWith = null
            menu.removeWith(leave)
            open?.value = false
        }
    }
    // The card going while its menu is open (its row loaded again): the stage's words come back.
    androidx.compose.runtime.DisposableEffect(menu) { onDispose { if (menu.open || menu.removing) open?.value = false } }
    if (!menu.open) return
    com.snacks.player.tv.ui.MenuPopover(
        label = title,
        entries = listOfNotNull(
            com.snacks.player.tv.ui.MenuEntry("Play", icon = "play") { leaving[0] = true; onPlay() },
            com.snacks.player.tv.ui.MenuEntry("Go to details", icon = "info") { leaving[0] = true; onDetails() },
            onWatched?.let { mark ->
                com.snacks.player.tv.ui.MenuEntry(if (watched) "Mark as unwatched" else "Mark as watched", icon = if (watched) "check-circle-solid" else "check-circle") {
                    // Marked watched, the card leaves the row: focus to the card beside it first, as for Remove.
                    if (watched) mark() else {
                        menu.leaveWith = mark
                        menu.removing = true
                    }
                }
            },
            com.snacks.player.tv.ui.MenuEntry("Remove from Continue watching", icon = "remove") { menu.leaveWith = null; menu.removing = true },
        ),
        onDismiss = { menu.closed() },
    )
}

/**
 * The filter bar's menus: the one open, and the chip each gives focus back to. A menu closing (a choice or Back) first
 * puts focus on its chip, then goes, so focus never falls to the first thing on the screen (the bar's Home) when the row
 * it was on leaves with the menu.
 */
internal class FilterMenus {
    var open by mutableStateOf<com.snacks.player.tv.data.FilterKind?>(null)
        private set
    private val chips = HashMap<com.snacks.player.tv.data.FilterKind, androidx.compose.ui.focus.FocusRequester>()

    /** The chip of [kind]'s requester (one per kind, kept). */
    fun chip(kind: com.snacks.player.tv.data.FilterKind): androidx.compose.ui.focus.FocusRequester =
        chips.getOrPut(kind) { androidx.compose.ui.focus.FocusRequester() }

    fun show(kind: com.snacks.player.tv.data.FilterKind) {
        open = kind
    }

    /** Focus on [kind]'s chip (if it is on the screen). */
    fun focusChip(kind: com.snacks.player.tv.data.FilterKind) {
        chip(kind).requestFocusIfAttached()
    }

    /** The open menu closes: focus back on its chip first. */
    fun close() {
        open?.let(::focusChip)
        open = null
    }

    /** Where each chip is on the screen: its menu hangs from it. */
    private val anchors = androidx.compose.runtime.mutableStateMapOf<com.snacks.player.tv.data.FilterKind, androidx.compose.ui.geometry.Rect>()

    /** The chip of [kind] reports where it is (its modifier). */
    fun place(kind: com.snacks.player.tv.data.FilterKind): Modifier = Modifier.onGloballyPositioned { coordinates ->
        val bounds = coordinates.boundsInRoot()
        if (anchors[kind] != bounds) anchors[kind] = bounds
    }

    /** Where [kind]'s chip is (null: not laid out). */
    fun anchor(kind: com.snacks.player.tv.data.FilterKind): androidx.compose.ui.geometry.Rect? = anchors[kind]
}

/** The chevron's place while a chip's choice is under way: an arc turning, the chevron's size, in the chip's ink. */
@Composable
private fun ChipSpinner(ink: Color) {
    val turning = androidx.compose.animation.core.rememberInfiniteTransition(label = "chip-spinner")
    val angle = turning.animateFloat(
        0f, 360f,
        androidx.compose.animation.core.infiniteRepeatable(androidx.compose.animation.core.tween(900, easing = androidx.compose.animation.core.LinearEasing)),
        label = "angle",
    )
    androidx.compose.foundation.Canvas(Modifier.size(10.dp)) {
        val line = 1.dp.toPx()
        val inset = 1.5.dp.toPx()
        val ring = androidx.compose.ui.geometry.Size(size.width - 2 * inset, size.height - 2 * inset)
        val corner = androidx.compose.ui.geometry.Offset(inset, inset)
        drawArc(ink.copy(alpha = 0.2f), 0f, 360f, false, topLeft = corner, size = ring, style = androidx.compose.ui.graphics.drawscope.Stroke(line))
        drawArc(
            ink.copy(alpha = 0.72f), angle.value, 90f, false, topLeft = corner, size = ring,
            style = androidx.compose.ui.graphics.drawscope.Stroke(line, cap = androidx.compose.ui.graphics.StrokeCap.Round),
        )
    }
}

/** Room the A-Z chip leaves spare in the bar at the least: a pixel's rounding never slides the bar. */
private val JUMP_CHIP_MARGIN = 2.dp

/**
 * Whether the filter bar has room for the A-Z chip within [room] (the chips' region): the bar's chips as they are laid
 * out (FilterChip: each label in the chips' style, their padding, icons and gaps; the divider; Clear) with the A-Z chip
 * and its gap added, as the season tabs are measured before they are shown (part of the bar never slides for it).
 */
@Composable
private fun jumpChipFits(state: HomeViewModel.State, room: androidx.compose.ui.unit.Dp): Boolean {
    val measurer = androidx.compose.ui.text.rememberTextMeasurer()
    val style = MaterialTheme.typography.labelLarge.copy(fontSize = 10.sp)
    val density = androidx.compose.ui.platform.LocalDensity.current
    val chips = com.snacks.player.tv.data.LibraryChips
    val labels = chips.kinds(state.tab.type, state.libraries).map { it to chips.label(it, state.filters, state.libraries) }
    val clear = state.filters.active
    return remember(labels, clear, style, density, room) {
        with(density) {
            fun words(text: String) = measurer.measure(text, style, maxLines = 1).size.width
            val sides = 2 * 11.dp.roundToPx()
            val chevron = 5.dp.roundToPx() + 10.dp.roundToPx()
            val widths = ArrayList<Int>()
            for ((kind, label) in labels) {
                if (kind == com.snacks.player.tv.data.FilterKind.Sort) {
                    val field = label.substringBefore(' ')
                    val direction = label.substringAfter(' ', "")
                    widths += sides + 11.dp.roundToPx() + 6.dp.roundToPx() + words(field) + (if (direction.isEmpty()) 0 else 4.dp.roundToPx() + words(direction))
                    // (The A-Z chip, then the divider.)
                    widths += sides + words("A\u2013Z") + chevron
                    widths += 0.5.dp.roundToPx()
                } else {
                    widths += sides + words(label) + chevron
                }
            }
            if (clear) widths += sides + 10.dp.roundToPx() + 5.dp.roundToPx() + words("Clear")
            widths.sum() + 6.dp.roundToPx() * (widths.size - 1) + JUMP_CHIP_MARGIN.roundToPx() <= room.roundToPx()
        }
    }
}

/**
 * The A-Z jump's chip (a title-sorted Movies or TV Shows grid of 40 titles or more): "A-Z", opening the menu of # and A
 * to Z (a letter with no titles dimmed and passed over), opened and checked on the letter of the last card that had focus
 * in this grid, else the letter at the top of the grid. Its place is kept while the grid's letters are asked (the bar does
 * not move when they come); it goes if there are none. While a far letter's titles come, its chevron turns.
 */
@Composable
private fun JumpChip(state: HomeViewModel.State, vm: HomeViewModel, grid: androidx.compose.foundation.lazy.grid.LazyGridState, fits: Boolean) {
    val settled = state.lettersOf == HomeViewModel.gridIdentity(state)
    val any = state.letters.any { it.count > 0 }
    val offered = (state.tab == Tab.Movies || state.tab == Tab.Shows) && state.filters.sort == "title" &&
        state.libraryTotal >= HomeViewModel.JUMP_MIN_TOTAL && (!settled || any)
    if (!offered || !fits) return
    var open by remember { mutableStateOf(false) }
    var focused by remember { mutableStateOf(false) }
    val focus = remember { androidx.compose.ui.focus.FocusRequester() }
    // The menu closed by Back: focus back on the chip, as the menu hung from it (a letter chosen: focus goes to its card).
    val chose = remember { booleanArrayOf(false) }
    val wasOpen = remember { booleanArrayOf(false) }
    LaunchedEffect(open) {
        if (open) {
            wasOpen[0] = true
            chose[0] = false
            return@LaunchedEffect
        }
        if (!wasOpen[0]) return@LaunchedEffect
        wasOpen[0] = false
        try {
            if (!chose[0]) for (attempt in 0 until 12) {
                kotlinx.coroutines.delay(40)
                if (focused) break
                focus.requestFocusIfAttached()
            }
        } finally {
            com.snacks.player.tv.ui.Transits.focusBack()
        }
    }
    val jumping = state.jumping != null
    Box(Modifier.onFocusChanged { focused = it.hasFocus }) {
        FilterChip("A–Z", sort = false, active = false, focus = focus, busy = jumping) {
            if (!jumping && settled && any) open = true
        }
        if (open) {
            val at = vm.lastGridFocus() ?: grid.firstVisibleItemIndex
            val current = state.letters.lastOrNull { it.count > 0 && it.offset <= at }?.letter
            com.snacks.player.tv.ui.MenuPopover(
                label = "Jump to",
                entries = state.letters.map { entry ->
                    com.snacks.player.tv.ui.MenuEntry(entry.letter, checked = entry.letter == current, enabled = entry.count > 0) {
                        chose[0] = true
                        vm.jumpTo(entry.letter)
                    }
                },
                onDismiss = {
                    com.snacks.player.tv.ui.Transits.focusGoingBack(600L)
                    open = false
                },
                onScreen = true,
            )
        }
    }
}

/**
 * A filter control (browse.css:52-69): a 46 px pill; the sort control leads with the sliders icon and shows its field and,
 * in text-3, its direction ("Title" "A to Z"); the others end in a chevron at .72. An active filter is the light platter.
 */
@Composable
internal fun FilterChip(
    label: String, sort: Boolean, active: Boolean, focus: androidx.compose.ui.focus.FocusRequester, modifier: Modifier = Modifier, chevron: Boolean = true,
    /** An icon before the words (Clear's close, as the desktop's filter bar draws it). */
    leading: String? = null,
    /** Its choice under way: a spinner in the chevron's place. */
    busy: Boolean = false,
    onClick: () -> Unit,
) {
    var focused by remember { mutableStateOf(false) }
    val context = androidx.compose.ui.platform.LocalContext.current
    val presses = androidx.compose.runtime.remember { androidx.compose.foundation.interaction.MutableInteractionSource() }
    Surface(
        onClick = onClick,
        interactionSource = presses,
        modifier = modifier.height(23.dp.withText()).focusHandle(focus).surfaceFocus(presses, onClick) {
            if (it.isFocused != focused) com.snacks.player.tv.ui.DebugFocus.mark(context, "$label  \u2304", it.isFocused)
            if (it.isFocused) com.snacks.player.tv.ui.FocusLook.current = "button"
            focused = it.isFocused
        },
        shape = ClickableSurfaceDefaults.shape(shape = RoundedCornerShape(50)),
        colors = ClickableSurfaceDefaults.colors(
            containerColor = if (active) Palette.PrimaryRest else Palette.PlatterRest,
            focusedContainerColor = Palette.Platter,
            pressedContainerColor = Palette.Platter,
        ),
        scale = ClickableSurfaceDefaults.scale(scale = 1f, focusedScale = 1f),
    ) {
        val ink = if (focused || active) Palette.OnPlatter else Palette.Text
        Row(Modifier.fillMaxHeight().padding(horizontal = 11.dp), verticalAlignment = Alignment.CenterVertically) {
            if (sort) {
                com.snacks.player.tv.ui.SnacksIcon("sliders", ink, 11.dp, stroke = 1.dp)
                Spacer(Modifier.width(6.dp))
                val field = label.substringBefore(' ')
                val direction = label.substringAfter(' ', "")
                CutText(field, style = MaterialTheme.typography.labelLarge.copy(fontSize = 10.sp), color = ink, maxLines = 1)
                if (direction.isNotEmpty()) {
                    Spacer(Modifier.width(4.dp))
                    CutText(direction, style = MaterialTheme.typography.labelLarge.copy(fontSize = 10.sp), color = if (focused || active) Color(0x990A0B10) else Palette.Text3, maxLines = 1)
                }
            } else {
                leading?.let {
                    com.snacks.player.tv.ui.SnacksIcon(it, ink, 10.dp, stroke = 1.dp)
                    Spacer(Modifier.width(5.dp))
                }
                CutText(label, style = MaterialTheme.typography.labelLarge.copy(fontSize = 10.sp), color = ink, maxLines = 1)
                if (chevron) {
                    Spacer(Modifier.width(5.dp))
                    if (busy) ChipSpinner(ink)
                    else com.snacks.player.tv.ui.SnacksIcon("chevron-down", ink.copy(alpha = 0.72f), 10.dp, stroke = 1.dp)
                }
            }
        }
    }
}

/**
 * A filter's menu (the desktop's filter-menu), one of the menus: its title as the caps label, then its choices as
 * full-width rows, each count at the row's end and the current choice's \u2713 after it; as wide as its longest choice (kept
 * to the screen). It hangs from its chip ([anchor]), below it, and scrolls when the choices are many. Back closes it.
 */
@Composable
internal fun FilterMenu(
    title: String,
    options: List<com.snacks.player.tv.data.FilterOption>,
    onPick: (com.snacks.player.tv.data.LibraryFilters) -> Unit,
    onClose: () -> Unit,
    modifier: Modifier = Modifier,
    anchor: () -> androidx.compose.ui.geometry.Rect? = { null },
) {
    androidx.activity.compose.BackHandler(onBack = onClose)
    val onPicked by androidx.compose.runtime.rememberUpdatedState(onPick)
    val entries = remember(options) {
        options.map { option -> com.snacks.player.tv.ui.MenuEntry(option.label, checked = option.checked, hint = option.count?.toString()) { onPicked(option.next) } }
    }
    // The rows are a lazy list (a genre list can be long), which cannot size itself to them: measured instead.
    val rowWidth = com.snacks.player.tv.ui.rememberMenuRowWidth(entries, title, max = 320.dp)
    @OptIn(androidx.compose.ui.ExperimentalComposeUiApi::class)
    Column(
        modifier
            .hangFrom(anchor, alignEnd = false, fallbackEnd = 48.dp, fallbackTop = 92.dp)
            .testTag("filter-menu")
            .width(com.snacks.player.tv.ui.menuPanelWidth(rowWidth))
            .menuPanel()
            // Focus stays in the open menu every way the D-pad moves (Up from its first option no longer reached a chip); only
            // a pick or Back closes it (and they give focus to the chip themselves).
            .focusProperties {
                exit = { direction ->
                    if (direction == androidx.compose.ui.focus.FocusDirection.Up || direction == androidx.compose.ui.focus.FocusDirection.Down ||
                        direction == androidx.compose.ui.focus.FocusDirection.Left || direction == androidx.compose.ui.focus.FocusDirection.Right
                    ) androidx.compose.ui.focus.FocusRequester.Cancel else androidx.compose.ui.focus.FocusRequester.Default
                }
            }
            .focusGroup(),
        verticalArrangement = Arrangement.spacedBy(com.snacks.player.tv.ui.MenuRowGap),
    ) {
        com.snacks.player.tv.ui.MenuHeader(title)
        androidx.compose.foundation.lazy.LazyColumn(Modifier.heightIn(max = 380.dp), verticalArrangement = Arrangement.spacedBy(com.snacks.player.tv.ui.MenuRowGap)) {
            itemsIndexed(options, key = { index, option -> "$index:${option.label}" }) { index, option ->
                val first = options.indexOfFirst { it.checked }.coerceAtLeast(0) == index
                com.snacks.player.tv.ui.MenuItem(
                    entries[index],
                    Modifier.initialFocus(first),
                    // Named as before for the focus checks.
                    label = (if (option.checked) "\u2713  " else "     ") + option.label + (option.count?.let { "   $it" } ?: ""),
                )
            }
        }
    }
}

/**
 * The Home stage behind the panel and the rail (home.css:24-80, TV): the title's colour field, its picture at full width
 * feathered into the field at the foot, and the tinted scrims over it: its deep tone to the right across the panel (.95
 * → clear at 85 %), its floor tone up from the bottom under the rail (clear at 65 %), and a soft dark one under the bar.
 */
@Composable
private fun Backdrop(base: String?, heroState: androidx.compose.runtime.State<HeroModel?>) {
    val hero = heroState.value
    val path = hero?.backdrop
    // Worked out off the main thread with the rest of the title (HeroModel); kept per title, as before.
    val tones = remember(hero?.item?.id) { hero?.tones ?: StageTones.BRAND }
    val tone = Color(tones.tone)
    val deep = Color(tones.deep)
    val floor = Color(tones.floor)
    // A title with a picture draws one bitmap a frame: the picture with its scrims baked in (StageBake), cross-faded from
    // the previous title's picture (kept as the placeholder), with no layer and no live gradients. The colour field and live
    // scrims are drawn only while no baked picture is on screen (a title without one, or the first picture loading); then
    // they are cached in one offscreen layer.
    val bake = !com.snacks.player.tv.PerfSwitches.noBake && !com.snacks.player.tv.PerfSwitches.noScrim
    val picture = path != null && !com.snacks.player.tv.PerfSwitches.noArt
    var shownKey by remember { mutableStateOf<coil.memory.MemoryCache.Key?>(null) }
    var bakedShown by remember { mutableStateOf(false) }
    // A title without a picture: the last picture fades out over the colour field (no pop to the field), and the next
    // picture then fades in from the field, not from a stale picture.
    // (Timing builds, `diag-fieldsnap`, measurement only: the picture and the colour field swap at once.)
    val pictureAlpha by androidx.compose.animation.core.animateFloatAsState(
        if (picture) 1f else 0f,
        if (com.snacks.player.tv.PerfSwitches.diagFieldSnap) androidx.compose.animation.core.snap() else androidx.compose.animation.core.tween(320, easing = com.snacks.player.tv.ui.EaseOut),
        label = "picture",
    )
    var lastPath by remember { mutableStateOf<String?>(null) }
    var lastTones by remember { mutableStateOf(tones) }
    androidx.compose.runtime.SideEffect {
        if (picture) {
            lastPath = path
            lastTones = tones
        }
    }
    LaunchedEffect(picture) {
        if (!picture) {
            bakedShown = false
            snapshotChanges { pictureAlpha }.collect { if (it == 0f) { shownKey = null; lastPath = null } }
        }
    }
    val live = !picture || !bakedShown
    // The colour field in a hardware layer of its own, and the live scrims while they fade, each drawn once per title
    // (their draw remembered per tones, so a recomposition does not draw them again); while a picture fades over the field
    // (either way) only the picture is drawn, the rest composited (the scrims at their alpha). Once the field shows alone,
    // the stage is one cached layer, as before. (Timing builds: `nofieldlayer` turns it off.)
    val fieldLayer = com.snacks.player.tv.PerfSwitches.fieldLayer
    val fieldDraw = remember(tones) {
        Modifier.fillMaxSize()
            .graphicsLayer { compositingStrategy = androidx.compose.ui.graphics.CompositingStrategy.Offscreen }
            .drawBehind { drawStageField(tones) }
    }
    val scrimDraw = remember(floor, deep) { Modifier.drawBehind { drawStageScrims(floor, deep) } }
    Box(
        Modifier.fillMaxSize()
            .graphicsLayer {
                compositingStrategy = when {
                    !live -> androidx.compose.ui.graphics.CompositingStrategy.Auto
                    !fieldLayer || pictureAlpha == 0f -> androidx.compose.ui.graphics.CompositingStrategy.Offscreen
                    else -> androidx.compose.ui.graphics.CompositingStrategy.Auto
                }
            }
            .drawBehind {
                if (!live || fieldLayer) return@drawBehind
                drawStageField(tones)
            },
    ) {
        if (live && fieldLayer) Box(fieldDraw)
        val drawn = if (picture) path else lastPath
        // (Timing builds, `fadeout`:) a title without a picture lets the last one fade out as it was drawn (its own tones),
        // instead of asking for it again in the new title's tones (fetched, decoded, baked and cross-faded, only to fade).
        val drawnTones = if (picture || !com.snacks.player.tv.PerfSwitches.fadeOut) tones else lastTones
        if (drawn != null && !com.snacks.player.tv.PerfSwitches.noArt) {
            val context = androidx.compose.ui.platform.LocalContext.current
            val url = stageArtUrl(base, drawn)
            val scope = rememberCoroutineScope()
            val size = rememberStageArtSize()
            AsyncImage(
                model = remember(url, drawnTones, bake, size) {
                    if (com.snacks.player.tv.PerfSwitches.art5) {
                        // (Timing builds, `art5`:) batch 5's request: sized by the image's box, the loader's own cross-fade.
                        coil.request.ImageRequest.Builder(context).data(url).crossfade(!com.snacks.player.tv.PerfSwitches.noFade && !com.snacks.player.tv.PerfSwitches.diagNoPicFade)
                            .placeholderMemoryCacheKey(shownKey)
                            .apply { if (bake) transformations(StageBake(drawnTones.deep, drawnTones.floor)) }.build()
                    } else {
                        stageArtRequest(context, url, drawnTones, bake, size, placeholder = shownKey)
                    }
                },
                contentDescription = null,
                contentScale = ContentScale.Crop,
                alignment = Alignment.TopEnd,
                onSuccess = { success ->
                    shownKey = success.result.memoryCacheKey
                    // (Timing builds, `perflog`:) the picture's cross-fade, from the frame it lands for its 100 ms (none from memory on
                    // a fresh stage).
                    com.snacks.player.tv.HeroLog.now().let { at -> com.snacks.player.tv.HeroLog.span("picture-fade", "${success.result.dataSource} placeholder=${success.result.isPlaceholderCached}", at, at + STAGE_CROSSFADE_MS) }
                    // The live layer stays until the cross-fade has brought the baked picture in.
                    if (bake && !bakedShown) scope.launch(com.snacks.player.tv.LaunchFailures.handler) { kotlinx.coroutines.delay(150); bakedShown = true }
                },
                // No feather mask of its own: on a 16:9 screen the art's foot sits under the floor scrim (97-100 % floor
                // there), so a second offscreen layer for it would only add work.
                modifier = Modifier.fillMaxWidth().aspectRatio(16f / 9f).graphicsLayer { alpha = pictureAlpha },
            )
        }
        if (!com.snacks.player.tv.PerfSwitches.noScrim && live) Box(
            // Over a picture fading out (it carries its own baked scrims), the live scrims fade in as it goes.
            if (!fieldLayer) {
                Modifier.fillMaxSize().graphicsLayer { alpha = if (picture) 1f else 1f - pictureAlpha }.drawBehind { drawStageScrims(floor, deep) }
            } else {
                Modifier.fillMaxSize().graphicsLayer {
                    val strength = if (picture) 1f else 1f - pictureAlpha
                    alpha = strength
                    // A layer of their own while they fade (as the renderer gives a fading node by default), drawn in place
                    // at full strength (as by default): the same pixels either way.
                    compositingStrategy = if (strength < 1f) androidx.compose.ui.graphics.CompositingStrategy.Offscreen
                    else androidx.compose.ui.graphics.CompositingStrategy.Auto
                }.then(scrimDraw)
            },
        )
    }
}

/**
 * The stage's colour field in [tones] (home.css:24-80): the title's tone graded down through its deep tone to its floor,
 * and its accent's soft glow toward the right.
 */
private fun androidx.compose.ui.graphics.drawscope.DrawScope.drawStageField(tones: StageTones) {
    val deep = Color(tones.deep)
    val floor = Color(tones.floor)
    val accent = Color(tones.accent)
    drawRect(Brush.verticalGradient(
        0f to Color(StageTones.mix(tones.tone, 0.80)), 0.30f to Color(StageTones.mix(tones.tone, 0.64)), 0.58f to deep,
        0.78f to Color(StageTones.mix(tones.tone, 0.34)), 1f to floor,
    ))
    val center = Offset(size.width * 0.70f, size.height * 0.62f)
    drawContext.transform.scale(1f, (0.46f * size.height) / (0.60f * size.width), center)
    drawRect(Brush.radialGradient(0f to accent.copy(alpha = 0.12f), 0.70f to Color.Transparent, center = center, radius = 0.60f * size.width), topLeft = Offset(0f, -size.height), size = androidx.compose.ui.geometry.Size(size.width, size.height * 3))
    drawContext.transform.scale(1f, (0.60f * size.width) / (0.46f * size.height), center)
}

/** The stage's live scrims: its floor tone up from the bottom, its deep tone across from the right, the night under the bar. */
internal fun androidx.compose.ui.graphics.drawscope.DrawScope.drawStageScrims(floor: Color, deep: Color) {
    fun stops(color: Color, list: List<Pair<Float, Float>>) = list.map { (at, a) -> at to color.copy(alpha = a) }.toTypedArray()
    drawRect(Brush.verticalGradient(*stops(floor, StageScrims.FLOOR)))
    drawRect(Brush.horizontalGradient(*stops(deep, StageScrims.DEEP)))
    drawRect(Brush.verticalGradient(*stops(Color(StageScrims.NIGHT_COLOR), StageScrims.NIGHT)))
}

/** A title's stage picture request (the stage's own: [stageArtRequest]), or null when it has none or pictures are off. */
internal fun stagePictureRequest(context: android.content.Context, base: String?, model: HeroModel, size: androidx.compose.ui.unit.IntSize): coil.request.ImageRequest? {
    if (com.snacks.player.tv.PerfSwitches.noArt) return null
    val url = stageArtUrl(base, model.backdrop) ?: return null
    val bake = !com.snacks.player.tv.PerfSwitches.noBake && !com.snacks.player.tv.PerfSwitches.noScrim
    return stageArtRequest(context, url, model.tones, bake, size)
}

/** The stage picture's address for a picture [path]. */
internal fun stageArtUrl(base: String?, path: String?): String? =
    Artwork.url(base, path, if (com.snacks.player.tv.PerfSwitches.art960) 960 else 1280)

/** The stage picture's size in px: the screen's width at 16:9, as the stage lays the picture out. */
@Composable
internal fun rememberStageArtSize(): androidx.compose.ui.unit.IntSize {
    val widthDp = androidx.compose.ui.platform.LocalConfiguration.current.screenWidthDp
    val density = LocalDensity.current.density
    return remember(widthDp, density) {
        val width = kotlin.math.round(widthDp * density).toInt().coerceAtLeast(1)
        androidx.compose.ui.unit.IntSize(width, kotlin.math.round(width / (16f / 9f)).toInt().coerceAtLeast(1))
    }
}

/**
 * The stage picture's request: the same for the stage and for making the picture ready before a title change, so the
 * one made ready is the one the stage finds in the image cache (the picture with its scrims baked in, at the stage's own
 * size, scaled and sampled as the stage's image always asked). A new title's picture cross-fades over the last one (as
 * before) even when it was made ready in memory; the first picture comes as before.
 */
internal fun stageArtRequest(
    context: android.content.Context,
    url: String?,
    tones: StageTones,
    bake: Boolean,
    size: androidx.compose.ui.unit.IntSize,
    placeholder: coil.memory.MemoryCache.Key? = null,
): coil.request.ImageRequest = coil.request.ImageRequest.Builder(context).data(url)
    .size(size.width, size.height).scale(coil.size.Scale.FILL).precision(coil.size.Precision.INEXACT)
    .transitionFactory(
        when {
            com.snacks.player.tv.PerfSwitches.noFade || com.snacks.player.tv.PerfSwitches.diagNoPicFade -> coil.transition.Transition.Factory.NONE
            placeholder != null -> StageCrossfade
            else -> coil.transition.CrossfadeTransition.Factory(STAGE_CROSSFADE_MS)
        },
    )
    .placeholderMemoryCacheKey(placeholder)
    .apply { if (bake) transformations(StageBake(tones.deep, tones.floor)) }
    .build()

/** The image loader's own cross-fade (100 ms), used for the stage picture as before. */
private const val STAGE_CROSSFADE_MS = 100

/** A new title's picture cross-fades over the last one wherever it came from, the image cache included. */
private object StageCrossfade : coil.transition.Transition.Factory {
    override fun create(target: coil.transition.TransitionTarget, result: coil.request.ImageResult): coil.transition.Transition =
        if (result is coil.request.SuccessResult) coil.transition.CrossfadeTransition(target, result, STAGE_CROSSFADE_MS)
        else coil.transition.Transition.Factory.NONE.create(target, result)
}

/**
 * A title's stage colours (home-reasons.js titleColors; home.css --tone-deep / --tone-floor): the field is its artwork's
 * background colour (else a deep shade of its accent's hue), the deep tone that field 46 % into #05060A, the floor 24 %.
 */
internal data class StageTones(val tone: Long, val deep: Long, val floor: Long, val accent: Long) {
    companion object {
        private const val NIGHT = 0xFF05060AL
        val BRAND = of(0xFF0D0B18L, 0xFF9A8CF0L)

        fun mix(tone: Long, weight: Double): Long = com.snacks.player.tv.data.Hue.mix(tone, NIGHT, weight)

        fun of(field: Long, accent: Long) = StageTones(field, mix(field, 0.46), mix(field, 0.24), com.snacks.player.tv.data.Hue.light(accent))

        fun of(item: Item): StageTones {
            val colors = item.artwork.colors ?: item.grandparent?.artwork?.colors ?: item.parent?.artwork?.colors
            val bg = com.snacks.player.tv.ui.parseColor(colors?.background)?.let { it.toArgb().toLong() and 0xFFFFFFFFL }
            val accent = com.snacks.player.tv.ui.parseColor(colors?.accent)?.let { it.toArgb().toLong() and 0xFFFFFFFFL }
            if (bg == null && accent == null) return BRAND
            val source = accent ?: bg!!
            val field = bg ?: com.snacks.player.tv.data.Hue.toOklch(source).let { (_, c, h) -> com.snacks.player.tv.data.Hue.oklch(0.2, c.coerceIn(0.0, 0.05), h) }
            return of(field, source)
        }
    }
}

/** Where the footlight is: the lit tile (its card's key), its box in the root as it is now and where it will rest; and its colour. Read only by [Footlight]. */
internal class Spot {
    var lit by mutableStateOf<Lit?>(null)
    var color by mutableStateOf(Color(0xFF9A8CF0))

    /**
     * A lit tile: which one ([key]); its whole box now ([rect], in the root: it moves as its row or the rail scrolls); how far
     * it still travels before the scrolls focus started settle it ([owed]: its row's rule sideways, the rail's up and down);
     * whether any of it shows ([inView]); whether its row or the rail is scrolling ([moving]); and its row ([row]).
     */
    data class Lit(
        val rect: androidx.compose.ui.geometry.Rect,
        val key: String,
        val owed: Offset = Offset.Zero,
        val inView: Boolean = true,
        val moving: () -> Boolean = { false },
        /** Its row's place in the rail (a move to another row crossfades the light; two rows may share an id). */
        val row: String = "",
    )

    /** The colour worked out for the accent last reported (once per accent, not once per report). */
    private var tintAccent: String? = null
    private var tintFor = Color(0xFF9A8CF0)
    private var tinted = false

    /** The newest report, kept as it comes (not snapshot state): the light's still-frames check reads it. */
    var latest: Lit? = null

    /** Whether the light is aimed at where its move's scrolls will settle the tile ([Footlight] keeps it). */
    var aimed = false

    fun light(lit: Lit, item: Item) {
        latest = lit
        val accent = item.artwork.colors?.accent ?: item.grandparent?.artwork?.colors?.accent
        if (!tinted || accent != tintAccent) {
            tintAccent = accent
            tintFor = com.snacks.player.tv.ui.parseColor(accent) ?: Color(0xFF9A8CF0)
            tinted = true
        }
        // (Timing builds' `litskip`: a report that changes nothing the light rests on is not passed on.)
        if (com.snacks.player.tv.PerfSwitches.litSkip) {
            val last = androidx.compose.runtime.snapshots.Snapshot.withoutReadObservation { this.lit }
            val lastTint = androidx.compose.runtime.snapshots.Snapshot.withoutReadObservation { color }
            if (last != null && tintFor == lastTint && sameForTheLight(last, lit, aimed)) return
        }
        this.lit = lit
        color = tintFor
    }
}

/**
 * Whether report [b] leaves the light where report [a] put it: the same tile, row and showing; its owed travel on the same
 * side of a pixel; and the place the light rests on (aimed: the tile's place plus what it still owes; else the tile's
 * place) within [LIT_SAME_PX].
 */
internal fun sameForTheLight(a: Spot.Lit, b: Spot.Lit, aimed: Boolean): Boolean {
    if (a.key != b.key || a.row != b.row || a.inView != b.inView) return false
    val aSettled = kotlin.math.abs(a.owed.x) < 1f && kotlin.math.abs(a.owed.y) < 1f
    val bSettled = kotlin.math.abs(b.owed.x) < 1f && kotlin.math.abs(b.owed.y) < 1f
    if (aSettled != bSettled) return false
    fun near(x: Float, y: Float) = kotlin.math.abs(x - y) < LIT_SAME_PX
    val ax = if (aimed) a.owed.x else 0f
    val ay = if (aimed) a.owed.y else 0f
    val bx = if (aimed) b.owed.x else 0f
    val by = if (aimed) b.owed.y else 0f
    return near(a.rect.left + ax, b.rect.left + bx) && near(a.rect.top + ay, b.rect.top + by) &&
        near(a.rect.width, b.rect.width) && near(a.rect.height, b.rect.height)
}

/** A resting place that moved less than this (px) has not moved for the light. */
private const val LIT_SAME_PX = 0.01f

/**
 * A rail card's focus (whether focus is in it: [lit]), whether any of it was on the screen when it was last laid out
 * with focus ([seen]), and its way back on ([bring]). Plain values: only its row's watcher and its own callbacks read them.
 */
@OptIn(androidx.compose.foundation.ExperimentalFoundationApi::class)
internal class CardSight {
    var lit = false
    var seen = true
    val bring = androidx.compose.foundation.relocation.BringIntoViewRequester()
}

/** The footlight pool's radius for a lit tile [width] px wide, or null when the tile has no width on screen. */
internal fun footlightRadius(width: Float): Float? = (width * 0.9f).takeIf { it >= 1f }

/**
 * The footlight's falloff from its centre (0) to its edge (1): the tile's colour at .62 easing out to nothing in a soft,
 * many-step curve (a smoothed version of .62 → .22 → 0), so the pool has no visible rings.
 */
internal val FOOTLIGHT_STOPS = floatArrayOf(0f, 0.12f, 0.25f, 0.38f, 0.5f, 0.62f, 0.75f, 0.88f, 1f)
internal val FOOTLIGHT_ALPHA = floatArrayOf(0.62f, 0.55f, 0.43f, 0.31f, 0.21f, 0.13f, 0.065f, 0.02f, 0f)

/** One colour of the footlight: its pool is recorded once and only moves, scales and fades after that. */
private class Pool(val color: Color, val id: Int) {
    val alpha = androidx.compose.animation.core.Animatable(0f)
}

/**
 * The footlight: the lit tile's colour, a soft pool from the tile rising ~3 tile heights into the stage. It glides to a
 * newly lit tile (its place and size on a calm spring, ~300 ms, no overshoot), its colour changes over 300 ms, and it
 * fades with the rail's focus. Drawn with dithering, so the long, dim falloff never bands on an 8-bit panel.
 *
 * On the screen it moves only as far as its tile's resting place moves. A move to another tile aims the light where that
 * tile will rest once the scrolls the move started have ended (its row's second slot, the rail's pivot), not where the
 * tile is now: along a row that scrolls to keep focus in its slot the light stays still and the cards slide under it;
 * at a row's start or end, where focus crosses the screen, it glides there from where it is drawn, critically damped,
 * one way only. Once the tile is at rest the light sits on it, so a scroll it did not start carries it with its tile.
 * A move to another row (Up or Down) does not travel: the light fades out where it is and the new row's fades in at its
 * tile's resting place, from the same frame on one curve, so together they stay as bright as one light (250 ms).
 *
 * The pool is drawn once per colour, at a Continue tile's size, into a layer of its own; the glide, the size and the
 * fades are that layer's translation, scale and alpha. So a move re-records nothing and builds no new gradient each
 * frame: the GPU just draws the same recorded pool at a new place. A new colour fades in over the last one (both
 * slightly boosted while they cross, so the pool keeps its strength).
 */
@Composable
private fun Footlight(spot: Spot, shown: Boolean) {
    val glide = androidx.compose.animation.core.spring<Float>(dampingRatio = 1f, stiffness = FOOTLIGHT_STIFFNESS)
    // The lights drawn: the current one last; while focus moves to another row, the one it left fading out under it.
    val beams = remember { com.snacks.player.tv.ui.SnapshotList<Beam>() }
    val ids = remember { intArrayOf(0, 0) }
    var placed by remember { mutableStateOf(false) }
    // A move's scrolls still running: the current light rests where they will settle its tile.
    val aiming = remember { mutableStateOf(false) }
    val visible = androidx.compose.animation.core.animateFloatAsState(
        if (shown && placed) 1f else 0f, androidx.compose.animation.core.tween(260, easing = com.snacks.player.tv.ui.EaseOut), label = "footlight",
    )
    LaunchedEffect(spot) {
        val glides = this
        // The light from where it is drawn now to [rest]: one way, critically damped, keeping the speed it had towards it.
        fun glideTo(beam: Beam, rest: androidx.compose.ui.geometry.Rect, was: androidx.compose.ui.geometry.Rect) {
            glides.launch { glideFrom(beam.dx, was.center.x + beam.dx.value - rest.center.x, glide) }
            glides.launch { glideFrom(beam.dTop, was.top + beam.dTop.value - rest.top, glide) }
            glides.launch { glideFrom(beam.dHeight, was.height + beam.dHeight.value - rest.height, glide) }
            glides.launch { glideFrom(beam.dWidth, was.width + beam.dWidth.value - rest.width, glide) }
        }
        // A light's colour: a new one fades in over the last (300 ms); a light's first is there at once.
        fun colourTo(beam: Beam, color: Color) {
            if (beam.pools.lastOrNull()?.color == color) return
            val incoming = Pool(color, ids[1]++)
            val first = beam.pools.isEmpty()
            beam.pools.add(incoming)
            if (first) {
                glides.launch { incoming.alpha.snapTo(1f) }
            } else {
                glides.launch { incoming.alpha.animateTo(1f, androidx.compose.animation.core.tween(300)) }
            }
            beam.pools.filter { it !== incoming }.forEach { old ->
                glides.launch {
                    old.alpha.animateTo(0f, androidx.compose.animation.core.tween(300))
                    beam.pools.remove(old)
                }
            }
        }
        launch {
            // A move's scrolls that end short of where their rules would settle the tile (something else moved the row or the
            // rail): once all has been still a few frames, the light glides on to the tile itself. (Counted afresh for each
            // move.)
            snapshotChanges { aiming.value to spot.lit?.key }.collectLatest { (on, _) ->
                if (!on) return@collectLatest
                var still = 0
                while (still < AIM_STILL_FRAMES) {
                    androidx.compose.runtime.withFrameNanos { }
                    still = if ((spot.latest ?: spot.lit)?.moving?.invoke() == true) 0 else still + 1
                }
                val lit = spot.latest ?: spot.lit ?: return@collectLatest
                val beam = beams.lastOrNull() ?: return@collectLatest
                val was = beam.tile.value ?: return@collectLatest
                aiming.value = false
                spot.aimed = false
                beam.tile.value = lit.rect
                glideTo(beam, lit.rect, was)
            }
        }
        var litKey: String? = null
        snapshotChanges { spot.lit to spot.color }.collect { (lit, color) ->
            if (lit == null) return@collect
            val moved = lit.key != litKey
            if (moved) { aiming.value = true; spot.aimed = true }
            // The scrolls have brought the tile where they were taking it: from now on the light rests on the tile itself, so
            // a scroll it did not start carries it with its tile.
            if (aiming.value && kotlin.math.abs(lit.owed.x) < 1f && kotlin.math.abs(lit.owed.y) < 1f) { aiming.value = false; spot.aimed = false }
            val rest = if (aiming.value) lit.rect.translate(lit.owed) else lit.rect
            val current = beams.lastOrNull()
            val was = current?.tile?.value
            when {
                current == null || was == null || !placed || visible.value == 0f -> {
                    // The first light (or one coming back after the rail was left) appears in place, with the rail's focus.
                    beams.toList().forEach { it.fade.stop() }
                    beams.clear()
                    if (com.snacks.player.tv.BuildConfig.DEBUG) FootlightProbe.lights.clear()
                    val beam = Beam(ids[0]++, lit.row)
                    beam.fade.snapTo(1f)
                    beam.tile.value = rest
                    beams.add(beam)
                    colourTo(beam, color)
                    placed = true
                }
                moved && lit.row != current.row -> {
                    // Another row: the light does not travel. Every light shown fades out where it is while the new row's
                    // fades in at its card's resting place, all from the same frame on one curve (out from where each got
                    // to, in from nothing), so together they stay as bright as one light: a crossfade, never a dip, and a
                    // quick run of Up or Down never stacks them.
                    current.dx.stop(); current.dTop.stop(); current.dHeight.stop(); current.dWidth.stop()
                    beams.toList().forEach { leaving ->
                        leaving.fading?.cancel()
                        leaving.fading = glides.launch {
                            leaving.fade.animateTo(0f, androidx.compose.animation.core.tween(ROW_CROSS_MS, easing = com.snacks.player.tv.ui.EaseOut))
                            beams.remove(leaving)
                            if (com.snacks.player.tv.BuildConfig.DEBUG) FootlightProbe.lights.remove(leaving.id)
                        }
                    }
                    val beam = Beam(ids[0]++, lit.row)
                    beam.tile.value = rest
                    beam.shows.value = lit.inView || aiming.value
                    beams.add(beam)
                    colourTo(beam, color)
                    beam.fading = glides.launch {
                        beam.fade.animateTo(1f, androidx.compose.animation.core.tween(ROW_CROSS_MS, easing = com.snacks.player.tv.ui.EaseOut))
                    }
                }
                moved -> {
                    // Another tile of the same row: the light glides from where it is drawn now to where that tile will rest.
                    current.tile.value = rest
                    glideTo(current, rest, was)
                    colourTo(current, color)
                }
                else -> {
                    // The same tile, moved: the light rests with it, its glide, if any, going on.
                    current.tile.value = rest
                    colourTo(current, color)
                }
            }
            // (Hidden while its tile is out of view, unless the light is aimed where the scrolls under way will bring it.)
            beams.lastOrNull()?.shows?.value = lit.inView || aiming.value
            litKey = lit.key
        }
    }
    val density = androidx.compose.ui.platform.LocalDensity.current
    // The size the pool is recorded at (a Continue tile): radius .9 of the tile, stretched 1.9 upward.
    val reference = with(density) { HomeFit.Kind.Landscape.width.toPx() }
    val rx = footlightRadius(reference) ?: return
    val ry = rx * 1.9f
    val box = with(density) { androidx.compose.ui.unit.DpSize((rx * 2f).toDp(), (ry * 2f).toDp()) }
    Box(Modifier.fillMaxSize()) {
        // (Debug builds: the probe keeps only the lights still drawn.)
        if (com.snacks.player.tv.BuildConfig.DEBUG) androidx.compose.runtime.SideEffect { FootlightProbe.lights.keys.retainAll(beams.map { it.id }.toSet()) }
        beams.forEach { beam ->
            androidx.compose.runtime.key(beam.id) {
                beam.pools.forEach { pool ->
                    androidx.compose.runtime.key(pool.id) {
                        val paint = remember { android.graphics.Paint(android.graphics.Paint.ANTI_ALIAS_FLAG or android.graphics.Paint.DITHER_FLAG) }
                        Box(
                            Modifier.wrapContentSize(Alignment.TopStart, unbounded = true).size(box)
                                .graphicsLayer {
                                    val at = beam.tile.value
                                    val w = (at?.width ?: 0f) + beam.dWidth.value
                                    val a = visible.value * beam.fade.value * minOf(1f, pool.alpha.value * POOL_CROSS_BOOST)
                                    // A tile scrolled out of view: no pool then.
                                    if (!beam.shows.value || footlightRadius(w) == null || a <= 0f) {
                                        alpha = 0f
                                        if (com.snacks.player.tv.BuildConfig.DEBUG) FootlightProbe.lights.remove(beam.id)
                                        return@graphicsLayer
                                    }
                                    val s = w / reference
                                    // The pool's centre: the tile's centre across, 1.235 tile heights above its foot (a circle at .35
                                    // of the tile's height, stretched 1.9 upward from its foot).
                                    val h = (at?.height ?: 0f) + beam.dHeight.value
                                    val foot = (at?.top ?: 0f) + beam.dTop.value + h
                                    val cx = (at?.center?.x ?: 0f) + beam.dx.value
                                    if (com.snacks.player.tv.BuildConfig.DEBUG) {
                                        if (beam === beams.lastOrNull()) {
                                            FootlightProbe.x = cx
                                            FootlightProbe.foot = foot
                                        }
                                        FootlightProbe.lights[beam.id] = floatArrayOf(cx, foot, visible.value * beam.fade.value)
                                    }
                                    translationX = cx - rx
                                    translationY = foot - 1.235f * h - ry
                                    scaleX = s
                                    scaleY = s
                                    alpha = a
                                    // One draw: its alpha applies straight to it, no offscreen pass.
                                    compositingStrategy = androidx.compose.ui.graphics.CompositingStrategy.ModulateAlpha
                                }
                                .drawBehind {
                                    val colors = IntArray(FOOTLIGHT_ALPHA.size) { pool.color.copy(alpha = FOOTLIGHT_ALPHA[it]).toArgb() }
                                    paint.shader = android.graphics.RadialGradient(rx, ry, rx, colors, FOOTLIGHT_STOPS, android.graphics.Shader.TileMode.CLAMP)
                                    drawContext.canvas.nativeCanvas.apply {
                                        save()
                                        // A circle stretched upward: the pool rises from the tile into the stage.
                                        scale(1f, 1.9f, rx, ry)
                                        drawCircle(rx, ry, rx, paint)
                                        restore()
                                    }
                                },
                        )
                    }
                }
            }
        }
    }
}

/**
 * One light: where it rests (its tile's box; while a move's scrolls run, where they will settle it) and its offset from
 * there on its way (centre, top, height, width), whether its tile shows, its colours, and its own fade (a move to another
 * row crossfades two). [row] is its tile's row.
 */
private class Beam(val id: Int, val row: String) {
    val tile = mutableStateOf<androidx.compose.ui.geometry.Rect?>(null)
    val shows = mutableStateOf(true)
    val dx = androidx.compose.animation.core.Animatable(0f)
    val dTop = androidx.compose.animation.core.Animatable(0f)
    val dHeight = androidx.compose.animation.core.Animatable(0f)
    val dWidth = androidx.compose.animation.core.Animatable(0f)
    val fade = androidx.compose.animation.core.Animatable(0f)
    val pools = com.snacks.player.tv.ui.SnapshotList<Pool>()
    var fading: kotlinx.coroutines.Job? = null
}

/** A move to another row: the lights shown fade out, and the new one fades in, together over this. */
private const val ROW_CROSS_MS = 250

/** The footlight's glide: a calm, critically damped spring (~300 ms). */
private const val FOOTLIGHT_STIFFNESS = 220f

/** That spring's natural frequency (unit mass): the fastest a glide may close in on its tile without passing it. */
private val FOOTLIGHT_OMEGA = kotlin.math.sqrt(FOOTLIGHT_STIFFNESS)

/**
 * A glide of [offset] from [start] to nothing, one way only: it keeps the speed it had towards nothing (so a quick run of
 * moves stays smooth), but never so fast that it would pass it (a critically damped glide from x0 at v0 crosses zero only
 * when v0 runs against x0 faster than omega times x0), and drops any speed away from it (which would carry it away and
 * back).
 */
private suspend fun glideFrom(offset: androidx.compose.animation.core.Animatable<Float, androidx.compose.animation.core.AnimationVector1D>, start: Float, spec: androidx.compose.animation.core.AnimationSpec<Float>) {
    val speed = offset.velocity
    val kept = when {
        start * speed >= 0f -> 0f
        kotlin.math.abs(speed) > FOOTLIGHT_OMEGA * kotlin.math.abs(start) -> -FOOTLIGHT_OMEGA * start
        else -> speed
    }
    offset.snapTo(start)
    offset.animateTo(0f, spec, initialVelocity = kept)
}

/** How many still frames (no row or rail scrolling) end a move's aim at a resting place its scrolls did not reach. */
private const val AIM_STILL_FRAMES = 8

/** Debug builds: where the footlight's centre and foot are drawn now, and every light drawn (the tests trace them, frame by frame). */
internal object FootlightProbe {
    @Volatile var x = Float.NaN
    @Volatile var foot = Float.NaN

    /** Each light drawn now (by its id): its centre, its foot and its opacity. */
    val lights = java.util.concurrent.ConcurrentHashMap<Int, FloatArray>()
}

/** While two colours cross, each is boosted a little so the pool does not dim halfway (its centre stays within ~8 %). */
private const val POOL_CROSS_BOOST = 1.12f

/** The stage's buttons as openers of the page or player above Home (OpenerMemory keys). */
internal const val STAGE_PLAY = "stage:play"
internal const val STAGE_DETAILS = "stage:details"

/**
 * The stage actions: Play / Resume, Details, My List (an episode's: its show's, [showListed], once known). Invisible unless
 * focus is here or above.
 */
@Composable
internal fun StageActions(
    item: Item,
    shown: Boolean,
    onPlay: () -> Unit,
    onDetails: () -> Unit,
    onMyList: () -> Unit,
    modifier: Modifier = Modifier,
    playRequester: androidx.compose.ui.focus.FocusRequester? = null,
    showListed: Boolean? = null,
) {
    val alpha by androidx.compose.animation.core.animateFloatAsState(if (shown) 1f else 0f, androidx.compose.animation.core.tween(160, easing = com.snacks.player.tv.ui.EaseOut), label = "stage")
    Row(
        modifier.padding(start = 60.dp).graphicsLayer { this.alpha = alpha },
        horizontalArrangement = Arrangement.spacedBy(GRID_GAP),
        verticalAlignment = Alignment.CenterVertically,
    ) {
        val resume = Catalog.progress(item) != null
        val label = when {
            item.type == "show" -> item.nextEpisode?.let { next -> (if (next.userState.positionSeconds > 0 && !next.userState.completed) "Resume " else "Play ") + (Catalog.episodeCode(next.parentIndex, next.index) ?: "") } ?: "Play"
            resume -> "Resume"
            else -> "Play"
        }
        // Back from the page or player one of them opened comes back to it (returnFocus).
        PillButton(
            label.trim(), onClick = onPlay, primary = true, leading = { ink -> PlayGlyph(ink) },
            modifier = (if (playRequester != null) Modifier.focusHandle(playRequester) else Modifier).returnFocus(STAGE_PLAY),
        )
        PillButton("Details", onClick = onDetails, modifier = Modifier.returnFocus(STAGE_DETAILS))
        val listed = if (item.type == "movie" || item.type == "show") item.userState.inMyList else showListed.takeIf { item.type == "episode" }
        if (listed != null) PillButton(if (listed) "\u2713  My List" else "+  My List", onClick = onMyList)
    }
}

/**
 * The stage's panel (home.css:160-362, TV): the logo (or the name), the facts (medium at .82, "·" at .5, rating and
 * quality chips, the star in the rating yellow), the reason in the title's light after a dot, the progress with its
 * "0:56 / 1:15", the overview at .86 (two lines, 880 px), the people line at .72. It sits at the foot of its box, just
 * above the rail.
 */
@Composable
internal fun Hero(base: String?, item: Item?, compact: Boolean) {
    val model = remember(item) { item?.let { HeroModel.of(it, HeroClock.now()) } }
    // Its logo once decoded (HeroLogos); its name until then.
    val logo = remember(base, model?.logo) { heroLogoUrl(base, model?.logo)?.let { HeroLogos.get(it) } }
    HeroText(model, compact, logo)
}

/** The clock the stage reads for its "ends at" time (the wall clock; tests may hold it still). */
internal object HeroClock {
    @Volatile var now: () -> Long = System::currentTimeMillis
}

/**
 * Everything the stage shows for one title, worked out once and off the main thread (HomeViewModel.heroFor): its name
 * and logo, the facts, the reason line with its colours, the progress and its clock, the overview, the people, and the
 * picture's path and stage tones. The hero composes from these strings alone.
 */
internal class HeroModel(
    val item: Item,
    val title: String,
    val logo: String?,
    val episodeLine: String?,
    val facts: Catalog.Facts,
    val reason: String?,
    val reasonAccent: Color,
    val reasonLight: Color,
    val progress: Float?,
    val progressClock: String?,
    val overview: String?,
    val people: String,
    val backdrop: String?,
    val tones: StageTones,
    /** When [reason] was worked out (its "ends at" time). */
    val madeAt: Long = 0L,
) {
    /** The reason line at [nowMs] (its "ends at" time from then). */
    fun reasonAt(nowMs: Long): String? = reasonOf(item, nowMs)

    /**
     * The same title with its card's [state] (a playback's progress, watched, My List): only what that changes worked
     * out again (the progress, its clock, the reason line), so it is quick enough to make in the frame the cards change in.
     */
    fun withState(state: com.snacks.player.tv.api.UserState, nowMs: Long): HeroModel {
        val changed = item.copy(userState = state)
        return HeroModel(
            madeAt = nowMs,
            item = changed,
            title = title,
            logo = logo,
            episodeLine = episodeLine,
            facts = facts,
            reason = reasonOf(changed, nowMs),
            reasonAccent = reasonAccent,
            reasonLight = reasonLight,
            progress = Catalog.progress(changed),
            progressClock = clockOf(changed),
            overview = overview,
            people = people,
            backdrop = backdrop,
            tones = tones,
        )
    }

    companion object {
        private fun reasonOf(item: Item, nowMs: Long): String? {
            val clock = java.text.SimpleDateFormat("h:mm a", java.util.Locale.US)
            return Catalog.leftLine(item, nowMs) { clock.format(java.util.Date(it)) }
        }

        /** "0:56 / 1:15": where the title is, of its length (null without a length). */
        private fun clockOf(item: Item): String? {
            val duration = (item.userState.durationSeconds ?: item.durationSeconds ?: 0.0) * 1000
            return if (duration > 0) {
                "${com.snacks.player.tv.ui.player.clock((item.userState.positionSeconds * 1000).toLong())} / ${com.snacks.player.tv.ui.player.clock(duration.toLong())}"
            } else {
                null
            }
        }

        fun of(item: Item, nowMs: Long): HeroModel {
            val tones = StageTones.of(item)
            return HeroModel(
                madeAt = nowMs,
                item = item,
                title = Catalog.cardTitle(item),
                logo = item.artwork.logo ?: item.grandparent?.artwork?.logo,
                episodeLine = Catalog.cardSubtitle(item)?.takeIf { item.type == "episode" },
                facts = Catalog.facts(item),
                reason = reasonOf(item, nowMs),
                // The title's accent and its light tint (OKLab maths).
                reasonAccent = Color(tones.accent),
                reasonLight = Color(com.snacks.player.tv.data.Hue.mix(tones.accent, 0xFFFFFFFFL, 0.82)),
                progress = Catalog.progress(item),
                progressClock = clockOf(item),
                overview = item.overview,
                people = com.snacks.player.tv.data.Credits.peopleLine(item),
                backdrop = item.artwork.backdrop ?: item.artwork.backdropTextless ?: item.grandparent?.artwork?.backdrop ?: item.parent?.artwork?.backdrop,
                tones = tones,
            )
        }
    }
}

/**
 * One hero block: a title as it shows, its logo (decoded before the block ever shows; null: its name in text), its fade.
 * Only the first title on a fresh stage can show before its logo is decoded ([pendingLogo]): its logo's box then waits
 * empty and the logo fades into it, as the first logo always did (never the name while it has a logo).
 */
private class HeroSlot(model: HeroModel, logo: androidx.compose.ui.graphics.ImageBitmap?, alpha: Float, pendingLogo: Boolean = false) {
    val id: Int = model.item.id
    val logoPath: String? = model.logo
    var model by mutableStateOf(model)
    var logo by mutableStateOf(logo)
    var pendingLogo by mutableStateOf(pendingLogo)
    val logoAlpha = androidx.compose.runtime.mutableFloatStateOf(if (pendingLogo) 0f else 1f)
    /** Its logo fades in on its own (it was not decoded when the block first showed). */
    val fadesLogo = pendingLogo
    /** On screen: read by assistive tech and the checks only while it shows. */
    var shown by mutableStateOf(alpha > 0f)
    val alpha = androidx.compose.runtime.mutableFloatStateOf(alpha)
    /** It has been drawn once (still invisible): it is laid out and its logo is on it. */
    val drawn = booleanArrayOf(false)
}

/** What the hero is doing, for work that waits for a still Home ([keepHeroArtAhead]): preparing a title, or playing a change. */
internal class HeroWork {
    @Volatile var preparing = false
    @Volatile var playing = false
    @Volatile var firstLogo = false

    fun busy(): Boolean = preparing || playing || firstLogo
}

/**
 * The hero's text, from one title to the next. The block on screen stays, fully shown, until the next title's block is
 * completely ready: its logo decoded (kept ready ahead of focus, so usually at once; text only when a title has no logo
 * or its logo will not load), its text laid out, its stage picture decoded, the block drawn once while still invisible.
 * Then the change plays as one, 300 ms on one clock ([heroChangeAlphas]) over a floor of frames so a slow frame can
 * never cut it: the old block eases to a third, the two cross briefly with neither above a third (so the box is never
 * near empty), and the new one eases in to full; the stage picture behind cross-fades from the same frame ([shownTitle]
 * is the title the stage shows). Never a late logo. A change once started plays to its end before the next one; a title that comes
 * back before its change started simply stays, and new details for a title (the same title again) never restart its
 * preparation. The first title on a fresh stage shows at once (its logo fades in if it was not decoded yet). The box
 * keeps its fixed size with no title.
 */
@Composable
internal fun HeroStack(
    base: String?,
    heroState: androidx.compose.runtime.State<HeroModel?>,
    shownTitle: androidx.compose.runtime.MutableState<HeroModel?>? = null,
    art: HeroArt = NoHeroArt,
    work: HeroWork = remember { HeroWork() },
) {
    val context = androidx.compose.ui.platform.LocalContext.current
    val pictureSize = rememberStageArtSize()
    val slots = remember {
        com.snacks.player.tv.ui.SnapshotList<HeroSlot>().apply {
            // The title already there when the stage appears shows at once, as it always did.
            androidx.compose.runtime.snapshots.Snapshot.withoutReadObservation { heroState.value }?.let { first ->
                val url = heroLogoUrl(base, first.logo)
                val logo = url?.let { art.ready(it) }
                add(HeroSlot(first, logo, alpha = 1f, pendingLogo = url != null && logo == null))
            }
        }
    }
    // The stage shows this title (its picture) from the start; afterwards each change moves it on.
    androidx.compose.runtime.DisposableEffect(shownTitle) {
        if (shownTitle != null && shownTitle.value == null) shownTitle.value = androidx.compose.runtime.snapshots.Snapshot.withoutReadObservation { heroState.value }
        onDispose { shownTitle?.value = null }
    }
    LaunchedEffect(heroState) {
        val stage = this
        // The first title's logo, if the stage came before it was decoded: it fades into its box (or, if it will not
        // load, the name shows).
        slots.firstOrNull { it.pendingLogo }?.let { first ->
            work.firstLogo = true
            stage.launch {
                try {
                    val bitmap = heroLogoUrl(base, first.logoPath)?.let { art.logo(it) }
                    first.logo = bitmap
                    first.pendingLogo = false
                    if (bitmap != null) com.snacks.player.tv.HeroLog.timed("logo-fade", first.id) { com.snacks.player.tv.ui.easeFrames(first.logoAlpha, 1f, HERO_IN_MS, HERO_IN_FRAMES, HeroEase) }
                    else first.logoAlpha.floatValue = 1f
                } finally {
                    work.firstLogo = false
                }
            }
        }
        var change: Job? = null
        var follow: Job? = null
        var latest: HeroModel? = null
        // (Timing builds: `artsettle`, `artafter` and `art5` move the stage picture's change off the text's start.)
        val pictureWithText = !com.snacks.player.tv.PerfSwitches.artSettle && !com.snacks.player.tv.PerfSwitches.artAfter && !com.snacks.player.tv.PerfSwitches.art5 &&
            !com.snacks.player.tv.PerfSwitches.diagPicStatic
        snapshotChanges { heroState.value }
            .onEach { next ->
                latest = next
                // New details for a title already built (on screen, or made ready): taken in place, nothing restarts.
                if (next != null) {
                    slots.forEach { if (it.id == next.item.id && it.logoPath == next.logo) it.model = next }
                    if (shownTitle != null && shownTitle.value?.item?.id == next.item.id) shownTitle.value = next
                }
            }
            .distinctUntilChangedBy { it?.item?.id to it?.logo }
            .collectLatest { arrived ->
                // A change already playing ends first; a picture still to follow the last one is dropped.
                change?.join()
                follow?.cancel()
                // Blocks built for a title that went before its change began: never shown, gone.
                slots.removeAll { !it.shown }
                if (arrived == null) return@collectLatest
                fun freshest(): HeroModel = latest?.takeIf { it.item.id == arrived.item.id && it.logo == arrived.logo } ?: arrived
                val next = freshest()
                val current = slots.lastOrNull()
                // (Timing builds only: `nohero` keeps the first title, to time a move without a change.)
                if (com.snacks.player.tv.PerfSwitches.noHero && current != null) return@collectLatest
                if (current != null && current.id == next.item.id && current.logoPath == next.logo) {
                    // The title on screen (it came back before its change began): it stays as it is.
                    current.model = next
                    shownTitle?.value = next
                    return@collectLatest
                }
                work.preparing = true
                val preparing = com.snacks.player.tv.HeroLog.now()
                try {
                    // Ready, while the block on screen stays: the logo (always asked for: a logo that would not load
                    // ahead is tried again now), the text's layout warmed off the main thread, and the stage picture
                    // (waited for a little at most; past that it cross-fades as it lands).
                    val url = heroLogoUrl(base, next.logo)
                    val logo = kotlinx.coroutines.coroutineScope {
                        // (Timing builds: `noprewarm` skips the text's layout ahead; `quietprep` runs all of it on the quiet thread.)
                        val quiet = com.snacks.player.tv.PerfSwitches.quietPrep
                        val text = launch { if (!com.snacks.player.tv.PerfSwitches.noPrewarm) art.text(next, ahead = quiet) }
                        val picture = launch {
                            // (Not for the title the stage already shows: its picture is there or on its way.)
                            val already = shownTitle?.value?.item?.id == next.item.id
                            val request = if (already || !pictureWithText) null else stagePictureRequest(context, base, next, pictureSize)
                            if (request != null) kotlinx.coroutines.withTimeoutOrNull(HERO_PICTURE_WAIT_MS) { art.picture(request, ahead = quiet) }
                        }
                        val logo = url?.let { art.ready(it) ?: art.logo(it, ahead = quiet) }
                        text.join()
                        picture.join()
                        logo
                    }
                    // Built, still invisible: composed, laid out and drawn once with everything it will show.
                    val incoming = HeroSlot(freshest(), logo, alpha = 0f)
                    com.snacks.player.tv.HeroLog.span("prep", next.item.id, preparing)
                    val building = com.snacks.player.tv.HeroLog.now()
                    slots.add(incoming)
                    // The change starts on the frame after the one that drew it.
                    var from = androidx.compose.runtime.withFrameNanos { it }
                    var frames = 0
                    while (!incoming.drawn[0] && frames++ < 10) from = androidx.compose.runtime.withFrameNanos { it }
                    com.snacks.player.tv.HeroLog.span("block", incoming.id, building)
                    // The change plays to its end, whatever comes next.
                    work.playing = true
                    change = stage.launch {
                        val changing = com.snacks.player.tv.HeroLog.now()
                        try {
                            if (pictureWithText) shownTitle?.value = incoming.model
                            val leaving = slots.filter { it !== incoming }
                            if (leaving.isEmpty()) {
                                incoming.shown = true
                                com.snacks.player.tv.HeroLog.timed("text-in", incoming.id) { com.snacks.player.tv.ui.easeFrames(incoming.alpha, 1f, HERO_IN_MS, HERO_IN_FRAMES, HeroEase, from) }
                            } else {
                                // One clock for both blocks (heroChangeAlphas), over a floor of frames.
                                val starts = leaving.map { it.alpha.floatValue }
                                var steps = 0
                                var gone = false
                                val outAt = com.snacks.player.tv.HeroLog.now()
                                var inAt = outAt
                                while (true) {
                                    val now = androidx.compose.runtime.withFrameNanos { it }
                                    steps++
                                    val t = minOf(HERO_CHANGE_MS.toFloat(), (now - from) / 1_000_000f, steps * HERO_CHANGE_MS / HERO_CHANGE_FRAMES.toFloat())
                                    // (Timing builds, `diag-notextfade`, measurement only: the blocks swap at once.)
                                    val (out, into) = if (com.snacks.player.tv.PerfSwitches.diagNoTextFade) 0f to 1f else heroChangeAlphas(t)
                                    leaving.forEachIndexed { i, slot -> slot.alpha.floatValue = starts[i] * out }
                                    if (into > 0f && !incoming.shown) inAt = com.snacks.player.tv.HeroLog.now()
                                    if (into > 0f) incoming.shown = true
                                    incoming.alpha.floatValue = into
                                    if (out <= 0f && !gone) {
                                        // (Timing builds, `perflog`:) the phases, on the frame stats' clock.
                                        com.snacks.player.tv.HeroLog.span("text-out", incoming.id, outAt)
                                        slots.removeAll(leaving)
                                        gone = true
                                    }
                                    if (t >= HERO_CHANGE_MS || com.snacks.player.tv.PerfSwitches.diagNoTextFade) break
                                }
                                incoming.shown = true
                                if (!gone) slots.removeAll(leaving)
                                com.snacks.player.tv.HeroLog.span("text-in", incoming.id, inAt)
                            }
                            if (com.snacks.player.tv.PerfSwitches.artAfter) shownTitle?.value = incoming.model
                        } finally {
                            work.playing = false
                            com.snacks.player.tv.HeroLog.span("change", incoming.id, changing)
                        }
                        if (com.snacks.player.tv.PerfSwitches.artSettle) {
                            follow = stage.launch {
                                // Once Home is still and the text has changed: the picture made ready (decoded and
                                // uploaded on the quiet thread), then its cross-fade.
                                while (true) {
                                    val keys = com.snacks.player.tv.ui.KeyActivity.count
                                    kotlinx.coroutines.delay(PICTURE_SETTLE_MS)
                                    if (com.snacks.player.tv.ui.KeyActivity.count == keys && !work.playing) break
                                }
                                val model = incoming.model
                                stagePictureRequest(context, base, model, pictureSize)?.let { request ->
                                    kotlinx.coroutines.withTimeoutOrNull(1_500L) { art.picture(request, ahead = true) }
                                }
                                repeat(2) { androidx.compose.runtime.withFrameNanos { } }
                                shownTitle?.value = model
                            }
                        }
                    }
                } finally {
                    work.preparing = false
                }
            }
    }
    Box {
        // The hero's box (as the block lays itself out), present with or without a title.
        Spacer(Modifier.padding(start = 60.dp, end = 60.dp).width(500.dp).height(HomeFit.HERO))
        slots.forEach { slot ->
            androidx.compose.runtime.key(slot) {
                Box(
                    Modifier.graphicsLayer {
                        val a = slot.alpha.floatValue
                        alpha = a
                        // While it fades, a hardware layer: drawn once, then only composited at its alpha (the same pixels as
                        // drawing it into a fresh offscreen layer every frame, which Auto does here).
                        compositingStrategy = if (a > 0f && a < 1f) androidx.compose.ui.graphics.CompositingStrategy.Offscreen else androidx.compose.ui.graphics.CompositingStrategy.Auto
                    }
                        .drawWithContent { slot.drawn[0] = true; drawContent() }
                        .then(if (slot.shown) Modifier else Modifier.clearAndSetSemantics { }),
                ) {
                    HeroSlotText(slot, heroState)
                }
            }
        }
    }
}

/**
 * A hero block's text: its title's latest details as the stage has them, read in the frame they come (as the cards below
 * read theirs), so the stage never shows its title a frame behind its card; the block's own until then.
 */
@Composable
private fun HeroSlotText(slot: HeroSlot, heroState: androidx.compose.runtime.State<HeroModel?>) {
    val model = heroState.value?.takeIf { it.item.id == slot.id && it.logo == slot.logoPath } ?: slot.model
    HeroText(model, compact = false, logo = slot.logo, pendingLogo = slot.pendingLogo, logoAlpha = slot.logoAlpha.takeIf { slot.fadesLogo })
}

/** How long focus must rest on a card before the stage moves to its title: 180 ms, as the approved 02:16 build and batch 5. */
private const val HERO_SETTLE_MS = 180L

/** The least room between a grid page's count and its filter chips (their region starts after it). */
private val CHIPS_GAP = 16.dp

/** (Timing builds, `aheadvert`:) the titles a round works on first (publishAhead's order): the one on screen, the cards
 *  Down, Up, Right and Left land on, then the card after each landing card below and above and the second card right
 *  and left; the first four of them with a stage picture take the four picture slots. */
internal const val AHEAD_VERT_NEAREST = 9

/** The hero text's calm ease (standard: slow out of rest, slow into rest). */
private val HeroEase = androidx.compose.animation.core.CubicBezierEasing(0.4f, 0f, 0.2f, 1f)

/** A first block (nothing before it) and a first logo fade in over 180 ms, over at least 6 drawn frames. */
private const val HERO_IN_MS = 180
private const val HERO_IN_FRAMES = 6

/** A change between two titles: 300 ms on one clock, over at least 14 drawn frames. */
internal const val HERO_CHANGE_MS = 300
private const val HERO_CHANGE_FRAMES = 14

/** The old block leaves over the first [HERO_OUT_MS] of a change: a calm start, then on out without lingering near zero. */
private const val HERO_OUT_MS = 136f
private val HeroOutEase = androidx.compose.animation.core.CubicBezierEasing(0.4f, 0f, 0.8f, 0.6f)

/** The new block comes in from the moment the old is down to [HERO_SWAP_LEVEL]: quickly through its faint start, then
 *  slowly into full (a calm end). */
private const val HERO_SWAP_LEVEL = 0.33f
private val HeroInEase = androidx.compose.animation.core.CubicBezierEasing(0.15f, 0.5f, 0.4f, 1f)

/** When the old block is down to [HERO_SWAP_LEVEL] (about 110 ms in): the new one starts there. */
private val HERO_SWAP_FROM: Float = run {
    var low = 0f
    var high = 1f
    repeat(32) {
        val mid = (low + high) / 2f
        if (HeroOutEase.transform(mid) < 1f - HERO_SWAP_LEVEL) low = mid else high = mid
    }
    low * HERO_OUT_MS
}

/**
 * The two blocks' opacities [t] ms into a change (old, new), 300 ms in all. The old eases out (calm start); when it is
 * down to a third the new starts in, so the two cross for a moment (about 20 ms) with neither above a third and the box
 * never near empty (the stronger of the two never under about a fifth); the old is gone at 136 ms and the new eases on
 * into full (calm end).
 */
internal fun heroChangeAlphas(t: Float): Pair<Float, Float> {
    val old = if (t <= 0f) 1f else if (t < HERO_OUT_MS) (1f - HeroOutEase.transform(t / HERO_OUT_MS)).coerceAtLeast(0f) else 0f
    val new = when {
        t < HERO_SWAP_FROM -> 0f
        t >= HERO_CHANGE_MS -> 1f
        else -> HeroInEase.transform((t - HERO_SWAP_FROM) / (HERO_CHANGE_MS - HERO_SWAP_FROM))
    }
    return old to new
}

/** How long a change waits for its stage picture (the logo and text it always waits for). */
private const val HERO_PICTURE_WAIT_MS = 600L

/** (Timing builds, `artsettle`:) how long Home must be still before the stage picture follows the text. */
private const val PICTURE_SETTLE_MS = 300L

/**
 * Lays out a title's hero text once, off the main thread, as the hero sets it (the platform keeps the shaped words), so
 * the block built for it on the main thread has little left to do.
 */
internal fun warmHeroText(
    model: HeroModel,
    fonts: androidx.compose.ui.text.font.FontFamily.Resolver,
    density: androidx.compose.ui.unit.Density,
    titleStyle: androidx.compose.ui.text.TextStyle,
) {
    runCatching {
        val measurer = androidx.compose.ui.text.TextMeasurer(fonts, density, androidx.compose.ui.unit.LayoutDirection.Ltr, 0)
        fun warm(text: String?, style: androidx.compose.ui.text.TextStyle, width: androidx.compose.ui.unit.Dp, lines: Int) {
            if (text.isNullOrEmpty()) return
            // (As CutText first lays the words out: whole, one line unwrapped.)
            measurer.measure(
                text, style, overflow = TextOverflow.Clip, softWrap = lines > 1, maxLines = lines,
                constraints = androidx.compose.ui.unit.Constraints(maxWidth = with(density) { width.roundToPx() }),
            )
        }
        val info = com.snacks.player.tv.ui.Type.Info
        if (model.logo == null) warm(model.title, titleStyle, 500.dp, 2)
        (listOfNotNull(model.episodeLine) + model.facts.text).forEach { warm(it, info.copy(fontWeight = FontWeight.Medium), 500.dp, 1) }
        warm(model.reason, info.copy(fontWeight = FontWeight.SemiBold), 500.dp, 1)
        warm(model.progressClock, com.snacks.player.tv.ui.Type.InfoSmall.copy(fontWeight = FontWeight.Medium), 500.dp, 1)
        warm(model.overview, info, 440.dp, 2)
        warm(model.people, com.snacks.player.tv.ui.Type.InfoSmall, 500.dp, 1)
    }
}

/**
 * The stage's panel (home.css:160-362, TV) for one title, from its [HeroModel]: the logo (or the name), the facts, the
 * reason, the progress, the overview, the people line, set at the foot of the fixed box.
 */
@Composable
private fun HeroText(
    model: HeroModel?,
    compact: Boolean,
    logo: androidx.compose.ui.graphics.ImageBitmap?,
    pendingLogo: Boolean = false,
    logoAlpha: androidx.compose.runtime.FloatState? = null,
) {
    Column(
        // (At a larger text size: as wide as its words grow, and grown up out of its box rather than cut.)
        Modifier.padding(start = 60.dp, end = 60.dp).width(500.dp.withText()).footWithin(if (compact) 112.dp else HomeFit.HERO),
        verticalArrangement = Arrangement.Bottom,
    ) {
        if (model == null) return@Column
        val item = model.item
        // The logo comes decoded with the block (HeroStack), so it is on the block's first frame; the name in text only
        // for a title without a logo or whose logo will not load.
        if (logo != null && !compact) {
            Image(
                bitmap = logo,
                contentDescription = item.title,
                contentScale = ContentScale.Fit,
                alignment = Alignment.BottomStart,
                // The title box on the TV stage: 640 × 180 px (home-geometry.js:73), the logo contained bottom-left.
                modifier = Modifier.width(HERO_LOGO_WIDTH).height(heroLogoHeight())
                    .then(if (logoAlpha != null) Modifier.graphicsLayer { alpha = logoAlpha.floatValue } else Modifier)
                    .testTag("home-logo"),
            )
        } else if (pendingLogo && !compact) {
            // The first title's logo, still being decoded: its box waits, empty (never the name while it has a logo).
            Spacer(Modifier.width(HERO_LOGO_WIDTH).height(heroLogoHeight()).testTag("home-logo"))
        } else {
            CutText(
                model.title,
                modifier = Modifier.testTag("home-logo"),
                // (Balanced over two lines, as the other big titles: Type.DisplayTitle.)
                style = (if (compact) MaterialTheme.typography.headlineSmall else MaterialTheme.typography.displaySmall).copy(lineBreak = androidx.compose.ui.text.style.LineBreak.Heading),
                color = Palette.Text,
                maxLines = 2,
                onTextLayout = StageText.keepTitle,
            )
        }
        Spacer(Modifier.height(10.dp))
        val facts = model.facts
        val factStyle = com.snacks.player.tv.ui.Type.Info.copy(fontWeight = FontWeight.Medium)
        val factInk = Color(0xD1F4F5F8)
        Row(verticalAlignment = Alignment.CenterVertically) {
            var first = true
            model.episodeLine?.let { CutText(it, style = factStyle, color = factInk, maxLines = 1, onTextLayout = StageText.keepFact); first = false }
            facts.text.forEach { fact ->
                if (!first) FactDot(factStyle)
                CutText(fact, style = factStyle, color = factInk, maxLines = 1, onTextLayout = StageText.keepFact)
                first = false
            }
            facts.rating?.let { Spacer(Modifier.width(6.dp)); FactChip(it) }
            facts.stars?.let {
                if (!first) FactDot(factStyle)
                Text("★", style = factStyle, color = Palette.Rating)
                Text(" $it", style = factStyle, color = factInk)
            }
            facts.badges.forEach { Spacer(Modifier.width(6.dp)); FactChip(it) }
        }
        if (compact) return@Column
        // The "ends at" time keeps up with the clock while the title shows: worked out again as each minute turns.
        val minute = com.snacks.player.tv.ui.clockMinute()
        // Where the title is (its reason line, its progress and clock), as its card has it: new details for the title on
        // screen (a playback's progress, watched) cross-fade in, on the stage's own change curves, never a pop.
        androidx.compose.animation.AnimatedContent(
            targetState = model,
            contentKey = { it.progress to it.progressClock },
            transitionSpec = { stageDetailsChange() },
            contentAlignment = Alignment.BottomStart,
            label = "stage details",
        ) { shownModel -> StageProgress(shownModel, minute) }
        model.overview?.let {
            Spacer(Modifier.height(8.dp))
            CutText(it, modifier = Modifier.width(440.dp), style = com.snacks.player.tv.ui.Type.Info, color = Color(0xDBF4F5F8), maxLines = 2, onTextLayout = StageText.keepOverview)
        }
        val people = model.people
        if (people.isNotEmpty()) {
            Spacer(Modifier.height(6.dp))
            CutText(people, modifier = Modifier.width(500.dp), style = com.snacks.player.tv.ui.Type.InfoSmall, color = Color(0xB8F4F5F8), maxLines = 1, onTextLayout = StageText.keepPeople)
        }
    }
}

/**
 * Timing builds' `textahead`: the stage's words for a title a move may bring next laid out ahead ([warm], in a still
 * moment), as the stage last laid out its own: the same measurer, style, lines and room, each kept as the stage lays
 * them out. The change that shows the title then finds its words laid out in the shared measurer. Main thread only.
 */
internal object StageText {
    private var title: androidx.compose.ui.text.TextLayoutInput? = null
    private var fact: androidx.compose.ui.text.TextLayoutInput? = null
    private var reason: androidx.compose.ui.text.TextLayoutInput? = null
    private var overview: androidx.compose.ui.text.TextLayoutInput? = null
    private var people: androidx.compose.ui.text.TextLayoutInput? = null
    val keepTitle: (androidx.compose.ui.text.TextLayoutResult) -> Unit = { title = it.layoutInput }
    val keepFact: (androidx.compose.ui.text.TextLayoutResult) -> Unit = { fact = it.layoutInput }
    val keepReason: (androidx.compose.ui.text.TextLayoutResult) -> Unit = { reason = it.layoutInput }
    val keepOverview: (androidx.compose.ui.text.TextLayoutResult) -> Unit = { overview = it.layoutInput }
    val keepPeople: (androidx.compose.ui.text.TextLayoutResult) -> Unit = { people = it.layoutInput }

    fun warm(model: HeroModel) {
        if (!com.snacks.player.tv.PerfSwitches.textAhead) return
        // (The name balanced over its lines, as the stage sets it: its one-line layout is kept without the balance.)
        title?.let { seen -> if (model.logo == null) com.snacks.player.tv.ui.Cuts.warm(seen, model.title, seen.style.copy(lineBreak = androidx.compose.ui.text.style.LineBreak.Heading)) }
        fact?.let { seen -> (listOfNotNull(model.episodeLine) + model.facts.text).forEach { com.snacks.player.tv.ui.Cuts.warm(seen, it) } }
        reason?.let { seen -> model.reason?.let { com.snacks.player.tv.ui.Cuts.warm(seen, it) } }
        overview?.let { seen -> model.overview?.let { com.snacks.player.tv.ui.Cuts.warm(seen, it) } }
        people?.let { seen -> model.people.takeIf { it.isNotEmpty() }?.let { com.snacks.player.tv.ui.Cuts.warm(seen, it) } }
    }
}

/** The stage's reason line ("1h 2m left · ends 9:41 PM") and its progress with its clock (HeroText), for [model]. */
@Composable
private fun StageProgress(model: HeroModel, minute: Long) {
    val reason = remember(model, minute) { if (minute == model.madeAt / 60_000L) model.reason else model.reasonAt(HeroClock.now()) }
    if (reason == null && model.progress == null) return
    Column {
        if (reason != null) {
            Spacer(Modifier.height(6.dp))
            Row(verticalAlignment = Alignment.CenterVertically) {
                Box(Modifier.size(3.dp).clip(CircleShape).background(model.reasonAccent))
                Spacer(Modifier.width(6.dp))
                CutText(reason, style = com.snacks.player.tv.ui.Type.Info.copy(fontWeight = FontWeight.SemiBold), color = model.reasonLight, maxLines = 1, onTextLayout = StageText.keepReason)
            }
        }
        model.progress?.let { fraction ->
            Spacer(Modifier.height(8.dp))
            Row(verticalAlignment = Alignment.CenterVertically) {
                // (Its name for the tests, which hold it against the card's: nothing drawn changes.)
                com.snacks.player.tv.ui.ProgressLine(fraction, Modifier.width(200.dp).testTag("stage-progress"), height = 2.dp)
                model.progressClock?.let { clock ->
                    Spacer(Modifier.width(8.dp))
                    Text(clock, style = com.snacks.player.tv.ui.Type.InfoSmall.copy(fontWeight = FontWeight.Medium), color = Palette.Text2)
                }
            }
        }
    }
}

/**
 * New details for the title on the stage (StageProgress): the old ones leave and the new come in on the curves of a
 * change of title (heroChangeAlphas: out over 136 ms, in from about 110 ms to 300 ms); a line that comes or goes opens or
 * closes over the same 300 ms rather than pushing the stage's words at once.
 */
private fun stageDetailsChange(): androidx.compose.animation.ContentTransform = androidx.compose.animation.ContentTransform(
    targetContentEnter = androidx.compose.animation.fadeIn(
        androidx.compose.animation.core.tween(HERO_CHANGE_MS - HERO_SWAP_FROM.toInt(), delayMillis = HERO_SWAP_FROM.toInt(), easing = HeroInEase),
    ),
    initialContentExit = androidx.compose.animation.fadeOut(androidx.compose.animation.core.tween(HERO_OUT_MS.toInt(), easing = HeroOutEase)),
    sizeTransform = androidx.compose.animation.SizeTransform(clip = true) { _, _ -> androidx.compose.animation.core.tween(HERO_CHANGE_MS, easing = HeroEase) },
)

@Composable
private fun FactDot(style: androidx.compose.ui.text.TextStyle) {
    Text("·", modifier = Modifier.padding(horizontal = 5.dp), style = style, color = Color(0x80F4F5F8))
}

/** A fact chip (PG-13, HD): 34 px tall, a bold .72 em label on a white .16 fill, r 8 px (components.css:445-460). */
@Composable
private fun FactChip(text: String) {
    Box(Modifier.height(17.dp.withText()).background(Color(0x29FFFFFF), RoundedCornerShape(4.dp)).padding(horizontal = 6.dp), contentAlignment = Alignment.Center) {
        Text(text, style = com.snacks.player.tv.ui.Type.Info.copy(fontSize = 9.4.sp, fontWeight = FontWeight.Bold, letterSpacing = 0.06.em, lineHeight = 12.sp), color = Palette.Text)
    }
}

/**
 * Which of Home's rows are composed. Every row keeps its place (its fixed height) from the start, so the rail's length and
 * scroll never change as rows appear; a row's content is composed once and then stays, so a vertical move only slides
 * the rail and never composes a row on the way (that was one 120-200 ms frame per move on the TV). Each row has its own
 * flag, so revealing one recomposes that row only.
 */
private class RowReveal(private val startShown: (String) -> Boolean = { false }) {
    private val shown = HashMap<String, androidx.compose.runtime.MutableState<Boolean>>()

    fun state(id: String): androidx.compose.runtime.MutableState<Boolean> = shown.getOrPut(id) { mutableStateOf(startShown(id)) }

    /** Keys pressed in the rail so far: the rows off screen are composed only while it is still. */
    var keys = 0

    /**
     * The row the presses have asked for when it was not composed yet: it is composed and takes focus on the next frame,
     * so every Up/Down press moves exactly one row, even in the first moments after Home appears.
     */
    val pending = mutableStateOf<Int?>(null)

    /** Each composed row's entry (its last current card, else its first), by row id. */
    val entries = HashMap<String, com.snacks.player.tv.ui.RowEntry>()
}

/** What Home's rail asks of its page: where focus returns to, the card now current, hiding a Continue card. */
interface RailHost {
    val focus: FocusMemory
    /** The title last current in row [rowId] (null: none yet). */
    fun lastTitleIn(rowId: String): Int? = null
    /** The rows Home has shown on screen (so built again, it shows them in its first frame, not one by one). */
    val shownRows: MutableSet<String> get() = mutableSetOf()
    /** [0]: the rail's height on screen (px) as Home last laid it out, its tallest (0: not laid out yet). */
    val railViewport: IntArray get() = IntArray(1)
    /** Whether a Continue card's quick menu is open (Home's stage hides its words meanwhile). */
    val quickMenuOpen: androidx.compose.runtime.MutableState<Boolean> get() = mutableStateOf(false)
    fun focused(item: Item, key: String)
    fun hideFromContinue(item: Item)

    /** A Continue watching card's Mark as watched (or unwatched), null where the rows offer none. */
    val markWatched: ((Item) -> Unit)? get() = null
}

/** The row focus is in or returns to (from the focus memory's card key, "row:<row id>:…"), else the first. */
internal fun anchorRow(rowIds: List<String>, focusKey: String?): Int {
    val id = focusKey?.takeIf { it.startsWith("row:") }?.removePrefix("row:")?.let { rest -> rowIds.firstOrNull { rest.startsWith("$it:") } }
    return id?.let { rowIds.indexOf(it) }?.takeIf { it >= 0 } ?: 0
}

/**
 * The rows on the screen when the rail stands where it will: with focus coming back to row [settlesAt], where that row
 * settles (its tiles at [HomeFit.PIVOT]); else at its kept scroll [scroll]. Each row its fixed height ([kinds]), the
 * rows [HomeFit.ROW_GAP] apart under the rail's soft top edge; [viewport] the rail's height. Normally the current row and
 * the one peeking below it. Pure: unit-tested.
 */
internal fun onScreenRows(kinds: List<HomeFit.Kind>, settlesAt: Int?, scroll: androidx.compose.ui.unit.Dp, viewport: androidx.compose.ui.unit.Dp): Set<Int> {
    val tops = ArrayList<androidx.compose.ui.unit.Dp>(kinds.size)
    var top = HomeFit.RAIL_FADE
    for (kind in kinds) {
        tops += top
        top += HomeFit.rowHeight(kind) + HomeFit.ROW_GAP
    }
    val at = settlesAt?.takeIf { it in kinds.indices }?.let { row ->
        (tops[row] + HomeFit.ROW_HEADER + HomeFit.ROW_PAD_TOP - HomeFit.PIVOT).coerceAtLeast(0.dp)
    } ?: scroll
    // A row is on screen while its heading has come in at the foot and its tiles have not rolled up out at the top.
    return kinds.indices.filter { i -> tops[i] < at + viewport && tops[i] + HomeFit.rowHeight(kinds[i]) - HomeFit.ROW_PAD_BOTTOM > at }.toSet()
}

/**
 * The order Home's rows are composed in: the rows on screen first, one per frame (the anchor row, the next, the one
 * before, the one after next), then the rest. Pure.
 */
internal fun revealOrder(count: Int, anchor: Int): List<Int> {
    val near = listOf(anchor, anchor + 1, anchor - 1, anchor + 2).filter { it in 0 until count }
    return near + (0 until count).filter { it !in near }
}

/** How many rows of [revealOrder] are composed at once, one per frame; the rest wait for a still rail. */
private const val REVEAL_EAGER = 4

/** How long the rail must be still (no key) before an off-screen row is composed. */
private const val REVEAL_QUIET_MS = 650L

/** The stage's words fading out under a quick menu and back (the menus' own ease in). */
private const val STAGE_WORDS_FADE_MS = 200

@Composable
@OptIn(ExperimentalFoundationApi::class)
internal fun Rows(
    base: String?,
    rows: List<HomeRow>,
    vm: RailHost,
    open: (Item) -> Unit,
    play: (Item) -> Unit,
    onUpFromFirst: () -> Unit = {},
    onLit: (Spot.Lit, Item) -> Unit = { _, _ -> },
    rowsState: androidx.compose.foundation.ScrollState = androidx.compose.foundation.rememberScrollState(),
) {
    val anchor = remember(rows) { anchorRow(rows.map { it.id }, vm.focus.key) }
    // Home built again (Back from a page or player): the rows around where focus returns that it showed before come back in
    // its first frame, so the rail is never a stage over empty rows while it builds them again one by one.
    // Only the rows that will be on the screen come back in that frame (the rail where it will stand: its kept scroll, or
    // where focus coming back to its row settles it); the others follow one a frame, as before. (Timing builds:
    // `rowsall` brings back every row around the anchor at once, as part 16 did; `rowsonebyone` none, as part 14.)
    val density = LocalDensity.current
    val near = remember {
        if (com.snacks.player.tv.PerfSwitches.rowsAll) {
            revealOrder(rows.size, anchor).take(REVEAL_EAGER).mapNotNull { rows.getOrNull(it)?.id }.toSet()
        } else {
            val viewport = vm.railViewport[0]
            if (viewport <= 0) emptySet() else with(density) {
                val settles = anchor.takeIf { vm.focus.pending && vm.focus.key?.startsWith("row:") == true }
                onScreenRows(rows.map { HomeFit.kindOf(it.kind, it.items.firstOrNull()?.type) }, settles, rowsState.value.toDp(), viewport.toDp())
                    .mapNotNull { rows.getOrNull(it)?.id }.toSet()
            }
        }
    }
    val reveal = remember { RowReveal { id -> !com.snacks.player.tv.PerfSwitches.rowsOneByOne && id in near && id in vm.shownRows } }
    // The current row (rows below it peek at .5). Read only by the rows' fades and the Up key, never while composing.
    val activeRow = remember(rows) { androidx.compose.runtime.mutableIntStateOf(anchor) }
    // Home appears in steps, one row per frame after the stage: composing every visible row in one frame froze the
    // loading spinner for ~0.9 s on the TV (release build), ~2.7 s in a debug build. The rows off screen follow while the
    // rail is still; a move always finds the rows around it composed.
    LaunchedEffect(rows) {
        // The keys count at which the rail was last seen still: off-screen rows follow one per frame while no key comes.
        var stillAt = -1
        revealOrder(rows.size, anchor).forEachIndexed { step, index ->
            val flag = reveal.state(rows[index].id)
            if (flag.value) return@forEachIndexed
            if (step >= REVEAL_EAGER && reveal.keys != stillAt) {
                var seen = reveal.keys
                delay(REVEAL_QUIET_MS)
                while (reveal.keys != seen) {
                    seen = reveal.keys
                    delay(REVEAL_QUIET_MS)
                }
                stillAt = seen
            }
            androidx.compose.runtime.withFrameNanos { }
            flag.value = true
        }
    }
    LaunchedEffect(rows) {
        snapshotChanges { activeRow.intValue }.collect { current ->
            for (index in listOf(current + 1, current - 1, current + 2)) {
                val flag = rows.getOrNull(index)?.let { reveal.state(it.id) } ?: continue
                if (!flag.value) {
                    androidx.compose.runtime.withFrameNanos { }
                    flag.value = true
                }
            }
        }
    }
    // A press that went to a row not composed yet: once the row is laid out, the card a move into it lands on takes focus,
    // and the rail settles it at the pivot as for any move.
    LaunchedEffect(rows) {
        snapshotChanges { reveal.pending.value }.collectLatest { target ->
            if (target == null) return@collectLatest
            repeat(30) {
                androidx.compose.runtime.withFrameNanos { }
                if (reveal.pending.value != target) return@collectLatest
                if (activeRow.intValue != target) {
                    val requester = rows.getOrNull(target)?.let { reveal.entries[it.id] }?.target()
                    if (requester != null && requester != androidx.compose.ui.focus.FocusRequester.Default) requester.requestFocusIfAttached()
                }
                if (activeRow.intValue == target) {
                    reveal.pending.value = null
                    return@collectLatest
                }
            }
            if (reveal.pending.value == target) reveal.pending.value = null
        }
    }
    // The current row settles at one height whatever its kind (HomeFit.PIVOT): its heading under the rail's soft top edge,
    // its tiles under that, the next row's heading and the tops of its tiles below; rows above roll up out of the rail.
    // A pivot for the vertical scroll only; each row's own sideways scrolling has its own rule (the second slot).
    val pivot = with(LocalDensity.current) { HomeFit.PIVOT.toPx() }
    val vertical = remember(pivot) {
        object : BringIntoViewSpec {
            override val scrollAnimationSpec: androidx.compose.animation.core.AnimationSpec<Float>
                get() = com.snacks.player.tv.ui.ScrollSpeedProbe.spec ?: BringIntoViewSpec.DefaultScrollAnimationSpec

            override fun calculateScrollDistance(offset: Float, size: Float, containerSize: Float): Float = offset - pivot
        }
    }
    // The rail's viewport (where its scroll's pivot is measured from), for where a lit card comes to rest.
    val railAt = remember { arrayOfNulls<androidx.compose.ui.layout.LayoutCoordinates>(1) }
    CompositionLocalProvider(LocalBringIntoViewSpec provides vertical) {
        Column(
            // The rows rolling up fade into the rail's top edge; the row below softens into the screen's foot (read as the
            // rail is drawn, so scrolling recomposes nothing).
            Modifier.fillMaxSize()
                .then(
                    when {
                        com.snacks.player.tv.PerfSwitches.noRailFade -> Modifier
                        com.snacks.player.tv.PerfSwitches.railBands -> Modifier.railBands(rowsState, HomeFit.RAIL_FADE, HomeFit.RAIL_FOOT_FADE)
                        else -> Modifier.railEdges(rowsState, HomeFit.RAIL_FADE, HomeFit.RAIL_FOOT_FADE)
                    },
                )
                .onPreviewKeyEvent { event ->
                    if (event.type == androidx.compose.ui.input.key.KeyEventType.KeyDown) {
                        reveal.keys++
                        // The row a press goes to is not composed yet (only in the first moments after Home appears), or
                        // an earlier press is still on its way: the rows up to the target are composed now and the target
                        // takes focus on the next frame. The press still moves exactly one row; none is lost or skipped.
                        val step = when (event.key) {
                            androidx.compose.ui.input.key.Key.DirectionUp -> -1
                            androidx.compose.ui.input.key.Key.DirectionDown -> 1
                            else -> 0
                        }
                        if (step != 0) {
                            val waiting = reveal.pending.value
                            val from = waiting ?: activeRow.intValue
                            val to = from + step
                            val target = rows.getOrNull(to)
                            if (waiting != null || (target != null && !reveal.state(target.id).value)) {
                                if (target != null) {
                                    for (i in minOf(activeRow.intValue, to)..maxOf(activeRow.intValue, to)) rows.getOrNull(i)?.let { reveal.state(it.id).value = true }
                                    reveal.pending.value = if (to == activeRow.intValue) null else to
                                }
                                return@onPreviewKeyEvent true
                            }
                            // (Timing builds' `railmoves`:) the row is composed and nothing is on its way: focus straight to the
                            // card a move into it lands on (its entry's target, as the focus search and the row's entry pick),
                            // with no search. No row that way, or no card in it to land on: the usual search, as before.
                            // (Rows are told apart by their ids here: a row whose id another row has too goes the usual way.)
                            if (com.snacks.player.tv.PerfSwitches.railMoves && target != null && rows.count { it.id == target.id } == 1) {
                                val requester = reveal.entries[target.id]?.target()
                                if (requester != null && requester != androidx.compose.ui.focus.FocusRequester.Default && requester.requestFocusIfAttached()) {
                                    return@onPreviewKeyEvent true
                                }
                            }
                        }
                    }
                    // Up from the first row opens the stage's buttons above (they take no room until then).
                    if (event.type == androidx.compose.ui.input.key.KeyEventType.KeyDown && event.key == androidx.compose.ui.input.key.Key.DirectionUp && activeRow.intValue == 0) {
                        onUpFromFirst()
                        true
                    } else {
                        false
                    }
                }
                // The rail's height, its tallest (the stage's buttons hidden), for the rows on screen when Home comes back.
                .onSizeChanged { if (it.height > vm.railViewport[0]) vm.railViewport[0] = it.height }
                .onPlaced { railAt[0] = it }
                .verticalScroll(rowsState)
                // The first row sits where every current row settles (below the soft top edge), so the rail never jumps.
                .padding(top = HomeFit.RAIL_FADE, bottom = 300.dp),
            verticalArrangement = Arrangement.spacedBy(HomeFit.ROW_GAP),
        ) {
            rows.forEachIndexed { rowIndex, row ->
                androidx.compose.runtime.key(row.id) {
                    RailRow(base, row, rowIndex, reveal.state(row.id), activeRow, vm, open, play, onLit, reveal.entries, rowsState, railAt, pivot)
                }
            }
        }
    }
}

/** One row of the rail: its fixed height always, its heading and tiles once revealed; it peeks at .5 below the current row. */
@Composable
private fun RailRow(
    base: String?,
    row: HomeRow,
    rowIndex: Int,
    revealed: androidx.compose.runtime.State<Boolean>,
    activeRow: androidx.compose.runtime.MutableIntState,
    vm: RailHost,
    open: (Item) -> Unit,
    play: (Item) -> Unit,
    onLit: (Spot.Lit, Item) -> Unit,
    entries: HashMap<String, com.snacks.player.tv.ui.RowEntry>,
    /** The rail's own scroll (its rows' vertical place). */
    rail: androidx.compose.foundation.ScrollState,
    /** The rail's viewport, and where its scroll settles a focused card's top in it (px). */
    railAt: Array<androidx.compose.ui.layout.LayoutCoordinates?>,
    pivot: Float,
) {
    val kind = HomeFit.kindOf(row.kind, row.items.firstOrNull()?.type)
    // Up or Down into a row lands on its last current tile (else its first): it never jumps sideways. Held here so a press
    // that arrives before the row is composed can send focus to the same card once it is.
    val entry = com.snacks.player.tv.ui.rememberRowEntry()
    // The title last current here, also when Home is built again (Back from a page or player).
    if (entry.lastKey == null) vm.lastTitleIn(row.id)?.let { entry.lastKey = it }
    androidx.compose.runtime.DisposableEffect(row.id, entry) {
        entries[row.id] = entry
        onDispose { if (entries[row.id] === entry) entries.remove(row.id) }
    }
    // The rows below the active one peek at .5 (home.css:416), dimming and coming back over 200 ms; the fade runs on its
    // own and is read in the row's layer, so a move recomposes no row.
    val peek = remember {
        androidx.compose.animation.core.Animatable(androidx.compose.runtime.snapshots.Snapshot.withoutReadObservation { if (rowIndex > activeRow.intValue) 0.5f else 1f })
    }
    LaunchedEffect(rowIndex, activeRow) {
        snapshotChanges { rowIndex > activeRow.intValue }.collect { below ->
            val target = if (below) 0.5f else 1f
            if (target != peek.targetValue) launch { peek.animateTo(target, androidx.compose.animation.core.tween(200, easing = com.snacks.player.tv.ui.EaseOut)) }
        }
    }
    Column(Modifier.height(HomeFit.rowHeight(kind)).graphicsLayer {
        alpha = if (com.snacks.player.tv.PerfSwitches.noPeek || com.snacks.player.tv.PerfSwitches.diagCardSolid) 1f else peek.value
        // Below full strength while below the current row: a layer of its own, drawn once and composited at its alpha.
        // (Timing builds: `nopeeklayer` turns it off.)
        compositingStrategy = if (com.snacks.player.tv.PerfSwitches.peekLayer && alpha < 1f && rowIndex > activeRow.intValue) androidx.compose.ui.graphics.CompositingStrategy.Offscreen
        else androidx.compose.ui.graphics.CompositingStrategy.Auto
    }.onFocusChanged {
        if (it.hasFocus) activeRow.intValue = rowIndex
    }) {
        if (!revealed.value) return@Column
        androidx.compose.runtime.SideEffect { vm.shownRows.add(row.id) }
        // (A larger text size: the heading grows up into the gap above it, the rows' geometry as it is.)
        CutText(row.title, modifier = Modifier.growsUpWithin(HomeFit.ROW_HEADER).padding(start = 60.dp), style = MaterialTheme.typography.titleMedium, color = Palette.Text, maxLines = 1)
        // Home rail geometry (home-geometry.js:68-90): 120 px gutter, landscape 400×225 and posters 232×348 at
        // their focused size; the row's other tiles recede while one is current. Sideways, the current tile settles
        // in the second slot, so the tile before it shows and the one before that peeks in at the left.
        com.snacks.player.tv.ui.FocusGroup { group ->
        SecondSlotRow(card = kind.width, gap = 12.dp) {
        // Continue watching loses cards (a long press hides one): its cards are keyed by title (and how often it came
        // before, should it come twice), so the cards after a hidden one keep theirs, and the focus one of them holds.
        val keys = remember(row.items, row.kind) {
            if (row.kind != "continue") null else {
                val seen = HashMap<Int, Int>()
                row.items.map { item -> val n = seen.merge(item.id, 1, Int::plus)!!; "${item.id}#$n" }
            }
        }
        // Focus to come back to a card of this row that the row's kept scroll leaves off the screen, or partly off it (the
        // row changed while Home was away, or under it: Continue watching reorders, an ended episode's show takes a new
        // card at the front): the row first brings that card fully on, in its slot.
        // (The cards just off its edges composed ahead, in idle time: NearPrefetch.)
        val listState = com.snacks.player.tv.ui.rememberNearRowState()
        // (Read once the screen is in, not while it is composed: Home arms its focus memory only after that, and a reload that
        // landed first, with this card moved off screen, must still bring it on.)
        LaunchedEffect(listState, row.items) {
            val key = vm.focus.key?.takeIf { vm.focus.pending && it.startsWith("row:${row.id}:") } ?: return@LaunchedEffect
            val index = key.removePrefix("row:${row.id}:").substringBefore(':').toIntOrNull()?.takeIf { it in row.items.indices } ?: return@LaunchedEffect
            snapshotChanges { listState.layoutInfo.visibleItemsInfo.isNotEmpty() }.first { it }
            val layout = listState.layoutInfo
            val card = layout.visibleItemsInfo.firstOrNull { it.index == index }
            if (card == null || card.offset < layout.viewportStartOffset || card.offset + card.size > layout.viewportEndOffset) {
                listState.requestScrollToItem(maxOf(0, index - 1))
            }
        }
        // Where a card of this row comes to rest once the scrolls focus started have ended: sideways the row's own rule (its
        // second slot, cut to where the row can still scroll), up and down the rail's (its pivot, likewise). The footlight
        // aims there, so a scroll that only brings a card to the light's place does not move the light.
        @OptIn(ExperimentalFoundationApi::class)
        val slot = (androidx.compose.foundation.gestures.LocalBringIntoViewSpec.current as? com.snacks.player.tv.ui.SecondSlot)?.slot
        val rowAt = remember { arrayOfNulls<androidx.compose.ui.layout.LayoutCoordinates>(1) }
        val moving = remember(listState, rail) { { listState.isScrollInProgress || rail.isScrollInProgress } }
        fun owed(card: androidx.compose.ui.layout.LayoutCoordinates): Offset {
            val along = rowAt[0]?.takeIf { it.isAttached && slot != null }?.let { rowSpace ->
                val layout = listState.layoutInfo
                val first = layout.visibleItemsInfo.firstOrNull() ?: return@let 0f
                val last = layout.visibleItemsInfo.last()
                val (back, forward) = com.snacks.player.tv.ui.rowRoom(
                    first.index, first.offset, last.index, last.offset + last.size, layout.totalItemsCount,
                    first.size + layout.mainAxisItemSpacing, layout.viewportEndOffset - layout.afterContentPadding,
                )
                com.snacks.player.tv.ui.stillToTravel(rowSpace.localPositionOf(card, Offset.Zero).x, slot!!, back, forward)
            } ?: 0f
            val down = railAt[0]?.takeIf { it.isAttached }?.let { railSpace ->
                com.snacks.player.tv.ui.stillToTravel(railSpace.localPositionOf(card, Offset.Zero).y, pivot, rail.value.toFloat(), (rail.maxValue - rail.value).toFloat())
            } ?: 0f
            return Offset(along, down)
        }
        // Focus on a card of this row while the rail's scroll for an earlier move carried it off the screen (Down, then Up at
        // once: the rail went on down to the row below): once the rail is still, it brings the card back on. One watcher for
        // the row, on its focused card (followed in a flow, not read while composing: a move recomposes no card for it).
        val litCard = remember { mutableStateOf<CardSight?>(null) }
        @OptIn(androidx.compose.foundation.ExperimentalFoundationApi::class)
        LaunchedEffect(litCard, rail) {
            snapshotChanges { litCard.value }.collectLatest { card ->
                if (card == null) return@collectLatest
                snapshotChanges { rail.isScrollInProgress }.collect { scrolling ->
                    if (!scrolling) {
                        androidx.compose.runtime.withFrameNanos { }
                        if (!card.seen) card.bring.bringIntoView()
                    }
                }
            }
        }
        LazyRow(
            state = listState,
            modifier = group.then(Modifier.rowEntry(entry, listState)).onPlaced { rowAt[0] = it },
            contentPadding = PaddingValues(start = 60.dp, end = 60.dp, top = HomeFit.ROW_PAD_TOP, bottom = HomeFit.ROW_PAD_BOTTOM),
            horizontalArrangement = Arrangement.spacedBy(12.dp),
        ) {
            itemsIndexed(row.items, key = { index, item -> keys?.getOrNull(index) ?: "$index:${item.id}" }) { index, item ->
                val key = HomeViewModel.cardKey(row.id, index, item)
                // This card's focus and its way back on (the row watches its focused card's: [litCard]).
                val sight = remember { CardSight() }
                // A reload that moves the current card along its row (Continue watching after a playback: it comes first): the
                // row brings it back into its slot (the row kept its scroll by the card that was first, leaving it off screen).
                val placedAt = remember { intArrayOf(index) }
                @OptIn(androidx.compose.foundation.ExperimentalFoundationApi::class)
                LaunchedEffect(index) {
                    if (placedAt[0] != index) {
                        placedAt[0] = index
                        if (sight.lit) {
                            // Focus comes back to it at its new place (Back from a page), not to whatever card took the old one.
                            vm.focus.key = key
                            androidx.compose.runtime.withFrameNanos { }
                            sight.bring.bringIntoView()
                        }
                    }
                }
                @OptIn(androidx.compose.foundation.ExperimentalFoundationApi::class)
                Box(
                    Modifier
                        .bringIntoViewRequester(sight.bring)
                        .onFocusChanged {
                            sight.lit = it.hasFocus
                            if (it.hasFocus) litCard.value = sight else if (litCard.value === sight) litCard.value = null
                        }
                        .onGloballyPositioned {
                            if (sight.lit) {
                                sight.seen = it.boundsInWindow().let { b -> b.width > 0f && b.height > 0f }
                                // Its whole box (also while partly scrolled off), whether any of it shows, and where it will rest.
                                val whole = androidx.compose.ui.geometry.Rect(it.positionInRoot(), androidx.compose.ui.geometry.Size(it.size.width.toFloat(), it.size.height.toFloat()))
                                onLit(Spot.Lit(whole, key, owed(it), it.boundsInRoot().let { b -> b.width > 0f && b.height > 0f }, moving, rowIndex.toString()), item)
                            }
                        },
                ) {
                if (row.kind == "continue") {
                    // A long press (held Select) opens the card's quick menu; Back gives focus back to the card.
                    val menu = rememberContinueMenu(entry, index) { sight.lit }
                    val playIt = { if (item.type == "movie" || item.type == "episode") play(item) else open(item) }
                    val image = item.artwork.thumb ?: item.artwork.backdrop ?: item.grandparent?.artwork?.backdrop ?: item.parent?.artwork?.backdrop
                    LandscapeCard(
                        title = Catalog.cardTitle(item),
                        subtitle = Catalog.cardSubtitle(item) ?: remaining(item),
                        image = Artwork.url(base, image, 500),
                        progress = Catalog.progress(item),
                        width = 200.dp,
                        logo = Artwork.url(base, item.artwork.logo ?: item.grandparent?.artwork?.logo, 342),
                        inside = Catalog.timeLeft(item),
                        caption = false,
                        onClick = playIt,
                        onLongClick = menu::show,
                        onFocused = { vm.focused(item, key) },
                        modifier = Modifier.rowCard(entry, index, item.id).restoreFocus(vm.focus, key).debugFocus { "card ${row.title} #$index ${Catalog.cardTitle(item)}" },
                    )
                    ContinueMenu(
                        menu, Catalog.cardTitle(item),
                        onPlay = playIt,
                        // The title's page: a show's for one of its episodes, landed on it.
                        onDetails = { open(item) },
                        onRemove = { vm.hideFromContinue(item) },
                        open = vm.quickMenuOpen,
                        watched = item.userState.completed,
                        onWatched = vm.markWatched?.let { mark -> { mark(item) } },
                    )
                } else {
                    PosterCard(
                        item = item,
                        base = base,
                        // 232 × 348 px posters; albums and artists square at 348 px (HomeFit).
                        width = kind.width,
                        onClick = { open(item) },
                        onFocused = { vm.focused(item, key) },
                        modifier = Modifier.rowCard(entry, index, item.id).restoreFocus(vm.focus, key).debugFocus { "card ${row.title} #$index ${Catalog.cardTitle(item)}" },
                    )
                }
                }
            }
        }
        }
        }
    }
}

/**
 * The rail's soft edges ([fadeEdges] in one offscreen layer): the top over [topHeight] once it has scrolled, the foot over
 * [bottomHeight] while there is more below. Whether each shows is read while drawing, so the rail never recomposes as it
 * scrolls.
 */
private fun Modifier.railEdges(state: androidx.compose.foundation.ScrollState, topHeight: androidx.compose.ui.unit.Dp, bottomHeight: androidx.compose.ui.unit.Dp): Modifier =
    this.then(Modifier.graphicsLayer { compositingStrategy = androidx.compose.ui.graphics.CompositingStrategy.Offscreen })
        .drawWithContent {
            drawContent()
            val black = Color.Black
            val clear = Color.Transparent
            if (state.canScrollBackward) {
                val h = topHeight.toPx()
                drawRect(
                    Brush.verticalGradient(0f to clear, 1f to black, startY = 0f, endY = h),
                    size = androidx.compose.ui.geometry.Size(size.width, h),
                    blendMode = androidx.compose.ui.graphics.BlendMode.DstIn,
                )
            }
            if (state.canScrollForward) {
                val h = bottomHeight.toPx()
                drawRect(
                    Brush.verticalGradient(0f to black, 1f to clear, startY = size.height - h, endY = size.height),
                    topLeft = Offset(0f, size.height - h),
                    size = androidx.compose.ui.geometry.Size(size.width, h),
                    blendMode = androidx.compose.ui.graphics.BlendMode.DstIn,
                )
            }
        }

/**
 * The rail's soft edges as [railEdges] draws them, but without a layer the size of the rail: the rows draw straight onto
 * the stage between the edges, and only the faded top and foot bands go through small layers of their own (each a strip
 * the width of the screen and the height of its fade). The same pixels; far less drawn off screen when the rail moves.
 * (Timing builds: the `railbands` switch, to compare with [railEdges].)
 */
private fun Modifier.railBands(state: androidx.compose.foundation.ScrollState, topHeight: androidx.compose.ui.unit.Dp, bottomHeight: androidx.compose.ui.unit.Dp): Modifier =
    this.drawWithContent {
        val top = if (state.canScrollBackward) topHeight.toPx() else 0f
        val foot = if (state.canScrollForward) bottomHeight.toPx() else 0f
        val black = Color.Black
        val clear = Color.Transparent
        clipRect(top = top, bottom = size.height - foot) { this@drawWithContent.drawContent() }
        val canvas = drawContext.canvas
        if (top > 0f) {
            canvas.saveLayer(androidx.compose.ui.geometry.Rect(0f, 0f, size.width, top), androidx.compose.ui.graphics.Paint())
            clipRect(bottom = top) { this@drawWithContent.drawContent() }
            drawRect(
                Brush.verticalGradient(0f to clear, 1f to black, startY = 0f, endY = top),
                size = androidx.compose.ui.geometry.Size(size.width, top),
                blendMode = androidx.compose.ui.graphics.BlendMode.DstIn,
            )
            canvas.restore()
        }
        if (foot > 0f) {
            val from = size.height - foot
            canvas.saveLayer(androidx.compose.ui.geometry.Rect(0f, from, size.width, size.height), androidx.compose.ui.graphics.Paint())
            clipRect(top = from) { this@drawWithContent.drawContent() }
            drawRect(
                Brush.verticalGradient(0f to black, 1f to clear, startY = from, endY = size.height),
                topLeft = Offset(0f, from),
                size = androidx.compose.ui.geometry.Size(size.width, foot),
                blendMode = androidx.compose.ui.graphics.BlendMode.DstIn,
            )
            canvas.restore()
        }
    }

private fun remaining(item: Item): String? {
    val duration = item.userState.durationSeconds ?: item.durationSeconds ?: return null
    val left = ((duration - item.userState.positionSeconds) / 60).toInt()
    return if (left > 0) "$left min left" else null
}

/** How long Home must be still (no key, the hero idle) before the tabs' grids are made ready. */
private const val TAB_AHEAD_STILL_MS = 2_500L

/** And before each of their posters is decoded. */
private const val TAB_POSTER_STILL_MS = 350L

/** Waits until Home shows its own tab, no key has come for [quietMs] and the hero is not changing title. */
private suspend fun awaitHomeStill(vm: HomeViewModel, work: HeroWork, quietMs: Long, onTop: () -> Boolean) {
    while (true) {
        val keys = com.snacks.player.tv.ui.KeyActivity.count
        kotlinx.coroutines.delay(quietMs)
        if (com.snacks.player.tv.ui.KeyActivity.count == keys && !work.busy() && vm.state.value.tab == Tab.Home && onTop()) return
    }
}

/**
 * The first screenful of each tab's grid posters, decoded ahead at the grid's own sizes (the request a grid card makes,
 * so the very same bitmap) and kept here, one screenful per tab; put in the image cache as the tab opens, so the grid's
 * first frame finds them there.
 */
internal object TabPosters {
    /** A screenful: the grid's first two lines of six. */
    private const val COUNT = 12
    private const val COLUMNS = 6

    private class Kept(val url: String, val value: coil.memory.MemoryCache.Value) {
        val key = coil.memory.MemoryCache.Key(url)
    }

    private val kept = HashMap<String, List<Kept>>()
    private val sized = HashMap<String, List<Int>>()

    /** Decodes the first posters of [items] (the grid of [type], [width] px wide), each once [still] lets it. */
    suspend fun prepare(
        context: android.content.Context,
        base: String,
        type: String,
        items: List<Item>,
        width: Int,
        density: androidx.compose.ui.unit.Density,
        still: suspend () -> Unit,
    ) {
        // LibraryGrid's geometry: six columns over 48 dp gutters, 10 dp apart; a card fills its column.
        val (gutter, gap) = with(density) { GRID_GUTTER.roundToPx() to GRID_GAP.roundToPx() }
        val columns = com.snacks.player.tv.ui.gridCells(width - 2 * gutter, COLUMNS, gap)
        // The same first posters as kept already (the page came back unchanged): nothing to decode again.
        val wanted = items.take(COUNT).map { com.snacks.player.tv.ui.posterUrl(base, it, GRID_CARD) }
        if (kept[type]?.map { it.url } == wanted.filterNotNull() && sized[type] == columns.toList()) return
        val loader = coil.Coil.imageLoader(context)
        val list = ArrayList<Kept>()
        for ((index, item) in items.take(COUNT).withIndex()) {
            val url = wanted[index] ?: continue
            val w = columns[index % COLUMNS]
            val h = if (com.snacks.player.tv.ui.isSquareCard(item)) w else Math.round(w / (2f / 3f))
            still()
            val quiet = HeroLogos.quiet
            if (w <= 0 || h <= 0) continue
            val request = coil.request.ImageRequest.Builder(context).data(url).size(w, h)
                .scale(coil.size.Scale.FILL).precision(coil.size.Precision.INEXACT)
                .memoryCachePolicy(coil.request.CachePolicy.DISABLED)
                .interceptorDispatcher(quiet).fetcherDispatcher(quiet).decoderDispatcher(quiet).transformationDispatcher(quiet)
                .build()
            val result = runCatching { loader.execute(request) }.getOrNull() as? coil.request.SuccessResult ?: continue
            val bitmap = (result.drawable as? android.graphics.drawable.BitmapDrawable)?.bitmap ?: continue
            val extras = buildMap<String, Any> {
                put("coil#is_sampled", result.isSampled)
                result.diskCacheKey?.let { put("coil#disk_cache_key", it) }
            }
            list += Kept(url, coil.memory.MemoryCache.Value(bitmap, extras))
        }
        kept[type] = list
        sized[type] = columns.toList()
    }

    /** Whether the first posters of [type] are kept. */
    fun has(type: String): Boolean = kept[type] != null

    /** The grid of [type] opens: its posters go into the image cache. */
    fun show(context: android.content.Context, type: String) {
        val cache = coil.Coil.imageLoader(context).memoryCache ?: return
        kept[type]?.forEach { cache[it.key] = it.value }
    }
}

/** Laid out as always, but placed (so drawn, and reachable by focus) only while [shown]. */
private fun Modifier.placedOnlyIf(shown: Boolean): Modifier = this.then(
    Modifier.layout { measurable, constraints ->
        val placeable = measurable.measure(constraints)
        layout(placeable.width, placeable.height) { if (shown) placeable.place(0, 0) }
    },
)

/** The grid type a tab page shows (Music's chosen section), or null on Home and My List. */
internal fun shownGridType(state: HomeViewModel.State): String? = when (state.tab) {
    Tab.Home, Tab.MyList -> null
    Tab.Music -> state.musicType
    else -> state.tab.type
}

/**
 * (Timing builds, `tabahead`:) the tabs' grids composed ahead: one movable composition per grid type, composed (and
 * measured, never placed) while its tab is not on screen, on its page fetched ahead; the tab's page then shows that very
 * composition, moved into place, instead of building its grid on the frame the tab opens.
 */
internal class AheadGrids(
    private val make: (String, androidx.compose.foundation.lazy.grid.LazyGridState) -> @Composable (List<Item>, Boolean) -> Unit,
) {
    private val grids = HashMap<String, @Composable (List<Item>, Boolean) -> Unit>()
    private val states = HashMap<String, androidx.compose.foundation.lazy.grid.LazyGridState>()
    private val composed = HashSet<String>()

    /** The grid types composed ahead (one more at each still moment). */
    val allowed = androidx.compose.runtime.mutableStateListOf<String>()

    fun types(): List<String> = HomeViewModel.TAB_AHEAD_TYPES + "artist"

    fun stateOf(type: String) = states.getOrPut(type) { com.snacks.player.tv.ui.nearGridState() }

    /** The grid of [type], composed ahead from now on. */
    fun of(type: String): @Composable (List<Item>, Boolean) -> Unit {
        composed += type
        return grids.getOrPut(type) { make(type, stateOf(type)) }
    }

    /** The grid of [type] if it was composed ahead (the page can take it), else null. */
    fun ready(type: String): (@Composable (List<Item>, Boolean) -> Unit)? = grids[type]?.takeIf { type in composed }
}

/** LibraryGrid's gutters, gap and the card width its posters are asked at. */
private val GRID_GUTTER = 48.dp
private val GRID_GAP = 10.dp
private val GRID_CARD = 140.dp

/** The grid's columns. */
private const val GRID_COLUMNS = 6

/** How long focus may take to follow a grid card a reload moved (its line brought on, then its restore). */
private const val GRID_FOLLOW_MS = 1000L

/** At most how many frames held keys wait, once focus is on the card a follow brought on, for the grid to come to rest. */
private const val GRID_SETTLE_FRAMES = 30

/** How long after a follow's own moment ([GRID_FOLLOW_MS]) its held keys are let through whatever happened. */
private const val KEYS_HELD_AFTER_MS = 600L

@Composable
@OptIn(ExperimentalFoundationApi::class)
private fun LibraryGrid(
    base: String?,
    state: HomeViewModel.State,
    vm: HomeViewModel,
    open: (Item) -> Unit,
    grid: androidx.compose.foundation.lazy.grid.LazyGridState = com.snacks.player.tv.ui.rememberNearGridState(),
    items: List<Item> = state.library,
    /** On screen (a grid composed ahead, `tabahead`, is not: it asks for no more items). */
    visible: Boolean = true,
) {
    LaunchedEffect(grid, items.size, visible) {
        if (!visible) return@LaunchedEffect
        snapshotChanges { grid.layoutInfo.visibleItemsInfo.lastOrNull()?.index ?: 0 }
            .distinctUntilChanged()
            .collect { last -> if (last >= items.size - 14) vm.loadMore() }
    }
    // Focus to come back to a card that the grid's kept scroll leaves off the screen (titles came ahead of it while a page
    // was open over the grid): the grid first brings that card's line on, below the line above it, so the card is there
    // for its restore (a card the grid has not composed is never asked for, and focus fell to the bar). Only as Home comes
    // back from a page, before any key is pressed (never while browsing: a page of the grid appended mid-scroll), or as
    // focus follows a card a reload moved (HomeViewModel.followInGrid).
    val kept = com.snacks.player.tv.ui.LocalKeptFocus.current
    LaunchedEffect(grid, items, visible, vm.jumps.intValue) {
        if (!visible) return@LaunchedEffect
        val following = vm.gridFollowing
        if (following) {
            // (A follow is over within a moment, reached or not.)
            launch { delay(GRID_FOLLOW_MS); vm.followEnded() }
            // While focus is on its way to the card (its old place gone, the new one perhaps off the screen yet), focus coming
            // into the screen waits for it instead of falling to the bar, and keys meanwhile are held (HeldKeys, from the
            // moment the follow was armed: HomeViewModel.holdKeys): pressed within those frames, they were meant for the
            // card, and act once focus is on it and the grid is still (or, the follow given up, from wherever focus is), as
            // slow presses would, each once the grid is still again. None is dropped.
            launch {
                kept?.hold = true
                try {
                    while (vm.gridFollowing && vm.focus.pending) androidx.compose.runtime.withFrameNanos { }
                    // The grid at rest, the card's neighbours laid out: a key then finds the card below it, not the first
                    // card of a line not laid out yet. (A few frames at most.)
                    if (vm.keysHeld) com.snacks.player.tv.ui.HeldKeys.ready = { !grid.isScrollInProgress }
                    var frames = 0
                    do androidx.compose.runtime.withFrameNanos { } while (grid.isScrollInProgress && frames++ < GRID_SETTLE_FRAMES)
                } finally {
                    kept?.hold = false
                    // (Asked again with the card still on its way, the grid's answer changing again: held on, for the next.)
                    if (!vm.gridFollowing || !vm.focus.pending) vm.releaseKeys()
                }
            }
        }
        val returnKeys = vm.returnKeys
        if (!following && (returnKeys == null || com.snacks.player.tv.ui.KeyActivity.count != returnKeys)) return@LaunchedEffect
        val key = vm.focus.key?.takeIf { vm.focus.pending && it.startsWith("grid:") } ?: return@LaunchedEffect
        val index = items.indexOfFirst { HomeViewModel.gridKey(it) == key }.takeIf { it >= 0 } ?: return@LaunchedEffect
        snapshotChanges { grid.layoutInfo.visibleItemsInfo.isNotEmpty() }.first { it }
        if ((!following && com.snacks.player.tv.ui.KeyActivity.count != returnKeys) || !vm.focus.pending) return@LaunchedEffect
        val layout = grid.layoutInfo
        val card = layout.visibleItemsInfo.firstOrNull { it.index == index }
        if (card == null || card.offset.y < layout.viewportStartOffset || card.offset.y + card.size.height > layout.viewportEndOffset) {
            grid.requestScrollToItem(maxOf(0, index - index % GRID_COLUMNS - GRID_COLUMNS))
        }
    }
    if (items.isEmpty()) {
        Box(Modifier.fillMaxSize()) {
            if (state.libraryLoading) Spinner(Modifier.align(Alignment.Center), delayMs = com.snacks.player.tv.ui.SPINNER_DELAY_MS)
            else Text("Nothing here yet.", Modifier.align(Alignment.Center), color = Palette.Text2)
        }
        return
    }
    // Up and Down move one line a press, in the same column, however fast they come (GridMoves); Down past the titles
    // loaded waits for the next page.
    val moveScope = androidx.compose.runtime.rememberCoroutineScope()
    val moves = remember(grid) { com.snacks.player.tv.ui.GridMoves(grid, moveScope) }
    val lines = remember(items.size) { com.snacks.player.tv.ui.GridLines.even(items.size, GRID_COLUMNS) }
    androidx.compose.runtime.SideEffect {
        moves.lines = lines
        moves.active = visible
        moves.indexOf = { id, hint -> if (items.getOrNull(hint)?.id == id) hint else items.indexOfFirst { it.id == id }.takeIf { it >= 0 } }
        moves.more = { vm.state.value.let { it.library.size < it.libraryTotal } }
        moves.askMore = { vm.loadMore() }
        moves.asking = { vm.state.value.libraryLoading }
        moves.loaded = { vm.state.value.library.size }
        moves.failed = { vm.state.value.error != null }
        moves.cardsNow = { vm.state.value.library }
        moves.firstKey = { items.firstOrNull()?.id }
    }
    // The current line settles below the grid's feathered top edge, with the line above peeking into the feather.
    CompositionLocalProvider(LocalBringIntoViewSpec provides rememberPivotSpec(40.dp)) {
    // The desktop's grid (TV): 6 columns over the 96 px gutter with a 23 px gap, posters with their title and year under
    // them; the grid's other posters recede while one is current.
    com.snacks.player.tv.ui.FocusGroup { group ->
    LazyVerticalGrid(
        columns = GridCells.Fixed(GRID_COLUMNS),
        state = grid,
        contentPadding = PaddingValues(start = GRID_GUTTER, end = GRID_GUTTER, top = 16.dp, bottom = 300.dp),
        // Six columns with a real 10 dp gap; a card rests at ×.94 of its cell and grows to the cell when current.
        horizontalArrangement = Arrangement.spacedBy(GRID_GAP),
        verticalArrangement = Arrangement.spacedBy(18.dp),
        // (Its name for the tests, whose walks hold its far edge: nothing drawn changes.)
        modifier = Modifier.fillMaxSize().then(group).testTag("library-grid")
            .onFocusChanged {
                if (visible) {
                    vm.gridHasFocus = it.hasFocus
                    if (!it.hasFocus) vm.gridLeft()
                }
                moves.inGrid = visible && it.hasFocus
            }
            .onPreviewKeyEvent { moves.key(it) }
            .fadeEdges(grid.canScrollBackward, grid.canScrollForward, topHeight = 24.dp, bottomHeight = 32.dp),
    ) {
        itemsIndexed(items, key = { index, item -> "$index:${item.id}" }) { index, item ->
            val key = HomeViewModel.gridKey(item)
            // (A jump landed on a card already built: it looks again whether focus is its own.)
            vm.jumps.intValue
            // (Timing builds, `gridrequesters`: a requester, an effect and a focus callback per card again, to compare.)
            val requester = if (com.snacks.player.tv.PerfSwitches.gridRequesters) remember { androidx.compose.ui.focus.FocusRequester() } else null
            if (requester != null) DisposableEffect(index, requester) {
                val ask = { requester.requestFocusIfAttached() }
                moves.attach(index, ask)
                onDispose { moves.detach(index, ask) }
            }
            Column(if (requester != null) Modifier.onFocusChanged { moves.focus(index, item.id, it.hasFocus) } else Modifier.gridCard(moves, index, item.id)) {
                PosterCard(
                    item = item,
                    base = base,
                    width = GRID_CARD,
                    onClick = { open(item) },
                    onFocused = {
                        if (visible) vm.gridFocused(index)
                        vm.focused(item, key)
                    },
                    modifier = Modifier.fillMaxWidth().then(if (requester != null) Modifier.focusHandle(requester) else Modifier)
                        .restoreFocus(vm.focus, key).debugFocus { "card ${Catalog.cardTitle(item)}" },
                )
                Spacer(Modifier.height(10.dp))
                CardCaption(Catalog.cardTitle(item), Catalog.gridSubtitle(item))
            }
        }
    }
    }
    }
}

/**
 * A grid card's caption: the title and its meta, set on the resting poster's edges (the card rests at ×.94 of its cell)
 * and ellipsized within them, so neighbouring captions never run together.
 */
@Composable
internal fun CardCaption(title: String, meta: String?) {
    androidx.compose.foundation.layout.BoxWithConstraints(Modifier.fillMaxWidth()) {
        val inset = maxWidth * 0.03f
        Column(Modifier.padding(horizontal = inset)) {
            CutText(title, style = MaterialTheme.typography.titleSmall, color = Palette.Text, maxLines = 1)
            meta?.let { CutText(it, style = MaterialTheme.typography.labelMedium, color = Palette.Text3, maxLines = 1) }
        }
    }
}
