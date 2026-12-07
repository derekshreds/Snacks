package com.snacks.player.tv.ui

import androidx.compose.runtime.Composable
import androidx.compose.runtime.CompositionLocalProvider
import androidx.compose.runtime.DisposableEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateListOf
import androidx.compose.runtime.setValue
import androidx.compose.runtime.remember
import androidx.lifecycle.ViewModelStore
import androidx.lifecycle.ViewModelStoreOwner
import androidx.lifecycle.viewmodel.compose.LocalViewModelStoreOwner

/** The screens behind the profile gate. */
sealed interface Screen {
    data object Home : Screen
    /** A title's page; a show's opened for one of its episodes ([landOn]) shows that episode's season, focus on its row. */
    data class Detail(val itemId: Int, val landOn: EpisodeLanding? = null) : Screen
    data class Player(val play: PlayRequest) : Screen
    data object Search : Screen
    data object Settings : Screen
    data object NowPlaying : Screen
    data class Person(val personId: Int) : Screen
}

/** The episode a show's page lands on: its id, and its season (the season's number, else the season's own id). */
data class EpisodeLanding(val episodeId: Int, val seasonIndex: Int?, val seasonId: Int?)

/**
 * The page "Details" opens for [item]: an episode's is its show's page, landed on the episode (its season shown, focus on
 * its row), when the episode names its show; any other title's is its own.
 */
fun detailsOf(item: com.snacks.player.tv.api.Item): Screen.Detail {
    val show = if (item.type == "episode") (item.show ?: item.grandparent)?.id else null
    return if (show == null) Screen.Detail(item.id)
    else Screen.Detail(show, EpisodeLanding(item.id, item.parentIndex, (item.season ?: item.parent)?.id))
}

/** What to play: `startSeconds` null resumes from the profile's state; 0 plays from the beginning. */
data class PlayRequest(
    val itemId: Int,
    val title: String,
    val subtitle: String? = null,
    val startSeconds: Double? = null,
    /** The viewer's audio and subtitle choice carried from the title before (Up Next, autoplay), and the language it played in. */
    val carry: com.snacks.player.tv.playback.TrackCarry.Choice? = null,
    val playingLanguage: String? = null,
)

/** A back-stack entry owns the view models of its screen; they are cleared when it leaves the stack. */
class Entry(val id: Long, val screen: Screen) : ViewModelStoreOwner {
    override val viewModelStore = ViewModelStore()
    /** The card on this screen that opened the screen above it (focus returns to it on Back). */
    val opener = OpenerMemory()

    /**
     * Its view models released (it left the stack). From then on its screen composes nothing, so no frame of it can ask
     * for a view model again (in the released store that made a new one nothing ever released: a player and its session).
     */
    var released by androidx.compose.runtime.mutableStateOf(false)
        internal set
}

/** A minimal back stack (no navigation library): push, pop, and one screen composed at a time. */
class Navigator(start: Screen) {
    private var nextId = 0L
    val stack = mutableStateListOf(Entry(nextId++, start))
    private val removedListeners = mutableListOf<(Entry) -> Unit>()
    /** Popped screens still fading out, their view models not yet released. */
    private val fading = mutableListOf<Entry>()

    /**
     * When set, a popped screen's view models are released through it (later, once the screen has faded out) instead
     * of at once. The player is always released at once (its video must stop with it).
     */
    var deferDispose: ((release: () -> Unit) -> Unit)? = null

    val top: Entry get() = stack.last()
    val canPop: Boolean get() = stack.size > 1

    /**
     * Opens [screen] over the current one; the same destination twice in a row is one screen (a double Select on a card
     * opened its page twice, so leaving took two Backs). False when it was already on top.
     */
    fun push(screen: Screen): Boolean {
        if (stack.last().screen == screen) return false
        stack.add(Entry(nextId++, screen))
        ScreenChanges.count++
        // Keys pressed before its focus is in it wait for it (the player's own screen takes its keys as it comes).
        if (screen !is Screen.Player) ArrivingScreen.began(opening = true)
        return true
    }

    fun pop(): Boolean {
        if (!canPop) return false
        val removed = stack.removeAt(stack.lastIndex)
        ScreenChanges.count++
        // The page below shows again: focus goes back to the card that opened the one just closed.
        stack.last().opener.arm()
        // Keys pressed before it has landed there wait for it (the player's own screen takes its keys as it comes).
        if (stack.last().screen !is Screen.Player) ArrivingScreen.began()
        if (com.snacks.player.tv.BuildConfig.DEBUG) {
            val by = Throwable().stackTrace.drop(1).take(5).joinToString(" < ") { it.className.substringAfterLast('.') + "." + it.methodName }
            android.util.Log.i("SnacksScreen", "pop ${removed.screen::class.simpleName} by $by")
        }
        val defer = deferDispose
        if (defer != null && removed.screen !is Screen.Player) {
            fading += removed
            defer { if (fading.remove(removed)) dispose(removed) }
        } else {
            dispose(removed)
        }
        return true
    }

    /** Pops [entry] only if it is still on top (a screen finishing itself twice is harmless). */
    fun popIfTop(entry: Entry) {
        if (stack.lastOrNull() === entry) pop()
    }

    fun onRemoved(listener: (Entry) -> Unit) {
        removedListeners += listener
    }

    /** Every screen's view models released: the stack's and those of screens still fading out (their release would not come). */
    fun disposeAll() {
        stack.forEach(::dispose)
        fading.toList().also { fading.clear() }.forEach(::dispose)
    }

    private fun dispose(entry: Entry) {
        entry.released = true
        removedListeners.forEach { it(entry) }
        entry.viewModelStore.clear()
    }
}

/** Gives [content] its own view-model store, cleared when it leaves the composition (the sign-in gates). */
@Composable
fun ScopedViewModels(key: Any, content: @Composable () -> Unit) {
    val owner = remember(key) {
        object : ViewModelStoreOwner {
            override val viewModelStore = ViewModelStore()
        }
    }
    DisposableEffect(owner) { onDispose { owner.viewModelStore.clear() } }
    CompositionLocalProvider(LocalViewModelStoreOwner provides owner) { content() }
}

/**
 * The screens a profile was on when it left for the profile picker (Switch profile), kept for its Cancel: that profile
 * comes back to them. One profile's at a time; taken once.
 */
class LeftScreens {
    private var kept: Pair<Int, List<Screen>>? = null

    /** Where Settings is (its section, and whether its own Switch profile row was chosen), noted as it changes. */
    @Volatile var settingsNow: SettingsPlace? = null

    /** Settings' place kept with the screens; then, once they are taken back, for the Settings screen built again. */
    private var settingsKept: SettingsPlace? = null
    private var settingsBack: SettingsPlace? = null

    /** The profile is being left from an account menu (the avatar's), not from Settings' own Switch profile row. */
    @Volatile var fromAccountMenu = false
    private var accountMenuKept = false
    private var toAvatar = false

    /**
     * Where Home is (its tab, Music's section, the grid's filters and how far it is scrolled), noted as it changes: the
     * picker's Cancel (or Back) comes back to it as it was, not to the Home tab.
     */
    @Volatile var homeNow: HomePlace? = null
    private var homeKept: HomePlace? = null
    private var homeBack: HomePlace? = null

    /** Where Search is (its query, and how far its results are scrolled), noted as it changes; kept and taken as Home's is. */
    @Volatile var searchNow: SearchPlace? = null
    private var searchKept: SearchPlace? = null
    private var searchBack: SearchPlace? = null

    fun keep(profileId: Int, screens: List<Screen>) {
        kept = profileId to screens
        homeKept = homeNow
        searchKept = searchNow.takeIf { Screen.Search in screens }
        settingsKept = settingsNow.takeIf { Screen.Settings in screens }
        accountMenuKept = fromAccountMenu
        fromAccountMenu = false
    }

    /** The screens kept for [profileId] (and nothing kept after this), else null (another profile's are dropped). */
    fun take(profileId: Int?): List<Screen>? {
        val screens = kept?.takeIf { it.first == profileId }?.second
        kept = null
        settingsBack = settingsKept.takeIf { screens != null }
        settingsKept = null
        homeBack = homeKept.takeIf { screens != null }
        homeKept = null
        searchBack = searchKept.takeIf { screens != null }
        searchKept = null
        toAvatar = accountMenuKept && screens != null
        accountMenuKept = false
        return screens
    }

    /** Whether the screens just taken back were left from an account menu: focus goes back to the avatar (once). */
    fun backToAvatar(): Boolean = toAvatar.also { toAvatar = false }

    /** Settings' place to come back to, for the Settings screen built again by [take] (once; null otherwise). */
    fun settingsBack(): SettingsPlace? = settingsBack.also { settingsBack = null }

    /** Home's place to come back to, for the Home built again by [take] (once; null otherwise). */
    fun homeBack(): HomePlace? = homeBack.also { homeBack = null }

    /** Search's place to come back to, for the Search built again by [take] (once; null otherwise). */
    fun searchBack(): SearchPlace? = searchBack.also { searchBack = null }
}

/** Search's place: its query, and its results' first line shown (index and offset). */
data class SearchPlace(val query: String, val firstIndex: Int = 0, val firstOffset: Int = 0)

/** Home's place: its tab (by name), Music's section, the grid's filters, and its first line shown (index and offset). */
data class HomePlace(
    val tab: String,
    val musicType: String,
    val filters: com.snacks.player.tv.data.LibraryFilters,
    val firstIndex: Int = 0,
    val firstOffset: Int = 0,
)

/** Settings' place: its [section] (by name), and whether the profile left by its own Switch profile row. */
data class SettingsPlace(val section: String, val fromSwitchRow: Boolean)

/** Whether screens keep their focus ledger (KeptFocus); off only to measure what it costs (tests; `nokeeper` in timing builds). */
object FocusKeeper {
    @Volatile var on = true

    /** Part 11's keeper (a ledger node and requester on every focusable, its press guard and focus callback apart), to compare. */
    @Volatile var old = false

    /** [old], or `oldkeeper` in timing builds. */
    val oldDesign: Boolean get() = old || com.snacks.player.tv.PerfSwitches.oldKeeper
}

/**
 * Keys pressed after a Back, before focus has landed on the screen shown again: kept (HeldKeys) and acted on once it has,
 * as slow presses, from the element focus came back to. (They reached the screen leaving, which takes none, and were lost:
 * a Left a moment after Back to a grid did nothing.) Kept from the Back until the screen on top has focus and nothing of
 * it is still asking for it (the restore to the card that opened the page, a first focus), at most [ARRIVAL_MOST_MS].
 * Back itself is never kept. Main thread only.
 */
object ArrivingScreen {
    private var holding = false
    private var since = 0L

    /** The screen on top as its host composed it: its id and its focus (whether focus is in it, its asks). */
    private var topId: Long = -1L
    private var top: KeptFocus? = null
    private var frames = 0
    private var waited = 0

    /** Whether keys are kept for a screen coming back. */
    val waiting: Boolean get() = holding

    /** Whether focus is in the screen on top now (and no longer being asked for there): a menu over it gone, its focus back. */
    val focusInTop: Boolean get() = top?.let { it.inside && !it.asking } == true

    /** The screen awaited is a page just opened (not one shown again by a Back). */
    var opening = false
        private set

    /** A Back: the screen under the page comes back; or a page opened ([opening]): keys wait for its focus. */
    fun began(opening: Boolean = false) {
        this.opening = opening
        since = android.os.SystemClock.uptimeMillis()
        frames = 0
        waited = 0
        if (!holding) {
            holding = true
            HeldKeys.hold()
        }
    }

    /** The screen [id] is composed on top, with [kept] (its focus). */
    fun onTop(id: Long, kept: KeptFocus) {
        if (topId != id) frames = 0
        topId = id
        top = kept
    }

    /** A frame on [id] on top: the keys go once its focus has landed (a couple of frames composed first), or the wait is over. */
    fun frame(id: Long) {
        if (!holding) return
        val screen = top?.takeIf { topId == id }
        if (screen != null) frames++
        waited++
        val landed = screen != null && frames >= ARRIVAL_FRAMES && screen.inside && !screen.asking
        if (landed || waited > ARRIVAL_MOST_FRAMES || android.os.SystemClock.uptimeMillis() - since > ARRIVAL_MOST_MS) {
            holding = false
            HeldKeys.release()
        }
    }

    /** The wait over by time whatever else happens (no frame came to end it: its screen host gone meanwhile). */
    fun expire() {
        if (holding && android.os.SystemClock.uptimeMillis() - since > ARRIVAL_MOST_MS) {
            holding = false
            HeldKeys.release()
        }
    }

    /** The window gone (the activity): nothing is kept for it. */
    fun reset() {
        holding = false
        top = null
        topId = -1L
    }
}

/** Frames the screen coming back is composed before its focus counts as landed (its restore's ask made by then). */
private const val ARRIVAL_FRAMES = 2

/** At most how long keys wait for the screen coming back (its focus lands within a few frames; a slow TV's, ~200 ms). */
private const val ARRIVAL_MOST_MS = 800L

/** At most how many frames keys wait for it, whatever the clock says (as long, at 60 frames a second). */
private const val ARRIVAL_MOST_FRAMES = 48

/** Every change of the screen shown (a page pushed or popped, the profile picker or a profile coming in): keys that began before one stop there (KeysAcrossScreens). */
object ScreenChanges {
    @Volatile var count = 0

    /** [count] as of the last composition: the screen changed to is on, its own Back handlers in place. */
    @Volatile var shown = 0

    /** Whether a change is still to be composed (a Back now would reach the screen that is leaving). */
    val pending: Boolean get() = shown != count
}

/**
 * Keys held back for a moment, never dropped: while a screen holds them ([hold], as Home does while focus follows a card
 * a reload moved), a D-pad or Select key is kept, in order, and acted on once the hold ends ([release]), from wherever
 * focus is then, as slow presses would be: each press a couple of frames after the one before it, once the screen is at
 * rest again ([ready], a few frames at most). Kept as the remote's keys come in (MainActivity.dispatchKeyEvent), before
 * anything acts on them, and let through the same way. Back and the media keys always go at once (the Back-at-once
 * principle). Main thread only.
 */
object HeldKeys {
    private var holds = 0
    private val kept = ArrayDeque<android.view.KeyEvent>()

    /** Kept keys going out (a hold just ended): keys coming meanwhile queue behind them. */
    private var letting = false

    /** A kept key being acted on now (it is not kept again). */
    private var passing = false

    /** Frames still to pass after a press before the next goes, and frames waited so far for [ready]. */
    private var settle = 0
    private var waited = 0

    /** Whether the screen is at rest for the next kept press (Home: its grid not scrolling); asked each frame. */
    var ready: () -> Boolean = { true }

    private var dispatch: ((android.view.KeyEvent) -> Unit)? = null
    private var nextFrame: ((Runnable) -> Unit)? = null

    /** Where kept keys go once let through ([dispatch], as the remote's keys come in), frame by frame ([nextFrame]). */
    fun attach(dispatch: (android.view.KeyEvent) -> Unit, nextFrame: (Runnable) -> Unit) {
        this.dispatch = dispatch
        this.nextFrame = nextFrame
        forget()
        holds = 0
        // (A new window: no screen is coming back in it yet, nothing is on its way.)
        ArrivingScreen.reset()
        Transits.reset()
    }

    /** [dispatch]'s window gone: nothing is kept for it any more. */
    fun detach(dispatch: (android.view.KeyEvent) -> Unit) {
        if (this.dispatch !== dispatch) return
        this.dispatch = null
        nextFrame = null
        forget()
    }

    private fun forget() {
        kept.clear()
        closePresses.clear()
        letting = false
        settle = 0
        waited = 0
        ready = { true }
    }

    /** Whether keys are held now, or kept ones are still going out. */
    val busy: Boolean get() = holds > 0 || letting || kept.isNotEmpty()

    fun hold() {
        holds++
    }

    fun release() {
        if (holds == 0) return
        holds--
        if (holds > 0 || letting) return
        if (kept.isEmpty()) {
            ready = { true }
            return
        }
        letting = true
        settle = 0
        waited = 0
        nextFrame?.invoke(Runnable { letOne() }) ?: forget()
    }

    private fun later() {
        nextFrame?.invoke(Runnable { letOne() }) ?: forget()
    }

    private fun letOne() {
        // Held again before its turn: the keys wait for that hold's end.
        if (holds > 0) {
            letting = false
            return
        }
        if (kept.isEmpty()) {
            letting = false
            ready = { true }
            return
        }
        // As between slow presses: the last one's frames (focus moved, the scroll it starts begun), then the screen at rest.
        if (settle > 0) {
            settle--
            later()
            return
        }
        if (!ready() && waited++ < READY_FRAMES) {
            later()
            return
        }
        waited = 0
        // A press: its key-down, and what follows it up to the next key-down (its release).
        passing = true
        try {
            do {
                val event = kept.removeFirst()
                if (event.keyCode == android.view.KeyEvent.KEYCODE_BACK) BackLog.note(event) { "let out" }
                dispatch?.invoke(event)
            } while (kept.isNotEmpty() && kept.first().action != android.view.KeyEvent.ACTION_DOWN)
        } finally {
            passing = false
        }
        settle = PRESS_FRAMES
        later()
    }

    /**
     * Whether [event] is kept for later (a D-pad or Select key while held, or while kept keys are still going out; a Back
     * while a menu closes, [takeBack]).
     */
    fun take(event: android.view.KeyEvent): Boolean {
        if (passing || dispatch == null) return false
        if (event.keyCode == android.view.KeyEvent.KEYCODE_BACK) return takeBack(event)
        if (event.keyCode !in HELD) return false
        // A Select while a page opens goes as before (to the screen leaving, which takes it as nothing): a second Select
        // on a card opens its page once and never presses the page's own Play.
        if (ArrivingScreen.waiting && ArrivingScreen.opening && event.keyCode !in DIRECTIONS && kept.isEmpty() && !letting) return false
        ArrivingScreen.expire()
        if (holds == 0 && !letting) return false
        // A direction held down: its repeats meanwhile are let go, not kept, so a held key moves as fast as the screen
        // follows and stops as it is released (kept, they ran on long after it).
        if (event.action == android.view.KeyEvent.ACTION_DOWN && event.repeatCount > 0 && event.keyCode in DIRECTIONS) return true
        kept.addLast(android.view.KeyEvent(event))
        return true
    }

    /**
     * A Back press kept (its key-down and release) while keys are held, and let through to the page as a slow Back would
     * act. False when nothing is held (then it goes nowhere, as before).
     */
    fun keepBack(): Boolean {
        if (dispatch == null || (holds == 0 && !letting)) return false
        val now = android.os.SystemClock.uptimeMillis()
        kept.addLast(android.view.KeyEvent(now, now, android.view.KeyEvent.ACTION_DOWN, android.view.KeyEvent.KEYCODE_BACK, 0))
        kept.addLast(android.view.KeyEvent(now, now, android.view.KeyEvent.ACTION_UP, android.view.KeyEvent.KEYCODE_BACK, 0))
        return true
    }

    /**
     * Back presses begun as a menu closes (Transits.begin's keepsBack: from the close starting until its window has gone
     * and focus is back where the menu hung from), by their key-down times. Each acts exactly once, as a slow Back from
     * where focus is back: it is kept from its key-down on, whichever window that reaches (the closing menu's,
     * [closingBack]; the page's, [takeBack]), and let through once the close is over, its release come or not (it can be
     * lost with the menu's window). Its release then, or the same release again, is nothing, wherever and whenever it
     * comes, until the next menu's close begins.
     */
    private val closePresses = HashSet<Long>()

    /** A menu's close begins (Transits.begin's keepsBack): the presses of the one before are forgotten. */
    internal fun closeBegins() {
        closePresses.clear()
    }

    /** The press [event] is of, begun as a menu closes: kept once ([closePresses]). */
    private fun keepClosePress(event: android.view.KeyEvent, where: String) {
        if (!closePresses.add(event.downTime)) {
            BackLog.note(event) { "$where: taken, its press kept already" }
            return
        }
        val keptNow = keepBack()
        BackLog.note(event) { if (keptNow) "$where: kept" else "$where: nothing held to keep it in" }
    }

    /**
     * A Back at a menu's window as it closes (MenuPopover hands it here before the window's own Back handling): its
     * key-down is its press ([closePresses]); a release whose key-down came before (held as the close began) is the press
     * then. A held Back's repeats are nothing, as ever. Always taken.
     */
    fun closingBack(event: android.view.KeyEvent): Boolean {
        if (event.repeatCount > 0) return true
        if (Transits.keepingBackSince == null) {
            BackLog.note(event) { "at the closing menu: nothing (no close holds keys)" }
            return true
        }
        if (event.action == android.view.KeyEvent.ACTION_DOWN || (event.action == android.view.KeyEvent.ACTION_UP && !event.isCanceled)) {
            keepClosePress(event, "at the closing menu")
        }
        return true
    }

    /**
     * A Back reaching the page: the release of a press already kept as a menu closes (or the same release again) is
     * nothing. While a menu closes, a key-down is its press, kept ([closePresses]); so is a release whose key-down was
     * never seen, canceled or not (reaching the page before its window has focus back, Android drops a key-down and passes
     * a release on canceled), when the press began as the menu closed; a canceled release of a press begun before (the
     * Back whose release began the close) is nothing, as ever. At any other moment Back goes on as ever, and so do a held
     * Back's repeats.
     */
    private fun takeBack(event: android.view.KeyEvent): Boolean {
        if (event.repeatCount > 0) return false
        if (event.downTime in closePresses) {
            BackLog.note(event) { "at the page: taken, its press kept already" }
            return true
        }
        val closing = Transits.keepingBackSince
        if (closing == null) {
            BackLog.note(event) { "at the page: passed (no menu closing)" }
            return false
        }
        if (event.action != android.view.KeyEvent.ACTION_DOWN && event.action != android.view.KeyEvent.ACTION_UP) return false
        if (event.isCanceled && event.downTime < closing) {
            BackLog.note(event) { "at the page: passed (canceled, begun before the close)" }
            return false
        }
        keepClosePress(event, "at the page")
        return true
    }

    /** Whether HeldKeys has a window to let kept keys go to. */
    val attached: Boolean get() = dispatch != null

    /** [step] on the next frame of the window (null: no window). */
    internal fun onNextFrame(step: Runnable): Boolean {
        val frame = nextFrame ?: return false
        frame(step)
        return true
    }

    private val DIRECTIONS = setOf(
        android.view.KeyEvent.KEYCODE_DPAD_UP, android.view.KeyEvent.KEYCODE_DPAD_DOWN, android.view.KeyEvent.KEYCODE_DPAD_LEFT,
        android.view.KeyEvent.KEYCODE_DPAD_RIGHT,
    )

    private val HELD = setOf(
        android.view.KeyEvent.KEYCODE_DPAD_UP, android.view.KeyEvent.KEYCODE_DPAD_DOWN, android.view.KeyEvent.KEYCODE_DPAD_LEFT,
        android.view.KeyEvent.KEYCODE_DPAD_RIGHT, android.view.KeyEvent.KEYCODE_DPAD_CENTER, android.view.KeyEvent.KEYCODE_ENTER,
        android.view.KeyEvent.KEYCODE_NUMPAD_ENTER,
    )

    /** Frames between kept presses let through (one for focus to move, one for the scroll it starts to begin). */
    private const val PRESS_FRAMES = 2

    /** At most how many more frames a kept press waits for [ready]. */
    private const val READY_FRAMES = 30
}

/**
 * Moments when focus is briefly where no key can act: a menu's window easing out (keys reach it, not the page), a grid
 * asked again from its start (no card yet under its chips), as a page coming back after a Back is (ArrivingScreen) and a
 * page opening. Keys pressed meanwhile are kept (HeldKeys) and act once the moment is over, from wherever focus is then,
 * as slow presses would; none is dropped. Each moment is over when its [begin]'s test has held for a couple of frames
 * running (the page's focus and layout settled), or after its longest wait. Main thread only.
 */
object Transits {
    private class Moment(val over: () -> Boolean, val since: Long, val until: Long, val keepsBack: Boolean) {
        var quiet = 0
    }

    private val moments = ArrayList<Moment>()
    private var ticking = false

    /** A screen giving focus back where it was (the card a menu hung from) until [focusBack], at most until this time. */
    private var returningUntil = 0L

    /** Focus is on its way back to where it was (a menu over it closing): at most [mostMs]. */
    fun focusGoingBack(mostMs: Long) {
        returningUntil = android.os.SystemClock.uptimeMillis() + mostMs
    }

    /** Focus is back (or will not be given back): see [focusGoingBack]. */
    fun focusBack() {
        returningUntil = 0L
    }

    /** Whether no screen is giving focus back now. */
    val focusSettled: Boolean get() = android.os.SystemClock.uptimeMillis() >= returningUntil

    /** Whether a moment is under way now (keys kept for it). */
    val busy: Boolean get() = moments.isNotEmpty()

    /** When the close of the menu closing now began (the first, if more: a moment that keeps Back too); null: none. */
    val keepingBackSince: Long? get() = moments.filter { it.keepsBack }.minOfOrNull { it.since }

    /**
     * A moment begins: keys wait until [over] (asked each frame), at most [mostMs]. [keepsBack]: a menu's close, when a
     * Back is kept too, whichever window it reaches (HeldKeys.takeBack).
     */
    fun begin(mostMs: Long, keepsBack: Boolean = false, over: () -> Boolean) {
        if (!HeldKeys.attached) return
        val now = android.os.SystemClock.uptimeMillis()
        if (keepsBack) {
            HeldKeys.closeBegins()
            BackLog.note { "a menu's close begins" }
        }
        moments += Moment(over, now, now + mostMs, keepsBack)
        HeldKeys.hold()
        tick()
    }

    private fun tick() {
        if (ticking) return
        ticking = HeldKeys.onNextFrame(Runnable { step() })
        if (!ticking) reset()
    }

    private fun step() {
        ticking = false
        val now = android.os.SystemClock.uptimeMillis()
        val each = moments.iterator()
        while (each.hasNext()) {
            val moment = each.next()
            if (moment.over()) moment.quiet++ else moment.quiet = 0
            if (moment.quiet >= TRANSIT_QUIET_FRAMES || now > moment.until) {
                if (moment.keepsBack) BackLog.note { if (now > moment.until) "the menu's close is over (its longest wait)" else "the menu's close is over" }
                each.remove()
                HeldKeys.release()
            }
        }
        if (moments.isNotEmpty()) tick()
    }

    /** The window gone or new (HeldKeys.attach: its holds start again): no moment goes on. */
    fun reset() {
        moments.clear()
        ticking = false
        returningUntil = 0L
    }
}

/**
 * Debug and timing builds only: each Back's way as a menu closes, in logcat (SnacksBack), for the TV's checks. Release
 * builds log nothing (and build no line).
 */
internal object BackLog {
    inline fun note(event: android.view.KeyEvent? = null, what: () -> String) {
        if (!com.snacks.player.tv.BuildConfig.DEBUG && !com.snacks.player.tv.BuildConfig.PERF) return
        val press = if (event == null) "" else {
            " (${if (event.action == android.view.KeyEvent.ACTION_DOWN) "key-down" else "release"} of the press at ${event.downTime}${if (event.isCanceled) ", canceled" else ""})"
        }
        android.util.Log.i("SnacksBack", what() + press)
    }
}

/** Frames a moment's test must hold running before keys go (the page's focus and layout settled after it). */
private const val TRANSIT_QUIET_FRAMES = 2

/**
 * The app's menu windows open now (Menu's popups), the newest last. A menu is a window of its own: the remote's keys go
 * to it, never through the activity, so kept keys let through while one is open (HeldKeys) go to it too.
 */
object MenuWindows {
    private val open = ArrayList<android.view.View>()

    fun opened(view: android.view.View) {
        open.remove(view)
        open.add(view)
    }

    fun closed(view: android.view.View) {
        open.remove(view)
    }

    /** The menu window in front (the newest still on the screen), if any. */
    val front: android.view.View? get() = open.lastOrNull { it.isAttachedToWindow }
}

/**
 * A Back pressed while the profile picker's Cancel is still waiting for the server (the profile that was watching coming
 * back): it goes to the screen that comes back, once composed, as a Back pressed during any change of screen goes to the
 * screen changed to. Only Cancel's (a Back while another profile is picked does nothing). Dropped however else the wait
 * ends (the picker stays, the wait is cut short) and when the app stops.
 */
object HeldBack {
    @Volatile var pending = false
}

/** Debug builds: the navigator of the app on screen, for the tests' checks of the back stack. */
object NavigatorProbe {
    @Volatile var current: Navigator? = null
}
