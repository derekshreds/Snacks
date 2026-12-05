package com.snacks.player.tv.ui

import androidx.compose.foundation.layout.fillMaxHeight
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.background
import androidx.compose.foundation.border
import androidx.compose.foundation.verticalScroll
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.heightIn
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.layout.widthIn
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.shadow
import androidx.compose.ui.draw.drawWithContent
import androidx.compose.ui.focus.onFocusChanged
import androidx.compose.ui.input.key.onPreInterceptKeyBeforeSoftKeyboard
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.text.TextStyle
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.unit.IntOffset
import androidx.compose.ui.unit.IntRect
import androidx.compose.ui.unit.IntSize
import androidx.compose.ui.unit.LayoutDirection
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.em
import androidx.compose.ui.unit.sp
import androidx.compose.ui.window.Popup
import androidx.compose.ui.window.PopupPositionProvider
import androidx.compose.ui.window.PopupProperties
import androidx.compose.ui.input.key.onPreviewKeyEvent
import androidx.tv.material3.ClickableSurfaceDefaults
import androidx.tv.material3.Surface
import androidx.tv.material3.Text
import androidx.compose.ui.graphics.graphicsLayer
import kotlinx.coroutines.isActive
import kotlinx.coroutines.launch
import androidx.compose.ui.layout.layout
import androidx.compose.ui.focus.focusProperties
import androidx.compose.ui.focus.focusRequester
import androidx.compose.ui.semantics.clearAndSetSemantics
import androidx.compose.foundation.focusGroup
import androidx.compose.ui.layout.onGloballyPositioned
import androidx.compose.ui.layout.positionInRoot
import androidx.compose.ui.layout.onPlaced
import androidx.compose.ui.platform.testTag

/** One row of a menu: its label, an optional icon and hint, and a ✓ when it is the chosen one. */
data class MenuEntry(val label: String, val icon: String? = null, val checked: Boolean = false, val hint: String? = null, val enabled: Boolean = true, val onSelect: () -> Unit)

/**
 * A compact menu anchored to the control that opened it: a generously rounded panel (14 dp) on e3 with a hairline and a
 * soft popover shadow; an optional caps label; rows in body-sm 500 with an icon in text-2; the chosen row's ✓ at its right
 * in the accent. The current row brightens on a soft platter and lifts a little (no white box); its text stays light. The
 * panel eases in (fade and a short rise) and out again on a choice or Back. It opens [above] its anchor or below it,
 * aligned to the anchor's start (or end). Declare it inside the anchor's layout.
 */
@Composable
fun MenuPopover(
    label: String?,
    entries: List<MenuEntry>,
    onDismiss: () -> Unit,
    above: Boolean = false,
    alignEnd: Boolean = false,
    gap: androidx.compose.ui.unit.Dp = 8.dp,
    onScreen: Boolean = false,
) = MenuPopover(listOf(label to entries), onDismiss, above, alignEnd, gap, onScreen)

/** A menu of labelled groups (the player's Audio & subtitles panel: AUDIO, then SUBTITLES). */
@OptIn(androidx.compose.ui.ExperimentalComposeUiApi::class)
@Composable
fun MenuPopover(
    groups: List<Pair<String?, List<MenuEntry>>>,
    onDismiss: () -> Unit,
    above: Boolean = false,
    alignEnd: Boolean = false,
    gap: androidx.compose.ui.unit.Dp = 8.dp,
    /** Kept on the screen: below the top bar and above the foot (a long list then scrolls within what room there is). */
    onScreen: Boolean = false,
) {
    val density = androidx.compose.ui.platform.LocalDensity.current
    val gapPx = with(density) { gap.roundToPx() }
    val roomPx = with(density) { MENU_SHADOW_ROOM.roundToPx() }
    val topPx = with(density) { MENU_SAFE_TOP.roundToPx() }
    val bottomPx = with(density) { MENU_SAFE_BOTTOM.roundToPx() }
    val provider = remember(above, alignEnd, gapPx, roomPx, onScreen, topPx, bottomPx) {
        object : PopupPositionProvider {
            override fun calculatePosition(anchorBounds: IntRect, windowSize: IntSize, layoutDirection: LayoutDirection, popupContentSize: IntSize): IntOffset {
                // The window carries a margin of [roomPx] round the menu for its shadow: place the menu, not the window.
                val x = (if (alignEnd) anchorBounds.right - popupContentSize.width + roomPx else anchorBounds.left - roomPx)
                    .coerceIn(-roomPx, (windowSize.width - popupContentSize.width + roomPx).coerceAtLeast(0))
                val wantsAbove = above || anchorBounds.bottom + gapPx + popupContentSize.height - roomPx > windowSize.height
                val y = if (wantsAbove) anchorBounds.top - gapPx - popupContentSize.height + roomPx else anchorBounds.bottom + gapPx - roomPx
                val placed = y.coerceIn(-roomPx, (windowSize.height - popupContentSize.height + roomPx).coerceAtLeast(0))
                // Kept on the screen: a menu that would reach under the top bar or past the screen's foot moves only as far as
                // it takes to stay between them; any other is placed as ever.
                if (onScreen && (placed + roomPx < topPx || placed + popupContentSize.height - roomPx > windowSize.height)) {
                    val highest = topPx - roomPx
                    return IntOffset(x, y.coerceIn(highest, (windowSize.height - bottomPx - popupContentSize.height + roomPx).coerceAtLeast(highest)))
                }
                return IntOffset(x, placed)
            }
        }
    }
    // (On the screen: a long list's rows no taller than the room between the top bar and the foot.)
    val screenHeight = androidx.compose.ui.platform.LocalConfiguration.current.screenHeightDp.dp
    val rowsMost = if (onScreen) screenHeight - MENU_SAFE_TOP - MENU_SAFE_BOTTOM - MENU_PANEL_PADDING * 2 else null
    val shown = remember { androidx.compose.animation.core.Animatable(0f) }
    var closing by remember { mutableStateOf(false) }
    val scope = androidx.compose.runtime.rememberCoroutineScope()
    // The popup is a window of its own, and its first frame can come late on the TV: the menu starts easing in only once
    // that window has drawn (still transparent), so the whole ~200 ms shows instead of being spent before it appears.
    val drawn = remember { booleanArrayOf(false) }
    androidx.compose.runtime.LaunchedEffect(Unit) {
        var frames = 0
        while (!drawn[0] && frames++ < 8) androidx.compose.runtime.withFrameNanos { }
        // (Closed already, a key at once after the one that opened it: it never eases in, so its easing out goes on.)
        if (!closing) shown.animateTo(1f, androidx.compose.animation.core.tween(MENU_IN_MS, easing = Settle))
    }
    // Its window (as it is composed), for keys pressed while it closes.
    val windowOf = remember { arrayOfNulls<android.view.View>(1) }
    // Closing eases out first, then the menu goes (and a choice takes effect). Keys pressed meanwhile (they reach its
    // window, not the page) are kept, and act on the page once the window has gone and focus is back in the page, as slow
    // presses would (Transits).
    val close: (() -> Unit) -> Unit = { after ->
        if (!closing) {
            closing = true
            // (A Back too, whichever window it reaches: its release can come once this window has gone.)
            windowOf[0]?.let { window -> Transits.begin(MENU_CLOSE_MOST_MS, keepsBack = true) { !window.isAttachedToWindow && ArrivingScreen.focusInTop && Transits.focusSettled } }
            scope.launch(com.snacks.player.tv.LaunchFailures.handler) {
                // The ease out cut short by another (the ease in, a moment late): the menu goes all the same, never left up
                // closing for good, taking no Select or Back.
                try {
                    shown.animateTo(0f, androidx.compose.animation.core.tween(MENU_OUT_MS, easing = Settle))
                } catch (interrupted: kotlinx.coroutines.CancellationException) {
                    if (!isActive) throw interrupted
                    shown.snapTo(0f)
                }
                after()
            }
        }
    }
    val rise = with(density) { MENU_RISE.toPx() } * (if (above) 1f else -1f)
    // (Open, its window takes Back itself, on the release, and closes it. Closing, a Back there is the closing menu's
    // before the window's own handling sees it, below: its key-down is its press, kept for the page however its release
    // goes, HeldKeys.closingBack.)
    Popup(
        popupPositionProvider = provider,
        onDismissRequest = {
            if (closing) {
                BackLog.note { "at the closing menu, by its window's own handling: kept" }
                HeldKeys.keepBack()
            } else {
                BackLog.note { "at the open menu: its release closes it" }
                close(onDismiss)
            }
        },
        properties = PopupProperties(focusable = true),
    ) {
        // Its window, where kept keys let through go while it is open (HeldKeys, MenuWindows), as the remote's do.
        val menuWindow = androidx.compose.ui.platform.LocalView.current
        windowOf[0] = menuWindow
        androidx.compose.runtime.DisposableEffect(menuWindow) {
            MenuWindows.opened(menuWindow)
            onDispose { MenuWindows.closed(menuWindow) }
        }
        androidx.compose.foundation.layout.Box(
            Modifier.padding(MENU_SHADOW_ROOM)
                // Closing: a key is kept for the page (above), not taken by the rows easing out. Open: a direction's press arms
                // the cursor's tick (its own window: the activity never sees it).
                .onPreviewKeyEvent { event ->
                    if (closing) return@onPreviewKeyEvent HeldKeys.take(event.nativeKeyEvent)
                    NavSound.key(menuWindow, event.nativeKeyEvent)
                    false
                }
                // Closing: a Back is the closing menu's, before its window's own Back handling (which takes it first of
                // all, and would take its key-down for a release that may never come: lost with the window).
                .onPreInterceptKeyBeforeSoftKeyboard { event ->
                    closing && event.nativeKeyEvent.keyCode == android.view.KeyEvent.KEYCODE_BACK && HeldKeys.closingBack(event.nativeKeyEvent)
                }
                .drawWithContent { drawn[0] = true; drawContent() }
                .graphicsLayer {
                    val t = shown.value
                    alpha = t
                    translationY = (1f - t) * rise
                    // A slight grow from 0.96 out of the side it opens from (its anchor).
                    val s = MENU_FROM_SCALE + (1f - MENU_FROM_SCALE) * t
                    scaleX = s
                    scaleY = s
                    transformOrigin = androidx.compose.ui.graphics.TransformOrigin(if (alignEnd) 1f else 0f, if (above) 1f else 0f)
                },
        ) {
            // (Its window has its own density: the app's text size again.)
            TextScaled {
                MenuBody(groups, rowsMost = rowsMost) { entry ->
                    close {
                        onDismiss()
                        entry.onSelect()
                    }
                }
            }
        }
    }
}

/**
 * The menu panel itself, wherever it is shown: the rounded panel (14 dp) on e3 with its hairline and soft shadow, an
 * optional caps label per group, the rows (the chosen one first focused). [onRow] is a row's Select.
 */
@Composable
private fun MenuBody(
    groups: List<Pair<String?, List<MenuEntry>>>,
    open: androidx.compose.runtime.State<Boolean>? = null,
    /** At most how tall a long list's rows stand (less than their own height where the screen has less room). */
    rowsMost: androidx.compose.ui.unit.Dp? = null,
    onRow: (MenuEntry) -> Unit,
) {
    // An in-place panel ([open] given) may stay built while closed: its rows then take no focus; as it opens, the chosen
    // row takes it (a frame after, once it is placed). [open] is read only where it acts (focus), so opening and
    // closing never recompose the rows.
    val first = remember { androidx.compose.ui.focus.FocusRequester() }
    if (open != null) {
        androidx.compose.runtime.LaunchedEffect(open) {
            androidx.compose.runtime.snapshotFlow { open.value }.collect { isOpen ->
                if (isOpen) {
                    androidx.compose.runtime.withFrameNanos { }
                    first.requestFocusIfAttached()
                }
            }
        }
    }
    Column(
        // As wide as its longest row (the desktop's speed menu is 264 px), never narrower than 120 dp a column.
        Modifier.testTag(MENU_PANEL_TAG).menuPanel(),
        verticalArrangement = Arrangement.spacedBy(MENU_ROW_GAP),
    ) {
        val all = groups.flatMap { it.second }
        val start = all.indexOfFirst { it.checked && it.enabled }.takeIf { it >= 0 } ?: all.indexOfFirst { it.enabled }.coerceAtLeast(0)
        var at = 0
        // Several groups sit side by side with a hairline between them (the player's Audio | Subtitles panel).
        // A long list (a language for every one the server knows) scrolls within the menu's height, the row with focus in view;
        // a short one is laid out as ever.
        val long = all.size > MENU_SCROLL_ROWS
        val scrollHeight = rowsMost?.let { minOf(MENU_SCROLL_HEIGHT, it) } ?: MENU_SCROLL_HEIGHT
        Row(Modifier.then(if (long) Modifier.heightIn(max = scrollHeight).verticalScroll(androidx.compose.foundation.rememberScrollState()) else Modifier).height(androidx.compose.foundation.layout.IntrinsicSize.Min)) {
            groups.forEachIndexed { groupIndex, (label, entries) ->
                if (groupIndex > 0) androidx.compose.foundation.layout.Box(Modifier.padding(horizontal = 6.dp, vertical = 4.dp).width(0.5.dp).fillMaxHeight().background(Palette.Hairline))
                Column(Modifier.width(androidx.compose.foundation.layout.IntrinsicSize.Max).widthIn(min = MENU_MIN_WIDTH), verticalArrangement = Arrangement.spacedBy(MENU_ROW_GAP)) {
                    if (label != null) MenuHeader(label)
                    entries.forEach { entry ->
                        val index = at++
                        val row = if (open != null) {
                            Modifier.then(if (index == start) Modifier.focusHandle(first) else Modifier).focusProperties { canFocus = open.value }
                        } else {
                            Modifier.initialFocus(index == start)
                        }
                        MenuRow(entry, row) { onRow(entry) }
                    }
                }
            }
        }
    }
}

/**
 * An in-place menu's motion, with one owner: [clock] goes 0 → 1 as the menu opens and back as it closes; whatever goes
 * with the menu (the dim behind it) reads it too. [open] eases in (220 ms, Settle) from the frame after the one that
 * first carried the panel to the screen, never while a close runs; [close] eases out (180 ms) and then always finishes:
 * the clock back at 0, the menu gone ([onClosed]), ready to open again, even if something cut the ease short. Both run
 * on the frame clock with a floor of frames ([easeFrames]): a slow frame as a menu opens (the first menu of a session
 * builds its panel and moves focus into it) can no longer spend the ease in one or two drawn frames.
 */
class MenuMotion(private val scope: kotlinx.coroutines.CoroutineScope) {
    val clock = androidx.compose.runtime.mutableFloatStateOf(0f)
    var closing = false
        private set
    private var wasDrawn = false

    /** The panel has been drawn (it reports its first frame). */
    fun drawn() {
        wasDrawn = true
    }

    /** The panel's ease in; the panel calls this once it is composed (or, built ahead, once it opens: [ready], already
     *  drawn, so the clock starts from the very next frame). */
    suspend fun open(ready: Boolean = false) {
        if (!ready) {
            var frames = 0
            while (!wasDrawn && frames++ < 8) androidx.compose.runtime.withFrameNanos { }
            // The frame that recorded the panel goes to the screen with the next one; the clock starts from the frame after.
            androidx.compose.runtime.withFrameNanos { }
        }
        if (closing) return
        val from = androidx.compose.runtime.withFrameNanos { it }
        if (!closing) easeFrames(clock, 1f, PANEL_IN_MS, PANEL_IN_FRAMES, Settle, from, drawn = true) { !closing }
    }

    /** Ease out, then [onClosed] (the menu goes, a choice applies). A second close while one runs is ignored. */
    fun close(onClosed: () -> Unit) {
        if (closing) return
        closing = true
        scope.launch(com.snacks.player.tv.LaunchFailures.handler) {
            try {
                // From wherever the open had got to: the same 180 ms for a full close, less for a part-open one.
                val ms = (PANEL_OUT_MS * clock.floatValue).toInt().coerceAtLeast(1)
                val steps = kotlin.math.ceil(PANEL_OUT_FRAMES * clock.floatValue).toInt().coerceAtLeast(1)
                if (clock.floatValue > 0f) easeFrames(clock, 0f, ms, steps, Settle, drawn = true)
            } finally {
                // Always finishes, even cut short: the clock back at 0, the menu gone, ready to open again.
                kotlinx.coroutines.withContext(kotlinx.coroutines.NonCancellable) {
                    clock.floatValue = 0f
                    wasDrawn = false
                    closing = false
                    onClosed()
                }
            }
        }
    }
}

/**
 * The same menu drawn in place above (or below) its anchor, in the anchor's own window: put it inside a box the size of
 * the anchor (matchParentSize). No window is made, so its first frame comes at once; its ease (fade, a grow from 0.96
 * out of the anchor's side, the short rise) runs on [motion]'s clock. Placed where the popup put it (its end on the
 * anchor's end, [gap] above), kept on screen at the top as the popup was. Focus stays in the panel while it shows.
 */
@OptIn(androidx.compose.ui.ExperimentalComposeUiApi::class)
@Composable
fun MenuPanel(
    label: String?,
    entries: List<MenuEntry>,
    motion: MenuMotion,
    above: Boolean = true,
    alignEnd: Boolean = true,
    gap: androidx.compose.ui.unit.Dp = 8.dp,
    open: Boolean = true,
) {
    val density = androidx.compose.ui.platform.LocalDensity.current
    val gapPx = with(density) { gap.roundToPx() }
    val rise = with(density) { MENU_RISE.toPx() } * (if (above) 1f else -1f)
    val clock = motion.clock
    // Where the anchor's top is on the screen, so the panel never runs off its top.
    val anchorTop = remember { androidx.compose.runtime.mutableIntStateOf(Int.MAX_VALUE) }
    // Built ahead, closed (the player builds its menus while its controls show, so opening one composes nothing): it
    // is drawn once, all but invisibly, so its first open finds its text and shadow ready too; then it waits unseen.
    val built = remember { !open }
    var warm by remember { mutableStateOf(built) }
    if (built) {
        androidx.compose.runtime.LaunchedEffect(Unit) {
            repeat(2) { androidx.compose.runtime.withFrameNanos { } }
            warm = false
        }
    }
    val drawnOnce = remember { booleanArrayOf(false) }
    // Read where it acts (the layer, the rows' focus), so opening or closing recomposes none of the panel's rows.
    val openState = androidx.compose.runtime.rememberUpdatedState(open)
    androidx.compose.runtime.LaunchedEffect(open) { if (open) motion.open(ready = drawnOnce[0]) }
    androidx.compose.foundation.layout.Box(
        Modifier
            .onGloballyPositioned { anchorTop.intValue = it.positionInRoot().y.toInt() }
            .layout { measurable, constraints ->
                val panel = measurable.measure(androidx.compose.ui.unit.Constraints())
                layout(constraints.maxWidth, constraints.maxHeight) {
                    val x = if (alignEnd) constraints.maxWidth - panel.width else 0
                    val y = if (above) maxOf(-gapPx - panel.height, -anchorTop.intValue) else constraints.maxHeight + gapPx
                    panel.place(x, y)
                }
            }
            .drawWithContent { if (openState.value) motion.drawn(); drawnOnce[0] = true; drawContent() }
            .graphicsLayer {
                val isOpen = openState.value
                val t = if (isOpen) clock.floatValue else 0f
                alpha = if (isOpen) t else if (warm) MENU_WARM_ALPHA else 0f
                translationY = (1f - t) * rise
                val s = MENU_FROM_SCALE + (1f - MENU_FROM_SCALE) * t
                scaleX = s
                scaleY = s
                transformOrigin = androidx.compose.ui.graphics.TransformOrigin(if (alignEnd) 1f else 0f, if (above) 1f else 0f)
            }
            .focusProperties { exit = { androidx.compose.ui.focus.FocusRequester.Cancel } }
            .then(if (open) Modifier else Modifier.clearAndSetSemantics { })
            .focusGroup(),
    ) {
        val groups = remember(label, entries) { listOf(label to entries) }
        val onRow = remember(openState) { { entry: MenuEntry -> if (openState.value) entry.onSelect() } }
        MenuBody(groups, open = openState, onRow = onRow)
    }
}

/**
 * An in-place menu (one drawn in its page's window: the account menu, a filter's menu) hung from the control that opened
 * it, as the menus in windows of their own are: [anchor] is that control's bounds on the screen (the menu's parent fills
 * the screen from its top left). Below it with [gap], its start on the control's start, or its end on the control's end
 * when [alignEnd] or when the start would run off the screen; above it when there is no room below; never closer than
 * [margin] to the screen's edge (the anchor taken from where the menu's parent is). With no anchor (not laid out yet, or a menu shown on its own) it sits [fallbackEnd] in
 * from the right and [fallbackTop] down, where these menus used to sit.
 */
@Composable
fun Modifier.hangFrom(
    anchor: () -> androidx.compose.ui.geometry.Rect?,
    alignEnd: Boolean,
    fallbackEnd: androidx.compose.ui.unit.Dp,
    fallbackTop: androidx.compose.ui.unit.Dp,
    gap: androidx.compose.ui.unit.Dp = 8.dp,
    margin: androidx.compose.ui.unit.Dp = 16.dp,
): Modifier {
    // Where the menu's parent is on the screen (the anchor is in the screen's coordinates).
    val origin = remember { mutableStateOf(androidx.compose.ui.geometry.Offset.Zero) }
    return onPlaced { origin.value = it.positionInRoot() }.layout { measurable, constraints ->
        val panel = measurable.measure(constraints.copy(minWidth = 0, minHeight = 0))
        val width = constraints.maxWidth
        val height = constraints.maxHeight
        val edge = margin.roundToPx()
        val apart = gap.roundToPx()
        val at = anchor()?.translate(-origin.value)
        val x: Int
        val y: Int
        if (at == null) {
            x = width - fallbackEnd.roundToPx() - panel.width
            y = fallbackTop.roundToPx()
        } else {
            val start = kotlin.math.round(at.left).toInt()
            val end = kotlin.math.round(at.right).toInt()
            x = if (alignEnd || start + panel.width > width - edge) end - panel.width else start
            val below = kotlin.math.round(at.bottom).toInt() + apart
            val above = kotlin.math.round(at.top).toInt() - apart - panel.height
            y = if (below + panel.height > height - edge && above >= edge) above else below
        }
        layout(width, height) {
            panel.place(x.coerceIn(edge, maxOf(edge, width - edge - panel.width)), y.coerceIn(edge, maxOf(edge, height - edge - panel.height)))
        }
    }
}

/** A closed panel's one warm-up draw: 1/255, below what a screen can show, but enough for the GPU to prepare it. */
private const val MENU_WARM_ALPHA = 1f / 255f

/** The margin the menu's popup window keeps round it so its soft shadow is never cut. */
private val MENU_SHADOW_ROOM = 24.dp

/** How far the menu rises (or drops) into place as it opens. */
private val MENU_RISE = 6.dp

/** The menu's ease in and out (Settle), and the scale it grows from. */
private const val MENU_IN_MS = 200
private const val MENU_OUT_MS = 160

/** At most how long keys wait for a menu's window to go as it closes (its ease, then a frame or two). */
private const val MENU_CLOSE_MOST_MS = 800L

/** The player's in-place menus ([MenuMotion]): 220 ms in and 180 ms out, over at least 7 and 6 drawn frames. */
private const val PANEL_IN_MS = 220
private const val PANEL_OUT_MS = 180
private const val PANEL_IN_FRAMES = 7
private const val PANEL_OUT_FRAMES = 6
private const val MENU_FROM_SCALE = 0.96f

/** A menu's current row: a soft light platter over the panel, its text staying light. */
private val MENU_ROW_CURRENT = Color(0x2EFFFFFF)

/** The menus' panel: 14 dp corners on e3 with a hairline and the soft popover shadow, its rows 6 dp in. */
private val MenuShape = RoundedCornerShape(14.dp)
private val MENU_PANEL_PADDING = 6.dp
private val MENU_ROW_GAP = 2.dp
private val MENU_ROW_HEIGHT = 29.dp
private val MENU_ROW_INSET = 12.dp
private val MENU_ICON = 11.dp
private val MENU_ICON_GAP = 6.dp

/** A menu with more rows than this scrolls within [MENU_SCROLL_HEIGHT] (as a filter's long genre list does). */
private const val MENU_SCROLL_ROWS = 12
private val MENU_SCROLL_HEIGHT = 380.dp

/** A menu kept on the screen ([MenuPopover]'s onScreen) stays below the top bar and this far above the screen's foot. */
val MENU_SAFE_TOP = 66.dp
val MENU_SAFE_BOTTOM = 24.dp
private val MENU_MIN_WIDTH = 120.dp
private val MenuLabelStyle = TextStyle(fontFamily = Inter, fontWeight = FontWeight.Medium, fontSize = 10.sp)
private val MenuHintStyle = TextStyle(fontFamily = Inter, fontSize = 9.35.sp)
private val MenuHeaderStyle = TextStyle(fontFamily = Inter, fontWeight = FontWeight.Bold, fontSize = 6.9.sp, letterSpacing = 0.08.em)

/** The menus' caps label, for a heading of the same family elsewhere (the Now Playing queue's). */
val MenuHeaderTextStyle: TextStyle get() = MenuHeaderStyle

/** The tag of a menu's panel (the shape the checks measure). */
const val MENU_PANEL_TAG = "menu-panel"

/** Every menu's panel, wherever it is shown (a window of its own, or in place on its page). */
fun Modifier.menuPanel(): Modifier = this
    .shadow(16.dp, MenuShape)
    .background(Palette.Surface3, MenuShape)
    .border(0.5.dp, Palette.Hairline, MenuShape)
    .padding(MENU_PANEL_PADDING)

/** A menu's caps label at its top ([leading] before it: the account menu's avatar). */
@Composable
fun MenuHeader(text: String, leading: (@Composable () -> Unit)? = null) {
    Row(Modifier.padding(start = 6.dp, end = 6.dp, top = 4.dp, bottom = 2.dp), verticalAlignment = Alignment.CenterVertically) {
        if (leading != null) {
            leading()
            Spacer(Modifier.width(5.dp))
        }
        CutText(text.uppercase(), style = MenuHeaderStyle, color = Palette.Text3, maxLines = 1)
    }
}

/**
 * How wide a menu's rows must be for [entries] (and its [header]) to show whole, for a menu whose rows are a lazy list
 * (which cannot size itself to them): the widest row as [MenuItem] lays it out, between 120 dp and [max].
 */
@Composable
fun rememberMenuRowWidth(entries: List<MenuEntry>, header: String?, max: androidx.compose.ui.unit.Dp): androidx.compose.ui.unit.Dp {
    val measurer = androidx.compose.ui.text.rememberTextMeasurer()
    val density = androidx.compose.ui.platform.LocalDensity.current
    return remember(entries, header, max, density) {
        fun width(text: String, style: TextStyle) = with(density) { measurer.measure(text, style, maxLines = 1, softWrap = false).size.width.toDp() }
        val rows = entries.map { entry ->
            MENU_ROW_INSET * 2 + width(entry.label, MenuLabelStyle) +
                (if (entry.icon != null) MENU_ICON + MENU_ICON_GAP else 0.dp) +
                (entry.hint?.let { MENU_ICON_GAP + width(it, MenuHintStyle) } ?: 0.dp) +
                (if (entry.checked) MENU_ICON_GAP + MENU_ICON else 0.dp)
        }
        val top = header?.let { 12.dp + width(it.uppercase(), MenuHeaderStyle) } ?: 0.dp
        // A pixel to spare against rounding.
        ((rows + top).maxOrNull() ?: 0.dp).plus(1.dp).coerceIn(MENU_MIN_WIDTH, max)
    }
}

/** The width of a menu panel whose rows are [rowWidth] wide. */
fun menuPanelWidth(rowWidth: androidx.compose.ui.unit.Dp): androidx.compose.ui.unit.Dp = rowWidth + MENU_PANEL_PADDING * 2

/** The gap between a menu's rows. */
val MenuRowGap: androidx.compose.ui.unit.Dp get() = MENU_ROW_GAP

/**
 * One row of a menu, as wide as the menu: its icon, its label (start-aligned), its hint and ✓ at the end. Current, it
 * brightens on the soft platter and lifts a little. [label] names it for the focus checks.
 */
@Composable
fun MenuItem(entry: MenuEntry, modifier: Modifier = Modifier, label: String = "menu ${entry.label}", onClick: () -> Unit = entry.onSelect) =
    MenuRow(entry, modifier, label, onClick)

@Composable
private fun MenuRow(entry: MenuEntry, modifier: Modifier, label: String = "menu ${entry.label}", onClick: () -> Unit) {
    var focused by remember { mutableStateOf(false) }
    val context = androidx.compose.ui.platform.LocalContext.current
    val presses = androidx.compose.runtime.remember { androidx.compose.foundation.interaction.MutableInteractionSource() }
    Surface(
        onClick = { if (entry.enabled) onClick() },
        interactionSource = presses,
        modifier = modifier.then(if (entry.enabled) Modifier else Modifier.focusProperties { canFocus = false }).fillMaxWidth().heightIn(min = MENU_ROW_HEIGHT).surfaceFocus(presses, onClick) {
            if (it.isFocused != focused) DebugFocus.mark(context, label, it.isFocused)
            if (it.isFocused) FocusLook.current = "row"
            focused = it.isFocused
        },
        shape = ClickableSurfaceDefaults.shape(shape = RoundedCornerShape(9.dp)),
        colors = ClickableSurfaceDefaults.colors(
            containerColor = Color.Transparent,
            contentColor = Palette.Text,
            focusedContainerColor = MENU_ROW_CURRENT,
            focusedContentColor = Palette.Text,
            pressedContainerColor = MENU_ROW_CURRENT,
            pressedContentColor = Palette.Text,
        ),
        // The lift for focus: the current row grows a little (eased), as tiles do; never a white box.
        scale = ClickableSurfaceDefaults.scale(scale = 1f, focusedScale = 1.03f),
    ) {
        val ink = if (entry.enabled) Palette.Text else Palette.Text3
        Row(Modifier.heightIn(min = MENU_ROW_HEIGHT).padding(horizontal = MENU_ROW_INSET, vertical = 4.dp), verticalAlignment = Alignment.CenterVertically) {
            if (entry.icon != null) {
                SnacksIcon(entry.icon, if (focused) Palette.Text else Palette.Text2, MENU_ICON)
                Spacer(Modifier.width(MENU_ICON_GAP))
            }
            CutText(
                entry.label,
                modifier = Modifier.weight(1f),
                style = MenuLabelStyle,
                color = ink,
                maxLines = 1,
                // (Only a row narrower than its label, the longest kept to the screen, shows the ellipsis.)
            )
            if (entry.hint != null) {
                Spacer(Modifier.width(MENU_ICON_GAP))
                CutText(entry.hint, Modifier.rowTrailing(), style = MenuHintStyle, color = if (focused) Palette.Text2 else Palette.Text3, maxLines = 1)
            }
            if (entry.checked) {
                Spacer(Modifier.width(MENU_ICON_GAP))
                SnacksIcon("check", Color(0xFFA593FF), MENU_ICON, modifier = Modifier.rowTrailing())
            }
        }
    }
}
