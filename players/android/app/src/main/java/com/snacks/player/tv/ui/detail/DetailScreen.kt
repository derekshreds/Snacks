package com.snacks.player.tv.ui.detail

import com.snacks.player.tv.ui.CutText
import com.snacks.player.tv.ui.rowTrailing
import androidx.compose.foundation.interaction.collectIsFocusedAsState
import com.snacks.player.tv.ui.surfaceFocus
import com.snacks.player.tv.ui.pressGuard
import com.snacks.player.tv.ui.focusHandle
import com.snacks.player.tv.ui.orDefault
import com.snacks.player.tv.ui.requestFocusIfAttached
import com.snacks.player.tv.ui.fadeTopEdge
import androidx.compose.foundation.border
import androidx.compose.ui.focus.focusRequester
import androidx.compose.foundation.focusGroup
import androidx.compose.ui.focus.focusRestorer
import androidx.compose.ui.focus.focusProperties
import androidx.compose.foundation.layout.widthIn
import androidx.compose.foundation.layout.heightIn
import androidx.compose.ui.layout.layout
import androidx.compose.ui.layout.onGloballyPositioned
import androidx.compose.ui.layout.positionInRoot
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.graphics.toArgb
import androidx.compose.ui.graphics.graphicsLayer
import androidx.compose.ui.graphics.Brush
import androidx.compose.ui.draw.drawWithContent
import androidx.compose.ui.draw.drawBehind
import androidx.compose.foundation.focusable
import com.snacks.player.tv.ui.debugFocus
import com.snacks.player.tv.ui.buttonRow
import androidx.compose.foundation.background
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.PaddingValues
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.LazyRow
import androidx.compose.foundation.lazy.items
import androidx.compose.foundation.lazy.itemsIndexed
import androidx.compose.foundation.lazy.rememberLazyListState
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.runtime.Composable
import androidx.compose.runtime.DisposableEffect
import androidx.compose.runtime.collectAsState
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.focus.onFocusChanged
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.layout.ContentScale
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import androidx.compose.foundation.layout.size
import androidx.compose.ui.draw.clip
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.unit.em
import com.snacks.player.tv.ui.Type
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
import com.snacks.player.tv.api.ApiException
import com.snacks.player.tv.api.Item
import com.snacks.player.tv.data.Artwork
import com.snacks.player.tv.data.Catalog
import com.snacks.player.tv.data.Credits
import com.snacks.player.tv.ui.ErrorText
import com.snacks.player.tv.ui.initialFocus
import com.snacks.player.tv.ui.FocusMemory
import com.snacks.player.tv.ui.LandscapeCard
import com.snacks.player.tv.ui.Navigator
import com.snacks.player.tv.ui.Palette
import com.snacks.player.tv.ui.PillButton
import com.snacks.player.tv.ui.PlayGlyph
import com.snacks.player.tv.ui.PlayRequest
import com.snacks.player.tv.ui.ProgressLine
import com.snacks.player.tv.ui.Screen
import com.snacks.player.tv.ui.FocusSurface
import com.snacks.player.tv.ui.Spinner
import com.snacks.player.tv.ui.restoreFocus
import com.snacks.player.tv.ui.returnFocus
import com.snacks.player.tv.ui.keptFocus
import kotlinx.coroutines.Job
import kotlinx.coroutines.flow.first
import androidx.compose.foundation.gestures.scrollBy
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.flow.update
import kotlinx.coroutines.launch
import com.snacks.player.tv.ui.scaledFill
import com.snacks.player.tv.ui.withText

class DetailViewModel(
    private val graph: AppGraph,
    private val itemId: Int,
    /** A show's page opened for one of its episodes: that episode's season shows, focus starts on its row. */
    private val landOn: com.snacks.player.tv.ui.EpisodeLanding? = null,
) : ViewModel(), DetailActions {

    data class State(
        val loading: Boolean = true,
        val item: Item? = null,
        val seasonId: Int? = null,
        val episodes: List<Item> = emptyList(),
        val episodesLoading: Boolean = false,
        val error: String? = null,
    )

    private val _state = MutableStateFlow(State())
    val state: StateFlow<State> = _state.asStateFlow()
    override val focus = FocusMemory().apply { key = landOn?.let { "episode:${it.episodeId}" } ?: PRIMARY }
    private var seasonJob: Job? = null

    init {
        load()
        // A playback ended (or a page above changed a title): the page asks again, its episodes' progress with it.
        viewModelScope.launch(com.snacks.player.tv.LaunchFailures.handler) {
            var seen = graph.stateChanges.version.value
            graph.stateChanges.version.collect { version ->
                if (version != seen) {
                    seen = version
                    if (_state.value.item != null) load()
                }
            }
        }
    }

    fun load() {
        viewModelScope.launch(com.snacks.player.tv.LaunchFailures.handler) {
            _state.update { it.copy(loading = it.item == null, error = null) }
            try {
                val item = graph.media.item(itemId)
                _state.update { it.copy(loading = false, item = item) }
                when (item.type) {
                    "show" -> {
                        val wanted = item.nextEpisode?.parentIndex
                        val shown = _state.value.seasonId
                        // (Opened for an episode: its season, by its number, else by the season's id.)
                        val landing = landOn?.takeIf { shown == null }
                        val landed = landing?.seasonIndex?.let { number -> item.seasons.firstOrNull { it.index == number } }
                            ?: landing?.seasonId?.let { id -> item.seasons.firstOrNull { it.id == id } }
                        val season = landed ?: item.seasons.firstOrNull { it.index == wanted } ?: item.seasons.firstOrNull { (it.index ?: 0) > 0 } ?: item.seasons.firstOrNull()
                        if (shown == null) season?.let { selectSeason(it.id) } else refreshSeason(shown)
                    }
                    "season" -> _state.update { it.copy(seasonId = item.id, episodes = item.episodes) }
                }
            } catch (error: ApiException) {
                _state.update { it.copy(loading = false, error = error.message) }
            }
        }
    }

    override fun selectSeason(id: Int) {
        if (id == _state.value.seasonId && _state.value.episodes.isNotEmpty()) return
        seasonJob?.cancel()
        _state.update { it.copy(seasonId = id, episodesLoading = true) }
        seasonJob = viewModelScope.launch(com.snacks.player.tv.LaunchFailures.handler) {
            try {
                val season = graph.media.item(id)
                _state.update { it.copy(episodes = season.episodes, episodesLoading = false) }
            } catch (error: ApiException) {
                _state.update { it.copy(episodesLoading = false, error = error.message) }
            }
        }
    }

    /** The season on screen asked again (its episodes' progress after a playback); its rows stay until the answer is in. */
    private fun refreshSeason(id: Int) {
        if (_state.value.episodes.isEmpty()) {
            selectSeason(id)
            return
        }
        seasonJob?.cancel()
        seasonJob = viewModelScope.launch(com.snacks.player.tv.LaunchFailures.handler) {
            // It may stand in for a season switch's own asking (cancelled here): its loading ends with this answer.
            try {
                val season = graph.media.item(id)
                _state.update { if (it.seasonId == id) it.copy(episodes = season.episodes, episodesLoading = false) else it }
            } catch (error: ApiException) {
                // The rows as they are stay.
                _state.update { if (it.seasonId == id) it.copy(episodesLoading = false) else it }
            }
        }
    }

    /**
     * My List on the server (`PUT /items/{id}/state { inMyList }`); the title shows what the server answered. Presses go in
     * turn (StateWrites): fast presses end as their count says. A failed one: the page asks the server again.
     */
    override fun toggleMyList() {
        val item = _state.value.item ?: return
        graph.stateWrites.toggle("mylist:${item.id}", item.userState.inMyList, { wanted ->
            val change = graph.media.setInMyList(item.id, wanted)
            val stored = change.changed.firstOrNull { it.id == item.id }?.userState?.inMyList ?: wanted
            _state.update { current -> current.copy(item = current.item?.copy(userState = current.item.userState.copy(inMyList = stored))) }
            // The screens under this one (My List, Home's stage) show it too.
            graph.stateChanges.note(change.changed.takeIf { changed -> changed.any { it.id == item.id } } ?: listOf(com.snacks.player.tv.api.ChangedState(item.id, item.userState.copy(inMyList = stored))))
        }, ::showServerState)
    }

    /** A write that failed: its message, and the page as the server has it now. */
    private fun showServerState(error: ApiException) {
        _state.update { it.copy(error = error.message) }
        load()
    }

    /** More → Remove from Continue watching (`DELETE /me/continue/{id}`), then a reload. */
    override fun removeFromContinue() {
        val item = _state.value.item ?: return
        viewModelScope.launch(com.snacks.player.tv.LaunchFailures.handler) {
            try {
                graph.stateChanges.note(graph.media.hideFromContinue(item.id).changed)
                load()
            } catch (error: ApiException) {
                _state.update { it.copy(error = error.message) }
            }
        }
    }

    /** More → Play from the first episode: the first season's first episode, from its start. */
    override fun playFirstEpisode(seasonId: Int, onPlay: (PlayRequest) -> Unit) {
        val show = _state.value.item ?: return
        viewModelScope.launch(com.snacks.player.tv.LaunchFailures.handler) {
            try {
                val episode = graph.media.item(seasonId).episodes.firstOrNull() ?: return@launch
                val code = Catalog.episodeCode(episode.parentIndex, episode.index)
                onPlay(PlayRequest(episode.id, show.title, listOfNotNull(code, episode.title).joinToString(" · "), startSeconds = 0.0))
            } catch (error: ApiException) {
                _state.update { it.copy(error = error.message) }
            }
        }
    }

    /** ✓ on the title (movie or whole show) or "Mark season watched": `POST|DELETE /items/{id}/watched`, then a reload. */
    override fun setWatched(id: Int, watched: Boolean) {
        viewModelScope.launch(com.snacks.player.tv.LaunchFailures.handler) {
            try {
                sendWatched(id, watched)
            } catch (error: ApiException) {
                _state.update { it.copy(error = error.message) }
            }
        }
    }

    /**
     * The ✓ pressed: in turn with the other presses (StateWrites), as toggleMyList. What it shows is read from the page
     * now, as My List's is (the press's own [shown] is its frame's: a server answer may have come in since).
     */
    override fun toggleWatched(id: Int, shown: Boolean) {
        graph.stateWrites.toggle("watched:$id", watchedNow(id) ?: shown, { wanted -> sendWatched(id, wanted) }, ::showServerState)
    }

    /**
     * An episode's Mark as watched or unwatched (its row's quick menu): in turn with the other presses (StateWrites), as
     * the title's ✓. The server's answer changes the row in place (its check, its progress), the show's and its seasons'
     * counts with it; the season's rows stay on the page (focus, scroll and the season shown as they were) while the page
     * is asked again.
     */
    override fun toggleEpisodeWatched(id: Int, shown: Boolean) {
        val now = _state.value.episodes.firstOrNull { it.id == id }?.userState?.completed
        graph.stateWrites.toggle("watched:$id", now ?: shown, { wanted ->
            val change = graph.media.setWatched(id, wanted)
            val changed = change.changed
            _state.update { current ->
                // Each title by its own id, as the server answered (the episodes sharing its file come with it).
                fun latest(of: Item) = changed.firstOrNull { it.id == of.id }?.userState
                val episodes = current.episodes.map { episode ->
                    latest(episode)?.let { state -> episode.copy(userState = episode.userState.copy(completed = state.completed, positionSeconds = state.positionSeconds)) } ?: episode
                }
                // The show's next episode as the server now has it (its header's line; null: caught up), when the answer says.
                val sent = change.nextEpisode !== com.snacks.player.tv.api.StateChange.NEXT_NOT_SENT
                val item = current.item?.let { shown ->
                    shown.copy(
                        userState = latest(shown) ?: shown.userState,
                        seasons = shown.seasons.map { season -> season.copy(userState = latest(season) ?: season.userState) },
                        nextEpisode = if (shown.type == "show" && sent) change.nextEpisode else shown.nextEpisode,
                    )
                }
                current.copy(item = item, episodes = episodes)
            }
            // (The screens under this one follow; this page is asked again, its rows kept until the answer is in.)
            graph.stateChanges.note(changed)
        }, ::showServerState)
    }

    /** Whether the title or season [id] shows as watched on the page now (null: not on it). */
    private fun watchedNow(id: Int): Boolean? {
        val item = _state.value.item ?: return null
        val state = if (id == item.id) item.userState else item.seasons.firstOrNull { it.id == id }?.userState ?: return null
        return state.completed || (state.leafCount != null && state.leafCount == state.watchedLeafCount)
    }

    private suspend fun sendWatched(id: Int, watched: Boolean) {
        val changed = graph.media.setWatched(id, watched).changed
        // The server's answer shows at once, as My List's does (before the page is asked again): the next press works from it.
        _state.update { current ->
            val item = current.item ?: return@update current
            fun latest(of: Item) = changed.firstOrNull { it.id == of.id }?.userState ?: of.userState
            current.copy(item = item.copy(userState = latest(item), seasons = item.seasons.map { season -> season.copy(userState = latest(season)) }))
        }
        graph.stateChanges.note(changed)
        val season = _state.value.seasonId
        _state.update { it.copy(episodes = if (season != null) emptyList() else it.episodes) }
        load()
    }

    companion object {
        const val PRIMARY = "primary"
    }
}

/** What a title page's sections ask of the page: where focus returns to and the title's actions. */
interface DetailActions {
    val focus: FocusMemory
    fun selectSeason(id: Int)
    fun toggleMyList()
    fun removeFromContinue()
    fun playFirstEpisode(seasonId: Int, onPlay: (PlayRequest) -> Unit)
    fun setWatched(id: Int, watched: Boolean)

    /** The ✓ of the title or a season pressed while it shows [shown] (watched or not). */
    fun toggleWatched(id: Int, shown: Boolean) = setWatched(id, !shown)

    /** An episode row's Mark as watched (or unwatched) chosen while the row shows [shown]: the row changes in place. */
    fun toggleEpisodeWatched(id: Int, shown: Boolean) = Unit
}

/**
 * A round icon button of the title's action row (detail.css:243-268, TV btn-lg: 68 px, resting at 64): the icon only; the
 * current one names itself in a caption 10 px under it. [label] also names it in the debug focus file.
 */
@Composable
private fun IconAction(label: String, icon: String, hint: String, onClick: () -> Unit, on: Boolean = false, modifier: Modifier = Modifier, showHint: Boolean = true) {
    val focusedState = remember { mutableStateOf(false) }
    var focused by focusedState
    val context = androidx.compose.ui.platform.LocalContext.current
    // The round button scales itself inside its surface (the same tween, read in its layer): no recomposition per frame.
    val rest = if (com.snacks.player.tv.ui.LocalReduceMotion.current) 1f else 0.94f
    val ownScale = rest != 1f
    val interactions = remember { androidx.compose.foundation.interaction.MutableInteractionSource() }
    val scaled = com.snacks.player.tv.ui.rememberSurfaceScale(ownScale, rest, 1f, focusedState, interactions)
    val circle = androidx.compose.foundation.shape.CircleShape
    Box(modifier, contentAlignment = Alignment.TopCenter) {
        androidx.tv.material3.Surface(
            onClick = onClick,
            modifier = Modifier.size(34.dp).surfaceFocus(interactions, onClick) {
                if (it.isFocused != focused) com.snacks.player.tv.ui.DebugFocus.mark(context, label, it.isFocused)
                if (it.isFocused) com.snacks.player.tv.ui.FocusLook.current = "button"
                focused = it.isFocused
            },
            shape = androidx.tv.material3.ClickableSurfaceDefaults.shape(shape = circle),
            colors = androidx.tv.material3.ClickableSurfaceDefaults.colors(
                containerColor = if (ownScale) Color.Transparent else Palette.PlatterRest,
                focusedContainerColor = if (ownScale) Color.Transparent else Palette.Platter,
                pressedContainerColor = if (ownScale) Color.Transparent else Palette.Platter,
            ),
            scale = if (ownScale) androidx.tv.material3.ClickableSurfaceDefaults.scale(scale = 1f, focusedScale = 1f, pressedScale = 1f)
            else androidx.tv.material3.ClickableSurfaceDefaults.scale(scale = rest, focusedScale = 1f),
            interactionSource = interactions,
        ) {
            val fill = if (!ownScale) Modifier else Modifier.scaledFill(scaled, circle, focusedState) { isFocused, isPressed -> if (isFocused || isPressed) Palette.Platter else Palette.PlatterRest }
            Box(Modifier.fillMaxSize().then(fill), contentAlignment = Alignment.Center) {
                // Listed / watched: the accent (accent-strong; accent-deep on the white platter).
                val ink = when {
                    on && focused -> Palette.AccentDeep
                    on -> Color(0xFFA593FF)
                    focused -> Palette.OnPlatter
                    else -> Palette.Text
                }
                com.snacks.player.tv.ui.SnacksIcon(icon, ink, 14.dp, knockout = if (focused) Palette.Platter else Palette.Canvas)
            }
        }
        // (Not while its menu is open: the menu hangs just below the button, and nothing shows from behind it.)
        if (focused && showHint) {
            CutText(
                hint,
                modifier = Modifier.layout { measurable, _ ->
                    val placeable = measurable.measure(androidx.compose.ui.unit.Constraints())
                    layout(0, 0) { placeable.place(-placeable.width / 2 + 17.dp.roundToPx(), 39.dp.roundToPx()) }
                },
                style = Type.InfoSmall.copy(fontWeight = FontWeight.SemiBold),
                color = Palette.Text2,
                maxLines = 1,
            )
        }
    }
}

@Composable
fun DetailScreen(graph: AppGraph, navigator: Navigator, itemId: Int, landOn: com.snacks.player.tv.ui.EpisodeLanding? = null) {
    val vm = viewModel { DetailViewModel(graph, itemId, landOn) }
    val state by vm.state.collectAsState()
    val base by remember { mutableStateOf(graph.auth.serverBase) }
    val opener = com.snacks.player.tv.ui.LocalOpener.current

    DisposableEffect(Unit) {
        // Back from a page a card opened (a person, another title): focus goes back to that card (returnFocus), not to the
        // title's buttons. Back to a control of the bar (the avatar, the "Now playing" pill): there, the page built again
        // or not (its own first focus, the title's first button, stands down).
        if (com.snacks.player.tv.ui.returningToBar(opener, graph)) vm.focus.used()
        else if (opener?.returning != true) vm.focus.arm()
        // Back from playback: the resume point moved.
        if (vm.state.value.item != null) vm.load()
        onDispose { }
    }
    // (Timing builds, `keepback`:) the page kept composed under the one above: each time it shows again, the resume
    // point may have moved (its focus comes back by itself).
    val shows = com.snacks.player.tv.ui.LocalShowCount.current.value
    LaunchedEffect(shows) { if (shows > 0 && vm.state.value.item != null) vm.load() }

    val item = state.item
    // Its sections are composed ahead while the page is still (rememberPageListState): a move never builds one.
    val list = com.snacks.player.tv.ui.rememberPageListState()
    // Down from the top bar: back to the title's buttons, at the one that was current.
    val pageTop = remember { androidx.compose.ui.focus.FocusRequester() }
    // Trailer asks first (TrailerDialog), over the whole page and its top bar.
    val trailerAsk = remember { TrailerAsk() }
    androidx.compose.runtime.CompositionLocalProvider(LocalTrailerAsk provides trailerAsk) {
    Box(Modifier.fillMaxSize()) {
        if (item != null && item.type != "album" && item.type != "artist") DetailAmbient(item)
        when {
            state.loading -> Spinner(Modifier.align(Alignment.Center))
            item == null -> Column(Modifier.align(Alignment.Center), horizontalAlignment = Alignment.CenterHorizontally) {
                ErrorText(state.error ?: "This title isn't available.")
                Spacer(Modifier.height(12.dp))
                // Focus on Back (as on an empty person page): nothing else here takes it, and it fell to the top bar.
                PillButton("Back", onClick = { navigator.pop() }, primary = true, modifier = Modifier.initialFocus(true))
            }
            item.type == "album" -> com.snacks.player.tv.ui.music.AlbumBody(graph, navigator, item, list, pageTop)
            item.type == "artist" -> com.snacks.player.tv.ui.music.ArtistBody(graph, navigator, item, list, pageTop)
            else -> DetailBody(
                base, item, state, vm, list, pageTop,
                play = { request -> navigator.push(Screen.Player(request)) },
                onPerson = { personId ->
                    com.snacks.player.tv.ui.person.PersonPrefetch.start(graph, personId)
                    navigator.push(Screen.Person(personId))
                },
                onOpen = { related -> navigator.push(Screen.Detail(related.id)) },
            )
        }
        // The top bar over every title page: transparent over the hero, solid once the page has scrolled.
        val scrolled by remember { androidx.compose.runtime.derivedStateOf { list.firstVisibleItemIndex > 0 || list.firstVisibleItemScrollOffset > 0 } }
        com.snacks.player.tv.ui.PageTopBar(
            graph, navigator, com.snacks.player.tv.ui.tabFor(item?.type), solid = false,
            down = pageTop.takeIf { item != null && (item.type != "artist" || item.topTracks.isNotEmpty()) },
            scrolledAway = scrolled,
        )
        TrailerDialog(trailerAsk)
    }
    }
}

/** The Trailer's question: the trailer asked for (while the question shows), and the Trailer button to come back to. */
internal class TrailerAsk {
    var intent by mutableStateOf<android.content.Intent?>(null)
    val button = androidx.compose.ui.focus.FocusRequester()
    var buttonFocused = false
}

internal val LocalTrailerAsk = androidx.compose.runtime.staticCompositionLocalOf<TrailerAsk?> { null }

/**
 * "Watch the trailer on YouTube?" before anything leaves the app: the Exit dialog's panel, Cancel first and current (both
 * buttons leave the app's page, so a press by mistake stays), Back is Cancel. Only Open YouTube starts the trailer, through
 * LeaveApp (refused in any test run). Cancel and Back give focus back to the Trailer button.
 */
@Composable
private fun TrailerDialog(ask: TrailerAsk) {
    val context = androidx.compose.ui.platform.LocalContext.current
    val scope = androidx.compose.runtime.rememberCoroutineScope()
    fun close() {
        ask.intent = null
        scope.launch(com.snacks.player.tv.LaunchFailures.handler) {
            repeat(12) {
                kotlinx.coroutines.delay(40)
                if (ask.buttonFocused) return@launch
                ask.button.requestFocusIfAttached()
            }
        }
    }
    com.snacks.player.tv.ui.ConfirmDialog(
        visible = ask.intent != null,
        title = "Watch the trailer on YouTube?",
        body = "This opens the YouTube app. Press Back to return to Snacks.",
        confirm = "Open YouTube",
        onConfirm = {
            val intent = ask.intent
            close()
            // Leaving the app goes through LeaveApp only: refused (a toast) in any test run.
            if (intent != null) com.snacks.player.tv.LeaveApp.start(context, intent, "Trailer opens YouTube (off in test runs)")
        },
        onCancel = ::close,
        tag = "trailer",
    )
}

/**
 * The title page's light (detail.css:20-31): the title's ambient colour pooled at the left, its accent faint at the top
 * right, over a fall from the ambient colour (42 % into the canvas) to the canvas.
 */
@Composable
private fun DetailAmbient(item: Item) {
    val colors = item.artwork.colors ?: item.show?.artwork?.colors ?: item.grandparent?.artwork?.colors
    val ambient = com.snacks.player.tv.ui.parseColor(colors?.background) ?: Color(0xFF1A1D2A)
    val accent = com.snacks.player.tv.ui.parseColor(colors?.accent) ?: Palette.Accent
    val top = remember(ambient) { Color(com.snacks.player.tv.data.Hue.mix(ambient.toArgb().toLong() and 0xFFFFFFFFL, 0xFF07080CL, 0.42)) }
    Box(
        Modifier.fillMaxSize().graphicsLayer { compositingStrategy = androidx.compose.ui.graphics.CompositingStrategy.Offscreen }.drawBehind {
            // The page's own height on the desktop is about 1.9 screens; this layer is the first screen of it.
            val h = size.height * 1.9f
            drawRect(Brush.verticalGradient(0f to top, 1f to Palette.Canvas, endY = h))
            fun pool(color: Color, x: Float, y: Float, rx: Float, ry: Float, stop: Float) {
                val center = androidx.compose.ui.geometry.Offset(size.width * x, h * y)
                drawContext.transform.scale(1f, (ry * h) / (rx * size.width), center)
                drawRect(Brush.radialGradient(0f to color, stop to Color.Transparent, center = center, radius = rx * size.width), topLeft = androidx.compose.ui.geometry.Offset(0f, -h), size = androidx.compose.ui.geometry.Size(size.width, h * 3))
                drawContext.transform.scale(1f, (rx * size.width) / (ry * h), center)
            }
            pool(ambient.copy(alpha = 0.72f), 0.12f, 0.46f, 0.70f, 0.55f, 0.72f)
            pool(accent.copy(alpha = 0.16f), 0.88f, 0.08f, 0.55f, 0.40f, 0.70f)
        },
    )
}

@Composable
internal fun DetailBody(
    base: String?,
    item: Item,
    state: DetailViewModel.State,
    vm: DetailActions,
    list: androidx.compose.foundation.lazy.LazyListState,
    pageTop: androidx.compose.ui.focus.FocusRequester,
    play: (PlayRequest) -> Unit,
    onPerson: (Int) -> Unit,
    onOpen: (Item) -> Unit,
) {
    val people = remember(item) { Credits.castAndCrew(item.cast, item.crew) }
    val scroll = com.snacks.player.tv.ui.rememberPageScroll(list)
    val heroHold = remember(list) { HeroHold(list) }
    LaunchedEffect(heroHold) {
        androidx.compose.runtime.snapshotFlow { list.isScrollInProgress }.collect { moving -> if (!moving) heroHold.settle() }
    }
    LaunchedEffect(heroHold) {
        androidx.compose.runtime.snapshotFlow { heroHold.shift != 0f }.collect { held ->
            if (held) {
                repeat(HeroHold.MAX_FRAMES) { androidx.compose.runtime.withFrameNanos { } }
                heroHold.settle()
            }
        }
    }
    // Up from the first episode goes to the selected season's tab (never to "Mark season watched" beside the tabs).
    val seasonTab = remember { SeasonTab() }
    // The episode numbers' column, for the season shown (wider only where its widest number does not fit as designed).
    val numberWidth = episodeNumberWidth(state.episodes)
    // A show's page opened for one of its episodes: once its season's rows are in, that row, if it is off the screen, is
    // scrolled on (to the top of the page's band, under the bar), so it is composed and focus lands on it.
    val landKey = vm.focus.key?.takeIf { vm.focus.pending && it.startsWith("episode:") }
    val landAt = landKey?.let { key -> state.episodes.indexOfFirst { "episode:${it.id}" == key } }?.takeIf { it >= 0 }
    if (landKey != null && landAt != null && (item.type == "show" || item.type == "season")) {
        // (The list's items: the header, the season tabs, the count, then a row per episode.)
        val rowItem = 1 + (if (item.type == "show" && item.seasons.isNotEmpty()) 1 else 0) + 1 + landAt
        val bandTop = with(androidx.compose.ui.platform.LocalDensity.current) { (49.dp + 12.dp).toPx() }
        LaunchedEffect(landKey, rowItem) {
            androidx.compose.runtime.snapshotFlow { list.layoutInfo.totalItemsCount }.first { it > rowItem }
            if (list.layoutInfo.visibleItemsInfo.none { it.index == rowItem }) {
                list.scrollToItem(rowItem)
                list.scrollBy(-bandTop)
            }
        }
    }
    com.snacks.player.tv.ui.PageList {
    // The page scrolls under a soft top edge; the hero's picture and everything else stay where they are (nothing is
    // hidden at rest), and the picture fades into the page's light at its own foot.
    // The page's last section (Down and Right there go nowhere), named for the tests that check it; nothing drawn changes.
    val listsEpisodes = (item.type == "show" || item.type == "season") && !(state.episodesLoading && state.episodes.isEmpty())
    val last = when {
        (item.type == "movie" || item.type == "show") && hasAbout(item) -> "about"
        item.related.isNotEmpty() -> "related"
        people.isNotEmpty() -> "cast"
        listsEpisodes && state.episodes.isNotEmpty() -> "episode-row:${state.episodes.last().id}"
        item.type == "show" && item.seasons.isNotEmpty() -> "seasons"
        else -> "header"
    }
    fun tagOf(key: String, other: String? = null) = if (key == last) "title-last-section" else other
    LazyColumn(state = list, modifier = Modifier.fillMaxSize().fadeTopEdge(list.canScrollBackward, 44.dp), contentPadding = PaddingValues(bottom = 48.dp)) {
        // Each item reveals itself by the page rule: the header (the first section) shows the page from its top.
        var index = 0
        val header = index++
        item(key = "header") {
            com.snacks.player.tv.ui.PageItem(scroll, header, first = true, tag = tagOf("header")) { Header(base, item, vm, play, pageTop, heroHold) }
        }
        if (item.type == "show" || item.type == "season") {
            if (item.type == "show" && item.seasons.isNotEmpty()) {
                val at = index++
                item(key = "seasons") { com.snacks.player.tv.ui.PageItem(scroll, at, tag = tagOf("seasons")) { Seasons(item.seasons, state.seasonId, vm, seasonTab) } }
            }
            // The desktop's episode list (detail.css:412-548, TV): "3 episodes · 2 left to watch", then one row per
            // episode: the still (288×162 px), number and title, "59m · Feb 17, 2022", the overview; the row brightens.
            if (state.episodesLoading && state.episodes.isEmpty()) {
                index++
                item(key = "episodes-loading") { Box(Modifier.fillMaxWidth().height(80.dp)) { Spinner(Modifier.align(Alignment.CenterStart).padding(start = 60.dp), size = 28.dp) } }
            } else {
                index++
                item(key = "episodes-count") {
                    val left = state.episodes.count { !it.userState.completed }
                    Text(
                        "${state.episodes.size} episode${if (state.episodes.size == 1) "" else "s"}" + if (left in 1 until state.episodes.size) " · $left left to watch" else "",
                        modifier = Modifier.padding(start = 60.dp, top = 10.dp, bottom = 6.dp),
                        style = Type.InfoSmall, color = Palette.Text3,
                    )
                }
                state.episodes.forEachIndexed { number, episode ->
                    val at = index++
                    item(key = "episode-row:${episode.id}") {
                        com.snacks.player.tv.ui.PageItem(scroll, at, kind = com.snacks.player.tv.ui.PageScrollPolicy.Kind.Row, tag = tagOf("episode-row:${episode.id}", "episode-rows")) {
                            EpisodeRow(base, item, episode, vm, play, upTo = seasonTab.takeIf { number == 0 }, numberWidth = numberWidth)
                        }
                    }
                }
            }
        }
        // The desktop title page's sections: Cast & crew, More like this, About.
        if (people.isNotEmpty()) {
            val at = index++
            item(key = "cast") { com.snacks.player.tv.ui.PageItem(scroll, at, tag = tagOf("cast")) { CastRow(base, people) { person -> person.personId?.let(onPerson) } } }
        }
        if (item.related.isNotEmpty()) {
            val at = index++
            item(key = "related") { com.snacks.player.tv.ui.PageItem(scroll, at, tag = tagOf("related")) { RelatedRow(base, item.related, onOpen) } }
        }
        if ((item.type == "movie" || item.type == "show") && hasAbout(item)) {
            // About can take focus as a whole section, so the page can scroll to its true end and show every row.
            val at = index++
            item(key = "about") {
                com.snacks.player.tv.ui.PageItem(scroll, at, tag = tagOf("about")) {
                    var focused by remember { mutableStateOf(false) }
                    Box(
                        Modifier.onFocusChanged { focused = it.isFocused }.debugFocus("section About").keptFocus().focusable()
                            .drawBehind {
                                if (focused) {
                                    val inset = 44.dp.toPx()
                                    drawRoundRect(
                                        Color(0x14FFFFFF), topLeft = androidx.compose.ui.geometry.Offset(inset, 0f),
                                        size = androidx.compose.ui.geometry.Size(size.width - inset * 2, size.height),
                                        cornerRadius = androidx.compose.ui.geometry.CornerRadius(10.dp.toPx()),
                                    )
                                }
                            }
                            .padding(bottom = 16.dp),
                    ) { AboutSection(item) }
                }
            }
        }
    }
    }
}

/**
 * Where a title's hero picture is drawn while the page scrolls with the hero off screen. The hero stays composed (its
 * buttons remember the current one), so the list lays it out right above the first section on screen, and lays it out
 * again only when it lays its items out afresh (a section comes in or goes at either edge); in between it stays put while
 * the page moves. Those passes move it in steps, now lower, now higher: up from More like this, the section at the foot
 * going lays it out lower (where the page has moved to) a frame or two before the section coming in at the top lays it
 * out higher again; down from the last episode, the episode leaving the top lays it out lower before the next pass lays
 * it out higher. Its picture, which runs on below it, would show lower and brighter for that frame or two. So while the
 * page moves, a pass that lays the hero out lower than its picture is drawn leaves the picture where it is, for
 * [MAX_FRAMES] frames at most; a pass that lays it out higher, the end of those frames, or the page coming to rest, puts
 * the picture where the hero is (so nothing changes at rest).
 */
internal class HeroHold(private val list: androidx.compose.foundation.lazy.LazyListState) {
    private var placedY = Float.NaN
    private var placedFirst = -1

    /** How far the picture is drawn from where the hero is laid out (0 but for those frames). */
    var shift by androidx.compose.runtime.mutableFloatStateOf(0f)
        private set

    /** The hero laid out at [y] (its top, in the screen). */
    fun placed(y: Float) {
        val first = list.firstVisibleItemIndex
        if (y == placedY && first == placedFirst) return
        val drawn = placedY + shift
        // Off screen, laid out again lower than its picture is drawn, while the page moves.
        val lower = first > 0 && !placedY.isNaN() && y > drawn
        shift = if (lower && list.isScrollInProgress) drawn - y else 0f
        placedY = y
        placedFirst = first
    }

    /** The page is still (or the picture has been held long enough): the picture where the hero is laid out. */
    fun settle() {
        shift = 0f
    }

    companion object {
        /** The most frames the picture is held for (the next section comes in at the top a frame or two later). */
        const val MAX_FRAMES = 3
    }
}

/**
 * The hero (detail.css:35-41, :73-82): the title's picture at full width from the top right, fading out from 55 % to 98 %
 * of its height together with its scrims (the canvas at .90 → .84 under the text column, .40 eight columns on, clear at
 * twenty-two; a top scrim under the bar). The content sits at the hero's foot, which fills the first screen less the peek
 * of the first section below it.
 */
@Composable
private fun Header(base: String?, item: Item, vm: DetailActions, play: (PlayRequest) -> Unit, pageTop: androidx.compose.ui.focus.FocusRequester, hold: HeroHold? = null) {
    val showTitle = if (item.type == "episode") item.show?.title ?: item.grandparent?.title else null
    // A show (or season) lists its episodes under the hero: the hero takes only its own height (its content right under
    // the bar's room) and sits close to the season tabs, so the first episode shows at rest. A film's hero still fills
    // the first screen less the peek of what follows.
    val listsEpisodes = item.type == "show" || item.type == "season"
    Box(
        Modifier.fillMaxWidth().then(if (listsEpisodes) Modifier else Modifier.heightIn(min = 436.dp))
            .then(if (hold == null) Modifier else Modifier.onGloballyPositioned { hold.placed(it.positionInRoot().y) }),
    ) {
        val backdrop = item.artwork.backdrop ?: item.artwork.backdropTextless ?: item.show?.artwork?.backdrop ?: item.grandparent?.artwork?.backdrop
        if (backdrop != null) {
            Box(
                Modifier.matchParentSize().layout { measurable, constraints ->
                    // The picture keeps its 16:9 at the page's width and runs under the first section's peek.
                    val width = constraints.maxWidth
                    val placeable = measurable.measure(androidx.compose.ui.unit.Constraints.fixed(width, width * 9 / 16))
                    layout(constraints.maxWidth, constraints.maxHeight) { placeable.place(0, 0) }
                }.graphicsLayer {
                    compositingStrategy = androidx.compose.ui.graphics.CompositingStrategy.Offscreen
                    // On the way up, where it was drawn ([HeroHold]); 0 otherwise.
                    translationY = hold?.shift ?: 0f
                }.testTag("hero-picture")
                    .drawWithContent {
                        drawContent()
                        val w = size.width
                        drawRect(Brush.horizontalGradient(
                            0f to Color(0xE607080C), 0.582f to Color(0xD607080C), 0.662f to Color(0x6607080C), 0.802f to Color(0x0007080C),
                            startX = 0f, endX = w,
                        ))
                        drawRect(Brush.verticalGradient(0f to Color(0x8C07080C), 0.18f to Color(0x0007080C), endY = size.height))
                        drawRect(Brush.verticalGradient(0f to Color.Black, 0.55f to Color.Black, 0.98f to Color.Transparent, endY = size.height), blendMode = androidx.compose.ui.graphics.BlendMode.DstIn)
                    },
            ) {
                AsyncImage(
                    model = Artwork.url(base, backdrop, 1280),
                    contentDescription = null,
                    contentScale = ContentScale.Crop,
                    alignment = Alignment.TopEnd,
                    modifier = Modifier.fillMaxSize(),
                )
            }
        }
        Column(Modifier.align(Alignment.BottomStart).padding(start = 60.dp, end = 60.dp, top = 78.dp, bottom = if (listsEpisodes) 16.dp else 34.dp)) {
            val logo = item.artwork.logo ?: item.show?.artwork?.logo
            var logoFailed by remember(logo) { mutableStateOf(false) }
            if (logo != null && !logoFailed) {
                // The logo box: 33 × 9.5 rem (detail.css:114-120).
                AsyncImage(
                    model = Artwork.url(base, logo, 780),
                    contentDescription = showTitle ?: item.title,
                    contentScale = ContentScale.Fit,
                    alignment = Alignment.BottomStart,
                    onError = { logoFailed = true },
                    modifier = Modifier.width(380.dp).height(109.dp),
                )
            } else {
                CutText(showTitle ?: item.title, modifier = Modifier.widthIn(max = 499.dp), style = Type.DetailTitleBalanced, color = Palette.Text, maxLines = 2)
            }
            if (item.type == "episode") {
                Spacer(Modifier.height(6.dp))
                Text(listOfNotNull(Catalog.episodeCode(item.parentIndex, item.index), item.title).joinToString("  ·  "), style = MaterialTheme.typography.titleMedium, color = Palette.Text)
            }
            Spacer(Modifier.height(14.dp))
            // The facts (detail.css:640-663, TV 26 px): medium at .82; "·" at .5 with .42 em margins; rating and quality
            // chips; the star in the rating yellow.
            val facts = remember(item) { Catalog.facts(item) }
            val factStyle = Type.Info.copy(fontWeight = FontWeight.Medium)
            Row(verticalAlignment = Alignment.CenterVertically) {
                facts.text.forEachIndexed { i, fact ->
                    if (i > 0) Dot(factStyle)
                    Text(fact, style = factStyle, color = Color(0xD1F4F5F8))
                }
                facts.rating?.let { Spacer(Modifier.width(6.dp)); Badge(it) }
                facts.stars?.let {
                    Dot(factStyle)
                    Text("★", style = factStyle, color = Palette.Rating)
                    Text(" $it", style = factStyle, color = Color(0xD1F4F5F8))
                }
                facts.badges.forEach { Spacer(Modifier.width(6.dp)); Badge(it) }
            }
            // The "ends at" time keeps up with the clock while the page shows: worked out again as each minute turns.
            val minute = com.snacks.player.tv.ui.clockMinute()
            val left = remember(item, minute) {
                val clock = java.text.SimpleDateFormat("h:mm a", java.util.Locale.US)
                val now = com.snacks.player.tv.ui.home.HeroClock.now()
                Catalog.leftLine(item, now) { clock.format(java.util.Date(it)) }
                    ?: Catalog.showStatus(item, now) { clock.format(java.util.Date(it)) }
            }
            if (left != null) {
                // The status line: semibold in the title's own light, after a 6 px dot (detail.css:178-196).
                val colors = item.artwork.colors ?: item.show?.artwork?.colors
                val light = remember(colors?.accent) {
                    com.snacks.player.tv.ui.parseColor(colors?.accent ?: colors?.background)
                        ?.let { Color(com.snacks.player.tv.data.Hue.light(it.toArgb().toLong() and 0xFFFFFFFFL)) } ?: Color(0xFFE6D3A3)
                }
                Spacer(Modifier.height(8.dp))
                Row(verticalAlignment = Alignment.CenterVertically) {
                    Box(Modifier.size(3.dp).clip(androidx.compose.foundation.shape.CircleShape).background(light))
                    Spacer(Modifier.width(6.dp))
                    Text(left, style = Type.Info.copy(fontWeight = FontWeight.SemiBold), color = light)
                }
                Catalog.progress(item)?.let {
                    Spacer(Modifier.height(10.dp))
                    ProgressLine(it, Modifier.width(219.dp))
                }
            }
            Spacer(Modifier.height(16.dp))
            item.overview?.let { CutText(it, modifier = Modifier.width(499.dp), style = Type.Info, color = Color(0xE6F0F2F7), maxLines = 3) }
            val people = remember(item) { Credits.peopleLine(item) }
            if (people.isNotEmpty()) {
                Spacer(Modifier.height(8.dp))
                CutText(people, modifier = Modifier.width(499.dp), style = Type.InfoSmall, color = Palette.Text2, maxLines = 2)
            }
            Spacer(Modifier.height(24.dp))
            PlayButtons(item, vm, play, pageTop)
        }
    }
}

/** A facts separator: "·" at .5 with .42 em on each side. */
@Composable
private fun Dot(style: androidx.compose.ui.text.TextStyle) {
    Text("·", modifier = Modifier.padding(horizontal = 5.dp), style = style, color = Color(0x80F4F5F8))
}

/**
 * Trailer (the desktop's action row): opens the title's YouTube trailer in the YouTube app by a deep link, the first of
 * Fire TV's, Google TV's and the phone app that resolves it; with none (or no trailer) there is no button. Back from
 * YouTube returns here (this activity keeps its state).
 */
@Composable
private fun TrailerButton(item: Item) {
    val context = androidx.compose.ui.platform.LocalContext.current
    val intent = remember(item.trailers) {
        val url = com.snacks.player.tv.data.Trailers.youtubeKey(item.trailers)?.let(com.snacks.player.tv.data.Trailers::watchUrl)
        url?.let { link ->
            fun view(pkg: String) = android.content.Intent(android.content.Intent.ACTION_VIEW, android.net.Uri.parse(link)).setPackage(pkg)
            com.snacks.player.tv.data.Trailers.pickPackage { pkg -> context.packageManager.resolveActivity(view(pkg), 0) != null }?.let(::view)
        }
    } ?: return
    // It asks first (TrailerDialog); only its Open YouTube leaves the app, through LeaveApp (refused in any test run).
    val ask = LocalTrailerAsk.current
    PillButton(
        "Trailer",
        onClick = {
            if (ask != null) ask.intent = intent
            else com.snacks.player.tv.LeaveApp.start(context, intent, "Trailer opens YouTube (off in test runs)")
        },
        large = true,
        icon = "film",
        modifier = if (ask == null) Modifier else Modifier.focusHandle(ask.button).onFocusChanged { ask.buttonFocused = it.isFocused },
    )
}

/** A chip (PG-13, HD; components.css:445-460): 34 px tall, a .72 em bold label on a white .16 fill, r 8 px. */
@Composable
private fun Badge(text: String, modifier: Modifier = Modifier) {
    Box(modifier.height(17.dp.withText()).background(Color(0x29FFFFFF), RoundedCornerShape(4.dp)).padding(horizontal = 6.dp), contentAlignment = Alignment.Center) {
        Text(text, style = Type.Info.copy(fontSize = 9.4.sp, fontWeight = FontWeight.Bold, letterSpacing = 0.06.em, lineHeight = 12.sp), color = Palette.Text)
    }
}

/**
 * The action row (movie.js:88-98, show.js:247-250): Play / Resume (btn-lg, primary), Trailer, then the icon circles: My
 * List (+, a violet ✓ when listed), Watched (an outlined check, solid once watched), and More (⋯) with Play from the
 * beginning and Remove from Continue watching when the title is under way.
 */
@OptIn(androidx.compose.ui.ExperimentalComposeUiApi::class)
@Composable
private fun PlayButtons(item: Item, vm: DetailActions, play: (PlayRequest) -> Unit, pageTop: androidx.compose.ui.focus.FocusRequester) {
    val primaryModifier = Modifier.restoreFocus(vm.focus, DetailViewModel.PRIMARY).onFocusChanged { if (it.isFocused) vm.focus.key = DetailViewModel.PRIMARY }
    val opener = com.snacks.player.tv.ui.LocalOpener.current
    var more by remember { mutableStateOf(false) }
    Row(
        Modifier.focusHandle(pageTop).buttonRow(),
        horizontalArrangement = Arrangement.spacedBy(9.dp),
        verticalAlignment = Alignment.CenterVertically,
    ) {
        val title = if (item.type == "episode") item.show?.title ?: item.grandparent?.title ?: item.title else item.title
        val subtitle = if (item.type == "episode") listOfNotNull(Catalog.episodeCode(item.parentIndex, item.index), item.title).joinToString(" · ") else null
        var restart: (() -> Unit)? = null
        when (item.type) {
            "movie", "episode" -> {
                val progress = Catalog.progress(item)
                // One call site for the primary button whatever its label, so focus stays on it when Play becomes Resume.
                PillButton(
                    if (progress != null) "Resume" else "Play",
                    onClick = { play(PlayRequest(item.id, title, subtitle, startSeconds = if (progress != null) null else 0.0)) },
                    primary = true,
                    large = true,
                    icon = "play",
                    modifier = primaryModifier,
                )
                if (progress != null) restart = { play(PlayRequest(item.id, title, subtitle, startSeconds = 0.0)) }
            }
            "show" -> {
                val next = item.nextEpisode
                val first = item.seasons.firstOrNull { (it.index ?: 0) > 0 }
                // One call site for the primary button whatever it plays and says: the next episode (Play or Resume), or,
                // all caught up (the status line says so) or not begun, the first episode. Focus stays on it when what
                // it plays or says changes while the player is up ("Play S1 · E1", the show's first, became "Resume S1 · E1",
                // its next: as another button, it took focus with it to the top bar).
                val primary: Pair<String, () -> Unit>? = when {
                    next != null -> {
                        val code = Catalog.episodeCode(next.parentIndex, next.index)
                        val resuming = next.userState.positionSeconds > 0 && !next.userState.completed
                        ((if (resuming) "Resume" else "Play") + (code?.let { " $it" } ?: "")) to {
                            play(PlayRequest(next.id, item.title, listOfNotNull(code, next.title).joinToString(" · "), startSeconds = if (resuming) null else 0.0))
                        }
                    }
                    first != null -> ("Play " + (Catalog.episodeCode(first.index, 1) ?: "from the start")) to { vm.playFirstEpisode(first.id) { request -> play(request) } }
                    else -> null
                }
                if (primary != null) {
                    PillButton(primary.first, onClick = primary.second, primary = true, large = true, icon = "play", modifier = primaryModifier)
                }
                val started = (item.userState.watchedLeafCount ?: 0) > 0 || (next?.userState?.positionSeconds ?: 0.0) > 0
                if (started && first != null) restart = { vm.playFirstEpisode(first.id) { request -> play(request) } }
            }
        }
        // A show with nothing to play yet (no next episode, no season): focus starts on its first button, My List (nothing took
        // it, and it fell to the top bar).
        val nothingToPlay = item.type == "show" && item.nextEpisode == null && item.seasons.none { (it.index ?: 0) > 0 }
        if (item.type == "movie" || item.type == "show") TrailerButton(item)
        if (item.type == "movie" || item.type == "show") {
            val listed = item.userState.inMyList
            IconAction("My List", if (listed) "check" else "plus", if (listed) "In My List" else "My List", vm::toggleMyList, on = listed, modifier = if (nothingToPlay) primaryModifier else Modifier)
            val watched = item.userState.completed || (item.userState.leafCount != null && item.userState.leafCount == item.userState.watchedLeafCount)
            IconAction(if (watched) "Watched" else "Mark watched", if (watched) "check-circle-solid" else "check-circle", if (watched) "Watched" else "Mark watched", { vm.toggleWatched(item.id, watched) }, on = watched)
            val again = restart
            if (again != null) {
                val moreButton = remember { androidx.compose.ui.focus.FocusRequester() }
                val wasMore = remember { booleanArrayOf(false) }
                LaunchedEffect(more) {
                    if (wasMore[0] && !more) repeat(12) { kotlinx.coroutines.delay(40); moreButton.requestFocusIfAttached() }
                    wasMore[0] = more
                }
                Box {
                    IconAction("More", "more", "More", { more = true }, modifier = Modifier.focusHandle(moreButton).returnFocus("more"), showHint = !more)
                    if (more) {
                        com.snacks.player.tv.ui.MenuPopover(
                            label = title,
                            entries = listOf(
                                com.snacks.player.tv.ui.MenuEntry(if (item.type == "show") "Play from the first episode" else "Play from the beginning", icon = "refresh") {
                                    // Back from the player then returns to More (the menu that opened it).
                                    opener?.opening("more")
                                    again()
                                },
                                com.snacks.player.tv.ui.MenuEntry("Remove from Continue watching", icon = "remove", onSelect = vm::removeFromContinue),
                            ),
                            onDismiss = { more = false },
                        )
                    }
                }
            }
        }
    }
}

/**
 * The selected season's tab, for a move up from the first episode: it goes there (the season the episodes are from),
 * not to whichever control the search finds nearest. Only while that tab is on the page; otherwise the usual search.
 */
internal class SeasonTab {
    val requester = androidx.compose.ui.focus.FocusRequester()
    var attached = false

    /** Where Up from the first episode goes. */
    fun up(): androidx.compose.ui.focus.FocusRequester = if (attached) requester.orDefault() else androidx.compose.ui.focus.FocusRequester.Default
}

@Composable
private fun Seasons(seasons: List<Item>, selected: Int?, vm: DetailActions, tab: SeasonTab) {
    // The tabs and "Mark season watched" share one centre line (the row carries the section's top space).
    // Close under the show's buttons (18 dp, with the hero's 16 dp foot), so the first episode shows at rest.
    Row(Modifier.fillMaxWidth().padding(top = 18.dp, bottom = 4.dp, end = 60.dp), verticalAlignment = Alignment.CenterVertically) {
        Box(Modifier.weight(1f)) { SeasonTabsOrSelect(seasons, selected, vm, tab) }
        // "Mark season watched" (show.js): the selected season's episodes all watched.
        selected?.let { id ->
            val season = seasons.firstOrNull { it.id == id }
            val done = season?.userState?.let { it.leafCount != null && it.leafCount == it.watchedLeafCount } == true
            PillButton(if (done) "\u2713  Season watched" else "\u2713  Mark season watched", onClick = { vm.toggleWatched(id, done) })
        }
    }
}

/**
 * The season tabs as the desktop's segmented control (detail.css:378-401): one pill track (a faint fill and a hairline,
 * 4 px inside) holding the tabs, a grey platter under the selected season, the white platter on the current one.
 */
@Composable
@OptIn(androidx.compose.ui.ExperimentalComposeUiApi::class)
private fun SeasonTabs(seasons: List<Item>, selected: Int?, vm: DetailActions, tab: SeasonTab) {
    val track = RoundedCornerShape(50)
    // Coming into the tabs (Up from the episodes, Down from the buttons) lands on the selected season's tab; a tab asked for
    // by name (the first episode's Up) gets focus itself.
    Row(
        Modifier.padding(start = 60.dp, end = 60.dp)
            .background(Color(0x0BFFFFFF), track).border(0.5.dp, Palette.Hairline, track).padding(2.dp)
            .focusProperties {
                enter = { direction -> if (direction == androidx.compose.ui.focus.FocusDirection.Enter) androidx.compose.ui.focus.FocusRequester.Default else tab.up() }
            }
            .focusGroup(),
        horizontalArrangement = Arrangement.spacedBy(2.dp),
    ) {
        seasons.forEach { season ->
            val label = when (season.index) {
                0 -> "Specials"
                null -> season.title
                else -> "Season ${season.index}"
            }
            androidx.compose.runtime.key(season.id) {
                SeasonChip(label, selected = season.id == selected, tab = tab.takeIf { season.id == selected }) { vm.selectSeason(season.id) }
            }
        }
    }
}

/**
 * The season tabs while they all fit beside "Mark season watched" at this text size; otherwise one select button,
 * "Season N" with a chevron, that opens the seasons' menu (as the desktop's season select, show.js, for long runs).
 */
@Composable
private fun SeasonTabsOrSelect(seasons: List<Item>, selected: Int?, vm: DetailActions, tab: SeasonTab) {
    val measurer = androidx.compose.ui.text.rememberTextMeasurer()
    val style = MaterialTheme.typography.labelLarge
    val density = androidx.compose.ui.platform.LocalDensity.current
    androidx.compose.foundation.layout.BoxWithConstraints {
        val room = with(density) { maxWidth.roundToPx() }
        // The tabs' own width: each label in their style with its padding (16 dp a side), the gaps (2 dp), the track's
        // inset and hairline (2 dp, .5 dp a side) and the row's margins (60 dp a side).
        val needed = remember(seasons, style, density) {
            with(density) {
                seasons.sumOf { measurer.measure(seasonTabLabel(it), style).size.width + 32.dp.roundToPx() } +
                    (2.dp * (seasons.size - 1).coerceAtLeast(0)).roundToPx() + (4.dp + 1.dp + 120.dp).roundToPx()
            }
        }
        if (needed <= room) SeasonTabs(seasons, selected, vm, tab) else SeasonSelect(seasons, selected, vm, tab)
    }
}

private fun seasonTabLabel(season: Item) = when (season.index) {
    0 -> "Specials"
    null -> season.title
    else -> "Season ${season.index}"
}

/**
 * A long run's seasons: one select button on the platter of Settings' value buttons (the selected season and a chevron),
 * opening the app's menu of every season (its episode count as the hint, the selected one checked), long lists scrolling
 * on the screen. Coming into the seasons (Down from the buttons, Up from the first episode) lands on it.
 */
@Composable
private fun SeasonSelect(seasons: List<Item>, selected: Int?, vm: DetailActions, tab: SeasonTab) {
    val label = seasons.firstOrNull { it.id == selected }?.let(::seasonTabLabel) ?: "Seasons"
    var open by remember { mutableStateOf(false) }
    var focused by remember { mutableStateOf(false) }
    androidx.compose.runtime.DisposableEffect(tab) {
        tab.attached = true
        onDispose { tab.attached = false }
    }
    // The menu closed (a choice, or Back): focus back on the button, as the menu hung from it.
    val wasOpen = remember { booleanArrayOf(false) }
    LaunchedEffect(open) {
        if (open) {
            wasOpen[0] = true
            return@LaunchedEffect
        }
        if (!wasOpen[0]) return@LaunchedEffect
        wasOpen[0] = false
        try {
            for (attempt in 0 until 12) {
                kotlinx.coroutines.delay(40)
                if (focused) break
                tab.requester.requestFocusIfAttached()
            }
        } finally {
            com.snacks.player.tv.ui.Transits.focusBack()
        }
    }
    Box(Modifier.padding(start = 60.dp)) {
        Box {
            FocusSurface(
                onClick = { open = true },
                modifier = Modifier.focusHandle(tab.requester).onFocusChanged { focused = it.isFocused }.debugFocus { "season select $label" },
                shape = RoundedCornerShape(6.dp),
                focusedScale = 1f,
                look = "row",
                container = Palette.PlatterRest,
                focusedContainer = Palette.Platter,
                focusedContent = Palette.OnPlatter,
            ) {
                Row(Modifier.height(29.dp.withText()).padding(horizontal = 12.dp), verticalAlignment = Alignment.CenterVertically) {
                    Text(label, style = MaterialTheme.typography.bodyMedium, color = if (focused) Palette.OnPlatter else Palette.Text)
                    Spacer(Modifier.width(10.dp))
                    com.snacks.player.tv.ui.SnacksIcon("chevron-down", if (focused) Palette.OnPlatter else Palette.Text2, 12.dp, stroke = 1.dp)
                }
            }
            if (open) {
                com.snacks.player.tv.ui.MenuPopover(
                    label = "Seasons",
                    entries = seasons.map { entry ->
                        val count = entry.userState.leafCount?.takeIf { it > 0 }
                        com.snacks.player.tv.ui.MenuEntry(
                            seasonTabLabel(entry), checked = entry.id == selected,
                            hint = count?.let { if (it == 1) "1 episode" else "$it episodes" },
                        ) { vm.selectSeason(entry.id) }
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
}

@Composable
private fun SeasonChip(label: String, selected: Boolean, tab: SeasonTab?, onClick: () -> Unit) {
    val shape = RoundedCornerShape(50)
    var focused by remember { mutableStateOf(false) }
    if (tab != null) {
        androidx.compose.runtime.DisposableEffect(tab) {
            tab.attached = true
            onDispose { tab.attached = false }
        }
    }
    val presses = androidx.compose.runtime.remember { androidx.compose.foundation.interaction.MutableInteractionSource() }
    Surface(
        onClick = onClick,
        interactionSource = presses,
        modifier = Modifier.then(if (tab != null) Modifier.focusHandle(tab.requester) else Modifier)
            .surfaceFocus(presses, onClick) { focused = it.isFocused }.debugFocus { "season $label" },
        shape = ClickableSurfaceDefaults.shape(shape = shape),
        colors = ClickableSurfaceDefaults.colors(
            containerColor = if (selected) Palette.PlatterSelected else Color.Transparent,
            contentColor = Palette.Text,
            focusedContainerColor = Palette.Platter,
            focusedContentColor = Palette.Canvas,
            pressedContainerColor = Palette.Platter,
            pressedContentColor = Palette.Canvas,
        ),
        scale = ClickableSurfaceDefaults.scale(scale = 1f, focusedScale = 1f),
    ) {
        Text(
            label,
            modifier = Modifier.padding(horizontal = 16.dp, vertical = 7.dp),
            style = MaterialTheme.typography.labelLarge,
            color = if (focused) Palette.Canvas else if (selected) Palette.Text else Palette.Text2,
        )
    }
}

@Composable
@OptIn(androidx.compose.ui.ExperimentalComposeUiApi::class)
private fun EpisodeRow(
    base: String?, show: Item, episode: Item, vm: DetailActions, play: (PlayRequest) -> Unit, upTo: SeasonTab? = null,
    numberWidth: androidx.compose.ui.unit.Dp = EPISODE_NUMBER_WIDTH,
) {
    val code = Catalog.episodeCode(episode.parentIndex, episode.index)
    val progress = Catalog.progress(episode)
    val key = "episode:${episode.id}"
    // The row's focus as its surface draws it (its platter): the play disc and the meta follow the same state, so a
    // reload with changed data never leaves the platter without its disc.
    val presses = remember { androidx.compose.foundation.interaction.MutableInteractionSource() }
    val rowFocused by presses.collectIsFocusedAsState()
    // Back from its player comes back to this episode, as a card opening a page does (on the TV it came back to the
    // title's first button, at the top of the page).
    val opener = com.snacks.player.tv.ui.LocalOpener.current
    val playIt = { opener?.opening(key); play(PlayRequest(episode.id, show.title, listOfNotNull(code, episode.title).joinToString(" · "), startSeconds = if (progress != null) null else 0.0)) }
    // A long press (held Select) opens the row's quick menu (as a Continue watching card's): Play or Resume, Mark as
    // watched or unwatched. Back gives focus back to the row.
    val menuOpen = remember { mutableStateOf(false) }
    val rowFocus = remember { androidx.compose.ui.focus.FocusRequester() }
    // (The row's box: its menu opens at the row's own start.)
    Box(Modifier.padding(horizontal = 51.dp, vertical = 2.dp)) {
    FocusSurface(
        onClick = playIt,
        onLongClick = { menuOpen.value = true },
        // Nothing is beside an episode: Right stays on it (it never jumps up into the top bar).
        modifier = Modifier.focusProperties { right = androidx.compose.ui.focus.FocusRequester.Cancel }
            .then(if (upTo != null) Modifier.focusProperties { up = upTo.up() } else Modifier)
            .fillMaxWidth().focusRequester(rowFocus).onFocusChanged { if (it.isFocused) vm.focus.key = key }.debugFocus { "episode ${code ?: episode.title}" }.restoreFocus(vm.focus, key).returnFocus(key),
        focusedScale = 1f,
        container = Color.Transparent,
        // The current episode brightens on a soft light platter; its text stays light (no white box).
        focusedContainer = Palette.RowCurrent,
        // Corners concentric with the still's (10 dp + the row's 9 dp padding, rounded down).
        shape = RoundedCornerShape(14.dp),
        interactionSource = presses,
    ) {
        Row(Modifier.fillMaxWidth().padding(9.dp), verticalAlignment = Alignment.CenterVertically) {
            Box(Modifier.width(144.dp).height(81.dp).clip(com.snacks.player.tv.ui.TileShape)) {
                // No still (nor the show's picture), or one that will not load: the cards' art with the kind's glyph, never a
                // blank tile (the title is beside it).
                val still = episode.artwork.thumb ?: episode.artwork.backdrop ?: show.artwork.backdrop
                var stillFailed by remember(still) { mutableStateOf(false) }
                // (The focused row's play disc takes the glyph's place.)
                com.snacks.player.tv.ui.FallbackArt(episode.title, Modifier.fillMaxSize(), showTitle = false, glyphOnly = (still == null || stillFailed) && !rowFocused)
                AsyncImage(
                    model = Artwork.url(base, still, 342),
                    contentDescription = null, contentScale = ContentScale.Crop, onError = { stillFailed = true }, modifier = Modifier.fillMaxSize(),
                )
                progress?.let { ProgressLine(it, Modifier.align(Alignment.BottomCenter).fillMaxWidth().padding(horizontal = 6.dp, vertical = 5.dp)) }
                // Watched: a white disc with a check at the top right (detail.css episode still).
                if (episode.userState.completed) {
                    Box(Modifier.align(Alignment.TopEnd).padding(5.dp).size(16.dp).clip(androidx.compose.foundation.shape.CircleShape).background(Color.White), contentAlignment = Alignment.Center) {
                        Text("\u2713", style = MaterialTheme.typography.labelSmall.copy(fontSize = 9.sp), color = Palette.OnPlatter)
                    }
                }
                // The focused episode's still carries a play disc.
                if (rowFocused) {
                    Box(Modifier.align(Alignment.Center).testTag("play-disc").size(26.dp).clip(androidx.compose.foundation.shape.CircleShape).background(Color(0x8C000000)), contentAlignment = Alignment.Center) {
                        com.snacks.player.tv.ui.PlayGlyph(Color.White, size = 10.dp)
                    }
                }
            }
            Spacer(Modifier.width(17.dp))
            Column(Modifier.weight(1f)) {
                Row(verticalAlignment = Alignment.CenterVertically) {
                    // The number bold in text-3 (detail.css:491-497).
                    episode.index?.let { Text(it.toString(), modifier = Modifier.width(numberWidth), style = EPISODE_NUMBER_STYLE, color = Palette.Text3) }
                    // (The title takes what is left after the Up next badge and its gap; a short one stands as before.)
                    CutText(episode.title, Modifier.weight(1f, fill = false), style = Type.Info.copy(fontWeight = FontWeight.SemiBold), color = Palette.Text, maxLines = 1)
                    if (show.nextEpisode?.id == episode.id) { Spacer(Modifier.width(8.dp)); Badge("Up next", Modifier.rowTrailing()) }
                }
                Spacer(Modifier.height(4.dp))
                val meta = listOfNotNull(
                    Catalog.runtime(episode.runtimeMinutes ?: episode.durationSeconds?.let { (it / 60).toInt() }),
                    Credits.releaseDate(episode.releaseDate),
                ).joinToString("  ·  ")
                // The current row's meta turns white (detail.css:521-522).
                if (meta.isNotEmpty()) Text(meta, style = Type.InfoSmall, color = if (rowFocused) Palette.Text else Palette.Text2)
                episode.overview?.let {
                    Spacer(Modifier.height(4.dp))
                    CutText(it, style = Type.InfoSmall, color = Palette.Text2, maxLines = 1)
                }
            }
        }
    }
    EpisodeMenu(
        menuOpen, listOfNotNull(code, episode.title).joinToString(" · "),
        resume = progress != null, watched = episode.userState.completed, row = rowFocus, rowFocused = { rowFocused },
        onPlay = playIt, onWatched = { vm.toggleEpisodeWatched(episode.id, episode.userState.completed) },
    )
    }
}

/**
 * An episode row's quick menu, anchored to the row as a Continue watching card's is to its card, in the same look and
 * motion: Play (Resume when under way), Mark as watched (or unwatched); focus starts on Play. Back, or Mark, gives focus
 * back to the row; Play leaves for the player.
 */
@Composable
private fun EpisodeMenu(
    open: androidx.compose.runtime.MutableState<Boolean>,
    title: String,
    resume: Boolean,
    watched: Boolean,
    row: androidx.compose.ui.focus.FocusRequester,
    rowFocused: () -> Boolean,
    onPlay: () -> Unit,
    onWatched: () -> Unit,
) {
    val leaving = remember { booleanArrayOf(false) }
    val wasOpen = remember { booleanArrayOf(false) }
    LaunchedEffect(open.value) {
        if (open.value) leaving[0] = false
        val backToRow = wasOpen[0] && !open.value && !leaving[0]
        wasOpen[0] = open.value
        if (backToRow) {
            try {
                for (attempt in 0 until 12) {
                    kotlinx.coroutines.delay(40)
                    if (rowFocused()) break
                    row.requestFocusIfAttached()
                }
            } finally {
                com.snacks.player.tv.ui.Transits.focusBack()
            }
        } else if (!open.value) {
            com.snacks.player.tv.ui.Transits.focusBack()
        }
    }
    if (!open.value) return
    com.snacks.player.tv.ui.MenuPopover(
        label = title,
        entries = listOf(
            com.snacks.player.tv.ui.MenuEntry(if (resume) "Resume" else "Play", icon = "play") { leaving[0] = true; onPlay() },
            com.snacks.player.tv.ui.MenuEntry(if (watched) "Mark as unwatched" else "Mark as watched", icon = if (watched) "check-circle-solid" else "check-circle", onSelect = onWatched),
        ),
        onDismiss = {
            // (Keys pressed as it closes wait for focus to be back on the row: Transits.)
            com.snacks.player.tv.ui.Transits.focusGoingBack(EPISODE_MENU_RETURN_MS)
            open.value = false
        },
    )
}

/** How long keys pressed as an episode row's menu closes wait for focus to be back on the row, at most. */
private const val EPISODE_MENU_RETURN_MS = 600L

/** An episode row's number: bold, in text-3 (detail.css:491-497). */
private val EPISODE_NUMBER_STYLE = Type.InfoSmall.copy(fontWeight = FontWeight.Bold)

/** The episode numbers' column as designed (a number and the gap before its title). */
private val EPISODE_NUMBER_WIDTH = 18.dp

/** Between a number wider than the column as designed and its title. */
private val EPISODE_NUMBER_GAP = 6.dp

/**
 * The episode numbers' column for [episodes]: [EPISODE_NUMBER_WIDTH] while their widest number, in its style at this text
 * size, fits in it; otherwise that number's width and [EPISODE_NUMBER_GAP], so every number stays on one line.
 */
@Composable
private fun episodeNumberWidth(episodes: List<Item>): androidx.compose.ui.unit.Dp {
    val measurer = androidx.compose.ui.text.rememberTextMeasurer()
    val density = androidx.compose.ui.platform.LocalDensity.current
    return remember(episodes, density) {
        val widest = episodes.mapNotNull { it.index?.toString() }.distinct().maxOfOrNull { measurer.measure(it, EPISODE_NUMBER_STYLE).size.width } ?: 0
        with(density) { if (widest <= EPISODE_NUMBER_WIDTH.roundToPx()) EPISODE_NUMBER_WIDTH else widest.toDp() + EPISODE_NUMBER_GAP }
    }
}

@Composable
private fun Episodes(base: String?, show: Item, state: DetailViewModel.State, vm: DetailActions, play: (PlayRequest) -> Unit) {
    Box(Modifier.fillMaxWidth().height(190.dp)) {
        if (state.episodesLoading && state.episodes.isEmpty()) {
            Spinner(Modifier.align(Alignment.CenterStart).padding(start = 60.dp), size = 28.dp)
            return@Box
        }
        LazyRow(
            state = com.snacks.player.tv.ui.rememberNearRowState(),
            contentPadding = PaddingValues(horizontal = 60.dp, vertical = 14.dp),
            horizontalArrangement = Arrangement.spacedBy(16.dp),
        ) {
            itemsIndexed(state.episodes, key = { _, episode -> episode.id }) { _, episode ->
                val code = Catalog.episodeCode(episode.parentIndex, episode.index)
                val progress = Catalog.progress(episode)
                val key = "episode:${episode.id}"
                LandscapeCard(
                    title = listOfNotNull(episode.index?.let { "$it." }, episode.title).joinToString(" "),
                    subtitle = Catalog.runtime(episode.runtimeMinutes ?: episode.durationSeconds?.let { (it / 60).toInt() }),
                    image = Artwork.url(base, episode.artwork.thumb ?: episode.artwork.backdrop ?: show.artwork.backdrop, 500),
                    progress = progress,
                    width = 210.dp,
                    onClick = {
                        play(PlayRequest(episode.id, show.title, listOfNotNull(code, episode.title).joinToString(" · "), startSeconds = if (progress != null) null else 0.0))
                    },
                    onFocused = { vm.focus.key = key },
                    modifier = Modifier.restoreFocus(vm.focus, key),
                )
            }
        }
    }
}
