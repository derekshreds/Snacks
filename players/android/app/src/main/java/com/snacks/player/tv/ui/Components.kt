package com.snacks.player.tv.ui

import kotlinx.coroutines.launch
import androidx.compose.runtime.collectAsState
import kotlinx.coroutines.flow.first
import androidx.compose.ui.layout.onPlaced
import androidx.compose.ui.graphics.drawscope.translate
import androidx.compose.ui.graphics.drawscope.clipPath
import kotlin.math.roundToInt
import androidx.compose.foundation.onFocusedBoundsChanged
import androidx.compose.ui.graphics.drawscope.clipRect
import androidx.compose.ui.layout.onSizeChanged
import androidx.compose.foundation.layout.wrapContentWidth
import androidx.compose.foundation.layout.offset
import androidx.compose.ui.unit.IntOffset
import androidx.compose.ui.graphics.nativeCanvas
import androidx.compose.foundation.relocation.bringIntoViewRequester
import androidx.compose.ui.layout.onGloballyPositioned
import androidx.compose.ui.layout.boundsInWindow
import androidx.compose.ui.graphics.layer.drawLayer
import androidx.compose.ui.graphics.drawOutline
import androidx.compose.ui.draw.drawWithContent
import androidx.compose.ui.graphics.toArgb
import androidx.compose.ui.draw.drawBehind
import androidx.compose.ui.draw.drawWithCache
import androidx.compose.animation.core.LinearEasing
import androidx.compose.animation.core.RepeatMode
import androidx.compose.animation.core.animateFloat
import androidx.compose.animation.core.infiniteRepeatable
import androidx.compose.animation.core.rememberInfiniteTransition
import androidx.compose.animation.core.tween
import androidx.compose.foundation.BorderStroke
import androidx.compose.foundation.Canvas
import androidx.compose.foundation.background
import androidx.compose.foundation.border
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.RowScope
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.aspectRatio
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxHeight
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.foundation.text.BasicTextField
import androidx.compose.foundation.text.KeyboardActions
import androidx.compose.foundation.text.KeyboardOptions
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.runtime.withFrameNanos
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.semantics.SemanticsPropertyKey
import androidx.compose.ui.semantics.SemanticsPropertyReceiver
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.draw.clip
import androidx.compose.foundation.ExperimentalFoundationApi
import androidx.compose.foundation.focusable
import androidx.compose.foundation.gestures.BringIntoViewSpec
import androidx.compose.ui.focus.FocusDirection
import androidx.compose.ui.focus.FocusRequester
import androidx.compose.ui.focus.focusProperties
import androidx.compose.ui.focus.focusRequester
import androidx.compose.ui.focus.onFocusChanged
import androidx.compose.ui.graphics.Brush
import androidx.compose.ui.platform.LocalDensity
import androidx.compose.ui.platform.LocalSoftwareKeyboardController
import androidx.compose.ui.input.key.Key
import androidx.compose.ui.input.key.KeyEventType
import androidx.compose.ui.input.key.key
import androidx.compose.ui.input.key.onPreviewKeyEvent
import androidx.compose.ui.input.key.type
import androidx.compose.ui.platform.LocalFocusManager
import androidx.compose.ui.geometry.Offset
import androidx.compose.ui.geometry.Size
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.graphicsLayer
import androidx.compose.ui.graphics.Path
import androidx.compose.ui.graphics.SolidColor
import androidx.compose.ui.graphics.drawscope.Stroke
import androidx.compose.ui.layout.ContentScale
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.input.ImeAction
import androidx.compose.ui.text.input.KeyboardType
import androidx.compose.ui.text.input.PasswordVisualTransformation
import androidx.compose.ui.text.input.VisualTransformation
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.Dp
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.em
import androidx.compose.ui.unit.sp
import androidx.tv.material3.Border
import androidx.tv.material3.ClickableSurfaceDefaults
import androidx.tv.material3.MaterialTheme
import androidx.tv.material3.Surface
import androidx.tv.material3.Text
import coil.compose.AsyncImage
import com.snacks.player.tv.api.Item
import com.snacks.player.tv.api.User
import com.snacks.player.tv.data.Artwork
import com.snacks.player.tv.data.Catalog
import androidx.compose.ui.layout.layout


/** Card art corners: generously rounded on the TV (10 dp, 20 px at 1080p) for posters, tiles and episode stills alike. */
private val CardShape = RoundedCornerShape(10.dp)
val TileShape = RoundedCornerShape(10.dp)

/**
 * What kind of control is current: a tile, a row, a button, a field, a key, or the top bar. Exactly one thing reads as
 * current: the primary button (Play / Resume) shows its light platter only while it is current itself or while nothing
 * is; with focus anywhere else (a tile, a row, the top bar) it rests translucent like every other button.
 */
/**
 * How many elements each of the app's focus requesters is on right now, counted as the elements join and leave the layout
 * (in the same pass, not afterwards as an effect would be), so focus is only ever asked of a requester whose element is
 * there. Compose throws ("FocusRequester is not initialized") for one whose element has gone, and that can happen while
 * a pass removes the element with focus: Compose then hands focus back to the screen, a row's entry rule answers with the
 * card it remembered, and that card left in the very same pass. Main thread only, as focus is.
 */
internal object FocusAttachments {
    private val counts = java.util.WeakHashMap<FocusRequester, IntArray>()

    fun isAttached(requester: FocusRequester): Boolean = (counts[requester]?.get(0) ?: 0) > 0

    internal fun attach(requester: FocusRequester) {
        counts.getOrPut(requester) { IntArray(1) }[0]++
    }

    internal fun detach(requester: FocusRequester) {
        val count = counts[requester] ?: return
        count[0]--
        if (count[0] <= 0) counts.remove(requester)
    }
}

private class FocusHandleNode(var requester: FocusRequester) : Modifier.Node() {
    override fun onAttach() = FocusAttachments.attach(requester)
    override fun onDetach() = FocusAttachments.detach(requester)
}

private data class FocusHandleElement(val requester: FocusRequester) : androidx.compose.ui.node.ModifierNodeElement<FocusHandleNode>() {
    override fun create() = FocusHandleNode(requester)
    override fun update(node: FocusHandleNode) {
        if (node.requester === requester) return
        if (node.isAttached) {
            FocusAttachments.detach(node.requester)
            FocusAttachments.attach(requester)
        }
        node.requester = requester
    }
}

/** The app's Modifier.focusRequester: the same, and its element counted as attached while it is ([FocusAttachments]). */
fun Modifier.focusHandle(requester: FocusRequester): Modifier = this.then(FocusHandleElement(requester)).focusRequester(requester)

/** Whether this requester's element is on a screen right now (put there with [focusHandle]). */
val FocusRequester.isAttached: Boolean get() = FocusAttachments.isAttached(this)

/**
 * Focus to this requester's element if it is on a screen ([focusHandle]); nothing otherwise. True when asked. The one way
 * the app asks for focus.
 */
fun FocusRequester.requestFocusIfAttached(): Boolean {
    if (!isAttached) return false
    requestFocus()
    return true
}

/** For a focus property (an entry rule, Up, Down): this requester while its element is there, else the usual search. */
@OptIn(androidx.compose.ui.ExperimentalComposeUiApi::class)
fun FocusRequester.orDefault(): FocusRequester =
    if (this === FocusRequester.Default || this === FocusRequester.Cancel || isAttached) this else FocusRequester.Default

/**
 * The elements of a screen that had focus last (each focusable element notes itself as it takes focus), so focus can go
 * back to one of them: when the screen shows again (`keepback`), and when focus comes back into the screen from nowhere
 * (the TV asks for it again as soon as the element with it leaves: [entry]).
 */
class KeptFocus {
    /**
     * The element a restore is bringing focus back to (Back to the card that opened a page): focus coming in goes there,
     * while it is on the screen ([prefer]).
     */
    var preferred: FocusRequester? = null

    /** Whether [preferred]'s element is on the screen now. */
    private var preferredShown: () -> Boolean = { true }

    /** Focus coming in goes to [requester]'s element while [shown] says it is on the screen. */
    fun prefer(requester: FocusRequester, shown: () -> Boolean) {
        preferred = requester
        preferredShown = shown
    }

    /** The screen is about to put focus somewhere itself (a search's results replacing its recent chips): focus coming in waits. */
    var hold: Boolean = false

    /** Whether focus is in the screen now (ArrivingScreen: keys after a Back wait for it). */
    var inside: Boolean = false

    /** How often the screen's focus asks under way were ended ([endAsks]); an ask begun before the last end does not ask. */
    var asksEnded = 0
        private set

    /**
     * Back to the top (PageBack): every focus ask under way on the screen ends (a first focus, a restore to the card that
     * opened a page), and focus coming in no longer goes to a restore's element.
     */
    fun endAsks() {
        asksEnded++
        preferred = null
        open.clear()
    }

    /** The screen's focus asks under way (composed, not yet answered or ended), each with when it began and whether it is still wanted. */
    private val open = HashMap<Any, Pair<Long, () -> Boolean>>()

    internal fun opened(ask: Any, wanted: () -> Boolean) {
        open[ask] = android.os.SystemClock.uptimeMillis() to wanted
    }

    internal fun closed(ask: Any) {
        open.remove(ask)
    }

    /**
     * Whether focus is still on its way to an element of the screen (a first focus, a restore), begun within the last
     * [ASK_WINDOW_MS]: where focus is meanwhile (the bar, where the TV put it as the screen came) is not where it is going.
     */
    val asking: Boolean
        get() {
            val now = android.os.SystemClock.uptimeMillis()
            return open.values.any { (at, wanted) -> now - at <= ASK_WINDOW_MS && wanted() }
        }

    /** Where focus coming into the screen from nowhere goes ([preferred], else the latest element still there, else the usual search). */
    @OptIn(androidx.compose.ui.ExperimentalComposeUiApi::class)
    fun entry(direction: androidx.compose.ui.focus.FocusDirection): FocusRequester = when {
        // A request for one element of the screen (FocusRequester.requestFocus) goes to that element.
        direction == androidx.compose.ui.focus.FocusDirection.Enter -> FocusRequester.Default
        // (The element a restore brings focus back to, on the screen: there, even while the screen holds focus back.)
        else -> preferred?.takeIf { it.isAttached && preferredShown() } ?: if (hold) FocusRequester.Cancel else latest() ?: FocusRequester.Default
    }

    /** The elements that had focus, the latest last (a menu's entry goes with its menu: the button that opened it is next). */
    private val recent = ArrayDeque<FocusRequester>()

    fun focused(requester: FocusRequester) {
        // Focus is in the screen: a restore that a key stopped no longer draws focus coming in.
        preferred = null
        recent.remove(requester)
        recent.addLast(requester)
        while (recent.size > 4) recent.removeFirst()
    }

    /** The latest of them still on the screen (none when none is). */
    fun latest(): FocusRequester? {
        while (recent.isNotEmpty()) {
            val requester = recent.last()
            if (requester.isAttached) return requester
            recent.removeLast()
        }
        return null
    }

    /** Focus back on the latest of them still on the screen; false when none is. */
    fun restore(): Boolean {
        // (The screen is about to put focus somewhere itself: focus waits for it.)
        if (hold) return true
        while (recent.isNotEmpty()) {
            val requester = recent.last()
            // A requester whose element has left the composition throws (it is attached to nothing).
            if (requester.requestFocusIfAttached()) return true
            recent.removeLast()
        }
        return false
    }
}

/** The screen's [KeptFocus] (null outside a screen). */
val LocalKeptFocus = androidx.compose.runtime.staticCompositionLocalOf<KeptFocus?> { null }

/**
 * On a focusable element: it notes itself in its screen's [KeptFocus] when it takes focus. One requester per element (made
 * once), one node that counts it attached ([FocusAttachments]) and notes the focus: no lambda or state per recomposition.
 */
@Composable
fun Modifier.keptFocus(): Modifier {
    val kept = LocalKeptFocus.current ?: return this
    val requester = remember(kept) { FocusRequester() }
    return this.then(KeptFocusElement(kept, requester)).focusRequester(requester)
}

private data class KeptFocusElement(val kept: KeptFocus, val requester: FocusRequester) : androidx.compose.ui.node.ModifierNodeElement<KeptFocusNode>() {
    override fun create() = KeptFocusNode(kept, requester)
    override fun update(node: KeptFocusNode) {
        if (node.requester !== requester && node.isAttached) {
            FocusAttachments.detach(node.requester)
            FocusAttachments.attach(requester)
        }
        node.kept = kept
        node.requester = requester
    }
}

private class KeptFocusNode(var kept: KeptFocus, var requester: FocusRequester) : Modifier.Node(), androidx.compose.ui.focus.FocusEventModifierNode {
    private var focused = false
    override fun onAttach() = FocusAttachments.attach(requester)
    override fun onDetach() {
        focused = false
        FocusAttachments.detach(requester)
    }
    override fun onFocusEvent(focusState: androidx.compose.ui.focus.FocusState) {
        if (focusState.isFocused) kept.focused(requester)
        // Focus come here: a direction's move ticks (NavSound).
        if (focusState.isFocused && !focused) NavSound.focusGained()
        focused = focusState.isFocused
    }
}

/**
 * Select on a control, handled here instead of by tv-material's Surface: a press shows on its key-down (in
 * [interactions], the Surface's own, so it draws as before) and a press let go is a click ([onClick], on the release, as
 * tv-material makes it). A press held until the remote repeats it ends there: [onLongClick] where the control has one,
 * else nothing, and its release does nothing. A release or repeat whose press began elsewhere (focus moved while it was
 * held: a long press opened a menu) does nothing either. The Surface never sees Select: its own long press kept a flag
 * until a release reached it, so a menu's window taking that release swallowed the card's next Select, and a release held
 * back from it left its press drawn. Put it on every clickable surface, with the same [onClick].
 */
fun Modifier.pressGuard(
    interactions: androidx.compose.foundation.interaction.MutableInteractionSource,
    onClick: () -> Unit,
    onLongClick: (() -> Unit)? = null,
): Modifier = this.then(PressGuardElement(interactions, onClick, onLongClick))

private data class PressGuardElement(
    val interactions: androidx.compose.foundation.interaction.MutableInteractionSource,
    val onClick: () -> Unit,
    val onLongClick: (() -> Unit)?,
    val onRepeat: (() -> Unit)? = null,
) : androidx.compose.ui.node.ModifierNodeElement<PressGuardNode>() {
    override fun create() = PressGuardNode(interactions, onClick, onLongClick, onRepeat)
    override fun update(node: PressGuardNode) {
        if (node.interactions !== interactions) node.end()
        node.interactions = interactions
        node.onClick = onClick
        node.onLongClick = onLongClick
        node.onRepeat = onRepeat
    }
}

private open class PressGuardNode(
    var interactions: androidx.compose.foundation.interaction.MutableInteractionSource,
    var onClick: () -> Unit,
    var onLongClick: (() -> Unit)?,
    /** A key that acts again on each repeat while held (a keypad's Delete), its press drawn throughout. */
    var onRepeat: (() -> Unit)? = null,
) : Modifier.Node(), androidx.compose.ui.input.key.KeyInputModifierNode, androidx.compose.ui.focus.FocusEventModifierNode {
    private val press = androidx.compose.foundation.interaction.PressInteraction.Press(Offset.Zero)
    private var shown = false
    private var pressedHere = false
    private var held = false
    /** [com.snacks.player.tv.PressEpoch] as the press began: the app went away since when it differs. */
    private var epoch = 0
    /** Whether this control has focus (as its last focus event said). */
    private var focusedHere = false

    override fun onPreKeyEvent(event: androidx.compose.ui.input.key.KeyEvent): Boolean {
        if (event.key != Key.DirectionCenter && event.key != Key.Enter && event.key != Key.NumPadEnter) return false
        when (event.type) {
            KeyEventType.KeyDown -> when {
                event.nativeKeyEvent.repeatCount == 0 -> {
                    end()
                    pressedHere = true
                    epoch = com.snacks.player.tv.PressEpoch.value
                    held = false
                    shown = true
                    interactions.tryEmit(press)
                }
                // A repeating key (a keypad's Delete): it acts on every repeat while held, and its release adds nothing.
                pressedHere && onRepeat != null -> {
                    held = true
                    onRepeat?.invoke()
                }
                // The first repeat of a press that began here: held. A long press of its own ends the press drawn and runs (as
                // tv-material did); without one the press stays drawn until the release, as before, which then does nothing.
                // Later repeats, and any whose press began elsewhere: nothing.
                pressedHere && !held -> {
                    held = true
                    onLongClick?.let { long ->
                        end()
                        long()
                    }
                }
            }
            KeyEventType.KeyUp -> {
                // Not a release that ended the press because the app went away (cancelled: its window lost focus), nor one
                // that came once the app was back from a press begun before.
                val click = pressedHere && !held && !event.nativeKeyEvent.isCanceled && epoch == com.snacks.player.tv.PressEpoch.value
                pressedHere = false
                held = false
                end()
                if (click) onClick()
            }
        }
        return true
    }

    override fun onKeyEvent(event: androidx.compose.ui.input.key.KeyEvent): Boolean = false

    override fun onFocusEvent(focusState: androidx.compose.ui.focus.FocusState) {
        // Focus come here: a direction's move ticks (NavSound).
        if (focusState.isFocused && !focusedHere) NavSound.focusGained()
        focusedHere = focusState.isFocused
        // A repeating key with focus: the activity lets a held Select's repeats through to it.
        if (onRepeat != null) com.snacks.player.tv.SelectRepeats.through = focusState.isFocused
        if (!focusState.hasFocus) {
            pressedHere = false
            held = false
            end()
        }
    }

    override fun onDetach() {
        if (onRepeat != null) com.snacks.player.tv.SelectRepeats.through = false
        focusedHere = false
        pressedHere = false
        held = false
        end()
    }

    /** The press, if drawn, ends. */
    fun end() {
        if (!shown) return
        shown = false
        interactions.tryEmit(androidx.compose.foundation.interaction.PressInteraction.Release(press))
    }
}

/**
 * A clickable surface's focus in one node: its [pressGuard], its place in the screen's focus ledger ([keptFocus]) and its
 * own focus callback ([onFocus]: on a change only, as onFocusChanged). One focus-event node where there were three, each
 * set up again whenever a lazy list builds the surface (Back to a screen builds its rows again). A surface in a row whose
 * cards the row notes itself ([LocalRowKeeps]: [rowCard]) takes no ledger place of its own.
 */
@Composable
fun Modifier.surfaceFocus(
    interactions: androidx.compose.foundation.interaction.MutableInteractionSource,
    onClick: () -> Unit,
    onLongClick: (() -> Unit)? = null,
    onRepeat: (() -> Unit)? = null,
    onFocus: (androidx.compose.ui.focus.FocusState) -> Unit,
): Modifier {
    // (Timing builds, `oldkeeper`:) part 11's three nodes, to compare on the TV.
    if (FocusKeeper.oldDesign) return this.keptFocus().then(PressGuardElement(interactions, onClick, onLongClick, onRepeat)).onFocusChanged(onFocus)
    val kept = if (LocalRowKeeps.current) null else LocalKeptFocus.current
    val requester = if (kept == null) null else remember(kept) { FocusRequester() }
    val surface = this.then(SurfaceFocusElement(interactions, onClick, onLongClick, onRepeat, onFocus, kept, requester))
    return if (requester == null) surface else surface.focusRequester(requester)
}

/** Whether the surfaces here are cards of a row that notes its own current card in the screen's ledger ([rowCard]). */
val LocalRowKeeps = androidx.compose.runtime.staticCompositionLocalOf { false }

private data class SurfaceFocusElement(
    val interactions: androidx.compose.foundation.interaction.MutableInteractionSource,
    val onClick: () -> Unit,
    val onLongClick: (() -> Unit)?,
    val onRepeat: (() -> Unit)?,
    val onFocus: (androidx.compose.ui.focus.FocusState) -> Unit,
    val kept: KeptFocus?,
    val requester: FocusRequester?,
) : androidx.compose.ui.node.ModifierNodeElement<SurfaceFocusNode>() {
    override fun create() = SurfaceFocusNode(interactions, onClick, onLongClick, onRepeat, onFocus, kept, requester)
    override fun update(node: SurfaceFocusNode) {
        if (node.interactions !== interactions) node.end()
        if (node.requester !== requester && node.isAttached) {
            node.requester?.let(FocusAttachments::detach)
            requester?.let(FocusAttachments::attach)
        }
        node.interactions = interactions
        node.onClick = onClick
        node.onLongClick = onLongClick
        node.onRepeat = onRepeat
        node.onFocus = onFocus
        node.kept = kept
        node.requester = requester
    }
}

private class SurfaceFocusNode(
    interactions: androidx.compose.foundation.interaction.MutableInteractionSource,
    onClick: () -> Unit,
    onLongClick: (() -> Unit)?,
    onRepeat: (() -> Unit)?,
    var onFocus: (androidx.compose.ui.focus.FocusState) -> Unit,
    var kept: KeptFocus?,
    var requester: FocusRequester?,
) : PressGuardNode(interactions, onClick, onLongClick, onRepeat) {
    private var last: androidx.compose.ui.focus.FocusState? = null

    override fun onAttach() {
        requester?.let(FocusAttachments::attach)
    }

    override fun onDetach() {
        super.onDetach()
        requester?.let(FocusAttachments::detach)
    }

    override fun onFocusEvent(focusState: androidx.compose.ui.focus.FocusState) {
        super.onFocusEvent(focusState)
        if (focusState.isFocused) requester?.let { kept?.focused(it) }
        if (focusState != last) {
            last = focusState
            onFocus(focusState)
        }
    }
}

object FocusLook {
    var current by mutableStateOf("none")
    val primaryRests: Boolean get() = current == "none"
}
private val PillShape = RoundedCornerShape(50)

/**
 * Requests focus once the node is laid out, when [enabled] (a screen's first focus, or the card focus returns to).
 * Composable modifier: keeps the requester across recompositions.
 */
@Composable
fun Modifier.initialFocus(enabled: Boolean, key: Any? = Unit): Modifier {
    if (!enabled) return this
    val requester = remember { FocusRequester() }
    // Only once the element is on the page (placed): a page list composing a section ahead off screen never moves focus.
    val placed = remember { mutableStateOf(false) }
    // Not once Back to the top has ended the screen's focus asks (KeptFocus.endAsks) since this one began.
    val kept = LocalKeptFocus.current
    val asks = remember(kept, key) { kept?.asksEnded }
    val ask = remember(kept, key) { FocusAsk(kept) { kept?.asksEnded == asks } }
    LaunchedEffect(key) {
        try {
            withFrameNanos { }
            snapshotChanges { placed.value }.first { it }
            if (kept?.asksEnded == asks) requester.requestFocusIfAttached()
        } finally {
            ask.close()
        }
    }
    return this.focusHandle(requester).onPlaced { placed.value = true }
}

/**
 * Where focus lands when a screen appears again (Back from a title returns to the card that opened it). Lives in the
 * screen's view model; [arm] it each time the screen enters the composition.
 */
class FocusMemory {
    var key: String? = null
    var pending: Boolean = true
        private set

    fun arm() {
        pending = true
    }

    fun used() {
        pending = false
    }
}

/** Focuses this element once when the screen (re)appears and [memory] points at [key]. */
@Composable
fun Modifier.restoreFocus(memory: FocusMemory, key: String): Modifier {
    if (!memory.pending || memory.key != key) return this
    val requester = remember { FocusRequester() }
    val held = remember { booleanArrayOf(false) }
    // Focus coming into the screen from nowhere meanwhile (the TV asks again at once) comes here first.
    val kept = LocalKeptFocus.current
    // (Only while it is on the screen: Sight.)
    val sight = remember { Sight() }
    remember(kept) { kept?.prefer(requester) { sight.shown.value }; true }
    // (Back to the top ends it, as with initialFocus.)
    val asks = remember(kept) { kept?.asksEnded }
    val ask = remember(kept) { FocusAsk(kept) { memory.pending && memory.key == key && kept?.asksEnded == asks } }
    // Only once the element is on the page (placed), as with initialFocus.
    val placed = remember { mutableStateOf(false) }
    LaunchedEffect(Unit) {
        try {
            withFrameNanos { }
            snapshotChanges { placed.value }.first { it }
            if (memory.pending && memory.key == key && kept?.asksEnded == asks) {
                // Only while the memory still names this card: a reload that moved it on (its title left, or moved along)
                // leaves this card unasked and the memory armed for the card it names now.
                val keys = KeyActivity.count
                bringOn(sight, this)
                requestUntilFocused(requester, held, kept, keys) { memory.pending && memory.key == key && kept?.asksEnded == asks }
                if (memory.key == key) memory.used()
            }
        } finally {
            ask.close()
        }
    }
    return this.focusHandle(requester).sight(sight).onFocusChanged { held[0] = it.isFocused || it.hasFocus }.onPlaced { placed.value = true }
}

/**
 * Whether an element focus is coming back to is on the screen (any of it inside its lists and the window), and the way to
 * bring it on: focus never goes to it while it is off the screen (a reload moved it away under a page; its row or line is
 * scrolled away), the list scrolls it on first.
 */
@OptIn(androidx.compose.foundation.ExperimentalFoundationApi::class)
private class Sight {
    val shown = mutableStateOf(false)
    val bring = androidx.compose.foundation.relocation.BringIntoViewRequester()
}

@OptIn(androidx.compose.foundation.ExperimentalFoundationApi::class)
private fun Modifier.sight(sight: Sight): Modifier = this
    .bringIntoViewRequester(sight.bring)
    .onGloballyPositioned { coordinates -> sight.shown.value = coordinates.boundsInWindow().let { it.width > 0f && it.height > 0f } }

/**
 * [sight]'s element brought onto the screen if it is off it (its lists scroll to it, in [scope]), focus asked for it as
 * soon as it comes on (the scroll goes on, and brings it fully on), never before.
 */
@OptIn(androidx.compose.foundation.ExperimentalFoundationApi::class)
private suspend fun bringOn(sight: Sight, scope: kotlinx.coroutines.CoroutineScope) {
    if (sight.shown.value) return
    scope.launch { sight.bring.bringIntoView() }
    kotlinx.coroutines.withTimeoutOrNull(BRING_ON_MS) { snapshotChanges { sight.shown.value }.first { it } }
}

/** How long a restore waits for its element to come onto the screen once its lists were asked to bring it on. */
private const val BRING_ON_MS = 500L

/** How far a sliding row's cut edge feathers ([SlidingRow]'s feather): as a list's scrolled edge (fadeTopEdge). */
private val FEATHER = 28.dp

/**
 * A row of chips that may be wider than its room (a long genre chosen, long recent searches): it slides along under its
 * own edge so the chip with focus is always fully on, as a grid brings its card on. The chips keep their size, shape and
 * text; a row that fits is laid out and drawn as a plain row. Not a scrolling container: focus moves into and along it
 * as before (a scrolling one is a focus group of its own).
 */
@OptIn(androidx.compose.foundation.ExperimentalFoundationApi::class)
@Composable
fun SlidingRow(
    modifier: Modifier = Modifier,
    horizontalArrangement: Arrangement.Horizontal = Arrangement.Start,
    /** Back to its start when focus leaves it (a row beside a keypad: it rests at its start, its first chip whole). */
    backOnLeave: Boolean = false,
    /**
     * The colour behind the row: while it has slid, its cut edges feather into it (as a list's scrolled edges feather),
     * never a hard cut through a chip. Null: cut as before.
     */
    feather: Color? = null,
    content: @Composable RowScope.() -> Unit,
) {
    val slide = remember { androidx.compose.animation.core.Animatable(0f) }
    val scope = androidx.compose.runtime.rememberCoroutineScope()
    // The room (this box's width) and the row's own width and coordinates, read when focus moves.
    val room = remember { intArrayOf(0) }
    val width = remember { intArrayOf(0) }
    val row = remember { arrayOfNulls<androidx.compose.ui.layout.LayoutCoordinates>(1) }
    // (Feathered: the chip with focus stops clear of a feathered edge, wholly drawn, as a list's focused row does.)
    val featherPx = with(androidx.compose.ui.platform.LocalDensity.current) { FEATHER.toPx() }
    fun clearOfEdge() = if (feather == null) 0f else featherPx.coerceAtMost(room[0] / 4f)
    fun slideTo(target: Float) {
        val most = (width[0] - room[0]).coerceAtLeast(0).toFloat()
        val to = target.coerceIn(0f, most)
        if (to != slide.targetValue) scope.launch { slide.animateTo(to, androidx.compose.animation.core.tween(200, easing = Settle)) }
    }
    Box(
        modifier
            .onSizeChanged { room[0] = it.width; slideTo(slide.targetValue) }
            // Cut at its sides only: a chip's focus look above or below is drawn whole.
            .drawWithContent {
                clipRect(0f, -size.height, size.width, size.height * 2) { this@drawWithContent.drawContent() }
                if (feather != null) {
                    val edge = FEATHER.toPx().coerceAtMost(size.width / 4f)
                    val most = (width[0] - room[0]).coerceAtLeast(0).toFloat()
                    val clear = feather.copy(alpha = 0f)
                    // The start while slid away from it, the end while there is more beyond it.
                    if (slide.value > 0.5f) {
                        drawRect(Brush.horizontalGradient(0f to feather, 1f to clear, startX = 0f, endX = edge), size = androidx.compose.ui.geometry.Size(edge, size.height))
                    }
                    if (slide.value < most - 0.5f) {
                        drawRect(
                            Brush.horizontalGradient(0f to clear, 1f to feather, startX = size.width - edge, endX = size.width),
                            topLeft = androidx.compose.ui.geometry.Offset(size.width - edge, 0f),
                            size = androidx.compose.ui.geometry.Size(edge, size.height),
                        )
                    }
                }
            },
    ) {
        Row(
            Modifier
                .wrapContentWidth(Alignment.Start, unbounded = true)
                .offset { IntOffset(-slide.value.roundToInt(), 0) }
                .onSizeChanged { width[0] = it.width; slideTo(slide.targetValue) }
                .onGloballyPositioned { row[0] = it }
                .onFocusedBoundsChanged { focused ->
                    if (focused == null && backOnLeave) {
                        slideTo(0f)
                        return@onFocusedBoundsChanged
                    }
                    val inRow = row[0]?.takeIf { it.isAttached } ?: return@onFocusedBoundsChanged
                    val chip = focused?.takeIf { it.isAttached }?.let { inRow.localBoundingBoxOf(it, clipBounds = false) } ?: return@onFocusedBoundsChanged
                    val shown = slide.targetValue
                    val clear = clearOfEdge()
                    when {
                        // A chip wider than the whole room: its start shows (its text reads from the beginning).
                        chip.width >= room[0] - 2 * clear -> slideTo(chip.left - clear)
                        chip.right > shown + room[0] - clear -> slideTo(chip.right - room[0] + clear)
                        chip.left < shown + clear -> slideTo(chip.left - clear)
                    }
                },
            horizontalArrangement = horizontalArrangement,
            content = content,
        )
    }
}

/**
 * Which card on a screen opened the screen above it (one per back-stack entry, [Entry.opener]): a card notes itself as it
 * opens a page ([opening]), and when that page is popped focus returns to it, once, as soon as it is on the page again
 * ([returnFocus]), with the page's scroll as it was. Opening a page from anything else leaves nothing to return to.
 */
class OpenerMemory {
    var key: String? = null
        private set
    private var armed = false

    /** The card [key] opens a page now. */
    fun opening(key: String) {
        this.key = key
        armed = false
    }

    /** The screen shows again (the page above it was popped). */
    fun arm() {
        armed = key != null
    }

    /** Focus is about to go back to the card that opened the page above (the screen's own first focus waits). */
    val returning: Boolean get() = armed && key != null

    internal fun done() {
        armed = false
        key = null
    }
}

/** The opener memory of the screen being composed. */
val LocalOpener = androidx.compose.runtime.staticCompositionLocalOf<OpenerMemory?> { null }

/** On the card [key]: focus comes back to it when the page it opened is popped (only once it is on the page). */
@Composable
fun Modifier.returnFocus(key: String): Modifier {
    val memory = LocalOpener.current ?: return this
    if (!memory.returning || memory.key != key) return this
    val requester = remember { FocusRequester() }
    val held = remember { booleanArrayOf(false) }
    val kept = LocalKeptFocus.current
    val sight = remember { Sight() }
    remember(kept) { kept?.prefer(requester) { sight.shown.value }; true }
    val asks = remember(kept) { kept?.asksEnded }
    val ask = remember(kept) { FocusAsk(kept) { memory.returning && memory.key == key && kept?.asksEnded == asks } }
    val placed = remember { mutableStateOf(false) }
    LaunchedEffect(Unit) {
        try {
            withFrameNanos { }
            snapshotChanges { placed.value }.first { it }
            if (memory.returning && memory.key == key && kept?.asksEnded == asks) {
                val keys = KeyActivity.count
                bringOn(sight, this)
                requestUntilFocused(requester, held, kept, keys) { memory.returning && memory.key == key && kept?.asksEnded == asks }
                if (memory.key == key) memory.done()
            }
        } finally {
            ask.close()
        }
    }
    return this.focusHandle(requester).sight(sight).onFocusChanged { held[0] = it.isFocused || it.hasFocus }.onPlaced { placed.value = true }
}

/**
 * Focus to [requester]'s element, asked again for a few frames until it has it ([held]): a screen coming back (Back from
 * the player) can ask before its window has focus again, and that request does not land (focus then went to the top bar).
 * A key pressed meanwhile wins at once: the asking stops ([KeyActivity]), and focus stays where the key took it. When
 * the key took it nowhere (focus not yet in the screen), focus coming in still comes here ([KeptFocus.preferred], until
 * an element of the screen takes focus).
 */
private suspend fun requestUntilFocused(requester: FocusRequester, held: BooleanArray, kept: KeptFocus?, keys: Int = KeyActivity.count, still: () -> Boolean = { true }) {
    var keyFirst = false
    try {
        // (Timing builds, `onerequest`: one ask, as part 8 had it, to compare.)
        repeat(if (com.snacks.player.tv.PerfSwitches.oneRequest) 1 else RESTORE_TRIES) {
            if (held[0] || !still()) return
            if (KeyActivity.count != keys) {
                keyFirst = true
                return
            }
            requester.requestFocusIfAttached()
            withFrameNanos { }
        }
    } finally {
        if (kept?.preferred === requester && !keyFirst) kept.preferred = null
    }
}

private const val RESTORE_TRIES = 6

/** How long a focus ask counts as under way for Back ([KeptFocus.asking]): asks are answered within a few frames. */
private const val ASK_WINDOW_MS = 1000L

/** One focus ask on [kept]'s screen, under way from its composition until it is answered ([close]) or leaves it. */
private class FocusAsk(private val kept: KeptFocus?, wanted: () -> Boolean) : androidx.compose.runtime.RememberObserver {
    init {
        kept?.opened(this, wanted)
    }

    fun close() {
        kept?.closed(this)
    }

    override fun onRemembered() = Unit
    override fun onForgotten() = close()
    override fun onAbandoned() = close()
}

/**
 * Whether this screen came back to give focus to the card that opened the page above it: its own first focus then stands
 * aside for as long as it is on screen (read once, so it never fires later, after that card has focus).
 */
@Composable
fun returningToOpener(): Boolean {
    val memory = LocalOpener.current
    return remember(memory) { memory?.returning == true }
}

/** Settings → Reduce motion: every rest scale is 1 and nothing lifts (tokens.css:346-353). */
val LocalReduceMotion = androidx.compose.runtime.staticCompositionLocalOf { false }

/** Settings → Text size: the scale of every word on screen (SettingsOptions.textScale); 1: the sizes as designed. */
val LocalTextScale = androidx.compose.runtime.staticCompositionLocalOf { 1f }

/** A box's size that holds words, grown with them (Settings › Text size): this at Small, a quarter more at Large. */
@Composable
fun Dp.withText(): Dp = this * LocalTextScale.current

/**
 * A block of words set at the foot of a fixed [height] of a laid-out geometry (Home's stage): filling it as designed,
 * and when larger words make it taller, grown up out of it (into the room above) instead of cut at its top.
 */
fun Modifier.footWithin(height: Dp): Modifier = this.layout { measurable, constraints ->
    val box = height.roundToPx()
    val placeable = measurable.measure(constraints.copy(minHeight = box, maxHeight = androidx.compose.ui.unit.Constraints.Infinity))
    layout(placeable.width, box) { placeable.place(0, box - placeable.height) }
}

/**
 * A line of words in a fixed [height] of a laid-out geometry (Home's row headings): placed at its top as designed, and
 * when larger words make it taller, grown up out of it (into the room above) instead of cut; the geometry is unchanged.
 */
fun Modifier.growsUpWithin(height: Dp): Modifier = this.layout { measurable, constraints ->
    val box = height.roundToPx()
    val placeable = measurable.measure(constraints.copy(minHeight = 0, maxHeight = androidx.compose.ui.unit.Constraints.Infinity))
    layout(placeable.width, box) { placeable.place(0, minOf(0, box - placeable.height)) }
}

/**
 * [content] with the app's text size: one font scale over the window's own, so every size in sp follows it (sizes in dp
 * and the subtitles, set in pixels, do not), on the platform's curve as its own font size setting does (small words grow
 * by the full scale, large headings a little less). A menu is a window of its own, with the window's density again: its
 * content is wrapped in this too.
 */
@Composable
fun TextScaled(content: @Composable () -> Unit) {
    val scale = LocalTextScale.current
    val here = androidx.compose.ui.platform.LocalDensity.current
    // (Applied once in a window: within a part already scaled, as it is.)
    if (here === LocalTextScaledDensity.current) {
        content()
        return
    }
    val scaled = remember(here, scale) { androidx.compose.ui.unit.Density(here.density, here.fontScale * scale) }
    androidx.compose.runtime.CompositionLocalProvider(
        androidx.compose.ui.platform.LocalDensity provides scaled,
        LocalTextScaledDensity provides scaled,
        content = content,
    )
}

/** The density TextScaled provided last (a window's content within it is scaled already). */
private val LocalTextScaledDensity = androidx.compose.runtime.staticCompositionLocalOf<androidx.compose.ui.unit.Density?> { null }

/**
 * A size in sp for words that are part of a picture (a designed card's title, initials, an avatar's letter): [dp] on
 * the screen at any text size, converted as the words themselves are drawn.
 */
@Composable
fun artSp(dp: Dp): androidx.compose.ui.unit.TextUnit = with(androidx.compose.ui.platform.LocalDensity.current) { dp.toSp() }

/**
 * Whether focus is inside the row or grid around a card: its other cards recede to .75 (components.css:669). Its tiles'
 * focus animations ([motions]) are retargeted by one watcher for the row ([FocusGroup]).
 */
class RowFocus {
    var focused by mutableStateOf(false)

    internal val motions = SnapshotList<TileMotion>()

    /** The row's focus changed (its modifier's callback). Timing builds' `directmotion`: its cards retargeted at once. */
    internal fun focusChanged(now: Boolean) {
        val changed = androidx.compose.runtime.snapshots.Snapshot.withoutReadObservation { focused } != now
        focused = now
        if (changed && com.snacks.player.tv.PerfSwitches.directMotion) {
            for (tile in motions.toList()) tile.retarget(now, tile.focused.value, tile.scale?.pressed?.value == true)
        }
    }
}

val LocalRowFocus = androidx.compose.runtime.compositionLocalOf<RowFocus?> { null }

/**
 * Wraps a row or grid so the cards in it know when a sibling is current. Pass the modifier to the row itself. One watcher
 * follows the row's focus and its tiles' focus and presses, and retargets each tile's recede, lift and scale as their own
 * watchers did, on the same snapshot notification (one woken per row, not three per tile).
 */
@Composable
fun FocusGroup(content: @Composable (Modifier) -> Unit) {
    val group = remember { RowFocus() }
    // (Timing builds' `directmotion`: no watcher; the focus callbacks retarget the cards.)
    if (!com.snacks.player.tv.PerfSwitches.directMotion) LaunchedEffect(group) {
        snapshotChanges {
            val rowFocused = group.focused
            rowFocused to group.motions.map { tile -> TileMotion.Seen(tile, tile.focused.value, tile.scale?.pressed?.value == true) }
        }.collect { (rowFocused, tiles) -> for (seen in tiles) seen.tile.retarget(rowFocused, seen.focused, seen.pressed) }
    }
    androidx.compose.runtime.CompositionLocalProvider(LocalRowFocus provides group) {
        content(Modifier.onFocusChanged { group.focusChanged(it.hasFocus) })
    }
}

/**
 * A tile's recede (siblings of the current tile at .75, 200 ms both ways), lift (a calm spring) and own scale, as its row's
 * watcher retargets them ([FocusGroup]); each animation runs in the tile's own [scope] (it ends with the tile).
 */
internal class TileMotion(
    val focused: androidx.compose.runtime.State<Boolean>,
    private val alpha: androidx.compose.animation.core.Animatable<Float, androidx.compose.animation.core.AnimationVector1D>,
    private val lifted: androidx.compose.animation.core.Animatable<Float, androidx.compose.animation.core.AnimationVector1D>,
    val scale: SurfaceScale?,
    private val scope: kotlinx.coroutines.CoroutineScope,
) {
    var recedes = false
    var lifts = false

    /** What the row's watcher read of one tile. */
    data class Seen(val tile: TileMotion, val focused: Boolean, val pressed: Boolean)

    fun retarget(rowFocused: Boolean, isFocused: Boolean, isPressed: Boolean) {
        val target = if (recedes && rowFocused && !isFocused) 0.75f else 1f
        if (target != alpha.targetValue) scope.launch { alpha.animateTo(target, FadeTween) }
        val up = if (lifts && isFocused) 1f else 0f
        if (up != lifted.targetValue) scope.launch { lifted.animateTo(up, LiftSpring) }
        scale?.retarget(scope, isFocused, isPressed)
    }
}

/** The desktop's focus motion: 140 ms in, 180 ms out, cubic-bezier(.22,1,.36,1), no overshoot (tokens.css:174-184). */
val EaseOut = androidx.compose.animation.core.CubicBezierEasing(0.22f, 1f, 0.36f, 1f)

/**
 * Overlays opening and closing (menus and their dim, the player's controls, the exit question, the start-up screen giving
 * way to the picture): the standard ease, slow out of rest and slow into it, so the motion is visible all through its
 * ~200 ms instead of being nearly done in the first frame (EaseOut is ~90 % there a third of the way in).
 */
val Settle = androidx.compose.animation.core.CubicBezierEasing(0.4f, 0f, 0.2f, 1f)

/**
 * Eases [value] to [target] over [ms] on the frame clock, and never by more than 1/[minFrames] of the way in one frame:
 * when the TV's frames come slowly (a busy frame right as something opens), the motion still shows its in-between steps
 * (at least [minFrames] - 1 of them, most where the curve is steep) instead of being spent across one or two drawn frames;
 * with quick frames it simply follows the curve in time. [from] is the frame time the clock starts at (the frame before
 * the first step); without it, the first frame. [drawn]: each step waits until the frame carrying the last one has been
 * finished by the render thread ([com.snacks.player.tv.DrawnFrames], at most a few frames), so the steps are the frames
 * the screen shows. Stops early (leaving [value] as it is) once [keepGoing] says so. Returns the last frame's time, so
 * another ease can follow on from it with no frame lost.
 */
suspend fun easeFrames(
    value: androidx.compose.runtime.MutableFloatState,
    target: Float,
    ms: Int,
    minFrames: Int,
    easing: androidx.compose.animation.core.Easing = Settle,
    from: Long? = null,
    drawn: Boolean = false,
    keepGoing: () -> Boolean = { true },
): Long {
    val start = value.floatValue
    if (start == target) return from ?: withFrameNanos { it }
    if (drawn) com.snacks.player.tv.DrawnFrames.hold()
    try {
        return easeSteps(value, start, target, ms, minFrames, easing, from, drawn, keepGoing)
    } finally {
        if (drawn) com.snacks.player.tv.DrawnFrames.release()
    }
}

private suspend fun easeSteps(
    value: androidx.compose.runtime.MutableFloatState,
    start: Float,
    target: Float,
    ms: Int,
    minFrames: Int,
    easing: androidx.compose.animation.core.Easing,
    from: Long?,
    drawn: Boolean,
    keepGoing: () -> Boolean,
): Long {
    var origin = from ?: -1L
    val limit = kotlin.math.abs(target - start) / minFrames
    var current = start
    var stepAt = -1L
    while (true) {
        var now = withFrameNanos { it }
        if (drawn && stepAt >= 0 && com.snacks.player.tv.DrawnFrames.live) {
            var waited = 0
            while (com.snacks.player.tv.DrawnFrames.count <= stepAt && waited++ < 6) now = withFrameNanos { it }
        }
        if (!keepGoing()) return now
        if (origin < 0) {
            origin = now
            continue
        }
        stepAt = com.snacks.player.tv.DrawnFrames.count
        val t = minOf(1f, (now - origin) / (ms * 1_000_000f))
        val eased = if (t >= 1f) target else start + (target - start) * easing.transform(t)
        current = if (target > start) minOf(eased, current + limit) else maxOf(eased, current - limit)
        value.floatValue = current
        if (current == target) return now
    }
}

/** The fade of a row's other tiles, both ways: 200 ms, eased out. */
private val FadeTween = androidx.compose.animation.core.tween<Float>(200, easing = EaseOut)

/** The lift: a calm spring for the rise, the scale and the shadow together (no visible overshoot, settles in ~300 ms). */
val LiftSpring = androidx.compose.animation.core.spring<Float>(dampingRatio = 0.9f, stiffness = 400f)

/**
 * A focusable tile with the TV's focus language: no ring, no rim, no border. The tile rests a little smaller (×.94;
 * avatars ×.9); the current one grows to full size, rises 3 dp (6 px) and casts a soft, dark layered shadow (a wide
 * ambient one and a tight contact one under it, near-black like the 02:16 elevation shadow: it always reads darker than
 * the page, never as a glow); its siblings in the row recede to .75. A [focusedScale] of 1 means a content row: it does
 * not scale or lift, its fill brightens.
 *
 * Every focus animation (the recede, the lift, the scale) runs in its own coroutine and is read only in the layers' draw
 * blocks, so a focus change recomposes none of a row's tiles and an animating tile recomposes nothing per frame.
 */
@Composable
fun FocusSurface(
    onClick: () -> Unit,
    modifier: Modifier = Modifier,
    shape: androidx.compose.ui.graphics.Shape = CardShape,
    focusedScale: Float = 1.08f,
    container: Color = Palette.Surface2,
    focusedContainer: Color = container,
    focusedContent: Color = Palette.Text,
    onLongClick: (() -> Unit)? = null,
    lift: Boolean = true,
    restScale: Float? = null,
    look: String? = null,
    /** The surface's own interactions, when its content draws from them too (its focus, as the surface does). */
    interactionSource: androidx.compose.foundation.interaction.MutableInteractionSource? = null,
    /**
     * A tile whose inside shows the page (Add profile's dashed circle): the lift's shadows fall outside it only, never
     * through its inside. The same shadows, cast from the same outline, with the tile as drawn (risen, scaled) cut out.
     */
    seeThrough: Boolean = false,
    content: @Composable () -> Unit,
) {
    val still = LocalReduceMotion.current
    val tile = focusedScale > 1f || restScale != null
    val rest = when {
        still -> 1f
        restScale != null -> restScale
        !tile -> 1f
        focusedScale >= 1.1f -> 0.9f
        else -> 0.94f
    }
    // Read only by the effects and layers below, never during composition.
    val focused = remember { mutableStateOf(false) }
    val row = LocalRowFocus.current
    val recedes = tile
    val lifts = tile && lift && !still
    // A tile composed into a row that already has focus starts receded (as the eased value always did).
    val alpha = remember {
        androidx.compose.animation.core.Animatable(androidx.compose.runtime.snapshots.Snapshot.withoutReadObservation { if (recedes && row?.focused == true) 0.75f else 1f })
    }
    val lifted = remember { androidx.compose.animation.core.Animatable(0f) }
    // The recede (siblings of the current tile at .75, 200 ms both ways) and the lift (a calm spring), as before: the same
    // animations, retargeted from snapshot changes instead of from recomposition (a retarget keeps the running velocity).
    // In a row or grid its row's watcher does it (TileMotion); a tile on its own (it never recedes) watches its lift.
    if (row == null) {
        androidx.compose.runtime.LaunchedEffect(lifts) {
            snapshotChanges { lifts && focused.value }.collect { up ->
                val target = if (up) 1f else 0f
                if (target != lifted.targetValue) launch { lifted.animateTo(target, LiftSpring) }
            }
        }
    }
    // A tile that rests smaller scales itself inside the surface (rememberSurfaceScale: the same tween tv-material ran),
    // read in its layer only. The surface then holds a constant scale, so it no longer recomposes on every frame of the
    // animation. The focus bounds stay unscaled, as before.
    val ownScale = tile && rest != 1f && focusedContainer == container
    val own = remember { androidx.compose.foundation.interaction.MutableInteractionSource() }
    val interactions = interactionSource ?: own
    val surfaceScale = rememberSurfaceScale(ownScale, rest, 1f, focused, interactions, rowDriven = row != null)
    val scale = surfaceScale.scale
    val tileMotion = if (row == null) null else {
        val tileScope = androidx.compose.runtime.rememberCoroutineScope()
        val motion = remember(row) { TileMotion(focused, alpha, lifted, surfaceScale.takeIf { ownScale }, tileScope) }
        motion.recedes = recedes
        motion.lifts = lifts
        androidx.compose.runtime.DisposableEffect(row, motion) {
            row.motions.add(motion)
            onDispose { row.motions.remove(motion) }
        }
        motion
    }
    val shadows = tile && !com.snacks.player.tv.PerfSwitches.noShadow && !com.snacks.player.tv.PerfSwitches.diagNoShadow
    // A round tile casts its shadows from a many-sided outline that follows its circle (shadowShapeFor).
    val shadowShape = remember(shape) { shadowShapeFor(shape) }
    // The lift's shadows go with the tile as drawn: cast from its outline at its own scale now, as strong as the lift and
    // never stronger than the tile's way to full size (on the way down the tile shrinks back first: its shadow with it, so
    // no frame shows a shadow bigger than its tile). A tile that does not scale casts at its lift.
    fun shadowScale(): Float = if (ownScale) scale.value else 1f
    fun shadowStrength(): Float {
        val up = lifted.value
        if (!ownScale || rest >= 1f) return up
        return minOf(up, ((scale.value - rest) / (1f - rest)).coerceIn(0f, 1f))
    }
    // A see-through tile's two shadows: cast by layers of their own (nothing drawn in them), drawn under the tile with its
    // inside cut out.
    val casters = if (seeThrough && shadows) arrayOf(androidx.compose.ui.graphics.rememberGraphicsLayer(), androidx.compose.ui.graphics.rememberGraphicsLayer()) else null
    Surface(
        onClick = onClick,
        onLongClick = onLongClick,
        modifier = modifier
            .surfaceFocus(interactions, onClick, onLongClick) {
                focused.value = it.isFocused || it.hasFocus
                // (Timing builds' `directmotion`: retargeted here, at once.)
                if (com.snacks.player.tv.PerfSwitches.directMotion) tileMotion?.retarget(row?.focused == true, focused.value, surfaceScale.pressed.value)
                if (it.isFocused) FocusLook.current = look ?: if (tile && lift) "tile" else "row"
            }
            .then(
                if (casters == null) Modifier else Modifier.drawWithContent {
                    val up = lifted.value
                    val strength = shadowStrength()
                    // (Hardware drawing only, as the layers' own shadows: a software draw of the window, a screenshot, has none,
                    // and cannot draw a layer.)
                    if (strength > 0f && drawContext.canvas.nativeCanvas.isHardwareAccelerated) {
                        // The tile as drawn: scaled inside the surface, risen 3 dp (below).
                        val s = scale.value
                        val inside = outlinePath(shape.createOutline(Size(size.width * s, size.height * s), layoutDirection, this))
                        inside.translate(Offset(size.width * (1f - s) / 2f, size.height * (1f - s) / 2f - 3.dp.toPx() * up))
                        val outline = ScaledShape(shadowShape, shadowScale()).createOutline(size, layoutDirection, this)
                        clipPath(inside, androidx.compose.ui.graphics.ClipOp.Difference) {
                            casters.forEachIndexed { i, layer ->
                                // As the layers below would cast them: the ambient one, then the contact one, both at the tile's alpha.
                                layer.alpha = if (com.snacks.player.tv.PerfSwitches.diagCardSolid) 1f else alpha.value
                                layer.shadowElevation = (if (i == 0) 10.dp else 2.dp).toPx() * strength
                                when (outline) {
                                    is androidx.compose.ui.graphics.Outline.Generic -> layer.setPathOutline(outline.path)
                                    is androidx.compose.ui.graphics.Outline.Rounded -> layer.setRoundRectOutline(
                                        Offset(outline.roundRect.left, outline.roundRect.top), Size(outline.roundRect.width, outline.roundRect.height),
                                        outline.roundRect.topLeftCornerRadius.x,
                                    )
                                    is androidx.compose.ui.graphics.Outline.Rectangle -> layer.setRectOutline(outline.rect.topLeft, outline.rect.size)
                                }
                                layer.record { drawRect(Color.Transparent) }
                                drawLayer(layer)
                            }
                        }
                    }
                    drawContent()
                },
            )
            .graphicsLayer {
                this.alpha = if (com.snacks.player.tv.PerfSwitches.diagCardSolid) 1f else alpha.value
                // The wide, soft ambient shadow: a hardware shadow on the lifted tile only (the tv-material glow drew on
                // every tile and cost ~200 ms in Home's first frame on the TV). Keys and buttons never lift. Its colour
                // is the default near-black, so it darkens the page under the card instead of tinting it.
                val strength = shadowStrength()
                // Below full strength and casting no shadow: a layer of its own, drawn once and composited at its alpha
                // while the card is unchanged. (A lifted card keeps the default, so its shadows are drawn as before.)
                // (Timing builds: `nocardlayer` turns it off.)
                compositingStrategy = if (com.snacks.player.tv.PerfSwitches.cardLayer && this.alpha < 1f && (strength <= 0f || !shadows)) androidx.compose.ui.graphics.CompositingStrategy.Offscreen
                else androidx.compose.ui.graphics.CompositingStrategy.Auto
                if (shadows && casters == null && strength > 0f) {
                    shadowElevation = 10.dp.toPx() * strength
                    this.shape = ScaledShape(shadowShape, shadowScale())
                    clip = false
                }
            }
            // The tight contact shadow just under the tile, dark too (tiles only: rows and settings carry no extra layer).
            .then(
                if (!shadows || casters != null) Modifier else Modifier.graphicsLayer {
                    val strength = shadowStrength()
                    if (strength > 0f) {
                        shadowElevation = 2.dp.toPx() * strength
                        this.shape = ScaledShape(shadowShape, shadowScale())
                        clip = false
                    }
                },
            )
            // The rise itself is drawn, not laid out: a layer translation here would move the tile's focus bounds
            // up with it, and the focus search would then take its row neighbours for the row below.
            .drawWithContent {
                val rise = 3.dp.toPx() * lifted.value
                if (rise == 0f) drawContent() else translate(top = -rise) { this@drawWithContent.drawContent() }
            },
        shape = ClickableSurfaceDefaults.shape(shape = shape),
        colors = ClickableSurfaceDefaults.colors(
            containerColor = if (ownScale) Color.Transparent else container,
            contentColor = Palette.Text,
            focusedContainerColor = if (ownScale) Color.Transparent else focusedContainer,
            focusedContentColor = focusedContent,
            pressedContainerColor = if (ownScale) Color.Transparent else focusedContainer,
            pressedContentColor = focusedContent,
        ),
        // Rows keep the surface's own (constant) scale; a scaling tile scales inside it (above).
        scale = if (ownScale) ClickableSurfaceDefaults.scale(scale = 1f, focusedScale = 1f, pressedScale = 1f)
        else ClickableSurfaceDefaults.scale(scale = rest, focusedScale = 1f, pressedScale = rest),
        interactionSource = interactions,
    ) {
        if (!ownScale) {
            content()
        } else {
            // What the surface drew under its scale, drawn here under ours: the fill in the tile's shape, the content
            // clipped to it, the whole scaled about its centre.
            Box(
                Modifier.fillMaxSize()
                    .graphicsLayer {
                        val s = scale.value
                        scaleX = s
                        scaleY = s
                        this.shape = shape
                        clip = true
                    }
                    .background(container, shape),
                propagateMinConstraints = true,
            ) { content() }
        }
    }
}

/**
 * [base]'s outline at [scale] about its box's centre: a tile drawn smaller than its box (resting, or on its way back)
 * casts its shadow from its own size. Equal at an equal scale, so a still tile's outline is not worked out again.
 */
internal data class ScaledShape(val base: androidx.compose.ui.graphics.Shape, val scale: Float) : androidx.compose.ui.graphics.Shape {
    override fun createOutline(
        size: androidx.compose.ui.geometry.Size,
        layoutDirection: androidx.compose.ui.unit.LayoutDirection,
        density: androidx.compose.ui.unit.Density,
    ): androidx.compose.ui.graphics.Outline {
        if (scale == 1f) return base.createOutline(size, layoutDirection, density)
        val inner = androidx.compose.ui.geometry.Size(size.width * scale, size.height * scale)
        val shift = Offset((size.width - inner.width) / 2f, (size.height - inner.height) / 2f)
        return when (val outline = base.createOutline(inner, layoutDirection, density)) {
            is androidx.compose.ui.graphics.Outline.Rectangle -> androidx.compose.ui.graphics.Outline.Rectangle(outline.rect.translate(shift))
            is androidx.compose.ui.graphics.Outline.Rounded -> outline.roundRect.let { r ->
                androidx.compose.ui.graphics.Outline.Rounded(
                    androidx.compose.ui.geometry.RoundRect(
                        r.left + shift.x, r.top + shift.y, r.right + shift.x, r.bottom + shift.y,
                        r.topLeftCornerRadius, r.topRightCornerRadius, r.bottomRightCornerRadius, r.bottomLeftCornerRadius,
                    ),
                )
            }
            is androidx.compose.ui.graphics.Outline.Generic -> androidx.compose.ui.graphics.Outline.Generic(Path().apply { addPath(outline.path, shift) })
        }
    }
}

/** The outline a lifted tile casts its shadows from: a round tile's is [RoundShadowShape]; any other shape is itself. */
/** An outline as a path of its own (a see-through tile's inside, cut out of its shadows). */
private fun outlinePath(outline: androidx.compose.ui.graphics.Outline): Path = when (outline) {
    is androidx.compose.ui.graphics.Outline.Generic -> Path().apply { addPath(outline.path) }
    is androidx.compose.ui.graphics.Outline.Rounded -> Path().apply { addRoundRect(outline.roundRect) }
    is androidx.compose.ui.graphics.Outline.Rectangle -> Path().apply { addRect(outline.rect) }
}

internal fun shadowShapeFor(shape: androidx.compose.ui.graphics.Shape): androidx.compose.ui.graphics.Shape =
    if (shape == CircleShape) RoundShadowShape else shape

/**
 * A round tile's shadow outline: its circle as a [SIDES]-sided polygon. On the TV (Android 9) the shadow of a small
 * circle's oval outline came out as a coarse polygon (an octagon, flat along the bottom, under the 20 dp avatar): the
 * renderer flattens the curve with a fixed tolerance. A polygon outline is cast as given, and at 64 sides it is the
 * circle to well under a pixel at any tile size here. The tile is still drawn and clipped as a circle, and a box that is
 * not square keeps the circle shape's own outline.
 */
internal object RoundShadowShape : androidx.compose.ui.graphics.Shape {
    const val SIDES = 64

    /** The polygon's corners for a [size] box: on its inscribed circle, evenly spaced, in order. */
    fun corners(size: androidx.compose.ui.geometry.Size): List<androidx.compose.ui.geometry.Offset> {
        val r = size.minDimension / 2f
        val cx = size.width / 2f
        val cy = size.height / 2f
        return (0 until SIDES).map { i ->
            val a = 2.0 * Math.PI * i / SIDES
            androidx.compose.ui.geometry.Offset(cx + r * kotlin.math.cos(a).toFloat(), cy + r * kotlin.math.sin(a).toFloat())
        }
    }

    override fun createOutline(
        size: androidx.compose.ui.geometry.Size,
        layoutDirection: androidx.compose.ui.unit.LayoutDirection,
        density: androidx.compose.ui.unit.Density,
    ): androidx.compose.ui.graphics.Outline {
        if (size.width != size.height || size.width <= 0f) return CircleShape.createOutline(size, layoutDirection, density)
        val path = androidx.compose.ui.graphics.Path()
        corners(size).forEachIndexed { i, p -> if (i == 0) path.moveTo(p.x, p.y) else path.lineTo(p.x, p.y) }
        path.close()
        return androidx.compose.ui.graphics.Outline.Generic(path)
    }
}

/** tv-material's surface scale easing (SurfaceScaleTokens.enterEasing), used for a surface's own scale. */
private val SurfaceScaleEasing = androidx.compose.animation.core.CubicBezierEasing(0f, 0f, 0.2f, 1f)

/** A surface's own focus scale and whether it is pressed (read in layers and draw blocks only). */
internal class SurfaceScale(rest: Float) {
    val scale = androidx.compose.animation.core.Animatable(rest)
    val pressed = mutableStateOf(false)
    internal var rest = rest
    internal var focusedScale = 1f
    internal var started = false
    private var wasFocused = false
    private var wasPressed = false

    /** (Re)started with [rest] and [focusedScale]: from the focus and press it has now, as a watcher's first look. */
    internal suspend fun restart(scope: kotlinx.coroutines.CoroutineScope, isFocused: Boolean) {
        if (!scale.isRunning && scale.value != rest && !isFocused) scale.snapTo(rest)
        wasFocused = isFocused
        wasPressed = pressed.value
        started = true
        val target = if (wasPressed) rest else if (wasFocused) focusedScale else rest
        if (target != scale.targetValue) scope.launch { scale.animateTo(target, tween(300, easing = SurfaceScaleEasing)) }
    }

    /** Its row's watcher saw this focus and press (a change of either retargets, as its own watcher did). */
    internal fun retarget(scope: kotlinx.coroutines.CoroutineScope, isFocused: Boolean, isPressed: Boolean) {
        if (!started || (isFocused == wasFocused && isPressed == wasPressed)) return
        val ms = when {
            isPressed && !wasPressed -> 120
            !isPressed && wasPressed -> 300
            isFocused && !wasFocused -> 300
            !isFocused && wasFocused -> 500
            else -> 300
        }
        wasFocused = isFocused
        wasPressed = isPressed
        val target = if (isPressed) rest else if (isFocused) focusedScale else rest
        if (target != scale.targetValue) scope.launch { scale.animateTo(target, tween(ms, easing = SurfaceScaleEasing)) }
    }
}

/**
 * The scale tv-material's surface ran (rest → [focusedScale] on focus, back to [rest] while pressed; tween 300 ms in, 500 ms
 * out, 120 ms down on a press, 300 ms back; cubic (0, 0, .2, 1)), run in its own coroutine when [enabled] so the surface
 * holding it never recomposes per frame. [focused] is the surface's focus as its onFocusChanged sees it; the presses come
 * from [interactions] (pass the same source to the surface).
 */
@Composable
internal fun rememberSurfaceScale(
    enabled: Boolean,
    rest: Float,
    focusedScale: Float,
    focused: androidx.compose.runtime.State<Boolean>,
    interactions: androidx.compose.foundation.interaction.MutableInteractionSource,
    /** A tile in a row: its row's watcher retargets the scale ([TileMotion]); it only starts it here. */
    rowDriven: Boolean = false,
): SurfaceScale {
    val state = remember { SurfaceScale(rest) }
    if (!enabled) return state
    LaunchedEffect(interactions) {
        val presses = ArrayList<androidx.compose.foundation.interaction.PressInteraction.Press>()
        interactions.interactions.collect { interaction ->
            when (interaction) {
                is androidx.compose.foundation.interaction.PressInteraction.Press -> presses += interaction
                is androidx.compose.foundation.interaction.PressInteraction.Release -> presses.remove(interaction.press)
                is androidx.compose.foundation.interaction.PressInteraction.Cancel -> presses.remove(interaction.press)
            }
            state.pressed.value = presses.isNotEmpty()
            // (Timing builds' `directmotion`: no row watcher to see the press; retargeted here.)
            if (rowDriven && com.snacks.player.tv.PerfSwitches.directMotion) state.retarget(this, focused.value, presses.isNotEmpty())
        }
    }
    if (rowDriven) {
        LaunchedEffect(rest, focusedScale) {
            state.rest = rest
            state.focusedScale = focusedScale
            state.restart(this, androidx.compose.runtime.snapshots.Snapshot.withoutReadObservation { focused.value })
        }
        return state
    }
    LaunchedEffect(rest, focusedScale) {
        val scale = state.scale
        if (!scale.isRunning && scale.value != rest && !focused.value) scale.snapTo(rest)
        var wasFocused = focused.value
        var wasPressed = state.pressed.value
        snapshotChanges { focused.value to state.pressed.value }.collect { (isFocused, isPressed) ->
            val ms = when {
                isPressed && !wasPressed -> 120
                !isPressed && wasPressed -> 300
                isFocused && !wasFocused -> 300
                !isFocused && wasFocused -> 500
                else -> 300
            }
            wasFocused = isFocused
            wasPressed = isPressed
            val target = if (isPressed) rest else if (isFocused) focusedScale else rest
            if (target != scale.targetValue) launch { scale.animateTo(target, tween(ms, easing = SurfaceScaleEasing)) }
        }
    }
    return state
}

/**
 * What a tv-material surface draws under its scale, drawn under [scale] instead (inside a surface that holds scale 1 and
 * no fill): the fill in [shape] ([fill] gives the colour for focused, pressed), the content clipped to the shape, all
 * scaled about the centre. For scales up to 1 only (the surface's own clip is at full size).
 */
internal fun Modifier.scaledFill(
    scale: SurfaceScale,
    shape: androidx.compose.ui.graphics.Shape,
    focused: androidx.compose.runtime.State<Boolean>,
    fill: (focused: Boolean, pressed: Boolean) -> Color,
): Modifier = this
    .graphicsLayer {
        val s = scale.scale.value
        scaleX = s
        scaleY = s
        this.shape = shape
        clip = true
    }
    .drawBehind {
        val color = fill(focused.value, scale.pressed.value)
        if (color.alpha > 0f) drawOutline(shape.createOutline(size, layoutDirection, this), color)
    }

/** Buttons are r-2 rounded (12 px → 6 dp); top-bar links, chips, season tabs and skip pills are pills. */
val ButtonShape = RoundedCornerShape(6.dp)

/**
 * A button (components.css:100-159). At rest a translucent platter under a light label; the primary (Play / Resume) rests
 * as a light-grey platter (.86) under a dark label. Current: the white platter (#F4F5F8) under a dark label (#0A0B10). The
 * platter rests at ×.94 and grows to 1 (the primary to 1.04). Violet is never focus.
 */
@Composable
fun PillButton(
    text: String,
    onClick: () -> Unit,
    modifier: Modifier = Modifier,
    primary: Boolean = false,
    leading: (@Composable (Color) -> Unit)? = null,
    shape: androidx.compose.ui.graphics.Shape = ButtonShape,
    large: Boolean = false,
    icon: String? = null,
    label: String = text,
    ghost: Boolean = false,
    padding: Dp? = null,
) {
    val focusedState = remember { mutableStateOf(false) }
    var focused by focusedState
    val still = LocalReduceMotion.current
    // The primary rests light only while nothing but a tile (or itself) is current (components.css:150-168).
    val light = primary && (focused || FocusLook.primaryRests)
    val ink = when {
        focused || light -> Palette.OnPlatter
        ghost -> Palette.Text2
        else -> Palette.Text
    }
    val restFill = when {
        light -> Palette.PrimaryRest
        ghost -> Color.Transparent
        else -> Palette.PlatterRest
    }
    val rest = if (still) 1f else 0.94f
    val grow = if (still) 1f else if (primary) 1.04f else 1f
    // A button that grows only to its own size scales itself inside the surface (the same tween, read in its layer), so it
    // does not recompose on every frame of the animation. The primary grows past its bounds (1.04), beyond the surface's
    // own clip, so it keeps the surface's scale.
    val ownScale = rest != 1f && grow <= 1f
    val interactions = remember { androidx.compose.foundation.interaction.MutableInteractionSource() }
    val scaled = rememberSurfaceScale(ownScale, rest, grow, focusedState, interactions)
    val context = androidx.compose.ui.platform.LocalContext.current
    Surface(
        onClick = onClick,
        modifier = modifier.surfaceFocus(interactions, onClick) {
            if (it.isFocused != focused) DebugFocus.mark(context, label, it.isFocused)
            if (it.isFocused) FocusLook.current = "button"
            focused = it.isFocused
        },
        shape = ClickableSurfaceDefaults.shape(shape = shape),
        colors = ClickableSurfaceDefaults.colors(
            containerColor = if (ownScale) Color.Transparent else restFill,
            contentColor = ink,
            focusedContainerColor = if (ownScale) Color.Transparent else Palette.Platter,
            focusedContentColor = Palette.OnPlatter,
            pressedContainerColor = if (ownScale) Color.Transparent else Palette.Platter,
            pressedContentColor = Palette.OnPlatter,
        ),
        scale = if (ownScale) ClickableSurfaceDefaults.scale(scale = 1f, focusedScale = 1f, pressedScale = 1f)
        else ClickableSurfaceDefaults.scale(scale = rest, focusedScale = grow),
        interactionSource = interactions,
    ) {
        // btn (58 px, label 22 px) or btn-lg (68 px, label 24.4 px, 28 px icon) at 1080p.
        val body: @Composable () -> Unit = {
            Row(
                // (Its height grows with its words: Settings › Text size.)
                modifier = Modifier.height((if (large) 34.dp else 29.dp).withText()).padding(horizontal = padding ?: if (large) 18.dp else 16.dp),
                verticalAlignment = Alignment.CenterVertically,
                horizontalArrangement = Arrangement.spacedBy(if (large) 9.dp else 7.dp),
            ) {
                if (leading != null) leading(ink)
                if (icon != null) SnacksIcon(icon, ink, if (large) 14.dp else 11.dp)
                if (text.isNotEmpty()) {
                    CutText(text, style = if (large) MaterialTheme.typography.labelLarge.copy(fontSize = 12.2.sp) else MaterialTheme.typography.labelLarge, color = ink, maxLines = 1)
                }
            }
        }
        if (!ownScale) {
            body()
        } else {
            Box(Modifier.scaledFill(scaled, shape, focusedState) { isFocused, isPressed -> if (isFocused || isPressed) Palette.Platter else restFill }, propagateMinConstraints = true) { body() }
        }
    }
}

/**
 * The wall clock's minute (HeroClock: tests may hold it), turning as each minute turns: an "ends at" time read with it keeps
 * up with the clock while it shows (a title's page, a show's, Home's stage). Every reader shares [MinuteClock]'s one
 * ticker, so every "ends at" on the screen turns in the same frame.
 */
@Composable
fun clockMinute(): Long {
    val minute = androidx.compose.runtime.remember { MinuteClock.minuteNow() }.collectAsState()
    androidx.compose.runtime.DisposableEffect(Unit) {
        MinuteClock.join()
        onDispose { MinuteClock.leave() }
    }
    return minute.value
}

/**
 * The one minute ticker of the app's "ends at" times: the wall clock's minute, turned on the clock's own minute boundary
 * (the next turn worked out from the clock each time, so it never drifts), running while anything reads it. Main thread.
 */
object MinuteClock {
    private val minute = kotlinx.coroutines.flow.MutableStateFlow(com.snacks.player.tv.ui.home.HeroClock.now() / 60_000L)
    private val scope = kotlinx.coroutines.CoroutineScope(kotlinx.coroutines.SupervisorJob() + kotlinx.coroutines.Dispatchers.Main.immediate)
    private var ticker: kotlinx.coroutines.Job? = null
    private var readers = 0

    /** The minute as it is now (read afresh: no reader may have kept the ticker going), to follow from there. */
    fun minuteNow(): kotlinx.coroutines.flow.StateFlow<Long> {
        minute.value = com.snacks.player.tv.ui.home.HeroClock.now() / 60_000L
        return minute
    }

    fun join() {
        readers++
        if (ticker?.isActive == true) return
        ticker = scope.launch {
            while (true) {
                minute.value = com.snacks.player.tv.ui.home.HeroClock.now() / 60_000L
                kotlinx.coroutines.delay(60_000L - com.snacks.player.tv.ui.home.HeroClock.now() % 60_000L)
            }
        }
    }

    fun leave() {
        readers = (readers - 1).coerceAtLeast(0)
        if (readers == 0) {
            ticker?.cancel()
            ticker = null
        }
    }
}

/** Semantics: the share a [ProgressLine] shows. */
val ShownProgress = SemanticsPropertyKey<Float>("ShownProgress")
var SemanticsPropertyReceiver.shownProgress by ShownProgress

/**
 * The gap between a row's title and what trails it (a song's time, a title's kind; as a Settings row's value stands off
 * its title): the title takes the width left after that item's own width and this gap, so the two never touch.
 */
val ROW_TRAILING_GAP = 12.dp

/** Semantics: what trails a row's title (a time, a value, a hint, a ✓, a badge); the checks keep the title clear of it. */
val RowTrailing = SemanticsPropertyKey<Unit>("RowTrailing")

/** Marks what trails a row's title ([RowTrailing]). */
fun Modifier.rowTrailing(): Modifier = semantics { this[RowTrailing] = Unit }

/** A thin progress line (resume position, playback position). */
@Composable
fun ProgressLine(fraction: Float, modifier: Modifier = Modifier, height: Dp = 3.dp, track: Color = Color(0x38FFFFFF), fill: Color = Palette.Accent) {
    // (The share it shows, for the tests, which hold a card's against the stage's: nothing drawn changes.)
    Box(modifier.height(height).clip(RoundedCornerShape(50)).background(track).semantics { shownProgress = fraction }) {
        Box(Modifier.fillMaxWidth(fraction.coerceIn(0f, 1f)).height(height).background(fill))
    }
}

/** A 2:3 poster card. A title without a poster gets its own designed art (tint and name), not an empty tile. */
@Composable
fun PosterCard(item: Item, base: String?, width: Dp, onClick: () -> Unit, onFocused: () -> Unit, modifier: Modifier = Modifier) {
    // Albums, artists and tracks have square covers; video has 2:3 posters. An artist is a tile like any other (the 02:16
    // look): its picture in the card's rounded square, else the designed card with its name.
    val square = isSquareCard(item)
    val music = if (square && item.available) com.snacks.player.tv.ui.music.LocalMusic.current else null
    val queue = if (music != null) remember(item.id) { com.snacks.player.tv.ui.music.QueueAnchor() } else null
    FocusSurface(
        onClick = onClick,
        onLongClick = queue?.let { it::show },
        modifier = modifier.then(queue?.modifier ?: Modifier).width(width).aspectRatio(if (square) 1f else 2f / 3f).onFocusChanged { if (it.isFocused) onFocused() },
        shape = CardShape,
    ) {
        Box(Modifier.fillMaxSize()) {
            val poster = posterPath(item)
            val url = posterUrl(base, item, width)
            // A picture that will not load (an error, not one still coming) is as none: the fallback whole (artwork.js onError).
            var failed by remember(url) { mutableStateOf(false) }
            // An artist with no picture: their initials (the desktop's artist card), the name under the card; a title: its
            // designed card.
            if (item.type == "artist") InitialsArt(Catalog.cardTitle(item), Modifier.fillMaxSize(), INITIALS_TITLE_LG, showLetters = poster == null || failed)
            else FallbackArt(Catalog.cardTitle(item), Modifier.fillMaxSize(), accent = item.artwork.colors?.accent, showTitle = poster == null || failed, glyph = glyphFor(item.type))
            AsyncImage(
                model = rememberArtRequest(url),
                contentDescription = Catalog.cardTitle(item),
                contentScale = ContentScale.Crop,
                onError = { failed = true },
                modifier = Modifier.fillMaxSize(),
            )
            Catalog.progress(item)?.let { fraction ->
                ProgressLine(fraction, Modifier.align(Alignment.BottomCenter).fillMaxWidth().padding(8.dp))
            }
            if (music != null && queue != null) queue.Popup(music, item)
        }
    }
}

/** Albums, artists and tracks have square covers; video has 2:3 posters. */
fun isSquareCard(item: Item): Boolean = item.type == "album" || item.type == "artist" || item.type == "track"

/**
 * The widths of a fixed-column grid's columns in px, as the lazy grid lays them out: [available] px (the grid's width
 * less its side padding) less the gaps, shared out with the leftover pixels one each to the first columns.
 */
fun gridCells(available: Int, count: Int, spacing: Int): IntArray {
    val withoutGaps = available - spacing * (count - 1)
    val each = withoutGaps / count
    val left = withoutGaps % count
    return IntArray(count) { each + if (it < left) 1 else 0 }
}

/** A card's poster path (its own poster, else its thumb, else its season's or show's poster). */
fun posterPath(item: Item): String? = item.artwork.poster ?: item.artwork.thumb ?: item.parent?.artwork?.poster ?: item.grandparent?.artwork?.poster

/** The poster address a [PosterCard] [width] wide asks for. */
fun posterUrl(base: String?, item: Item, width: Dp): String? = Artwork.url(base, posterPath(item), (width.value * 2).toInt())

/**
 * A card's picture: the address as before (the loader's own cross-fade in from nothing). When the same picture is in
 * memory already at another size (a smaller card decoded it), it stands in while the picture at the card's own size
 * loads, so the card never shows empty first, and is then replaced by it outright: a cross-fade would keep the stand-in
 * drawn under the picture in its last frame (the loader holds a picture from memory at full strength under the one fading
 * in, then draws nothing more once it is done), which doubles the anti-aliased rim of a rounded card at rest.
 */
@Composable
fun rememberArtRequest(url: String?): Any? {
    // Only on a person's page ([LocalArtStandIn]); everywhere else the plain address, as bench18 asked.
    if (!LocalArtStandIn.current) return url
    val context = androidx.compose.ui.platform.LocalContext.current
    return remember(url) {
        val inMemory = url != null && coil.Coil.imageLoader(context).memoryCache?.get(coil.memory.MemoryCache.Key(url)) != null
        artRequest(context, url, inMemory)
    }
}

/** Whether pictures may take a stand-in from memory ([rememberArtRequest]): a person's page only. */
val LocalArtStandIn = androidx.compose.runtime.staticCompositionLocalOf { false }

/** [rememberArtRequest]'s model: the plain address, or with the picture in memory, it as stand-in and no cross-fade. */
internal fun artRequest(context: android.content.Context, url: String?, inMemory: Boolean): Any? =
    if (url == null || !inMemory) url
    else coil.request.ImageRequest.Builder(context).data(url)
        .placeholderMemoryCacheKey(coil.memory.MemoryCache.Key(url))
        .crossfade(false)
        .build()

/** The fallback card's glyph for a kind of title. */
fun glyphFor(type: String?): String = when (type) {
    "show", "season", "episode" -> "tv"
    "album", "artist", "track" -> "music"
    else -> "film"
}

/** A 16:9 card (Continue watching, episodes): picture, progress, and the title under it. */
@Composable
fun LandscapeCard(
    title: String,
    subtitle: String?,
    image: String?,
    progress: Float?,
    width: Dp,
    onClick: () -> Unit,
    onFocused: () -> Unit,
    modifier: Modifier = Modifier,
    onLongClick: (() -> Unit)? = null,
    logo: String? = null,
    inside: String? = null,
    caption: Boolean = true,
    nameOnArt: Boolean = true,
) {
    Column(modifier.width(width)) {
        FocusSurface(
            onClick = onClick,
            onLongClick = onLongClick,
            modifier = Modifier.fillMaxWidth().aspectRatio(16f / 9f).onFocusChanged { if (it.isFocused) onFocused() },
            focusedScale = 1.06f,
            shape = TileShape,
        ) {
            Box(Modifier.fillMaxSize()) {
                // A picture (or logo) that will not load is as none: the designed card with its title (the name for the logo).
                var failed by remember(image) { mutableStateOf(false) }
                var logoFailed by remember(logo) { mutableStateOf(false) }
                val picture = image.takeUnless { failed }
                val mark = logo.takeUnless { logoFailed }
                FallbackArt(title, Modifier.fillMaxSize(), showTitle = picture == null)
                AsyncImage(model = image, contentDescription = title, contentScale = ContentScale.Crop, onError = { failed = true }, modifier = Modifier.fillMaxSize())
                if (!caption) {
                    // The Home rail tile carries everything (home.css:583-623): the logo (or the name) at the bottom left,
                    // the time left at the bottom right, a 4 px bar inset 7 %; no caption under it.
                    Box(Modifier.align(Alignment.BottomCenter).fillMaxWidth().fillMaxHeight(0.55f).background(Palette.ScrimBottom))
                    Row(
                        Modifier.align(Alignment.BottomStart).fillMaxWidth().padding(start = width * 0.07f, end = width * 0.07f, bottom = if (progress != null) 13.dp else 9.dp),
                        verticalAlignment = Alignment.Bottom,
                    ) {
                        Box(Modifier.weight(1f).height(26.dp.withText()), contentAlignment = Alignment.BottomStart) {
                            if (mark != null && picture != null) {
                                AsyncImage(model = mark, contentDescription = null, contentScale = ContentScale.Fit, alignment = Alignment.BottomStart, onError = { logoFailed = true }, modifier = Modifier.fillMaxWidth(0.8f).fillMaxHeight())
                            } else if (picture != null && nameOnArt) {
                                // (Its name for the tests, which check a logo that will not load shows it: nothing drawn changes.)
                                CutText(title, Modifier.testTag("tile-name"), style = MaterialTheme.typography.titleMedium.copy(fontWeight = FontWeight.Bold), color = Palette.Text, maxLines = 1)
                            }
                        }
                        if (inside != null) {
                            Spacer(Modifier.width(6.dp))
                            CutText(inside, Modifier.rowTrailing(), style = MaterialTheme.typography.labelMedium.copy(fontWeight = FontWeight.SemiBold), color = Color(0xD9F4F5F8), maxLines = 1)
                        }
                    }
                    if (progress != null) {
                        ProgressLine(progress, Modifier.align(Alignment.BottomCenter).fillMaxWidth().padding(start = width * 0.07f, end = width * 0.07f, bottom = 7.dp), height = 2.dp)
                    }
                } else {
                    if (mark != null && picture != null) {
                        // The title's logo on the tile, over a soft foot scrim.
                        Box(Modifier.align(Alignment.BottomCenter).fillMaxWidth().fillMaxHeight(0.55f).background(Palette.ScrimBottom))
                        AsyncImage(
                            model = mark, contentDescription = null, contentScale = ContentScale.Fit, alignment = Alignment.BottomStart, onError = { logoFailed = true },
                            modifier = Modifier.align(Alignment.BottomStart).padding(start = 10.dp, bottom = 14.dp).fillMaxWidth(0.55f).fillMaxHeight(0.28f),
                        )
                    }
                    if (progress != null) {
                        Box(Modifier.align(Alignment.BottomCenter).fillMaxWidth().height(28.dp).background(Palette.ScrimBottom))
                        ProgressLine(progress, Modifier.align(Alignment.BottomCenter).fillMaxWidth().padding(horizontal = 10.dp, vertical = 8.dp))
                    }
                }
            }
        }
        if (caption) {
            Spacer(Modifier.height(8.dp))
            CutText(title, style = MaterialTheme.typography.titleSmall, color = Palette.Text, maxLines = 1)
            if (subtitle != null) {
                CutText(subtitle, style = MaterialTheme.typography.labelMedium, color = Palette.Text3, maxLines = 1)
            }
        }
    }
}

/**
 * A profile's avatar (components.css .avatar): a white highlight at 30 % 20 % over a 145° gradient from its colour to
 * the colour mixed 62 % with #05060A (oklab), a 1 px inset ring at .12, bold initials at .4 of the size (.36 when large).
 */
@Composable
fun Avatar(user: User, size: Dp, modifier: Modifier = Modifier) {
    val color = remember(user.avatar.color) { parseColor(user.avatar.color) ?: Palette.Surface4 }
    val deep = remember(color) { Color(com.snacks.player.tv.data.Hue.mix(color.toArgb().toLong() and 0xFFFFFFFFL, 0xFF05060AL, 0.62)) }
    Box(
        modifier.size(size).clip(CircleShape).drawBehind {
            val w = this.size.width
            // 145deg: toward the bottom right, a little more down than across.
            val angle = Math.toRadians(145.0 - 90.0)
            val dx = (kotlin.math.cos(angle) * w / 2).toFloat()
            val dy = (kotlin.math.sin(angle) * w / 2).toFloat()
            drawRect(Brush.linearGradient(listOf(color, deep), start = Offset(w / 2 - dx, w / 2 - dy), end = Offset(w / 2 + dx, w / 2 + dy)))
            drawRect(Brush.radialGradient(0f to Color(0x38FFFFFF), 0.55f to Color.Transparent, center = Offset(w * 0.3f, w * 0.2f), radius = w * 1.2f))
            drawCircle(Color(0x1FFFFFFF), radius = w / 2 - 0.5.dp.toPx(), style = Stroke(1.dp.toPx() / 1.3f))
        },
        contentAlignment = Alignment.Center,
    ) {
        Text(
            user.avatar.initials.uppercase(),
            color = Color.White,
            // (Sized to its circle: the same at any text size.)
            fontSize = artSp((size.value * (if (size >= 50.dp) 0.36f else 0.4f)).dp),
            fontWeight = FontWeight.Bold,
            letterSpacing = (-0.01).em,
        )
    }
}

fun parseColor(hex: String?): Color? {
    val text = hex?.removePrefix("#") ?: return null
    if (text.length != 6) return null
    val value = text.toLongOrNull(16) ?: return null
    return Color(0xFF000000 or value)
}

/** How long a loading screen waits before it shows its spinner: a spinner that would show for less is only a flash. */
const val SPINNER_DELAY_MS = 300L

/**
 * A quiet spinner. With [delayMs], it shows only if it is still wanted after that long (a quick load never flashes it),
 * fading in over 200 ms, spinning all the while.
 */
@Composable
fun Spinner(modifier: Modifier = Modifier, size: Dp = 40.dp, stroke: Dp = 3.dp, delayMs: Long = 0L) {
    if (delayMs <= 0L) {
        SpinnerArc(modifier, size, stroke)
        return
    }
    val shown = remember { mutableStateOf(false) }
    val alpha = remember { androidx.compose.animation.core.Animatable(0f) }
    LaunchedEffect(Unit) {
        kotlinx.coroutines.delay(delayMs)
        shown.value = true
        alpha.animateTo(1f, tween(200, easing = EaseOut))
    }
    if (shown.value) SpinnerArc(modifier.graphicsLayer { this.alpha = alpha.value }, size, stroke)
}

@Composable
private fun SpinnerArc(modifier: Modifier, size: Dp, stroke: Dp) {
    val transition = rememberInfiniteTransition(label = "spinner")
    val angle by transition.animateFloat(0f, 360f, infiniteRepeatable(tween(900, easing = LinearEasing), RepeatMode.Restart), label = "angle")
    val width = stroke
    Canvas(modifier.size(size)) {
        val stroke = width.toPx()
        drawArc(Color(0x33FFFFFF), 0f, 360f, false, style = Stroke(stroke), topLeft = Offset(stroke / 2, stroke / 2), size = Size(this.size.width - stroke, this.size.height - stroke))
        drawArc(Palette.Text, angle, 90f, false, style = Stroke(stroke), topLeft = Offset(stroke / 2, stroke / 2), size = Size(this.size.width - stroke, this.size.height - stroke))
    }
}

@Composable
fun PlayGlyph(color: Color, modifier: Modifier = Modifier, size: Dp = 14.dp) {
    Canvas(modifier.size(size)) {
        val path = Path().apply {
            moveTo(this@Canvas.size.width * 0.18f, 0f)
            lineTo(this@Canvas.size.width, this@Canvas.size.height / 2f)
            lineTo(this@Canvas.size.width * 0.18f, this@Canvas.size.height)
            close()
        }
        drawPath(path, color)
    }
}

@Composable
fun PauseGlyph(color: Color, modifier: Modifier = Modifier, size: Dp = 14.dp) {
    Canvas(modifier.size(size)) {
        val bar = this.size.width * 0.3f
        drawRect(color, topLeft = Offset(this.size.width * 0.08f, 0f), size = Size(bar, this.size.height))
        drawRect(color, topLeft = Offset(this.size.width * 0.62f, 0f), size = Size(bar, this.size.height))
    }
}

/**
 * A text field for the remote. The D-pad stops on the field itself; the editor inside cannot take focus until Select
 * (Center/Enter) is pressed, so passing over a field — the password field included — never brings up the TV keyboard.
 * Up and Down leave it, editing or not. [secret] masks the text; the caller keeps it in its view model only (no saved state).
 */
@Composable
fun TvTextField(
    value: String,
    onValueChange: (String) -> Unit,
    label: String,
    modifier: Modifier = Modifier,
    secret: Boolean = false,
    keyboardType: KeyboardType = KeyboardType.Text,
    imeAction: ImeAction = ImeAction.Next,
    onSubmit: () -> Unit = {},
    placeholder: String? = null,
    leadingIcon: String? = null,
) {
    var focused by remember { mutableStateOf(false) }
    var editing by remember { mutableStateOf(false) }
    val editor = remember { FocusRequester() }
    val focusManager = LocalFocusManager.current
    val keyboard = LocalSoftwareKeyboardController.current
    LaunchedEffect(editing) {
        if (!editing) return@LaunchedEffect
        withFrameNanos { }
        editor.requestFocusIfAttached()
        keyboard?.show()
    }
    Column(modifier) {
        Text(label, style = MaterialTheme.typography.labelMedium, color = if (focused) Palette.Text else Palette.Text3)
        Spacer(Modifier.height(6.dp))
        Box(
            Modifier
                .fillMaxWidth()
                .onPreviewKeyEvent { event ->
                    if (event.type != KeyEventType.KeyDown) return@onPreviewKeyEvent false
                    when (event.key) {
                        Key.DirectionDown -> focusManager.moveFocus(FocusDirection.Down)
                        Key.DirectionUp -> focusManager.moveFocus(FocusDirection.Up)
                        Key.DirectionCenter, Key.Enter, Key.NumPadEnter -> if (!editing) {
                            editing = true
                            true
                        } else {
                            false
                        }
                        else -> false
                    }
                }
                .onFocusChanged {
                    focused = it.hasFocus
                    if (it.hasFocus) FocusLook.current = "field"
                    if (!it.hasFocus) editing = false
                }
                .keptFocus()
                .focusable()
                // No ring: the current field inverts to the white platter with dark text (components.css:247-258).
                .clip(RoundedCornerShape(10.dp))
                .background(if (focused) Palette.Platter else Palette.PlatterRest)
                .border(1.dp, if (focused) Color.Transparent else Palette.Hairline, RoundedCornerShape(10.dp))
                .padding(horizontal = 16.dp, vertical = 12.dp),
        ) {
            if (leadingIcon != null) {
                SnacksIcon(leadingIcon, if (focused) Palette.OnPlatter else Palette.Text3, 12.dp, Modifier.align(Alignment.CenterStart), stroke = 1.dp)
            }
            BasicTextField(
                value = value,
                onValueChange = onValueChange,
                singleLine = true,
                textStyle = MaterialTheme.typography.bodyLarge.copy(color = if (focused) Palette.OnPlatter else Palette.Text),
                cursorBrush = SolidColor(if (focused) Palette.OnPlatter else Palette.Text),
                visualTransformation = if (secret) PasswordVisualTransformation() else VisualTransformation.None,
                keyboardOptions = KeyboardOptions(
                    keyboardType = if (secret) KeyboardType.Password else keyboardType,
                    imeAction = imeAction,
                    autoCorrectEnabled = false,
                    showKeyboardOnFocus = false,
                ),
                keyboardActions = KeyboardActions(onDone = { onSubmit() }, onGo = { onSubmit() }),
                modifier = Modifier
                    .fillMaxWidth()
                    .padding(start = if (leadingIcon != null) 20.dp else 0.dp)
                    .focusHandle(editor)
                    .focusProperties { canFocus = editing },
            )
            if (value.isEmpty() && !editing) {
                Text(
                    if (focused && placeholder == null) "Press Select to type" else placeholder ?: "",
                    modifier = Modifier.padding(start = if (leadingIcon != null) 20.dp else 0.dp),
                    style = MaterialTheme.typography.bodyLarge,
                    color = if (focused) Color(0x800A0B10) else Palette.Text3,
                )
            }
        }
    }
}

/**
 * A scroll rule for TV lists: the focused item settles [pivot] below the top of its list instead of at the nearest edge,
 * so the row (or grid line) above is never left half cut off.
 */
@OptIn(ExperimentalFoundationApi::class)
@Composable
fun rememberPivotSpec(pivot: Dp): BringIntoViewSpec {
    val pixels = with(LocalDensity.current) { pivot.toPx() }
    return remember(pixels) {
        object : BringIntoViewSpec {
            override fun calculateScrollDistance(offset: Float, size: Float, containerSize: Float): Float = offset - pixels
        }
    }
}

/**
 * Art for a title that has none: the desktop's generated card (components.css:571-592). The hue is the title's FNV-1a
 * hash (home-reasons.js:447), the fill a radial oklch(.46 .07 h / .9) pool at 18 % 0 % over a 165° gradient from
 * oklch(.38 .06 h) to oklch(.26 .05 h+36); the title is bold, line-height 1.04, −0.02em, up to 4 lines, 10 % padding.
 */
@Composable
fun FallbackArt(title: String, modifier: Modifier = Modifier, accent: String? = null, showTitle: Boolean = true, glyph: String = "film", glyphOnly: Boolean = false) {
    val hue = remember(title) { com.snacks.player.tv.data.Hue.title(title).toDouble() }
    val pool = remember(hue) { Color(com.snacks.player.tv.data.Hue.oklch(0.46, 0.07, hue, 0.9)) }
    val from = remember(hue) { Color(com.snacks.player.tv.data.Hue.oklch(0.38, 0.06, hue)) }
    val to = remember(hue) { Color(com.snacks.player.tv.data.Hue.oklch(0.26, 0.05, hue + 36)) }
    if (com.snacks.player.tv.PerfSwitches.boxArt) {
        // (Timing builds, `boxart`:) the backdrop sized by a BoxWithConstraints of its own, under a picture too, as before.
        androidx.compose.foundation.layout.BoxWithConstraints(modifier) {
            val w = constraints.maxWidth.toFloat()
            val h = constraints.maxHeight.toFloat()
            // 165deg: from the top (slightly left) to the bottom (slightly right).
            val dx = (kotlin.math.sin(Math.toRadians(165.0)) * h / 2).toFloat()
            Box(
                Modifier.fillMaxSize()
                    .background(Brush.linearGradient(listOf(from, to), start = androidx.compose.ui.geometry.Offset(w / 2 - dx, 0f), end = androidx.compose.ui.geometry.Offset(w / 2 + dx, h)))
                    .background(Brush.radialGradient(0f to pool, 0.62f to Color.Transparent, center = androidx.compose.ui.geometry.Offset(w * 0.18f, 0f), radius = maxOf(w * 1.2f, h * 0.8f))),
            )
            FallbackMarks(title, showTitle, glyph, glyphOnly)
        }
        return
    }
    // The backdrop worked out from the art's own size as it is drawn (kept until the size or hue changes): no measuring
    // pass of its own to learn its size first. A BoxWithConstraints, a subcomposition for every card, cost the frames a
    // page is built in, under a picture that covers the backdrop most of the time; the glyph and the title, sized to the
    // card, have one only when they are shown.
    // (Timing builds, `diag-noartback`, measurement only: no backdrop where neither the title nor the glyph shows, that is
    // wherever the card has a picture set.)
    val noBackdrop = com.snacks.player.tv.PerfSwitches.diagNoArtBack && !showTitle && !glyphOnly
    Box(
        if (noBackdrop) modifier else modifier.drawWithCache {
            val w = size.width
            val h = size.height
            // 165deg: from the top (slightly left) to the bottom (slightly right).
            val dx = (kotlin.math.sin(Math.toRadians(165.0)) * h / 2).toFloat()
            val linear = Brush.linearGradient(listOf(from, to), start = androidx.compose.ui.geometry.Offset(w / 2 - dx, 0f), end = androidx.compose.ui.geometry.Offset(w / 2 + dx, h))
            val radial = Brush.radialGradient(0f to pool, 0.62f to Color.Transparent, center = androidx.compose.ui.geometry.Offset(w * 0.18f, 0f), radius = maxOf(w * 1.2f, h * 0.8f))
            onDrawBehind {
                drawRect(linear)
                drawRect(radial)
            }
        },
    ) {
        if (showTitle || glyphOnly) androidx.compose.foundation.layout.BoxWithConstraints(Modifier.fillMaxSize()) { FallbackMarks(title, showTitle, glyph, glyphOnly) }
    }
}

/** [FallbackArt]'s glyph and title, sized to the card. */
@Composable
private fun androidx.compose.foundation.layout.BoxWithConstraintsScope.FallbackMarks(title: String, showTitle: Boolean, glyph: String, glyphOnly: Boolean) {
    if (glyphOnly && !showTitle) {
        // An icon's fallback (artwork.js fallbackIcon, components.css:569): the kind's glyph centred at 50 %, where the
        // title is beside the art already (an episode's row).
        SnacksIcon(glyph, Color(0x80F4F5F8), (maxWidth.value * 0.11f).coerceIn(9f, 16f).dp, Modifier.align(Alignment.Center).testTag("fallback-glyph"), stroke = 1.dp)
    }
    if (showTitle) {
        // The kind's glyph at the foot at 50 % (components.css:592): film, tv for shows, music for albums.
        SnacksIcon(
            glyph, Color(0x80F4F5F8), (maxWidth.value * 0.11f).coerceIn(9f, 16f).dp,
            Modifier.align(Alignment.BottomStart).padding(start = maxWidth * 0.1f, bottom = maxWidth * 0.1f),
            stroke = 1.dp,
        )
        // (Its name for the tests, which check a card whose picture will not load shows it: nothing drawn changes.)
        CutText(
            title,
            modifier = Modifier.align(Alignment.TopStart).padding(horizontal = maxWidth * 0.1f, vertical = maxWidth * 0.1f).testTag("fallback-title"),
            style = androidx.compose.ui.text.TextStyle(
                fontFamily = Inter,
                fontWeight = androidx.compose.ui.text.font.FontWeight.Bold,
                // (Part of the art, sized to the card: the same at any text size.)
                fontSize = artSp((maxWidth.value * 0.12f).coerceIn(9f, 17f).dp),
                lineHeight = artSp(((maxWidth.value * 0.12f).coerceIn(9f, 17f) * 1.04f).dp),
                letterSpacing = (-0.02).em,
            ),
            color = Palette.Text,
            maxLines = 4,
        )
    }
}

/**
 * The initials circle's art (components.css .art-fallback.art-initials), for an artist or a person with no picture: the
 * name's initials centred, white at .88, semibold, +0.02em, on its own hue (home-reasons.js avatarHue, kept off the olive
 * band): a radial oklch(.46 .07 h / .9) pool at 25 % 10 % over a 165° gradient from oklch(.36 .06 h) to
 * oklch(.24 .05 h+36). No title, no glyph: the name is beside or under it. [fontSize]: fs-title (17.25 sp on the TV),
 * fs-title-lg (23 sp) on an artist's portrait and card (music.css:66, 377). [showLetters]: false under a picture still loading.
 */
@Composable
fun InitialsArt(name: String, modifier: Modifier = Modifier, fontSize: androidx.compose.ui.unit.TextUnit = INITIALS_TITLE, showLetters: Boolean = true) {
    val hue = remember(name) { com.snacks.player.tv.data.Hue.avatar(name).toDouble() }
    val pool = remember(hue) { Color(com.snacks.player.tv.data.Hue.oklch(0.46, 0.07, hue, 0.9)) }
    val from = remember(hue) { Color(com.snacks.player.tv.data.Hue.oklch(0.36, 0.06, hue)) }
    val to = remember(hue) { Color(com.snacks.player.tv.data.Hue.oklch(0.24, 0.05, hue + 36)) }
    val letters = remember(name) { com.snacks.player.tv.data.Credits.initials(name) }
    // The two gradients worked out from the art's own size as it is drawn (kept until the size or hue changes): no
    // measuring pass of its own to learn its size first (a BoxWithConstraints, a subcomposition for every circle, cost
    // the frames a page with many is built in). (Timing builds, `boxinitials`: that way again, to compare.)
    val boxed = com.snacks.player.tv.PerfSwitches.boxInitials
    // (Its name for the tests, which check the letters whole and centred in it: nothing drawn changes.)
    Box(
        modifier.testTag("initials").then(
            if (boxed) Modifier
            else Modifier.drawWithCache {
                val w = size.width
                val h = size.height
                // 165deg: from the top (slightly left) to the bottom (slightly right).
                val dx = (kotlin.math.sin(Math.toRadians(165.0)) * h / 2).toFloat()
                val linear = Brush.linearGradient(listOf(from, to), start = androidx.compose.ui.geometry.Offset(w / 2 - dx, 0f), end = androidx.compose.ui.geometry.Offset(w / 2 + dx, h))
                val radial = Brush.radialGradient(0f to pool, 0.64f to Color.Transparent, center = androidx.compose.ui.geometry.Offset(w * 0.25f, h * 0.1f), radius = maxOf(w * 1.2f, h * 0.9f))
                onDrawBehind {
                    drawRect(linear)
                    drawRect(radial)
                }
            },
        ),
        contentAlignment = Alignment.Center,
    ) {
        if (boxed) androidx.compose.foundation.layout.BoxWithConstraints(Modifier.fillMaxSize()) {
            val w = constraints.maxWidth.toFloat()
            val h = constraints.maxHeight.toFloat()
            val dx = (kotlin.math.sin(Math.toRadians(165.0)) * h / 2).toFloat()
            Box(
                Modifier.fillMaxSize()
                    .background(Brush.linearGradient(listOf(from, to), start = androidx.compose.ui.geometry.Offset(w / 2 - dx, 0f), end = androidx.compose.ui.geometry.Offset(w / 2 + dx, h)))
                    .background(Brush.radialGradient(0f to pool, 0.64f to Color.Transparent, center = androidx.compose.ui.geometry.Offset(w * 0.25f, h * 0.1f), radius = maxOf(w * 1.2f, h * 0.9f))),
            )
        }
        if (showLetters) CutText(
            letters,
            style = androidx.compose.ui.text.TextStyle(
                fontFamily = Inter,
                fontWeight = androidx.compose.ui.text.font.FontWeight.SemiBold,
                // (Part of the art, sized to its circle: the same at any text size.)
                fontSize = artSp(fontSize.value.dp),
                letterSpacing = 0.02.em,
            ),
            color = Color(0xE0FFFFFF),
            maxLines = 1,
        )
    }
}

/** The initials' size at fs-title (the TV's 34.5 px) and fs-title-lg (46 px): a person's circle, an artist's. */
val INITIALS_TITLE = 17.25.sp
val INITIALS_TITLE_LG = 23.sp

/** A stable tint per title, from a few deep brand-friendly hues. Pure. */
object Ambient {
    private val TINTS = longArrayOf(0xFF3B2F7A, 0xFF1F4E79, 0xFF6B2D5C, 0xFF2E5E4E, 0xFF7A4A1F, 0xFF4A2F7A, 0xFF2B4F6E, 0xFF5E2B3A)

    fun tint(seed: String): Long = TINTS[(seed.lowercase().hashCode() and 0x7fffffff) % TINTS.size]
}

/** A message line for errors. */
@Composable
fun ErrorText(text: String?, modifier: Modifier = Modifier) {
    if (text.isNullOrBlank()) return
    Text(text, modifier = modifier, style = MaterialTheme.typography.bodyMedium, color = Palette.Danger)
}

@Composable
fun RowScope.Gap(width: Dp) = Spacer(Modifier.width(width))
