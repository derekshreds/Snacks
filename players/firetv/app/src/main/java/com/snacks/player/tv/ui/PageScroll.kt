package com.snacks.player.tv.ui

import androidx.compose.ui.draw.drawWithContent
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.graphics.graphicsLayer
import androidx.compose.foundation.focusGroup
import androidx.compose.ui.focus.focusRestorer
import androidx.compose.ui.focus.focusRequester
import androidx.compose.ui.focus.focusProperties
import androidx.compose.foundation.ExperimentalFoundationApi
import androidx.compose.foundation.gestures.BringIntoViewSpec
import androidx.compose.foundation.gestures.LocalBringIntoViewSpec
import androidx.compose.foundation.gestures.animateScrollBy
import androidx.compose.foundation.lazy.LazyListState
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.CompositionLocalProvider
import androidx.compose.runtime.remember
import androidx.compose.runtime.rememberCoroutineScope
import androidx.compose.ui.Modifier
import androidx.compose.ui.focus.onFocusChanged
import androidx.compose.ui.platform.LocalDensity
import androidx.compose.ui.unit.dp
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Job
import kotlinx.coroutines.launch
import androidx.compose.ui.input.key.onPreviewKeyEvent
import androidx.compose.ui.input.key.type
import androidx.compose.ui.input.key.key

/**
 * Where a scrolling page settles when focus enters one of its items (the desktop's focus.js pageTarget, plus the rule that
 * the top section shows the page from its very top). Pure: sizes in px, positions relative to the list's top.
 *
 * - The page's first focusable item (a title's buttons, a person's first row): the page goes to its top, so the logo,
 *   the overview and a person's portrait and name are always whole there.
 * - A section (a heading and its row): it stays if it is wholly inside the band; otherwise its top settles at the band's
 *   top, whichever way focus came from.
 * - A row of a long column (an episode, a filmography line, a setting): the least scroll that brings it inside the band.
 *
 * The band runs from [bandTop] (under the top bar) to [bandBottom] (above the screen's foot).
 */
object PageScrollPolicy {
    sealed interface Move {
        data object Top : Move
        data object Stay : Move
        data class By(val px: Float) : Move
    }

    enum class Kind { Section, Row }

    fun move(first: Boolean, kind: Kind, top: Float, bottom: Float, bandTop: Float, bandBottom: Float): Move {
        if (first) return Move.Top
        if (top >= bandTop - 1f && bottom <= bandBottom + 1f) return Move.Stay
        return when (kind) {
            Kind.Section -> Move.By(top - bandTop)
            Kind.Row -> if (top < bandTop || bottom - top > bandBottom - bandTop) Move.By(top - bandTop) else Move.By(bottom - bandBottom)
        }
    }

    /**
     * The band under a top bar of [barHeight]: 12 dp below it to 32 dp above the foot, so the current item, its rise and
     * its caption always end above the 54 px bottom safe margin and the bottom feather.
     */
    fun band(viewport: Float, barHeight: Float, density: Float): Pair<Float, Float> =
        (barHeight + 12f * density) to (viewport - BOTTOM_MARGIN_DP * density)

    /** The bottom margin the current item keeps clear (64 px at 1080p), the depth of the bottom feather too. */
    const val BOTTOM_MARGIN_DP = 32f

}

/** A page's vertical moves: eased, calm, no jump (the same spring family as the lift, a little slower). */
private val PageGlide = androidx.compose.animation.core.spring<Float>(dampingRatio = 1f, stiffness = 300f)

/** A page list's scrolling: no automatic bring-into-view; each item asks [reveal] when focus enters it. */
@OptIn(ExperimentalFoundationApi::class)
class PageScroll internal constructor(
    val list: LazyListState,
    private val scope: CoroutineScope,
    private val barHeightPx: Float,
    private val density: Float,
    internal val rows: BringIntoViewSpec,
) {
    private var running: Job? = null
    private var lastIndex = 0
    /** The items that are rows of a column (they reveal with their neighbour). */
    internal val rowIndexes = mutableSetOf<Int>()

    fun reveal(index: Int, first: Boolean, kind: PageScrollPolicy.Kind) {
        running?.cancel()
        if (first) lastIndex = index
        running = scope.launch(com.snacks.player.tv.LaunchFailures.handler) {
            if (first) {
                list.animateScrollToItem(0)
                return@launch
            }
            var info = list.layoutInfo.visibleItemsInfo.firstOrNull { it.index == index }
            if (info == null) {
                list.scrollToItem(index)
                info = list.layoutInfo.visibleItemsInfo.firstOrNull { it.index == index } ?: return@launch
            }
            val viewport = (list.layoutInfo.viewportEndOffset - list.layoutInfo.viewportStartOffset).toFloat()
            val (bandTop, bandBottom) = PageScrollPolicy.band(viewport, barHeightPx, density)
            // Item offsets count from the content's start; the viewport begins at -beforeContentPadding.
            val start = list.layoutInfo.viewportStartOffset
            var top = (info.offset - start).toFloat()
            var bottom = top + info.size
            // A row of a column brings its neighbour in the direction of travel with it (focus.js pageTarget 'column').
            if (kind == PageScrollPolicy.Kind.Row) {
                val step = if (index >= lastIndex) 1 else -1
                list.layoutInfo.visibleItemsInfo.firstOrNull { it.index == index + step && rowIndexes.contains(it.index) }?.let { n ->
                    top = minOf(top, (n.offset - start).toFloat())
                    bottom = maxOf(bottom, (n.offset - start + n.size).toFloat())
                }
            }
            lastIndex = index
            // The page's last section comes up only as far as it must, so what is above it stays in view (no empty lower
            // screen at the end of a short page).
            val last = index == list.layoutInfo.totalItemsCount - 1
            val policy = if (last) PageScrollPolicy.Kind.Row else kind
            when (val move = PageScrollPolicy.move(false, policy, top, bottom, bandTop, bandBottom)) {
                is PageScrollPolicy.Move.By -> list.animateScrollBy(move.px, PageGlide)
                else -> Unit
            }
        }
    }
}

/** Keys pressed anywhere in the app (MainActivity counts each key down): work saved for a still screen waits for them. */
object KeyActivity {
    @Volatile var count = 0
}

/**
 * A page list's state ([rememberPageScroll], [PageList]) that composes the page's sections ahead of time: while the page
 * is still, every section off screen is composed and measured in the background, one per frame, and kept, so a move
 * only slides the page and never builds a section on the frame it scrolls in (the 80-120 ms frames of a title page's
 * walk on the TV). The list itself, its scrolling and every position are the plain LazyColumn's.
 */
@OptIn(ExperimentalFoundationApi::class)
@Composable
fun rememberPageListState(): LazyListState {
    val scope = rememberCoroutineScope()
    val ahead = remember { AheadPrefetch(scope) }
    return androidx.compose.runtime.saveable.rememberSaveable(
        saver = androidx.compose.runtime.saveable.listSaver(
            save = { listOf(it.firstVisibleItemIndex, it.firstVisibleItemScrollOffset) },
            restore = { LazyListState(it[0], it[1], ahead) },
        ),
    ) { LazyListState(0, 0, ahead) }
}

/**
 * [rememberPageListState]'s prefetch: every item not on screen is asked for once (again after it has scrolled away), and
 * the requests run only once the page has been still for [quietMs] (no scroll, no key), back to back, each with all the
 * time it needs. A list whose items change starts over.
 */
@OptIn(ExperimentalFoundationApi::class)
internal class AheadPrefetch(
    private val scope: CoroutineScope,
    private val quietMs: Long = 500,
) : androidx.compose.foundation.lazy.LazyListPrefetchStrategy, androidx.compose.foundation.lazy.layout.PrefetchScheduler {
    override val prefetchScheduler: androidx.compose.foundation.lazy.layout.PrefetchScheduler get() = this

    private val handles = HashMap<Int, androidx.compose.foundation.lazy.layout.LazyLayoutPrefetchState.PrefetchHandle>()
    private val keys = HashMap<Int, Any>()
    private var total = -1
    private val queue = ArrayDeque<Pair<Boolean, androidx.compose.foundation.lazy.layout.PrefetchRequest>>()
    private var moves = 0
    private var runner: Job? = null
    /** Whether the request being scheduled is one of the first sections below the page's first screen. */
    private var asking = false
    private var opened = false

    override fun androidx.compose.foundation.lazy.LazyListPrefetchScope.onScroll(delta: Float, layoutInfo: androidx.compose.foundation.lazy.LazyListLayoutInfo) {
        moves++
        update(this, layoutInfo)
    }

    override fun androidx.compose.foundation.lazy.LazyListPrefetchScope.onVisibleItemsUpdated(layoutInfo: androidx.compose.foundation.lazy.LazyListLayoutInfo) =
        update(this, layoutInfo)

    override fun androidx.compose.foundation.lazy.layout.NestedPrefetchScope.onNestedPrefetch(firstVisibleItemIndex: Int) = Unit

    private fun update(prefetch: androidx.compose.foundation.lazy.LazyListPrefetchScope, info: androidx.compose.foundation.lazy.LazyListLayoutInfo) {
        val visible = info.visibleItemsInfo
        val changed = info.totalItemsCount != total || visible.any { shown -> keys[shown.index].let { it != null && it != shown.key } }
        if (changed) {
            handles.values.forEach { it.cancel() }
            handles.clear()
            keys.clear()
            total = info.totalItemsCount
        }
        // On screen: the list holds it now (it took the composed-ahead slot, if any; cancelling only drops a request still
        // waiting, e.g. one for the season shown before).
        visible.forEach { shown ->
            keys[shown.index] = shown.key
            handles.remove(shown.index)?.cancel()
        }
        // When the page opens, the two sections just below its first screen (the one a first Down goes to, and the one that
        // move brings into view) are built right after its first frame; the rest wait for a still page.
        val last = visible.maxOfOrNull { it.index } ?: -1
        val first = !opened && visible.isNotEmpty()
        if (first) opened = true
        for (index in 0 until info.totalItemsCount) {
            if (index !in handles && visible.none { it.index == index }) {
                asking = first && index in (last + 1)..(last + 2)
                handles[index] = prefetch.schedulePrefetch(index)
                asking = false
            }
        }
    }

    override fun schedulePrefetch(prefetchRequest: androidx.compose.foundation.lazy.layout.PrefetchRequest) {
        if (asking) queue.add(queue.indexOfFirst { !it.first }.let { if (it < 0) queue.size else it }, true to prefetchRequest) else queue.addLast(false to prefetchRequest)
        if (runner?.isActive != true) runner = scope.launch(com.snacks.player.tv.LaunchFailures.handler) { drain() }
    }

    private fun activity() = moves + KeyActivity.count

    private suspend fun drain() {
        // First the sections a first Down needs, once the page has drawn its first frame (no stillness asked).
        if (queue.firstOrNull()?.first == true) androidx.compose.runtime.withFrameNanos { }
        while (queue.firstOrNull()?.first == true) {
            run(queue.removeFirst().second)
            androidx.compose.runtime.withFrameNanos { }
        }
        var stillAt = -1
        while (queue.isNotEmpty()) {
            if (activity() != stillAt) {
                var seen = activity()
                kotlinx.coroutines.delay(quietMs)
                while (activity() != seen) {
                    seen = activity()
                    kotlinx.coroutines.delay(quietMs)
                }
                stillAt = seen
            }
            run(queue.removeFirst().second)
            // The next one after the main thread has had its turn (input first).
            kotlinx.coroutines.delay(16)
        }
    }

    private fun run(request: androidx.compose.foundation.lazy.layout.PrefetchRequest) {
        var rounds = 0
        while (with(request) { Unlimited.execute() } && rounds++ < 8) Unit
    }

    private object Unlimited : androidx.compose.foundation.lazy.layout.PrefetchRequestScope {
        override fun availableTimeNanos(): Long = Long.MAX_VALUE
    }
}

/**
 * A row of cards that has its next cards ready: the [ahead] beyond the edge it last moved towards (its end, to start with)
 * are composed and measured (their pictures asked for, their captions laid out) in the idle time between frames, before a
 * move brings one on, so the frame that scrolls a card on only places it. As the row moves on, the ones that come on are
 * its own and new ones are asked for; a move the other way lets those go and asks for the ones on that side. Lists of cards inside an item composed ahead (a section of rows) have their first [nested]
 * composed with it. Nothing is drawn differently: only when the work is done.
 */
@OptIn(ExperimentalFoundationApi::class)
class NearPrefetch(
    private val ahead: Int = NEAR_AHEAD,
    private val nested: Int = NEAR_NESTED,
) : androidx.compose.foundation.lazy.LazyListPrefetchStrategy {
    override val prefetchScheduler: androidx.compose.foundation.lazy.layout.PrefetchScheduler? get() = PrefetchProbe.scheduler

    private val handles = HashMap<Int, androidx.compose.foundation.lazy.layout.LazyLayoutPrefetchState.PrefetchHandle>()
    private val keys = HashMap<Int, Any>()
    private var total = -1
    private var forward = true

    override fun androidx.compose.foundation.lazy.LazyListPrefetchScope.onScroll(delta: Float, layoutInfo: androidx.compose.foundation.lazy.LazyListLayoutInfo) {
        // (Its way: a negative delta moves the content back, towards the list's end coming on.)
        if (delta != 0f) forward = delta < 0f
        keep(this, layoutInfo)
    }

    override fun androidx.compose.foundation.lazy.LazyListPrefetchScope.onVisibleItemsUpdated(layoutInfo: androidx.compose.foundation.lazy.LazyListLayoutInfo) =
        keep(this, layoutInfo)

    override fun androidx.compose.foundation.lazy.layout.NestedPrefetchScope.onNestedPrefetch(firstVisibleItemIndex: Int) {
        repeat(nested) { schedulePrefetch(firstVisibleItemIndex + it) }
    }

    private fun keep(prefetch: androidx.compose.foundation.lazy.LazyListPrefetchScope, info: androidx.compose.foundation.lazy.LazyListLayoutInfo) {
        val shown = info.visibleItemsInfo
        if (shown.isEmpty()) return
        // The list's items changed (a reload: fewer, or another where one was shown): what was asked for may be other cards
        // now. More at its end (a next page) changes nothing asked for.
        if (info.totalItemsCount < total || shown.any { item -> keys[item.index].let { it != null && it != item.key } }) {
            handles.values.forEach { it.cancel() }
            handles.clear()
            keys.clear()
        }
        total = info.totalItemsCount
        shown.forEach { keys[it.index] = it.key }
        val first = shown.first().index
        val last = shown.last().index
        val wanted = nearIndices(first, last, total, ahead, forward)
        // On screen now (it took the slot composed for it), or the other way: let go (cancelling a used one does nothing).
        handles.keys.filter { it !in wanted }.forEach { handles.remove(it)?.cancel() }
        for (index in wanted) if (index !in handles) handles[index] = prefetch.schedulePrefetch(index)
    }
}

/**
 * A grid of cards that has its next lines ready, as [NearPrefetch] does a row's cards: the [ahead] lines beyond the edge
 * it last moved towards (its foot, to start with) composed and measured in idle time, so a Down (or, going up, an Up)
 * only places a line that is already built.
 */
@OptIn(ExperimentalFoundationApi::class)
class NearLinePrefetch(
    private val ahead: Int = NEAR_LINES_AHEAD,
) : androidx.compose.foundation.lazy.grid.LazyGridPrefetchStrategy {
    override val prefetchScheduler: androidx.compose.foundation.lazy.layout.PrefetchScheduler? get() = PrefetchProbe.scheduler

    private val handles = HashMap<Int, List<androidx.compose.foundation.lazy.layout.LazyLayoutPrefetchState.PrefetchHandle>>()
    private val keys = HashMap<Int, Any>()
    private var total = -1
    private var forward = true

    override fun androidx.compose.foundation.lazy.grid.LazyGridPrefetchScope.onScroll(delta: Float, layoutInfo: androidx.compose.foundation.lazy.grid.LazyGridLayoutInfo) {
        // (Its way: a negative delta moves the content back, towards the list's end coming on.)
        if (delta != 0f) forward = delta < 0f
        keep(this, layoutInfo)
    }

    override fun androidx.compose.foundation.lazy.grid.LazyGridPrefetchScope.onVisibleItemsUpdated(layoutInfo: androidx.compose.foundation.lazy.grid.LazyGridLayoutInfo) =
        keep(this, layoutInfo)

    override fun androidx.compose.foundation.lazy.layout.NestedPrefetchScope.onNestedPrefetch(firstVisibleItemIndex: Int) = Unit

    private fun keep(prefetch: androidx.compose.foundation.lazy.grid.LazyGridPrefetchScope, info: androidx.compose.foundation.lazy.grid.LazyGridLayoutInfo) {
        val shown = info.visibleItemsInfo
        if (shown.isEmpty()) return
        if (info.totalItemsCount < total || shown.any { item -> keys[item.index].let { it != null && it != item.key } }) {
            handles.values.flatten().forEach { it.cancel() }
            handles.clear()
            keys.clear()
        }
        total = info.totalItemsCount
        shown.forEach { keys[it.index] = it.key }
        val vertical = info.orientation == androidx.compose.foundation.gestures.Orientation.Vertical
        val lines = shown.map { if (vertical) it.row else it.column }
        val first = lines.min()
        val last = lines.max()
        // The lines there are: as many as the items fill (the last one partly).
        val perLine = shown.count { (if (vertical) it.row else it.column) == first }.coerceAtLeast(1)
        val wanted = nearIndices(first, last, (total + perLine - 1) / perLine, ahead, forward)
        handles.keys.filter { it !in wanted }.forEach { line -> handles.remove(line)?.forEach { it.cancel() } }
        for (line in wanted) if (line !in handles) handles[line] = prefetch.scheduleLinePrefetch(line)
    }
}

/**
 * Tests only: the scheduler [NearPrefetch] and [NearLinePrefetch] run their requests on when set (Robolectric's own runs
 * none). Null as the app runs: the platform's, in the idle time between frames.
 */
@OptIn(ExperimentalFoundationApi::class)
internal object PrefetchProbe {
    @Volatile var scheduler: androidx.compose.foundation.lazy.layout.PrefetchScheduler? = null
}

/** A row of cards' state with [NearPrefetch]. */
@OptIn(ExperimentalFoundationApi::class)
@Composable
fun rememberNearRowState(): LazyListState =
    if (com.snacks.player.tv.PerfSwitches.noNear) androidx.compose.foundation.lazy.rememberLazyListState()
    else androidx.compose.foundation.lazy.rememberLazyListState(prefetchStrategy = remember { NearPrefetch() })

/** A grid of cards' state with [NearLinePrefetch]. */
@OptIn(ExperimentalFoundationApi::class)
@Composable
fun rememberNearGridState(): androidx.compose.foundation.lazy.grid.LazyGridState =
    if (com.snacks.player.tv.PerfSwitches.noNear) androidx.compose.foundation.lazy.grid.rememberLazyGridState()
    else androidx.compose.foundation.lazy.grid.rememberLazyGridState(prefetchStrategy = remember { NearLinePrefetch() })

/** [rememberNearGridState]'s state, made outside composition (a grid kept per type). */
@OptIn(ExperimentalFoundationApi::class)
fun nearGridState(): androidx.compose.foundation.lazy.grid.LazyGridState =
    if (com.snacks.player.tv.PerfSwitches.noNear) androidx.compose.foundation.lazy.grid.LazyGridState()
    else androidx.compose.foundation.lazy.grid.LazyGridState(prefetchStrategy = NearLinePrefetch())

/** The indices just off a list's edge ([first] to [last] on screen, [count] in all): the [ahead] after it, or ([forward] false) before it, nearest first. Pure. */
internal fun nearIndices(first: Int, last: Int, count: Int, ahead: Int, forward: Boolean): List<Int> =
    if (forward) ((last + 1)..minOf(last + ahead, count - 1)).toList() else (maxOf(0, first - ahead) until first).reversed().toList()

/** How many cards beyond a row's edge, and lines beyond a grid's, are kept ready; and how many of a nested row's first. */
private const val NEAR_AHEAD = 2
private const val NEAR_LINES_AHEAD = 1
private const val NEAR_NESTED = 4

/** Lists of a page take their scrolling from [PageScroll] only. */
@OptIn(ExperimentalFoundationApi::class)
private object NoAutoScroll : BringIntoViewSpec {
    override fun calculateScrollDistance(offset: Float, size: Float, containerSize: Float): Float = 0f
}

/**
 * A page list's scroller. Wrap the page's LazyColumn in [PageList] and each item's content in [PageItem]. [barHeight]: the
 * top bar over the page (0 when none).
 */
@OptIn(ExperimentalFoundationApi::class)
@Composable
fun rememberPageScroll(list: LazyListState, barHeight: androidx.compose.ui.unit.Dp = 49.dp): PageScroll {
    val scope = rememberCoroutineScope()
    val density = LocalDensity.current
    val rows = LocalBringIntoViewSpec.current
    return remember(list) { PageScroll(list, scope, with(density) { barHeight.toPx() }, density.density, rows) }
}

/**
 * The page's LazyColumn goes inside: it never scrolls by itself when focus moves. Up and Down move at most once a frame:
 * a press arriving before the last move has been laid out waits for the next frame and then moves by the same focus
 * search, so quick presses each move one section or row (several in one frame used to lose one).
 */
@OptIn(ExperimentalFoundationApi::class)
@Composable
fun PageList(content: @Composable () -> Unit) {
    val focusManager = androidx.compose.ui.platform.LocalFocusManager.current
    val scope = rememberCoroutineScope()
    val presses = remember { VerticalPresses() }
    CompositionLocalProvider(LocalBringIntoViewSpec provides NoAutoScroll) {
        androidx.compose.foundation.layout.Box(
            Modifier.onPreviewKeyEvent { event -> presses.offer(event, scope, focusManager) },
            propagateMinConstraints = true,
        ) { content() }
    }
}

/** [PageList]'s vertical presses: the first in a frame goes through, later ones queue and move one per frame. */
internal class VerticalPresses {
    private val queued = ArrayDeque<androidx.compose.ui.focus.FocusDirection>()
    private var busy = false

    fun offer(event: androidx.compose.ui.input.key.KeyEvent, scope: CoroutineScope, focus: androidx.compose.ui.focus.FocusManager): Boolean {
        if (event.type != androidx.compose.ui.input.key.KeyEventType.KeyDown) return false
        val direction = when (event.key) {
            androidx.compose.ui.input.key.Key.DirectionDown -> androidx.compose.ui.focus.FocusDirection.Down
            androidx.compose.ui.input.key.Key.DirectionUp -> androidx.compose.ui.focus.FocusDirection.Up
            else -> return false
        }
        if (!busy) {
            busy = true
            scope.launch(com.snacks.player.tv.LaunchFailures.handler) { drain(focus) }
            return false
        }
        queued.addLast(direction)
        return true
    }

    private suspend fun drain(focus: androidx.compose.ui.focus.FocusManager) {
        while (true) {
            androidx.compose.runtime.withFrameNanos { }
            val next = queued.removeFirstOrNull() ?: break
            focus.moveFocus(next)
        }
        busy = false
    }
}

/**
 * One item of a page list: reveals itself by the policy when focus enters it (not when focus moves inside it, so moving
 * between its buttons never scrolls the page). Rows inside keep the usual sideways scrolling.
 */
@OptIn(ExperimentalFoundationApi::class)
@Composable
fun PageItem(
    scroll: PageScroll,
    index: Int,
    first: Boolean = false,
    kind: PageScrollPolicy.Kind = PageScrollPolicy.Kind.Section,
    /** A name for the tests (which part of the page it is: its far edges are checked); nothing drawn changes. */
    tag: String? = null,
    content: @Composable () -> Unit,
) {
    val had = remember { booleanArrayOf(false) }
    if (kind == PageScrollPolicy.Kind.Row) scroll.rowIndexes.add(index) else scroll.rowIndexes.remove(index)
    CompositionLocalProvider(LocalBringIntoViewSpec provides scroll.rows) {
        androidx.compose.foundation.layout.Box(
            Modifier.onFocusChanged {
                if (it.hasFocus && !had[0]) scroll.reveal(index, first, kind)
                had[0] = it.hasFocus
            }.then(if (tag != null) Modifier.testTag(tag) else Modifier),
        ) { content() }
    }
}

/**
 * A row of buttons on a page (a title's actions): focus coming back into it from above or below returns to the button
 * that was current, not to whichever sits nearest.
 */
@OptIn(androidx.compose.ui.ExperimentalComposeUiApi::class)
fun Modifier.buttonRow(): Modifier = this.then(Modifier.focusRestorer().focusGroup())

/**
 * A list's top edge clears once it has scrolled: the top [clear] is fully transparent and the next [height] feathers in,
 * so whatever has scrolled up there (the end of the section above) is gone, never left cut in half. Nothing at rest.
 */
fun Modifier.fadeTopEdge(enabled: Boolean, height: androidx.compose.ui.unit.Dp = 28.dp, clear: androidx.compose.ui.unit.Dp = 0.dp): Modifier =
    if (!enabled) this else this
        .then(Modifier.graphicsLayer { compositingStrategy = androidx.compose.ui.graphics.CompositingStrategy.Offscreen })
        .drawWithContent {
            drawContent()
            val solid = (clear.toPx() / size.height).coerceIn(0f, 1f)
            val fade = ((clear + height).toPx() / size.height).coerceIn(solid, 1f)
            drawRect(
                androidx.compose.ui.graphics.Brush.verticalGradient(
                    0f to androidx.compose.ui.graphics.Color.Transparent, solid to androidx.compose.ui.graphics.Color.Transparent,
                    fade to androidx.compose.ui.graphics.Color.Black,
                ),
                blendMode = androidx.compose.ui.graphics.BlendMode.DstIn,
            )
        }


/**
 * A list's foot and top feather out in ONE offscreen layer (cheaper on the TV than a layer per edge): the top over
 * [topHeight] while [top] (it has scrolled), the foot over [bottomHeight] while [bottom] (there is more below). Nothing
 * is ever hidden: whatever sits at an edge stays where it is and only softens into it.
 */
fun Modifier.fadeEdges(
    top: Boolean,
    bottom: Boolean,
    topHeight: androidx.compose.ui.unit.Dp = 22.dp,
    bottomHeight: androidx.compose.ui.unit.Dp = 24.dp,
): Modifier =
    if (!top && !bottom) this else this
        .then(Modifier.graphicsLayer { compositingStrategy = androidx.compose.ui.graphics.CompositingStrategy.Offscreen })
        .drawWithContent {
            drawContent()
            val black = androidx.compose.ui.graphics.Color.Black
            val clear = androidx.compose.ui.graphics.Color.Transparent
            if (top) {
                val h = topHeight.toPx()
                drawRect(
                    androidx.compose.ui.graphics.Brush.verticalGradient(0f to clear, 1f to black, startY = 0f, endY = h),
                    size = androidx.compose.ui.geometry.Size(size.width, h),
                    blendMode = androidx.compose.ui.graphics.BlendMode.DstIn,
                )
            }
            if (bottom) {
                val h = bottomHeight.toPx()
                drawRect(
                    androidx.compose.ui.graphics.Brush.verticalGradient(0f to black, 1f to clear, startY = size.height - h, endY = size.height),
                    topLeft = androidx.compose.ui.geometry.Offset(0f, size.height - h),
                    size = androidx.compose.ui.geometry.Size(size.width, h),
                    blendMode = androidx.compose.ui.graphics.BlendMode.DstIn,
                )
            }
        }

/**
 * The sideways rule for a row of cards ([card] wide, [gap] apart, the row's first card on the page [gutter]): the current
 * card settles in the row's SECOND slot, so the card before it shows whole on the gutter and the one before that peeks in
 * at the screen's left edge, the cue that there is more that way. At the row's start the first card stays on the gutter
 * (a row never scrolls before its start), and at its end the row stops where its last card is (it never scrolls past it),
 * so a row only moves as far as that needs and a row that fits never moves.
 */
@OptIn(ExperimentalFoundationApi::class)
@Composable
fun rememberSecondSlotSpec(
    card: androidx.compose.ui.unit.Dp,
    gap: androidx.compose.ui.unit.Dp,
    gutter: androidx.compose.ui.unit.Dp = 60.dp,
): BringIntoViewSpec {
    val slot = with(LocalDensity.current) { (gutter + card + gap).toPx() }
    return remember(slot) { SecondSlot(slot) }
}

/** [rememberSecondSlotSpec]'s rule, pure: the scroll that puts a card's leading edge at [slot] px into the row. */
@OptIn(ExperimentalFoundationApi::class)
class SecondSlot(val slot: Float) : BringIntoViewSpec {
    override val scrollAnimationSpec: androidx.compose.animation.core.AnimationSpec<Float>
        get() = ScrollSpeedProbe.spec ?: BringIntoViewSpec.DefaultScrollAnimationSpec

    override fun calculateScrollDistance(offset: Float, size: Float, containerSize: Float): Float = offset - slot
}

/**
 * Tests only: the rows' and the rail's scrolls to a newly focused card run on [spec] (a TV's few frames, or slower) instead
 * of Compose's own. Null as the app runs.
 */
internal object ScrollSpeedProbe {
    @Volatile var spec: androidx.compose.animation.core.AnimationSpec<Float>? = null
}

/**
 * How far an item still travels along one axis before a scroll under a slot rule has settled it: the rule's scroll (its
 * leading edge [offset] from the container's start, less [slot], where the rule puts it), cut to what the container can
 * still scroll back ([back]) and on ([forward]). The item moves against its scroll: negative is toward the start. Pure.
 */
internal fun stillToTravel(offset: Float, slot: Float, back: Float, forward: Float): Float = -(offset - slot).coerceIn(-back, forward)

/**
 * A lazy row's room to scroll back and on (px), its cards all one size, [stride] apart start to start: from its first
 * visible card ([firstIndex], its start [firstOffset]) and its last ([lastIndex], its end [lastEnd]), its [count] cards,
 * and where its content's end stands once the row is scrolled to its end ([contentEnd]: the viewport's end less the row's
 * end padding), all in the row's own measure (LazyListLayoutInfo's offsets). Pure.
 */
internal fun rowRoom(firstIndex: Int, firstOffset: Int, lastIndex: Int, lastEnd: Int, count: Int, stride: Int, contentEnd: Int): Pair<Float, Float> {
    val back = (firstIndex * stride - firstOffset).coerceAtLeast(0)
    val end = lastEnd + (count - 1 - lastIndex) * stride
    return back.toFloat() to (end - contentEnd).coerceAtLeast(0).toFloat()
}

/**
 * A row of cards under the second-slot rule: wrap the row in it. Its cards are [rowCard]s: the row notes the current one in
 * the screen's focus ledger, so their surfaces take no ledger place of their own ([LocalRowKeeps]).
 */
@OptIn(ExperimentalFoundationApi::class)
@Composable
fun SecondSlotRow(
    card: androidx.compose.ui.unit.Dp,
    gap: androidx.compose.ui.unit.Dp,
    gutter: androidx.compose.ui.unit.Dp = 60.dp,
    content: @Composable () -> Unit,
) {
    CompositionLocalProvider(LocalBringIntoViewSpec provides rememberSecondSlotSpec(card, gap, gutter), LocalRowKeeps provides true) { content() }
}

/**
 * How focus enters a row of cards from above or below: it lands on the card that was current in that row last time, or
 * on its first card if the row has not been visited, and the row keeps its scroll (it never jumps sideways because focus
 * came in from a different column). Put [rowEntry] on the row and [rowCard] on each card. A card asked for focus
 * directly (a screen's first focus, Back to the card that opened a title) is not affected.
 */
class RowEntry {
    internal val cards = HashMap<Int, androidx.compose.ui.focus.FocusRequester>()
    internal var last = -1

    /** The cards by their title (rowCard's key), and the title last current here: entering comes back to it wherever it now sits. */
    internal val byKey = HashMap<Any, androidx.compose.ui.focus.FocusRequester>()
    internal var lastKey: Any? = null

    /** The screen's focus ledger: a card taking focus notes itself there (its surface takes no place of its own: [LocalRowKeeps]). */
    internal var kept: KeptFocus? = null

    /**
     * Where focus coming into the row goes: the last current card, else the first, else the usual search; only a card
     * that is on the screen right now (one leaving in this very pass is not: [isAttached]).
     */
    fun target(): androidx.compose.ui.focus.FocusRequester {
        // A row whose cards name their titles: the title last current, else (it is gone, or off this screen) the first card.
        val key = lastKey
        if (key != null) return byKey[key]?.takeIf { it.isAttached } ?: cards[0]?.takeIf { it.isAttached } ?: androidx.compose.ui.focus.FocusRequester.Default
        return cards[last]?.takeIf { it.isAttached } ?: cards[0]?.takeIf { it.isAttached } ?: androidx.compose.ui.focus.FocusRequester.Default
    }

    /**
     * The card at [index] is about to leave the row (hidden from Continue watching): focus first to the card after it, else
     * the one before, so it stays in the row instead of falling back to the top of the screen. False when neither is there.
     */
    fun focusNeighbour(index: Int): Boolean =
        cards[index + 1]?.requestFocusIfAttached() == true || cards[index - 1]?.requestFocusIfAttached() == true

    /** The requester of this row's card that has focus now (null: none of its cards has). */
    internal var focused: androidx.compose.ui.focus.FocusRequester? = null

    /**
     * (Timing builds, `rowmoves`:) Left or Right from a card of this row ([list]): straight to the card beside it through
     * its requester, when that card is laid out on the screen (no two-dimensional search through the page). False (the
     * usual search, as before) for anything else: another key, no card that way (the row's start or end), or that card
     * not laid out yet. The focused card's place is read now, from the row's cards as they are.
     */
    internal fun move(event: androidx.compose.ui.input.key.KeyEvent, list: LazyListState): Boolean {
        if (!com.snacks.player.tv.PerfSwitches.rowMoves) return false
        if (event.type != androidx.compose.ui.input.key.KeyEventType.KeyDown) return false
        val step = when (event.key) {
            androidx.compose.ui.input.key.Key.DirectionRight -> 1
            androidx.compose.ui.input.key.Key.DirectionLeft -> -1
            else -> return false
        }
        val requester = focused ?: return false
        val from = cards.entries.firstOrNull { it.value === requester }?.key ?: return false
        val target = from + step
        if (list.layoutInfo.visibleItemsInfo.none { it.index == target }) return false
        return cards[target]?.requestFocusIfAttached() == true
    }
}

@Composable
fun rememberRowEntry(): RowEntry {
    val kept = LocalKeptFocus.current
    return remember { RowEntry() }.also { it.kept = kept }
}

@OptIn(androidx.compose.ui.ExperimentalComposeUiApi::class)
fun Modifier.rowEntry(entry: RowEntry, list: LazyListState? = null): Modifier =
    this.then(Modifier.focusProperties {
        // Only a vertical move into the row: a card asked for focus directly keeps it.
        enter = { direction ->
            if (direction == androidx.compose.ui.focus.FocusDirection.Up || direction == androidx.compose.ui.focus.FocusDirection.Down) entry.target()
            else androidx.compose.ui.focus.FocusRequester.Default
        }
        // Right at the row's end goes nowhere: focus stays on its last card (it never jumps up into the top bar). Every
        // other way out (Left, Up, Down) is the usual search, as before.
        exit = { direction ->
            if (direction == androidx.compose.ui.focus.FocusDirection.Right) androidx.compose.ui.focus.FocusRequester.Cancel
            else androidx.compose.ui.focus.FocusRequester.Default
        }
    }).focusGroup()
        // (Timing builds, `rowmoves`:) Left and Right along the row straight to the card beside (RowEntry.move).
        .then(if (list == null) Modifier else Modifier.onPreviewKeyEvent { entry.move(it, list) })

@Composable
fun Modifier.rowCard(entry: RowEntry, index: Int, key: Any? = null): Modifier {
    val requester = remember { androidx.compose.ui.focus.FocusRequester() }
    androidx.compose.runtime.DisposableEffect(entry, index, key) {
        entry.cards[index] = requester
        if (key != null) entry.byKey[key] = requester
        onDispose {
            if (entry.cards[index] === requester) entry.cards.remove(index)
            if (key != null && entry.byKey[key] === requester) entry.byKey.remove(key)
        }
    }
    return this.then(
        Modifier.focusHandle(requester).onFocusChanged {
            if (it.hasFocus) {
                entry.focused = requester
                entry.last = index
                entry.lastKey = key
                if (!FocusKeeper.oldDesign) entry.kept?.focused(requester)
            } else if (entry.focused === requester) {
                entry.focused = null
            }
        },
    )
}

/** The list's foot feathers out (over [height]) while there is more below, so what continues off screen is never cut. */
fun Modifier.fadeBottomEdge(enabled: Boolean, height: androidx.compose.ui.unit.Dp = PageScrollPolicy.BOTTOM_MARGIN_DP.dp): Modifier =
    if (!enabled) this else this
        .then(Modifier.graphicsLayer { compositingStrategy = androidx.compose.ui.graphics.CompositingStrategy.Offscreen })
        .drawWithContent {
            drawContent()
            val fade = (height.toPx() / size.height).coerceIn(0f, 1f)
            drawRect(
                androidx.compose.ui.graphics.Brush.verticalGradient((1f - fade) to androidx.compose.ui.graphics.Color.Black, 1f to androidx.compose.ui.graphics.Color.Transparent),
                blendMode = androidx.compose.ui.graphics.BlendMode.DstIn,
            )
        }

