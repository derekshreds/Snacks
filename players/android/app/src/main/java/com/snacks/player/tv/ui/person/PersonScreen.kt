package com.snacks.player.tv.ui.person

import com.snacks.player.tv.ui.debugTag

import com.snacks.player.tv.ui.CutText
import com.snacks.player.tv.ui.rowTrailing
import com.snacks.player.tv.ui.focusHandle
import androidx.compose.ui.graphics.graphicsLayer
import androidx.compose.ui.platform.testTag
import com.snacks.player.tv.ui.fadeTopEdge
import androidx.compose.ui.focus.focusRestorer
import androidx.compose.ui.focus.focusRequester
import com.snacks.player.tv.ui.debugFocus
import com.snacks.player.tv.ui.returnFocus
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
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.LazyRow
import androidx.compose.foundation.lazy.items
import androidx.compose.foundation.lazy.itemsIndexed
import androidx.compose.runtime.Composable
import androidx.compose.runtime.collectAsState
import androidx.compose.runtime.getValue
import androidx.compose.runtime.remember
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import androidx.compose.foundation.border
import androidx.compose.ui.draw.shadow
import androidx.compose.ui.draw.drawBehind
import androidx.lifecycle.ViewModel
import androidx.lifecycle.viewModelScope
import androidx.lifecycle.viewmodel.compose.viewModel
import androidx.tv.material3.MaterialTheme
import androidx.tv.material3.Text
import com.snacks.player.tv.AppGraph
import com.snacks.player.tv.api.ApiException
import com.snacks.player.tv.api.Item
import com.snacks.player.tv.api.PersonPage
import com.snacks.player.tv.data.Credits
import com.snacks.player.tv.ui.ErrorText
import com.snacks.player.tv.ui.FocusSurface
import com.snacks.player.tv.ui.Navigator
import com.snacks.player.tv.ui.Palette
import com.snacks.player.tv.ui.PillButton
import com.snacks.player.tv.ui.PosterCard
import com.snacks.player.tv.ui.Screen
import com.snacks.player.tv.ui.Spinner
import com.snacks.player.tv.ui.detail.Portrait
import com.snacks.player.tv.ui.detail.SectionHeading
import com.snacks.player.tv.ui.initialFocus
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.async
import kotlinx.coroutines.launch
import com.snacks.player.tv.ui.SecondSlotRow
import com.snacks.player.tv.ui.rowEntry
import com.snacks.player.tv.ui.rowCard

class PersonViewModel(private val graph: AppGraph, private val personId: Int) : ViewModel() {
    data class State(val loading: Boolean = true, val page: PersonPage? = null, val error: String? = null)

    private val _state = MutableStateFlow(State())
    val state: StateFlow<State> = _state.asStateFlow()

    init {
        // Asked for already when the cast card was focused or clicked ([PersonPrefetch]): usually here at once.
        val ahead = PersonPrefetch.take(personId)
        // (viewModelScope runs on Main.immediate: a request already answered sets the page before the first frame.)
        viewModelScope.launch(com.snacks.player.tv.LaunchFailures.handler) {
            _state.value = try {
                val early = ahead?.let { runCatching { it.await() }.getOrNull() }
                State(loading = false, page = early ?: graph.media.person(personId))
            } catch (error: ApiException) {
                State(loading = false, error = error.message)
            }
        }
    }
}

/**
 * A person's page asked for before it opens: when focus has rested on their cast card for a moment, and when the card
 * is clicked. The page takes it when it opens (a minute at most; older ones are asked again).
 */
internal object PersonPrefetch {
    private const val KEEP_MS = 60_000L
    private val scope = kotlinx.coroutines.CoroutineScope(kotlinx.coroutines.SupervisorJob() + kotlinx.coroutines.Dispatchers.Main.immediate)
    private val asked = HashMap<Int, Pair<Long, kotlinx.coroutines.Deferred<PersonPage>>>()

    fun start(graph: AppGraph, personId: Int) {
        // (Timing builds, `noprefetch`: the page asks for itself as it opens.)
        if (com.snacks.player.tv.PerfSwitches.noPrefetch) return
        val now = android.os.SystemClock.uptimeMillis()
        asked.entries.removeAll { now - it.value.first > KEEP_MS }
        if (personId in asked) return
        asked[personId] = now to scope.async { graph.media.person(personId) }.also { request ->
            // A failed request is dropped (the page then asks for itself).
            request.invokeOnCompletion { failure -> if (failure != null) asked.remove(personId) }
        }
    }

    fun take(personId: Int): kotlinx.coroutines.Deferred<PersonPage>? {
        val (at, request) = asked.remove(personId) ?: return null
        return request.takeIf { android.os.SystemClock.uptimeMillis() - at <= KEEP_MS }
    }
}

/**
 * A person (the desktop's views/person.js): the portrait, the name and what of theirs is in this library, "Known for"
 * (their best-rated titles here, as posters) and, when there is more, the filmography by year. The server sends no roles.
 */
@OptIn(androidx.compose.ui.ExperimentalComposeUiApi::class)
@Composable
fun PersonScreen(graph: AppGraph, navigator: Navigator, personId: Int) {
    val vm = viewModel { PersonViewModel(graph, personId) }
    val state by vm.state.collectAsState()
    val base = remember { graph.auth.serverBase }
    val page = state.page
    val list = com.snacks.player.tv.ui.rememberPageListState()
    // Down from the top bar: back to the first row of titles.
    val pageTop = remember { androidx.compose.ui.focus.FocusRequester() }
    // The person page's light (detail.css:562-576): the person's own hue around the portrait, the ambient colour of the
    // title they're best known for, and that title's accent glow at the top right.
    val firstKnown = page?.let { Credits.personSections(it.items).knownFor.firstOrNull() }
    val hue = remember(page?.person?.name) { com.snacks.player.tv.data.Hue.avatar(page?.person?.name ?: "").toDouble() }
    val ambient = com.snacks.player.tv.ui.parseColor(firstKnown?.artwork?.colors?.background) ?: androidx.compose.ui.graphics.Color(0xFF1A1D2A)
    val accent = com.snacks.player.tv.ui.parseColor(firstKnown?.artwork?.colors?.accent) ?: Palette.Accent
    Box(Modifier.fillMaxSize()) {
    // The person's light in its own cached layer, apart from the page that scrolls over it.
    Box(
        Modifier.fillMaxSize().graphicsLayer { compositingStrategy = androidx.compose.ui.graphics.CompositingStrategy.Offscreen }.drawBehind {
            fun pool(color: androidx.compose.ui.graphics.Color, x: Float, y: Float, r: Float, stop: Float) = drawRect(
                androidx.compose.ui.graphics.Brush.radialGradient(0f to color, stop to androidx.compose.ui.graphics.Color.Transparent,
                    center = androidx.compose.ui.geometry.Offset(size.width * x, size.height * y), radius = size.width * r),
            )
            if (page != null) {
                // CSS paints its first layer on top: the accent glow first here, then the title's field, the person's
                // own hue last (detail.css:562-575).
                pool(accent.copy(alpha = 0.12f), 0.85f, 0f, 0.45f, 0.7f)
                pool(ambient.copy(alpha = 0.7f), 0.10f, 0.10f, 0.60f, 0.72f)
                pool(androidx.compose.ui.graphics.Color(com.snacks.player.tv.data.Hue.oklch(0.42, 0.08, hue, 0.55)), 0.12f, 0.16f, 0.44f, 0.7f)
            }
        },
    )
        when {
            state.loading -> Spinner(Modifier.align(Alignment.Center), delayMs = com.snacks.player.tv.ui.SPINNER_DELAY_MS)
            page == null -> Column(Modifier.align(Alignment.Center), horizontalAlignment = Alignment.CenterHorizontally) {
                ErrorText(state.error ?: "This person isn't available.")
                Spacer(Modifier.height(12.dp))
                // Focus on Back (as on a title page that failed to load): nothing else here takes it, and it fell to the top bar.
                PillButton("Back", onClick = { navigator.pop() }, primary = true, modifier = Modifier.initialFocus(true))
            }
            else -> androidx.compose.runtime.CompositionLocalProvider(com.snacks.player.tv.ui.LocalArtStandIn provides true) {
                PersonBody(page, base, list, pageTop, open = { navigator.push(Screen.Detail(it.id)) }, back = { navigator.pop() })
            }
        }
        val scrolled by remember { androidx.compose.runtime.derivedStateOf { list.firstVisibleItemIndex > 0 || list.firstVisibleItemScrollOffset > 0 } }
        com.snacks.player.tv.ui.PageTopBar(graph, navigator, null, solid = false, down = pageTop.takeIf { page != null }, scrolledAway = scrolled)
    }
}

/**
 * The person page's list: the header (portrait, name, what of theirs is here), Known for at the standard shelf size,
 * and the filmography. The first row of titles is the page's top section.
 */
@OptIn(androidx.compose.ui.ExperimentalComposeUiApi::class)
@Composable
internal fun PersonBody(
    page: com.snacks.player.tv.api.PersonPage,
    base: String?,
    list: androidx.compose.foundation.lazy.LazyListState,
    pageTop: androidx.compose.ui.focus.FocusRequester,
    open: (Item) -> Unit,
    back: () -> Unit,
) {
        val sections = remember(page) { Credits.personSections(page.items) }
        // Back from a title this page opened: focus goes back to its card (the page's first focus stands aside).
        val opener = com.snacks.player.tv.ui.LocalOpener.current
        val returning = com.snacks.player.tv.ui.returningToOpener()
        val scroll = com.snacks.player.tv.ui.rememberPageScroll(list)
        com.snacks.player.tv.ui.PageList {
        LazyColumn(Modifier.fillMaxSize().fadeTopEdge(list.canScrollBackward, 44.dp), state = list, contentPadding = PaddingValues(top = 66.dp, bottom = 64.dp)) {
            // The header (portrait, name) is never focusable: the first row of titles shows the page from its top.
            var index = 0
            index++
            item(key = "header") {
                Row(Modifier.padding(horizontal = 60.dp), verticalAlignment = Alignment.CenterVertically) {
                    // The portrait with the lift shadow and a hairline ring (detail.css:585-594), sized so the header and a
                    // whole Known-for poster with its caption fit above the bottom margin.
                    Portrait(
                        base, page.person.name, page.person.profile,
                        Modifier.size(120.dp).shadow(14.dp, androidx.compose.foundation.shape.CircleShape)
                            .border(0.5.dp, androidx.compose.ui.graphics.Color(0x14FFFFFF), androidx.compose.foundation.shape.CircleShape),
                        size = 120.dp,
                    )
                    Spacer(Modifier.width(29.dp))
                    Column {
                        CutText(page.person.name, style = com.snacks.player.tv.ui.Type.DisplayTitle, color = Palette.Text, maxLines = 2)
                        Spacer(Modifier.height(9.dp))
                        Text(sections.summary, style = com.snacks.player.tv.ui.Type.InfoSmall, color = Palette.Text2)
                    }
                }
            }
            if (sections.knownFor.isEmpty()) {
                index++
                item(key = "empty") {
                    Column(Modifier.padding(horizontal = 60.dp, vertical = 32.dp)) {
                        Text("No titles with ${page.person.name}", style = MaterialTheme.typography.titleMedium, color = Palette.Text)
                        Text("Titles appear here when they are in a library your profile can see.", style = MaterialTheme.typography.bodyMedium, color = Palette.Text2)
                        Spacer(Modifier.height(16.dp))
                        PillButton("Back", onClick = { back() }, primary = true, modifier = Modifier.focusHandle(pageTop).initialFocus(true))
                    }
                }
            } else {
                val at = index++
                item(key = "known") {
                    com.snacks.player.tv.ui.PageItem(scroll, at, first = true) {
                    Column {
                        SectionHeading("Known for")
                        // Known for: the standard shelf poster (as More like this), however few titles there are.
                        val width = 138.dp
                        SecondSlotRow(card = width, gap = 12.dp) {
                        // Coming back into Known for lands on its last current title (else its first).
                        val entry = com.snacks.player.tv.ui.rememberRowEntry()
                        val rowState = com.snacks.player.tv.ui.rememberNearRowState()
                        LazyRow(
                            state = rowState,
                            modifier = Modifier.focusHandle(pageTop).rowEntry(entry, rowState),
                            contentPadding = PaddingValues(horizontal = 60.dp, vertical = 8.dp),
                            horizontalArrangement = Arrangement.spacedBy(12.dp),
                        ) {
                            itemsIndexed(sections.knownFor, key = { _, item -> item.id }) { index, item ->
                                Column(Modifier.width(width).debugTag { "known-title-${item.id}" }) {
                                    val first = item.id == sections.knownFor.first().id
                                    PosterCard(
                                        item, base, width, onClick = { opener?.opening("known:${item.id}"); open(item) }, onFocused = {},
                                        modifier = Modifier.rowCard(entry, index, item.id).initialFocus(first && !returning).returnFocus("known:${item.id}").debugFocus { "card ${item.title}" }.testTag("known-${item.id}"),
                                    )
                                    // Room for the focused poster's lift (scale 1.08) above its caption.
                                    Spacer(Modifier.height(14.dp))
                                    CutText(item.title, style = MaterialTheme.typography.titleSmall, color = Palette.Text, maxLines = 1)
                                    item.year?.let { Text(it.toString(), style = MaterialTheme.typography.bodyMedium, color = Palette.Text3) }
                                }
                            }
                        }
                        }
                    }
                    }
                }
            }
            if (sections.filmography.isNotEmpty()) {
                index++
                item(key = "filmography-title") { SectionHeading("Filmography") }
                sections.filmography.forEach { (year, titles) ->
                    titles.forEach { title ->
                        val at = index++
                        val firstRow = sections.knownFor.isEmpty() && at == 2
                        item(key = "credit:${title.id}") {
                            com.snacks.player.tv.ui.PageItem(scroll, at, first = firstRow, kind = com.snacks.player.tv.ui.PageScrollPolicy.Kind.Row) {
                            FocusSurface(
                                onClick = { opener?.opening("credit:${title.id}"); open(title) },
                                focusedScale = 1.0f,
                                container = androidx.compose.ui.graphics.Color.Transparent,
                                // The current line brightens on a soft platter; its text stays light (no white box).
                                focusedContainer = Palette.Surface3,
                                shape = androidx.compose.foundation.shape.RoundedCornerShape(10.dp),
                                modifier = Modifier.padding(horizontal = 48.dp).fillMaxWidth(0.6f).returnFocus("credit:${title.id}"),
                            ) {
                                Row(Modifier.padding(horizontal = 12.dp, vertical = 10.dp)) {
                                    Text(year?.toString() ?: "—", modifier = Modifier.width(64.dp), style = MaterialTheme.typography.bodyMedium, color = Palette.Text3)
                                    CutText(title.title, modifier = Modifier.weight(1f), style = MaterialTheme.typography.bodyLarge, color = Palette.Text, maxLines = 1)
                                    // (The title takes what is left after its kind and the row's gap: the two never touch.)
                                    Spacer(Modifier.width(com.snacks.player.tv.ui.ROW_TRAILING_GAP))
                                    Text(if (title.type == "movie") "Movie" else "TV show", modifier = Modifier.rowTrailing(), style = MaterialTheme.typography.bodyMedium, color = Palette.Text3)
                                }
                            }
                            }
                        }
                    }
                }
            }
        }
        }
}
